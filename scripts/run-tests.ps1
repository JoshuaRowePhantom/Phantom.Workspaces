param(
    [Parameter()]
    [string] $TestResultsPath = (Join-Path $PSScriptRoot 'test-results.log'),
    [Parameter()]
    [string[]] $TestNames,
    [Parameter()]
    [string] $TestProject,
    # The split-process child attachment scenarios allow 180s for authenticated GUI startup.
    # Blame must outlast that explicit deadline so a slow run reports the real test failure.
    [Parameter()]
    [string] $PerTestHangTimeout = '240s',
    [Parameter()]
    [ValidateSet('full', 'fast')]
    [string] $Mode = 'full',
    [Parameter()]
    [switch] $IncludeWebView,
    # Integration tests exercise real network paths, require a GitHub token with tunnel scope
    # (PHANTOM_INTEGRATION_GITHUB_TOKEN), and may incur dev-tunnel relay costs.  They are excluded
    # by default; pass -IncludeIntegration to opt in.
    [Parameter()]
    [switch] $IncludeIntegration,
    [Parameter()]
    [switch] $NoBuild,
    [Parameter()]
    [switch] $StopOnFirstFailure
)

$ErrorActionPreference = 'Stop'

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
$testTargetPath = if ($TestProject) { (Resolve-Path $TestProject).Path } else { Join-Path $repoRoot 'Phantom.Workspaces.slnx' }

Set-Content -Path $TestResultsPath -Value '' -Encoding utf8

# Dumps belong to the diagnosis/archive workflow, not test-run cleanup.
. (Join-Path $PSScriptRoot 'test-execution-plan.ps1')
. (Join-Path $PSScriptRoot 'Invoke-WithDotNetPathOptOut.ps1')

$dotnetArgs = @(
    'test',
    '--no-restore',
    '--nologo',
    # Serialize the whole solution test run onto a single MSBuild node (issue #1101). `dotnet test`
    # on a solution invokes each test project's VSTest target as part of a parallel MSBuild graph, so
    # by default many test hosts run at once (observed 18 concurrent testhost.exe, with the three
    # headless suites overlapping). The headless Avalonia suites drive the stock single-thread
    # HeadlessUnitTestSession and, under that oversubscribed load, intermittently hit the cross-thread
    # construction race (DefaultRenderLoop.Add -> Dispatcher.VerifyAccess during
    # EnsureIsolatedApplication). Avalonia documents that concurrent execution against a shared
    # headless application is unsupported, so parallelism must be disabled at the run level — the
    # per-assembly CollectionBehavior only serializes tests WITHIN one assembly, not across assemblies
    # or against machine load. -maxcpucount:1 forces MSBuild to build and run one project at a time,
    # guaranteeing a single test host at any moment.
    '-maxcpucount:1',
    '-v',
    'minimal',
    '--logger',
    'trx'
)

if ($NoBuild)
{
    $dotnetArgs += '--no-build'
}

