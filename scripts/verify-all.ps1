[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$solutionPath = Join-Path $repoRoot 'TunisiaEInvoicing.sln'
$webDir = Join-Path $repoRoot 'src/Web/tunisia-einvoicing-web'
$smokeScriptPath = Join-Path $PSScriptRoot 'smoke-test.ps1'

$tempRoot = if (-not [string]::IsNullOrWhiteSpace($env:TEMP)) {
    $env:TEMP
}
else {
    [System.IO.Path]::GetTempPath()
}

$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$smokeLogPath = Join-Path $tempRoot ("tunisia-einvoicing-smoke-$timestamp.log")
$trxDir = Join-Path $tempRoot ("tunisia-einvoicing-trx-$timestamp-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))

$stepOrder = @(
    'Node.js / fnm (>= 26.0.0)',
    'dotnet restore',
    'dotnet list package --vulnerable --include-transitive',
    'dotnet format --verify-no-changes',
    'Docker daemon check (docker info)',
    'dotnet test',
    'Web: npm ci',
    'Web: npm run api:types:check',
    'Web: npm run test:codegen',
    'Web: npm run lint',
    'Web: npm test',
    'Web: npm run build',
    'Web: npm audit --audit-level=high',
    'Smoke test (scripts/smoke-test.ps1)'
)

$script:stepStates = [ordered]@{}
foreach ($stepName in $stepOrder) {
    $script:stepStates[$stepName] = [PSCustomObject]@{
        Status = 'SKIPPED'
        Detail = ''
    }
}

$script:npmExecutable = $null
$script:hasFailed = $false

$hadOriginalPath = Test-Path env:PATH
$originalPath = $env:PATH
$hadOriginalDotnetUiLang = Test-Path env:DOTNET_CLI_UI_LANGUAGE
$originalDotnetUiLang = $env:DOTNET_CLI_UI_LANGUAGE
$pushedLocation = $false

function Invoke-LoggedCommand {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter()][string[]]$Arguments = @(),
        [Parameter()][string]$WorkingDirectory = $null,
        [Parameter()][string]$LogFilePath = $null,
        [Parameter()][switch]$Quiet
    )

    if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
        Push-Location -LiteralPath $WorkingDirectory
    }

    $streamWriter = $null
    $prevEap = $ErrorActionPreference
    try {
        if (-not [string]::IsNullOrWhiteSpace($LogFilePath)) {
            $logParent = Split-Path -Parent $LogFilePath
            if (-not [string]::IsNullOrWhiteSpace($logParent) -and -not (Test-Path -LiteralPath $logParent)) {
                New-Item -ItemType Directory -Path $logParent -Force | Out-Null
            }
            $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
            $streamWriter = [System.IO.StreamWriter]::new($LogFilePath, $false, $utf8NoBom)
        }

        $lines = [System.Collections.Generic.List[string]]::new()
        $ErrorActionPreference = 'Continue'
        & $FilePath @Arguments 2>&1 | ForEach-Object {
            $text = if ($_ -is [System.Management.Automation.ErrorRecord]) {
                $_.Exception.Message
            }
            else {
                [string]$_
            }
            $lines.Add($text)
            if ($null -ne $streamWriter) {
                $streamWriter.WriteLine($text)
            }
            if (-not $Quiet) {
                [Console]::Out.WriteLine($text)
            }
        }
        $exitCode = if ($null -eq $LASTEXITCODE) { 0 } else { [int]$LASTEXITCODE }

        return [PSCustomObject]@{
            ExitCode = $exitCode
            Lines    = $lines.ToArray()
            Output   = ($lines -join [Environment]::NewLine)
        }
    }
    finally {
        $ErrorActionPreference = $prevEap
        if ($null -ne $streamWriter) {
            $streamWriter.Dispose()
        }
        if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
            Pop-Location
        }
    }
}

function Invoke-Step {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][scriptblock]$Action
    )

    [Console]::Out.WriteLine('')
    [Console]::Out.WriteLine("=== [$Name] ===")
    try {
        $detail = & $Action
        $detailText = if ($null -eq $detail) { '' } else { ([string]$detail).Trim() }
        $script:stepStates[$Name] = [PSCustomObject]@{
            Status = 'PASS'
            Detail = $detailText
        }
        [Console]::Out.WriteLine("PASS: $Name$(if ($detailText) { " ($detailText)" } else { '' })")
    }
    catch {
        $errMsg = $_.Exception.Message
        $script:stepStates[$Name] = [PSCustomObject]@{
            Status = 'FAIL'
            Detail = $errMsg
        }
        $script:hasFailed = $true
        [Console]::Out.WriteLine("FAIL: $Name - $errMsg")
        throw
    }
}

