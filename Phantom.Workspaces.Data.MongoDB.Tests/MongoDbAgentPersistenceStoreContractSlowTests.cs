using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Tests;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Microsoft.Extensions.AI;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Phantom.Workspaces.Data.MongoDB.Tests;

/// <summary>
/// Runs the shared agent persistence store contract (store/restore, message ordering, sub-agent links)
/// against a fresh owned MongoDB replica set. All contract cases run automatically by inheritance
/// from <see cref="AgentPersistenceStoreContractTests"/>.
/// </summary>
[Trait("Category", "SlowDocker")]
[Collection(nameof(MongoDbAgentPersistenceStoreContractSlowTests))]
public sealed class MongoDbAgentPersistenceStoreContractSlowTests : AgentPersistenceStoreContractTests,
    IClassFixture<IsolatedCanonicalMongoFixture<MongoDbAgentPersistenceStoreContractSlowTests>>
{
    private readonly IsolatedCanonicalMongoFixture<MongoDbAgentPersistenceStoreContractSlowTests> _fixture;

    public MongoDbAgentPersistenceStoreContractSlowTests(IsolatedCanonicalMongoFixture<MongoDbAgentPersistenceStoreContractSlowTests> fixture)
    {
        _fixture = fixture;
    }

    protected override ValueTask<IAgentPersistenceStore> CreateStoreAsync()
    {
        return ValueTask.FromResult<IAgentPersistenceStore>(
            new MongoDbAgentPersistenceStore(_fixture.Database, "contract-test-agent-persistence"));
    }

    protected override async ValueTask ResetStoreAsync()
    {
        await _fixture.Database.DropCollectionAsync("contract-test-agent-persistence-sessions");
        await _fixture.Database.DropCollectionAsync("contract-test-agent-persistence-definitions");
        await _fixture.Database.DropCollectionAsync("contract-test-agent-persistence-messages");
        await _fixture.Database.DropCollectionAsync("contract-test-agent-persistence-sub-agent-manifests");
    }

    [Fact]
    public async Task DisplayHistory_AddressedReadsPreserveDuplicatesBudgetsAndExactMembership()
    {
        await this.ResetStoreAsync();
        await using var store = Assert.IsType<MongoDbAgentPersistenceStore>(await this.CreateStoreAsync());
        var messages = Enumerable.Range(0, 3)
            .Select(index => new ChatMessage(ChatRole.User, $"{index}:" + new string('x', 1_400_000)))
            .Append(new ChatMessage(ChatRole.User, new string('y', 4_300_000))).ToArray();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "addressed-budget" }, NewMessages = messages,
        });
        var snapshot = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = "addressed-budget" });
        try
        {
            var restored = await store.ReadDisplayRestoreAsync(snapshot);
            var positions = restored.Select(row => row.Position).ToArray();
            var bounded = await store.ReadDisplayOccurrencesAsync(snapshot, positions);
            Assert.Equal(messages.Take(2).Select(message => message.Text),
                bounded.Messages.Select(row => row.Message.Text));
            var repeated = await store.ReadDisplayOccurrencesAsync(snapshot, [positions[1], positions[1], positions[0]]);
            Assert.Equal([messages[1].Text, messages[1].Text], repeated.Messages.Select(row => row.Message.Text));
            var oversized = await store.ReadDisplayOccurrencesAsync(snapshot, [positions[3], positions[0]]);
            Assert.Equal(messages[3].Text, Assert.Single(oversized.Messages).Message.Text);
            Assert.Empty((await store.ReadDisplayOccurrencesAsync(snapshot, [])).Messages);
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await store.ReadDisplayOccurrencesAsync(snapshot, [positions[0] with { Occurrence = "not-an-object-id" }]));
            await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
                await store.ReadDisplayOccurrencesAsync(snapshot, [positions[0] with { Sequence = -1 }]));
            await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
                await store.ReadDisplayOccurrencesAsync(snapshot, [positions[0], new()
                {
                    Sequence = 100, Occurrence = ObjectId.GenerateNewId().ToString(),
                }, positions[1]]));
        }
        finally { await store.ReleaseDisplayHistoryAsync(snapshot); }
    }

    [Theory]
    [InlineData(2000)]
    [InlineData(4000)]
    public async Task DisplayHistory_ReorderedModernEofUsesOneProjectedDatabaseCommandPerBoundedBatch(int count)
    {
        await this.ResetStoreAsync();
        var commands = new ConcurrentQueue<CommandStartedEvent>();
        var settings = _fixture.Database.Client.Settings.Clone();
        var configure = settings.ClusterConfigurator;
        settings.ClusterConfigurator = cluster =>
        {
            configure?.Invoke(cluster);
            cluster.Subscribe<CommandStartedEvent>(command =>
            {
                if (command.DatabaseNamespace.DatabaseName == _fixture.Database.DatabaseNamespace.DatabaseName &&
                    command.CommandName is "find" or "aggregate" or "getMore")
                    commands.Enqueue(command);
            });
        };
        using var client = new MongoClient(settings);
        await using var store = new MongoDbAgentPersistenceStore(
            client.GetDatabase(_fixture.Database.DatabaseNamespace.DatabaseName), "contract-test-agent-persistence");
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "addressed-scaling" },
            NewMessages = Enumerable.Range(0, count).Select(index => new ChatMessage(ChatRole.Assistant,
            [
                new TextContent("ordinary-" + index),
                new FunctionCallContent("equal-call", "synthetic",
                    new Dictionary<string, object?> { ["complete"] = new string('p', 8192) }),
            ])).ToArray(),
        });
        var snapshot = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = "addressed-scaling" });
        try
        {
            var collection = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-messages");
            var persisted = await collection.Find(new BsonDocument("AgentSessionId", "addressed-scaling"))
                .Sort(new BsonDocument("Sequence", 1))
                .Project(new BsonDocument { ["_id"] = 1, ["Sequence"] = 1 }).ToListAsync();
            var order = Enumerable.Range(0, count).OrderBy(index => index % 7).ThenByDescending(index => index).ToArray();
            commands.Clear();
            var actual = new List<string>();
            AgentDisplayToolPayloadReference? payload = null;
            foreach (var batch in order.Chunk(200))
            {
                var positions = batch.Select(index => new AgentDisplayHistoryPosition
                {
                    Sequence = persisted[index]["Sequence"].AsInt64,
                    Occurrence = persisted[index]["_id"].AsObjectId.ToString(),
                }).ToArray();
                var page = await store.ReadDisplayOccurrencesAsync(snapshot, positions);
                Assert.Equal(positions, page.Messages.Select(row => row.Position));
                Assert.Equal(0, page.LegacyPayloadBytesRead);
                foreach (var row in page.Messages)
                {
                    actual.Add(row.Message.Text);
                    Assert.Null(Assert.Single(row.Message.Contents.OfType<FunctionCallContent>()).Arguments);
                    payload ??= Assert.Single(row.ToolPayloads);
                }
            }
            Assert.Equal(order.Select(index => "ordinary-" + index), actual);
            Assert.Equal(count / 200, commands.Count);
            Assert.All(commands, command => Assert.Equal("aggregate", command.CommandName));
            var complete = Assert.IsType<FunctionCallContent>(await store.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = "addressed-scaling", Payload = Assert.IsType<AgentDisplayToolPayloadReference>(payload),
            }));
            Assert.Equal(new string('p', 8192), complete.Arguments!["complete"]!.ToString());
        }
        finally { await store.ReleaseDisplayHistoryAsync(snapshot); }
    }

    [Fact]
    public async Task DisplayHistory_ReleasedPrefixRetainsItsMembershipAcrossAnEarlierReservationCommit()
    {
        await this.ResetStoreAsync();
        await using var store = Assert.IsType<MongoDbAgentPersistenceStore>(await this.CreateStoreAsync());
        var collection = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-messages");
        await collection.InsertManyAsync(new[]
        {
            CreateMessageDocument("renewed-hole", 10, new ChatMessage(ChatRole.User, "first")),
            CreateMessageDocument("renewed-hole", 30, new ChatMessage(ChatRole.User, "latest")),
        });
        var fence = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = "renewed-hole" });
        Assert.NotNull(fence.ReadTimestamp);
        await store.ReleaseDisplayHistoryAsync(fence);
        await collection.InsertOneAsync(CreateMessageDocument("renewed-hole", 20,
            new ChatMessage(ChatRole.User, "later commit into earlier reservation")));
        var reopened = await store.OpenDisplayHistoryAsync(new()
        {
            AgentSessionId = "renewed-hole", DisplayHistoryFence = fence,
        });
        try
        {
            var receipts = await store.ReadDisplayRestoreAsync(reopened);
            Assert.Equal(["first", "latest"], receipts.Select(row => row.Message.Text));
            Assert.Equal(fence.ReadTimestamp, reopened.ReadTimestamp);
            Assert.Equal(3, (await store.ReadMessagesAsync(new() { AgentSessionId = "renewed-hole" })).Length);
        }
        finally { await store.ReleaseDisplayHistoryAsync(reopened); }
    }

    [Fact]
    public async Task DisplayHistory_PairedRestoreAndAddressedProjectionUseTheSameSnapshotMembership()
    {
        await this.ResetStoreAsync();
        await using var store = Assert.IsType<MongoDbAgentPersistenceStore>(await this.CreateStoreAsync());
        var collection = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-messages");
        await collection.InsertManyAsync(new[]
        {
            CreateMessageDocument("paired-membership", 10, new ChatMessage(ChatRole.User, "equal")),
            CreateMessageDocument("paired-membership", 30, new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("call", "synthetic",
                    new Dictionary<string, object?> { ["complete"] = new string('x', 8192) })])),
        });
        var snapshot = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = "paired-membership" });
        try
        {
            await collection.InsertOneAsync(CreateMessageDocument("paired-membership", 20,
                new ChatMessage(ChatRole.User, "outside original membership")));
            var restored = await store.ReadDisplayRestoreAsync(snapshot);
            Assert.Equal(2, restored.Length);
            Assert.Equal("equal", restored[0].Message.Text);
            Assert.Equal(8192, Assert.IsType<FunctionCallContent>(Assert.Single(restored[1].Message.Contents))
                .Arguments!["complete"]!.ToString()!.Length);
            var addressed = await store.ReadDisplayOccurrencesAsync(snapshot, restored.Reverse().Select(row => row.Position).ToArray());
            Assert.Equal(restored.Reverse().Select(row => row.Position), addressed.Messages.Select(row => row.Position));
            Assert.Null(Assert.IsType<FunctionCallContent>(Assert.Single(addressed.Messages[0].Message.Contents)).Arguments);
            Assert.True(addressed.LegacyPayloadBytesRead > 8192);
            Assert.Equal(3, (await store.ReadMessagesAsync(new() { AgentSessionId = "paired-membership" })).Length);
        }
        finally { await store.ReleaseDisplayHistoryAsync(snapshot); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task DisplayHistory_ReleasedPrefixReopensWithoutIncludingLaterDurableWrites(int initialCount)
    {
        await this.ResetStoreAsync();
        await using var store = Assert.IsType<MongoDbAgentPersistenceStore>(await this.CreateStoreAsync());
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "renewed-prefix" },
            NewMessages = Enumerable.Range(0, initialCount)
                .Select(index => new ChatMessage(ChatRole.User, "original-" + index)).ToArray(),
        });
        var fence = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = "renewed-prefix" });
        await store.ReleaseDisplayHistoryAsync(fence);
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "renewed-prefix" },
            NewMessages = [new(ChatRole.User, "later durable row")],
        });
        var reopened = await store.OpenDisplayHistoryAsync(new()
        {
            AgentSessionId = "renewed-prefix", DisplayHistoryFence = fence,
        });
        try
        {
            Assert.Equal(initialCount, reopened.Count);
            Assert.Equal(fence.LastPosition, reopened.LastPosition);
            var page = await store.ReadDisplayHistoryAsync(new() { Snapshot = reopened });
            Assert.Equal(Enumerable.Range(0, initialCount).Select(index => "original-" + index),
                page.Messages.Select(row => row.Message.Text));
            Assert.Null(page.Continuation);
            Assert.Equal(initialCount + 1,
                (await store.ReadMessagesAsync(new() { AgentSessionId = "renewed-prefix" })).Length);
        }
        finally { await store.ReleaseDisplayHistoryAsync(reopened); }
    }

    [Fact]
    public async Task DisplayHistory_LegacyRowsConvertBoundedPagesWithoutChangingOriginalPayloads()
    {
        await this.ResetStoreAsync();
        var collection = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-messages");
        var original = Enumerable.Range(0, 5).Select(index => CreateMessageDocument(
            "legacy-display",
            index * 10,
            new ChatMessage(ChatRole.Assistant, [
                new TextContent($"ordinary-{index}"),
                new FunctionCallContent("equal-call", "read",
                    new Dictionary<string, object?> { ["body"] = new string('p', 8192) }),
            ]))).ToArray();
        await collection.InsertManyAsync(original);
        var store = Assert.IsAssignableFrom<IAgentDisplayHistoryStore>(await this.CreateStoreAsync());
        var snapshot = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = "legacy-display" });
        try
        {
            var page = await store.ReadDisplayHistoryAsync(new() { Snapshot = snapshot, MaximumMessages = 2 });
            Assert.Equal(new[] { "ordinary-3", "ordinary-4" }, page.Messages.Select(row => row.Message.Text));
            Assert.True(page.LegacyPayloadBytesRead > 8192 * 2);
            Assert.NotNull(page.Continuation);
            var converted = await collection.Find(new BsonDocument("DisplayProjectionVersion", 1)).ToListAsync();
            Assert.Equal(2, converted.Count);
            AgentDisplayHistoryPosition? continuation = page.Continuation;
            while (continuation is not null)
            {
                var older = await store.ReadDisplayHistoryAsync(new()
                {
                    Snapshot = snapshot,
                    Before = continuation,
                    MaximumMessages = 2,
                });
                Assert.InRange(older.Messages.Length, 1, 2);
                continuation = older.Continuation;
            }
        }
        finally { await store.ReleaseDisplayHistoryAsync(snapshot); }
        var after = await collection.Find(new BsonDocument()).Sort(new BsonDocument("Sequence", 1)).ToListAsync();
        Assert.Equal(original.Length, after.Count);
        for (var index = 0; index < after.Count; index++)
        {
            Assert.True(after[index].Contains("DisplayProjectionVersion"));
            Assert.True(after[index].Contains("DisplayProjection"));
            after[index].Remove("DisplayProjectionVersion");
            after[index].Remove("DisplayProjection");
            Assert.Equal(original[index], after[index]);
        }
        var convertedSnapshot = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = "legacy-display" });
        try
        {
            var page = await store.ReadDisplayHistoryAsync(new() { Snapshot = convertedSnapshot });
            Assert.Equal(5, page.Messages.Length);
            Assert.Equal(0, page.LegacyPayloadBytesRead);
        }
        finally { await store.ReleaseDisplayHistoryAsync(convertedSnapshot); }
    }

    [Fact]
    public async Task DisplayHistory_SnapshotExcludesLaterInsertIntoEarlierReservedSequence()
    {
        await this.ResetStoreAsync();
        var collection = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-messages");
        await collection.InsertManyAsync(new[]
        {
            CreateMessageDocument("display-fence", 10, new ChatMessage(ChatRole.User, "first")),
            CreateMessageDocument("display-fence", 30, new ChatMessage(ChatRole.User, "latest")),
        });
        var store = Assert.IsAssignableFrom<IAgentDisplayHistoryStore>(await this.CreateStoreAsync());
        var snapshot = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = "display-fence" });
        try
        {
            await collection.InsertOneAsync(CreateMessageDocument(
                "display-fence", 20, new ChatMessage(ChatRole.User, "later commit into reserved hole")));
            var recent = await store.ReadDisplayHistoryAsync(new() { Snapshot = snapshot, MaximumMessages = 1 });
            Assert.Equal("latest", Assert.Single(recent.Messages).Message.Text);
            var older = await store.ReadDisplayHistoryAsync(new()
            {
                Snapshot = snapshot,
                Before = recent.Continuation,
                MaximumMessages = 1,
            });
            Assert.Equal("first", Assert.Single(older.Messages).Message.Text);
            Assert.Null(older.Continuation);
            Assert.Equal(2, snapshot.Count);
        }
        finally { await store.ReleaseDisplayHistoryAsync(snapshot); }
    }

    [Fact]
    public async Task DisplayHistory_UnsupportedProjectionFailsWithoutRewritingAndDisposeReleasesSnapshots()
    {
        await this.ResetStoreAsync();
        var collection = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-messages");
        var original = CreateMessageDocument("future-display", 10, new ChatMessage(ChatRole.User, "retained original"));
        original["DisplayProjectionVersion"] = 99;
        original["DisplayProjection"] = new BsonDocument("future", true);
        await collection.InsertOneAsync(original);
        var store = Assert.IsType<MongoDbAgentPersistenceStore>(await this.CreateStoreAsync());
        var snapshot = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = "future-display" });
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await store.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }));
        Assert.Equal(original, await collection.Find(new BsonDocument("_id", original["_id"])).SingleAsync());
        await store.DisposeAsync();
        await store.DisposeAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            await store.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await store.OpenDisplayHistoryAsync(new() { AgentSessionId = "future-display" }));
    }

    [Fact]
    public async Task RestoreAsync_CurrentSessionSequenceField_RestoresAgent()
    {
        await this.ResetStoreAsync();
        var session = CreateSessionDocument("current-session");
        session["NextSequence"] = 100L;
        var definition = new BsonDocument
        {
            ["_id"] = "current-session",
            ["AgentDefinitionJson"] = CopilotSubAgentDefinitionDefaults.BuildBsonJson("current-session"),
            ["UpdatedUtc"] = session["UpdatedUtc"],
        };
        var sessions = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-sessions");
        var definitions = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-definitions");
        await sessions.InsertOneAsync(session);
        await definitions.InsertOneAsync(definition);
        var store = await this.CreateStoreAsync();

        var restored = await store.RestoreAsync(new() { AgentSessionId = "current-session" });

        Assert.NotNull(restored);
        Assert.Equal("current-session", restored.Value.AgentSessionId);
        Assert.Equal(session["AgentSessionJson"].AsBsonDocument, restored.Value.AgentSessionJson);
        Assert.Equal(definition["AgentDefinitionJson"].AsBsonDocument, restored.Value.AgentDefinitionJson);
        Assert.Equal("synthetic-sdk-session", restored.Value.CopilotSdkSessionId);
        Assert.Equal("completed", restored.Value.SubAgentLifecycleState);
        Assert.Equal(session["UpdatedUtc"].ToUniversalTime(), restored.Value.LastUpdatedUtc);
        Assert.Equal(session, await sessions.Find(new BsonDocument("_id", "current-session")).SingleAsync());
        Assert.Equal(definition, await definitions.Find(new BsonDocument("_id", "current-session")).SingleAsync());
    }

    [Fact]
    public async Task ReadMessagesAsync_CurrentMessageIdentityFields_PreservesOrderedPayloads()
    {
        await this.ResetStoreAsync();
        ChatMessage[] messages =
        [
            new(ChatRole.User, "first line\nsecond line"),
            new(ChatRole.Assistant,
                [new FunctionCallContent("synthetic-call", "read",
                    new Dictionary<string, object?> { ["path"] = "synthetic.txt" })]),
            new(ChatRole.Tool,
                [new FunctionResultContent("synthetic-call", "complete tool result"),
                 new UsageContent(new UsageDetails { InputTokenCount = 12, OutputTokenCount = 4 })]),
        ];
        var documents = messages.Select((message, index) =>
        {
            message.MessageId = $"synthetic-message-{index}";
            message.CreatedAt = new DateTimeOffset(2026, 11, 23, 0, 0, 0, TimeSpan.Zero).AddTicks(index);
            message.AdditionalProperties = new() { ["phantomAssistantRunId"] = "synthetic-run" };
            return CreateMessageDocument("current-messages", index * 10L, message);
        }).ToArray();
        var collection = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-messages");
        await collection.InsertManyAsync(documents.Reverse());
        var store = await this.CreateStoreAsync();

        var restored = await store.ReadMessagesAsync(new() { AgentSessionId = "current-messages" });

        Assert.Equal(messages.Length, restored.Length);
        for (var index = 0; index < messages.Length; index++)
        {
            Assert.Equal(
                JsonSerializer.Serialize(messages[index], AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(restored[index], AIJsonUtilities.DefaultOptions));
        }
        Assert.Equal(documents, await collection.Find(new BsonDocument()).Sort(new BsonDocument("Sequence", 1)).ToListAsync());
    }

    [Theory]
    [InlineData(100L, 100L)]
    [InlineData(null, 8L)]
    [InlineData(2L, 8L)]
    public async Task StoreAsync_ExistingSequenceReservation_AppendsBeyondReservedRange(
        long? nextSequence,
        long expectedSequence)
    {
        await this.ResetStoreAsync();
        var session = CreateSessionDocument("append-session");
        if (nextSequence.HasValue)
            session["NextSequence"] = nextSequence.Value;
        var sessions = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-sessions");
        var collection = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-messages");
        await sessions.InsertOneAsync(session);
        var originalMessage = CreateMessageDocument(
            "append-session",
            7,
            new(ChatRole.User, "retain the original") { MessageId = "original-message" });
        await collection.InsertOneAsync(originalMessage);
        var store = await this.CreateStoreAsync();
        var agent = new PersistedAgent { AgentSessionId = "append-session" };
        ChatMessage[] appended =
        [
            new(ChatRole.Assistant, "first append")
            {
                MessageId = "first-append",
                AdditionalProperties = new() { ["phantomAssistantRunId"] = "synthetic-run" },
            },
            new(ChatRole.User, "second append") { MessageId = "second-append" },
        ];

        await store.StoreAsync(new() { Agent = agent, NewMessages = appended });
        // A metadata-only write must retain the previously reserved range.
        await store.StoreAsync(new() { Agent = agent with { SubAgentLifecycleState = "cancelled" } });
        var independentStore = await this.CreateStoreAsync();
        await independentStore.StoreAsync(new()
        {
            Agent = agent,
            NewMessages = [new(ChatRole.Assistant, "independent append") { MessageId = "third-append" }],
        });

        var documents = await collection.Find(new BsonDocument()).Sort(new BsonDocument("Sequence", 1)).ToListAsync();
        Assert.Equal(originalMessage, documents[0]);
        Assert.Equal(
            new[] { 7L, expectedSequence, expectedSequence + 1, expectedSequence + 2 },
            documents.Select(document => document["Sequence"].AsInt64));
        Assert.Equal("first-append", documents[1]["MessageId"].AsString);
        Assert.Equal("synthetic-run", documents[1]["AssistantRunId"].AsString);
        Assert.Equal("second-append", documents[2]["MessageId"].AsString);
        Assert.Equal("third-append", documents[3]["MessageId"].AsString);
        var persistedSession = await sessions.Find(new BsonDocument("_id", "append-session")).SingleAsync();
        Assert.Equal(expectedSequence + 3, persistedSession["NextSequence"].AsInt64);
        Assert.Equal(session["AgentSessionJson"], persistedSession["AgentSessionJson"]);
        Assert.Equal(session["CopilotSdkSessionId"], persistedSession["CopilotSdkSessionId"]);
        Assert.Equal("cancelled", persistedSession["SubAgentLifecycleState"].AsString);
        var restored = await independentStore.ReadMessagesAsync(new() { AgentSessionId = "append-session" });
        Assert.Equal(
            new[] { "retain the original", "first append", "second append", "independent append" },
            restored.Select(message => message.Text));
    }

    [Theory]
    [InlineData("reserved")]
    [InlineData("without-allocator")]
    [InlineData("new")]
    public async Task StoreAsync_ConcurrentIndependentStores_ReserveDisjointContiguousBatches(string sessionShape)
    {
        await this.ResetStoreAsync();
        const string sessionId = "concurrent-session";
        const int writerCount = 8;
        const int batchSize = 3;
        var sessions = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-sessions");
        var collection = _fixture.Database.GetCollection<BsonDocument>("contract-test-agent-persistence-messages");
        var firstSequence = 0L;
        BsonDocument? originalMessage = null;
        if (sessionShape != "new")
        {
            var session = CreateSessionDocument(sessionId);
            firstSequence = sessionShape == "reserved" ? 100L : 8L;
            if (sessionShape == "reserved")
                session["NextSequence"] = firstSequence;
            await sessions.InsertOneAsync(session);
            originalMessage = CreateMessageDocument(sessionId, 7, new(ChatRole.User, "existing history"));
            await collection.InsertOneAsync(originalMessage);
        }
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writers = Enumerable.Range(0, writerCount).Select(async writer =>
        {
            var store = await this.CreateStoreAsync();
            await start.Task;
            await store.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = sessionId },
                NewMessages = Enumerable.Range(0, batchSize).Select(index =>
                    new ChatMessage(ChatRole.Assistant, $"writer-{writer}-message-{index}")
                    {
                        MessageId = $"writer-{writer}-message-{index}",
                    }).ToArray(),
            });
        }).ToArray();

        start.SetResult();
        await Task.WhenAll(writers);

        var documents = await collection.Find(new BsonDocument()).Sort(new BsonDocument("Sequence", 1)).ToListAsync();
        if (originalMessage is not null)
        {
            Assert.Equal(originalMessage, documents[0]);
            documents.RemoveAt(0);
        }
        Assert.Equal(
            Enumerable.Range(0, writerCount * batchSize).Select(index => firstSequence + index),
            documents.Select(document => document["Sequence"].AsInt64));
        for (var writer = 0; writer < writerCount; writer++)
        {
            var batch = documents.Where(document => document["MessageId"].AsString.StartsWith(
                $"writer-{writer}-",
                StringComparison.Ordinal)).ToArray();
            Assert.Equal(batchSize, batch.Length);
            Assert.Equal(
                Enumerable.Range(0, batchSize).Select(index => batch[0]["Sequence"].AsInt64 + index),
                batch.Select(document => document["Sequence"].AsInt64));
            Assert.Equal(
                Enumerable.Range(0, batchSize).Select(index => $"writer-{writer}-message-{index}"),
                batch.Select(document => document["MessageId"].AsString));
        }
        var persistedSession = await sessions.Find(new BsonDocument("_id", sessionId)).SingleAsync();
        Assert.Equal(firstSequence + writerCount * batchSize, persistedSession["NextSequence"].AsInt64);
        Assert.Single(await sessions.Find(new BsonDocument()).ToListAsync());
    }

    private static BsonDocument CreateSessionDocument(string sessionId)
        => new()
        {
            ["_id"] = sessionId,
            ["AgentSessionJson"] = new BsonDocument("session-id", sessionId),
            ["CopilotSdkSessionId"] = "synthetic-sdk-session",
            ["SubAgentLifecycleState"] = "completed",
            ["UpdatedUtc"] = new DateTime(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc),
        };

    private static BsonDocument CreateMessageDocument(
        string sessionId,
        long sequence,
        ChatMessage message)
        => new()
        {
            ["_id"] = ObjectId.GenerateNewId(),
            ["AgentSessionId"] = sessionId,
            ["Sequence"] = sequence,
            ["MessageId"] = (BsonValue?)message.MessageId ?? BsonNull.Value,
            ["AssistantRunId"] = "synthetic-run",
            ["Payload"] = BsonDocument.Parse(JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions)),
        };

    // Fix #1187: legacy hosted Copilot sub-agent rows have no AgentDefinitionJson (the row
    // was never written, or the two-field synthetic round-tripped as null). RestoreAsync
    // detects "session is a sub-agent" from the sub-agent-manifest and substitutes the
    // canonical full hosted-Copilot sub-agent definition so downstream construction never
    // faults on a null Model (the empty-definition cause behind #1186).
    [Fact]
    public async Task RestoreAsync_HostedSubAgentWithMissingDefinition_ReturnsCanonicalDefaultJson()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();

        var parentSessionId = "parent-1187-mongo";
        var childSessionId = "child-1187-mongo";

        // Write the child session document but never write its AgentDefinition.
        await store.StoreAsync(new StoreRequestAgent
        {
            Agent = new PersistedAgent
            {
                AgentSessionId = childSessionId,
                AgentSessionJson = BsonDocument.Parse(
                    $$"""{"session-id":"{{childSessionId}}"}"""),
                AgentDefinitionJson = null,
            },
        }, CancellationToken.None);

        // Register the parent→child link so the substitution fast-path fires.
        await store.AddSubAgentLinkAsync(parentSessionId, childSessionId, CancellationToken.None);

        var restored = await store.RestoreAsync(
            new RestoreRequest { AgentSessionId = childSessionId },
            CancellationToken.None);

        Assert.NotNull(restored);
        Assert.NotNull(restored!.Value.AgentDefinitionJson);
        var definition = AgentSchema.AgentDefinition.FromJson(
            restored.Value.AgentDefinitionJson!.ToJson());
        var promptAgent = Assert.IsType<AgentSchema.PromptAgent>(definition);
        Assert.Equal(
            CopilotSubAgentDefinitionDefaults.HostedSubAgentProvider,
            promptAgent.Model?.Provider);
    }
}
