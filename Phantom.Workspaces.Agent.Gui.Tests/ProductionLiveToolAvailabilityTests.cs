using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using AgentSchema;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ProductionLiveToolAvailabilityTests
{
    [AvaloniaFact]
    public async Task ProductionLive_NeverExpandedPromotion_PreservesExactBodyWithoutHistoricalRead()
    {
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = Guid.NewGuid().ToString("N"),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"live-body","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
        });
        await chat.HistoryPopulated;
        var arguments = new Dictionary<string, object?> { ["complete"] = "first frozen arguments" };
        var running = chat.CreateRunningItem([new()
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent("live", "synthetic", arguments)],
        }]);
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(Guid.NewGuid().ToString("N"), () => true,
            [], chat.RunningItems, () => false, sink, displaySource: chat.PresentationSource);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        var first = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(slot.Model.Source.Contents[0]));
        Assert.Contains(sink.Commands, command => command.Content?.Contains("first frozen arguments", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(sink.Commands, command => command.Content?.Contains("Expand to load complete", StringComparison.Ordinal) == true);
        Assert.Equal("first frozen arguments", Assert.IsType<FunctionCallContent>(first.Content).Arguments!["complete"]);
        chat.CompleteRunningItem(running);
        arguments["complete"] = "producer mutated after capture";
        await model.DrainHistoryAsync();
        Assert.Same(slot, Assert.Single(model.HistorySlots));
        var promoted = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(slot.Model.Source.Contents[0]));
        Assert.Equal(first.Version, promoted.Version);
        Assert.Same(first.Content, promoted.Content);
        Assert.Null(promoted.Reference.OriginId);
        Assert.Equal(0, model.CachedToolPayloadCount);
        Assert.Null(ChatOutputLazyToolBody.Reference(slot.Model.Source.Contents[0]));
        // A reconstructed historical projection is a new occurrence, not the live document's body owner.
        var restored = AgentDisplayHistorySerialization.CreateProjection(
            new ChatMessage(ChatRole.Assistant, [first.Content]), new() { Sequence = 0, Occurrence = "restored" });
        ChatOutputLazyToolBody.Mark(restored);
        Assert.Null(AgentLiveToolBody.Available(restored.Message.Contents[0]));
        Assert.NotNull(ChatOutputLazyToolBody.Reference(restored.Message.Contents[0]));
        model.Dispose();
        await model.HistoryProjectionSettled;
    }
}
