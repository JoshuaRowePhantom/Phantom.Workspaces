using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using AgentSchema;
using GitHub.Copilot;
using TaskInfo = GitHub.Copilot.Rpc.TaskInfo;
using TaskInfoAgent = GitHub.Copilot.Rpc.TaskInfoAgent;
using EventsReadResult = GitHub.Copilot.Rpc.EventsReadResult;
using AgentRegistryLiveTargetEntry = GitHub.Copilot.Rpc.AgentRegistryLiveTargetEntry;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Llm.Copilot;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Llm.Secrets;
using Phantom.Workspaces.Llm.Core.Manifest;
using Phantom.Workspaces.Llm.Core.Transport.Chat;
using Phantom.Workspaces.Llm.Trust;
using Phantom.Workspaces.Transport;
using Phantom.Workspaces.Transport.Chat;

namespace Phantom.Workspaces.Llm;

#pragma warning disable GHCP001

/// <summary>
/// An <see cref="IChatClient"/> adapter that bridges the GitHub Copilot SDK
/// (<see cref="CopilotClient"/> / <see cref="CopilotSession"/>) into the
/// Microsoft Agent Framework chat-client pipeline used throughout
/// <c>Phantom.Workspaces.Llm.Core</c>.
/// </summary>
/// <remarks>
/// The Copilot SDK manages a stateful CLI session that retains conversation
/// context across turns. This adapter therefore creates a single persistent
/// session on first use and, for each request, forwards only the latest user
/// message to that session. Prior turns are remembered by the Copilot session
/// itself, while the agent framework continues to record history for
/// presentation and persistence. When a stored SDK session id is supplied via
/// <see cref="SetResumeSessionId"/>, the first session is resumed rather than
/// created, so history survives a process restart (issue #3).
///
/// When changing working-directory handling or the Copilot provider behaviour, update the workspace
/// documentation entities: <c>["documentation", "agent-options", "providers"]</c> and
/// <c>["documentation", "agent-options", "model-options"]</c>.
/// </remarks>
public sealed class CopilotSdkChatClient : IChatClient, IAsyncDisposable, ISelfInvokingToolChatClient, SlashCommands.IModelSlashCommandClient, ICopilotSdkSessionSink
{
    private string modelId;
    private readonly string displayName;
    private readonly SensitiveValueLease? gitHubToken;
    private readonly AgentCredentialLeaseSet credentials;
    private readonly IAccessBroker? accessBroker;
    private readonly CredentialUseLineage credentialLineage;
    private readonly Func<AccessPresentationScope> accessPresentationScope;
    private readonly AccessRequestor? credentialRequestor;
    private readonly CredentialUseDescriptor? credentialUse;
    private readonly ICredentialAccessResult? credentialOwner;
    private readonly IAsyncDisposable? ownedSecretResolver;
    private bool accountUpsertCompleted;
    private readonly ILoggerFactory? loggerFactory;
    private readonly CopilotByokOptions? byokOptions;
    private readonly string? remoteProviderReference;
    private readonly string? cliPath;
    private readonly ModelOptions? modelOptions;
    private readonly CopilotBuiltinToolPolicy? builtinToolPolicy;
    private readonly AgentInputQueueManager? queueManager;
    private readonly ISubAgentChatRegistry? subAgentChatRegistry;
    private readonly IGitHubAccountUpsertService? accountUpsertService;
    private ICopilotClientFactory copilotClientFactory;
    private ICopilotRuntimeConnectionFactory runtimeConnectionFactory;
    private readonly object runtimeConnectionGate = new();
    private Task<CopilotRuntimeConnectionLease>? runtimeConnectionSelectionTask;

    // Issue #1443 (per-component-executor-binding): the model's executor NAME sourced from
    // model.options.executor (sibling to cliPath / wireApi / working-directory). When it resolves —
    // through the SAME shared executor-bindings path as tools — to a non-local connection-descriptor,
    // the innermost SDK session is obtained over a transport instead of the in-process CLI factory,
    // while the router and context providers stay local.
    private readonly string? modelExecutorName;
    private readonly AgentExecutionTrustContext? executionTrustContext;
    private ExecutorBindings? executorBindings;
    private ITransportFactoryRegistry? executorTransportFactoryRegistry;
    private bool requiresRemoteProvider;
    private TimeProvider? remoteSessionTimeProvider;
    private TimeSpan? remoteSessionStartupTimeout;
    private TimeSpan? remoteSessionTerminalTimeout;

    /// <summary>
    /// The account-upsert service wired in by the factory, or <see langword="null"/> when none was
    /// supplied. Exposed internally so factory-wiring tests can confirm the service is threaded
    /// through to the Copilot client (issue #1047).
    /// </summary>
    internal IGitHubAccountUpsertService? AccountUpsertService => this.accountUpsertService;

    /// <summary>
    /// The currently active model identifier.
    /// </summary>
    public string ModelId => this.modelId;

    /// <summary>Raised after the active model changes successfully.</summary>
    public event EventHandler? ModelChanged;

    private readonly SemaphoreSlim sessionInitializationLock = new(1, 1);
    private readonly SemaphoreSlim turnLock = new(1, 1);

    private IRunningAgentChatFactory runningAgentChatFactory = default!;
    private ISubAgentTable subAgentTable = default!;

