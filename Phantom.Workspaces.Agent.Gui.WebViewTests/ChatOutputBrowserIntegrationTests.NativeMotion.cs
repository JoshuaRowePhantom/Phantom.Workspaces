using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData(false, -1, "wheel")]
    [InlineData(false, 1, "wheel")]
    [InlineData(true, -1, "wheel")]
    [InlineData(true, 1, "wheel")]
    [InlineData(true, -1, "touchstart")]
    [InlineData(true, 1, "touchstart")]
    [InlineData(true, -1, "keydown")]
    [InlineData(true, 1, "mousedown")]
    public Task ActualHistory_SingleGestureMultipleNativeFramesAndMotionBeforeEvent_DoNotRewind(
        bool bounded, int direction, string input)
        => this.RunNativeMotionAsync(bounded, direction, input, layout: false, selected: false);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ActualHistory_LayoutMutationDuringContinuation_CompensatesOnlyDocumentDisplacement(
        bool bounded, bool selected)
        => this.RunNativeMotionAsync(bounded, 1, "wheel", layout: true, selected);

    private Task RunNativeMotionAsync(bool bounded, int direction, string input, bool layout, bool selected)
        => this.fixture.InvokeAsync(async () =>
        {
            var source = Enumerable.Range(0, bounded ? 2400 : 64).Select(index =>
                new AgentChatHistoryItem
                {
                    Role = ChatRole.User,
                    Contents = [new TextContent($"Native motion row {index:D4}\n\n" +
                        string.Join("\n\n", Enumerable.Repeat("Stable rendered reading content.", 4)))],
                }).ToArray();
            var (browser, window) = await ShowReadyBrowserAsync();
            const string generation = "continuous-native-motion";
            using var projection = new VirtualChatHistoryProjection(
                VirtualChatHistoryProjection.Capture(source), generation, () => true, false, [],
                new BrowserSink(browser), null, null, null, Task.CompletedTask);
            try
            {
                await projection.Initialized;
                await projection.NavigateAsync(bounded ? 1000 : 20);
                await WaitForFrameSyncAsync(browser);
                await browser.InvokeScript($$"""
                    getSelection().removeAllRanges(); document.activeElement.blur();
                    window.motionRows = [...document.querySelectorAll('#chat-history-container [data-history-offset]')];
                    window.motionReader = motionRows[Math.floor(motionRows.length / 2)];
                    window.motionPrefix = motionRows[Math.floor(motionRows.length / 2) - 1];
                    window.motionNativeTo = window.scrollTo.bind(window);
                    window.motionNativeBy = window.scrollBy.bind(window);
                    window.dispatchEvent(new Event({{JsonSerializer.Serialize(input)}}));
                    motionNativeTo(0, scrollY + motionReader.getBoundingClientRect().top - 80);
                    true
                    """);
                await WaitForFrameSyncAsync(browser);
                await browser.InvokeScript($$"""
                    if ({{JsonSerializer.Serialize(selected)}}) {
                      motionReader.tabIndex = 0;
                      motionReader.focus({preventScroll:true});
                      getSelection().selectAllChildren(motionReader);
                      const selection = getSelection();
                      window.motionSelection = {text:selection.toString(),
                        anchor:selection.anchorNode, anchorOffset:selection.anchorOffset,
                        focus:selection.focusNode, focusOffset:selection.focusOffset};
                    }
                    window.motionWrites = [];
                    window.scrollTo = function(x, y) {
                      motionWrites.push({before:scrollY, target:y});
                      return motionNativeTo(x, y);
                    };
                    window.motionStart = scrollY;
                    motionNativeBy(0, {{direction * 80}});
                    window.motionExpected = scrollY;
                    true
                    """);
                await WaitForFrameSyncAsync(browser);
                await AssertMotion();
                await browser.InvokeScript($$"""
                    // Schedule geometry first, then apply real browser motion before
                    // its asynchronous scroll event. There is no second gesture.
                    window.dispatchEvent(new Event('scroll'));
                    motionNativeBy(0, {{direction * 8}});
                    window.motionExpected = scrollY;
                    true
                    """);
                await WaitForFrameSyncAsync(browser);
                await AssertMotion();
                await browser.InvokeScript($$"""
                    motionNativeBy(0, {{direction * 1.25}});
                    window.motionExpected = scrollY;
                    true
                    """);
                await WaitForFrameSyncAsync(browser);
                await AssertMotion();
                if (layout)
                {
                    var prefixId = JsonSerializer.Deserialize<string>(
                        (await browser.InvokeScript("motionPrefix.id"))!);
                    var metadata = JsonSerializer.Deserialize<string>((await browser.InvokeScript("""
                        (() => {
                          const marker = document.getElementById('history-navigation-state').cloneNode(true);
                          marker.querySelectorAll('[data-history-target]').forEach(node => node.remove());
                          return marker.outerHTML;
                        })()
                        """))!);
                    var append = ChatOutputBrowserCommands.Update(prefixId!, "append",
                        "<div style=\"height:36px;overflow-anchor:none\">Real layout displacement</div>", generation);
                    var publish = ChatOutputBrowserCommands.Update(
                        "history-navigation-state", "replace", metadata!, generation);
                    await browser.InvokeScript($$"""
                        window.motionBeforeLayout = {scroll:scrollY, top:motionReader.getBoundingClientRect().top,
                          prefix:motionPrefix.getBoundingClientRect().height,
                          spacer:document.getElementById('history-before-spacer').getBoundingClientRect().height};
                        // This callback precedes the controller's queued compensation.
                        requestAnimationFrame(() => {
                          motionNativeBy(0, 8);
                          window.motionLayoutUser = scrollY;
                        });
                        hostBridge.receiveMessage({{JsonSerializer.Serialize(append)}});
                        hostBridge.receiveMessage({{JsonSerializer.Serialize(publish)}});
                        true
                        """);
                    await WaitForFrameSyncAsync(browser);
                    var actual = await browser.InvokeScript("""
                        JSON.stringify({scroll:scrollY, expected:motionBeforeLayout.scroll + 8 +
                            motionPrefix.getBoundingClientRect().height - motionBeforeLayout.prefix +
                            document.getElementById('history-before-spacer').getBoundingClientRect().height -
                            motionBeforeLayout.spacer,
                          prefixDelta:motionPrefix.getBoundingClientRect().height - motionBeforeLayout.prefix,
                          top:motionReader.getBoundingClientRect().top, expectedTop:motionBeforeLayout.top - 8,
                          same:motionReader === document.getElementById(motionReader.id),
                          selection:!!window.motionSelection && motionSelection.text.length > 0 && !getSelection().isCollapsed &&
                            getSelection().toString() === motionSelection.text &&
                            getSelection().anchorNode === motionSelection.anchor &&
                            getSelection().anchorOffset === motionSelection.anchorOffset &&
                            getSelection().focusNode === motionSelection.focus &&
                            getSelection().focusOffset === motionSelection.focusOffset,
                          focus:document.activeElement === motionReader, writes:motionWrites})
                        """);
                    this.output.WriteLine($"Managed layout bounded={bounded}, selected={selected}: {actual}");
                    using var state = JsonDocument.Parse(JsonSerializer.Deserialize<string>(actual!)!);
                    var root = state.RootElement;
                    Assert.InRange(Math.Abs(root.GetProperty("prefixDelta").GetDouble() - 36), 0, 1);
                    Assert.InRange(Math.Abs(root.GetProperty("scroll").GetDouble() -
                        root.GetProperty("expected").GetDouble()), 0, 1);
                    Assert.InRange(Math.Abs(root.GetProperty("top").GetDouble() -
                        root.GetProperty("expectedTop").GetDouble()), 0, 1);
                    Assert.True(root.GetProperty("same").GetBoolean());
                    if (selected)
                    {
                        Assert.True(root.GetProperty("focus").GetBoolean());
                        Assert.True(root.GetProperty("selection").GetBoolean());
                    }
                }
                Assert.InRange(projection.VisibleSlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);

                async Task AssertMotion()
                {
                    var actual = await browser.InvokeScript("""
                        JSON.stringify({scroll:scrollY, expected:motionExpected, start:motionStart,
                          writes:motionWrites, same:motionReader === document.getElementById(motionReader.id)})
                        """);
                    this.output.WriteLine($"Browser API motion bounded={bounded}, input={input}: {actual}");
                    using var state = JsonDocument.Parse(JsonSerializer.Deserialize<string>(actual!)!);
                    var root = state.RootElement;
                    Assert.Equal(root.GetProperty("expected").GetDouble(), root.GetProperty("scroll").GetDouble());
                    Assert.Empty(root.GetProperty("writes").EnumerateArray());
                    Assert.True(root.GetProperty("same").GetBoolean());
                    Assert.True(direction * (root.GetProperty("scroll").GetDouble() -
                        root.GetProperty("start").GetDouble()) > 0);
                }
            }
            finally
            {
                projection.Dispose();
                await projection.Settled;
                window.Close();
            }
        });
}