$filterClauses = @()
if ($TestNames -and $TestNames.Count -gt 0)
{
    $nameFilter = ($TestNames | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
    $filterClauses += "($nameFilter)"
}

if ($Mode -eq 'fast')
{
    if (-not $TestNames -or $TestNames.Count -eq 0)
    {
        # RequiresLocalConsole: tests that assert on captured cmd.exe/pwsh output content
        # via the ConPTY output pipe. On GitHub-hosted windows-latest the ConPTY output
        # renders zero bytes (input works, child runs, but no output is emitted), so these
        # tests deterministically fail there. They still run under -Mode full locally and
        # in local stability, where ConPTY renders normally. Tracked by #1283.
        $filterClauses += 'Category!=SlowDocker & Category!=SlowGit & Category!=Integration & Category!=WebView & Category!=SlowLayout & Category!=RequiresLocalConsole'
    }
    else
    {
        $filterClauses += '(Category!=SlowGit)'
        $filterClauses += '(Category!=SlowDocker)'
    }
}

# WebView integration tests require a real desktop browser host (native WebView2) and are
# excluded by default. Run them with -IncludeWebView (or by targeting them with -TestNames)
# whenever you touch WebView/browser-hosted rendering code.
if ($Mode -ne 'fast' -and -not $IncludeWebView -and (-not $TestNames -or $TestNames.Count -eq 0))
{
    $filterClauses += '(Category!=WebView)'
}

# Integration tests require network access, a valid GitHub token with tunnel scope
# (PHANTOM_INTEGRATION_GITHUB_TOKEN), and may incur dev-tunnel relay costs.  Excluded by default.
if ($Mode -ne 'fast' -and -not $IncludeIntegration -and (-not $TestNames -or $TestNames.Count -eq 0))
{
    $filterClauses += '(Category!=Integration)'
}

if ($IncludeIntegration)
{
    Write-Warning @'
Integration tests are enabled.

WARNING: Integration tests require network access, a valid GitHub token with tunnel scope
(PHANTOM_INTEGRATION_GITHUB_TOKEN), and may incur dev-tunnel relay costs. Press Ctrl+C to abort.
'@
    Start-Sleep -Seconds 5
}

$executionPlan = @(Get-TestExecutionPlan -Target $testTargetPath -Filter ($filterClauses -join '&') `
    -TestNames $TestNames -Mode $Mode -PerTestHangTimeout $PerTestHangTimeout -RepositoryRoot $repoRoot)

# Restore once, up front, so the subsequent `dotnet test --no-restore` build works from a
# deterministic project.assets.json. Skipping this (relying on whatever restore happened to run
# last) is what allowed a parallel --no-restore build to intermittently drop a configuration-
# conditional PackageReference and silently skip a whole test project (see #1050). When -NoBuild
# is set the projects are already built, so no restore is needed.
if (-not $NoBuild)
{
    $restoreOutput = Invoke-WithDotNetPathOptOut { & dotnet restore $testTargetPath --nologo 2>&1 }
    if ($LASTEXITCODE -ne 0)
    {
        $restoreOutput | ForEach-Object { $_.ToString() } | Set-Content -Path $TestResultsPath -Encoding utf8
        Write-Host 'FAIL: dotnet restore failed — see test-results.log'
        $restoreOutput | ForEach-Object { Write-Host $_ }
        exit 1
    }
}

$runStart = Get-Date
# Preserve progress in the uploaded log even if CI terminates a long-running test host.
$dotnetExitCode = 0
foreach ($partition in $executionPlan)
{
    "=== Test partition: $($partition.Name); watchdog: $($partition.HangTimeout) ===" |
        Add-Content -Path $TestResultsPath -Encoding utf8
    $partitionArgs = @($dotnetArgs) + @($partition.Target, '--blame-hang', '--blame-hang-timeout', $partition.HangTimeout)
    if ($partition.Filter) { $partitionArgs += @('--filter', $partition.Filter) }
    if ($StopOnFirstFailure) { $partitionArgs += @('--', 'xUnit.StopOnFail=true', 'xUnit.PrintMaxStringLength=0') }
    Invoke-WithDotNetPathOptOut { & dotnet @partitionArgs 2>&1 } |
        Tee-Object -FilePath $TestResultsPath -Append | Out-Null
    if ($LASTEXITCODE -ne 0)
    {
        $dotnetExitCode = $LASTEXITCODE
        if ($StopOnFirstFailure)
        {
            "Stopped after failed partition '$($partition.Name)'; later partitions were not started." |
                Add-Content -Path $TestResultsPath -Encoding utf8
            break
        }
    }
}
$rawOutput = Get-Content -Path $TestResultsPath

# Write full dotnet output to log before TRX parsing
$cleanOutput = $rawOutput | ForEach-Object {
    $_.ToString().Replace("`r`n", "`n").Replace("`r", "`n")
} | ForEach-Object {
    ($_ -replace '\(\d+(\.\d+)?s\)', '') -replace 'duration:\s*\d+(\.\d+)?s', 'duration: <omitted>'
}

$cleanOutput | Set-Content -Path $TestResultsPath -Encoding utf8

# Only originals reported by these invocations are results; diagnostic attachment/archive
# copies may have new timestamps but must never inflate acceptance counts.
$trxFiles = @($rawOutput | ForEach-Object {
    if ($_ -match '^\s*Results File:\s*(.+\.trx)\s*$') { $Matches[1].Trim() }
} | Select-Object -Unique | ForEach-Object { Get-Item -LiteralPath $_ })

$failures = @()
$totalExecuted = 0
$totalPassed = 0
$totalFailed = 0
$benignAbortsDetected = $false

# Detect projects that failed to BUILD. Under `dotnet test --no-restore`, a project that fails
# to compile produces no TRX and its entire test assembly is silently skipped while dotnet still
# exits non-zero. Surface this as a distinct, loud failure (rather than a generic "unexpected exit
# code") so a build-time skip can never be mistaken for — or mask — a normal test result (#1050).
$buildErrorLines = $rawOutput |
    ForEach-Object { $_.ToString() } |
    Where-Object { $_ -match ': error ' -or $_ -match 'Build FAILED' }
if ($buildErrorLines)
{
    $errorBlock = ($buildErrorLines | Select-Object -First 30) -join "`n  "
    $failures += "FAIL: BUILD FAILED — one or more projects did not compile; a test project may have been silently skipped:`n  $errorBlock"
}

# Check if any TRX files were produced
if (-not $trxFiles -or $trxFiles.Count -eq 0)
{
    $failures += "FAIL: No TRX output files were produced"
}
else
{
    # Parse each TRX file
    foreach ($trxFile in $trxFiles)
    {
        $xml = [xml](Get-Content $trxFile.FullName -Raw)
        $run = $xml.TestRun
        $trxOutcome = $run.ResultSummary.outcome
        $counters = $run.ResultSummary.Counters
        $total = [int]$counters.total
        $executed = [int]$counters.executed
        $passed = [int]$counters.passed
        $failed = [int]$counters.failed
        $assembly = [System.IO.Path]::GetFileNameWithoutExtension($trxFile.Name)

        $totalExecuted += $executed
        $totalPassed += $passed
        $totalFailed += $failed

        # Apply failure rules
        if ($trxOutcome -eq 'Aborted')
        {
            if ($total -gt 0)
            {
                # Crashed mid-run
                $failures += "FAIL [$assembly]: test host aborted with $total tests started"
            }
            elseif ($total -eq 0)
            {
                # Check if this is the benign empty-match crash
                $emptyMatchPattern = 'Could not find files for the given pattern'
                $isBenignEmptyMatch = $rawOutput | Where-Object { $_ -match $emptyMatchPattern }
                
                if (-not $isBenignEmptyMatch)
                {
                    # Unknown abort reason
                    $failures += "FAIL [$assembly]: test host aborted (reason unknown)"
                }
                else
                {
                    # Track that we found a benign abort
                    $benignAbortsDetected = $true
                }
            }
        }

        if ($trxOutcome -eq 'Failed' -and $failed -eq 0)
        {
            # Test run marked as failed but no individual tests failed - this is a crash
            $failures += "FAIL [$assembly]: test host crashed (outcome=Failed but no test failures)"
        }

        if ($failed -gt 0)
        {
            # Collect failing test names
            $failingTests = $run.Results.UnitTestResult | Where-Object { $_.outcome -eq 'Failed' } | ForEach-Object { $_.testName }
            $testList = $failingTests -join "`n  "
            $failures += "FAIL [$assembly]: $failed test(s) failed:`n  $testList"
        }
    }
}

# Check if no tests were executed
if ($totalExecuted -eq 0)
{
    $failures += "FAIL: No tests were executed"
}

# Check if dotnet exit code is non-zero and unexplained
# If we detected benign aborts and dotnet exited with code 1, that's expected - don't fail
if ($dotnetExitCode -ne 0 -and $failures.Count -eq 0 -and
    -not ($executionPlan.Count -eq 1 -and $dotnetExitCode -eq 1 -and $benignAbortsDetected))
{
    $failures += "FAIL: dotnet test exited with code $dotnetExitCode (unexpected)"
}

# Emit summary block
$summary = @"

=== Test Run Summary ===
Executed : $totalExecuted
Passed   : $totalPassed
Failed   : $totalFailed
"@

Write-Host $summary
Add-Content -Path $TestResultsPath -Value $summary -Encoding utf8

# Exit with appropriate code
if ($failures.Count -gt 0)
{
    $failures | ForEach-Object { Write-Host $_ }
    exit 1
}

exit 0
