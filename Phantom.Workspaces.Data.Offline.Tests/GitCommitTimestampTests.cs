using System.Text.Json;
using LibGit2Sharp;
using Microsoft.Extensions.Time.Testing;
using Phantom.Workspaces.Data;
using Phantom.Workspaces.Data.Offline;
using Phantom.Workspaces.Testing;

namespace Phantom.Workspaces.Data.Offline.Tests;

public sealed class GitCommitTimestampTests
{
    private static UpdateRequest Change(EntityId id, string? value, ConcurrencyTag? tag = null) => new()
    {
        UpdateMetadata = new UpdateMetadata { Comment = new Markdown { Text = "Commit timestamp contract" } },
        Changes = [new EntityChange
        {
            EntityId = id, ConcurrencyTag = tag, EntityChangeMode = EntityChangeMode.Replace,
            Data = value is null ? null : JsonSerializer.SerializeToElement(new Dictionary<string, object>
            {
                ["entity-id"] = id.ToString(), ["entity-types"] = new[] { "entity" }, ["value"] = value,
            }),
        }],
    };

    private static async Task<EntitySnapshot> Read(IDataAccessLayer store, EntityId id, Timestamp? time = null)
        => Assert.Single(Assert.Single((await store.GetAsync(new GetRequest
        {
            Entities = [new GetEntityRequest { EntityId = id }], Timestamps = [time],
        })).Batches).Entities);

    private static Timestamp Head(string path)
    {
        using var repository = new Repository(path);
        return new Timestamp(repository.Head.Tip.Committer.When.ToUniversalTime(), repository.Head.Tip.Sha);
    }

