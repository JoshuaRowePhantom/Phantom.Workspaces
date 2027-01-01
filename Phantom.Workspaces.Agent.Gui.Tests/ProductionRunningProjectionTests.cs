using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using AgentSchema;
using System.Text;
using System.Text.Json;
using System.Collections.Specialized;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ProductionRunningProjectionTests(ITestOutputHelper output)
{
    [AvaloniaTheory]
    [InlineData(65536)]
    [InlineData(131072)]
    public async Task BoundedPromotion_CapturesImmutableBodyHandlesWithoutRecapturingColdBodies(int size)
    {
        const int count = 64;
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = Guid.NewGuid().ToString("N"),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"metadata-promotion","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
        });
        await chat.HistoryPopulated;
        var running = chat.CreateRunningItem([new()
        {
            Role = ChatRole.Assistant,
            Contents = Enumerable.Range(0, count).SelectMany(index => new AIContent[]
            {
                new FunctionCallContent($"cold-{index}", "tool",
                    new Dictionary<string, object?> { ["complete"] = new string('a', size) }),
                new FunctionResultContent($"cold-{index}", new string('r', size)),
            }).ToArray(),
        }]);
        using var model = new ChatOutputHtmlModel(Guid.NewGuid().ToString("N"), () => true,
            [], chat.RunningItems, () => false, new RecordingChatOutputHtmlSink(),
            displaySource: chat.PresentationSource);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var original = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        chat.CompleteRunningItem(running);
        await model.DrainHistoryAsync();
        Assert.Same(original, Assert.Single(model.HistorySlots));
        Assert.Equal(count * 2, model.MaterializedPromotionTransfers);
        Assert.InRange(model.CapturedDisplayAppendByteEstimate, 1, count * 8192);
        Assert.True(model.ReferencedDisplayAppendImmutableBodyBytes > (long)count * size);
        Assert.All(original.Model.Source.Contents,
            content => Assert.NotNull(AgentLiveToolBody.Available(content)));
        var source = Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource);
        await using var history = await source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
        var reference = Assert.IsType<Phantom.Workspaces.Llm.Interfaces.AgentDisplayToolPayloadReference>(
            Phantom.Workspaces.Llm.Interfaces.AgentDisplayHistorySerialization.LazyPayloadReference(original.Model.Source.Contents[0]));
        var actual = Assert.IsType<FunctionCallContent>(await history.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = history.Snapshot.AgentSessionId,
            Payload = reference,
        }, TestContext.Current.CancellationToken));
        Assert.Equal(JsonSerializer.Serialize(new string('a', size)),
            JsonSerializer.Serialize(actual.Arguments!["complete"]));
        model.Dispose();
        await model.HistoryProjectionSettled;
    }

    [AvaloniaFact]
    public async Task BoundedPromotion_SparseLiveToolContentsRemainAvailableBeforeFirstExpansion()
    {
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = Guid.NewGuid().ToString("N"),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"sparse-promotion","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
        });
        await chat.HistoryPopulated;
        var running = chat.CreateRunningItem([new()
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("before"), new FunctionCallContent("sparse", "tool",
                new Dictionary<string, object?> { ["complete"] = "complete arguments" }),
                new TextContent("between"), new FunctionResultContent("sparse", "complete result")],
        }]);
        using var model = new ChatOutputHtmlModel(Guid.NewGuid().ToString("N"), () => true,
            [], chat.RunningItems, () => false, new RecordingChatOutputHtmlSink(),
            displaySource: chat.PresentationSource);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var original = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        Assert.NotNull(AgentLiveToolBody.Available(original.Model.Source.Contents[1]));
        Assert.NotNull(AgentLiveToolBody.Available(original.Model.Source.Contents[3]));
        var originalVersion = AgentLiveToolBody.Available(original.Model.Source.Contents[1])!.Version;
        chat.CompleteRunningItem(running);
        await model.DrainHistoryAsync();
        Assert.Same(original, Assert.Single(model.HistorySlots));
        Assert.Equal(2, model.MaterializedPromotionTransfers);
        Assert.Equal("before", Assert.IsType<TextContent>(original.Model.Source.Contents[0]).Text);
        Assert.Equal("between", Assert.IsType<TextContent>(original.Model.Source.Contents[2]).Text);
        foreach (var index in new[] { 1, 3 })
        {
            var reference = Assert.IsType<Phantom.Workspaces.Llm.Interfaces.AgentDisplayToolPayloadReference>(
                Phantom.Workspaces.Llm.Interfaces.AgentDisplayHistorySerialization.LazyPayloadReference(original.Model.Source.Contents[index]));
            Assert.Null(reference.OriginId);
            Assert.Equal(index, reference.ContentIndex);
        }
        Assert.Equal(originalVersion, AgentLiveToolBody.Available(original.Model.Source.Contents[1])!.Version);
        Assert.Equal("complete arguments", Assert.IsType<FunctionCallContent>(
            AgentLiveToolBody.Resolve(original.Model.Source.Contents[1])).Arguments!["complete"]);
        Assert.Equal("complete result", Assert.IsType<FunctionResultContent>(
            AgentLiveToolBody.Resolve(original.Model.Source.Contents[3])).Result);
        Assert.Equal(0, model.CachedToolPayloadCount);
        Assert.Empty(model.RunningModels);
        model.Dispose();
        await model.HistoryProjectionSettled;
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionVirtualPromotion_ConstructionBatchFlushesBeforeOwnershipTransfer(bool cancel)
    {
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = Guid.NewGuid().ToString("N"),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"batch-virtual-adoption","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
        });
        await chat.HistoryPopulated;
        chat.CompleteRunningItem(chat.CreateRunningItem(Enumerable.Range(0, 2001).Select(index =>
            new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"history-{index}")] }).ToArray()));
        var messages = Enumerable.Range(0, 3).Select(index => new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "batch-run",
            Contents = [new FunctionCallContent($"batch-{index}", "tool", null)],
        }).ToArray();
        var running = chat.CreateRunningItem(messages);
        running.AssistantRunId = "batch-run";
        var sink = new RecordingChatOutputHtmlSink();
        ChatOutputHtmlModel model;
        using (AgentChatProjectionBatch.Begin())
        {
            model = new(chat.History, chat.RunningItems, () => false, sink);
            chat.PromoteItemsToHistory(running, [messages[0]], 0);
            chat.CompleteRunningItem(running, writeToHistory: !cancel);
        }
        using (model)
        {
            await model.HistoryLoaded;
            await model.DrainHistoryAsync();
            Assert.Empty(model.RunningModels);
            var imported = model.HistorySlots.Where(slot => slot.IsAdoptedIntoHistory).ToArray();
            Assert.Equal(cancel ? 1 : 3, imported.Length);
            Assert.All(imported, slot =>
            {
                Assert.True(slot.Model.IsInserted);
                Assert.NotNull(slot.SourceOwnerId);
                Assert.Same(imported[0].Group, slot.Group);
            });
            var moves = sink.Commands.Where(command => command.Move is not null).ToArray();
            Assert.Contains(moves, command => command.Move!.Path == imported[0].Group!.GroupId);
            Assert.DoesNotContain(sink.Commands, command => command.Path == imported[0].Group!.GroupId &&
                command.Move is null && command.ToolPatch is null &&
                (command.Location is null || command.Location == ChatOutputUpdateLocation.Replace));
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ProductionVirtualPromotion_InterleavedIdenticalTokensKeepExclusiveOwners(
        bool initialVirtual, bool clearFirst)
    {
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = Guid.NewGuid().ToString("N"),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"mixed-virtual-adoption","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
        });
        await chat.HistoryPopulated;
        var baseline = Enumerable.Range(0, ChatOutputHtmlModel.HistoryVirtualizationThreshold +
            (initialVirtual ? 1 : 0)).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.User, Contents = [new TextContent($"history-{index}")],
            }).ToArray();
        chat.CompleteRunningItem(chat.CreateRunningItem(baseline));
        AgentChatHistoryItem[] Messages(string name) => Enumerable.Range(0, 3).Select(index =>
            new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant, AssistantRunId = "shared-run-id",
                Contents = [new FunctionCallContent($"shared-call-{index}", name,
                    new Dictionary<string, object?> { ["argument"] = index })],
            }).ToArray();
        var firstMessages = Messages("first");
        var secondMessages = Messages("second");
        var first = chat.CreateRunningItem(firstMessages);
        var second = chat.CreateRunningItem(secondMessages);
        first.AssistantRunId = second.AssistantRunId = "shared-run-id";
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(chat.History, chat.RunningItems, () => false, sink);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var firstSlots = model.RunningModels[0].MessageSlots.ToArray();
        var secondSlots = model.RunningModels[1].MessageSlots.ToArray();
        var firstGroup = firstSlots[0].Group!;
        var secondGroup = secondSlots[0].Group!;
        Assert.NotEqual(firstSlots[0].SourceOwnerId, secondSlots[0].SourceOwnerId);
        Assert.Equal(firstSlots[0].SourceMessageOccurrence, secondSlots[0].SourceMessageOccurrence);
        var firstFormats = firstSlots[0].Model.ToolBindingRenderCount;
        var secondFormats = secondSlots.Sum(slot => slot.Model.ToolBindingRenderCount);
        var boundary = sink.Commands.Count;
        chat.PromoteItemsToHistory(first, [firstMessages[0]], 0);
        await model.DrainHistoryAsync();
        Assert.Contains(firstSlots[0], model.HistorySlots);
        Assert.Same(secondSlots[0], model.SharedSlotByCallId["shared-call-0"]);
        chat.PromoteItemsToHistory(second, [secondMessages[0]], 0);
        await model.DrainHistoryAsync();
        if (clearFirst) chat.UpdateRunningItem(first, []);
        chat.CompleteRunningItem(first, writeToHistory: false);
        await model.DrainHistoryAsync();
        Assert.Single(model.RunningModels);
        Assert.Contains(firstSlots[0], model.HistorySlots);
        Assert.Contains(secondSlots[0], model.HistorySlots);
        Assert.Same(firstGroup, firstSlots[0].Group);
        Assert.Single(firstGroup.Members);
        Assert.All(secondSlots, slot => Assert.Contains(slot, model.RunningModels[0].MessageSlots));
        Assert.Same(secondSlots[0], model.SharedSlotByCallId["shared-call-0"]);
        chat.CompleteRunningItem(second);
        await model.DrainHistoryAsync();
        Assert.Empty(model.RunningModels);
        Assert.All(secondSlots, slot =>
        {
            Assert.Contains(slot, model.HistorySlots);
            Assert.Same(secondGroup, slot.Group);
        });
        Assert.Equal(firstFormats, firstSlots[0].Model.ToolBindingRenderCount);
        Assert.Equal(secondFormats, secondSlots.Sum(slot => slot.Model.ToolBindingRenderCount));
        Assert.DoesNotContain(sink.Commands.Skip(boundary), command =>
            (command.Path == firstGroup.GroupId || command.Path == secondGroup.GroupId) &&
            command.Move is null && command.ToolPatch is null &&
            (command.Location is null || command.Location == ChatOutputUpdateLocation.Replace));
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionVirtualPromotion_PopulationBarrierPublishesAdoptionBeforeSourceRetirement(bool cancel)
    {
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = Guid.NewGuid().ToString("N"),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"pending-virtual-adoption","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
        });
        await chat.HistoryPopulated;
        chat.CompleteRunningItem(chat.CreateRunningItem(Enumerable.Range(0, 2001).Select(index =>
            new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"history-{index}")] }).ToArray()));
        var messages = Enumerable.Range(0, 3).Select(index => new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "pending-run",
            Contents = [new FunctionCallContent($"pending-{index}", "tool", null)],
        }).ToArray();
        var running = chat.CreateRunningItem(messages);
        running.AssistantRunId = "pending-run";
        var population = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(chat.History, chat.RunningItems, () => false, sink,
            historyPopulation: () => population.Task);
        await model.DrainHistoryInputAsync();
        var original = Assert.Single(model.RunningModels).MessageSlots.ToArray();
        var group = original[0].Group!;
        var formats = original.Sum(slot => slot.Model.ToolBindingRenderCount);
        var boundary = sink.Commands.Count;
        chat.PromoteItemsToHistory(running, [messages[0]], 0);
        await model.DrainHistoryInputAsync();
        chat.CompleteRunningItem(running, writeToHistory: !cancel);
        await model.DrainHistoryInputAsync();
        Assert.Empty(model.RunningModels);
        Assert.False(model.HistoryLoaded.IsCompleted);
        Assert.True(original[0].Model.IsInserted);
        Assert.Contains(sink.Commands.Skip(boundary), command =>
            command.Move is { } move && move.Path == group.GroupId &&
            move.Destination == ChatOutputHtmlRenderer.HistoryContainerId);
        population.SetResult();
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        Assert.Contains(original[0], model.HistorySlots);
        Assert.Same(group, original[0].Group);
        Assert.Equal(formats, original.Sum(slot => slot.Model.ToolBindingRenderCount));
        Assert.DoesNotContain(sink.Commands.Skip(boundary), command =>
            command.Path == group.GroupId && command.Move is null && command.ToolPatch is null &&
            (command.Location is null || command.Location == ChatOutputUpdateLocation.Replace));
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ProductionVirtualPromotion_ImportsOriginalOwnersAtExclusiveCut(bool initialVirtual, bool prefix)
    {
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = Guid.NewGuid().ToString("N"),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"virtual-adoption","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
        });
        await chat.HistoryPopulated;
        var baseline = Enumerable.Range(0, ChatOutputHtmlModel.HistoryVirtualizationThreshold +
            (initialVirtual ? 1 : 0)).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.User,
                Contents = [new TextContent($"history-{index}")],
            }).ToArray();
        chat.CompleteRunningItem(chat.CreateRunningItem(baseline));
        var messages = Enumerable.Range(0, 3).Select(index => new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "virtual-adoption-run",
            Contents = [new FunctionCallContent($"virtual-call-{index}", "tool",
                new Dictionary<string, object?> { ["argument"] = index })],
        }).ToArray();
        var running = chat.CreateRunningItem(messages);
        running.AssistantRunId = "virtual-adoption-run";
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(chat.History, chat.RunningItems, () => false, sink);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var original = Assert.Single(model.RunningModels).MessageSlots.ToArray();
        var group = original[0].Group!;
        var formats = original.Sum(slot => slot.Model.ToolBindingRenderCount);
        var boundary = sink.Commands.Count;
        if (prefix)
        {
            chat.PromoteItemsToHistory(running, [messages[0]], 0);
            await model.DrainHistoryAsync();
            Assert.Contains(original[0], model.HistorySlots);
            var extended = messages.Append(messages[0] with
            {
                Contents = [new FunctionCallContent("virtual-call-3", "tool",
                    new Dictionary<string, object?> { ["argument"] = 3 })],
            }).ToArray();
            chat.UpdateRunningItem(running, extended);
            await model.DrainHistoryAsync();
            Assert.Equal(formats, original.Sum(slot => slot.Model.ToolBindingRenderCount));
            Assert.All(original, slot => Assert.Contains(slot, Assert.Single(model.RunningModels).MessageSlots));
        }
        chat.CompleteRunningItem(running);
        await model.DrainHistoryAsync();
        Assert.Empty(model.RunningModels);
        Assert.All(original, slot =>
        {
            Assert.Contains(slot, model.HistorySlots);
            Assert.Same(group, slot.Group);
            Assert.True(slot.Model.IsInserted);
            Assert.Same(slot, model.SharedSlotByCallId[slot.Model.ContentCallIds.Single()]);
        });
        Assert.Equal(formats, original.Sum(slot => slot.Model.ToolBindingRenderCount));
        Assert.DoesNotContain(sink.Commands.Skip(boundary), command =>
            command.Path == group.GroupId && command.Move is null && command.ToolPatch is null &&
            (command.Location is null || command.Location == ChatOutputUpdateLocation.Replace));
        Assert.Equal(baseline.Length + (prefix ? 4 : 3), model.LogicalHistoryCount);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionPromotion_SourceRetirementDetachesUncommittedSuffixWithoutRetiringHistory(bool clearFirst)
    {
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = Guid.NewGuid().ToString("N"),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"adoption","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
        });
        await chat.HistoryPopulated;
        var messages = Enumerable.Range(0, 3).Select(index => new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "adoption-run",
            Contents = [new FunctionCallContent($"call-{index}", "tool",
                new Dictionary<string, object?> { ["argument"] = index })],
        }).ToArray();
        var running = chat.CreateRunningItem(messages);
        running.AssistantRunId = "adoption-run";
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(chat.History, chat.RunningItems, () => false, sink);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var original = Assert.Single(model.RunningModels).MessageSlots.ToArray();
        var group = original[0].Group!;
        chat.PromoteItemsToHistory(running, [messages[0]], 0);
        await model.DrainHistoryAsync();
        var commands = sink.Commands.Count;
        if (clearFirst) chat.UpdateRunningItem(running, []);
        chat.CompleteRunningItem(running, writeToHistory: false);
        await model.DrainHistoryAsync();
        Assert.Empty(model.RunningModels);
        Assert.Same(original[0], Assert.Single(model.HistorySlots));
        Assert.Same(group, model.HistorySlots[0].Group);
        Assert.True(original[0].Model.IsInserted);
        Assert.Equal(1, group.CallCount);
        Assert.Single(group.Members);
        Assert.Empty(group.PendingToolNames);
        Assert.DoesNotContain(sink.Commands.Skip(commands),
            command => command.Location is null && command.Move is null && command.Path == group.GroupId);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task ProductionPromotion_AdoptsMessageAndGroupOwnersBeforeRetirement(bool prefix, bool startupMirror, bool grow)
    {
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = Guid.NewGuid().ToString("N"),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"adoption","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
        });
        await chat.HistoryPopulated;
        var messages = Enumerable.Range(0, 3).Select(index => new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "adoption-run",
            Contents = [new FunctionCallContent($"call-{index}", "tool",
                new Dictionary<string, object?> { ["argument"] = index })],
        }).ToArray();
        var running = chat.CreateRunningItem(messages);
        running.AssistantRunId = "adoption-run";
        var sink = new RecordingChatOutputHtmlSink();
        using var progress = new Phantom.Workspaces.Agent.Gui.ViewModels.AgentStartupProgress();
        if (startupMirror) progress.Observe(chat);
        using var model = new ChatOutputHtmlModel(
            startupMirror ? progress.History : chat.History,
            startupMirror ? progress.RunningItems : chat.RunningItems, () => false, sink);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var original = Assert.Single(model.RunningModels).MessageSlots.ToArray();
        var expected = original.ToList();
        var group = original[0].Group!;
        Assert.All(original, slot => Assert.Same(group, slot.Group));
        var ids = original.Select(slot => slot.Model.ElementId).ToArray();
        var formats = original.Sum(slot => slot.Model.ToolBindingRenderCount);
        var commands = sink.Commands.Count;
        if (prefix)
        {
            chat.PromoteItemsToHistory(running, [messages[0]], 0);
            await model.DrainHistoryAsync();
            Assert.Same(original[0], Assert.Single(model.HistorySlots));
            Assert.Same(group, model.HistorySlots[0].Group);
            Assert.Single(model.RunningModels);
            if (grow)
            {
                var extended = messages.Append(messages[0] with
                {
                    Contents = [new FunctionCallContent("call-3", "tool",
                        new Dictionary<string, object?> { ["argument"] = 3 })],
                }).Select(message => message with { Contents = message.Contents.ToArray() }).ToArray();
                chat.UpdateRunningItem(running, extended);
                await model.DrainHistoryAsync();
                var active = Assert.Single(model.RunningModels).MessageSlots;
                for (var index = 0; index < original.Length; index++) Assert.Same(original[index], active[index]);
                Assert.Equal(formats, original.Sum(slot => slot.Model.ToolBindingRenderCount));
                expected.Add(active[3]);
            }
        }
        chat.CompleteRunningItem(running);
        await model.DrainHistoryAsync();
        Assert.Empty(model.RunningModels);
        Assert.Equal(expected.Count, model.HistorySlots.Count);
        for (var index = 0; index < expected.Count; index++) Assert.Same(expected[index], model.HistorySlots[index]);
        for (var index = 0; index < original.Length; index++)
        {
            Assert.Same(original[index], model.HistorySlots[index]);
            Assert.Equal(ids[index], model.HistorySlots[index].Model.ElementId);
            Assert.Same(group, model.HistorySlots[index].Group);
            Assert.True(original[index].Model.IsInserted);
        }
        Assert.Equal(formats, original.Sum(slot => slot.Model.ToolBindingRenderCount));
        Assert.DoesNotContain(sink.Commands.Skip(commands),
            command => command.Location is null && command.Move is null && command.Path == group.GroupId);
        Assert.DoesNotContain(sink.Commands.Skip(commands),
            command => command.Location is null && command.Move is null && ids.Contains(command.Path));
    }

    private static AgentChatHistoryItem Message(string text)
        => new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] };

    [AvaloniaFact(Timeout = 15000)]
    public async Task ProductionRootRemoval_ReentrantDisposal_IgnoresAlreadyCapturedCallback()
    {
        var source = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(source);
        var running = producer.Create(Message("retired"));
        ChatOutputHtmlModel? retired = null;
        ((INotifyCollectionChanged)source).CollectionChanged += (_, _) => retired?.Dispose();
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel([], source, () => false, sink);
        retired = model;
        await model.HistoryLoaded;
        var published = sink.Commands.Count;
        producer.Remove(running);
        await model.HistoryProjectionSettled;
        producer.Create(Message("still-live-owner"));
        Assert.Single(source);
        Assert.Equal(published, sink.Commands.Count);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionUpdate_OneLargeBatch_IsAcceptedBeforeCapacityAwait(bool largeBytes)
    {
        var source = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(source);
        var running = producer.Create();
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel([Message("baseline")], source, () => false,
            new RecordingChatOutputHtmlSink(), beforeDispatchHistoryChunk: () =>
            {
                captured.TrySetResult();
                release.Wait();
            });
        var messages = largeBytes
            ? new[] { Message(new string('x', 710_000)), Message("following-large-record") }
            : Enumerable.Range(0, 4097).Select(index => Message($"record-{index}")).ToArray();
        Task capacity;
        try
        {
            await captured.Task;
            producer.Update(running, messages);
            capacity = model.WaitForProjectionCapacityAsync();
            Assert.False(capacity.IsCompleted);
        }
        finally { release.Set(); }
        await capacity;
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var actual = Assert.Single(model.RunningModels).Source!.Items;
        Assert.Equal(messages.Select(Text), actual.Select(Text));
        Assert.InRange(model.MaximumUiOperations, 1, ChatOutputHtmlModel.PublicationOperationLimit);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(128, false)]
    [InlineData(256, false)]
    [InlineData(128, true)]
    [InlineData(256, true)]
    public async Task ProductionUpdate_NonemptyShrink_RepairsSurvivorsOnce(int count, bool mixed)
    {
        var source = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(source);
        var messages = Enumerable.Range(0, count).Select(index =>
            mixed && index % 4 == 2 ? Message($"narration-{index}") :
            new AgentChatHistoryItem
            {
                AssistantRunId = "production-run",
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent($"call-{index}", "tool",
                    new Dictionary<string, object?> { ["index"] = index })],
            }).ToArray();
        var running = producer.Create(messages);
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel([], source, () => false, sink);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var projection = Assert.Single(model.RunningModels);
        var slots = projection.MessageSlots.Take(count / 2).ToArray();
        var before = projection.RemovalRepairVisits;
        var formatting = slots.Sum(slot => slot.Model.ToolBindingRenderCount);
        var commands = sink.Commands.Count;
        producer.Update(running, messages.Take(count / 2).ToArray());
        await model.DrainHistoryAsync();
        Assert.Equal(count / 2, projection.MessageSlots.Count);
        for (var index = 0; index < slots.Length; index++)
            Assert.Same(slots[index], projection.MessageSlots[index]);
        var visits = projection.RemovalRepairVisits - before;
        var bytes = sink.Commands.Skip(commands).Sum(command => Encoding.UTF8.GetByteCount(command.Content ?? ""));
        output.WriteLine($"NONEMPTY SHRINK n={count}; mixed={mixed}; survivor repair visits={visits}; " +
            $"survivor formats={slots.Sum(slot => slot.Model.ToolBindingRenderCount) - formatting}; " +
            $"operations={sink.Commands.Count - commands}; UTF8 bytes={bytes}");
        Assert.InRange(visits, 1, count * 8L);
        Assert.InRange(slots.Sum(slot => slot.Model.ToolBindingRenderCount) - formatting, 0, count);
        Assert.InRange(sink.Commands.Count - commands, 0, count * 8);
        Assert.InRange(bytes, 0, count * 32768);
    }

    private static string Text(AgentChatHistoryItem item)
        => Assert.IsType<TextContent>(Assert.Single(item.Contents)).Text!;

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionChat_PromotionOrCompletion_IsOneAcceptedProjectionTransaction(bool complete)
    {
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = Guid.NewGuid().ToString("N"),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"batch","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
        });
        await chat.HistoryPopulated;
        var messages = Enumerable.Range(0, 4097).Select(index =>
            Message($"promoted-{index}") with { AssistantRunId = "owned-run" }).ToArray();
        var running = chat.CreateRunningItem(complete ? messages : []);
        running.AssistantRunId = "owned-run";
        chat.History.Add(Message("baseline"));
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel(chat.History, chat.RunningItems, () => false,
            new RecordingChatOutputHtmlSink(), beforeDispatchHistoryChunk: () =>
            {
                captured.TrySetResult();
                release.Wait();
            });
        try
        {
            await captured.Task;
            if (complete) chat.CompleteRunningItem(running);
            else chat.PromoteItemsToHistory(running, messages);
            Assert.False(chat.History.WaitForProjectionCapacityAsync().IsCompleted);
        }
        finally { release.Set(); }
        await chat.History.WaitForProjectionCapacityAsync();
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        Assert.Equal(4098, chat.History.Count);
        Assert.Equal(messages.Select(Text), chat.History.Skip(1).Select(Text));
        if (complete) Assert.Empty(model.RunningModels);
        else Assert.Single(model.RunningModels);
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task ProductionUpdate_RunIdentityAssignedAfterCreation_SuppressesVirtualHistoryPromotion()
    {
        var history = new AgentChatHistoryCollection();
        history.AddRange(Enumerable.Range(0, 2100).Select(index => Message($"old-{index}")).ToArray());
        var source = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(source);
        var running = producer.Create();
        using var model = new ChatOutputHtmlModel(history, source, () => false, new RecordingChatOutputHtmlSink());
        await model.HistoryLoaded;
        running.AssistantRunId = "late-run";
        var message = Message("promoted-once") with { AssistantRunId = running.AssistantRunId };
        producer.Update(running, [message]);
        await model.DrainHistoryAsync();
        history.Add(message);
        await model.DrainHistoryAsync();
        Assert.Equal("late-run", Assert.Single(model.RunningModels).Source!.AssistantRunId);
        Assert.DoesNotContain(model.HistorySlots, slot => slot.Model.Source.AssistantRunId == "late-run");
        Assert.Equal("promoted-once", Text(Assert.Single(Assert.Single(model.RunningModels).Source!.Items)));
    }
}
