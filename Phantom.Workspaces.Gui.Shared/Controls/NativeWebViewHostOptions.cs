using System;
using Avalonia.Controls;

namespace Phantom.Workspaces.Gui.Shared.Controls;

public interface INativeWebViewHost
{
    NativeWebViewHostOptions NativeWebViewOptions { get; }
}

public sealed class NativeWebViewHostOptions
{
    public required string UserDataFolder { get; init; }
    public Action<NativeWebView, WebViewAdapterEventArgs>? AdapterCreated { get; init; }
}
