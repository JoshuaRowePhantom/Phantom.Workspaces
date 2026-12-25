using Phantom.Workspaces.Testing.Storage;
using System.Xml.Linq;

namespace Phantom.Workspaces.Install.Tests;

[Collection(MxcIntegrationCollection.Name)]
public sealed class Stage5ScriptStorageTests
{
    [Fact]
    public async Task PreparedPayload_CachedLeaseReentryRevalidatesPhysicalScopeAndPreservesSharing()
    {
        using var victim = new MxcRepositoryTestSupport.TestDirectory();
        using var driver = new MxcRepositoryTestSupport.TestDirectory();
        var moved = victim.Path + "-moved";
        var sentinel = Path.Combine(victim.Path, "sentinel");
        var receipt = Path.Combine(driver.Path, "move.outcome");
        var script = Path.Combine(driver.Path, "replace.ps1");
        File.WriteAllText(sentinel, "original");
        File.WriteAllText(script, """
            param($Victim, $Receipt)
            $ErrorActionPreference = 'Stop'
            [Environment]::CurrentDirectory = $PSScriptRoot
            Set-Location $PSScriptRoot
            $lock = Join-Path $Victim 'obj/mxcw.lock'
            $shared = [IO.File]::Open($lock, 'Open', 'Read', 'Read')
            $shared.Dispose()
            $exclusiveOpened = $false
            try {
                $exclusive = [IO.File]::Open($lock, 'Open', 'ReadWrite', 'None')
                $exclusive.Dispose()
                $exclusiveOpened = $true
            } catch [IO.IOException] {}
            if ($exclusiveOpened) { throw 'The build lease did not prevent an exclusive cache owner.' }
            try { [IO.Directory]::Move($Victim, "$Victim-moved") }
            catch {
                if (-not [OperatingSystem]::IsWindows()) { throw }
                [IO.File]::WriteAllText($Receipt, 'guard-blocked')
                return
            }
            [IO.Directory]::CreateDirectory($Victim) | Out-Null
            [IO.File]::WriteAllText((Join-Path $Victim 'sentinel'), 'replacement')
            [IO.File]::WriteAllText($Receipt, 'substituted')
            """);
        var project = Path.Combine(driver.Path, "LeaseProbe.csproj");
        XElement Hold() => new("HoldCopilotWrapperPrerequisiteLease",
            new XAttribute("CacheRoot", Path.Combine(victim.Path, "obj", "mxcw")),
            new XAttribute("ProjectDirectory", victim.Path));
        new XDocument(new XElement("Project",
            new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFramework", "net10.0")),
            new XElement("Import", new XAttribute("Project", Path.Combine(
                MxcRepositoryTestSupport.Root.FullName, "scripts", "CopilotWrapperPrerequisiteLease.targets"))),
            new XElement("Target", new XAttribute("Name", "LeaseProbe"),
                new XAttribute("DependsOnTargets", "CompileCopilotWrapperLeaseTask"),
                Hold(),
                new XElement("Exec", new XAttribute("Command",
                    $"pwsh -NoProfile -NonInteractive -File \"{script}\" -Victim \"{victim.Path}\" -Receipt \"{receipt}\"")),
                Hold(),
                new XElement("WriteLinesToFile", new XAttribute("File", sentinel),
                    new XAttribute("Lines", "lease-authorized"), new XAttribute("Overwrite", "true")))))
            .Save(project);
        try
        {
            var result = await MxcRepositoryTestSupport.InvokeAsync("dotnet",
                new MxcRepositoryTestSupport.InvocationOptions
                {
                    Timeout = TimeSpan.FromMinutes(2), StorageScopePath = victim.Path,
                },
                "msbuild", project, "-nologo", "/nodeReuse:false", "-target:LeaseProbe");
            Assert.True(File.Exists(receipt), result.StandardOutput + result.StandardError);
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal("guard-blocked", File.ReadAllText(receipt));
                Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
                Assert.Equal("lease-authorized", File.ReadAllText(sentinel).Trim());
            }
            else
            {
                Assert.Equal("substituted", File.ReadAllText(receipt));
                Assert.Equal("replacement", File.ReadAllText(sentinel));
                Assert.NotEqual(0, result.ExitCode);
                Assert.Contains("identity no longer matches issued ownership",
                    result.StandardOutput + result.StandardError);
                Assert.False(Directory.Exists(Path.Combine(victim.Path, "obj")));
            }
        }
        finally
        {
            if (Directory.Exists(moved))
            {
                Directory.Move(victim.Path, Path.Combine(driver.Path, "replacement-evidence"));
                Directory.Move(moved, victim.Path);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedPayload_CustomProjectRequiresActualIssuedScopeBeforeAnyWrites(bool issued)
    {
        using var project = new MxcRepositoryTestSupport.TestDirectory();
        using var otherOwner = new MxcRepositoryTestSupport.TestDirectory();
        var sentinel = Path.Combine(project.Path, "sentinel");
        File.WriteAllText(sentinel, "other owner's bytes");
        var result = await MxcRepositoryTestSupport.InvokeAsync("dotnet",
            new MxcRepositoryTestSupport.InvocationOptions
            {
                Timeout = TimeSpan.FromMinutes(2),
                StorageScopePath = issued ? project.Path : otherOwner.Path,
            },
            PreparedValidationArguments(project.Path));
        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal("other owner's bytes", File.ReadAllText(sentinel));
        if (issued)
        {
            Assert.Contains("prepared Copilot payload directory does not exist",
                result.StandardOutput + result.StandardError, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(project.Path, "obj", "mxcw.lock")));
        }
        else
        {
            Assert.Contains("no active broker-issued owner", result.StandardOutput + result.StandardError);
            Assert.False(Directory.Exists(Path.Combine(project.Path, "obj")));
            Assert.Equal(new[] { sentinel }, Directory.GetFileSystemEntries(project.Path));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedPayload_SubstitutedIssuedScopeIsRejectedBeforeLeaseMutation(bool reparse)
    {
        using var project = new MxcRepositoryTestSupport.TestDirectory();
        using var driver = new MxcRepositoryTestSupport.TestDirectory();
        var script = Path.Combine(driver.Path, "substitute.ps1");
        File.WriteAllText(script, """
            param($RepositoryRoot, $Reparse)
            $ErrorActionPreference = 'Stop'
            Set-Location $RepositoryRoot
            [Environment]::CurrentDirectory = $RepositoryRoot
            foreach ($variable in @('TEMP', 'TMP', 'TMPDIR', 'HOME', 'USERPROFILE',
                'DOTNET_CLI_HOME', 'APPDATA', 'LOCALAPPDATA', 'XDG_CONFIG_HOME',
                'XDG_CACHE_HOME', 'XDG_DATA_HOME', 'XDG_STATE_HOME')) {
                [Environment]::SetEnvironmentVariable($variable, $PSScriptRoot, 'Process')
            }
            $original = $env:PHANTOM_TEST_STORAGE_SCOPE
            $moved = "$original-moved"
            [IO.Directory]::Move($original, $moved)
            try {
                if ($Reparse -eq 'true') {
                    if ([OperatingSystem]::IsWindows()) {
                        & cmd /c mklink /J $original $moved
                        if ($LASTEXITCODE -ne 0) { throw 'Junction creation failed.' }
                    } else { [IO.Directory]::CreateSymbolicLink($original, $moved) | Out-Null }
                } else { [IO.Directory]::CreateDirectory($original) | Out-Null }
                [IO.File]::WriteAllText((Join-Path $original 'sentinel'), 'replacement')
                & dotnet msbuild (Join-Path $RepositoryRoot 'Phantom.Workspaces\Phantom.Workspaces.csproj') `
                    -nologo /nodeReuse:false -target:ValidatePreparedCopilotPayload `
                    -p:NoBuild=true -p:UsePreparedCopilotPayloadForTests=true `
                    "-p:PreparedCopilotPayloadProjectDirectory=$original" `
                    "-p:PreparedCopilotPayloadCacheRoot=$([IO.Path]::Combine($original, 'obj', 'mxcw'))"
                if ($LASTEXITCODE -eq 0) { throw 'Substituted scope accepted.' }
                if (Test-Path (Join-Path $original 'obj')) { throw 'Foreign obj was created.' }
                if ([IO.File]::ReadAllText((Join-Path $original 'sentinel')) -ne 'replacement') {
                    throw 'Foreign bytes changed.'
                }
            } finally {
                [IO.File]::Delete((Join-Path $original 'sentinel'))
                [IO.Directory]::Delete($original)
                [IO.Directory]::Move($moved, $original)
            }
            """);
        var result = await MxcRepositoryTestSupport.InvokeAsync("pwsh",
            new MxcRepositoryTestSupport.InvocationOptions
            {
                Timeout = TimeSpan.FromMinutes(2), StorageScopePath = project.Path,
            },
            "-NoProfile", "-NonInteractive", "-File", script,
            "-RepositoryRoot", MxcRepositoryTestSupport.Root.FullName,
            "-Reparse", reparse.ToString().ToLowerInvariant());
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        Assert.Contains(reparse ? "Reparse substitution is not storage ownership" :
            "handed-off scope or an ancestor was replaced", result.StandardOutput + result.StandardError);
        Assert.False(Directory.Exists(Path.Combine(project.Path, "obj")));
    }

    private static string[] PreparedValidationArguments(string project) =>
    [
        "msbuild", Path.Combine(MxcRepositoryTestSupport.Root.FullName,
            "Phantom.Workspaces", "Phantom.Workspaces.csproj"),
        "-nologo", "/nodeReuse:false", "-target:ValidatePreparedCopilotPayload",
        "-p:NoBuild=true", "-p:UsePreparedCopilotPayloadForTests=true",
        $"-p:PreparedCopilotPayloadProjectDirectory={project}",
        $"-p:PreparedCopilotPayloadCacheRoot={Path.Combine(project, "obj", "mxcw")}",
    ];

    [Theory]
    [InlineData("", false)]
    [InlineData("VSTestNoBuild", false)]
    [InlineData("NoBuild", false)]
    [InlineData("", true)]
    public async Task PrerequisiteTarget_ColdHostBuildPrecedesPreparationAndNoBuildNeverBuilds(
        string noBuildProperty,
        bool originalOrdering)
    {
        using var fixture = new MxcRepositoryTestSupport.TestDirectory();
        var project = Path.Combine(fixture.Path, "ColdHost.csproj");
        var receipt = Path.Combine(fixture.Path, "host.path");
        var source = System.Xml.Linq.XDocument.Parse(MxcRepositoryTestSupport.Read(
            "Phantom.Workspaces.Install.Tests", "Phantom.Workspaces.Install.Tests.csproj"));
        var targets = source.Root!.Elements("Target")
            .Where(target => ((string?)target.Attribute("Name")) is
                "BuildCopilotWrapperTestHost" or "PrepareCopilotWrapperTestPrerequisite")
            .Select(target => new System.Xml.Linq.XElement(target)).ToArray();
        var prepare = targets.Single(target =>
            (string?)target.Attribute("Name") == "PrepareCopilotWrapperTestPrerequisite");
        if (originalOrdering)
        {
            prepare.Attribute("DependsOnTargets")?.Remove();
            targets = targets.Where(target => target == prepare).ToArray();
        }
        prepare.Attribute("Condition")?.Remove();
        prepare.Elements().Where(element => element.Name != "PropertyGroup").Remove();
        prepare.Add(
            new System.Xml.Linq.XElement("Error",
                new System.Xml.Linq.XAttribute("Condition", "!Exists('$(TestStorageHostBinaryLocation)')"),
                new System.Xml.Linq.XAttribute("Text", "Actual cold host binary is absent.")),
            new System.Xml.Linq.XElement("Error",
                new System.Xml.Linq.XAttribute("Condition", "'$(TestStorageHostBinaryLocation)' != '$(TargetPath)'"),
                new System.Xml.Linq.XAttribute("Text", "Host identity must be the actual target binary.")),
            new System.Xml.Linq.XElement("WriteLinesToFile",
                new System.Xml.Linq.XAttribute("File", receipt),
                new System.Xml.Linq.XAttribute("Lines", "$(TestStorageHostBinaryLocation)")));
        new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement("Project",
            new System.Xml.Linq.XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new System.Xml.Linq.XElement("PropertyGroup",
                new System.Xml.Linq.XElement("TargetFramework", "net10.0")),
            targets)).Save(project);
        var result = await MxcRepositoryTestSupport.InvokeAsync("dotnet",
            ["msbuild", project, "-restore", "-nologo", "/nodeReuse:false",
             "-t:PrepareCopilotWrapperTestPrerequisite",
             .. noBuildProperty.Length == 0 ? Array.Empty<string>() : new[] { $"-p:{noBuildProperty}=true" }]);
        if (noBuildProperty.Length == 0 && !originalOrdering)
        {
            Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
            var binary = File.ReadAllText(receipt).Trim();
            Assert.Equal("ColdHost.dll", Path.GetFileName(binary));
            Assert.True(File.Exists(binary));
        }
        else
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("Actual cold host binary is absent.", result.StandardOutput + result.StandardError);
            Assert.False(File.Exists(receipt));
            Assert.Empty(Directory.GetFiles(fixture.Path, "ColdHost.dll", SearchOption.AllDirectories));
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancel")]
    public async Task ScriptStages_LoadOneBrokerAndRetainUntilParentOutcome(string outcome)
    {
        using var fixture = new MxcRepositoryTestSupport.TestDirectory();
        var script = Path.Combine(fixture.Path, "stages.ps1");
        var receipt = Path.Combine(fixture.Path, "stages.txt");
        File.WriteAllText(script, """
            param($RepositoryRoot, $Receipt, $Outcome)
            $ErrorActionPreference = 'Stop'
            $import = Join-Path $RepositoryRoot 'scripts\Import-TestStorageBroker.ps1'
            $first = & $import -RepositoryRoot $RepositoryRoot
            $type = 'Phantom.Workspaces.Testing.Storage.TestStorageBroker' -as [type]
            $second = & $import -RepositoryRoot $RepositoryRoot
            if (-not [object]::ReferenceEquals($type, $second.GetType())) { throw 'Broker type identity changed.' }
            $parent = $type::BorrowIssuedScope()
            try {
                foreach ($stage in @('first', 'second')) {
                    try {
                        & (Join-Path $RepositoryRoot 'scripts\Invoke-TestStorageScenario.ps1') `
                            -RepositoryRoot $RepositoryRoot -ParentScope $parent -Scenario $stage -Body {
                            param($storage)
                            Add-Content -LiteralPath $Receipt -Value $storage.Path
                            [IO.File]::WriteAllText($storage.GetPath('evidence'), $stage)
                            if ($stage -eq 'first' -and $Outcome -eq 'failure') { throw 'Expected controlled failure.' }
                            if ($stage -eq 'first' -and $Outcome -eq 'cancel') { throw [OperationCanceledException]::new('Expected controlled cancellation.') }
                        }
                    } catch {
                        if (-not $_.Exception.Message.Contains('Expected controlled')) { throw }
                    }
                }
            } finally { $parent.Dispose() }
            """);
        var result = await MxcRepositoryTestSupport.InvokeAsync("pwsh",
            "-NoProfile", "-NonInteractive", "-File", script,
            "-RepositoryRoot", MxcRepositoryTestSupport.Root.FullName,
            "-Receipt", receipt, "-Outcome", outcome);
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        var paths = File.ReadAllLines(receipt);
        Assert.Equal(2, paths.Length);
        Assert.NotEqual(paths[0], paths[1]);
        Assert.Equal("first", File.ReadAllText(Path.Combine(paths[0], "evidence")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(paths[1], "evidence")));
        foreach (var path in paths)
            Assert.StartsWith(TestStorageBroker.Shared.BaseDirectory + Path.DirectorySeparatorChar, path);
        if (outcome != "success")
            Assert.Contains("Test storage preserved for inspection: " + paths[0], result.StandardError);
    }

    [Fact]
    public async Task ScriptStages_DuplicateLiveRoleDoesNotPrecleanEarlierEvidence()
    {
        using var fixture = new MxcRepositoryTestSupport.TestDirectory();
        var script = Path.Combine(fixture.Path, "duplicate.ps1");
        File.WriteAllText(script, """
            param($RepositoryRoot)
            $ErrorActionPreference = 'Stop'
            $adapter = Join-Path $RepositoryRoot 'scripts\Invoke-TestStorageScenario.ps1'
            & (Join-Path $RepositoryRoot 'scripts\Import-TestStorageBroker.ps1') -RepositoryRoot $RepositoryRoot | Out-Null
            $parent = [Phantom.Workspaces.Testing.Storage.TestStorageBroker]::BorrowIssuedScope()
            try {
                & $adapter -RepositoryRoot $RepositoryRoot -ParentScope $parent -Scenario first -Body {
                    param($storage)
                    [IO.File]::WriteAllText($storage.GetPath('evidence'), 'original')
                }
                $rejected = $false
                try {
                    & $adapter -RepositoryRoot $RepositoryRoot -ParentScope $parent -Scenario first -Body {
                        throw 'Duplicate stage executed.'
                    }
                } catch {
                    if (-not $_.Exception.Message.Contains('distinct stable role')) { throw }
                    $rejected = $true
                }
                if (-not $rejected) { throw 'Duplicate role was accepted.' }
                if ([IO.File]::ReadAllText($parent.GetPath('first\evidence')) -ne 'original') {
                    throw 'Earlier evidence was changed.'
                }
            } finally { $parent.Dispose() }
            """);
        var result = await MxcRepositoryTestSupport.InvokeAsync(
            "pwsh", "-NoProfile", "-NonInteractive", "-File", script,
            "-RepositoryRoot", MxcRepositoryTestSupport.Root.FullName);
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
    }

    [Fact]
    public async Task InstallVerification_RejectsForeignSandboxWithoutTouchingIt()
    {
        using var external = new MxcRepositoryTestSupport.TestDirectory();
        var sentinel = Path.Combine(external.Path, "sentinel");
        File.WriteAllText(sentinel, "not the installer scenario");
        var result = await MxcRepositoryTestSupport.InvokePowerShellAsync(
            "scripts", "test-install.ps1", "-RuntimeIdentifier", "win-x64", "-Sandbox", external.Path);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("contained relative child path", result.StandardError);
        Assert.Equal("not the installer scenario", File.ReadAllText(sentinel));
        Assert.Contains("Test storage preserved for inspection:", result.StandardError);
    }

    [Fact]
    public async Task StorageWorkflowSources_ParseWithExistingPowerShellParser()
    {
        using var fixture = new MxcRepositoryTestSupport.TestDirectory();
        var script = Path.Combine(fixture.Path, "parse.ps1");
        File.WriteAllText(script, """
            param($RepositoryRoot)
            $ErrorActionPreference = 'Stop'
            foreach ($path in @(
                'scripts\Import-TestStorageBroker.ps1', 'scripts\Invoke-TestStorageScenario.ps1',
                'scripts\test-install.ps1', 'scripts\prepare-copilot-wrapper-test-prerequisite.ps1',
                'packaging\validate\Assert-CopilotRuntimeZip.ps1',
                'packaging\validate\Assert-MxcRuntimeZip.ps1',
                'packaging\validate\Assert-CopilotRuntimePayload.ps1',
                'packaging\validate\Invoke-BoundedProcess.ps1')) {
                $errors = $null
                $null = [Management.Automation.Language.Parser]::ParseFile(
                    (Join-Path $RepositoryRoot $path), [ref] $null, [ref] $errors)
                if ($errors.Count) { throw "$path : $($errors -join '; ')" }
            }
            """);
        var result = await MxcRepositoryTestSupport.InvokeAsync(
            "pwsh", "-NoProfile", "-NonInteractive", "-File", script,
            "-RepositoryRoot", MxcRepositoryTestSupport.Root.FullName);
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
    }
}
