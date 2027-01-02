using MongoDB.Driver;
using Phantom.Workspaces.Data.MongoDB;

namespace Phantom.Workspaces.Llm;

public static class FilesystemEditStoreFactory
{
    public static ValueTask<IFilesystemEditStore> CreateAsync(
        string? connectionJson,
        CancellationToken cancellationToken = default)
        => CreateCoreAsync(connectionJson, null, cancellationToken);

    /// <summary>Uses a caller-owned Mongo client; the caller retains responsibility for its lifetime.</summary>
    public static ValueTask<IFilesystemEditStore> CreateAsync(
        string? connectionJson, IMongoClient mongoClient, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mongoClient);
        return CreateCoreAsync(connectionJson, mongoClient, cancellationToken);
    }

    private static ValueTask<IFilesystemEditStore> CreateCoreAsync(
        string? connectionJson, IMongoClient? mongoClient, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(connectionJson))
        {
            return ValueTask.FromResult<IFilesystemEditStore>(new InMemoryFilesystemEditStore());
        }

        var definition = ChatHistoryProviderDefinition.FromJson(connectionJson);
        return definition switch
        {
            MongoDbChatHistoryProviderDefinition mongoDefinition => CreateMongoDbStoreAsync(mongoDefinition, mongoClient, cancellationToken),
            _ => throw new InvalidOperationException($"Unsupported filesystem edit store provider: {definition.Provider}"),
        };
    }

    private static async ValueTask<IFilesystemEditStore> CreateMongoDbStoreAsync(
        MongoDbChatHistoryProviderDefinition mongoDefinition,
        IMongoClient? mongoClient,
        CancellationToken cancellationToken)
    {
        MongoDbConnectionDefinition mongoConnectionDefinition;

        if (mongoDefinition.MongoProvider.Equals("container", StringComparison.OrdinalIgnoreCase))
        {
            mongoConnectionDefinition = MongoDbConnectionDefinition.CreateContainer(
                mongoDefinition.ContainerName!,
                mongoDefinition.DataDirectory!,
                mongoDefinition.DatabaseName,
                mongoDefinition.CollectionName,
                mongoDefinition.HostPort);
        }
        else if (mongoDefinition.MongoProvider.Equals("external", StringComparison.OrdinalIgnoreCase))
        {
            mongoConnectionDefinition = MongoDbConnectionDefinition.CreateExternal(
                mongoDefinition.ConnectionString!,
                mongoDefinition.DatabaseName,
                mongoDefinition.CollectionName);
        }
        else
        {
            throw new InvalidOperationException($"Unknown MongoDB provider type: {mongoDefinition.MongoProvider}");
        }

        var client = mongoClient ??
            await new MongoDbConnectionBroker().GetClientAsync(mongoConnectionDefinition, cancellationToken).ConfigureAwait(false);
        var database = client.GetDatabase(mongoDefinition.DatabaseName);
        var collection = database.GetCollection<MongoDbFilesystemEditDocument>(mongoDefinition.CollectionName);
        return new MongoDbFilesystemEditStore(collection);
    }
}
