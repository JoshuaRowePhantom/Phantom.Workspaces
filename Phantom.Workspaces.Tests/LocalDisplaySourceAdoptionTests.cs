using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Data.MongoDB;
using Phantom.Workspaces.Data.MongoDB.Tests;
using System.Collections.Specialized;

namespace Phantom.Workspaces.Tests;

public sealed class LocalDisplaySourceAdoptionTests
{
    [AvaloniaFact]
    [Trait("Category", "SlowDocker")]
    public async Task UnresolvedCoveringFrontier_RejectsBeforeMutationAndAcknowledgementThenExactProducerRepairConverges()
    {
        var mongo = new IsolatedCanonicalMongoFixture();
        await mongo.InitializeAsync();
        try { await ExerciseAsync(mongo); }
        finally { await mongo.DisposeAsync(); }
    }

    private static async Task ExerciseAsync(IsolatedCanonicalMongoFixture mongo)
    {
        await using var writer = new MongoDbAgentPersistenceStore(mongo.Database, mongo.CollectionName);
        await using var replayReader = new MongoDbAgentPersistenceStore(mongo.Database, mongo.CollectionName);
        var store = new IndependentCanonicalMongoReplayStore(writer, replayReader);
        var originalHistory = new AgentChatHistoryCollection();
        await using var original = new AgentChatPresentationSource(store, originalHistory);
        await original.InitializeAsync("local-covering-frontier", CancellationToken.None);
        original.BeginRuntimePublication();
        using var model = new ChatOutputHtmlModel("local-covering-frontier", () => true, [], [], () => false,
            new RecordingChatOutputHtmlSink(), displaySource: original);
        await model.AttachDisplayHistoryAsync(original);
        await model.DisplayHistoryHydrated;
        originalHistory.Add(new() { Role = ChatRole.User, Contents = [new TextContent("complete original")] });
        await model.DrainHistoryAsync();
        var slots = model.HistorySlots.ToArray();
        var owner = model.LocalToolBodies;
        var acknowledged = model.AcknowledgedDisplayCursor!;
        original.RetainLocalReferencesForRuntimeRestart();
        await original.DisposeAsync();
        var currentHistory = new AgentChatHistoryCollection();
        await using var current = new AgentChatPresentationSource(store, currentHistory);
        await current.InitializeAsync("local-covering-frontier", CancellationToken.None);
        foreach (var restored in (await current.ReadRestoreAsync(CancellationToken.None))!)
            currentHistory.Add(new() { Role = restored.Message.Role, Contents = restored.Message.Contents.ToArray() });
        current.BeginRuntimePublication();
        var currentIndex = currentHistory.Count;
        currentHistory.Add(new()
        {
            Role = ChatRole.Assistant, IsTransient = true,
            Contents = [new TextContent("not durably available")],
        });
        model.BeforeLocalReplayRead = async () =>
        {
            model.BeforeLocalReplayRead = null;
            Task? durability = null;
            void Captured(object? sender, NotifyCollectionChangedEventArgs change)
                => durability = current.CaptureCanonicalChange(change)!.Durability;
            ((INotifyCollectionChanged)currentHistory).CollectionChanged += Captured;
            try
            {
                currentHistory.Replace(currentIndex, new()
                {
                    Role = ChatRole.Assistant, IsTransient = true,
                    Contents = [new TextContent("unrelated later transient revision")],
                });
                await (durability ?? throw new InvalidOperationException("No actual covering write was captured."));
            }
            finally { ((INotifyCollectionChanged)currentHistory).CollectionChanged -= Captured; }
        };
        await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => model.ReattachLocalDisplayHistoryAsync(current));
        await model.DrainHistoryAsync();
        Assert.Equal(acknowledged, model.AcknowledgedDisplayCursor);
        Assert.Equal(slots, model.HistorySlots);
        Assert.Equal(1, model.LogicalHistoryCount);
        currentHistory.Replace(currentIndex, new()
        {
            Role = ChatRole.Assistant, Contents = [new TextContent("complete exact current repair")],
        });
        await model.ReattachLocalDisplayHistoryAsync(current);
        await model.DisplayHistoryHydrated;
        await model.DrainHistoryAsync();
        Assert.Same(owner, model.LocalToolBodies);
        Assert.Same(slots[0], model.HistorySlots[0]);
        Assert.Same(slots[0].Model, model.HistorySlots[0].Model);
        Assert.Same(slots[0].Group, model.HistorySlots[0].Group);
        Assert.Equal(acknowledged.Version + 3, model.AcknowledgedDisplayCursor!.Version);
        Assert.True(model.CapturedUnavailableDisplayRows >= 2);
        Assert.Equal(["complete original", "complete exact current repair"],
            (await model.CaptureCanonicalDisplayHistoryAsync()).Select(item =>
                string.Concat(item.Contents.OfType<TextContent>().Select(content => content.Text))));
        model.Dispose();
        await model.HistoryProjectionSettled;
    }
}
