using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using Moq;

namespace Phantom.Workspaces.Data.MongoDB.Tests;

public sealed class MongoDbReplicaSetIdentityTests
{
    [Theory]
    [InlineData("existing")]
    [InlineData("fresh")]
    [InlineData("loading")]
    [InlineData("loading-disconnected")]
    [InlineData("loading-unresolved")]
    [InlineData("different-name")]
    [InlineData("multiple-members")]
    [InlineData("missing-name")]
    public async Task Reconcile_UsesActualConfiguredNameAndNeverResetsPersistedIdentity(string state)
    {
        var name = MongoDbContainerDefinitionGenerator.ReplicaSetHostname;
        var replicaId = ObjectId.GenerateNewId();
        var config = new BsonDocument
        {
            ["_id"] = state == "different-name" ? "original-set" : name,
            ["version"] = 7,
            ["members"] = new BsonArray
            {
                new BsonDocument { ["_id"] = 4, ["host"] = "stale-host:27017", ["priority"] = 2 },
            },
            ["settings"] = new BsonDocument("replicaSetId", replicaId),
        };
        if (state == "multiple-members")
            config["members"].AsBsonArray.Add(new BsonDocument { ["_id"] = 5, ["host"] = "another-host:27017" });
        var original = config.DeepClone();
        var loading = state.StartsWith("loading", StringComparison.Ordinal);
        var initializationFailure = new MongoConnectionException(Connection(), "controlled missing initialization acknowledgement");
        var readbackFailure = new MongoConnectionException(Connection(), "controlled unreadable persisted identity");
        var responses = new Queue<object>();
        responses.Enqueue(state == "missing-name" ? new BsonDocument("parsed", new BsonDocument()) :
            new BsonDocument("parsed", new BsonDocument("replication", new BsonDocument("replSet", name))));
        if (state == "fresh" || loading) responses.Enqueue(CommandFailure(94, "NotYetInitialized"));
        else responses.Enqueue(new BsonDocument("config", config));
        if (loading)
        {
            responses.Enqueue(state == "loading" ? CommandFailure(23, "AlreadyInitialized") : initializationFailure);
            responses.Enqueue(state == "loading-unresolved" ? readbackFailure : new BsonDocument("config", config));
        }
        responses.Enqueue(new BsonDocument("ok", 1));
        var commands = new List<BsonDocument>();
        var database = new Mock<IMongoDatabase>(MockBehavior.Strict);
        database.Setup(value => value.RunCommandAsync(
            It.IsAny<Command<BsonDocument>>(), It.IsAny<ReadPreference>(), It.IsAny<CancellationToken>()))
            .Returns((Command<BsonDocument> command, ReadPreference _, CancellationToken _) =>
            {
                commands.Add(((BsonDocumentCommand<BsonDocument>)command).Document.DeepClone().AsBsonDocument);
                var response = responses.Dequeue();
                return response is Exception failure
                    ? Task.FromException<BsonDocument>(failure)
                    : Task.FromResult((BsonDocument)response);
            });

        if (state == "loading-unresolved")
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(async () =>
                await MongoDbConnectionBroker.ForceReconfigureSingleNodeReplicaSetAsync(database.Object, CancellationToken.None));
            Assert.Equal(new Exception[] { initializationFailure, readbackFailure }, failure.InnerExceptions);
            Assert.Single(commands, command => command.Contains("replSetInitiate"));
            Assert.DoesNotContain(commands, command => command.Contains("replSetReconfig"));
        }
        else if (state is "different-name" or "multiple-members" or "missing-name")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await MongoDbConnectionBroker.ForceReconfigureSingleNodeReplicaSetAsync(database.Object, CancellationToken.None));
            Assert.DoesNotContain(commands, command => command.Contains("replSetInitiate") || command.Contains("replSetReconfig"));
        }
        else
        {
            await MongoDbConnectionBroker.ForceReconfigureSingleNodeReplicaSetAsync(database.Object, CancellationToken.None);
            if (state == "fresh" || loading)
                Assert.Equal(name, Assert.Single(commands, command => command.Contains("replSetInitiate"))
                    ["replSetInitiate"]["_id"].AsString);
            if (state != "fresh")
            {
                var changed = Assert.Single(commands, command => command.Contains("replSetReconfig"))["replSetReconfig"];
                Assert.Equal(name, changed["_id"].AsString);
                Assert.Equal(replicaId, changed["settings"]["replicaSetId"].AsObjectId);
                Assert.Equal(4, changed["members"][0]["_id"].AsInt32);
                Assert.Equal(2, changed["members"][0]["priority"].AsInt32);
                Assert.Equal(name + ":27017", changed["members"][0]["host"].AsString);
                Assert.Equal(8, changed["version"].AsInt32);
            }
        }
        Assert.Equal(original, config);
        Assert.Equal(state == "loading-unresolved" ? 4 : loading ? 5 : state == "missing-name" ? 1 :
            state is "different-name" or "multiple-members" ? 2 : 3, commands.Count);
    }

    private static MongoCommandException CommandFailure(int code, string name) =>
        new(Connection(),
            name, new BsonDocument(), new BsonDocument { ["ok"] = 0, ["code"] = code, ["codeName"] = name });

    private static ConnectionId Connection() =>
        new(new ServerId(new ClusterId(), new System.Net.DnsEndPoint("localhost", 27017)));
}
