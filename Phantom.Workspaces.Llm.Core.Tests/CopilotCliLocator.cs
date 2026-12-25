namespace Phantom.Workspaces.Llm.Core.Tests;

/// <summary>
/// Selects only the test output's paired runtime, never the invoking agent's CLI.
/// </summary>
public static class CopilotCliLocator
{
    /// <summary>
    /// Returns the paired executable or fails explicitly when the test payload is missing.
    /// </summary>
    public static string FindOrThrow()
        => Phantom.Workspaces.Testing.SyntheticCopilotEnvironment.PairedCliPath(AppContext.BaseDirectory);
}