    private ICopilotClient? copilotClient;
    private ICopilotSession? copilotSession;
    private string? currentSessionSignature;
    private string? pendingResumeSessionId;
    private int disposeStarted;
    private readonly object subAgentStateGate = new();
    private readonly SemaphoreSlim liveSessionFetchGate = new(1, 1);
    private long liveSessionGeneration;
    internal AgentExecutionActivitySource ExecutionActivity { get; } = new();
    internal event Action<IReadOnlyList<AgentRegistryLiveTargetEntry>>? LiveSessionSnapshotApplied;
    internal event Action<Guid>? StateEventProcessed;
    internal event Action<string, string?, long?>? SubAgentReceiverEndProcessed;
    private readonly CopilotSubAgentLifecycleStore subAgentStates = new();
    private readonly Dictionary<string, SubAgent> childrenByAgentId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SubAgent> childrenByToolCallId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string? Agent, string? Invocation)> childRoutingKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<AgentChat, (CopilotSubAgentRouter Router, SubAgent Child, string? Invocation, long? Generation, Exception? Error)> deferredReceiverEnds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, RunningAgentChatLease> liveChildLeases = new(StringComparer.Ordinal);
    private IReadOnlyList<TaskInfo> lastTaskSnapshot = [];
    private IReadOnlyList<AgentRegistryLiveTargetEntry> lastLiveSessionSnapshot = [];
    private IDisposable? stateSubscription;
    private CopilotSdkSubAgentStateReconciler? stateReconciler;
    private CopilotSubAgentRouter? currentRouter;
    private CancellationTokenSource? stateObserverCancellation;
    private Task? stateObserverPump;
    private Task? liveSessionPoller;
    private string? persistedEventCursor;
    private (string SessionId, CopilotSdkSubAgentStateReconciler.SessionEventLedger Ledger)? stateObserverHistory;
    private readonly record struct TaskTerminalEvidence(string Task, string State, Guid EventId,
        DateTimeOffset ObservedAt, Guid HostedStart)
    {
        internal bool Refines(TaskTerminalEvidence prior) => Task == prior.Task &&
            prior.State is "idle" or "completed" && State is "failed" or "cancelled";
    }
    // At most one unresolved terminal per current hosted invocation, not per replayed UUID.
    private readonly Dictionary<string, TaskTerminalEvidence> unresolvedTaskTerminals = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> seenLifecycleEvents = [];
    private sealed record PendingLifecycleEvent(SessionEvent Event, string? ActivityEpoch,
        AgentExecutionActivitySource.HostedRoute? Route, bool ActivityAlreadyObserved, long? StartReservation,
        TaskTerminalEvidence? Terminal = null);
    private readonly List<PendingLifecycleEvent> pendingLifecycleEvents = [];
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SubAgent, AgentExecutionActivitySource.HostedRoute>
        hostedActivityRoutes = new();
    private long lastLiveSessionBoundary;
    private readonly Dictionary<string, (string ChildKey, string Invocation)> taskBindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> lifecycleDiagnosticCorrelations = new(StringComparer.Ordinal);
    private int lifecycleDiagnosticCount;
    private DateTimeOffset? lastObservedSdkTimestamp;
    private readonly Dictionary<Guid, TaskCompletionSource> terminalObservationBarriers = [];
    private readonly Dictionary<Guid, long?> acceptedTerminalGenerations = [];
    private Exception? stateObserverFailure;
    private volatile string? workingDirectoryOverride;

    /// <summary>
    /// Gate used by the live-turn's <c>OnQueueChanged</c> handler. Set to <see langword="true"/>
    /// at the start of <see cref="AbortAndInvalidateSessionAsync"/> (before the session is
    /// invalidated) so a user message enqueued during teardown is neither steered to the dying
    /// CLI session nor dequeued-and-dropped. Reset per turn in <c>BeginTurnAsync</c>. See
    /// GitHub issue #1142.
    /// </summary>
    private volatile bool steeringSuspended;

    /// <summary>
    /// Test hook: exposes <see cref="steeringSuspended"/> so tests can assert teardown ordering
    /// and simulate the teardown gate without spinning up a real Copilot CLI session.
    /// </summary>
    internal bool SteeringSuspendedForTest
    {
        get => this.steeringSuspended;
        set => this.steeringSuspended = value;
    }

    /// <summary>
    /// Raised when a steering message is forwarded to the live Copilot session so the owning
    /// <c>AgentChat</c> can record it in its visible chat history.
    /// </summary>
    internal event Action<ChatMessage>? SteeringMessageForwarded;

    /// <summary>
    /// Raised after a Copilot SDK session is created or resumed, carrying its
    /// <see cref="CopilotSession.SessionId"/> so the owning <c>AgentChat</c> can persist it for
    /// later resumption (issue #3).
    /// </summary>
    internal event Action<string>? SessionEstablished;

    /// <summary>
    /// The BYOK options this client was constructed with, or <see langword="null"/> when in
    /// standard Copilot auth mode. Exposed internally for factory wiring tests.
    /// </summary>
    internal CopilotByokOptions? ByokOptions => this.byokOptions;

    /// <summary>
    /// The GitHub token this client was constructed with, or <see langword="null"/> when no
    /// explicit token was provided (SDK falls back to the logged-in Copilot user). Exposed
    /// internally for factory wiring tests.
    /// </summary>
    internal SensitiveValueLease? GitHubToken => this.gitHubToken;

    /// <summary>
    /// The explicit Copilot CLI executable path this client was constructed with or read from
    /// the <c>cliPath</c> model option, or <see langword="null"/> when the SDK resolves the CLI
    /// itself. Exposed internally for factory wiring tests.
    /// </summary>
    internal string? CliPath => this.cliPath;

    /// <summary>
    /// The model options this client was constructed with, forwarded verbatim by
    /// <c>AgentFactory</c>. Exposed internally for factory wiring tests.
    /// </summary>
    internal ModelOptions? ModelOptions => this.modelOptions;

    internal CopilotBuiltinToolPolicy? BuiltinToolPolicyForTest => this.builtinToolPolicy;

    /// <summary>
    /// Creates a new <see cref="CopilotSdkChatClient"/>.
    /// </summary>
    /// <param name="modelId">The Copilot model identifier (for example, <c>gpt-5</c>).</param>
    /// <param name="displayName">A human-readable display name for the client.</param>
    /// <param name="gitHubToken">
    /// The GitHub token used to authenticate. When <see langword="null"/>, the SDK uses the
    /// logged-in Copilot user instead.
    /// </param>
    /// <param name="loggerFactory">Optional logger factory for SDK diagnostics.</param>
    /// <param name="byokOptions">
    /// Optional bring-your-own-key connection facts (provider string, endpoint, API key) pointing
    /// the session at a custom OpenAI-compatible endpoint instead of GitHub's hosted models. The
    /// remaining BYOK wire knobs (<c>wireApi</c>, <c>wireModel</c>, <c>headers</c>) are read from
    /// <paramref name="modelOptions"/> (issue #896).
    /// </param>
    /// <param name="cliPath">
    /// Optional explicit path to the Copilot CLI executable. When omitted, the <c>cliPath</c>
    /// model option is used; when that is also absent the application's bundled runtime is selected.
    /// </param>
    /// <param name="queueManager">
    /// Optional input-queue manager. When supplied, items added to non-held queues during a streaming
    /// turn are forwarded to the live Copilot session as immediate steering input.
    /// </param>
    /// <param name="modelOptions">
    /// Optional model-level options from the agent definition, forwarded verbatim by the factory.
    /// The client interprets provider-specific keys such as <c>cliPath</c>, <c>wireApi</c>,
    /// <c>wireModel</c>, and <c>headers</c>; the working directory is no longer read from model
    /// options (issue #896) — it flows through <see cref="ChatOptions.AdditionalProperties"/>.
    /// </param>
    /// <param name="subAgentChatRegistry">
    /// Optional registry for sub-agent chat sessions. When supplied, sub-agent lifecycle events
    /// (<c>SubagentStartedEvent</c>, <c>SubagentCompletedEvent</c>, <c>SubagentFailedEvent</c>) are
    /// forwarded to the corresponding child <see cref="ISubAgentChat"/> sink.
    /// </param>
    /// <param name="accountUpsertService">
    /// Optional service that auto-creates a <c>user-account</c> entity when the first Copilot client
    /// session is established. When <see langword="null"/>, no upsert is performed.
    /// </param>
    public CopilotSdkChatClient(
        string modelId,
        string displayName,
        SensitiveValueLease? gitHubToken,
        ILoggerFactory? loggerFactory,
        CopilotByokOptions? byokOptions = null,
        string? cliPath = null,
        AgentInputQueueManager? queueManager = null,
        ModelOptions? modelOptions = null,
        ISubAgentChatRegistry? subAgentChatRegistry = null,
        IGitHubAccountUpsertService? accountUpsertService = null,
        SlashCommands.ISlashCommandRegistry? slashCommandRegistry = null,
        CopilotBuiltinToolPolicy? builtinToolPolicy = null,
        AgentExecutionTrustContext? executionTrustContext = null,
        IAccessBroker? accessBroker = null,
        CredentialUseLineage? credentialLineage = null,
        ISecretPlaceholderResolver? secretPlaceholderResolver = null,
        ICredentialAccessResult? credentialOwner = null,
        IAsyncDisposable? ownedSecretResolver = null,
        AccessPresentationScope accessPresentationScope = AccessPresentationScope.Runtime,
        AccessRequestor? credentialRequestor = null,
        CredentialUseDescriptor? credentialUse = null,
        Func<AccessPresentationScope>? accessPresentationScopeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

        this.modelId = modelId;
        this.displayName = displayName;
        this.gitHubToken = gitHubToken;
        this.credentials = new AgentCredentialLeaseSet(
            byokOptions?.ApiKeyLease ?? gitHubToken,
            modelOptions,
            secretPlaceholderResolver);
        this.accessBroker = accessBroker;
        this.credentialLineage = credentialLineage ?? new CredentialUseLineage();
        this.accessPresentationScope = accessPresentationScopeProvider ?? (() => accessPresentationScope);
        this.credentialRequestor = credentialRequestor;
        this.credentialUse = credentialUse;
        this.credentialOwner = credentialOwner;
        this.ownedSecretResolver = ownedSecretResolver;
        this.loggerFactory = loggerFactory;
        this.byokOptions = byokOptions;
        this.remoteProviderReference = GetStringModelOption(modelOptions, "remoteProvider");
        this.modelOptions = modelOptions;
        this.builtinToolPolicy = builtinToolPolicy;
        this.cliPath = string.IsNullOrWhiteSpace(cliPath) ? GetStringModelOption(modelOptions, "cliPath") : cliPath;
        this.modelExecutorName = GetStringModelOption(modelOptions, "executor");
        this.executionTrustContext = executionTrustContext;
        this.queueManager = queueManager;
        if (queueManager is not null)
            queueManager.RuntimeHandoffResolved += this.OnImmediateRuntimeHandoffResolved;
        this.subAgentChatRegistry = subAgentChatRegistry;
        this.accountUpsertService = accountUpsertService;
        this.copilotClientFactory = DefaultCopilotClientFactory.Instance;
        this.runtimeConnectionFactory = new CopilotRuntimeConnectionFactory();

        if (slashCommandRegistry is { } registry)
        {
            registry.Register(new SlashCommands.CopilotSdkWorkingDirectorySlashCommandHandler(this));
            registry.Register(new SlashCommands.CopilotSdkModelSlashCommandHandler(this));
        }
    }

    // Called under subAgentStateGate. A reservation or accepted predecessor alone cannot settle a task.
    private void ObserveHostedTaskTerminal(string call, TaskTerminalEvidence terminal)
    {
        if (this.subAgentStates.AppliedHostedStartGeneration(call, terminal.HostedStart) is null) return;
        if (!this.unresolvedTaskTerminals.TryGetValue(call, out var prior) ||
            prior.HostedStart != terminal.HostedStart || terminal.Refines(prior))
            this.unresolvedTaskTerminals[call] = terminal;
        this.ReconcileTaskTerminal(call);
    }

    private void ReconcileTaskTerminal(string call)
    {
        if (!this.unresolvedTaskTerminals.TryGetValue(call, out var terminal)) return;
        var generation = this.subAgentStates.AppliedHostedStartGeneration(call, terminal.HostedStart);
        if (generation is null ||
            this.childrenByToolCallId.TryGetValue(call, out var child) &&
            !this.subAgentStates.CanFinishInvocation(child.SessionId.Value, call, terminal.ObservedAt))
        {
            this.unresolvedTaskTerminals.Remove(call);
            return;
        }
        if (this.taskBindings.TryGetValue(terminal.Task, out var binding) && binding.Invocation == call &&
            this.subAgentStates.MatchOrAdoptTaskOccurrence(terminal.Task, binding.ChildKey, call, generation.Value, terminal.ObservedAt))
        {
            this.unresolvedTaskTerminals.Remove(call);
            this.ObserveTaskNotification(terminal.Task, terminal.State, terminal.EventId, terminal.ObservedAt,
                settledAgainstBindingSnapshot: true);
        }
        else if (this.subAgentStates.IsInvocationTerminal(call) ||
            this.lastTaskSnapshot.OfType<TaskInfoAgent>().Any(task => task.Id == terminal.Task &&
                (task.ToolCallId != call || task.StartedAt > terminal.ObservedAt)))
            this.unresolvedTaskTerminals.Remove(call);
    }

    /// <summary>
    /// Internal helper for test injection: sets a custom <see cref="ICopilotClientFactory"/>
    /// after construction.
    /// </summary>
    internal void SetCopilotClientFactoryForTest(ICopilotClientFactory factory)
    {
        this.copilotClientFactory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    internal void SetRuntimeConnectionFactoryForTest(ICopilotRuntimeConnectionFactory factory)
    {
        this.runtimeConnectionFactory = factory
            ?? throw new ArgumentNullException(nameof(factory));
        this.runtimeConnectionSelectionTask = null;
    }

    /// <summary>
    /// Supplies the shared executor-bindings map and transport registry used to honour a
    /// <c>model.options.executor</c> binding (issue #1443). When the model's resolved
    /// connection-descriptor is non-local, <see cref="EnsureSessionAsync"/> obtains the innermost SDK
    /// session over a transport instead of the in-process CLI factory. Passing <see langword="null"/>
    /// for either argument keeps the behaviour-preserving in-process path.
    /// </summary>
    internal void ConfigureExecutorRouting(
        ExecutorBindings? bindings,
        ITransportFactoryRegistry? registry,
        bool requiresRemoteProvider = false)
    {
        this.executorBindings = bindings;
        this.executorTransportFactoryRegistry = registry;
        this.requiresRemoteProvider |= requiresRemoteProvider;
    }

    internal void ConfigureRemoteSessionLifecycleForTest(
        TimeProvider timeProvider,
        TimeSpan startupTimeout,
        TimeSpan terminalTimeout)
    {
        this.remoteSessionTimeProvider = timeProvider
            ?? throw new ArgumentNullException(nameof(timeProvider));
        this.remoteSessionStartupTimeout = startupTimeout;
        this.remoteSessionTerminalTimeout = terminalTimeout;
    }

    /// <summary>
    /// Test seam (issue #1443): resolves the model's executor binding to a session-only remote
    /// <see cref="ICopilotClient"/>, or <see langword="null"/> when the model runs in-process. Exposes
    /// the private routing decision so it can be asserted without spinning up a live streaming turn.
    /// </summary>
    internal Task<ICopilotClient?> ResolveRemoteClientForTestAsync(CancellationToken cancellationToken = default)
        => this.TryCreateRemoteClientAsync(cancellationToken);

    /// <summary>
    /// Builds the Copilot SDK <see cref="ProviderConfig"/> for a BYOK session. The provider type
    /// is derived from the agent definition's provider string (<c>openai</c> → <c>openai</c>,
    /// <c>azure-openai</c> → <c>azure</c>) and the wire knobs (<c>wireApi</c>, <c>wireModel</c>,
    /// <c>headers</c>) are read from the model options — the SDK, not the factory, is responsible
    /// for interpreting them (issue #896).
    /// </summary>
    public static ProviderConfig CreateProviderConfig(
        CopilotByokOptions byokOptions,
        string modelId,
        ModelOptions? modelOptions = null)
    {
        ArgumentNullException.ThrowIfNull(byokOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        var providerConfig = new ProviderConfig
        {
            Type = MapProviderType(byokOptions.Provider),
            WireApi = GetStringModelOption(modelOptions, "wireApi") ?? "chat-completions",
            BaseUrl = byokOptions.BaseUrl,
            ModelId = modelId,
            WireModel = GetStringModelOption(modelOptions, "wireModel"),
        };

        if (modelOptions?.AdditionalProperties?.TryGetValue("headers", out var headersObj) == true
            && headersObj is System.Collections.Generic.IDictionary<string, object> rawHeaders)
        {
            providerConfig.Headers = rawHeaders
                .Where(static kvp => kvp.Value is string)
                .ToDictionary(static kvp => kvp.Key, static kvp => (string)kvp.Value!);
        }

        return providerConfig;
    }

    // Maps the agent-definition provider string to the provider type understood by the Copilot
    // runtime. Derived from the provider string rather than a model option so there is a single
    // source of truth (issue #896).
    private static string MapProviderType(string provider) => provider switch
    {
        "azure-openai" => "azure",
        _ => provider,
    };

    private static string? GetStringModelOption(ModelOptions? modelOptions, string key)
        => modelOptions?.AdditionalProperties?.TryGetValue(key, out var value) == true
            ? value as string
            : null;

    /// <summary>
    /// Builds the Copilot SDK <see cref="SessionConfig"/> for a turn, forwarding the agent's
    /// model, BYOK provider, reasoning effort, system instructions, working directory, and—critically—its
    /// function tools. The Copilot CLI otherwise only exposes its own built-in tools, so without forwarding
    /// <see cref="ChatOptions.Tools"/> the workspace <see cref="AIFunction"/>s (for example
    /// <c>workspaces_entity_get</c>) never reach the model. When <see cref="ChatOptions.ModelId"/>
    /// is set it selects the model for this session, overriding the constructor-fixed model id
    /// (issue #896).
    /// </summary>
    public static SessionConfig BuildSessionConfig(
        string modelId,
        CopilotByokOptions? byokOptions,
        ChatOptions? options,
        ModelOptions? modelOptions = null,
        CopilotBuiltinToolPolicy? builtinToolPolicy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        var effectiveModelId = GetEffectiveModelId(modelId, options);

        var sessionConfig = new SessionConfig
        {
            Model = effectiveModelId,
            Streaming = true,
            OnPermissionRequest = PermissionHandler.ApproveAll,
        };

        if (byokOptions is not null)
        {
            sessionConfig.Provider = CreateProviderConfig(byokOptions, effectiveModelId, modelOptions);
        }

        var reasoningEffort = MapReasoningEffort(options?.Reasoning?.Effort);
        if (reasoningEffort is not null)
        {
            sessionConfig.ReasoningEffort = reasoningEffort;
        }

        if (!string.IsNullOrWhiteSpace(options?.Instructions))
        {
            sessionConfig.SystemMessage = new SystemMessageConfig { Content = options.Instructions };
        }

        var workingDirectory = GetWorkingDirectory(options);
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            sessionConfig.WorkingDirectory = workingDirectory;
        }

        var tools = options?.Tools?.OfType<AIFunctionDeclaration>().ToList();
        if (tools is { Count: > 0 })
        {
            sessionConfig.Tools = tools;
        }

        ApplyBuiltinToolPolicy(sessionConfig, builtinToolPolicy);

        return sessionConfig;
    }

    /// <summary>
    /// Builds the Copilot SDK <see cref="ResumeSessionConfig"/> for resuming a previously created
    /// session. Mirrors <see cref="BuildSessionConfig"/> so a resumed session is configured with the
    /// same model, BYOK provider, reasoning effort, system instructions, working directory, and function
    /// tools (issue #3).
    /// </summary>
    public static ResumeSessionConfig BuildResumeSessionConfig(
        string modelId,
        CopilotByokOptions? byokOptions,
        ChatOptions? options,
        ModelOptions? modelOptions = null,
        CopilotBuiltinToolPolicy? builtinToolPolicy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        var effectiveModelId = GetEffectiveModelId(modelId, options);

        var resumeConfig = new ResumeSessionConfig
        {
            Model = effectiveModelId,
            Streaming = true,
            OnPermissionRequest = PermissionHandler.ApproveAll,
        };

        if (byokOptions is not null)
        {
            resumeConfig.Provider = CreateProviderConfig(byokOptions, effectiveModelId, modelOptions);
        }

        var reasoningEffort = MapReasoningEffort(options?.Reasoning?.Effort);
        if (reasoningEffort is not null)
        {
            resumeConfig.ReasoningEffort = reasoningEffort;
        }

        if (!string.IsNullOrWhiteSpace(options?.Instructions))
        {
            resumeConfig.SystemMessage = new SystemMessageConfig { Content = options.Instructions };
        }

        var workingDirectory = GetWorkingDirectory(options);
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            resumeConfig.WorkingDirectory = workingDirectory;
        }

        var tools = options?.Tools?.OfType<AIFunctionDeclaration>().ToList();
        if (tools is { Count: > 0 })
        {
            resumeConfig.Tools = tools;
        }

        ApplyBuiltinToolPolicy(resumeConfig, builtinToolPolicy);

        return resumeConfig;
    }

    private static void ApplyBuiltinToolPolicy(SessionConfig config, CopilotBuiltinToolPolicy? policy)
    {
        if (policy?.AvailableTools is { } available)
        {
            config.AvailableTools = available.ToList();
        }

        if (policy?.ExcludedTools is { } excluded)
        {
            config.ExcludedTools = excluded.ToList();
        }
    }

    private static void ApplyBuiltinToolPolicy(ResumeSessionConfig config, CopilotBuiltinToolPolicy? policy)
    {
        if (policy?.AvailableTools is { } available)
        {
            config.AvailableTools = available.ToList();
        }

        if (policy?.ExcludedTools is { } excluded)
        {
            config.ExcludedTools = excluded.ToList();
        }
    }

    /// <summary>
    /// Sets the Copilot SDK session id to resume on the next (first) session creation, so the CLI
    /// session and its conversation history survive a restart (issue #3). The id is consumed once:
    /// later session recreations (for example after a tool-set change) always create a fresh session.
    /// </summary>
    internal void SetResumeSessionId(string? sessionId)
    {
        this.pendingResumeSessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
    }

    /// <summary>
    /// Overrides the working directory used for the next Copilot session creation or resumption,
    /// so that <see cref="EnsureSessionAsync"/> immediately detects a signature change and resumes
    /// with the new working directory on the next turn — without waiting for the new value to be
    /// persisted to the agent-session entity's parameter store.
    /// </summary>
    internal void SetWorkingDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        this.workingDirectoryOverride = path;
    }

    /// <summary>
    /// The working-directory override set by <see cref="SetWorkingDirectory"/>, or
    /// <see langword="null"/> when no in-process override has been applied.
    /// Exposed internally for unit-test assertions.
    /// </summary>
    internal string? WorkingDirectoryOverride => this.workingDirectoryOverride;

    internal bool IsLocalDocumentFileSystem => !this.requiresRemoteProvider
        && (this.executorBindings is null
            ? string.IsNullOrWhiteSpace(this.modelExecutorName)
            : IsLocalDescriptor(this.executorBindings.ResolveComponent(this.modelExecutorName)));

    /// <summary>
    /// Changes the active model for this client. When a session is already live, the model is
    /// retuned in place via <see cref="ICopilotSession.SetModelAsync"/> so the conversation history
    /// is preserved (issue #1418); the cached session signature is left intact so the next turn
    /// reuses the same session rather than recreating it. When no session is live yet, the model id
    /// is simply stashed and applied by the next created/resumed session.
    /// </summary>
    internal Func<IDisposable>? EnterModelMutation { get; set; }

    public async Task SetModelIdAsync(string modelId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        using var mutation = this.EnterModelMutation?.Invoke();

        if (this.copilotSession is { } session)
        {
            await session.SetModelAsync(modelId, cancellationToken).ConfigureAwait(false);
        }

        this.modelId = modelId;
        this.ModelChanged?.Invoke(this, EventArgs.Empty);

        // No live session yet: BuildSessionConfig/BuildResumeSessionConfig already read this.modelId
        // when the next session is created or resumed.
    }

    /// <summary>
    /// Returns the models available from the Copilot backend.
    /// Ensures the <see cref="CopilotClient"/> is started before calling
    /// <see cref="CopilotClient.ListModelsAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<GitHub.Copilot.ModelInfo>> ListModelsAsync(CancellationToken cancellationToken)
    {
        await this.EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        return await this.copilotClient!.ListModelsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ensures the <see cref="CopilotClient"/> is started without creating a full session.
    /// </summary>
    private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (this.copilotClient is not null)
        {
            return;
        }

        await this.sessionInitializationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.copilotClient is not null)
            {
                return;
            }

            var client = await this.TryCreateRemoteClientAsync(cancellationToken).ConfigureAwait(false)
                ?? await this.CreateClientAsync(workingDirectory: null, cancellationToken).ConfigureAwait(false);
            try
            {
                await StartClientAsync(client, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    await DisposeRuntimeConnectionSelectionAsync().ConfigureAwait(false);
                }
                throw;
            }
            this.copilotClient = client;
        }
        finally
        {
            this.sessionInitializationLock.Release();
        }
    }

    /// <summary>
    /// Starts the Copilot client, translating the SDK's raw "Copilot runtime not found" failure
    /// into a message that makes sense for an installed, signed application (issue #1376). The SDK
    /// resolves its CLI strictly from <c>AppContext.BaseDirectory\runtimes\&lt;rid&gt;\native\copilot.exe</c>
    /// and, when it is missing, tells the caller to "restore the NuGet package" — advice that is
    /// meaningless to an end user of a packaged build. Phantom.Workspaces bundles that runtime as a
    /// loose file in the installed payload, so a missing runtime means the installation is damaged;
    /// point the user at reinstalling or at the manual <c>cliPath</c> override instead.
    /// </summary>
    private static async Task StartClientAsync(ICopilotClient client, CancellationToken cancellationToken)
    {
        try
        {
            await client.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRuntimeNotFound(ex))
        {
            throw new InvalidOperationException(RuntimeMissingMessage, ex);
        }
    }

    internal Task<CopilotClientOptions> CreateClientOptionsForTestAsync(
        string? workingDirectory,
        CancellationToken cancellationToken = default) =>
        CreateClientOptionsAsync(workingDirectory, cancellationToken);

    private async Task<CopilotClientOptions> CreateClientOptionsAsync(
        string? workingDirectory,
        CancellationToken cancellationToken)
    {
        var selection = await GetRuntimeConnectionSelectionAsync(cancellationToken)
            .ConfigureAwait(false);
        var clientOptions = new CopilotClientOptions
        {
            Logger = this.loggerFactory?.CreateLogger<CopilotClient>(),
            Mode = this.builtinToolPolicy?.ClientMode ?? CopilotClientMode.CopilotCli,
            Connection = selection?.Connection
                ?? RuntimeConnection.ForStdio(!string.IsNullOrWhiteSpace(this.cliPath)
                    ? this.cliPath
                    : CopilotRuntimeConnectionFactory.GetBundledCliPath(
                        AppContext.BaseDirectory, RuntimeInformation.RuntimeIdentifier)),
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
            clientOptions.WorkingDirectory = workingDirectory;
        if (clientOptions.Mode == CopilotClientMode.Empty)
        {
            clientOptions.BaseDirectory = !string.IsNullOrWhiteSpace(workingDirectory)
                ? workingDirectory
                : Directory.GetCurrentDirectory();
        }

        var diagnosticLogger = this.loggerFactory?
            .CreateLogger<CopilotRuntimeConnectionFactory>();
        foreach (var diagnostic in (selection?.Diagnostics ?? []).Where(
                     item => item.Severity == TrustProfilePolicyDiagnosticSeverity.Warning))
        {
            diagnosticLogger?.LogWarning(
                "Copilot MXC policy warning {Code}: {Message}",
                diagnostic.Code,
                diagnostic.Message);
        }

        return clientOptions;
    }

    private async Task<ICopilotClient> CreateClientAsync(
        string? workingDirectory,
        CancellationToken cancellationToken)
    {
        var options = await this.CreateClientOptionsAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        return await this.credentials.UseAsync((material, _, _) =>
        {
            options.GitHubToken = this.byokOptions is null ? material : null;
            options.UseLoggedInUser = this.gitHubToken is null ? null : false;
            var client = this.copilotClientFactory.Create(options);
            return Task.FromResult<ICopilotClient>(new CredentialBoundCopilotClient(
                client,
                this.credentials,
                this.byokOptions));
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CopilotRuntimeConnectionLease?> GetRuntimeConnectionSelectionAsync(
        CancellationToken cancellationToken)
    {
        if (this.executionTrustContext is null)
            return null;

        Task<CopilotRuntimeConnectionLease> selectionTask;
        lock (this.runtimeConnectionGate)
        {
            selectionTask = this.runtimeConnectionSelectionTask
                ??= this.runtimeConnectionFactory.CreateConnectionAsync(
                    this.executionTrustContext,
                    this.cliPath,
                    CancellationToken.None);
        }
        return await selectionTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask DisposeRuntimeConnectionSelectionAsync()
    {
        Task<CopilotRuntimeConnectionLease>? selectionTask;
        lock (this.runtimeConnectionGate)
        {
            selectionTask = this.runtimeConnectionSelectionTask;
            this.runtimeConnectionSelectionTask = null;
        }
        if (selectionTask is null)
            return;
        try
        {
            var selection = await selectionTask.ConfigureAwait(false);
            await selection.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // A failed selection cannot own a successfully returned policy lease.
        }
    }

    /// <summary>
    /// True when the exception is the SDK's "Copilot runtime not found" failure raised because the
    /// packaged <c>copilot.exe</c> is absent from <c>AppContext.BaseDirectory\runtimes\...\native</c>.
    /// </summary>
    private static bool IsRuntimeNotFound(Exception ex) =>
        (ex is InvalidOperationException
            && ex.Message.Contains("Copilot runtime not found", StringComparison.OrdinalIgnoreCase))
        || (ex is Win32Exception { NativeErrorCode: 2 or 3 }
            && ex.Message.Contains(
                CopilotRuntimeConnectionFactory.GetBundledCliPath(
                    AppContext.BaseDirectory, RuntimeInformation.RuntimeIdentifier),
                StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The installed-app-friendly replacement for the SDK's runtime-not-found message. It must not
    /// tell a signed-installer user to "restore the NuGet package" (issue #1376).
    /// </summary>
    internal const string RuntimeMissingMessage =
        "The packaged GitHub Copilot runtime (copilot.exe) is missing from this installation. It is " +
        "expected next to the application at runtimes\\<rid>\\native\\copilot.exe. Reinstall or " +
        "repair Phantom.Workspaces to restore the bundled runtime, or set the 'cliPath' model option " +
        "(equivalently RuntimeConnection.ForStdio) to point at an installed GitHub Copilot CLI.";

    /// <summary>
    /// Injects the <see cref="IRunningAgentChatFactory"/> and <see cref="ISubAgentTable"/> that
    /// <see cref="CopilotSubAgentRouter"/> uses to create and register sub-agent
    /// <see cref="AgentChat"/> instances when a <c>SubagentStartedEvent</c> arrives.
    /// Called from <see cref="AgentChat.InitializeAsync"/> after the client has been created.
    /// Fix #1109/#1110: both dependencies are now mandatory — the router no longer has a
    /// registry-only fallback, and passing null would silently misroute sub-agent output into
    /// the parent transcript at construction time.
    /// </summary>
    internal void SetSubAgentDependencies(IRunningAgentChatFactory factory, ISubAgentTable table)
    {
        this.runningAgentChatFactory = factory ?? throw new ArgumentNullException(nameof(factory));
        this.subAgentTable = table ?? throw new ArgumentNullException(nameof(table));
    }

    private void RegisterSubAgent(string agentId, string? toolCallId, SubAgent child)
    {
        lock (this.subAgentStateGate)
        {
            if (!string.IsNullOrEmpty(agentId)) this.childrenByAgentId[agentId] = child;
            if (!string.IsNullOrEmpty(toolCallId)) this.childrenByToolCallId[toolCallId] = child;
            this.childRoutingKeys[child.SessionId.Value] = (agentId, toolCallId);
            this.ApplyPendingLifecycleEvents(child);
            if (toolCallId is { Length: > 0 } && !this.subAgentStates.HasInvocation(toolCallId))
                this.subAgentStates.Apply(new(child.SessionId.Value, CopilotSubAgentLifecycleLayer.Invocation,
                    "running", InvocationToolCallId: toolCallId));
            foreach (var entry in this.lastLiveSessionSnapshot.Where(e => e.SessionId == agentId))
                this.ApplyRegistryEntry(entry, this.lastLiveSessionBoundary);
            this.ProjectSubAgent(child, "running");
            foreach (var task in this.lastTaskSnapshot.OfType<TaskInfoAgent>()
                         .Where(t => t.ToolCallId == toolCallId || t.Id == agentId))
                this.ApplyTask(task);
        }
    }

    internal void RegisterRestoredSubAgent(SubAgent child)
    {
        if (!CopilotSubAgentIdentity.TryRead(child.SessionId.Value, out var agentId, out var toolCallId))
            return;
        lock (this.subAgentStateGate)
        {
            this.childrenByAgentId[agentId] = child;
            if (toolCallId.Length != 0) this.childrenByToolCallId[toolCallId] = child;
            this.childRoutingKeys[child.SessionId.Value] = (agentId, toolCallId);
            if (child.LifecycleState is { } persistedState && toolCallId.Length != 0
                && !this.subAgentStates.HasInvocation(toolCallId))
                this.subAgentStates.Apply(new(child.SessionId.Value, CopilotSubAgentLifecycleLayer.Invocation,
                    persistedState, InvocationToolCallId: toolCallId, ObservedAt: child.LifecycleObservedAt));
            this.ApplyPendingLifecycleEvents(child);
            foreach (var entry in this.lastLiveSessionSnapshot.Where(e => e.SessionId == agentId))
                this.ApplyRegistryEntry(entry, this.lastLiveSessionBoundary);
            foreach (var task in this.lastTaskSnapshot.OfType<TaskInfoAgent>()
                         .Where(t => t.Id == agentId || t.ToolCallId == toolCallId))
                this.ApplyTask(task);
        }
    }

    private async Task RefreshLiveSessionStatesAsync(CancellationToken cancellationToken)
    {
        if (this.copilotClient is null) return;
        await this.liveSessionFetchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long boundary;
            lock (this.subAgentStateGate) boundary = this.subAgentStates.Generation;
            var entries = await this.copilotClient.ListLiveSessionStatesAsync(cancellationToken).ConfigureAwait(false);
            foreach (var revision in entries.Select(entry => entry.StatusRevision).OfType<long>())
                this.liveSessionGeneration = Math.Max(this.liveSessionGeneration, revision);
            var generation = ++this.liveSessionGeneration;
            lock (this.subAgentStateGate)
            {
                var present = entries.Select(entry => entry.SessionId).ToHashSet(StringComparer.Ordinal);
                foreach (var old in this.lastLiveSessionSnapshot.Where(entry =>
                             entry.SessionId is { } id && !present.Contains(id)))
                {
                    if (this.childrenByAgentId.TryGetValue(old.SessionId!, out var child))
                    {
                        this.subAgentStates.RemoveSession(child.SessionId.Value, boundary);
                        this.ProjectSubAgent(child, "completed");
                    }
                }
                this.lastLiveSessionSnapshot = entries.Select(entry => new AgentRegistryLiveTargetEntry
                {
                    SessionId = entry.SessionId,
                    Status = entry.Status,
                    StatusRevision = entry.StatusRevision ?? generation,
                }).ToArray();
                this.lastLiveSessionBoundary = boundary;
                foreach (var entry in this.lastLiveSessionSnapshot) this.ApplyRegistryEntry(entry, boundary);
            }
            this.LiveSessionSnapshotApplied?.Invoke(this.lastLiveSessionSnapshot);
        }
        finally { this.liveSessionFetchGate.Release(); }
    }

    private void ApplyRegistryEntry(AgentRegistryLiveTargetEntry entry, long? executionBoundary = null)
    {
        if (entry.SessionId is not { } sessionId || entry.Status is not { } status
            || !this.childrenByAgentId.TryGetValue(sessionId, out var child))
        {
            this.LogLifecycleDecisionCore("host-sessions", "reconcile", "uncorrelated");
            return;
        }
        var applied = this.subAgentStates.Apply(new(child.SessionId.Value, CopilotSubAgentLifecycleLayer.Session,
            status.Value, StatusRevision: entry.StatusRevision, ExecutionBoundary: executionBoundary));
        if (applied) this.ProjectSubAgent(child, status.Value);
        this.LogLifecycleDecisionCore("host-sessions", "reconcile", applied ? "applied" : "stale", child.SessionId.Value);
    }

    internal bool IsInvocationTerminal(string toolCallId)
    {
        lock (this.subAgentStateGate) return this.subAgentStates.IsInvocationTerminal(toolCallId);
    }

    private void ApplyPendingLifecycleEvents(SubAgent child)
    {
        foreach (var pending in this.pendingLifecycleEvents.Where(item =>
                     this.childrenByAgentId.GetValueOrDefault(item.Event.AgentId ?? "") == child
                     || (GetInvocationId(item.Event) is { } id && this.childrenByToolCallId.GetValueOrDefault(id) == child))
                 .ToArray())
        {
            this.pendingLifecycleEvents.Remove(pending);
            this.ObserveSubAgentLifecycle(pending.Event, pending.ActivityEpoch, pending.Route, pending.ActivityAlreadyObserved,
                startReservation: pending.StartReservation);
            if (pending.Terminal is { } terminal && GetInvocationId(pending.Event) is { } call)
                this.ObserveHostedTaskTerminal(call, terminal);
        }
    }

    private static string? GetInvocationId(SessionEvent e) => e switch
    {
        SubagentStartedEvent started => started.Data?.ToolCallId,
        SubagentCompletedEvent completed => completed.Data?.ToolCallId,
        SubagentFailedEvent failed => failed.Data?.ToolCallId,
        _ => null,
    };

    private void ApplyTaskSnapshot(IReadOnlyList<TaskInfo> snapshot)
    {
        lock (this.subAgentStateGate)
        {
            var previousGenerations = snapshot.OfType<TaskInfoAgent>()
                .ToDictionary(task => task.Id, task => this.subAgentStates.InvocationGeneration(task.ToolCallId),
                    StringComparer.Ordinal);
            this.lastTaskSnapshot = snapshot;
            foreach (var task in snapshot.OfType<TaskInfoAgent>())
                if (this.FindTaskChild(task) is { } bound)
                    this.taskBindings[task.Id] = (bound.SessionId.Value, task.ToolCallId);
            var requests = snapshot.OfType<TaskInfoAgent>().Select(task =>
            {
                var child = this.FindTaskChild(task);
                return child is null ? null : new ApplySubAgentStateRequest(
                    child.SessionId.Value, CopilotSubAgentLifecycleLayer.Task,
                    task.Status.Value, TaskId: task.Id, InvocationToolCallId: task.ToolCallId,
                    ObservedAt: this.lastObservedSdkTimestamp, TaskStartedAt: task.StartedAt);
            }).OfType<ApplySubAgentStateRequest>().ToArray();
            this.subAgentStates.ReplaceTasks(requests);
            foreach (var task in snapshot.OfType<TaskInfoAgent>())
            {
                if (task.Status == GitHub.Copilot.Rpc.TaskStatus.Running
                    && previousGenerations[task.Id] != this.subAgentStates.InvocationGeneration(task.ToolCallId)
                    && this.FindTaskChild(task)?.AgentChat is { } resumed
                    && resumed.GetService(typeof(ICopilotSubAgentReceiver)) is CopilotSubAgentChatClient receiver
                    && receiver.BeginInvocation())
                    resumed.RequestHostedFollowUp();
            }
            foreach (var child in this.childrenByAgentId.Values.Concat(this.childrenByToolCallId.Values).Distinct())
            {
                var task = snapshot.OfType<TaskInfoAgent>().LastOrDefault(t => this.FindTaskChild(t) == child);
                this.ProjectSubAgent(child, task?.Status.Value
                    ?? this.subAgentStates.LastNonrunningTaskState(child.SessionId.Value)
                    ?? "completed");
                this.LogLifecycleDecisionCore("tasks", "reconcile", task is null ? "evicted-history-retained" : "applied", child.SessionId.Value);
                var outcome = this.subAgentStates.Project(child.SessionId.Value);
                if (task is not null && !this.subAgentStates.IsActive(child.SessionId.Value)
                    && !this.DeferRoutedTerminal(child, outcome)
                    && child.AgentChat?.GetService(typeof(ICopilotSubAgentReceiver)) is ICopilotSubAgentReceiver receiver)
                {
                    if (outcome == "cancelled")
                        receiver.Fail(new OperationCanceledException("Sub-agent task was cancelled."));
                    else if (outcome == "failed")
                        receiver.Fail(new AgentSubagentFailedException("Sub-agent task failed."));
                    else if (task.Status == GitHub.Copilot.Rpc.TaskStatus.Idle
                        || task.Status == GitHub.Copilot.Rpc.TaskStatus.Completed)
                        receiver.Complete();
                }
            }
        }
    }

    private SubAgent? FindTaskChild(TaskInfoAgent task) =>
        this.childrenByToolCallId.GetValueOrDefault(task.ToolCallId)
        ?? this.childrenByAgentId.GetValueOrDefault(task.Id);

    private void ApplyTask(TaskInfoAgent task)
    {
        var child = this.FindTaskChild(task);
        if (child is null) return;
        this.taskBindings[task.Id] = (child.SessionId.Value, task.ToolCallId);
        this.subAgentStates.Configure(child.SessionId.Value, new(ExecutionMode: task.ExecutionMode?.Value));
        var applied = this.subAgentStates.Apply(new(child.SessionId.Value, CopilotSubAgentLifecycleLayer.Task,
            task.Status.Value, TaskId: task.Id, InvocationToolCallId: task.ToolCallId,
            ObservedAt: this.lastObservedSdkTimestamp, TaskStartedAt: task.StartedAt));
        if (applied && (task.Status == GitHub.Copilot.Rpc.TaskStatus.Completed
            || task.Status == GitHub.Copilot.Rpc.TaskStatus.Failed
            || task.Status == GitHub.Copilot.Rpc.TaskStatus.Cancelled))
            this.subAgentStates.Apply(new(child.SessionId.Value, CopilotSubAgentLifecycleLayer.Invocation,
                task.Status.Value, InvocationToolCallId: task.ToolCallId));
        this.ProjectSubAgent(child, task.Status.Value);
        this.ReconcileTaskTerminal(task.ToolCallId);
    }

    private void ReprojectAfterInvocation(string agentId, string? toolCallId)
    {
        lock (this.subAgentStateGate)
        {
            var child = this.childrenByAgentId.GetValueOrDefault(agentId)
                ?? (toolCallId is not null ? this.childrenByToolCallId.GetValueOrDefault(toolCallId) : null);
            if (child is null) return;
            this.ProjectSubAgent(child, this.subAgentStates.Project(child.SessionId.Value));
        }
    }

    private bool RouterOwnsChild(CopilotSubAgentRouter router, SubAgent child)
    {
        var keys = this.childRoutingKeys.GetValueOrDefault(child.SessionId.Value);
        return child.AgentChat is { } chat && router.OwnsChild(chat, keys.Agent, keys.Invocation);
    }

    private bool DeferRoutedTerminal(SubAgent child, string state, Exception? error = null)
    {
        if (state == "unknown" || child.AgentChat is not { } chat || this.currentRouter is not { } router
            || !this.RouterOwnsChild(router, child)) return false;
        var keys = this.childRoutingKeys.GetValueOrDefault(child.SessionId.Value);
        var generation = this.subAgentStates.InvocationGeneration(keys.Invocation);
        if (this.deferredReceiverEnds.TryGetValue(chat, out var previous) && previous.Router == router
            && previous.Invocation == keys.Invocation && previous.Generation == generation)
        {
            this.deferredReceiverEnds[chat] = (router, child, keys.Invocation, generation, error ?? previous.Error);
            return true;
        }
        this.deferredReceiverEnds[chat] = (router, child, keys.Invocation, generation, error);
        router.EnqueueCompletion(() => this.FinishDeferredReceiverAsync(router, child));
        return true;
    }

    private async Task FinishDeferredReceiverAsync(CopilotSubAgentRouter router, SubAgent child)
    {
        Task? retire;
        string? invocation;
        long? generation;
        lock (this.subAgentStateGate)
        {
            if (child.AgentChat is not { } chat || !this.deferredReceiverEnds.TryGetValue(chat, out var deferred)
                || deferred.Router != router) return;
            var keys = this.childRoutingKeys.GetValueOrDefault(child.SessionId.Value);
            if (router.HasPendingContent(keys.Agent, keys.Invocation)) return;
            this.deferredReceiverEnds.Remove(chat);
            var outcome = this.subAgentStates.Project(child.SessionId.Value);
            if (deferred.Generation != this.subAgentStates.InvocationGeneration(deferred.Invocation)
                || !this.subAgentStates.CanFinishInvocation(child.SessionId.Value, deferred.Invocation, DateTimeOffset.MaxValue)
                || outcome is "running" or "unknown") return;
            if (chat.GetService(typeof(ICopilotSubAgentReceiver)) is ICopilotSubAgentReceiver receiver)
            {
                if (outcome == "cancelled") receiver.Fail(new OperationCanceledException("Sub-agent execution was cancelled."));
                else if (outcome == "failed") receiver.Fail(deferred.Error ?? new AgentSubagentFailedException("Sub-agent task failed."));
                else receiver.Complete();
            }
            invocation = deferred.Invocation;
            generation = deferred.Generation;
            retire = router.RetireChildAsync(chat);
        }
        if (retire is not null) await retire.ConfigureAwait(false);
        this.SubAgentReceiverEndProcessed?.Invoke(child.SessionId.Value, invocation, generation);
    }

    private async Task RetryDeferredReceiverEndsAsync(CopilotSubAgentRouter router)
    {
        SubAgent[] children;
        lock (this.subAgentStateGate)
            children = this.deferredReceiverEnds.Values.Where(end => end.Router == router)
                .Select(end => end.Child).ToArray();
        foreach (var child in children)
            await this.FinishDeferredReceiverAsync(router, child).ConfigureAwait(false);
    }

    private async Task DetachRouterAsync(CopilotSubAgentRouter router)
    {
        Task[] finishing;
        lock (this.subAgentStateGate)
        {
            finishing = this.deferredReceiverEnds.Values.Where(end => end.Router == router)
                .Select(end => end.Child).ToArray()
                .Select(child => this.FinishDeferredReceiverAsync(router, child)).ToArray();
            if (ReferenceEquals(this.currentRouter, router)) this.currentRouter = null;
            foreach (var chat in this.deferredReceiverEnds.Where(pair => pair.Value.Router == router)
                         .Select(pair => pair.Key).ToArray())
                this.deferredReceiverEnds.Remove(chat);
        }
        await Task.WhenAll(finishing).ConfigureAwait(false);
    }

    private void ProjectSubAgent(SubAgent child, string terminalState, Exception? terminalError = null)
    {
        var state = this.subAgentStates.Project(child.SessionId.Value);
        var request = new ApplySubAgentStateRequest(child.SessionId.Value,
            CopilotSubAgentLifecycleLayer.Session, state);
        if (child.AgentChat is { } chat)
        {
            chat.ApplySubAgentLifecycleState(request);
            if (state != "running" && !this.DeferRoutedTerminal(child, state, terminalError)
                && chat.GetService(typeof(ICopilotSubAgentReceiver)) is ICopilotSubAgentReceiver receiver)
            {
                if (state == "cancelled") receiver.Fail(new OperationCanceledException("Sub-agent execution was cancelled."));
                else if (state == "failed") receiver.Fail(terminalError ?? new AgentSubagentFailedException("Sub-agent task failed."));
                else receiver.Complete();
                var keys = this.childRoutingKeys.GetValueOrDefault(child.SessionId.Value);
                this.SubAgentReceiverEndProcessed?.Invoke(child.SessionId.Value, keys.Invocation,
                    this.subAgentStates.InvocationGeneration(keys.Invocation));
            }
        }
        else child.SetRestoredLifecycleState(state);
    }

    private void ObserveSubAgentLifecycle(SessionEvent sessionEvent, string? activityEpoch = null,
        AgentExecutionActivitySource.HostedRoute? route = null, bool activityAlreadyObserved = false,
        bool projectionOnly = false, long? startReservation = null)
    {
        if (sessionEvent is AssistantTurnStartEvent && string.IsNullOrEmpty(sessionEvent.AgentId)) return;
        if (sessionEvent is SystemNotificationEvent notification)
        {
            if (!projectionOnly) this.ObserveTaskNotification(notification);
            return;
        }
        if (sessionEvent is not (SubagentStartedEvent or SubagentCompletedEvent or SubagentFailedEvent
            or SubagentConfiguredEvent or AssistantTurnStartEvent))
            return;

        lock (this.subAgentStateGate)
        {
            var alreadyApplied = sessionEvent.Id != Guid.Empty && this.seenLifecycleEvents.Contains(sessionEvent.Id);
            if (alreadyApplied && activityEpoch is null) return;
            if (!projectionOnly && !alreadyApplied && sessionEvent is SubagentStartedEvent)
                startReservation ??= this.subAgentStates.ReserveGeneration();
            var toolCallId = GetInvocationId(sessionEvent);
            var child = (!string.IsNullOrEmpty(sessionEvent.AgentId)
                ? this.childrenByAgentId.GetValueOrDefault(sessionEvent.AgentId)
                : null) ?? (!string.IsNullOrEmpty(toolCallId)
                    ? this.childrenByToolCallId.GetValueOrDefault(toolCallId)
                    : null);
            if (child is null)
            {
                if (alreadyApplied) return;
                var pending = sessionEvent.Id == Guid.Empty ? -1
                    : this.pendingLifecycleEvents.FindIndex(item => item.Event.Id == sessionEvent.Id);
                if (pending < 0 && !projectionOnly)
                    this.pendingLifecycleEvents.Add(new(sessionEvent, activityEpoch, route, activityAlreadyObserved, startReservation));
                else if (pending >= 0 && activityEpoch is not null)
                    this.pendingLifecycleEvents[pending] = this.pendingLifecycleEvents[pending] with
                    { ActivityEpoch = activityEpoch, Route = route, ActivityAlreadyObserved = activityAlreadyObserved };
                return;
            }
            if (projectionOnly && !alreadyApplied) return;
            if (sessionEvent is SubagentConfiguredEvent configured)
            {
                if (sessionEvent.Id != Guid.Empty && !this.seenLifecycleEvents.Add(sessionEvent.Id)) return;
                this.subAgentStates.Configure(child.SessionId.Value,
                    new(MultiTurn: configured.Data.MultiTurn, Model: configured.Data.Model));
                return;
            }
            if (!alreadyApplied && sessionEvent is SubagentStartedEvent started)
                this.subAgentStates.Configure(child.SessionId.Value, new(
                    ExecutionMode: started.Data.ExecutionMode, ParentTaskId: started.Data.ParentId, Model: started.Data.Model));
            if (sessionEvent is AssistantTurnStartEvent
                || sessionEvent is SubagentCompletedEvent or SubagentFailedEvent && string.IsNullOrEmpty(toolCallId))
                toolCallId = this.subAgentStates.CurrentInvocationId(child.SessionId.Value);
            if (string.IsNullOrEmpty(toolCallId)) return;
            if (sessionEvent.Id != Guid.Empty) this.seenLifecycleEvents.Add(sessionEvent.Id);
            var state = sessionEvent switch
            {
                SubagentStartedEvent or AssistantTurnStartEvent => "running",
                SubagentFailedEvent => "failed",
                SubagentCompletedEvent completed when completed.Data?.Cancelled == true => "cancelled",
                _ => "completed",
            };
            var terminal = sessionEvent is SubagentCompletedEvent or SubagentFailedEvent;
            var applied = !alreadyApplied && this.subAgentStates.Apply(new(child.SessionId.Value, CopilotSubAgentLifecycleLayer.Invocation,
                    state, sessionEvent.AgentId, InvocationToolCallId: toolCallId,
                    EventId: sessionEvent.Id == Guid.Empty ? null : sessionEvent.Id,
                    ParentEventId: sessionEvent.ParentId, ObservedAt: sessionEvent.Timestamp,
                    ExecutionBoundary: startReservation, ContinuesExecution: sessionEvent is AssistantTurnStartEvent));
            var current = this.subAgentStates.CanFinishInvocation(child.SessionId.Value, toolCallId, sessionEvent.Timestamp);
            var authoritativeTerminal = terminal && current &&
                (applied || this.subAgentStates.HasInvocationOutcome(child.SessionId.Value, toolCallId, state));
            var agent = sessionEvent.AgentId ?? this.childRoutingKeys.GetValueOrDefault(child.SessionId.Value).Agent;
            if (activityEpoch is not null && !string.IsNullOrEmpty(agent))
            {
                if (sessionEvent is SubagentStartedEvent && current &&
                    (applied || projectionOnly && this.subAgentStates.HasInvocationOutcome(child.SessionId.Value, toolCallId, "running")))
                {
                    if (!activityAlreadyObserved)
                    {
                        this.ExecutionActivity.Observe(sessionEvent, activityEpoch, agent);
                        route = this.ExecutionActivity.CaptureHostedRoute(agent, activityEpoch);
                    }
                    if (route is not null)
                    {
                        this.hostedActivityRoutes.Remove(child);
                        this.hostedActivityRoutes.Add(child, route);
                    }
                }
                else if (sessionEvent is AssistantTurnStartEvent turn &&
                    (applied || alreadyApplied && current &&
                        this.subAgentStates.HasInvocationOutcome(child.SessionId.Value, toolCallId, "running")))
                {
                    this.hostedActivityRoutes.TryGetValue(child, out var saved);
                    this.ExecutionActivity.ReopenHosted(agent, toolCallId, turn, activityEpoch, saved);
                }
                else if (authoritativeTerminal && !activityAlreadyObserved)
                    this.ExecutionActivity.Observe(sessionEvent, activityEpoch, agent);
            }
            if (applied)
            {
                this.ProjectSubAgent(child, state, sessionEvent is SubagentFailedEvent failed
                    ? new AgentSubagentFailedException(failed.Data.Error) : null);
                if (state == "running" && child.AgentChat is { } resumed
                    && resumed.GetService(typeof(ICopilotSubAgentReceiver)) is CopilotSubAgentChatClient receiver
                    && receiver.BeginInvocation())
                    resumed.RequestHostedFollowUp();
            }
            if (terminal && sessionEvent.Id != Guid.Empty && !alreadyApplied)
                this.acceptedTerminalGenerations[sessionEvent.Id] = authoritativeTerminal
                    ? this.subAgentStates.InvocationGeneration(toolCallId) : null;
            this.LogLifecycleDecision(sessionEvent, applied ? "applied" : "stale-or-duplicate", child.SessionId.Value);
        }
    }

    private void LogLifecycleDecision(SessionEvent value, string decision, string? childKey = null)
    {
        var classification = CopilotSdkEventContract.Classify(value.Type);
        if (value is not SystemNotificationEvent && classification.Category is not ("lifecycle" or "reconcile" or "unsupported")) return;
        this.LogLifecycleDecisionCore("SDK", classification.Category, decision, childKey);
    }

    private void LogLifecycleDecisionCore(string source, string category, string decision, string? childKey = null)
    {
        var logger = this.loggerFactory?.CreateLogger<CopilotSdkChatClient>();
        if (logger?.IsEnabled(LogLevel.Debug) != true) return;
        lock (this.subAgentStateGate)
        {
            if (this.lifecycleDiagnosticCount++ >= 128) return;
            var correlation = 0;
            if (childKey is not null && !this.lifecycleDiagnosticCorrelations.TryGetValue(childKey, out correlation))
                this.lifecycleDiagnosticCorrelations[childKey] = correlation = this.lifecycleDiagnosticCorrelations.Count + 1;
            logger.LogDebug(
                "Copilot lifecycle source {Source}; category {Category}; child correlation {Correlation}; epoch {Epoch}; state {State}; decision {Decision}.",
                source, category, correlation, this.subAgentStates.Generation,
                childKey is null ? "uncorrelated" : this.subAgentStates.Project(childKey), decision);
        }
    }

    private static (string? TaskId, string? State) ReadTaskNotification(SystemNotificationEvent notification) =>
        notification.Data?.Kind switch
        {
            SystemNotificationAgentIdle idle => (idle.AgentId, "idle"),
            SystemNotificationAgentCompleted completed => (completed.AgentId, completed.Status.Value),
            _ => (null, null),
        };

    private void ObserveTaskNotification(SystemNotificationEvent notification)
    {
        var (taskId, state) = ReadTaskNotification(notification);
        if (taskId is null || state is null) return;
        this.ObserveTaskNotification(taskId, state, notification.Id, notification.Timestamp, settledAgainstBindingSnapshot: false);
    }

    private void ObserveTaskNotification(string taskId, string state, Guid eventId, DateTimeOffset observedAt,
        bool settledAgainstBindingSnapshot)
    {
        lock (this.subAgentStateGate)
        {
            // Kind.AgentId is a task ID, never the envelope's child/session routing ID.
            if (!this.taskBindings.TryGetValue(taskId, out var binding)) return;
            var child = this.childrenByToolCallId.GetValueOrDefault(binding.Invocation);
            if (child is null || child.SessionId.Value != binding.ChildKey
                || !this.subAgentStates.CanFinishInvocation(binding.ChildKey, binding.Invocation, observedAt))
                return;
            var outcome = state == "idle" ? "completed" : state;
            var applied = this.subAgentStates.Apply(new(binding.ChildKey, CopilotSubAgentLifecycleLayer.Invocation,
                    outcome, InvocationToolCallId: binding.Invocation,
                    EventId: eventId == Guid.Empty ? null : eventId, ObservedAt: observedAt));
            if (settledAgainstBindingSnapshot &&
                (applied || this.subAgentStates.HasInvocationOutcome(binding.ChildKey, binding.Invocation, outcome)))
                this.subAgentStates.RecordTaskNotificationSettlement(taskId);
            if (applied)
                this.ProjectSubAgent(child, state);
            if (eventId != Guid.Empty)
                this.acceptedTerminalGenerations[eventId] = applied
                    ? this.subAgentStates.InvocationGeneration(binding.Invocation) : null;
        }
    }

    private async Task StartStateObserverAsync(ICopilotSession session, bool resumed, CancellationToken cancellationToken)
    {
        var activityEpoch = this.ExecutionActivity.BeginSession();
        lock (this.subAgentStateGate)
        {
            foreach (var barrier in this.terminalObservationBarriers.Values) barrier.TrySetCanceled();
            this.terminalObservationBarriers.Clear();
            this.stateObserverFailure = null;
        }
        var channel = Channel.CreateUnbounded<SessionEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        var liveRefreshRequests = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropWrite,
        });
        var shutdown = new CancellationTokenSource();
        if (this.stateObserverHistory is not { } history || history.SessionId != session.SessionId)
        {
            this.persistedEventCursor = null;
            this.unresolvedTaskTerminals.Clear();
            this.pendingLifecycleEvents.Clear();
            this.stateObserverHistory = history = (session.SessionId, new());
        }
        long taskBoundary = 0;
        var reconciler = new CopilotSdkSubAgentStateReconciler(async ct =>
        {
            lock (this.subAgentStateGate) taskBoundary = this.subAgentStates.Generation;
            return await session.ListTasksAsync(ct).ConfigureAwait(false);
        }, snapshot =>
        {
            lock (this.subAgentStateGate)
            {
                if (taskBoundary != this.subAgentStates.Generation)
                {
                    _ = this.stateReconciler?.InvalidateAsync();
                    return;
                }
                this.ApplyTaskSnapshot(snapshot);
                foreach (var call in this.unresolvedTaskTerminals.Keys.ToArray())
                    this.ReconcileTaskTerminal(call);
            }
        }, history.Ledger);
        this.stateObserverCancellation = shutdown;
        this.stateReconciler = reconciler;
        this.stateSubscription = session.Subscribe(e =>
        {
            if (GetPendingContentKey(e) is { } key) this.currentRouter?.EnqueueContent(key);
            channel.Writer.TryWrite(e);
        });
        if (resumed)
        {
            try
            {
                foreach (var persisted in await this.ReadPersistedSubAgentEventsAsync(session.SessionId, cancellationToken).ConfigureAwait(false))
                    await reconciler.ObserveEventAsync(persisted,
                        _ => Task.FromResult<IReadOnlyList<SessionEvent>>([]),
                        e => ObserveLifecycleWithTaskEvidence(e), liveProjection: false).ConfigureAwait(false);
            }
            catch (NotSupportedException) { }
        }
        try { await reconciler.InvalidateAsync().WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (NotSupportedException)
        {
            // Older/remote sessions may not expose the experimental RPC yet.
        }
        try { await this.RefreshLiveSessionStatesAsync(cancellationToken).ConfigureAwait(false); }
        catch (NotSupportedException) { }
        this.stateObserverPump = Task.Run(async () =>
        {
            try
            {
                await foreach (var e in channel.Reader.ReadAllAsync(shutdown.Token).ConfigureAwait(false))
                {
                    lock (this.subAgentStateGate)
                        if (this.lastObservedSdkTimestamp is null || e.Timestamp > this.lastObservedSdkTimestamp)
                            this.lastObservedSdkTimestamp = e.Timestamp;
                    // Even ephemeral invalidations participate in the predecessor chain.
                    bool unrepairedGap;
                    try
                    {
                        unrepairedGap = await reconciler.ObserveEventAsync(e,
                            ct => this.ReadPersistedSubAgentEventsAsync(session.SessionId, ct),
                            ObserveAcceptedEvent, promote: e => ProjectAcceptedEvent(e, projectionOnly: true)).ConfigureAwait(false);
                    }
                    catch (NotSupportedException)
                    {
                        await reconciler.ObserveWithoutReplayAsync(e, ObserveAcceptedEvent).ConfigureAwait(false);
                        unrepairedGap = true;
                    }
                    if (unrepairedGap || e is SessionBackgroundTasksChangedEvent or SessionIdleEvent
                        or AbortEvent or AgentInterruptedEvent
                        || CopilotSdkEventContract.Classify(e.Type).Category == "unsupported"
                        || e is SystemNotificationEvent { Data.Kind: SystemNotificationAgentIdle or SystemNotificationAgentCompleted })
                    {
                        try { await reconciler.InvalidateAsync().ConfigureAwait(false); }
                        catch (NotSupportedException) { }
                        // Authoritative metadata may wait for this very event stream to drain.
                        // Coalesce refresh requests on the owned poller, never on the ordered pump.
                        liveRefreshRequests.Writer.TryWrite(0);
                    }
                    this.LogLifecycleDecision(e, unrepairedGap ? "gap-reconciled" : "predecessor-accepted");
                    await this.DispatchLiveChildUpdateAsync(e, shutdown.Token).ConfigureAwait(false);
                    if (e.Id != Guid.Empty && (e is SubagentCompletedEvent or SubagentFailedEvent
                        or SystemNotificationEvent { Data.Kind: SystemNotificationAgentIdle or SystemNotificationAgentCompleted }))
                    {
                        lock (this.subAgentStateGate)
                        {
                            if (!this.terminalObservationBarriers.TryGetValue(e.Id, out var barrier))
                                this.terminalObservationBarriers[e.Id] = barrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            barrier.TrySetResult();
                        }
                    }
                    this.StateEventProcessed?.Invoke(e.Id);
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            catch (Exception ex)
            {
                this.RecordStateObserverFailure(ex);
                this.loggerFactory?.CreateLogger<CopilotSdkChatClient>()
                    .LogWarning(ex, "Observing Copilot background task state failed.");
            }
        });

        void ObserveAcceptedEvent(SessionEvent e) => ProjectAcceptedEvent(e, projectionOnly: false);

        void ObserveLifecycleWithTaskEvidence(SessionEvent e, string? epoch = null,
            AgentExecutionActivitySource.HostedRoute? route = null, bool projected = false)
        {
            lock (this.subAgentStateGate)
            {
                if (e is SystemNotificationEvent { ParentId: { } predecessor } notification &&
                    ReadTaskNotification(notification) is ({ } task, { } state) &&
                    reconciler.AcceptedHostedStartCall(predecessor) is { } call)
                {
                    var terminal = new TaskTerminalEvidence(task, state, notification.Id, notification.Timestamp, predecessor);
                    var pending = this.pendingLifecycleEvents.FindIndex(item => item.Event.Id == predecessor);
                    if (pending < 0)
                        this.ObserveHostedTaskTerminal(call, terminal);
                    else if (this.pendingLifecycleEvents[pending].Terminal is not { } prior || terminal.Refines(prior))
                        this.pendingLifecycleEvents[pending] = this.pendingLifecycleEvents[pending] with { Terminal = terminal };
                    return;
                }
                this.ObserveSubAgentLifecycle(e, epoch, route, activityAlreadyObserved: projected);
            }
        }

        void ProjectAcceptedEvent(SessionEvent e, bool projectionOnly)
        {
            lock (this.subAgentStateGate)
            {
                var isHosted = !string.IsNullOrEmpty(e.AgentId) && this.childrenByAgentId.ContainsKey(e.AgentId)
                    || GetInvocationId(e) is { Length: > 0 } call && this.childrenByToolCallId.ContainsKey(call);
                // Hosted follow-ups and terminals require invocation authority in
                // addition to predecessor acceptance, not another UI clock test.
                var projected = !isHosted || e is not (SubagentStartedEvent or AssistantTurnStartEvent
                    or SubagentCompletedEvent or SubagentFailedEvent);
                if (projected)
                    this.ExecutionActivity.Observe(e, activityEpoch, toolPredecessor:
                        e is ToolExecutionCompleteEvent { Data.ToolCallId: { } callId }
                            ? reconciler.ClassifyToolPredecessor(e, callId) : default);
                var route = projected && e is SubagentStartedEvent { AgentId: { Length: > 0 } agent }
                    ? this.ExecutionActivity.CaptureHostedRoute(agent, activityEpoch)
                    : null;
                var activityObserved = projected && !string.IsNullOrEmpty(e.AgentId);
                if (projectionOnly)
                    this.ObserveSubAgentLifecycle(e, activityEpoch, route, activityObserved, projectionOnly: true);
                else
                    ObserveLifecycleWithTaskEvidence(e, activityEpoch, route, activityObserved);
            }
        }
        this.liveSessionPoller = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                var tick = timer.WaitForNextTickAsync(shutdown.Token).AsTask();
                var requested = liveRefreshRequests.Reader.WaitToReadAsync(shutdown.Token).AsTask();
                while (true)
                {
                    await Task.WhenAny(tick, requested).ConfigureAwait(false);
                    var refresh = false;
                    if (requested.IsCompleted)
                    {
                        if (!await requested.ConfigureAwait(false)) break;
                        while (liveRefreshRequests.Reader.TryRead(out _)) { }
                        requested = liveRefreshRequests.Reader.WaitToReadAsync(shutdown.Token).AsTask();
                        refresh = true;
                    }
                    if (tick.IsCompleted)
                    {
                        if (!await tick.ConfigureAwait(false)) break;
                        tick = timer.WaitForNextTickAsync(shutdown.Token).AsTask();
                        lock (this.subAgentStateGate) refresh |= this.childrenByAgentId.Count > 0;
                    }
                    if (refresh) await this.RefreshLiveSessionStatesAsync(shutdown.Token).ConfigureAwait(false);
                }
            }
            catch (NotSupportedException) { }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            catch (Exception ex)
            {
                this.RecordStateObserverFailure(ex);
                this.loggerFactory?.CreateLogger<CopilotSdkChatClient>()
                    .LogWarning(ex, "Observing Copilot live session status failed.");
            }
        });
    }

    private void RecordStateObserverFailure(Exception failure)
    {
        lock (this.subAgentStateGate)
        {
            this.stateObserverFailure ??= failure;
            foreach (var barrier in this.terminalObservationBarriers.Values) barrier.TrySetException(this.stateObserverFailure);
        }
    }

    private async Task WaitForObservedLifecycleAsync(Guid eventId, CancellationToken cancellationToken)
    {
        if (eventId == Guid.Empty) return;
        Task observed;
        lock (this.subAgentStateGate)
        {
            if (this.stateObserverFailure is { } failure) throw new InvalidOperationException("Lifecycle observation failed.", failure);
            if (!this.terminalObservationBarriers.TryGetValue(eventId, out var barrier))
                this.terminalObservationBarriers[eventId] = barrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
            observed = barrier.Task;
        }
        await observed.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Guid GetLifecycleEventId(FunctionResultContent result)
    {
        var value = result.AdditionalProperties?.GetValueOrDefault(CopilotSdkStreamAdapter.LifecycleEventIdPropertyName);
        return value is Guid id ? id
            : value is JsonElement { ValueKind: JsonValueKind.String } element && element.TryGetGuid(out var parsed)
                ? parsed : Guid.Empty;
    }

    private static (bool Agent, string Id)? GetPendingContentKey(SessionEvent e)
    {
        if (e is SubagentCompletedEvent or SubagentFailedEvent or SessionIdleEvent or SessionErrorEvent
            or SystemNotificationEvent { Data.Content: null or "" })
            return null;
        // Final text can establish the runtime alias. Fence EOF by its already-owned
        // spawning invocation until the ordered router has delivered that text.
        if (e is AssistantMessageEvent
            { AgentId: { Length: > 0 }, Data.ParentToolCallId: { Length: > 0 } invocation })
            return (false, invocation);
        if (!string.IsNullOrEmpty(e.AgentId)) return (true, e.AgentId);
        return e is SubagentStartedEvent { Data.ToolCallId: { Length: > 0 } call } ? (false, call) : null;
    }

    private bool IsObservedTerminal(Guid eventId, string? invocation) =>
        eventId == Guid.Empty || this.acceptedTerminalGenerations.TryGetValue(eventId, out var accepted)
            && accepted is not null && accepted == this.subAgentStates.InvocationGeneration(invocation)
        // An authoritative task snapshot may already have applied this terminal transition.
        || invocation is not null && this.subAgentStates.IsInvocationTerminal(invocation);

    private bool TryFinishObservedInvocation(FunctionResultContent result, Action<string>? finish = null)
    {
        lock (this.subAgentStateGate)
        {
            var child = this.childrenByAgentId.GetValueOrDefault(result.CallId)
                ?? this.childrenByToolCallId.GetValueOrDefault(result.CallId);
            string? invocation = null;
            if (child is not null)
            {
                var eventId = GetLifecycleEventId(result);
                var invocationValue = result.AdditionalProperties?.GetValueOrDefault(CopilotSdkStreamAdapter.InvocationToolCallIdPropertyName);
                invocation = invocationValue as string
                    ?? (invocationValue is JsonElement { ValueKind: JsonValueKind.String } text ? text.GetString() : null);
                if (string.IsNullOrEmpty(invocation))
                    invocation = this.subAgentStates.CurrentInvocationId(child.SessionId.Value);
                var timestampValue = result.AdditionalProperties?.GetValueOrDefault(CopilotSdkStreamAdapter.LifecycleTimestampPropertyName);
                DateTimeOffset? timestamp = timestampValue switch
                {
                    DateTimeOffset date => date,
                    JsonElement { ValueKind: JsonValueKind.String } json when json.TryGetDateTimeOffset(out var parsed) => parsed,
                    _ => null,
                };
                if (!this.IsObservedTerminal(eventId, invocation)
                    || this.subAgentStates.IsActive(child.SessionId.Value)
                    || !this.subAgentStates.CanFinishInvocation(child.SessionId.Value, invocation, timestamp))
                    return false;
            }
            // Validate and signal atomically: a newer epoch must not reopen the channel between them.
            finish?.Invoke(child is null ? "completed" : this.subAgentStates.Project(child.SessionId.Value));
            if (finish is not null && child is not null && child.AgentChat?.GetService(typeof(ICopilotSubAgentReceiver))
                is CopilotSubAgentChatClient { HasCompletedInvocation: true })
            {
                this.SubAgentReceiverEndProcessed?.Invoke(child.SessionId.Value, invocation,
                    this.subAgentStates.InvocationGeneration(invocation));
            }
            return true;
        }
    }

    private async Task DispatchLiveChildUpdateAsync(SessionEvent e, CancellationToken cancellationToken)
    {
        if (e is SystemNotificationEvent { Data.Kind: SystemNotificationAgentIdle or SystemNotificationAgentCompleted } notification)
        {
            await this.FinishNotifiedChildAsync(notification).ConfigureAwait(false);
            return;
        }
        if (string.IsNullOrEmpty(e.AgentId) && e is not (SubagentCompletedEvent or SubagentFailedEvent)) return;
        if (this.currentRouter is not null && e is not (SubagentCompletedEvent or SubagentFailedEvent)) return;
        SubAgent? child;
        lock (this.subAgentStateGate)
            child = this.childrenByAgentId.GetValueOrDefault(e.AgentId ?? "")
                ?? (GetInvocationId(e) is { } invocation ? this.childrenByToolCallId.GetValueOrDefault(invocation) : null);
        if (child is null) return;
        if (e is SubagentCompletedEvent or SubagentFailedEvent)
        {
            Task? retire;
            lock (this.subAgentStateGate)
            {
                if (this.subAgentStates.IsActive(child.SessionId.Value)
                    || e.Id != Guid.Empty && (!this.acceptedTerminalGenerations.TryGetValue(e.Id, out var accepted)
                        || accepted is null || accepted != this.subAgentStates.InvocationGeneration(GetInvocationId(e)))
                    || !this.subAgentStates.CanFinishInvocation(child.SessionId.Value, GetInvocationId(e), e.Timestamp))
                    return;
                if (this.currentRouter is { } owner && this.RouterOwnsChild(owner, child)) return;
                if (child.AgentChat?.GetService(typeof(ICopilotSubAgentReceiver)) is ICopilotSubAgentReceiver terminalReceiver)
                {
                    if (e is SubagentFailedEvent failed)
                        terminalReceiver.Fail(new AgentSubagentFailedException(failed.Data.Error));
                    else if (e is SubagentCompletedEvent { Data.Cancelled: true })
                        terminalReceiver.Fail(new OperationCanceledException("Sub-agent execution was cancelled."));
                    else terminalReceiver.Complete();
                    var invocation = GetInvocationId(e);
                    this.SubAgentReceiverEndProcessed?.Invoke(child.SessionId.Value, invocation,
                        this.subAgentStates.InvocationGeneration(invocation));
                }
                retire = child.AgentChat is { } terminalChat ? this.currentRouter?.RetireChildAsync(terminalChat) : null;
            }
            if (retire is not null) await retire.ConfigureAwait(false);
            await this.ReleaseLiveChildLeaseAsync(child).ConfigureAwait(false);
            return;
        }
        var chat = child.AgentChat;
        if (chat is null && e is SubagentStartedEvent or SubagentConfiguredEvent
            or AssistantTurnStartEvent or SubagentCompletedEvent or SubagentFailedEvent) return;
        if (chat is null)
        {
            var lease = await child.AcquireLeaseAsync(cancellationToken).ConfigureAwait(false);
            chat = lease.LocalAgentChat;
            lock (this.subAgentStateGate) this.liveChildLeases[child.SessionId.Value] = lease;
        }
        if (chat.GetService(typeof(ICopilotSubAgentReceiver)) is not ICopilotSubAgentReceiver receiver) return;
        var events = Channel.CreateUnbounded<SessionEvent>();
        events.Writer.TryWrite(e);
        events.Writer.Complete();
        await foreach (var update in CopilotSdkStreamAdapter.TranslateCopilotSdkSessionEvents(events.Reader, cancellationToken)
                           .ConfigureAwait(false))
            if (update.Contents.Any(content => !CopilotSdkStreamAdapter.IsSubAgentLifecycleContent(content)))
            {
                if (receiver is CopilotSubAgentChatClient reusable && reusable.BeginInvocation())
                    chat.RequestHostedFollowUp();
                receiver.Push(update);
            }
    }

    private async Task FinishNotifiedChildAsync(SystemNotificationEvent notification, CopilotSubAgentRouter? orderedOwner = null)
    {
        var taskId = notification.Data.Kind switch
        {
            SystemNotificationAgentIdle idle => idle.AgentId,
            SystemNotificationAgentCompleted completed => completed.AgentId,
            _ => null,
        };
        SubAgent? child;
        Task? retire;
        lock (this.subAgentStateGate)
        {
            if (taskId is null || !this.taskBindings.TryGetValue(taskId, out var binding)) return;
            child = this.childrenByToolCallId.GetValueOrDefault(binding.Invocation);
            if (child is null || child.SessionId.Value != binding.ChildKey
                || this.subAgentStates.IsActive(binding.ChildKey)
                || !this.IsObservedTerminal(notification.Id, binding.Invocation)
                || !this.subAgentStates.CanFinishInvocation(binding.ChildKey, binding.Invocation, notification.Timestamp))
                return;
            var outcome = this.subAgentStates.Project(binding.ChildKey);
            if (this.currentRouter is { } owner && this.RouterOwnsChild(owner, child)
                && !ReferenceEquals(this.currentRouter, orderedOwner)) return;
            // End the bound channel even during a parent turn; the envelope AgentId is unrelated.
            if (child.AgentChat?.GetService(typeof(ICopilotSubAgentReceiver)) is ICopilotSubAgentReceiver receiver)
            {
                if (outcome == "failed") receiver.Fail(new AgentSubagentFailedException("Sub-agent task failed."));
                else if (outcome == "cancelled") receiver.Fail(new OperationCanceledException("Sub-agent task was cancelled."));
                else receiver.Complete();
            }
            retire = child.AgentChat is { } chat ? this.currentRouter?.RetireChildAsync(chat) : null;
        }
        if (retire is not null) await retire.ConfigureAwait(false);
        await this.ReleaseLiveChildLeaseAsync(child).ConfigureAwait(false);
    }

    private async Task ReleaseLiveChildLeaseAsync(SubAgent child)
    {
        RunningAgentChatLease? lease;
        lock (this.subAgentStateGate) this.liveChildLeases.Remove(child.SessionId.Value, out lease);
        if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SessionEvent>> ReadPersistedSubAgentEventsAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (this.copilotClient is null) return [];
        var events = new List<SessionEvent>();
        EventsReadResult page;
        do
        {
            page = await this.copilotClient.ReadPersistedEventsAsync(
                new ReadCopilotPersistedEventsRequest(sessionId, this.persistedEventCursor),
                cancellationToken).ConfigureAwait(false);
            events.AddRange(page.Events);
            if (page.Cursor == this.persistedEventCursor) break;
            this.persistedEventCursor = page.Cursor;
        } while (page.HasMore);
        return events;
    }

    private async Task StopStateObserverAsync()
    {
        this.stateSubscription?.Dispose();
        this.stateSubscription = null;
        this.stateObserverCancellation?.Cancel();
        this.stateReconciler?.Dispose();
        if (this.stateObserverPump is { } pump) await pump.ConfigureAwait(false);
        if (this.liveSessionPoller is { } poller) await poller.ConfigureAwait(false);
        RunningAgentChatLease[] leases;
        lock (this.subAgentStateGate)
        {
            leases = this.liveChildLeases.Values.ToArray();
            this.liveChildLeases.Clear();
        }
        foreach (var lease in leases) await lease.DisposeAsync().ConfigureAwait(false);
        this.stateObserverPump = null;
        this.liveSessionPoller = null;
        this.stateObserverCancellation?.Dispose();
        this.stateObserverCancellation = null;
        this.stateReconciler = null;
    }

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var messageOptions = BuildMessageOptions(messages);
        var session = await this.EnsureSessionAsync(options, cancellationToken).ConfigureAwait(false);

        await this.turnLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var toolEventLock = new object();
            var toolCalls = new List<FunctionCallContent>();
            var toolResults = new List<FunctionResultContent>();

            using var subscription = session.Subscribe(sessionEvent =>
            {
                switch (sessionEvent)
                {
                    case ToolExecutionStartEvent toolStart:
                        lock (toolEventLock)
                        {
                            toolCalls.Add(CopilotToolEventMapper.MapToolStart(toolStart));
                        }

                        break;
                    case ToolExecutionCompleteEvent toolComplete:
                        lock (toolEventLock)
                        {
                            toolResults.Add(CopilotToolEventMapper.MapToolComplete(toolComplete));
                        }

                        break;
                    default:
                        // Fix #1312 / #1323: mirror the streaming adapter's default arm — do not
                        // silently drop unmapped SDK event kinds, but log at Debug so we do not
                        // spam Warning per high-frequency SDK ping (e.g. AssistantStreamingDeltaEvent).
                        // This path does not have a transcript channel to emit content into, so
                        // surfacing is log-only.
                        if (sessionEvent is not null
                            && sessionEvent is not SessionIdleEvent
                            && sessionEvent is not SessionErrorEvent
                            && sessionEvent is not AssistantMessageDeltaEvent
                            && sessionEvent is not AssistantReasoningDeltaEvent
                            && sessionEvent is not AssistantUsageEvent
                            && sessionEvent is not SystemNotificationEvent
                            && sessionEvent is not SubagentStartedEvent
                            && sessionEvent is not SubagentCompletedEvent
                            && sessionEvent is not SubagentFailedEvent)
                        {
                            this.loggerFactory?.CreateLogger<CopilotSdkChatClient>().LogDebug(
                                "Copilot SDK non-streaming path received an unmapped session event of type {EventType} for AgentId {AgentId}.",
                                sessionEvent.GetType().FullName,
                                string.IsNullOrEmpty(sessionEvent.AgentId) ? "<root>" : sessionEvent.AgentId);
                        }

                        break;
                }
            });

            var finalEvent = await session.SendAndWaitAsync(
                messageOptions,
                timeout: null,
                cancellationToken).ConfigureAwait(false);

            lock (toolEventLock)
            {
                return BuildResponse(
                    finalEvent ?? throw new InvalidOperationException("GitHub Copilot session returned no assistant message."),
                    toolCalls,
                    toolResults);
            }
        }
        finally
        {
            this.turnLock.Release();
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var messageOptions = BuildMessageOptions(messages);

        await foreach (var update in this.RunStreamingTurnAsync(BeginTurnAsync, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }

        // Establishing the turn (resolving the session, creating the channel, and subscribing to
        // session events) happens inside the turn lock because RunStreamingTurnAsync invokes this
        // delegate while the lock is held. That ordering guarantees the previous turn has fully torn
        // down first, so its events cannot bleed into this turn's channel and its session cannot be
        // invalidated out from under us.
        async Task<StreamingTurnContext> BeginTurnAsync(CancellationToken turnCancellationToken)
        {
            var session = await this.EnsureSessionAsync(options, turnCancellationToken).ConfigureAwait(false);

            var channel = Channel.CreateUnbounded<ChatResponseUpdate>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true,
            });
            var eventChannel = Channel.CreateUnbounded<(SessionEvent? Event, Func<Task>? Complete)>(
                new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
            async IAsyncEnumerable<SessionEvent> ReadRoutingEventsAsync(
                [EnumeratorCancellation] CancellationToken ct)
            {
                await foreach (var item in eventChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (item.Event is { } e)
                    {
                        if (e is SessionIdleEvent or SessionErrorEvent) CloseSteering();
                        yield return e;
                    }
                    else if (item.Complete is { } complete) await complete().ConfigureAwait(false);
                }
            }

            var router = new CopilotSubAgentRouter(
                channel.Writer,
                this.runningAgentChatFactory,
                this.subAgentTable,
                this.loggerFactory?.CreateLogger<CopilotSubAgentRouter>(),
                this.RegisterSubAgent,
                agentId =>
                {
                    lock (this.subAgentStateGate) return this.childrenByAgentId.GetValueOrDefault(agentId);
                },
                toolCallId =>
                {
                    lock (this.subAgentStateGate) return this.childrenByToolCallId.GetValueOrDefault(toolCallId);
                },
                this.ReprojectAfterInvocation,
                async result =>
                {
                    await this.WaitForObservedLifecycleAsync(GetLifecycleEventId(result), turnCancellationToken).ConfigureAwait(false);
                    return this.TryFinishObservedInvocation(result);
                }, canonicalLifecycle: true,
                tryCompleteInvocation: (result, finish) => this.TryFinishObservedInvocation(result, finish),
                enqueueCompletion: complete =>
                {
                    if (!eventChannel.Writer.TryWrite((null, complete)))
                        this.loggerFactory?.CreateLogger<CopilotSdkChatClient>().LogDebug("Routing input has closed; deferred child EOF will be joined during turn teardown.");
                });
            IDisposable? eventSubscription = null;
            IDisposable? queueSubscription = null;
            var steering = new TurnSteeringPermits();
            void CloseSteering() => steering.Close();
            Task dispatchLoop = Task.CompletedTask;
            var subscription = new AsyncDelegateDisposable(async () =>
            {
                CloseSteering();
                this.steeringSuspended = true;
                var failures = new List<Exception>();
                Cleanup(() => queueSubscription?.Dispose());
                Cleanup(() => eventSubscription?.Dispose());
                eventChannel.Writer.TryComplete();
                await CleanupAsync(async () =>
                {
                    try
                    {
                        await dispatchLoop.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (turnCancellationToken.IsCancellationRequested)
                    {
                        // Cancellation is the turn's failure, not a second cleanup failure.
                    }
                }).ConfigureAwait(false);
                CloseSteering();
                channel.Writer.TryComplete();
                await CleanupAsync(async () =>
                {
                    if (this.BeforeRouterCleanup is { } beforeCleanup)
                        await beforeCleanup().ConfigureAwait(false);
                }).ConfigureAwait(false);
                await CleanupAsync(() => this.DetachRouterAsync(router)).ConfigureAwait(false);
                await CleanupAsync(async () =>
                    await router.DisposeRemainingLeasesAsync().ConfigureAwait(false)).ConfigureAwait(false);
                if (failures.Count == 1)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
                if (failures.Count > 1)
                    throw new AggregateException("Streaming turn cleanup failed.", failures);

                void Cleanup(Action cleanup)
                {
                    try { cleanup(); }
                    catch (Exception failure) { failures.Add(failure); }
                }

                async Task CleanupAsync(Func<Task> cleanup)
                {
                    try { await cleanup().ConfigureAwait(false); }
                    catch (Exception failure) { failures.Add(failure); }
                }
            });

            // This same owner is transferred to the turn only after installation succeeds.
            try
            {
                this.currentRouter = router;
                // Fix for GitHub issue #765: serialize event dispatch via a channel to prevent concurrent
                // routing calls from corrupting internal dictionaries. SingleReader ensures the drain
                // loop is the only consumer; SingleWriter=false allows multiple SDK event callbacks to write.
                eventSubscription = session.Subscribe(sessionEvent => eventChannel.Writer.TryWrite((sessionEvent, null)));

                dispatchLoop = Task.Run(async () =>
                {
                    try
                    {
                        // Issue #808 split: CopilotSdkStreamAdapter translates raw SDK events into
                        // routed ChatResponseUpdate items; CopilotSubAgentRouter interprets the
                        // stream and pushes each update into the correct sink. The adapter completes
                        // normally on SessionIdleEvent and faults on SessionErrorEvent, so the turn
                        // channel is completed here rather than inside the translation layer.
                        await foreach (var update in CopilotSdkStreamAdapter
                            .TranslateCopilotSdkSessionEvents(
                                ReadRoutingEventsAsync(turnCancellationToken),
                                this.loggerFactory?.CreateLogger(typeof(CopilotSdkStreamAdapter).FullName!),
                                turnCancellationToken,
                                async e =>
                                {
                                    if (e is SystemNotificationEvent { Data.Kind: SystemNotificationAgentIdle or SystemNotificationAgentCompleted } notification)
                                    {
                                        await this.WaitForObservedLifecycleAsync(e.Id, turnCancellationToken).ConfigureAwait(false);
                                        await this.FinishNotifiedChildAsync(notification, router).ConfigureAwait(false);
                                    }
                                    if (GetPendingContentKey(e) is { } key)
                                        router.ReleaseContent(key);
                                    await this.RetryDeferredReceiverEndsAsync(router).ConfigureAwait(false);
                                })
                            .ConfigureAwait(false))
                        {
                            await router.RouteAsync(update).ConfigureAwait(false);
                        }

                        channel.Writer.TryComplete();
                    }
                    catch (OperationCanceledException) when (turnCancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        CloseSteering();
                        // Without this, a dispatch failure kills the event loop while the CLI keeps
                        // streaming: every subsequent session event is dropped and the turn's channel
                        // never completes, so the remaining output silently never renders (issue
                        // #912). Fail the turn loudly instead.
                        this.loggerFactory?.CreateLogger<CopilotSdkChatClient>().LogError(
                            exception,
                            "Session event dispatch failed; failing the turn.");
                        channel.Writer.TryComplete(exception);
                    }
                    finally
                    {
                        CloseSteering();
                        this.AfterTurnDispatch?.Invoke();
                    }
                }, turnCancellationToken);

                if (this.BeforeImmediateSubscription is { } beforeSubscription)
                    await beforeSubscription().WaitAsync(turnCancellationToken).ConfigureAwait(false);

                return new StreamingTurnContext(
                    channel.Reader,
                    subscription,
                    sendCancellationToken => session.SendAsync(
                        messageOptions,
                        sendCancellationToken),
                    () => this.AbortAndInvalidateSessionAsync(session, router),
                    () => { this.InvalidateBrokenSession(session); return Task.CompletedTask; },
                    () =>
                    {
                        // A session and its event listeners do not prove the initial prompt was
                        // accepted. Only activate steering after the guarded send acknowledges it.
                        if (steering.IsClosed) return;
                        this.steeringSuspended = false;
                        queueSubscription = this.SubscribeImmediateQueueSteering(
                            (options, ct) => session.SendAsync(options, ct), steering);
                    });
            }
            catch (Exception startupFailure)
            {
                try
                {
                    await subscription.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception cleanupFailure)
                {
                    throw new AggregateException(
                        "Streaming turn startup and cleanup failed.",
                        startupFailure,
                        cleanupFailure);
                }
                throw;
            }
        }
    }

    /// <summary>
    /// Runs a single streaming turn under the per-client turn lock. The turn is established (session
    /// resolved, event subscription created) only after the lock is held, and on cancellation the
    /// context's <see cref="StreamingTurnContext.OnCancelledAsync"/> runs before the lock is released
    /// so the in-flight Copilot turn is actually aborted rather than merely abandoned. Acquiring the
    /// lock and creating the subscription inside the guarded scope also ensures a failure while
    /// subscribing can never leak the lock, which would otherwise deadlock every subsequent turn.
    /// </summary>
    internal async IAsyncEnumerable<ChatResponseUpdate> RunStreamingTurnAsync(
        Func<CancellationToken, Task<StreamingTurnContext>> beginTurnAsync,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(beginTurnAsync);

        await this.turnLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // GetReadyTurnAsync handles IOException from SendAsync by retrying once with a fresh
            // session. This is kept in a separate (non-iterator) method because async iterators
            // do not permit yield inside a try block that has catch clauses.
            var turn = await this.GetReadyTurnAsync(beginTurnAsync, cancellationToken).ConfigureAwait(false);
            await using (turn.Subscription)
            {
                await using var updates = turn.Reader
                    .ReadAllAsync(cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);
                try
                {
                    while (await MoveNextOrInvalidateAsync(updates, turn, cancellationToken).ConfigureAwait(false))
                    {
                        yield return updates.Current;
                    }
                }
                finally
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        await turn.OnCancelledAsync().ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            this.turnLock.Release();
        }
    }

    private static async Task<bool> MoveNextOrInvalidateAsync(
        IAsyncEnumerator<ChatResponseUpdate> updates,
        StreamingTurnContext turn,
        CancellationToken cancellationToken)
    {
        try
        {
            return await updates.MoveNextAsync().ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A terminal transport/session failure makes this SDK session unusable. Drop it before
            // releasing the turn lock so a queued retry opens a fresh remote channel instead of
            // reusing the failed session (#1594).
            await turn.OnPipeBrokenAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Establishes a turn and sends its prompt. If SendAsync throws IOException (broken pipe from a
    // resumed session), calls OnPipeBrokenAsync to invalidate the session without re-arming
    // pendingResumeSessionId, then retries once with a fresh session.
    private async Task<StreamingTurnContext> GetReadyTurnAsync(
        Func<CancellationToken, Task<StreamingTurnContext>> beginTurnAsync,
        CancellationToken cancellationToken)
    {
        var turn = await beginTurnAsync(cancellationToken).ConfigureAwait(false);
        var initialSendAccepted = false;
        try
        {
            try
            {
                await turn.SendAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (System.IO.IOException) when (!cancellationToken.IsCancellationRequested)
            {
                // Only a broken pipe retries; credential refusals keep their original required action.
                await turn.Subscription.DisposeAsync().ConfigureAwait(false);
                await turn.OnPipeBrokenAsync().ConfigureAwait(false);
                turn = await beginTurnAsync(cancellationToken).ConfigureAwait(false);
                await turn.SendAsync(cancellationToken).ConfigureAwait(false);
            }
            initialSendAccepted = true;
            cancellationToken.ThrowIfCancellationRequested();
            turn.OnSendAccepted?.Invoke();
        }
        catch (Exception sendFailure)
        {
            List<Exception>? cleanupFailures = null;
            if (initialSendAccepted)
            {
                // Installation failed after a real prompt was accepted; abort it, not retry it
                // as an initial-send failure (even if the installation exception is IOException).
                try { await turn.OnCancelledAsync().ConfigureAwait(false); }
                catch (Exception cleanupFailure) { (cleanupFailures ??= []).Add(cleanupFailure); }
            }
            try
            {
                await turn.Subscription.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanupFailure)
            {
                (cleanupFailures ??= []).Add(cleanupFailure);
            }
            if (cleanupFailures is not null)
                throw new AggregateException("Streaming turn startup and cleanup failed.",
                    [sendFailure, .. cleanupFailures]);
            throw;
        }

        return turn;
    }

    // Actually stops the in-flight Copilot CLI turn. Cancelling the read loop alone leaves the CLI
    // generating and lets a stale SessionIdleEvent from the abandoned turn complete the next turn's
    // channel (a silent empty response), so the session is also invalidated and recreated next turn.
    private async Task AbortAndInvalidateSessionAsync(ICopilotSession session, CopilotSubAgentRouter? router = null)
    {
        // Suspend steering BEFORE aborting/invalidating the session (GitHub issue #1142). Once
        // this flag is set, OnQueueChanged early-returns without calling TryDequeueNextImmediate,
        // so a user message enqueued while teardown runs is neither routed to the dying session
        // (which would produce a "Session not found" fault whose unobserved Task crashed the
        // finalizer thread) nor dequeued-and-dropped. Leaving the Immediate item in place lets
        // AgentChat's processing loop promote it to a fresh turn on the recovered session.
        this.steeringSuspended = true;

        try
        {
            await session.AbortAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The turn is being torn down; a failed abort must not mask the user's cancellation.
            this.loggerFactory?.CreateLogger<CopilotSdkChatClient>()
                .LogDebug(exception, "Aborting the interrupted Copilot turn failed; invalidating the session.");
        }

        this.InvalidateCopilotSession(session);

        // Fix #1193: force any sub-agents whose SubagentCompleted/SubagentFailed events the
        // aborted session will never deliver into a terminal (Failed) state. Idempotent with any
        // late real events via SetCompletionState's equality guard and the router's dictionary
        // clear. Router may be null when a legacy caller stubs OnCancelledAsync directly.
        if (router is not null)
        {
            try
            {
                await router.TerminalizeRemainingChildrenAsync(
                        new OperationCanceledException("Parent Copilot chat was interrupted."))
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                this.loggerFactory?.CreateLogger<CopilotSdkChatClient>()
                    .LogDebug(exception, "Terminalizing running sub-agents on parent interrupt failed.");
            }
        }
    }

    /// <summary>
    /// Subscribes the client's queue manager (if any) so that any Immediate-immediacy queue
    /// items are dequeued and forwarded to <paramref name="sendAsync"/> via
    /// <see cref="ForwardPendingImmediateMessages"/>. Returns an <see cref="IDisposable"/> that
    /// unsubscribes when disposed. Extracted from <c>BeginTurnAsync</c> so tests can exercise
    /// the exact production wiring that raises <see cref="SteeringMessageForwarded"/> during a
    /// live turn instead of reproducing the wiring themselves.
    /// </summary>
    internal IDisposable SubscribeImmediateQueueSteering(
        Func<MessageOptions, CancellationToken, Task> sendAsync) =>
        this.SubscribeImmediateQueueSteering(sendAsync, new TurnSteeringPermits());

    private IDisposable SubscribeImmediateQueueSteering(
        Func<MessageOptions, CancellationToken, Task> sendAsync, TurnSteeringPermits? steering)
    {
        ArgumentNullException.ThrowIfNull(sendAsync);

        var queueManager = this.queueManager;
        if (queueManager is null)
        {
            return new NoopDisposable();
        }

        void Handler(object? sender, AgentInputQueueManager.QueueStateChangedEventArgs e)
        {
            if (e.ChangeKind is AgentInputQueueManager.QueueStateChangeKind.ItemAdded
                or AgentInputQueueManager.QueueStateChangeKind.ConfigurationChanged)
                this.DrainPendingImmediateMessages(sendAsync, steering);
        }

        queueManager.QueueStateChanged += Handler;
        // Admission may precede session initialization or the preceding router's teardown.
        // Subscribe first, then drain the real queue so neither side of the handoff loses a wakeup.
        var installed = false;
        try
        {
            this.DrainPendingImmediateMessages(sendAsync, steering);
            installed = true;
            return new SyncDelegateDisposable(() => queueManager.QueueStateChanged -= Handler);
        }
        finally
        {
            if (!installed)
                queueManager.QueueStateChanged -= Handler;
        }
    }

    internal Func<Task>? BeforeImmediateSubscription { get; set; }
    internal Func<Task>? BeforeRouterCleanup { get; set; }
    internal Action? AfterTurnDispatch { get; set; }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class SyncDelegateDisposable(Action dispose) : IDisposable
    {
        private Action? dispose = dispose ?? throw new ArgumentNullException(nameof(dispose));

        public void Dispose()
        {
            var d = Interlocked.Exchange(ref this.dispose, null);
            d?.Invoke();
        }
    }

    /// <summary>
    /// Body of the per-turn <c>OnQueueChanged</c> subscription. Split out so tests can exercise
    /// the gating and fault-observation behaviour without a real Copilot CLI session.
    /// GitHub issue #1142.
    /// </summary>
    internal void ForwardPendingImmediateMessages(
        Func<MessageOptions, CancellationToken, Task> sendAsync,
        AgentInputQueueManager.QueueStateChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(sendAsync);
        ArgumentNullException.ThrowIfNull(e);

        // Do NOT dequeue during teardown (steeringSuspended) — the Immediate item must remain in
        // the queue so AgentChat's processing loop can promote it to a fresh turn on the
        // recovered session (issue #1142). Also ignore non-additions.
        if (this.steeringSuspended || e.ChangeKind != AgentInputQueueManager.QueueStateChangeKind.ItemAdded)
        {
            return;
        }

        this.DrainPendingImmediateMessages(sendAsync);
    }

    private readonly Queue<ImmediateAdmission> immediateAdmissions = new();
    private bool drainingImmediateAdmissions;
    private bool settlingImmediateAdmissions;

    private sealed class TurnSteeringPermits
    {
        private const long Closed = -1;
        private long issued;

        internal bool IsClosed => Volatile.Read(ref this.issued) == Closed;
        internal void Close() => Interlocked.Exchange(ref this.issued, Closed);

        internal bool TryAcquire()
        {
            // A successful CAS grants exactly one send even if closure follows. Neither
            // side waits on queue ownership, and no callback runs inside this arbitration.
            var current = Volatile.Read(ref this.issued);
            while (current != Closed)
            {
                var observed = Interlocked.CompareExchange(ref this.issued, current + 1, current);
                if (observed == current) return true;
                current = observed;
            }
            return false;
        }
    }

    private sealed class ImmediateAdmission(AgentInputQueue queue, AgentInputItem item, TurnSteeringPermits? steering)
    {
        internal readonly AgentInputQueue Queue = queue;
        internal readonly AgentInputItem Item = item;
        internal readonly TurnSteeringPermits? Steering = steering;
        internal readonly List<ChatMessage> Sent = [];
        internal readonly TaskCompletionSource Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Dispatch = Task.CompletedTask;
        internal bool Completed;
        internal bool Failed;
        internal AgentInputDeliveryState State;
        internal bool StatePublished;
        internal bool Retired;
    }

    internal Task WaitForImmediateSteeringAsync(bool includeSettlement = true)
    {
        if (this.queueManager is null) return Task.CompletedTask;
        lock (this.queueManager.SyncRoot)
            return Task.WhenAll(this.immediateAdmissions.SelectMany(admission =>
                includeSettlement ? new[] { admission.Dispatch, admission.Settlement.Task }
                    : new[] { admission.Dispatch }));
    }

    private void DrainPendingImmediateMessages(Func<MessageOptions, CancellationToken, Task> sendAsync,
        TurnSteeringPermits? steering = null)
    {
        var manager = this.queueManager!;
        Func<bool>? tryAcquireSend = steering is null ? null : steering.TryAcquire;
        lock (manager.SyncRoot)
        {
            if (this.steeringSuspended || this.drainingImmediateAdmissions
                || this.disposeStarted != 0 || manager.IsRuntimeHandoffCommitted) return;
            this.drainingImmediateAdmissions = true;
            try
            {
                while (!this.steeringSuspended && this.disposeStarted == 0
                    && !manager.IsRuntimeHandoffCommitted
                    && manager.TryBeginImmediateDelivery(out var queue, out var item, tryAcquireSend,
                        sending => this.immediateAdmissions.Any(admission =>
                            admission.Steering == steering && admission.Item.ItemId == sending.ItemId)))
                {
                    // Reserve the encounter-order receipt before invoking even a synchronous send.
                    var admission = new ImmediateAdmission(queue, item, steering);
                    this.immediateAdmissions.Enqueue(admission);
                    admission.Dispatch = this.SendImmediateAdmissionAsync(admission, sendAsync, steering);
                }
            }
            finally { this.drainingImmediateAdmissions = false; }
        }
    }

    private async Task SendImmediateAdmissionAsync(ImmediateAdmission admission,
        Func<MessageOptions, CancellationToken, Task> sendAsync, TurnSteeringPermits? steering)
    {
        var state = AgentInputDeliveryState.AwaitingOrderedReceipt;
        try
        {
            foreach (var message in admission.Item.Messages)
            {
                var options = BuildImmediateMessageOptions(message);
                if (options is null)
                {
                    state = AgentInputDeliveryState.Failed;
                    throw new InvalidOperationException("Immediate input has no supported prompt or attachment.");
                }
                Task dispatch;
                lock (this.queueManager!.SyncRoot)
                {
                    // Commit/disposal and each individual send share the owner gate.
                    // A send already started may finish, but cannot authorize the next one.
                    if (admission.Retired || this.disposeStarted != 0
                        || this.queueManager.IsRuntimeHandoffCommitted)
                    {
                        admission.Retired = true;
                        admission.Settlement.TrySetCanceled();
                        return;
                    }
                    // TryBeginImmediateDelivery already won the first permit before publishing
                    // Sending. Each subsequent message needs its own permit.
                    if (admission.Sent.Count != 0 && steering?.TryAcquire() == false)
                    {
                        // An acknowledged prefix still gets its receipt. The remaining messages
                        // were not sent; retain the item for review without replaying that prefix.
                        admission.Failed = true;
                        state = AgentInputDeliveryState.Failed;
                        break;
                    }
                    dispatch = sendAsync(options, CancellationToken.None);
                }
                await dispatch.ConfigureAwait(false);
                admission.Sent.Add(message);
            }
        }
        catch (CopilotSendNotDispatchedException) when (steering is not null)
        {
            // Close before restoring Pending so the same subscription cannot readmit it.
            steering.Close();
            admission.Failed = true;
            state = admission.Sent.Count == 0 ? AgentInputDeliveryState.Pending : AgentInputDeliveryState.Failed;
        }
        catch (Exception error)
        {
            admission.Failed = true;
            if (state != AgentInputDeliveryState.Failed)
                state = AgentInputDeliveryState.DeliveryUncertain;
            this.loggerFactory?.CreateLogger<CopilotSdkChatClient>().LogWarning(error,
                "Immediate input delivery failed or is uncertain; retained for review and will not be resent.");
        }

        var manager = this.queueManager!;
        lock (manager.SyncRoot)
        {
            admission.State = state;
            admission.Completed = true;
        }
        this.SettleImmediateAdmissions();
    }

    private void OnImmediateRuntimeHandoffResolved(bool committed)
    {
        var manager = this.queueManager!;
        if (!committed)
        {
            this.SettleImmediateAdmissions();
            return;
        }

        ImmediateAdmission[] transferred;
        lock (manager.SyncRoot)
        {
            transferred = this.immediateAdmissions.ToArray();
            foreach (var admission in transferred)
                admission.Retired = true;
            this.immediateAdmissions.Clear();
        }
        // The durable checkpoint owns these exact inputs as uncertain deliveries. Neither
        // late sends nor old-runtime receipts may mutate it or authorize an automatic resend.
        foreach (var admission in transferred)
            admission.Settlement.TrySetCanceled();
    }

    private void SettleImmediateAdmissions()
    {
        var manager = this.queueManager!;
        var failures = new List<(ImmediateAdmission Admission, Exception Error)>();
        lock (manager.SyncRoot)
        {
            bool CanSettle() => !manager.IsRuntimeHandoff && !manager.IsRuntimeHandoffCommitted
                && this.disposeStarted == 0;
            if (!CanSettle() || this.settlingImmediateAdmissions) return;
            this.settlingImmediateAdmissions = true;
            try
            {
                void PublishState(ImmediateAdmission completed)
                {
                    completed.StatePublished = true;
                    try
                    {
                        manager.SetImmediateDeliveryState(completed.Queue, completed.Item, completed.State);
                    }
                    catch (Exception error)
                    {
                        completed.Failed = true;
                        failures.Add((completed, error));
                        try { manager.SetImmediateDeliveryState(completed.Queue, completed.Item, AgentInputDeliveryState.Failed); }
                        catch (Exception stateError) { failures.Add((completed, stateError)); }
                    }
                }

                while (CanSettle())
                {
                    // Notifications may complete new admissions inline. Publish the current
                    // batch, then rescan after retiring one or more completed heads.
                    var completed = this.immediateAdmissions.Where(input =>
                        input.Completed && !input.StatePublished && input.State != AgentInputDeliveryState.Pending).ToArray();
                    foreach (var admission in completed)
                    {
                        if (!CanSettle())
                            break;
                        PublishState(admission);
                    }
                    if (!CanSettle())
                        break;
                    if (!this.immediateAdmissions.TryPeek(out var head) || !head.Completed)
                    {
                        if (completed.Length != 0)
                            continue;
                        break;
                    }
                    while (CanSettle() && this.immediateAdmissions.TryPeek(out var next) && next.Completed)
                    {
                        if (!next.StatePublished && next.State != AgentInputDeliveryState.Pending)
                            PublishState(next);
                        if (!CanSettle() || !this.immediateAdmissions.TryPeek(out var current)
                            || !ReferenceEquals(current, next))
                            break;
                        this.immediateAdmissions.Dequeue();
                        try
                        {
                            // Publishing Pending makes this item eligible for a new turn immediately.
                            // Do not let it overtake an earlier admission still awaiting its outcome.
                            if (next.State == AgentInputDeliveryState.Pending)
                                manager.SetImmediateDeliveryState(next.Queue, next.Item, next.State);
                            foreach (var message in next.Sent)
                                this.SteeringMessageForwarded?.Invoke(message);
                            if (!next.Failed)
                                manager.SetImmediateDeliveryState(next.Queue, next.Item,
                                    AgentInputDeliveryState.AwaitingOrderedReceipt, consumed: true);
                        }
                        catch (Exception error)
                        {
                            failures.Add((next, error));
                            // Publishing Pending can dispatch the same item from a successor inline.
                            // A notification failure does not give this admission ownership back.
                            if (next.State != AgentInputDeliveryState.Pending)
                            {
                                try { manager.SetImmediateDeliveryState(next.Queue, next.Item, AgentInputDeliveryState.Failed); }
                                catch (Exception stateError) { failures.Add((next, stateError)); }
                            }
                        }
                        finally
                        {
                            if (!failures.Any(failure => ReferenceEquals(failure.Admission, next)))
                                next.Settlement.TrySetResult();
                        }
                    }
                }
            }
            finally { this.settlingImmediateAdmissions = false; }
        }
        foreach (var group in failures.GroupBy(failure => failure.Admission))
        {
            var errors = group.Select(failure => failure.Error).ToArray();
            group.Key.Settlement.TrySetException(errors);
            _ = group.Key.Settlement.Task.Exception;
            foreach (var error in errors)
                this.loggerFactory?.CreateLogger<CopilotSdkChatClient>().LogError(error,
                    "Immediate input receipt settlement failed; retained without resending.");
        }
    }

    /// <summary>
    /// Awaits a fire-and-forget steering <see cref="CopilotSession.SendAsync"/> call and swallows
    /// any exception (logging it at Debug). This observes the returned Task so an unobserved
    /// fault cannot be rethrown by the finalizer thread. GitHub issue #1142.
    /// </summary>
    internal static async Task ForwardSteeringAsync(
        Func<CancellationToken, Task> sendAsync,
        ILogger? logger,
        Action? accepted = null)
    {
        ArgumentNullException.ThrowIfNull(sendAsync);

        try
        {
            await sendAsync(CancellationToken.None).ConfigureAwait(false);
            accepted?.Invoke();
        }
        catch (Exception exception)
        {
            // Steering is best-effort: the session may have been aborted/invalidated (e.g. after
            // Ctrl-Break). Observe the fault so it cannot crash the finalizer thread.
            logger?.LogDebug(exception, "Forwarding steering message to the Copilot session failed.");
        }
    }

    // Drops the cached session (disposing it in the background) so the next turn creates a fresh one.
    private void InvalidateCopilotSession(ICopilotSession session)
    {
        if (Interlocked.CompareExchange(ref this.copilotSession, null, session) != session)
        {
            return;
        }
        this.stateSubscription?.Dispose();
        this.ExecutionActivity.BeginSession(AgentExecutionState.Cancelled);
        this.stateObserverCancellation?.Cancel();
        this.stateReconciler?.Dispose();

        // Re-arm the resume id so the next EnsureSessionAsync reconnects to the existing Copilot CLI
        // session (with its history) rather than creating a blank one (GitHub issue #35, Failure 1).
        this.pendingResumeSessionId = session.SessionId;

        this.currentSessionSignature = null;
        _ = Task.Run(async () =>
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                this.loggerFactory?.CreateLogger<CopilotSdkChatClient>()
                    .LogDebug(exception, "Disposing the invalidated Copilot session failed.");
            }
        });
    }

    // Drops the cached session without re-arming pendingResumeSessionId. Used when the session's
    // pipe broke (GitHub issue #267): the broken session cannot be resumed, so the next
    // EnsureSessionAsync must create a fresh session rather than trying to resume the broken one.
    private void InvalidateBrokenSession(ICopilotSession session)
    {
        if (Interlocked.CompareExchange(ref this.copilotSession, null, session) != session)
        {
            return;
        }
        this.stateSubscription?.Dispose();
        this.ExecutionActivity.BeginSession(AgentExecutionState.Failed);
        this.stateObserverCancellation?.Cancel();
        this.stateReconciler?.Dispose();

        this.pendingResumeSessionId = null;
        this.currentSessionSignature = null;
        _ = Task.Run(async () =>
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                this.loggerFactory?.CreateLogger<CopilotSdkChatClient>()
                    .LogDebug(exception, "Disposing the broken Copilot session failed.");
            }
        });
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceKey is null && serviceType == typeof(IAgentExecutionActivitySource))
            return this.ExecutionActivity;
        if (serviceKey is null && serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        return null;
    }

    event Action<string>? ICopilotSdkSessionSink.SessionEstablished
    {
        add => this.SessionEstablished += value;
        remove => this.SessionEstablished -= value;
    }

    void ICopilotSdkSessionSink.SetResumeSessionId(string? sessionId) => this.SetResumeSessionId(sessionId);

    /// <inheritdoc />
    public void Dispose()
    {
        // Synchronous disposal of an underlying async CLI process is not safe;
        // callers should prefer DisposeAsync. Trigger background cleanup only.
        if (!this.TryStartDisposal())
        {
            return;
        }

        _ = Task.Run(this.DisposeCoreAsync);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (!this.TryStartDisposal())
        {
            return;
        }

        await this.DisposeCoreAsync().ConfigureAwait(false);
    }

    private bool TryStartDisposal()
    {
        if (this.queueManager is not { } manager)
            return Interlocked.CompareExchange(ref this.disposeStarted, 1, 0) == 0;
        lock (manager.SyncRoot)
            return Interlocked.CompareExchange(ref this.disposeStarted, 1, 0) == 0;
    }

    private async Task DisposeCoreAsync()
    {
        if (this.queueManager is { } manager)
        {
            manager.RuntimeHandoffResolved -= this.OnImmediateRuntimeHandoffResolved;
            this.OnImmediateRuntimeHandoffResolved(committed: true);
        }
        try
        {
            await this.StopStateObserverAsync().ConfigureAwait(false);
            var session = this.copilotSession;
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }

            var client = this.copilotClient;
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }

            await DisposeRuntimeConnectionSelectionAsync().ConfigureAwait(false);

            this.sessionInitializationLock.Dispose();
            this.turnLock.Dispose();
        }
        finally
        {
            try
            {
                if (this.credentialOwner is not null)
                {
                    await this.credentialOwner.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                if (this.ownedSecretResolver is not null)
                {
                    await this.ownedSecretResolver.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Builds a <see cref="MessageOptions"/> from the message history by collecting the current
    /// turn's user-message batch (the trailing run of user messages that follows a non-user
    /// separator) and combining their text content and data attachments into a single prompt.
    /// When multiple messages are queued in one turn their texts are joined with
    /// <c>\n\n---\n\n</c> so every queued message is visible to the model.
    /// <para>
    /// Defense-in-depth against issue #1104: if the history degenerates into a run of consecutive
    /// user messages with no non-user separator (e.g. an errored/cancelled/restored turn whose
    /// assistant reply was never persisted), the backward walk cannot distinguish the current
    /// turn's batch from earlier turns. In that case the merge is bounded to the last user
    /// message only, so a degenerate user-only history cannot collapse into one giant prompt
    /// that re-answers stale user turns.
    /// </para>
    /// </summary>
    internal static MessageOptions BuildMessageOptions(IEnumerable<ChatMessage> messages)
    {
        var materialized = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();

        // Collect consecutive trailing user messages — these are the batched messages for this turn.
        // Stop as soon as a non-user message is encountered so earlier historical turns are not included.
        var batchMessages = new List<ChatMessage>();
        var foundSeparator = false;
        for (var index = materialized.Count - 1; index >= 0; index--)
        {
            var message = materialized[index];
            if (message.Role != ChatRole.User)
            {
                foundSeparator = true;
                break;
            }

            batchMessages.Add(message);
        }

        batchMessages.Reverse();

        // Defense-in-depth (issue #1104): when the trailing user run spans the entire history
        // with no non-user separator, we cannot reliably identify the current turn's batch and
        // must not concatenate historical user turns into one prompt. Keep only the last user
        // message — that is the caller's most recent input and is safe to send. Genuinely
        // batched user messages within one turn are still merged when a preceding non-user
        // (assistant/system/tool) message is present, matching the stateful-session model
        // documented in docs/design/github-copilot-provider-support.md.
        if (!foundSeparator && batchMessages.Count > 1)
        {
            batchMessages = new List<ChatMessage> { batchMessages[^1] };
        }

        var batchWithContent = batchMessages
            .Where(m => !string.IsNullOrEmpty(m.Text) || m.Contents.OfType<DataContent>().Any())
            .ToList();

        if (batchWithContent.Count > 0)
        {
            var texts = batchWithContent
                .Select(m => m.Text)
                .Where(t => !string.IsNullOrEmpty(t))
                .ToList();
            var combinedText = string.Join("\n\n---\n\n", texts);

            var options = new MessageOptions { Prompt = combinedText };

            var dataItems = batchWithContent
                .SelectMany(m => m.Contents.OfType<DataContent>())
                .ToList();

            AddDataContentAttachments(options, dataItems);

            return options;
        }

        var lastWithText = materialized.LastOrDefault(message => !string.IsNullOrEmpty(message.Text));
        return new MessageOptions { Prompt = lastWithText?.Text ?? string.Empty };
    }

    internal static MessageOptions? BuildImmediateMessageOptions(ChatMessage message)
    {
        var text = string.Concat(
            message.Contents.OfType<TextContent>().Select(content => content.Text));
        var dataItems = message.Contents.OfType<DataContent>().ToList();

        if (string.IsNullOrWhiteSpace(text) && dataItems.Count == 0)
        {
            return null;
        }

        var options = new MessageOptions { Prompt = text, Mode = "immediate" };
        AddDataContentAttachments(options, dataItems);
        return options;
    }

    private static void AddDataContentAttachments(MessageOptions options, IReadOnlyCollection<DataContent> dataItems)
    {
        if (dataItems.Count == 0)
        {
            return;
        }

        options.Attachments = dataItems
            .Select(static d => (Attachment)new AttachmentBlob
            {
                Data = Convert.ToBase64String(d.Data.ToArray()),
                MimeType = d.MediaType ?? string.Empty,
                DisplayName = d.MediaType ?? "attachment",
            })
            .ToList();
    }

    private static ChatResponse BuildResponse(
        AssistantMessageEvent finalEvent,
        IReadOnlyList<FunctionCallContent> toolCalls,
        IReadOnlyList<FunctionResultContent> toolResults)
    {
        var messages = new List<ChatMessage>();

        // Surface tool use the same way other providers do: function calls in an assistant message,
        // their results in a tool message, before the final assistant text.
        if (toolCalls.Count > 0)
        {
            messages.Add(new ChatMessage(ChatRole.Assistant, toolCalls.Cast<AIContent>().ToList()));
        }

        if (toolResults.Count > 0)
        {
            messages.Add(new ChatMessage(ChatRole.Tool, toolResults.Cast<AIContent>().ToList()));
        }

        var finalContents = new List<AIContent>();
        if (!string.IsNullOrEmpty(finalEvent.Data.ReasoningText))
        {
            finalContents.Add(new TextReasoningContent(finalEvent.Data.ReasoningText));
        }

        finalContents.Add(new TextContent(finalEvent.Data.Content ?? string.Empty));
        messages.Add(new ChatMessage(ChatRole.Assistant, finalContents));

        return new ChatResponse(messages)
        {
            ResponseId = finalEvent.Data.MessageId,
            ModelId = null,
        };
    }

    private async Task<ICopilotSession> EnsureSessionAsync(ChatOptions? options, CancellationToken cancellationToken)
    {
        var signature = ComputeSessionSignatureCore(options, this.workingDirectoryOverride);

        if (this.copilotSession is { } existingSession && this.currentSessionSignature == signature)
        {
            return existingSession;
        }

        await this.sessionInitializationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.copilotSession is { } alreadyInitialized && this.currentSessionSignature == signature)
            {
                return alreadyInitialized;
            }

            // The Copilot CLI captures the tool set (and other session config) when the session is
            // created, so a change to the effective tools/instructions/reasoning between turns only
            // takes effect by recreating the session. The CLI client is reused across recreations.
            if (this.copilotClient is null)
            {
                // Issue #1443: when the model's resolved executor descriptor is non-local, obtain the
                // innermost SDK session over a transport; the router and context providers stay local.
                var remoteClient = await this.TryCreateRemoteClientAsync(cancellationToken).ConfigureAwait(false);
                if (remoteClient is not null)
                {
                    await StartClientAsync(remoteClient, cancellationToken).ConfigureAwait(false);
                    this.copilotClient = remoteClient;
                }
                else
                {
                    var workingDirectory = GetWorkingDirectory(options);
                    var client = await this.CreateClientAsync(
                        workingDirectory,
                        cancellationToken).ConfigureAwait(false);
                    try
                    {
                        await StartClientAsync(client, cancellationToken).ConfigureAwait(false);
                        await this.UpsertAccountAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        try
                        {
                            await client.DisposeAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            await DisposeRuntimeConnectionSelectionAsync().ConfigureAwait(false);
                        }
                        throw;
                    }
                    this.copilotClient = client;
                }
            }

            if (this.copilotClient is CredentialBoundCopilotClient)
            {
                await this.UpsertAccountAsync(cancellationToken).ConfigureAwait(false);
            }

            if (this.copilotSession is { } staleSession)
            {
                // Preserve the existing session id so the next CreateOrResumeSessionAsync call
                // resumes the Copilot CLI session with the updated config (e.g. new working
                // directory) rather than creating a blank new session. Model changes no longer
                // reach this teardown path: SetModelIdAsync retunes the live session in place via
                // CopilotSession.SetModelAsync, preserving the conversation history (issue #1418).
                this.pendingResumeSessionId ??= staleSession.SessionId;

                await this.StopStateObserverAsync().ConfigureAwait(false);
                await staleSession.DisposeAsync().ConfigureAwait(false);
                this.copilotSession = null;
                this.currentSessionSignature = null;
            }

            var resuming = this.pendingResumeSessionId is not null;
            var session = await this.CreateOrResumeSessionAsync(options, cancellationToken).ConfigureAwait(false);

            this.copilotSession = session;
            this.currentSessionSignature = signature;
            await this.StopStateObserverAsync().ConfigureAwait(false);
            await this.StartStateObserverAsync(session, resuming, cancellationToken).ConfigureAwait(false);
            this.SessionEstablished?.Invoke(session.SessionId);
            return session;
        }
        finally
        {
            this.sessionInitializationLock.Release();
        }
    }

    private async Task UpsertAccountAsync(CancellationToken cancellationToken)
    {
        if (this.accountUpsertService is null || this.accountUpsertCompleted)
        {
            return;
        }
        if (this.accessBroker is null)
        {
            throw new AgentCredentialAccessException();
        }

        var request = GitHubCredentialAccessRequest.Create(
            GitHubCredentialPurpose.Agent,
            this.credentialRequestor ?? new AccessRequestor
            {
                Identifier = CredentialIdentityFactory.CreateRequestorIdentifier(AccessRequestorKind.Agent, "copilot-account-upsert"),
                Kind = AccessRequestorKind.Agent,
                SafeDisplayName = "Agent account",
            },
            this.credentialLineage,
            this.credentialUse is null
                ? "copilot-account-upsert"
                : $"{this.credentialUse.Fingerprint.Digest}:copilot-account-upsert",
            this.accessPresentationScope());
        if (this.credentialUse is { } parent)
        {
            request = request with { Use = request.Use with { MemoryScopes = parent.MemoryScopes } };
        }
        var outcome = await this.accessBroker.AcquireAsync(request, cancellationToken).ConfigureAwait(false);
        await using var result = outcome switch
        {
            AccessSucceeded<GitHubCredentialAccessResult> succeeded => succeeded.Result,
            AccessCancelled<GitHubCredentialAccessResult> => throw new OperationCanceledException(cancellationToken),
            AccessAuthorizationRequired<GitHubCredentialAccessResult> required => throw new AgentCredentialAccessException(
                CredentialLeaseRequiredActionKind.Authorization, required.RequestIdentifier),
            AccessReacquisitionRequired<GitHubCredentialAccessResult> required => throw new AgentCredentialAccessException(
                CredentialLeaseRequiredActionKind.Reacquisition, required.RequestIdentifier),
            _ => throw new AgentCredentialAccessException(),
        };
        await new AgentCredentialLeaseSet(result.Lease, null, null).UseAsync(async (material, _, token) =>
        {
            await this.accountUpsertService.UpsertForTokenAsync(material!, token).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        this.accountUpsertCompleted = true;
    }

    // Resumes the persisted Copilot session on the first creation when a resume id was provided, so
    // prior conversation history remains visible to the model (issue #3); otherwise creates a fresh
    // session. The resume id is one-shot. If resuming fails (for example the on-disk session has been
    // removed), fall back to creating a new session so the chat stays usable.
    private async Task<ICopilotSession> CreateOrResumeSessionAsync(ChatOptions? options, CancellationToken cancellationToken)
    {
        var resumeSessionId = this.pendingResumeSessionId;
        this.pendingResumeSessionId = null;

        if (!string.IsNullOrWhiteSpace(resumeSessionId))
        {
            try
            {
                var resumeConfig = BuildResumeSessionConfig(this.modelId, this.byokOptions, options, this.modelOptions, this.builtinToolPolicy);
                if (!string.IsNullOrWhiteSpace(this.workingDirectoryOverride))
                {
                    resumeConfig.WorkingDirectory = this.workingDirectoryOverride;
                }
                return await this.copilotClient!
                    .ResumeSessionAsync(resumeSessionId, resumeConfig, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not AgentCredentialAccessException)
            {
                this.loggerFactory?.CreateLogger<CopilotSdkChatClient>().LogWarning(
                    exception,
                    "Failed to resume Copilot session {SessionId}; creating a new session.",
                    resumeSessionId);
            }
        }

        var sessionConfig = BuildSessionConfig(this.modelId, this.byokOptions, options, this.modelOptions, this.builtinToolPolicy);
        if (!string.IsNullOrWhiteSpace(this.workingDirectoryOverride))
        {
            sessionConfig.WorkingDirectory = this.workingDirectoryOverride;
        }
        return await this.copilotClient!.CreateSessionAsync(sessionConfig, cancellationToken).ConfigureAwait(false);
    }

    // Issue #1443: resolves model.options.executor (via the shared executor-bindings path) and, when
    // it maps to a non-local connection-descriptor, connects a transport and builds a session-only
    // remote ICopilotClient. Returns null — so the caller uses the in-process CLI factory — when no
    // bindings/registry are wired or when the descriptor is local. A named but missing binding
    // fails closed before any local or remote client is opened.
    private async Task<ICopilotClient?> TryCreateRemoteClientAsync(CancellationToken cancellationToken)
    {
        if (this.executorBindings is null)
        {
            if (this.requiresRemoteProvider)
            {
                throw new InvalidOperationException("Remote model execution requires its configured executor binding.");
            }
            if (!string.IsNullOrWhiteSpace(this.modelExecutorName))
            {
                throw new InvalidOperationException(
                    $"Executor binding '{this.modelExecutorName}' could not be resolved.");
            }

            return null;
        }

        var descriptor = this.executorBindings.ResolveComponent(this.modelExecutorName);

        if (IsLocalDescriptor(descriptor))
        {
            if (this.requiresRemoteProvider)
            {
                throw new InvalidOperationException("Remote model execution cannot fall back to a local executor.");
            }
            return null;
        }
        if (this.executorTransportFactoryRegistry is null)
        {
            throw new InvalidOperationException(
                "Remote Copilot execution requires a configured executor transport registry.");
        }
        if ((this.byokOptions is not null || !string.IsNullOrWhiteSpace(this.remoteProviderReference))
            && !CopilotSessionTransportFrames.IsValidProviderReference(this.remoteProviderReference))
        {
            throw new InvalidOperationException(
                "Remote BYOK execution requires a valid worker-local remoteProvider reference.");
        }
        var reference = this.executionTrustContext?.RemoteReference;
        if (this.executionTrustContext is not null && reference is null)
        {
            throw new InvalidOperationException(
                "Remote Copilot execution requires a named trust-profile reference; inline trust profiles cannot be transported.");
        }

        var transport = await this.executorTransportFactoryRegistry
            .ConnectToAsync(descriptor, cancellationToken)
            .ConfigureAwait(false);
        return new CopilotClientOverTransport(
            transport,
            reference,
            this.remoteSessionTimeProvider,
            this.remoteSessionStartupTimeout,
            this.remoteSessionTerminalTimeout,
            this.remoteProviderReference,
            this.loggerFactory);
    }

    internal static bool IsLocalDescriptor(JsonElement descriptor)
    {
        if (descriptor.ValueKind != JsonValueKind.Object
            || !descriptor.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(type.GetString()))
        {
            throw new InvalidOperationException(
                "The Copilot executor binding is malformed.");
        }

        return string.Equals(
            type.GetString(),
            ExecutionTargetResolver.LocalDescriptorType,
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Computes a signature for the session-config inputs that, when changed between turns, require
    /// recreating the Copilot session (so live tool toggling, working-directory changes, and call-time
    /// model selection take effect). The BYOK provider is fixed for the lifetime of the client and is
    /// therefore not included; the model is included only as the call-time <see cref="ChatOptions.ModelId"/>
    /// override (issue #896). Tool order is ignored so that only an actual change to the tool set forces
    /// a recreation.
    /// </summary>
    public static string ComputeSessionSignature(ChatOptions? options)
        => ComputeSessionSignatureCore(options, workingDirectoryOverride: null);

    // Core implementation used by both the public static overload and EnsureSessionAsync (which
    // also factors in the in-process working-directory override set by SetWorkingDirectory).
    private static string ComputeSessionSignatureCore(ChatOptions? options, string? workingDirectoryOverride)
    {
        var toolNames = options?.Tools?
            .OfType<AIFunction>()
            .Select(static tool => tool.Name)
            .OrderBy(static name => name, StringComparer.Ordinal)
            ?? Enumerable.Empty<string>();

        var instructions = options?.Instructions ?? string.Empty;
        var reasoning = MapReasoningEffort(options?.Reasoning?.Effort) ?? string.Empty;
        var workingDirectory = workingDirectoryOverride ?? GetWorkingDirectory(options) ?? string.Empty;
        var modelOverride = string.IsNullOrWhiteSpace(options?.ModelId) ? string.Empty : options!.ModelId;

        return string.Join(
            '\u0001',
            "tools=" + string.Join(',', toolNames),
            "instructions=" + instructions,
            "reasoning=" + reasoning,
            "working-directory=" + workingDirectory,
            "model=" + modelOverride);
    }

    // Selects the model for a session: the call-time ChatOptions.ModelId when supplied, otherwise
    // the constructor-fixed model id (issue #896).
    private static string GetEffectiveModelId(string modelId, ChatOptions? options)
        => string.IsNullOrWhiteSpace(options?.ModelId) ? modelId : options!.ModelId!;

    private static string? MapReasoningEffort(ReasoningEffort? effort)
    {
        if (effort is null)
        {
            return null;
        }

        if (effort == ReasoningEffort.Low)
        {
            return "low";
        }

        if (effort == ReasoningEffort.Medium)
        {
            return "medium";
        }

        if (effort == ReasoningEffort.High)
        {
            return "high";
        }

        return null;
    }

    // Extracts the working directory from the runtime ChatOptions.AdditionalProperties override
    // (set by AgentChat.UpdateParameterValues for the /working-directory slash command, and seeded
    // from model options by AgentFactory.ConfigureChatOptions). Model options are intentionally not
    // read here: the chat client does not honour model parameters for the working directory (issue
    // #896). The value maps to CopilotClientOptions.Cwd (process level) and
    // SessionConfig.WorkingDirectory / ResumeSessionConfig.WorkingDirectory (session level). When
    // no override is present, the value defaults to the user's home directory rather than null so
    // that the CLI session always starts in a valid directory (issue #1462).
    private static string? GetWorkingDirectory(ChatOptions? options)
    {
        if (options?.AdditionalProperties?.TryGetValue("working-directory", out var chatValue) == true
            && chatValue is string chatDir
            && !string.IsNullOrEmpty(chatDir))
        {
            return chatDir;
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    /// <summary>Gets the human-readable display name for this client.</summary>
    public string DisplayName => this.displayName;

    /// <summary>An <see cref="IDisposable"/> that runs an action once on disposal.</summary>
    private sealed class DelegateDisposable(Action onDispose) : IDisposable
    {
        private Action? onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref this.onDispose, null)?.Invoke();
    }
}

/// <summary>
/// The resources and operations for a single Copilot streaming turn, established under the turn lock
/// by <see cref="CopilotSdkChatClient.RunStreamingTurnAsync"/>.
/// </summary>
/// <param name="Reader">The channel the session's events are written to and the turn reads from.</param>
/// <param name="Subscription">The session-event (and steering-queue) subscription, disposed at turn end.</param>
/// <param name="SendAsync">Sends the turn's prompt to the session.</param>
/// <param name="OnCancelledAsync">
/// Invoked when the turn is cancelled, before the lock is released, to abort the in-flight CLI turn and
/// invalidate the session.
/// </param>
/// <param name="OnPipeBrokenAsync">
/// Invoked when <see cref="SendAsync"/> throws <see cref="System.IO.IOException"/> on a resumed session,
/// before the retry. Invalidates the session without setting <c>pendingResumeSessionId</c> so the retry
/// creates a fresh session instead of attempting to resume the broken one again.
/// </param>
/// <param name="OnSendAccepted">Activates steering only after the initial send succeeds.</param>
internal sealed record StreamingTurnContext(
    System.Threading.Channels.ChannelReader<ChatResponseUpdate> Reader,
    IAsyncDisposable Subscription,
    Func<CancellationToken, Task> SendAsync,
    Func<Task> OnCancelledAsync,
    Func<Task> OnPipeBrokenAsync,
    Action? OnSendAccepted = null);

internal sealed class CredentialBoundCopilotClient(
    ICopilotClient inner,
    AgentCredentialLeaseSet credentials,
    CopilotByokOptions? byokOptions) : ICopilotClient
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        credentials.GuardRuntimeAsync(inner.StartAsync, cancellationToken);

    public Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken cancellationToken) =>
        credentials.GuardRuntimeAsync(inner.ListModelsAsync, cancellationToken);

    public Task<ICopilotSession> CreateSessionAsync(
        SessionConfig config,
        CancellationToken cancellationToken) =>
        credentials.UseAsync(async (material, modelOptions, token) =>
        {
            if (byokOptions is not null)
            {
                config.Provider = CopilotSdkChatClient.CreateProviderConfig(byokOptions, config.Model!, modelOptions);
                config.Provider.ApiKey = material;
            }
            var session = await inner.CreateSessionAsync(config, token).ConfigureAwait(false);
            return (ICopilotSession)new CredentialBoundCopilotSession(session, credentials);
        }, cancellationToken);

    public Task<ICopilotSession> ResumeSessionAsync(
        string sessionId,
        ResumeSessionConfig config,
        CancellationToken cancellationToken) =>
        credentials.UseAsync(async (material, modelOptions, token) =>
        {
            if (byokOptions is not null)
            {
                config.Provider = CopilotSdkChatClient.CreateProviderConfig(byokOptions, config.Model!, modelOptions);
                config.Provider.ApiKey = material;
            }
            var session = await inner.ResumeSessionAsync(sessionId, config, token).ConfigureAwait(false);
            return (ICopilotSession)new CredentialBoundCopilotSession(session, credentials);
        }, cancellationToken);

    public Task<EventsReadResult> ReadPersistedEventsAsync(
        ReadCopilotPersistedEventsRequest request,
        CancellationToken cancellationToken) =>
        credentials.GuardRuntimeAsync(token => inner.ReadPersistedEventsAsync(request, token), cancellationToken);

    public Task<IReadOnlyList<AgentRegistryLiveTargetEntry>> ListLiveSessionStatesAsync(CancellationToken cancellationToken) =>
        credentials.GuardRuntimeAsync(inner.ListLiveSessionStatesAsync, cancellationToken);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

internal sealed class CredentialBoundCopilotSession(
    ICopilotSession inner,
    AgentCredentialLeaseSet credentials) : ICopilotSession
{
    public string SessionId => inner.SessionId;
    public IDisposable Subscribe(Action<SessionEvent> handler) => inner.Subscribe(handler);

    public Task<AssistantMessageEvent?> SendAndWaitAsync(
        MessageOptions options,
        TimeSpan? timeout,
        CancellationToken cancellationToken) =>
        credentials.GuardRuntimeAsync(token => inner.SendAndWaitAsync(options, timeout, token), cancellationToken);

    public Task SendAsync(
        MessageOptions options,
        CancellationToken cancellationToken) =>
        credentials.GuardRuntimeAsync(token => inner.SendAsync(options, token), cancellationToken);

    public Task AbortAsync(CancellationToken cancellationToken) =>
        inner.AbortAsync(cancellationToken);

    public Task<IReadOnlyList<TaskInfo>> ListTasksAsync(CancellationToken cancellationToken) =>
        credentials.GuardRuntimeAsync(inner.ListTasksAsync, cancellationToken);

    public Task SetModelAsync(
        string modelId,
        CancellationToken cancellationToken) =>
        credentials.GuardRuntimeAsync(token => inner.SetModelAsync(modelId, token), cancellationToken);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
