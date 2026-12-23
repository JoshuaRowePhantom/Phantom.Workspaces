using System.Collections.Concurrent;
using System.Text.Json;
using System.Globalization;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Data.MongoDB;

public sealed partial class MongoDbAgentPersistenceStore
{
    private sealed class DisplaySnapshotState(string agentSessionId, IClientSessionHandle session,
        FilterDefinition<MongoDbPersistedMessageDocument> filter)
    {
        internal readonly string AgentSessionId = agentSessionId;
        internal readonly IClientSessionHandle Session = session;
        internal readonly FilterDefinition<MongoDbPersistedMessageDocument> Filter = filter;
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal bool Released;
    }

    private readonly ConcurrentDictionary<string, DisplaySnapshotState> displaySnapshots = new(StringComparer.Ordinal);
    private readonly Lazy<Task> displayIndex;
    private int displayDisposed;

    private async Task CreateDisplayIndexAsync()
        => _ = await this.messagesCollection.Indexes.CreateOneAsync(new CreateIndexModel<MongoDbPersistedMessageDocument>(
            Builders<MongoDbPersistedMessageDocument>.IndexKeys
                .Ascending(row => row.AgentSessionId).Descending(row => row.Sequence).Descending(row => row.Id),
            new CreateIndexOptions { Name = "display_history_sequence_occurrence_v1" })).ConfigureAwait(false);

