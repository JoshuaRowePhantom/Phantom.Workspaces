using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Configuration;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Tests;
using Phantom.Workspaces.ViewModels;
using Phantom.Workspaces.Gui.Shared.Controls;

namespace Phantom.Workspaces.WebViewTests;

/// <summary>
/// Hosts a real (non-headless) Win32 Avalonia application on a dedicated STA thread so tests can
/// instantiate the main application window with native WebView2 controls. The Avalonia headless
/// harness cannot host a WebView (it throws <c>RPC_E_CHANGED_MODE</c> on attach), and a native
/// control host additionally requires an application manifest with a supported-OS list (see
/// <c>app.manifest</c>). All UI work runs through <see cref="InvokeAsync"/>; tests synchronize on
/// WebView events (no timing waits).
/// </summary>
public sealed class MainWindowWebViewFixture : IAsyncLifetime
{
    internal NativeWebViewTestHost Host { get; } = new(MainWindowWebViewTestCollection.Name,
        options => AppBuilder.Configure(() => new MainWindowTestApplication(options)));

    public ValueTask InitializeAsync() => this.Host.InitializeAsync();

    /// <summary>Runs <paramref name="action"/> on the Avalonia UI thread and awaits its completion.</summary>
    public Task InvokeAsync(Func<Task> action)
        => this.Host.InvokeAsync(action);

    public ValueTask DisposeAsync() => this.Host.DisposeAsync();

    internal MainWindowViewModel CreateViewModel(RepositorySource source, WorkspacesConfiguration configuration)
    {
        var services = new MainGuiTestServices();
        MainGuiTest.CurrentOwner().Own(services);
        var model = new MainWindowViewModel(source, configuration,
            new ProfileStore(MainTestStorage.Path("profile", "profile.json")), services.Create());
        services.Model = model;
        return model;
    }

    private sealed class MainWindowTestApplication(NativeWebViewHostOptions options) : Application, INativeWebViewHost
    {
        public NativeWebViewHostOptions NativeWebViewOptions => options;

        public override void Initialize()
        {
            this.Styles.Add(new FluentTheme());
            this.Styles.Add(new global::Dock.Avalonia.Themes.Fluent.DockFluentTheme { CacheDocumentTabContent = true });
            this.Styles.Add(new global::Phantom.Dock.Avalonia.TabSwitching.DockTabSwitchTheme());
        }
    }
}

[CollectionDefinition(MainWindowWebViewTestCollection.Name)]
public sealed class MainWindowWebViewTestCollection : ICollectionFixture<MainWindowWebViewFixture>
{
    public const string Name = "MainWindow WebView (real Win32) integration";
}
