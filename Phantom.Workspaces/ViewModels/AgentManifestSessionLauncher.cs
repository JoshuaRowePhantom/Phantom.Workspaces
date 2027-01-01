using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using AgentSchema;
using Phantom.Workspaces.Agent.Gui;
using Phantom.Workspaces.Data;
using Phantom.Workspaces.Gui.Shared.Utilities;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Llm.Core.Manifest;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Secrets;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.Logging;

namespace Phantom.Workspaces.ViewModels;

/// <summary>
/// Shared agent-session launch flow (issue #1461). Extracted from
/// <see cref="AgentManifestLaunchpadViewModel"/> so multiple hosts — the launchpad and the
/// workspace "New Agent" selection tab (<see cref="NewAgentSelectionViewModel"/>) — materialize an
/// agent session identically: create the agent-session entity through
/// <see cref="AgentSessionShortcutContext.CreateAgentSessionEntityAsync"/>, open the
/// <see cref="AgentSessionWorkspaceTabViewModel"/> in the target workspace pane, then construct the
/// <see cref="AgentChat"/> through <see cref="IRunningAgentChatTable"/> so
/// <see cref="AgentServices.RunningAgentChatFactory"/> is injected before construction (the #1180 /
/// #1109 fix). Callers are responsible for collecting parameter values/selections from their hosted
/// <see cref="ManifestParametersViewModel"/> and calling <see cref="ManifestParametersViewModel.CommitLaunch"/>
/// before invoking this helper.
/// </summary>
internal static class AgentManifestSessionLauncher
{
    /// <summary>
    /// Launches <paramref name="agentSourceEntity"/> (a manifest or definition entity) as an agent
    /// session with the supplied parameter values/selections, opening the resulting session tab in
    /// <paramref name="workspacePaneId"/> (or the selected pane when null). Returns the created
    /// agent-session entity, or <see langword="null"/> when the entity could not be created.
    /// </summary>
    public static async Task<SubscribedEntityViewModel?> LaunchAsync(
        ViewModelLifetime lifetime,
        MainWindowViewModel mainWindowViewModel,
        AgentSessionShortcutContext agentSessionShortcutContext,
        OpenAgentSessionShortcutHandler openAgentSessionShortcutHandler,
        SubscribedEntityViewModel agentSourceEntity,
        IReadOnlyDictionary<string, string>? parameterValues,
        IReadOnlyDictionary<string, JsonElement>? parameterSelections,
        string? workspacePaneId = null)
    {
        if (agentSourceEntity.Data is not JsonElement data)
        {
            return null;
        }

        var agentSessionId = Guid.NewGuid().ToString("n");
        JsonElement? sessionExecutor = null;
        JsonElement? executorComponentBindings = null;
        SelectedTrustProfile? selectedTrustProfile = null;
        if (data.TryGetProperty("manifest", out var persistedManifest))
        {
            selectedTrustProfile = await ResolveSelectedTrustProfileAsync(
                mainWindowViewModel,
                parameterSelections);
            var executorResources = ExecutorResource.ParseManifestResources(persistedManifest.GetRawText());
            if (executorResources.Count > 0)
            {
                var bindings = ExecutorBindings.Build(
                    executorResources,
                    parameterSelections ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal),
                    selectedTrustProfile?.Profile);
                sessionExecutor = bindings.SessionExecutor;
                executorComponentBindings = bindings.ToPersistableMap();
            }
        }

        var createdAgentSessionEntity = await agentSessionShortcutContext.CreateAgentSessionEntityAsync(
            mainWindowViewModel,
            agentSourceEntity,
            agentSessionId,
            parameterValues,
            parameterSelections,
            sessionExecutor: sessionExecutor,
            executorComponentBindings: executorComponentBindings,
            trustProfileReference: selectedTrustProfile is null
                ? null
                : JsonSerializer.SerializeToElement(selectedTrustProfile.Reference),
            expectedTrustProfileRevision: selectedTrustProfile?.Revision);

        if (createdAgentSessionEntity is null)
        {
            return null;
        }

