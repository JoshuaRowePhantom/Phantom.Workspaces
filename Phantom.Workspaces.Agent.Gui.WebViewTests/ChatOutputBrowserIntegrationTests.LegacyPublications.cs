using System.Net;
using System.Reflection;
using System.Text.Json;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Fact]
    public Task StructuralPublication_FragmentsPreserveNativeSvgMathAndHtmlIntegrationContexts()
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
            ObserveOversizedDomInputs(browser);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                model = (ChatOutputHtmlModel)typeof(AgentChatOutputControl)
                    .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                await model.HistoryLoaded;
                var circles = string.Concat(Enumerable.Range(0, 64).Select(index =>
                    $"<circle cx='{4 + index % 8 * 8}' cy='{4 + index / 8 * 8}' r='2'></circle>"));
                var identifiers = string.Concat(Enumerable.Repeat("<mi>x</mi>", 64));
                var html = string.Concat(Enumerable.Repeat("<strong>HTML integration</strong>", 64));
                var links = string.Concat(Enumerable.Repeat("<a href='#context'>Math HTML integration</a>", 64));
                control.UpdateContent("running-items-container", ChatOutputUpdateLocation.Append, $$"""
                    <div id="fragment-contexts">
                      <svg xmlns="http://www.w3.org/2000/svg" width="160" height="160">
                        <g id="native-svg-fragments">{{circles}}</g>
                        <foreignObject id="native-html-integration" x="80" y="0" width="80" height="160"><div>{{html}}</div></foreignObject>
                      </svg>
                      <math xmlns="http://www.w3.org/1998/Math/MathML"><mrow id="native-math-fragments">{{identifiers}}</mrow>
                        <annotation-xml id="native-math-html-integration" encoding="application/xhtml+xml">{{links}}</annotation-xml>
                      </math>
                    </div>
                    """);
                await control.EndBatchAsync();
                var observed = await browser.InvokeScript("""
                    (() => {
                      const svg = document.getElementById('native-svg-fragments');
                      const math = document.getElementById('native-math-fragments');
                      const html = document.getElementById('native-html-integration').querySelector('div');
                      const integration = document.getElementById('native-math-html-integration');
                      return JSON.stringify({
                        circles: svg.children.length === 64 && [...svg.children].every(node =>
                          node instanceof SVGCircleElement && node.namespaceURI === svg.namespaceURI && node.getBBox().width === 4),
                        math: math.children.length === 64 && [...math.children].every(node =>
                          node.namespaceURI === 'http://www.w3.org/1998/Math/MathML' && node.localName === 'mi'),
                        html: html.namespaceURI === 'http://www.w3.org/1999/xhtml' &&
                          html.children.length === 64 && [...html.children].every(node => node instanceof HTMLElement),
                        mathIntegration: integration.children.length === 64 &&
                          [...integration.children].every(node => node instanceof HTMLAnchorElement)
                      });
                    })()
                    """);
                using var result = JsonDocument.Parse(JsonSerializer.Deserialize<string>(observed!)!);
                foreach (var check in result.RootElement.EnumerateObject())
                    Assert.True(check.Value.GetBoolean(), result.RootElement.GetRawText());
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
                Assert.InRange(int.Parse((await browser.InvokeScript("window.oversizedDomBytes"))!), 1, 8 * 1024);
            }
            finally
            {
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
                window.Close();
            }
        });

    [Theory]
    [InlineData("failure")]
    [InlineData("navigation")]
    [InlineData("detach")]
    public Task LegacyBridge_PartialPublicationFailureNavigationAndDetach_RetireTheExactOwner(string outcome)
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
            browser.AddStartupScript("""
                window.holdLegacyReceipt = false;
                window.failLegacyFrame = false;
                const originalPost = chrome.webview.postMessage.bind(chrome.webview);
                chrome.webview.postMessage = message => {
                  const ack = typeof message === 'string' ? JSON.parse(message) : message;
                  if (ack.type === 'renderComplete' && window.holdLegacyReceipt &&
                      document.getElementById('legacy-incomplete')?.inert) {
                    window.savedLegacyReceipt = message;
                    originalPost(JSON.stringify({type:'legacyReceiptHeld'}));
                  } else originalPost(message);
                };
                const receive = window.hostBridge.receiveMessages;
                const attribute = Element.prototype.setAttribute;
                window.legacyResourceWrites = 0;
                Element.prototype.setAttribute = function(name, value) {
                  if (this.id === 'legacy-unattached-image' && name === 'src') window.legacyResourceWrites++;
                  return attribute.call(this, name, value);
                };
                window.hostBridge.receiveMessages = function(messages) {
                  if (window.failLegacyFrame) throw new Error('original legacy native frame failure');
                  return receive.call(this, messages);
                };
                window.releaseLegacyReceipt = () => {
                  window.holdLegacyReceipt = false;
                  originalPost(window.savedLegacyReceipt);
                };
                """);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.GetProperty("type").GetString() == "legacyReceiptHeld")
                    held.TrySetResult();
            };
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            var observedFailure = false;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                model = (ChatOutputHtmlModel)typeof(AgentChatOutputControl)
                    .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                await model.HistoryLoaded;
                var stale = control.PrepareUpdateContent("running-items-container", ChatOutputUpdateLocation.Append,
                    "<p id='legacy-retired'>retired action</p>");
                await browser.InvokeScript("window.holdLegacyReceipt = true");
                var first = control.PublishAsync(sink => sink.PrepareUpdateParts(
                    "running-items-container", ChatOutputUpdateLocation.Append,
                    "<div id='legacy-incomplete'><img id='legacy-unattached-image' src='https://example.invalid/" +
                    new string('x', 1024 * 1024) + "'><p>Accepted ordinary prefix.</p></div>"));
                control.RemoveContent("legacy-incomplete");
                var tail = control.EndBatchAsync();
                await held.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.False(first.IsCompleted);
                Assert.False(tail.IsCompleted);
                Assert.InRange(browser.PendingPublicationRecords, 1, ChatOutputHtmlModel.PublicationOperationLimit);
                Assert.Equal("true", await browser.InvokeScript("!!document.getElementById('legacy-incomplete')"));
                Assert.Equal("0", await browser.InvokeScript("window.legacyResourceWrites"));
                Assert.Equal("true", await browser.InvokeScript("!document.getElementById('legacy-unattached-image')"));
                if (outcome == "failure")
                {
                    await browser.InvokeScript("window.failLegacyFrame = true; releaseLegacyReceipt()");
                    var original = await Assert.ThrowsAsync<InvalidOperationException>(() => first);
                    Assert.Contains("original legacy native frame failure", original.Message, StringComparison.Ordinal);
                    Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => tail));
                    Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => model.HistoryProjectionSettled));
                    Assert.Equal("true", await browser.InvokeScript("""
                        !document.getElementById('legacy-incomplete').inert &&
                        !document.getElementById('legacy-incomplete').hasAttribute('data-chat-streaming') &&
                        legacyResourceWrites === 0
                        """));
                    observedFailure = true;
                }
                else
                {
                    if (outcome == "detach") window.Content = null;
                    else
                    {
                        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        browser.LoadShell(browser.HtmlShell!);
                        await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                        await control.BrowserReadyCompleted;
                        var successor = (ChatOutputHtmlModel)typeof(AgentChatOutputControl)
                            .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                        await successor.HistoryLoaded;
                        stale();
                        await control.EndBatchAsync();
                        Assert.Equal("true", await browser.InvokeScript("!document.getElementById('legacy-retired')"));
                    }
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tail);
                }
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
                var ownership = browser.PublicationOwnership;
                Assert.Equal(ownership.AdmittedRecords, ownership.RetiredRecords);
                Assert.Equal(ownership.AdmittedBytes, ownership.RetiredBytes);
            }
            finally
            {
                model?.Dispose();
                if (model is not null && !observedFailure) await model.HistoryProjectionSettled;
                window.Close();
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LegacyBridge_DirectAndPreparedOversizedCommands_RetireInOrderWithBoundedNativeWork(bool prepared)
        => this.fixture.InvokeAsync(async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(240));
            using var progress = new AgentStartupProgress();
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
            ObserveOversizedDomInputs(browser);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted.WaitAsync(deadline.Token);
                model = (ChatOutputHtmlModel)typeof(AgentChatOutputControl)
                    .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                await model.HistoryLoaded.WaitAsync(deadline.Token);
                Assert.True((bool)typeof(ChatOutputHtmlModel).GetProperty("IsActive",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model)!);
                string paragraph;
                string inspector;
                await using (var writer = await control.AcquirePublicationAsync(deadline.Token))
                {
                    paragraph = "Legacy \"escape\" & <literal> \\ \ud83d\ude00 \ud801\udc37 " + new string('x', 512);
                    var content = string.Concat(Enumerable.Repeat($"<p>{WebUtility.HtmlEncode(paragraph)}</p>", 4096));
                    inspector = JsonSerializer.Serialize(new { complete = string.Concat(Enumerable.Repeat(paragraph, 4096)) });
                    var html = $$"""
                    <div id="legacy-source"><div id="legacy-ordinary" data-details-target="{{WebUtility.HtmlEncode(inspector)}}">{{content}}</div>
                      <details class="chat-tool-result" id="legacy-tool" data-chat-occurrence="legacy-tool" data-chat-generation="{{model.GenerationId}}" data-chat-payload-revision="0">
                        <summary>old summary</summary><pre class="chat-collapsible-body">old body</pre>
                      </details><span id="legacy-removed">remove in order</span></div>
                    <div id="legacy-destination" data-chat-occurrence="legacy-destination" data-chat-generation="{{model.GenerationId}}"></div>
                    """;
                    var patch = new ChatOutputToolContentPatch("legacy-tool", "legacy-tool", 1,
                        "<span>complete summary</span>", content, inspector);
                    if (prepared)
                    {
                        Func<IChatOutputHtmlSink, IEnumerable<ChatOutputPreparedMutation>> update =
                            sink => sink.PrepareUpdateParts("running-items-container", ChatOutputUpdateLocation.Append, html);
                        Func<IChatOutputHtmlSink, IEnumerable<ChatOutputPreparedMutation>> applyPatch =
                            sink => sink.PreparePatchParts(patch);
                        await writer.PublishAsync(await Task.Run(() => update, deadline.Token));
                        await writer.PublishAsync(await Task.Run(() => applyPatch, deadline.Token));
                    }
                    else
                    {
                        await writer.UpdateContentAsync("running-items-container", ChatOutputUpdateLocation.Append, html);
                        await writer.PatchToolContentAsync(patch);
                    }
                }
                control.BeginBatch();
                control.MoveContent(new("legacy-tool", "legacy-tool", "legacy-destination", "legacy-destination"));
                control.RemoveContent("legacy-removed");
                var deliveredReceipt = control.EndBatchAsync();
                Assert.False(deliveredReceipt.IsCompleted,
                    $"Owner={model.GenerationId}; current={typeof(AgentChatOutputControl).GetField("activeOutputGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)}; pending={model.PendingRecords}");
                await deliveredReceipt.WaitAsync(deadline.Token);
                var delivered = await browser.InvokeScript("""
                    (() => {
                      const ordinary = document.getElementById('legacy-ordinary');
                      const tool = document.getElementById('legacy-tool');
                      return ordinary.querySelectorAll('p').length === 4096 &&
                        tool.querySelectorAll(':scope > pre > p').length === 4096 &&
                        tool.getAttribute('data-chat-payload-revision') === '1' &&
                        tool.parentElement.id === 'legacy-destination' &&
                        !document.getElementById('legacy-removed');
                    })()
                    """);
                Assert.True(delivered == "true", await browser.InvokeScript("""
                    JSON.stringify({
                      ordinary: !!document.getElementById('legacy-ordinary'),
                      paragraphs: document.getElementById('legacy-ordinary')?.querySelectorAll('p').length,
                      tool: !!document.getElementById('legacy-tool'),
                      body: document.getElementById('legacy-tool')?.querySelector(':scope > pre')?.outerHTML.slice(0, 256),
                      revision: document.getElementById('legacy-tool')?.getAttribute('data-chat-payload-revision'),
                      parent: document.getElementById('legacy-tool')?.parentElement.id,
                      removed: !!document.getElementById('legacy-removed')
                    })
                    """));
                foreach (var target in new[] { "legacy-ordinary", "legacy-tool" })
                    Assert.Equal(inspector, JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                        await browser.InvokeScript($"ChatDomStream.read(document.getElementById('{target}'), 'data-details-target')"))));
                Assert.Equal(string.Concat(Enumerable.Repeat(paragraph, 4096)),
                    JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                        await browser.InvokeScript("document.getElementById('legacy-ordinary').textContent"))));
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
                Assert.InRange(int.Parse((await browser.InvokeScript("window.oversizedDomBytes"))!), 1, 8 * 1024);
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
                var ownership = browser.PublicationOwnership;
                Assert.Equal(ownership.AdmittedRecords, ownership.RetiredRecords);
                Assert.Equal(ownership.AdmittedBytes, ownership.RetiredBytes);
            }
            finally
            {
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
                window.Close();
            }
        });
}
