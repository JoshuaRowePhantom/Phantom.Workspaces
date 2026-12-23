namespace Phantom.Workspaces.Install.Tests;

[Collection(MxcIntegrationCollection.Name)]
public sealed class CopilotWrapperPackagingTests
{
    [Fact]
    public async Task RuntimePayload_BrokerOwnedSyntheticCache_PublishesCompleteValidatedPayload()
    {
        using var original = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        using var project = new MxcRepositoryTestSupport.TestDirectory();
        using var payload = new MxcRepositoryTestSupport.TestDirectory();
        using var artifacts = new MxcRepositoryTestSupport.TestDirectory();
        using var normal = new MxcRepositoryTestSupport.TestDirectory();
        var cache = Path.Combine(project.Path, "obj", "mxcw", Path.GetFileName(original.CacheDirectory));
        foreach (var source in Directory.EnumerateFiles(original.CacheDirectory, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(cache, Path.GetRelativePath(original.CacheDirectory, source));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination);
        }
        File.WriteAllText(Path.Combine(project.Path, "obj", "mxcw.lock"), "");
        var pointer = Path.Combine(project.Path, "prerequisite.path");
        File.WriteAllText(pointer, cache);
        using var synthetic = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite(pointer);
        var manifestHash = MxcRepositoryTestSupport.ComputeSha256(synthetic.ManifestFile);
        var result = await MxcRepositoryTestSupport.InvokeAsync("dotnet",
            MxcRepositoryTestSupport.CreateCopilotRuntimePayloadArguments(
                payload.Path, artifacts.Path, normal.Path, synthetic));
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        var native = Path.Combine(payload.Path, "runtimes", "win-x64", "native");
        foreach (var name in new[] { "phantom-copilot-wrapper.exe", "copilot.exe", "copilot-runtime.exe",
                     "copilot_runtime.dll", "runtime.node", "mxc_ffi.dll", "plm.exe", "LICENSE.md", "MXC-LICENSE.md" })
            Assert.Equal(synthetic.ArtifactSha256("prepared/" + name),
                MxcRepositoryTestSupport.ComputeSha256(Path.Combine(native, name)));
        Assert.Empty(Directory.GetFileSystemEntries(normal.Path));
        Assert.Equal(cache, File.ReadAllText(pointer));
        Assert.Equal(manifestHash, MxcRepositoryTestSupport.ComputeSha256(synthetic.ManifestFile));
    }

    [Fact]
    public void RuntimePayload_CommandUsesFocusedIsolatedNonReusableBuild()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        var arguments = MxcRepositoryTestSupport.CreateCopilotRuntimePayloadArguments(
            "payload",
            "isolated-artifacts",
            "empty-normal-output",
            prerequisite);

