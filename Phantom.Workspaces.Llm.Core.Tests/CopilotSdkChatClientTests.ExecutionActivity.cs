using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using Phantom.Workspaces.Llm;
using Xunit;

namespace Phantom.Workspaces.Llm.Core.Tests;

#pragma warning disable GHCP001
public sealed partial class CopilotSdkChatClientTests
{
    [Fact]
    public async Task ExecutionActivity_ResumeProjectsOverlappingLiveEventButNotHistory()
    {
        var session = new Infrastructure.FakeCopilotSession();
        var historical = ActivityStart("historical-only", "", 1);
        var overlap = ActivityStart("overlap", "", 2, "task");
        var sdk = new Infrastructure.FakeCopilotClient(session)
        {
            ReadEventsHandler = (_, _) =>
            {
                session.Emit(overlap);
                return Task.FromResult(new EventsReadResult { Events = [historical, overlap], Cursor = "tail" });
            },
        };
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        client.SetResumeSessionId("previous");
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StateEventProcessed += id => { if (id == overlap.Id) observed.TrySetResult(); };
        await InvokeEnsureSessionAsync(client);
        await observed.Task;
        Assert.Equal(overlap.Id.ToString("N"), Assert.Single(client.ExecutionActivity.CaptureSnapshot().Invocations).Key);
        await EmitObservedAsync(client, session, ActivityFinish(overlap, 3));
        var before = client.ExecutionActivity.CaptureSnapshot();
        await EmitObservedAsync(client, session, overlap);
        Assert.Equal(before, client.ExecutionActivity.CaptureSnapshot());
        Assert.Equal(1, client.ExecutionActivity.AgentMetadataCounts.PendingSpawns);
    }

