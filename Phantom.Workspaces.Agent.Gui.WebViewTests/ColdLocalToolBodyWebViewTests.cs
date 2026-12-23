using System.Collections.Specialized;
using System.Reflection;
using System.Text.Json;
using AgentSchema;
using Avalonia.VisualTree;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Fact]
    public Task LocalCold_OriginalEditorRunsAndCancelsProviderWhileBackfillAndActualBodyReadAreHeld()
        => this.fixture.InvokeAsync(async () =>
        {
            const int rows = 2301;
            var token = TestContext.Current.CancellationToken;
            var store = new ProductionPrefixStore { FailFirstOlderRead = true };
            await store.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = "cold-local-native" },
                NewMessages = Enumerable.Range(0, rows)
                    .Select(index => new ChatMessage(ChatRole.User, $"cold ordinary {index}")).ToArray(),
            });
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            using var logger = new ObservableLoggerFactory();
            var provider = new DeterministicTestChatClient();
            var stream = provider.EnqueueStreamingResponse();
            var call = new FunctionCallContent("cold-provider-call", "synthetic",
                new Dictionary<string, object?> { ["complete"] = new string('a', 131072) });
            var result = new FunctionResultContent(call.CallId,
                JsonSerializer.SerializeToElement(new { complete = new string('r', 131072) }));
            stream.EnqueueUpdate(new() { Role = ChatRole.Assistant, Contents = [call] });
            stream.EnqueueUpdate(new() { Role = ChatRole.Tool, Contents = [result] });
            var following = stream.EnqueueUpdate(new(ChatRole.Assistant, "must not execute after cancellation"),
                isReady: false);
            stream.Complete(isReady: false);
            var browser = new ControllableWebViewControl { EnableRenderCompletionGating = false };
            browser.AddStartupScript(NativeReceiverObservationScript + """
                window.coldWork = { bytes: 0 };
                observeNativeReceiver(message => {
                  coldWork.bytes += new TextEncoder().encode(message).length;
                });
                Object.defineProperty(navigator, 'clipboard', { configurable: true, value: {
                  writeText: text => { window.coldCopy = text; return Promise.resolve(); }
                } });
                """);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            TaskCompletionSource? scrollDetached = null;
            browser.JavaScriptMessageReceived += (_, body) =>
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.TryGetProperty("type", out var type) &&
                    type.GetString() == "scrollState" &&
                    !message.RootElement.GetProperty("atBottom").GetBoolean())
                    scrollDetached?.TrySetResult();
            };
            var creations = 0;
            var previousFactory = ControllableBrowserFactory.Create;
            ControllableBrowserFactory.Create = () => { Assert.Equal(1, ++creations); return browser; };
            var editor = new AgentChatEditorControl { StartupProgress = progress };
            var window = CreateOffscreenWindow(editor);
            AgentChat? chat = null;
            AgentViewModel? agent = null;
            ChatOutputHtmlModel? model = null;
            Task<AIContent>? actualRead = null;
            Exception? primaryFailure = null;
            var phase = "opening original editor";
            using var releaseRead = new ManualResetEventSlim();
            try
            {
                window.Show();
                await ready.Task.WaitAsync(token);
                var control = Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>());
                await control.BrowserReadyCompleted;
                ChatOutputHtmlModel CurrentModel() => Assert.IsType<ChatOutputHtmlModel>(
                    typeof(AgentChatOutputControl).GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(control));
                model = CurrentModel();
                await model.DrainHistoryAsync();
                await browser.InvokeScript("window.coldDocument = document");
                phase = "constructing real chat";
                chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
                {
                    AgentSessionId = "cold-local-native",
                    ConfiguredStore = store,
                    ClientOverride = provider,
                    ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                    AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                        """{"kind":"prompt","name":"cold-local","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
                }, progress.Observe);
                await model.InitialDisplayReady.WaitAsync(token);
                phase = "holding older read";
                await store.Display.OlderReadEntered.Task.WaitAsync(token);
                var firstHydration = model.DisplayHistoryHydrated;
                Assert.False(firstHydration.IsCompleted);
                Assert.Same(model, CurrentModel());
                var graph = model.GraphRetirement;
                await WaitForNativeHistoryConditionAsync(browser, "document.body.textContent.includes('cold ordinary 2300')");
                var initialBytes = await browser.InvokeScript("coldWork.bytes");
                agent = new AgentViewModel(chat, "cold-local", "", logger,
                    TaskScheduler.FromCurrentSynchronizationContext(), startupProgress: progress);
                progress.CompleteReady(agent);
                phase = "ready owner and early search";
                agent.AutoScrollEnabled = false;
                // Ready publication need not leave the cold viewport at the bottom.
                // Establish a real scroll range before testing an upward user scroll.
                await browser.InvokeScript("window.scrollTo(0, document.scrollingElement.scrollHeight)");
                await WaitForNativeHistoryConditionAsync(browser, """
                    document.scrollingElement.scrollTop > 0 &&
                    Math.abs(document.scrollingElement.scrollTop -
                      (document.scrollingElement.scrollHeight - innerHeight)) <= 1
                    """);
                scrollDetached = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await browser.InvokeScript("""
                    window.coldBeforeDetach = { top: document.scrollingElement.scrollTop,
                      maximum: document.scrollingElement.scrollHeight - innerHeight };
                    window.dispatchEvent(new WheelEvent('wheel', {deltaY: -100}));
                    window.scrollBy(0, -100);
                    """);
                this.output.WriteLine("COLD original detach facts " + await browser.InvokeScript("""
                    ({ before: coldBeforeDetach, top: document.scrollingElement.scrollTop,
                       maximum: document.scrollingElement.scrollHeight - innerHeight })
                    """));
                Assert.Equal("true", await browser.InvokeScript(
                    "document.scrollingElement.scrollTop < coldBeforeDetach.top"));
                await scrollDetached.Task.WaitAsync(token);
                await WaitForFrameSyncAsync(browser);
                await browser.InvokeScript("""
                    window.coldRecent = Array.from(document.querySelectorAll('.chat-message'))
                      .find(node => node.textContent.includes('cold ordinary 2300'));
                    coldRecent.dispatchEvent(new MouseEvent('mousedown', {bubbles:true}));
                    coldRecent.scrollIntoView({block:'center'});
                    coldRecent.tabIndex = 0;
                    coldRecent.style.maxHeight = '32px';
                    coldRecent.style.overflow = 'auto';
                    coldRecent.focus({preventScroll: true});
                    window.getSelection().selectAllChildren(coldRecent);
                    coldRecent.scrollTop = 8;
                    window.coldRecentScroll = coldRecent.scrollTop;
                    window.coldSelection = window.getSelection().toString();
                    window.coldScroll = document.scrollingElement.scrollTop;
                    window.coldRecentTop = coldRecent.getBoundingClientRect().top;
                    coldRecent.dispatchEvent(new MouseEvent('mouseup', {bubbles:true}));
                    true
                    """);
                this.output.WriteLine("COLD initial interaction " + await browser.InvokeScript("""
                    ({ scroll: coldScroll, recentTop: coldRecentTop,
                       maximum: document.scrollingElement.scrollHeight - innerHeight })
                    """));
                Assert.Equal("true", await browser.InvokeScript(
                    "document.querySelector('[data-history-find], [data-history-tool-find], #history-search-status, #history-tool-search-status') === null"));
                var inputQueue = Assert.IsType<InputQueueViewModel>(agent.InputQueue);
                phase = "submitting composer";
                inputQueue.DefaultComposer.InputText = "actual cold composer input";
                Assert.True(await inputQueue.DefaultComposer.SubmitAsync(token));
                await following.WaitForClaimedAsync(token);
                phase = "observing native provider result";
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelector('.chat-tool-result [data-display-tool-payload]') !== null");
                await model.DrainHistoryAsync();
                Assert.Contains(provider.LastRequestMessages, message => message.Text == "actual cold composer input");
                Assert.False(store.Display.ReleaseOlderReads.Task.IsCompleted);
                var local = Assert.IsType<LocalAgentToolBodyOwner>(model.LocalToolBodies);
                await browser.InvokeScript("""
                    window.coldTool = document.querySelector('.chat-tool-result [data-display-tool-payload]')
                      .closest('.chat-tool-result');
                    """);
                using var address = JsonDocument.Parse(Assert.IsType<string>(await browser.InvokeScript("""
                    ({ payload: coldTool.querySelector('[data-display-tool-payload]').getAttribute('data-display-tool-payload'),
                       target: coldTool.id })
                    """)));
                var capture = Assert.IsType<ChatOutputLazyToolBody.LiveCapture>(
                    JsonSerializer.Deserialize<ChatOutputLazyToolBody.LiveCapture>(
                        address.RootElement.GetProperty("payload").GetString()!));
                var reference = capture.Reference;
                var target = address.RootElement.GetProperty("target").GetString()!;
                Assert.Contains(reference, local.CurrentReferences());
                phase = "acquiring actual private read";
                var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                local.BeforeReadCapture = () =>
                {
                    local.BeforeReadCapture = null;
                    readEntered.TrySetResult();
                    releaseRead.Wait(token);
                };
                actualRead = local.ReadAsync(reference, token);
                await readEntered.Task.WaitAsync(token);
                var turnRetired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += (_, _) =>
                {
                    if (chat.RunningItems.Count == 0) turnRetired.TrySetResult();
                };
                agent.InterruptCommand.Execute(null);
                phase = "observing actual provider cancellation";
                await stream.WaitForDisposalAsync(token);
                await turnRetired.Task.WaitAsync(token);
                await model.DrainHistoryAsync();
                Assert.Equal("true", await browser.InvokeScript("""
                    coldTool.isConnected && coldTool === document.getElementById(coldTool.id) &&
                    !coldTool.hasAttribute('data-details-target') &&
                    coldTool.querySelector('[data-display-tool-payload]') !== null
                    """));
                Assert.Empty(local.CurrentReferences());
                Assert.False(actualRead.IsCompleted);
                using (var caller = new CancellationTokenSource())
                {
                    var waiting = actualRead.WaitAsync(caller.Token);
                    caller.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
                }
                Assert.False(actualRead.IsCompleted);
                Assert.Equal(1, local.RetainedCount);
                Assert.False(store.Display.ReleaseOlderReads.Task.IsCompleted);
                Assert.False(firstHydration.IsCompleted);
                phase = "disclosing promoted live body while private and storage reads remain blocked";
                var beforeDisclosure = await browser.InvokeScript("coldWork.bytes");
                await browser.InvokeScript("""
                    for (let item = coldTool; item; item = item.parentElement?.closest('details')) item.open = true;
                    """);
                await WaitForNativeHistoryConditionAsync(browser, "coldTool.hasAttribute('data-details-target')");
                var complete = ((JsonElement)result.Result!).GetProperty("complete").GetString()!;
                await AssertNativeToolPayloadAsync(browser, target, result, "complete: " + complete);
                await browser.InvokeScript("coldTool.querySelector('.copy-gutter-btn').click()");
                await WaitForNativeHistoryConditionAsync(browser, "window.coldCopy !== undefined");
                this.output.WriteLine("COLD copy facts " + await browser.InvokeScript($$"""
                    ({ length: coldCopy.length,
                       complete: coldCopy.includes({{JsonSerializer.Serialize("complete: " + complete)}}),
                       payload: coldCopy.includes({{JsonSerializer.Serialize(complete)}}),
                       connected: coldTool.isConnected, same: coldTool === document.getElementById(coldTool.id),
                       open: coldTool.open,
                       closedParents: Array.from(document.querySelectorAll('details:not([open])'))
                         .filter(parent => parent.contains(coldTool)).length })
                    """));
                Assert.Equal("true", await browser.InvokeScript($$"""
                    coldCopy.includes({{JsonSerializer.Serialize("complete: " + complete)}}) &&
                    coldTool.isConnected && coldTool === document.getElementById(coldTool.id)
                    """));
                this.output.WriteLine($"COLD disclosure native counters before={beforeDisclosure}; " +
                    $"after={await browser.InvokeScript("coldWork.bytes")}; actual private read still held.");
                Assert.False(actualRead.IsCompleted);
                Assert.False(store.ReleaseBody.Task.IsCompleted);
                releaseRead.Set();
                phase = "joining actual read";
                var capturedRead = await actualRead;
                Assert.Equal(JsonSerializer.Serialize<AIContent>(result), JsonSerializer.Serialize(capturedRead));
                Assert.Equal(0, local.RetainedCount);
                Assert.Same(model, CurrentModel());
                Assert.Same(graph, model.GraphRetirement);
                Assert.True(progress.Conversation.IsReady);
                await WaitForFrameSyncAsync(browser);
                this.output.WriteLine("COLD retained anchor facts " + await browser.InvokeScript("""
                    ({ top: coldRecent.getBoundingClientRect().top, expectedTop: coldRecentTop,
                       scroll: document.scrollingElement.scrollTop, expectedScroll: coldScroll,
                       recentScroll: coldRecent.scrollTop, expectedRecentScroll: coldRecentScroll,
                       maximum: document.scrollingElement.scrollHeight - innerHeight })
                    """));
                Assert.Equal("true", await browser.InvokeScript("""
                    Math.abs(coldRecent.getBoundingClientRect().top - coldRecentTop) < 1
                    """));
                store.Display.ReleaseOlderReads.TrySetResult();
                phase = "retrying ordinary backfill";
                await Assert.ThrowsAsync<IOException>(() => firstHydration);
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelector('[data-display-history-retry]') !== null");
                await browser.InvokeScript("document.querySelector('[data-display-history-retry]').click()");
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.getElementById('history-loading-state').textContent.startsWith('History loaded (')");
                await model.DisplayHistoryHydrated;
                phase = "checking exact EOF and original interaction";
                await model.DrainHistoryAsync();
                Assert.Equal("true", await browser.InvokeScript(
                    "document.querySelector('[data-history-find], [data-history-tool-find], #history-search-status, #history-tool-search-status') === null"));
                var all = await model.CaptureCanonicalDisplayHistoryAsync();
                Assert.Equal(Enumerable.Range(0, rows).Select(index => $"cold ordinary {index}"),
                    all.Take(rows).Select(item => Assert.IsType<TextContent>(Assert.Single(item.Contents)).Text));
                Assert.DoesNotContain(all.SelectMany(item => item.Contents).OfType<TextContent>(),
                    text => text.Text == "must not execute after cancellation");
                var projectedTools = all.SelectMany(item => item.Contents)
                    .Where(content => content is FunctionCallContent or FunctionResultContent).ToArray();
                Assert.Collection(projectedTools, content => AssertPromotedBody(content, call),
                    content => AssertPromotedBody(content, result));
                static void AssertPromotedBody(AIContent projection, AIContent expected)
                {
                    var available = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(projection));
                    Assert.Equal(available.Reference, AgentDisplayHistorySerialization.LazyPayloadReference(projection));
                    Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(available.Content));
                }
                var canonical = chat.History;
                Assert.Contains(canonical.SelectMany(item => item.Contents).OfType<FunctionCallContent>(),
                    value => JsonSerializer.Serialize(value) == JsonSerializer.Serialize(call));
                Assert.Contains(canonical.SelectMany(item => item.Contents).OfType<FunctionResultContent>(),
                    value => JsonSerializer.Serialize(value) == JsonSerializer.Serialize(result));
                this.output.WriteLine("COLD final interaction " + await browser.InvokeScript("""
                    ({ document: document === coldDocument, recent: coldRecent.isConnected,
                       sameRecent: coldRecent === document.getElementById(coldRecent.id),
                       focus: document.activeElement === coldRecent,
                       active: document.activeElement.id,
                       selection: window.getSelection().toString() === coldSelection,
                       scroll: document.scrollingElement.scrollTop, expectedScroll: coldScroll,
                       recentScroll: coldRecent.scrollTop, expectedRecentScroll: coldRecentScroll,
                       recentTop: coldRecent.getBoundingClientRect().top, expectedTop: coldRecentTop,
                       maximum: document.scrollingElement.scrollHeight - innerHeight,
                       tool: coldTool.isConnected, sameTool: coldTool === document.getElementById(coldTool.id),
                       open: coldTool.open })
                    """));
                Assert.Equal("true", await browser.InvokeScript("""
                    document === coldDocument && coldRecent.isConnected &&
                    coldRecent === document.getElementById(coldRecent.id) &&
                    document.activeElement === coldRecent &&
                    window.getSelection().toString() === coldSelection &&
                    coldRecentScroll === 8 && coldRecent.scrollTop === coldRecentScroll &&
                    Math.abs(coldRecent.getBoundingClientRect().top - coldRecentTop) < 1 &&
                    coldTool.isConnected && coldTool === document.getElementById(coldTool.id) && coldTool.open
                    """));
                Assert.Equal(1, creations);
                Assert.Equal(2, store.OlderRequests.Count);
                Assert.Equal(store.OlderRequests[0], store.OlderRequests[1]);
                Assert.Same(model, CurrentModel());
                Assert.Same(graph, model.GraphRetirement);
                this.output.WriteLine($"COLD actual first native UTF8={initialBytes}; " +
                    $"provider/conflator immutable input estimate={model.CapturedRunningInputBytes}; " +
                    $"tool metadata estimate={local.ProjectedMetadataByteEstimate}; " +
                    $"native through actual cancellation and EOF={await browser.InvokeScript("coldWork.bytes")}; " +
                    "ordinary EOF/readiness/search/retry and composer/provider cancellation observed; actual read joined.");
            }
            catch (Exception error)
            {
                primaryFailure = error;
                this.output.WriteLine($"COLD primary phase={phase}; type={error.GetType().FullName}; stack={error.StackTrace}");
                throw;
            }
            finally
            {
                ControllableBrowserFactory.Create = previousFactory;
                releaseRead.Set();
                store.Display.ReleaseOlderReads.TrySetResult();
                store.ReleaseBody.TrySetResult();
                var failures = new List<Exception>();
                async Task RetireAsync(Func<Task> retire)
                {
                    try { await retire(); }
                    catch (Exception error)
                    {
                        if (!failures.Any(previous => ReferenceEquals(previous, error))) failures.Add(error);
                    }
                }
                if (actualRead is not null) await RetireAsync(async () => await actualRead);
                await RetireAsync(() => { window.Close(); return Task.CompletedTask; });
                if (model is not null) await RetireAsync(() => model.HistoryProjectionSettled);
                if (agent is not null) await RetireAsync(() => agent.DisposeAsync().AsTask());
                else if (chat is not null) await RetireAsync(() => chat.DisposeAsync().AsTask());
                if (failures.Count != 0)
                {
                    if (primaryFailure is not null) failures.Insert(0, primaryFailure);
                    if (failures.Count == 1)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
                    throw new AggregateException("Cold native scenario or owned retirement failed.", failures);
                }
            }
        });
}
