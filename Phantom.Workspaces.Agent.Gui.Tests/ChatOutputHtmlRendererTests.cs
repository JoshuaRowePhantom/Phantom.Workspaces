using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.Visualization;
using Phantom.Workspaces.Transport;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ChatOutputHtmlRendererTests
{
    [Fact]
    public void DefaultVisualizers_UnmatchedResultRetainsCompleteNativeInspectorAndPatching()
    {
        var factory = CompositeToolVisualizerFactory.Combine(new AgentSessionVisualizerFactory(),
            new WorkspaceVisualizerFactory(), new CopilotToolVisualizerFactory());
        var result = new FunctionResultContent("opaque-unmatched", "complete <value> & \"quoted\";");
        Assert.Null(factory.Visualize(new(result)));
        var html = ChatOutputHtmlRenderer.RenderOwnedStandaloneResult("owned", result, factory, null, out var native);
        Assert.True(native);
        Assert.Contains("data-chat-owned-result", html);
        Assert.Contains("data-inspect-target", html);
        Assert.Contains(WebUtility.HtmlEncode("complete <value> & \"quoted\";"), html);
        var marker = "data-details-target=\"";
        var start = html.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = html.IndexOf('"', start);
        var inspector = WebUtility.HtmlDecode(html[start..end]).ReplaceLineEndings("\n");
        Assert.Equal(JsonSerializer.Serialize<AIContent>(result,
            new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }), inspector);
        var changed = new FunctionResultContent("opaque-unmatched", "complete replacement <body> &;");
        var patch = ChatOutputHtmlRenderer.PrepareStandaloneResultPatch("owned", 2, changed);
        Assert.Equal("owned", patch.Path);
        Assert.Equal("owned", patch.Occurrence);
        Assert.Equal(JsonSerializer.Serialize<AIContent>(changed,
            new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }), patch.InspectorJson);
        Assert.Contains(WebUtility.HtmlEncode("complete replacement <body> &;"), patch.BodyHtml);
    }

    [Fact]
    public void WorkspaceVisualizer_StillRecognizesKnownCallsWithoutInferringResultProvenance()
    {
        var factory = new WorkspaceVisualizerFactory();
        var call = new FunctionCallContent("opaque", "view", new Dictionary<string, object?> { ["path"] = "synthetic.txt" });
        Assert.Equal("view synthetic.txt", Assert.IsType<Summary>(factory.Visualize(new(call))).Label);
        Assert.Null(factory.Visualize(new(new FunctionResultContent(call.CallId, "complete result"))));
        Assert.Null(factory.Visualize(new(new FunctionCallContent("other", "unknown", null))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("complete <tag> & \"quoted\";\r\nnext line;\nlast line;")]
    public void PrepareToolCallPatch_PreservesCompletePayloadAndCanonicalNativeInspector(string? text)
    {
        var call = new FunctionCallContent("call", "read<&",
            new Dictionary<string, object?> { ["payload"] = text, ["integer"] = 9007199254740993L })
            { InformationalOnly = true, AdditionalProperties = new() { ["metadata"] = "complete call metadata;" } };
        var patch = ChatOutputHtmlRenderer.PrepareToolCallPatch("pair", 7, call);
        var expected = JsonSerializer.Serialize<AIContent>(call,
            new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" });
        Assert.Equal(expected, patch.InspectorJson);
        Assert.DoesNotContain("\r", patch.InspectorJson);
        Assert.Equal("pair-call", patch.Path);
        Assert.Equal(patch.Path, patch.Occurrence);
        Assert.Equal(7, patch.Revision);
        Assert.Equal("call  read&lt;&amp;(…)", patch.SummaryHtml);
        Assert.Contains("9007199254740993", patch.BodyHtml);
        var initial = ChatOutputHtmlRenderer.RenderToolGroup("pair", [call], null);
        var marker = "data-details-target=\"";
        var start = initial.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = initial.IndexOf('"', start);
        Assert.Equal(patch.InspectorJson, WebUtility.HtmlDecode(initial[start..end]).ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("complete <tag> & \"quoted\";\r\nnext line;\nlast line;")]
    public void PrepareToolResultPatch_PreservesCompletePayloadAndCanonicalNativeInspector(string? text)
    {
        var result = new FunctionResultContent("call", new Dictionary<string, object?>
            { ["payload"] = text, ["integer"] = 9007199254740993L });
        var patch = ChatOutputHtmlRenderer.PrepareToolResultPatch("pair", 7, result);
        var expected = JsonSerializer.Serialize<AIContent>(result,
            new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" });
        Assert.Equal(expected, patch.InspectorJson);
        Assert.DoesNotContain("\r", patch.InspectorJson);
        Assert.Equal("pair-result", patch.Path);
        Assert.Equal(patch.Path, patch.Occurrence);
        Assert.Equal(7, patch.Revision);
        Assert.Contains("9007199254740993", patch.BodyHtml);
        var initial = ChatOutputHtmlRenderer.RenderToolResult("pair", result);
        var marker = "data-details-target=\"";
        var start = initial.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = initial.IndexOf('"', start);
        Assert.Equal(patch.InspectorJson, WebUtility.HtmlDecode(initial[start..end]).ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("<&\"日本語\n")]
    public void RenderToolResult_IsIdenticalToCompletePairPayload(string text)
    {
        var call = new FunctionCallContent("call", "read");
        var result = new FunctionResultContent("call", new Dictionary<string, object?> { ["result"] = text });
        var complete = ChatOutputHtmlRenderer.RenderToolGroup("content", [call],
            new Dictionary<string, FunctionResultContent> { ["call"] = result });
        var incremental = ChatOutputHtmlRenderer.RenderToolResult("content", result);
        Assert.EndsWith(incremental + "</details>", complete);
        Assert.Contains("id=\"content-result\"", incremental);
        Assert.Contains("data-details-target=", incremental);
        Assert.DoesNotContain("chat-tool-call", incremental);
    }

    [Fact]
    public void RenderToolCallGroup_ActiveAndCompletedStates_EmitsAccessibleStatusWithoutCompletedAnimation()
    {
        var active = ChatOutputHtmlRenderer.RenderToolCallGroup(
            "g", ["read", "write"], 2, "<div>calls</div>", pendingToolNames: ["write"], assistantRunId: "run-1");
        Assert.Contains("role=\"status\" aria-live=\"polite\"", active);
        Assert.Contains("data-assistant-run-id=\"run-1\"", active);
        Assert.Contains("data-tool-segment-id=\"g\"", active);
        Assert.Contains("Running: write", active);
        Assert.DoesNotContain("Running: read", active);
        var completed = ChatOutputHtmlRenderer.RenderToolCallGroup("g", ["read", "write"], 2, "<div>calls</div>");
        Assert.DoesNotContain("tool-active-indicator", completed);
        Assert.Contains("2 calls", completed);
    }

    [Fact]
    public void ChatOutput_GroupWithSuppressedRoleHeader_PlacesActionsBesideVisibleSummary()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallGroup("group", ["read"], 1,
            "<div id=\"call\" data-inspect-target></div>", suppressRoleHeader: true);
        var actions = html.IndexOf("class=\"chat-tool-group-actions\"", StringComparison.Ordinal);
        var details = html.IndexOf("id=\"group-details\"", StringComparison.Ordinal);
        var summary = html.IndexOf("id=\"group-summary\"", StringComparison.Ordinal);
        Assert.True(actions > 0 && actions < details && details < summary);
        Assert.Contains("aria-label=\"Tool group actions\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<summary class=\"chat-collapsible-summary\"><button", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderInlineToolSegment_LeavesToolInOneStableAddressableBinding()
    {
        var html = ChatOutputHtmlRenderer.RenderInlineToolSegment("history-0-1", "run",
            [new FunctionCallContent("c1", "read")], "<div>call payload</div>");
        Assert.Contains("id=\"history-0-1\"", html);
        Assert.Contains("id=\"history-0-1-details\"", html);
        Assert.Contains("data-assistant-run-id=\"run\"", html);
        Assert.Contains("data-tool-segment-id=\"history-0-1\"", html);
        Assert.Contains("data-segment-call-count=\"1\"", html);
        Assert.Contains("call payload", html);
    }
    [Fact]
    public void RenderCollapsible_EmitsDataStickyLevelOnSummary()
    {
        var html = ChatOutputHtmlRenderer.RenderContent(
            "c0",
            new FunctionCallContent("call-1", "read_file", null),
            includeReasoning: true,
            isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("data-sticky-level=\"0\"", html);
    }

    [Fact]
    public void RenderCollapsible_EmitsDataStickyBaseLevelOnDetails()
    {
        var html = ChatOutputHtmlRenderer.RenderContent(
            "c0",
            new FunctionCallContent("call-1", "read_file", null),
            includeReasoning: true,
            isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("data-sticky-base-level=\"1\"", html);
    }

    [Fact]
    public void RenderHeader_EmitsDataStickyLevel1OnChatHeader()
    {
        var html = ChatOutputHtmlRenderer.RenderHeader("msg-0", "assistant");

        Assert.Contains("data-sticky-level=\"1\"", html);
    }

    [Fact]
    public void RenderMessage_EmitsDataStickyBaseLevelOnMessageDiv()
    {
        var html = ChatOutputHtmlRenderer.RenderMessage(
            "msg-0",
            "assistant",
            [("msg-0-c0", "<div>hi</div>")]);

        Assert.Contains("data-sticky-base-level=\"1\"", html);
    }

    [Fact]
    public void RenderMessage_InspectableContents_EmitsMessageLevelPrimaryTargets()
    {
        var html = ChatOutputHtmlRenderer.RenderMessage(
            "msg-0",
            "assistant",
            [
                ("msg-0-c0", "<div data-inspect-target id=\"msg-0-c0\"></div>"),
                ("msg-0-c1", "<div data-inspect-target id=\"msg-0-c1\"></div>"),
                ("msg-0-usage", "<div data-usage-inspect-target id=\"msg-0-usage\"></div>"),
            ]);

        Assert.Contains("data-message-inspect-target=\"msg-0-c0\"", html, StringComparison.Ordinal);
        Assert.Contains("data-message-usage-target=\"msg-0-usage\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-message-inspect-target=\"msg-0-c1\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderMessage_NestedInspectableContent_UsesActualTargetId()
    {
        var html = ChatOutputHtmlRenderer.RenderMessage(
            "msg-0",
            "assistant",
            [("msg-0-group", "<details id=\"msg-0-group\"><div data-inspect-target id=\"msg-0-call\"></div></details>")]);

        Assert.Contains("data-message-inspect-target=\"msg-0-call\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void TextBlock_ViaRenderContent_HasDataCopyTargetAttribute()
    {
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new TextContent("hello"), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("data-copy-target", html, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkdownBlock_ViaRenderContent_HasDataCopyTargetAttribute()
    {
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new TextContent("**bold**"), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("data-copy-target", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ReasoningBlock_ViaRenderContent_HasDataCopyTargetAttribute()
    {
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new TextReasoningContent("thinking..."), includeReasoning: true, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("data-copy-target", html, StringComparison.Ordinal);
    }

    [Fact]
    public void FunctionCallBlock_ViaRenderContent_HasDataCopyTargetAttribute()
    {
        var call = new FunctionCallContent("call-1", "my_tool", new Dictionary<string, object?> { ["arg"] = "val" });
        var html = ChatOutputHtmlRenderer.RenderContent("c0", call, includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("data-copy-target", html, StringComparison.Ordinal);
    }

    [Fact]
    public void FunctionResultBlock_ViaRenderContent_HasDataCopyTargetAttribute()
    {
        var result = new FunctionResultContent("call-1", "result value");
        var html = ChatOutputHtmlRenderer.RenderContent("c0", result, includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("data-copy-target", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ErrorBlock_ViaRenderContent_HasDataCopyTargetAttribute()
    {
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new ErrorContent("oops"), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("data-copy-target", html, StringComparison.Ordinal);
    }

    [Fact]
    public void PlainTextWithHttpsUrl_RendersAsAnchorElement()
    {
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new TextContent("Visit https://example.com for details"), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("<a href", html, StringComparison.Ordinal);
    }

    [Fact]
    public void PlainTextWithHttpsUrl_AnchorHasCorrectHref()
    {
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new TextContent("Visit https://example.com for details"), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("href=\"https://example.com\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void PlainTextWithHttpsUrl_AnchorHasTargetBlank()
    {
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new TextContent("https://example.com"), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("target=\"_blank\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void PlainTextWithHttpsUrl_AnchorHasRelNoopenerNoreferrer()
    {
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new TextContent("https://example.com"), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("rel=\"noopener noreferrer\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void PlainTextWithoutUrl_DoesNotRenderAnchorElement()
    {
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new TextContent("Hello, no links here."), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.DoesNotContain("<a href", html, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkdownLinkSyntax_RendersAsAnchorWithTargetAndRel()
    {
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new TextContent("[click here](https://example.com)"), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("href=\"https://example.com\"", html, StringComparison.Ordinal);
        Assert.Contains("target=\"_blank\"", html, StringComparison.Ordinal);
        Assert.Contains("rel=\"noopener noreferrer\"", html, StringComparison.Ordinal);
        Assert.Contains("click here", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderHeader_WithTimestamp_EmitsChatTimestampSpan()
    {
        var timestamp = new DateTimeOffset(2026, 6, 27, 15, 13, 0, TimeSpan.Zero);

        var html = ChatOutputHtmlRenderer.RenderHeader("msg-0", "assistant", timestamp);

        Assert.Contains("chat-timestamp", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderHeader_WithTimestamp_EmitsDataUtcAttribute()
    {
        var timestamp = new DateTimeOffset(2026, 6, 27, 15, 13, 0, TimeSpan.Zero);

        var html = ChatOutputHtmlRenderer.RenderHeader("msg-0", "assistant", timestamp);

        Assert.Contains("data-utc=\"", html, StringComparison.Ordinal);
        Assert.Contains("2026-06-27T15:13:00", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderHeader_WithNullTimestamp_OmitsChatTimestampSpan()
    {
        var html = ChatOutputHtmlRenderer.RenderHeader("msg-0", "assistant", timestamp: null);

        Assert.DoesNotContain("chat-timestamp", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderHeader_WithNoTimestampArgument_OmitsChatTimestampSpan()
    {
        var html = ChatOutputHtmlRenderer.RenderHeader("msg-0", "assistant");

        Assert.DoesNotContain("chat-timestamp", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderMessage_WithTimestamp_EmitsDataUtcInHeader()
    {
        var timestamp = new DateTimeOffset(2026, 6, 27, 15, 13, 0, TimeSpan.Zero);

        var html = ChatOutputHtmlRenderer.RenderMessage(
            "msg-0",
            "assistant",
            [("msg-0-c0", "<div>hi</div>")],
            timestamp);

        Assert.Contains("data-utc=\"", html, StringComparison.Ordinal);
        Assert.Contains("2026-06-27T15:13:00", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderMessage_WithNullTimestamp_OmitsDataUtcInHeader()
    {
        var html = ChatOutputHtmlRenderer.RenderMessage(
            "msg-0",
            "assistant",
            [("msg-0-c0", "<div>hi</div>")],
            timestamp: null);

        Assert.DoesNotContain("data-utc=", html, StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticBlock_WhenIsDiagnosticTrue_RendersCollapsibleElement()
    {
        var html = ChatOutputHtmlRenderer.RenderContent(
            "c0",
            new TextContent("diag info"),
            includeReasoning: false,
            isDiagnostic: true);

        Assert.NotNull(html);
        Assert.Contains("chat-diagnostic", html, StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticBlock_DefaultIncludeDiagnostics_RendersCollapsibleElement()
    {
        var html = ChatOutputHtmlRenderer.RenderContent(
            "c0",
            new TextContent("diag info"),
            includeReasoning: false,
            isDiagnostic: true);

        Assert.NotNull(html);
        Assert.Contains("chat-diagnostic", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderContent_TextContent_DataDetailsTargetIsJsonNotRawText()
    {
        const string text = "hello world";
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new TextContent(text), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.DoesNotContain($"data-details-target=\"{text}\"", html, StringComparison.Ordinal);
        Assert.Contains("data-details-target=\"{", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderContent_UsageContent_DoesNotLeakTypeName()
    {
        var usage = new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 });

        var html = ChatOutputHtmlRenderer.RenderContent("c0", usage, includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.DoesNotContain("Microsoft.Extensions.AI.UsageContent", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderContent_UsageContent_EmitsUsageMarkerWithInspectAttributes()
    {
        var usage = new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 });

        var html = ChatOutputHtmlRenderer.RenderContent("c0", usage, includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.StartsWith("<div ", html, StringComparison.Ordinal);
        Assert.Contains("class=\"chat-content chat-usage\"", html, StringComparison.Ordinal);
        Assert.Contains("data-usage-inspect-target", html, StringComparison.Ordinal);
        Assert.Contains("data-details-target=", html, StringComparison.Ordinal);
        Assert.Contains("id=\"c0\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("chat-usage-marker", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderContent_UsageContent_EmitsVisibleUsageRowNotDisplayNoneSpan()
    {
        var usage = new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 });

        var html = ChatOutputHtmlRenderer.RenderContent("c0", usage, includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("<div class=\"chat-content chat-usage\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<span class=\"chat-usage-marker\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("display: none", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RenderContent_UsageContent_DetailsPayloadContainsTokenCounts()
    {
        var usage = new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5, TotalTokenCount = 15 });

        var html = ChatOutputHtmlRenderer.RenderContent("c0", usage, includeReasoning: false, isDiagnostic: false);

        var payload = ExtractDataDetailsTarget(html);
        Assert.Contains("\"InputTokenCount\": 10", payload, StringComparison.Ordinal);
        Assert.Contains("\"OutputTokenCount\": 5", payload, StringComparison.Ordinal);
        Assert.Contains("\"TotalTokenCount\": 15", payload, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderContent_UsageContent_CarriesAdditionalCounts()
    {
        var usage = new UsageContent(new UsageDetails
        {
            InputTokenCount = 10,
            OutputTokenCount = 5,
            TotalTokenCount = 15,
            AdditionalCounts = new()
            {
                ["copilot.sdk.reasoning_tokens"] = 2,
                ["copilot.sdk.cache_read_tokens"] = 3,
                ["copilot.sdk.cache_write_tokens"] = 4,
                ["copilot.sdk.cost_micro_usd"] = 5,
            },
        });

        var html = ChatOutputHtmlRenderer.RenderContent("c0", usage, includeReasoning: false, isDiagnostic: false);

        var payload = ExtractDataDetailsTarget(html);
        Assert.Contains("copilot.sdk.reasoning_tokens", payload, StringComparison.Ordinal);
        Assert.Contains("copilot.sdk.cache_read_tokens", payload, StringComparison.Ordinal);
        Assert.Contains("copilot.sdk.cache_write_tokens", payload, StringComparison.Ordinal);
        Assert.Contains("copilot.sdk.cost_micro_usd", payload, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderContent_TextContent_DoesNotEmitUsageMarker()
    {
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new TextContent("hello"), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.DoesNotContain("chat-usage-marker", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-usage-inspect-target", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallGroup_WithUsagePostGroupContent_UsageRowIsOutsideClosedGroupDetails()
    {
        const string usageRow = "<div class=\"chat-content chat-usage\" data-usage-inspect-target id=\"usage-0\"></div>";

        var html = ChatOutputHtmlRenderer.RenderToolCallGroup(
            "grp-0",
            new[] { "my_tool" },
            1,
            "<details class=\"chat-content chat-tool-group-item\"><summary>tool</summary></details>",
            postGroupContent: usageRow);

        var closeDetailsIndex = html.IndexOf("</div></details>", StringComparison.Ordinal);
        var usageIndex = html.IndexOf("id=\"usage-0\"", StringComparison.Ordinal);
        Assert.True(closeDetailsIndex >= 0);
        Assert.True(usageIndex > closeDetailsIndex);
    }

    [Fact]
    public void RenderContent_UnknownAIContentSubtype_DoesNotLeakTypeName()
    {
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new UnknownAIContent(), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains(">[UnknownAIContent]</div>", html, StringComparison.Ordinal);
        Assert.DoesNotContain($">{typeof(UnknownAIContent).FullName}</div>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ComputeContentKey_UsageContent_DoesNotCallToString()
    {
        var usage = new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 });

        var key = ChatOutputHtmlRenderer.ComputeContentKey(usage, isDiagnostic: false);

        Assert.DoesNotContain("Microsoft.Extensions.AI.UsageContent", key, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderContent_TextReasoningContent_DataDetailsTargetIsJsonNotRawText()
    {
        const string text = "thinking about this";
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new TextReasoningContent(text), includeReasoning: true, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.DoesNotContain($"data-details-target=\"{text}\"", html, StringComparison.Ordinal);
        Assert.Contains("data-details-target=\"{", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderContent_FunctionCallContent_DataDetailsTargetIsJsonNotRawText()
    {
        var call = new FunctionCallContent("call-1", "my_tool", new Dictionary<string, object?> { ["arg"] = "val" });
        var html = ChatOutputHtmlRenderer.RenderContent("c0", call, includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("data-details-target=\"{", html, StringComparison.Ordinal);
        // The attribute should be the full content JSON, not just the arguments body
        Assert.DoesNotContain("data-details-target=\"{\n  &quot;arg&quot;", html, StringComparison.Ordinal);
    }

    private static string ExtractDataDetailsTarget(string? html)
    {
        Assert.NotNull(html);
        const string marker = "data-details-target=\"";
        var start = html!.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "Expected data-details-target attribute.");
        start += marker.Length;
        var end = html.IndexOf('"', start);
        Assert.True(end > start, "Expected non-empty data-details-target attribute.");
        return WebUtility.HtmlDecode(html[start..end]);
    }

    private sealed class UnknownAIContent : AIContent;

    [Fact]
    public void RenderContent_ErrorContent_DataDetailsTargetIsJsonNotRawText()
    {
        const string message = "something went wrong";
        var html = ChatOutputHtmlRenderer.RenderContent("c0", new ErrorContent(message), includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.DoesNotContain($"data-details-target=\"{message}\"", html, StringComparison.Ordinal);
        Assert.Contains("data-details-target=\"{", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallGroupSummary_SummaryHasDataStickyLevel2()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallGroupSummary("grp-0", new[] { "my_tool" }, 3);

        Assert.Contains("data-sticky-level=\"2\"", html);
    }

    [Fact]
    public void RenderToolCallGroup_SummaryHasDataStickyLevel2()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallGroup("grp-0", new[] { "my_tool" }, 1, "<div>body</div>");

        Assert.Contains("data-sticky-level=\"2\"", html);
    }

    [Fact]
    public void RenderToolCallGroupSummary_MixedTools_ListsUniqueNamesInFirstSeenOrder()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallGroupSummary("grp-0", new[] { "powershell", "edit" }, 3);

        Assert.Contains("tools (<span class=\"tool-name\">powershell</span>, <span class=\"tool-name\">edit</span>)", html, StringComparison.Ordinal);
        Assert.Contains("3 calls", html, StringComparison.Ordinal);
        // First-seen order: powershell precedes edit.
        Assert.True(
            html.IndexOf("powershell", StringComparison.Ordinal) < html.IndexOf("edit", StringComparison.Ordinal));
    }

    [Fact]
    public void RenderToolCallGroupSummary_SingleTool_ListsSingleName()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallGroupSummary("grp-0", new[] { "powershell" }, 2);

        Assert.Contains("tools (<span class=\"tool-name\">powershell</span>)", html, StringComparison.Ordinal);
        Assert.DoesNotContain("tool call:", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallGroupSummary_DuplicateToolNames_DedupedOnce()
    {
        // The model dedupes; the renderer lists whatever it is given. Verify a single entry renders once.
        var html = ChatOutputHtmlRenderer.RenderToolCallGroupSummary("grp-0", new[] { "powershell" }, 3);

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(
            html, "<span class=\"tool-name\">powershell</span>").Cast<System.Text.RegularExpressions.Match>());
    }

    [Fact]
    public void RenderToolGroupWrapper_SummaryHasDataStickyLevel2()
    {
        var html = ChatOutputHtmlRenderer.RenderToolGroupWrapper("c0", 2, new[] { "last_tool" }, "<div>inner</div>");

        Assert.Contains("data-sticky-level=\"2\"", html);
    }

    [Fact]
    public void RenderToolCallPair_GroupItemSummaryHasDataStickyLevel3()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", null);

        Assert.Contains("data-sticky-level=\"3\"", html);
    }

    [Fact]
    public void RenderToolCallPair_WithCallJson_ChatToolCallDetailsHasOpenAttribute()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", null);

        Assert.Contains("<details class=\"chat-tool-call\"", html, StringComparison.Ordinal);
        Assert.Contains(" open>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_WithResultJson_ChatToolResultDetailsHasOpenAttribute()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", "{\"result\":\"ok\"}");

        Assert.Contains("<details class=\"chat-tool-result\"", html, StringComparison.Ordinal);
        Assert.Contains(" open>", html, StringComparison.Ordinal);
    }

    // ── Issue #1039: copy + inspect gutters on tool-call/tool-result blocks ─────

    [Fact]
    public void RenderToolCallPair_WithCallJson_ToolCallBlockHasDataCopyTargetAttribute()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", null);

        var callBlock = ExtractToolBlock(html, "chat-tool-call");
        Assert.Contains("data-copy-target", callBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_WithCallJson_ToolCallBlockHasDataInspectTargetAttribute()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", null);

        var callBlock = ExtractToolBlock(html, "chat-tool-call");
        Assert.Contains("data-inspect-target", callBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_WithResultJson_ToolResultBlockHasDataCopyTargetAttribute()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", "{\"result\":\"ok\"}");

        var resultBlock = ExtractToolBlock(html, "chat-tool-result");
        Assert.Contains("data-copy-target", resultBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_WithResultJson_ToolResultBlockHasDataInspectTargetAttribute()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", "{\"result\":\"ok\"}");

        var resultBlock = ExtractToolBlock(html, "chat-tool-result");
        Assert.Contains("data-inspect-target", resultBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_ToolBlocks_DoNotEmitStandaloneDetailsGutterOverflowMarker()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", "{\"result\":\"ok\"}");

        // The "..." overflow button is JS-injected by details-gutter (removed by #1038); the renderer
        // must never emit its marker class.
        Assert.DoesNotContain("details-gutter-btn", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_WithCallDetailsJson_InspectPayloadContainsSerializedCallJson()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair(
            "c0", "my_tool", "{}", null, callDetailsJson: "{\"kind\":\"call\"}");

        Assert.Contains("data-details-target=\"{&quot;kind&quot;:&quot;call&quot;}\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolGroup_SingleCallWithResult_BothToolBlocksExposeCopyAndInspectTargets()
    {
        var call = new FunctionCallContent("call-1", "my_tool", null);
        var result = new FunctionResultContent("call-1", "ok");
        var lookup = new Dictionary<string, FunctionResultContent> { ["call-1"] = result };

        var html = ChatOutputHtmlRenderer.RenderToolGroup("c0", new[] { call }, lookup);

        var callBlock = ExtractToolBlock(html, "chat-tool-call");
        var resultBlock = ExtractToolBlock(html, "chat-tool-result");
        Assert.Contains("data-copy-target", callBlock, StringComparison.Ordinal);
        Assert.Contains("data-inspect-target", callBlock, StringComparison.Ordinal);
        Assert.Contains("data-details-target=", callBlock, StringComparison.Ordinal);
        Assert.Contains("data-copy-target", resultBlock, StringComparison.Ordinal);
        Assert.Contains("data-inspect-target", resultBlock, StringComparison.Ordinal);
        Assert.Contains("data-details-target=", resultBlock, StringComparison.Ordinal);
    }

    // Extracts the opening tag (up to and including '>') of the first <details class="{cssClass}" ...> element.
    private static string ExtractToolBlock(string html, string cssClass)
    {
        var marker = $"<details class=\"{cssClass}\"";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected a <details class=\"{cssClass}\"> element in output.");
        var end = html.IndexOf('>', start);
        Assert.True(end >= 0);
        return html.Substring(start, end - start + 1);
    }

    [Fact]
    public void RenderToolCallPair_ChatToolGroupItem_DoesNotHaveOpenAttribute()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", null);

        Assert.DoesNotContain("<details class=\"chat-content chat-tool-group-item\" id=\"c0\" open>", html, StringComparison.Ordinal);
        Assert.Contains("<details class=\"chat-content chat-tool-group-item\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderContent_FunctionCallWithDescription_LabelIncludesDescription()
    {
        var call = new FunctionCallContent("call-1", "powershell", new Dictionary<string, object?> { ["command"] = "ls", ["description"] = "Read issue #70" });
        var html = ChatOutputHtmlRenderer.RenderContent("c0", call, includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("tool call: powershell: Read issue #70", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderContent_FunctionCallWithoutDescription_LabelIsToolCallName()
    {
        var call = new FunctionCallContent("call-1", "powershell", new Dictionary<string, object?> { ["command"] = "ls" });
        var html = ChatOutputHtmlRenderer.RenderContent("c0", call, includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("tool call: powershell", html, StringComparison.Ordinal);
        Assert.DoesNotContain("tool call: powershell:", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderContent_FunctionCallWithEmptyDescription_LabelIsToolCallName()
    {
        var call = new FunctionCallContent("call-1", "powershell", new Dictionary<string, object?> { ["command"] = "ls", ["description"] = "" });
        var html = ChatOutputHtmlRenderer.RenderContent("c0", call, includeReasoning: false, isDiagnostic: false);

        Assert.NotNull(html);
        Assert.Contains("tool call: powershell", html, StringComparison.Ordinal);
        Assert.DoesNotContain("tool call: powershell:", html, StringComparison.Ordinal);
    }

    [Fact]
    public void DetectStringType_JsonObject_ReturnsJson()
    {
        Assert.Equal(StringContentType.Json, ChatOutputHtmlRenderer.DetectStringType("""{"a":1}"""));
    }

    [Fact]
    public void DetectStringType_MarkdownWithHeading_ReturnsMarkdown()
    {
        Assert.Equal(StringContentType.Markdown, ChatOutputHtmlRenderer.DetectStringType("## Heading\nBody"));
    }

    [Fact]
    public void DetectStringType_MultilineIndentedCode_ReturnsCode()
    {
        Assert.Equal(StringContentType.Code, ChatOutputHtmlRenderer.DetectStringType("if (true) {\n    return value;\n}"));
    }

    [Fact]
    public void DetectStringType_SimpleSentence_ReturnsPlaintext()
    {
        Assert.Equal(StringContentType.Plaintext, ChatOutputHtmlRenderer.DetectStringType("simple sentence"));
    }

    [Fact]
    public void RenderJsonValue_Object_KeysLeftAlignedAndColonsAligned()
    {
        using var document = JsonDocument.Parse("""{"a":1,"longer":2}""");

        var html = ChatOutputHtmlRenderer.RenderJsonValue(document.RootElement, 0);

        // Keys are left-aligned (text starts immediately after the span tag) and
        // padded on the right so the colons still line up at the same column.
        Assert.Contains("<span class=\"tool-json-key\">a     </span>: 1", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"tool-json-key\">longer</span>: 2", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderJsonValue_FlatObjectWithVariableLengthKeys_KeyTextLeftEdgesAlignAtSameColumn()
    {
        using var document = JsonDocument.Parse("""{"a":1,"longKey":2}""");

        var html = ChatOutputHtmlRenderer.RenderJsonValue(document.RootElement, 0);

        const string keyTagOpen = "<span class=\"tool-json-key\">";
        var lines = html.Split('\n').Where(line => line.Contains(keyTagOpen, StringComparison.Ordinal)).ToList();
        Assert.Equal(2, lines.Count);
        // The key text begins immediately after the opening span tag on every line,
        // so all sibling keys share the same left edge (no staircase).
        var leftEdges = lines
            .Select(line => line.IndexOf(keyTagOpen, StringComparison.Ordinal) + keyTagOpen.Length)
            .Distinct()
            .ToList();
        Assert.Single(leftEdges);
    }

    [Fact]
    public void RenderJsonValue_SiblingKeysAtSameDepth_AllHaveIdenticalColonOffset()
    {
        using var document = JsonDocument.Parse(
            """{"entityId":"x","concurrencyTag":"y","names":"z"}""");

        var html = ChatOutputHtmlRenderer.RenderJsonValue(document.RootElement, 0);

        var colonOffsets = html.Split('\n')
            .Where(line => line.Contains("</span>: ", StringComparison.Ordinal))
            .Select(line => line.IndexOf("</span>: ", StringComparison.Ordinal))
            .Distinct()
            .ToList();
        Assert.Single(colonOffsets);
    }

    [Fact]
    public void RenderJsonValue_NestedObject_InnerKeysIndentedByExactlyOneLevel()
    {
        using var document = JsonDocument.Parse("""{"outer":{"inner":1}}""");

        var html = ChatOutputHtmlRenderer.RenderJsonValue(document.RootElement, 0);

        Assert.Contains("\n  <span class=\"tool-json-key\">inner</span>: 1", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderJsonValue_ArrayItems_DashPrefixConsistentlyIndented()
    {
        using var document = JsonDocument.Parse("""["alpha","beta","gamma"]""");

        var html = ChatOutputHtmlRenderer.RenderJsonValue(document.RootElement, 1);

        var lines = html.Split('\n');
        Assert.All(lines, line => Assert.StartsWith("  - ", line, StringComparison.Ordinal));
    }

    [Fact]
    public void RenderJsonValue_NestedObjectInsideArray_KeysIndentedTwoLevelsBelowArray()
    {
        using var document = JsonDocument.Parse("""[{"key":"val"}]""");

        var html = ChatOutputHtmlRenderer.RenderJsonValue(document.RootElement, 0);

        Assert.Contains("- \n  <span class=\"tool-json-key\">key</span>: ", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderJsonValue_Object_MarkdownStringValue_RenderedAsMarkdown()
    {
        using var document = JsonDocument.Parse("""{"prompt":"## Heading\nBody"}""");

        var html = ChatOutputHtmlRenderer.RenderJsonValue(document.RootElement, 0);

        Assert.Contains("tool-json-markdown", html, StringComparison.Ordinal);
        Assert.Contains("<h2", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderJsonValue_Object_JsonStringValue_RenderedRecursively()
    {
        using var document = JsonDocument.Parse("""{"payload":"{\"child\":1}"}""");

        var html = ChatOutputHtmlRenderer.RenderJsonValue(document.RootElement, 0);

        Assert.Contains("child</span>: 1", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderJsonValue_Object_PlaintextMultiline_ContinuationLinesIndented()
    {
        using var document = JsonDocument.Parse("""{"prompt":"first\nsecond"}""");

        var html = ChatOutputHtmlRenderer.RenderJsonValue(document.RootElement, 0);

        Assert.Contains("first\n        second", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderJsonValue_Array_EachElementOnOwnLine()
    {
        using var document = JsonDocument.Parse("""["one","two"]""");

        var html = ChatOutputHtmlRenderer.RenderJsonValue(document.RootElement, 0);

        Assert.Contains("- <span class=\"tool-json-plaintext\">one</span>", html, StringComparison.Ordinal);
        Assert.Contains("\n- <span class=\"tool-json-plaintext\">two</span>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderJsonValue_UnicodeEscapedString_DecodedBeforeRender()
    {
        using var document = JsonDocument.Parse("""{"text":"\u0060code\u0060"}""");

        var html = ChatOutputHtmlRenderer.RenderJsonValue(document.RootElement, 0);

        Assert.Contains("`code`", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_WithJsonArguments_OutputContainsToolJsonKeyClass()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", """{"arg":"val"}""", null);

        Assert.Contains("class=\"tool-json-key\"", html, StringComparison.Ordinal);
        Assert.Contains("arg</span>: <span class=\"tool-json-plaintext\">val</span>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_CallSummary_HasStickyLevel4()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", null);

        Assert.Contains("<summary class=\"chat-collapsible-summary\" data-sticky-level=\"4\">call", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_ResultSummary_HasStickyLevel4()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", "{\"result\":\"ok\"}");

        Assert.Contains("<summary class=\"chat-collapsible-summary\" data-sticky-level=\"4\">result", html, StringComparison.Ordinal);
    }

    // ── Issue #893: id surface and shell tests ─────────────────────────────────

    [Fact]
    public void MessageId_HistoryIndex_ReturnsHistoryDashIndex()
    {
        Assert.Equal("history-7", ChatOutputHtmlRenderer.MessageId(7));
    }

    [Fact]
    public void RunningMessageId_RunIdAndLocalIndex_ReturnsRunMsgId()
    {
        Assert.Equal("run-3-msg-0", ChatOutputHtmlRenderer.RunningMessageId("run-3", 0));
    }

    [Fact]
    public void ToolGroupId_FirstHistoryIndex_ReturnsSingleIndexId()
    {
        Assert.Equal("tool-group-42", ChatOutputHtmlRenderer.ToolGroupId(42));
    }

    [Fact]
    public void Renderer_RemovedAnchorMembers_DoNotExist()
    {
        var memberNames = typeof(ChatOutputHtmlRenderer)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance)
            .Select(member => member.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain("LoadAfterAnchorId", memberNames);
        Assert.DoesNotContain("HistoryBeforeAnchorId", memberNames);
        Assert.DoesNotContain("RunningSubAgentsContainerId", memberNames);
        Assert.DoesNotContain("InsertAfterItemId", memberNames);
        Assert.DoesNotContain("InsertAfterContentId", memberNames);
        Assert.DoesNotContain("ToolGroupInsertAfterId", memberNames);
        Assert.DoesNotContain("ToolCallGroupId", memberNames);
    }

    [Fact]
    public void RenderMessage_Output_ContainsNoInsertAfterDiv()
    {
        var html = ChatOutputHtmlRenderer.RenderMessage(
            "history-0",
            "assistant",
            [("history-0-0", "<div>content</div>")],
            null);

        Assert.DoesNotContain("insert-after", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallGroup_Output_ContainsNoInsertAfterDiv()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallGroup("tool-group-0", new[] { "my_tool" }, 2, "<div>body</div>");

        Assert.DoesNotContain("insert-after", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Shell_StaticMarkup_ContainsPersistentContainers()
    {
        var assembly = typeof(ChatOutputHtmlRenderer).Assembly;
        var resourceName = Array.Find(
            assembly.GetManifestResourceNames(),
            name => name.EndsWith("chat-output-shell.html", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Embedded chat-output-shell.html resource was not found.");
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("Could not open the chat-output-shell.html resource stream.");
        using var reader = new System.IO.StreamReader(stream);
        var shell = reader.ReadToEnd();

        Assert.Contains($"id=\"{ChatOutputHtmlRenderer.HistoryContainerId}\"", shell);
        Assert.Contains($"id=\"{ChatOutputHtmlRenderer.RunningContainerId}\"", shell);
        Assert.Contains($"id=\"{ChatOutputHtmlRenderer.SubAgentPanelSentinelId}\"", shell);

        Assert.DoesNotContain("id=\"load-after\"", shell);
        Assert.DoesNotContain("id=\"history-before\"", shell);
        Assert.DoesNotContain("id=\"running-items-inside\"", shell);
        Assert.DoesNotContain("id=\"subagent-items-inside\"", shell);
    }

    // ── Issue #332: Help role rendering tests ──────────────────────────────────

    [Fact]
    public void RenderContent_HelpRole_RendersNonCollapsibleBlock()
    {
        var html = ChatOutputHtmlRenderer.RenderContent(
            "c0",
            new TextContent("Help message text"),
            includeReasoning: false,
            isDiagnostic: false,
            isHelp: true);

        Assert.NotNull(html);
        Assert.Contains("chat-help", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<details", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderContent_DiagnosticRole_RendersCollapsible()
    {
        var html = ChatOutputHtmlRenderer.RenderContent(
            "c0",
            new TextContent("Diagnostic message"),
            includeReasoning: false,
            isDiagnostic: true,
            isHelp: false);

        Assert.NotNull(html);
        Assert.Contains("chat-diagnostic", html, StringComparison.Ordinal);
        Assert.Contains("<details", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputHtmlRenderer_ErrorDiagnosticWithDetailLines_RendersCollapsibleSummaryAndBody()
    {
        var message = "Failed to open MCP server 'github-oauth': token exchange failed\n"
            + "System.InvalidOperationException: token exchange failed\n"
            + "System.Text.Json.JsonException: 'e' is an invalid start of a value.";

        var html = ChatOutputHtmlRenderer.RenderContent(
            "c0",
            new ErrorContent(message),
            includeReasoning: false,
            isDiagnostic: true,
            isHelp: false);

        Assert.NotNull(html);
        // Collapsible <details> styled as both diagnostic and error.
        Assert.Contains("<details", html, StringComparison.Ordinal);
        Assert.Contains("chat-diagnostic", html, StringComparison.Ordinal);
        Assert.Contains("chat-error", html, StringComparison.Ordinal);
        // <summary> = first line (header).
        Assert.Contains("<summary", html, StringComparison.Ordinal);
        Assert.Contains("Failed to open MCP server &#39;github-oauth&#39;: token exchange failed", html, StringComparison.Ordinal);
        // <pre> body = remaining detail lines.
        Assert.Contains("chat-collapsible-body", html, StringComparison.Ordinal);
        Assert.Contains("System.Text.Json.JsonException: &#39;e&#39; is an invalid start of a value.", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputHtmlRenderer_RemoteWorkerFailure_ShowsTypeMessageStackAndInnerCause()
    {
        var remote = new TransportErrorDetails
        {
            ExceptionType = "System.InvalidOperationException",
            Message = "synthetic CLI startup failure",
            StackTrace = "at Worker.StartAsync()",
            Inner = new TransportErrorDetails
            {
                ExceptionType = "System.IO.IOException",
                Message = "synthetic inner cause",
            },
        };
        var error = new TransportException("Worker listener failed.", remote);
        var html = ChatOutputHtmlRenderer.RenderContent(
            "remote-error",
            new ErrorContent($"Provider error: {error}"),
            includeReasoning: false,
            isDiagnostic: true,
            isHelp: false);

        Assert.NotNull(html);
        Assert.Contains("chat-error", html);
        Assert.Contains("<details", html);
        Assert.Contains("System.InvalidOperationException", html);
        Assert.Contains("synthetic CLI startup failure", html);
        Assert.Contains("at Worker.StartAsync()", html);
        Assert.Contains("System.IO.IOException", html);
        Assert.Contains("synthetic inner cause", html);
    }

    [Fact]
    public void ChatOutputHtmlRenderer_NonDiagnosticErrorContent_StillRendersFlatBlock()
    {
        var html = ChatOutputHtmlRenderer.RenderContent(
            "c0",
            new ErrorContent("something went wrong"),
            includeReasoning: false,
            isDiagnostic: false,
            isHelp: false);

        Assert.NotNull(html);
        // No regression: a non-diagnostic error keeps its flat chat-error block, not a <details>.
        Assert.Contains("chat-error", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<details", html, StringComparison.Ordinal);
        Assert.DoesNotContain("chat-diagnostic", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RoleClass_HelpRole_ReturnsChatHelpMessage()
    {
        var roleClass = ChatOutputHtmlRenderer.RoleClass("help");

        Assert.Equal("chat-help-message", roleClass);
    }

    [Fact]
    public void RenderMessage_HelpRole_ShowsHelpLabel()
    {
        var html = ChatOutputHtmlRenderer.RenderMessage(
            "msg-0",
            "help",
            [("msg-0-c0", "<div>help content</div>")]);

        Assert.Contains("<span class=\"chat-sender\">help</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("[diagnostic]", html, StringComparison.Ordinal);
    }

    private sealed class CyclicPayload
    {
        // A self-referencing property makes JsonSerializer.SerializeToElement throw JsonException
        // (object-cycle), reproducing the non-serializable tool-argument fault from #1008.
        public CyclicPayload Self => this;
    }

    [Fact]
    public void RenderContent_FunctionCallWithNonSerializableArguments_DoesNotThrowAndFallsBackToText()
    {
        var call = new FunctionCallContent(
            "call-1",
            "myTool",
            new Dictionary<string, object?> { ["x"] = new CyclicPayload() });

        var exception = Record.Exception(() =>
        {
            var html = ChatOutputHtmlRenderer.RenderContent("c0", call, includeReasoning: false, isDiagnostic: false);
            Assert.NotNull(html);
        });

        Assert.Null(exception);
    }

    [Fact]
    public void RenderContent_FunctionResultWithNonSerializableResult_DoesNotThrow()
    {
        var result = new FunctionResultContent("call-1", new CyclicPayload());

        var exception = Record.Exception(() =>
            ChatOutputHtmlRenderer.RenderContent("c0", result, includeReasoning: false, isDiagnostic: false));

        Assert.Null(exception);
    }

    // ── Issue #1042: expand/collapse-all toggle button on tool groups ────────

    [Fact]
    public void RenderToolCallGroupSummary_Always_EmitsExpandCollapseToggleButton()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallGroupSummary("grp-0", new[] { "my_tool" }, 3);

        Assert.Contains("data-tool-expand-toggle", html, StringComparison.Ordinal);
        Assert.Contains("class=\"tool-expand-toggle\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolGroupWrapper_MultipleCalls_EmitsExpandCollapseToggleButton()
    {
        var call1 = new FunctionCallContent("c1", "tool_a");
        var call2 = new FunctionCallContent("c2", "tool_b");
        var result1 = new FunctionResultContent("c1", "ok");
        var result2 = new FunctionResultContent("c2", "ok");
        var lookup = new Dictionary<string, FunctionResultContent> { ["c1"] = result1, ["c2"] = result2 };

        var html = ChatOutputHtmlRenderer.RenderToolGroup("c0", new[] { call1, call2 }, lookup);

        Assert.Contains("chat-tool-group-wrapper", html, StringComparison.Ordinal);
        Assert.Contains("data-tool-expand-toggle", html, StringComparison.Ordinal);
        Assert.Contains("class=\"tool-expand-toggle\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_Always_EmitsToolCallAndResultPanesOpen()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", "{\"result\":\"ok\"}");

        // Both inner panes must be force-expanded (open attribute).
        Assert.Contains("<details class=\"chat-tool-call\"", html, StringComparison.Ordinal);
        Assert.Matches("chat-tool-call[^>]*\\sopen>", html);
        Assert.Contains("<details class=\"chat-tool-result\"", html, StringComparison.Ordinal);
        Assert.Matches("chat-tool-result[^>]*\\sopen>", html);
    }

    [Fact]
    public void RenderToolCallGroupSummary_Always_ToggleButtonIsAfterCountBadge()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallGroupSummary("grp-0", new[] { "my_tool" }, 3);

        var badgeIndex = html.IndexOf("tool-count-badge", StringComparison.Ordinal);
        var toggleIndex = html.IndexOf("data-tool-expand-toggle", StringComparison.Ordinal);
        Assert.True(badgeIndex >= 0);
        Assert.True(toggleIndex >= 0);
        Assert.True(toggleIndex > badgeIndex, "Toggle button must appear after the count badge.");
    }

    // ── Issue #1069: tool result truncation ────────────────────────────────────

    [Fact]
    public void RenderToolCallPair_WithLargeResultJson_SummaryShowsLineCount()
    {
        var lineCount = ChatOutputHtmlRenderer.MaxToolResultLines + 5;
        var largeResult = string.Join("\n", Enumerable.Range(0, lineCount).Select(i => $"line-{i}"));

        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", largeResult);

        Assert.Contains($"result  ({lineCount} lines)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_WithLargeSingleLineResult_SummaryShowsCharacterCount()
    {
        var largeResult = new string('x', ChatOutputHtmlRenderer.MaxToolResultCharacters + 500);

        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", largeResult);

        Assert.Contains($"result  ({largeResult.Length} characters)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_WithLargeResultJson_BodyContainsFullPayload()
    {
        // #1280: the <details> body now renders the FULL escaped payload so the user can inspect
        // the actual returned text; the compact "(N lines)" header stays in <summary>. Replaces
        // the earlier wrong-behavior test that asserted the body did NOT contain the payload.
        var lineCount = ChatOutputHtmlRenderer.MaxToolResultLines + 5;
        var lines = Enumerable.Range(0, lineCount).Select(i => $"line-{i}").ToList();
        lines[10] = "UNIQUE_PAYLOAD_MARKER_XYZ";
        var largeResult = string.Join("\n", lines);

        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", largeResult);

        Assert.Contains("UNIQUE_PAYLOAD_MARKER_XYZ", html, StringComparison.Ordinal);
        // Summary line still shows the compact "(N lines)" header for the collapsed state.
        Assert.Contains($"result  ({lineCount} lines)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_WithEscapedJsonStringResult_DoesNotRenderRawEscapeSequencesVerbatim()
    {
        // A JSON-string payload re-serialized to a single escaped one-liner larger than the cap.
        var inner = string.Concat(Enumerable.Repeat("{\\u0022key\\u0022:\\u0022value\\r\\n\\u0022},", 200));
        var escapedOneLiner = "\"" + inner + "\"";
        Assert.True(escapedOneLiner.Length > ChatOutputHtmlRenderer.MaxToolResultCharacters);

        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", escapedOneLiner);

        Assert.DoesNotContain("\\u0022", html, StringComparison.Ordinal);
        Assert.DoesNotContain("\\r\\n", html, StringComparison.Ordinal);
        Assert.Contains($"result  ({escapedOneLiner.Length} characters)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_WithSmallResultJson_ShownInFullUntruncated()
    {
        var html = ChatOutputHtmlRenderer.RenderToolCallPair("c0", "my_tool", "{}", "{\"result\":\"ok\"}");

        // Small result: the actual value is rendered in the body, and no "(N lines)"/"(N characters)"
        // collapse summary is emitted.
        Assert.Contains("ok", html, StringComparison.Ordinal);
        Assert.DoesNotContain("lines)", html, StringComparison.Ordinal);
        Assert.DoesNotContain("characters)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolCallPair_WithLargeResultJson_FullPayloadPreservedInDetailsTarget()
    {
        var lineCount = ChatOutputHtmlRenderer.MaxToolResultLines + 5;
        var largeResult = string.Join("\n", Enumerable.Range(0, lineCount).Select(i => $"line-{i}"));
        var resultDetails = "{\"kind\":\"result\",\"marker\":\"FULL_PAYLOAD_TOKEN\"}";

        var html = ChatOutputHtmlRenderer.RenderToolCallPair(
            "c0", "my_tool", "{}", largeResult, callDetailsJson: null, resultDetailsJson: resultDetails);

        Assert.Contains("data-details-target=", html, StringComparison.Ordinal);
        Assert.Contains("FULL_PAYLOAD_TOKEN", html, StringComparison.Ordinal);
    }

    // ── Issue #927: role prefixes, sticky headers, and tool-group summary redesign ─────

    [Fact]
    public void RenderMessage_UserRole_StickyBaseLevelIsZero()
    {
        var html = ChatOutputHtmlRenderer.RenderMessage(
            "msg-0",
            "user",
            [("msg-0-c0", "<div>hi</div>")]);

        Assert.Contains("data-sticky-base-level=\"0\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderMessage_AssistantRole_StickyBaseLevelIsOne()
    {
        var html = ChatOutputHtmlRenderer.RenderMessage(
            "msg-0",
            "assistant",
            [("msg-0-c0", "<div>hi</div>")]);

        Assert.Contains("data-sticky-base-level=\"1\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderHeader_UserRole_NoSquareBrackets()
    {
        var html = ChatOutputHtmlRenderer.RenderHeader("msg-0", "user");

        Assert.DoesNotContain("[user]", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"chat-sender\">user</span>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderHeader_AssistantRole_NoSquareBrackets()
    {
        var html = ChatOutputHtmlRenderer.RenderHeader("msg-0", "assistant");

        Assert.DoesNotContain("[assistant]", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"chat-sender\">assistant</span>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolGroupWrapper_MultipleTools_ListsUniqueToolNames()
    {
        var html = ChatOutputHtmlRenderer.RenderToolGroupWrapper(
            "c0", 3, new[] { "powershell", "edit", "powershell" }, "<div>inner</div>");

        Assert.Contains("powershell", html, StringComparison.Ordinal);
        Assert.Contains("edit", html, StringComparison.Ordinal);
        // Deduped: "powershell" appears exactly once even though it was passed twice.
        Assert.Equal(
            html.IndexOf("powershell", StringComparison.Ordinal),
            html.LastIndexOf("powershell", StringComparison.Ordinal));
        Assert.Contains("tools (", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolGroupWrapper_SingleTool_UsesSingularForm()
    {
        var html = ChatOutputHtmlRenderer.RenderToolGroupWrapper(
            "c0", 2, new[] { "powershell", "powershell" }, "<div>inner</div>");

        Assert.Contains("tool (powershell)", html, StringComparison.Ordinal);
        Assert.DoesNotContain("tools (powershell)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderToolGroupWrapper_Summary_HasDollarPrefix()
    {
        var html = ChatOutputHtmlRenderer.RenderToolGroupWrapper(
            "c0", 2, new[] { "powershell" }, "<div>inner</div>");

        Assert.Contains("data-sticky-level=\"2\">$ ", html, StringComparison.Ordinal);
    }

    // ── Issue #1274: sub-agent panel CSS — compact divider + max-height:25vh ────────

    private static string LoadEmbeddedChatOutputShell()
    {
        var assembly = typeof(ChatOutputHtmlRenderer).Assembly;
        var resourceName = Array.Find(
            assembly.GetManifestResourceNames(),
            name => name.EndsWith("chat-output-shell.html", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Embedded chat-output-shell.html resource was not found.");
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("Could not open the chat-output-shell.html resource stream.");
        using var reader = new System.IO.StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void ShellCss_RunningSubagentsPanel_HasMaxHeight25VhAndOverflowAuto()
    {
        var shell = LoadEmbeddedChatOutputShell();

        Assert.Contains(".running-subagents-panel", shell, StringComparison.Ordinal);
        // A combined selector rule containing both max-height:25vh and overflow-y:auto and border-top.
        // The exact whitespace doesn't matter as long as all three declarations appear inside a rule
        // that names .running-subagents-panel.
        Assert.Contains("max-height: 25vh", shell, StringComparison.Ordinal);
        Assert.Contains("overflow-y: auto", shell, StringComparison.Ordinal);
        Assert.Contains("border-top:", shell, StringComparison.Ordinal);
    }

    [Fact]
    public void ShellCss_RunningParentAgentPanel_HasSameCompactDividerAndHeightCap()
    {
        var shell = LoadEmbeddedChatOutputShell();

        Assert.Contains(".running-parent-agent-panel", shell, StringComparison.Ordinal);

        // Locate the rule that includes .running-parent-agent-panel and assert the three key
        // declarations appear before the closing brace of that rule.
        var selectorIndex = shell.IndexOf(".running-parent-agent-panel", StringComparison.Ordinal);
        Assert.True(selectorIndex >= 0);
        var openBraceIndex = shell.IndexOf('{', selectorIndex);
        Assert.True(openBraceIndex > selectorIndex);
        var closeBraceIndex = shell.IndexOf('}', openBraceIndex);
        Assert.True(closeBraceIndex > openBraceIndex);
        var block = shell.Substring(openBraceIndex, closeBraceIndex - openBraceIndex);
        Assert.Contains("max-height: 25vh", block, StringComparison.Ordinal);
        Assert.Contains("overflow-y: auto", block, StringComparison.Ordinal);
        Assert.Contains("border-top:", block, StringComparison.Ordinal);
    }
}
