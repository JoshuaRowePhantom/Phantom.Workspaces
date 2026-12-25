using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData("append")]
    [InlineData("prepend")]
    [InlineData("rekey")]
    [InlineData("move")]
    public Task ClosedCanonicalDisclosure_NewAndRekeyedMembersCannotPublishIndependentVisibility(string mutation)
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            try
            {
                var sink = new BrowserSink(browser);
                string Segment(string id, string owner) => ChatOutputHtmlRenderer.RenderInlineToolSegment(
                    id, "canonical-run", 1, ["read"],
                    ChatOutputHtmlRenderer.RenderOwnedToolCallPair(id + "-pair", id + "-invocation",
                        new FunctionCallContent(id, "read", new Dictionary<string, object?> { ["value"] = id }),
                        new FunctionResultContent(id, "complete " + id)), retained: true, segmentOwner: owner);
                async Task Publish(string html, ChatOutputUpdateLocation location)
                {
                    browser.BeginBatch();
                    foreach (var part in sink.PrepareUpdateParts("running-items-container", location, html))
                        part.Apply();
                    await browser.EndBatchAsync();
                    await WaitForFrameSyncAsync(browser);
                }
                await Publish(Segment("original", "canonical"), ChatOutputUpdateLocation.Append);
                await browser.InvokeScript("""
                    window.originalCanonical = document.getElementById('original-details');
                    window.originalCanonical.querySelector(':scope > summary').click();
                    """);
                await WaitForFrameSyncAsync(browser);
                Assert.Equal("false", await browser.InvokeScript("window.originalCanonical.open"));
                await Publish(Segment("new-member", mutation == "rekey" ? "independent" : "canonical"),
                    mutation == "prepend" ? ChatOutputUpdateLocation.Prepend : ChatOutputUpdateLocation.Append);
                if (mutation == "rekey")
                {
                    sink.UpdateContent("new-member", ChatOutputUpdateLocation.ToolSegmentOwner, "canonical");
                    await browser.EndBatchAsync();
                }
                if (mutation == "move")
                {
                    sink.MoveContent(new("new-member", "new-member", "running-items-container",
                        "running-items-container", "original", "original"));
                    await browser.EndBatchAsync();
                }
                await WaitForFrameSyncAsync(browser);
                var result = await EvalAsync(browser, """
                    (() => {
                      const groups = [...document.querySelectorAll('#running-items-container details.chat-tool-group')];
                      const calls = [...document.querySelectorAll('#running-items-container .chat-tool-call, #running-items-container .chat-tool-result')];
                      return groups.length === 2 && groups.every(group => !group.open) &&
                        groups.filter(group => !group.querySelector(':scope > summary').hidden).length === 1 &&
                        calls.length === 4 && calls.every(call => !call.checkVisibility()) &&
                        window.originalCanonical === document.getElementById('original-details') &&
                        ToolRunIndex.leader('canonical').querySelector('.tool-count-badge').textContent === '2 calls';
                    })()
                    """);
                Assert.True(result == "true", result);
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
                this.output.WriteLine($"mutation={mutation}; canonicalDisclosureOwners=1; " +
                    $"closedVisibleDescendants=0; invocationCount=2; resultsNotCounted=2; " +
                    $"nativeScriptBytesMaximum={browser.MaximumNativeScriptBytes}");
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task ContiguousToolSegments_TwoCallsOnEachSideOfNarration_RetainIndependentNativeOwners(
        bool append, bool separateMessages)
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = "contiguous-native" };
            AIContent[] contents =
            [
                new TextContent("narration A"),
                new FunctionCallContent("t1", "read", new Dictionary<string, object?> { ["argument"] = "t1" }),
                new UsageContent(new UsageDetails { InputTokenCount = 10 }),
                new FunctionCallContent("t2", "search", new Dictionary<string, object?> { ["argument"] = "t2" }),
                new TextContent("narration B"),
                new FunctionCallContent("t3", "write", new Dictionary<string, object?> { ["argument"] = "t3" }),
                new UsageContent(new UsageDetails { InputTokenCount = 10 }),
                new FunctionCallContent("t4", "edit", new Dictionary<string, object?> { ["argument"] = "t4" }),
            ];
            AgentChatHistoryItem[] messages =
            [
                Metadata() with { Contents = [contents[0]] },
                Metadata() with { Contents = [new UsageContent(new UsageDetails()), contents[1]] },
                Metadata() with { Contents = [new UsageContent(new UsageDetails()), contents[3]] },
                Metadata() with { Contents = [contents[4]] },
                Metadata() with { Contents = [new UsageContent(new UsageDetails()), contents[5]] },
                Metadata() with { Contents = [new UsageContent(new UsageDetails()), contents[7]] },
            ];
            var manager = new AgentRunningItems(new());
            var running = manager.Create(separateMessages ? messages[0] :
                Metadata() with { Contents = append ? [] : contents });
            running.AssistantRunId = "contiguous-native";
            if (separateMessages)
                foreach (var message in messages.Skip(1)) running.Items.Add(message);
            progress.RunningItems.Add(running);
            var control = new AgentChatOutputControl { DataContext = progress };
            var web = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            web.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control));
                await model.HistoryLoaded;
                if (append)
                    manager.ApplyDeltas(running, new(0, 1,
                        [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                            contents.Select((content, index) => new RunningContentDelta(new(index + 1),
                                RunningContentChangeKind.Append, index, content)).ToArray(), IsContentDelta: true)]));
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(web,
                    "document.querySelectorAll('#running-items-container details.chat-tool-group').length === 2");

                var initial = await EvalAsync(web, $$"""
                    (() => {
                      const root = document.getElementById('running-items-container');
                      const groups = [...root.querySelectorAll('details.chat-tool-group')];
                      const text = [...root.querySelectorAll('.chat-text')];
                      if (groups.length !== 2 || text.length !== 2)
                        return { groups: groups.length, narration: text.length };
                      const summaries = groups.map(group => group.querySelector(':scope > summary'));
                      const hosts = groups.map(group => group.previousElementSibling);
                      if (!groups.every((group, i) => !summaries[i].hidden &&
                          group.querySelector('.tool-count-badge').textContent === '2 calls' &&
                          group.querySelectorAll('.chat-tool-call').length === 2 &&
                          hosts[i].querySelectorAll('button.inspect-gutter-btn').length === 2 &&
                          hosts[i].querySelectorAll('button.usage-gutter-btn').length === {{(separateMessages ? 2 : 1)}}) ||
                          groups[0].getAttribute('data-tool-segment-id') === groups[1].getAttribute('data-tool-segment-id') ||
                          !summaries[0].textContent.includes('read, search') ||
                          !summaries[1].textContent.includes('write, edit') ||
                          !(text[0].compareDocumentPosition(groups[0]) & Node.DOCUMENT_POSITION_FOLLOWING) ||
                          !(groups[0].compareDocumentPosition(text[1]) & Node.DOCUMENT_POSITION_FOLLOWING) ||
                          !(text[1].compareDocumentPosition(groups[1]) & Node.DOCUMENT_POSITION_FOLLOWING) ||
                          text.some(node => node.closest('details.chat-tool-group')))
                        return groups.map((group, i) => ({
                          hidden: summaries[i].hidden, label: summaries[i].textContent,
                          calls: group.querySelectorAll('.chat-tool-call').length,
                          actions: hosts[i].querySelectorAll('button').length,
                          segment: group.getAttribute('data-tool-segment-id')
                        }));
                      window.contiguousOwners = { groups, summaries, hosts,
                        calls: [...groups[1].querySelectorAll('.chat-tool-call')],
                        buttons: [...hosts[1].querySelectorAll('button')] };
                      summaries[0].click();
                      return true;
                    })()
                    """);
                Assert.True(initial == "true", initial);
                await WaitForFrameSyncAsync(web);
                Assert.Equal("true", await EvalAsync(web, """
                    (() => {
                      const old = window.contiguousOwners;
                      if (old.groups[0].open || !old.groups[1].open) return false;
                      old.summaries[0].tabIndex = 0;
                      old.summaries[0].focus();
                      const text = old.summaries[0].querySelector('.tool-group-label').firstChild;
                      getSelection().setBaseAndExtent(text, 3, text, 1);
                      old.selection = text;
                      old.focus = document.activeElement;
                      return true;
                    })()
                    """));

                var version = append ? 1 : 0;
                manager.ApplyDeltas(running, new(version, version + 1,
                    [new(new(separateMessages ? 6 : 1), RunningMessageChangeKind.Replace, separateMessages ? 5 : 0, -1, Metadata(),
                        [new(new(separateMessages ? 3 : 9), RunningContentChangeKind.Append, separateMessages ? 2 : 8,
                            new FunctionResultContent("t4", "complete late native result"))], IsContentDelta: true)]));
                await model.DrainHistoryAsync();
                manager.ApplyDeltas(running, new(version + 1, version + 2,
                    [new(new(separateMessages ? 4 : 1), RunningMessageChangeKind.Replace, separateMessages ? 3 : 0, -1, Metadata(),
                        [new(new(separateMessages ? 1 : 5), RunningContentChangeKind.Replace, separateMessages ? 0 : 4,
                            new TextContent("narration B streamed further"))], IsContentDelta: true)]));
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(web,
                    "document.getElementById('running-items-container').textContent.includes('narration B streamed further')");
                var retained = await EvalAsync(web, """
                    (() => {
                      const old = window.contiguousOwners;
                      const groups = [...document.querySelectorAll('#running-items-container details.chat-tool-group')];
                      const selection = getSelection();
                      const checks = {
                        count: groups.length === 2,
                        groups: groups.every((group, i) => group === old.groups[i]),
                        disclosure: !groups[0].open && groups[1].open,
                        closedDescendants: [...groups[0].querySelectorAll('.chat-tool-call, .chat-tool-result')]
                          .every(node => !node.checkVisibility()),
                        summaries: old.summaries.every((summary, i) => summary === groups[i].querySelector(':scope > summary') &&
                          !summary.hidden && summary.querySelector('.tool-count-badge').textContent === '2 calls'),
                        calls: old.calls.every(call => call.isConnected),
                        actions: old.buttons.every(button => button.parentElement === old.hosts[1]),
                        focus: document.activeElement === old.focus,
                        selection: selection.anchorNode === old.selection && selection.anchorOffset === 3 &&
                          selection.focusNode === old.selection && selection.focusOffset === 1,
                        result: groups[1].textContent.includes('complete late native result') &&
                          !groups[0].textContent.includes('complete late native result'),
                        narration: [...document.querySelectorAll('.chat-text')].some(node =>
                          node.textContent.includes('narration B streamed further') && !node.closest('details.chat-tool-group'))
                      };
                      return Object.values(checks).every(Boolean) ? true : checks;
                    })()
                    """);
                Assert.True(retained == "true", retained);
            }
            finally
            {
                window.Close();
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
            }
        });
}
