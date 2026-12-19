[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Net.Http

$repoRoot = Split-Path -Parent $PSScriptRoot
$envExamplePath = Join-Path $repoRoot '.env.example'
$composeFile = Join-Path $repoRoot 'docker/docker-compose.yml'
$envPath = Join-Path $repoRoot 'docker/.env'

function New-RandomHexSecret {
    param([int]$ByteCount = 24)
    $bytes = New-Object byte[] $ByteCount
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    return [BitConverter]::ToString($bytes).Replace('-', '').ToLowerInvariant()
}

$smokeDbPassword = New-RandomHexSecret -ByteCount 24
$smokeRuntimeDbPassword = New-RandomHexSecret -ByteCount 24
$smokeSeedPassword = 'Smk1!' + (New-RandomHexSecret -ByteCount 16)
$baseUrl = 'http://127.0.0.1:8080'

$script:hasFailure = $false

function Write-CheckResult {
    param(
        [Parameter(Mandatory = $true)][bool]$Passed,
        [Parameter(Mandatory = $true)][string]$Message
    )

    if ($Passed) {
        Write-Output "PASS: $Message"
    }
    else {
        Write-Output "FAIL: $Message"
        $script:hasFailure = $true
    }
}

$hadExistingEnv = $false
$backupPath = $null
$tempEnvWritten = $false
$pushedLocation = $false
$httpClient = $null

try {
    Push-Location -LiteralPath $repoRoot
    $pushedLocation = $true

    if (-not (Test-Path -LiteralPath $envExamplePath)) {
        throw "Required template file not found: $envExamplePath"
    }
    if (-not (Test-Path -LiteralPath $composeFile)) {
        throw "Docker Compose file not found: $composeFile"
    }

    if (Test-Path -LiteralPath $envPath) {
        $hadExistingEnv = $true
        $backupPath = Join-Path ([System.IO.Path]::GetTempPath()) ("tunisia-einvoicing-docker-env-" + [Guid]::NewGuid().ToString('N') + '.bak')
        Copy-Item -LiteralPath $envPath -Destination $backupPath -Force
        Write-Output 'Backed up existing docker/.env'
    }

    # Tear down any leftover Compose containers and volumes BEFORE writing temporary docker/.env,
    # so a stale Postgres volume with an older password cannot break startup.
    $hadPgPwdEnv = Test-Path env:POSTGRES_PASSWORD
    $prevPgPwdEnv = $env:POSTGRES_PASSWORD
    $hadRuntimePgPwdEnv = Test-Path env:RUNTIME_DB_PASSWORD
    $prevRuntimePgPwdEnv = $env:RUNTIME_DB_PASSWORD
    $hadMockKeyEnv = Test-Path env:MOCK_TTN_API_KEY
    $prevMockKeyEnv = $env:MOCK_TTN_API_KEY
    if (-not (Test-Path -LiteralPath $envPath)) {
        $env:POSTGRES_PASSWORD = 'pre-clean-placeholder'
        $env:RUNTIME_DB_PASSWORD = 'pre-clean-placeholder'
        $env:MOCK_TTN_API_KEY = 'pre-clean-placeholder'
    }
    try {
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        & docker compose -f $composeFile down -v
        $preCleanExit = $LASTEXITCODE
        $ErrorActionPreference = $prevEap
        if ($preCleanExit -ne 0) {
            throw "Pre-cleanup 'docker compose down -v' exited with code $preCleanExit"
        }
    }
    finally {
        if ($hadPgPwdEnv) { $env:POSTGRES_PASSWORD = $prevPgPwdEnv } else { Remove-Item env:POSTGRES_PASSWORD -ErrorAction SilentlyContinue }
        if ($hadRuntimePgPwdEnv) { $env:RUNTIME_DB_PASSWORD = $prevRuntimePgPwdEnv } else { Remove-Item env:RUNTIME_DB_PASSWORD -ErrorAction SilentlyContinue }
        if ($hadMockKeyEnv) { $env:MOCK_TTN_API_KEY = $prevMockKeyEnv } else { Remove-Item env:MOCK_TTN_API_KEY -ErrorAction SilentlyContinue }
    }

    $smokeMockTtnKey = New-RandomHexSecret -ByteCount 24

    $envContent = (Get-Content -LiteralPath $envExamplePath -Raw) -replace "`r`n", "`n"
    $envContent = $envContent -replace '(?m)^POSTGRES_PASSWORD=.*', "POSTGRES_PASSWORD=$smokeDbPassword"
    $envContent = $envContent -replace '(?m)^RUNTIME_DB_PASSWORD=.*', "RUNTIME_DB_PASSWORD=$smokeRuntimeDbPassword"
    $envContent = $envContent -replace '(?m)^APPLY_MIGRATIONS=.*', 'APPLY_MIGRATIONS=true'
    $envContent = $envContent -replace '(?m)^SEED_DEV_USERS=.*', 'SEED_DEV_USERS=true'
    $envContent = $envContent -replace '(?m)^DEV_SEED_PASSWORD=.*', "DEV_SEED_PASSWORD=$smokeSeedPassword"
    if ($envContent -match '(?m)^MOCK_TTN_API_KEY=.*') {
        $envContent = $envContent -replace '(?m)^MOCK_TTN_API_KEY=.*', "MOCK_TTN_API_KEY=$smokeMockTtnKey"
    }
    else {
        $envContent = $envContent.TrimEnd("`n") + "`nMOCK_TTN_API_KEY=$smokeMockTtnKey`n"
    }

    [System.IO.File]::WriteAllText($envPath, $envContent, [System.Text.UTF8Encoding]::new($false))
    $tempEnvWritten = $true

    $postgresUser = 'postgres'
    if ($envContent -match '(?m)^POSTGRES_USER=(.+)$') {
        $postgresUser = $Matches[1].Trim()
    }
    $runtimeDbUser = 'tunisia_app'
    if ($envContent -match '(?m)^RUNTIME_DB_USER=(.+)$') {
        $runtimeDbUser = $Matches[1].Trim()
    }
    $postgresDb = 'tunisia_einvoicing'
    if ($envContent -match '(?m)^POSTGRES_DB=(.+)$') {
        $postgresDb = $Matches[1].Trim()
    }

    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    & docker compose -f $composeFile up --build -d
    $composeUpExit = $LASTEXITCODE
    $ErrorActionPreference = $prevEap

    if ($composeUpExit -ne 0) {
        Write-CheckResult -Passed $false -Message "docker compose up --build -d exited with code $composeUpExit"
    }
    else {
        $httpClient = [System.Net.Http.HttpClient]::new()
        $httpClient.Timeout = [TimeSpan]::FromSeconds(10)

        # 1. Wait for /health/ready
        $healthy = $false
        $readyAttempt = 0
        for ($i = 1; $i -le 30; $i++) {
            try {
                $resp = $httpClient.GetAsync("$baseUrl/health/ready").GetAwaiter().GetResult()
                $body = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult().Trim()
                if ([int]$resp.StatusCode -eq 200 -and $body -eq 'Healthy') {
                    $healthy = $true
                    $readyAttempt = $i
                    $resp.Dispose()
                    break
                }
                $resp.Dispose()
            }
            catch {
                # API container is still starting up; retry until timeout
            }
            Start-Sleep -Seconds 2
        }

        if ($healthy) {
            Write-CheckResult -Passed $true -Message "/health/ready returned Healthy after $readyAttempt attempt(s)"
        }
        else {
            Write-CheckResult -Passed $false -Message '/health/ready did not return Healthy within 60 seconds'
        }

        # 2. Check migrated tables via to_regclass
        $tableCheckSql = "SELECT to_regclass('invoicing.invoices') IS NOT NULL AND to_regclass('invoicing.tenant_profiles') IS NOT NULL AND to_regclass('invoicing.idempotency_keys') IS NOT NULL AND to_regclass('taxation.vat_rates') IS NOT NULL AND to_regclass('audit.audit_logs') IS NOT NULL AND to_regclass('identity.users') IS NOT NULL"
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $tablesRaw = & docker compose -f $composeFile exec -T db psql -U $postgresUser -d $postgresDb -tA -c $tableCheckSql
        $psqlExit = $LASTEXITCODE
        $ErrorActionPreference = $prevEap

        $tablesResult = (($tablesRaw | Out-String)).Trim()
        $tablesOk = ($psqlExit -eq 0 -and $tablesResult -eq 't')
        Write-CheckResult -Passed $tablesOk -Message "Migrated tables present via to_regclass (exit=$psqlExit, result='$tablesResult')"

        $roleCheckSql = "SELECT EXISTS(SELECT 1 FROM pg_roles WHERE rolname = '$runtimeDbUser' AND NOT rolsuper AND NOT rolcreatedb AND NOT rolcreaterole AND NOT rolinherit AND NOT rolbypassrls AND rolcanlogin)"
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $roleRaw = & docker compose -f $composeFile exec -T db psql -U $postgresUser -d $postgresDb -tA -c $roleCheckSql
        $roleExit = $LASTEXITCODE
        $ErrorActionPreference = $prevEap
        $roleResult = (($roleRaw | Out-String)).Trim()
        Write-CheckResult -Passed ($roleExit -eq 0 -and $roleResult -eq 't') -Message "Non-owner runtime role '$runtimeDbUser' provisioned with least-privilege flags (exit=$roleExit, result='$roleResult')"

        # 3. Unauthenticated GET /api/v1/auth/me returns 401
        $unauthCode = 0
        try {
            $unauthResp = $httpClient.GetAsync("$baseUrl/api/v1/auth/me").GetAwaiter().GetResult()
            $unauthCode = [int]$unauthResp.StatusCode
            $unauthResp.Dispose()
        }
        catch {
            $unauthCode = -1
        }
        Write-CheckResult -Passed ($unauthCode -eq 401) -Message "Unauthenticated GET /api/v1/auth/me returned $unauthCode (expected 401)"

        # 4. Login as seeded admin
        $token = $null
        $loginCode = 0
        $loginPayload = @{
            email    = 'admin@tunisia-einvoicing.local'
            password = $smokeSeedPassword
        } | ConvertTo-Json -Compress

        try {
            $loginContent = [System.Net.Http.StringContent]::new($loginPayload, [System.Text.Encoding]::UTF8, 'application/json')
            $loginResp = $httpClient.PostAsync("$baseUrl/api/v1/auth/login", $loginContent).GetAwaiter().GetResult()
            $loginCode = [int]$loginResp.StatusCode
            $loginBody = $loginResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            $loginResp.Dispose()
            $loginContent.Dispose()

            if ($loginCode -eq 200 -and -not [string]::IsNullOrWhiteSpace($loginBody)) {
                $parsed = $loginBody | ConvertFrom-Json
                $tokenProp = $parsed.PSObject.Properties['accessToken']
                if ($null -ne $tokenProp -and -not [string]::IsNullOrWhiteSpace([string]$tokenProp.Value)) {
                    $token = [string]$tokenProp.Value
                }
            }
        }
        catch {
            $loginCode = -1
        }

        $loginOk = ($loginCode -eq 200 -and -not [string]::IsNullOrWhiteSpace($token))
        Write-CheckResult -Passed $loginOk -Message "Login as seeded admin returned HTTP $loginCode (token obtained=$($null -ne $token))"

        # 5. Authenticated GET /api/v1/auth/me returns 200
        $authMeCode = 0
        if ($loginOk) {
            try {
                $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/auth/me")
                $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $authMeResp = $httpClient.SendAsync($req).GetAwaiter().GetResult()
                $authMeCode = [int]$authMeResp.StatusCode
                $authMeResp.Dispose()
                $req.Dispose()
            }
            catch {
                $authMeCode = -1
            }
            Write-CheckResult -Passed ($authMeCode -eq 200) -Message "Authenticated GET /api/v1/auth/me returned $authMeCode (expected 200)"
        }
        else {
            Write-CheckResult -Passed $false -Message 'Authenticated GET /api/v1/auth/me skipped because admin login failed'
        }

        # 6. Authenticated GET /api/v1/verification/permissions/user-manage returns 200
        $permCode = 0
        if ($loginOk) {
            try {
                $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/verification/permissions/user-manage")
                $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $permResp = $httpClient.SendAsync($req).GetAwaiter().GetResult()
                $permCode = [int]$permResp.StatusCode
                $permResp.Dispose()
                $req.Dispose()
            }
            catch {
                $permCode = -1
            }
            Write-CheckResult -Passed ($permCode -eq 200) -Message "Authenticated GET /api/v1/verification/permissions/user-manage returned $permCode (expected 200)"
        }
        else {
            Write-CheckResult -Passed $false -Message 'Authenticated GET /api/v1/verification/permissions/user-manage skipped because admin login failed'
        }

        # 7. Seeded admin GET /api/v1/tenant/profile returns 200
        $profileCode = 0
        if ($loginOk) {
            try {
                $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/tenant/profile")
                $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $profResp = $httpClient.SendAsync($req).GetAwaiter().GetResult()
                $profileCode = [int]$profResp.StatusCode
                $profResp.Dispose()
                $req.Dispose()
            }
            catch {
                $profileCode = -1
            }
            Write-CheckResult -Passed ($profileCode -eq 200) -Message "Authenticated GET /api/v1/tenant/profile returned $profileCode (expected 200)"
        }
        else {
            Write-CheckResult -Passed $false -Message 'Authenticated GET /api/v1/tenant/profile skipped because admin login failed'
        }

        # 8. Admin POST /api/v1/invoices with Idempotency-Key returns 201 (no supplierMatriculeFiscal)
        $draftId = $null
        $idempotencyKey = "smoke-test-create-$(([Guid]::NewGuid().ToString('N')).Substring(0, 16))"
        $todayIso = [DateTime]::UtcNow.ToString('yyyy-MM-dd', [System.Globalization.CultureInfo]::InvariantCulture)
        $invoicePayload = @{
            issueDate = $todayIso
            customer  = @{
                name            = 'Smoke Test Customer SARL'
                address         = '10 Avenue Habib Bourguiba, Tunis'
                matriculeFiscal = '7654321/B/B/M/000'
            }
            lines     = @(
                @{
                    description      = 'Smoke Test Service'
                    quantity         = 2.000
                    unitPriceExclTax = 100.000
                    vatRate          = 0.19
                }
            )
        } | ConvertTo-Json -Depth 4 -Compress

        $createCode = 0
        if ($loginOk) {
            try {
                $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$baseUrl/api/v1/invoices")
                $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $req.Headers.TryAddWithoutValidation('Idempotency-Key', $idempotencyKey) | Out-Null
                $req.Content = [System.Net.Http.StringContent]::new($invoicePayload, [System.Text.Encoding]::UTF8, 'application/json')
                $createResp = $httpClient.SendAsync($req).GetAwaiter().GetResult()
                $createCode = [int]$createResp.StatusCode
                $createBody = $createResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $createResp.Dispose()
                $req.Dispose()

                if ($createCode -eq 201 -and -not [string]::IsNullOrWhiteSpace($createBody)) {
                    $parsedCreate = $createBody | ConvertFrom-Json
                    if ($null -ne $parsedCreate.id) {
                        $draftId = [string]$parsedCreate.id
                    }
                }
            }
            catch {
                $createCode = -1
            }
            Write-CheckResult -Passed ($createCode -eq 201 -and -not [string]::IsNullOrWhiteSpace($draftId)) -Message "Admin POST /api/v1/invoices with Idempotency-Key returned HTTP $createCode (draftId='$draftId', expected 201)"
        }
        else {
            Write-CheckResult -Passed $false -Message 'Admin POST /api/v1/invoices skipped because admin login failed'
        }

        # 9. Repeating POST /api/v1/invoices with same Idempotency-Key and body returns same id and Idempotent-Replayed: true
        $replayCode = 0
        $replayId = $null
        $replayHeader = $null
        if ($loginOk -and -not [string]::IsNullOrWhiteSpace($draftId)) {
            try {
                $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$baseUrl/api/v1/invoices")
                $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $req.Headers.TryAddWithoutValidation('Idempotency-Key', $idempotencyKey) | Out-Null
                $req.Content = [System.Net.Http.StringContent]::new($invoicePayload, [System.Text.Encoding]::UTF8, 'application/json')
                $replayResp = $httpClient.SendAsync($req).GetAwaiter().GetResult()
                $replayCode = [int]$replayResp.StatusCode
                $replayBody = $replayResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $headerValues = $null
                if ($replayResp.Headers.TryGetValues('Idempotent-Replayed', [ref]$headerValues)) {
                    $replayHeader = ($headerValues | Select-Object -First 1)
                }
                $replayResp.Dispose()
                $req.Dispose()

                if ($replayCode -eq 201 -and -not [string]::IsNullOrWhiteSpace($replayBody)) {
                    $parsedReplay = $replayBody | ConvertFrom-Json
                    if ($null -ne $parsedReplay.id) {
                        $replayId = [string]$parsedReplay.id
                    }
                }
            }
            catch {
                $replayCode = -1
            }
            $replayOk = ($replayCode -eq 201 -and $replayId -eq $draftId -and $replayHeader -eq 'true')
            Write-CheckResult -Passed $replayOk -Message "Idempotent replay POST /api/v1/invoices returned HTTP $replayCode (id match=$($replayId -eq $draftId), Idempotent-Replayed='$replayHeader')"
        }
        else {
            Write-CheckResult -Passed $false -Message 'Idempotent replay check skipped because draft creation failed'
        }

        # 10. POST /api/v1/invoices/{id}/issue returns 200 with number matching ^FAC-\d{4}-\d{6}$
        $issueCode = 0
        $issuedNumber = $null
        if ($loginOk -and -not [string]::IsNullOrWhiteSpace($draftId)) {
            try {
                $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$baseUrl/api/v1/invoices/$draftId/issue")
                $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $issueResp = $httpClient.SendAsync($req).GetAwaiter().GetResult()
                $issueCode = [int]$issueResp.StatusCode
                $issueBody = $issueResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $issueResp.Dispose()
                $req.Dispose()

                if ($issueCode -eq 200 -and -not [string]::IsNullOrWhiteSpace($issueBody)) {
                    $parsedIssue = $issueBody | ConvertFrom-Json
                    if ($null -ne $parsedIssue.number) {
                        $issuedNumber = [string]$parsedIssue.number
                    }
                }
            }
            catch {
                $issueCode = -1
            }
            $issueOk = ($issueCode -eq 200 -and ($issuedNumber -match '^FAC-\d{4}-\d{6}$'))
            Write-CheckResult -Passed $issueOk -Message "POST /api/v1/invoices/$draftId/issue returned HTTP $issueCode (number='$issuedNumber')"
        }
        else {
            Write-CheckResult -Passed $false -Message 'POST /issue skipped because draft creation failed'
        }

        # 11. GET /api/v1/invoices/{id} returns 200 and status Issued
        $getIssuedCode = 0
        $getIssuedStatus = $null
        if ($loginOk -and -not [string]::IsNullOrWhiteSpace($draftId)) {
            try {
                $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/invoices/$draftId")
                $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $getResp = $httpClient.SendAsync($req).GetAwaiter().GetResult()
                $getIssuedCode = [int]$getResp.StatusCode
                $getBody = $getResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $getResp.Dispose()
                $req.Dispose()

                if ($getIssuedCode -eq 200 -and -not [string]::IsNullOrWhiteSpace($getBody)) {
                    $parsedGet = $getBody | ConvertFrom-Json
                    if ($null -ne $parsedGet.status) {
                        $getIssuedStatus = [string]$parsedGet.status
                    }
                }
            }
            catch {
                $getIssuedCode = -1
            }
            Write-CheckResult -Passed ($getIssuedCode -eq 200 -and $getIssuedStatus -eq 'Issued') -Message "GET /api/v1/invoices/$draftId returned HTTP $getIssuedCode (status='$getIssuedStatus', expected 'Issued')"
        }
        else {
            Write-CheckResult -Passed $false -Message 'GET issued invoice skipped because draft creation failed'
        }

        # 12. POST /api/v1/invoices/{id}/sign returns 200 and status Signed
        $signCode = 0
        $signStatus = $null
        if ($loginOk -and -not [string]::IsNullOrWhiteSpace($draftId)) {
            try {
                $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$baseUrl/api/v1/invoices/$draftId/sign")
                $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $signResp = $httpClient.SendAsync($req).GetAwaiter().GetResult()
                $signCode = [int]$signResp.StatusCode
                $signBody = $signResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $signResp.Dispose()
                $req.Dispose()

                if ($signCode -eq 200 -and -not [string]::IsNullOrWhiteSpace($signBody)) {
                    $parsedSign = $signBody | ConvertFrom-Json
                    if ($null -ne $parsedSign.status) {
                        $signStatus = [string]$parsedSign.status
                    }
                }
            }
            catch {
                $signCode = -1
            }
            Write-CheckResult -Passed ($signCode -eq 200 -and $signStatus -eq 'Signed') -Message "POST /api/v1/invoices/$draftId/sign returned HTTP $signCode (status='$signStatus', expected 'Signed')"
        }
        else {
            Write-CheckResult -Passed $false -Message 'POST /sign skipped because draft creation failed'
        }

        # 13. GET /api/v1/invoices/{id}/signed-document returns 200 XML with expected headers and elements
        $docCode = 0
        $docContentType = ''
        $docProfile = ''
        $docContentOk = $false
        if ($loginOk -and -not [string]::IsNullOrWhiteSpace($draftId)) {
            try {
                $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/invoices/$draftId/signed-document")
                $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $docResp = $httpClient.SendAsync($req).GetAwaiter().GetResult()
                $docCode = [int]$docResp.StatusCode
                if ($null -ne $docResp.Content.Headers.ContentType) {
                    $docContentType = [string]$docResp.Content.Headers.ContentType.MediaType
                }
                [System.Collections.Generic.IEnumerable[string]]$profileVals = $null
                if ($docResp.Headers.TryGetValues('X-Document-Profile', [ref]$profileVals)) {
                    $docProfile = ($profileVals -join ', ')
                }
                $docBody = $docResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $docResp.Dispose()
                $req.Dispose()

                $docContentOk = $docBody.StartsWith('<?xml', [System.StringComparison]::Ordinal) -and
                                ($docBody -clike '*PlaceholderTeifInvoice*') -and
                                ($docBody -clike '*Signature*')
            }
            catch {
                $docCode = -1
            }
            Write-CheckResult -Passed ($docCode -eq 200 -and $docContentType -eq 'application/xml' -and -not [string]::IsNullOrWhiteSpace($docProfile) -and $docContentOk) -Message "GET /api/v1/invoices/$draftId/signed-document returned HTTP $docCode (ContentType='$docContentType', X-Document-Profile='$docProfile', xmlOk=$docContentOk)"
        }
        else {
            Write-CheckResult -Passed $false -Message 'GET /signed-document skipped because draft creation failed'
        }

        # 14. Second POST /api/v1/invoices/{id}/sign returns 409
        $resignCode = 0
        if ($loginOk -and -not [string]::IsNullOrWhiteSpace($draftId)) {
            try {
                $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$baseUrl/api/v1/invoices/$draftId/sign")
                $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $resignResp = $httpClient.SendAsync($req).GetAwaiter().GetResult()
                $resignCode = [int]$resignResp.StatusCode
                $resignResp.Dispose()
                $req.Dispose()
            }
            catch {
                $resignCode = -1
            }
            Write-CheckResult -Passed ($resignCode -eq 409) -Message "Second POST /api/v1/invoices/$draftId/sign returned HTTP $resignCode (expected 409)"
        }
        else {
            Write-CheckResult -Passed $false -Message 'Second POST /sign skipped because draft creation failed'
        }

        # 15. GET /api/v1/audit returns 200 and contains DraftCreated, Issued, and InvoiceSigned entries
        $auditCode = 0
        $hasDraftAudit = $false
        $hasIssuedAudit = $false
        $hasSignedAudit = $false
        if ($loginOk -and -not [string]::IsNullOrWhiteSpace($draftId)) {
            try {
                $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/audit?entityType=Invoice&entityId=$draftId")
                $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $auditResp = $httpClient.SendAsync($req).GetAwaiter().GetResult()
                $auditCode = [int]$auditResp.StatusCode
                $auditBody = $auditResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $auditResp.Dispose()
                $req.Dispose()

                if ($auditCode -eq 200 -and -not [string]::IsNullOrWhiteSpace($auditBody)) {
                    $parsedAudit = $auditBody | ConvertFrom-Json
                    $actions = @($parsedAudit.items | ForEach-Object { [string]$_.action })
                    $hasDraftAudit = $actions -contains 'DraftCreated'
                    $hasIssuedAudit = $actions -contains 'Issued'
                    $hasSignedAudit = $actions -contains 'InvoiceSigned'
                }
            }
            catch {
                $auditCode = -1
            }
            Write-CheckResult -Passed ($auditCode -eq 200 -and $hasDraftAudit -and $hasIssuedAudit -and $hasSignedAudit) -Message "GET /api/v1/audit returned HTTP $auditCode (DraftCreated=$hasDraftAudit, Issued=$hasIssuedAudit, InvoiceSigned=$hasSignedAudit)"
        }
        else {
            Write-CheckResult -Passed $false -Message 'GET /api/v1/audit skipped because draft creation failed'
        }

        # 16. Login as seeded auditor, verify GET /invoices => 200, GET /signed-document => 200, POST /invoices => 403, POST /sign => 403
        $auditorToken = $null
        $auditorLoginCode = 0
        $auditorLoginPayload = @{
            email    = 'auditor@tunisia-einvoicing.local'
            password = $smokeSeedPassword
        } | ConvertTo-Json -Compress

        try {
            $audContent = [System.Net.Http.StringContent]::new($auditorLoginPayload, [System.Text.Encoding]::UTF8, 'application/json')
            $audLoginResp = $httpClient.PostAsync("$baseUrl/api/v1/auth/login", $audContent).GetAwaiter().GetResult()
            $auditorLoginCode = [int]$audLoginResp.StatusCode
            $audLoginBody = $audLoginResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            $audLoginResp.Dispose()
            $audContent.Dispose()

            if ($auditorLoginCode -eq 200 -and -not [string]::IsNullOrWhiteSpace($audLoginBody)) {
                $parsedAud = $audLoginBody | ConvertFrom-Json
                if ($null -ne $parsedAud.accessToken) {
                    $auditorToken = [string]$parsedAud.accessToken
                }
            }
        }
        catch {
            $auditorLoginCode = -1
        }

        $auditorLoginOk = ($auditorLoginCode -eq 200 -and -not [string]::IsNullOrWhiteSpace($auditorToken))
        Write-CheckResult -Passed $auditorLoginOk -Message "Login as seeded auditor returned HTTP $auditorLoginCode (token obtained=$($null -ne $auditorToken))"

        $auditorGetCode = 0
        $auditorPostCode = 0
        $auditorDocCode = 0
        $auditorSignCode = 0
        if ($auditorLoginOk) {
            try {
                $reqGet = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/invoices")
                $reqGet.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $auditorToken)
                $audGetResp = $httpClient.SendAsync($reqGet).GetAwaiter().GetResult()
                $auditorGetCode = [int]$audGetResp.StatusCode
                $audGetResp.Dispose()
                $reqGet.Dispose()

                $reqDoc = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/invoices/$draftId/signed-document")
                $reqDoc.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $auditorToken)
                $audDocResp = $httpClient.SendAsync($reqDoc).GetAwaiter().GetResult()
                $auditorDocCode = [int]$audDocResp.StatusCode
                $audDocResp.Dispose()
                $reqDoc.Dispose()

                $reqPost = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$baseUrl/api/v1/invoices")
                $reqPost.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $auditorToken)
                $reqPost.Content = [System.Net.Http.StringContent]::new($invoicePayload, [System.Text.Encoding]::UTF8, 'application/json')
                $audPostResp = $httpClient.SendAsync($reqPost).GetAwaiter().GetResult()
                $auditorPostCode = [int]$audPostResp.StatusCode
                $audPostResp.Dispose()
                $reqPost.Dispose()

                $reqSign = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$baseUrl/api/v1/invoices/$draftId/sign")
                $reqSign.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $auditorToken)
                $audSignResp = $httpClient.SendAsync($reqSign).GetAwaiter().GetResult()
                $auditorSignCode = [int]$audSignResp.StatusCode
                $audSignResp.Dispose()
                $reqSign.Dispose()
            }
            catch {
                $auditorGetCode = -1
            }
            Write-CheckResult -Passed ($auditorGetCode -eq 200) -Message "Auditor GET /api/v1/invoices returned $auditorGetCode (expected 200)"
            Write-CheckResult -Passed ($auditorDocCode -eq 200) -Message "Auditor GET /api/v1/invoices/$draftId/signed-document returned $auditorDocCode (expected 200)"
            Write-CheckResult -Passed ($auditorPostCode -eq 403) -Message "Auditor POST /api/v1/invoices returned $auditorPostCode (expected 403)"
            Write-CheckResult -Passed ($auditorSignCode -eq 403) -Message "Auditor POST /api/v1/invoices/$draftId/sign returned $auditorSignCode (expected 403)"
        }
        else {
            Write-CheckResult -Passed $false -Message 'Auditor RBAC checks skipped because auditor login failed'
        }

        # 17. Unauthenticated POST /api/v1/invoices and GET /api/v1/invoices/{id}/signed-document return 401
        $unauthPostCode = 0
        $unauthDocCode = 0
        try {
            $unauthContent = [System.Net.Http.StringContent]::new($invoicePayload, [System.Text.Encoding]::UTF8, 'application/json')
            $unauthPostResp = $httpClient.PostAsync("$baseUrl/api/v1/invoices", $unauthContent).GetAwaiter().GetResult()
            $unauthPostCode = [int]$unauthPostResp.StatusCode
            $unauthPostResp.Dispose()
            $unauthContent.Dispose()

            $unauthDocResp = $httpClient.GetAsync("$baseUrl/api/v1/invoices/$draftId/signed-document").GetAwaiter().GetResult()
            $unauthDocCode = [int]$unauthDocResp.StatusCode
            $unauthDocResp.Dispose()
        }
        catch {
            $unauthPostCode = -1
        }
        Write-CheckResult -Passed ($unauthPostCode -eq 401) -Message "Unauthenticated POST /api/v1/invoices returned $unauthPostCode (expected 401)"
        Write-CheckResult -Passed ($unauthDocCode -eq 401) -Message "Unauthenticated GET /api/v1/invoices/$draftId/signed-document returned $unauthDocCode (expected 401)"

        # 18. Phase 7 Part B: Submission queue, worker poll, receipt, double-submit, audit & RBAC (normal scenario; gapless numbers, suffix tests live in Submission.IntegrationTests)
        if ($loginOk -and -not [string]::IsNullOrWhiteSpace($draftId)) {
            $auditorSubmitCode = 0
            $unauthSubmitCode = 0
            $unauthSubCode = 0
            $unauthReceiptCode = 0
            try {
                if ($auditorLoginOk) {
                    $reqAudSub = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$baseUrl/api/v1/invoices/$draftId/submit")
                    $reqAudSub.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $auditorToken)
                    $audSubResp = $httpClient.SendAsync($reqAudSub).GetAwaiter().GetResult()
                    $auditorSubmitCode = [int]$audSubResp.StatusCode
                    $audSubResp.Dispose()
                    $reqAudSub.Dispose()
                }
                $unauthSubPostResp = $httpClient.PostAsync("$baseUrl/api/v1/invoices/$draftId/submit", $null).GetAwaiter().GetResult()
                $unauthSubmitCode = [int]$unauthSubPostResp.StatusCode
                $unauthSubPostResp.Dispose()

                $unauthSubGetResp = $httpClient.GetAsync("$baseUrl/api/v1/invoices/$draftId/submission").GetAwaiter().GetResult()
                $unauthSubCode = [int]$unauthSubGetResp.StatusCode
                $unauthSubGetResp.Dispose()

                $unauthRecGetResp = $httpClient.GetAsync("$baseUrl/api/v1/invoices/$draftId/registration-receipt").GetAwaiter().GetResult()
                $unauthReceiptCode = [int]$unauthRecGetResp.StatusCode
                $unauthRecGetResp.Dispose()
            }
            catch {
                $auditorSubmitCode = -1
            }
            Write-CheckResult -Passed ($auditorSubmitCode -eq 403) -Message "Auditor POST /api/v1/invoices/$draftId/submit returned $auditorSubmitCode (expected 403)"
            Write-CheckResult -Passed ($unauthSubmitCode -eq 401 -and $unauthSubCode -eq 401 -and $unauthReceiptCode -eq 401) -Message "Unauthenticated submission endpoints returned $unauthSubmitCode/$unauthSubCode/$unauthReceiptCode (expected 401/401/401)"

            $submitCode = 0
            $submitLocation = $null
            $submitId = $null
            $submitStatus = $null
            $submitState = $null
            try {
                $reqSubmit = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$baseUrl/api/v1/invoices/$draftId/submit")
                $reqSubmit.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $submitResp = $httpClient.SendAsync($reqSubmit).GetAwaiter().GetResult()
                $submitCode = [int]$submitResp.StatusCode
                if ($null -ne $submitResp.Headers.Location) {
                    $submitLocation = $submitResp.Headers.Location.ToString()
                }
                $submitBody = $submitResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $submitResp.Dispose()
                $reqSubmit.Dispose()

                if ($submitCode -eq 202 -and -not [string]::IsNullOrWhiteSpace($submitBody)) {
                    $parsedSub = $submitBody | ConvertFrom-Json
                    $submitId = [string]$parsedSub.submissionId
                    $submitStatus = [string]$parsedSub.status
                    $submitState = [string]$parsedSub.submissionState
                }
            }
            catch {
                $submitCode = -1
            }
            $submitOk = ($submitCode -eq 202 -and $submitLocation -eq "/api/v1/invoices/$draftId/submission" -and $submitStatus -eq 'Submitted' -and $submitState -eq 'Pending' -and -not [string]::IsNullOrWhiteSpace($submitId))
            Write-CheckResult -Passed $submitOk -Message "Admin POST /api/v1/invoices/$draftId/submit returned HTTP $submitCode (Location='$submitLocation', status='$submitStatus', submissionState='$submitState')"

            # Double-submit must return 409 submission.already_submitted
            $doubleSubmitCode = 0
            $doubleSubmitErrCode = $null
            try {
                $reqDouble = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$baseUrl/api/v1/invoices/$draftId/submit")
                $reqDouble.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $doubleResp = $httpClient.SendAsync($reqDouble).GetAwaiter().GetResult()
                $doubleSubmitCode = [int]$doubleResp.StatusCode
                $doubleBody = $doubleResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $doubleResp.Dispose()
                $reqDouble.Dispose()
                if (-not [string]::IsNullOrWhiteSpace($doubleBody)) {
                    $doubleSubmitErrCode = [string]($doubleBody | ConvertFrom-Json).code
                }
            }
            catch {
                $doubleSubmitCode = -1
            }
            Write-CheckResult -Passed ($doubleSubmitCode -eq 409 -and $doubleSubmitErrCode -eq 'submission.already_submitted') -Message "Second POST /api/v1/invoices/$draftId/submit returned HTTP $doubleSubmitCode code='$doubleSubmitErrCode' (expected 409 submission.already_submitted)"

            # Poll GET /submission every 1s up to 60s until Succeeded
            $polledState = $null
            $polledRegRef = $null
            $polledNextAttempt = $null
            $pollAttempts = 0
            for ($p = 1; $p -le 60; $p++) {
                $pollAttempts = $p
                try {
                    $reqPoll = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/invoices/$draftId/submission")
                    $reqPoll.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                    $pollResp = $httpClient.SendAsync($reqPoll).GetAwaiter().GetResult()
                    $pollCode = [int]$pollResp.StatusCode
                    $pollBody = $pollResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                    $pollResp.Dispose()
                    $reqPoll.Dispose()
                    if ($pollCode -eq 200 -and -not [string]::IsNullOrWhiteSpace($pollBody)) {
                        $parsedPoll = $pollBody | ConvertFrom-Json
                        $polledState = [string]$parsedPoll.state
                        $polledRegRef = [string]$parsedPoll.registrationReference
                        $polledNextAttempt = $parsedPoll.nextAttemptAt
                        if ($polledState -eq 'Succeeded' -or $polledState -eq 'Rejected' -or $polledState -eq 'DeadLettered') {
                            break
                        }
                    }
                }
                catch {
                    # retry on transient poll error
                }
                Start-Sleep -Seconds 1
            }
            $pollOk = ($polledState -eq 'Succeeded' -and $polledRegRef -match '^MOCK-[0-9A-F]{16}$' -and $null -eq $polledNextAttempt)
            Write-CheckResult -Passed $pollOk -Message "Poll GET /submission reached '$polledState' after $pollAttempts attempt(s) with registrationReference='$polledRegRef'"

            # Verify GET /invoices/{id} is Registered with matching registrationReference and no receipt
            $regGetCode = 0
            $regInvStatus = $null
            $regInvRef = $null
            $hasReceiptField = $true
            try {
                $reqInv = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/invoices/$draftId")
                $reqInv.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $invResp = $httpClient.SendAsync($reqInv).GetAwaiter().GetResult()
                $regGetCode = [int]$invResp.StatusCode
                $invBody = $invResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $invResp.Dispose()
                $reqInv.Dispose()
                if ($regGetCode -eq 200) {
                    $parsedInv = $invBody | ConvertFrom-Json
                    $regInvStatus = [string]$parsedInv.status
                    $regInvRef = [string]$parsedInv.registrationReference
                    $hasReceiptField = ($null -ne $parsedInv.PSObject.Properties['receipt']) -or ($null -ne $parsedInv.PSObject.Properties['ttnReceipt'])
                }
            }
            catch {
                $regGetCode = -1
            }
            Write-CheckResult -Passed ($regGetCode -eq 200 -and $regInvStatus -eq 'Registered' -and $regInvRef -eq $polledRegRef -and -not $hasReceiptField) -Message "GET /api/v1/invoices/$draftId status='$regInvStatus' ref='$regInvRef' (receipt omitted=$(-not $hasReceiptField))"

            # Verify GET /registration-receipt returns headers + receipt matching registrationReference
            $recCode = 0
            $recProfile = $null
            $recNotice = $null
            $recRef = $null
            $recJws = $null
            try {
                $reqRec = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/invoices/$draftId/registration-receipt")
                $reqRec.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $recResp = $httpClient.SendAsync($reqRec).GetAwaiter().GetResult()
                $recCode = [int]$recResp.StatusCode
                $hdrVals = $null
                if ($recResp.Headers.TryGetValues('X-Mock-Ttn-Profile', [ref]$hdrVals)) {
                    $recProfile = ($hdrVals -join ', ')
                }
                if ($recResp.Headers.TryGetValues('X-Mock-Ttn-Notice', [ref]$hdrVals)) {
                    $recNotice = ($hdrVals -join ', ')
                }
                $recBody = $recResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $recResp.Dispose()
                $reqRec.Dispose()
                if ($recCode -eq 200) {
                    $parsedRec = $recBody | ConvertFrom-Json
                    $recRef = [string]$parsedRec.registrationReference
                    $recJws = [string]$parsedRec.receipt
                }
            }
            catch {
                $recCode = -1
            }
            $recOk = ($recCode -eq 200 -and $recProfile -eq 'mock-v0' -and $recNotice -eq 'MOCK receipt, not a TTN countersignature' -and $recRef -eq $polledRegRef -and -not [string]::IsNullOrWhiteSpace($recJws))
            Write-CheckResult -Passed $recOk -Message "GET /registration-receipt returned HTTP $recCode (profile='$recProfile', ref='$recRef')"

            # Auditor GET /submission and GET /registration-receipt -> 200
            $audSubGetCode = 0
            $audRecGetCode = 0
            if ($auditorLoginOk) {
                try {
                    $reqAudStatus = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/invoices/$draftId/submission")
                    $reqAudStatus.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $auditorToken)
                    $r1 = $httpClient.SendAsync($reqAudStatus).GetAwaiter().GetResult()
                    $audSubGetCode = [int]$r1.StatusCode
                    $r1.Dispose()
                    $reqAudStatus.Dispose()

                    $reqAudRec = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/invoices/$draftId/registration-receipt")
                    $reqAudRec.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $auditorToken)
                    $r2 = $httpClient.SendAsync($reqAudRec).GetAwaiter().GetResult()
                    $audRecGetCode = [int]$r2.StatusCode
                    $r2.Dispose()
                    $reqAudRec.Dispose()
                }
                catch {
                    $audSubGetCode = -1
                }
            }
            Write-CheckResult -Passed ($audSubGetCode -eq 200 -and $audRecGetCode -eq 200) -Message "Auditor GET /submission ($audSubGetCode) and GET /registration-receipt ($audRecGetCode) returned 200"

            # Audit trail includes InvoiceSubmissionQueued and InvoiceRegistered
            $subAuditCode = 0
            $hasQueuedAudit = $false
            $hasRegisteredAudit = $false
            try {
                $reqAudit2 = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/audit?entityType=Invoice&entityId=$draftId")
                $reqAudit2.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $auditResp2 = $httpClient.SendAsync($reqAudit2).GetAwaiter().GetResult()
                $subAuditCode = [int]$auditResp2.StatusCode
                $auditBody2 = $auditResp2.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $auditResp2.Dispose()
                $reqAudit2.Dispose()
                if ($subAuditCode -eq 200) {
                    $parsedAudit2 = $auditBody2 | ConvertFrom-Json
                    $actions2 = @($parsedAudit2.items | ForEach-Object { [string]$_.action })
                    $hasQueuedAudit = $actions2 -contains 'InvoiceSubmissionQueued'
                    $hasRegisteredAudit = $actions2 -contains 'InvoiceRegistered'
                }
            }
            catch {
                $subAuditCode = -1
            }
            Write-CheckResult -Passed ($subAuditCode -eq 200 -and $hasQueuedAudit -and $hasRegisteredAudit) -Message "GET /api/v1/audit includes InvoiceSubmissionQueued=$hasQueuedAudit, InvoiceRegistered=$hasRegisteredAudit"

            # Phase 8 Part A: Download on-demand PDF for Registered invoice and verify headers + %PDF magic header
            $unauthPdfCode = 0
            try {
                $reqUnauthPdf = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/invoices/$draftId/pdf")
                $unauthPdfResp = $httpClient.SendAsync($reqUnauthPdf).GetAwaiter().GetResult()
                $unauthPdfCode = [int]$unauthPdfResp.StatusCode
                $unauthPdfResp.Dispose()
                $reqUnauthPdf.Dispose()
            }
            catch {
                $unauthPdfCode = -1
            }
            Write-CheckResult -Passed ($unauthPdfCode -eq 401) -Message "Unauthenticated GET /api/v1/invoices/{id}/pdf returned $unauthPdfCode (expected 401)"

            $pdfCode = 0
            $pdfCt = ''
            $pdfBytesLen = 0
            $pdfHeader = ''
            $pdfDisp = ''
            try {
                $reqPdf = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/invoices/$draftId/pdf")
                $reqPdf.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $pdfResp = $httpClient.SendAsync($reqPdf).GetAwaiter().GetResult()
                $pdfCode = [int]$pdfResp.StatusCode
                $pdfCt = [string]($pdfResp.Content.Headers.ContentType)
                $pdfDisp = [string]($pdfResp.Content.Headers.ContentDisposition)
                $pdfBytes = $pdfResp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
                $pdfBytesLen = $pdfBytes.Length
                if ($pdfBytesLen -ge 5) {
                    $pdfHeader = [System.Text.Encoding]::ASCII.GetString($pdfBytes, 0, 5)
                }
                $pdfResp.Dispose()
                $reqPdf.Dispose()
            }
            catch {
                $pdfCode = -1
            }
            $pdfOk = ($pdfCode -eq 200 -and $pdfCt -eq 'application/pdf' -and $pdfBytesLen -gt 0 -and $pdfHeader -eq '%PDF-' -and $pdfDisp -like "*$issuedNumber.pdf*")
            Write-CheckResult -Passed $pdfOk -Message "Admin GET /api/v1/invoices/{id}/pdf returned HTTP $pdfCode (ct='$pdfCt', bytes=$pdfBytesLen, header='$pdfHeader')"

            $audPdfCode = 0
            if ($auditorLoginOk) {
                try {
                    $reqAudPdf = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/invoices/$draftId/pdf")
                    $reqAudPdf.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $auditorToken)
                    $audPdfResp = $httpClient.SendAsync($reqAudPdf).GetAwaiter().GetResult()
                    $audPdfCode = [int]$audPdfResp.StatusCode
                    $audPdfResp.Dispose()
                    $reqAudPdf.Dispose()
                }
                catch {
                    $audPdfCode = -1
                }
            }
            Write-CheckResult -Passed ($audPdfCode -eq 200) -Message "Auditor GET /api/v1/invoices/{id}/pdf returned HTTP $audPdfCode (expected 200)"

            # Phase 8 Part B: Verify per-tenant SHA-256 audit hash chain via GET /api/v1/audit/verify
            $unauthVerifyCode = 0
            try {
                $reqUnauthVerify = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/audit/verify")
                $unauthVerifyResp = $httpClient.SendAsync($reqUnauthVerify).GetAwaiter().GetResult()
                $unauthVerifyCode = [int]$unauthVerifyResp.StatusCode
                $unauthVerifyResp.Dispose()
                $reqUnauthVerify.Dispose()
            }
            catch {
                $unauthVerifyCode = -1
            }
            Write-CheckResult -Passed ($unauthVerifyCode -eq 401) -Message "Unauthenticated GET /api/v1/audit/verify returned $unauthVerifyCode (expected 401)"

            $verifyCode = 0
            $verifyValid = $false
            $verifyCount = 0
            try {
                $reqVerify = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/audit/verify")
                $reqVerify.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
                $verifyResp = $httpClient.SendAsync($reqVerify).GetAwaiter().GetResult()
                $verifyCode = [int]$verifyResp.StatusCode
                $verifyBody = $verifyResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $verifyResp.Dispose()
                $reqVerify.Dispose()
                if ($verifyCode -eq 200) {
                    $parsedVerify = $verifyBody | ConvertFrom-Json
                    $verifyValid = [bool]$parsedVerify.isValid
                    $verifyCount = [int64]$parsedVerify.entryCount
                }
            }
            catch {
                $verifyCode = -1
            }
            Write-CheckResult -Passed ($verifyCode -eq 200 -and $verifyValid -and $verifyCount -ge 5) -Message "Admin GET /api/v1/audit/verify returned HTTP $verifyCode (isValid=$verifyValid, entryCount=$verifyCount)"

            $audVerifyCode = 0
            $audVerifyValid = $false
            if ($auditorLoginOk) {
                try {
                    $reqAudVerify = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/audit/verify")
                    $reqAudVerify.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $auditorToken)
                    $audVerifyResp = $httpClient.SendAsync($reqAudVerify).GetAwaiter().GetResult()
                    $audVerifyCode = [int]$audVerifyResp.StatusCode
                    $audVerifyBody = $audVerifyResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                    $audVerifyResp.Dispose()
                    $reqAudVerify.Dispose()
                    if ($audVerifyCode -eq 200) {
                        $audVerifyValid = [bool](($audVerifyBody | ConvertFrom-Json).isValid)
                    }
                }
                catch {
                    $audVerifyCode = -1
                }
            }
            Write-CheckResult -Passed ($audVerifyCode -eq 200 -and $audVerifyValid) -Message "Auditor GET /api/v1/audit/verify returned HTTP $audVerifyCode (isValid=$audVerifyValid)"
        }

        # Phase 9 Part B: Verify Web UI nginx container serves / with CSP/no-store headers, hashed assets emit CSP+nosniff, and /api/v1/auth/me -> 401
        $webUrl = 'http://127.0.0.1:4200'
        $webReady = $false
        $webAttempt = 0
        for ($w = 1; $w -le 20; $w++) {
            try {
                $webHealthResp = $httpClient.GetAsync("$webUrl/healthz").GetAwaiter().GetResult()
                if ([int]$webHealthResp.StatusCode -eq 200) {
                    $webReady = $true
                    $webAttempt = $w
                    $webHealthResp.Dispose()
                    break
                }
                $webHealthResp.Dispose()
            }
            catch {
                # Web container is still starting up
            }
            Start-Sleep -Seconds 1
        }
        Write-CheckResult -Passed $webReady -Message "Web container /healthz returned 200 after $webAttempt attempt(s)"

        $webRootCode = 0
        $webRootOk = $false
        $webHeadersOk = $false
        $webAssetPath = ''
        $webAssetCode = 0
        $webAssetHeadersOk = $false
        try {
            $webRootResp = $httpClient.GetAsync("$webUrl/").GetAwaiter().GetResult()
            $webRootCode = [int]$webRootResp.StatusCode
            $webHtml = $webRootResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()

            $cspHeader = ''
            if ($webRootResp.Headers.TryGetValues('Content-Security-Policy', [ref]$null)) {
                $cspHeader = [string]($webRootResp.Headers.GetValues('Content-Security-Policy') -join ' ')
            }
            $nosniffHeader = if ($webRootResp.Headers.TryGetValues('X-Content-Type-Options', [ref]$null)) { [string]($webRootResp.Headers.GetValues('X-Content-Type-Options') -join ' ') } else { '' }
            $frameHeader = if ($webRootResp.Headers.TryGetValues('X-Frame-Options', [ref]$null)) { [string]($webRootResp.Headers.GetValues('X-Frame-Options') -join ' ') } else { '' }
            $referrerHeader = if ($webRootResp.Headers.TryGetValues('Referrer-Policy', [ref]$null)) { [string]($webRootResp.Headers.GetValues('Referrer-Policy') -join ' ') } else { '' }
            $cacheControlHeader = if ($webRootResp.Headers.TryGetValues('Cache-Control', [ref]$null)) { [string]($webRootResp.Headers.GetValues('Cache-Control') -join ', ') } else { '' }
            $webRootResp.Dispose()

            $noInlineScript = -not ($webHtml -match '(?i)<script\b(?![^>]*\bsrc=)[^>]*>')
            $webRootOk = ($webRootCode -eq 200 -and $webHtml -like '*<app-root>*' -and $noInlineScript)
            $webHeadersOk = (
                $cspHeader -like "*default-src 'none'*" -and
                $cspHeader -like "*script-src 'self'*" -and
                $cspHeader -like "*style-src 'self' 'unsafe-inline'*" -and
                $nosniffHeader -eq 'nosniff' -and
                $frameHeader -eq 'DENY' -and
                $referrerHeader -eq 'strict-origin-when-cross-origin' -and
                ($cacheControlHeader -match '(?i)\bno-store\b')
            )

            if ($webHtml -match '(?i)(?:src|href)="([^"]+\.(?:js|css))"') {
                $webAssetPath = $Matches[1].TrimStart('/')
                $assetResp = $httpClient.GetAsync("$webUrl/$webAssetPath").GetAwaiter().GetResult()
                $webAssetCode = [int]$assetResp.StatusCode
                $assetCsp = if ($assetResp.Headers.TryGetValues('Content-Security-Policy', [ref]$null)) { [string]($assetResp.Headers.GetValues('Content-Security-Policy') -join ' ') } else { '' }
                $assetNosniff = if ($assetResp.Headers.TryGetValues('X-Content-Type-Options', [ref]$null)) { [string]($assetResp.Headers.GetValues('X-Content-Type-Options') -join ' ') } else { '' }
                $assetResp.Dispose()
                $webAssetHeadersOk = (
                    $webAssetCode -eq 200 -and
                    $assetCsp -like "*default-src 'none'*" -and
                    $assetCsp -like "*script-src 'self'*" -and
                    $assetNosniff -eq 'nosniff'
                )
            }
        }
        catch {
            $webRootCode = -1
        }
        Write-CheckResult -Passed $webRootOk -Message "Web container GET / returned HTTP $webRootCode with <app-root> and no inline script"
        Write-CheckResult -Passed $webHeadersOk -Message 'Web container GET / emitted Cache-Control: no-store and required ADR 0011 CSP and security headers'
        Write-CheckResult -Passed ($webAssetPath -ne '' -and $webAssetHeadersOk) -Message "Web container GET /$webAssetPath returned HTTP $webAssetCode with CSP and X-Content-Type-Options: nosniff"

        $webProxyMeCode = 0
        try {
            $webProxyResp = $httpClient.GetAsync("$webUrl/api/v1/auth/me").GetAwaiter().GetResult()
            $webProxyMeCode = [int]$webProxyResp.StatusCode
            $webProxyResp.Dispose()
        }
        catch {
            $webProxyMeCode = -1
        }
        Write-CheckResult -Passed ($webProxyMeCode -eq 401) -Message "Web container proxied GET /api/v1/auth/me returned HTTP $webProxyMeCode (expected 401)"

        # Phase 12 Part A (OPEN 43): Verify read-only root filesystems reject writes inside api and web containers
        foreach ($roService in @('api', 'web')) {
            $prevEapRo = $ErrorActionPreference
            $roOut = ''
            $roExit = 0
            try {
                $ErrorActionPreference = 'Continue'
                $roLines = & docker compose -f $composeFile exec -T $roService sh -c 'touch /probe' 2>&1
                $roExit = if ($null -eq $LASTEXITCODE) { 0 } else { [int]$LASTEXITCODE }
                $roOut = ($roLines | ForEach-Object { [string]$_ }) -join ' '
            }
            finally {
                $ErrorActionPreference = $prevEapRo
            }
            $roPassed = ($roExit -ne 0) -and ($roOut -match '(?i)read-only file system')
            Write-CheckResult -Passed $roPassed -Message "Read-only rootfs probe in '$roService' rejected write (exit=$roExit, msg='$($roOut.Trim())')"
        }

        # Phase 10 Part A (runs LAST): bounded check that expensive endpoint rate limiting triggers 429 + Retry-After + rate_limit.exceeded
        # Uses GET /api/v1/audit/verify (no login bucket consumption, no account lockout) and confirms /health/live stays exempt.
        $rlSaw200 = $false
        $rlGot429 = $false
        $rlRetryAfterValid = $false
        $rlCodeValid = $false
        $rlTraceIdPresent = $false
        $rlLastStatus = 0
        if ($auditorLoginOk) {
            for ($rl = 1; $rl -le 25; $rl++) {
                try {
                    $reqRl = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/api/v1/audit/verify")
                    $reqRl.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $auditorToken)
                    $respRl = $httpClient.SendAsync($reqRl).GetAwaiter().GetResult()
                    $rlLastStatus = [int]$respRl.StatusCode
                    $rlBody = $respRl.Content.ReadAsStringAsync().GetAwaiter().GetResult()

                    if ($rlLastStatus -eq 200) {
                        $rlSaw200 = $true
                    }
                    elseif ($rlLastStatus -eq 429) {
                        $rlGot429 = $true
                        if ($respRl.Headers.TryGetValues('Retry-After', [ref]$null)) {
                            $raRaw = [string]($respRl.Headers.GetValues('Retry-After') | Select-Object -First 1)
                            $raVal = 0
                            if ([int]::TryParse($raRaw, [ref]$raVal) -and $raVal -ge 1) {
                                $rlRetryAfterValid = $true
                            }
                        }

                        try {
                            $parsedRl = $rlBody | ConvertFrom-Json
                            $rlCodeValid = ($parsedRl.code -eq 'rate_limit.exceeded') -and ([int]$parsedRl.status -eq 429)
                            $rlTraceIdPresent = -not [string]::IsNullOrWhiteSpace([string]$parsedRl.traceId)
                        }
                        catch {
                            $rlCodeValid = $false
                        }

                        $respRl.Dispose()
                        $reqRl.Dispose()
                        break
                    }

                    $respRl.Dispose()
                    $reqRl.Dispose()
                }
                catch {
                    $rlLastStatus = -1
                    break
                }
            }
        }
        Write-CheckResult -Passed ($rlSaw200 -and $rlGot429 -and $rlRetryAfterValid -and $rlCodeValid -and $rlTraceIdPresent) -Message "Bounded expensive endpoint rate-limit check on GET /api/v1/audit/verify triggered HTTP $rlLastStatus (saw200=$rlSaw200, retryAfter=$rlRetryAfterValid, code=$rlCodeValid, traceId=$rlTraceIdPresent)"

        $healthAfterRl = 0
        try {
            $respHealthRl = $httpClient.GetAsync("$baseUrl/health/live").GetAwaiter().GetResult()
            $healthAfterRl = [int]$respHealthRl.StatusCode
            $respHealthRl.Dispose()
        }
        catch {
            $healthAfterRl = -1
        }
        Write-CheckResult -Passed ($healthAfterRl -eq 200) -Message "Exempt /health/live remains HTTP $healthAfterRl after expensive limiter 429"

        if ($script:hasFailure) {
            Write-Output '--- Recent API, Mock TTN, and Web logs (tail 50) ---'
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            & docker compose -f $composeFile logs --tail 50 api migrate mock-ttn web
            $ErrorActionPreference = $prevEap
        }
    }
}
catch {
    Write-CheckResult -Passed $false -Message "Unhandled error: $($_.Exception.Message)"
}
finally {
    if ($null -ne $httpClient) {
        $httpClient.Dispose()
    }

    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        & docker compose -f $composeFile down -v
        if ($LASTEXITCODE -ne 0) {
            Write-CheckResult -Passed $false -Message "docker compose down -v exited with code $LASTEXITCODE"
        }
    }
    catch {
        Write-CheckResult -Passed $false -Message "Error during docker compose down -v: $($_.Exception.Message)"
    }
    finally {
        $ErrorActionPreference = $prevEap
    }

    if ($hadExistingEnv) {
        if ($null -ne $backupPath -and (Test-Path -LiteralPath $backupPath)) {
            Copy-Item -LiteralPath $backupPath -Destination $envPath -Force
            Remove-Item -LiteralPath $backupPath -Force -ErrorAction SilentlyContinue
            Write-Output 'Restored original docker/.env'
        }
        else {
            Write-CheckResult -Passed $false -Message 'Original docker/.env backup missing; did not delete docker/.env'
        }
    }
    elseif ($tempEnvWritten -and (Test-Path -LiteralPath $envPath)) {
        Remove-Item -LiteralPath $envPath -Force -ErrorAction SilentlyContinue
        Write-Output 'Removed temporary docker/.env'
    }

    if ($pushedLocation) {
        Pop-Location
    }
}

if ($script:hasFailure) {
    exit 1
}

exit 0
