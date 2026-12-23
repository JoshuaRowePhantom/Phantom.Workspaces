using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Moq;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Services.AgentSessions;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, true)]
    public async Task AuthorizedAttachment_RetainedReaderShowsRecentAndAcceptsInterruptWhileOlderStoreReadIsHeld(
        bool initiallyBounded,
        bool acquireRuntimeHistory,
        bool mutateUnloadedPrefix,
        bool denyCancellation)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var output = TestContext.Current.TestOutputHelper;
        void Observe(string stage) => output?.WriteLine($"Original attachment stage: {stage}.");
        var messages = Enumerable.Range(0, 2301).Select(index => new ChatMessage(ChatRole.Assistant,
            $"ordinary-{index}")).ToArray();
        messages[100].Contents.Add(new FunctionCallContent("call", "synthetic",
            new Dictionary<string, object?> { ["ExactKey"] = new string('x', 8192) }));
        var store = new HeldStore();
        await store.Inner.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "canonical-session" },
            NewMessages = messages,
        }, cancellationToken);
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(store, history);
        await source.InitializeAsync("canonical-session", cancellationToken);
        var restored = await source.ReadRestoreAsync(cancellationToken);
        Assert.NotNull(restored);
        history.AddRange(restored.Select(row => new AgentChatHistoryItem
        {
            Role = row.Message.Role, Contents = row.Message.Contents.ToArray(),
        }).ToArray());
        source.BeginRuntimePublication();
        var manager = new AgentInputQueueManager();
        var queue = new AgentInputQueue();
        manager.RegisterInputQueue(queue);
        using var queues = new LocalAgentInputQueuesAdapter(manager, queue);
        var runtimeChat = new Mock<IAgentChat>();
        runtimeChat.SetupGet(value => value.History).Returns(history);
        runtimeChat.SetupGet(value => value.InputQueues).Returns(queues);
        runtimeChat.SetupGet(value => value.RunningItems).Returns(new AgentChatRunningItemCollection());
        runtimeChat.SetupGet(value => value.SubAgents).Returns(new ReadOnlyObservableCollection<IRunningSubAgent>([]));
        runtimeChat.SetupGet(value => value.Modals).Returns(new ReadOnlyObservableCollection<AgentChatModal>([]));
        runtimeChat.Setup(value => value.GetService(typeof(IAgentChatPresentationSource))).Returns(source);
        runtimeChat.Setup(value => value.InterruptAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        runtimeChat.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        await using var runtime = new RemoteAgentSessionLease(
            "canonical-session", 1, new() { Value = Guid.NewGuid() }, runtimeChat.Object, true,
            () => Snapshot(queues));
        var authorizations = new ConcurrentQueue<AgentSessionAuthorizationRequest>();
        var authorizer = new Mock<IAgentSessionAttachAuthorizer>();
        authorizer.Setup(value => value.AuthorizeAsync(It.IsAny<TransportPeerIdentity>(),
            It.IsAny<AgentSessionAuthorizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns((TransportPeerIdentity _, AgentSessionAuthorizationRequest request, CancellationToken _) =>
            {
                authorizations.Enqueue(request);
                return ValueTask.FromResult(new AgentSessionAuthorizationDecision { IsAllowed = true });
            });
        var registry = new Mock<IRemoteAgentSessionRuntimeRegistry>();
        registry.Setup(value => value.TryGetAsync("canonical-session", 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(runtime);
        var host = new RemoteAgentSessionHost(authorizer.Object, registry.Object, Mock.Of<IAgentSessionRuntimeHostFactory>());
        var inbound = Channel.CreateUnbounded<JsonElement>();
        var outbound = Channel.CreateUnbounded<JsonElement>();
        var commands = new ConcurrentQueue<AgentSessionCommand>();
        var server = CreateChannel(new CommandReader(inbound.Reader, commands), outbound.Writer);
        var clientChannel = CreateChannel(outbound.Reader, inbound.Writer);
        var opened = new TaskCompletionSource<RemoteAgentAttachmentLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var identities = new Mock<ITransportPeerIdentityProvider>();
        identities.Setup(value => value.GetRequiredIdentity(It.IsAny<IMessageChannel>())).Returns(new TransportPeerIdentity
        {
            AuthenticationScheme = "synthetic", StablePeerId = "peer",
            UserEntityId = "11111111-1111-1111-1111-111111111111",
        });
        await using var featureListener = new AgentSessionTransportListener(host, identities.Object);
        var transport = new Mock<ITransport>();
        transport.Setup(value => value.ConnectToMessageChannelAsync(It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .Returns(async (JsonElement request, CancellationToken token) =>
            {
                if (request.GetProperty("type").GetString() == AgentSessionFeatureDiscovery.Route)
                {
                    var featureRequests = Channel.CreateBounded<JsonElement>(2);
                    var featureResponses = Channel.CreateBounded<JsonElement>(2);
                    var handle = await featureListener.OnChannelOpenAsync(request,
                        CreateChannel(featureRequests.Reader, featureResponses.Writer), token);
                    var featureChannel = CreateChannel(featureResponses.Reader, featureRequests.Writer);
                    Mock.Get(featureChannel).Setup(value => value.DisposeAsync()).Returns(async () =>
                    {
                        featureRequests.Writer.TryComplete();
                        if (handle is not null) await handle.DisposeAsync();
                        featureResponses.Writer.TryComplete();
                    });
                    return featureChannel;
                }
                var attachment = await host.OpenAsync(new()
                {
                    Peer = new()
                    {
                        AuthenticationScheme = "synthetic", StablePeerId = "peer",
                        UserEntityId = "11111111-1111-1111-1111-111111111111",
                    },
                    OpenRequest = AgentSessionProtocolCodec.DeserializeOpen(request),
                    Channel = server,
                }, token);
                opened.TrySetResult(attachment);
                return clientChannel;
            });
        transport.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var sink = new FailureObservingSink();
        ChatOutputHtmlModel? initializingModel = null;
        Task? initializingDisplay = null;
        var displayAcquisitionReturned = false;
        void ObserveInitializing(IAgentChat initializing)
        {
            Assert.False(displayAcquisitionReturned);
            Assert.Null(initializingModel);
            var initializingSource = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
                initializing.GetService(typeof(IAgentChatPresentationSource)));
            initializingModel = new([], initializing.RunningItems, () => false, sink);
            initializingDisplay = initializingModel.AttachDisplayHistoryAsync(initializingSource);
        }
        await using var client = new RemoteAgentSessionClient(transport.Object);
        var leakedBodies = new ConcurrentQueue<AgentSessionServerFrame>();
        client.FrameReceived += (_, frame) =>
        {
            if (frame.Type == "command-completed" &&
                frame.Payload.GetRawText().Contains("ExactKey", StringComparison.Ordinal))
                leakedBodies.Enqueue(frame);
        };
        Observe("attach");
        var remote = await RemoteAgentChat.AttachAsync(new()
        {
            Client = client,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            ObserveInitializingChat = initiallyBounded ? ObserveInitializing : null,
            OpenRequest = new()
            {
                ProtocolVersion = AgentSessionProtocol.Version,
                AgentSessionId = "canonical-session",
                ExpectedOwningProfileEntityId = "owner",
                ExpectedOwnershipGeneration = 1,
                OpenIntent = AgentSessionOpenIntent.Attach,
                AttachmentToken = Guid.NewGuid().ToString("N"),
                Capabilities = initiallyBounded ? ["bounded-history", "replay"] : ["replay"],
            },
        }, cancellationToken);
        await using var remoteLifetime = new RemoteLifetime(remote);
        Observe("attachment lease");
        await using var attachment = await opened.Task;
        if (!initiallyBounded)
        {
            Assert.Equal(messages.Length, remote.History.Count);
            Assert.Null(remote.GetService(typeof(IAgentChatPresentationSource)));
            Observe("runtime to bounded display acquisition");
            await remote.EnsureHistoryProjectionAsync(
                boundedHistory: true, cancellationToken, ObserveInitializing);
        }
        displayAcquisitionReturned = true;
        var canonical = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
            remote.GetService(typeof(IAgentChatPresentationSource)));
        if (initiallyBounded) Assert.Empty(remote.History);
        var initial = Assert.Single(runtime.Replay.ReadAfter(new() { Epoch = runtime.Epoch, Sequence = 0 }).Frames,
            frame => frame.Type == "session-snapshot" && frame.Sequence == 1);
        if (initiallyBounded) Assert.DoesNotContain("ordinary-", initial.Payload.GetRawText());
        var expected = messages.Select(message => message.Text).ToList();
        using var model = Assert.IsType<ChatOutputHtmlModel>(initializingModel);
        Assert.NotNull(initializingDisplay);
        Observe("initializing display");
        await initializingDisplay;
        Observe("initial display ready");
        await model.InitialDisplayReady;
        Observe("older store owner entered");
        await store.OlderEntered.Task.WaitAsync(cancellationToken);
        try
        {
            Assert.False(model.DisplayHistoryHydrated.IsCompleted);
            Assert.Equal(0, store.BodyReads);
            Observe("initial independent interrupt");
            await remote.InterruptAsync(cancellationToken);
            runtimeChat.Verify(value => value.InterruptAsync(It.IsAny<CancellationToken>()), Times.Once);
            Assert.False(store.ReleaseOlder.Task.IsCompleted);
            var live = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            remote.TurnCompleted += (_, item) =>
            {
                if (item.Contents.OfType<TextContent>().Any(content => content.Text == "live")) live.TrySetResult();
            };
            history.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("live")] });
            expected.Add("live");
            Observe("live append application");
            await live.Task.WaitAsync(cancellationToken);
            Observe("live append display drain");
            await model.DrainHistoryAsync();
            Assert.False(model.DisplayHistoryHydrated.IsCompleted);
            if (mutateUnloadedPrefix)
            {
                var repaired = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                var repairs = 0;
                NotifyCollectionChangedAction[] actions =
                [
                    NotifyCollectionChangedAction.Replace,
                    NotifyCollectionChangedAction.Add,
                    NotifyCollectionChangedAction.Move,
                    NotifyCollectionChangedAction.Remove,
                ];
                void OnRepaired(object? sender, EventArgs args)
                {
                    Observe($"original information repair {repairs + 1}");
                    if (++repairs == 4) repaired.TrySetResult(Task.CompletedTask);
                }
                void OnDisplayRepair(object? sender, AgentSessionServerFrame frame)
                {
                    if (AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is not
                        DisplayHistoryChangedEvent change) return;
                    Observe($"original addressed repair {repairs + 1}");
                    Assert.Equal(actions[repairs], change.Action);
                    if (++repairs == 4)
                        repaired.TrySetResult(client.ApplicationReceiptObservations!.Last().Receipt);
                }
                if (initiallyBounded)
                {
                    client.FaultObservations = new();
                    client.ApplicationReceiptObservations = new();
                    client.FrameReceived += OnDisplayRepair;
                }
                else remote.InformationChanged += OnRepaired;
                try
                {
                    Observe("replace projection capacity");
                    await history.WaitForProjectionTurnAsync(cancellationToken);
                    using (AgentChatProjectionBatch.Begin())
                        history.Replace(10, new() { Role = ChatRole.Assistant, Contents = [new TextContent("replacement")] });
                    expected[10] = "replacement";
                    Observe("insert projection capacity");
                    await history.WaitForProjectionTurnAsync(cancellationToken);
                    using (AgentChatProjectionBatch.Begin())
                        history.Insert(20, new() { Role = ChatRole.User, Contents = [new TextContent("inserted")] });
                    expected.Insert(20, "inserted");
                    Observe("move projection capacity");
                    await history.WaitForProjectionTurnAsync(cancellationToken);
                    using (AgentChatProjectionBatch.Begin()) history.Move(20, 30);
                    var moved = expected[20];
                    expected.RemoveAt(20);
                    expected.Insert(30, moved);
                    Observe("remove projection capacity");
                    await history.WaitForProjectionTurnAsync(cancellationToken);
                    using (AgentChatProjectionBatch.Begin()) history.RemoveAt(5);
                    expected.RemoveAt(5);
                    var failureTask = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(canonical).Failure;
                    Observe("four original repairs or subscription failure");
                    if (await Task.WhenAny(repaired.Task, failureTask) == failureTask)
                        throw await failureTask;
                    Observe("original repair application receipt");
                    await (await repaired.Task.WaitAsync(cancellationToken)).WaitAsync(cancellationToken);
                    Observe("repaired display drain");
                    await model.DrainHistoryAsync();
                    Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                }
                finally
                {
                    client.FrameReceived -= OnDisplayRepair;
                    remote.InformationChanged -= OnRepaired;
                }
            }
        }
        finally
        {
            Observe("release older store owner");
            store.ReleaseOlder.TrySetResult();
        }
        Observe("full display hydration");
        await model.DisplayHistoryHydrated;
        Observe("complete canonical capture");
        var complete = await model.CaptureCanonicalDisplayHistoryAsync();
        Assert.Equal(expected,
            complete.Select(item => string.Concat(item.Contents.OfType<TextContent>().Select(content => content.Text))));
        Assert.Equal(0, store.BodyReads);
        Assert.Contains(authorizations, request => request.Operation == AgentSessionAuthorizationOperation.Interrupt);
        Assert.True(authorizations.Count(request => request.Operation == AgentSessionAuthorizationOperation.Send) > 1);
        var subscription = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(canonical);
        Observe("original tool metadata read");
        var projected = await subscription.ReadDisplayHistoryAsync(new()
        {
            Snapshot = subscription.Snapshot,
            Before = restored[101].Position,
            MaximumMessages = 1,
        }, cancellationToken);
        var payload = Assert.Single(Assert.Single(projected.Messages).ToolPayloads);
        Observe("original full tool body read");
        var body = await subscription.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = "canonical-session", Payload = payload,
        }, cancellationToken);
        Assert.Equal(JsonSerializer.Serialize<AIContent>(messages[100].Contents[1], AIJsonUtilities.DefaultOptions),
            JsonSerializer.Serialize(body, AIJsonUtilities.DefaultOptions));
        Assert.Equal(1, store.BodyReads);
        if (initiallyBounded)
            Assert.DoesNotContain(runtime.Replay.ReadAfter(new() { Epoch = runtime.Epoch, Sequence = 0 }).Frames,
                frame => frame.Payload.GetRawText().Contains("ExactKey", StringComparison.Ordinal));
        if (acquireRuntimeHistory)
        {
            Observe("bounded to runtime history acquisition");
            await remote.EnsureHistoryProjectionAsync(boundedHistory: false, cancellationToken);
            Assert.Equal(expected,
                remote.History.Select(item => string.Concat(item.Contents.OfType<TextContent>().Select(content => content.Text))));
            Assert.Same(canonical, remote.GetService(typeof(IAgentChatPresentationSource)));
            Assert.Equal(JsonSerializer.Serialize<AIContent>(messages[100].Contents[1], AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(remote.History[100].Contents[1], AIJsonUtilities.DefaultOptions));
        }
        foreach (var bodyRead in new[] { false, true })
        {
            var held = store.HoldRead(bodyRead);
            using var readCancellation = new CancellationTokenSource();
            Task read = bodyRead
                ? subscription.ReadDisplayToolPayloadAsync(new()
                {
                    AgentSessionId = "canonical-session", Payload = payload,
                }, readCancellation.Token).AsTask()
                : subscription.ReadDisplayHistoryAsync(new()
                {
                    Snapshot = subscription.Snapshot, MaximumMessages = 1,
                }, readCancellation.Token).AsTask();
            Observe($"held ordinary read entered body={bodyRead}");
            await held.Entered.Task.WaitAsync(cancellationToken);
            readCancellation.Cancel();
            try
            {
                Observe($"original read cancellation body={bodyRead}");
                await held.Cancelled.Task.WaitAsync(cancellationToken);
                Assert.False(read.IsCompleted);
                Observe($"independent interrupt during held cleanup body={bodyRead}");
                await remote.InterruptAsync(cancellationToken);
                Observe($"independent read during held cleanup body={bodyRead}");
                var independent = await subscription.ReadDisplayHistoryAsync(new()
                {
                    Snapshot = subscription.Snapshot, MaximumMessages = 1,
                }, cancellationToken);
                Assert.Single(independent.Messages);
                Assert.False(read.IsCompleted);
                Assert.False(runtime.IsFenced);
            }
            finally { held.ReleaseCleanup.TrySetResult(); }
            Observe($"actual ordinary read cleanup body={bodyRead}");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            Assert.True(held.Completed.Task.IsCompletedSuccessfully);
        }
        runtime.BeforeDisplayPublication = () => throw new IOException("Synthetic private publication detail.");
        Observe("intentional publication failure projection capacity");
        await history.WaitForProjectionTurnAsync(cancellationToken);
        using (AgentChatProjectionBatch.Begin())
            history.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("unpublished")] });
        Observe("intentional publication failure receipt");
        var failure = await subscription.Failure.WaitAsync(cancellationToken);
        Assert.IsType<RemoteAgentProtocolException>(failure);
        Assert.Contains(nameof(IOException), failure.Message);
        Assert.DoesNotContain("private publication detail", failure.Message);
        Observe("original native failure display receipt");
        await sink.FailureDisplayed.Task.WaitAsync(cancellationToken);
        Assert.False(runtime.IsFenced);
        Assert.Empty(leakedBodies);
        var retiringRead = store.HoldRead(body: true);
        var pendingBody = subscription.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = "canonical-session", Payload = payload,
        }, cancellationToken).AsTask();
        Observe("retiring original body read entered");
        await retiringRead.Entered.Task.WaitAsync(cancellationToken);
        if (denyCancellation)
            authorizer.Setup(value => value.AuthorizeAsync(It.IsAny<TransportPeerIdentity>(),
                It.IsAny<AgentSessionAuthorizationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AgentSessionAuthorizationDecision { IsAllowed = false });
        var retirement = initiallyBounded
            ? subscription.DisposeAsync().AsTask()
            : remote.DisposeAsync().AsTask();
        Observe("original subscription or outer remote retirement started");
        if (denyCancellation)
        {
            try
            {
                Observe("original denied retirement failure");
                var retirementFailure = await Assert.ThrowsAsync<AggregateException>(() => retirement);
                remoteLifetime.ExpectDrainFailure = true;
                Assert.Contains(retirementFailure.Flatten().InnerExceptions,
                    error => error is RemoteAgentSessionException);
                await Assert.ThrowsAsync<RemoteDisplayReadCleanupException>(() => pendingBody);
                Assert.False(retiringRead.Cancelled.Task.IsCompleted);
                Assert.False(runtime.IsFenced);
                var original = commands.OfType<DisplayHistoryCommand>()
                    .Last(command => command.Operation == DisplayHistoryOperation.Tool);
                var lateReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnLateReply(object? sender, AgentSessionServerFrame frame)
                {
                    if (frame.CorrelationId == original.CorrelationId && frame.Type == "projection-checkpoint")
                        lateReply.TrySetResult();
                }
                client.FrameReceived += OnLateReply;
                try
                {
                    retiringRead.ReleaseRead.TrySetResult();
                    await lateReply.Task.WaitAsync(cancellationToken);
                    Assert.Empty(leakedBodies);
                }
                finally { client.FrameReceived -= OnLateReply; }
            }
            finally
            {
                retiringRead.ReleaseCleanup.TrySetResult();
                await attachment.DisposeAsync();
            }
            Assert.True(retiringRead.Completed.Task.IsCompletedSuccessfully);
            return;
        }
        try
        {
            Observe("original retiring body cancellation receipt");
            await retiringRead.Cancelled.Task.WaitAsync(cancellationToken);
            Assert.False(retirement.IsCompleted);
            Assert.False(pendingBody.IsCompleted);
            Observe("independent client interrupt during retirement");
            await client.InterruptAsync(Guid.NewGuid(), cancellationToken);
            Assert.False(runtime.IsFenced);
        }
        finally { retiringRead.ReleaseCleanup.TrySetResult(); }
        Observe("original retiring body cleanup");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingBody);
        Observe("original outer retirement join");
        await retirement;
        Observe("original attachment assertions complete");
        Assert.True(retiringRead.Completed.Task.IsCompletedSuccessfully);
    }

    private sealed class RemoteLifetime(RemoteAgentChat chat) : IAsyncDisposable
    {
        internal bool ExpectDrainFailure { get; set; }
        public async ValueTask DisposeAsync()
        {
            if (this.ExpectDrainFailure)
                await Assert.ThrowsAsync<AggregateException>(() => chat.DisposeAsync().AsTask());
            else await chat.DisposeAsync();
        }
    }

    private sealed class CommandReader(
        ChannelReader<JsonElement> inner,
        ConcurrentQueue<AgentSessionCommand> commands) : ChannelReader<JsonElement>
    {
        public override Task Completion => inner.Completion;
        public override bool TryRead(out JsonElement item)
        {
            if (!inner.TryRead(out item)) return false;
            commands.Enqueue(AgentSessionProtocolCodec.DeserializeCommand(item));
            return true;
        }
        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
            => inner.WaitToReadAsync(cancellationToken);
    }

    private static AgentSessionSnapshot Snapshot(IAgentInputQueues queues) => new()
    {
        Information = new()
        {
            AgentSessionId = "canonical-session", AgentId = "agent", Name = "agent", DisplayName = "Agent",
            Description = "Synthetic canonical attachment", AcceptsUserInput = true,
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"agent","model":{"id":"echo","provider":"echo","apiType":"Echo"}}"""),
        },
        Usage = new(), InputQueues = queues.Snapshot, IsBusy = false, History = [], RunningItems = [],
        Tools = [], Subagents = [], Modals = [], ContinueInBackground = true, ViewerCount = 0,
    };

    private static IMessageChannel CreateChannel(ChannelReader<JsonElement> reader, ChannelWriter<JsonElement> writer)
    {
        var channel = new Mock<IMessageChannel>();
        channel.SetupGet(value => value.Reader).Returns(reader);
        channel.SetupGet(value => value.Writer).Returns(writer);
        channel.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return channel.Object;
    }

    private sealed class FailureObservingSink : IChatOutputHtmlSink
    {
        private readonly RecordingChatOutputHtmlSink inner = new();
        internal TaskCompletionSource FailureDisplayed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            this.inner.UpdateContent(path, location, content);
            if (path == "history-loading-state" && content.Contains("role=\"alert\"", StringComparison.Ordinal))
                this.FailureDisplayed.TrySetResult();
        }
        public void RemoveContent(string path) => this.inner.RemoveContent(path);
        public void ScrollToBottom() => this.inner.ScrollToBottom();
        public void PatchToolContent(ChatOutputToolContentPatch patch) => this.inner.PatchToolContent(patch);
        public void MoveContent(ChatOutputContentMove move) => this.inner.MoveContent(move);
    }

    private sealed class HeldStore : IAgentDisplayHistoryPrefixStore
    {
        internal InMemoryAgentPersistenceStore Inner { get; } = new();
        internal TaskCompletionSource OlderEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseOlder { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int BodyReads;
        private int pageReads;
        private ReadHold? heldPage;
        private ReadHold? heldBody;
        internal ReadHold HoldRead(bool body)
        {
            var hold = new ReadHold();
            Assert.Null(body
                ? Interlocked.CompareExchange(ref this.heldBody, hold, null)
                : Interlocked.CompareExchange(ref this.heldPage, hold, null));
            return hold;
        }
        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(ReadMessagesRequest request,
            CancellationToken cancellationToken = default) => this.Inner.OpenDisplayHistoryAsync(request, cancellationToken);
        public ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot,
            CancellationToken cancellationToken = default) => this.Inner.ReleaseDisplayHistoryAsync(snapshot, cancellationToken);
        public ValueTask<AgentDisplayRestoreMessage[]> ReadDisplayRestoreAsync(AgentDisplayHistorySnapshot snapshot,
            CancellationToken cancellationToken = default) => this.Inner.ReadDisplayRestoreAsync(snapshot, cancellationToken);
        public async ValueTask<AgentDisplayHistoryPage> ReadDisplayOccurrencesAsync(AgentDisplayHistorySnapshot snapshot,
            IReadOnlyList<AgentDisplayHistoryPosition> positions, CancellationToken cancellationToken = default)
        {
            await this.HoldOlderAsync(cancellationToken);
            if (Interlocked.Exchange(ref this.heldPage, null) is { } held)
                await held.ReadAsync(cancellationToken);
            return await this.Inner.ReadDisplayOccurrencesAsync(snapshot, positions, cancellationToken);
        }
        public async ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request,
            CancellationToken cancellationToken = default)
        {
            await this.HoldOlderAsync(cancellationToken);
            if (Interlocked.Exchange(ref this.heldPage, null) is { } held)
                await held.ReadAsync(cancellationToken);
            return await this.Inner.ReadDisplayHistoryAsync(request, cancellationToken);
        }
        private async Task HoldOlderAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref this.pageReads) > 1)
            {
                this.OlderEntered.TrySetResult();
                await this.ReleaseOlder.Task.WaitAsync(cancellationToken);
            }
        }
        public async ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.BodyReads);
            if (Interlocked.Exchange(ref this.heldBody, null) is { } held)
                await held.ReadAsync(cancellationToken);
            return await this.Inner.ReadDisplayToolPayloadAsync(request, cancellationToken);
        }
    }

    private sealed class ReadHold
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseCleanup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal async Task ReadAsync(CancellationToken cancellationToken)
        {
            this.Entered.TrySetResult();
            try { await this.ReleaseRead.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                this.Cancelled.TrySetResult();
                await this.ReleaseCleanup.Task;
                throw;
            }
            finally { this.Completed.TrySetResult(); }
        }
    }
}
