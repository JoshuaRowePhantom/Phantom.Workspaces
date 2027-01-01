using System.Text.RegularExpressions;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Tests;

public sealed class ManagedTestStorageArchitectureTests
{
    [Fact]
    public void MigratedOrdinaryFixtures_DoNotAllocateIndependentTemporaryRoots()
    {
        var checkout = TestStorageBroker.FindCheckoutRoot();
        var projects = new Dictionary<string, string[]>
        {
            ["Phantom.Workspaces.Data.Offline.Tests"] =
            [
                "TestPathFactory.cs", "FilesystemDataAccessLayerTests.cs", "FilesystemSnapshotPublicationTests.cs",
                "GitCommitTimestampTests.cs", "GitDataAccessLayerTests.cs", "RepositorySnapshotLockTests.cs",
                "OfflineDataAccessLayerTimeProviderTests.cs",
                "TestStorageCollectionOutcomeTests.cs",
            ],
            ["Phantom.Workspaces.Tools.Tests"] =
            [
                "GitRepositoryMetadataReaderTests.cs", "GitWorkspacePathTests.cs",
                "GitWorkspaceScanToolTests.cs", "GitWorkspaceUpdateToolTests.cs",
            ],
            ["Phantom.Workspaces.Llm.Core.Tests"] =
            [
                "FileSandbox.cs", "FilesystemMcpToolServiceTests.cs", "FilesystemMcpServerToolsTests.cs",
                "FilesystemMcpEditorIntegrationTests.cs", "CopilotLaunchPolicyEnvelopeTests.cs",
                "CopilotRuntimeConnectionFactoryTests.cs", "RemoteModelHostTests.cs",
                "RemoteExecutionContainmentMatrixTests.cs", Path.Combine("Secrets", "AllowedSecretsStoreTests.cs"),
                Path.Combine("SlashCommands", "DirectoryBrowserCompletionHelperTests.cs"), "StdioCommandResolverTests.cs",
                "SyntheticCopilotEnvironmentTests.cs", "IsolatedCopilotClientFactory.cs",
                "IsolatedCopilotClientStorageTests.cs", "WindowsChildProcessTestHarnessTests.cs",
                "ProcessExecutorBackedClientTransportTests.cs", "TestMcpServerProcess.cs",
                "TestMcpServerProcessStorageTests.cs", "WindowsChildProcessIsolationTests.cs",
                "ConPtyPseudoTerminalModalSafetyTests.cs",
            ],
            ["Phantom.Workspaces.Agent.Gui.Tests"] = ["MainWindowAxamlSourceTraversalTests.cs"],
            ["Phantom.Workspaces.Web.Server.Tests"] = ["HostFileLoggingTests.cs"],
            ["Phantom.Workspaces.Install.Tests"] =
            [
                "RealFileSystemUninstallTests.cs", "NewReleaseZipTests.cs", "MxcExecutableResolverModalSafetyTests.cs",
                "MxcIntegrationTests.cs", "HelperOutputCopyTests.cs", "CopilotWrapperPackagingTests.cs",
                "CopilotWrapperPrerequisiteCleanTests.cs", "CopilotWrapperPrerequisiteValidationTests.cs",
                "NativeTimeoutEvidence.cs", "Stage5ScriptStorageTests.cs", "RunTestsScriptLintTests.cs",
            ],
            ["scripts"] =
            [
                "Import-TestStorageBroker.ps1", "Invoke-TestStorageScenario.ps1", "test-install.ps1",
                "prepare-copilot-wrapper-test-prerequisite.ps1", "CopilotWrapperPrerequisiteCache.ps1",
                "CopilotWrapperPrerequisiteLease.targets", "clean-copilot-wrapper-test-prerequisite.ps1",
                "CopilotWrapperPrerequisiteLeaseTask.cs",
                "TestHelperOutput.targets", "TestHelperOutputProducer.targets",
            ],
            ["packaging"] =
            [
                Path.Combine("zip", "New-ReleaseZip.ps1"),
                Path.Combine("validate", "Assert-CopilotRuntimeZip.ps1"),
                Path.Combine("validate", "Assert-MxcRuntimeZip.ps1"),
                Path.Combine("validate", "Assert-CopilotRuntimePayload.ps1"),
                Path.Combine("validate", "Invoke-BoundedProcess.ps1"),
            ],
            ["Phantom.Workspaces.Data.Core.Tests"] = ["StreamingNativeProcessScriptTests.cs", "ProcessRunnerModalSafetyTests.cs",
                "ProcessRunnerTests.cs"],
            ["Phantom.Workspaces.Tests"] =
            [
                .. MainOrdinaryStorageInventory.Files, "MainTestStorage.cs", "MainGuiTestServices.cs", "MainGuiTest.cs",
                "PreparedRepositoryTests.cs", "ProcessStageDiagnosticsTests.cs", "ProcessIsolatedSplitAcceptanceTests.cs",
                "SplitProtocolBoundaryTests.cs", "ProcessStorageHandoffTests.cs",
                "OwnedSnapshotPublicationDiagnosticsTests.cs",
                "EntityRepositoryMongoDbSlowTests.cs",
                "OpenInVsCodeShortcutHandlerTests.cs",
            ],
            ["Phantom.Workspaces.IntegrationTests"] =
                ["DevTunnelIntegrationAccess.cs", "DevTunnelIntegrationStorageTests.cs"],
            ["Phantom.Workspaces.Agent.Cli.Tests"] = ["AgentCliFileLoggingTests.cs", "ProductionLoggingCompositionTests.cs"],
            ["Phantom.Workspaces.Testing"] =
            [
                "SyntheticCopilotEnvironment.cs", "SyntheticCopilotEnvironment.Storage.cs",
                "Xunit2StorageTestFramework.cs",
                "Xunit3StorageTestFramework.cs", "TestStorageCollectionLifetime.cs",
                "NativeWebViewTestHost.cs", "NativeWebViewTestHost.Interop.cs", "TestDockerCommandRunner.cs",
                Path.Combine("Processes", "WindowsChildProcessTestHarness.cs"),
            ],
            ["Phantom.Workspaces.ProcessAcceptance"] = ["ProcessStageDiagnostics.cs", "Program.cs"],
            ["Phantom.Workspaces.Test.WindowsProcessProbe"] = ["Program.cs"],
            ["Phantom.Workspaces.Copilot.Cli.Wrapper.Tests"] = ["CopilotCliWrapperTests.cs"],
            ["Phantom.Workspaces.Transport.Tests"] = [Path.Combine("Scenarios", "RemoteSplitSessionByokRoundTripTests.cs")],
            ["Phantom.Workspaces.Agent.Gui.WebViewTests"] =
                ["ProcessStorageNativeTests.cs", "WebViewAppFixture.cs", "NativeBrowserStorageTests.cs"],
            ["Phantom.Workspaces.WebViewTests"] =
            [
                "MainWindowWebViewFixture.cs", "AgentDocumentBrowserNavigationTests.cs",
                "MainWindowKeyInterceptionTests.cs", "NativeBrowserStorageTests.cs",
            ],
            ["Phantom.Workspaces.Containers.Tests"] =
                ["WindowsDockerDesktopEngineSlowTests.cs", "TestDockerStorageTests.cs"],
            ["Phantom.Workspaces.Data.MongoDB.Tests"] =
            [
                "MongoDbTestDatabaseFixture.cs", "IsolatedCanonicalMongoFixture.cs",
                "MongoDbConnectionBrokerSlowTests.cs", "MongoDbConnectionBrokerDockerDesktopTests.cs",
                "MongoDbReplicaSetIdentityTests.cs", "FilesystemEditStoreFactorySlowTests.cs",
            ],
        };
        Assert.Equal(63, MainOrdinaryStorageInventory.Files.Length);
        Assert.Equal(170, projects.Values.Sum(files => files.Length));
        foreach (var (project, files) in projects)
        {
            foreach (var file in files)
            {
                var path = Path.Combine(checkout, project, file);
                Assert.True(File.Exists(path), path);
                var source = File.ReadAllText(path);
                var readOnlyExistingTempInput = file == Path.Combine("SlashCommands", "DirectoryBrowserCompletionHelperTests.cs");
                var readOnlyConfigInputs = file == "ConfigurationPersistenceServiceTests.cs";
                Assert.Equal(readOnlyConfigInputs ? 3 : readOnlyExistingTempInput ? 1 : 0,
                    Regex.Matches(source, @"\bGetTempPath\s*\(").Count);
                Assert.DoesNotMatch(@"\b(?:GetTempFileName|CreateTempSubdirectory)\s*\(", source);
                if (project == "Phantom.Workspaces.Tests")
                {
                    var heldDeletionControls = file == "OwnedSnapshotPublicationDiagnosticsTests.cs";
                    Assert.Equal(heldDeletionControls ? 4 : 0,
                        Regex.Matches(source, @"\b(?:Directory|File)\.Delete\s*\(").Count);
                    if (heldDeletionControls)
                        Assert.Equal(4, Regex.Matches(source, @"Assert\.Throws<IOException>\(\(\) => Directory\.Delete\(root, recursive: true\)\)").Count);
                    Assert.DoesNotMatch(@"\bPath\.Combine\s*\(\s*Environment\.CurrentDirectory\s*,\s*""\.", source);
                    Assert.Equal(heldDeletionControls ? 5 : file == "WorkspacesSettingsViewModelTests.cs" ? 1 : 0,
                        Regex.Matches(source, @"\bPath\.Combine\s*\(\s*AppContext\.BaseDirectory\s*,\s*""").Count);
                }
            }
        }
    }

