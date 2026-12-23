using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Phantom.Workspaces.Llm;

public sealed class AgentChatHistoryCollection : ReadOnlyObservableCollection<AgentChatHistoryItem>, IAgentChatHistoryProjectionSource
{
    private readonly HistoryItems items;
    private readonly AgentChatHistoryProjectionCapacity capacity = new();
    private readonly object gate = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<AgentChatRunningItem,
        PromotionState> promotions = new();

    private sealed class PromotionState
    {
        internal HashSet<MessageOccurrence> Occurrences { get; } = [];
        internal bool Incremental { get; set; }
    }

    public IDisposable RegisterProjectionCapacity(Func<Task> observer) => this.capacity.RegisterProjectionCapacity(observer);
    public Task WaitForProjectionCapacityAsync() => this.capacity.WaitForProjectionCapacityAsync();

    internal async Task WaitForProjectionTurnAsync(CancellationToken cancellationToken,
        Func<Task>? excludedCapacity = null)
    {
        while (true)
        {
            await this.capacity.WaitForProjectionCapacityAsync(excludedCapacity).WaitAsync(cancellationToken);
            var current = this.capacity.WaitForProjectionCapacityAsync(excludedCapacity);
            if (current.IsCompletedSuccessfully) return;
            await current.WaitAsync(cancellationToken);
        }
    }

    internal bool ContainsReference(AgentChatHistoryItem item)
    {
        lock (this.gate) return this.items.ContainsReference(item);
    }

    public AgentChatHistoryCollection()
        : this(new HistoryItems())
    {
    }

    private AgentChatHistoryCollection(HistoryItems items)
        : base(items)
    {
        this.items = items;
    }

    internal void SubscribeAndCapture(NotifyCollectionChangedEventHandler handler,
        Action<AgentChatHistoryItem[]> initialize)
    {
        lock (this.gate)
        {
            ((INotifyCollectionChanged)this).CollectionChanged += handler;
            try { initialize(this.ToArray()); }
            catch
            {
                ((INotifyCollectionChanged)this).CollectionChanged -= handler;
                throw;
            }
        }
    }

    internal void Add(AgentChatHistoryItem item) { lock (this.gate) this.items.Add(item); }

    internal void AddRange(AgentChatHistoryItem[] items) { lock (this.gate) this.items.AddRange(items); }
    internal bool HasPromotion(AgentChatRunningItem owner, MessageOccurrence message)
    {
        lock (this.gate)
            return this.promotions.TryGetValue(owner, out var admitted) && admitted.Occurrences.Contains(message);
    }

    internal bool HasIncrementalPromotion(AgentChatRunningItem owner)
    {
        lock (this.gate) return this.promotions.TryGetValue(owner, out var state) && state.Incremental;
    }

