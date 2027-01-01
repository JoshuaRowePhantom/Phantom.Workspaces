using System.Collections.ObjectModel;
using System.Text.Json;
using System.Threading.Channels;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Fact]
    public Task NativeSplitPublication_PartialFailureRetiresEveryAdmittedSiblingWithTheOriginalError()
        => this.fixture.InvokeAsync(async () =>
        {
            var browser = new ControllableWebViewControl();
            browser.AddStartupScript("""
                window.received = [];
                window.retiredFrame = [];
                window.hostBridge = {receiveMessage: message => {
                  received.push(message);
                  if (received.length === 2) throw new Error('original split publication failure');
                }, publicationFailed: messages => {window.retiredFrame = messages;}};
                """);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.HtmlShell = "<!doctype html><html><body>Actual split publication failure</body></html>";
            var window = CreateOffscreenWindow(browser);
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                var messages = Enumerable.Range(0, 40).Select(index => $"{index}:" + new string('x', 16000)).ToArray();
                var frames = ControllableWebViewControl.PartitionMessages(messages);
                Assert.True(frames.Count > 1);
                browser.BeginBatch();
                foreach (var message in messages) browser.PostMessageToJavaScript(message);
                var completion = browser.EndBatchAsync();
                var original = await Assert.ThrowsAsync<InvalidOperationException>(() => completion);
                Assert.Contains("original split publication failure", original.Message, StringComparison.Ordinal);
                Assert.Equal(frames.Count, completion.Exception!.InnerExceptions.Count);
                Assert.All(completion.Exception.InnerExceptions, error => Assert.Same(original, error));
                Assert.Equal(JsonSerializer.Serialize(messages.Take(2)), await browser.InvokeScript("received"));
                Assert.Equal(JsonSerializer.Serialize(frames[0]), await browser.InvokeScript("retiredFrame"));
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
                var ownership = browser.PublicationOwnership;
                Assert.Equal(messages.Length, ownership.AdmittedRecords);
                Assert.Equal(ownership.AdmittedRecords, ownership.RetiredRecords);
                Assert.Equal(ownership.AdmittedBytes, ownership.RetiredBytes);
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
                browser.BeginBatch();
                browser.PostMessageToJavaScript("must not escape the failed generation");
                Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(browser.EndBatchAsync));
                Assert.Equal(ownership, browser.PublicationOwnership);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NativeSplitPublication_NavigationOrDetachCancelsEveryAdmittedSibling(bool detach)
        => this.fixture.InvokeAsync(async () =>
        {
            var browser = new ControllableWebViewControl();
            browser.AddStartupScript("""
                window.received = [];
                window.hostBridge = {receiveMessage: message => received.push(message)};
                const originalPost = chrome.webview.postMessage.bind(chrome.webview);
                chrome.webview.postMessage = message => {
                  const ack = typeof message === 'string' ? JSON.parse(message) : message;
                  originalPost(ack.type === 'renderComplete'
                    ? JSON.stringify({...ack, type:'siblingReceiptHeld'}) : message);
                };
                """);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.GetProperty("type").GetString() == "siblingReceiptHeld")
                    held.TrySetResult();
            };
            browser.HtmlShell = "<!doctype html><html><body>Actual split publication retirement</body></html>";
            var window = CreateOffscreenWindow(browser);
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                var messages = Enumerable.Range(0, 40).Select(index => $"{index}:" + new string('x', 16000)).ToArray();
                Assert.True(ControllableWebViewControl.PartitionMessages(messages).Count > 1);
                browser.BeginBatch();
                foreach (var message in messages) browser.PostMessageToJavaScript(message);
                var completion = browser.EndBatchAsync();
                await held.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.False(completion.IsCompleted);
                Assert.Equal(messages.Length, browser.PendingPublicationRecords);
                if (detach) window.Close();
                else
                {
                    ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    browser.LoadShell(browser.HtmlShell!);
                    await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                }
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
                var ownership = browser.PublicationOwnership;
                Assert.Equal(messages.Length, ownership.AdmittedRecords);
                Assert.Equal(ownership.AdmittedRecords, ownership.RetiredRecords);
                Assert.Equal(ownership.AdmittedBytes, ownership.RetiredBytes);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NativeAutomaticPublication_PreservesTheConfiguredReceiptPolicy(bool gating)
        => this.fixture.InvokeAsync(async () =>
        {
            var browser = new ControllableWebViewControl { EnableRenderCompletionGating = gating };
            browser.AddStartupScript("""
                const originalPost = chrome.webview.postMessage.bind(chrome.webview);
                window.hostBridge = {receiveMessage: message => {
                  window.received = message;
                  originalPost(JSON.stringify({type:'automaticPublicationReceived'}));
                }};
                chrome.webview.postMessage = message => {
                  const ack = typeof message === 'string' ? JSON.parse(message) : message;
                  if (ack.type !== 'renderComplete') { originalPost(message); return; }
                  window.automaticPublicationAck = message;
                  originalPost(JSON.stringify({type:'automaticPublicationHeld'}));
                };
                window.releaseAutomaticPublication = () => originalPost(window.automaticPublicationAck);
                """);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                switch (message.RootElement.GetProperty("type").GetString())
                {
                    case "automaticPublicationReceived": received.TrySetResult(); break;
                    case "automaticPublicationHeld": held.TrySetResult(); break;
                }
            };
            browser.HtmlShell = "<!doctype html><html><body>Actual automatic publication policy</body></html>";
            var window = CreateOffscreenWindow(browser);
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                browser.BeginBatch();
                browser.PostMessageToJavaScript("exact automatic owner");
                browser.EndBatch();
                var completion = browser.EndBatchAsync();
                await received.Task.WaitAsync(TestContext.Current.CancellationToken);
                var active = typeof(ControllableWebViewControl)
                    .GetField("activePublication", System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.NonPublic)!.GetValue(browser);
                var requiresAck = active is not null &&
                    (bool)active.GetType().GetProperty("RequiresAck")!.GetValue(active)!;
                Assert.Equal(gating, requiresAck);
                if (gating)
                {
                    await held.Task.WaitAsync(TestContext.Current.CancellationToken);
                    Assert.False(completion.IsCompleted);
                    await browser.InvokeScript("releaseAutomaticPublication()");
                }
                await completion.WaitAsync(TestContext.Current.CancellationToken);
                Assert.Equal("\"exact automatic owner\"", await browser.InvokeScript("received"));
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task NativeReadback_AwaitsActualQueuedPanelRemovalReceipt()
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            try
            {
                var children = new ObservableCollection<IRunningSubAgentDisplay>();
                Task? preceding = null;
                var removalAdmitted = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var model = CreateModel(browser, [], subAgents: children, publicationAdmitted: receipt =>
                {
                    if (preceding is not null && !ReferenceEquals(receipt, preceding))
                        removalAdmitted.TrySetResult(receipt);
                });
                await model.HistoryLoaded;
                var child = new StubSubAgentDisplay("receipt-child", "Receipt child");
                children.Add(child);
                await model.DrainHistoryAsync();
                await browser.EndBatchAsync();
                Assert.Contains("Receipt child", await browser.InvokeScript(
                    "document.getElementById('subagent-panel-inner').textContent"), StringComparison.Ordinal);

                var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                browser.JavaScriptMessageReceived += (_, body) =>
                {
                    using var message = JsonDocument.Parse(body);
                    if (message.RootElement.GetProperty("type").GetString() == "panelReceiptHeld")
                        held.TrySetResult();
                };
                await browser.InvokeScript("""
                    window.panelSentinel = document.getElementById('subagent-panel-sentinel');
                    window.panelReadbackRan = false;
                    window.holdPanelReceipt = true;
                    const postPanelReceipt = chrome.webview.postMessage.bind(chrome.webview);
                    window.releasePanelReceipt = () => {
                      window.holdPanelReceipt = false;
                      postPanelReceipt(window.heldPanelReceipt);
                    };
                    chrome.webview.postMessage = message => {
                      const ack = typeof message === 'string' ? JSON.parse(message) : message;
                      if (window.holdPanelReceipt && ack.type === 'renderComplete') {
                        window.heldPanelReceipt = message;
                        postPanelReceipt(JSON.stringify({type:'panelReceiptHeld'}));
                      } else { postPanelReceipt(message); }
                    };
                    """);
                browser.EnableRenderCompletionGating = true;
                browser.BeginBatch();
                browser.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "parent-agent-panel-inner", "append", "<span>Owned publication barrier</span>"));
                preceding = browser.EndBatchAsync();
                await held.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.False(preceding.IsCompleted);
                var frameSync = WaitForFrameSyncAsync(browser);
                Assert.False(frameSync.IsCompleted);

                child.Complete();
                var readback = EvalAsync(browser, """
                    (() => {
                      window.panelReadbackRan = true;
                      return (document.getElementById('subagent-panel-sentinel') === window.panelSentinel &&
                        document.getElementById('subagent-panel-inner') === null).toString();
                    })()
                    """);
                var removal = await removalAdmitted.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.False(removal.IsCompleted);
                Assert.Equal("false", await browser.InvokeScript("window.panelReadbackRan"));
                Assert.False(readback.IsCompleted);
                Assert.Equal(2, browser.PendingPublicationRecords);
                await WaitForHeldPublicationFrameAsync(browser, preceding);
                Assert.False(frameSync.IsCompleted);
                Assert.False(readback.IsCompleted);
                Assert.Equal("false", await browser.InvokeScript("window.panelReadbackRan"));
                Assert.Equal(2, browser.PendingPublicationRecords);
                await browser.InvokeScript("releasePanelReceipt()");
                await preceding;
                await frameSync;
                Assert.Equal("\"true\"", await readback);
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NativePublicationReceipt_FencesExactBatchCancellationNavigationAndFailure(bool gating)
        => this.fixture.InvokeAsync(async () =>
        {
            var browser = new ControllableWebViewControl { EnableRenderCompletionGating = gating };
            browser.AddStartupScript("""
                window.received = [];
                window.hostBridge = {receiveMessage: message => received.push(message)};
                const originalPost = chrome.webview.postMessage.bind(chrome.webview);
                window.postNativeReceipt = ack => originalPost(JSON.stringify(ack));
                chrome.webview.postMessage = message => {
                  const ack = typeof message === 'string' ? JSON.parse(message) : message;
                  if (ack.type === 'renderComplete') {
                    originalPost(JSON.stringify({...ack, type: 'nativeReceiptHeld'}));
                    return;
                  }
                  originalPost(message);
                };
                """);
            var held = Channel.CreateBounded<JsonElement>(8);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.GetProperty("type").GetString() == "nativeReceiptHeld")
                    Assert.True(held.Writer.TryWrite(message.RootElement.Clone()));
            };
            browser.HtmlShell = "<!doctype html><html><body>Owned synthetic publication surface</body></html>";
            var window = CreateOffscreenWindow(browser);
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                Task Publish(string message)
                {
                    browser.BeginBatch();
                    browser.PostMessageToJavaScript(message);
                    return browser.EndBatchAsync();
                }
                async Task<JsonElement> NextAsync()
                    => await held.Reader.ReadAsync(TestContext.Current.CancellationToken);
                Task AcknowledgeAsync(JsonElement ack)
                    => browser.InvokeScript("postNativeReceipt(" +
                        ack.GetRawText().Replace("\"nativeReceiptHeld\"", "\"renderComplete\"", StringComparison.Ordinal) + ")");

                var first = Publish("first exact owner");
                var firstAck = await NextAsync();
                Assert.False(first.IsCompleted);
                Assert.Same(first, browser.EndBatchAsync());
                using (var cancellation = new CancellationTokenSource())
                {
                    var cancelledWait = first.WaitAsync(cancellation.Token);
                    await cancellation.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait);
                }
                Assert.False(first.IsCompleted);
                var second = Publish("second exact owner");
                Assert.False(second.IsCompleted);
                Assert.Equal(2, browser.PendingPublicationRecords);
                Assert.Equal("[\"first exact owner\"]", await browser.InvokeScript("received"));
                await browser.InvokeScript("postNativeReceipt({type:'renderComplete',generation:" +
                    (firstAck.GetProperty("generation").GetInt64() + 1) + ",epoch:" +
                    firstAck.GetProperty("epoch").GetInt64() + "})");
                Assert.False(first.IsCompleted);
                Assert.False(second.IsCompleted);
                await AcknowledgeAsync(firstAck);
                await first;
                var secondAck = await NextAsync();
                await AcknowledgeAsync(firstAck);
                Assert.False(second.IsCompleted);
                Assert.Equal(1, browser.PendingPublicationRecords);
                await AcknowledgeAsync(secondAck);
                await second;
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);

                var oldPage = Publish("old page owner");
                var oldAck = await NextAsync();
                ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
                browser.LoadShell(browser.HtmlShell!);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => oldPage);
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                var newPage = Publish("new page owner");
                var newAck = await NextAsync();
                await AcknowledgeAsync(oldAck);
                Assert.False(newPage.IsCompleted);
                Assert.NotEqual(oldAck.GetProperty("epoch").GetInt64(), newAck.GetProperty("epoch").GetInt64());
                await AcknowledgeAsync(newAck);
                await newPage;

                await browser.InvokeScript("hostBridge.receiveMessage = () => { throw new Error('synthetic bridge failure'); }");
                var failed = Publish("must not be acknowledged");
                var queued = Publish("must not escape the failed generation");
                await Assert.ThrowsAsync<InvalidOperationException>(() => failed);
                await Assert.ThrowsAsync<InvalidOperationException>(() => queued);
                Assert.Equal(0, browser.PendingPublicationRecords);

                ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
                browser.LoadShell(browser.HtmlShell!);
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                var detached = Publish("detached owner");
                await NextAsync();
                window.Close();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => detached);
            }
            finally { window.Close(); }
        });
}
