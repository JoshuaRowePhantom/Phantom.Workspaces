using AngleSharp.Html.Parser;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ToolResultEligibilityTests
{
    [Theory]
    [InlineData("leading", false)]
    [InlineData("adjacent", true)]
    [InlineData("blank", true)]
    [InlineData("usage", false)]
    [InlineData("hidden-reasoning", false)]
    [InlineData("visible-reasoning", false)]
    [InlineData("narration", false)]
    [InlineData("later-global-claim", true)]
    [InlineData("duplicate-call-id", true)]
    [InlineData("unrelated-result", true)]
    [InlineData("supplemental-leading", true)]
    [InlineData("supplemental-shadow", true)]
    [InlineData("supplemental-no-call", false)]
    [InlineData("supplemental-remove", false)]
    public void CanonicalResultClaims_MatchRenderingAndMetadata(string scenario, bool claimed)
    {
        var call = new FunctionCallContent("b", "read");
        var result = new FunctionResultContent("b", "complete first result payload;");
        IReadOnlyList<AIContent> contents = scenario switch
        {
            "leading" or "supplemental-leading" or "supplemental-remove" => [result, call],
            "adjacent" or "supplemental-shadow" => [call, result],
            "blank" => [call, new TextContent(" "), result],
            "usage" => [call, new UsageContent(new UsageDetails { InputTokenCount = 2 }), result],
            "hidden-reasoning" or "visible-reasoning" => [call, new TextReasoningContent("reasoning boundary"), result],
            "narration" => [call, new TextContent("visible boundary"), result],
            "later-global-claim" => [result, call, new FunctionResultContent("b", "complete eligible winner;")],
            "duplicate-call-id" => [call, result, new FunctionCallContent("b", "search"),
                new FunctionResultContent("b", "complete later result payload;")],
            "unrelated-result" => [call, new FunctionResultContent("other", "unrelated standalone;"), result],
            "supplemental-no-call" => [result],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        var source = new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = "eligibility", Contents = contents };
        var supplemental = scenario.StartsWith("supplemental-", StringComparison.Ordinal)
            ? new Dictionary<string, FunctionResultContent> { ["b"] = new("b", "complete supplemental payload;") } : null;
        if (scenario == "supplemental-remove") supplemental = null;
        var snapshot = ChatToolResultEligibility.Capture(source, supplemental);
        Assert.Equal(claimed, snapshot.Claims(result));
        var sink = new RecordingChatOutputHtmlSink();
        var model = new ChatMessageHtmlModel(0, "eligibility-owner", source,
            () => scenario == "visible-reasoning", sink, ownsFrozenContents: true,
            contentOccurrences: Enumerable.Range(1, contents.Count).Select(index => new ContentOccurrence(index)).ToArray());
        if (supplemental is not null) model.AddSupplementalResult(supplemental["b"]);
        Assert.Equal(claimed, model.HasResultForCall("b"));
        var document = new HtmlParser().ParseDocument(model.BuildHtml());
        var standalone = document.QuerySelectorAll("[data-chat-owned-result]");
        Assert.Equal(contents.OfType<FunctionResultContent>().Count(value => !snapshot.Claims(value)), standalone.Length);
        if (scenario == "supplemental-shadow")
            Assert.Same(result, snapshot.Results!["b"]);
        if (scenario == "later-global-claim")
            Assert.Equal("complete eligible winner;", snapshot.Results!["b"].Result);
        if (scenario == "duplicate-call-id")
            Assert.Same(result, snapshot.Results!["b"]);
        if (scenario == "supplemental-remove")
        {
            var before = ChatToolResultEligibility.Capture(source,
                new Dictionary<string, FunctionResultContent> { ["b"] = new("b", "previous supplemental;") });
            Assert.True(before.Claims(result));
            Assert.False(ChatToolResultEligibility.Capture(source,
                new Dictionary<string, FunctionResultContent> { ["b"] = new("b", "previous supplemental;") },
                "b", null).Claims(result));
        }
    }
}
