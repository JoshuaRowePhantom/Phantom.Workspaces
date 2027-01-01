using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

[Collection(WebViewTestCollection.Name)]
public sealed class SessionHistoryLoadAcceptanceTests(
    WebViewAppFixture fixture,
    ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NativeHistoryRequest_StaleTargetCannotCompleteFollowingNavigation(bool sameTarget)
        => fixture.InvokeAsync(async () =>
        {
            var token = TestContext.Current.CancellationToken;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var navigating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var browser = new ControllableWebViewControl();
            browser.Ready += (_, _) => ready.TrySetResult();
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.GetProperty("type").GetString() == "navigationProgress")
                    navigating.TrySetResult();
            };
            var window = new Window
            {
                Width = 800, Height = 600, ShowInTaskbar = false,
                Position = new PixelPoint(-4000, -4000), Content = browser,
            };
            try
            {
                window.Show();
                browser.LoadShell("""
                    <html><body>
                    <div id="history-navigation"><input data-history-jump />
                      <span id="history-navigation-state" data-history-count="1000000"></span>
                      <span data-history-target="middle"></span>
                    </div>
                    <div id="chat-history-container">
                      <article id="middle">Message 500000: original middle</article>
                      <article id="last">Message 999999: actual last</article>
                    </div>
                    <script>
                    window.hostBridge = {receiveMessage:()=>{}};
                    document.querySelector('input').addEventListener('keydown', () => {
                      document.getElementById('history-navigation').setAttribute('data-history-pending','');
                      queueMicrotask(() => chrome.webview.postMessage(JSON.stringify({type:'navigationProgress'})));
                    });
                    window.finishNavigation = target => {
                      document.querySelector('[data-history-target]').setAttribute('data-history-target',target);
                      document.getElementById('history-navigation').removeAttribute('data-history-pending');
                    };
                    </script></body></html>
                    """);
                await ready.Task.WaitAsync(token);
                var result = RequestHistoryAsync(browser, "[data-history-jump]",
                    sameTarget ? "500001" : "1000000", token,
                    expectedBody: sameTarget ? "Message 500000:" : "Message 999999:");
                await navigating.Task.WaitAsync(token);
                Assert.False(result.IsCompleted,
                    "A retained matching body is not completion while the actual navigation request remains pending.");
                var expected = sameTarget ? "middle" : "last";
                await browser.InvokeScript($"finishNavigation({JsonSerializer.Serialize(expected)})");
                Assert.Equal(expected, await result);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task ExplicitToolNavigation_WithoutContentSearchPreservesExactCopySelectionAndOwnerRetirement()
        => fixture.InvokeAsync(async () =>
        {
            var store = new InMemoryAgentPersistenceStore();
            await store.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = "native-explicit-tool-search" },
                NewMessages =
                [
                    new(ChatRole.User, "ordinary content"),
                    new(ChatRole.Assistant, [new FunctionCallContent("native-call", "read")]),
                    new(ChatRole.Tool, [new FunctionResultContent("native-call", "complete native body\nexact second line")]),
                    new(ChatRole.Assistant, "ordinary tail"),
                ],
            });
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            var browser = new ControllableWebViewControl();
            var browserReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => browserReady.TrySetResult();
            var previousFactory = ControllableBrowserFactory.Create;
            ControllableBrowserFactory.Create = () => browser;
            var control = new AgentChatOutputControl { DataContext = progress };
            var window = new Window
            {
                Width = 800, Height = 600, ShowInTaskbar = false,
                Position = new PixelPoint(-4000, -4000), Content = control,
            };
            ChatOutputHtmlModel? model = null;
            AgentChat? chat = null;
            try
            {
                window.Show();
                await browserReady.Task;
                await control.BrowserReadyCompleted;
                chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
                {
                    AgentSessionId = "native-explicit-tool-search", ConfiguredStore = store,
                    AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                        """{"kind":"prompt","name":"native-search","model":{"id":"echo","provider":"echo","apiType":"Echo"}}"""),
                    ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                }, progress.Observe);
                await control.HistoryLoaded;
                model = (ChatOutputHtmlModel?)typeof(AgentChatOutputControl)
                    .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control);
                Assert.NotNull(model);
                var jumpTarget = await RequestHistoryAsync(browser, "[data-history-jump]", "3",
                    TestContext.Current.CancellationToken, expectedMessageCount: 4,
                    expectedBody: "complete native body");
                await AssertSelectionAsync(browser, jumpTarget, "exact second line", TestContext.Current.CancellationToken);
                var target = await RequestHistoryAsync(browser, "[data-history-jump]", "3",
                    TestContext.Current.CancellationToken, expectedMessageCount: 4,
                    expectedBody: "complete native body");
                await AssertSelectionAsync(browser, target, "exact second line", TestContext.Current.CancellationToken);
                await AssertCopyAsync(browser, target, ".chat-tool-result",
                    "complete native body\nexact second line", TestContext.Current.CancellationToken);
                await model.DrainHistoryAsync();
                Assert.Equal("true", await browser.InvokeScript(
                    "document.querySelector('[data-history-find], [data-history-tool-find], #history-search-status, #history-tool-search-status') === null"));
                progress.Dispose();
                await model.HistoryProjectionSettled;
            }
            finally
            {
                model?.Dispose();
                window.Close();
                ControllableBrowserFactory.Create = previousFactory;
                if (model is not null) await model.HistoryProjectionSettled;
                if (chat is not null) await chat.DisposeAsync();
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Restore_OneMillionMessages_InitialUsableNativeHistoryIsStrictlyUnderThirtySeconds(bool withTools)
        => fixture.InvokeAsync(async () =>
        {
            const int messageCount = 1_000_000;
            var setup = Stopwatch.StartNew();
            var messages = new ChatMessage[messageCount];
            var timestamp = new DateTimeOffset(2026, 11, 12, 0, 0, 0, TimeSpan.Zero);
            for (var index = 0; index < messages.Length; index++)
                messages[index] = withTools && index % 8 is 1 or 5
                    ? new ChatMessage(ChatRole.Assistant,
                        [new FunctionCallContent($"call-{index}", "read",
                            new Dictionary<string, object?> { ["path"] = $"file-{index}", ["line"] = index })])
                    : withTools && index % 8 is 2 or 6
                    ? new ChatMessage(ChatRole.Tool,
                        [new FunctionResultContent($"call-{index - 1}", $"Tool result {index}: ordered read completed.")])
                    : new ChatMessage(index % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                        $"Message {index}: investigate the session history and preserve ordered results.");
            for (var index = 0; index < messages.Length; index++)
            {
                messages[index].MessageId = $"persisted-message-{index}";
                messages[index].CreatedAt = timestamp.AddTicks(index);
            }
            var store = new InMemoryAgentPersistenceStore();
            await store.StoreAsync(new StoreRequestAgent
            {
                Agent = new PersistedAgent { AgentSessionId = "native-million-message-acceptance" },
                NewMessages = messages,
            });
            setup.Stop();
            var elapsed = Stopwatch.StartNew();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(30));
            var completionToken = TestContext.Current.CancellationToken;
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            using var loggerFactory = new ObservableLoggerFactory();
            var browser = new ControllableWebViewControl();
            var previousFactory = ControllableBrowserFactory.Create;
            ControllableBrowserFactory.Create = () => browser;
            var editor = new AgentChatEditorControl { StartupProgress = progress };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = new Window
            {
                Width = 800,
                Height = 600,
                ShowInTaskbar = false,
                Position = new PixelPoint(-4000, -4000),
                Content = editor,
            };
            AgentChatOutputControl? control = null;
            ChatOutputHtmlModel? model = null;
            ChatOutputHtmlModel? loadingModel = null;
            AgentChat? chat = null;
            Task<AgentChat>? creation = null;
            AgentChat? observedChat = null;
            AgentViewModel? viewModel = null;
            var phase = "bootstrap";
            double bootstrapMilliseconds = 0, restoreMilliseconds = 0, readyMilliseconds = 0;
            double? firstNativeAcknowledgedMilliseconds = null, firstNativeReadbackMilliseconds = null;
            string? firstNativeReadback = null;
            Task? initialNativeObservation = null;
            double initialUsabilityMilliseconds = 0;
            var initiallyUsable = false;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(budget.Token);
                control = Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>());
                control.OutputModelCandidateCreated += candidate => model = candidate;
                await control.BrowserReadyCompleted.WaitAsync(budget.Token);
                loadingModel = (ChatOutputHtmlModel?)typeof(AgentChatOutputControl)
                    .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control);
                Assert.NotNull(loadingModel);
                model = loadingModel;
                await loadingModel.DrainHistoryAsync().WaitAsync(budget.Token);
                initialNativeObservation = ObserveInitialNativeAsync(loadingModel);
                bootstrapMilliseconds = elapsed.Elapsed.TotalMilliseconds;
                phase = "restore with loading control";
                creation = AgentChat.CreateAsync(new InternalCreateAgentChatRequest
                {
                    AgentSessionId = "native-million-message-acceptance",
                    AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                        {"kind":"prompt","name":"million","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}
                        """),
                    ConfiguredStore = store,
                    ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                    CancellationToken = budget.Token,
                }, constructed =>
                {
                    observedChat = constructed;
                    progress.Observe(constructed);
                });
                phase = "initial native content and applied input/cancel";
                await initialNativeObservation.WaitAsync(budget.Token);
                Assert.Equal("true", firstNativeReadback);
                Assert.False(progress.Conversation.IsReady);
                var inputControl = Assert.Single(editor.GetVisualDescendants().OfType<AgentChatInputQueueControl>());
                var input = Assert.IsType<InputQueueViewModel>(inputControl.DataContext);
                Assert.Same(progress.Conversation.InputQueue, input);
                Assert.True(inputControl.IsEffectivelyEnabled);
                Assert.False(loadingModel.HistoryLoaded.IsCompleted);
                // Hold prevents a model turn from changing the exact million-row content oracle.
                // Both commands must be acknowledged by the real runtime, not just enabled in UI.
                await input.HoldAllQueuesAsync(budget.Token);
                var runtimeQueues = Assert.IsAssignableFrom<IAgentChat>(observedChat).InputQueues;
                var queueId = runtimeQueues.DefaultQueue.Snapshot.QueueId;
                var submitted = await input.AppendToQueueAsync(queueId,
                    [new TextContent("input applied before ordinary history EOF")], budget.Token);
                Assert.Equal(AgentInputQueueCommandStatus.Applied, submitted.Status);
                var queued = Assert.Single(runtimeQueues.DefaultQueue.Snapshot.Items);
                Assert.Equal("input applied before ordinary history EOF", Assert.Single(queued.Messages).Text);
                var cancelled = await input.RemoveQueueItemAsync(queueId, queued.ItemId, budget.Token);
                Assert.Equal(AgentInputQueueCommandStatus.Applied, cancelled.Status);
                Assert.Empty(runtimeQueues.DefaultQueue.Snapshot.Items);
                Assert.False(loadingModel.HistoryLoaded.IsCompleted);
                initialUsabilityMilliseconds = elapsed.Elapsed.TotalMilliseconds;
                Assert.True(initialUsabilityMilliseconds < 30000,
                    $"Initial native content and APPLIED input/cancel took {initialUsabilityMilliseconds:F3}ms.");
                initiallyUsable = true;
                // The approved 30-second limit ends only after applied input/cancel. Hydration,
                // exact inspection and retirement retain the runner's independent cancellation.
                budget.CancelAfter(Timeout.InfiniteTimeSpan);
                output.WriteLine($"INITIAL usable tools={withTools}; native content + APPLIED enqueue/remove={initialUsabilityMilliseconds:F3}ms; EOF pending=true.");
                phase = "runtime history populated";
                chat = await creation.WaitAsync(completionToken);
                await chat.HistoryPopulated.WaitAsync(completionToken);
                restoreMilliseconds = elapsed.Elapsed.TotalMilliseconds;
                phase = "ready view model construction";
                viewModel = new AgentViewModel(chat, "million-message-acceptance", "", loggerFactory,
                    TaskScheduler.FromCurrentSynchronizationContext(), startupProgress: progress);
                progress.CompleteReady(viewModel);
                await control.BrowserReadyCompleted.WaitAsync(completionToken);
                Assert.Same(input, viewModel.InputQueue);
                Assert.Same(control, Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>()));
                phase = "ready source complete hydration";
                await control.HistoryLoaded.WaitAsync(completionToken);
                Assert.NotNull(model);
                Assert.Same(loadingModel, model);
                Assert.Same(viewModel, progress.ReadyAgent);
                phase = "ready source drain";
                await model.DrainHistoryAsync().WaitAsync(completionToken);
                readyMilliseconds = elapsed.Elapsed.TotalMilliseconds;
                output.WriteLine($"HYDRATED EXACT tools={withTools}; messages={model.LogicalHistoryCount}; metadata visits={model.HistoryMetadataVisits}; EOF+owner drain={readyMilliseconds:F3}ms; inspection/retirement still pending.");
                phase = "native navigation, document absence and selection";
                Assert.Equal(messageCount, model.LogicalHistoryCount);
                Assert.Equal(messageCount, model.HistoryMetadataVisits);
                browser.FlushPendingMessages();
                var firstTarget = await RequestHistoryAsync(browser, "[data-history-jump]", "1", completionToken);
                browser.FlushPendingMessages();
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const first = document.getElementById({{JsonSerializer.Serialize(firstTarget)}});
                      return !!first && first.textContent.includes('Message 0:') &&
                        document.querySelectorAll('#chat-history-container .chat-message').length <= 200;
                    })()
                    """).WaitAsync(budget.Token));
                await AssertSelectionAsync(browser, firstTarget, "Message 0:", completionToken);
                await AssertCopyAsync(browser, firstTarget, ".chat-text",
                    messages[0].Text!, completionToken);
                if (withTools)
                {
                    phase = "explicit tool navigation and disclosure for first result";
                    var firstToolTarget = await RequestHistoryAsync(browser, "[data-history-jump]", "3",
                        completionToken, expectedBody: "Tool result 2:");
                    browser.FlushPendingMessages();
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const owner = document.getElementById({{JsonSerializer.Serialize(firstToolTarget)}});
                          return !!owner && owner.textContent.includes('Tool result 2:') &&
                            owner.getBoundingClientRect().height > 0 &&
                            document.querySelectorAll('#chat-history-container .chat-message').length <= 200;
                        })()
                        """).WaitAsync(budget.Token));
                    await AssertSelectionAsync(browser, firstToolTarget, "Tool result 2:", completionToken);
                    await AssertCopyAsync(browser, firstToolTarget, ".chat-tool-result",
                        "Tool result 2: ordered read completed.", completionToken);
                }
                var middleTarget = await RequestHistoryAsync(browser, "[data-history-jump]", "500001", completionToken);
                browser.FlushPendingMessages();
                await AssertSelectionAsync(browser, middleTarget, "Message 500000:", completionToken);
                await AssertCopyAsync(browser, middleTarget, ".chat-text",
                    messages[500000].Text!, completionToken);
                Assert.Equal(middleTarget, await RequestHistoryAsync(browser, "[data-history-jump]", "500001",
                    completionToken, expectedBody: "Message 500000:"));
                browser.FlushPendingMessages();
                await AssertSelectionAsync(browser, middleTarget, "Message 500000:", completionToken);
                if (withTools)
                {
                    var middleToolTarget = await RequestHistoryAsync(browser, "[data-history-jump]", "500003",
                        completionToken, expectedBody: "Tool result 500002:");
                    browser.FlushPendingMessages();
                    await AssertSelectionAsync(browser, middleToolTarget, "Tool result 500002:", completionToken);
                    await AssertCopyAsync(browser, middleToolTarget, ".chat-tool-result",
                        "Tool result 500002: ordered read completed.", completionToken);
                    phase = "retained tool navigation for middle result";
                    Assert.Equal(middleToolTarget, await RequestHistoryAsync(browser, "[data-history-jump]", "500003",
                        completionToken, expectedBody: "Tool result 500002:"));
                    browser.FlushPendingMessages();
                    await AssertSelectionAsync(browser, middleToolTarget, "Tool result 500002:", completionToken);
                }
                var lastTarget = await RequestHistoryAsync(browser, "[data-history-jump]", "1000000",
                    completionToken, expectedBody: "Message 999999:");
                Assert.Equal("true", await browser.InvokeScript(
                    "document.querySelector('[data-history-find], [data-history-tool-find], #history-search-status, #history-tool-search-status') === null"));
                browser.FlushPendingMessages();
                var usable = await browser.InvokeScript($$"""
                    (() => {
                      const history = document.getElementById('chat-history-container');
                      const messages = history.querySelectorAll('.chat-message');
                      const last = document.getElementById({{JsonSerializer.Serialize(lastTarget)}});
                      const state = document.getElementById('history-navigation-state');
                      if (messages.length < 1 || messages.length > 200 || !last ||
                          state.getAttribute('data-history-count') !== '1000000') return false;
                      if (!last.textContent.includes('Message 999999:')) return false;
                      last.scrollIntoView();
                      last.tabIndex = 0;
                      last.focus();
                      const selection = window.getSelection();
                      selection.selectAllChildren(last);
                      return document.activeElement === last &&
                        selection.toString().includes('Message 999999:') &&
                        last.getBoundingClientRect().height > 0;
                    })()
                    """).WaitAsync(budget.Token);
                var boundedModels = model.HistorySlots.Count;
                var metadataVisits = model.HistoryMetadataVisits;
                await AssertCopyAsync(browser, lastTarget, ".chat-text",
                    messages[999999].Text!, completionToken);
                phase = "actual source owner retirement";
                progress.Dispose();
                await loadingModel.HistoryProjectionSettled.WaitAsync(budget.Token);
                elapsed.Stop();
                await initialNativeObservation;
                WriteInitializationCheckpoints();
                output.WriteLine($"COMPLETE EXACT messages={messageCount}; tools={withTools}; raw fixture/store setup={setup.Elapsed.TotalMilliseconds:F3}ms; production editor bootstrap+startup rendering+retained ready transition, first/middle/last navigation, full-history search, exact full-copy, tool-owner readback, native selection and actual owner retirement={elapsed.Elapsed.TotalMilliseconds:F3}ms; initial usability={initialUsabilityMilliseconds:F3}ms; bounded models={boundedModels}; metadata visits={metadataVisits}; working set={Process.GetCurrentProcess().WorkingSet64}.");
                output.WriteLine($"Cumulative measured phases: bootstrap={bootstrapMilliseconds:F3}ms; restore={restoreMilliseconds:F3}ms; ready={readyMilliseconds:F3}ms; native readback={elapsed.Elapsed.TotalMilliseconds:F3}ms.");
                Assert.Equal(messageCount, chat.History.Count);
                Assert.Equal("true", usable);
                Assert.True(initiallyUsable);
                Assert.True(model.DisplayHistoryHydrated.IsCompletedSuccessfully);
            }
            catch (OperationCanceledException exception) when (!initiallyUsable && budget.IsCancellationRequested)
            {
                elapsed.Stop();
                WriteInitializationCheckpoints();
                output.WriteLine($"FAIL: EXACT fixture messages={messageCount}; setup={setup.Elapsed.TotalMilliseconds:F3}ms; phase={phase}; native completion deadline elapsed={elapsed.Elapsed.TotalMilliseconds:F3}ms; bootstrap={bootstrapMilliseconds:F3}ms; restore={restoreMilliseconds:F3}ms; ready={readyMilliseconds:F3}ms; managed slots={model?.HistorySlots.Count ?? 0}; working set={Process.GetCurrentProcess().WorkingSet64}.");
                output.WriteLine($"Synthetic owner state: runtime history={observedChat?.History.Count ?? 0}; runtime populated={observedChat?.HistoryPopulated.Status}; loading recent ready={loadingModel?.InitialDisplayReady.Status}; loading hydrated={loadingModel?.HistoryLoaded.Status}; loading settled={loadingModel?.HistoryProjectionSettled.Status}; loading metadata visits={loadingModel?.HistoryMetadataVisits ?? 0}; initiating cancellation={exception}.");
                Assert.Fail($"Initial usable native history for exactly {messageCount} messages did not complete strictly below 30000ms (elapsed {elapsed.Elapsed.TotalMilliseconds:F3}ms).");
            }
            finally
            {
                if (chat is null && creation is not null)
                {
                    budget.Cancel();
                    try { chat = await creation; }
                    catch (OperationCanceledException) when (budget.IsCancellationRequested) { }
                }
                model?.Dispose();
                window.Close();
                ControllableBrowserFactory.Create = previousFactory;
                if (model is not null)
                    await model.HistoryProjectionSettled;
                if (loadingModel is not null)
                    await loadingModel.HistoryProjectionSettled;
                if (viewModel is not null)
                    await viewModel.DisposeAsync();
                else if (chat is not null)
                    await chat.DisposeAsync();
                if (initialNativeObservation is not null)
                {
                    try { await initialNativeObservation; }
                    catch (OperationCanceledException) when (budget.IsCancellationRequested)
                    {
                        output.WriteLine("Initial native observation cancelled by the unchanged acceptance deadline.");
                    }
                }
            }

            async Task ObserveInitialNativeAsync(ChatOutputHtmlModel original)
            {
                await original.InitialDisplayReady.WaitAsync(budget.Token);
                firstNativeAcknowledgedMilliseconds = elapsed.Elapsed.TotalMilliseconds;
                firstNativeReadback = await browser.InvokeScript("""
                    (() => {
                      const rows = document.querySelectorAll('#chat-history-container .chat-message');
                      return rows.length > 0 && rows.length <= 200 &&
                        Array.from(rows).some(row => row.getBoundingClientRect().height > 0);
                    })()
                    """).WaitAsync(budget.Token);
                firstNativeReadbackMilliseconds = elapsed.Elapsed.TotalMilliseconds;
            }

            void WriteInitializationCheckpoints()
            {
                output.WriteLine($"Initial native ACK={firstNativeAcknowledgedMilliseconds:F3}ms; readback={firstNativeReadbackMilliseconds:F3}ms; visible bounded native content={firstNativeReadback}; full EOF is a separate retained acceptance stage.");
                if (store.LargestCanonicalCommitTimings is { } commit)
                    output.WriteLine($"Canonical seed: rows={commit.Rows}; prepare={commit.Prepare.TotalMilliseconds:F3}ms; digest={commit.Digest.TotalMilliseconds:F3}ms; order={commit.Order.TotalMilliseconds:F3}ms; publish={commit.Publish.TotalMilliseconds:F3}ms.");
                output.WriteLine($"Owned post-seed acknowledgement={store.CanonicalIngestionDuration.TotalMilliseconds:F3}ms; uncovered occurrence lookups={store.CanonicalIngressOccurrenceLookups}; accepted-cut metadata work is not a heap or constant-work measurement.");
                foreach (var checkpoint in observedChat?.InitializationCheckpoints ?? [])
                    output.WriteLine($"Owned initialization stage={checkpoint.Stage}; started={checkpoint.Started.TotalMilliseconds:F3}ms; duration={checkpoint.Duration.TotalMilliseconds:F3}ms; history BEFORE cleanup={checkpoint.HistoryCount}; completed={checkpoint.Completed}; failure type={checkpoint.FailureType}; cancellation requested={checkpoint.CancellationRequested}; initiating stack={checkpoint.FailureStack}.");
            }
        });

    internal static async Task AssertCopyAsync(ControllableWebViewControl browser, string target,
        string selector, string expected, CancellationToken cancellation)
    {
        var copied = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Readback(object? sender, string body)
        {
            using var document = JsonDocument.Parse(body);
            var message = document.RootElement;
            if (message.TryGetProperty("type", out var type) && type.GetString() == "nativeHistoryCopied")
                copied.TrySetResult(message.GetProperty("text").GetString()!);
        }
        browser.JavaScriptMessageReceived += Readback;
        try
        {
            Assert.Equal("true", await browser.InvokeScript($$"""
                (() => {
                  Object.defineProperty(navigator, 'clipboard', { configurable: true, value: {
                    writeText: text => {
                      window.chrome.webview.postMessage(JSON.stringify({type:'nativeHistoryCopied', text}));
                      return Promise.resolve();
                    }
                  } });
                  const content = document.getElementById({{JsonSerializer.Serialize(target)}})
                    .querySelector({{JsonSerializer.Serialize(selector)}});
                  const button = content?.querySelector('.copy-gutter-btn');
                  if (!button) return false;
                  button.click();
                  return true;
                })()
                """).WaitAsync(cancellation));
            Assert.Equal(expected, await copied.Task.WaitAsync(cancellation));
        }
        finally { browser.JavaScriptMessageReceived -= Readback; }
    }

    private static async Task AssertSelectionAsync(ControllableWebViewControl browser, string target,
        string text, CancellationToken cancellation)
    {
        Assert.Equal("true", await browser.InvokeScript($$"""
            (() => {
              const element = document.getElementById({{JsonSerializer.Serialize(target)}});
              if (!element || !element.textContent.includes({{JsonSerializer.Serialize(text)}}) ||
                  document.querySelectorAll('#chat-history-container .chat-message').length > 200) return false;
              element.scrollIntoView();
              element.tabIndex = 0;
              element.focus();
              window.getSelection().selectAllChildren(element);
              return document.activeElement === element && element.getBoundingClientRect().height > 0 &&
                window.getSelection().toString().includes({{JsonSerializer.Serialize(text)}});
            })()
            """).WaitAsync(cancellation));
    }

    private static async Task<string> RequestHistoryAsync(ControllableWebViewControl browser, string selector,
        string value, CancellationToken cancellation, int expectedMessageCount = 1_000_000,
        string? expectedBody = null)
    {
        var applied = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestId = Guid.NewGuid().ToString("N");
        void Readback(object? sender, string body)
        {
            using var document = JsonDocument.Parse(body);
            var message = document.RootElement;
            if (message.TryGetProperty("type", out var type) && type.GetString() == "nativeHistoryApplied" &&
                message.GetProperty("requestId").GetString() == requestId)
            {
                if (message.TryGetProperty("failure", out var failure))
                    applied.TrySetException(new InvalidOperationException(
                        $"Production native request {selector}={value}: {failure.GetString()}"));
                else applied.TrySetResult(message.GetProperty("target").GetString()!);
            }
        }
        browser.JavaScriptMessageReceived += Readback;
        try
        {
            // Observe the native DOM result of the production control's own navigation handler.
            await browser.InvokeScript($$"""
                (() => {
                  const navigation = document.getElementById('history-navigation');
                  const observer = new MutationObserver(() => {
                    const marker = navigation.querySelector('[data-history-target]');
                    const state = document.getElementById('history-navigation-state');
                    const target = marker?.getAttribute('data-history-target');
                    if (target && !navigation.hasAttribute('data-history-pending') &&
                        state.getAttribute('data-history-count') === {{JsonSerializer.Serialize(expectedMessageCount.ToString(System.Globalization.CultureInfo.InvariantCulture))}} &&
                        document.getElementById(target) &&
                        ({{JsonSerializer.Serialize(expectedBody)}} === null ||
                         document.getElementById(target).textContent.includes({{JsonSerializer.Serialize(expectedBody)}}))) {
                      observer.disconnect();
                      window.chrome.webview.postMessage(JSON.stringify({
                        type:'nativeHistoryApplied', target, requestId:{{JsonSerializer.Serialize(requestId)}}
                      }));
                    }
                  });
                  observer.observe(navigation, {childList:true,subtree:true,attributes:true,
                    attributeFilter:['data-history-target','data-history-pending','data-history-count']});
                  if ({{JsonSerializer.Serialize(expectedBody)}} !== null) {
                    observer.observe(document.getElementById('chat-history-container'), {childList:true,subtree:true,characterData:true});
                  }
                  const input = document.querySelector({{JsonSerializer.Serialize(selector)}});
                  input.value = {{JsonSerializer.Serialize(value)}};
                  input.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter',bubbles:true}));
                  return true;
                })()
                """).WaitAsync(cancellation);
            return await applied.Task.WaitAsync(cancellation);
        }
        finally { browser.JavaScriptMessageReceived -= Readback; }
    }
}
