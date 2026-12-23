using System.Collections.Specialized;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using System.Collections.Concurrent;
using Phantom.Workspaces.Llm.Interfaces;
using Xunit.Abstractions;

namespace Phantom.Workspaces.Data.MongoDB.Tests;

[Trait("Category", "SlowDocker")]
[Collection(nameof(MongoDbCanonicalHistoryTests))]
public sealed class MongoDbCanonicalHistoryTests(IsolatedCanonicalMongoFixture<MongoDbCanonicalHistoryTests> fixture, ITestOutputHelper output)
    : IClassFixture<IsolatedCanonicalMongoFixture<MongoDbCanonicalHistoryTests>>
{
    [Theory]
    [InlineData(64, 65536)]
    [InlineData(64, 131072)]
    [InlineData(128, 65536)]
    [InlineData(128, 131072)]
    public async Task ImmutableContentReferences_StoreOnlyChangedBodyChunksAndPreserveExactFrozenReads(int count, int size)
    {
        await using var store = new MongoDbAgentPersistenceStore(fixture.Database, fixture.CollectionName);
        var session = Guid.NewGuid().ToString("N");
        var head = await store.ClaimCanonicalWriterAsync(session, null, Guid.NewGuid());
        var contents = Enumerable.Range(0, count).SelectMany(index => new AIContent[]
        {
            new FunctionCallContent($"call-{index:D4}", "read",
                new Dictionary<string, object?> { ["complete"] = new string('a', size) }),
            new FunctionResultContent($"call-{index:D4}", new string('r', size)),
        }).ToArray();
        var row = new AgentCanonicalHistoryRow(new(new() { Occurrence = "row", Sequence = 0 }, 1),
            new(ChatRole.Assistant, contents));
        head = await store.CommitCanonicalHistoryAsync(new(session, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [row])));
        var frozen = await store.OpenCanonicalSnapshotAsync(session, head.Cursor);
        var revised = contents.ToArray();
        var changedIndex = revised.Length - 2;
        revised[changedIndex] = new FunctionCallContent($"call-{count - 1:D4}", "read",
            new Dictionary<string, object?> { ["complete"] = new string('c', size) });
        var replacement = row with
        {
            Occurrence = row.Occurrence with { Revision = 2 },
            Message = new(ChatRole.Assistant, revised),
            ContentReferences = Enumerable.Range(0, revised.Length).Select(index =>
                index == changedIndex ? null : new AgentCanonicalContentReference("row", 1, index)).ToArray(),
        };
        var request = new AgentCanonicalHistoryWrite(session, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Replace, 0, 0, 1, [replacement]));
        head = await store.CommitCanonicalHistoryAsync(request);
        Assert.Equal(head, await store.CommitCanonicalHistoryAsync(request));
        var collection = fixture.Database.GetCollection<BsonDocument>($"{fixture.CollectionName}-canonical-history");
        var prefix = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(session))) +
            $"/{head.Cursor.StreamId:N}/body/" +
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("row"))) + "/2/";
        var documents = await collection.Find(new BsonDocument("_id",
            new BsonRegularExpression("^" + System.Text.RegularExpressions.Regex.Escape(prefix)))).ToListAsync();
        var references = documents.Where(document => document.Contains("reference")).ToArray();
        Assert.Equal(count * 2 - 1, references.Length);
        Assert.All(references, document =>
        {
            Assert.False(document.Contains("chunks"));
            Assert.False(document.Contains("bytes"));
            var reference = System.Text.Json.JsonSerializer.Deserialize<AgentCanonicalContentReference>(
                document["reference"].AsString, AIJsonUtilities.DefaultOptions)!;
            Assert.Equal("row", reference.Occurrence);
            Assert.Equal(1, reference.Revision);
            Assert.NotEqual(changedIndex, reference.ContentIndex);
        });
        Assert.Equal(3, documents.Count(document => document.Contains("payload")));
        var old = await store.ReadCanonicalMessageAsync(session, head.Cursor.StreamId, row.Occurrence);
        var current = await store.ReadCanonicalMessageAsync(session, head.Cursor.StreamId, replacement.Occurrence);
        for (var index = 0; index < contents.Length; index++)
        {
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize<AIContent>(contents[index], AIJsonUtilities.DefaultOptions),
                System.Text.Json.JsonSerializer.Serialize(old.Contents[index], AIJsonUtilities.DefaultOptions));
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize<AIContent>(revised[index], AIJsonUtilities.DefaultOptions),
                System.Text.Json.JsonSerializer.Serialize(current.Contents[index], AIJsonUtilities.DefaultOptions));
        }
        var frozenPage = await store.ReadCanonicalPageAsync(new() { Snapshot = frozen });
        Assert.All(Assert.Single(frozenPage.Messages).ToolPayloads, reference => Assert.Equal(1, reference.Revision));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await store.CommitCanonicalHistoryAsync(new(session, head.WriterId, Guid.NewGuid(), head.Cursor,
                new(NotifyCollectionChangedAction.Replace, 0, 0, 1,
                    [replacement with { Occurrence = replacement.Occurrence with { Revision = 3 },
                        ContentReferences = [new("row", 2, 0), .. replacement.ContentReferences.Skip(1)] }]))));
        Assert.Equal(head, await store.ReadCanonicalHeadAsync(session));
        output.WriteLine($"GENERIC STORAGE count={count}; body={size}; direct-reference-manifests={references.Length}; " +
            $"new-payload-chunks={documents.Count(document => document.Contains("payload"))}; " +
            "complete old/current body reads performed after measuring changed revision storage");
    }

    [Fact]
    public async Task TransientAdmission_IsBoundedCancellableAndDoesNotBlockCommittedOldBodies()
    {
        await using var store = new MongoDbAgentPersistenceStore(fixture.Database, fixture.CollectionName);
        var oldSession = Guid.NewGuid().ToString("N");
        var oldHead = await store.ClaimCanonicalWriterAsync(oldSession, null, Guid.NewGuid());
        var original = Row("old", "old admitted body", transient: true);
        oldHead = await store.CommitCanonicalHistoryAsync(new(oldSession, oldHead.WriterId, Guid.NewGuid(), oldHead.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [original])));
        var heads = new List<AgentCanonicalHistoryHead>();
        for (var index = 0; index < 9; index++)
            heads.Add(await store.ClaimCanonicalWriterAsync(Guid.NewGuid().ToString("N"), null, Guid.NewGuid()));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = 0;
        store.BeforeCanonicalTransactionAsync = async cancellationToken =>
        {
            if (Interlocked.Increment(ref admitted) == 8) entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        store.CanonicalTransientAdmissionBlocked = admission => blocked.TrySetResult(admission);
        var publications = heads.Take(8).Select(head => store.CommitCanonicalHistoryAsync(
            new(head.SessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
                new(NotifyCollectionChangedAction.Add, -1, 0, 0,
                    [Row("one", "complete independent body", transient: true)]))).AsTask()).ToArray();
        using var cancellation = new CancellationTokenSource();
        Task<AgentCanonicalHistoryHead>? waiting = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(8, store.CanonicalStagedTransientCount);
            var ninth = heads[8];
            waiting = store.CommitCanonicalHistoryAsync(
                new(ninth.SessionId, ninth.WriterId, Guid.NewGuid(), ninth.Cursor,
                    new(NotifyCollectionChangedAction.Add, -1, 0, 0,
                        [Row("one", "cancelled admission", transient: true)])), cancellation.Token).AsTask();
            var admission = await blocked.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(admission.IsCompleted);
            Assert.False(waiting.IsCompleted);
            Assert.Equal(original.Message!.Text, (await store.ReadCanonicalMessageAsync(
                oldSession, oldHead.Cursor.StreamId, original.Occurrence)).Text);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
            Assert.Equal(8, store.CanonicalStagedTransientCount);
            Assert.Equal(ninth, await store.ReadCanonicalHeadAsync(ninth.SessionId));
        }
        finally
        {
            await cancellation.CancelAsync();
            release.TrySetResult();
            await Task.WhenAll(publications.Cast<Task>().Concat(waiting is null ? [] : new Task[] { waiting }))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
        Assert.All(await Task.WhenAll(publications), head => Assert.Equal(1, head.Count));
        Assert.Equal(0, store.CanonicalStagedTransientCount);
    }

    [Fact]
    public async Task ConcurrentDuplicate_AdmittedBeforeCommitReturnsOriginalHeadAndReleasesUnusedStaging()
    {
        await using var store = new MongoDbAgentPersistenceStore(fixture.Database, fixture.CollectionName);
        var sessionId = Guid.NewGuid().ToString("N");
        var head = await store.ClaimCanonicalWriterAsync(sessionId, null, Guid.NewGuid());
        var request = new AgentCanonicalHistoryWrite(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [Row("same", "exact complete body", transient: true)]));
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeCanonicalCommitAsync = async cancellationToken =>
        {
            firstEntered.TrySetResult();
            await releaseFirst.Task.WaitAsync(cancellationToken);
        };
        var admissions = 0;
        store.BeforeCanonicalTransactionAsync = async cancellationToken =>
        {
            if (Interlocked.Increment(ref admissions) == 2)
            {
                secondEntered.TrySetResult();
                await releaseSecond.Task.WaitAsync(cancellationToken);
            }
        };
        var first = store.CommitCanonicalHistoryAsync(request).AsTask();
        Task<AgentCanonicalHistoryHead>? second = null;
        try
        {
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            second = store.CommitCanonicalHistoryAsync(request).AsTask();
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(2, store.CanonicalStagedTransientCount);
            releaseFirst.TrySetResult();
            var accepted = await first;
            releaseSecond.TrySetResult();
            Assert.Equal(accepted, await second);
            Assert.Equal(1, accepted.Count);
            Assert.Equal(0, store.CanonicalStagedTransientCount);
            Assert.Equal("exact complete body", (await store.ReadCanonicalMessageAsync(
                sessionId, head.Cursor.StreamId, request.Mutation.Rows[0].Occurrence)).Text);
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            Task[] owned = second is null ? [first] : [first, second];
            await Task.WhenAll(owned).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImmutableRevision_CannotChangeStorageKindOrContentsAndExactResetReleasesUnusedStaging(bool transient)
    {
        await using var store = new MongoDbAgentPersistenceStore(fixture.Database, fixture.CollectionName);
        var sessionId = Guid.NewGuid().ToString("N");
        var head = await store.ClaimCanonicalWriterAsync(sessionId, null, Guid.NewGuid());
        var row = Row("immutable", "immutable full body", transient: transient);
        head = await store.CommitCanonicalHistoryAsync(new(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [row])));
        head = await store.CommitCanonicalHistoryAsync(new(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0, [row])));
        Assert.Equal(0, store.CanonicalStagedTransientCount);
        foreach (var conflicting in new[]
        {
            Row("immutable", "immutable full body", transient: !transient),
            Row("immutable", "different body", transient: transient),
        })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await store.CommitCanonicalHistoryAsync(new(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
                    new(NotifyCollectionChangedAction.Reset, -1, -1, 0, [conflicting]))));
            Assert.Equal(head, await store.ReadCanonicalHeadAsync(sessionId));
            Assert.Equal(row.Message!.Text, (await store.ReadCanonicalMessageAsync(
                sessionId, head.Cursor.StreamId, row.Occurrence)).Text);
            Assert.Equal(0, store.CanonicalStagedTransientCount);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownCommitOutcome_UsesExactDurableReceiptOrNewWriterFenceToReleaseStaging(bool committed)
    {
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = fixture.Database.Client.Settings.Clone();
        settings.ClusterConfigurator = cluster =>
        {
            cluster.Subscribe<CommandFailedEvent>(command =>
            {
                if (command.CommandName == "commitTransaction") response.TrySetResult();
            });
            cluster.Subscribe<CommandSucceededEvent>(command =>
            {
                if (command.CommandName == "commitTransaction" && command.Reply.Contains("writeConcernError"))
                    response.TrySetResult();
            });
        };
        using var client = new MongoClient(settings);
        await using var store = new MongoDbAgentPersistenceStore(
            client.GetDatabase(fixture.Database.DatabaseNamespace.DatabaseName), fixture.CollectionName);
        var sessionId = Guid.NewGuid().ToString("N");
        var head = await store.ClaimCanonicalWriterAsync(sessionId, null, Guid.NewGuid());
        var row = Row("uncertain", "complete uncertain body", transient: true);
        var request = new AgentCanonicalHistoryWrite(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [row]));
        var failure = new BsonDocument
        {
            ["failCommands"] = new BsonArray { "commitTransaction" },
            ["errorLabels"] = new BsonArray { "UnknownTransactionCommitResult" },
        };
        if (committed)
            failure["writeConcernError"] = new BsonDocument { ["code"] = 64, ["errmsg"] = "synthetic lost commit acknowledgement" };
        else failure["errorCode"] = 91;
        var administration = fixture.Database.Client.GetDatabase("admin");
        await administration.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            ["configureFailPoint"] = "failCommand", ["mode"] = "alwaysOn", ["data"] = failure,
        });
        using var cancellation = new CancellationTokenSource();
        var publication = store.CommitCanonicalHistoryAsync(request, cancellation.Token).AsTask();
        try
        {
            await response.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publication);
            Assert.Equal(1, store.CanonicalStagedTransientCount);
        }
        finally
        {
            await cancellation.CancelAsync();
            await ((Task)publication).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            await administration.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                ["configureFailPoint"] = "failCommand", ["mode"] = "off",
            });
        }
        if (committed)
        {
            var actual = (await store.ReadCanonicalHeadAsync(sessionId))!;
            Assert.Equal(head.Cursor.Version + 1, actual.Cursor.Version);
            Assert.Equal(0, store.CanonicalStagedTransientCount);
            Assert.Equal(row.Message!.Text, (await store.ReadCanonicalMessageAsync(
                sessionId, actual.Cursor.StreamId, row.Occurrence)).Text);
            Assert.Equal(actual, await store.CommitCanonicalHistoryAsync(request));
        }
        else
        {
            Assert.Equal(head, await store.ReadCanonicalHeadAsync(sessionId));
            await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
                await store.ReadCanonicalMessageAsync(sessionId, head.Cursor.StreamId, row.Occurrence));
            var claimed = await store.ClaimCanonicalWriterAsync(sessionId, head, Guid.NewGuid());
            Assert.Equal(0, store.CanonicalStagedTransientCount);
            var accepted = await store.CommitCanonicalHistoryAsync(request with { WriterId = claimed.WriterId });
            Assert.Equal(row.Message!.Text, (await store.ReadCanonicalMessageAsync(
                sessionId, accepted.Cursor.StreamId, row.Occurrence)).Text);
        }
    }

    [Fact]
    public async Task MongoCanonicalEof_NAndTwoNHaveBoundedSeedsAndLinearDatabaseWorkAndBytes()
    {
        var work = new ConcurrentQueue<(long Commands, long Bytes)>();
        var settings = fixture.Database.Client.Settings.Clone();
        settings.ClusterConfigurator = cluster =>
        {
            cluster.Subscribe<CommandStartedEvent>(command =>
            {
                if (command.CommandName is "find" or "getMore")
                    work.Enqueue((1, command.Command.ToBson().LongLength));
            });
            cluster.Subscribe<CommandSucceededEvent>(command =>
            {
                if (command.CommandName is "find" or "getMore")
                    work.Enqueue((0, command.Reply.ToBson().LongLength));
            });
        };
        using var client = new MongoClient(settings);
        var measured = new List<(long Commands, long Bytes)>();
        foreach (var count in new[] { 128, 256 })
        {
            var sessionId = Guid.NewGuid().ToString("N");
            await using var store = new MongoDbAgentPersistenceStore(
                client.GetDatabase(fixture.Database.DatabaseNamespace.DatabaseName), fixture.CollectionName);
            var head = await store.ClaimCanonicalWriterAsync(sessionId, null, Guid.NewGuid());
            var expected = new List<string>();
            for (var start = 0; start < count; start += 64)
            {
                var rows = Enumerable.Range(start, Math.Min(64, count - start)).Select(index =>
                {
                    var text = $"{index}:" + new string('o', 2048);
                    expected.Add(text);
                    return new AgentCanonicalHistoryRow(new(new() { Sequence = index, Occurrence = $"row-{index}" }, 1),
                        new(ChatRole.Assistant,
                        [
                            new TextContent(text),
                            new FunctionCallContent("same-call", "synthetic",
                                new Dictionary<string, object?> { ["complete"] = new string('t', 8192) }),
                        ]));
                }).ToArray();
                Assert.InRange(rows.Length, 1, 64);
                head = await store.CommitCanonicalHistoryAsync(new(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
                    new(NotifyCollectionChangedAction.Add, -1, start, 0, rows)));
            }
            await using var reader = new MongoDbAgentPersistenceStore(
                client.GetDatabase(fixture.Database.DatabaseNamespace.DatabaseName), fixture.CollectionName);
            work.Clear();
            var snapshot = await reader.OpenCanonicalSnapshotAsync(sessionId, head.Cursor);
            var actual = new List<string>();
            AgentDisplayHistoryPosition? before = null;
            do
            {
                var page = await reader.ReadCanonicalPageAsync(new()
                {
                    Snapshot = snapshot, Before = before, MaximumMessages = 17,
                });
                Assert.InRange(page.Messages.Length, 1, 17);
                actual.InsertRange(0, page.Messages.Select(row => row.Message.Text));
                before = page.Continuation;
            } while (before is not null);
            Assert.Equal(expected, actual);
            var totals = (Commands: work.Sum(item => item.Commands), Bytes: work.Sum(item => item.Bytes));
            measured.Add(totals);
            output.WriteLine($"Canonical Mongo EOF N={count}: commands={totals.Commands}, wireBytes={totals.Bytes}, seedMaximum=64");
        }
        Assert.True(measured[1].Commands <= measured[0].Commands * 3);
        Assert.True(measured[1].Bytes <= measured[0].Bytes * 3);
    }

    [Fact]
    public async Task AbortedTransientAdd_ReleasesReservationAndAllowsIdenticalRequestRetry()
    {
        await using var store = new MongoDbAgentPersistenceStore(fixture.Database, fixture.CollectionName);
        var sessionId = Guid.NewGuid().ToString("N");
        var head = await store.ClaimCanonicalWriterAsync(sessionId, null, Guid.NewGuid());
        var request = new AgentCanonicalHistoryWrite(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [Row("retry", "complete transient", transient: true)]));
        store.BeforeCanonicalCommitAsync = _ => throw new InvalidOperationException("synthetic transaction abort");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.CommitCanonicalHistoryAsync(request));
        Assert.Equal("synthetic transaction abort", failure.Message);
        Assert.Equal(head, await store.ReadCanonicalHeadAsync(sessionId));
        Assert.Equal(0, store.CanonicalStagedTransientCount);
        store.BeforeCanonicalCommitAsync = null;
        var accepted = await store.CommitCanonicalHistoryAsync(request);
        Assert.Equal(head.Cursor.Version + 1, accepted.Cursor.Version);
        Assert.Equal("complete transient", (await store.ReadCanonicalMessageAsync(
            sessionId, head.Cursor.StreamId, request.Mutation.Rows[0].Occurrence)).Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortedTransientReplacement_CannotShadowLaterDurableRevision(bool transientOriginal)
    {
        await using var store = new MongoDbAgentPersistenceStore(fixture.Database, fixture.CollectionName);
        var sessionId = Guid.NewGuid().ToString("N");
        var head = await store.ClaimCanonicalWriterAsync(sessionId, null, Guid.NewGuid());
        var original = Row("replace", "original complete", transient: transientOriginal);
        head = await store.CommitCanonicalHistoryAsync(new(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [original])));
        var failed = Row("replace", "NEVER published", 2, transient: true);
        var request = new AgentCanonicalHistoryWrite(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Replace, 0, 0, 1, [failed]));
        store.BeforeCanonicalCommitAsync = _ => throw new InvalidOperationException("synthetic transaction abort");
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.CommitCanonicalHistoryAsync(request));
        Assert.Equal(head, await store.ReadCanonicalHeadAsync(sessionId));
        Assert.Equal("original complete", (await store.ReadCanonicalMessageAsync(
            sessionId, head.Cursor.StreamId, original.Occurrence)).Text);
        store.BeforeCanonicalCommitAsync = null;
        var durable = Row("replace", "exact durable revision", 2);
        var accepted = await store.CommitCanonicalHistoryAsync(request with
        {
            CommandId = Guid.NewGuid(), Mutation = request.Mutation with { Rows = [durable] },
        });
        Assert.Equal("exact durable revision", (await store.ReadCanonicalMessageAsync(
            sessionId, accepted.Cursor.StreamId, durable.Occurrence)).Text);
        await using var reopened = new MongoDbAgentPersistenceStore(fixture.Database, fixture.CollectionName);
        Assert.Equal("exact durable revision", (await reopened.ReadCanonicalMessageAsync(
            sessionId, accepted.Cursor.StreamId, durable.Occurrence)).Text);
        Assert.Equal("original complete", (await store.ReadCanonicalMessageAsync(
            sessionId, accepted.Cursor.StreamId, original.Occurrence)).Text);
    }

    [Fact]
    public async Task OldBodyReadsAndCommittedNewHead_DoNotWaitForUnrelatedPublisherContinuation()
    {
        await using var store = new MongoDbAgentPersistenceStore(fixture.Database, fixture.CollectionName);
        var sessionId = Guid.NewGuid().ToString("N");
        var head = await store.ClaimCanonicalWriterAsync(sessionId, null, Guid.NewGuid());
        var original = Row("old", "old immutable body", transient: true);
        head = await store.CommitCanonicalHistoryAsync(new(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [original])));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeCanonicalCommitAsync = async cancellationToken =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        var added = Row("new", new string('n', 1_100_000), transient: true);
        var request = new AgentCanonicalHistoryWrite(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 1, 0, [added]));
        var publication = store.CommitCanonicalHistoryAsync(request).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(publication.IsCompleted);
            Assert.Equal(head, await store.ReadCanonicalHeadAsync(sessionId));
            Assert.Equal(original.Message!.Text, (await store.ReadCanonicalMessageAsync(
                sessionId, head.Cursor.StreamId, original.Occurrence)).Text);
        }
        finally
        {
            release.TrySetResult();
            await ((Task)publication).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
        head = await publication;
        entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeCanonicalCommitAsync = null;
        store.AfterCanonicalCommitAsync = async cancellationToken =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        var latest = Row("latest", "latest fully committed", transient: true);
        publication = store.CommitCanonicalHistoryAsync(new(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 2, 0, [latest]))).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(publication.IsCompleted);
            var visible = (await store.ReadCanonicalHeadAsync(sessionId))!;
            Assert.Equal(head.Cursor.Version + 1, visible.Cursor.Version);
            Assert.Equal(latest.Message!.Text, (await store.ReadCanonicalMessageAsync(
                sessionId, visible.Cursor.StreamId, latest.Occurrence)).Text);
            Assert.Equal(added.Message!.Text, (await store.ReadCanonicalMessageAsync(
                sessionId, visible.Cursor.StreamId, added.Occurrence)).Text);
        }
        finally
        {
            release.TrySetResult();
            await ((Task)publication).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
        await publication;
    }

    [Fact]
    public async Task TransactionRetry_AbortsFirstAttemptAndPublishesOneExactTransientRevision()
    {
        var commands = new ConcurrentQueue<string>();
        var settings = fixture.Database.Client.Settings.Clone();
        settings.ClusterConfigurator = cluster =>
            cluster.Subscribe<CommandStartedEvent>(command => commands.Enqueue(command.CommandName));
        using var client = new MongoClient(settings);
        await using var store = new MongoDbAgentPersistenceStore(
            client.GetDatabase(fixture.Database.DatabaseNamespace.DatabaseName), fixture.CollectionName);
        var sessionId = Guid.NewGuid().ToString("N");
        var head = await store.ClaimCanonicalWriterAsync(sessionId, null, Guid.NewGuid());
        var attempts = 0;
        store.BeforeCanonicalCommitAsync = _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                var failure = new MongoException("synthetic retryable transaction failure");
                failure.AddErrorLabel("TransientTransactionError");
                throw failure;
            }
            return ValueTask.CompletedTask;
        };
        var row = Row("retry", "one complete retry body", transient: true);
        var request = new AgentCanonicalHistoryWrite(sessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [row]));
        var accepted = await store.CommitCanonicalHistoryAsync(request);
        Assert.Equal(2, attempts);
        Assert.Contains("abortTransaction", commands);
        Assert.Equal(accepted, await store.CommitCanonicalHistoryAsync(request));
        Assert.Equal(1, accepted.Count);
        Assert.Equal("one complete retry body", (await store.ReadCanonicalMessageAsync(
            sessionId, accepted.Cursor.StreamId, row.Occurrence)).Text);
    }

    [Fact]
    public async Task CanonicalBackend_RealTransactionPreservesExactRevisionsAndNeverPersistsTransientBodies()
    {
        await using var store = new MongoDbAgentPersistenceStore(fixture.Database, fixture.CollectionName);
        var sessionId = Guid.NewGuid().ToString("N");
        var writer = Guid.NewGuid();
        var head = await store.ClaimCanonicalWriterAsync(sessionId, null, writer);
        var original = Row("transient", new string('x', 2_100_000), transient: true);
        var request = new AgentCanonicalHistoryWrite(sessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [original]));
        head = await store.CommitCanonicalHistoryAsync(request);
        Assert.Equal(head, await store.CommitCanonicalHistoryAsync(request));
        var snapshot = await store.OpenCanonicalSnapshotAsync(sessionId, head.Cursor);
        Assert.Equal(original.Message!.Text, Assert.Single(
            (await store.ReadCanonicalPageAsync(new() { Snapshot = snapshot })).Messages).Message.Text);
        var replacement = Row("transient", "durable replacement", revision: 2);
        head = await store.CommitCanonicalHistoryAsync(new(sessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Replace, 0, 0, 1, [replacement])));
        Assert.Equal(original.Message.Text, (await store.ReadCanonicalMessageAsync(
            sessionId, head.Cursor.StreamId, original.Occurrence)).Text);
        Assert.Equal("durable replacement", (await store.ReadCanonicalMessageAsync(
            sessionId, head.Cursor.StreamId, replacement.Occurrence)).Text);
        var documents = await fixture.Database.GetCollection<BsonDocument>(
            $"{fixture.CollectionName}-canonical-history").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        Assert.DoesNotContain(documents, document => document.ToJson().Contains(new string('x', 100), StringComparison.Ordinal));
        await using var reopened = new MongoDbAgentPersistenceStore(fixture.Database, fixture.CollectionName);
        Assert.Equal("durable replacement", (await reopened.ReadCanonicalMessageAsync(
            sessionId, head.Cursor.StreamId, replacement.Occurrence)).Text);
        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await reopened.ReadCanonicalMessageAsync(
            sessionId, head.Cursor.StreamId, original.Occurrence));
        Assert.Equal(original.Message.Text, (await store.ReadCanonicalMessageAsync(
            sessionId, head.Cursor.StreamId, original.Occurrence)).Text);
    }

    private static AgentCanonicalHistoryRow Row(
        string occurrence, string text, long revision = 1, bool transient = false)
        => new(new(new() { Sequence = 0, Occurrence = occurrence }, revision, IsTransient: transient),
            new(ChatRole.Assistant, text));
}
