using System.Diagnostics;
using GitHub.Copilot;

internal static class CopilotSdkProbeClient
{
    internal static CopilotClient Create(
        string? executable = null, IList<string>? arguments = null, ProcessStartInfo? inherited = null)
    {
        var childEnvironment = (inherited ?? new ProcessStartInfo()).Environment;
        childEnvironment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        var connection = RuntimeConnection.ForStdio(executable, arguments);
        // The SDK replaces the environment rather than merging it.
        connection.Environment = childEnvironment.Where(entry => entry.Value is not null)
            .ToDictionary(entry => entry.Key, entry => entry.Value!);
        return new CopilotClient(new CopilotClientOptions
        {
            Mode = CopilotClientMode.CopilotCli,
            Connection = connection,
        });
    }
}
