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
using Phantom.Workspaces.Testing;
using ProductionRecoveryTests = ProductionRecovery::Phantom.Workspaces.Tests.RemoteCanonicalHistoryTests;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionCanonicalRecovery_RetainsActualNativeOwnersAndCompleteOrdinaryEof(bool reverse)
        => this.ProductionCanonicalRecoveryAsync(reverse, pressure: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionCanonicalRecovery_NativeAcknowledgementBoundsContinuousIngress(bool reverse)
        => this.ProductionCanonicalRecoveryAsync(reverse, pressure: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionCanonicalRecovery_SignedRecoveryBoundsIngressWithNativeAcknowledgementHeld(bool reverse)
        => this.ProductionCanonicalRecoveryAsync(reverse, pressure: true, recoveryPressure: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionCanonicalRecovery_InteractionLossAndTurnoverCompleteWithAllPressureHeld(bool reverse)
        => this.ProductionCanonicalRecoveryAsync(reverse, pressure: true, recoveryPressure: true, interactionRecovery: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionCanonicalRecovery_RetiresActualGraphWithNativeAcknowledgementHeld(bool reverse)
        => this.ProductionCanonicalRecoveryAsync(reverse, pressure: false, retireHeld: true);

    private Task ProductionCanonicalRecoveryAsync(bool reverse, bool pressure, bool retireHeld = false,
        bool recoveryPressure = false, bool interactionRecovery = false)
        => this.fixture.InvokeAsync(async () =>
        {
            async Task<(long Commands, long Bytes, long Frames, long WireBytes)> RunAsync(int count)
            {
                (long Commands, long Bytes, long Frames, long WireBytes) work = default;
                await ProductionRecoveryTests.WithNativeCanonicalRecoveryAsync(count, reverse, async scenario =>
                {
                    using var progress = new AgentStartupProgress(useBoundedHistory: true);
                    progress.Observe(scenario.Remote);
                    var browser = new ControllableWebViewControl { EnableRenderCompletionGating = !pressure };
                    browser.AddStartupScript(NativeReceiverObservationScript + """
                        window.nativeRemoteWork = { commands: 0, bytes: 0 };
                        window.nativeRemoteScrollCalls = [];
                        const originalNativeScrollTo = window.scrollTo;
                        window.scrollTo = function(...args) {
                          nativeRemoteScrollCalls.push({kind: 'call', args, stack: new Error().stack});
                          if (nativeRemoteScrollCalls.length > 16) nativeRemoteScrollCalls.shift();
                          return originalNativeScrollTo.apply(this, args);
                        };
                        window.addEventListener('scroll', () => {
                          nativeRemoteScrollCalls.push({kind: 'event', scroll: scrollY, height: innerHeight,
                            width: innerWidth, documentHeight: document.documentElement.scrollHeight});
                          if (nativeRemoteScrollCalls.length > 16) nativeRemoteScrollCalls.shift();
                        });
                        observeNativeReceiver(message => {
                          nativeRemoteWork.commands++;
                          nativeRemoteWork.bytes += new TextEncoder().encode(message).length;
                        });
                        window.nativeHeldAcks = [];
                        const originalNativePost = chrome.webview.postMessage.bind(chrome.webview);
                        window.releaseNativeAcks = function() {
                          window.holdNativeAck = false;
                          for (const ack of nativeHeldAcks.splice(0)) originalNativePost(ack);
                        };
                        chrome.webview.postMessage = function(message) {
                          const value = typeof message === 'string' ? JSON.parse(message) : message;
                          if (window.holdNativeAck && value.type === 'renderComplete') {
                            nativeHeldAcks.push(message);
                            originalNativePost(JSON.stringify({type: 'nativeAckHeld', generation: value.generation, epoch: value.epoch}));
                            return;
                          }
                          originalNativePost(message);
                        };
                        """);
                    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    browser.Ready += (_, _) => ready.TrySetResult();
                    var errors = new List<string>();
                    TaskCompletionSource? scrollUnlocked = null;
                    var nativeAckHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void ObserveError(object? sender, string body)
                    {
                        using var message = JsonDocument.Parse(body);
                        if (!message.RootElement.TryGetProperty("type", out var type)) return;
                        if (type.GetString() is "error" or "commandFailed") errors.Add(body);
                        if (type.GetString() == "nativeAckHeld") nativeAckHeld.TrySetResult();
                        if (type.GetString() == "scrollState" &&
                            !message.RootElement.GetProperty("atBottom").GetBoolean())
                            scrollUnlocked?.TrySetResult();
                    }
                    browser.JavaScriptMessageReceived += ObserveError;
                    var previousFactory = ControllableBrowserFactory.Create;
                    var browserCreations = 0;
                    ControllableBrowserFactory.Create = () =>
                    {
                        browserCreations++;
                        Assert.Equal(1, browserCreations);
                        return browser;
                    };
                    var editor = new AgentChatEditorControl { StartupProgress = progress };
                    var window = CreateOffscreenWindow(editor);
                    ChatOutputHtmlModel? model = null;
                    Exception? primaryFailure = null;
                    AgentViewModel? agent = null;
                    List<Exception> cleanupFailures = [];
                    var windowClosed = false;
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
                        await scenario.OlderReadEntered;
                        Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                        var graph = model.GraphRetirement;
                        var source = scenario.Remote.GetService(typeof(IAgentChatPresentationSource));
                        var originals = model.HistorySlots.Select(slot => (Slot: slot, Model: slot.Model, Group: slot.Group)).ToArray();
                        await model.NavigateHistoryAsync(originals[0].Model.SourceIndex);
                        var toolSlots = originals.TakeLast(2).ToArray();
                        var group = toolSlots[0].Group;
                        Assert.NotNull(group);
                        Assert.Same(group, toolSlots[1].Group);
                        var groupId = group.GroupId;
                        await WaitForNativeHistoryConditionAsync(browser,
                            $"document.getElementById('{groupId}')?.querySelectorAll('.chat-tool-call').length === 2");
                        await browser.InvokeScript($$"""
                            (() => {
                              const root = document.getElementById('{{groupId}}');
                              for (const call of root.querySelectorAll('.chat-tool-call'))
                                for (let item = call; item; item = item.parentElement?.closest('details')) item.open = true;
                            })()
                            """);
                        await WaitForNativeHistoryConditionAsync(browser, $$"""
                            Array.from(document.getElementById('{{groupId}}').querySelectorAll('.chat-tool-call'))
                              .every(call => call.querySelector('pre') !== null)
                            """);
                        await browser.InvokeScript($$"""
                            (() => {
                              const root = document.getElementById('{{groupId}}');
                              const calls = Array.from(root.querySelectorAll('.chat-tool-call'));
                              const body = document.getElementById('{{groupId}}-body');
                              body.style.maxHeight = '64px'; body.style.overflow = 'auto'; body.scrollTop = 8;
                              const text = document.createTreeWalker(calls[0].querySelector('pre'), NodeFilter.SHOW_TEXT).nextNode();
                              calls[0].querySelector('summary').focus();
                              getSelection().setBaseAndExtent(text, 3, text, 1);
                              window.nativeRemoteOwners = {
                                document, root, calls, body, text, scroll: body.scrollTop,
                                focus: document.activeElement,
                                messages: Array.from(document.querySelectorAll('.chat-message')),
                                codes: calls.map(call => call.querySelector('pre'))
                              };
                            })()
                            """);
                        scrollUnlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        await browser.InvokeScript("""
                            window.dispatchEvent(new WheelEvent('wheel', {deltaY: -100}));
                            window.scrollBy(0, -100);
                            """);
                        await scrollUnlocked.Task.WaitAsync(TestContext.Current.CancellationToken);
                        await WaitForFrameSyncAsync(browser);
                        await browser.InvokeScript("""
                            // Window rebasing can change document offsets; compensation
                            // must preserve the actual native reader's screen position.
                            window.nativeDocumentOffset = function(node) {
                              return node.getBoundingClientRect().top - document.documentElement.getBoundingClientRect().top;
                            };
                            nativeRemoteOwners.anchor = nativeRemoteOwners.root.getBoundingClientRect().top;
                            nativeRemoteOwners.viewportScroll = window.scrollY;
                            nativeRemoteOwners.viewportHeight = innerHeight;
                            nativeRemoteOwners.viewportNode = document.elementFromPoint(innerWidth / 2, innerHeight / 3)
                              .closest('.chat-message');
                            nativeRemoteOwners.viewportAnchor = nativeRemoteOwners.viewportNode.getBoundingClientRect().top;
                            nativeRemoteOwners.viewportDocumentOffset = nativeDocumentOffset(nativeRemoteOwners.viewportNode);
                            nativeRemoteScrollCalls = [];
                            """);
                        var viewportOwnerId = JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                            await browser.InvokeScript("nativeRemoteOwners.viewportNode.id")))!;
                        var protectedOwnerIds = toolSlots.Select(slot => slot.Model.ElementId)
                            .Append(viewportOwnerId).ToHashSet(StringComparer.Ordinal);
                        var stage = "live-before-EOF";
                        async Task AssertOwnersAsync(bool drain = true)
                        {
                            if (drain)
                            {
                                await model.DrainHistoryAsync();
                                await WaitForFrameSyncAsync(browser);
                            }
                            else
                            {
                                Assert.True(nativeAckHeld.Task.IsCompletedSuccessfully);
                                await WaitForHeldPublicationFrameAsync(browser, browser.EndBatchAsync());
                            }
                            Assert.Same(graph, model.GraphRetirement);
                            Assert.Same(source, scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
                            Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
                            var firstAdmitted = model.HistorySlots.Min(slot => slot.Model.SourceIndex);
                            var retiredOwnerIds = originals.Where(old => old.Model.SourceIndex < firstAdmitted &&
                                !protectedOwnerIds.Contains(old.Model.ElementId)).Select(old => old.Model.ElementId).ToArray();
                            this.output.WriteLine($"MANAGED OWNER STAGE {stage}: first admitted={firstAdmitted}; " +
                                $"retired offscreen owners={string.Join(",", retiredOwnerIds)}; " +
                                $"protected owners={string.Join(",", protectedOwnerIds)}");
                            foreach (var old in originals)
                            {
                                if (retiredOwnerIds.Contains(old.Model.ElementId, StringComparer.Ordinal))
                                    Assert.DoesNotContain(model.HistorySlots, slot => ReferenceEquals(slot, old.Slot));
                                else
                                    Assert.Contains(model.HistorySlots, slot => ReferenceEquals(slot, old.Slot));
                                Assert.Same(old.Model, old.Slot.Model);
                                Assert.Same(old.Group, old.Slot.Group);
                            }
                            await browser.InvokeScript($"window.nativeRetiredOwnerIds = {JsonSerializer.Serialize(retiredOwnerIds)};");
                            this.output.WriteLine($"NATIVE OWNER STAGE {stage}: " + await browser.InvokeScript("""
                                ({
                                  anchor: nativeRemoteOwners.root.getBoundingClientRect().top,
                                  expectedAnchor: nativeRemoteOwners.anchor,
                                  viewportScroll: scrollY, expectedScroll: nativeRemoteOwners.viewportScroll +
                                    nativeDocumentOffset(nativeRemoteOwners.viewportNode) - nativeRemoteOwners.viewportDocumentOffset,
                                  viewportHeight: innerHeight, expectedHeight: nativeRemoteOwners.viewportHeight,
                                  viewportWidth: innerWidth, documentHeight: document.documentElement.scrollHeight,
                                  scrollCalls: nativeRemoteScrollCalls,
                                  visibleAnchor: nativeRemoteOwners.viewportNode.getBoundingClientRect().top,
                                  expectedVisibleAnchor: nativeRemoteOwners.viewportAnchor,
                                  focus: document.activeElement === nativeRemoteOwners.focus,
                                  bodyScroll: nativeRemoteOwners.body.scrollTop, expectedBodyScroll: nativeRemoteOwners.scroll,
                                  selectionAnchor: getSelection().anchorNode === nativeRemoteOwners.text,
                                  anchorOffset: getSelection().anchorOffset, focusOffset: getSelection().focusOffset,
                                  root: nativeRemoteOwners.root === document.getElementById(nativeRemoteOwners.root.id),
                                  calls: nativeRemoteOwners.calls.every((node, index) => node.isConnected && node.open &&
                                    node === document.getElementById(node.id) && node.querySelector('pre') === nativeRemoteOwners.codes[index]),
                                  messages: nativeRemoteOwners.messages.every(node => nativeRetiredOwnerIds.includes(node.id)
                                    ? !node.isConnected && document.getElementById(node.id) === null
                                    : node.isConnected && node === document.getElementById(node.id))
                                })
                                """));
                            Assert.Equal("true", await browser.InvokeScript("""
                                (() => {
                                  const old = window.nativeRemoteOwners, selection = getSelection();
                                  return old.document === document && old.root.isConnected &&
                                    old.root === document.getElementById(old.root.id) &&
                                    old.messages.every(node => nativeRetiredOwnerIds.includes(node.id)
                                      ? !node.isConnected && document.getElementById(node.id) === null
                                      : node.isConnected && node === document.getElementById(node.id)) &&
                                    old.calls.every((node, index) => node.isConnected && node.open &&
                                      node === document.getElementById(node.id) && node.querySelector('pre') === old.codes[index]) &&
                                    document.activeElement === old.focus && old.body.scrollTop === old.scroll && old.scroll > 0 &&
                                    Math.abs(old.root.getBoundingClientRect().top - old.anchor) <= 1 &&
                                    Math.abs(window.scrollY - old.viewportScroll -
                                      (nativeDocumentOffset(old.viewportNode) - old.viewportDocumentOffset)) <= 1 &&
                                    old.viewportNode.isConnected &&
                                    old.viewportNode === document.getElementById(old.viewportNode.id) &&
                                    Math.abs(old.viewportNode.getBoundingClientRect().top - old.viewportAnchor) <= 1 &&
                                    old.viewportNode.getBoundingClientRect().bottom > 0 &&
                                    old.viewportNode.getBoundingClientRect().top < innerHeight &&
                                    selection.anchorNode === old.text && selection.anchorOffset === 3 &&
                                    selection.focusNode === old.text && selection.focusOffset === 1;
                                })()
                                """));
                            Assert.Empty(errors);
                        }
                        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        void Completed(object? sender, AgentChatHistoryItem item)
                        {
                            if (item.Role == ChatRole.Assistant) completed.TrySetResult();
                        }
                        scenario.Remote.TurnCompleted += Completed;
                        try
                        {
                            var queues = scenario.Remote.InputQueues;
                            var result = await queues.EnqueueAsync(new EnqueueAgentInputRequest
                            {
                                TargetQueueId = queues.DefaultQueue.Snapshot.QueueId,
                                Messages = [new ChatMessage(ChatRole.User,
                                    "content-tokens: native live before EOF " + new string('p', 512))],
                                ExpectedRevision = queues.Snapshot.Revision, CommandId = Guid.NewGuid(),
                            }, TestContext.Current.CancellationToken);
                            Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
                            await completed.Task.WaitAsync(TestContext.Current.CancellationToken);
                        }
                        finally { scenario.Remote.TurnCompleted -= Completed; }
                        await AssertOwnersAsync();
                        Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                        stage = "ready-handoff";
                        using var logger = new ObservableLoggerFactory();
                        agent = new AgentViewModel(new()
                        {
                            AgentChat = scenario.Remote, DisplayName = "Synthetic native remote", Description = "",
                            LoggerFactory = logger, ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                            StartupProgress = progress,
                        });
                        progress.CompleteReady(agent);
                        editor.DataContext = agent;
                        await AssertOwnersAsync();
                        Assert.Equal(1, browserCreations);
                        if (pressure)
                        {
                            await scenario.StartCancellationTargetAsync();
                            await AssertOwnersAsync();
                            stage = "held-native-ACK";
                            var sourceWork = scenario.SourceHistoryWork();
                            var beforeAck = scenario.AppliedCursor();
                            Task publication = Task.CompletedTask;
                            Task graphPublication = Task.CompletedTask;
                            if (!recoveryPressure)
                            {
                                await browser.InvokeScript("window.holdNativeAck = true");
                                publication = scenario.PublishOrdinaryAsync("native pressure admission");
                                await nativeAckHeld.Task.WaitAsync(TestContext.Current.CancellationToken);
                                graphPublication = model.DrainHistoryAsync();
                                Assert.False(graphPublication.IsCompleted,
                                    "Actual graph publication completed before its held native render acknowledgement.");
                                Assert.Equal(beforeAck, scenario.AppliedCursor());
                            }
                            var graphBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            model.ProjectionBackpressureObserved = () => graphBlocked.TrySetResult();
                            var recoveryBlocked = new TaskCompletionSource<(int Records, long Bytes)>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                            scenario.ObserveRecoveryPressure((records, bytes) =>
                                recoveryBlocked.TrySetResult((records, bytes)));
                            var serverBlocked = new TaskCompletionSource<(int Accepted, int Records, long Bytes)>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                            var keepProducing = true;
                            using var producerCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                                TestContext.Current.CancellationToken);
                            Task<int>? producer = null;
                            Exception? pressureFailure = null;
                            async Task SaturateAsync()
                            {
                                if (recoveryPressure)
                                {
                                    await browser.InvokeScript("window.holdNativeAck = true");
                                    scenario.PermitOlderPage();
                                    var rendezvous = await Task.WhenAny(nativeAckHeld.Task, model.DisplayHistoryHydrated);
                                    if (ReferenceEquals(rendezvous, model.DisplayHistoryHydrated))
                                    {
                                        await model.DisplayHistoryHydrated;
                                        Assert.Fail("Ordinary EOF overtook the explicitly withheld older-page publication.");
                                    }
                                    await nativeAckHeld.Task.WaitAsync(TestContext.Current.CancellationToken);
                                    graphPublication = model.DrainHistoryAsync();
                                    Assert.False(graphPublication.IsCompleted);
                                    Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                                    beforeAck = scenario.AppliedCursor();
                                }
                                var sourceBeforeIngress = scenario.SourceHistoryWork();
                                producer = scenario.PublishPressureAsync(() => keepProducing,
                                    (accepted, records, bytes) => serverBlocked.TrySetResult((accepted, records, bytes)),
                                    producerCancellation.Token);
                                try
                                {
                                var saturation = await Task.WhenAny(serverBlocked.Task, producer);
                                Assert.Same(serverBlocked.Task, saturation);
                                var pending = await serverBlocked.Task;
                                if (recoveryPressure)
                                {
                                    var retained = await recoveryBlocked.Task.WaitAsync(TestContext.Current.CancellationToken);
                                    Assert.InRange(retained.Records, 1, 4096);
                                    Assert.InRange(retained.Bytes, 4 * 1024 * 1024, 4 * 1024 * 1024 + 64 * 1024);
                                }
                                else await graphBlocked.Task.WaitAsync(TestContext.Current.CancellationToken);
                                Assert.False(producer.IsCompleted);
                                if (!recoveryPressure) Assert.False(model.WaitForProjectionCapacityAsync().IsCompleted);
                                // During recovery, the held ordinary-page publication can already be
                                // in the native sink, outside the graph channel's pending counters.
                                Assert.InRange(model.PendingRecords, recoveryPressure ? 0 : 1, ChatOutputHtmlModel.PendingRecordLimit);
                                Assert.InRange(model.PendingBytes, recoveryPressure ? 0 : ChatOutputHtmlModel.PendingByteLimit,
                                    ChatOutputHtmlModel.PendingByteLimit + 64 * 1024);
                                Assert.InRange(browser.PendingPublicationRecords, 1, 4096);
                                Assert.InRange(browser.PendingPublicationBytes, 1, 4 * 1024 * 1024);
                                Assert.Equal(beforeAck, scenario.AppliedCursor());
                                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                                Assert.False(graphPublication.IsCompleted);
                                var currentWork = scenario.SourceHistoryWork();
                                var ingress = currentWork.PressureAccepted - sourceBeforeIngress.PressureAccepted;
                                Assert.Equal(ingress, currentWork.CapturedRows - sourceBeforeIngress.CapturedRows);
                                Assert.Equal(2L * ingress, currentWork.PositionVisits - sourceBeforeIngress.PositionVisits);
                                Assert.Equal(sourceBeforeIngress.SnapshotVisits, currentWork.SnapshotVisits);
                                if (!recoveryPressure)
                                {
                                    Assert.Equal(currentWork.PressureAccepted + 1, currentWork.CapturedRows - sourceWork.CapturedRows);
                                    Assert.Equal(2L * (currentWork.PressureAccepted + 1), currentWork.PositionVisits - sourceWork.PositionVisits);
                                    Assert.Equal(sourceWork.SnapshotVisits, currentWork.SnapshotVisits);
                                }
                                this.output.WriteLine($"NATIVE SATURATION reverse={reverse} recovery={recoveryPressure} N={count}: " +
                                    $"firstHighWater={pending.Accepted}, accepted={currentWork.PressureAccepted}, server={pending.Records}/{pending.Bytes}, " +
                                    $"graph={model.PendingRecords}/{model.PendingBytes}, " +
                                    $"native={browser.PendingPublicationRecords}/{browser.PendingPublicationBytes}");
                                stage = "held-pressure-applied-input-and-active-cancel";
                                await scenario.CompleteHeldInteractionsAsync();
                                Assert.True(keepProducing);
                                Assert.False(producer.IsCompleted);
                                Assert.False(graphPublication.IsCompleted);
                                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                                Assert.Equal(beforeAck, scenario.AppliedCursor());
                                Assert.InRange(browser.PendingPublicationRecords, 1, 4096);
                                await AssertOwnersAsync(drain: false);
                                this.output.WriteLine($"NATIVE HELD INTERACTION COMPLETE reverse={reverse} recovery={recoveryPressure} N={count}");
                                }
                                finally
                                {
                                    keepProducing = false;
                                    try { await browser.InvokeScript("window.releaseNativeAcks()"); }
                                    catch (Exception error) { cleanupFailures.Add(error); }
                                    scenario.ReleaseCancellationTarget();
                                }
                            }
                            try
                            {
                                if (recoveryPressure) await scenario.RecoverAsync(SaturateAsync);
                                else await SaturateAsync();
                            }
                            catch (Exception error) { pressureFailure = error; }
                            finally
                            {
                                keepProducing = false;
                                scenario.ReleaseCancellationTarget();
                                try { await browser.InvokeScript("window.releaseNativeAcks()"); }
                                catch (Exception error) { cleanupFailures.Add(error); }
                                try { await publication; }
                                catch (Exception error) { cleanupFailures.Add(error); }
                                if (producer is not null)
                                {
                                    try { await producer; }
                                    catch (Exception error) { cleanupFailures.Add(error); }
                                }
                                try { await graphPublication; }
                                catch (Exception error) { cleanupFailures.Add(error); }
                                model.ProjectionBackpressureObserved = null;
                                scenario.ObserveRecoveryPressure(null);
                            }
                            if (pressureFailure is not null)
                                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(pressureFailure);
                            await AssertOwnersAsync();
                            Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                        }
                        scenario.ReleaseOlder();
                        stage = "ordinary-EOF";
                        await model.DisplayHistoryHydrated;
                        await AssertOwnersAsync();
                        stage = "signed-recovery";
                        await scenario.RecoverAsync(() => AssertOwnersAsync());
                        await AssertOwnersAsync();
                        var all = await model.CaptureCanonicalDisplayHistoryAsync();
                        var server = scenario.ServerHistory();
                        Assert.Equal(count + (pressure ? 4 : 2), all.Length);
                        if (pressure)
                        {
                            Assert.Single(all, row => row.Role == ChatRole.User &&
                                row.Contents.OfType<TextContent>().Any(text =>
                                    text.Text == "native separately gated active cancellation target"));
                            Assert.Single(all, row => row.Role == AgentChatHistoryItem.DiagnosticChatRole &&
                                row.Contents.OfType<TextContent>().Any(text => text.Text == "Interrupted by user."));
                        }
                        Assert.Equal(server.Select(row => row.Role), all.Select(row => row.Role));
                        Assert.Equal(server.Select(row => string.Concat(row.Contents.OfType<TextContent>().Select(text => text.Text))),
                            all.Select(row => string.Concat(row.Contents.OfType<TextContent>().Select(text => text.Text))));
                        Assert.Equal("native corrected first", string.Concat(all[0].Contents.OfType<TextContent>().Select(text => text.Text)));
                        for (var index = 0; index < 2; index++)
                        {
                            var call = Assert.Single(server[count - 2 + index].Contents.OfType<FunctionCallContent>());
                            await AssertNativeToolPayloadAsync(browser, toolSlots[index].Model.ElementId + "-0-call",
                                call, "complete: " + new string('x', 8192) + $" native body {index}");
                        }
                        Task? retirementReceipt = null;
                        if (retireHeld)
                        {
                            stage = "retire-held-native-publication";
                            var before = scenario.AppliedCursor();
                            await browser.InvokeScript("window.holdNativeAck = true");
                            await scenario.PublishOrdinaryAsync("synthetic retirement after complete EOF");
                            await nativeAckHeld.Task.WaitAsync(TestContext.Current.CancellationToken);
                            retirementReceipt = browser.EndBatchAsync();
                            Assert.False(retirementReceipt.IsCompleted);
                            Assert.Equal(before, scenario.AppliedCursor());
                            Assert.InRange(browser.PendingPublicationRecords, 1, 4096);
                        }
                        if (retirementReceipt is null)
                            await WaitForFrameSyncAsync(browser);
                        else
                            await WaitForHeldPublicationFrameAsync(browser, retirementReceipt);
                        using var encoded = JsonDocument.Parse(Assert.IsType<string>(
                            await browser.InvokeScript("({commands: nativeRemoteWork.commands, bytes: nativeRemoteWork.bytes})")));
                        if (retirementReceipt is not null)
                        {
                            window.Close();
                            windowClosed = true;
                            await model.HistoryProjectionSettled;
                            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retirementReceipt);
                            Assert.Equal(0, browser.PendingPublicationRecords);
                            Assert.Equal(0, browser.PendingPublicationBytes);
                            scenario.ObserveOwnership(stage + "/native-retired-before-upstream-join");
                            await scenario.DrainUpstreamAsync();
                        }
                        var received = scenario.ReceivedWork();
                        work = (encoded.RootElement.GetProperty("commands").GetInt64(),
                            encoded.RootElement.GetProperty("bytes").GetInt64(), received.Frames, received.Bytes);
                        Assert.Equal(0, model.PendingRecords);
                        Assert.Equal(0, model.PendingBytes);
                        var ownership = scenario.OwnershipMetrics();
                        scenario.ObserveOwnership(stage + "/before-original-bank-assertions");
                        var transactionAllowance = ownership["server-publication-transaction-allowance"];
                        const long bankBytes = 4 * 1024 * 1024;
                        foreach (var (name, encodedOwnership) in ownership)
                        {
                            if (name is "client-envelope-allowance" or "server-publication-transaction-allowance") continue;
                            var value = encodedOwnership.Deserialize<ProjectionOwnershipSnapshot>();
                            Assert.Equal(value.AdmittedRecords - value.RetiredRecords, value.Records);
                            Assert.Equal(value.AdmittedBytes - value.RetiredBytes, value.Bytes);
                            if (name is "client-commands" or "server-prepared-normal" or "server-prepared-interrupt" or
                                "client-body-normal" or "client-body-interrupt")
                            {
                                Assert.Equal(0, value.Records);
                                Assert.Equal(0, value.Bytes);
                                if (pressure) Assert.True(value.AdmittedRecords > 0, name);
                            }
                            if (name is "server-publications" or "server-MAIN" or "server-replay" or
                                "client-receive" or "client-admission" or "client-read-results")
                                Assert.True(value.AdmittedRecords > 0, name);
                            if (name is "server-publications" or "server-MAIN" or "client-receive" or
                                "client-admission" or "client-recovery" or "client-read-results")
                            {
                                Assert.Equal(0, value.Records);
                                Assert.Equal(0, value.Bytes);
                            }
                            var recordLimit = name switch
                            {
                                // This single-viewer scenario has one crossing owner transaction,
                                // one raced owner transaction, and one reserved initial cut.
                                "server-publications" => 4096 + 3 * transactionAllowance.GetProperty("Records").GetInt64(),
                                "server-MAIN" => 4097 + 4097,
                                "server-replay" => 4096 + value.LargestAdmissionRecords,
                                "client-receive" => 1,
                                "client-admission" => 64,
                                "client-recovery" => 4096 + 64 + value.LargestAdmissionRecords,
                                "client-read-results" => 8,
                                "client-commands" => 8,
                                "server-prepared-normal" or "client-body-normal" => 6,
                                _ => 2,
                            };
                            var byteLimit = name switch
                            {
                                "server-publications" => bankBytes + 3 * transactionAllowance.GetProperty("CostBytes").GetInt64(),
                                "server-MAIN" => bankBytes + value.LargestAdmissionBytes +
                                    3 * transactionAllowance.GetProperty("CostBytes").GetInt64(),
                                "server-replay" => 2 * bankBytes + value.LargestAdmissionBytes,
                                "client-receive" => value.LargestAdmissionBytes,
                                "client-admission" => Math.Max(bankBytes, value.LargestAdmissionBytes),
                                "client-recovery" => bankBytes + value.LargestAdmissionBytes +
                                    Math.Max(bankBytes, ownership["client-admission"].GetProperty("LargestAdmissionBytes").GetInt64()) +
                                    64 * ownership["client-envelope-allowance"].GetInt64(),
                                "client-read-results" => 8 * value.LargestAdmissionBytes,
                                "client-commands" => 8 * 32 * 1024,
                                _ => bankBytes + value.LargestAdmissionBytes,
                            };
                            Assert.InRange(value.PeakRecords, 0, recordLimit);
                            Assert.InRange(value.PeakBytes, 0, byteLimit);
                            this.output.WriteLine($"NATIVE OWNERSHIP reverse={reverse} N={count} {name}: " +
                                $"{encodedOwnership.GetRawText()}, allowance={recordLimit}/{byteLimit}");
                        }
                        this.output.WriteLine($"NATIVE TRANSACTION COST ALLOWANCE reverse={reverse} N={count}: " +
                            transactionAllowance.GetRawText());
                        var graphOwnership = model.Ownership;
                        Assert.Equal(graphOwnership.AdmittedRecords, graphOwnership.RetiredRecords);
                        Assert.Equal(graphOwnership.AdmittedBytes, graphOwnership.RetiredBytes);
                        Assert.InRange(graphOwnership.PeakRecords, 0,
                            ChatOutputHtmlModel.PendingRecordLimit + graphOwnership.LargestAdmissionRecords);
                        Assert.InRange(graphOwnership.PeakBytes, 0,
                            ChatOutputHtmlModel.PendingByteLimit + graphOwnership.LargestAdmissionBytes);
                        var nativeOwnership = browser.PublicationOwnership;
                        Assert.Equal(nativeOwnership.AdmittedRecords - nativeOwnership.RetiredRecords, nativeOwnership.Records);
                        Assert.Equal(nativeOwnership.AdmittedBytes - nativeOwnership.RetiredBytes, nativeOwnership.Bytes);
                        Assert.InRange(nativeOwnership.PeakRecords, 0, Math.Max(4096, nativeOwnership.LargestAdmissionRecords));
                        Assert.InRange(nativeOwnership.PeakBytes, 0, Math.Max(bankBytes, nativeOwnership.LargestAdmissionBytes));
                        this.output.WriteLine($"NATIVE OWNERSHIP reverse={reverse} N={count} graph-cost: {graphOwnership}; " +
                            $"native-UTF8: {nativeOwnership}");
                        Assert.Empty(errors);
                    }
                    catch (Exception error)
                    {
                        primaryFailure = error;
                        scenario.ObserveOwnership("native-exercise-failed-before-cleanup");
                        scenario.StopUnavailableCarrierWaits();
                    }
                    finally
                    {
                        scenario.ReleaseOlder();
                        scenario.ReleaseCancellationTarget();
                        if (agent is not null)
                        {
                            try { await agent.DisposeViewResourcesAsync(); }
                            catch (Exception error) { cleanupFailures.Add(error); }
                        }
                        if (!windowClosed)
                        {
                            try { await browser.InvokeScript("window.releaseNativeAcks?.()"); }
                            catch (Exception error) { cleanupFailures.Add(error); }
                        }
                        ControllableBrowserFactory.Create = previousFactory;
                        try { window.Close(); }
                        catch (Exception error) { cleanupFailures.Add(error); }
                        if (model is not null)
                        {
                            try { model.Dispose(); }
                            catch (Exception error) { cleanupFailures.Add(error); }
                            try { await model.HistoryProjectionSettled; }
                            catch (Exception error) { cleanupFailures.Add(error); }
                        }
                        browser.JavaScriptMessageReceived -= ObserveError;
                    }
                    if (primaryFailure is not null)
                        throw new AggregateException("Native production recovery and cleanup failed.", [primaryFailure, .. cleanupFailures]);
                    if (cleanupFailures.Count != 0)
                        throw new AggregateException("Native production recovery cleanup failed.", cleanupFailures);
                }, recoverInteractions: interactionRecovery);
                this.output.WriteLine($"NATIVE PRODUCTION reverse={reverse} N={count}: {work}");
                return work;
            }
            var n = await RunAsync(512);
            var twice = await RunAsync(1024);
            Assert.InRange(twice.Commands, 1, n.Commands * 3);
            Assert.InRange(twice.Bytes, 1, n.Bytes * 3);
            Assert.InRange(twice.Frames, 1, n.Frames * 3);
            Assert.InRange(twice.WireBytes, 1, n.WireBytes * 3);
        });
}
