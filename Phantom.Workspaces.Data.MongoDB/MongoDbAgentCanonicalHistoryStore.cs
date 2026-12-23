using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Data.MongoDB;

public sealed partial class MongoDbAgentPersistenceStore : IAgentCanonicalHistoryStore, IAgentCanonicalHistoryIngestionStore
{
    private readonly CanonicalBackend canonicalBackend;
    private readonly AgentCanonicalHistoryLedger canonicalHistory;
    internal Func<CancellationToken, ValueTask>? BeforeCanonicalCommitAsync { get; set; }
    internal Func<CancellationToken, ValueTask>? AfterCanonicalCommitAsync { get; set; }
    internal Func<CancellationToken, ValueTask>? BeforeCanonicalTransactionAsync { get; set; }
    internal Action<Task>? CanonicalTransientAdmissionBlocked { get; set; }
    internal int CanonicalStagedTransientCount => this.canonicalBackend.StagedTransientCount;

    public ValueTask<AgentCanonicalHistoryHead?> ReadCanonicalHeadAsync(
        string sessionId, CancellationToken cancellationToken = default)
        => this.canonicalHistory.ReadCanonicalHeadAsync(sessionId, cancellationToken);
    public ValueTask<AgentCanonicalHistoryHead> ClaimCanonicalWriterAsync(
        string sessionId, AgentCanonicalHistoryHead? expected, Guid writerId, CancellationToken cancellationToken = default)
        => this.canonicalHistory.ClaimCanonicalWriterAsync(sessionId, expected, writerId, cancellationToken);
    public ValueTask<AgentCanonicalHistoryHead> CommitCanonicalHistoryAsync(
        AgentCanonicalHistoryWrite request, CancellationToken cancellationToken = default)
        => this.canonicalHistory.CommitCanonicalHistoryAsync(request, cancellationToken);
    public ValueTask<AgentCanonicalHistoryHead> DiscardTransientCanonicalHistoryAsync(
        AgentCanonicalHistoryHead head, CancellationToken cancellationToken = default)
        => this.canonicalHistory.DiscardTransientCanonicalHistoryAsync(head, cancellationToken);
    public ValueTask<AgentDisplayHistorySnapshot> OpenCanonicalSnapshotAsync(
        string sessionId, AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken = default)
        => this.canonicalHistory.OpenCanonicalSnapshotAsync(sessionId, cursor, cancellationToken);
    public ValueTask<AgentDisplayHistoryPage> ReadCanonicalPageAsync(
        ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
        => this.canonicalHistory.ReadCanonicalPageAsync(request, cancellationToken);
    public ValueTask<AgentCanonicalHistoryChange[]> ReadCanonicalChangesAsync(
        string sessionId, AgentCanonicalHistoryCursor after, AgentCanonicalHistoryCursor through,
        int maximumChanges = 64, CancellationToken cancellationToken = default)
        => this.canonicalHistory.ReadCanonicalChangesAsync(sessionId, after, through, maximumChanges, cancellationToken);
    public ValueTask<ChatMessage> ReadCanonicalMessageAsync(
        string sessionId, Guid streamId, AgentCanonicalHistoryOccurrence occurrence, CancellationToken cancellationToken = default)
        => this.canonicalHistory.ReadCanonicalMessageAsync(sessionId, streamId, occurrence, cancellationToken);
    public ValueTask<AIContent> ReadCanonicalToolAsync(
        string sessionId, Guid streamId, AgentDisplayToolPayloadReference payload, CancellationToken cancellationToken = default)
        => this.canonicalHistory.ReadCanonicalToolAsync(sessionId, streamId, payload, cancellationToken);

    public async ValueTask<AgentCanonicalHistoryHead> AdoptPendingCanonicalHistoryAsync(
        AgentCanonicalHistoryHead head, bool includeNewOccurrences, CancellationToken cancellationToken = default)
    {
        var filters = Builders<MongoDbPersistedMessageDocument>.Filter;
        var pendingFilter = filters.Eq(row => row.AgentSessionId, head.SessionId) &
            filters.Eq(row => row.CanonicalIngressPending, true);
        var covered = includeNewOccurrences ? null :
            await this.canonicalHistory.ReadAcceptedDurableOccurrencesAsync(head, cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var selection = this.messagesCollection.Find(pendingFilter).SortBy(row => row.Sequence).Limit(200);
            var pending = includeNewOccurrences
                ? await selection.ToListAsync(cancellationToken).ConfigureAwait(false)
                : await selection.Project(row => new MongoDbPersistedMessageDocument
                    { Id = row.Id, Sequence = row.Sequence }).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (pending.Count == 0) return head;
            var rows = new List<AgentCanonicalHistoryRow>();
            var acknowledged = new List<ObjectId>();
            foreach (var row in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var accepted = covered?.Contains(row.Id.ToString()) == true ||
                    await this.canonicalBackend.ContainsOccurrenceAsync(head.SessionId, head.Cursor.StreamId,
                        row.Id.ToString(), cancellationToken).ConfigureAwait(false);
                if (!accepted && !includeNewOccurrences) continue;
                acknowledged.Add(row.Id);
                if (!accepted)
                    rows.Add(new(new(new() { Occurrence = row.Id.ToString(), Sequence = row.Sequence }, 1), DecodeMessage(row.Payload)));
            }
            if (acknowledged.Count == 0) return head;
            if (rows.Count != 0)
                head = await this.canonicalHistory.CommitCanonicalHistoryAsync(new(head.SessionId, head.WriterId,
                    Guid.NewGuid(), head.Cursor, new(System.Collections.Specialized.NotifyCollectionChangedAction.Add,
                        -1, head.Count, 0, rows.ToArray())), cancellationToken).ConfigureAwait(false);
            await this.messagesCollection.UpdateManyAsync(
                filters.Eq(row => row.AgentSessionId, head.SessionId) & filters.In(row => row.Id, acknowledged),
                Builders<MongoDbPersistedMessageDocument>.Update.Set(row => row.CanonicalIngressPending, false),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    private static ChatMessage DecodeMessage(BsonDocument payload)
        => JsonSerializer.Deserialize<ChatMessage>(payload.ToJson(), AIJsonUtilities.DefaultOptions)
            ?? throw new InvalidDataException("A durable ingress message is empty.");

    private sealed class CanonicalBackend(
        IMongoDatabase database, string collectionName, MongoDbAgentPersistenceStore owner) : IAgentCanonicalHistoryBackend
    {
        private readonly IMongoCollection<BsonDocument> documents = database.GetCollection<BsonDocument>(collectionName);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AgentCanonicalHistoryBody>
            transientBodies = new(StringComparer.Ordinal);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TransientPublication>
            transientPublications = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TransientPublication>
            pendingTransientPublications = new();
        private const int MaximumTransientPublications = 8;
        private readonly SemaphoreSlim transientPublicationCapacity = new(
            MaximumTransientPublications, MaximumTransientPublications);
        public int StagedTransientCount => this.pendingTransientPublications.Count;
        private const int ChunkBytes = 1024 * 1024;
        private static string SessionKey(string sessionId)
            => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)));
        private static string Prefix(string sessionId, Guid streamId) => $"{SessionKey(sessionId)}/{streamId:N}";
        private static string BodyKey(string sessionId, Guid streamId, string occurrence, long revision, int part)
            => $"{Prefix(sessionId, streamId)}/body/{SessionKey(occurrence)}/{revision}/{part}";
        private static string Encode<T>(T value) => JsonSerializer.Serialize(value, AIJsonUtilities.DefaultOptions);
        private static T Decode<T>(string value) => JsonSerializer.Deserialize<T>(value, AIJsonUtilities.DefaultOptions)
            ?? throw new InvalidDataException("A committed canonical document is empty.");
        private Task<BsonDocument?> FindAsync(string id, CancellationToken token)
            => this.documents.Find(new BsonDocument("_id", id)).FirstOrDefaultAsync(token)!;

        public async ValueTask<AgentCanonicalHistoryHead?> ReadHeadAsync(string sessionId, CancellationToken cancellationToken)
        {
            var value = await this.FindAsync($"head/{SessionKey(sessionId)}", cancellationToken).ConfigureAwait(false);
            if (value is null) return null;
            var head = Decode<AgentCanonicalHistoryHead>(value["json"].AsString);
            await this.ReconcileTransientPublicationsAsync(head, cancellationToken).ConfigureAwait(false);
            return head;
        }

        public async ValueTask<AgentCanonicalHistoryHead> ClaimAsync(string sessionId, AgentCanonicalHistoryHead? expected,
            Guid writerId, CancellationToken cancellationToken)
        {
            var pendingBeforeClaim = this.pendingTransientPublications.Values.ToArray();
            using var session = await database.Client.StartSessionAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var result = await session.WithTransactionAsync(async (transaction, token) =>
            {
                var id = $"head/{SessionKey(sessionId)}";
                var current = await this.documents.Find(transaction, new BsonDocument("_id", id))
                    .FirstOrDefaultAsync(token).ConfigureAwait(false);
                var actual = current is null ? null : Decode<AgentCanonicalHistoryHead>(current["json"].AsString);
                if (actual != expected) throw new InvalidOperationException("The canonical writer claim is stale.");
                var next = expected is null
                    ? new AgentCanonicalHistoryHead(sessionId, new(Guid.NewGuid(), 0), writerId, null, 0)
                    : expected with { WriterId = writerId };
                var document = new BsonDocument { ["_id"] = id, ["json"] = Encode(next) };
                if (current is null)
                {
                    await this.documents.InsertOneAsync(transaction, document, cancellationToken: token).ConfigureAwait(false);
                    var initial = new AgentCanonicalHistoryCommit(next, Guid.Empty, string.Empty,
                        System.Collections.Specialized.NotifyCollectionChangedAction.Reset, -1, -1, 0, []);
                    await this.WriteBlobAsync(transaction, $"{Prefix(sessionId, next.Cursor.StreamId)}/version/0",
                        Encode(initial), token).ConfigureAwait(false);
                    await this.documents.InsertOneAsync(transaction, new BsonDocument
                    {
                        ["_id"] = $"{Prefix(sessionId, next.Cursor.StreamId)}/version-head/0",
                        ["json"] = Encode(next),
                    }, cancellationToken: token).ConfigureAwait(false);
                }
                else
                    await this.documents.ReplaceOneAsync(transaction, new BsonDocument("_id", id),
                        document, cancellationToken: token).ConfigureAwait(false);
                return next;
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            await this.ReconcileTransientPublicationsAsync(
                result, cancellationToken, pendingBeforeClaim, writerFenced: true).ConfigureAwait(false);
            return result;
        }

        public async ValueTask<AgentCanonicalHistoryCommit?> ReadCommandAsync(
            string sessionId, Guid streamId, Guid commandId, CancellationToken cancellationToken)
        {
            var value = await this.FindAsync($"{Prefix(sessionId, streamId)}/command/{commandId:N}",
                cancellationToken).ConfigureAwait(false);
            if (value is not null) this.ConfirmTransientPublication(value);
            return value is null ? null : await this.ReadCommitAsync(sessionId,
                new(streamId, value["version"].AsInt64), cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<AgentCanonicalHistoryCommit> ReadCommitAsync(
            string sessionId, AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken)
            => Decode<AgentCanonicalHistoryCommit>(await this.ReadBlobAsync(
                $"{Prefix(sessionId, cursor.StreamId)}/version/{cursor.Version}", cancellationToken).ConfigureAwait(false));

        public async ValueTask<AgentCanonicalOrderNode> ReadNodeAsync(
            string sessionId, Guid streamId, Guid nodeId, CancellationToken cancellationToken)
            => Decode<AgentCanonicalOrderNode>(await this.ReadBlobAsync(
                $"{Prefix(sessionId, streamId)}/node/{nodeId:N}", cancellationToken).ConfigureAwait(false));

        public async ValueTask<AgentCanonicalHistoryHead> ReadVersionHeadAsync(
            string sessionId, AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken)
        {
            var value = await this.FindAsync(
                $"{Prefix(sessionId, cursor.StreamId)}/version-head/{cursor.Version}", cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("The committed canonical cut is unavailable.");
            return Decode<AgentCanonicalHistoryHead>(value["json"].AsString);
        }

        public async ValueTask<AgentCanonicalHistoryHead> PublishAsync(
            AgentCanonicalHistoryPlan plan, CancellationToken cancellationToken)
        {
            TransientPublication? publication = null;
            var bodies = plan.Bodies.Where(body => body.IsTransient).ToDictionary(
                body => BodyKey(plan.Expected.SessionId, plan.Expected.Cursor.StreamId,
                    body.Occurrence, body.Revision, -1),
                body => body with { Contents = body.Contents.ToArray() }, StringComparer.Ordinal);
            if (bodies.Count != 0)
            {
                var admission = this.transientPublicationCapacity.WaitAsync(cancellationToken);
                if (!admission.IsCompleted) owner.CanonicalTransientAdmissionBlocked?.Invoke(admission);
                await admission.ConfigureAwait(false);
                publication = new(Guid.NewGuid(), plan.Expected, plan.Commit.CommandId, bodies);
                if (!this.transientPublications.TryAdd(publication.Id, publication))
                {
                    this.transientPublicationCapacity.Release();
                    throw new InvalidOperationException("A transient publication identity was already allocated.");
                }
                this.pendingTransientPublications[publication.Id] = publication;
            }
            var prepared = false;
            var completed = false;
            var createdTransientMarker = false;
            try
            {
                if (owner.BeforeCanonicalTransactionAsync is { } beforeTransaction)
                    await beforeTransaction(cancellationToken).ConfigureAwait(false);
                using var session = await database.Client.StartSessionAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                var result = await session.WithTransactionAsync(async (transaction, token) =>
                {
                    prepared = false;
                    createdTransientMarker = false;
                    var prefix = Prefix(plan.Expected.SessionId, plan.Expected.Cursor.StreamId);
                    var commandId = $"{prefix}/command/{plan.Commit.CommandId:N}";
                    var committed = await this.documents.Find(transaction, new BsonDocument("_id", commandId))
                        .FirstOrDefaultAsync(token).ConfigureAwait(false);
                    if (committed is not null)
                    {
                        if (committed["digest"].AsString != plan.Commit.Digest)
                            throw new InvalidOperationException("Conflicting canonical command replay.");
                        return Decode<AgentCanonicalHistoryHead>(committed["head"].AsString);
                    }
                    var headId = $"head/{SessionKey(plan.Expected.SessionId)}";
                    var current = await this.documents.Find(transaction, new BsonDocument("_id", headId))
                        .FirstOrDefaultAsync(token).ConfigureAwait(false);
                    if (current is null || Decode<AgentCanonicalHistoryHead>(current["json"].AsString) != plan.Expected)
                        throw new InvalidOperationException("The canonical commit was fenced by a different writer or frontier.");
                    foreach (var node in plan.Nodes)
                        await this.WriteBlobAsync(transaction, $"{prefix}/node/{node.Id:N}", Encode(node), token).ConfigureAwait(false);
                    foreach (var body in plan.Bodies)
                    {
                        if (body.IsTransient)
                        {
                            createdTransientMarker |= await this.WriteTransientMarkerAsync(
                                transaction, publication!, body, token).ConfigureAwait(false);
                            continue;
                        }
                        for (var part = -2; part < body.Contents.Length; part++)
                        {
                            var key = BodyKey(plan.Expected.SessionId, plan.Expected.Cursor.StreamId,
                                body.Occurrence, body.Revision, part);
                            if (part >= 0 && body.ContentReferences.Length != 0 &&
                                body.ContentReferences[part] is { } reference)
                                await this.WriteContentReferenceAsync(transaction, key, reference, token).ConfigureAwait(false);
                            else await this.WriteBlobAsync(transaction, key,
                                part switch { -2 => body.Projection, -1 => body.Metadata, _ => body.Contents[part] },
                                token).ConfigureAwait(false);
                        }
                    }
                    await this.WriteBlobAsync(transaction, $"{prefix}/version/{plan.Commit.Head.Cursor.Version}",
                        Encode(plan.Commit), token).ConfigureAwait(false);
                    var command = new BsonDocument
                    {
                        ["_id"] = commandId, ["version"] = plan.Commit.Head.Cursor.Version, ["digest"] = plan.Commit.Digest,
                        ["head"] = Encode(plan.Commit.Head),
                    };
                    if (createdTransientMarker) command["transientPublication"] = publication!.Id.ToString("N");
                    await this.documents.InsertOneAsync(transaction, command, cancellationToken: token).ConfigureAwait(false);
                    await this.documents.InsertOneAsync(transaction, new BsonDocument
                    {
                        ["_id"] = $"{prefix}/version-head/{plan.Commit.Head.Cursor.Version}",
                        ["json"] = Encode(plan.Commit.Head),
                    }, cancellationToken: token).ConfigureAwait(false);
                    await this.documents.ReplaceOneAsync(transaction, new BsonDocument("_id", headId),
                        new BsonDocument { ["_id"] = headId, ["json"] = Encode(plan.Commit.Head) },
                        cancellationToken: token).ConfigureAwait(false);
                    if (owner.BeforeCanonicalCommitAsync is { } beforeCommit)
                        await beforeCommit(token).ConfigureAwait(false);
                    prepared = true;
                    return plan.Commit.Head;
                }, cancellationToken: cancellationToken).ConfigureAwait(false);
                completed = true;
                if (owner.AfterCanonicalCommitAsync is { } afterCommit)
                    await afterCommit(cancellationToken).ConfigureAwait(false);
                await this.ReconcileTransientPublicationsAsync(result, cancellationToken).ConfigureAwait(false);
                return result;
            }
            finally
            {
                if (publication is not null)
                {
                    if (completed && createdTransientMarker) this.ConfirmTransientPublication(publication);
                    else if (completed || !prepared) this.DiscardTransientPublication(publication);
                    // A prepared commit with an unknown outcome keeps bounded private staging until
                    // its exact receipt or a later committed writer/frontier proves its outcome.
                }
            }
        }

        private async Task<bool> WriteTransientMarkerAsync(
            IClientSessionHandle transaction, TransientPublication publication,
            AgentCanonicalHistoryBody body, CancellationToken cancellationToken)
        {
            var key = BodyKey(publication.Expected.SessionId, publication.Expected.Cursor.StreamId,
                body.Occurrence, body.Revision, -1);
            var existing = await this.documents.Find(transaction, new BsonDocument("_id", key))
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!existing.Contains("transientPublication"))
                    throw new InvalidOperationException("An immutable canonical revision cannot be overwritten.");
                var original = this.GetCommittedTransientBody(existing, key);
                if (original.Metadata != body.Metadata || original.Projection != body.Projection ||
                    !original.Contents.SequenceEqual(body.Contents))
                    throw new InvalidOperationException("An immutable transient canonical revision cannot be overwritten.");
                return false;
            }
            await this.documents.InsertOneAsync(transaction, new BsonDocument
            {
                ["_id"] = key, ["transientPublication"] = publication.Id.ToString("N"),
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }

        private AgentCanonicalHistoryBody GetCommittedTransientBody(BsonDocument marker, string key,
            bool requireProjection = false)
        {
            var identity = Guid.ParseExact(marker["transientPublication"].AsString, "N");
            if (!this.transientPublications.TryGetValue(identity, out var publication) ||
                !publication.Bodies.TryGetValue(key, out var body))
            {
                if (requireProjection) throw new AgentCanonicalHistoryTransientUnavailableException();
                throw new KeyNotFoundException("The committed transient canonical revision is no longer retained.");
            }
            this.ConfirmTransientPublication(publication);
            return body;
        }

        private void ConfirmTransientPublication(BsonDocument receipt)
        {
            if (receipt.TryGetValue("transientPublication", out var value) &&
                this.transientPublications.TryGetValue(Guid.ParseExact(value.AsString, "N"), out var publication))
                this.ConfirmTransientPublication(publication);
        }

        private void ConfirmTransientPublication(TransientPublication publication)
        {
            foreach (var pair in publication.Bodies)
                this.transientBodies.TryAdd(pair.Key, pair.Value);
            this.ReleaseTransientAdmission(publication);
        }

        private void DiscardTransientPublication(TransientPublication publication)
        {
            this.transientPublications.TryRemove(publication.Id, out _);
            this.ReleaseTransientAdmission(publication);
        }

        private void ReleaseTransientAdmission(TransientPublication publication)
        {
            if (Interlocked.Exchange(ref publication.AdmissionReleased, 1) != 0) return;
            this.pendingTransientPublications.TryRemove(publication.Id, out _);
            this.transientPublicationCapacity.Release();
        }

        private async Task ReconcileTransientPublicationsAsync(
            AgentCanonicalHistoryHead head, CancellationToken cancellationToken,
            IReadOnlyCollection<TransientPublication>? candidates = null, bool writerFenced = false)
        {
            foreach (var publication in candidates ?? this.pendingTransientPublications.Values.ToArray())
            {
                var expected = publication.Expected;
                if (expected.SessionId != head.SessionId || expected.Cursor.StreamId != head.Cursor.StreamId ||
                    (expected.Cursor.Version >= head.Cursor.Version &&
                        (!writerFenced || expected.WriterId == head.WriterId)))
                    continue;
                // This committed fence orders after the candidate transaction's write to the same head.
                // Only its explicit command/publication receipt decides whether its bodies were accepted.
                var receipt = await this.FindAsync(
                    $"{Prefix(head.SessionId, head.Cursor.StreamId)}/command/{publication.CommandId:N}",
                    cancellationToken).ConfigureAwait(false);
                if (receipt is not null && receipt.TryGetValue("transientPublication", out var value) &&
                    value.AsString == publication.Id.ToString("N"))
                    this.ConfirmTransientPublication(publication);
                else this.DiscardTransientPublication(publication);
            }
        }

        private sealed class TransientPublication(
            Guid id, AgentCanonicalHistoryHead expected, Guid commandId,
            Dictionary<string, AgentCanonicalHistoryBody> bodies)
        {
            public Guid Id { get; } = id;
            public AgentCanonicalHistoryHead Expected { get; } = expected;
            public Guid CommandId { get; } = commandId;
            public Dictionary<string, AgentCanonicalHistoryBody> Bodies { get; } = bodies;
            public int AdmissionReleased;
        }

        private async Task WriteBlobAsync(IClientSessionHandle session, string id, string text, CancellationToken token)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            var old = await this.documents.Find(session, new BsonDocument("_id", id))
                .FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (old is not null)
            {
                if (old.Contains("transientPublication") || old.Contains("reference"))
                    throw new InvalidOperationException("An immutable transient canonical revision cannot be overwritten.");
                if (old["digest"].AsString != digest || old["bytes"].AsInt32 != bytes.Length)
                    throw new InvalidOperationException("An immutable canonical revision cannot be overwritten.");
                return;
            }

            var chunks = (bytes.Length + ChunkBytes - 1) / ChunkBytes;
            for (var index = 0; index < chunks; index++)
            {
                var start = index * ChunkBytes;
                await this.documents.InsertOneAsync(session, new BsonDocument
                {
                    ["_id"] = $"{id}/chunk/{index}",
                    ["payload"] = new BsonBinaryData(bytes.AsSpan(start, Math.Min(ChunkBytes, bytes.Length - start)).ToArray()),
                }, cancellationToken: token).ConfigureAwait(false);
            }
            await this.documents.InsertOneAsync(session, new BsonDocument
            {
                ["_id"] = id, ["chunks"] = chunks, ["bytes"] = bytes.Length, ["digest"] = digest,
            }, cancellationToken: token).ConfigureAwait(false);
        }

        private async Task WriteContentReferenceAsync(IClientSessionHandle session, string id,
            AgentCanonicalContentReference reference, CancellationToken token)
        {
            var value = Encode(reference);
            var old = await this.documents.Find(session, new BsonDocument("_id", id))
                .FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (old is not null)
            {
                if (!old.Contains("reference") || old["reference"].AsString != value)
                    throw new InvalidOperationException("An immutable canonical content reference cannot be overwritten.");
                return;
            }
            await this.documents.InsertOneAsync(session, new BsonDocument
                { ["_id"] = id, ["reference"] = value }, cancellationToken: token).ConfigureAwait(false);
        }

        private async Task<string> ReadBlobAsync(string id, CancellationToken token)
        {
            var manifest = await this.FindAsync(id, token).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("The committed canonical revision is unavailable.");
            var bytes = new byte[manifest["bytes"].AsInt32];
            var offset = 0;
            for (var index = 0; index < manifest["chunks"].AsInt32; index++)
            {
                var chunk = await this.FindAsync($"{id}/chunk/{index}", token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("A committed canonical chunk is missing.");
                var payload = chunk["payload"].AsBsonBinaryData.Bytes;
                if (payload.Length > bytes.Length - offset)
                    throw new InvalidDataException("A committed canonical chunk exceeds its manifest.");
                payload.CopyTo(bytes, offset);
                offset += payload.Length;
            }
            if (offset != bytes.Length ||
                Convert.ToHexString(SHA256.HashData(bytes)) != manifest["digest"].AsString)
                throw new InvalidDataException("The committed canonical payload does not match its manifest.");
            return Encoding.UTF8.GetString(bytes);
        }

        public async ValueTask<string> ReadPayloadAsync(string sessionId, Guid streamId, string occurrence,
            long revision, int part, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = BodyKey(sessionId, streamId, occurrence, revision, -1);
            if (!this.transientBodies.TryGetValue(key, out var body))
            {
                var marker = await this.FindAsync(key, cancellationToken).ConfigureAwait(false)
                    ?? throw new KeyNotFoundException("The committed canonical revision is unavailable.");
                if (marker.Contains("transientPublication"))
                    body = this.GetCommittedTransientBody(marker, key, requireProjection: part == -2);
            }
            if (body is not null)
                return part switch
                {
                    -2 => body.Projection, -1 => body.Metadata,
                    _ when part >= 0 => body.Contents[part],
                    _ => throw new ArgumentOutOfRangeException(nameof(part)),
                };
            var partKey = BodyKey(sessionId, streamId, occurrence, revision, part);
            if (part >= 0 && await this.FindAsync(partKey, cancellationToken).ConfigureAwait(false) is { } manifest &&
                manifest.Contains("reference"))
            {
                var reference = Decode<AgentCanonicalContentReference>(manifest["reference"].AsString);
                await this.ValidateContentReferenceAsync(sessionId, streamId, reference, cancellationToken).ConfigureAwait(false);
                partKey = BodyKey(sessionId, streamId, reference.Occurrence, reference.Revision, reference.ContentIndex);
            }
            return await this.ReadBlobAsync(partKey,
                cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask ValidateContentReferenceAsync(string sessionId, Guid streamId,
            AgentCanonicalContentReference reference, CancellationToken token)
        {
            if (reference.ContentIndex < 0 || reference.Revision <= 0 || string.IsNullOrWhiteSpace(reference.Occurrence))
                throw new InvalidDataException("A canonical content reference requires an existing direct durable part.");
            var metadata = await this.FindAsync(BodyKey(sessionId, streamId, reference.Occurrence,
                reference.Revision, -1), token).ConfigureAwait(false);
            var part = await this.FindAsync(BodyKey(sessionId, streamId, reference.Occurrence,
                reference.Revision, reference.ContentIndex), token).ConfigureAwait(false);
            if (metadata is null || metadata.Contains("transientPublication") ||
                part is null || part.Contains("reference") || !part.Contains("digest"))
                throw new InvalidDataException("A canonical content reference requires an existing direct durable part.");
        }

        public async ValueTask<bool> ContainsOccurrenceAsync(
            string sessionId, Guid streamId, string occurrence, CancellationToken cancellationToken)
            => this.transientBodies.ContainsKey(BodyKey(sessionId, streamId, occurrence, 1, -1)) ||
                await this.FindAsync(BodyKey(sessionId, streamId, occurrence, 1, -1),
                cancellationToken).ConfigureAwait(false) is not null;
    }
}
