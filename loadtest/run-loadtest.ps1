[CmdletBinding()]
param(
    [string]$Duration = '60s',
    [int]$ReadRate = 6,
    [int]$WriteRate = 2,
    [int]$ReplayRate = 1,
    [Alias('SubmissionDrainTimeoutSeconds')]
    [int]$SubmissionDrainMaxSeconds = 900,
    [int]$SubmissionStallTimeoutSeconds = 60,
    [switch]$WithObservability,
    [switch]$LeaveStackRunning
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Net.Http

$repoRoot = Split-Path -Parent $PSScriptRoot
$composeFile = Join-Path $repoRoot 'docker/docker-compose.yml'
$loadtestComposeFile = Join-Path $repoRoot 'docker/docker-compose.loadtest.yml'
$envPath = Join-Path $repoRoot 'docker/.env'
$k6ScriptsDir = Join-Path $repoRoot 'loadtest/k6'
$k6Image = 'grafana/k6:0.55.0@sha256:b24f418fc99a26dd57904c952c03bfaf79462be18508acc45aafa07ff68e7df2'
$apiBaseUrl = 'http://127.0.0.1:8080'
$seededTenantId = '11111111-1111-1111-1111-111111111111'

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

function Read-DotEnvMap {
    param([Parameter(Mandatory = $true)][string]$Path)

    $map = @{}
    foreach ($rawLine in Get-Content -LiteralPath $Path) {
        $line = $rawLine.Trim()
        if ([string]::IsNullOrWhiteSpace($line) -or $line.StartsWith('#')) {
            continue
        }
        $eqIdx = $line.IndexOf('=')
        if ($eqIdx -gt 0) {
            $k = $line.Substring(0, $eqIdx).Trim()
            $v = $line.Substring($eqIdx + 1).Trim()
            $map[$k] = $v
        }
    }
    return $map
}

$pushedLocation = $false
$httpClient = $null
$hadSeedPwdEnv = Test-Path env:DEV_SEED_PASSWORD
$prevSeedPwdEnv = $env:DEV_SEED_PASSWORD
$hadOtlpEnv = Test-Path env:OTEL_EXPORTER_OTLP_ENDPOINT
$prevOtlpEnv = $env:OTEL_EXPORTER_OTLP_ENDPOINT
$composeArgs = @('-f', $composeFile, '-f', $loadtestComposeFile)
if ($WithObservability) {
    $composeArgs = @('-f', $composeFile, '-f', $loadtestComposeFile, '--profile', 'observability')
}

try {
    Push-Location -LiteralPath $repoRoot
    $pushedLocation = $true

    if (-not (Test-Path -LiteralPath $composeFile)) {
        throw "Docker Compose file not found: $composeFile"
    }
    if (-not (Test-Path -LiteralPath $loadtestComposeFile)) {
        throw "Load-test override Compose file not found: $loadtestComposeFile"
    }
    if (-not (Test-Path -LiteralPath $envPath)) {
        throw "Missing $envPath. Copy .env.example to docker/.env with APPLY_MIGRATIONS=true, SEED_DEV_USERS=true, DEV_SEED_PASSWORD, POSTGRES_PASSWORD, RUNTIME_DB_PASSWORD, and MOCK_TTN_API_KEY."
    }

    $dotEnv = Read-DotEnvMap -Path $envPath
    if (-not $dotEnv.ContainsKey('RUNTIME_DB_PASSWORD') -or [string]::IsNullOrWhiteSpace($dotEnv['RUNTIME_DB_PASSWORD'])) {
        throw 'RUNTIME_DB_PASSWORD is missing or empty in docker/.env. Set it before running Compose load tests.'
    }
    $seedPassword = if ($hadSeedPwdEnv -and -not [string]::IsNullOrWhiteSpace($prevSeedPwdEnv)) {
        $prevSeedPwdEnv
    }
    elseif ($dotEnv.ContainsKey('DEV_SEED_PASSWORD') -and -not [string]::IsNullOrWhiteSpace($dotEnv['DEV_SEED_PASSWORD'])) {
        $dotEnv['DEV_SEED_PASSWORD']
    }
    else {
        throw 'DEV_SEED_PASSWORD is not configured in environment or docker/.env.'
    }

    $postgresUser = if ($dotEnv.ContainsKey('POSTGRES_USER') -and -not [string]::IsNullOrWhiteSpace($dotEnv['POSTGRES_USER'])) { $dotEnv['POSTGRES_USER'] } else { 'postgres' }
    $postgresDb = if ($dotEnv.ContainsKey('POSTGRES_DB') -and -not [string]::IsNullOrWhiteSpace($dotEnv['POSTGRES_DB'])) { $dotEnv['POSTGRES_DB'] } else { 'tunisia_einvoicing' }

    if ($WithObservability -and -not $hadOtlpEnv -and -not $dotEnv.ContainsKey('OTEL_EXPORTER_OTLP_ENDPOINT')) {
        $env:OTEL_EXPORTER_OTLP_ENDPOINT = 'http://otel-collector:4317'
    }

    # Verify Docker daemon is reachable
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    & docker info *> $null
    $dockerExit = $LASTEXITCODE
    $ErrorActionPreference = $prevEap
    if ($dockerExit -ne 0) {
        throw 'Docker daemon is not running or inaccessible.'
    }

    Write-Output 'Starting Compose stack with load-test rate-limit override (LOAD TEST ONLY)...'
    $ErrorActionPreference = 'Continue'
    & docker compose @composeArgs up --build -d db mock-ttn api
    $upExit = $LASTEXITCODE
    $ErrorActionPreference = $prevEap
    if ($upExit -ne 0) {
        throw "docker compose up exited with code $upExit"
    }

    if ($WithObservability) {
        $ErrorActionPreference = 'Continue'
        & docker compose @composeArgs up -d otel-lgtm otel-collector
        $obsExit = $LASTEXITCODE
        $ErrorActionPreference = $prevEap
        if ($obsExit -ne 0) {
            throw "docker compose observability profile startup exited with code $obsExit"
        }
        Write-Output 'Observability profile enabled: Grafana UI at http://127.0.0.1:3000'
    }

    $httpClient = [System.Net.Http.HttpClient]::new()
    $httpClient.Timeout = [TimeSpan]::FromSeconds(15)

    $healthy = $false
    for ($i = 1; $i -le 30; $i++) {
        try {
            $resp = $httpClient.GetAsync("$apiBaseUrl/health/ready").GetAwaiter().GetResult()
            $body = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult().Trim()
            $code = [int]$resp.StatusCode
            $resp.Dispose()
            if ($code -eq 200 -and $body -eq 'Healthy') {
                $healthy = $true
                Write-CheckResult -Passed $true -Message "/health/ready returned Healthy after $i attempt(s)"
                break
            }
        }
        catch {
            # Wait for API startup
        }
        Start-Sleep -Seconds 2
    }
    if (-not $healthy) {
        Write-CheckResult -Passed $false -Message '/health/ready did not return Healthy within 60 seconds'
        throw 'API did not become ready.'
    }

    # Resolve Compose bridge network from the running api container so k6 targets http://api:8080 directly (bypassing nginx).
    $ErrorActionPreference = 'Continue'
    $networksRaw = & docker inspect --format '{{range $k,$v := .NetworkSettings.Networks}}{{$k}} {{end}}' tunisia-einvoicing-api
    $inspectExit = $LASTEXITCODE
    $ErrorActionPreference = $prevEap
    if ($inspectExit -ne 0) {
        throw 'Failed to inspect Compose network of tunisia-einvoicing-api container.'
    }
    $composeNetwork = (($networksRaw | Out-String).Trim() -split '\s+')[0]
    if ([string]::IsNullOrWhiteSpace($composeNetwork)) {
        throw 'Could not determine Compose network name from tunisia-einvoicing-api.'
    }

    # Export secret only into child process env via -e VARNAME (never inline on CLI args).
    $env:DEV_SEED_PASSWORD = $seedPassword
    Write-Output "Running k6 load test ($k6Image, network=$composeNetwork, duration=$Duration, read=$ReadRate/s, write=$WriteRate/s, replay=$ReplayRate/s)..."

    $ErrorActionPreference = 'Continue'
    & docker run --rm `
        --network $composeNetwork `
        -v "${k6ScriptsDir}:/scripts:ro" `
        -e BASE_URL=http://api:8080 `
        -e DEV_SEED_PASSWORD `
        -e "LOADTEST_DURATION=$Duration" `
        -e "READ_RATE=$ReadRate" `
        -e "WRITE_RATE=$WriteRate" `
        -e "REPLAY_RATE=$ReplayRate" `
        $k6Image run /scripts/invoice-lifecycle.js
    $k6Exit = $LASTEXITCODE
    $ErrorActionPreference = $prevEap
    Write-CheckResult -Passed ($k6Exit -eq 0) -Message "k6 load test container exited with code $k6Exit (thresholds evaluated inside k6)"

    # -------------------------------------------------------------------------
    # POST-RUN INTEGRITY CHECK 1: Progress-based drain until queue empties.
    # Passes only when pendingOrInFlight reaches 0 AND rejected = 0 AND deadLettered = 0.
    # Fails if pendingOrInFlight does not decrease for -SubmissionStallTimeoutSeconds (default 60s)
    # or if total drain wait exceeds -SubmissionDrainMaxSeconds (default 900s).
    # Note: MockTtnGateway injects deterministic faults on invoice sequence
    # suffixes 9996-9999 (9996=429, 9997=delayed 200, 9998=503x2, 9999=422 reject).
    # -------------------------------------------------------------------------
    $drained = $false
    $drainStalled = $false
    $drainMaxExceeded = $false
    $hasInitialSnapshot = $false
    $initialPending = -1
    $initialTerminalTotal = -1
    $lowestPending = -1
    $pendingOrInFlight = -1
    $succeededCount = -1
    $rejectedCount = -1
    $deadLetteredCount = -1
    $terminalSummary = 'counts unavailable'

    $drainStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $stallStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $nextProgressLogSeconds = 30

    while ($true) {
        $drainSql = @"
SELECT
    COUNT(*) FILTER (WHERE state IN (1, 2)),
    COUNT(*) FILTER (WHERE state = 3),
    COUNT(*) FILTER (WHERE state = 4),
    COUNT(*) FILTER (WHERE state = 5)
FROM submission.submissions
WHERE tenant_id = '$seededTenantId'::uuid;
"@
        $ErrorActionPreference = 'Continue'
        $drainOut = & docker compose -f $composeFile exec -T db psql -U $postgresUser -d $postgresDb -tA -F '|' -c $drainSql
        $psqlExit = $LASTEXITCODE
        $ErrorActionPreference = $prevEap
        if ($psqlExit -eq 0) {
            $parts = (($drainOut | Out-String).Trim()) -split '\|'
            if ($parts.Length -eq 4) {
                $pendingOrInFlight = [long]$parts[0]
                $succeededCount = [long]$parts[1]
                $rejectedCount = [long]$parts[2]
                $deadLetteredCount = [long]$parts[3]
                $terminalTotal = $succeededCount + $rejectedCount + $deadLetteredCount
                $terminalSummary = "succeeded=$succeededCount, rejected=$rejectedCount, deadLettered=$deadLetteredCount"

                if (-not $hasInitialSnapshot) {
                    $hasInitialSnapshot = $true
                    $initialPending = $pendingOrInFlight
                    $initialTerminalTotal = $terminalTotal
                    $lowestPending = $pendingOrInFlight
                    $stallStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
                }
                elseif ($pendingOrInFlight -lt $lowestPending) {
                    $lowestPending = $pendingOrInFlight
                    $stallStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
                }

                if ($pendingOrInFlight -eq 0) {
                    $drained = $true
                    break
                }
            }
        }

        $elapsedProgressSeconds = [int][Math]::Floor($drainStopwatch.Elapsed.TotalSeconds)
        if ($elapsedProgressSeconds -ge $nextProgressLogSeconds) {
            Write-Output "Drain progress (${elapsedProgressSeconds}s elapsed): pendingOrInFlight=$pendingOrInFlight, succeeded=$succeededCount, rejected=$rejectedCount, deadLettered=$deadLetteredCount"
            while ($nextProgressLogSeconds -le $elapsedProgressSeconds) {
                $nextProgressLogSeconds += 30
            }
        }

        if ($stallStopwatch.Elapsed.TotalSeconds -ge $SubmissionStallTimeoutSeconds) {
            $drainStalled = $true
            break
        }

        if ($drainStopwatch.Elapsed.TotalSeconds -ge $SubmissionDrainMaxSeconds) {
            $drainMaxExceeded = $true
            break
        }

        Start-Sleep -Seconds 2
    }

    $drainStopwatch.Stop()
    $stallStopwatch.Stop()

    $drainElapsedSeconds = $drainStopwatch.Elapsed.TotalSeconds
    $drainSecondsRounded = [Math]::Round($drainElapsedSeconds, 2)
    $drainedTerminalCount = if ($hasInitialSnapshot -and $succeededCount -ge 0) {
        [Math]::Max(0, ($succeededCount + $rejectedCount + $deadLetteredCount) - $initialTerminalTotal)
    }
    else {
        0
    }

    $observedRateText = if (-not $hasInitialSnapshot) {
        'n/a'
    }
    elseif ($initialPending -eq 0 -and $drainedTerminalCount -eq 0) {
        'n/a (no remaining backlog at k6 end)'
    }
    elseif ($drainElapsedSeconds -gt 0) {
        [string]::Format([System.Globalization.CultureInfo]::InvariantCulture, '{0:F2}/s', ($drainedTerminalCount / $drainElapsedSeconds))
    }
    else {
        'n/a'
    }

    $drainReason = if ($drainStalled) {
        "stalled with pendingOrInFlight=$pendingOrInFlight for >= ${SubmissionStallTimeoutSeconds}s"
    }
    elseif ($drainMaxExceeded) {
        "exceeded max drain wait ${SubmissionDrainMaxSeconds}s"
    }
    elseif (-not $drained) {
        'did not drain'
    }
    elseif ($rejectedCount -gt 0 -or $deadLetteredCount -gt 0) {
        'non-zero rejected/deadLettered'
    }
    else {
        'clean'
    }

    Write-Output "Drain metrics: backlogAtK6End=$initialPending, drainSeconds=${drainSecondsRounded}s, drainedDuringWindow=$drainedTerminalCount, observedTerminalPerSec=$observedRateText"
    $drainPassed = ($drained -and -not $drainStalled -and -not $drainMaxExceeded -and $pendingOrInFlight -eq 0 -and $rejectedCount -eq 0 -and $deadLetteredCount -eq 0)
    Write-CheckResult -Passed $drainPassed -Message "Submissions progress drain ($drainReason): pendingOrInFlight=$pendingOrInFlight, $terminalSummary, backlogAtK6End=$initialPending, drainSeconds=${drainSecondsRounded}s, observedTerminalPerSec=$observedRateText (mock gateway injects faults on sequence suffixes 9996-9999)"

    # -------------------------------------------------------------------------
    # POST-RUN INTEGRITY CHECK 2: Audit hash chain valid (Auditor -> GET /audit/verify)
    # -------------------------------------------------------------------------
    $auditorToken = $null
    try {
        $loginJson = @{
            email    = 'auditor@tunisia-einvoicing.local'
            password = $seedPassword
        } | ConvertTo-Json -Compress
        $loginContent = [System.Net.Http.StringContent]::new($loginJson, [System.Text.Encoding]::UTF8, 'application/json')
        $loginResp = $httpClient.PostAsync("$apiBaseUrl/api/v1/auth/login", $loginContent).GetAwaiter().GetResult()
        $loginBody = $loginResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $loginStatus = [int]$loginResp.StatusCode
        $loginResp.Dispose()
        $loginContent.Dispose()
        if ($loginStatus -eq 200) {
            $auditorToken = [string]($loginBody | ConvertFrom-Json).accessToken
        }
    }
    catch {
        $auditorToken = $null
    }

    $verifyPassed = $false
    $verifyMsg = 'Auditor login failed before GET /api/v1/audit/verify'
    if (-not [string]::IsNullOrWhiteSpace($auditorToken)) {
        try {
            $verifyReq = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$apiBaseUrl/api/v1/audit/verify")
            $verifyReq.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $auditorToken)
            $verifyResp = $httpClient.SendAsync($verifyReq).GetAwaiter().GetResult()
            $verifyStatus = [int]$verifyResp.StatusCode
            $verifyBody = $verifyResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            $verifyResp.Dispose()
            $verifyReq.Dispose()

            if ($verifyStatus -eq 200) {
                $vObj = $verifyBody | ConvertFrom-Json
                $verifyPassed = ([bool]$vObj.isValid) -and ([long]$vObj.entryCount -gt 0) -and ($null -eq $vObj.brokenSequenceNumber)
                $verifyMsg = "GET /api/v1/audit/verify returned HTTP $verifyStatus (isValid=$($vObj.isValid), entryCount=$($vObj.entryCount), lastSeq=$($vObj.lastSequenceNumber), brokenSeq=$($vObj.brokenSequenceNumber))"
            }
            else {
                $verifyMsg = "GET /api/v1/audit/verify returned HTTP $verifyStatus"
            }
        }
        catch {
            $verifyMsg = "GET /api/v1/audit/verify error: $($_.Exception.Message)"
        }
    }
    Write-CheckResult -Passed $verifyPassed -Message $verifyMsg

    # -------------------------------------------------------------------------
    # POST-RUN INTEGRITY CHECK 3: Gapless & unique issued invoice numbers
    # -------------------------------------------------------------------------
    $gapSql = @"
WITH parsed_invoices AS (
    SELECT
        tenant_id,
        split_part(number, '-', 1) AS series,
        split_part(number, '-', 2)::int AS fiscal_year,
        split_part(number, '-', 3)::int AS seq_num,
        number
    FROM invoicing.invoices
    WHERE tenant_id = '$seededTenantId'::uuid
      AND number IS NOT NULL
),
inv_agg AS (
    SELECT
        tenant_id,
        series,
        fiscal_year,
        COUNT(*)::bigint AS invoice_count,
        COUNT(DISTINCT number)::bigint AS distinct_count,
        MIN(seq_num) AS min_seq,
        MAX(seq_num) AS max_seq
    FROM parsed_invoices
    GROUP BY tenant_id, series, fiscal_year
)
SELECT
    COALESCE(i.series, s.series) AS series,
    COALESCE(i.fiscal_year, s.fiscal_year) AS fiscal_year,
    COALESCE(s.last_value, -1) AS seq_last_value,
    COALESCE(i.invoice_count, 0) AS invoice_count,
    COALESCE(i.distinct_count, 0) AS distinct_count,
    COALESCE(i.min_seq, 0) AS min_seq,
    COALESCE(i.max_seq, 0) AS max_seq
FROM invoicing.number_sequences s
FULL OUTER JOIN inv_agg i
    ON i.tenant_id = s.tenant_id
   AND i.series = s.series
   AND i.fiscal_year = s.fiscal_year
WHERE COALESCE(i.tenant_id, s.tenant_id) = '$seededTenantId'::uuid
ORDER BY 1, 2;
"@
    $ErrorActionPreference = 'Continue'
    $gapLines = & docker compose -f $composeFile exec -T db psql -U $postgresUser -d $postgresDb -tA -F '|' -c $gapSql
    $gapExit = $LASTEXITCODE
    $ErrorActionPreference = $prevEap

    $gapPassed = $false
    $gapSummary = "psql exit=$gapExit"
    if ($gapExit -eq 0) {
        $rows = @($gapLines | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        if ($rows.Count -gt 0) {
            $allGroupsOk = $true
            $details = @()
            foreach ($row in $rows) {
                $cols = $row.Trim() -split '\|'
                if ($cols.Length -ne 7) {
                    $allGroupsOk = $false
                    $details += "unexpected-row('$row')"
                    continue
                }
                $series = $cols[0]
                $yr = $cols[1]
                $seqLast = [long]$cols[2]
                $invCount = [long]$cols[3]
                $distinctCount = [long]$cols[4]
                $minSeq = [long]$cols[5]
                $maxSeq = [long]$cols[6]

                $groupOk = (
                    $invCount -gt 0 -and
                    $invCount -eq $distinctCount -and
                    $minSeq -eq 1 -and
                    $invCount -eq $maxSeq -and
                    $maxSeq -eq $seqLast
                )
                if (-not $groupOk) {
                    $allGroupsOk = $false
                }
                $details += "${series}-${yr}:count=$invCount/distinct=$distinctCount/min=$minSeq/max=$maxSeq/seqLast=$seqLast(ok=$groupOk)"
            }
            $gapPassed = $allGroupsOk
            $gapSummary = ($details -join '; ')
        }
        else {
            $gapSummary = 'no issued invoice rows or number sequences found'
        }
    }
    Write-CheckResult -Passed $gapPassed -Message "Gapless & unique invoice numbering check: $gapSummary"

    if ($script:hasFailure) {
        Write-Output '--- Recent API / Mock TTN logs (tail 40) ---'
        $ErrorActionPreference = 'Continue'
        & docker compose -f $composeFile logs --tail 40 api mock-ttn
        $ErrorActionPreference = $prevEap
    }
}
catch {
    Write-CheckResult -Passed $false -Message "Unhandled error: $($_.Exception.Message)"
}
finally {
    if ($null -ne $httpClient) {
        $httpClient.Dispose()
    }

    if ($hadSeedPwdEnv) { $env:DEV_SEED_PASSWORD = $prevSeedPwdEnv } else { Remove-Item env:DEV_SEED_PASSWORD -ErrorAction SilentlyContinue }
    if ($hadOtlpEnv) { $env:OTEL_EXPORTER_OTLP_ENDPOINT = $prevOtlpEnv } else { Remove-Item env:OTEL_EXPORTER_OTLP_ENDPOINT -ErrorAction SilentlyContinue }

    if (-not $LeaveStackRunning) {
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        & docker compose @composeArgs down -v
        $downExit = $LASTEXITCODE
        $ErrorActionPreference = $prevEap
        if ($downExit -ne 0) {
            Write-CheckResult -Passed $false -Message "docker compose down -v exited with code $downExit"
        }
    }

    if ($pushedLocation) {
        Pop-Location
    }
}

if ($script:hasFailure) {
    exit 1
}

exit 0
