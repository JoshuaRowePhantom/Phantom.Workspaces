using GitHub.Copilot.Rpc;
using GitHub.Copilot;

namespace Phantom.Workspaces.Llm;

#pragma warning disable GHCP001
/// <summary>
/// Serializes complete task snapshots. An invalidation arriving during a fetch forces a
/// second fetch, so a stale in-flight response never becomes the final published state.
/// </summary>
internal sealed class CopilotSdkSubAgentStateReconciler(
    Func<CancellationToken, Task<IReadOnlyList<TaskInfo>>> fetch,
    Action<IReadOnlyList<TaskInfo>> publish,
    CopilotSdkSubAgentStateReconciler.SessionEventLedger? sessionLedger = null) : IDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource shutdown = new();
    private bool dirty;
    private bool disposed;
    private Task? pump;
    internal readonly record struct AcceptedEvent(bool Live, string? ToolAgent, string? ToolCall, string? HostedCall);
    internal sealed class SessionEventLedger
    {
        internal readonly Dictionary<Guid, AcceptedEvent> Events = [];
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal Guid? Head;
    }
    private readonly SessionEventLedger ledger = sessionLedger ?? new();
    private Dictionary<Guid, AcceptedEvent> processedEventIds => this.ledger.Events;
    private SemaphoreSlim eventGate => this.ledger.Gate;
    private readonly Dictionary<Guid, (SessionEvent Event, Action<SessionEvent> Apply, bool Live)> pendingEvents = [];

    internal async Task<bool> ObserveEventAsync(
        SessionEvent live,
        Func<CancellationToken, Task<IReadOnlyList<SessionEvent>>> replay,
        Action<SessionEvent> apply,
        bool liveProjection = true,
        Action<SessionEvent>? promote = null)
    {
        await this.eventGate.WaitAsync(this.shutdown.Token).ConfigureAwait(false);
        try
        {
            if (live.Id != Guid.Empty && this.processedEventIds.TryGetValue(live.Id, out var accepted))
            {
                if (liveProjection && !accepted.Live)
                {
                    this.processedEventIds[live.Id] = accepted with { Live = true };
                    promote?.Invoke(live);
                }
                return false;
            }
            if (live.Ephemeral is not true
                && this.ledger.Head is { } previous && live.ParentId is { } parent && parent != previous)
            {
                var events = await replay(this.shutdown.Token).ConfigureAwait(false);
                foreach (var recovered in OrderReplay(events))
                    this.AcceptOrQueue(recovered, apply, liveProjection);
            }
            this.AcceptOrQueue(live, apply, liveProjection);
            return live.Id != Guid.Empty && this.pendingEvents.ContainsKey(live.Id);
        }
        finally
        {
            this.eventGate.Release();
        }
    }

    private void AcceptOrQueue(SessionEvent value, Action<SessionEvent> apply, bool live)
    {
        if (value.Id != Guid.Empty && this.processedEventIds.ContainsKey(value.Id)) return;
        if (value.Ephemeral is not true
            && this.ledger.Head is { } previous && value.ParentId is { } parent && parent != previous)
        {
            if (value.Id != Guid.Empty &&
                (!this.pendingEvents.TryGetValue(value.Id, out var pending) || live && !pending.Live))
                this.pendingEvents[value.Id] = (value, apply, live);
            return;
        }

        if (this.pendingEvents.Remove(value.Id, out var queued) && queued.Live && !live)
            this.AcceptEvent(queued.Event, queued.Apply, queued.Live);
        else
            this.AcceptEvent(value, apply, live);
        while (this.ledger.Head is { } accepted)
        {
            var next = this.pendingEvents.Values.FirstOrDefault(e => e.Event.ParentId == accepted);
            if (next.Event is null) break;
            this.pendingEvents.Remove(next.Event.Id);
            this.AcceptEvent(next.Event, next.Apply, next.Live);
        }
    }

    internal async Task ObserveWithoutReplayAsync(SessionEvent value, Action<SessionEvent> apply)
    {
        await this.eventGate.WaitAsync(this.shutdown.Token).ConfigureAwait(false);
        try
        {
            this.pendingEvents.Remove(value.Id);
            this.AcceptEvent(value, apply, live: true);
        }
        finally { this.eventGate.Release(); }
    }

    private static IEnumerable<SessionEvent> OrderReplay(IReadOnlyList<SessionEvent> events)
    {
        var pending = events.OrderBy(e => e.Timestamp).ToList();
        var emitted = new HashSet<Guid>();
        while (pending.Count > 0)
        {
            var next = pending.FindIndex(e => e.ParentId is not { } parent
                || emitted.Contains(parent)
                || pending.All(candidate => candidate.Id != parent));
            if (next < 0) next = 0;
            var selected = pending[next];
            pending.RemoveAt(next);
            if (selected.Id != Guid.Empty) emitted.Add(selected.Id);
            yield return selected;
        }
    }

    private void AcceptEvent(SessionEvent value, Action<SessionEvent> apply, bool live)
    {
        var start = value as ToolExecutionStartEvent;
        if (value.Id != Guid.Empty && !this.processedEventIds.TryAdd(value.Id,
            new(live, start?.AgentId ?? "", start?.Data.ToolCallId,
                (value as SubagentStartedEvent)?.Data.ToolCallId))) return;
        apply(value);
        // Ephemeral siblings can share a durable parent or originate in a child context.
        // Keep their identities for deduplication and correlation, not as durable predecessors.
        if (value.Id != Guid.Empty && value.Ephemeral is not true) this.ledger.Head = value.Id;
    }

    // Called from the ordered acceptance callback, while the identity ledger is owned by eventGate.
    internal (ToolPredecessor Kind, Guid? UniqueStart) ClassifyToolPredecessor(SessionEvent value, string call)
    {
        if (value.ParentId is not { } parent) return (ToolPredecessor.None, null);
        var agent = value.AgentId ?? "";
        if (this.processedEventIds.TryGetValue(parent, out var accepted))
            return (accepted.ToolAgent == agent && accepted.ToolCall == call
                ? ToolPredecessor.SameCall : ToolPredecessor.Unrelated, null);
        var starts = this.processedEventIds.Where(pair => pair.Value.ToolAgent == agent &&
            pair.Value.ToolCall == call).Take(2).ToArray();
        return starts.Length == 1
            ? (ToolPredecessor.MissingUnique, starts[0].Key)
            : (ToolPredecessor.Unknown, null);
    }

    internal string? AcceptedHostedStartCall(Guid predecessor) =>
        this.processedEventIds.TryGetValue(predecessor, out var accepted) ? accepted.HostedCall : null;

    internal Task InvalidateAsync()
    {
        lock (this.gate)
        {
            if (this.disposed) return Task.CompletedTask;
            this.dirty = true;
            return this.pump ??= Task.Run(this.PumpAsync);
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            while (true)
            {
                lock (this.gate) this.dirty = false;
                IReadOnlyList<TaskInfo> snapshot;
                try
                {
                    snapshot = await fetch(this.shutdown.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (this.shutdown.IsCancellationRequested)
                {
                    return;
                }
                await this.eventGate.WaitAsync(this.shutdown.Token).ConfigureAwait(false);
                try
                {
                    lock (this.gate)
                    {
                        if (this.disposed) return;
                        if (this.dirty) continue;
                        publish(snapshot);
                        if (this.pendingEvents.Count > 0)
                        {
                            // A task snapshot cannot replace invocation evidence (sync tasks can
                            // be absent, and terminal tasks can already have been evicted).
                            foreach (var deferred in OrderReplay(this.pendingEvents.Values.Select(item => item.Event).ToArray()))
                            {
                                var delivery = this.pendingEvents[deferred.Id];
                                this.AcceptEvent(deferred, delivery.Apply, delivery.Live);
                            }
                            this.pendingEvents.Clear();
                        }
                        if (!this.dirty)
                        {
                            this.pump = null;
                            return;
                        }
                    }
                }
                finally { this.eventGate.Release(); }
            }
        }
        catch (OperationCanceledException) when (this.shutdown.IsCancellationRequested) { }
        catch
        {
            lock (this.gate) this.pump = null;
            throw;
        }
    }

    public void Dispose()
    {
        lock (this.gate)
        {
            this.disposed = true;
            this.shutdown.Cancel();
        }
    }
}
