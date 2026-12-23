using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm;

internal sealed partial class InMemoryAgentPersistenceStore : IAgentCanonicalHistoryStore, IAgentCanonicalHistoryIngestionStore
{
    private readonly MemoryCanonicalBackend canonicalBackend = new();
    internal AgentCanonicalHistoryCommitTimings? LargestCanonicalCommitTimings { get; private set; }
    private long canonicalCommittedPayloadCharacters;
    private long canonicalCommittedContentCharacters;
    private long canonicalReferencedContentParts;
    private long canonicalReferencedProjectionCharacters;
    internal long CanonicalCommittedPayloadCharacters => Volatile.Read(ref this.canonicalCommittedPayloadCharacters);
    internal long CanonicalCommittedContentCharacters => Volatile.Read(ref this.canonicalCommittedContentCharacters);
    internal long CanonicalReferencedContentParts => Volatile.Read(ref this.canonicalReferencedContentParts);
    internal long CanonicalReferencedProjectionCharacters => Volatile.Read(ref this.canonicalReferencedProjectionCharacters);
    internal TimeSpan CanonicalIngestionDuration { get; private set; }
    private long canonicalIngressOccurrenceLookups;
    internal long CanonicalIngressOccurrenceLookups => Interlocked.Read(ref this.canonicalIngressOccurrenceLookups);
    private AgentCanonicalHistoryLedger CanonicalLedger => new(this.canonicalBackend, timings =>
    {
        Interlocked.Add(ref this.canonicalCommittedPayloadCharacters, timings.SerializedPayloadCharacters);
        Interlocked.Add(ref this.canonicalCommittedContentCharacters, timings.SerializedContentCharacters);
        Interlocked.Add(ref this.canonicalReferencedContentParts, timings.ReferencedContentParts);
        Interlocked.Add(ref this.canonicalReferencedProjectionCharacters, timings.ReferencedProjectionCharacters);
        if (this.LargestCanonicalCommitTimings is null || timings.Rows >= this.LargestCanonicalCommitTimings.Rows)
            this.LargestCanonicalCommitTimings = timings;
    });