    [Fact]
    public void AllOwnedTestSources_RejectIndependentTempAllocators()
    {
        var checkout = TestStorageBroker.FindCheckoutRoot();
        var inputCharacterization = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [@"Phantom.Workspaces.Data.MongoDB.Tests\MongoDbConnectionBrokerDataDirectoryTests.cs"] = 1,
            [@"Phantom.Workspaces.Data.Offline.Tests\TestStorageBrokerTests.cs"] = 3,
            [@"Phantom.Workspaces.Llm.Core.Tests\SlashCommands\CopilotSdkWorkingDirectorySlashCommandHandlerTests.cs"] = 3,
            [@"Phantom.Workspaces.Llm.Core.Tests\SlashCommands\DirectoryBrowserCompletionHelperTests.cs"] = 1,
            [@"Phantom.Workspaces.Llm.Core.Tests\SlashCommands\WorkingDirectorySlashCommandHandlerTests.cs"] = 2,
            [@"Phantom.Workspaces.Tests\ConfigurationPersistenceServiceTests.cs"] = 3,
            [@"Phantom.Workspaces.Tests\GitWorkspaceEntityDataTests.cs"] = 11,
            [@"Phantom.Workspaces.Tests\PersistedSplitSessionRealCliAcceptanceTests.cs"] = 1,
        };
        var projects = Directory.EnumerateDirectories(checkout).Where(path =>
            Path.GetFileName(path).StartsWith("Phantom.Workspaces.", StringComparison.Ordinal) &&
            (Path.GetFileName(path).EndsWith("Tests", StringComparison.Ordinal) ||
             Path.GetFileName(path).Contains(".Test", StringComparison.Ordinal) ||
             Path.GetFileName(path) == "Phantom.Workspaces.ProcessAcceptance") &&
            Path.GetFileName(path) != "Phantom.Workspaces.Testing.Storage").ToArray();
        Assert.Equal(27, projects.Length);
        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in projects)
        {
            foreach (var path in Sources(project))
            {
                var relative = Path.GetRelativePath(checkout, path).Replace('/', '\\');
                var source = File.ReadAllText(path);
                var count = Regex.Matches(source, @"\bGetTempPath\s*\(").Count;
                var expected = inputCharacterization.GetValueOrDefault(relative);
                Assert.True(count == expected, $"Unexpected OS-temp reference in {relative}: {count}, expected {expected}.");
                if (expected != 0) observed.Add(relative);
                Assert.DoesNotMatch(@"\b(?:GetTempFileName|CreateTempSubdirectory)\s*\(", source);
                Assert.DoesNotMatch(@"\bCompactPath\s*\([^;]*\bNewGuid\s*\(", source);
                Assert.DoesNotMatch(@"Path\.Combine\s*\(\s*(?:MxcRepositoryTestSupport\.)?Root\.FullName\s*,\s*""(?:TestResults|\.mxc|dumps)""", source);
            }
        }
        Assert.Equal(inputCharacterization.Keys.Order(), observed.Order());

        static IEnumerable<string> Sources(string directory)
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.cs")) yield return path;
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(child);
                if (name is "bin" or "obj" or "TestResults" or "dumps" or "artifacts" ||
                    name.StartsWith(".", StringComparison.Ordinal)) continue;
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var path in Sources(child)) yield return path;
            }
        }
    }
}
