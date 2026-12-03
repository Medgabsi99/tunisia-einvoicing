[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Net.Http

$repoRoot = Split-Path -Parent $PSScriptRoot
$envExamplePath = Join-Path $repoRoot '.env.example'
$composeFile = Join-Path $repoRoot 'docker/docker-compose.yml'
$envPath = Join-Path $repoRoot 'docker/.env'

$smokeDbPassword = 'smoke-test-throwaway-db-password'
$smokeSeedPassword = 'SmokeTest-Throwaway-Password-2026!'
$baseUrl = 'http://localhost:8080'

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

    $envContent = (Get-Content -LiteralPath $envExamplePath -Raw) -replace "`r`n", "`n"
    $envContent = $envContent -replace '(?m)^POSTGRES_PASSWORD=.*', "POSTGRES_PASSWORD=$smokeDbPassword"
    $envContent = $envContent -replace '(?m)^APPLY_MIGRATIONS=.*', 'APPLY_MIGRATIONS=true'
    $envContent = $envContent -replace '(?m)^SEED_DEV_USERS=.*', 'SEED_DEV_USERS=true'
    $envContent = $envContent -replace '(?m)^DEV_SEED_PASSWORD=.*', "DEV_SEED_PASSWORD=$smokeSeedPassword"

    [System.IO.File]::WriteAllText($envPath, $envContent, [System.Text.UTF8Encoding]::new($false))
    $tempEnvWritten = $true

    $postgresUser = 'postgres'
    if ($envContent -match '(?m)^POSTGRES_USER=(.+)$') {
        $postgresUser = $Matches[1].Trim()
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

        if ($script:hasFailure) {
            Write-Output '--- Recent API logs (tail 50) ---'
            $prevEap = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            & docker compose -f $composeFile logs --tail 50 api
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
