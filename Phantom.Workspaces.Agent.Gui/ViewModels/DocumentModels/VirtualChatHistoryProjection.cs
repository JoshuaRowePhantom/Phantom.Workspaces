using System.Collections.Specialized;
using System.Text.Json;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.Visualization;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

/// <summary>
/// A generation owns one ordered logical transcript, but only a bounded window of HTML models.
/// Collection capture belongs to the foreground owner; all indexes, models and formatting belong
/// exclusively to the single projection worker. Publication transfers prepared immutable commands.
/// </summary>
internal sealed partial class VirtualChatHistoryProjection : IDisposable
{
    private sealed class Entry(long identity, AgentChatHistoryItem item)
    {
        internal readonly long Identity = identity;
        internal AgentChatHistoryItem Item = item;
        internal int Position;
        internal long Version;
        internal bool RequiresReconcile;
        internal bool Visible;
        internal bool CallsOnly;
        internal int ToolBoundary;
        internal ContiguousToolContext ToolContextBefore;
        internal ContiguousToolContext ToolContextAfter;
        private Group? group;
        internal Group? SourceGroup;
        internal Group? Group
        {
            get => this.SourceGroup is { } source
                ? source.Root.SourceMemberCount == 1 && source.Root.First.Item.AssistantRunId is null &&
                    !source.Root.RetainsNativeBoundary
                    ? null : source.Root
                : this.group;
            set => this.group = value;
        }
        internal Dictionary<string, FunctionResultContent>? Results;
        internal Dictionary<string, FunctionResultContent>? PendingResults;
        internal Entry[]? ResultOwners;
        internal int BarrierAfter;
        internal Entry? RelevantAfter;
        internal RenderSlot? ImportedSlot;
    }

    private sealed class Group(Entry first)
    {
        internal readonly Entry First = first;
        internal Group? Parent;
        internal Group Root => this.Parent is { } parent ? this.Parent = parent.Root : this;
        internal int SourceMemberCount;
        internal readonly HashSet<Entry> SourceMembers = [];
        internal bool RetainsNativeBoundary;
        internal readonly Dictionary<string, (int Position, int Content)> SourceNames = new(StringComparer.Ordinal);
        internal readonly SortedDictionary<(int Position, int Content), string> SourceNameOrder = [];
        internal Entry Earliest = first;
        internal readonly List<string> Names = [];
        internal readonly HashSet<string> KnownNames = new(StringComparer.Ordinal);
        internal int Count;
        internal int EntryCount;
        internal int NameCount => this.SourceMemberCount == 0 ? this.Names.Count : this.SourceNames.Count;
        internal IEnumerable<string> OrderedNames => this.SourceMemberCount == 0 ? this.Names : this.SourceNameOrder.Values;
        internal void Add(Entry entry)
        {
            this.EntryCount++;
            foreach (var call in entry.Item.Contents.OfType<FunctionCallContent>())
            {
                this.Count++;
                if (this.KnownNames.Add(call.Name ?? "")) this.Names.Add(call.Name ?? "");
            }
        }
    }

    private sealed record Change(
        NotifyCollectionChangedAction Action,
        int OldIndex,
        int NewIndex,
        AgentChatHistoryItem[] Items,
        int OldCount,
        long Bytes,
        AgentChatHistoryPromotionEventArgs? Promotion = null,
        Action? GraphAction = null,
        TaskCompletionSource? GraphCompletion = null,
        bool PublicationBarrier = false);

    private sealed record Request(int? Index, string? Search, int SearchStart, TaskCompletionSource<int> Completion,
        bool MetadataOnly = false, AgentDisplayToolPayloadReference? ToolPayload = null,
        bool Viewport = false, long ViewportRequest = 0, string[]? Retained = null,
        string? ViewportCatalogue = null, Entry? ViewportEntry = null);
    private sealed class WindowModel(Entry entry, RenderSlot slot, long version)
    {
        internal readonly Entry Entry = entry;
        internal readonly RenderSlot Slot = slot;
        internal long Version = version;
        internal int? PublishedPosition;
        internal string? PublishedViewport;
    }
    private sealed record RegionChild(string Id, Func<string> Render);
    private sealed record WindowGroup(string Id, string Summary, IReadOnlyList<WindowModel> Members,
        Group Source, int Count, DateTimeOffset? Timestamp, string? ToolOwner);
    private sealed record PreparedOperation(IEnumerable<ChatOutputPreparedMutation> Parts)
    {
        internal PreparedOperation(Action apply, long bytes) : this([new(apply, bytes)]) { }
    }

    private IEnumerable<PreparedOperation> PrepareUpdate(string path, ChatOutputUpdateLocation location, string content)
        => [new(this.sink.PrepareUpdateParts(path, location, content))];

    private sealed class Recorder : IChatOutputHtmlSink, IAgentStatusSink
    {
        internal readonly List<SinkCommand> Commands = [];
        internal readonly List<(AgentStatusField Field, string? Value)> Status = [];
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => this.Commands.Add(new(path, location, content));
        public void RemoveContent(string path) => this.Commands.Add(new(path, null, null));
        public void PatchToolContent(ChatOutputToolContentPatch patch)
            => this.Commands.Add(new(patch.Path, null, null, ToolPatch: patch));
        public void MoveContent(ChatOutputContentMove move)
            => this.Commands.Add(new(move.Path, null, null, Move: move));
        public void ScrollToBottom() { }
        public void UpdateStatus(AgentStatusField field, string? value) => this.Status.Add((field, value));
    }

    private const long CapacityBytes = 4 * 1024 * 1024;
    private const int CapacityRecords = 4096;
    private readonly object gate = new();
    private readonly List<Change> pending = [];
    private readonly List<Request> requests = [];
    private readonly SemaphoreSlim available = new(0);
    private readonly CancellationTokenSource cancellation = new();
    private readonly Func<bool> isCurrent;
    private readonly IChatOutputHtmlSink sink;
    private readonly IAgentStatusSink? status;
    private readonly IToolVisualizerFactory? tools;
    private readonly Func<string, string?>? resolveSubAgent;
    private readonly string generation;
    private readonly DisplayHistoryIndex<Entry> entries = new();
    private readonly DisplayHistoryPositionIndex visiblePositions = new();
    private readonly Dictionary<string, Entry> calls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Entry>> runs = new(StringComparer.Ordinal);
    private readonly Dictionary<long, WindowModel> window = [];
    private readonly Recorder recorder = new();
    private static readonly AsyncLocal<VirtualChatHistoryProjection?> CurrentActor = new();
    private readonly TaskCompletionSource graphAcquired = NewCompletion();
    private readonly Dictionary<int, RenderSlot> stagedAdoptions = [];
    private readonly List<PreparedOperation> positionedAdoptions = [];
    private readonly RenderSlot[] importedSlots;
    private readonly Action<AgentChatHistoryPromotionEventArgs>? promote;
    private Func<IReadOnlyList<IEnumerable<ChatOutputPreparedMutation>>>? takeGraphPublications;
    private Action? retireGraph;
    private bool graphHistoryChanged;
    private readonly Task worker;
    private TaskCompletionSource idle = NewCompletion();
    private TaskCompletionSource inputIdle = NewCompletion();
    private TaskCompletionSource capacity = NewCompletion();
    private Task population = Task.CompletedTask;
    private CancellationTokenSource? populationObservation;
    private bool pendingPublication;
    private Entry? previousRelevant;
    private int visibleBarrier = -1;
    private int requestedIndex = -1;
    private int focusIndex = -1;
    private int count;
    private long nextIdentity;
    private long pendingBytes;
    private int pendingRecords;
    private long metadataVisits;
    private long baseline;
    private bool reasoningVisible;
    private HashSet<string> activeRuns;
    private int disposed;
    private Exception? failure;
    private IReadOnlyList<RenderSlot> publishedSlots = [];
    private bool hasPublished;
    private IReadOnlyList<string> publishedFragments = [];
    private Dictionary<string, WindowGroup> publishedGroups = [];
    private readonly Dictionary<Group, string> publishedGroupIds = [];
    private readonly Queue<long> dirtyOwners = [];
    private readonly HashSet<long> dirtyOwnerIds = [];
    private readonly Queue<Group> dirtyGroups = [];
    private readonly HashSet<Group> dirtyGroupIds = [];
    private int publishedStart;
    private int publishedEnd;
    private int publishedVisibleStart;
    private int publishedVisibleEnd;
    private bool onlyNonStructuralChanges;
    internal long FullFragmentCharacters { get; private set; }
    internal long GroupSummaryCharacters { get; private set; }
    internal long DirtyOwnerVisits { get; private set; }
    private (bool Reasoning, HashSet<string> Runs, bool Force)? pendingVisibility;

    internal VirtualChatHistoryProjection(
        AgentChatHistoryItem[] snapshot,
        string generation,
        Func<bool> isCurrent,
        bool reasoningVisible,
        HashSet<string> activeRuns,
        IChatOutputHtmlSink sink,
        IToolVisualizerFactory? tools,
        IAgentStatusSink? status,
        Func<string, string?>? resolveSubAgent,
        Task population,
        RenderSlot[]? importedSlots = null,
        Action<AgentChatHistoryPromotionEventArgs>? promote = null,
        bool requiresGraphHandoff = false,
        int sourceSnapshotCount = 0,
        bool sourceMode = false)
    {
        this.generation = generation;
        this.isCurrent = isCurrent;
        this.reasoningVisible = reasoningVisible;
        this.activeRuns = activeRuns;
        this.sink = sink;
        this.tools = tools;
        this.status = status;
        this.resolveSubAgent = resolveSubAgent;
        this.importedSlots = importedSlots ?? [];
        this.promote = promote;
        this.sourceSnapshotCount = sourceSnapshotCount;
        this.sourceMode = sourceMode || sourceSnapshotCount != 0;
        if (this.sourceMode) this.entries.EnableSourceOrder();
        if (!requiresGraphHandoff) this.graphAcquired.TrySetResult();
        this.pending.Add(new(NotifyCollectionChangedAction.Reset, -1, -1, snapshot, 0, 0));
        this.Initialized = this.idle.Task;
        this.SetPopulation(population);
        this.worker = Task.Run(this.RunAsync);
        this.available.Release();
    }

