using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.Visualization;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.Controls;

/// <summary>
/// Renders the agent chat output in a browser-hosted surface. A <see cref="ChatOutputHtmlModel"/>
/// turns the live history/running collections into incremental HTML operations, which this control
/// forwards (as JSON commands) into the page through an <see cref="IControllableBrowser"/> bridge.
/// The browser is built via <see cref="ControllableBrowserFactory"/> so headless tests can substitute
/// a stub. An external "auto-scroll" toggle controls whether content updates follow the bottom.
/// </summary>
public partial class AgentChatOutputControl : UserControl, IChatOutputHtmlSink, IAgentStatusSink
{
    private static readonly IReadOnlyDictionary<string, string> ThemeVariableResourceKeys =
        new Dictionary<string, string>
        {
            ["--chat-background"] = "Theme.Surface.Chat.Background",
            ["--chat-foreground"] = "Theme.Class.normal.Foreground",
            ["--chat-role"] = "Theme.Class.accent.Foreground",
            ["--chat-user"] = "Theme.Class.accent.Foreground",
            ["--chat-reasoning"] = "Theme.Class.muted.Foreground",
            ["--chat-meta"] = "Theme.Class.muted.Foreground",
            ["--chat-error"] = "Theme.Status.Bad",
            ["--chat-uri"] = "Theme.Class.accent.Foreground",
            ["--chat-tool-body-background"] = "Theme.Surface.EntityCard.Background",
            ["--copy-btn-color"] = "Theme.Class.muted.Foreground",
            ["--copy-btn-hover-color"] = "Theme.Class.normal.Foreground",
            ["--copy-btn-confirmed-color"] = "Theme.Class.accent.Foreground",
        };

    private static readonly IToolVisualizerFactory DefaultToolFactory = CompositeToolVisualizerFactory.Combine(
        new AgentSessionVisualizerFactory(),
        new WorkspaceVisualizerFactory(),
        new CopilotToolVisualizerFactory());

    private readonly IControllableBrowser browser;
    private ChatOutputHtmlModel? outputModel;
    private AgentViewModel? subscribedViewModel;
    private AgentStartupProgress? subscribedStartup;
    private bool isAttached;
    private bool suppressScrollOnEnable;
    private TaskCompletionSource? historyLoadedSource;
    private string? activeOutputGeneration;
    private Task browserReadyCompleted = Task.CompletedTask;
    private Task outputFailureObservation = Task.CompletedTask;
    internal Task OutputFailureObserved => this.outputFailureObservation;
    internal Exception? OutputFailure { get; private set; }
    private bool? startupAutoScrollAtBottom;
    private readonly Dictionary<AgentStatusField, string?> pendingStartupStatus = [];

    /// <summary>
    /// Raised when the page requests opening a URL in an external browser.
    /// The event argument is the URL string. The control also invokes
    /// <see cref="AgentViewModel.OpenUrlHandler"/> if a ViewModel is subscribed;
    /// tests must stub or null that delegate to avoid side effects.
    /// </summary>
    public event EventHandler<string>? UrlNavigationRequested;

    /// <summary>
    /// Raised when the user clicks the inspect affordance on a content block.
    /// The event argument is the element id of the content block to inspect.
    /// </summary>
    public event EventHandler<string>? InspectorRequested;

    /// <summary>
    /// Raised when the user clicks the '→ Open sub-agent' jump link on a tool-result block.
    /// The event argument is the <see cref="AgentChat.AgentId"/> of the target sub-agent.
    /// </summary>
    public event EventHandler<string>? NavigateToAgentRequested;