        var loadingTab = new AgentSessionWorkspaceTabViewModel
        {
            Id = createdAgentSessionEntity.EntityId.ToString(),
            Title = createdAgentSessionEntity.DisplayName,
            DockRegion = "full",
            Entity = createdAgentSessionEntity,
            NotificationService = mainWindowViewModel.NotificationService,
            AgentSessionId = agentSessionId,
            WorkspacePaneId = workspacePaneId ?? mainWindowViewModel.SelectedWorkspacePane?.Id,
        };
        await mainWindowViewModel.OpenTabAsync(loadingTab, workspacePaneId: workspacePaneId);

        var foregroundScheduler = SynchronizationContextTaskScheduler.FromCurrent();

        if (data.TryGetProperty("manifest", out var manifestElement))
        {
            var manifestJson = manifestElement.GetRawText();
            // AgentChat must be constructed on the UI thread (issue #909); the work is fully
            // async, so running it here keeps the UI responsive without a Task.Run hop.
            // Route through IRunningAgentChatTable → AgentChatFactory.GetOrCreateAsync so
            // AgentChatFactory.WithSelfAsFactory injects itself as RunningAgentChatFactory on
            // AgentServices (fix for #1180 / the #1109 guard).
            lifetime.Run(ct => InitializeSessionTabAsync(
                openAgentSessionShortcutHandler,
                mainWindowViewModel,
                async (deadlineToken, reportStage) =>
                {
                    reportStage("service-initialization");
                    var loggerFactory = new ObservableLoggerFactory();
                    var agentServices = await openAgentSessionShortcutHandler.AwaitLoadingStageAsync(
                        _ => agentSessionShortcutContext.CreateAgentServicesAsync(
                            mainWindowViewModel,
                            new SessionTeeLoggerFactory(mainWindowViewModel.ApplicationServices.LoggerFactory, loggerFactory)),
                        deadlineToken, "service-initialization");
                    var agentManifest = AgentManifestLoader.LoadManifestFromJson(manifestJson);
                    // Populate the manifest's stable identity from the source entity so the
                    // ManifestIdentity consent scope works for real manifest entities (issue #1401).
                    agentManifest.Metadata ??= new Dictionary<string, object>();
                    if (!agentManifest.Metadata.ContainsKey(AgentManifestSecretUseMemoryFactory.EntityIdMetadataKey))
                    {
                        agentManifest.Metadata[AgentManifestSecretUseMemoryFactory.EntityIdMetadataKey] =
                            agentSourceEntity.EntityId.ToString();
                    }
                    var persistedEntity = createdAgentSessionEntity.Data is JsonElement value
                        ? value
                        : throw new InvalidOperationException("The created agent session has no persisted data.");
                    var acquisition = await openAgentSessionShortcutHandler.OpenPersistedSessionAsync(
                        mainWindowViewModel,
                        persistedEntity,
                        AgentSessionOpenIntent.StartOrAttach,
                        deadlineToken, reportStage);
                    loadingTab.SetRemoteProfileDisplayName(acquisition.RemoteProfileDisplayName);
                    reportStage("remote-flight-chat-acquisition");
                    var lease = await openAgentSessionShortcutHandler.AwaitLoadingStageAsync(
                        stageToken => openAgentSessionShortcutHandler.RunningAgentChatTable.AcquireAsync(
                        new AcquireAgentChatRequest
                        {
                            UseBoundedDisplayHistory = true,
                            ObserveInitializingChat = chat =>
                            {
                                if (!deadlineToken.IsCancellationRequested)
                                    loadingTab.StartupProgress.Observe(chat);
                            },
                            ProgressCancellation = loadingTab.StartupCancellation,
                            CancelStartup = openAgentSessionShortcutHandler.CreateStartupCancellationAction(mainWindowViewModel, loadingTab),
                            AgentSessionId = new AgentSessionId(agentSessionId),
                            AgentSessionEntity = acquisition.Entity,
                            AgentManifest = agentManifest,
                            Parameters = parameterValues,
                            AgentServices = agentServices,
                            ToolResourceFactory = agentServices.ToolResourceFactory,
                            ForegroundScheduler = foregroundScheduler,
                            EntityName = createdAgentSessionEntity.DisplayName,
                            EntityId = createdAgentSessionEntity.EntityId.ToString(),
                            WorkspaceId = loadingTab.WorkspacePaneId,
                            AcquisitionMode = acquisition.Mode,
                            OwningProfileTransport = acquisition.Transport,
                        }, stageToken), deadlineToken, "remote-flight-chat-acquisition",
                        late => late.DisposeAsync().AsTask(), reportStage);
                    openAgentSessionShortcutHandler.RegisterSessionLogger(
                        lease.AgentChat.Information.AgentSessionId, loggerFactory);
                    return (lease, loggerFactory);
                }, createdAgentSessionEntity, loadingTab, foregroundScheduler, ct));
        }
        else if (data.TryGetProperty("definition", out var definitionElement))
        {
            var definitionJson = definitionElement.GetRawText();
            lifetime.Run(ct => InitializeSessionTabAsync(
                openAgentSessionShortcutHandler,
                mainWindowViewModel,
                async (deadlineToken, reportStage) =>
                {
                    reportStage("service-initialization");
                    var loggerFactory = new ObservableLoggerFactory();
                    var agentServices = await openAgentSessionShortcutHandler.AwaitLoadingStageAsync(
                        _ => agentSessionShortcutContext.CreateAgentServicesAsync(
                            mainWindowViewModel,
                            new SessionTeeLoggerFactory(mainWindowViewModel.ApplicationServices.LoggerFactory, loggerFactory)),
                        deadlineToken, "service-initialization");
                    var agentDefinition = PhantomAgentSchema.AgentDefinitionFromJson(definitionJson);
                    var persistedEntity = createdAgentSessionEntity.Data is JsonElement value
                        ? value
                        : throw new InvalidOperationException("The created agent session has no persisted data.");
                    var acquisition = await openAgentSessionShortcutHandler.OpenPersistedSessionAsync(
                        mainWindowViewModel,
                        persistedEntity,
                        AgentSessionOpenIntent.StartOrAttach,
                        deadlineToken, reportStage);
                    loadingTab.SetRemoteProfileDisplayName(acquisition.RemoteProfileDisplayName);
                    reportStage("remote-flight-chat-acquisition");
                    var lease = await openAgentSessionShortcutHandler.AwaitLoadingStageAsync(
                        stageToken => openAgentSessionShortcutHandler.RunningAgentChatTable.AcquireAsync(
                        new AcquireAgentChatRequest
                        {
                            UseBoundedDisplayHistory = true,
                            ObserveInitializingChat = chat =>
                            {
                                if (!deadlineToken.IsCancellationRequested)
                                    loadingTab.StartupProgress.Observe(chat);
                            },
                            ProgressCancellation = loadingTab.StartupCancellation,
                            CancelStartup = openAgentSessionShortcutHandler.CreateStartupCancellationAction(mainWindowViewModel, loadingTab),
                            AgentSessionId = new AgentSessionId(agentSessionId),
                            AgentSessionEntity = acquisition.Entity,
                            AgentDefinition = agentDefinition,
                            AgentServices = agentServices,
                            ToolResourceFactory = agentServices.ToolResourceFactory,
                            ForegroundScheduler = foregroundScheduler,
                            EntityName = createdAgentSessionEntity.DisplayName,
                            EntityId = createdAgentSessionEntity.EntityId.ToString(),
                            WorkspaceId = loadingTab.WorkspacePaneId,
                            AcquisitionMode = acquisition.Mode,
                            OwningProfileTransport = acquisition.Transport,
                        }, stageToken), deadlineToken, "remote-flight-chat-acquisition",
                        late => late.DisposeAsync().AsTask(), reportStage);
                    openAgentSessionShortcutHandler.RegisterSessionLogger(
                        lease.AgentChat.Information.AgentSessionId, loggerFactory);
                    return (lease, loggerFactory);
                }, createdAgentSessionEntity, loadingTab, foregroundScheduler, ct));
        }

