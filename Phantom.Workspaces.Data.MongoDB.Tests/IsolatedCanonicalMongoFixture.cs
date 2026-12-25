using System.Globalization;
using System.Runtime.InteropServices;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using MongoDB.Driver.Core.Servers;
using Phantom.Workspaces.Containers;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Data.MongoDB.Tests;

public class IsolatedCanonicalMongoFixture : IAsyncLifetime
{
    private readonly string identity = Guid.NewGuid().ToString("N");
    private readonly TestStorageScope storage;
    private readonly IDisposable? storageOwner;
    private readonly TestDockerCommandRunner commands;
    private string? containerId;
    private MongoClient? client;

    public IMongoDatabase Database { get; private set; } = null!;
    public string CollectionName => $"canonical_{this.identity}";
    public IsolatedCanonicalMongoFixture() : this(TempDirectory.ForTest("canonical-mongo")) { }

    protected IsolatedCanonicalMongoFixture(string collectionName) :
        this(TestStorageCollectionLifetime.Create(collectionName, collectionName)) { }

    private IsolatedCanonicalMongoFixture(TempDirectory owner) :
        this(TestStorageBroker.GetOwnedScope(owner.Path), owner) { }

    private IsolatedCanonicalMongoFixture(TestStorageCollectionLifetime owner) : this(owner.Storage, owner) { }

    internal IsolatedCanonicalMongoFixture(TestStorageScope storage) : this(storage, null) { }

    private IsolatedCanonicalMongoFixture(TestStorageScope storage, IDisposable? owner)
    {
        this.storage = storage;
        this.storageOwner = owner;
        this.commands = new(storage);
    }

    public async Task InitializeAsync()
    {
        try
        {
            // Persist owned database evidence on failure; only the final collection outcome deletes it.
            this.containerId = (await this.RunAsync([
                "create", "--name", $"pw-canonical-{this.identity}",
                "--label", $"com.phantom.canonical-test={this.identity}",
                "--publish", "127.0.0.1::27017",
                .. ContainerUserArguments(),
                "--mount", $"type=bind,source={this.storage.CreateDirectory("data")},target=/data/db",
                "--mount", $"type=bind,source={this.storage.CreateDirectory("configdb")},target=/data/configdb",
                "mongo:8.0.17", "--replSet", "canonical", "--bind_ip_all",
                "--setParameter", "enableTestCommands=1"])).Trim();
            await this.RunAsync("start", this.containerId);
            var mapping = (await this.RunAsync("port", this.containerId, "27017/tcp")).Trim();
            var port = int.Parse(mapping[(mapping.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture);
            var primary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var settings = MongoClientSettings.FromConnectionString(
                $"mongodb://127.0.0.1:{port}/?directConnection=true&serverSelectionTimeoutMS=30000");
            settings.ClusterConfigurator = builder => builder.Subscribe<ClusterDescriptionChangedEvent>(change =>
            {
                if (change.NewDescription.Servers.Any(server => server.Type == ServerType.ReplicaSetPrimary))
                    primary.TrySetResult();
            });
            this.client = new MongoClient(settings);
            this.Database = this.client.GetDatabase($"canonical_{this.identity}");
            // Driver server selection waits for the actual listener before mongosh's one-shot initialization.
            await this.Database.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));
            await this.RunAsync(
                "exec", this.containerId, "mongosh", "--quiet",
                "mongodb://127.0.0.1:27017/?serverSelectionTimeoutMS=30000", "--eval",
                "rs.initiate({_id:'canonical',members:[{_id:0,host:'localhost:27017'}]})");
            // Ping accepts a replica-set ghost; actual driver topology must observe the elected primary.
            await primary.Task.WaitAsync(TimeSpan.FromSeconds(30));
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
        finally { this.containerId = null; }
        try { this.storageOwner?.Dispose(); }
        catch (Exception failure) { failures.Add(failure); }
        if (failures.Count != 0) throw new AggregateException("Canonical Mongo fixture retirement failed.", failures);
    }

    internal string ContainerId => this.containerId ??
        throw new InvalidOperationException("The canonical Mongo container is not active.");

    internal static string[] ContainerUserArguments()
        // The image supports arbitrary --user; a non-root identity bypasses its bind-directory chown.
        => OperatingSystem.IsLinux()
            ? ["--user", $"{geteuid().ToString(CultureInfo.InvariantCulture)}:{getegid().ToString(CultureInfo.InvariantCulture)}"]
            : [];

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc")]
    private static extern uint getegid();

    internal async Task<string> RunAsync(params string[] arguments)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var result = await this.commands.RunAsync(arguments, timeout.Token);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"Isolated canonical Mongo command failed ({arguments[0]}): {result.StandardOut}\n{result.StandardError}");
        return result.StandardOut;
    }
}

public sealed class IsolatedCanonicalMongoFixture<TTest>() : IsolatedCanonicalMongoFixture(typeof(TTest).Name)
{
}
