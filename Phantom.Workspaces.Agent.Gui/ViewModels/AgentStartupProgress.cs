using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels;

public sealed class AgentStartupProgress : IDisposable
{
    internal string DetailKeyPrefix { get; } = Guid.NewGuid().ToString("N");
    internal ObservableCollection<AgentDetailDocumentItem> DetailContents { get; } = [];
    internal AgentDetailDockFactory DetailDockFactory { get; }
    public global::Dock.Model.Controls.IRootDock DetailLayout => this.DetailDockFactory.Layout;
    public AgentChatConversationDetailViewModel Conversation { get; }
    public AgentViewModel? ReadyAgent { get; private set; }
    public event EventHandler? Ready;

    internal bool UsesBoundedHistory { get; }
    internal event EventHandler? DisplaySourceAvailable;
    internal event Func<IAgentChatPresentationSource, Task>? RuntimeSourceReplacement;

    public async Task ReplaceRuntimeSourceAsync(IAgentChat replacement)
    {
        if (replacement.GetService(typeof(IAgentChatPresentationSource)) is not IAgentChatPresentationSource source)
            throw new InvalidOperationException("The replacement runtime has no canonical presentation source.");
        if (this.RuntimeSourceReplacement is { } replacementHandlers)
            foreach (Func<IAgentChatPresentationSource, Task> handler in replacementHandlers.GetInvocationList())
                await handler(source);
    }

    public void PrepareRuntimeReplacement(AgentViewModel original)
    {
        ObjectDisposedException.ThrowIf(this.disposed, this);
        if (!ReferenceEquals(this.ReadyAgent, original))
            throw new InvalidOperationException("Runtime replacement does not own the ready startup surface.");
        original.TransferConversationForRuntimeReplacement(this);
        this.Conversation.DetachForRuntimeReplacement(original);
        this.ReadyAgent = null;
        foreach (var item in this.DetailContents.Where(item => !ReferenceEquals(item.Content, this.Conversation)).ToArray())
            this.DetailContents.Remove(item);
    }

    public void DiscardRuntimeReplacement(AgentViewModel? replacement)
    {
        ObjectDisposedException.ThrowIf(this.disposed, this);
        if (replacement is not null)
        {
            replacement.TransferConversationForRuntimeReplacement(this);
            if (ReferenceEquals(this.Conversation.Agent, replacement))
                this.Conversation.DetachForRuntimeReplacement(replacement);
        }
        this.ReadyAgent = null;
        this.Conversation.NotifyRuntimeBindingChanged();
        foreach (var item in this.DetailContents.Where(item => !ReferenceEquals(item.Content, this.Conversation)).ToArray())
            this.DetailContents.Remove(item);
    }

    public AgentStartupProgress(bool useBoundedHistory = false)
    {
        this.UsesBoundedHistory = useBoundedHistory;
        this.Conversation = new(this);
        this.DetailContents.Add(new($"{this.DetailKeyPrefix}/conversation", "Chat", this.Conversation));
        this.DetailDockFactory = new(this.DetailContents);
    }

    /// <summary>Ends startup reporting without retiring the retained view's live subscriptions.</summary>
    public void CompleteReady(AgentViewModel agent)
    {
        ObjectDisposedException.ThrowIf(this.disposed, this);
        if (this.ReadyAgent is not null)
            throw new InvalidOperationException("The startup surface has already published its ready owner.");
        if (!ReferenceEquals(this.observed, agent.AgentChat)) this.Observe(agent.AgentChat);
        this.ReadyAgent = agent;
        this.lifecycleItem = null;
        this.SynchronizeRunningItems();
        this.Ready?.Invoke(this, EventArgs.Empty);
    }

    private IAgentChat? observed;
    private AgentChatRunningItem? lifecycleItem;
    private readonly List<AgentChatHistoryItem> localHistory = [];
    private readonly List<int> localPositions = [];
    private readonly StartupHistoryCollection history = new();
    private bool disposed;
    private IDisposable? projectionCapacity;
    private long observationEpoch;
    private bool publishing;
    private readonly Queue<Action> mutations = new();
    public bool IsRetired => this.disposed;
    public event EventHandler? Retired;
    internal long HistoryItemVisits { get; private set; }
    public IAgentChat? ObservedChat => this.observed;
    public ObservableCollection<AgentChatHistoryItem> History => this.history;
    public ObservableCollection<AgentChatRunningItem> RunningItems { get; } = [];
    public void ReportFailure(string safeMessage)
        => this.Mutate(() => this.ReportFailureCore(safeMessage));

    private void ReportFailureCore(string safeMessage)
    {
        if (!this.disposed && this.ReadyAgent is null)
        {
            this.Conversation.RetireStartupInput();
            this.Conversation.NotifyRuntimeBindingChanged();
            var item = new AgentChatHistoryItem
            {
                Role = AgentChatHistoryItem.DiagnosticChatRole,
                Contents = [new TextContent(safeMessage)],
            };
            this.localPositions.Add(this.History.Count - this.localHistory.Count);
            this.localHistory.Add(item);
            this.History.Add(item);
        }
    }

