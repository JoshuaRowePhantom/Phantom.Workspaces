using System.Collections.Immutable;
using System.Collections.Specialized;
using System.Collections.ObjectModel;

namespace Phantom.Workspaces.Llm;

public sealed class AgentRunningItems
{
    // Collection notifications run synchronously while this reentrant monitor is held. Snapshot
    // consumers can therefore copy both collection levels without blocking the foreground scheduler.
    private readonly object gate = new();
    private readonly AgentChatRunningItemCollection items;

    public AgentRunningItems(AgentChatRunningItemCollection items)
    {
        ArgumentNullException.ThrowIfNull(items);
        this.items = items;
    }

    public AgentChatRunningItem Create(params AgentChatHistoryItem[] items)
    {
        using var batch = AgentChatProjectionBatch.Begin();
        lock (this.gate)
        {
            var runningItem = new AgentChatRunningItem();
            runningItem.OwnedItems.Synchronize(items);
            this.items.Add(runningItem);
            return runningItem;
        }
    }

    public void Update(AgentChatRunningItem runningItem, AgentChatHistoryItem[] items)
    {
        ArgumentNullException.ThrowIfNull(runningItem);
        ArgumentNullException.ThrowIfNull(items);
        using var batch = AgentChatProjectionBatch.Begin();
        lock (this.gate)
        {
            // SyncItems raises fine-grained Add/Remove/Replace notifications on runningItem.Items.
            // The outer AgentChatRunningItemCollection no longer needs a synthetic Replace
            // notification, since the running item's identity has not changed.
            runningItem.OwnedItems.Synchronize(items);
        }
    }

    internal bool ApplyDeltas(AgentChatRunningItem runningItem, RunningDeltaEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(runningItem);
        ArgumentNullException.ThrowIfNull(envelope);
        using var batch = AgentChatProjectionBatch.Begin();
        lock (this.gate)
            return runningItem.OwnedItems.ApplyDeltas(envelope);
    }

    public void Remove(AgentChatRunningItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        using var batch = AgentChatProjectionBatch.Begin();
        lock (this.gate)
            this.items.Remove(item);
    }

    internal ImmutableArray<AgentChatHistoryItem> CaptureItems(
        AgentChatRunningItem runningItem)
    {
        ArgumentNullException.ThrowIfNull(runningItem);
        lock (this.gate)
            return runningItem.Items.ToImmutableArray();
    }

    internal AgentChatHistoryPromotion[] CapturePromotions(
        AgentChatRunningItem runningItem, int start, int count)
    {
        ArgumentNullException.ThrowIfNull(runningItem);
        lock (this.gate)
            return runningItem.OwnedItems.CaptureTokens(start, count)
                .Select(token => new AgentChatHistoryPromotion(runningItem,
                    runningItem.OwnedItems.Revision, token).Capture()).ToArray();
    }

    internal (ImmutableArray<AgentChatHistoryItem> Items, AgentChatHistoryPromotion[] Promotions)
        CapturePromotionSnapshot(AgentChatRunningItem runningItem)
    {
        ArgumentNullException.ThrowIfNull(runningItem);
        lock (this.gate)
            return (runningItem.Items.ToImmutableArray(),
                this.CapturePromotions(runningItem, 0, runningItem.Items.Count));
    }

    internal void SubscribeAndCapture(
        NotifyCollectionChangedEventHandler runningItemsChanged,
        NotifyCollectionChangedEventHandler runningItemChanged,
        Action<ImmutableArray<AgentChatRunningItemSnapshot>> initialize)
    {
        ArgumentNullException.ThrowIfNull(runningItemsChanged);
        ArgumentNullException.ThrowIfNull(runningItemChanged);
        ArgumentNullException.ThrowIfNull(initialize);

        lock (this.gate)
        {
            var subscribedItems = new List<AgentChatRunningItem>();
            ((INotifyCollectionChanged)this.items).CollectionChanged += runningItemsChanged;
            try
            {
                var snapshots = ImmutableArray.CreateBuilder<AgentChatRunningItemSnapshot>(
                    this.items.Count);
                foreach (var item in this.items)
                {
                    item.Items.CollectionChanged += runningItemChanged;
                    subscribedItems.Add(item);
                    snapshots.Add(new AgentChatRunningItemSnapshot(
                        item,
                        item.Items.ToImmutableArray()));
                }
                initialize(snapshots.MoveToImmutable());
            }
            catch
            {
                foreach (var item in subscribedItems)
                    item.Items.CollectionChanged -= runningItemChanged;
                foreach (var item in this.items)
                    item.Items.CollectionChanged -= runningItemChanged;
                ((INotifyCollectionChanged)this.items).CollectionChanged -= runningItemsChanged;
                throw;
            }
        }
    }

    internal void Unsubscribe(
        NotifyCollectionChangedEventHandler runningItemsChanged,
        NotifyCollectionChangedEventHandler runningItemChanged,
        IReadOnlyList<AgentChatRunningItem> subscribedItems)
    {
        ArgumentNullException.ThrowIfNull(runningItemsChanged);
        ArgumentNullException.ThrowIfNull(runningItemChanged);
        ArgumentNullException.ThrowIfNull(subscribedItems);

        lock (this.gate)
        {
            ((INotifyCollectionChanged)this.items).CollectionChanged -= runningItemsChanged;
            foreach (var item in subscribedItems)
                item.Items.CollectionChanged -= runningItemChanged;
        }
    }

}
