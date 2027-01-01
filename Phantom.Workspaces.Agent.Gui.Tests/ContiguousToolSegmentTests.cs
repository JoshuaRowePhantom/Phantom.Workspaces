using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ContiguousToolSegmentTests
{
    [Theory]
    [InlineData(64)]
    [InlineData(128)]
    [InlineData(512)]
    public void OwnedFlatCallResultAppends_IndexAndFormatOnlyTheNewPair(int count)
    {
        var source = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent("call-0", "read"), new FunctionResultContent("call-0", "result-0")],
        };
        var sink = new RecordingChatOutputHtmlSink();
        var model = new ChatMessageHtmlModel(0, "message", source, () => false, sink,
            ownsFrozenContents: true, contentOccurrences: [new(1), new(2)]);
        model.SetIsInsideMessageLevelToolGroup(true, emit: false);
        model.BuildHtml();
        model.IsInserted = true;
        var visits = model.ContentIndexVisits;
        var formats = model.ToolBindingRenderCount;
        var renders = model.RenderPasses;
        for (var index = 1; index < count; index++)
        {
            var call = new FunctionCallContent($"call-{index}", "read");
            var result = new FunctionResultContent(call.CallId, $"result-{index}");
            var incoming = model.Source with { Contents = [.. model.Source.Contents, call, result] };
            Assert.True(model.TryAppendOwnedCalls(incoming, new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                [new(new(index * 2 + 1), RunningContentChangeKind.Append, index * 2, call),
                    new(new(index * 2 + 2), RunningContentChangeKind.Append, index * 2 + 1, result)],
                IsContentDelta: true), "group-body"));
        }
        Assert.Equal((count - 1) * 2, model.ContentIndexVisits - visits);
        Assert.InRange(model.ToolBindingRenderCount - formats, count - 1, (count - 1) * 2);
        Assert.Equal(renders, model.RenderPasses);
        Assert.Equal(count * 2, model.Source.Contents.Count);
        Assert.Contains("result-0", model.BuildHtml());
        Assert.Contains($"result-{count - 1}", model.BuildHtml());
        Assert.DoesNotContain(sink.Commands, command => command.Location == ChatOutputUpdateLocation.Replace);
    }

    [Fact]
    public void OwnedResultCorrections_RetainNarrationOccurrenceOwnerAcrossRemovalRestoreAndAppend()
    {
        var first = new FunctionCallContent("first", "read");
        var second = new FunctionCallContent("second", "search");
        var narration = new TextContent("retained narration");
        var source = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "boundary-corrections",
            Contents = [first, new FunctionResultContent("first", "winner"),
                new FunctionResultContent("first", "shadow"), narration, second],
        };
        var sink = new RecordingChatOutputHtmlSink();
        var model = new ChatMessageHtmlModel(0, "message", source, () => false, sink,
            ownsFrozenContents: true, contentOccurrences: [new(1), new(2), new(3), new(4), new(5)]);
        model.ReconcileContiguousTools(default, emit: false);
        var initial = model.BuildHtml();
        var owners = Owners(initial);
        Assert.Equal(["message-tool-boundary--1", "message-tool-boundary-occurrence-4"], owners);
        model.IsInserted = true;
        var renders = model.RenderPasses;
        var formats = model.ToolBindingRenderCount;

        Correct(RunningContentChangeKind.Replace, new(2), new FunctionResultContent("first", "edited winner"));
        Correct(RunningContentChangeKind.Remove, new(2), null);
        Correct(RunningContentChangeKind.Remove, new(3), null);
        Assert.Equal(renders, model.RenderPasses);
        Assert.Equal(formats, model.ToolBindingRenderCount);
        Assert.Equal(owners, Owners(model.BuildHtml()));
        Assert.Same(first, model.Source.Contents[0]);
        Assert.Same(narration, model.Source.Contents[1]);
        Assert.Same(second, model.Source.Contents[2]);

        var restored = model.Source with
        {
            Contents = [new FunctionCallContent("first", "read"), new FunctionResultContent("first", "restored"),
                narration, second],
        };
        model.UpdateForReplacement(restored, true, baselineTokens: [new(1), new(6), new(4), new(5)],
            retainedDiff: true);
        model.ReconcileContiguousTools(default, emit: true);
        Assert.Equal(owners, Owners(model.BuildHtml()));
        var appended = restored with { Contents = [.. restored.Contents, new FunctionCallContent("third", "write")] };
        Assert.True(model.TryAppendOwnedSegmentCalls(appended, new(new(1), RunningMessageChangeKind.Replace,
            0, -1, null, [new(new(7), RunningContentChangeKind.Append, 4, appended.Contents[4])], IsContentDelta: true)));
        model.ReconcileContiguousTools(default, emit: true);
        Assert.Equal(owners, Owners(model.BuildHtml()));
        Assert.DoesNotContain(sink.Commands, command => command.Location == ChatOutputUpdateLocation.ToolSegmentOwner);
        Assert.DoesNotContain(sink.Commands, command => command.ToolPatch?.Path.EndsWith("-call",
            StringComparison.Ordinal) == true);
        Assert.Contains("restored", model.BuildHtml());

        void Correct(RunningContentChangeKind kind, ContentOccurrence token, AIContent? value)
        {
            var contents = model.Source.Contents.ToList();
            if (kind == RunningContentChangeKind.Remove) contents.RemoveAt(1);
            else contents[1] = value!;
            Assert.True(model.TryApplyOwnedResultCorrections(model.Source with { Contents = contents },
                new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                    [new(token, kind, 1, value)], IsContentDelta: true), null, out _));
            model.ReconcileContiguousTools(default, emit: true);
        }
        static string[] Owners(string html) => Regex.Matches(html, "data-tool-segment-id=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value).ToArray();
    }

    [Fact]
    public void OwnedBoundaryRebase_RetainsCanonicalOccurrenceOwnersWithoutReplacingRetainedFragments()
        => AssertOwnedBoundaryMutation(replaceBoundary: false);

    [Fact]
    public void OwnedBoundaryReplacement_PublishesNewOccurrenceOwnerWithoutReplacingRetainedFragment()
        => AssertOwnedBoundaryMutation(replaceBoundary: true);

    private static void AssertOwnedBoundaryMutation(bool replaceBoundary)
    {
        var source = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "boundary-rebase",
            Contents = [new TextContent("narration A"), new FunctionCallContent("first", "read"),
                new TextContent("narration B"), new FunctionCallContent("second", "search")],
        };
        var sink = new RecordingChatOutputHtmlSink();
        var model = new ChatMessageHtmlModel(0, "message", source, () => false, sink, ownsFrozenContents: true);
        model.UpdateForReplacement(source, false, baselineTokens: [new(1), new(2), new(3), new(4)]);
        model.ReconcileContiguousTools(default, emit: false);
        var ids = Regex.Matches(model.BuildHtml(), "<div class=\"chat-tool-segment\" id=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value).ToArray();
        Assert.Equal(2, ids.Length);
        var owners = Regex.Matches(model.BuildHtml(), "data-tool-segment-id=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value).ToArray();
        model.IsInserted = true;
        Assert.Empty(sink.Commands);
        var shifted = source with
        {
            Contents = replaceBoundary ? [source.Contents[0], source.Contents[1],
                new TextContent("narration B replaced"), source.Contents[3]] :
                [new UsageContent(new UsageDetails()), new UsageContent(new UsageDetails()), .. source.Contents],
        };

        model.UpdateForReplacement(shifted, true, baselineTokens: replaceBoundary
            ? [new(1), new(2), new(5), new(4)] : [new(5), new(6), new(1), new(2), new(3), new(4)],
            retainedDiff: true);
        model.ReconcileContiguousTools(default, emit: true);

        var updatedOwners = Regex.Matches(model.BuildHtml(), "data-tool-segment-id=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value).ToArray();
        if (replaceBoundary)
        {
            Assert.NotEqual(owners[1], updatedOwners[1]);
            Assert.Contains(sink.Commands, command => command.Path == ids[1] &&
                command.Location == ChatOutputUpdateLocation.ToolSegmentOwner && command.Content == updatedOwners[1]);
        }
        else
        {
            Assert.Equal(owners, updatedOwners);
            Assert.DoesNotContain(sink.Commands, command => command.Location == ChatOutputUpdateLocation.ToolSegmentOwner);
        }
        Assert.DoesNotContain(sink.Commands, command =>
            ids.Contains(command.Path) && command.Location == ChatOutputUpdateLocation.Replace);
        Assert.Equal(ids, Regex.Matches(model.BuildHtml(), "<div class=\"chat-tool-segment\" id=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void History_MixedMessageBoundariesHaveTwoCanonicalOwners(bool usageLeading)
    {
        var source = BoundaryMessages(usageLeading);
        var plan = ChatOutputHtmlProjectionState.BuildHistoryRenderPlan(source, new RecordingChatOutputHtmlSink(), () => false);
        AssertTwoOwners(ChatOutputHtmlProjectionState.GenerateHistoryChunk(plan, 0, source.Length), usageLeading ? 2 : 4);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VirtualHistory_MixedMessageBoundariesHaveTwoCanonicalOwners(bool usageLeading)
    {
        var source = Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
        {
            Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")],
        }).Concat(BoundaryMessages(usageLeading)).ToArray();
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = new VirtualChatHistoryProjection(VirtualChatHistoryProjection.Capture(source), "contiguous-review", () => true,
            false, [], sink, null, null, null, Task.CompletedTask);
        await projection.Initialized;
        var html = Assert.Single(sink.Commands, command => command.Path == ChatOutputHtmlRenderer.HistoryContainerId &&
            command.Location == ChatOutputUpdateLocation.Replace).Content!;
        AssertTwoOwners(html, usageLeading ? 2 : 4);
        projection.Dispose();
        await projection.Settled;
    }

    private static AgentChatHistoryItem[] BoundaryMessages(bool usageLeading)
    {
        static AgentChatHistoryItem Item(params AIContent[] contents) => new()
        {
            Role = ChatRole.Assistant, AssistantRunId = "review-boundaries", Contents = contents,
        };
        FunctionCallContent Call(int index) => new($"call-{index}", $"tool-{index}");
        return usageLeading
            ? [Item(new TextContent("narration A")),
                Item(new UsageContent(new UsageDetails()), Call(0)),
                Item(new UsageContent(new UsageDetails()), Call(1)),
                Item(new TextContent("narration B")),
                Item(new UsageContent(new UsageDetails()), Call(2)),
                Item(new UsageContent(new UsageDetails()), Call(3))]
            : [Item(new TextContent("narration A"), Call(0)),
                Item(Call(1), new TextContent("narration B"), Call(2)), Item(Call(3))];
    }

    private static void AssertTwoOwners(string html, int fragments)
    {
        var owners = Regex.Matches(html, "data-tool-segment-id=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value).ToArray();
        Assert.Equal(fragments, owners.Length);
        Assert.Equal(2, owners.Distinct(StringComparer.Ordinal).Count());
        if (fragments == 4)
        {
            Assert.Equal(owners[0], owners[1]);
            Assert.Equal(owners[2], owners[3]);
            Assert.NotEqual(owners[0], owners[2]);
        }
        Assert.Contains("narration A", html);
        Assert.Contains("narration B", html);
    }

    [Fact]
    public void OwnedAppend_AfterUsageDoesNotAuthorizeAnInlineResult()
    {
        var source = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "contiguous",
            Contents = [new FunctionCallContent("first", "read"), new UsageContent(new UsageDetails())],
        };
        var model = new ChatMessageHtmlModel(0, "message", source, () => false,
            new RecordingChatOutputHtmlSink(), ownsFrozenContents: true);
        model.UpdateForReplacement(source, false, baselineTokens: [new(1), new(2)]);
        Assert.True(model.IsToolCallOnly);
        var result = new FunctionResultContent("first", "separate result after usage");
        var next = source with { Contents = [.. source.Contents, result] };
        var delta = new RunningMessageDelta(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
            [new(new(3), RunningContentChangeKind.Append, 2, result)], IsContentDelta: true);

        Assert.False(model.TryAppendOwnedSegmentCalls(next, delta));
        model.UpdateForReplacement(next, false, ownedChange: delta);

        Assert.False(model.IsToolCallOnly);
        Assert.Contains("separate result after usage", model.BuildHtml());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Classification_UsageIsNotNarration_ButDoesNotAuthorizeAnIneligibleResult(bool owned, bool adjacent)
    {
        AIContent usage = new UsageContent(new UsageDetails { InputTokenCount = 10 });
        AIContent result = new FunctionResultContent("first", "complete result");
        var source = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "contiguous",
            Contents = [new FunctionCallContent("first", "read"),
                adjacent ? result : usage, adjacent ? usage : result,
                new FunctionCallContent("second", "search"), new UsageContent(new UsageDetails())],
        };
        var model = new ChatMessageHtmlModel(0, "message", source, () => false,
            new RecordingChatOutputHtmlSink(), ownsFrozenContents: owned);
        model.UpdateForReplacement(source, false, baselineTokens:
            Enumerable.Range(1, source.Contents.Count).Select(index => new ContentOccurrence(index)).ToArray());

        Assert.Equal(adjacent, model.IsToolCallOnly);
        Assert.Equal(adjacent, model.WasRenderedToolCallOnly);
        Assert.Equal(adjacent, ChatMessageHtmlModel.IsToolCallOnlyItem(source, false));
        Assert.Contains("complete result", model.BuildHtml());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedNarration_UsageAndInlineResultsKeepTwoCanonicalSegments(bool owned)
    {
        var source = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "contiguous",
            Contents = [new TextContent("narration A"),
                new FunctionCallContent("first", "read"), new FunctionResultContent("first", "complete first"),
                new UsageContent(new UsageDetails()),
                new FunctionCallContent("second", "search"), new TextContent("narration B"),
                new FunctionCallContent("third", "write"), new UsageContent(new UsageDetails()),
                new FunctionCallContent("fourth", "edit"), new FunctionResultContent("fourth", "complete fourth")],
        };
        var model = new ChatMessageHtmlModel(0, "message", source, () => false,
            new RecordingChatOutputHtmlSink(), ownsFrozenContents: owned);
        model.UpdateForReplacement(source, false, baselineTokens:
            Enumerable.Range(1, source.Contents.Count).Select(index => new ContentOccurrence(index)).ToArray());

        var html = model.BuildHtml();
        Assert.False(model.IsToolCallOnly);
        Assert.Equal(2, Regex.Matches(html, "data-tool-segment-id=").Count);
        Assert.Equal(2, Regex.Matches(html, ">2 calls</span>").Count);
        var labels = Regex.Matches(html,
                "<span class=\"tool-group-label\">(.*?)</span> <span class=\"tool-count-badge\">")
            .Select(match => Regex.Replace(match.Groups[1].Value, "<[^>]+>", "")).ToArray();
        Assert.Equal(["tools (read, search)", "tools (write, edit)"], labels);
        Assert.Contains("complete first", html);
        Assert.Contains("complete fourth", html);
        Assert.Equal(2, Regex.Matches(html, "class=\"chat-content chat-usage\"").Count);
    }
}