    public void Observe(IAgentChat chat)
    {
        if (this.disposed)
            return;
        var epoch = ++this.observationEpoch;
        this.Mutate(() => this.ObserveCore(chat, epoch));
    }

    private bool IsCurrent(long epoch) => !this.disposed && epoch == this.observationEpoch;

    private void ObserveCore(IAgentChat chat, long epoch)
    {
        if (!this.IsCurrent(epoch)) return;
        this.Unsubscribe();
        if (!this.IsCurrent(epoch)) return;
        this.observed = chat;
        if (this.UsesBoundedHistory)
            this.Conversation.ObserveStartupInput(chat, SynchronizationContext.Current is null
                ? TaskScheduler.Current : TaskScheduler.FromCurrentSynchronizationContext());
        if (!this.IsCurrent(epoch)) return;
        if (this.UsesBoundedHistory &&
            chat.GetService(typeof(IAgentChatPresentationSource)) is IAgentChatPresentationSource)
        {
            ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += this.OnRunningItemsChanged;
            this.DisplaySourceAvailable?.Invoke(this, EventArgs.Empty);
            this.SynchronizeRunningItems();
            return;
        }
        if (chat.History is IAgentChatHistoryProjectionSource source)
        {
            var capacity = source.RegisterProjectionCapacity(this.history.WaitForProjectionCapacityAsync);
            if (!this.IsCurrent(epoch))
            {
                capacity.Dispose();
                return;
            }
            this.projectionCapacity = capacity;
        }
        ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += this.OnRunningItemsChanged;
        chat.History.SubscribeAndCapture(this.OnHistoryChanged, this.ReplaceHistory);
        if (!this.IsCurrent(epoch)) return;
        this.SynchronizeRunningItems();
    }

