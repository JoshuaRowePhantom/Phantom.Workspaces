using System.Diagnostics;

namespace Phantom.Workspaces.Install.Tests;

public sealed class OwnedSdkLaunchEnvironmentTests
{
    private const string OptOut = "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH";
    private const string RecordOptOut = "[Console]::WriteLine('recorded:' + $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH)";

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

        var result = await RunBoundedFromPowerShellAsync($$"""
            # A spawned child would emit directly observable output even though the command is rejected.
            $overrides = @{ '{{name}}' = '{{value}}' }
            $result = & $runner -FileName pwsh -ProcessArguments $childArguments `
                -TimeoutSeconds 15 -EnvironmentVariables $overrides
            $result.StandardOutput
            """);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("must disable .NET global-tool PATH registration", result.StandardError);
        Assert.DoesNotContain("recorded:", result.StandardOutput);
    }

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
