using System.Reflection;
using System.Text.Json;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OwnedTextWriter_ActualNativeNormalAndGraphPreserveCompleteEscapesAndSurrogateBoundaries(bool virtualHistory)
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            try
            {
                var history = Enumerable.Range(0, virtualHistory ? 2001 : 1).Select(index => TextItem($"initial-{index}")).ToArray();
                using var model = CreateModel(browser, history);
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                const string pair = "\ud83d\ude00";
                var prefix = new string('x', 2047);
                var chunks = Enumerable.Range(0, 256).SelectMany(_ => new[] { prefix + pair[0], pair[1] + "\"<>&\\" }).ToArray();
                await using (var writer = await model.AcquireSinkPublicationAsync())
                    await writer.UpdateTextAsync("running-items-container", ChatOutputUpdateLocation.Append, "native-owned-text", chunks);
                Assert.Equal(string.Concat(chunks), JsonSerializer.Deserialize<string>((await browser.InvokeScript(
                    "document.getElementById('native-owned-text').textContent"))!)!);
                Assert.Equal("true", await browser.InvokeScript("""
                    !document.getElementById('native-owned-text').inert &&
                    !document.getElementById('native-owned-text').hasAttribute('data-chat-streaming') &&
                    !document.getElementById('native-owned-text').querySelector('*') &&
                    ChatDomStream.pendingCount() === 0
                    """));
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, model.PendingSinkBytes);
                model.Dispose();
                await model.HistoryProjectionSettled;
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionRetirement_HeldAppliedWindowRetiresEveryOwnedReceiptWithoutReleasingAck(bool startup)
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.GetProperty("type").GetString() == "retirementAckHeld")
                    held.TrySetResult();
            };
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                await control.BrowserReadyCompleted;
                model = (ChatOutputHtmlModel)typeof(AgentChatOutputControl)
                    .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                await browser.InvokeScript("""
                    window.holdRetirementAck = true;
                    window.retirementPost = chrome.webview.postMessage.bind(chrome.webview);
                    chrome.webview.postMessage = message => {
                      const ack = typeof message === 'string' ? JSON.parse(message) : message;
                      if (ack.type === 'renderComplete' && window.holdRetirementAck &&
                          document.getElementById('native-retiring-root')?.inert) {
                        window.holdRetirementAck = false;
                        window.retirementAck = message;
                        retirementPost(JSON.stringify({type:'retirementAckHeld'}));
                      } else retirementPost(message);
                    };
                    """);
                control.UpdateContent("running-items-container", ChatOutputUpdateLocation.Append,
                    "<div id='native-retiring-root'><p>" + new string('x', 128 * 1024) + "</p></div>");
                var ownerReceipt = control.EndBatchAsync();
                await held.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.Equal("1", await browser.InvokeScript("ChatDomStream.pendingCount()"));
                browser.BeginBatch();
                browser.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("running-items-container",
                    "append", "<p id='retired-queued-command'>must never apply</p>", model.GenerationId));
                var queued = browser.EndBatchAsync();
                browser.BeginBatch();
                browser.PostMessageToJavaScript(ChatOutputBrowserCommands.Theme("unrelated-retirement-theme"));
                var unrelated = browser.EndBatchAsync();
                browser.BeginBatch();
                browser.PostMessageToJavaScript(JsonSerializer.Serialize(new
                {
                    type = "theme", className = "foreign-owner-retirement-theme", generation = "foreign-document-owner",
                }));
                var foreign = browser.EndBatchAsync();
                Assert.False(queued.IsCompleted);
                if (startup) progress.Dispose();
                else await browser.RetireGenerationAsync(model.GenerationId);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ownerReceipt);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
                await unrelated;
                await foreign;
                await model.HistoryProjectionSettled;
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
                Assert.Equal(browser.PublicationOwnership.AdmittedRecords, browser.PublicationOwnership.RetiredRecords);
                Assert.Equal("0", await browser.InvokeScript("ChatDomStream.pendingCount()"));
                Assert.Equal("true", await browser.InvokeScript("""
                    document.getElementById('native-retiring-root').isConnected &&
                    !document.getElementById('native-retiring-root').inert &&
                    !document.getElementById('native-retiring-root').hasAttribute('data-chat-streaming') &&
                    !document.getElementById('retired-queued-command')
                    """));
                Assert.ThrowsAny<OperationCanceledException>(() => browser.PostMessageToJavaScript(
                    ChatOutputBrowserCommands.Update("running-items-container", "append",
                        "<p id='retired-late-command'>must never apply</p>", model.GenerationId)));
                var successor = Guid.NewGuid().ToString("N");
                browser.BeginBatch();
                browser.PostMessageToJavaScript(ChatOutputBrowserCommands.BeginGeneration(successor));
                browser.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("running-items-container",
                    "append", "<p id='retirement-successor'>successor</p>", successor));
                await browser.EndBatchAsync();
                await browser.InvokeScript("retirementPost(retirementAck)");
                Assert.Equal("successor", JsonSerializer.Deserialize<string>((await browser.InvokeScript(
                    "document.getElementById('retirement-successor').textContent"))!)!);
                Assert.Equal(0, browser.PendingPublicationRecords);
            }
            finally
            {
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
                window.Close();
            }
        });
}
