using MongoDB.Bson;
using MongoDB.Driver;

namespace Phantom.Workspaces.Data.MongoDB.Tests;

[Trait("Category", "SlowDocker")]
[Collection(nameof(IsolatedCanonicalMongoFixtureTests))]
public sealed class IsolatedCanonicalMongoFixtureTests(IsolatedCanonicalMongoFixture<IsolatedCanonicalMongoFixtureTests> fixture)
    : IClassFixture<IsolatedCanonicalMongoFixture<IsolatedCanonicalMongoFixtureTests>>
{
    [Fact]
    public async Task IsolatedFixture_ProvidesOwnedWritableReplicaSetWithoutSharedCollectionReset()
    {
        Assert.StartsWith("canonical_", fixture.Database.DatabaseNamespace.DatabaseName);
        Assert.StartsWith("canonical_", fixture.CollectionName);
        var collection = fixture.Database.GetCollection<BsonDocument>(fixture.CollectionName);
        using var session = await fixture.Database.Client.StartSessionAsync();
        await session.WithTransactionAsync(async (transaction, cancellationToken) =>
        {
            await collection.InsertOneAsync(transaction,
                new BsonDocument { ["_id"] = "synthetic", ["value"] = "isolated transaction" },
                cancellationToken: cancellationToken);
            return true;
        });
        Assert.Equal("isolated transaction", (await collection.Find(new BsonDocument("_id", "synthetic"))
            .SingleAsync())["value"].AsString);
    }
}
