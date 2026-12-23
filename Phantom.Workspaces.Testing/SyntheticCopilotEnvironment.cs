#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Phantom.Workspaces.Testing;

/// <summary>Owned CLI state and a replacement child environment, not an OS filesystem sandbox.</summary>
public sealed partial class SyntheticCopilotEnvironment
{
    public string RootDirectory { get; }
    public string CopilotHome { get; }
    public string WorkingDirectory { get; }
    public IReadOnlyDictionary<string, string> Environment { get; }

    public SyntheticCopilotEnvironment(string rootDirectory,
        IReadOnlyDictionary<string, string>? storageHandoff = null)
    {
        this.RootDirectory = Path.GetFullPath(rootDirectory);
        this.CopilotHome = this.CreateDirectory("copilot");
        this.WorkingDirectory = this.CreateDirectory("workspace");
        var user = this.CreateDirectory("user");
        var temp = this.CreateDirectory("tmp");
        var windows = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
        var system = System.Environment.GetFolderPath(System.Environment.SpecialFolder.System);
        var programs = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles);
        var paths = new List<string>();
        foreach (var path in new[]
                 {
                     system, windows, Path.Combine(system, "WindowsPowerShell", "v1.0"),
                     Path.Combine(programs, "PowerShell", "7"), Path.Combine(programs, "Git", "cmd"),
                     Path.Combine(programs, "dotnet"),
                 })
        {
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                paths.Add(path);
        }
        var gitConfig = Path.Combine(this.RootDirectory, "gitconfig");
        File.WriteAllText(gitConfig, string.Empty);
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SystemRoot"] = windows,
                ["WINDIR"] = windows,
                ["ComSpec"] = Path.Combine(system, "cmd.exe"),
                ["PATH"] = string.Join(Path.PathSeparator, paths),
                ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
                ["HOME"] = user,
                ["USERPROFILE"] = user,
                ["HOMEDRIVE"] = Path.GetPathRoot(user)!.TrimEnd(Path.DirectorySeparatorChar),
                ["HOMEPATH"] = user[(Path.GetPathRoot(user)!.Length - 1)..],
                ["APPDATA"] = this.CreateDirectory("appdata"),
                ["LOCALAPPDATA"] = this.CreateDirectory("localappdata"),
                ["XDG_CONFIG_HOME"] = this.CreateDirectory("xdg-config"),
                ["XDG_DATA_HOME"] = this.CreateDirectory("xdg-data"),
                ["XDG_STATE_HOME"] = this.CreateDirectory("xdg-state"),
                ["XDG_CACHE_HOME"] = this.CreateDirectory("xdg-cache"),
                ["COPILOT_HOME"] = this.CopilotHome,
                ["COPILOT_CACHE_HOME"] = this.CreateDirectory("copilot-cache"),
                ["COPILOT_DISABLE_KEYTAR"] = "1",
                ["GH_CONFIG_DIR"] = this.CreateDirectory("gh"),
                ["GIT_CONFIG_GLOBAL"] = gitConfig,
                ["GIT_CONFIG_SYSTEM"] = gitConfig,
                ["GIT_CONFIG_NOSYSTEM"] = "1",
                ["GIT_TERMINAL_PROMPT"] = "0",
                ["DOTNET_CLI_HOME"] = this.CreateDirectory("dotnet"),
                ["NUGET_PACKAGES"] = this.CreateDirectory("nuget"),
                ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
                ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false",
                ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                ["DOTNET_NOLOGO"] = "1",
                ["TEMP"] = temp,
                ["TMP"] = temp,
                ["TMPDIR"] = temp,
            };
        if (storageHandoff != null)
            foreach (var entry in storageHandoff)
                if (entry.Key.StartsWith("PHANTOM_TEST_STORAGE_", StringComparison.Ordinal))
                    environment.Add(entry.Key, entry.Value);
        this.Environment = new ReadOnlyDictionary<string, string>(environment);
    }

    public static string PairedCliPath(string payloadDirectory)
    {
        var path = Path.GetFullPath(Path.Combine(payloadDirectory, "runtimes",
            RuntimeInformation.RuntimeIdentifier, "native", "copilot.exe"));
        return File.Exists(path) ? path : throw new FileNotFoundException(
            "The explicitly paired Copilot runtime payload is missing; host CLI discovery is not allowed.", path);
    }

    public void ApplyTo(ProcessStartInfo startInfo)
    {
        startInfo.WorkingDirectory = this.WorkingDirectory;
        startInfo.Environment.Clear();
        foreach (var entry in this.Environment)
            startInfo.Environment.Add(entry.Key, entry.Value);
        ValidateChildProcessEnvironment(startInfo);
    }

    public static void ValidateChildProcessEnvironment(ProcessStartInfo startInfo)
    {
        startInfo.Environment.TryGetValue("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", out var value);
        ValidateToolPathRegistration(value);
    }

    public static void ValidateChildProcessEnvironment(IReadOnlyDictionary<string, string> environment)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var found = false;
        foreach (var entry in environment)
        {
            if (!string.Equals(entry.Key, "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", comparison)) continue;
            ValidateToolPathRegistration(entry.Value);
            found = true;
        }
        if (!found) ValidateToolPathRegistration(null);
    }

    private static void ValidateToolPathRegistration(string? value)
    {
        if (!string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Owned child processes must disable .NET global-tool PATH registration before launch.");
    }

    private string CreateDirectory(string name) =>
        Directory.CreateDirectory(Path.Combine(this.RootDirectory, name)).FullName;
}
