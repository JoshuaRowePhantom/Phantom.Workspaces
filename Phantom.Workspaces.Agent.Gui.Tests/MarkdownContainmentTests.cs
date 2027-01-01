using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AgentSchema;
using Avalonia.Headless.XUnit;
using Markdig;
using Markdig.Renderers;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class MarkdownContainmentTests
{
    internal static string DeepText(bool delimiters)
        => (delimiters
            ? string.Concat(Enumerable.Repeat("[literal ", 377)) + "end]"
            : string.Concat(Enumerable.Repeat("*a ", 300)) + "z" +
                string.Concat(Enumerable.Repeat(" a*", 300))) + "\r\n<tag>& \"quoted\"\nlast line";

    [Theory]
    [InlineData("argument")]
    [InlineData("derived")]
    [InlineData("same-message")]
    [InlineData("renderer")]
    public void MarkdownConversion_UnrelatedExtensionErrorsRemainObservable(string kind)
    {
        var known = Assert.Throws<ArgumentException>(() => Markdown.ToHtml(DeepText(false)));
        Assert.True(ChatMarkdownFormatter.IsDepthLimit(known));
        Exception failure = kind switch
        {
            "argument" => new ArgumentException("Unrelated extension argument failure."),
            "derived" => new ArgumentOutOfRangeException("extension"),
            "same-message" => new ArgumentException(known.Message),
            _ => new InvalidOperationException("Unrelated renderer failure."),
        };
        var builder = new MarkdownPipelineBuilder();
        builder.Extensions.Add(new FailingExtension(failure));
        var pipeline = builder.Build();
        var actual = Assert.Throws(failure.GetType(), () =>
            ChatMarkdownFormatter.Format("**ordinary Markdown**", pipeline, "chat-text"));
        Assert.Same(failure, actual);
        if (failure is ArgumentException argument) Assert.False(ChatMarkdownFormatter.IsDepthLimit(argument));
    }

    [Fact]
    public void MarkdownConversion_FallbackDiagnosticsContainStructureButNoPrivateInputOrSource()
    {
        var text = DeepText(true) + "\nPRIVATE-DIAGNOSTIC-SENTINEL\rfinal";
        using var writer = new StringWriter();
        using var listener = new TextWriterTraceListener(writer);
        Trace.Listeners.Add(listener);
        try
        {
            var formatted = ChatMarkdownFormatter.Format(text, new MarkdownPipelineBuilder().Build(),
                "chat-text", "private-source-name");
            Trace.Flush();
            var diagnostic = writer.ToString();
            Assert.True(formatted.IsFallback);
            Assert.Contains("Markdown formatting unavailable", formatted.Html);
            Assert.Contains("stage=ast-render", diagnostic);
            Assert.Contains("kind=chat-text", diagnostic);
            Assert.Contains($"characters={text.Length}; lines=5; openingBrackets=377; closingBrackets=1",
                diagnostic);
            Assert.DoesNotContain("private-source-name", diagnostic);
            Assert.DoesNotContain("PRIVATE-DIAGNOSTIC-SENTINEL", diagnostic);
            Assert.DoesNotContain("[literal", diagnostic);
            Assert.DoesNotContain("StackTrace", diagnostic);
        }
        finally { Trace.Listeners.Remove(listener); }
    }

    private sealed class FailingExtension(Exception failure) : IMarkdownExtension
    {
        public void Setup(MarkdownPipelineBuilder pipeline) { }
        public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer) => throw failure;
    }

    [Fact]
    public void MarkdownConversion_ParserDepthGuardReportsParsingAndPreservesCompleteText()
    {
        var text = string.Concat(Enumerable.Repeat("> ", 300)) + "leaf <tag>&\r\nend";
        var pipeline = new MarkdownPipelineBuilder().DisableHtml().Build();
        var guard = Assert.Throws<ArgumentException>(() => Markdown.Parse(text, pipeline));
        Assert.True(ChatMarkdownFormatter.IsDepthLimit(guard));
        using var writer = new StringWriter();
        using var listener = new TextWriterTraceListener(writer);
        Trace.Listeners.Add(listener);
        try
        {
            var formatted = ChatMarkdownFormatter.Format(text, pipeline, "chat-text");
            Trace.Flush();
            Assert.True(formatted.IsFallback);
            Assert.Contains("stage=parse;", writer.ToString());
            var start = formatted.Html.IndexOf("<pre ", StringComparison.Ordinal);
            start = formatted.Html.IndexOf('>', start) + 1;
            var end = formatted.Html.IndexOf("</pre>", start, StringComparison.Ordinal);
            Assert.Equal(text, WebUtility.HtmlDecode(formatted.Html[start..end]));
            Assert.DoesNotContain(text, writer.ToString());
        }
        finally { Trace.Listeners.Remove(listener); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RenderContent_DeepMarkdown_PreservesCompleteEscapedTextAndInspector(bool delimiters)
    {
        var text = DeepText(delimiters);
        var pipeline = new MarkdownPipelineBuilder().DisableHtml().UsePipeTables().UseAutoLinks().Build();
        var parsed = Markdown.Parse(text, pipeline);
        var guard = Assert.Throws<ArgumentException>(() => parsed.ToHtml(pipeline));
        Assert.Equal("Markdown elements in the input are too deeply nested - depth limit exceeded. Input is most likely not sensible or is a very large table.",
            guard.Message);

        var content = new TextContent(text);
        var html = Assert.IsType<string>(ChatOutputHtmlRenderer.RenderContent(
            "depth-content", content, includeReasoning: false, isDiagnostic: false));
        Assert.Contains("id=\"depth-content\"", html);
        Assert.Contains("data-copy-target", html);
        Assert.Contains("data-inspect-target", html);
        Assert.Contains("role=\"note\"", html);
        Assert.Contains("Markdown formatting unavailable", html);
        var start = html.IndexOf("<pre ", StringComparison.Ordinal);
        start = html.IndexOf('>', start) + 1;
        var end = html.IndexOf("</pre>", start, StringComparison.Ordinal);
        Assert.Equal(text, WebUtility.HtmlDecode(html[start..end]));
        Assert.DoesNotContain("<tag>", html);
        const string attribute = "data-details-target=\"";
        start = html.IndexOf(attribute, StringComparison.Ordinal) + attribute.Length;
        end = html.IndexOf('"', start);
        using var inspected = JsonDocument.Parse(WebUtility.HtmlDecode(html[start..end]));
        Assert.Equal(text, inspected.RootElement.GetProperty("Text").GetString());
        Assert.Equal(text, content.Text);

        var normal = ChatOutputHtmlRenderer.RenderContent("normal",
            new TextContent("**normal after failure** [safe](https://example.com)\n\n<script>literal</script>"),
            includeReasoning: false, isDiagnostic: false);
        Assert.Contains("<strong>normal after failure</strong>", normal);
        Assert.Contains("target=\"_blank\"", normal);
        Assert.DoesNotContain("<script>", normal);
        Assert.DoesNotContain("chat-markdown-fallback", normal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RenderContent_ToolMarkdown_UsesLosslessContainment(bool parsingGuard)
    {
        var text = parsingGuard
            ? string.Concat(Enumerable.Repeat("> ", 300)) + "leaf <tag>&\r\nend"
            : DeepText(true);
        text = "## Heading\n\n" + text;
        var original = text;
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { value = text }));
        var html = ChatOutputHtmlRenderer.RenderJsonValue(document.RootElement, indentLevel: 0);
        Assert.Contains("tool-json-markdown", html);
        Assert.Equal(original, document.RootElement.GetProperty("value").GetString());

        Assert.Contains("Markdown formatting unavailable", html);
        var start = html.IndexOf("<pre ", StringComparison.Ordinal);
        start = html.IndexOf('>', start) + 1;
        var end = html.IndexOf("</pre>", start, StringComparison.Ordinal);
        Assert.Equal(original, WebUtility.HtmlDecode(html[start..end]));
        Assert.DoesNotContain("<tag>", html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RenderContent_DeepReasoning_RemainsCompleteEscapedLiteralText(bool parsingGuard)
    {
        var text = parsingGuard
            ? string.Concat(Enumerable.Repeat("> ", 300)) + "leaf <tag>&\r\nend"
            : DeepText(true);
        text = "## Heading\n\n" + text;
        var content = new TextReasoningContent(text);
        var html = Assert.IsType<string>(ChatOutputHtmlRenderer.RenderContent(
            "reasoning-depth",
            content,
            includeReasoning: true,
            isDiagnostic: false));
        Assert.Contains("id=\"reasoning-depth\"", html);
        Assert.Contains("data-copy-target ", html);
        Assert.Contains("data-inspect-target", html);
        Assert.DoesNotContain("chat-markdown-fallback", html);
        Assert.DoesNotContain("<tag>", html);
        var start = html.IndexOf('>') + 1;
        var end = html.LastIndexOf("</div>", StringComparison.Ordinal);
        Assert.Equal(text, WebUtility.HtmlDecode(html[start..end]));
        const string attribute = "data-details-target=\"";
        start = html.IndexOf(attribute, StringComparison.Ordinal) + attribute.Length;
        end = html.IndexOf('"', start);
        using var inspected = JsonDocument.Parse(WebUtility.HtmlDecode(html[start..end]));
        Assert.Equal(text, inspected.RootElement.GetProperty("Text").GetString());
        Assert.Equal(text, content.Text);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_PopulationAndNavigationContainDeepMarkdownWithoutFaultingProjection(bool delimiters)
    {
        var text = DeepText(delimiters);
        var populated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2100).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.User,
                Contents = [new TextContent(index == 0 ? text : $"neighbor-{index}")],
            }));
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(source, [], () => false, sink,
            historyPopulation: () => populated.Task);
        await model.DrainHistoryInputAsync();
        source.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] });
        await model.DrainHistoryInputAsync();
        populated.SetResult();
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        Assert.Equal(2101, model.LogicalHistoryCount);
        Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
        Assert.Contains(sink.Commands, command => command.Content?.Contains("Markdown formatting unavailable",
            StringComparison.Ordinal) == true);
        Assert.Equal(0, await model.FindHistoryAsync("last line", 0));
        var first = Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 0);
        Assert.Equal(text, Assert.IsType<TextContent>(Assert.Single(first.Model.Source.Contents)).Text);
        Assert.Contains("Markdown formatting unavailable", first.Model.BuildHtml());
        Assert.Contains(model.HistorySlots, slot => slot.Model.SourceIndex == 1 &&
            slot.Model.BuildHtml().Contains("neighbor-1", StringComparison.Ordinal));
        await model.NavigateHistoryAsync(2100);
        source.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("**later update**")] });
        await model.DrainHistoryAsync();
        Assert.Equal(2102, model.LogicalHistoryCount);
        Assert.Contains(model.HistorySlots, slot => slot.Model.BuildHtml().Contains(
            "<strong>later update</strong>", StringComparison.Ordinal));
        await model.WaitForProjectionCapacityAsync();
        model.Dispose();
        await model.HistoryProjectionSettled;
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatOutput_ReplayAndHistoryHandoffPreserveOriginalMarkdownInput(bool delimiters)
    {
        var text = DeepText(delimiters);
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = Guid.NewGuid().ToString("N"),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"markdown-handoff","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
        });
        var source = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent(text), new FunctionCallContent("call", "tool", null)],
        };
        var running = chat.CreateRunningItem([source]);
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(chat.History, chat.RunningItems, () => false, sink);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var original = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        foreach (var name in new[] { "tool", "renamed", "renamed" })
        {
            chat.UpdateRunningItem(running, [source with
            {
                Contents = [new TextContent(text), new FunctionCallContent("call", name, null)],
            }]);
            await model.DrainHistoryAsync();
            var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
            Assert.Equal(text, Assert.IsType<TextContent>(slot.Model.Source.Contents[0]).Text);
            Assert.Contains("Markdown formatting unavailable", slot.Model.BuildHtml());
        }
        chat.CompleteRunningItem(running);
        await model.DrainHistoryAsync();
        Assert.Same(original, Assert.Single(model.HistorySlots));
        Assert.Equal(text, Assert.IsType<TextContent>(model.HistorySlots[0].Model.Source.Contents[0]).Text);
        Assert.Equal(text, Assert.IsType<TextContent>(chat.History[0].Contents[0]).Text);
        model.Dispose();
        await model.HistoryProjectionSettled;
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_RestoredDeepMarkdownCompletesWithPresentationAttached(bool delimiters)
    {
        var text = DeepText(delimiters);
        var session = Guid.NewGuid().ToString("N");
        var store = new InMemoryAgentPersistenceStore();
        var messages = Enumerable.Range(0, 2101).Select(index =>
            new ChatMessage(ChatRole.User, index == 2100 ? text : $"persisted-{index}")).ToArray();
        await store.StoreAsync(new()
        {
            Agent = new PersistedAgent { AgentSessionId = session },
            NewMessages = messages,
        });
        ChatOutputHtmlModel? model = null;
        var sink = new RecordingChatOutputHtmlSink();
        try
        {
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = session,
                ConfiguredStore = store,
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"markdown-restore","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            }, constructed => model = new ChatOutputHtmlModel(constructed.History,
                constructed.RunningItems, () => false, sink, historyPopulation: () => constructed.HistoryPopulated));
            Assert.NotNull(model);
            await chat.HistoryPopulated;
            await model.HistoryLoaded;
            await model.DrainHistoryAsync();
            Assert.Equal(2101, model.LogicalHistoryCount);
            Assert.Equal(text, Assert.IsType<TextContent>(Assert.Single(chat.History[^1].Contents)).Text);
            Assert.Contains(model.HistorySlots, slot => slot.Model.BuildHtml().Contains(
                "Markdown formatting unavailable", StringComparison.Ordinal));
            var stored = await store.ReadMessagesAsync(new ReadMessagesRequest { AgentSessionId = session });
            Assert.Equal(messages.Length, stored.Length);
            Assert.Equal(text, stored[^1].Text);
        }
        finally
        {
            if (model is not null)
            {
                model.Dispose();
                await model.HistoryProjectionSettled;
            }
        }
    }
}
