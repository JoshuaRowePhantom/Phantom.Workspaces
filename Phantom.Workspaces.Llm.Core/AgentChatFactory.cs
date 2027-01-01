using AgentSchema;
using MongoDB.Bson;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Llm.Interfaces;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;

namespace Phantom.Workspaces.Llm;

/// <summary>
/// Reference-counted table of running <see cref="AgentChat"/> sessions.
/// On first <see cref="GetAsync"/> for a session ID the factory loads the session from
/// <see cref="IAgentPersistenceStore"/>, creates the chat, and adds it to
/// <see cref="RunningSessions"/>. On the last lease being released the chat is removed
/// from <see cref="RunningSessions"/> and disposed.
/// All <see cref="RunningSessions"/> mutations are dispatched on the foreground scheduler.
/// </summary>
internal sealed class AgentChatFactory : IRunningAgentChatFactory, IRestartableRunningAgentChatFactory, IAsyncDisposable
{
    private sealed class Entry
    {
        public required AgentChat AgentChat { get; init; }
        public int RefCount { get; set; }
        public TaskCompletionSource? DisposalCompletion { get; set; }
        public AgentRuntimeQueueCheckpoint? RestartCheckpoint { get; set; }
        public bool ShutdownConfirmed { get; set; }
        public Task? PendingRestartCleanup { get; set; }
        public Task? ReplacementResourceCleanup { get; set; }
    }

    private sealed class Lifecycle
    {
        public long Id { get; } = Interlocked.Increment(ref nextLifecycleId);
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public InitializationFlight? Flight { get; set; }
    }

    private sealed class InitializationFlight
    {
        public long Id { get; } = Interlocked.Increment(ref nextFlightId);
        public TaskCompletionSource<Entry> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Cancellation { get; } = new();
        public int Waiters { get; set; }
        public bool Abandoned { get; set; }
        public Exception? CleanupFailure { get; set; }
        public Entry? Published { get; set; }
        public AgentChat? Constructing;
    }

    private readonly IAgentPersistenceStore _store;
    private readonly AgentServices _services;
    private readonly TaskScheduler _foregroundScheduler;
    private readonly object _foregroundCollectionGate = new();
    private Task _foregroundCollectionTail = Task.CompletedTask;
    private readonly ILogger _logger;
    private static long nextLifecycleId;
    private static long nextFlightId;
    private readonly object _tableGate = new();
    // Lifecycle identities are retained until factory disposal, so late releases can never
    // acquire a different gate for the same session while an old operation is still draining.
    private readonly Dictionary<AgentSessionId, Lifecycle> _lifecycles = new();
    private readonly ConcurrentDictionary<AgentSessionId, Entry> _entries = new();
    private readonly ObservableCollection<RunningAgentChat> _runningSessions = new();
    private volatile bool _disposed;
    private TaskCompletionSource? _disposeCompletion;

    public ObservableCollection<RunningAgentChat> RunningSessions => _runningSessions;

    public AgentChatFactory(
        IAgentPersistenceStore store,
        AgentServices services,
        TaskScheduler foregroundScheduler)
    {
        _store = store;
        _services = services;
        _foregroundScheduler = foregroundScheduler;
        _logger = services.LoggerFactory?.CreateLogger<AgentChatFactory>()
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentChatFactory>.Instance;
    }

    public Task<RunningAgentChatLease> GetOrCreateAsync(
        AgentSessionId sessionId,
        AgentDefinition? definition = null,
        AgentServices? services = null,
        string? displayNameOverride = null,
        string? descriptionOverride = null,
        bool registerAsRunningAgent = true,
        CancellationToken ct = default)
        => this.GetOrCreateAsync(
            sessionId,
            definition,
            services,
            displayNameOverride,
            descriptionOverride,
            registerAsRunningAgent,
            ct,
            null);

    internal Task<RunningAgentChatLease> GetOrCreateAsync(
        AgentSessionId sessionId,
        AgentDefinition? definition,
        AgentServices? services,
        string? displayNameOverride,
        string? descriptionOverride,
        bool registerAsRunningAgent,
        CancellationToken ct,
        AgentRuntimeQueueCheckpoint? runtimeQueueCheckpoint)
        => AcquireAsync(sessionId, definition, services, displayNameOverride, descriptionOverride,
            null, registerAsRunningAgent, exclusive: false, resolveTrust: true, ct, runtimeQueueCheckpoint);

    public Task<RunningAgentChatLease> GetAsync(
        AgentSessionId sessionId,
        bool registerAsRunningAgent = true,
        CancellationToken ct = default)
        => AcquireAsync(sessionId, null, null, null, null, null, registerAsRunningAgent,
            exclusive: false, resolveTrust: false, ct, null);

