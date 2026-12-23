using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Echo;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.ViewModels;
using Phantom.Workspaces.Data.MongoDB;
using Phantom.Workspaces.Data.MongoDB.Tests;

namespace Phantom.Workspaces.Tests;

public static class LocalOwnerFactoryNativeFixture
{
    public sealed record LocalOwnerFactoryNativeScenario(
        IAgentChat OriginalChat,
        AgentStartupProgress Startup,
        AgentStartupProgress PeerStartup,
        FunctionCallContent Call,
        FunctionResultContent Result,
        Func<IAgentChat> CurrentChat,
        Func<AIContent[]> ChangeOriginalBody,
        Action PromoteOriginal,
        Func<Task> Restart,
        Task RetirementEntered,
        Func<Task> RunReplacementProvider);

    public static async Task WithLocalOwnerFactoryNativeAsync(Func<LocalOwnerFactoryNativeScenario, Task> exercise)
    {
        var mongo = new IsolatedCanonicalMongoFixture();
        await mongo.InitializeAsync();
        try { await WithStoreAsync(mongo, exercise); }
        finally { await mongo.DisposeAsync(); }
    }

    private static async Task WithStoreAsync(
        IsolatedCanonicalMongoFixture database,
        Func<LocalOwnerFactoryNativeScenario, Task> exercise)
    {
        await using var writer = new MongoDbAgentPersistenceStore(database.Database, database.CollectionName);
        await using var replayReader = new MongoDbAgentPersistenceStore(database.Database, database.CollectionName);
        var store = new IndependentCanonicalMongoReplayStore(writer, replayReader);
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "session" },
            NewMessages = Enumerable.Range(0, 64)
                .Select(index => new ChatMessage(ChatRole.User, $"complete local ordinary row {index:D4}")).ToArray(),
        });
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var environment = new DataAccessAgentSessionRuntimeHostFactoryTests.RestartEnvironment(
            foregroundScheduler: scheduler,
            runtimeServices: new() { AgentPersistenceStoreOverride = store, ChatClientOverride = new EchoChatClient() },
            canonicalStore: store);
        var first = await environment.AcquireAsync();
        var second = await environment.AcquireAsync();
        await using var tab = new AgentSessionWorkspaceTabViewModel
            { Id = "local-native", Title = "Local native", AgentSessionId = "session" };
        await using var peer = new AgentSessionWorkspaceTabViewModel
            { Id = "local-peer", Title = "Local peer", AgentSessionId = "session" };
        void Attach(AgentSessionWorkspaceTabViewModel target, RunningAgentChatLease lease)
        {
            var logger = new ObservableLoggerFactory();
            target.SetLease(lease);
            target.StartupProgress.Observe(lease.AgentChat);
            target.SetReady(new(new AgentViewModelOptions
            {
                AgentChat = lease.AgentChat, DisplayName = "Synthetic local owner", Description = "",
                LoggerFactory = logger, ForegroundScheduler = scheduler, StartupProgress = target.StartupProgress,
            }), logger);
        }
        Attach(tab, first);
        Attach(peer, second);
        var original = Assert.IsType<AgentChat>(first.AgentChat);
        await original.HistoryPopulated;
        var call = new FunctionCallContent("local-original", "synthetic",
            new Dictionary<string, object?> { ["complete"] = new string('b', 65536) });
        var result = new FunctionResultContent("local-original",
            System.Text.Json.JsonSerializer.SerializeToElement(new { complete = new string('r', 65536) }));
        var run = new AgentChatRunningItem { AssistantRunId = "local-original-run" };
        run.Items.Add(new() { Role = ChatRole.Assistant, Contents = [call, result] });
        original.RunningItems.Add(run);
        var queue = original.QueueManager.CreateInputQueue("Preserved local native", AgentInputQueueImmediacy.Held);
        original.EnqueueUserMessage("pending local native input", queue);
        var startup = tab.StartupProgress;
        var peerStartup = peer.StartupProgress;
        var layout = startup.DetailLayout;
        var conversation = startup.Conversation;
        var retirement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = (await environment.Registry.TryGetAsync("session", 3, TestContext.Current.CancellationToken))!;
        runtime.RestartPresentationRetirementObserved = () => retirement.TrySetResult();
        environment.BeforePublication = replacement =>
        {
            if (ReferenceEquals(replacement, runtime)) return;
            var current = Assert.IsType<AgentChat>(replacement.Chat);
            var position = current.History.Count;
            current.History.Add(new()
            {
                Role = ChatRole.Assistant, IsTransient = true,
                Contents = [new TextContent("unavailable local transient revision")],
            });
            current.History.Replace(position, new()
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("exact covering local producer repair")],
            });
        };
        async Task RestartAsync()
        {
            var outcome = await first.RestartRuntimeAsync!(new()
            {
                CommandId = Guid.NewGuid(), ExpectedRuntime = first.RestartIdentity!,
            }, TestContext.Current.CancellationToken);
            Assert.Equal(AgentSessionOwnerRestartState.Succeeded, outcome.State);
            Assert.Same(startup, tab.StartupProgress);
            Assert.Same(peerStartup, peer.StartupProgress);
            Assert.Same(conversation, startup.Conversation);
            Assert.Same(layout, startup.DetailLayout);
            Assert.NotSame(original, tab.Agent!.AgentChat);
            Assert.Same(tab.Agent.AgentChat, peer.Agent!.AgentChat);
            var pending = Assert.Single(tab.Agent.AgentChat.InputQueues.Snapshot.Queues,
                value => value.Name == "Preserved local native");
            Assert.Equal(queue.Queue.QueueId, pending.QueueId);
            Assert.Single(pending.Items);
        }
        await exercise(new(original, startup, peerStartup, call, result,
            () => tab.Agent!.AgentChat,
            () =>
            {
                run.Items[0] = run.Items[0] with
                {
                    Contents = [new FunctionCallContent("local-original", "synthetic",
                        new Dictionary<string, object?> { ["complete"] = new string('c', 65536) }), result],
                };
                return run.Items[0].Contents.ToArray();
            },
            () => original.CompleteRunningItem(run), RestartAsync, retirement.Task,
            async () =>
            {
                var current = Assert.IsType<AgentChat>(tab.Agent!.AgentChat);
                await current.HistoryPopulated;
                var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Ended(object? sender, AgentChatHistoryItem item) => ended.TrySetResult();
                current.TurnCompleted += Ended;
                try
                {
                    tab.Agent.InputQueue!.DefaultComposer.InputText = "current local replacement provider";
                    Assert.True(await tab.Agent.InputQueue.DefaultComposer.SubmitAsync(TestContext.Current.CancellationToken));
                    await ended.Task.WaitAsync(TestContext.Current.CancellationToken);
                    Assert.Contains(current.History, item => item.Role == ChatRole.Assistant &&
                        item.Contents.OfType<TextContent>().Any(content =>
                            content.Text?.Contains("current local replacement provider", StringComparison.Ordinal) == true));
                }
                finally { current.TurnCompleted -= Ended; }
            }));
    }
}
