using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm;

internal sealed partial class InMemoryAgentPersistenceStore : IAgentPersistenceStore, IAgentDisplayHistoryPrefixStore, IAgentDisplayHistoryWriter
{
    private sealed record DisplayRow(
        AgentDisplayHistoryPosition Position,
        string Projection,
        IReadOnlyDictionary<int, string> Payloads);

    private sealed record DisplaySnapshot(string AgentSessionId, SessionData Session, int Count);

    private sealed class SessionData
    {
        public PersistedAgent? Agent { get; set; }

        public List<Microsoft.Extensions.AI.ChatMessage> Messages { get; } = [];
        public List<DisplayRow> DisplayRows { get; } = [];
        public Dictionary<string, DisplayRow> DisplayOccurrences { get; } = new(StringComparer.Ordinal);
        public LinkedList<DisplayRow> CanonicalIngress { get; } = new();
        public Dictionary<string, LinkedListNode<DisplayRow>> CanonicalIngressPositions { get; } = new(StringComparer.Ordinal);
    }

    private readonly ConcurrentDictionary<string, SessionData> sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string ParentSessionId, string ChildSessionId), byte> subAgentLinks = new();
    private readonly TimeProvider timeProvider;
    private readonly ConcurrentDictionary<string, DisplaySnapshot> displaySnapshots = new(StringComparer.Ordinal);

    public InMemoryAgentPersistenceStore()
        : this(TimeProvider.System)
    {
    }

    public InMemoryAgentPersistenceStore(TimeProvider timeProvider)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal void Reset()
    {
        this.sessions.Clear();
        this.subAgentLinks.Clear();
        this.displaySnapshots.Clear();
        this.canonicalBackend.Reset();
    }

    public async ValueTask StoreAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
        => _ = await this.StoreDisplayHistoryAsync(request, cancellationToken).ConfigureAwait(false);

    public ValueTask<AgentDisplayHistoryCommit> StoreDisplayHistoryAsync(
        StoreRequestAgent request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Agent.AgentSessionId);

        var newMessages = request.NewMessages ?? [];
        List<DisplayRow> prepared = [];
        List<AgentDisplayHistoryMessage> accepted = [];
        SessionData session = this.sessions.GetOrAdd(request.Agent.AgentSessionId, static _ => new SessionData());
        lock (session)
        {
            // Stamp LastUpdatedUtc on every write so restore can surface the original
            // last-activity time (issue #1140). Callers should not have to supply it; if they
            // do, honour it so tests can inject deterministic timestamps.
            var stampedLastUpdatedUtc = request.Agent.LastUpdatedUtc
                ?? this.timeProvider.GetUtcNow().UtcDateTime;

            session.Agent = request.Agent with
            {
                AgentSessionJson = request.Agent.AgentSessionJson ?? session.Agent?.AgentSessionJson,
                AgentDefinitionJson = request.Agent.AgentDefinitionJson ?? session.Agent?.AgentDefinitionJson,
                CopilotSdkSessionId = request.Agent.CopilotSdkSessionId ?? session.Agent?.CopilotSdkSessionId,
                SubAgentLifecycleState = request.Agent.SubAgentLifecycleState ?? session.Agent?.SubAgentLifecycleState,
                LastUpdatedUtc = stampedLastUpdatedUtc,
            };
            if (newMessages.Length > 0)
            {
                foreach (var message in newMessages)
                {
                    var position = new AgentDisplayHistoryPosition
                    {
                        Sequence = session.DisplayRows.Count + prepared.Count,
                        Occurrence = Guid.NewGuid().ToString("N"),
                    };
                    var payloads = new Dictionary<int, string>();
                    for (var index = 0; index < message.Contents.Count; index++)
                        if (message.Contents[index] is FunctionCallContent or FunctionResultContent)
                            payloads[index] = JsonSerializer.Serialize(message.Contents[index], AIJsonUtilities.DefaultOptions);
                    var row = new DisplayRow(
                        position,
                        AgentDisplayHistorySerialization.SerializeProjection(message, position),
                        payloads);
                    accepted.Add(AgentDisplayHistorySerialization.DeserializeProjection(row.Projection));
                    prepared.Add(row);
                    if (!request.IsSdkTranscriptWrite)
                        session.CanonicalIngressPositions.Add(position.Occurrence, session.CanonicalIngress.AddLast(row));
                }
                foreach (var row in prepared)
                {
                    session.DisplayRows.Add(row);
                    session.DisplayOccurrences.Add(row.Position.Occurrence, row);
                }
                session.Messages.AddRange(newMessages);
            }
        }

        return ValueTask.FromResult(new AgentDisplayHistoryCommit
        {
            AgentSessionId = request.Agent.AgentSessionId,
            Messages = accepted.ToArray(),
        });
    }

    public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(
        ReadMessagesRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AgentSessionId);
        var session = this.sessions.GetOrAdd(request.AgentSessionId, static _ => new());
        lock (session)
        {
            var count = session.DisplayRows.Count;
            if (request.DisplayHistoryFence is { } fence)
            {
                if (fence.AgentSessionId != request.AgentSessionId ||
                    fence.Count < 0 ||
                    fence.Count > count ||
                    (fence.Count == 0 ? fence.LastPosition is not null :
                        fence.LastPosition != session.DisplayRows[checked((int)fence.Count - 1)].Position))
                    throw new InvalidOperationException("Display prefix fence is no longer available.");
                count = checked((int)fence.Count);
            }
            var snapshot = new AgentDisplayHistorySnapshot
            {
                AgentSessionId = request.AgentSessionId,
                SnapshotId = Guid.NewGuid().ToString("N"),
                Count = count,
                LastPosition = count == 0 ? null : session.DisplayRows[count - 1].Position,
            };
            this.displaySnapshots[snapshot.SnapshotId] = new(request.AgentSessionId, session, count);
            return ValueTask.FromResult(snapshot);
        }
    }

    public ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(
        ReadAgentDisplayHistoryRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var limits = AgentDisplayHistorySerialization.PageLimits(request);
        if (!this.displaySnapshots.TryGetValue(request.Snapshot.SnapshotId, out var snapshot) ||
            snapshot.AgentSessionId != request.Snapshot.AgentSessionId)
            throw new KeyNotFoundException("Display snapshot is no longer available.");
        lock (snapshot.Session)
        {
            var end = snapshot.Count;
            if (request.Before is { } before)
            {
                if (!snapshot.Session.DisplayOccurrences.TryGetValue(before.Occurrence, out var row) ||
                    row.Position != before || before.Sequence >= snapshot.Count)
                    throw new InvalidOperationException("Display cursor does not belong to this snapshot.");
                end = checked((int)before.Sequence);
            }
            var messages = new List<AgentDisplayHistoryMessage>();
            var bytes = 0;
            var index = end - 1;
            for (; index >= 0 && messages.Count < limits.Messages; index--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = snapshot.Session.DisplayRows[index];
                var size = AgentDisplayHistorySerialization.Utf8Bytes(row.Projection);
                // A single indivisible ordinary message remains complete even above budget.
                if (messages.Count > 0 && size > limits.Bytes - bytes) break;
                messages.Add(AgentDisplayHistorySerialization.DeserializeProjection(row.Projection));
                bytes += size;
            }
            messages.Reverse();
            return ValueTask.FromResult(new AgentDisplayHistoryPage
            {
                Messages = messages.ToArray(),
                Continuation = index >= 0 ? messages[0].Position : null,
            });
        }
    }

    public ValueTask<AIContent> ReadDisplayToolPayloadAsync(
        ReadAgentDisplayToolPayloadRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Payload.Revision != 1 ||
            !this.sessions.TryGetValue(request.AgentSessionId, out var session))
            throw new KeyNotFoundException("Tool payload occurrence or revision is unavailable.");
        lock (session)
        {
            if (!session.DisplayOccurrences.TryGetValue(request.Payload.Occurrence, out var row))
                throw new KeyNotFoundException("Tool payload occurrence or revision is unavailable.");
            if (!row.Payloads.TryGetValue(request.Payload.ContentIndex, out var payload))
                throw new KeyNotFoundException("Tool payload content is unavailable.");
            return ValueTask.FromResult(AgentDisplayHistorySerialization.DeserializeToolPayload(payload));
        }
    }

    public ValueTask<AgentDisplayRestoreMessage[]> ReadDisplayRestoreAsync(
        AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!this.displaySnapshots.TryGetValue(snapshot.SnapshotId, out var state) ||
            state.AgentSessionId != snapshot.AgentSessionId)
            throw new KeyNotFoundException("Display snapshot is no longer available.");
        lock (state.Session)
            return ValueTask.FromResult(Enumerable.Range(0, state.Count).Select(index =>
                new AgentDisplayRestoreMessage(state.Session.DisplayRows[index].Position,
                    state.Session.Messages[index])).ToArray());
    }

    public ValueTask<AgentDisplayHistoryPage> ReadDisplayOccurrencesAsync(
        AgentDisplayHistorySnapshot snapshot, IReadOnlyList<AgentDisplayHistoryPosition> positions,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfGreaterThan(positions.Count, AgentDisplayHistorySerialization.MaximumPageMessages);
        if (!this.displaySnapshots.TryGetValue(snapshot.SnapshotId, out var state) ||
            state.AgentSessionId != snapshot.AgentSessionId)
            throw new KeyNotFoundException("Display snapshot is no longer available.");
        lock (state.Session)
        {
            var rows = new List<AgentDisplayHistoryMessage>();
            var bytes = 0;
            foreach (var position in positions)
            {
                if (!state.Session.DisplayOccurrences.TryGetValue(position.Occurrence, out var row) ||
                    row.Position != position || row.Position.Sequence >= state.Count)
                    throw new InvalidDataException("Display occurrence does not belong to its fenced snapshot.");
                var size = AgentDisplayHistorySerialization.Utf8Bytes(row.Projection);
                if (rows.Count != 0 && size > AgentDisplayHistorySerialization.MaximumPageBytes - bytes) break;
                rows.Add(AgentDisplayHistorySerialization.DeserializeProjection(row.Projection));
                bytes += size;
            }
            return ValueTask.FromResult(new AgentDisplayHistoryPage { Messages = rows.ToArray() });
        }
    }

    public ValueTask ReleaseDisplayHistoryAsync(
        AgentDisplayHistorySnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (this.displaySnapshots.TryGetValue(snapshot.SnapshotId, out var existing) &&
            existing.AgentSessionId == snapshot.AgentSessionId)
            this.displaySnapshots.TryRemove(snapshot.SnapshotId, out _);
        return ValueTask.CompletedTask;
    }

    public ValueTask<PersistedAgent?> RestoreAsync(
        RestoreRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AgentSessionId);

        if (!this.sessions.TryGetValue(request.AgentSessionId, out SessionData? session))
        {
            return ValueTask.FromResult<PersistedAgent?>(null);
        }

        lock (session)
        {
            return ValueTask.FromResult(session.Agent);
        }
    }

    public ValueTask<Microsoft.Extensions.AI.ChatMessage[]> ReadMessagesAsync(
        ReadMessagesRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AgentSessionId);

        if (!this.sessions.TryGetValue(request.AgentSessionId, out SessionData? session))
        {
            return ValueTask.FromResult(Array.Empty<Microsoft.Extensions.AI.ChatMessage>());
        }

        lock (session)
        {
            return ValueTask.FromResult(session.Messages.ToArray());
        }
    }

    public ValueTask AddSubAgentLinkAsync(
        string parentSessionId,
        string childSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(childSessionId);

        this.subAgentLinks[(parentSessionId, childSessionId)] = 0;

        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(
        string parentSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);

        var result = this.subAgentLinks.Keys
            .Where(k => k.ParentSessionId == parentSessionId)
            .Select(k => new AgentSessionId(k.ChildSessionId))
            .ToList();

        return ValueTask.FromResult<IReadOnlyList<AgentSessionId>>(result);
    }
}
