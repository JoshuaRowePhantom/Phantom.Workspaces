using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Containers.Tests;

[Trait("Category", "SlowDocker")]
public sealed class WindowsDockerDesktopEngineSlowTests
{
    [Fact]
    public async Task UsableAsync_WithRealDocker_ReturnsTrue()
    {
        using var storage = TempDirectory.ForTest("docker");
        await using var commands = new TestDockerCommandRunner(TestStorageBroker.GetOwnedScope(storage.Path));
        await EnsureDockerUsableAsync(new(commands));
    }

    [Fact]
    public async Task CreateStartStopDestroy_WithRealDocker_CompletesLifecycle()
    {
        using var storage = TempDirectory.ForTest("docker");
        await using var commands = new TestDockerCommandRunner(TestStorageBroker.GetOwnedScope(storage.Path));
        var engine = new WindowsDockerDesktopEngine(commands);
        await EnsureDockerUsableAsync(engine);
        var containerName = "pw-broker-lifecycle-" + Guid.NewGuid().ToString("N");
        var dataPath = Path.Combine(storage.Path, "data");
        var configPath = Path.Combine(storage.Path, "config");
        Directory.CreateDirectory(dataPath);
        Directory.CreateDirectory(configPath);
        var definition = new ContainerDefinition
        {
            ContainerName = containerName,
            ImageName = "nginx:alpine",
            NetworkType = ContainerNetworkType.Bridge,
            EnvironmentVariables = [],
            Mounts =
            [
                new() { Source = dataPath, Target = "/tmp/data", ReadOnly = false },
                new() { Source = configPath, Target = "/tmp/config", ReadOnly = true },
            ],
        };
        await engine.CreateAsync(definition);
        await engine.StartAsync(containerName);
        await engine.StopAsync(containerName);
        await engine.DestroyAsync(containerName);
    }

    [Fact]
    public async Task CreateAsync_WhenContainerAlreadyExists_RecreatesWithRealDocker()
    {
        using var storage = TempDirectory.ForTest("docker");
        await using var commands = new TestDockerCommandRunner(TestStorageBroker.GetOwnedScope(storage.Path));
        var engine = new WindowsDockerDesktopEngine(commands);
        await EnsureDockerUsableAsync(engine);
        var containerName = "pw-broker-recreate-" + Guid.NewGuid().ToString("N");
        var definition = new ContainerDefinition
        {
            ContainerName = containerName,
            ImageName = "nginx:alpine",
            NetworkType = ContainerNetworkType.Bridge,
            EnvironmentVariables = [],
            Mounts = [new() { Source = storage.Path, Target = "/tmp/recreate", ReadOnly = false }],
        };
        await engine.CreateAsync(definition);
        await engine.CreateAsync(definition);
        await engine.DestroyAsync(containerName);
    }

    private static async Task EnsureDockerUsableAsync(WindowsDockerDesktopEngine engine)
        => Assert.True(await engine.UsableAsync(), "Docker Desktop is not available on this machine.");
}
