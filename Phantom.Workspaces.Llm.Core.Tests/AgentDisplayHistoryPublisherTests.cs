using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class AgentDisplayHistoryPublisherTests
{
    [Fact]
    public async Task PresentationBackpressureCannotBlockAnotherSessionsDurableWriter()
    {
        using var cancellation = new CancellationTokenSource();
        var backing = new InMemoryAgentPersistenceStore();
        await using var publisher = new AgentDisplayHistoryPublisher(backing);
        var entered = Completion();
        var allowed = Completion();
        await using var subscription = await publisher.SubscribeAsync("fenced", async (_, _) =>
        {
            entered.TrySetResult();
            await allowed.Task;
        }, cancellation.Token);
        var first = publisher.StoreAsync(Request("held presentation")).AsTask();
        await entered.Task;
        var independent = publisher.StoreAsync(Request("independent") with
        {
            Agent = new() { AgentSessionId = "other" },
        }).AsTask();
        try { Assert.True(independent.IsCompletedSuccessfully); }
        finally
        {
            allowed.TrySetResult();
            await Task.WhenAll(first, independent);
        }
        Assert.Single(await backing.ReadMessagesAsync(new() { AgentSessionId = "other" }, cancellation.Token));
    }

    [Fact]
    public async Task SnapshotCompletionAcknowledgesTheAcceptedLiveFrontier()
    {
        using var cancellation = new CancellationTokenSource();
        await using var publisher = new AgentDisplayHistoryPublisher(new InMemoryAgentPersistenceStore());
        var entered = Completion();
        var admitted = Completion();
        await using var subscription = await publisher.SubscribeAsync("fenced", async (_, _) =>
        {
            entered.TrySetResult();
            await admitted.Task;
        }, cancellation.Token);
        var writing = publisher.StoreAsync(Request("accepted live frontier")).AsTask();
        await entered.Task;
        var completing = subscription.CompleteSnapshotAsync().AsTask();
        try { Assert.False(completing.IsCompleted); }
        finally { admitted.TrySetResult(); }
        await writing;
        await completing;
    }

    [Fact]
    public async Task ReaderBorrowsKeepTheOriginalFenceForRetryUntilExplicitCompletion()
    {
        using var cancellation = new CancellationTokenSource();
        var backing = new InMemoryAgentPersistenceStore();
        await using var publisher = new AgentDisplayHistoryPublisher(backing);
        await publisher.StoreAsync(Request("before"));
        var tail = new List<AgentDisplayHistoryMessage>();
        await using var subscription = await publisher.SubscribeAsync("fenced", (commit, _) =>
        {
            tail.AddRange(commit.Messages);
            return Task.CompletedTask;
        }, cancellation.Token);
        await publisher.StoreAsync(Request("after"));
        var borrowed = await subscription.Store.OpenDisplayHistoryAsync(new() { AgentSessionId = "fenced" }, cancellation.Token);
        Assert.Same(subscription.Snapshot, borrowed);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await subscription.CompleteSnapshotAsync());
        var page = await subscription.Store.ReadDisplayHistoryAsync(new() { Snapshot = borrowed }, cancellation.Token);
        Assert.Equal("before", Assert.Single(page.Messages).Message.Text);
        await subscription.Store.ReleaseDisplayHistoryAsync(borrowed, cancellation.Token);
        var retry = await subscription.Store.OpenDisplayHistoryAsync(new() { AgentSessionId = "fenced" }, cancellation.Token);
        Assert.Same(borrowed, retry);
        await subscription.Store.ReleaseDisplayHistoryAsync(retry, cancellation.Token);
        await subscription.CompleteSnapshotAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            await subscription.Store.ReadDisplayHistoryAsync(new() { Snapshot = borrowed }, cancellation.Token));
        await publisher.StoreAsync(Request("later"));
        Assert.Equal(2, tail.Count);
        var body = await subscription.Store.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = "fenced",
            Payload = Assert.Single(tail[0].ToolPayloads),
        }, cancellation.Token);
        Assert.NotNull(Assert.IsType<FunctionCallContent>(body).Arguments);
    }

    [Fact]
    public async Task ViewDisposalCancelsAndDrainsItsReadsButLeavesDurableWritesAvailable()
        => await AssertViewReadRetirementAsync(ignoreBackingCancellation: false);

    [Fact]
    public async Task ViewDisposalMasksLateSuccessEvenWhenTheBackingReadIgnoresCancellation()
        => await AssertViewReadRetirementAsync(ignoreBackingCancellation: true);

    private static async Task AssertViewReadRetirementAsync(bool ignoreBackingCancellation)
    {
        using var cancellation = new CancellationTokenSource();
        var backing = new InMemoryAgentPersistenceStore();
        var entered = Completion();
        var allowed = Completion();
        var controlled = new ControlledStore(backing)
        {
            IgnorePageCancellation = ignoreBackingCancellation,
            BeforePage = async _ =>
            {
                entered.TrySetResult();
                await allowed.Task;
            },
        };
        await using var publisher = new AgentDisplayHistoryPublisher(controlled);
        var subscription = await publisher.SubscribeAsync("fenced", (_, _) => Task.CompletedTask, cancellation.Token);
        var reading = subscription.Store.ReadDisplayHistoryAsync(new() { Snapshot = subscription.Snapshot }, cancellation.Token).AsTask();
        await entered.Task;
        var disposing = subscription.DisposeAsync().AsTask();
        try
        {
            Assert.False(disposing.IsCompleted);
            await publisher.StoreAsync(Request("not cancelled"));
            Assert.Single(await backing.ReadMessagesAsync(new() { AgentSessionId = "fenced" }, cancellation.Token));
        }
        finally { allowed.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        await disposing;
        Assert.Equal(1, controlled.Releases);
    }

    [Fact]
    public async Task UnsupportedReceiptEndpointDoesNotChangeLegacyDurableWrites()
    {
        using var cancellation = new CancellationTokenSource();
        var backing = new InMemoryAgentPersistenceStore();
        var controlled = new ControlledStore(backing) { SupportsReceipts = false };
        await using var publisher = new AgentDisplayHistoryPublisher(controlled);
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await publisher.SubscribeAsync("fenced", (_, _) => Task.CompletedTask, cancellation.Token));
        await publisher.StoreAsync(Request("legacy accepted"));
        Assert.Equal(0, controlled.ReceiptWrites);
        Assert.Single(await backing.ReadMessagesAsync(new() { AgentSessionId = "fenced" }, cancellation.Token));
    }

    [Fact]
    public async Task SnapshotAcquisitionAndTailRegistrationAreOneOrderedWriterFence()
    {
        using var cancellation = new CancellationTokenSource();
        var backing = new InMemoryAgentPersistenceStore();
        var opened = Completion();
        var allowReturn = Completion();
        var controlled = new ControlledStore(backing)
        {
            AfterSnapshot = async () =>
            {
                opened.TrySetResult();
                await allowReturn.Task;
            },
        };
        await using var publisher = new AgentDisplayHistoryPublisher(controlled);
        await publisher.StoreAsync(Request("before"));
        var tail = new List<AgentDisplayHistoryCommit>();
        var subscribing = publisher.SubscribeAsync("fenced", (commit, _) =>
        {
            tail.Add(commit);
            return Task.CompletedTask;
        }, cancellation.Token).AsTask();
        await opened.Task;
        var writing = publisher.StoreAsync(Request("after")).AsTask();
        try
        {
            Assert.False(writing.IsCompleted);
            Assert.Single(await backing.ReadMessagesAsync(new() { AgentSessionId = "fenced" }, cancellation.Token));
        }
        finally { allowReturn.TrySetResult(); }
        await using var subscription = await subscribing;
        await writing;
        var page = await subscription.Store.ReadDisplayHistoryAsync(new() { Snapshot = subscription.Snapshot }, cancellation.Token);
        Assert.Equal("before", Assert.Single(page.Messages).Message.Text);
        Assert.Equal("after", Assert.Single(Assert.Single(tail).Messages).Message.Text);
    }

    [Fact]
    public async Task RetiringOneRuntimeSourceDoesNotRetireTheSharedWriterOrOtherSource()
    {
        using var cancellation = new CancellationTokenSource();
        var backing = new InMemoryAgentPersistenceStore();
        await using var publisher = AgentDisplayHistoryPublisher.For(backing);
        Assert.Same(publisher, AgentDisplayHistoryPublisher.For(backing));
        Assert.Same(publisher, AgentDisplayHistoryPublisher.For(publisher));
        var resolved = Task.FromResult<(string?, Exception?)>(("fenced", null));
        await using var first = new AgentChatDisplayHistorySource(publisher, resolved);
        await using var second = new AgentChatDisplayHistorySource(publisher, resolved);
        var firstCalls = 0;
        var secondCalls = 0;
        await using var firstLease = await first.SubscribeAsync((_, _) =>
        {
            firstCalls++;
            return Task.CompletedTask;
        }, cancellation.Token);
        await using var secondLease = await second.SubscribeAsync((_, _) =>
        {
            secondCalls++;
            return Task.CompletedTask;
        }, cancellation.Token);
        await first.DisposeAsync();
        await publisher.StoreAsync(Request("still durable"));
        Assert.Equal(0, firstCalls);
        Assert.Equal(1, secondCalls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstLease.Failure);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await first.SubscribeAsync((_, _) => Task.CompletedTask, cancellation.Token));
        Assert.Single(await backing.ReadMessagesAsync(new() { AgentSessionId = "fenced" }, cancellation.Token));
    }

    [Fact]
    public async Task RetiredSourceDrainsLateSnapshotAcquisitionAndReleasesItsHandle()
    {
        using var cancellation = new CancellationTokenSource();
        var backing = new InMemoryAgentPersistenceStore();
        var entered = Completion();
        var allowed = Completion();
        var controlled = new ControlledStore(backing)
        {
            AfterSnapshot = async () =>
            {
                entered.TrySetResult();
                await allowed.Task;
            },
        };
        await using var publisher = new AgentDisplayHistoryPublisher(controlled);
        await using var source = new AgentChatDisplayHistorySource(publisher,
            Task.FromResult<(string?, Exception?)>(("fenced", null)));
        var subscribing = source.SubscribeAsync((_, _) => Task.CompletedTask, cancellation.Token).AsTask();
        await entered.Task;
        var disposing = source.DisposeAsync().AsTask();
        try { Assert.False(disposing.IsCompleted); }
        finally { allowed.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscribing);
        await disposing;
        Assert.Equal(1, controlled.Releases);
        await publisher.StoreAsync(Request("after view retirement"));
        Assert.Single(await backing.ReadMessagesAsync(new() { AgentSessionId = "fenced" }, cancellation.Token));
    }

    [Fact]
    public async Task SnapshotAndTailUseStoreOccurrencesAndExcludeEachOther()
    {
        using var cancellation = new CancellationTokenSource();
        var backing = new InMemoryAgentPersistenceStore();
        await using var publisher = new AgentDisplayHistoryPublisher(backing);
        await publisher.StoreAsync(Request("same"));
        var tail = new List<AgentDisplayHistoryCommit>();
        await using var subscription = await publisher.SubscribeAsync("fenced", (commit, _) =>
        {
            tail.Add(commit);
            return Task.CompletedTask;
        }, cancellation.Token);
        await publisher.StoreAsync(Request("same"));
        var page = await subscription.Store.ReadDisplayHistoryAsync(
            new() { Snapshot = subscription.Snapshot }, cancellation.Token);
        var live = Assert.Single(Assert.Single(tail).Messages);
        var historical = Assert.Single(page.Messages);
        Assert.Equal("same", historical.Message.Text);
        Assert.Equal("same", live.Message.Text);
        Assert.NotEqual(historical.Position, live.Position);
        Assert.Equal(1, subscription.Snapshot.Count);
        var body = await subscription.Store.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = "fenced",
            Payload = Assert.Single(live.ToolPayloads),
        }, cancellation.Token);
        Assert.NotNull(Assert.IsType<FunctionCallContent>(body).Arguments);
        Assert.Null(Assert.IsType<FunctionCallContent>(live.Message.Contents[1]).Arguments);
        Assert.Equal(2, (await publisher.ReadMessagesAsync(
            new() { AgentSessionId = "fenced" }, cancellation.Token)).Length);
    }

    [Fact]
    public async Task ViewFailureCannotTurnAnAcceptedDurableWriteIntoARetry()
    {
        using var cancellation = new CancellationTokenSource();
        var backing = new InMemoryAgentPersistenceStore();
        await using var publisher = new AgentDisplayHistoryPublisher(backing);
        var failure = new IOException("synthetic presentation failure");
        await using var subscription = await publisher.SubscribeAsync("fenced",
            (_, _) => Task.FromException(failure), cancellation.Token);
        await publisher.StoreAsync(Request("accepted"));
        Assert.Same(failure, await subscription.Failure);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(
            () => subscription.CompleteSnapshotAsync().AsTask()));
        Assert.Single(await backing.ReadMessagesAsync(
            new() { AgentSessionId = "fenced" }, cancellation.Token));
        await publisher.StoreAsync(Request("later"));
        Assert.Equal(2, (await backing.ReadMessagesAsync(
            new() { AgentSessionId = "fenced" }, cancellation.Token)).Length);
    }

    [Fact]
    public async Task ClosingAViewReleasesItsPendingAdmissionWithoutCancellingPersistence()
    {
        using var cancellation = new CancellationTokenSource();
        var backing = new InMemoryAgentPersistenceStore();
        await using var publisher = new AgentDisplayHistoryPublisher(backing);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscription = await publisher.SubscribeAsync("fenced", (_, _) =>
        {
            entered.TrySetResult();
            return pending.Task;
        }, cancellation.Token);
        var storing = publisher.StoreAsync(Request("accepted")).AsTask();
        await entered.Task;
        await subscription.DisposeAsync();
        await storing;
        Assert.Single(await backing.ReadMessagesAsync(
            new() { AgentSessionId = "fenced" }, cancellation.Token));
        pending.TrySetResult();
    }

    private static StoreRequestAgent Request(string text) => new()
    {
        Agent = new() { AgentSessionId = "fenced" },
        NewMessages = [new(ChatRole.Assistant, [
            new TextContent(text),
            new FunctionCallContent("duplicate-call-id", "read",
                new Dictionary<string, object?> { ["original"] = text }),
        ])],
    };

    private static TaskCompletionSource Completion() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal sealed class ControlledStore(InMemoryAgentPersistenceStore backing) :
        IAgentPersistenceStore, IAgentDisplayHistoryStore, IAgentDisplayHistoryWriter
    {
        internal Func<Task>? AfterSnapshot;
        internal Func<int, Task>? BeforePage;
        internal bool SupportsReceipts = true;
        internal bool IgnorePageCancellation;
        internal int ReceiptWrites;
        internal int Releases;
        private int pages;
        public ValueTask<bool> SupportsDisplayHistoryWritesAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(this.SupportsReceipts);
        public async ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(
            ReadMessagesRequest request, CancellationToken cancellationToken = default)
        {
            var snapshot = await backing.OpenDisplayHistoryAsync(request, cancellationToken);
            if (this.AfterSnapshot is { } after) await after();
            return snapshot;
        }
        public ValueTask StoreAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
            => backing.StoreAsync(request, cancellationToken);
        public ValueTask<AgentDisplayHistoryCommit> StoreDisplayHistoryAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.ReceiptWrites);
            return backing.StoreDisplayHistoryAsync(request, cancellationToken);
        }
        public async ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
        {
            var number = Interlocked.Increment(ref this.pages);
            if (this.BeforePage is { } before) await before(number);
            return await backing.ReadDisplayHistoryAsync(request,
                this.IgnorePageCancellation ? CancellationToken.None : cancellationToken);
        }
        public ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request, CancellationToken cancellationToken = default)
            => backing.ReadDisplayToolPayloadAsync(request, cancellationToken);
        public async ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.Releases);
            await backing.ReleaseDisplayHistoryAsync(snapshot, cancellationToken);
        }
        public ValueTask<PersistedAgent?> RestoreAsync(RestoreRequest request, CancellationToken cancellationToken = default)
            => backing.RestoreAsync(request, cancellationToken);
        public ValueTask<ChatMessage[]> ReadMessagesAsync(ReadMessagesRequest request, CancellationToken cancellationToken = default)
            => backing.ReadMessagesAsync(request, cancellationToken);
        public ValueTask AddSubAgentLinkAsync(string parentSessionId, string childSessionId, CancellationToken cancellationToken = default)
            => backing.AddSubAgentLinkAsync(parentSessionId, childSessionId, cancellationToken);
        public ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(string parentSessionId, CancellationToken cancellationToken = default)
            => backing.ReadSubAgentChildIdsAsync(parentSessionId, cancellationToken);
    }
}
