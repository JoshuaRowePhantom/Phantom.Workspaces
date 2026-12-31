using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Phantom.Workspaces.Install.Tests;

public sealed class OwnedSdkLaunchEnvironmentTests
{
    private const string OptOut = "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH";
    private const string RecordOptOut = "[Console]::WriteLine('recorded:' + $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH)";

    [Fact]
    public async Task ProductRunner_EnabledParentOptOut_ProtectsRestoreAndTest()
    {
        await using var fixture = new MxcRepositoryTestSupport.TestDirectory(compact: true);
        var target = Path.Combine(fixture.Path, "recorder.csproj");
        await File.WriteAllTextAsync(target, "<Project />");
        var receipt = Path.Combine(fixture.Path, "sdk.txt");
        var script = Path.Combine(MxcRepositoryTestSupport.Root.FullName, "scripts", "run-tests.ps1");
        var result = await RunBoundedFromPowerShellAsync($$"""
            $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'true'
            function dotnet {
                [IO.File]::AppendAllLines('{{Quote(receipt)}}', [string[]]@(
                    "$($args[0]):$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"))
                $global:LASTEXITCODE = 0
            }
            & '{{Quote(script)}}' -TestProject '{{Quote(target)}}' `
                -TestResultsPath '{{Quote(Path.Combine(fixture.Path, "runner.log"))}}'
            exit $LASTEXITCODE
            """);
        Assert.NotEqual(0, result.ExitCode); // The recording SDK produces no test results.
        Assert.Equal(["restore:false", "test:false"], await File.ReadAllLinesAsync(receipt));
    }