    public AgentChatOutputControl()
    {
        this.InitializeComponent();

        var browserControl = ControllableBrowserFactory.Create();
        this.browser = (IControllableBrowser)browserControl;
        if (browserControl is ControllableWebViewControl nativeBrowser)
        {
            nativeBrowser.RequireDocumentReady = true;
            nativeBrowser.DocumentProgressTimeout = TimeSpan.FromMinutes(2);
            nativeBrowser.DocumentNavigating += (_, _) =>
            {
                this.activeOutputGeneration = null;
                this.historyLoadedSource?.TrySetResult();
                this.historyLoadedSource = null;
                var previousModel = this.outputModel;
                this.outputModel = null;
                previousModel?.Dispose();
            };
            nativeBrowser.InitializationFailed += (_, error) =>
            {
                if (!this.isAttached) return;
                this.OutputFailure = error;
                this.OutputFailureBanner.IsVisible = true;
            };
        }
        this.browser.Ready += this.OnBrowserReady;
        this.browser.JavaScriptMessageReceived += this.OnBrowserMessageReceived;
        this.BrowserHost.Child = browserControl;
        this.ActualThemeVariantChanged += (_, _) =>
            this.browser.PostMessageToJavaScript(ChatOutputBrowserCommands.Theme(this.GetThemeClassName()));

        // Forward WebView2 accelerator-key events (e.g. Alt, Alt+1–0) to the bound AgentViewModel
        // so the MainWindow can update IsAltHeld and route GoToTabAtIndex commands even when focus
        // is inside the embedded browser.
        if (browserControl is AcceleratorAwareWebView acceleratorWebView)
        {
            acceleratorWebView.AltKeyStateChanged += this.OnBrowserAltKeyStateChanged;
            acceleratorWebView.GoToTabAtIndexRequested += this.OnBrowserGoToTabAtIndexRequested;
            acceleratorWebView.GoToWorkspacePaneAtIndexRequested += this.OnBrowserGoToWorkspacePaneAtIndexRequested;
        }

        // Generic accelerator forwarding (issue #1189): install BrowserAcceleratorBehavior so that
        // every WebView2 accelerator key is re-raised as a routed KeyDown/KeyUp event on the browser
        // control itself. Avalonia's tunnel/bubble routing then walks every ancestor — including
        // DockTabSwitchController's tunnel handlers (Alt-hold overlay) and MainWindow.OnPreviewKeyDown.
        // A KeyBinding ancestor walk after the raise mirrors KeyboardDevice.ProcessRawEvent and
        // fires Window-level bindings such as Ctrl+W. Replaces the earlier direct-invoke path from
        // #1168 which bypassed the routed pipeline.
        if (browserControl is Avalonia.Controls.Control avaloniaControl)
        {
            BrowserAcceleratorBehavior.SetIsEnabled(avaloniaControl, true);

            // Native document find must bypass both routed handlers and ancestor bindings.
            // Other accelerators (including Ctrl+W and Alt navigation) still reach the app.
            BrowserAcceleratorBehavior.SetNonCapturedAcceleratorKeys(avaloniaControl, new List<KeyGesture>
            {
                new(Key.F, KeyModifiers.Control),
                new(Key.F, KeyModifiers.Meta),
                new(Key.F3),
                new(Key.F3, KeyModifiers.Shift),
                new(Key.Escape),
            });
        }
    }

    private void OnBrowserAltKeyStateChanged(object? sender, bool isAltHeld)
    {
        this.subscribedViewModel?.RaiseAltKeyStateChanged(isAltHeld);
    }

    private void OnBrowserGoToTabAtIndexRequested(object? sender, int index)
    {
        this.subscribedViewModel?.RaiseGoToTabAtIndex(index);
    }

    private void OnBrowserGoToWorkspacePaneAtIndexRequested(object? sender, int index)
    {
        this.subscribedViewModel?.RaiseGoToWorkspacePaneAtIndex(index);
    }

    public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
        => this.PrepareUpdateContent(path, location, content)();

    public Action PrepareUpdateContent(string path, ChatOutputUpdateLocation location, string content)
        => this.PrepareSinkCommand(new(path, location, content));

    /// <summary>Acquires ordered output credit before producing large structural content.</summary>
    public Task<ChatOutputPublicationWriter> AcquirePublicationAsync(System.Threading.CancellationToken cancellationToken = default)
        => (this.outputModel ?? throw new InvalidOperationException("The native output has no active owner."))
            .AcquireSinkPublicationAsync(cancellationToken);

    public async Task PublishAsync(Func<IChatOutputHtmlSink, IEnumerable<ChatOutputPreparedMutation>> producer,
        System.Threading.CancellationToken cancellationToken = default)
    {
        await using var writer = await this.AcquirePublicationAsync(cancellationToken);
        await writer.PublishAsync(producer);
    }

    public IEnumerable<ChatOutputPreparedMutation> PrepareUpdateParts(
        string path, ChatOutputUpdateLocation location, string content)
        => [new(this.PrepareUpdateContent(path, location, content), content.Length * 6L)];

    private IEnumerable<ChatOutputPreparedMutation> PrepareUpdateParts(
        string path, ChatOutputUpdateLocation location, string content, string? generation)
    {
        if (generation is null) yield break;
        foreach (var command in ChatOutputDomCommands.Update(path, ToWireLocation(location), content, generation))
        {
            var prepared = command;
            yield return new(() =>
            {
                if (this.IsCurrentOutputGeneration(generation)) this.browser.PostMessageToJavaScript(prepared);
            }, ChatOutputDomCommands.EncodedBytes(prepared) + 512);
        }
    }

    public void RemoveContent(string path)
        => this.PrepareRemoveContent(path)();

    public Action PrepareRemoveContent(string path)
        => this.PrepareSinkCommand(new(path, null, null));

    public void ScrollToBottom()
    {
        if (this.outputModel is { } model && this.IsCurrentOutputGeneration(model.GenerationId))
            model.EnqueueSinkScroll();
        else this.ScrollToBottomCore();
    }

    private void ScrollToBottomCore(string? generation = null)
    {
        if (this.subscribedViewModel?.AutoScrollEnabled == false ||
            this.subscribedViewModel is null && this.startupAutoScrollAtBottom == false)
        {
            return;
        }

        this.browser.PostMessageToJavaScript(generation is null
            ? ChatOutputBrowserCommands.ScrollAutomatically() : ChatOutputBrowserCommands.ScrollAutomatically(generation));
    }

    public void PatchToolContent(ChatOutputToolContentPatch patch)
        => this.PreparePatchToolContent(patch)();