    [Fact]
    public async Task ExecutionActivity_ResumePromotionCannotFinishLaterSnapshotBinding()
    {
        var session = new Infrastructure.FakeCopilotSession
        {
            Tasks = [LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Running)],
        };
        var completion = new SystemNotificationEvent
        {
            Id = Guid.NewGuid(), Timestamp = LifecycleTime.AddSeconds(1),
            Data = new()
            {
                Content = "old task completion",
                Kind = new SystemNotificationAgentCompleted { AgentId = "task", AgentType = "task", Status = new("completed") },
            },
        };
        var sdk = new Infrastructure.FakeCopilotClient(session)
        {
            ReadEventsHandler = (_, _) =>
            {
                session.Emit(completion);
                return Task.FromResult(new EventsReadResult { Events = [completion], Cursor = "tail" });
            },
        };
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        client.SetResumeSessionId("previous");
        var child = new SubAgent(CopilotSubAgentIdentity.Create("child", "call"), null);
        RegisterLifecycleChild(client, child);
        var taskReads = 0;
        var terminalBeforeRefresh = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ListTasksHandler = _ =>
        {
            if (Interlocked.Increment(ref taskReads) == 2)
                terminalBeforeRefresh.TrySetResult(client.IsInvocationTerminal("call"));
            return Task.FromResult(session.Tasks);
        };
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StateEventProcessed += id => { if (id == completion.Id) observed.TrySetResult(); };
        await InvokeEnsureSessionAsync(client);
        await observed.Task;
        Assert.False(await terminalBeforeRefresh.Task);
        Assert.False(client.IsInvocationTerminal("call"));
        Assert.Equal(AgentChatCompletionState.Running, ((IRunningSubAgent)child).CompletionState);
    }

    [Fact]
    public async Task ExecutionActivity_ResumeRetainsProvenTerminalWhenTaskDisappearsAfterInitialSnapshot()
    {
        var session = new Infrastructure.FakeCopilotSession();
        var start = LifecycleStart(epoch: 1);
        var completion = new SystemNotificationEvent
        {
            Id = Guid.NewGuid(), ParentId = start.Id, Timestamp = LifecycleTime.AddSeconds(2),
            Data = new()
            {
                Content = "completed task",
                Kind = new SystemNotificationAgentCompleted { AgentId = "task", AgentType = "task", Status = new("completed") },
            },
        };
        var sdk = new Infrastructure.FakeCopilotClient(session)
        {
            ReadEventsHandler = (_, _) =>
            {
                session.Emit(completion);
                return Task.FromResult(new EventsReadResult { Events = [start, completion], Cursor = "tail" });
            },
        };
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        client.SetResumeSessionId("previous");
        var child = new SubAgent(CopilotSubAgentIdentity.Create("child", "call"), null);
        RegisterLifecycleChild(client, child);
        var reads = 0;
        var running = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Running);
        running.StartedAt = LifecycleTime.AddSeconds(1);
        session.ListTasksHandler = _ =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<IReadOnlyList<TaskInfo>>([running]);
        };
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StateEventProcessed += id => { if (id == completion.Id) observed.TrySetResult(); };
        await InvokeEnsureSessionAsync(client);
        await observed.Task;
        Assert.Equal(2, reads);
        Assert.True(client.IsInvocationTerminal("call"));
        Assert.Equal(AgentChatCompletionState.Succeeded, ((IRunningSubAgent)child).CompletionState);
        session.ListTasksHandler = null;
        await SnapshotAsync(client, session, 3, running);
        Assert.True(client.IsInvocationTerminal("call"));
        var failed = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Failed);
        await SnapshotAsync(client, session, 4, failed);
        Assert.Equal(AgentChatCompletionState.Succeeded, ((IRunningSubAgent)child).CompletionState);
        var exactFailure = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Failed);
        exactFailure.StartedAt = running.StartedAt;
        await SnapshotAsync(client, session, 5, exactFailure);
        Assert.Equal(AgentChatCompletionState.Failed, ((IRunningSubAgent)child).CompletionState);
        await SnapshotAsync(client, session, 6, running);
        Assert.Equal(AgentChatCompletionState.Failed, ((IRunningSubAgent)child).CompletionState);
        await SnapshotAsync(client, session, 7);
        Assert.True(client.IsInvocationTerminal("call"));
        Assert.Equal(AgentChatCompletionState.Failed, ((IRunningSubAgent)child).CompletionState);
        var next = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Running);
        next.StartedAt = LifecycleTime.AddSeconds(8);
        await SnapshotAsync(client, session, 8, next);
        Assert.False(client.IsInvocationTerminal("call"));
        Assert.Equal(AgentChatCompletionState.Running, ((IRunningSubAgent)child).CompletionState);
        await EmitObservedAsync(client, session, LifecycleFinish(epoch: 9));
        Assert.True(client.IsInvocationTerminal("call"));
    }

    private static SystemNotificationEvent TaskTerminal(SessionEvent predecessor, int epoch, string state) => new()
    {
        Id = Guid.NewGuid(), ParentId = predecessor.Id, Timestamp = LifecycleTime.AddSeconds(epoch),
        Data = new()
        {
            Content = "task terminal",
            Kind = new SystemNotificationAgentCompleted { AgentId = "task", AgentType = "task", Status = new(state) },
        },
    };

    [Fact]
    public async Task ExecutionActivity_TerminalFirstTaskUsesHostedExecutionStartAcrossAssistantTurn()
    {
        var session = new Infrastructure.FakeCopilotSession();
        var sdk = new Infrastructure.FakeCopilotClient(session);
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        var child = new SubAgent(CopilotSubAgentIdentity.Create("child", "call"), null);
        RegisterLifecycleChild(client, child);
        var old = LifecycleStart(epoch: 10);
        await EmitObservedAsync(client, session, old);
        var running = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Running);
        running.StartedAt = LifecycleTime.AddSeconds(10);
        await SnapshotAsync(client, session, 11, running);
        await EmitObservedAsync(client, session, LifecycleFinish(epoch: 12));
        Assert.Equal(AgentChatCompletionState.Succeeded, ((IRunningSubAgent)child).CompletionState);

        // A separate known call from this child must not acquire the current execution.
        await EmitObservedAsync(client, session, LifecycleStart("foreign", 14));
        var foreign = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Completed);
        foreign.Id = "child";
        foreign.ToolCallId = "foreign";
        foreign.StartedAt = LifecycleTime.AddSeconds(14);
        await SnapshotAsync(client, session, 15, foreign);
        await EmitObservedAsync(client, session, LifecycleStart(epoch: 20));
        await EmitObservedAsync(client, session, new AssistantTurnStartEvent
        {
            Id = Guid.NewGuid(), AgentId = "child", Timestamp = LifecycleTime.AddSeconds(30),
            Data = new() { TurnId = "current-turn" },
        });
        var store = (CopilotSubAgentLifecycleStore)typeof(CopilotSdkChatClient).GetField("subAgentStates",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(client)!;
        var currentGeneration = store.InvocationGeneration("call");
        var foreignGeneration = store.InvocationGeneration("foreign");
        Assert.NotNull(currentGeneration);
        Assert.NotNull(foreignGeneration);
        var stale = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Failed);
        stale.StartedAt = LifecycleTime.AddSeconds(19);
        var foreignFailure = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Failed);
        foreignFailure.Id = foreign.Id;
        foreignFailure.ToolCallId = foreign.ToolCallId;
        foreignFailure.StartedAt = LifecycleTime.AddSeconds(26);
        await SnapshotAsync(client, session, 31, stale, foreignFailure);
        Assert.Equal(AgentChatCompletionState.Running, ((IRunningSubAgent)child).CompletionState);
        Assert.Equal(currentGeneration, store.InvocationGeneration("call"));
        Assert.Equal(foreignGeneration, store.InvocationGeneration("foreign"));
        Assert.Equal("call", store.CurrentInvocationId(child.SessionId.Value));

        var current = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Failed);
        current.StartedAt = LifecycleTime.AddSeconds(25);
        await SnapshotAsync(client, session, 32, current);
        Assert.Equal(AgentChatCompletionState.Failed, ((IRunningSubAgent)child).CompletionState);
        Assert.Equal(currentGeneration, store.InvocationGeneration("call"));
        await SnapshotAsync(client, session, 33, stale);
        await SnapshotAsync(client, session, 34);
        Assert.Equal(AgentChatCompletionState.Failed, ((IRunningSubAgent)child).CompletionState);
        Assert.Equal(currentGeneration, store.InvocationGeneration("call"));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(4, false)]
    public async Task ExecutionActivity_ReplacementAdoptsOnlyRunningRowForQueuedHostedOccurrence(
        int taskStartEpoch, bool matchingOccurrence)
    {
        var original = new Infrastructure.FakeCopilotSession();
        var replacement = new Infrastructure.FakeCopilotSession();
        var predecessor = ActivityStart("predecessor", "", 0);
        var head = ActivityStart("head", "", 1);
        head.ParentId = predecessor.Id;
        var hosted = LifecycleStart(epoch: 1);
        hosted.ParentId = predecessor.Id;
        var completion = TaskTerminal(hosted, 3, "completed");
        var running = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Running);
        running.StartedAt = LifecycleTime.AddSeconds(taskStartEpoch);
        replacement.Tasks = [running];
        var sdk = new Infrastructure.FakeCopilotClient(original)
        {
            ResumedSession = replacement,
            ReadEventsHandler = (_, _) => Task.FromResult(new EventsReadResult
                { Events = [predecessor, hosted, completion], Cursor = "tail" }),
        };
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        var child = new SubAgent(CopilotSubAgentIdentity.Create("child", "call"), null);
        RegisterLifecycleChild(client, child);
        await EmitObservedAsync(client, original, predecessor);
        await EmitObservedAsync(client, original, head);
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var registeredSession = typeof(CopilotSdkChatClient).GetField("copilotSession", flags)!.GetValue(client)!;
        typeof(CopilotSdkChatClient).GetMethod("InvalidateCopilotSession", flags)!.Invoke(client, [registeredSession]);
        await InvokeEnsureSessionAsync(client);
        Assert.Single(replacement.ResumeSessionCalls);
        var expected = matchingOccurrence ? AgentChatCompletionState.Succeeded : AgentChatCompletionState.Running;
        Assert.Equal(expected, ((IRunningSubAgent)child).CompletionState);
        await EmitObservedAsync(client, replacement, completion);
        await SnapshotAsync(client, replacement, 5, running);
        Assert.Equal(expected, ((IRunningSubAgent)child).CompletionState);
        await SnapshotAsync(client, replacement, 6);
        Assert.Equal(matchingOccurrence, client.IsInvocationTerminal("call"));
        Assert.Equal(expected, ((IRunningSubAgent)child).CompletionState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutionActivity_RejectedStartCannotDisplaceAppliedTerminalEvidence(bool registerAfterDelivery)
    {
        var session = new Infrastructure.FakeCopilotSession();
        var sdk = new Infrastructure.FakeCopilotClient(session);
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        var child = new SubAgent(CopilotSubAgentIdentity.Create("child", "call"), null);
        if (!registerAfterDelivery) RegisterLifecycleChild(client, child);
        var applied = LifecycleStart(epoch: 2);
        var success = TaskTerminal(applied, 3, "completed");
        var stale = LifecycleStart(epoch: 1);
        stale.ParentId = success.Id;
        await EmitObservedAsync(client, session, applied);
        await EmitObservedAsync(client, session, success);
        await EmitObservedAsync(client, session, stale);
        await EmitObservedAsync(client, session, TaskTerminal(stale, 4, "failed"));
        var running = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Running);
        await SnapshotAsync(client, session, 5, running);
        if (registerAfterDelivery) RegisterLifecycleChild(client, child);
        Assert.True(client.IsInvocationTerminal("call"));
        Assert.Equal(AgentChatCompletionState.Succeeded, ((IRunningSubAgent)child).CompletionState);
        await SnapshotAsync(client, session, 6, running);
        Assert.Equal(AgentChatCompletionState.Succeeded, ((IRunningSubAgent)child).CompletionState);
    }

    [Fact]
    public async Task ExecutionActivity_ReplacementDrainsQueuedTerminalAgainstStartupBinding()
    {
        var original = new Infrastructure.FakeCopilotSession();
        var replacement = new Infrastructure.FakeCopilotSession();
        var start = LifecycleStart(epoch: 1);
        var completion = TaskTerminal(start, 2, "completed");
        var later = ActivityStart("later", "", 3);
        later.ParentId = start.Id;
        var running = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Running);
        var reads = 0;
        replacement.ListTasksHandler = _ =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<IReadOnlyList<TaskInfo>>([running]);
        };
        var sdk = new Infrastructure.FakeCopilotClient(original)
        {
            ResumedSession = replacement,
            ReadEventsHandler = (_, _) => Task.FromResult(new EventsReadResult { Events = [start, completion], Cursor = "tail" }),
        };
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        var child = new SubAgent(CopilotSubAgentIdentity.Create("child", "call"), null);
        RegisterLifecycleChild(client, child);
        await EmitObservedAsync(client, original, start);
        await EmitObservedAsync(client, original, later);
        Assert.False(client.IsInvocationTerminal("call"));
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var registeredSession = typeof(CopilotSdkChatClient).GetField("copilotSession", flags)!.GetValue(client)!;
        typeof(CopilotSdkChatClient).GetMethod("InvalidateCopilotSession", flags)!.Invoke(client, [registeredSession]);
        await InvokeEnsureSessionAsync(client);
        Assert.Single(replacement.ResumeSessionCalls);
        Assert.Equal(1, reads);
        Assert.True(client.IsInvocationTerminal("call"));
        await EmitObservedAsync(client, replacement, completion);
        Assert.Equal(2, reads);
        Assert.Equal(AgentChatCompletionState.Succeeded, ((IRunningSubAgent)child).CompletionState);
        replacement.ListTasksHandler = null;
        var next = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Running);
        next.StartedAt = LifecycleTime.AddSeconds(5);
        await SnapshotAsync(client, replacement, 5, next);
        Assert.Equal(AgentChatCompletionState.Running, ((IRunningSubAgent)child).CompletionState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutionActivity_LiveUnboundTerminalSurvivesReplacementAndTaskEviction(bool bindBeforeReplacement)
    {
        var original = new Infrastructure.FakeCopilotSession();
        var replacement = new Infrastructure.FakeCopilotSession();
        var start = LifecycleStart(epoch: 1);
        var completion = new SystemNotificationEvent
        {
            Id = Guid.NewGuid(), ParentId = start.Id, Timestamp = LifecycleTime.AddSeconds(2),
            Data = new()
            {
                Content = "completed task",
                Kind = new SystemNotificationAgentCompleted { AgentId = "task", AgentType = "task", Status = new("completed") },
            },
        };
        var sdk = new Infrastructure.FakeCopilotClient(original)
        {
            ResumedSession = replacement,
            ReadEventsHandler = (_, _) => Task.FromResult(new EventsReadResult { Events = [start, completion], Cursor = "tail" }),
        };
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        var child = new SubAgent(CopilotSubAgentIdentity.Create("child", "call"), null);
        RegisterLifecycleChild(client, child);
        await EmitObservedAsync(client, original, start);
        var running = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Running);
        if (bindBeforeReplacement)
            original.Tasks = [running];
        else
            replacement.Tasks = [running];
        await EmitObservedAsync(client, original, completion);
        Assert.Equal(bindBeforeReplacement, client.IsInvocationTerminal("call"));
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var registeredSession = typeof(CopilotSdkChatClient).GetField("copilotSession", flags)!.GetValue(client)!;
        typeof(CopilotSdkChatClient).GetMethod("InvalidateCopilotSession", flags)!.Invoke(client, [registeredSession]);
        await InvokeEnsureSessionAsync(client);
        Assert.Single(replacement.ResumeSessionCalls);
        Assert.True(client.IsInvocationTerminal("call"));
        await SnapshotAsync(client, replacement, 3);
        Assert.True(client.IsInvocationTerminal("call"));
        Assert.Equal(AgentChatCompletionState.Succeeded, ((IRunningSubAgent)child).CompletionState);
    }

    [Fact]
    public async Task ExecutionActivity_ReplacementUsesTrustedHeadToRepairFirstLiveGap()
    {
        var original = new Infrastructure.FakeCopilotSession();
        var replacement = new Infrastructure.FakeCopilotSession();
        var older = ActivityStart("older", "", 0);
        var a = ActivityStart("a", "", 1);
        a.ParentId = older.Id;
        var b = ActivityStart("b", "", 2);
        b.ParentId = a.Id;
        var c = ActivityFinish(b, 3);
        c.ParentId = b.Id;
        var reads = 0;
        var sdk = new Infrastructure.FakeCopilotClient(original)
        {
            ResumedSession = replacement,
            ReadEventsHandler = (_, _) => Task.FromResult(Interlocked.Increment(ref reads) == 1
                ? new EventsReadResult { Events = [older], Cursor = "a" }
                : new EventsReadResult { Events = [b], Cursor = "b" }),
        };
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        await EmitObservedAsync(client, original, older);
        await EmitObservedAsync(client, original, a);
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var registeredSession = typeof(CopilotSdkChatClient).GetField("copilotSession", flags)!.GetValue(client)!;
        typeof(CopilotSdkChatClient).GetMethod("InvalidateCopilotSession", flags)!.Invoke(client, [registeredSession]);
        await InvokeEnsureSessionAsync(client);
        Assert.Single(replacement.ResumeSessionCalls);
        var updates = new List<AgentInvocationActivity>();
        using var lease = client.ExecutionActivity.SubscribeAndCapture(update => updates.AddRange(update.Invocations));
        await EmitObservedAsync(client, replacement, c);
        Assert.Equal(2, reads);
        Assert.Collection(updates,
            item => { Assert.Equal(b.Id.ToString("N"), item.Key); Assert.Equal(AgentExecutionState.Working, item.State); },
            item => { Assert.Equal(b.Id.ToString("N"), item.Key); Assert.Equal(AgentExecutionState.Idle, item.State); });

        registeredSession = typeof(CopilotSdkChatClient).GetField("copilotSession", flags)!.GetValue(client)!;
        typeof(CopilotSdkChatClient).GetMethod("InvalidateBrokenSession", flags)!.Invoke(client, [registeredSession]);
        original.SessionId = "different-session";
        await InvokeEnsureSessionAsync(client);
        await EmitObservedAsync(client, original, b);
        Assert.Equal(2, reads);
        Assert.Equal(b.Id.ToString("N"), Assert.Single(client.ExecutionActivity.CaptureSnapshot().Invocations).Key);
    }

    [Fact]
    public async Task ExecutionActivity_SameSessionObserverReplacementRecognizesOlderToolPredecessor()
    {
        var original = new Infrastructure.FakeCopilotSession();
        var replacement = new Infrastructure.FakeCopilotSession();
        var replayAttempts = 0;
        var sdk = new Infrastructure.FakeCopilotClient(original)
        {
            ResumedSession = replacement,
            ReadEventsHandler = (_, _) =>
            {
                Interlocked.Increment(ref replayAttempts);
                return Task.FromException<EventsReadResult>(new NotSupportedException("No persisted event replay."));
            },
        };
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        var older = ActivityStart("call", "", 1, "task");
        await EmitObservedAsync(client, original, older);
        await EmitObservedAsync(client, original, ActivityFinish(older, 2));
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var registeredSession = typeof(CopilotSdkChatClient).GetField("copilotSession", flags)!.GetValue(client)!;
        typeof(CopilotSdkChatClient).GetMethod("InvalidateCopilotSession", flags)!.Invoke(client, [registeredSession]);
        await InvokeEnsureSessionAsync(client);
        Assert.Equal(original.SessionId, Assert.Single(replacement.ResumeSessionCalls).SessionId);
        var active = ActivityStart("call", "", 3, "task");
        await EmitObservedAsync(client, replacement, active);
        var late = ActivityFinish(older, 4, success: false);
        late.ParentId = older.Id;
        await EmitObservedAsync(client, replacement, late);
        Assert.Equal(2, replayAttempts);
        Assert.Equal(active.Id.ToString("N"), Assert.Single(client.ExecutionActivity.CaptureSnapshot().Invocations).Key);
        Assert.Equal(1, client.ExecutionActivity.AgentMetadataCounts.PendingSpawns);
        var finish = ActivityFinish(active, 5, success: false);
        finish.ParentId = active.Id;
        await EmitObservedAsync(client, replacement, finish);
        Assert.Empty(client.ExecutionActivity.CaptureSnapshot().Invocations);
        Assert.Equal(0, client.ExecutionActivity.AgentMetadataCounts.PendingSpawns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutionActivity_UnavailablePredecessorReplaySettlesOnlyUnambiguousActiveFailure(bool reused)
    {
        var session = new Infrastructure.FakeCopilotSession();
        var replayAttempts = 0;
        var sdk = new Infrastructure.FakeCopilotClient(session)
        {
            ReadEventsHandler = (_, _) =>
            {
                Interlocked.Increment(ref replayAttempts);
                return Task.FromException<EventsReadResult>(new NotSupportedException("No persisted event replay."));
            },
        };
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        if (reused)
        {
            var earlier = ActivityStart("call", "", 1, "task");
            await EmitObservedAsync(client, session, earlier);
            await EmitObservedAsync(client, session, ActivityFinish(earlier, 2));
            await EmitObservedAsync(client, session, LifecycleStart(epoch: 3));
        }
        var active = ActivityStart("call", "", 4, "task");
        await EmitObservedAsync(client, session, active);
        var failure = ActivityFinish(active, 5, success: false);
        failure.ParentId = Guid.NewGuid();
        await EmitObservedAsync(client, session, failure);
        Assert.Equal(1, replayAttempts);
        Assert.Equal(reused ? 1 : 0, client.ExecutionActivity.AgentMetadataCounts.PendingSpawns);
        Assert.Equal(reused ? 1 : 0, client.ExecutionActivity.CaptureSnapshot().Invocations.Length);
    }

    [Fact]
    public async Task ExecutionActivity_OverlappingHostedStartAdvancesOriginBeforeFirstTurn()
    {
        var session = new Infrastructure.FakeCopilotSession();
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(new Infrastructure.FakeCopilotClient(session)));
        await InvokeEnsureSessionAsync(client);
        var id = CopilotSubAgentIdentity.Create("child", "call");
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = id.Value, AgentDefinition = LifecycleDefinition(),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ClientOverride = new CopilotSubAgentChatClient(), ForegroundScheduler = CreateResumptionForegroundScheduler(),
        });
        var child = new SubAgent(id, chat, null);
        RegisterLifecycleChild(client, child);
        var first = ActivityStart("call", "", 1, "task");
        await EmitObservedAsync(client, session, first);
        await EmitObservedAsync(client, session, ActivityFinish(first, 2));
        await EmitObservedAsync(client, session, LifecycleStart(epoch: 3));
        var next = ActivityStart("next", "", 4, "task");
        await EmitObservedAsync(client, session, next);
        await EmitObservedAsync(client, session, ActivityFinish(next, 5));
        await EmitObservedAsync(client, session, LifecycleStart("next", 6));
        await EmitObservedAsync(client, session, ActivityStart("next-tool", "child", 7));
        AgentExecutionActivity? selected = null;
        using var lease = client.ExecutionActivity.ForAgent("child").SubscribeAndCapture(value => selected = value);
        Assert.Equal(next.Id.ToString("N"), Assert.Single(Assert.Single(selected!.Invocations).Ancestors));
        await EmitObservedAsync(client, session, LifecycleFinish("call", 8));
        Assert.Equal(AgentExecutionState.Working, selected!.Root);
        await EmitObservedAsync(client, session, LifecycleFinish("next", 9));
        Assert.Equal(AgentExecutionState.Idle, selected!.Root);
        Assert.Empty(client.ExecutionActivity.CaptureSnapshot().Invocations);
    }

    [Fact]
    public async Task ExecutionActivity_OlderExplicitFailureCannotStealReusedSpawnRelationships()
    {
        var session = new Infrastructure.FakeCopilotSession();
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(new Infrastructure.FakeCopilotClient(session)));
        await InvokeEnsureSessionAsync(client);
        var old = ActivityStart("call", "", 1, "task");
        await EmitObservedAsync(client, session, old);
        await EmitObservedAsync(client, session, ActivityFinish(old, 2));
        await EmitObservedAsync(client, session, LifecycleStart(epoch: 3));
        var first = ActivityStart("call", "", 4, "task");
        await EmitObservedAsync(client, session, first);
        await EmitObservedAsync(client, session, ActivityFinish(first, 5));
        var current = ActivityStart("call", "", 6, "task");
        await EmitObservedAsync(client, session, current);
        var late = ActivityFinish(old, 7, success: false);
        late.ParentId = old.Id;
        await EmitObservedAsync(client, session, late);
        Assert.Equal(2, client.ExecutionActivity.AgentMetadataCounts.PendingSpawns);
        Assert.Equal(current.Id.ToString("N"), Assert.Single(client.ExecutionActivity.CaptureSnapshot().Invocations).Key);

        await AssertChildAsync("current-child", 8, current);
        await AssertChildAsync("first-child", 10, first);
        await EmitObservedAsync(client, session, ActivityFinish(current, 12));
        var retained = ActivityStart("call", "", 13, "task");
        await EmitObservedAsync(client, session, retained);
        await EmitObservedAsync(client, session, ActivityFinish(retained, 14));
        var rejected = ActivityStart("call", "", 15, "task");
        await EmitObservedAsync(client, session, rejected);
        var unrelated = new AssistantIdleEvent { Id = Guid.NewGuid(), Timestamp = LifecycleTime.AddSeconds(16), Data = new() };
        await EmitObservedAsync(client, session, unrelated);
        var failure = ActivityFinish(rejected, 17, success: false);
        failure.ParentId = unrelated.Id;
        await EmitObservedAsync(client, session, failure);
        Assert.DoesNotContain(client.ExecutionActivity.CaptureSnapshot().Invocations, value => value.Key == rejected.Id.ToString("N"));
        Assert.Equal(1, client.ExecutionActivity.AgentMetadataCounts.PendingSpawns);
        await AssertChildAsync("retained-child", 18, retained);

        async Task AssertChildAsync(string agent, int time, ToolExecutionStartEvent spawn)
        {
            var start = LifecycleStart(epoch: time);
            start.AgentId = agent;
            await EmitObservedAsync(client, session, start);
            var tool = ActivityStart("nested", agent, time + 1);
            await EmitObservedAsync(client, session, tool);
            var invocation = Assert.Single(client.ExecutionActivity.CaptureSnapshot().Invocations.Where(value => value.AgentId == agent));
            Assert.Equal(spawn.Id.ToString("N"), Assert.Single(invocation.Ancestors));
        }
    }

    [Fact]
    public async Task ExecutionActivity_SnapshotCompletionAcceptsCurrentTerminalButNotStaleTerminal()
    {
        var session = new Infrastructure.FakeCopilotSession();
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(new Infrastructure.FakeCopilotClient(session)));
        await InvokeEnsureSessionAsync(client);
        RegisterLifecycleChild(client, new SubAgent(CopilotSubAgentIdentity.Create("child", "call"), null));
        await EmitObservedAsync(client, session, LifecycleStart(epoch: 2));
        await EmitObservedAsync(client, session, new AssistantTurnStartEvent
        {
            Id = Guid.NewGuid(), AgentId = "child", Timestamp = LifecycleTime.AddSeconds(3), Data = new() { TurnId = "turn" },
        });
        AgentExecutionActivity? selected = null;
        using var lease = client.ExecutionActivity.ForAgent("child").SubscribeAndCapture(value => selected = value);
        Assert.Equal(AgentExecutionState.Working, selected!.Root);
        await SnapshotAsync(client, session, 4, LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Completed));
        Assert.True(client.IsInvocationTerminal("call"));
        await EmitObservedAsync(client, session, LifecycleFinish(epoch: 2));
        Assert.Equal(AgentExecutionState.Working, selected!.Root);
        await EmitObservedAsync(client, session, LifecycleFinish(epoch: 5));
        Assert.Equal(AgentExecutionState.Idle, selected!.Root);
    }

    [Fact]
    public void ExecutionActivity_FailedReusedTaskCallRetiresOnlyActiveSpawn()
    {
        var activity = new AgentExecutionActivitySource();
        var first = ActivityStart("call", "", 1, "task");
        activity.Observe(first);
        activity.Observe(ActivityFinish(first, 2));
        var second = ActivityStart("call", "", 3, "task");
        activity.Observe(second);
        Assert.Equal(2, activity.AgentMetadataCounts.PendingSpawns);
        activity.Observe(ActivityFinish(second, 4, success: false));
        Assert.Equal(1, activity.AgentMetadataCounts.PendingSpawns);
        activity.Observe(LifecycleStart(epoch: 5));
        activity.Observe(ActivityStart("child-tool", "child", 6));
        Assert.Equal(first.Id.ToString("N"), Assert.Single(Assert.Single(activity.CaptureSnapshot().Invocations).Ancestors));
    }

    [Fact]
    public async Task ExecutionActivity_ProducerRejectsEvictedReplayButAcceptsUnrelatedOlderStart()
    {
        var session = new Infrastructure.FakeCopilotSession();
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(new Infrastructure.FakeCopilotClient(session)));
        await InvokeEnsureSessionAsync(client);
        var original = ActivityStart("original", "", 1, "task");
        await EmitObservedAsync(client, session, original);
        await EmitObservedAsync(client, session, ActivityFinish(original, 2));
        for (var i = 0; i <= AgentExecutionActivitySource.RetiredCorrelationLimit; i++)
        {
            var start = ActivityStart("filler-" + i, "", 3 + i * 2);
            await EmitObservedAsync(client, session, start);
            await EmitObservedAsync(client, session, ActivityFinish(start, 4 + i * 2));
        }
        var before = client.ExecutionActivity.CaptureSnapshot();
        Assert.Equal(AgentExecutionState.Idle, before.Root);
        await EmitObservedAsync(client, session, original);
        Assert.Equal(before, client.ExecutionActivity.CaptureSnapshot());
        Assert.Equal(1, client.ExecutionActivity.AgentMetadataCounts.PendingSpawns);
        var unrelated = ActivityStart("unrelated", "another-agent", 0);
        await EmitObservedAsync(client, session, unrelated);
        Assert.Equal(unrelated.Id.ToString("N"), Assert.Single(client.ExecutionActivity.CaptureSnapshot().Invocations).Key);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExecutionActivity_HostedFollowUpRestoresProducerOwnedAncestry(bool evict, bool delayedRegistration)
    {
        var session = new Infrastructure.FakeCopilotSession();
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(new Infrastructure.FakeCopilotClient(session)));
        await InvokeEnsureSessionAsync(client);
        var id = CopilotSubAgentIdentity.Create("child", "call");
        var receiver = new CopilotSubAgentChatClient();
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = id.Value, AgentDefinition = LifecycleDefinition(),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ClientOverride = receiver, ForegroundScheduler = CreateResumptionForegroundScheduler(),
        });
        var child = new SubAgent(id, chat, null);
        if (!delayedRegistration) RegisterLifecycleChild(client, child);
        var spawn = ActivityStart("call", "", 0, "task");
        await EmitObservedAsync(client, session, spawn);
        await EmitObservedAsync(client, session, LifecycleStart(epoch: 1));
        await EmitObservedAsync(client, session, ActivityFinish(spawn, 2));
        await EmitObservedAsync(client, session, LifecycleFinish(epoch: 3));
        for (var i = 0; evict && i <= AgentExecutionActivitySource.RetiredCorrelationLimit; i++)
            await EmitObservedAsync(client, session, new SubagentCompletedEvent
            {
                Id = Guid.NewGuid(), AgentId = "unrelated-" + i, Timestamp = LifecycleTime.AddSeconds(4 + i),
                Data = new() { ToolCallId = "other-" + i, AgentName = "other", AgentDisplayName = "Other" },
            });
        if (delayedRegistration) RegisterLifecycleChild(client, child);
        AgentExecutionActivity? selected = null;
        using var lease = client.ExecutionActivity.ForAgent("child").SubscribeAndCapture(value => selected = value);
        Assert.Equal(evict ? AgentExecutionState.Unknown : AgentExecutionState.Idle, selected!.Root);
        await EmitObservedAsync(client, session, new AssistantTurnStartEvent
        {
            Id = Guid.NewGuid(), AgentId = "child", Timestamp = LifecycleTime.AddSeconds(400), Data = new() { TurnId = "follow-up" },
        });
        Assert.Equal(AgentExecutionState.Working, selected!.Root);
        var invocation = ActivityStart("follow-up", "child", 401);
        await EmitObservedAsync(client, session, invocation);
        Assert.Equal(spawn.Id.ToString("N"), Assert.Single(Assert.Single(
            client.ExecutionActivity.CaptureSnapshot().Invocations).Ancestors));
        await EmitObservedAsync(client, session, LifecycleFinish(epoch: 402));
    }

    [Fact]
    public async Task ExecutionActivity_LateTaskFailuresReleaseRetiredOwnerSpawnsWithoutReopening()
    {
        var session = new Infrastructure.FakeCopilotSession();
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(new Infrastructure.FakeCopilotClient(session)));
        await InvokeEnsureSessionAsync(client);
        var starts = Enumerable.Range(0, 300).Select(i => ActivityStart("pending-" + i, "owner", i, "task")).ToArray();
        foreach (var start in starts) await EmitObservedAsync(client, session, start);
        await EmitObservedAsync(client, session, new SubagentCompletedEvent
        {
            Id = Guid.NewGuid(), AgentId = "owner", Timestamp = LifecycleTime.AddSeconds(400),
            Data = new() { ToolCallId = "owner-call", AgentName = "owner", AgentDisplayName = "Owner" },
        });
        Assert.Equal(starts.Length, client.ExecutionActivity.AgentMetadataCounts.PendingSpawns);
        var before = client.ExecutionActivity.CaptureSnapshot();
        foreach (var start in starts) await EmitObservedAsync(client, session, ActivityFinish(start, 401, success: false));
        Assert.Equal(0, client.ExecutionActivity.AgentMetadataCounts.PendingSpawns);
        Assert.Equal(before, client.ExecutionActivity.CaptureSnapshot());
    }

    private static ToolExecutionStartEvent ActivityStart(string call, string agent, int time, string tool = "test")
        => new() { Id = Guid.NewGuid(), AgentId = agent, Timestamp = LifecycleTime.AddSeconds(time),
            Data = new() { ToolCallId = call, ToolName = tool } };

    private static ToolExecutionCompleteEvent ActivityFinish(ToolExecutionStartEvent start, int time, bool success = true)
        => new() { Id = Guid.NewGuid(), AgentId = start.AgentId, Timestamp = LifecycleTime.AddSeconds(time),
            Data = new() { ToolCallId = start.Data.ToolCallId, Success = success } };

    [Fact]
    public async Task ExecutionActivity_ActualSdkSubscription_CapturesThinkingAndExactInvocationSettlement()
    {
        var session = new Infrastructure.FakeCopilotSession();
        var sdk = new Infrastructure.FakeCopilotClient(session);
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        var activity = Assert.IsAssignableFrom<IAgentExecutionActivitySource>(client.GetService(typeof(IAgentExecutionActivitySource)));
        var seen = new List<AgentExecutionActivity>();
        TaskCompletionSource<AgentExecutionActivity>? receipt = null;
        Func<AgentExecutionActivity, bool> expected = _ => false;
        using var subscription = activity.SubscribeAndCapture(value =>
        {
            lock (seen)
            {
                seen.Add(value);
                if (expected(value)) receipt?.TrySetResult(value);
            }
        });
        async Task<AgentExecutionActivity> EmitAsync(SessionEvent value, Func<AgentExecutionActivity, bool> predicate)
        {
            lock (seen)
            {
                expected = predicate;
                receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            session.Emit(value);
            return await receipt.Task;
        }
        var time = DateTimeOffset.Parse("2026-12-19T20:00:00Z");
        var thinking = await EmitAsync(new AssistantReasoningDeltaEvent
        {
            Id = Guid.NewGuid(), Timestamp = time,
            Data = new AssistantReasoningDeltaData { DeltaContent = "synthetic reasoning", ReasoningId = "synthetic" },
        }, value => value.Root == AgentExecutionState.Thinking);
        Assert.Empty(thinking.Invocations);
        await EmitAsync(new AssistantIdleEvent { Id = Guid.NewGuid(), Timestamp = time, Data = new() },
            value => value.Root == AgentExecutionState.Idle);
        var start = new ToolExecutionStartEvent
        {
            Id = Guid.NewGuid(), Timestamp = time.AddSeconds(1),
            Data = new ToolExecutionStartData { ToolCallId = "same-name-one", ToolName = "task" },
        };
        var first = await EmitAsync(start, value => value.Invocations.Any(item => item.CallId == "same-name-one"));
        Assert.Equal(start.Id.ToString("N"), Assert.Single(first.Invocations).Key);
        var secondStart = new ToolExecutionStartEvent
        {
            Id = Guid.NewGuid(), Timestamp = time.AddSeconds(2),
            Data = new ToolExecutionStartData { ToolCallId = "same-name-two", ToolName = "task" },
        };
        await EmitAsync(secondStart, value => value.Invocations.Any(item => item.CallId == "same-name-two"));
        var settled = await EmitAsync(new ToolExecutionCompleteEvent
        {
            Id = Guid.NewGuid(), Timestamp = time.AddSeconds(3),
            Data = new ToolExecutionCompleteData { ToolCallId = "same-name-one", Success = false },
        }, value => value.Invocations.Any(item => item.State == AgentExecutionState.Failed));
        Assert.Equal(first.Invocations[0].Key, Assert.Single(settled.Invocations).Key);
        Assert.Equal(AgentExecutionState.Working, settled.Root);
        AgentExecutionActivity? captured = null;
        using var capture = activity.SubscribeAndCapture(value => captured = value);
        Assert.Equal("same-name-two", Assert.Single(captured!.Invocations).CallId);
        var cancelled = await EmitAsync(new AbortEvent { Id = Guid.NewGuid(), Timestamp = time.AddSeconds(4), Data = new() { Reason = AbortReason.UserInitiated } },
            value => value.Root == AgentExecutionState.Cancelled);
        Assert.Equal(secondStart.Id.ToString("N"), Assert.Single(cancelled.Invocations).Key);
        Assert.Equal(AgentExecutionState.Cancelled, cancelled.Invocations[0].State);
        Assert.Equal(0, session.SendAsyncCallCount);
    }

    [Fact]
    public void ExecutionActivity_ReusedCallIdAndOldProviderEpoch_CannotSettleNewInvocation()
    {
        var source = new AgentExecutionActivitySource();
        var epoch = source.BeginSession();
        var time = DateTimeOffset.Parse("2026-12-19T20:00:00Z");
        ToolExecutionStartEvent Start(int seconds) => new()
        {
            Id = Guid.NewGuid(), Timestamp = time.AddSeconds(seconds),
            Data = new ToolExecutionStartData { ToolCallId = "reused", ToolName = "task" },
        };
        var first = Start(1);
        source.Observe(first, epoch);
        var second = Start(3);
        source.Observe(second, epoch);
        source.Observe(new ToolExecutionCompleteEvent
        {
            Id = Guid.NewGuid(), Timestamp = time.AddSeconds(2),
            Data = new ToolExecutionCompleteData { ToolCallId = "reused", Success = true },
        }, epoch);
        var current = Assert.Single(source.CaptureSnapshot().Invocations);
        Assert.Equal(second.Id.ToString("N"), current.Key);
        var revision = source.CaptureSnapshot().Revision;
        source.Observe(second, epoch);
        Assert.Equal(revision, source.CaptureSnapshot().Revision);
        source.BeginSession();
        source.Observe(Start(4), epoch);
        Assert.Empty(source.CaptureSnapshot().Invocations);
    }

    [Fact]
    public void ExecutionActivity_TurnEndAndChildCancellation_PreserveActualExecutingOwnership()
    {
        var source = new AgentExecutionActivitySource();
        var time = DateTimeOffset.Parse("2026-12-19T20:00:00Z");
        ToolExecutionStartEvent Start(string agent, string call, int seconds) => new()
        {
            Id = Guid.NewGuid(), Timestamp = time.AddSeconds(seconds), AgentId = agent,
            Data = new ToolExecutionStartData { ToolCallId = call, ToolName = "task" },
        };
        source.Observe(Start("", "root-tool", 0));
        source.Observe(new AssistantTurnEndEvent { Id = Guid.NewGuid(), Timestamp = time.AddSeconds(1), Data = new() { TurnId = "synthetic-turn" } });
        Assert.Equal(AgentExecutionState.Working, source.CaptureSnapshot().Root);
        source.Observe(Start("child", "child-tool", 2));
        AgentExecutionActivity? child = null;
        using var subscription = source.ForAgent("child").SubscribeAndCapture(value => child = value);
        source.Observe(new AgentInterruptedEvent { Id = Guid.NewGuid(), Timestamp = time.AddSeconds(3), AgentId = "child",
            Data = new() { Activity = AgentInterruptedActivity.ToolCall, Elapsed = TimeSpan.FromSeconds(1), Turn = 1 } });
        Assert.Equal(AgentExecutionState.Cancelled, child!.Root);
        Assert.Equal("root-tool", Assert.Single(source.CaptureSnapshot().Invocations).CallId);
        Assert.Equal(AgentExecutionState.Working, source.CaptureSnapshot().Root);
        source.Observe(Start("child", "child-restarted", 4));
        source.Observe(new AbortEvent { Id = Guid.NewGuid(), Timestamp = time.AddSeconds(5), Data = new() { Reason = AbortReason.UserInitiated } });
        Assert.Empty(source.CaptureSnapshot().Invocations);
        Assert.Equal(AgentExecutionState.Cancelled, child!.Root);
        Assert.Equal(AgentExecutionState.Cancelled, Assert.Single(child.Invocations).State);
    }

    [Fact]
    public void ExecutionActivity_ReturnedSpawnWithExecutingChild_RetainsOnlyRealAncestorContribution()
    {
        var source = new AgentExecutionActivitySource();
        var time = DateTimeOffset.Parse("2026-12-19T20:00:00Z");
        var parent = new ToolExecutionStartEvent
        {
            Id = Guid.NewGuid(), Timestamp = time,
            Data = new ToolExecutionStartData { ToolCallId = "spawn", ToolName = "task" },
        };
        source.Observe(parent);
        source.Observe(new ToolExecutionCompleteEvent
        {
            Id = Guid.NewGuid(), Timestamp = time.AddSeconds(1),
            Data = new ToolExecutionCompleteData { ToolCallId = "spawn", Success = true },
        });
        FillRetiredCalls(source, time.AddMinutes(1));
        Assert.Equal(1, source.AgentMetadataCounts.PendingSpawns);
        source.Observe(new SubagentStartedEvent
        {
            Id = Guid.NewGuid(), Timestamp = time.AddSeconds(1), AgentId = "child",
            Data = new SubagentStartedData { ToolCallId = "spawn", AgentName = "child", AgentDisplayName = "Child", AgentDescription = "Synthetic child" },
        });
        source.Observe(new ToolExecutionStartEvent
        {
            Id = Guid.NewGuid(), Timestamp = time.AddSeconds(2), AgentId = "child",
            Data = new ToolExecutionStartData { ToolCallId = "child-tool", ToolName = "powershell" },
        });
        source.Observe(new SessionIdleEvent { Id = Guid.NewGuid(), Timestamp = time.AddSeconds(4), Data = new() });
        var snapshot = source.CaptureSnapshot();
        Assert.Equal(AgentExecutionState.Idle, snapshot.Root);
        var child = Assert.Single(snapshot.Invocations);
        Assert.Equal("child-tool", child.CallId);
        Assert.Equal(parent.Id.ToString("N"), Assert.Single(child.Ancestors));
        Assert.Equal(0, source.AgentMetadataCounts.PendingSpawns);
        AgentExecutionActivity? selected = null;
        using var subscription = source.ForAgent("child").SubscribeAndCapture(value => selected = value);
        Assert.Equal(AgentExecutionState.Working, selected!.Root);
        Assert.Equal(child, Assert.Single(selected.Invocations));
    }

    [Fact]
    public void ExecutionActivity_LongSessionBoundsCompletedCorrelations()
    {
        var source = new AgentExecutionActivitySource();
        var time = DateTimeOffset.Parse("2026-12-19T20:00:00Z");
        FillRetiredCalls(source, time);
        Assert.Empty(source.CaptureSnapshot().Invocations);
        Assert.Equal(AgentExecutionActivitySource.RetiredCorrelationLimit, source.CorrelationCount);
        // Retiring unrelated calls cannot discard a real start stamped earlier by another agent.
        source.Observe(new ToolExecutionStartEvent
        {
            Id = Guid.NewGuid(), AgentId = "unrelated", Timestamp = time,
            Data = new ToolExecutionStartData { ToolCallId = "valid", ToolName = "test" },
        });
        Assert.Equal("valid", Assert.Single(source.CaptureSnapshot().Invocations).CallId);
    }

    [Fact]
    public void ExecutionActivity_TerminalAgentChurnRetainsSubscribedStateAndDescendantAncestry()
    {
        var source = new AgentExecutionActivitySource();
        var time = DateTimeOffset.Parse("2026-12-19T20:00:00Z");
        AgentExecutionActivity? selected = null;
        using var subscription = source.ForAgent("parent").SubscribeAndCapture(value => selected = value);
        var parent = Spawn("", "outer", "parent", 0);
        var child = Spawn("parent", "inner", "child", 2);
        End("parent", "outer", 4);
        for (var i = 0; i < AgentExecutionActivitySource.RetiredCorrelationLimit * 3; i++)
        {
            var name = $"agent-{i}";
            Spawn("", name, name, 5 + i * 3);
            End(i % 2 == 0 ? null : name, name, 7 + i * 3);
        }
        Assert.Equal(AgentExecutionState.Idle, selected!.Root);
        Assert.InRange(source.AgentMetadataCounts.Live, 1, 2);
        Assert.InRange(source.AgentMetadataCounts.Terminal, 1, AgentExecutionActivitySource.RetiredCorrelationLimit + 1);
        Assert.Equal(0, source.AgentMetadataCounts.PendingSpawns);
        source.Observe(new ToolExecutionStartEvent
        {
            Id = Guid.NewGuid(), AgentId = "child", Timestamp = time.AddSeconds(3000),
            Data = new ToolExecutionStartData { ToolCallId = "nested", ToolName = "test" },
        });
        Assert.Equal(new[] { parent, child }, Assert.Single(selected!.Invocations).Ancestors.ToArray());

        string Spawn(string owner, string call, string agent, int seconds)
        {
            var start = new ToolExecutionStartEvent
            {
                Id = Guid.NewGuid(), AgentId = owner, Timestamp = time.AddSeconds(seconds),
                Data = new ToolExecutionStartData { ToolCallId = call, ToolName = "task" },
            };
            source.Observe(start);
            source.Observe(new SubagentStartedEvent
            {
                Id = Guid.NewGuid(), AgentId = agent, Timestamp = time.AddSeconds(seconds + 1),
                Data = new SubagentStartedData { ToolCallId = call, AgentName = agent, AgentDisplayName = agent, AgentDescription = "Synthetic" },
            });
            source.Observe(new ToolExecutionCompleteEvent
            {
                Id = Guid.NewGuid(), AgentId = owner, Timestamp = time.AddSeconds(seconds + 1),
                Data = new ToolExecutionCompleteData { ToolCallId = call, Success = true },
            });
            return start.Id.ToString("N");
        }
        void End(string? agent, string call, int seconds) => source.Observe(new SubagentCompletedEvent
        {
            Id = Guid.NewGuid(), AgentId = agent, Timestamp = time.AddSeconds(seconds),
            Data = new SubagentCompletedData { ToolCallId = call, AgentName = call, AgentDisplayName = call },
        });
    }

    private static void FillRetiredCalls(AgentExecutionActivitySource source, DateTimeOffset time)
    {
        for (var i = 0; i < AgentExecutionActivitySource.RetiredCorrelationLimit * 4; i++)
        {
            var call = $"retired-{i}";
            source.Observe(new ToolExecutionStartEvent
            {
                Id = Guid.NewGuid(), Timestamp = time.AddSeconds(2 * i),
                Data = new ToolExecutionStartData { ToolCallId = call, ToolName = "test" },
            });
            source.Observe(new ToolExecutionCompleteEvent
            {
                Id = Guid.NewGuid(), Timestamp = time.AddSeconds(2 * i + 1),
                Data = new ToolExecutionCompleteData { ToolCallId = call, Success = true },
            });
        }
    }
}