    internal Task Initialized { get; }
    internal int Count => Volatile.Read(ref this.count);
    internal long MetadataVisits => Interlocked.Read(ref this.metadataVisits);
    internal IReadOnlyList<RenderSlot> VisibleSlots => this.publishedSlots;
    internal Task Settled => this.worker;

    internal void AcquireGraph(Func<IReadOnlyList<IEnumerable<ChatOutputPreparedMutation>>> takePublications,
        Action retire)
    {
        this.takeGraphPublications = takePublications;
        this.retireGraph = retire;
        this.graphAcquired.TrySetResult();
    }

    internal Task ExecuteGraphAsync(Action apply, bool publicationBarrier = false)
    {
        var completion = NewCompletion();
        lock (this.gate)
        {
            if (this.failure is { } error) return Task.FromException(error);
            if (this.disposed != 0) return Task.FromCanceled(new CancellationToken(true));
            this.pending.Add(new(NotifyCollectionChangedAction.Add, -1, -1, [], 0, 0,
                GraphAction: apply, GraphCompletion: completion, PublicationBarrier: publicationBarrier));
            if (this.idle.Task.IsCompleted) this.idle = NewCompletion();
            this.available.Release();
        }
        return completion.Task;
    }

    internal void StageAdoption(int index, RenderSlot slot, AgentDisplayHistoryMessage? baseline = null)
    {
        if (!ReferenceEquals(CurrentActor.Value, this))
            throw new InvalidOperationException("History adoption must run on its exclusive graph owner.");
        if (baseline is null)
        {
            this.stagedAdoptions.Add(index, slot);
            return;
        }
        if (!this.sourceMode || this.entries.TryGet(index, out _))
            throw new InvalidOperationException("Baseline adoption requires an unhydrated canonical snapshot row.");
        // Classify under the adopted ownership, not as a duplicate of the active run.
        var entry = new Entry(this.nextIdentity++, slot.Model.Source) { Position = index, ImportedSlot = slot };
        this.entries[index] = entry;
        this.sourceOccurrences.Add(entry.Identity, baseline);
        this.RegisterRun(entry);
        this.IndexSourceEntry(entry);
        this.IndexSourceSearch(entry);
        this.ImportSlot(entry, slot);
        this.graphHistoryChanged = true;
    }