    public Task<RunningAgentChatLease> CreateAsync(
        AgentDefinition definition,
        AgentSessionId sessionId,
        AgentServices? services = null,
        string? displayNameOverride = null,
        string? descriptionOverride = null,
        string? nameOverride = null,
        CancellationToken ct = default)
        => AcquireAsync(sessionId, definition, services, displayNameOverride, descriptionOverride,
            nameOverride, registerAsRunningAgent: true, exclusive: true, resolveTrust: false, ct, null);

    private Lifecycle GetLifecycle(AgentSessionId sessionId)
    {
        var started = Stopwatch.GetTimestamp();
        Lifecycle lifecycle;
        lock (_tableGate)
        {
            if (!_lifecycles.TryGetValue(sessionId, out lifecycle!))
                _lifecycles.Add(sessionId, lifecycle = new Lifecycle());
        }
        LogPhase("table-wait", "acquired", started, lifecycle.Id);
        return lifecycle;
    }

    private void LogPhase(string phase, string outcome, long started, long lifecycleId, long flightId = 0)
    {
        // Diagnostics must not own admission or strand a reserved initialization flight.
        try
        {
            _logger.LogInformation(
                "Agent factory lifecycle {Lifecycle}; flight {Flight}; phase {Phase}; outcome {Outcome}; elapsedMs {ElapsedMs}",
                lifecycleId, flightId, phase, outcome, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception) { }
    }

    private IDisposable? BeginInitializationScope(Lifecycle lifecycle, InitializationFlight flight)
    {
        try { return _logger.BeginScope("Agent factory lifecycle {Lifecycle}; flight {Flight}", lifecycle.Id, flight.Id); }
        catch (Exception) { return null; }
    }

    private async Task<RunningAgentChatLease> AcquireAsync(
        AgentSessionId sessionId, AgentDefinition? definition, AgentServices? services,
        string? displayName, string? description, string? name, bool registerAsRunningAgent,
        bool exclusive, bool resolveTrust, CancellationToken ct,
        AgentRuntimeQueueCheckpoint? runtimeQueueCheckpoint)
    {
        var lifecycle = GetLifecycle(sessionId);
        while (true)
        {
            InitializationFlight? flight = null;
            Entry? ready = null;
            Task? drain = null;
            var start = false;
            var admissionStarted = Stopwatch.GetTimestamp();
            LogPhase("session-admission", "waiting", admissionStarted, lifecycle.Id);
            try { await lifecycle.Gate.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                LogPhase("session-admission", "cancelled", admissionStarted, lifecycle.Id);
                throw;
            }
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (exclusive && (_entries.ContainsKey(sessionId) || lifecycle.Flight is not null))
                    throw new InvalidOperationException($"A session with ID '{sessionId}' is already running.");
                if (_entries.TryGetValue(sessionId, out var existing))
                {
                    if (existing.DisposalCompletion is not null)
                        drain = existing.DisposalCompletion.Task;
                    else
                    {
                        existing.RefCount++;
                        ready = existing;
                    }
                }
                else if (lifecycle.Flight is { CleanupFailure: not null } failed)
                    drain = failed.Completion.Task;
                else if (lifecycle.Flight is { Abandoned: true } abandoned)
                {
                    // A cancelled startup still owns the ID until its cleanup has settled.
                    drain = abandoned.Completion.Task.ContinueWith(_ => { },
                        CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                }
                else
                {
                    flight = lifecycle.Flight;
                    if (flight is null)
                    {
                        lifecycle.Flight = flight = new InitializationFlight();
                        start = true;
                    }
                    flight.Waiters++;
                }
            }
            finally
            {
                lifecycle.Gate.Release();
                LogPhase("session-admission", "acquired", admissionStarted, lifecycle.Id);
            }

            if (ready is not null)
                return MakeLease(sessionId, ready.AgentChat);
            if (drain is not null)
            {
                await drain.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }
            if (start)
                ObserveCleanup(InitializeAsync(sessionId, lifecycle, flight!, definition, services,
                    displayName, description, name, registerAsRunningAgent, resolveTrust, runtimeQueueCheckpoint));
            var started = Stopwatch.GetTimestamp();
            LogPhase("session-flight", "waiting", started, lifecycle.Id, flight!.Id);
            try
            {
                ready = await flight!.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
                LogPhase("session-flight", "ready", started, lifecycle.Id, flight.Id);
                return MakeLease(sessionId, ready.AgentChat);
            }
            catch (Exception error)
            {
                await WithdrawAsync(sessionId, lifecycle, flight!).ConfigureAwait(false);
                LogPhase("session-flight", error is OperationCanceledException ? "cancelled" : "failed",
                    started, lifecycle.Id, flight!.Id);
                throw;
            }
        }
    }

    private async Task WithdrawAsync(AgentSessionId sessionId, Lifecycle lifecycle, InitializationFlight flight)
    {
        Entry? release;
        var cancel = false;
        await lifecycle.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            flight.Waiters--;
            release = flight.Published;
            if (release is null && flight.Waiters == 0 && !flight.Completion.Task.IsCompleted)
                flight.Abandoned = cancel = true;
        }
        finally { lifecycle.Gate.Release(); }
        if (cancel)
            CancelFlight(flight);
        if (release is not null)
            await ReleaseAsync(sessionId, release.AgentChat).ConfigureAwait(false);
    }

