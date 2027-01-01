using GitHub.Copilot;
using Phantom.Workspaces.Llm.Copilot;
using Phantom.Workspaces.Llm.Core.Tests;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

[Collection(WebViewTestCollection.Name)]
[Trait("Category", "WebView")]
public sealed class ProcessStorageNativeTests(WebViewAppFixture fixture)
{
    [Fact]
    public Task LinkedSdkFactory_OnActualNativeUiThread_OwnsCaseStorageThroughClientRetirement() =>
        fixture.InvokeAsync(async () =>
        {
            var options = new CopilotClientOptions();
            var factory = (ICopilotClientFactory)IsolatedCopilotClientFactory.Instance;
            var client = factory.Create(options);
            var scope = TestStorageBroker.GetOwnedScope(options.BaseDirectory!);
            Assert.StartsWith(TestStorageBroker.Shared.BaseDirectory + Path.DirectorySeparatorChar, scope.Path);
            var child = scope.CreateDirectory("retirement-proof");
            try
            {
                Assert.Throws<InvalidOperationException>(() => TestStorageBroker.DeleteOwnedDirectory(child));
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    deadline.Token, TestContext.Current.CancellationToken);
                await client.StartAsync(cancellation.Token);
            }
            finally { await client.DisposeAsync(); }
            TestStorageBroker.DeleteOwnedDirectory(child);
            Assert.False(Directory.Exists(child));
            Assert.True(File.Exists(Path.Combine(scope.Path, "runtime-selection.json")));
        });
}
