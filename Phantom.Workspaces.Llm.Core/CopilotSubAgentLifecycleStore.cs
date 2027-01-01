namespace Phantom.Workspaces.Llm;

internal enum CopilotSubAgentLifecycleLayer { Invocation, Task, Session }
internal sealed record CopilotSubAgentCapabilities(
    string? ExecutionMode = null, bool? MultiTurn = null, string? ParentTaskId = null, string? Model = null);

internal sealed record ApplySubAgentStateRequest(
    string ChatKey,
    CopilotSubAgentLifecycleLayer Layer,
    string State,
    string? AgentId = null,
    string? TaskId = null,
    string? InvocationToolCallId = null,
    long? StatusRevision = null,
    Guid? EventId = null,
    Guid? ParentEventId = null,
    DateTimeOffset? ObservedAt = null,
    long? ExecutionBoundary = null,
    DateTimeOffset? TaskStartedAt = null,
    bool ContinuesExecution = false);

/// <summary>Tracks reusable chat state separately from one-shot invocations and background tasks.</summary>
internal sealed class CopilotSubAgentLifecycleStore
{
    internal static AgentChatCompletionState ToCompletionState(string state) => state switch
    {
        "running" or "working" or "waiting" or "attention" => AgentChatCompletionState.Running,
        "failed" or "cancelled" => AgentChatCompletionState.Failed,
        "unknown" => AgentChatCompletionState.Unknown,
        _ => AgentChatCompletionState.Succeeded,
    };
    private readonly Dictionary<string, (string State, long? Revision)> sessions = new(StringComparer.Ordinal);
    private sealed record TaskOccurrence(string Chat, string State, string? Invocation,
        DateTimeOffset? StartedAt, long? InvocationGeneration, bool Settled = false);
    private readonly record struct InvocationOccurrence(string Chat, string State, long Generation,
        DateTimeOffset? Timestamp, DateTimeOffset? StartedAt, Guid? HostedStart,
        (long Generation, DateTimeOffset HostedAt)? ProvisionalPredecessor = null);
    private readonly Dictionary<string, TaskOccurrence> tasks = new(StringComparer.Ordinal);
    // Snapshot membership is not execution history: retained task IDs can resume after eviction.
    private readonly Dictionary<string, TaskOccurrence> taskHistory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InvocationOccurrence> invocations = new(StringComparer.Ordinal);
    private readonly HashSet<string> sessionSupersededByTask = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> lastNonrunningTaskStates = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> events = [];
    private readonly Dictionary<string, CopilotSubAgentCapabilities> capabilities = new(StringComparer.Ordinal);
    internal long Generation { get; private set; }
    internal long ReserveGeneration() => ++this.Generation;
    internal void Configure(string chatKey, CopilotSubAgentCapabilities value)
    {
        var old = this.capabilities.GetValueOrDefault(chatKey);
        this.capabilities[chatKey] = new(value.ExecutionMode ?? old?.ExecutionMode,
            value.MultiTurn ?? old?.MultiTurn, value.ParentTaskId ?? old?.ParentTaskId, value.Model ?? old?.Model);
    }

    internal CopilotSubAgentCapabilities? Capabilities(string chatKey) => this.capabilities.GetValueOrDefault(chatKey);
    internal string? CurrentInvocationId(string chatKey) => this.invocations.Where(i => i.Value.Chat == chatKey)
        .OrderByDescending(i => i.Value.Generation).Select(i => i.Key).FirstOrDefault();