    [Fact]
    public async Task SameSecond_CommitsDriveAllSurfacesAndEntitySpecificHistoryWithoutShaSorting()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-accepted-time");
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2025-01-02T03:04:05.987+00:00"));
        var store = new GitDataAccessLayer(directory.Path, clock);
        var id = new EntityId(Guid.NewGuid());
        var unrelated = new EntityId(Guid.NewGuid());
        var first = Assert.Single((await store.UpdateAsync(Change(id, "one"))).EntityResults).CurrentEntity!;
        Assert.Equal(Head(directory.Path), first.ModifiedTime);
        Assert.Equal(0, first.ModifiedTime.DateTime.Millisecond);
        Assert.NotEqual(first.ModifiedTime.ChangeId, first.ConcurrencyTag!.Value.Value);
        var second = Assert.Single((await store.UpdateAsync(Change(id, "two", first.ConcurrencyTag))).EntityResults).CurrentEntity!;
        Assert.Equal(Head(directory.Path), second.ModifiedTime);
        await store.UpdateAsync(Change(unrelated, "unrelated"));
        var third = Assert.Single((await store.UpdateAsync(Change(id, "three", second.ConcurrencyTag))).EntityResults).CurrentEntity!;
        Assert.Equal(Head(directory.Path), third.ModifiedTime);
        Assert.Equal(first.ModifiedTime.DateTime, third.ModifiedTime.DateTime);
        Assert.NotEqual(first.ModifiedTime.ChangeId, third.ModifiedTime.ChangeId);
        foreach (var expected in new[] { first, second, third })
        {
            var actual = await Read(store, id, expected.ModifiedTime);
            Assert.Equal(expected.ModifiedTime, actual.ModifiedTime);
            Assert.Equal(expected.ConcurrencyTag, actual.ConcurrencyTag);
            Assert.True(JsonElement.DeepEquals(expected.Data!.Value, actual.Data!.Value));
        }
        Assert.Equal(new[] { first.ModifiedTime, second.ModifiedTime, third.ModifiedTime },
            Assert.Single((await store.GetHistoryAsync(new GetHistoryRequest { EntityIds = [id] })).History).UpdateTimes);
        Assert.Empty((await store.GetChangedEntitiesAsync(new GetChangedEntitiesRequest
        {
            EntityIdTimestamps = [new(id, third.ModifiedTime)],
        })).Entities);
        Assert.Equal(third.ModifiedTime, Assert.Single((await store.GetChangedEntitiesAsync(new GetChangedEntitiesRequest
        {
            EntityIdTimestamps = [new(id, first.ModifiedTime)],
        })).Entities).Entity!.ModifiedTime);
        var query = await store.QueryAsync(new QueryRequest
        {
            Clauses = [new TopLevelQueryClause { ClauseIdentifier = new("all"),
                Clause = new EntityTypeQueryClause { EntityTypeNames = new(["entity"]) } }],
            Timestamps = [second.ModifiedTime, third.ModifiedTime],
        });
        Assert.Equal(second.ModifiedTime, Assert.Single(query.Batches.First().Entities).ModifiedTime);
        Assert.Equal(third.ModifiedTime, query.Batches.Last().Entities.Single(entity => entity.EntityId == id).ModifiedTime);
        var export = await store.ExportAsync(new ExportRequest());
        Assert.Equal(Head(directory.Path), export.FinalSnapshotTime);
        Assert.Equal(third.ModifiedTime, export.ChangeBatches.SelectMany(batch => batch.Entities)
            .Single(entity => entity.EntityId == id).ModifiedTime);
        Assert.Equal(2, (await store.ExportAsync(new ExportRequest { SnapshotTime = second.ModifiedTime })).ChangeBatches.Count);
        Assert.Equal(third.ModifiedTime, (await Read(new GitDataAccessLayer(directory.Path), id)).ModifiedTime);
        Assert.False(File.Exists(Path.Combine(directory.Path, ".snapshot-revision")));
        Assert.False(File.Exists(Path.Combine(directory.Path, ".git", "phantom-snapshot-revision")));
    }

    [Fact]
    public async Task OpaqueTokens_NoOpFailureDeletionReopenAndResetUseAcceptedVersions()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-opaque-version");
        var store = new GitDataAccessLayer(directory.Path);
        var id = new EntityId(Guid.NewGuid());
        var first = Assert.Single((await store.UpdateAsync(Change(id, "first"))).EntityResults).CurrentEntity!;
        var unchanged = Assert.Single((await store.UpdateAsync(Change(id, "first", first.ConcurrencyTag))).EntityResults);
        Assert.Equal(first.ModifiedTime, Head(directory.Path));
        Assert.Equal(first.ModifiedTime, unchanged.CurrentEntity!.ModifiedTime);
        Assert.Equal(first.ConcurrencyTag, unchanged.CurrentEntity.ConcurrencyTag);
        var failed = Assert.Single((await store.UpdateAsync(Change(id, "wrong", new("stale-opaque")))).EntityResults);
        Assert.Equal(UpdateState.Failed, failed.UpdateState);
        Assert.Equal(first.ModifiedTime, Head(directory.Path));
        var deleted = Assert.Single((await store.UpdateAsync(Change(id, null, first.ConcurrencyTag))).EntityResults).CurrentEntity!;
        Assert.Null(deleted.Data);
        Assert.Equal(Head(directory.Path), deleted.ModifiedTime);
        var reopened = new GitDataAccessLayer(directory.Path);
        Assert.Equal(deleted.ModifiedTime, (await Read(reopened, id)).ModifiedTime);
        Assert.Equal(deleted.ConcurrencyTag, (await Read(reopened, id)).ConcurrencyTag);
        Assert.Equal("first", (await Read(reopened, id, first.ModifiedTime)).Data!.Value.GetProperty("value").GetString());
        Assert.Equal(UpdateState.Failed, Assert.Single((await reopened.UpdateAsync(Change(id, "stale", first.ConcurrencyTag))).EntityResults).UpdateState);
        var recreated = Assert.Single((await reopened.UpdateAsync(Change(id, "recreated", deleted.ConcurrencyTag))).EntityResults).CurrentEntity!;
        Assert.NotEqual(first.ConcurrencyTag, recreated.ConcurrencyTag);
        using (var repository = new Repository(directory.Path))
            repository.Reset(ResetMode.Hard, repository.Lookup<Commit>(first.ModifiedTime.ChangeId));
        Assert.Equal(first.ModifiedTime, (await Read(reopened, id)).ModifiedTime);
        await Assert.ThrowsAsync<ArgumentException>(() => Read(reopened, id, recreated.ModifiedTime));
        Assert.Equal(UpdateState.Failed, Assert.Single((await reopened.UpdateAsync(Change(id, "discarded", recreated.ConcurrencyTag))).EntityResults).UpdateState);
        var fresh = Assert.Single((await reopened.UpdateAsync(Change(id, "fresh", first.ConcurrencyTag))).EntityResults).CurrentEntity!;
        Assert.NotEqual(first.ConcurrencyTag, fresh.ConcurrencyTag);
        Assert.Equal(Head(directory.Path), fresh.ModifiedTime);
    }

    [Fact]
    public async Task RejectedPush_ReportsOnlyTheAcceptedCommitAfterFetchResetAndReapply()
    {
        using var remote = TestPathFactory.CreateIsolatedTempDirectory("accepted-remote");
        using var local = TestPathFactory.CreateIsolatedTempDirectory("accepted-local");
        using var sibling = TestPathFactory.CreateIsolatedTempDirectory("accepted-sibling");
        Repository.Init(remote.Path, isBare: true);
        var store = new GitDataAccessLayer(local.Path);
        var id = new EntityId(Guid.NewGuid());
        var first = Assert.Single((await store.UpdateAsync(Change(id, "first"))).EntityResults).CurrentEntity!;
        using (var repository = new Repository(local.Path))
        {
            repository.Network.Remotes.Add("origin", remote.Path);
            repository.Branches.Update(repository.Head, branch =>
            {
                branch.Remote = "origin";
                branch.UpstreamBranch = $"refs/heads/{repository.Head.FriendlyName}";
            });
            repository.Network.Push(repository.Head, new PushOptions());
        }
        Repository.Clone(remote.Path, sibling.Path);
        var injected = false;
        store.BeforeCommit = () =>
        {
            if (injected) return;
            injected = true;
            using var repository = new Repository(sibling.Path);
            File.WriteAllText(Path.Combine(sibling.Path, "unrelated.txt"), "accepted remote work");
            Commands.Stage(repository, "unrelated.txt");
            var signature = new Signature("Owned fixture", "fixture@example.invalid", DateTimeOffset.UtcNow);
            repository.Commit("Concurrent remote work", signature, signature);
            repository.Network.Push(repository.Head, new PushOptions());
        };
        var accepted = Assert.Single((await store.UpdateAsync(Change(id, "accepted", first.ConcurrencyTag))).EntityResults).CurrentEntity!;
        Assert.True(injected);
        Assert.Equal(Head(remote.Path), accepted.ModifiedTime);
        Assert.Equal(Head(local.Path), accepted.ModifiedTime);
        Assert.Equal(2, Assert.Single((await store.GetHistoryAsync(new GetHistoryRequest { EntityIds = [id] })).History).UpdateTimes.Count);
        Assert.Equal("accepted remote work", File.ReadAllText(Path.Combine(local.Path, "unrelated.txt")));
        Assert.Equal(accepted.ConcurrencyTag, (await Read(new GitDataAccessLayer(local.Path), id)).ConcurrencyTag);
    }

    [Fact]
    public async Task StandaloneAndLegacyMetadataUseLocalTokensWithoutReadingOrChangingOldMarkers()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("local-opaque-version");
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2025-01-01T00:00:00.123+00:00"));
        var store = new FilesystemDataAccessLayer(directory.Path, clock);
        var id = new EntityId(Guid.NewGuid());
        var first = Assert.Single((await store.UpdateAsync(Change(id, "first"))).EntityResults).CurrentEntity!;
        Assert.Equal(clock.GetUtcNow(), first.ModifiedTime.DateTime);
        Assert.True(Guid.TryParse(first.ConcurrencyTag!.Value.Value, out _));
        Assert.False(File.Exists(Path.Combine(directory.Path, ".snapshot-revision")));
        var metadata = Assert.Single(Directory.EnumerateFiles(directory.Path, "*.meta", SearchOption.AllDirectories));
        File.WriteAllText(metadata, """{"concurrencyTag":"41","modifiedTimeUtc":"2020-01-01T00:00:00Z","changeId":"41"}""");
        File.WriteAllText(Path.Combine(directory.Path, ".snapshot-revision"), "not a counter");
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        File.WriteAllText(Path.Combine(directory.Path, ".git", "phantom-snapshot-revision"), "preserve");
        var reopened = new FilesystemDataAccessLayer(directory.Path, clock);
        Assert.Equal(new ConcurrencyTag("41"), (await Read(reopened, id)).ConcurrencyTag);
        var updated = Assert.Single((await reopened.UpdateAsync(Change(id, "second", new("41")))).EntityResults).CurrentEntity!;
        Assert.True(Guid.TryParse(updated.ConcurrencyTag!.Value.Value, out _));
        Assert.NotEqual(first.ModifiedTime.ChangeId, updated.ModifiedTime.ChangeId);
        var removed = Assert.Single((await reopened.UpdateAsync(Change(id, null, updated.ConcurrencyTag))).EntityResults).CurrentEntity!;
        Assert.Equal(removed.ConcurrencyTag, (await Read(new FilesystemDataAccessLayer(directory.Path), id)).ConcurrencyTag);
        Assert.Equal("not a counter", File.ReadAllText(Path.Combine(directory.Path, ".snapshot-revision")));
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(directory.Path, ".git", "phantom-snapshot-revision")));
    }

    [Fact]
    public async Task LegacyGitNumericMetadata_MigratesWithoutMarkersOrLostSameSecondDelta()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("legacy-git-time");
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2025-01-01T00:00:00.777+00:00"));
        var id = new EntityId(Guid.NewGuid());
        await new FilesystemDataAccessLayer(directory.Path, clock).UpdateAsync(Change(id, "legacy"));
        var metadata = Assert.Single(Directory.EnumerateFiles(directory.Path, "*.meta", SearchOption.AllDirectories));
        File.WriteAllText(metadata, """{"concurrencyTag":"41","modifiedTimeUtc":"2025-01-01T00:00:00.777Z","changeId":"41"}""");
        Repository.Init(directory.Path);
        File.WriteAllText(Path.Combine(directory.Path, ".snapshot-revision"), "legacy root");
        File.WriteAllText(Path.Combine(directory.Path, ".git", "phantom-snapshot-revision"), "legacy private");
        using (var repository = new Repository(directory.Path))
        {
            Commands.Stage(repository, "entities");
            var signature = new Signature("Owned fixture", "fixture@example.invalid", clock.GetUtcNow());
            repository.Commit("Legacy numeric metadata", signature, signature);
        }
        var store = new GitDataAccessLayer(directory.Path, clock);
        var legacy = await Read(store, id);
        Assert.Equal(Head(directory.Path), legacy.ModifiedTime);
        Assert.Equal(new ConcurrencyTag("41"), legacy.ConcurrencyTag);
        var updated = Assert.Single((await store.UpdateAsync(Change(id, "modern", legacy.ConcurrencyTag))).EntityResults).CurrentEntity!;
        var oldLocal = new Timestamp(clock.GetUtcNow(), "41");
        Assert.Equal(updated.ModifiedTime, Assert.Single((await store.GetChangedEntitiesAsync(new GetChangedEntitiesRequest
        {
            EntityIdTimestamps = [new(id, oldLocal)],
        })).Entities).Entity!.ModifiedTime);
        Assert.Equal(updated.ModifiedTime, Assert.Single((await store.ExportAsync(new ExportRequest
        {
            SnapshotTime = oldLocal,
        })).ChangeBatches).ChangeTime);
        Assert.Equal("legacy root", File.ReadAllText(Path.Combine(directory.Path, ".snapshot-revision")));
        Assert.Equal("legacy private", File.ReadAllText(Path.Combine(directory.Path, ".git", "phantom-snapshot-revision")));
        using var verification = new Repository(directory.Path);
        Assert.Null(verification.Head.Tip.Tree[".snapshot-revision"]);
    }

    [Fact]
    public async Task LegacyDeletionWithoutMetadata_ReopensAsAcceptedTombstoneAndRejectsStaleToken()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("legacy-git-delete");
        var id = new EntityId(Guid.NewGuid());
        var store = new GitDataAccessLayer(directory.Path);
        var first = Assert.Single((await store.UpdateAsync(Change(id, "first"))).EntityResults).CurrentEntity!;
        var entityDirectory = FilesystemDataAccessLayer.GetEntityDirectory(directory.Path, id);
        using (var repository = new Repository(directory.Path))
        {
            File.Delete(Path.Combine(entityDirectory, $"{id}.json"));
            File.Delete(Path.Combine(entityDirectory, $"{id}.meta"));
            Commands.Stage(repository, "entities");
            var signature = new Signature("Owned fixture", "fixture@example.invalid", DateTimeOffset.UtcNow);
            repository.Commit("Legacy deletion without tombstone metadata", signature, signature);
        }
        var reopened = new GitDataAccessLayer(directory.Path);
        var deleted = await Read(reopened, id);
        Assert.Null(deleted.Data);
        Assert.Equal(Head(directory.Path), deleted.ModifiedTime);
        Assert.Equal(new ConcurrencyTag(deleted.ModifiedTime.ChangeId), deleted.ConcurrencyTag);
        Assert.Equal(UpdateState.Failed, Assert.Single((await reopened.UpdateAsync(Change(id, "stale", first.ConcurrencyTag))).EntityResults).UpdateState);
        var recreated = Assert.Single((await reopened.UpdateAsync(Change(id, "new", deleted.ConcurrencyTag))).EntityResults).CurrentEntity!;
        Assert.Equal(Head(directory.Path), recreated.ModifiedTime);
        Assert.True(Guid.TryParse(recreated.ConcurrencyTag!.Value.Value, out _));
        Assert.Null((await Read(reopened, id, deleted.ModifiedTime)).Data);
    }

    [Fact]
    public async Task HistoricalNamesAndRelationships_UseTheSelectedCommitAndEntitySpecificVersions()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-history-index");
        var clock = new AdjustableClock(DateTimeOffset.Parse("2025-01-02T03:04:05Z"));
        var store = new GitDataAccessLayer(directory.Path, clock);
        var id = new EntityId(Guid.NewGuid());
        var relationshipId = new EntityId(Guid.NewGuid());
        UpdateRequest Named(string name, ConcurrencyTag? token = null) => Change(id, name, token) with
        {
            Changes = [Change(id, name, token).Changes.Single() with
            {
                Data = JsonSerializer.SerializeToElement(new Dictionary<string, object>
                {
                    ["entity-id"] = id.ToString(), ["entity-types"] = new[] { "entity" },
                    ["names"] = new[] { new[] { name } },
                }),
            }],
        };
        var first = Assert.Single((await store.UpdateAsync(Named("before"))).EntityResults).CurrentEntity!;
        var relation = Assert.Single((await store.UpdateAsync(Change(relationshipId, "relation") with
        {
            Changes = [Change(relationshipId, "relation").Changes.Single() with
            {
                Data = JsonSerializer.SerializeToElement(new Dictionary<string, object>
                {
                    ["entity-id"] = relationshipId.ToString(), ["entity-types"] = new[] { "relationship" },
                    ["participants"] = new Dictionary<string, object> { ["entities"] = new[] { id.ToString() } },
                }),
            }],
        })).EntityResults).CurrentEntity!;
        // Ancestry still advances when the injected commit clock moves backwards.
        clock.UtcNow = clock.GetUtcNow().AddSeconds(-1);
        var renamed = Assert.Single((await store.UpdateAsync(Named("after", first.ConcurrencyTag))).EntityResults).CurrentEntity!;
        Assert.True(renamed.ModifiedTime.DateTime < first.ModifiedTime.DateTime);
        var result = await store.GetAsync(new GetRequest
        {
            Entities = [new GetEntityRequest { EntityName = new EntityName(["before"]) }],
            RelationshipsToReturn = [], Timestamps = [first.ModifiedTime, relation.ModifiedTime, renamed.ModifiedTime],
        });
        var batches = result.Batches.ToArray();
        Assert.Empty(Assert.Single(batches[0].Entities).Relationships);
        var historical = Assert.Single(batches[1].Entities);
        Assert.Equal(first.ModifiedTime, historical.ModifiedTime);
        Assert.Equal(relation.ModifiedTime, Assert.Single(historical.Relationships).ModifiedTime);
        Assert.Empty(batches[2].Entities);
        var current = Assert.Single(Assert.Single((await store.GetAsync(new GetRequest
        {
            Entities = [new GetEntityRequest { EntityName = new EntityName(["after"]) }], RelationshipsToReturn = [],
        })).Batches).Entities);
        Assert.Equal(renamed.ModifiedTime, current.ModifiedTime);
        Assert.Equal(relation.ModifiedTime, Assert.Single(current.Relationships).ModifiedTime);
        Assert.Equal(renamed.ModifiedTime, Assert.Single((await store.GetChangedEntitiesAsync(new GetChangedEntitiesRequest
        {
            EntityIdTimestamps = [new(id, relation.ModifiedTime)],
        })).Entities).Entity!.ModifiedTime);
    }

    [Fact]
    public async Task FailedBatch_DoesNotPublishPartialEntitiesOrProvisionalVersions()
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-aborted-batch");
        var store = new GitDataAccessLayer(directory.Path);
        var id = new EntityId(Guid.NewGuid());
        var newId = new EntityId(Guid.NewGuid());
        var first = Assert.Single((await store.UpdateAsync(Change(id, "first"))).EntityResults).CurrentEntity!;
        var result = await store.UpdateAsync(Change(id, "stale", new("stale")) with
        {
            Changes = [Change(newId, "must not appear").Changes.Single(), Change(id, "stale", new("stale")).Changes.Single()],
        });
        Assert.Contains(result.EntityResults, entity => entity.UpdateState == UpdateState.Failed);
        Assert.Null(result.EntityResults.Single(entity => entity.ResultingEntityId == newId).CurrentEntity);
        Assert.Equal(first.ModifiedTime, result.EntityResults.Single(entity => entity.ResultingEntityId == id).CurrentEntity!.ModifiedTime);
        Assert.Equal(first.ModifiedTime, Head(directory.Path));
        Assert.Empty(Assert.Single((await store.GetAsync(new GetRequest
        {
            Entities = [new GetEntityRequest { EntityId = newId }],
        })).Batches).Entities);
        Assert.Equal(first.ModifiedTime, (await Read(new GitDataAccessLayer(directory.Path), id)).ModifiedTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NegationQuery_DeletedEntitiesNeverConsumeLiveOrTopSlotsAcrossSnapshotsAndClone(bool bounded)
    {
        using var directory = TestPathFactory.CreateIsolatedTempDirectory("git-query-tombstone");
        using var clone = TestPathFactory.CreateIsolatedTempDirectory("git-query-clone");
        var store = new GitDataAccessLayer(directory.Path);
        var doomedId = new EntityId(Guid.NewGuid());
        var firstId = new EntityId(Guid.NewGuid());
        var secondId = new EntityId(Guid.NewGuid());
        var excludedId = new EntityId(Guid.NewGuid());
        var doomed = Assert.Single((await store.UpdateAsync(Change(doomedId, "0"))).EntityResults).CurrentEntity!;
        await store.UpdateAsync(Change(firstId, "1"));
        await store.UpdateAsync(Change(secondId, "2"));
        await store.UpdateAsync(Change(excludedId, "excluded") with
        {
            Changes = [Change(excludedId, "excluded").Changes.Single() with
            {
                Data = JsonSerializer.SerializeToElement(new Dictionary<string, object>
                {
                    ["entity-id"] = excludedId.ToString(), ["entity-types"] = new[] { "excluded" },
                    ["value"] = "excluded",
                }),
            }],
        });
        var beforeDeletion = Head(directory.Path);
        var negation = new NotQueryClause
        {
            Clause = new EntityTypeQueryClause { EntityTypeNames = new(["excluded"]) },
        };
        var request = new QueryRequest
        {
            Clauses = [new TopLevelQueryClause
            {
                ClauseIdentifier = new("not-excluded"),
                Clause = bounded ? new TopQueryClause
                {
                    Clause = negation, ResultLimit = new(2),
                    SortSpecifications = [new SortSpecification
                    {
                        FieldPath = new("value"), Direction = SortDirection.Ascending,
                    }],
                } : negation,
            }],
        };
        async Task AssertMatches(IDataAccessLayer reader, Timestamp? cut, EntityId[] expected)
        {
            var rows = Assert.Single((await reader.QueryAsync(request with { Timestamps = [cut] })).Batches).Entities;
            Assert.Equal(expected.Length, rows.Count);
            Assert.All(rows, entity => Assert.NotNull(entity.Data));
            Assert.Equal(expected.OrderBy(id => id.Value), rows.Select(entity => entity.EntityId).OrderBy(id => id.Value));
        }
        var beforeIds = bounded ? new[] { doomedId, firstId } : new[] { doomedId, firstId, secondId };
        await AssertMatches(store, null, beforeIds);
        var deleted = Assert.Single((await store.UpdateAsync(Change(doomedId, null, doomed.ConcurrencyTag))).EntityResults).CurrentEntity!;
        Repository.Clone(directory.Path, clone.Path);
        foreach (var reader in new[] { store, new GitDataAccessLayer(directory.Path), new GitDataAccessLayer(clone.Path) })
        {
            await AssertMatches(reader, beforeDeletion, beforeIds);
            await AssertMatches(reader, deleted.ModifiedTime, [firstId, secondId]);
            await AssertMatches(reader, null, [firstId, secondId]);
            var tombstone = await Read(reader, doomedId);
            Assert.Null(tombstone.Data);
            Assert.Equal(deleted.ModifiedTime, tombstone.ModifiedTime);
            Assert.Equal(deleted.ConcurrencyTag, tombstone.ConcurrencyTag);
            Assert.Equal(doomed.ModifiedTime, (await Read(reader, doomedId, doomed.ModifiedTime)).ModifiedTime);
            Assert.Equal(new[] { doomed.ModifiedTime, deleted.ModifiedTime },
                Assert.Single((await reader.GetHistoryAsync(new GetHistoryRequest { EntityIds = [doomedId] })).History).UpdateTimes);
            Assert.Null((await reader.ExportAsync(new ExportRequest())).ChangeBatches.SelectMany(batch => batch.Entities)
                .Single(entity => entity.EntityId == doomedId).Data);
        }
        Assert.Equal(UpdateState.Failed, Assert.Single((await store.UpdateAsync(Change(doomedId, "stale", doomed.ConcurrencyTag))).EntityResults).UpdateState);
        Assert.Equal(deleted.ModifiedTime, Head(directory.Path));
    }

    private sealed class AdjustableClock(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => this.UtcNow;
    }
}