function Invoke-WebNpmStep {
    param(
        [Parameter(Mandatory = $true)][string]$StepName,
        [Parameter(Mandatory = $true)][string[]]$NpmArgs,
        [Parameter()][scriptblock]$OnSuccessDetail = $null
    )

    Invoke-Step -Name $StepName -Action {
        if ([string]::IsNullOrWhiteSpace($script:npmExecutable)) {
            throw 'npm executable was not resolved during the Node.js check.'
        }

        $res = Invoke-LoggedCommand -FilePath $script:npmExecutable -Arguments $NpmArgs -WorkingDirectory $webDir
        if ($res.ExitCode -ne 0) {
            throw "npm $($NpmArgs -join ' ') exited with code $($res.ExitCode)."
        }

        if ($null -ne $OnSuccessDetail) {
            return (& $OnSuccessDetail $res)
        }

        return ''
    }
}

function Write-VerificationSummary {
    [Console]::Out.WriteLine('')
    [Console]::Out.WriteLine('========================================================================')
    [Console]::Out.WriteLine('VERIFICATION SUMMARY')
    [Console]::Out.WriteLine('========================================================================')

    foreach ($entry in $script:stepStates.GetEnumerator()) {
        $status = $entry.Value.Status.PadRight(7)
        $detail = if ([string]::IsNullOrWhiteSpace($entry.Value.Detail)) { '' } else { " - $($entry.Value.Detail)" }
        [Console]::Out.WriteLine("$status | $($entry.Key)$detail")
    }

    [Console]::Out.WriteLine('------------------------------------------------------------------------')
    if ($script:hasFailed) {
        [Console]::Out.WriteLine('OVERALL RESULT: FAIL (stopped at first failure)')
    }
    else {
        [Console]::Out.WriteLine('OVERALL RESULT: PASS')
    }
    [Console]::Out.WriteLine("Smoke log path (when smoke test runs): $smokeLogPath")
    [Console]::Out.WriteLine('========================================================================')
}

