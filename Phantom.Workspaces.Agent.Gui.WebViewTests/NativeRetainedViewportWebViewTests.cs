using System.Text.Json;
using Phantom.Workspaces.Agent.Gui.Controls;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData("gesture")]
    [InlineData("generation")]
    [InlineData("explicit-scroll")]
    [InlineData("selection")]
    [InlineData("owner")]
    [InlineData("replacement-selection")]
    [InlineData("clamp")]
    [InlineData("gesture", true)]
    [InlineData("generation", true)]
    [InlineData("explicit-scroll", true)]
    [InlineData("selection", true)]
    [InlineData("owner", true)]
    [InlineData("replacement-selection", true)]
    [InlineData("clamp", true)]
    [Trait("Category", "WebView")]
    public Task RetainedTrim_PendingScrollOwnershipRetiresWithItsReader(string retirement, bool boundedRetirement = false)
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, _) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                const string generation = "reader-ownership-retirement";
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.BeginGeneration(generation));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("chat-history-container", "append", """
                    <div style="height:1000px;overflow-anchor:none"></div>
                    <div id="retiring-reader-trim" style="height:160px;overflow-anchor:none"></div>
                    <div class="chat-message" id="retiring-reader">retiring native reader</div>
                    <div class="chat-message" id="replacement-reader">replacement native reader</div>
                    <div id="retiring-reader-tail" style="height:2000px;overflow-anchor:none"></div>
                    """, generation));
                await WaitForNativeHistoryConditionAsync(web, "document.getElementById('retiring-reader') !== null");
                if (boundedRetirement)
                {
                    web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("retiring-reader-trim", "append",
                        string.Concat(Enumerable.Repeat("<span style=\"display:none\">retiring descendant</span>", 160)), generation));
                    await web.EndBatchAsync();
                }
                await EvalAsync(web, """
                    window.retiringReader = document.getElementById('retiring-reader');
                    window.dispatchEvent(new Event('mousedown'));
                    window.scrollTo(0, retiringReader.offsetTop - 100);
                    getSelection().selectAllChildren(retiringReader);
                    window.originalNativeAnchoring = getComputedStyle(document.documentElement).overflowAnchor;
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                var action = retirement switch
                {
                    "gesture" => "window.dispatchEvent(new Event('touchstart'));",
                    "generation" => $"window.hostBridge.receiveMessage({JsonSerializer.Serialize(ChatOutputBrowserCommands.BeginGeneration("replacement-reader-generation"))});",
                    "explicit-scroll" => $"window.hostBridge.receiveMessage({JsonSerializer.Serialize(ChatOutputBrowserCommands.Scroll())});",
                    "selection" => "getSelection().removeAllRanges();",
                    "owner" => "retiringReader.remove();",
                    "replacement-selection" => "getSelection().selectAllChildren(document.getElementById('replacement-reader'));" +
                        $"window.hostBridge.receiveMessage({JsonSerializer.Serialize(ChatOutputBrowserCommands.Update("retiring-reader-tail", "append", "<div>reader replacement</div>", generation))});",
                    "clamp" => """
                        window.beforeClamp = scrollY;
                        document.getElementById('retiring-reader-tail').style.height = '0px';
                        window.clamped = scrollY;
                        queueMicrotask(() => document.getElementById('retiring-reader-tail').style.height = '2000px');
                        """,
                    _ => throw new ArgumentOutOfRangeException(nameof(retirement)),
                };
                var trim = ChatOutputBrowserCommands.Remove("retiring-reader-trim", generation);
                var trimApplied = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                web.JavaScriptMessageReceived += (_, message) =>
                {
                    const string prefix = "reader-trim-complete:";
                    if (message.StartsWith(prefix, StringComparison.Ordinal))
                        trimApplied.TrySetResult(message[prefix.Length..]);
                };
                await EvalAsync(web, $$"""
                    window.pendingReaderTop = retiringReader.getBoundingClientRect().top;
                    const trimApplied = window.hostBridge.receiveMessage({{JsonSerializer.Serialize(trim)}});
                    window.pendingNativeAnchoring = getComputedStyle(document.documentElement).overflowAnchor;
                    {{action}}
                    trimApplied.then(
                      () => chrome.webview.postMessage('reader-trim-complete:applied'),
                      error => chrome.webview.postMessage('reader-trim-complete:' + String(error)));
                    'x'
                    """);
                Assert.Equal(boundedRetirement && retirement == "generation"
                    ? "Error: The retiring generation changed." : "applied",
                    await trimApplied.Task.WaitAsync(TestContext.Current.CancellationToken));
                await WaitForFrameSyncAsync(web);
                var actual = await EvalAsync(web, """
                    JSON.stringify({pending:pendingNativeAnchoring,
                      original:originalNativeAnchoring,final:getComputedStyle(document.documentElement).overflowAnchor,
                      top:retiringReader.getBoundingClientRect().top,expectedTop:pendingReaderTop,
                      beforeClamp:window.beforeClamp,clamped:window.clamped,
                      remainingGuards:Array.from(document.head.querySelectorAll('style')).filter(
                        style => style.textContent === ':root { overflow-anchor: none !important; }').length})
                    """);
                this.output.WriteLine($"Reader ownership retirement={retirement}; bounded={boundedRetirement}: {actual}");
                using var state = JsonDocument.Parse(JsonSerializer.Deserialize<string>(actual)!);
                Assert.Equal("none", state.RootElement.GetProperty("pending").GetString());
                Assert.Equal(state.RootElement.GetProperty("original").GetString(), state.RootElement.GetProperty("final").GetString());
                Assert.Equal(0, state.RootElement.GetProperty("remainingGuards").GetInt32());
                if (retirement == "clamp")
                {
                    Assert.True(state.RootElement.GetProperty("clamped").GetDouble() <
                        state.RootElement.GetProperty("beforeClamp").GetDouble(), actual);
                    Assert.True(Math.Abs(state.RootElement.GetProperty("top").GetDouble() -
                        state.RootElement.GetProperty("expectedTop").GetDouble()) < 1, actual);
                }
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "WebView")]
    public Task RetainedTrim_HeightNeutralInternalNormalizationPreservesPartiallyVisibleSelectedOwner(bool continueScrolling)
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, _) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                const string generation = "internal-reader-normalization";
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.BeginGeneration(generation));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("chat-history-container", "append", """
                    <div style="height:800px;overflow-anchor:none"></div>
                    <div id="internal-reader-trim" style="height:160px;overflow-anchor:none"></div>
                    <div class="chat-message" id="internal-reader" tabindex="0">
                      <div id="internal-reader-above" style="height:400px;overflow-anchor:none"></div>
                      <div id="internal-reader-visible" style="height:48px">selected native reading</div>
                      <div id="internal-reader-below" style="height:600px;overflow-anchor:none"></div>
                    </div>
                    <div style="height:1800px;overflow-anchor:none"></div>
                    """, generation));
                await WaitForNativeHistoryConditionAsync(web, "document.getElementById('internal-reader') !== null");
                await EvalAsync(web, """
                    window.internalReader = document.getElementById('internal-reader');
                    window.internalVisible = document.getElementById('internal-reader-visible');
                    window.dispatchEvent(new Event('mousedown'));
                    window.scrollTo(0, internalVisible.getBoundingClientRect().top + scrollY - 20);
                    internalReader.focus({preventScroll:true});
                    getSelection().selectAllChildren(internalReader);
                    window.internalPresentation = () => ({
                      top:internalReader.getBoundingClientRect().top,
                      documentTop:internalReader.getBoundingClientRect().top + scrollY,
                      visibleTop:internalVisible.getBoundingClientRect().top,
                      scroll:scrollY,height:document.scrollingElement.scrollHeight,
                      nativeAnchoring:getComputedStyle(document.documentElement).overflowAnchor
                    });
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                await EvalAsync(web, """
                    window.internalBefore = internalPresentation();
                    window.internalNormalizer = new MutationObserver(() => {
                      internalNormalizer.disconnect();
                      window.internalBeforeNormalization = internalPresentation();
                      document.getElementById('internal-reader-above').style.height = '436px';
                      document.getElementById('internal-reader-below').style.height = '564px';
                      window.internalNormalized = internalPresentation();
                    });
                    internalNormalizer.observe(document.getElementById('chat-history-container'), {childList:true});
                    'x'
                    """);
                var trim = ChatOutputBrowserCommands.Remove("internal-reader-trim", generation);
                await EvalAsync(web, $$"""
                    if ({{JsonSerializer.Serialize(continueScrolling)}})
                      requestAnimationFrame(() => {
                        window.scrollBy(0,-20);
                        window.dispatchEvent(new Event('scroll'));
                        window.scrollBy(0,-20);
                        internalReader.setAttribute('data-native-movement', 'complete');
                      });
                    window.hostBridge.receiveMessage({{JsonSerializer.Serialize(trim)}});
                    window.internalAnchored = internalPresentation();
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                var actual = await EvalAsync(web, """
                    JSON.stringify({before:internalBefore,anchored:internalAnchored,
                      beforeNormalization:internalBeforeNormalization,normalized:internalNormalized,
                      final:internalPresentation(),
                      same:internalReader === document.getElementById('internal-reader'),
                      focus:document.activeElement === internalReader,
                      selection:getSelection().toString().trim() === 'selected native reading'})
                    """);
                this.output.WriteLine($"Height-neutral selected-owner normalization: {actual}");
                using var state = JsonDocument.Parse(JsonSerializer.Deserialize<string>(actual)!);
                var root = state.RootElement;
                var before = root.GetProperty("before");
                var normalized = root.GetProperty("normalized");
                var beforeNormalization = root.GetProperty("beforeNormalization");
                Assert.True(before.GetProperty("top").GetDouble() < 0, actual);
                Assert.True(Math.Abs(normalized.GetProperty("documentTop").GetDouble() -
                    beforeNormalization.GetProperty("documentTop").GetDouble()) < 1, actual);
                Assert.Equal(beforeNormalization.GetProperty("height").GetDouble(), normalized.GetProperty("height").GetDouble());
                Assert.Equal("none", normalized.GetProperty("nativeAnchoring").GetString());
                Assert.Equal(before.GetProperty("nativeAnchoring").GetString(),
                    root.GetProperty("final").GetProperty("nativeAnchoring").GetString());
                Assert.True(Math.Abs(root.GetProperty("final").GetProperty("top").GetDouble() -
                    (before.GetProperty("top").GetDouble() + (continueScrolling ? 40 : 0))) < 1, actual);
                Assert.True(root.GetProperty("same").GetBoolean());
                Assert.True(root.GetProperty("focus").GetBoolean());
                Assert.True(root.GetProperty("selection").GetBoolean());
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("mousedown", false)]
    [InlineData("touchstart", false)]
    [InlineData("mousedown", true)]
    [InlineData("touchstart", true)]
    [Trait("Category", "WebView")]
    public Task RetainedTrim_PendingFramePreservesOngoingNativeScrollWithoutAnotherGestureStart(
        string gestureStart, bool normalize)
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, _) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                const string generation = "pending-reader-scroll";
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.BeginGeneration(generation));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("chat-history-container", "append", """
                    <div style="height:800px;overflow-anchor:none"></div>
                    <div id="pending-reader-trim" style="height:160px;overflow-anchor:none"></div>
                    <div id="pending-reader-normalizer" style="height:36px"></div>
                    <div class="chat-message" id="pending-reader" tabindex="0" style="height:32px">ongoing native reading</div>
                    <div style="height:1800px;overflow-anchor:none"></div>
                    """, generation));
                await WaitForNativeHistoryConditionAsync(web, "document.getElementById('pending-reader') !== null");
                await EvalAsync(web, $$"""
                    window.pendingReader = document.getElementById('pending-reader');
                    window.pendingStarts = 0;
                    window.addEventListener({{JsonSerializer.Serialize(gestureStart)}}, () => pendingStarts++, true);
                    window.dispatchEvent(new Event({{JsonSerializer.Serialize(gestureStart)}}));
                    window.scrollTo(0, pendingReader.offsetTop - 100);
                    pendingReader.focus({preventScroll:true});
                    getSelection().selectAllChildren(pendingReader);
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                if (normalize)
                    await EvalAsync(web, """
                        window.pendingNormalizer = new MutationObserver(() => {
                          document.getElementById('pending-reader-normalizer').style.height = '72px';
                        });
                        pendingNormalizer.observe(document.getElementById('chat-history-container'),
                          {childList:true});
                        'x'
                        """);
                var trim = ChatOutputBrowserCommands.Remove("pending-reader-trim", generation);
                await EvalAsync(web, $$"""
                    window.pendingBefore = {top:pendingReader.getBoundingClientRect().top,scroll:scrollY};
                    window.pendingMovementDone = false;
                    // This real frame precedes the restoration frame scheduled by the host trim.
                    requestAnimationFrame(() => {
                      window.pendingSettled = {top:pendingReader.getBoundingClientRect().top,scroll:scrollY};
                      window.scrollBy(0,-20);
                      window.dispatchEvent(new Event('scroll'));
                      window.scrollBy(0,-20);
                      document.body.setAttribute('data-pending-reader-frame', 'moved');
                      window.pendingUser = {top:pendingReader.getBoundingClientRect().top,scroll:scrollY};
                      window.pendingMovementDone = true;
                    });
                    window.hostBridge.receiveMessage({{JsonSerializer.Serialize(trim)}});
                    const anchoredTop = pendingReader.getBoundingClientRect().top;
                    window.pendingAnchored = {top:anchoredTop,scroll:scrollY};
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                var actual = await EvalAsync(web, """
                    JSON.stringify({before:pendingBefore,anchored:pendingAnchored,settled:pendingSettled,user:pendingUser,
                      final:{top:pendingReader.getBoundingClientRect().top,scroll:scrollY},starts:pendingStarts,
                      moved:pendingMovementDone,
                      same:pendingReader === document.getElementById('pending-reader'),
                      focus:document.activeElement === pendingReader,
                      selection:getSelection().toString() === 'ongoing native reading'})
                    """);
                this.output.WriteLine($"Pending native {gestureStart}: {actual}");
                using var state = JsonDocument.Parse(JsonSerializer.Deserialize<string>(actual)!);
                var root = state.RootElement;
                Assert.True(root.GetProperty("moved").GetBoolean(), actual);
                Assert.True(Math.Abs(root.GetProperty("anchored").GetProperty("top").GetDouble() -
                    root.GetProperty("before").GetProperty("top").GetDouble()) < 1, actual);
                Assert.True(Math.Abs(root.GetProperty("anchored").GetProperty("scroll").GetDouble() -
                    (root.GetProperty("before").GetProperty("scroll").GetDouble() - 160)) < 1, actual);
                Assert.True(Math.Abs(root.GetProperty("user").GetProperty("scroll").GetDouble() -
                    (root.GetProperty("settled").GetProperty("scroll").GetDouble() - 40)) < 1, actual);
                Assert.True(Math.Abs(root.GetProperty("final").GetProperty("scroll").GetDouble() -
                    (root.GetProperty("user").GetProperty("scroll").GetDouble() +
                      root.GetProperty("settled").GetProperty("top").GetDouble() -
                      root.GetProperty("before").GetProperty("top").GetDouble())) < 1, actual);
                Assert.True(Math.Abs(root.GetProperty("final").GetProperty("top").GetDouble() -
                    (root.GetProperty("before").GetProperty("top").GetDouble() + 40)) < 1, actual);
                Assert.Equal(1, root.GetProperty("starts").GetInt32());
                Assert.True(root.GetProperty("same").GetBoolean());
                Assert.True(root.GetProperty("focus").GetBoolean());
                Assert.True(root.GetProperty("selection").GetBoolean());
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait("Category", "WebView")]
    public Task RetainedMove_FollowedByEarlierHistoryTrim_PreservesSelectedNativeAnchor(bool move, bool atBottom)
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, scrollStates) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                const string generation = "viewport-trim";
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.BeginGeneration(generation));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("chat-history-container", "append", """
                    <div style="height:1000px;overflow-anchor:none"></div>
                    <div id="viewport-trim" style="height:160px;overflow-anchor:none"></div>
                    <div id="viewport-normalize" style="height:36px"></div>
                    <div id="viewport-metadata" style="height:0"></div>
                    <div class="chat-message" id="viewport-anchor" tabindex="0" style="height:32px">retained selected history</div>
                    <div id="viewport-tail" style="height:1800px;overflow-anchor:none"></div>
                    <div id="viewport-destination" data-chat-occurrence="destination"
                      data-chat-generation="viewport-trim"></div>
                    <div id="viewport-source" data-chat-occurrence="source"
                      data-chat-generation="viewport-trim"><div id="viewport-moved" data-chat-occurrence="moved"
                      data-chat-generation="viewport-trim">retained tool</div></div>
                    """, generation));
                await WaitForNativeHistoryConditionAsync(web, "document.getElementById('viewport-moved') !== null");
                await EvalAsync(web, $$"""
                    window.viewportAnchor = document.getElementById('viewport-anchor');
                    if ({{JsonSerializer.Serialize(atBottom)}})
                      document.getElementById('viewport-tail').style.height = '0px';
                    else
                      window.dispatchEvent(new WheelEvent('wheel', {deltaY:-100}));
                    window.scrollTo(0, {{(atBottom ? "document.body.scrollHeight" : "viewportAnchor.offsetTop - 100")}});
                    viewportAnchor.focus({preventScroll:true});
                    getSelection().selectAllChildren(viewportAnchor);
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                if (!atBottom) Assert.Contains(false, scrollStates);
                await EvalAsync(web, """
                    window.viewportTop = viewportAnchor.getBoundingClientRect().top;
                    window.viewportScroll = scrollY;
                    window.viewportWrites = [];
                    const viewportScrollTo = window.scrollTo;
                    window.scrollTo = function(...args) {
                      viewportWrites.push({args, stack:new Error().stack});
                      return viewportScrollTo.apply(this,args);
                    };
                    'x'
                    """);
                var commands = new List<string>();
                if (move)
                    commands.Add(ChatOutputBrowserCommands.MoveContent(
                        new("viewport-moved", "moved", "viewport-destination", "destination"), generation));
                commands.Add(ChatOutputBrowserCommands.Remove("viewport-trim", generation));
                if (atBottom)
                    commands.Add(ChatOutputBrowserCommands.Update("viewport-tail", "append",
                        "<div style='height:1800px'></div>", generation));
                foreach (var height in new[] { "1.2", "2.4", "3.6", "4.8", "6", "7.2", "8.4", "9.6" })
                    commands.Add(ChatOutputBrowserCommands.Update("viewport-metadata", "replace",
                        $"<div id='viewport-metadata' style='height:{height}px'></div>", generation));
                await EvalAsync(web, $$"""
                    {{JsonSerializer.Serialize(commands)}}.forEach(command => window.hostBridge.receiveMessage(command));
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                var actual = await EvalAsync(web, """
                    JSON.stringify({top:viewportAnchor.getBoundingClientRect().top, expected:viewportTop,
                      scroll:scrollY, expectedScroll:viewportScroll - 160 + 9.6,
                      same:viewportAnchor === document.getElementById('viewport-anchor'),
                      focus:document.activeElement === viewportAnchor,
                      selection:getSelection().toString() === 'retained selected history',
                      writers:viewportWrites})
                    """);
                using var state = JsonDocument.Parse(JsonSerializer.Deserialize<string>(actual)!);
                this.output.WriteLine($"Original move={move}, atBottom={atBottom}; native anchor={state.RootElement}");
                Assert.True(Math.Abs(state.RootElement.GetProperty("top").GetDouble() -
                    state.RootElement.GetProperty("expected").GetDouble()) < 1, actual);
                Assert.True(Math.Abs(state.RootElement.GetProperty("scroll").GetDouble() -
                    state.RootElement.GetProperty("expectedScroll").GetDouble()) < 1, actual);
                Assert.True(state.RootElement.GetProperty("same").GetBoolean());
                Assert.True(state.RootElement.GetProperty("focus").GetBoolean());
                Assert.True(state.RootElement.GetProperty("selection").GetBoolean());
                await EvalAsync(web, """
                    window.viewportNormalizer = new MutationObserver(() => {
                      const status = document.getElementById('viewport-normalize');
                      const height = status.getAttribute('data-native-height') || '36px';
                      if (status.style.height !== height) status.style.height = height;
                    });
                    viewportNormalizer.observe(document.getElementById('chat-history-container'),
                      {childList:true,subtree:true});
                    'x'
                    """);
                var normalized = new[]
                {
                    ChatOutputBrowserCommands.MoveContent(
                        new("viewport-moved", "moved", "viewport-source", "source"), generation),
                    ChatOutputBrowserCommands.Update("viewport-normalize", "replace",
                        "<div id='viewport-normalize' style='height:0px'></div>", generation),
                };
                await EvalAsync(web, $$"""
                    {{JsonSerializer.Serialize(normalized)}}.forEach(command => window.hostBridge.receiveMessage(command));
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                this.output.WriteLine("Settled observer normalization " + await EvalAsync(web, """
                    JSON.stringify({top:viewportAnchor.getBoundingClientRect().top,expected:viewportTop,
                      scroll:scrollY,expectedScroll:viewportScroll - 160 + 9.6})
                    """));
                Assert.Equal("true", JsonSerializer.Deserialize<string>(await EvalAsync(web,
                    "(Math.abs(viewportAnchor.getBoundingClientRect().top - viewportTop) < 1).toString()")));
                var observerOnly = new[]
                {
                    ChatOutputBrowserCommands.MoveContent(
                        new("viewport-moved", "moved", "viewport-destination", "destination"), generation),
                    ChatOutputBrowserCommands.Update("viewport-normalize", "replace",
                        "<div id='viewport-normalize' style='height:36px' data-native-height='72px'></div>", generation),
                };
                await EvalAsync(web, $$"""
                    {{JsonSerializer.Serialize(observerOnly)}}.forEach(command => window.hostBridge.receiveMessage(command));
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                Assert.Equal("true", JsonSerializer.Deserialize<string>(await EvalAsync(web, """
                    (document.getElementById('viewport-normalize').style.height === '72px' &&
                      Math.abs(viewportAnchor.getBoundingClientRect().top - viewportTop) < 1).toString()
                    """)));
                var staleMove = ChatOutputBrowserCommands.MoveContent(
                    new("viewport-moved", "moved", "viewport-destination", "destination"), "retired");
                Assert.Equal("true", JsonSerializer.Deserialize<string>(await EvalAsync(web, $$"""
                    (() => {
                      window.scrollBy(0,-40);
                      const userPosition = scrollY;
                      window.hostBridge.receiveMessage({{JsonSerializer.Serialize(staleMove)}});
                      return (scrollY === userPosition).toString();
                    })()
                    """)));
                await WaitForFrameSyncAsync(web);
                await EvalAsync(web, "window.viewportNewTop = viewportAnchor.getBoundingClientRect().top; 'x'");
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("viewport-metadata", "replace",
                    "<div id='viewport-metadata' style='height:11.2px'></div>", generation));
                await WaitForFrameSyncAsync(web);
                Assert.Equal("true", JsonSerializer.Deserialize<string>(await EvalAsync(web,
                    "(Math.abs(viewportAnchor.getBoundingClientRect().top - viewportNewTop) < 1).toString()")));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Scroll());
                await WaitForFrameSyncAsync(web);
                Assert.Equal("true", JsonSerializer.Deserialize<string>(await EvalAsync(web,
                    "(Math.abs(scrollY - (document.scrollingElement.scrollHeight - innerHeight)) < 1).toString()")));
                await EvalAsync(web, "getSelection().removeAllRanges(); 'x'");
                var growth = ChatOutputBrowserCommands.Update("viewport-tail", "append",
                    "<div style='height:1000px'></div>", generation);
                await EvalAsync(web, $$"""
                    window.hostBridge.receiveMessage({{JsonSerializer.Serialize(growth)}});
                    window.dispatchEvent(new Event('scroll'));
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                Assert.Equal("true", JsonSerializer.Deserialize<string>(await EvalAsync(web,
                    "(Math.abs(scrollY - (document.scrollingElement.scrollHeight - innerHeight)) < 1).toString()")));
                await EvalAsync(web, """
                    viewportAnchor.focus({preventScroll:true});
                    getSelection().selectAllChildren(viewportAnchor);
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                var pending = ChatOutputBrowserCommands.Update("viewport-metadata", "replace",
                    "<div id='viewport-metadata' style='height:20.8px'></div>", generation);
                var replacement = ChatOutputBrowserCommands.BeginGeneration("replacement-viewport");
                await EvalAsync(web, $$"""
                    window.hostBridge.receiveMessage({{JsonSerializer.Serialize(pending)}});
                    window.hostBridge.receiveMessage({{JsonSerializer.Serialize(replacement)}});
                    window.scrollBy(0,-40);
                    window.generationScroll = scrollY;
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                Assert.Equal("true", JsonSerializer.Deserialize<string>(await EvalAsync(web,
                    "(Math.abs(scrollY - generationScroll) < 1).toString()")));
            }
            finally { window.Close(); }
        });
}
