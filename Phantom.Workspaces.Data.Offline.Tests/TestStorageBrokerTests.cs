using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;
using Xunit.Abstractions;

namespace Phantom.Workspaces.Data.Offline.Tests;

public sealed class TestStorageBrokerTests
{
    private readonly ITestOutputHelper output;
    public TestStorageBrokerTests(ITestOutputHelper output) { this.output = output; }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ParentOutcomeChild_RetiresButRetainsUntilWholeScenarioOutcome(bool parentSucceeded, bool childSucceeded)
    {
        var scenario = $"parent-outcome-{parentSucceeded}-{childSucceeded}";
        using var parent = TestStorageBroker.Shared.CreateScope(scenario);
        var child = parent.CreateChildScopeForParentOutcome("stage");
        var path = child.GetPath("receipt");
        File.WriteAllText(path, "stage evidence");
        Assert.Throws<InvalidOperationException>(parent.Dispose);
        if (childSucceeded) child.Complete();
        else child.Retain("Expected failed/cancelled child observation.");
        child.Dispose();
        Assert.Contains("distinct stable role", Assert.Throws<InvalidOperationException>(() =>
            parent.CreateChildScopeForParentOutcome("stage")).Message);
        Assert.Equal("stage evidence", File.ReadAllText(path));
        if (parentSucceeded) parent.Complete();
        parent.Dispose();
        Assert.Equal(!parentSucceeded, Directory.Exists(parent.Path));
        TestStorageBroker.Shared.RunScenario(scenario, fresh =>
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        Assert.False(Directory.Exists(parent.Path));
    }

    [Fact]
    public void RootAliases_DeferWithoutCompletionAndAllowExplicitSuccess()
    {
        using var scope = TestStorageBroker.Shared.CreateScope("root-alias");
        var evidence = scope.GetPath("evidence");
        File.WriteAllText(evidence, "owned root");
        foreach (var alias in TestStorageOutcomeTests.RootPathAliases(scope.Path))
        {
            TestStorageBroker.DeleteOwnedDirectory(alias);
            Assert.False(scope.IsComplete);
            Assert.Equal("owned root", File.ReadAllText(scope.GetPath("evidence")));
        }
        scope.Complete();
        TestStorageBroker.DeleteOwnedDirectory(scope.Path + new string(Path.AltDirectorySeparatorChar, 3));
        Assert.False(Directory.Exists(scope.Path));
    }

    [Fact]
    public void ChildAliases_StillDeleteImmediatelyWithOwnedGitPolicy()
    {
        using var scope = TestStorageBroker.Shared.CreateScope("child-alias",
            TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles);
        var sentinel = scope.GetPath("sentinel");
        File.WriteAllText(sentinel, "parent must survive");
        var child = scope.GetPath("subject");
        foreach (var alias in TestStorageOutcomeTests.RootPathAliases(child))
        {
            Directory.CreateDirectory(child);
            var file = Path.Combine(child, "readonly");
            File.WriteAllText(file, "owned child");
            File.SetAttributes(file, FileAttributes.ReadOnly);
            TestStorageBroker.DeleteOwnedDirectory(alias);
            Assert.False(Directory.Exists(child));
            Assert.False(scope.IsComplete);
            Assert.Equal("parent must survive", File.ReadAllText(sentinel));
        }
        scope.Complete();
    }

    [Fact]
    public void FilesystemRootAliases_RemainUnownedAndPlatformCaseRulesStayIntact()
    {
        using var scope = TestStorageBroker.Shared.CreateScope("root-floor");
        var sentinel = scope.GetPath("sentinel");
        File.WriteAllText(sentinel, "owned root");
        foreach (var alias in TestStorageOutcomeTests.RootPathAliases(Path.GetPathRoot(scope.Path)!))
            Assert.Throws<InvalidOperationException>(() => TestStorageBroker.DeleteOwnedDirectory(alias));
        if (OperatingSystem.IsWindows())
        {
            foreach (var alias in TestStorageOutcomeTests.RootPathAliases(@"\\test-storage.invalid\share\"))
                Assert.Throws<InvalidOperationException>(() => TestStorageBroker.DeleteOwnedDirectory(alias));
        }
        else
        {
            Assert.NotEqual(scope.Path, scope.Path.ToUpperInvariant());
            Assert.Throws<InvalidOperationException>(() => TestStorageBroker.DeleteOwnedDirectory(scope.Path.ToUpperInvariant()));
        }
        Assert.Equal("owned root", File.ReadAllText(sentinel));
        scope.Complete();
    }

    [Fact]
    public void RootDeletionRequest_DoesNotCompleteRetireOrPermitPreclean()
    {
        using var scope = TestStorageBroker.Shared.CreateScope("root-request");
        File.WriteAllText(scope.GetPath("evidence"), "preserve");
        TestStorageBroker.DeleteOwnedDirectory(Path.Combine(scope.Path, "."));
        Assert.False(scope.IsComplete);
        Assert.Equal("preserve", File.ReadAllText(scope.GetPath("evidence")));
        Assert.Throws<IOException>(() => TestStorageBroker.Shared.CreateScope("root-request"));
        scope.Dispose();
        Assert.True(Directory.Exists(scope.Path));
        TestStorageBroker.Shared.RunScenario("root-request", fresh =>
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        Assert.False(Directory.Exists(scope.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitSuccessRootDeletion_PreservesStrictAndGitReadOnlyPolicies(bool gitPolicy)
    {
        var scenario = gitPolicy ? "root-git-policy" : "root-strict";
        using var scope = TestStorageBroker.Shared.CreateScope(scenario, gitPolicy
            ? TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles : TestStorageCleanupPolicy.Strict);
        var evidence = scope.GetPath("readonly");
        File.WriteAllText(evidence, "owned");
        File.SetAttributes(evidence, FileAttributes.ReadOnly);
        TestStorageBroker.DeleteOwnedDirectory(scope.Path);
        Assert.False(scope.IsComplete);
        Assert.True(File.GetAttributes(evidence).HasFlag(FileAttributes.ReadOnly));
        scope.Complete();
        try
        {
            if (!gitPolicy && OperatingSystem.IsWindows())
            {
                Assert.Throws<UnauthorizedAccessException>(() => TestStorageBroker.DeleteOwnedDirectory(scope.Path));
                Assert.True(File.Exists(evidence));
                Assert.True(File.GetAttributes(evidence).HasFlag(FileAttributes.ReadOnly));
            }
            else
            {
                TestStorageBroker.DeleteOwnedDirectory(scope.Path);
                Assert.False(Directory.Exists(scope.Path));
            }
        }
        finally
        {
            TestStorageBroker.Shared.RunScenario(scenario, _ => { },
                TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles);
        }
        Assert.False(Directory.Exists(scope.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AsyncFailureOrCancellation_PreservesUntilNextExecution(bool canceled)
    {
        var scenario = canceled ? "async-canceled" : "async-failed";
        var primary = canceled ? (Exception)new OperationCanceledException(new CancellationToken(true))
            : new IOException("actual async scenario failure");
        string? path = null;
        var failure = await Record.ExceptionAsync(() => TestStorageBroker.Shared.RunScenarioAsync(scenario, async scope =>
        {
            path = scope.Path;
            using var resource = scope.AcquireUse("body resource");
            File.WriteAllText(scope.GetPath("evidence"), "preserve");
            await Task.FromException(primary);
        }));
        Assert.Same(primary, failure);
        Assert.NotNull(path);
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(path, "evidence")));
        await TestStorageBroker.Shared.RunScenarioAsync(scenario, fresh =>
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path));
            return Task.CompletedTask;
        });
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void MissingSuccessSignal_PreservesAndReportsExactPath()
    {
        var scope = TestStorageBroker.Shared.CreateScope("no-completion");
        File.WriteAllText(scope.GetPath("evidence"), "not completed");
        scope.Dispose();
        scope.Dispose();
        Assert.Contains(scope.Path, scope.RetentionReason);
        Assert.Equal("not completed", File.ReadAllText(Path.Combine(scope.Path, "evidence")));
        TestStorageBroker.Shared.RunScenario("no-completion", fresh =>
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        Assert.False(Directory.Exists(scope.Path));
    }

    [Fact]
    public void Scenario_CleansPriorContentsBeforeUseAndRemovesDirectoryAfterUse()
    {
        var path = Path.Combine(TestStorageBroker.Shared.BaseDirectory, "before-after");
        Assert.False(Directory.Exists(path));
        Directory.CreateDirectory(Path.Combine(path, "old-child"));
        File.WriteAllText(Path.Combine(path, "old-child", "stale"), "prior run");
        using var neighbor = TestStorageBroker.Shared.CreateScope("preclean-peer");
        File.WriteAllText(neighbor.GetPath("sentinel"), "neighbor must survive");
        try
        {
            using (var scope = TestStorageBroker.Shared.CreateScope("before-after"))
            {
                Assert.Equal(path, scope.Path);
                Assert.Empty(Directory.EnumerateFileSystemEntries(path));
                File.WriteAllText(scope.GetPath("current"), "current run");
                scope.Complete();
            }
            Assert.False(Directory.Exists(path));
            Assert.Equal("neighbor must survive", File.ReadAllText(neighbor.GetPath("sentinel")));
            neighbor.Complete();
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    [Fact]
    public void DirectLayout_HasNoAttemptOrScenarioCoordinationSurface()
    {
        Assert.DoesNotContain(typeof(TestStorageBroker).GetMethods(), method => method.Name.Contains("Isolated"));
        Assert.DoesNotContain(typeof(TestStorageScope).GetMethods(), method => method.Name.Contains("Isolated"));
        var source = File.ReadAllText(Path.Combine(TestStorageBroker.FindCheckoutRoot(),
            "Phantom.Workspaces.Testing.Storage", "TestStorageBroker.cs"));
        Assert.DoesNotContain("NamespaceGates", source);
        Assert.DoesNotContain("LockNamespace", source);
        Assert.DoesNotContain("Guid.NewGuid", source);
    }

    [Fact]
    public void Layout_UsesActualTestBinaryLocationAndFixedScenarioName()
    {
        var binary = Path.GetFullPath(typeof(TestStorageBrokerTests).Assembly.Location);
        var canonical = OperatingSystem.IsWindows() ? binary.ToUpperInvariant() : binary;
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))
            .Replace('+', '-').Replace('/', '_')[..16];
        using var scope = TestStorageBroker.Shared.CreateScope("ScenarioName");
        Assert.Equal(Path.Combine(Path.GetTempPath(), "Phantom.Workspaces.Tests", hash, "ScenarioName"), scope.Path);
        scope.Complete();
    }

    [Fact]
    public void FixedScenario_ReusesItsLocationOnlyAfterPhysicalRetirement()
    {
        string path;
        using (var first = TestStorageBroker.Shared.CreateScope("sequential"))
        {
            path = first.Path;
            File.WriteAllText(first.GetPath("old"), "old");
            first.Complete();
        }
        Assert.False(Directory.Exists(path));
        using var second = TestStorageBroker.Shared.CreateScope("sequential");
        Assert.Equal(path, second.Path);
        Assert.Empty(Directory.EnumerateFileSystemEntries(second.Path));
        second.Complete();
    }

    [Fact]
    public void PriorScenarioFile_IsRemovedBeforeDirectoryCreation()
    {
        var path = Path.Combine(TestStorageBroker.Shared.BaseDirectory, "preexisting");
        Assert.False(File.Exists(path));
        File.WriteAllText(path, "prior scenario artifact");
        try
        {
            TestStorageBroker.Shared.RunScenario("preexisting", scope =>
            {
                Assert.Equal(path, scope.Path);
                Assert.True(Directory.Exists(path));
                Assert.False(File.Exists(path));
                Assert.Empty(Directory.EnumerateFileSystemEntries(path));
            });
            Assert.False(Directory.Exists(path));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void ScenarioAliases_AreSafeStableAndDoNotTruncateDistinctNames()
    {
        Assert.Equal("ScenarioName", TestStorageBroker.ScenarioDirectoryName("ScenarioName"));
        Assert.Throws<EncoderFallbackException>(() => TestStorageBroker.ScenarioDirectoryName("\ud800"));
        var names = new[] { "a/b", "a\\b", "..", "CON", new string('x', 500) + "a", new string('x', 500) + "b" };
        var aliases = names.Select(TestStorageBroker.ScenarioDirectoryName).ToArray();
        Assert.Equal(names.Length, aliases.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var pair in names.Zip(aliases))
        {
            Assert.InRange(pair.Second.Length, 1, 16);
            Assert.Matches("^[a-zA-Z0-9_-]+$", pair.Second);
            Assert.Equal(pair.Second, TestStorageBroker.ScenarioDirectoryName(pair.First));
        }
    }

    [Fact]
    public void EmptyPriorScenario_IsCleanedAndRemovedAfterBody()
    {
        var path = Path.Combine(TestStorageBroker.Shared.BaseDirectory, "empty-leftover");
        Assert.False(Directory.Exists(path));
        Directory.CreateDirectory(path);
        try
        {
            TestStorageBroker.Shared.RunScenario("empty-leftover", scope =>
            {
                Assert.Equal(path, scope.Path);
                Assert.Empty(Directory.EnumerateFileSystemEntries(path));
            });
            Assert.False(Directory.Exists(path));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    [Fact]
    public void PrecleanSharingFailure_BlocksBodyAndPreservesOriginalError()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(TestStorageBroker.Shared.BaseDirectory, "preclean-failure");
        Directory.CreateDirectory(path);
        var file = Path.Combine(path, "held");
        File.WriteAllText(file, "prior run");
        var executed = false;
        try
        {
            using var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var failure = Assert.Throws<IOException>(() =>
                TestStorageBroker.Shared.RunScenario("preclean-failure", _ => executed = true));
            Assert.False(executed);
            Assert.Equal(unchecked((int)0x80070020), failure.HResult);
            Assert.Equal("prior run", File.ReadAllText(file));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [Fact]
    public void WindowsCleanup_UnlinksDeleteSharedFileBeforeRemovingParent()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string scenario = "delete-shared";
        string? root = null;
        FileStream? reader = null;
        try
        {
            TestStorageBroker.Shared.RunScenario(scenario, scope =>
            {
                root = scope.Path;
                var file = Path.Combine(scope.CreateDirectory("native"), "payload");
                File.WriteAllText(file, "owned");
                reader = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            });
            Assert.False(Directory.Exists(root));
            Assert.NotNull(reader);
            Assert.Equal((int)'o', reader.ReadByte());
        }
        finally
        {
            reader?.Dispose();
        }
    }

    [Fact]
    public void GitPolicy_NormalizesPriorAndCurrentOwnedReadOnlyFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(TestStorageBroker.Shared.BaseDirectory, "preclean-git");
        Directory.CreateDirectory(path);
        var old = Path.Combine(path, "old");
        File.WriteAllText(old, "old");
        File.SetAttributes(old, FileAttributes.ReadOnly);
        TestStorageBroker.Shared.RunScenario("preclean-git", scope =>
        {
            Assert.False(File.Exists(old));
            var current = scope.GetPath("current");
            File.WriteAllText(current, "new");
            File.SetAttributes(current, FileAttributes.ReadOnly);
        }, TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void BodyFailure_PreservesArtifactsAndOriginalException()
    {
        var primary = new InvalidOperationException("actual body failure");
        string? path = null;
        var failure = Assert.Throws<InvalidOperationException>(() =>
            TestStorageBroker.Shared.RunScenario("body-failure", scope =>
            {
                path = scope.Path;
                File.WriteAllText(scope.GetPath("data"), "current");
                throw primary;
            }));
        Assert.Same(primary, failure);
        Assert.NotNull(path);
        Assert.True(Directory.Exists(path));
        Assert.Equal("current", File.ReadAllText(Path.Combine(path, "data")));
        Assert.Equal(path, failure.Data["TestStorage.PreservedPath"]);
        TestStorageBroker.Shared.RunScenario("body-failure", fresh =>
        {
            Assert.Equal(path, fresh.Path);
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path));
        });
        Assert.False(Directory.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostcleanSharingFailure_OnlyAttemptsDeletionAfterSuccess(bool failBody)
    {
        if (!OperatingSystem.IsWindows()) return;
        var primary = new InvalidOperationException("actual body failure");
        FileStream? held = null;
        TestStorageScope? owned = null;
        try
        {
            var failure = Record.Exception(() => TestStorageBroker.Shared.RunScenario(
                failBody ? "body-and-clean" : "postclean-only", scope =>
                {
                    owned = scope;
                    var file = scope.GetPath("held");
                    File.WriteAllText(file, "current");
                    held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (failBody) throw primary;
                }));
            if (failBody)
            {
                Assert.Same(primary, failure);
            }
            else Assert.Equal(unchecked((int)0x80070020), Assert.IsType<IOException>(failure).HResult);
            Assert.NotNull(owned);
            Assert.True(Directory.Exists(owned.Path));
        }
        finally
        {
            held?.Dispose();
            owned?.Dispose();
        }
        Assert.NotNull(owned);
        Assert.True(Directory.Exists(owned.Path));
        TestStorageBroker.Shared.RunScenario(failBody ? "body-and-clean" : "postclean-only", fresh =>
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        Assert.False(Directory.Exists(owned.Path));
    }

    [Fact]
    public void RetainedLiveResource_PreventsPrecleanUntilActualRelease()
    {
        using var prior = TestStorageBroker.Shared.CreateScope("retained-live");
        File.WriteAllText(prior.GetPath("prior"), "live owner");
        using var resource = prior.AcquireUse("actual retained resource");
        prior.Retain("Keep storage while its owner is active.");
        Assert.Throws<InvalidOperationException>(() => prior.Dispose());
        Assert.Throws<IOException>(() => TestStorageBroker.Shared.RunScenario("retained-live", _ =>
            throw new InvalidOperationException("Body must not run.")));
        Assert.Equal("live owner", File.ReadAllText(Path.Combine(prior.Path, "prior")));
        resource.Dispose();
        prior.Dispose();
        TestStorageBroker.Shared.RunScenario("retained-live", fresh => Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        Assert.False(Directory.Exists(prior.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrecleanLinks_NeverTraverseOrNormalizeOutsideTargets(bool rootLink)
    {
        using var target = TestStorageBroker.Shared.CreateScope(rootLink ? "root-link-target" : "child-link-target");
        var sentinel = target.GetPath("sentinel");
        File.WriteAllText(sentinel, "outside must survive");
        File.SetAttributes(sentinel, FileAttributes.ReadOnly);
        var scenario = rootLink ? "preclean-root" : "preclean-child";
        var path = Path.Combine(TestStorageBroker.Shared.BaseDirectory, scenario);
        try
        {
            if (rootLink) await CreateDirectoryLinkAsync(path, target.Path);
            else
            {
                Directory.CreateDirectory(path);
                await CreateDirectoryLinkAsync(Path.Combine(path, "linked"), target.Path);
            }
            TestStorageBroker.Shared.RunScenario(scenario, scope =>
                Assert.Empty(Directory.EnumerateFileSystemEntries(scope.Path)),
                TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles);
            Assert.False(Directory.Exists(path));
            Assert.Equal("outside must survive", File.ReadAllText(sentinel));
            Assert.True(File.GetAttributes(sentinel).HasFlag(FileAttributes.ReadOnly));
        }
        finally { File.SetAttributes(sentinel, FileAttributes.Normal); }
        target.Complete();
    }

    [Fact]
    public void NamedChildren_HaveExplicitRolesAndRetireBeforeParent()
    {
        for (var lifetime = 0; lifetime < 2; lifetime++)
        {
            using var parent = TestStorageBroker.Shared.CreateScope("named-children");
            using var first = parent.CreateChildScope("source");
            using var second = parent.CreateChildScope("destination");
            Assert.Equal(Path.Combine(parent.Path, "source"), first.Path);
            Assert.Equal(Path.Combine(parent.Path, "destination"), second.Path);
            Assert.Throws<InvalidOperationException>(() => parent.Dispose());
            first.Complete();
            first.Dispose();
            Assert.True(Directory.Exists(second.Path));
            second.Complete();
            second.Dispose();
            parent.Complete();
            parent.Dispose();
            Assert.False(Directory.Exists(parent.Path));
        }
    }

    [Fact]
    public void ExplicitBinaryLocation_SeparatesHostsAndRejectsMismatchedFullHash()
    {
        using var controls = TestStorageBroker.Shared.CreateScope("binary-control");
        var copy = controls.GetPath("probe.dll");
        File.Copy(typeof(TestStorageBrokerTests).Assembly.Location, copy);
        var broker = new TestStorageBroker(TestStorageBroker.FindCheckoutRoot(), Path.GetTempPath(), copy);
        Assert.NotEqual(TestStorageBroker.Shared.BaseDirectory, broker.BaseDirectory);
        Assert.Equal(copy, broker.HostBinaryLocation);
        var descriptor = Path.Combine(broker.BaseDirectory, ".binary");
        var original = File.ReadAllText(descriptor);
        try
        {
            File.WriteAllText(descriptor, "different full binary-location hash");
            Assert.Throws<IOException>(() =>
                new TestStorageBroker(TestStorageBroker.FindCheckoutRoot(), Path.GetTempPath(), copy));
        }
        finally { File.WriteAllText(descriptor, original); }
        controls.Complete();
    }

    [Fact]
    public void Scopes_AreUniqueExternalAndReserveAbsentChildren()
    {
        using var first = TestStorageBroker.Shared.CreateScope("first");
        using var second = TestStorageBroker.Shared.CreateScope("second");
        Assert.NotEqual(first.Path, second.Path);
        Assert.True(Path.IsPathFullyQualified(first.Path));
        Assert.Equal(TestStorageBroker.Shared.BaseDirectory, Path.GetDirectoryName(first.Path));
        Assert.False(first.Path.StartsWith(TestStorageBroker.FindCheckoutRoot() + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        var path = first.ReservePath(Path.Combine("absent", "subject.json"));
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        Assert.False(File.Exists(path));
        Assert.Throws<ArgumentException>(() => first.ReservePath(Path.Combine("..", "foreign")));
        Assert.Throws<ArgumentException>(() => first.ReservePath(second.Path));
        first.CreateDirectory("created");
        Assert.Throws<IOException>(() => first.ReservePath("created"));
        first.Complete();
        first.Dispose();
        first.Dispose();
        Assert.False(Directory.Exists(first.Path));
        Assert.True(Directory.Exists(second.Path));
        Assert.Throws<ObjectDisposedException>(() => first.GetPath("late"));
        second.Complete();
    }

    [Fact]
    public void DistinctScenarios_HaveIndependentDataAndCleanup()
    {
        using var input = TestStorageBroker.Shared.CreateScope("input");
        using var expected = TestStorageBroker.Shared.CreateScope("expected");
        File.WriteAllText(input.GetPath("data"), "input data");
        File.WriteAllText(expected.GetPath("data"), "expected data");
        Assert.Equal(Path.Combine(TestStorageBroker.Shared.BaseDirectory, "input"), input.Path);
        Assert.Equal(Path.Combine(TestStorageBroker.Shared.BaseDirectory, "expected"), expected.Path);
        input.Complete();
        input.Dispose();
        Assert.False(Directory.Exists(input.Path));
        Assert.Equal("expected data", File.ReadAllText(expected.GetPath("data")));
        expected.Complete();
    }

    [Fact]
    public void DirectScenario_PreservesNativePayloadBudget()
    {
        using var scope = TestStorageBroker.Shared.CreateScope("NativeRendering", maximumRootLength: 110);
        Assert.Equal(Path.Combine(TestStorageBroker.Shared.BaseDirectory, "NativeRendering"), scope.Path);
        var payload = Path.Combine(scope.Path, "a", "bin", "Phantom.Workspaces.Transport.Tests",
            "release_win-x64", "remote-split-worker", "runtimes", "win-x64", "native",
            "builtin-skills", "customize-cloud-agent", "SKILL.md");
        if (OperatingSystem.IsWindows()) Assert.True(payload.Length < 260, payload);
        Assert.Throws<PathTooLongException>(() =>
            TestStorageBroker.Shared.CreateScope("impossible-budget", maximumRootLength: 1));
        scope.Complete();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CheckoutOrBuildOutputTemp_IsRejectedWithoutFallback(bool buildOutput)
    {
        var checkout = TestStorageBroker.FindCheckoutRoot();
        Assert.Throws<ArgumentException>(() => new TestStorageBroker(checkout,
            buildOutput ? AppContext.BaseDirectory : checkout));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitConstructor_CannotBypassParentLifetimeWithNestedBroker(bool temporaryChild)
    {
        using var parent = TestStorageBroker.Shared.CreateScope("nested-broker-control");
        var location = temporaryChild ? parent.CreateDirectory("tmp") : parent.Path;
        using var use = parent.AcquireUse("owned resource");
        Assert.Throws<ArgumentException>(() =>
            new TestStorageBroker(TestStorageBroker.FindCheckoutRoot(), location));
        Assert.False(Directory.Exists(Path.Combine(location, TestStorageBroker.DirectoryName)));
        parent.Complete();
    }

    [Fact]
    public void ChildAndUseLeases_BlockParentDeletionUntilRetirement()
    {
        using var parent = TestStorageBroker.Shared.CreateScope("parent");
        using var child = parent.CreateChildScope("child");
        File.WriteAllText(child.GetPath("alive.txt"), "alive");
        Assert.Throws<InvalidOperationException>(() => parent.Dispose());
        Assert.True(File.Exists(child.GetPath("alive.txt")));
        child.Complete();
        child.Dispose();
        using var use = parent.AcquireUse("startup");
        Assert.Throws<InvalidOperationException>(() => parent.Dispose());
        use.Dispose();
        use.Dispose();
        parent.Complete();
        parent.Dispose();
        Assert.False(Directory.Exists(parent.Path));
    }

    [Fact]
    public async Task ProcessRegistration_RequiresExitAndBothDrains()
    {
        await using var scope = TestStorageBroker.Shared.CreateScope("exit-and-drains");
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.RegisterProcessLifetime("controlled process", exit.Task, output.Task, error.Task);
        Assert.Throws<InvalidOperationException>(() => scope.Dispose());
        exit.SetResult();
        error.SetResult();
        Assert.Throws<InvalidOperationException>(() => scope.Dispose());
        Assert.True(Directory.Exists(scope.Path));
        output.SetResult();
        scope.Complete();
        await scope.DisposeAsync();
        Assert.False(Directory.Exists(scope.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedOrCanceledExit_IsNotExitProofAndBothFailuresRemainVisible(bool canceled)
    {
        var scope = TestStorageBroker.Shared.CreateScope(canceled ? "canceled-exit" : "faulted-exit");
        var exit = canceled ? Task.FromCanceled(new CancellationToken(true))
            : Task.FromException(new IOException("startup/exit observation failed"));
        scope.RegisterProcessLifetime("unproved child", exit, Task.CompletedTask, Task.CompletedTask);
        var primary = new InvalidOperationException("original operation");
        var aggregate = Assert.Throws<AggregateException>(() => scope.DisposeWithFailure(primary));
        Assert.Same(primary, aggregate.InnerExceptions[0]);
        Assert.IsType<InvalidOperationException>(aggregate.InnerExceptions[1]);
        Assert.True(Directory.Exists(scope.Path));
        scope.Retain("Explicit control: exit was not proved; no automatic deletion.");
        Assert.Throws<InvalidOperationException>(() => scope.Dispose());
        Assert.True(Directory.Exists(scope.Path));
        // There is no actual child in this failed-observation control.
        Directory.Delete(scope.Path);
    }

    [Fact]
    public void FailedStartupLease_CanRetireWithoutInventingAChildExit()
    {
        using var scope = TestStorageBroker.Shared.CreateScope("failed-start");
        var primary = new IOException("start failed before a child existed");
        var lease = scope.AcquireUse("start");
        Assert.Throws<InvalidOperationException>(() => scope.Dispose());
        lease.Dispose();
        Assert.Same(primary, Assert.Throws<IOException>(() => scope.DisposeWithFailure(primary)));
        Assert.True(Directory.Exists(scope.Path));
        TestStorageBroker.Shared.RunScenario("failed-start", fresh =>
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
    }

    [Fact]
    public void RetainedChild_PreventsAccidentalDeletionByItsParent()
    {
        using var parent = TestStorageBroker.Shared.CreateScope("retained-parent");
        using var child = parent.CreateChildScope("retained-child");
        child.Retain("Explicit retained-evidence control.");
        child.Dispose();
        parent.Complete();
        parent.Dispose();
        Assert.True(Directory.Exists(child.Path));
        Assert.NotNull(parent.RetentionReason);
        Assert.True(Directory.Exists(child.Path));
        Directory.Delete(child.Path);
        Directory.Delete(parent.Path);
    }

    [Fact]
    public void RootReplacedByFile_IsNotSuccessfulPhysicalCleanup()
    {
        using var scope = TestStorageBroker.Shared.CreateScope("replaced-root");
        var saved = scope.Path + "-original";
        Directory.Move(scope.Path, saved);
        File.WriteAllText(scope.Path, "replacement");
        try { Assert.Throws<IOException>(() => scope.Dispose()); }
        finally
        {
            File.Delete(scope.Path);
            Directory.Move(saved, scope.Path);
        }
        scope.Complete();
    }

    [Fact]
    public void ArbitraryAdoptionAndForeignDeletion_AreRejected()
    {
        using var scope = TestStorageBroker.Shared.CreateScope("foreign-controls");
        var foreign = Path.Combine(TestStorageBroker.FindCheckoutRoot(), "never-adopted-test-path");
        Assert.Throws<InvalidOperationException>(() => TempDirectory.CreateInside(foreign));
        Assert.Throws<InvalidOperationException>(() => TempDirectory.ForceDelete(foreign));
        using var child = TempDirectory.CreateInside(scope.Path, "owned-child");
        Assert.True(Directory.Exists(child.Path));
        Assert.Throws<InvalidOperationException>(() => scope.Dispose());
        child.Complete();
        child.Dispose();
        scope.Complete();
        scope.Dispose();
    }

    [Fact]
    public void DirectoryDeletion_DoesNotAdoptARegularFileReplacement()
    {
        using var scope = TestStorageBroker.Shared.CreateScope("directory-only-deletion");
        var directory = scope.CreateDirectory("subject");
        Directory.Delete(directory);
        File.WriteAllText(directory, "replacement file");
        Assert.Throws<IOException>(() => TestStorageBroker.DeleteOwnedDirectory(directory));
        Assert.Equal("replacement file", File.ReadAllText(directory));
        scope.Complete();
    }

    [Fact]
    public void PlainScope_DoesNotNormalizeReadOnlyFiles()
    {
        using var scope = TestStorageBroker.Shared.CreateScope("strict");
        var file = scope.GetPath("readonly");
        File.WriteAllText(file, "readonly");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                scope.Complete();
                Assert.Throws<UnauthorizedAccessException>(() => scope.Dispose());
                Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));
            }
        }
        finally { File.SetAttributes(file, FileAttributes.Normal); }
    }

    [Fact]
    public void NormalizePolicy_HeldFileStillFailsOnceWithOriginalException()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var scope = TestStorageBroker.Shared.CreateScope("git-held",
            TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles);
        var path = scope.GetPath(".git");
        File.WriteAllText(path, "synthetic");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        scope.Complete();
        IOException? original = null;
        var count = 0;
        var thread = Environment.CurrentManagedThreadId;
        void Observe(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (Environment.CurrentManagedThreadId == thread &&
                args.Exception is IOException error && error.HResult == unchecked((int)0x80070020))
            { original = error; count++; }
        }
        using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            AppDomain.CurrentDomain.FirstChanceException += Observe;
            try
            {
                var error = Assert.Throws<IOException>(() => scope.Dispose());
                Assert.Same(original, error);
                Assert.Equal(1, count);
                Assert.True(File.Exists(path));
            }
            finally { AppDomain.CurrentDomain.FirstChanceException -= Observe; }
        }
    }

    [Fact]
    public async Task OwnedJunctionCleanup_PreservesOutsideTargetAndItsAttributes()
    {
        using var target = TestStorageBroker.Shared.CreateScope("outside-target");
        using var scope = TestStorageBroker.Shared.CreateScope("junction-owner",
            TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles);
        var sentinel = target.GetPath("sentinel");
        File.WriteAllText(sentinel, "outside must survive");
        File.SetAttributes(sentinel, FileAttributes.ReadOnly);
        var link = scope.ReservePath("linked");
        this.output.WriteLine($"owned-root {scope.Path} outside-target {target.Path}");
        try
        {
            await CreateDirectoryLinkAsync(link, target.Path);
            Assert.Throws<IOException>(() => scope.GetPath(Path.Combine("linked", "sentinel")));
            scope.Complete();
            scope.Dispose();
            Assert.False(Directory.Exists(scope.Path));
            Assert.Equal("outside must survive", File.ReadAllText(sentinel));
            Assert.True(File.GetAttributes(sentinel).HasFlag(FileAttributes.ReadOnly));
        }
        finally { File.SetAttributes(sentinel, FileAttributes.Normal); }
        target.Complete();
    }

    [Fact]
    public async Task RootReparseSubstitution_CannotAuthorizeTargetDeletion()
    {
        using var target = TestStorageBroker.Shared.CreateScope("root-target");
        using var scope = TestStorageBroker.Shared.CreateScope("root-owner");
        var sentinel = target.GetPath("sentinel");
        File.WriteAllText(sentinel, "foreign target");
        var saved = scope.Path + "-original";
        this.output.WriteLine($"owned-root {scope.Path} saved-root {saved} outside-target {target.Path}");
        Directory.Move(scope.Path, saved);
        try
        {
            await CreateDirectoryLinkAsync(scope.Path, target.Path);
            Assert.Throws<IOException>(() => scope.Dispose());
            Assert.Throws<IOException>(() => scope.GetPath("new"));
            Assert.Equal("foreign target", File.ReadAllText(sentinel));
            Directory.Delete(scope.Path);
        }
        finally { Directory.Move(saved, scope.Path); }
        scope.Complete();
        target.Complete();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinaryReplacement_RefusesAccessAndCreation(bool replaceAncestor)
    {
        WithOrdinaryReplacement(replaceAncestor, scope =>
        {
            Assert.Throws<IOException>(() => scope.GetPath("new"));
            Assert.Throws<IOException>(() => scope.ReservePath("new"));
            Assert.Throws<IOException>(() => scope.CreateDirectory("new"));
            Assert.Throws<IOException>(() => scope.CreateChildScope("new"));
            Assert.Throws<IOException>(() => TestStorageBroker.CreateChildScope(scope.Path, "new"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinaryReplacement_RefusesCleanupAndPreservesBothTrees(bool replaceAncestor)
    {
        WithOrdinaryReplacement(replaceAncestor, scope =>
        {
            Assert.Throws<IOException>(() => scope.Dispose());
            Assert.Throws<IOException>(() => TestStorageBroker.DeleteOwnedDirectory(scope.Path));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsCleanup_KeepsRootAndAncestorsLockedUntilFailureUnwinds(bool moveAncestor)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var controls = TestStorageBroker.Shared.CreateScope("cleanup-lock-controls");
        var ancestor = controls.CreateDirectory("ancestor");
        using var scope = TestStorageBroker.CreateChildScope(ancestor, "locked-cleanup");
        var file = scope.GetPath("readonly");
        File.WriteAllText(file, "owned");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        scope.Complete();
        var saved = controls.ReservePath("saved");
        var attempted = false;
        Exception? moveFailure = null;
        var thread = Environment.CurrentManagedThreadId;
        void Observe(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (Environment.CurrentManagedThreadId != thread || attempted ||
                args.Exception is not UnauthorizedAccessException) return;
            attempted = true;
            moveFailure = Record.Exception(() => Directory.Move(moveAncestor ? ancestor : scope.Path, saved));
        }
        AppDomain.CurrentDomain.FirstChanceException += Observe;
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => scope.Dispose());
            Assert.True(attempted);
            Assert.Contains(Assert.IsType<IOException>(moveFailure).HResult,
                new[] { unchecked((int)0x80070020), unchecked((int)0x80070005) });
            Assert.False(Directory.Exists(saved));
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= Observe;
            if (Directory.Exists(saved)) Directory.Move(saved, moveAncestor ? ancestor : scope.Path);
            File.SetAttributes(file, FileAttributes.Normal);
        }
        Assert.True(Directory.Exists(scope.Path));
        using (var fresh = TestStorageBroker.CreateChildScope(ancestor, "locked-cleanup"))
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path));
            fresh.Complete();
        }
    }

    private static void WithOrdinaryReplacement(bool replaceAncestor, Action<TestStorageScope> assertion)
    {
        if (replaceAncestor)
        {
            WithOrdinaryAncestorReplacement(assertion);
            return;
        }
        using var controls = TestStorageBroker.Shared.CreateScope("ordinary-replacement-controls");
        var ancestor = controls.CreateDirectory("ancestor");
        using var scope = TestStorageBroker.CreateChildScope(ancestor, "original-owner");
        File.WriteAllText(scope.GetPath("owned"), "original owned content");
        var foreign = controls.CreateDirectory("foreign");
        File.WriteAllText(Path.Combine(foreign, "sentinel"), "foreign content");
        var replaced = scope.Path;
        var saved = controls.ReservePath("saved");
        Directory.Move(replaced, saved);
        Directory.Move(foreign, replaced);
        try
        {
            assertion(scope);
            Assert.Equal("foreign content", File.ReadAllText(Path.Combine(scope.Path, "sentinel")));
            Assert.Equal("original owned content", File.ReadAllText(Path.Combine(saved, "owned")));
            Assert.False(Directory.Exists(Path.Combine(scope.Path, "new")));
        }
        finally
        {
            if (Directory.Exists(replaced)) Directory.Move(replaced, foreign);
            Directory.Move(saved, replaced);
        }
        scope.Complete();
        scope.Dispose();
        Assert.False(Directory.Exists(scope.Path));
        Assert.Equal("foreign content", File.ReadAllText(Path.Combine(foreign, "sentinel")));
        controls.Complete();
    }

    private static void WithOrdinaryAncestorReplacement(Action<TestStorageScope> assertion)
    {
        using var controls = TestStorageBroker.Shared.CreateScope("ancestor-replacement-controls");
        var ancestor = controls.CreateDirectory("ancestor");
        using var scope = TestStorageBroker.CreateChildScope(ancestor, "original-owner");
        File.WriteAllText(scope.GetPath("owned"), "original owned content");
        File.WriteAllText(Path.Combine(ancestor, "ancestor-owned"), "original ancestor content");
        var foreign = controls.CreateDirectory("foreign");
        File.WriteAllText(Path.Combine(foreign, "sentinel"), "foreign ancestor content");
        var saved = controls.ReservePath("saved");
        var transit = controls.ReservePath("transit");
        // Windows open descendant handles can block moving their parent. Move the
        // SAME issued root around that rename, so only the ancestor identity changes.
        Directory.Move(scope.Path, transit);
        Directory.Move(ancestor, saved);
        Directory.Move(foreign, ancestor);
        Directory.Move(transit, scope.Path);
        try
        {
            assertion(scope);
            Assert.Equal("original owned content", File.ReadAllText(Path.Combine(scope.Path, "owned")));
            Assert.Equal("original ancestor content", File.ReadAllText(Path.Combine(saved, "ancestor-owned")));
            Assert.Equal("foreign ancestor content", File.ReadAllText(Path.Combine(ancestor, "sentinel")));
            Assert.False(Directory.Exists(Path.Combine(scope.Path, "new")));
        }
        finally
        {
            Directory.Move(scope.Path, transit);
            Directory.Move(ancestor, foreign);
            Directory.Move(saved, ancestor);
            Directory.Move(transit, scope.Path);
        }
        scope.Complete();
        scope.Dispose();
        Assert.False(Directory.Exists(scope.Path));
        Assert.Equal("foreign ancestor content", File.ReadAllText(Path.Combine(foreign, "sentinel")));
        controls.Complete();
    }

    [Fact]
    public async Task ConfiguredTempAliasIntoCheckout_IsRejected()
    {
        using var scope = TestStorageBroker.Shared.CreateScope("temp-alias");
        var alias = scope.ReservePath("checkout-alias");
        this.output.WriteLine($"owned-root {scope.Path} alias {alias}");
        await CreateDirectoryLinkAsync(alias, TestStorageBroker.FindCheckoutRoot());
        Assert.Throws<ArgumentException>(() =>
            new TestStorageBroker(TestStorageBroker.FindCheckoutRoot(), alias));
        scope.Complete();
    }

    private static async Task CreateDirectoryLinkAsync(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec")!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Junction creation did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(process.WaitForExitAsync(), output, error);
        Assert.True(process.ExitCode == 0, await output + await error);
    }
}