    internal void AddPromoted(AgentChatHistoryItem[] items,
        IReadOnlyList<AgentChatHistoryPromotion?> tickets, bool terminalTransfer = false)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(tickets);
        if (items.Length != tickets.Count) throw new ArgumentException("Promotion rows and tickets must align.");
        lock (this.gate)
        {
            var captured = tickets.Select(ticket => ticket?.Capture()).ToArray();
            var incoming = new HashSet<(AgentChatRunningItem Owner, MessageOccurrence Message)>();
            for (var index = 0; index < captured.Length; index++)
            {
                var ticket = captured[index];
                if (ticket is null) continue;
                var tokens = ticket.Tokens;
                if (tokens.Contents.Count != items[index].Contents.Count || tokens.LastContent < 0 ||
                    tokens.Contents.Any(token => token.Value <= 0 || token.Value > tokens.LastContent) ||
                    tokens.Contents.Distinct().Count() != tokens.Contents.Count)
                    throw new ArgumentException("Promotion content occurrences must match the admitted row.");
                if (ticket.Revision < 0 || ticket.Tokens.Message.Value <= 0 ||
                    !incoming.Add((ticket.Owner, ticket.Tokens.Message)) ||
                    this.HasPromotion(ticket.Owner, ticket.Tokens.Message))
                    throw new InvalidOperationException("A promotion occurrence cannot be admitted twice.");
            }
            foreach (var ticket in captured)
                if (ticket is not null)
                {
                    var state = this.promotions.GetValue(ticket.Owner, _ => new());
                    state.Occurrences.Add(ticket.Tokens.Message);
                    state.Incremental |= !terminalTransfer;
                }
            this.items.AddRange(items, captured, terminalTransfer);
        }
    }
    internal void ReplaceAll(AgentChatHistoryItem[] items,
        AgentChatHistoryOccurrence?[]? occurrences = null)
    {
        if (occurrences is not null && occurrences.Length != items.Length)
            throw new ArgumentException("Reset occurrence receipts must align with replacement rows.", nameof(occurrences));
        lock (this.gate) this.items.ReplaceAll(items, occurrences);
    }

    internal void Replace(int index, AgentChatHistoryItem item) { lock (this.gate) this.items[index] = item; }

    internal void Move(int oldIndex, int newIndex) { lock (this.gate) this.items.Move(oldIndex, newIndex); }

    internal void Insert(int index, AgentChatHistoryItem item) { lock (this.gate) this.items.Insert(index, item); }

    internal void RemoveAt(int index) { lock (this.gate) this.items.RemoveAt(index); }

    internal bool Remove(AgentChatHistoryItem item) { lock (this.gate) return this.items.Remove(item); }

    internal void Clear() { lock (this.gate) this.items.Clear(); }

    private sealed class HistoryItems : ObservableCollection<AgentChatHistoryItem>
    {
        private readonly Dictionary<AgentChatHistoryItem, int> occurrences =
            new(ReferenceEqualityComparer.Instance);

        internal bool ContainsReference(AgentChatHistoryItem item) => this.occurrences.ContainsKey(item);

        protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs change)
        {
            if (change.Action == NotifyCollectionChangedAction.Reset && change is not AgentChatHistoryResetEventArgs)
                change = new AgentChatHistoryResetEventArgs(this.Items.ToArray(), null);
            if (change.Action == NotifyCollectionChangedAction.Reset)
            {
                this.occurrences.Clear();
                foreach (var item in this.Items) this.AddReference(item);
            }
            else if (change.Action != NotifyCollectionChangedAction.Move)
            {
                if (change.OldItems is not null)
                    foreach (AgentChatHistoryItem item in change.OldItems)
                        if (this.occurrences[item] == 1) this.occurrences.Remove(item);
                        else this.occurrences[item]--;
                if (change.NewItems is not null)
                    foreach (AgentChatHistoryItem item in change.NewItems) this.AddReference(item);
            }
            using var batch = AgentChatProjectionBatch.Begin();
            base.OnCollectionChanged(change);
        }

        private void AddReference(AgentChatHistoryItem item)
        {
            this.occurrences.TryGetValue(item, out var count);
            this.occurrences[item] = count + 1;
        }

        internal void ReplaceAll(AgentChatHistoryItem[] items, AgentChatHistoryOccurrence?[]? occurrences)
        {
            this.CheckReentrancy();
            this.Items.Clear();
            foreach (var item in items) this.Items.Add(item);
            this.OnPropertyChanged(new PropertyChangedEventArgs(nameof(this.Count)));
            this.OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            this.OnCollectionChanged(new AgentChatHistoryResetEventArgs(items, occurrences));
        }

        internal void AddRange(AgentChatHistoryItem[] items,
            IReadOnlyList<AgentChatHistoryPromotion?>? promotions = null, bool terminalTransfer = false)
        {
            if (items.Length == 0)
                return;
            this.CheckReentrancy();
            var start = this.Count;
            foreach (var item in items) this.Items.Add(item);
            this.OnPropertyChanged(new PropertyChangedEventArgs(nameof(this.Count)));
            this.OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            this.OnCollectionChanged(promotions is null
                ? new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, items, start)
                : new AgentChatHistoryPromotionEventArgs(items, start, promotions, terminalTransfer));
        }
    }
}

internal sealed record AgentChatHistoryOccurrence(string Occurrence, long Revision);

internal sealed class AgentChatHistoryResetEventArgs(
    AgentChatHistoryItem[] items,
    AgentChatHistoryOccurrence?[]? occurrences) : NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset)
{
    internal AgentChatHistoryItem[] Items { get; } = items.ToArray();
    internal AgentChatHistoryOccurrence?[]? Occurrences { get; } = occurrences?.ToArray();
}