    public ValueTask<AgentCanonicalHistoryHead?> ReadCanonicalHeadAsync(
        string sessionId, CancellationToken cancellationToken = default)
        => this.CanonicalLedger.ReadCanonicalHeadAsync(sessionId, cancellationToken);
    public ValueTask<AgentCanonicalHistoryHead> ClaimCanonicalWriterAsync(
        string sessionId, AgentCanonicalHistoryHead? expected, Guid writerId, CancellationToken cancellationToken = default)
        => this.CanonicalLedger.ClaimCanonicalWriterAsync(sessionId, expected, writerId, cancellationToken);
    public ValueTask<AgentCanonicalHistoryHead> CommitCanonicalHistoryAsync(
        AgentCanonicalHistoryWrite request, CancellationToken cancellationToken = default)
        => this.CanonicalLedger.CommitCanonicalHistoryAsync(request, cancellationToken);
    public ValueTask<AgentCanonicalHistoryHead> DiscardTransientCanonicalHistoryAsync(
        AgentCanonicalHistoryHead head, CancellationToken cancellationToken = default)
        => this.CanonicalLedger.DiscardTransientCanonicalHistoryAsync(head, cancellationToken);
    public ValueTask<AgentDisplayHistorySnapshot> OpenCanonicalSnapshotAsync(
        string sessionId, AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken = default)
        => this.CanonicalLedger.OpenCanonicalSnapshotAsync(sessionId, cursor, cancellationToken);
    public ValueTask<AgentDisplayHistoryPage> ReadCanonicalPageAsync(
        ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
        => this.CanonicalLedger.ReadCanonicalPageAsync(request, cancellationToken);
    public ValueTask<AgentCanonicalHistoryChange[]> ReadCanonicalChangesAsync(
        string sessionId, AgentCanonicalHistoryCursor after, AgentCanonicalHistoryCursor through,
        int maximumChanges = 64, CancellationToken cancellationToken = default)
        => this.CanonicalLedger.ReadCanonicalChangesAsync(sessionId, after, through, maximumChanges, cancellationToken);
    public ValueTask<ChatMessage> ReadCanonicalMessageAsync(
        string sessionId, Guid streamId, AgentCanonicalHistoryOccurrence occurrence, CancellationToken cancellationToken = default)
        => this.CanonicalLedger.ReadCanonicalMessageAsync(sessionId, streamId, occurrence, cancellationToken);
    public ValueTask<AIContent> ReadCanonicalToolAsync(
        string sessionId, Guid streamId, AgentDisplayToolPayloadReference payload, CancellationToken cancellationToken = default)
        => this.CanonicalLedger.ReadCanonicalToolAsync(sessionId, streamId, payload, cancellationToken);

    internal (string[] Occurrences, bool Consistent) InspectCanonicalIngress(string sessionId)
    {
        if (!this.sessions.TryGetValue(sessionId, out var session)) return ([], true);
        lock (session)
            return (session.CanonicalIngress.Select(row => row.Position.Occurrence).ToArray(),
                session.CanonicalIngress.Count == session.CanonicalIngressPositions.Count &&
                session.CanonicalIngress.All(row =>
                    session.CanonicalIngressPositions.TryGetValue(row.Position.Occurrence, out var node) &&
                    ReferenceEquals(node.List, session.CanonicalIngress) && ReferenceEquals(node.Value, row)));
    }

    public ValueTask<AgentCanonicalHistoryHead> AdoptPendingCanonicalHistoryAsync(
        AgentCanonicalHistoryHead head, bool includeNewOccurrences, CancellationToken cancellationToken = default)
        => this.AdoptPendingCanonicalHistoryAsync(head, includeNewOccurrences, cancellationToken, null);

    internal async ValueTask<AgentCanonicalHistoryHead> AdoptPendingCanonicalHistoryAsync(
        AgentCanonicalHistoryHead head, bool includeNewOccurrences, CancellationToken cancellationToken,
        Action? afterAcknowledgedBatch)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
        if (!this.sessions.TryGetValue(head.SessionId, out var session)) return head;
        var acceptedCommit = includeNewOccurrences ? null :
            await this.CanonicalLedger.ReadAcceptedIngressCommitAsync(head, cancellationToken).ConfigureAwait(false);
        // This detached exact commit proves only its durable initial rows, not
        // every occurrence in the cut. Uncovered ingress keeps the fallback below.
        if (acceptedCommit is not null)
            for (var start = 0; start < acceptedCommit.Rows.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var end = start + Math.Min(200, acceptedCommit.Rows.Length - start);
                lock (session)
                    for (; start < end; start++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var row = acceptedCommit.Rows[start];
                        if (!row.IsTransient && row.Revision == 1 &&
                            session.CanonicalIngressPositions.Remove(row.Position.Occurrence, out var node))
                            session.CanonicalIngress.Remove(node);
                    }
                afterAcknowledgedBatch?.Invoke();
            }
        while (true)
        {
            DisplayRow[] pending;
            lock (session) pending = session.CanonicalIngress.Take(200).ToArray();
            if (pending.Length == 0) return head;
            var rows = new List<AgentCanonicalHistoryRow>();
            var acknowledged = new List<DisplayRow>();
            foreach (var row in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Interlocked.Increment(ref this.canonicalIngressOccurrenceLookups);
                var accepted = await this.canonicalBackend.ContainsOccurrenceAsync(head.SessionId, head.Cursor.StreamId,
                    row.Position.Occurrence, cancellationToken).ConfigureAwait(false);
                if (!accepted && !includeNewOccurrences) continue;
                acknowledged.Add(row);
                if (accepted) continue;
                var message = AgentDisplayHistorySerialization.DeserializeProjection(row.Projection).Message;
                foreach (var payload in row.Payloads)
                    message.Contents[payload.Key] = AgentDisplayHistorySerialization.DeserializeToolPayload(payload.Value);
                rows.Add(new(new(row.Position, 1), message));
            }
            if (acknowledged.Count == 0) return head;
            if (rows.Count != 0)
                head = await this.CanonicalLedger.CommitCanonicalHistoryAsync(new(head.SessionId, head.WriterId,
                    Guid.NewGuid(), head.Cursor, new(System.Collections.Specialized.NotifyCollectionChangedAction.Add,
                        -1, head.Count, 0, rows.ToArray())), cancellationToken).ConfigureAwait(false);
            lock (session)
                foreach (var row in acknowledged)
                    if (session.CanonicalIngressPositions.Remove(row.Position.Occurrence, out var node))
                        session.CanonicalIngress.Remove(node);
        }
        }
        finally { this.CanonicalIngestionDuration = System.Diagnostics.Stopwatch.GetElapsedTime(started); }
    }

    internal sealed class MemoryCanonicalBackend : IAgentCanonicalHistoryBackend
    {
        private sealed class State
        {
            internal AgentCanonicalHistoryHead? Head;
            internal readonly Dictionary<long, AgentCanonicalHistoryCommit> Commits = [];
            internal readonly Dictionary<Guid, AgentCanonicalHistoryCommit> Commands = [];
            internal readonly Dictionary<Guid, AgentCanonicalOrderNode> Nodes = [];
            internal readonly Dictionary<(string Occurrence, long Revision), AgentCanonicalHistoryBody> Bodies = [];
        }
        private readonly ConcurrentDictionary<string, State> sessions = new(StringComparer.Ordinal);
        internal void Reset() => this.sessions.Clear();
        private State Session(string sessionId) => this.sessions.GetOrAdd(sessionId, _ => new());
        private static AgentCanonicalHistoryOccurrence Copy(AgentCanonicalHistoryOccurrence value)
            => value.Promotion is { } promotion
                ? value with { Promotion = promotion with { ContentOccurrences = promotion.ContentOccurrences.ToArray() } }
                : value;
        private static AgentCanonicalHistoryCommit Copy(AgentCanonicalHistoryCommit value)
            => value with { Rows = value.Rows.Select(Copy).ToArray() };
        public ValueTask<AgentCanonicalHistoryHead?> ReadHeadAsync(string sessionId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = this.Session(sessionId);
            lock (state) return ValueTask.FromResult(state.Head);
        }
        public ValueTask<AgentCanonicalHistoryHead> ClaimAsync(string sessionId, AgentCanonicalHistoryHead? expected,
            Guid writerId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = this.Session(sessionId);
            lock (state)
            {
                if (state.Head != expected) throw new InvalidOperationException("The canonical writer claim is stale.");
                state.Head = expected is null
                    ? new(sessionId, new(Guid.NewGuid(), 0), writerId, null, 0)
                    : expected with { WriterId = writerId };
                if (expected is null)
                    state.Commits.Add(0, new(state.Head, Guid.Empty, string.Empty,
                        System.Collections.Specialized.NotifyCollectionChangedAction.Reset, -1, -1, 0, []));
                return ValueTask.FromResult(state.Head);
            }
        }
        private static void ValidateStream(State state, Guid streamId)
        {
            if (state.Head?.Cursor.StreamId != streamId)
                throw new InvalidOperationException("The canonical stream does not belong to this session.");
        }
        public ValueTask<AgentCanonicalHistoryCommit?> ReadCommandAsync(
            string sessionId, Guid streamId, Guid commandId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = this.Session(sessionId);
            lock (state)
            {
                ValidateStream(state, streamId);
                return ValueTask.FromResult(state.Commands.TryGetValue(commandId, out var value) ? Copy(value) : null);
            }
        }
        public ValueTask<AgentCanonicalHistoryCommit> ReadCommitAsync(
            string sessionId, AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = this.Session(sessionId);
            lock (state)
            {
                ValidateStream(state, cursor.StreamId);
                return ValueTask.FromResult(Copy(state.Commits[cursor.Version]));
            }
        }
        public ValueTask<AgentCanonicalHistoryHead> ReadVersionHeadAsync(
            string sessionId, AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = this.Session(sessionId);
            lock (state)
            {
                ValidateStream(state, cursor.StreamId);
                return ValueTask.FromResult(state.Commits[cursor.Version].Head);
            }
        }
        public ValueTask<AgentCanonicalOrderNode> ReadNodeAsync(
            string sessionId, Guid streamId, Guid nodeId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = this.Session(sessionId);
            lock (state)
            {
                ValidateStream(state, streamId);
                var node = state.Nodes[nodeId];
                return ValueTask.FromResult(node with { Value = Copy(node.Value) });
            }
        }
        public ValueTask<AgentCanonicalHistoryHead> PublishAsync(
            AgentCanonicalHistoryPlan plan, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = this.Session(plan.Expected.SessionId);
            lock (state)
            {
                if (state.Commands.TryGetValue(plan.Commit.CommandId, out var previous))
                {
                    if (previous.Digest != plan.Commit.Digest)
                        throw new InvalidOperationException("Conflicting canonical command replay.");
                    return ValueTask.FromResult(previous.Head);
                }
                if (state.Head != plan.Expected)
                    throw new InvalidOperationException("The canonical commit was fenced by a different writer or frontier.");
                foreach (var body in plan.Bodies)
                    if (state.Bodies.TryGetValue((body.Occurrence, body.Revision), out var old) &&
                        (old.Metadata != body.Metadata || old.Projection != body.Projection ||
                         !old.Contents.SequenceEqual(body.Contents) ||
                         !old.ContentReferences.SequenceEqual(body.ContentReferences)))
                        throw new InvalidOperationException("An immutable canonical revision cannot be overwritten.");
                foreach (var body in plan.Bodies)
                    state.Bodies.TryAdd((body.Occurrence, body.Revision),
                        body with { Contents = body.Contents.ToArray(), ContentReferences = body.ContentReferences.ToArray() });
                foreach (var node in plan.Nodes)
                    state.Nodes.Add(node.Id, node.Value.Promotion is null ? node : node with { Value = Copy(node.Value) });
                var commit = Copy(plan.Commit);
                state.Commits.Add(plan.Commit.Head.Cursor.Version, commit);
                state.Commands.Add(plan.Commit.CommandId, commit);
                state.Head = plan.Commit.Head;
                return ValueTask.FromResult(state.Head);
            }
        }
        public ValueTask<string> ReadPayloadAsync(string sessionId, Guid streamId, string occurrence,
            long revision, int part, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = this.Session(sessionId);
            lock (state)
            {
                ValidateStream(state, streamId);
                var body = state.Bodies[(occurrence, revision)];
                return ValueTask.FromResult(part switch
                {
                    -2 => body.Projection, -1 => body.Metadata,
                    _ when part >= 0 => body.ContentReferences.Length != 0 && body.ContentReferences[part] is { } reference
                        ? state.Bodies[(reference.Occurrence, reference.Revision)].Contents[reference.ContentIndex]
                        : body.Contents[part],
                    _ => throw new ArgumentOutOfRangeException(nameof(part)),
                });
            }
        }
        public ValueTask<bool> ContainsOccurrenceAsync(
            string sessionId, Guid streamId, string occurrence, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = this.Session(sessionId);
            lock (state)
            {
                ValidateStream(state, streamId);
                return ValueTask.FromResult(state.Bodies.ContainsKey((occurrence, 1)));
            }
        }

        public ValueTask ValidateContentReferenceAsync(string sessionId, Guid streamId,
            AgentCanonicalContentReference reference, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = this.Session(sessionId);
            lock (state)
            {
                ValidateStream(state, streamId);
                if (!state.Bodies.TryGetValue((reference.Occurrence, reference.Revision), out var body) ||
                    body.IsTransient || reference.ContentIndex < 0 || reference.ContentIndex >= body.Contents.Length ||
                    body.ContentReferences.Length != 0 && body.ContentReferences[reference.ContentIndex] is not null)
                    throw new InvalidDataException("A canonical content reference requires an existing direct durable part.");
            }
            return ValueTask.CompletedTask;
        }
    }
}
