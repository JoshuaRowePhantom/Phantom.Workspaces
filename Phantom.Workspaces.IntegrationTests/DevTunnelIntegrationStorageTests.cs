namespace Phantom.Workspaces.IntegrationTests;

public sealed class DevTunnelIntegrationStorageTests
{
    [Fact]
    public async Task PolicyStorage_RetiresAccessBeforeActualCaseCleanupWithoutLiveCredentials()
    {
        var access = new DevTunnelIntegrationAccess();
        var path = Path.Combine(access.PolicyDirectory, "lifecycle-receipt");
        await File.WriteAllTextAsync(path, "retained until outcome", TestContext.Current.CancellationToken);
        await access.DisposeAsync();
        Assert.Equal("retained until outcome", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.StartsWith(Phantom.Workspaces.Testing.Storage.TestStorageBroker.Shared.BaseDirectory
            + Path.DirectorySeparatorChar, path);
    }
}