        return createdAgentSessionEntity;
    }

    private static async Task<SelectedTrustProfile?> ResolveSelectedTrustProfileAsync(
        MainWindowViewModel mainWindowViewModel,
        IReadOnlyDictionary<string, JsonElement>? parameterSelections)
    {
        if (parameterSelections is null)
        {
            return null;
        }

        foreach (var selection in parameterSelections.Values)
        {
            if (ExecutorParameterSelection.TryGetTrustProfile(selection, out var profileName)
                && !string.IsNullOrWhiteSpace(profileName))
            {
                var resolver = new DataAccessLayerTrustProfileResolver(
                    mainWindowViewModel.EntityBroker.EntityRepository.DataAccessLayer);
                var resolved = await resolver.ResolveVersionedAsync(profileName);
                return new SelectedTrustProfile(
                    resolved.Profile,
                    profileName,
                    resolved.Revision
                        ?? throw new InvalidOperationException(
                            $"Trust profile '{profileName}' has no persisted revision."));
            }
        }

        return null;
    }

    private sealed record SelectedTrustProfile(
        Phantom.Workspaces.Llm.Trust.TrustProfile Profile,
        string Reference,
        string Revision);

    internal static async Task InitializeSessionTabAsync(
        OpenAgentSessionShortcutHandler openAgentSessionShortcutHandler,
        MainWindowViewModel mainWindowViewModel,
        Func<CancellationToken, Action<string>, Task<(RunningAgentChatLease Lease, ObservableLoggerFactory LoggerFactory)>> createChatAsync,
        SubscribedEntityViewModel createdAgentSessionEntity,
        AgentSessionWorkspaceTabViewModel loadingTab,
        TaskScheduler foregroundScheduler,
        CancellationToken lifetimeToken,
        TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, loadingTab.StartupCancellation);
        using var scope = Phantom.Workspaces.Transport.SessionAttachDiagnosticScope.Begin();
        var attempt = Phantom.Workspaces.Transport.SessionAttachDiagnosticScope.CurrentAttempt!;
        var sessionEntityId = createdAgentSessionEntity.EntityId.ToString();
        var agentSessionId = loadingTab.AgentSessionId
            ?? (createdAgentSessionEntity.Data is JsonElement data
                ? ReadStringProperty(data, "agent-session-id")
                : null)
            ?? "unknown";
        var ownerProfileEntityId = createdAgentSessionEntity.Data is JsonElement ownerData
            ? ReadOwnerProfileEntityId(ownerData) ?? "unknown"
            : "unknown";
        var started = clock.GetTimestamp();
        var stage = "service-initialization";
        var logger = mainWindowViewModel.ApplicationServices.LoggerFactory
            .CreateLogger(typeof(AgentManifestSessionLauncher).FullName!);
        void ReportStage(string value)
        {
            stage = value;
            loadingTab.StartupProgress.Report(loadingTab.Title, value);
            logger.LogInformation(
                "Session loading; attempt {Attempt}; stage {Stage}; elapsed-ms {ElapsedMs}; outcome started. "
                + "session-entity-id {SessionEntityId}; agent-session-id {AgentSessionId}; owner-profile-entity-id {OwnerProfileEntityId}.",
                attempt,
                stage,
                clock.GetElapsedTime(started).TotalMilliseconds,
                sessionEntityId,
                agentSessionId,
                ownerProfileEntityId);
        }
        RunningAgentChatLease? lease = null;
        var transferred = false;
        try
        {
            var createTask = createChatAsync(deadline.Token, ReportStage);
            (RunningAgentChatLease createdLease, ObservableLoggerFactory loggerFactory) created;
            try
            {
                created = await createTask.WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                _ = DisposeLateLeaseAsync(createTask, logger);
                throw;
            }
            var (createdLease, loggerFactory) = created;
            lease = createdLease;
            deadline.Token.ThrowIfCancellationRequested();
            ReportStage("ready-publication");
            // #1429: materialize through the single composition seam so slash commands are always wired.
            var agent = openAgentSessionShortcutHandler.ComposeSessionAgentViewModel(
                new ComposeSessionAgentViewModelOptions
                {
                    MainWindowViewModel = mainWindowViewModel,
                    LoggerFactory = loggerFactory,
                    AgentChat = lease.AgentChat,
                    AgentSessionEntity = createdAgentSessionEntity,
                    Tab = loadingTab,
                    ForegroundScheduler = foregroundScheduler,
                });
            deadline.Token.ThrowIfCancellationRequested();
            loadingTab.SetLease(lease);
            loadingTab.SetReady(agent, loggerFactory);
            transferred = true;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            logger.LogInformation(
                "Session loading; attempt {Attempt}; stage {Stage}; elapsed-ms {ElapsedMs}; outcome cancelled. "
                + "session-entity-id {SessionEntityId}; agent-session-id {AgentSessionId}; owner-profile-entity-id {OwnerProfileEntityId}.",
                attempt,
                stage,
                clock.GetElapsedTime(started).TotalMilliseconds,
                sessionEntityId,
                agentSessionId,
                ownerProfileEntityId);
        }
        catch (TimeoutException error)
        {
            logger.LogWarning(error,
                "Session loading; attempt {Attempt}; stage {Stage}; elapsed-ms {ElapsedMs}; reason stage-timeout. "
                + "session-entity-id {SessionEntityId}; agent-session-id {AgentSessionId}; owner-profile-entity-id {OwnerProfileEntityId}.",
                attempt,
                stage,
                clock.GetElapsedTime(started).TotalMilliseconds,
                sessionEntityId,
                agentSessionId,
                ownerProfileEntityId);
            if (loadingTab.State == AgentTabState.Loading)
                loadingTab.SetFailed($"Session loading timed out at {stage}. Check remote reachability and retry opening the session.");
        }
        catch (Exception error)
        {
            var diagnosticId = error is RemoteAgentSessionException remote
                ? remote.CorrelationId.ToString("D")
                : "none";
            var reason = error is RemoteAgentStatusException status ? status.ReasonCode : "session-load-failure";
            var snapshot = SessionLoadingDiagnostics.CaptureOperationalSnapshot(
                stage, attempt, sessionEntityId, agentSessionId, ownerProfileEntityId,
                clock.GetElapsedTime(started).TotalMilliseconds,
                createdAgentSessionEntity.Data, diagnosticId, reason);
            logger.LogWarning(error,
                "Session loading; attempt {Attempt}; stage {Stage}; elapsed-ms {ElapsedMs}; reason {Reason}. "
                + "session-entity-id {SessionEntityId}; agent-session-id {AgentSessionId}; owner-profile-entity-id {OwnerProfileEntityId}; diagnostic-id {DiagnosticId}; "
                + "operational-snapshot {Snapshot}.",
                attempt,
                stage,
                clock.GetElapsedTime(started).TotalMilliseconds,
                reason,
                sessionEntityId,
                agentSessionId,
                ownerProfileEntityId,
                diagnosticId,
                snapshot);
            if (loadingTab.State == AgentTabState.Loading)
            {
                var diagnosticSuffix = error is RemoteAgentSessionException remoteSession
                    ? $" Diagnostic id: {remoteSession.CorrelationId:D}."
                    : string.Empty;
                loadingTab.SetFailed($"Session loading failed at {stage}. Check remote reachability and retry opening the session.{diagnosticSuffix}");
            }
        }
        finally
        {
            if (!transferred && lease is not null)
                await openAgentSessionShortcutHandler.AwaitLoadingCleanupAsync(lease.DisposeAsync().AsTask(), logger);
        }
    }

    private static string? ReadStringProperty(JsonElement data, string propertyName)
        => data.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

    private static string? ReadOwnerProfileEntityId(JsonElement entityData)
        => ReadStringProperty(entityData, "host-profile-entity-id")
            ?? ReadStringProperty(entityData, "owning-profile-entity-id");

    private static async Task DisposeLateLeaseAsync(
        Task<(RunningAgentChatLease Lease, ObservableLoggerFactory LoggerFactory)> task,
        ILogger logger)
    {
        try
        {
            var (lease, loggerFactory) = await task.ConfigureAwait(false);
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                loggerFactory.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (TimeoutException)
        {
        }
        catch (Exception)
        {
            logger.LogWarning("Session loading; stage late-acquisition-cleanup; outcome failed.");
        }
    }
}
