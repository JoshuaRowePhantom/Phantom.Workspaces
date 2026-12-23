using System.Collections.ObjectModel;
using System.Text.Json;
using GitHub.Copilot;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualHistory_ShortAndLongContentAtMaxScroll_ShowsEntireFinalLine(bool overflowing)
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            const string finalSentence = "The quick brown fox jumps over a lazy dog.";
            var history = new ObservableCollection<AgentChatHistoryItem>();
            if (overflowing)
                for (var index = 0; index < 60; index++)
                    history.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent($"Earlier message {index}")] });
            history.Add(new()
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("Synthetic ending: " + string.Join(" ", Enumerable.Repeat(finalSentence, 4)))],
            });

            var activity = new AgentExecutionActivitySource();
            using var model = new ChatOutputHtmlModel(history, [], () => true, new BrowserSink(browser));
            try
            {
                model.AttachExecutionActivity(activity);
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelector('#chat-history-container .chat-text p:last-child') !== null && " +
                    "document.getElementById('chat-history-container').textContent.includes('Synthetic ending:')");

                foreach (var width in new[] { 420, 500 })
                {
                    var previousWidth = await EvalAsync(browser, "innerWidth");
                    var previousHeight = await EvalAsync(browser, "innerHeight");
                    window.Width = width;
                    window.Height = width == 420 ? 330 : 390;
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"innerWidth !== {previousWidth} && innerHeight !== {previousHeight}");
                    if (width == 500)
                    {
                        activity.Observe(new AssistantReasoningDeltaEvent
                        {
                            Id = Guid.NewGuid(),
                            Timestamp = DateTimeOffset.Parse("2026-12-19T20:00:00Z"),
                            Data = new AssistantReasoningDeltaData { ReasoningId = "synthetic", DeltaContent = "test" },
                        });
                        await model.DrainHistoryAsync();
                        await WaitForNativeHistoryConditionAsync(browser,
                            "document.getElementById('chat-root-activity-label').textContent === 'Thinking'");
                    }

                    await browser.InvokeScript("document.scrollingElement.scrollTop = document.scrollingElement.scrollHeight;");
                    var result = await EvalAsync(browser, """
                        (() => {
                            const scroller = document.scrollingElement;
                            const paragraphs = document.querySelectorAll('#chat-history-container .chat-text p');
                            const paragraph = paragraphs[paragraphs.length - 1];
                            const range = document.createRange();
                            range.selectNodeContents(paragraph);
                            const fragments = range.getClientRects();
                            const line = fragments[fragments.length - 1];
                            const footer = document.getElementById('chat-root-activity').getBoundingClientRect();
                            const viewport = window.visualViewport;
                            return {
                                maximum: scroller.scrollHeight - scroller.clientHeight,
                                scrollTop: scroller.scrollTop,
                                devicePixelRatio,
                                fragments: fragments.length,
                                finalText: paragraph.textContent,
                                lineTop: line.top,
                                lineBottom: line.bottom,
                                footerTop: footer.top,
                                activityLabel: document.getElementById('chat-root-activity-label').textContent,
                                visibleTop: viewport.offsetTop,
                                visibleBottom: viewport.offsetTop + viewport.height,
                                hit: paragraph.contains(document.elementFromPoint(
                                    (line.left + line.right) / 2, (line.top + line.bottom) / 2))
                            };
                        })()
                        """);
                    this.output.WriteLine(result);
                    using var geometry = JsonDocument.Parse(result);
                    var value = geometry.RootElement;
                    double Measure(string property) => value.GetProperty(property).GetDouble();
                    var maximum = Measure("maximum");
                    Assert.Equal(overflowing, maximum > 0);
                    // Root extent is an integer CSSOM value; native scroll offsets can be fractional.
                    Assert.InRange(Math.Abs(Measure("scrollTop") - maximum), 0,
                        Math.Max(1, 1 / Measure("devicePixelRatio")));
                    Assert.Equal(width == 420 ? "" : "Thinking", value.GetProperty("activityLabel").GetString());
                    Assert.EndsWith(finalSentence, value.GetProperty("finalText").GetString());
                    Assert.True(Measure("fragments") > 1, result);
                    Assert.True(Measure("lineTop") >= Measure("visibleTop"), result);
                    Assert.True(Measure("lineBottom") <= Math.Min(Measure("footerTop"), Measure("visibleBottom")), result);
                    Assert.True(value.GetProperty("hit").GetBoolean(), result);
                }
            }
            finally { model.Dispose(); await model.HistoryProjectionSettled; window.Close(); }
        });
}