    private void OnRunningItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var epoch = this.observationEpoch;
        this.Mutate(() =>
        {
            if (this.IsCurrent(epoch) && ReferenceEquals(sender, this.observed?.RunningItems))
                this.SynchronizeRunningItems();
        });
    }

    private void OnHistoryChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var epoch = this.observationEpoch;
        if (this.observed is not { } chat || !ReferenceEquals(sender, chat.History)) return;
        // A queued Reset owns this snapshot, not later changes already waiting behind it.
        var replacement = e.Action == NotifyCollectionChangedAction.Reset ? chat.History.ToArray() : null;
        this.Mutate(() =>
        {
            if (this.IsCurrent(epoch)) this.ApplyHistoryChange(sender, e, epoch, replacement);
        });
    }

    private void ApplyHistoryChange(
        object? sender,
        NotifyCollectionChangedEventArgs e,
        long epoch,
        AgentChatHistoryItem[]? replacement)
    {
        if (this.disposed || this.observed is not { } chat || !ReferenceEquals(sender, chat.History))
            return;
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                this.HistoryItemVisits += e.NewItems!.Count;
                var insertion = this.MirrorIndex(e.NewStartingIndex);
                this.ShiftLocalPositions(e.NewStartingIndex, e.NewItems.Count);
                this.history.InsertRange(insertion, e.NewItems, e as AgentChatHistoryPromotionEventArgs);
                break;
            case NotifyCollectionChangedAction.Remove:
                for (var index = e.OldItems!.Count - 1; index >= 0; index--)
                {
                    var sourceIndex = e.OldStartingIndex + index;
                    this.History.RemoveAt(this.MirrorIndex(sourceIndex));
                    if (!this.IsCurrent(epoch)) return;
                    this.ShiftLocalPositions(sourceIndex, -1);
                }
                break;
            case NotifyCollectionChangedAction.Replace:
                for (var index = 0; index < e.NewItems!.Count; index++)
                {
                    this.HistoryItemVisits++;
                    this.History[this.MirrorIndex(e.NewStartingIndex + index)] = (AgentChatHistoryItem)e.NewItems[index]!;
                    if (!this.IsCurrent(epoch)) return;
                }
                break;
            case NotifyCollectionChangedAction.Move:
                var oldIndex = this.MirrorIndex(e.OldStartingIndex);
                this.ShiftLocalPositions(e.OldStartingIndex, -1);
                var newIndex = this.MirrorIndex(e.NewStartingIndex);
                this.ShiftLocalPositions(e.NewStartingIndex, 1);
                this.History.Move(oldIndex, newIndex);
                break;
            case NotifyCollectionChangedAction.Reset:
                this.ReplaceHistory(replacement!);
                break;
        }
    }

    private void ReplaceHistory(AgentChatHistoryItem[] replacement)
    {
        this.HistoryItemVisits += replacement.Length;
        for (var index = 0; index < this.localPositions.Count; index++)
            this.localPositions[index] = 0;
        this.history.Replace(this.localHistory, replacement);
    }

    private int MirrorIndex(int sourceIndex)
    {
        var low = 0;
        var high = this.localPositions.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (this.localPositions[middle] <= sourceIndex)
                low = middle + 1;
            else
                high = middle;
        }
        return sourceIndex + low;
    }

    private void ShiftLocalPositions(int sourceIndex, int change)
    {
        var start = this.MirrorIndex(sourceIndex) - sourceIndex;
        for (var index = start; index < this.localPositions.Count; index++)
            this.localPositions[index] += change;
    }

    private void SynchronizeRunningItems()
    {
        var epoch = this.observationEpoch;
        var current = this.observed?.RunningItems.ToArray() ?? [];
        if (current.Length == 0 && this.lifecycleItem is { } fallback)
            current = [fallback];
        foreach (var removed in this.RunningItems.Except(current).ToArray())
        {
            this.RunningItems.Remove(removed);
            if (!this.IsCurrent(epoch)) return;
        }
        foreach (var added in current.Except(this.RunningItems).ToArray())
        {
            this.RunningItems.Add(added);
            if (!this.IsCurrent(epoch)) return;
        }
    }

    private void Unsubscribe()
    {
        var chat = this.observed;
        this.observed = null;
        var capacity = this.projectionCapacity;
        this.projectionCapacity = null;
        if (chat is not null)
        {
            ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged -= this.OnRunningItemsChanged;
            ((INotifyCollectionChanged)chat.History).CollectionChanged -= this.OnHistoryChanged;
        }
        capacity?.Dispose();
        for (var index = 0; index < this.localPositions.Count; index++)
            this.localPositions[index] = 0;
        this.history.Replace(this.localHistory, []);
    }

    public void Dispose()
    {
        if (this.disposed)
            return;
        this.disposed = true;
        ++this.observationEpoch;
        this.Mutate(() =>
        {
            this.Retired?.Invoke(this, EventArgs.Empty);
            this.Conversation.RetireStartupInput();
            this.Conversation.NotifyRuntimeBindingChanged();
            this.Unsubscribe();
            this.RunningItems.Clear();
            this.lifecycleItem = null;
        });
    }

    public void Report(string sessionName, string stage)
        => this.Mutate(() => this.ReportCore(sessionName, stage));

    private void ReportCore(string sessionName, string stage)
    {
        if (this.disposed || this.ReadyAgent is not null)
            return;
        var description = stage switch
        {
            "service-initialization" => $"Preparing session: {sessionName}",
            "owner-profile-lookup" or "transport-choice" => $"Connecting to owner: {sessionName}",
            "owner-decision" => $"Waiting for your owner selection: {sessionName}",
            "remote-flight-chat-acquisition" => $"Loading session and history: {sessionName}",
            "ready-publication" => $"Opening chat: {sessionName}",
            _ => $"Loading {stage}: {sessionName}",
        };
        var item = new AgentChatRunningItem();
        item.Items.Add(new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.DiagnosticChatRole,
            Contents = [new TextContent(description)],
        });
        this.lifecycleItem = item;
        this.SynchronizeRunningItems();
    }

    private void Mutate(Action action)
    {
        this.mutations.Enqueue(action);
        if (this.publishing) return;
        this.publishing = true;
        try
        {
            while (this.mutations.TryDequeue(out var mutation)) mutation();
        }
        finally { this.publishing = false; }
    }

    private sealed class StartupHistoryCollection : ObservableCollection<AgentChatHistoryItem>, IAgentChatHistoryProjectionSource
    {
        private readonly AgentChatHistoryProjectionCapacity capacity = new();
        public IDisposable RegisterProjectionCapacity(Func<Task> observer) => this.capacity.RegisterProjectionCapacity(observer);
        public Task WaitForProjectionCapacityAsync() => this.capacity.WaitForProjectionCapacityAsync();

        internal void InsertRange(int start, System.Collections.IList items,
            AgentChatHistoryPromotionEventArgs? promotion = null)
        {
            this.CheckReentrancy();
            for (var index = 0; index < items.Count; index++)
                this.Items.Insert(start + index, (AgentChatHistoryItem)items[index]!);
            this.OnPropertyChanged(new PropertyChangedEventArgs(nameof(this.Count)));
            this.OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            this.OnCollectionChanged(promotion is null
                ? new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, items, start)
                : new AgentChatHistoryPromotionEventArgs(items.Cast<AgentChatHistoryItem>().ToArray(),
                    start, promotion.Promotions));
        }

        internal void Replace(
            IReadOnlyList<AgentChatHistoryItem> local,
            IReadOnlyList<AgentChatHistoryItem> source)
        {
            if (this.Count == 0 && local.Count == 0 && source.Count == 0)
                return;
            this.CheckReentrancy();
            this.Items.Clear();
            foreach (var item in local) this.Items.Add(item);
            foreach (var item in source) this.Items.Add(item);
            this.OnPropertyChanged(new PropertyChangedEventArgs(nameof(this.Count)));
            this.OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            this.OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
