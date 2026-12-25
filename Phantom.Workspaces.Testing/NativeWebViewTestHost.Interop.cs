using System.Runtime.InteropServices;

namespace Phantom.Workspaces.Testing;

internal sealed partial class NativeWebViewTestHost
{
    // Public WebView2.idl ABI, as in Gui.Shared's accelerator interop. The SDK's embedded
    // TypeIdentifier Raw interfaces are not C# reference types. Unused slots are never called.
    [ComImport, Guid("9E8F0CF8-E670-4B5E-B2BC-73E061E3184C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWebViewCore
    {
        [PreserveSig] int Settings();
        [PreserveSig] int Source();
        [PreserveSig] int Navigate();
        [PreserveSig] int NavigateToString();
        [PreserveSig] int AddNavigationStarting();
        [PreserveSig] int RemoveNavigationStarting();
        [PreserveSig] int AddContentLoading();
        [PreserveSig] int RemoveContentLoading();
        [PreserveSig] int AddSourceChanged();
        [PreserveSig] int RemoveSourceChanged();
        [PreserveSig] int AddHistoryChanged();
        [PreserveSig] int RemoveHistoryChanged();
        [PreserveSig] int AddNavigationCompleted();
        [PreserveSig] int RemoveNavigationCompleted();
        [PreserveSig] int AddFrameNavigationStarting();
        [PreserveSig] int RemoveFrameNavigationStarting();
        [PreserveSig] int AddFrameNavigationCompleted();
        [PreserveSig] int RemoveFrameNavigationCompleted();
        [PreserveSig] int AddScriptDialogOpening();
        [PreserveSig] int RemoveScriptDialogOpening();
        [PreserveSig] int AddPermissionRequested();
        [PreserveSig] int RemovePermissionRequested();
        [PreserveSig] int AddProcessFailed();
        [PreserveSig] int RemoveProcessFailed();
        [PreserveSig] int AddScriptToExecuteOnDocumentCreated();
        [PreserveSig] int RemoveScriptToExecuteOnDocumentCreated();
        [PreserveSig] int ExecuteScript();
        [PreserveSig] int CapturePreview();
        [PreserveSig] int Reload();
        [PreserveSig] int PostWebMessageAsJson();
        [PreserveSig] int PostWebMessageAsString();
        [PreserveSig] int AddWebMessageReceived();
        [PreserveSig] int RemoveWebMessageReceived();
        [PreserveSig] int CallDevToolsProtocolMethod();
        [PreserveSig] int GetBrowserProcessId(out uint processId);
        [PreserveSig] int CanGoBack();
        [PreserveSig] int CanGoForward();
        [PreserveSig] int GoBack();
        [PreserveSig] int GoForward();
        [PreserveSig] int GetDevToolsProtocolEventReceiver();
        [PreserveSig] int Stop();
        [PreserveSig] int AddNewWindowRequested();
        [PreserveSig] int RemoveNewWindowRequested();
        [PreserveSig] int AddDocumentTitleChanged();
        [PreserveSig] int RemoveDocumentTitleChanged();
        [PreserveSig] int DocumentTitle();
        [PreserveSig] int AddHostObjectToScript();
        [PreserveSig] int RemoveHostObjectFromScript();
        [PreserveSig] int OpenDevToolsWindow();
        [PreserveSig] int AddContainsFullScreenElementChanged();
        [PreserveSig] int RemoveContainsFullScreenElementChanged();
        [PreserveSig] int ContainsFullScreenElement();
        [PreserveSig] int AddWebResourceRequested();
        [PreserveSig] int RemoveWebResourceRequested();
        [PreserveSig] int AddWebResourceRequestedFilter();
        [PreserveSig] int RemoveWebResourceRequestedFilter();
        [PreserveSig] int AddWindowCloseRequested();
        [PreserveSig] int RemoveWindowCloseRequested();
        [PreserveSig] int AddWebResourceResponseReceived();
        [PreserveSig] int RemoveWebResourceResponseReceived();
        [PreserveSig] int NavigateWithWebResourceRequest();
        [PreserveSig] int AddDomContentLoaded();
        [PreserveSig] int RemoveDomContentLoaded();
        [PreserveSig] int CookieManager();
        [PreserveSig] int GetEnvironment([MarshalAs(UnmanagedType.IUnknown)] out object environment);
    }

    [ComImport, Guid("43c22296-3bbd-43a4-9c00-5c0df6dd29a2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWebViewEnvironment
    {
        [PreserveSig] int CreateCoreWebView2Controller();
        [PreserveSig] int CreateWebResourceResponse();
        [PreserveSig] int BrowserVersionString();
        [PreserveSig] int AddNewBrowserVersionAvailable();
        [PreserveSig] int RemoveNewBrowserVersionAvailable();
        [PreserveSig] int CreateWebResourceRequest();
        [PreserveSig] int CreateCoreWebView2CompositionController();
        [PreserveSig] int CreateCoreWebView2PointerInfo();
        [PreserveSig] int GetAutomationProviderForWindow();
        [PreserveSig] int AddBrowserProcessExited(
            [MarshalAs(UnmanagedType.Interface)] IBrowserProcessExitedEventHandler handler, out long token);
        [PreserveSig] int RemoveBrowserProcessExited(long token);
        [PreserveSig] int CreatePrintSettings();
        [PreserveSig] int GetUserDataFolder([MarshalAs(UnmanagedType.LPWStr)] out string path);
    }

    [ComVisible(true), Guid("fa504257-a216-4911-a860-fe8825712861"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IBrowserProcessExitedEventHandler
    {
        [PreserveSig] int Invoke(nint sender, nint args);
    }

    [ComImport, Guid("1f00663f-af8c-4782-9cdd-dd01c52e34cb"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IBrowserProcessExitedEventArgs
    {
        [PreserveSig] int GetBrowserProcessExitKind(out int kind);
        [PreserveSig] int GetBrowserProcessId(out uint processId);
    }
}