        Assert.Contains("--disable-build-servers", arguments);
        Assert.Contains("-m:1", arguments);
        Assert.Contains("/nodeReuse:false", arguments);
        Assert.Contains("-p:UseSharedCompilation=false", arguments);
        Assert.Contains("-p:UseArtifactsOutput=true", arguments);
        Assert.Contains("-p:ArtifactsPath=isolated-artifacts", arguments);
        Assert.Contains(
            $"-p:OutDir=empty-normal-output{Path.DirectorySeparatorChar}",
            arguments);
        Assert.Contains("-t:PublishCopilotRuntimeLoose;PublishMxcRuntimeLoose", arguments);
        Assert.Contains("-p:NoBuild=true", arguments);
        Assert.Contains("-p:UsePreparedCopilotPayloadForTests=true", arguments);
        Assert.Contains(
            $"-p:PreparedCopilotPayloadDirectory={prerequisite.PreparedDirectory}",
            arguments);
        Assert.Contains(
            $"-p:PreparedCopilotPayloadFingerprint={prerequisite.Manifest.CacheKey}",
            arguments);
        Assert.Contains(
            $"-p:PreparedCopilotCliSha256={prerequisite.ArtifactSha256("prepared/copilot.exe")}",
            arguments);
        Assert.DoesNotContain("-restore", arguments);
        Assert.DoesNotContain("publish", arguments);
    }

    [Fact]
    public async Task RuntimePayload_WinX64_IncludesSdkRuntimePairAndSidecars()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = new MxcRepositoryTestSupport.TestDirectory(
            cleanupProgress: message => Console.WriteLine($"Copilot payload {message}"));
        await using var buildArtifacts = new MxcRepositoryTestSupport.TestDirectory(
            cleanupProgress: message => Console.WriteLine($"Copilot build artifacts {message}"));
        await using var emptyNormalOutput = new MxcRepositoryTestSupport.TestDirectory(
            cleanupProgress: message => Console.WriteLine($"Empty normal output {message}"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(emptyNormalOutput.Path));

        var payloadAssembly = await MxcRepositoryTestSupport.InvokeAsync(
            "dotnet",
            MxcRepositoryTestSupport.CreateCopilotRuntimePayloadArguments(
                payload.Path,
                buildArtifacts.Path,
                emptyNormalOutput.Path,
                prerequisite));

        Assert.True(
            payloadAssembly.ExitCode == 0,
            $"Copilot payload assembly failed.\nSTDOUT:\n{payloadAssembly.StandardOutput}\nSTDERR:\n{payloadAssembly.StandardError}");
        Assert.True(payloadAssembly.DirectProcessInJob);
        Assert.Equal(0U, payloadAssembly.ActiveJobProcessesAfterCleanup);
        Assert.Empty(Directory.EnumerateFileSystemEntries(emptyNormalOutput.Path));

        var nativeDirectory = Path.Combine(payload.Path, "runtimes", "win-x64", "native");
        var expectedFiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["phantom-copilot-wrapper.exe"] = prerequisite.WrapperExecutable,
            ["copilot.exe"] = prerequisite.CopilotExecutable,
            ["copilot-runtime.exe"] = Path.Combine(prerequisite.PreparedDirectory, "copilot-runtime.exe"),
            ["copilot_runtime.dll"] = prerequisite.CopilotRuntimeLibrary,
            ["runtime.node"] = Path.Combine(prerequisite.PreparedDirectory, "runtime.node"),
            ["mxc_ffi.dll"] = prerequisite.MxcFfi,
            ["plm.exe"] = prerequisite.Plm,
            ["LICENSE.md"] = prerequisite.CopilotLicense,
            ["MXC-LICENSE.md"] = prerequisite.MxcLicense,
        };
        foreach (var (fileName, preparedSource) in expectedFiles)
        {
            var file = new FileInfo(Path.Combine(nativeDirectory, fileName));
            Assert.True(file.Exists, $"Published payload is missing '{fileName}'.");
            Assert.True(file.Length > 0, $"Published payload contains an empty '{fileName}'.");
            Assert.Equal(await HashFileAsync(preparedSource), await HashFileAsync(file.FullName));
        }

        var validation = await MxcRepositoryTestSupport.InvokePowerShellAsync(
            "packaging",
            "validate",
            "Assert-CopilotRuntimePayload.ps1",
            "-PayloadDirectory", payload.Path,
            "-RuntimeIdentifier", "win-x64",
            "-SkipSdkStartupSmoke");
        Assert.Equal(0, validation.ExitCode);
        Assert.Contains(
            "Copilot runtime payload validation passed",
            validation.StandardOutput,
            StringComparison.Ordinal);
        Assert.NotEqual(
            await HashFileAsync(prerequisite.WrapperExecutable),
            await HashFileAsync(Path.Combine(nativeDirectory, "copilot-runtime.exe")));
    }

    [Fact]
    public async Task RuntimePayload_MissingSdkRuntimeWrapper_FailsValidation()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = CreateValidatorPayload(prerequisite);
        File.Delete(Path.Combine(payload.Path, "runtimes", "win-x64", "native", "copilot-runtime.exe"));

        var validation = await MxcRepositoryTestSupport.InvokePowerShellAsync(
            "packaging", "validate", "Assert-CopilotRuntimePayload.ps1",
            "-PayloadDirectory", payload.Path,
            "-RuntimeIdentifier", "win-x64",
            "-SkipStartupSmoke");
        Assert.NotEqual(0, validation.ExitCode);
        Assert.Contains("SDK runtime wrapper missing", validation.StandardError + validation.StandardOutput);
    }

    [Fact]
    public async Task RuntimePayload_MissingSdkRuntimeNode_FailsValidation()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = CreateValidatorPayload(prerequisite);
        File.Delete(Path.Combine(payload.Path, "runtimes", "win-x64", "native", "runtime.node"));

        var validation = await MxcRepositoryTestSupport.InvokePowerShellAsync(
            "packaging", "validate", "Assert-CopilotRuntimePayload.ps1",
            "-PayloadDirectory", payload.Path,
            "-RuntimeIdentifier", "win-x64",
            "-SkipStartupSmoke");
        Assert.NotEqual(0, validation.ExitCode);
        Assert.Contains("SDK runtime.node sidecar missing", validation.StandardError + validation.StandardOutput);
    }

    [Fact]
    public async Task RuntimePayload_UnequalSdkRuntimePair_FailsPublish()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var source = new MxcRepositoryTestSupport.TestDirectory();
        await using var payload = new MxcRepositoryTestSupport.TestDirectory();
        var nativeSource = Path.Combine(source.Path, "runtimes", "win-x64", "native");
        var nativeDestination = Path.Combine(payload.Path, "runtimes", "win-x64", "native");
        Directory.CreateDirectory(nativeSource);
        Directory.CreateDirectory(nativeDestination);
        File.Copy(prerequisite.CopilotExecutable, Path.Combine(nativeSource, "copilot.exe"));
        File.Copy(prerequisite.CopilotRuntimeLibrary, Path.Combine(nativeSource, "copilot-runtime.exe"));
        File.Copy(Path.Combine(prerequisite.PreparedDirectory, "runtime.node"),
            Path.Combine(nativeSource, "runtime.node"));
        File.Copy(prerequisite.CopilotLicense, Path.Combine(nativeSource, "LICENSE.md"));
        File.Copy(prerequisite.WrapperExecutable,
            Path.Combine(nativeDestination, "phantom-copilot-wrapper.exe"));

        var publish = await MxcRepositoryTestSupport.InvokeAsync(
            "dotnet",
            "msbuild",
            Path.Combine(MxcRepositoryTestSupport.Root.FullName,
                "Phantom.Workspaces", "Phantom.Workspaces.csproj"),
            "-nologo", "-m:1", "/nodeReuse:false",
            "-t:PublishCopilotRuntimeLoose",
            "-p:Configuration=Debug",
            "-p:RuntimeIdentifier=win-x64",
            "-p:NoBuild=true",
            "-p:SkipCopilotWrapperPublish=true",
            $"-p:OutDir={source.Path}{Path.DirectorySeparatorChar}",
            $"-p:PublishDir={payload.Path}{Path.DirectorySeparatorChar}");

        Assert.NotEqual(0, publish.ExitCode);
        Assert.Contains("Copilot SDK runtime pair does not match",
            publish.StandardError + publish.StandardOutput);
        Assert.False(File.Exists(Path.Combine(nativeDestination, "copilot-runtime.exe")));
    }

    [Fact]
    public async Task RuntimeZip_SdkRuntimePairPreserved_PassesValidation()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = CreateValidatorPayload(prerequisite);
        await using var archive = new MxcRepositoryTestSupport.TestDirectory();
        var zip = Path.Combine(archive.Path, "release.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(payload.Path, zip);
        var validation = await MxcRepositoryTestSupport.InvokePowerShellAsync(
            "packaging", "validate", "Assert-CopilotRuntimeZip.ps1",
            "-ZipPath", zip, "-RuntimeIdentifier", "win-x64", "-SkipStartupSmoke");
        Assert.Equal(0, validation.ExitCode);
        File.Delete(Path.Combine(payload.Path, "runtimes", "win-x64", "native", "copilot-runtime.exe"));
        var brokenZip = Path.Combine(archive.Path, "broken.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(payload.Path, brokenZip);
        var broken = await MxcRepositoryTestSupport.InvokePowerShellAsync(
            "packaging", "validate", "Assert-CopilotRuntimeZip.ps1",
            "-ZipPath", brokenZip, "-RuntimeIdentifier", "win-x64", "-SkipStartupSmoke");
        Assert.NotEqual(0, broken.ExitCode);
        Assert.Contains("SDK runtime wrapper missing", broken.StandardError + broken.StandardOutput);
    }

    [Fact]
    [Trait("Category", "SlowLayout")]
    public async Task RuntimePayload_DeveloperBuildRun_IncludesContainmentWrapperAndDependencies()
    {
        var root = MxcRepositoryTestSupport.Root.FullName;
        var prepared = await MxcRepositoryTestSupport.InvokePowerShellAsync(
            Path.Combine(root, "scripts", "run-desktop.ps1"),
            new MxcRepositoryTestSupport.InvocationOptions { Timeout = TimeSpan.FromMinutes(10) },
            "-PrepareOnly");
        Assert.True(prepared.ExitCode == 0,
            $"Developer publish failed.\nSTDOUT:\n{prepared.StandardOutput}\nSTDERR:\n{prepared.StandardError}");

        var executable = Path.Combine(root, "Phantom.Workspaces", "bin", "Debug", "desktop", "publish",
            "Phantom.Workspaces.exe");
        Assert.Equal(executable, prepared.StandardOutput.TrimEnd().Split('\n')[^1].TrimEnd('\r'));
        Assert.True(File.Exists(executable));
        Assert.Contains("Copilot runtime payload validation passed", prepared.StandardOutput);
        Assert.Contains("MXC runtime payload validation passed", prepared.StandardOutput);
    }

    [Fact]
    public async Task RuntimeZip_ExtractedInstalledLayout_StartsRealSdkWithoutExplicitCredentials()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = CreateValidatorPayload(prerequisite);
        CopyStagedSdkAssets(prerequisite, payload.Path);
        await using var archive = new MxcRepositoryTestSupport.TestDirectory();
        var zip = Path.Combine(archive.Path, "installed-layout.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(payload.Path, zip);

        var validation = await MxcRepositoryTestSupport.InvokePowerShellAsync(
            Path.Combine(MxcRepositoryTestSupport.Root.FullName, "packaging", "validate",
                "Assert-CopilotRuntimeZip.ps1"),
            new MxcRepositoryTestSupport.InvocationOptions { Timeout = TimeSpan.FromMinutes(3) },
            "-ZipPath", zip, "-RuntimeIdentifier", "win-x64");

        Assert.True(validation.ExitCode == 0,
            $"Extracted ZIP SDK startup failed.\nSTDOUT:\n{validation.StandardOutput}\nSTDERR:\n{validation.StandardError}");
        Assert.Contains("Copilot SDK StartAsync succeeded", validation.StandardOutput);
        Assert.Contains("Release zip runtime payload validation passed", validation.StandardOutput);
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid-inherited-connection")]
    public async Task CopilotRuntimePayload_CompatibleSdkAndRuntime_StartsSdkClient(
        string inheritedConnection)
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = CreateValidatorPayload(prerequisite);
        CopyStagedSdkAssets(prerequisite, payload.Path);

        await using var scripts = new MxcRepositoryTestSupport.TestDirectory();
        var script = Path.Combine(scripts.Path, "validate-payload.ps1");
        await File.WriteAllTextAsync(script, """
            param($Validator, $Payload, $InheritedCli, $InheritedConnection)
            $env:COPILOT_CLI_PATH = $InheritedCli
            $env:COPILOT_SDK_DEFAULT_CONNECTION = $InheritedConnection
            & $Validator -PayloadDirectory $Payload -RuntimeIdentifier win-x64
            exit $LASTEXITCODE
            """);
        var validation = await MxcRepositoryTestSupport.InvokePowerShellAsync(
            script,
            new MxcRepositoryTestSupport.InvocationOptions { Timeout = TimeSpan.FromSeconds(90) },
            "-Validator", Path.Combine(MxcRepositoryTestSupport.Root.FullName, "packaging", "validate",
                "Assert-CopilotRuntimePayload.ps1"),
            "-Payload", payload.Path,
            "-InheritedCli", Path.Combine(scripts.Path, "not-the-payload.exe"),
            "-InheritedConnection", inheritedConnection);
        Assert.True(validation.ExitCode == 0,
            $"SDK startup failed.\nSTDOUT:\n{validation.StandardOutput}\nSTDERR:\n{validation.StandardError}");
        Assert.Contains("Copilot SDK StartAsync succeeded", validation.StandardOutput);
    }

    [Fact]
    public async Task CopilotRuntimePayload_MissingPayloadCli_DoesNotFallBackToInheritedRuntime()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = new MxcRepositoryTestSupport.TestDirectory();
        await using var scripts = new MxcRepositoryTestSupport.TestDirectory();
        var script = Path.Combine(scripts.Path, "probe-missing-payload.ps1");
        await File.WriteAllTextAsync(script, """
            param($Probe, $Payload, $InheritedCli)
            $env:COPILOT_CLI_PATH = $InheritedCli
            $env:COPILOT_SDK_DEFAULT_CONNECTION = 'stdio'
            dotnet run --disable-build-servers -p:UseSharedCompilation=false --project $Probe --configuration Release -- $Payload
            exit $LASTEXITCODE
            """);
        var result = await MxcRepositoryTestSupport.InvokePowerShellAsync(
            script,
            new MxcRepositoryTestSupport.InvocationOptions { Timeout = TimeSpan.FromSeconds(90) },
            "-Probe", Path.Combine(MxcRepositoryTestSupport.Root.FullName, "packaging", "validate",
                "CopilotSdkStartupProbe", "CopilotSdkStartupProbe.csproj"),
            "-Payload", payload.Path, "-InheritedCli", prerequisite.CopilotExecutable);

        Assert.NotEqual(0, result.ExitCode);
        Assert.DoesNotContain("Copilot SDK StartAsync succeeded", result.StandardOutput);
        Assert.Contains(Path.Combine(payload.Path, "runtimes", "win-x64", "native", "copilot.exe"),
            result.StandardOutput + result.StandardError);
    }

    [Fact]
    public async Task CopilotRuntimePayload_IncompatibleProtocol_ReportsStartupFailure()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = CreateValidatorPayload(prerequisite);
        await using var scripts = new MxcRepositoryTestSupport.TestDirectory();
        var validatorDirectory = Path.Combine(MxcRepositoryTestSupport.Root.FullName, "packaging", "validate");
        var validator = Path.Combine(scripts.Path, "Assert-CopilotRuntimePayload.ps1");
        File.Copy(Path.Combine(validatorDirectory, "Assert-CopilotRuntimePayload.ps1"), validator);
        var boundedRunner = Path.Combine(validatorDirectory, "Invoke-BoundedProcess.ps1");
        await File.WriteAllTextAsync(Path.Combine(scripts.Path, "Invoke-BoundedProcess.ps1"), $$"""
            param($FileName, $ProcessArguments, $TimeoutSeconds, $StorageScope, $SyntheticCopilotEnvironment)
            if ($FileName -eq 'dotnet') {
                [pscustomobject]@{
                    ExitCode = 1
                    StandardOutput = ''
                    StandardError = 'SDK protocol version mismatch: SDK supports versions 3-3, but server reports version 4.'
                }
            } else {
                & '{{EscapePowerShellLiteral(boundedRunner)}}' @PSBoundParameters
            }
            """);
        var result = await MxcRepositoryTestSupport.InvokePowerShellAsync(
            validator, new MxcRepositoryTestSupport.InvocationOptions { Timeout = TimeSpan.FromSeconds(90) },
            "-PayloadDirectory", payload.Path, "-RuntimeIdentifier", "win-x64",
            "-RepositoryRoot", MxcRepositoryTestSupport.Root.FullName);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Installed payload Copilot SDK StartAsync failed", result.StandardOutput + result.StandardError);
        Assert.Contains("server reports version 4", result.StandardOutput + result.StandardError);
        Assert.DoesNotContain("Copilot runtime payload validation passed", result.StandardOutput);
    }

    private static void CopyStagedSdkAssets(
        MxcRepositoryTestSupport.CopilotWrapperPrerequisite prerequisite, string payloadDirectory)
    {
        var nativeDirectory = Path.Combine(payloadDirectory, "runtimes", "win-x64", "native");
        var stagedSdkDirectory = Path.GetDirectoryName(prerequisite.CopilotExecutable)!;
        foreach (var source in Directory.EnumerateFiles(stagedSdkDirectory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(stagedSdkDirectory, source);
            var destination = Path.Combine(nativeDirectory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
        }
    }

    [Fact]
    public async Task RuntimePayload_SdkStartupDeadline_TerminatesHungProbe()
    {
        await using var scripts = new MxcRepositoryTestSupport.TestDirectory();
        var runner = Path.Combine(MxcRepositoryTestSupport.Root.FullName, "packaging",
            "validate", "Invoke-BoundedProcess.ps1");
        var script = Path.Combine(scripts.Path, "hung-probe.ps1");
        var childIdPath = Path.Combine(scripts.Path, "child.pid");
        var blockedScript = Path.Combine(scripts.Path, "blocked.ps1");
        await File.WriteAllTextAsync(blockedScript,
            $$"""
            $child = Start-Process pwsh -ArgumentList '-NoProfile -NonInteractive -Command Wait-Event' -PassThru
            [IO.File]::WriteAllText('{{EscapePowerShellLiteral(childIdPath)}}', $child.Id.ToString())
            Wait-Event
            """);
        await File.WriteAllTextAsync(script,
            $$"""
            $ErrorActionPreference = 'Stop'
            & '{{EscapePowerShellLiteral(runner)}}' -FileName 'pwsh' `
                -ProcessArguments @('-NoProfile', '-NonInteractive', '-File',
                    '{{EscapePowerShellLiteral(blockedScript)}}') `
                -TimeoutSeconds 3 | Out-Null
            """);

        var result = await MxcRepositoryTestSupport.InvokeAsync(
            "pwsh", MxcRepositoryTestSupport.CreateValidatorInvocationOptions(),
            "-NoProfile", "-NonInteractive", "-File", script);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("exceeded its 3-second end-to-end deadline",
            result.StandardError + result.StandardOutput);
        Assert.True(File.Exists(childIdPath), "The blocked probe did not start its child process.");
        Assert.False(MxcRepositoryTestSupport.IsProcessRunning(int.Parse(
            await File.ReadAllTextAsync(childIdPath))));
        Assert.True(result.DirectProcessInJob);
        Assert.Equal(0U, result.ActiveJobProcessesAfterCleanup);
    }

    [Fact]
    public async Task RuntimePayload_BoundedRunner_ReturnsSingleProcessResult()
    {
        await using var scripts = new MxcRepositoryTestSupport.TestDirectory();
        var runner = Path.Combine(MxcRepositoryTestSupport.Root.FullName, "packaging",
            "validate", "Invoke-BoundedProcess.ps1");
        var script = Path.Combine(scripts.Path, "bounded-success.ps1");
        await File.WriteAllTextAsync(script,
            $$"""
            $ErrorActionPreference = 'Stop'
            $results = @(& '{{EscapePowerShellLiteral(runner)}}' -FileName 'pwsh' `
                -ProcessArguments @('-NoProfile', '-NonInteractive', '-Command', 'Write-Output SDK_READY') `
                -TimeoutSeconds 15)
            if ($results.Count -ne 1 -or $results[0].ExitCode -ne 0 -or
                $results[0].StandardOutput.Trim() -ne 'SDK_READY') {
                throw "Bounded runner returned unexpected process results: $($results.Count)"
            }
            Write-Output 'Bounded runner result verified'
            """);

        var result = await MxcRepositoryTestSupport.InvokeAsync(
            "pwsh", MxcRepositoryTestSupport.CreateValidatorInvocationOptions(),
            "-NoProfile", "-NonInteractive", "-File", script);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Bounded runner result verified", result.StandardOutput);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimePayload_GitHubFinalCommand_AcceptedNativeExitIsClean(
        bool useNativeErrorPreference)
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = CreateValidatorPayload(prerequisite);

        var result = await InvokeValidatorAsGitHubStepAsync(
            payload.Path,
            useNativeErrorPreference);

        Assert.True(
            result.ExitCode == 0,
            $"Validator leaked its accepted native exit.\nSTDOUT:\n{result.StandardOutput}\nSTDERR:\n{result.StandardError}");
        Assert.Contains(
            "Copilot runtime payload validation passed",
            result.StandardOutput,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimePayload_GitHubFinalCommand_UnexpectedNativeExitFails()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = CreateValidatorPayload(prerequisite);
        File.Copy(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "whoami.exe"),
            Path.Combine(payload.Path, "runtimes", "win-x64", "native", "copilot.exe"),
            overwrite: true);

        var result = await InvokeValidatorAsGitHubStepAsync(
            payload.Path,
            useNativeErrorPreference: true);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "did not reach expected server-mode argument validation (exit 0)",
            result.StandardError + result.StandardOutput,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimePayload_GitHubFinalCommand_NativeLaunchFailureFails()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = CreateValidatorPayload(prerequisite);
        await File.WriteAllTextAsync(
            Path.Combine(payload.Path, "runtimes", "win-x64", "native", "copilot.exe"),
            "not a Windows executable");

        var result = await InvokeValidatorAsGitHubStepAsync(
            payload.Path,
            useNativeErrorPreference: true);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "copilot.exe could not be launched",
            result.StandardError + result.StandardOutput,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimePayload_GitHubFinalCommand_NonExecutablePeFailsBeforeLaunch()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = CreateValidatorPayload(prerequisite);
        var executable = Path.Combine(
            payload.Path,
            "runtimes",
            "win-x64",
            "native",
            "copilot.exe");
        ClearExecutableImageCharacteristic(executable);

        var result = await InvokeValidatorAsGitHubStepAsync(
            payload.Path,
            useNativeErrorPreference: true);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "copilot.exe could not be launched",
            result.StandardError + result.StandardOutput,
            StringComparison.Ordinal);
        Assert.Contains(
            "invalid Windows executable image",
            result.StandardError + result.StandardOutput,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimePayload_GitHubFinalCommand_NativeLaunchFailure_CompletesRepeatedlyWithoutHang()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        var attempts = Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var payload = CreateValidatorPayload(prerequisite);
            await File.WriteAllTextAsync(
                Path.Combine(payload.Path, "runtimes", "win-x64", "native", "copilot.exe"),
                "not a Windows executable");
            return await InvokeValidatorAsGitHubStepAsync(
                payload.Path,
                useNativeErrorPreference: true);
        }).ToArray();

        var results = await Task.WhenAll(attempts);

        Assert.All(results, result =>
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains(
                "copilot.exe could not be launched",
                result.StandardError + result.StandardOutput,
                StringComparison.Ordinal);
            Assert.True(result.DirectProcessInJob);
            Assert.Equal(0U, result.ActiveJobProcessesAfterCleanup);
        });
    }

    [Fact]
    public void InvokeValidatorAsGitHubStep_UsesValidatorTimeout_NotLongRunningTimeout()
    {
        var options = MxcRepositoryTestSupport.CreateValidatorInvocationOptions();

        Assert.Equal(TimeSpan.FromSeconds(30), options.Timeout);
        Assert.True(options.Timeout < TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task RuntimePayload_MissingPreparedFingerprint_FailsClosed()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = new MxcRepositoryTestSupport.TestDirectory();
        await using var buildArtifacts = new MxcRepositoryTestSupport.TestDirectory();
        await using var normalOutput = new MxcRepositoryTestSupport.TestDirectory();
        var fingerprint = ScenarioFingerprint();
        var preparedDirectory = CreateCanonicalPreparedDirectory(
            prerequisite,
            fingerprint);
        {
            var result = await MxcRepositoryTestSupport.InvokeAsync(
                "dotnet",
                MxcRepositoryTestSupport.CreateCopilotRuntimePayloadArguments(
                    payload.Path,
                    buildArtifacts.Path,
                    normalOutput.Path,
                    prerequisite with { CacheDirectory = Path.GetDirectoryName(preparedDirectory)! },
                    preparedDirectory: preparedDirectory,
                    preparedFingerprint: fingerprint));

            Assert.NotEqual(0, result.ExitCode);
            Assert.True((result.StandardError + result.StandardOutput).Contains(
                "prepared Copilot payload fingerprint file does not exist",
                StringComparison.OrdinalIgnoreCase), result.StandardError + result.StandardOutput);
            Assert.Empty(Directory.EnumerateFileSystemEntries(payload.Path));
        }
    }

    [Fact]
    public async Task RuntimePayload_WrongPreparedFingerprint_FailsClosed()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = new MxcRepositoryTestSupport.TestDirectory();
        await using var buildArtifacts = new MxcRepositoryTestSupport.TestDirectory();
        await using var normalOutput = new MxcRepositoryTestSupport.TestDirectory();
        var fingerprint = ScenarioFingerprint();
        var preparedDirectory = CreateCanonicalPreparedDirectory(
            prerequisite,
            fingerprint);
        File.WriteAllText(
            Path.Combine(Path.GetDirectoryName(preparedDirectory)!, "prerequisite.fingerprint"),
            new string('0', 64));
        {
            var result = await MxcRepositoryTestSupport.InvokeAsync(
                "dotnet",
                MxcRepositoryTestSupport.CreateCopilotRuntimePayloadArguments(
                    payload.Path,
                    buildArtifacts.Path,
                    normalOutput.Path,
                    prerequisite with { CacheDirectory = Path.GetDirectoryName(preparedDirectory)! },
                    preparedDirectory: preparedDirectory,
                    preparedFingerprint: fingerprint));

            Assert.NotEqual(0, result.ExitCode);
            Assert.True((result.StandardError + result.StandardOutput).Contains(
                "prepared Copilot payload fingerprint does not match",
                StringComparison.OrdinalIgnoreCase), result.StandardError + result.StandardOutput);
            Assert.Empty(Directory.EnumerateFileSystemEntries(payload.Path));
        }
    }

    [Fact]
    public async Task RuntimePayload_TamperedPreparedPath_FailsClosed()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = new MxcRepositoryTestSupport.TestDirectory();
        await using var buildArtifacts = new MxcRepositoryTestSupport.TestDirectory();
        await using var normalOutput = new MxcRepositoryTestSupport.TestDirectory();
        var nonCanonicalPath = Path.Combine(
            prerequisite.PreparedDirectory,
            "..",
            "prepared");

        var result = await MxcRepositoryTestSupport.InvokeAsync(
            "dotnet",
            MxcRepositoryTestSupport.CreateCopilotRuntimePayloadArguments(
                payload.Path,
                buildArtifacts.Path,
                normalOutput.Path,
                prerequisite,
                preparedDirectory: nonCanonicalPath));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "must be the canonical absolute 'prepared' directory",
            result.StandardError + result.StandardOutput,
            StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFileSystemEntries(payload.Path));
    }

    [Fact]
    public async Task RuntimePayload_TamperedPreparedHash_FailsClosed()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = new MxcRepositoryTestSupport.TestDirectory();
        await using var buildArtifacts = new MxcRepositoryTestSupport.TestDirectory();
        await using var normalOutput = new MxcRepositoryTestSupport.TestDirectory();

        var result = await MxcRepositoryTestSupport.InvokeAsync(
            "dotnet",
            MxcRepositoryTestSupport.CreateCopilotRuntimePayloadArguments(
                payload.Path,
                buildArtifacts.Path,
                normalOutput.Path,
                prerequisite,
                preparedCopilotCliSha256: new string('0', 64)));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "copilot.exe' does not match its provenance hash",
            result.StandardError + result.StandardOutput,
            StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFileSystemEntries(payload.Path));
    }

    [Fact]
    public async Task RuntimePayload_TamperedSdkRuntimeWrapperHash_FailsClosed()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = new MxcRepositoryTestSupport.TestDirectory();
        await using var artifacts = new MxcRepositoryTestSupport.TestDirectory();
        await using var normalOutput = new MxcRepositoryTestSupport.TestDirectory();
        var arguments = MxcRepositoryTestSupport.CreateCopilotRuntimePayloadArguments(
            payload.Path, artifacts.Path, normalOutput.Path, prerequisite);
        var expected = $"-p:PreparedCopilotSdkWrapperSha256={prerequisite.ArtifactSha256("prepared/copilot-runtime.exe")}";
        var index = Array.IndexOf(arguments, expected);
        Assert.True(index >= 0);
        arguments[index] = "-p:PreparedCopilotSdkWrapperSha256=" + new string('0', 64);

        var result = await MxcRepositoryTestSupport.InvokeAsync("dotnet", arguments);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("copilot-runtime.exe' does not match its provenance hash",
            result.StandardError + result.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFileSystemEntries(payload.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimePayload_PreparedPropertiesWithoutTestOptIn_FailClosed(bool customCacheProject)
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = new MxcRepositoryTestSupport.TestDirectory();
        await using var buildArtifacts = new MxcRepositoryTestSupport.TestDirectory();
        await using var normalOutput = new MxcRepositoryTestSupport.TestDirectory();

        var arguments = MxcRepositoryTestSupport.CreateCopilotRuntimePayloadArguments(
                payload.Path,
                buildArtifacts.Path,
                normalOutput.Path,
                prerequisite,
                usePreparedPayload: false);
        if (customCacheProject)
            arguments =
            [
                .. arguments.Where(argument =>
                    !argument.StartsWith("-p:Prepared", StringComparison.Ordinal) &&
                    !argument.StartsWith("-p:UsePrepared", StringComparison.Ordinal)),
                $"-p:PreparedCopilotPayloadProjectDirectory={payload.Path}"
            ];
        var result = await MxcRepositoryTestSupport.InvokeAsync("dotnet", arguments);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "prepared Copilot payload properties require explicit test-only opt-in",
            result.StandardError + result.StandardOutput,
            StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFileSystemEntries(payload.Path));
    }

    [Fact]
    public async Task RuntimePayload_ProductionBuildRefusesPreparedOverride()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var payload = new MxcRepositoryTestSupport.TestDirectory();
        await using var buildArtifacts = new MxcRepositoryTestSupport.TestDirectory();
        await using var normalOutput = new MxcRepositoryTestSupport.TestDirectory();

        var result = await MxcRepositoryTestSupport.InvokeAsync(
            "dotnet",
            MxcRepositoryTestSupport.CreateCopilotRuntimePayloadArguments(
                payload.Path,
                buildArtifacts.Path,
                normalOutput.Path,
                prerequisite,
                noBuild: false));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "may only be used by a build-free target invocation",
            result.StandardError + result.StandardOutput,
            StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFileSystemEntries(payload.Path));
    }

    [Fact]
    public async Task RuntimePayload_ConcurrentMatchingAndMismatchedRids_AreIsolated()
    {
        using var prerequisite = MxcRepositoryTestSupport.LoadCopilotWrapperPrerequisite();
        await using var matchingPayload = new MxcRepositoryTestSupport.TestDirectory();
        await using var matchingArtifacts = new MxcRepositoryTestSupport.TestDirectory();
        await using var matchingNormalOutput = new MxcRepositoryTestSupport.TestDirectory();
        await using var mismatchedPayload = new MxcRepositoryTestSupport.TestDirectory();
        await using var mismatchedArtifacts = new MxcRepositoryTestSupport.TestDirectory();
        await using var mismatchedNormalOutput = new MxcRepositoryTestSupport.TestDirectory();

        var results = await Task.WhenAll(
            MxcRepositoryTestSupport.InvokeAsync(
                "dotnet",
                MxcRepositoryTestSupport.CreateCopilotRuntimePayloadArguments(
                    matchingPayload.Path,
                    matchingArtifacts.Path,
                    matchingNormalOutput.Path,
                    prerequisite)),
            MxcRepositoryTestSupport.InvokeAsync(
                "dotnet",
                MxcRepositoryTestSupport.CreateCopilotRuntimePayloadArguments(
                    mismatchedPayload.Path,
                    mismatchedArtifacts.Path,
                    mismatchedNormalOutput.Path,
                    prerequisite,
                    runtimeIdentifier: "win-arm64")));

        Assert.Equal(0, results[0].ExitCode);
        Assert.NotEqual(0, results[1].ExitCode);
        Assert.Contains(
            "prepared Copilot payload RID 'win-x64' does not match 'win-arm64'",
            results[1].StandardError + results[1].StandardOutput,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            await HashFileAsync(prerequisite.CopilotExecutable),
            await HashFileAsync(Path.Combine(
                matchingPayload.Path,
                "runtimes",
                "win-x64",
                "native",
                "copilot.exe")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(mismatchedPayload.Path));
    }

    private static async Task<byte[]> HashFileAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return await System.Security.Cryptography.SHA256.HashDataAsync(stream);
    }

    private static MxcRepositoryTestSupport.TestDirectory CreateValidatorPayload(
        MxcRepositoryTestSupport.CopilotWrapperPrerequisite prerequisite)
    {
        var payload = new MxcRepositoryTestSupport.TestDirectory();
        var nativeDirectory = Path.Combine(payload.Path, "runtimes", "win-x64", "native");
        Directory.CreateDirectory(nativeDirectory);
        foreach (var (fileName, source) in new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["phantom-copilot-wrapper.exe"] = prerequisite.WrapperExecutable,
            ["copilot.exe"] = prerequisite.CopilotExecutable,
            ["copilot-runtime.exe"] = Path.Combine(prerequisite.PreparedDirectory, "copilot-runtime.exe"),
            ["copilot_runtime.dll"] = prerequisite.CopilotRuntimeLibrary,
            ["runtime.node"] = Path.Combine(prerequisite.PreparedDirectory, "runtime.node"),
            ["mxc_ffi.dll"] = prerequisite.MxcFfi,
            ["plm.exe"] = prerequisite.Plm,
            ["LICENSE.md"] = prerequisite.CopilotLicense,
            ["MXC-LICENSE.md"] = prerequisite.MxcLicense,
        })
        {
            File.Copy(source, Path.Combine(nativeDirectory, fileName));
        }

        return payload;
    }

    private static async Task<MxcRepositoryTestSupport.ProcessResult> InvokeValidatorAsGitHubStepAsync(
        string payloadDirectory,
        bool useNativeErrorPreference)
    {
        await using var scripts = new MxcRepositoryTestSupport.TestDirectory();
        var validator = Path.Combine(
            MxcRepositoryTestSupport.Root.FullName,
            "packaging",
            "validate",
            "Assert-CopilotRuntimePayload.ps1");
        var scriptPath = Path.Combine(scripts.Path, "github-step.ps1");
        await File.WriteAllTextAsync(
            scriptPath,
            $$"""
            $ErrorActionPreference = 'stop'
            $PSNativeCommandUseErrorActionPreference = ${{useNativeErrorPreference.ToString().ToLowerInvariant()}}
            & '{{EscapePowerShellLiteral(validator)}}' -PayloadDirectory '{{EscapePowerShellLiteral(payloadDirectory)}}' -RuntimeIdentifier 'win-x64' -SkipSdkStartupSmoke
            if ((Test-Path -LiteralPath variable:\LASTEXITCODE)) { exit $LASTEXITCODE }
            """);
        return await MxcRepositoryTestSupport.InvokeAsync(
            "pwsh",
            MxcRepositoryTestSupport.CreateValidatorInvocationOptions(),
            "-NoProfile",
            "-NonInteractive",
            "-File",
            scriptPath);
    }

    private static string EscapePowerShellLiteral(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    private static void ClearExecutableImageCharacteristic(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        stream.Position = 0x3c;
        var peHeaderOffset = reader.ReadInt32();
        stream.Position = peHeaderOffset + 22;
        var characteristics = reader.ReadUInt16();
        stream.Position -= sizeof(ushort);
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)(characteristics & ~0x0002));
    }

    private static string ScenarioFingerprint([System.Runtime.CompilerServices.CallerMemberName] string scenario = "") =>
        Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(scenario)))
            .ToLowerInvariant();

    private static string CreateCanonicalPreparedDirectory(
        MxcRepositoryTestSupport.CopilotWrapperPrerequisite prerequisite,
        string fingerprint)
    {
        using var owner = Phantom.Workspaces.Testing.TempDirectory.ForTest("prepared");
        File.WriteAllText(Path.Combine(owner.Path, "Install.Tests.csproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        var cacheRoot = Path.Combine(owner.Path, "obj", "mxcw");
        var cacheDirectory = Path.Combine(cacheRoot, fingerprint[..16]);
        Assert.False(Directory.Exists(cacheDirectory));
        var preparedDirectory = Path.Combine(cacheDirectory, "prepared");
        Directory.CreateDirectory(preparedDirectory);
        File.Copy(
            prerequisite.ManifestFile,
            Path.Combine(cacheDirectory, "prerequisite.json"));
        return preparedDirectory;
    }
}
