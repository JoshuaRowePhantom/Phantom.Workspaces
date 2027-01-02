using System.Collections.Specialized;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Llm.Tests;

public sealed partial class RemoteAgentChatTests
{
    [Fact]
    public async Task HistoryProjection_StreamingDeltas_PreserveUntouchedOccurrencesAndIgnoreRepeatedRevision()
    {
        var (transport, chat) = await AttachAsync();
        await using (chat)
        {
            static JsonElement Json(AgentChatHistoryItem item)
                => JsonSerializer.SerializeToElement(item, AIJsonUtilities.DefaultOptions);
            var first = new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("same", "one"), new FunctionCallContent("other", "two")],
            };
            var second = first with { Contents = [new TextContent("narration")] };
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += (_, _) => started.TrySetResult();
            await transport.SendAsync(Frame(2, new StreamingStartedEvent
            {
                RunId = "stream", Item = Json(first), Items = [Json(first), Json(second)], Revision = 4,
                Tokens = [new(new(7), [new(10), new(11)], 11), new(new(8), [new(1)], 1)],
            }));
            await started.Task;
            var owner = Assert.Single(chat.RunningItems);
            var untouched = owner.Items[1];
            var firstCall = owner.Items[0].Contents[0];
            var changes = new List<NotifyCollectionChangedAction>();
            owner.Items.CollectionChanged += (_, change) => changes.Add(change.Action);
            var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            owner.OwnedItems.DeltasApplied += (_, _) => applied.TrySetResult();
            var correction = new FunctionCallContent("other", "two",
                new Dictionary<string, object?> { ["argument"] = "changed" });
            var retry = first with
                { AssistantRunId = "retry-invocation", Contents = [new FunctionCallContent("same", "retry")] };
            var envelope = new RunningDeltaEnvelope(4, 5,
            [
                new(new(7), RunningMessageChangeKind.Replace, 0, -1,
                    first with { AssistantRunId = "invocation", Contents = [] },
                    [new(new(11), RunningContentChangeKind.Replace, 1, correction)], IsContentDelta: true),
                new(new(9), RunningMessageChangeKind.Append, 2, -1, retry with { Contents = [] },
                    [new(new(1), RunningContentChangeKind.Append, 0, retry.Contents[0])], IsContentDelta: true),
            ]);
            await transport.SendAsync(Frame(3, StreamingDeltaEvent.FromOwned("stream", envelope)));
            await applied.Task;
            Assert.Same(untouched, owner.Items[1]);
            Assert.Same(firstCall, owner.Items[0].Contents[0]);
            Assert.Equal("invocation", owner.AssistantRunId);
            Assert.Equal("retry-invocation", owner.Items[2].AssistantRunId);
            Assert.Equal([NotifyCollectionChangedAction.Replace, NotifyCollectionChangedAction.Add], changes);
            var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.UsageChanged += (_, _) => acknowledged.TrySetResult();
            await transport.SendAsync(Frame(4, StreamingDeltaEvent.FromOwned("stream", envelope)));
            await transport.SendAsync(Frame(5, new UsageChangedEvent { Usage = new Usage { TotalOutputTokenCount = 21 } }));
            await acknowledged.Task;
            Assert.Equal(2, changes.Count);
            Assert.Equal(new MessageOccurrence(7), owner.OwnedItems.OccurrenceAt(0));
            Assert.Equal(new MessageOccurrence(9), owner.OwnedItems.OccurrenceAt(2));
            Assert.Equal("changed", Assert.IsType<FunctionCallContent>(owner.Items[0].Contents[1])
                .Arguments!["argument"]!.ToString());
            Assert.Equal("retry", Assert.IsType<FunctionCallContent>(owner.Items[2].Contents[0]).Name);
            Assert.Equal(5, owner.OwnedItems.Revision);
        }
    }
}

