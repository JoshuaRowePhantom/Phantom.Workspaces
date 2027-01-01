using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using MongoDB.Bson;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Data.MongoDB.Tests;

public sealed class CanonicalMongoMountOwnershipTests
{
    [Fact]
    public void ContainerUser_OnlyLinuxOverridesImageIdentity()
    {
        var arguments = IsolatedCanonicalMongoFixture.ContainerUserArguments();
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal("--user", arguments[0]);
            Assert.Equal(2, arguments[1].Split(':').Length);
            Assert.All(arguments[1].Split(':'), value => Assert.True(uint.TryParse(value, out _)));
        }
        else Assert.Empty(arguments);
    }

    [LinuxDockerFact]
    [Trait("Category", "SlowDocker")]
    [SupportedOSPlatform("linux")]
    public async Task LinuxOwnedBinds_PreserveFailureAndAllowStrictPrecleanAndSuccessCleanup()
    {
        const string scenario = nameof(LinuxOwnedBinds_PreserveFailureAndAllowStrictPrecleanAndSuccessCleanup);
        var identity = IsolatedCanonicalMongoFixture.ContainerUserArguments()[1];
        Assert.NotEqual("0", identity.Split(':')[0]);
        var primary = new InvalidOperationException("Controlled canonical fixture owner failure.");
        string? preserved = null;
        var failure = await Record.ExceptionAsync(() => TestStorageBroker.Shared.RunScenarioAsync(scenario, async scope =>
        {
            preserved = scope.Path;
            await WithFixtureAsync(scope, async fixture =>
            {
                Assert.Equal(identity, (await fixture.RunAsync(
                    "inspect", "--format", "{{.Config.User}}", fixture.ContainerId)).Trim());
                var ids = identity.Split(':');
                Assert.Equal(ids[0], (await fixture.RunAsync("exec", fixture.ContainerId, "id", "-u")).Trim());
                Assert.Equal(ids[1], (await fixture.RunAsync("exec", fixture.ContainerId, "id", "-g")).Trim());
                var process = await fixture.RunAsync("exec", fixture.ContainerId, "cat", "/proc/1/status");
                var uid = Assert.Single(process.Split('\n'), line => line.StartsWith("Uid:", StringComparison.Ordinal))
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                Assert.All(uid.Skip(1), actual => Assert.Equal(ids[0], actual));
                await fixture.Database.GetCollection<BsonDocument>("permission_contract")
                    .InsertOneAsync(new BsonDocument("_id", "retained owned database evidence"));
                foreach (var mount in new[] { "data", "configdb" })
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                        File.GetUnixFileMode(Path.Combine(scope.Path, mount)));
                var owners = await fixture.RunAsync("exec", fixture.ContainerId, "stat", "-c", "%u:%g",
                    "/data/db", "/data/configdb", "/data/db/WiredTiger");
                Assert.All(owners.Split('\n', StringSplitOptions.RemoveEmptyEntries), owner => Assert.Equal(identity, owner));
                // Fail with the real replica set and owned files still active, not after a mock command.
                throw primary;
            });
        }));
        Assert.Same(primary, failure);
        Assert.NotNull(preserved);
        Assert.Equal(preserved, primary.Data["TestStorage.PreservedPath"]);
        Assert.True(File.Exists(Path.Combine(preserved, "data", "WiredTiger")));
        Assert.NotEmpty(Directory.EnumerateFileSystemEntries(Path.Combine(preserved, "data")));
        var inspection = Assert.Single(Directory.EnumerateFiles(preserved, "container-*-inspect.json"));
        using (var metadata = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(inspection)))
            Assert.False(metadata.RootElement[0].GetProperty("State").GetProperty("Running").GetBoolean());
        Assert.Contains("Controlled canonical fixture owner failure.", failure.Message);

        await TestStorageBroker.Shared.RunScenarioAsync(scenario, async scope =>
        {
            Assert.Equal(preserved, scope.Path);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scope.Path));
            await WithFixtureAsync(scope, fixture =>
                fixture.Database.GetCollection<BsonDocument>("permission_contract")
                    .InsertOneAsync(new BsonDocument("_id", "fresh successful owned database")));
        });
        Assert.False(Directory.Exists(preserved));
    }

    private static async Task WithFixtureAsync(TestStorageScope storage, Func<IsolatedCanonicalMongoFixture, Task> body)
    {
        var fixture = new IsolatedCanonicalMongoFixture(storage);
        Exception? primary = null;
        try
        {
            await fixture.InitializeAsync();
            await body(fixture);
        }
        catch (Exception failure) { primary = failure; }
        try { await fixture.DisposeAsync(); }
        catch (Exception retirement) when (primary is not null) { throw new AggregateException(primary, retirement); }
        if (primary is not null) ExceptionDispatchInfo.Capture(primary).Throw();
    }

    private sealed class LinuxDockerFactAttribute : FactAttribute
    {
        public LinuxDockerFactAttribute()
        {
            if (!OperatingSystem.IsLinux())
                this.Skip = "Requires a non-root Linux host with real Linux-owned Docker bind mounts.";
            else if (IsolatedCanonicalMongoFixture.ContainerUserArguments()[1].StartsWith("0:", StringComparison.Ordinal))
                this.Skip = "Requires a non-root Linux runner; root access cannot prove private-bind permission retention.";
        }
    }
}
