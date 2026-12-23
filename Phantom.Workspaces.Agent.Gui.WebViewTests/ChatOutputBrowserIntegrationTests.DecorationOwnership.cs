using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OwnedDecorations_InitialAndLiveSourcesAreFrozenOnTheirOwnerAfterCredit(bool attach)
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            var ownerThread = Environment.CurrentManagedThreadId;
            var running = new AgentChatRunningItemCollection();
            var producer = new AgentRunningItems(running);
            var large = new string('x', 1024 * 1024) + " exact original activity";
            using var actual = new RunningSubAgentDisplay(running, "actual-child", "Actual child");
            producer.Update(producer.Create(), [TextItem(large)]);
            var parentRunning = new AgentChatRunningItemCollection();
            var parentProducer = new AgentRunningItems(parentRunning);
            using var parent = new RunningSubAgentDisplay(parentRunning, "actual-parent", "Actual parent");
            parentProducer.Update(parentProducer.Create(), [TextItem(large)]);
            Assert.Equal(large, Assert.Single(actual.RecentActivity).Text);
            Assert.Equal(large, Assert.Single(parent.RecentActivity).Text);
            var mutable = new OwnedMutableDecoration(ownerThread, "mutable-child");
            mutable.Lines.Add(new(SubAgentActivityKind.AgentText, "old mutable activity"));
            mutable.Children.Add(new OwnedMutableDecoration(ownerThread, "old-nested"));
            var items = new ObservableCollection<IRunningSubAgentDisplay> { actual, mutable };
            var source = new ReadOnlyObservableCollection<IRunningSubAgentDisplay>(items);
            ChatOutputHtmlModel? model = null;
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.GetProperty("type").GetString() == "decorationOwnerHeld")
                    held.TrySetResult();
            };
            try
            {
                model = new ChatOutputHtmlModel([], [], () => true, new BrowserSink(browser),
                    subAgents: attach ? null : source, parentAgent: parent);
                if (attach) model.AttachSessionDecorations(source, [], parent);
                await model.HistoryLoaded;
                await model.SinkPublicationsSettled;
                await model.DrainHistoryAsync();
                Assert.Contains(large, JsonSerializer.Deserialize<string>((await browser.InvokeScript(
                    "document.getElementById('parent-agent-panel-inner').textContent"))!)!, StringComparison.Ordinal);
                Assert.Contains(large, JsonSerializer.Deserialize<string>((await browser.InvokeScript(
                    "document.getElementById('subagent-panel-inner').textContent"))!)!, StringComparison.Ordinal);
                await browser.InvokeScript("""
                    window.decorationPost = chrome.webview.postMessage.bind(chrome.webview);
                    window.holdDecorationOwner = true;
                    chrome.webview.postMessage = message => {
                      const ack = typeof message === 'string' ? JSON.parse(message) : message;
                      const root = document.getElementById('subagent-panel-inner');
                      if (ack.type === 'renderComplete' && holdDecorationOwner && root?.inert) {
                        holdDecorationOwner = false; window.decorationReceipt = message;
                        decorationPost(JSON.stringify({type:'decorationOwnerHeld'}));
                      } else decorationPost(message);
                    };
                    """);
                mutable.RaiseActivity();
                await held.Task.WaitAsync(TestContext.Current.CancellationToken);
                var first = model.SinkPublicationsSettled;
                running.Clear();
                producer.Create(TextItem("new actual activity"));
                mutable.Lines.Clear();
                mutable.Lines.Add(new(SubAgentActivityKind.AgentText, "exact new mutable activity"));
                mutable.Children.Clear();
                mutable.Children.Add(new OwnedMutableDecoration(ownerThread, "new-nested"));
                items.Remove(actual);
                items.Add(new OwnedMutableDecoration(ownerThread, "new-child"));
                mutable.RaiseActivity();
                var latest = model.SinkPublicationsSettled;
                Assert.False(first.IsCompleted);
                Assert.False(latest.IsCompleted);
                await browser.InvokeScript("decorationPost(decorationReceipt)");
                await first;
                await latest;
                await model.DrainHistoryAsync();
                var text = JsonSerializer.Deserialize<string>((await browser.InvokeScript(
                    "document.getElementById('subagent-panel-inner').textContent"))!)!;
                Assert.Contains("exact new mutable activity", text, StringComparison.Ordinal);
                Assert.Contains("new-nested", text, StringComparison.Ordinal);
                Assert.Contains("new-child", text, StringComparison.Ordinal);
                Assert.DoesNotContain("old-nested", text, StringComparison.Ordinal);
                Assert.DoesNotContain(large, text, StringComparison.Ordinal);
                Assert.InRange(mutable.Reads, 1, int.MaxValue);
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
                Assert.Equal(0, model.PendingSinkRecords);
                Assert.Equal("0", await browser.InvokeScript("ChatDomStream.pendingCount()"));
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, 64 * 1024);
            }
            finally
            {
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
                window.Close();
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NativeDocumentFailure_RetiresStagedMessagesWithTheFirstErrorAndPreservesForeignOwner(bool timeout)
        => this.fixture.InvokeAsync(async () =>
        {
            var clock = new FakeTimeProvider();
            var browser = new ControllableWebViewControl
            {
                DocumentTimeProvider = clock, DocumentProgressTimeout = TimeSpan.FromMinutes(2),
            };
            browser.AddStartupScript("""
                window.receivedOwners = [];
                window.hostBridge = {receiveMessage: async message => {
                  message = JSON.parse(message);
                  receivedOwners.push(message.id);
                  if (message.id === 'active-A') {
                    await new Promise((resolve,reject) => {
                      window.rejectOwner = reject;
                      chrome.webview.postMessage(JSON.stringify({type:'documentFailureHeld'}));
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
                if (message.RootElement.GetProperty("type").GetString() == "documentFailureHeld")
                    held.TrySetResult();
            };
            browser.HtmlShell = "<!doctype html><html><body>Exact staged document owner</body></html>";
            var window = CreateOffscreenWindow(browser);
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                browser.BeginBatch();
                browser.PostMessageToJavaScript(JsonSerializer.Serialize(new { generation = "A", id = "active-A" }));
                var active = browser.EndBatchAsync();
                await held.Task.WaitAsync(TestContext.Current.CancellationToken);
                await browser.NativeInvocationReturned.WaitAsync(TestContext.Current.CancellationToken);
                browser.BeginBatch();
                browser.PostMessageToJavaScript(JsonSerializer.Serialize(new { generation = "A", id = "queued-A" }));
                var queued = browser.EndBatchAsync();
                Assert.False(queued.IsCompleted);
                Assert.Equal(2, browser.PendingPublicationRecords);
                browser.BeginBatch();
                browser.PostMessageToJavaScript(JsonSerializer.Serialize(new { generation = "A", id = "staged-A" }));
                browser.PostMessageToJavaScript(JsonSerializer.Serialize(new { generation = "B", id = "staged-B" }));
                Exception first;
                if (timeout)
                {
                    clock.Advance(TimeSpan.FromMinutes(2));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.True(active.IsFaulted);
                    first = await Assert.ThrowsAsync<TimeoutException>(() => active);
                    Assert.Contains("receiver completion", first.Message, StringComparison.Ordinal);
                }
                else
                {
                    await browser.InvokeScript("rejectOwner(new Error('first exact owner failure'))");
                    first = await Assert.ThrowsAsync<InvalidOperationException>(() => active);
                    Assert.Contains("first exact owner failure", first.Message, StringComparison.Ordinal);
                }
                Assert.Same(first, await Record.ExceptionAsync(() => queued));
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
                Assert.Same(first, await Record.ExceptionAsync(() => browser.EndBatchAsync()));
                Assert.Same(first, Record.Exception(() => browser.PostMessageToJavaScript(
                    JsonSerializer.Serialize(new { generation = "A", id = "late-A" }))));
                browser.BeginBatch();
                browser.PostMessageToJavaScript(JsonSerializer.Serialize(new { generation = "B", id = "foreign-B" }));
                await browser.EndBatchAsync();
                Assert.Equal("[\"active-A\",\"staged-B\",\"foreign-B\"]", await browser.InvokeScript("receivedOwners"));
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
                Assert.Equal(browser.PublicationOwnership.AdmittedRecords, browser.PublicationOwnership.RetiredRecords);
            }
            finally { window.Close(); }
        });

    private sealed class OwnedMutableDecoration(int ownerThread, string id) : IRunningSubAgentDisplay
    {
        internal readonly List<SubAgentActivityLine> Lines = [];
        internal readonly List<IRunningSubAgentDisplay> Children = [];
        internal int Reads;
        private void Read() { Assert.Equal(ownerThread, Environment.CurrentManagedThreadId); this.Reads++; }
        public string AgentId { get { this.Read(); return id; } }
        public string DisplayName { get { this.Read(); return id; } }
        public string Description => "";
        public AgentChatCompletionState CompletionState { get { this.Read(); return AgentChatCompletionState.Running; } }
        public IReadOnlyList<SubAgentActivityLine> RecentActivity { get { this.Read(); return this.Lines; } }
        public IReadOnlyList<IRunningSubAgentDisplay> SubAgents { get { this.Read(); return this.Children; } }
        public event EventHandler? ActivityChanged;
        public event EventHandler? CompletionStateChanged { add { } remove { } }
        internal void RaiseActivity() => this.ActivityChanged?.Invoke(this, EventArgs.Empty);
    }
}