public sealed partial class RemoteAgentSessionClientTests
{
    [Fact]
    public async Task StreamingDelta_RecoverySnapshotQueuedDeltaAndForeignEpoch_RespectOwnerFences()
    {
        var transport = new ReconnectTransport();
        var client = new RemoteAgentSessionClient(transport, new FakeTimeProvider());
        var attaching = RemoteAgentChat.AttachAsync(new RemoteAgentChatAttachOptions
        {
            Client = client, OpenRequest = AgentSessionProtocolCodecTests.Open(), ForegroundScheduler = TaskScheduler.Default,
        });
        static AgentSessionSnapshot Snapshot(string argument, long revision) => AgentSessionProtocolCodecTests.Snapshot() with
        {
            RunningItems = [JsonSerializer.SerializeToElement(new RemoteAgentChat.RemoteRunningItemState
            {
                RunId = "run", Revision = revision, Tokens = [new(new(7), [new(11)], 11)],
                Items = [new AgentChatHistoryItem
                {
                    Role = ChatRole.Assistant, Contents = [new FunctionCallContent("same", "tool",
                        new Dictionary<string, object?> { ["argument"] = argument })],
                }],
            }, AIJsonUtilities.DefaultOptions)],
        };
        await transport.SendAsync(0, Frame(1, new SessionSnapshotEvent { Snapshot = Snapshot("original", 1) }));
        await using var chat = await attaching;
        var originalOwner = Assert.Single(chat.RunningItems);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.UnexpectedlyDisconnected += (_, _) => disconnected.TrySetResult();
        await transport.SendAsync(0, Frame(2, new StreamingDeltaEvent
            { RunId = "run", BaseRevision = 2, Revision = 3, Changes = [] }));
        await disconnected.Task;
        Assert.Same(originalOwner, Assert.Single(chat.RunningItems));
        Assert.Equal(1, originalOwner.OwnedItems.Revision);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var appliedCount = 0;
        ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += (_, _) =>
        {
            foreach (var owner in chat.RunningItems)
                owner.OwnedItems.DeltasApplied += (_, _) =>
                {
                    appliedCount++;
                    applied.TrySetResult();
                };
        };
        var reconnecting = chat.ReconnectNowAsync();
        await transport.SendAsync(1, Frame(100, new SessionSnapshotEvent { Snapshot = Snapshot("baseline", 10) }));
        var corrected = new FunctionCallContent("same", "tool",
            new Dictionary<string, object?> { ["argument"] = "corrected" });
        var delta = new RunningDeltaEnvelope(10, 11,
            [new(new(7), RunningMessageChangeKind.Replace, 0, -1, null,
                [new(new(11), RunningContentChangeKind.Replace, 0, corrected)], IsContentDelta: true)]);
        await transport.SendAsync(1, Frame(101, StreamingDeltaEvent.FromOwned("run", delta)));
        await reconnecting;
        await applied.Task;
        var replacement = Assert.Single(chat.RunningItems);
        Assert.NotSame(originalOwner, replacement);
        Assert.Equal(11, replacement.OwnedItems.Revision);
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.UsageChanged += (_, _) => acknowledged.TrySetResult();
        await transport.SendAsync(1, Frame(102, StreamingDeltaEvent.FromOwned("run", delta)));
        await transport.SendAsync(1, Frame(103, new UsageChangedEvent { Usage = new Usage { TotalOutputTokenCount = 8 } }));
        await acknowledged.Task;
        Assert.Equal(1, appliedCount);
        Assert.Equal("corrected", Assert.IsType<FunctionCallContent>(replacement.Items[0].Contents[0])
            .Arguments!["argument"]!.ToString());
        var oldEpochRejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.UnexpectedlyDisconnected += (_, _) => oldEpochRejected.TrySetResult();
        var obsolete = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            new RuntimeEpoch { Value = Guid.NewGuid() }, 104, Guid.NewGuid(),
            StreamingDeltaEvent.FromOwned("run", delta with { BaseRevision = 11, Revision = 12 }));
        await transport.SendAsync(1, AgentSessionProtocolCodec.SerializeFrame(obsolete));
        await oldEpochRejected.Task;
        Assert.Same(replacement, Assert.Single(chat.RunningItems));
        Assert.Equal(11, replacement.OwnedItems.Revision);
        Assert.Empty(chat.History);
        Assert.Equal(2, transport.Opens.Count);
    }

    [Fact]
    public async Task StreamingDelta_RevisionGap_ReconnectsForSnapshotWithoutReplayingOrExecutingTools()
    {
        var transport = new ReconnectTransport();
        await using var client = await ConnectAsync(transport);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameReceived += (_, frame) => { if (frame.Sequence == 2) started.TrySetResult(); };
        await transport.SendAsync(0, Frame(2, new StreamingStartedEvent
        {
            RunId = "run", Item = JsonSerializer.SerializeToElement(
                new AgentChatHistoryItem { Role = ChatRole.Assistant }, AIJsonUtilities.DefaultOptions), Revision = 4,
        }));
        await started.Task;
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.UnexpectedlyDisconnected += (_, _) => disconnected.TrySetResult();
        await transport.SendAsync(0, Frame(3, new StreamingDeltaEvent
            { RunId = "run", BaseRevision = 5, Revision = 6, Changes = [] }));
        await disconnected.Task;
        var reconnecting = client.ReconnectAsync();
        Assert.Equal(2, transport.Opens.Count);
        Assert.Equal("attach", transport.Opens[1].GetProperty("open-intent").GetString());
        Assert.False(transport.Opens[1].TryGetProperty("replay-cursor", out _));
        await transport.SendAsync(1, Frame(100, new SessionSnapshotEvent
            { Snapshot = AgentSessionProtocolCodecTests.Snapshot() }));
        await reconnecting;
        Assert.Equal(100, client.LastAppliedCursor!.Value.Sequence);
    }
}
