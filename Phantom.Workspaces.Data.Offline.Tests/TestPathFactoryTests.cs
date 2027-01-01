using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;
using Xunit.Abstractions;

namespace Phantom.Workspaces.Data.Offline.Tests;

public sealed class TestPathFactoryTests
{
    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    public void OrdinaryDirectories_ShareActualCaseButNotResourceStorage(string value)
    {
        var test = Assert.IsAssignableFrom<ITest>(TestStorageTestLifetime.CurrentTest());
        var scenario = $"{test.DisplayName} [{test.TestCase.UniqueID}]";
        var root = Path.Combine(TestStorageBroker.Shared.BaseDirectory,
            TestStorageBroker.ScenarioDirectoryName(scenario));
        using var source = TestPathFactory.CreateIsolatedTempDirectory("source");
        Assert.Equal(Path.Combine(root, "source"), source.Path);
        File.WriteAllText(Path.Combine(source.Path, "evidence"), value);
        using var anotherSource = TestPathFactory.CreateIsolatedTempDirectory("source");
        using var destination = TestPathFactory.CreateIsolatedTempDirectory("destination");
        Assert.Equal(Path.Combine(root, "source-2"), anotherSource.Path);
        Assert.Equal(Path.Combine(root, "destination"), destination.Path);
        Assert.Equal(value, File.ReadAllText(Path.Combine(source.Path, "evidence")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(anotherSource.Path));
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination.Path));
    }

    [Fact]
    public void RoleNames_DoNotClobberAnExplicitOrdinalName()
    {
        using var first = TempDirectory.ForTest("resource");
        using var explicitOrdinal = TempDirectory.ForTest("resource-2");
        File.WriteAllText(Path.Combine(explicitOrdinal.Path, "keep"), "explicit role");
        using var repeated = TempDirectory.ForTest("resource");
        Assert.Equal("resource-3", Path.GetFileName(repeated.Path));
        Assert.Equal("explicit role", File.ReadAllText(Path.Combine(explicitOrdinal.Path, "keep")));
    }

    [Fact]
    public void RolePolicies_RequireGitPrecleanPolicyBeforeStrictStorage()
    {
        Assert.Throws<ArgumentException>(() => TempDirectory.ForTest(" "));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TempDirectory.ForTest("invalid", (TestStorageCleanupPolicy)int.MaxValue));
        using var strict = TempDirectory.ForTest("strict");
        Assert.Throws<InvalidOperationException>(() =>
            TempDirectory.ForTest("git", TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles));
        Assert.Empty(Directory.EnumerateFileSystemEntries(strict.Path));
    }

    [Fact]
    public void GitScenario_CanAlsoContainStrictResourceRoles()
    {
        using var git = TestPathFactory.CreateIsolatedTempDirectory("git");
        using var strict = TempDirectory.ForTest("strict");
        Assert.Equal(Path.GetDirectoryName(git.Path), Path.GetDirectoryName(strict.Path));
    }
}
