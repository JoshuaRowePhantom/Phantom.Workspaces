using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.Visualization;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

/// <summary>
/// Captures owner-affine collection deltas. One ordered worker owns the ordinary history/running
/// projections and their shared call map; only prepared, bounded batches cross back to the UI.
/// </summary>
public sealed partial class ChatOutputHtmlModel : IDisposable
{
    public const int HistoryChunkSize = 200;
    public const int HistoryVirtualizationThreshold = 2000;
    // High-water marks admit one indivisible delta (or HTML operation) before awaiting.
    // Its necessary payload bytes are not truncated; subsequent producer batches must wait.
    internal const int PendingRecordLimit = 4096;
    internal const long PendingByteLimit = 4 * 1024 * 1024;
    internal const int PublicationOperationLimit = 32;
    internal const long PublicationByteLimit = 64 * 1024;

    private sealed record Work(Action Apply, long Bytes, int Records, object? Key, OwnedInput? Owned = null,
        bool RetiresOwner = false, Work[]? Transaction = null, Task? Prerequisite = null,
        Action? Acknowledge = null, Action<Exception>? Reject = null,
        bool AdmitsToolBodies = false, bool BodyRead = false);
    private sealed record Publication(IEnumerable<ChatOutputPreparedMutation> Parts)
    {
        internal Publication(Action apply, long bytes) : this([new(apply, bytes)]) { }
    }

    private sealed class OwnedCollection<T> : ObservableCollection<T>
    {
        internal OwnedCollection(IEnumerable<T> items) : base(items) { }
        internal void Apply(NotifyCollectionChangedEventArgs delta, T[] replacement)
        {
            switch (delta.Action)
            {
                case NotifyCollectionChangedAction.Reset:
                    this.Items.Clear();
                    foreach (var item in replacement) this.Items.Add(item);
                    break;
                case NotifyCollectionChangedAction.Add:
                    for (var i = 0; i < replacement.Length; i++)
                        this.Items.Insert(delta.NewStartingIndex + i, replacement[i]);
                    break;
                case NotifyCollectionChangedAction.Replace:
                    for (var i = 0; i < replacement.Length; i++)
                        this.Items[delta.NewStartingIndex + i] = replacement[i];
                    break;
                case NotifyCollectionChangedAction.Remove:
                    for (var i = 0; i < delta.OldItems!.Count; i++) this.Items.RemoveAt(delta.OldStartingIndex);
                    break;
                case NotifyCollectionChangedAction.Move:
                    var moved = this.Items[delta.OldStartingIndex];
                    this.Items.RemoveAt(delta.OldStartingIndex);
                    this.Items.Insert(delta.NewStartingIndex, moved);
                    break;
            }
            this.OnCollectionChanged(delta);
        }
    }