    internal bool Apply(ApplySubAgentStateRequest request)
    {
        if (request.EventId is { } id && !this.events.Add(id)) return false;
        switch (request.Layer)
        {
            case CopilotSubAgentLifecycleLayer.Session:
                if (this.sessions.TryGetValue(request.ChatKey, out var old)
                    && old.Revision is { } revision
                    && (request.StatusRevision is not { } incoming || incoming <= revision))
                    return false;
                this.sessions[request.ChatKey] = (request.State, request.StatusRevision);
                if (request.State is "done" or "idle" && request.ExecutionBoundary is { } boundary)
                    this.RetireUnresolvedInvocations(request.ChatKey, boundary);
                break;
            case CopilotSubAgentLifecycleLayer.Task:
                if (string.IsNullOrEmpty(request.TaskId)) return false;
                if (request.ExecutionBoundary is { } taskBoundary && taskBoundary < this.Generation) return false;
                this.taskHistory.TryGetValue(request.TaskId, out var oldTask);
                var sameBinding = oldTask is not null && oldTask.Chat == request.ChatKey &&
                    oldTask.Invocation == request.InvocationToolCallId;
                var sameStart = sameBinding && oldTask!.StartedAt is { } && oldTask.StartedAt == request.TaskStartedAt;
                var currentGeneration = this.InvocationGeneration(request.InvocationToolCallId);
                var settledBinding = sameBinding && oldTask!.Settled;
                var settledCurrent = settledBinding && currentGeneration == oldTask!.InvocationGeneration;
                if (sameBinding && oldTask!.StartedAt > request.TaskStartedAt) return false;
                if (settledBinding && (request.TaskStartedAt is null ||
                    sameStart && (!settledCurrent || request.State == "running"))) return false;
                var newerTerminal = sameBinding && request.TaskStartedAt > oldTask!.StartedAt &&
                    (IsTerminal(request.State) || request.State == "idle");
                if (newerTerminal && request.InvocationToolCallId is { Length: > 0 } finishedCall)
                {
                    var currentCall = this.CurrentInvocationId(request.ChatKey);
                    if (currentCall is not null && currentCall != finishedCall) return false;
                    // This occurrence can finish entirely between polls. Do not refine the previous invocation.
                    if (currentGeneration == oldTask!.InvocationGeneration)
                        this.invocations[finishedCall] = new(request.ChatKey,
                            request.State == "idle" ? "completed" : request.State,
                            ++this.Generation, request.TaskStartedAt, request.TaskStartedAt, null);
                    else if (currentCall is null || this.invocations[finishedCall].StartedAt is not { } currentStart ||
                        request.TaskStartedAt < currentStart)
                        return false;
                }
                var resuming = request.State == "running" && oldTask is not null && oldTask.State != "running";
                if (request.State == "running")
                {
                    if (resuming)
                    {
                        this.Generation++;
                        if (request.InvocationToolCallId is { Length: > 0 } resumedInvocation)
                        {
                            this.invocations.TryGetValue(resumedInvocation, out var priorInvocation);
                            if (priorInvocation.State != "running")
                                this.invocations[resumedInvocation] = new(request.ChatKey, "running", this.Generation,
                                    request.ObservedAt ?? priorInvocation.Timestamp,
                                    request.TaskStartedAt ?? request.ObservedAt, null);
                        }
                    }
                    this.sessionSupersededByTask.Remove(request.ChatKey);
                    this.lastNonrunningTaskStates.Remove(request.ChatKey);
                }
                else if (request.State == "idle" || IsTerminal(request.State))
                {
                    var outcome = request.State;
                    if (outcome is "idle" or "completed"
                        && request.InvocationToolCallId is { } knownId
                        && this.invocations.TryGetValue(knownId, out var known)
                        && known.State is "failed" or "cancelled")
                        outcome = known.State;
                    var taskGeneration = this.InvocationGeneration(request.InvocationToolCallId) ?? 0;
                    if (request.InvocationToolCallId is null
                        || !this.invocations.Values.Any(i => i.Chat == request.ChatKey && i.Generation > taskGeneration))
                    {
                        this.sessionSupersededByTask.Add(request.ChatKey);
                        this.lastNonrunningTaskStates[request.ChatKey] = outcome;
                    }
                    if (request.State == "idle" && request.InvocationToolCallId is { Length: > 0 } toolCallId)
                        this.Apply(new(request.ChatKey, CopilotSubAgentLifecycleLayer.Invocation,
                            "completed", InvocationToolCallId: toolCallId));
                    if (this.sessions.TryGetValue(request.ChatKey, out var session))
                        this.sessions[request.ChatKey] = ("done", session.Revision);
                }
                this.tasks[request.TaskId] = settledCurrent && sameStart
                    ? oldTask! with { State = request.State }
                    : new(request.ChatKey, request.State, request.InvocationToolCallId, request.TaskStartedAt,
                        sameStart && !resuming && oldTask!.InvocationGeneration is { } priorGeneration
                            ? priorGeneration : this.InvocationGeneration(request.InvocationToolCallId), Settled: newerTerminal);
                this.taskHistory[request.TaskId] = this.tasks[request.TaskId];
                break;
            case CopilotSubAgentLifecycleLayer.Invocation:
                if (string.IsNullOrEmpty(request.InvocationToolCallId)) return false;
                if (request.State == "running" && request.ObservedAt is { } startTime
                    && this.invocations.Values.Any(i => i.Chat == request.ChatKey && i.Timestamp > startTime))
                    return false;
                this.invocations.TryGetValue(request.InvocationToolCallId, out var previous);
                if (previous.Timestamp is { } timestamp
                    && request.ObservedAt is { } incomingTime && incomingTime < timestamp) return false;
                var refinesSuccess = previous.State is "completed" or "done"
                    && request.State is "failed" or "cancelled";
                if (IsTerminal(previous.State) && !refinesSuccess && (request.State != "running"
                    || request.ObservedAt is null || request.ObservedAt <= previous.Timestamp)) return false;
                var generation = request.State == "running"
                    ? request.ExecutionBoundary ?? ++this.Generation : previous.Generation;
                if (request.State != "running") this.Generation++;
                if (request.State == "running")
                {
                    var hostedStart = request.ExecutionBoundary is not null ? request.EventId : null;
                    // Turn events advance the staleness clock, not the start of an already-running execution.
                    var startedAt = request.ContinuesExecution && previous.Chat == request.ChatKey && previous.State == "running"
                        ? previous.StartedAt ?? request.ObservedAt : request.ObservedAt;
                    (long, DateTimeOffset)? provisional = hostedStart is not null && request.ObservedAt is { } hostedAt &&
                        previous.Chat == request.ChatKey && previous.State == "running" && previous.HostedStart is null
                        ? (previous.Generation, hostedAt) : null;
                    this.invocations[request.InvocationToolCallId] =
                        new(request.ChatKey, request.State, generation, request.ObservedAt ?? previous.Timestamp,
                            startedAt, hostedStart, provisional);
                }
                else
                    this.invocations[request.InvocationToolCallId] = previous with
                    { Chat = request.ChatKey, State = request.State, Timestamp = request.ObservedAt ?? previous.Timestamp };
                if (request.State == "running")
                {
                    this.sessionSupersededByTask.Remove(request.ChatKey);
                    this.lastNonrunningTaskStates.Remove(request.ChatKey);
                }
                else if (IsTerminal(request.State))
                {
                    if (!this.invocations.Values.Any(i => i.Chat == request.ChatKey && i.Generation > generation))
                    {
                        this.sessionSupersededByTask.Add(request.ChatKey);
                        this.lastNonrunningTaskStates[request.ChatKey] = request.State;
                    }
                    this.UpdateInvocationTasks(request.ChatKey, request.InvocationToolCallId, request.State);
                }
                break;
        }
        return true;
    }

