using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentSchema;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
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
    [Fact]
    public Task ChatOutput_StartupOlderReadHeld_NormalAndImmediateInputsAreVisible()
        => this.AcceptedInputsRemainVisibleAsync(equalInputs: false, reattach: false);

    [Fact]
    public Task ChatOutput_RepeatedEqualInputs_EachAdmissionIsVisibleExactlyOnce()
        => this.AcceptedInputsRemainVisibleAsync(equalInputs: true, reattach: false);

    [Fact]
    public Task ChatOutput_DetachReattachDuringAcceptedInputs_CurrentGenerationShowsBothUsers()
        => this.AcceptedInputsRemainVisibleAsync(equalInputs: false, reattach: true);

    [Fact]
    public Task ChatOutput_CommittedComposerInput_NativeFailureIsVisibleAndDoesNotResend()
        => this.AcceptedInputsRemainVisibleAsync(equalInputs: false, reattach: false, failAfterCommit: true);

    [Fact]
    public Task ChatOutput_NativeDocumentReload_ReconstructsAcceptedInputsAndContinuesStreaming()
        => this.AcceptedInputsRemainVisibleAsync(equalInputs: false, reattach: true, reloadNative: true);

    [Fact]
    public Task ChatOutput_NavigationDuringMixedAppend_RejectsOldReceiptsAndRecoversCurrentGeneration()
        => this.AcceptedInputsRemainVisibleAsync(
            equalInputs: false, reattach: true, reloadNative: true, fenceNavigation: true);

    private Task AcceptedInputsRemainVisibleAsync(
        bool equalInputs, bool reattach, bool failAfterCommit = false, bool reloadNative = false,
        bool fenceNavigation = false)
        => this.fixture.InvokeAsync(async () =>
        {
            const string session = "synthetic-accepted-input";
            const string first = "synthetic normal admission";
            var second = equalInputs ? first : "synthetic immediate admission";
            var token = TestContext.Current.CancellationToken;
            var store = await CreateHeldCanonicalInputStoreAsync(session, token);
            using var client = new AcceptedInputStreamingClient();
            var stream = client.Inner.EnqueueStreamingResponse();
            stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "synthetic live assistant prefix"));
            var last = stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, " synthetic final suffix")
                { FinishReason = ChatFinishReason.Stop }, isReady: false);
            var complete = stream.Complete(isReady: false);
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = session,
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"synthetic","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
                ConfiguredStore = store,
                ClientOverride = client,
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                CancellationToken = token,
            }, created =>
            {
                client.Bind(created);
                progress.Observe(created);
            });
            store.HoldOlderReads = true;
            var browsers = new List<ControllableWebViewControl>();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<ControllableWebViewControl>? replacementReady = null;
            var previousFactory = ControllableBrowserFactory.Create;
            ControllableBrowserFactory.Create = () =>
            {
                var created = new ControllableWebViewControl();
                browsers.Add(created);
                created.Ready += (_, _) =>
                {
                    ready.TrySetResult();
                    replacementReady?.TrySetResult(created);
                };
                return created;
            };
            using var logger = new ObservableLoggerFactory();
            await using var agent = new AgentViewModel(chat, "synthetic", "", logger,
                TaskScheduler.FromCurrentSynchronizationContext(), startupProgress: progress);
            var editor = new AgentChatEditorControl { StartupProgress = progress };
            var window = CreateOffscreenWindow(editor);
            var turnCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.TurnCompleted += (_, item) =>
            {
                if (item.Role == ChatRole.Assistant && item.Contents.OfType<TextContent>()
                    .Any(content => content.Text.Contains("synthetic final suffix", StringComparison.Ordinal)))
                    turnCompleted.TrySetResult();
            };
            ControllableWebViewControl? receiptBrowser = null;
            ISubAgentChat? liveChild = null;
            EventHandler<string>? receiptHandler = null;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(token);
                var control = Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>());
                await control.BrowserReadyCompleted;
                var model = ReadAcceptedInputModel(control);
                await model.InitialDisplayReady;
                await store.OlderEntered.Task.WaitAsync(token);
                var browser = Assert.Single(browsers);
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call') !== null");
                progress.CompleteReady(agent);
                editor.DataContext = agent;
                Assert.Same(control, Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>()));
                // Keep the reader's viewport extent independent of the draft and queue strip.
                if (!reattach && !failAfterCommit)
                    Assert.Single(editor.GetVisualDescendants().OfType<AgentChatInputQueueControl>()).Height = 180;
                agent.AutoScrollEnabled = false;
                await model.DrainHistoryAsync();
                var scrollUnlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void ScrollState(object? sender, string body)
                {
                    using var message = JsonDocument.Parse(body);
                    if (message.RootElement.TryGetProperty("type", out var type) &&
                        type.GetString() == "scrollState" &&
                        message.RootElement.TryGetProperty("atBottom", out var atBottom) && !atBottom.GetBoolean())
                        scrollUnlocked.TrySetResult();
                }
                browser.JavaScriptMessageReceived += ScrollState;
                try
                {
                    await browser.InvokeScript("""
                    window.acceptedDocument = document;
                    window.acceptedTool = document.querySelector('.chat-tool-call');
                    window.acceptedTool.open = true;
                    window.acceptedOriginal = Array.from(document.querySelectorAll('.chat-user-message')).at(-5);
                    window.dispatchEvent(new WheelEvent('wheel', {deltaY:-100}));
                    window.acceptedOriginal.scrollIntoView({block:'center'});
                    var selection = window.getSelection(), range = document.createRange();
                    range.selectNodeContents(window.acceptedOriginal.querySelector('.chat-text'));
                    selection.removeAllRanges(); selection.addRange(range);
                    """);
                    await scrollUnlocked.Task.WaitAsync(token);
                    await WaitForFrameSyncAsync(browser);
                    await browser.InvokeScript("""
                    window.acceptedSelection = window.getSelection().toString();
                    window.acceptedAnchor = window.getSelection().anchorNode;
                    window.acceptedScroll = document.scrollingElement.scrollTop;
                    window.acceptedReaderTop = window.acceptedOriginal.getBoundingClientRect().top;
                    window.acceptedViewportHeight = innerHeight;
                    """);
                    if (!reattach && !failAfterCommit)
                        Assert.Equal("true", await browser.InvokeScript("""
                            (() => {
                              const marker = document.getElementById('history-navigation-state').dataset;
                              return Number(marker.historyVisibleCount) ===
                                Number(marker.historyVisibleEnd) - Number(marker.historyVisibleStart);
                            })()
                            """));
                }
                finally { browser.JavaScriptMessageReceived -= ScrollState; }
                var input = Assert.IsType<InputQueueViewModel>(agent.InputQueue);
                Assert.Same(progress.Conversation.InputQueue, input);
                var receiverHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (failAfterCommit)
                {
                    receiptBrowser = browser;
                    receiptHandler = (_, body) =>
                    {
                        using var message = JsonDocument.Parse(body);
                        if (message.RootElement.GetProperty("type").GetString() == "committedInputReceiverHeld")
                            receiverHeld.TrySetResult();
                    };
                    browser.JavaScriptMessageReceived += receiptHandler;
                    await browser.InvokeScript($$"""
                        window.acceptedReceive = hostBridge.receiveMessages;
                        window.acceptedHoldInput = true;
                        hostBridge.receiveMessages = async function(payloads) {
                          if (acceptedHoldInput && payloads.some(payload =>
                              payload.includes({{JsonSerializer.Serialize(first)}}))) {
                            acceptedHoldInput = false;
                            await new Promise((resolve, reject) => {
                              window.acceptedRejectInput = reject;
                              chrome.webview.postMessage(JSON.stringify({type:'committedInputReceiverHeld'}));
                            });
                          }
                          return acceptedReceive.call(this, payloads);
                        };
                        """);
                }
                await SubmitAcceptedInputByEnterAsync(editor, input.DefaultComposer, first, token);
                await stream.WaitForClaimedAsync(token);
                if (failAfterCommit)
                {
                    await receiverHeld.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                    await browser.NativeInvocationReturned.WaitAsync(token);
                    var receipt = browser.EndBatchAsync();
                    Assert.False(receipt.IsCompleted);
                    Assert.False(turnCompleted.Task.IsCompleted);
                    Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                    Assert.Equal(0, stream.DisposalCount);
                    store.HoldOlderReads = false;
                    var committed = Assert.Single(await store.ReadSyntheticUsersAsync(session, first, first, token));
                    Assert.Equal(first, committed.Message.Text);
                    await browser.InvokeScript(
                        "acceptedRejectInput(new Error('synthetic committed input receiver failure'))");
                    var original = await Assert.ThrowsAsync<InvalidOperationException>(() => receipt);
                    Assert.Contains("synthetic committed input receiver failure", original.Message, StringComparison.Ordinal);
                    Assert.Same(original, await model.FailureNotification.WaitAsync(token));
                    Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(
                        () => model.HistoryProjectionSettled.WaitAsync(TimeSpan.FromSeconds(30), token)));
                    await control.OutputFailureObserved.WaitAsync(token);
                    Assert.Same(original, control.OutputFailure);
                    var banner = control.FindControl<Border>("OutputFailureBanner")!;
                    Assert.True(banner.IsEffectivelyVisible);
                    Assert.Contains("Do not resend", Assert.IsType<TextBlock>(banner.Child).Text, StringComparison.Ordinal);
                    Assert.DoesNotContain(original.Message, Assert.IsType<TextBlock>(banner.Child).Text, StringComparison.Ordinal);
                    Assert.Same(browser, control.FindControl<Border>("BrowserHost")!.Child);
                    Assert.Same(model, ReadAcceptedInputModel(control));
                    Assert.Single(browsers);
                    Assert.Equal("true", await browser.InvokeScript("""
                        document === acceptedDocument && acceptedTool.isConnected && acceptedTool.open &&
                        acceptedTool === document.getElementById(acceptedTool.id) &&
                        acceptedOriginal.isConnected &&
                        getSelection().toString() === acceptedSelection &&
                        getSelection().anchorNode === acceptedAnchor
                        """));
                    var retained = Assert.Single(await store.ReadSyntheticUsersAsync(session, first, first, token));
                    Assert.Equal(committed.Position.Occurrence, retained.Position.Occurrence);
                    Assert.Empty(input.DefaultComposer.InputText);
                    Assert.False(turnCompleted.Task.IsCompleted);
                    Assert.Equal(0, stream.DisposalCount);
                    Assert.Equal(1, client.StreamingRequests);
                    Assert.Equal(0, browser.PendingPublicationRecords);
                    Assert.Equal(0, browser.PendingPublicationBytes);
                    Assert.Equal(browser.PublicationOwnership.AdmittedRecords, browser.PublicationOwnership.RetiredRecords);
                    Assert.Equal(browser.PublicationOwnership.AdmittedBytes, browser.PublicationOwnership.RetiredBytes);
                    this.output.WriteLine(
                        "Actual InputBox Enter accepted one canonical occurrence before native receiver failure; " +
                        "same occurrence retained once, original failure exposed outside native surface, no resend.");
                    return;
                }
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.body.textContent.includes({JsonSerializer.Serialize(first)}) && document.body.textContent.includes('synthetic live assistant prefix')");
                if (!reattach)
                {
                    await model.DrainHistoryAsync();
                    Assert.Equal("true", await browser.InvokeScript("""
                        (() => {
                          const marker = document.getElementById('history-navigation-state').dataset;
                          return Number(marker.historyVisibleCount) >
                              Number(marker.historyVisibleEnd) - Number(marker.historyVisibleStart) &&
                            document.getElementById('history-before-spacer').getBoundingClientRect().height > 0 &&
                            getSelection().anchorNode === acceptedAnchor &&
                            Math.abs(acceptedOriginal.getBoundingClientRect().top - acceptedReaderTop) <= 1 / devicePixelRatio;
                        })()
                        """));
                    Assert.False(store.ReleaseOlder.Task.IsCompleted);
                }
                Assert.False(turnCompleted.Task.IsCompleted);
                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                await browser.InvokeScript($$"""
                    window.acceptedFirst = Array.from(document.querySelectorAll('.chat-user-message'))
                      .find(node => node.querySelector('.chat-text > p')?.textContent.trim() === {{JsonSerializer.Serialize(first)}});
                    """);
                if (reattach)
                {
                    if (reloadNative)
                    {
                        liveChild = await chat.GetOrCreateAsync("synthetic-native-child",
                            AgentDefinitionLoader.LoadAgentFromJson(
                                """{"kind":"prompt","name":"Synthetic native child","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
                            "synthetic-retained-call", token);
                        liveChild.Push(new(ChatRole.Assistant, "synthetic child before native reload"));
                        await WaitForNativeHistoryConditionAsync(browser,
                            "document.getElementById('subagent-panel-inner').textContent.includes('synthetic child before native reload')");
                    }
                    var old = model;
                    var oldBrowser = browser;
                    string? originalOldAck = null;
                    Task? oldReceipt = null;
                    if (fenceNavigation)
                    {
                        await model.DrainHistoryAsync();
                        var ackHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        receiptBrowser = browser;
                        receiptHandler = (_, body) =>
                        {
                            using var message = JsonDocument.Parse(body);
                            if (message.RootElement.GetProperty("type").GetString() == "navigationAckHeld")
                                ackHeld.TrySetResult();
                        };
                        browser.JavaScriptMessageReceived += receiptHandler;
                        await browser.InvokeScript("""
                            window.navigationPost = chrome.webview.postMessage.bind(chrome.webview);
                            window.navigationHold = true;
                            chrome.webview.postMessage = message => {
                              const receipt = typeof message === 'string' ? JSON.parse(message) : message;
                              if (navigationHold && receipt.type === 'renderComplete') {
                                navigationHold = false; window.navigationOriginalAck = message;
                                navigationPost(JSON.stringify({type:'navigationAckHeld'}));
                              } else navigationPost(message);
                            };
                            """);
                        var tool = new AgentChatHistoryItem
                        {
                            Role = ChatRole.Assistant,
                            Contents = [new FunctionCallContent("synthetic-navigation-held-call",
                                "synthetic_navigation_hold",
                                new Dictionary<string, object?> { ["original"] = "held canonical tool" })],
                        };
                        var owner = chat.CreateRunningItem(tool);
                        chat.PromoteItemsToHistory(owner, [tool], 0);
                        await ackHeld.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                        await browser.NativeInvocationReturned.WaitAsync(token);
                        oldReceipt = browser.EndBatchAsync();
                        Assert.False(oldReceipt.IsCompleted);
                        originalOldAck = JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                            await browser.InvokeScript("navigationOriginalAck")));
                        Assert.NotNull(originalOldAck);
                    }
                    replacementReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (reloadNative)
                    {
                        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var retiredAtStart = false;
                        void NavigationStarted(object? sender, WebViewNavigationStartingEventArgs args)
                        {
                            retiredAtStart = oldReceipt?.IsCompleted ?? true;
                            started.TrySetResult();
                        }
                        browser.NavigationStarted += NavigationStarted;
                        try
                        {
                            Assert.True(browser.Refresh());
                            await started.Task.WaitAsync(token);
                            Assert.True(retiredAtStart,
                                "Native navigation start must retire the exact old publication before a new document is ready.");
                            if (oldReceipt is not null)
                                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => oldReceipt);
                        }
                        finally { browser.NavigationStarted -= NavigationStarted; }
                    }
                    else
                    {
                        window.Content = null;
                        window.Content = editor;
                    }
                    browser = await replacementReady.Task.WaitAsync(token);
                    if (reloadNative) Assert.Same(oldBrowser, browser);
                    control = Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>());
                    await control.BrowserReadyCompleted;
                    model = ReadAcceptedInputModel(control);
                    Assert.NotEqual(old.GenerationId, model.GenerationId);
                    await old.HistoryProjectionSettled;
                    await model.InitialDisplayReady;
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"document.body.textContent.includes({JsonSerializer.Serialize(first)}) && document.body.textContent.includes('synthetic live assistant prefix')");
                    if (originalOldAck is not null)
                    {
                        await browser.InvokeScript(
                            $"chrome.webview.postMessage({JsonSerializer.Serialize(originalOldAck)})");
                        Assert.Null(control.OutputFailure);
                    }
                    if (liveChild is not null)
                    {
                        await WaitForNativeHistoryConditionAsync(browser,
                            "document.getElementById('subagent-panel-inner').textContent.includes('synthetic child before native reload') && " +
                            "document.querySelector('.chat-tool-call') !== null");
                        liveChild.Push(new(ChatRole.Assistant, " and synthetic child continues after native reload"));
                        await WaitForNativeHistoryConditionAsync(browser,
                            "document.getElementById('subagent-panel-inner').textContent.includes('synthetic child continues after native reload')");
                    }
                }
                input.DefaultComposer.InputText = second;
                Assert.True(await input.DefaultComposer.SubmitAsync(
                    ((IAgentChat)chat).InputQueues.ImmediateQueue.Snapshot.QueueId, token));
                await client.InjectAtToolBoundaryAsync(token);
                await WaitForNativeHistoryConditionAsync(browser, equalInputs
                    ? $"Array.from(document.querySelectorAll('.chat-user-message')).filter(node => node.querySelector('.chat-text > p')?.textContent.trim() === {JsonSerializer.Serialize(first)}).length === 2"
                    : $"document.body.textContent.includes({JsonSerializer.Serialize(second)})");
                await model.DrainHistoryAsync();
                Assert.False(turnCompleted.Task.IsCompleted);
                Assert.Equal(0, stream.DisposalCount);
                Assert.Equal(1, client.StreamingRequests);
                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                Assert.Null(control.OutputFailure);
                Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
                Assert.InRange(browser.MaximumNativeScriptBytes, 1, ControllableWebViewControl.MaximumNativeScriptByteCount);
                using var users = JsonDocument.Parse(Assert.IsType<string>(await browser.InvokeScript($$"""
                    Array.from(document.querySelectorAll('.chat-user-message'))
                      .filter(node => [{{JsonSerializer.Serialize(first)}},{{JsonSerializer.Serialize(second)}}]
                        .includes(node.querySelector('.chat-text > p')?.textContent.trim()))
                      .map(node => ({id:node.id,text:node.querySelector('.chat-text > p').textContent.trim()}))
                    """)));
                var actual = users.RootElement.EnumerateArray().ToArray();
                Assert.Equal(2, actual.Length);
                Assert.Equal(2, actual.Select(row => row.GetProperty("id").GetString()).Distinct().Count());
                Assert.Equal([first, second], actual.Select(row => row.GetProperty("text").GetString()));
                if (!reattach)
                {
                    var facts = Assert.IsType<string>(await browser.InvokeScript("""
                        ({document: document === window.acceptedDocument,
                          toolConnected: window.acceptedTool.isConnected,
                          toolSame: window.acceptedTool === document.getElementById(window.acceptedTool.id),
                          toolOpen: window.acceptedTool.open,
                          firstConnected: window.acceptedFirst.isConnected,
                          firstSame: window.acceptedFirst === document.getElementById(window.acceptedFirst.id),
                          originalConnected: window.acceptedOriginal.isConnected,
                          selectionSame: window.getSelection().toString() === window.acceptedSelection,
                          anchorSame: window.getSelection().anchorNode === window.acceptedAnchor,
                          readerScreenSame: Math.abs(window.acceptedOriginal.getBoundingClientRect().top -
                            window.acceptedReaderTop) <= 1 / devicePixelRatio,
                          readerVisible: window.acceptedOriginal.getBoundingClientRect().bottom > 0 &&
                            window.acceptedOriginal.getBoundingClientRect().top < innerHeight,
                          viewportSame: innerHeight === window.acceptedViewportHeight,
                          originalReaderTop: window.acceptedReaderTop,
                          currentReaderTop: window.acceptedOriginal.getBoundingClientRect().top,
                          originalScroll: window.acceptedScroll, currentScroll: document.scrollingElement.scrollTop})
                        """));
                    this.output.WriteLine("Accepted-input retained invariants: " + facts);
                    using var retained = JsonDocument.Parse(facts);
                    foreach (var fact in retained.RootElement.EnumerateObject()
                        .Where(fact => fact.Value.ValueKind is JsonValueKind.True or JsonValueKind.False))
                        Assert.True(fact.Value.GetBoolean(), fact.Name + ": " + facts);
                }
                store.HoldOlderReads = false;
                var beforeCompletion = await store.ReadSyntheticUsersAsync(session, first, second, token);
                Assert.Equal(2, beforeCompletion.Length);
                Assert.Equal(2, beforeCompletion.Select(row => row.Position.Occurrence).Distinct().Count());
                var canonicalElementIds = await ReadCanonicalUserElementIdsAsync(model, beforeCompletion);
                Assert.Equal(canonicalElementIds, actual.Select(row => row.GetProperty("id").GetString()));
                if (equalInputs)
                {
                    store.HoldOlderReads = true;
                    replacementReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var originalModel = model;
                    Assert.True(browser.Refresh());
                    browser = await replacementReady.Task.WaitAsync(token);
                    await control.BrowserReadyCompleted;
                    model = ReadAcceptedInputModel(control);
                    Assert.NotEqual(originalModel.GenerationId, model.GenerationId);
                    await originalModel.HistoryProjectionSettled;
                    await model.InitialDisplayReady;
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"Array.from(document.querySelectorAll('.chat-user-message')).filter(node => " +
                        $"node.querySelector('.chat-text > p')?.textContent.trim() === {JsonSerializer.Serialize(first)}).length === 2");
                    var restoredIds = await ReadCanonicalUserElementIdsAsync(model, beforeCompletion);
                    Assert.Equal(2, restoredIds.Distinct().Count());
                    Assert.Equal("true", await browser.InvokeScript(
                        $"{JsonSerializer.Serialize(restoredIds)}.every(id => document.getElementById(id)?.matches('.chat-user-message'))"));
                    Assert.Equal(0, stream.DisposalCount);
                    Assert.Equal(1, client.StreamingRequests);
                    store.HoldOlderReads = false;
                }
                last.MarkReady();
                complete.MarkReady();
                await turnCompleted.Task.WaitAsync(token);
                await model.DrainHistoryAsync();
                var afterCompletion = await store.ReadSyntheticUsersAsync(session, first, second, token);
                Assert.Equal(beforeCompletion.Select(row => row.Position.Occurrence),
                    afterCompletion.Select(row => row.Position.Occurrence));
                store.ReleaseOlder.TrySetResult();
                await model.DisplayHistoryHydrated;
                Assert.Equal(reattach && !reloadNative ? 2 : 1, browsers.Count);
                Assert.Equal(1, client.StreamingRequests);
                this.output.WriteLine(
                    "Accepted-input stages: canonical distinct users=2; native distinct users=2; " +
                    "both visible before provider completion and older EOF; no resend or full-history replacement.");
            }
            finally
            {
                if (receiptBrowser is not null && receiptHandler is not null)
                    receiptBrowser.JavaScriptMessageReceived -= receiptHandler;
                last.MarkReady();
                complete.MarkReady();
                liveChild?.Complete();
                store.ReleaseOlder.TrySetResult();
                try { window.Close(); }
                finally { ControllableBrowserFactory.Create = previousFactory; }
            }
        });

    private static async Task<HeldCanonicalInputStore> CreateHeldCanonicalInputStoreAsync(
        string session, CancellationToken token)
    {
        var store = new HeldCanonicalInputStore();
        await store.StoreAsync(new() { Agent = new() { AgentSessionId = session }, NewMessages = [] }, token);
        var writer = Guid.NewGuid();
        var head = await store.ClaimCanonicalWriterAsync(session, null, writer, token);
        await store.CommitCanonicalHistoryAsync(new(session, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0,
                Enumerable.Range(0, 2301).Select(index => new AgentCanonicalHistoryRow(
                    new(new() { Sequence = index, Occurrence = "synthetic-seed-" + index }, 1),
                    index == 2300
                        ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(
                            "synthetic-retained-call", "synthetic",
                            new Dictionary<string, object?> { ["original"] = "retained tool body" })])
                        : new ChatMessage(ChatRole.User, "synthetic older " + index))).ToArray())), token);
        return store;
    }

    private static Task<string[]> ReadCanonicalUserElementIdsAsync(
        ChatOutputHtmlModel model, AgentDisplayHistoryMessage[] users)
        => ReadCanonicalElementIdsAsync(model, users.Select(user => user.Position.Occurrence));

    private static async Task<string[]> ReadCanonicalElementIdsAsync(
        ChatOutputHtmlModel model, IEnumerable<string> canonicalOccurrences)
    {
        var state = Assert.IsType<ChatOutputHtmlProjectionState>(typeof(ChatOutputHtmlModel)
            .GetField("state", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model));
        var graph = Assert.IsType<VirtualChatHistoryProjection>(state.VirtualOwner);
        string[]? elementIds = null;
        await graph.ExecuteGraphAsync(() =>
        {
            var occurrences = Assert.IsType<Dictionary<long, AgentDisplayHistoryMessage>>(
                typeof(VirtualChatHistoryProjection).GetField("sourceOccurrences",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(graph));
            var entries = Assert.IsAssignableFrom<System.Collections.IEnumerable>(
                typeof(VirtualChatHistoryProjection).GetField("entries",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(graph)).Cast<object>().ToArray();
            elementIds = canonicalOccurrences.Select(occurrence =>
            {
                var identity = Assert.Single(occurrences,
                    entry => entry.Value.Position.Occurrence == occurrence).Key;
                var entry = Assert.Single(entries, item => (long)item.GetType().GetField("Identity",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(item)! == identity);
                var imported = entry.GetType().GetField("ImportedSlot",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(entry) as RenderSlot;
                return imported?.Model.ElementId ?? "history-" + identity;
            }).ToArray();
        });
        return Assert.IsType<string[]>(elementIds);
    }

    private static async Task SubmitAcceptedInputByEnterAsync(
        AgentChatEditorControl editor, QueueComposerViewModel composer, string text, CancellationToken token)
    {
        var control = Assert.Single(editor.GetVisualDescendants().OfType<QueueComposerControl>(),
            item => ReferenceEquals(item.DataContext, composer));
        var input = Assert.IsType<TextBox>(control.FindControl<TextBox>("InputBox"));
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void DraftChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(QueueComposerViewModel.InputText) && composer.InputText.Length == 0)
                admitted.TrySetResult();
        }
        composer.PropertyChanged += DraftChanged;
        try
        {
            input.Text = text;
            input.CaretIndex = text.Length;
            input.Focus();
            var enter = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                KeyModifiers = KeyModifiers.None,
                Source = input,
            };
            input.RaiseEvent(enter);
            Assert.True(enter.Handled);
            await admitted.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            Assert.Empty(composer.InputText);
            Assert.False(composer.HasSubmissionFeedback);
        }
        finally { composer.PropertyChanged -= DraftChanged; }
    }

    private static ChatOutputHtmlModel ReadAcceptedInputModel(AgentChatOutputControl control)
        => Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
            .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control));

    private sealed class AcceptedInputStreamingClient : IChatClient
    {
        private int streamingRequests;
        internal int StreamingRequests => Volatile.Read(ref this.streamingRequests);
        internal DeterministicTestChatClient Inner { get; } = new();
        private readonly DeterministicTestChatClient boundaryClient = new();
        private ToolResultSteeringMiddleware? boundary;
        internal void Bind(AgentChat chat)
        {
            this.boundaryClient.EnqueueResponse(new ChatResponse());
            this.boundary = new(this.boundaryClient, chat.InputQueueManager);
        }
        internal Task<ChatResponse> InjectAtToolBoundaryAsync(CancellationToken token)
            => this.boundary!.GetResponseAsync(
                [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("synthetic-boundary", "done")])],
                cancellationToken: token);
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
            => this.Inner.GetResponseAsync(messages, options, cancellationToken);
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.streamingRequests);
            return this.Inner.GetStreamingResponseAsync(messages, options, cancellationToken);
        }
        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ToolResultSteeringMiddleware) ? this.boundary : this.Inner.GetService(serviceType, serviceKey);
        public void Dispose()
        {
            this.boundary?.Dispose();
            this.Inner.Dispose();
        }
    }

    private sealed class HeldCanonicalInputStore : IAgentPersistenceStore,
        IAgentDisplayHistoryPrefixStore, IAgentCanonicalHistoryStore
    {
        private readonly InMemoryAgentPersistenceStore inner = new();
        internal bool HoldOlderReads;
        internal TaskCompletionSource OlderEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseOlder { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<AgentDisplayHistoryPage> ReadCanonicalPageAsync(
            ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
        {
            if (this.HoldOlderReads && request.Before is not null)
            {
                this.OlderEntered.TrySetResult();
                await this.ReleaseOlder.Task.WaitAsync(cancellationToken);
            }
            return await this.inner.ReadCanonicalPageAsync(request, cancellationToken);
        }
        internal async Task<AgentDisplayHistoryMessage[]> ReadSyntheticUsersAsync(
            string session, string first, string second, CancellationToken token)
        {
            var head = (await this.ReadCanonicalHeadAsync(session, token))!;
            var snapshot = await this.OpenCanonicalSnapshotAsync(session, head.Cursor, token);
            var found = new List<AgentDisplayHistoryMessage>();
            AgentDisplayHistoryPosition? before = null;
            try
            {
                do
                {
                    var page = await this.ReadCanonicalPageAsync(new() { Snapshot = snapshot, Before = before }, token);
                    found.InsertRange(0, page.Messages.Where(row => row.Message.Role == ChatRole.User &&
                        (row.Message.Text == first || row.Message.Text == second)));
                    before = page.Continuation;
                } while (before is not null);
                return found.ToArray();
            }
            finally { await this.ReleaseDisplayHistoryAsync(snapshot, CancellationToken.None); }
        }
        public ValueTask StoreAsync(StoreRequestAgent request, CancellationToken token = default) => this.inner.StoreAsync(request, token);
        public ValueTask<PersistedAgent?> RestoreAsync(RestoreRequest request, CancellationToken token = default) => this.inner.RestoreAsync(request, token);
        public ValueTask<ChatMessage[]> ReadMessagesAsync(ReadMessagesRequest request, CancellationToken token = default) => this.inner.ReadMessagesAsync(request, token);
        public ValueTask AddSubAgentLinkAsync(string parent, string child, CancellationToken token = default) => this.inner.AddSubAgentLinkAsync(parent, child, token);
        public ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(string parent, CancellationToken token = default) => this.inner.ReadSubAgentChildIdsAsync(parent, token);
        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(ReadMessagesRequest request, CancellationToken token = default) => this.inner.OpenDisplayHistoryAsync(request, token);
        public ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request, CancellationToken token = default) => this.inner.ReadDisplayHistoryAsync(request, token);
        public ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request, CancellationToken token = default) => this.inner.ReadDisplayToolPayloadAsync(request, token);
        public ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot, CancellationToken token = default) => this.inner.ReleaseDisplayHistoryAsync(snapshot, token);
        public ValueTask<AgentDisplayRestoreMessage[]> ReadDisplayRestoreAsync(AgentDisplayHistorySnapshot snapshot, CancellationToken token = default) => this.inner.ReadDisplayRestoreAsync(snapshot, token);
        public ValueTask<AgentDisplayHistoryPage> ReadDisplayOccurrencesAsync(AgentDisplayHistorySnapshot snapshot, IReadOnlyList<AgentDisplayHistoryPosition> positions, CancellationToken token = default) => this.inner.ReadDisplayOccurrencesAsync(snapshot, positions, token);
        public ValueTask<AgentCanonicalHistoryHead?> ReadCanonicalHeadAsync(string session, CancellationToken token = default) => this.inner.ReadCanonicalHeadAsync(session, token);
        public ValueTask<AgentCanonicalHistoryHead> ClaimCanonicalWriterAsync(string session, AgentCanonicalHistoryHead? expected, Guid writer, CancellationToken token = default) => this.inner.ClaimCanonicalWriterAsync(session, expected, writer, token);
        public ValueTask<AgentCanonicalHistoryHead> CommitCanonicalHistoryAsync(AgentCanonicalHistoryWrite request, CancellationToken token = default) => this.inner.CommitCanonicalHistoryAsync(request, token);
        public ValueTask<AgentCanonicalHistoryHead> DiscardTransientCanonicalHistoryAsync(AgentCanonicalHistoryHead head, CancellationToken token = default) => this.inner.DiscardTransientCanonicalHistoryAsync(head, token);
        public ValueTask<AgentDisplayHistorySnapshot> OpenCanonicalSnapshotAsync(string session, AgentCanonicalHistoryCursor cursor, CancellationToken token = default) => this.inner.OpenCanonicalSnapshotAsync(session, cursor, token);
        public ValueTask<AgentCanonicalHistoryChange[]> ReadCanonicalChangesAsync(string session, AgentCanonicalHistoryCursor after, AgentCanonicalHistoryCursor through, int maximumChanges = 64, CancellationToken cancellationToken = default) => this.inner.ReadCanonicalChangesAsync(session, after, through, maximumChanges, cancellationToken);
        public ValueTask<ChatMessage> ReadCanonicalMessageAsync(string session, Guid stream, AgentCanonicalHistoryOccurrence occurrence, CancellationToken token = default) => this.inner.ReadCanonicalMessageAsync(session, stream, occurrence, token);
        public ValueTask<AIContent> ReadCanonicalToolAsync(string session, Guid stream, AgentDisplayToolPayloadReference payload, CancellationToken token = default) => this.inner.ReadCanonicalToolAsync(session, stream, payload, token);
    }
}
