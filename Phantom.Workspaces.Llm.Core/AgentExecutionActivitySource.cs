using System.Collections.Immutable;
using GitHub.Copilot;

namespace Phantom.Workspaces.Llm;

internal enum AgentExecutionState { Unknown, Idle, Working, Thinking, Waiting, Failed, Cancelled, WaitingForApproval, WaitingForInput }

internal sealed record AgentInvocationActivity(
    string Key, string AgentId, string CallId, AgentExecutionState State, ImmutableArray<string> Ancestors);

internal sealed record AgentExecutionActivity(
    string Epoch, long Revision, bool Reset, AgentExecutionState Root,
    ImmutableArray<AgentInvocationActivity> Invocations);

internal interface IAgentExecutionActivitySource
{
    IDisposable SubscribeAndCapture(Action<AgentExecutionActivity> accept);
}

internal enum ToolPredecessor { None, Unknown, MissingUnique, SameCall, Unrelated }

/// <summary>Ephemeral SDK execution authority. History, result presence and queue occupancy are not inputs.</summary>
internal sealed class AgentExecutionActivitySource : IAgentExecutionActivitySource
{
    internal const string InvocationProperty = "copilot.sdk.execution-occurrence";
    private readonly object gate = new();
    private readonly Dictionary<string, AgentInvocationActivity> invocations = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Agent, string Call), (string Key, DateTimeOffset Started)> calls = [];
    internal const int RetiredCorrelationLimit = 256;
    private readonly Dictionary<string, List<SpawnCorrelation>> spawns = new(StringComparer.Ordinal);
    private sealed record SpawnCorrelation(AgentInvocationActivity Invocation, DateTimeOffset Started, ImmutableArray<string> AgentChain);
    private readonly LinkedList<(string Agent, string Call)> retiredOrder = [];
    private readonly Dictionary<(string Agent, string Call), LinkedListNode<(string Agent, string Call)>> retired = [];
    private readonly Queue<(string Agent, DateTimeOffset Ended)> terminalOrder = [];
    private readonly Dictionary<string, (DateTimeOffset Ended, AgentExecutionState State)> terminals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> executingCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AgentExecutionState> processing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ImmutableArray<string>> parents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ImmutableArray<string>> parentAgents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Call, DateTimeOffset Started)> childOrigins = new(StringComparer.Ordinal);
    internal sealed record HostedRoute(string Epoch, string Call, DateTimeOffset Started,
        ImmutableArray<string> Ancestors, ImmutableArray<string> AgentChain);
    private readonly Dictionary<string, AgentExecutionState> roots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> rootTimes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> boundaries = new(StringComparer.Ordinal);
    private readonly List<(string Agent, Action<AgentExecutionActivity> Accept)> subscribers = [];
    private string epoch = Guid.NewGuid().ToString("N");
    private long revision;
    private DateTimeOffset boundary = DateTimeOffset.MinValue;

    internal static string InvocationKey(ToolExecutionStartEvent start)
        => start.Id != Guid.Empty ? start.Id.ToString("N")
            : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes((start.AgentId ?? "") + ":" + start.Data.ToolCallId + ":" +
                    start.Timestamp.UtcTicks)))[..32].ToLowerInvariant();

    public IDisposable SubscribeAndCapture(Action<AgentExecutionActivity> accept) => this.Subscribe("", accept);
    internal IAgentExecutionActivitySource ForAgent(string agent) => new Scoped(this, agent);
    private sealed class Scoped(AgentExecutionActivitySource owner, string agent) : IAgentExecutionActivitySource
    {
        public IDisposable SubscribeAndCapture(Action<AgentExecutionActivity> accept) => owner.Subscribe(agent, accept);
    }
    private sealed class Subscription(Action dispose) : IDisposable
    {
        private Action? dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref this.dispose, null)?.Invoke();
    }

    private IDisposable Subscribe(string agent, Action<AgentExecutionActivity> accept)
    {
        lock (this.gate)
        {
            this.subscribers.Add((agent, accept));
            try { accept(this.Capture(agent)); }
            catch { this.subscribers.Remove((agent, accept)); throw; }
        }
        return new Subscription(() =>
        {
            lock (this.gate)
            {
                this.subscribers.Remove((agent, accept));
                if (!this.subscribers.Any(item => item.Agent == agent) && !this.terminalOrder.Any(item => item.Agent == agent))
                    this.terminals.Remove(agent);
            }
        });
    }

    private AgentExecutionActivity Capture(string agent)
        => new(this.epoch, this.revision, true, this.ReadRoot(agent),
            this.invocations.Values.Where(value => this.BelongsTo(value, agent)).ToImmutableArray());

    private bool BelongsTo(AgentInvocationActivity value, string agent)
        => agent.Length == 0 || value.AgentId == agent ||
            this.parentAgents.TryGetValue(value.AgentId, out var chain) && chain.Contains(agent);

    internal AgentExecutionActivity CaptureSnapshot() { lock (this.gate) return this.Capture(""); }

    internal HostedRoute? CaptureHostedRoute(string agent, string epoch)
    {
        lock (this.gate)
            return this.epoch == epoch && this.childOrigins.TryGetValue(agent, out var origin)
                ? new(epoch, origin.Call, origin.Started, this.parents.GetValueOrDefault(agent, []),
                    this.parentAgents.GetValueOrDefault(agent, []))
                : null;
    }

    internal void ReopenHosted(string agent, string call, AssistantTurnStartEvent turn, string epoch, HostedRoute? route)
    {
        lock (this.gate)
        {
            if (this.epoch != epoch) return;
            this.terminals.Remove(agent);
            this.childOrigins[agent] = (call, turn.Timestamp);
            if (route is not null && route.Epoch == epoch)
            {
                this.parents[agent] = route.Ancestors;
                this.parentAgents[agent] = route.AgentChain;
            }
            this.Observe(turn, epoch, agent);
        }
    }
    internal int CorrelationCount { get { lock (this.gate) return this.calls.Count; } }
    internal (int Live, int Terminal, int PendingSpawns) AgentMetadataCounts
    {
        get
        {
            lock (this.gate) return (this.roots.Keys.Concat(this.childOrigins.Keys).Distinct().Count(),
                this.terminals.Count, this.spawns.Values.Sum(entries => entries.Count));
        }
    }

    private AgentExecutionState ReadRoot(string agent)
        => this.roots.TryGetValue(agent, out var state) ? state : this.terminals.GetValueOrDefault(agent).State;

    private void RetireAgent(string agent, DateTimeOffset ended, AgentExecutionState state)
    {
        this.parents.Remove(agent); this.parentAgents.Remove(agent);
        this.childOrigins.Remove(agent);
        this.roots.Remove(agent); this.rootTimes.Remove(agent); this.boundaries.Remove(agent);
        this.processing.Remove(agent); this.executingCounts.Remove(agent);
        this.terminals[agent] = (ended, state);
        this.terminalOrder.Enqueue((agent, ended));
        while (this.terminalOrder.Count > RetiredCorrelationLimit)
        {
            var oldest = this.terminalOrder.Dequeue();
            if (this.terminals.TryGetValue(oldest.Agent, out var terminal) && terminal.Ended == oldest.Ended
                && !this.subscribers.Any(subscriber => subscriber.Agent == oldest.Agent))
                this.terminals.Remove(oldest.Agent);
        }
    }

    private void RetireCorrelation(string agent, string call)
    {
        var address = (agent, call);
        if (this.retired.ContainsKey(address)) return;
        this.retired.Add(address, this.retiredOrder.AddLast(address));
        if (this.retired.Count <= RetiredCorrelationLimit) return;
        var oldest = this.retiredOrder.First!;
        this.retiredOrder.RemoveFirst();
        this.retired.Remove(oldest.Value);
        this.calls.Remove(oldest.Value);
    }

    internal string BeginSession(AgentExecutionState state = AgentExecutionState.Unknown)
    {
        lock (this.gate)
        {
            this.epoch = Guid.NewGuid().ToString("N");
            this.revision = 0;
            this.boundary = DateTimeOffset.MinValue;
            this.retired.Clear(); this.retiredOrder.Clear();
            this.terminals.Clear(); this.terminalOrder.Clear();
            this.invocations.Clear(); this.calls.Clear(); this.spawns.Clear(); this.executingCounts.Clear(); this.processing.Clear();
            this.parents.Clear(); this.parentAgents.Clear(); this.childOrigins.Clear();
            this.roots.Clear(); this.rootTimes.Clear(); this.boundaries.Clear();
            this.roots[""] = state;
            foreach (var (agent, accept) in this.subscribers.ToArray()) accept(this.Capture(agent));
            return this.epoch;
        }
    }

    internal void Observe(SessionEvent value, string? expectedEpoch = null, string? hostedAgent = null,
        (ToolPredecessor Kind, Guid? UniqueStart) toolPredecessor = default)
    {
        lock (this.gate)
        {
            if (expectedEpoch is not null && this.epoch != expectedEpoch) return;
            var agent = hostedAgent ?? value.AgentId ?? "";
            string? failedSpawnKey = null;
            if (value is ToolExecutionCompleteEvent { Data.Success: false } failure &&
                failure.Data.ToolCallId is { } failedCall)
            {
                this.spawns.TryGetValue(failedCall, out var candidates);
                this.calls.TryGetValue((agent, failedCall), out var activeCall);
                var predecessorKey = failure.ParentId?.ToString("N");
                var hasActiveOccurrence = activeCall.Key is not null && activeCall.Started <= failure.Timestamp &&
                    this.invocations.ContainsKey(activeCall.Key);
                if (toolPredecessor.Kind == ToolPredecessor.MissingUnique &&
                    (!hasActiveOccurrence || toolPredecessor.UniqueStart?.ToString("N") != activeCall.Key)) return;
                if (toolPredecessor.Kind == ToolPredecessor.SameCall && predecessorKey != activeCall.Key)
                {
                    // An explicit older occurrence can settle only its own still-pending relationship.
                    candidates?.RemoveAll(candidate => candidate.Invocation.Key == predecessorKey &&
                        candidate.Started <= failure.Timestamp);
                    if (candidates?.Count == 0) this.spawns.Remove(failedCall);
                    return;
                }
                if (predecessorKey is not null && toolPredecessor.Kind is ToolPredecessor.Unknown or ToolPredecessor.None &&
                    predecessorKey != activeCall.Key &&
                    candidates?.Any(candidate => candidate.Invocation.Key == predecessorKey) != true) return;
                if (candidates is not null)
                {
                    var matches = candidates.Where(candidate => candidate.Invocation.AgentId == agent &&
                        candidate.Started <= failure.Timestamp);
                    var match = predecessorKey is not null
                        ? matches.FirstOrDefault(candidate => candidate.Invocation.Key == predecessorKey) : null;
                    if (match is null && hasActiveOccurrence)
                        match = matches.FirstOrDefault(candidate => candidate.Invocation.Key == activeCall.Key);
                    else if (match is null)
                    {
                        var eligible = matches.Take(2).ToArray();
                        if (eligible.Length == 1) match = eligible[0];
                    }
                    if (match is not null)
                    {
                        failedSpawnKey = match.Invocation.Key;
                        candidates.Remove(match);
                    }
                    if (candidates.Count == 0) this.spawns.Remove(failedCall);
                }
            }
            var endedCall = value switch
            {
                SubagentCompletedEvent completed => completed.Data.ToolCallId,
                SubagentFailedEvent failed => failed.Data.ToolCallId,
                _ => null,
            };
            if (agent.Length == 0 && !string.IsNullOrEmpty(endedCall))
            {
                // The SDK can omit AgentId on a terminal. Only infer a unique
                // live child whose own start precedes the terminal.
                var matches = this.childOrigins.Where(pair => pair.Value.Call == endedCall &&
                    pair.Value.Started <= value.Timestamp).Take(2).ToArray();
                if (matches.Length > 1) return;
                if (matches.Length == 1) agent = matches[0].Key;
            }
            if (this.terminals.TryGetValue(agent, out var terminal) &&
                (value is not SubagentStartedEvent || value.Timestamp <= terminal.Ended)) return;
            var previous = this.ReadRoot(agent);
            var scopedRootChanged = false;
            var changed = ImmutableArray.CreateBuilder<AgentInvocationActivity>();
            AgentExecutionState? root = null;
            switch (value)
            {
                case ToolExecutionStartEvent start:
                    if (start.Timestamp < this.boundary ||
                        start.Timestamp < this.boundaries.GetValueOrDefault(agent) ||
                        string.IsNullOrEmpty(start.Data.ToolCallId)) return;
                    var key = InvocationKey(start);
                    if (this.invocations.ContainsKey(key)) return;
                    if (this.calls.TryGetValue((agent, start.Data.ToolCallId), out var prior))
                    {
                        if (start.Timestamp <= prior.Started) return;
                        if (this.retired.Remove((agent, start.Data.ToolCallId), out var retiredNode))
                            this.retiredOrder.Remove(retiredNode);
                        if (this.invocations.Remove(prior.Key, out var old))
                        {
                            if (IsExecuting(old.State)) this.executingCounts[agent] = this.executingCounts.GetValueOrDefault(agent) - 1;
                            changed.Add(old with { State = AgentExecutionState.Idle });
                        }
                    }
                    var invocation = new AgentInvocationActivity(key, agent, start.Data.ToolCallId,
                        AgentExecutionState.Working, this.parents.GetValueOrDefault(agent, []));
                    this.calls[(agent, start.Data.ToolCallId)] = (key, start.Timestamp);
                    // A returned provider task may still owe a child-start event. Ordinary
                    // completion deduplication does not own this outstanding relationship.
                    if (string.Equals(start.Data.ToolName, "task", StringComparison.Ordinal))
                    {
                        if (!this.spawns.TryGetValue(invocation.CallId, out var entries))
                            this.spawns[invocation.CallId] = entries = [];
                        entries.Add(new(invocation, start.Timestamp, this.parentAgents.GetValueOrDefault(agent, []).Add(agent)));
                    }
                    this.invocations[key] = invocation;
                    this.executingCounts[agent] = this.executingCounts.GetValueOrDefault(agent) + 1;
                    changed.Add(invocation);
                    root = AgentExecutionState.Working;
                    break;
                case ToolExecutionCompleteEvent complete:
                    if (!this.calls.TryGetValue((agent, complete.Data.ToolCallId ?? ""), out var current) ||
                        failedSpawnKey is not null && failedSpawnKey != current.Key ||
                        complete.Timestamp < current.Started || !this.invocations.Remove(current.Key, out var active)) return;
                    if (IsExecuting(active.State)) this.executingCounts[agent] = this.executingCounts.GetValueOrDefault(agent) - 1;
                    this.RetireCorrelation(active.AgentId, active.CallId);
                    changed.Add(active with { State = complete.Data.Success ? AgentExecutionState.Idle : AgentExecutionState.Failed });
                    // Completing a foreground spawn does not keep that invocation executing.
                    root = this.processing.GetValueOrDefault(agent) is AgentExecutionState.Working or AgentExecutionState.Thinking
                        ? this.processing[agent] : this.executingCounts.GetValueOrDefault(agent) > 0
                            ? AgentExecutionState.Working : AgentExecutionState.Idle;
                    break;
                case SubagentStartedEvent started when !string.IsNullOrEmpty(started.AgentId):
                    this.terminals.Remove(agent);
                    var hasOrigin = this.childOrigins.TryGetValue(agent, out var previousOrigin);
                    if (!hasOrigin || hostedAgent is not null && started.Timestamp >= previousOrigin.Started)
                    {
                        this.childOrigins[agent] = (started.Data.ToolCallId, started.Timestamp);
                        if (this.TakeSpawn(started.Data.ToolCallId, started.Timestamp) is { } spawn)
                        {
                            this.parents[agent] = spawn.Invocation.Ancestors.Add(spawn.Invocation.Key);
                            this.parentAgents[agent] = spawn.AgentChain;
                        }
                        else if (!hasOrigin || previousOrigin.Call != started.Data.ToolCallId)
                        {
                            this.parents.Remove(agent);
                            this.parentAgents.Remove(agent);
                        }
                    }
                    return;
                case AssistantTurnStartEvent: root = AgentExecutionState.Working; break;
                case AssistantReasoningEvent:
                case AssistantReasoningDeltaEvent: root = AgentExecutionState.Thinking; break;
                case AssistantTurnEndEvent: root = AgentExecutionState.Idle; break;
                case AssistantIdleEvent: root = AgentExecutionState.Idle; break;
                case UserInputRequestedEvent: root = AgentExecutionState.WaitingForInput; break;
                case UserInputCompletedEvent: root = AgentExecutionState.Unknown; break;
                case SubagentCompletedEvent completed:
                    if (this.childOrigins.TryGetValue(agent, out var completedChild) &&
                        (completed.Timestamp < completedChild.Started || !MatchesCall(completedChild.Call, endedCall))) return;
                    if (!this.childOrigins.ContainsKey(agent)) this.TakeSpawn(completed.Data.ToolCallId, completed.Timestamp);
                    if (agent.Length == 0) return;
                    root = completed.Data.Cancelled == true ? AgentExecutionState.Cancelled : AgentExecutionState.Idle;
                    break;
                case SubagentFailedEvent failed:
                    if (this.childOrigins.TryGetValue(agent, out var failedChild) &&
                        (failed.Timestamp < failedChild.Started || !MatchesCall(failedChild.Call, endedCall))) return;
                    if (!this.childOrigins.ContainsKey(agent)) this.TakeSpawn(failed.Data.ToolCallId, failed.Timestamp);
                    if (agent.Length == 0) return;
                    root = AgentExecutionState.Failed;
                    break;
                case SessionIdleEvent: root = AgentExecutionState.Idle; break;
                case SessionErrorEvent: root = AgentExecutionState.Failed; break;
                case AbortEvent:
                case AgentInterruptedEvent: root = AgentExecutionState.Cancelled; break;
                default:
                    root = value.Type switch
                    {
                        "permission.requested" => AgentExecutionState.WaitingForApproval,
                        "elicitation.requested" => AgentExecutionState.WaitingForInput,
                        "permission.completed" or "elicitation.completed" => AgentExecutionState.Unknown,
                        "model.call_start" => AgentExecutionState.Working,
                        "model.call_finished" => AgentExecutionState.Idle,
                        "model.call_failure" => AgentExecutionState.Failed,
                        "tool.execution_progress" => this.roots.GetValueOrDefault(agent),
                        _ => null,
                    };
                    if (root is null) return;
                    break;
            }
            if (changed.Count == 0 && this.rootTimes.TryGetValue(agent, out var timestamp) && value.Timestamp < timestamp) return;
            if (!this.rootTimes.TryGetValue(agent, out var previousTime) || value.Timestamp >= previousTime)
                this.rootTimes[agent] = value.Timestamp;
            if (value is AssistantTurnStartEvent or AssistantReasoningEvent or AssistantReasoningDeltaEvent
                or AssistantTurnEndEvent or AssistantIdleEvent || value.Type is "model.call_start" or "model.call_finished" or "model.call_failure")
                this.processing[agent] = root!.Value;
            if (root is AgentExecutionState.Waiting or AgentExecutionState.WaitingForApproval or AgentExecutionState.WaitingForInput ||
                value.Type is "tool.execution_progress" or "permission.completed" or
                "elicitation.completed" or "user_input.completed")
            {
                // Only an explicit SDK correlation may pause/resume an invocation; never pause its siblings.
                var data = value.GetType().GetProperty("Data")?.GetValue(value);
                var callId = data?.GetType().GetProperty("ToolCallId")?.GetValue(data) as string;
                if (callId is not null && this.calls.TryGetValue((agent, callId), out var paused) &&
                    this.invocations.TryGetValue(paused.Key, out var invocation) && value.Timestamp >= paused.Started)
                {
                    var nextState = value.Type == "tool.execution_progress" ? AgentExecutionState.Working : root!.Value;
                    if (value.Type == "tool.execution_progress") root = AgentExecutionState.Working;
                    if (invocation.State != nextState)
                    {
                        this.executingCounts[agent] = this.executingCounts.GetValueOrDefault(agent) +
                            (IsExecuting(nextState) ? 1 : 0) - (IsExecuting(invocation.State) ? 1 : 0);
                        var next = invocation with { State = nextState };
                        this.invocations[invocation.Key] = next;
                        changed.Add(next);
                    }
                }
            }
            if (value is SessionIdleEvent or SessionErrorEvent or AbortEvent or AgentInterruptedEvent
                or SubagentCompletedEvent or SubagentFailedEvent)
            {
                this.boundaries[agent] = value.Timestamp;
                var globalCancellation = agent.Length == 0 && value is AbortEvent or AgentInterruptedEvent;
                if (globalCancellation)
                {
                    this.boundary = value.Timestamp;
                    foreach (var selected in this.roots.Keys.ToArray())
                    {
                        scopedRootChanged |= this.roots[selected] != root!.Value;
                        this.roots[selected] = root!.Value;
                        this.processing[selected] = root.Value;
                    }
                }
                this.processing[agent] = root!.Value;
                foreach (var item in this.invocations.Values.ToArray())
                {
                    if (!globalCancellation && item.AgentId != agent) continue;
                    this.invocations.Remove(item.Key);
                    this.RetireCorrelation(item.AgentId, item.CallId);
                    if (IsExecuting(item.State))
                        this.executingCounts[item.AgentId] = this.executingCounts.GetValueOrDefault(item.AgentId) - 1;
                    changed.Add(item with { State = root!.Value });
                }
            }
            if (root is AgentExecutionState.Idle or AgentExecutionState.Unknown &&
                this.executingCounts.GetValueOrDefault(agent) > 0)
                root = AgentExecutionState.Working;
            if (root is { } state) this.roots[agent] = state;
            var terminalAgent = agent.Length != 0 && value is SubagentCompletedEvent or SubagentFailedEvent;
            if (agent.Length == 0 && value is SessionErrorEvent or AbortEvent or AgentInterruptedEvent) this.spawns.Clear();
            if (changed.Count != 0 || scopedRootChanged || previous != root)
            {
                this.revision++;
                var frozen = changed.ToImmutable();
                foreach (var (selected, accept) in this.subscribers.ToArray())
                    accept(new(this.epoch, this.revision, false, this.ReadRoot(selected),
                        frozen.Where(item => this.BelongsTo(item, selected)).ToImmutableArray()));
            }
            if (terminalAgent)
                this.RetireAgent(agent, value.Timestamp, root!.Value);
        }
    }

    private static bool MatchesCall(string? started, string? ended)
        => string.IsNullOrEmpty(started) || string.IsNullOrEmpty(ended) || started == ended;

    private SpawnCorrelation? TakeSpawn(string? call, DateTimeOffset timestamp)
    {
        if (call is null || !this.spawns.TryGetValue(call, out var entries) ||
            entries.Where(candidate => candidate.Started <= timestamp).MaxBy(candidate => candidate.Started) is not { } match)
            return null;
        entries.Remove(match);
        if (entries.Count == 0) this.spawns.Remove(call);
        return match;
    }

    private static bool IsExecuting(AgentExecutionState state)
        => state is AgentExecutionState.Working or AgentExecutionState.Thinking;

    // The remote projection accepts only the ordered, generation-owned protocol stream.
    internal void Apply(AgentExecutionActivity value)
    {
        lock (this.gate)
        {
            if (!value.Reset && (value.Epoch != this.epoch || value.Revision <= this.revision) ||
                value.Reset && value.Epoch == this.epoch && value.Revision <= this.revision) return;
            if (value.Reset) this.invocations.Clear();
            this.epoch = value.Epoch; this.revision = value.Revision; this.roots[""] = value.Root;
            foreach (var item in value.Invocations)
                if (item.State is AgentExecutionState.Working or AgentExecutionState.Thinking or AgentExecutionState.Waiting
                    or AgentExecutionState.WaitingForApproval or AgentExecutionState.WaitingForInput)
                    this.invocations[item.Key] = item;
                else this.invocations.Remove(item.Key);
            foreach (var (_, accept) in this.subscribers.ToArray()) accept(value);
        }
    }
}
