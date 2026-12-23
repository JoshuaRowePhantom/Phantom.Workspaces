using System.Diagnostics;
using System.Text.Json;
using GitHub.Copilot;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class SyntheticCopilotEnvironmentTests
{
    [Theory]
    [InlineData("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH")]
    [InlineData("dotnet_add_global_tools_to_path")]
    [InlineData("Dotnet_Add_Global_Tools_To_Path")]
    public void FinalEnvironment_DefaultComparerSnapshot_UsesPlatformKeySemantics(string name)
    {
        var environment = new Dictionary<string, string> { [name] = "false" };
        if (OperatingSystem.IsWindows() || name == "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH")
            SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(environment);
        else
            Assert.Throws<InvalidOperationException>(() =>
                SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(environment));
    }

    [Theory]
    [InlineData("false", "true")]
    [InlineData("true", "false")]
    [InlineData("false", "false")]
    public void FinalEnvironment_CaseVariants_RejectsConflictingWindowsValues(string canonical, string alternate)
    {
        var environment = new Dictionary<string, string>
        {
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = canonical,
            ["dotnet_add_global_tools_to_path"] = alternate,
        };
        if (canonical == "false" && (!OperatingSystem.IsWindows() || alternate == "false"))
            SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(environment);
        else
            Assert.Throws<InvalidOperationException>(() =>
                SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(environment));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("true")]
    [InlineData("false")]
    public void ChildProcess_InheritedToolPathRegistrationEnabled_ForcesDisabled(string? inherited)
    {
        using var root = TempDirectory.ForTest("path-optout");
        var start = new ProcessStartInfo();
        start.Environment.Remove("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH");
        if (inherited is not null) start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = inherited;
        var path = start.Environment["PATH"];
        TestStorageBroker.GetOwnedScope(root.Path).ConfigureChildProcess(start);
        Assert.Equal("false", start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]);
        Assert.Equal(path, start.Environment["PATH"]);
        SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(start);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("true")]
    [InlineData("0")]
    public void FinalEnvironment_MissingOrEnablingOverride_RejectsBeforeLaunch(string? value)
    {
        var start = new ProcessStartInfo("never-started-recording-child");
        start.Environment.Clear();
        if (value is not null) start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = value;
        Assert.Throws<InvalidOperationException>(() =>
            SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(start));
    }

    [Fact]
    public void SyntheticEnvironment_InheritedOptOutIsCleared_ReinstatesToolPathRegistrationOptOut()
    {
        using var root = TempDirectory.ForTest("replacement-optout");
        var profile = SyntheticCopilotEnvironment.CreateInside(root.Path, "profile");
        var start = new ProcessStartInfo();
        start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "true";
        profile.ApplyTo(start);
        Assert.Equal("false", start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]);
        Assert.Equal(profile.Environment["DOTNET_CLI_HOME"], start.Environment["DOTNET_CLI_HOME"]);
        Assert.Equal("false", start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"]);
        Assert.Equal("1", start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"]);
    }

    [Fact]
    public void ChildPackageCache_HasAnExplicitCompactOwnedLocation()
    {
        using var root = TempDirectory.ForTest("package-cache");
        var scope = TestStorageBroker.GetOwnedScope(root.Path);
        var start = new ProcessStartInfo();
        scope.ConfigureChildProcess(start);
        Assert.Equal(Path.Combine(root.Path, "nuget"), start.Environment["NUGET_PACKAGES"]);
        var profile = SyntheticCopilotEnvironment.CreateInside(root.Path, "profile");
        Assert.Equal(Path.Combine(profile.RootDirectory, "nuget"), profile.Environment["NUGET_PACKAGES"]);
        Assert.True(Directory.Exists(profile.Environment["NUGET_PACKAGES"]));
    }

    [Fact]
    public void Create_UsesActualCaseStorageRatherThanAnIndependentTemporaryRoot()
    {
        var profile = SyntheticCopilotEnvironment.Create();
        using var expected = TempDirectory.ForTest("expected-owner");
        var scenario = Path.GetDirectoryName(expected.Path)!;
        Assert.StartsWith(scenario + Path.DirectorySeparatorChar, profile.RootDirectory);
        Assert.DoesNotContain("phantom-sdk-isolation-", profile.RootDirectory);
        Assert.Equal("case data", File.ReadAllText(WriteEvidence(profile.RootDirectory)));
    }

    private static string WriteEvidence(string root)
    {
        var path = Path.Combine(root, "allocation-evidence.txt");
        File.WriteAllText(path, "case data");
        return path;
    }

    [Fact]
    public async Task StandaloneSdkProbe_CompilesWithoutTestingAssemblyAndBorrowsActualParentStorage()
    {
        using var root = TempDirectory.ForTest("standalone-sdk");
        var scope = TestStorageBroker.GetOwnedScope(root.Path);
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        var project = Path.Combine(TestStorageBroker.FindCheckoutRoot(), "packaging", "validate",
            "CopilotSdkStartupProbe", "CopilotSdkStartupProbe.csproj");
        var configuration = typeof(SyntheticCopilotEnvironmentTests).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyConfigurationAttribute), false)
            .Cast<System.Reflection.AssemblyConfigurationAttribute>().Single().Configuration;
        foreach (var argument in new[] { "run", "--project", project, "--configuration", configuration,
            "--no-build", "--no-restore", "--", AppContext.BaseDirectory })
            start.ArgumentList.Add(argument);
        scope.ConfigureChildProcess(start);
        Assert.Equal("false", start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]);
        SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(start);
        var persistedPaths = ReadPersistedPaths();
        using var use = scope.AcquireUse("Standalone SDK smoke exit and both pipe drains");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("SDK smoke did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(output, error);
            Assert.True(process.ExitCode == 0, (await output) + Environment.NewLine + (await error));
            Assert.Contains("Copilot SDK StartAsync succeeded.", await output);
            Assert.Contains(scope.Path + Path.DirectorySeparatorChar + "sdk-smoke", await output);
            Assert.True(Directory.Exists(Path.Combine(scope.Path, "sdk-smoke")));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(output, error);
            Assert.True(persistedPaths.SequenceEqual(ReadPersistedPaths()),
                "Persisted User/Machine PATH or value kind changed; no restoration was attempted.");
        }
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("packaging")]
    [InlineData("sdk")]
    public async Task ActualChild_ReceivesOnlySyntheticState(string route)
    {
        using var root = new TempDirectory();
        var profile = SyntheticCopilotEnvironment.CreateInside(root.Path, "profile");
        var existingEvidence = WriteEvidence(root.Path);
        var report = Path.Combine(root.Path, "child-report.json");
        var probe = Path.Combine(AppContext.BaseDirectory, "Phantom.Workspaces.Test.WindowsProcessProbe.exe");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (route == "sdk")
        {
            var options = new CopilotClientOptions
            {
                Connection = RuntimeConnection.ForStdio(probe, ["--sdk-isolation-report", report]),
                Mode = CopilotClientMode.CopilotCli,
            };
            IsolatedCopilotClientFactory.PrepareOptions(options, profile);
            await using var client = new CopilotClient(options);
            // The owned stand-in records its environment and exits without serving JSON-RPC.
            await Assert.ThrowsAnyAsync<Exception>(() => client.StartAsync(timeout.Token));
        }
        else
        {
            var startInfo = new ProcessStartInfo(probe) { UseShellExecute = false };
            startInfo.Environment["TEMP"] = AppContext.BaseDirectory;
            startInfo.Environment["TMP"] = AppContext.BaseDirectory;
            startInfo.Environment["HOME"] = AppContext.BaseDirectory;
            if (route == "packaging")
            {
                var repository = new DirectoryInfo(AppContext.BaseDirectory);
                while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "Phantom.Workspaces.slnx")))
                    repository = repository.Parent;
                Assert.NotNull(repository);
                static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
                startInfo.FileName = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
                startInfo.ArgumentList.Add("-NoProfile");
                startInfo.ArgumentList.Add("-NonInteractive");
                startInfo.ArgumentList.Add("-Command");
                startInfo.ArgumentList.Add(
                    $"Add-Type -Path {Quote(Path.Combine(repository.FullName, "Phantom.Workspaces.Testing", "SyntheticCopilotEnvironment.cs"))}; " +
                    "$handoff = [System.Collections.Generic.Dictionary[string,string]]::new(); " +
                    "Get-ChildItem Env:PHANTOM_TEST_STORAGE_* | ForEach-Object { $handoff.Add($_.Name, $_.Value) }; " +
                    $"$profile = [Phantom.Workspaces.Testing.SyntheticCopilotEnvironment]::new({Quote(profile.RootDirectory)}, $handoff); " +
                    $"$result = & {Quote(Path.Combine(repository.FullName, "packaging", "validate", "Invoke-BoundedProcess.ps1"))} " +
                    $"-FileName {Quote(probe)} -ProcessArguments @('--sdk-isolation-report', {Quote(report)}) " +
                    "-TimeoutSeconds 20 -SyntheticCopilotEnvironment $profile; exit $result.ExitCode");
            }
            else
            {
                startInfo.ArgumentList.Add("--sdk-isolation-report");
                startInfo.ArgumentList.Add(report);
            }
            profile.ApplyTo(startInfo);
            Assert.Equal("false", startInfo.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]);
            SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(startInfo);
            using var child = new Process { StartInfo = startInfo };
            Assert.True(child.Start());
            try
            {
                await child.WaitForExitAsync(timeout.Token);
                Assert.Equal(0, child.ExitCode);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync();
                }
            }
        }
        using var result = JsonDocument.Parse(await File.ReadAllTextAsync(report, timeout.Token));
        var body = result.RootElement;
        Assert.Equal(profile.WorkingDirectory, body.GetProperty("WorkingDirectory").GetString());
        Assert.Equal(profile.Environment["HOME"], body.GetProperty("Home").GetString());
        Assert.Equal(profile.CopilotHome, body.GetProperty("CopilotHome").GetString());
        Assert.Equal(profile.Environment["COPILOT_CACHE_HOME"], body.GetProperty("CacheHome").GetString());
        Assert.Equal("1", body.GetProperty("DisableKeytar").GetString());
        Assert.Equal("false", body.GetProperty("ToolPathRegistration").GetString());
        Assert.Equal("false", body.GetProperty("NestedToolPathRegistration").GetString());
        Assert.False(body.GetProperty("AuthenticationPresent").GetBoolean());
        Assert.Equal(typeof(SyntheticCopilotEnvironmentTests).Assembly.Location,
            body.GetProperty("BrokerBinary").GetString(), ignoreCase: OperatingSystem.IsWindows());
        Assert.Equal(TestStorageBroker.Shared.BaseDirectory, body.GetProperty("BrokerBase").GetString());
        foreach (var write in body.GetProperty("Writes").EnumerateObject())
        {
            var path = Assert.IsType<string>(write.Value.GetString());
            Assert.StartsWith(root.Path + Path.DirectorySeparatorChar, path);
            Assert.Equal(write.Name, File.ReadAllText(path));
        }
        var nested = Assert.IsType<string>(body.GetProperty("NestedClient").GetString());
        Assert.StartsWith(root.Path + Path.DirectorySeparatorChar, nested);
        Assert.Equal("nested client", File.ReadAllText(nested));
        Assert.Equal("case data", File.ReadAllText(existingEvidence));
        if (route == "sdk")
            Assert.Contains(body.GetProperty("Arguments").EnumerateArray(),
                value => value.GetString() == "--no-auto-login");
    }

    [Fact]
    public void ProcessEnvironment_ReplacesAmbientStateAndAuthentication()
    {
        using var root = new TempDirectory();
        var profile = SyntheticCopilotEnvironment.CreateInside(root.Path, "profile");
        var process = new ProcessStartInfo("synthetic-child");
        process.Environment["GH_TOKEN"] = "synthetic-ambient-token";
        process.Environment["COPILOT_SDK_DEFAULT_CONNECTION"] = "synthetic-ambient-connection";
        process.Environment["COPILOT_CLI_PATH"] = "synthetic-host-cli";
        profile.ApplyTo(process);

        Assert.Equal(profile.WorkingDirectory, process.WorkingDirectory);
        Assert.Equal(profile.Environment.Count, process.Environment.Count);
        foreach (var entry in profile.Environment)
            Assert.Equal(entry.Value, process.Environment[entry.Key]);
        Assert.DoesNotContain("GH_TOKEN", process.Environment.Keys);
        Assert.DoesNotContain("COPILOT_SDK_DEFAULT_CONNECTION", process.Environment.Keys);
        Assert.DoesNotContain("COPILOT_CLI_PATH", process.Environment.Keys);
        Assert.Equal("1", process.Environment["COPILOT_DISABLE_KEYTAR"]);
        Assert.Equal("false", process.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"]);
        Assert.Equal("false", process.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]);
        Assert.Equal("1", process.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"]);
        foreach (var name in new[]
                 {
                     "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "COPILOT_HOME",
                     "COPILOT_CACHE_HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME",
                     "XDG_STATE_HOME", "XDG_CACHE_HOME", "GH_CONFIG_DIR", "TEMP", "TMP", "NUGET_PACKAGES",
                 })
        {
            var value = Assert.IsType<string>(process.Environment[name]);
            Assert.StartsWith(root.Path + Path.DirectorySeparatorChar, value);
            Assert.True(Directory.Exists(value), name);
        }
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    [InlineData("false", true)]
    [InlineData("false", false)]
    public async Task BoundedProcess_FinalOverride_ValidatedBeforeRecordingChild(string? value, bool replace)
    {
        using var root = TempDirectory.ForTest("bounded-optout");
        var profile = SyntheticCopilotEnvironment.CreateInside(root.Path, "profile");
        var report = Path.Combine(root.Path, "recording-child.json");
        static string Quote(string text) => "'" + text.Replace("'", "''") + "'";
        var repository = TestStorageBroker.FindCheckoutRoot();
        var probe = Path.Combine(AppContext.BaseDirectory, "Phantom.Workspaces.Test.WindowsProcessProbe.exe");
        var overrideExpression = value is null ? "$null" : Quote(value);
        var command =
            $"Add-Type -Path {Quote(Path.Combine(repository, "Phantom.Workspaces.Testing", "SyntheticCopilotEnvironment.cs"))}; " +
            "$handoff = [System.Collections.Generic.Dictionary[string,string]]::new(); " +
            "Get-ChildItem Env:PHANTOM_TEST_STORAGE_* | ForEach-Object { $handoff.Add($_.Name, $_.Value) }; " +
            $"$profile = [Phantom.Workspaces.Testing.SyntheticCopilotEnvironment]::new({Quote(profile.RootDirectory)}, $handoff); " +
            $"$result = & {Quote(Path.Combine(repository, "packaging", "validate", "Invoke-BoundedProcess.ps1"))} " +
            $"-FileName {Quote(probe)} -ProcessArguments @('--sdk-isolation-report', {Quote(report)}) " +
            $"-TimeoutSeconds 20 {(replace ? "-SyntheticCopilotEnvironment $profile " : "")}" +
            $"-EnvironmentVariables @{{ DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = {overrideExpression} }}; exit $result.ExitCode";
        var start = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        profile.ApplyTo(start);
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("$ErrorActionPreference = 'Stop'; " + command);
        SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(start);
        using var use = profile.AcquireUse("Packaging opt-out recording child exit and pipe drains");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(output, error);
            if (value == "false")
            {
                Assert.True(process.ExitCode == 0, (await output) + (await error));
                using var result = JsonDocument.Parse(await File.ReadAllTextAsync(report));
                Assert.Equal("false", result.RootElement.GetProperty("ToolPathRegistration").GetString());
            }
            else
            {
                Assert.NotEqual(0, process.ExitCode);
                Assert.Contains("global-tool PATH registration", await error);
                Assert.False(File.Exists(report), "The recording child must not start with an unsafe environment.");
            }
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(output, error);
        }
    }

    [Theory]
    [InlineData("fail")]
    [InlineData("cancel")]
    [InlineData("terminate")]
    public async Task ChildProcess_FailureCancellationOrTermination_NeverEnablesPathPersistence(string lifecycle)
    {
        using var root = TempDirectory.ForTest("lifecycle-optout");
        var profile = SyntheticCopilotEnvironment.CreateInside(root.Path, "profile");
        var report = Path.Combine(root.Path, "lifecycle-report.json");
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Phantom.Workspaces.Test.WindowsProcessProbe.exe"))
        {
            UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        profile.ApplyTo(start);
        foreach (var argument in new[] { "--sdk-isolation-report", report, lifecycle == "fail" ? "fail" : "wait" })
            start.ArgumentList.Add(argument);
        Assert.Equal("false", start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]);
        SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(start);
        using var use = profile.AcquireUse("Harmless lifecycle recording child exit and pipe drains");
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            if (lifecycle != "fail")
            {
                Assert.Equal("ISOLATION_REPORT_READY", await process.StandardOutput.ReadLineAsync(deadline.Token));
                if (lifecycle == "cancel")
                {
                    using var canceled = new CancellationTokenSource();
                    canceled.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => process.WaitForExitAsync(canceled.Token));
                }
                process.Kill(entireProcessTree: true);
            }
            await process.WaitForExitAsync(deadline.Token);
            Assert.NotEqual(0, process.ExitCode);
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(report, deadline.Token));
            Assert.Equal("false", result.RootElement.GetProperty("ToolPathRegistration").GetString());
            Assert.Equal("false", result.RootElement.GetProperty("NestedToolPathRegistration").GetString());
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(process.StandardOutput.ReadToEndAsync(), error);
        }
    }

    [Fact]
    public void ClientAndSessions_UseSyntheticStateWithoutReplacingSelectedRuntime()
    {
        using var root = new TempDirectory();
        var profile = SyntheticCopilotEnvironment.CreateInside(root.Path, "profile");
        var selected = RuntimeConnection.ForStdio("synthetic-paired-wrapper", ["synthetic-policy"]);
        selected.Environment = new Dictionary<string, string> { ["GH_TOKEN"] = "synthetic-ambient-token" };
        var options = new CopilotClientOptions
        {
            Connection = selected,
            WorkingDirectory = "synthetic-unisolated-directory",
            BaseDirectory = "synthetic-unisolated-home",
            Environment = new Dictionary<string, string> { ["GITHUB_TOKEN"] = "synthetic-token" },
            UseLoggedInUser = true,
        };
        IsolatedCopilotClientFactory.PrepareOptions(options, profile);
        var create = new SessionConfig { WorkingDirectory = "synthetic-user-directory" };
        var resume = new ResumeSessionConfig { ConfigDirectory = "synthetic-user-config" };
        IsolatedCopilotClientFactory.PrepareSession(create, profile);
        IsolatedCopilotClientFactory.PrepareSession(resume, profile);

        Assert.Same(selected, options.Connection);
        Assert.Equal("synthetic-paired-wrapper", selected.Path);
        Assert.Equal(["synthetic-policy"], selected.Args);
        Assert.Null(options.Environment);
        Assert.Same(profile.Environment, selected.Environment);
        Assert.Equal(profile.CopilotHome, options.BaseDirectory);
        Assert.Equal(profile.WorkingDirectory, options.WorkingDirectory);
        Assert.False(options.UseLoggedInUser);
        foreach (var config in new SessionConfigBase[] { create, resume })
        {
            Assert.Equal(profile.CopilotHome, config.ConfigDirectory);
            Assert.Equal(profile.WorkingDirectory, config.WorkingDirectory);
            Assert.False(config.EnableConfigDiscovery);
        }
    }

    [Fact]
    public void Client_RejectsExistingRuntimeAndExplicitGitHubAuthentication()
    {
        using var root = new TempDirectory();
        var profile = SyntheticCopilotEnvironment.CreateInside(root.Path, "profile");
        Assert.Throws<InvalidOperationException>(() => IsolatedCopilotClientFactory.PrepareOptions(
            new CopilotClientOptions { Connection = RuntimeConnection.ForUri("localhost:12345") }, profile));
        Assert.Throws<InvalidOperationException>(() => IsolatedCopilotClientFactory.PrepareOptions(
            new CopilotClientOptions { GitHubToken = "synthetic-explicit-token" }, profile));
    }

    [Fact]
    public void PairedPayload_DoesNotFallBackToHostDiscovery()
    {
        using var root = new TempDirectory();
        Assert.Throws<FileNotFoundException>(() => SyntheticCopilotEnvironment.PairedCliPath(root.Path));
        var native = Path.Combine(root.Path, "runtimes",
            System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, "native");
        Directory.CreateDirectory(native);
        var expected = Path.Combine(native, "copilot.exe");
        File.WriteAllText(expected, "synthetic payload placeholder; never executed");
        Assert.Equal(expected, SyntheticCopilotEnvironment.PairedCliPath(root.Path));
    }

    private static (object? Value, int? Kind)[] ReadPersistedPaths()
    {
        if (!OperatingSystem.IsWindows()) return [];
        using var user = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Environment", writable: false);
        using var machine = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment", writable: false);
        var result = new List<(object?, int?)>();
        foreach (var key in new[] { user, machine })
        {
            var value = key?.GetValue("Path", null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames);
            result.Add((value, value is null ? null : (int)key!.GetValueKind("Path")));
        }
        return result.ToArray();
    }
}