    internal void SetPopulation(Task population)
    {
        lock (this.gate)
        {
            if (this.disposed != 0 || ReferenceEquals(this.population, population)) return;
            this.populationObservation?.Cancel();
            this.populationObservation?.Dispose();
            this.populationObservation = null;
            this.population = population;
            if (population.IsCompleted)
                this.ResumePublication(population);
            else
            {
                this.populationObservation = CancellationTokenSource.CreateLinkedTokenSource(this.cancellation.Token);
                _ = population.ContinueWith(_ => this.ResumePublication(population),
                    this.populationObservation.Token, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private void ResumePublication(Task population)
    {
        lock (this.gate)
        {
            if (this.disposed != 0 || !ReferenceEquals(this.population, population)) return;
            var wake = this.pending.Count == 0 && this.requests.Count == 0 &&
                this.pendingVisibility is null && !this.pendingPublication;
            this.pendingPublication = true;
            if (this.idle.Task.IsCompleted) this.idle = NewCompletion();
            if (wake) this.available.Release();
        }
    }

    internal static AgentChatHistoryItem Freeze(AgentChatHistoryItem item)
    {
        var contents = new AIContent[item.Contents.Count];
        for (var index = 0; index < contents.Length; index++)
        {
            var content = item.Contents[index];
            var plain = content.Annotations is null && content.AdditionalProperties is null;
            contents[index] = plain && content.GetType() == typeof(TextContent)
                ? new TextContent(((TextContent)content).Text)
                : plain && content.GetType() == typeof(TextReasoningContent)
                ? new TextReasoningContent(((TextReasoningContent)content).Text)
                : AgentChatPayloadCapture.Capture(content).Value;
        }
        return item with { Contents = contents };
    }


    internal static AgentChatHistoryItem[] Capture(IReadOnlyList<AgentChatHistoryItem> source)
    {
        var items = new AgentChatHistoryItem[source.Count];
        for (var index = 0; index < items.Length; index++) items[index] = Freeze(source[index]);
        return items;
    }

    internal static void PrepareFrozenMessage(AgentChatHistoryItem item)
    {
        var contents = (AIContent[])item.Contents;
        for (var index = 0; index < contents.Length; index++)
            contents[index] = PrepareFrozenContent(contents[index]);
    }

    internal static AIContent PrepareFrozenContent(AIContent content)
    {
        if (content.GetType() == typeof(FunctionCallContent))
        {
            var call = (FunctionCallContent)content;
            var arguments = PrepareArguments(call.Arguments);
            if (!ReferenceEquals(arguments, call.Arguments))
                return new FunctionCallContent(call.CallId, call.Name, arguments)
                {
                    InformationalOnly = call.InformationalOnly,
                    Annotations = call.Annotations,
                    AdditionalProperties = call.AdditionalProperties,
                };
        }
        else if (content.GetType() == typeof(FunctionResultContent))
        {
            var result = (FunctionResultContent)content;
            var value = PrepareValue(result.Result);
            if (!ReferenceEquals(value, result.Result))
                return new FunctionResultContent(result.CallId, value)
                {
                    Annotations = result.Annotations,
                    AdditionalProperties = result.AdditionalProperties,
                };
        }
        return content;
    }

    private static IDictionary<string, object?>? PrepareArguments(IDictionary<string, object?>? arguments)
    {
        if (arguments is null) return null;
        Dictionary<string, object?>? prepared = null;
        foreach (var pair in arguments)
        {
            var value = PrepareValue(pair.Value);
            if (ReferenceEquals(value, pair.Value)) continue;
            prepared ??= new Dictionary<string, object?>(arguments,
                arguments is Dictionary<string, object?> dictionary ? dictionary.Comparer : StringComparer.Ordinal);
            prepared[pair.Key] = value;
        }
        return prepared ?? arguments;
    }

    private static object? PrepareValue(object? value)
    {
        switch (value)
        {
            case null or string or bool or char or byte or sbyte or short or ushort or int or uint or long or ulong or
                float or double or decimal or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or Guid or Uri or Enum or JsonElement:
                return value;
            case IDictionary<string, object?> dictionary:
                return PrepareArguments(dictionary);
            case object?[] values:
                object?[]? prepared = null;
                for (var index = 0; index < values.Length; index++)
                {
                    var item = PrepareValue(values[index]);
                    if (ReferenceEquals(item, values[index])) continue;
                    prepared ??= (object?[])values.Clone();
                    prepared[index] = item;
                }
                return prepared ?? values;
            case IList<object?> values:
                return values.Select(PrepareValue).ToArray();
            default:
                try { return JsonSerializer.SerializeToElement(value, AIJsonUtilities.DefaultOptions); }
                catch (Exception error) when (error is JsonException or NotSupportedException)
                {
                    return $"[History payload capture failed: {error.GetType().Name}: {error.Message}]";
                }
        }
    }

    internal static long EstimateCapturedContentBytes(AIContent content)
    {
        if (content.Annotations is not null || content.AdditionalProperties is not null)
            return AgentChatPayloadCapture.Estimate(content);
        // Six bytes per UTF-16 unit covers JSON escaping without serializing every restored tool
        // merely to account for queue capacity. Opaque/annotated payloads retain exact accounting.
        return content switch
        {
            TextContent text when content.GetType() == typeof(TextContent) => 128 + StringBytes(text.Text),
            TextReasoningContent text when content.GetType() == typeof(TextReasoningContent) => 128 + StringBytes(text.Text),
            FunctionCallContent call when content.GetType() == typeof(FunctionCallContent) =>
                128 + StringBytes(call.CallId) + StringBytes(call.Name) + ValueBytes(call.Arguments),
            FunctionResultContent result when content.GetType() == typeof(FunctionResultContent) =>
                128 + StringBytes(result.CallId) + ValueBytes(result.Result),
            _ => AgentChatPayloadCapture.Estimate(content),
        };
    }

    internal static long EstimateCapturedMessageBytes(AgentChatHistoryItem item)
        => 256 + StringBytes(item.Role.Value) + StringBytes(item.AssistantRunId) +
            StringBytes(item.DocumentOrigin?.WorkingDirectory) + StringBytes(item.DocumentOrigin?.OwnerProfileId) +
            StringBytes(item.DocumentOrigin?.MachineName) + item.Contents.Sum(EstimateCapturedContentBytes);

    private static long StringBytes(string? value) => 16 + (value?.Length ?? 0) * 6L;

    private static long ValueBytes(object? value)
        => value switch
        {
            null => 16,
            string text => StringBytes(text),
            Uri uri => StringBytes(uri.ToString()),
            Enum enumeration => StringBytes(enumeration.ToString()),
            JsonElement element => StringBytes(element.GetRawText()),
            IReadOnlyDictionary<string, object?> dictionary =>
                32 + dictionary.Sum(pair => StringBytes(pair.Key) + ValueBytes(pair.Value)),
            IDictionary<string, object?> dictionary =>
                32 + dictionary.Sum(pair => StringBytes(pair.Key) + ValueBytes(pair.Value)),
            object?[] values => 32 + values.Sum(ValueBytes),
            IList<object?> values => 32 + values.Sum(ValueBytes),
            bool or char or byte or sbyte or short or ushort or int or uint or long or ulong or
                float or double or decimal or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or Guid => 128,
            _ => AgentChatPayloadCapture.Estimate(value),
        };

    internal void CaptureChange(NotifyCollectionChangedEventArgs change, IReadOnlyList<AgentChatHistoryItem> source,
        bool alreadyFrozen = false)
    {
        var items = change.Action == NotifyCollectionChangedAction.Reset
            ? alreadyFrozen ? source.ToArray() : Capture(source)
            : change.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Replace
                ? change.NewItems?.Cast<AgentChatHistoryItem>().Select(item => alreadyFrozen ? item : Freeze(item)).ToArray() ?? []
                : [];
        var bytes = change.Action == NotifyCollectionChangedAction.Reset ? 0 :
            items.Sum(EstimateCapturedMessageBytes);
        var captured = new Change(change.Action, change.OldStartingIndex, change.NewStartingIndex,
            items, change.OldItems?.Count ?? 0, bytes,
            change is AgentChatHistoryPromotionEventArgs promotion
                ? new AgentChatHistoryPromotionEventArgs(items, change.NewStartingIndex,
                    promotion.Promotions.Select(ticket => ticket?.Capture()).ToArray()) : null);
        if (ReferenceEquals(CurrentActor.Value, this))
        {
            this.ApplyCaptured(captured);
            return;
        }
        bool wake;
        lock (this.gate)
        {
            if (this.disposed != 0) return;
            wake = this.pending.Count == 0 && this.requests.Count == 0 && this.pendingVisibility is null;
            if (this.idle.Task.IsCompleted) this.idle = NewCompletion();
            if (this.inputIdle.Task.IsCompleted) this.inputIdle = NewCompletion();
            if (change.Action == NotifyCollectionChangedAction.Reset)
            {
                // A captured Reset covers every preceding history mutation, not later mutations.
                this.pending.RemoveAll(item => item.GraphAction is null);
                this.pendingBytes = 0;
                this.pendingRecords = 0;
            }
            this.pending.Add(captured);
            this.pendingBytes += change.Action == NotifyCollectionChangedAction.Reset ? 0 : bytes;
            this.pendingRecords += change.Action == NotifyCollectionChangedAction.Reset ? 0 : items.Length + (change.OldItems?.Count ?? 0);
            if (wake) this.available.Release();
        }
    }

    internal void Refresh(bool reasoning, HashSet<string> active, bool force = false)
    {
        bool wake;
        lock (this.gate)
        {
            if (this.disposed != 0) return;
            wake = this.pending.Count == 0 && this.requests.Count == 0 && this.pendingVisibility is null;
            if (this.idle.Task.IsCompleted) this.idle = NewCompletion();
            this.pendingVisibility = (reasoning, active, force || this.pendingVisibility?.Force == true);
            if (wake) this.available.Release();
        }
    }

    internal Task CapacityAvailable()
    {
        lock (this.gate)
            return this.failure is { } error ? Task.FromException(error) :
                this.pendingBytes >= CapacityBytes || this.pendingRecords >= CapacityRecords
                ? this.capacity.Task : Task.CompletedTask;
    }

    internal Task DrainAsync()
    {
        lock (this.gate) return this.idle.Task;
    }

    internal Task DrainInputAsync()
    {
        lock (this.gate) return this.inputIdle.Task;
    }

    internal Task<int> NavigateAsync(int index) => this.Queue(new(index, null, 0, NewResult()));
    internal Task<int> NavigateToolPayloadAsync(AgentDisplayToolPayloadReference reference)
        => this.Queue(new(null, null, 0, NewResult(), ToolPayload: reference));
    internal Task<int> FindAsync(string text, int start, bool metadataOnly = false)
        => this.Queue(new(null, text, start, NewResult(), metadataOnly));

    private Task<int> Queue(Request request)
    {
        bool wake;
        lock (this.gate)
        {
            if (this.failure is { } error) return Task.FromException<int>(error);
            if (this.disposed != 0) return Task.FromCanceled<int>(new CancellationToken(true));
            wake = this.pending.Count == 0 && this.requests.Count == 0 && this.pendingVisibility is null;
            if (this.idle.Task.IsCompleted) this.idle = NewCompletion();
            this.requests.Add(request);
            if (wake) this.available.Release();
        }
        return request.Completion.Task;
    }

    private async Task RunAsync()
    {
        Request[] activeRequests = [];
        TaskCompletionSource? activeCapacity = null;
        Change[] activeChanges = [];
        try
        {
            await this.graphAcquired.Task.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
            CurrentActor.Value = this;
            while (true)
            {
                await this.available.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
                Change[] changes;
                Request[] requests;
                TaskCompletionSource capacity;
                bool publicationRequested;
                (bool Reasoning, HashSet<string> Runs, bool Force)? visibility;
                lock (this.gate)
                {
                    changes = this.pending.ToArray();
                    activeChanges = changes;
                    requests = this.requests.ToArray();
                    activeRequests = requests;
                    visibility = this.pendingVisibility;
                    publicationRequested = this.pendingPublication;
                    this.pendingPublication = false;
                    this.pendingVisibility = null;
                    this.pending.Clear();
                    this.requests.Clear();
                    this.pendingBytes = 0;
                    this.pendingRecords = 0;
                    capacity = this.capacity;
                    activeCapacity = capacity;
                    this.capacity = NewCompletion();
                }
                if (!this.IsActive) break;
                if (changes.Length == 0 && requests.Length == 0 && visibility is null && !publicationRequested) continue;
                this.graphHistoryChanged = false;
                // Resolve the published rank before captured edits can move its actual occurrence.
                requests = requests.Select(request => request.Viewport
                    ? request with { ViewportEntry = this.ResolveViewportEntry(request) } : request).ToArray();
                for (var index = 0; index < changes.Length; index++)
                {
                    var change = changes[index];
                    this.viewportCatalogue = Guid.NewGuid().ToString("N");
                    if (change.GraphAction is { } apply) apply();
                    else this.ApplyCaptured(change);
                    if (!change.PublicationBarrier) continue;
                    Volatile.Write(ref this.count, this.entries.Count);
                    if (!this.graphHistoryChanged || !Volatile.Read(ref this.population).IsCompleted)
                        await this.PublishGraphOperationsAsync().ConfigureAwait(false);
                    else
                        await this.PublishAsync().ConfigureAwait(false);
                    for (var accepted = 0; accepted <= index; accepted++)
                        changes[accepted].GraphCompletion?.TrySetResult();
                    this.graphHistoryChanged = false;
                }
                if (visibility is { } state)
                {
                    this.viewportCatalogue = Guid.NewGuid().ToString("N");
                    this.ApplyVisibility(state.Reasoning, state.Runs, state.Force);
                }
                var results = new List<(Request Request, int Result)>();
                this.focusIndex = -1;
                foreach (var request in requests)
                {
                    if (request.Viewport && request.ViewportRequest <= this.lastViewportRequest)
                    {
                        request.Completion.TrySetException(new InvalidOperationException("The history viewport request is stale."));
                        continue;
                    }
                    this.onlyNonStructuralChanges = false;
                    if (request.Viewport)
                    {
                        results.Add((request, this.ApplyViewportRequest(request)));
                        continue;
                    }
                    this.viewportPins.Clear();
                    this.viewportRequest = 0;
                    var index = request.ToolPayload is { } payload ? this.FindToolPayload(payload) :
                        request.Search is null ? request.Index ?? -1 :
                        this.Find(request.Search, request.SearchStart, request.MetadataOnly);
                    if (request.Search is null && request.ToolPayload is null)
                        index = this.entries.LoadedCount == 0 ? -1 :
                            Math.Clamp(index, this.entries.FirstLoadedIndex, this.entries.Count - 1);
                    if (index >= 0 && this.entries[index].ResultOwners is { Length: > 0 } owners)
                        index = owners[0].Position;
                    if (index >= 0)
                    {
                        this.requestedIndex = index >= this.entries.Count - 1 ? -1 : index;
                        this.focusIndex = Math.Clamp(index, 0, this.entries.Count - 1);
                    }
                    results.Add((request, index));
                }
                Volatile.Write(ref this.count, this.entries.Count);
                lock (this.gate)
                    if (this.pending.Count == 0) this.inputIdle.TrySetResult();
                // Restore still ingests and indexes every ordered delta with backpressure. Avoid
                // formatting transient history windows that the ready surface will immediately
                // replace; completion/failure or an explicit user navigation requests publication.
                if (!Volatile.Read(ref this.population).IsCompleted && requests.Length == 0)
                {
                    await this.PublishGraphOperationsAsync().ConfigureAwait(false);
                    foreach (var change in changes) change.GraphCompletion?.TrySetResult();
                    capacity.TrySetResult();
                    activeRequests = [];
                    activeCapacity = null;
                    continue;
                }
                if ((this.sourceMode && this.entries.LoadedCount == 0 && !this.sourcePagePublication) ||
                    (changes.Length != 0 && changes.All(change => change.GraphAction is not null) &&
                    !this.graphHistoryChanged && requests.Length == 0 && visibility is null && !publicationRequested))
                    await this.PublishGraphOperationsAsync().ConfigureAwait(false);
                else
                    await this.PublishAsync().ConfigureAwait(false);
                foreach (var change in changes) change.GraphCompletion?.TrySetResult();
                activeChanges = [];
                capacity.TrySetResult();
                foreach (var (request, result) in results) request.Completion.TrySetResult(result);
                lock (this.gate)
                    if (this.pending.Count == 0 && this.requests.Count == 0 &&
                        this.pendingVisibility is null && !this.pendingPublication) this.idle.TrySetResult();
                activeRequests = [];
                activeCapacity = null;
            }
        }
        catch (OperationCanceledException) when (this.cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError($"History projection failed: {error}");
            lock (this.gate)
            {
                this.failure = error;
                this.idle.TrySetException(error);
                this.inputIdle.TrySetException(error);
                this.capacity.TrySetException(error);
                foreach (var request in this.requests) request.Completion.TrySetException(error);
                foreach (var request in activeRequests) request.Completion.TrySetException(error);
                activeCapacity?.TrySetException(error);
                foreach (var change in activeChanges) change.GraphCompletion?.TrySetException(error);
                foreach (var change in this.pending) change.GraphCompletion?.TrySetException(error);
            }
            throw;
        }
        finally
        {
            this.retireGraph?.Invoke();
            this.pendingImportedRetirements.Clear();
            this.deferredImportedRetirements.Clear();
            CurrentActor.Value = null;
            Interlocked.Exchange(ref this.disposed, 1);
            lock (this.gate)
            {
                this.idle.TrySetResult();
                this.inputIdle.TrySetResult();
                this.capacity.TrySetResult();
                foreach (var request in this.requests) request.Completion.TrySetResult(-1);
                foreach (var request in activeRequests) request.Completion.TrySetResult(-1);
                activeCapacity?.TrySetResult();
                this.requests.Clear();
                foreach (var change in activeChanges) change.GraphCompletion?.TrySetCanceled();
                foreach (var change in this.pending) change.GraphCompletion?.TrySetCanceled();
                this.pending.Clear();
                this.populationObservation?.Cancel();
                this.populationObservation?.Dispose();
                this.populationObservation = null;
                this.population = Task.CompletedTask;
            }
            this.entries.Clear();
            this.ClearSourceIndex();
            this.visiblePositions.Clear();
            this.calls.Clear();
            this.runs.Clear();
            this.window.Clear();
            this.viewportPins.Clear();
            this.viewportOriginAnchor = null;
            this.recorder.Commands.Clear();
            this.recorder.Status.Clear();
            this.publishedSlots = [];
            this.publishedFragments = [];
            this.publishedGroups.Clear();
            this.publishedGroupIds.Clear();
            this.dirtyOwners.Clear();
            this.dirtyOwnerIds.Clear();
            this.dirtyGroups.Clear();
            this.dirtyGroupIds.Clear();
            this.available.Dispose();
            this.cancellation.Dispose();
        }
    }

    private void Apply(Change change)
    {
        this.cancellation.Token.ThrowIfCancellationRequested();
        foreach (var item in change.Items) PrepareFrozenMessage(item);
        if (change.Action == NotifyCollectionChangedAction.Replace &&
            change.Items.Length == 1 && change.OldCount == 1 &&
            this.TryReplacePayload(this.entries[change.NewIndex], change.Items[0])) return;
        if (change.Action == NotifyCollectionChangedAction.Add && change.NewIndex == this.entries.Count)
        {
            var rebind = false;
            foreach (var item in change.Items)
            {
                if ((this.entries.Count & 255) == 0) this.cancellation.Token.ThrowIfCancellationRequested();
                var entry = new Entry(this.nextIdentity++, item)
                {
                    Position = this.entries.Count,
                    ImportedSlot = this.stagedAdoptions.GetValueOrDefault(this.entries.Count),
                };
                this.entries.Add(entry);
                this.RegisterRun(entry);
                if (this.sourceMode)
                {
                    this.IndexSourceEntry(entry);
                    this.onlyNonStructuralChanges = false;
                    continue;
                }
                foreach (var call in item.Contents.OfType<FunctionCallContent>())
                    if (call.CallId is { } id && this.calls.TryGetValue(id, out var previous) &&
                        previous.Results?.ContainsKey(id) == true &&
                        !(item.AssistantRunId is { } run && this.activeRuns.Contains(run)))
                        rebind = true;
                this.Register(entry);
                if (!rebind)
                {
                    this.Classify(entry);
                    this.GroupEntry(entry);
                    if (entry.Group is { } changedGroup && this.publishedGroupIds.ContainsKey(changedGroup) &&
                        this.dirtyGroupIds.Add(changedGroup)) this.dirtyGroups.Enqueue(changedGroup);
                    // Invisible rows still advance indexes/navigation, but only visible additions
                    // change retained fragments. Matched results use their pending owner bindings.
                    if (entry.Visible &&
                        (this.requestedIndex < 0 ||
                         this.window.Count < ChatOutputHtmlModel.HistoryChunkSize ||
                         entry.Group is { } group &&
                         !this.publishedGroups.ContainsKey($"virtual-tool-group-{group.First.Identity}") &&
                         this.window.Values.Any(rendered => ReferenceEquals(rendered.Entry.Group, group))))
                        this.onlyNonStructuralChanges = false;
                }
            }
            // Reusing an owning call ID structurally changes earlier result ownership. Reconcile
            // once for the whole captured range, never once per item or against mutable UI slots.
            if (rebind) this.RebuildMetadata();
            return;
        }
        switch (change.Action)
        {
            case NotifyCollectionChangedAction.Reset:
                this.hasPublished = false;
                this.entries.Clear();
                if (this.sourceMode)
                {
                    this.ClearSourceIndex();
                    this.entries.ReservePrefix(this.sourceSnapshotCount);
                    foreach (var item in change.Items)
                    {
                        var entry = new Entry(this.nextIdentity++, item) { Position = this.entries.Count };
                        this.entries.Add(entry);
                        this.RegisterRun(entry);
                        this.IndexSourceEntry(entry);
                    }
                    this.baseline++;
                    this.requestedIndex = -1;
                    return;
                }
                for (var index = 0; index < change.Items.Length; index++)
                {
                    if ((index & 255) == 0) this.cancellation.Token.ThrowIfCancellationRequested();
                    this.entries.Add(new(this.nextIdentity++, change.Items[index])
                    {
                        ImportedSlot = this.baseline == 0 && index < this.importedSlots.Length
                            ? this.importedSlots[index] : null,
                    });
                }
                this.baseline++;
                this.requestedIndex = -1;
                break;
            case NotifyCollectionChangedAction.Add:
                this.entries.InsertRange(change.NewIndex, change.Items.Select(item => new Entry(this.nextIdentity++, item)));
                break;
            case NotifyCollectionChangedAction.Remove:
                this.entries.RemoveRange(change.OldIndex, change.OldCount);
                break;
            case NotifyCollectionChangedAction.Move:
                var moved = this.entries.GetRange(change.OldIndex, change.OldCount);
                this.entries.RemoveRange(change.OldIndex, change.OldCount);
                this.entries.InsertRange(change.NewIndex, moved);
                break;
            case NotifyCollectionChangedAction.Replace:
                for (var index = 0; index < change.Items.Length; index++)
                {
                    var entry = this.entries[change.NewIndex + index];
                    entry.Item = change.Items[index];
                    entry.Version++;
                }
                break;
        }
        this.RebuildMetadata();
    }

    private void ApplyCaptured(Change change)
    {
        if (this.sourceMode && (this.baseline != 0 || change.Action != NotifyCollectionChangedAction.Reset))
            this.sourceLivePublication = true;
        this.graphHistoryChanged = true;
        if (change.Promotion is { } promotion) this.promote?.Invoke(promotion);
        this.Apply(change);
        if (change.Action == NotifyCollectionChangedAction.Reset && this.importedSlots.Length != 0 &&
            this.baseline == 1)
            for (var index = 0; index < this.importedSlots.Length; index++)
                this.ImportSlot(this.entries[index], this.importedSlots[index]);
        foreach (var (index, slot) in this.stagedAdoptions)
            this.ImportSlot(this.entries[index], slot);
        this.stagedAdoptions.Clear();
    }

    private void ImportSlot(Entry entry, RenderSlot slot)
    {
        entry.ImportedSlot = slot;
        this.window[entry.Identity] = new(entry, slot, entry.Version);
        if (!slot.HasDomElement || !slot.Model.IsInserted) return;
        var root = slot.Group?.GroupId ?? slot.Model.ElementId;
        if (!this.publishedFragments.Contains(root, StringComparer.Ordinal))
        {
            var following = this.window.Values
                .Where(rendered => rendered.Entry.Position > entry.Position &&
                    rendered.Slot.HasDomElement && rendered.Slot.Model.IsInserted)
                .OrderBy(rendered => rendered.Entry.Position)
                .Select(rendered => rendered.Slot.Group?.GroupId ?? rendered.Slot.Model.ElementId)
                .FirstOrDefault(id => id != root && this.publishedFragments.Contains(id, StringComparer.Ordinal));
            var move = new ChatOutputContentMove(root, root, ChatOutputHtmlRenderer.HistoryContainerId,
                ChatOutputHtmlRenderer.HistoryContainerId, following, following);
            this.positionedAdoptions.Add(new(this.sink.PrepareMoveContent(move),
                (root.Length + (following?.Length ?? 0)) * 6L));
            var roots = this.publishedFragments.ToList();
            var followingIndex = following is null ? roots.Count : roots.IndexOf(following);
            roots.Insert(followingIndex, root);
            this.publishedFragments = roots;
        }
        this.hasPublished = true;
        this.onlyNonStructuralChanges = false;
    }

    private bool TryReplacePayload(Entry entry, AgentChatHistoryItem item)
    {
        var old = entry.Item;
        if (old.Role != item.Role || old.AssistantRunId != item.AssistantRunId ||
            old.Timestamp != item.Timestamp || old.Contents.Count != item.Contents.Count) return false;
        for (var index = 0; index < old.Contents.Count; index++)
        {
            var before = old.Contents[index];
            var after = item.Contents[index];
            if (before.GetType() != after.GetType() ||
                ChatOutputHtmlRenderer.IsContentVisible(before, this.reasoningVisible) !=
                ChatOutputHtmlRenderer.IsContentVisible(after, this.reasoningVisible)) return false;
            if (before switch
                {
                    FunctionCallContent call => after is not FunctionCallContent replacement ||
                        call.CallId != replacement.CallId || call.Name != replacement.Name,
                    FunctionResultContent result => after is not FunctionResultContent replacement ||
                        result.CallId != replacement.CallId,
                    TextContent or TextReasoningContent or UsageContent => false,
                    _ => true,
                }) return false;
        }
        entry.Item = item;
        entry.Version++;
        if (entry.ResultOwners is { } owners)
        {
            for (var index = 0; index < owners.Length; index++)
            {
                var previous = (FunctionResultContent)old.Contents[index];
                var result = (FunctionResultContent)item.Contents[index];
                var owner = owners[index];
                if (result.CallId is not { } id ||
                    owner.Results?.TryGetValue(id, out var latest) != true ||
                    !ReferenceEquals(latest, previous)) continue;
                owner.Results[id] = result;
                owner.Version++;
                if (!this.window.ContainsKey(owner.Identity)) continue;
                (owner.PendingResults ??= new(StringComparer.Ordinal))[id] = result;
                this.MarkDirtyOwner(owner);
            }
        }
        else if (entry.Visible)
        {
            entry.RequiresReconcile = true;
            this.MarkDirtyOwner(entry);
        }
        return true;
    }

    private void MarkDirtyOwner(Entry owner)
    {
        if (this.window.ContainsKey(owner.Identity) && this.dirtyOwnerIds.Add(owner.Identity))
            this.dirtyOwners.Enqueue(owner.Identity);
    }

    private void RebuildMetadata()
    {
        if (this.sourceMode)
        {
            this.RebuildSourceMetadata();
            return;
        }
        this.onlyNonStructuralChanges = false;
        this.visiblePositions.Clear();
        this.calls.Clear();
        this.runs.Clear();
        this.previousRelevant = null;
        this.visibleBarrier = -1;
        for (var index = this.entries.FirstLoadedIndex; index < this.entries.Count; index++)
        {
            if ((index & 255) == 0) this.cancellation.Token.ThrowIfCancellationRequested();
            var entry = this.entries[index];
            entry.Position = index;
            entry.Version++;
            entry.RequiresReconcile = true;
            entry.Results = null;
            entry.PendingResults = null;
            entry.ResultOwners = null;
            entry.Group = null;
            this.RegisterRun(entry);
            this.Register(entry);
        }

        var visible = new List<int>();
        foreach (var entry in this.entries)
        {
            this.Classify(entry, visible);
        }
        this.visiblePositions.ReplaceSorted(visible, this.cancellation.Token);
        foreach (var entry in this.entries) this.GroupEntry(entry);
    }

    private void RegisterRun(Entry entry)
    {
        if (entry.Item.AssistantRunId is not { } run) return;
        if (!this.runs.TryGetValue(run, out var members)) this.runs[run] = members = [];
        members.Add(entry);
    }

    private void ApplyVisibility(bool reasoning, HashSet<string> active, bool force)
    {
        if (force)
        {
            this.onlyNonStructuralChanges = false;
            this.hasPublished = false;
        }
        if (reasoning != this.reasoningVisible)
        {
            this.InvalidateSourceSearch();
            this.reasoningVisible = reasoning;
            this.activeRuns = active;
            this.RebuildMetadata();
            return;
        }
        var changed = this.activeRuns.Except(active).Concat(active.Except(this.activeRuns)).ToArray();
        var affected = changed.Where(this.runs.ContainsKey).SelectMany(run => this.runs[run]).ToArray();
        var previouslyVisible = active.Except(this.activeRuns).Any(this.runs.ContainsKey);
        this.activeRuns = active;
        if (affected.Length == 0) return;
        this.onlyNonStructuralChanges = false;
        if (this.sourceMode)
        {
            this.ApplySourceActivity(affected);
            return;
        }
        if (previouslyVisible)
        {
            this.RebuildMetadata();
            return;
        }
        var start = affected.Min(entry => entry.Position);
        // A newly visible barrier can revoke injections into owners before the repaired suffix.
        // Reclassify from the baseline so older results for those calls are restored as well.
        if (this.entries.Skip(start).Any(entry =>
            entry.ResultOwners?.Any(owner => owner.Position < start) == true))
        {
            this.RebuildMetadata();
            return;
        }
        var firstVisible = this.visiblePositions.BinarySearch(start);
        if (firstVisible < 0) firstVisible = ~firstVisible;
        this.visiblePositions.RemoveRange(firstVisible, this.visiblePositions.Count - firstVisible);
        this.visibleBarrier = start > 0 ? this.entries[start - 1].BarrierAfter : -1;
        this.previousRelevant = start > 0 ? this.entries[start - 1].RelevantAfter : null;
        var rebind = false;
        for (var index = start; index < this.entries.Count; index++)
        {
            var entry = this.entries[index];
            // A retained owner can be inside this suffix. Clearing its former bindings
            // must invalidate its live model even when no replacement result is injected.
            if (entry.Results is not null) entry.Version++;
            entry.Results = null;
            entry.PendingResults = null;
            entry.ResultOwners = null;
            entry.Group = null;
            foreach (var call in entry.Item.Contents.OfType<FunctionCallContent>())
                if (call.CallId is { } id && this.calls.TryGetValue(id, out var previous) &&
                    previous.Position < start && previous.Results?.ContainsKey(id) == true)
                    rebind = true;
            this.Register(entry);
        }
        if (rebind)
        {
            this.RebuildMetadata();
            return;
        }
        for (var index = start; index < this.entries.Count; index++) this.Classify(this.entries[index]);
        for (var index = start; index < this.entries.Count; index++) this.GroupEntry(this.entries[index]);
    }

    private void Register(Entry entry)
    {
        if (entry.ImportedSlot?.IsAdoptedIntoHistory != true &&
            entry.Item.AssistantRunId is { } run && this.activeRuns.Contains(run)) return;
        foreach (var call in entry.Item.Contents.OfType<FunctionCallContent>())
            if (call.CallId is { } id) this.calls[id] = entry;
    }

    private void Classify(Entry entry, List<int>? orderedVisible = null)
    {
        if ((entry.Position & 255) == 0) this.cancellation.Token.ThrowIfCancellationRequested();
        this.metadataVisits++;
        var item = entry.Item;
        entry.CallsOnly = ChatMessageHtmlModel.IsToolCallOnlyItem(item, this.reasoningVisible);
        entry.Visible = (entry.ImportedSlot?.IsAdoptedIntoHistory == true ||
            !(item.AssistantRunId is { } run && this.activeRuns.Contains(run))) &&
            item.Contents.Any(content => ChatOutputHtmlRenderer.IsContentVisible(content, this.reasoningVisible));
        if (entry.Visible && ChatMessageHtmlTransformer.IsToolResultOnlyItem(item))
        {
            var matches = new List<(Entry Owner, FunctionResultContent Result)>();
            foreach (var result in item.Contents.Cast<FunctionResultContent>())
            {
                if (result.CallId is null || !this.calls.TryGetValue(result.CallId, out var owner) ||
                    owner.Position >= entry.Position || this.visibleBarrier > owner.Position ||
                    item.AssistantRunId is not null && owner.Item.AssistantRunId is not null &&
                    item.AssistantRunId != owner.Item.AssistantRunId)
                {
                    matches.Clear();
                    break;
                }
                matches.Add((owner, result));
            }
            if (matches.Count != 0)
            {
                foreach (var (owner, result) in matches)
                {
                    (owner.Results ??= new(StringComparer.Ordinal))[result.CallId!] = result;
                    if (this.window.ContainsKey(owner.Identity))
                    {
                        (owner.PendingResults ??= new(StringComparer.Ordinal))[result.CallId!] = result;
                        this.MarkDirtyOwner(owner);
                    }
                    owner.Version++;
                }
                entry.ResultOwners = matches.Select(match => match.Owner).ToArray();
                entry.Visible = false;
            }
        }
        if (entry.Visible && !entry.CallsOnly) this.visibleBarrier = entry.Position;
        this.ClassifyContiguousBoundary(entry);
        if (entry.Visible)
        {
            if (orderedVisible is null) this.visiblePositions.Add(entry.Position);
            else orderedVisible.Add(entry.Position);
        }
        entry.BarrierAfter = this.visibleBarrier;
    }

    private void GroupEntry(Entry entry)
    {
        this.GroupContiguousEntry(entry);
        if ((entry.Position & 255) == 0) this.cancellation.Token.ThrowIfCancellationRequested();
        var item = entry.Item;
        if (!entry.Visible)
        {
            if (item.Role == ChatRole.User || item.Role == ChatRole.System ||
                item.AssistantRunId != this.previousRelevant?.Item.AssistantRunId &&
                !(item.AssistantRunId is null && item.Role == ChatRole.Assistant))
                this.previousRelevant = null;
            entry.RelevantAfter = this.previousRelevant;
            return;
        }
        if (entry.CallsOnly)
        {
            if (this.previousRelevant is { CallsOnly: true } previous &&
                previous.Item.Role != ChatRole.User && previous.Item.AssistantRunId == item.AssistantRunId)
            {
                if (previous.Group is null)
                {
                    previous.Group = new(previous);
                    previous.Group.Add(previous);
                }
                entry.Group = previous.Group;
                entry.Group.Add(entry);
            }
            else if (item.AssistantRunId is not null)
            {
                entry.Group = new(entry);
                entry.Group.Add(entry);
            }
        }
        this.previousRelevant = entry;
        entry.RelevantAfter = entry;
    }

    private string? sourceSearchText;
    private readonly SortedDictionary<int, (Entry Entry, int Content)> sourceSearchMatches = [];
    private bool sourceSearchDirty;
    internal long SourceSearchVisits { get; private set; }

    private void InvalidateSourceSearch()
    {
        this.sourceSearchDirty = true;
        this.sourceSearchMatches.Clear();
    }

    private void IndexSourceSearch(Entry entry)
    {
        if (this.sourceSearchText is null || this.sourceSearchDirty) return;
        this.SourceSearchVisits++;
        this.sourceSearchMatches.Remove(entry.Position);
        var content = this.FindContent(entry, this.sourceSearchText, metadataOnly: true);
        if (content >= 0) this.sourceSearchMatches[entry.Position] = (entry, content);
    }

    private int FindContent(Entry entry, string text, bool metadataOnly)
    {
        for (var contentIndex = 0; contentIndex < entry.Item.Contents.Count; contentIndex++)
        {
            var searchable = entry.Item.Contents[contentIndex] switch
            {
                TextContent value => value.Text,
                TextReasoningContent when metadataOnly && !this.reasoningVisible => null,
                TextReasoningContent value => value.Text,
                FunctionResultContent value when metadataOnly => value.CallId,
                FunctionCallContent value when metadataOnly => value.Name + " " + value.CallId,
                FunctionResultContent value => value.Result is string textValue ? textValue : JsonSerializer.Serialize(value.Result, AIJsonUtilities.DefaultOptions),
                FunctionCallContent value => value.Name + " " + JsonSerializer.Serialize(value.Arguments, AIJsonUtilities.DefaultOptions),
                var content => JsonSerializer.Serialize(content, AIJsonUtilities.DefaultOptions),
            };
            if (searchable?.Contains(text, StringComparison.OrdinalIgnoreCase) == true) return contentIndex;
        }
        return -1;
    }

    private int Find(string text, int first, bool metadataOnly)
    {
        if (text.Length == 0 || this.entries.LoadedCount == 0) return -1;
        if (this.sourceMode && metadataOnly && first == 0)
        {
            if (this.sourceSearchText != text || this.sourceSearchDirty)
            {
                this.sourceSearchText = text;
                this.sourceSearchMatches.Clear();
                this.sourceSearchDirty = false;
                foreach (var (_, entry) in this.entries.Indexed()) this.IndexSourceSearch(entry);
            }
            if (this.sourceSearchMatches.Count == 0) return -1;
            var (match, content) = this.sourceSearchMatches.First().Value;
            return match.ResultOwners is { Length: > 0 } owners ? owners[content].Position : match.Position;
        }
        first = Math.Clamp(first, this.entries.FirstLoadedIndex, this.entries.Count - 1);
        var candidates = this.entries.Indexed();
        foreach (var (index, entry) in candidates.Where(row => row.Index >= first)
            .Concat(candidates.Where(row => row.Index < first)))
        {
            this.cancellation.Token.ThrowIfCancellationRequested();
            if (this.FindContent(entry, text, metadataOnly) is var contentIndex && contentIndex >= 0)
                return entry.ResultOwners is { Length: > 0 } owners ? owners[contentIndex].Position : index;
        }
        return -1;
    }

    private void PrepareRegionChanges(string container, IReadOnlyList<string> old,
        IReadOnlyList<RegionChild> current, List<PreparedOperation> prepared)
    {
        var previous = old.ToHashSet(StringComparer.Ordinal);
        var incoming = current.Select(fragment => fragment.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var fragment in old)
            if (!incoming.Contains(fragment))
            {
                var id = fragment;
                prepared.Add(new(this.sink.PrepareRemoveContent(id), id.Length * 6L));
            }
        var retained = old.Where(incoming.Contains).ToList();
        var desired = current.Where(fragment => previous.Contains(fragment.Id)).Select(fragment => fragment.Id).ToArray();
        for (var index = desired.Length - 1; index >= 0; index--)
        {
            var id = desired[index];
            var position = retained.IndexOf(id);
            var nextId = index + 1 < desired.Length ? desired[index + 1] : null;
            if (position + 1 == (nextId is null ? retained.Count : retained.IndexOf(nextId))) continue;
            var move = new ChatOutputContentMove(id, id, container, container, nextId, nextId);
            prepared.Add(new(this.sink.PrepareMoveContent(move), (id.Length + container.Length + (nextId?.Length ?? 0)) * 6L));
            retained.RemoveAt(position);
            retained.Insert(nextId is null ? retained.Count : retained.IndexOf(nextId), id);
        }
        string? next = null;
        for (var index = current.Count - 1; index >= 0; index--)
        {
            var fragment = current[index];
            if (!previous.Contains(fragment.Id))
            {
                var html = fragment.Render();
                this.FullFragmentCharacters += html.Length;
                prepared.AddRange(this.PrepareUpdate(next ?? container,
                    next is null ? ChatOutputUpdateLocation.Append : ChatOutputUpdateLocation.Before, html));
            }
            next = fragment.Id;
        }
    }

    private void FlushDirtyOwners()
    {
        while (this.dirtyOwners.TryDequeue(out var identity))
        {
            this.dirtyOwnerIds.Remove(identity);
            if (!this.window.TryGetValue(identity, out var rendered)) continue;
            this.DirtyOwnerVisits++;
            if (rendered.Entry.RequiresReconcile || !ReferenceEquals(rendered.Slot.Model.Source, rendered.Entry.Item))
            {
                rendered.Slot.Model.UpdateForReplacement(rendered.Entry.Item, this.hasPublished &&
                    this.CanUpdateImportedOwner(rendered.Entry),
                    preserveUnchangedBindings: this.sourceMode);
                rendered.Slot.Model.SetIsInsideMessageLevelToolGroup(
                    rendered.Entry.ImportedSlot?.Group is not null || rendered.Entry.Group is not null,
                    this.hasPublished && this.CanUpdateImportedOwner(rendered.Entry));
                rendered.Slot.Model.ReconcileSupplementalResults(rendered.Entry.Results);
                rendered.Entry.PendingResults = null;
                rendered.Version = rendered.Entry.Version;
                rendered.Entry.RequiresReconcile = false;
                continue;
            }
            if (rendered.Entry.PendingResults is { } results)
            {
                rendered.Slot.Model.ApplyFrozenSupplementalResults(results.Values);
                rendered.Entry.PendingResults = null;
                rendered.Version = rendered.Entry.Version;
            }
        }
    }

    private void FlushDirtyGroups(List<PreparedOperation> prepared)
    {
        while (this.dirtyGroups.TryDequeue(out var source))
        {
            this.dirtyGroupIds.Remove(source);
            if (!this.publishedGroupIds.TryGetValue(source, out var id) ||
                !this.publishedGroups.TryGetValue(id, out var group) || group.Count == source.Count) continue;
            var summary = this.RenderGroupSummary(group.Id, source);
            if (summary != group.Summary)
                prepared.AddRange(this.PrepareUpdate(ChatOutputHtmlRenderer.ToolGroupSummaryId(group.Id),
                    ChatOutputUpdateLocation.Replace, summary));
            this.publishedGroups[id] = group with { Summary = summary, Count = source.Count };
        }
    }

    private static string RenderMember(WindowModel member)
        => $"<div id=\"history-{member.Entry.Identity}\" data-chat-owned-region data-history-index=\"{member.Entry.Position}\">{member.Slot.Model.BuildGroupedMemberHtml()}</div>";

    private static string RenderPost(WindowModel member)
        => $"<div id=\"virtual-post-history-{member.Entry.Identity}\" data-chat-owned-region>{member.Slot.Model.BuildGroupedMemberPostGroupHtml()}</div>";

    private string RenderGroup(WindowGroup group, IReadOnlyDictionary<long, WindowGroup>? movedMembers = null)
    {
        if (this.sourceMode)
            return this.sourceNativeGroups[group.Source].BuildHtml(
                string.Concat(group.Members.Where(member => movedMembers?.ContainsKey(member.Entry.Identity) != true)
                    .Select(RenderMember)),
                $"<div id=\"virtual-post-{group.Id}\">{string.Concat(group.Members.Where(member =>
                    movedMembers?.ContainsKey(member.Entry.Identity) != true).Select(RenderPost))}</div>");
        var names = group.Source.OrderedNames.Take(32).ToList();
        if (group.Source.NameCount > names.Count) names.Add($"+{group.Source.NameCount - names.Count} more (find all history)");
        return ChatOutputHtmlRenderer.RenderToolCallGroup(
            group.Id, names, group.Count, string.Concat(group.Members.Select(RenderMember)),
            group.Source.Earliest.Item.Timestamp,
            $"<div id=\"virtual-post-{group.Id}\">{string.Concat(group.Members.Select(RenderPost))}</div>",
            true, [], group.Source.First.Item.AssistantRunId, segmentOwner: group.ToolOwner);
    }

    private async Task PublishAsync()
    {
        foreach (var pin in this.viewportPins.Values.Where(entry => !entry.Visible ||
            !this.entries.TryGet(entry.Position, out var current) || !ReferenceEquals(current, entry)).ToArray())
            this.viewportPins.Remove(pin.Identity);
        this.UpdateViewportOrigin();
        this.recorder.Commands.Clear();
        this.recorder.Status.Clear();
        this.FlushDirtyOwners();
        if (this.onlyNonStructuralChanges && this.hasPublished)
        {
            var updates = this.recorder.Commands
                .Select(command => new PreparedOperation(command.PrepareParts(this.sink))).ToList();
            this.FlushDirtyGroups(updates);
            this.AppendGraphOperations(updates);
            if (this.requestedIndex < 0) this.publishedEnd = this.entries.Count;
            await this.PublishPreparedAsync(updates, this.publishedStart, this.publishedEnd,
                this.publishedVisibleStart, this.publishedVisibleEnd).ConfigureAwait(false);
            return;
        }
        var requested = this.entries.LoadedCount == 0 ? this.entries.Count :
            Math.Clamp(this.requestedIndex, this.entries.FirstLoadedIndex, this.entries.Count - 1);
        if (this.entries.TryGet(requested, out var requestedEntry) && requestedEntry!.ResultOwners is { Length: > 0 } owners)
            requested = owners[0].Position;
        var windowSize = ChatOutputHtmlModel.HistoryChunkSize - this.viewportPins.Count;
        var visibleStart = this.requestedIndex < 0
            ? Math.Max(0, this.visiblePositions.Count - windowSize)
            : this.visiblePositions.BinarySearch(requested);
        if (visibleStart < 0) visibleStart = ~visibleStart;
        var visibleEnd = Math.Min(this.visiblePositions.Count, visibleStart + windowSize);
        var start = visibleStart < this.visiblePositions.Count ? this.visiblePositions[visibleStart] : requested;
        var end = this.requestedIndex < 0 ? this.entries.Count :
            visibleEnd > visibleStart ? this.visiblePositions[visibleEnd - 1] + 1 : Math.Min(this.entries.Count, requested + 1);
        var retained = new Dictionary<long, WindowModel>();
        var slots = new List<RenderSlot>();
        var ordered = new List<WindowModel>();
        var groups = new Dictionary<Group, List<WindowModel>>();
        foreach (var index in this.ViewportPositions(visibleStart, visibleEnd))
        {
            var entry = this.entries[index];
            if (!entry.Visible) continue;
            var wasPublished = this.window.TryGetValue(entry.Identity, out var rendered);
            if (rendered is null)
            {
                var model = entry.ImportedSlot?.Model ?? new ChatMessageHtmlModel(entry.Position, $"history-{entry.Identity}", entry.Item,
                    () => this.reasoningVisible, this.recorder, this.tools, this.recorder, this.resolveSubAgent,
                    ownsFrozenContents: true);
                if (this.sourceMode && entry.ImportedSlot is null)
                    model.SetDisplayHistoryTargets($"history-{entry.Identity}", $"virtual-post-history-{entry.Identity}");
                if (entry.ImportedSlot is not null && !ReferenceEquals(model.Source, entry.Item))
                    model.UpdateForReplacement(entry.Item, this.hasPublished && model.IsInserted &&
                        this.CanUpdateImportedOwner(entry),
                        preserveUnchangedBindings: this.sourceMode);
                model.SetIsInsideMessageLevelToolGroup(entry.ImportedSlot?.Group is not null || entry.Group is not null, false);
                model.ReconcileSupplementalResults(entry.Results);
                rendered = new(entry, entry.ImportedSlot ?? new(model), entry.Version);
            }
            else if (rendered.Version != entry.Version || !ReferenceEquals(rendered.Slot.Model.Source, entry.Item))
            {
                rendered.Slot.Model.UpdateForReplacement(entry.Item, this.hasPublished &&
                    this.CanUpdateImportedOwner(entry),
                    preserveUnchangedBindings: this.sourceMode);
                rendered.Slot.Model.SetIsInsideMessageLevelToolGroup(
                    entry.ImportedSlot?.Group is not null || entry.Group is not null,
                    this.hasPublished && this.CanUpdateImportedOwner(entry));
                rendered.Slot.Model.ReconcileSupplementalResults(entry.Results);
                rendered.Version = entry.Version;
            }
            retained.Add(entry.Identity, rendered);
            rendered.Slot.Model.SourceIndex = entry.Position;
            entry.PendingResults = null;
            entry.RequiresReconcile = false;
            rendered.Slot.Model.SetIsInsideMessageLevelToolGroup(
                entry.ImportedSlot?.Group is not null || entry.Group is not null, false);
            rendered.Slot.Model.ReconcileContiguousTools(this.ContiguousBefore(entry),
                (this.hasPublished && wasPublished || entry.ImportedSlot?.Model.IsInserted == true) &&
                    this.CanUpdateImportedOwner(entry));
            if (this.sourceMode && entry.Group is null && entry.ImportedSlot is null)
                rendered.Slot.Group = null;
            slots.Add(rendered.Slot);
            ordered.Add(rendered);
            if (entry.Group is { } entryGroup)
            {
                if (!groups.TryGetValue(entryGroup, out var members)) groups[entryGroup] = members = [];
                members.Add(rendered);
            }
        }
        this.window.Clear();
        foreach (var pair in retained) this.window.Add(pair.Key, pair.Value);
        var fragments = new List<RegionChild>();
        var currentGroups = new Dictionary<string, WindowGroup>(StringComparer.Ordinal);
        var movedSourceMembers = new Dictionary<long, WindowGroup>();
        var emittedGroups = new HashSet<Group>();
        var emittedRoots = new HashSet<string>(StringComparer.Ordinal);
        string? previousRole = null;
        foreach (var rendered in ordered)
        {
            var slot = rendered.Slot;
            var entry = rendered.Entry;
            if (entry.ImportedSlot is not null)
            {
                var root = slot.Group?.GroupId ?? slot.Model.ElementId;
                if (emittedRoots.Add(root))
                    fragments.Add(new(root, () => slot.Group?.BuildRetainedHtml() ?? slot.Model.BuildHtml()));
                continue;
            }
            if (entry.Group is { } group)
            {
                if (!emittedGroups.Add(group)) continue;
                var members = groups[group];
                var groupId = $"tool-group-{group.First.Identity}";
                if (!emittedRoots.Add(groupId)) continue;
                if (this.sourceMode) this.SourceNativeGroup(group, groupId, members);
                var fragmentId = $"virtual-{groupId}";
                var descriptor = new WindowGroup(groupId,
                    this.publishedGroups.TryGetValue(fragmentId, out var previousGroup) &&
                        ReferenceEquals(previousGroup.Source, group) && previousGroup.Count == group.Count &&
                        !this.dirtyGroupIds.Contains(group)
                        ? previousGroup.Summary : this.RenderGroupSummary(groupId, group),
                    members, group, group.Count, group.Earliest.Item.Timestamp, members[0].Slot.Model.FirstContiguousToolOwner);
                fragments.Add(new(fragmentId, () => $"<div id=\"{fragmentId}\" data-chat-owned-region>{this.RenderGroup(descriptor, movedSourceMembers)}</div>"));
                currentGroups.Add(fragmentId, descriptor);
            }
            else
            {
                if (!emittedRoots.Add(slot.Model.ElementId)) continue;
                var role = entry.Item.Role.Value;
                slot.Model.SetSuppressRoleHeader(previousRole == role && role != "system",
                    this.hasPublished && this.publishedFragments.Contains($"virtual-history-{entry.Identity}"));
                var fragmentId = $"virtual-history-{entry.Identity}";
                fragments.Add(new(fragmentId, () => $"<div id=\"{fragmentId}\" data-chat-owned-region>{slot.Model.BuildHtml()}</div>"));
                if (role != "tool") previousRole = role;
            }
        }
        this.CaptureSourceMemberMoves(currentGroups, movedSourceMembers);
        var prepared = this.recorder.Commands
            .Select(command => new PreparedOperation(command.PrepareParts(this.sink))).ToList();
        this.AppendGraphOperations(prepared);
        if (!this.hasPublished)
        {
            var html = string.Concat(fragments.Select(fragment => fragment.Render()));
            this.FullFragmentCharacters += html.Length;
            prepared.AddRange(this.PrepareUpdate(ChatOutputHtmlRenderer.HistoryContainerId,
                ChatOutputUpdateLocation.Replace, $"<div id=\"{ChatOutputHtmlRenderer.HistoryContainerId}\" data-chat-owned-region>{html}</div>"));
        }
        else
        {
            this.ParkSourceMembers(movedSourceMembers, prepared);
            this.PrepareRegionChanges(ChatOutputHtmlRenderer.HistoryContainerId, this.publishedFragments, fragments, prepared);
            foreach (var (id, group) in currentGroups)
            {
                if (!this.publishedGroups.TryGetValue(id, out var previousGroup)) continue;
                if (group.ToolOwner is { } owner && owner != previousGroup.ToolOwner)
                    prepared.AddRange(this.PrepareUpdate(group.Id, ChatOutputUpdateLocation.ToolSegmentOwner, owner));
                if (group.Summary != previousGroup.Summary)
                    prepared.AddRange(this.PrepareUpdate(ChatOutputHtmlRenderer.ToolGroupSummaryId(group.Id),
                        ChatOutputUpdateLocation.Replace, group.Summary));
                if (group.Timestamp != previousGroup.Timestamp)
                    prepared.AddRange(this.PrepareUpdate(ChatOutputHtmlRenderer.HeaderId(group.Id),
                        ChatOutputUpdateLocation.Replace,
                        ChatOutputHtmlRenderer.RenderHeader(group.Id, "assistant", group.Timestamp, true)));
                this.PrepareRegionChanges(ChatOutputHtmlRenderer.ToolGroupBodyId(group.Id),
                    previousGroup.Members.Where(member => !movedSourceMembers.ContainsKey(member.Entry.Identity))
                        .Select(member => $"history-{member.Entry.Identity}").ToArray(),
                    group.Members.Where(member => !movedSourceMembers.ContainsKey(member.Entry.Identity))
                        .Select(member => new RegionChild($"history-{member.Entry.Identity}",
                        () => RenderMember(member))).ToArray(), prepared);
                this.PrepareRegionChanges($"virtual-post-{group.Id}",
                    previousGroup.Members.Where(member => !movedSourceMembers.ContainsKey(member.Entry.Identity))
                        .Select(member => $"virtual-post-history-{member.Entry.Identity}").ToArray(),
                    group.Members.Where(member => !movedSourceMembers.ContainsKey(member.Entry.Identity))
                        .Select(member => new RegionChild($"virtual-post-history-{member.Entry.Identity}",
                        () => RenderPost(member))).ToArray(), prepared);
            }
            this.PlaceSourceMembers(currentGroups, movedSourceMembers, prepared);
        }
        var positionedRoots = new HashSet<string>(StringComparer.Ordinal);
        this.PrepareImportedRetirements(prepared, emittedRoots);
        // The native geometry reads a group's range from its first admitted row.
        // Growing that range must not republish every unchanged member address.
        var positionedGroups = new HashSet<Group>();
        foreach (var rendered in ordered)
        {
            var root = HistoryTarget(rendered.Entry);
            var viewport = this.ViewportMetadata(rendered.Entry, visibleStart, visibleEnd,
                rendered.Entry.Group is not { } group || positionedGroups.Add(group));
            if (positionedRoots.Add(root) && rendered.PublishedViewport != viewport)
            {
                prepared.AddRange(this.PrepareUpdate(root,
                    ChatOutputUpdateLocation.HistoryPosition, viewport));
                rendered.PublishedViewport = viewport;
            }
        }
        var admittedSlots = slots.ToHashSet();
        var retiredSlots = this.publishedSlots.Where(slot => !admittedSlots.Contains(slot) &&
            (slot.Group is not { } owner || !emittedRoots.Contains(owner.GroupId) ||
                !owner.ContainsMember(slot.Model))).ToArray();
        await this.PublishPreparedAsync(prepared, start, end, visibleStart, visibleEnd).ConfigureAwait(false);
        foreach (var slot in retiredSlots) slot.Model.IsInserted = false;
        foreach (var rendered in ordered)
        {
            rendered.Slot.Model.IsInserted = true;
            rendered.PublishedPosition = rendered.Entry.Position;
        }
        this.publishedSlots = slots.ToArray();
        this.hasPublished = true;
        this.publishedFragments = fragments.Select(fragment => fragment.Id).ToArray();
        this.publishedGroups = currentGroups;
        foreach (var group in this.sourceNativeGroups.Keys.Where(group =>
            !groups.ContainsKey(group) && !this.RetainHiddenSourceOwner(group, end)).ToArray())
            this.sourceNativeGroups.Remove(group);
        this.publishedGroupIds.Clear();
        foreach (var (id, group) in currentGroups) this.publishedGroupIds.Add(group.Source, id);
        this.dirtyGroups.Clear();
        this.dirtyGroupIds.Clear();
        this.publishedStart = start;
        this.publishedEnd = end;
        this.publishedVisibleStart = visibleStart;
        this.publishedVisibleEnd = visibleEnd;
        this.onlyNonStructuralChanges = true;
    }

    private string RenderGroupSummary(string id, Group group)
    {
        var names = group.OrderedNames.Take(32).ToList();
        if (group.NameCount > names.Count) names.Add($"+{group.NameCount - names.Count} more (find all history)");
        var summary = ChatOutputHtmlRenderer.RenderToolCallGroupSummary(id, names, group.Count, []);
        this.GroupSummaryCharacters += summary.Length;
        return summary;
    }

    private async Task PublishPreparedAsync(List<PreparedOperation> prepared, int start, int end,
        int visibleStart, int visibleEnd)
    {
        Volatile.Write(ref this.publishedViewportCatalogue, this.viewportCatalogue);
        var navigation = this.PrepareUpdate("history-navigation-state", ChatOutputUpdateLocation.Replace,
            $"<span id=\"history-navigation-state\" data-history-generation=\"{this.generation}\" data-history-count=\"{this.entries.Count}\" data-history-baseline=\"{this.baseline}\" data-history-start=\"{start}\" data-history-end=\"{end}\" "
            + $"data-history-visible-count=\"{this.visiblePositions.Count}\" data-history-visible-start=\"{visibleStart}\" data-history-visible-end=\"{visibleEnd}\" data-history-viewport-request=\"{this.viewportRequest}\" "
            + $"data-history-catalogue=\"{this.viewportCatalogue}\" data-history-viewport-rejected=\"{this.rejectedViewportRequest}\" "
            + $"data-history-ordinal-origin=\"{this.viewportOrdinalOrigin}\" "
            + $"data-history-loaded-start=\"{this.entries.FirstLoadedIndex}\" "
            + $"data-history-older=\"{(visibleStart >= ChatOutputHtmlModel.HistoryChunkSize ? this.visiblePositions[visibleStart - ChatOutputHtmlModel.HistoryChunkSize] : 0)}\" "
            + $"data-history-newer=\"{(visibleEnd < this.visiblePositions.Count ? this.visiblePositions[visibleEnd] : Math.Max(0, this.entries.Count - 1))}\">"
            + $"Messages {start + 1}-{end} of {this.entries.Count}"
            + (this.focusIndex >= 0 ? $"<span data-history-target=\"{HistoryTarget(this.entries[this.focusIndex])}\"></span>" : "")
            + "</span>");
        var statuses = this.recorder.Status.ToArray();
        prepared.AddRange(navigation);
        foreach (var (field, value) in statuses)
            prepared.Add(new(() => this.status?.UpdateStatus(field, value), (value?.Length ?? 0) * 6L));
        if (this.sourceProgressHtml is { } progress)
            prepared.AddRange(this.PrepareUpdate("history-loading-state", ChatOutputUpdateLocation.Replace, progress));
        var scroll = this.requestedIndex < 0 &&
            (!this.sourceMode || this.entries.LoadedCount != 0 &&
                (!this.sourcePagePublication || !this.sourceFirstPagePublished || this.sourceLivePublication));
        if (scroll && !this.sourceMode) prepared.Add(new(this.sink.ScrollToBottom, 0));
        await this.PublishOperationsAsync(prepared).ConfigureAwait(false);
        if (scroll && this.sourceMode)
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (this.IsActive) this.sink.ScrollToBottom();
            }, DispatcherPriority.Normal, this.cancellation.Token);
        if (this.sourcePagePublication) this.sourceFirstPagePublished = true;
        this.sourcePagePublication = false;
        this.sourceLivePublication = false;
        this.sourceProgressHtml = null;
    }

