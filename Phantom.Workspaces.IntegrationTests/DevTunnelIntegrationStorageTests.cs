using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.IntegrationTests;

[Collection(DevTunnelIntegrationAccess.CollectionName)]
public sealed class DevTunnelIntegrationStorageTests
{
    [Fact]
    public async Task PolicyStorage_OutlivesAccessDisposalWithoutLiveCredentials()
    {
        var scenario = $"{nameof(DevTunnelIntegrationStorageTests)}:{TestContext.Current.Test!.UniqueID}";
        var access = DevTunnelIntegrationAccess.Create(scenario);
        var path = Path.Combine(access.PolicyDirectory, "lifecycle-receipt");
        try
        {
            await File.WriteAllTextAsync(path, "retained until collection outcome", TestContext.Current.CancellationToken);
        }
        finally
        {
            await access.DisposeAsync();
        }

        Assert.Equal(Path.Combine(TestStorageBroker.Shared.BaseDirectory,
            TestStorageBroker.ScenarioDirectoryName(scenario)), access.PolicyDirectory);
        Assert.Equal("retained until collection outcome",
            await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
    }
}
