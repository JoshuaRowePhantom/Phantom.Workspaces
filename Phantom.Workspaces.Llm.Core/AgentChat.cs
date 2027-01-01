using AgentSchema;
using System.Collections;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using MongoDB.Bson;
using OllamaSharp;
using OpenAI;
using Phantom.Workspaces.Llm.Echo;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.SlashCommands;
using System.ClientModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Phantom.Workspaces.Llm;

/// <summary>
/// Core session model for an agent conversation.
/// Owns the <see cref="AgentInputQueueManager"/> and drives the processing loop.
/// Exposes observable collections and events that consumers (e.g. ViewModels, CLI) can
/// subscribe to and marshal onto their own thread as needed.
/// Events and collection mutations run on the processing loop scheduler: this is
/// the current synchronization context if one is present when the chat is created,
/// otherwise a dedicated exclusive scheduler that serializes foreground work so the
/// running-item collections are never mutated concurrently off the UI thread.
/// </summary>
public sealed class AgentChat : IAgentChat, IAgentDocumentContext, IAgentChatRunningItemsSnapshotProvider, IAgentChatSubagentsSnapshotProvider, ISubAgentChatRegistry, IRunningSubAgent, ISubAgentTable
{
    public bool TrySealIdleForViewerClose()
        => this.TryCommitIdleViewerRelease(seal: true, () => { });

    internal bool TryCommitIdleViewerRelease(bool seal, Action commit)
    {
        var locked = new List<AgentChat>();
        try
        {
            Capture(this);
            if (locked.Any(chat => chat.queueManager.HasDequeuedWork || AgentChatActivity.HasPendingWork(chat)))
                return false;
            if (seal)
                foreach (var chat in locked)
                    chat.queueManager.TrySealIdle(() => false);
            commit();
            return true;
        }
        finally
        {
            for (var index = locked.Count - 1; index >= 0; index--)
                Monitor.Exit(locked[index].queueManager.SyncRoot);
        }

        void Capture(AgentChat chat)
        {
            if (locked.Contains(chat))
                return;
            Monitor.Enter(chat.queueManager.SyncRoot);
            locked.Add(chat);
            AgentChat[] children;
            lock (chat.subAgentsLock)
                children = chat.subAgentMap.Values.Select(value => value.Chat)
                    .Concat(chat.subAgentTableMap.Values.Select(value => value.AgentChat).OfType<AgentChat>())
                    .Distinct().ToArray();
            foreach (var child in children)
                Capture(child);
        }
    }
    internal static TimeSpan DisposeDrainTimeout { get; } = TimeSpan.FromSeconds(2);

    internal const string SecondaryProviderCleanupExceptionDataKey =
        "Phantom.Workspaces.Llm.SecondaryProviderCleanupException";

    private const string GitHubModelsInferenceEndpoint = "https://models.github.ai/inference";
    private const string RunningPartAssistantReasoning = "assistant-reasoning";
    private const string RunningPartAssistantText = "assistant-text";

    private readonly object sessionLock = new();
    private readonly InternalCreateAgentChatRequest request;
    private readonly IAgentPersistenceStore persistenceStore;
    private readonly TimeProvider timeProvider;
    private readonly TimeProvider disposalTimeProvider;
    private readonly ILogger logger;
    private AgentChatSession? session;
    private AgentDefinition? agentDefinition;
    private IChatClient? client;
    private IModelSlashCommandClient? modelClient;
    private AgentFrameworkChatHistoryProvider? chatHistoryProvider;
    private IncrementalPersistenceChatHistoryProvider? persistenceProvider;
    private ChatClientAgent? chatClientAgent;
    private ChatClientAgentOptions? chatOptions;

#pragma warning disable MAAI001
    /// <summary>
    /// Test hook: exposes the resolved <c>UseProvidedChatClientAsIs</c> flag from the
    /// underlying <see cref="ChatClientAgentOptions"/> so tests can verify that hosted
    /// sub-agent pipelines do not have <c>FunctionInvokingChatClient</c> wrapped around
    /// them (bug #1174).
    /// </summary>
    internal bool? UseProvidedChatClientAsIs => this.chatOptions?.UseProvidedChatClientAsIs;
#pragma warning restore MAAI001

    private IReadOnlyList<RuntimeContextProviderRegistration> runtimeContextProviderRegistrations = [];
    private readonly AgentInputQueueManager queueManager;
    private readonly AgentChatQueueManager chatQueueManager;
    private readonly LocalAgentInputQueuesAdapter commonInputQueues;
    private readonly ObservableCollection<AgentChatModal> modals = [];
    // #1485: pending RespondToModalAsync completions keyed by modal id. Completed by
    // PublishModalDismiss (owner-side dismiss delta). Access on the foreground scheduler.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource> pendingModalDismissals = new();
    // #1485: last observed response per modal id (owner-side hook for tests). Only meaningful
    // between the RespondToModalAsync call and the corresponding PublishModalDismiss.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, JsonElement> lastModalResponses = new();
    internal event EventHandler? ModalResponseAttempted;
    private AgentChatHistoryService? historyService;
    private readonly AgentChatHistoryCollection history = new();
    private readonly TaskCompletionSource historyPopulated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AgentChatRunningItemCollection runningItems = new();
    private readonly AgentRunningItems runningItemOperations;
    // #1430: standalone "gathering credentials"/"waiting for sign-in" running items, keyed by MCP
    // server name, plus the set of servers whose load has finished so a late status report cannot
    // resurrect an already-removed item. All access is serialized on the foreground scheduler.
    private readonly Dictionary<string, AgentChatRunningItem> credentialRunningItems = new(StringComparer.Ordinal);
    private readonly HashSet<string> completedCredentialServers = new(StringComparer.Ordinal);
    private readonly ObservableCollection<AgentChatPendingApprovalItem> pendingApprovalItems = [];
    private readonly List<IAsyncDisposable> ownedResources;
    private readonly object ownedResourcesLock = new();
    private readonly object toolsLock = new();
    private readonly Dictionary<string, ToolStateNode> toolIndex = new(StringComparer.Ordinal);
    private readonly List<ToolStateNode> toolRoots = [];
    private readonly SemaphoreSlim toolMutationLock = new(1, 1);
    private readonly CancellationTokenSource cts = new();
    private Task? creationTask;
    private Task creationDriver = Task.CompletedTask;
    private readonly object initializationCheckpointGate = new();
    private readonly List<InitializationCheckpoint> initializationCheckpoints = [];
    private readonly System.Diagnostics.Stopwatch initializationClock = new();
    private string initializationStage = "client-setup";
    private TimeSpan initializationStageStarted;
    internal sealed record InitializationCheckpoint(string Stage, TimeSpan Started, TimeSpan Duration,
        int HistoryCount, bool Completed, string? FailureType, string? FailureStack, bool CancellationRequested);
    internal InitializationCheckpoint[] InitializationCheckpoints
    {
        get { lock (this.initializationCheckpointGate) return this.initializationCheckpoints.ToArray(); }
    }
    private void AdvanceInitializationStage(string stage)
    {
        InitializationCheckpoint? completed = null;
        lock (this.initializationCheckpointGate)
        {
            if (this.initializationClock.IsRunning)
                completed = this.RecordInitializationCheckpoint(null);
            else
                this.initializationClock.Start();
            this.initializationStage = stage;
            this.initializationStageStarted = this.initializationClock.Elapsed;
        }
        if (completed is not null)
            this.LogInitializationCheckpoint(completed);
        this.LogInitializationStage(stage, "started", TimeSpan.Zero);
    }
    private InitializationCheckpoint RecordInitializationCheckpoint(Exception? failure)
    {
        var checkpoint = new InitializationCheckpoint(this.initializationStage, this.initializationStageStarted,
            this.initializationClock.Elapsed - this.initializationStageStarted, this.History.Count,
            failure is null, failure?.GetType().FullName, failure?.StackTrace,
            failure is OperationCanceledException cancellation && cancellation.CancellationToken.IsCancellationRequested);
        this.initializationCheckpoints.Add(checkpoint);
        return checkpoint;
    }
    private void LogInitializationCheckpoint(InitializationCheckpoint checkpoint)
        => this.LogInitializationStage(checkpoint.Stage,
            checkpoint.Completed ? "completed" : checkpoint.CancellationRequested ? "cancelled" : "failed",
            checkpoint.Duration);
    private void LogInitializationStage(string stage, string outcome, TimeSpan duration)
    {
        try
        {
            this.logger.LogInformation("Agent initialization stage {Stage}; outcome {Outcome}; elapsedMs {ElapsedMs}",
                stage, outcome, duration.TotalMilliseconds);
        }
        catch (Exception) { } // A diagnostic sink cannot prevent creation or failed-construction cleanup.
    }
    private readonly SlashCommandRegistry outerSlashCommands = new();
    private readonly ReplaceableSlashCommandHandlerRegistry replaceableCommands = new();
    private Task processTask = Task.CompletedTask;
    private readonly object notePublicationGate = new();
    private Task notePublicationTail = Task.CompletedTask;
    private readonly List<Exception> notePublicationFailures = [];
    // #1430: tracks background MCP/toolset initialization started (but no longer awaited) by
    // InitializeAsync, so consumers can observe completion/failure without gating view rendering
    // on it. Assigned once during initialization; Task.CompletedTask when the agent has no tools.
    private Task initialization = Task.CompletedTask;
    private readonly TaskCompletionSource requiredToolsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task requiredToolInitialization = Task.CompletedTask;
    private readonly Dictionary<string, Task> mcpInitializationTasks = new(StringComparer.Ordinal);
    private string agentSessionId = Guid.NewGuid().ToString("n");
    private AgentInformation information;
    private Usage usage;

    private bool isBusy;
    private bool processingStarted;
    private readonly object processingStateLock = new();
    private CancellationTokenSource? activeRunCancellation;
    private TaskCompletionSource? activeTurnCompletion;
    private int disposeStarted;
    private int disposalCompleted;
    internal bool IsTerminal => Volatile.Read(ref this.disposalCompleted) != 0;

    // Sub-agent registry
    private readonly Dictionary<string, (AgentChat Chat, SubAgentChatClient Client)> subAgentMap =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> parentToolCallIdToAgentId = new(StringComparer.Ordinal);
    private readonly object subAgentsLock = new();
    private readonly object subAgentItemsLock = new();
    private readonly ObservableCollection<IRunningSubAgent> subAgentItems = [];
    private readonly Dictionary<string, SubAgent> subAgentTableMap = new(StringComparer.Ordinal);
    private SubAgentChatClient? subAgentChatClientSource;
    private CopilotSdkChatClient? copilotSdkClient;
    private string agentId = string.Empty;
    private AgentChat? parentAgent;
    private bool acceptsUserInput = true;
    private DateTime lastUpdatedAt;
    private AgentChatCompletionState? completionStateOverride;
    private long lifecycleProjectionVersion;
    private string? subAgentLifecycleState;
    private readonly object lifecyclePersistenceGate = new();
    private Task lifecyclePersistence = Task.CompletedTask;

    // Steering messages injected mid-run (via ToolResultSteeringMiddleware or CopilotSdkChatClient)
    // are injected into the active PartialResponseConflator so they appear at the tool-result
    // boundary where they were sent to the agent, not before or after the full turn.
    // When no run is active, steering adds directly to History.
    // Guarded by steeringLock because the Copilot path fires SteeringMessageForwarded from
    // the UI thread while the processing loop runs on its own task.
    private PartialResponseConflator? activeConflator;
    private readonly object steeringLock = new();

    // Serializes foreground work when the chat is created without a synchronization context (for
    // example in tests or non-GUI hosts). In production the captured UI synchronization context
    // already runs foreground work one-at-a-time; this provides the same single-threaded guarantee
    // off the UI thread so the running-item collections are never mutated concurrently.
    private readonly ConcurrentExclusiveSchedulerPair foregroundSchedulerPair = new();

    // Captured at construction (on the creating thread, e.g. the UI thread) so the processing loop
    // runs on the foreground synchronization context. Capturing later (once the loop starts) is
    // unreliable because framework awaits on the initialization path drop the context. When no
    // synchronization context is present, the exclusive scheduler above serializes foreground work
    // so the process loop and the partial-response conflator never mutate the running-item
    // collections from two threads at once.
    private readonly TaskScheduler foregroundScheduler;

    // Test-only accessor for verifying foreground-scheduler flow through sub-agent creation
    // paths (issue #913).
    internal TaskScheduler ForegroundSchedulerForTesting => this.foregroundScheduler;

    public ILoggerFactory? SessionLoggerFactory => this.request.AgentServices?.LoggerFactory;

    // Creation-failure tests inspect these exact owner tasks instead of relying on the
    // process-global UnobservedTaskException event and finalizer timing.
    internal Task CreationDriverForTesting => this.creationDriver;
    internal Task ResourceCleanupCompletion => this.disposalFinished.Task;
    internal Task ProcessTaskForTesting => this.processTask;

    internal AgentChat(InternalCreateAgentChatRequest request)
    {
       VerifyOnForegroundContext(request.ForegroundScheduler);
       if (request.ConfiguredStore is IAgentDisplayHistoryPrefixStore prefixStore)
           this.PresentationSource = new(prefixStore, this.History);
       this.persistenceStore = request.ConfiguredStore;
       AgentChatDisplayHistorySource? displaySource = null;
       if (request.ConfiguredStore is IAgentDisplayHistoryStore and IAgentDisplayHistoryWriter)
       {
           var displayPublisher = AgentDisplayHistoryPublisher.For(request.ConfiguredStore);
           this.persistenceStore = displayPublisher;
           this.displayHistorySource = displaySource = new(displayPublisher, this.displaySession.Task);
       }
       this.request = request;
       this.timeProvider = request.TimeProvider;
        this.disposalTimeProvider = request.DisposalTimeProvider;
        this.logger = request.AgentServices?.LoggerFactory?.CreateLogger<AgentChat>()
            ?? (ILogger)NullLogger<AgentChat>.Instance;
        this.lastUpdatedAt = this.timeProvider.GetUtcNow().UtcDateTime;
        this.foregroundScheduler = request.ForegroundScheduler
            ?? (SynchronizationContext.Current is not null
                ? TaskScheduler.FromCurrentSynchronizationContext()
                : this.foregroundSchedulerPair.ExclusiveScheduler);
        this.queueManager = new AgentInputQueueManager(request.RuntimeQueueCheckpoint);
        this.chatQueueManager = new AgentChatQueueManager(this.queueManager);
        this.commonInputQueues = new LocalAgentInputQueuesAdapter(
            this.queueManager,
            this.chatQueueManager.DefaultInputQueue.Queue,
            this.foregroundScheduler);
        this.runningItemOperations = new AgentRunningItems(this.runningItems);
        this.ownedResources = request.OwnedResources?.ToList() ?? [];
        if (displaySource is not null) this.ownedResources.Insert(0, displaySource);
        if (this.PresentationSource is { } presentationSource) this.ownedResources.Insert(0, presentationSource);
        this.PendingApprovalItems = new ReadOnlyObservableCollection<AgentChatPendingApprovalItem>(this.pendingApprovalItems);
        this.SubAgents = new ReadOnlyObservableCollection<IRunningSubAgent>(this.subAgentItems);
        this.Modals = new ReadOnlyObservableCollection<AgentChatModal>(this.modals);
        this.information = default;
        this.outerSlashCommands.Register(this.replaceableCommands);
        this.outerSlashCommands.Register(new HelpSlashCommandHandler(this.outerSlashCommands));
    }

    // Enforces the foreground-context affinity invariant (issue #909): AgentChat construction and
    // initialization must happen on the foreground context, never on a background thread that
    // merely holds a reference to the foreground scheduler. The invariant is only verifiable for
    // SynchronizationContextTaskScheduler, which exposes its context; plain schedulers (e.g.
    // TaskScheduler.Default in headless hosts such as the CLI and tests) carry no thread affinity
    // to verify. When no scheduler is provided, the foreground context is captured from the
    // current thread and is therefore consistent by construction. Verification fails fast rather
    // than marshalling, so caller bugs surface immediately instead of silently binding downstream
    // UI machinery to the wrong thread (issue #908).
    private static void VerifyOnForegroundContext(TaskScheduler? foregroundScheduler)
    {
        if (foregroundScheduler is SynchronizationContextTaskScheduler contextScheduler
            && !contextScheduler.IsOnSynchronizationContext
            && TaskScheduler.Current != contextScheduler)
        {
            throw new InvalidOperationException(
                "AgentChat must be constructed and initialized on its foreground context (the UI thread in GUI hosts). "
                + "The provided ForegroundScheduler's SynchronizationContext is not current on this thread. "
                + "Invoke creation on the foreground context instead of a background thread (issue #909).");
        }
    }

    internal static Task<AgentChat> CreateAsync(InternalCreateAgentChatRequest request)
        => CreateAsync(request, onConstructed: null);

    // The onConstructed hook runs on the construction (foreground) context after the chat is
    // constructed but before InitializeAsync, so callers (tests) can observe running-item
    // mutations that occur during initialization (issue #1068).
    internal static Task<AgentChat> CreateAsync(
        InternalCreateAgentChatRequest request,
        Action<AgentChat>? onConstructed)
    {
        AgentChat chat;
        try
        {
            chat = new AgentChat(request);
        }
        catch (Exception exception)
        {
            var failedConstruction = new TaskCompletionSource<AgentChat>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            if (exception is OperationCanceledException cancellation)
            {
                failedConstruction.TrySetCanceled(cancellation.CancellationToken);
            }
            else
            {
                failedConstruction.TrySetException(exception);
            }
            return failedConstruction.Task;
        }

        var creation = new TaskCompletionSource<AgentChat>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        chat.creationTask = creation.Task;
        chat.creationDriver = CompleteCreationAsync(chat, creation, onConstructed);
        return creation.Task;
    }

    private static async Task CompleteCreationAsync(
        AgentChat chat,
        TaskCompletionSource<AgentChat> creation,
        Action<AgentChat>? onConstructed)
    {
        Exception failure;
        try
        {
            chat.AdvanceInitializationStage("client-setup");
            onConstructed?.Invoke(chat);
            AgentChatAcquisitionProgress.OnConstructed(chat, chat.request.AgentSessionId);
            await chat.InitializeAsync();
            chat.AdvanceInitializationStage("ready");
            creation.TrySetResult(chat);
            return;
        }
        catch (Exception exception)
        {
            failure = exception;
            InitializationCheckpoint checkpoint;
            lock (chat.initializationCheckpointGate)
                checkpoint = chat.RecordInitializationCheckpoint(exception);
            chat.LogInitializationCheckpoint(checkpoint);
        }

        chat.displaySession.TrySetResult((null, failure));
        var cancellationToken = failure is OperationCanceledException cancellation
            ? chat.ResolveCreationCancellationToken(cancellation)
            : default;
        chat.historyPopulated.TrySetCanceled(cancellationToken);

        Exception? cleanupFailure = null;
        // A competing disposer awaits creation, so only the winning owner can await cleanup here.
        if (Interlocked.Exchange(ref chat.disposeStarted, 1) == 0)
        {
            try
            {
                await chat.CompleteDisposalAsync(awaitCreation: false, markTerminal: false);
            }
            catch (Exception exception)
            {
                cleanupFailure = exception;
            }
        }

        if (cleanupFailure is not null)
        {
            if (failure is OperationCanceledException originalCancellation &&
                originalCancellation.CancellationToken != cancellationToken)
            {
                failure = new OperationCanceledException(
                    originalCancellation.Message,
                    originalCancellation,
                    cancellationToken);
            }
            creation.TrySetException(new AggregateException(failure, cleanupFailure));
        }
        else if (failure is OperationCanceledException)
        {
            creation.TrySetCanceled(cancellationToken);
        }
        else
        {
            creation.TrySetException(failure);
        }
    }

    private CancellationToken ResolveCreationCancellationToken(
        OperationCanceledException cancellation)
    {
        if (this.request.CancellationToken.IsCancellationRequested)
        {
            return this.request.CancellationToken;
        }
        if (this.cts.IsCancellationRequested)
        {
            return this.cts.Token;
        }
        return cancellation.CancellationToken;
    }

    private async Task InitializeAsync()
    {
       using var initializationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
           this.request.CancellationToken,
           this.cts.Token);
       var initializationToken = initializationCancellation.Token;

       PersistedAgent? restoredAgent = null;
       if (!string.IsNullOrWhiteSpace(this.request.AgentSessionId))
       {
           restoredAgent = await this.request.ConfiguredStore.RestoreAsync(
               new RestoreRequest
               {
                   AgentSessionId = this.request.AgentSessionId,
               },
               initializationToken);
       }

       var restoredAgentDefinitionJson = restoredAgent.HasValue ? restoredAgent.Value.AgentDefinitionJson : null;
       var restoredAgentSessionJson = restoredAgent.HasValue ? restoredAgent.Value.AgentSessionJson : null;

