using Avalonia.Controls;
using Phantom.Workspaces.Gui.Shared.Controls;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

[Collection(WebViewTestCollection.Name)]
[Trait("Category", "WebView")]
public sealed class NativeBrowserStorageTests(WebViewAppFixture fixture, ITestOutputHelper output)
{
    [Theory]
    [InlineData("close")]
    [InlineData("wait")]
    [InlineData("release")]
    [InlineData("all")]
    public async Task NativeRetirement_RetiresEverySubscriptionAndPreservesPrimaryAndCleanupErrors(string phase)
    {
        var closeFailure = new IOException("controlled close failure");
        var waitFailure = new TimeoutException("controlled runtime wait failure");
        var releaseFailure = new IOException("controlled subscription removal failure");
        var order = new List<string>();
        var failure = await Assert.ThrowsAsync<AggregateException>(() =>
            Phantom.Workspaces.Testing.NativeWebViewTestHost.RetireResourcesAsync(
            [
                () => { order.Add("close-first"); if (phase is "close" or "all") throw closeFailure; },
                () => order.Add("detach-first"),
                () => order.Add("close-second"),
            ],
            () =>
            {
                order.Add("wait");
                return phase is "wait" or "all" ? Task.FromException(waitFailure) : Task.CompletedTask;
            },
            [
                () => { order.Add("release-first"); if (phase is "release" or "all") throw releaseFailure; },
                () => order.Add("release-second"),
            ]));
        Assert.Equal(["close-first", "detach-first", "close-second", "wait", "release-first", "release-second"], order);
        Assert.Equal(phase == "all" ? 3 : 1, failure.InnerExceptions.Count);
        if (phase is "close" or "all") Assert.Contains(closeFailure, failure.InnerExceptions);
        if (phase is "wait" or "all") Assert.Contains(waitFailure, failure.InnerExceptions);
        if (phase is "release" or "all") Assert.Contains(releaseFailure, failure.InnerExceptions);
    }

    [Fact]
    public Task NativeBrowser_UsesBrokerUserDataAndReportsActualRuntimeRetirement()
        => fixture.InvokeAsync(async () =>
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var browser = new ControllableWebViewControl { HtmlShell = "<html><body>Owned browser</body></html>" };
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = new Window { Width = 400, Height = 300, ShowInTaskbar = false, Content = browser };
            uint process;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                var observation = fixture.Host.Observe(browser);
                process = observation.ProcessId;
                Assert.Equal(fixture.Host.UserDataFolder, observation.UserDataFolder, ignoreCase: true);
                Assert.StartsWith(fixture.Host.Storage.Path + Path.DirectorySeparatorChar,
                    observation.UserDataFolder, StringComparison.OrdinalIgnoreCase);
                Assert.True(Directory.Exists(observation.UserDataFolder));
                Assert.NotNull(Phantom.Workspaces.Testing.TestStorageTestLifetime.CurrentTest());
            }
            finally { window.Close(); }
            await fixture.Host.WaitForRuntimeExitAsync(process);
            Assert.True(Directory.Exists(fixture.Host.Storage.Path));
            output.WriteLine("BrokerNativeCollection=" + fixture.Host.Storage.Path);
            output.WriteLine("BrokerNativeRuntimeExited=" + process);
        });

    [Fact]
    public async Task NativeHost_StartupFailureRetiresOwnedThreadAndPreservesEvidenceUntilNextExecution()
    {
        var name = nameof(NativeHost_StartupFailureRetiresOwnedThreadAndPreservesEvidenceUntilNextExecution);
        Phantom.Workspaces.Testing.TestStorageCollectionLifetime.Starting(name, name);
        var failure = new InvalidOperationException("controlled native initialization failure");
        var host = new Phantom.Workspaces.Testing.NativeWebViewTestHost(name, _ => throw failure);
        var path = host.Storage.Path;
        await File.WriteAllTextAsync(Path.Combine(path, "startup-evidence"), "preserve", TestContext.Current.CancellationToken);
        var actual = await Record.ExceptionAsync(async () => await host.InitializeAsync());
        Assert.Same(failure, actual);
        await host.DisposeAsync();
        Phantom.Workspaces.Testing.TestStorageCollectionLifetime.RecordOutcome(name, actual is null);
        var completion = Phantom.Workspaces.Testing.TestStorageCollectionLifetime.Finished(name, actual is null);
        Assert.Null(completion.Failure);
        Assert.Contains(path, completion.Output);
        Assert.Equal("preserve", await File.ReadAllTextAsync(Path.Combine(path, "startup-evidence"),
            TestContext.Current.CancellationToken));
        Phantom.Workspaces.Testing.Storage.TestStorageBroker.Shared.RunScenario(name, fresh =>
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        Assert.False(Directory.Exists(path));
    }
}