    public async ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(
        ReadMessagesRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AgentSessionId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this.displayDisposed) != 0, this);
        await this.displayIndex.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        var session = await this.messagesCollection.Database.Client.StartSessionAsync(
            new ClientSessionOptions { Snapshot = true },
            cancellationToken).ConfigureAwait(false);
        try
        {
            if (request.DisplayHistoryFence?.ReadTimestamp is { } timestamp)
            {
                if (!long.TryParse(timestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                    throw new InvalidDataException("Display snapshot read timestamp is malformed.");
                session.WrappedCoreSession.SetSnapshotTimeIfNeeded(new BsonTimestamp(value));
            }
            var filters = Builders<MongoDbPersistedMessageDocument>.Filter;
            var filter = filters.Eq(row => row.AgentSessionId, request.AgentSessionId);
            if (request.DisplayHistoryFence is { } fence)
            {
                if (fence.AgentSessionId != request.AgentSessionId || fence.Count < 0)
                    throw new InvalidOperationException("Display prefix fence belongs to a different history.");
                if (fence.Count == 0)
                    filter &= filters.Eq(row => row.Id, ObjectId.Empty);
                else if (fence.LastPosition is { } last && ObjectId.TryParse(last.Occurrence, out var identity))
                    filter &= filters.Lt(row => row.Sequence, last.Sequence) |
                        (filters.Eq(row => row.Sequence, last.Sequence) & filters.Lte(row => row.Id, identity));
                else
                    throw new InvalidOperationException("Display prefix fence is malformed.");
            }
            var count = await this.messagesCollection.WithReadConcern(ReadConcern.Snapshot).CountDocumentsAsync(
                session,
                filter,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (request.DisplayHistoryFence is { } expected && count != expected.Count)
                throw new InvalidOperationException("Display prefix fence is no longer available.");
            var lastRow = await this.messagesCollection.WithReadConcern(ReadConcern.Snapshot)
                .Find(session, filter)
                .Sort(Builders<MongoDbPersistedMessageDocument>.Sort.Descending(row => row.Sequence).Descending(row => row.Id))
                .Project(row => new { row.Sequence, row.Id }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var snapshot = new AgentDisplayHistorySnapshot
            {
                AgentSessionId = request.AgentSessionId,
                SnapshotId = Guid.NewGuid().ToString("N"),
                Count = count,
                ReadTimestamp = (session.WrappedCoreSession.SnapshotTime ??
                    throw new InvalidOperationException("MongoDB did not establish its snapshot read timestamp."))
                    .Value.ToString(CultureInfo.InvariantCulture),
                LastPosition = lastRow is null ? null : new()
                {
                    Sequence = lastRow.Sequence,
                    Occurrence = lastRow.Id.ToString(),
                },
            };
            this.displaySnapshots[snapshot.SnapshotId] = new(request.AgentSessionId, session, filter);
            if (Volatile.Read(ref this.displayDisposed) != 0)
            {
                await this.ReleaseDisplayHistoryAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(MongoDbAgentPersistenceStore));
            }
            return snapshot;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public async ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(
        ReadAgentDisplayHistoryRequest request,
        CancellationToken cancellationToken = default)
    {
        var limits = AgentDisplayHistorySerialization.PageLimits(request);
        if (!this.displaySnapshots.TryGetValue(request.Snapshot.SnapshotId, out var snapshot) ||
            snapshot.AgentSessionId != request.Snapshot.AgentSessionId)
            throw new KeyNotFoundException("Display snapshot is no longer available.");
        await snapshot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (snapshot.Released) throw new KeyNotFoundException("Display snapshot is no longer available.");
            var filters = Builders<MongoDbPersistedMessageDocument>.Filter;
            var filter = snapshot.Filter;
            if (request.Before is { } before)
            {
                if (!ObjectId.TryParse(before.Occurrence, out var identity))
                    throw new InvalidOperationException("Display cursor is malformed.");
                var existing = await this.messagesCollection.Find(
                        snapshot.Session,
                        filter & filters.Eq(row => row.Id, identity) & filters.Eq(row => row.Sequence, before.Sequence))
                    .Project(row => row.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (existing == ObjectId.Empty)
                    throw new InvalidOperationException("Display cursor does not belong to this snapshot.");
                filter &= filters.Lt(row => row.Sequence, before.Sequence) |
                    (filters.Eq(row => row.Sequence, before.Sequence) & filters.Lt(row => row.Id, identity));
            }

            var projection = Builders<MongoDbPersistedMessageDocument>.Projection
                .Include(row => row.Id)
                .Include(row => row.Sequence)
                .Include(row => row.DisplayProjectionVersion)
                .Include(row => row.DisplayProjection);
            using var cursor = await this.messagesCollection.Find(
                    snapshot.Session,
                    filter,
                    new FindOptions { BatchSize = 1 })
                .Sort(Builders<MongoDbPersistedMessageDocument>.Sort
                    .Descending(row => row.Sequence).Descending(row => row.Id))
                .Limit(limits.Messages + 1)
                .Project<MongoDbPersistedMessageDocument>(projection)
                .ToCursorAsync(cancellationToken).ConfigureAwait(false);
            var messages = new List<AgentDisplayHistoryMessage>();
            var bytes = 0;
            long legacyBytes = 0;
            var more = false;
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (var row in cursor.Current)
                {
                    if (messages.Count == limits.Messages)
                    {
                        more = true;
                        break;
                    }
                    var (serialized, payloadBytes) = await this.ReadDisplayProjectionAsync(
                        snapshot, row, cancellationToken).ConfigureAwait(false);
                    legacyBytes += payloadBytes;
                    var size = AgentDisplayHistorySerialization.Utf8Bytes(serialized);
                    if (messages.Count > 0 && size > limits.Bytes - bytes)
                    {
                        more = true;
                        break;
                    }
                    messages.Add(AgentDisplayHistorySerialization.DeserializeProjection(serialized));
                    bytes += size;
                }
                if (more) break;
            }
            messages.Reverse();
            return new()
            {
                Messages = messages.ToArray(),
                Continuation = more ? messages[0].Position : null,
                LegacyPayloadBytesRead = legacyBytes,
            };
        }
        finally { snapshot.Gate.Release(); }
    }

    public async ValueTask<AIContent> ReadDisplayToolPayloadAsync(
        ReadAgentDisplayToolPayloadRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Payload.Revision != 1 || request.Payload.ContentIndex < 0 ||
            !ObjectId.TryParse(request.Payload.Occurrence, out var identity))
            throw new KeyNotFoundException("Tool payload occurrence or revision is unavailable.");
        var row = await this.messagesCollection.Aggregate()
            .Match(item => item.Id == identity && item.AgentSessionId == request.AgentSessionId)
            .Project(new BsonDocument("Content", new BsonDocument("$arrayElemAt",
                new BsonArray { "$Payload.contents", request.Payload.ContentIndex })))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null || !row.TryGetValue("Content", out var content) || !content.IsBsonDocument)
            throw new KeyNotFoundException("Tool payload content is unavailable.");
        return AgentDisplayHistorySerialization.DeserializeToolPayload(content.ToJson());
    }

    public async ValueTask<AgentDisplayRestoreMessage[]> ReadDisplayRestoreAsync(
        AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default)
    {
        var state = this.GetDisplaySnapshot(snapshot);
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (state.Released) throw new KeyNotFoundException("Display snapshot is no longer available.");
            var rows = await this.messagesCollection.Find(state.Session, state.Filter)
                .Sort(Builders<MongoDbPersistedMessageDocument>.Sort.Ascending(row => row.Sequence).Ascending(row => row.Id))
                .Project(row => new { row.Sequence, row.Id, row.Payload })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            return rows.Select(row => new AgentDisplayRestoreMessage(
                new() { Sequence = row.Sequence, Occurrence = row.Id.ToString() },
                JsonSerializer.Deserialize<ChatMessage>(row.Payload.ToJson(), AIJsonUtilities.DefaultOptions)
                    ?? throw new JsonException("Stored runtime message payload is empty."))).ToArray();
        }
        finally { state.Gate.Release(); }
    }

    public async ValueTask<AgentDisplayHistoryPage> ReadDisplayOccurrencesAsync(
        AgentDisplayHistorySnapshot snapshot, IReadOnlyList<AgentDisplayHistoryPosition> positions,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(positions.Count, AgentDisplayHistorySerialization.MaximumPageMessages);
        var state = this.GetDisplaySnapshot(snapshot);
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (state.Released) throw new KeyNotFoundException("Display snapshot is no longer available.");
            if (positions.Count == 0) return new() { Messages = [] };
            var identities = positions.Select(position => ObjectId.TryParse(position.Occurrence, out var identity)
                ? identity : throw new InvalidDataException("Display occurrence identity is malformed.")).ToArray();
            var filters = Builders<MongoDbPersistedMessageDocument>.Filter;
            var filter = state.Filter & filters.Or(positions.Select((position, index) =>
                filters.Eq(row => row.Id, identities[index]) & filters.Eq(row => row.Sequence, position.Sequence)));
            var projection = Builders<MongoDbPersistedMessageDocument>.Projection
                .Include(row => row.Id)
                .Include(row => row.Sequence)
                .Include(row => row.DisplayProjectionVersion)
                .Include(row => row.DisplayProjection);
            async IAsyncEnumerable<MongoDbPersistedMessageDocument> ReadRowsAsync()
            {
                using var cursor = await this.messagesCollection.Aggregate(
                        state.Session, new AggregateOptions { BatchSize = positions.Count })
                    .Match(filter)
                    .AppendStage<MongoDbPersistedMessageDocument>(new BsonDocument("$set", new BsonDocument("_displayRequestOrder",
                        new BsonDocument("$indexOfArray", new BsonArray
                        {
                            new BsonDocument("$literal", new BsonArray(identities.Select(identity => (BsonValue)identity))),
                            "$_id",
                        }))))
                    .Sort(new BsonDocument("_displayRequestOrder", 1))
                    .Project<MongoDbPersistedMessageDocument>(projection)
                    .ToCursorAsync(cancellationToken).ConfigureAwait(false);
                while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
                    foreach (var row in cursor.Current) yield return row;
            }
            await using var reader = ReadRowsAsync().GetAsyncEnumerator(cancellationToken);
            var projections = new Dictionary<ObjectId, (string Serialized, long LegacyBytes)>();
            var rows = new List<AgentDisplayHistoryMessage>();
            var bytes = 0;
            long legacyBytes = 0;
            for (var index = 0; index < positions.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!projections.TryGetValue(identities[index], out var projected))
                {
                    if (!await reader.MoveNextAsync().ConfigureAwait(false) ||
                        reader.Current.Id != identities[index] || reader.Current.Sequence != positions[index].Sequence)
                        throw new KeyNotFoundException("Display occurrence does not belong to this snapshot.");
                    projected = await this.ReadDisplayProjectionAsync(
                        state, reader.Current, cancellationToken).ConfigureAwait(false);
                    legacyBytes += projected.LegacyBytes;
                    projections.Add(identities[index], projected);
                }
                var message = AgentDisplayHistorySerialization.DeserializeProjection(projected.Serialized);
                if (message.Position.Sequence != positions[index].Sequence)
                    throw new KeyNotFoundException("Display occurrence does not belong to this snapshot.");
                var size = AgentDisplayHistorySerialization.Utf8Bytes(projected.Serialized);
                if (rows.Count > 0 && size > AgentDisplayHistorySerialization.MaximumPageBytes - bytes) break;
                rows.Add(message);
                bytes += size;
            }
            return new() { Messages = rows.ToArray(), LegacyPayloadBytesRead = legacyBytes };
        }
        finally { state.Gate.Release(); }
    }

    private async ValueTask<(string Serialized, long LegacyBytes)> ReadDisplayProjectionAsync(
        DisplaySnapshotState snapshot,
        MongoDbPersistedMessageDocument row,
        CancellationToken cancellationToken)
    {
        if (row.DisplayProjectionVersion is not null)
        {
            if (row.DisplayProjectionVersion != AgentDisplayHistorySerialization.ProjectionVersion)
                throw new NotSupportedException("Stored display projection version is unsupported.");
            return (row.DisplayProjection?.ToJson()
                ?? throw new JsonException("Stored display projection is missing."), 0);
        }
        var filters = Builders<MongoDbPersistedMessageDocument>.Filter;
        var packed = await this.messagesCollection.Find(
                snapshot.Session, snapshot.Filter & filters.Eq(item => item.Id, row.Id))
            .Project(item => item.Payload).SingleAsync(cancellationToken).ConfigureAwait(false);
        var original = packed.ToJson();
        var message = JsonSerializer.Deserialize<ChatMessage>(original, AIJsonUtilities.DefaultOptions)
            ?? throw new JsonException("Legacy message payload is empty.");
        var serialized = AgentDisplayHistorySerialization.SerializeProjection(message, new()
        {
            Sequence = row.Sequence, Occurrence = row.Id.ToString(),
        });
        // Only the derived projection changes; runtime payloads and occurrence identities stay immutable.
        await this.messagesCollection.UpdateOneAsync(
            filters.Eq(item => item.Id, row.Id) & filters.Eq(item => item.DisplayProjectionVersion, null),
            Builders<MongoDbPersistedMessageDocument>.Update
                .Set(item => item.DisplayProjectionVersion, AgentDisplayHistorySerialization.ProjectionVersion)
                .Set(item => item.DisplayProjection, BsonDocument.Parse(serialized)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return (serialized, AgentDisplayHistorySerialization.Utf8Bytes(original));
    }

    private DisplaySnapshotState GetDisplaySnapshot(AgentDisplayHistorySnapshot snapshot)
        => this.displaySnapshots.TryGetValue(snapshot.SnapshotId, out var state) &&
            state.AgentSessionId == snapshot.AgentSessionId
            ? state : throw new KeyNotFoundException("Display snapshot is no longer available.");

    public async ValueTask ReleaseDisplayHistoryAsync(
        AgentDisplayHistorySnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!this.displaySnapshots.TryGetValue(snapshot.SnapshotId, out var existing) ||
            existing.AgentSessionId != snapshot.AgentSessionId ||
            !this.displaySnapshots.TryRemove(snapshot.SnapshotId, out var removed))
            return;
        await removed.Gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            removed.Released = true;
            removed.Session.Dispose();
        }
        finally { removed.Gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref this.displayDisposed, 1);
        foreach (var (identity, snapshot) in this.displaySnapshots)
            await this.ReleaseDisplayHistoryAsync(new()
            {
                AgentSessionId = snapshot.AgentSessionId,
                SnapshotId = identity,
                Count = 0,
            }).ConfigureAwait(false);
    }
}