       // #1140: Seed the in-memory last-activity timestamp from the persisted UpdatedUtc so
       // restored (already-completed) sub-agent cards show the true "N days ago" time rather
       // than the reload time. Without this, construction stamps lastUpdatedAt = now (see
       // ctor) and RestoreSubAgentsAsync's #1128 forced SetCompletionState would then re-stamp
       // it. Stores that don't track a timestamp return null and we keep the construction-time
       // value.
       if (restoredAgent is { LastUpdatedUtc: { } persistedUpdatedUtc })
       {
           this.lastUpdatedAt = persistedUpdatedUtc;
       }
       if (restoredAgent?.SubAgentLifecycleState is { } restoredLifecycle)
       {
           this.subAgentLifecycleState = restoredLifecycle == "running" ? "unknown" : restoredLifecycle;
           this.completionStateOverride = CopilotSubAgentLifecycleStore.ToCompletionState(this.subAgentLifecycleState);
       }

       var resolvedAgentDefinition = this.request.AgentDefinition
           ?? (restoredAgentDefinitionJson is not null
               ? PhantomAgentSchema.AgentDefinitionFromJson(restoredAgentDefinitionJson.ToJson())
               : null);
       if (resolvedAgentDefinition is null && restoredAgent.HasValue)
       {
           // Fix #1187: legacy hosted Copilot sub-agents rehydrate with a null
           // AgentDefinitionJson (the empty-definition case behind #1186). Substitute the
           // canonical full hosted-Copilot sub-agent definition so downstream code (and
           // AgentFactory model resolution in particular) always sees a well-formed
           // document rather than propagating the null through to the model-null throw.
           resolvedAgentDefinition = CopilotSubAgentDefinitionDefaults.Create(
               subAgentSessionId: restoredAgent.Value.AgentSessionId,
               displayName: this.request.DisplayNameOverride,
               description: this.request.DescriptionOverride,
               name: this.request.NameOverride);
       }
       if (resolvedAgentDefinition is null)
       {
           throw new InvalidOperationException("Agent definition could not be resolved from request or persistence store.");
       }

       this.agentDefinition = resolvedAgentDefinition;
       var innerRegistry = new SlashCommandRegistry();
       var servicesWithRegistry = this.request.AgentServices is not null
           ? this.request.AgentServices with { SlashCommandRegistry = innerRegistry }
           : new AgentServices { SlashCommandRegistry = innerRegistry };
       var clientInfo = this.request.ClientOverride is not null
           ? new ChatClientResult(this.request.ClientOverride, this.request.DisplayNameOverride ?? string.Empty)
           : this.request.ChatClientFactoryOverride is not null
               ? new ChatClientResult(
                   await this.request.ChatClientFactoryOverride(initializationToken).ConfigureAwait(false),
                   this.request.DisplayNameOverride ?? string.Empty)
               : await AgentFactory.CreateChatClientAsync(
                   resolvedAgentDefinition,
                   servicesWithRegistry,
                   queueManager: this.queueManager,
                   subAgentChatRegistry: this,
                   cancellationToken: initializationToken).ConfigureAwait(false);
       this.replaceableCommands.Current = innerRegistry;
       var resolvedClient = clientInfo.ChatClient;
        this.modelClient = resolvedClient.GetService(typeof(IModelSlashCommandClient)) as IModelSlashCommandClient;
        if (this.request.RuntimeQueueCheckpoint?.ModelId is { } restoredModel && this.modelClient is not null)
            await this.modelClient.SetModelIdAsync(restoredModel, initializationToken).ConfigureAwait(false);
        if (resolvedClient.GetService(typeof(CopilotSdkChatClient)) is CopilotSdkChatClient configurableClient)
            configurableClient.EnterModelMutation = this.EnterModelMutation;
        this.acceptsUserInput = resolvedClient is not IHostedAgentChatClient;
       if (resolvedClient is SubAgentChatClient sac)
       {
           this.subAgentChatClientSource = sac;

           // SubAgentChatClient.Complete/Fail run on the Copilot SDK event drain loop (a
           // thread-pool thread). Re-raising synchronously would run UI subscribers
           // (RunningSubAgentDisplay → WebView bridge) off the UI thread, which now fails loudly
           // (issue #913) — marshal onto the chat's foreground scheduler like every other
           // foreground mutation.
           sac.CompletionStateChanged += (_, _) => _ = Task.Factory.StartNew(
               () => this.CompletionStateChanged?.Invoke(this, EventArgs.Empty),
               CancellationToken.None,
               TaskCreationOptions.DenyChildAttach,
               this.foregroundScheduler);
       }

       var useProvidedChatClientAsIs= this.request.OverrideUseProvidedChatClientAsIs
           ?? ResolveUseProvidedChatClientAsIs(
               this.request.ClientOverride is not null,
               resolvedClient);
       if (this.request.AgentServices?.LogChat == true)
       {
           this.logger.LogDebug("Agent chat diagnostics enabled; message contents are not logged.");
       }

       this.client = resolvedClient;
       this.DisplayName = this.request.DisplayNameOverride ?? clientInfo.DisplayName;
       this.Description = this.request.DescriptionOverride ?? resolvedAgentDefinition.Description ?? string.Empty;
       // #1151: caller-supplied sub-agent name/id (e.g. fix-crash1142) is distinct from the
       // type-level DisplayName. Blank when no caller name was supplied so downstream UI can
       // fall back to DisplayName / session id without inventing a fake value.
       this.Name = this.request.NameOverride ?? string.Empty;
       this.PublishInformation();

       // Steering messages are injected into the model call deep in the chat-client pipeline
       // (at tool-result boundaries by ToolResultSteeringMiddleware, or forwarded to the live
       // Copilot session by CopilotSdkChatClient). Subscribe so those injected messages are also
       // recorded in the visible chat history (issue #17).
       if (resolvedClient.GetService(typeof(ToolResultSteeringMiddleware)) is ToolResultSteeringMiddleware steeringMiddleware)
       {
           steeringMiddleware.MessagesInjected += injected => this.AppendSteeringMessagesToHistory(injected);
       }

       if (resolvedClient.GetService(typeof(CopilotSdkChatClient)) is CopilotSdkChatClient copilotChatClient)
       {
           this.copilotSdkClient = copilotChatClient;
           copilotChatClient.SteeringMessageForwarded += message => this.AppendSteeringMessagesToHistory([message]);
           // Fix #1109: RunningAgentChatFactory is mandatory for any AgentChat that hosts a Copilot
           // SDK client — the sub-agent router has no fallback path if it's missing. Fail fast so
           // callers cannot construct an AgentChat that would silently misroute sub-agent output
           // (issue #1110) into the parent transcript.
           var runningChatFactory = this.request.AgentServices?.RunningAgentChatFactory as IRunningAgentChatFactory
               ?? throw new InvalidOperationException(
                   "AgentServices.RunningAgentChatFactory must be supplied at construction time. " +
                   "AgentChatFactory injects itself via WithSelfAsFactory; ensure this AgentChat was " +
                   "created through IAgentChatFactory or the request explicitly carries a factory.");
           copilotChatClient.SetSubAgentDependencies(runningChatFactory, this);
       }

       if (resolvedClient is IAsyncDisposable asyncDisposableClient)
       {
           this.RegisterOwnedResource(asyncDisposableClient);
       }

       this.persistenceProvider = new IncrementalPersistenceChatHistoryProvider(resolvedAgentDefinition, this.persistenceStore);
       this.chatHistoryProvider = new AgentFrameworkChatHistoryProvider(this.persistenceProvider);
       var streamingMiddleware = new StreamingPersistenceMiddleware(resolvedClient, this.persistenceProvider, this.persistenceStore);
       this.chatHistoryProvider.InvocationStarting += (_, args) => streamingMiddleware.SetCurrentSession(args.Session);
       this.client = streamingMiddleware;
       this.historyService = new AgentChatHistoryService(this.History, this.chatHistoryProvider, this.timeProvider);
#pragma warning disable MAAI001
       this.chatOptions = new ChatClientAgentOptions
       {
           ChatOptions = new ChatOptions(),
           ChatHistoryProvider = this.chatHistoryProvider,
           UseProvidedChatClientAsIs = useProvidedChatClientAsIs,
           RequirePerServiceCallChatHistoryPersistence = !useProvidedChatClientAsIs,
       };
#pragma warning restore MAAI001
       AgentFactory.ConfigureChatOptions(resolvedAgentDefinition, this.chatOptions.ChatOptions);
       if (this.request.RuntimeQueueCheckpoint is { } configurationCheckpoint)
           this.UpdateParameterValues(configurationCheckpoint.ParameterValues);
       this.runtimeContextProviderRegistrations = await this.CreateRuntimeContextProviderRegistrationsAsync(
           resolvedAgentDefinition,
           this.request.AgentServices,
           initializationToken);
       this.chatOptions.AIContextProviders = this.runtimeContextProviderRegistrations
           .Where(registration => registration.Provider is not null)
           .Select(registration => registration.Tool is McpTool mcpTool
               ? (AIContextProvider)new RuntimeToolSnapshotContextProvider(
                   () => this.GetMcpRuntimeContext(mcpTool))
               : new ToolFilteringAIContextProvider(
                   registration.Provider!,
                   this.IsToolEnabledForRuntime))
           .ToArray();

       this.chatClientAgent = new ChatClientAgent(streamingMiddleware, this.chatOptions);
       this.persistenceProvider.SetSessionSerializer(
           async (session, token) =>
           {
               var serializedSession = await this.chatClientAgent.SerializeSessionAsync(
                   session,
                   cancellationToken: token);
               return serializedSession.ToBsonDocument();
           });

       var frameworkSession = restoredAgentSessionJson is not null
           ? await this.chatClientAgent.DeserializeSessionAsync(
               restoredAgentSessionJson.ToJsonElement()
                   ?? throw new InvalidOperationException("Stored agent session JSON could not be read."),
               cancellationToken: initializationToken)
           : await this.chatClientAgent.CreateSessionAsync(initializationToken);

       if (!string.IsNullOrWhiteSpace(this.request.AgentSessionId))
       {
           this.persistenceProvider.SetAgentSessionId(frameworkSession, this.request.AgentSessionId);
       }

       // Resume the GitHub Copilot CLI session (and its model-visible history) after a restart by
       // replaying the stored SDK session id, and keep the persisted id current as new sessions are
       // established (issue #3). Uses the ICopilotSdkSessionSink capability so remote-hosted
       // SDK sessions (behind ChatClientOverTransport) participate too (issue #1319).
       if (resolvedClient.GetService(typeof(Phantom.Workspaces.Transport.Chat.ICopilotSdkSessionSink))
               is Phantom.Workspaces.Transport.Chat.ICopilotSdkSessionSink copilotSdkClient)
       {
           var restoredCopilotSdkSessionId = restoredAgent?.CopilotSdkSessionId;
           if (!string.IsNullOrWhiteSpace(restoredCopilotSdkSessionId))
           {
               copilotSdkClient.SetResumeSessionId(restoredCopilotSdkSessionId);
               this.persistenceProvider.SetCopilotSdkSessionId(restoredCopilotSdkSessionId);
           }

           copilotSdkClient.SessionEstablished += establishedSessionId =>
               this.persistenceProvider.SetCopilotSdkSessionId(establishedSessionId);
       }

       var resolvedAgentSessionId = this.persistenceProvider.ExtractAgentSessionId(frameworkSession);
       // A failed store-creation attempt has already consumed its cancellation. Only its
       // newly allocated empty fallback's fence/restore belongs to the surviving chat lifetime.
       var historyInitializationToken = this.request.HasFreshPersistenceFallback
           ? this.cts.Token : initializationToken;
       this.AdvanceInitializationStage("source-bootstrap");
       if (this.PresentationSource is { } presentation)
           await presentation.InitializeAsync(resolvedAgentSessionId, historyInitializationToken).ConfigureAwait(false);
       this.displaySession.TrySetResult((resolvedAgentSessionId, null));
       this.AdvanceInitializationStage("source-restore");
       var restoreReceipts = this.PresentationSource is { } restoreSource
           ? await restoreSource.ReadRestoreAsync(historyInitializationToken).ConfigureAwait(false) : null;
       var persistedMessages = restoreReceipts is not null ? restoreReceipts.Select(row => row.Message).ToArray() :
           await this.request.ConfiguredStore.ReadMessagesAsync(
           new ReadMessagesRequest { AgentSessionId = resolvedAgentSessionId },
           initializationToken);
       // Empty history has no preparation to cancel; preserve the factory's in-memory fallback
       // when persistence-store creation consumed the caller's cancellation token.
       this.AdvanceInitializationStage("history-preparation");
       var restoredHistory = persistedMessages is { Length: > 0 }
           ? await Task.Run(
               () => PrepareInitialHistory(persistedMessages, initializationToken),
               initializationToken).ConfigureAwait(false)
           : [];

       // RunSessionInitAsync runs the running-item mutations, the initial persisted-history load
       // (History.Add fires CollectionChanged), and historyPopulated.TrySetResult(). These mutate
       // the non-thread-safe, UI-observed collections and so must run on the foreground scheduler.
       //
       // The continuation after the .ConfigureAwait(false) on the CreateChatClientAsync await (see
       // the chat-client resolution above) is NOT guaranteed to run on the foreground context: when
       // that await genuinely suspends (the real Copilot SDK client), the captured
       // SynchronizationContext/scheduler is discarded and the rest of this method resumes on a
       // thread-pool thread even when foregroundScheduler is a SynchronizationContextTaskScheduler
       // over the UI thread (issues #1084 / #1068 / #1072). So RunSessionInitAsync is always
       // dispatched onto the foreground scheduler via RunOnForegroundAsync and awaited (mirroring
       // the tool-init dispatch and EnqueueSystemNote/EnqueueHelpNote).
       //
       // Awaiting the dispatched foreground work here can never deadlock because production
       // foreground schedulers are self-draining: the UI SynchronizationContextTaskScheduler pumps
       // via the dispatcher, and the headless ConcurrentExclusiveSchedulerPair.ExclusiveScheduler
       // drains via the thread pool -- so the dispatched task runs while this method is suspended
       // awaiting it (issues #1098 / #1084). The session-init running item is fully completed before
       // the processing loop starts, so it never races the loop.
       this.AdvanceInitializationStage("foreground-admission");
       async Task RunSessionInitAsync()
       {
           var sessionInitItem = this.CreateRunningItem(new AgentChatHistoryItem
           {
               Role = AgentChatHistoryItem.DiagnosticChatRole,
               Contents = new AIContent[] { new TextContent("Loading session") },
               IsTransient = true,
               Timestamp = this.timeProvider.GetUtcNow(),
           });
           try
           {
               // Ingestion ranges exceed the bounded rendered viewport, avoiding formatting
               // every intermediate tail while restoring. Presentation still applies backpressure.
               const int restoreBatchSize = 4096;
               for (var start = 0; start < restoredHistory.Length; start += restoreBatchSize)
               {
                   initializationToken.ThrowIfCancellationRequested();
                   var count = Math.Min(restoreBatchSize, restoredHistory.Length - start);
                   var batch = new AgentChatHistoryItem[count];
                   Array.Copy(restoredHistory, start, batch, 0, count);
                   this.lastUpdatedAt = this.timeProvider.GetUtcNow().UtcDateTime;
                   this.History.AddRange(batch);
                   if (start == 0) this.AdvanceInitializationStage("first-history-capacity");
                   await this.History.WaitForProjectionCapacityAsync().WaitAsync(initializationToken);
                   if (start == 0) this.AdvanceInitializationStage("history-backfill");
               }
               this.PresentationSource?.BeginRuntimePublication();
               if (this.request.RuntimeQueueCheckpoint?.HasInterruptedWork == true)
                   this.AddHistoryItem(new AgentChatHistoryItem
                   {
                       Role = AgentChatHistoryItem.DiagnosticChatRole,
                       Timestamp = this.timeProvider.GetUtcNow(),
                       Contents = [new TextContent(
                           "The session restarted while work was in progress. That work was not replayed. "
                           + "Tool side effects may already have occurred; verify their outcome before explicitly retrying.")],
                       IsTransient = true,
                   });

               // Signal that persisted history has been loaded into History. Consumers (e.g. the
               // chat output control) await this before taking the initial history snapshot so the
               // first render never captures an empty/partial History (issue #1009).
               this.historyPopulated.TrySetResult();

               this.SetSession(new AgentChatSession(this.chatClientAgent, frameworkSession));
               this.SetAgentSessionId(resolvedAgentSessionId);

               if (!string.IsNullOrWhiteSpace(this.request.AgentSessionId))
               {
                   await this.RestoreSubAgentsAsync(initializationToken);
               }

               // The session-init step is transient progress only: clear the running item without
               // echoing "Loading session" into the History transcript. Failures (below) still
               // surface an error diagnostic (issue #1072).
               this.CompleteRunningItem(sessionInitItem, writeToHistory: false);
           }
           catch (Exception ex)
           {
               // Failed creation must release its owner before cancelled admission can drain.
               // Do not publish another batch into the saturated, cancelled projection.
               if (initializationToken.IsCancellationRequested)
                   throw;
               try
               {
                   await this.History.WaitForProjectionTurnAsync(initializationToken);
                   this.UpdateRunningItem(sessionInitItem, [new AgentChatHistoryItem
                   {
                       Role = AgentChatHistoryItem.DiagnosticChatRole,
                       Contents = new AIContent[] { new ErrorContent($"Failed to load session: {ex}") },
                       IsTransient = true,
                       Timestamp = this.timeProvider.GetUtcNow(),
                   }]);
                   await this.History.WaitForProjectionTurnAsync(initializationToken);
                   this.CompleteRunningItem(sessionInitItem, writeToHistory: true);
               }
               catch (Exception diagnosticError) when (!ReferenceEquals(ex, diagnosticError))
               {
                   throw new AggregateException(
                       "Session initialization failed and its diagnostic could not be published.",
                       ex, diagnosticError);
               }
               throw;
           }
       }

       await this.RunOnForegroundAsync(
           RunSessionInitAsync,
           restoredHistory.Length > 0 ? initializationToken : this.cts.Token);

       // Tool initialization mutates running items (one per toolset / MCP server) and must be
       // serialized with the processing loop on the foreground scheduler (issue #1068). Only
       // dispatch when there is actual tool work: a tool-less agent performs no running-item
       // mutations, so skipping the dispatch keeps CreateAsync from blocking on a foreground
       // scheduler that defers execution until externally pumped (e.g. sub-agent restore tests).
       //
       // #1430: this dispatch is deliberately NOT awaited. Returning from InitializeAsync (and thus
       // CreateAsync) as soon as history is populated lets the GUI transition to Ready and render the
       // HTML chat view immediately; MCP connection + interactive secret/OAuth acquisition + tool
       // discovery run in the background and surface as per-server running items. The task is tracked
       // on `initialization` (exposed via Initialization) so failures are observable and testable.
       // InitializeMcpToolsAsync catches per-server and orchestration errors internally, so a single
       // failing server never faults this task.
       var hasToolWork = this.runtimeContextProviderRegistrations.Count > 0;
       this.requiredToolInitialization = hasToolWork ? this.requiredToolsReady.Task : Task.CompletedTask;
       this.initialization = hasToolWork
           ? this.RunOnForegroundAsync(
               () => this.InitializeMcpToolsAsync(this.cts.Token))
           : Task.CompletedTask;
       if (!hasToolWork)
           this.requiredToolsReady.TrySetResult();

