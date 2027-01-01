extern alias ProductionRecovery;

using System.Text.Json;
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
    private static Task WaitForNativeToolInspectorAsync(ControllableWebViewControl browser, string target, AIContent content)
    {
        var inspector = JsonSerializer.Serialize(content, new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" });
        return WaitForNativeHistoryConditionAsync(browser,
            $"ChatDomStream.read(document.getElementById({JsonSerializer.Serialize(target)}), 'data-details-target') === " +
            JsonSerializer.Serialize(inspector));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionBodySnapshot_ActualMainGrantExpandsAndCopiesCompleteNativeBodies(bool reverse)
        => this.AssertNativeBodySnapshotAsync(reverse, normalInitial: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionBodyInitial_ActualNormalGrantExpandsAndCopiesCompleteNativeBodies(bool reverse)
        => this.AssertNativeBodySnapshotAsync(reverse, normalInitial: true);

    [Theory]
    [InlineData(false, 128, 65536, 3)]
    [InlineData(false, 256, 65536, 3)]
    [InlineData(false, 128, 131072, 3)]
    [InlineData(true, 128, 65536, 3)]
    [InlineData(true, 256, 65536, 3)]
    [InlineData(true, 128, 131072, 3)]
    [InlineData(false, 128, 65536, 24)]
    [InlineData(true, 128, 65536, 24)]
    [InlineData(false, 128, 65536, 24, true)]
    [InlineData(true, 128, 65536, 24, true)]
    public Task ProductionBodyLive_NormalUpdatesAndPromotionRetainNativeOwnersAndFrozenSignedBodies(
        bool reverse, int count, int size, int lastVersion, bool incremental = false)
        => this.fixture.InvokeAsync(async () =>
        {
            await ProductionRecoveryTests.WithNativeToolBodySnapshotAsync(reverse, size, async scenario =>
            {
                using var progress = new AgentStartupProgress(useBoundedHistory: true);
                progress.Observe(scenario.Remote);
                var browser = new ControllableWebViewControl();
                browser.AddStartupScript(NativeReceiverObservationScript + """
                    window.bodyLiveWork = { commands: 0, bytes: 0 };
                    window.bodyLiveMessages = [];
                    window.bodyDisclosureRequests = [];
                    window.liveFormatRequests = [];
                    const postBodyMessage = chrome.webview.postMessage.bind(chrome.webview);
                    chrome.webview.postMessage = message => {
                      if (typeof message === 'string') {
                        const data = JSON.parse(message);
                        if (data.type === 'toolBody' || data.type === 'formatLiveToolBody')
                          bodyDisclosureRequests.push(data.type);
                        if (data.type === 'formatLiveToolBody') liveFormatRequests.push(data);
                      }
                      return postBodyMessage(message);
                    };
                    observeNativeReceiver(message => {
                      bodyLiveWork.commands++;
                      bodyLiveWork.bytes += new TextEncoder().encode(message).length;
                      bodyLiveMessages.push(message);
                    });
                    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: {
                      writeText: text => { window.bodyLiveCopy = text; return Promise.resolve(); }
                    } });
                    """);
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                browser.Ready += (_, _) => ready.TrySetResult();
                var previousFactory = ControllableBrowserFactory.Create;
                var creations = 0;
                ControllableBrowserFactory.Create = () => { Assert.Equal(1, ++creations); return browser; };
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
                    var formatted = new System.Collections.Concurrent.ConcurrentQueue<AIContent>();
                    var bodyFormats = 0;
                    model.ObserveToolFormatting(new(formatted.Enqueue, () => Interlocked.Increment(ref bodyFormats)));
                    static string Inspect(AIContent content) => JsonSerializer.Serialize(content, AIJsonUtilities.DefaultOptions);
                    void AssertFormattedExactly(params AIContent[] bodies)
                        => Assert.Equal(bodies.Select(Inspect).Order(), formatted.Select(Inspect).Order());
                    var initialHistoryCount = model.LogicalHistoryCount;
                    Assert.Equal(count, initialHistoryCount);
                    async Task RecordStageAsync(string stage)
                    {
                        await WaitForFrameSyncAsync(browser);
                        var encoding = scenario.SourceEncoding();
                        var transport = scenario.TransportWork();
                        this.output.WriteLine($"Actual normal live baseline reverse={reverse}; N={count}; body={size}; " +
                            $"stage={stage}; cumulative source MAIN={encoding.Main}; replay encoder={encoding.Replay}; " +
                            $"encoded transport frames={transport.Frames}; bytes={transport.Bytes}; " +
                            $"native={await browser.InvokeScript("window.bodyLiveWork")}; " +
                            $"separate immutable running capture estimate={scenario.RunningCaptureEstimate()}; " +
                            "first producer/native work included; capture estimates are not physical heap; " +
                            "admitted START/update/owned delta/authoritative completion are metadata; complete body demands are separate work");
                    }
                    await RecordStageAsync("initial-before-demand");
                    var running = Assert.Single(model.RunningModels);
                    var slot = Assert.Single(running.MessageSlots);
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"document.getElementById('{slot.Model.ElementId}')?.querySelector('.chat-tool-call') != null");
                    var callId = JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                        await browser.InvokeScript($"document.getElementById('{slot.Model.ElementId}').querySelector('.chat-tool-call').id")))!;
                    var id = callId[..^5];
                    await browser.InvokeScript($$"""
                        window.liveDocument = document;
                        window.liveMessage = document.getElementById('{{slot.Model.ElementId}}');
                        window.liveCall = document.getElementById('{{id}}-call');
                        window.liveResult = document.getElementById('{{id}}-result');
                        for (const body of [window.liveCall, window.liveResult])
                          for (let item = body; item; item = item.parentElement?.closest('details')) item.open = true;
                        """);
                    await WaitForNativeToolInspectorAsync(browser, id + "-call", scenario.Call);
                    await WaitForNativeToolInspectorAsync(browser, id + "-result", scenario.Result);
                    await AssertNativeToolPayloadAsync(browser, id + "-call", scenario.Call, "complete: " + new string('b', size));
                    await AssertNativeToolPayloadAsync(browser, id + "-result", scenario.Result, "complete: " + new string('r', size));
                    await RecordStageAsync("initial-complete-expansion");
                    AssertFormattedExactly(scenario.Call, scenario.Result);
                    Assert.Equal(2, Volatile.Read(ref bodyFormats));
                    formatted.Clear();
                    Interlocked.Exchange(ref bodyFormats, 0);
                    await browser.InvokeScript("""
                        window.liveCall.open = false;
                        window.liveResult.open = false;
                        window.closedBodyStart = { ...window.bodyLiveWork, index: window.bodyLiveMessages.length,
                          requests: bodyDisclosureRequests.length };
                        """);
                    var encodingBeforeClosedUpdate = scenario.SourceEncoding();
                    var wireBeforeClosedUpdate = scenario.TransportWork();
                    var (closedChange, mainBodyBytes, wireBodyBytes) = await scenario.MeasureClosedUpdateAsync();
                    await model.DrainHistoryAsync();
                    await WaitForFrameSyncAsync(browser);
                    Assert.Empty(formatted);
                    Assert.Equal(0, Volatile.Read(ref bodyFormats));
                    using (var closedMetadata = JsonDocument.Parse(Assert.IsType<string>(
                        await browser.InvokeScript("""
                            ({
                              commands: bodyLiveWork.commands - closedBodyStart.commands,
                              bytes: bodyLiveWork.bytes - closedBodyStart.bytes,
                              messages: bodyLiveMessages.slice(closedBodyStart.index),
                              closed: !window.liveCall.open && !window.liveResult.open,
                              requests: bodyDisclosureRequests.slice(closedBodyStart.requests),
                              markers: [window.liveCall, window.liveResult].map(node => {
                                const marker = node.querySelector('[data-live-tool-payload]');
                                return !!marker && marker.hidden && marker.textContent === '';
                              })
                            })
                            """))))
                    {
                        Assert.True(closedMetadata.RootElement.GetProperty("closed").GetBoolean());
                        Assert.Empty(closedMetadata.RootElement.GetProperty("requests").EnumerateArray());
                        Assert.All(closedMetadata.RootElement.GetProperty("markers").EnumerateArray(), marker => Assert.True(marker.GetBoolean()));
                        var commands = closedMetadata.RootElement.GetProperty("messages").EnumerateArray().Select(message =>
                        {
                            var json = message.GetString()!;
                            using var command = JsonDocument.Parse(json);
                            return $"{command.RootElement.GetProperty("type").GetString()}:{System.Text.Encoding.UTF8.GetByteCount(json)}";
                        });
                        this.output.WriteLine($"CLOSED command bytes: {string.Join(", ", commands)}; " +
                            $"MAIN={scenario.SourceEncoding().Main - encodingBeforeClosedUpdate.Main}; " +
                            $"wire={scenario.TransportWork().Bytes - wireBeforeClosedUpdate.Bytes}; " +
                            $"live content MAIN={mainBodyBytes}; wire={wireBodyBytes}");
                        Assert.InRange(closedMetadata.RootElement.GetProperty("bytes").GetInt64(), 1, 16384);
                        var messages = closedMetadata.RootElement.GetProperty("messages").GetRawText();
                        Assert.DoesNotContain(new string('c', size), messages, StringComparison.Ordinal);
                        Assert.DoesNotContain(new string('s', size), messages, StringComparison.Ordinal);
                        Assert.InRange(scenario.SourceEncoding().Main - encodingBeforeClosedUpdate.Main - mainBodyBytes, 1, 8192);
                        Assert.Equal(encodingBeforeClosedUpdate.Replay, scenario.SourceEncoding().Replay);
                        Assert.InRange(scenario.TransportWork().Bytes - wireBeforeClosedUpdate.Bytes - wireBodyBytes, 1, 16384);
                        this.output.WriteLine($"CLOSED LIVE METADATA reverse={reverse}; N={count}; body={size}; " +
                            $"source UTF8={scenario.SourceEncoding().Main - encodingBeforeClosedUpdate.Main}; " +
                            $"wire UTF8={scenario.TransportWork().Bytes - wireBeforeClosedUpdate.Bytes}; " +
                            $"native={closedMetadata.RootElement.GetRawText()}; no complete-body demand");
                    }
                    var staleGeneration = Guid.NewGuid().ToString("N");
                    var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void ObserveDispatchBarrier(object? sender, string message)
                    {
                        using var json = JsonDocument.Parse(message);
                        if (json.RootElement.TryGetProperty("type", out var type) &&
                            type.GetString() == "staleLiveFormatDispatched")
                            dispatched.TrySetResult();
                    }
                    browser.JavaScriptMessageReceived += ObserveDispatchBarrier;
                    try
                    {
                        await browser.InvokeScript($$"""
                            window.staleFormatBoundary = bodyLiveMessages.length;
                            window.correctedLiveRequest = {
                              type: 'formatLiveToolBody',
                              generation: liveCall.getAttribute('data-chat-generation'),
                              target: liveCall.id,
                              payload: JSON.parse(liveCall.querySelector('[data-live-tool-payload]')
                                .getAttribute('data-display-tool-payload'))
                            };
                            postBodyMessage(JSON.stringify({ ...correctedLiveRequest, generation: '{{staleGeneration}}' }));
                            postBodyMessage(JSON.stringify({ type: 'staleLiveFormatDispatched' }));
                            """);
                        await dispatched.Task.WaitAsync(TestContext.Current.CancellationToken);
                        await model.DrainLocalPresentationAsync();
                        await browser.EndBatchAsync();
                        await WaitForFrameSyncAsync(browser);
                        Assert.Empty(formatted);
                        Assert.Equal(0, Volatile.Read(ref bodyFormats));
                        Assert.Equal("true", await browser.InvokeScript("""
                            liveCall.querySelector('[data-live-tool-payload]')?.hidden === true &&
                            !liveCall.hasAttribute('data-details-target') &&
                            bodyLiveMessages.slice(staleFormatBoundary).every(message => {
                              const command = JSON.parse(message);
                              return command.path !== liveCall.id && command.operation?.[1]?.path !== liveCall.id;
                            })
                            """));
                    }
                    finally { browser.JavaScriptMessageReceived -= ObserveDispatchBarrier; }
                    await browser.InvokeScript("window.liveCall.open = true; window.liveResult.open = true;");
                    var completeInspectorOptions = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" };
                    async Task WaitForCompleteBodiesAsync(AIContent[] contents)
                    {
                        for (var content = 0; content < contents.Length; content++)
                        {
                            var target = id + (content == 0 ? "-call" : "-result");
                            var inspector = JsonSerializer.Serialize(contents[content], completeInspectorOptions);
                            await WaitForNativeHistoryConditionAsync(browser,
                                $"ChatDomStream.read(document.getElementById({JsonSerializer.Serialize(target)}), 'data-details-target') === {JsonSerializer.Serialize(inspector)}");
                        }
                        await model.DrainLocalPresentationAsync();
                    }
                    await WaitForCompleteBodiesAsync(closedChange);
                    await AssertNativeToolPayloadAsync(browser, id + "-call", closedChange[0],
                        "complete: version-1:" + new string('c', size));
                    await AssertNativeToolPayloadAsync(browser, id + "-result", closedChange[1],
                        "complete: version-1:" + new string('s', size));
                    Assert.Equal("[\"formatLiveToolBody\",\"formatLiveToolBody\"]",
                        await browser.InvokeScript("bodyDisclosureRequests.slice(closedBodyStart.requests)"));
                    Assert.Equal("true", await browser.InvokeScript("""
                        liveFormatRequests.some(request => JSON.stringify(request) === JSON.stringify(correctedLiveRequest))
                        """));
                    AssertFormattedExactly(closedChange);
                    Assert.Equal(closedChange.Length, Volatile.Read(ref bodyFormats));
                    model.ObserveToolFormatting(null);
                    List<AIContent[]> versions = [];
                    for (var version = 2; version <= lastVersion; version++)
                    {
                        var changed = await scenario.ChangeBodiesAsync(version % 2 == 1);
                        Assert.All(Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents, content =>
                            Assert.NotNull(AgentDisplayHistorySerialization.LazyPayloadReference(content)));
                        versions.Add(changed);
                        await model.DrainHistoryAsync();
                        Assert.Same(running, Assert.Single(model.RunningModels));
                        Assert.Same(slot, Assert.Single(running.MessageSlots));
                        await WaitForCompleteBodiesAsync(changed);
                        await AssertNativeToolPayloadAsync(browser, id + "-call", changed[0],
                            $"complete: version-{version}:" + new string('c', size));
                        await AssertNativeToolPayloadAsync(browser, id + "-result", changed[1],
                            $"complete: version-{version}:" + new string('s', size));
                        Assert.Equal("true", await browser.InvokeScript($$"""
                            window.liveDocument === document &&
                            window.liveMessage === document.getElementById('{{slot.Model.ElementId}}') &&
                            window.liveCall === document.getElementById('{{id}}-call') &&
                            window.liveResult === document.getElementById('{{id}}-result') &&
                            window.liveCall.open && window.liveResult.open
                            """));
                        await browser.InvokeScript("window.bodyLiveCopy = undefined; window.liveCall.querySelector('.copy-gutter-btn').click();");
                        await WaitForNativeHistoryConditionAsync(browser, "window.bodyLiveCopy !== undefined");
                        Assert.Equal("true", await browser.InvokeScript($$"""
                            (() => {
                              const complete = window.liveCall.cloneNode(true);
                              complete.querySelectorAll('.copy-gutter-btn').forEach(button => button.remove());
                              return window.bodyLiveCopy === complete.innerText &&
                                window.bodyLiveCopy.includes({{JsonSerializer.Serialize($"complete: version-{version}:" + new string('c', size))}});
                            })()
                            """));
                        await RecordStageAsync(version == 2 ? "generic-body-update-and-copy" : "owned-body-delta-and-copy");
                        await scenario.DrainBodyRetirementsAsync();
                        Assert.InRange(scenario.Ownership().Bodies, 2, 4);
                    }
                    var frozen = await scenario.ReadOriginalBodiesAsync();
                    var options = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" };
                    Assert.Equal(JsonSerializer.Serialize<AIContent>(scenario.Call, options), JsonSerializer.Serialize(frozen[0], options));
                    Assert.Equal(JsonSerializer.Serialize<AIContent>(scenario.Result, options), JsonSerializer.Serialize(frozen[1], options));
                    if (incremental)
                    {
                        await scenario.PromotePrefixAsync();
                        await model.DrainHistoryAsync();
                        Assert.Same(slot.Model, model.HistorySlots.Last().Model);
                        await WaitForCompleteBodiesAsync(versions[^1]);
                    }
                    await scenario.PromoteAsync();
                    await model.DrainHistoryAsync();
                    Assert.Empty(model.RunningModels);
                    Assert.Equal(initialHistoryCount + 1, model.LogicalHistoryCount);
                    Assert.Same(slot.Model, model.HistorySlots.Last().Model);
                    await WaitForCompleteBodiesAsync(versions[^1]);
                    await AssertNativeToolPayloadAsync(browser, id + "-call", versions[^1][0],
                        $"complete: version-{lastVersion}:" + new string('c', size));
                    await AssertNativeToolPayloadAsync(browser, id + "-result", versions[^1][1],
                        $"complete: version-{lastVersion}:" + new string('s', size));
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        window.liveDocument === document &&
                        window.liveMessage === document.getElementById('{{slot.Model.ElementId}}') &&
                        window.liveCall === document.getElementById('{{id}}-call') &&
                        window.liveResult === document.getElementById('{{id}}-result') &&
                        window.liveCall.open && window.liveResult.open
                        """));
                    frozen = await scenario.ReadOriginalBodiesAsync();
                    Assert.Equal(JsonSerializer.Serialize<AIContent>(scenario.Call, options), JsonSerializer.Serialize(frozen[0], options));
                    Assert.Equal(JsonSerializer.Serialize<AIContent>(scenario.Result, options), JsonSerializer.Serialize(frozen[1], options));
                    await scenario.DrainBodyRetirementsAsync();
                    Assert.Equal(2, scenario.Ownership().Bodies);
                    var hydrated = await model.CaptureCanonicalDisplayHistoryAsync();
                    Assert.Equal(count + 1, hydrated.Length);
                    for (var index = 0; index < count; index++)
                        Assert.Equal($"complete ordinary row {index:D4}",
                            Assert.IsType<TextContent>(Assert.Single(hydrated[index].Contents)).Text);
                    if (incremental)
                    {
                        var appended = await scenario.AppendHistoryAsync(false);
                        await model.DrainHistoryAsync();
                        Assert.Equal(count + 2, model.LogicalHistoryCount);
                        var appendedSlot = model.HistorySlots.Last();
                        var appendedCall = JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                            await browser.InvokeScript(
                                $"document.getElementById('{appendedSlot.Model.ElementId}').querySelector('.chat-tool-call').id")))!;
                        var appendedId = appendedCall[..^5];
                        await browser.InvokeScript($$"""
                            for (const body of document.getElementById('{{appendedSlot.Model.ElementId}}')
                                .querySelectorAll('details'))
                              for (let item = body; item; item = item.parentElement?.closest('details')) item.open = true;
                            """);
                        for (var index = 0; index < appended.Length; index++)
                        {
                            var target = appendedId + (index == 0 ? "-call" : "-result");
                            var inspector = JsonSerializer.Serialize(appended[index], options);
                            await WaitForNativeHistoryConditionAsync(browser,
                                $"ChatDomStream.read(document.getElementById('{target}'), 'data-details-target') === {JsonSerializer.Serialize(inspector)}");
                            await AssertNativeToolPayloadAsync(browser, target, appended[index],
                                "complete: " + new string(index == 0 ? 'h' : 'i', size));
                        }
                        await browser.InvokeScript($$"""
                            window.bodyLiveCopy = undefined;
                            document.getElementById('{{appendedId}}-call').querySelector('.copy-gutter-btn').click();
                            """);
                        await WaitForNativeHistoryConditionAsync(browser, "window.bodyLiveCopy !== undefined");
                        Assert.Equal("true", await browser.InvokeScript($$"""
                            (() => {
                              const complete = document.getElementById('{{appendedId}}-call').cloneNode(true);
                              complete.querySelectorAll('.copy-gutter-btn').forEach(button => button.remove());
                              return bodyLiveCopy === complete.innerText &&
                                bodyLiveCopy.includes({{JsonSerializer.Serialize("complete: " + new string('h', size))}}) &&
                                liveCall === document.getElementById('{{id}}-call');
                            })()
                            """));
                    }
                    await RecordStageAsync("authoritative-promotion-and-late-frozen-signed-read");
                }
                finally
                {
                    window.Close();
                    if (model is not null) await model.HistoryProjectionSettled;
                    ControllableBrowserFactory.Create = previousFactory;
                }
            }, normalInitial: true, ordinaryCount: count);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionBodySnapshot_MeasurementWaitsForInitialOwnerAppliedReceipt(bool reverse)
        => this.AssertNativeBodySnapshotAsync(reverse, normalInitial: false, holdInitialReceipt: true);

    private Task AssertNativeBodySnapshotAsync(bool reverse, bool normalInitial, bool holdInitialReceipt = false)
        => this.fixture.InvokeAsync(async () =>
        {
            async Task<(long Snapshot, long Commands, long Bytes, long Source, long Replay, long MainBody, long WireBody)> RunAsync(int size)
            {
                (long Snapshot, long Commands, long Bytes, long Source, long Replay, long MainBody, long WireBody) work = default;
                await ProductionRecoveryTests.WithNativeToolBodySnapshotAsync(reverse, size, async scenario =>
                {
                    using var progress = new AgentStartupProgress(useBoundedHistory: true);
                    progress.Observe(scenario.Remote);
                    var browser = new ControllableWebViewControl();
                    browser.AddStartupScript(NativeReceiverObservationScript + """
                        window.bodyCutWork = { commands: 0, bytes: 0 };
                        window.bodyCutMessages = [];
                        observeNativeReceiver(message => {
                          bodyCutWork.commands++;
                          bodyCutWork.bytes += new TextEncoder().encode(message).length;
                          bodyCutMessages.push(message);
                        });
                        Object.defineProperty(navigator, 'clipboard', { configurable: true, value: {
                          writeText: text => { window.bodyCutCopy = text; return Promise.resolve(); }
                        } });
                        """);
                    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    browser.Ready += (_, _) => ready.TrySetResult();
                    var previousFactory = ControllableBrowserFactory.Create;
                    var creations = 0;
                    ControllableBrowserFactory.Create = () => { Assert.Equal(1, ++creations); return browser; };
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
                        var owner = Assert.Single(model.RunningModels);
                        var slot = Assert.Single(owner.MessageSlots);
                        await WaitForNativeHistoryConditionAsync(browser,
                            $"document.getElementById('{slot.Model.ElementId}')?.querySelector('.chat-tool-call') != null");
                        var callId = JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                            await browser.InvokeScript($"document.getElementById('{slot.Model.ElementId}').querySelector('.chat-tool-call').id")))!;
                        Assert.EndsWith("-call", callId);
                        var id = callId[..^5];
                        await browser.InvokeScript($$"""
                            window.cutDocument = document;
                            window.cutMessage = document.getElementById('{{slot.Model.ElementId}}');
                            window.cutCallBefore = document.getElementById('{{id}}-call');
                            window.cutResultBefore = document.getElementById('{{id}}-result');
                            """);
                        if (!normalInitial)
                        {
                            if (holdInitialReceipt)
                            {
                                var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                                void ObserveHeldReceipt(object? sender, string body)
                                {
                                    using var message = JsonDocument.Parse(body);
                                    if (message.RootElement.GetProperty("type").GetString() == "bodyCutInitialReceiptHeld")
                                        held.TrySetResult();
                                }
                                browser.JavaScriptMessageReceived += ObserveHeldReceipt;
                                browser.EnableRenderCompletionGating = true;
                                try
                                {
                                    await browser.InvokeScript("""
                                        window.bodyCutMeasurementStarted = false;
                                        const postInitialReceipt = chrome.webview.postMessage.bind(chrome.webview);
                                        window.holdBodyCutInitialReceipt = true;
                                        window.releaseBodyCutInitialReceipt = () => {
                                          window.holdBodyCutInitialReceipt = false;
                                          postInitialReceipt(window.bodyCutInitialReceipt);
                                        };
                                        chrome.webview.postMessage = message => {
                                          const ack = typeof message === 'string' ? JSON.parse(message) : message;
                                          if (holdBodyCutInitialReceipt && ack.type === 'renderComplete') {
                                            window.bodyCutInitialReceipt = message;
                                            postInitialReceipt(JSON.stringify({type:'bodyCutInitialReceiptHeld'}));
                                          } else postInitialReceipt(message);
                                        };
                                        """);
                                    model.EnqueueSinkScroll();
                                    await held.Task.WaitAsync(TestContext.Current.CancellationToken);
                                    var initialModel = model.DrainHistoryAsync();
                                    var initialNative = browser.EndBatchAsync();
                                    var measurement = BeginNativeBodyCutMeasurementAsync(model, browser);
                                    try
                                    {
                                        Assert.False(initialModel.IsCompleted);
                                        Assert.False(initialNative.IsCompleted);
                                        Assert.Equal("false", await browser.InvokeScript("bodyCutMeasurementStarted"));
                                        Assert.False(measurement.IsCompleted);
                                        Assert.True(browser.PendingPublicationRecords > 0);
                                        this.output.WriteLine($"Initial owner frontier held: model={initialModel.Status}, " +
                                            $"native={initialNative.Status}, measurement={measurement.Status}, " +
                                            $"commands={await browser.InvokeScript("bodyCutMessages")}");
                                    }
                                    finally
                                    {
                                        await browser.InvokeScript("releaseBodyCutInitialReceipt()");
                                        await Task.WhenAll(initialModel, initialNative, measurement);
                                    }
                                    Assert.Equal(0, browser.PendingPublicationRecords);
                                    Assert.Equal("true", await browser.InvokeScript("bodyCutMeasurementStarted"));
                                }
                                finally { browser.JavaScriptMessageReceived -= ObserveHeldReceipt; }
                            }
                            else await BeginNativeBodyCutMeasurementAsync(model, browser);
                        }
                        Assert.Equal("true", await browser.InvokeScript(
                            "window.cutMessage !== null && window.cutCallBefore !== null && window.cutResultBefore !== null"));
                        var wireBytes = await scenario.PublishCutAsync();
                        await model.DrainHistoryAsync();
                        Assert.Same(owner, Assert.Single(model.RunningModels));
                        Assert.Same(slot, Assert.Single(owner.MessageSlots));
                        await WaitForNativeHistoryConditionAsync(browser,
                            $"document.getElementById('{id}-call')?.querySelector('[data-display-tool-payload]') !== null");
                        Assert.Equal("true", await browser.InvokeScript($$"""
                            window.cutDocument === document &&
                            window.cutMessage === document.getElementById('{{slot.Model.ElementId}}') &&
                            window.cutCallBefore === document.getElementById('{{id}}-call') &&
                            window.cutResultBefore === document.getElementById('{{id}}-result')
                            """));
                        await WaitForFrameSyncAsync(browser);
                        using (var measured = JsonDocument.Parse(Assert.IsType<string>(
                            await browser.InvokeScript("({ ...window.bodyCutWork, messages: [...window.bodyCutMessages] })"))))
                        {
                            var payload = normalInitial ? scenario.MeasureInitialActiveBodies() : default;
                            work = (wireBytes, measured.RootElement.GetProperty("commands").GetInt64(),
                                measured.RootElement.GetProperty("bytes").GetInt64(),
                                scenario.SourceEncoding().Main, scenario.SourceEncoding().Replay, payload.MainBodyBytes, payload.WireBodyBytes);
                            this.output.WriteLine($"Actual measured native transcript normalInitial={normalInitial}, " +
                                $"reverse={reverse}, bodySize={size}: " +
                                measured.RootElement.GetProperty("messages").GetRawText());
                        }
                        if (normalInitial) Assert.Equal(work.Source, work.Replay);
                        Assert.Equal("true", await browser.InvokeScript($$"""
                            window.bodyCutMessages.every(message =>
                              !message.includes('b'.repeat({{size}})) && !message.includes('r'.repeat({{size}})))
                            """));
                        await browser.InvokeScript($$"""
                            window.cutCall = document.getElementById('{{id}}-call');
                            window.cutResult = document.getElementById('{{id}}-result');
                            for (const body of [window.cutCall, window.cutResult])
                              for (let item = body; item; item = item.parentElement?.closest('details')) item.open = true;
                            window.cutCall.querySelector('.copy-gutter-btn').click();
                            """);
                        await WaitForNativeToolInspectorAsync(browser, id + "-call", scenario.Call);
                        await WaitForNativeToolInspectorAsync(browser, id + "-result", scenario.Result);
                        await AssertNativeToolPayloadAsync(browser, id + "-call", scenario.Call, "complete: " + new string('b', size));
                        await AssertNativeToolPayloadAsync(browser, id + "-result", scenario.Result,
                            "complete: " + new string('r', size));
                        await WaitForNativeHistoryConditionAsync(browser, "window.bodyCutCopy !== undefined");
                        Assert.Equal("true", await browser.InvokeScript($$"""
                            (() => {
                              const complete = window.cutCall.cloneNode(true);
                              complete.querySelectorAll('.copy-gutter-btn').forEach(button => button.remove());
                              return window.bodyCutCopy === complete.innerText &&
                                window.bodyCutCopy.includes({{JsonSerializer.Serialize("complete: " + new string('b', size))}}) &&
                                window.cutCall === document.getElementById('{{id}}-call') &&
                                window.cutResult === document.getElementById('{{id}}-result');
                            })()
                            """));
                        Assert.Equal(0, scenario.Ownership().Captures);
                        Assert.Equal(2, scenario.Ownership().Bodies);
                    }
                    finally
                    {
                        window.Close();
                        if (model is not null) await model.HistoryProjectionSettled;
                        ControllableBrowserFactory.Create = previousFactory;
                    }
                }, normalInitial: normalInitial);
                this.output.WriteLine($"Actual body snapshot normalInitial={normalInitial}, reverse={reverse}, bodySize={size}: " +
                    $"snapshot MAIN={work.Snapshot}, nativeCommands={work.Commands}, nativeUTF8={work.Bytes}; " +
                    $"all source MAIN={work.Source}, replay encoding={work.Replay}; " +
                    $"verified live content MAIN={work.MainBody}, carrier={work.WireBody}; " +
                    (normalInitial ? "normal initial native commands and preceding producer/replay encoding included; " :
                        "internal transition only, initial native commands excluded; ") +
                    "demand body expansion/copy excluded from metadata-boundary counters");
                return work;
            }
            var first = await RunAsync(65536);
            var doubled = await RunAsync(131072);
            Assert.Equal(first.Snapshot - first.MainBody, doubled.Snapshot - doubled.MainBody);
            Assert.Equal(first.Commands, doubled.Commands);
            Assert.Equal(first.Bytes, doubled.Bytes);
            if (!normalInitial) Assert.Equal(1, first.Commands);
            if (normalInitial)
            {
                Assert.Equal(first.Source - first.MainBody, doubled.Source - doubled.MainBody);
                Assert.Equal(first.Replay - first.MainBody, doubled.Replay - doubled.MainBody);
            }
        });

    private static async Task BeginNativeBodyCutMeasurementAsync(ChatOutputHtmlModel model,
        ControllableWebViewControl browser)
    {
        // Display readiness does not retire the initial owner's queued native scroll publication.
        await model.DrainHistoryAsync();
        await browser.EndBatchAsync();
        await WaitForFrameSyncAsync(browser);
        await browser.InvokeScript("""
            window.bodyCutWork = { commands: 0, bytes: 0 };
            window.bodyCutMessages = [];
            window.bodyCutMeasurementStarted = true;
            """);
    }
}
