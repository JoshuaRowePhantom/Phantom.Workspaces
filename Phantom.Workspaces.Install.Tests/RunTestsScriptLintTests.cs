namespace Phantom.Workspaces.Install.Tests;

/// <summary>
/// Lints <c>scripts/run-tests.ps1</c> to ensure the crash-detection guard is present.
/// Addresses issue #433 (missing guard from #147) and #378 (TRX-based crash detection).
/// </summary>
public sealed class RunTestsScriptLintTests
{
    private static string ScriptContent { get; } = File.ReadAllText(
        Path.Combine(FindRepositoryRoot().FullName, "scripts", "run-tests.ps1"));

    [Fact]
    public void RunTestsScript_ContainsCrashDetectionGuard_TrxLogger()
    {
        Assert.Contains("--logger", ScriptContent);
        Assert.Contains("trx", ScriptContent);
    }

    [Fact]
    public void RunTestsScript_ContainsCrashDetectionGuard_TrxParsing()
    {
        Assert.Contains("Results File:", ScriptContent);
        Assert.Contains("Select-Object -Unique", ScriptContent);
        Assert.Contains("$trxOutcome", ScriptContent);
    }

    [Fact]
    public void RunTestsScript_PreservesDiagnosticDumps()
    {
        Assert.DoesNotContain("Remove-Item", ScriptContent);
        Assert.Contains("test-execution-plan.ps1", ScriptContent);
    }

    [Theory]
    [InlineData(0, "Only explicit owned job process IDs")]
    [InlineData(int.MaxValue, "Owned command exited before native evidence capture")]
    public async Task NativeEvidence_ReportsInvalidOrExitedTargetsWithoutDumpingOthers(
        int processId, string message)
    {
        await using var fixture = new MxcRepositoryTestSupport.TestDirectory();
        var error = await Assert.ThrowsAsync<IOException>(() =>
            NativeTimeoutEvidence.CaptureAsync([processId], "synthetic missing target",
                fixture.Path, CancellationToken.None));
        Assert.Contains(message, error.Message);
        Assert.Empty(Directory.GetFiles(fixture.Path, "*.dmp"));
        if (processId != 0)
            Assert.True(File.Exists(Path.Combine(fixture.Path, "processes.json")));
    }

