using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class CanonicalSourceDurabilityTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LegacyCanonicalBootstrap_SubscribeBeforeSeed_ReceivesCoveredCanonicalBaseline(bool cancel, bool dispose)
    {
        var store = new GatedStore { HoldCommit = true };
        await store.SeedLegacyAsync();
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(store, history);
        await source.InitializeAsync("legacy-seed", CancellationToken.None);
        using var lifetime = new CancellationTokenSource();
        var appends = new List<AgentChatPresentationSource.Append>();
        var subscribing = source.SubscribeAsync(appends.Add, lifetime.Token);
        var restoring = source.ReadRestoreAsync(lifetime.Token);
        await store.CommitEntered.Task;
        Assert.False(subscribing.IsCompleted);
        Assert.False(restoring.IsCompleted);
        if (cancel || dispose)
        {
            if (dispose) await source.DisposeAsync();
            else lifetime.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscribing);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restoring);
            return;
        }
        store.ReleaseCommit.TrySetResult();
        var receipts = await restoring;
        await using var subscription = await subscribing;
        Assert.Single(receipts!);
        Assert.Equal(0, store.CanonicalMessageReads);
        Assert.NotNull(subscription.Snapshot.CanonicalCursor);
        Assert.True(subscription.Snapshot.CanonicalCursor!.Version > 0);
        Assert.Equal(1, subscription.Snapshot.Count);
        source.BeginRuntimePublication();
        history.Add(new() { Role = ChatRole.User, Contents = [new TextContent("new live input")] });
        var append = Assert.Single(appends);
        Assert.Equal(subscription.Snapshot.CanonicalCursor, append.Before);
        await append.Durability!;
        Assert.Equal("legacy input", Assert.Single((await subscription.ReadDisplayHistoryAsync(
            new() { Snapshot = subscription.Snapshot })).Messages).Message.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddressedCommittedBodyAndReplay_DoNotWaitForOrInheritUnrelatedFutureFailure(bool failFuture)
    {
        var store = new GatedStore { FailHeldCommit = failFuture };
        var history = new AgentChatHistoryCollection();
        var source = new AgentChatPresentationSource(store, history);
        var publications = new List<AgentChatPresentationSource.Append>();
        ((System.Collections.Specialized.INotifyCollectionChanged)history).CollectionChanged += (_, change) =>
            Assert.Same(publications.Last(), source.CaptureCanonicalChange(change));
        Task<AIContent>? oldBody = null;
        Task<AIContent>? futureBody = null;
        Task<AgentCanonicalHistoryChange[]>? replay = null;
        Task? futureDurability = null;
        AgentChatPresentationSource.Subscription? subscription = null;
        try
        {
            await source.InitializeAsync("addressed", CancellationToken.None);
            source.BeginRuntimePublication();
            subscription = await source.SubscribeAsync(publications.Add, CancellationToken.None);
            history.Add(new()
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("equal-call", "synthetic",
                    new Dictionary<string, object?> { ["complete"] = new string('o', 8192) })],
            });
            var original = Assert.Single(publications);
            await original.Durability!;
            store.HoldCommit = true;
            history.Add(new()
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("equal-call", "synthetic",
                    new Dictionary<string, object?> { ["complete"] = "future body" })],
            });
            var future = publications[1];
            futureDurability = future.Durability!;
            await store.CommitEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            oldBody = subscription.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = "addressed",
                Payload = new()
                {
                    Occurrence = original.Rows[0].Position.Occurrence,
                    Revision = original.Rows[0].Revision, ContentIndex = 0,
                },
            }).AsTask();
            replay = subscription.ReadCanonicalChangesAsync(
                subscription.Snapshot.CanonicalCursor!, original.After!, CancellationToken.None).AsTask();
            futureBody = subscription.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = "addressed",
                Payload = new()
                {
                    Occurrence = future.Rows[0].Position.Occurrence,
                    Revision = future.Rows[0].Revision, ContentIndex = 0,
                },
            }).AsTask();
            await Task.WhenAll(store.ToolReadEntered.Task, store.ReplayReadEntered.Task)
                .WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(futureDurability.IsCompleted);
            Assert.False(futureBody.IsCompleted);
            Assert.Equal(new string('o', 8192), Assert.IsType<JsonElement>(
                Assert.IsType<FunctionCallContent>(await oldBody).Arguments!["complete"]).GetString());
            var change = Assert.Single(await replay);
            Assert.Equal(original.Before, change.Before);
            Assert.Equal(original.After, change.After);
            Assert.Equal(original.Rows[0].Position.Occurrence, Assert.Single(change.Rows).Position.Occurrence);
            store.ReleaseCommit.TrySetResult();
            if (failFuture)
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await futureDurability);
                Assert.Equal("synthetic future canonical failure", failure.Message);
                Assert.Equal(failure, await Assert.ThrowsAsync<InvalidOperationException>(async () => await futureBody));
            }
            else
            {
                await futureDurability;
                Assert.Equal("future body", Assert.IsType<JsonElement>(
                    Assert.IsType<FunctionCallContent>(await futureBody).Arguments!["complete"]).GetString());
            }
            Assert.Equal(new string('o', 8192), Assert.IsType<JsonElement>(
                Assert.IsType<FunctionCallContent>(await subscription.ReadDisplayToolPayloadAsync(new()
                {
                    AgentSessionId = "addressed",
                    Payload = new()
                    {
                        Occurrence = original.Rows[0].Position.Occurrence,
                        Revision = original.Rows[0].Revision, ContentIndex = 0,
                    },
                })).Arguments!["complete"]).GetString());
        }
        finally
        {
            store.ReleaseCommit.TrySetResult();
            Task?[] owned = [oldBody, futureBody, replay, futureDurability];
            await Task.WhenAll(owned.OfType<Task>()).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (subscription is not null) await subscription.DisposeAsync();
            await source.DisposeAsync().AsTask().ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    private sealed class GatedStore : IAgentDisplayHistoryPrefixStore, IAgentCanonicalHistoryStore
    {
        private readonly InMemoryAgentPersistenceStore inner = new();
        internal bool HoldCommit { get; set; }
        internal bool FailHeldCommit { get; init; }
        internal TaskCompletionSource CommitEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ToolReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReplayReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ValueTask SeedLegacyAsync() => this.inner.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "legacy-seed" },
            NewMessages = [new(ChatRole.User, "legacy input")],
        });
        public ValueTask<AgentDisplayRestoreMessage[]> ReadDisplayRestoreAsync(
            AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default)
            => this.inner.ReadDisplayRestoreAsync(snapshot, cancellationToken);
        public ValueTask<AgentDisplayHistoryPage> ReadDisplayOccurrencesAsync(
            AgentDisplayHistorySnapshot snapshot, IReadOnlyList<AgentDisplayHistoryPosition> positions,
            CancellationToken cancellationToken = default)
            => this.inner.ReadDisplayOccurrencesAsync(snapshot, positions, cancellationToken);

        public async ValueTask<AgentCanonicalHistoryHead> CommitCanonicalHistoryAsync(
            AgentCanonicalHistoryWrite request, CancellationToken cancellationToken = default)
        {
            if (this.HoldCommit)
            {
                this.CommitEntered.TrySetResult();
                await this.ReleaseCommit.Task.WaitAsync(cancellationToken);
                if (this.FailHeldCommit) throw new InvalidOperationException("synthetic future canonical failure");
            }
            return await this.inner.CommitCanonicalHistoryAsync(request, cancellationToken);
        }
        public ValueTask<AgentCanonicalHistoryChange[]> ReadCanonicalChangesAsync(
            string sessionId, AgentCanonicalHistoryCursor after, AgentCanonicalHistoryCursor through,
            int maximumChanges = 64, CancellationToken cancellationToken = default)
        {
            this.ReplayReadEntered.TrySetResult();
            return this.inner.ReadCanonicalChangesAsync(sessionId, after, through, maximumChanges, cancellationToken);
        }
        public ValueTask<AIContent> ReadCanonicalToolAsync(string sessionId, Guid streamId,
            AgentDisplayToolPayloadReference payload, CancellationToken cancellationToken = default)
        {
            this.ToolReadEntered.TrySetResult();
            return this.inner.ReadCanonicalToolAsync(sessionId, streamId, payload, cancellationToken);
        }
        public ValueTask<AgentCanonicalHistoryHead?> ReadCanonicalHeadAsync(
            string sessionId, CancellationToken cancellationToken = default)
            => this.inner.ReadCanonicalHeadAsync(sessionId, cancellationToken);
        public ValueTask<AgentCanonicalHistoryHead> ClaimCanonicalWriterAsync(string sessionId,
            AgentCanonicalHistoryHead? expected, Guid writerId, CancellationToken cancellationToken = default)
            => this.inner.ClaimCanonicalWriterAsync(sessionId, expected, writerId, cancellationToken);
        public ValueTask<AgentCanonicalHistoryHead> DiscardTransientCanonicalHistoryAsync(
            AgentCanonicalHistoryHead head, CancellationToken cancellationToken = default)
            => this.inner.DiscardTransientCanonicalHistoryAsync(head, cancellationToken);
        public ValueTask<AgentDisplayHistorySnapshot> OpenCanonicalSnapshotAsync(string sessionId,
            AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken = default)
            => this.inner.OpenCanonicalSnapshotAsync(sessionId, cursor, cancellationToken);
        public ValueTask<AgentDisplayHistoryPage> ReadCanonicalPageAsync(
            ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
            => this.inner.ReadCanonicalPageAsync(request, cancellationToken);
        internal int CanonicalMessageReads { get; private set; }
        public ValueTask<ChatMessage> ReadCanonicalMessageAsync(string sessionId, Guid streamId,
            AgentCanonicalHistoryOccurrence occurrence, CancellationToken cancellationToken = default)
        {
            this.CanonicalMessageReads++;
            return this.inner.ReadCanonicalMessageAsync(sessionId, streamId, occurrence, cancellationToken);
        }
        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(
            ReadMessagesRequest request, CancellationToken cancellationToken = default)
            => this.inner.OpenDisplayHistoryAsync(request, cancellationToken);
        public ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(
            ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
            => this.inner.ReadDisplayHistoryAsync(request, cancellationToken);
        public ValueTask<AIContent> ReadDisplayToolPayloadAsync(
            ReadAgentDisplayToolPayloadRequest request, CancellationToken cancellationToken = default)
            => this.inner.ReadDisplayToolPayloadAsync(request, cancellationToken);
        public ValueTask ReleaseDisplayHistoryAsync(
            AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default)
            => this.inner.ReleaseDisplayHistoryAsync(snapshot, cancellationToken);
    }
}
