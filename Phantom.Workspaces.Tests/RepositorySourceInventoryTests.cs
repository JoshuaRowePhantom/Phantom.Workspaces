using Phantom.Workspaces.Testing.Storage;
using Phantom.Workspaces.Testing;

namespace Phantom.Workspaces.Tests;

public sealed class RepositorySourceInventoryTests : IDisposable
{
    private readonly List<string> gitMarkers = [];
    private readonly TestStorageScope storage;
    private string root => this.storage.Path;

    public RepositorySourceInventoryTests() : this("InventoryPrimary") { }

    private RepositorySourceInventoryTests(string scenarioName)
    {
        this.storage = TestStorageBroker.Shared.CreateScope(scenarioName);
        TestStorageTestLifetime.Register(this.storage, this.DisposeStorage);
        this.Write(".git", "gitdir: isolated-source-inventory-fixture");
    }

    [Fact]
    public void FixtureRoot_IsUniqueExternalTempIndependentOfCurrentDirectoryAndStrictlyDeleted()
    {
        var originalDirectory = Environment.CurrentDirectory;
        using var alternateDirectory = TestStorageBroker.Shared.CreateScope("inventory-cwd");
        string siblingRoot;
        try
        {
            Environment.CurrentDirectory = alternateDirectory.Path;
            using (var sibling = new RepositorySourceInventoryTests("InventorySibling"))
            {
                Environment.CurrentDirectory = originalDirectory;
                siblingRoot = sibling.root;
                Assert.NotEqual(this.root, siblingRoot);
                foreach (var fixture in new[] { this, sibling })
                {
                    Assert.True(Path.IsPathFullyQualified(fixture.root));
                    Assert.Equal(
                        TestStorageBroker.Shared.BaseDirectory,
                        Directory.GetParent(fixture.root)!.FullName,
                        ignoreCase: OperatingSystem.IsWindows());
                    var name = Path.GetFileName(fixture.root);
                    Assert.Equal(TestStorageBroker.ScenarioDirectoryName(fixture.storage.Owner), name);
                    Assert.All(name, character => Assert.Contains(character, "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-"));
                    Assert.Equal("gitdir: isolated-source-inventory-fixture",
                        File.ReadAllText(Path.Combine(fixture.root, ".git")));
                    var comparison = OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    Assert.False(fixture.root.StartsWith(
                        Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) + Path.DirectorySeparatorChar,
                        comparison));
                    for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
                         directory is not null; directory = directory.Parent)
                    {
                        if (File.Exists(Path.Combine(directory.FullName, "Phantom.Workspaces.slnx")))
                            Assert.False(fixture.root.StartsWith(
                                directory.FullName + Path.DirectorySeparatorChar, comparison));
                    }
                    TestContext.Current.TestOutputHelper?.WriteLine($"fixture-root {fixture.root}");
                }
                sibling.Write("Owned.csproj", "<Project />");
                sibling.Write("Owned.cs", "class Owned {}");
                var inventory = new RepositorySourceInventory(siblingRoot);
                Assert.Equal(Path.Combine(siblingRoot, "Owned.csproj"), Assert.Single(inventory.ProjectFiles));
                Assert.Equal(Path.Combine(siblingRoot, "Owned.cs"), Assert.Single(inventory.SourceFiles));
                sibling.storage.Complete();
            }
            Assert.False(Directory.Exists(siblingRoot));
            Assert.True(File.Exists(Path.Combine(this.root, ".git")));
            alternateDirectory.Complete();
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            alternateDirectory.Dispose();
        }
        Assert.False(Directory.Exists(alternateDirectory.Path));
    }

    [Fact]
    public void Inventory_ForeignRepositoriesAndWorktrees_DoNotContributeProjectsOrPolicyViolations()
    {
        this.Write("Owned.csproj", "<Project />");
        this.Write("Owned.cs", "class Owned {}");
        this.Write(@"worktrees\15\.git", "gitdir: external-worktree-metadata");
        this.Write(@"worktrees\15\Foreign.csproj", """<Project><ItemGroup><ProjectReference Include="Missing.csproj" /></ItemGroup></Project>""");
        this.Write(@"worktrees\15\Foreign.Tests\Test.cs", "AgentDefinition.FromJson(json);");
        this.Write(@"clones\foreign\.git\config", "[core]");
        this.Write(@"clones\foreign\Foreign.csproj", "<Project />");
        this.Write(@"clones\foreign\Production.cs", "AgentManifest.FromYaml(yaml);");
        this.Write(@".scratch-1234abcd-qualification-source\Archived.csproj", "<Project />");
        this.Write(@".scratch-1234abcd-qualification-source\Archived.cs", "AgentManifest.FromYaml(yaml);");
        this.Write("Phantom.Workspaces.slnx", """<Solution><Project Path="Owned.csproj" /></Solution>""");

        var inventory = new RepositorySourceInventory(this.root);

        Assert.Equal(Path.Combine(this.root, "Owned.csproj"), Assert.Single(inventory.ProjectFiles));
        Assert.Equal(Path.Combine(this.root, "Owned.cs"), Assert.Single(inventory.SourceFiles));
        Assert.Empty(SolutionFileTests.FindMissingProjectReferences(inventory));
        Assert.Empty(PhantomAgentSchemaCentralizationTests.FindViolations(inventory));
    }

    [Fact]
    public void Inventory_RegisteredSubmoduleProjectsAndReferences_RemainInScope()
    {
        this.Write(".gitmodules", "[submodule \"vendor\"]\n path = vendor\n");
        this.Write(@"vendor\.git", "gitdir: registered-module");
        this.Write(@"vendor\Vendor.csproj", """<Project><ItemGroup><ProjectReference Include="support\Support.csproj" /></ItemGroup></Project>""");
        this.Write(@"vendor\support\Support.csproj", "<Project />");
        this.Write(@"vendor\.gitmodules", "[submodule \"nested\"]\n path = nested\n");
        this.Write(@"vendor\nested\.git", "gitdir: registered-nested-module");
        this.Write(@"vendor\nested\Nested.csproj", "<Project />");
        this.Write(@"vendor\foreign\.git", "gitdir: foreign-worktree");
        this.Write(@"vendor\foreign\Foreign.csproj", "<Project />");
        this.Write("Phantom.Workspaces.slnx", """
            <Solution>
              <Project Path="vendor\Vendor.csproj" />
              <Project Path="vendor\nested\Nested.csproj" />
            </Solution>
            """);

        var inventory = new RepositorySourceInventory(this.root);

        Assert.Equal(3, inventory.ProjectFiles.Count);
        Assert.Equal("vendor/support/Support.csproj", Assert.Single(SolutionFileTests.FindMissingProjectReferences(inventory)));
    }

    [Fact]
    public void Inventory_IgnoredButOwnedSourceAndProjects_StillEnforceBothGuards()
    {
        this.Write(".gitignore", "ignored-owned/\n");
        this.Write(@"ignored-owned\Owned.csproj", """<Project><ItemGroup><ProjectReference Include="missing\Missing.csproj" /></ItemGroup></Project>""");
        this.Write(@"ignored-owned\Production.cs", "AgentDefinition.FromJson(json);");
        this.Write(@"ignored-owned\obj\Generated.cs", "AgentDefinition.FromJson(json);");
        this.Write(@"ignored-owned\bin\Generated.csproj", "<Project />");
        this.Write("Phantom.Workspaces.slnx", """<Solution><Project Path="ignored-owned\Owned.csproj" /></Solution>""");

        var inventory = new RepositorySourceInventory(this.root);

        Assert.Single(inventory.ProjectFiles);
        Assert.Equal("ignored-owned/missing/Missing.csproj", Assert.Single(SolutionFileTests.FindMissingProjectReferences(inventory)));
        Assert.Contains("Production.cs", Assert.Single(PhantomAgentSchemaCentralizationTests.FindViolations(inventory)));
    }

    [Theory]
    [InlineData("<PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>")]
    [InlineData("<ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup>")]
    public void Inventory_NestedOwnedTestProject_UsesProjectOwnershipNotOuterPathSegment(string projectMetadata)
    {
        this.Write(@"src\Production\Production.csproj", "<Project />");
        this.Write(@"src\Production\Production.cs", "McpTool.FromJson(json);");
        this.Write(@"src\NestedTests\ArbitraryProjectName.csproj", $"<Project>{projectMetadata}</Project>");
        this.Write(@"src\NestedTests\Test.cs", "McpTool.FromJson(json);");

        var inventory = new RepositorySourceInventory(this.root);

        Assert.True(inventory.IsTestSource(Path.Combine(this.root, @"src\NestedTests\Test.cs")));
        Assert.False(inventory.IsTestSource(Path.Combine(this.root, @"src\Production\Production.cs")));
        Assert.Contains("Production.cs", Assert.Single(PhantomAgentSchemaCentralizationTests.FindViolations(inventory)));
    }

    [Theory]
    [InlineData("AgentDefinition.FromJson(json);")]
    [InlineData("AgentDefinition.FromYaml(yaml);")]
    [InlineData("AgentManifest.FromJson(json);")]
    [InlineData("AgentManifest.FromYaml(yaml);")]
    [InlineData("McpTool.FromJson(json);")]
    [InlineData("Tool.FromJson(json);")]
    [InlineData("new TrackingLoadContext();")]
    [InlineData("new LoadContext();")]
    public void Inventory_ProductionBypass_AllOriginalPolicyPatternsRemainEnforced(string source)
    {
        this.Write("Production.csproj", "<Project />");
        this.Write("Production.cs", source);
        this.Write("PhantomAgentSchema.cs", source);
        var inventory = new RepositorySourceInventory(this.root);

        Assert.Contains("Production.cs", Assert.Single(PhantomAgentSchemaCentralizationTests.FindViolations(inventory)));
    }

    [Fact]
    public void Inventory_UnownedSourceAndMixedProjectDirectory_DoNotReceiveTestExemption()
    {
        this.Write("Loose.cs", "AgentDefinition.FromJson(json);");
        this.Write(@"mixed\Production.csproj", "<Project />");
        this.Write(@"mixed\Z.Tests.csproj", "<Project />");
        this.Write(@"mixed\Shared.cs", "AgentDefinition.FromJson(json);");

        var inventory = new RepositorySourceInventory(this.root);

        Assert.False(inventory.IsTestSource(Path.Combine(this.root, "Loose.cs")));
        Assert.False(inventory.IsTestSource(Path.Combine(this.root, @"mixed\Shared.cs")));
        Assert.Equal(2, PhantomAgentSchemaCentralizationTests.FindViolations(inventory).Count);
    }

    [Theory]
    [InlineData(".Tests")]
    [InlineData(".Test")]
    [InlineData(".WebViewTests")]
    [InlineData(".IntegrationTests")]
    public void Inventory_ConventionalTestProjectNames_PreserveOriginalPolicyExemptions(string suffix)
    {
        this.Write(@"src\nested\First" + suffix + ".csproj", "<Project />");
        this.Write(@"src\nested\Second" + suffix + ".csproj", "<Project />");
        this.Write(@"src\nested\Test.cs", "AgentDefinition.FromJson(json);");

        var inventory = new RepositorySourceInventory(this.root);

        Assert.True(inventory.IsTestSource(Path.Combine(this.root, @"src\nested\Test.cs")));
        Assert.Empty(PhantomAgentSchemaCentralizationTests.FindViolations(inventory));
    }

    public void Dispose()
    {
        TestStorageTestLifetime.Release(this.storage);
    }

    private void DisposeStorage()
    {
        if (Directory.Exists(this.root))
        {
            using var observer = new OwnedSnapshotPublicationDiagnostics(this.root);
            using var operation = observer.EnterDeletionOperation("inventory-cleanup", this.gitMarkers,
                TestContext.Current.Test?.UniqueID, TestContext.Current.Test?.TestDisplayName);
            try { this.storage.Dispose(); }
            finally
            {
                observer.Dispose();
                observer.RetainObservedMetadata(() =>
                {
                    foreach (var record in observer.Records)
                        TestContext.Current.TestOutputHelper?.WriteLine(record);
                });
            }
        }
        else this.storage.Dispose();
    }

    private void Write(string relativePath, string content)
    {
        var path = Path.Combine(this.root, relativePath);
        if (Path.GetFileName(path) == ".git") this.gitMarkers.Add(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
