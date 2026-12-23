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
using Phantom.Workspaces.Llm.Remote;
using ProductionRecoveryTests = ProductionRecovery::Phantom.Workspaces.Tests.RemoteCanonicalHistoryTests;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ProductionBodyRecipients_TwoActualNativeGraphsKeepExactOwnersAcrossPeerReconnectAndPinnedPressure(bool reverse, bool physical)
        => this.fixture.InvokeAsync(async () =>
        {
            const int size = 131072;
            await ProductionRecoveryTests.WithNativeToolBodySnapshotAsync(reverse, size, async scenario =>
            {
                await using var first = await this.OpenNativeBodyRecipientAsync(scenario.Remote);
                var beforeLater = scenario.SourceEncoding();
                await using var peer = await scenario.AttachPeerAsync();
                await using var second = await this.OpenNativeBodyRecipientAsync(peer.Remote);
                var pins = new List<IDisposable>();
                ProductionRecoveryTests.NativeToolBodyReadGates? gates = null;
                var firstBodies = Assert.IsAssignableFrom<IAgentToolBodySource>(
                    scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
                var secondBodies = Assert.IsAssignableFrom<IAgentToolBodySource>(
                    peer.Remote.GetService(typeof(IAgentChatPresentationSource)));
                await using var firstReader = firstBodies.RetainToolBodyOwner(referencesOnly: true);
                await using var secondReader = secondBodies.RetainToolBodyOwner(referencesOnly: true);
                Exception? primaryFailure = null;
                List<Exception> cleanupFailures = [];
                try
                {
                    Assert.NotSame(first.Model, second.Model);
                    Assert.NotSame(first.Model.GraphRetirement, second.Model.GraphRetirement);
                    var original = References(scenario.Remote);
                    var peerOriginal = References(peer.Remote);
                    Assert.NotEqual(original[0].OriginId, peerOriginal[0].OriginId);
                    Assert.NotEqual(scenario.Remote.RestartClient.CanonicalAttachmentGeneration,
                        peer.Remote.RestartClient.CanonicalAttachmentGeneration);
                    foreach (var reference in original) pins.Add(firstReader.RetainReference(reference));
                    foreach (var reference in peerOriginal) pins.Add(secondReader.RetainReference(reference));
                    await peer.RefreshAsync();
                    await first.Model.DrainHistoryAsync();
                    await second.Model.DrainHistoryAsync();
                    Assert.Equal(original, References(scenario.Remote));
                    Assert.Equal(peerOriginal, References(peer.Remote));
                    // Check the refresh itself, before opening bodies or exercising reconnect.
                    await WaitForFrameSyncAsync(first.Browser);
                    await WaitForFrameSyncAsync(second.Browser);
                    await first.AssertOwnersAsync();
                    await second.AssertOwnersAsync();
                    this.output.WriteLine($"TWO NATIVE reverse={reverse}; physical={physical}; later+refresh MAIN={scenario.SourceEncoding().Main - beforeLater.Main}; " +
                        $"replay={scenario.SourceEncoding().Replay - beforeLater.Replay}; native1={await first.Browser.InvokeScript("nativeRecipientWork")}; " +
                        $"native2={await second.Browser.InvokeScript("nativeRecipientWork")}; body demand starts afterwards");
                    await first.ExpandAsync([scenario.Call, scenario.Result]);
                    await second.ExpandAsync([scenario.Call, scenario.Result]);
                    await first.CloseBodiesAsync();
                    await first.Model.DrainHistoryAsync();
                    // Capture drains the native publication fence, so it must precede our held receipt.
                    await first.CaptureInteractionAsync();
                    Assert.Equal(0, first.Browser.PendingPublicationRecords);
                    Assert.False(first.NativeAckHeld.IsCompleted);
                    await first.Browser.InvokeScript("window.holdNativeAck = true;");
                    var changed = await scenario.ChangeBodiesAsync(false);
                    await first.NativeAckHeld.WaitAsync(TestContext.Current.CancellationToken);
                    await second.AssertBodiesAsync(changed);
                    await first.AssertInteractionAsync();
                    gates = scenario.HoldNextOriginalRead();
                    var heldRead = firstReader.ReadAsync(original[0], TestContext.Current.CancellationToken);
                    if (await Task.WhenAny(gates.ReadEntered, gates.ControlEntered, heldRead) != gates.ReadEntered)
                    {
                        gates.ReleaseControl();
                        await heldRead;
                        Assert.Fail("The addressed Tool read retired before entering its actual read gate.");
                    }
                    await gates.ReadEntered.WaitAsync(TestContext.Current.CancellationToken);
                    Assert.False(heldRead.IsCompleted);
                    await peer.ReconnectAsync(physical);
                    await first.AssertOwnersAsync();
                    await first.AssertInteractionAsync();
                    await second.AssertOwnersAsync();
                    await second.AssertBodiesAsync(changed);
                    Assert.True(scenario.Remote.IsConnected);
                    Assert.False(heldRead.IsCompleted);
                    AssertContent(scenario.Result,
                        await secondReader.ReadAsync(peerOriginal[1], TestContext.Current.CancellationToken));
                    gates.ReleaseRead();
                    await gates.ControlEntered.WaitAsync(TestContext.Current.CancellationToken);
                    Assert.False(heldRead.IsCompleted);
                    await peer.ReconnectAsync(physical);
                    await first.AssertOwnersAsync();
                    await first.AssertInteractionAsync();
                    await second.AssertOwnersAsync();
                    Assert.False(heldRead.IsCompleted);
                    AssertContent(scenario.Call,
                        await secondReader.ReadAsync(peerOriginal[0], TestContext.Current.CancellationToken));
                    gates.ReleaseControl();
                    AssertContent(scenario.Call, await heldRead);
                    await first.Browser.InvokeScript("releaseNativeAcks();");
                    await first.Model.DrainHistoryAsync();
                    await second.Model.DrainHistoryAsync();
                    await first.ExpandAsync(changed);
                    await first.AssertOwnersAsync();
                    await first.CloseBodiesAsync();
                    await second.CloseBodiesAsync();
                    var pressure = scenario.BodyPressureAsync();
                    Task<AIContent[]>? blocked = null;
                    var lastVersion = 1;
                    for (var version = 2; version <= 24; version++)
                    {
                        foreach (var reference in References(scenario.Remote))
                            pins.Add(firstReader.RetainReference(reference));
                        var update = scenario.ChangeBodiesAsync(version % 2 == 1);
                        if (await Task.WhenAny(update, pressure) == pressure)
                        {
                            Assert.False(update.IsCompleted);
                            blocked = update;
                            lastVersion = version;
                            break;
                        }
                        changed = await update;
                        lastVersion = version;
                        await first.Model.DrainHistoryAsync();
                        await second.Model.DrainHistoryAsync();
                        await first.AssertOwnersAsync();
                        await second.AssertOwnersAsync();
                    }
                    Assert.NotNull(blocked);
                    AssertContent(scenario.Result,
                        await secondReader.ReadAsync(peerOriginal[1], TestContext.Current.CancellationToken));
                    Assert.False(blocked.IsCompleted);
                    foreach (var pin in pins) pin.Dispose();
                    pins.Clear();
                    changed = await blocked;
                    await first.Model.DrainHistoryAsync();
                    await second.Model.DrainHistoryAsync();
                    await scenario.DrainBodyRetirementsAsync();
                    await peer.DrainReferencesAsync();
                    Assert.InRange(scenario.Ownership().Bodies, 2, 4);
                    for (var version = lastVersion + 1; version <= 24; version++)
                    {
                        changed = await scenario.ChangeBodiesAsync(version % 2 == 1);
                        await first.Model.DrainHistoryAsync();
                        await second.Model.DrainHistoryAsync();
                        await scenario.DrainBodyRetirementsAsync();
                        await peer.DrainReferencesAsync();
                        Assert.InRange(scenario.Ownership().Bodies, 2, 4);
                    }
                    await first.ExpandAsync(changed);
                    await second.ExpandAsync(changed);
                    await scenario.PromoteAsync();
                    await first.Model.DrainHistoryAsync();
                    await second.Model.DrainHistoryAsync();
                    await first.AssertOwnersAsync();
                    await second.AssertOwnersAsync();
                    await first.AssertBodiesAsync(changed);
                    await second.AssertBodiesAsync(changed);
                    foreach (var view in new[] { first, second })
                    {
                        Assert.Empty(view.Model.RunningModels);
                        var history = await view.Model.CaptureCanonicalDisplayHistoryAsync();
                        Assert.Equal(13, history.Length);
                        for (var index = 0; index < 12; index++)
                            Assert.Equal($"complete ordinary row {index:D4}",
                                Assert.IsType<TextContent>(Assert.Single(history[index].Contents)).Text);
                    }
                    await firstReader.DisposeAsync();
                    await secondReader.DisposeAsync();
                    await second.RetireAsync();
                    await peer.RetireAsync();
                    Assert.True(scenario.Remote.IsConnected);
                    await first.AssertOwnersAsync();
                    await first.AssertBodiesAsync(changed);
                    this.output.WriteLine($"TWO NATIVE reverse={reverse}; physical={physical}; pressure at version={lastVersion}; completed=24; " +
                        $"source={scenario.SourceEncoding()}; wire={scenario.TransportWork()}; " +
                        $"separate capture estimate={scenario.RunningCaptureEstimate()}; " +
                        "superseded-owner pressure, not a current-history or total-heap bound; complete demand bytes included separately");
                }
                catch (Exception error)
                {
                    primaryFailure = error;
                    this.output.WriteLine("TWO NATIVE PRIMARY: " + error);
                }
                finally
                {
                    gates?.ReleaseRead();
                    gates?.ReleaseControl();
                    foreach (var pin in pins) pin.Dispose();
                    await CleanupAsync(async () => { await first.Browser.InvokeScript("releaseNativeAcks();"); });
                    await CleanupAsync(async () => await firstReader.DisposeAsync());
                    await CleanupAsync(async () => await secondReader.DisposeAsync());
                    await CleanupAsync(second.RetireAsync);
                    await CleanupAsync(first.RetireAsync);
                    await CleanupAsync(peer.RetireAsync);
                }
                if (primaryFailure is not null) cleanupFailures.Insert(0, primaryFailure);
                if (cleanupFailures.Count == 1)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(cleanupFailures[0]);
                if (cleanupFailures.Count > 1)
                    throw new AggregateException("Two native recipient ownership exercise failed.", cleanupFailures);

                async Task CleanupAsync(Func<Task> cleanup)
                {
                    try { await cleanup(); }
                    catch (Exception error) { cleanupFailures.Add(error); }
                }
            }, normalInitial: true, ordinaryCount: 12, diagnostics: true);
        });

    private static AgentDisplayToolPayloadReference[] References(RemoteAgentChat remote)
        => Assert.Single(Assert.Single(remote.RunningItems).Items).Contents.Select(content =>
            Assert.IsType<AgentDisplayToolPayloadReference>(AgentDisplayHistorySerialization.LazyPayloadReference(content))).ToArray();

    private static void AssertContent(AIContent expected, AIContent actual)
        => Assert.Equal(JsonSerializer.Serialize(expected, AIJsonUtilities.DefaultOptions),
            JsonSerializer.Serialize(actual, AIJsonUtilities.DefaultOptions));

    private sealed record NativeBodyRecipient(
        ControllableWebViewControl Browser, ChatOutputHtmlModel Model, Task NativeAckHeld,
        Func<AIContent[], Task> ExpandAsync, Func<AIContent[], Task> AssertBodiesAsync,
        Func<Task> CloseBodiesAsync, Func<Task> AssertOwnersAsync, Func<Task> CaptureInteractionAsync,
        Func<Task> AssertInteractionAsync, Func<Task> RetireAsync, AgentStartupProgress Startup,
        AgentChatEditorControl Editor) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(this.RetireAsync());
    }

    private async Task<NativeBodyRecipient> OpenNativeBodyRecipientAsync(IAgentChat remote,
        AgentStartupProgress? retainedStartup = null)
    {
        var progress = retainedStartup ?? new AgentStartupProgress(useBoundedHistory: true);
        if (retainedStartup is null) progress.Observe(remote);
        var browser = new ControllableWebViewControl { EnableRenderCompletionGating = false };
        browser.AddStartupScript(NativeReceiverObservationScript + """
            window.nativeRecipientWork = { commands: 0, bytes: 0 };
            observeNativeReceiver(message => {
              nativeRecipientWork.commands++;
              nativeRecipientWork.bytes += new TextEncoder().encode(message).length;
            });
            Object.defineProperty(navigator, 'clipboard', { configurable: true, value: {
              writeText: text => { window.nativeRecipientCopy = text; return Promise.resolve(); }
            } });
            window.nativeHeldAcks = [];
            const post = chrome.webview.postMessage.bind(chrome.webview);
            window.releaseNativeAcks = function() {
              window.holdNativeAck = false;
              for (const ack of nativeHeldAcks.splice(0)) post(ack);
            };
            chrome.webview.postMessage = function(message) {
              const value = typeof message === 'string' ? JSON.parse(message) : message;
              if (window.holdNativeAck && value.type === 'renderComplete') {
                nativeHeldAcks.push(message);
                post(JSON.stringify({type: 'nativeAckHeld', generation: value.generation, epoch: value.epoch}));
                return;
              }
              post(message);
            };
            """);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ackHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readingHistory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<string>();
        browser.Ready += (_, _) => ready.TrySetResult();
        browser.JavaScriptMessageReceived += (_, body) =>
        {
            using var message = JsonDocument.Parse(body);
            if (!message.RootElement.TryGetProperty("type", out var type)) return;
            if (type.GetString() == "nativeAckHeld") ackHeld.TrySetResult();
            if (type.GetString() == "scrollState" && !message.RootElement.GetProperty("atBottom").GetBoolean())
                readingHistory.TrySetResult();
            if (type.GetString() is "error" or "commandFailed") errors.Add(body);
            if (type.GetString() == "toolBody")
                this.output.WriteLine($"BODY request target={message.RootElement.GetProperty("target").GetString()}; " +
                    $"generation={message.RootElement.GetProperty("generation").GetString()}");
        };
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
        }
        catch
        {
            window.Close();
            if (model is not null) await model.HistoryProjectionSettled;
            progress.Dispose();
            throw;
        }
        finally { ControllableBrowserFactory.Create = previousFactory; }
        Assert.NotNull(model);
        var graph = model.GraphRetirement;
        var source = remote.GetService(typeof(IAgentChatPresentationSource));
        var running = Assert.Single(model.RunningModels);
        var slot = Assert.Single(running.MessageSlots);
        var originals = model.HistorySlots.Select(item => (Slot: item, Model: item.Model, Group: item.Group)).ToArray();
        await WaitForNativeHistoryConditionAsync(browser,
            $"document.getElementById('{slot.Model.ElementId}')?.querySelector('.chat-tool-call') != null");
        var callId = JsonSerializer.Deserialize<string>(Assert.IsType<string>(
            await browser.InvokeScript($"document.getElementById('{slot.Model.ElementId}').querySelector('.chat-tool-call').id")))!;
        var id = callId[..^5];
        await browser.InvokeScript($$"""
            window.recipientOwners = {
              document, message: document.getElementById('{{slot.Model.ElementId}}'),
              call: document.getElementById('{{id}}-call'), result: document.getElementById('{{id}}-result')
            };
            """);
        var options = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" };
        async Task AssertBodiesAsync(AIContent[] contents)
        {
            for (var index = 0; index < contents.Length; index++)
            {
                var target = id + (index == 0 ? "-call" : "-result");
                try
                {
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"ChatDomStream.read(document.getElementById('{target}'), 'data-details-target') === " +
                        JsonSerializer.Serialize(JsonSerializer.Serialize(contents[index], options)));
                }
                catch (TimeoutException error)
                {
                    this.output.WriteLine($"BODY diagnostic target={target}; expectedInspectorLength=" +
                        JsonSerializer.Serialize(contents[index], options).Length);
                    try
                    {
                        this.output.WriteLine(Assert.IsType<string>(await browser.InvokeScript($$"""
                        (() => {
                          const target = document.getElementById('{{target}}');
                          const placeholder = target?.querySelector('[data-display-tool-payload]');
                          return JSON.stringify({
                            target: target?.id, open: target?.open,
                            generation: target?.getAttribute('data-chat-generation'),
                            occurrence: target?.getAttribute('data-chat-occurrence'),
                            inspectorLength: ChatDomStream.read(target, 'data-details-target')?.length,
                            reference: placeholder?.getAttribute('data-display-tool-payload'),
                            placeholderText: placeholder?.textContent?.slice(0, 256),
                            errors: {{JsonSerializer.Serialize(errors)}}
                          });
                        })()
                        """)));
                    }
                    catch (Exception diagnostic)
                    {
                        throw new AggregateException("Complete-body timeout and native diagnostic failure.", error, diagnostic);
                    }
                    throw;
                }
                var complete = index == 0
                    ? JsonSerializer.SerializeToElement(Assert.IsType<FunctionCallContent>(contents[index]).Arguments)
                        .GetProperty("complete").GetString()!
                    : JsonSerializer.SerializeToElement(Assert.IsType<FunctionResultContent>(contents[index]).Result)
                        .GetProperty("complete").GetString()!;
                await AssertNativeToolPayloadAsync(browser, target, contents[index], "complete: " + complete);
                await browser.InvokeScript($$"""
                    window.nativeRecipientCopy = undefined;
                    document.getElementById('{{target}}').querySelector('.copy-gutter-btn').click();
                    """);
                await WaitForNativeHistoryConditionAsync(browser, "window.nativeRecipientCopy !== undefined");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const complete = document.getElementById('{{target}}').cloneNode(true);
                      complete.querySelectorAll('.copy-gutter-btn').forEach(button => button.remove());
                      return nativeRecipientCopy === complete.innerText &&
                        nativeRecipientCopy.includes({{JsonSerializer.Serialize("complete: " + complete)}});
                    })()
                    """));
            }
        }
        async Task ExpandAsync(AIContent[] contents)
        {
            await browser.InvokeScript("""
                for (const body of [recipientOwners.call, recipientOwners.result])
                  for (let item = body; item; item = item.parentElement?.closest('details')) item.open = true;
                """);
            await AssertBodiesAsync(contents);
        }
        object? promotedSlot = null;
        async Task AssertOwnersAsync()
        {
            Assert.Same(graph, model.GraphRetirement);
            Assert.False(graph.IsCompleted);
            if (retainedStartup is null)
                Assert.Same(source, remote.GetService(typeof(IAgentChatPresentationSource)));
            else
                Assert.Same(progress.ObservedChat!.GetService(typeof(IAgentChatPresentationSource)),
                    model.AttachedDisplaySource);
            if (model.RunningModels.Count != 0)
            {
                Assert.Same(running, Assert.Single(model.RunningModels));
                Assert.Same(slot, Assert.Single(running.MessageSlots));
            }
            else
            {
                var canonicalOwner = Assert.Single(model.HistorySlots,
                    item => ReferenceEquals(slot.Model, item.Model));
                if (promotedSlot is null) promotedSlot = canonicalOwner;
                else Assert.Same(promotedSlot, canonicalOwner);
                Assert.Same(slot.Model, canonicalOwner.Model);
            }
            foreach (var original in originals)
            {
                Assert.Contains(original.Slot, model.HistorySlots);
                Assert.Same(original.Model, original.Slot.Model);
                Assert.Same(original.Group, original.Slot.Group);
            }
            var nativeOwners = await browser.InvokeScript($$"""
                (() => {
                  const checks = {
                    document:recipientOwners.document === document,
                    message:recipientOwners.message === document.getElementById('{{slot.Model.ElementId}}'),
                    call:recipientOwners.call === document.getElementById('{{id}}-call'),
                    result:recipientOwners.result === document.getElementById('{{id}}-result')
                  };
                  return Object.values(checks).every(Boolean) ? true : {checks,
                  runningRows:[...document.querySelectorAll('#running-items-container .chat-tool-call')].map(row => row.id),
                    projectedGroup:{{JsonSerializer.Serialize(slot.Group?.GroupId)}},
                    owners:['message', 'call', 'result'].map(name => {
                      const original = recipientOwners[name], current = document.getElementById(original.id);
                      return {name, id:original.id, connected:original.isConnected, current:!!current,
                        originalGeneration:original.dataset.chatGeneration,
                        currentGeneration:current?.dataset.chatGeneration,
                        originalOccurrence:original.dataset.chatOccurrence,
                        currentOccurrence:current?.dataset.chatOccurrence,
                        currentMessage:current?.closest('.chat-message')?.id,
                        currentRegion:current?.closest('[data-chat-owned-region]')?.id};
                    })};
                })()
                """);
            Assert.True(nativeOwners == "true", nativeOwners);
            Assert.Empty(errors);
        }
        var retired = false;
        return new(browser, model, ackHeld.Task, ExpandAsync, AssertBodiesAsync,
            async () => { await browser.InvokeScript("recipientOwners.call.open = false; recipientOwners.result.open = false;"); },
            AssertOwnersAsync,
            async () =>
            {
                await WaitForFrameSyncAsync(browser);
                readingHistory = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await browser.InvokeScript($$"""
                    (() => {
                      window.recipientScrollCalls = [];
                      const scroll = window.scrollTo;
                      window.scrollTo = function(...args) {
                        recipientScrollCalls.push({args, stack: new Error().stack});
                        return scroll.apply(this, args);
                      };
                      const body = recipientOwners.message;
                      body.style.maxHeight = '16px'; body.style.overflow = 'auto'; body.scrollTop = 8;
                      const ordinary = document.getElementById('{{originals[0].Model.ElementId}}').querySelector('p');
                      const text = document.createTreeWalker(ordinary, NodeFilter.SHOW_TEXT).nextNode();
                      recipientOwners.call.querySelector('summary').focus({ preventScroll: true });
                      getSelection().setBaseAndExtent(text, 3, text, 1);
                      window.recipientInteractionText = text;
                    })()
                    """);
                if (await browser.InvokeScript("document.body.scrollHeight > innerHeight + 24") == "true")
                {
                    await browser.InvokeScript(
                        "window.dispatchEvent(new WheelEvent('wheel', {deltaY: -100})); window.scrollTo(0, 0);");
                    await readingHistory.Task.WaitAsync(TestContext.Current.CancellationToken);
                }
                await browser.InvokeScript("""
                    (() => {
                      const body = recipientOwners.message;
                      window.recipientInteraction = {
                        text: recipientInteractionText, focus: document.activeElement, scroll: body.scrollTop,
                        viewport: scrollY, anchor: body.getBoundingClientRect().top
                      };
                    })()
                    """);
            },
            async () =>
            {
                this.output.WriteLine("NATIVE INTERACTION " + await browser.InvokeScript("""
                    (() => {
                      const old = recipientInteraction, selection = getSelection(), body = recipientOwners.message;
                      return JSON.stringify({
                        focus: document.activeElement === old.focus,
                        capturedScroll: old.scroll, scroll: body.scrollTop,
                        scrollHeight: body.scrollHeight, clientHeight: body.clientHeight,
                        viewport: scrollY, capturedViewport: old.viewport,
                        anchor: body.getBoundingClientRect().top, capturedAnchor: old.anchor,
                        textConnected: old.text.isConnected,
                        anchorNode: selection.anchorNode === old.text, anchorOffset: selection.anchorOffset,
                        focusNode: selection.focusNode === old.text, focusOffset: selection.focusOffset,
                        scrollCalls: recipientScrollCalls
                      });
                    })()
                    """));
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      const old = recipientInteraction, selection = getSelection();
                      return document.activeElement === old.focus && old.scroll > 0 &&
                        recipientOwners.message.scrollTop === old.scroll &&
                        Math.abs(scrollY - old.viewport) <= 1 &&
                        Math.abs(recipientOwners.message.getBoundingClientRect().top - old.anchor) <= 1 &&
                        selection.anchorNode === old.text && selection.anchorOffset === 3 &&
                        selection.focusNode === old.text && selection.focusOffset === 1;
                    })()
                    """));
            },
            async () =>
            {
                if (retired) return;
                retired = true;
                window.Close();
                await model.HistoryProjectionSettled;
                progress.Dispose();
            }, progress, editor);
    }
}
