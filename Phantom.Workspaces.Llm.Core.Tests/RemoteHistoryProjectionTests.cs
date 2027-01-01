using System.Collections.Specialized;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Llm.Tests;

public sealed partial class RemoteAgentChatTests
{
    [Fact]
    public async Task HistoryProjection_DisposalCancelsOwnedCapacityWaitWithoutCompletingTheExternalBarrier()
    {
        var (transport, chat) = await AttachAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var capacity = chat.History.RegisterProjectionCapacity(() =>
        {
            entered.TrySetResult();
            return release.Task;
        });
        await transport.SendAsync(Frame(2, new HistoryAppendedEvent
        {
            Item = JsonSerializer.SerializeToElement(
                new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("first")] },
                AIJsonUtilities.DefaultOptions),
        }));
        await entered.Task;
        Assert.Empty(chat.History);
        await chat.DisposeAsync();
        Assert.False(release.Task.IsCompleted);
    }

    [Fact]
    public async Task HistoryProjection_CapacityStopsReceiveWorkerBeforeNextOrderedFrame()
    {
        var (transport, chat) = await AttachAsync();
        await using (chat)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var capacity = chat.History.RegisterProjectionCapacity(() =>
            {
                if (chat.History.Count == 0) return Task.CompletedTask;
                entered.TrySetResult();
                return release.Task;
            });
            static JsonElement Item(string text) => JsonSerializer.SerializeToElement(
                new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent(text)] },
                AIJsonUtilities.DefaultOptions);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ((INotifyCollectionChanged)chat.History).CollectionChanged += (_, _) =>
            {
                if (chat.History.Count == 2) completed.TrySetResult();
            };
            await transport.SendAsync(Frame(2, new HistoryAppendedEvent { Item = Item("first") }));
            await entered.Task;
            await transport.SendAsync(Frame(3, new HistoryAppendedEvent { Item = Item("second") }));
            Assert.Single(chat.History);
            release.TrySetResult();
            await completed.Task;
            Assert.Equal(["first", "second"], chat.History.Select(item => ((TextContent)item.Contents[0]).Text));
        }
    }

    [Fact]
    public async Task HistoryProjection_NonemptySnapshotPublishesOneOrderedReset()
    {
        var (transport, chat) = await AttachAsync();
        await using (chat)
        {
            const int count = 12000;
            var history = Enumerable.Range(0, count).Select(index => JsonSerializer.SerializeToElement(
                new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"item-{index}")] },
                AIJsonUtilities.DefaultOptions)).ToArray();
            var notifications = new List<NotifyCollectionChangedAction>();
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ((INotifyCollectionChanged)chat.History).CollectionChanged += (_, change) =>
            {
                notifications.Add(change.Action);
                if (chat.History.Count == count) loaded.TrySetResult();
            };
            await transport.SendAsync(Frame(2, new SessionSnapshotEvent
            {
                Snapshot = AgentSessionProtocolCodecTests.Snapshot() with { History = history },
            }));
            await loaded.Task;
            Assert.Equal([NotifyCollectionChangedAction.Reset], notifications);
            Assert.Equal(count, chat.History.Count);
            Assert.Equal("item-0", ((TextContent)chat.History[0].Contents[0]).Text);
            Assert.Equal("item-11999", ((TextContent)chat.History[^1].Contents[0]).Text);
        }
    }
}