       // Establish required-tool readiness before starting the process loop. Optional MCP discovery
       // is observable through Initialization but never delays a model turn.
       this.StartProcessingLoop();
       if (this.modelClient is not null)
       {
           this.modelClient.ModelChanged += this.OnModelChanged;
       }
    }

    // Binds the continuation chain of the supplied action to the foreground scheduler, mirroring
    // StartProcessingLoop's Task.Factory.StartNew(..., foregroundScheduler) pattern so that
    // running-item mutations performed by the action are serialized with the processing loop and
    // never mutate the non-thread-safe running-item collections concurrently (issue #1068).
    internal Task RunOnForegroundAsync(Func<Task> action, bool runAfterCancellation = false) =>
        this.RunOnForegroundAsync(
            action,
            runAfterCancellation ? CancellationToken.None : this.cts.Token);

    private Task RunOnForegroundAsync(Func<Task> action, CancellationToken cancellationToken) =>
        this.RunOnForegroundAsync(action, cancellationToken, cancellationToken);

    private Task RunOnForegroundAsync(Func<Task> action, CancellationToken schedulingToken, CancellationToken admissionToken) =>
        Task.Factory.StartNew(
            async () =>
            {
                await this.History.WaitForProjectionTurnAsync(admissionToken);
                await action();
                await this.History.WaitForProjectionCapacityAsync().WaitAsync(admissionToken);
            },
            schedulingToken,
            TaskCreationOptions.DenyChildAttach,
            this.foregroundScheduler).Unwrap();

    void IAgentChatRunningItemsSnapshotProvider.SubscribeAndCaptureRunningItems(
        System.Collections.Specialized.NotifyCollectionChangedEventHandler runningItemsChanged,
        System.Collections.Specialized.NotifyCollectionChangedEventHandler runningItemChanged,
        Action<System.Collections.Immutable.ImmutableArray<AgentChatRunningItemSnapshot>> initialize)
        => this.runningItemOperations.SubscribeAndCapture(
            runningItemsChanged,
            runningItemChanged,
            initialize);

    void IAgentChatRunningItemsSnapshotProvider.UnsubscribeRunningItems(
        System.Collections.Specialized.NotifyCollectionChangedEventHandler runningItemsChanged,
        System.Collections.Specialized.NotifyCollectionChangedEventHandler runningItemChanged,
        IReadOnlyList<AgentChatRunningItem> subscribedItems)
        => this.runningItemOperations.Unsubscribe(
            runningItemsChanged,
            runningItemChanged,
            subscribedItems);

    void IAgentChatSubagentsSnapshotProvider.SubscribeAndCaptureSubagents(
        System.Collections.Specialized.NotifyCollectionChangedEventHandler changed,
        Action<IReadOnlyList<IRunningSubAgent>> initialize)
    {
        lock (this.subAgentItemsLock)
        {
            ((System.Collections.Specialized.INotifyCollectionChanged)this.SubAgents).CollectionChanged += changed;
            initialize(this.subAgentItems.ToArray());
        }
    }

    void IAgentChatSubagentsSnapshotProvider.UnsubscribeSubagents(
        System.Collections.Specialized.NotifyCollectionChangedEventHandler changed)
        => ((System.Collections.Specialized.INotifyCollectionChanged)this.SubAgents).CollectionChanged -= changed;

    /// <summary>
    /// Fired when the active streaming turn finishes.
    /// The argument is the completed <see cref="AgentChatHistoryItem"/> that was added to <see cref="History"/>.
    /// Fires on the background processing thread.
    /// </summary>
    public event EventHandler<AgentChatHistoryItem>? TurnCompleted;

    public event EventHandler<string>? AgentSessionIdChanged;

    public event EventHandler? InformationChanged;

    public event EventHandler? ToolsChanged;

    public event EventHandler? UsageChanged;

    public event EventHandler? ModelChanged;

    /// <summary>
    /// Fired when the completion state of this agent changes.
    /// Only relevant for sub-agents; root agents always remain in <see cref="AgentChatCompletionState.Running"/> state.
    /// </summary>
    public event EventHandler? CompletionStateChanged;

    /// <summary>Completed conversation turns, in order.</summary>
    public AgentChatHistoryCollection History => this.history;

    /// <summary>
    /// Completes once persisted history has been loaded into <see cref="History"/> during
    /// initialization. Await this before snapshotting <see cref="History"/> to avoid rendering an
    /// empty/partial history on first open (issue #1009).
    /// </summary>
    public Task HistoryPopulated => this.historyPopulated.Task;

    /// <summary>
    /// Completes once background MCP/toolset initialization (connecting to MCP servers, interactive
    /// secret/OAuth acquisition, and tool discovery) finishes. Unlike <see cref="HistoryPopulated"/>,
    /// which gates first render, this is intentionally NOT awaited by <c>CreateAsync</c>: the chat
    /// object and its history are available — and the view renders — before this completes so the
    /// user can read history and start typing while servers authenticate in the background (issue
    /// #1430). A single MCP server failing does not fault this task; it surfaces as a failed running
    /// item while the chat stays usable. Await this in tests (or hosts) that need initialization to
    /// have settled.
    /// </summary>
    public Task Initialization => this.initialization;

    /// <summary>Currently executing agent response items.</summary>
    public AgentChatRunningItemCollection RunningItems => this.runningItems;

    /// <summary>All known input queues, including the default queue.</summary>
    public ReadOnlyObservableCollection<AgentChatQueue> InputQueues => this.chatQueueManager.InputQueues;

    IAgentInputQueues IAgentChat.InputQueues => this.commonInputQueues;
    internal IAgentInputQueues InputQueuesForRuntimeHandoff => this.commonInputQueues;

    /// <summary>The default input queue.</summary>
    public AgentChatQueue DefaultInputQueue => this.chatQueueManager.DefaultInputQueue;

    /// <summary>System queue that bypasses queued scheduling.</summary>
    public AgentChatQueue ImmediateInputQueue => this.chatQueueManager.ImmediateInputQueue;

    /// <summary>Items awaiting user approval.</summary>
    public ReadOnlyObservableCollection<AgentChatPendingApprovalItem> PendingApprovalItems { get; }

    /// <summary>Underlying queue manager, for advanced queue behaviors.</summary>
    public AgentInputQueueManager InputQueueManager => this.queueManager;

    internal Task PublishRuntimeRestartDiagnosticAsync(string message)
        => Task.Factory.StartNew(() => this.AddHistoryItem(new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.DiagnosticChatRole,
            Timestamp = this.timeProvider.GetUtcNow(),
            Contents = [new TextContent(message)],
            IsTransient = true,
        }), CancellationToken.None, TaskCreationOptions.DenyChildAttach, this.foregroundScheduler);

    internal InternalCreateAgentChatRequest CreateRuntimeReplacementRequest(
        AgentServices services,
        AgentRuntimeQueueCheckpoint checkpoint)
        => this.request with
        {
            AgentDefinition = null,
            AgentServices = services,
            RuntimeQueueCheckpoint = checkpoint,
            HasFreshPersistenceFallback = false,
            ClientOverride = services.ChatClientOverride,
            OwnedResources = null,
            CancellationToken = CancellationToken.None,
        };

    internal AgentServices? RuntimeServices => this.request.AgentServices;

    private bool runtimeConfigurationFrozen;
    private int modelMutationsInProgress;

    private IDisposable EnterModelMutation()
    {
        lock (this.toolsLock)
        {
            if (this.runtimeConfigurationFrozen)
                throw new InvalidOperationException("Runtime configuration is frozen during restart.");
            this.modelMutationsInProgress++;
        }
        return new ModelMutation(this);
    }

    private sealed class ModelMutation(AgentChat owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner.toolsLock)
                owner.modelMutationsInProgress--;
        }
    }

    private readonly Dictionary<string, string> effectiveParameterValues = new(StringComparer.Ordinal);
    private readonly HashSet<string> liveConfiguredToolRoots = new(StringComparer.Ordinal);

    internal AgentRuntimeQueueCheckpoint BeginRuntimeHandoff()
    {
        lock (this.toolsLock)
        {
            if (this.modelMutationsInProgress != 0)
                throw new InvalidOperationException("A model change is still in progress.");
            var checkpoint = this.InputQueueManager.BeginRuntimeHandoff(this.InputQueuesForRuntimeHandoff);
            this.runtimeConfigurationFrozen = true;
            return checkpoint with
            {
                ModelId = this.modelClient?.ModelId,
                ToolEnablement = this.toolIndex.ToDictionary(pair => pair.Key, pair => pair.Value.IsEnabled),
                ParameterValues = new Dictionary<string, string>(this.effectiveParameterValues),
            };
        }
    }

    internal void RollbackRuntimeHandoff()
    {
        lock (this.toolsLock)
        {
            this.runtimeConfigurationFrozen = false;
        }
        this.InputQueueManager.ResumeAfterRuntimeHandoff();
    }

    internal async ValueTask PersistFinalRuntimeStateAsync(CancellationToken cancellationToken = default)
    {
        await this.WaitForProviderCleanupAsync(cancellationToken).WaitAsync(
            DisposeDrainTimeout, this.disposalTimeProvider, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var persistence = this.persistenceProvider
            ?? throw new InvalidOperationException("The runtime has no initialized persistence provider.");
        await persistence.PersistFinalSessionAsync(
            this.GetSession().Session, cancellationToken).ConfigureAwait(false);
    }

    internal Task WaitForProviderCleanupAsync(CancellationToken cancellationToken = default)
    {
        Task[] providerCleanup;
        lock (this.processingStateLock)
            providerCleanup = this.providerCleanupTasks.ToArray();
        return Task.WhenAll(providerCleanup).WaitAsync(cancellationToken);
    }

    private readonly List<Task> providerCleanupTasks = [];

    public AgentChatQueueManager QueueManager => this.chatQueueManager;

    public bool IsBusy => this.isBusy;

    /// <summary>The agent ID used to identify this chat within its parent's sub-agent registry.</summary>
    /// <remarks>
    /// Fix #1152: Falls back to <see cref="AgentSessionId"/> when the tool-call-driven
    /// <c>agentId</c> field has never been assigned. This ensures every AgentChat exposes a
    /// stable, non-empty navigation key — needed for root chats (whose <c>agentId</c> is only
    /// set by AddSubAgent's tool-call path, which the root never enters) and for sub-agents
    /// registered through <see cref="ISubAgentTable.Add"/>. Without this, the UI emitted
    /// empty <c>data-navigate-agent-id</c> attributes and clicks collapsed into no-ops.
    /// </remarks>
    public string AgentId => string.IsNullOrEmpty(this.agentId) ? this.agentSessionId : this.agentId;

    /// <summary>The parent chat that spawned this sub-agent, or <see langword="null"/> for root agents.</summary>
    public AgentChat? ParentAgent => this.parentAgent;

    /// <summary>True when the underlying chat client accepts direct user input; false for hosted sub-agents.</summary>
    public bool AcceptsUserInput => this.acceptsUserInput;

    /// <summary>Completion state of this sub-agent chat. Always <see cref="AgentChatCompletionState.Running"/> for root agents.</summary>
    public AgentChatCompletionState CompletionState =>
        this.completionStateOverride
        ?? this.subAgentChatClientSource?.CompletionState
        ?? AgentChatCompletionState.Running;

    /// <summary>The last time this chat's state was updated.</summary>
    public DateTime LastUpdatedAt => this.lastUpdatedAt;

    /// <summary>Child sub-agent chats spawned by this chat during the current session.</summary>
    public ReadOnlyObservableCollection<IRunningSubAgent> SubAgents { get; }

    public ReadOnlyObservableCollection<AgentChatModal> Modals { get; }

    IReadOnlyList<IRunningSubAgent> IRunningSubAgent.SubAgents => this.SubAgents;

    public string DisplayName { get; private set; } = string.Empty;

    public string Description { get; private set; } = string.Empty;

    /// <summary>
    /// Caller-supplied sub-agent name/id (e.g. <c>fix-crash1142</c>) from
    /// <c>SubagentStartedData.AgentName</c>. Empty for root chats and for sub-agents whose
    /// caller did not supply a name. Distinct from <see cref="DisplayName"/>, which carries the
    /// agent-type label.
    /// </summary>
    public string Name { get; private set; } = string.Empty;

    public string AgentSessionId => this.agentSessionId;

    public AgentDefinition? AgentDefinition => this.agentDefinition;

    public string? CurrentModelId =>
        !string.IsNullOrWhiteSpace(this.modelClient?.ModelId)
            ? this.modelClient.ModelId
            : this.agentDefinition is null
                ? null
                : AgentFactory.GetModel(this.agentDefinition)?.Id;

    /// <summary>
    /// The slash commands available for this chat session.
    /// Provider-specific commands (e.g. <c>/working-directory</c> for GitHub Copilot) are
    /// registered automatically during initialisation; <c>/help</c> is always present.
    /// </summary>
    public ISlashCommandRegistry SlashCommands => this.outerSlashCommands;

    public AgentInformation Information => this.information;

    public string? DocumentWorkingDirectory => this.subAgentChatClientSource?.DocumentOrigin?.WorkingDirectory
        ?? this.copilotSdkClient?.WorkingDirectoryOverride
        ?? (this.chatOptions?.ChatOptions?.AdditionalProperties?.TryGetValue("working-directory", out var directory) == true
            && directory is string text && !string.IsNullOrWhiteSpace(text)
                ? text
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public bool IsLocalDocumentFileSystem => this.subAgentChatClientSource?.DocumentOrigin?.IsLocalFileSystem
        ?? this.copilotSdkClient?.IsLocalDocumentFileSystem == true;
    public string? DocumentOwnerProfileId
        => this.subAgentChatClientSource?.DocumentOrigin?.OwnerProfileId
            ?? (this.request.AgentServices?.CurrentSessionContext as CurrentSessionContext)?.UserComputerProfile?.EntityId.ToString();

    public Usage Usage => this.usage;

    public long? TotalInputTokenCount { get; private set; }

    public long? TotalOutputTokenCount { get; private set; }

    /// <summary>Session total of cache-read (prompt-cache hit) input tokens, when the provider reports them.</summary>
    public long? TotalCacheReadTokenCount { get; private set; }

    /// <summary>Session total of cache-write (prompt-cache fill) input tokens, when the provider reports them.</summary>
    public long? TotalCacheWriteTokenCount { get; private set; }

    /// <summary>Session total of reasoning tokens, when the provider reports them.</summary>
    public long? TotalReasoningTokenCount { get; private set; }

    /// <summary>Session total dollar cost in micro-USD, summed from provider-reported per-call cost.</summary>
    public long? TotalSessionCostMicroUsd { get; private set; }

    /// <summary>Session total dollar cost in USD, or <c>null</c> when no cost data is available.</summary>
    public double? TotalSessionCostUsd
        => this.TotalSessionCostMicroUsd is long micro ? micro / 1_000_000.0 : null;

    public IReadOnlyList<AgentChatToolItem> Tools => this.GetToolSnapshot();

    public IReadOnlyList<AgentChatToolItem> GetToolSnapshot()
    {
        lock (this.toolsLock)
        {
            return this.toolRoots.Select(CreateToolSnapshot).ToArray();
        }
    }

    internal void RaiseToolsChanged()
    {
        this.ToolsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetToolEnabledAsync(
        string toolId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(toolId))
        {
            throw new ArgumentException("Tool id is required.", nameof(toolId));
        }

        await this.toolMutationLock.WaitAsync(cancellationToken);
        try
        {
            var changed = false;
            string? reenabledServerId = null;
            lock (this.toolsLock)
            {
                if (this.runtimeConfigurationFrozen)
                    throw new InvalidOperationException("Runtime configuration is frozen during restart.");
                if (!this.toolIndex.TryGetValue(toolId, out var node))
                {
                    throw new ArgumentException($"Unknown tool id '{toolId}'.", nameof(toolId));
                }

                changed = SetNodeEnabled(node, enabled);
                var configuredRoot = node;
                while (configuredRoot.Parent is not null)
                    configuredRoot = configuredRoot.Parent;
                this.liveConfiguredToolRoots.Add(configuredRoot.Id);
                if (node.Parent is not null)
                {
                    RecomputeAncestorEnabled(node.Parent);
                }

                if (enabled && node.Parent is null && string.Equals(node.Kind, "mcp", StringComparison.Ordinal)
                    && node.Status?.StartsWith("Failed", StringComparison.Ordinal) == true)
                {
                    reenabledServerId = node.Id;
                }
            }

            if (!changed)
            {
                return;
            }

            // Retry only failed servers; a pending or healthy server keeps its current generation.
            if (reenabledServerId is not null)
            {
                this.ResetMcpServerProvider(reenabledServerId);
            }

            this.ToolsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            this.toolMutationLock.Release();
        }
    }

    /// <summary>
    /// Updates the live <see cref="ChatOptions.AdditionalProperties"/> with the supplied parameter
    /// values so that the next turn picks up the change.  The key mapping is 1:1: for example the
    /// <c>working-directory</c> parameter value is written directly to
    /// <c>AdditionalProperties["working-directory"]</c>, which <see cref="CopilotSdkChatClient"/>
    /// reads when computing the session signature and building the session config.
    /// </summary>
    public void UpdateParameterValues(IReadOnlyDictionary<string, string> parameterValues)
    {
        ArgumentNullException.ThrowIfNull(parameterValues);
        lock (this.toolsLock)
        {
            if (this.runtimeConfigurationFrozen)
                throw new InvalidOperationException("Runtime configuration is frozen during restart.");
            var chatOptions = this.chatOptions?.ChatOptions;
            if (chatOptions is null)
                return;
            chatOptions.AdditionalProperties ??= [];
            foreach (var (key, value) in parameterValues)
            {
                chatOptions.AdditionalProperties[key] = value;
                this.effectiveParameterValues[key] = value;
            }
        }
    }

    /// <summary>
    /// Runs a single agent turn directly, bypassing the input queue, and streams back the
    /// resulting <see cref="ChatResponseUpdate"/>s. History prepended to the LLM call is
    /// sourced from the configured <see cref="Phantom.Workspaces.Llm.Interfaces.IAgentPersistenceStore"/>;
    /// with <see cref="NullAgentPersistenceStore"/> only the caller-supplied messages are forwarded.
    /// </summary>
    /// <remarks>
    /// This method is intended for headless (server-side) use by <see cref="AgentChatSessionCache"/>
    /// where UI state management (running items, history conflation) is not required. It must not be
    /// called concurrently with <see cref="EnqueueUserContents"/> on the same instance.
    /// </remarks>
    public async IAsyncEnumerable<ChatResponseUpdate> RunSingleTurnAsync(
        IReadOnlyList<ChatMessage> messages,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        await this.requiredToolInitialization.WaitAsync(cancellationToken);
        var session = this.GetSession();
        var runOptions = this.CreateRunOptions();
        await foreach (var update in session
            .RunStreamAsync(messages.ToArray(), runOptions, cancellationToken)
            .AsChatResponseUpdatesAsync()
            .ConfigureAwait(false))
        {
            yield return update;
        }
    }

    /// <summary>
    /// Adds a user message to the target queue and waits for submission before history is created.
    /// </summary>
    public void EnqueueUserMessage(string text)
    {
        this.EnqueueUserMessage(text, this.DefaultInputQueue);
    }

    /// <summary>
    /// Adds a text-only user message and enqueues it for processing.
    /// </summary>
    public void EnqueueUserMessage(string text, AgentChatQueue targetQueue)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        this.EnqueueUserContents([new TextContent(text)], targetQueue);
    }

    internal AgentInputTurnCompletion EnqueueUserMessageWithCompletion(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            var emptyCompletion = new AgentInputTurnCompletion();
            emptyCompletion.ClaimTerminal();
            emptyCompletion.CompleteAfter(Task.CompletedTask);
            return emptyCompletion;
        }

        var turnCompletion = new AgentInputTurnCompletion();
        this.EnqueueUserContentsCore(
            [new TextContent(text)],
            this.DefaultInputQueue,
            turnCompletion);
        return turnCompletion;
    }

    /// <summary>
    /// Adds a user message with structured content (e.g. text + images) and enqueues it.
    /// </summary>
    public void EnqueueUserContents(IReadOnlyList<AIContent> contents, AgentChatQueue? targetQueue = null)
    {
        ArgumentNullException.ThrowIfNull(contents);
        if (contents.Count == 0)
        {
            return;
        }

        this.EnqueueUserContentsCore(
            contents,
            targetQueue ?? this.DefaultInputQueue,
            turnCompletion: null);
    }

    private void EnqueueUserContentsCore(
        IReadOnlyList<AIContent> contents,
        AgentChatQueue targetQueue,
        AgentInputTurnCompletion? turnCompletion)
    {
        this.StartProcessingLoop();
        this.queueManager.Enqueue(
            targetQueue.Queue,
            [
                new AgentInputItem
                {
                    Messages =
                    [
                        new ChatMessage(ChatRole.User, contents.ToList())
                        {
                            CreatedAt = this.timeProvider.GetUtcNow(),
                        },
                    ],
                    TurnCompletion = turnCompletion,
                },
            ]);
    }

    /// <summary>
    /// Adds a diagnostic note to the visible chat history without forwarding it to the LLM.
    /// Used for slash-command status messages and other host-side notifications.
    /// </summary>
    public void EnqueueSystemNote(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        this.EnqueueOwnedNote(text, AgentChatHistoryItem.DiagnosticChatRole);
    }

    public void EnqueueHelpNote(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        this.EnqueueOwnedNote(text, AgentChatHistoryItem.HelpChatRole);
    }

    /// <summary>
    /// Adds a transient slash-command result to the visible chat history as a non-persisted
    /// diagnostic note. The note is added to in-memory <see cref="History"/> only via
    /// <see cref="AddHistoryItem"/>; it is never written to <c>ConfiguredStore</c>, so it does
    /// not reappear after a reload (issue #1396).
    /// </summary>
    public void EnqueueTransientDiagnostic(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        this.EnqueueOwnedNote(text, AgentChatHistoryItem.DiagnosticChatRole);
    }

    private void EnqueueOwnedNote(string text, ChatRole role)
    {
        lock (this.notePublicationGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposeStarted) != 0, this);
            this.notePublicationTail = this.PublishNoteAsync(this.notePublicationTail, text, role);
        }
    }

    private async Task PublishNoteAsync(Task previous, string text, ChatRole role)
    {
        await previous.ConfigureAwait(false);
        previous = Task.CompletedTask;
        try
        {
            await this.RunOnForegroundAsync(() =>
            {
                this.AddHistoryItem(new AgentChatHistoryItem
                {
                    Role = role,
                    Contents = [new TextContent(text)],
                    Timestamp = this.timeProvider.GetUtcNow(),
                    IsTransient = true,
                });
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (
            this.cts.IsCancellationRequested && error.CancellationToken == this.cts.Token)
        {
        }
        catch (Exception error)
        {
            lock (this.notePublicationGate) this.notePublicationFailures.Add(error);
        }
    }

    internal async Task WaitForNotePublicationsAsync()
    {
        Task pending;
        lock (this.notePublicationGate) pending = this.notePublicationTail;
        await pending.ConfigureAwait(false);
        Exception[] failures;
        lock (this.notePublicationGate) failures = this.notePublicationFailures.ToArray();
        if (failures.Length == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Length > 1) throw new AggregateException(failures);
    }

    /// <summary>
    /// Requests an interrupt of the current streaming response.
    /// </summary>
    public Task InterruptAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        this.InterruptCore();
        return Task.CompletedTask;
    }

    private void InterruptCore()
    {
        CancellationTokenSource? cancellationToUse;
        lock (this.processingStateLock)
        {
            cancellationToUse = this.activeRunCancellation;
        }

        cancellationToUse?.Cancel();
    }

    public Task RespondToModalAsync(
        string modalId,
        JsonElement response,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modalId);
        ct.ThrowIfCancellationRequested();
        // #1485: RespondToModalAsync no longer removes the modal itself. It records a pending
        // dismissal for the modal id, awaits the owner-side dismiss delta (delivered via
        // PublishModalDismiss), and completes only after the owner removes the modal from the
        // Modals collection. This matches the transport contract: the local engine and the remote
        // proxy both dismiss modals via an owner-authoritative delta rather than by client fiat.
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Factory.StartNew(
            () =>
            {
                AgentChatModal? match = null;
                for (var i = 0; i < this.modals.Count; i++)
                {
                    if (string.Equals(this.modals[i].Id, modalId, StringComparison.Ordinal))
                    {
                        match = this.modals[i];
                        break;
                    }
                }
                if (match is null)
                {
                    tcs.TrySetException(new ArgumentException($"Unknown modal id '{modalId}'.", nameof(modalId)));
                    this.ModalResponseAttempted?.Invoke(this, EventArgs.Empty);
                    return;
                }
                if (!this.pendingModalDismissals.TryAdd(modalId, tcs))
                {
                    tcs.TrySetException(new InvalidOperationException(
                        $"Modal '{modalId}' already has a pending response."));
                    this.ModalResponseAttempted?.Invoke(this, EventArgs.Empty);
                    return;
                }
                // Cancellation triggers detach only; the modal remains present because dismissal is
                // owner-authoritative.
                if (ct.CanBeCanceled)
                {
                    ct.Register(() =>
                    {
                        if (this.pendingModalDismissals.TryRemove(modalId, out var pending))
                        {
                            pending.TrySetCanceled(ct);
                        }
                    });
                }
                // Owner-side response consumer hook: the tests' foreground scheduler will drain
                // PublishModalDismiss synchronously after the response is observed.
                this.lastModalResponses[modalId] = response;
                this.ModalResponseAttempted?.Invoke(this, EventArgs.Empty);
            },
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            this.foregroundScheduler);
        return tcs.Task;
    }

    // #1485: production owner-side ingress. Adds a modal to Modals on the foreground scheduler.
    // Used by tests and by the (future) transport ingress. Public because remote proxies invoke it.
    public void PublishModal(AgentChatModal modal)
    {
        ArgumentNullException.ThrowIfNull(modal);
        _ = Task.Factory.StartNew(
            () => this.modals.Add(modal),
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            this.foregroundScheduler);
    }

    // #1485: production owner-side dismissal. Removes the modal from Modals on the foreground
    // scheduler and completes any pending RespondToModalAsync task.
    public void PublishModalDismiss(string modalId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modalId);
        _ = Task.Factory.StartNew(
            () =>
            {
                for (var i = 0; i < this.modals.Count; i++)
                {
                    if (string.Equals(this.modals[i].Id, modalId, StringComparison.Ordinal))
                    {
                        this.modals.RemoveAt(i);
                        break;
                    }
                }
                if (this.pendingModalDismissals.TryRemove(modalId, out var pending))
                {
                    pending.TrySetResult();
                }
            },
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            this.foregroundScheduler);
    }

    /// <summary>
    /// #1485: test helper preserved for source compatibility. Routes through the production
    /// <see cref="PublishModal"/> ingress so tests exercise the real path.
    /// </summary>
    internal void PublishModalForTest(AgentChatModal modal) => this.PublishModal(modal);

    public void ResetSession(AgentChatSession nextSession, bool interruptCurrentResponse = true)
    {
        ArgumentNullException.ThrowIfNull(nextSession);

        if (interruptCurrentResponse)
        {
            this.InterruptCore();
        }

        this.queueManager.Enqueue(
            this.queueManager.ImmediateQueue,
            [
                new AgentInputItem
                {
                    Messages = [],
                    ResetSession = nextSession,
                },
            ]);
    }

    public AgentChatRunningItem CreateRunningItem(params AgentChatHistoryItem[] items)
    {
        return this.runningItemOperations.Create(items);
    }

    public void UpdateRunningItem(AgentChatRunningItem item, AgentChatHistoryItem[] model)
    {
        this.runningItemOperations.Update(item, model);
    }

    public void CompleteRunningItem(
        AgentChatRunningItem item,
        bool writeToHistory = true)
    {
        ArgumentNullException.ThrowIfNull(item);
        using var batch = AgentChatProjectionBatch.Begin();
        if (!this.runningItems.Contains(item)) return;

        if (writeToHistory)
        {
            var terminalTransfer = !this.History.HasIncrementalPromotion(item);
            var snapshot = this.runningItemOperations.CapturePromotionSnapshot(item);
            for (var index = 0; index < snapshot.Items.Length; index++)
            {
                var historyItem = snapshot.Items[index];
                var promotion = snapshot.Promotions[index];
                if (this.History.HasPromotion(item, promotion.Tokens.Message) ||
                    item.AssistantRunId is not null &&
                    this.History.ContainsReference(historyItem))
                {
                    continue;
                }
                this.AddHistoryItem(historyItem, promotion, terminalTransfer);
                this.TurnCompleted?.Invoke(this, historyItem);
            }
        }

        this.runningItemOperations.Remove(item);
    }

    // #1430: credential-status running items for background MCP connection.
    //
    // McpTransportFactory reports "gathering credentials"/"waiting for sign-in" while a server
    // authenticates during background initialization. Those reports arrive on the connecting thread
    // (off the foreground scheduler), so both entry points marshal onto foregroundScheduler via
    // RunOnForegroundAsync before touching the non-thread-safe running-item collections and the
    // credentialRunningItems / completedCredentialServers maps (issue #1068). A per-server
    // "completed" guard makes a status report that races behind load completion a no-op, so a
    // finished server can never leave an orphaned running item behind.
    private void ReportMcpCredentialStatus(string serverName, string status)
    {
        if (string.IsNullOrEmpty(serverName))
        {
            return;
        }

        _ = this.RunOnForegroundAsync(() =>
        {
            if (this.completedCredentialServers.Contains(serverName))
            {
                return Task.CompletedTask;
            }

            var item = new AgentChatHistoryItem
            {
                Role = AgentChatHistoryItem.DiagnosticChatRole,
                Contents = new AIContent[] { new TextContent(status) },
                IsTransient = true,
                Timestamp = this.timeProvider.GetUtcNow(),
            };

            if (this.credentialRunningItems.TryGetValue(serverName, out var existing))
            {
                this.UpdateRunningItem(existing, [item]);
            }
            else
            {
                this.credentialRunningItems[serverName] = this.CreateRunningItem(item);
            }

            return Task.CompletedTask;
        });
    }

    private void CompleteMcpCredentialStatus(string serverName)
    {
        if (string.IsNullOrEmpty(serverName))
        {
            return;
        }

        _ = this.RunOnForegroundAsync(() =>
        {
            this.completedCredentialServers.Add(serverName);
            if (this.credentialRunningItems.TryGetValue(serverName, out var existing))
            {
                this.credentialRunningItems.Remove(serverName);
                // Do not persist the transient credential progress into history: the per-server MCP
                // "Loading …"/"Loaded tools" running item is the durable record.
                this.CompleteRunningItem(existing, false);
            }

            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Moves the supplied stable items from the running item into <see cref="History"/>.
    /// Only items whose running item is still active are promoted; promotions that arrive after
    /// <see cref="CompleteRunningItem"/> has removed the running item are silently dropped to
    /// prevent double-adds in exception paths where the processing loop completes the item before
    /// all pending conflator dispatches have executed.
    /// </summary>
    public void PromoteItemsToHistory(AgentChatRunningItem runningItem, AgentChatHistoryItem[] items)
        => this.PromoteItemsToHistory(runningItem, items, 0);

    /// <summary>Promotes an explicitly addressed stable range without inferring message identity.</summary>
    public void PromoteItemsToHistory(AgentChatRunningItem runningItem, AgentChatHistoryItem[] items,
        int sourceStartIndex)
    {
        ArgumentNullException.ThrowIfNull(runningItem);
        ArgumentNullException.ThrowIfNull(items);
        using var batch = AgentChatProjectionBatch.Begin();

        if (!this.runningItems.Contains(runningItem))
        {
            return;
        }

        if (runningItem.Items.Count == 0 && sourceStartIndex == 0)
        {
            foreach (var historyItem in items)
            {
                this.AddHistoryItem(historyItem);
                this.TurnCompleted?.Invoke(this, historyItem);
            }
            return;
        }
        var promotions = this.runningItemOperations.CapturePromotions(runningItem, sourceStartIndex, items.Length);
        for (var index = 0; index < items.Length; index++)
        {
            var historyItem = items[index];
            var promotion = promotions[index];
            if (this.History.HasPromotion(runningItem, promotion.Tokens.Message)) continue;
            this.AddHistoryItem(historyItem, promotion);
            this.TurnCompleted?.Invoke(this, historyItem);
        }
    }

    private void AddHistoryItem(AgentChatHistoryItem item, AgentChatHistoryPromotion? promotion = null,
        bool terminalTransfer = false)
    {
        this.lastUpdatedAt = this.timeProvider.GetUtcNow().UtcDateTime;
        if (promotion is null) this.History.Add(item);
        else this.History.AddPromoted([item], [promotion], terminalTransfer);
    }

    private void AppendUserMessagesToHistory(IReadOnlyList<ChatMessage> requestMessages)
    {
        foreach (var message in requestMessages)
        {
            if (message.Role != ChatRole.User)
            {
                continue;
            }

            var nextItem = new AgentChatHistoryItem
            {
                Role = ChatRole.User,
                Contents = message.Contents.ToArray(),
                Timestamp = this.timeProvider.GetUtcNow(),
            };

            this.History.Add(nextItem);
        }
    }

    // Steering messages injected mid-run must not be added to History immediately: the streaming
    // assistant response is still in RunningItems, so adding the steering message now would place
    // it before the assistant turn in the History list. Buffer the items and flush them to History
    // in RunProcessLoopAsync after CompleteRunningItem moves the assistant turn to History.
    private void AppendSteeringMessagesToHistory(IReadOnlyList<ChatMessage> requestMessages)
    {
        var items = new List<AgentChatHistoryItem>();
        foreach (var message in requestMessages)
        {
            if (message.Role != ChatRole.User)
            {
                continue;
            }

            items.Add(new AgentChatHistoryItem
            {
                Role = ChatRole.User,
                Contents = message.Contents.ToArray(),
                Timestamp = this.timeProvider.GetUtcNow(),
            });
        }

        if (items.Count == 0)
        {
            return;
        }

        PartialResponseConflator? conflator;
        lock (this.steeringLock)
        {
            conflator = this.activeConflator;
        }

        if (conflator is not null)
        {
            // Active run: inject into the conflator at the current update-count boundary so the
            // steering message appears at the tool-result boundary where it was sent to the agent.
            foreach (var item in items)
            {
                conflator.InjectInterstitialAfterCurrentUpdates(item);
            }
        }
        else
        {
            // No active run — add directly to history.
            foreach (var item in items)
            {
                this.AddHistoryItem(item);
            }
        }
    }

    public void RegisterOwnedResource(IAsyncDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        lock (this.ownedResourcesLock)
        {
            this.ownedResources.Add(resource);
        }
    }

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(IAgentExecutionActivitySource))
        {
            var owner = this;
            while (owner.parentAgent is not null) owner = owner.parentAgent;
            if (owner.copilotSdkClient is { } sdk)
                return this.subAgentChatClientSource is { } child
                    ? sdk.ExecutionActivity.ForAgent(child.AgentId) : sdk.ExecutionActivity;
        }
        if (serviceType == typeof(IAgentChatPresentationSource))
            return this.PresentationSource;
        if (serviceType == typeof(IAgentDisplayHistorySource))
            return this.displayHistorySource;
        if (serviceType == typeof(ISubAgentTable))
            return this;
        return this.chatClientAgent?.GetService(serviceType)
            ?? this.request.AgentServices?.GetService(serviceType);
    }

    private readonly TaskCompletionSource<(string? SessionId, Exception? Failure)> displaySession =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IAgentDisplayHistorySource? displayHistorySource;
    internal AgentChatPresentationSource? PresentationSource { get; }

    /// <inheritdoc/>
    public ISubAgentChat? TryGet(string agentId)
    {
        lock (this.subAgentsLock)
        {
            return this.subAgentMap.TryGetValue(agentId, out var entry) ? entry.Client : null;
        }
    }

    /// <summary>
    /// Returns the child <see cref="AgentChat.AgentId"/> that was spawned by the tool call with the
    /// given <paramref name="parentToolCallId"/>, or <see langword="null"/> if no such mapping exists.
    /// </summary>
    public string? TryGetSubAgentIdByToolCallId(string parentToolCallId)
    {
        lock (this.subAgentsLock)
        {
            return this.parentToolCallIdToAgentId.TryGetValue(parentToolCallId, out var agentId) ? agentId : null;
        }
    }

    /// <summary>
    /// Synchronously resolves a registered sub-agent by its session id from the authoritative
    /// <see cref="subAgentTableMap"/>. The map is populated under <see cref="subAgentsLock"/> the
    /// instant a sub-agent is registered (via <see cref="ISubAgentTable.Add"/> or lazy restore),
    /// whereas the <see cref="SubAgents"/> observable collection is filled asynchronously on the
    /// foreground scheduler and can lag under load. Resolving through the map closes a race
    /// (issue #1386) where a just-registered or stop-with-disposed session was momentarily absent
    /// from the observable collection and therefore reported "not found".
    /// </summary>
    internal SubAgent? TryGetRegisteredSubAgent(string sessionId)
    {
        lock (this.subAgentsLock)
        {
            return this.subAgentTableMap.TryGetValue(sessionId, out var subAgent) ? subAgent : null;
        }
    }

    /// <inheritdoc/>
    public async Task<ISubAgentChat> GetOrCreateAsync(
        string agentId,
        AgentDefinition subAgentDefinition,
        string parentToolCallId,
        CancellationToken cancellationToken = default)
    {
        lock (this.subAgentsLock)
        {
            if (this.subAgentMap.TryGetValue(agentId, out var existing))
            {
                return existing.Client;
            }
        }

        // SDK children execute in the spawning runtime, not a separately resolved chat client.
        // Capture that runtime's context before the child's autonomous stream can begin.
        var chatClient = new SubAgentChatClient(agentId, subAgentDefinition.Name ?? agentId,
            subAgentDefinition.Description ?? string.Empty, this.timeProvider,
            new AgentDocumentOrigin(this.DocumentWorkingDirectory, this.IsLocalDocumentFileSystem,
                this.DocumentOwnerProfileId, Environment.MachineName));
        var parentLoggerFactory = this.request.AgentServices?.LoggerFactory;
        var childServices = parentLoggerFactory is null
            ? null
            : new AgentServices
            {
                LoggerFactory = parentLoggerFactory is ISessionScopedLoggerFactory scopedFactory
                    ? scopedFactory.CreateChildSessionFactory()
                    : parentLoggerFactory,
            };

        // Fix for issue #913: without ForegroundScheduler the child chat falls back to its own
        // ConcurrentExclusiveSchedulerPair, so every "foreground" mutation (UpdateRunningItem,
        // PromoteItemsToHistory) runs on thread-pool threads and downstream UI machinery (e.g.
        // the WebView auto-flush DispatcherTimer) binds to a dispatcher that never pumps,
        // silently dropping all live sub-agent output. Flow the parent's foreground scheduler to
        // the child and construct it on that scheduler — mirroring
        // AgentChatFactory.CreateChatOnForegroundAsync — which also satisfies the #909
        // construction-affinity guard.
        var childChat = await Task.Factory.StartNew(
            () => AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentDefinition = subAgentDefinition,
                AgentServices = childServices,
                ConfiguredStore = this.request.ConfiguredStore,
                ClientOverride = chatClient,
                DisplayNameOverride = subAgentDefinition.Name ?? agentId,
                DescriptionOverride = subAgentDefinition.Description ?? string.Empty,
                ForegroundScheduler = this.foregroundScheduler,
                CancellationToken = cancellationToken,
                TimeProvider = this.timeProvider,
                DisposalTimeProvider = this.disposalTimeProvider,
            }),
            cancellationToken,
            TaskCreationOptions.DenyChildAttach,
            this.foregroundScheduler).Unwrap();
        childChat.agentId = agentId;
        childChat.parentAgent = this;
        childChat.PublishInformation();

        AgentChat? toDispose = null;
        ISubAgentChat result;
        lock (this.subAgentsLock)
        {
            if (this.subAgentMap.TryGetValue(agentId, out var racing))
            {
                toDispose = childChat;
                result = racing.Client;
            }
            else
            {
                this.subAgentMap[agentId] = (childChat, chatClient);
                this.parentToolCallIdToAgentId[parentToolCallId] = agentId;
                result = chatClient;
            }
        }

        if (toDispose is not null)
        {
            _ = toDispose.DisposeAsync();
            return result;
        }

        await Task.Factory.StartNew(
            () => { lock (this.subAgentItemsLock) this.subAgentItems.Add(childChat); },
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            this.foregroundScheduler);

        var parentSessionId = this.agentSessionId;
        var childSessionId = childChat.AgentSessionId;

        await this.persistenceStore.StoreAsync(
            new StoreRequestAgent
            {
                Agent = new PersistedAgent
                {
                    AgentSessionId = childSessionId,
                    AgentDefinitionJson = MongoDB.Bson.BsonDocument.Parse(subAgentDefinition.ToJson()),
                },
            },
            cancellationToken);
        await this.request.ConfiguredStore.AddSubAgentLinkAsync(parentSessionId, childSessionId, cancellationToken);

        return result;
    }

    /// <inheritdoc/>
    async Task<SubAgent> ISubAgentTable.Add(AgentChat agentChat)
    {
        // Fix #1152: When a sub-agent is registered via ISubAgentTable.Add (the manual path,
        // used by hosted sub-agents and tests) rather than through AddSubAgent's tool-call flow,
        // its ``agentId`` field is never seeded and AgentId returns "". The UI's
        // NavigateToSubAgent then can't route to it (and RunningSubAgents HTML emits an empty
        // ``data-navigate-agent-id`` attribute). Fall back to AgentSessionId so every registered
        // sub-agent has a stable, non-empty navigation id.
        if (string.IsNullOrEmpty(agentChat.agentId))
        {
            agentChat.agentId = agentChat.AgentSessionId;
            agentChat.PublishInformation();
        }

        var sessionId = new AgentSessionId(agentChat.AgentSessionId);
        var factory = this.request.AgentServices?.RunningAgentChatFactory as IRunningAgentChatFactory;
        var subAgent = new SubAgent(sessionId, agentChat, factory);

        lock (this.queueManager.SyncRoot)
        {
            this.queueManager.ThrowIfViewerClosed();
            lock (this.subAgentsLock)
            {
                if (this.subAgentTableMap.ContainsKey(agentChat.AgentSessionId))
                {
                    throw new InvalidOperationException(
                        $"A sub-agent with session ID '{agentChat.AgentSessionId}' is already registered.");
                }

                this.subAgentTableMap[agentChat.AgentSessionId] = subAgent;
            }
        }

        var publication = Task.Factory.StartNew(
            () => { lock (this.subAgentItemsLock) this.subAgentItems.Add(subAgent); },
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            this.foregroundScheduler);
        _ = this.ObserveSubAgentPublicationAsync(publication);

        await this.request.ConfiguredStore.AddSubAgentLinkAsync(this.agentSessionId, agentChat.AgentSessionId);

        return subAgent;
    }

    private async Task ObserveSubAgentPublicationAsync(Task publication)
    {
        try { await publication.ConfigureAwait(false); }
        catch (Exception error)
        {
            this.logger.LogError(error, "Registered child collection publication failed.");
        }
    }

    public void SetAgentSessionId(string agentSessionId)
    {
        if (string.IsNullOrWhiteSpace(agentSessionId))
        {
            throw new ArgumentException("Agent session id is required.", nameof(agentSessionId));
        }

        if (string.Equals(this.agentSessionId, agentSessionId, StringComparison.Ordinal))
        {
            return;
        }

        this.agentSessionId = agentSessionId;
        this.PublishInformation();

        this.AgentSessionIdChanged?.Invoke(this, agentSessionId);
    }

    internal void SetCompletionState(AgentChatCompletionState state)
        => this.SetCompletionState(state, preserveLastUpdatedAt: false);

    internal void ApplySubAgentLifecycleState(ApplySubAgentStateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var version = Interlocked.Increment(ref this.lifecycleProjectionVersion);
        var state = CopilotSubAgentLifecycleStore.ToCompletionState(request.State);
        _ = Task.Factory.StartNew(
            () =>
            {
                if (version == Volatile.Read(ref this.lifecycleProjectionVersion))
                    this.SetCompletionState(state, preserveLastUpdatedAt: false, request.State);
            },
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            this.foregroundScheduler);
    }

    internal void RequestHostedFollowUp()
    {
        if (this.acceptsUserInput) return;
        var version = Volatile.Read(ref this.lifecycleProjectionVersion);
        _ = Task.Factory.StartNew(async () =>
        {
            Task? previous;
            lock (this.processingStateLock) previous = this.activeTurnCompletion?.Task;
            if (previous is not null) await previous.ConfigureAwait(false);
            if (version == Volatile.Read(ref this.lifecycleProjectionVersion))
                this.ApplySubAgentLifecycleState(new(this.AgentSessionId, CopilotSubAgentLifecycleLayer.Session, "running"));
            this.StartProcessingLoop();
        }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, this.foregroundScheduler).Unwrap();
    }

    /// <summary>
    /// Sets the sub-agent completion-state override.
    /// </summary>
    /// <param name="state">The new completion state.</param>
    /// <param name="preserveLastUpdatedAt">
    /// When <see langword="true"/>, the transition does NOT bump
    /// <see cref="LastUpdatedAt"/>. Used by the restore path so that forcing a persisted
    /// (already-completed) sub-agent to its terminal state on reload does not overwrite the
    /// seeded, persisted last-activity timestamp with the reload time (issue #1140). The event
    /// still fires so UI subscribers (running-item markers) clear as required by #1128.
    /// </param>
    internal void SetCompletionState(
        AgentChatCompletionState state,
        bool preserveLastUpdatedAt,
        string? lifecycleState = null)
    {
        var normalized = lifecycleState ?? (this.subAgentLifecycleState is { } existing
            && CopilotSubAgentLifecycleStore.ToCompletionState(existing) == state ? existing
            : state == AgentChatCompletionState.Running ? "running"
            : state == AgentChatCompletionState.Failed ? "failed"
            : state == AgentChatCompletionState.Unknown ? "unknown" : "completed");
        if (!preserveLastUpdatedAt && this.subAgentLifecycleState != normalized)
            this.QueueLifecyclePersistence(this.agentSessionId, normalized);
        this.subAgentLifecycleState = normalized;
        // #1128: Idempotent — bail if the override is already at the requested state so
        // repeated calls (e.g. from restore + a stray terminal event) don't re-fire the
        // completion notification and cause duplicate UI updates.
        if (this.completionStateOverride == state)
        {
            return;
        }

        this.completionStateOverride = state;
        if (!preserveLastUpdatedAt)
        {
            // #1140: Only stamp lastUpdatedAt for genuine activity-driven state changes.
            this.lastUpdatedAt = this.timeProvider.GetUtcNow().UtcDateTime;
        }

        // #1128: SetCompletionState is the only path that flips a sub-agent to a terminal
        // state on reload (RestoreSubAgentsAsync) and — until now — did not raise the event
        // the UI listens on, so restored sub-agents' pulsating-brain / running markers never
        // cleared. Marshal onto the injected foreground scheduler (#909/#913/#1122
        // invariant) so UI subscribers observe the change on the UI thread.
        _ = Task.Factory.StartNew(
            () => this.CompletionStateChanged?.Invoke(this, EventArgs.Empty),
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            this.foregroundScheduler);
    }

    private void QueueLifecyclePersistence(string childSessionId, string state)
    {
        lock (this.lifecyclePersistenceGate)
        {
            var previous = this.lifecyclePersistence;
            this.lifecyclePersistence = PersistAsync();
            async Task PersistAsync()
            {
                await previous.ConfigureAwait(false);
                await this.persistenceStore.StoreAsync(new()
                {
                    Agent = new()
                    {
                        AgentSessionId = childSessionId, SubAgentLifecycleState = state,
                        LastUpdatedUtc = this.timeProvider.GetUtcNow().UtcDateTime,
                    },
                }).ConfigureAwait(false);
            }
        }
    }

    internal Task WaitForLifecyclePersistenceAsync()
    {
        lock (this.lifecyclePersistenceGate) return this.lifecyclePersistence;
    }

    private async Task RestoreSubAgentsAsync(CancellationToken cancellationToken)
    {
        var childIds = await this.request.ConfiguredStore.ReadSubAgentChildIdsAsync(
            this.agentSessionId, cancellationToken);

        if (childIds.Count == 0)
        {
            return;
        }

        // Fix #1109: RunningAgentChatFactory is mandatory. The previous null-tolerant warn-and-skip
        // branch let restored sub-agents silently vanish and then leak their output into the parent
        // transcript (issue #1110). Fail fast with a clear message.
        var factory = this.request.AgentServices?.RunningAgentChatFactory as IRunningAgentChatFactory
            ?? throw new InvalidOperationException(
                $"Cannot restore {childIds.Count} sub-agent(s): AgentServices.RunningAgentChatFactory " +
                "is required but was not supplied. AgentChatFactory.WithSelfAsFactory injects itself " +
                "for chats created through the factory; construct this chat through IAgentChatFactory " +
                "or supply an explicit RunningAgentChatFactory in AgentServices.");

        var stubs = childIds.Select(childId => new SubAgent(childId, factory)).ToArray();

        cancellationToken.ThrowIfCancellationRequested();
        foreach (var stub in stubs)
        {
            var persisted = await this.request.ConfiguredStore.RestoreAsync(
                new RestoreRequest { AgentSessionId = stub.SessionId.Value }, cancellationToken);
            var state = persisted?.SubAgentLifecycleState;
            if (state is null) stub.SetRestoredCompletionState(AgentChatCompletionState.Succeeded);
            else stub.SetRestoredLifecycleState(state == "running" ? "unknown" : state);
            stub.LifecycleObservedAt = persisted?.LastUpdatedUtc is { } updated
                ? new DateTimeOffset(DateTime.SpecifyKind(updated, DateTimeKind.Utc)) : null;
            stub.PersistLifecycleState = value => this.QueueLifecyclePersistence(stub.SessionId.Value, value);
        }

        lock (this.subAgentsLock)
        {
            foreach (var stub in stubs)
            {
                this.subAgentTableMap[stub.SessionId.Value] = stub;
            }
        }

        // RestoreSubAgentsAsync is invoked by RunSessionInitAsync on the foreground scheduler.
        // Publish the complete prepared snapshot here rather than queuing detached Add operations:
        // once AgentChat.CreateAsync completes, SubAgents is authoritative and no stale callback can
        // mutate it after cancellation, disposal, or replacement.
        foreach (var stub in stubs)
        {
            lock (this.subAgentItemsLock) this.subAgentItems.Add(stub);
            this.copilotSdkClient?.RegisterRestoredSubAgent(stub);
        }
    }

    /// <summary>
    /// Completes when initialization has atomically published the restored session and child-chat
    /// state, or preserves the initialization failure/cancellation. Consumers that receive an
    /// instance through the construction hook can use this as the lifecycle handshake. This is the
    /// same task returned by <see cref="CreateAsync(InternalCreateAgentChatRequest, Action{AgentChat}?)"/>
    /// rather than a separately faultable readiness signal.
    /// </summary>
    internal Task RestoreCompleted => this.creationTask ?? Task.CompletedTask;

    private static AgentChatHistoryItem[] PrepareInitialHistory(
        IReadOnlyList<ChatMessage> initialMessages,
        CancellationToken cancellationToken)
    {
        var history = new AgentChatHistoryItem[initialMessages.Count];
        for (var index = 0; index < initialMessages.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = initialMessages[index];
            history[index] = new AgentChatHistoryItem
            {
                Role = message.Role,
                Contents = message.Contents.ToArray(),
                Timestamp = message.CreatedAt,
                AssistantRunId = message.AdditionalProperties?.TryGetValue(
                    StreamingPersistenceMiddleware.AssistantRunIdProperty, out var runId) == true
                    ? runId?.ToString() : null,
                DocumentOrigin = AgentDocumentOrigin.Read(message),
            };
        }
        return history;
    }

    public async ValueTask DisposeAsync()
    {
        await this.DisposeAsyncCore(markTerminal: true, propagateExistingFailure: false).ConfigureAwait(false);
    }

    public async Task TerminateAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await this.cts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref this.disposeStarted) != 0)
        {
        }
        AgentChat[] children;
        lock (this.subAgentsLock)
            children = this.subAgentMap.Values.Select(value => value.Chat)
                .Concat(this.subAgentTableMap.Values.Select(value => value.AgentChat).OfType<AgentChat>())
                .Where(child => !ReferenceEquals(child, this)).Distinct().ToArray();
        Exception? descendantFailure = null;
        try
        {
            await Task.WhenAll(children.Select(child => child.TerminateAsync(ct))).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            descendantFailure = error;
        }

        Exception? cleanupFailure = null;
        try
        {
            await this.DisposeAsyncCore(markTerminal: descendantFailure is null).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            cleanupFailure = error;
        }

        if (descendantFailure is null)
        {
            if (cleanupFailure is not null)
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            return;
        }

        if (cleanupFailure is not null)
            throw new AggregateException(descendantFailure, cleanupFailure);
        ExceptionDispatchInfo.Capture(descendantFailure).Throw();
    }

    private async ValueTask DisposeAsyncCore(bool markTerminal, bool propagateExistingFailure = true)
    {
        if (Interlocked.Exchange(ref this.disposeStarted, 1) != 0)
        {
            await this.disposalFinished.Task.ConfigureAwait(propagateExistingFailure
                ? ConfigureAwaitOptions.None
                : ConfigureAwaitOptions.SuppressThrowing);
            return;
        }

        await this.CompleteDisposalAsync(awaitCreation: true, markTerminal).ConfigureAwait(false);
    }

    private async Task CompleteDisposalAsync(bool awaitCreation, bool markTerminal)
    {
        try
        {
            await this.DisposeCoreAsync(awaitCreation).ConfigureAwait(false);
            if (markTerminal)
                Volatile.Write(ref this.disposalCompleted, 1);
            this.disposalFinished.TrySetResult();
        }
        catch (Exception error)
        {
            this.disposalFinished.TrySetException(error);
            await this.disposalFinished.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
    }

    private readonly TaskCompletionSource disposalFinished =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task DisposeCoreAsync(bool awaitCreation)
    {
        var failures = new List<Exception>();
        this.commonInputQueues.Dispose();

        if (this.modelClient is not null)
        {
            this.modelClient.ModelChanged -= this.OnModelChanged;
        }

        // Let an in-flight turn consume its terminal update before cancelling the stream token.
        // The bound preserves prompt disposal when a provider never reports completion.
        Task? activeTurn;
        lock (this.processingStateLock)
        {
            activeTurn = this.activeTurnCompletion?.Task;
        }

        if (!this.cts.IsCancellationRequested && activeTurn is { IsCompleted: false })
        {
            try
            {
                await activeTurn.WaitAsync(DisposeDrainTimeout, this.disposalTimeProvider);
            }
            catch (TimeoutException)
            {
            }
        }

        try
        {
            await this.cts.CancelAsync();
        }
        catch (Exception error)
        {
            failures.Add(error);
        }
        try
        {
            if (awaitCreation && this.creationTask is { } creation)
            {
                await creation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        catch (Exception error)
        {
            failures.Add(error);
        }
        try
        {
            await this.processTask;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        await this.initialization.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Task[] pendingServers;
        lock (this.toolsLock)
            pendingServers = this.mcpInitializationTasks.Values.ToArray();
        await Task.WhenAll(pendingServers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try { await this.WaitForNotePublicationsAsync().ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        this.cts.Dispose();
        List<IAsyncDisposable> resourcesToDispose;
        lock (this.ownedResourcesLock)
        {
            resourcesToDispose = [.. this.ownedResources];
            this.ownedResources.Clear();
        }

        foreach (var resource in resourcesToDispose)
        {
            try
            {
                await resource.DisposeAsync();
            }
            catch (Exception error)
            {
                failures.Add(error);
            }
        }

        List<AgentChat> childChats;
        lock (this.subAgentsLock)
        {
            childChats = [.. this.subAgentMap.Values.Select(static v => v.Chat)];
            this.subAgentMap.Clear();
        }

        foreach (var childChat in childChats)
        {
            try
            {
                await childChat.DisposeAsync();
            }
            catch (Exception error)
            {
                failures.Add(error);
            }
        }

        try { await this.WaitForLifecyclePersistenceAsync().ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        if (failures.Count != 0)
        {
            throw new AggregateException("Agent chat resource cleanup failed.", failures);
        }
    }

    private void OnModelChanged(object? sender, EventArgs eventArgs)
    {
        this.PublishInformation();
        this.ModelChanged?.Invoke(this, EventArgs.Empty);
    }

    // Drains a conflator while suppressing coalesce faults so a secondary failure during teardown
    // cannot mask the cancellation or provider error already being handled.
    private static async Task DrainQuietlyAsync(PartialResponseConflator conflator)
    {
        try
        {
            await conflator.DrainAsync();
        }
        catch
        {
        }
    }

    internal long StreamingAcceptedUpdates { get; private set; }
    internal StreamingPersistenceMiddleware? StreamingPersistence => this.client as StreamingPersistenceMiddleware;
    internal Func<Task>? BeforeStreamingBatchCaptureAsync { get; set; }
    internal Func<Task>? AfterStreamingUpdateAcceptedAsync { get; set; }
    internal long StreamingContentVisits { get; private set; }
    private long streamingCapturedInputBytes;
    internal long StreamingCapturedInputBytes => Volatile.Read(ref this.streamingCapturedInputBytes);
    private long streamingFullViewMaterializations;
    internal long StreamingFullViewMaterializations => Volatile.Read(ref this.streamingFullViewMaterializations);

    // The single consumer advances only newly accepted, owned updates. Immutable append views
    // retain old message contents without copying the growing call prefix on each provider tick.
    private sealed class PartialResponseConflator
    {
        private readonly AgentChat owner;
        private readonly AgentChatRunningItem runningItem;
        private readonly string assistantRunId;
        private readonly TaskScheduler foregroundScheduler;
        private readonly Queue<(AgentResponseUpdate? Update, AgentChatHistoryItem? Interstitial, bool DiagnosticFallback)> updates = new();
        private readonly AgentResponseUpdateCoalescer.Accumulator accumulator;
        private readonly object gate = new();
        private long version;
        private long processedVersion;
        private bool workerRunning;
        private Task worker = Task.CompletedTask;
        private AgentChatHistoryItem? placeholder;
        private MessageOccurrence placeholderOccurrence;
        private long revision;
        private bool lastIsToolResult;
        private int promotedCount;
        private bool hasDiagnostic;

        private readonly AgentDocumentOrigin documentOrigin;

        public PartialResponseConflator(AgentChat owner, AgentChatRunningItem runningItem, string assistantRunId)
        {
            this.owner = owner;
            this.runningItem = runningItem;
            this.assistantRunId = assistantRunId;
            this.foregroundScheduler = owner.foregroundScheduler;
            runningItem.AssistantRunId = this.assistantRunId;
            this.documentOrigin = new AgentDocumentOrigin(owner.DocumentWorkingDirectory, owner.IsLocalDocumentFileSystem,
                owner.DocumentOwnerProfileId, Environment.MachineName);
            this.accumulator = new(owner.timeProvider, item => item.AssistantRunId is null && item.Role != ChatRole.User
                ? item with { AssistantRunId = this.assistantRunId, DocumentOrigin = this.documentOrigin }
                : item, () => Interlocked.Increment(ref owner.streamingFullViewMaterializations));
            if (runningItem.Items.Count == 1 && runningItem.Items[0].Role == ChatRole.Assistant &&
                runningItem.Items[0].Contents.Count == 0)
            {
                this.placeholder = runningItem.Items[0];
                this.placeholderOccurrence = runningItem.OwnedItems.OccurrenceAt(0);
                this.accumulator.ReserveNextMessage(this.placeholderOccurrence);
            }
            (owner.client as StreamingPersistenceMiddleware)?.SetAssistantRunId(this.assistantRunId, this.documentOrigin);
        }

        public void Notify(AgentResponseUpdate update)
        {
            var captured = AgentChatPayloadCapture.Capture(update);
            Interlocked.Add(ref this.owner.streamingCapturedInputBytes, captured.Bytes);
            this.Enqueue(captured.Value, null, diagnosticFallback: false);
        }

        /// <summary>
        /// Records a steering message to appear at the current update-count boundary in the
        /// running item. Steering injected at update N will appear after the items coalesced
        /// from updates 0..N-1 and before those from N onwards — i.e. at the tool-result boundary
        /// where it was sent to the agent.
        /// </summary>
        internal void InjectInterstitialAfterCurrentUpdates(AgentChatHistoryItem item)
            => this.Enqueue(null, AgentChatPayloadCapture.CaptureMessage(item).Value, diagnosticFallback: false);

        internal void InjectTerminalDiagnostic(AgentChatHistoryItem item)
            => this.Enqueue(null, AgentChatPayloadCapture.CaptureMessage(item with
            {
                AssistantRunId = this.assistantRunId, DocumentOrigin = this.documentOrigin,
            }).Value, diagnosticFallback: true);

        private void Enqueue(AgentResponseUpdate? update, AgentChatHistoryItem? interstitial, bool diagnosticFallback)
        {
            lock (this.gate)
            {
                this.updates.Enqueue((update, interstitial, diagnosticFallback));
                this.version++;
                if (!this.workerRunning)
                {
                    this.workerRunning = true;
                    this.worker = Task.Run(this.RunWorkerAsync);
                }
            }
        }

        // Awaited after the producer loop ends. Processes any final stable items that were not yet
        // promoted during the streaming worker loop, then clears the running item so CompleteRunningItem
        // finds an empty Items collection and avoids re-adding already-promoted items to History.
        public async Task DrainAsync()
        {
            Task workerTask;
            lock (this.gate)
            {
                workerTask = this.worker;
            }

            await workerTask;
            await this.owner.History.WaitForProjectionCapacityAsync().WaitAsync(this.owner.cts.Token);

            // After the worker finishes all queued versions, the last active item (if any) is now
            // stable. Promote remaining items and clear the running item.
            var finalItems = this.placeholder is null || this.accumulator.Items.Count == 0
                ? this.accumulator.Items.ToArray()
                : [.. this.accumulator.Items, this.placeholder];
            if (this.promotedCount < finalItems.Length)
            {
                var toPromote = finalItems[this.promotedCount..];
                await this.owner.RunOnForegroundAsync(
                    () =>
                    {
                        using var batch = AgentChatProjectionBatch.Begin();
                        this.owner.PromoteItemsToHistory(this.runningItem, toPromote, this.promotedCount);
                        this.owner.UpdateRunningItem(this.runningItem, []);
                        return Task.CompletedTask;
                    },
                    CancellationToken.None, this.owner.cts.Token);
                this.promotedCount = finalItems.Length;
                await this.owner.History.WaitForProjectionCapacityAsync().WaitAsync(this.owner.cts.Token);
            }

            await this.owner.RunOnForegroundAsync(
                () =>
                {
                    this.owner.UpdateRunningItem(this.runningItem, []);
                    return Task.CompletedTask;
                }, CancellationToken.None, this.owner.cts.Token);
            await this.owner.History.WaitForProjectionCapacityAsync().WaitAsync(this.owner.cts.Token);
        }

        private async Task RunWorkerAsync()
        {
            while (true)
            {
                if (this.owner.BeforeStreamingBatchCaptureAsync is { } beforeCapture)
                    await beforeCapture().ConfigureAwait(false);
                (AgentResponseUpdate? Update, AgentChatHistoryItem? Interstitial, bool DiagnosticFallback)[] pending;
                long targetVersion;
                lock (this.gate)
                {
                    if (this.processedVersion == this.version)
                    {
                        this.workerRunning = false;
                        return;
                    }

                    targetVersion = this.version;
                    pending = this.updates.ToArray();
                    this.updates.Clear();
                }

                var changes = await Task.Run(() =>
                {
                    var changed = new List<RunningMessageDelta>();
                    foreach (var (update, interstitial, diagnosticFallback) in pending)
                    {
                        if (diagnosticFallback && this.hasDiagnostic) continue;
                        if (diagnosticFallback) this.lastIsToolResult = false;
                        if (update is not null)
                            this.lastIsToolResult = update.Contents.OfType<ToolResultContent>().Any();
                        var delta = interstitial is not null
                            ? this.accumulator.AppendItem(interstitial)
                            : this.accumulator.Append(update!);
                        if (delta is not null)
                        {
                            this.hasDiagnostic |= delta.Item?.Role == AgentChatHistoryItem.DiagnosticChatRole;
                            if (delta.Kind == RunningMessageChangeKind.Append && this.placeholder is not null)
                            {
                                delta = delta with { Kind = RunningMessageChangeKind.Replace };
                                this.placeholder = null;
                            }
                            changed.Add(delta);
                        }
                    }
                    if (this.lastIsToolResult && this.placeholder is null)
                    {
                        this.placeholderOccurrence = this.accumulator.ReserveNextMessage();
                        this.placeholder = new AgentChatHistoryItem
                        {
                            Role = ChatRole.Assistant,
                            AssistantRunId = this.assistantRunId,
                            DocumentOrigin = this.documentOrigin,
                            Timestamp = this.owner.timeProvider.GetUtcNow(),
                        };
                        changed.Add(new(this.placeholderOccurrence, RunningMessageChangeKind.Append,
                            this.accumulator.Items.Count, -1, this.placeholder, []));
                    }
                    else if (!this.lastIsToolResult && this.placeholder is not null)
                    {
                        changed.Add(new(this.placeholderOccurrence, RunningMessageChangeKind.Remove,
                            this.accumulator.Items.Count, -1, null, []));
                        this.placeholder = null;
                        this.accumulator.RetireReservedMessage();
                    }
                    return changed;
                });
                this.owner.StreamingAcceptedUpdates += pending.Count(item => item.Update is not null);
                this.owner.StreamingContentVisits += pending.Sum(item => item.Update?.Contents.Count ?? 0);

                // A role/author/message or steering boundary seals a segment. A tool result alone
                // does not seal a same-message segment which a subsequent provider delta can extend.
                var stableCount = this.accumulator.StableCount;
                var toPromote = stableCount > this.promotedCount
                    ? this.accumulator.Items.Skip(this.promotedCount).Take(stableCount - this.promotedCount).ToArray() : [];
                var envelope = new RunningDeltaEnvelope(this.revision, ++this.revision, changes);

                // Keep the full assistant run visible in the running region even when its stable
                // prefix is already in History. The HTML projection suppresses that prefix in
                // History until the run ends, so tool groups never split across DOM containers.
                await this.owner.History.WaitForProjectionCapacityAsync().WaitAsync(this.owner.cts.Token);
                await this.owner.RunOnForegroundAsync(
                    () =>
                    {
                        using var batch = AgentChatProjectionBatch.Begin();
                        this.owner.runningItemOperations.ApplyDeltas(this.runningItem, envelope);
                        this.owner.PromoteItemsToHistory(this.runningItem, toPromote, this.promotedCount);
                        return Task.CompletedTask;
                    },
                    CancellationToken.None, this.owner.cts.Token);
                this.promotedCount = Math.Max(this.promotedCount, stableCount);
                await this.owner.History.WaitForProjectionCapacityAsync().WaitAsync(this.owner.cts.Token);

                lock (this.gate)
                {
                    this.processedVersion = targetVersion;
                }
            }
        }

        internal static bool AreStructurallyEqual(AgentChatHistoryItem a, AgentChatHistoryItem b)
        {
            if (!string.Equals(a.Role.Value, b.Role.Value, StringComparison.Ordinal))
            {
                return false;
            }

            var ac = a.Contents;
            var bc = b.Contents;
            if (ac.Count != bc.Count)
            {
                return false;
            }

            for (var i = 0; i < ac.Count; i++)
            {
                if (!AreContentsEqual(ac[i], bc[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool AreContentsEqual(AIContent a, AIContent b)
        {
            if (a.GetType() != b.GetType())
            {
                return false;
            }

            return (a, b) switch
            {
                (TextContent ta, TextContent tb) => ta.Text == tb.Text,
                (TextReasoningContent ra, TextReasoningContent rb) => ra.Text == rb.Text,
                // Coalescing retains the original tool contents for stable updates. IDs/names
                // are not payload versions: a new tool content must reach the renderer.
                (FunctionCallContent, FunctionCallContent) => ReferenceEquals(a, b),
                (FunctionResultContent, FunctionResultContent) => ReferenceEquals(a, b),
                (ErrorContent ea, ErrorContent eb) => ea.Message == eb.Message,
                _ => false,
            };
        }
    }

    private async Task RunProcessLoopAsync(
        CancellationToken cancellationToken)
    {
        // Keep input queueing responsive while MCP authentication/discovery runs in the background,
        // but wait for required custom toolsets before dispatching a model turn.
        await this.requiredToolInitialization.WaitAsync(cancellationToken);
        var currentSession = this.GetSession();
        using var queueStateSignal = new SemaphoreSlim(0);
        void OnQueueStateChanged(object? sender, AgentInputQueueManager.QueueStateChangedEventArgs e)
            => queueStateSignal.Release();
        this.queueManager.QueueStateChanged += OnQueueStateChanged;

        List<ChatMessage> chatMessagesToSubmit = new List<ChatMessage>();
        List<AgentInputTurnCompletion> turnCompletions = new List<AgentInputTurnCompletion>();

        try
        {
            this.isBusy = true;
            while (!cancellationToken.IsCancellationRequested
                   && Volatile.Read(ref this.disposeStarted) == 0)
            {
                chatMessagesToSubmit.Clear();
                turnCompletions.Clear();
                while (chatMessagesToSubmit.Count == 0)
                {
                    while(this.queueManager.TryDequeueNextImmediateOrQueued(
                        out var agentInputItem))
                    {
                        if (agentInputItem.ResetSession != null)
                        {
                            this.SetSession(agentInputItem.ResetSession);
                            currentSession = this.GetSession();
                        }
                        chatMessagesToSubmit.AddRange(agentInputItem.Messages ?? Array.Empty<ChatMessage>());
                        if (agentInputItem.TurnCompletion is { } turnCompletion)
                        {
                            turnCompletions.Add(turnCompletion);
                        }
                    }

                    if (chatMessagesToSubmit.Count == 0)
                    {
                        this.queueManager.CompleteDequeuedWork();
                        await queueStateSignal.WaitAsync(cancellationToken);
                    }
                }

                this.AppendUserMessagesToHistory(chatMessagesToSubmit);

                // A fresh per-run cancellation source (linked to the loop token) is what InterruptAsync()
                // cancels. Publish it before creating the running item because creating that item
                // synchronously notifies observers; an interrupt from that notification must not be
                // lost before the provider read starts.
                var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var activeTurnCompletion =
                    new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (this.processingStateLock)
                {
                    this.activeRunCancellation = runCancellation;
                    this.activeTurnCompletion = activeTurnCompletion;
                }

                AgentChatRunningItem? currentPartialTextResponseItem = null;
                IAsyncEnumerator<AgentResponseUpdate>? providerEnumerator = null;
                Task<bool>? pendingMoveNext = null;
                Task<bool>? abandonedMoveNext = null;
                PartialResponseConflator? partialResponses = null;
                try
                {
                    var assistantRunId = Guid.NewGuid().ToString("n");
                    currentPartialTextResponseItem = this.CreateRunningItem([
                        new AgentChatHistoryItem
                        {
                            Role = ChatRole.Assistant,
                            Timestamp = this.timeProvider.GetUtcNow(),
                            AssistantRunId = assistantRunId,
                        }]);

                    partialResponses = new PartialResponseConflator(
                        this,
                        currentPartialTextResponseItem
                            ?? throw new InvalidOperationException("Running item was unexpectedly null while starting a run."),
                        assistantRunId);

                    lock (this.steeringLock)
                    {
                        this.activeConflator = partialResponses;
                    }

                    providerEnumerator = this.StartRun(
                            chatMessagesToSubmit.ToArray(),
                            currentSession,
                            runCancellation.Token)
                        .GetAsyncEnumerator(runCancellation.Token);

                    while (true)
                    {
                        // Race each provider read against the interrupt token so a Ctrl+Break stops the
                        // loop promptly even if the provider/framework is slow to observe cancellation
                        // (for example while flushing end-of-run persistence).
                        pendingMoveNext = providerEnumerator.MoveNextAsync().AsTask();
                        if (await WasCanceledBeforeCompletingAsync(pendingMoveNext, runCancellation.Token))
                        {
                            abandonedMoveNext = pendingMoveNext;
                            pendingMoveNext = null;
                            foreach (var turnCompletion in turnCompletions)
                            {
                                turnCompletion.MarkProviderReadAbandoned();
                            }
                            throw new OperationCanceledException(runCancellation.Token);
                        }

                        var hasNext = await pendingMoveNext;
                        pendingMoveNext = null;
                        if (!hasNext)
                        {
                            break;
                        }

                        this.AccumulateUsage(providerEnumerator.Current);
                        partialResponses.Notify(providerEnumerator.Current);
                        if (this.AfterStreamingUpdateAcceptedAsync is { } accepted)
                            await accepted().ConfigureAwait(false);
                    }

                    // Flush the final accumulated frame (intermediate frames may have been skipped).
                    await partialResponses.DrainAsync();
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The user interrupted the active run (Ctrl+Break). Record an "interrupted"
                    // diagnostic message after whatever partial content had already streamed in.
                    var runningItem = currentPartialTextResponseItem
                        ?? throw new InvalidOperationException("Running item was unexpectedly null while handling an interruption.");

                    // Drain first so no in-flight coalesce applies a frame after the diagnostic below.
                    if (partialResponses is not null)
                    {
                        await DrainQuietlyAsync(partialResponses);
                    }

                    var interruptedItems = runningItem.Items
                        // Snapshot before iterating: the foreground scheduler may still have an
                        // in-flight SyncItems call on runningItem.Items that would cause
                        // "Collection was modified" if we enumerate without a snapshot.
                        .ToArray()
                        .Concat([
                            new AgentChatHistoryItem
                            {
                                Role = AgentChatHistoryItem.DiagnosticChatRole,
                                Contents = [new TextContent("Interrupted by user.")],
                                IsTransient = true,
                                Timestamp = this.timeProvider.GetUtcNow(),
                            },
                        ])
                        .ToArray();

                    this.UpdateRunningItem(runningItem, interruptedItems);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    var runningItem = currentPartialTextResponseItem
                        ?? throw new InvalidOperationException("Running item was unexpectedly null while handling a provider error.");

                    // Preserve every legitimately streamed update before appending the terminal
                    // provider diagnostic. Without this drain, a transport close/timeout can win
                    // the race with the conflator and discard the final partial response (#1594).
                    if (partialResponses is not null)
                    {
                        await DrainQuietlyAsync(partialResponses);
                    }

                    var errorItems = runningItem.Items
                        // Snapshot before iterating: same concurrent-modification risk as in
                        // the interrupt path above.
                        .ToArray()
                        .Concat([
                            new AgentChatHistoryItem
                            {
                                Role = AgentChatHistoryItem.DiagnosticChatRole,
                                Contents = [new ErrorContent($"Provider error: {ex}")],
                                IsTransient = true,
                                Timestamp = this.timeProvider.GetUtcNow(),
                            },
                        ])
                        .ToArray();

                    this.UpdateRunningItem(runningItem, errorItems);
                }
                finally
                {
                    try
                    {
                        lock (this.processingStateLock)
                        {
                            if (ReferenceEquals(this.activeRunCancellation, runCancellation))
                            {
                                this.activeRunCancellation = null;
                            }
                        }

                        // Clean up the provider enumerator and run CTS in the background so a provider stuck
                        // on a canceled read cannot block the agent. The in-flight read is observed before
                        // disposing to honor the async-enumerator contract.
                        var providerCleanup = CleanUpRunAsync(
                            providerEnumerator,
                            abandonedMoveNext,
                            runCancellation);
                        lock (this.processingStateLock)
                        {
                            this.providerCleanupTasks.RemoveAll(task => task.IsCompletedSuccessfully);
                            this.providerCleanupTasks.Add(providerCleanup);
                        }

                        lock (this.steeringLock)
                        {
                            this.activeConflator = null;
                        }

                        foreach (var turnCompletion in turnCompletions)
                        {
                            // Claim the terminal ordering before publishing RunningItems removal. The
                            // settlement is completed below only after history has been projected.
                            turnCompletion.ClaimTerminal();
                        }

                        if (currentPartialTextResponseItem is not null)
                        {
                            this.CompleteRunningItem(currentPartialTextResponseItem);
                        }

                        foreach (var turnCompletion in turnCompletions)
                        {
                            turnCompletion.CompleteAfter(providerCleanup);
                        }
                    }
                    finally
                    {
                        this.queueManager.CompleteDequeuedWork();
                        activeTurnCompletion.TrySetResult();
                        lock (this.processingStateLock)
                        {
                            if (ReferenceEquals(this.activeTurnCompletion, activeTurnCompletion))
                            {
                                this.activeTurnCompletion = null;
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            this.queueManager.QueueStateChanged -= OnQueueStateChanged;
            lock (this.processingStateLock)
            {
                this.isBusy = false;
                this.processingStarted = false;
                this.activeRunCancellation = null;
            }
        }
    }

    private async Task RunHostedProcessLoopAsync(
        CancellationToken cancellationToken)
    {
        var projectionVersion = Volatile.Read(ref this.lifecycleProjectionVersion);
        var activeTurnCompletion =
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (this.processingStateLock)
        {
            this.activeTurnCompletion = activeTurnCompletion;
        }

        var currentSession = this.GetSession();
        AgentChatRunningItem? runningItem = null;
        PartialResponseConflator? partialResponses = null;
        Exception? terminalFailure = null;
        try
        {
            var assistantRunId = Guid.NewGuid().ToString("n");
            runningItem = this.CreateRunningItem([
                new AgentChatHistoryItem
                {
                    Role = ChatRole.Assistant,
                    Timestamp = this.timeProvider.GetUtcNow(),
                    AssistantRunId = assistantRunId,
                }]);

            partialResponses = new PartialResponseConflator(
                this,
                runningItem,
                assistantRunId);

            lock (this.steeringLock)
            {
                this.activeConflator = partialResponses;
            }

            var providerEnumerator = this.StartRun(
                    [],
                    currentSession,
                    cancellationToken)
                .GetAsyncEnumerator(cancellationToken);

            try
            {
                while (await providerEnumerator.MoveNextAsync())
                {
                    this.AccumulateUsage(providerEnumerator.Current);
                    partialResponses.Notify(providerEnumerator.Current);
                    if (this.AfterStreamingUpdateAcceptedAsync is { } accepted)
                        await accepted().ConfigureAwait(false);
                }
            }
            finally
            {
                await DisposeProviderEnumeratorAsync(providerEnumerator);
            }

            await partialResponses.DrainAsync();
            if (projectionVersion == Volatile.Read(ref this.lifecycleProjectionVersion))
                this.SetCompletionState(AgentChatCompletionState.Succeeded);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            if (projectionVersion == Volatile.Read(ref this.lifecycleProjectionVersion))
                this.SetCompletionState(AgentChatCompletionState.Failed, preserveLastUpdatedAt: false, "cancelled");
        }
        catch (Exception ex)
        {
            terminalFailure = ex;
            if (partialResponses is not null)
            {
                partialResponses.InjectTerminalDiagnostic(new()
                {
                    Role = AgentChatHistoryItem.DiagnosticChatRole,
                    Contents = [new ErrorContent($"Hosted sub-agent error: {ex.Message}")],
                    IsTransient = true,
                    Timestamp = this.timeProvider.GetUtcNow(),
                });
            }

            if (projectionVersion == Volatile.Read(ref this.lifecycleProjectionVersion))
                this.SetCompletionState(AgentChatCompletionState.Failed);
        }
        finally
        {
            List<Exception> cleanupFailures = [];
            if (partialResponses is not null)
            {
                try { await partialResponses.DrainAsync(); }
                catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested
                    && error.CancellationToken == cancellationToken) { }
                catch (Exception error) { cleanupFailures.Add(error); }
            }

            lock (this.steeringLock)
            {
                if (ReferenceEquals(this.activeConflator, partialResponses))
                {
                    this.activeConflator = null;
                }
            }

            if (runningItem is not null)
            {
                try { this.CompleteRunningItem(runningItem); }
                catch (Exception error) { cleanupFailures.Add(error); }
            }

            lock (this.processingStateLock)
            {
                this.isBusy = false;
                this.processingStarted = false;
                if (ReferenceEquals(this.activeTurnCompletion, activeTurnCompletion))
                {
                    this.activeTurnCompletion = null;
                }
            }

            if (cleanupFailures.Count != 0)
            {
                if (terminalFailure is not null) cleanupFailures.Insert(0, terminalFailure);
                var failure = new AggregateException("Hosted tail publication or retirement failed.", cleanupFailures);
                activeTurnCompletion.TrySetException(failure);
                throw failure;
            }
            activeTurnCompletion.TrySetResult();
        }
    }

    /// <summary>
    /// Cleans up a run's provider enumerator and cancellation source in the background. The in-flight
    /// read (if any) is awaited first so the enumerator is never disposed while a <c>MoveNextAsync</c>
    /// is still running; doing this in the background means a provider stuck on a canceled read cannot
    /// block the agent loop or an interrupt. If both the read and disposal fail, the read remains the
    /// primary exception and the disposal failure is attached under
    /// <see cref="SecondaryProviderCleanupExceptionDataKey"/>.
    /// </summary>
    internal static async Task CleanUpRunAsync(
        IAsyncEnumerator<AgentResponseUpdate>? providerEnumerator,
        Task<bool>? pendingMoveNext,
        CancellationTokenSource runCancellation)
    {
        Exception? providerReadException = null;
        Exception? providerDisposalException = null;
        try
        {
            if (pendingMoveNext is not null)
            {
                await ((Task)pendingMoveNext).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (pendingMoveNext.IsFaulted)
                {
                    providerReadException = UnwrapTaskException(pendingMoveNext);
                }
            }

            if (providerEnumerator is not null)
            {
                providerDisposalException =
                    await DisposeProviderEnumeratorAsync(providerEnumerator).ConfigureAwait(false);
            }
        }
        finally
        {
            runCancellation.Dispose();
        }

        if (providerReadException is not null)
        {
            if (providerDisposalException is not null)
            {
                providerReadException.Data[SecondaryProviderCleanupExceptionDataKey] =
                    providerDisposalException;
            }

            ExceptionDispatchInfo.Capture(providerReadException).Throw();
        }

        if (providerDisposalException is not null)
        {
            ExceptionDispatchInfo.Capture(providerDisposalException).Throw();
        }
    }

    private static async Task<Exception?> DisposeProviderEnumeratorAsync(
        IAsyncEnumerator<AgentResponseUpdate> providerEnumerator)
    {
        var disposalTask = DisposeProviderEnumeratorCoreAsync(providerEnumerator);
        await disposalTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (disposalTask.IsCanceled || disposalTask.IsCompletedSuccessfully)
        {
            return null;
        }

        var exception = UnwrapTaskException(disposalTask);
        return exception is NotSupportedException or OperationCanceledException
            ? null
            : exception;
    }

    private static async Task DisposeProviderEnumeratorCoreAsync(
        IAsyncEnumerator<AgentResponseUpdate> providerEnumerator)
    {
        await providerEnumerator.DisposeAsync();
    }

    private static Exception UnwrapTaskException(Task task)
    {
        var aggregate = task.Exception
            ?? throw new InvalidOperationException("A faulted task did not expose its exception.");
        return aggregate.InnerExceptions.Count == 1
            ? aggregate.InnerException!
            : aggregate;
    }

    internal void AccumulateUsage(AgentResponseUpdate update)
    {
        var inputTokenCountToAdd = 0L;
        var outputTokenCountToAdd = 0L;
        var cacheReadTokenCountToAdd = 0L;
        var cacheWriteTokenCountToAdd = 0L;
        var reasoningTokenCountToAdd = 0L;
        var costMicroUsdToAdd = 0L;
        var hasInputTokenCount = false;
        var hasOutputTokenCount = false;
        var hasCacheReadTokenCount = false;
        var hasCacheWriteTokenCount = false;
        var hasReasoningTokenCount = false;
        var hasCost = false;

        foreach (var usageContent in update.Contents.OfType<UsageContent>())
        {
            if (usageContent.Details.InputTokenCount is long inputTokenCount)
            {
                inputTokenCountToAdd += inputTokenCount;
                hasInputTokenCount = true;
            }

            if (usageContent.Details.OutputTokenCount is long outputTokenCount)
            {
                outputTokenCountToAdd += outputTokenCount;
                hasOutputTokenCount = true;
            }

            var additionalCounts = usageContent.Details.AdditionalCounts;
            if (additionalCounts is not null)
            {
                if (additionalCounts.TryGetValue(CopilotSdkStreamAdapter.CacheReadTokensCountName, out var cacheRead))
                {
                    cacheReadTokenCountToAdd += cacheRead;
                    hasCacheReadTokenCount = true;
                }

                if (additionalCounts.TryGetValue(CopilotSdkStreamAdapter.CacheWriteTokensCountName, out var cacheWrite))
                {
                    cacheWriteTokenCountToAdd += cacheWrite;
                    hasCacheWriteTokenCount = true;
                }

                if (additionalCounts.TryGetValue(CopilotSdkStreamAdapter.ReasoningTokensCountName, out var reasoning))
                {
                    reasoningTokenCountToAdd += reasoning;
                    hasReasoningTokenCount = true;
                }

                if (additionalCounts.TryGetValue(CopilotSdkStreamAdapter.CostMicroUsdCountName, out var costMicroUsd))
                {
                    costMicroUsdToAdd += costMicroUsd;
                    hasCost = true;
                }
            }
        }

        var previousInputTokenCount = this.TotalInputTokenCount;
        var previousOutputTokenCount = this.TotalOutputTokenCount;
        var previousCacheReadTokenCount = this.TotalCacheReadTokenCount;
        var previousCacheWriteTokenCount = this.TotalCacheWriteTokenCount;
        var previousReasoningTokenCount = this.TotalReasoningTokenCount;
        var previousCostMicroUsd = this.TotalSessionCostMicroUsd;

        if (hasInputTokenCount)
        {
            this.TotalInputTokenCount = (this.TotalInputTokenCount ?? 0L) + inputTokenCountToAdd;
        }

        if (hasOutputTokenCount)
        {
            this.TotalOutputTokenCount = (this.TotalOutputTokenCount ?? 0L) + outputTokenCountToAdd;
        }

        if (hasCacheReadTokenCount)
        {
            this.TotalCacheReadTokenCount = (this.TotalCacheReadTokenCount ?? 0L) + cacheReadTokenCountToAdd;
        }

        if (hasCacheWriteTokenCount)
        {
            this.TotalCacheWriteTokenCount = (this.TotalCacheWriteTokenCount ?? 0L) + cacheWriteTokenCountToAdd;
        }

        if (hasReasoningTokenCount)
        {
            this.TotalReasoningTokenCount = (this.TotalReasoningTokenCount ?? 0L) + reasoningTokenCountToAdd;
        }

        if (hasCost)
        {
            this.TotalSessionCostMicroUsd = (this.TotalSessionCostMicroUsd ?? 0L) + costMicroUsdToAdd;
        }

        if (this.TotalInputTokenCount != previousInputTokenCount
            || this.TotalOutputTokenCount != previousOutputTokenCount
            || this.TotalCacheReadTokenCount != previousCacheReadTokenCount
            || this.TotalCacheWriteTokenCount != previousCacheWriteTokenCount
            || this.TotalReasoningTokenCount != previousReasoningTokenCount
            || this.TotalSessionCostMicroUsd != previousCostMicroUsd)
        {
            var candidate = new Usage
            {
                TotalInputTokenCount = this.TotalInputTokenCount,
                TotalOutputTokenCount = this.TotalOutputTokenCount,
                TotalCacheReadTokenCount = this.TotalCacheReadTokenCount,
                TotalCacheWriteTokenCount = this.TotalCacheWriteTokenCount,
                TotalReasoningTokenCount = this.TotalReasoningTokenCount,
                TotalSessionCostUsd = this.TotalSessionCostUsd,
            };
            // #1485: publisher validation must gate publication. Invalid candidates (negative
            // token counts, NaN/negative cost) never reach IAgentChat.Usage or UsageChanged.
            if (!UsagePublisher.TryValidate(candidate, out _))
            {
                this.TotalInputTokenCount = previousInputTokenCount;
                this.TotalOutputTokenCount = previousOutputTokenCount;
                this.TotalCacheReadTokenCount = previousCacheReadTokenCount;
                this.TotalCacheWriteTokenCount = previousCacheWriteTokenCount;
                this.TotalReasoningTokenCount = previousReasoningTokenCount;
                this.TotalSessionCostMicroUsd = previousCostMicroUsd;
                return;
            }
            this.usage = candidate;
            this.UsageChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    internal void PublishInformation()
    {
        if (this.agentDefinition is null)
        {
            return;
        }

        // #1485: guarantee every required-string field is non-blank so publisher validation never
        // silently drops a publication. Cascading fallback: DisplayName -> Name -> AgentId ->
        // agentSessionId -> "agent".
        var fallback = string.IsNullOrWhiteSpace(this.AgentId)
            ? (string.IsNullOrWhiteSpace(this.agentSessionId) ? "agent" : this.agentSessionId)
            : this.AgentId;
        var name = string.IsNullOrWhiteSpace(this.Name) ? fallback : this.Name;
        var displayName = string.IsNullOrWhiteSpace(this.DisplayName) ? name : this.DisplayName;
        var description = AgentInformationPublisher.EnsureNonBlankDescription(
            this.Description,
            displayName,
            fallback);

        var candidate = new AgentInformation
        {
            AgentSessionId = string.IsNullOrWhiteSpace(this.agentSessionId) ? fallback : this.agentSessionId,
            AgentId = string.IsNullOrWhiteSpace(this.AgentId) ? fallback : this.AgentId,
            Name = name,
            DisplayName = displayName,
            Description = description,
            AcceptsUserInput = this.acceptsUserInput,
            CurrentModelId = string.IsNullOrWhiteSpace(this.CurrentModelId) ? null : this.CurrentModelId,
            AgentDefinition = this.agentDefinition,
        };
        this.TryPublishInformation(candidate);
    }

    internal bool TryPublishInformation(AgentInformation candidate)
    {
        if (!AgentInformationPublisher.TryValidate(candidate, out _))
        {
            return false;
        }

        this.information = candidate;
        this.InformationChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// Awaits <paramref name="task"/> but returns early if <paramref name="cancellationToken"/> is
    /// canceled first. Returns true when canceled before the task completed (the task is left running
    /// and should be observed/disposed by the caller), false when the task completed first.
    /// </summary>
    private static async Task<bool> WasCanceledBeforeCompletingAsync(Task task, CancellationToken cancellationToken)
    {
        if (task.IsCompleted)
        {
            return false;
        }

        var cancellationSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (cancellationToken.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancellationSignal))
        {
            var completed = await Task.WhenAny(task, cancellationSignal.Task).ConfigureAwait(false);
            return completed != task;
        }
    }

    private IAsyncEnumerable<AgentResponseUpdate> StartRun(
        ChatMessage[] messages,
        AgentChatSession session,
        CancellationToken cancellationToken)
    {
        var runOptions = this.CreateRunOptions();
        return session
            .RunStreamAsync(messages, runOptions, cancellationToken);
    }

    private ChatClientAgentRunOptions? CreateRunOptions()
    {
        var chatOptions = this.chatOptions?.ChatOptions;
        if (chatOptions is null)
        {
            return null;
        }

        return new ChatClientAgentRunOptions
        {
            ChatOptions = chatOptions,
        };
    }

    private static string ResolveAssistantTextChunk(AgentResponseUpdate update)
    {
        if (!string.IsNullOrEmpty(update.Text))
        {
            return update.Text;
        }

        return string.Concat(
            update.Contents
                .OfType<TextContent>()
                .Select(static content => content.Text));
    }

    /// <summary>
    /// Decides whether the agent framework should use the resolved chat client as-is (without adding
    /// function-invoking middleware). This is true when a client is explicitly provided (tests inject a
    /// ready-to-use client) or when the client invokes its own tools
    /// (<see cref="ISelfInvokingToolChatClient"/>, e.g. the GitHub Copilot SDK). For self-invoking
    /// clients the middleware is both unnecessary and harmful — it buffers streaming tool-call/result
    /// content so it would not stream live into the GUI.
    /// </summary>
    internal static bool ResolveUseProvidedChatClientAsIs(bool hasClientOverride, IChatClient resolvedClient)
    {
        ArgumentNullException.ThrowIfNull(resolvedClient);
        return hasClientOverride
            || resolvedClient is ISelfInvokingToolChatClient
            || resolvedClient.GetService(typeof(ISelfInvokingToolChatClient)) is not null;
    }

    private static bool IsToolContinuationFinishReason(ChatFinishReason? finishReason)
    {
        if (finishReason is null)
        {
            return false;
        }

        var finishReasonText = finishReason?.ToString() ?? string.Empty;
        return finishReasonText.Contains("tool", StringComparison.OrdinalIgnoreCase)
            || finishReasonText.Contains("function", StringComparison.OrdinalIgnoreCase);
    }

    private AgentChatSession GetSession()
    {
        lock (this.sessionLock)
        {
            return this.session ?? throw new InvalidOperationException("Agent session has not been initialized.");
        }
    }

    private void SetSession(AgentChatSession nextSession)
    {
        ArgumentNullException.ThrowIfNull(nextSession);
        lock (this.sessionLock)
        {
            this.session = nextSession;
        }

        this.historyService!.BindSession(nextSession);
    }

    private void StartProcessingLoop()
    {
        lock (this.processingStateLock)
        {
            if (this.cts.IsCancellationRequested || this.processingStarted)
            {
                return;
            }

            this.processingStarted = true;
            // Run the process loop on the same foreground scheduler used for running-item mutations.
            // In production this is the captured UI synchronization context; off the UI thread it is
            // the exclusive scheduler, which serializes the loop's running-item lifecycle operations
            // (create/update/complete) with the conflator's running-item population so the
            // collections are never mutated concurrently.
            // The loop must be invoked inside the StartNew delegate: invoking the async method
            // eagerly here would run it (and its await continuations) on the calling thread —
            // and StartNew would merely wrap the already-running task without scheduling
            // anything (issue #908). Construction is now verified to occur on the foreground
            // context (issue #909), but this explicit scheduling remains the mechanism that
            // binds the loop to the foreground scheduler: even on the UI thread,
            // TaskScheduler.Current is TaskScheduler.Default outside a scheduled task.
            this.processTask = Task.Factory.StartNew(
                () => this.acceptsUserInput
                    ? this.RunProcessLoopAsync(this.cts.Token)
                    : this.RunHostedProcessLoopAsync(this.cts.Token),
                this.cts.Token,
                TaskCreationOptions.DenyChildAttach,
                this.foregroundScheduler).Unwrap();
        }
    }

    private async Task InitializeMcpToolsAsync(CancellationToken cancellationToken = default)
    {
        var agent = this.agentDefinition;
        var client = this.client;
        var chatOptions = this.chatOptions;
        var persistenceProvider = this.persistenceProvider;

        if (agent is null || client is null || chatOptions?.ChatOptions is null || persistenceProvider is null)
        {
            return;
        }

        var agentTools = AgentFactory.ExtractTools(agent);
        if (agentTools is not { Count: > 0 })
        {
            return;
        }

        try
        {
            var optionalTasks = this.runtimeContextProviderRegistrations
                .Where(registration => registration.Tool is McpTool)
                .Select(this.StartMcpInitialization)
                .ToArray();
            var requiredTasks = this.runtimeContextProviderRegistrations
                .Where(registration => registration.Tool is not McpTool)
                .Select(async registration =>
                {
                    var result = registration.Tool switch
                    {
                        CustomTool customTool => await this.InitializeCustomToolRuntimeAsync(
                            customTool, registration.Provider, registration.ErrorMessage, cancellationToken),
                        UnresolvedToolResourceTool unresolvedTool => await this.InitializeUnresolvedToolResourceAsync(
                            unresolvedTool, registration.ErrorMessage),
                        _ => new ToolInitializationResult([], []),
                    };
                    await this.PublishToolRootsAsync(result.Roots, cancellationToken);
                }).ToArray();
            await Task.WhenAll(requiredTasks);
            this.requiredToolsReady.TrySetResult();
            await Task.WhenAll(optionalTasks);
        }
        catch (Exception ex)
        {
            // Each toolset / MCP step now captures its own failure into a per-step diagnostic that
            // names the failed step, so this only handles truly unexpected orchestration errors.
            var startupRunningItem = this.CreateRunningItem(new AgentChatHistoryItem
            {
                Role = AgentChatHistoryItem.DiagnosticChatRole,
                Contents = new AIContent[] { new ErrorContent($"Agent startup failed: {ex}") },
                IsTransient = true,
                Timestamp = this.timeProvider.GetUtcNow(),
            });
            this.CompleteRunningItem(startupRunningItem, true);
        }
        finally
        {
            this.requiredToolsReady.TrySetResult();
        }
    }

    private Task StartMcpInitialization(RuntimeContextProviderRegistration registration)
    {
        var tool = (McpTool)registration.Tool;
        var name = string.IsNullOrWhiteSpace(tool.ServerName) ? tool.Name : tool.ServerName;
        var serverId = BuildMcpServerToolId(name);
        lock (this.toolsLock)
        {
            if (this.cts.IsCancellationRequested)
                return Task.CompletedTask;
            if (this.mcpInitializationTasks.TryGetValue(serverId, out var existing) && !existing.IsCompleted)
                return existing;
            var task = this.RunOnForegroundAsync(async () =>
            {
                this.completedCredentialServers.Remove(name ?? "(mcp server)");
                var pending = new ToolStateNode(
                    serverId, name ?? "(mcp server)", tool.Description ?? "", tool.Description ?? "",
                    "mcp", null, null, true,
                    tool.Connection is ApiKeyConnection or OAuthConnection
                        ? $"Waiting for authorization for MCP server '{name}'."
                        : $"Loading MCP server '{name}'.");
                await this.PublishToolRootsAsync([pending], this.cts.Token);
                var result = await this.InitializeMcpRuntimeToolAsync(tool, registration.Provider, this.cts.Token);
                await this.PublishToolRootsAsync(result.Roots, this.cts.Token);
            });
            this.mcpInitializationTasks[serverId] = task;
            return task;
        }
    }

    private async Task PublishToolRootsAsync(
        IReadOnlyList<ToolStateNode> roots,
        CancellationToken cancellationToken)
    {
        await this.toolMutationLock.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (this.toolsLock)
            {
                foreach (var root in roots)
                {
                    var previous = this.toolRoots.FirstOrDefault(node => node.Id == root.Id);
                    if (previous is not null)
                    {
                        // A user disabling a pending server wins over a late discovery completion.
                        if (!previous.IsEnabled && previous.Status?.StartsWith("Failed", StringComparison.Ordinal) != true)
                            SetNodeEnabled(root, false);
                        this.toolRoots.Remove(previous);
                    }
                    if (!this.liveConfiguredToolRoots.Contains(root.Id))
                        this.RestoreRestartToolEnablement(root);
                    this.toolRoots.Add(root);
                }
                this.toolIndex.Clear();
                foreach (var root in this.toolRoots)
                    IndexToolNode(root, this.toolIndex);
            }
            this.ToolsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally { this.toolMutationLock.Release(); }
    }

    private AIContext GetMcpRuntimeContext(McpTool tool)
    {
        var name = string.IsNullOrWhiteSpace(tool.ServerName) ? tool.Name : tool.ServerName;
        var identifier = BuildMcpServerToolId(name);
        lock (this.toolsLock)
        {
            this.toolIndex.TryGetValue(identifier, out var server);
            var tools = server?.IsEnabled == true
                ? server.Children.Where(node => node.IsEnabled && node.RuntimeTool is not null)
                    .Select(node => node.RuntimeTool!).ToArray()
                : [];
            return new AIContext
            {
                Tools = tools,
                Instructions = tools.Length > 0 ? null
                    : $"MCP server '{name}' is unavailable: {server?.Status ?? "Loading tools."} Its tools are not callable.",
            };
        }
    }

    private async Task<IReadOnlyList<RuntimeContextProviderRegistration>> CreateRuntimeContextProviderRegistrationsAsync(
        AgentDefinition agent,
        AgentServices? services,
        CancellationToken cancellationToken)
    {
        var agentTools = AgentFactory.ExtractTools(agent);
        if (agentTools is not { Count: > 0 })
        {
            return [];
        }

        var customTools = agentTools.OfType<CustomTool>()
            .Where(tool => !string.Equals(tool.Kind, "chat-history", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var mcpTools = agentTools.OfType<McpTool>().ToArray();
        var unresolvedTools = agentTools.OfType<UnresolvedToolResourceTool>().ToArray();
        if (customTools.Length == 0 && mcpTools.Length == 0 && unresolvedTools.Length == 0)
        {
            return [];
        }

        var toolsetFactory = services?.ToolsetFactory ?? ToolsetFactory.CreateDefaultToolsetFactory();
        var resolvedServices = (services ?? new AgentServices()) with
        {
            ExecutionTrustContext = this.request.ExecutionTrustContext,
        };
        var providerTasks = customTools.Select(async tool =>
        {
            var provider = await toolsetFactory.CreateToolsetAsync(tool, resolvedServices);
            return new RuntimeContextProviderRegistration(
                tool,
                provider,
                provider is null ? $"No tool provider is mapped for kind '{tool.Kind}'." : null,
                Core.Transport.ExecutorTargetResolver.ForTool(tool));
        }).ToArray();

        var customRegistrations = await Task.WhenAll(providerTasks);

        // One provider owns each connection. Background discovery publishes its tools into the
        // tree; model context reads that ready snapshot without awaiting optional authorization.
        // #1430: wire this chat's credential-status reporter into the services handed to each MCP
        // provider so that, during background connection, the transport factory can surface a
        // "gathering credentials"/"waiting for sign-in" running item without the Llm.Core.Mcp layer
        // needing any AgentChat reference. Chaining preserves any reporter a host already supplied.
        var hostReporter = services?.McpCredentialStatusReporter;
        var mcpServices = resolvedServices with
        {
            PresentMcpOAuthRecovery = (cancel, restart) =>
                AgentChatAcquisitionProgress.PresentMcpOAuthRecoveryAsync(this, cancel, restart),
            McpCredentialStatusReporter = (server, status) =>
            {
                hostReporter?.Invoke(server, status);
                this.ReportMcpCredentialStatus(server, status);
            },
        };

        // Per-component executor binding (issue #1438): when the manifest resolved executor bindings
        // and a transport factory registry were threaded through AgentServices, build the production
        // router once and resolve each MCP tool's bound connection-descriptor. When either is absent,
        // executorBindings stays null and every tool falls back to its local in-process executor,
        // preserving today's behaviour exactly.
        var executorBindings = mcpServices.ExecutorBindings as Core.Manifest.ExecutorBindings;
        var executorRouter = BuildExecutorRouter(executorBindings, mcpServices.ExecutorTransportFactoryRegistry);
        var mcpRegistrations = mcpTools.Select(tool =>
        {
            var boundExecutor = executorBindings?.ResolveComponent((tool as PhantomMcpTool)?.Executor);

            // OAuth-local rule (issue #1441, Requirement 13): an interactive-OAuth MCP server bound to a
            // non-local executor is rejected at load — the loopback redirect only completes on the local
            // machine. Skipped entirely when no bindings were wired (boundExecutor is null), preserving
            // today's behaviour.
            if (boundExecutor is { } bound)
            {
                Core.Manifest.OAuthExecutorBindingValidator.EnsureValid(tool, bound);
            }

            var provider = new McpToolContextProvider(
                tool,
                services?.LoggerFactory,
                Core.Transport.ExecutorTargetResolver.ForTool(tool),
                mcpServices,
                boundExecutor,
                executorRouter,
                this.request.ExecutionTrustContext);
            this.RegisterOwnedResource(provider);
            return new RuntimeContextProviderRegistration(
                tool,
                provider,
                null,
                Core.Transport.ExecutorTargetResolver.ForTool(tool),
                boundExecutor);
        }).ToArray();

        // Unresolved tool-resource placeholders register with a NULL provider (so they are never
        // wired into chatOptions.AIContextProviders and thus never exposed to the model) plus an
        // error message naming the missing resource. Including them here keeps hasToolWork true so
        // InitializeMcpToolsAsync runs and emits the per-resource diagnostic (issue #1417).
        var unresolvedRegistrations = unresolvedTools.Select(tool =>
            new RuntimeContextProviderRegistration(
                tool,
                null,
                $"Tool resource '{tool.ResourceId}:{tool.ResourceName}' could not be resolved; "
                    + "the session loaded without it.",
                Core.Transport.ExecutorTargetResolver.ForTool(tool))).ToArray();

        return [.. customRegistrations, .. mcpRegistrations, .. unresolvedRegistrations];
    }

    // Builds the production ExecutorTargetRouter (issue #1438) when both the resolved executor
    // bindings and a transport factory registry are available. Returns null otherwise so
    // McpToolContextProvider stays on its behaviour-preserving in-process path.
    private static Core.Transport.ExecutorTargetRouter? BuildExecutorRouter(
        Core.Manifest.ExecutorBindings? executorBindings,
        object? transportFactoryRegistry)
    {
        if (executorBindings is null
            || transportFactoryRegistry is not Phantom.Workspaces.Transport.ITransportFactoryRegistry registry)
        {
            return null;
        }

        return new Core.Transport.ExecutorTargetRouter(executorBindings.ToTopology(), registry);
    }

    private Task<ToolInitializationResult> InitializeUnresolvedToolResourceAsync(
        UnresolvedToolResourceTool tool,
        string? errorMessage)
    {
        // Emit a per-resource diagnostic naming the missing id:name and produce NO tool node and NO
        // runtime tool. Because the registration carried a null provider, the placeholder is never
        // wired into chatOptions.AIContextProviders, so it is never exposed to the model or the UI
        // tool tree — the session still reaches a usable state with every resolved tool attached
        // (issue #1417).
        var errorText = errorMessage
            ?? $"Tool resource '{tool.ResourceId}:{tool.ResourceName}' could not be resolved; "
                + "the session loaded without it.";
        var runningItem = this.CreateRunningItem(new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.DiagnosticChatRole,
            Contents = new AIContent[] { new ErrorContent(errorText) },
            IsTransient = true,
            Timestamp = this.timeProvider.GetUtcNow(),
        });
        this.CompleteRunningItem(runningItem, true);
        return Task.FromResult(new ToolInitializationResult([], []));
    }

    private async Task<ToolInitializationResult> InitializeCustomToolRuntimeAsync(
        CustomTool tool,
        AIContextProvider? toolset,
        string? errorMessage,
        CancellationToken cancellationToken)
    {
        var kind = tool.Kind;
        if (string.IsNullOrWhiteSpace(kind))
        {
            return new ToolInitializationResult([], []);
        }

        var displayName = kind;
        var summary = tool.Description ?? string.Empty;
        var runningItem = this.CreateRunningItem(new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.DiagnosticChatRole,
            Contents = new AIContent[] { new TextContent($"Loading toolset {displayName}") },
            IsTransient = true,
            Timestamp = this.timeProvider.GetUtcNow(),
        });

        try
        {
            if (toolset is null)
            {
                var errorText = errorMessage ?? $"No tool provider is mapped for kind '{kind}'.";
                var failedNode = new ToolStateNode(
                    id: BuildCustomToolId(tool),
                    name: displayName,
                    description: summary,
                    instructions: summary,
                    kind: kind,
                    runtimeTool: null,
                    parent: null,
                    isEnabled: false,
                    status: errorText);

                this.UpdateRunningItem(runningItem, [new AgentChatHistoryItem
                {
                    Role = AgentChatHistoryItem.DiagnosticChatRole,
                    Contents = new AIContent[] { new ErrorContent(errorText) },
                    IsTransient = true,
                    Timestamp = this.timeProvider.GetUtcNow(),
                }]);
                return new ToolInitializationResult([failedNode], []);
            }

            if (toolset is IAsyncDisposable asyncDisposable)
            {
                this.RegisterOwnedResource(asyncDisposable);
            }

            var runtimeTools = await AIContextProviderToolReader.GetToolsAsync(
                toolset,
                this.GetSession().Agent,
                this.GetSession().Session,
                cancellationToken);
            var singleRuntimeTool = runtimeTools.Length == 1 ? runtimeTools[0] : null;
            var shouldAttachSingleRuntimeToolToRoot =
                singleRuntimeTool is not null
                && string.Equals(singleRuntimeTool.Name, displayName, StringComparison.Ordinal);
            var root = new ToolStateNode(
                id: BuildCustomToolId(tool),
                name: displayName,
                description: summary,
                instructions: summary,
                kind: kind,
                runtimeTool: shouldAttachSingleRuntimeToolToRoot ? singleRuntimeTool : null,
                parent: null,
                isEnabled: true,
                status: runtimeTools.Length == 0
                    ? "Loaded no tools."
                    : $"Loaded {runtimeTools.Length} tool{(runtimeTools.Length == 1 ? string.Empty : "s")}.");

            if (!shouldAttachSingleRuntimeToolToRoot)
            {
                foreach (var runtimeTool in runtimeTools)
                {
                    var childName = string.IsNullOrWhiteSpace(runtimeTool.Name) ? "(unnamed)" : runtimeTool.Name;
                    root.Children.Add(new ToolStateNode(
                        id: BuildCustomChildToolId(tool, childName),
                        name: childName,
                        description: runtimeTool.Description ?? string.Empty,
                        instructions: runtimeTool.Description ?? string.Empty,
                        kind: "custom-tool",
                        runtimeTool: runtimeTool,
                        parent: root,
                        isEnabled: true,
                        status: null));
                }
            }

            this.UpdateRunningItem(runningItem, [new AgentChatHistoryItem
            {
                Role = AgentChatHistoryItem.DiagnosticChatRole,
                Contents = new AIContent[] { new TextContent(McpClientToolListing.BuildOpenedToolsMessage("toolset", displayName, runtimeTools)) },
                IsTransient = true,
                Timestamp = this.timeProvider.GetUtcNow(),
            }]);
            return new ToolInitializationResult([root], runtimeTools.ToList());
        }
        catch (Exception ex)
        {
            // Attribute a custom-toolset failure to this step (mirroring the MCP path) so the
            // exception and the failed step name land in the unpersisted history diagnostic rather
            // than being swallowed into the generic "Agent startup failed" summary (issue #1072).
            var failureMessage = $"Failed to load toolset '{displayName}': {ex}";
            this.UpdateRunningItem(runningItem, [new AgentChatHistoryItem
            {
                Role = AgentChatHistoryItem.DiagnosticChatRole,
                Contents = new AIContent[] { new ErrorContent(failureMessage) },
                IsTransient = true,
                Timestamp = this.timeProvider.GetUtcNow(),
            }]);

            var failedNode = new ToolStateNode(
                id: BuildCustomToolId(tool),
                name: displayName,
                description: summary,
                instructions: summary,
                kind: kind,
                runtimeTool: null,
                parent: null,
                isEnabled: false,
                status: failureMessage);
            return new ToolInitializationResult([failedNode], []);
        }
        finally
        {
            this.CompleteRunningItem(runningItem, true);
        }
    }

    private async Task<ToolInitializationResult> InitializeMcpRuntimeToolAsync(
        McpTool mcpTool,
        AIContextProvider? provider,
        CancellationToken cancellationToken)
    {
        var toolServerName = string.IsNullOrWhiteSpace(mcpTool.ServerName) ? mcpTool.Name : mcpTool.ServerName;
        var displayName = toolServerName ?? "(mcp server)";
        var runningItem = this.CreateRunningItem(new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.DiagnosticChatRole,
            Contents = new AIContent[] { new TextContent($"Loading mcp server {displayName}") },
            IsTransient = true,
            Timestamp = this.timeProvider.GetUtcNow(),
        });

        try
        {
            var serverNode = new ToolStateNode(
                id: BuildMcpServerToolId(toolServerName),
                name: displayName,
                description: mcpTool.ServerDescription ?? mcpTool.Description ?? string.Empty,
                instructions: mcpTool.ServerDescription ?? mcpTool.Description ?? string.Empty,
                kind: "mcp",
                runtimeTool: null,
                parent: null,
                isEnabled: true,
                status: null);

            if (provider is null)
            {
                throw new InvalidOperationException(
                    $"No MCP tool provider was created for server '{displayName}'.");
            }

            // Enumerate through the SAME provider instance that was registered into
            // chatOptions.AIContextProviders (issue #1395). This both builds the UI tool tree and,
            // because the provider is already wired for exposure, guarantees the "Loaded tools"
            // diagnostic below names exactly the tools the model can call — every child node is
            // indexed enabled with a matching RuntimeTool.Name so it passes IsToolEnabledForRuntime.
            var mcpTools = await AIContextProviderToolReader.GetToolsAsync(
                provider,
                this.GetSession().Agent,
                this.GetSession().Session,
                cancellationToken);

            foreach (var mcpRuntimeTool in mcpTools)
            {
                serverNode.Children.Add(new ToolStateNode(
                    id: BuildMcpChildToolId(toolServerName, mcpRuntimeTool.Name),
                    name: mcpRuntimeTool.Name,
                    description: mcpRuntimeTool.Description ?? string.Empty,
                    instructions: mcpRuntimeTool.Description ?? string.Empty,
                    kind: "mcp-tool",
                    runtimeTool: mcpRuntimeTool,
                    parent: serverNode,
                    isEnabled: true,
                    status: null));
            }

            if (mcpTools.Length == 0)
            {
                serverNode.Status = "Loaded no tools.";
            }
            else
            {
                serverNode.Status = $"Loaded {mcpTools.Length} tool{(mcpTools.Length == 1 ? string.Empty : "s")}.";
            }

            this.UpdateRunningItem(runningItem, [new AgentChatHistoryItem
            {
                Role = AgentChatHistoryItem.DiagnosticChatRole,
                Contents = new AIContent[] { new TextContent(McpClientToolListing.BuildOpenedToolsMessage("MCP server", displayName, mcpTools)) },
                IsTransient = true,
                Timestamp = this.timeProvider.GetUtcNow(),
            }]);
            return new ToolInitializationResult([serverNode], mcpTools.Cast<AITool>().ToList());
        }
        catch (Exception ex)
        {
            this.logger.LogError(
                "Failed to open MCP server; category {ErrorCategory}.",
                ex is OperationCanceledException ? "cancelled" : "open-failed");

            var shortReason = ShortReason(ex);
            var errorMessage = BuildMcpFailureDiagnostic(displayName, ex);
            this.UpdateRunningItem(runningItem, [new AgentChatHistoryItem
            {
                Role = AgentChatHistoryItem.DiagnosticChatRole,
                Contents = new AIContent[] { new ErrorContent(errorMessage) },
                IsTransient = true,
                Timestamp = this.timeProvider.GetUtcNow(),
            }]);

            var failedNode = new ToolStateNode(
                id: BuildMcpServerToolId(toolServerName),
                name: displayName,
                description: mcpTool.ServerDescription ?? mcpTool.Description ?? string.Empty,
                instructions: mcpTool.ServerDescription ?? mcpTool.Description ?? string.Empty,
                kind: "mcp",
                runtimeTool: null,
                parent: null,
                isEnabled: false,
                status: $"Failed to open MCP server '{displayName}': {shortReason}");
            return new ToolInitializationResult([failedNode], []);
        }
        finally
        {
            // #1430: retire any credential-status running item this server produced during connection,
            // and mark it completed so a late status report cannot resurrect one. Cover both the
            // resolved server name and the display fallback so the key matches whatever the transport
            // factory reported under.
            this.CompleteMcpCredentialStatus(toolServerName ?? displayName);
            if (!string.Equals(toolServerName, displayName, StringComparison.Ordinal))
            {
                this.CompleteMcpCredentialStatus(displayName);
            }

            this.CompleteRunningItem(runningItem, true);
        }
    }

    /// <summary>
    /// Builds the multi-line diagnostic for a failed MCP server open (issue #1408). The first line is
    /// a concise header (<c>Failed to open MCP server '{name}': {short reason}</c>) so the chat
    /// renderer's header/body split surfaces it as the collapsible summary; each remaining line is a
    /// detail item: one per unwrapped exception in the chain, decoded OAuth <c>error</c>/
    /// <c>error_description</c> when carried, and finally the stack trace. Only exception types,
    /// messages, OAuth error codes, and the stack are emitted — never tokens, secrets, authorization
    /// codes, or redirect URIs (issue #1408 privacy requirement).
    /// </summary>
    internal static string BuildMcpFailureDiagnostic(string displayName, Exception ex)
    {
        var detail = new StringBuilder();
        detail.Append($"Failed to open MCP server '{displayName}': {ShortReason(ex)}");

        foreach (var link in UnwrapExceptionChain(ex))
        {
            detail.Append('\n').Append($"{link.GetType().FullName}: {link.Message}");
        }

        if (TryDecodeOAuthError(ex, out var code, out var description))
        {
            detail.Append('\n').Append($"OAuth error: {code}");
            if (!string.IsNullOrEmpty(description))
            {
                detail.Append('\n').Append($"OAuth error_description: {description}");
            }
        }

        if (!string.IsNullOrEmpty(ex.StackTrace))
        {
            detail.Append('\n').Append(ex.StackTrace);
        }

        return detail.ToString();
    }

    /// <summary>
    /// Enumerates the exception chain: yields <paramref name="ex"/>, then walks each
    /// <see cref="Exception.InnerException"/>, flattening every
    /// <see cref="AggregateException.InnerExceptions"/> member in order (issue #1408).
    /// </summary>
    internal static IEnumerable<Exception> UnwrapExceptionChain(Exception ex)
    {
        if (ex is null)
        {
            yield break;
        }

        yield return ex;

        if (ex is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                foreach (var link in UnwrapExceptionChain(inner))
                {
                    yield return link;
                }
            }
        }
        else if (ex.InnerException is { } innerException)
        {
            foreach (var link in UnwrapExceptionChain(innerException))
            {
                yield return link;
            }
        }
    }

    /// <summary>
    /// A concise single-line reason for the diagnostic header and failed-node status: the message of
    /// the deepest (most specific) exception in the chain (issue #1408).
    /// </summary>
    internal static string ShortReason(Exception ex)
    {
        Exception deepest = ex;
        foreach (var link in UnwrapExceptionChain(ex))
        {
            deepest = link;
        }

        var message = string.IsNullOrEmpty(deepest.Message) ? deepest.GetType().Name : deepest.Message;
        var newlineIndex = message.IndexOfAny(['\r', '\n']);
        return newlineIndex >= 0 ? message[..newlineIndex] : message;
    }

    /// <summary>
    /// Inspects the exception chain for a carried OAuth <c>error</c>/<c>error_description</c> (surfaced
    /// via <see cref="Exception.Data"/> keys <c>oauth_error</c>/<c>oauth_error_description</c> by
    /// <c>McpOAuthRedirectHandler</c>) and extracts ONLY those codes — never tokens, secrets,
    /// authorization codes, or redirect URIs (issue #1408).
    /// </summary>
    internal static bool TryDecodeOAuthError(Exception ex, out string? code, out string? description)
    {
        code = null;
        description = null;

        foreach (var link in UnwrapExceptionChain(ex))
        {
            if (link.Data.Contains("oauth_error")
                && link.Data["oauth_error"] is string carriedCode
                && !string.IsNullOrEmpty(carriedCode))
            {
                code = carriedCode;
                if (link.Data.Contains("oauth_error_description")
                    && link.Data["oauth_error_description"] is string carriedDescription
                    && !string.IsNullOrEmpty(carriedDescription))
                {
                    description = carriedDescription;
                }

                return true;
            }
        }

        return false;
    }

    private static string BuildCustomToolId(Tool tool)
        => $"custom:{tool.Kind}:{tool.Name}";

    private static string BuildCustomChildToolId(Tool tool, string toolName)
        => $"{BuildCustomToolId(tool)}:{toolName}";

    private static string BuildMcpServerToolId(string? serverName)
        => $"mcp:{serverName ?? "(server)"}";

    private static string BuildMcpChildToolId(string? serverName, string toolName)
        => $"{BuildMcpServerToolId(serverName)}:{toolName}";

    private static void IndexToolNode(ToolStateNode node, IDictionary<string, ToolStateNode> index)
    {
        index[node.Id] = node;
        foreach (var child in node.Children)
        {
            IndexToolNode(child, index);
        }
    }

    private List<AITool> GetEnabledRuntimeTools()
    {
        lock (this.toolsLock)
        {
            return this.toolIndex.Values
                .Where(static node => node.IsEnabled && node.RuntimeTool is not null)
                .Select(static node => node.RuntimeTool!)
                .ToList();
        }
    }

    private bool IsToolEnabledForRuntime(AITool tool)
    {
        if (string.IsNullOrWhiteSpace(tool.Name))
        {
            return false;
        }

        lock (this.toolsLock)
        {
            return this.toolIndex.Values.Any(node =>
                node.IsEnabled
                && node.RuntimeTool is not null
                && string.Equals(node.RuntimeTool.Name, tool.Name, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Clears the terminal-failure latch on the <see cref="McpToolContextProvider"/> that owns the
    /// server node with <paramref name="serverId"/>, so that re-enabling a failed MCP server makes
    /// exactly one fresh connection attempt and publishes its discovered tools.
    /// </summary>
    private void ResetMcpServerProvider(string serverId)
    {
        foreach (var registration in this.runtimeContextProviderRegistrations)
        {
            if (registration.Tool is McpTool mcpTool
                && registration.Provider is McpToolContextProvider mcpProvider)
            {
                var candidateId = BuildMcpServerToolId(
                    string.IsNullOrWhiteSpace(mcpTool.ServerName) ? mcpTool.Name : mcpTool.ServerName);
                if (string.Equals(candidateId, serverId, StringComparison.Ordinal))
                {
                    mcpProvider.ResetInitialization();
                    _ = this.StartMcpInitialization(registration);
                    return;
                }
            }
        }
    }

    private static bool SetNodeEnabled(ToolStateNode node, bool enabled)
    {
        var changed = false;
        if (node.Children.Count == 0)
        {
            if (node.IsEnabled != enabled)
            {
                node.IsEnabled = enabled;
                changed = true;
            }

            return changed;
        }

        foreach (var child in node.Children)
        {
            changed |= SetNodeEnabled(child, enabled);
        }

        if (node.IsEnabled != enabled)
        {
            node.IsEnabled = enabled;
            changed = true;
        }

        return changed;
    }

    private static void RecomputeAncestorEnabled(ToolStateNode node)
    {
        node.IsEnabled = node.Children.Count == 0 || node.Children.All(static child => child.IsEnabled);
        if (node.Parent is not null)
        {
            RecomputeAncestorEnabled(node.Parent);
        }
    }

    private void RestoreRestartToolEnablement(ToolStateNode node)
    {
        if (this.request.RuntimeQueueCheckpoint?.ToolEnablement.TryGetValue(node.Id, out var enabled) == true)
            SetNodeEnabled(node, enabled);
        foreach (var child in node.Children)
            this.RestoreRestartToolEnablement(child);
    }

    private static AgentChatToolItem CreateToolSnapshot(ToolStateNode node)
        => new(
            node.Id,
            node.Name,
            node.Description,
            node.Instructions,
            node.Kind,
            node.IsEnabled,
            node.Children.Select(CreateToolSnapshot).ToArray(),
            node.Status);

    private sealed class RuntimeToolsInitializationResult(
        IReadOnlyList<ToolStateNode> roots,
        IReadOnlyList<AITool> runtimeTools)
    {
        public IReadOnlyList<ToolStateNode> Roots { get; } = roots;

        public IReadOnlyList<AITool> RuntimeTools { get; } = runtimeTools;
    }

    private sealed class ToolStateNode(
        string id,
        string name,
        string description,
        string instructions,
        string kind,
        AITool? runtimeTool,
        ToolStateNode? parent,
        bool isEnabled,
        string? status)
    {
        public string Id { get; } = id;

        public string Name { get; } = name;

        public string Description { get; } = description;

        public string Instructions { get; } = instructions;

        public string Kind { get; } = kind;

        public AITool? RuntimeTool { get; } = runtimeTool;

        public ToolStateNode? Parent { get; } = parent;

        public bool IsEnabled { get; set; } = isEnabled;

        public string? Status { get; set; } = status;

        public List<ToolStateNode> Children { get; } = [];
    }

    private sealed record ToolInitializationResult(
        IReadOnlyList<ToolStateNode> Roots,
        IReadOnlyList<AITool> RuntimeTools);

    private sealed record RuntimeContextProviderRegistration(
        Tool Tool,
        AIContextProvider? Provider,
        string? ErrorMessage,
        Core.Transport.ExecutorTarget ExecutorTarget,
        System.Text.Json.JsonElement? ConnectionDescriptor = null);

}
