using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Echo;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Agent.Gui;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.ViewModels;

namespace Phantom.Workspaces.Tests;

public sealed partial class DataAccessAgentSessionRuntimeHostFactoryTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartSession_LocalRetainedCompositionFailureKeepsConversationButNeverPublishesReady(bool constructed)
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var environment = new RestartEnvironment(foregroundScheduler: scheduler, useCanonicalStore: true);
        var viewer = await environment.AcquireAsync();
        using var logger = new ObservableLoggerFactory();
        await using var tab = new AgentSessionWorkspaceTabViewModel
            { Id = "failed-local", Title = "Failed local", AgentSessionId = "session" };
        tab.SetLease(viewer);
        var startup = tab.StartupProgress;
        var original = new AgentViewModel(new AgentViewModelOptions
        {
            AgentChat = viewer.AgentChat, DisplayName = "Original", Description = "",
            LoggerFactory = logger, ForegroundScheduler = scheduler, StartupProgress = startup,
        });
        tab.SetReady(original, logger);
        var conversation = startup.Conversation;
        var layout = startup.DetailLayout;
        tab.ComposeRuntimeReplacement = chat =>
        {
            if (!constructed) throw new InvalidOperationException("Synthetic local composition failure.");
            var replacement = original.CreateRuntimeReplacement(chat, startup);
            // Cancelling the exact reattachment lifetime exercises cleanup after composition.
            environment.Time.Advance(TimeSpan.FromSeconds(15));
            return Task.FromResult(replacement);
        };
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reattach = viewer.ReattachAsync!;
        viewer.ReattachAsync = async replacement =>
        {
            try { await reattach(replacement); }
            finally { finished.TrySetResult(); }
        };
        var outcome = await viewer.RestartRuntimeAsync!(new()
        {
            CommandId = Guid.NewGuid(), ExpectedRuntime = viewer.RestartIdentity!,
        }, TestContext.Current.CancellationToken);
        await finished.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(constructed ? AgentSessionOwnerRestartState.Blocked : AgentSessionOwnerRestartState.Stopped,
            outcome.State);
        Assert.Same(startup, tab.StartupProgress);
        Assert.Same(conversation, startup.Conversation);
        Assert.Same(layout, startup.DetailLayout);
        Assert.False(startup.IsRetired);
        Assert.Null(startup.ReadyAgent);
        Assert.Null(conversation.Agent);
        Assert.Null(tab.Agent);
        Assert.Equal(AgentTabState.Failed, tab.State);
        Assert.Single(startup.DetailContents);
    }

    [AvaloniaFact]
    public async Task RestartSession_LocalFactoryRetainsExactFrozenBodyOwnerUntilAdmittedReadActuallyFinishes()
    {
        var store = new InMemoryAgentPersistenceStore();
        await using var environment = new RestartEnvironment(store, runtimeServices: new AgentServices
        {
            AgentPersistenceStoreOverride = store,
            ChatClientOverride = new EchoChatClient(),
        }, foregroundScheduler: TaskScheduler.FromCurrentSynchronizationContext(), useCanonicalStore: true);
        await using var first = await environment.AcquireAsync();
        await using var second = await environment.AcquireAsync();
        var chat = Assert.IsType<AgentChat>(first.AgentChat);
        await chat.HistoryPopulated;
        var source = Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource);
        using var graph = new ChatOutputHtmlModel("local-factory-retained", () => true, [], chat.RunningItems, () => false,
            new RecordingChatOutputHtmlSink(), displaySource: source);
        await graph.AttachDisplayHistoryAsync(source);
        await graph.DisplayHistoryHydrated;
        var original = new FunctionCallContent("local-frozen", "synthetic",
            new Dictionary<string, object?> { ["complete"] = new string('x', 65536) });
        var run = new AgentChatRunningItem { AssistantRunId = "local-frozen-run" };
        run.Items.Add(new() { Role = ChatRole.Assistant, Contents = [original] });
        chat.RunningItems.Add(run);
        await graph.DrainHistoryAsync();
        var owner = Assert.IsType<LocalAgentToolBodyOwner>(graph.LocalToolBodies);
        var reference = Assert.Single(owner.CurrentReferences());
        using var pin = owner.RetainReference(reference);
        chat.CompleteRunningItem(run);
        await graph.DrainHistoryAsync();
        var originalSlots = graph.HistorySlots.ToArray();
        var queue = chat.QueueManager.CreateInputQueue("Preserved local", AgentInputQueueImmediacy.Held);
        chat.EnqueueUserMessage("pending local input", queue);
        var replacementLeases = new List<RunningAgentChatLease>();
        first.ReattachAsync = replacement => { replacementLeases.Add(replacement); return Task.CompletedTask; };
        second.ReattachAsync = replacement => { replacementLeases.Add(replacement); return Task.CompletedTask; };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sourceReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var capture = new ManualResetEventSlim();
        owner.BeforeReadCapture = () =>
        {
            entered.TrySetResult();
            // The actual synchronous archive capture is held on its worker, never on the UI thread.
            capture.Wait();
        };
        owner.SourceReleaseObserved = () => sourceReleased.TrySetResult();
        var reading = owner.ReadAsync(reference, TestContext.Current.CancellationToken);
        Task<AgentSessionOwnerRestartResult>? restarting = null;
        try
        {
            await entered.Task;
            restarting = first.RestartRuntimeAsync!(new()
            {
                CommandId = Guid.NewGuid(), ExpectedRuntime = first.RestartIdentity!,
            }, TestContext.Current.CancellationToken);
            await sourceReleased.Task;
            Assert.False(reading.IsCompleted);
            Assert.False(restarting.IsCompleted);
            Assert.Equal(originalSlots, graph.HistorySlots);
            capture.Set();
            Assert.Equal(JsonSerializer.Serialize<AIContent>(original, AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(await reading, AIJsonUtilities.DefaultOptions));
            var result = await restarting;
            Assert.Equal(AgentSessionOwnerRestartState.Succeeded, result.State);
            Assert.Equal(2, replacementLeases.Count);
            var replacement = Assert.IsType<AgentChat>(replacementLeases[0].AgentChat);
            Assert.NotSame(chat, replacement);
            Assert.Same(replacement, replacementLeases[1].AgentChat);
            Assert.NotEqual(first.RestartIdentity!.RuntimeEpoch, result.ReplacementRuntime!.RuntimeEpoch);
            Assert.True(chat.IsTerminal);
            Assert.Same(owner, graph.LocalToolBodies);
            Assert.Equal(originalSlots, graph.HistorySlots);
            Assert.Equal(JsonSerializer.Serialize<AIContent>(original, AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(await owner.ReadAsync(reference, TestContext.Current.CancellationToken),
                    AIJsonUtilities.DefaultOptions));
            var preserved = Assert.Single(replacementLeases[0].AgentChat.InputQueues.Snapshot.Queues,
                item => item.Name == "Preserved local");
            Assert.Equal(queue.Queue.QueueId, preserved.QueueId);
            Assert.Single(preserved.Items);
        }
        finally
        {
            capture.Set();
            owner.BeforeReadCapture = null;
            owner.SourceReleaseObserved = null;
            await reading;
            if (restarting is not null) await restarting;
            foreach (var lease in replacementLeases) await lease.DisposeAsync();
        }
    }
}
