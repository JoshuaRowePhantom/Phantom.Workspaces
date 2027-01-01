extern alias ProductionRecovery;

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
using ProductionRecoveryTests = ProductionRecovery::Phantom.Workspaces.Tests.RemoteCanonicalHistoryTests;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Fact]
    public Task ProductionLiveAvailability_FullyExpandedCurrentCaptureMiss_DoesNotLeaveBlankLatchedBody()
        => this.AssertFirstLiveExpansionAsync(miss: true, reverse: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionLiveAvailability_FirstExpansionAfterPromotion_ShowsAvailableBodyWithoutHistoricalRead(bool reverse)
        => this.AssertFirstLiveExpansionAsync(miss: false, reverse);

    private Task AssertFirstLiveExpansionAsync(bool miss, bool reverse)
        => this.fixture.InvokeAsync(async () =>
        {
            await ProductionRecoveryTests.WithNativeToolBodySnapshotAsync(reverse, 4096, async scenario =>
            {
                using var progress = new AgentStartupProgress(useBoundedHistory: true);
                progress.Observe(scenario.Remote);
                var browser = new ControllableWebViewControl();
                browser.AddStartupScript("""
                    window.liveRequests = [];
                    const sendLive = chrome.webview.postMessage.bind(chrome.webview);
                    chrome.webview.postMessage = message => {
                      if (typeof message === 'string') {
                        const data = JSON.parse(message);
                        if (data.type === 'formatLiveToolBody' || data.type === 'toolBody') liveRequests.push(data);
                      }
                      return sendLive(message);
                    };
                    """);
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                browser.Ready += (_, _) => ready.TrySetResult();
                var previousFactory = ControllableBrowserFactory.Create;
                ControllableBrowserFactory.Create = () => browser;
                var editor = new AgentChatEditorControl { StartupProgress = progress };
                var window = CreateOffscreenWindow(editor);
                ChatOutputHtmlModel? model = null;
                try
                {
                    window.Show();
                    await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                    var control = Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>());
                    await control.BrowserReadyCompleted;
                    model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                        .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(control));
                    await model.InitialDisplayReady;
                    await model.DisplayHistoryHydrated;
                    await model.DrainHistoryAsync();
                    var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
                    (long Version, string Payload)[] CurrentBodies(AgentChatHistoryItem item)
                        => item.Contents.Select(content =>
                        {
                            var body = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(content));
                            return (body.Version, JsonSerializer.Serialize(body.Content));
                        }).ToArray();
                    var before = CurrentBodies(slot.Model.Source);
                    await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call [data-live-tool-payload]') !== null");
                    await browser.InvokeScript("""
                        window.firstCall = document.querySelector('.chat-tool-call');
                        window.firstResult = firstCall.parentElement.querySelector('.chat-tool-result');
                        window.firstPair = firstCall.parentElement;
                        window.readMarker = owner => owner.querySelector('[data-live-tool-payload]');
                        window.openBody = owner => {
                          for (let node = owner; node; node = node.parentElement?.closest('details')) node.open = true;
                        };
                        firstPair.open = false;
                        firstCall.open = true;
                        firstResult.open = false;
                        """);
                    await WaitForFrameSyncAsync(browser);
                    Assert.Equal("true", await EvalAsync(browser,
                        "readMarker(firstCall).hidden && !firstPair.open && liveRequests.length === 0"));
                    var wire = scenario.TransportWork();
                    AIContent[] expected = [scenario.Call, scenario.Result];
                    if (miss)
                    {
                        await browser.InvokeScript("""
                            const marker = readMarker(firstCall);
                            const capture = JSON.parse(marker.dataset.displayToolPayload);
                            capture.Version += '-missing';
                            marker.dataset.displayToolPayload = JSON.stringify(capture);
                            openBody(firstCall);
                            """);
                        await WaitForNativeHistoryConditionAsync(browser, "!!readMarker(firstCall)?.querySelector('button')");
                        Assert.Equal("true", await EvalAsync(browser, """
                            !readMarker(firstCall).hidden && !readMarker(firstCall)._displayReadPending &&
                            readMarker(firstCall).textContent.includes('Live tool content is unavailable') &&
                            liveRequests.length === 1 && liveRequests[0].type === 'formatLiveToolBody'
                            """));
                        await browser.InvokeScript("readMarker(firstCall).querySelector('button').click()");
                        await WaitForNativeHistoryConditionAsync(browser,
                            "liveRequests.length === 2 && !!readMarker(firstCall)?.querySelector('button') && !readMarker(firstCall)._displayReadPending");
                        Assert.Equal(wire, scenario.TransportWork());
                        await browser.InvokeScript("firstPair.open = false");
                        expected = await scenario.ChangeBodiesAsync(false);
                        await model.DrainHistoryAsync();
                        var updated = CurrentBodies(slot.Model.Source);
                        Assert.NotEqual(before[0].Version, updated[0].Version);
                        before = updated;
                    }

                    await scenario.PromoteAsync();
                    await model.DrainHistoryAsync();
                    var promoted = model.HistorySlots.Last();
                    Assert.Same(slot, promoted);
                    Assert.Equal(before, CurrentBodies(promoted.Model.Source));
                    var requestCount = miss ? 2 : 0;
                    Assert.Equal("true", await EvalAsync(browser, $$"""
                        firstPair.isConnected && firstCall === document.getElementById(firstCall.id) &&
                        firstResult === document.getElementById(firstResult.id) && !firstPair.open &&
                        readMarker(firstCall)?.hidden === true && readMarker(firstResult)?.hidden === true &&
                        JSON.parse(readMarker(firstCall).dataset.displayToolPayload).Version === '{{before[0].Version}}' &&
                        liveRequests.length === {{requestCount}}
                        """));
                    if (miss)
                    {
                        // A miss for the retired marker must not replace the new, still-closed marker.
                        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        void ObserveDispatch(object? _, string message)
                        {
                            using var parsed = JsonDocument.Parse(message);
                            if (parsed.RootElement.TryGetProperty("type", out var type) &&
                                type.GetString() == "retiredLiveFormatDispatched")
                                dispatched.TrySetResult();
                        }
                        browser.JavaScriptMessageReceived += ObserveDispatch;
                        try
                        {
                            await browser.InvokeScript("""
                                sendLive(JSON.stringify(liveRequests[0]));
                                sendLive(JSON.stringify({ type: 'retiredLiveFormatDispatched' }));
                                """);
                            await dispatched.Task.WaitAsync(TestContext.Current.CancellationToken);
                        }
                        finally { browser.JavaScriptMessageReceived -= ObserveDispatch; }
                        await model.DrainLocalPresentationAsync();
                        Assert.Equal("true", await EvalAsync(browser, "readMarker(firstCall)?.hidden === true"));
                    }
                    wire = scenario.TransportWork();
                    var id = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript("firstCall.id")))!;
                    var resultId = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript("firstResult.id")))!;
                    await browser.InvokeScript("openBody(firstCall); openBody(firstResult)");
                    await WaitForNativeToolInspectorAsync(browser, id, expected[0]);
                    await WaitForNativeToolInspectorAsync(browser, resultId, expected[1]);
                    Assert.Equal("true", await EvalAsync(browser, $$"""
                        firstCall === document.getElementById(firstCall.id) &&
                        firstResult === document.getElementById(firstResult.id) &&
                        !firstPair.querySelector('[data-display-tool-payload]') &&
                        !firstPair.textContent.includes('complete tool content') &&
                        liveRequests.length === {{requestCount + 2}} &&
                        liveRequests.every(request => request.type === 'formatLiveToolBody')
                        """));
                    Assert.Equal(wire, scenario.TransportWork());
                    Assert.Equal(0, model.CachedToolPayloadCount);
                }
                finally
                {
                    ControllableBrowserFactory.Create = previousFactory;
                    try { if (model is not null) { model.Dispose(); await model.HistoryProjectionSettled; } }
                    finally { window.Close(); }
                }
            }, normalInitial: true, ordinaryCount: 1, retainOriginalBodies: false);
        });

    [Fact]
    public Task ProductionLive_LocalUnexpandedCanonicalReattachmentAndEviction_RetainsBothExactFrozenBodies()
        => this.fixture.InvokeAsync(async () =>
        {
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = Guid.NewGuid().ToString("N"),
                ConfiguredStore = new InMemoryAgentPersistenceStore(),
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"local-live","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            });
            await chat.HistoryPopulated;
            chat.CompleteRunningItem(chat.CreateRunningItem(Enumerable.Range(0, 401).Select(index =>
                new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"ordinary-{index}")] }).ToArray()));
            var argument = new string('a', 4096);
            var result = new string('z', 4096);
            var running = chat.CreateRunningItem([new()
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("local-live", "synthetic",
                    new Dictionary<string, object?> { ["complete"] = argument }),
                    new FunctionResultContent("local-live", result)],
            }]);
            var (browser, window) = await ShowReadyBrowserAsync();
            var source = Assert.IsAssignableFrom<IAgentChatPresentationSource>(chat.PresentationSource);
            using var model = new ChatOutputHtmlModel(Guid.NewGuid().ToString("N"), () => true, [],
                chat.RunningItems, () => false, new BrowserSink(browser), displaySource: source);
            try
            {
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
                var frozen = slot.Model.Source.Contents.Select(content =>
                    Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(content))).ToArray();
                Assert.Equal(2, frozen.Length);
                void AssertFrozen(AgentChatHistoryItem item)
                {
                    Assert.Equal(frozen.Length, item.Contents.Count);
                    for (var index = 0; index < frozen.Length; index++)
                    {
                        var body = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(item.Contents[index]));
                        Assert.Equal(frozen[index].Version, body.Version);
                        Assert.Equal(JsonSerializer.Serialize(frozen[index].Content), JsonSerializer.Serialize(body.Content));
                        Assert.Null(ChatOutputLazyToolBody.Reference(item.Contents[index]));
                    }
                }
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call') !== null");
                await browser.InvokeScript("window.localLiveCall = document.querySelector('.chat-tool-call'); window.localLiveDocument = document;");
                chat.CompleteRunningItem(running);
                await model.DrainHistoryAsync();
                await model.ReattachLocalDisplayHistoryAsync(source);
                await model.DrainHistoryAsync();
                AssertFrozen(model.HistorySlots.Last().Model.Source);
                Assert.Equal("true", await EvalAsync(browser,
                    "document === localLiveDocument && localLiveCall === document.querySelector('.chat-tool-call')"));
                await model.NavigateHistoryAsync(0);
                await model.DrainHistoryAsync();
                Assert.Equal("true", await EvalAsync(browser, "!localLiveCall.isConnected"));
                await model.NavigateHistoryAsync(401);
                await model.DrainHistoryAsync();
                AssertFrozen(model.HistorySlots.Last().Model.Source);
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call') !== null");
                await browser.InvokeScript("""
                    for (let element = document.querySelector('.chat-tool-call'); element; element = element.parentElement?.closest('details'))
                      element.open = true;
                    """);
                await model.DrainHistoryAsync();
                Assert.Equal("true", await EvalAsync(browser, $$"""
                    !document.querySelector('[data-display-tool-payload]') &&
                    document.querySelector('.chat-tool-call').textContent.includes({{JsonSerializer.Serialize(argument)}}) &&
                    document.querySelector('.chat-tool-call').parentElement.textContent.includes({{JsonSerializer.Serialize(result)}})
                    """));
                Assert.Equal(0, model.CachedToolPayloadCount);
            }
            finally { model.Dispose(); await model.HistoryProjectionSettled; window.Close(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionLive_UnexpandedCanonicalReconnectAndEviction_NativeExpansionNeedsNoHistoricalFetch(bool reverse)
        => this.fixture.InvokeAsync(async () =>
        {
            await ProductionRecoveryTests.WithNativeToolBodySnapshotAsync(reverse, 4096, async scenario =>
            {
                var (browser, window) = await ShowReadyBrowserAsync();
                using var model = new ChatOutputHtmlModel(Guid.NewGuid().ToString("N"), () => true, [],
                    scenario.Remote.RunningItems, () => false, new BrowserSink(browser),
                    displaySource: Assert.IsAssignableFrom<IAgentChatPresentationSource>(
                        scenario.Remote.GetService(typeof(IAgentChatPresentationSource))));
                try
                {
                    await model.HistoryLoaded;
                    await model.DrainHistoryAsync();
                    var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
                    var body = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(slot.Model.Source.Contents[0]));
                    var frozen = slot.Model.Source.Contents.Select(content =>
                        Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(content))).ToArray();
                    Assert.Equal(2, frozen.Length);
                    void AssertFrozen(AgentChatHistoryItem item)
                    {
                        Assert.Equal(frozen.Length, item.Contents.Count);
                        for (var index = 0; index < frozen.Length; index++)
                        {
                            var current = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(item.Contents[index]));
                            Assert.Equal(frozen[index].Version, current.Version);
                            Assert.Equal(JsonSerializer.Serialize(frozen[index].Content), JsonSerializer.Serialize(current.Content));
                            Assert.Null(ChatOutputLazyToolBody.Reference(item.Contents[index]));
                        }
                    }
                    await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call') !== null");
                    await browser.InvokeScript("""
                        window.originalLiveCall = document.querySelector('.chat-tool-call');
                        window.originalLivePair = originalLiveCall.parentElement;
                        window.originalLiveDocument = document;
                        """);
                    Assert.Equal("true", await EvalAsync(browser,
                        "!document.querySelector('[data-display-tool-payload]') && originalLiveCall.textContent.includes('bbbbbbbbbbbbbbbb')"));
                    await scenario.PromoteAsync();
                    await model.DrainHistoryAsync();
                    await scenario.ReconnectAsync(false);
                    await model.DrainHistoryAsync();
                    Assert.Equal("true", await EvalAsync(browser,
                        "document === originalLiveDocument && originalLiveCall === document.querySelector('.chat-tool-call') && originalLivePair.isConnected"));
                    var promoted = model.HistorySlots.Last();
                    AssertFrozen(promoted.Model.Source);
                    var promotedBody = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(promoted.Model.Source.Contents[0]));
                    Assert.Equal(body.Version, promotedBody.Version);
                    Assert.Equal(JsonSerializer.Serialize(body.Content), JsonSerializer.Serialize(promotedBody.Content));
                    await model.NavigateHistoryAsync(0);
                    await model.DrainHistoryAsync();
                    Assert.Equal("true", await EvalAsync(browser, "!originalLiveCall.isConnected"));
                    await model.NavigateHistoryAsync(401);
                    await model.DrainHistoryAsync();
                    AssertFrozen(model.HistorySlots.Last().Model.Source);
                    await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call') !== null");
                    var wire = scenario.TransportWork();
                    await browser.InvokeScript("""
                        window.restoredLiveCall = document.querySelector('.chat-tool-call');
                        for (let element = restoredLiveCall; element; element = element.parentElement?.closest('details'))
                          element.open = true;
                        """);
                    await model.DrainHistoryAsync();
                    Assert.Equal("true", await EvalAsync(browser,
                        "!document.querySelector('[data-display-tool-payload]') && restoredLiveCall.textContent.includes('bbbbbbbbbbbbbbbb')"));
                    Assert.Equal(wire, scenario.TransportWork());
                    Assert.Equal(0, model.CachedToolPayloadCount);
                }
                finally { model.Dispose(); await model.HistoryProjectionSettled; window.Close(); }
            }, normalInitial: true, ordinaryCount: 401, retainOriginalBodies: false);
        });
}