    internal void ReplaceTasks(IEnumerable<ApplySubAgentStateRequest> snapshot, long? executionBoundary = null)
    {
        if (executionBoundary is { } boundary && boundary < this.Generation) return;
        var current = snapshot.ToArray();
        var present = current.Select(t => t.TaskId).ToHashSet(StringComparer.Ordinal);
        foreach (var removed in this.tasks.Keys.Where(id => !present.Contains(id)).ToArray())
            this.tasks.Remove(removed);
        foreach (var task in current)
        {
            if (this.Apply(task) && IsTerminal(task.State) && task.InvocationToolCallId is { Length: > 0 } toolCallId)
                this.Apply(new(task.ChatKey, CopilotSubAgentLifecycleLayer.Invocation,
                    task.State, InvocationToolCallId: toolCallId));
        }
    }

    internal bool IsInvocationTerminal(string invocationId) =>
        this.invocations.TryGetValue(invocationId, out var invocation) && IsTerminal(invocation.State);

    internal bool HasInvocation(string invocationId) => this.invocations.ContainsKey(invocationId);

    internal long? AppliedHostedStartGeneration(string call, Guid start) =>
        this.invocations.TryGetValue(call, out var invocation) && invocation.HostedStart == start
            ? invocation.Generation : null;

    internal bool MatchOrAdoptTaskOccurrence(string taskId, string chatKey, string call, long generation, DateTimeOffset observedAt)
    {
        if (!this.taskHistory.TryGetValue(taskId, out var task) || task.Chat != chatKey || task.Invocation != call ||
            task.StartedAt is not { } started || started > observedAt)
            return false;
        if (task.InvocationGeneration == generation) return true;
        // Only the current dated Running row can be transferred from the displaced provisional
        // generation, and only inside the execution interval proven by the hosted event pair.
        if (!this.invocations.TryGetValue(call, out var invocation) || invocation.Generation != generation ||
            invocation.ProvisionalPredecessor is not { } predecessor || task.InvocationGeneration != predecessor.Generation ||
            started < predecessor.HostedAt || task.Settled || task.State != "running" || !this.tasks.ContainsKey(taskId))
            return false;
        this.taskHistory[taskId] = this.tasks[taskId] = task with { InvocationGeneration = generation };
        return true;
    }

