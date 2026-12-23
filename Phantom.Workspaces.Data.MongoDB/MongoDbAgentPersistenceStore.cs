using System.Text.Json;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Data.MongoDB;

public sealed partial class MongoDbAgentPersistenceStore : IAgentPersistenceStore, IAgentDisplayHistoryPrefixStore, IAgentDisplayHistoryWriter, IAsyncDisposable
{
    private readonly IMongoCollection<MongoDbPersistedSessionDocument> sessionsCollection;
    private readonly IMongoCollection<MongoDbPersistedDefinitionDocument> definitionsCollection;
    private readonly IMongoCollection<MongoDbPersistedMessageDocument> messagesCollection;
    private readonly IMongoCollection<MongoDbSubAgentManifestDocument> subAgentManifestCollection;
    private readonly TimeProvider timeProvider;

    public MongoDbAgentPersistenceStore(
        IMongoDatabase database,
        string collectionName,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (string.IsNullOrWhiteSpace(collectionName))
        {
            throw new ArgumentException("Collection name is required.", nameof(collectionName));
        }

        this.sessionsCollection = database.GetCollection<MongoDbPersistedSessionDocument>($"{collectionName}-sessions");
        this.definitionsCollection = database.GetCollection<MongoDbPersistedDefinitionDocument>($"{collectionName}-definitions");
        this.messagesCollection = database.GetCollection<MongoDbPersistedMessageDocument>($"{collectionName}-messages");
        this.subAgentManifestCollection = database.GetCollection<MongoDbSubAgentManifestDocument>($"{collectionName}-sub-agent-manifests");
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.displayIndex = new(this.CreateDisplayIndexAsync);
        this.canonicalBackend = new(database, $"{collectionName}-canonical-history", this);
        this.canonicalHistory = new(this.canonicalBackend);
    }

    public async ValueTask StoreAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
        => _ = await this.StoreDisplayHistoryAsync(request, cancellationToken).ConfigureAwait(false);

    public async ValueTask<AgentDisplayHistoryCommit> StoreDisplayHistoryAsync(
        StoreRequestAgent request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Agent.AgentSessionId);

