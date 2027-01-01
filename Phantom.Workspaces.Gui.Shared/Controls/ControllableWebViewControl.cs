using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Phantom.Workspaces.Gui.Shared.Controls;

/// <summary>
/// A reusable browser-hosted UI primitive: a <see cref="NativeWebView"/> that loads a static HTML
/// shell, runs caller-supplied startup scripts once the shell is loaded, and exposes a bidirectional
/// JavaScript bridge (host -&gt; page via <see cref="PostMessageToJavaScript"/>, page -&gt; host via
/// <see cref="JavaScriptMessageReceived"/>). Consumers (for example the chat-output renderer) drive
/// the page through this bridge instead of re-implementing their own JavaScript plumbing.
/// </summary>
public class ControllableWebViewControl : AcceleratorAwareWebView, IControllableBrowser
{
    internal const int MaximumNativeScriptByteCount = 64 * 1024;
    private static readonly int MaximumFrameEnvelopeBytes = System.Text.Encoding.UTF8.GetByteCount(
        BuildPublicationScript([], long.MinValue, long.MinValue, true));
    /// <summary>The JavaScript global the host invokes to deliver messages into the page.</summary>
    public const string HostBridgeObjectName = "hostBridge";

    public static readonly StyledProperty<string?> HtmlShellProperty =
        AvaloniaProperty.Register<ControllableWebViewControl, string?>(nameof(HtmlShell));

    private readonly List<string> startupScripts = [];
    private readonly Queue<string> pendingMessages = new();
    private readonly List<string> autoBatchMessages = [];
    private List<string>? batchMessages;
    private bool isShellLoaded;
    private bool navigationCompleted;
    private bool startupScriptsCompleted;
    private bool readinessProbeRunning;
    private bool readinessProbeRequested;
    private long readinessRevision;
    private ProgressDeadline? readinessDeadline;
    private readonly List<Visual> visibilityOwners = [];
    private TimeSpan documentProgressTimeout = Timeout.InfiniteTimeSpan;
    private DispatcherTimer? autoFlushTimer;
    private long pendingGeneration;
    private long navigationEpoch;
    private readonly Queue<NativePublication> publications = new();
    private NativePublication? activePublication;
    private Task lastPublication = Task.CompletedTask;
    private Exception? publicationFailure;
    private Exception? batchFailure;
    private Exception? autoBatchFailure;
    private Exception? pendingFailure;
    private readonly HashSet<string> retiredDocumentGenerations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Exception> documentFailures = new(StringComparer.Ordinal);
    public long DocumentEpoch => this.navigationEpoch;
    private int pendingRecords;
    private long pendingBytes;
    private long stagedBytes;
    private long peakPublicationRecords;
    private long peakPublicationBytes;
    private long admittedPublicationRecords;
    private long admittedPublicationBytes;
    private long retiredPublicationRecords;
    private long retiredPublicationBytes;
    private long largestPublicationRecords;
    private long largestPublicationBytes;
    internal (long Records, long Bytes, long PeakRecords, long PeakBytes, long AdmittedRecords,
        long AdmittedBytes, long RetiredRecords, long RetiredBytes, long LargestAdmissionRecords,
        long LargestAdmissionBytes) PublicationOwnership => (this.pendingRecords, this.pendingBytes,
            this.peakPublicationRecords, this.peakPublicationBytes, this.admittedPublicationRecords,
            this.admittedPublicationBytes, this.retiredPublicationRecords, this.retiredPublicationBytes,
            this.largestPublicationRecords, this.largestPublicationBytes);

