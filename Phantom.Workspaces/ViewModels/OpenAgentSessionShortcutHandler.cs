using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using AgentSchema;
using Avalonia.Threading;
using Phantom.Workspaces.Agent.Gui;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Data;
using Phantom.Workspaces.Gui.Shared.Utilities;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Llm.SlashCommands;
using Phantom.Workspaces.Llm.Trust;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.Logging;
using Phantom.Workspaces.Services.Navigation;
using Phantom.Workspaces.Transport;
using Phantom.Workspaces.Utilities;

namespace Phantom.Workspaces.ViewModels;

public sealed class OpenAgentSessionShortcutHandler : ShortcutHandler, IAsyncDisposable
{
    private readonly ViewModelLifetime lifetime = new();
    private readonly AgentSessionShortcutContext agentSessionShortcutContext;
    private readonly ITrustedExecutorSelector trustedExecutorSelector;
    private readonly IRunningAgentChatTable runningAgentChatTable;
    private readonly IAgentSessionOwnerDecisionProvider ownerDecisionProvider;
    private readonly ITransportFactoryRegistry? transportFactoryRegistry;
    private readonly Func<Action, Task> invokeOnUiThreadAsync;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan stageDeadline;
    private readonly ConcurrentDictionary<string, ObservableLoggerFactory> sessionLoggers =
        new(StringComparer.Ordinal);

    internal ObservableLoggerFactory GetSessionLogger(string sessionId)
        => this.sessionLoggers.GetOrAdd(sessionId, static _ => new ObservableLoggerFactory());

    internal void RegisterSessionLogger(string sessionId, ObservableLoggerFactory memoryFactory)
        => this.sessionLoggers.TryAdd(sessionId, memoryFactory);

    /// <summary>
    /// The running-agent-chat table used by this handler. Exposed so co-located view models that
    /// share the launchpad → session flow (see <c>AgentManifestLaunchpadViewModel</c>) can acquire
    /// chats through the same factory-mediated path required by #1109 / #1180 rather than the
    /// static <see cref="AgentFactory.CreateAgentChatAsync"/> helper, which bypasses
    /// <see cref="AgentChatFactory"/>'s <c>WithSelfAsFactory</c> self-injection.
    /// </summary>
    internal IRunningAgentChatTable RunningAgentChatTable => this.runningAgentChatTable;

    public OpenAgentSessionShortcutHandler(
        AgentSessionShortcutContext agentSessionShortcutContext,
        ITrustedExecutorSelector trustedExecutorSelector,
        IRunningAgentChatTable runningAgentChatTable)
        : this(
            agentSessionShortcutContext,
            trustedExecutorSelector,
            runningAgentChatTable,
            new AgentSessionOwnerDecisionProvider(),
            null)
    {
    }

    internal OpenAgentSessionShortcutHandler(
        AgentSessionShortcutContext agentSessionShortcutContext,
        ITrustedExecutorSelector trustedExecutorSelector,
        IRunningAgentChatTable runningAgentChatTable,
        IAgentSessionOwnerDecisionProvider ownerDecisionProvider,
        ITransportFactoryRegistry? transportFactoryRegistry = null,
        Func<Action, Task>? invokeOnUiThreadAsync = null,
        TimeProvider? timeProvider = null,
        TimeSpan? stageDeadline = null)
    {
        this.agentSessionShortcutContext = agentSessionShortcutContext;
        this.trustedExecutorSelector = trustedExecutorSelector;
        this.runningAgentChatTable = runningAgentChatTable ?? throw new ArgumentNullException(nameof(runningAgentChatTable));
        this.ownerDecisionProvider = ownerDecisionProvider
            ?? throw new ArgumentNullException(nameof(ownerDecisionProvider));
        this.transportFactoryRegistry = transportFactoryRegistry;
        this.invokeOnUiThreadAsync = invokeOnUiThreadAsync ?? InvokeOnUiThreadAsync;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.stageDeadline = stageDeadline ?? TimeSpan.FromSeconds(15);
        if (this.stageDeadline <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(stageDeadline));
    }

    public ValueTask DisposeAsync() => lifetime.DisposeAsync();

    public override ValueTask<bool> ShouldApplyTo(
        MainWindowViewModel mainWindowViewModel,
        Shortcut shortcut,
        SubscribedEntityViewModel entityViewModel,
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(shortcut == Shortcut.Open
            && entityViewModel.IsEntityType("agent-session"));
    }

    public override async Task<bool> Handle(
        MainWindowViewModel mainWindowViewModel,
        Shortcut shortcut,
        SubscribedEntityViewModel entityViewModel)
    {
        var existingTab = mainWindowViewModel.WorkspacePanes
            .SelectMany(pane => pane.Tabs.Select(tab => (Pane: pane, Tab: tab)))
            .FirstOrDefault(item => item.Tab.Entity?.EntityId == entityViewModel.EntityId);
        if (existingTab.Tab is not null)
        {
            if (existingTab.Tab is AgentSessionWorkspaceTabViewModel failedTab
                && failedTab.State == AgentTabState.Failed)
            {
                failedTab.ResetFailedLoading();
                var scheduler = SynchronizationContextTaskScheduler.FromCurrent();
                lifetime.Run(ct => InitializeTabInBackgroundAsync(
                    mainWindowViewModel, entityViewModel, failedTab, scheduler, ct));
            }
            return await mainWindowViewModel.NavigateToTabAsync(
                new UiPath(existingTab.Pane.Id, existingTab.Tab.Id),
                openEntityIfNoTab: true);
        }

        // Open a loading tab immediately so the user sees feedback right away.
        // Use a pane-scoped ID so OpenTabAsync deduplicates within the same workspace pane
        // while still allowing the same session to be open in multiple panes simultaneously,
        // sharing a single AgentChat via RunningAgentChatTable.
        var paneId = mainWindowViewModel.SelectedWorkspacePane?.Id;

        string? agentSessionId = null;
        if (entityViewModel.Data is System.Text.Json.JsonElement entityDataElement
            && entityDataElement.TryGetProperty("agent-session-id", out var agentSidEl)
            && agentSidEl.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            agentSessionId = agentSidEl.GetString();
        }

        var loadingTab = new AgentSessionWorkspaceTabViewModel
        {
            Id = paneId is not null ? $"{paneId}-{entityViewModel.EntityId}" : entityViewModel.EntityId.ToString(),
            Title = entityViewModel.DisplayName,
            DockRegion = "full",
            Entity = entityViewModel,
            NotificationService = mainWindowViewModel.NotificationService,
            AgentSessionId = agentSessionId,
            WorkspacePaneId = paneId,
        };
        await mainWindowViewModel.OpenTabAsync(loadingTab);

        // Complete initialization in the background
        var foregroundScheduler = SynchronizationContextTaskScheduler.FromCurrent();
        lifetime.Run(ct => InitializeTabInBackgroundAsync(
            mainWindowViewModel, entityViewModel, loadingTab, foregroundScheduler, ct));

        return true;
    }