    [Theory]
    [InlineData("Completed", 3, 3, 0, 0, false, false, 0, false)]
    [InlineData("Failed", 3, 2, 1, 1, false, false, 1, false)]
    [InlineData("Failed", 3, 3, 0, 1, false, false, 1, false)]
    [InlineData("Aborted", 3, 3, 0, 1, false, false, 1, false)]
    [InlineData("Aborted", 0, 0, 0, 1, false, false, 1, false)]
    [InlineData("Aborted", 0, 0, 0, 1, true, false, 1, false)]
    [InlineData("Completed", 3, 3, 0, 0, false, true, 1, false)]
    [InlineData("Failed", 3, 2, 1, 1, false, false, 1, true)]
    [InlineData("Completed", 3, 3, 0, 0, false, false, 0, true)]
    public async Task StockRunner_AccountsOnlyEmittedOriginalsAndFailsClosed(
        string outcome, int executed, int passed, int failed, int nativeExit,
        bool benignEmptyMatch, bool buildError, int expectedExit, bool stopOnFirstFailure)
    {
        var repository = FindRepositoryRoot().FullName;
        var fixture = Path.Combine(repository, "artifacts", $"synthetic-runner-{Guid.NewGuid():N}");
        var checkout = Path.Combine(fixture, "checkout");
        var scratch = Path.Combine(fixture, "scratch");
        Directory.CreateDirectory(scratch);
        // The broker rejects scratch inside its checkout. Mirror just its inputs so this
        // synthetic child can put scratch beside the mirror without changing the test host.
        foreach (var file in new[]
        {
            "Phantom.Workspaces.slnx",
            Path.Combine("Phantom.Workspaces.Testing.Storage", "TestStorageBroker.cs"),
            Path.Combine("scripts", "Import-TestStorageBroker.ps1"),
            Path.Combine("scripts", "Invoke-TestStorageScenario.ps1"),
        })
        {
            var destination = Path.Combine(checkout, file);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(repository, file), destination);
        }
        var skippedColdPartition = stopOnFirstFailure && nativeExit != 0;
        var coldCount = skippedColdPartition ? 0 : 1;
        var harness = Path.Combine(fixture, "synthetic-dotnet-harness.ps1");
        File.WriteAllText(harness, $$"""
            param($repository, $binary, [switch] $RetainEvidence)
            $ErrorActionPreference = 'Stop'
            $env:TEMP = $env:TMP = $env:TMPDIR = Join-Path $PSScriptRoot 'scratch'
            Get-ChildItem Env:PHANTOM_TEST_STORAGE_* | Remove-Item
            Set-Location (Join-Path $PSScriptRoot 'checkout')
            $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'true'
            function Write-Trx($path, $outcome, $executed, $passed, $failed) {
                $result = if ($failed -eq 0) { 'Passed' } else { 'Failed' }
                Set-Content -LiteralPath $path -Value (
                    "<TestRun><Results><UnitTestResult testName=`"synthetic`" outcome=`"$result`" /></Results>" +
                    "<ResultSummary outcome=`"$outcome`"><Counters total=`"$executed`" executed=`"$executed`" passed=`"$passed`" failed=`"$failed`" /></ResultSummary></TestRun>")
            }
            function Invoke-RunnerFixture($storage) {
                $ordinary = $storage.GetPath('ordinary.trx')
                $cold = $storage.GetPath('cold.trx')
                $archive = $storage.GetPath('archival-copy.trx')
                $dump = $storage.GetPath('diagnostic-sentinel.dmp')
                $log = $storage.GetPath('synthetic-runner.log')
                Write-Trx $ordinary '{{outcome}}' {{executed}} {{passed}} {{failed}}
                Write-Trx $cold 'Completed' 1 1 0
                Write-Trx $archive 'Completed' 999 999 0
                (Get-Item -LiteralPath $archive).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(1)
                Set-Content -LiteralPath $dump -Value 'synthetic preservation sentinel, not a native dump'
                function global:dotnet {
                    if ($env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -ne 'false') { throw 'Runner lost PATH opt-out' }
                    if ($args -contains 'xUnit.StopOnFail=true') { 'synthetic fail-fast enabled' }
                    if (($args -join ' ') -like '*FullyQualifiedName!=*') {
                        "Results File: $ordinary"
                        "Results File: $ordinary"
                        {{(benignEmptyMatch ? "'Could not find files for the given pattern'" : "")}}
                        {{(buildError ? "'synthetic.cs: error CS0000: synthetic build error'" : "")}}
                        $global:LASTEXITCODE = {{nativeExit}}
                    } else {
                        "Results File: $cold"
                        $global:LASTEXITCODE = 0
                    }
                }
                $script = Join-Path $repository 'scripts\run-tests.ps1'
                $target = Join-Path $repository 'Phantom.Workspaces.Install.Tests\Phantom.Workspaces.Install.Tests.csproj'
                $runnerOutput = & $script -NoBuild -Mode full -TestProject $target -TestResultsPath $log {{(stopOnFirstFailure ? "-StopOnFirstFailure" : "")}} 6>&1
                if ($LASTEXITCODE -ne {{expectedExit}}) { throw "Unexpected runner exit: $LASTEXITCODE; $runnerOutput" }
                $output = Get-Content -LiteralPath $log -Raw
                if ($output.Contains('synthetic fail-fast enabled') -ne ${{stopOnFirstFailure.ToString().ToLowerInvariant()}} -or
                    $output.Contains('later partitions were not started') -ne ${{skippedColdPartition.ToString().ToLowerInvariant()}} -or
                    $output.Contains("Results File: $cold") -eq ${{skippedColdPartition.ToString().ToLowerInvariant()}}) {
                    throw "Incorrect partition accounting: $output"
                }
                foreach ($line in 'Executed : {{executed + coldCount}}', 'Passed   : {{passed + coldCount}}', 'Failed   : {{failed}}') {
                    if ($line -notin ($output -split '\r?\n')) { throw "Missing count '$line': $output" }
                }
                if (!(Test-Path -LiteralPath $dump)) { throw 'Runner deleted the diagnostic sentinel' }
                if (${{benignEmptyMatch.ToString().ToLowerInvariant()}} -and
                    ($runnerOutput | Out-String) -notlike '*dotnet test exited with code 1*') {
                    throw 'Runner did not report the nonzero result'
                }
                if ($env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -ne 'true') { throw 'Runner changed the parent environment' }
                if ($RetainEvidence) { throw 'Synthetic fixture assertion failed' }
                $storage.Path
            }
            $ownedPath = & '.\scripts\Invoke-TestStorageScenario.ps1' -Scenario runner -HostBinaryLocation $binary -Body {
                param($storage)
                Invoke-RunnerFixture $storage
            }
            if ($ownedPath -isnot [string] -or !$ownedPath -or (Test-Path -LiteralPath $ownedPath)) {
                throw 'Successful fixture did not retire'
            }
            """);
        var binary = typeof(RunTestsScriptLintTests).Assembly.Location;
        var result = await MxcRepositoryTestSupport.InvokeAsync(
            "pwsh", "-NoProfile", "-NonInteractive", "-File", harness, repository, binary);
        Assert.True(result.ExitCode == 0,
            $"Synthetic runner fixture failed: '{fixture}'.\n{result.StandardOutput}\n{result.StandardError}");
        if (skippedColdPartition)
        {
            // An expected runner failure is a passing case above. A fixture assertion
            // failure after that same run must retain the log, TRX, and sentinel.
            var retained = await MxcRepositoryTestSupport.InvokeAsync(
                "pwsh", "-NoProfile", "-NonInteractive", "-File", harness, repository, binary, "-RetainEvidence");
            Assert.True(retained.ExitCode != 0 &&
                retained.StandardError.Contains("Synthetic fixture assertion failed", StringComparison.Ordinal),
                $"Fixture retention control did not reach the injected failure: '{fixture}'.\n{retained.StandardOutput}\n{retained.StandardError}");
            Assert.Contains("Test storage preserved for inspection:", retained.StandardError);
            var log = Assert.Single(Directory.EnumerateFiles(scratch, "synthetic-runner.log", SearchOption.AllDirectories));
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(log)!, "ordinary.trx")));
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(log)!, "diagnostic-sentinel.dmp")));
        }
        Directory.Delete(fixture, recursive: true);
    }

    [Theory]
    [InlineData("LifecycleSeconds", 2340)]
    [InlineData("WatchdogSeconds", 2400)]
    public async Task ExecutionPlan_RejectsIncoherentBudgets(string property, int seconds)
    {
        await using var fixture = new MxcRepositoryTestSupport.TestDirectory();
        var scripts = Path.Combine(FindRepositoryRoot().FullName, "scripts");
        var script = Path.Combine(fixture.Path, "test-execution-plan.ps1");
        File.Copy(Path.Combine(scripts, "test-execution-plan.ps1"), script);
        var contract = System.Text.Json.Nodes.JsonNode.Parse(
            File.ReadAllText(Path.Combine(scripts, "cold-publish-test-contract.json")))!;
        contract[property] = seconds;
        File.WriteAllText(Path.Combine(fixture.Path, "cold-publish-test-contract.json"),
            contract.ToJsonString());
        var result = await MxcRepositoryTestSupport.InvokeAsync(
            "pwsh", "-NoProfile", "-NonInteractive", "-Command",
            $"$ErrorActionPreference='Stop'; . '{script}'; " +
            "Get-TestExecutionPlan -Target test.slnx -Mode full -PerTestHangTimeout 240s -RepositoryRoot .");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Cold publish watchdog must outlast", result.StandardError);
    }

    [Theory]
    [InlineData("full", "", "", 2)]
    [InlineData("fast", "", "", 1)]
    [InlineData("full", "RunTestsScriptLintTests", "", 1)]
    [InlineData("fast", "CopilotWrapperNestedPublishTests", "", 2)]
    [InlineData("full", "", "Phantom.Workspaces.Core.Tests", 1)]
    public async Task ExecutionPlan_PreservesSelectionAndIsolatesColdPublish(
        string mode, string names, string project, int partitions)
    {
        var root = FindRepositoryRoot().FullName;
        var target = project.Length == 0
            ? Path.Combine(root, "Phantom.Workspaces.slnx")
            : Path.Combine(root, project, project + ".csproj");
        var script = Path.Combine(root, "scripts", "test-execution-plan.ps1");
        var result = await MxcRepositoryTestSupport.InvokeAsync(
            "pwsh", "-NoProfile", "-NonInteractive", "-Command",
            $". '{script}'; @(Get-TestExecutionPlan -Target '{target}' " +
            $"-Filter 'Category!=Integration' -TestNames @('{names}') -Mode {mode} " +
            $"-PerTestHangTimeout 240s -RepositoryRoot '{root}') | ConvertTo-Json -AsArray -Depth 5");
        Assert.True(result.ExitCode == 0, result.StandardError);
        using var json = System.Text.Json.JsonDocument.Parse(result.StandardOutput);
        Assert.Equal(partitions, json.RootElement.GetArrayLength());
        Assert.Equal("240s", json.RootElement[0].GetProperty("HangTimeout").GetString());
        Assert.Contains("Category!=Integration",
            json.RootElement[0].GetProperty("Filter").GetString());
        if (partitions == 2)
        {
            var cold = json.RootElement[1];
            Assert.EndsWith("Phantom.Workspaces.Install.Tests.csproj",
                cold.GetProperty("Target").GetString());
            Assert.Contains("FullyQualifiedName!=", json.RootElement[0].GetProperty("Filter").GetString());
            Assert.Contains("FullyQualifiedName=", cold.GetProperty("Filter").GetString());
            Assert.Contains("Category!=Integration", cold.GetProperty("Filter").GetString());
            using var contract = System.Text.Json.JsonDocument.Parse(
                File.ReadAllText(Path.Combine(root, "scripts", "cold-publish-test-contract.json")));
            var values = contract.RootElement;
            Assert.True(values.GetProperty("LifecycleSeconds").GetInt32() >
                2 * values.GetProperty("CleanSeconds").GetInt32() +
                values.GetProperty("PrepareSeconds").GetInt32() +
                values.GetProperty("PublishSeconds").GetInt32());
            Assert.Equal(values.GetProperty("WatchdogSeconds").GetInt32() + "s",
                cold.GetProperty("HangTimeout").GetString());
            Assert.True(values.GetProperty("WatchdogSeconds").GetInt32() >
                values.GetProperty("LifecycleSeconds").GetInt32());
        }
    }

    [Fact]
    public void RunTestsScript_ContainsCrashDetectionGuard_AbortedOutcome()
    {
        Assert.Contains("$trxOutcome -eq 'Aborted'", ScriptContent);
    }

    [Fact]
    public void RunTestsScript_ContainsCrashDetectionGuard_BenignEmptyMatchFilter()
    {
        Assert.Contains("Could not find files for the given pattern", ScriptContent);
    }

    private static DirectoryInfo FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Phantom.Workspaces.slnx")))
            {
                return current;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root from test base directory.");
    }
}
