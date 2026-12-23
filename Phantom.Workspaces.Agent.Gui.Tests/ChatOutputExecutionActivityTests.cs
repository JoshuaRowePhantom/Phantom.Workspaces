using Avalonia.Headless.XUnit;
using GitHub.Copilot;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ChatOutputExecutionActivityTests
{
    private sealed class ActivitySink : IChatOutputHtmlSink
    {
        internal readonly List<ChatOutputActivityPatch> Activity = [];
        internal readonly List<string> Html = [];
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content) => this.Html.Add(content);
        public void RemoveContent(string path) { }
        public void ScrollToBottom() { }
        public void PatchActivity(ChatOutputActivityPatch patch) => this.Activity.Add(patch);
    }

    [AvaloniaFact]
    public async Task ActivityProjection_T4OnlyExecuting_DeliversIndependentNarrowStateWithoutBodyRendering()
    {
        var source = new AgentExecutionActivitySource();
        var sink = new ActivitySink();
        using var model = new ChatOutputHtmlModel([], [], () => false, sink);
        await model.HistoryLoaded;
        model.AttachExecutionActivity(source);
        var time = DateTimeOffset.Parse("2026-12-19T20:00:00Z");
        var names = new[] { "read_agent", "powershell", "write_agent", "task" };
        var starts = names.Select((name, index) => new ToolExecutionStartEvent
        {
            Id = Guid.NewGuid(), Timestamp = time.AddSeconds(index * 2),
            Data = new ToolExecutionStartData { ToolCallId = "t" + index, ToolName = name },
        }).ToArray();
        for (var index = 0; index < starts.Length; index++)
        {
            source.Observe(starts[index]);
            if (index < 3) source.Observe(new ToolExecutionCompleteEvent
            {
                Id = Guid.NewGuid(), Timestamp = time.AddSeconds(index * 2 + 1),
                Data = new ToolExecutionCompleteData { ToolCallId = "t" + index, Success = true },
            });
        }
        await model.DrainHistoryAsync();
        Assert.Equal(starts[3].Id.ToString("N"), Assert.Single(source.CaptureSnapshot().Invocations).Key);
        Assert.Equal("Working", Assert.Single(sink.Activity[^1].Invocations).State);
        Assert.Equal(starts[3].Id.ToString("N"), sink.Activity[^1].Invocations[0].Key);
        Assert.DoesNotContain(sink.Html, html => html.Contains("tool-invocation-status"));
        foreach (var start in starts)
        {
            var call = CopilotToolEventMapper.MapToolStart(start);
            var html = ChatOutputHtmlRenderer.RenderOwnedToolCallPair("pair", "pair", call, null);
            Assert.Contains("data-execution-key=\"" + start.Id.ToString("N") + "\"", html);
            Assert.Equal(2, html.Split("tool-invocation-label").Length - 1);
            Assert.Contains("data-active=\"false\"", html);
        }
        var before = sink.Activity.Count;
        model.Dispose();
        source.Observe(new AbortEvent { Id = Guid.NewGuid(), Timestamp = time.AddSeconds(10), Data = new() { Reason = AbortReason.UserInitiated } });
        await model.HistoryProjectionSettled;
        Assert.Equal(before, sink.Activity.Count);
    }

    [Fact]
    public void ActivityWire_ImmutableSnapshotAndDeltas_RoundtripSameAuthority()
    {
        var source = new AgentExecutionActivitySource();
        var mirror = new AgentExecutionActivitySource();
        using var forwarding = source.SubscribeAndCapture(value => mirror.Apply(value));
        source.Observe(new ToolExecutionStartEvent
        {
            Id = Guid.NewGuid(), Timestamp = DateTimeOffset.Parse("2026-12-19T20:00:00Z"),
            Data = new ToolExecutionStartData { ToolCallId = "call", ToolName = "task" },
        });
        var snapshot = mirror.CaptureSnapshot();
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            new RuntimeEpoch { Value = Guid.NewGuid() }, 1, Guid.NewGuid(),
            new ExecutionActivityChangedEvent { Activity = snapshot });
        var wire = AgentSessionProtocolCodec.SerializeFrame(frame);
        var decoded = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
            AgentSessionProtocolCodec.DeserializeFrame(wire));
        var activity = Assert.IsType<ExecutionActivityChangedEvent>(decoded).Activity;
        Assert.Equal(snapshot.Epoch, activity.Epoch);
        Assert.Equal(snapshot.Revision, activity.Revision);
        Assert.Equal(snapshot.Root, activity.Root);
        Assert.Equal(snapshot.Invocations, activity.Invocations);
        var patch = new ChatOutputActivityPatch(activity.Epoch, activity.Revision, activity.Reset,
            activity.Root.ToString(), activity.Invocations.Select(item =>
                new ChatOutputInvocationActivity(item.Key, item.State.ToString(),
                    Enumerable.Range(0, 80).Select(index => index.ToString("D32")).ToArray())).ToArray());
        var commands = ChatOutputBrowserCommands.Activity(patch, "generation").ToArray();
        Assert.Equal(8, commands.Length);
        Assert.All(commands, command => Assert.True(ChatOutputDomCommands.EncodedBytes(command) < 65536));
        Assert.DoesNotContain(commands, command => command.Contains("\"body\"") || command.Contains("\"summary\""));
    }

    [Fact]
    public void ActivityProjection_ActualUserInputSignal_IsWaitingNotThinkingAndOldSnapshotCannotOverwrite()
    {
        var source = new AgentExecutionActivitySource();
        var mirror = new AgentExecutionActivitySource();
        using var forwarding = source.SubscribeAndCapture(mirror.Apply);
        var initial = mirror.CaptureSnapshot();
        var time = DateTimeOffset.Parse("2026-12-19T20:00:00Z");
        source.Observe(new UserInputRequestedEvent { Id = Guid.NewGuid(), Timestamp = time, Data = new() { RequestId = "synthetic", Question = "Synthetic input" } });
        Assert.Equal(AgentExecutionState.WaitingForInput, mirror.CaptureSnapshot().Root);
        Assert.Empty(mirror.CaptureSnapshot().Invocations);
        mirror.Apply(initial);
        Assert.Equal(AgentExecutionState.WaitingForInput, mirror.CaptureSnapshot().Root);
        source.Observe(new UserInputCompletedEvent { Id = Guid.NewGuid(), Timestamp = time.AddSeconds(1), Data = new() { RequestId = "synthetic" } });
        Assert.Equal(AgentExecutionState.Unknown, mirror.CaptureSnapshot().Root);
        Assert.Empty(mirror.CaptureSnapshot().Invocations);
    }
}
