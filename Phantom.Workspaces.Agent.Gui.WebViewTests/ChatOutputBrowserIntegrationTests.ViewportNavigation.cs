using System.Collections.Specialized;
using System.Text.Json;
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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualHistory_ImportedOwnerlessMaterializationHasOnePhysicalPublisher(bool reset)
        => this.fixture.InvokeAsync(async () =>
        {
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = Guid.NewGuid().ToString("N"),
                ConfiguredStore = new InMemoryAgentPersistenceStore(),
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"imported-materialization","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            });
            await chat.HistoryPopulated;
            chat.CompleteRunningItem(chat.CreateRunningItem(Enumerable.Range(0, 64).Select(index =>
                new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"ordinary-{index}")] }).ToArray()));
            var running = chat.CreateRunningItem([new() { Role = ChatRole.Assistant, Contents = [] }]);
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(control));
                await model.DisplayHistoryHydrated;
                await model.DrainHistoryAsync();
                var imported = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
                Assert.False(imported.HasDomElement);
                chat.CompleteRunningItem(running);
                await model.DrainHistoryAsync();
                AgentChatHistoryItem Item(params AIContent[] contents) => new()
                {
                    Role = ChatRole.Assistant, AssistantRunId = imported.Model.Source.AssistantRunId, Contents = contents,
                };
                chat.History.Insert(64, Item(new FunctionCallContent("first", "read"),
                    new FunctionResultContent("first", "first complete")));
                chat.History.Add(Item(new FunctionCallContent("last", "write"),
                    new FunctionResultContent("last", "last complete")));
                await model.DrainHistoryAsync();
                Assert.Equal(65, imported.Model.SourceIndex);
                var first = model.HistorySlots.Single(slot => slot.Model.Source.Contents.OfType<FunctionCallContent>()
                    .Any(call => call.CallId == "first"));
                var last = model.HistorySlots.Single(slot => slot.Model.Source.Contents.OfType<FunctionCallContent>()
                    .Any(call => call.CallId == "last"));
                await browser.EndBatchAsync();
                await browser.InvokeScript($$"""
                    window.materializationFirst = document.getElementById('{{first.Group!.GroupId}}').querySelector('.chat-tool-call');
                    window.materializationLast = document.getElementById('{{last.Group!.GroupId}}').querySelectorAll('.chat-tool-call')[1];
                    window.materializationResult = document.getElementById('{{first.Group!.GroupId}}').querySelector('.chat-tool-result');
                    Object.defineProperty(navigator, 'clipboard', {configurable:true, value:{
                      writeText: text => { window.materializationCopy = text; return Promise.resolve(); }
                    } });
                    for (const body of [materializationFirst, materializationResult])
                      for (let item = body; item; item = item.parentElement?.closest('details')) item.open = true;
                    true
                    """);
                await WaitForNativeHistoryConditionAsync(browser,
                    "ChatDomStream.read(materializationResult, 'data-details-target')?.includes('first complete')");
                await browser.EndBatchAsync();
                await WaitForFrameSyncAsync(browser);
                await browser.InvokeScript("""
                    window.materializationPayload = ChatDomStream.read(materializationResult, 'data-details-target');
                    window.dispatchEvent(new WheelEvent('wheel', {deltaY:-100}));
                    materializationFirst.scrollIntoView({block:'center'});
                    window.materializationFocus = materializationFirst.querySelector('summary');
                    materializationFocus.focus({preventScroll:true});
                    window.materializationText = document.createTreeWalker(materializationFocus, NodeFilter.SHOW_TEXT).nextNode();
                    getSelection().setBaseAndExtent(materializationText, 3, materializationText, 1);
                    true
                    """);
                await WaitForFrameSyncAsync(browser);
                await browser.InvokeScript("window.materializationTop = materializationFirst.getBoundingClientRect().top; true");
                var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Readback(object? sender, string body)
                {
                    using var document = JsonDocument.Parse(body);
                    if (document.RootElement.TryGetProperty("type", out var type) &&
                        type.GetString() == "importedMaterializationApplied") applied.TrySetResult();
                }
                browser.JavaScriptMessageReceived += Readback;
                try
                {
                    browser.EnableRenderCompletionGating = true;
                    await browser.InvokeScript($$"""
                        window.materializationPost = chrome.webview.postMessage.bind(chrome.webview);
                        window.holdMaterialization = true;
                        chrome.webview.postMessage = message => {
                          const receipt = typeof message === 'string' ? JSON.parse(message) : message;
                          const root = document.getElementById('{{imported.Model.ElementId}}');
                          const first = document.getElementById('{{first.Model.ElementId}}');
                          if (holdMaterialization && receipt.type === 'renderComplete' &&
                              root?.dataset.historyIndex === '65' &&
                              Number(first.dataset.historyGroupEnd) - Number(first.dataset.historyGroupStart) === 1) {
                            holdMaterialization = false;
                            window.materializationReceipt = message;
                            materializationPost(JSON.stringify({type:'importedMaterializationApplied'}));
                            return;
                          }
                          materializationPost(message);
                        };
                        true
                        """);
                    Replace(Item(new FunctionCallContent("middle", "read"),
                        new FunctionResultContent("middle", "middle complete")));
                    var pending = model.DrainHistoryAsync();
                    try { await applied.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
                    catch (TimeoutException error)
                    {
                        var roots = await browser.InvokeScript("""
                            JSON.stringify([...document.querySelectorAll('#chat-history-container .chat-tool-call')]
                              .map(call => call.closest('.chat-message')?.id))
                            """);
                        throw new TimeoutException($"Imported materialization receipt did not arrive: " +
                            $"index={imported.Model.SourceIndex}, desired={imported.HasDomElement}, " +
                            $"inserted={imported.Model.IsInserted}, drain={pending.Status}, roots={roots}", error);
                    }
                    Assert.True(imported.HasDomElement);
                    Assert.False(imported.Model.IsInserted);
                    Assert.False(pending.IsCompleted);
                    await AssertNativeAsync(true, copy: false);
                    await browser.InvokeScript("materializationPost(materializationReceipt); window.materializationReceipt = undefined; true");
                    await pending;
                }
                finally { browser.JavaScriptMessageReceived -= Readback; }
                Assert.True(imported.Model.IsInserted);
                Assert.Contains(imported, model.HistorySlots);
                Assert.Null(imported.Group);
                await AssertNativeAsync(true);
                Replace(Item(new FunctionResultContent("missing", "standalone")));
                await model.DrainHistoryAsync();
                await AssertNativeAsync(true, call: false);
                Replace(Item(new FunctionResultContent("first", "first supplementary")));
                await model.DrainHistoryAsync();
                Assert.False(imported.HasDomElement);
                Assert.False(imported.Model.IsInserted);
                await AssertNativeAsync(false);
                model.Refresh();
                await model.DrainHistoryAsync();
                chat.History.Insert(0, new() { Role = ChatRole.User, Contents = [new TextContent("prepended ordinary")] });
                await model.DrainHistoryAsync();
                await AssertNativeAsync(false);
                Replace(Item(new FunctionCallContent("middle", "read"),
                    new FunctionResultContent("middle", "middle complete")));
                await model.DrainHistoryAsync();
                await AssertNativeAsync(true);
                await browser.InvokeScript($$"""
                    (() => {
                      getSelection().removeAllRanges();
                      const input = document.querySelector('[data-history-jump]');
                      input.value = '{{imported.Model.SourceIndex + 1}}';
                      input.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter', bubbles:true}));
                      return true;
                    })()
                    """);
                await WaitForNativeHistoryConditionAsync(browser, $$"""
                    (() => {
                      const root = document.getElementById('{{imported.Model.ElementId}}');
                      const rect = root.getBoundingClientRect();
                      return rect.bottom > 0 && rect.top < innerHeight && root.contains(document.activeElement);
                    })()
                    """);
                await model.DrainHistoryAsync();
                await browser.InvokeScript($$"""
                    window.materializationMiddle = document.getElementById('{{imported.Model.ElementId}}');
                    window.materializationMiddleResult = materializationMiddle.querySelector('.chat-tool-result');
                    for (const body of materializationMiddle.querySelectorAll('.chat-tool-call,.chat-tool-result'))
                      for (let item = body; item; item = item.parentElement?.closest('details')) item.open = true;
                    true
                    """);
                await WaitForNativeHistoryConditionAsync(browser,
                    "ChatDomStream.read(materializationMiddleResult, 'data-details-target')?.includes('middle complete')");
                await browser.EndBatchAsync();
                await browser.InvokeScript("""
                    window.materializationCopy = undefined;
                    materializationMiddleResult.querySelector('.copy-gutter-btn').click();
                    true
                    """);
                await WaitForNativeHistoryConditionAsync(browser, "window.materializationCopy !== undefined");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    materializationCopy === 'middle complete' &&
                      materializationMiddle === document.getElementById('{{imported.Model.ElementId}}') &&
                      document.getElementById(materializationMiddleResult.id) === materializationMiddleResult
                    """));

                void Replace(AgentChatHistoryItem item)
                {
                    chat.History.Replace(imported.Model.SourceIndex, item);
                    if (reset)
                    {
                        var source = Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource);
                        var receipts = source.CaptureOccurrences();
                        chat.History.ReplaceAll(chat.History.ToArray(), receipts);
                    }
                }
                async Task AssertNativeAsync(bool visible, bool call = true, bool copy = true)
                {
                    var result = await browser.InvokeScript($$"""
                        (() => {
                          const root = document.getElementById('{{imported.Model.ElementId}}');
                          const ids = [...document.querySelectorAll('#chat-history-container [id]')].map(node => node.id);
                          const calls = [...document.querySelectorAll('#chat-history-container .chat-tool-call')];
                          const selection = getSelection();
                          const owner = document.getElementById('{{first.Model.ElementId}}');
                          const checks = {unique:new Set(ids).size === ids.length,
                            owner:!!root === {{JsonSerializer.Serialize(visible)}},
                            calls:calls.length === {{(visible && call ? 3 : 2)}} &&
                              calls[0] === materializationFirst && calls.at(-1) === materializationLast,
                            leaves:materializationFirst.isConnected && materializationLast.isConnected &&
                              document.getElementById(materializationFirst.id) === materializationFirst &&
                              document.getElementById(materializationLast.id) === materializationLast,
                            range:Number(owner.dataset.historyGroupEnd) - Number(owner.dataset.historyGroupStart) === {{(visible ? 1 : 2)}},
                            selection:selection.anchorNode === materializationText && selection.anchorOffset === 3 &&
                              selection.focusNode === materializationText && selection.focusOffset === 1,
                            focus:document.activeElement === materializationFocus,
                            top:Math.abs(materializationFirst.getBoundingClientRect().top - materializationTop) <= 1,
                            payload:ChatDomStream.read(materializationResult, 'data-details-target') === materializationPayload};
                          return Object.values(checks).every(Boolean) ? true : {checks, owner:owner.id,
                            start:owner.dataset.historyGroupStart, end:owner.dataset.historyGroupEnd};
                        })()
                        """);
                    Assert.True(result == "true", result);
                    if (copy)
                    {
                        await browser.InvokeScript("""
                            window.materializationCopy = undefined;
                            materializationResult.querySelector('.copy-gutter-btn').click();
                            true
                            """);
                        await WaitForNativeHistoryConditionAsync(browser, "window.materializationCopy !== undefined");
                        Assert.Equal("true", await browser.InvokeScript("materializationCopy === 'first complete'"));
                    }
                }
            }
            finally
            {
                if (ready.Task.IsCompletedSuccessfully)
                    await browser.InvokeScript("""
                        if (window.materializationReceipt) {
                          materializationPost(materializationReceipt);
                          window.materializationReceipt = undefined;
                        }
                        true
                        """);
                window.Close();
                control.DataContext = null;
                if (model is not null) await model.HistoryProjectionSettled;
            }
        });

    [Fact]
    public Task ActualHistory_ImportedSharedGroupRetainsNativeOwnersAndCompleteViewportRange()
        => this.RunImportedNativeGroupsAsync(grouped: true, surround: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualHistory_ImportedNativeFrameSeparatesSameRunSourceGroups(bool grouped)
        => this.RunImportedNativeGroupsAsync(grouped, surround: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualHistory_OwnerlessImportedRowsRetainCompleteSharedNativeRange(bool foldedResult)
        => this.RunImportedNativeGroupsAsync(grouped: true, surround: false, foldedResult);

    [Fact]
    public Task ActualHistory_ImportedGroupedTransitionsRetireOnlyTheChangedNativeMember()
        => this.RunImportedNativeGroupsAsync(grouped: true, surround: false, retireSecond: true);

    [Theory]
    [InlineData("fold", false)]
    [InlineData("fold", true)]
    [InlineData("remove", false)]
    [InlineData("reset", false)]
    public Task ActualHistory_OffWindowPhysicalRetirementWaitsForAppliedNativeRemoval(string mutation, bool overlap)
        => this.RunImportedNativeGroupsAsync(grouped: true, surround: false,
            offWindowRetirement: mutation, rematerializeBeforeApplied: overlap);

    [Theory]
    [InlineData("different")]
    [InlineData("same")]
    [InlineData("fold")]
    [InlineData("remove")]
    public Task ActualHistory_CoalescedImportedSingletonKeepsFinalNativePayload(string final)
        => this.RunImportedNativeGroupsAsync(false, false, coalescedSingleton: final);

    private Task RunImportedNativeGroupsAsync(bool grouped, bool surround, bool? foldedResult = null,
        bool retireSecond = false, string? offWindowRetirement = null, bool rematerializeBeforeApplied = false,
        string? coalescedSingleton = null)
        => this.fixture.InvokeAsync(async () =>
        {
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = Guid.NewGuid().ToString("N"),
                ConfiguredStore = new InMemoryAgentPersistenceStore(),
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"imported-native-range","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            });
            await chat.HistoryPopulated;
            chat.CompleteRunningItem(chat.CreateRunningItem(Enumerable.Range(0, 64).Select(index =>
                new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"ordinary-{index}")] }).ToArray()));
            var physicalCount = offWindowRetirement is not null ? 240 : grouped ? 2 : 1;
            var readingMember = offWindowRetirement is not null ? physicalCount - 2 : 0;
            var runningItems = Enumerable.Range(0, physicalCount).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant,
                Contents = foldedResult == true && index == 0 ? [new FunctionCallContent("imported-0", "read")] :
                    [new FunctionCallContent($"imported-{index}", "read"),
                        new FunctionResultContent($"imported-{index}", $"complete-{index}")],
            }).ToList();
            if (foldedResult is not null)
                runningItems.Insert(1, new()
                {
                    Role = ChatRole.Assistant,
                    Contents = foldedResult.Value ? [new FunctionResultContent("imported-0", "complete-0")] : [],
                });
            var running = chat.CreateRunningItem(runningItems.ToArray());
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(control));
                await model.DisplayHistoryHydrated;
                await model.DrainHistoryAsync();
                var runningSlots = Assert.Single(model.RunningModels).MessageSlots.ToArray();
                var originals = runningSlots.Where(slot => slot.HasDomElement).ToArray();
                if (foldedResult is not null) Assert.Single(runningSlots, slot => !slot.HasDomElement);
                Assert.Equal(physicalCount, originals.Length);
                var group = originals[0].Group;
                Assert.Equal(grouped, group is not null);
                Assert.All(originals, slot => Assert.Same(group, slot.Group));
                var nativeRoot = group?.GroupId ?? originals[0].Model.ElementId;
                await browser.EndBatchAsync();
                await browser.InvokeScript($$"""
                    window.importedGroup = document.getElementById('{{nativeRoot}}');
                    window.importedCalls = Array.from(importedGroup.querySelectorAll('.chat-tool-call'));
                    window.importedResults = Array.from(importedGroup.querySelectorAll('.chat-tool-result'));
                    true
                    """);
                if (foldedResult is not null || retireSecond)
                    await CaptureImportedReadingAsync();
                chat.CompleteRunningItem(running);
                await model.DrainHistoryAsync();
                if (offWindowRetirement is not null)
                {
                    await model.NavigateHistoryAsync(originals[readingMember].Model.SourceIndex);
                    chat.History.Replace(63, new()
                    {
                        Role = ChatRole.Assistant, AssistantRunId = originals[0].Model.Source.AssistantRunId,
                        Contents = [new FunctionCallContent("external-owner", "read"),
                            new FunctionResultContent("external-owner", "external complete")],
                    });
                    await model.DrainHistoryAsync();
                    await CaptureImportedReadingAsync();
                }
                await AssertGroupAsync();
                if (coalescedSingleton is not null)
                {
                    var changed = originals[0];
                    AgentChatHistoryItem Item(params AIContent[] contents) => new()
                        { Role = ChatRole.Assistant, AssistantRunId = changed.Model.Source.AssistantRunId,
                            Timestamp = changed.Model.Source.Timestamp, Contents = contents };
                    chat.History.Replace(63, Item(new FunctionCallContent("external", "read"),
                        new FunctionResultContent("external", "external payload")));
                    await model.DrainHistoryAsync();
                    Assert.Equal("true", await browser.InvokeScript(
                        $"importedGroup === document.getElementById('{changed.Model.ElementId}')"));
                    var peer = model.HistorySlots.Single(slot => slot.Model.Source.Contents
                        .OfType<FunctionCallContent>().Any(call => call.CallId == "external"));
                    await browser.EndBatchAsync();
                    await browser.InvokeScript($$"""
                        window.coalescedPeer = document.getElementById('{{peer.Model.ElementId}}');
                        coalescedPeer.open = true;
                        window.coalescedFocus = coalescedPeer.querySelector('.chat-tool-call summary');
                        for (let node = coalescedFocus.closest('details'); node; node = node.parentElement?.closest('details'))
                          node.open = true;
                        true
                        """);
                    // Select the disclosed summary, not the placeholder text that disclosure replaces.
                    await WaitForNativeHistoryConditionAsync(browser, """
                        ChatDomStream.read(coalescedPeer.querySelector('.chat-tool-call'), 'data-details-target')
                          ?.includes('"external"')
                        """);
                    await browser.EndBatchAsync();
                    await WaitForFrameSyncAsync(browser);
                    await browser.InvokeScript("""
                        window.dispatchEvent(new WheelEvent('wheel', {deltaY:-100}));
                        coalescedPeer.scrollIntoView({block:'center'});
                        coalescedFocus.focus({preventScroll:true});
                        window.coalescedText = document.createTreeWalker(coalescedFocus, NodeFilter.SHOW_TEXT).nextNode();
                        getSelection().setBaseAndExtent(coalescedText, 3, coalescedText, 1);
                        true
                        """);
                    await WaitForFrameSyncAsync(browser);
                    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var failures = 0;
                    var failedPaths = new List<string>();
                    void Readback(object? sender, string body)
                    {
                        using var document = JsonDocument.Parse(body);
                        if (!document.RootElement.TryGetProperty("type", out var type)) return;
                        if (type.GetString() == "coalescedHeld") held.TrySetResult();
                        if (type.GetString() == "commandFailed")
                        {
                            failures++;
                            failedPaths.Add(document.RootElement.GetProperty("path").GetString()!);
                        }
                    }
                    browser.JavaScriptMessageReceived += Readback;
                    try
                    {
                        browser.EnableRenderCompletionGating = true;
                        await browser.InvokeScript("""
                            window.coalescedTop = coalescedFocus.getBoundingClientRect().top;
                            window.coalescedTrace = [];
                            window.coalescedSample = (phase, commands) => {
                              const selection = getSelection();
                              const ids = [...document.querySelectorAll('#chat-history-container [id]')].map(node => node.id);
                              const top = coalescedFocus.getBoundingClientRect().top;
                              const checks = {
                                peer: document.getElementById(coalescedPeer.id) === coalescedPeer,
                                focus: document.activeElement === coalescedFocus,
                                anchor: selection.anchorNode === coalescedText && selection.anchorOffset === 3,
                                extent: selection.focusNode === coalescedText && selection.focusOffset === 1,
                                position: Math.abs(top - coalescedTop) <= 1,
                                ids: new Set(ids).size === ids.length
                              };
                              const sample = {phase, checks, top, expectedTop:coalescedTop, scrollY,
                                active:document.activeElement?.id, anchor:selection.anchorOffset,
                                extent:selection.focusOffset, commands};
                              if (coalescedTrace.length < 64) coalescedTrace.push(sample);
                              return sample;
                            };
                            coalescedSample('baseline');
                            const receive = hostBridge.receiveMessages;
                            hostBridge.receiveMessages = async function(messages) {
                              const commands = messages.map(payload => {
                                const {type, path, location, operation, automatic} = JSON.parse(payload);
                                return [type, path, location, operation?.[0], automatic];
                              });
                              coalescedSample('before batch', commands);
                              const result = await receive.call(this, messages);
                              coalescedSample('after batch');
                              return result;
                            };
                            window.coalescedPost = chrome.webview.postMessage.bind(chrome.webview);
                            window.coalescedCount = Number(document.getElementById('history-navigation-state').dataset.historyCount);
                            window.holdCoalesced = true;
                            chrome.webview.postMessage = message => {
                              const receipt = typeof message === 'string' ? JSON.parse(message) : message;
                              if (holdCoalesced && receipt.type === 'renderComplete' &&
                                  Number(document.getElementById('history-navigation-state').dataset.historyCount) === coalescedCount + 1) {
                                holdCoalesced = false;
                                window.coalescedReceipt = message;
                                coalescedSample('held applied receipt');
                                coalescedPost(JSON.stringify({type:'coalescedHeld'}));
                                return;
                              }
                              coalescedPost(message);
                            };
                            true
                            """);
                        Assert.Equal("true", await browser.InvokeScript("""
                            Object.values(coalescedSample('ready to publish').checks).every(Boolean) || coalescedTrace
                            """));
                        chat.History.Add(new() { Role = ChatRole.User, Contents = [new TextContent("held publication")] });
                        var pending = model.DrainHistoryAsync();
                        await held.Task.WaitAsync(TimeSpan.FromSeconds(30));
                        Assert.False(pending.IsCompleted);
                        Assert.Equal("true", await browser.InvokeScript(
                            $"importedGroup === document.getElementById('{changed.Model.ElementId}')"));
                        var folded = Item(new FunctionResultContent("external", "folded payload"));
                        var call = coalescedSingleton == "same" ? "imported-0" : "replacement";
                        using (AgentChatProjectionBatch.Begin())
                        {
                            chat.History.Replace(changed.Model.SourceIndex, folded);
                            chat.History.Replace(changed.Model.SourceIndex, Item(new FunctionCallContent(call, "write"),
                                new FunctionResultContent(call, "new payload")));
                            if (coalescedSingleton == "fold") chat.History.Replace(changed.Model.SourceIndex, folded);
                            if (coalescedSingleton == "remove") chat.History.RemoveAt(changed.Model.SourceIndex);
                        }
                        await browser.InvokeScript("coalescedPost(coalescedReceipt); window.coalescedReceipt = undefined; true");
                        await pending;
                        await model.DrainHistoryAsync();
                        await browser.EndBatchAsync();
                        await browser.InvokeScript("coalescedSample('drained coalesced publication'); true");
                        var visible = coalescedSingleton is "same" or "different";
                        Assert.True(failures == 0, string.Join(", ", failedPaths));
                        Assert.Equal(visible, changed.Model.IsInserted);
                        Assert.Equal(visible, changed.HasDomElement);
                        if (visible)
                        {
                            Assert.Equal(call, Assert.Single(changed.Model.Source.Contents.OfType<FunctionCallContent>()).CallId);
                            var owner = await browser.InvokeScript($$"""
                                (() => {
                                  const root = document.getElementById('{{changed.Model.ElementId}}');
                                  const summary = root?.querySelector('.chat-tool-call summary');
                                  const checks = {connected:importedGroup.isConnected, same:root === importedGroup,
                                    summary:!!summary, write:!!summary?.textContent.includes('write')};
                                  return Object.values(checks).every(Boolean) ? true : checks;
                                })()
                                """);
                            Assert.True(owner == "true", owner);
                            await browser.InvokeScript("""
                                window.coalescedResult = importedGroup.querySelector('.chat-tool-result');
                                for (const body of importedGroup.querySelectorAll('details')) body.open = true;
                                Object.defineProperty(navigator, 'clipboard', {configurable:true, value:{
                                  writeText: text => { window.coalescedCopy = text; return Promise.resolve(); }
                                }});
                                true
                                """);
                            await WaitForNativeHistoryConditionAsync(browser,
                                "ChatDomStream.read(coalescedResult, 'data-details-target')?.includes('new payload')");
                            await browser.EndBatchAsync();
                            await browser.InvokeScript("coalescedResult.querySelector('.copy-gutter-btn').click(); true");
                            await WaitForNativeHistoryConditionAsync(browser, "window.coalescedCopy !== undefined");
                            Assert.Equal("true", await browser.InvokeScript($$"""
                                importedGroup === document.getElementById('{{changed.Model.ElementId}}') &&
                                  coalescedCopy === 'new payload'
                                """));
                        }
                        else
                            Assert.Equal("true", await browser.InvokeScript("!importedGroup.isConnected"));
                        await WaitForFrameSyncAsync(browser);
                        Assert.Equal("true", await browser.InvokeScript("""
                            Object.values(coalescedSample('final frame').checks).every(Boolean) || coalescedTrace
                            """));
                        Assert.Equal(0, failures);
                        Assert.InRange(model.HistorySlots.Count, 1, 200);
                    }
                    finally
                    {
                        await browser.InvokeScript("""
                            if (window.coalescedReceipt !== undefined) {
                              coalescedPost(coalescedReceipt); window.coalescedReceipt = undefined;
                            }
                            true
                            """);
                        browser.JavaScriptMessageReceived -= Readback;
                    }
                    return;
                }
                if (surround)
                {
                    await CaptureImportedReadingAsync();
                    chat.History.Insert(64, new()
                    {
                        Role = ChatRole.Assistant, AssistantRunId = originals[0].Model.Source.AssistantRunId,
                        Contents = [new FunctionCallContent("before-native", "write"), new UsageContent(new UsageDetails())],
                    });
                }
                if (offWindowRetirement is not null)
                    foreach (var index in Enumerable.Range(0, 240))
                        chat.History.Add(new() { Role = ChatRole.User, Contents = [new TextContent($"later-{index}")] });
                else
                    chat.History.Add(new()
                    {
                        Role = ChatRole.Assistant, AssistantRunId = originals[0].Model.Source.AssistantRunId,
                        Contents = surround ? [new FunctionCallContent("after-native", "write")] :
                            [new FunctionCallContent("neighbor", "write"), new FunctionResultContent("neighbor", "complete")],
                    });
                await model.DrainHistoryAsync();
                await AssertGroupAsync();
                if (surround)
                {
                    await AssertSourceOrderAsync();
                    model.Refresh();
                    await model.DrainHistoryAsync();
                    await AssertSourceOrderAsync();
                    chat.History.Insert(0, new() { Role = ChatRole.User, Contents = [new TextContent("prepended ordinary")] });
                    await model.DrainHistoryAsync();
                    await AssertSourceOrderAsync();
                }
                else if (foldedResult is not null)
                {
                    await AssertImportedReadingAsync();
                    model.Refresh();
                    await model.DrainHistoryAsync();
                    await AssertImportedReadingAsync();
                    chat.History.Insert(0, new() { Role = ChatRole.User, Contents = [new TextContent("prepended ordinary")] });
                    await model.DrainHistoryAsync();
                    await AssertImportedReadingAsync();
                }
                if (surround || foldedResult is not null)
                {
                    var nativeIndex = originals[0].Model.SourceIndex;
                    await browser.InvokeScript($$"""
                        (() => {
                          getSelection().removeAllRanges();
                          const input = document.querySelector('[data-history-jump]');
                          input.value = '{{nativeIndex + 1}}';
                          input.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter', bubbles:true}));
                          return true;
                        })()
                        """);
                    await WaitForNativeHistoryConditionAsync(browser, $$"""
                        (() => {
                          const marker = document.querySelector('#history-navigation-state [data-history-target]');
                          const target = marker && document.getElementById(marker.dataset.historyTarget);
                          return target && target.dataset.historyIndex === '{{nativeIndex}}' &&
                            !document.getElementById('history-navigation').hasAttribute('data-history-pending');
                        })()
                        """);
                    await browser.EndBatchAsync();
                    await WaitForFrameSyncAsync(browser);
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const node = document.getElementById('{{nativeRoot}}');
                          const rect = node.getBoundingClientRect();
                          return node === importedGroup && node === importedCalls[0].closest('.chat-message') &&
                            rect.bottom > 0 && rect.top < innerHeight &&
                            node.contains(document.activeElement) && importedCalls.every(call => call.isConnected);
                        })()
                        """));
                }
                if (offWindowRetirement is not null)
                {
                    var changed = originals[0];
                    await CaptureImportedReadingAsync();
                    Assert.Equal("true", await browser.InvokeScript("importedReadingIntact()"));
                    Assert.DoesNotContain(changed, model.HistorySlots);
                    Assert.Contains(originals[readingMember], model.HistorySlots);
                    Assert.True(changed.Model.IsInserted);
                    Assert.True(group!.ContainsMember(changed.Model));
                    Assert.InRange(model.HistorySlots.Count, 1, 200);
                    var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var failures = 0;
                    void Readback(object? sender, string body)
                    {
                        using var document = JsonDocument.Parse(body);
                        if (!document.RootElement.TryGetProperty("type", out var type)) return;
                        if (type.GetString() == "offWindowRemovalApplied") applied.TrySetResult();
                        if (type.GetString() == "commandFailed") failures++;
                    }
                    browser.JavaScriptMessageReceived += Readback;
                    try
                    {
                        browser.EnableRenderCompletionGating = true;
                        await browser.InvokeScript("""
                            window.offWindowPost = chrome.webview.postMessage.bind(chrome.webview);
                            window.holdOffWindowRemoval = true;
                            window.offWindowVisibleCount = Number(document.getElementById('history-navigation-state')
                              .dataset.historyVisibleCount);
                            chrome.webview.postMessage = message => {
                              const receipt = typeof message === 'string' ? JSON.parse(message) : message;
                              if (holdOffWindowRemoval && receipt.type === 'renderComplete' &&
                                  !importedCalls[0].isConnected &&
                                  Number(document.getElementById('history-navigation-state').dataset.historyVisibleCount) ===
                                    offWindowVisibleCount - 1 &&
                                  Number(importedGroup.dataset.historyGroupEnd) -
                                    Number(importedGroup.dataset.historyGroupStart) === 239) {
                                holdOffWindowRemoval = false;
                                window.offWindowRemovalReceipt = message;
                                offWindowPost(JSON.stringify({type:'offWindowRemovalApplied'}));
                                return;
                              }
                              offWindowPost(message);
                            };
                            true
                            """);
                        if (offWindowRetirement == "fold")
                            chat.History.Replace(changed.Model.SourceIndex, changed.Model.Source with
                                { Contents = [new FunctionResultContent("external-owner", "supplementary")] });
                        else if (offWindowRetirement == "remove") chat.History.RemoveAt(changed.Model.SourceIndex);
                        else
                        {
                            var source = Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource);
                            var receipts = source.CaptureOccurrences();
                            var index = changed.Model.SourceIndex;
                            chat.History.ReplaceAll(chat.History.Where((_, offset) => offset != index).ToArray(),
                                receipts.Where((_, offset) => offset != index).ToArray());
                        }
                        var pending = model.DrainHistoryAsync();
                        await applied.Task.WaitAsync(TimeSpan.FromSeconds(30));
                        Assert.True(changed.Model.IsInserted);
                        Assert.False(pending.IsCompleted);
                        Assert.Null(changed.Group);
                        await WaitForHeldPublicationFrameAsync(browser, pending);
                        var reading = await browser.InvokeScript("""
                            (() => {
                              const selection = getSelection();
                              const checks = {focus:document.activeElement === importedFocus,
                                anchor:selection.anchorNode === importedText && selection.anchorOffset === 3,
                                selection:selection.focusNode === importedText && selection.focusOffset === 1,
                                top:Math.abs(importedReadingCall.getBoundingClientRect().top - importedTop) <= 1,
                                payload:ChatDomStream.read(importedReadingResult, 'data-details-target') === importedPayload};
                              return Object.values(checks).every(Boolean) ? true : {checks,
                                top:importedReadingCall.getBoundingClientRect().top, expected:importedTop};
                            })()
                            """);
                        Assert.True(reading == "true", reading);
                        if (rematerializeBeforeApplied) Rematerialize();
                        await browser.InvokeScript("""
                            offWindowPost(offWindowRemovalReceipt);
                            window.offWindowRemovalReceipt = undefined;
                            true
                            """);
                        await pending;
                        await model.DrainHistoryAsync();
                        Assert.False(changed.Model.IsInserted);
                        Assert.Equal(239, group.CallCount);
                        Assert.Equal("true", await browser.InvokeScript("""
                            importedReadingIntact() && importedCalls.slice(1).every(call =>
                              call.isConnected && document.getElementById(call.id) === call) &&
                              !importedCalls[0].isConnected && !importedResults[0].isConnected &&
                              Number(importedGroup.dataset.historyGroupEnd) -
                                Number(importedGroup.dataset.historyGroupStart) === 239
                            """));
                        await CopyImportedBodyAsync();
                        if (offWindowRetirement == "fold")
                        {
                            if (!rematerializeBeforeApplied) Rematerialize();
                            await model.DrainHistoryAsync();
                            Assert.False(changed.Model.IsInserted);
                            await browser.InvokeScript($$"""
                                const input = document.querySelector('[data-history-jump]');
                                input.value = '{{changed.Model.SourceIndex + 1}}';
                                input.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter', bubbles:true}));
                                true
                                """);
                            await WaitForNativeHistoryConditionAsync(browser, $$"""
                                (() => {
                                  const root = document.getElementById('{{changed.Model.ElementId}}');
                                  const rect = root?.getBoundingClientRect();
                                  return root && rect.bottom > 0 && rect.top < innerHeight &&
                                    root.contains(document.activeElement);
                                })()
                                """);
                            await model.DrainHistoryAsync();
                            Assert.True(changed.Model.IsInserted);
                            Assert.Contains(changed, model.HistorySlots);
                            Assert.InRange(model.HistorySlots.Count, 1, 200);
                            Assert.Equal("true", await browser.InvokeScript("""
                                importedGroup.isConnected && importedCalls.slice(1).every(call =>
                                  call.isConnected && document.getElementById(call.id) === call) &&
                                  (() => {
                                    const ids = [...document.querySelectorAll('#chat-history-container [id]')].map(node => node.id);
                                    return new Set(ids).size === ids.length;
                                  })()
                                """));
                        }
                        Assert.Equal(0, failures);
                        void Rematerialize() => chat.History.Replace(changed.Model.SourceIndex, changed.Model.Source with
                        {
                            Contents = [new FunctionCallContent("imported-0", "read"),
                                new FunctionResultContent("imported-0", "complete-0")],
                        });
                    }
                    finally
                    {
                        await browser.InvokeScript("""
                            if (window.offWindowRemovalReceipt) {
                              offWindowPost(offWindowRemovalReceipt);
                              window.offWindowRemovalReceipt = undefined;
                            }
                            true
                            """);
                        browser.JavaScriptMessageReceived -= Readback;
                    }
                }
                if (retireSecond)
                {
                    Assert.False(progress.ReadyAgent?.IsReasoningVisible ?? false);
                    var changed = originals[1];
                    var neighbor = model.HistorySlots.Single(slot => slot.Model.Source.Contents.OfType<FunctionCallContent>()
                        .Any(call => call.CallId == "neighbor"));
                    foreach (var contents in new AIContent[][]
                    {
                        [new FunctionResultContent("missing", "standalone")],
                        [new FunctionResultContent("imported-0", "supplementary")],
                        [new TextReasoningContent("hidden")],
                        [new FunctionCallContent("imported-1", "read"),
                            new FunctionResultContent("imported-1", "complete-1")],
                    })
                    {
                        chat.History.Replace(changed.Model.SourceIndex, changed.Model.Source with { Contents = contents });
                        await model.DrainHistoryAsync();
                        await browser.EndBatchAsync();
                        await WaitForFrameSyncAsync(browser);
                        var visible = contents[0] is FunctionCallContent ||
                            contents[0] is FunctionResultContent { CallId: "missing" };
                        Assert.Equal(visible, changed.HasDomElement);
                        Assert.Equal(visible, changed.Model.IsInserted);
                        Assert.Null(changed.Group);
                        Assert.Same(group, originals[0].Group);
                        Assert.Equal(1, group!.CallCount);
                        var result = await browser.InvokeScript($$"""
                            (() => {
                              const root = document.getElementById('{{nativeRoot}}');
                              const changed = document.getElementById('{{changed.Model.ElementId}}');
                              const neighbor = document.getElementById('{{neighbor.Model.ElementId}}');
                              const ids = [...document.querySelectorAll('#chat-history-container [id]')].map(node => node.id);
                              const checks = {unique:new Set(ids).size === ids.length,
                                root:root === importedGroup && root.contains(importedCalls[0]) &&
                                  root.contains(importedResults[0]),
                                retired:!importedCalls[1].isConnected && !importedResults[1].isConnected,
                                owner:!!changed === {{JsonSerializer.Serialize(visible)}},
                                order:!changed || !!(root.compareDocumentPosition(changed) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                                  !!(changed.compareDocumentPosition(neighbor) & Node.DOCUMENT_POSITION_FOLLOWING),
                                range:Number(root.dataset.historyGroupEnd) - Number(root.dataset.historyGroupStart) === 1,
                                reading:importedReadingIntact()};
                              return Object.values(checks).every(Boolean) ? true : checks;
                            })()
                            """);
                        Assert.True(result == "true", result);
                        await CopyImportedBodyAsync();
                    }
                }

                async Task CaptureImportedReadingAsync()
                {
                    if (foldedResult is not null || retireSecond || offWindowRetirement is not null)
                        await browser.InvokeScript("""
                            Object.defineProperty(navigator, 'clipboard', {configurable:true, value:{
                              writeText: text => { window.importedCopy = text; return Promise.resolve(); }
                            }});
                            true
                            """);
                    await browser.InvokeScript($$"""
                        window.importedReadingCall = importedCalls[{{readingMember}}];
                        window.importedReadingResult = importedResults[{{readingMember}}];
                        window.offWindowReading = {{JsonSerializer.Serialize(offWindowRetirement is not null)}};
                        true
                        """);
                    await browser.InvokeScript("""
                        for (const body of [importedReadingCall, importedReadingResult])
                          for (let item = body; item; item = item.parentElement?.closest('details')) item.open = true;
                        true
                        """);
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"ChatDomStream.read(importedReadingResult, 'data-details-target')?.includes('complete-{readingMember}')");
                    await browser.EndBatchAsync();
                    await WaitForFrameSyncAsync(browser);
                    if (foldedResult is not null || retireSecond || offWindowRetirement is not null)
                    {
                        await CopyImportedBodyAsync();
                        await browser.InvokeScript("window.importedOriginalCopy = importedCopy; true");
                    }
                    await browser.InvokeScript("""
                        (() => {
                          window.importedPayload = ChatDomStream.read(importedReadingResult, 'data-details-target');
                          window.dispatchEvent(new WheelEvent('wheel', {deltaY:-100}));
                          (offWindowReading ? importedReadingCall : importedGroup).scrollIntoView({block:'center'});
                          const summary = importedReadingCall.querySelector('summary');
                          summary.focus({preventScroll:true});
                          window.importedText = document.createTreeWalker(summary, NodeFilter.SHOW_TEXT).nextNode();
                          getSelection().setBaseAndExtent(importedText, 3, importedText, 1);
                          window.importedFocus = summary;
                        })()
                        """);
                    await WaitForFrameSyncAsync(browser);
                    await browser.InvokeScript("""
                        window.importedTop = (offWindowReading ? importedReadingCall : importedGroup).getBoundingClientRect().top;
                        window.importedReadingIntact = () => {
                          const selection = getSelection();
                          return document.activeElement === importedFocus &&
                            selection.anchorNode === importedText && selection.anchorOffset === 3 &&
                            selection.focusNode === importedText && selection.focusOffset === 1 &&
                            Math.abs((offWindowReading ? importedReadingCall : importedGroup).getBoundingClientRect().top - importedTop) <= 1 &&
                            ChatDomStream.read(importedReadingResult, 'data-details-target') === importedPayload;
                        };
                        true
                        """);
                }

                async Task AssertImportedReadingAsync()
                {
                    await AssertGroupAsync();
                    Assert.All(runningSlots, slot => Assert.True(slot.IsAdoptedIntoHistory));
                    Assert.Single(runningSlots, slot => !slot.HasDomElement);
                    await CopyImportedBodyAsync();
                    Assert.Equal("true", await browser.InvokeScript("importedCopy === importedOriginalCopy"));
                    Assert.Equal("true", await browser.InvokeScript("importedReadingIntact()"));
                }

                async Task CopyImportedBodyAsync()
                {
                    await browser.InvokeScript("""
                        window.importedCopy = undefined;
                        importedReadingResult.querySelector('.copy-gutter-btn').click();
                        true
                        """);
                    await WaitForNativeHistoryConditionAsync(browser, "window.importedCopy !== undefined");
                    Assert.Equal("true", await browser.InvokeScript($"importedCopy === 'complete-{readingMember}'"));
                }

                async Task AssertSourceOrderAsync()
                {
                    await AssertGroupAsync();
                    var before = model.HistorySlots.Single(slot => slot.Model.Source.Contents.OfType<FunctionCallContent>()
                        .Any(call => call.CallId == "before-native"));
                    var after = model.HistorySlots.Single(slot => slot.Model.Source.Contents.OfType<FunctionCallContent>()
                        .Any(call => call.CallId == "after-native"));
                    var beforeRoot = before.Group?.GroupId ?? before.Model.ElementId;
                    var afterRoot = after.Group?.GroupId ?? after.Model.ElementId;
                    var expected = new[] { beforeRoot }
                        .Concat(originals.Select(slot => slot.Group?.GroupId ?? slot.Model.ElementId))
                        .Concat([afterRoot]).ToArray();
                    var actual = await browser.InvokeScript("""
                        JSON.stringify(Array.from(document.querySelectorAll('#chat-history-container .chat-tool-call'))
                          .map(call => call.closest('.chat-message').id))
                        """);
                    Assert.Equal(expected, JsonSerializer.Deserialize<string[]>(JsonSerializer.Deserialize<string>(actual!)!));
                    Assert.NotEqual(beforeRoot, afterRoot);
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const sources = ['{{beforeRoot}}', '{{afterRoot}}'].map(id => document.getElementById(id));
                          return sources.every(node => node.querySelectorAll('.chat-tool-call').length === 1 &&
                            Number(node.dataset.historyGroupEnd) - Number(node.dataset.historyGroupStart) === 1) &&
                            importedReadingIntact();
                        })()
                        """));
                }

                async Task AssertGroupAsync()
                {
                    await browser.EndBatchAsync();
                    await WaitForFrameSyncAsync(browser);
                    Assert.All(originals, slot =>
                    {
                        if (offWindowRetirement is null) Assert.Contains(slot, model.HistorySlots);
                        Assert.Same(group, slot.Group);
                    });
                    if (group is not null) Assert.Equal(physicalCount, group.CallCount);
                    var firstAdmitted = group is null ? originals[0] :
                        model.HistorySlots.First(slot => ReferenceEquals(slot.Group, group));
                    var result = await browser.InvokeScript($$"""
                        (() => {
                          const node = document.getElementById('{{nativeRoot}}');
                          const offset = Number(node.dataset.historyOffset);
                          const checks = {owner:node === importedGroup, calls:importedCalls.length === {{originals.Length}} &&
                            importedCalls.every(call => call.isConnected && document.getElementById(call.id) === call),
                            results:importedResults.every(result => result.isConnected && document.getElementById(result.id) === result),
                            index:node.dataset.historyIndex === '{{firstAdmitted.Model.SourceIndex}}',
                            range:{{JsonSerializer.Serialize(offWindowRetirement is not null)}} ?
                              Number(node.dataset.historyGroupEnd) - Number(node.dataset.historyGroupStart) === {{originals.Length}} :
                              Number(node.dataset.historyGroupStart) === offset &&
                                Number(node.dataset.historyGroupEnd) === offset + {{originals.Length}}};
                          return Object.values(checks).every(Boolean) ? true : {checks, offset,
                            start:node.dataset.historyGroupStart, end:node.dataset.historyGroupEnd};
                        })()
                        """);
                    Assert.True(result == "true", result);
                }
            }
            finally
            {
                window.Close();
                control.DataContext = null;
                if (model is not null) await model.HistoryProjectionSettled;
            }
        });

    [Fact]
    public Task ActualHistory_ViewportPrependBetweenRequestAndApplication_RetainsTheNativeReadingOccurrence()
        => this.fixture.InvokeAsync(async () =>
        {
            var source = Enumerable.Range(0, 2400).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.User,
                Contents = [new TextContent($"Viewport native {index:D4}: " +
                    string.Join("\n\n", Enumerable.Repeat("Complete native reading location.", 1 + index % 3)))],
            }).ToList();
            var (browser, window) = await ShowReadyBrowserAsync();
            var sink = new BrowserSink(browser);
            using var projection = new VirtualChatHistoryProjection(
                VirtualChatHistoryProjection.Capture(source), "native-viewport-cut", () => true, false, [],
                sink, null, null, null, Task.CompletedTask);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requested = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<int>? viewport = null;
            void Request(object? sender, string body)
            {
                using var message = JsonDocument.Parse(body);
                var root = message.RootElement;
                if (!root.TryGetProperty("type", out var type) || type.GetString() != "historyViewport") return;
                var task = projection.ViewportAsync(root.GetProperty("index").GetInt32(),
                    root.GetProperty("request").GetInt64(), root.GetProperty("retained").Deserialize<string[]>()!,
                    root.GetProperty("catalogue").GetString()!);
                viewport ??= task;
                requested.TrySetResult(root.GetProperty("index").GetInt32());
            }
            try
            {
                await projection.Initialized;
                await projection.NavigateAsync(1000);
                await WaitForFrameSyncAsync(browser);
                sink.PublicationGate = () =>
                {
                    sink.PublicationGate = null;
                    entered.TrySetResult();
                    return release.Task;
                };
                var fence = projection.NavigateAsync(1000);
                await entered.Task;
                await WaitForHeldPublicationFrameAsync(browser, fence);
                browser.JavaScriptMessageReceived += Request;
                await browser.InvokeScript("""
                    getSelection().removeAllRanges(); document.activeElement.blur();
                    window.dispatchEvent(new WheelEvent('wheel', {deltaY:-innerHeight}));
                    const spacer = document.getElementById('history-before-spacer');
                    window.scrollTo(0, spacer.offsetTop + spacer.getBoundingClientRect().height * 0.05);
                    true
                    """);
                var rank = await requested.Task;
                Assert.InRange(rank, 1, 999);
                var prefix = Enumerable.Range(0, 200).Select(index => new AgentChatHistoryItem
                { Role = ChatRole.User, Contents = [new TextContent($"Native prefix {index}")] }).ToArray();
                source.InsertRange(0, prefix);
                projection.CaptureChange(new NotifyCollectionChangedEventArgs(
                    NotifyCollectionChangedAction.Add, prefix, 0), source);
                release.TrySetResult();
                await fence;
                Assert.Equal(rank + 200, await viewport!);
                await projection.DrainAsync();
                await WaitForFrameSyncAsync(browser);
                var result = await browser.InvokeScript($$"""
                    (() => {
                      const row = [...document.querySelectorAll('#chat-history-container [data-history-index]')]
                        .find(node => node.textContent.includes({{JsonSerializer.Serialize($"Viewport native {rank:D4}:")}}));
                      const rect = row?.getBoundingClientRect(), target = innerHeight * 0.45;
                      return !!row && row.dataset.historyIndex === '{{rank + 200}}' &&
                        rect.top <= target + 1 && rect.bottom >= target - 1;
                    })()
                    """);
                Assert.True(result == "true", result);
                Assert.InRange(projection.VisibleSlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
            }
            finally
            {
                release.TrySetResult();
                browser.JavaScriptMessageReceived -= Request;
                projection.Dispose();
                await projection.Settled;
                window.Close();
            }
        });

    [Theory]
    [InlineData("older", 800, false)]
    [InlineData("jump", 500, false)]
    [InlineData("jump", 900, false)]
    [InlineData("jump", 400, false)]
    [InlineData("jump", 900, true)]
    [InlineData("jump", 500, true)]
    public Task ActualHistory_ExplicitNavigationAcrossSpacerChanges_CentersAndFocusesTheRequestedOwner(
        string action, int expected, bool readerScroll)
        => this.RunExplicitHistoryNavigationAsync(action, expected, readerScroll);

    [Fact]
    public Task ActualHistory_NavigationPublicationHeldUntilNativeReceipt_PreservesTheExplicitDestination()
        => this.RunExplicitHistoryNavigationAsync("jump", 400, false, holdNavigationReceipt: true);

    private Task RunExplicitHistoryNavigationAsync(
        string action, int expected, bool readerScroll, bool holdNavigationReceipt = false)
        => this.fixture.InvokeAsync(async () =>
        {
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = Guid.NewGuid().ToString("N"),
                ConfiguredStore = new InMemoryAgentPersistenceStore(),
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"viewport-navigation","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            });
            await chat.HistoryPopulated;
            chat.CompleteRunningItem(chat.CreateRunningItem(Enumerable.Range(0, 2400).Select(index =>
                new AgentChatHistoryItem
                {
                    Role = index % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                    Contents = [new TextContent($"Navigation row {index:D4}: " +
                        string.Join("\n\n", Enumerable.Repeat("Complete ordinary viewport navigation content.", 1 + index % 3)))],
                }).ToArray()));
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            var navigationReceiptHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var statusHoldInstalled = false;
            void ObserveStatus(object? sender, string body)
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.TryGetProperty("type", out var type) &&
                    type.GetString() == "nativeNavigationReceiptHeld") navigationReceiptHeld.TrySetResult();
            }
            browser.JavaScriptMessageReceived += ObserveStatus;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(control));
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                Assert.True(model.DisplayHistoryHydrated.IsCompletedSuccessfully);
                await Jump(1000);
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelector('#history-navigation-state [data-history-target]') !== null && " +
                    "document.getElementById('history-navigation-state').dataset.historyStart === '1000'");
                await model.DrainHistoryAsync();
                await WaitForFrameSyncAsync(browser);
                var selectedState = await browser.InvokeScript("""
                    window.navigationOldSpacer = document.getElementById('history-before-spacer').getBoundingClientRect().height;
                    window.navigationOldOwner = document.activeElement;
                    window.navigationOldText = document.createTreeWalker(
                      window.navigationOldOwner.querySelector('.chat-text'), NodeFilter.SHOW_TEXT, {
                        acceptNode: node => node.textContent.startsWith('Navigation row ')
                          ? NodeFilter.FILTER_ACCEPT : NodeFilter.FILTER_SKIP
                      }).nextNode();
                    getSelection().setBaseAndExtent(window.navigationOldText, 8, window.navigationOldText, 2);
                    getSelection().anchorNode === window.navigationOldText && getSelection().anchorOffset === 8 &&
                      getSelection().focusNode === window.navigationOldText && getSelection().focusOffset === 2
                    """);
                Assert.True(selectedState == "true", selectedState);
                if (holdNavigationReceipt)
                {
                    browser.EnableRenderCompletionGating = true;
                    await browser.InvokeScript("""
                        (() => {
                          const bridge = hostBridge, single = bridge.receiveMessage, batch = bridge.receiveMessages;
                          const post = chrome.webview.postMessage.bind(chrome.webview);
                          let hold = true, statusFrame = false, receipts = [];
                          window.releaseNativeNavigationReceipt = () => {
                            hold = false;
                            for (const receipt of receipts.splice(0)) post(receipt);
                          };
                          bridge.receiveMessage = function(message) {
                            statusFrame = JSON.parse(message).path === 'history-navigation-state';
                            return single.call(this, message);
                          };
                          bridge.receiveMessages = function(messages) {
                            statusFrame = messages.some(message => JSON.parse(message).path === 'history-navigation-state');
                            return batch.call(this, messages);
                          };
                          chrome.webview.postMessage = function(message) {
                            const receipt = typeof message === 'string' ? JSON.parse(message) : message;
                            if (hold && statusFrame && receipt.type === 'renderComplete') {
                              receipts.push(message);
                              post(JSON.stringify({type:'nativeNavigationReceiptHeld',
                                generation:receipt.generation, epoch:receipt.epoch}));
                            } else post(message);
                          };
                          return true;
                        })()
                        """);
                    statusHoldInstalled = true;
                }
                if (readerScroll)
                    await browser.InvokeScript("""
                        (() => {
                          const previous = document.getElementById('history-navigation-state');
                          const observer = new MutationObserver(() => {
                            const marker = document.getElementById('history-navigation-state');
                            if (marker === previous) return;
                            observer.disconnect();
                            const target = document.getElementById(marker.querySelector('[data-history-target]').dataset.historyTarget);
                            getSelection().removeAllRanges();
                            window.dispatchEvent(new WheelEvent('wheel', {deltaY:innerHeight}));
                            window.scrollBy(0, target.getBoundingClientRect().top - 80);
                            window.navigationReaderTop = target.getBoundingClientRect().top;
                          });
                          observer.observe(document.getElementById('history-navigation'), {childList:true, subtree:true});
                          return true;
                        })()
                        """);
                if (action == "older")
                    await browser.InvokeScript("document.querySelector('[data-history-action=\"older\"]').click(); true");
                else
                    await Jump(expected);
                await WaitForNativeHistoryConditionAsync(browser, $$"""
                    (() => {
                      const marker = document.querySelector('#history-navigation-state [data-history-target]');
                      const target = marker && document.getElementById(marker.dataset.historyTarget);
                      return target && target.dataset.historyIndex === '{{expected}}' &&
                        !document.getElementById('history-navigation').hasAttribute('data-history-pending');
                    })()
                    """);
                if (holdNavigationReceipt)
                {
                    await navigationReceiptHeld.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    var nativeFrontier = browser.EndBatchAsync();
                    Assert.False(nativeFrontier.IsCompleted);
                    // The held receipt already observes the real render frame.
                    // The batch-draining frame helper cannot precede its release.
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const target = document.querySelector('#chat-history-container [data-history-index="{{expected}}"]');
                          const rect = target.getBoundingClientRect();
                          return document.activeElement === target && rect.top >= 0 && rect.bottom <= innerHeight &&
                            Math.abs((rect.top + rect.bottom) / 2 - innerHeight / 2) < 1;
                        })()
                        """));
                    await browser.InvokeScript("releaseNativeNavigationReceipt(); true");
                    await nativeFrontier;
                }
                await model.DrainHistoryAsync();
                await WaitForFrameSyncAsync(browser);
                var result = await browser.InvokeScript($$"""
                    (() => {
                      const target = document.querySelector('#chat-history-container [data-history-index="{{expected}}"]');
                      const rect = target.getBoundingClientRect();
                      const change = Math.abs(document.getElementById('history-before-spacer').getBoundingClientRect().height -
                        window.navigationOldSpacer);
                      const checks = {focus:document.activeElement === target, visible:rect.top >= 0 && rect.bottom <= innerHeight,
                        positioned:{{(readerScroll
                            ? "Math.abs(rect.top - window.navigationReaderTop) < 1 && Math.abs(window.navigationReaderTop - 80) < 1"
                            : "Math.abs((rect.top + rect.bottom) / 2 - innerHeight / 2) < 1")}}, spacerChanged:change > 1000};
                      return Object.values(checks).every(Boolean) ? true : {checks, top:rect.top, bottom:rect.bottom, change};
                    })()
                    """);
                Assert.True(result == "true", result);
                if (expected == 900 && !readerScroll)
                {
                    var selection = await browser.InvokeScript("""
                        (() => {
                          const selection = getSelection(), checks = {
                            owner:window.navigationOldOwner === document.getElementById(window.navigationOldOwner.id),
                            connected:window.navigationOldText.isConnected,
                            anchor:selection.anchorNode === window.navigationOldText && selection.anchorOffset === 8,
                            focus:selection.focusNode === window.navigationOldText && selection.focusOffset === 2};
                          return Object.values(checks).every(Boolean) ? true : {checks,
                            anchor:selection.anchorNode?.nodeName, anchorOffset:selection.anchorOffset,
                            focus:selection.focusNode?.nodeName, focusOffset:selection.focusOffset};
                        })()
                        """);
                    Assert.True(selection == "true", selection);
                }
                if (readerScroll)
                    Assert.Equal("true", await browser.InvokeScript(
                        "getSelection().isCollapsed && getSelection().rangeCount === 0"));
                Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
            }
            finally
            {
                if (statusHoldInstalled) await browser.InvokeScript("releaseNativeNavigationReceipt(); true");
                browser.JavaScriptMessageReceived -= ObserveStatus;
                window.Close();
                control.DataContext = null;
                if (model is not null) await model.HistoryProjectionSettled;
            }

            async Task Jump(int index) => _ = await browser.InvokeScript($$"""
                (() => {
                  const input = document.querySelector('[data-history-jump]');
                  input.value = '{{index + 1}}';
                  input.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter', bubbles:true}));
                  return true;
                })()
                """);
        });
}
