using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Testing;

internal sealed partial class NativeWebViewTestHost : IAsyncDisposable
{
    private readonly TestStorageCollectionLifetime owner;
    private readonly Thread thread;
    private readonly CancellationTokenSource cancellation = new();
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<uint, BrowserRuntime> runtimes = [];
    private readonly Dictionary<uint, (Process Process, Task Exit)> processes = [];
    private readonly Dictionary<NativeWebView, uint> activeViews = [];
    private bool threadStarted;
    private Exception? dispatcherFailure;
    private bool disposed;

    public NativeWebViewTestHost(string collectionName, Func<NativeWebViewHostOptions, AppBuilder> configure)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The native Win32 test host requires Windows.");
        this.owner = TestStorageCollectionLifetime.Create(collectionName, collectionName);
        this.UserDataFolder = this.Storage.CreateDirectory("userdata");
        this.thread = new Thread(() =>
        {
            try
            {
                configure(new NativeWebViewHostOptions
                {
                    UserDataFolder = this.UserDataFolder,
                    AdapterCreated = this.OnAdapterCreated,
                }).UsePlatformDetect().UseSkia().SetupWithoutStarting();
                this.started.TrySetResult();
                Dispatcher.UIThread.MainLoop(this.cancellation.Token);
            }
            catch (OperationCanceledException) when (this.cancellation.IsCancellationRequested) { }
            catch (Exception failure)
            {
                if (!this.started.TrySetException(failure)) this.dispatcherFailure = failure;
            }
            finally
            {
                try
                {
                    RetireResourcesAsync(this.CloseOwners(), () => Task.CompletedTask,
                        this.runtimes.Values.Select<BrowserRuntime, Action>(runtime => runtime.Dispose))
                        .GetAwaiter().GetResult();
                }
                catch (Exception retirement)
                {
                    this.dispatcherFailure = this.dispatcherFailure is null ? retirement :
                        new AggregateException(this.dispatcherFailure, retirement);
                }
                finally { this.stopped.TrySetResult(); }
            }
        }) { IsBackground = true, Name = collectionName + " UI" };
        this.thread.SetApartmentState(ApartmentState.STA);
    }

    public TestStorageScope Storage => this.owner.Storage;
    public string UserDataFolder { get; }

    public async ValueTask InitializeAsync()
    {
        this.thread.Start();
        this.threadStarted = true;
        await this.started.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    public Task InvokeAsync(Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = ExecutionContext.Capture() ??
            throw new InvalidOperationException("The native test action requires its actual test execution context.");
        Dispatcher.UIThread.Post(() => ExecutionContext.Run(context, _ => Invoke(), null));
        return AwaitActionOrDispatcherExitAsync();

        async Task AwaitActionOrDispatcherExitAsync()
        {
            await Task.WhenAny(completion.Task, this.stopped.Task).ConfigureAwait(false);
            if (!completion.Task.IsCompleted)
                throw new InvalidOperationException("The owned native dispatcher exited before its action completed.",
                    this.dispatcherFailure);
            await completion.Task.ConfigureAwait(false);
        }

        async void Invoke()
        {
            try { await action(); completion.TrySetResult(); }
            catch (Exception failure) { completion.TrySetException(failure); }
        }
    }

    public (uint ProcessId, string UserDataFolder) Observe(NativeWebView view)
    {
        Dispatcher.UIThread.VerifyAccess();
        var processId = this.activeViews[view];
        return (processId, this.runtimes[processId].UserDataFolder);
    }

    public Task WaitForRuntimeExitAsync(uint processId)
        => this.runtimes[processId].Exited.Task.WaitAsync(TimeSpan.FromSeconds(30));

    private void OnAdapterCreated(NativeWebView view, WebViewAdapterEventArgs args)
    {
        Dispatcher.UIThread.VerifyAccess();
        var handle = view.TryGetPlatformHandle() as IWindowsWebView2PlatformHandle ??
            throw new PlatformNotSupportedException("The native storage owner requires a supported WebView2 handle.");
        var core = Marshal.GetObjectForIUnknown(handle.CoreWebView2);
        try
        {
            var source = (IWebViewCore)core;
            Marshal.ThrowExceptionForHR(source.GetBrowserProcessId(out var processId));
            this.activeViews.Add(view, processId);
            view.AdapterDestroyed += this.OnAdapterDestroyed;
            if (!this.processes.ContainsKey(processId))
            {
                var process = Process.GetProcessById(checked((int)processId));
                Task exit;
                try { exit = process.WaitForExitAsync(); }
                catch (Exception observation)
                {
                    try { process.Dispose(); }
                    catch (Exception retirement) { throw new AggregateException(observation, retirement); }
                    throw;
                }
                this.processes.Add(processId, (process, exit));
                this.Storage.RegisterProcessLifetime("WebView2 runtime " + processId,
                    exit, Task.CompletedTask, Task.CompletedTask);
            }
            if (!this.runtimes.ContainsKey(processId))
            {
                Marshal.ThrowExceptionForHR(source.GetEnvironment(out var environment));
                var runtime = new BrowserRuntime(processId, environment);
                this.runtimes.Add(processId, runtime);
                if (!string.Equals(Path.GetFullPath(this.UserDataFolder), Path.GetFullPath(runtime.UserDataFolder),
                    StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The native runtime did not use its issued userdata folder: " +
                        runtime.UserDataFolder);
            }
        }
        finally { Marshal.ReleaseComObject(core); }
    }

    private void OnAdapterDestroyed(object? sender, WebViewAdapterEventArgs args)
    {
        var view = (NativeWebView)sender!;
        view.AdapterDestroyed -= this.OnAdapterDestroyed;
        this.activeViews.Remove(view);
    }

    public async ValueTask DisposeAsync()
    {
        if (this.disposed) return;
        this.disposed = true;
        var failures = new List<Exception>();
        if (this.started.Task.IsCompletedSuccessfully && !this.stopped.Task.IsCompleted)
        {
            try
            {
                await this.InvokeAsync(async () =>
                {
                    await RetireResourcesAsync(this.CloseOwners(), async () =>
                    {
                        await Task.WhenAll(this.runtimes.Values.Select(runtime => runtime.Exited.Task))
                            .WaitAsync(TimeSpan.FromSeconds(30));
                        if (this.activeViews.Count != 0)
                            throw new InvalidOperationException("Native browser adapters remain attached after runtime retirement.");
                    }, this.runtimes.Values.Select<BrowserRuntime, Action>(runtime => runtime.Dispose));
                }).ConfigureAwait(false);
            }
            catch (Exception failure) { failures.Add(failure); }
        }
        try { this.cancellation.Cancel(); }
        catch (Exception failure) { failures.Add(failure); }
        var threadExited = !this.threadStarted;
        if (this.threadStarted)
        {
            try { await this.stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception failure) { failures.Add(failure); }
            try
            {
                // Join independently of startup failure, and never block the STA while proving exit.
                threadExited = await Task.Run(() => this.thread.Join(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
                if (!threadExited) throw new TimeoutException("The owned native browser dispatcher did not exit.");
            }
            catch (Exception failure) { failures.Add(failure); }
        }
        if (threadExited)
        {
            try
            {
                await RetireResourcesAsync([], () => Task.WhenAll(this.processes.Values.Select(process => process.Exit))
                    .WaitAsync(TimeSpan.FromSeconds(30)),
                    this.processes.Values.Select<(Process Process, Task Exit), Action>(process => process.Process.Dispose))
                    .ConfigureAwait(false);
            }
            catch (Exception failure) { failures.Add(failure); }
            try { this.cancellation.Dispose(); }
            catch (Exception failure) { failures.Add(failure); }
            try { this.owner.Dispose(); }
            catch (Exception failure) { failures.Add(failure); }
        }
        if (this.dispatcherFailure is not null) failures.Add(this.dispatcherFailure);
        if (failures.Count != 0) throw new AggregateException("Native browser fixture retirement failed.", failures);
    }

    private Action[] CloseOwners() => this.activeViews.Keys.Select(TopLevel.GetTopLevel).OfType<Window>()
        .Distinct().SelectMany(window => new Action[] { window.Close, () => window.Content = null }).ToArray();

    internal static async Task RetireResourcesAsync(IEnumerable<Action> closeOwners, Func<Task> waitForExit,
        IEnumerable<Action> releaseSubscriptions)
    {
        var failures = new List<Exception>();
        try
        {
            foreach (var close in closeOwners)
            {
                try { close(); }
                catch (Exception failure) { failures.Add(failure); }
            }
            try { await waitForExit(); }
            catch (Exception failure) { failures.Add(failure); }
        }
        finally
        {
            foreach (var release in releaseSubscriptions)
            {
                try { release(); }
                catch (Exception failure) { failures.Add(failure); }
            }
        }
        if (failures.Count != 0)
            throw new AggregateException("Native browser retirement preserved all primary and cleanup failures.", failures);
    }

    [ClassInterface(ClassInterfaceType.None)]
    private sealed class BrowserRuntime : IBrowserProcessExitedEventHandler, IDisposable
    {
        private readonly uint processId;
        private readonly IWebViewEnvironment environment;
        private readonly long token;
        private bool disposed;
        public BrowserRuntime(uint processId, object environment)
        {
            this.processId = processId;
            try
            {
                this.environment = (IWebViewEnvironment)environment;
                Marshal.ThrowExceptionForHR(this.environment.GetUserDataFolder(out var folder));
                this.UserDataFolder = folder;
                Marshal.ThrowExceptionForHR(this.environment.AddBrowserProcessExited(this, out this.token));
            }
            catch (Exception initialization)
            {
                try { Marshal.ReleaseComObject(environment); }
                catch (Exception retirement) { throw new AggregateException(initialization, retirement); }
                throw;
            }
        }

        public string UserDataFolder { get; }
        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Invoke(nint sender, nint args)
        {
            try
            {
                var native = Marshal.GetObjectForIUnknown(args);
                try
                {
                    Marshal.ThrowExceptionForHR(((IBrowserProcessExitedEventArgs)native).GetBrowserProcessId(out var id));
                    if (id == this.processId) this.Exited.TrySetResult();
                }
                finally { Marshal.ReleaseComObject(native); }
                return 0;
            }
            catch (Exception failure)
            {
                this.Exited.TrySetException(failure);
                return failure.HResult;
            }
        }

        public void Dispose()
        {
            if (this.disposed) return;
            this.disposed = true;
            var failures = new List<Exception>();
            try { Marshal.ThrowExceptionForHR(this.environment.RemoveBrowserProcessExited(this.token)); }
            catch (Exception failure) { failures.Add(failure); }
            finally
            {
                try { Marshal.ReleaseComObject(this.environment); }
                catch (Exception failure) { failures.Add(failure); }
            }
            if (failures.Count != 0) throw new AggregateException("Native runtime subscription retirement failed.", failures);
        }
    }
}
