using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentSchema;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    private sealed class BootstrapClock : FakeTimeProvider
    {
        private readonly TaskCompletionSource<TimeSpan> startupScriptProgress =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task<TimeSpan> StartupScriptProgress => this.startupScriptProgress.Task;
        internal int Arms { get; private set; }
        internal TimeSpan LastDueTime { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            this.LastDueTime = dueTime;
            // With one startup script and no receiver, the second arm is its managed progress receipt.
            if (++this.Arms == 2) this.startupScriptProgress.TrySetResult(dueTime);
            return timer;
        }
    }

    [Fact]
    public Task ChatOutput_DocumentBootstrapDelayed_AppliesBaselineAndBacklogExactlyOnce()
        => this.DocumentBootstrapAsync(missingBootstrap: false);

    [Fact]
    public Task ChatOutput_MissingBootstrap_ExposesBoundedFailureAndRejectsLateReady()
        => this.DocumentBootstrapAsync(missingBootstrap: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ChatOutput_HiddenBootstrap_PausesExactOwnerUntilVisible(bool missingBootstrap)
        => this.DocumentBootstrapAsync(missingBootstrap, hidden: true);

    private Task DocumentBootstrapAsync(bool missingBootstrap, bool hidden = false)
        => this.fixture.InvokeAsync(async () =>
        {
            const string session = "synthetic-delayed-bootstrap";
            const string first = "synthetic bootstrap normal";
            const string second = "synthetic bootstrap immediate";
            var token = TestContext.Current.CancellationToken;
            var store = await CreateHeldCanonicalInputStoreAsync(session, token);
            using var client = new AcceptedInputStreamingClient();
            var stream = client.Inner.EnqueueStreamingResponse();
            stream.EnqueueUpdate(new(ChatRole.Assistant, "synthetic bootstrap assistant prefix"));
            var last = stream.EnqueueUpdate(new(ChatRole.Assistant, " synthetic bootstrap final")
                { FinishReason = ChatFinishReason.Stop }, isReady: false);
            var complete = stream.Complete(isReady: false);
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = session, ConfiguredStore = store, ClientOverride = client,
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"synthetic","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
                CancellationToken = token,
            }, created => { client.Bind(created); progress.Observe(created); });
            store.HoldOlderReads = true;
            var secondCaptured = new TaskCompletionSource<AgentChatPresentationSource.Append>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var toolCaptured = new TaskCompletionSource<AgentChatPresentationSource.Append>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            await using var capture = await chat.PresentationSource!.SubscribeAsync(append =>
            {
                if (append.Rows.Any(row => row.Item.Role == ChatRole.User &&
                    row.Item.Contents.OfType<TextContent>().Any(content => content.Text == second)))
                    secondCaptured.TrySetResult(append);
                if (append.Rows.Any(row => row.Item.Contents.OfType<FunctionCallContent>()
                    .Any(content => content.CallId == "synthetic-bootstrap-call")))
                    toolCaptured.TrySetResult(append);
            }, token);
            var previousFactory = ControllableBrowserFactory.Create;
            var clock = new BootstrapClock();
            var browser = new ControllableWebViewControl { DocumentTimeProvider = clock };
            var initializationFailed = new TaskCompletionSource<Exception>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            browser.InitializationFailed += (_, error) => initializationFailed.TrySetResult(error);
            var navigated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.NavigationCompleted += (_, _) => navigated.TrySetResult();
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.GetProperty("type").GetString() == "syntheticBootstrapDelayed")
                    delayed.TrySetResult();
            };
            browser.AddStartupScript("""
                window.syntheticRealBridge = window.hostBridge;
                window.hostBridge = undefined;
                window.syntheticReleaseBootstrap = () => {
                  window.hostBridge = syntheticRealBridge;
                  chrome.webview.postMessage(JSON.stringify({type:'ready'}));
                };
                chrome.webview.postMessage(JSON.stringify({type:'syntheticBootstrapDelayed'}));
                """);
            ControllableBrowserFactory.Create = () => browser;
            using var logger = new ObservableLoggerFactory();
            await using var agent = new AgentViewModel(chat, "synthetic", "", logger,
                TaskScheduler.FromCurrentSynchronizationContext(), startupProgress: progress);
            progress.CompleteReady(agent);
            var editor = new AgentChatEditorControl { StartupProgress = progress, DataContext = agent };
            var window = CreateOffscreenWindow(editor);
            ISubAgentChat? child = null;
            try
            {
                window.Show();
                await navigated.Task.WaitAsync(token);
                await delayed.Task.WaitAsync(token);
                Assert.False(ready.Task.IsCompleted,
                    "Native navigation completion must not publish managed Ready before the current page bridge exists.");
                var input = Assert.IsType<InputQueueViewModel>(agent.InputQueue);
                await SubmitAcceptedInputByEnterAsync(editor, input.DefaultComposer, first, token);
                await stream.WaitForClaimedAsync(token);
                input.DefaultComposer.InputText = second;
                Assert.True(await input.DefaultComposer.SubmitAsync(
                    ((IAgentChat)chat).InputQueues.ImmediateQueue.Snapshot.QueueId, token));
                await client.InjectAtToolBoundaryAsync(token);
                var captured = await secondCaptured.Task.WaitAsync(token);
                await Assert.IsAssignableFrom<Task>(captured.Durability).WaitAsync(token);
                Assert.NotNull(captured.After);
                AgentChatHistoryItem[] mixed =
                [
                    new() { Role = ChatRole.Assistant,
                        Contents = [new TextContent("synthetic bootstrap canonical assistant")] },
                    new() { Role = ChatRole.Assistant,
                        Contents = [new FunctionCallContent("synthetic-bootstrap-call",
                            "synthetic_bootstrap_tool", new Dictionary<string, object?> { ["original"] = "canonical tool body" })] },
                ];
                var owner = chat.CreateRunningItem(mixed);
                chat.PromoteItemsToHistory(owner, mixed, 0);
                var canonicalTool = await toolCaptured.Task.WaitAsync(token);
                await Assert.IsAssignableFrom<Task>(canonicalTool.Durability).WaitAsync(token);
                child = await chat.GetOrCreateAsync("synthetic-bootstrap-child",
                    AgentDefinitionLoader.LoadAgentFromJson(
                        """{"kind":"prompt","name":"Synthetic bootstrap child","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
                    "synthetic-bootstrap-call", token);
                child.Push(new(ChatRole.Assistant, "synthetic child before receiver ready"));
                Assert.False(ready.Task.IsCompleted);
                Assert.Equal(0, stream.DisposalCount);
                store.HoldOlderReads = false;
                var committed = await store.ReadSyntheticUsersAsync(session, first, second, token);
                Assert.Equal(2, committed.Length);
                store.HoldOlderReads = true;
                var control = Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>());
                Assert.Equal(TimeSpan.FromMinutes(2), await clock.StartupScriptProgress.WaitAsync(token));
                Assert.Equal(2, clock.Arms);
                if (hidden)
                {
                    clock.Advance(TimeSpan.FromSeconds(90));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.False(initializationFailed.Task.IsCompleted);
                    control.IsVisible = false;
                    Assert.False(browser.IsEffectivelyVisible);
                    clock.Advance(TimeSpan.FromMinutes(10));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.False(ready.Task.IsCompleted);
                    Assert.False(initializationFailed.Task.IsCompleted);
                    Assert.Null(control.OutputFailure);
                    Assert.Equal(2, clock.Arms);
                    control.IsVisible = true;
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.Equal(3, clock.Arms);
                    Assert.Equal(TimeSpan.FromSeconds(30), clock.LastDueTime);
                    clock.Advance(TimeSpan.FromSeconds(29));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.False(initializationFailed.Task.IsCompleted);
                }
                if (missingBootstrap)
                {
                    clock.Advance(hidden ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(2));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.True(initializationFailed.Task.IsCompleted);
                    var original = Assert.IsType<TimeoutException>(await initializationFailed.Task);
                    Assert.Same(original, control.OutputFailure);
                    Assert.True(control.FindControl<Border>("OutputFailureBanner")!.IsEffectivelyVisible);
                    Assert.False(ready.Task.IsCompleted);
                    await browser.InvokeScript("syntheticReleaseBootstrap()");
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.False(ready.Task.IsCompleted);
                    Assert.Same(original, control.OutputFailure);
                    Assert.Equal(0, browser.PendingPublicationRecords);
                    Assert.Equal(1, client.StreamingRequests);
                    return;
                }
                await browser.InvokeScript("syntheticReleaseBootstrap()");
                await ready.Task.WaitAsync(token);
                await control.BrowserReadyCompleted;
                var model = ReadAcceptedInputModel(control);
                await model.InitialDisplayReady;
                await store.OlderEntered.Task.WaitAsync(token);
                await WaitForNativeHistoryConditionAsync(browser, $$"""
                    Array.from(document.querySelectorAll('.chat-user-message')).filter(node =>
                      [{{JsonSerializer.Serialize(first)}},{{JsonSerializer.Serialize(second)}}].includes(
                        node.querySelector('.chat-text > p')?.textContent.trim())).length === 2 &&
                    document.body.textContent.includes('synthetic bootstrap assistant prefix') &&
                    document.body.textContent.includes('synthetic bootstrap canonical assistant') &&
                    document.body.textContent.includes('synthetic_bootstrap_tool') &&
                    document.getElementById('subagent-panel-inner').textContent.includes('synthetic child before receiver ready')
                    """);
                child.Push(new(ChatRole.Assistant, " and synthetic child continues after catch-up"));
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.getElementById('subagent-panel-inner').textContent.includes('synthetic child continues after catch-up')");
                await model.DrainHistoryAsync();
                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                Assert.Equal(0, stream.DisposalCount);
                Assert.Equal(1, client.StreamingRequests);
                var ids = await ReadCanonicalUserElementIdsAsync(model, committed);
                Assert.Equal(2, ids.Distinct().Count());
                Assert.Equal("true", await browser.InvokeScript(
                    $"{JsonSerializer.Serialize(ids)}.every(id => document.getElementById(id)?.matches('.chat-user-message'))"));
                var toolIds = await ReadCanonicalElementIdsAsync(model,
                    canonicalTool.Rows.Select(row => row.Position.Occurrence));
                Assert.Equal(toolIds.Length, toolIds.Distinct().Count());
                Assert.Equal("true", await browser.InvokeScript($$"""
                    {{JsonSerializer.Serialize(toolIds)}}.every(id => document.querySelectorAll(
                      '[id="' + CSS.escape(id) + '"]').length === 1) &&
                    Array.from(document.querySelectorAll('.chat-tool-call')).filter(node =>
                      node.textContent.includes('synthetic_bootstrap_tool')).length === 1 &&
                    Array.from(document.querySelectorAll('.chat-text > p')).filter(node =>
                      node.textContent.trim() === 'synthetic bootstrap canonical assistant').length === 1
                    """));
                Assert.Null(control.OutputFailure);
            }
            finally
            {
                last.MarkReady();
                complete.MarkReady();
                child?.Complete();
                store.ReleaseOlder.TrySetResult();
                try { window.Close(); }
                finally { ControllableBrowserFactory.Create = previousFactory; }
            }
        });
}