    [Fact]
    public async Task Prerequisite_AbsentParentOptOut_ProtectsToolchainAndNugetQueries()
    {
        if (!OperatingSystem.IsWindows())
            return;

        await using var fixture = new MxcRepositoryTestSupport.TestDirectory(compact: true);
        var receipt = Path.Combine(fixture.Path, "sdk.txt");
        var root = MxcRepositoryTestSupport.Root.FullName;
        var script = Path.Combine(root, "scripts", "prepare-copilot-wrapper-test-prerequisite.ps1");
        var result = await RunBoundedFromPowerShellAsync($$"""
            $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $null
            function rustc { $global:LASTEXITCODE = 0; 'recording rustc' }
            function cargo { $global:LASTEXITCODE = 0; 'recording cargo' }
            function dotnet {
                [IO.File]::AppendAllLines('{{Quote(receipt)}}', [string[]]@(
                    "$($args[0]):$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"))
                $global:LASTEXITCODE = 0
                'recording SDK'
            }
            $fixture = '{{Quote(fixture.Path)}}'
            & '{{Quote(script)}}' -RepositoryRoot '{{Quote(root)}}' -ProjectDirectory $fixture `
                -BaseIntermediateOutputPath (Join-Path $fixture obj) -CacheRoot (Join-Path $fixture 'obj\mxcw') `
                -PathOutputFile (Join-Path $fixture 'obj\copilot-wrapper-prerequisite.path')
            """);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("could not resolve the global packages directory", result.StandardError);
        Assert.Equal(["--version:false", "msbuild:false", "nuget:false"], await File.ReadAllLinesAsync(receipt));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH")]
    [InlineData("dotnet_add_global_tools_to_path")]
    [InlineData("Dotnet_Add_Global_Tools_To_Path")]
    public void InstallerParameters_AbsentOrEnabledOptOut_ForceDisabled(string? name)
    {
        var startInfo = new ProcessStartInfo("never-launched");
        startInfo.Environment.Remove(OptOut);
        if (name is not null)
            startInfo.Environment[name] = "true";

        var parameters = MxcRepositoryTestSupport.CreateContainedParameters(
            startInfo, new() { Timeout = TimeSpan.FromSeconds(15) });

        Assert.Equal("false", parameters.EnvironmentVariables![OptOut]);
    }

    [Fact]
    public async Task InstallerLaunch_RecordingChild_ReceivesDisabledOptOut()
    {
        var result = await MxcRepositoryTestSupport.InvokeAsync("pwsh",
            MxcRepositoryTestSupport.CreateValidatorInvocationOptions(),
            "-NoProfile", "-NonInteractive", "-Command", RecordOptOut);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("recorded:false", result.StandardOutput.Trim());
    }

    [Theory]
    [InlineData("$null")]
    [InlineData("'true'")]
    public async Task BoundedLaunch_InheritedOptOutMissingOrEnabled_RecordingChildReceivesFalse(string value)
    {
        var result = await RunBoundedFromPowerShellAsync($$"""
            $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = {{value}}
            $result = & $runner -FileName pwsh -ProcessArguments $childArguments -TimeoutSeconds 15
            if ($result.ExitCode -ne 0) { throw $result.StandardError }
            $result.StandardOutput.Trim()
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("recorded:false", result.StandardOutput.Trim());
    }

    [Fact]
    public async Task BoundedLaunch_SafeOverrides_RecordingChildReceivesFalse()
    {
        var result = await RunBoundedFromPowerShellAsync("""
            $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'true'
            $overrides = @{ DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'FALSE'; PHANTOM_RECORDING_CHILD = 'present' }
            $childArguments[-1] += '; [Console]::WriteLine($env:PHANTOM_RECORDING_CHILD)'
            $result = & $runner -FileName pwsh -ProcessArguments $childArguments `
                -TimeoutSeconds 15 -EnvironmentVariables $overrides
            if ($result.ExitCode -ne 0) { throw $result.StandardError }
            $result.StandardOutput.Trim()
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["recorded:false", "present"], result.StandardOutput.Trim().Split(Environment.NewLine));
    }

    [Theory]
    [InlineData("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", "true")]
    [InlineData("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", "")]
    [InlineData("dotnet_add_global_tools_to_path", "true")]
    [InlineData("Dotnet_Add_Global_Tools_To_Path", "true")]
    public async Task BoundedLaunch_UnsafeOverride_IsRejectedBeforeRecordingChildStarts(string name, string value)
    {
        if (!OperatingSystem.IsWindows() && name != OptOut)
            return; // Different variable names on Unix.

        await AssertOverrideRejectedBeforeStartAsync(
            $"@{{ '{name}' = '{value}' }}", "must disable .NET global-tool PATH registration");
    }

    [Theory]
    [InlineData("@{ '' = 'value' }")]
    [InlineData("@{ 1 = 'value' }")]
    [InlineData("@{ 'invalid=key' = 'value' }")]
    [InlineData("@{ ('invalid' + [char] 0) = 'value' }")]
    [InlineData("@{ 'name' = ('invalid' + [char] 0) }")]
    public async Task BoundedLaunch_MalformedOverride_IsRejectedBeforeRecordingChildStarts(string overrides) =>
        await AssertOverrideRejectedBeforeStartAsync(overrides, "Invalid child process environment override");

    [Fact]
    public async Task BoundedLaunch_GuardedFreshSdkHome_LeavesRawPersistedPathUnchanged()
    {
        if (!OperatingSystem.IsWindows())
            return;

        await using var fixture = new MxcRepositoryTestSupport.TestDirectory(compact: true);
        var cliHome = Path.Combine(fixture.Path, "cli");
        Assert.False(Directory.Exists(cliHome));
        using var userKey = Registry.CurrentUser.OpenSubKey("Environment", writable: false)!;
        using var machineKey = Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment", writable: false)!;
        var before = (ReadPath(userKey), ReadPath(machineKey));
        var result = await RunBoundedFromPowerShellAsync($$"""
            $homePath = '{{Quote(cliHome)}}'
            $overrides = @{
                DOTNET_CLI_HOME = $homePath
                DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
                DOTNET_CLI_TELEMETRY_OPTOUT = '1'
                DOTNET_NOLOGO = '1'
                TEMP = '{{Quote(fixture.Path)}}'
                TMP = '{{Quote(fixture.Path)}}'
            }
            $childArguments[-1] = @'
            if ($env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -cne 'false') { throw 'SDK launch blocked: missing opt-out' }
            if (-not $env:DOTNET_CLI_HOME -or (Test-Path -LiteralPath $env:DOTNET_CLI_HOME)) {
                throw 'SDK launch blocked: missing or non-fresh CLI home'
            }
            & dotnet tool list --global
            exit $LASTEXITCODE
            '@
            $result = & $runner -FileName pwsh -ProcessArguments $childArguments `
                -TimeoutSeconds 45 -EnvironmentVariables $overrides
            if ($result.ExitCode -ne 0) { throw $result.StandardError }
            """);
        Assert.True(before == (ReadPath(userKey), ReadPath(machineKey)),
            "Raw persisted User or Machine PATH (or its registry value kind) changed.");
        Assert.Equal(0, result.ExitCode);
        Assert.True(Directory.Exists(cliHome), result.StandardError);
    }

    [Fact]
    public async Task SdkProbe_StdioReplacement_RecordingApphostReceivesOptOut()
    {
        if (!OperatingSystem.IsWindows())
            return;

        await using var fixture = new MxcRepositoryTestSupport.TestDirectory(compact: true);
        var receipt = Path.Combine(fixture.Path, "sdk-stdio.txt");
        var inherited = new ProcessStartInfo();
        inherited.Environment[OptOut] = "true";
        inherited.Environment["PHANTOM_RECORDING_CHILD"] = "preserved";
        var apphost = Path.Combine(AppContext.BaseDirectory, "Phantom.Workspaces.Test.WindowsProcessProbe.exe");
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using (var client = CopilotSdkProbeClient.Create(
            apphost, ["--record-sdk-environment", receipt], inherited))
        {
            // A recorder exits without an SDK handshake; the file proves what actually launched.
            var error = await Record.ExceptionAsync(() => client.StartAsync(watchdog.Token));
            Assert.NotNull(error);
            Assert.False(watchdog.IsCancellationRequested, error.Message);
        }
        Assert.Equal(["false", "preserved"], await File.ReadAllLinesAsync(receipt));
    }

    [SupportedOSPlatform("windows")]
    private static (string? Value, RegistryValueKind? Kind) ReadPath(RegistryKey key)
    {
        var raw = key.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return (raw as string, raw is null ? null : key.GetValueKind("Path"));
    }

    private static async Task AssertOverrideRejectedBeforeStartAsync(string overrides, string expectedError)
    {
        await using var fixture = new MxcRepositoryTestSupport.TestDirectory(compact: true);
        var receipt = Path.Combine(fixture.Path, "started");
        var result = await RunBoundedFromPowerShellAsync($$"""
            $childArguments[-1] = '[IO.File]::WriteAllText(''{{Quote(Quote(receipt))}}'', ''started'')'
            # Positive control: this identical recording child must be able to create its receipt.
            $control = & $runner -FileName pwsh -ProcessArguments $childArguments -TimeoutSeconds 15
            if ($control.ExitCode -ne 0 -or -not (Test-Path -LiteralPath '{{Quote(receipt)}}')) {
                throw 'Recording child control did not start'
            }
            Remove-Item -LiteralPath '{{Quote(receipt)}}'
            & $runner -FileName pwsh -ProcessArguments $childArguments `
                -TimeoutSeconds 15 -EnvironmentVariables ({{overrides}})
            """);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(expectedError, result.StandardError);
        Assert.False(File.Exists(receipt), "The rejected launch started the recording child.");
    }

    private static string Quote(string value) => value.Replace("'", "''");

    private static async Task<MxcRepositoryTestSupport.ProcessResult> RunBoundedFromPowerShellAsync(string body)
    {
        var runner = Path.Combine(MxcRepositoryTestSupport.Root.FullName, "packaging", "validate",
            "Invoke-BoundedProcess.ps1").Replace("'", "''");
        var command = $$"""
            $ErrorActionPreference = 'Stop'
            $runner = '{{runner}}'
            $childArguments = @('-NoProfile', '-NonInteractive', '-Command', '{{RecordOptOut.Replace("'", "''")}}')
            {{body}}
            """;
        return await MxcRepositoryTestSupport.InvokeAsync("pwsh",
            MxcRepositoryTestSupport.CreateValidatorInvocationOptions(),
            "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command)));
    }
}
