using Avalonia.Controls;
using Phantom.Workspaces.Controls;
using Phantom.Workspaces.Testing;

namespace Phantom.Workspaces.WebViewTests;

[Collection(MainWindowWebViewTestCollection.Name)]
[Trait("Category", "WebView")]
public sealed class NativeBrowserStorageTests(MainWindowWebViewFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public Task ConfiguredBrowser_UsesActualOwnedNativeUserDataAndLocalHtml()
        => fixture.InvokeAsync(async () =>
        {
            using var documents = TempDirectory.ForTest("local-html");
            var path = Path.Combine(documents.Path, "index.html");
            await File.WriteAllTextAsync(path, "<html><title>Broker document</title><body>Owned content</body></html>",
                TestContext.Current.CancellationToken);
            var browser = new ConfiguredWebView { Source = new Uri(path) };
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.NavigationCompleted += (_, _) => loaded.TrySetResult();
            var window = new Window { Width = 400, Height = 300, ShowInTaskbar = false, Content = browser };
            uint process;
            try
            {
                window.Show();
                await loaded.Task.WaitAsync(TestContext.Current.CancellationToken);
                var observation = fixture.Host.Observe(browser);
                process = observation.ProcessId;
                Assert.Equal(fixture.Host.UserDataFolder, observation.UserDataFolder, ignoreCase: true);
                Assert.Equal("\"Owned content\"", await browser.InvokeScript("document.body.textContent"));
                Assert.True(File.Exists(path));
            }
            finally { window.Close(); }
            await fixture.Host.WaitForRuntimeExitAsync(process);
            Assert.True(Directory.Exists(fixture.Host.Storage.Path));
            output.WriteLine("BrokerNativeCollection=" + fixture.Host.Storage.Path);
            output.WriteLine("BrokerNativeRuntimeExited=" + process);
        });
}