    private sealed class NativePublication(string[] messages, long generation, long epoch, bool requiresAck,
        string? documentGeneration = null)
    {
        public string[] Messages { get; } = messages;
        public long Generation { get; } = generation;
        public long Epoch { get; } = epoch;
        public bool RequiresAck { get; } = requiresAck;
        public string? DocumentGeneration { get; } = documentGeneration;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Script { get; } = BuildPublicationScript(messages, generation, epoch, requiresAck);
        public long Bytes => System.Text.Encoding.UTF8.GetByteCount(this.Script);
        public bool ScriptCompleted { get; set; }
        public bool ReceiverCompleted { get; set; }
        public bool Acknowledged { get; set; }
        public ProgressDeadline? Deadline { get; set; }
        public TaskCompletionSource InvocationReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal int PendingPublicationRecords => this.pendingRecords;
    internal long PendingPublicationBytes => this.pendingBytes;
    internal long MaximumNativeScriptBytes { get; private set; }
    internal Task NativeInvocationReturned => this.activePublication?.InvocationReturned.Task ?? Task.CompletedTask;

    public async Task RetireGenerationAsync(string generation)
    {
        VerifyOnUiThread();
        ArgumentException.ThrowIfNullOrEmpty(generation);
        // Navigation has already retired every assembly in the old native document.
        if (!this.isShellLoaded) return;
        var epoch = this.navigationEpoch;
        this.retiredDocumentGenerations.Add(generation);
        this.RetireMatchingPublications(item => item.DocumentGeneration == generation,
            item => item.Completion.TrySetCanceled());
        this.RetireStagedMessages(generation, new OperationCanceledException("The native document generation has retired."));
        // This synchronous ownership operation must also run after a queue failure.
        // It contains no content/DOM parsing and does not await a JavaScript promise.
        var script = $"(function(){{try{{window.{HostBridgeObjectName}.retireGeneration({EncodeJavaScriptString(generation)});return {{retired:true}};}}catch(error){{return {{retired:false,error:String(error).slice(0,256)}};}}}}());";
        var bytes = System.Text.Encoding.UTF8.GetByteCount(script);
        if (bytes > MaximumNativeScriptByteCount)
            throw new InvalidOperationException("An escaped receiver retirement exceeded its native script bound.");
        this.MaximumNativeScriptBytes = Math.Max(this.MaximumNativeScriptBytes, bytes);
        string? result;
        try { result = await this.InvokeScript(script); }
        finally
        {
            if (epoch == this.navigationEpoch) this.StartNextPublication();
        }
        if (epoch != this.navigationEpoch || !this.isShellLoaded) return;
        using var receipt = JsonDocument.Parse(result ??
            throw new InvalidOperationException("The receiver retirement returned no native receipt."));
        if (!receipt.RootElement.TryGetProperty("retired", out var retired) || retired.ValueKind != JsonValueKind.True)
        {
            var reason = receipt.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString() : "The receiver retirement returned an invalid native receipt.";
            throw new InvalidOperationException($"Native receiver retirement failed: {reason}");
        }
    }

    public ControllableWebViewControl()
    {
        this.NavigationStarted += this.OnNavigationStarted;
        this.NavigationCompleted += this.OnNavigationCompleted;
        this.WebMessageReceived += this.OnWebMessageReceived;
    }

    /// <summary>Raised once the HTML shell has loaded and all startup scripts have executed.</summary>
    public event EventHandler? Ready;

    /// <summary>Retires the current document owner before navigation can deliver successor-page work.</summary>
    public event EventHandler? DocumentNavigating;

    /// <summary>Reports the original failure of the current document's startup or readiness query.</summary>
    public event EventHandler<Exception>? InitializationFailed;

    /// <summary>Requires a verified current-page receiver before Ready; generic shells default to false.</summary>
    public bool RequireDocumentReady { get; set; }

    internal TimeProvider DocumentTimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Bounds visible inactivity during each bootstrap and active native receipt. Real receipt
    /// progress resets the budget; hidden/minimized views pause it. Generic consumers default to no
    /// deadline. Expiration faults the original owner without acknowledging or replaying its work.
    /// </summary>
    public TimeSpan DocumentProgressTimeout
    {
        get => this.documentProgressTimeout;
        set
        {
            if (value != Timeout.InfiniteTimeSpan && value <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(value));
            this.documentProgressTimeout = value;
        }
    }

    private sealed class ProgressDeadline(TimeProvider clock, TimeSpan timeout, Action elapsed) : IDisposable
    {
        private ITimer? timer;
        private readonly TimeSpan timeout = timeout;
        private TimeSpan remaining = timeout;
        private long started;
        private long revision;
        private bool visible;
        private bool disposed;

        internal void SetVisible(bool value)
        {
            if (this.disposed || value == this.visible) return;
            this.visible = value;
            if (!value)
            {
                if (this.timer is not null)
                    this.remaining = TimeSpan.FromTicks(Math.Max(0,
                        (this.remaining - clock.GetElapsedTime(this.started)).Ticks));
                this.Stop();
            }
            else this.Start();
        }

        internal void Progress()
        {
            if (this.disposed) return;
            this.Stop();
            this.remaining = this.timeout;
            if (this.visible) this.Start();
        }

        private void Start()
        {
            var version = ++this.revision;
            this.started = clock.GetTimestamp();
            this.timer = clock.CreateTimer(_ => Dispatcher.UIThread.Post(() =>
            {
                if (!this.disposed && this.visible && version == this.revision) elapsed();
            }), null, this.remaining, Timeout.InfiniteTimeSpan);
        }

        private void Stop()
        {
            this.revision++;
            var previous = this.timer;
            this.timer = null;
            previous?.Dispose();
        }

        public void Dispose()
        {
            this.disposed = true;
            this.Stop();
        }
    }

    private bool IsProgressVisible => this.visibilityOwners.Count != 0 &&
        this.visibilityOwners.All(owner => owner.IsVisible &&
            (owner is not Window window || window.WindowState != WindowState.Minimized));

    private ProgressDeadline CreateProgressDeadline(Action elapsed)
    {
        var deadline = new ProgressDeadline(this.DocumentTimeProvider, this.DocumentProgressTimeout, elapsed);
        deadline.SetVisible(this.IsProgressVisible);
        return deadline;
    }

    private void OnVisibilityOwnerChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property != IsVisibleProperty && change.Property != Window.WindowStateProperty) return;
        var visible = this.IsProgressVisible;
        this.readinessDeadline?.SetVisible(visible);
        this.activePublication?.Deadline?.SetVisible(visible);
    }

    /// <summary>Raised when the page posts a message back to the host. Carries the raw message body.</summary>
    public event EventHandler<string>? JavaScriptMessageReceived;

    /// <summary>
    /// Enables render-completion gating: batches are tagged with generation numbers and subsequent
    /// batches are held until the page acknowledges completion via requestAnimationFrame callback.
    /// Default is false (timer-based batching only).
    /// </summary>
    public bool EnableRenderCompletionGating { get; set; }

    /// <summary>
    /// Timer interval (in milliseconds) for automatic batch flush. Default is 16ms (~60fps).
    /// </summary>
    public int BatchFlushIntervalMs { get; set; } = 16;

    /// <summary>
    /// The static HTML shell to load into the page. Assigning a new value reloads the shell and
    /// re-runs the startup scripts.
    /// </summary>
    public string? HtmlShell
    {
        get => this.GetValue(HtmlShellProperty);
        set => this.SetValue(HtmlShellProperty, value);
    }

    /// <summary>
    /// Loads <paramref name="html"/> as the page shell, always re-navigating even when the markup
    /// equals the currently loaded shell. Assigning <see cref="HtmlShell"/> is deduplicated by the
    /// Avalonia property system for unchanged values, which would silently skip the reload (and the
    /// <see cref="Ready"/> event) — this method forces the navigation in that case.
    /// </summary>
    public void LoadShell(string html)
    {
        ArgumentNullException.ThrowIfNull(html);

        var previous = this.HtmlShell;
        this.HtmlShell = html;

        if (string.Equals(previous, html, StringComparison.Ordinal))
        {
            // The property system suppressed OnPropertyChanged; run the same reload path manually.
            this.RetirePublications();
            this.NavigateToString(html, new Uri("about:blank"));
        }
    }

    /// <summary>
    /// Registers a script to execute (in registration order) immediately after the shell loads. Use
    /// this to install DOM helpers, theme wiring, and initial page bootstrapping. Scripts registered
    /// after the shell is already loaded run immediately.
    /// </summary>
    public void AddStartupScript(string script)
    {
        ArgumentNullException.ThrowIfNull(script);
        this.startupScripts.Add(script);
        if (this.isShellLoaded)
        {
            _ = this.InvokeScript(script);
        }
    }

    /// <summary>
    /// Delivers a message to the page by invoking <c>window.hostBridge.receiveMessage(message)</c>.
    /// Messages sent before the shell is ready are queued and flushed once it loads, preserving order.
    /// During a batch (between <see cref="BeginBatch"/> and <see cref="EndBatch"/>), messages are
    /// accumulated and flushed as a single <c>InvokeScript</c> call by <see cref="EndBatch"/>.
    /// Outside an explicit batch, messages are accumulated and flushed via timer (~16ms by default).
    /// </summary>
    public void PostMessageToJavaScript(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        VerifyOnUiThread();
        var staged = StagedMessageBytes(message);
        if (staged > MaximumNativeScriptByteCount)
            throw new InvalidOperationException("An escaped native message requires bounded structural preparation.");
        if (this.pendingRecords + this.pendingMessages.Count + this.autoBatchMessages.Count +
                (this.batchMessages?.Count ?? 0) >= 4096 ||
            staged > 4 * 1024 * 1024 - this.pendingBytes - this.stagedBytes)
            throw new InvalidOperationException("Native browser publication capacity exceeded.");
        if (ReadDocumentGeneration(message) is { } generation)
        {
            if (this.documentFailures.TryGetValue(generation, out var failure))
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            if (this.retiredDocumentGenerations.Contains(generation))
                throw new OperationCanceledException("The native document generation has retired.");
        }
        this.stagedBytes += staged;
        if (this.batchMessages is not null)
        {
            this.batchMessages.Add(message);
            return;
        }

        if (!this.isShellLoaded)
        {
            this.pendingMessages.Enqueue(message);
            return;
        }

        this.autoBatchMessages.Add(message);

        if (this.autoFlushTimer == null)
        {
            this.autoFlushTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(this.BatchFlushIntervalMs),
                DispatcherPriority.Background,
                (_, _) => this.FlushPendingBatch());
            this.autoFlushTimer.Start();
        }
    }

    /// <inheritdoc/>
    public void PostLifecycleMessageToActiveGeneration(string generation, string message)
    {
        VerifyOnUiThread();
        ArgumentException.ThrowIfNullOrEmpty(generation);
        ArgumentNullException.ThrowIfNull(message);
        if (ReadDocumentGeneration(message) != generation)
            throw new ArgumentException("The lifecycle message must address the specified generation.", nameof(message));
        if (this.documentFailures.ContainsKey(generation) || this.retiredDocumentGenerations.Contains(generation))
            return;
        this.PostMessageToJavaScript(message);
    }

    /// <inheritdoc/>
    public void BeginBatch()
    {
        VerifyOnUiThread();
        if (this.batchMessages is not null) return;
        this.batchMessages = [.. this.autoBatchMessages];
        this.autoBatchMessages.Clear();
        this.batchFailure = this.autoBatchFailure;
        this.autoBatchFailure = null;
    }

    /// <inheritdoc/>
    public void EndBatch()
        => _ = this.EndBatchCore(requireReceipt: false);

    /// <inheritdoc/>
    public Task EndBatchAsync()
        => this.EndBatchCore(requireReceipt: true);

    private Task EndBatchCore(bool requireReceipt)
    {
        VerifyOnUiThread();
        List<string> messages = [.. this.pendingMessages];
        this.pendingMessages.Clear();
        messages.AddRange(this.autoBatchMessages);
        this.autoBatchMessages.Clear();
        if (this.batchMessages is { } batch) messages.AddRange(batch);
        var failure = this.pendingFailure ?? this.autoBatchFailure ?? this.batchFailure;
        this.pendingFailure = this.autoBatchFailure = this.batchFailure = null;
        this.batchMessages = null;
        this.stagedBytes = 0;
        if (messages.Count == 0)
            return failure is null ? this.lastPublication : this.lastPublication = Task.FromException(failure);
        return this.DeliverBatch(messages, requireReceipt, failure);
    }

    /// <summary>
    /// Enqueues messages that would otherwise wait for the auto-flush
    /// <see cref="DispatcherTimer"/> (~16ms). This does not await an active or queued native
    /// publication. Callers requiring applied DOM state before <see cref="NativeWebView.InvokeScript"/>
    /// readback must instead await <see cref="EndBatchAsync"/>.
    /// </summary>
    public void FlushPendingMessages()
    {
        VerifyOnUiThread();
        this.FlushPendingBatch();
    }

    // Enforces UI-thread affinity on the message bridge (issue #913). This is an Avalonia control:
    // the auto-flush DispatcherTimer created in PostMessageToJavaScript binds to the *calling*
    // thread's Dispatcher, so an off-UI-thread call would create a timer on a dispatcher that never
    // pumps and messages would queue forever without ever reaching the page — silent data loss.
    // Fail loudly instead so caller threading bugs surface immediately.
    private static void VerifyOnUiThread()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            throw new InvalidOperationException(
                $"{nameof(ControllableWebViewControl)} messages must be posted on the Avalonia UI thread. "
                + "Calling from a background thread would bind the auto-flush DispatcherTimer to a "
                + "dispatcher that never runs, silently discarding all queued DOM updates (issue #913).");
        }
    }

    private void FlushPendingBatch()
    {
        if (this.autoFlushTimer != null)
        {
            this.autoFlushTimer.Stop();
            this.autoFlushTimer = null;
        }

        if (this.autoBatchMessages.Count == 0 && this.autoBatchFailure is null)
        {
            return;
        }

        var messages = this.autoBatchMessages.ToArray();
        var failure = this.autoBatchFailure;
        this.autoBatchFailure = null;
        this.autoBatchMessages.Clear();
        this.stagedBytes -= messages.Sum(StagedMessageBytes);
        this.DeliverBatch(messages, failure: failure);
    }

    private Task DeliverBatch(IReadOnlyList<string> messages, bool requireReceipt = false, Exception? failure = null)
    {
        var eligible = new List<string>();
        foreach (var message in messages)
        {
            var owner = ReadDocumentGeneration(message);
            var error = owner is null ? this.publicationFailure :
                this.documentFailures.GetValueOrDefault(owner) ??
                (this.retiredDocumentGenerations.Contains(owner)
                    ? new OperationCanceledException("The native document generation has retired.") : null);
            if (error is null) eligible.Add(message);
            else failure ??= error;
        }
        messages = eligible;
        if (messages.Count == 0)
            return this.lastPublication = failure is null ? Task.CompletedTask : Task.FromException(failure);

        if (messages.Count > 4096)
            throw new InvalidOperationException("Native browser publication capacity exceeded.");
        var frames = new List<NativePublication>();
        for (var start = 0; start < messages.Count;)
        {
            var owner = ReadDocumentGeneration(messages[start]);
            var end = start + 1;
            while (end < messages.Count && ReadDocumentGeneration(messages[end]) == owner) end++;
            foreach (var frame in PartitionMessages(messages.Skip(start).Take(end - start).ToArray()))
                frames.Add(new(frame, ++this.pendingGeneration, this.navigationEpoch,
                    requireReceipt || this.EnableRenderCompletionGating, owner));
            start = end;
        }
        var bytes = frames.Sum(item => item.Bytes);
        if (this.pendingRecords + messages.Count > 4096 || this.pendingBytes + bytes > 4 * 1024 * 1024)
            throw new InvalidOperationException("Native browser publication capacity exceeded.");
        this.pendingRecords += messages.Count;
        this.pendingBytes += bytes;
        this.admittedPublicationRecords += messages.Count;
        this.admittedPublicationBytes += bytes;
        this.peakPublicationRecords = Math.Max(this.peakPublicationRecords, this.pendingRecords);
        this.peakPublicationBytes = Math.Max(this.peakPublicationBytes, this.pendingBytes);
        this.largestPublicationRecords = Math.Max(this.largestPublicationRecords, messages.Count);
        this.largestPublicationBytes = Math.Max(this.largestPublicationBytes, bytes);
        foreach (var publication in frames) this.publications.Enqueue(publication);
        var receipts = frames.Select(item => item.Completion.Task);
        this.lastPublication = Task.WhenAll(failure is null ? receipts : receipts.Prepend(Task.FromException(failure)));
        this.StartNextPublication();
        return this.lastPublication;
    }

    internal static IReadOnlyList<string[]> PartitionMessages(IReadOnlyList<string> messages)
    {
        var frames = new List<string[]>();
        var frame = new List<string>();
        var frameBytes = MaximumFrameEnvelopeBytes;
        foreach (var message in messages)
        {
            if (message.Length > MaximumNativeScriptByteCount)
                throw new InvalidOperationException("A native message requires bounded structural preparation.");
            var encodedBytes = System.Text.Encoding.UTF8.GetByteCount(EncodeJavaScriptString(message));
            if (encodedBytes + MaximumFrameEnvelopeBytes > MaximumNativeScriptByteCount)
                throw new InvalidOperationException("An escaped native message requires bounded structural preparation.");
            if (frame.Count == 32 || frameBytes + encodedBytes + 1 > MaximumNativeScriptByteCount)
            {
                frames.Add([.. frame]);
                frame.Clear();
                frameBytes = MaximumFrameEnvelopeBytes;
            }
            frame.Add(message);
            frameBytes += encodedBytes + 1;
        }
        if (frame.Count != 0)
            frames.Add([.. frame]);
        return frames;
    }

    private static string? ReadDocumentGeneration(string message)
    {
        if (!message.StartsWith('{')) return null;
        using var document = JsonDocument.Parse(message);
        return document.RootElement.TryGetProperty("generation", out var generation) &&
            generation.ValueKind == JsonValueKind.String ? generation.GetString() : null;
    }

    private static long StagedMessageBytes(string message)
    {
        if (message.Length > MaximumNativeScriptByteCount)
            throw new InvalidOperationException("A native message requires bounded structural preparation.");
        return System.Text.Encoding.UTF8.GetByteCount(EncodeJavaScriptString(message)) + MaximumFrameEnvelopeBytes + 1;
    }

    private void StartNextPublication()
    {
        if (!this.isShellLoaded || this.activePublication is not null || !this.publications.TryDequeue(out var publication))
            return;
        this.activePublication = publication;
        if (this.DocumentProgressTimeout != Timeout.InfiniteTimeSpan)
        {
            publication.Deadline = this.CreateProgressDeadline(() =>
            {
                if (!ReferenceEquals(this.activePublication, publication)) return;
                var missing = !publication.ScriptCompleted ? "native invocation"
                    : !publication.ReceiverCompleted ? "receiver completion" : "render acknowledgement";
                this.FailPublication(publication,
                    new TimeoutException($"Native browser publication timed out waiting for {missing}."));
            });
        }
        _ = this.InvokePublicationAsync(publication);
    }

    internal static string BuildPublicationScript(IReadOnlyList<string> messages, long generation, long epoch, bool requiresAck)
    {
        var sb = new StringBuilder("(async function(){try{var msgs=[");
        for (var i = 0; i < messages.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(EncodeJavaScriptString(messages[i]));
        }

        sb.Append($"];if(typeof window.{HostBridgeObjectName}.receiveMessages==='function'){{await window.{HostBridgeObjectName}.receiveMessages(msgs);}}else{{for(var m of msgs){{await window.{HostBridgeObjectName}.receiveMessage(m);}}}}");
        // InvokeScript does not await the returned JavaScript promise. Receiver completion
        // is mandatory transport ownership; the later render-frame receipt remains optional.
        sb.Append($"window.chrome.webview.postMessage(JSON.stringify({{type:'publicationComplete',generation:{generation},epoch:{epoch}}}));");
        if (requiresAck)
        {
            sb.Append($"requestAnimationFrame(function(){{window.chrome.webview.postMessage(JSON.stringify({{type:'renderComplete',generation:{generation},epoch:{epoch}}}));}});");
        }
        // Retire receiver-owned assemblies even when a wrapper fails before dispatch.
        sb.Append($"}}catch(error){{var reason=String(error);try{{if(typeof window.{HostBridgeObjectName}.publicationFailed==='function'){{window.{HostBridgeObjectName}.publicationFailed(msgs);}}}}catch(retirementError){{reason+='; publication retirement failed: '+String(retirementError);}}window.chrome.webview.postMessage(JSON.stringify({{type:'renderFailed',generation:{generation},epoch:{epoch},error:reason.slice(0,256)}}));}}}}());");
        return sb.ToString();
    }

    private async Task InvokePublicationAsync(NativePublication publication)
    {
        try
        {
            var script = publication.Script;
            if (publication.Bytes > MaximumNativeScriptByteCount)
                throw new InvalidOperationException("The escaped native script exceeded its hard byte bound.");
            this.MaximumNativeScriptBytes = Math.Max(this.MaximumNativeScriptBytes, System.Text.Encoding.UTF8.GetByteCount(script));
            await this.InvokeScript(script);
            publication.ScriptCompleted = true;
            publication.Deadline?.Progress();
            this.CompletePublication(publication);
        }
        catch (Exception error)
        {
            // Return the original invocation error through the publication receipt, never as an ACK.
            this.FailPublication(publication, error);
        }
        finally { publication.InvocationReturned.TrySetResult(); }
    }

    private void FailPublication(NativePublication publication, Exception error)
    {
        if (!ReferenceEquals(this.activePublication, publication)) return;
        if (publication.DocumentGeneration is { } owner)
        {
            this.documentFailures.TryAdd(owner, error);
            error = this.documentFailures[owner];
        }
        else error = this.publicationFailure ??= error;
        this.RetireMatchingPublications(item => item.DocumentGeneration == publication.DocumentGeneration,
            item => item.Completion.TrySetException(error));
        this.RetireStagedMessages(publication.DocumentGeneration, error);
        this.StartNextPublication();
        this.JavaScriptMessageReceived?.Invoke(this,
            """{"type":"error","message":"Native browser publication failed."}""");
    }

    private void RetireStagedMessages(string? generation, Exception failure)
    {
        if (this.autoBatchMessages.RemoveAll(message => ReadDocumentGeneration(message) == generation) != 0)
            this.autoBatchFailure ??= failure;
        if (this.batchMessages?.RemoveAll(message => ReadDocumentGeneration(message) == generation) > 0)
            this.batchFailure ??= failure;
        var pending = this.pendingMessages.Where(message => ReadDocumentGeneration(message) != generation).ToArray();
        if (pending.Length != this.pendingMessages.Count) this.pendingFailure ??= failure;
        this.pendingMessages.Clear();
        foreach (var message in pending) this.pendingMessages.Enqueue(message);
        this.stagedBytes = this.pendingMessages.Concat(this.autoBatchMessages)
            .Concat(this.batchMessages ?? []).Sum(StagedMessageBytes);
    }

    private void RetireMatchingPublications(Func<NativePublication, bool> matches,
        Action<NativePublication> settle)
    {
        void Retire(NativePublication item)
        {
            item.Deadline?.Dispose();
            this.pendingRecords -= item.Messages.Length;
            this.pendingBytes -= item.Bytes;
            this.retiredPublicationRecords += item.Messages.Length;
            this.retiredPublicationBytes += item.Bytes;
            settle(item);
        }
        if (this.activePublication is { } active && matches(active))
        {
            this.activePublication = null;
            Retire(active);
        }
        var count = this.publications.Count;
        for (var index = 0; index < count; index++)
        {
            var item = this.publications.Dequeue();
            if (matches(item)) Retire(item);
            else this.publications.Enqueue(item);
        }
    }

    private void CompletePublication(NativePublication publication)
    {
        if (!ReferenceEquals(this.activePublication, publication) || !publication.ScriptCompleted ||
            !publication.ReceiverCompleted ||
            (publication.RequiresAck && !publication.Acknowledged)) return;
        this.activePublication = null;
        publication.Deadline?.Dispose();
        this.pendingRecords -= publication.Messages.Length;
        this.pendingBytes -= publication.Bytes;
        this.retiredPublicationRecords += publication.Messages.Length;
        this.retiredPublicationBytes += publication.Bytes;
        publication.Completion.TrySetResult();
        this.StartNextPublication();
    }

    private void RetirePublications()
    {
        this.isShellLoaded = false;
        this.navigationCompleted = this.startupScriptsCompleted = false;
        this.readinessProbeRunning = this.readinessProbeRequested = false;
        this.readinessRevision++;
        this.readinessDeadline?.Dispose();
        this.readinessDeadline = null;
        this.navigationEpoch++;
        this.activePublication?.Deadline?.Dispose();
        this.activePublication?.Completion.TrySetCanceled();
        while (this.publications.TryDequeue(out var publication))
        {
            publication.Deadline?.Dispose();
            publication.Completion.TrySetCanceled();
        }
        this.activePublication = null;
        this.lastPublication = Task.CompletedTask;
        this.publicationFailure = null;
        this.batchFailure = this.autoBatchFailure = this.pendingFailure = null;
        this.retiredDocumentGenerations.Clear();
        this.documentFailures.Clear();
        this.retiredPublicationRecords += this.pendingRecords;
        this.retiredPublicationBytes += this.pendingBytes;
        this.pendingRecords = 0;
        this.pendingBytes = 0;
        this.autoBatchMessages.Clear();
        this.batchMessages = null;
        this.stagedBytes = this.pendingMessages.Sum(StagedMessageBytes);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == HtmlShellProperty)
        {
            this.RetirePublications();
            var shell = this.HtmlShell;
            if (!string.IsNullOrEmpty(shell))
            {
                this.NavigateToString(shell, new Uri("about:blank"));
            }
        }
    }

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        this.isShellLoaded = false;
        this.navigationCompleted = false;
        this.readinessRevision++;
        try { this.DocumentNavigating?.Invoke(this, EventArgs.Empty); }
        finally { this.RetirePublications(); }
    }

    private async void OnNavigationCompleted(object? sender, EventArgs e)
    {
        var revision = ++this.readinessRevision;
        this.isShellLoaded = false;
        this.navigationCompleted = true;
        this.startupScriptsCompleted = false;
        this.readinessProbeRunning = this.readinessProbeRequested = false;
        this.readinessDeadline?.Dispose();
        if (this.DocumentProgressTimeout != Timeout.InfiniteTimeSpan)
        {
            this.readinessDeadline = this.CreateProgressDeadline(() =>
            {
                if (revision == this.readinessRevision && !this.isShellLoaded)
                    this.FailInitialization(revision,
                        new TimeoutException("Native browser document bootstrap timed out waiting for its receiver."));
            });
        }
        try
        {
            foreach (var script in this.startupScripts)
            {
                await this.InvokeScript(script);
                if (revision != this.readinessRevision) return;
                this.readinessDeadline?.Progress();
            }
            this.startupScriptsCompleted = true;
            if (this.RequireDocumentReady) await this.ProbeDocumentReadyAsync(revision);
            else this.CompleteShellReady(revision);
        }
        catch (Exception error) { this.FailInitialization(revision, error); }
    }

    private async Task ProbeDocumentReadyAsync(long revision)
    {
        if (revision != this.readinessRevision || this.isShellLoaded ||
            !this.navigationCompleted || !this.startupScriptsCompleted) return;
        this.readinessProbeRequested = true;
        if (this.readinessProbeRunning) return;
        this.readinessProbeRunning = true;
        try
        {
            // Drain actual readiness notifications that arrived during a native query;
            // a false query alone never schedules another attempt.
            while (revision == this.readinessRevision && this.readinessProbeRequested && !this.isShellLoaded)
            {
                this.readinessProbeRequested = false;
                var ready = await this.InvokeScript(
                    $"window.{HostBridgeObjectName} != null && typeof window.{HostBridgeObjectName} === 'object' && " +
                    $"(typeof window.{HostBridgeObjectName}.receiveMessages === 'function' || " +
                    $"typeof window.{HostBridgeObjectName}.receiveMessage === 'function')");
                if (revision == this.readinessRevision && ready == "true")
                    this.CompleteShellReady(revision);
            }
        }
        catch (Exception error) { this.FailInitialization(revision, error); }
        finally
        {
            if (revision == this.readinessRevision) this.readinessProbeRunning = false;
        }
    }

    private void FailInitialization(long revision, Exception error)
    {
        if (revision != this.readinessRevision) return;
        this.readinessRevision++;
        this.readinessDeadline?.Dispose();
        this.readinessDeadline = null;
        this.isShellLoaded = false;
        this.navigationCompleted = false;
        this.readinessProbeRequested = false;
        this.publicationFailure = error;
        this.RetireMatchingPublications(_ => true, item => item.Completion.TrySetException(error));
        this.pendingMessages.Clear();
        this.autoBatchMessages.Clear();
        this.batchMessages = null;
        this.stagedBytes = 0;
        this.pendingFailure = this.autoBatchFailure = this.batchFailure = error;
        this.InitializationFailed?.Invoke(this, error);
    }

    private void CompleteShellReady(long revision)
    {
        if (revision != this.readinessRevision || this.isShellLoaded) return;
        this.readinessDeadline?.Dispose();
        this.readinessDeadline = null;
        this.isShellLoaded = true;

        if (this.pendingMessages.Count > 0 || this.pendingFailure is not null)
        {
            var messages = this.pendingMessages.ToArray();
            var failure = this.pendingFailure;
            this.pendingFailure = null;
            this.pendingMessages.Clear();
            this.stagedBytes -= messages.Sum(StagedMessageBytes);
            this.DeliverBatch(messages, failure: failure);
        }

        this.StartNextPublication();
        this.Ready?.Invoke(this, EventArgs.Empty);
    }

    private void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        if (e.Body is { } body)
        {
            if (this.RequireDocumentReady)
                this.ObserveDocumentReadyNotification(body);
            if (body.Contains("\"publicationComplete\"", StringComparison.Ordinal) ||
                body.Contains("\"renderComplete\"", StringComparison.Ordinal) ||
                body.Contains("\"renderFailed\"", StringComparison.Ordinal))
            {
                this.HandleRenderComplete(body);
            }

            this.JavaScriptMessageReceived?.Invoke(this, body);
        }
    }

    private void ObserveDocumentReadyNotification(string body)
    {
        JsonDocument notification;
        try { notification = JsonDocument.Parse(body); }
        catch (JsonException) { return; }
        using (notification)
        {
            if (notification.RootElement.ValueKind == JsonValueKind.Object &&
                notification.RootElement.TryGetProperty("type", out var type) &&
                type.ValueKind == JsonValueKind.String && type.GetString() == "ready")
                _ = this.ProbeDocumentReadyAsync(this.readinessRevision);
        }
    }

    private void HandleRenderComplete(string body)
    {
        using var message = JsonDocument.Parse(body);
        var root = message.RootElement;
        if (root.TryGetProperty("type", out var type) && type.GetString() is "publicationComplete" or "renderComplete" or "renderFailed" &&
            root.TryGetProperty("generation", out var generation) && generation.TryGetInt64(out var number) &&
            root.TryGetProperty("epoch", out var epoch) && epoch.TryGetInt64(out var page) &&
            this.activePublication is { } publication &&
            publication.Generation == number && publication.Epoch == page)
        {
            if (type.GetString() == "renderFailed")
            {
                var reason = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                    ? error.GetString() : null;
                if (reason?.Length > 256) reason = reason[..256];
                this.FailPublication(publication, new InvalidOperationException(
                    reason is null ? "Native browser publication failed." : $"Native browser publication failed: {reason}"));
                return;
            }
            if (type.GetString() == "publicationComplete" && !publication.ReceiverCompleted)
            {
                publication.ReceiverCompleted = true;
                publication.Deadline?.Progress();
            }
            else if (type.GetString() == "renderComplete" && publication.RequiresAck && !publication.Acknowledged)
            {
                publication.Acknowledged = true;
                publication.Deadline?.Progress();
            }
            this.CompletePublication(publication);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        this.visibilityOwners.Add(this);
        this.visibilityOwners.AddRange(this.GetVisualAncestors());
        foreach (var owner in this.visibilityOwners) owner.PropertyChanged += this.OnVisibilityOwnerChanged;
        var visible = this.IsProgressVisible;
        this.readinessDeadline?.SetVisible(visible);
        this.activePublication?.Deadline?.SetVisible(visible);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        foreach (var owner in this.visibilityOwners) owner.PropertyChanged -= this.OnVisibilityOwnerChanged;
        this.visibilityOwners.Clear();
        this.RetirePublications();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>Encodes <paramref name="value"/> as a safe double-quoted JavaScript string literal.</summary>
    internal static string EncodeJavaScriptString(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                case '\u2028':
                    builder.Append("\\u2028");
                    break;
                case '\u2029':
                    builder.Append("\\u2029");
                    break;
                default:
                    if (character < 0x20)
                    {
                        builder.Append("\\u").Append(((int)character).ToString("x4"));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }
}
