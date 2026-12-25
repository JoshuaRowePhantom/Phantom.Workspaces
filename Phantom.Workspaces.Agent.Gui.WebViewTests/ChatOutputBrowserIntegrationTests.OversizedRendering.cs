using System.Text.Json;
using System.Text;
using System.Collections.ObjectModel;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    private static void ObserveOversizedDomInputs(ControllableWebViewControl browser)
        => browser.AddStartupScript("""
            (() => {
            window.oversizedDomBytes = 0;
            window.oversizedDomCharacters = 0;
            window.oversizedParsedNodes = 0;
            window.oversizedAtomicAttributeBytes = 0;
            window.oversizedAtomicAttributeWrites = [];
            window.oversizedHostNavigationReads = 0;
            const bounds = Element.prototype.getBoundingClientRect;
            Element.prototype.getBoundingClientRect = function() {
              if (window.oversizedApplying && this.id === 'history-navigation')
                window.oversizedHostNavigationReads++;
              return bounds.call(this);
            };
            const receive = window.hostBridge.receiveMessages;
            window.hostBridge.receiveMessages = async function(messages) {
              window.oversizedApplying = true;
              try { return await receive.call(this, messages); }
              finally { window.oversizedApplying = false; }
            };
            function recordOrdinaryDomInput(value) {
              window.oversizedDomCharacters = Math.max(window.oversizedDomCharacters, String(value).length);
              window.oversizedDomBytes = Math.max(window.oversizedDomBytes, new TextEncoder().encode(String(value)).length);
            }
            function recordParsedNodes(root) {
              const walker = document.createTreeWalker(root, NodeFilter.SHOW_ALL);
              let count = 0;
              while (walker.nextNode()) count++;
              window.oversizedParsedNodes = Math.max(window.oversizedParsedNodes, count);
            }
            const fragment = Range.prototype.createContextualFragment;
            Range.prototype.createContextualFragment = function(value) {
              recordOrdinaryDomInput(value);
              const result = fragment.call(this, value);
              recordParsedNodes(result);
              return result;
            };
            const comment = Document.prototype.createComment;
            Document.prototype.createComment = function(value) {
              recordOrdinaryDomInput(value); return comment.call(this, value);
            };
            for (const [prototype, name] of [[Node.prototype, 'textContent'], [CharacterData.prototype, 'data']]) {
              const property = Object.getOwnPropertyDescriptor(prototype, name);
              Object.defineProperty(prototype, name, {...property, set(value) {
                recordOrdinaryDomInput(value); return property.set.call(this, value);
              }});
            }
            for (const name of ['innerHTML', 'outerHTML']) {
              const property = Object.getOwnPropertyDescriptor(Element.prototype, name);
              Object.defineProperty(Element.prototype, name, {...property, set(value) {
                recordOrdinaryDomInput(value);
                const result = property.set.call(this, value);
                if (name === 'innerHTML') recordParsedNodes(this.content || this);
                return result;
              }});
            }
            const insert = Element.prototype.insertAdjacentHTML;
            Element.prototype.insertAdjacentHTML = function(position, html) {
              recordOrdinaryDomInput(html); return insert.call(this, position, html);
            };
            const attribute = Element.prototype.setAttribute;
            const attributeNS = Element.prototype.setAttributeNS;
            function recordAttribute(node, name, value, namespace) {
              const bytes = new TextEncoder().encode(String(value)).length;
              const semantic = ['title','alt','class','lang','aria-label','aria-roledescription','xml:lang'].includes(name) ||
                name === 'href' && ['a','area'].includes(node.localName) ||
                name === 'src' && node.localName === 'img' ||
                name === 'xlink:href' && node.namespaceURI === 'http://www.w3.org/2000/svg' &&
                  namespace === 'http://www.w3.org/1999/xlink';
              if (bytes > 8192 && semantic) {
                window.oversizedAtomicAttributeBytes = Math.max(window.oversizedAtomicAttributeBytes, bytes);
                window.oversizedAtomicAttributeWrites.push({
                  id:node.id, name, namespace:namespace || null, length:String(value).length, connected:node.isConnected
                });
              } else recordOrdinaryDomInput(value);
            }
            Element.prototype.setAttribute = function(name, value) {
              recordAttribute(this, name, value, null); return attribute.call(this, name, value);
            };
            Element.prototype.setAttributeNS = function(namespace, name, value) {
              recordAttribute(this, name, value, namespace); return attributeNS.call(this, namespace, name, value);
            };
            const textNode = Document.prototype.createTextNode;
            Document.prototype.createTextNode = function(value) {
              recordOrdinaryDomInput(value); return textNode.call(this, value);
            };
            })();
            """);

    [Theory]
    [InlineData(33)]
    [InlineData(66)]
    public Task ShortDenseOrdinaryHtml_ActualNativeParserKeepsStrictBoundsAndCompleteNodes(int count)
        => this.fixture.InvokeAsync(async () =>
        {
            var browser = new ControllableWebViewControl();
            ObserveOversizedDomInputs(browser);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(browser);
            try
            {
                window.Show();
                browser.HtmlShell = ShellHtml;
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                var sink = new BrowserSink(browser);
                browser.BeginBatch();
                foreach (var mutation in sink.PrepareUpdateParts("running-items-container",
                    ChatOutputUpdateLocation.Append, string.Concat(Enumerable.Repeat("<br>", count))))
                    mutation.Apply();
                await browser.EndBatchAsync();
                Assert.Equal(count.ToString(), await browser.InvokeScript(
                    "document.querySelectorAll('#running-items-container > br').length"));
                var characters = int.Parse((await browser.InvokeScript("window.oversizedDomCharacters"))!);
                var nodes = int.Parse((await browser.InvokeScript("window.oversizedParsedNodes"))!);
                Assert.InRange(characters, 1, 2048);
                Assert.InRange(nodes, 1, 32);
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
                this.output.WriteLine($"N={count}; actualNativeDomUtf16Maximum={characters}; " +
                    $"actualNativeFragmentNodesMaximum={nodes}; actualNativeScriptBytesMaximum={browser.MaximumNativeScriptBytes}");
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task ActualHistory_OversizedOrdinaryRendering_BoundsNativeScriptsAndDomInputs_NormalHistory()
        => this.OversizedOrdinaryRenderingAsync(false);

    [Fact]
    public Task ActualHistory_OversizedOrdinaryRendering_BoundsNativeScriptsAndDomInputs_VirtualHistory()
        => this.OversizedOrdinaryRenderingAsync(true);

    private Task OversizedOrdinaryRenderingAsync(bool virtualHistory)
        => this.fixture.InvokeAsync(async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(240));
            var phase = "creating actual source";
            using var expired = deadline.Token.Register(() =>
                this.output.WriteLine($"OVERSIZED original 240s deadline expired: {phase}"));
            const int paragraphs = 16384;
            var paragraph = "Escaped ordinary \"text\" & <not-html> \\ \ud83d\ude00 \ud801\udc37 **strong** &amp; `code`.\n\n";
            var text = "# Complete oversized ordinary content\n\n" +
                string.Concat(Enumerable.Repeat(paragraph, paragraphs)) +
                "| first | second |\n| --- | --- |\n| a &amp; b | **table** |\n\n" +
                "```html\n<script>window.oversizedAttack = true</script>\n```\n\n" +
                "<img src=x onerror=\"window.oversizedAttack = true\">\n\nComplete final sentinel.";
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = Guid.NewGuid().ToString("N"),
                ConfiguredStore = new InMemoryAgentPersistenceStore(),
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"bounded-ordinary","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            }).WaitAsync(deadline.Token);
            phase = "source population";
            await chat.HistoryPopulated.WaitAsync(deadline.Token);
            phase = "publishing completed running item";
            chat.CompleteRunningItem(chat.CreateRunningItem(
                Enumerable.Range(0, virtualHistory ? 2200 : 2).Select(index => new AgentChatHistoryItem
                {
                    Role = ChatRole.User,
                    Contents = [new TextContent(index == (virtualHistory ? 2199 : 1) ? text : $"Ordinary prefix {index}.")],
                }).ToArray()));
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(control)!;
            ObserveOversizedDomInputs(browser);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var nativeFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void ReadFailure(object? sender, string body)
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.TryGetProperty("type", out var type) &&
                    type.GetString() is "error" or "renderFailed")
                    nativeFailure.TrySetException(new InvalidOperationException(body));
            }
            browser.JavaScriptMessageReceived += ReadFailure;
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            try
            {
                phase = "initial native ready";
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                phase = "native ready owner";
                await control.BrowserReadyCompleted.WaitAsync(deadline.Token);
                model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(control));
                var owner = model.HistoryProjectionSettled;
                async Task ObserveAsync(Task work)
                {
                    var completed = await Task.WhenAny(work, owner, nativeFailure.Task).WaitAsync(deadline.Token);
                    await completed;
                    if (!ReferenceEquals(completed, work))
                        throw new InvalidOperationException("The original output owner retired before " + phase);
                }
                phase = "initial source publication";
                await ObserveAsync(model.InitialDisplayReady);
                phase = "source EOF";
                await ObserveAsync(model.DisplayHistoryHydrated);
                phase = "complete source history";
                await ObserveAsync(model.HistoryLoaded);
                phase = "history publication drain";
                await model.DrainHistoryAsync().WaitAsync(deadline.Token);
                phase = "native frame observation";
                await WaitForFrameSyncAsync(browser).WaitAsync(deadline.Token);
                phase = "complete native content and actions";
                Assert.Equal("0", await browser.InvokeScript("window.oversizedHostNavigationReads"));
                var check = await browser.InvokeScript($$"""
                    (() => {
                      const row = [...document.querySelectorAll('.chat-text')].find(x =>
                        x.textContent.includes('Complete final sentinel.'));
                      window.oversizedRow = row;
                      return !!row && row.querySelectorAll('strong').length === {{paragraphs + 1}} &&
                        row.querySelectorAll('table tbody tr').length === 1 &&
                        row.querySelector('pre code').textContent.includes('<script>window.oversizedAttack = true</script>') &&
                        !row.querySelector('script, img') && window.oversizedAttack !== true;
                    })()
                    """);
                Assert.True(check == "true", check);
                var action = await browser.InvokeScript("""
                    (() => {
                      Object.defineProperty(navigator, 'clipboard', {configurable:true, value:{
                        writeText:text => { window.oversizedCopied = text;
                          return Promise.resolve(); }
                      }});
                      const row = window.oversizedRow, message = row.closest('.chat-message');
                      const inspect = message.querySelector('.inspect-gutter-btn'), copy = row.querySelector('.copy-gutter-btn');
                      if (!inspect || !copy || message.dataset.messageInspectTarget !== row.id) return false;
                      copy.click();
                      return window.find('Complete final sentinel.');
                    })()
                    """);
                Assert.Equal("true", action);
                var inspector = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript(
                    "ChatDomStream.read(window.oversizedRow, 'data-details-target')")))!;
                var complete = Assert.IsType<TextContent>(JsonSerializer.Deserialize<AIContent>(
                    inspector, AIJsonUtilities.DefaultOptions));
                Assert.Equal(text, complete.Text);
                using var reference = new HtmlParser().ParseDocument(
                    ChatOutputHtmlRenderer.RenderContent("reference", new TextContent(text), false, false)!);
                Assert.Equal(reference.QuerySelector(".chat-text")!.TextContent,
                    JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                        await browser.InvokeScript("window.oversizedCopied"))));
                phase = "complete history search";
                Assert.Equal(virtualHistory ? 2199 : 1,
                    await model.FindHistoryAsync("Complete final sentinel.", 0).WaitAsync(deadline.Token));
                phase = "post-action source and native retirement";
                await ObserveAsync(model.DrainHistoryAsync());
                await WaitForFrameSyncAsync(browser).WaitAsync(deadline.Token);
                phase = "native byte and ownership assertions";
                var scriptBytes = (long)typeof(ControllableWebViewControl)
                    .GetProperty("MaximumNativeScriptBytes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(browser)!;
                Assert.InRange(scriptBytes, 1, 64 * 1024);
                Assert.InRange(int.Parse((await browser.InvokeScript("window.oversizedDomBytes"))!), 1, 8 * 1024);
                Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
                Assert.InRange(model.MaximumUiBytes, 0, 64 * 1024);
                var ownership = browser.PublicationOwnership;
                Assert.True(ownership.AdmittedBytes > 4 * 1024 * 1024);
                Assert.InRange(ownership.PeakBytes, 1, 4 * 1024 * 1024);
                Assert.Equal(0, ownership.Records);
                Assert.Equal(0, ownership.Bytes);
            }
            finally
            {
                this.output.WriteLine($"OVERSIZED exiting primary phase: {phase}");
                this.output.WriteLine($"OVERSIZED original native ownership: {browser.PublicationOwnership}");
                this.output.WriteLine($"OVERSIZED original output ownership: {model?.Ownership}");
                browser.JavaScriptMessageReceived -= ReadFailure;
                window.Close();
                control.DataContext = null;
                if (model is not null) await model.HistoryProjectionSettled;
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OversizedOrdinaryMutation_RetainsUntouchedNativeSelectionFocusAndReadingPosition(bool replace)
        => this.fixture.InvokeAsync(async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(240));
            var source = new ObservableCollection<AgentChatHistoryItem>(
                Enumerable.Range(0, 41).Select(index => new AgentChatHistoryItem
                {
                    Role = ChatRole.User,
                    Contents = [new TextContent($"Untouched reader {index}: original ordinary paragraph and complete selection endpoints.")],
                }));
            var (browser, window) = await ShowReadyBrowserAsync();
            using var model = CreateModel(browser, source, automaticScroll: true);
            try
            {
                await model.HistoryLoaded.WaitAsync(deadline.Token);
                await WaitForFrameSyncAsync(browser).WaitAsync(deadline.Token);
                var readerId = model.HistorySlots[20].Model.ElementId;
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const row = document.getElementById({{JsonSerializer.Serialize(readerId)}});
                      const paragraph = row.querySelector('.chat-text p'), text = paragraph.firstChild;
                      paragraph.tabIndex = 0;
                      paragraph.focus({preventScroll:true});
                      window.scrollBy(0, paragraph.getBoundingClientRect().top - 180);
                      window.oversizedReader = {row, paragraph, text};
                      getSelection().setBaseAndExtent(text, 12, text, 2);
                      return Math.abs(paragraph.getBoundingClientRect().top - 180) < 1;
                    })()
                    """));
                await WaitForFrameSyncAsync(browser).WaitAsync(deadline.Token);
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      const saved = window.oversizedReader;
                      saved.top = saved.paragraph.getBoundingClientRect().top;
                      saved.scroll = scrollY;
                      return Math.abs(saved.top - 180) < 1;
                    })()
                    """));
                var text = "# Complete changed ordinary content\n\n" + string.Concat(Enumerable.Repeat(
                    "Escaped ordinary \"text\" & <not-html> \\ \ud83d\ude00 \ud801\udc37 **strong** &amp; `code`.\n\n",
                    16384)) + SemanticMarkdown().Markdown + "\n\nComplete changed ordinary sentinel.";
                var changed = new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent(text)] };
                if (replace) source[^1] = changed;
                else source.Add(changed);
                var drained = model.DrainHistoryAsync();
                var completed = await Task.WhenAny(drained, model.HistoryProjectionSettled).WaitAsync(deadline.Token);
                await completed;
                Assert.Same(drained, completed);
                await WaitForFrameSyncAsync(browser).WaitAsync(deadline.Token);
                var retained = await browser.InvokeScript("""
                    (() => {
                      const saved = window.oversizedReader, selection = getSelection();
                      const checks = {
                        row:saved.row === document.getElementById(saved.row.id),
                        text:saved.text.isConnected && saved.paragraph.contains(saved.text),
                        anchor:selection.anchorNode === saved.text && selection.anchorOffset === 12,
                        focus:selection.focusNode === saved.text && selection.focusOffset === 2,
                        active:document.activeElement === saved.paragraph,
                        top:Math.abs(saved.paragraph.getBoundingClientRect().top - saved.top) < 1,
                        scroll:Math.abs(scrollY - saved.scroll) < 1
                      };
                      return Object.values(checks).every(Boolean) ? true : {checks,
                        top:saved.paragraph.getBoundingClientRect().top, saved:saved.top, scroll:scrollY};
                    })()
                    """);
                Assert.True(retained == "true", retained);
                var changedId = model.HistorySlots[^1].Model.ElementId;
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const row = document.getElementById({{JsonSerializer.Serialize(changedId)}});
                      window.changedOrdinary = row.querySelector('.chat-text');
                      return changedOrdinary.querySelectorAll('strong').length === 16384 &&
                        changedOrdinary.textContent.endsWith('Complete changed ordinary sentinel.');
                    })()
                    """));
                var inspector = JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                    await browser.InvokeScript("ChatDomStream.read(changedOrdinary, 'data-details-target')")))!;
                Assert.Equal(text, Assert.IsType<TextContent>(
                    JsonSerializer.Deserialize<AIContent>(inspector, AIJsonUtilities.DefaultOptions)).Text);
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      Object.defineProperty(navigator, 'clipboard', {configurable:true, value:{
                        writeText:text => { window.changedOrdinaryCopy = text; return Promise.resolve(); }
                      }});
                      changedOrdinary.querySelector('.copy-gutter-btn').click();
                      return window.find('Complete changed ordinary sentinel.');
                    })()
                    """));
                using var expected = new HtmlParser().ParseDocument(
                    ChatOutputHtmlRenderer.RenderContent("reference", new TextContent(text), false, false)!);
                Assert.Equal(expected.QuerySelector(".chat-text")!.TextContent,
                    JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript("changedOrdinaryCopy"))));
                Assert.Equal(JsonSerializer.Serialize("Complete changed ordinary sentinel."),
                    await browser.InvokeScript("getSelection().toString()"));
                Assert.Equal("true", await browser.InvokeScript(
                    "getSelection().anchorNode.parentElement.closest('.chat-text') === changedOrdinary"));
                await model.DrainHistoryAsync().WaitAsync(deadline.Token);
                await WaitForFrameSyncAsync(browser).WaitAsync(deadline.Token);
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
            }
            finally
            {
                window.Close();
                model.Dispose();
                await model.HistoryProjectionSettled;
            }
        });

    [Fact]
    public Task OversizedOrdinaryInspector_ActualNativeActionDeliversTheCompleteOriginalOwnerPayload()
        => this.fixture.InvokeAsync(async () =>
        {
            var text = string.Concat(Enumerable.Repeat("Complete \"inspector\" & <source> \ud83d\ude00;\n", 4096));
            var (browser, window) = await ShowReadyBrowserAsync();
            using var model = CreateModel(browser, [TextItem(text)]);
            var inspected = new TaskCompletionSource<(string Id, string Json)>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Read(object? sender, string body)
            {
                using var message = JsonDocument.Parse(body);
                var root = message.RootElement;
                if (root.TryGetProperty("type", out var type) && type.GetString() == "inspect")
                    inspected.TrySetResult((root.GetProperty("contentId").GetString()!, root.GetProperty("contentJson").GetString()!));
            }
            browser.JavaScriptMessageReceived += Read;
            try
            {
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                await WaitForFrameSyncAsync(browser);
                var owner = Assert.Single(model.HistorySlots).Model.ElementId + "-0";
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const row = document.getElementById('{{owner}}'), message = row.closest('.chat-message');
                      const button = message.querySelector('.inspect-gutter-btn');
                      if (!button || message.dataset.messageInspectTarget !== row.id) return false;
                      button.focus(); button.click();
                      return document.activeElement === button;
                    })()
                    """));
                var receipt = await inspected.Task;
                Assert.Equal(owner, receipt.Id);
                Assert.Equal(text, Assert.IsType<TextContent>(JsonSerializer.Deserialize<AIContent>(
                    receipt.Json, AIJsonUtilities.DefaultOptions)).Text);
            }
            finally
            {
                browser.JavaScriptMessageReceived -= Read;
                model.Dispose();
                await model.HistoryProjectionSettled;
                window.Close();
            }
        });
}