    private static string HistoryTarget(Entry entry) => entry.ImportedSlot is { } slot
        ? slot.Group?.GroupId ?? slot.Model.ElementId
        : $"history-{entry.Identity}";

    private int FindToolPayload(AgentDisplayToolPayloadReference reference)
    {
        foreach (var (index, entry) in this.entries.Indexed())
            if (this.sourceOccurrences.TryGetValue(entry.Identity, out var row) &&
                row.ToolPayloads.Contains(reference))
                return entry.ResultOwners is { } owners && reference.ContentIndex < owners.Length
                    ? owners[reference.ContentIndex].Position : index;
        return -1;
    }

    private void AppendGraphOperations(List<PreparedOperation> prepared)
    {
        if (this.takeGraphPublications is { } capture)
            prepared.AddRange(capture().Select(parts => new PreparedOperation(parts)));
        prepared.AddRange(this.positionedAdoptions);
        this.positionedAdoptions.Clear();
    }

    private async Task PublishGraphOperationsAsync()
    {
        var prepared = new List<PreparedOperation>();
        this.AppendGraphOperations(prepared);
        await this.PublishOperationsAsync(prepared).ConfigureAwait(false);
    }

    private async Task PublishOperationsAsync(IEnumerable<PreparedOperation> operations)
    {
        var importedRetirements = this.pendingImportedRetirements.ToArray();
        try
        {
            foreach (var prepared in ChatOutputPreparedMutation.ReadParts(
                operations.Select(operation => operation.Parts), this.cancellation.Token)
                .Chunk(ChatOutputHtmlModel.PublicationOperationLimit))
            {
                for (var offset = 0; offset < prepared.Length;)
                {
                    this.cancellation.Token.ThrowIfCancellationRequested();
                    var start = offset;
                    long bytes = 0;
                    while (offset < prepared.Length)
                    {
                        if (offset > start && bytes + prepared[offset].Bytes > ChatOutputHtmlModel.PublicationByteLimit) break;
                        bytes += prepared[offset++].Bytes;
                    }
                    var end = offset;
                    Task publication = Task.FromCanceled(new CancellationToken(true));
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!this.IsActive) return;
                        this.sink.BeginBatch();
                        try
                        {
                            for (var index = start; index < end && this.IsActive; index++) prepared[index].Apply();
                        }
                        finally { publication = this.sink.EndBatchAsync(); }
                    }, DispatcherPriority.Normal, this.cancellation.Token);
                    await publication.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
                }
            }
            this.CompleteImportedRetirements(importedRetirements);
        }
        catch (Exception error)
        {
            await ChatOutputPreparedMutation.RetireAfterFailureAsync(this.sink, error).ConfigureAwait(false);
            this.CompleteImportedRetirements(importedRetirements);
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 0) this.cancellation.Cancel();
    }

    private bool IsActive => Volatile.Read(ref this.disposed) == 0 && this.isCurrent();
    private static TaskCompletionSource NewCompletion() => ProjectionCompletion.Create();
    private static TaskCompletionSource<int> NewResult() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
