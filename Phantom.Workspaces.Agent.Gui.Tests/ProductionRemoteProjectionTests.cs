using System.Collections.Specialized;
using System.Text.Json;
using System.Threading.Channels;
using AgentSchema;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ProductionRemoteProjectionTests(ITestOutputHelper output)
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemotePromotion_ExplicitProducerOccurrencesAdoptBeforeSourceRetirement(bool prefix)
    {
        var messages = Enumerable.Range(0, 3).Select(index => new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "remote-adoption",
            Contents = [new FunctionCallContent($"call-{index}", "tool",
                new Dictionary<string, object?> { ["argument"] = index })],
        }).ToArray();
        var producer = new AgentRunningItems(new AgentChatRunningItemCollection());
        var source = producer.Create(messages);
        source.AssistantRunId = "remote-adoption";
        var tokens = source.OwnedItems.CaptureTokens();
        var revision = source.OwnedItems.Revision;
        var epoch = new RuntimeEpoch { Value = Guid.NewGuid() };
        var transport = new Transport();
        await using var chat = await AttachAsync(transport, epoch, Snapshot() with
        {
            RunningItems = [JsonSerializer.SerializeToElement(new
            {
                RunId = "run", source.AssistantRunId, Items = messages, Revision = revision, Tokens = tokens,
            }, AIJsonUtilities.DefaultOptions)],
        });
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(chat.History, chat.RunningItems, () => false, sink);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var original = Assert.Single(model.RunningModels).MessageSlots.ToArray();
        var group = original[0].Group!;
        var formats = original.Sum(slot => slot.Model.ToolBindingRenderCount);
        var commands = sink.Commands.Count;
        long sequence = 1;
        async Task Accept(AgentSessionServerEvent frame, long marker)
        {
            var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void UsageChanged(object? sender, EventArgs args)
            {
                if (chat.Usage.TotalInputTokenCount == marker) accepted.TrySetResult();
            }
            chat.UsageChanged += UsageChanged;
            try
            {
                await transport.SendAsync(Encode(++sequence, frame));
                await transport.SendAsync(Encode(++sequence,
                    new UsageChangedEvent { Usage = new Usage { TotalInputTokenCount = marker } }));
                await accepted.Task;
                await model.DrainHistoryAsync();
            }
            finally { chat.UsageChanged -= UsageChanged; }
        }
        if (prefix)
        {
            await Accept(new HistoryAppendedEvent
            {
                Item = JsonSerializer.SerializeToElement(messages[0], AIJsonUtilities.DefaultOptions),
                Promotion = new("run", revision, tokens[0]),
            }, 91);
            Assert.Same(original[0], Assert.Single(model.HistorySlots));
            Assert.Single(model.RunningModels);
        }
        var start = prefix ? 1 : 0;
        await Accept(new StreamingCompletedEvent
        {
            RunId = "run", Item = JsonSerializer.SerializeToElement(messages[start], AIJsonUtilities.DefaultOptions),
            Items = messages.Skip(start).Select(message =>
                JsonSerializer.SerializeToElement(message, AIJsonUtilities.DefaultOptions)).ToArray(),
            Promotions = tokens.Skip(start).Select(token =>
                (RemoteHistoryPromotion?)new("run", revision, token)).ToArray(),
        }, 92);
        Assert.Empty(model.RunningModels);
        Assert.Equal(3, model.HistorySlots.Count);
        for (var index = 0; index < original.Length; index++)
        {
            Assert.Same(original[index], model.HistorySlots[index]);
            Assert.Same(group, model.HistorySlots[index].Group);
            Assert.True(original[index].Model.IsInserted);
        }
        Assert.Equal(formats, original.Sum(slot => slot.Model.ToolBindingRenderCount));
        Assert.Empty(group.PendingToolNames);
        Assert.DoesNotContain(sink.Commands.Skip(commands),
            command => command.Location is null && command.Move is null && command.Path == group.GroupId);
        JsonElement Encode(long next, AgentSessionServerEvent frame)
            => AgentSessionProtocolCodec.SerializeFrame(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(epoch, next, Guid.NewGuid(), frame));
    }

    [AvaloniaTheory(Timeout = 30000)]
    [MemberData(nameof(ProductionMutationShapeTests.Cases), MemberType = typeof(ProductionMutationShapeTests))]
    public async Task RemoteStreaming_AllMutationShapes_RepairOnce(int n, string shape, bool mixed)
    {
        var epoch = new RuntimeEpoch { Value = Guid.NewGuid() };
        var transport = new Transport();
        var before = ProductionMutationShapeTests.Messages(n, mixed);
        var baseline = Snapshot() with
        {
            RunningItems = [JsonSerializer.SerializeToElement(new { RunId = "run", Items = before },
                AIJsonUtilities.DefaultOptions)],
        };
        await using var chat = await AttachAsync(transport, epoch, baseline);
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(chat.History, chat.RunningItems, () => false, sink);
        await model.HistoryLoaded;
        var projection = Assert.Single(model.RunningModels);
        var visits = projection.RemovalRepairVisits;
        var operations = sink.Commands.Count;
        var after = ProductionMutationShapeTests.Change(before, shape, mixed);
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.UsageChanged += (_, _) => { if (chat.Usage.TotalInputTokenCount == 91) barrier.TrySetResult(); };
        await transport.SendAsync(Frame(2, new StreamingUpdatedEvent
        {
            RunId = "run", Update = JsonSerializer.SerializeToElement(after, AIJsonUtilities.DefaultOptions),
        }));
        await transport.SendAsync(Frame(3, new UsageChangedEvent { Usage = new Usage { TotalInputTokenCount = 91 } }));
        await barrier.Task;
        await model.DrainHistoryAsync();
        Assert.Equal(JsonSerializer.Serialize(after, AIJsonUtilities.DefaultOptions),
            JsonSerializer.Serialize(projection.MessageSlots.Select(slot => slot.Model.Source), AIJsonUtilities.DefaultOptions));
        var repaired = projection.RemovalRepairVisits - visits;
        var emitted = sink.Commands.Count - operations;
        var bytes = sink.Commands.Skip(operations).Sum(command => System.Text.Encoding.UTF8.GetByteCount(command.Content ?? ""));
        output.WriteLine($"REMOTE-MUTATION n={n}; shape={shape}; mixed={mixed}; repairs={repaired}; ops={emitted}; bytes={bytes}");
        Assert.InRange(repaired, 0, n * 48L);
        Assert.InRange(emitted, 0, n * 16);
        Assert.InRange(bytes, 0, n * 32768L);
        if (after.Length == 0) Assert.Equal(0, bytes);

        JsonElement Frame(long sequence, AgentSessionServerEvent value)
            => AgentSessionProtocolCodec.SerializeFrame(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(epoch, sequence, Guid.NewGuid(), value));
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteSnapshot_ChangesActiveRunMembership_ReconcilesPromotedHistoryExactlyOnce(bool active)
    {
        var epoch = new RuntimeEpoch { Value = Guid.NewGuid() };
        var transport = new Transport();
        var message = Message("one-promoted-occurrence") with { AssistantRunId = "assistant-run" };
        var root = JsonSerializer.SerializeToElement(new { RunId = "run", Items = new[] { message } },
            AIJsonUtilities.DefaultOptions);
        var baseline = Snapshot() with
        {
            History = [JsonSerializer.SerializeToElement(message, AIJsonUtilities.DefaultOptions)],
            RunningItems = active ? [] : [root],
        };
        await using var chat = await AttachAsync(transport, epoch, baseline);
        using var model = new ChatOutputHtmlModel(chat.History, chat.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await model.HistoryLoaded;
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.UsageChanged += (_, _) => { if (chat.Usage.TotalInputTokenCount == 91) barrier.TrySetResult(); };
        await transport.SendAsync(Encode(2, new SessionSnapshotEvent
        {
            Snapshot = baseline with { RunningItems = active ? [root] : [] },
        }));
        await transport.SendAsync(Encode(3, new UsageChangedEvent { Usage = new Usage { TotalInputTokenCount = 91 } }));
        await barrier.Task;
        await model.DrainHistoryAsync();
        Assert.Equal(!active, Assert.Single(model.HistorySlots).HasDomElement);
        Assert.Equal(active ? 1 : 0, model.RunningModels.Count);
        JsonElement Encode(long sequence, AgentSessionServerEvent value)
            => AgentSessionProtocolCodec.SerializeFrame(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(epoch, sequence, Guid.NewGuid(), value));
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteFrame_LargeRunningUpdateOrCombinedSnapshot_AwaitsCompleteProjectionBatch(bool snapshot)
    {
        var epoch = new RuntimeEpoch { Value = Guid.NewGuid() };
        var transport = new Transport();
        var baseline = Snapshot() with
        {
            History = [JsonSerializer.SerializeToElement(Message("baseline"), AIJsonUtilities.DefaultOptions)],
            RunningItems = [JsonSerializer.SerializeToElement(new { RunId = "run", Items = Array.Empty<AgentChatHistoryItem>() },
                AIJsonUtilities.DefaultOptions)],
        };
        await using var chat = await AttachAsync(transport, epoch, baseline);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel(chat.History, chat.RunningItems, () => false,
            new RecordingChatOutputHtmlSink(), beforeDispatchHistoryChunk: () =>
            {
                entered.TrySetResult();
                release.Wait();
            });
        chat.UsageChanged += (_, _) => { if (chat.Usage.TotalInputTokenCount == 91) barrier.TrySetResult(); };
        NotifyCollectionChangedEventHandler changed = (_, _) => applied.TrySetResult();
        if (snapshot) ((INotifyCollectionChanged)chat.History).CollectionChanged += changed;
        else Assert.Single(chat.RunningItems).Items.CollectionChanged += changed;
        var messages = Enumerable.Range(0, 4097).Select(index => Message($"running-{index}")).ToArray();
        try
        {
            await entered.Task;
            AgentSessionServerEvent value = snapshot
                ? new SessionSnapshotEvent
                {
                    Snapshot = baseline with
                    {
                        History = Enumerable.Range(0, 4097).Select(index =>
                            JsonSerializer.SerializeToElement(Message($"history-{index}"), AIJsonUtilities.DefaultOptions)).ToArray(),
                        RunningItems = [JsonSerializer.SerializeToElement(new { RunId = "run", Items = messages },
                            AIJsonUtilities.DefaultOptions)],
                    },
                }
                : new StreamingUpdatedEvent
                {
                    RunId = "run", Update = JsonSerializer.SerializeToElement(messages, AIJsonUtilities.DefaultOptions),
                };
            await transport.SendAsync(Frame(2, value));
            await applied.Task;
            Assert.False(chat.History.WaitForProjectionCapacityAsync().IsCompleted);
            await transport.SendAsync(Frame(3, new UsageChangedEvent { Usage = new Usage { TotalInputTokenCount = 91 } }));
        }
        finally { release.Set(); }
        await barrier.Task;
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        Assert.Equal(4097, Assert.Single(model.RunningModels).Source!.Items.Count);
        Assert.Equal(snapshot ? 4097 : 1, model.LogicalHistoryCount);
        Assert.Equal(messages.Select(Text), Assert.Single(model.RunningModels).Source!.Items.Select(Text));
        Assert.InRange(model.MaximumUiOperations, 1, ChatOutputHtmlModel.PublicationOperationLimit);

        JsonElement Frame(long sequence, AgentSessionServerEvent value)
            => AgentSessionProtocolCodec.SerializeFrame(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(epoch, sequence, Guid.NewGuid(), value));
    }

    private static AgentChatHistoryItem Message(string text)
        => new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] };
    private static string Text(AgentChatHistoryItem item) => ((TextContent)item.Contents[0]).Text!;
    private static AgentSessionSnapshot Snapshot() => new()
    {
        Information = new AgentInformation
        {
            AgentSessionId = "session", AgentId = "agent", Name = "remote", DisplayName = "Remote",
            Description = "Projection batch regression", AcceptsUserInput = true, CurrentModelId = "echo",
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"remote","model":{"id":"echo","provider":"echo","apiType":"Echo"}}"""),
        },
        Usage = new Usage(), InputQueues = new AgentInputQueuesSnapshot { Revision = 0, Queues = [] },
        History = [], RunningItems = [], Tools = [], Subagents = [], Modals = [],
        IsBusy = false, ContinueInBackground = false, ViewerCount = 1,
    };

    private static async Task<RemoteAgentChat> AttachAsync(Transport transport, RuntimeEpoch epoch,
        AgentSessionSnapshot snapshot)
    {
        var attaching = RemoteAgentChat.AttachAsync(new RemoteAgentChatAttachOptions
        {
            Client = new RemoteAgentSessionClient(transport),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            OpenRequest = new()
            {
                ProtocolVersion = Phantom.Workspaces.Llm.Remote.AgentSessionProtocol.Version, AgentSessionId = "session", ExpectedOwningProfileEntityId = "profile",
                ExpectedOwnershipGeneration = 1, OpenIntent = AgentSessionOpenIntent.Attach,
                AttachmentToken = Guid.NewGuid().ToString("N"), Capabilities = ["queue", "replay"],
            },
        });
        await transport.SendAsync(AgentSessionProtocolCodec.SerializeFrame(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                epoch, 1, Guid.NewGuid(), new SessionSnapshotEvent { Snapshot = snapshot })));
        return await attaching;
    }

    private sealed class Transport : ITransport
    {
        private readonly MessageChannel channel = new();
        public Task<IMessageChannel> ConnectToMessageChannelAsync(JsonElement request, CancellationToken ct = default)
            => Task.FromResult<IMessageChannel>(this.channel);
        public Task<Stream> ConnectToStreamAsync(JsonElement request, CancellationToken ct = default)
            => throw new NotSupportedException();
        public ValueTask SendAsync(JsonElement value) => this.channel.Incoming.Writer.WriteAsync(value);
        public ValueTask DisposeAsync() => this.channel.DisposeAsync();
    }

    private sealed class MessageChannel : IMessageChannel
    {
        internal readonly Channel<JsonElement> Incoming = Channel.CreateUnbounded<JsonElement>();
        private readonly Channel<JsonElement> outgoing = Channel.CreateUnbounded<JsonElement>();
        public ChannelReader<JsonElement> Reader => this.Incoming.Reader;
        public ChannelWriter<JsonElement> Writer => this.outgoing.Writer;
        public ValueTask DisposeAsync()
        {
            this.Incoming.Writer.TryComplete();
            this.outgoing.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