    private static void CancelFlight(InitializationFlight flight)
    {
        try { ObserveCleanup(flight.Cancellation.CancelAsync()); }
        catch (ObjectDisposedException) { } // Completed startup no longer needs cancellation.
    }

    private async Task InitializeAsync(
        AgentSessionId sessionId, Lifecycle lifecycle, InitializationFlight flight,
        AgentDefinition? definition, AgentServices? services,
        string? displayName, string? description, string? name,
        bool registerAsRunningAgent, bool resolveTrust, AgentRuntimeQueueCheckpoint? runtimeQueueCheckpoint)
    {
        var started = Stopwatch.GetTimestamp();
        using var scope = BeginInitializationScope(lifecycle, flight);
        LogPhase("initialization", "started", started, lifecycle.Id, flight.Id);
        AgentChat? chat = null;
        AgentChat? constructing = null;
        var ct = flight.Cancellation.Token;
        try
        {
            var effectiveServices = WithSelfAsFactory(services ?? _services);
            var trust = resolveTrust
                ? effectiveServices.RemoteAgentSessionRuntimeIntent is not null
                    ? effectiveServices.AgentExecutionTrustContext as Trust.AgentExecutionTrustContext
                    : await AgentFactory.ResolveExecutionTrustContextAsync(definition,
                        effectiveServices.TrustProfileResolver as Trust.ITrustProfileProvider,
                        effectiveServices, ct).ConfigureAwait(false)
                : null;
            if (trust is not null)
                effectiveServices = effectiveServices with { AgentExecutionTrustContext = trust, ExecutionTrustContext = trust };
            if (definition is not null)
                await _store.StoreAsync(new StoreRequestAgent
                {
                    Agent = new PersistedAgent
                    {
                        AgentSessionId = sessionId.Value!,
                        AgentDefinitionJson = BsonDocument.Parse(definition.ToJson()),
                    }
                }, ct).ConfigureAwait(false);
            chat = await CreateChatOnForegroundAsync(new InternalCreateAgentChatRequest
            {
                AgentDefinition = definition,
                AgentSessionId = sessionId.Value,
                AgentServices = effectiveServices,
                ExecutionTrustContext = trust,
                ConfiguredStore = _store,
                ClientOverride = effectiveServices.ChatClientOverride,
                DisplayNameOverride = displayName,
                DescriptionOverride = description,
                NameOverride = name,
                ForegroundScheduler = _foregroundScheduler,
                CancellationToken = ct,
                RuntimeQueueCheckpoint = runtimeQueueCheckpoint,
            }, ct, value =>
            {
                constructing = value;
                Volatile.Write(ref flight.Constructing, value);
            }).ConfigureAwait(false);
            PopulateAgentChatRef(effectiveServices, chat);
            if (registerAsRunningAgent)
                await PostToForegroundAsync(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _runningSessions.Add(new RunningAgentChat(sessionId, this, chat));
                }).ConfigureAwait(false);
            await lifecycle.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ct.ThrowIfCancellationRequested();
                if (flight.Abandoned || !ReferenceEquals(lifecycle.Flight, flight))
                    throw new OperationCanceledException(ct);
                var entry = new Entry { AgentChat = chat, RefCount = flight.Waiters };
                _entries[sessionId] = entry;
                flight.Published = entry;
                lifecycle.Flight = null;
                flight.Completion.TrySetResult(entry);
            }
            finally { lifecycle.Gate.Release(); }
            LogPhase("initialization", "ready", started, lifecycle.Id, flight.Id);
        }
        catch (Exception error)
        {
            Exception failure = error;
            Exception? cleanupFailure = null;
            if (chat is not null)
            {
                try
                {
                    await PostToForegroundAsync(() =>
                    {
                        var item = _runningSessions.FirstOrDefault(value => ReferenceEquals(value.AgentChat, chat));
                        if (item is not null) _runningSessions.Remove(item);
                    }).ConfigureAwait(false);
                }
                catch (Exception cleanupError)
                {
                    cleanupFailure = cleanupError;
                    failure = new AggregateException(error, cleanupError);
                }
                try
                {
                    await CleanupChatAsync(chat).ConfigureAwait(false);
                }
                catch (Exception cleanupError)
                {
                    cleanupFailure = cleanupError;
                    failure = new AggregateException(failure, cleanupError);
                }
            }
            else if (constructing is not null)
            {
                try { await constructing.ResourceCleanupCompletion.ConfigureAwait(false); }
                catch (Exception cleanupError) { cleanupFailure = cleanupError; }
            }
            await lifecycle.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                flight.CleanupFailure = cleanupFailure;
                if (cleanupFailure is null && ReferenceEquals(lifecycle.Flight, flight))
                    lifecycle.Flight = null;
                if (failure is OperationCanceledException cancelled)
                    flight.Completion.TrySetCanceled(cancelled.CancellationToken);
                else
                    flight.Completion.TrySetException(failure);
            }
            finally { lifecycle.Gate.Release(); }
            await ((Task)flight.Completion.Task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            LogPhase("initialization", error is OperationCanceledException ? "cancelled" : "failed",
                started, lifecycle.Id, flight.Id);
        }
        finally { flight.Cancellation.Dispose(); }
    }

    private RunningAgentChatLease MakeLease(AgentSessionId sessionId, AgentChat agentChat)
    {
        var released = false;
        var leaseGate = new SemaphoreSlim(1, 1);
        return new RunningAgentChatLease(sessionId, agentChat, async () =>
        {
            await leaseGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!released)
                {
                    await ReleaseAsync(sessionId, agentChat).ConfigureAwait(false);
                    released = true;
                }
            }
            finally { leaseGate.Release(); }
        }, prepareIdleClose: async ct =>
        {
            await leaseGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (released) return true;
                released = await ReleaseAsync(sessionId, agentChat, idleOnly: true).ConfigureAwait(false);
                return released;
            }
            finally { leaseGate.Release(); }
        });
    }

    public async Task<bool> TerminateAsync(
        AgentSessionId sessionId,
        CancellationToken ct = default)
        => await this.TerminateCoreAsync(sessionId, null, ct).ConfigureAwait(false);

    public Task<bool> TerminateExactAsync(AgentSessionId sessionId, IAgentChat expected, CancellationToken ct = default)
        => this.TerminateCoreAsync(sessionId, expected, ct);

    public Task<RunningAgentChatLease> RestartExactAsync(
        AgentSessionId sessionId,
        IAgentChat expected,
        AgentServices? services,
        Func<AgentRuntimeQueueCheckpoint, CancellationToken, ValueTask> persistCheckpointAsync,
        CancellationToken cancellationToken = default)
        => this.RestartExactAsync(
            sessionId,
            expected,
            services,
            persistCheckpointAsync,
            cancellationToken,
            _ => ValueTask.CompletedTask,
            CancellationToken.None,
            false);

    internal async Task<RunningAgentChatLease> RestartExactAsync(
        AgentSessionId sessionId,
        IAgentChat expected,
        AgentServices? services,
        Func<AgentRuntimeQueueCheckpoint, CancellationToken, ValueTask> persistCheckpointAsync,
        CancellationToken cancellationToken,
        Func<CancellationToken, ValueTask> persistStoppedAsync,
        CancellationToken runtimeLifetimeCancellationToken,
        bool durableOwnerCommit = true,
        TimeProvider? cleanupTimeProvider = null,
        Func<CancellationToken, Task>? retirePresentationsAsync = null,
        Func<Task<AgentChat>, Task<AgentChat>, Task>? beforeAwaitingReplacementForTesting = null)
    {
        Entry original;
        AgentRuntimeQueueCheckpoint checkpoint;
        TaskCompletionSource completion;
        var gate = GetLifecycle(sessionId).Gate;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(this._disposed, this);
            if (!this._entries.TryGetValue(sessionId, out original!)
                || !ReferenceEquals(original.AgentChat, expected)
                || original.ReplacementResourceCleanup is { IsCompletedSuccessfully: false }
                || original.DisposalCompletion is not null
                    && !(original.ShutdownConfirmed && original.DisposalCompletion.Task.IsFaulted))
                throw new InvalidOperationException("The expected agent runtime changed or is stopping.");
            checkpoint = original.RestartCheckpoint ?? original.AgentChat.BeginRuntimeHandoff();
            try
            {
                await persistCheckpointAsync(checkpoint, cancellationToken).ConfigureAwait(false);
                if (!durableOwnerCommit)
                    cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                if (!original.ShutdownConfirmed)
                    original.AgentChat.RollbackRuntimeHandoff();
                throw;
            }
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            original.DisposalCompletion = completion;
            original.RefCount = 0;
            original.RestartCheckpoint = checkpoint;
        }
        finally
        {
            gate.Release();
        }

        original.AgentChat.InputQueueManager.CommitRuntimeHandoff();
        AgentChat? replacement = null;
        var shutdownAttempted = false;
        try
        {
            await this.PostRestartForegroundAsync(() =>
            {
                var running = this._runningSessions.FirstOrDefault(item =>
                    ReferenceEquals(item.AgentChat, original.AgentChat));
                if (running is not null)
                    this._runningSessions.Remove(running);
            }, runtimeLifetimeCancellationToken, cleanupTimeProvider ?? TimeProvider.System).ConfigureAwait(false);
            if (!original.ShutdownConfirmed)
            {
                using var deadline = new CancellationTokenSource(
                    TimeSpan.FromSeconds(15), cleanupTimeProvider ?? TimeProvider.System);
                using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(
                    deadline.Token, runtimeLifetimeCancellationToken);
                shutdownAttempted = true;
                if (retirePresentationsAsync is not null)
                {
                    var retiring = retirePresentationsAsync(cleanup.Token);
                    original.PendingRestartCleanup = retiring;
                    ObserveCleanup(retiring);
                    await retiring.WaitAsync(cleanup.Token).ConfigureAwait(false);
                }
                var terminating = CleanupChatAsync(original.AgentChat, terminate: true);
                original.PendingRestartCleanup = terminating;
                ObserveCleanup(terminating);
                await terminating.WaitAsync(cleanup.Token).ConfigureAwait(false);
                cleanup.Token.ThrowIfCancellationRequested();
                var persisting = original.AgentChat.PersistFinalRuntimeStateAsync(cleanup.Token).AsTask();
                original.PendingRestartCleanup = persisting;
                ObserveCleanup(persisting);
                await persisting.WaitAsync(cleanup.Token).ConfigureAwait(false);
                cleanup.Token.ThrowIfCancellationRequested();
                original.ShutdownConfirmed = true;
            }

            using (var deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(15), cleanupTimeProvider ?? TimeProvider.System))
            using (var cleanup = CancellationTokenSource.CreateLinkedTokenSource(
                deadline.Token, runtimeLifetimeCancellationToken))
            {
                var transitioning = persistStoppedAsync(cleanup.Token).AsTask();
                original.PendingRestartCleanup = transitioning;
                ObserveCleanup(transitioning);
                try
                {
                    await transitioning.WaitAsync(cleanup.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException error) when (!transitioning.IsCompleted)
                {
                    // The owner must fence before a pending durable transition observes
                    // cancellation; confirmed chat shutdown alone cannot authorize retry.
                    original.ShutdownConfirmed = false;
                    throw new AgentRuntimeRestartCleanupUnconfirmedException(error);
                }
                cleanup.Token.ThrowIfCancellationRequested();
            }
            runtimeLifetimeCancellationToken.ThrowIfCancellationRequested();
            var effectiveServices = this.WithSelfAsFactory(
                services ?? original.AgentChat.RuntimeServices ?? this._services);
            using var startupDeadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(15), cleanupTimeProvider ?? TimeProvider.System);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(
                startupDeadline.Token, runtimeLifetimeCancellationToken);
            var creating = this.CreateChatOnForegroundAsync(
                original.AgentChat.CreateRuntimeReplacementRequest(effectiveServices, checkpoint) with
                {
                    CancellationToken = startup.Token,
                },
                startup.Token,
                chat => original.ReplacementResourceCleanup = chat.ResourceCleanupCompletion);
            var waiting = creating.WaitAsync(startup.Token);
            if (beforeAwaitingReplacementForTesting is not null)
                await beforeAwaitingReplacementForTesting(creating, waiting).ConfigureAwait(false);
            try
            {
                replacement = await waiting.ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (waiting.IsCanceled
                && creating.Status is not (TaskStatus.Canceled or TaskStatus.Faulted))
            {
                // Cancellation can win the wait even if creation succeeds before we resume.
                original.ShutdownConfirmed = false;
                var lateCleanup = CleanupLateReplacementAsync(creating);
                original.PendingRestartCleanup = lateCleanup;
                ObserveCleanup(lateCleanup);
                throw new AgentRuntimeRestartCleanupUnconfirmedException(error);
            }
            runtimeLifetimeCancellationToken.ThrowIfCancellationRequested();
            PopulateAgentChatRef(effectiveServices, replacement);
            await gate.WaitAsync(startup.Token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(this._disposed, this);
                if (!this._entries.TryGetValue(sessionId, out var current)
                    || !ReferenceEquals(current, original))
                    throw new InvalidOperationException("The restarting runtime registration changed.");
                this._entries[sessionId] = new Entry
                {
                    AgentChat = replacement,
                    RefCount = 1,
                    DisposalCompletion = completion,
                    ReplacementResourceCleanup = replacement.ResourceCleanupCompletion,
                };
            }
            finally
            {
                gate.Release();
            }
            await this.PostRestartForegroundAsync(() =>
                this._runningSessions.Add(new RunningAgentChat(sessionId, this, replacement)),
                startup.Token, cleanupTimeProvider ?? TimeProvider.System)
                .ConfigureAwait(false);
            await gate.WaitAsync(startup.Token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(this._disposed, this);
                var published = this._entries[sessionId];
                published.DisposalCompletion = null;
                published.ReplacementResourceCleanup = null;
            }
            finally
            {
                gate.Release();
            }
            completion.TrySetResult();
            return this.MakeLease(sessionId, replacement);
        }
        catch (Exception error)
        {
            Exception failure = error;
            if (!shutdownAttempted && !original.ShutdownConfirmed)
            {
                var stopping = CleanupChatAsync(original.AgentChat, terminate: true);
                original.PendingRestartCleanup = stopping;
                ObserveCleanup(stopping);
            }
            if (replacement is not null)
            {
                ObserveCleanup(this.PostToForegroundAsync(() =>
                {
                    for (var index = this._runningSessions.Count - 1; index >= 0; index--)
                        if (ReferenceEquals(this._runningSessions[index].AgentChat, replacement))
                            this._runningSessions.RemoveAt(index);
                }));
                if (error is OperationCanceledException)
                {
                    original.ShutdownConfirmed = false;
                    failure = new AgentRuntimeRestartCleanupUnconfirmedException(error);
                }
                try
                {
                    using var deadline = new CancellationTokenSource(
                        TimeSpan.FromSeconds(15), cleanupTimeProvider ?? TimeProvider.System);
                    var cleaning = CleanupChatAsync(replacement);
                    original.PendingRestartCleanup = cleaning;
                    ObserveCleanup(cleaning);
                    await cleaning.WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (Exception cleanupError)
                {
                    failure = new AggregateException(error, cleanupError);
                }
            }
            completion.TrySetException(failure);
            // Observe the shared failure while retaining the stopped entry as an acquisition fence.
            await completion.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!ReferenceEquals(failure, error))
                throw failure;
            throw;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte> outstandingRestartCleanup = new();

    private async Task PostRestartForegroundAsync(
        Action action,
        CancellationToken cancellationToken,
        TimeProvider timeProvider)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), timeProvider);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        var token = lifetime.Token;
        var scheduled = this.PostToForegroundAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            action();
        });
        ObserveCleanup(scheduled);
        await scheduled.WaitAsync(token).ConfigureAwait(false);
    }

    private static void ObserveCleanup(Task cleanup)
    {
        outstandingRestartCleanup.TryAdd(cleanup, 0);
        _ = cleanup.ContinueWith(task =>
        {
            _ = task.Exception;
            outstandingRestartCleanup.TryRemove(task, out _);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static async Task CleanupLateReplacementAsync(Task<AgentChat> creating)
    {
        var lateReplacement = await creating.ConfigureAwait(false);
        await CleanupChatAsync(lateReplacement).ConfigureAwait(false);
    }

    private static async Task CleanupChatAsync(AgentChat chat, bool terminate = false)
    {
        Exception? failure = null;
        if (terminate)
        {
            try { await chat.TerminateAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
        }
        try
        {
            // DisposeAsync is idempotent and can suppress an earlier disposal failure.
            // Always confirm the actual resource result, including when termination failed early.
            await chat.DisposeAsync().ConfigureAwait(false);
            await chat.ResourceCleanupCompletion.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (failure is null)
                failure = error;
            else if (!ReferenceEquals(failure, error))
                failure = new AggregateException(failure, error);
        }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private async Task<bool> TerminateCoreAsync(AgentSessionId sessionId, IAgentChat? expected, CancellationToken ct)
    {
        var lifecycle = GetLifecycle(sessionId);
        InitializationFlight? startup = null;
        AgentChat? toDispose;
        TaskCompletionSource? disposalCompletion = null;
        bool ownsDisposal = false;

        await lifecycle.Gate.WaitAsync(ct);
        try
        {
            if (!_entries.TryGetValue(sessionId, out var entry))
            {
                if (lifecycle.Flight is not { } initializing
                    || expected is not null && !ReferenceEquals(Volatile.Read(ref initializing.Constructing), expected))
                    return false;
                startup = initializing;
                startup.Abandoned = true;
                toDispose = null;
            }
            else
            {
                if (expected is not null && !ReferenceEquals(entry.AgentChat, expected))
                    return false;
                entry.RefCount = 0;
                ownsDisposal = entry.DisposalCompletion is null;
                entry.DisposalCompletion ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                disposalCompletion = entry.DisposalCompletion;
                toDispose = entry.AgentChat;
            }
        }
        finally
        {
            lifecycle.Gate.Release();
        }

        if (startup is not null)
        {
            CancelFlight(startup);
            await ((Task)startup.Completion.Task).WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            ct.ThrowIfCancellationRequested();
            if (startup.CleanupFailure is not null)
                await startup.Completion.Task.ConfigureAwait(false);
            return true;
        }
        if (!ownsDisposal)
        {
            if (disposalCompletion!.Task.IsFaulted)
                await disposalCompletion.Task.WaitAsync(ct).ConfigureAwait(false);
            await toDispose!.TerminateAsync(ct).ConfigureAwait(false);
            await disposalCompletion.Task.WaitAsync(ct).ConfigureAwait(false);
            return true;
        }

        await DisposeEntryAsync(sessionId, toDispose!, disposalCompletion!, terminate: true).ConfigureAwait(false);
        return true;
    }

    private async Task DisposeEntryAsync(
        AgentSessionId sessionId, AgentChat chat, TaskCompletionSource completion, bool terminate,
        bool factoryDisposal = false)
    {
        Exception? failure = null;
        try
        {
            await PostToForegroundAsync(() =>
            {
                var item = _runningSessions.FirstOrDefault(r => r.SessionId == sessionId
                    && ReferenceEquals(r.AgentChat, chat));
                if (item is not null)
                    _runningSessions.Remove(item);
            });
        }
        catch (Exception error)
        {
            failure = error;
        }
        try
        {
            if (factoryDisposal)
                await chat.DisposeAsync().ConfigureAwait(false);
            else
                await CleanupChatAsync(chat, terminate).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = failure is null ? error : new AggregateException(failure, error);
        }

        if (failure is null)
        {
            var gate = GetLifecycle(sessionId).Gate;
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                if (_entries.TryGetValue(sessionId, out var current)
                    && ReferenceEquals(current.AgentChat, chat))
                    _entries.TryRemove(sessionId, out _);
            }
            finally
            {
                gate.Release();
            }
            completion.TrySetResult();
        }
        else
        {
            // A failed teardown is not a reusable chat or permission to start its replacement.
            completion.TrySetException(failure);
        }
        await completion.Task.ConfigureAwait(false);
    }

    // Fix #1109: every chat this factory creates MUST reach back to the factory so restore
    // (AgentChat.RestoreSubAgentsAsync) and live sub-agent creation work. The factory *is* the
    // IRunningAgentChatFactory. Always inject unconditionally — the old
    // "preserve intentional override" branch is gone because a null override was the same silent
    // misroute (issue #1110) as no factory at all, and an intentional non-null override that
    // wasn't the outer factory would be wired past our sub-agent lifecycle bookkeeping.
    //
    // #1306: Also inject a fresh <see cref="AgentChatRef"/> as
    // <see cref="AgentServices.CurrentAgentChatRef"/> so the named
    // <c>agent-session</c> toolset registered via
    // <see cref="ToolsetFactory.CreateAgentSessionToolsetFactory(IToolsetFactory?)"/> can resolve
    // the parent chat when its tools are invoked. The caller populates <c>chatRef.Chat</c>
    // after <see cref="AgentChat.CreateAsync"/> returns.
    private AgentServices WithSelfAsFactory(AgentServices baseServices)
        => baseServices with { RunningAgentChatFactory = this, CurrentAgentChatRef = new AgentChatRef() };

    private static void PopulateAgentChatRef(AgentServices effectiveServices, AgentChat chat)
    {
        if (effectiveServices.CurrentAgentChatRef is AgentChatRef chatRef)
        {
            chatRef.Chat = chat;
        }
    }

    private async ValueTask<bool> ReleaseAsync(AgentSessionId sessionId, AgentChat expected, bool idleOnly = false)
    {
        var gate = GetLifecycle(sessionId).Gate;
        AgentChat? toDispose = null;
        TaskCompletionSource? disposalCompletion = null;

        await gate.WaitAsync();
        try
        {
            if (_entries.TryGetValue(sessionId, out var entry)
                && ReferenceEquals(entry.AgentChat, expected)
                && entry.DisposalCompletion is null)
            {
                if (idleOnly && !expected.TryCommitIdleViewerRelease(entry.RefCount == 1, CommitRelease))
                    return false;
                if (!idleOnly)
                    CommitRelease();

                void CommitRelease()
                {
                    entry.RefCount--;
                    if (entry.RefCount <= 0)
                    {
                        entry.RefCount = 0;
                        entry.DisposalCompletion ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        disposalCompletion = entry.DisposalCompletion;
                        toDispose = entry.AgentChat;
                    }
                }
            }
            else if (idleOnly)
                return false;
        }
        finally
        {
            gate.Release();
        }

        if (toDispose is not null)
        {
            await DisposeEntryAsync(sessionId, toDispose, disposalCompletion!, terminate: false).ConfigureAwait(false);
        }
        return true;
    }

    public ValueTask DisposeAsync()
    {
        KeyValuePair<AgentSessionId, Lifecycle>[] lifecycles;
        TaskCompletionSource completion;
        lock (_tableGate)
        {
            if (_disposeCompletion is not null)
                return new ValueTask(_disposeCompletion.Task);
            _disposed = true;
            _disposeCompletion = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lifecycles = _lifecycles.ToArray();
        }
        ObserveCleanup(CompleteDisposalAsync());
        return new ValueTask(completion.Task);

        async Task CompleteDisposalAsync()
        {
            try
            {
                await Task.WhenAll(lifecycles.Select(pair =>
                    DisposeLifecycleAsync(pair.Key, pair.Value))).ConfigureAwait(false);
                completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
        }
    }

    private async Task DisposeLifecycleAsync(AgentSessionId sessionId, Lifecycle lifecycle)
    {
        InitializationFlight? flight;
        Entry? entry;
        TaskCompletionSource? completion = null;
        var ownsDisposal = false;
        await lifecycle.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            flight = lifecycle.Flight;
            if (flight is not null)
                flight.Abandoned = true;
            if (_entries.TryGetValue(sessionId, out entry))
            {
                ownsDisposal = entry.DisposalCompletion is null;
                entry.RefCount = 0;
                entry.DisposalCompletion ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                completion = entry.DisposalCompletion;
            }
        }
        finally { lifecycle.Gate.Release(); }
        if (flight is not null)
        {
            CancelFlight(flight);
            await ((Task)flight.Completion.Task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (flight.CleanupFailure is not null)
                await flight.Completion.Task.ConfigureAwait(false);
        }
        if (entry is not null)
        {
            if (ownsDisposal)
                await DisposeEntryAsync(sessionId, entry.AgentChat, completion!, terminate: false,
                    factoryDisposal: true).ConfigureAwait(false);
            else
            {
                await completion!.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (entry.PendingRestartCleanup is { } pending)
                    await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                // Join registered cleanup without re-reporting its owner's failure.
                // A replacement that never finished publication still needs independent confirmation.
                await Task.WhenAll(
                    entry.AgentChat.DisposeAsync().AsTask(),
                    entry.ReplacementResourceCleanup ?? Task.CompletedTask).ConfigureAwait(false);
            }
        }
    }

    private Task PostToForegroundAsync(Action action)
    {
        lock (_foregroundCollectionGate)
        {
            // Serialize only synchronous collection callbacks on the supplied foreground
            // scheduler. A failed callback faults its caller, not the next queued callback.
            return _foregroundCollectionTail = _foregroundCollectionTail.ContinueWith(
                _ => action(),
                CancellationToken.None,
                TaskContinuationOptions.None,
                _foregroundScheduler);
        }
    }

    // AgentChat construction and initialization must happen on the foreground context (issue
    // #909). The factory is invoked both from the GUI (already on the UI thread) and from
    // thread-agnostic contexts such as agent tools creating sub-sessions; since the factory owns
    // the foreground scheduler, it schedules creation onto it so the invariant holds structurally
    // for every caller.
    //
    // #1405: the secret-materialization/consent gate runs here, on the foreground scheduler, so the
    // GUI open-session path materializes ${SECRET:...} placeholders (and can surface the consent
    // dialog on the UI thread) before the MCP transport is built. AgentFactory.CreateAgentChatAsync
    // materializes on its own path; MaterializeSecretsIfNeededAsync is idempotent so a definition
    // already carrying opaque handles is not re-scanned or re-prompted.
    private Task<AgentChat> CreateChatOnForegroundAsync(
        InternalCreateAgentChatRequest request,
        CancellationToken ct,
        Action<AgentChat>? onConstructed = null)
        => Task.Factory.StartNew(
            async () =>
            {
                var (definition, services) = await AgentFactory.MaterializeSecretsIfNeededAsync(
                    request.AgentDefinition,
                    request.AgentServices,
                    manifest: null,
                    agentSessionId: request.AgentSessionId,
                    ct).ConfigureAwait(true);
                var effectiveRequest = request with
                {
                    AgentDefinition = definition,
                    AgentServices = services,
                    OwnedResources = !ReferenceEquals(request.AgentServices?.SecretPlaceholderResolver, services?.SecretPlaceholderResolver)
                        && services?.SecretPlaceholderResolver is Secrets.ISecretPlaceholderResolver resolver
                            ? (request.OwnedResources ?? []).Append(resolver).ToArray()
                            : request.OwnedResources,
                };
                var ownershipTransferred = false;
                try
                {
                    return await AgentChat.CreateAsync(effectiveRequest, chat =>
                    {
                        ownershipTransferred = true;
                        onConstructed?.Invoke(chat);
                    }).ConfigureAwait(true);
                }
                catch
                {
                    if (!ownershipTransferred
                        && !ReferenceEquals(request.AgentServices?.SecretPlaceholderResolver, services?.SecretPlaceholderResolver)
                        && services?.SecretPlaceholderResolver is Secrets.ISecretPlaceholderResolver ownedResolver)
                    {
                        await ownedResolver.DisposeAsync().ConfigureAwait(true);
                    }
                    throw;
                }
            },
            ct,
            TaskCreationOptions.DenyChildAttach,
            _foregroundScheduler).Unwrap();
}
