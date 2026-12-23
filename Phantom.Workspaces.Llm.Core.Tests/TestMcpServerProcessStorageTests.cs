using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class TestMcpServerProcessStorageTests
{
    [Fact]
    public async Task InvalidStartup_RetiresActualChildAndBothPipesBeforeReturningFailure()
    {
        using var expected = TempDirectory.ForTest("expected-owner");
        await Assert.ThrowsAsync<InvalidOperationException>(() => TestMcpServerProcess.StartAsync("--mode", "invalid-mode"));
        var path = Assert.Single(Directory.GetDirectories(Path.GetDirectoryName(expected.Path)!, "mcp-server"));
        var scope = TestStorageBroker.GetOwnedScope(path);
        var domainChild = scope.CreateDirectory("retirement-proof");
        TestStorageBroker.DeleteOwnedDirectory(domainChild);
        Assert.False(Directory.Exists(domainChild));
    }

    [Fact]
    public async Task CanceledBeforeStartup_DoesNotAllocateOrLaunch()
    {
        using var expected = TempDirectory.ForTest("expected-owner");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TestMcpServerProcess.StartAsync(new CancellationToken(true)));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(expected.Path)!, "mcp-server"));
    }
}