        if (request.Agent.AgentSessionJson is not null || request.Agent.SubAgentLifecycleState is not null)
        {
            // Lifecycle-only writes and ordinary message persistence must not replace each
            // other's fields. In particular a later transcript flush must retain cancellation.
            var builder = Builders<MongoDbPersistedSessionDocument>.Update;
            var update = builder.SetOnInsert(x => x.AgentSessionId, request.Agent.AgentSessionId)
                .Set(x => x.UpdatedUtc, request.Agent.LastUpdatedUtc ?? this.timeProvider.GetUtcNow().UtcDateTime);
            if (request.Agent.AgentSessionJson is { } sessionJson)
                update = update.Set(x => x.AgentSessionJson, sessionJson);
            if (request.Agent.CopilotSdkSessionId is { } sdkSessionId)
                update = update.Set(x => x.CopilotSdkSessionId, sdkSessionId);
            if (request.Agent.SubAgentLifecycleState is { } state)
                update = update.Set(x => x.SubAgentLifecycleState, state);
            await this.sessionsCollection.UpdateOneAsync(
                    filter: Builders<MongoDbPersistedSessionDocument>.Filter.Eq(static x => x.AgentSessionId, request.Agent.AgentSessionId),
                    update: update,
                    options: new UpdateOptions { IsUpsert = true },
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        if (request.Agent.AgentDefinitionJson is not null)
        {
            var persistedDefinitionDocument = new MongoDbPersistedDefinitionDocument
            {
                AgentSessionId = request.Agent.AgentSessionId,
                AgentDefinitionJson = request.Agent.AgentDefinitionJson,
                UpdatedUtc = this.timeProvider.GetUtcNow().UtcDateTime,
            };

            await this.definitionsCollection.ReplaceOneAsync(
                    filter: Builders<MongoDbPersistedDefinitionDocument>.Filter.Eq(static x => x.AgentSessionId, request.Agent.AgentSessionId),
                    replacement: persistedDefinitionDocument,
                    options: new ReplaceOptions { IsUpsert = true },
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        var newMessages = request.NewMessages ?? [];
        if (newMessages.Length == 0)
        {
            return new() { AgentSessionId = request.Agent.AgentSessionId, Messages = [] };
        }

        var nextSequence = await this.AllocateSequencesAsync(
            request.Agent.AgentSessionId,
            newMessages.Length,
            cancellationToken).ConfigureAwait(false);
        var documents = newMessages.Select((message, index) =>
        {
            var identity = ObjectId.GenerateNewId();
            var position = new AgentDisplayHistoryPosition
            {
                Sequence = nextSequence + index,
                Occurrence = identity.ToString(),
            };
            return new MongoDbPersistedMessageDocument
            {
                Id = identity,
                AgentSessionId = request.Agent.AgentSessionId,
                Sequence = position.Sequence,
                MessageId = message.MessageId,
                AssistantRunId = message.AdditionalProperties?.GetValueOrDefault("phantomAssistantRunId")?.ToString(),
                Payload = BsonDocument.Parse(JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions)),
                DisplayProjectionVersion = AgentDisplayHistorySerialization.ProjectionVersion,
                DisplayProjection = BsonDocument.Parse(
                    AgentDisplayHistorySerialization.SerializeProjection(message, position)),
                CanonicalIngressPending = !request.IsSdkTranscriptWrite,
            };
        }).ToArray();

        var accepted = documents.Select(document => AgentDisplayHistorySerialization.DeserializeProjection(
            document.DisplayProjection!.ToJson())).ToArray();
        await this.messagesCollection.InsertManyAsync(
                documents,
                new InsertManyOptions { IsOrdered = true },
                cancellationToken)
            .ConfigureAwait(false);
        return new()
        {
            AgentSessionId = request.Agent.AgentSessionId,
            Messages = accepted,
        };
    }

    public async ValueTask<PersistedAgent?> RestoreAsync(
        RestoreRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AgentSessionId);

        var sessionDocument = await this.sessionsCollection
            .Find(Builders<MongoDbPersistedSessionDocument>.Filter.Eq(static x => x.AgentSessionId, request.AgentSessionId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (sessionDocument is null)
        {
            return null;
        }

        var definitionDocument = await this.definitionsCollection
            .Find(Builders<MongoDbPersistedDefinitionDocument>.Filter.Eq(static x => x.AgentSessionId, request.AgentSessionId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var agentDefinitionJson = definitionDocument?.AgentDefinitionJson;
        if (agentDefinitionJson is null)
        {
            // Fix #1187: legacy hosted Copilot sub-agents were persisted before the router
            // wrote a full per-sub-agent AgentDefinition (or wrote only the two-field
            // synthetic {"kind":"prompt","model":{"provider":"github-copilot-subagent"}})
            // which round-tripped as null through PromptAgent. When we can prove this
            // session is a sub-agent (there is a manifest link pointing at it), substitute
            // the canonical full hosted-Copilot sub-agent definition so restore never
            // returns a null AgentDefinitionJson for hosted sub-agents.
            var subAgentManifestExists = await this.subAgentManifestCollection
                .Find(Builders<MongoDbSubAgentManifestDocument>.Filter.Eq(
                    static x => x.ChildSessionId,
                    request.AgentSessionId))
                .AnyAsync(cancellationToken)
                .ConfigureAwait(false);
            if (subAgentManifestExists)
            {
                agentDefinitionJson = CopilotSubAgentDefinitionDefaults.BuildBsonJson(
                    request.AgentSessionId);
            }
        }

        return new PersistedAgent
        {
            AgentSessionId = sessionDocument.AgentSessionId,
            AgentSessionJson = sessionDocument.AgentSessionJson,
            AgentDefinitionJson = agentDefinitionJson,
            CopilotSdkSessionId = sessionDocument.CopilotSdkSessionId,
            SubAgentLifecycleState = sessionDocument.SubAgentLifecycleState,
            LastUpdatedUtc = sessionDocument.UpdatedUtc == default
                ? null
                : sessionDocument.UpdatedUtc,
        };
    }

    public async ValueTask<ChatMessage[]> ReadMessagesAsync(
        ReadMessagesRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AgentSessionId);

        var documents = await this.messagesCollection
            .Find(Builders<MongoDbPersistedMessageDocument>.Filter.Eq(static x => x.AgentSessionId, request.AgentSessionId))
            .SortBy(static x => x.Sequence)
            .Project(static document => document.Payload)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return documents
            .Select(static payload =>
                JsonSerializer.Deserialize<ChatMessage>(payload.ToJson(), AIJsonUtilities.DefaultOptions)
                ?? throw new InvalidOperationException("Stored chat message payload could not be deserialized."))
            .ToArray();
    }

    private async Task<long> GetNextSequenceAsync(string agentSessionId, CancellationToken cancellationToken)
    {
        var lastSequence = await this.messagesCollection
            .Find(Builders<MongoDbPersistedMessageDocument>.Filter.Eq(static x => x.AgentSessionId, agentSessionId))
            .SortByDescending(static x => x.Sequence)
            .Limit(1)
            .Project(static document => (long?)document.Sequence)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return lastSequence is null ? 0 : lastSequence.Value + 1;
    }

    private async Task<long> AllocateSequencesAsync(
        string agentSessionId,
        int count,
        CancellationToken cancellationToken)
    {
        var recordedNextSequence = await this.GetNextSequenceAsync(agentSessionId, cancellationToken).ConfigureAwait(false);
        var sequenceField = BsonClassMap.LookupClassMap(typeof(MongoDbPersistedSessionDocument))
            .GetMemberMap(nameof(MongoDbPersistedSessionDocument.NextSequence)).ElementName;
        // Reserve atomically above both recorded messages and outstanding reservations.
        // Missing counters start at the recorded boundary without rewriting history.
        var allocation = new PipelineUpdateDefinition<MongoDbPersistedSessionDocument>(
            new[]
            {
                new BsonDocument("$set", new BsonDocument(sequenceField, new BsonDocument("$add", new BsonArray
                {
                    new BsonDocument("$max", new BsonArray { "$" + sequenceField, recordedNextSequence }),
                    count,
                }))),
            });
        var allocated = await this.sessionsCollection.FindOneAndUpdateAsync(
            Builders<MongoDbPersistedSessionDocument>.Filter.Eq(session => session.AgentSessionId, agentSessionId),
            allocation,
            new FindOneAndUpdateOptions<MongoDbPersistedSessionDocument>
            {
                IsUpsert = true,
                ReturnDocument = ReturnDocument.After,
            },
            cancellationToken).ConfigureAwait(false);
        return allocated.NextSequence!.Value - count;
    }

    public async ValueTask AddSubAgentLinkAsync(
        string parentSessionId,
        string childSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(childSessionId);

        var document = new MongoDbSubAgentManifestDocument
        {
            Id = $"{parentSessionId}/{childSessionId}",
            ParentSessionId = parentSessionId,
            ChildSessionId = childSessionId,
        };

        await this.subAgentManifestCollection.ReplaceOneAsync(
                filter: Builders<MongoDbSubAgentManifestDocument>.Filter.Eq(static x => x.Id, document.Id),
                replacement: document,
                options: new ReplaceOptions { IsUpsert = true },
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(
        string parentSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);

        var documents = await this.subAgentManifestCollection
            .Find(Builders<MongoDbSubAgentManifestDocument>.Filter.Eq(static x => x.ParentSessionId, parentSessionId))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return documents.Select(static d => new AgentSessionId(d.ChildSessionId)).ToList();
    }

    private sealed record MongoDbPersistedSessionDocument
    {
        [BsonId]
        public string AgentSessionId { get; init; } = string.Empty;

        public BsonDocument? AgentSessionJson { get; init; }

        public string? CopilotSdkSessionId { get; init; }
        public long? NextSequence { get; init; }
        public string? SubAgentLifecycleState { get; init; }

        public DateTime UpdatedUtc { get; init; }
    }

    private sealed record MongoDbPersistedDefinitionDocument
    {
        [BsonId]
        public string AgentSessionId { get; init; } = string.Empty;

        public BsonDocument? AgentDefinitionJson { get; init; }

        public DateTime UpdatedUtc { get; init; }
    }

    private sealed record MongoDbPersistedMessageDocument
    {
        [BsonId]
        public ObjectId Id { get; init; }

        public string AgentSessionId { get; init; } = string.Empty;

        public long Sequence { get; init; }

        public string? MessageId { get; init; }

        public string? AssistantRunId { get; init; }

        public BsonDocument Payload { get; init; } = new();

        public int? DisplayProjectionVersion { get; init; }

        public BsonDocument? DisplayProjection { get; init; }

        public bool CanonicalIngressPending { get; init; }
    }

    private sealed record MongoDbSubAgentManifestDocument
    {
        [BsonId]
        public string Id { get; init; } = string.Empty;

        public string ParentSessionId { get; init; } = string.Empty;

        public string ChildSessionId { get; init; } = string.Empty;
    }
}