    private async Task InitializeTabInBackgroundAsync(
        MainWindowViewModel mainWindowViewModel,
        SubscribedEntityViewModel agentSessionEntity,
        AgentSessionWorkspaceTabViewModel tab,
        TaskScheduler foregroundScheduler,
        CancellationToken ct)
    {
        (AgentViewModel agent, ObservableLoggerFactory loggerFactory, RunningAgentChatLease? lease)? result = null;
        var published = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, tab.StartupCancellation);
        ct = deadline.Token;
        using var diagnosticScope = SessionAttachDiagnosticScope.Begin();
        var stage = "service-initialization";
        var correlation = SessionAttachDiagnosticScope.CurrentAttempt!;
        var sessionEntityId = agentSessionEntity.EntityId.ToString();
        var agentSessionId = tab.AgentSessionId
            ?? (agentSessionEntity.Data is JsonElement data
                ? ReadStringProperty(data, "agent-session-id")
                : null)
            ?? "unknown";
        var ownerProfileEntityId = agentSessionEntity.Data is JsonElement ownerData
            ? ReadOwnerProfileEntityId(ownerData) ?? "unknown"
            : "unknown";
        var started = this.timeProvider.GetTimestamp();
        void SetWaitingForOwnerDecision(bool waiting)
        {
            if (waiting)
                ReportStage("owner-decision");
        }
        var logger = mainWindowViewModel.ApplicationServices.LoggerFactory
            .CreateLogger<OpenAgentSessionShortcutHandler>();
        void ReportStage(string next)
        {
            logger.LogInformation(
                "Session loading; attempt {Attempt}; stage {Stage}; elapsed-ms {ElapsedMs}; outcome started. "
                + "session-entity-id {SessionEntityId}; agent-session-id {AgentSessionId}; owner-profile-entity-id {OwnerProfileEntityId}.",
                correlation,
                next,
                this.timeProvider.GetElapsedTime(started).TotalMilliseconds,
                sessionEntityId,
                agentSessionId,
                ownerProfileEntityId);
            stage = next;
            _ = this.invokeOnUiThreadAsync(() =>
            {
                if (!ct.IsCancellationRequested)
                    tab.StartupProgress.Report(tab.Title, next);
            });
        }
        try
        {
            ReportStage(stage);
            result = await this.TryBuildAgentAsync(
                mainWindowViewModel, agentSessionEntity, tab, foregroundScheduler,
                deadline.Token, ReportStage, SetWaitingForOwnerDecision);
            deadline.Token.ThrowIfCancellationRequested();
            ReportStage("ready-publication");
            await this.AwaitStageAsync(_ => this.invokeOnUiThreadAsync(() =>
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (result is var (agent, loggerFactory, lease))
                {
                    if (lease is not null)
                    {
                        tab.SetLease(lease);
                    }
                    deadline.Token.ThrowIfCancellationRequested();
                    tab.SetReady(agent, loggerFactory);
                    published = true;
                }
                else
                {
                    tab.SetFailed("Could not load agent session: missing required entity data.");
                    published = true;
                }

                mainWindowViewModel.NotifyAgentTabStateChanged();
            }), deadline.Token, "ready-publication");
            if (result is not null)
                logger.LogInformation(
                    "Session loading; attempt {Attempt}; stage ready-publication; outcome ready. "
                    + "session-entity-id {SessionEntityId}; agent-session-id {AgentSessionId}; owner-profile-entity-id {OwnerProfileEntityId}.",
                    correlation,
                    sessionEntityId,
                    agentSessionId,
                    ownerProfileEntityId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogInformation(
                "Session loading; attempt {Attempt}; stage {Stage}; elapsed-ms {ElapsedMs}; outcome cancelled. "
                + "session-entity-id {SessionEntityId}; agent-session-id {AgentSessionId}; owner-profile-entity-id {OwnerProfileEntityId}.",
                correlation,
                stage,
                this.timeProvider.GetElapsedTime(started).TotalMilliseconds,
                sessionEntityId,
                agentSessionId,
                ownerProfileEntityId);
        }
        catch (SessionLoadingStageTimeoutException error)
        {
            logger.LogWarning(error,
                "Session loading; attempt {Attempt}; stage {Stage}; elapsed-ms {ElapsedMs}; reason stage-timeout. "
                + "session-entity-id {SessionEntityId}; agent-session-id {AgentSessionId}; owner-profile-entity-id {OwnerProfileEntityId}.",
                correlation,
                error.Stage,
                this.timeProvider.GetElapsedTime(started).TotalMilliseconds,
                sessionEntityId,
                agentSessionId,
                ownerProfileEntityId);
            await this.PublishLoadingFailureAsync(() =>
            {
                if (!ct.IsCancellationRequested && tab.State == AgentTabState.Loading)
                {
                    tab.SetFailed($"Session loading timed out at {error.Stage}. Check remote reachability and retry opening the session.");
                    mainWindowViewModel.NotifyAgentTabStateChanged();
                }
            }, logger);
        }
        catch (Exception ex)
        {
            var diagnosticId = ex is RemoteAgentSessionException remote
                ? remote.CorrelationId.ToString("D")
                : "none";
            var reason = ex is RemoteAgentStatusTimeoutException ? "status-timeout"
                : ex is RemoteAgentStatusException status ? status.ReasonCode : "session-load-failure";
            var snapshot = SessionLoadingDiagnostics.CaptureOperationalSnapshot(
                stage, correlation, sessionEntityId, agentSessionId, ownerProfileEntityId,
                this.timeProvider.GetElapsedTime(started).TotalMilliseconds,
                agentSessionEntity.Data, diagnosticId, reason);
            logger.LogWarning(ex,
                "Session loading; attempt {Attempt}; stage {Stage}; elapsed-ms {ElapsedMs}; reason {Reason}. "
                + "session-entity-id {SessionEntityId}; agent-session-id {AgentSessionId}; owner-profile-entity-id {OwnerProfileEntityId}; diagnostic-id {DiagnosticId}; "
                + "operational-snapshot {Snapshot}.",
                correlation,
                stage,
                this.timeProvider.GetElapsedTime(started).TotalMilliseconds,
                reason,
                sessionEntityId,
                agentSessionId,
                ownerProfileEntityId,
                diagnosticId,
                snapshot);
            await this.PublishLoadingFailureAsync(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                var diagnosticSuffix = ex is RemoteAgentSessionException remoteSession
                    ? $" Diagnostic id: {remoteSession.CorrelationId:D}."
                    : string.Empty;
                tab.SetFailed($"Session loading failed at {stage}. Check remote reachability and retry opening the session.{diagnosticSuffix}");
                mainWindowViewModel.NotifyAgentTabStateChanged();
            }, logger);
        }
        finally
        {
            if (!published && result is { } unpublished)
            {
                await this.AwaitLoadingCleanupAsync(DisposeUnpublishedResultAsync(unpublished), logger);
            }
        }
    }

    private static async Task InvokeOnUiThreadAsync(Action action)
        => await Dispatcher.UIThread.InvokeAsync(action);

    internal Action CreateStartupCancellationAction(MainWindowViewModel main, AgentSessionWorkspaceTabViewModel tab)
    {
        var cancellation = tab.StartupCancellation;
        return () => _ = this.invokeOnUiThreadAsync(() =>
        {
            if (cancellation.IsCancellationRequested)
                return;
            if (tab.State == AgentTabState.Loading)
                tab.CancelStartup();
            else if (tab.State == AgentTabState.Ready)
                _ = main.RequestCloseTabAsync(tab);
        });
    }

    private async Task PublishLoadingFailureAsync(Action action, ILogger logger)
    {
        using var timer = new CancellationTokenSource(this.stageDeadline, this.timeProvider);
        try
        {
            var publication = this.invokeOnUiThreadAsync(() =>
            {
                if (!timer.IsCancellationRequested)
                    action();
            });
            await publication.WaitAsync(timer.Token);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested)
        {
            logger.LogWarning("Session loading; stage failure-publication; reason stage-timeout.");
        }
    }

    internal async Task AwaitLoadingCleanupAsync(Task cleanup, ILogger? logger = null)
    {
        using var timer = new CancellationTokenSource(this.stageDeadline, this.timeProvider);
        try
        {
            await cleanup.WaitAsync(timer.Token);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested)
        {
            if (logger is not null)
                logger.LogWarning("Session loading; stage resource-cleanup; reason stage-timeout.");
            else
                System.Diagnostics.Trace.TraceWarning("Session loading resource cleanup timed out.");
        }
    }

    internal async Task<T> AwaitLoadingStageAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken ct,
        string stage,
        Func<T, Task>? disposeLate = null,
        Action<string>? reportStage = null)
        => await this.AwaitStageAsync(operation, ct, stage, disposeLate, reportStage);

    private async Task<T> AwaitStageAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken ct,
        string stage,
        Func<T, Task>? disposeLate = null,
        Action<string>? reportStage = null)
    {
        var boundedOperation = stage is "transport-choice" or "owner-profile-lookup" or "owner-takeover" or "local-profile-preferences";
        using var timer = new CancellationTokenSource(
            boundedOperation ? this.stageDeadline : Timeout.InfiniteTimeSpan,
            this.timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        var task = operation(linked.Token);
        T result;
        try
        {
            result = await task.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            if (disposeLate is not null)
                _ = this.DisposeLateStageAsync(task, disposeLate, stage, reportStage);
            throw new SessionLoadingStageTimeoutException(stage);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (disposeLate is not null)
                _ = this.DisposeLateStageAsync(task, disposeLate, stage, reportStage);
            throw;
        }
        if (ct.IsCancellationRequested || timer.IsCancellationRequested)
        {
            if (disposeLate is not null)
                await this.AwaitLoadingCleanupAsync(disposeLate(result));
            ct.ThrowIfCancellationRequested();
            throw new SessionLoadingStageTimeoutException(stage);
        }
        return result;
    }

    private async Task AwaitStageAsync(
        Func<CancellationToken, Task> operation, CancellationToken ct, string stage)
        => await this.AwaitStageAsync(async token =>
        {
            await operation(token);
            return true;
        }, ct, stage);

    private async Task DisposeLateStageAsync<T>(
        Task<T> task, Func<T, Task> dispose, string stage, Action<string>? reportStage)
    {
        try
        {
            await dispose(await task.ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            reportStage?.Invoke("late-stage-cleanup-failed");
            System.Diagnostics.Trace.TraceWarning(
                "Session loading late-stage cleanup failed at {0}.", stage);
        }
    }

    private sealed class SessionLoadingStageTimeoutException(string stage)
        : TimeoutException("Session loading stage timed out.")
    {
        public string Stage { get; } = stage;
    }

    private static async Task DisposeUnpublishedResultAsync(
        (AgentViewModel agent, ObservableLoggerFactory loggerFactory, RunningAgentChatLease? lease) result)
    {
        try
        {
            if (result.lease is not null)
            {
                await result.agent.DisposeViewResourcesAsync();
                await result.lease.DisposeAsync();
            }
            else
            {
                await result.agent.DisposeAsync();
            }
        }
        finally
        {
            result.loggerFactory.Dispose();
        }
    }

    /// <summary>
    /// Creates an <see cref="AgentSessionWorkspaceTabViewModel"/> for the given
    /// <paramref name="agentSessionEntity"/> without opening it as a tab.
    /// Returns <see langword="null"/> if the entity data is missing required fields or the
    /// referenced agent-definition entity cannot be found.
    /// </summary>
    public async Task<AgentSessionWorkspaceTabViewModel?> TryCreateAgentSessionTabForRestoreAsync(
        CreateAgentSessionTabForRestoreRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await this.TryCreateAgentSessionTabForRestoreCoreAsync(
            request.MainWindowViewModel,
            request.AgentSessionEntity,
            request.TabId,
            request.Title,
            request.DockRegion,
            ct);
    }

    private async Task<AgentSessionWorkspaceTabViewModel?> TryCreateAgentSessionTabForRestoreCoreAsync(
        MainWindowViewModel mainWindowViewModel,
        SubscribedEntityViewModel agentSessionEntity,
        string? tabId = null,
        string? title = null,
        string? dockRegion = null,
        CancellationToken ct = default)
    {
        string? agentSessionId = null;
        if (agentSessionEntity.Data is System.Text.Json.JsonElement entityDataElement
            && entityDataElement.TryGetProperty("agent-session-id", out var agentSidEl)
            && agentSidEl.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            agentSessionId = agentSidEl.GetString();
        }

        var loadingTab = new AgentSessionWorkspaceTabViewModel
        {
            Id = tabId ?? agentSessionEntity.EntityId.ToString(),
            Title = !string.IsNullOrEmpty(title)
                ? title
                : !string.IsNullOrEmpty(agentSessionEntity.DisplayName)
                    ? agentSessionEntity.DisplayName
                    : agentSessionEntity.EntityId.ToString(),
            DockRegion = dockRegion ?? "full",
            Entity = agentSessionEntity,
            NotificationService = mainWindowViewModel.NotificationService,
            AgentSessionId = agentSessionId,
            WorkspacePaneId = mainWindowViewModel.SelectedWorkspacePane?.Id,
        };

        var foregroundScheduler = SynchronizationContextTaskScheduler.FromCurrent();
        lifetime.Run(lifetimeCt => InitializeRestoredTabAsync(lifetimeCt));

        return loadingTab;

        async Task InitializeRestoredTabAsync(CancellationToken lifetimeCt)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetimeCt);
            await InitializeTabInBackgroundAsync(
                mainWindowViewModel,
                agentSessionEntity,
                loadingTab,
                foregroundScheduler,
                linked.Token);
        }
    }

    /// <summary>
    /// #1129: Restore-aware factory override that routes the workspace-open/restore path
    /// through the shortcut pipeline. Delegates to
    /// <see cref="TryCreateAgentSessionTabForRestoreAsync"/> so agent-session entities keep
    /// producing an <see cref="AgentSessionWorkspaceTabViewModel"/> (not the generic entity
    /// card) while preserving the saved tab metadata.
    /// </summary>
    public override async Task<WorkspaceTabViewModel?> TryCreateTabForRestoreAsync(
        MainWindowViewModel mainWindowViewModel,
        SubscribedEntityViewModel entityViewModel,
        string? tabId,
        string? title,
        string? dockRegion)
    {
        return await this.TryCreateAgentSessionTabForRestoreAsync(
            new CreateAgentSessionTabForRestoreRequest
            {
                MainWindowViewModel = mainWindowViewModel,
                AgentSessionEntity = entityViewModel,
                TabId = tabId,
                Title = title,
                DockRegion = dockRegion,
            });
    }

    /// <summary>
    /// Creates an agent chat for the given session in the <see cref="IRunningAgentChatTable"/>,
    /// enqueues <paramref name="resumePrompt"/> as the first user message, and returns the
    /// acquired lease. Returns <see langword="null"/> when the entity data is missing required fields.
    /// </summary>
    internal async Task<RunningAgentChatLease?> TryStartAutoResumeAsync(
        MainWindowViewModel mainWindowViewModel,
        SubscribedEntityViewModel agentSessionEntity,
        string resumePrompt,
        TaskScheduler foregroundScheduler,
        CancellationToken ct = default)
    {
        if (agentSessionEntity.Data is not JsonElement agentSessionEntityData
            || !agentSessionEntityData.TryGetProperty("agent-session-id", out var agentSessionIdElement)
            || agentSessionIdElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(agentSessionIdElement.GetString()))
        {
            return null;
        }

        var agentSessionId = agentSessionIdElement.GetString();
        var parameterValues = agentSessionEntityData.TryGetProperty("parameter-values", out var pvElement)
            ? ReadStringDictionary(pvElement)
            : null;

        var memoryFactory = this.GetSessionLogger(agentSessionId!);
        var agentServices = await this.agentSessionShortcutContext.CreateAgentServicesAsync(
            mainWindowViewModel,
            new SessionTeeLoggerFactory(mainWindowViewModel.ApplicationServices.LoggerFactory, memoryFactory),
            ct);
        var acquisition = await this.OpenPersistedSessionAsync(
            mainWindowViewModel,
            agentSessionEntityData,
            AgentSessionOpenIntent.StartOrAttach,
            ct);
        var lease = await this.runningAgentChatTable.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId(agentSessionId!),
                AgentSessionEntity = acquisition.Entity,
                AgentServices = agentServices,
                ForegroundScheduler = foregroundScheduler,
                ToolResourceFactory = agentServices.ToolResourceFactory,
                Parameters = parameterValues,
                AgentDefinitionResolver = CreateAgentDefinitionResolver(mainWindowViewModel),
                EntityName = agentSessionEntity.DisplayName,
                EntityId = agentSessionEntity.EntityId.ToString(),
                // #1135: For auto-resume, the session's owning workspace is the currently-selected
                // pane at auto-resume time (the pane the tab will be restored into).
                WorkspaceId = mainWindowViewModel.SelectedWorkspacePane?.Id,
                AcquisitionMode = acquisition.Mode,
                OwningProfileTransport = acquisition.Transport,
            },
            ct);

        var resumed = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (lease.AgentChat is AgentChat localChat)
            {
                localChat.EnqueueUserMessage(resumePrompt);
            }
            else
            {
                var queues = lease.AgentChat.InputQueues;
                await queues.EnqueueAsync(
                    new EnqueueAgentInputRequest
                    {
                        TargetQueueId = queues.DefaultQueue.Snapshot.QueueId,
                        Messages = [new Microsoft.Extensions.AI.ChatMessage(
                            Microsoft.Extensions.AI.ChatRole.User,
                            resumePrompt)],
                        CommandId = Guid.NewGuid(),
                        ExpectedRevision = queues.Snapshot.Revision,
                    },
                    ct);
            }
            ct.ThrowIfCancellationRequested();
            resumed = true;
            return lease;
        }
        finally
        {
            if (!resumed)
            {
                await lease.DisposeAsync();
            }
        }
    }

    public async Task<AgentSessionWorkspaceTabViewModel> CreateAgentSessionTabAsync(
        CreateAgentSessionTabRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await this.CreateAgentSessionTabAsync(
            request.MainWindowViewModel,
            request.AgentSessionEntity,
            request.AgentChat,
            remoteProfileDisplayName: null);
    }

    internal async Task<AgentSessionWorkspaceTabViewModel> CreateAgentSessionTabWithRemoteProfileAsync(
        CreateAgentSessionTabRequest request,
        string? remoteProfileDisplayName,
        ObservableLoggerFactory sessionMemoryFactory)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await this.CreateAgentSessionTabAsync(
            request.MainWindowViewModel,
            request.AgentSessionEntity,
            request.AgentChat,
            remoteProfileDisplayName,
            sessionMemoryFactory);
    }

    private async Task<AgentSessionWorkspaceTabViewModel> CreateAgentSessionTabAsync(
        MainWindowViewModel mainWindowViewModel,
        SubscribedEntityViewModel agentSessionEntity,
        IAgentChat agentChat,
        string? remoteProfileDisplayName,
        ObservableLoggerFactory? sessionMemoryFactory = null)
    {
        // #1122: Capture the UI-thread scheduler synchronously before any awaits so it truly
        // reflects the calling thread's SynchronizationContext, then thread it through to
        // AgentViewModel so its sub-agent restore continuation mutates UI-bound state on the
        // UI thread.
        var foregroundScheduler = SynchronizationContextTaskScheduler.FromCurrent();
        var loggerFactory = sessionMemoryFactory ?? this.GetSessionLogger(agentChat.Information.AgentSessionId);
        var tab = new AgentSessionWorkspaceTabViewModel
        {
            Id = agentSessionEntity.EntityId.ToString(),
            Title = agentSessionEntity.DisplayName,
            DockRegion = "full",
            Entity = agentSessionEntity,
            NotificationService = mainWindowViewModel.NotificationService,
            AgentSessionId = agentChat.Information.AgentSessionId,
            WorkspacePaneId = mainWindowViewModel.SelectedWorkspacePane?.Id,
        };
        tab.SetRemoteProfileDisplayName(remoteProfileDisplayName);
        // #1429: materialize through the single seam so slash commands are wired on this path too.
        var agent = this.ComposeSessionAgentViewModel(
            new ComposeSessionAgentViewModelOptions
            {
                MainWindowViewModel = mainWindowViewModel,
                LoggerFactory = loggerFactory,
                AgentChat = agentChat,
                AgentSessionEntity = agentSessionEntity,
                Tab = tab,
                ForegroundScheduler = foregroundScheduler,
            });
        tab.SetReady(agent, loggerFactory);
        return tab;
    }

    internal async Task<(AgentViewModel agent, ObservableLoggerFactory loggerFactory, RunningAgentChatLease? lease)?> TryBuildAgentAsync(
        MainWindowViewModel mainWindowViewModel,
        SubscribedEntityViewModel agentSessionEntity,
        AgentSessionWorkspaceTabViewModel tab,
        TaskScheduler foregroundScheduler,
        CancellationToken ct = default,
        Action<string>? reportStage = null,
        Action<bool>? setWaitingForOwnerDecision = null)
    {
        if (agentSessionEntity.Data is not JsonElement agentSessionEntityData
            || !agentSessionEntityData.TryGetProperty("agent-session-id", out var agentSessionIdElement)
            || agentSessionIdElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(agentSessionIdElement.GetString()))
        {
            return null;
        }

        var agentSessionId = agentSessionIdElement.GetString();
        var parameterValues = agentSessionEntityData.TryGetProperty("parameter-values", out var pvElement)
            ? ReadStringDictionary(pvElement)
            : null;

        var loggerFactory = this.GetSessionLogger(agentSessionId!);
        reportStage?.Invoke("service-initialization");
        var agentServices = await this.AwaitStageAsync(stageToken =>
            this.agentSessionShortcutContext.CreateAgentServicesAsync(
                mainWindowViewModel,
                new SessionTeeLoggerFactory(mainWindowViewModel.ApplicationServices.LoggerFactory, loggerFactory),
                stageToken),
            ct, "service-initialization");

        // Extract display-name and description from entity data to populate AgentChat properties
        string? entityDisplayName = null;
        string? entityDescription = null;
        if (agentSessionEntityData.TryGetProperty("display-name", out var displayNameElement)
            && displayNameElement.TryGetProperty("default", out var displayNameDefaultElement)
            && displayNameDefaultElement.ValueKind == JsonValueKind.String)
        {
            entityDisplayName = displayNameDefaultElement.GetString();
        }
        if (agentSessionEntityData.TryGetProperty("description", out var descriptionElement)
            && descriptionElement.ValueKind == JsonValueKind.String)
        {
            entityDescription = descriptionElement.GetString();
        }

        var agentDefinitionResolver = CreateAgentDefinitionResolver(mainWindowViewModel);
        var acquisition = await this.OpenPersistedSessionAsync(
            mainWindowViewModel,
            agentSessionEntityData,
            AgentSessionOpenIntent.StartOrAttach,
            ct, reportStage, setWaitingForOwnerDecision);
        tab.SetRemoteProfileDisplayName(acquisition.RemoteProfileDisplayName);

        reportStage?.Invoke("remote-flight-chat-acquisition");
        var lease = await this.AwaitStageAsync(stageToken => this.runningAgentChatTable.AcquireAsync(
            new AcquireAgentChatRequest
            {
                ObserveInitializingChat = chat =>
                {
                    if (!ct.IsCancellationRequested)
                        tab.StartupProgress.Observe(chat);
                },
                UseBoundedDisplayHistory = true,
                ProgressCancellation = tab.StartupCancellation,
                CancelStartup = this.CreateStartupCancellationAction(mainWindowViewModel, tab),
                AgentSessionId = new AgentSessionId(agentSessionId!),
                AgentSessionEntity = acquisition.Entity,
                AgentServices = agentServices,
                ForegroundScheduler = foregroundScheduler,
                ToolResourceFactory = agentServices.ToolResourceFactory,
                Parameters = parameterValues,
                AgentDefinitionResolver = agentDefinitionResolver,
                EntityName = agentSessionEntity.DisplayName,
                EntityId = agentSessionEntity.EntityId.ToString(),
                EntityDisplayName = entityDisplayName,
                EntityDescription = entityDescription,
                // #1135: Stamp the pane the session was started/opened in so cross-workspace
                // status-button clicks (running-agent brain) can switch to it before focusing.
                WorkspaceId = tab.WorkspacePaneId,
                AcquisitionMode = acquisition.Mode,
                OwningProfileTransport = acquisition.Transport,
            },
            stageToken), ct, "remote-flight-chat-acquisition",
            async late => await late.DisposeAsync(), reportStage);
        AgentViewModel? agent = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            // #1429: build + wire slash commands through the single GUI session-composition seam.
            agent = this.ComposeSessionAgentViewModel(
                new ComposeSessionAgentViewModelOptions
                {
                    MainWindowViewModel = mainWindowViewModel,
                    LoggerFactory = loggerFactory,
                    AgentChat = lease.AgentChat,
                    AgentSessionEntity = agentSessionEntity,
                    Tab = tab,
                    ForegroundScheduler = foregroundScheduler,
                });

            var profileEntityId = mainWindowViewModel.EntityBroker.EntityRepository.WorkspaceEntitySession.UserComputerProfileEntityId;
            if (profileEntityId != default)
            {
                reportStage?.Invoke("local-profile-preferences");
                var profileEntities = await this.AwaitStageAsync(
                    stageToken => mainWindowViewModel.EntityBroker.GetEntitiesAsync([profileEntityId], stageToken),
                    ct, "local-profile-preferences");
            var profileEntity = profileEntities.FirstOrDefault();
            if (profileEntity?.Data is JsonElement profileData)
            {
                if (profileData.TryGetProperty("chat-input", out var chatInputEl)
                    && chatInputEl.TryGetProperty("show-help-text", out var showHelpEl)
                    && showHelpEl.ValueKind == JsonValueKind.False)
                {
                    agent.ShowChatInputHelpText = false;
                }
            }

                agent.PropertyChanged += (sender, e) =>
                {
                    if (e.PropertyName == nameof(AgentViewModel.ShowChatInputHelpText)
                        && sender is AgentViewModel vm)
                    {
                        _ = SaveChatInputHelpTextAsync(mainWindowViewModel, profileEntityId, vm.ShowChatInputHelpText);
                    }
                };
            }

            ct.ThrowIfCancellationRequested();
            return (agent, loggerFactory, lease);
        }
        catch
        {
            if (agent is not null)
                await this.AwaitLoadingCleanupAsync(agent.DisposeViewResourcesAsync().AsTask());
            await this.AwaitLoadingCleanupAsync(lease.DisposeAsync().AsTask());
            throw;
        }
    }

    internal async Task<(
        AgentChatAcquisitionMode Mode,
        Phantom.Workspaces.Transport.ITransport? Transport,
        JsonElement Entity,
        string? RemoteProfileDisplayName)> OpenPersistedSessionAsync(
        MainWindowViewModel mainWindowViewModel,
        JsonElement agentSessionEntity,
        AgentSessionOpenIntent openIntent,
        CancellationToken ct,
        Action<string>? reportStage = null,
        Action<bool>? setWaitingForOwnerDecision = null)
    {
        if (!agentSessionEntity.TryGetProperty("ownership-generation", out _)
            || !agentSessionEntity.TryGetProperty("host-profile-entity-id", out var ownerElement)
            || ownerElement.ValueKind != JsonValueKind.String
            || !Guid.TryParse(ownerElement.GetString(), out var owner))
        {
            return (AgentChatAcquisitionMode.Local, null, agentSessionEntity, null);
        }

        var localOwner = mainWindowViewModel.EntityBroker.EntityRepository
            .WorkspaceEntitySession.UserComputerProfileEntityId;
        if (owner == localOwner.Value)
        {
            return (AgentChatAcquisitionMode.Local, null, agentSessionEntity, null);
        }

        reportStage?.Invoke("owner-profile-lookup");
        var ownerProfiles = await this.AwaitStageAsync(
            stageToken => mainWindowViewModel.EntityBroker.GetEntitiesAsync([new EntityId(owner)], stageToken),
            ct, "owner-profile-lookup");
        var remoteProfileDisplayName = ownerProfiles.FirstOrDefault()?.DisplayName;
        var registry = this.transportFactoryRegistry
            ?? mainWindowViewModel.TransportComposition?.TransportFactoryRegistry
            ?? throw new InvalidOperationException(
                "The persisted agent session is owned by another profile, but remote transport is unavailable.");
        using var descriptor = JsonDocument.Parse(
            $$"""{"type":"user-computer-profile","entity-id":"{{owner:D}}"}""");
        reportStage?.Invoke("transport-choice");
        var transport = await this.AwaitStageAsync(
            stageToken => registry.ConnectToAsync(descriptor.RootElement, stageToken),
            ct, "transport-choice", async late => await late.DisposeAsync(), reportStage);
        var acquisition = await this.ResolveRemoteOwnerAsync(
            agentSessionEntity, owner, localOwner.Value, transport, openIntent, ct,
            reportStage, setWaitingForOwnerDecision);
        return (
            acquisition.Mode,
            acquisition.Transport,
            acquisition.Entity,
            acquisition.Mode == AgentChatAcquisitionMode.Local ? null : remoteProfileDisplayName);
    }

    internal async Task<(
        AgentChatAcquisitionMode Mode,
        Phantom.Workspaces.Transport.ITransport? Transport,
        JsonElement Entity)> ResolveRemoteOwnerAsync(
        JsonElement agentSessionEntity,
        Guid owner,
        Guid localOwner,
        Phantom.Workspaces.Transport.ITransport transport,
        CancellationToken ct,
        Action<string>? reportStage = null)
        => await this.ResolveRemoteOwnerAsync(
            agentSessionEntity,
            owner,
            localOwner,
            transport,
            AgentSessionOpenIntent.StartOrAttach,
            ct, reportStage);

    private async Task<(
        AgentChatAcquisitionMode Mode,
        Phantom.Workspaces.Transport.ITransport? Transport,
        JsonElement Entity)> ResolveRemoteOwnerAsync(
        JsonElement agentSessionEntity,
        Guid owner,
        Guid localOwner,
        Phantom.Workspaces.Transport.ITransport transport,
        AgentSessionOpenIntent openIntent,
        CancellationToken ct,
        Action<string>? reportStage = null,
        Action<bool>? setWaitingForOwnerDecision = null)
    {
        var transferTransport = false;
        try
        {
            var generation = agentSessionEntity.GetProperty("ownership-generation").GetInt64();
            var statusRequest = new AgentSessionOpenRequest
            {
                ProtocolVersion = Phantom.Workspaces.Llm.Remote.AgentSessionProtocol.Version,
                AgentSessionId = agentSessionEntity.GetProperty("agent-session-id").GetString()
                    ?? throw new InvalidOperationException("The persisted agent session id is missing."),
                ExpectedOwningProfileEntityId = owner.ToString("D"),
                ExpectedOwnershipGeneration = generation,
                OpenIntent = AgentSessionOpenIntent.Status,
                AttachmentToken = Guid.NewGuid().ToString("N"),
                DiagnosticAttempt = SessionAttachDiagnosticScope.CurrentAttempt,
                Capabilities = [],
            };
            var status = await RemoteAgentSessionClient.GetStatusAsync(
                new AgentSessionStatusRequest
                {
                    Transport = transport,
                    OpenRequest = statusRequest,
                },
                ct, this.stageDeadline, this.timeProvider, reportStage);
            reportStage?.Invoke("owner-decision");
            setWaitingForOwnerDecision?.Invoke(true);
            AgentSessionOwnerDecision decision;
            try
            {
                decision = await this.ownerDecisionProvider.ChooseAsync(
                    new AgentSessionOwnerDecisionContext(status, owner.ToString("D")), ct);
            }
            finally
            {
                setWaitingForOwnerDecision?.Invoke(false);
            }
            if (decision == AgentSessionOwnerDecision.ConnectOnOwner)
            {
                transferTransport = true;
                return (
                    openIntent == AgentSessionOpenIntent.Attach
                        ? AgentChatAcquisitionMode.AttachRemote
                        : AgentChatAcquisitionMode.StartOrAttachRemote,
                    transport,
                    agentSessionEntity);
            }

            reportStage?.Invoke("owner-takeover");
            await this.AwaitStageAsync(stageToken => RemoteAgentSessionClient.TakeOverAsync(
                transport, statusRequest, localOwner.ToString(), stageToken), ct, "owner-takeover");
            return (
                AgentChatAcquisitionMode.Local,
                null,
                ReplaceRuntimeOwner(agentSessionEntity, localOwner.ToString(), generation + 1));
        }
        finally
        {
            if (!transferTransport)
                await this.AwaitLoadingCleanupAsync(transport.DisposeAsync().AsTask());
        }
    }

    private static JsonElement ReplaceRuntimeOwner(
        JsonElement entity,
        string owner,
        long generation)
    {
        var values = entity.EnumerateObject().ToDictionary(
            property => property.Name,
            property => (object?)property.Value.Clone(),
            StringComparer.Ordinal);
        values["host-profile-entity-id"] = owner;
        values["owning-profile-entity-id"] = owner;
        values["ownership-generation"] = generation;
        return JsonSerializer.SerializeToElement(values);
    }

    private static string? ReadStringProperty(JsonElement data, string propertyName)
        => data.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

    private static string? ReadOwnerProfileEntityId(JsonElement entityData)
        => ReadStringProperty(entityData, "host-profile-entity-id")
            ?? ReadStringProperty(entityData, "owning-profile-entity-id");

    private static EntityId ReadHostProfileEntityId(JsonElement entityData)
    {
        // Prefer the schema-canonical field; fall back to the legacy alias so sessions persisted
        // before the field name was unified still route to the correct hosting profile.
        foreach (var propertyName in new[] { "host-profile-entity-id", "owning-profile-entity-id" })
        {
            if (entityData.TryGetProperty(propertyName, out var element)
                && element.ValueKind == JsonValueKind.String
                && Guid.TryParse(element.GetString(), out var guid))
            {
                return new EntityId(guid);
            }
        }

        return default;
    }

    private static AgentDefinitionResolver CreateAgentDefinitionResolver(MainWindowViewModel mainWindowViewModel)
        => new(mainWindowViewModel.EntityBroker.EntityRepository.DataAccessLayer);

    /// <summary>
    /// Single GUI session-composition seam (#1429). Builds the session <see cref="AgentViewModel"/> and
    /// ALWAYS wires slash-command handling via <see cref="AgentViewModel.ConfigureSlashCommands"/>. Every
    /// launch path — agent-session, agent-definition, agent-manifest, and profile→definition — materializes
    /// its session view model through here, so no path can produce a session with inert slash commands. The
    /// per-launch inputs (session entity, tab, trusted-executor identity, rename/title/clone callbacks) are
    /// derived from the required parameters, so a new launch path cannot bypass the wiring.
    /// </summary>
    public AgentViewModel ComposeSessionAgentViewModel(ComposeSessionAgentViewModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Tab.ComposeRuntimeReplacement = replacement =>
            Task.Factory.StartNew(
                () => this.ComposeSessionAgentViewModel(options with { AgentChat = replacement }),
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                options.ForegroundScheduler);
        var display = this.runningAgentChatTable.RunningSessions.FirstOrDefault(
            session => session.SessionId.Value == options.AgentChat.Information.AgentSessionId);
        if (display is not null)
            options.Tab.ObserveSessionDisplay(display);
        var agent = BuildAgentViewModel(
            options.MainWindowViewModel,
            options.LoggerFactory,
            options.AgentChat,
            options.AgentSessionEntity.DisplayName,
            options.Tab.Id,
            options.ForegroundScheduler,
            options.AgentChat is RemoteAgentChat
                ? (parent, agentId, ct) => this.AttachRemoteChildAsync(
                    options.MainWindowViewModel, parent, agentId, options.ForegroundScheduler, ct)
                : null,
            options.Tab.State == AgentTabState.Loading ? options.Tab.StartupProgress : null);

        var trustedExecutorIdentifier = ResolveTrustedExecutorIdentifier(options.MainWindowViewModel, options.AgentSessionEntity);

        agent.ConfigureSlashCommands(
            () => new SlashCommandContext
            {
                AgentChat = options.AgentChat,
                AgentSessionEntityId = options.AgentSessionEntity.EntityId.ToString(),
                TrustedExecutorIdentifier = trustedExecutorIdentifier,
                CurrentAutoResume = options.AgentSessionEntity.Data is JsonElement entityDataSnapshot
                    ? AutoResumeService.ReadFromEntityData(entityDataSnapshot)
                    : null,
                UpdateAutoResumeAsync = (newSettings, ct) =>
                    UpdateAutoResumeInEntityAsync(options.MainWindowViewModel, options.AgentSessionEntity, newSettings),
                CurrentParameterValues = ReadStringDictionary(
                    options.AgentSessionEntity.Data is JsonElement d
                    && d.TryGetProperty("parameter-values", out var pv) ? pv : default),
                UpdateParameterValuesAsync = (newValues, ct) =>
                {
                    if (options.AgentChat is AgentChat localAgentChat)
                    {
                        localAgentChat.UpdateParameterValues(newValues);
                    }

                    return UpdateParameterValuesInEntityAsync(options.MainWindowViewModel, options.AgentSessionEntity, newValues);
                },
                RenameSessionAsync = async (newName, ct) =>
                {
                    await options.AgentSessionEntity.SaveDisplayNameAsync(newName);
                    // Publish the canonical rename to the running-agent projection so the popup and
                    // ordinary headers update live even when no viewer tab exists for the session.
                    if (options.Tab.AgentSessionId is { Length: > 0 } renamedSessionId)
                    {
                        this.runningAgentChatTable.ApplyAuthoritativeDisplayName(
                            new AgentSessionId(renamedSessionId),
                            newName);
                    }
                },
                SetTabTitleAsync = (newTitle, ct) =>
                {
                    options.Tab.SetTitleExplicit(newTitle);
                    return Task.CompletedTask;
                },
                ReplaceWithCloneAsync = async ct =>
                {
                    var cloneTab = await this.CreateCloneTabAsync(options.MainWindowViewModel, options.AgentSessionEntity, options.Tab, ct).ConfigureAwait(false);
                    await Dispatcher.UIThread.InvokeAsync(async () => await options.MainWindowViewModel.ReplaceTabAsync(options.Tab, cloneTab));
                },
                OpenCloneInNewTabAsync = async ct =>
                {
                    var cloneTab = await this.CreateCloneTabAsync(options.MainWindowViewModel, options.AgentSessionEntity, options.Tab, ct).ConfigureAwait(false);
                    await Dispatcher.UIThread.InvokeAsync(async () => await options.MainWindowViewModel.OpenTabAsync(cloneTab));
                },
            });

        return agent;
    }

    private static string ResolveTrustedExecutorIdentifier(
        MainWindowViewModel mainWindowViewModel,
        SubscribedEntityViewModel agentSessionEntity)
    {
        var localProfileEntityId = mainWindowViewModel.EntityBroker.EntityRepository.WorkspaceEntitySession.UserComputerProfileEntityId;
        var hostProfileEntityId = agentSessionEntity.Data is JsonElement data ? ReadHostProfileEntityId(data) : default;
        return hostProfileEntityId != default && hostProfileEntityId != localProfileEntityId
            ? hostProfileEntityId.ToString()
            : TrustProfile.LocalClientInstance;
    }

    private async Task<IAgentChat> AttachRemoteChildAsync(
        MainWindowViewModel window, IAgentChat parent, string agentId,
        TaskScheduler foregroundScheduler, CancellationToken ct)
    {
        if (parent is not RemoteAgentChat remote)
            throw new InvalidOperationException("The parent is not a remote session.");
        var descriptor = await remote.OpenSubagentAsync(agentId, ct).ConfigureAwait(false);
        if (descriptor.AgentId != agentId || string.IsNullOrWhiteSpace(descriptor.AgentSessionId)
            || !Guid.TryParse(descriptor.OwningProfileEntityId, out var owner))
            throw new InvalidOperationException("The owner returned an invalid child identity.");
        var registry = this.transportFactoryRegistry
            ?? window.TransportComposition?.TransportFactoryRegistry
            ?? throw new InvalidOperationException("Remote transport is unavailable.");
        using var profile = JsonDocument.Parse(
            $$"""{"type":"user-computer-profile","entity-id":"{{owner:D}}"}""");
        var transport = await registry.ConnectToAsync(profile.RootElement, ct).ConfigureAwait(false);
        var client = new RemoteAgentSessionClient(transport);
        try
        {
            var chat = await RemoteAgentChat.AttachAsync(new RemoteAgentChatAttachOptions
            {
                Client = client,
                ForegroundScheduler = foregroundScheduler,
                OpenRequest = new AgentSessionOpenRequest
                {
                    ProtocolVersion = Phantom.Workspaces.Llm.Remote.AgentSessionProtocol.Version,
                    AgentSessionId = descriptor.AgentSessionId,
                    ExpectedOwningProfileEntityId = descriptor.OwningProfileEntityId,
                    ExpectedOwnershipGeneration = descriptor.OwnershipGeneration,
                    OpenIntent = AgentSessionOpenIntent.Attach,
                    AttachmentToken = Guid.NewGuid().ToString("N"),
                    Capabilities = [],
                },
            }, ct).ConfigureAwait(false);
            if (chat.Information.AgentSessionId != descriptor.AgentSessionId
                || client.LastAppliedCursor?.Epoch != descriptor.RuntimeEpoch)
            {
                await chat.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException("The child runtime changed during attachment.");
            }
            return chat;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static AgentViewModel BuildAgentViewModel(
        MainWindowViewModel mainWindowViewModel,
        ObservableLoggerFactory loggerFactory,
        IAgentChat agentChat,
        string title,
        string agentSessionTabId,
        TaskScheduler foregroundScheduler,
        Func<IAgentChat, string, CancellationToken, Task<IAgentChat>>? remoteChildResolver = null,
        AgentStartupProgress? startupProgress = null)
    {
        // #1122: foregroundScheduler is a required constructor parameter on AgentViewModel so
        // sub-agent restore continuations run on the UI thread. Callers capture the scheduler
        // on the UI thread and thread it through.
        var viewModel = new AgentViewModel(new AgentViewModelOptions
        {
            AgentChat = agentChat,
            DisplayName = title,
            Description = agentChat.Information.Description,
            LoggerFactory = loggerFactory,
            ForegroundScheduler = foregroundScheduler,
            RemoteChildResolver = remoteChildResolver,
            StartupProgress = startupProgress,
        })
        {
            OpenDocumentLinkHandler = async (origin, reference, recorded) =>
            {
                var context = origin as IAgentDocumentContext;
                var destination = AgentDocumentLinkResolver.Resolve(
                    reference,
                    recorded?.WorkingDirectory,
                    origin is AgentChat && recorded is { IsLocalFileSystem: true }
                        && recorded.MachineName == Environment.MachineName
                        && (recorded.OwnerProfileId is null || recorded.OwnerProfileId == context?.DocumentOwnerProfileId));
                var url = destination.IsFile ? destination.AbsoluteUri : reference;
                await mainWindowViewModel.OpenTabAsync(
                    new WebViewModel(url, mainWindowViewModel)
                {
                    Id = $"web-{url}",
                    Title = url,
                },
                insertAfterTabId: agentSessionTabId,
                    workspacePaneId: mainWindowViewModel.FindWorkspacePaneIdForTab(agentSessionTabId));
            },
        };
        viewModel.OpenUrlHandler = reference => _ = viewModel.OpenDocumentLinkAsync(reference);
        return viewModel;
    }

    private async Task<AgentSessionWorkspaceTabViewModel> CreateCloneTabAsync(
        MainWindowViewModel mainWindowViewModel,
        SubscribedEntityViewModel sourceEntity,
        AgentSessionWorkspaceTabViewModel currentTab,
        CancellationToken cancellationToken)
    {
        if (sourceEntity.Data is not JsonElement sourceData)
        {
            throw new InvalidOperationException("Cannot clone an agent session without entity data.");
        }

        var cloneEntityId = new EntityId();
        var cloneName = DisplayNameSuffixHelper.GetNextAvailableName(sourceEntity.DisplayName, [sourceEntity.DisplayName]);
        var cloneData = EntityCloneHelper.RewriteEntityId(sourceData, cloneEntityId);
        var cloneNode = JsonNode.Parse(cloneData.GetRawText())!.AsObject();
        cloneNode["agent-session-id"] = Guid.NewGuid().ToString("D");
        if (cloneNode["display-name"] is not JsonObject displayName)
        {
            displayName = [];
            cloneNode["display-name"] = displayName;
        }
        displayName["default"] = cloneName;

        using var document = JsonDocument.Parse(cloneNode.ToJsonString());
        await mainWindowViewModel.EntityBroker.UpdateAsync(
            new UpdateRequest
            {
                UpdateMetadata = new UpdateMetadata
                {
                    Comment = new Markdown { Text = $"Clone agent session {sourceEntity.DisplayName}." },
                },
                Changes =
                [
                    new EntityChange
                    {
                        EntityId = cloneEntityId,
                        EntityChangeMode = EntityChangeMode.Replace,
                        Data = document.RootElement.Clone(),
                    },
                ],
            });

        cancellationToken.ThrowIfCancellationRequested();

        var cloneEntity = (await mainWindowViewModel.EntityBroker.GetEntitiesAsync([cloneEntityId]))
            .FirstOrDefault()
            ?? throw new InvalidOperationException("Cloned agent session could not be loaded.");
        return await this.TryCreateAgentSessionTabForRestoreAsync(
                new CreateAgentSessionTabForRestoreRequest
                {
                    MainWindowViewModel = mainWindowViewModel,
                    AgentSessionEntity = cloneEntity,
                    TabId = $"{mainWindowViewModel.SelectedWorkspacePane?.Id}-{cloneEntityId}",
                    Title = cloneName,
                    DockRegion = currentTab.DockRegion,
                },
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Cloned agent session tab could not be created.");
    }

    private static async Task UpdateParameterValuesInEntityAsync(
        MainWindowViewModel mainWindowViewModel,
        SubscribedEntityViewModel agentSessionEntity,
        IReadOnlyDictionary<string, string> newValues)
    {
        if (agentSessionEntity.Data is not JsonElement currentData)
        {
            return;
        }

        var mergedJson = MergeParameterValues(currentData, newValues);
        using var mergedDoc = JsonDocument.Parse(mergedJson);
        await mainWindowViewModel.EntityBroker.UpdateAsync(
            new UpdateRequest
            {
                UpdateMetadata = new UpdateMetadata
                {
                    Comment = new Markdown
                    {
                        Text = $"Update parameter-values for {agentSessionEntity.DisplayName}.",
                    },
                },
                Changes =
                [
                    new EntityChange
                    {
                        EntityChangeMode = EntityChangeMode.Replace,
                        Data = mergedDoc.RootElement.Clone(),
                    },
                ],
            });
    }

    private static async Task UpdateAutoResumeInEntityAsync(
        MainWindowViewModel mainWindowViewModel,
        SubscribedEntityViewModel agentSessionEntity,
        AutoResumeSettings? newSettings)
    {
        if (agentSessionEntity.Data is not JsonElement currentData)
        {
            return;
        }

        var node = JsonNode.Parse(currentData.GetRawText())!.AsObject();
        if (newSettings is null)
        {
            node.Remove("auto-resume");
        }
        else
        {
            var autoResumeNode = new JsonObject
            {
                ["trusted-executor"] = newSettings.TrustedExecutor,
            };
            if (newSettings.ResumePrompt is not null)
            {
                autoResumeNode["resume-prompt"] = newSettings.ResumePrompt;
            }

            node["auto-resume"] = autoResumeNode;
        }

        var updated = JsonSerializer.SerializeToElement(node);
        await mainWindowViewModel.EntityBroker.UpdateAsync(
            new UpdateRequest
            {
                UpdateMetadata = new UpdateMetadata
                {
                    Comment = new Markdown
                    {
                        Text = $"Update auto-resume for {agentSessionEntity.DisplayName}.",
                    },
                },
                Changes =
                [
                    new EntityChange
                    {
                        EntityChangeMode = EntityChangeMode.Replace,
                        ConcurrencyTag = agentSessionEntity.ConcurrencyTag,
                        Data = updated,
                    },
                ],
            });
    }

    private static string MergeParameterValues(
        JsonElement entityData,
        IReadOnlyDictionary<string, string> newValues)
    {
        var paramValuesJson = JsonSerializer.Serialize(newValues);
        var writer = new StringBuilder();
        writer.Append('{');
        var first = true;
        var hadParameterValues = false;
        foreach (var prop in entityData.EnumerateObject())
        {
            if (!first)
            {
                writer.Append(',');
            }
            first = false;
            if (prop.Name == "parameter-values")
            {
                hadParameterValues = true;
                writer.Append($"\"parameter-values\":{paramValuesJson}");
            }
            else
            {
                writer.Append($"\"{prop.Name}\":{prop.Value.GetRawText()}");
            }
        }
        if (!hadParameterValues)
        {
            if (!first)
            {
                writer.Append(',');
            }
            writer.Append($"\"parameter-values\":{paramValuesJson}");
        }
        writer.Append('}');
        return writer.ToString();
    }

    private static IReadOnlyDictionary<string, string>? ReadStringDictionary(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                dict[prop.Name] = prop.Value.GetString()!;
            }
        }
        return dict.Count > 0 ? dict : null;
    }

    private static async Task SaveChatInputHelpTextAsync(
        MainWindowViewModel mainWindowViewModel,
        EntityId profileEntityId,
        bool showHelpText)
    {
        var entities = await mainWindowViewModel.EntityBroker.GetEntitiesAsync([profileEntityId]);
        var entity = entities.FirstOrDefault();
        if (entity?.Data is not JsonElement currentData)
        {
            return;
        }

        var node = JsonNode.Parse(currentData.GetRawText())!.AsObject();
        var chatInput = node["chat-input"]?.AsObject() ?? new JsonObject();
        chatInput["show-help-text"] = showHelpText;
        node["chat-input"] = chatInput;
        var updated = JsonSerializer.SerializeToElement(node);

        await mainWindowViewModel.EntityBroker.UpdateAsync(
            new UpdateRequest
            {
                UpdateMetadata = new UpdateMetadata
                {
                    Comment = new Markdown
                    {
                        Text = "chat-input: set show-help-text",
                    },
                },
                Changes =
                [
                    new EntityChange
                    {
                        EntityId = profileEntityId,
                        Data = updated,
                        EntityChangeMode = EntityChangeMode.Replace,
                    },
                ],
            });
    }

}
