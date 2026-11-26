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
        $tableCheckSql = "SELECT to_regclass('invoicing.invoices') IS NOT NULL AND to_regclass('taxation.vat_rates') IS NOT NULL AND to_regclass('audit.audit_logs') IS NOT NULL AND to_regclass('identity.users') IS NOT NULL"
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