    private sealed class PreparedSink(ChatOutputHtmlModel owner, IChatOutputHtmlSink sink, IAgentStatusSink? status)
        : IChatOutputHtmlSink, IAgentStatusSink
    {
        public Task RetirePreparedContentAsync() => sink.RetirePreparedContentAsync();

        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            owner.publications.Add(new(sink.PrepareUpdateParts(path, location, content)));
        }
        public Action PrepareUpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => sink.PrepareUpdateContent(path, location, content);
        public IEnumerable<ChatOutputPreparedMutation> PrepareUpdateParts(string path, ChatOutputUpdateLocation location, string content)
            => sink.PrepareUpdateParts(path, location, content);
        public void RemoveContent(string path)
            => owner.publications.Add(new(sink.PrepareRemoveContent(path), path.Length * 6L));
        public Action PrepareRemoveContent(string path) => sink.PrepareRemoveContent(path);
        public void PatchToolContent(ChatOutputToolContentPatch patch)
        {
            owner.publications.Add(new(sink.PreparePatchParts(patch)));
        }
        public Action PreparePatchToolContent(ChatOutputToolContentPatch patch) => sink.PreparePatchToolContent(patch);
        public IEnumerable<ChatOutputPreparedMutation> PreparePatchParts(ChatOutputToolContentPatch patch)
            => sink.PreparePatchParts(patch);
        public void MoveContent(ChatOutputContentMove move)
            => owner.publications.Add(new(sink.PrepareMoveContent(move), move.EstimatedBytes));
        public Action PrepareMoveContent(ChatOutputContentMove move) => sink.PrepareMoveContent(move);
        public void PatchActivity(ChatOutputActivityPatch patch)
            => owner.publications.Add(new(sink.PrepareActivityParts(patch)));
        public IEnumerable<ChatOutputPreparedMutation> PrepareActivityParts(ChatOutputActivityPatch patch)
            => sink.PrepareActivityParts(patch);
        public void ScrollToBottom()
        {
            if (Dispatcher.UIThread.CheckAccess()) sink.ScrollToBottom();
            else owner.publications.Add(new(sink.ScrollToBottom, 0));
        }
        public void UpdateStatus(AgentStatusField field, string? value)
        {
            if (Dispatcher.UIThread.CheckAccess()) status?.UpdateStatus(field, value);
            else owner.publications.Add(new(() => status?.UpdateStatus(field, value), (value?.Length ?? 0) * 6L));
        }
        // The large-history strategy already dispatches prepared operations in UI batches.
        // Ordinary transformers only record operations; their nested batches are flattened.
        public void BeginBatch() { if (Dispatcher.UIThread.CheckAccess()) sink.BeginBatch(); }
        public void EndBatch() { if (Dispatcher.UIThread.CheckAccess()) sink.EndBatch(); }
        public Task EndBatchAsync()
            => Dispatcher.UIThread.CheckAccess() ? sink.EndBatchAsync() : Task.CompletedTask;
    }

    private sealed class QueuedSink(ChatOutputHtmlModel owner) : IChatOutputHtmlSink
    {
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => owner.EnqueueSinkCommand(new(path, location, content));
        public void RemoveContent(string path) => owner.EnqueueSinkCommand(new(path, null, null));
        public void PatchToolContent(ChatOutputToolContentPatch patch)
            => owner.EnqueueSinkCommand(new(patch.Path, null, null, ToolPatch: patch));
        public void MoveContent(ChatOutputContentMove move)
            => owner.EnqueueSinkCommand(new(move.Path, null, null, Move: move));
        public void PatchActivity(ChatOutputActivityPatch patch)
            => owner.EnqueueSinkCommand(new("chat-root-activity", null, null, Activity: patch));
        public void ScrollToBottom()
            => owner.EnqueueSinkScroll();
        public Task EndBatchAsync() => owner.SinkPublicationsSettled;
    }

    private readonly object gate = new();
    private readonly LinkedList<Work> pending = [];
    private readonly Dictionary<object, LinkedListNode<Work>> replacements = [];
    private readonly List<Publication> publications = [];
    private readonly SemaphoreSlim available = new(0);
    private readonly CancellationTokenSource cancellation = new();
    private CancellationTokenRegistration graphCancellation;
    private readonly IReadOnlyList<AgentChatHistoryItem> sourceHistory;
    private readonly IReadOnlyList<AgentChatRunningItem> sourceRunning;
    private readonly Dictionary<AgentChatRunningItem, AgentChatRunningItem> runningCopies = [];
    private readonly Dictionary<AgentChatRunningItem, RunningCapture> runningCaptures = [];
    private sealed record LocalItemIdentity(object Identity);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<AgentChatHistoryItem, LocalItemIdentity> localItemIdentities = new();
    internal long CapturedRunningInputBytes { get; private set; }
    internal long CapturedRunningInputRows { get; private set; }
    private readonly Dictionary<AgentChatRunningItem, NotifyCollectionChangedEventHandler> runningHandlers = [];
    private readonly Dictionary<AgentChatRunningItem, Action<AgentChatMessageCollection, RunningDeltaEnvelope>> runningDeltaHandlers = [];
    private readonly IChatOutputHtmlSink sink;
    private readonly Func<bool> isCurrent;
    private readonly Func<bool> reasoningSource;
    private readonly Func<Task>? populationSource;
    private readonly Task worker;
    private readonly TaskCompletionSource<Exception?> failureNotification =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IDisposable? capacitySubscription;
    private RunningSubAgentsHtmlTransformer? subAgentsTransformer;
    private TaskCompletionSource idle = NewCompletion();
    private TaskCompletionSource capacity = NewCompletion();
    private TaskCompletionSource queueChanged = NewCompletion();
    private ChatOutputHtmlProjectionState? state;
    private VirtualChatHistoryProjection? graphOwner;
    private OwnedCollection<AgentChatHistoryItem>? history;
    private OwnedCollection<AgentChatRunningItem>? running;
    private bool reasoning;
    private Task population = Task.CompletedTask;
    private Task sinkPublications = Task.CompletedTask;
    private long pendingSinkBytes;
    private int pendingSinkRecords;
    private long outstandingBytes;
    private int outstandingRecords;
    private readonly ProjectionOwnershipAccounting ownership = new();
    // Bytes here are the existing conservative graph cost, not serialized wire UTF-8.
    internal ProjectionOwnershipSnapshot Ownership => this.ownership.Snapshot;
    private int disposed;
    private Exception? failure;
    internal int MaximumUiOperations { get; private set; }
    internal long MaximumUiBytes { get; private set; }
    internal int PendingRecords { get { lock (this.gate) return this.outstandingRecords; } }
    internal long PendingBytes { get { lock (this.gate) return this.outstandingBytes; } }
    internal int PendingSinkRecords { get { lock (this.gate) return this.pendingSinkRecords; } }
    internal long PendingSinkBytes { get { lock (this.gate) return this.pendingSinkBytes; } }

    public ChatOutputHtmlModel(
        IReadOnlyList<AgentChatHistoryItem> historyItems,
        IReadOnlyList<AgentChatRunningItem> runningItems,
        Func<bool> isReasoningVisible,
        IChatOutputHtmlSink sink,
        IToolVisualizerFactory? toolFactory = null,
        IAgentStatusSink? statusSink = null,
        Func<string, string?>? resolveSubAgentId = null,
        IReadOnlyList<IRunningSubAgentDisplay>? subAgents = null,
        IReadOnlyList<IRunningSubAgent>? ancestors = null,
        Action? beforeDispatchHistoryChunk = null,
        IRunningSubAgentDisplay? parentAgent = null,
        Func<Task>? historyPopulation = null)
        : this(Guid.NewGuid().ToString("N"), static () => true, historyItems, runningItems,
            isReasoningVisible, sink, toolFactory, statusSink, resolveSubAgentId, subAgents,
            ancestors, beforeDispatchHistoryChunk, parentAgent, historyPopulation) { }

    internal ChatOutputHtmlModel(
        string generationId, Func<bool> isCurrentGeneration,
        IReadOnlyList<AgentChatHistoryItem> historyItems,
        IReadOnlyList<AgentChatRunningItem> runningItems,
        Func<bool> isReasoningVisible, IChatOutputHtmlSink sink,
        IToolVisualizerFactory? toolFactory = null,
        IAgentStatusSink? statusSink = null,
        Func<string, string?>? resolveSubAgentId = null,
        IReadOnlyList<IRunningSubAgentDisplay>? subAgents = null,
        IReadOnlyList<IRunningSubAgent>? ancestors = null,
        Action? beforeDispatchHistoryChunk = null,
        IRunningSubAgentDisplay? parentAgent = null,
        Func<Task>? historyPopulation = null,
        IAgentChatPresentationSource? displaySource = null,
        Func<Task>? beforeDisplayBaseline = null, bool deferLiveToolFormatting = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(generationId);
        ArgumentNullException.ThrowIfNull(isCurrentGeneration);
        ArgumentNullException.ThrowIfNull(historyItems);
        ArgumentNullException.ThrowIfNull(runningItems);
        ArgumentNullException.ThrowIfNull(isReasoningVisible);
        ArgumentNullException.ThrowIfNull(sink);
        this.GenerationId = generationId;
        if (deferLiveToolFormatting) this.liveToolDisclosure = new();
        this.idle.TrySetResult();
        this.isCurrent = isCurrentGeneration;
        this.sourceHistory = historyItems;
        this.sourceRunning = runningItems;
        this.reasoningSource = isReasoningVisible;
        this.populationSource = historyPopulation;
        this.reasoning = isReasoningVisible();
        this.population = historyPopulation?.Invoke() ?? Task.CompletedTask;
        this.sink = new GenerationBoundChatOutputSink(sink, statusSink, () => this.IsActive);
        this.beforeDisplayBaseline = beforeDisplayBaseline;
        if (displaySource is not null) this.InitializeLocalToolBodies(displaySource);
        var preparedSink = new PreparedSink(this, this.sink, statusSink);
        var baseline = VirtualChatHistoryProjection.Capture(historyItems);
        var runningBaseline = runningItems.Select(this.CaptureRunning).ToArray();
        if (historyItems is INotifyCollectionChanged changed) changed.CollectionChanged += this.HistoryChanged;
        if (runningItems is INotifyCollectionChanged runs) runs.CollectionChanged += this.RunningChanged;
        this.SyncRunningSubscriptions();
        if (historyItems is IAgentChatHistoryProjectionSource source)
            this.capacitySubscription = source.RegisterProjectionCapacity(this.WaitForProjectionCapacityAsync);
        this.Enqueue(() =>
        {
            foreach (var item in baseline) VirtualChatHistoryProjection.PrepareFrozenMessage(item);
            foreach (var item in runningBaseline) PrepareRunning(item);
            this.history = new(baseline);
            this.running = new(runningBaseline);
            this.state = new(generationId, () => this.IsActive, this.history, this.running,
                () => this.reasoning, preparedSink, toolFactory, preparedSink, resolveSubAgentId,
                beforeDispatchHistoryChunk: beforeDispatchHistoryChunk, historyPopulation: () => this.population);
        }, records: 0, admitsToolBodies: true);
        this.worker = Task.Run(this.RunAsync);
        // Decoration credits wait for the initialized worker and its initial publication.
        if (subAgents is not null)
            this.AttachSessionDecorations(subAgents, ancestors ?? [], parentAgent);
        else if (ancestors is not null)
            this.PublishAncestorLinks(ancestors);
        this.historyLoaded = displaySource is null
            ? this.LoadedAsync() : this.LoadedFromSourceAsync(displaySource);
    }

    internal string GenerationId { get; }
    internal Task<Exception?> FailureNotification => this.failureNotification.Task;
    private readonly Task historyLoaded;
    private Task? sourceHistoryLoaded;
    private Task? sourceHistoryHydration;
    internal Task HistoryLoaded
    {
        get
        {
            lock (this.gate)
            {
                if (this.displayAttachment is null) return this.historyLoaded;
                var hydration = this.DisplayHistoryHydrated;
                if (!ReferenceEquals(this.sourceHistoryHydration, hydration))
                {
                    this.sourceHistoryHydration = hydration;
                    this.sourceHistoryLoaded = this.LoadedAfterDisplayAttachmentAsync(
                        this.displayAttachment, hydration);
                }
                return this.sourceHistoryLoaded!;
            }
        }
    }
    internal int LogicalHistoryCount => this.state?.LogicalHistoryCount ?? this.sourceHistory.Count;
    internal long HistoryMetadataVisits => this.state?.HistoryMetadataVisits ?? 0;
    internal long HistorySourceSearchVisits => this.state?.VirtualOwner?.SourceSearchVisits ?? 0;
    internal long HistorySourceGroupMutationVisits => this.state?.VirtualOwner?.SourceGroupMutationVisits ?? 0;
    internal long HistorySourceOrdinalMutationVisits => this.state?.VirtualOwner?.SourceOrdinalMutationVisits ?? 0;
    internal long HistoryFullFragmentCharacters => this.state?.HistoryFullFragmentCharacters ?? 0;
    internal long HistoryGroupSummaryCharacters => this.state?.HistoryGroupSummaryCharacters ?? 0;
    internal IReadOnlyList<RenderSlot> HistorySlots => this.IsActive ? this.state?.HistorySlots ?? [] : [];
    internal IReadOnlyDictionary<string, RenderSlot> SharedSlotByCallId
        => this.state?.SharedSlotByCallId ?? new Dictionary<string, RenderSlot>();
    internal IReadOnlyList<RunningChatItemHtmlModel> RunningModels => this.state?.RunningModels ?? [];
    internal int CapturedRunningIdentityCount => this.runningCaptures.Values.Sum(capture => capture.Count);
    internal long CapturedRunningDeltaContents { get; private set; }
    internal Task HistoryProjectionSettled => this.SettledAsync();
    internal Task GraphRetirement => this.graphOwner?.Settled ?? Task.CompletedTask;
    internal Task SinkPublicationsSettled => this.sinkPublications;

    internal void EnqueueSinkCommand(SinkCommand command)
        => this.EnqueueSinkPublication(() => this.publications.Add(new(command.PrepareParts(this.sink))),
            command.EstimatedBytes);

    internal void EnqueueSinkScroll()
        => this.EnqueueSinkPublication(() => this.publications.Add(new(this.sink.ScrollToBottom, 0)), 0);

    private void EnqueueSinkPublication(Action record, long bytes)
    {
        lock (this.gate)
        {
            if (this.failure is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            this.cancellation.Token.ThrowIfCancellationRequested();
            var preceding = this.sinkPublications;
            // A synchronous producer cannot await capacity. Reserve its waiting payload
            // before creating the task chain, or reject it explicitly without losing accepted work.
            if (this.pendingSinkRecords >= PendingRecordLimit ||
                bytes > PendingByteLimit - this.pendingSinkBytes)
                throw new InvalidOperationException(
                    "Chat output synchronous publication capacity exceeded. Await retirement or acquire an asynchronous publication before producing oversized content.");
            this.pendingSinkRecords++;
            this.pendingSinkBytes += bytes;
            this.sinkPublications = PublishAsync(preceding);
            ProjectionCompletion.ObserveFault(this.sinkPublications);
        }
        async Task PublishAsync(Task previous)
        {
            var reserved = true;
            void ReleaseReservation()
            {
                lock (this.gate)
                {
                    this.pendingSinkRecords--;
                    this.pendingSinkBytes -= bytes;
                    reserved = false;
                }
            }
            try
            {
                await previous.ConfigureAwait(false);
                var completion = NewCompletion();
                using var registration = this.cancellation.Token.Register(
                    () => completion.TrySetCanceled(this.cancellation.Token));
                while (true)
                {
                    Task capacity;
                    lock (this.gate)
                    {
                        if (this.failure is { } failure)
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
                        this.cancellation.Token.ThrowIfCancellationRequested();
                        if (!this.IsActive) return;
                        if (this.outstandingBytes < PendingByteLimit && this.outstandingRecords < PendingRecordLimit)
                        {
                            this.Enqueue(record, bytes, acknowledge: () => completion.TrySetResult(),
                                reject: error => completion.TrySetException(error));
                            break;
                        }
                        capacity = this.capacity.Task;
                    }
                    await capacity.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
                }
                await completion.Task.ConfigureAwait(false);
            }
            finally { if (reserved) ReleaseReservation(); }
        }
    }

    internal void AttachSessionDecorations(IReadOnlyList<IRunningSubAgentDisplay> subAgents,
        IReadOnlyList<IRunningSubAgent> ancestors, IRunningSubAgentDisplay? parent)
    {
        if (!this.IsActive) return;
        if (this.subAgentsTransformer is not null)
            throw new InvalidOperationException("The output already owns its session decorations.");
        this.subAgentsTransformer = new(subAgents, ancestors, new QueuedSink(this), parent,
            capture => ProjectionCompletion.ObserveFault(this.PublishDecorationsAsync(capture)));
        this.PublishAncestorLinks(ancestors);
    }

    private void PublishAncestorLinks(IReadOnlyList<IRunningSubAgent> ancestors)
    {
        if (ancestors.Count <= 1) return;
        ProjectionCompletion.ObserveFault(this.PublishDecorationsAsync(() =>
        {
            var links = ancestors.Select((agent, index) => new AncestorLinkHtmlModel(
                agent.AgentId, agent.DisplayName, index == 0, index == ancestors.Count - 1)).ToArray();
            return sink => sink.UpdateContent("history-ancestor-links", ChatOutputUpdateLocation.Append,
                ChatOutputHtmlRenderer.RenderAncestorLinks(links));
        }));
    }

    internal void ReplaceSessionDecorations(IReadOnlyList<IRunningSubAgentDisplay> subAgents,
        IReadOnlyList<IRunningSubAgent> ancestors, IRunningSubAgentDisplay? parent)
    {
        this.subAgentsTransformer?.Dispose();
        this.subAgentsTransformer = null;
        this.AttachSessionDecorations(subAgents, ancestors, parent);
    }

    private async Task LoadedAsync()
    {
        await this.DrainOwnerAsync().ConfigureAwait(false);
        if (this.state is { } current) await current.HistoryLoaded.ConfigureAwait(false);
    }

    private Task LoadedFromSourceAsync(IAgentChatPresentationSource source)
    {
        _ = this.AttachDisplayHistoryAsync(source);
        return this.HistoryLoaded;
    }

    private async Task LoadedAfterDisplayAttachmentAsync(Task attachment, Task hydration)
    {
        await attachment.ConfigureAwait(false);
        await hydration.ConfigureAwait(false);
        await this.population.ConfigureAwait(false);
        await this.LoadedAsync().ConfigureAwait(false);
    }

    private async Task SettledAsync()
    {
        await this.worker.ConfigureAwait(false);
        if (this.state is { } current) await current.HistoryProjectionSettled.ConfigureAwait(false);
    }

    internal async Task DrainHistoryAsync()
    {
        await this.DrainOwnerAsync().ConfigureAwait(false);
        if (this.state is { } current) await current.DrainHistoryAsync().ConfigureAwait(false);
        await this.DrainOwnerAsync().ConfigureAwait(false);
    }

    internal async Task DrainHistoryInputAsync()
    {
        await this.DrainOwnerAsync().ConfigureAwait(false);
        if (this.state is { } current) await current.DrainHistoryInputAsync().ConfigureAwait(false);
    }

    internal async Task NavigateHistoryAsync(int index)
    {
        await this.DrainOwnerAsync().ConfigureAwait(false);
        if (this.state is { } current) await current.NavigateHistoryAsync(index).ConfigureAwait(false);
    }

    internal Task ViewportHistoryAsync(int ordinal, long request, string[] retained, string catalogue)
        => this.state?.ViewportHistoryAsync(ordinal, request, retained, catalogue)
            ?? Task.FromException(new InvalidOperationException("The history viewport is not initialized."));

    internal async Task<int> FindHistoryAsync(string text, int start, bool metadataOnly = false)
    {
        await this.DrainOwnerAsync().ConfigureAwait(false);
        return this.state is { } current ? await current.FindHistoryAsync(text, start, metadataOnly).ConfigureAwait(false) : -1;
    }

    public void Refresh()
    {
        if (!this.IsActive) return;
        var value = this.reasoningSource();
        this.Enqueue(() => { this.reasoning = value; this.state?.Refresh(); });
    }

    public void NotifyInsertionFailed(string failedPath)
    {
        lock (this.gate)
        {
            if (!this.IsActive) return;
            this.EnqueueInsertionFailure(failedPath);
        }
    }

    // Create the captured publication only after admitting a callback from a live owner.
    private void EnqueueInsertionFailure(string failedPath)
        => this.EnqueueSinkPublication(() => this.state?.NotifyInsertionFailed(failedPath), failedPath.Length * 6L);

    public Task WaitForProjectionCapacityAsync()
        => this.WaitForOutputCapacityAsync(includeToolVersions: true);

    private Task WaitForOutputCapacityAsync(bool includeToolVersions)
    {
        Task capacity;
        lock (this.gate)
        {
            if (this.failure is { } error) return Task.FromException(error);
            capacity = Task.WhenAll(
                this.outstandingBytes >= PendingByteLimit || this.outstandingRecords >= PendingRecordLimit
                    ? this.capacity.Task : Task.CompletedTask,
                this.state?.ProjectionCapacityAvailable() ?? Task.CompletedTask,
                includeToolVersions ? this.localToolBodies?.CapacityAsync() ?? Task.CompletedTask : Task.CompletedTask);
        }
        if (!capacity.IsCompleted) this.ProjectionBackpressureObserved?.Invoke();
        return capacity;
    }

    internal Action? ProjectionBackpressureObserved { get; set; }

    private Task DrainOwnerAsync()
    {
        lock (this.gate) return Task.WhenAll(this.idle.Task, this.sinkPublications);
    }

    private sealed class RunningCapture
    {
        private sealed class Entry
        {
            internal int Count;
        }

        private readonly Dictionary<AgentChatHistoryItem, Entry> active = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<AgentChatHistoryItem> retired = new(ReferenceEqualityComparer.Instance);
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<AgentChatHistoryItem, Entry> identities = new();
        internal int Count => this.active.Count;

        internal void Retire()
        {
            this.active.Clear();
            this.retired.Clear();
        }

        internal object Identity(AgentChatHistoryItem item)
            => this.identities.TryGetValue(item, out var identity) ? identity : item;

        internal AgentChatHistoryItem Freeze(AgentChatHistoryItem item)
        {
            if (!this.active.TryGetValue(item, out var identity))
                this.active.Add(item, identity = new Entry());
            identity.Count++;
            var frozen = VirtualChatHistoryProjection.Freeze(item);
            this.identities.Add(frozen, identity);
            return frozen;
        }

        internal void BeginChange(NotifyCollectionChangedEventArgs change)
        {
            if (change.Action != NotifyCollectionChangedAction.Reset) return;
            foreach (var (item, identity) in this.active)
            {
                identity.Count = 0;
                this.retired.Add(item);
            }
        }

        internal void EndChange(NotifyCollectionChangedEventArgs change)
        {
            if (change.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace)
                foreach (AgentChatHistoryItem item in change.OldItems!)
                    // Owned delta rows have no whole-message source-reference capture entry.
                    if (this.active.TryGetValue(item, out var identity) && --identity.Count == 0)
                        this.retired.Add(item);
            // A later range in the same owner transaction can reintroduce a moved occurrence.
            if (!AgentChatProjectionBatch.TryCapture(this, true, _ => this.Prune()))
                this.Prune();
        }

        private void Prune()
        {
            foreach (var item in this.retired)
                if (this.active[item].Count == 0) this.active.Remove(item);
            this.retired.Clear();
        }
    }

    private AgentChatRunningItem CaptureRunning(AgentChatRunningItem original)
    {
        if (original is null) return null!;
        if (this.runningCopies.TryGetValue(original, out var copy)) return copy;
        var capture = new RunningCapture();
        copy = new() { AssistantRunId = original.AssistantRunId, PresentationOwnerId = original.PresentationOwnerId };
        copy.OwnedItems.ItemIdentity = item => this.localItemIdentities.TryGetValue(item, out var identity)
            ? identity.Identity : capture.Identity(item);
        var frozen = original.Items.Select(capture.Freeze).ToArray();
        this.CapturedRunningInputRows += frozen.Length;
        this.CapturedRunningInputBytes += frozen.Sum(VirtualChatHistoryProjection.EstimateCapturedMessageBytes);
        copy.OwnedItems.Apply(new(NotifyCollectionChangedAction.Reset), frozen,
            original.OwnedItems.CaptureTokens(), original.OwnedItems.Revision);
        this.runningCopies.Add(original, copy);
        this.runningCaptures.Add(original, capture);
        return copy;
    }

    private void HistoryChanged(object? sender, NotifyCollectionChangedEventArgs change)
    {
        if (!this.IsActive) return;
        var population = this.populationSource?.Invoke() ?? Task.CompletedTask;
        var (delta, items, bytes) = Capture(change, this.sourceHistory);
        if (change is AgentChatHistoryPromotionEventArgs promotion)
            delta = new AgentChatHistoryPromotionEventArgs(items, change.NewStartingIndex,
                promotion.Promotions.Select(ticket => ticket is null ? null :
                    (ticket with { Owner = this.runningCopies[ticket.Owner] }).Capture()).ToArray());
        this.Enqueue(() =>
        {
            this.population = population;
            foreach (var item in items) VirtualChatHistoryProjection.PrepareFrozenMessage(item);
            this.history!.Apply(delta, items);
        }, bytes, Math.Max(1, items.Length + (change.OldItems?.Count ?? 0)),
            PresentationReplacementKey(this.sourceHistory, change),
            retiresOwner: change is AgentChatHistoryPromotionEventArgs);
    }

    private void RunningChanged(object? sender, NotifyCollectionChangedEventArgs change)
    {
        if (!this.IsActive) return;
        var originals = change.Action == NotifyCollectionChangedAction.Reset
            ? this.sourceRunning.ToArray()
            : change.NewItems?.Cast<AgentChatRunningItem>().ToArray() ?? [];
        var newRuns = originals.Where(item => item is not null && !this.runningCopies.ContainsKey(item)).ToArray();
        var incoming = originals.Select(this.CaptureRunning).ToArray();
        // Newly captured copies are not reachable by the worker until this delta is queued.
        var bytes = newRuns.Sum(item => this.runningCopies[item].Items.Sum(
            VirtualChatHistoryProjection.EstimateCapturedMessageBytes));
        var records = newRuns.Sum(item => this.runningCopies[item].Items.Count) +
            incoming.Length + (change.OldItems?.Count ?? 0);
        var oldCopies = change.OldItems?.Cast<AgentChatRunningItem>()
            .Select(item => item is null ? null! : this.runningCopies[item]).ToArray();
        var delta = CopyDelta(change, incoming, oldCopies);
        var newCopies = newRuns.Select(item => this.runningCopies[item]).ToArray();
        this.SyncRunningSubscriptions();
        this.Enqueue(() =>
        {
            var resetOwners = change.Action == NotifyCollectionChangedAction.Reset
                ? this.running!.Where(item => !incoming.Contains(item)).ToArray() : [];
            foreach (var item in newCopies) PrepareRunning(item);
            this.running!.Apply(delta, incoming);
            if (this.localToolBodies is { } local)
                foreach (var old in (oldCopies ?? []).Concat(resetOwners))
                    if (old is not null && !this.running.Contains(old)) local.RemoveOwner(old.PresentationOwnerId);
        }, bytes, Math.Max(1, records), retiresOwner: change.Action is NotifyCollectionChangedAction.Remove or
            NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Reset,
            admitsToolBodies: true);
    }

    private void SyncRunningSubscriptions()
    {
        foreach (var old in this.runningHandlers.Keys.Except(this.sourceRunning).ToArray())
        {
            old.Items.CollectionChanged -= this.runningHandlers[old];
            old.OwnedItems.DeltasApplied -= this.runningDeltaHandlers[old];
            this.runningHandlers.Remove(old);
            this.runningDeltaHandlers.Remove(old);
            this.runningCopies.Remove(old);
            this.runningCaptures[old].Retire();
            this.runningCaptures.Remove(old);
        }
        foreach (var item in this.sourceRunning)
        {
            if (item is null) continue;
            if (this.runningHandlers.ContainsKey(item)) continue;
            var copy = this.CaptureRunning(item);
            var capture = this.runningCaptures[item];
            long semanticFenceRevision = -1;
            void Changed(object? sender, NotifyCollectionChangedEventArgs change)
            {
                if (!this.IsActive || !this.runningCaptures.TryGetValue(item, out var current) ||
                    !ReferenceEquals(current, capture)) return;
                if (item.OwnedItems.ApplyingDelta is not null)
                {
                    if (change.Action == NotifyCollectionChangedAction.Replace &&
                        change.OldItems is { Count: 1 } oldItems && change.NewItems is { Count: 1 } newItems)
                    {
                        var previous = (AgentChatHistoryItem)oldItems[0]!;
                        var currentItem = (AgentChatHistoryItem)newItems[0]!;
                        if (!SameMetadata(previous, currentItem) ||
                            item.OwnedItems.ApplyingChange!.Contents.Any(content => content.Kind != RunningContentChangeKind.Replace) ||
                            item.OwnedItems.ApplyingChange!.Contents.Any(content =>
                                content.Kind == RunningContentChangeKind.Replace &&
                                !SameContentKind(previous.Contents[content.Index], content.OwnedValue)))
                            semanticFenceRevision = item.OwnedItems.ApplyingDelta.Revision;
                    }
                    capture.EndChange(change);
                    return;
                }
                capture.BeginChange(change);
                var (delta, incoming, bytes) = Capture(change, item.Items, capture.Freeze);
                this.CapturedRunningInputRows += incoming.Length;
                this.CapturedRunningInputBytes += bytes;
                capture.EndChange(change);
                var tokens = incoming.Length == 0 ? [] : item.OwnedItems.CaptureTokens(
                    change.Action == NotifyCollectionChangedAction.Reset ? 0 : change.NewStartingIndex, incoming.Length);
                var revision = item.OwnedItems.Revision;
                var runId = item.AssistantRunId;
                this.Enqueue(() =>
                {
                    if (copy.AssistantRunId != runId)
                    {
                        copy.AssistantRunId = runId;
                        this.state?.RunningIdentityChanged();
                    }
                    this.ApplyRunning(copy, delta, incoming, tokens, revision);
                }, bytes,
                    Math.Max(1, incoming.Length + (change.OldItems?.Count ?? 0)), PresentationReplacementKey(item, change),
                    admitsToolBodies: true);
            }
            void DeltasApplied(AgentChatMessageCollection sender, RunningDeltaEnvelope envelope)
            {
                if (!this.IsActive || !this.runningCaptures.TryGetValue(item, out var current) ||
                    !ReferenceEquals(current, capture)) return;
                var captured = AgentChatRunningDelta.Capture(envelope);
                var changes = captured.Value.Changes.ToArray();
                for (var index = 0; index < changes.Length; index++)
                    if (envelope.Changes[index] is { IsContentDelta: false, Contents.Count: 0, Item: { } snapshot })
                    {
                        // Explicit snapshot compatibility pays for its full input, not a lost payload.
                        var frozen = VirtualChatHistoryProjection.Freeze(snapshot);
                        captured.Bytes += VirtualChatHistoryProjection.EstimateCapturedMessageBytes(frozen);
                        changes[index] = changes[index] with { Item = frozen, IsContentDelta = false };
                    }
                captured.Value = captured.Value with { Changes = changes };
                this.CapturedRunningInputBytes += captured.Bytes;
                var snapshots = changes.Where(change => !change.IsContentDelta && change.Item is not null)
                    .ToDictionary(change => change.Message, change =>
                        item.OwnedItems.TryCaptureTokens(change.Message, out var tokens) ? tokens!
                            : throw new InvalidDataException("A local snapshot lost its actual content occurrence receipts."));
                this.CapturedRunningDeltaContents += captured.Value.Changes.Sum(change =>
                    change.Contents.Count(content => content.OwnedValue is not null));
                var input = new OwnedInput(copy, item.AssistantRunId, captured.Value, captured.Bytes,
                    semanticFenceRevision == envelope.Revision, snapshots);
                this.Enqueue(() => this.ApplyOwnedInput(input), input.Bytes, input.Records, owned: input,
                    admitsToolBodies: true);
            }
            item.Items.CollectionChanged += Changed;
            item.OwnedItems.DeltasApplied += DeltasApplied;
            this.runningHandlers.Add(item, Changed);
            this.runningDeltaHandlers.Add(item, DeltasApplied);
        }
    }

    private void ApplyRunning(AgentChatRunningItem copy,
        NotifyCollectionChangedEventArgs delta, AgentChatHistoryItem[] incoming,
        IReadOnlyList<RunningMessageTokens> tokens, long revision)
    {
        var items = copy.OwnedItems;
        if (this.localToolBodies is { } local)
        {
            if (delta.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace)
                local.RemoveMessages(copy.PresentationOwnerId, items.CaptureTokens(
                    delta.OldStartingIndex, delta.OldItems!.Count).Select(token => token.Message)
                    .Except(tokens.Select(token => token.Message)));
            incoming = this.ProjectLocalSnapshot(copy, incoming, tokens,
                delta.Action == NotifyCollectionChangedAction.Reset);
        }
        foreach (var item in incoming) VirtualChatHistoryProjection.PrepareFrozenMessage(item);
        delta = delta.Action switch
        {
            NotifyCollectionChangedAction.Add => new(NotifyCollectionChangedAction.Add, incoming, delta.NewStartingIndex),
            NotifyCollectionChangedAction.Replace => new(NotifyCollectionChangedAction.Replace,
                incoming, delta.OldItems!, delta.NewStartingIndex),
            _ => delta,
        };
        items.Apply(delta, incoming, tokens, revision);
    }

    private static AgentChatHistoryItem? PrepareSnapshot(RunningMessageDelta change)
    {
        if (!change.IsContentDelta && change.Item is { } snapshot)
            VirtualChatHistoryProjection.PrepareFrozenMessage(snapshot);
        return change.Item;
    }

    private AgentChatHistoryItem[] ProjectLocalSnapshot(AgentChatRunningItem owner,
        IReadOnlyList<AgentChatHistoryItem> items, IReadOnlyList<RunningMessageTokens> tokens, bool replaceOwner)
    {
        var projected = this.localToolBodies!.ProjectSnapshot(owner.PresentationOwnerId, items, tokens, replaceOwner);
        for (var index = 0; index < projected.Length; index++)
            this.localItemIdentities.Add(projected[index], new(owner.OwnedItems.ItemIdentity!(items[index])));
        return projected;
    }

    private void PrepareRunning(AgentChatRunningItem? item)
    {
        if (item is null) return;
        if (this.localToolBodies is not null)
        {
            var tokens = item.OwnedItems.CaptureTokens();
            var projected = this.ProjectLocalSnapshot(item, item.Items, tokens, true);
            foreach (var message in projected) VirtualChatHistoryProjection.PrepareFrozenMessage(message);
            item.OwnedItems.RestoreBaseline(projected, tokens, item.OwnedItems.Revision);
            return;
        }
        foreach (var message in item.Items) VirtualChatHistoryProjection.PrepareFrozenMessage(message);
    }

    private static (NotifyCollectionChangedEventArgs Delta, AgentChatHistoryItem[] Items, long Bytes) Capture(
        NotifyCollectionChangedEventArgs change, IReadOnlyList<AgentChatHistoryItem> source,
        Func<AgentChatHistoryItem, AgentChatHistoryItem>? freeze = null)
    {
        freeze ??= VirtualChatHistoryProjection.Freeze;
        var items = change.Action == NotifyCollectionChangedAction.Reset
            ? source.Select(freeze).ToArray()
            : change.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Replace
                ? change.NewItems?.Cast<AgentChatHistoryItem>().Select(freeze).ToArray() ?? []
                : [];
        return (CopyDelta(change, items), items,
            items.Sum(VirtualChatHistoryProjection.EstimateCapturedMessageBytes));
    }

    private static NotifyCollectionChangedEventArgs CopyDelta<T>(NotifyCollectionChangedEventArgs change, T[] items,
        T[]? oldItems = null)
    {
        var old = oldItems ?? new T[change.OldItems?.Count ?? 0];
        return change.Action switch
        {
            NotifyCollectionChangedAction.Add => new(change.Action, items, change.NewStartingIndex),
            NotifyCollectionChangedAction.Replace => new(change.Action, items, old, change.NewStartingIndex),
            NotifyCollectionChangedAction.Remove => new(change.Action, old, change.OldStartingIndex),
            NotifyCollectionChangedAction.Move => new(change.Action, old, change.NewStartingIndex, change.OldStartingIndex),
            _ => new(NotifyCollectionChangedAction.Reset),
        };
    }

    private static object? PresentationReplacementKey(object source, NotifyCollectionChangedEventArgs change)
        => change.Action == NotifyCollectionChangedAction.Replace && change.NewItems?.Count == 1 &&
            change.NewItems.Cast<AgentChatHistoryItem>().Concat(change.OldItems!.Cast<AgentChatHistoryItem>())
                .All(item => item.Contents.All(content =>
                    (content.GetType() == typeof(TextContent) || content.GetType() == typeof(TextReasoningContent)) &&
                    content.AdditionalProperties is null && content.Annotations is null))
            ? (source, change.NewStartingIndex) : null;

    internal long AppliedRunningDeltaContents { get; private set; }

    private void Enqueue(Action apply, long bytes = 0, int records = 1, object? key = null, OwnedInput? owned = null,
        bool retiresOwner = false, Task? prerequisite = null, Action? acknowledge = null, Action<Exception>? reject = null,
        bool admitsToolBodies = false, bool bodyRead = false)
    {
        var incoming = new Work(apply, bytes, records, key, owned, retiresOwner,
            Prerequisite: prerequisite, Acknowledge: acknowledge, Reject: reject,
            AdmitsToolBodies: admitsToolBodies, BodyRead: bodyRead);
        if (AgentChatProjectionBatch.TryCapture(this, incoming, captured =>
            {
                var works = captured.ToArray();
                if (works.Length == 0) return;
                if (works.Length == 1)
                {
                    this.EnqueueWork(works[0]);
                    return;
                }
                this.EnqueueWork(new(static () => { }, works.Sum(work => work.Bytes),
                    works.Sum(work => work.Records), null, Transaction: works,
                    AdmitsToolBodies: works.Any(work => work.AdmitsToolBodies)));
            }, coalesce: CoalesceWork,
            measure: work => work.Owned is null ? 0 :
                Math.Max(work.Bytes * PendingRecordLimit, (long)work.Records * PendingByteLimit),
            maximumBufferedCost: PendingByteLimit * PendingRecordLimit,
            deferCostFlush: work => work.Owned is null || !work.Owned.HasChangedContents,
            maximumBufferedValues: PendingRecordLimit,
            countsTowardValueLimit: work => work.Owned is not null)) return;
        this.EnqueueWork(incoming);
    }

    private void EnqueueWork(Work incoming)
    {
        lock (this.gate)
        {
            if (this.failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            if (!this.IsActive) return;
            if (this.pending.Last is { } tail)
            {
                var previous = tail.Value;
                var merged = CoalesceWork(previous, incoming);
                if (merged.Merged)
                {
                    this.outstandingBytes += merged.Value.Bytes - previous.Bytes;
                    this.outstandingRecords += merged.Value.Records - previous.Records;
                    this.ownership.Observe(this.outstandingRecords, this.outstandingBytes);
                    tail.Value = merged.Value;
                    this.ReleaseCapacityIfAvailable();
                    return;
                }
            }
            var bytes = incoming.Bytes;
            var records = incoming.Records;
            var key = incoming.Key;
            if (key is not null && this.replacements.Remove(key, out var prior))
            {
                this.outstandingBytes -= prior.Value.Bytes;
                this.outstandingRecords -= prior.Value.Records;
                this.ownership.Observe(this.outstandingRecords, this.outstandingBytes);
                this.pending.Remove(prior);
            }
            else if (key is null) this.replacements.Clear();
            if (this.outstandingBytes >= PendingByteLimit || this.outstandingRecords >= PendingRecordLimit)
            {
                var error = new InvalidOperationException("Chat output producer exceeded projection capacity. Await WaitForProjectionCapacityAsync between batches.");
                this.failure = error;
                this.idle.TrySetException(error);
                this.capacity.TrySetException(error);
                this.cancellation.Cancel();
                throw error;
            }
            this.outstandingBytes += bytes;
            this.outstandingRecords += records;
            this.ownership.Observe(this.outstandingRecords, this.outstandingBytes);
            if (this.idle.Task.IsCompleted) this.idle = NewCompletion();
            var node = this.pending.AddLast(incoming);
            var changed = this.queueChanged;
            this.queueChanged = NewCompletion();
            changed.TrySetResult();
            if (key is not null) this.replacements[key] = node;
            if (this.pending.Count == 1) this.available.Release();
        }
    }

    private async Task RunAsync()
    {
        ChatOutputLazyToolBody.CurrentDisclosure.Value = this.liveToolDisclosure;
        List<Work> active = [];
        try
        {
            while (true)
            {
                await this.available.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
                while (true)
                {
                    List<Work> batch = [];
                    Task? blocked = null;
                    lock (this.gate)
                    {
                        var records = 0;
                        long bytes = 0;
                        while (this.pending.First is { } node && batch.Count < PublicationOperationLimit)
                        {
                            var work = node.Value;
                            if (work.AdmitsToolBodies && this.localToolBodies?.CapacityAsync() is { IsCompleted: false } bodyCapacity)
                            {
                                if (batch.Count != 0) break;
                                var read = node.Next;
                                while (read is not null && !read.Value.BodyRead) read = read.Next;
                                if (read is null)
                                {
                                    blocked = Task.WhenAny(bodyCapacity, this.queueChanged.Task);
                                    break;
                                }
                                node = read;
                                work = node.Value;
                            }
                            // Recheck the version bank after each actual source publication, not a preselected batch.
                            if (batch.Count > 0 && (work.AdmitsToolBodies || batch.Any(item => item.AdmitsToolBodies))) break;
                            if (batch.Count > 0 && (records + work.Records > 64 ||
                                bytes + work.Bytes > PublicationByteLimit)) break;
                            batch.Add(work);
                            records += work.Records;
                            bytes += work.Bytes;
                            this.pending.Remove(node);
                            if (work.Key is not null && this.replacements.TryGetValue(work.Key, out var indexed) &&
                                ReferenceEquals(indexed, node)) this.replacements.Remove(work.Key);
                        }
                    }
                    if (batch.Count == 0)
                    {
                        if (blocked is null) break;
                        await blocked.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
                        continue;
                    }
                    active = batch;
                    foreach (var work in batch)
                    {
                        this.cancellation.Token.ThrowIfCancellationRequested();
                        if (work.Prerequisite is { } prerequisite)
                            await prerequisite.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
                        if (work.Transaction is { } transaction)
                        {
                            for (var start = 0; start < transaction.Length;)
                            {
                                var first = start++;
                                while (start < transaction.Length && !transaction[start].RetiresOwner) start++;
                                var end = start;
                                for (var index = first; index < end; index++)
                                    if (transaction[index].Prerequisite is { } required)
                                        await required.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
                                await this.ApplyGraphWorkAsync(() =>
                                {
                                    using var scope = AgentChatProjectionBatch.Begin();
                                    for (var index = first; index < end; index++) transaction[index].Apply();
                                }).ConfigureAwait(false);
                                for (var index = first; index < end; index++) transaction[index].Acknowledge?.Invoke();
                            }
                        }
                        else await this.ApplyGraphWorkAsync(work.Apply).ConfigureAwait(false);
                        work.Acknowledge?.Invoke();
                    }
                    lock (this.gate)
                    {
                        this.outstandingBytes -= batch.Sum(work => work.Bytes);
                        this.outstandingRecords -= batch.Sum(work => work.Records);
                        this.ownership.Observe(this.outstandingRecords, this.outstandingBytes);
                        this.ReleaseCapacityIfAvailable();
                        if (this.pending.Count == 0) this.idle.TrySetResult();
                    }

                    batch.Clear();
                    active = [];
                }
            }
        }
        catch (OperationCanceledException) when (this.cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            Work[] rejected;
            lock (this.gate)
            {
                this.failure = error;
                this.idle.TrySetException(error);
                this.capacity.TrySetException(error);
                rejected = [.. active, .. this.pending];
            }
            this.failureNotification.TrySetResult(error);
            void Reject(Work work)
            {
                work.Reject?.Invoke(error);
                foreach (var child in work.Transaction ?? []) Reject(child);
            }
            foreach (var work in rejected) Reject(work);
            throw;
        }
        finally
        {
            List<Exception> cleanupFailures = [];
            async ValueTask RetireAsync(Func<ValueTask> retire)
            {
                try { await retire().ConfigureAwait(false); }
                catch (Exception error)
                {
                    if (!cleanupFailures.Any(existing => ReferenceEquals(existing, error)))
                        cleanupFailures.Add(error);
                }
            }
            if (this.displayAttachment is { } attachment)
                await RetireAsync(() => new(attachment)).ConfigureAwait(false);
            if (this.displayLoad is { } displayLoad)
                await RetireAsync(displayLoad.DisposeAsync).ConfigureAwait(false);
            if (this.displaySubscription is { } subscription)
                await RetireAsync(subscription.DisposeAsync).ConfigureAwait(false);
            if (this.graphOwner is { } actor)
            {
                await RetireAsync(() =>
                {
                    actor.Dispose();
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
                await RetireAsync(() => new(actor.Settled)).ConfigureAwait(false);
            }
            else
                await RetireAsync(() =>
                {
                    this.state?.Dispose();
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
            if (this.toolBodyOwner is null && this.localToolBodyInitialization is { } localInitialization)
                await RetireAsync(async () =>
                {
                    try { this.toolBodyOwner = await localInitialization.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (this.cancellation.IsCancellationRequested) { }
                }).ConfigureAwait(false);
            if (this.toolBodyOwner is { } bodyOwner)
                await RetireAsync(bodyOwner.DisposeAsync).ConfigureAwait(false);
            this.graphCancellation.Dispose();
            this.publications.Clear();
            lock (this.gate)
            {
                this.pending.Clear();
                this.replacements.Clear();
                this.outstandingBytes = 0;
                this.outstandingRecords = 0;
                this.ownership.Observe(0, 0);
                this.idle.TrySetResult();
                this.capacity.TrySetResult();
            }
            if (cleanupFailures.Count > 0)
            {
                if (this.failure is { } primary && !cleanupFailures.Any(error => ReferenceEquals(error, primary)))
                    cleanupFailures.Insert(0, primary);
                var failure = cleanupFailures.Count == 1 ? cleanupFailures[0]
                    : new AggregateException("Chat output retirement failed.", cleanupFailures);
                this.failureNotification.TrySetResult(failure);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            }
            this.failureNotification.TrySetResult(null);
        }
    }

    private async Task ApplyGraphWorkAsync(Action apply)
    {
        if (this.localToolBodyInitialization is { } initialization)
        {
            this.localToolBodies ??= await initialization.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
            this.toolBodyOwner ??= this.localToolBodies;
        }
        LocalAgentToolBodyOwner.Version[] retired = [];
        void Apply()
        {
            apply();
            if (this.localToolBodies is { } local) retired = local.CaptureRetirements();
        }
        if (this.graphOwner is { } actor)
            await actor.ExecuteGraphAsync(Apply).ConfigureAwait(false);
        else
        {
            Apply();
            this.state?.CompleteOwnershipCut();
            await this.PublishAsync().ConfigureAwait(false);
            if (this.state?.VirtualOwner is { } nextOwner)
            {
                this.graphOwner = nextOwner;
                nextOwner.AcquireGraph(this.TakeGraphPublications, () => this.state?.Dispose());
                this.graphCancellation = this.cancellation.Token.Register(
                    static owner => ((VirtualChatHistoryProjection)owner!).Dispose(), nextOwner);
            }
        }
        this.localToolBodies?.Acknowledge(retired);
    }

    private void ReleaseCapacityIfAvailable()
    {
        if (this.outstandingBytes >= PendingByteLimit || this.outstandingRecords >= PendingRecordLimit) return;
        this.capacity.TrySetResult();
        this.capacity = NewCompletion();
    }

    private IReadOnlyList<IEnumerable<ChatOutputPreparedMutation>> TakeGraphPublications()
    {
        var prepared = this.publications.Select(item => item.Parts).ToArray();
        this.publications.Clear();
        return prepared;
    }

    private async Task PublishAsync()
    {
        try
        {
            foreach (var prepared in ChatOutputPreparedMutation.ReadParts(
                this.publications.Select(item => item.Parts), this.cancellation.Token).Chunk(PublicationOperationLimit))
            {
                for (var offset = 0; offset < prepared.Length;)
                {
                    this.cancellation.Token.ThrowIfCancellationRequested();
                    var start = offset;
                    long bytes = 0;
                    while (offset < prepared.Length)
                    {
                        var size = prepared[offset].Bytes;
                        if (offset > start && size > 0 && bytes + size > PublicationByteLimit) break;
                        bytes += size;
                        offset++;
                    }
                    var end = offset;
                    Task? publication = null;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!this.IsActive) return;
                        this.MaximumUiOperations = Math.Max(this.MaximumUiOperations, end - start);
                        this.MaximumUiBytes = Math.Max(this.MaximumUiBytes, bytes);
                        this.sink.BeginBatch();
                        try
                        {
                            for (var index = start; index < end; index++)
                            {
                                if (!this.IsActive) break;
                                prepared[index].Apply();
                            }
                        }
                        finally { publication = this.sink.EndBatchAsync(); }
                    }, DispatcherPriority.Normal, this.cancellation.Token);
                    if (publication is not null)
                        await publication.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
                }
            }
            this.publications.Clear();
        }
        catch (Exception error)
        {
            await ChatOutputPreparedMutation.RetireAfterFailureAsync(this.sink, error).ConfigureAwait(false);
            throw;
        }
    }

    public void Dispose()
    {
        this.executionActivitySubscription?.Dispose();
        this.executionActivitySubscription = null;
        lock (this.gate)
        {
            if (Interlocked.Exchange(ref this.disposed, 1) != 0) return;
        }
        if (this.sourceHistory is INotifyCollectionChanged changed) changed.CollectionChanged -= this.HistoryChanged;
        if (this.sourceRunning is INotifyCollectionChanged running) running.CollectionChanged -= this.RunningChanged;
        foreach (var pair in this.runningHandlers) pair.Key.Items.CollectionChanged -= pair.Value;
        this.runningHandlers.Clear();
        foreach (var pair in this.runningDeltaHandlers) pair.Key.OwnedItems.DeltasApplied -= pair.Value;
        this.runningDeltaHandlers.Clear();
        this.runningCopies.Clear();
        foreach (var capture in this.runningCaptures.Values) capture.Retire();
        this.runningCaptures.Clear();
        this.capacitySubscription?.Dispose();
        this.subAgentsTransformer?.Dispose();
        this.cancellation.Cancel();
    }

    private bool IsActive => Volatile.Read(ref this.disposed) == 0 && this.failure is null && this.isCurrent();
    private static TaskCompletionSource NewCompletion() => ProjectionCompletion.Create();

    internal static ChatOutputHtmlProjectionState.HistoryRenderPlan BuildHistoryRenderPlan(
        IReadOnlyList<AgentChatHistoryItem> snapshot, IChatOutputHtmlSink sink,
        Func<bool> isReasoningVisible, IToolVisualizerFactory? toolFactory = null,
        IAgentStatusSink? statusSink = null, Func<string, string?>? resolveSubAgentId = null,
        Func<string?, bool>? isRunActive = null)
        => ChatOutputHtmlProjectionState.BuildHistoryRenderPlan(snapshot, sink, isReasoningVisible,
            toolFactory, statusSink, resolveSubAgentId, isRunActive);

    internal static string GenerateHistoryChunk(ChatOutputHtmlProjectionState.HistoryRenderPlan plan, int start, int end)
        => ChatOutputHtmlProjectionState.GenerateHistoryChunk(plan, start, end);

    internal static IReadOnlyList<(int Start, int End)> ComputeChunkRanges(IReadOnlyList<AgentChatHistoryItem> snapshot)
        => ChatOutputHtmlProjectionState.ComputeChunkRanges(snapshot);
}
