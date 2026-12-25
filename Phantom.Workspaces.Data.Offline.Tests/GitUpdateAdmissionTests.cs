using System.Text.Json;
using System.Buffers.Binary;
using LibGit2Sharp;
using Phantom.Workspaces.Data;
using Phantom.Workspaces.Testing;

namespace Phantom.Workspaces.Data.Offline.Tests;

public sealed class GitUpdateAdmissionTests
{
    [Fact(Timeout = 60000)]
    public async Task AcceptedSnapshot_CopyDetectionConfigurationDoesNotDeleteItsModifiedSource()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-copy-source-snapshot");
        var source = new EntityId(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var copy = new EntityId(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var store = new GitDataAccessLayer(directory.Path);
        var filler = new string('x', 8192);
        var original = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        { ["entity-id"] = source.ToString(), ["display-name"] = "old", ["filler"] = filler });
        await store.UpdateAsync(Request(source, "old", data: original));
        using (var repository = new Repository(directory.Path))
        {
            repository.Config.Set("diff.renames", "copies");
            var sourcePath = Path.Combine(FilesystemDataAccessLayer.GetEntityDirectory(directory.Path, source),
                $"{source}.json");
            var copyPath = Path.Combine(FilesystemDataAccessLayer.GetEntityDirectory(directory.Path, copy),
                $"{copy}.json");
            Directory.CreateDirectory(Path.GetDirectoryName(copyPath)!);
            File.WriteAllText(copyPath, original.GetRawText().Replace(source.ToString(), copy.ToString(), StringComparison.Ordinal));
            File.WriteAllText(sourcePath, original.GetRawText().Replace("\"old\"", "\"new\"", StringComparison.Ordinal));
            Commands.Stage(repository, "*");
            var signature = new Signature("Copy regression", "fixture@example.invalid", DateTimeOffset.UtcNow);
            var previous = repository.Head.Tip;
            var commit = repository.Commit("Modify source and copy its prior content", signature, signature);
            using var detected = repository.Diff.Compare<TreeChanges>(previous.Tree, commit.Tree,
                new CompareOptions { Similarity = SimilarityOptions.Copies });
            Assert.Contains(detected, change => change.Status == ChangeKind.Copied);
        }
        Assert.Equal("new", await NameAsync(new GitDataAccessLayer(directory.Path), source));
        Assert.Equal("old", await NameAsync(new GitDataAccessLayer(directory.Path), copy));
    }

