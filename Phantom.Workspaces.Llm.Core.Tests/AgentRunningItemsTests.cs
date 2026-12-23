using System.Collections.Specialized;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Xunit;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class AgentRunningItemsTests
{
    [Fact]
    public void RunningItems_MiddleChangeAndTailAppend_KeepOccurrenceIdentity()
    {
        var manager = new AgentRunningItems(new AgentChatRunningItemCollection());
        var running = manager.Create();
        var first = MakeItem("first");
        var middle = MakeItem("");
        var last = MakeItem("last");
        var baseline = new RunningDeltaEnvelope(0, 1,
        [
            new(new(41), RunningMessageChangeKind.Append, 0, -1, first, []),
            new(new(42), RunningMessageChangeKind.Append, 1, -1, middle, []),
            new(new(43), RunningMessageChangeKind.Append, 2, -1, last, []),
        ]);
        Assert.True(manager.ApplyDeltas(running, baseline));
        var changes = new List<NotifyCollectionChangedEventArgs>();
        running.Items.CollectionChanged += (_, change) => changes.Add(change);
        var call = new FunctionCallContent("same-id", "tool", new Dictionary<string, object?> { ["argument"] = "new" });
        var changed = middle with { Contents = [call] };
        var appended = MakeItem("appended");
        var envelope = new RunningDeltaEnvelope(1, 2,
        [
            new(new(42), RunningMessageChangeKind.Replace, 1, -1, changed,
                [new(new(1), RunningContentChangeKind.Replace, 0, call)]),
            new(new(44), RunningMessageChangeKind.Append, 3, -1, appended, []),
        ]);
        var envelopes = new List<RunningDeltaEnvelope>();
        running.OwnedItems.DeltasApplied += (_, envelope) => envelopes.Add(envelope);
        Assert.True(manager.ApplyDeltas(running, envelope));
        Assert.Same(first, running.Items[0]);
        Assert.Same(last, running.Items[2]);
        Assert.Equal(new MessageOccurrence(42), running.OwnedItems.OccurrenceAt(1));
        Assert.Equal([NotifyCollectionChangedAction.Replace, NotifyCollectionChangedAction.Add],
            changes.Select(change => change.Action));
        Assert.Same(envelope, Assert.Single(envelopes));
        Assert.False(manager.ApplyDeltas(running, envelope));
        Assert.Equal(2, changes.Count);
        Assert.Throws<InvalidOperationException>(() => manager.ApplyDeltas(running,
            new RunningDeltaEnvelope(3, 4, [])));
        Assert.Equal(2, running.OwnedItems.Revision);
        Assert.Throws<ArgumentException>(() => manager.ApplyDeltas(running, new(2, 2, [])));
        Assert.Throws<InvalidOperationException>(() => manager.ApplyDeltas(running, new(2, 3,
            [new(new(99), RunningMessageChangeKind.Replace, 0, -1, changed, [])])));
        Assert.Same(first, running.Items[0]);
        Assert.Throws<InvalidOperationException>(() => manager.ApplyDeltas(running, new(2, 3,
            [new(new(41), RunningMessageChangeKind.Append, 4, -1, appended, [])])));
        Assert.Equal(4, running.Items.Count);
    }

    [Fact]
    public void RunningItems_RejectedReentrantInsert_DoesNotChangeOccurrenceTable()
    {
        var collection = new AgentChatMessageCollection();
        collection.CollectionChanged += (_, _) =>
            Assert.Throws<InvalidOperationException>(() => collection.Add(MakeItem("reentrant")));
        collection.CollectionChanged += (_, _) => { };
        collection.Add(MakeItem("first"));
        collection.Add(MakeItem("second"));
        Assert.Equal(2, collection.Count);
        Assert.Equal(new MessageOccurrence(1), collection.OccurrenceAt(0));
        Assert.Equal(new MessageOccurrence(2), collection.OccurrenceAt(1));
    }

    [Fact]
    public void RunningItems_RepeatedReferencesAndMoves_HaveDistinctRetainedOccurrences()
    {
        var manager = new AgentRunningItems(new AgentChatRunningItemCollection());
        var repeated = MakeItem("same");
        var running = manager.Create(repeated, repeated);
        var first = running.OwnedItems.OccurrenceAt(0);
        var second = running.OwnedItems.OccurrenceAt(1);
        Assert.NotEqual(first, second);
        manager.ApplyDeltas(running, new(0, 1,
            [new(second, RunningMessageChangeKind.Move, 0, 1, null, [])]));
        Assert.Equal(second, running.OwnedItems.OccurrenceAt(0));
        Assert.Equal(first, running.OwnedItems.OccurrenceAt(1));
        manager.ApplyDeltas(running, new(1, 2,
            [new(first, RunningMessageChangeKind.Remove, 1, -1, null, [])]));
        Assert.Single(running.Items);
        Assert.Equal(second, running.OwnedItems.OccurrenceAt(0));
    }

    [Fact]
    public void Update_Ranges_KeepOrderAndPublishOneNonemptyShrink()
    {
        var manager = new AgentRunningItems(new AgentChatRunningItemCollection());
        var running = manager.Create();
        var messages = Enumerable.Range(0, 10).Select(index => MakeItem($"message-{index}")).ToArray();
        var changes = new List<NotifyCollectionChangedEventArgs>();
        running.Items.CollectionChanged += (_, change) => changes.Add(change);
        manager.Update(running, messages);
        var added = Assert.Single(changes);
        Assert.Equal(NotifyCollectionChangedAction.Add, added.Action);
        Assert.Equal(messages, added.NewItems!.Cast<AgentChatHistoryItem>());
        changes.Clear();
        manager.Update(running, messages.Take(5).ToArray());
        var removed = Assert.Single(changes);
        Assert.Equal(NotifyCollectionChangedAction.Remove, removed.Action);
        Assert.Equal(5, removed.OldStartingIndex);
        Assert.Equal(messages.Skip(5), removed.OldItems!.Cast<AgentChatHistoryItem>());
        Assert.Equal(messages.Take(5), running.Items);
        changes.Clear();
        var replacement = Enumerable.Range(0, 5).Select(index => MakeItem($"replacement-{index}")).ToArray();
        manager.Update(running, replacement);
        Assert.Equal(NotifyCollectionChangedAction.Replace, Assert.Single(changes).Action);
        Assert.Equal(replacement, running.Items);
    }

    private static AgentChatHistoryItem MakeItem(string text)
        => new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] };

    [Fact]
    public void SyncItems_ThousandsOfStableRunningItems_DoesNotReplaceUnchangedItems()
    {
        var items = Enumerable.Range(0, 3000).Select(index => MakeItem($"message-{index}")).ToArray();
        var manager = new AgentRunningItems(new AgentChatRunningItemCollection());
        var running = manager.Create(items);
        var notifications = 0;
        running.Items.CollectionChanged += (_, _) => notifications++;
        manager.Update(running, items);
        Assert.Equal(0, notifications);
        Assert.Equal(items, running.Items);
    }

    [Fact]
    public void SyncItems_ClearingThousandsOfItems_PublishesOneReset()
    {
        var manager = new AgentRunningItems(new AgentChatRunningItemCollection());
        var running = manager.Create(Enumerable.Range(0, 3000).Select(index => MakeItem($"message-{index}")).ToArray());
        var actions = new List<NotifyCollectionChangedAction>();
        running.Items.CollectionChanged += (_, change) => actions.Add(change.Action);
        manager.Update(running, []);
        Assert.Empty(running.Items);
        Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
    }

    [Fact]
    public void SyncItems_DoesNotFireReplace_WhenItemIsReferenceEqual()
    {
        var outer = new AgentChatRunningItemCollection();
        var sut = new AgentRunningItems(outer);

        var item = MakeItem("hello");
        var runningItem = sut.Create(item);

        var replacesFired = 0;
        runningItem.Items.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Replace)
            {
                replacesFired++;
            }
        };

        // Same reference — SyncItems must not fire Replace.
        sut.Update(runningItem, [item]);

        Assert.Equal(0, replacesFired);
    }

    [Fact]
    public void Update_DoesNotFireOuterReplace_WhenInnerItemsUnchanged()
    {
        var outer = new AgentChatRunningItemCollection();
        var sut = new AgentRunningItems(outer);

        var item = MakeItem("hello");
        var runningItem = sut.Create(item);

        var outerReplacesFired = 0;
        ((INotifyCollectionChanged)outer).CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Replace)
            {
                outerReplacesFired++;
            }
        };

        // Same references in the array — no inner Replace events → no outer SetItem.
        sut.Update(runningItem, [item]);

        Assert.Equal(0, outerReplacesFired);
    }

    [Fact]
    public void Update_InnerItemsChanged_DoesNotRaiseCollectionChanged_OnOuterCollection()
    {
        var outer = new AgentChatRunningItemCollection();
        var sut = new AgentRunningItems(outer);

        var item = MakeItem("hello");
        var runningItem = sut.Create(item);

        var outerReplacesFired = 0;
        ((INotifyCollectionChanged)outer).CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Replace)
            {
                outerReplacesFired++;
            }
        };

        // Option D: subscribing to the outer AgentChatRunningItemCollection receives no
        // Replace when only inner items changed.
        sut.Update(runningItem, [MakeItem("world")]);

        Assert.Equal(0, outerReplacesFired);
    }
}