    public IEnumerable<ChatOutputPreparedMutation> PreparePatchParts(ChatOutputToolContentPatch patch)
        => [new(this.PreparePatchToolContent(patch), patch.EstimatedBytes)];

    private IEnumerable<ChatOutputPreparedMutation> PreparePatchParts(ChatOutputToolContentPatch patch, string? generation)
    {
        if (generation is null) yield break;
        foreach (var command in ChatOutputDomCommands.Patch(patch, generation))
        {
            var prepared = command;
            yield return new(() =>
            {
                if (this.IsCurrentOutputGeneration(generation)) this.browser.PostMessageToJavaScript(prepared);
            }, ChatOutputDomCommands.EncodedBytes(prepared) + 512);
        }
    }

    public Action PreparePatchToolContent(ChatOutputToolContentPatch patch)
        => this.PrepareSinkCommand(new(patch.Path, null, null, ToolPatch: patch));

    public void MoveContent(ChatOutputContentMove move)
        => this.PrepareMoveContent(move)();

    public Action PrepareMoveContent(ChatOutputContentMove move)
        => this.PrepareSinkCommand(new(move.Path, null, null, Move: move));

    public void PatchActivity(ChatOutputActivityPatch patch)
        => this.PrepareSinkCommand(new("chat-root-activity", null, null, Activity: patch))();

    public IEnumerable<ChatOutputPreparedMutation> PrepareActivityParts(ChatOutputActivityPatch patch)
        => this.outputModel is { } model ? this.PrepareActivityParts(patch, model.GenerationId) : [];

    private IEnumerable<ChatOutputPreparedMutation> PrepareActivityParts(ChatOutputActivityPatch patch, string generation)
    {
        foreach (var command in ChatOutputBrowserCommands.Activity(patch, generation))
        {
            var prepared = command;
            yield return new(() =>
            {
                if (this.IsCurrentOutputGeneration(generation)) this.browser.PostMessageToJavaScript(prepared);
            }, ChatOutputDomCommands.EncodedBytes(prepared) + 512);
        }
    }

    private Action PrepareSinkCommand(SinkCommand command)
    {
        var model = this.outputModel;
        return () =>
        {
            if (model is not null && this.IsCurrentOutputGeneration(model.GenerationId))
                model.EnqueueSinkCommand(command);
        };
    }

    // The ordered output owner batches and retires these queued commands, not the caller's UI turn.
    public void BeginBatch() { }

    public void EndBatch() { }

    public Task EndBatchAsync() => this.outputModel?.SinkPublicationsSettled ?? Task.CompletedTask;

    private sealed class NativeSink(AgentChatOutputControl owner, string generation) : IChatOutputHtmlSink
    {
        public bool SupportsCanonicalSource => true;
        private readonly long documentEpoch = owner.browser.DocumentEpoch;

        public async Task RetirePreparedContentAsync()
        {
            // Abort is synchronous and generation-scoped, and must work even when the
            // ordinary publication queue is faulted. It never parses or publishes content.
            if (owner.isAttached && owner.browser.DocumentEpoch == this.documentEpoch &&
                (owner.activeOutputGeneration is null || owner.activeOutputGeneration == generation))
                await owner.browser.RetireGenerationAsync(generation);
        }

        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => this.Forward(new(path, location, content));
        public Action PrepareUpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => () => this.UpdateContent(path, location, content);
        public IEnumerable<ChatOutputPreparedMutation> PrepareUpdateParts(
            string path, ChatOutputUpdateLocation location, string content)
            => owner.PrepareUpdateParts(path, location, content, generation);
        public IEnumerable<ChatOutputPreparedMutation> PrepareTextUpdateParts(string path, ChatOutputUpdateLocation location,
            string elementId, IEnumerable<string> text)
        {
            foreach (var command in ChatOutputDomCommands.TextUpdate(path, ToWireLocation(location), elementId, text, generation))
            {
                var prepared = command;
                yield return new(() =>
                {
                    if (owner.IsCurrentOutputGeneration(generation)) owner.browser.PostMessageToJavaScript(prepared);
                }, ChatOutputDomCommands.EncodedBytes(prepared) + 512);
            }
        }
        public IEnumerable<ChatOutputPreparedMutation> PrepareSourceParts(string path, ChatOutputUpdateLocation location,
            IEnumerable<ChatOutputSourceOperation> source)
        {
            foreach (var command in ChatOutputDomCommands.SourceUpdate(path, ToWireLocation(location), source, generation))
            {
                var prepared = command;
                yield return new(() =>
                {
                    if (owner.IsCurrentOutputGeneration(generation)) owner.browser.PostMessageToJavaScript(prepared);
                }, ChatOutputDomCommands.EncodedBytes(prepared) + 512);
            }
        }
        public void PatchToolContent(ChatOutputToolContentPatch patch)
            => this.Forward(new(patch.Path, null, null, ToolPatch: patch));
        public Action PreparePatchToolContent(ChatOutputToolContentPatch patch) => () => this.PatchToolContent(patch);
        public IEnumerable<ChatOutputPreparedMutation> PreparePatchParts(ChatOutputToolContentPatch patch)
            => owner.PreparePatchParts(patch, generation);
        public void RemoveContent(string path) => this.PrepareRemoveContent(path)();
        public Action PrepareRemoveContent(string path)
            => this.PrepareNativeCommand(ChatOutputBrowserCommands.Remove(path, generation));
        public void MoveContent(ChatOutputContentMove move) => this.PrepareMoveContent(move)();
        public Action PrepareMoveContent(ChatOutputContentMove move)
            => this.PrepareNativeCommand(ChatOutputBrowserCommands.MoveContent(move, generation));
        public void PatchActivity(ChatOutputActivityPatch patch)
            => this.Forward(new("chat-root-activity", null, null, Activity: patch));
        public IEnumerable<ChatOutputPreparedMutation> PrepareActivityParts(ChatOutputActivityPatch patch)
            => owner.PrepareActivityParts(patch, generation);
        public void ScrollToBottom() => owner.ScrollToBottomCore(generation);
        public void BeginBatch() => owner.browser.BeginBatch();
        public void EndBatch() => owner.browser.EndBatch();
        public async Task EndBatchAsync()
        {
            var model = owner.outputModel;
            var receipt = owner.browser.EndBatchAsync();
            try { await receipt; }
            catch (OperationCanceledException) when (receipt.IsCanceled)
            {
                if (model?.GenerationId == generation) model.Dispose();
                throw;
            }
        }