    [Fact(Timeout = 60000)]
    public async Task AcceptedSnapshot_ReusesDecodedBlobsWithoutLeakingAcrossHistoricalCutsOrCas()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-accepted-snapshot-cache");
        var id = new EntityId(Guid.NewGuid());
        var writer = new GitDataAccessLayer(directory.Path);
        var old = Assert.Single((await writer.UpdateAsync(Request(id, "old"))).EntityResults);
        Timestamp first;
        using (var repository = new Repository(directory.Path))
            first = new Timestamp(repository.Head.Tip.Committer.When.ToUniversalTime(), repository.Head.Tip.Sha);
        var reader = new GitDataAccessLayer(directory.Path);
        var reads = 0;
        reader.SnapshotBlobRead = () => reads++;
        Assert.Equal("old", await NameAsync(reader, id));
        Assert.Equal(2, reads);
        Assert.Equal("old", await NameAsync(reader, id));
        Assert.Equal(2, reads);
        var current = Assert.Single((await writer.UpdateAsync(Request(id, "new", old.ConcurrencyTag))).EntityResults);
        Assert.Equal("new", await NameAsync(reader, id));
        Assert.Equal(4, reads);
        var historical = await reader.GetAsync(new GetRequest
        {
            Entities = [new GetEntityRequest { EntityId = id }], Timestamps = [first],
        });
        var entity = Assert.Single(Assert.Single(historical.Batches).Entities);
        Assert.Equal("old", entity.Data!.Value.GetProperty("display-name").GetString());
        Assert.Equal(old.ConcurrencyTag, entity.ConcurrencyTag);
        Assert.Equal("new", await NameAsync(reader, id));
        Assert.Equal(8, reads);
        Assert.Equal(UpdateState.Failed,
            Assert.Single((await reader.UpdateAsync(Request(id, "bad", old.ConcurrencyTag))).EntityResults).UpdateState);
        Assert.Equal(current.ConcurrencyTag, Assert.Single(Assert.Single((await reader.GetAsync(new GetRequest
        { Entities = [new GetEntityRequest { EntityId = id }] })).Batches).Entities).ConcurrencyTag);
    }

    [Fact(Timeout = 60000)]
    public async Task AcceptedCommit_PersistsNativeTreeCacheAndInvalidatesOnlyChangedEntries()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-accepted-tree-cache");
        var store = new GitDataAccessLayer(directory.Path);
        var first = new EntityId(Guid.NewGuid());
        var second = new EntityId(Guid.NewGuid());
        await store.UpdateAsync(Request(first, "first"));
        var tag = Assert.Single((await store.UpdateAsync(Request(second, "second"))).EntityResults).ConcurrencyTag;
        AssertAcceptedTreeCache(directory.Path);
        var result = await new GitDataAccessLayer(directory.Path).UpdateAsync(Request(second, "changed", tag));
        Assert.Equal(UpdateState.Updated, Assert.Single(result.EntityResults).UpdateState);
        Assert.NotEqual(tag, Assert.Single(result.EntityResults).ConcurrencyTag);
        AssertAcceptedTreeCache(directory.Path);
        Assert.Equal("first", await NameAsync(new GitDataAccessLayer(directory.Path), first));
        Assert.Equal("changed", await NameAsync(new GitDataAccessLayer(directory.Path), second));
    }

    private static void AssertAcceptedTreeCache(string path)
    {
        using var repository = new Repository(path);
        var index = File.ReadAllBytes(Path.Combine(repository.Info.Path, "index"));
        var entries = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(8, 4));
        var offset = 12;
        for (var entry = 0; entry < entries; entry++)
        {
            var start = offset;
            var flags = BinaryPrimitives.ReadUInt16BigEndian(index.AsSpan(offset + 60, 2));
            offset += 62 + ((flags & 0x4000) == 0 ? 0 : 2);
            while (index[offset++] != 0) { }
            offset = start + ((offset - start + 7) & ~7);
        }
        while (offset < index.Length - 20)
        {
            var signature = System.Text.Encoding.ASCII.GetString(index, offset, 4);
            var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(offset + 4, 4)));
            offset += 8;
            if (signature == "TREE")
            {
                Assert.Equal(0, index[offset++]);
                var end = Array.IndexOf(index, (byte)'\n', offset);
                Assert.True(end > offset);
                var counts = System.Text.Encoding.ASCII.GetString(index, offset, end - offset).Split(' ');
                Assert.Equal(repository.Index.Count, int.Parse(counts[0], System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal(repository.Head.Tip.Tree.Id.Sha,
                    Convert.ToHexString(index.AsSpan(end + 1, 20)).ToLowerInvariant());
                return;
            }
            offset += length;
        }
        Assert.Fail("Accepted commit must persist libgit2's native TREE cache before reopening the repository.");
    }

    [Theory(Timeout = 60000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanAcceptedSnapshot_UpdateDoesNotEnterWholeTreeCheckout(bool remote)
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-clean-update-admission");
        using var remoteDirectory = TestPathFactory.CreateIsolatedTempDirectory("git-clean-update-remote");
        var store = new GitDataAccessLayer(directory.Path);
        var id = new EntityId(Guid.NewGuid());
        var tag = Assert.Single((await store.UpdateAsync(Request(id, "old"))).EntityResults).ConcurrencyTag;
        if (remote)
        {
            using var repository = new Repository(directory.Path);
            Repository.Init(remoteDirectory.Path, isBare: true);
            repository.Network.Remotes.Add("origin", remoteDirectory.Path);
            repository.Branches.Update(repository.Head, branch =>
            {
                branch.Remote = "origin";
                branch.UpstreamBranch = repository.Head.CanonicalName;
            });
            repository.Network.Push(repository.Head, new PushOptions());
        }
        var resetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseReset = new ManualResetEventSlim();
        store.BeforeHardReset = () =>
        {
            resetEntered.TrySetResult();
            releaseReset.Wait();
        };
        var update = store.UpdateAsync(Request(id, "new", tag));
        Task first;
        try { first = await Task.WhenAny(update, resetEntered.Task); }
        finally { releaseReset.Set(); }
        var result = await update;
        Assert.Same(update, first);
        Assert.Equal(UpdateState.Updated, Assert.Single(result.EntityResults).UpdateState);
        Assert.Equal("new", await NameAsync(new GitDataAccessLayer(directory.Path), id));
    }

    [Theory(Timeout = 60000)]
    [InlineData(false, "clean")]
    [InlineData(true, "clean")]
    [InlineData(false, "data")]
    [InlineData(true, "data")]
    [InlineData(false, "metadata")]
    [InlineData(true, "metadata")]
    public async Task CheckoutFilteredSnapshot_AdmitsCleanBytesButRestoresSameStatDirt(bool attributes, string dirt)
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-filtered-update-admission");
        var store = new GitDataAccessLayer(directory.Path);
        using (var repository = new Repository(directory.Path))
        {
            repository.Config.Set("core.autocrlf", !attributes);
            if (attributes)
            {
                File.WriteAllText(Path.Combine(directory.Path, ".gitattributes"), "*.json text eol=crlf\n");
                Commands.Stage(repository, ".gitattributes");
                var signature = new Signature("Admission fixture", "fixture@example.invalid", DateTimeOffset.UtcNow);
                repository.Commit("Configure checkout representation", signature, signature);
            }
        }
        var unrelatedId = new EntityId(Guid.NewGuid());
        var id = new EntityId(Guid.NewGuid());
        using var document = JsonDocument.Parse(
            "{\r\n\"entity-id\":\"" + unrelatedId + "\",\r\n\"display-name\":\"old\"\r\n}");
        await store.UpdateAsync(Request(unrelatedId, "old", data: document.RootElement));
        var tag = Assert.Single((await store.UpdateAsync(Request(id, "old"))).EntityResults).ConcurrencyTag;
        var unrelatedPath = Path.Combine(FilesystemDataAccessLayer.GetEntityDirectory(directory.Path, unrelatedId),
            $"{unrelatedId}.json");
        Assert.Contains("\r\n", File.ReadAllText(unrelatedPath));
        using (var repository = new Repository(directory.Path))
        {
            var relative = Path.GetRelativePath(directory.Path, unrelatedPath).Replace(Path.DirectorySeparatorChar, '/');
            var blob = Assert.IsType<Blob>(repository.Head.Tip[relative].Target);
            Assert.DoesNotContain("\r\n", blob.GetContentText());
            Assert.False(repository.RetrieveStatus().IsDirty);
        }
        if (dirt != "clean")
        {
            var path = dirt == "data" ? unrelatedPath : Path.Combine(
                FilesystemDataAccessLayer.GetEntityDirectory(directory.Path, id), $"{id}.meta");
            var time = File.GetLastWriteTimeUtc(path);
            var original = File.ReadAllText(path);
            var changed = dirt == "data"
                ? original.Replace("old", "bad", StringComparison.Ordinal)
                : original.Replace(tag!.Value.Value, new string('0', tag.Value.Value.Length), StringComparison.Ordinal);
            Assert.NotEqual(original, changed);
            Assert.Equal(original.Length, changed.Length);
            File.WriteAllText(path, changed);
            File.SetLastWriteTimeUtc(path, time);
        }
        var resetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseReset = new ManualResetEventSlim();
        store.BeforeHardReset = () =>
        {
            resetEntered.TrySetResult();
            releaseReset.Wait();
        };
        var update = store.UpdateAsync(Request(id, "new", tag));
        Task first;
        try { first = await Task.WhenAny(update, resetEntered.Task); }
        finally { releaseReset.Set(); }
        var result = Assert.Single((await update).EntityResults);
        Assert.Same(dirt == "clean" ? update : resetEntered.Task, first);
        Assert.Equal(UpdateState.Updated, result.UpdateState);
        Assert.NotEqual(tag, result.ConcurrencyTag);
        var reopened = new GitDataAccessLayer(directory.Path);
        Assert.Equal("old", await NameAsync(reopened, unrelatedId));
        Assert.Equal("new", await NameAsync(reopened, id));
        using var verification = new Repository(directory.Path);
        Assert.False(verification.RetrieveStatus().IsDirty);
    }

    [Theory(Timeout = 60000)]
    [InlineData("data")]
    [InlineData("same-stat-data")]
    [InlineData("metadata")]
    [InlineData("same-stat-metadata")]
    [InlineData("staged-data")]
    [InlineData("staged-metadata")]
    [InlineData("deleted-data")]
    [InlineData("staged-unrelated")]
    public async Task ExternalTrackedOrIndexDirt_IsResetBeforeCasAndCommit(string dirt)
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-dirty-update-admission");
        var store = new GitDataAccessLayer(directory.Path);
        var id = new EntityId(Guid.NewGuid());
        var tag = Assert.Single((await store.UpdateAsync(Request(id, "old"))).EntityResults).ConcurrencyTag;
        var dataPath = Path.Combine(FilesystemDataAccessLayer.GetEntityDirectory(directory.Path, id), $"{id}.json");
        var path = dirt.Contains("metadata", StringComparison.Ordinal) ? Path.ChangeExtension(dataPath, ".meta") : dataPath;
        var originalTime = File.GetLastWriteTimeUtc(path);
        if (dirt == "staged-unrelated")
        {
            path = Path.Combine(directory.Path, "unrelated.txt");
            File.WriteAllText(path, "must not enter accepted commit");
        }
        else if (dirt == "deleted-data")
            File.Delete(path);
        else if (dirt.Contains("metadata", StringComparison.Ordinal))
            File.WriteAllText(path, dirt == "same-stat-metadata"
                ? File.ReadAllText(path).Replace(tag!.Value.Value, new string('0', tag.Value.Value.Length), StringComparison.Ordinal)
                : "invalid external metadata");
        else
            File.WriteAllText(path, File.ReadAllText(path).Replace("old", "bad", StringComparison.Ordinal));
        if (dirt.StartsWith("same-stat-", StringComparison.Ordinal))
            File.SetLastWriteTimeUtc(path, originalTime);
        if (dirt.StartsWith("staged-", StringComparison.Ordinal))
        {
            using var repository = new Repository(directory.Path);
            Commands.Stage(repository, Path.GetRelativePath(directory.Path, path));
        }
        // Committed readers must never expose the dirty working copy.
        Assert.Equal("old", await NameAsync(new GitDataAccessLayer(directory.Path), id));
        var resetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeHardReset = () => resetEntered.TrySetResult();
        var result = Assert.Single((await store.UpdateAsync(Request(id, "new", tag))).EntityResults);
        Assert.True(resetEntered.Task.IsCompletedSuccessfully);
        Assert.Equal(UpdateState.Updated, result.UpdateState);
        Assert.NotEqual(tag, result.ConcurrencyTag);
        var reopened = new GitDataAccessLayer(directory.Path);
        Assert.Equal("new", await NameAsync(reopened, id));
        var snapshot = Assert.Single(Assert.Single((await reopened.GetAsync(new GetRequest
        {
            Entities = [new GetEntityRequest { EntityId = id }],
        })).Batches).Entities);
        Assert.Equal(result.ConcurrencyTag, snapshot.ConcurrencyTag);
        using var verification = new Repository(directory.Path);
        Assert.False(verification.RetrieveStatus().IsDirty);
        Assert.Null(verification.Head.Tip["unrelated.txt"]);
    }

    [Fact(Timeout = 60000)]
    public async Task SameStatEditToUnrequestedEntity_IsRestoredBeforePublishingAnotherEntity()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-unrequested-dirt-admission");
        var store = new GitDataAccessLayer(directory.Path);
        var unrelatedId = new EntityId(Guid.NewGuid());
        var updatedId = new EntityId(Guid.NewGuid());
        await store.UpdateAsync(Request(unrelatedId, "old"));
        var tag = Assert.Single((await store.UpdateAsync(Request(updatedId, "old"))).EntityResults).ConcurrencyTag;
        var path = Path.Combine(FilesystemDataAccessLayer.GetEntityDirectory(directory.Path, unrelatedId), $"{unrelatedId}.json");
        var time = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, File.ReadAllText(path).Replace("old", "bad", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, time);
        var resetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeHardReset = () => resetEntered.TrySetResult();
        Assert.Equal(UpdateState.Updated, Assert.Single((await store.UpdateAsync(Request(updatedId, "new", tag))).EntityResults).UpdateState);
        Assert.True(resetEntered.Task.IsCompletedSuccessfully);
        var reopened = new GitDataAccessLayer(directory.Path);
        Assert.Equal("old", await NameAsync(reopened, unrelatedId));
        Assert.Equal("new", await NameAsync(reopened, updatedId));
    }

    [Theory(Timeout = 60000)]
    [InlineData("--assume-unchanged", false, false)]
    [InlineData("--assume-unchanged", true, false)]
    [InlineData("--skip-worktree", false, false)]
    [InlineData("--skip-worktree", true, false)]
    [InlineData("--assume-unchanged", false, true)]
    [InlineData("--assume-unchanged", true, true)]
    [InlineData("--skip-worktree", false, true)]
    [InlineData("--skip-worktree", true, true)]
    public async Task IndexFlaggedDataOrMetadata_IsResetAndPublishedWithNewToken(string flag, bool metadata, bool dirtyBeforeAdmission)
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-flagged-update-admission");
        var store = new GitDataAccessLayer(directory.Path);
        var id = new EntityId(Guid.NewGuid());
        var tag = Assert.Single((await store.UpdateAsync(Request(id, "old"))).EntityResults).ConcurrencyTag;
        var dataPath = Path.Combine(FilesystemDataAccessLayer.GetEntityDirectory(directory.Path, id), $"{id}.json");
        var path = metadata ? Path.ChangeExtension(dataPath, ".meta") : dataPath;
        var relative = Path.GetRelativePath(directory.Path, path);
        await GitAsync(directory.Path, "update-index", flag, "--", relative);
        var listing = await GitAsync(directory.Path, "ls-files", "-v", "--", relative);
        Assert.StartsWith(flag == "--assume-unchanged" ? "h " : "S ", listing);
        if (dirtyBeforeAdmission)
            File.WriteAllText(path, "invalid external JSON hidden by index flags");
        using (var repository = new Repository(directory.Path))
            Assert.False(repository.RetrieveStatus().IsDirty);
        var resetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeHardReset = () => resetEntered.TrySetResult();
        var result = Assert.Single((await store.UpdateAsync(Request(id, "new", tag))).EntityResults);
        Assert.True(resetEntered.Task.IsCompletedSuccessfully);
        Assert.Equal(UpdateState.Updated, result.UpdateState);
        Assert.NotEqual(tag, result.ConcurrencyTag);
        var reopened = new GitDataAccessLayer(directory.Path);
        Assert.Equal("new", await NameAsync(reopened, id));
        var snapshot = Assert.Single(Assert.Single((await reopened.GetAsync(new GetRequest
        {
            Entities = [new GetEntityRequest { EntityId = id }],
        })).Batches).Entities);
        Assert.Equal(result.ConcurrencyTag, snapshot.ConcurrencyTag);
        using var verification = new Repository(directory.Path);
        Assert.False(verification.RetrieveStatus().IsDirty);
        Assert.StartsWith("H ", await GitAsync(directory.Path, "ls-files", "-v", "--", relative));
    }

    [Fact(Timeout = 60000)]
    public async Task FlaggedIndexReconstruction_RetiresStagedAdditionBeforeRestoringAcceptedIndex()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-flag-index-rebuild");
        var store = new GitDataAccessLayer(directory.Path);
        var id = new EntityId(Guid.NewGuid());
        var tag = Assert.Single((await store.UpdateAsync(Request(id, "old"))).EntityResults).ConcurrencyTag;
        var path = Path.Combine(FilesystemDataAccessLayer.GetEntityDirectory(directory.Path, id), $"{id}.json");
        var relative = Path.GetRelativePath(directory.Path, path);
        await GitAsync(directory.Path, "update-index", "--skip-worktree", "--", relative);
        var addition = Path.Combine(directory.Path, "unrelated-staged.txt");
        File.WriteAllText(addition, "must be retired by the original reset");
        await GitAsync(directory.Path, "add", "--", "unrelated-staged.txt");
        var result = Assert.Single((await store.UpdateAsync(Request(id, "new", tag))).EntityResults);
        Assert.NotEqual(tag, result.ConcurrencyTag);
        Assert.False(File.Exists(addition));
        Assert.Equal("new", await NameAsync(new GitDataAccessLayer(directory.Path), id));
        Assert.StartsWith("H ", await GitAsync(directory.Path, "ls-files", "-v", "--", relative));
    }

    [Fact(Timeout = 60000)]
    public async Task UnsupportedIndexFormat_RetainsResetAndPublishesAcceptedContent()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-index-format-admission");
        var store = new GitDataAccessLayer(directory.Path);
        var id = new EntityId(Guid.NewGuid());
        var tag = Assert.Single((await store.UpdateAsync(Request(id, "old"))).EntityResults).ConcurrencyTag;
        await GitAsync(directory.Path, "update-index", "--index-version=4");
        var resetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeHardReset = () => resetEntered.TrySetResult();
        var result = Assert.Single((await store.UpdateAsync(Request(id, "new", tag))).EntityResults);
        Assert.True(resetEntered.Task.IsCompletedSuccessfully);
        Assert.NotEqual(tag, result.ConcurrencyTag);
        Assert.Equal("new", await NameAsync(new GitDataAccessLayer(directory.Path), id));
    }

    [Fact(Timeout = 60000)]
    public async Task TrackedContentVerification_CancellationReleasesSnapshotWithoutPublishing()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-verification-cancel");
        var store = new GitDataAccessLayer(directory.Path);
        var id = new EntityId(Guid.NewGuid());
        var tag = Assert.Single((await store.UpdateAsync(Request(id, "old"))).EntityResults).ConcurrencyTag;
        using var cancellation = new CancellationTokenSource();
        var bytes = 0;
        store.TrackedContentRead = count =>
        {
            bytes += count;
            cancellation.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.UpdateAsync(Request(id, "new", tag), cancellation.Token));
        Assert.True(bytes > 0);
        Assert.Equal("old", await NameAsync(new GitDataAccessLayer(directory.Path), id));
        store.TrackedContentRead = null;
        var accepted = Assert.Single((await store.UpdateAsync(Request(id, "new", tag))).EntityResults);
        Assert.NotEqual(tag, accepted.ConcurrencyTag);
        Assert.Equal("new", await NameAsync(new GitDataAccessLayer(directory.Path), id));
    }

    [Theory(Timeout = 60000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanPendingIdenticalTreeMerge_DalResetsStateButDirectCommitAddsMergeParent(bool dataAccessUpdate)
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-merge-update-admission");
        var store = new GitDataAccessLayer(directory.Path);
        var id = new EntityId(Guid.NewGuid());
        var tag = Assert.Single((await store.UpdateAsync(Request(id, "old"))).EntityResults).ConcurrencyTag;
        var signature = new Signature("Admission fixture", "noreply@phantom.workspaces", DateTimeOffset.UtcNow);
        string mainSha;
        string sideSha;
        using (var repository = new Repository(directory.Path))
        {
            var common = repository.Head.Tip;
            var mainName = repository.Head.FriendlyName;
            var side = repository.CreateBranch("side", common);
            var main = repository.Commit("Main divergence", signature, signature, new CommitOptions { AllowEmptyCommit = true });
            Commands.Checkout(repository, side);
            var other = repository.Commit("Side divergence", signature, signature, new CommitOptions { AllowEmptyCommit = true });
            Commands.Checkout(repository, mainName);
            Assert.Equal(common.Id, Assert.Single(main.Parents).Id);
            Assert.Equal(common.Id, Assert.Single(other.Parents).Id);
            Assert.NotEqual(main.Id, other.Id);
            Assert.Equal(main.Tree.Id, other.Tree.Id);
            repository.Merge(other, signature, new MergeOptions { CommitOnSuccess = false });
            Assert.Equal(CurrentOperation.Merge, repository.Info.CurrentOperation);
            Assert.False(repository.RetrieveStatus().IsDirty);
            mainSha = main.Sha;
            sideSha = other.Sha;
            if (!dataAccessUpdate)
            {
                var path = Path.Combine(FilesystemDataAccessLayer.GetEntityDirectory(directory.Path, id), $"{id}.json");
                File.WriteAllText(path, Request(id, "control").Changes.Single().Data!.Value.GetRawText());
                Commands.Stage(repository, Path.GetRelativePath(directory.Path, path));
                var merged = repository.Commit("Direct commit retains pending merge parent", signature, signature);
                Assert.Equal(new[] { mainSha, sideSha }, merged.Parents.Select(parent => parent.Sha));
            }
        }
        if (dataAccessUpdate)
        {
            var resetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.BeforeHardReset = () => resetEntered.TrySetResult();
            Assert.Equal(UpdateState.Updated, Assert.Single((await store.UpdateAsync(Request(id, "new", tag))).EntityResults).UpdateState);
            Assert.True(resetEntered.Task.IsCompletedSuccessfully);
            using var verification = new Repository(directory.Path);
            Assert.Equal(CurrentOperation.None, verification.Info.CurrentOperation);
            Assert.Equal(mainSha, Assert.Single(verification.Head.Tip.Parents).Sha);
            Assert.Equal("new", await NameAsync(new GitDataAccessLayer(directory.Path), id));
        }
    }

    [Fact(Timeout = 60000)]
    public async Task UntrackedManagedData_RetainsExistingImportPolicyAtCommitBoundary()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-untracked-update-admission");
        var store = new GitDataAccessLayer(directory.Path);
        var id = new EntityId(Guid.NewGuid());
        var tag = Assert.Single((await store.UpdateAsync(Request(id, "old"))).EntityResults).ConcurrencyTag;
        var imported = new EntityId(Guid.NewGuid());
        var importedDirectory = FilesystemDataAccessLayer.GetEntityDirectory(directory.Path, imported);
        Directory.CreateDirectory(importedDirectory);
        File.WriteAllText(Path.Combine(importedDirectory, $"{imported}.json"),
            Request(imported, "imported").Changes.Single().Data!.Value.GetRawText());
        File.WriteAllText(Path.Combine(directory.Path, "unrelated.txt"), "preserve, do not commit");
        var before = await store.GetAsync(new GetRequest { Entities = [new GetEntityRequest { EntityId = imported }] });
        Assert.Empty(Assert.Single(before.Batches).Entities);
        store.BeforeHardReset = () => Assert.Fail("Untracked files do not require a tracked checkout.");
        Assert.Equal(UpdateState.Updated, Assert.Single((await store.UpdateAsync(Request(id, "new", tag))).EntityResults).UpdateState);
        Assert.Equal("imported", await NameAsync(new GitDataAccessLayer(directory.Path), imported));
        Assert.Equal("preserve, do not commit", File.ReadAllText(Path.Combine(directory.Path, "unrelated.txt")));
        using var repository = new Repository(directory.Path);
        Assert.Null(repository.Head.Tip["unrelated.txt"]);
    }

    [Fact(Timeout = 60000)]
    public async Task CleanStaleCas_DoesNotCheckoutOrPublishDataMetadataOrCommit()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-conflict-update-admission");
        var store = new GitDataAccessLayer(directory.Path);
        var id = new EntityId(Guid.NewGuid());
        var oldTag = Assert.Single((await store.UpdateAsync(Request(id, "old"))).EntityResults).ConcurrencyTag;
        var newTag = Assert.Single((await store.UpdateAsync(Request(id, "new", oldTag))).EntityResults).ConcurrencyTag;
        string head;
        using (var repository = new Repository(directory.Path))
            head = repository.Head.Tip.Sha;
        var dataPath = Path.Combine(FilesystemDataAccessLayer.GetEntityDirectory(directory.Path, id), $"{id}.json");
        var metadata = File.ReadAllBytes(Path.ChangeExtension(dataPath, ".meta"));
        store.BeforeHardReset = () => Assert.Fail("An unchanged clean snapshot must not enter checkout.");
        var stale = Assert.Single((await store.UpdateAsync(Request(id, "stale", oldTag))).EntityResults);
        Assert.Equal(UpdateState.Failed, stale.UpdateState);
        Assert.Equal(newTag, stale.ConcurrencyTag);
        Assert.Equal(metadata, File.ReadAllBytes(Path.ChangeExtension(dataPath, ".meta")));
        Assert.Equal("new", await NameAsync(new GitDataAccessLayer(directory.Path), id));
        using var verification = new Repository(directory.Path);
        Assert.Equal(head, verification.Head.Tip.Sha);
        Assert.False(verification.RetrieveStatus().IsDirty);
    }

    private static UpdateRequest Request(EntityId id, string name, ConcurrencyTag? tag = null, JsonElement? data = null)
        => new()
        {
            UpdateMetadata = new UpdateMetadata { Comment = new Markdown { Text = "Update admission fixture" } },
            Changes = [new EntityChange
            {
                EntityId = id, ConcurrencyTag = tag, EntityChangeMode = EntityChangeMode.Replace,
                Data = data ?? JsonSerializer.SerializeToElement(new Dictionary<string, object>
                {
                    ["entity-id"] = id.ToString(), ["display-name"] = name,
                }),
            }],
        };

    private static async Task<string> GitAsync(string path, params string[] arguments)
    {
        var result = await ProcessRunner.RunProcessAsync(new RunProcessParameters(
            Command: "git", Arguments: arguments, WorkingDirectory: path));
        Assert.True(result.ExitCode == 0, result.StandardError);
        return result.StandardOut;
    }

    private static async Task<string?> NameAsync(IDataAccessLayer store, EntityId id)
        => Assert.Single(Assert.Single((await store.GetAsync(new GetRequest
        {
            Entities = [new GetEntityRequest { EntityId = id }],
        })).Batches).Entities).Data!.Value.GetProperty("display-name").GetString();
}
