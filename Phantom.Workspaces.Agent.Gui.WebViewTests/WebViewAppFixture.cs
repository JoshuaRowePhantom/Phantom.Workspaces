using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Gui.Shared.Controls;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

/// <summary>
/// Hosts a real (non-headless) Win32 Avalonia application on a dedicated STA thread so tests can
/// instantiate a native WebView. The Avalonia headless harness cannot host a WebView (it throws
/// <c>RPC_E_CHANGED_MODE</c> on attach), and a native control host additionally requires an
/// application manifest with a supported-OS list (see <c>app.manifest</c>). All UI work runs through
/// <see cref="InvokeAsync"/>; tests synchronize on WebView events (no timing waits).
/// </summary>
public sealed class WebViewAppFixture : IAsyncLifetime
{
    internal NativeWebViewTestHost Host { get; } = new(WebViewTestCollection.Name,
        options => AppBuilder.Configure(() => new WebViewTestApplication(options)));

    public ValueTask InitializeAsync() => this.Host.InitializeAsync();

    /// <summary>Runs <paramref name="action"/> on the Avalonia UI thread and awaits its completion.</summary>
    public Task InvokeAsync(Func<Task> action)
        => this.Host.InvokeAsync(action);

    public ValueTask DisposeAsync() => this.Host.DisposeAsync();

    private sealed class WebViewTestApplication(NativeWebViewHostOptions options) : Application, INativeWebViewHost
    {
        public NativeWebViewHostOptions NativeWebViewOptions => options;

        public override void Initialize()
        {
            this.Styles.Add(new FluentTheme());
            this.Styles.Add(new global::Dock.Avalonia.Themes.Fluent.DockFluentTheme { CacheDocumentTabContent = true });
        }
    }
}

[CollectionDefinition(WebViewTestCollection.Name)]
public sealed class WebViewTestCollection : ICollectionFixture<WebViewAppFixture>
{
    public const string Name = "WebView (real Win32) integration";
}
