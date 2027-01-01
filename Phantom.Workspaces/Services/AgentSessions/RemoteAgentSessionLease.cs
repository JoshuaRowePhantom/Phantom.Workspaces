using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;
using ProtocolReplayCursor = Phantom.Workspaces.Llm.Remote.ReplayCursor;
using System.Collections.Immutable;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Text.Json;
using System.Threading.Channels;

namespace Phantom.Workspaces.Services.AgentSessions;

internal sealed partial class RemoteAgentSessionLease : IAsyncDisposable
{
    private static readonly TimeSpan ReconnectGrace = TimeSpan.FromSeconds(5);
    private readonly object gate = new();
    private readonly OrderedAgentSessionPublications publications = new();
    private readonly ProjectionOwnershipAccounting mainDeliveryOwnership = new();
    internal ProjectionOwnershipSnapshot MainDeliveryOwnership => this.mainDeliveryOwnership.Snapshot;
    internal ProjectionOwnershipSnapshot PublicationOwnership => this.publications.Ownership;
    internal (long Records, long CostBytes) PublicationTransactionAllowance => this.publications.TransactionAllowance;
    private readonly Dictionary<AgentChatRunningItem, AgentChatMessageCollection> preparedRunning =
        new(ReferenceEqualityComparer.Instance);
    private readonly List<AgentChatHistoryItem> preparedHistory = [];
    private readonly Dictionary<int, RemoteHistoryPromotion> preparedHistoryPromotions = [];
    private readonly Dictionary<AgentChatRunningItem, Dictionary<MessageOccurrence, int>> promotionPositions =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, (AgentChatRunningItem Owner, MessageOccurrence Occurrence)> promotionsByPosition = [];
    internal long CapturedHistoryRows { get; private set; }
    internal long CapturedHistoryByteEstimate { get; private set; }
    internal long HistoryPositionVisits { get; private set; }
    internal long SnapshotHistoryPositionVisits { get; private set; }
    // Positions, not message references, own publication within one replacement generation.
    // Like preparedHistory, this state is only accessed by the ordered publication worker.
    private readonly HashSet<int> publishedHistoryPositions = [];
    private readonly Dictionary<int, AttachmentPublisher[]> readyHistoryPositions = [];
    private int historyPublicationFrontier;
    private readonly IDisposable? publicationCapacity;
    private readonly SemaphoreSlim transitionGate = new(1, 1);
    private readonly SemaphoreSlim initialDeliveryCapacity = new(1, 1);
    private readonly CancellationTokenSource commandAdmissionCancellation = new();
    private readonly Dictionary<string, AttachmentState> attachments = new(StringComparer.Ordinal);
    // An authorized subagent is owned by its parent runtime, not by its last transcript viewer.
    private readonly HashSet<RemoteAgentSessionLease> ownedChildRuntimes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, long> attachmentGenerations = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, CommandCacheEntry> commands = [];
    private readonly Dictionary<AgentChatRunningItem, string> runningItemIds =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<AgentChatRunningItem, List<AgentChatHistoryItem>> runningItemSnapshots =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ICollection<AgentChatHistoryItem>, AgentChatRunningItem> runningCollectionOwners =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<AgentChatHistoryItem, int> runningOccurrences =
        new(ReferenceEqualityComparer.Instance);
    internal long RunningMetadataVisits { get; private set; }
    internal ConcurrentQueue<RemoteSessionFaultRecord>? FaultObservations { get; set; }
    internal Action<bool>? BeforePublicationSerialization { get; set; }
    internal Action<bool>? BeforeSnapshotSerialization { get; set; }
    internal Func<Task>? BeforeSnapshotAdmissionAsync { get; set; }
    internal Action? AttachmentAdmissionBackpressureObserved { get; set; }
    internal Func<Task>? BeforeQueuePublicationAdmissionAsync { get; set; }
    internal Action? MainCompletionQueueAdmissionDeferred { get; set; }
    internal Func<CancellationToken, Task>? BeforeInteractionOutcomeAsync { get; set; }
    internal Action? SnapshotAdmissionDeferred { get; set; }
    internal Action<SnapshotReplayCut>? ReplayCutObserved { get; set; }

    internal sealed record SnapshotReplayCut(
        string AttachmentToken,
        ProtocolReplayCursor? Cursor,
        long Generation,
        RuntimeEpoch Epoch,
        long HighWaterMark,
        bool IsCovered,
        int ReplayCount);
    internal Func<Task, Task>? BeforeFencedOpenDrainAsync { get; set; }
    internal async Task DrainPublicationsAsync()
    {
        Task queues;
        lock (this.gate) queues = this.queuePublicationPump;
        await queues.ConfigureAwait(false);
        await this.publications.DrainAsync().ConfigureAwait(false);
    }
    internal (int Records, long Bytes) PendingPublications => this.publications.Pending;
    internal Task WrittenPublicationsReleased => this.publications.ReleasedAsync();
    private readonly List<AgentChatRunningItem> runningItemOrder = [];
    private readonly HashSet<AgentChatHistoryItem> runningHistoryItems =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<AgentChatHistoryItem, (int First, List<int>? Additional)> historyPositions =
        new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<IRunningSubAgent> subscribedSubagents =
        new(ReferenceEqualityComparer.Instance);
    private readonly List<IRunningSubAgent> rootSubagents = [];
    private readonly Dictionary<IRunningSubAgent, List<IRunningSubAgent>> subagentChildren =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IRunningSubAgent, (INotifyCollectionChanged? Collection,
        IAgentChatSubagentsSnapshotProvider? Provider,
        NotifyCollectionChangedEventHandler Handler)> childCollections =
        new(ReferenceEqualityComparer.Instance);
    private readonly TimeProvider timeProvider;
    private readonly AgentChatHistoryCollection? history;
    private readonly Func<bool, CancellationToken, ValueTask> persistRetentionAsync;
    private readonly Func<CancellationToken, ValueTask> persistTerminalAsync;
    private readonly Func<AgentSessionSnapshot> snapshotFactory;
    private readonly Func<Func<AgentSessionSnapshot>> snapshotCapture;
    private readonly AgentSessionOwnershipLease? ownershipLease;
    private readonly IAsyncDisposable? runtimeLifetime;
    private readonly Func<CancellationToken, Task>? terminateRuntimeAsync;
    private readonly AttachmentPublisherLifetimeHooks? publisherLifetimeHooks;
    private readonly IAgentChatRunningItemsSnapshotProvider? runningItemsSnapshotProvider;
    private HashSet<string> queueIds;
    private long queueRevision;
    private sealed class QueueNotification
    {
        internal QueueNotification(AgentInputQueuesSnapshot snapshot)
        {
            this.Snapshot = snapshot;
            ProjectionCompletion.ObserveFault(this.Admission.Task);
        }

