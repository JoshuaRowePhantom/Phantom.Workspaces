using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Phantom.Workspaces.Containers;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Data.MongoDB.Tests;

[Trait("Category", "SlowDocker")]
[Collection(MongoDbTestDatabaseCollection.CollectionName)]
public sealed class MongoDbConnectionBrokerSlowTests
{
    private readonly MongoDbTestDatabaseFixture _fixture;

    public MongoDbConnectionBrokerSlowTests(
        MongoDbTestDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task GetClientAsync_WhenContainerConfigured_ReturnsConnectedClient()
    {
        await _fixture.ResetCollectionAsync();

        using var client = await _fixture.CreateClientAsync();
        var database = client.GetDatabase(_fixture.ConnectionDefinition.DatabaseName);
        var collection = database.GetCollection<BsonDocument>(_fixture.ConnectionDefinition.CollectionName);

        await collection.InsertOneAsync(new BsonDocument
        {
            { "_id", "connected-client" },
            { "value", 1 },
        });

        var count = await collection.CountDocumentsAsync(Builders<BsonDocument>.Filter.Empty);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task NonQuery_InsertUpdateDelete_WithStaticCollection_ResetsStateAtTestStart()
    {
        await _fixture.ResetCollectionAsync();

        var collection = _fixture.Database.GetCollection<BsonDocument>(MongoDbTestDatabaseFixture.EntityCollectionName);
        var documentId = "non-query-document";

        await collection.InsertOneAsync(new BsonDocument
        {
            { "_id", documentId },
            { "value", "initial" },
        });

        var replaceResult = await collection.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", documentId),
            new BsonDocument
            {
                { "_id", documentId },
                { "value", "updated" },
            });

        var deleteResult = await collection.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("_id", documentId));
        var count = await collection.CountDocumentsAsync(Builders<BsonDocument>.Filter.Empty);

        Assert.Equal(1, replaceResult.ModifiedCount);
        Assert.Equal(1, deleteResult.DeletedCount);
        Assert.Equal(0, count);
    }

    // #1415: a machine whose persisted /data/db was pinned to a previous (ephemeral) container
    // hostname comes up as RSGhost / no-primary. The broker must force-reconfigure the single-node
    // set onto the stable host so a writable primary is elected.
    [Fact]
    public async Task EnsureContainerStarted_MismatchedPersistedReplicaSet_ReconfiguresToPrimary()
    {
        var identifier = $"pw-mongo-1415-mismatch-{Guid.NewGuid():N}".Substring(0, 40);
        using var storage = TempDirectory.ForTest("docker", TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles);
        var commands = new TestDockerCommandRunner(TestStorageBroker.GetOwnedScope(storage.Path));
        var dataDirectory = Path.Combine(storage.Path, "data");
        var connection = new MongoDbContainerConnectionDefinition
        {
            ContainerName = identifier,
            DataDirectory = dataDirectory,
            DatabaseName = "pw_1415_db",
            CollectionName = "pw_1415_collection",
            HostPort = 0,
        };
        var staleHostname = "old-ephemeral-container-id";
        var engine = new WindowsDockerDesktopEngine(commands);

        try
        {
            Directory.CreateDirectory(dataDirectory);
            Directory.CreateDirectory(Path.Combine(dataDirectory, "configdb"));

            // Keep Atlas's production hostname/set name. Only the persisted MEMBER host is stale;
            // changing the container hostname also changes --replSet in current Atlas images.
            var bootstrap = new WindowsDockerDesktopEngine(new BootstrapAliasRunner(commands, staleHostname));
            await bootstrap.CreateAsync(new MongoDbContainerDefinitionGenerator().Generate(connection));
            await bootstrap.StartAsync(connection.ContainerName);
            connection = WithPort(connection, await commands.PublishedMongoPortAsync(connection.ContainerName));
            await commands.WaitForHealthyAsync(connection.ContainerName);
            BsonDocument seededConfig;
            using (var seedClient = await new MongoDbConnectionBroker(bootstrap).GetClientAsync(connection))
            {
                var admin = seedClient.GetDatabase("admin");
                var configured = await admin.RunCommandAsync<BsonDocument>(new BsonDocument("getCmdLineOpts", 1));
                seededConfig = (await admin.RunCommandAsync<BsonDocument>(
                    new BsonDocument("replSetGetConfig", 1)))["config"].AsBsonDocument;
                Assert.Equal(configured["parsed"]["replication"]["replSet"], seededConfig["_id"]);
                seededConfig["members"][0]["host"] = staleHostname + ":27017";
                seededConfig["version"] = seededConfig["version"].AsInt32 + 1;
                await admin.RunCommandAsync<BsonDocument>(new BsonDocument("replSetReconfig", seededConfig));
                await seedClient.GetDatabase(connection.DatabaseName)
                    .GetCollection<BsonDocument>(connection.CollectionName)
                    .InsertOneAsync(new BsonDocument { ["_id"] = "before-recreate", ["value"] = 1 });
                var persisted = (await admin.RunCommandAsync<BsonDocument>(
                    new BsonDocument("replSetGetConfig", 1)))["config"];
                Assert.Equal(staleHostname + ":27017", persisted["members"][0]["host"].AsString);
                Assert.Equal(seededConfig["_id"], persisted["_id"]);
            }
            await engine.StopAsync(connection.ContainerName);
            await engine.DestroyAsync(connection.ContainerName);

            // Phase B: the broker recreates the container with the STABLE hostname. The persisted
            // config still names the stale host, so no primary can be elected until the broker
            // reconciles the single member onto the stable host.
            var broker = new MongoDbConnectionBroker(engine);
            using var client = await broker.GetClientAsync(connection);
            var recoveredConfig = (await client.GetDatabase("admin").RunCommandAsync<BsonDocument>(
                new BsonDocument("replSetGetConfig", 1)))["config"];
            Assert.Equal(seededConfig["_id"], recoveredConfig["_id"]);
            Assert.Equal(seededConfig["settings"]["replicaSetId"], recoveredConfig["settings"]["replicaSetId"]);
            Assert.Equal(MongoDbContainerDefinitionGenerator.ReplicaSetHostname + ":27017",
                recoveredConfig["members"][0]["host"].AsString);
            await commands.WaitForHealthyAsync(connection.ContainerName);
            var collection = client.GetDatabase(connection.DatabaseName)
                .GetCollection<BsonDocument>(connection.CollectionName);

            // The pre-existing document survives (same /data/db) and a fresh write now succeeds,
            // proving a writable primary was elected after the forced reconfig.
            var preserved = await collection.CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_id", "before-recreate"));
            Assert.Equal(1, preserved);

            await collection.InsertOneAsync(new BsonDocument { { "_id", "after-reconfig" }, { "value", 1 } });
            var total = await collection.CountDocumentsAsync(Builders<BsonDocument>.Filter.Empty);
            Assert.Equal(2, total);
        }
        finally
        {
            await commands.DisposeAsync();
        }
    }

