using System.Collections.Specialized;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class AgentChatHistoryCollectionTests
{
    [Fact]
    public void PromotionTokenLookup_TracksCapturedRangesAndLiveDeltaRetirement()
    {
        var row = new AgentChatHistoryItem { Contents = [new TextContent("value")] };
        var messages = new AgentChatMessageCollection();
        messages.Apply(new(NotifyCollectionChangedAction.Reset), [row, row],
            [new(new(7), [new(11)], 11), new(new(8), [new(12)], 12)], 3);
        messages.Move(0, 1);
        Assert.True(messages.TryCaptureTokens(new(7), out var original));
        Assert.Equal([new ContentOccurrence(11)], original!.Contents);
        messages.Apply(new(NotifyCollectionChangedAction.Replace, new[] { row }, new[] { row }, 1), [row],
            [new(new(9), [new(19)], 19)], 4);
        Assert.False(messages.TryCaptureTokens(new(7), out _));
        Assert.True(messages.TryCaptureTokens(new(9), out var replacement));
        Assert.Equal([new ContentOccurrence(19)], replacement!.Contents);
        messages.Apply(new(NotifyCollectionChangedAction.Remove, new[] { row }, 0), []);
        Assert.False(messages.TryCaptureTokens(new(8), out _));
        messages.ApplyDeltas(new(4, 5,
            [new(new(9), RunningMessageChangeKind.Replace, 0, -1, null,
                [new(new(20), RunningContentChangeKind.Append, 1, new TextContent("next"))], IsContentDelta: true)]));
        Assert.True(messages.TryCaptureTokens(new(9), out var extended));
        Assert.Equal([new ContentOccurrence(19), new ContentOccurrence(20)], extended!.Contents);
        messages.RestoreBaseline([row], [new(new(30), [new(31)], 31)], 6);
        Assert.False(messages.TryCaptureTokens(new(9), out _));
        Assert.True(messages.TryCaptureTokens(new(30), out _));
        messages.Clear();
        Assert.False(messages.TryCaptureTokens(new(30), out _));
        messages.Add(row);
        Assert.True(messages.TryCaptureTokens(messages.OccurrenceAt(0), out _));
    }

    [Fact]
    public void Promotion_CapturesExactOwnerRevisionAndOccurrences_NotMessageEquality()
    {
        var row = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent("same", "tool", new Dictionary<string, object?>())],
        };
        var operations = new AgentRunningItems(new AgentChatRunningItemCollection());
        var first = operations.Create(row, row);
        var second = operations.Create(row);
        var tickets = operations.CapturePromotions(first, 0, 2);
        var other = Assert.Single(operations.CapturePromotions(second, 0, 1));
        Assert.All(tickets, ticket => Assert.Same(first, ticket.Owner));
        Assert.NotEqual(tickets[0].Tokens.Message, tickets[1].Tokens.Message);
        Assert.Equal(tickets[0].Tokens.Message, other.Tokens.Message);
        Assert.NotSame(tickets[0].Owner, other.Owner);
        var originalTokens = first.OwnedItems.CaptureTokens();
        operations.ApplyDeltas(first, new(0, 1,
        [
            new(tickets[0].Tokens.Message, RunningMessageChangeKind.Remove, 0, -1, null, []),
            new(tickets[1].Tokens.Message, RunningMessageChangeKind.Remove, 0, -1, null, []),
        ]));
        Assert.Equal(originalTokens.Select(token => token.Message),
            tickets.Select(ticket => ticket.Tokens.Message));
        Assert.Equal(originalTokens.SelectMany(token => token.Contents),
            tickets.SelectMany(ticket => ticket.Tokens.Contents));
        Assert.All(tickets, ticket => Assert.True(ticket.Revision < first.OwnedItems.Revision));
    }

    [Fact]
    public void Promotion_NotificationCarriesImmutablePerRowTickets_AndTracksExactAdmission()
    {
        var row = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("same")] };
        var operations = new AgentRunningItems(new AgentChatRunningItemCollection());
        var owner = operations.Create(row, row);
        var tickets = operations.CapturePromotions(owner, 0, 2);
        var history = new AgentChatHistoryCollection();
        AgentChatHistoryPromotionEventArgs? notification = null;
        ((INotifyCollectionChanged)history).CollectionChanged += (_, change) =>
            notification = Assert.IsType<AgentChatHistoryPromotionEventArgs>(change);
        history.AddPromoted([row with { }, row with { }], tickets);
        Assert.Equal(0, notification!.NewStartingIndex);
        Assert.Equal(tickets.Select(ticket => ticket.Tokens.Message),
            notification.Promotions.Select(ticket => ticket!.Tokens.Message));
        Assert.All(tickets, ticket => Assert.True(history.HasPromotion(owner, ticket.Tokens.Message)));
        Assert.False(history.HasPromotion(operations.Create(row), tickets[0].Tokens.Message));
        Assert.Throws<ArgumentException>(() => history.AddPromoted([row], tickets));
        Assert.Throws<InvalidOperationException>(() => history.AddPromoted([row], [tickets[0]]));
        Assert.Equal(2, history.Count);
        var wrongPayload = row with { Contents = [] };
        var fresh = Assert.Single(operations.CapturePromotions(operations.Create(row), 0, 1));
        Assert.Throws<ArgumentException>(() => history.AddPromoted([wrongPayload], [fresh]));
        Assert.False(history.HasPromotion(fresh.Owner, fresh.Tokens.Message));
        Assert.Equal(2, history.Count);
    }

    [Fact]
    public void Promotion_MixedOrdinaryAndDifferentOwnerRows_PreservesExplicitRowMapping()
    {
        var row = new AgentChatHistoryItem { Contents = [new TextContent("identical")] };
        var operations = new AgentRunningItems(new AgentChatRunningItemCollection());
        var first = operations.Create(row);
        var second = operations.Create(row);
        var tickets = new AgentChatHistoryPromotion?[]
        {
            Assert.Single(operations.CapturePromotions(second, 0, 1)),
            null,
            Assert.Single(operations.CapturePromotions(first, 0, 1)),
        };
        var history = new AgentChatHistoryCollection();
        AgentChatHistoryPromotionEventArgs? change = null;
        ((INotifyCollectionChanged)history).CollectionChanged += (_, value) =>
            change = Assert.IsType<AgentChatHistoryPromotionEventArgs>(value);
        history.AddPromoted([row, row, row], tickets);
        Assert.Same(second, change!.Promotions[0]!.Owner);
        Assert.Null(change.Promotions[1]);
        Assert.Same(first, change.Promotions[2]!.Owner);
        Assert.Throws<ArgumentOutOfRangeException>(() => operations.CapturePromotions(first, 1, 1));
    }

    [Fact]
    public async Task WaitForProjectionTurn_RechecksReadinessBeforeAllowingAnotherOwnerMutation()
    {
        var history = new AgentChatHistoryCollection();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var observer = history.RegisterProjectionCapacity(() =>
        {
            if (Interlocked.Increment(ref calls) != 2) return Task.CompletedTask;
            blocked.TrySetResult();
            return release.Task;
        });
        var waiting = history.WaitForProjectionTurnAsync(CancellationToken.None);
        await blocked.Task;
        Assert.False(waiting.IsCompleted);
        release.SetResult();
        await waiting;
        Assert.InRange(calls, 4, 10);
    }

    [Fact]
    public async Task WaitForProjectionTurn_CallerCancellation_DoesNotCancelProjection()
    {
        var history = new AgentChatHistoryCollection();
        var projection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observer = history.RegisterProjectionCapacity(() => projection.Task);
        using var cancellation = new CancellationTokenSource();
        var waiting = history.WaitForProjectionTurnAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.False(projection.Task.IsCompleted);
        projection.SetResult();
        await history.WaitForProjectionTurnAsync(CancellationToken.None);
    }

    [Fact]
    public void ContainsReference_DuplicatesValueEqualRowsAndReset_KeepExactOccurrenceCounts()
    {
        var first = new AgentChatHistoryItem { Role = ChatRole.Assistant };
        var equal = first with { };
        var history = new AgentChatHistoryCollection();
        history.AddRange([first, first, equal]);
        history.RemoveAt(0);
        Assert.True(history.ContainsReference(first));
        history.RemoveAt(0);
        Assert.False(history.ContainsReference(first));
        Assert.True(history.ContainsReference(equal));
        history.ReplaceAll([first]);
        Assert.True(history.ContainsReference(first));
        Assert.False(history.ContainsReference(equal));
        history.Insert(0, equal);
        Assert.True(history.Remove(first));
        Assert.True(history.ContainsReference(first));
        Assert.False(history.ContainsReference(equal));
        history.Clear();
        Assert.False(history.ContainsReference(first));
        Assert.False(history.ContainsReference(equal));
    }

    [Fact]
    public void SubscribeAndCapture_BaselineThenRangeAndReset_AreDeliveredOnce()
    {
        var first = new AgentChatHistoryItem();
        var next = first with { Role = ChatRole.Assistant };
        var history = new AgentChatHistoryCollection();
        history.Add(first);
        AgentChatHistoryItem[]? baseline = null;
        var changes = new List<NotifyCollectionChangedEventArgs>();
        history.SubscribeAndCapture((_, change) => changes.Add(change), value => baseline = value);
        history.AddRange([next, first]);
        history.ReplaceAll([next]);
        Assert.Same(first, Assert.Single(baseline!));
        Assert.Equal([NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Reset],
            changes.Select(change => change.Action));
        Assert.Equal([next, first], changes[0].NewItems!.Cast<AgentChatHistoryItem>());
    }

    [Fact]
    public void SubscribeAndCapture_FailedInitialization_DetachesHandler()
    {
        var history = new AgentChatHistoryCollection();
        var calls = 0;
        var error = new InvalidOperationException("capture failed");
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() =>
            history.SubscribeAndCapture((_, _) => calls++, _ => throw error)));
        history.Add(new AgentChatHistoryItem());
        Assert.Equal(0, calls);
    }
}
