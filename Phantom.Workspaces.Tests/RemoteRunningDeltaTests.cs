using System.Collections;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Services.AgentSessions;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteAgentSessionHostTests
{
    [Theory]
    [InlineData(64)]
    [InlineData(128)]
    public async Task HistoryOwner_RunningDeltas_MiddleCorrectionsOnlyVisitTheirAddressedOccurrence(int count)
    {
        await using var fixture = new HostFixture();
        var manager = new AgentRunningItems(fixture.RunningItems);
        var running = manager.Create(Enumerable.Range(0, count).Select(index => new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, Contents = [new FunctionCallContent($"call-{index}", "tool")],
        }).ToArray());
        await fixture.Runtime.DrainPublicationsAsync();
        var capturedBefore = fixture.Runtime.RunningCapturedContentCount;
        var visitsBefore = fixture.Runtime.RunningMetadataVisits;
        var middle = count / 2;
        for (var revision = 0; revision < count; revision++)
        {
            manager.ApplyDeltas(running, new(revision, revision + 1,
            [
                new(new(middle + 1), RunningMessageChangeKind.Replace, middle, -1,
                    new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = new ForbiddenRunningView() },
                    [new(new(1), RunningContentChangeKind.Replace, 0,
                        new FunctionCallContent($"call-{middle}", "corrected",
                            new Dictionary<string, object?> { ["revision"] = revision }))]),
            ]));
            await fixture.Runtime.DrainPublicationsAsync();
        }
        Assert.Equal(count, fixture.Runtime.RunningCapturedContentCount - capturedBefore);
        Assert.Equal(2L * count, fixture.Runtime.RunningMetadataVisits - visitsBefore);
        var snapshot = await fixture.Runtime.CaptureSnapshotAsync();
        var baseline = Assert.Single(snapshot.RunningItems)
            .Deserialize<RemoteAgentChat.RemoteRunningItemState>(AIJsonUtilities.DefaultOptions)!;
        Assert.Equal(count, baseline.Items.Count);
        Assert.Equal(count, baseline.Revision);
        for (var index = 0; index < count; index++)
        {
            var call = Assert.IsType<FunctionCallContent>(Assert.Single(baseline.Items[index].Contents));
            Assert.Equal($"call-{index}", call.CallId);
            Assert.Equal(index == middle ? "corrected" : "tool", call.Name);
        }
        Assert.Equal((count - 1).ToString(),
            Assert.IsType<FunctionCallContent>(baseline.Items[middle].Contents[0]).Arguments!["revision"]!.ToString());
    }

    [Theory]
    [InlineData(64)]
    [InlineData(128)]
    public async Task HistoryOwner_RunningDeltas_TransmitOnlyChangedContentsAndCompleteInOrder(int count)
    {
        await using var fixture = new HostFixture();
        await using var attachment = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
            { AttachmentToken = "delta-observer", Channel = fixture.Channel });
        var manager = new AgentRunningItems(fixture.RunningItems);
        var running = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant });
        var capturedBefore = fixture.Runtime.RunningCapturedContentCount;
        var visitsBefore = fixture.Runtime.RunningMetadataVisits;
        for (var index = 0; index < count; index++)
        {
            var call = new FunctionCallContent($"call-{index}", "tool",
                new Dictionary<string, object?> { ["argument"] = index });
            manager.ApplyDeltas(running, new(index, index + 1,
            [
                new(new(1), RunningMessageChangeKind.Replace, 0, -1,
                    new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = new ForbiddenRunningView() },
                    [new(new(index + 1), RunningContentChangeKind.Append, index, call)]),
            ]));
            await fixture.Runtime.DrainPublicationsAsync();
            call.Arguments!["argument"] = "mutated after capture";
        }
        Assert.Equal(count, fixture.Runtime.RunningCapturedContentCount - capturedBefore);
        Assert.InRange(fixture.Runtime.RunningMetadataVisits - visitsBefore, count, 3L * count);
        var snapshot = await fixture.Runtime.CaptureSnapshotAsync();
        var baseline = Assert.Single(snapshot.RunningItems)
            .Deserialize<RemoteAgentChat.RemoteRunningItemState>(AIJsonUtilities.DefaultOptions)!;
        Assert.Equal(count, baseline.Revision);
        Assert.Equal(count, Assert.Single(baseline.Tokens!).Contents.Count);
        var calls = Assert.Single(baseline.Items).Contents.Cast<FunctionCallContent>().ToArray();
        Assert.Equal(count, calls.Length);
        for (var index = 0; index < count; index++)
            Assert.Equal(index.ToString(), calls[index].Arguments!["argument"]!.ToString());
        manager.Remove(running);
        await fixture.Runtime.PublishAsync(new SessionTerminalEvent
            { Reason = "delta-barrier", CompletionState = JsonSerializer.SerializeToElement(true) },
            ct: TestContext.Current.CancellationToken);
        var frames = new List<AgentSessionServerFrame>();
        while (true)
        {
            var frame = AgentSessionProtocolCodec.DeserializeFrame(
                await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken));
            frames.Add(frame);
            if (frame.Type == "session-terminal") break;
        }
        var deltas = frames.Where(frame => frame.Type == "streaming-delta").ToArray();
        Assert.Equal(count, deltas.Length);
        Assert.DoesNotContain(frames, frame => frame.Type == "streaming-updated");
        long bytes = 0;
        foreach (var frame in deltas)
        {
            bytes += Encoding.UTF8.GetByteCount(AgentSessionProtocolCodec.SerializeFrame(frame).GetRawText());
            var delta = Assert.IsType<StreamingDeltaEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame));
            var changed = Assert.Single(delta.Changes);
            Assert.Single(changed.Contents);
            Assert.Empty(changed.Item!.Value.Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!.Contents);
        }
        Assert.InRange(bytes, count, 2400L * count);
        var completed = Assert.IsType<StreamingCompletedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                Assert.Single(frames, frame => frame.Type == "streaming-completed")));
        var final = Assert.Single(completed.Items!)
            .Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!;
        Assert.Equal(Enumerable.Range(0, count).Select(index => $"call-{index}"),
            final.Contents.Cast<FunctionCallContent>().Select(call => call.CallId));
        Assert.True(deltas[^1].Sequence < frames.Single(frame => frame.Type == "streaming-completed").Sequence);
    }

    private sealed class ForbiddenRunningView : IReadOnlyList<AIContent>
    {
        public int Count => throw new InvalidOperationException("The whole running message was visited.");
        public AIContent this[int index] => throw new InvalidOperationException();
        public IEnumerator<AIContent> GetEnumerator() => throw new InvalidOperationException();
        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
    }
}
