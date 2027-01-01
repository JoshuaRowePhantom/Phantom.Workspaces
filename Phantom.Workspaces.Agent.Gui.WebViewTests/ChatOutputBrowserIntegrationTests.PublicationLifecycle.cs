using System.Collections.ObjectModel;
using System.Reflection;
using System.Text.Json;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("missing")]
    [InlineData("oversized")]
    public Task NativeReceiverRetirement_ReportsSynchronousCleanupErrorsAndBoundsItsActualScript(string outcome)
        => this.fixture.InvokeAsync(async () =>
        {
            var browser = new ControllableWebViewControl();
            browser.AddStartupScript("""
                window.retired = [];
                window.failRetirement = false;
                window.hostBridge = {retireGeneration: generation => {
                  if (window.failRetirement) throw new Error('original synchronous cleanup failure');
                  retired.push(generation);
                }};
                """);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.HtmlShell = "<!doctype html><html><body>Actual retirement receipt</body></html>";
            var window = CreateOffscreenWindow(browser);
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                if (outcome == "failure") await browser.InvokeScript("failRetirement = true");
                if (outcome == "missing") await browser.InvokeScript("delete hostBridge.retireGeneration");
                if (outcome == "success")
                {
                    await browser.RetireGenerationAsync("exact native generation");
                    Assert.Equal("[\"exact native generation\"]", await browser.InvokeScript("retired"));
                    Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
                }
                else
                {
                    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        browser.RetireGenerationAsync(outcome == "oversized" ? new string('\\', 100000) : "exact native generation"));
                    if (outcome == "failure")
                        Assert.Contains("original synchronous cleanup failure", error.Message, StringComparison.Ordinal);
                    Assert.Equal("[]", await browser.InvokeScript("retired"));
                    Assert.Equal(0, browser.PendingPublicationRecords);
                }
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task PersistentRegions_OversizedDecorationsAndAncestry_KeepGenerationOwnership()
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            try
            {
                var activity = new string('a', 8192) + "complete activity";
                var children = Enumerable.Range(0, 32).Select(index =>
                    new StubSubAgentDisplay($"child-{index}", $"Child {index}"))
                    .Cast<IRunningSubAgentDisplay>().ToArray();
                var parent = new StubSubAgentDisplay("parent", "Complete parent")
                {
                    RecentActivity = [new(SubAgentActivityKind.AgentText, activity)]
                };
                var ancestors = Enumerable.Range(0, 32).Select(index =>
                    new PublicationAncestor($"ancestor-{index}", new string('b', 128) + index))
                    .Cast<IRunningSubAgent>().ToArray();
                using var model = CreateModel(browser, [], subAgents: children);
                await model.HistoryLoaded;
                model.ReplaceSessionDecorations(children, ancestors, parent);
                await model.SinkPublicationsSettled;
                await model.DrainHistoryAsync();
                Assert.Equal("32", await browser.InvokeScript(
                    "document.querySelectorAll('#subagent-panel-inner .running-subagent-row').length"));
                Assert.Contains(activity, JsonSerializer.Deserialize<string>((await browser.InvokeScript(
                    "document.getElementById('parent-agent-panel-inner').textContent"))!)!, StringComparison.Ordinal);
                Assert.Equal("32", await browser.InvokeScript(
                    "document.querySelectorAll('#history-ancestor-links [data-navigate-agent-id]').length"));
                model.EnqueueSinkCommand(new("history-loading-state", ChatOutputUpdateLocation.Replace,
                    "<div id='history-loading-state'>bounded initial progress</div>"));
                await model.SinkPublicationsSettled;
                model.EnqueueSinkCommand(new("history-loading-state", ChatOutputUpdateLocation.Replace,
                    "<div id='history-loading-state'>" + activity + "</div>"));
                await model.SinkPublicationsSettled;
                model.EnqueueSinkCommand(new("history-loading-state", ChatOutputUpdateLocation.Append,
                    "<p>" + activity + "</p>"));
                await model.SinkPublicationsSettled;
                Assert.Equal(activity + activity, JsonSerializer.Deserialize<string>((await browser.InvokeScript(
                    "document.getElementById('history-loading-state').textContent"))!)!);
                Assert.Equal("true", await browser.InvokeScript("""
                    ['history-loading-state','history-navigation','history-ancestor-links',
                     'chat-history-container','running-items-container','parent-agent-panel-sentinel',
                     'subagent-panel-sentinel'].every(id =>
                       document.getElementById(id).dataset.chatGeneration ===
                       document.getElementById('chat-history-container').dataset.chatGeneration)
                    """));
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
                var oldGeneration = JsonSerializer.Deserialize<string>((await browser.InvokeScript(
                    "document.getElementById('chat-history-container').dataset.chatGeneration"))!)!;
                browser.BeginBatch();
                foreach (var command in ChatOutputDomCommands.Update("running-items-container", "append",
                    "<div id='old-persistent-stream'>" + new string('x', 128 * 1024) + "</div>", oldGeneration).Take(32))
                    browser.PostMessageToJavaScript(command);
                await browser.EndBatchAsync();
                Assert.Equal("1", await browser.InvokeScript("window.ChatDomStream.pendingCount()"));
                var successor = Guid.NewGuid().ToString("N");
                browser.PostMessageToJavaScript(ChatOutputBrowserCommands.BeginGeneration(successor));
                await browser.EndBatchAsync();
                Assert.Equal("0", await browser.InvokeScript("window.ChatDomStream.pendingCount()"));
                Assert.Equal("true", await browser.InvokeScript($$"""
                    ['history-loading-state','history-navigation','history-ancestor-links',
                     'chat-history-container','running-items-container','parent-agent-panel-sentinel',
                     'subagent-panel-sentinel'].every(id =>
                       document.getElementById(id).dataset.chatGeneration === {{JsonSerializer.Serialize(successor)}}) &&
                    !document.getElementById('old-persistent-stream').inert
                    """));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task LegacyNativeHeldReceipt_BoundsWaitingPayloadsAndPublishesEveryAcceptedCommandInOrder()
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.GetProperty("type").GetString() == "nativeBurstHeld") held.TrySetResult();
            };
            ChatOutputHtmlModel? model = null;
            try
            {
                model = CreateModel(browser, [TextItem("initial")]);
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                await browser.InvokeScript("""
                    window.holdNativeBurst = true;
                    window.burstPost = chrome.webview.postMessage.bind(chrome.webview);
                    chrome.webview.postMessage = message => {
                      const ack = typeof message === 'string' ? JSON.parse(message) : message;
                      if (ack.type === 'renderComplete' && holdNativeBurst &&
                          document.getElementById('native-burst-first')?.inert) {
                        window.holdNativeBurst = false; window.burstReceipt = message;
                        burstPost(JSON.stringify({type:'nativeBurstHeld'}));
                      } else burstPost(message);
                    };
                    """);
                model.EnqueueSinkCommand(new("running-items-container", ChatOutputUpdateLocation.Append,
                    "<div id='native-burst-first'>" + new string('b', 128 * 1024) + "</div>"));
                await held.Task.WaitAsync(TestContext.Current.CancellationToken);
                var expected = new List<string>();
                long bytes = 0;
                var activeBytes = model.PendingSinkBytes;
                for (var index = 0; index < 10; index++)
                {
                    var text = new string('c', 64 * 1024) + index;
                    var command = new SinkCommand("running-items-container", ChatOutputUpdateLocation.Append,
                        $"<p id='native-waiting-{index}'>{text}</p>");
                    if (activeBytes + bytes + command.EstimatedBytes > ChatOutputHtmlModel.PendingByteLimit) break;
                    model.EnqueueSinkCommand(command);
                    bytes += command.EstimatedBytes;
                    expected.Add(text);
                }
                var tail = model.SinkPublicationsSettled;
                Assert.False(tail.IsCompleted);
                Assert.Equal(expected.Count + 1, model.PendingSinkRecords);
                Assert.Equal(activeBytes + bytes, model.PendingSinkBytes);
                Assert.InRange(model.PendingSinkBytes, 1, ChatOutputHtmlModel.PendingByteLimit);
                Assert.Throws<InvalidOperationException>(() => model.EnqueueSinkCommand(
                    new("running-items-container", ChatOutputUpdateLocation.Append, new string('d', 64 * 1024))));
                Assert.Same(tail, model.SinkPublicationsSettled);
                await browser.InvokeScript("burstPost(burstReceipt)");
                await tail;
                Assert.Equal(0, model.PendingSinkRecords);
                Assert.Equal(0, model.PendingSinkBytes);
                var actual = JsonSerializer.Deserialize<string[]>((await browser.InvokeScript(
                    "[...document.querySelectorAll('[id^=\"native-waiting-\"]')].map(node => node.textContent)"))!)!;
                Assert.Equal(expected, actual);
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
                Assert.InRange(browser.PublicationOwnership.PeakRecords, 1, ChatOutputHtmlModel.PublicationOperationLimit);
            }
            finally
            {
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
                window.Close();
            }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task ProducerPreparation_RetiresAppliedStructuralWindowsWithoutChangingGeneration(
        bool virtualHistory, bool cancel)
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.GetProperty("type").GetString() == "producerWindowHeld") held.TrySetResult();
            };
            ChatOutputHtmlModel? model = null;
            var observedFailure = false;
            try
            {
                var history = new ObservableCollection<AgentChatHistoryItem>(
                    Enumerable.Range(0, virtualHistory ? 2001 : 1).Select(index => TextItem($"initial-{index}")));
                model = CreateModel(browser, history);
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                var generation = await browser.InvokeScript(
                    "document.getElementById('chat-history-container').dataset.chatGeneration");
                await browser.InvokeScript("""
                    window.holdProducerWindow = true;
                    window.producerAssemblyStarted = false;
                    window.producerCancel = false;
                    const producerApply = window.ChatDomStream.apply;
                    window.ChatDomStream.apply = function(command, patches) {
                      if (command.operation[0] === 'attribute-part') window.producerAssemblyStarted = true;
                      return producerApply.call(this, command, patches);
                    };
                    window.producerResourceWrites = 0;
                    const producerAttribute = Element.prototype.setAttribute;
                    Element.prototype.setAttribute = function(name, value) {
                      if (this.id === 'producer-image' && name === 'src') window.producerResourceWrites++;
                      return producerAttribute.call(this, name, value);
                    };
                    window.producerPost = chrome.webview.postMessage.bind(chrome.webview);
                    chrome.webview.postMessage = message => {
                      const ack = typeof message === 'string' ? JSON.parse(message) : message;
                      if (ack.type === 'renderComplete' && window.holdProducerWindow &&
                          document.getElementById('producer-root')?.inert &&
                          (!window.producerCancel || window.producerAssemblyStarted)) {
                        window.producerReceipt = message;
                        window.holdProducerWindow = false;
                        producerPost(JSON.stringify({type:'producerWindowHeld'}));
                      } else producerPost(message);
                    };
                    window.releaseProducerWindow = () => producerPost(window.producerReceipt);
                    """);
                if (cancel) await browser.InvokeScript("window.producerCancel = true");
                model.EnqueueSinkCommand(new("running-items-container", ChatOutputUpdateLocation.Append,
                    "<div id='producer-root'><p>" + new string('p', 128 * 1024) +
                    "</p><img id='producer-image' src='https://example.invalid/" + new string('r', 128 * 1024) +
                    "' data-details-target='&quot;" + new string('i', 128 * 1024) +
                    "&quot;' data-application-metadata='" + new string('m', 8192) + "'></div>"));
                var publication = model.SinkPublicationsSettled;
                await held.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.False(publication.IsCompleted);
                Assert.Equal("true", await browser.InvokeScript("document.getElementById('producer-root').inert"));
                Assert.Equal("1", await browser.InvokeScript("window.ChatDomStream.pendingCount()"));
                if (cancel) model.Dispose();
                if (!cancel) await browser.InvokeScript("releaseProducerWindow()");
                if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publication);
                else
                {
                    var error = await Assert.ThrowsAsync<InvalidDataException>(() => publication);
                    Assert.Contains("attribute", error.Message, StringComparison.OrdinalIgnoreCase);
                    Assert.Same(error, await Assert.ThrowsAsync<InvalidDataException>(() => model.HistoryProjectionSettled));
                    observedFailure = true;
                }
                if (cancel) await model.HistoryProjectionSettled;
                Assert.Equal("0", await browser.InvokeScript("window.ChatDomStream.pendingCount()"));
                Assert.Equal("true", await browser.InvokeScript("""
                    document.getElementById('producer-root').isConnected &&
                    !document.getElementById('producer-root').inert &&
                    !document.getElementById('producer-root').hasAttribute('data-chat-streaming') &&
                    !document.querySelector('[data-application-metadata]') &&
                    !document.getElementById('producer-image') && producerResourceWrites === 0
                    """));
                Assert.Equal(generation, await browser.InvokeScript(
                    "document.getElementById('chat-history-container').dataset.chatGeneration"));
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(browser.PublicationOwnership.AdmittedRecords, browser.PublicationOwnership.RetiredRecords);
            }
            finally
            {
                model?.Dispose();
                if (model is not null && !observedFailure) await model.HistoryProjectionSettled;
                window.Close();
            }
        });

    [Theory]
    [InlineData("applied")]
    [InlineData("failure")]
    [InlineData("navigation")]
    [InlineData("detach")]
    public Task NativeUngatedAsyncReceiver_SettlesBeforeFollowingFramesAndRetiresExactErrors(string outcome)
        => this.fixture.InvokeAsync(async () =>
        {
            var browser = new ControllableWebViewControl { EnableRenderCompletionGating = false };
            browser.AddStartupScript("""
                window.received = [];
                window.hostBridge = {receiveMessage: async message => {
                  received.push(message);
                  if (message === 'first') {
                    await new Promise((resolve, reject) => {
                      window.releaseReceiver = resolve; window.failReceiver = reject;
                      chrome.webview.postMessage(JSON.stringify({type:'asyncReceiverHeld'}));
                    });
                  }
                }};
                """);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.GetProperty("type").GetString() == "asyncReceiverHeld") held.TrySetResult();
            };
            browser.HtmlShell = "<!doctype html><html><body>Actual asynchronous receiver ordering</body></html>";
            var window = CreateOffscreenWindow(browser);
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                browser.BeginBatch();
                browser.PostMessageToJavaScript("first");
                browser.EndBatch();
                var first = browser.EndBatchAsync();
                var invocation = browser.NativeInvocationReturned;
                browser.BeginBatch();
                browser.PostMessageToJavaScript("second");
                browser.EndBatch();
                var second = browser.EndBatchAsync();
                await held.Task.WaitAsync(TestContext.Current.CancellationToken);
                await invocation.WaitAsync(TestContext.Current.CancellationToken);
                Assert.False(first.IsCompleted);
                Assert.False(second.IsCompleted);
                Assert.Equal("[\"first\"]", await browser.InvokeScript("received"));
                var active = typeof(ControllableWebViewControl).GetField("activePublication",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(browser)!;
                Assert.False((bool)active.GetType().GetProperty("RequiresAck")!.GetValue(active)!);
                if (outcome == "applied")
                {
                    await browser.InvokeScript("releaseReceiver()");
                    await first;
                    await second;
                    Assert.Equal("[\"first\",\"second\"]", await browser.InvokeScript("received"));
                }
                else if (outcome == "failure")
                {
                    await browser.InvokeScript("failReceiver(new Error('original suspended receiver failure'))");
                    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => first);
                    Assert.Contains("original suspended receiver failure", error.Message, StringComparison.Ordinal);
                    Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => second));
                    Assert.Equal("[\"first\"]", await browser.InvokeScript("received"));
                }
                else
                {
                    if (outcome == "detach") window.Close();
                    else
                    {
                        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        browser.LoadShell(browser.HtmlShell!);
                        await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                    }
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
                }
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
                Assert.Equal(browser.PublicationOwnership.AdmittedRecords, browser.PublicationOwnership.RetiredRecords);
                Assert.Equal(browser.PublicationOwnership.AdmittedBytes, browser.PublicationOwnership.RetiredBytes);
            }
            finally { window.Close(); }
        });

    private sealed class PublicationAncestor(string id, string name) : IRunningSubAgent
    {
        public string AgentId => id;
        public string DisplayName => name;
        public string Description => "";
        public AgentChatCompletionState CompletionState => AgentChatCompletionState.Running;
        public DateTime LastUpdatedAt => DateTime.UnixEpoch;
        public IReadOnlyList<IRunningSubAgent> SubAgents => [];
    }
}