    // #1415: with a stable hostname, recreating the container across a (moving :latest) image refresh
    // reuses the persisted /data/db whose member host still matches, so the node comes back as a
    // writable primary without losing data.
    [Fact]
    public async Task EnsureContainerStarted_AfterImageRefresh_RemainsWritable()
    {
        var identifier = $"pw-mongo-1415-refresh-{Guid.NewGuid():N}".Substring(0, 40);
        using var storage = TempDirectory.ForTest("docker", TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles);
        var commands = new TestDockerCommandRunner(TestStorageBroker.GetOwnedScope(storage.Path));
        var dataDirectory = Path.Combine(storage.Path, "data");
        var connection = new MongoDbContainerConnectionDefinition
        {
            ContainerName = identifier,
            DataDirectory = dataDirectory,
            DatabaseName = "pw_1415_db",
            CollectionName = "pw_1415_collection",
            HostPort = 0,
        };
        var engine = new WindowsDockerDesktopEngine(commands);

        try
        {
            Directory.CreateDirectory(dataDirectory);
            Directory.CreateDirectory(Path.Combine(dataDirectory, "configdb"));
            await engine.CreateAsync(new MongoDbContainerDefinitionGenerator().Generate(connection));
            await engine.StartAsync(connection.ContainerName);
            connection = WithPort(connection, await commands.PublishedMongoPortAsync(connection.ContainerName));
            await commands.WaitForHealthyAsync(connection.ContainerName);
            // Create + start via the broker (stable hostname) and write data.
            var broker = new MongoDbConnectionBroker(engine);
            using var client = await broker.GetClientAsync(connection);
            var collection = client.GetDatabase(connection.DatabaseName)
                .GetCollection<BsonDocument>(connection.CollectionName);
            await collection.InsertOneAsync(new BsonDocument { { "_id", "pre-refresh" }, { "value", 1 } });

            // Simulate an image refresh: destroy the container but keep /data/db. The broker's start
            // path fails and recreates the container with the SAME stable hostname.
            await engine.StopAsync(connection.ContainerName);
            await engine.DestroyAsync(connection.ContainerName);

            var brokerAfterRefresh = new MongoDbConnectionBroker(engine);
            using var clientAfterRefresh = await brokerAfterRefresh.GetClientAsync(connection);
            await commands.WaitForHealthyAsync(connection.ContainerName);
            var collectionAfterRefresh = clientAfterRefresh.GetDatabase(connection.DatabaseName)
                .GetCollection<BsonDocument>(connection.CollectionName);

            var preserved = await collectionAfterRefresh.CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_id", "pre-refresh"));
            Assert.Equal(1, preserved);

            // A fresh write confirms the recreated node is a writable primary.
            await collectionAfterRefresh.InsertOneAsync(new BsonDocument { { "_id", "post-refresh" }, { "value", 2 } });
            var total = await collectionAfterRefresh.CountDocumentsAsync(Builders<BsonDocument>.Filter.Empty);
            Assert.Equal(2, total);
        }
        finally
        {
            await commands.DisposeAsync();
        }
    }

    private static MongoDbContainerConnectionDefinition WithPort(
        MongoDbContainerConnectionDefinition connection, int port) => new()
    {
        ContainerName = connection.ContainerName, DataDirectory = connection.DataDirectory,
        DatabaseName = connection.DatabaseName, CollectionName = connection.CollectionName,
        HostPort = port, ImageName = connection.ImageName,
    };

    private sealed class BootstrapAliasRunner(IDockerCommandRunner inner, string staleHost) : IDockerCommandRunner
    {
        public ValueTask<ProcessResult> RunAsync(IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            return inner.RunAsync(arguments[0] == "create"
                ? ["create", "--add-host", staleHost + ":127.0.0.1", .. arguments.Skip(1)]
                : arguments, cancellationToken);
        }
    }
}