        private Action PrepareNativeCommand(string command) => () =>
        {
            if (owner.IsCurrentOutputGeneration(generation))
                owner.browser.PostMessageToJavaScript(command);
        };

        private void Forward(SinkCommand command)
        {
            if (owner.IsCurrentOutputGeneration(generation))
                owner.PrepareSinkCommand(command)();
        }
    }

    internal Task HistoryLoaded
        => this.historyLoadedSource?.Task ?? this.outputModel?.HistoryLoaded ?? Task.CompletedTask;

    internal Task BrowserReadyCompleted => this.browserReadyCompleted;

    internal event Action<ChatOutputHtmlModel>? OutputModelCandidateCreated;

    public void UpdateStatus(AgentStatusField field, string? value)
    {
        if (this.subscribedViewModel is { } agent) agent.StatusSink.UpdateStatus(field, value);
        else this.pendingStartupStatus[field] = value;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        this.isAttached = true;
        this.AttachOutputModel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        this.isAttached = false;
        this.DetachOutputModel();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == DataContextProperty && this.isAttached)
        {
            this.AttachOutputModel();
        }
    }

    private static string ToWireLocation(ChatOutputUpdateLocation location) => location switch
    {
        ChatOutputUpdateLocation.Replace => "replace",
        ChatOutputUpdateLocation.Before => "before",
        ChatOutputUpdateLocation.After => "after",
        ChatOutputUpdateLocation.Append => "append",
        ChatOutputUpdateLocation.Prepend => "prepend",
        ChatOutputUpdateLocation.HistoryPosition => "history-position",
        ChatOutputUpdateLocation.ToolSegmentOwner => "tool-segment-owner",
        _ => throw new ArgumentOutOfRangeException(nameof(location), location, null),
    };

    private static string ReadShellHtml()
    {
        var assembly = typeof(AgentChatOutputControl).Assembly;
        var resourceName = Array.Find(
            assembly.GetManifestResourceNames(),
            name => name.EndsWith("chat-output-shell.html", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Embedded chat-output-shell.html resource was not found.");
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("Could not open the chat-output-shell.html resource stream.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static string InjectThemeIntoHtml(
        string html,
        IReadOnlyDictionary<string, string> variables)
    {
        var sb = new StringBuilder("<style>:root{");
        foreach (var (key, value) in variables)
            sb.Append(key).Append(':').Append(value).Append(';');
        sb.Append("}</style>");
        return html.Replace("</head>", sb + "</head>", StringComparison.OrdinalIgnoreCase);
    }

    private void AttachOutputModel()
    {
        this.DetachOutputModel();

        if (!this.isAttached || this.DataContext is not (AgentViewModel or AgentStartupProgress))
        {
            return;
        }

        if (this.DataContext is AgentStartupProgress startup)
        {
            if (startup.IsRetired)
                return;
            this.subscribedStartup = startup;
            startup.Retired += this.OnStartupRetired;
            startup.Ready += this.OnStartupReady;
            startup.DisplaySourceAvailable += this.OnDisplaySourceAvailable;
            startup.RuntimeSourceReplacement += this.OnRuntimeSourceReplacementAsync;
            this.SubscribeReadyOwner(startup.ReadyAgent);
        }

        if (this.DataContext is AgentViewModel agentViewModel)
        {
            this.subscribedViewModel = agentViewModel;
            agentViewModel.PropertyChanged += this.OnViewModelPropertyChanged;
        }

        // Reload the shell so a reused control starts from an empty page. LoadShell always
        // re-navigates — a plain HtmlShell assignment is deduplicated by the property system when
        // the markup is unchanged (the common case: the shell string is deterministic), which would
        // skip the reload, never re-raise Ready, and leave outputModel null after a reattach.
        // OnBrowserReady creates the ChatOutputHtmlModel once the shell is ready, and again on
        // every subsequent reload, so both the first-load and spontaneous-reload paths are unified.
        var html = ReadShellHtml();
        var themeVariables = this.BuildThemeVariables();
        this.browser.LoadShell(InjectThemeIntoHtml(html, themeVariables));
    }

    private void DetachOutputModel()
    {
        if (this.activeOutputGeneration is { } generation)
            // Close may run in a native window callback after publication has already failed.
            // The stored fault belongs to the publication owner, not the detach notification.
            this.browser.PostLifecycleMessageToActiveGeneration(generation, ChatOutputBrowserCommands.DetachActivity(generation));
        this.OutputFailure = null;
        this.OutputFailureBanner.IsVisible = false;
        this.startupAutoScrollAtBottom = null;
        this.pendingStartupStatus.Clear();
        this.activeOutputGeneration = null;
        this.historyLoadedSource?.TrySetResult();
        this.historyLoadedSource = null;

        var model = this.outputModel;
        this.outputModel = null;
        model?.Dispose();

        if (this.subscribedStartup is { } startup)
        {
            startup.Retired -= this.OnStartupRetired;
            startup.Ready -= this.OnStartupReady;
            startup.DisplaySourceAvailable -= this.OnDisplaySourceAvailable;
            startup.RuntimeSourceReplacement -= this.OnRuntimeSourceReplacementAsync;
            this.subscribedStartup = null;
        }

        if (this.subscribedViewModel is not null)
        {
            this.subscribedViewModel.PropertyChanged -= this.OnViewModelPropertyChanged;
            this.subscribedViewModel = null;
        }

    }

    private void OnStartupRetired(object? sender, EventArgs e)
        => this.DetachOutputModel();

    private Task OnRuntimeSourceReplacementAsync(IAgentChatPresentationSource replacement)
        => (this.outputModel ?? throw new InvalidOperationException("The retained native surface has no output owner."))
            .ReattachLocalDisplayHistoryAsync(replacement);

    private async void OnDisplaySourceAvailable(object? sender, EventArgs e)
    {
        if (this.subscribedStartup is { UsesBoundedHistory: true, ObservedChat: { } chat } &&
            chat.GetService(typeof(IAgentChatPresentationSource)) is IAgentChatPresentationSource source &&
            this.outputModel is { } model)
            await model.AttachDisplayHistoryAsync(source);
    }

    private void SubscribeReadyOwner(AgentViewModel? agent)
    {
        if (agent is null) return;
        if (this.subscribedViewModel is not null)
            this.subscribedViewModel.PropertyChanged -= this.OnViewModelPropertyChanged;
        this.subscribedViewModel = agent;
        agent.PropertyChanged += this.OnViewModelPropertyChanged;
        this.outputModel?.AttachExecutionActivity(agent.AgentChat.GetService(typeof(IAgentExecutionActivitySource)) as IAgentExecutionActivitySource);
        if (this.startupAutoScrollAtBottom is { } atBottom) this.SetAutoScrollFromPage(atBottom);
        foreach (var status in this.pendingStartupStatus) agent.StatusSink.UpdateStatus(status.Key, status.Value);
        this.pendingStartupStatus.Clear();
    }

    private void OnStartupReady(object? sender, EventArgs args)
    {
        if (this.subscribedStartup?.ReadyAgent is not { } agent) return;
        this.SubscribeReadyOwner(agent);
        this.outputModel?.ReplaceSessionDecorations(agent.SubAgentDisplays, BuildAncestors(agent.AgentChat), agent.ParentAgentDisplay);
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentViewModel.IsReasoningVisible))
        {
            this.outputModel?.Refresh();
        }
        else if (e.PropertyName == nameof(AgentViewModel.AutoScrollEnabled)
            && this.subscribedViewModel?.AutoScrollEnabled == true
            && !this.suppressScrollOnEnable)
        {
            this.browser.PostMessageToJavaScript(ChatOutputBrowserCommands.Scroll());
        }
    }

    private async void OnBrowserReady(object? sender, EventArgs e)
    {
        var readyTask = this.OnBrowserReadyAsync();
        this.browserReadyCompleted = readyTask;
        await readyTask;
    }

    private async Task OnBrowserReadyAsync()
    {
        if (this.DataContext is AgentStartupProgress { IsRetired: true })
            return;
        var generation = this.BeginOutputGeneration();

        // Always post the theme first so CSS variables are set before any DOM operations arrive.
        this.browser.PostMessageToJavaScript(ChatOutputBrowserCommands.Theme(this.GetThemeClassName()));

        if (!this.isAttached)
        {
            return;
        }

        if (this.DataContext is AgentStartupProgress startup)
        {
            this.outputModel = new ChatOutputHtmlModel(
                generation,
                () => this.IsCurrentOutputGeneration(generation),
                startup.History,
                startup.RunningItems,
                () => startup.ReadyAgent?.IsReasoningVisible ?? false,
                new NativeSink(this, generation),
                toolFactory: DefaultToolFactory,
                statusSink: this,
                resolveSubAgentId: callId => (startup.ObservedChat as AgentChat)?.TryGetSubAgentIdByToolCallId(callId),
                subAgents: startup.ReadyAgent?.SubAgentDisplays,
                ancestors: startup.ReadyAgent is { } ready ? BuildAncestors(ready.AgentChat) : null,
                parentAgent: startup.ReadyAgent?.ParentAgentDisplay,
                historyPopulation: () => startup.ObservedChat?.HistoryPopulated ?? Task.CompletedTask,
                displaySource: startup.ObservedChat?.GetService(typeof(IAgentChatPresentationSource)) as IAgentChatPresentationSource,
                deferLiveToolFormatting: true);
            this.outputFailureObservation = this.ObserveOutputFailureAsync(this.outputModel);
            this.outputModel.AttachExecutionActivity(startup.ObservedChat?.GetService(typeof(IAgentExecutionActivitySource)) as IAgentExecutionActivitySource);
            this.OnDisplaySourceAvailable(startup, EventArgs.Empty);
            return;
        }
        if (this.subscribedViewModel is not { } vm)
            return;

        // Track the full ready → history-populated → rendered pipeline so callers (and tests) can
        // await the point at which persisted history has actually been rendered (issue #1009).
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this.historyLoadedSource = completion;

        // Subscribe immediately so restore deltas are retained. Large histories index each delta
        // during acquisition, then publish a bounded usable window at the population barrier
        // instead of repeatedly formatting temporary loading windows (issue #1009).

        // The control may have been detached or re-bound to a different view model while awaiting;
        // abandon this stale cycle rather than rendering into a reused browser.
        if (!this.IsCurrentOutputGeneration(generation)
            || this.subscribedViewModel != vm
            || this.historyLoadedSource != completion)
        {
            completion.TrySetResult();
            return;
        }

        // Auto-scroll is enabled from the start. ScrollToBottom will be called after the
        // first (newest) history chunk in Phase B, making recent content visible immediately.
        var presentationSource = vm.AgentChat.GetService(typeof(IAgentChatPresentationSource)) as IAgentChatPresentationSource;
        var candidate = new ChatOutputHtmlModel(
            generation,
            () => this.IsCurrentOutputGeneration(generation),
            presentationSource is null ? vm.History : [],
            vm.RunningItems,
            isReasoningVisible: () => vm.IsReasoningVisible,
            sink: new NativeSink(this, generation),
            toolFactory: DefaultToolFactory,
            statusSink: this,
            resolveSubAgentId: vm.AgentChat is AgentChat localChat
                ? localChat.TryGetSubAgentIdByToolCallId
                : null,
            subAgents: vm.SubAgentDisplays,
            ancestors: BuildAncestors(vm.AgentChat),
            parentAgent: vm.ParentAgentDisplay,
            historyPopulation: presentationSource is null ? () => vm.HistoryPopulated : null,
            displaySource: presentationSource, beforeDisplayBaseline: this.BeforeDisplayBaseline,
            deferLiveToolFormatting: true);

        this.OutputModelCandidateCreated?.Invoke(candidate);

        if (!this.IsCurrentOutputGeneration(generation)
            || this.subscribedViewModel != vm
            || this.historyLoadedSource != completion)
        {
            candidate.Dispose();
            completion.TrySetResult();
            return;
        }

        this.outputModel = candidate;
        candidate.AttachExecutionActivity(vm.AgentChat.GetService(typeof(IAgentExecutionActivitySource)) as IAgentExecutionActivitySource);
        this.outputFailureObservation = this.ObserveOutputFailureAsync(candidate);

        // Enable auto-scroll so the page follows live updates; the explicit scroll-to-bottom
        // is issued by the model after the first history chunk, not here.
        if (this.IsCurrentOutputGeneration(generation))
        {
            this.suppressScrollOnEnable = true;
            vm.AutoScrollEnabled = true;
            this.suppressScrollOnEnable = false;
        }

        // Complete the tracked pipeline task once the initial history render finishes.
        _ = CompleteWhenLoadedAsync(completion, vm.HistoryPopulated, candidate);
        try
        {
            await vm.HistoryPopulated;
        }
        catch (Exception)
        {
            // The live model retains diagnostics and any partial history when acquisition fails.
        }
    }

    private string BeginOutputGeneration()
    {
        this.OutputFailure = null;
        this.OutputFailureBanner.IsVisible = false;
        var generation = Guid.NewGuid().ToString("N");
        this.activeOutputGeneration = generation;
        this.historyLoadedSource?.TrySetResult();
        this.historyLoadedSource = null;
        var previousModel = this.outputModel;
        this.outputModel = null;
        previousModel?.Dispose();
        this.browser.PostMessageToJavaScript(ChatOutputBrowserCommands.BeginGeneration(generation));
        return generation;
    }

    private bool IsCurrentOutputGeneration(string generation)
        => this.isAttached
            && string.Equals(this.activeOutputGeneration, generation, StringComparison.Ordinal);

    private async Task ObserveOutputFailureAsync(ChatOutputHtmlModel model)
    {
        var failure = await model.FailureNotification.ConfigureAwait(false);
        if (failure is null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!ReferenceEquals(this.outputModel, model) ||
                !this.IsCurrentOutputGeneration(model.GenerationId)) return;
            this.OutputFailure = failure;
            this.OutputFailureBanner.IsVisible = true;
        });
        if (failure is ChatOutputFrontierGapException && model.AttachedDisplaySource is not null)
            await this.RecoverFailedOutputAsync(model, failure);
    }

    private object? recoveredOutputOwner;
    internal Func<Task>? BeforeDisplayBaseline { get; set; }
    internal Exception? OriginalOutputFailure { get; private set; }

    private async Task RecoverFailedOutputAsync(ChatOutputHtmlModel failed, Exception original)
    {
        object? owner = null;
        var admitted = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            owner = this.DataContext;
            if (!ReferenceEquals(this.outputModel, failed) ||
                !this.IsCurrentOutputGeneration(failed.GenerationId) ||
                ReferenceEquals(this.recoveredOutputOwner, owner)) return false;
            this.recoveredOutputOwner = owner;
            this.OriginalOutputFailure = original;
            failed.Dispose();
            return true;
        });
        if (!admitted) return;
        try { await failed.HistoryProjectionSettled.ConfigureAwait(false); }
        catch (Exception retirement)
        {
            if (!ReferenceEquals(retirement, original))
            {
                original.Data["OutputRetirementFailure"] = retirement;
                return;
            }
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!ReferenceEquals(this.outputModel, failed) || !ReferenceEquals(this.DataContext, owner) ||
                !this.IsCurrentOutputGeneration(failed.GenerationId)) return Task.CompletedTask;
            // A fresh snapshot/subscription owns a new generation; never replay an old
            // partially applied native batch or revive the failed graph worker.
            return this.OnBrowserReadyAsync();
        });
    }

    private static async Task CompleteWhenLoadedAsync(TaskCompletionSource completion, Task historyPopulated, ChatOutputHtmlModel model)
    {
        try
        {
            await historyPopulated;
            await model.HistoryLoaded;
            await model.DrainHistoryAsync();
            completion.TrySetResult();
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }
    }

    private static async Task InvokeStartupActionAsync(IAgentChat chat, string href)
    {
        try { await AgentStartupActions.TryInvokeAsync(chat, href); }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            chat.EnqueueTransientDiagnostic("The startup action is no longer available. Retry session startup.");
        }
    }

    private void OnBrowserMessageReceived(object? sender, string message)
    {
        JsonElement root;
        try
        {
            root = JsonSerializer.Deserialize<JsonElement>(message);
        }
        catch (JsonException)
        {
            return;
        }

        if (!root.TryGetProperty("type", out var typeProp))
        {
            return;
        }

        switch (typeProp.GetString())
        {
            case "toolBody":
            case "formatLiveToolBody":
            {
                if (this.outputModel is { } model &&
                    root.TryGetProperty("generation", out var generation) &&
                    generation.GetString() == model.GenerationId &&
                    root.TryGetProperty("target", out var target) &&
                    root.TryGetProperty("payload", out var payload))
                {
                    if (target.GetString() is not { } id) break;
                    if (typeProp.GetString() == "formatLiveToolBody")
                    {
                        if (payload.Deserialize<ChatOutputLazyToolBody.LiveCapture>() is { Reference: not null } capture)
                            _ = model.FormatLiveToolBodyAsync(id, capture);
                    }
                    else if (payload.Deserialize<Phantom.Workspaces.Llm.Interfaces.AgentDisplayToolPayloadReference>() is { } reference)
                        _ = model.LoadToolBodyAsync(id, reference);
                }
                break;
            }
            case "historyPage":
            case "historyViewport":
            case "historyRetry":
            {
                if (this.outputModel is { } model &&
                    root.TryGetProperty("generation", out var generation) &&
                    generation.GetString() == model.GenerationId)
                    _ = this.ApplyHistoryRequestAsync(model, root.Clone(), typeProp.GetString()!);
                break;
            }
            case "renderComplete":
            {
                break;
            }

            case "scrollState":
            {
                var atBottom = root.TryGetProperty("atBottom", out var ab) && ab.GetBoolean();
                this.SetAutoScrollFromPage(atBottom);
                break;
            }
            case "openUrl":
            {
                if (root.TryGetProperty("url", out var urlProp))
                {
                    var url = urlProp.GetString();
                    if (!string.IsNullOrEmpty(url))
                    {
                        if (url.StartsWith("phantom-startup:", StringComparison.Ordinal))
                        {
                            var chat = this.subscribedViewModel?.AgentChat
                                ?? (this.DataContext as AgentStartupProgress)?.ObservedChat;
                            if (chat is not null)
                                _ = InvokeStartupActionAsync(chat, url);
                            break;
                        }
                        this.UrlNavigationRequested?.Invoke(this, url);
                        if (this.subscribedViewModel is { } origin)
                            _ = origin.OpenDocumentLinkAsync(url,
                                root.TryGetProperty("assistantRunId", out var runId) && runId.ValueKind == JsonValueKind.String
                                    ? runId.GetString() : null,
                                fromTranscript: true);
                    }
                }
                break;
            }
            case "inspect":
            {
                if (root.TryGetProperty("contentId", out var contentIdProp))
                {
                    var contentId = contentIdProp.GetString();
                    if (!string.IsNullOrEmpty(contentId))
                    {
                        this.InspectorRequested?.Invoke(this, contentId);
                        var contentJson = root.TryGetProperty("contentJson", out var contentJsonProp)
                            ? contentJsonProp.GetString() ?? string.Empty
                            : string.Empty;
                        var inspector = new AIContentInspectorWindow(contentId, contentJson);
                        if (TopLevel.GetTopLevel(this) is Window owner)
                        {
                            inspector.Show(owner);
                        }
                        else
                        {
                            inspector.Show();
                        }
                    }
                }
                break;
            }
            case "commandFailed":
            {
                if (root.TryGetProperty("path", out var pathProp)
                    && root.TryGetProperty("generation", out var generationProp))
                {
                    var path = pathProp.GetString();
                    var generation = generationProp.GetString();
                    if (!string.IsNullOrEmpty(path)
                        && !string.IsNullOrEmpty(generation)
                        && this.IsCurrentOutputGeneration(generation))
                    {
                        this.outputModel?.NotifyInsertionFailed(path);
                    }
                }
                break;
            }
            case "navigateToAgent":
            {
                if (root.TryGetProperty("agentId", out var agentIdProp))
                {
                    var agentId = agentIdProp.GetString();
                    if (!string.IsNullOrEmpty(agentId))
                    {
                        this.NavigateToAgentRequested?.Invoke(this, agentId);
                        this.subscribedViewModel?.NavigateToAgentHandler?.Invoke(agentId);
                    }
                }
                break;
            }
        }
    }

    private async Task ApplyHistoryRequestAsync(ChatOutputHtmlModel model, JsonElement request, string type)
    {
        try
        {
            if (type == "historyRetry")
                await model.RetryDisplayHistoryAsync();
            else if (type == "historyPage" && request.TryGetProperty("index", out var index))
                await model.NavigateHistoryAsync(index.GetInt32());
            else if (type == "historyViewport")
                await model.ViewportHistoryAsync(request.GetProperty("index").GetInt32(),
                    request.GetProperty("request").GetInt64(),
                    request.GetProperty("retained").Deserialize<string[]>() ??
                        throw new InvalidDataException("A history viewport requires retained owner addresses."),
                    request.GetProperty("catalogue").GetString() ??
                        throw new InvalidDataException("A history viewport requires its canonical catalogue cut."));
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            var chat = this.subscribedViewModel?.AgentChat ?? this.subscribedStartup?.ObservedChat;
            if (chat is null) throw;
            chat.EnqueueTransientDiagnostic($"History navigation failed: {error.Message}");
        }
    }

    private void SetAutoScrollFromPage(bool atBottom)
    {
        this.startupAutoScrollAtBottom = atBottom;
        if (this.subscribedViewModel is null)
        {
            return;
        }

        // Suppress the "scroll to bottom" side-effect that fires when AutoScrollEnabled
        // transitions to true — the page is already at the bottom when atBottom is true.
        this.suppressScrollOnEnable = true;
        this.subscribedViewModel.AutoScrollEnabled = atBottom;
        this.suppressScrollOnEnable = false;
    }

    private string GetThemeClassName()
        => this.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light ? "light" : "dark";

    private IReadOnlyDictionary<string, string> BuildThemeVariables()
    {
        var variables = new Dictionary<string, string>();
        foreach (var (cssVariable, resourceKey) in ThemeVariableResourceKeys)
        {
            if (this.TryFindResource(resourceKey, out var resource)
                && resource is ISolidColorBrush brush)
            {
                variables[cssVariable] = ToCssColor(brush.Color);
            }
        }

        return variables;
    }

    private static string ToCssColor(Color color)
        => color.A == 255
            ? $"#{color.R:x2}{color.G:x2}{color.B:x2}"
            : $"rgba({color.R}, {color.G}, {color.B}, {(color.A / 255.0):0.###})";

    /// <summary>
    /// Builds the ancestry chain from the root agent down to <paramref name="agentChat"/> (inclusive),
    /// for use as the breadcrumb in the running sub-agents panel.
    /// </summary>
    private static IReadOnlyList<IRunningSubAgent> BuildAncestors(IAgentChat agentChat)
    {
        const int maxDepth = 64;
        var chain = new List<IRunningSubAgent>();
        AgentChat? current = agentChat as AgentChat;
        if (current is null)
        {
            return agentChat is IRunningSubAgent remote ? [remote] : [];
        }
        var depth = 0;
        while (current is not null && depth < maxDepth)
        {
            chain.Add(current);
            current = current.ParentAgent;
            depth++;
        }

        chain.Reverse();
        return chain;
    }
}
