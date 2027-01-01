using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using AgentSchema;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ChatOutput_RealNativeReceipt_PreservesOrderingAndExposesTerminalFailure(bool failReceiver)
        => this.LivePublicationAsync(failReceiver);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task ChatOutput_MissingNativeReceipt_ExposesBoundedFailureWithoutAcknowledging(int missingStage)
        => this.LivePublicationAsync(failReceiver: false, missingStage);

    [Fact]
    public Task ChatOutput_CanonicalMixedAppendLosesLiveDelivery_AutomaticallyResynchronizesAllCategories()
        => this.LivePublicationAsync(failReceiver: false, mixedCatchup: true);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task ChatOutput_HiddenNativeReceipt_PausesUntilVisibleBoundedFailure(int stage)
        => this.LivePublicationAsync(failReceiver: false, missingStage: stage, hiddenStage: stage);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task ChatOutput_HiddenNativeReceipt_ResumesExactReceiptAndMixedOutput(int stage)
        => this.LivePublicationAsync(failReceiver: false, mixedCatchup: true, hiddenStage: stage);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task ChatOutput_MinimizedNativeReceipt_PausesUntilVisibleBoundedFailure(int stage)
        => this.LivePublicationAsync(failReceiver: false, missingStage: stage, hiddenStage: stage, minimize: true);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task ChatOutput_MinimizedNativeReceipt_ResumesExactReceiptAndMixedOutput(int stage)
        => this.LivePublicationAsync(failReceiver: false, mixedCatchup: true, hiddenStage: stage, minimize: true);

    [Fact]
    public Task ChatOutput_RealNativeProgress_RenewsDeadlineButDuplicateReceiptDoesNot()
        => this.LivePublicationAsync(failReceiver: false, missingStage: 1, checkProgress: true);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task ChatOutput_NativeTimeoutAndCleanupFailure_PreservePrimaryAndSettleOwners(int stage)
        => this.LivePublicationAsync(failReceiver: false, missingStage: stage, cleanupFailure: true);

    private Task LivePublicationAsync(bool failReceiver, int missingStage = -1, bool mixedCatchup = false,
        int hiddenStage = -1, bool minimize = false, bool checkProgress = false, bool cleanupFailure = false)
        => this.fixture.InvokeAsync(async () =>
        {
            var token = TestContext.Current.CancellationToken;
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"synthetic","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
                ConfiguredStore = new InMemoryAgentPersistenceStore(),
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            });
            if (mixedCatchup)
            {
                var existing = new AgentChatHistoryItem
                {
                    Role = ChatRole.Assistant,
                    Contents = [new FunctionCallContent("synthetic-existing-mixed-tool",
                        "synthetic_existing_mixed_tool", new Dictionary<string, object?> { ["original"] = "retained" })],
                };
                chat.PromoteItemsToHistory(chat.CreateRunningItem(existing), [existing], 0);
            }
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var previousFactory = ControllableBrowserFactory.Create;
            var clock = new FakeTimeProvider();
            var browser = new ControllableWebViewControl
            {
                EnableRenderCompletionGating = false, DocumentTimeProvider = clock,
            };
            ControllableBrowserFactory.Create = () => browser;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ackHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                var type = message.RootElement.GetProperty("type").GetString();
                if (type == "liveReceiverHeld") held.TrySetResult();
                if (type == "liveAckHeld") ackHeld.TrySetResult();
            };
            using var logger = new ObservableLoggerFactory();
            await using var agent = mixedCatchup
                ? new AgentViewModel(chat, "synthetic", "", logger,
                    TaskScheduler.FromCurrentSynchronizationContext(), startupProgress: progress)
                : null;
            if (agent is not null) progress.CompleteReady(agent);
            var control = new AgentChatOutputControl { DataContext = progress };
            var window = CreateOffscreenWindow(control);
            ISubAgentChat? child = null;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(token);
                await control.BrowserReadyCompleted;
                var model = ReadAcceptedInputModel(control);
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                await browser.InvokeScript("""
                    window.liveDocument = document;
                    window.liveRetainedTool = document.querySelector('.chat-tool-call');
                    if (liveRetainedTool) liveRetainedTool.open = true;
                    window.liveReceive = hostBridge.receiveMessages;
                    window.livePost = chrome.webview.postMessage.bind(chrome.webview);
                    window.liveRaf = requestAnimationFrame.bind(window);
                    window.liveHoldReceiver = true;
                    window.liveHoldAck = true;
                    window.liveAwaitingAckFrame = false;
                    requestAnimationFrame = callback => {
                      if (liveAwaitingAckFrame && liveHoldAck) {
                        liveAwaitingAckFrame = false;
                        window.liveHeldRenderCallback = callback;
                        livePost(JSON.stringify({type:'liveAckHeld'}));
                        return 0;
                      }
                      return liveRaf(callback);
                    };
                    window.liveReleaseAck = () => {
                      liveHoldAck = false;
                      const callback = liveHeldRenderCallback;
                      window.liveHeldRenderCallback = null;
                      if (callback) liveRaf(callback);
                    };
                    chrome.webview.postMessage = message => {
                      const receipt = typeof message === 'string' ? JSON.parse(message) : message;
                      if (liveHoldAck && !liveHoldReceiver && receipt.type === 'publicationComplete') {
                        window.liveReceiverReceipt = message;
                        liveAwaitingAckFrame = true;
                      }
                      livePost(message);
                    };
                    hostBridge.receiveMessages = async function(...args) {
                      if (liveHoldReceiver && args[0].some(payload =>
                          payload.includes('synthetic first live publication'))) {
                        liveHoldReceiver = false;
                        await new Promise((resolve, reject) => {
                          window.liveRelease = resolve; window.liveFail = reject;
                          livePost(JSON.stringify({type:'liveReceiverHeld'}));
                        });
                      }
                      return liveReceive.apply(this, args);
                    };
                    """);
                var running = new AgentChatRunningItem();
                running.Items.Add(new()
                {
                    Role = ChatRole.Assistant, Contents = [new TextContent("synthetic first live publication")],
                });
                chat.RunningItems.Add(running);
                var first = model.DrainHistoryAsync();
                await held.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                await browser.NativeInvocationReturned.WaitAsync(token);
                var receipt = browser.EndBatchAsync();
                Assert.False(receipt.IsCompleted);
                Assert.False(first.IsCompleted);
                var active = typeof(ControllableWebViewControl).GetField("activePublication",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(browser)!;
                Assert.True((bool)active.GetType().GetProperty("RequiresAck")!.GetValue(active)!);
                running.Items.Add(new()
                {
                    Role = ChatRole.Assistant, Contents = [new TextContent("synthetic following live publication")],
                });
                var following = model.DrainHistoryAsync();
                Assert.False(following.IsCompleted);
                AgentChatPresentationSource.Row[]? committed = null;
                if (mixedCatchup)
                {
                    var captured = new TaskCompletionSource<AgentChatPresentationSource.Append>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    var rows = new List<AgentChatPresentationSource.Row>();
                    await using var subscription = await chat.PresentationSource!.SubscribeAsync(append =>
                    {
                        rows.AddRange(append.Rows);
                        if (append.Rows.Any(row => row.Item.Contents.OfType<FunctionCallContent>()
                            .Any(content => content.CallId == "synthetic-mixed-live-call")))
                            captured.TrySetResult(append);
                    }, token);
                    AgentChatHistoryItem[] mixed =
                    [
                        new() { Role = ChatRole.User, Contents = [new TextContent("synthetic mixed live user")] },
                        new() { Role = ChatRole.Assistant, Contents = [new TextContent("synthetic mixed live assistant")] },
                        new() { Role = ChatRole.Assistant,
                            Contents = [new FunctionCallContent("synthetic-mixed-live-call",
                                "synthetic_mixed_live_tool", new Dictionary<string, object?> { ["original"] = "new tool" })] },
                    ];
                    chat.PromoteItemsToHistory(chat.CreateRunningItem(mixed), mixed, 0);
                    await Assert.IsAssignableFrom<Task>((await captured.Task.WaitAsync(token)).Durability).WaitAsync(token);
                    committed = rows.ToArray();
                    Assert.Equal(3, committed.Length);
                    Assert.False(receipt.IsCompleted);
                    Assert.False(following.IsCompleted);
                    child = await chat.GetOrCreateAsync("synthetic-mixed-live-child",
                        AgentDefinitionLoader.LoadAgentFromJson(
                            """{"kind":"prompt","name":"Synthetic mixed child","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
                        "synthetic-mixed-live-call", token);
                    child.Push(new(ChatRole.Assistant, "synthetic child during held delivery"));
                    Assert.Equal("false", await browser.InvokeScript(
                        "document.body.textContent.includes('synthetic mixed live user')"));
                }
                Assert.Equal("false", await browser.InvokeScript(
                    "document.body.textContent.includes('synthetic first live publication')"));
                if (hiddenStage >= 0)
                {
                    if (hiddenStage == 1)
                    {
                        await browser.InvokeScript("liveRelease()");
                        await ackHeld.Task.WaitAsync(token);
                    }
                    clock.Advance(TimeSpan.FromSeconds(90));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.False(receipt.IsCompleted);
                    if (minimize) window.WindowState = WindowState.Minimized;
                    else
                    {
                        control.IsVisible = false;
                        Assert.False(browser.IsEffectivelyVisible);
                    }
                    clock.Advance(TimeSpan.FromMinutes(10));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.False(receipt.IsCompleted,
                        "A legitimately hidden native view must not consume its visible-progress deadline.");
                    Assert.False(following.IsCompleted);
                    Assert.Null(control.OutputFailure);
                    if (minimize) window.WindowState = WindowState.Normal;
                    else control.IsVisible = true;
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.True(browser.IsEffectivelyVisible);
                    Assert.Same(model, ReadAcceptedInputModel(control));
                    clock.Advance(TimeSpan.FromSeconds(29));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.False(receipt.IsCompleted);
                }
                if (failReceiver || missingStage >= 0)
                {
                    if (cleanupFailure)
                        await browser.InvokeScript("""
                            window.liveRetireGeneration = hostBridge.retireGeneration.bind(hostBridge);
                            hostBridge.retireGeneration = (...args) => {
                              liveRetireGeneration(...args);
                              throw new Error('synthetic cleanup failure after native owner retirement');
                            };
                            """);
                    if (checkProgress)
                    {
                        clock.Advance(TimeSpan.FromSeconds(90));
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        Assert.False(receipt.IsCompleted);
                    }
                    Exception original;
                    if (missingStage >= 0)
                    {
                        if (missingStage == 1)
                        {
                            await browser.InvokeScript("liveRelease()");
                            await ackHeld.Task.WaitAsync(token);
                        }
                        if (checkProgress)
                        {
                            clock.Advance(TimeSpan.FromSeconds(90));
                            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                            Assert.False(receipt.IsCompleted, "Real receiver progress must renew the frame budget.");
                            await browser.InvokeScript("livePost(liveReceiverReceipt)");
                            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                            clock.Advance(TimeSpan.FromSeconds(29));
                            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                            Assert.False(receipt.IsCompleted);
                        }
                        clock.Advance(hiddenStage >= 0 || checkProgress
                            ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(2));
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        Assert.True(receipt.IsFaulted,
                            "An actual missing native receiver/render receipt must become a bounded explicit failure, never an ACK.");
                        original = await Assert.ThrowsAsync<TimeoutException>(() => receipt);
                        Assert.Contains(missingStage == 0 ? "receiver" : "render", original.Message, StringComparison.Ordinal);
                    }
                    else
                    {
                        await browser.InvokeScript("liveFail(new Error('synthetic original live receiver failure'))");
                        original = await Assert.ThrowsAsync<InvalidOperationException>(() => receipt);
                        Assert.Contains("synthetic original live receiver failure", original.Message, StringComparison.Ordinal);
                    }
                    var reported = await model.FailureNotification.WaitAsync(token);
                    if (cleanupFailure)
                    {
                        var errors = Assert.IsType<AggregateException>(reported).Flatten().InnerExceptions;
                        Assert.Equal(2, errors.Count);
                        Assert.Same(original, errors[0]);
                        Assert.Contains("synthetic cleanup failure after native owner retirement",
                            Assert.IsType<InvalidOperationException>(errors[1]).Message, StringComparison.Ordinal);
                        Assert.Equal("0", await browser.InvokeScript("ChatDomStream.pendingCount()"));
                    }
                    else Assert.Same(original, reported);
                    Assert.Same(reported, await Record.ExceptionAsync(() => first));
                    Assert.Same(reported, await Record.ExceptionAsync(() => following));
                    Assert.Same(reported, await Record.ExceptionAsync(() => model.HistoryProjectionSettled));
                    await control.OutputFailureObserved.WaitAsync(token);
                    Assert.Same(reported, control.OutputFailure);
                    var banner = control.FindControl<Border>("OutputFailureBanner")!;
                    Assert.True(banner.IsEffectivelyVisible);
                    Assert.Contains("Do not resend", Assert.IsType<TextBlock>(banner.Child).Text, StringComparison.Ordinal);
                    Assert.DoesNotContain(original.Message, Assert.IsType<TextBlock>(banner.Child).Text, StringComparison.Ordinal);
                    Assert.Same(browser, control.FindControl<Border>("BrowserHost")!.Child);
                    Assert.Equal("true", await browser.InvokeScript(
                        "document === liveDocument && !document.body.textContent.includes('synthetic following live publication')"));
                }
                else
                {
                    await browser.InvokeScript("liveRelease()");
                    await ackHeld.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                    Assert.False(receipt.IsCompleted);
                    Assert.False(first.IsCompleted);
                    Assert.False(following.IsCompleted);
                    Assert.Equal("true", await browser.InvokeScript(
                        "document.body.textContent.includes('synthetic first live publication') && " +
                        "!document.body.textContent.includes('synthetic following live publication')"));
                    await browser.InvokeScript("liveReleaseAck()");
                    await receipt;
                    await first;
                    await following;
                    await WaitForNativeHistoryConditionAsync(browser,
                        "document.body.textContent.includes('synthetic following live publication')");
                    Assert.Null(control.OutputFailure);
                    Assert.False(control.FindControl<Border>("OutputFailureBanner")!.IsVisible);
                    if (committed is not null)
                    {
                        await WaitForNativeHistoryConditionAsync(browser, """
                            document.body.textContent.includes('synthetic mixed live user') &&
                            document.body.textContent.includes('synthetic mixed live assistant') &&
                            document.body.textContent.includes('synthetic_mixed_live_tool') &&
                            document.getElementById('subagent-panel-inner').textContent.includes('synthetic child during held delivery')
                            """);
                        await model.DrainHistoryAsync();
                        var ids = await ReadCanonicalElementIdsAsync(model,
                            committed.Select(row => row.Position.Occurrence));
                        Assert.Equal(3, ids.Distinct().Count());
                        Assert.Equal("true", await browser.InvokeScript($$"""
                            {{JsonSerializer.Serialize(ids)}}.every(id => document.querySelectorAll(
                              '[id="' + CSS.escape(id) + '"]').length === 1) &&
                            document === liveDocument && liveRetainedTool.isConnected && liveRetainedTool.open &&
                            document.getElementById(liveRetainedTool.id) === liveRetainedTool
                            """));
                        child!.Push(new(ChatRole.Assistant, " and synthetic child continues after mixed recovery"));
                        running.Items.Add(new()
                        {
                            Role = ChatRole.Assistant,
                            Contents = [new TextContent("synthetic assistant continues after mixed recovery")],
                        });
                        running.Items.Add(new()
                        {
                            Role = ChatRole.Assistant,
                            Contents = [new FunctionCallContent("synthetic-mixed-later-call",
                                "synthetic_tool_continues_after_mixed_recovery")],
                        });
                        await WaitForNativeHistoryConditionAsync(browser, """
                            document.body.textContent.includes('synthetic assistant continues after mixed recovery') &&
                            document.body.textContent.includes('synthetic_tool_continues_after_mixed_recovery') &&
                            document.getElementById('subagent-panel-inner').textContent.includes('synthetic child continues after mixed recovery')
                            """);
                        await model.DrainHistoryAsync();
                        Assert.Same(model, ReadAcceptedInputModel(control));
                        Assert.InRange(browser.MaximumNativeScriptBytes, 1, ControllableWebViewControl.MaximumNativeScriptByteCount);
                    }
                    clock.Advance(TimeSpan.FromMinutes(2));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.Null(control.OutputFailure);
                }
                Assert.Equal(0, browser.PendingPublicationRecords);
                Assert.Equal(0, browser.PendingPublicationBytes);
                Assert.Equal(browser.PublicationOwnership.AdmittedRecords, browser.PublicationOwnership.RetiredRecords);
                Assert.Equal(browser.PublicationOwnership.AdmittedBytes, browser.PublicationOwnership.RetiredBytes);
                Assert.Equal(mixedCatchup ? 3 : 1, chat.RunningItems.Count);
                Assert.Equal(mixedCatchup ? 4 : 2, running.Items.Count);
                Assert.Equal(mixedCatchup ? 4 : 0, chat.History.Count);
            }
            finally
            {
                child?.Complete();
                try { window.Close(); }
                finally { ControllableBrowserFactory.Create = previousFactory; }
            }
            Assert.False(window.IsVisible);
            Assert.Null(typeof(AgentChatOutputControl)
                .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control));
            Assert.Equal(0, browser.PendingPublicationRecords);
            Assert.Equal(0, browser.PendingPublicationBytes);
            Assert.Equal(browser.PublicationOwnership.AdmittedRecords, browser.PublicationOwnership.RetiredRecords);
            Assert.Equal(browser.PublicationOwnership.AdmittedBytes, browser.PublicationOwnership.RetiredBytes);
        });
}
