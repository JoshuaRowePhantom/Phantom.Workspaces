using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class VirtualChatHistoryProjectionTests(ITestOutputHelper output)
{
    [AvaloniaTheory]
    [InlineData(64)]
    [InlineData(128)]
    public async Task History_SourceGroupRange_IsPublishedOnlyByItsFirstAdmittedMember(int count)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, count + ChatOutputHtmlModel.HistoryChunkSize).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant, AssistantRunId = "range-authority",
                Contents = [new FunctionCallContent($"range-call-{index}", "read")],
            }));
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "range-generation", () => true, false, [],
            sink, null, null, null, Task.CompletedTask, sourceMode: true);
        source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
        await projection.Initialized;
        var original = projection.VisibleSlots.ToArray();
        sink.Delivered.Clear();
        source.Add(new()
        {
            Role = ChatRole.Assistant, AssistantRunId = "range-authority",
            Contents = [new FunctionCallContent($"range-call-{source.Count}", "read")],
        });
        await projection.DrainAsync();
        var positions = PositionMetadata();
        Assert.Equal(2, positions.Length);
        Assert.Single(positions, position => position.Length == 5);
        Assert.Single(positions, position => position.Length == 2);
        Assert.DoesNotContain(projection.VisibleSlots, current => ReferenceEquals(current, original[0]));
        Assert.All(original.Skip(1), slot => Assert.Contains(projection.VisibleSlots, current => ReferenceEquals(current, slot)));
        sink.Delivered.Clear();
        var pinned = projection.VisibleSlots.Last();
        await projection.ViewportAsync(0, 1, [pinned.Model.ElementId], projection.ViewportCatalogue);
        Assert.Single(PositionMetadata(), position => position.Length == 5);
        Assert.Contains(projection.VisibleSlots, current => current.Model.SourceIndex == 0);
        Assert.Contains(projection.VisibleSlots, current => ReferenceEquals(current, pinned));
        projection.Dispose();
        await projection.Settled;

        int[][] PositionMetadata() => sink.Delivered.Select(command =>
        {
            using var json = JsonDocument.Parse(command);
            return json.RootElement.TryGetProperty("location", out var location) &&
                location.GetString() == ChatOutputUpdateLocation.HistoryPosition.ToString().ToLowerInvariant()
                ? JsonSerializer.Deserialize<int[]>(json.RootElement.GetProperty("content").GetString()!) : null;
        }).OfType<int[]>().ToArray();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_ViewportRetiredCatalogueOrRemovedOccurrence_RejectsWithoutPoisoningTheActor(bool removeTarget)
    {
        var source = Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
        { Role = ChatRole.User, Contents = [new TextContent($"viewport-{index}")] }).ToList();
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false, [],
            sink, null, null, null, Task.CompletedTask);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await projection.Initialized;
            var oldCatalogue = projection.ViewportCatalogue;
            var navigation = Task.FromResult(0);
            if (removeTarget)
            {
                sink.PublicationGate = () =>
                {
                    sink.PublicationGate = null;
                    entered.TrySetResult();
                    return release.Task;
                };
                navigation = projection.NavigateAsync(1000);
                await entered.Task;
            }
            var viewport = removeTarget ? projection.ViewportAsync(50, 1, [], oldCatalogue) : null;
            var removed = source[50];
            source.RemoveAt(50);
            projection.CaptureChange(new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Remove, removed, 50), source);
            release.TrySetResult();
            await navigation;
            await projection.DrainAsync();
            var owners = projection.VisibleSlots.ToArray();
            viewport ??= projection.ViewportAsync(50, 1, [], oldCatalogue);
            Assert.Equal(-1, await viewport);
            Assert.Equal(owners, projection.VisibleSlots);
            Assert.Contains(sink.Delivered, command => command.Contains("data-history-viewport-rejected=\\u00221\\u0022",
                StringComparison.Ordinal));
            Assert.Equal(50, await projection.ViewportAsync(50, 2, [], projection.ViewportCatalogue));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                projection.ViewportAsync(500, 2, [], projection.ViewportCatalogue));
            Assert.Throws<ArgumentOutOfRangeException>(() => { _ = projection.ViewportAsync(0, 3, [], ""); });
        }
        finally
        {
            release.TrySetResult();
            projection.Dispose();
            await projection.Settled;
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_ViewportQueuedAcrossPrepend_RetainsTheRequestedCanonicalOccurrence(bool prependFirst)
    {
        var source = Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
        { Role = ChatRole.User, Contents = [new TextContent($"viewport-{index}")] }).ToList();
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false, [],
            sink, null, null, null, Task.CompletedTask);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await projection.Initialized;
            sink.PublicationGate = () =>
            {
                sink.PublicationGate = null;
                entered.TrySetResult();
                return release.Task;
            };
            var navigation = projection.NavigateAsync(1000);
            await entered.Task;
            var prefix = Enumerable.Range(0, 200).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }).ToArray();
            void Prepend()
            {
                source.InsertRange(0, prefix);
                projection.CaptureChange(new NotifyCollectionChangedEventArgs(
                    NotifyCollectionChangedAction.Add, prefix, 0), source);
            }
            if (prependFirst) Prepend();
            var viewport = projection.ViewportAsync(50, 1, [], projection.ViewportCatalogue);
            if (!prependFirst) Prepend();
            release.TrySetResult();
            await navigation;
            Assert.Equal(250, await viewport);
            Assert.Contains(projection.VisibleSlots, slot =>
                Assert.IsType<TextContent>(slot.Model.Source.Contents[0]).Text == "viewport-50");
            Assert.InRange(projection.VisibleSlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
            await projection.ViewportAsync(600, 2, [], projection.ViewportCatalogue);
            Assert.Equal(2200, projection.Count);
        }
        finally
        {
            release.TrySetResult();
            projection.Dispose();
            await projection.Settled;
        }
    }

    [AvaloniaFact]
    public async Task History_ViewportRetainsOnlyAdmittedOwnersWithinModelBudgetWithoutFocusNavigation()
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"viewport-{index}")] }));
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false, [],
            sink, null, null, null, Task.CompletedTask);
        source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
        await projection.Initialized;
        var selected = Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 1950);
        long request = 0;
        foreach (var ordinal in new[] { 0, 650, 1999, 0 })
        {
            sink.Delivered.Clear();
            await projection.ViewportAsync(ordinal, ++request, [selected.Model.ElementId, "history-unadmitted"], projection.ViewportCatalogue);
            Assert.Same(selected, Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 1950));
            Assert.Contains(projection.VisibleSlots, slot => slot.Model.SourceIndex == ordinal);
            Assert.InRange(projection.VisibleSlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
            Assert.DoesNotContain(sink.Delivered, command => command.Contains("data-history-target", StringComparison.Ordinal));
        }
        source.RemoveAt(1950);
        await projection.DrainAsync();
        Assert.DoesNotContain(selected, projection.VisibleSlots);
        await projection.ViewportAsync(0, ++request, [], projection.ViewportCatalogue);
        Assert.Equal(ChatOutputHtmlModel.HistoryChunkSize, projection.VisibleSlots.Count);
        await projection.NavigateAsync(1998);
        Assert.DoesNotContain(projection.VisibleSlots, slot => slot.Model.SourceIndex == 0);
        projection.Dispose();
        await projection.Settled;
    }

    [AvaloniaFact]
    public async Task History_ViewportRejectsStaleRequestsWithoutReplacingCurrentOwners()
    {
        var source = Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
        { Role = ChatRole.User, Contents = [new TextContent($"viewport-{index}")] }).ToArray();
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false, [],
            new PreparedSink(), null, null, null, Task.CompletedTask);
        await projection.Initialized;
        await projection.ViewportAsync(0, 2, [], projection.ViewportCatalogue);
        var owners = projection.VisibleSlots.ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() => projection.ViewportAsync(1500, 1, [], projection.ViewportCatalogue));
        Assert.Equal(owners, projection.VisibleSlots);
        projection.Dispose();
        await projection.Settled;
    }

    [AvaloniaTheory]
    [InlineData(null, false)]
    [InlineData("completed", false)]
    [InlineData("completed", true)]
    public async Task History_TwoSuppressedNarrationsStraddlingOwner_ReconcilesRetainedResult(
        string? run, bool mixed)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
        AgentChatHistoryItem Narration(string text) => new()
        {
            Role = ChatRole.Assistant, AssistantRunId = "active",
            Contents = [new TextContent(text)],
        };
        source.Add(Narration("before owner;"));
        var contents = new List<AIContent> { new FunctionCallContent("retained", "read") };
        if (mixed) contents.Insert(0, new TextContent("owner prose;"));
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run, Contents = contents });
        source.Add(Narration("after owner;"));
        var sink = new PreparedSink();
        var current = true;
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => current, false, ["active"],
            sink, null, null, null, Task.CompletedTask);
        source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
        await projection.Initialized;
        var owner = Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 2001).Model;
        var identity = owner.ElementId;
        var result = new FunctionResultContent("retained",
            new Dictionary<string, object?> { ["marker"] = "complete result;", ["number"] = 17, ["flag"] = true });
        source.Add(new() { Role = ChatRole.Tool, AssistantRunId = run, Contents = [result] });
        await projection.DrainAsync();
        Assert.True(owner.HasResultForCall("retained"));
        var target = ChatOutputHtmlRenderer.ContentId(identity, mixed ? 1 : 0) + (mixed ? "-tool" : "");
        Assert.Contains(ChatOutputHtmlRenderer.RenderToolResult(target, result), owner.BuildHtml());
        Assert.Equal(mixed ? "history-2001-1-tool" : "history-2001-0", target);
        AssertCompleteTypedResult(owner.BuildHtml(), target, "retained", "complete result;", "complete result;");
        Assert.Equal(Enumerable.Range(1801, 199).Append(2001),
            projection.VisibleSlots.Select(slot => slot.Model.SourceIndex));
        output.WriteLine("STRADDLING initial complete singleton payload/address reached.");

        foreach (var active in new[] { false, true, false })
        {
            sink.Delivered.Clear();
            projection.Refresh(false, active ? ["active"] : []);
            await projection.DrainAsync();
            var retained = Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 2001).Model;
            Assert.Equal(identity, retained.ElementId);
            Assert.Equal(active, retained.HasResultForCall("retained"));
            if (active)
            {
                Assert.Contains(ChatOutputHtmlRenderer.RenderToolResult(target, result), retained.BuildHtml());
                AssertCompleteTypedResult(retained.BuildHtml(), target, "retained", "complete result;", "complete result;");
            }
            else
            {
                Assert.DoesNotContain("complete result;", retained.BuildHtml());
                var standalone = Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 2003).Model;
                Assert.Contains(Assert.IsType<string>(ChatOutputHtmlRenderer.RenderContent(
                    ChatOutputHtmlRenderer.ContentId(standalone.ElementId, 0), result, false, false, false)),
                    standalone.BuildHtml());
                AssertStandaloneTypedResult(standalone, "history-2003-0", "retained", "complete result;");
            }
            Assert.Equal(active ? Enumerable.Range(1801, 199).Append(2001) : Enumerable.Range(1804, 200),
                projection.VisibleSlots.Select(slot => slot.Model.SourceIndex));
            Assert.Equal(200, projection.VisibleSlots.Count);
            using var baseline = new VirtualChatHistoryProjection(
                VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false,
                active ? ["active"] : [], new PreparedSink(), null, null, null, Task.CompletedTask);
            await baseline.Initialized;
            Assert.Equal(baseline.VisibleSlots.Select(slot => slot.Model.SourceIndex),
                projection.VisibleSlots.Select(slot => slot.Model.SourceIndex));
            Assert.Equal(baseline.VisibleSlots.Select(slot => slot.Model.BuildHtml()),
                projection.VisibleSlots.Select(slot => slot.Model.BuildHtml()));
            baseline.Dispose();
            await baseline.Settled;
            output.WriteLine($"STRADDLING active={active}: complete payload, ordered window, retirement/reinjection and baseline reached.");
        }
        Assert.Equal(2003, await projection.FindAsync("complete result;", 0));
        await projection.NavigateAsync(0);
        await projection.NavigateAsync(2003);
        Assert.False(Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 2001)
            .Model.HasResultForCall("retained"));
        AssertStandaloneTypedResult(Assert.Single(projection.VisibleSlots,
            slot => slot.Model.SourceIndex == 2003).Model, "history-2003-0", "retained", "complete result;");
        sink.Delivered.Clear();
        current = false;
        projection.Refresh(false, ["active"]);
        await projection.DrainAsync();
        Assert.Empty(sink.Delivered);
        projection.Dispose();
        await projection.Settled;
        Assert.Empty(projection.VisibleSlots);
        output.WriteLine("STRADDLING find/navigation replay, retired-generation no-delivery and explicit settlement reached.");
    }

    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task History_MixedOwnerCallCount_PreservesExactAddressesAndFullPayloadThroughVisibilityAndReplay(int calls)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
        AgentChatHistoryItem Narration(string text) => new()
        {
            Role = ChatRole.Assistant, AssistantRunId = "active", Contents = [new TextContent(text)],
        };
        source.Add(Narration("before owner;"));
        source.Add(new()
        {
            Role = ChatRole.Assistant, AssistantRunId = "completed",
            Contents = new AIContent[] { new TextContent("owner prose;") }.Concat(
                Enumerable.Range(0, calls).Select(index => (AIContent)new FunctionCallContent($"call-{index}", "read"))).ToArray(),
        });
        source.Add(Narration("after owner;"));
        var sink = new PreparedSink();
        var current = true;
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => current, false, ["active"],
            sink, null, null, null, Task.CompletedTask);
        source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
        await projection.Initialized;
        string Target(int index) => calls == 1 ? "history-2001-1-tool" : $"history-2001-1-tool-{index}";
        for (var index = 0; index < calls; index++)
        {
            source.Add(new()
            {
                Role = ChatRole.Tool, AssistantRunId = "completed",
                Contents = [new FunctionResultContent($"call-{index}", new Dictionary<string, object?>
                { ["marker"] = $"payload-{index} <tag> & \"quoted\";", ["number"] = 17, ["flag"] = true })],
            });
            await projection.DrainAsync();
            var owner = Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 2001).Model;
            AssertCompleteTypedResult(owner.BuildHtml(), Target(index), $"call-{index}",
                $"payload-{index} <tag> & \"quoted\";", $"payload-{index} &lt;tag&gt; &amp; &quot;quoted&quot;;");
        }
        foreach (var active in new[] { false, true, false })
        {
            projection.Refresh(false, active ? ["active"] : []);
            await projection.DrainAsync();
            var owner = Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 2001).Model;
            Assert.Equal("history-2001", owner.ElementId);
            Assert.Equal(200, projection.VisibleSlots.Count);
            var expectedPositions = active ? Enumerable.Range(1801, 199).Append(2001) :
                Enumerable.Range(1803 + calls, 200);
            Assert.Equal(expectedPositions, projection.VisibleSlots.Select(slot => slot.Model.SourceIndex));
            var html = owner.BuildHtml();
            Assert.True(html.IndexOf("owner prose;", StringComparison.Ordinal) <
                html.IndexOf($"id=\"{Target(0)}-call\"", StringComparison.Ordinal));
            Assert.Equal(active ? calls : 0, System.Text.RegularExpressions.Regex.Matches(html, "class=\"chat-tool-result\"").Count);
            for (var index = 0; index < calls; index++)
            {
                Assert.Equal(active, owner.HasResultForCall($"call-{index}"));
                if (active)
                    AssertCompleteTypedResult(html, Target(index), $"call-{index}",
                        $"payload-{index} <tag> & \"quoted\";", $"payload-{index} &lt;tag&gt; &amp; &quot;quoted&quot;;");
                else
                    AssertStandaloneTypedResult(Assert.Single(projection.VisibleSlots,
                        slot => slot.Model.SourceIndex == 2003 + index).Model,
                        $"history-{2003 + index}-0", $"call-{index}", $"payload-{index} <tag> & \"quoted\";");
            }
            if (calls == 1) Assert.DoesNotContain("history-2001-1-tool-0-result", html);
            else
                Assert.True(html.IndexOf("history-2001-1-tool-0-call", StringComparison.Ordinal) <
                    html.IndexOf("history-2001-1-tool-1-call", StringComparison.Ordinal));
            using var baseline = new VirtualChatHistoryProjection(
                VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false,
                active ? ["active"] : [], new PreparedSink(), null, null, null, Task.CompletedTask);
            await baseline.Initialized;
            Assert.Equal(baseline.VisibleSlots.Select(slot => slot.Model.BuildHtml()),
                projection.VisibleSlots.Select(slot => slot.Model.BuildHtml()));
            baseline.Dispose();
            await baseline.Settled;
        }
        Assert.Equal(2002 + calls, await projection.FindAsync($"payload-{calls - 1}", 0));
        await projection.NavigateAsync(0);
        await projection.NavigateAsync(source.Count - 1);
        AssertStandaloneTypedResult(projection.VisibleSlots.Last().Model, $"history-{2002 + calls}-0",
            $"call-{calls - 1}", $"payload-{calls - 1} <tag> & \"quoted\";");
        sink.Delivered.Clear();
        current = false;
        projection.Refresh(false, ["active"]);
        await projection.DrainAsync();
        Assert.Empty(sink.Delivered);
        projection.Dispose();
        await projection.Settled;
        Assert.Empty(projection.VisibleSlots);
        output.WriteLine($"CALLCOUNT calls={calls}: exact singleton/ordinal addresses, typed escaped full payload, separately delivered results, visibility/replay/retirement settled.");
    }

    private static void AssertCompleteTypedResult(string html, string target, string callId, string marker, string escapedMarker)
    {
        var expectedContent = new FunctionResultContent(callId, new Dictionary<string, object?>
            { ["marker"] = marker, ["number"] = 17, ["flag"] = true });
        var inspector = JsonSerializer.Serialize<AIContent>(expectedContent,
            new JsonSerializerOptions { WriteIndented = true, NewLine = Environment.NewLine });
        AssertTypedInspector(inspector, callId, marker);
        var escapedInspector = inspector.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
            .Replace("\"", "&quot;").Replace("'", "&#39;");
        var expected = $"<details class=\"chat-tool-result\" data-copy-target data-inspect-target data-details-target=\"{escapedInspector}\" id=\"{target}-result\" data-chat-occurrence=\"{target}-result\" open>"
            + "<summary class=\"chat-collapsible-summary\" data-sticky-level=\"4\">result  {</summary>"
            + "<pre class=\"chat-collapsible-body tool-json-value chat-scroll-x\">"
            + $"<span class=\"tool-json-key\">marker</span>: <span class=\"tool-json-plaintext\">{escapedMarker}</span>\n"
            + "<span class=\"tool-json-key\">number</span>: 17\n<span class=\"tool-json-key\">flag  </span>: True</pre></details>";
        Assert.Contains(expected, html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html,
            $"id=\"{System.Text.RegularExpressions.Regex.Escape(target)}-result\"").Cast<System.Text.RegularExpressions.Match>());
        Assert.Contains($"id=\"{target}-call\"", html);
        AssertTypedInspector(System.Net.WebUtility.HtmlDecode(
            System.Text.RegularExpressions.Regex.Match(expected, "data-details-target=\"([^\"]*)\"").Groups[1].Value),
            callId, marker);
    }

    private static void AssertStandaloneTypedResult(ChatMessageHtmlModel model, string target, string callId, string marker)
    {
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(model.Source.Contents));
        Assert.Equal(callId, result.CallId);
        var payload = Assert.IsType<Dictionary<string, object?>>(result.Result);
        Assert.Equal(new[] { "marker", "number", "flag" }, payload.Keys);
        Assert.Equal(marker, Assert.IsType<string>(payload["marker"]));
        Assert.Equal(17, Assert.IsType<int>(payload["number"]));
        Assert.True(Assert.IsType<bool>(payload["flag"]));
        var html = model.BuildHtml();
        var expectedContent = new FunctionResultContent(callId, new Dictionary<string, object?>
            { ["marker"] = marker, ["number"] = 17, ["flag"] = true });
        Assert.Contains(Assert.IsType<string>(ChatOutputHtmlRenderer.RenderContent(target, expectedContent, false, false, false)), html);
        Assert.Contains($"id=\"{target}\"", html);
        Assert.DoesNotContain("chat-tool-result", html);
        var match = System.Text.RegularExpressions.Regex.Match(html, "data-details-target=\"([^\"]*)\"");
        var inspector = System.Net.WebUtility.HtmlDecode(match.Groups[1].Value);
        Assert.Equal(JsonSerializer.Serialize<AIContent>(expectedContent,
            new JsonSerializerOptions { WriteIndented = true, NewLine = Environment.NewLine }), inspector);
        AssertTypedInspector(inspector, callId, marker);
        var escapedMarker = EscapeExpectedAttribute(marker);
        Assert.Contains($"<details class=\"chat-content chat-tool\" data-copy-target data-details-target=\"{EscapeExpectedAttribute(ExpectedTypedInspector(callId, marker))}\" data-inspect-target data-sticky-base-level=\"1\" id=\"{target}\">"
            + $"<summary class=\"chat-collapsible-summary\" data-sticky-level=\"0\">tool result: {callId}</summary>"
            + "<pre class=\"chat-collapsible-body chat-scroll-x tool-json-value\">"
            + ExpectedTypedBody(escapedMarker) + "</pre></details>", html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, $"id=\"{target}\"")
            .Cast<System.Text.RegularExpressions.Match>());
    }

    private static string EscapeExpectedAttribute(string text)
        => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
            .Replace("\"", "&quot;").Replace("'", "&#39;");

    private static string ExpectedTypedInspector(string callId, string marker)
        => string.Join(Environment.NewLine,
            "{",
            "  \"$type\": \"functionResult\",",
            "  \"Result\": {",
            $"    \"marker\": {JsonSerializer.Serialize(marker)},",
            "    \"number\": 17,",
            "    \"flag\": true",
            "  },",
            $"  \"CallId\": {JsonSerializer.Serialize(callId)},",
            "  \"Annotations\": null,",
            "  \"AdditionalProperties\": null",
            "}");

    private static string ExpectedTypedBody(string escapedMarker)
        => $"<span class=\"tool-json-key\">marker</span>: <span class=\"tool-json-plaintext\">{escapedMarker}</span>\n"
            + "<span class=\"tool-json-key\">number</span>: 17\n<span class=\"tool-json-key\">flag  </span>: True";

    private static void AssertTypedInspector(string inspector, string callId, string marker)
    {
        Assert.Equal(ExpectedTypedInspector(callId, marker), inspector);
        using var document = JsonDocument.Parse(inspector);
        var content = document.RootElement;
        Assert.Equal(new[] { "$type", "Result", "CallId", "Annotations", "AdditionalProperties" },
            content.EnumerateObject().Select(property => property.Name));
        Assert.Equal("functionResult", content.GetProperty("$type").GetString());
        Assert.Equal(callId, content.GetProperty("CallId").GetString());
        Assert.Equal(JsonValueKind.Null, content.GetProperty("Annotations").ValueKind);
        Assert.Equal(JsonValueKind.Null, content.GetProperty("AdditionalProperties").ValueKind);
        var result = content.GetProperty("Result");
        Assert.Equal(JsonValueKind.Object, result.ValueKind);
        Assert.Equal(new[] { "marker", "number", "flag" }, result.EnumerateObject().Select(property => property.Name));
        Assert.Equal(JsonValueKind.String, result.GetProperty("marker").ValueKind);
        Assert.Equal(marker, result.GetProperty("marker").GetString());
        Assert.Equal(JsonValueKind.Number, result.GetProperty("number").ValueKind);
        Assert.Equal(17, result.GetProperty("number").GetInt32());
        Assert.Equal(JsonValueKind.True, result.GetProperty("flag").ValueKind);
    }

    [Fact]
    public void History_TypedResultInspector_DefaultNewlinesMatchRawRendererContract()
    {
        const string marker = "line\rnext\nboth\r\n<tag> & \"quoted\" 'end';";
        const string escapedBodyMarker = "line\n        next\n        both\n        &lt;tag&gt; &amp; &quot;quoted&quot; &#39;end&#39;;";
        var expectedInspector = string.Join(Environment.NewLine,
            "{",
            "  \"$type\": \"functionResult\",",
            "  \"Result\": {",
            "    \"marker\": \"line\\rnext\\nboth\\r\\n\\u003Ctag\\u003E \\u0026 \\u0022quoted\\u0022 \\u0027end\\u0027;\",",
            "    \"number\": 17,",
            "    \"flag\": true",
            "  },",
            "  \"CallId\": \"newline\",",
            "  \"Annotations\": null,",
            "  \"AdditionalProperties\": null",
            "}");
        Assert.Equal(expectedInspector, ExpectedTypedInspector("newline", marker));
        AssertTypedInspector(expectedInspector, "newline", marker);
        var html = ChatOutputHtmlRenderer.RenderToolResult("literal", new FunctionResultContent("newline",
            new Dictionary<string, object?> { ["marker"] = marker, ["number"] = 17, ["flag"] = true }));
        AssertCompleteTypedResult(html + "<details id=\"literal-call\"></details>",
            "literal", "newline", marker, escapedBodyMarker);
        Assert.Contains($"data-details-target=\"{EscapeExpectedAttribute(expectedInspector)}\"", html);
        Assert.Contains(ExpectedTypedBody(escapedBodyMarker), html);
    }

    [Fact]
    public void History_TypedResultOracle_MeaningfulMutationsAreRejected()
    {
        var original = ExpectedTypedInspector("owned", "<whole> & \"quoted\";");
        var newline = Environment.NewLine;
        var mutations = new[]
        {
            original.Replace($"    \"number\": 17,{newline}", ""),
            original.Replace("\"number\": 17", "\"extra\": 9, \"number\": 17"),
            original.Replace($"    \"number\": 17,{newline}    \"flag\": true",
                $"    \"flag\": true,{newline}    \"number\": 17"),
            original.Replace("\"number\": 17", "\"number\": 17, \"number\": 17"),
            original.Replace("\"number\": 17", "\"number\": \"17\""),
            original.Replace("\"flag\": true", "\"flag\": \"true\""),
            original.Replace("\"functionResult\"", "\"text\""),
            original.Replace($"  \"$type\": \"functionResult\",{newline}", ""),
            original.Replace("\"owned\"", "\"other-owner\""),
            original.Replace($"  \"CallId\": \"owned\",{newline}", ""),
            original.Replace("whole", "who"),
            original[..^1],
            original.Replace("\"Annotations\": null", "\"Annotations\": []"),
            original.Replace("\"AdditionalProperties\": null", "\"AdditionalProperties\": {}"),
            original.Replace("\\u003Cwhole\\u003E", "<whole>"),
        };
        foreach (var mutation in mutations)
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                AssertTypedInspector(mutation, "owned", "<whole> & \"quoted\";"));

        var inspector = EscapeExpectedAttribute(ExpectedTypedInspector("owned", "whole;"));
        var details = $"<details class=\"chat-tool-result\" data-copy-target data-inspect-target data-details-target=\"{inspector}\" id=\"singleton-result\" data-chat-occurrence=\"singleton-result\" open>"
            + "<summary class=\"chat-collapsible-summary\" data-sticky-level=\"4\">result  {</summary>"
            + "<pre class=\"chat-collapsible-body tool-json-value chat-scroll-x\">"
            + ExpectedTypedBody("whole;") + "</pre></details>";
        var html = "<details id=\"singleton-call\"></details>" + details;
        AssertCompleteTypedResult(html, "singleton", "owned", "whole;", "whole;");
        foreach (var mutation in new[]
        {
            html.Replace(" data-copy-target", ""),
            html.Replace(" data-inspect-target", ""),
            html.Replace("id=\"singleton-result\"", "id=\"singleton-0-result\""),
            html.Replace("id=\"singleton-call\"", "id=\"other-call\""),
            html.Replace("&quot;", "\""),
            html.Replace("whole;", "who;"),
            html + details,
        })
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                AssertCompleteTypedResult(mutation, "singleton", "owned", "whole;", "whole;"));
    }

    [AvaloniaTheory]
    [InlineData(128, null, false)]
    [InlineData(256, null, false)]
    [InlineData(128, "completed", false)]
    [InlineData(256, "completed", false)]
    [InlineData(128, "completed", true)]
    [InlineData(256, "completed", true)]
    public async Task History_VisibleAppendsOutsidePinnedWindow_DoNotReprepareRetainedFragments(
        int count, string? run, bool mixed)
    {
        var contents = Enumerable.Range(0, count).Select(index => (AIContent)new FunctionCallContent(
            $"call-{index:D4}", "read", new Dictionary<string, object?> { ["path"] = $"file-{index:D4}" })).ToList();
        if (mixed) contents.Insert(0, new TextContent("complete owner prose;"));
        var source = new ObservableCollection<AgentChatHistoryItem>
        {
            new() { Role = ChatRole.Assistant, AssistantRunId = run, Contents = contents },
        };
        for (var index = 0; index < 2200; index++)
            source.Add(new() { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] });
        var current = true;
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => current, false, [],
            sink, null, null, null, Task.CompletedTask);
        source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
        await projection.Initialized;
        await projection.NavigateAsync(0);
        var models = projection.VisibleSlots.Select(slot => slot.Model).ToArray();
        var html = models.Select(model => model.BuildHtml()).ToArray();
        Assert.Equal(0, models[0].SourceIndex);
        for (var index = 0; index < count; index++)
            Assert.Contains($"file-{index:D4}", html[0]);
        var fragments = projection.FullFragmentCharacters;
        var prepared = sink.PreparedBytes;
        var delivered = sink.DeliveredBytes;
        var indexed = models.Sum(model => model.ContentIndexVisits);
        var rendered = models.Sum(model => model.RenderPasses + model.ToolBindingRenderCount);
        var metadata = projection.MetadataVisits;
        sink.Delivered.Clear();
        for (var index = 0; index < count; index++)
        {
            source.Add(new() { Role = ChatRole.User, Contents = [new TextContent($"visible-tail-{index:D4};")] });
            await projection.CapacityAvailable();
            await projection.DrainAsync();
            using var command = JsonDocument.Parse(Assert.Single(sink.Delivered));
            Assert.Equal("history-navigation-state", command.RootElement.GetProperty("path").GetString());
            Assert.Contains($"data-history-count=\"{source.Count}\"", command.RootElement.GetProperty("content").GetString());
            Assert.Contains("data-history-start=\"0\"", command.RootElement.GetProperty("content").GetString());
            Assert.Equal(models, projection.VisibleSlots.Select(slot => slot.Model));
            sink.Delivered.Clear();
        }
        Assert.Equal(html, models.Select(model => model.BuildHtml()));
        Assert.Equal(count, projection.MetadataVisits - metadata);
        Assert.Equal(indexed, models.Sum(model => model.ContentIndexVisits));
        Assert.Equal(rendered, models.Sum(model => model.RenderPasses + model.ToolBindingRenderCount));
        Assert.Equal(fragments, projection.FullFragmentCharacters);
        Assert.Equal(sink.PreparedBytes - prepared, sink.DeliveredBytes - delivered);
        Assert.InRange(sink.PreparedBytes - prepared, count * 100L, count * 2000L);
        Assert.InRange(fragments, count * 100L, 1_000_000L + count * 10000L);
        output.WriteLine($"PINNED n={count}; run={run ?? "null"}; mixed={mixed}; initialAndNavigationFragments={fragments}; " +
            $"initialPreparedBytes={prepared}; initialDeliveredBytes={delivered}; initialIndex={indexed}; initialRenders={rendered}; " +
            $"totalMetadata={projection.MetadataVisits}; fragmentDelta={projection.FullFragmentCharacters - fragments}; " +
            $"preparedDelta={sink.PreparedBytes - prepared}; deliveredDelta={sink.DeliveredBytes - delivered}");
        Assert.Equal(source.Count - 1, await projection.FindAsync($"visible-tail-{count - 1:D4};", 0));
        await projection.NavigateAsync(source.Count - 1);
        Assert.Contains($"visible-tail-{count - 1:D4};", projection.VisibleSlots.Last().Model.BuildHtml());
        source.Add(new() { Role = ChatRole.User, Contents = [new TextContent("visible-in-current-tail;")] });
        await projection.DrainAsync();
        Assert.Contains("visible-in-current-tail;", projection.VisibleSlots.Last().Model.BuildHtml());
        await projection.NavigateAsync(0);
        Assert.Equal(html, projection.VisibleSlots.Select(slot => slot.Model.BuildHtml()));
        sink.Delivered.Clear();
        current = false;
        source.Add(new() { Role = ChatRole.User, Contents = [new TextContent("retired;")] });
        await projection.DrainAsync();
        Assert.Empty(sink.Delivered);
        projection.Dispose();
        await projection.Settled;
    }

    [AvaloniaTheory]
    [InlineData(null, false)]
    [InlineData("completed", false)]
    [InlineData("completed", true)]
    public async Task History_SharedGroupOutsidePinnedWindow_TotalPreparationScalesLinearly(string? run, bool mixed)
    {
        async Task<(long Work, long Characters, long Bytes)> MeasureAsync(int count)
        {
            var contents = Enumerable.Range(0, count).Select(index => (AIContent)new FunctionCallContent(
                $"large-{index:D4}", "read", new Dictionary<string, object?> { ["path"] = $"file-{index:D4};" })).ToList();
            if (mixed) contents.Insert(0, new TextContent("complete owner prose;"));
            var source = new ObservableCollection<AgentChatHistoryItem>
            {
                new() { Role = ChatRole.Assistant, AssistantRunId = run, Contents = contents },
            };
            AgentChatHistoryItem Call(int index) => new()
            {
                Role = ChatRole.Assistant, AssistantRunId = run,
                Contents = [new FunctionCallContent($"small-{index:D4}", index < 2200 ? "read" : $"tool-{(index - 2200) % 40:D2}")],
            };
            for (var index = 0; index < 2200; index++) source.Add(Call(index));
            var sink = new PreparedSink();
            using var projection = new VirtualChatHistoryProjection(
                VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false, [],
                sink, null, null, null, Task.CompletedTask);
            source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
            await projection.Initialized;
            var allModels = projection.VisibleSlots.Select(slot => slot.Model).ToHashSet();
            await projection.NavigateAsync(0);
            var retained = projection.VisibleSlots.Select(slot => slot.Model).ToArray();
            allModels.UnionWith(retained);
            var html = retained.Select(model => model.BuildHtml()).ToArray();
            var fragments = projection.FullFragmentCharacters;
            var indexes = allModels.Sum(model => model.ContentIndexVisits);
            var renders = allModels.Sum(model => model.RenderPasses + model.ToolBindingRenderCount);
            var prepared = sink.PreparedBytes;
            var summaries = projection.GroupSummaryCharacters;
            var groupId = $"tool-group-{(mixed ? 1 : 0)}";
            for (var index = 0; index < count; index++)
            {
                sink.Delivered.Clear();
                source.Add(Call(2200 + index));
                await projection.DrainAsync();
                var commands = sink.Delivered.Select(value => JsonDocument.Parse(value)).ToArray();
                try
                {
                    Assert.Equal(2, commands.Length);
                    var summary = Assert.Single(commands, command =>
                        command.RootElement.GetProperty("path").GetString() != "history-navigation-state");
                    Assert.Equal(ChatOutputHtmlRenderer.ToolGroupSummaryId(groupId),
                        summary.RootElement.GetProperty("path").GetString());
                    var names = new List<string> { "read" };
                    names.AddRange(Enumerable.Range(0, Math.Min(index + 1, 40)).Select(value => $"tool-{value:D2}"));
                    var expectedNames = names.Take(32).ToList();
                    if (names.Count > 32) expectedNames.Add($"+{names.Count - 32} more (find all history)");
                    Assert.Equal(ChatOutputHtmlRenderer.RenderToolCallGroupSummary(
                        groupId, expectedNames, 2201 + index + (mixed ? 0 : count), []),
                        summary.RootElement.GetProperty("content").GetString());
                    Assert.DoesNotContain("file-", summary.RootElement.GetProperty("content").GetString());
                    var navigation = Assert.Single(commands, command =>
                        command.RootElement.GetProperty("path").GetString() == "history-navigation-state");
                    Assert.Contains($"data-history-count=\"{source.Count}\"",
                        navigation.RootElement.GetProperty("content").GetString());
                }
                finally { foreach (var command in commands) command.Dispose(); }
                Assert.Equal(retained, projection.VisibleSlots.Select(slot => slot.Model));
            }
            Assert.Equal(html, retained.Select(model => model.BuildHtml()));
            Assert.Equal(fragments, projection.FullFragmentCharacters);
            Assert.Equal(indexes, allModels.Sum(model => model.ContentIndexVisits));
            Assert.Equal(renders, allModels.Sum(model => model.RenderPasses + model.ToolBindingRenderCount));
            Assert.Equal(2201 + count, projection.MetadataVisits);
            Assert.InRange(projection.GroupSummaryCharacters - summaries, count, count * 8000L);
            Assert.InRange(sink.PreparedBytes - prepared, count * 100L, count * 16000L);
            Assert.Equal(sink.PreparedBytes, sink.DeliveredBytes);
            var work = projection.MetadataVisits + indexes + renders;
            var characters = projection.FullFragmentCharacters + projection.GroupSummaryCharacters + sink.PreparedCharacters;
            var measured = (work, characters, sink.PreparedBytes);
            output.WriteLine($"SHARED-GROUP n={count}; run={run ?? "null"}; mixed={mixed}; TOTALwork={work}; " +
                $"TOTALmetadata={projection.MetadataVisits}; TOTALindex={indexes}; TOTALrenders={renders}; " +
                $"TOTALfullFragments={projection.FullFragmentCharacters}; TOTALsummaryCharacters={projection.GroupSummaryCharacters}; " +
                $"TOTALpreparationCharacters={characters}; TOTALpreparedUTF8={sink.PreparedBytes}; TOTALdeliveredUTF8={sink.DeliveredBytes}; " +
                $"appendFullFragments={projection.FullFragmentCharacters - fragments}; appendUTF8={sink.PreparedBytes - prepared}");

            sink.Delivered.Clear();
            source[0] = source[0] with { Contents = [new FunctionCallContent("changed", "write",
                new Dictionary<string, object?> { ["path"] = "complete changed retained member;" })] };
            await projection.DrainAsync();
            if (mixed) Assert.True(projection.FullFragmentCharacters > fragments);
            else
            {
                Assert.Equal(fragments, projection.FullFragmentCharacters);
                var updates = sink.Delivered.Select(value => JsonDocument.Parse(value)).ToArray();
                try
                {
                    var changed = Assert.Single(updates, command =>
                        command.RootElement.TryGetProperty("content", out var html) &&
                        html.GetString()!.Contains("complete changed retained member;", StringComparison.Ordinal));
                    Assert.Equal(projection.VisibleSlots[0].Model.ElementId + "-0",
                        changed.RootElement.GetProperty("path").GetString());
                    Assert.Equal("replace", changed.RootElement.GetProperty("location").GetString());
                    Assert.DoesNotContain(updates, command =>
                        command.RootElement.GetProperty("path").GetString() == ChatOutputHtmlRenderer.HistoryContainerId);
                }
                finally { foreach (var command in updates) command.Dispose(); }
            }
            Assert.Contains("complete changed retained member;", projection.VisibleSlots[0].Model.BuildHtml());
            Assert.DoesNotContain("file-0000;", projection.VisibleSlots[0].Model.BuildHtml());
            Assert.Equal(0, await projection.FindAsync("complete changed retained member;", 0));
            await projection.NavigateAsync(source.Count - 1);
            Assert.Contains($"small-{2199 + count:D4}", projection.VisibleSlots.Last().Model.BuildHtml());
            await projection.NavigateAsync(0);
            Assert.Contains("complete changed retained member;", projection.VisibleSlots[0].Model.BuildHtml());
            projection.Dispose();
            await projection.Settled;
            return measured;
        }
        var smaller = await MeasureAsync(128);
        var larger = await MeasureAsync(256);
        Assert.InRange(larger.Work, smaller.Work, smaller.Work * 2.1);
        Assert.InRange(larger.Characters, smaller.Characters, smaller.Characters * 2.1);
        Assert.InRange(larger.Bytes, smaller.Bytes, smaller.Bytes * 2.1);
    }

    [AvaloniaFact]
    public async Task History_PinnedSingletonBecomingSharedGroup_StillPublishesStructuralChange()
    {
        var source = new ObservableCollection<AgentChatHistoryItem>
        {
            new() { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("first", "read")] },
        };
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(VirtualChatHistoryProjection.Capture(source),
            "test-generation", () => true, false, [], sink, null, null, null, Task.CompletedTask);
        source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
        await projection.Initialized;
        await projection.NavigateAsync(0);
        sink.Delivered.Clear();
        source.Add(new() { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("second", "write")] });
        await projection.DrainAsync();
        Assert.Contains(sink.Delivered, command => command.Contains("chat-tool-group-body", StringComparison.Ordinal));
        Assert.Equal(2, projection.VisibleSlots.Count);
        projection.Dispose();
        await projection.Settled;
    }

    [AvaloniaTheory]
    [InlineData(null, false)]
    [InlineData("unrelated", false)]
    [InlineData("unrelated", true)]
    public async Task History_UnrelatedRunningRoots_TotalPreparationScalesLinearly(string? rootRun, bool mixed)
    {
        async Task<(long Work, long Characters, long Bytes)> MeasureAsync(int count)
        {
            var history = new ObservableCollection<AgentChatHistoryItem>(
                Enumerable.Range(0, 2200).Select(index => new AgentChatHistoryItem
                { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index};")] }));
            var contents = Enumerable.Range(0, count).Select(index => (AIContent)new FunctionCallContent(
                $"retained-{index:D4}", "read", new Dictionary<string, object?> { ["path"] = $"file-{index:D4};" })).ToList();
            if (mixed) contents.Insert(0, new TextContent("complete historical owner prose;"));
            history.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "historical", Contents = contents });
            var roots = new ObservableCollection<AgentChatRunningItem>();
            var sink = new PreparedSink();
            using var model = new ChatOutputHtmlModel(history, roots, () => false, sink);
            await model.HistoryLoaded;
            var retained = model.HistorySlots.Select(slot => slot.Model).ToArray();
            var html = retained.Select(item => item.BuildHtml()).ToArray();
            var fragments = model.HistoryFullFragmentCharacters;
            var indexed = retained.Sum(item => item.ContentIndexVisits);
            var rendered = retained.Sum(item => item.RenderPasses + item.ToolBindingRenderCount);
            long rootWork = 0;
            for (var index = 0; index < count; index++)
            {
                var root = new AgentChatRunningItem { AssistantRunId = rootRun };
                root.Items.Add(new() { Role = ChatRole.Assistant, AssistantRunId = rootRun,
                    Contents = [new FunctionCallContent($"running-{index:D4}", "write")] });
                sink.Delivered.Clear();
                roots.Add(root);
                await model.DrainHistoryAsync();
                var running = Assert.Single(model.RunningModels);
                rootWork += running.RemovalRepairVisits + running.MessageSlots.Sum(slot =>
                    slot.Model.ContentIndexVisits + slot.Model.RenderPasses + slot.Model.ToolBindingRenderCount);
                Assert.Contains(sink.Delivered, command => command.Contains($"running-{index:D4}", StringComparison.Ordinal));
                Assert.Equal(retained, model.HistorySlots.Select(slot => slot.Model));
                Assert.DoesNotContain(sink.Delivered, command => command.Contains("file-", StringComparison.Ordinal));
                sink.Delivered.Clear();
                roots.Remove(root);
                await model.DrainHistoryAsync();
                Assert.Empty(model.RunningModels);
                Assert.Equal(retained, model.HistorySlots.Select(slot => slot.Model));
                Assert.DoesNotContain(sink.Delivered, command => command.Contains("file-", StringComparison.Ordinal));
            }
            Assert.Equal(html, retained.Select(item => item.BuildHtml()));
            Assert.Equal(fragments, model.HistoryFullFragmentCharacters);
            Assert.Equal(indexed, retained.Sum(item => item.ContentIndexVisits));
            Assert.Equal(rendered, retained.Sum(item => item.RenderPasses + item.ToolBindingRenderCount));
            Assert.Equal(history.Count, model.HistoryMetadataVisits);
            Assert.Equal(sink.PreparedBytes, sink.DeliveredBytes);
            var work = model.HistoryMetadataVisits + indexed + rendered + rootWork;
            var characters = model.HistoryFullFragmentCharacters + model.HistoryGroupSummaryCharacters + sink.PreparedCharacters;
            var measured = (work, characters, sink.PreparedBytes);
            output.WriteLine($"UNRELATED-ROOTS n={count}; run={rootRun ?? "null"}; mixed={mixed}; transitions={count * 2}; " +
                $"TOTALwork={work}; TOTALmetadata={model.HistoryMetadataVisits}; TOTALindex={indexed}; TOTALrenders={rendered}; " +
                $"rootWork={rootWork}; TOTALfullFragments={model.HistoryFullFragmentCharacters}; " +
                $"TOTALpreparationCharacters={characters}; TOTALpreparedUTF8={sink.PreparedBytes}; TOTALdeliveredUTF8={sink.DeliveredBytes}; " +
                $"transitionFullFragments={model.HistoryFullFragmentCharacters - fragments}");

            var related = new AgentChatRunningItem { AssistantRunId = "historical" };
            roots.Add(related);
            await model.DrainHistoryAsync();
            Assert.DoesNotContain(model.HistorySlots, slot => slot.Model.SourceIndex == 2200);
            roots.Remove(related);
            await model.DrainHistoryAsync();
            var owner = Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 2200).Model;
            Assert.Equal(html[^1], owner.BuildHtml());
            const string marker = "complete changed result <tag> & \"quoted\";";
            history.Add(new() { Role = ChatRole.Tool, AssistantRunId = "historical", Contents =
                [new FunctionResultContent("retained-0000", new Dictionary<string, object?>
                    { ["marker"] = marker, ["number"] = 17, ["flag"] = true })] });
            await model.DrainHistoryAsync();
            var target = mixed ? "history-2200-1-tool-0" : "history-2200-0";
            AssertCompleteTypedResult(owner.BuildHtml(), target, "retained-0000", marker,
                "complete changed result &lt;tag&gt; &amp; &quot;quoted&quot;;");
            Assert.Equal(2200, await model.FindHistoryAsync("complete changed result", 0));
            await model.NavigateHistoryAsync(0);
            await model.NavigateHistoryAsync(history.Count - 1);
            AssertCompleteTypedResult(Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 2200).Model.BuildHtml(),
                target, "retained-0000", marker, "complete changed result &lt;tag&gt; &amp; &quot;quoted&quot;;");
            model.Dispose();
            await model.HistoryProjectionSettled;
            sink.Delivered.Clear();
            roots.Add(new AgentChatRunningItem { AssistantRunId = "retired" });
            Assert.Empty(sink.Delivered);
            return measured;
        }
        var smaller = await MeasureAsync(128);
        var larger = await MeasureAsync(256);
        Assert.InRange(larger.Work, smaller.Work, smaller.Work * 2.1);
        Assert.InRange(larger.Characters, smaller.Characters, smaller.Characters * 2.1);
        Assert.InRange(larger.Bytes, smaller.Bytes, smaller.Bytes * 2.1);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_StructuredResultQuotedMarker_MatchesSerializedSubstringAndOwner(bool mixed)
    {
        const string marker = "complete changed result <tag> & \"quoted\";";
        var history = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2200).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index};")] }));
        var contents = new List<AIContent> { new FunctionCallContent("quoted", "read") };
        if (mixed) contents.Insert(0, new TextContent("owner prose;"));
        history.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "historical", Contents = contents });
        history.Add(new() { Role = ChatRole.Tool, AssistantRunId = "historical", Contents =
            [new FunctionResultContent("quoted", new Dictionary<string, object?>
                { ["marker"] = marker, ["number"] = 17, ["flag"] = true })] });
        using var model = new ChatOutputHtmlModel(history, [], () => false, new PreparedSink());
        await model.HistoryLoaded;
        var target = mixed ? "history-2200-1-tool" : "history-2200-0";
        var owner = Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 2200).Model;
        AssertCompleteTypedResult(owner.BuildHtml(), target, "quoted", marker,
            "complete changed result &lt;tag&gt; &amp; &quot;quoted&quot;;");
        Assert.Equal(2200, await model.FindHistoryAsync("complete changed result", 0));
        Assert.Equal(2200, await model.FindHistoryAsync("PLETE CHANGED RES", 2201));
        Assert.Equal(2200, await model.FindHistoryAsync("complete changed result <tag> & \\\"quoted\\\";", 0));
        Assert.Equal(2200, await model.FindHistoryAsync("\\\"QUOTED\\\"", 2201));
        Assert.Equal(-1, await model.FindHistoryAsync(marker, 0));
        Assert.Equal(-1, await model.FindHistoryAsync("complete changed result <tag> & &quot;quoted&quot;;", 0));
        Assert.Equal(-1, await model.FindHistoryAsync("absent-quoted-contract-token", 0));
        await model.NavigateHistoryAsync(0);
        Assert.DoesNotContain(model.HistorySlots, slot => slot.Model.SourceIndex == 2200);
        Assert.Equal(2200, await model.FindHistoryAsync("\\\"quoted\\\"", history.Count + 20));
        AssertCompleteTypedResult(Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 2200).Model.BuildHtml(),
            target, "quoted", marker, "complete changed result &lt;tag&gt; &amp; &quot;quoted&quot;;");
        Assert.DoesNotContain(model.HistorySlots, slot => slot.Model.SourceIndex == 2201);
        model.Dispose();
        await model.HistoryProjectionSettled;
        output.WriteLine($"SEARCH structured mixed={mixed}: safe/escaped/case/substring/wrap positives map result2201 to owner2200; raw/entity/absent negatives; full typed payload and window replay settled.");
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_TextAndStringResultQuotedMarker_MatchesRawSubstring(bool stringResult)
    {
        const string marker = "complete changed result <tag> & \"quoted\";";
        var history = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2200).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index};")] }));
        history.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "historical", Contents =
            stringResult ? [new FunctionCallContent("quoted", "read")] : [new TextContent(marker)] });
        if (stringResult)
            history.Add(new() { Role = ChatRole.Tool, AssistantRunId = "historical",
                Contents = [new FunctionResultContent("quoted", marker)] });
        using var model = new ChatOutputHtmlModel(history, [], () => false, new PreparedSink());
        await model.HistoryLoaded;
        Assert.Equal(2200, await model.FindHistoryAsync(marker, 0));
        Assert.Equal(2200, await model.FindHistoryAsync("PLETE CHANGED RES", history.Count - 1));
        Assert.Equal(2200, await model.FindHistoryAsync("\"QUOTED\"", history.Count + 20));
        Assert.Equal(-1, await model.FindHistoryAsync("\\\"quoted\\\"", 0));
        Assert.Equal(-1, await model.FindHistoryAsync("&quot;quoted&quot;", 0));
        Assert.Equal(-1, await model.FindHistoryAsync("absent-quoted-contract-token", 0));
        await model.NavigateHistoryAsync(0);
        Assert.DoesNotContain(model.HistorySlots, slot => slot.Model.SourceIndex == 2200);
        Assert.Equal(2200, await model.FindHistoryAsync(marker, 0));
        var owner = Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 2200).Model;
        Assert.Contains("complete changed result &lt;tag&gt; &amp; &quot;quoted&quot;;", owner.BuildHtml());
        if (stringResult)
        {
            Assert.True(owner.HasResultForCall("quoted"));
            Assert.DoesNotContain(model.HistorySlots, slot => slot.Model.SourceIndex == 2201);
        }
        model.Dispose();
        await model.HistoryProjectionSettled;
        output.WriteLine($"SEARCH raw stringResult={stringResult}: full raw/case/substring/wrap positives, escaped/entity/absent negatives, exact logical owner and window replay settled.");
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_ResultReplacementAcrossDrainBoundaries_UpdatesSearchAndCompletePayload(bool mixed)
    {
        async Task<(int[] Order, string[] Html)> ProjectAsync(bool sameBatch)
        {
            const string oldMarker = "original-search-marker <tag> & \"quoted\";";
            const string newMarker = "replacement-search-marker <tag> & \"quoted\";";
            var history = new ObservableCollection<AgentChatHistoryItem>(
                Enumerable.Range(0, 2200).Select(index => new AgentChatHistoryItem
                { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index};")] }));
            var contents = new List<AIContent>
                { new FunctionCallContent("quoted", "read"), new FunctionCallContent("sibling", "write") };
            if (mixed) contents.Insert(0, new TextContent("owner prose;"));
            history.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "historical", Contents = contents });
            AgentChatHistoryItem Result(string marker) => new()
            {
                Role = ChatRole.Tool, AssistantRunId = "historical", Contents =
                    [new FunctionResultContent("quoted", new Dictionary<string, object?>
                        { ["marker"] = marker, ["number"] = 17, ["flag"] = true })],
            };
            history.Add(Result(oldMarker));
            var roots = new ObservableCollection<AgentChatRunningItem>();
            var sink = new PreparedSink();
            using var model = new ChatOutputHtmlModel(history, roots, () => false, sink);
            await model.HistoryLoaded;
            var target = mixed ? "history-2200-1-tool-0" : "history-2200-0";
            var sibling = mixed ? "history-2200-1-tool-1" : "history-2200-1";
            AssertCompleteTypedResult(model.HistorySlots.Last().Model.BuildHtml(), target, "quoted", oldMarker,
                "original-search-marker &lt;tag&gt; &amp; &quot;quoted&quot;;");
            Assert.Equal(2200, await model.FindHistoryAsync("original-search-marker", 0));
            var related = new AgentChatRunningItem { AssistantRunId = "historical" };
            if (sameBatch)
            {
                using (AgentChatProjectionBatch.Begin())
                {
                    history[2201] = Result(newMarker);
                    roots.Add(related);
                    roots.Remove(related);
                }
            }
            else
            {
                history[2201] = Result(newMarker);
                await model.DrainHistoryAsync();
                Assert.Equal(-1, await model.FindHistoryAsync("original-search-marker", 0));
                Assert.Equal(2200, await model.FindHistoryAsync("REPLACEMENT-SEARCH-MARKER", 2201));
                AssertCompleteTypedResult(model.HistorySlots.Last().Model.BuildHtml(), target, "quoted", newMarker,
                    "replacement-search-marker &lt;tag&gt; &amp; &quot;quoted&quot;;");
                roots.Add(related);
                await model.DrainHistoryAsync();
                Assert.DoesNotContain(model.HistorySlots, slot => slot.Model.SourceIndex == 2200);
                roots.Remove(related);
            }
            await model.DrainHistoryAsync();
            Assert.Equal(-1, await model.FindHistoryAsync("original-search-marker", 0));
            Assert.Equal(2200, await model.FindHistoryAsync("REPLACEMENT-SEARCH-MARKER", 2201));
            Assert.Equal(2200, await model.FindHistoryAsync("\\\"quoted\\\"", 2201));
            Assert.Equal(-1, await model.FindHistoryAsync(newMarker, 0));
            var owner = Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 2200).Model;
            var html = owner.BuildHtml();
            AssertCompleteTypedResult(html, target, "quoted", newMarker,
                "replacement-search-marker &lt;tag&gt; &amp; &quot;quoted&quot;;");
            Assert.DoesNotContain("original-search-marker", html);
            Assert.True(html.IndexOf($"id=\"{target}-call\"", StringComparison.Ordinal) <
                html.IndexOf($"id=\"{sibling}-call\"", StringComparison.Ordinal));
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "class=\"chat-tool-result\"")
                .Cast<System.Text.RegularExpressions.Match>());
            Assert.Equal(Enumerable.Range(2200, 1), model.HistorySlots.Select(slot => slot.Model.SourceIndex));
            await model.NavigateHistoryAsync(0);
            await model.NavigateHistoryAsync(2201);
            Assert.Equal(html, Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 2200).Model.BuildHtml());
            using var baseline = new ChatOutputHtmlModel(history, [], () => false, new PreparedSink());
            await baseline.HistoryLoaded;
            await baseline.NavigateHistoryAsync(2200);
            Assert.Equal(baseline.HistorySlots.Select(slot => slot.Model.BuildHtml()),
                model.HistorySlots.Select(slot => slot.Model.BuildHtml()));
            var final = (model.HistorySlots.Select(slot => slot.Model.SourceIndex).ToArray(),
                model.HistorySlots.Select(slot => slot.Model.BuildHtml()).ToArray());
            baseline.Dispose();
            await baseline.HistoryProjectionSettled;
            model.Dispose();
            await model.HistoryProjectionSettled;
            sink.Delivered.Clear();
            history[2201] = Result(oldMarker);
            roots.Add(related);
            Assert.Empty(sink.Delivered);
            output.WriteLine($"SEARCH replacement mixed={mixed}; sameBatch={sameBatch}: new dictionary/same CallId, old/new search, complete typed payload/order, related retirement/restoration, baseline/replay and generation settlement reached.");
            return final;
        }
        var separate = await ProjectAsync(false);
        var batched = await ProjectAsync(true);
        Assert.Equal(separate.Order, batched.Order);
        Assert.Equal(separate.Html, batched.Html);
    }

    private sealed class PreparedSink : IChatOutputHtmlSink
    {
        internal Func<Task>? PublicationGate;
        public Task EndBatchAsync() => this.PublicationGate?.Invoke() ?? Task.CompletedTask;
        internal readonly List<string> Delivered = [];
        internal long PreparedBytes;
        internal long DeliveredBytes;
        internal long PreparedCharacters;
        public Action PreparePatchToolContent(ChatOutputToolContentPatch patch)
        {
            var command = ChatOutputBrowserCommands.PatchToolContent(patch, "test-generation");
            Interlocked.Add(ref this.PreparedBytes, Encoding.UTF8.GetByteCount(command));
            Interlocked.Add(ref this.PreparedCharacters, patch.SummaryHtml.Length + patch.BodyHtml.Length + command.Length);
            return () =>
            {
                this.DeliveredBytes += Encoding.UTF8.GetByteCount(command);
                this.Delivered.Add(command);
            };
        }
        public Action PrepareUpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            var command = ChatOutputBrowserCommands.Update(path, location.ToString().ToLowerInvariant(), content, "test-generation");
            Interlocked.Add(ref this.PreparedBytes, Encoding.UTF8.GetByteCount(command));
            Interlocked.Add(ref this.PreparedCharacters, content.Length + command.Length);
            return () =>
            {
                this.DeliveredBytes += Encoding.UTF8.GetByteCount(command);
                this.Delivered.Add(command);
            };
        }
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => throw new InvalidOperationException("Virtual publications must use prepared serialization.");
        public void RemoveContent(string path) { }
        public Action PrepareRemoveContent(string path)
        {
            var command = ChatOutputBrowserCommands.Remove(path, "test-generation");
            Interlocked.Add(ref this.PreparedBytes, Encoding.UTF8.GetByteCount(command));
            Interlocked.Add(ref this.PreparedCharacters, command.Length);
            return () =>
            {
                this.DeliveredBytes += Encoding.UTF8.GetByteCount(command);
                this.Delivered.Add(command);
            };
        }
        public void ScrollToBottom() { }
        public Action PrepareMoveContent(ChatOutputContentMove move)
        {
            var command = ChatOutputBrowserCommands.MoveContent(move, "test-generation");
            Interlocked.Add(ref this.PreparedBytes, Encoding.UTF8.GetByteCount(command));
            Interlocked.Add(ref this.PreparedCharacters, command.Length);
            return () =>
            {
                this.DeliveredBytes += Encoding.UTF8.GetByteCount(command);
                this.Delivered.Add(command);
            };
        }
    }

    [AvaloniaFact]
    public async Task History_ReplacingShadowedResult_PreservesLatestOwnershipAndRestoresCorrectionAfterRemoval()
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run",
            Contents = [new FunctionCallContent("call", "read")] });
        AgentChatHistoryItem Result(string value) => new() { Role = ChatRole.Tool, AssistantRunId = "run",
            Contents = [new FunctionResultContent("call", value)] };
        source.Add(Result("earlier result;"));
        source.Add(Result("latest result;"));
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false, [],
            sink, null, null, null, Task.CompletedTask);
        source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
        await projection.Initialized;
        var owner = projection.VisibleSlots.Last().Model;
        var visits = projection.MetadataVisits;
        var dirty = projection.DirtyOwnerVisits;
        sink.Delivered.Clear();
        source[2001] = Result("corrected earlier result;");
        await projection.DrainAsync();
        using (var navigation = JsonDocument.Parse(Assert.Single(sink.Delivered)))
            Assert.Equal("history-navigation-state", navigation.RootElement.GetProperty("path").GetString());
        Assert.Equal(visits, projection.MetadataVisits);
        Assert.Equal(dirty, projection.DirtyOwnerVisits);
        Assert.Contains("latest result;", owner.BuildHtml());
        Assert.DoesNotContain("corrected earlier result;", owner.BuildHtml());
        Assert.Equal(2000, await projection.FindAsync("corrected earlier result;", 0));
        source.RemoveAt(2002);
        await projection.DrainAsync();
        Assert.Same(owner, projection.VisibleSlots.Last().Model);
        Assert.Contains("corrected earlier result;", owner.BuildHtml());
        Assert.DoesNotContain("latest result;", owner.BuildHtml());
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_PayloadReplace_UpdatesAddressedOwnerWithoutReclassifyingWindow(bool replaceResult)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run",
            Contents = [new FunctionCallContent("call", "read",
                new Dictionary<string, object?> { ["path"] = "original argument;" })] });
        source.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run",
            Contents = [new FunctionResultContent("call", "original result;")] });
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false, [],
            sink, null, null, null, Task.CompletedTask);
        source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
        await projection.Initialized;
        var models = projection.VisibleSlots.Select(slot => slot.Model).ToArray();
        var owner = models[^1];
        var visits = projection.MetadataVisits;
        var dirty = projection.DirtyOwnerVisits;
        var fragments = projection.FullFragmentCharacters;
        var unaffectedRenders = models[..^1].Sum(model => model.RenderPasses);
        sink.Delivered.Clear();
        source[replaceResult ? 2001 : 2000] = replaceResult
            ? source[2001] with { Contents = [new FunctionResultContent("call", "complete replacement result;")] }
            : source[2000] with { Contents = [new FunctionCallContent("call", "read",
                new Dictionary<string, object?> { ["path"] = "complete replacement argument;" })] };
        await projection.DrainAsync();
        Assert.Equal(models, projection.VisibleSlots.Select(slot => slot.Model));
        Assert.Equal(visits, projection.MetadataVisits);
        Assert.Equal(dirty + 1, projection.DirtyOwnerVisits);
        Assert.Equal(fragments, projection.FullFragmentCharacters);
        Assert.Equal(unaffectedRenders, models[..^1].Sum(model => model.RenderPasses));
        Assert.Contains(replaceResult ? "complete replacement result;" : "complete replacement argument;", owner.BuildHtml());
        Assert.DoesNotContain(replaceResult ? "original result;" : "original argument;", owner.BuildHtml());
        Assert.Contains(replaceResult ? "original argument;" : "original result;", owner.BuildHtml());
        var commands = sink.Delivered.Select(value => JsonDocument.Parse(value)).ToArray();
        try
        {
            var changed = Assert.Single(commands, command =>
                command.RootElement.GetProperty("path").GetString() != "history-navigation-state");
            Assert.Equal(owner.ElementId + (replaceResult ? "-0-result" : "-0"),
                changed.RootElement.GetProperty("path").GetString());
            Assert.Equal(replaceResult ? "patch-tool" : "update", changed.RootElement.GetProperty("type").GetString());
        }
        finally { foreach (var command in commands) command.Dispose(); }
    }

    [AvaloniaTheory]
    [InlineData(128, "run", false)]
    [InlineData(256, "run", false)]
    [InlineData(128, null, false)]
    [InlineData(256, null, false)]
    [InlineData(128, "run", true)]
    [InlineData(256, "run", true)]
    public async Task History_ResultDeltaThenVisibleAppend_KeepsRetainedBindingsAndContainer(
        int count, string? run, bool mixed)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
        var contents = Enumerable.Range(0, count).Select(index => (AIContent)new FunctionCallContent(
            $"call-{index}", "read", new Dictionary<string, object?> { ["path"] = $"file-{index}" })).ToList();
        if (mixed) contents.Insert(0, new TextContent("owner prose;"));
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run, Contents = contents });
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false, [],
            sink, null, null, null, Task.CompletedTask);
        source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
        await projection.Initialized;
        var owner = projection.VisibleSlots.Last().Model;
        var indexed = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        var toolRenders = owner.ToolBindingRenderCount;
        var fragments = projection.FullFragmentCharacters;
        var visits = projection.DirtyOwnerVisits;
        sink.Delivered.Clear();
        source.Add(new() { Role = ChatRole.Tool, AssistantRunId = run,
            Contents = [new FunctionResultContent("call-0", "complete first result;")] });
        await projection.DrainAsync();
        Assert.Equal(visits + 1, projection.DirtyOwnerVisits);
        Assert.Equal(fragments, projection.FullFragmentCharacters);
        sink.Delivered.Clear();
        var bytes = sink.PreparedBytes;
        var added = run is not null && !mixed
            ? new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = run,
                Contents = [new FunctionCallContent("new-call", "write",
                    new Dictionary<string, object?> { ["path"] = "new-file;" })] }
            : new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("new visible row;")] };
        source.Add(added);
        await projection.DrainAsync();
        Assert.Same(owner, Assert.Single(projection.VisibleSlots, slot => slot.Model.ElementId == owner.ElementId).Model);
        Assert.Equal(indexed, owner.ContentIndexVisits);
        Assert.Equal(renders, owner.RenderPasses);
        Assert.Equal(toolRenders, owner.ToolBindingRenderCount);
        Assert.Equal(visits + 1, projection.DirtyOwnerVisits);
        Assert.InRange(projection.FullFragmentCharacters - fragments, 1, 20000);
        Assert.InRange(sink.PreparedBytes - bytes, 1, 30000);
        var commands = sink.Delivered.Select(value => JsonDocument.Parse(value)).ToArray();
        try
        {
            Assert.DoesNotContain(commands, command =>
                command.RootElement.GetProperty("path").GetString() == ChatOutputHtmlRenderer.HistoryContainerId &&
                (!command.RootElement.TryGetProperty("location", out var location) || location.GetString() != "append"));
            var eviction = Assert.Single(commands, command => command.RootElement.GetProperty("type").GetString() == "remove");
            Assert.Equal("virtual-history-1801", eviction.RootElement.GetProperty("path").GetString());
            Assert.DoesNotContain(commands, command => command.RootElement.TryGetProperty("content", out var html) &&
                (html.GetString()!.Contains("file-0", StringComparison.Ordinal) ||
                 html.GetString()!.Contains("complete first result;", StringComparison.Ordinal)));
            Assert.Single(commands, command => command.RootElement.TryGetProperty("content", out var html) &&
                html.GetString()!.Contains(run is not null && !mixed ? "new-file;" : "new visible row;", StringComparison.Ordinal));
        }
        finally { foreach (var command in commands) command.Dispose(); }
        Assert.Equal(2000, await projection.FindAsync("complete first result;", 0));
        Assert.Contains("complete first result;", owner.BuildHtml());
        await projection.NavigateAsync(0);
        sink.Delivered.Clear();
        await projection.NavigateAsync(source.Count - 1);
        Assert.Contains(sink.Delivered, command => command.Contains("complete first result;", StringComparison.Ordinal));
    }

    [AvaloniaTheory]
    [InlineData(128, "run", false)]
    [InlineData(256, "run", false)]
    [InlineData(128, null, false)]
    [InlineData(256, null, false)]
    [InlineData(128, "run", true)]
    [InlineData(256, "run", true)]
    public async Task History_SequentialSingleResults_FormatsAndTransmitsOnlyChangedResult(
        int count, string? run, bool mixed)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
        var contents = Enumerable.Range(0, count).Select(index => (AIContent)new FunctionCallContent(
            $"call-{index:D4}", "read", new Dictionary<string, object?> { ["path"] = $"file-{index:D4}" })).ToList();
        if (mixed) contents.Insert(0, new TextContent("complete owner prose"));
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run, Contents = contents });
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false, [],
            sink, null, null, null, Task.CompletedTask);
        source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
        await projection.Initialized;
        var owner = projection.VisibleSlots.Last().Model;
        string Target(int index) => run is not null && !mixed
            ? ChatOutputHtmlRenderer.ContentId(owner.ElementId, index)
            : ChatOutputHtmlRenderer.ContentId(owner.ElementId, mixed ? 1 : 0) +
                (mixed ? "-tool" : "") + $"-{index}";
        static string Payloads(IEnumerable<string> commands) => string.Concat(commands.Select(command =>
        {
            using var document = JsonDocument.Parse(command);
            return document.RootElement.TryGetProperty("content", out var html) ? html.GetString() : "";
        }));
        var initial = Payloads(sink.Delivered);
        for (var index = 0; index < count; index++)
        {
            Assert.Contains($"file-{index:D4}", initial);
            Assert.Contains($"id=\"{Target(index)}-call\"", initial);
        }
        if (mixed) Assert.Contains("complete owner prose", initial);
        var indexed = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        var toolRenders = owner.ToolBindingRenderCount;
        var fragments = projection.FullFragmentCharacters;
        var preparedBytes = sink.PreparedBytes;
        var deliveredBytes = sink.DeliveredBytes;
        Assert.InRange(indexed, count, 3L * (count + 1));
        Assert.InRange(toolRenders, 1, count + 1);
        Assert.InRange(preparedBytes, 1, 1_000_000L + count * 6000L);
        sink.Delivered.Clear();
        for (var index = 0; index < count; index++)
        {
            source.Add(new() { Role = ChatRole.Tool, AssistantRunId = run,
                Contents = [new FunctionResultContent($"call-{index:D4}", $"result-{index:D4};")] });
            await projection.CapacityAvailable();
            await projection.DrainAsync();
            var commands = sink.Delivered.Select(value => JsonDocument.Parse(value)).ToArray();
            try
            {
                var result = Assert.Single(commands, document =>
                    document.RootElement.GetProperty("path").GetString() != "history-navigation-state");
                Assert.Equal("after", result.RootElement.GetProperty("location").GetString());
                var path = result.RootElement.GetProperty("path").GetString()!;
                Assert.Equal(Target(index) + "-call", path);
                var html = result.RootElement.GetProperty("content").GetString()!;
                Assert.Contains($"id=\"{path[..^5]}-result\"", html);
                Assert.Contains($"result-{index:D4};", html);
                Assert.DoesNotContain("file-", html);
                Assert.DoesNotContain("chat-tool-call", html);
                Assert.Equal(ChatOutputHtmlRenderer.RenderToolResult(
                    path[..^5], new FunctionResultContent($"call-{index:D4}", $"result-{index:D4};")), html);
            }
            finally { foreach (var command in commands) command.Dispose(); }
            Assert.True(owner.HasResultForCall($"call-{index:D4}"));
            sink.Delivered.Clear();
        }
        var prepared = sink.PreparedBytes - preparedBytes;
        var delivered = sink.DeliveredBytes - deliveredBytes;
        Assert.Equal(0, owner.ContentIndexVisits - indexed);
        Assert.Equal(0, owner.RenderPasses - renders);
        Assert.Equal(0, owner.ToolBindingRenderCount - toolRenders);
        Assert.Equal(count, owner.SupplementalResultRenderCount);
        Assert.Equal(0, projection.FullFragmentCharacters - fragments);
        Assert.Equal(prepared, delivered);
        Assert.InRange(delivered, count * 500L, count * 6000L);
        Assert.Equal(2001 + count, projection.MetadataVisits);
        output.WriteLine($"SEQUENTIAL n={count}; run={run ?? "null"}; mixed={mixed}; initialIndex={indexed}; " +
            $"indexDelta={owner.ContentIndexVisits - indexed}; renderDelta={owner.RenderPasses - renders}; " +
            $"resultRenders={owner.SupplementalResultRenderCount}; fullFragmentDelta={projection.FullFragmentCharacters - fragments}; " +
            $"initialFullFragmentCharacters={fragments}; initialPreparedUtf8Bytes={preparedBytes}; " +
            $"preparedUtf8Bytes={prepared}; deliveredUtf8Bytes={delivered}");

        // A later update patches the existing details owner instead of replacing or duplicating it.
        source.Add(new() { Role = ChatRole.Tool, AssistantRunId = run,
            Contents = [new FunctionResultContent("call-0000", "updated-result;")] });
        await projection.DrainAsync();
        using (var update = JsonDocument.Parse(sink.Delivered.First()))
        {
            Assert.Equal("patch-tool", update.RootElement.GetProperty("type").GetString());
            Assert.Equal(Target(0) + "-result", update.RootElement.GetProperty("path").GetString());
            Assert.Equal(Target(0) + "-result", update.RootElement.GetProperty("occurrence").GetString());
            Assert.Equal("1", update.RootElement.GetProperty("revision").GetString());
            Assert.Contains("updated-result;", update.RootElement.GetProperty("body").GetString());
            Assert.Contains("updated-result;", update.RootElement.GetProperty("inspector").GetString());
        }
        sink.Delivered.Clear();
        await projection.NavigateAsync(0);
        await projection.NavigateAsync(source.Count - 1);
        var replay = Payloads(sink.Delivered);
        Assert.Contains("updated-result;", replay);
        for (var index = 1; index < count; index++)
        {
            Assert.Contains($"result-{index:D4};", replay);
            Assert.Contains(ChatOutputHtmlRenderer.RenderToolResult(Target(index),
                new FunctionResultContent($"call-{index:D4}", $"result-{index:D4};")), replay);
        }
        for (var index = 0; index < count; index++)
            Assert.Contains($"file-{index:D4}", replay);
        var replayOwner = projection.VisibleSlots.Last().Model;
        Assert.Contains(run is not null && !mixed ? replayOwner.BuildGroupedMemberHtml() : replayOwner.BuildHtml(), replay);
        Assert.Equal(2000, await projection.FindAsync($"result-{count - 1:D4};", 0));
        source.RemoveAt(source.Count - 1);
        await projection.DrainAsync();
        Assert.Contains("result-0000;", projection.VisibleSlots.Last().Model.BuildHtml());
        Assert.DoesNotContain("updated-result;", projection.VisibleSlots.Last().Model.BuildHtml());
    }

    [AvaloniaTheory]
    [InlineData(128, "run", false)]
    [InlineData(256, "run", false)]
    [InlineData(128, null, false)]
    [InlineData(256, null, false)]
    [InlineData(128, "run", true)]
    [InlineData(256, "run", true)]
    public async Task History_SeparatelyDrainedInvisibleAppends_PreparesOnlyNavigationAndChangedBindings(
        int count,
        string? run,
        bool mixed)
    {
        const int calls = 512;
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
        var contents = Enumerable.Range(0, calls).Select(index => (AIContent)new FunctionCallContent(
            $"call-{index:D4}", "read", new Dictionary<string, object?> { ["path"] = $"file-{index:D4}" })).ToList();
        if (mixed) contents.Insert(0, new TextContent("complete owner prose;"));
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run, Contents = contents });
        var current = true;
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => current, false, [],
            sink, null, null, null, Task.CompletedTask);
        source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
        await projection.Initialized;
        var models = projection.VisibleSlots.Select(slot => slot.Model).ToArray();
        var owner = models.Last();
        var originalHtml = models.Select(model => model.BuildHtml()).ToArray();
        var previousCall = -1;
        for (var index = 0; index < calls; index++)
        {
            var position = originalHtml[^1].IndexOf($"file-{index:D4}", StringComparison.Ordinal);
            Assert.True(position > previousCall);
            previousCall = position;
        }
        var indexed = models.Sum(model => model.ContentIndexVisits);
        var renders = models.Sum(model => model.RenderPasses);
        var toolRenders = models.Sum(model => model.ToolBindingRenderCount);
        var fragments = projection.FullFragmentCharacters;
        var preparedBytes = sink.PreparedBytes;
        var deliveredBytes = sink.DeliveredBytes;
        Assert.InRange(fragments, 100_000, 4_000_000);
        Assert.InRange(indexed, calls, calls * 3L + 1000);
        Assert.InRange(preparedBytes, fragments, fragments * 8L);
        sink.Delivered.Clear();
        for (var index = 0; index < count; index++)
        {
            source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run,
                Contents = [new TextReasoningContent($"hidden-{index:D4};")] });
            await projection.CapacityAvailable();
            await projection.DrainAsync();
            using var command = JsonDocument.Parse(Assert.Single(sink.Delivered));
            Assert.Equal("history-navigation-state", command.RootElement.GetProperty("path").GetString());
            Assert.Equal("replace", command.RootElement.GetProperty("location").GetString());
            Assert.Equal(
                $"<span id=\"history-navigation-state\" data-history-generation=\"test-generation\" data-history-count=\"{source.Count}\" data-history-baseline=\"1\" data-history-start=\"1801\" data-history-end=\"{source.Count}\" "
                + "data-history-visible-count=\"2001\" data-history-visible-start=\"1801\" data-history-visible-end=\"2001\" data-history-viewport-request=\"0\" "
                + $"data-history-catalogue=\"{projection.ViewportCatalogue}\" data-history-viewport-rejected=\"0\" "
                + "data-history-ordinal-origin=\"2001\" data-history-loaded-start=\"0\" "
                + $"data-history-older=\"1601\" data-history-newer=\"{source.Count - 1}\">"
                + $"Messages 1802-{source.Count} of {source.Count}</span>",
                command.RootElement.GetProperty("content").GetString());
            Assert.Equal(source.Count, projection.Count);
            Assert.Equal(source.Count, projection.MetadataVisits);
            Assert.Equal(models, projection.VisibleSlots.Select(slot => slot.Model));
            sink.Delivered.Clear();
        }
        var prepared = sink.PreparedBytes - preparedBytes;
        var delivered = sink.DeliveredBytes - deliveredBytes;
        Assert.Equal(0, projection.FullFragmentCharacters - fragments);
        Assert.Equal(0, models.Sum(model => model.ContentIndexVisits) - indexed);
        Assert.Equal(0, models.Sum(model => model.RenderPasses) - renders);
        Assert.Equal(0, models.Sum(model => model.ToolBindingRenderCount) - toolRenders);
        Assert.All(models, model => Assert.Equal(0, model.SupplementalResultRenderCount));
        Assert.Equal(prepared, delivered);
        Assert.InRange(prepared, count * 300L, count * 1200L);
        var totalWork = projection.MetadataVisits + models.Sum(model =>
            model.ContentIndexVisits + model.RenderPasses + model.ToolBindingRenderCount + model.SupplementalResultRenderCount);
        Assert.InRange(totalWork, 2001 + count + calls, 2001 + count + calls * 6L + 2000);
        Assert.InRange(sink.PreparedBytes, preparedBytes + count * 300L, preparedBytes + count * 1200L);
        Assert.Equal(originalHtml, models.Select(model => model.BuildHtml()));
        output.WriteLine($"INVISIBLE n={count}; calls={calls}; run={run ?? "null"}; mixed={mixed}; " +
            $"initialFullFragmentCharacters={fragments}; initialIndex={indexed}; initialRenders={renders}; " +
            $"initialToolRenders={toolRenders}; initialPreparedUtf8Bytes={preparedBytes}; " +
            $"fullFragmentDelta={projection.FullFragmentCharacters - fragments}; indexDelta={models.Sum(model => model.ContentIndexVisits) - indexed}; " +
            $"renderDelta={models.Sum(model => model.RenderPasses) - renders}; toolRenderDelta={models.Sum(model => model.ToolBindingRenderCount) - toolRenders}; " +
            $"metadataDelta={projection.MetadataVisits - 2001}; totalWork={totalWork}; " +
            $"preparedUtf8Bytes={prepared}; deliveredUtf8Bytes={delivered}; totalPreparedUtf8Bytes={sink.PreparedBytes}; totalDeliveredUtf8Bytes={sink.DeliveredBytes}");

        // An invisible result is not a no-op: its offscreen row updates a retained owner.
        var result = new FunctionResultContent("call-0000", "complete offscreen result;\nsecond line;");
        source.Add(new() { Role = ChatRole.Tool, AssistantRunId = run, Contents = [result] });
        await projection.DrainAsync();
        var target = ChatOutputHtmlRenderer.ContentId(owner.ElementId, mixed ? 1 : 0)
            + (run is not null && !mixed ? "" : mixed ? "-tool-0" : "-0");
        var expectedResult = ChatOutputHtmlRenderer.RenderToolResult(target, result);
        using (var command = JsonDocument.Parse(sink.Delivered.First()))
        {
            Assert.Equal(target + "-call", command.RootElement.GetProperty("path").GetString());
            Assert.Equal("after", command.RootElement.GetProperty("location").GetString());
            Assert.Equal(expectedResult, command.RootElement.GetProperty("content").GetString());
        }
        Assert.Equal(1, owner.SupplementalResultRenderCount);
        sink.Delivered.Clear();
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run,
            Contents = [new TextReasoningContent("hidden-after-result;")] });
        await projection.DrainAsync();
        using (var command = JsonDocument.Parse(Assert.Single(sink.Delivered)))
            Assert.Equal("history-navigation-state", command.RootElement.GetProperty("path").GetString());
        Assert.Equal(fragments, projection.FullFragmentCharacters);
        Assert.Equal(indexed, models.Sum(model => model.ContentIndexVisits));
        Assert.Equal(renders, models.Sum(model => model.RenderPasses));
        Assert.Equal(toolRenders, models.Sum(model => model.ToolBindingRenderCount));
        Assert.Contains(expectedResult, owner.BuildHtml());

        static string Payloads(IEnumerable<string> commands) => string.Concat(commands.Select(command =>
        {
            using var document = JsonDocument.Parse(command);
            return document.RootElement.TryGetProperty("content", out var html) ? html.GetString() : "";
        }));
        sink.Delivered.Clear();
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run,
            Contents = [new TextContent("complete visible tail;\nlast line;")] });
        await projection.DrainAsync();
        Assert.True(projection.FullFragmentCharacters > fragments);
        Assert.DoesNotContain(expectedResult, Payloads(sink.Delivered));
        Assert.Contains(expectedResult, owner.BuildHtml());
        Assert.Contains("complete visible tail;", Payloads(sink.Delivered));
        Assert.Equal(Enumerable.Range(1802, 199).Append(source.Count - 1),
            projection.VisibleSlots.Select(slot => slot.Model.SourceIndex));
        Assert.Equal(2000, await projection.FindAsync("complete offscreen result;", 0));
        Assert.Equal(2001, await projection.FindAsync("hidden-0000;", 0));
        await projection.NavigateAsync(2000);
        projection.Refresh(true, []);
        await projection.DrainAsync();
        using var baseline = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, true, [],
            new PreparedSink(), null, null, null, Task.CompletedTask);
        await baseline.Initialized;
        await baseline.NavigateAsync(2000);
        Assert.Equal(baseline.VisibleSlots.Select(slot => slot.Model.SourceIndex),
            projection.VisibleSlots.Select(slot => slot.Model.SourceIndex));
        Assert.Equal(baseline.VisibleSlots.Select(slot => slot.Model.BuildHtml()),
            projection.VisibleSlots.Select(slot => slot.Model.BuildHtml()));
        Assert.Contains(projection.VisibleSlots, slot => slot.Model.BuildHtml().Contains("hidden-0000;", StringComparison.Ordinal));
        projection.Refresh(false, []);
        await projection.DrainAsync();
        await projection.NavigateAsync(0);
        sink.Delivered.Clear();
        await projection.NavigateAsync(source.Count - 1);
        Assert.Contains(expectedResult, Payloads(sink.Delivered));
        Assert.Contains("complete visible tail;", Payloads(sink.Delivered));
        sink.Delivered.Clear();
        current = false;
        source.Add(new() { Role = ChatRole.User, Contents = [new TextContent("retired generation;")] });
        await projection.DrainAsync();
        Assert.Empty(sink.Delivered);
        projection.Dispose();
        await projection.Settled;
        Assert.Empty(projection.VisibleSlots);
        baseline.Dispose();
        await baseline.Settled;
        output.WriteLine($"INVISIBLE CONTROLS n={count}; run={run ?? "null"}; mixed={mixed}; " +
            "exact result binding, dirty-fragment no-op, visible tail/order, search/selection, reasoning baseline, replay and retirement/disposal reached.");
    }

    private sealed class Sink : IChatOutputHtmlSink
    {
        internal readonly List<string> Html = [];
        internal readonly List<(string Path, ChatOutputUpdateLocation Location, string Html)> Updates = [];
        internal string History = "";
        internal readonly List<ChatOutputToolContentPatch> Patches = [];
        public void PatchToolContent(ChatOutputToolContentPatch patch) => this.Patches.Add(patch);
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            this.Html.Add(content);
            this.Updates.Add((path, location, content));
            if (path == ChatOutputHtmlRenderer.HistoryContainerId || path.StartsWith("virtual-", StringComparison.Ordinal) ||
                path.StartsWith("tool-group-", StringComparison.Ordinal) && path.EndsWith("-body", StringComparison.Ordinal))
                this.History = content;
        }
        public void RemoveContent(string path) { }
        public void ScrollToBottom() { }
    }

    [AvaloniaTheory]
    [InlineData(null, false, false)]
    [InlineData("completed", false, false)]
    [InlineData("completed", false, true)]
    [InlineData("completed", true, true)]
    public async Task History_NarrationVisibility_RetiresAllEarlierOwnersAndMatchesCompleteBaseline(
        string? run,
        bool mixed,
        bool earlierResult)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
        var contents = new List<AIContent> { new FunctionCallContent("first", "read") };
        var inline = new FunctionResultContent("inline", "complete-inline-winner;");
        if (mixed)
        {
            contents.Insert(0, new TextContent("complete owner narration;"));
            contents.Add(new FunctionCallContent("inline", "write"));
            contents.Add(inline);
        }
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run, Contents = contents });
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run,
            Contents = [new FunctionCallContent("second", "read")] });
        AgentChatHistoryItem Envelope(params FunctionResultContent[] results) => new()
            { Role = ChatRole.Tool, AssistantRunId = run, Contents = results };
        var prior = new FunctionResultContent("first", "complete-prior-result;");
        if (earlierResult) source.Add(Envelope(prior));
        var narrationIndex = source.Count;
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "active",
            Contents = [new TextContent("complete promoted narration;")] });
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(
            VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false, ["active"],
            sink, null, null, null, Task.CompletedTask);
        source.CollectionChanged += (_, change) => projection.CaptureChange(change, source);
        await projection.Initialized;
        var firstId = Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 2000).Model.ElementId;
        var secondId = Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 2001).Model.ElementId;
        var firstTarget = ChatOutputHtmlRenderer.ContentId(firstId, mixed ? 1 : 0) + (mixed ? "-tool-0" : "");
        var secondTarget = ChatOutputHtmlRenderer.ContentId(secondId, 0);
        var first = new FunctionResultContent("first", "complete-first-result;\nsecond line;");
        var second = new FunctionResultContent("second", "complete-second-result;\nlast line;");
        var losingInline = new FunctionResultContent("inline", "complete-supplemental-loser;");
        var firstResultIndex = source.Count;
        source.Add(Envelope(first));
        await projection.DrainAsync();
        Assert.Contains(ChatOutputHtmlRenderer.RenderToolResult(firstTarget, first),
            Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 2000).Model.BuildHtml());
        var secondResultIndex = source.Count;
        source.Add(mixed ? Envelope(second, losingInline) : Envelope(second));
        await projection.DrainAsync();

        async Task AssertStateAsync(bool narrationVisible, bool secondPresent = true)
        {
            var firstOwner = Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 2000).Model;
            var secondOwner = Assert.Single(projection.VisibleSlots, slot => slot.Model.SourceIndex == 2001).Model;
            Assert.Equal(firstId, firstOwner.ElementId);
            Assert.Equal(secondId, secondOwner.ElementId);
            Assert.Equal(!narrationVisible || earlierResult, firstOwner.HasResultForCall("first"));
            Assert.Equal(!narrationVisible && secondPresent, secondOwner.HasResultForCall("second"));
            var firstHtml = firstOwner.BuildHtml();
            var secondHtml = secondOwner.BuildHtml();
            if (!narrationVisible)
                Assert.Contains(ChatOutputHtmlRenderer.RenderToolResult(firstTarget, first), firstHtml);
            else
            {
                Assert.DoesNotContain("complete-first-result;", firstHtml);
                Assert.DoesNotContain("complete-updated-result;", firstHtml);
                if (earlierResult)
                    Assert.Contains(ChatOutputHtmlRenderer.RenderToolResult(firstTarget, prior), firstHtml);
                else Assert.DoesNotContain("chat-tool-result", firstHtml);
            }
            if (!narrationVisible && secondPresent)
                Assert.Contains(ChatOutputHtmlRenderer.RenderToolResult(secondTarget, second), secondHtml);
            else Assert.DoesNotContain("chat-tool-result", secondHtml);
            if (mixed)
            {
                Assert.Contains("complete owner narration;", firstHtml);
                Assert.Contains(ChatOutputHtmlRenderer.RenderToolResult(
                    ChatOutputHtmlRenderer.ContentId(firstId, 1) + "-tool-1", inline), firstHtml);
                Assert.DoesNotContain("complete-supplemental-loser;", firstHtml);
            }
            var actualTail = projection.VisibleSlots.Where(slot => slot.Model.SourceIndex >= 2000).ToArray();
            var expectedPositions = new List<int> { 2000, 2001 };
            if (narrationVisible)
            {
                expectedPositions.AddRange([narrationIndex, firstResultIndex]);
                if (secondPresent) expectedPositions.Add(secondResultIndex);
            }
            Assert.Equal(expectedPositions, actualTail.Select(slot => slot.Model.SourceIndex));
            if (narrationVisible)
            {
                Assert.Equal("complete promoted narration;",
                    Assert.IsType<TextContent>(actualTail[2].Model.Source.Contents[0]).Text);
                var standalone = actualTail[3].Model;
                Assert.Contains(Assert.IsType<string>(ChatOutputHtmlRenderer.RenderContent(
                    ChatOutputHtmlRenderer.ContentId(standalone.ElementId, 0), first, false, false, false)),
                    standalone.BuildHtml());
                if (secondPresent)
                {
                    var results = actualTail[4].Model;
                    Assert.Equal(mixed ? new[] { "second", "inline" } : ["second"],
                        results.Source.Contents.Cast<FunctionResultContent>().Select(result => result.CallId));
                    for (var index = 0; index < results.Source.Contents.Count; index++)
                        Assert.Contains(Assert.IsType<string>(ChatOutputHtmlRenderer.RenderContent(
                            ChatOutputHtmlRenderer.ContentId(results.ElementId, index),
                            index == 0 ? second : losingInline, false, false, false)), results.BuildHtml());
                }
            }
            using var baseline = new VirtualChatHistoryProjection(
                VirtualChatHistoryProjection.Capture(source), "test-generation", () => true, false,
                narrationVisible ? [] : ["active"], new PreparedSink(), null, null, null, Task.CompletedTask);
            await baseline.Initialized;
            await baseline.NavigateAsync(projection.VisibleSlots[0].Model.SourceIndex);
            Assert.Equal(baseline.VisibleSlots.Select(slot => slot.Model.SourceIndex),
                projection.VisibleSlots.Select(slot => slot.Model.SourceIndex));
            Assert.Equal(baseline.VisibleSlots.Select(slot => slot.Model.BuildHtml()),
                projection.VisibleSlots.Select(slot => slot.Model.BuildHtml()));
            baseline.Dispose();
            await baseline.Settled;
        }

        await AssertStateAsync(false);
        sink.Delivered.Clear();
        projection.Refresh(false, []);
        await projection.DrainAsync();
        await AssertStateAsync(true);
        Assert.Contains(sink.Delivered, command => command.Contains("complete promoted narration;", StringComparison.Ordinal));
        Assert.Equal(firstResultIndex, await projection.FindAsync("complete-first-result;", 0));
        await projection.NavigateAsync(source.Count - 1);
        projection.Refresh(false, ["active"]);
        await projection.DrainAsync();
        await AssertStateAsync(false);
        Assert.Equal(2000, await projection.FindAsync("complete-first-result;", 0));
        projection.Refresh(false, []);
        await projection.DrainAsync();
        await AssertStateAsync(true);
        first = new FunctionResultContent("first", "complete-updated-result;\nreplacement line;");
        source[firstResultIndex] = Envelope(first);
        await projection.DrainAsync();
        await AssertStateAsync(true);
        source.RemoveAt(secondResultIndex);
        await projection.DrainAsync();
        await AssertStateAsync(true, secondPresent: false);
        await projection.NavigateAsync(0);
        await projection.NavigateAsync(source.Count - 1);
        await AssertStateAsync(true, secondPresent: false);
        projection.Dispose();
        await projection.Settled;
        Assert.Empty(projection.VisibleSlots);
        output.WriteLine($"NARRATION run={run ?? "null"}; mixed={mixed}; earlierResult={earlierResult}; " +
            "reached complete ordered baseline equality, both owner retirements, prior/inline precedence, " +
            "reverse suppression, standalone replacement/removal, stable IDs, find/navigation and disposal.");
    }

    [AvaloniaFact]
    public async Task History_ResultRange_PreservesInlinePrecedenceTerminalBarrierAndRetiredGeneration()
    {
        var source = Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }).ToList();
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run", Contents =
        [
            new FunctionCallContent("inline", "read"), new FunctionResultContent("inline", "inline-wins;"),
            new FunctionCallContent("second", "read"), new FunctionCallContent("third", "write"),
        ] });
        var current = true;
        var sink = new PreparedSink();
        using var projection = new VirtualChatHistoryProjection(VirtualChatHistoryProjection.Capture(source),
            "test-generation", () => current, false, [], sink, null, null, null, Task.CompletedTask);
        await projection.Initialized;
        var owner = projection.VisibleSlots.Last().Model;
        sink.Delivered.Clear();
        AgentChatHistoryItem[] range =
        [
            new() { Role = ChatRole.Tool, AssistantRunId = "run",
                Contents = [new FunctionResultContent("third", "third-result;")] },
            new() { Role = ChatRole.Tool, AssistantRunId = "run",
                Contents = [new FunctionResultContent("inline", "supplemental-loses;"),
                    new FunctionResultContent("second", "second-result;")] },
        ];
        var start = source.Count;
        source.AddRange(range);
        projection.CaptureChange(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, range, start), source);
        await projection.DrainAsync();
        var delivered = string.Concat(sink.Delivered);
        Assert.Contains("second-result;", delivered);
        Assert.Contains("third-result;", delivered);
        Assert.DoesNotContain("supplemental-loses;", delivered);
        Assert.Equal(2, owner.SupplementalResultRenderCount);
        var html = owner.BuildHtml();
        Assert.Contains("inline-wins;", html);
        Assert.DoesNotContain("supplemental-loses;", html);
        Assert.True(html.IndexOf("second-result;", StringComparison.Ordinal) < html.IndexOf("third-result;", StringComparison.Ordinal));
        Assert.Equal(2000, await projection.FindAsync("third-result;", 0));
        var terminal = new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = "run",
            Contents = [new TextContent("terminal;")] };
        source.Add(terminal);
        projection.CaptureChange(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, terminal, source.Count - 1), source);
        await projection.DrainAsync();
        var afterTerminal = new AgentChatHistoryItem { Role = ChatRole.Tool, AssistantRunId = "run",
            Contents = [new FunctionResultContent("second", "after-terminal;")] };
        source.Add(afterTerminal);
        projection.CaptureChange(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, afterTerminal, source.Count - 1), source);
        await projection.DrainAsync();
        Assert.Contains(projection.VisibleSlots, slot => slot.Model.Source.Role == ChatRole.Tool &&
            slot.Model.BuildHtml().Contains("after-terminal;", StringComparison.Ordinal));
        sink.Delivered.Clear();
        current = false;
        projection.Refresh(false, [], force: true);
        await projection.DrainAsync();
        Assert.Empty(sink.Delivered);
        projection.Dispose();
        await projection.Settled;
        Assert.Empty(projection.VisibleSlots);
    }

        [AvaloniaTheory]
        [InlineData(3000)]
        [InlineData(6000)]
        public async Task History_LongToolRun_KeepsAllOwnershipWithLinearClassificationAndBoundedProjection(int calls)
        {
            var source = new ObservableCollection<AgentChatHistoryItem>();
            for (var index = 0; index < calls; index++)
            {
                source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run",
                    Contents = [new FunctionCallContent($"call-{index}", $"tool-{index % 40}")] });
                source.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run",
                    Contents = [new FunctionResultContent($"call-{index}", $"result-{index};")] });
            }
            var sink = new Sink();
            using var model = new ChatOutputHtmlModel(source, [], () => false, sink);
            await model.HistoryLoaded;
            Assert.Equal(calls * 2, model.LogicalHistoryCount);
            Assert.Equal(calls * 2, model.HistoryMetadataVisits);
            Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
            Assert.Contains($"{calls} calls", sink.History);
            Assert.Contains("+8 more", sink.History);
            Assert.Contains($"result-{calls - 1};", sink.History);
            sink.Updates.Clear();
            Assert.Equal(0, await model.FindHistoryAsync("result-0;", 0));
            var firstMember = model.HistorySlots[0].Model;
            var firstUpdate = Assert.Single(sink.Updates, update =>
                update.Html.Contains("result-0;", StringComparison.Ordinal));
            Assert.Equal(ChatOutputUpdateLocation.Before, firstUpdate.Location);
            Assert.Equal(model.HistorySlots[1].Model.ElementId, firstUpdate.Path);
            Assert.Contains(firstMember.BuildGroupedMemberHtml(), firstUpdate.Html);
            Assert.DoesNotContain(sink.Updates, update => update.Path == ChatOutputHtmlRenderer.HistoryContainerId);
            Assert.Equal(0, model.HistorySlots[0].Model.SourceIndex);
            var visits = model.HistoryMetadataVisits;
            source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run",
                Contents = [new FunctionCallContent("tail", "read")] });
            source.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run",
                Contents = [new FunctionResultContent("tail", "tail-result")] });
            await model.DrainHistoryAsync();
            Assert.Equal(visits + 2, model.HistoryMetadataVisits);
            sink.Updates.Clear();
            await model.NavigateHistoryAsync(calls * 2);
            var tailMember = Assert.Single(model.HistorySlots).Model;
            var tailUpdate = Assert.Single(sink.Updates, update =>
                update.Html.Contains("tail-result", StringComparison.Ordinal));
            Assert.Equal(ChatOutputUpdateLocation.Append, tailUpdate.Location);
            Assert.Equal("tool-group-0-body", tailUpdate.Path);
            Assert.Contains(tailMember.BuildGroupedMemberHtml(), tailUpdate.Html);
            Assert.DoesNotContain(sink.Updates, update => update.Path == ChatOutputHtmlRenderer.HistoryContainerId);
        }

        [AvaloniaFact]
        public async Task History_ActiveRunPromotionAndReasoningRefresh_ReconcilesOnlyOwnedTail()
        {
            var source = new ObservableCollection<AgentChatHistoryItem>(
                Enumerable.Range(0, 3000).Select(index => new AgentChatHistoryItem
                { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
            var running = new ObservableCollection<AgentChatRunningItem>();
            var active = new AgentChatRunningItem { AssistantRunId = "active" };
            running.Add(active);
            var reasoning = false;
            var sink = new Sink();
            using var model = new ChatOutputHtmlModel(source, running, () => reasoning, sink);
            await model.HistoryLoaded;
            source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "active",
                Contents = [new FunctionCallContent("call", "read")] });
            source.Add(new() { Role = ChatRole.Tool, AssistantRunId = "active",
                Contents = [new FunctionResultContent("call", "owned-result")] });
            source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "active",
                Contents = [new TextReasoningContent("private-reasoning")] });
            await model.DrainHistoryAsync();
            Assert.DoesNotContain("owned-result", sink.History);
            var visits = model.HistoryMetadataVisits;
            running.Remove(active);
            await model.DrainHistoryAsync();
            Assert.Equal(visits + 3, model.HistoryMetadataVisits);
            Assert.Contains("owned-result", sink.History);
            Assert.DoesNotContain("private-reasoning", sink.History);
            reasoning = true;
            model.Refresh();
            await model.DrainHistoryAsync();
            Assert.Contains("private-reasoning", sink.History);
        }
    [Fact]
    public void Capture_KnownMutableToolPayloads_AreDeeplyOwnedWithoutChangingPrimitiveTypes()
    {
        var nested = new Dictionary<string, object?> { ["value"] = "original" };
        var values = new List<object?> { nested };
        var arguments = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Path"] = "file",
            ["nested"] = values,
            ["line"] = 12,
        };
        var result = new Dictionary<string, object?> { ["nested"] = values };
        var captured = VirtualChatHistoryProjection.Freeze(new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent("call", "read", arguments), new FunctionResultContent("call", result)],
        });
        nested["value"] = "changed";
        values.Clear();
        arguments.Clear();
        result.Clear();
        var ownedCall = Assert.IsType<FunctionCallContent>(captured.Contents[0]);
        var ownedValues = Assert.IsType<List<object?>>(ownedCall.Arguments!["nested"]);
        Assert.Equal("original", Assert.IsType<Dictionary<string, object?>>(Assert.Single(ownedValues))["value"]);
        var ownedResult = Assert.IsType<Dictionary<string, object?>>(
            Assert.IsType<FunctionResultContent>(captured.Contents[1]).Result);
        Assert.Single(Assert.IsType<List<object?>>(ownedResult["nested"]));
        VirtualChatHistoryProjection.PrepareFrozenMessage(captured);
        var call = Assert.IsType<FunctionCallContent>(captured.Contents[0]);
        Assert.Equal("file", call.Arguments!["path"]);
        Assert.Equal(12, Assert.IsType<int>(call.Arguments["line"]));
        var copiedValues = Assert.IsType<object?[]>(call.Arguments["nested"]);
        Assert.Equal("original", Assert.IsType<Dictionary<string, object?>>(Assert.Single(copiedValues))["value"]);
        var copiedResult = Assert.IsType<Dictionary<string, object?>>(Assert.IsType<FunctionResultContent>(captured.Contents[1]).Result);
        Assert.Single(Assert.IsType<object?[]>(copiedResult["nested"]));
    }

    [Fact]
    public void Capture_ContentBudget_ConservativelyAccountsForEscapingAndNestedPayloads()
    {
        AIContent[] contents =
        [
            new TextContent(new string('\u65e5', 1000)),
            new TextReasoningContent(new string('"', 1000)),
            new FunctionCallContent("call", "read", new Dictionary<string, object?>
            {
                ["path"] = new string('\\', 1000),
                ["nested"] = new List<object?> { 12, true, new Dictionary<string, object?> { ["text"] = new string('\u65e5', 1000) } },
            }),
            new FunctionResultContent("call", new Dictionary<string, object?> { ["result"] = new string('"', 1000) }),
        ];
        foreach (var content in contents)
        {
            var captured = VirtualChatHistoryProjection.Freeze(new AgentChatHistoryItem
                { Role = ChatRole.Assistant, Contents = [content] }).Contents[0];
            var serializedBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                captured, AIJsonUtilities.DefaultOptions).LongLength;
            Assert.InRange(VirtualChatHistoryProjection.EstimateCapturedContentBytes(captured),
                serializedBytes, serializedBytes * 8);
        }
    }

    [AvaloniaFact]
    public async Task History_LargeBaselineAndDeltas_KeepsBoundedModelsAndAllOrderedOccurrences()
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 12000).Select(index => new AgentChatHistoryItem
            {
                Role = index % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                Contents = [new TextContent($"message-{index}")],
            }));
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel(source, [], () => false, sink);
        await model.HistoryLoaded;
        Assert.Equal(12000, model.LogicalHistoryCount);
        Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
        Assert.Equal(12000, model.HistoryMetadataVisits);
        Assert.Contains("message-11999", string.Concat(sink.Html));
        await model.NavigateHistoryAsync(0);
        Assert.Contains("message-0", sink.History);
        Assert.Equal(11999, await model.FindHistoryAsync("message-11999", 0));
        await model.NavigateHistoryAsync(11999);
        source.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("new-tail")] });
        await model.DrainHistoryAsync();
        Assert.Equal(12001, model.LogicalHistoryCount);
        Assert.Equal(12001, model.HistoryMetadataVisits);
        Assert.Contains("new-tail", string.Concat(sink.Html.TakeLast(3)));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_PopulationBarrier_IndexesEveryDeltaBeforePublishingOneUsableWindow(bool failed)
    {
        var populated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 3000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"message-{index}")] }));
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel(source, [], () => false, sink,
            historyPopulation: () => populated.Task);
        await model.DrainHistoryInputAsync();
        Assert.Equal(3000, model.LogicalHistoryCount);
        Assert.Empty(sink.Html);
        source.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("accepted-tail")] });
        await model.DrainHistoryInputAsync();
        Assert.Equal(3001, model.LogicalHistoryCount);
        Assert.Equal(3001, model.HistoryMetadataVisits);
        Assert.Empty(sink.Html);
        if (failed)
        {
            populated.SetException(new InvalidOperationException("Acquisition failed."));
            await Assert.ThrowsAsync<InvalidOperationException>(() => populated.Task);
        }
        else populated.SetResult();
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        Assert.Contains("accepted-tail", sink.History);
        Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
        Assert.Equal(0, await model.FindHistoryAsync("message-0", 0));
        Assert.Contains("message-0", sink.History);
    }

    [AvaloniaFact]
    public async Task History_MiddleInsertRemoveMoveAndQueuedReset_PreservesOccurrencesOwnersAndBoundedWindows()
    {
        AgentChatHistoryItem[] Segment(string id) =>
        [
            new() { Role = ChatRole.Assistant, AssistantRunId = id,
                Contents = [new FunctionCallContent($"call-{id}", $"tool-{id}")] },
            new() { Role = ChatRole.Tool, AssistantRunId = id,
                Contents = [new FunctionResultContent($"call-{id}", $"result-{id};")] },
            new() { Role = ChatRole.Assistant, AssistantRunId = id,
                Contents = [new TextContent($"prose-{id};")] },
            new() { Role = ChatRole.System, Contents = [new TextContent($"notice-{id};")] },
        ];
        var original = Enumerable.Range(0, 750).SelectMany(index => Segment($"original-{index}")).ToArray();
        var source = new ObservableCollection<AgentChatHistoryItem>(original);
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel(source, [], () => false, sink);
        await model.HistoryLoaded;
        Assert.Equal(1500, await model.FindHistoryAsync("result-original-375;", 0));
        var ownerId = Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 1500).Model.ElementId;
        var added = Segment("inserted");
        for (var index = 0; index < added.Length; index++) source.Insert(1500 + index, added[index]);
        await model.DrainHistoryAsync();
        Assert.Equal(3004, model.LogicalHistoryCount);
        Assert.Equal(1500, await model.FindHistoryAsync("result-inserted;", 0));
        Assert.Equal(1504, await model.FindHistoryAsync("result-original-375;", 0));
        Assert.Equal(ownerId, Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 1504).Model.ElementId);
        source.Remove(added[1]);
        source.Remove(added[0]);
        await model.DrainHistoryAsync();
        Assert.Equal(-1, await model.FindHistoryAsync("result-inserted;", 0));
        Assert.Equal(1502, await model.FindHistoryAsync("result-original-375;", 0));
        Assert.Equal(ownerId, Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 1502).Model.ElementId);
        source.Move(source.IndexOf(original[1501]), 16);
        source.Move(source.IndexOf(original[1500]), 16);
        await model.DrainHistoryAsync();
        Assert.Equal(16, await model.FindHistoryAsync("result-original-375;", 0));
        Assert.Equal(ownerId, Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 16).Model.ElementId);
        Assert.Contains("result-original-375;", sink.History);
        Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
        foreach (var position in new[] { 0, 16, 1498, 1500, source.Count - 1 })
        {
            await model.NavigateHistoryAsync(position);
            Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
            foreach (var slot in model.HistorySlots)
                Assert.Equal(source[slot.Model.SourceIndex].Contents.OfType<TextContent>().Select(value => value.Text),
                    slot.Model.Source.Contents.OfType<TextContent>().Select(value => value.Text));
        }
        // Reset races with accepted middle operations; no old owner or occurrence may survive.
        source.Insert(1500, Segment("retired")[0]);
        source.Clear();
        foreach (var item in original) source.Add(item);
        await model.DrainHistoryAsync();
        Assert.Equal(3000, model.LogicalHistoryCount);
        Assert.Equal(-1, await model.FindHistoryAsync("tool-retired", 0));
        Assert.Equal(1500, await model.FindHistoryAsync("result-original-375;", 0));
        Assert.NotEqual(ownerId, Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 1500).Model.ElementId);
        Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
    }

    [AvaloniaFact]
    public async Task History_ResetReplacementAndMutablePayloads_PreservesOwnershipAndFreezesInput()
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 10001).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.User,
                Contents = [new TextContent($"filler-{index}")],
            }));
        var arguments = new Dictionary<string, object?> { ["path"] = "original" };
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run", Contents = [new FunctionCallContent("call", "read", arguments)] });
        source.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run", Contents = [new FunctionResultContent("call", "result-marker")] });
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel(source, [], () => false, sink);
        arguments["path"] = "mutated-after-capture";
        await model.HistoryLoaded;
        var html = string.Concat(sink.Html);
        Assert.Contains("original", html);
        Assert.DoesNotContain("mutated-after-capture", html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "class=\"chat-tool-result").Cast<System.Text.RegularExpressions.Match>());
        source.Clear();
        source.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("replacement")] });
        await model.DrainHistoryAsync();
        Assert.Equal(1, model.LogicalHistoryCount);
        Assert.Equal(0, await model.FindHistoryAsync("replacement", 0));
        Assert.Equal(-1, await model.FindHistoryAsync("result-marker", 0));
        Assert.Contains("replacement", sink.History);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_DuplicateCallId_RebindsEarlierResultExactlyLikeReload(bool activeRun)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 3000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "old",
            Contents = [new FunctionCallContent("duplicate", "read")] });
        source.Add(new() { Role = ChatRole.Tool, AssistantRunId = "old",
            Contents = [new FunctionResultContent("duplicate", "earlier-result")] });
        source.Add(new() { Role = ChatRole.User, Contents = [new TextContent("barrier")] });
        var sink = new Sink();
        var running = new ObservableCollection<AgentChatRunningItem>();
        var run = new AgentChatRunningItem { AssistantRunId = "new" };
        if (activeRun) running.Add(run);
        using var model = new ChatOutputHtmlModel(source, running, () => false, sink);
        await model.HistoryLoaded;
        Assert.Equal(3000, await model.FindHistoryAsync("earlier-result", 0));
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "new",
            Contents = [new FunctionCallContent("duplicate", "read")] });
        if (activeRun) running.Remove(run);
        await model.DrainHistoryAsync();
        Assert.Equal(3001, await model.FindHistoryAsync("earlier-result", 0));
        Assert.Contains(model.HistorySlots, slot => slot.Model.SourceIndex == 3001);
    }

    [AvaloniaFact]
    public async Task History_PopulationRebindAndDisposal_RejectsOldCompletionAndSettlesWithoutCompletingSource()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task population = first.Task;
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 3000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"old-{index}")] }));
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel(source, [], () => false, sink, historyPopulation: () => population);
        await model.DrainHistoryInputAsync();
        population = second.Task;
        source.Clear();
        source.Add(new() { Role = ChatRole.User, Contents = [new TextContent("new-generation")] });
        await model.DrainHistoryInputAsync();
        first.SetResult();
        Assert.False(model.HistoryLoaded.IsCompleted);
        Assert.Equal(1, model.LogicalHistoryCount);
        Assert.Empty(sink.Html);
        model.Dispose();
        await model.HistoryProjectionSettled;
        Assert.False(second.Task.IsCompleted);
        Assert.Empty(sink.Html);
    }

    [AvaloniaFact]
    public async Task History_SearchMultiResultMessage_RevealsTheMatchingOwner()
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 3000).Select(index => new AgentChatHistoryItem
            { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run",
            Contents = [new FunctionCallContent("first", "read")] });
        source.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run",
            Contents = [new FunctionCallContent("second", "read")] });
        source.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run",
            Contents = [new FunctionResultContent("first", "first-result"),
                new FunctionResultContent("second", "second-result")] });
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel(source, [], () => false, sink);
        await model.HistoryLoaded;
        Assert.Equal(3001, await model.FindHistoryAsync("second-result", 0));
        Assert.Contains(model.HistorySlots, slot => slot.Model.SourceIndex == 3001);
        Assert.Contains("second-result", sink.History);
    }

    [AvaloniaFact]
    public async Task History_DisposalAndRebinding_CannotPublishRetiredWork()
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 12000).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.User, Contents = [new TextContent($"item-{index}")],
            }));
        var sink = new Sink();
        var model = new ChatOutputHtmlModel(source, [], () => false, sink);
        model.Dispose();
        await model.HistoryLoaded;
        Assert.Empty(sink.Html);
        source.Clear();
        Assert.Empty(sink.Html);
    }
}
