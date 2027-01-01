using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class MixedOwnedAppendTests
{
    [AvaloniaTheory]
    [InlineData(64, "distinct")]
    [InlineData(128, "distinct")]
    [InlineData(512, "distinct")]
    [InlineData(64, "duplicate")]
    [InlineData(128, "duplicate")]
    [InlineData(512, "duplicate")]
    [InlineData(64, "supplemental")]
    [InlineData(128, "supplemental")]
    [InlineData(512, "supplemental")]
    [InlineData(64, "inline-first")]
    [InlineData(128, "inline-first")]
    [InlineData(512, "inline-first")]
    [InlineData(64, "result-last")]
    [InlineData(128, "result-last")]
    [InlineData(512, "result-last")]
    [InlineData(64, "supplemental-last")]
    [InlineData(128, "supplemental-last")]
    [InlineData(512, "supplemental-last")]
    public async Task MixedAppend_RetainsFirstWinnerAndRepairsOnlyChangedPendingOwners(int count, string scenario)
    {
        var duplicate = scenario != "distinct";
        var items = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(items);
        var initial = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "mixed-append",
            Contents = scenario == "inline-first"
                ? [new FunctionCallContent("a", "read"), new FunctionResultContent("a", "original winner")]
                : [new FunctionCallContent("a", "read")],
        };
        var running = producer.Create(initial);
        running.AssistantRunId = initial.AssistantRunId;
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(new ObservableCollection<AgentChatHistoryItem>(), items, () => false, sink);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        var owner = slot.Model;
        var group = Assert.IsType<ToolCallGroupHtmlModel>(slot.Group);
        if (scenario.StartsWith("supplemental", StringComparison.Ordinal))
        {
            owner.AddSupplementalResult(new("a", "supplemental winner"));
            group.RefreshOwnedInlineResults(owner, ["a"]);
        }
        var originalId = owner.BuildHtml();
        var visits = owner.ContentIndexVisits;
        var formats = owner.ToolBindingRenderCount;
        var renders = owner.RenderPasses;
        var pendingVisits = group.PendingMetadataVisits;
        var firstToken = running.OwnedItems.CaptureTokens()[0].Contents[0];
        var next = new FunctionCallContent(duplicate ? "a" : "b", "write");
        var result = new FunctionResultContent("a", "first winner");
        var shadow = new FunctionResultContent(duplicate ? "a" : "b", "second result");
        if (scenario.EndsWith("-last", StringComparison.Ordinal)) await Append(next, result, shadow);
        else await Append(result, next, shadow);
        Assert.Empty(group.PendingToolNames);
        Assert.Equal(2, group.CallCount);
        Assert.Equal(["read", "write"], group.DistinctToolNames);
        Assert.InRange(owner.ToolBindingRenderCount - formats, 0, 4);
        var expected = scenario == "inline-first" ? "original winner" : "first winner";
        var firstResults = Results(owner.BuildHtml());
        Assert.Equal(duplicate ? 2 : 1, firstResults.Count(result => result == expected));
        Assert.Equal(duplicate ? 0 : 1, firstResults.Count(result => result == "second result"));
        Assert.DoesNotContain("supplemental winner", firstResults);
        formats = owner.ToolBindingRenderCount;
        for (var index = 2; index < count; index++)
        {
            var id = duplicate ? "a" : $"call-{index}";
            await Append(new FunctionCallContent(id, "write"), new FunctionResultContent(id, $"shadow-{index}"));
            Assert.Empty(group.PendingToolNames);
        }
        Assert.Equal((count - 1) * 2 + 1, owner.ContentIndexVisits - visits);
        Assert.Equal(renders, owner.RenderPasses);
        Assert.InRange(owner.ToolBindingRenderCount - formats, 0, (count - 2) * 2);
        Assert.InRange(group.PendingMetadataVisits - pendingVisits, count - 1, count * 3);
        Assert.Equal(count, group.CallCount);
        Assert.Equal(["read", "write"], group.DistinctToolNames);
        Assert.Equal(firstToken, running.OwnedItems.CaptureTokens()[0].Contents[0]);
        Assert.Same(slot, Assert.Single(Assert.Single(model.RunningModels).MessageSlots));
        Assert.Same(owner, slot.Model);
        Assert.Same(group, slot.Group);
        Assert.Equal(duplicate ? count : 1, Results(owner.BuildHtml()).Count(result => result == expected));
        Assert.Contains("read", originalId);
        model.Dispose();
        await model.HistoryProjectionSettled;

        async Task Append(params AIContent[] contents)
        {
            var tokens = running.OwnedItems.CaptureTokens()[0];
            var revision = running.OwnedItems.Revision;
            Assert.True(producer.ApplyDeltas(running, new(revision, revision + 1,
                [new(tokens.Message, RunningMessageChangeKind.Replace, 0, -1, initial with { Contents = [] },
                    contents.Select((content, index) => new RunningContentDelta(new(tokens.LastContent + index + 1),
                        RunningContentChangeKind.Append, owner.Source.Contents.Count + index, content)).ToArray(),
                    IsContentDelta: true)])));
            await model.DrainHistoryAsync();
        }
    }

    [AvaloniaTheory]
    [InlineData(64)]
    [InlineData(128)]
    [InlineData(512)]
    public async Task MixedAppend_NonflatTargetsShareTheRetainedFirstWinner(int count)
    {
        var items = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(items);
        var source = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "nonflat-mixed",
            Contents = [new TextContent("retained narration"), new FunctionCallContent("a", "read")],
        };
        var running = producer.Create(source);
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(new ObservableCollection<AgentChatHistoryItem>(), items, () => false, sink);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        var owner = slot.Model;
        Assert.Null(slot.Group);
        var visits = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        await Append(new FunctionResultContent("a", "retained first winner"), new FunctionCallContent("a", "write"),
            new FunctionResultContent("a", "shadow"));
        Assert.Equal(2, Results(owner.BuildHtml()).Count(result => result == "retained first winner"));
        var formats = owner.ToolBindingRenderCount;
        for (var index = 2; index < count; index++)
            await Append(new FunctionCallContent("a", "write"), new FunctionResultContent("a", $"shadow-{index}"));
        Assert.Equal((count - 1) * 2 + 1, owner.ContentIndexVisits - visits);
        Assert.Equal(renders, owner.RenderPasses);
        Assert.InRange(owner.ToolBindingRenderCount - formats, 0, (count - 2) * 2);
        Assert.Equal(count, Results(owner.BuildHtml()).Count(result => result == "retained first winner"));
        Assert.Same(slot, Assert.Single(Assert.Single(model.RunningModels).MessageSlots));
        model.Dispose();
        await model.HistoryProjectionSettled;

        async Task Append(params AIContent[] contents)
        {
            var tokens = running.OwnedItems.CaptureTokens()[0];
            var revision = running.OwnedItems.Revision;
            Assert.True(producer.ApplyDeltas(running, new(revision, revision + 1,
                [new(tokens.Message, RunningMessageChangeKind.Replace, 0, -1, source with { Contents = [] },
                    contents.Select((content, index) => new RunningContentDelta(new(tokens.LastContent + index + 1),
                        RunningContentChangeKind.Append, owner.Source.Contents.Count + index, content)).ToArray(),
                    IsContentDelta: true)])));
            await model.DrainHistoryAsync();
        }
    }

    private static string[] Results(string html) => Regex.Matches(html, "data-details-target=\"([^\"]+)\"")
        .Select(match =>
        {
            using var json = JsonDocument.Parse(WebUtility.HtmlDecode(match.Groups[1].Value));
            return json.RootElement.TryGetProperty("Result", out var result) ? result.GetString() : null;
        }).OfType<string>().ToArray();

    [Fact]
    public void MixedAppend_IneligibleResultRejectsBeforeChangingRetainedOwnership()
    {
        var source = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent("a", "read")],
        };
        var sink = new RecordingChatOutputHtmlSink();
        var model = new ChatMessageHtmlModel(0, "message", source, () => false, sink,
            ownsFrozenContents: true, contentOccurrences: [new(1)]);
        model.SetIsInsideMessageLevelToolGroup(true, emit: false);
        model.BuildHtml();
        model.IsInserted = true;
        var visits = model.ContentIndexVisits;
        var renders = model.RenderPasses;
        var call = new FunctionCallContent("b", "write");
        var result = new FunctionResultContent("a", "not adjacent to a");
        Assert.False(model.TryAppendOwnedCalls(source with { Contents = [source.Contents[0], call, result] },
            new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                [new(new(2), RunningContentChangeKind.Append, 1, call),
                    new(new(3), RunningContentChangeKind.Append, 2, result)], IsContentDelta: true),
            "group-body", out var changedClaims));
        Assert.Empty(changedClaims);
        Assert.Same(source, model.Source);
        Assert.Equal(visits, model.ContentIndexVisits);
        Assert.Equal(renders, model.RenderPasses);
        Assert.Empty(sink.Commands);
    }
}