try {
    Push-Location -LiteralPath $repoRoot
    $pushedLocation = $true
    $env:DOTNET_CLI_UI_LANGUAGE = 'en'

    # 1. Node toolchain (fnm env + fnm use 26.15.0 if fnm exists; verify node -v >= 26.0.0)
    Invoke-Step -Name 'Node.js / fnm (>= 26.0.0)' -Action {
        $fnmCmd = Get-Command fnm -ErrorAction SilentlyContinue
        if ($null -ne $fnmCmd) {
            $fnmEnvRes = Invoke-LoggedCommand -FilePath $fnmCmd.Source -Arguments @('env', '--shell', 'powershell') -Quiet
            if ($fnmEnvRes.ExitCode -ne 0) {
                throw "fnm env --shell powershell exited with code $($fnmEnvRes.ExitCode): $($fnmEnvRes.Output)"
            }
            if (-not [string]::IsNullOrWhiteSpace($fnmEnvRes.Output)) {
                Invoke-Expression $fnmEnvRes.Output
            }

            $fnmUseRes = Invoke-LoggedCommand -FilePath $fnmCmd.Source -Arguments @('use', '26.15.0')
            if ($fnmUseRes.ExitCode -ne 0) {
                throw "fnm use 26.15.0 failed with exit code $($fnmUseRes.ExitCode). Install Node 26.15.0 with 'fnm install 26.15.0'."
            }
        }

        $nodeCmd = Get-Command node -ErrorAction SilentlyContinue
        if ($null -eq $nodeCmd) {
            throw 'Node.js >= 26.0.0 is required, but "node" was not found on PATH.'
        }

        $nodeVerRes = Invoke-LoggedCommand -FilePath $nodeCmd.Source -Arguments @('-v') -Quiet
        if ($nodeVerRes.ExitCode -ne 0) {
            throw "node -v failed with exit code $($nodeVerRes.ExitCode)."
        }

        $nodeVerRaw = $nodeVerRes.Output.Trim()
        if ($nodeVerRaw -notmatch '^v?(\d+)\.(\d+)\.(\d+)(?:[-+].*)?$') {
            throw "Unrecognized Node.js version '$nodeVerRaw' from 'node -v'. Expected Node.js >= 26.0.0."
        }

        $parsedVersion = [version]::new([int]$Matches[1], [int]$Matches[2], [int]$Matches[3])
        if ($parsedVersion -lt [version]'26.0.0') {
            throw "Node.js >= 26.0.0 is required, found $nodeVerRaw at $($nodeCmd.Source). Activate Node 26 LTS (e.g., 'fnm install 26.15.0 && fnm use 26.15.0')."
        }

        $npmCmd = Get-Command npm -ErrorAction SilentlyContinue
        if ($null -eq $npmCmd) {
            throw 'npm executable not found on PATH after configuring Node.js.'
        }
        $script:npmExecutable = $npmCmd.Source

        return "node $nodeVerRaw ($($nodeCmd.Source))"
    }

    # 2. dotnet restore
    Invoke-Step -Name 'dotnet restore' -Action {
        if (-not (Test-Path -LiteralPath $solutionPath)) {
            throw "Solution not found: $solutionPath"
        }
        $res = Invoke-LoggedCommand -FilePath 'dotnet' -Arguments @('restore', $solutionPath)
        if ($res.ExitCode -ne 0) {
            throw "dotnet restore exited with code $($res.ExitCode)."
        }
        return 'restored TunisiaEInvoicing.sln'
    }

    # 3. dotnet vulnerable package scan
    Invoke-Step -Name 'dotnet list package --vulnerable --include-transitive' -Action {
        $res = Invoke-LoggedCommand -FilePath 'dotnet' -Arguments @('list', $solutionPath, 'package', '--vulnerable', '--include-transitive')
        if ($res.ExitCode -ne 0) {
            throw "dotnet list package --vulnerable exited with code $($res.ExitCode)."
        }

        if ($res.Output -match '(?im)(has the following vulnerable packages|has vulnerable packages|^\s*>\s+\S+.*(Low|Moderate|High|Critical)|https?://github\.com/advisories/|GHSA-)') {
            throw 'Vulnerable NuGet package(s) detected in dependency graph.'
        }

        $cleanCount = [regex]::Matches($res.Output, '(?im)has no vulnerable packages').Count
        if ($cleanCount -eq 0) {
            throw 'Vulnerability scan did not report any project as clean (possible restore or NuGet source failure).'
        }

        return "$cleanCount project(s) clean, 0 vulnerable"
    }

    # 4. dotnet format --verify-no-changes
    Invoke-Step -Name 'dotnet format --verify-no-changes' -Action {
        $res = Invoke-LoggedCommand -FilePath 'dotnet' -Arguments @('format', $solutionPath, '--verify-no-changes', '--no-restore')
        if ($res.ExitCode -ne 0) {
            throw "dotnet format --verify-no-changes exited with code $($res.ExitCode)."
        }
        return '0 formatting changes required'
    }

    # 5. Docker daemon check before Docker-dependent steps (Testcontainers in dotnet test & Compose smoke test)
    Invoke-Step -Name 'Docker daemon check (docker info)' -Action {
        $dockerCmd = Get-Command docker -ErrorAction SilentlyContinue
        if ($null -eq $dockerCmd) {
            throw 'Docker CLI ("docker") was not found on PATH. Start Docker Desktop / Docker Engine before running integration and smoke tests.'
        }

        $res = Invoke-LoggedCommand -FilePath $dockerCmd.Source -Arguments @('info', '--format', 'Server {{.ServerVersion}} ({{.OSType}}/{{.Architecture}})')
        if ($res.ExitCode -ne 0) {
            throw "Docker daemon is not running or inaccessible (docker info exited with code $($res.ExitCode)). Start Docker Desktop / Docker Engine and retry."
        }
        return $res.Output.Trim()
    }

    # 6. dotnet test (print total)
    Invoke-Step -Name 'dotnet test' -Action {
        New-Item -ItemType Directory -Path $trxDir -Force | Out-Null
        $res = Invoke-LoggedCommand -FilePath 'dotnet' -Arguments @(
            'test', $solutionPath,
            '-c', 'Release',
            '--no-restore',
            '--verbosity', 'normal',
            '--results-directory', $trxDir,
            '--logger', 'trx'
        )
        if ($res.ExitCode -ne 0) {
            throw "dotnet test exited with code $($res.ExitCode)."
        }

        $totalPassed = 0
        $totalFailed = 0
        $totalSkipped = 0
        $totalAll = 0
        $projectCount = 0

        $summaryMatches = [regex]::Matches(
            $res.Output,
            '(?m)^(Passed|Failed)!\s*-\s*Failed:\s*(\d+),\s*Passed:\s*(\d+),\s*Skipped:\s*(\d+),\s*Total:\s*(\d+)'
        )
        if ($summaryMatches.Count -gt 0) {
            foreach ($m in $summaryMatches) {
                $totalFailed += [int]$m.Groups[2].Value
                $totalPassed += [int]$m.Groups[3].Value
                $totalSkipped += [int]$m.Groups[4].Value
                $totalAll += [int]$m.Groups[5].Value
                $projectCount++
            }
        }
        elseif (Test-Path -LiteralPath $trxDir) {
            $trxFiles = Get-ChildItem -LiteralPath $trxDir -Filter '*.trx' -Recurse -File
            foreach ($trx in $trxFiles) {
                [xml]$trxXml = Get-Content -LiteralPath $trx.FullName -Raw
                $ns = [System.Xml.XmlNamespaceManager]::new($trxXml.NameTable)
                $ns.AddNamespace('t', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
                $counters = $trxXml.SelectSingleNode('//t:ResultSummary/t:Counters', $ns)
                if ($null -ne $counters) {
                    $t = [int]$counters.GetAttribute('total')
                    $p = [int]$counters.GetAttribute('passed')
                    $f = [int]$counters.GetAttribute('failed')
                    $totalAll += $t
                    $totalPassed += $p
                    $totalFailed += $f
                    $totalSkipped += [Math]::Max(0, $t - $p - $f)
                    $projectCount++
                }
            }
        }

        if ($totalAll -eq 0) {
            throw 'dotnet test reported 0 tests executed.'
        }
        if ($totalFailed -gt 0) {
            throw "dotnet test reported $totalFailed failed test(s) out of $totalAll."
        }

        $totalSummary = "$totalPassed passed, $totalFailed failed, $totalSkipped skipped, $totalAll total across $projectCount project(s)"
        [Console]::Out.WriteLine("TOTAL DOTNET TESTS: $totalSummary")
        return $totalSummary
    }

    # 7-13. Web UI checks (Playwright intentionally excluded)
    Invoke-WebNpmStep -StepName 'Web: npm ci' -NpmArgs @('ci')
    Invoke-WebNpmStep -StepName 'Web: npm run api:types:check' -NpmArgs @('run', 'api:types:check')
    Invoke-WebNpmStep -StepName 'Web: npm run test:codegen' -NpmArgs @('run', 'test:codegen')
    Invoke-WebNpmStep -StepName 'Web: npm run lint' -NpmArgs @('run', 'lint')
    Invoke-WebNpmStep -StepName 'Web: npm test' -NpmArgs @('test')
    Invoke-WebNpmStep -StepName 'Web: npm run build' -NpmArgs @('run', 'build')
    Invoke-WebNpmStep -StepName 'Web: npm audit --audit-level=high' -NpmArgs @('audit', '--audit-level=high')

    # 14. Compose smoke test (save output to $env:TEMP log file; check exit code)
    Invoke-Step -Name 'Smoke test (scripts/smoke-test.ps1)' -Action {
        if (-not (Test-Path -LiteralPath $smokeScriptPath)) {
            throw "Smoke test script not found: $smokeScriptPath"
        }

        $dockerCheck = Invoke-LoggedCommand -FilePath 'docker' -Arguments @('info', '--format', 'Server {{.ServerVersion}}') -Quiet
        if ($dockerCheck.ExitCode -ne 0) {
            throw "Docker daemon is not reachable before smoke test (docker info exited with code $($dockerCheck.ExitCode))."
        }

        $psExe = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell.exe' }
        [Console]::Out.WriteLine("Writing smoke test output to: $smokeLogPath")
        $smokeRes = Invoke-LoggedCommand `
            -FilePath $psExe `
            -Arguments @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $smokeScriptPath) `
            -WorkingDirectory $repoRoot `
            -LogFilePath $smokeLogPath

        if ($smokeRes.ExitCode -ne 0) {
            throw "scripts/smoke-test.ps1 exited with code $($smokeRes.ExitCode). See log: $smokeLogPath"
        }

        $passCount = [regex]::Matches($smokeRes.Output, '(?m)^PASS:').Count
        return "$passCount PASS checks; log: $smokeLogPath"
    }
}
catch {
    if (-not $script:hasFailed) {
        $script:hasFailed = $true
        [Console]::Out.WriteLine("FAIL: Unexpected error - $($_.Exception.Message)")
    }
}
finally {
    if (Test-Path -LiteralPath $trxDir) {
        Remove-Item -LiteralPath $trxDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    if ($hadOriginalPath) {
        $env:PATH = $originalPath
    }
    if ($hadOriginalDotnetUiLang) {
        $env:DOTNET_CLI_UI_LANGUAGE = $originalDotnetUiLang
    }
    else {
        Remove-Item env:DOTNET_CLI_UI_LANGUAGE -ErrorAction SilentlyContinue
    }

    if ($pushedLocation) {
        Pop-Location
    }

    Write-VerificationSummary
}

if ($script:hasFailed) {
    exit 1
}

exit 0
