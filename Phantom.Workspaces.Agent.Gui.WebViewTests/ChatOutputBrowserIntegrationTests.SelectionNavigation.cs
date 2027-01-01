using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData(1000)]
    [InlineData(999)]
    public Task ActualHistory_ExplicitNavigationRebasesVisibleBackwardSelection_ThroughFramesAndResize(int target)
        => this.fixture.InvokeAsync(async () =>
        {
            var source = Enumerable.Range(0, 2400).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.User,
                Contents = [new TextContent($"Selected navigation {index:D4}: " +
                    string.Join("\n\n", Enumerable.Repeat(
                        "Complete variable-height ordinary content whose native wrapping changes with the viewport width.",
                        1 + index % 3)))],
            }).ToArray();
            var (browser, window) = await ShowReadyBrowserAsync();
            window.Width = 1000;
            window.Height = 900;
            using var projection = new VirtualChatHistoryProjection(
                VirtualChatHistoryProjection.Capture(source), "selected-navigation", () => true, false, [],
                new BrowserSink(browser), null, null, null, Task.CompletedTask);
            try
            {
                await projection.Initialized;
                await projection.NavigateAsync(1000);
                await WaitForFrameSyncAsync(browser);
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      const row = document.querySelector('[data-history-index="1000"]');
                      const paragraph = row.querySelector('.chat-text p');
                      const text = paragraph.firstChild;
                      row.focus({preventScroll:true});
                      window.scrollBy(0, paragraph.getBoundingClientRect().top - 180);
                      window.selectedNavigation = {row, paragraph, text, width:innerWidth};
                      document.addEventListener('selectionchange', function accepted() {
                        const selection = getSelection();
                        if (selection.anchorNode !== text || selection.anchorOffset !== 12 ||
                            selection.focusNode !== text || selection.focusOffset !== 2) return;
                        document.removeEventListener('selectionchange', accepted);
                        document.body.setAttribute('data-selected-navigation', 'ready');
                      });
                      getSelection().setBaseAndExtent(text, 12, text, 2);
                      return Math.abs(paragraph.getBoundingClientRect().top - 180) < 1;
                    })()
                    """));
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.body.getAttribute('data-selected-navigation') === 'ready'");
                await WaitForFrameSyncAsync(browser);
                Assert.Equal("true", await browser.InvokeScript(
                    "Math.abs(window.selectedNavigation.paragraph.getBoundingClientRect().top - 180) < 1"));

                await NavigateAndAssertAsync(target);
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      const saved = window.selectedNavigation;
                      saved.top = saved.paragraph.getBoundingClientRect().top;
                      return Math.abs(saved.top - 180) > 40;
                    })()
                    """));
                window.Width = 620;
                await WaitForNativeHistoryConditionAsync(browser,
                    "innerWidth !== window.selectedNavigation.width");
                await WaitForFrameSyncAsync(browser);
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const saved = window.selectedNavigation, selection = getSelection();
                      const paragraph = saved.paragraph.getBoundingClientRect();
                      const focused = document.querySelector('[data-history-index="{{target}}"]');
                      const checks = {
                        row:saved.row === document.getElementById(saved.row.id),
                        text:saved.text.isConnected && saved.paragraph.contains(saved.text),
                        anchor:selection.anchorNode === saved.text && selection.anchorOffset === 12,
                        focus:selection.focusNode === saved.text && selection.focusOffset === 2,
                        active:document.activeElement === focused,
                        visible:paragraph.top > document.getElementById('history-navigation').getBoundingClientRect().bottom &&
                          paragraph.bottom < innerHeight,
                        position:Math.abs(paragraph.top - saved.top) < 1
                      };
                      return Object.values(checks).every(Boolean) ? true : {checks, top:paragraph.top, saved:saved.top};
                    })()
                    """));
                await NavigateAndAssertAsync(target == 1000 ? 999 : 1000);
                Assert.InRange(projection.VisibleSlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
            }
            finally
            {
                projection.Dispose();
                await projection.Settled;
                window.Close();
            }

            async Task NavigateAndAssertAsync(int index)
            {
                await projection.NavigateAsync(index);
                await projection.DrainAsync();
                await WaitForFrameSyncAsync(browser);
                var result = await browser.InvokeScript($$"""
                    (() => {
                      const target = document.querySelector('[data-history-index="{{index}}"]');
                      const rect = target.getBoundingClientRect(), saved = window.selectedNavigation;
                      const selection = getSelection(), paragraph = saved.paragraph.getBoundingClientRect();
                      const checks = {
                        centered:Math.abs((rect.top + rect.bottom) / 2 - innerHeight / 2) < 1,
                        active:document.activeElement === target,
                        row:saved.row === document.getElementById(saved.row.id),
                        text:saved.text.isConnected && saved.paragraph.contains(saved.text),
                        anchor:selection.anchorNode === saved.text && selection.anchorOffset === 12,
                        focus:selection.focusNode === saved.text && selection.focusOffset === 2,
                        visible:paragraph.top > document.getElementById('history-navigation').getBoundingClientRect().bottom &&
                          paragraph.bottom < innerHeight
                      };
                      return Object.values(checks).every(Boolean) ? true :
                        {checks, top:rect.top, bottom:rect.bottom, paragraph:paragraph.top, viewport:innerHeight};
                    })()
                    """);
                Assert.True(result == "true", result);
            }
        });
}