    internal void RecordTaskNotificationSettlement(string taskId)
    {
        if (this.taskHistory.TryGetValue(taskId, out var task))
        {
            var settled = task with { Settled = true };
            this.taskHistory[taskId] = settled;
            if (this.tasks.ContainsKey(taskId)) this.tasks[taskId] = settled;
        }
    }

    internal bool HasInvocationOutcome(string chatKey, string invocationId, string state) =>
        this.invocations.TryGetValue(invocationId, out var invocation) &&
        invocation.Chat == chatKey && invocation.State == state;

    internal string? LastNonrunningTaskState(string chatKey) =>
        this.lastNonrunningTaskStates.GetValueOrDefault(chatKey);

    internal void RemoveSession(string chatKey, long? executionBoundary = null)
    {
        if (this.sessions.TryGetValue(chatKey, out var previous))
        {
            this.sessions[chatKey] = ("done", previous.Revision);
            if (executionBoundary is { } boundary)
                this.RetireUnresolvedInvocations(chatKey, boundary);
        }
    }

    private void RetireUnresolvedInvocations(string chatKey, long boundary)
    {
        if (this.tasks.Values.Any(t => t.Chat == chatKey && IsTaskActive(t.State))) return;
        foreach (var invocation in this.invocations.Where(i => i.Value.Chat == chatKey
                     && i.Value.State == "running" && i.Value.Generation <= boundary).ToArray())
        {
            this.invocations[invocation.Key] = invocation.Value with { State = "unknown" };
            // Retirement ends execution even when the last running task row was evicted.
            // Keep its durable state aligned so reuse opens a new generation and receiver.
            this.UpdateInvocationTasks(chatKey, invocation.Key, "unknown");
            this.sessionSupersededByTask.Add(chatKey);
        }
    }

    private void UpdateInvocationTasks(string chatKey, string invocationId, string state)
    {
        foreach (var task in this.tasks.Where(t => t.Value.Chat == chatKey
                     && t.Value.Invocation == invocationId).ToArray())
            this.tasks[task.Key] = task.Value with { State = state };
        foreach (var task in this.taskHistory.Where(t => t.Value.Chat == chatKey
                     && t.Value.Invocation == invocationId).ToArray())
            this.taskHistory[task.Key] = task.Value with { State = state };
    }

    internal bool CanFinishInvocation(string chatKey, string? invocationId, DateTimeOffset? timestamp)
    {
        var current = this.invocations.Where(i => i.Value.Chat == chatKey)
            .OrderByDescending(i => i.Value.Generation).FirstOrDefault();
        return current.Key is null || current.Key == invocationId
            && (current.Value.Timestamp is null || timestamp >= current.Value.Timestamp);
    }

    internal long? InvocationGeneration(string? invocationId) =>
        invocationId is not null && this.invocations.TryGetValue(invocationId, out var value) ? value.Generation : null;

    internal bool IsActive(string chatKey)
    {
        if (this.tasks.Values.Any(t => t.Chat == chatKey && IsTaskActive(t.State))) return true;
        if (this.invocations.Values.Any(i => i.Chat == chatKey && i.State == "running")) return true;
        return !this.sessionSupersededByTask.Contains(chatKey)
            && this.sessions.TryGetValue(chatKey, out var session)
            && session.State is "working" or "waiting" or "attention";
    }

    internal string Project(string chatKey)
    {
        if (this.IsActive(chatKey)) return "running";
        if (this.lastNonrunningTaskStates.TryGetValue(chatKey, out var outcome)) return outcome;
        return this.invocations.Values.Any(i => i.Chat == chatKey && i.State == "unknown")
            ? "unknown" : "completed";
    }

    private static bool IsTaskActive(string state) => state == "running";
    private static bool IsTerminal(string state) => state is "done" or "completed" or "failed" or "cancelled";
}
