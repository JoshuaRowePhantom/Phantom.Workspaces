using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Tests;

public sealed class TestStorageBootstrapTests
{
    [Fact]
    public void PayloadSdkBuild_DoesNotLeaveCompilerServersUsingScenarioStorage()
    {
        var source = File.ReadAllText(Path.Combine(TestStorageBroker.FindCheckoutRoot(),
            "packaging", "validate", "Assert-CopilotRuntimePayload.ps1"));
        Assert.Contains("'--disable-build-servers'", source);
        Assert.Contains("'-p:UseSharedCompilation=false'", source);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PowerShell_LoadsOneTypeAndUsesIssuedChildEnvironment(bool preloadedAssembly) =>
        RunPowerShellContractAsync(preloadedAssembly, incompatibleContract: false);

    [Fact]
    public Task PowerShell_RejectsPreloadedEarlierSafetyContract() =>
        RunPowerShellContractAsync(preloadedAssembly: false, incompatibleContract: true);

    [Fact]
    public Task PowerShell_RejectsPreloadedEarlierLayoutContract() =>
        RunPowerShellContractAsync(preloadedAssembly: false, incompatibleContract: true, oldContractVersion: 2);

    [Fact]
    public Task PowerShell_RejectsPreloadedAttemptLayoutContract() =>
        RunPowerShellContractAsync(preloadedAssembly: false, incompatibleContract: true, oldContractVersion: 3);

    [Fact]
    public Task PowerShell_RejectsPreloadedNoPrecleanContract() =>
        RunPowerShellContractAsync(preloadedAssembly: false, incompatibleContract: true, oldContractVersion: 4);

    [Fact]
    public Task PowerShell_RejectsPreloadedUnconditionalPostcleanContract() =>
        RunPowerShellContractAsync(preloadedAssembly: false, incompatibleContract: true, oldContractVersion: 5);

    [Fact]
    public Task PowerShell_RejectsPreloadedImplicitRootCompletionContract() =>
        RunPowerShellContractAsync(preloadedAssembly: false, incompatibleContract: true, oldContractVersion: 6);

    [Fact]
    public Task PowerShell_RejectsPreloadedTrailingRootSeparatorContract() =>
        RunPowerShellContractAsync(preloadedAssembly: false, incompatibleContract: true, oldContractVersion: 7);

    [Fact]
    public Task PowerShell_RejectsPreloadedUnboundChildScopeContract() =>
        RunPowerShellContractAsync(preloadedAssembly: false, incompatibleContract: true, oldContractVersion: 8);

    [Fact]
    public Task PowerShell_RejectsPreloadedEagerChildOutcomeContract() =>
        RunPowerShellContractAsync(preloadedAssembly: false, incompatibleContract: true, oldContractVersion: 9);

    [Fact]
    public Task PowerShell_RejectsConflictingHostBinaryHandoff() =>
        RunPowerShellContractAsync(preloadedAssembly: false, incompatibleContract: false, conflictingBinary: true);

    [Fact]
    public Task PowerShell_FailurePreservesFilesAfterExitAndPipeDrain() =>
        RunPowerShellContractAsync(preloadedAssembly: false, incompatibleContract: false, failChild: true);

    private static async Task RunPowerShellContractAsync(bool preloadedAssembly, bool incompatibleContract,
        int oldContractVersion = 1, bool conflictingBinary = false, bool failChild = false)
    {
        using var scope = TestStorageBroker.Shared.CreateScope("powershell-broker-contract");
        var checkout = TestStorageBroker.FindCheckoutRoot();
        var script = """
            $ErrorActionPreference = 'Stop'
            if ($env:BROKER_INCOMPATIBLE -eq 'True') {
                Add-Type -TypeDefinition "namespace Phantom.Workspaces.Testing.Storage { public static class TestStorageBroker { public const int ContractVersion = $env:BROKER_OLD_VERSION; } }"
                try {
                    $null = & $env:BROKER_IMPORT -RepositoryRoot $env:BROKER_CHECKOUT
                    throw 'Missing incompatible-contract rejection.'
                } catch {
                    if ($_.Exception.Message -ne 'The loaded test storage broker has an incompatible contract.') { throw }
                    @{ IncompatibleRejected = $true } | ConvertTo-Json -Compress | Write-Output
                }
                exit 0
            }
            if ($env:BROKER_PRELOAD -eq 'True') { Add-Type -Path $env:BROKER_ASSEMBLY }
            if ($env:BROKER_CONFLICT -eq 'True') {
                try {
                    $null = & $env:BROKER_IMPORT -RepositoryRoot $env:BROKER_CHECKOUT -HostBinaryLocation $env:BROKER_ASSEMBLY
                    throw 'Missing conflicting-binary rejection.'
                } catch {
                    if (-not $_.Exception.Message.Contains('handoff does not identify its test binary')) { throw }
                    @{ BinaryConflictRejected = $true } | ConvertTo-Json -Compress | Write-Output
                }
                exit 0
            }
            $first = & $env:BROKER_IMPORT -RepositoryRoot $env:BROKER_CHECKOUT -HostBinaryLocation $env:BROKER_BINARY
            $type = 'Phantom.Workspaces.Testing.Storage.TestStorageBroker' -as [type]
            $second = & $env:BROKER_IMPORT -RepositoryRoot $env:BROKER_CHECKOUT
            $key = 'Phantom.Workspaces.Testing.Storage.SourceHash'
            $hash = [AppDomain]::CurrentDomain.GetData($key)
            $rejected = $false
            [AppDomain]::CurrentDomain.SetData($key, 'different-source-control')
            try { $null = & $env:BROKER_IMPORT -RepositoryRoot $env:BROKER_CHECKOUT }
            catch {
                if ($_.Exception.Message -ne 'A different broker source is already loaded in this process.') { throw }
                $rejected = $true
            }
            finally { [AppDomain]::CurrentDomain.SetData($key, $hash) }
            $base = $env:PHANTOM_TEST_STORAGE_BASE
            $checkout = $env:PHANTOM_TEST_STORAGE_CHECKOUT
            $missingHandoffRejected = $false
            Remove-Item Env:PHANTOM_TEST_STORAGE_BASE
            Remove-Item Env:PHANTOM_TEST_STORAGE_CHECKOUT
            try { $null = $type::ForCheckout($env:BROKER_CHECKOUT) }
            catch {
                if (-not $_.Exception.Message.Contains('requires the explicit broker handoff')) { throw }
                $missingHandoffRejected = $true
            }
            finally {
                $env:PHANTOM_TEST_STORAGE_BASE = $base
                $env:PHANTOM_TEST_STORAGE_CHECKOUT = $checkout
            }
            $scenario = if ($env:BROKER_FAIL -eq 'True') { 'child-failure' } else { 'child-contract' }
            $scope = $first.CreateScope($scenario)
            try {
                [IO.File]::WriteAllText($scope.GetPath('evidence'), 'child evidence')
                [IO.File]::WriteAllText((Join-Path $env:TEMP 'child.txt'), 'child')
                @{
                    SameType = [object]::ReferenceEquals($type, ('Phantom.Workspaces.Testing.Storage.TestStorageBroker' -as [type]))
                    RejectedDifferentSource = $rejected
                    RejectedMissingHandoff = $missingHandoffRejected
                    Base = $second.BaseDirectory
                    Binary = $first.HostBinaryLocation
                    Root = $scope.Path
                    Temp = $env:TEMP
                    Tmp = $env:TMP
                    TmpDir = $env:TMPDIR
                    Home = $env:HOME
                    Cwd = [Environment]::CurrentDirectory
                } | ConvertTo-Json -Compress | Write-Output
                if ([Console]::ReadLine() -ne 'exit') { throw 'Missing owner release.' }
                if ($env:BROKER_FAIL -eq 'True') { throw 'Controlled child scenario failure.' }
                $scope.Complete()
            } finally { $scope.Dispose() }
            """;
        var start = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script })
            start.ArgumentList.Add(argument);
        scope.ConfigureChildProcess(start);
        start.Environment["BROKER_PRELOAD"] = preloadedAssembly.ToString();
        start.Environment["BROKER_INCOMPATIBLE"] = incompatibleContract.ToString();
        start.Environment["BROKER_OLD_VERSION"] = oldContractVersion.ToString();
        start.Environment["BROKER_CONFLICT"] = conflictingBinary.ToString();
        start.Environment["BROKER_FAIL"] = failChild.ToString();
        start.Environment["BROKER_BINARY"] = typeof(TestStorageBootstrapTests).Assembly.Location;
        start.Environment["BROKER_ASSEMBLY"] = typeof(TestStorageBroker).Assembly.Location;
        start.Environment["BROKER_IMPORT"] = Path.Combine(checkout, "scripts", "Import-TestStorageBroker.ps1");
        start.Environment["BROKER_CHECKOUT"] = checkout;
        using var startup = scope.AcquireUse("PowerShell startup");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("PowerShell did not start.");
        // Exit and pipe completion are deletion proofs, not cancellable observations.
        var exit = process.WaitForExitAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        Task<string>? output = null;
        try
        {
            var ready = await process.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken);
            if (ready is null) throw new InvalidOperationException("Child failed before readiness: " + await error);
            output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            scope.RegisterProcessLifetime("PowerShell exit/stdout/stderr", exit, output, error);
            startup.Dispose();
            using var json = JsonDocument.Parse(ready);
            var root = json.RootElement;
            if (incompatibleContract || conflictingBinary)
            {
                Assert.True(root.GetProperty(conflictingBinary ? "BinaryConflictRejected" : "IncompatibleRejected").GetBoolean());
                await Task.WhenAll(exit, output, error);
                Assert.True(process.ExitCode == 0, await error);
                Assert.Equal(string.Empty, await output);
                scope.Complete();
                scope.Dispose();
                Assert.False(Directory.Exists(scope.Path));
                return;
            }
            Assert.True(root.GetProperty("SameType").GetBoolean());
            Assert.True(root.GetProperty("RejectedDifferentSource").GetBoolean());
            Assert.True(root.GetProperty("RejectedMissingHandoff").GetBoolean());
            Assert.Equal(typeof(TestStorageBootstrapTests).Assembly.Location, root.GetProperty("Binary").GetString(),
                ignoreCase: OperatingSystem.IsWindows());
            Assert.Equal(TestStorageBroker.Shared.BaseDirectory, root.GetProperty("Base").GetString());
            var childRoot = root.GetProperty("Root").GetString()!;
            Assert.Equal(TestStorageBroker.Shared.BaseDirectory, Path.GetDirectoryName(childRoot));
            Assert.Equal(start.Environment["TEMP"], root.GetProperty("Temp").GetString());
            Assert.Equal(start.Environment["TEMP"], root.GetProperty("Tmp").GetString());
            Assert.Equal(start.Environment["TEMP"], root.GetProperty("TmpDir").GetString());
            Assert.Equal(start.Environment["HOME"], root.GetProperty("Home").GetString());
            Assert.Equal(start.WorkingDirectory, root.GetProperty("Cwd").GetString());
            Assert.Equal("child", File.ReadAllText(Path.Combine(start.Environment["TEMP"]!, "child.txt")));
            Assert.Throws<InvalidOperationException>(() => scope.Dispose());
            await process.StandardInput.WriteLineAsync("exit");
            process.StandardInput.Close();
            await Task.WhenAll(exit, output, error);
            if (failChild)
            {
                Assert.NotEqual(0, process.ExitCode);
                Assert.Contains("Controlled child scenario failure.", await error);
                Assert.Contains(childRoot, await error);
                Assert.Equal("child evidence", File.ReadAllText(Path.Combine(childRoot, "evidence")));
                TestStorageBroker.Shared.RunScenario("child-failure", fresh =>
                    Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
                scope.Complete();
                scope.Dispose();
                Assert.False(Directory.Exists(scope.Path));
                return;
            }
            Assert.True(process.ExitCode == 0, await error);
            Assert.Equal(string.Empty, await output);
            Assert.False(Directory.Exists(childRoot));
            scope.Complete();
            scope.Dispose();
            Assert.False(Directory.Exists(scope.Path));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await exit;
            output ??= process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            await output;
            await error;
            startup.Dispose();
        }
    }

    [Fact]
    public void StageOneArchitecture_OneCoreAndNoIndependentPilotOrAdapterAllocator()
    {
        var checkout = TestStorageBroker.FindCheckoutRoot();
        var inventory = new RepositorySourceInventory(checkout);
        var migrated = new[]
        {
            Path.Combine("Phantom.Workspaces.Testing", "TempDirectory.cs"),
            Path.Combine("Phantom.Workspaces.Tests", "RepositorySourceInventoryTests.cs"),
        };
        foreach (var relative in migrated)
        {
            var path = Path.Combine(checkout, relative);
            Assert.Contains(path, inventory.SourceFiles);
            var source = File.ReadAllText(path);
            Assert.DoesNotMatch(@"\b(?:GetTempPath|GetTempFileName|CreateTempSubdirectory|NewGuid)\s*\(", source);
            Assert.Contains("TestStorageBroker", source);
        }
        var core = XDocument.Load(Path.Combine(checkout, "Phantom.Workspaces.Testing.Storage",
            "Phantom.Workspaces.Testing.Storage.csproj"));
        Assert.Equal("net8.0", core.Descendants("TargetFramework").Single().Value);
        Assert.Empty(core.Descendants("ProjectReference"));
        Assert.Empty(core.Descendants("PackageReference"));
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "Phantom.Workspaces.Testing", "Phantom.Workspaces.Tests", "Phantom.Workspaces.Data.Offline.Tests",
            "CopilotSdkStartupProbe",
        };
        foreach (var project in inventory.ProjectFiles)
        {
            var document = XDocument.Load(project);
            if (document.Descendants("ProjectReference").Any(reference =>
                ((string?)reference.Attribute("Include"))?.Contains("Phantom.Workspaces.Testing.Storage") == true))
                Assert.Contains(Path.GetFileNameWithoutExtension(project), allowed);
        }
        var adapter = File.ReadAllText(Path.Combine(checkout, "Phantom.Workspaces.Testing", "TempDirectory.cs"));
        Assert.DoesNotMatch(@"\b(?:Sleep|Delay|catch|GetTempPath|NewGuid|SetAttributes)\b", adapter);
        var bootstrap = File.ReadAllText(Path.Combine(checkout, "scripts", "Import-TestStorageBroker.ps1"));
        Assert.DoesNotMatch(@"\b(?:GetTempPath|GetTempFileName|NewGuid|New-TemporaryFile)\b", bootstrap);
    }

    [Fact]
    public void ProcessConsumers_RegisterTheExistingActualOutcomeAdapter()
    {
        var checkout = TestStorageBroker.FindCheckoutRoot();
        foreach (var project in new[]
        {
            "Phantom.Workspaces.Data.Core.Tests", "Phantom.Workspaces.Transport.Tests",
            "Phantom.Workspaces.Copilot.Cli.Wrapper.Tests", "Phantom.Workspaces.Llm.Core.Tests",
        })
        {
            var document = XDocument.Load(Path.Combine(checkout, project, project + ".csproj"));
            Assert.Contains(document.Descendants("Import"), import =>
                ((string?)import.Attribute("Project"))?.EndsWith("TestStorageXunit2.targets", StringComparison.Ordinal) == true);
        }
        var native = XDocument.Load(Path.Combine(checkout, "Phantom.Workspaces.Agent.Gui.WebViewTests",
            "Phantom.Workspaces.Agent.Gui.WebViewTests.csproj"));
        Assert.Contains(native.Descendants("Compile"), source =>
            ((string?)source.Attribute("Include"))?.EndsWith("Xunit3StorageTestFramework.cs", StringComparison.Ordinal) == true);
        var probe = XDocument.Load(Path.Combine(checkout, "packaging", "validate", "CopilotSdkStartupProbe",
            "CopilotSdkStartupProbe.csproj"));
        Assert.Single(probe.Descendants("ProjectReference"));
        Assert.Contains("Phantom.Workspaces.Testing.Storage", probe.Descendants("ProjectReference").Single().Attribute("Include")!.Value);
    }
}
