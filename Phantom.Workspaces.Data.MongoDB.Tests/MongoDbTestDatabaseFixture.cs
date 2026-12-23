using MongoDB.Driver;
using Phantom.Workspaces.Containers;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Data.MongoDB.Tests;

[CollectionDefinition(CollectionName)]
public sealed class MongoDbTestDatabaseCollection : ICollectionFixture<MongoDbTestDatabaseFixture>
{
    public const string CollectionName = "MongoTestDatabase";
}

public sealed class MongoDbTestDatabaseFixture : IAsyncLifetime
{
    public const string DatabaseName = "pw_mongodb_test_db";
    public const string EntityCollectionName = "pw_mongodb_test_collection";
    public const string ChatHistoryCollectionName = "pw_mongodb_test_chat_history_messages";
    public const string FilesystemEditCollectionName = "pw_mongodb_test_filesystem_edits";
    private readonly TestStorageCollectionLifetime storage =
        TestStorageCollectionLifetime.Create(MongoDbTestDatabaseCollection.CollectionName, "MongoTestDatabase",
            TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles);
    private readonly TestDockerCommandRunner commands;
    private readonly WindowsDockerDesktopEngine engine;
    private readonly MongoDbConnectionBroker _connectionBroker;
    private IMongoClient? client;

    public MongoDbTestDatabaseFixture()
    {
        this.commands = new(this.storage.Storage);
        ConnectionDefinition = new MongoDbContainerConnectionDefinition
        {
            ContainerName = "pw-broker-mongodb-" + Guid.NewGuid().ToString("N"),
            DataDirectory = this.storage.Storage.CreateDirectory("data"),
            DatabaseName = DatabaseName,
            CollectionName = EntityCollectionName,
            HostPort = 0,
        };
        this.engine = new(this.commands);
        _connectionBroker = new MongoDbConnectionBroker(this.engine);
    }

    public MongoDbContainerConnectionDefinition ConnectionDefinition { get; private set; }

    public IMongoDatabase Database { get; private set; } = null!;

    public ValueTask<IMongoClient> CreateClientAsync() => this._connectionBroker.GetClientAsync(this.ConnectionDefinition);

    public async Task InitializeAsync()
    {
        try
        {
            await this.engine.CreateAsync(new MongoDbContainerDefinitionGenerator().Generate(this.ConnectionDefinition));
            await this.engine.StartAsync(this.ConnectionDefinition.ContainerName);
            this.ConnectionDefinition = new()
            {
                ContainerName = this.ConnectionDefinition.ContainerName,
                DataDirectory = this.ConnectionDefinition.DataDirectory,
                DatabaseName = DatabaseName, CollectionName = EntityCollectionName,
                HostPort = await this.commands.PublishedMongoPortAsync(this.ConnectionDefinition.ContainerName),
            };
            // Atlas restarts its bootstrap mongod; a temporary PRIMARY is not full image readiness.
            await this.commands.WaitForHealthyAsync(this.ConnectionDefinition.ContainerName);
            this.client = await _connectionBroker.GetClientAsync(ConnectionDefinition);
            Database = this.client.GetDatabase(DatabaseName);
            await ResetCollectionAsync();
        }
        catch (Exception initialization)
        {
            try { await this.DisposeAsync(); }
            catch (Exception retirement) { throw new AggregateException(initialization, retirement); }
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        var failures = new List<Exception>();
        try { this.client?.Dispose(); }
        catch (Exception failure) { failures.Add(failure); }
        finally { this.client = null; }
        try { await this.commands.DisposeAsync(); }
        catch (Exception failure) { failures.Add(failure); }
        try { this.storage.Dispose(); }
        catch (Exception failure) { failures.Add(failure); }
        if (failures.Count != 0) throw new AggregateException("Shared Mongo fixture retirement failed.", failures);
    }

    public async Task ResetCollectionAsync()
    {
        if (Database is null)
        {
            return;
        }

        await TryDropCollectionAsync(EntityCollectionName);
        await TryDropCollectionAsync(ChatHistoryCollectionName);
        await TryDropCollectionAsync($"{ChatHistoryCollectionName}-agents");
        await TryDropCollectionAsync($"{ChatHistoryCollectionName}-messages");
        await TryDropCollectionAsync($"{ChatHistoryCollectionName}-sub-agent-manifests");
        await TryDropCollectionAsync($"{EntityCollectionName}_entities");
        await TryDropCollectionAsync($"{EntityCollectionName}_versions");
        await TryDropCollectionAsync($"{EntityCollectionName}_queue_heads");
        await TryDropCollectionAsync(FilesystemEditCollectionName);
    }

    private async Task TryDropCollectionAsync(string name)
    {
        try
        {
            await Database.DropCollectionAsync(name);
        }
        catch (MongoCommandException ex) when (ex.CodeName == "NamespaceNotFound")
        {
            // Collection does not exist yet.
        }
    }
}