        internal AgentInputQueuesSnapshot Snapshot { get; set; }
        internal TaskCompletionSource Admission { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private QueueNotification? selectedQueues;
    private QueueNotification? pendingQueues;
    private Exception? queuePublicationFailure;
    private Task queuePublicationPump = Task.CompletedTask;
    private bool queuePublicationActive;
    private Task? termination;
    private string terminalReason = "runtime-stopped";
    private bool fenced;
    private bool hasTerminated;
    private bool initializing = true;
    private bool initialChangesCaptured;
    private bool continueInBackground;
    private int owningParentCount;
    private int localViewerCount;
    internal event Action<int>? ViewerCountChanged;
    private HashSet<string>? pendingRestartViewers;
    private Action? resumeRestartDispatch;
    private ITimer? restartViewerGrace;
    private bool restartBarrierConfigured;
    private bool restartInProgress;
    internal bool HasDurableRestartAuthority { get; set; }
    internal bool CanRestartIndependently
    {
        get { lock (this.gate) return this.HasDurableRestartAuthority && this.owningParentCount == 0; }
    }

    internal string[] CaptureRemoteViewerTokens()
    {
        lock (this.gate)
            return this.attachments.Where(pair => !pair.Value.Disconnected).Select(pair => pair.Key).ToArray();
    }

    internal void ResumeAfterRestartViewersReady(IEnumerable<string> tokens, Action resume)
    {
        lock (this.gate)
        {
            if (this.restartBarrierConfigured)
                return;
            this.restartBarrierConfigured = true;
            this.pendingRestartViewers = tokens.ToHashSet(StringComparer.Ordinal);
            this.resumeRestartDispatch = resume;
            this.FinishRestartBarrierUnderLock();
            if (this.resumeRestartDispatch is not null)
                this.restartViewerGrace = this.timeProvider.CreateTimer(
                    _ =>
                    {
                        lock (this.gate)
                        {
                            this.pendingRestartViewers?.RemoveWhere(token =>
                                !this.attachments.TryGetValue(token, out var attachment) || attachment.Disconnected);
                            this.FinishRestartBarrierUnderLock();
                        }
                    }, null, ReconnectGrace, Timeout.InfiniteTimeSpan);
        }
    }

    internal void AcknowledgeRestartViewer(string token)
    {
        lock (this.gate)
        {
            this.pendingRestartViewers?.Remove(token);
            this.FinishRestartBarrierUnderLock();
        }
    }

    private void FinishRestartBarrierUnderLock()
    {
        if (this.resumeRestartDispatch is { } resume && this.pendingRestartViewers?.Count == 0)
        {
            this.resumeRestartDispatch = null;
            this.restartViewerGrace?.Dispose();
            this.restartViewerGrace = null;
            resume();
        }
    }
    private RuntimeEpoch? replacementEpoch;

    internal async ValueTask<IDisposable> EnterRestartTransitionAsync(CancellationToken cancellationToken)
    {
        await this.transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (this.gate)
        {
            if (this.fenced && !(this.hasTerminated && this.replacementEpoch is not null)
                || this.owningParentCount != 0)
            {
                this.transitionGate.Release();
                throw new InvalidOperationException("The owning runtime is stopping.");
            }
            this.restartInProgress = true;
        }
        return new RestartTransition(this);
    }

    private sealed class RestartTransition(RemoteAgentSessionLease owner) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) == 0)
            {
                lock (owner.gate)
                    owner.restartInProgress = false;
                owner.transitionGate.Release();
            }
        }
    }

    internal async ValueTask RetireForRestartAsync(RuntimeEpoch epoch)
    {
        lock (this.gate)
            this.replacementEpoch = epoch;
        await this.TerminateAsync("runtime-restarting", CancellationToken.None).ConfigureAwait(false);
    }

    internal async ValueTask RetireWithinRestartTransitionAsync(RuntimeEpoch epoch)
    {
        Task stopped;
        lock (this.gate)
        {
            this.replacementEpoch = epoch;
            stopped = this.BeginTerminationUnderLock("runtime-restarting");
        }
        await stopped.ConfigureAwait(false);
    }

    internal Action? RestartPresentationRetirementObserved { get; set; }

    internal Task RetirePresentationsForRestartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AttachmentState[] states;
        lock (this.gate)
        {
            this.fenced = true;
            this.publications.StopProducerWaiting();
            this.commandAdmissionCancellation.Cancel();
            states = this.attachments.Values.ToArray();
        }
        this.RestartPresentationRetirementObserved?.Invoke();
        if (this.Chat.GetService(typeof(IAgentChatPresentationSource)) is AgentChatPresentationSource source)
            source.RetainLocalReferencesForRuntimeRestart();
        // The committed restart must release external archive owners before stopping
        // the chat, whose source disposal joins those exact owners.
        return this.RetirePresentationsAsync(states);
    }

    internal bool IsRestartRetirement { get { lock (this.gate) return this.replacementEpoch is not null; } }

    internal async ValueTask PublishRestartStoppedAsync(SessionRestartStoppedEvent stopped, bool blockRuntime)
    {
        using var deadline = new CancellationTokenSource(ReconnectGrace, this.timeProvider);
        try
        {
            if (this.ownershipLease is not null)
            {
                var quiescing = this.ownershipLease.DisposeAsync().AsTask();
                _ = quiescing.ContinueWith(task => _ = task.Exception,
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                await quiescing.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            var captured = AgentChatPayloadCapture.Capture(stopped);
            Task<PublishedFrame>? publication = null;
            lock (this.gate)
            {
                var recipients = this.CapturePublishersUnderLock();
                // Fully retired viewers observe the persisted restart journal, not a disposed MAIN queue.
                if (recipients.Length != 0)
                    publication = this.EnqueueFrame(() => captured.Value, Guid.NewGuid(),
                        recipients, captured.Bytes, terminal: true);
            }
            if (publication is not null)
                await AwaitPublicationWritesAsync(publication).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            lock (this.gate)
                foreach (var attachment in this.attachments.Values)
                    attachment.Publisher.AbortUnderLock(new TimeoutException("Stopped-state delivery exceeded its owner deadline."));
        }
        finally
        {
            if (blockRuntime)
                lock (this.gate)
                {
                    this.fenced = true;
                    this.commandAdmissionCancellation.Cancel();
                }
        }
    }

    internal void PrepareRetirement(RuntimeEpoch epoch)
    {
        lock (this.gate)
            this.replacementEpoch = epoch;
    }

    internal void AddLocalViewer()
    {
        lock (this.gate)
        {
            if (this.fenced)
                throw new InvalidOperationException("The owning runtime is stopping.");
            this.localViewerCount++;
            this.ViewerCountChanged?.Invoke(this.ConnectedViewerCountUnderLock());
        }
    }

    internal async ValueTask ReleaseLocalViewerAsync()
    {
        await this.transitionGate.WaitAsync().ConfigureAwait(false);
        Task? shutdown = null;
        try
        {
            lock (this.gate)
            {
                this.localViewerCount--;
                this.ViewerCountChanged?.Invoke(this.ConnectedViewerCountUnderLock());
                if (!this.fenced && this.localViewerCount == 0
                    && this.attachments.Count == 0 && !this.continueInBackground && this.owningParentCount == 0)
                    shutdown = this.BeginTerminationUnderLock("runtime-stopped");
            }
        }
        finally { this.transitionGate.Release(); }
        if (shutdown is not null)
            await shutdown.ConfigureAwait(false);
    }

    internal RemoteAgentSessionLease(
        string sessionId,
        long ownershipGeneration,
        RuntimeEpoch epoch,
        IAgentChat chat,
        bool continueInBackground,
        Func<AgentSessionSnapshot> snapshotFactory,
        Func<bool, CancellationToken, ValueTask>? persistRetentionAsync = null,
        Func<CancellationToken, ValueTask>? persistTerminalAsync = null,
        TimeProvider? timeProvider = null,
        AgentSessionOwnershipLease? ownershipLease = null,
        IAsyncDisposable? runtimeLifetime = null,
        CurrentSessionContext? sessionContext = null,
        AttachmentPublisherLifetimeHooks? publisherLifetimeHooks = null,
        Func<CancellationToken, Task>? terminateRuntimeAsync = null,
        Func<Func<AgentSessionSnapshot>>? snapshotCapture = null)
    {
        this.SessionId = !string.IsNullOrWhiteSpace(sessionId) ? sessionId : throw new ArgumentException("Session id is required.", nameof(sessionId));
        this.OwnershipGeneration = ownershipGeneration >= 0 ? ownershipGeneration : throw new ArgumentOutOfRangeException(nameof(ownershipGeneration));
        this.Epoch = epoch;
        this.Chat = chat ?? throw new ArgumentNullException(nameof(chat));
        this.continueInBackground = continueInBackground;
        this.snapshotFactory = snapshotFactory ?? throw new ArgumentNullException(nameof(snapshotFactory));
        this.snapshotCapture = snapshotCapture ?? (() =>
        {
            var captured = this.snapshotFactory();
            return () => captured;
        });
        this.persistRetentionAsync = persistRetentionAsync ?? ((_, _) => ValueTask.CompletedTask);
        this.persistTerminalAsync = persistTerminalAsync ?? (_ => ValueTask.CompletedTask);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.ownershipLease = ownershipLease;
        this.runtimeLifetime = runtimeLifetime;
        this.terminateRuntimeAsync = terminateRuntimeAsync;
        this.publisherLifetimeHooks = publisherLifetimeHooks;
        this.runningItemsSnapshotProvider = chat as IAgentChatRunningItemsSnapshotProvider;
        this.SessionContext = sessionContext;
        this.history = this.Chat.History;
        try
        {
        if (this.history is IAgentChatHistoryProjectionSource projectionSource)
            this.publicationCapacity = projectionSource.RegisterProjectionCapacity(this.publications.CapacityAsync);
        this.Replay = new AgentSessionReplayBuffer(epoch, this.timeProvider);
        var initialQueueSnapshot = this.Chat.InputQueues.Snapshot;
        this.queueRevision = initialQueueSnapshot.Revision;
        var initialQueues = initialQueueSnapshot.Queues;
        this.queueIds = initialQueues.IsDefault
            ? []
            : initialQueues.Select(queue => queue.QueueId).ToHashSet(StringComparer.Ordinal);
        if (this.runningItemsSnapshotProvider is not null)
        {
            this.runningItemsSnapshotProvider.SubscribeAndCaptureRunningItems(
                this.OnRunningItemsChanged,
                this.OnRunningItemUpdated,
                snapshots =>
                {
                    lock (this.gate)
                    {
                        var owned = new Dictionary<AgentChatRunningItem, AgentChatMessageCollection>(
                            ReferenceEqualityComparer.Instance);
                        foreach (var snapshot in snapshots)
                        {
                            this.runningItemOrder.Add(snapshot.Item);
                            this.runningItemSnapshots.Add(snapshot.Item, snapshot.Items.ToList());
                            owned.Add(snapshot.Item, CapturePreparedRunning(snapshot.Item, snapshot.Items.Select(item =>
                                AgentChatPayloadCapture.CaptureMessage(item).Value).ToArray()));
                            snapshot.Item.OwnedItems.DeltasApplied += this.OnRunningDeltasApplied;
                            _ = this.GetOrCreateRunningItemIdUnderLock(snapshot.Item);
                            foreach (var historyItem in snapshot.Items) this.AddRunningOccurrence(historyItem);
                        }
                        this.ObservePublicationFailure(this.publications.Enqueue(() =>
                        {
                            foreach (var pair in owned) this.preparedRunning.Add(pair.Key, pair.Value);
                            return true;
                        }, terminal: true));
                    }
                });
        }
        else
        {
            ((INotifyCollectionChanged)this.Chat.RunningItems).CollectionChanged +=
                this.OnRunningItemsChanged;
            if (this.Chat.RunningItems.Count != 0)
            {
                ((INotifyCollectionChanged)this.Chat.RunningItems).CollectionChanged -=
                    this.OnRunningItemsChanged;
                throw new InvalidOperationException(
                    "Chats with active running items must provide synchronized snapshots.");
            }
        }
        this.history?.SubscribeAndCapture(this.OnHistoryChanged, baseline =>
        {
            lock (this.gate)
            {
                this.RebuildHistoryPositions(baseline);
                var owned = baseline.Select(item => AgentChatPayloadCapture.CaptureMessage(item).Value).ToArray();
                this.ObservePublicationFailure(this.publications.Enqueue(() =>
                {
                    this.preparedHistory.AddRange(owned);
                    // Pre-subscription history is caller-known baseline, not pending live output.
                    this.historyPublicationFrontier = this.preparedHistory.Count;
                    return true;
                }, terminal: true));
            }
        });
        this.Chat.InformationChanged += this.OnInformationChanged;
        this.Chat.UsageChanged += this.OnUsageChanged;
        this.SubscribeExecutionActivity();
        this.Chat.ToolsChanged += this.OnToolsChanged;
        this.Chat.InputQueues.Changed += this.OnQueuesChanged;
        if (this.Chat is IAgentChatSubagentsSnapshotProvider subagentProvider)
            subagentProvider.SubscribeAndCaptureSubagents(this.OnSubagentsChanged,
                children =>
                {
                    lock (this.gate)
                    {
                        this.rootSubagents.AddRange(children);
                        this.SyncSubagentSubscriptionsUnderLock();
                    }
                });
        else
        {
            ((INotifyCollectionChanged)this.Chat.SubAgents).CollectionChanged += this.OnSubagentsChanged;
            lock (this.gate)
            {
                this.rootSubagents.AddRange(this.Chat.SubAgents);
                this.SyncSubagentSubscriptionsUnderLock();
            }
        }
        ((INotifyCollectionChanged)this.Chat.Modals).CollectionChanged += this.OnModalsChanged;
        lock (this.gate)
        {
            this.initializing = false;
            if (this.initialChangesCaptured)
            {
                var prepare = this.CaptureSnapshotUnderLock();
                this.PublishPreparedFromOwner(() => new SessionSnapshotEvent { Snapshot = prepare() });
            }
        }
        }
        catch
        {
            AgentChatRunningItem[] initialItems;
            lock (this.gate)
            {
                this.fenced = true;
                initialItems = this.runningItemIds.Keys.ToArray();
            }
            this.publicationCapacity?.Dispose();
            if (this.history is not null)
                ((INotifyCollectionChanged)this.history).CollectionChanged -= this.OnHistoryChanged;
            if (this.runningItemsSnapshotProvider is not null)
                this.runningItemsSnapshotProvider.UnsubscribeRunningItems(this.OnRunningItemsChanged,
                    this.OnRunningItemUpdated, initialItems);
            else
                ((INotifyCollectionChanged)this.Chat.RunningItems).CollectionChanged -= this.OnRunningItemsChanged;
            foreach (var item in initialItems)
            {
                item.Items.CollectionChanged -= this.OnRunningItemUpdated;
                item.OwnedItems.DeltasApplied -= this.OnRunningDeltasApplied;
            }
            this.Chat.InformationChanged -= this.OnInformationChanged;
            this.Chat.UsageChanged -= this.OnUsageChanged;
            this.executionActivitySubscription?.Dispose();
            this.Chat.ToolsChanged -= this.OnToolsChanged;
            if (this.Chat.InputQueues is { } queues) queues.Changed -= this.OnQueuesChanged;
            if (this.Chat is IAgentChatSubagentsSnapshotProvider subagentProvider)
                subagentProvider.UnsubscribeSubagents(this.OnSubagentsChanged);
            else if (this.Chat.SubAgents is INotifyCollectionChanged subagents)
                subagents.CollectionChanged -= this.OnSubagentsChanged;
            foreach (var child in this.subscribedSubagents) child.CompletionStateChanged -= this.OnSubagentCompletionStateChanged;
            foreach (var (collection, provider, handler) in this.childCollections.Values)
            {
                if (provider is not null) provider.UnsubscribeSubagents(handler);
                else if (collection is not null) collection.CollectionChanged -= handler;
            }
            if (this.Chat.Modals is INotifyCollectionChanged modals) modals.CollectionChanged -= this.OnModalsChanged;
            _ = this.publications.CompleteAsync().ContinueWith(task => _ = task.Exception,
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }

    internal event EventHandler? Terminated;
    internal string SessionId { get; }
    internal long OwnershipGeneration { get; }
    internal RuntimeEpoch Epoch { get; }
    internal IAgentChat Chat { get; }
    internal CurrentSessionContext? SessionContext { get; }
    internal AgentSessionReplayBuffer Replay { get; }
    internal bool IsFenced { get { lock (this.gate) return this.fenced; } }
    internal CancellationToken CommandAdmissionCancellation => this.commandAdmissionCancellation.Token;
    internal AgentSessionInteractionStore Interactions { get; } = new();
    private long interactionExecutions;
    internal long InteractionExecutions => Interlocked.Read(ref this.interactionExecutions);
    internal void RecordInteractionExecution() => Interlocked.Increment(ref this.interactionExecutions);

    internal RemoteAgentAttachmentLease RequireInteractionAttachment(AgentSessionOpenRequest session,
        RuntimeEpoch epoch, IMessageChannel admittedChannel)
    {
        lock (this.gate)
        {
            if (this.fenced || epoch != this.Epoch ||
                !this.attachments.TryGetValue(session.AttachmentToken, out var state) ||
                !state.InteractionControl || state.Disconnected || state.InboundFenced ||
                state.AttachmentGenerationId != session.AttachmentGenerationId ||
                !string.Equals(state.OwningProfileEntityId, session.ExpectedOwningProfileEntityId,
                    StringComparison.OrdinalIgnoreCase) ||
                !ReferenceEquals(state.Channel.AdmissionIdentity, admittedChannel.AdmissionIdentity) ||
                state.Lease is not { } lease)
                throw new RemoteAgentProtocolException("Interaction does not own its actual admitted MAIN attachment.");
            return lease;
        }
    }
    internal bool HasTerminated { get { lock (this.gate) return this.hasTerminated; } }
    internal int ViewerCount
    {
        get
        {
            lock (this.gate)
                return this.ConnectedViewerCountUnderLock();
        }
    }
    internal bool ContinueInBackground { get { lock (this.gate) return this.continueInBackground; } }

    internal bool TryKeepChildAlive(RemoteAgentSessionLease child)
    {
        if (ReferenceEquals(this, child)) return false;
        lock (this.gate)
        {
            if (this.fenced) return false;
            if (this.ownedChildRuntimes.Contains(child)) return true;
            lock (child.gate)
            {
                if (child.fenced || child.restartInProgress || child.replacementEpoch is not null) return false;
                child.owningParentCount++;
                child.PublishRestartCapabilityChangedUnderLock();
            }
            this.ownedChildRuntimes.Add(child);
            return true;
        }
    }

    private async ValueTask ReleaseOwningParentAsync()
    {
        Task? stop = null;
        await this.transitionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (this.gate)
            {
                this.owningParentCount--;
                this.PublishRestartCapabilityChangedUnderLock();
                if (!this.fenced && this.owningParentCount == 0
                    && this.attachments.Count == 0 && this.localViewerCount == 0 && !this.continueInBackground)
                    stop = this.BeginTerminationUnderLock("runtime-stopped");
            }
        }
        finally
        {
            this.transitionGate.Release();
        }
        if (stop is not null) await stop.ConfigureAwait(false);
    }

    private void PublishRestartCapabilityChangedUnderLock()
    {
        this.PublishFromOwner(new SessionRestartCapabilityChangedEvent
        {
            CanRestartIndependently = this.CanRestartIndependently,
            DisabledReason = this.owningParentCount > 0
                ? "This child session shares its parent's lifecycle."
                : null,
        });
        TabCommands.AgentSessionTabCommandProvider.Instance.NotifyCommandsChanged();
    }

    private object CaptureSubagentStateUnderLock(IRunningSubAgent item) =>
        new
        {
            item.AgentId,
            AgentSessionId = item is SubAgent sub ? sub.SessionId.Value
                : item is AgentChat chat ? chat.AgentSessionId : string.Empty,
            item.DisplayName,
            item.Description,
            item.Name,
            CompletionState = AgentChatPayloadCapture.Capture(item.CompletionState).Value,
            item.LastUpdatedAt,
            SubAgents = this.subagentChildren.GetValueOrDefault(item)?.Select(this.CaptureSubagentStateUnderLock).ToArray()
                ?? [],
        };

    internal RemoteAgentAttachmentLease Attach(AttachRemoteAgentSessionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (this.gate)
        {
            var attachment = this.AttachUnderLock(request, staged: false);
            this.PublishRetentionChangedUnderLock(request.Channel);
            return attachment;
        }
    }

    private RemoteAgentAttachmentLease AttachUnderLock(
        AttachRemoteAgentSessionRequest request,
        bool staged)
    {
        if (this.fenced)
            throw new InvalidOperationException("The runtime is stopping.");

        if (this.attachments.TryGetValue(request.AttachmentToken, out var existing))
        {
            if (!existing.Disconnected)
                throw new InvalidOperationException("The attachment token is already connected.");
            if (request.AttachmentGenerationId != Guid.Empty &&
                request.AttachmentGenerationId == existing.AttachmentGenerationId)
                throw new RemoteAgentProtocolException("An attachment generation cannot be reused.");
            existing.GraceTimer?.Dispose();
            existing.Publisher.AbortUnderLock(
                new ObjectDisposedException(nameof(RemoteAgentAttachmentLease)));
            existing.Disconnected = false;
            existing.InboundFenced = false;
            existing.GraceTimer = null;
            existing.Generation++;
            existing.AttachmentGenerationId = request.AttachmentGenerationId;
            existing.OwningProfileEntityId = request.OwningProfileEntityId;
            this.attachmentGenerations[request.AttachmentToken] = existing.Generation;
            existing.ReceiveCancellation = new CancellationTokenSource();
            existing.ActivationStarted = !staged;
            existing.Publisher = this.CreatePublisher(
                request.AttachmentToken,
                existing.Generation,
                request.Channel,
                staged, request.MainAdmissionCredit ? request.AttachmentGenerationId : Guid.Empty);
            existing.InteractionControl = request.InteractionControl;
            if (existing.BodyOrigin is { Retirement: null } body)
                body.Binding = this.CreateToolBodyBinding(request.AttachmentToken, existing,
                    body.Origin, body.Scope, body.Binding.ReadOrigin.AllocationId);
            return existing.Lease = new RemoteAgentAttachmentLease(this, request.AttachmentToken, existing.Generation, request.Cursor);
        }

        var generation = this.attachmentGenerations.TryGetValue(
            request.AttachmentToken,
            out var previousGeneration)
                ? previousGeneration + 1
                : 1;
        this.attachmentGenerations[request.AttachmentToken] = generation;
        var publisher = this.CreatePublisher(
            request.AttachmentToken,
            generation,
            request.Channel,
            staged, request.MainAdmissionCredit ? request.AttachmentGenerationId : Guid.Empty);
        var state = new AttachmentState(publisher, generation)
        {
            ActivationStarted = !staged,
            AttachmentGenerationId = request.AttachmentGenerationId,
            OwningProfileEntityId = request.OwningProfileEntityId,
            InteractionControl = request.InteractionControl,
        };
        this.attachments.Add(request.AttachmentToken, state);
        return state.Lease = new RemoteAgentAttachmentLease(this, request.AttachmentToken, state.Generation, request.Cursor);
    }

    internal async ValueTask<AgentSessionSnapshot> CaptureSnapshotAsync()
    {
        Task<AgentSessionSnapshot>? preparation = null;
        while (preparation is null)
        {
            await this.publications.CapacityAsync().ConfigureAwait(false);
            lock (this.gate)
                this.publications.TryEnqueueReady(() => this.CaptureSnapshotUnderLock(includeHistory: false), out preparation);
        }
        return await preparation.ConfigureAwait(false);
    }

    internal async ValueTask<InitialAttachmentState> AttachAndCaptureInitialStateAsync(
        AttachRemoteAgentSessionRequest request,
        CancellationToken ct = default)
    {
        var reservedAdmission = request.MainAdmissionCredit;
        var ownsReservation = false;
        if (reservedAdmission)
        {
            await this.initialDeliveryCapacity.WaitAsync(ct).ConfigureAwait(false);
            ownsReservation = true;
        }
        try { await this.transitionGate.WaitAsync(ct).ConfigureAwait(false); }
        catch
        {
            if (ownsReservation) this.initialDeliveryCapacity.Release();
            throw;
        }
        RemoteAgentAttachmentLease? attachment = null;
        AgentChatPresentationSource.Subscription? candidatePresentation = null;
        AgentChatPresentationSource.Subscription? retiredPresentation = null;
        AgentToolBodyOrigin? candidateBodyOrigin = null;
        try
        {
            if (request.MainAdmissionCredit && request.BoundedHistory &&
                request.Channel is IMessageChannelRecoveryServer { SupportsRecoveryControl: true, RecoveryRegistry: not null } &&
                this.Chat.GetService(typeof(IAgentChatPresentationSource)) is AgentChatPresentationSource bodySource)
            {
                bool needsOrigin;
                lock (this.gate) needsOrigin = !this.attachments.TryGetValue(request.AttachmentToken, out var previous) ||
                    previous.BodyOrigin is null;
                if (needsOrigin)
                    candidateBodyOrigin = await bodySource.OpenToolBodyOriginAsync(ct).ConfigureAwait(false);
            }
            Task<InitialAttachmentState>? preparation = null;
            while (preparation is null)
            {
                if (!reservedAdmission)
                {
                    var capacity = this.publications.CapacityAsync();
                    if (!capacity.IsCompleted) this.AttachmentAdmissionBackpressureObserved?.Invoke();
                    await capacity.WaitAsync(ct).ConfigureAwait(false);
                }
                if (this.BeforeSnapshotAdmissionAsync is { } beforeAdmission)
                    await beforeAdmission().WaitAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                void CaptureAttachment(AgentChatPresentationSource.Subscription? presentation)
                {
                  lock (this.gate)
                  {
                    this.publications.TryEnqueueReady<InitialAttachmentState>(() =>
                    {
                        var reconnecting = this.attachments.TryGetValue(
                            request.AttachmentToken, out var existing) && existing.Disconnected;
                        var admittedAttachment = attachment = this.AttachUnderLock(request, staged: true);
                        var admittedState = this.attachments[request.AttachmentToken];
                        admittedState.BoundedHistory = presentation is not null;
                        if (presentation is not null && candidateBodyOrigin is { } bodyOrigin)
                        {
                            var registry = ((IMessageChannelRecoveryServer)request.Channel).RecoveryRegistry!;
                            this.RegisterToolBodyOriginUnderLock(request.AttachmentToken, admittedState,
                                bodyOrigin, registry.CreateScope());
                            candidateBodyOrigin = null;
                        }
                        var bodyOwners = this.runningItemOrder.ToArray();
                        var previousPresentation = admittedState.Presentation;
                        var displayGeneration = previousPresentation is not null || admittedState.DisplayRootReleased ||
                            admittedState.DisplayGeneration > 0 ? checked(admittedState.DisplayGeneration + 1) : 0;
                        var allocationId = displayGeneration == 0 ? Guid.Empty : Guid.NewGuid();
                        var binding = presentation is null ? null : new RemoteDisplayHistoryBinding(
                            request.AttachmentToken, presentation.Snapshot,
                            presentation.ActivePromotions(this.runningItemOrder)
                                .Select(row => new RemoteDisplayHistoryPromotion(row.Index, this.EncodeDisplayRow(row.Row)))
                                .ToArray(), displayGeneration, allocationId, presentation.ResumeThrough);
                        var admittedGeneration = this.attachments[request.AttachmentToken].Generation;
                        if (!reconnecting) this.PublishRetentionChangedUnderLock(request.Channel);
                        else this.ViewerCountChanged?.Invoke(this.ConnectedViewerCountUnderLock());
                        JsonElement[]? initialRunningMetadata = null;
                        var prepare = this.CaptureSnapshotUnderLock(() => initialRunningMetadata);
                        var recipients = this.CapturePublishersUnderLock(request.Channel);
                        var retention = new SessionRetentionChangedEvent
                        {
                            ContinueInBackground = this.continueInBackground,
                            ViewerCount = this.ConnectedViewerCountUnderLock(),
                        };
                        return () =>
                        {
                            ProtocolReplayCursor? replayResetCursor = null;
                            if (request.Cursor is { } cursor)
                            {
                                var replay = this.Replay.ReadAfter(cursor);
                                this.ReplayCutObserved?.Invoke(new SnapshotReplayCut(
                                    request.AttachmentToken, cursor, admittedGeneration, this.Epoch,
                                    this.Replay.HighWaterMark, replay.IsCovered, replay.Frames.Count));
                                // Replay alone cannot renew a retained display root's authenticated
                                // attachment authority. Its snapshot path reuses the actual cut below.
                                if (replay.IsCovered && replay.Frames.Count > 0 && previousPresentation is null)
                                {
                                    retiredPresentation = presentation;
                                    PublishedFrame? retained = reconnecting
                                        ? this.SerializeAndQueue(() => retention, Guid.NewGuid(), recipients) : null;
                                    // The replay cut precedes this globally sequenced publication.
                                    // Its excluded recipient owns the initial write, not a staged write.
                                    IReadOnlyList<AgentSessionServerFrame> frames = retained is { } retainedPublication
                                        ? [.. replay.Frames, retainedPublication.Frame] : replay.Frames;
                                    return this.PrepareInitialDelivery(admittedAttachment, admittedState,
                                        new InitialAttachmentState(admittedAttachment, frames, null)
                                    {
                                        Writes = retained?.Writes ?? [],
                                        Admissions = retained?.Admissions ?? [],
                                        Bytes = retained?.Bytes ?? 0,
                                    });
                                }
                                if (cursor.Epoch == this.Epoch
                                    && cursor.Sequence < this.Replay.HighWaterMark)
                                    replayResetCursor = cursor;
                            }
                            else
                                this.ReplayCutObserved?.Invoke(new SnapshotReplayCut(
                                    request.AttachmentToken, null, admittedGeneration, this.Epoch,
                                    this.Replay.HighWaterMark, false, 0));

                            // A general replay gap does not invalidate a still-owned immutable display cut.
                            // Any canonical mutation, even one restoring equal final contents, rejects reuse.
                            var retainPresentation = reconnecting && request.Cursor is { } displayCursor &&
                                displayCursor.Epoch == this.Epoch && previousPresentation is not null &&
                                presentation?.HasSameCanonicalCut(previousPresentation) == true;
                            var selectedPresentation = retainPresentation ? previousPresentation : presentation;
                            var selectedBinding = retainPresentation
                                ? binding! with
                                {
                                    Snapshot = previousPresentation!.Snapshot,
                                    DisplayGeneration = admittedState.DisplayGeneration,
                                    AllocationId = admittedState.DisplayAllocationId,
                                }
                                : binding;
                            var correlation = Guid.NewGuid();
                            RemoteToolBodyOriginBinding? privateSnapshotBody = null;
                            if (admittedState.BodyOrigin is { Retirement: null } bodyCut)
                            {
                                bodyCut.CaptureCut(bodyOwners.Select(owner =>
                                    (owner.PresentationOwnerId, this.preparedRunning[owner])).ToArray());
                                bodyCut.SnapshotCorrelation = correlation;
                                // The joining attachment owns this cut; other viewers receive a
                                // sequence checkpoint, not another attachment's snapshot or grant.
                                initialRunningMetadata = bodyCut.RunningMetadata;
                                privateSnapshotBody = bodyCut.Binding;
                            }
                            var snapshot = prepare();
                            lock (this.gate)
                            {
                                if (!retainPresentation)
                                {
                                    if (admittedState.Presentation is not null || admittedState.DisplayOpening is not null)
                                        _ = this.RetireDisplayRootUnderLock(admittedState);
                                    admittedState.Presentation = selectedPresentation;
                                    admittedState.DisplayGeneration = displayGeneration;
                                    admittedState.DisplayAllocationId = allocationId;
                                    admittedState.DisplayRootReleased = false;
                                    admittedState.RecoveryScope = selectedPresentation is null ? null
                                        : (admittedState.Channel as IMessageChannelRecoveryServer)?.RecoveryRegistry?.CreateScope();
                                }
                                if (selectedBinding is not null)
                                    selectedBinding = selectedBinding with
                                    {
                                        RecoveryScopeId = admittedState.RecoveryScope?.Id ?? Guid.Empty,
                                        RecoveryAuthority = this.CreateCanonicalRetirementAuthority(
                                            admittedState, request.AttachmentToken, selectedBinding.Snapshot.SnapshotId),
                                        QueryRecoveryAuthority = this.CreateCanonicalQueryAuthority(
                                            admittedState, request.AttachmentToken, selectedBinding.Snapshot.SnapshotId),
                                    };
                                if (selectedBinding is not null)
                                    selectedBinding = selectedBinding with { PrivateReads = selectedBinding.QueryRecoveryAuthority is not null };
                            }
                            retiredPresentation = retainPresentation ? presentation : previousPresentation;
                            var publication = this.SerializeAndQueue(
                                () => new SessionSnapshotEvent
                                {
                                    Snapshot = snapshot, DisplayHistory = selectedBinding, ToolBodies = privateSnapshotBody,
                                },
                                correlation, recipients, replayResetCursor);
                            return this.PrepareInitialDelivery(admittedAttachment, admittedState,
                                new InitialAttachmentState(admittedAttachment, [publication.Frame], snapshot)
                            {
                                Writes = publication.Writes,
                                Admissions = publication.Admissions,
                                Bytes = publication.Bytes,
                            });
                        };
                    }, out preparation, retainUntilWritten: static value => Task.WhenAll(value.Admissions),
                        outputBytes: static value => value.Bytes, terminal: true, reservedAdmission: reservedAdmission);
                  }
                }
                if (request.BoundedHistory &&
                    this.Chat.GetService(typeof(IAgentChatPresentationSource)) is AgentChatPresentationSource source)
                {
                    string? snapshotId = null;
                    candidatePresentation = await source.SubscribeAsync(
                        change => this.PublishDisplayChange(request.AttachmentToken, snapshotId!, change),
                        this.commandAdmissionCancellation.Token,
                        this.publications.CapacityAsync,
                        captured =>
                        {
                            snapshotId = captured.Snapshot.SnapshotId;
                            CaptureAttachment(captured);
                        }, captureCancellation: ct,
                        resumeSnapshot: request.CanonicalDisplayResume?.Snapshot).ConfigureAwait(false);
                    if (preparation is null)
                    {
                        await candidatePresentation.DisposeAsync().ConfigureAwait(false);
                        candidatePresentation = null;
                    }
                }
                else CaptureAttachment(null);
                if (preparation is null) this.SnapshotAdmissionDeferred?.Invoke();
            }
            // Cancellation cannot abort the delivery ledger while the ordered worker
            // still owns its preparation, or release a second reserved cut ahead of it.
            var initial = await preparation.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (this.gate)
                if (this.attachments.TryGetValue(request.AttachmentToken, out var state) &&
                    state.Presentation is { } presentation)
                    this.StartPresentationMonitor(request.AttachmentToken, presentation);
            if (retiredPresentation is not null) this.RetirePresentation(retiredPresentation);
            if (ownsReservation)
            {
                // One initial cut may cross ordinary pressure. Its actual admission/failure,
                // not snapshot preparation or local OPEN, releases the reserved slot.
                _ = Task.WhenAll(initial.Admissions).ContinueWith(completed =>
                {
                    _ = completed.Exception;
                    this.initialDeliveryCapacity.Release();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                ownsReservation = false;
            }
            return initial;
        }
        catch (Exception primary)
        {
            if (candidatePresentation is not null) this.RetirePresentation(candidatePresentation);
            Task bodyRetirement = Task.CompletedTask;
            lock (this.gate)
                if (attachment is not null && this.attachments.Remove(request.AttachmentToken, out var failed))
                {
                    bodyRetirement = this.RetireToolBodyOriginUnderLock(failed);
                    failed.Publisher.AbortUnderLock(new ObjectDisposedException(nameof(RemoteAgentAttachmentLease)));
                    failed.Released.TrySetResult();
                    this.PublishRetentionChangedUnderLock(failed.Channel);
                }
            try
            {
                await bodyRetirement.ConfigureAwait(false);
                if (candidateBodyOrigin is not null) await candidateBodyOrigin.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
            throw;
        }
        finally
        {
            if (ownsReservation) this.initialDeliveryCapacity.Release();
            this.transitionGate.Release();
        }
    }

    internal async ValueTask SetContinueInBackgroundAsync(bool value, CancellationToken ct = default)
    {
        var stop = false;
        await this.transitionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (this.gate)
            {
                if (this.fenced) throw new InvalidOperationException("The runtime is stopping.");
                if (this.continueInBackground == value) return;
            }

            await this.persistRetentionAsync(value, ct).ConfigureAwait(false);
            lock (this.gate)
            {
                if (this.fenced) throw new InvalidOperationException("The runtime is stopping.");
                this.continueInBackground = value;
                stop = !value && this.attachments.Count == 0 && this.localViewerCount == 0 && this.owningParentCount == 0;
            }
            await this.PublishRetentionChangedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            this.transitionGate.Release();
        }
        if (stop) await this.TryTerminateAsync(ct).ConfigureAwait(false);
    }

    private InitialAttachmentState PrepareInitialDelivery(RemoteAgentAttachmentLease attachment,
        AttachmentState state, InitialAttachmentState initial)
    {
        foreach (var frame in initial.Frames)
            state.BodyOrigin?.MarkPendingPublished(frame.Sequence, frame.Type == "session-snapshot");
        if (state.Publisher.Delivery is null && !state.InteractionControl) return initial;
        var frames = initial.Frames.Select(attachment.ProjectFrame).ToArray();
        if (state.BodyOrigin is { Retirement: null } body)
            frames[0] = frames[0] with { ToolBodyGrant = body.Binding };
        if (state.InteractionControl)
            frames[0] = frames[0] with
            {
                InteractionGrant = new(this.SessionId, state.OwningProfileEntityId, this.OwnershipGeneration,
                    attachment.AttachmentToken, state.AttachmentGenerationId, this.Epoch),
            };
        if (state.Publisher.Delivery is not { } delivery)
            return initial with
            {
                Frames = frames,
                Bytes = Math.Max(initial.Bytes, frames.Sum(frame => (long)System.Text.Encoding.UTF8.GetByteCount(
                    AgentSessionProtocolCodec.SerializeFrame(frame).GetRawText()))),
            };
        var cut = delivery.PrepareInitial(frames);
        state.BodyOrigin?.ObserveLiveBodyAdmission(cut.Frames, cut.Admission);
        var bytes = cut.Frames.Sum(frame => (long)System.Text.Encoding.UTF8.GetByteCount(
            AgentSessionProtocolCodec.SerializeFrame(frame).GetRawText()));
        return initial with
        {
            Frames = cut.Frames,
            Admissions = [.. initial.Admissions, cut.Admission],
            Bytes = Math.Max(initial.Bytes, bytes),
        };
    }

    internal AgentSessionMainDeliveryReceipt AcknowledgeMainDelivery(
        AgentSessionMainDeliveryAcknowledgement request, IMessageChannel admittedChannel)
    {
        lock (this.gate)
        {
            if (request.Epoch != this.Epoch ||
                !this.attachments.TryGetValue(request.Session.AttachmentToken, out var state) ||
                state.Disconnected || state.InboundFenced ||
                state.AttachmentGenerationId != request.Session.AttachmentGenerationId ||
                !string.Equals(state.OwningProfileEntityId, request.Session.ExpectedOwningProfileEntityId,
                    StringComparison.OrdinalIgnoreCase) ||
                !ReferenceEquals(state.Channel.AdmissionIdentity, admittedChannel.AdmissionIdentity) ||
                state.Publisher.Delivery is not { } delivery)
                throw new RemoteAgentProtocolException("MAIN admission credit does not own its admitted attachment.");
            return delivery.Acknowledge(request.Nonce, request.Through);
        }
    }

    internal void InitialWritesCompleted(string token, long generation)
    {
        lock (this.gate)
            if (this.attachments.TryGetValue(token, out var state) && state.Generation == generation)
                state.Publisher.Delivery?.InitialWritesCompleted();
    }

    internal async ValueTask PublishAsync(
        AgentSessionServerEvent value, Guid correlationId = default, CancellationToken ct = default)
    {
        var captured = AgentChatPayloadCapture.Capture(value);
        await this.publications.CapacityAsync().WaitAsync(ct).ConfigureAwait(false);
        Task<PublishedFrame> publication;
        lock (this.gate)
        {
            if (this.fenced) return;
            var recipients = this.CapturePublishersUnderLock();
            publication = this.EnqueueFrameAsync(() => captured.Value,
                correlationId == default ? Guid.NewGuid() : correlationId, recipients, captured.Bytes);
        }
        var published = await publication.WaitAsync(ct).ConfigureAwait(false);
        await Task.WhenAll(published.Writes).WaitAsync(ct).ConfigureAwait(false);
    }

    internal async ValueTask<AgentSessionServerEvent> ExecuteCommandOnceAsync(
        AgentSessionCommand command,
        Func<CancellationToken, Task<AgentSessionServerEvent>> executeAsync,
        CancellationToken ct,
        string? interactionFingerprint = null)
    {
        // Correlation ids identify one request/response exchange, not the logical
        // mutation. A retry keeps its command id but necessarily gets a new
        // correlation id, so exclude that transport detail from deduplication.
        var payload = AgentSessionProtocolCodec.SerializeCommand(
            command with { CorrelationId = new Guid("00000000-0000-0000-0000-000000000001") }).GetRawText();
        Task<AgentSessionServerEvent> task;
        lock (this.gate)
        {
            if (this.fenced) throw new InvalidOperationException("The runtime is stopping.");
            if (this.commands.TryGetValue(command.CommandId, out var cached))
            {
                if (!string.Equals(cached.Payload, payload, StringComparison.Ordinal) ||
                    interactionFingerprint is not null && cached.InteractionFingerprint != interactionFingerprint)
                    return new OperationErrorEvent
                    {
                        Error = new RemoteAgentOperationError
                        {
                            Code = "conflict",
                            Operation = command.Type,
                            IsRetryable = false,
                            Message = "The command id was already used for a different command.",
                            CorrelationId = command.CorrelationId,
                        },
                    };
                task = cached.Result;
            }
            else
            {
                task = executeAsync(ct);
                this.commands.Add(command.CommandId, new CommandCacheEntry(payload, task, interactionFingerprint));
            }
        }
        var result = await task.WaitAsync(ct).ConfigureAwait(false);
        return result is OperationErrorEvent error
            ? error with { Error = error.Error with { CorrelationId = command.CorrelationId } }
            : result;
    }

    internal Task<AgentSessionServerEvent>? FindInteractionCommandOutcome(
        AgentSessionInteractionRequest request, AgentSessionCommand command)
    {
        var fingerprint = AgentSessionInteractionControl.Fingerprint(request.Session, command);
        var payload = AgentSessionProtocolCodec.SerializeCommand(
            command with { CorrelationId = new Guid("00000000-0000-0000-0000-000000000001") }).GetRawText();
        lock (this.gate)
        {
            if (this.fenced || command.RuntimeEpoch != this.Epoch)
                throw new RemoteAgentProtocolException("The original interaction runtime cannot be proven.");
            if (!this.commands.TryGetValue(command.CommandId, out var cached)) return null;
            if (cached.InteractionFingerprint != fingerprint ||
                !string.Equals(cached.Payload, payload, StringComparison.Ordinal))
                throw new RemoteAgentProtocolException("The original interaction command outcome cannot be proven.");
            return cached.Result;
        }
    }

    internal async ValueTask<bool> TryTerminateAsync(CancellationToken ct = default)
        => await this.TerminateAsync("runtime-stopped", ct).ConfigureAwait(false);

    internal async ValueTask ReportFatalFailureAsync(CancellationToken ct = default)
        => await this.TerminateAsync("runtime-failed", ct).ConfigureAwait(false);

    private async ValueTask<bool> TerminateAsync(
        string reason, CancellationToken ct, CancellationToken cleanupCancellation = default)
    {
        await this.transitionGate.WaitAsync(ct).ConfigureAwait(false);
        Task task;
        try
        {
            lock (this.gate)
                task = this.BeginTerminationUnderLock(reason, cleanupCancellation);
        }
        finally
        {
            this.transitionGate.Release();
        }
        await task.WaitAsync(ct).ConfigureAwait(false);
        return true;
    }

    internal ValueTask MarkTransportLostAsync(string token, long generation)
    {
        lock (this.gate)
        {
            if (this.fenced
                || !this.attachments.TryGetValue(token, out var state)
                || state.Generation != generation
                || state.Disconnected)
                return ValueTask.CompletedTask;
            this.MarkDisconnectedUnderLock(token, state, fenceInbound: false);
        }
        return ValueTask.CompletedTask;
    }

    internal async ValueTask ReleaseAsync(string token, long generation)
    {
        await this.ReleaseCoreAsync(token, generation).ConfigureAwait(false);
    }

    internal async ValueTask AbortOpenAsync(string token, long generation, Exception? error = null)
    {
        await this.ReleaseCoreAsync(token, generation, abortOpen: true, abortError: error).ConfigureAwait(false);
    }

    internal ValueTask<bool> TryReleaseIdleAsync(string token, long generation, AgentSessionCommand command)
        => this.ReleaseCoreAsync(token, generation, command);

    private async ValueTask<bool> ReleaseCoreAsync(
        string token, long generation, AgentSessionCommand? idleCommand = null,
        bool abortOpen = false, Exception? abortError = null)
    {
        Task? terminationTask = null;
        Task? publisherTask = null;
        Task? displayRetirement = null;
        CancellationTokenSource? receiveCancellation = null;
        var changed = false;
        await this.transitionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (this.gate)
            {
                if (!this.attachments.TryGetValue(token, out var state) || state.Generation != generation)
                    return false;
                // Once activated, an open rejected by fencing must leave the required
                // terminal write and publisher cleanup with their runtime owner.
                if (abortOpen && state.TerminalDrainOwned && state.ActivationStarted)
                    return true;
                if (idleCommand is not null)
                {
                    if (this.fenced || idleCommand.RuntimeEpoch != this.Epoch
                        || this.Chat is not AgentChat local
                        || !local.TryCommitIdleViewerRelease(
                            idleCommand is not DetachIfIdleCommand { KeepAttached: true }
                                && this.attachments.Count == 1 && this.localViewerCount == 0 && !this.continueInBackground && this.owningParentCount == 0,
                            CommitRelease))
                        return false;
                }
                else
                    CommitRelease();

                void CommitRelease()
                {
                    Task<PublishedFrame>? completion = null;
                    if (idleCommand is not null)
                    {
                        var publisher = state.Publisher;
                        completion = this.EnqueueFrame(
                            () => new CommandCompletedEvent
                        {
                            CommandId = idleCommand.CommandId,
                            Result = JsonSerializer.SerializeToElement(true),
                        }, idleCommand.CorrelationId, [publisher], terminal: true);
                        if (idleCommand is DetachIfIdleCommand { KeepAttached: true })
                        {
                            publisherTask = AwaitPublicationWritesAsync(completion);
                            return;
                        }
                    }
                    this.attachments.Remove(token);
                    displayRetirement = Task.WhenAll(this.RetireDisplayRootUnderLock(state),
                        this.RetireToolBodyOriginUnderLock(state));
                    this.pendingRestartViewers?.Remove(token);
                    this.FinishRestartBarrierUnderLock();
                    state.GraceTimer?.Dispose();
                    receiveCancellation = state.ReceiveCancellation;
                    publisherTask = idleCommand is not null
                        ? this.CompletePublisherAfterAsync(completion!, state.Publisher)
                        : state.Publisher.AbortUnderLock(
                            abortError ?? new ObjectDisposedException(nameof(RemoteAgentAttachmentLease)));
                    state.Released.TrySetResult();
                    changed = true;
                    if (!this.fenced && this.attachments.Count == 0 && this.localViewerCount == 0 && !this.continueInBackground
                        && this.owningParentCount == 0)
                        terminationTask = this.BeginTerminationUnderLock("runtime-stopped");
                }
            }
        }
        finally
        {
            this.transitionGate.Release();
        }
        receiveCancellation?.Cancel();
        if (displayRetirement is not null) await displayRetirement.ConfigureAwait(false);
        if (publisherTask is not null)
            await publisherTask.ConfigureAwait(false);
        if (terminationTask is not null)
            await terminationTask.ConfigureAwait(false);
        else if (changed)
            await this.PublishRetentionChangedAsync().ConfigureAwait(false);
        return true;
    }

    internal IMessageChannel? GetConnectedChannel(string token, long generation)
    {
        lock (this.gate)
            return this.attachments.TryGetValue(token, out var state)
                && state.Generation == generation
                && !state.Disconnected
                    ? state.Channel
                    : null;
    }

    internal CancellationToken GetReceiveCancellationToken(string token, long generation)
    {
        lock (this.gate)
            return this.attachments.TryGetValue(token, out var state)
                && state.Generation == generation
                && !state.InboundFenced
                    ? state.ReceiveCancellation.Token
                    : new CancellationToken(canceled: true);
    }

    internal void EnsureConnected(string token, long generation)
    {
        lock (this.gate)
        {
            if (this.fenced
                || !this.attachments.TryGetValue(token, out var state)
                || state.Generation != generation
                || state.InboundFenced)
                throw new ObjectDisposedException(nameof(RemoteAgentAttachmentLease));
        }
    }

    internal async ValueTask<bool> ActivateAttachmentAsync(
        string token,
        long generation,
        CancellationToken ct)
    {
        Task activation;
        AttachmentState activatedState;
        AttachmentPublisher publisher;
        lock (this.gate)
        {
            if (!this.attachments.TryGetValue(token, out var state)
                || state.Generation != generation
                || state.Disconnected)
                throw new ObjectDisposedException(nameof(RemoteAgentAttachmentLease));
            activatedState = state;
            publisher = state.Publisher;
            state.ActivationStarted = true;
            activation = publisher.ActivateUnderLock();
        }
        await activation.WaitAsync(ct).ConfigureAwait(false);
        Task drain;
        lock (this.gate)
        {
            if (!activatedState.TerminalDrainOwned || activatedState.Generation != generation
                || !ReferenceEquals(activatedState.Publisher, publisher))
                return this.attachments.TryGetValue(token, out var state)
                    && ReferenceEquals(state, activatedState)
                    && state.Generation == generation
                    && !state.Disconnected
                    && !this.fenced;
            drain = this.termination
                ?? throw new InvalidOperationException("The terminal drain has no runtime owner.");
        }
        if (this.BeforeFencedOpenDrainAsync is { } checkpoint)
            await checkpoint(drain).ConfigureAwait(false);
        // Activation starts the staged pump before this wait. Caller cancellation
        // ends only this open; AbortOpenAsync cannot cancel the owned shared drain.
        await drain.WaitAsync(ct).ConfigureAwait(false);
        return false;
    }

    internal Task GetReleaseTask(string token, long generation)
    {
        lock (this.gate)
            return this.attachments.TryGetValue(token, out var state)
                && state.Generation == generation
                    ? state.Released.Task
                    : Task.CompletedTask;
    }

    internal async ValueTask PublishToAttachmentAsync(
        string token,
        long generation,
        AgentSessionServerEvent value,
        Guid correlationId,
        CancellationToken ct)
    {
        var captured = AgentChatPayloadCapture.Capture(value);
        await this.publications.CapacityAsync().WaitAsync(ct).ConfigureAwait(false);
        Task<PublishedFrame> publication;
        lock (this.gate)
        {
            if (!this.attachments.TryGetValue(token, out var state)
                || state.Generation != generation
                || state.Disconnected)
                throw new ObjectDisposedException(nameof(RemoteAgentAttachmentLease));
            var recipients = this.CapturePublishersUnderLock();
            publication = this.fenced
                ? this.EnqueueFrame(() => captured.Value, correlationId, recipients, captured.Bytes, terminal: true)
                : this.EnqueueFrameAsync(() => captured.Value, correlationId, recipients, captured.Bytes);
        }
        var published = await publication.WaitAsync(ct).ConfigureAwait(false);
        await Task.WhenAll(published.Writes).WaitAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await this.TryTerminateAsync().ConfigureAwait(false);

    internal async ValueTask DisposeForRestartCleanupAsync(CancellationToken cancellationToken)
        => await this.TerminateAsync("runtime-stopped", cancellationToken, cancellationToken).ConfigureAwait(false);

    private Task BeginTerminationUnderLock(string reason, CancellationToken cleanupCancellation = default)
    {
        if (this.termination is not null)
            return this.termination;
        this.fenced = true;
        this.publications.StopProducerWaiting();
        this.commandAdmissionCancellation.Cancel();
        this.terminalReason = reason;
        return this.termination = this.TerminateCoreAsync(cleanupCancellation);
    }

    private async Task ExpireDisconnectedAsync(string token, long generation)
    {
        lock (this.gate)
        {
            if (!this.attachments.TryGetValue(token, out var state)
                || state.Generation != generation
                || !state.Disconnected)
                return;
        }
        await this.ReleaseAsync(token, generation).ConfigureAwait(false);
    }

    private void PublishRetentionChangedUnderLock(
        IMessageChannel? excludedChannel,
        bool committedDisconnect = false)
    {
        var viewers = this.ConnectedViewerCountUnderLock();
        var recipients = this.attachments.Values.Where(
            value => !value.Disconnected
                && (excludedChannel is null
                    || !ReferenceEquals(value.Channel, excludedChannel))).ToArray();
        if (recipients.Length != 0)
        {
            var value = new SessionRetentionChangedEvent
            {
                ContinueInBackground = this.continueInBackground,
                ViewerCount = viewers,
            };
            var publishers = recipients.Select(state => state.Publisher).ToArray();
            // A committed disconnect must retain its ordered lifecycle notification even
            // when the failed writer still owns an exhausted producer budget.
            this.ObservePublicationFailure(this.EnqueueFrame(
                () => value, Guid.NewGuid(), publishers, terminal: committedDisconnect));
        }
        this.ViewerCountChanged?.Invoke(viewers);
    }

    private async Task PublishRetentionChangedAsync(CancellationToken ct = default)
    {
        bool background;
        int viewers;
        lock (this.gate)
        {
            if (this.fenced) return;
            background = this.continueInBackground;
            viewers = this.ConnectedViewerCountUnderLock();
            this.ViewerCountChanged?.Invoke(viewers);
        }
        await this.PublishAsync(new SessionRetentionChangedEvent
        {
            ContinueInBackground = background,
            ViewerCount = viewers,
        }, ct: ct).ConfigureAwait(false);
    }

    private async Task RetirePresentationsAsync(AttachmentState[] states)
    {
        foreach (var state in states)
        {
            state.GraceTimer?.Dispose();
            lock (this.gate)
            {
                _ = this.RetireDisplayRootUnderLock(state);
                _ = this.RetireToolBodyOriginUnderLock(state);
            }
        }
        Task[] retiring;
        lock (this.gate)
            retiring = this.presentationRetirements.Concat(this.presentationObservers).ToArray();
        var drain = Task.WhenAll(retiring);
        try { await drain.ConfigureAwait(false); }
        catch when (drain.Exception is { InnerExceptions.Count: > 1 }) { throw drain.Exception; }
    }

    private async Task TerminateCoreAsync(CancellationToken cleanupCancellation)
    {
        this.restartViewerGrace?.Dispose();
        var failures = new List<Exception>();
        AttachmentState[] states;
        lock (this.gate)
        {
            states = this.attachments.Values.ToArray();
            foreach (var state in states) state.TerminalDrainOwned = true;
        }
        try { await this.RetirePresentationsAsync(states).ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }

        if (this.ownershipLease is not null)
        {
            try { await this.ownershipLease.QuiesceAsync().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
        }
        try
        {
            if (this.Chat.IsBusy)
                await this.Chat.InterruptAsync().ConfigureAwait(false);
        }
        catch (Exception error) { failures.Add(error); }
        this.Chat.InformationChanged -= this.OnInformationChanged;
        this.Chat.UsageChanged -= this.OnUsageChanged;
        this.executionActivitySubscription?.Dispose();
        this.Chat.ToolsChanged -= this.OnToolsChanged;
        if (this.history is not null)
            ((INotifyCollectionChanged)this.history).CollectionChanged -= this.OnHistoryChanged;
        this.Chat.InputQueues.Changed -= this.OnQueuesChanged;
        try { await this.Interactions.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        try { await this.queuePublicationPump.ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        AgentChatRunningItem[] subscribedItems;
        lock (this.gate)
            subscribedItems = this.runningItemIds.Keys.ToArray();
        if (this.runningItemsSnapshotProvider is not null)
        {
            this.runningItemsSnapshotProvider.UnsubscribeRunningItems(
                this.OnRunningItemsChanged,
                this.OnRunningItemUpdated,
                subscribedItems);
        }
        else
        {
            ((INotifyCollectionChanged)this.Chat.RunningItems).CollectionChanged -=
                this.OnRunningItemsChanged;
            foreach (var item in subscribedItems)
                item.Items.CollectionChanged -= this.OnRunningItemUpdated;
        }
        foreach (var item in subscribedItems)
            item.OwnedItems.DeltasApplied -= this.OnRunningDeltasApplied;
        lock (this.gate)
        {
            this.runningItemIds.Clear();
            this.runningItemSnapshots.Clear();
            this.runningCollectionOwners.Clear();
            this.runningOccurrences.Clear();
            this.runningItemOrder.Clear();
            this.runningHistoryItems.Clear();
            this.historyPositions.Clear();
        }
        if (this.Chat is IAgentChatSubagentsSnapshotProvider subagentProvider)
            subagentProvider.UnsubscribeSubagents(this.OnSubagentsChanged);
        else
            ((INotifyCollectionChanged)this.Chat.SubAgents).CollectionChanged -= this.OnSubagentsChanged;
        lock (this.gate)
        {
            foreach (var child in this.subscribedSubagents)
                child.CompletionStateChanged -= this.OnSubagentCompletionStateChanged;
            this.subscribedSubagents.Clear();
            foreach (var (collection, provider, handler) in this.childCollections.Values)
            {
                if (provider is not null) provider.UnsubscribeSubagents(handler);
                else if (collection is not null) collection.CollectionChanged -= handler;
            }
            this.childCollections.Clear();
            this.subagentChildren.Clear();
            this.rootSubagents.Clear();
        }
        ((INotifyCollectionChanged)this.Chat.Modals).CollectionChanged -= this.OnModalsChanged;
        this.publicationCapacity?.Dispose();
        try { await this.publications.DrainAsync().ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        try
        {
            if (this.replacementEpoch is not null)
            {
                // The exact factory entry has already been fully stopped and replaced.
            }
            else if (this.terminateRuntimeAsync is not null)
                await this.terminateRuntimeAsync(cleanupCancellation).ConfigureAwait(false);
            else if (this.Chat is AgentChat local)
                await local.TerminateAsync().ConfigureAwait(false);
        }
        catch (Exception error) { failures.Add(error); }
        try
        {
            if (this.runtimeLifetime is not null)
                await this.runtimeLifetime.DisposeAsync().ConfigureAwait(false);
            else
                await this.Chat.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) { failures.Add(error); }

        RemoteAgentSessionLease[] ownedChildren;
        lock (this.gate)
        {
            ownedChildren = this.ownedChildRuntimes.ToArray();
            this.ownedChildRuntimes.Clear();
        }
        foreach (var child in ownedChildren)
        {
            try { await child.ReleaseOwningParentAsync().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
        }

        Exception? terminalFailure = failures.Count == 0 ? null
            : new AggregateException("Runtime cleanup failed.", failures);
        try
        {
            if (terminalFailure is null && this.replacementEpoch is null)
                await this.persistTerminalAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            terminalFailure = error;
            failures.Add(error);
        }

        if (this.ownershipLease is not null && terminalFailure is null && this.replacementEpoch is null)
        {
            try { await this.ownershipLease.ReleaseAsync().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
        }
        if (this.ownershipLease is not null)
        {
            try { await this.ownershipLease.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
        }

        using var drainDeadline = this.replacementEpoch is not null
            ? new CancellationTokenSource(ReconnectGrace, this.timeProvider)
            : null;
        Task[] terminalAdmissions = [];
        if (terminalFailure is null)
        {
            Task<PublishedFrame> terminal;
            lock (this.gate)
            {
                var replacement = this.replacementEpoch;
                var reason = this.terminalReason;
                var recipients = this.CapturePublishersUnderLock();
                terminal = this.EnqueueFrame(
                    () => replacement is { } epoch
                    ? new SessionRestartingEvent { ReplacementRuntimeEpoch = epoch }
                    : new SessionTerminalEvent
                    {
                        Reason = reason,
                        CompletionState = System.Text.Json.JsonSerializer.SerializeToElement(new
                        {
                            stopped = true,
                            failed = reason == "runtime-failed",
                        }),
                    }, Guid.NewGuid(), recipients, terminal: true);
            }
            terminalAdmissions = (await terminal.ConfigureAwait(false)).Admissions;
        }
        try { await this.publications.CompleteAsync().ConfigureAwait(false); }
        catch (Exception error)
        {
            if (!failures.Contains(error, ReferenceEqualityComparer.Instance)) failures.Add(error);
        }
        this.preparedHistory.Clear();
        this.preparedHistoryPromotions.Clear();
        this.preparedRunning.Clear();
        lock (this.gate) { this.promotionPositions.Clear(); this.promotionsByPosition.Clear(); }
        foreach (var admission in terminalAdmissions)
        {
            try { await admission.WaitAsync(drainDeadline?.Token ?? CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error)
            {
                if (this.replacementEpoch is null)
                    failures.Add(error);
                else
                {
                    lock (this.gate)
                        foreach (var state in states)
                            state.Publisher.AbortUnderLock(error);
                    break;
                }
            }
        }

        Task[] publisherTasks;
        lock (this.gate)
            publisherTasks = states.Select(state => terminalFailure is null
                    ? state.Publisher.CompleteUnderLock()
                    : state.Publisher.AbortUnderLock(
                        new InvalidOperationException("Runtime termination failed.", terminalFailure)))
                .ToArray();
        foreach (var publisherTask in publisherTasks)
        {
            try { await publisherTask.WaitAsync(drainDeadline?.Token ?? CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error)
            {
                if (this.replacementEpoch is null)
                    failures.Add(error);
            }
        }
        try { await this.publications.ReleasedAsync().ConfigureAwait(false); }
        catch (Exception error)
        {
            if (!failures.Contains(error, ReferenceEqualityComparer.Instance)) failures.Add(error);
        }
        foreach (var state in states)
        {
            try
            {
                await state.Channel.DisposeAsync().AsTask()
                    .WaitAsync(drainDeadline?.Token ?? CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (this.replacementEpoch is null)
                    failures.Add(error);
            }
        }
        lock (this.gate)
        {
            foreach (var state in this.attachments.Values)
                state.Released.TrySetResult();
            this.attachments.Clear();
            this.hasTerminated = terminalFailure is null;
        }
        if (terminalFailure is null && this.Terminated is { } terminated)
        {
            foreach (EventHandler handler in terminated.GetInvocationList())
            {
                try { handler(this, EventArgs.Empty); }
                catch (Exception error) { failures.Add(error); }
            }
        }
        if (failures.Count != 0)
            throw new AggregateException("Remote agent session shutdown failed.", failures);
    }

    private int ConnectedViewerCountUnderLock()
        => this.localViewerCount + this.attachments.Values.Count(state => !state.Disconnected);

    private AttachmentPublisher CreatePublisher(
        string token,
        long generation,
        IMessageChannel channel,
        bool staged, Guid deliveryGeneration = default)
        => new(
            channel,
            staged,
            (publisher, error, frame, receipt, cancellation) =>
                this.OnPublisherFault(token, generation, publisher, error, frame, receipt, cancellation),
            this.publisherLifetimeHooks, deliveryGeneration, this.mainDeliveryOwnership, this.gate);

    private void OnPublisherFault(
        string token,
        long generation,
        AttachmentPublisher publisher,
        Exception error,
        JsonElement frame,
        Task? receipt,
        CancellationToken cancellation)
    {
        this.FaultObservations?.Enqueue(new(
            "lease-publisher", error, publisher, cancellation, cancellation.IsCancellationRequested,
            Receipt: publisher.Completion, PublicationReceipt: receipt, Channel: publisher.Channel,
            Epoch: this.Epoch, SessionId: this.SessionId, OwnershipGeneration: this.OwnershipGeneration, AttachmentToken: token,
            AttachmentGeneration: generation, Raw: frame, ReceiptStatus: publisher.Completion.Status));
        CancellationTokenSource? receiveCancellation = null;
        try
        {
            lock (this.gate)
            {
                if (this.fenced
                    || !this.attachments.TryGetValue(token, out var state)
                    || state.Generation != generation
                    || state.Disconnected
                    || !ReferenceEquals(state.Publisher, publisher))
                    return;
                receiveCancellation = state.ReceiveCancellation;
                this.MarkDisconnectedUnderLock(
                    token,
                    state,
                    abortPublisher: false,
                    fenceInbound: true);
            }
        }
        finally { receiveCancellation?.Cancel(); }
    }

    private CancellationTokenSource? MarkDisconnectedUnderLock(
        string token,
        AttachmentState state,
        bool abortPublisher = true,
        bool fenceInbound = true)
    {
        state.Disconnected = true;
        state.InboundFenced = fenceInbound;
        if (abortPublisher)
        {
            state.Publisher.AbortUnderLock(
                new ObjectDisposedException(nameof(RemoteAgentAttachmentLease)));
        }
        var generation = state.Generation;
        state.GraceTimer = this.timeProvider.CreateTimer(
            _ => ObserveBackgroundFault(this.ExpireDisconnectedAsync(token, generation)),
            null,
            ReconnectGrace,
            Timeout.InfiniteTimeSpan);
        this.PublishRetentionChangedUnderLock(state.Channel, committedDisconnect: true);
        return fenceInbound ? state.ReceiveCancellation : null;
    }

    private static void ObserveBackgroundFault(Task task)
        => _ = task.ContinueWith(
            completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private sealed class AttachmentState(
        AttachmentPublisher publisher,
        long generation)
    {
        internal string OwningProfileEntityId { get; set; } = "";
        internal Guid AttachmentGenerationId { get; set; }
        internal bool InteractionControl { get; set; }
        internal RemoteAgentAttachmentLease? Lease { get; set; }
        internal HashSet<Guid> CanonicalControlOperations { get; } = [];
        internal bool BoundedHistory { get; set; }
        internal ToolBodyOriginRegistration? BodyOrigin { get; set; }
        internal AgentChatPresentationSource.Subscription? Presentation { get; set; }
        internal long DisplayGeneration { get; set; }
        internal Guid DisplayAllocationId { get; set; }
        internal MessageChannelRecoveryScope? RecoveryScope { get; set; }
        internal bool DisplayRootReleased { get; set; }
        internal DisplayRootOpening? DisplayOpening { get; set; }
        internal Dictionary<(long Generation, Guid Allocation), Task> DisplayRetirements { get; } = [];
        internal IMessageChannel Channel => this.Publisher.Channel;
        internal AttachmentPublisher Publisher { get; set; } = publisher;
        internal CancellationTokenSource ReceiveCancellation { get; set; } = new();
        internal bool Disconnected { get; set; }
        internal bool InboundFenced { get; set; }
        internal bool ActivationStarted { get; set; }
        internal bool TerminalDrainOwned { get; set; }
        internal ITimer? GraceTimer { get; set; }
        internal long Generation { get; set; } = generation;
        internal TaskCompletionSource Released { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class AttachmentPublisher
    {
        private readonly object ownerGate;
        private readonly object cancellationLifetimeGate = new();
        private readonly Channel<Publication> publications =
            System.Threading.Channels.Channel.CreateUnbounded<Publication>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
        private readonly List<Publication> staged = [];
        private readonly CancellationTokenSource cancellation = new();
        private readonly TaskCompletionSource start =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource activation =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<AttachmentPublisher, Exception, JsonElement, Task?, CancellationToken> onFault;
        private readonly AttachmentPublisherLifetimeHooks? lifetimeHooks;
        private readonly Task pump;
        private volatile PublicationState state;
        private volatile Exception? failure;
        private bool cancellationDisposed;
        internal AgentSessionMainDeliveryLedger? Delivery { get; }

        internal AttachmentPublisher(
            IMessageChannel channel,
            bool staged,
            Action<AttachmentPublisher, Exception, JsonElement, Task?, CancellationToken> onFault,
            AttachmentPublisherLifetimeHooks? lifetimeHooks, Guid deliveryGeneration,
            ProjectionOwnershipAccounting deliveryOwnership, object ownerGate)
        {
            this.ownerGate = ownerGate;
            this.Channel = channel;
            this.onFault = onFault;
            this.lifetimeHooks = lifetimeHooks;
            if (deliveryGeneration != Guid.Empty)
                this.Delivery = new(deliveryGeneration, deliveryOwnership);
            this.state = staged ? PublicationState.Staged : PublicationState.Active;
            ObserveFault(this.activation.Task);
            this.pump = this.RunAsync();
            if (!staged)
            {
                this.activation.TrySetResult();
                this.start.TrySetResult();
            }
        }

        internal IMessageChannel Channel { get; }
        internal Task Completion => this.pump;

        internal (Task Written, Task Admitted) QueueUnderLock(JsonElement frame, bool waitForWrite)
        {
            var completion = waitForWrite
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                : null;
            if (completion is not null)
                ObserveFault(completion.Task);
            var written = completion?.Task ?? Task.CompletedTask;
            var admission = written;
            if (this.Delivery is { } delivery && this.state is PublicationState.Staged or PublicationState.Active)
            {
                var issued = delivery.Issue(AgentSessionProtocolCodec.DeserializeFrame(frame), written);
                frame = AgentSessionProtocolCodec.SerializeFrame(issued.Frame);
                admission = issued.Admission;
            }
            var publication = new Publication(frame, completion);
            if (this.state == PublicationState.Staged)
            {
                this.staged.Add(publication);
            }
            else if (this.state == PublicationState.Active
                && this.publications.Writer.TryWrite(publication))
            {
            }
            else
            {
                completion?.TrySetException(this.failure
                    ?? new ObjectDisposedException(nameof(RemoteAgentAttachmentLease)));
            }
            return (written, admission);
        }

        internal Task ActivateUnderLock()
        {
            if (this.state != PublicationState.Staged)
                return this.activation.Task;

            this.staged.Add(new Publication(null, this.activation));
            foreach (var publication in this.staged)
                this.publications.Writer.TryWrite(publication);
            this.staged.Clear();
            this.state = PublicationState.Active;
            this.start.TrySetResult();
            return this.activation.Task;
        }

        internal Task CompleteUnderLock()
        {
            if (this.state == PublicationState.Closed)
                return this.pump;
            this.state = PublicationState.Closed;
            this.Delivery?.Abort(new ObjectDisposedException(nameof(RemoteAgentAttachmentLease),
                "The attachment closed before outstanding admission receipts completed."));
            this.publications.Writer.TryComplete();
            this.start.TrySetResult();
            return this.pump;
        }

        internal Task AbortUnderLock(Exception error)
        {
            this.Delivery?.Abort(error);
            this.failure = error;
            this.state = PublicationState.Closed;
            foreach (var publication in this.staged)
                publication.Completion?.TrySetException(error);
            this.staged.Clear();
            this.activation.TrySetException(error);
            lock (this.cancellationLifetimeGate)
            {
                this.publications.Writer.TryComplete();
                this.lifetimeHooks?.AfterQueueCompletedBeforeAbortCancellation?.Invoke();
                if (!this.cancellationDisposed)
                    this.cancellation.Cancel();
            }
            this.start.TrySetResult();
            return this.pump;
        }

        private async Task RunAsync()
        {
            await this.start.Task.ConfigureAwait(false);
            try
            {
                await foreach (var publication in this.publications.Reader.ReadAllAsync(
                                   this.cancellation.Token).ConfigureAwait(false))
                {
                    if (publication.Frame is not { } frame)
                    {
                        publication.Completion?.TrySetResult();
                        continue;
                    }
                    try
                    {
                        await this.Channel.Writer.WriteAsync(
                            frame, this.cancellation.Token).ConfigureAwait(false);
                        publication.Completion?.TrySetResult();
                    }
                    catch (Exception error)
                    {
                        lock (this.ownerGate)
                        {
                            // A captured owner publication must not issue credit against a
                            // failed ledger while its publisher still appears active.
                            this.failure = error;
                            this.state = PublicationState.Closed;
                            this.Delivery?.Abort(error);
                            this.lifetimeHooks?.AfterDeliveryAborted?.Invoke(Monitor.IsEntered(this.ownerGate));
                            this.publications.Writer.TryComplete();
                            // Receipt ownership ends before callbacks can throw or reenter cleanup.
                            publication.Completion?.TrySetException(error);
                            while (this.publications.Reader.TryRead(out var remaining))
                                remaining.Completion?.TrySetException(error);
                        }
                        this.onFault(this, error, frame, publication.Completion?.Task, this.cancellation.Token);
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (this.cancellation.IsCancellationRequested)
            {
            }
            finally
            {
                var error = this.failure
                    ?? new ObjectDisposedException(nameof(RemoteAgentAttachmentLease));
                while (this.publications.Reader.TryRead(out var remaining))
                    remaining.Completion?.TrySetException(error);
                this.lifetimeHooks?.BeforeCancellationDisposed?.Invoke();
                lock (this.cancellationLifetimeGate)
                {
                    this.cancellationDisposed = true;
                    this.cancellation.Dispose();
                }
            }
        }

        private static void ObserveFault(Task task)
            => _ = task.ContinueWith(
                completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

        private readonly record struct Publication(
            JsonElement? Frame,
            TaskCompletionSource? Completion);

        private enum PublicationState
        {
            Staged,
            Active,
            Closed,
        }
    }

    internal readonly record struct InitialAttachmentState(
        RemoteAgentAttachmentLease Attachment,
        IReadOnlyList<AgentSessionServerFrame> Frames,
        AgentSessionSnapshot? Snapshot)
    {
        internal Task[] Writes { get; init; } = [];
        internal long Bytes { get; init; }
        internal Task[] Admissions { get; init; } = [];
    }

    private sealed record CommandCacheEntry(string Payload, Task<AgentSessionServerEvent> Result, string? InteractionFingerprint);

    private void OnInformationChanged(object? sender, EventArgs args)
        => this.PublishFromOwner(new AgentInformationChangedEvent { Information = this.Chat.Information });

    private void OnUsageChanged(object? sender, EventArgs args)
        => this.PublishFromOwner(new UsageChangedEvent { Usage = this.Chat.Usage });

    private void OnToolsChanged(object? sender, EventArgs args)
    {
        var captured = AgentChatPayloadCapture.Capture(this.Chat.GetToolSnapshot().ToArray());
        this.PublishPreparedFromOwner(() => new ToolsChangedEvent
        {
            Tools = captured.Value.Select(item => JsonSerializer.SerializeToElement(item)).ToArray(),
        });
    }

    private void OnHistoryChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        using var batch = AgentChatProjectionBatch.Begin();
        var canonicalChange = this.CaptureCanonicalHistoryChange(args);
        lock (this.gate)
        {
            if (this.fenced) return;
            if (args.Action == NotifyCollectionChangedAction.Replace &&
                args.NewStartingIndex == args.OldStartingIndex && args.NewStartingIndex >= 0 &&
                args.NewItems is { } replacements && args.OldItems is { } previous &&
                replacements.Count == previous.Count)
            {
                var first = args.NewStartingIndex;
                var captured = replacements.Cast<AgentChatHistoryItem>()
                    .Select(AgentChatPayloadCapture.CaptureMessage).ToArray();
                this.BindCanonicalHistoryBodies(captured.Select(value => value.Value).ToArray(), canonicalChange);
                this.CapturedHistoryRows += captured.Length;
                this.CapturedHistoryByteEstimate += captured.Sum(value => value.Bytes);
                for (var index = 0; index < captured.Length; index++)
                {
                    var replacementPosition = first + index;
                    this.RemoveHistoryPosition((AgentChatHistoryItem)previous[index]!, replacementPosition);
                    this.AddHistoryPosition((AgentChatHistoryItem)replacements[index]!, replacementPosition);
                    if (this.promotionsByPosition.Remove(replacementPosition, out var promotion) &&
                        this.promotionPositions.TryGetValue(promotion.Owner, out var positions))
                    {
                        positions.Remove(promotion.Occurrence);
                        if (positions.Count == 0) this.promotionPositions.Remove(promotion.Owner);
                    }
                }
                this.EnqueueOwnerWork(() =>
                {
                    for (var index = 0; index < captured.Length; index++)
                    {
                        this.preparedHistory[first + index] = captured[index].Value;
                        this.preparedHistoryPromotions.Remove(first + index);
                    }
                }, captured.Sum(value => value.Bytes), Math.Max(1, captured.Length));
                // Canonical viewers already receive the exact mutation. Only a legacy viewer
                // requires the compatibility snapshot; keep its authoritative contents intact.
                if (this.attachments.Values.Any(state => !state.BoundedHistory))
                {
                    var prepareReplacement = this.CaptureSnapshotUnderLock();
                    this.PublishPreparedFromOwner(() => new SessionSnapshotEvent { Snapshot = prepareReplacement() });
                }
                return;
            }
            if (args.Action != NotifyCollectionChangedAction.Add ||
                args.NewStartingIndex != this.history!.Count - (args.NewItems?.Count ?? 0))
            {
                if (args.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Remove or
                    NotifyCollectionChangedAction.Move)
                {
                    var changed = (args.Action == NotifyCollectionChangedAction.Add
                        ? args.NewItems!.Cast<AgentChatHistoryItem>() : [])
                        .Select(AgentChatPayloadCapture.CaptureMessage).ToArray();
                    this.BindCanonicalHistoryBodies(changed.Select(value => value.Value).ToArray(), canonicalChange);
                    this.CapturedHistoryRows += changed.Length;
                    this.CapturedHistoryByteEstimate += changed.Sum(value => value.Bytes);
                    var splice = new AgentChatHistorySplice(args.Action, args.OldStartingIndex, args.NewStartingIndex,
                        args.OldItems?.Count ?? 0, changed.Length);
                    this.RebuildHistoryPositions();
                    this.RemapHistoryPromotions(splice);
                    this.EnqueueOwnerWork(() =>
                    {
                        if (splice.Action == NotifyCollectionChangedAction.Add)
                            this.preparedHistory.InsertRange(splice.NewIndex, changed.Select(value => value.Value));
                        else if (splice.Action == NotifyCollectionChangedAction.Remove)
                            this.preparedHistory.RemoveRange(splice.OldIndex, splice.OldCount);
                        else
                        {
                            var moved = this.preparedHistory.GetRange(splice.OldIndex, splice.OldCount);
                            this.preparedHistory.RemoveRange(splice.OldIndex, splice.OldCount);
                            this.preparedHistory.InsertRange(splice.NewIndex, moved);
                        }
                        var promotions = this.preparedHistoryPromotions.ToArray();
                        this.preparedHistoryPromotions.Clear();
                        foreach (var promotion in promotions)
                            if (splice.Map(promotion.Key) is { } position)
                                this.preparedHistoryPromotions.Add(position, promotion.Value);
                        this.publishedHistoryPositions.Clear();
                        this.readyHistoryPositions.Clear();
                        this.historyPublicationFrontier = this.preparedHistory.Count;
                    }, changed.Sum(value => value.Bytes), Math.Max(1, changed.Length + splice.OldCount));
                    if (this.attachments.Values.Any(state => !state.BoundedHistory))
                    {
                        var prepareStructural = this.CaptureSnapshotUnderLock();
                        this.PublishPreparedFromOwner(() => new SessionSnapshotEvent { Snapshot = prepareStructural() });
                    }
                    return;
                }
                this.RebuildHistoryPositions();
                this.promotionPositions.Clear();
                this.promotionsByPosition.Clear();
                var captured = this.history!.Select(AgentChatPayloadCapture.CaptureMessage).ToArray();
                if (args.Action == NotifyCollectionChangedAction.Reset)
                    this.BindCanonicalHistoryBodies(captured.Select(value => value.Value).ToArray(), canonicalChange);
                this.CapturedHistoryRows += captured.Length;
                this.CapturedHistoryByteEstimate += captured.Sum(value => value.Bytes);
                var owned = captured.Select(value => value.Value).ToArray();
                this.EnqueueOwnerWork(() =>
                {
                    this.preparedHistory.Clear();
                    this.preparedHistoryPromotions.Clear();
                    this.preparedHistory.AddRange(owned);
                    this.publishedHistoryPositions.Clear();
                    this.readyHistoryPositions.Clear();
                    this.historyPublicationFrontier = 0;
                }, captured.Sum(value => value.Bytes), Math.Max(1, owned.Length));
                var prepare = this.CaptureSnapshotUnderLock();
                this.PublishPreparedFromOwner(() => new SessionSnapshotEvent { Snapshot = prepare() });
                return;
            }
            if (args.NewItems is null) return;
            var incoming = args.NewItems.Cast<AgentChatHistoryItem>()
                .Select(AgentChatPayloadCapture.CaptureMessage).ToArray();
            this.CapturedHistoryRows += incoming.Length;
            this.CapturedHistoryByteEstimate += incoming.Sum(value => value.Bytes);
            var frozen = incoming.Select(value => value.Value).ToArray();
            this.BindCanonicalHistoryBodies(frozen, canonicalChange);
            var promotions = (args as AgentChatHistoryPromotionEventArgs)?.Promotions
                .Select(promotion => promotion is null ? null : new RemoteHistoryPromotion(
                    this.GetOrCreateRunningItemIdUnderLock(promotion.Owner), promotion.Revision,
                    promotion.Tokens)).ToArray();
            if (args is AgentChatHistoryPromotionEventArgs promoted)
                for (var index = 0; index < promoted.Promotions.Length; index++)
                    if (promoted.Promotions[index] is { } promotion)
                    {
                        if (!this.promotionPositions.TryGetValue(promotion.Owner, out var positions))
                            this.promotionPositions.Add(promotion.Owner, positions = []);
                        positions.Add(promotion.Tokens.Message, args.NewStartingIndex + index);
                        this.promotionsByPosition.Add(args.NewStartingIndex + index,
                            (promotion.Owner, promotion.Tokens.Message));
                    }
            var firstPosition = args.NewStartingIndex;
            this.EnqueueOwnerWork(() =>
            {
                this.preparedHistory.AddRange(frozen);
                if (promotions is not null)
                    for (var index = 0; index < promotions.Length; index++)
                        if (promotions[index] is { } promotion)
                            this.preparedHistoryPromotions.Add(firstPosition + index, promotion);
            },
                incoming.Sum(value => value.Bytes), Math.Max(1, frozen.Length));
            var position = args.NewStartingIndex;
            foreach (AgentChatHistoryItem item in args.NewItems)
            {
                var occurrencePosition = position++;
                this.AddHistoryPosition(item, occurrencePosition);
                if (args is AgentChatHistoryPromotionEventArgs { TerminalTransfer: true }) continue;
                if (promotions?[occurrencePosition - firstPosition] is null && this.runningHistoryItems.Contains(item))
                    continue;
                this.PublishHistoryItemUnderLock(occurrencePosition);
            }
        }

    }

    private void AddHistoryPosition(AgentChatHistoryItem item, int position)
    {
        this.HistoryPositionVisits++;
        if (this.historyPositions.TryGetValue(item, out var existing))
        {
            var additional = existing.Additional ?? [];
            additional.Add(position);
            this.historyPositions[item] = (existing.First, additional);
        }
        else this.historyPositions.Add(item, (position, null));
    }

    private void RemapHistoryPromotions(AgentChatHistorySplice splice)
    {
        this.promotionsByPosition.Clear();
        foreach (var owner in this.promotionPositions.ToArray())
        {
            foreach (var promotion in owner.Value.ToArray())
                if (splice.Map(promotion.Value) is { } position) owner.Value[promotion.Key] = position;
                else owner.Value.Remove(promotion.Key);
            if (owner.Value.Count == 0) this.promotionPositions.Remove(owner.Key);
            else
                foreach (var promotion in owner.Value)
                    this.promotionsByPosition.Add(promotion.Value, (owner.Key, promotion.Key));
        }
    }

    private void RemoveHistoryPosition(AgentChatHistoryItem item, int position)
    {
        this.HistoryPositionVisits++;
        if (!this.historyPositions.TryGetValue(item, out var existing))
            throw new InvalidOperationException("The replaced history occurrence was not indexed.");
        if (existing.First == position)
        {
            if (existing.Additional is not { Count: > 0 } additional)
                this.historyPositions.Remove(item);
            else
            {
                this.historyPositions[item] = (additional[0], additional.Count == 1 ? null : additional);
                additional.RemoveAt(0);
            }
        }
        else if (existing.Additional is not { } other || !other.Remove(position))
            throw new InvalidOperationException("The replaced history position was not indexed.");
    }

    private void RebuildHistoryPositions(IReadOnlyList<AgentChatHistoryItem>? source = null)
    {
        this.historyPositions.Clear();
        source ??= this.history;
        if (source is null) return;
        for (var index = 0; index < source.Count; index++)
            this.AddHistoryPosition(source[index], index);
    }

    private IEnumerable<(AgentChatHistoryItem Item, int Position)> LocateHistoryOccurrences(AgentChatHistoryItem item)
    {
        if (!this.historyPositions.TryGetValue(item, out var positions)) yield break;
        yield return (item, positions.First);
        if (positions.Additional is { } additional)
            foreach (var position in additional) yield return (item, position);
    }

    private void OnQueuesChanged(object? sender, EventArgs args)
    {
        var snapshot = args is AgentInputQueuesChangedEventArgs changed
            ? changed.Snapshot
            : this.Chat.InputQueues.Snapshot;
        lock (this.gate)
        {
            if (this.fenced) return;
            if (this.initializing)
            {
                this.initialChangesCaptured = true;
                return;
            }
            if (this.queuePublicationActive)
            {
                if (this.pendingQueues is null)
                    this.pendingQueues = new(snapshot);
                else if (snapshot.Revision > this.pendingQueues.Snapshot.Revision)
                    this.pendingQueues.Snapshot = snapshot;
                return;
            }
            // Select the first immutable cut on its owner, before the asynchronous
            // capacity wait. Only unselected successor notifications may coalesce.
            this.queuePublicationActive = true;
            var selected = this.selectedQueues = new QueueNotification(snapshot);
            this.queuePublicationPump = Task.Run(() => this.PublishQueueSnapshotsAsync(selected));
            this.ObservePublicationFailure(this.queuePublicationPump);
        }
    }

    internal async Task WaitForSelectedQueueAdmissionAsync(CancellationToken cancellationToken)
    {
        Task admission;
        lock (this.gate)
        {
            if (this.queuePublicationFailure is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            admission = (this.pendingQueues ?? this.selectedQueues)?.Admission.Task ?? Task.CompletedTask;
        }
        if (!admission.IsCompleted)
            this.MainCompletionQueueAdmissionDeferred?.Invoke();
        // A caller owns only this wait. The two notification owners survive cancellation;
        // later notifications cannot extend the already-captured MAIN completion frontier.
        await admission.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task PublishQueueSnapshotsAsync(QueueNotification selected)
    {
        try
        {
            while (true)
            {
                if (this.BeforeQueuePublicationAdmissionAsync is { } beforeAdmission)
                    await beforeAdmission().ConfigureAwait(false);
                await this.publications.CapacityAsync().ConfigureAwait(false);
                Task<PublishedFrame?>? publication;
                lock (this.gate)
                {
                    if (this.fenced)
                    {
                        selected.Admission.TrySetCanceled(this.commandAdmissionCancellation.Token);
                        this.pendingQueues?.Admission.TrySetCanceled(this.commandAdmissionCancellation.Token);
                        this.selectedQueues = null;
                        this.pendingQueues = null;
                        this.queuePublicationActive = false;
                        return;
                    }
                    if (!this.publications.TryEnqueueReady<PublishedFrame?>(() =>
                    {
                        var snapshot = selected.Snapshot;
                        // Recipient ownership belongs to this ordered reservation, not the
                        // earlier notification: a replacement replay cut may already precede it.
                        var recipients = this.CapturePublishersUnderLock();
                        return () =>
                        {
                            if (snapshot.Revision <= this.queueRevision) return null;
                            var current = snapshot.Queues.Select(queue => queue.QueueId).ToHashSet(StringComparer.Ordinal);
                            var removed = this.queueIds.Except(current, StringComparer.Ordinal).ToArray();
                            this.queueIds = current;
                            this.queueRevision = snapshot.Revision;
                            return this.SerializeAndQueue(() => new QueueChangedEvent
                            {
                                Revision = snapshot.Revision,
                                Queues = snapshot.Queues,
                                RemovedQueueIds = removed,
                            }, Guid.NewGuid(), recipients);
                        };
                    }, out publication, retainUntilWritten: static value => value is { } published
                        ? Task.WhenAll(published.Writes) : Task.CompletedTask,
                        outputBytes: static value => value?.Bytes ?? 0)) continue;
                }
                await publication!.ConfigureAwait(false);
                lock (this.gate)
                {
                    selected.Admission.TrySetResult();
                    if (this.pendingQueues is not { } next)
                    {
                        this.selectedQueues = null;
                        this.queuePublicationActive = false;
                        return;
                    }
                    selected = this.selectedQueues = next;
                    this.pendingQueues = null;
                }
            }
        }
        catch (Exception error)
        {
            lock (this.gate)
            {
                this.queuePublicationFailure = error;
                this.fenced = true;
                selected.Admission.TrySetException(error);
                this.pendingQueues?.Admission.TrySetException(error);
                this.selectedQueues = null;
                this.pendingQueues = null;
                this.queuePublicationActive = false;
            }
            throw;
        }
    }

    private void OnRunningItemsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        using var batch = AgentChatProjectionBatch.Begin();
        lock (this.gate)
        {
            if (this.fenced) return;
            if (args.Action == NotifyCollectionChangedAction.Reset)
            {
                var previousIds = new Dictionary<AgentChatRunningItem, string>(this.runningItemIds,
                    ReferenceEqualityComparer.Instance);
                foreach (var old in this.runningItemOrder)
                {
                    old.Items.CollectionChanged -= this.OnRunningItemUpdated;
                    old.OwnedItems.DeltasApplied -= this.OnRunningDeltasApplied;
                }
                this.RunningMetadataVisits += this.runningItemSnapshots.Values.Sum(items => (long)items.Count);
                this.runningItemOrder.Clear();
                this.runningItemSnapshots.Clear();
                this.runningCollectionOwners.Clear();
                this.runningItemIds.Clear();
                this.runningOccurrences.Clear();
                this.runningHistoryItems.Clear();
                var activePromotionOwners = this.Chat.RunningItems.ToHashSet(ReferenceEqualityComparer.Instance);
                foreach (var retired in this.promotionPositions.Keys.Where(owner => !activePromotionOwners.Contains(owner)).ToArray())
                    if (this.promotionPositions.Remove(retired, out var retiredPositions))
                        foreach (var position in retiredPositions.Values) this.promotionsByPosition.Remove(position);
                var replacement = new Dictionary<AgentChatRunningItem, AgentChatMessageCollection>(
                    ReferenceEqualityComparer.Instance);
                long bytes = 0;
                var records = 0;
                foreach (var item in this.Chat.RunningItems)
                {
                    if (previousIds.TryGetValue(item, out var previousId))
                    {
                        this.runningItemIds.Add(item, previousId);
                        this.runningCollectionOwners.Add(item.Items, item);
                    }
                    else _ = this.GetOrCreateRunningItemIdUnderLock(item);
                    this.runningItemOrder.Add(item);
                    this.runningItemSnapshots.Add(item, item.Items.ToList());
                    var captured = item.Items.Select(AgentChatPayloadCapture.CaptureMessage).ToArray();
                    replacement.Add(item, CapturePreparedRunning(item, captured.Select(value => value.Value).ToArray()));
                    bytes += captured.Sum(value => value.Bytes);
                    records += captured.Length + 1;
                    foreach (var message in item.Items) this.AddRunningOccurrence(message);
                    item.Items.CollectionChanged += this.OnRunningItemUpdated;
                    item.OwnedItems.DeltasApplied += this.OnRunningDeltasApplied;
                }
                this.RunningCapturedByteEstimate += bytes;
                this.EnqueueOwnerWork(() =>
                {
                    this.preparedRunning.Clear();
                    foreach (var pair in replacement) this.preparedRunning.Add(pair.Key, pair.Value);
                }, bytes, Math.Max(1, records));
                var prepare = this.CaptureSnapshotUnderLock();
                var busy = this.Chat.RunningItems.Count > 0;
                this.PublishPreparedFromOwner(() => new SessionSnapshotEvent { Snapshot = prepare() with { IsBusy = busy } });
                return;
            }
            var oldItems = args.OldItems?.Cast<AgentChatRunningItem>().ToArray();
            var newItems = args.NewItems?.Cast<AgentChatRunningItem>().ToArray();
            if (oldItems is not null)
            {
                foreach (var item in oldItems)
                {
                    item.Items.CollectionChanged -= this.OnRunningItemUpdated;
                    item.OwnedItems.DeltasApplied -= this.OnRunningDeltasApplied;
                    this.runningItemOrder.Remove(item);
                    this.runningCollectionOwners.Remove(item.Items);
                    if (!this.runningItemSnapshots.Remove(item, out var completedItems))
                    {
                        completedItems = [];
                    }
                    if (this.runningItemIds.Remove(item, out var runId))
                    {
                        var completionPositions = new List<int>();
                        var uncommittedIndexes = new List<int>();
                        var located = new HashSet<AgentChatHistoryItem>(ReferenceEqualityComparer.Instance);
                        this.promotionPositions.Remove(item, out var promotedPositions);
                        if (promotedPositions is not null)
                            foreach (var position in promotedPositions.Values) this.promotionsByPosition.Remove(position);
                        var completionTokens = item.OwnedItems.CaptureTokens();
                        if (promotedPositions is not null)
                            completionPositions.AddRange(promotedPositions.Values);
                        for (var index = 0; index < completedItems.Count; index++)
                        {
                            var historyItem = completedItems[index];
                            if (promotedPositions?.ContainsKey(completionTokens[index].Message) == true) continue;
                            if (!this.historyPositions.ContainsKey(historyItem))
                                uncommittedIndexes.Add(index);
                            else if (located.Add(historyItem))
                                completionPositions.AddRange(this.LocateHistoryOccurrences(historyItem)
                                    .Select(occurrence => occurrence.Position));
                        }
                        completionPositions = completionPositions.Distinct().Order().ToList();
                        var fallback = new AgentChatHistoryItem
                            {
                                Role = AgentChatHistoryItem.DiagnosticChatRole,
                                Timestamp = this.timeProvider.GetUtcNow(),
                                Contents = [],
                            };
                        var presentationOwnerId = item.PresentationOwnerId;
                        this.PublishCapturedRunningFromOwner(() =>
                        {
                            this.preparedRunning.Remove(item, out var owned);
                            owned ??= [];
                            // Completion transfers authoritative occurrences, not every message
                            // still retained by the running item after a snapshot or promotion.
                            var contiguous = completionPositions
                                .Where(position => position >= this.historyPublicationFrontier)
                                .TakeWhile(position =>
                                {
                                    if (position != this.historyPublicationFrontier) return false;
                                    this.historyPublicationFrontier++;
                                    this.readyHistoryPositions.Remove(position);
                                    return this.publishedHistoryPositions.Add(position);
                                }).ToArray();
                            var completion = contiguous
                                .Select(position => this.preparedHistory[position])
                                .Concat(uncommittedIndexes.Select(index => owned[index]))
                                .ToArray();
                            var promotions = contiguous.Select(position =>
                                    this.preparedHistoryPromotions.GetValueOrDefault(position))
                                .Concat(uncommittedIndexes.Select(index => new RemoteHistoryPromotion(
                                    runId, owned.Revision, owned.CaptureTokens(index, 1)[0])))
                                .ToArray();
                            var lastTokens = owned.CaptureTokens().LastOrDefault();
                            var lastPosition = lastTokens is null ? -1 : completionPositions.FirstOrDefault(position =>
                                this.preparedHistoryPromotions.GetValueOrDefault(position) is { } promotion &&
                                promotion.RunId == runId && promotion.Tokens.Message == lastTokens.Message &&
                                promotion.Tokens.Contents.SequenceEqual(lastTokens.Contents), -1);
                            return this.CreateCompletedPublication(runId, presentationOwnerId,
                                owned.LastOrDefault() ?? fallback, lastTokens,
                                completion, promotions, lastPosition < 0 ? null : this.preparedHistory[lastPosition]);
                        }, 0, Math.Max(1, completedItems.Count));
                        foreach (var position in completionPositions)
                            this.PublishHistoryItemUnderLock(position);
                        foreach (var historyItem in completedItems)
                            this.RemoveRunningOccurrence(historyItem);
                    }
                }
            }
            if (newItems is not null)
            {
                var insertionIndex = args.NewStartingIndex >= 0
                    ? args.NewStartingIndex
                    : this.runningItemOrder.Count;
                foreach (var item in newItems)
                {
                    var runId = this.GetOrCreateRunningItemIdUnderLock(item);
                    // AgentChat raises this notification while holding its running-item writer gate.
                    var currentItems = item.Items.ToList();
                    if (!this.runningItemSnapshots.ContainsKey(item))
                    {
                        this.runningItemOrder.Insert(
                            Math.Min(insertionIndex, this.runningItemOrder.Count),
                            item);
                        insertionIndex++;
                    }
                    this.runningItemSnapshots[item] = currentItems;
                    foreach (var historyItem in currentItems)
                        this.AddRunningOccurrence(historyItem);
                    item.Items.CollectionChanged += this.OnRunningItemUpdated;
                    item.OwnedItems.DeltasApplied += this.OnRunningDeltasApplied;
                    var captured = currentItems.Select(AgentChatPayloadCapture.CaptureMessage).ToArray();
                    var startedItems = captured.Select(value => value.Value).ToArray();
                    var owned = CapturePreparedRunning(item, startedItems);
                    var startedTokens = owned.CaptureTokens();
                    var startedRevision = owned.Revision;
                    var presentationOwnerId = item.PresentationOwnerId;
                    var capturedBytes = captured.Sum(value => value.Bytes);
                    this.RunningCapturedByteEstimate += capturedBytes;
                    var fallback = new AgentChatHistoryItem
                        {
                            Role = AgentChatHistoryItem.DiagnosticChatRole,
                            Timestamp = this.timeProvider.GetUtcNow(),
                            Contents = [],
                        };
                    var encodeStarted = CreateStartedEncoder(runId, startedItems, startedRevision, startedTokens, fallback);
                    if (!this.initializing && this.CapturePublishersUnderLock().Length == 0)
                    {
                        var correlation = Guid.NewGuid();
                        var retainedBytes = checked(capturedBytes * 2 + AgentChatPayloadCapture.Estimate(new
                        {
                            RunId = runId, Revision = startedRevision, Tokens = startedTokens,
                        }));
                        this.EnqueueOwnerWork(() =>
                        {
                            this.preparedRunning[item] = owned;
                            this.Replay.AppendDeferred(correlation, encodeStarted, Math.Max(1, retainedBytes));
                        }, capturedBytes, Math.Max(1, captured.Length));
                    }
                    else
                        this.PublishCapturedRunningFromOwner(() =>
                        {
                            this.preparedRunning[item] = owned;
                            return new CapturedRunningPublication(
                                encodeStarted,
                                body => CreateStartedEncoder(runId,
                                    body.ProjectRunning(presentationOwnerId, startedItems, startedTokens),
                                    startedRevision, startedTokens, fallback)(),
                                Math.Max(1, checked(capturedBytes * 2 + 1024)));
                        }, capturedBytes, Math.Max(1, captured.Length));
                }
            }
            this.PublishFromOwner(new BusyChangedEvent { IsBusy = this.Chat.RunningItems.Count > 0 });
        }
    }

    private void OnRunningItemUpdated(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (sender is not ICollection<AgentChatHistoryItem> items) return;
        lock (this.gate)
        {
            if (this.fenced) return;
            if (!this.runningCollectionOwners.TryGetValue(items, out var owner)) return;
            // Collection notifications retain source/history ownership. An owned envelope has
            // one separate publication after all its ranges, not another snapshot per range.
            var currentItems = this.runningItemSnapshots[owner];
            var released = new HashSet<AgentChatHistoryItem>(ReferenceEqualityComparer.Instance);
            if (args.Action == NotifyCollectionChangedAction.Reset)
            {
                foreach (var oldItem in currentItems)
                    if (this.RemoveRunningOccurrence(oldItem)) released.Add(oldItem);
                currentItems.Clear();
                foreach (var newItem in items)
                {
                    currentItems.Add(newItem);
                    this.AddRunningOccurrence(newItem);
                }
            }
            else if (args.Action == NotifyCollectionChangedAction.Move)
            {
                var moved = currentItems.GetRange(args.OldStartingIndex, args.OldItems!.Count);
                currentItems.RemoveRange(args.OldStartingIndex, moved.Count);
                currentItems.InsertRange(args.NewStartingIndex, moved);
                this.RunningMetadataVisits += moved.Count;
            }
            else
            {
                var inPlaceReplacement = args.Action == NotifyCollectionChangedAction.Replace &&
                    args.OldItems?.Count == args.NewItems?.Count;
                if (args.OldItems is not null)
                {
                    foreach (AgentChatHistoryItem oldItem in args.OldItems)
                    {
                        if (this.RemoveRunningOccurrence(oldItem)) released.Add(oldItem);
                    }
                    if (!inPlaceReplacement)
                        currentItems.RemoveRange(args.OldStartingIndex, args.OldItems.Count);
                }
                if (args.NewItems is not null)
                {
                    var index = args.NewStartingIndex;
                    foreach (AgentChatHistoryItem newItem in args.NewItems)
                    {
                        if (inPlaceReplacement) currentItems[index++] = newItem;
                        else currentItems.Insert(index++, newItem);
                        this.AddRunningOccurrence(newItem);
                    }
                }
            }
            if (this.history is not null)
                foreach (var occurrence in released.Where(item => !this.runningHistoryItems.Contains(item))
                    .SelectMany(this.LocateHistoryOccurrences).OrderBy(value => value.Position))
                    this.PublishHistoryItemUnderLock(occurrence.Position);
            if (owner.OwnedItems.ApplyingDelta is not null) return;
            var action = args.Action;
            var oldIndex = args.OldStartingIndex;
            var oldCount = args.OldItems?.Count ?? 0;
            var newIndex = args.NewStartingIndex;
            var captured = (action == NotifyCollectionChangedAction.Reset ? items :
                args.NewItems?.Cast<AgentChatHistoryItem>() ?? [])
                .Select(AgentChatPayloadCapture.CaptureMessage).ToArray();
            var owned = captured.Select(value => value.Value).ToArray();
            this.RunningCapturedByteEstimate += captured.Sum(value => value.Bytes);
            var runId = this.runningItemIds[owner];
            var tokens = owner.OwnedItems.CaptureTokens();
            var revision = owner.OwnedItems.Revision;
            this.PublishCapturedRunningFromOwner(() =>
            {
                var prepared = this.preparedRunning[owner];
                var delta = action switch
                {
                    NotifyCollectionChangedAction.Reset => new NotifyCollectionChangedEventArgs(action),
                    NotifyCollectionChangedAction.Add => new(action, owned, newIndex),
                    NotifyCollectionChangedAction.Remove => new(action, new object[oldCount], oldIndex),
                    NotifyCollectionChangedAction.Replace => new(action, owned, new object[oldCount], newIndex),
                    NotifyCollectionChangedAction.Move => new(action, new object[oldCount], newIndex, oldIndex),
                    _ => throw new InvalidOperationException("Unsupported running snapshot change."),
                };
                prepared.Apply(delta, owned);
                prepared.RestoreBaseline(prepared.ToArray(), tokens, revision);
                return CreateUpdatedPublication(runId, owner.PresentationOwnerId, prepared.ToArray(), tokens, revision);
            }, captured.Sum(value => value.Bytes), Math.Max(1, owned.Length + oldCount));
        }
    }

    // Replay retains only this immutable cut, never the running item that can keep growing.
    private static Func<AgentSessionServerEvent> CreateStartedEncoder(string runId, AgentChatHistoryItem[] items,
        long revision, IReadOnlyList<RunningMessageTokens> tokens, AgentChatHistoryItem fallback)
        => () => new StreamingStartedEvent
        {
            RunId = runId,
            Item = JsonSerializer.SerializeToElement(items.FirstOrDefault() ?? fallback,
                Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions),
            Items = items.Select(value => JsonSerializer.SerializeToElement(value,
                Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions)).ToArray(),
            Revision = revision,
            Tokens = tokens,
        };

    private static CapturedRunningPublication CreateUpdatedPublication(string runId, Guid owner,
        AgentChatHistoryItem[] items, IReadOnlyList<RunningMessageTokens> tokens, long revision)
    {
        AgentSessionServerEvent Encode(AgentChatHistoryItem[] projected) => new StreamingUpdatedEvent
        {
            RunId = runId,
            Update = JsonSerializer.SerializeToElement(projected, Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions),
            Revision = revision,
            Tokens = tokens,
        };
        return new(() => Encode(items), body => Encode(body.ProjectRunning(owner, items, tokens)),
            Math.Max(1, AgentChatPayloadCapture.Estimate(items) + 1024));
    }

    private static CapturedRunningPublication CreateDeltaPublication(
        string runId, Guid owner, RunningDeltaEnvelope envelope, long bytes)
        => new(() => StreamingDeltaEvent.FromOwned(runId, envelope),
            body => StreamingDeltaEvent.FromOwned(runId, body.ProjectDelta(owner, envelope)),
            Math.Max(1, bytes + 1024));

    private CapturedRunningPublication CreateCompletedPublication(
        string runId, Guid owner, AgentChatHistoryItem last, RunningMessageTokens? lastTokens,
        AgentChatHistoryItem[] items, RemoteHistoryPromotion?[] promotions, AgentChatHistoryItem? lastHistory)
    {
        var canonical = items.Select(this.HistoryBody).ToArray();
        var lastBody = lastHistory is null ? null : this.HistoryBody(lastHistory);
        AgentSessionServerEvent Project(ToolBodyOriginRegistration body)
        {
            var projectedLast = ProjectCanonicalLast(last, lastHistory, lastBody, body) ??
                (lastTokens is null ? last : body.ProjectRunning(owner, [last], [lastTokens])[0]);
            var projectedItems = items.Select((item, index) =>
                canonical[index] is { } history && history.StreamId == body.Origin.CanonicalStreamId
                    ? history.Metadata : promotions[index] is { } promotion && promotion.RunId == runId
                    ? body.ProjectRunning(owner, [item], [promotion.Tokens])[0] : item).ToArray();
            return EncodeCompleted(runId, projectedLast, projectedItems, promotions);
        }
        return new(CreateCompletedEncoder(runId, last, items, promotions), Project,
            Math.Max(1, AgentChatPayloadCapture.Estimate(last) + AgentChatPayloadCapture.Estimate(items) + 1024),
            Task.WhenAll(canonical.OfType<CanonicalHistoryBody>().Select(value => value.Durability)
                .Concat(lastBody is not null
                    ? [lastBody.Durability] : [])));
    }

    private static Func<AgentSessionServerEvent> CreateCompletedEncoder(
        string runId, AgentChatHistoryItem last, AgentChatHistoryItem[] items, RemoteHistoryPromotion?[] promotions)
        => () => EncodeCompleted(runId, last, items, promotions);

    private static AgentSessionServerEvent EncodeCompleted(
        string runId, AgentChatHistoryItem last, AgentChatHistoryItem[] items, RemoteHistoryPromotion?[] promotions)
        => new StreamingCompletedEvent
        {
            RunId = runId,
            Item = JsonSerializer.SerializeToElement(last, Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions),
            Items = items.Select(item => JsonSerializer.SerializeToElement(
                item, Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions)).ToArray(),
            Promotions = promotions.Any(promotion => promotion is not null) ? promotions : null,
        };

    private static AgentChatMessageCollection CapturePreparedRunning(AgentChatRunningItem source,
        IReadOnlyList<AgentChatHistoryItem> owned)
    {
        var prepared = new AgentChatMessageCollection();
        prepared.RestoreBaseline(owned, source.OwnedItems.CaptureTokens(), source.OwnedItems.Revision);
        return prepared;
    }

    internal long RunningCapturedContentCount { get; private set; }
    internal long RunningCapturedByteEstimate { get; private set; }

    private void OnRunningDeltasApplied(AgentChatMessageCollection sender, RunningDeltaEnvelope envelope)
    {
        lock (this.gate)
        {
            if (this.fenced || !this.runningCollectionOwners.TryGetValue(sender, out var owner)) return;
            var captured = AgentChatRunningDelta.Capture(envelope);
            this.RunningCapturedByteEstimate += captured.Bytes;
            this.RunningCapturedContentCount += captured.Value.Changes.Sum(change => change.Contents.Count);
            var runId = this.runningItemIds[owner];
            this.PublishCapturedRunningFromOwner(() =>
            {
                this.preparedRunning[owner].ApplyDeltas(captured.Value);
                return CreateDeltaPublication(runId, owner.PresentationOwnerId, captured.Value, captured.Bytes);
            }, captured.Bytes, Math.Max(1, captured.Value.Changes.Count));
        }
    }

    private void AddRunningOccurrence(AgentChatHistoryItem item)
    {
        this.RunningMetadataVisits++;
        this.runningOccurrences.TryGetValue(item, out var count);
        this.runningOccurrences[item] = count + 1;
        this.runningHistoryItems.Add(item);
    }

    private bool RemoveRunningOccurrence(AgentChatHistoryItem item)
    {
        this.RunningMetadataVisits++;
        var count = this.runningOccurrences[item];
        if (count > 1)
        {
            this.runningOccurrences[item] = count - 1;
            return false;
        }
        this.runningOccurrences.Remove(item);
        return this.runningHistoryItems.Remove(item);
    }

    private void PublishHistoryItemUnderLock(int position)
    {
        if (this.initializing)
        {
            this.initialChangesCaptured = true;
            return;
        }
        var recipients = this.CapturePublishersUnderLock();
        var publication = this.publications.EnqueueAwaited(async () =>
        {
            // An attach can choose replay or a replacement only after earlier work drains.
            // Resolve ownership here, after that decision, never on the source callback.
            if (position >= this.historyPublicationFrontier)
                this.readyHistoryPositions.TryAdd(position, recipients);
            var ready = new List<CapturedFramePublication>();
            while (this.readyHistoryPositions.Remove(this.historyPublicationFrontier, out var writers))
            {
                var next = this.historyPublicationFrontier++;
                if (!this.publishedHistoryPositions.Add(next)) continue;
                this.BeforePublicationSerialization?.Invoke(Monitor.IsEntered(this.gate));
                ready.Add(await this.SerializeCapturedAndQueueAsync(
                    this.CreateHistoryPublication(next), Guid.NewGuid(), writers).ConfigureAwait(false));
            }
            return ready.ToArray();
        }, retainUntilWritten: static values => Task.WhenAll(values.SelectMany(value => value.Admissions)),
            outputBytes: static values => values.Sum(value => value.Bytes));
        this.ObservePublicationFailure(publication);
    }

    internal long CompleteSnapshotRunningRows { get; private set; }
    internal long GlobalMainSerializedUtf8Bytes { get; private set; }
    internal long GlobalSnapshotSerializedUtf8Bytes { get; private set; }

    private Func<AgentSessionSnapshot> CaptureSnapshotUnderLock(
        Func<JsonElement[]?>? runningProjection = null, bool includeHistory = false)
    {
        var prepare = this.snapshotCapture();
        var canRestart = this.CanRestartIndependently;
        var disabled = canRestart ? null : this.owningParentCount > 0
                ? "This child shares its parent's lifecycle and cannot be restarted independently."
                : "This runtime has no durable restart authority.";
        var running = this.runningItemOrder.Select(item => new
        {
            RunId = this.GetOrCreateRunningItemIdUnderLock(item),
            Item = item,
        }).ToArray();
        var subagents = this.CaptureSubagentSnapshotUnderLock();
        var activity = this.executionActivitySubscription is null ? null : this.executionActivity.CaptureSnapshot();
        var background = this.continueInBackground;
        var viewers = this.ConnectedViewerCountUnderLock();
        var boundedHistory = !includeHistory && this.attachments.Count > 0 &&
            this.attachments.Values.All(state => state.BoundedHistory);
        return () => prepare() with
        {
            ExecutionActivity = activity,
            CanRestartIndependently = canRestart,
            RestartDisabledReason = disabled,
            ContinueInBackground = background,
            ViewerCount = viewers,
            History = boundedHistory
                ? [] : this.preparedHistory.Select(value => JsonSerializer.SerializeToElement(value,
                    Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions)).ToArray(),
            RunningItems = runningProjection?.Invoke() ?? running.Select(value =>
            {
                this.CompleteSnapshotRunningRows++;
                return JsonSerializer.SerializeToElement(new
                {
                    value.RunId,
                    Items = this.preparedRunning[value.Item],
                    Revision = this.preparedRunning[value.Item].Revision,
                    Tokens = this.preparedRunning[value.Item].CaptureTokens(),
                }, Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions);
            }).ToArray(),
            Subagents = subagents.Select(value => JsonSerializer.SerializeToElement(value,
                Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions)).ToArray(),
        };
    }

    private string GetOrCreateRunningItemIdUnderLock(AgentChatRunningItem item)
    {
        // ObservableCollection exposes the new item before its synchronous CollectionChanged
        // handler can acquire this lease's gate. An attach snapshot holding the gate can therefore
        // observe the item first; assign its stable id lazily instead of indexing a lagging mirror.
        if (!this.runningItemIds.TryGetValue(item, out var runId))
        {
            runId = item.PresentationOwnerId.ToString("N");
            this.runningItemIds.Add(item, runId);
            this.runningCollectionOwners[item.Items] = item;
        }
        return runId;
    }

    private void OnSubagentsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        lock (this.gate)
        {
            if (this.fenced) return;
            ApplySubagentCollectionChange(this.rootSubagents, args);
            this.SyncSubagentSubscriptionsUnderLock();
            this.PublishSubagentsUnderLock();
        }
    }

    private void OnNestedSubagentsChanged(IRunningSubAgent parent, NotifyCollectionChangedEventArgs args)
    {
        lock (this.gate)
        {
            if (this.fenced || !this.subagentChildren.TryGetValue(parent, out var children)) return;
            ApplySubagentCollectionChange(children, args);
            this.SyncSubagentSubscriptionsUnderLock();
            this.PublishSubagentsUnderLock();
        }
    }

    private static void ApplySubagentCollectionChange(
        List<IRunningSubAgent> children, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            children.Clear();
            return;
        }
        if (args.OldItems is { Count: > 0 })
        {
            if (args.OldStartingIndex >= 0)
                children.RemoveRange(args.OldStartingIndex, args.OldItems.Count);
            else
                foreach (IRunningSubAgent old in args.OldItems) children.Remove(old);
        }
        if (args.NewItems is { Count: > 0 })
        {
            var index = args.NewStartingIndex >= 0 ? args.NewStartingIndex : children.Count;
            foreach (IRunningSubAgent child in args.NewItems)
                children.Insert(index++, child);
        }
    }

    private void SyncSubagentSubscriptionsUnderLock()
    {
        HashSet<IRunningSubAgent> current = new(ReferenceEqualityComparer.Instance);
        void Visit(IRunningSubAgent child)
        {
            if (!current.Add(child)) return;
            if (!this.subagentChildren.TryGetValue(child, out var children))
            {
                children = [];
                this.subagentChildren.Add(child, children);
                NotifyCollectionChangedEventHandler handler = (_, args) => this.OnNestedSubagentsChanged(child, args);
                if (child is IAgentChatSubagentsSnapshotProvider provider
                    && child is not SubAgent { AgentChat: null })
                {
                    provider.SubscribeAndCaptureSubagents(handler, snapshot => children.AddRange(snapshot));
                    this.childCollections.Add(child, (null, provider, handler));
                }
                else if (child.SubAgents is INotifyCollectionChanged collection)
                {
                    collection.CollectionChanged += handler;
                    children.AddRange(child.SubAgents);
                    this.childCollections.Add(child, (collection, null, handler));
                }
                else children.AddRange(child.SubAgents);
            }
            foreach (var nested in children) Visit(nested);
        }
        foreach (var child in this.rootSubagents) Visit(child);
        foreach (var child in this.subscribedSubagents.Where(child => !current.Contains(child)).ToArray())
        {
            child.CompletionStateChanged -= this.OnSubagentCompletionStateChanged;
            this.subscribedSubagents.Remove(child);
            if (this.childCollections.Remove(child, out var entry))
            {
                if (entry.Provider is not null) entry.Provider.UnsubscribeSubagents(entry.Handler);
                else entry.Collection?.CollectionChanged -= entry.Handler;
            }
            this.subagentChildren.Remove(child);
        }
        foreach (var child in current.Where(child => !this.subscribedSubagents.Contains(child)))
        {
            child.CompletionStateChanged += this.OnSubagentCompletionStateChanged;
            this.subscribedSubagents.Add(child);
        }
    }

    private object[] CaptureSubagentSnapshotUnderLock()
        => this.rootSubagents.Select(this.CaptureSubagentStateUnderLock).ToArray();

    private void OnSubagentCompletionStateChanged(object? sender, EventArgs args)
    {
        lock (this.gate)
        {
            if (this.fenced) return;
            if (sender is SubAgent { AgentChat: not null } child
                && !this.childCollections.ContainsKey(child)
                && this.subagentChildren.Remove(child))
                this.SyncSubagentSubscriptionsUnderLock();
            this.PublishSubagentsUnderLock();
        }
    }

    private void PublishSubagentsUnderLock()
    {
        var captured = this.CaptureSubagentSnapshotUnderLock();
        this.PublishPreparedFromOwner(() => new SubagentsChangedEvent
        {
            Subagents = captured.Select(value => JsonSerializer.SerializeToElement(value,
                Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions)).ToArray(),
        });
    }

    private void OnModalsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Remove && args.OldItems is { Count: > 0 })
        {
            foreach (AgentChatModal modal in args.OldItems)
                this.PublishFromOwner(new ModalDismissedEvent { ModalId = modal.Id });
            return;
        }
        foreach (var modal in this.Chat.Modals)
            this.PublishFromOwner(new ModalUpdatedEvent { Modal = modal });
    }

    private readonly record struct PublishedFrame(AgentSessionServerFrame Frame, Task[] Writes, long Bytes)
    {
        internal Task[] Admissions { get; init; } = Writes;
    }

    private sealed record CapturedRunningPublication(
        Func<AgentSessionServerEvent> Canonical,
        Func<ToolBodyOriginRegistration, AgentSessionServerEvent> Project,
        long RetainedByteEstimate, Task? Durability = null);

    private sealed record CapturedFramePublication(Task[] Writes, Task[] Admissions, long Bytes);

    private static Func<AgentSessionServerEvent> MemoizeCapturedEvent(Func<AgentSessionServerEvent> encode)
    {
        var value = new Lazy<AgentSessionServerEvent>(encode);
        return () => value.Value;
    }

    private void PublishCapturedRunningFromOwner(
        Func<CapturedRunningPublication> prepare, long bytes, int records)
    {
        lock (this.gate)
        {
            if (this.fenced) return;
            if (this.initializing)
            {
                this.initialChangesCaptured = true;
                this.EnqueueOwnerWork(() => _ = prepare(), bytes, records);
                return;
            }
            var recipients = this.CapturePublishersUnderLock();
            if (recipients.Length == 0)
            {
                this.PublishPreparedFromOwner(() => prepare().Canonical(), bytes, records);
                return;
            }
            var correlation = Guid.NewGuid();
            var publication = this.publications.EnqueueAwaited(async () =>
            {
                this.BeforePublicationSerialization?.Invoke(Monitor.IsEntered(this.gate));
                var captured = prepare();
                return await this.SerializeCapturedAndQueueAsync(captured, correlation, recipients).ConfigureAwait(false);
            }, bytes, records, static value => Task.WhenAll(value.Admissions), static value => value.Bytes);
            this.ObservePublicationFailure(publication);
        }
    }

    private async Task<CapturedFramePublication> SerializeCapturedAndQueueAsync(
        CapturedRunningPublication captured, Guid correlation, AttachmentPublisher[] recipients)
    {
        if (captured.Durability is { } durability) await durability.ConfigureAwait(false);
        var canonical = MemoizeCapturedEvent(captured.Canonical);
        var sequence = this.Replay.AppendDeferred(correlation, canonical, captured.RetainedByteEstimate);
        List<Task> writes = [];
        List<Task> admissions = [];
        long outputBytes = 0;
        foreach (var publisher in recipients)
        {
            ToolBodyOriginRegistration? body;
            lock (this.gate)
                body = this.attachments.Values.FirstOrDefault(state =>
                    ReferenceEquals(state.Publisher, publisher))?.BodyOrigin;
            var value = body is { Retirement: null, HasInitialCut: true }
                ? await body.ProjectAsync(captured.Project,
                    this.ToolBodyVersionAdmissionBackpressureObserved).ConfigureAwait(false)
                : canonical();
            var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                this.Epoch, sequence, correlation, value);
            if (body is not null) frame = frame with { LiveToolBodies = body.TakeLiveBodies() };
            body?.MarkPendingPublished(sequence);
            var serialized = AgentSessionProtocolCodec.SerializeFrame(frame);
            this.GlobalMainSerializedUtf8Bytes += System.Text.Encoding.UTF8.GetByteCount(serialized.GetRawText());
            outputBytes += serialized.GetRawText().Length * 6L;
            lock (this.gate)
            {
                var delivery = publisher.QueueUnderLock(
                    this.ProjectFrameForChannel(publisher.Channel, frame, serialized), waitForWrite: true);
                writes.Add(delivery.Written);
                admissions.Add(delivery.Admitted);
                body?.ObserveLiveBodyAdmission([frame], delivery.Admitted);
            }
        }
        return new(writes.ToArray(), admissions.ToArray(), outputBytes);
    }

    private Task<PublishedFrame> EnqueueFrame(
        Func<AgentSessionServerEvent> prepare, Guid correlationId, AttachmentPublisher[] recipients,
        long bytes = 0, int records = 1, bool terminal = false, Task? prerequisite = null)
        => this.publications.Enqueue(() => this.SerializeAndQueue(prepare, correlationId, recipients),
            bytes, records, static publication => Task.WhenAll(publication.Admissions),
            static publication => publication.Bytes, terminal, prerequisite: prerequisite);

    private Task<PublishedFrame> EnqueueFrameAsync(
        Func<AgentSessionServerEvent> prepare, Guid correlationId, AttachmentPublisher[] recipients,
        long bytes = 0)
        => this.publications.EnqueueAsync(() => this.SerializeAndQueue(prepare, correlationId, recipients),
            bytes, retainUntilWritten: static publication => Task.WhenAll(publication.Admissions),
            outputBytes: static publication => publication.Bytes);

    private static async Task AwaitPublicationWritesAsync(Task<PublishedFrame> publication)
        => await Task.WhenAll((await publication.ConfigureAwait(false)).Writes).ConfigureAwait(false);

    private async Task CompletePublisherAfterAsync(Task<PublishedFrame> publication, AttachmentPublisher publisher)
    {
        await publication.ConfigureAwait(false);
        Task completion;
        lock (this.gate) completion = publisher.CompleteUnderLock();
        await completion.ConfigureAwait(false);
    }

    private PublishedFrame SerializeAndQueue(
        Func<AgentSessionServerEvent> prepare,
        Guid correlationId,
        AttachmentPublisher[] recipients,
        ProtocolReplayCursor? resetCursor = null)
    {
        this.BeforePublicationSerialization?.Invoke(Monitor.IsEntered(this.gate));
        var value = prepare();
        if (value is SessionSnapshotEvent snapshot)
        {
            this.BeforeSnapshotSerialization?.Invoke(Monitor.IsEntered(this.gate));
            for (var position = 0; position < this.preparedHistory.Count; position++)
            {
                this.SnapshotHistoryPositionVisits++;
                this.publishedHistoryPositions.Add(position);
            }
            this.historyPublicationFrontier = this.preparedHistory.Count;
            this.readyHistoryPositions.Clear();
            if (snapshot.Snapshot.InputQueues.Revision > this.queueRevision)
            {
                this.queueRevision = snapshot.Snapshot.InputQueues.Revision;
                this.queueIds = snapshot.Snapshot.InputQueues.Queues.IsDefault ? [] :
                    snapshot.Snapshot.InputQueues.Queues.Select(queue => queue.QueueId).ToHashSet(StringComparer.Ordinal);
            }
        }
        long recoveryBodyBytes = 0;
        if (value is SessionSnapshotEvent)
        {
            lock (this.gate)
                recoveryBodyBytes = this.attachments.Values.Select(state => state.BodyOrigin)
                    .OfType<ToolBodyOriginRegistration>().Where(body => body.SnapshotCorrelation == correlationId)
                    .Sum(body => body.PendingReplayByteEstimate);
        }
        RemoteLiveToolBody[]? liveBodies = null;
        if (value is SessionSnapshotEvent { ToolBodies: { } liveGrant })
        {
            lock (this.gate)
            {
                var liveOwner = this.attachments.Values.Select(state => state.BodyOrigin)
                    .FirstOrDefault(body => body?.Binding == liveGrant);
                if (liveOwner is not null) liveBodies = liveOwner.TakeLiveBodies();
            }
        }
        var frame = this.Replay.Append(correlationId, value, resetCursor, recoveryBodyBytes, liveBodies);
        var serialized = AgentSessionProtocolCodec.SerializeFrame(frame);
        var serializedBytes = System.Text.Encoding.UTF8.GetByteCount(serialized.GetRawText());
        this.GlobalMainSerializedUtf8Bytes += serializedBytes;
        if (value is SessionSnapshotEvent) this.GlobalSnapshotSerializedUtf8Bytes += serializedBytes;
        (Task Written, Task Admitted)[] deliveries;
        lock (this.gate)
        {
            foreach (var state in this.attachments.Values.Where(state => recipients.Contains(state.Publisher)))
                state.BodyOrigin?.MarkPendingPublished(frame.Sequence, value is SessionSnapshotEvent);
            deliveries = recipients.Select(publisher => publisher.QueueUnderLock(
                this.ProjectFrameForChannel(publisher.Channel, frame, serialized), waitForWrite: true)).ToArray();
            for (var index = 0; index < recipients.Length; index++)
                this.attachments.Values.FirstOrDefault(state => ReferenceEquals(state.Publisher, recipients[index]))
                    ?.BodyOrigin?.ObserveLiveBodyAdmission([frame], deliveries[index].Admitted);
        }
        return new(frame, deliveries.Select(value => value.Written).ToArray(), serialized.GetRawText().Length * 6L)
        {
            Admissions = deliveries.Select(value => value.Admitted).ToArray(),
        };
    }

    private AttachmentPublisher[] CapturePublishersUnderLock(IMessageChannel? excludedChannel = null)
        => this.attachments.Values.Where(state => !state.Disconnected &&
            (excludedChannel is null || !ReferenceEquals(state.Channel, excludedChannel)))
            .Select(state => state.Publisher).ToArray();

    private void PublishFromOwner(AgentSessionServerEvent value)
    {
        var captured = AgentChatPayloadCapture.Capture(value);
        this.PublishPreparedFromOwner(() => captured.Value, captured.Bytes);
    }

    private void PublishPreparedFromOwner(Func<AgentSessionServerEvent> prepare, long bytes = 0, int records = 1,
        Task? prerequisite = null)
    {
        lock (this.gate)
        {
            if (this.fenced) return;
            if (this.initializing)
            {
                this.initialChangesCaptured = true;
                // There is no published viewer generation yet. Fold constructor-time source
                // changes into one final baseline, while still applying their owned worker state.
                this.EnqueueOwnerWork(() => _ = prepare(), bytes, records, prerequisite);
                return;
            }
            var recipients = this.CapturePublishersUnderLock();
            var publication = this.EnqueueFrame(prepare, Guid.NewGuid(), recipients, bytes, records, prerequisite: prerequisite);
            this.ObservePublicationFailure(publication);
        }
    }

    private void EnqueueOwnerWork(Action apply, long bytes, int records, Task? prerequisite = null)
        => this.ObservePublicationFailure(this.publications.Enqueue(() =>
        {
            apply();
            return true;
        }, bytes, records, prerequisite: prerequisite));

    private Task ObservePublicationFailure(Task publication)
    {
        var cancellation = this.FaultObservations is null ? default : this.commandAdmissionCancellation.Token;
        return publication.ContinueWith(failed =>
            {
                _ = failed.Exception;
                this.FaultObservations?.Enqueue(new(
                    "lease-ordered-publication", failed.Exception!, this,
                    cancellation, cancellation.IsCancellationRequested,
                    Receipt: failed, Epoch: this.Epoch, SessionId: this.SessionId,
                    OwnershipGeneration: this.OwnershipGeneration,
                    ReceiptStatus: failed.Status));
                lock (this.gate)
                {
                    this.fenced = true;
                    foreach (var state in this.attachments.Values)
                        state.Publisher.AbortUnderLock(failed.Exception!);
                }
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }
}

internal sealed record AttachmentPublisherLifetimeHooks
{
    internal Action<bool>? AfterDeliveryAborted { get; init; }
    internal Action? AfterQueueCompletedBeforeAbortCancellation { get; init; }
    internal Action? BeforeCancellationDisposed { get; init; }
}

internal sealed class RemoteAgentAttachmentLease : IAsyncDisposable
{
    private readonly RemoteAgentSessionLease owner;
    private readonly string token;
    private readonly long generation;
    private int disposed;
    private int transportLost;
    private CancellationTokenSource? receiveCancellation;
    private Task? receiveTask;
    private readonly object displayGate = new();
    private readonly Dictionary<Guid, DisplayRead> displayReads = [];

    internal async Task<bool> CancelDisplayReadAsync(
        string snapshotId, Guid commandId, CancellationToken cancellationToken)
    {
        DisplayRead? read;
        lock (this.displayGate)
        {
            if (!this.displayReads.TryGetValue(commandId, out read)) return false;
            if (read.SnapshotId != snapshotId)
                throw new ArgumentException("The read belongs to another display snapshot.", nameof(snapshotId));
        }
        await read.CancelAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task RunDisplayReadAsync(
        Func<AgentSessionCommand, CancellationToken, ValueTask> handleAsync,
        DisplayHistoryCommand command,
        DisplayRead read)
    {
        try { await handleAsync(command, read.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (read.Token.IsCancellationRequested) { }
        finally
        {
            try { await read.CompleteAsync().ConfigureAwait(false); }
            finally { lock (this.displayGate) this.displayReads.Remove(command.CommandId); }
        }
    }

    private sealed class DisplayRead
    {
        private readonly object gate = new();
        private readonly CancellationTokenSource cancellation;
        private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? cancelling;
        private bool completed;
        internal string SnapshotId { get; }
        internal CancellationToken Token { get; }
        internal DisplayRead(string snapshotId, CancellationToken cancellationToken)
        {
            this.SnapshotId = snapshotId;
            this.cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            this.Token = this.cancellation.Token;
        }
        internal Task CancelAsync()
        {
            lock (this.gate)
                if (!this.completed) this.cancelling ??= this.cancellation.CancelAsync();
            return this.drained.Task;
        }
        internal async Task CompleteAsync()
        {
            Task callbacks;
            lock (this.gate)
            {
                this.completed = true;
                callbacks = this.cancelling ?? Task.CompletedTask;
            }
            try
            {
                await callbacks.ConfigureAwait(false);
                this.cancellation.Dispose();
                this.drained.TrySetResult();
            }
            catch (Exception error)
            {
                this.cancellation.Dispose();
                this.drained.TrySetException(error);
                _ = this.drained.Task.Exception;
                throw;
            }
        }
    }

    internal RemoteAgentAttachmentLease(
        RemoteAgentSessionLease owner, string token, long generation, ProtocolReplayCursor? cursor)
    {
        this.owner = owner;
        this.token = token;
        this.generation = generation;
        this.Cursor = cursor ?? new ProtocolReplayCursor { Epoch = owner.Epoch, Sequence = owner.Replay.HighWaterMark };
    }

    internal ProtocolReplayCursor Cursor { get; }
    internal AgentSessionServerFrame ProjectFrame(AgentSessionServerFrame frame)
        => this.owner.ProjectFrameForAttachment(this.token, this.generation, frame);
    internal Task Released => this.owner.GetReleaseTask(this.token, this.generation);

    internal ValueTask PublishAsync(
        AgentSessionServerEvent value,
        Guid correlationId,
        CancellationToken ct = default)
        => this.owner.PublishToAttachmentAsync(
            this.token,
            this.generation,
            value,
            correlationId,
            ct);

    internal void EnsureConnected()
        => this.owner.EnsureConnected(this.token, this.generation);

    internal string AttachmentToken => this.token;
    internal long Generation => this.generation;
    internal void InitialWritesCompleted() => this.owner.InitialWritesCompleted(this.token, this.generation);

    internal ValueTask<bool> ActivateAsync(CancellationToken ct = default)
        => this.owner.ActivateAttachmentAsync(this.token, this.generation, ct);

    internal ValueTask AbortOpenAsync(Exception? error = null)
        => this.owner.AbortOpenAsync(this.token, this.generation, error);

    internal ValueTask MarkTransportLostAsync()
    {
        Volatile.Write(ref this.transportLost, 1);
        return this.owner.MarkTransportLostAsync(this.token, this.generation);
    }

    internal void StartReceiving(Func<AgentSessionCommand, CancellationToken, ValueTask> handleAsync)
    {
        this.receiveCancellation = new CancellationTokenSource();
        this.receiveTask = this.ReceiveAsync(handleAsync, this.receiveCancellation.Token);
    }

    internal ValueTask ReleaseExplicitlyAsync()
        => this.owner.ReleaseAsync(this.token, this.generation);

    internal ValueTask<bool> TryReleaseIdleAsync(AgentSessionCommand command)
        => this.owner.TryReleaseIdleAsync(this.token, this.generation, command);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 0)
        {
            this.receiveCancellation?.Cancel();
            this.receiveCancellation?.Dispose();
            if (Volatile.Read(ref this.transportLost) == 0)
                await this.owner.ReleaseAsync(this.token, this.generation).ConfigureAwait(false);
            if (this.receiveTask is { } receive) await receive.ConfigureAwait(false);
        }
    }

    private async Task ReceiveAsync(
        Func<AgentSessionCommand, CancellationToken, ValueTask> handleAsync,
        CancellationToken ct)
    {
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            ct,
            this.owner.GetReceiveCancellationToken(this.token, this.generation));
        var receiveToken = linkedCancellation.Token;
        var displayOperations = new HashSet<Task>();
        var displayControls = new HashSet<Task>();
        try
        {
            var channel = this.owner.GetConnectedChannel(this.token, this.generation);
            if (channel is null) return;
            await foreach (var value in channel.Reader.ReadAllAsync(receiveToken).ConfigureAwait(false))
            {
                var command = AgentSessionProtocolCodec.DeserializeCommand(value);
                if (command is DisplayHistoryCommand { Operation: not DisplayHistoryOperation.Release } display)
                {
                    displayOperations.RemoveWhere(task => task.IsCompletedSuccessfully);
                    if (displayOperations.Count >= 64)
                        throw new RemoteAgentProtocolException("Too many concurrent canonical display reads.");
                    // Display I/O must not own this reader while input, steering or cancel arrives.
                    DisplayRead read;
                    lock (this.displayGate)
                    {
                        if (this.displayReads.ContainsKey(display.CommandId))
                            throw new RemoteAgentProtocolException("Duplicate canonical display read identity.");
                        read = new DisplayRead(display.SnapshotId, receiveToken);
                        this.displayReads.Add(display.CommandId, read);
                    }
                    displayOperations.Add(this.RunDisplayReadAsync(handleAsync, display, read));
                }
                else if (command is CancelDisplayReadCommand or ReleaseDisplayRootCommand or ReleaseToolBodyOriginCommand or AcquireHistoryProjectionCommand
                    or DisplayHistoryCommand { Operation: DisplayHistoryOperation.Release })
                {
                    displayControls.RemoveWhere(task => task.IsCompletedSuccessfully);
                    if (displayControls.Count >= 64)
                        throw new RemoteAgentProtocolException("Too many concurrent canonical display cancellations.");
                    displayControls.Add(handleAsync(command, receiveToken).AsTask());
                }
                else await handleAsync(command, receiveToken).ConfigureAwait(false);
            }
            if (!receiveToken.IsCancellationRequested)
                await this.MarkTransportLostAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (receiveToken.IsCancellationRequested) { }
        catch
        {
            await this.MarkTransportLostAsync().ConfigureAwait(false);
        }
        finally
        {
            await linkedCancellation.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(displayOperations.Concat(displayControls)).ConfigureAwait(false); }
            catch (OperationCanceledException) when (receiveToken.IsCancellationRequested) { }
        }
    }
}
