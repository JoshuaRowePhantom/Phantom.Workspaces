using System.Diagnostics;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Install.Tests;

public sealed class HelperOutputLaunchEnvironmentTests
{
    [Theory]
    [InlineData("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH")]
    [InlineData("dotnet_add_global_tools_to_path")]
    [InlineData("Dotnet_Add_Global_Tools_To_Path")]
    public void CopyHelper_BrokerConfiguredLaunch_ReceivesToolPathRegistrationDisabled(string inheritedName)
    {
        using var root = TempDirectory.ForTest("copy-helper-optout");
        var start = new ProcessStartInfo("never-started-recording-child");
        start.Environment.Remove("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH");
        start.Environment[inheritedName] = "true";
        TestStorageBroker.GetOwnedScope(root.Path).ConfigureChildProcess(start);
        var parameters = MxcRepositoryTestSupport.CreateContainedParameters(start,
            new MxcRepositoryTestSupport.InvocationOptions { Timeout = TimeSpan.FromSeconds(15) });
        var outgoingName = OperatingSystem.IsWindows() ? inheritedName : "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH";
        Assert.Equal("false", parameters.EnvironmentVariables![outgoingName]);
        Assert.Contains(outgoingName, parameters.EnvironmentVariables.Keys, StringComparer.Ordinal);
        if (OperatingSystem.IsWindows() && inheritedName != "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH")
            Assert.False(parameters.EnvironmentVariables.ContainsKey("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"));
        Assert.StartsWith(root.Path + Path.DirectorySeparatorChar,
            parameters.EnvironmentVariables["DOTNET_CLI_HOME"]);
        start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "true";
        Assert.Equal("false", parameters.EnvironmentVariables[outgoingName]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("true")]
    public void CopyHelper_FinalUnsafeOverride_RejectsBeforeLaunch(string? value)
    {
        using var root = TempDirectory.ForTest("copy-helper-rejected");
        var start = new ProcessStartInfo("never-started-recording-child");
        TestStorageBroker.GetOwnedScope(root.Path).ConfigureChildProcess(start);
        start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = value;
        Assert.Throws<InvalidOperationException>(() =>
            MxcRepositoryTestSupport.CreateContainedParameters(start,
                new MxcRepositoryTestSupport.InvocationOptions { Timeout = TimeSpan.FromSeconds(15) }));
    }
}
