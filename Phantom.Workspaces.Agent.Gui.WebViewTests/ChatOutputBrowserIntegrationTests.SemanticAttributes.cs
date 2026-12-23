using System.Net;
using System.Reflection;
using System.Text.Json;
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
    private static (string Markdown, string Href, string Src, string Title, string Alt, string Language) SemanticMarkdown()
    {
        var href = "https://example.invalid/" + string.Concat(Enumerable.Repeat("a%20%22%5C%F0%9F%98%80", 1024));
        var src = "data:image/svg+xml," + Uri.EscapeDataString(
            "<svg xmlns='http://www.w3.org/2000/svg' width='24' height='16'><!--" +
            new string('x', 16384) + "--><rect width='24' height='16'/></svg>");
        var title = new string('x', 16384) + " \ud83d\ude00 & title \" \\ <literal>";
        var alt = new string('x', 16384) + " \ud83d\ude00 & alternative";
        var language = new string('x', 16384);
        var quoted = title.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return ($"[Complete semantic link]({href} \"{quoted}\")\n\n![{alt}]({src} \"{quoted}\")\n\n" +
            $"```{language}\nComplete semantic code.\n```\n\nComplete semantic source marker.", href, src, title, alt, language);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StructuralPublication_IncompleteOrMetadataAttribute_RetiresExactOwnerWithoutPartialResources(bool metadata)
        => this.fixture.InvokeAsync(async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(240));
            using var progress = new AgentStartupProgress();
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
            browser.AddStartupScript($$"""
                (() => {
                  const receive = window.hostBridge.receiveMessages;
                  const attribute = Element.prototype.setAttribute;
                  window.invalidSemantic = false; window.invalidResourceWrites = 0;
                  Element.prototype.setAttribute = function(name, value) {
                    if (this.id === 'invalid-semantic-image' && name === 'src') window.invalidResourceWrites++;
                    return attribute.call(this, name, value);
                  };
                  window.hostBridge.receiveMessages = function(messages) {
                    return receive.call(this, messages.map(message => {
                      const command = JSON.parse(message);
                      if (window.invalidSemantic && command.type === 'dom' &&
                          command.operation[0] === '{{(metadata ? "attribute-start" : "attribute-part")}}') {
                        window.invalidSemantic = false;
                        command.operation = {{(metadata ? "['attribute-start','data-details-target',null]" : "['attach']")}};
                      }
                      return JSON.stringify(command);
                    }));
                  };
                })();
                """);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            var failed = false;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted.WaitAsync(deadline.Token);
                model = (ChatOutputHtmlModel)typeof(AgentChatOutputControl)
                    .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                await model.HistoryLoaded.WaitAsync(deadline.Token);
                await browser.InvokeScript("window.invalidSemantic = true");
                control.UpdateContent("running-items-container", ChatOutputUpdateLocation.Append,
                    $"<div id='invalid-semantic-root'><img id='invalid-semantic-image' src='{SemanticMarkdown().Src}'></div>");
                var delivery = control.EndBatchAsync();
                control.RemoveContent("invalid-semantic-root");
                var tail = control.EndBatchAsync();
                var original = await Assert.ThrowsAsync<InvalidOperationException>(() => delivery.WaitAsync(deadline.Token));
                Assert.Contains(metadata ? "detached native semantic owner" : "semantic attribute is incomplete",
                    original.Message, StringComparison.Ordinal);
                Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => tail));
                Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => model.HistoryProjectionSettled));
                failed = true;
                Assert.Equal("true", await browser.InvokeScript("""
                    invalidResourceWrites === 0 && !document.getElementById('invalid-semantic-image') &&
                    !document.getElementById('invalid-semantic-root').inert &&
                    !document.getElementById('invalid-semantic-root').hasAttribute('data-chat-streaming')
                    """));
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
                Assert.Equal(browser.PublicationOwnership.AdmittedRecords, browser.PublicationOwnership.RetiredRecords);
                Assert.Equal(browser.PublicationOwnership.AdmittedBytes, browser.PublicationOwnership.RetiredBytes);
            }
            finally
            {
                model?.Dispose();
                if (model is not null && !failed) await model.HistoryProjectionSettled;
                window.Close();
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualHistory_LiveLongMarkdownAttributes_KeepCompleteNativeValuesInNormalAndGraphPublication(bool virtualHistory)
        => this.fixture.InvokeAsync(async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(240));
            var content = SemanticMarkdown();
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = Guid.NewGuid().ToString("N"),
                ConfiguredStore = new InMemoryAgentPersistenceStore(),
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"semantic-source","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            }).WaitAsync(deadline.Token);
            await chat.HistoryPopulated.WaitAsync(deadline.Token);
            chat.CompleteRunningItem(chat.CreateRunningItem(
                Enumerable.Range(0, virtualHistory ? 2200 : 2).Select(index => new AgentChatHistoryItem
                {
                    Role = ChatRole.User, Contents = [new TextContent($"Semantic source prefix {index}.")],
                }).ToArray()));
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
            ObserveOversizedDomInputs(browser);
            browser.AddStartupScript("""
                (() => {
                  const attribute = Element.prototype.setAttribute;
                  Element.prototype.setAttribute = function(name, value) {
                    if (this.localName === 'img' && name === 'src') this.addEventListener('load', () =>
                      chrome.webview.postMessage(JSON.stringify({type:'semanticSourceImageLoaded'})), {once:true});
                    return attribute.call(this, name, value);
                  };
                })();
                """);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var imageLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.GetProperty("type").GetString() == "semanticSourceImageLoaded")
                    imageLoaded.TrySetResult();
            };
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
                chat.CompleteRunningItem(chat.CreateRunningItem(
                    [new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent(content.Markdown)] }]));
                await model.DrainHistoryAsync().WaitAsync(deadline.Token);
                await imageLoaded.Task.WaitAsync(deadline.Token);
                await WaitForFrameSyncAsync(browser).WaitAsync(deadline.Token);
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      window.semanticSource = [...document.querySelectorAll('.chat-text')].find(row =>
                        row.textContent.includes('Complete semantic source marker.'));
                      return !!semanticSource && semanticSource.querySelector('img').naturalWidth === 24;
                    })()
                    """));
                foreach (var (selector, attribute, expected) in new[]
                {
                    ("a", "href", content.Href), ("a", "title", content.Title),
                    ("img", "src", content.Src), ("img", "alt", content.Alt), ("img", "title", content.Title),
                    ("code", "class", "language-" + content.Language),
                })
                    Assert.Equal(expected, JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                        await browser.InvokeScript($"semanticSource.querySelector('{selector}').getAttribute('{attribute}')"))));
                var inspector = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript(
                    "ChatDomStream.read(semanticSource, 'data-details-target')")))!;
                Assert.Equal(content.Markdown, Assert.IsType<TextContent>(
                    JsonSerializer.Deserialize<AIContent>(inspector, AIJsonUtilities.DefaultOptions)).Text);
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
                Assert.InRange(int.Parse((await browser.InvokeScript("window.oversizedDomBytes"))!), 1, 8 * 1024);
                Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
            }
            finally
            {
                window.Close();
                control.DataContext = null;
                if (model is not null) await model.HistoryProjectionSettled;
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StructuralPublication_LongSemanticAttributes_PreserveExactNativeSemanticsWithoutPartialActivation(bool prepared)
        => this.fixture.InvokeAsync(async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(240));
            using var progress = new AgentStartupProgress();
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
            ObserveOversizedDomInputs(browser);
            browser.AddStartupScript("""
                (() => {
                const attribute = Element.prototype.setAttribute;
                window.semanticImageWrites = 0;
                window.semanticImagePartial = false;
                Element.prototype.setAttribute = function(name, value) {
                  if (this.id === 'semantic-image' && name === 'src') {
                    window.semanticImageWrites++;
                    window.semanticImagePartial ||= !String(value).endsWith('%3C%2Fsvg%3E') ||
                      !this.hasAttribute('alt') || !this.hasAttribute('title') || !this.hasAttribute('referrerpolicy');
                    this.addEventListener('load', () => chrome.webview.postMessage(
                      JSON.stringify({type:'semanticImageLoaded', width:this.naturalWidth, height:this.naturalHeight})), {once:true});
                  }
                  return attribute.call(this, name, value);
                };
                window.semanticAttributeObserverReady = true;
                })();
                """);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var loaded = new TaskCompletionSource<(int Width, int Height)>(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.GetProperty("type").GetString() == "semanticImageLoaded")
                    loaded.TrySetResult((message.RootElement.GetProperty("width").GetInt32(),
                        message.RootElement.GetProperty("height").GetInt32()));
            };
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
                Assert.Equal("true", await browser.InvokeScript("window.semanticAttributeObserverReady === true"));
                var scalar = string.Concat(Enumerable.Repeat(new string('x', 2047) + "\ud83d\ude00<&\"\\", 16));
                var language = "x-" + string.Join('-', Enumerable.Repeat("phantom", 4096));
                var href = "https://example.invalid/" + string.Concat(Enumerable.Repeat("a%20%22%5C%F0%9F%98%80", 2048));
                var svg = "<svg xmlns='http://www.w3.org/2000/svg' width='24' height='16'><!--" +
                    scalar.Replace("--", "", StringComparison.Ordinal) + "--><rect width='24' height='16'/></svg>";
                var src = "data:image/svg+xml," + Uri.EscapeDataString(svg);
                var html = $$"""
                    <div id="semantic-owner">
                      <a id="semantic-link" href="{{WebUtility.HtmlEncode(href)}}" title="{{WebUtility.HtmlEncode(scalar)}}"
                        class="{{WebUtility.HtmlEncode(scalar)}}" aria-label="{{WebUtility.HtmlEncode(scalar)}}"
                        aria-roledescription="{{WebUtility.HtmlEncode(scalar)}}">Complete native link</a>
                      <img id="semantic-image" src="{{WebUtility.HtmlEncode(src)}}" alt="{{WebUtility.HtmlEncode(scalar)}}"
                        title="{{WebUtility.HtmlEncode(scalar)}}" referrerpolicy="no-referrer">
                      <p id="semantic-lang" lang="{{language}}">Complete language content.</p>
                      <svg><a id="semantic-svg-link" xlink:href="{{WebUtility.HtmlEncode(href)}}" xml:lang="{{language}}">Native SVG link</a></svg>
                    </div>
                    """;
                if (prepared)
                {
                    var action = await Task.Run(() => control.PrepareUpdateContent(
                        "running-items-container", ChatOutputUpdateLocation.Append, html), deadline.Token);
                    action();
                }
                else control.UpdateContent("running-items-container", ChatOutputUpdateLocation.Append, html);
                await control.EndBatchAsync().WaitAsync(deadline.Token);
                Assert.Equal((24, 16), await loaded.Task.WaitAsync(deadline.Token));
                foreach (var (id, name, expected) in new[]
                {
                    ("semantic-link", "href", href), ("semantic-link", "title", scalar),
                    ("semantic-link", "class", scalar), ("semantic-link", "aria-label", scalar),
                    ("semantic-link", "aria-roledescription", scalar),
                    ("semantic-image", "src", src), ("semantic-image", "alt", scalar),
                    ("semantic-image", "title", scalar), ("semantic-lang", "lang", language),
                    ("semantic-svg-link", "xlink:href", href), ("semantic-svg-link", "xml:lang", language),
                })
                {
                    Assert.Equal(expected, JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                        await browser.InvokeScript($"document.getElementById('{id}').getAttribute('{name}')"))));
                }
                Assert.Equal(href, JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                    await browser.InvokeScript("document.getElementById('semantic-link').href"))));
                Assert.Equal(src, JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                    await browser.InvokeScript("document.getElementById('semantic-image').src"))));
                Assert.Equal(scalar, JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                    await browser.InvokeScript("document.getElementById('semantic-link').title"))));
                Assert.Equal(scalar, JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                    await browser.InvokeScript("document.getElementById('semantic-image').alt"))));
                Assert.Equal(scalar, JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                    await browser.InvokeScript("document.getElementById('semantic-link').className"))));
                Assert.Equal(scalar, JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                    await browser.InvokeScript("document.getElementById('semantic-link').ariaLabel"))));
                Assert.Equal(scalar, JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                    await browser.InvokeScript("document.getElementById('semantic-link').ariaRoleDescription"))));
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      const link = document.getElementById('semantic-svg-link');
                      return link.getAttributeNodeNS('http://www.w3.org/1999/xlink','href').name === 'xlink:href' &&
                        link.href.baseVal === link.getAttributeNS('http://www.w3.org/1999/xlink','href') &&
                        link.getAttributeNodeNS('http://www.w3.org/XML/1998/namespace','lang').name === 'xml:lang' &&
                        semanticImageWrites === 1 && !semanticImagePartial;
                    })()
                    """));
                var copied = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript("""
                    (() => {
                      const range = document.createRange(); range.selectNode(document.getElementById('semantic-owner'));
                      const copy = document.createElement('div'); copy.append(range.cloneContents()); return copy.innerHTML;
                    })()
                    """)))!;
                using var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(copied);
                Assert.Equal(href, document.GetElementById("semantic-link")!.GetAttribute("href"));
                Assert.Equal(src, document.GetElementById("semantic-image")!.GetAttribute("src"));
                Assert.Equal(scalar, document.GetElementById("semantic-image")!.GetAttribute("alt"));
                using var writes = JsonDocument.Parse(JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                    await browser.InvokeScript("JSON.stringify(window.oversizedAtomicAttributeWrites)")))!);
                Assert.Equal(11, writes.RootElement.GetArrayLength());
                Assert.All(writes.RootElement.EnumerateArray(), write => Assert.False(write.GetProperty("connected").GetBoolean()));
                control.UpdateContent("running-items-container", ChatOutputUpdateLocation.Append, $$"""
                    <details class="chat-tool-result" id="semantic-tool" data-chat-occurrence="semantic-tool"
                      data-chat-generation="{{model.GenerationId}}" data-chat-payload-revision="0">
                      <summary>Original tool</summary><pre class="chat-collapsible-body">Original body</pre>
                    </details>
                    """);
                await control.EndBatchAsync().WaitAsync(deadline.Token);
                var bodyHtml = $"<a id='semantic-patch-leaf' href='{WebUtility.HtmlEncode(href)}' title='{WebUtility.HtmlEncode(scalar)}'>Complete patched body.</a>";
                var inspector = JsonSerializer.Serialize(new { complete = scalar });
                control.PatchToolContent(new("semantic-tool", "semantic-tool", 1, "<span>First summary</span>", bodyHtml, inspector));
                await control.EndBatchAsync().WaitAsync(deadline.Token);
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      window.semanticPatchLeaf = document.getElementById('semantic-patch-leaf');
                      return semanticPatchLeaf.textContent === 'Complete patched body.';
                    })()
                    """));
                control.PatchToolContent(new("semantic-tool", "semantic-tool", 2, "<span>Second summary</span>", bodyHtml, inspector));
                await control.EndBatchAsync().WaitAsync(deadline.Token);
                Assert.Equal("true", await browser.InvokeScript("""
                    semanticPatchLeaf === document.getElementById('semantic-patch-leaf') &&
                    document.getElementById('semantic-tool').getAttribute('data-chat-payload-revision') === '2' &&
                    oversizedAtomicAttributeWrites.length === 13
                    """));
                Assert.Equal(inspector, JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript(
                    "ChatDomStream.read(document.getElementById('semantic-tool'), 'data-details-target')"))));
                control.UpdateContent("semantic-owner", ChatOutputUpdateLocation.Replace, html);
                await control.EndBatchAsync().WaitAsync(deadline.Token);
                Assert.Equal("true", await browser.InvokeScript("""
                    semanticImageWrites === 2 && !semanticImagePartial && oversizedAtomicAttributeWrites.length === 24
                    """));
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
                Assert.InRange(int.Parse((await browser.InvokeScript("window.oversizedDomBytes"))!), 1, 8 * 1024);
                Assert.True(int.Parse((await browser.InvokeScript("window.oversizedAtomicAttributeBytes"))!) > 8 * 1024);
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
                Assert.Equal(browser.PublicationOwnership.AdmittedRecords, browser.PublicationOwnership.RetiredRecords);
                Assert.Equal(browser.PublicationOwnership.AdmittedBytes, browser.PublicationOwnership.RetiredBytes);
            }
            finally
            {
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
                window.Close();
            }
        });
}
