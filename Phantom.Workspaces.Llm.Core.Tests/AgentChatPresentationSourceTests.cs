using Microsoft.Extensions.AI;
using System.Text.Json;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class AgentChatPresentationSourceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiredPageAdmission_PreservesSourceCancellationInsteadOfDisposedErrors(bool closeSource)
    {
        var store = new ControlledDisplayStore();
        await using var source = new AgentChatPresentationSource(store, new());
        await source.InitializeAsync("retired-page-admission", CancellationToken.None);
        var subscription = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        var lifetime = subscription.LifetimeToken;
        if (closeSource) await source.DisposeAsync();
        else await subscription.DisposeAsync();
        var read = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await subscription.ReadDisplayHistoryAsync(new() { Snapshot = subscription.Snapshot }, lifetime));
        Assert.Equal(lifetime, read.CancellationToken);
        Assert.True(read.CancellationToken.IsCancellationRequested);
        var open = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await subscription.OpenDisplayHistoryAsync(new() { AgentSessionId = subscription.Snapshot.AgentSessionId }, lifetime));
        Assert.Equal(lifetime, open.CancellationToken);
        Assert.Equal(lifetime, subscription.LifetimeToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PageRetirement_NormalizesOnlyItsOwnLinkedCancellationAndDrainsTheActualRead(bool foreignCancellation)
    {
        using var foreign = new CancellationTokenSource();
        foreign.Cancel();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ControlledDisplayStore
        {
            BeforePage = async token =>
            {
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await release.Task;
                if (foreignCancellation)
                {
                    throw new OperationCanceledException(foreign.Token);
                }
                token.ThrowIfCancellationRequested();
            },
        };
        await using var source = new AgentChatPresentationSource(store, new());
        await source.InitializeAsync("page-retirement", CancellationToken.None);
        var subscription = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        var lifetime = subscription.LifetimeToken;
        var read = subscription.ReadDisplayHistoryAsync(new() { Snapshot = subscription.Snapshot }).AsTask();
        try
        {
            await entered.Task;
            var retiring = subscription.DisposeAsync().AsTask();
            await cancelled.Task;
            Assert.False(retiring.IsCompleted);
            release.TrySetResult();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            Assert.Equal(foreignCancellation ? foreign.Token : lifetime, error.CancellationToken);
            await retiring;
            Assert.Equal(2, store.Releases);
        }
        finally
        {
            release.TrySetResult();
            await subscription.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalFirstCapture_RepeatedImmutableInputDoesNotReferenceAnUnpublishedPart(bool multipleRows)
    {
        var store = new InMemoryAgentPersistenceStore();
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(store, history);
        await source.InitializeAsync("repeated-immutable", CancellationToken.None);
        source.BeginRuntimePublication();
        var publications = new List<AgentChatPresentationSource.Append>();
        await using var subscription = await source.SubscribeAsync(publications.Add, CancellationToken.None);
        var content = new FunctionResultContent("shared", new string('r', 65536));
        var item = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [content] };
        history.AddRange(multipleRows ? [item, item] : [item with { Contents = [content, content] }]);
        await Assert.Single(publications).Durability!;
        Assert.Equal(0, store.CanonicalReferencedContentParts);
        var head = Assert.IsType<AgentCanonicalHistoryHead>(await store.ReadCanonicalHeadAsync("repeated-immutable"));
        var frozen = await store.OpenCanonicalSnapshotAsync(head.SessionId, head.Cursor);
        var page = await store.ReadCanonicalPageAsync(new() { Snapshot = frozen });
        Assert.Equal(2, page.Messages.Sum(row => row.Message.Contents.Count));
        foreach (var row in page.Messages)
            foreach (var reference in row.ToolPayloads)
                Assert.Equal(new string('r', 65536), Assert.IsType<JsonElement>(
                    Assert.IsType<FunctionResultContent>(await store.ReadCanonicalToolAsync(
                        head.SessionId, head.Cursor.StreamId, reference)).Result).GetString());
        history.Replace(0, history[0] with { Contents = history[0].Contents.ToArray() });
        await publications[^1].Durability!;
        Assert.Equal(multipleRows ? 1 : 2, store.CanonicalReferencedContentParts);
        var currentHead = Assert.IsType<AgentCanonicalHistoryHead>(await store.ReadCanonicalHeadAsync(head.SessionId));
        var current = await store.ReadCanonicalPageAsync(new()
            { Snapshot = await store.OpenCanonicalSnapshotAsync(head.SessionId, currentHead.Cursor) });
        foreach (var row in current.Messages)
            foreach (var reference in row.ToolPayloads)
                Assert.Equal(new string('r', 65536), Assert.IsType<JsonElement>(
                    Assert.IsType<FunctionResultContent>(await store.ReadCanonicalToolAsync(
                        head.SessionId, head.Cursor.StreamId, reference)).Result).GetString());
        Assert.Equal(JsonSerializer.Serialize(page),
            JsonSerializer.Serialize(await store.ReadCanonicalPageAsync(new() { Snapshot = frozen })));
    }

    private sealed class ProjectionMetadata
    {
        public string Value => throw new InvalidOperationException("Projection must not run a JSON property getter.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveProjection_CapturesDetachedMetadataWithoutSerializingOrMutatingCompleteSource(bool prepared)
    {
        var arguments = new Dictionary<string, object?> { ["complete"] = new string('a', 131072) };
        var properties = new AdditionalPropertiesDictionary { ["opaque"] = new ProjectionMetadata() };
        var call = new FunctionCallContent("complete-call", "synthetic", arguments) { AdditionalProperties = properties };
        var result = new FunctionResultContent(call.CallId, new string('r', 131072));
        var item = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [call, result] };
        var position = new AgentDisplayHistoryPosition { Sequence = 3, Occurrence = "exact-occurrence" };
        var projection = AgentDisplayHistorySerialization.CreateProjection(
            new ChatMessage(item.Role, item.Contents.ToList()), position) with { Revision = 7 };
        projection = projection with
        {
            ToolPayloads = projection.ToolPayloads.Select(reference => reference with { Revision = 7 }).ToArray(),
        };
        var row = new AgentChatPresentationSource.Row(position, item, null, 7, prepared ? projection : null);

        var captured = AgentChatPresentationSource.Subscription.Project(row);
        Assert.Equal(position, captured.Position);
        Assert.Equal(7, captured.Revision);
        Assert.Null(Assert.IsType<FunctionCallContent>(captured.Message.Contents[0]).Arguments);
        Assert.Null(Assert.IsType<FunctionResultContent>(captured.Message.Contents[1]).Result);
        Assert.Equal([0, 1], captured.ToolPayloads.Select(reference => reference.ContentIndex));
        Assert.All(captured.ToolPayloads, reference =>
        {
            Assert.Equal(position.Occurrence, reference.Occurrence);
            Assert.Equal(7, reference.Revision);
        });
        AgentDisplayHistorySerialization.MarkLazyPayloads(captured);
        Assert.All(captured.Message.Contents,
            content => Assert.NotNull(AgentDisplayHistorySerialization.LazyPayloadReference(content)));
        Assert.Same(arguments, call.Arguments);
        Assert.Equal(new string('a', 131072), arguments["complete"]);
        Assert.Equal(new string('r', 131072), result.Result);
        Assert.Same(properties, call.AdditionalProperties);
        Assert.Single(properties);
        Assert.All(item.Contents,
            content => Assert.Null(AgentDisplayHistorySerialization.LazyPayloadReference(content)));
        Assert.All(projection.Message.Contents,
            content => Assert.Null(AgentDisplayHistorySerialization.LazyPayloadReference(content)));
    }

    [Fact]
    public async Task SubscriptionFence_CapturesTheSameRootBeforeAnyFollowingLivePublication()
    {
        using var lifetime = new CancellationTokenSource();
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), history);
        await source.InitializeAsync("attachment-fence", lifetime.Token);
        source.BeginRuntimePublication();
        history.Add(new() { Role = ChatRole.User, Contents = [new TextContent("before")] });
        var ordering = new List<string>();
        await using var subscription = await source.SubscribeAsync(
            _ => ordering.Add("live"),
            lifetime.Token,
            capture: captured =>
            {
                ordering.Add("snapshot");
                Assert.Equal(1, captured.Snapshot.Count);
            });
        history.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("after")] });
        Assert.Equal(["snapshot", "live"], ordering);
        var page = await subscription.ReadDisplayHistoryAsync(new() { Snapshot = subscription.Snapshot },
            lifetime.Token);
        Assert.Equal("before", Assert.Single(page.Messages).Message.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveCapacity_PreservesTheAttachedProjectionFailure(bool synchronous)
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), history);
        await source.InitializeAsync("capacity-failure", CancellationToken.None);
        var error = new IOException("Synthetic projection failure.");
        await using var view = await source.SubscribeAsync(_ => { }, CancellationToken.None,
            () => synchronous ? throw error : Task.FromException(error));
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(history.WaitForProjectionCapacityAsync));
    }

    [Fact]
    public async Task LiveCapacity_SourceRetirementReleasesItsWaitWithoutSettlingRuntimeOrViewWork()
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), history);
        await source.InitializeAsync("source-retirement", CancellationToken.None);
        var work = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var view = await source.SubscribeAsync(_ => { }, CancellationToken.None, () => work.Task);
        var captured = history.WaitForProjectionCapacityAsync();
        Assert.False(captured.IsCompleted);
        await source.DisposeAsync();
        await captured;
        Assert.False(work.Task.IsCompleted);
        await history.WaitForProjectionCapacityAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveCapacity_AllAttachedViewsParticipateAndRetiringAViewReleasesItsCapturedWait(bool cancelView)
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), history);
        await source.InitializeAsync("capacity", CancellationToken.None);
        source.BeginRuntimePublication();
        var firstCapacity = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCapacity = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCalls = 0;
        var secondCalls = 0;
        using var viewCancellation = new CancellationTokenSource();
        await using var first = await source.SubscribeAsync(_ => { }, CancellationToken.None, () =>
        {
            firstCalls++;
            return firstCapacity.Task;
        });
        var second = await source.SubscribeAsync(_ => { }, viewCancellation.Token, () =>
        {
            secondCalls++;
            return secondCapacity.Task;
        });
        var captured = history.WaitForProjectionCapacityAsync();
        Assert.False(captured.IsCompleted);
        Assert.Equal(1, firstCalls);
        Assert.Equal(1, secondCalls);
        if (cancelView) await viewCancellation.CancelAsync();
        else await second.DisposeAsync();
        Assert.False(captured.IsCompleted);
        firstCapacity.SetResult();
        await captured;
        Assert.False(secondCapacity.Task.IsCompleted);
        await history.WaitForProjectionCapacityAsync();
        Assert.Equal(2, firstCalls);
        Assert.Equal(1, secondCalls);
        await second.DisposeAsync();
        await first.DisposeAsync();
        await history.WaitForProjectionCapacityAsync();
        Assert.Equal(2, firstCalls);
    }

    [Fact]
    public async Task Disposal_CancelsAndDrainsAddressedBodyReadBeforeReleasingItsPrefixLease()
    {
        var store = new ControlledDisplayStore();
        await store.Inner.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "drain" },
            NewMessages = [new(ChatRole.Assistant, [new FunctionCallContent("call", "synthetic",
                new Dictionary<string, object?> { ["complete"] = new string('x', 8192) })])],
        });
        await using var source = new AgentChatPresentationSource(store, new());
        await source.InitializeAsync("drain", CancellationToken.None);
        var view = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        var page = await view.ReadDisplayHistoryAsync(new() { Snapshot = view.Snapshot });
        var read = view.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = "drain", Payload = Assert.Single(Assert.Single(page.Messages).ToolPayloads),
        }).AsTask();
        await store.BodyEntered.Task;
        var first = view.DisposeAsync().AsTask();
        await store.BodyCancelled.Task;
        var second = view.DisposeAsync().AsTask();
        var sourceDisposal = source.DisposeAsync().AsTask();
        Assert.Same(first, second);
        Assert.False(first.IsCompleted);
        Assert.False(sourceDisposal.IsCompleted);
        Assert.Same(sourceDisposal, source.DisposeAsync().AsTask());
        Assert.Equal(1, store.Releases);
        store.ReleaseBody.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        await Task.WhenAll(first, second, sourceDisposal);
        Assert.Equal(2, store.Releases);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            view.ReadDisplayHistoryAsync(new() { Snapshot = view.Snapshot }).AsTask());
    }

    [Fact]
    public async Task PageCancellation_DetachesFromSharedOpenWhileRootRetirementDrainsItsLateHandle()
    {
        var store = new ControlledDisplayStore { HoldViewOpen = true };
        await store.Inner.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "held-open" },
            NewMessages = [new(ChatRole.User, "complete ordinary message")],
        });
        await using var source = new AgentChatPresentationSource(store, new());
        await source.InitializeAsync("held-open", CancellationToken.None);
        await using var view = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var read = view.ReadDisplayHistoryAsync(new() { Snapshot = view.Snapshot },
            cancellation.Token).AsTask();
        await store.PrefixOpenEntered.Task;
        Task? retirement = null;
        try
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            Assert.False(store.ReleasePrefixOpen.Task.IsCompleted);
            retirement = view.DisposeAsync().AsTask();
            Assert.False(retirement.IsCompleted);
            Assert.Equal(1, store.Releases);
        }
        finally
        {
            store.ReleasePrefixOpen.TrySetResult();
        }
        Assert.NotNull(retirement);
        await retirement;
        Assert.Equal(2, store.Releases);
    }

    [Fact]
    public async Task BootstrapDisplayFailure_IsExplicitWithoutAbortingRuntimePublication()
    {
        var store = new ControlledDisplayStore { FailOpen = true };
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(store, history);
        await source.InitializeAsync("failure", CancellationToken.None);
        source.BeginRuntimePublication();
        history.Add(new() { Role = ChatRole.User, Contents = [new TextContent("runtime still accepts input")] });
        await Assert.ThrowsAsync<IOException>(() => source.SubscribeAsync(_ => { }, CancellationToken.None));
        Assert.Single(history);
    }

    private sealed class ControlledDisplayStore : IAgentDisplayHistoryStore
    {
        internal InMemoryAgentPersistenceStore Inner { get; } = new();
        internal bool FailOpen { get; init; }
        internal bool HoldViewOpen { get; init; }
        internal Func<CancellationToken, Task>? BeforePage { get; init; }
        internal int Releases;
        private int opens;
        internal TaskCompletionSource PrefixOpenEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleasePrefixOpen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource BodyEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource BodyCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseBody { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(ReadMessagesRequest request,
            CancellationToken token = default)
        {
            if (this.FailOpen) throw new IOException("Synthetic display open failure.");
            var snapshot = await this.Inner.OpenDisplayHistoryAsync(request, token);
            if (Interlocked.Increment(ref this.opens) > 1 && this.HoldViewOpen)
            {
                this.PrefixOpenEntered.TrySetResult();
                await this.ReleasePrefixOpen.Task;
            }
            return snapshot;
        }
        public async ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request,
            CancellationToken token = default)
        {
            if (this.BeforePage is { } before) await before(token);
            return await this.Inner.ReadDisplayHistoryAsync(request, token);
        }
        public async ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request,
            CancellationToken token = default)
        {
            using var registration = token.Register(() => this.BodyCancelled.TrySetResult());
            this.BodyEntered.TrySetResult();
            await this.ReleaseBody.Task;
            return await this.Inner.ReadDisplayToolPayloadAsync(request, token);
        }
        public ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot, CancellationToken token = default)
        {
            Interlocked.Increment(ref this.Releases);
            return this.Inner.ReleaseDisplayHistoryAsync(snapshot, token);
        }
    }

    [Fact]
    public async Task ReopeningActiveRuntime_UsesItsOriginalStoreFenceAndExplicitCanonicalOccurrences()
    {
        using var cancellation = new CancellationTokenSource();
        var store = new InMemoryAgentPersistenceStore();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "canonical" },
            NewMessages = [new(ChatRole.User, "equal"), new(ChatRole.User, "equal")],
        });
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(store, history);
        await source.InitializeAsync("canonical", cancellation.Token);
        await source.ReadRestoreAsync(cancellation.Token);
        history.AddRange([
            new() { Role = ChatRole.User, Contents = [new TextContent("equal")] },
            new() { Role = ChatRole.User, Contents = [new TextContent("equal")] },
        ]);
        source.BeginRuntimePublication();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "canonical" },
            NewMessages = [new(ChatRole.Assistant, "SDK coalesced shape, not presentation identity")],
        });
        history.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("before steering")] });
        history.Add(new() { Role = ChatRole.User, Contents = [new TextContent("equal")] });
        history.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("after steering")] });
        var live = new List<AgentChatPresentationSource.Row>();
        await using var view = await source.SubscribeAsync(append => live.AddRange(append.Rows),
            cancellation.Token);
        var messages = new List<AgentDisplayHistoryMessage>();
        AgentDisplayHistoryPosition? before = null;
        do
        {
            var page = await view.ReadDisplayHistoryAsync(new()
            {
                Snapshot = view.Snapshot, Before = before, MaximumMessages = 2,
            });
            messages.InsertRange(0, page.Messages);
            before = page.Continuation;
        } while (before is not null);
        Assert.Equal(5, view.Snapshot.Count);
        Assert.Equal(["equal", "equal", "before steering", "equal", "after steering"],
            messages.Select(row => row.Message.Text));
        Assert.Equal(5, messages.Select(row => row.Position.Occurrence).Distinct().Count());
        history.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("new tail")] });
        Assert.Equal("new tail", Assert.IsType<TextContent>(Assert.Single(live).Item.Contents[0]).Text);
        Assert.Equal(3, (await store.ReadMessagesAsync(new() { AgentSessionId = "canonical" })).Length);
    }

    [Fact]
    public async Task ReopenedPrefix_ExcludesLaterDurableWritesWithoutRetainingTheOldSnapshotLease()
    {
        var store = new InMemoryAgentPersistenceStore();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "prefix" },
            NewMessages = [new(ChatRole.User, "original")],
        });
        var fence = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = "prefix" });
        await store.ReleaseDisplayHistoryAsync(fence);
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "prefix" },
            NewMessages = [new(ChatRole.User, "later")],
        });
        var reopened = await store.OpenDisplayHistoryAsync(new()
        {
            AgentSessionId = "prefix", DisplayHistoryFence = fence,
        });
        try
        {
            Assert.Equal(1, reopened.Count);
            Assert.Equal(fence.LastPosition, reopened.LastPosition);
            var page = await store.ReadDisplayHistoryAsync(new() { Snapshot = reopened });
            Assert.Equal("original", Assert.Single(page.Messages).Message.Text);
            Assert.Null(page.Continuation);
        }
        finally { await store.ReleaseDisplayHistoryAsync(reopened); }
    }
}
