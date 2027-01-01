using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using System.Threading.Tasks;
using AgentSchema;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using GitHub.Copilot;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

/// <summary>
/// End-to-end coverage of the browser-hosted chat output: the real HTML shell loaded into a native
/// WebView, driven by the same <see cref="ChatOutputBrowserCommands"/> JSON the renderer control posts
/// through the bridge. Each assertion reads back the live DOM via <c>InvokeScript</c>. Synchronization
/// is event-driven (WebView <c>Ready</c>/message events), never timing-based.
/// </summary>
[Collection(WebViewTestCollection.Name)]
[Trait("Category", "WebView")]
public sealed partial class ChatOutputBrowserIntegrationTests
{
    private static readonly string ShellHtml = LoadShellHtml();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ControllableWebViewControl, ChatOutputHtmlModel> Projections = new();

    private readonly WebViewAppFixture fixture;
    private readonly ITestOutputHelper output;

    public ChatOutputBrowserIntegrationTests(WebViewAppFixture fixture, ITestOutputHelper output)
        => (this.fixture, this.output) = (fixture, output);

    [Fact]
    public Task DeferredPayloadPatch_RejectsOldOccurrenceRevisionAndFailureWithoutReplacingTheNativeOwner()
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            try
            {
                var sink = new BrowserSink(browser);
                var reference = new AgentDisplayToolPayloadReference { Occurrence = "revision-owner", ContentIndex = 0, Revision = 2 };
                var complete = new string('n', 8192) + " complete revision two";
                var call = new FunctionCallContent("call", "synthetic",
                    new Dictionary<string, object?> { ["payload"] = complete });
                var row = AgentDisplayHistorySerialization.CreateProjection(new(ChatRole.Assistant, [call]),
                    new() { Sequence = 0, Occurrence = reference.Occurrence });
                row = row with { ToolPayloads = [reference] };
                ChatOutputLazyToolBody.Mark(row);
                sink.UpdateContent(ChatOutputHtmlRenderer.HistoryContainerId, ChatOutputUpdateLocation.Append,
                    ChatOutputHtmlRenderer.RenderContent("payload-race", row.Message.Contents[0],
                        includeReasoning: false, isDiagnostic: false)!);
                await WaitForNativeHistoryConditionAsync(browser, "document.getElementById('payload-race-call') !== null");
                await browser.InvokeScript("""
                    window.payloadOwner = document.getElementById('payload-race-call');
                    window.payloadOwner.setAttribute('data-chat-payload-revision', '7');
                    """);
                var patch = ChatOutputHtmlRenderer.PrepareToolCallPatch("payload-race", 2, call) with
                {
                    ExpectedDisplayPayload = JsonSerializer.Serialize(reference),
                };
                sink.PatchToolContent(patch with
                {
                    Revision = 1,
                    ExpectedDisplayPayload = JsonSerializer.Serialize(reference with { Revision = 1 }),
                    BodyHtml = "retired content must not apply",
                });
                Assert.Equal("true", await EvalAsync(browser, """
                    window.payloadOwner === document.getElementById('payload-race-call') &&
                    window.payloadOwner.querySelector('[data-display-tool-payload]') !== null &&
                    !window.payloadOwner.textContent.includes('retired content must not apply')
                    """));
                sink.PatchToolContent(patch);
                await WaitForNativeHistoryConditionAsync(browser, "window.payloadOwner.hasAttribute('data-details-target')");
                sink.PatchToolContent(patch with
                {
                    Revision = 1,
                    ExpectedDisplayPayload = JsonSerializer.Serialize(reference with { Revision = 1 }),
                    DisplayFailureHtml = "retired failure must not apply",
                });
                Assert.Equal("true", await EvalAsync(browser, $$"""
                    window.payloadOwner === document.getElementById('payload-race-call') &&
                    window.payloadOwner.textContent.includes({{JsonSerializer.Serialize(complete)}}) &&
                    !window.payloadOwner.textContent.includes('retired failure must not apply') &&
                    JSON.stringify(JSON.parse(ChatDomStream.read(window.payloadOwner, 'data-details-target'))) ===
                    JSON.stringify({{JsonSerializer.Serialize<AIContent>(call)}})
                    """));
                Assert.Equal("\"7\"", await EvalAsync(browser,
                    "window.payloadOwner.getAttribute('data-chat-payload-revision')"));
                var next = new FunctionCallContent("call", "synthetic",
                    new Dictionary<string, object?> { ["payload"] = complete + " next metadata" });
                sink.PatchToolContent(ChatOutputHtmlRenderer.PrepareToolCallPatch("payload-race", 8, next));
                await WaitForNativeHistoryConditionAsync(browser,
                    "window.payloadOwner.getAttribute('data-chat-payload-revision') === '8'");
                await AssertNativeToolPayloadAsync(browser, "payload-race-call", next,
                    "payload: " + complete + " next metadata");
                Assert.Equal("true", await EvalAsync(browser,
                    "window.payloadOwner === document.getElementById('payload-race-call')"));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task BoundedSource_StructuralEditsAndResetRetainTheActualNativeOwnerBeforeOldReadCompletes()
        => this.fixture.InvokeAsync(async () =>
        {
            var store = new ProductionPrefixStore();
            await store.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = "native-structural" },
                NewMessages = Enumerable.Range(0, 4504).Select(index => index == 4503
                    ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("retained", "synthetic",
                        new Dictionary<string, object?> { ["complete"] = new string('x', 8192) })])
                    : new ChatMessage(ChatRole.User, "structural ordinary " + index)).ToArray(),
            });
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = "native-structural", ConfiguredStore = store,
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"structural","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            });
            var source = Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource);
            var (browser, window) = await ShowReadyBrowserAsync();
            using var model = new ChatOutputHtmlModel([], chat.RunningItems, () => false, new BrowserSink(browser));
            Projections.Add(browser, model);
            try
            {
                await model.AttachDisplayHistoryAsync(source);
                await model.InitialDisplayReady;
                await store.Display.OlderReadEntered.Task;
                var retained = model.HistorySlots[^1].Model;
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call') !== null");
                await browser.InvokeScript("""
                    window.structuralDocument = document;
                    window.structuralCall = document.querySelector('.chat-tool-call');
                    """);
                chat.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("revised oldest")] });
                chat.History.Insert(1, new() { Role = ChatRole.User, Contents = [new TextContent("inserted oldest")] });
                chat.History.Move(0, 4504);
                chat.History.RemoveAt(1);
                await model.DrainHistoryAsync();
                Assert.Same(retained, model.HistorySlots[^2].Model);
                Assert.Equal("true", await EvalAsync(browser, """
                    window.structuralCall.isConnected &&
                    window.structuralCall === document.getElementById(window.structuralCall.id) &&
                    window.structuralDocument === document
                    """));
                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                var receipts = source.CaptureOccurrences();
                chat.History.ReplaceAll([chat.History[4502], chat.History[4503]], [receipts[4502], receipts[4503]]);
                await model.DisplayHistoryHydrated;
                Assert.False(store.Display.ReleaseOlderReads.Task.IsCompleted);
                Assert.Equal(2, model.LogicalHistoryCount);
                Assert.Same(retained, model.HistorySlots[0].Model);
                Assert.Equal("true", await EvalAsync(browser, """
                    window.structuralCall.isConnected &&
                    window.structuralCall === document.getElementById(window.structuralCall.id) &&
                    window.structuralDocument === document &&
                    document.body.textContent.includes('revised oldest')
                    """));
                var complete = await model.CaptureCanonicalDisplayHistoryAsync();
                Assert.Equal(2, complete.Length);
                Assert.IsType<FunctionCallContent>(Assert.Single(complete[0].Contents));
                Assert.Equal("revised oldest", Assert.IsType<TextContent>(Assert.Single(complete[1].Contents)).Text);
                Assert.Equal(0, store.Display.ToolReads);
            }
            finally
            {
                store.Display.ReleaseOlderReads.TrySetResult();
                model.Dispose();
                await model.HistoryProjectionSettled;
                window.Close();
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BoundedSource_ReasoningBoundaryMovesTheSameNativeMembersWhileOlderReadIsHeld(bool assignedRun)
        => this.fixture.InvokeAsync(async () =>
        {
            var store = new ProductionPrefixStore();
            await store.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = "source-visibility" },
                NewMessages = Enumerable.Range(0, 4504).Select(index => index switch
                {
                    4501 or 4503 => new ChatMessage(ChatRole.Assistant,
                        [new FunctionCallContent("call-" + index, "synthetic")])
                    {
                        AdditionalProperties = assignedRun ? new() { ["phantomAssistantRunId"] = "visible-run" } : null,
                    },
                    4502 => new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("native reasoning boundary")]),
                    _ => new ChatMessage(ChatRole.User, "ordinary-" + index),
                }).ToArray(),
            });
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = "source-visibility", ConfiguredStore = store,
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"visibility","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            });
            var (browser, window) = await ShowReadyBrowserAsync();
            var reasoning = false;
            using var model = new ChatOutputHtmlModel([], chat.RunningItems, () => reasoning, new BrowserSink(browser));
            Projections.Add(browser, model);
            try
            {
                await model.AttachDisplayHistoryAsync(Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource));
                await model.InitialDisplayReady;
                await store.Display.OlderReadEntered.Task;
                var first = model.HistorySlots.Single(slot => slot.Model.SourceIndex == 4501);
                var second = model.HistorySlots.Single(slot => slot.Model.SourceIndex == 4503);
                var originalOwner = Assert.IsType<ToolCallGroupHtmlModel>(first.Group);
                Assert.Same(originalOwner, second.Group);
                var firstId = first.Model.ElementId + "-0-call";
                var secondId = second.Model.ElementId + "-0-call";
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{secondId}') != null");
                await browser.InvokeScript($$"""
                    window.sourceFirst = document.getElementById('{{firstId}}');
                    window.sourceSecond = document.getElementById('{{secondId}}');
                    window.sourceOwner = window.sourceFirst.closest('details.chat-tool-group');
                    window.sourceOwner.open = true;
                    """);
                reasoning = true;
                model.Refresh();
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, "document.body.textContent.includes('native reasoning boundary')");
                Assert.Equal("true", await EvalAsync(browser, """
                    window.sourceFirst === document.getElementById(window.sourceFirst.id) &&
                    window.sourceSecond === document.getElementById(window.sourceSecond.id) &&
                    window.sourceOwner === window.sourceFirst.closest('details.chat-tool-group') &&
                    window.sourceOwner !== window.sourceSecond.closest('details.chat-tool-group') &&
                    window.sourceOwner.open
                    """));
                Assert.Same(originalOwner, first.Group);
                reasoning = false;
                model.Refresh();
                await model.DrainHistoryAsync();
                Assert.Equal("true", await EvalAsync(browser, """
                    window.sourceFirst === document.getElementById(window.sourceFirst.id) &&
                    window.sourceSecond === document.getElementById(window.sourceSecond.id) &&
                    window.sourceOwner === window.sourceFirst.closest('details.chat-tool-group') &&
                    window.sourceOwner === window.sourceSecond.closest('details.chat-tool-group') &&
                    window.sourceOwner.open
                    """));
                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                Assert.Equal(0, store.Display.ToolReads);
                store.Display.ReleaseOlderReads.TrySetResult();
                await model.DisplayHistoryHydrated;
                Assert.Equal("true", await EvalAsync(browser, """
                    window.sourceFirst === document.getElementById(window.sourceFirst.id) &&
                    window.sourceSecond === document.getElementById(window.sourceSecond.id) &&
                    window.sourceOwner === document.getElementById(window.sourceOwner.id) &&
                    window.sourceOwner.open
                    """));
            }
            finally
            {
                store.Display.ReleaseOlderReads.TrySetResult();
                model.Dispose();
                await model.HistoryProjectionSettled;
                window.Close();
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BoundedProductionEditor_RecentNativeToolAndReadyInputRemainUsableBeforeOlderEof(bool retryBody)
        => this.fixture.InvokeAsync(async () =>
        {
            var store = new ProductionPrefixStore { FailFirstBody = retryBody };
            var payload = new string('x', 8192) + " complete last argument";
            var call = new FunctionCallContent("immutable-native-call", "synthetic",
                new Dictionary<string, object?> { ["payload"] = payload });
            await store.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = "bounded-native" },
                NewMessages = Enumerable.Range(0, 4504).Select(index => index == 4503
                    ? new ChatMessage(ChatRole.Assistant, [call])
                    : new ChatMessage(ChatRole.User, "bounded ordinary " + index)).ToArray(),
            });
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = "bounded-native", ConfiguredStore = store,
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"bounded","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            });
            var activeMessages = new[] { "active-prefix", "active-second" }.Select(name => new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant, AssistantRunId = "bounded-active",
                Contents = [new FunctionCallContent(name, name, new Dictionary<string, object?> { ["original"] = name })],
            }).ToArray();
            var active = chat.CreateRunningItem(activeMessages);
            active.AssistantRunId = "bounded-active";
            chat.PromoteItemsToHistory(active, [activeMessages[0]], 0);
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var browsers = new List<ControllableWebViewControl>();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var previousFactory = ControllableBrowserFactory.Create;
            ControllableBrowserFactory.Create = () =>
            {
                var browser = new ControllableWebViewControl();
                browsers.Add(browser);
                browser.Ready += (_, _) => ready.TrySetResult();
                return browser;
            };
            var editor = new AgentChatEditorControl { StartupProgress = progress };
            var window = CreateOffscreenWindow(editor);
            using var logger = new ObservableLoggerFactory();
            await using var agent = new AgentViewModel(new()
            {
                AgentChat = chat, DisplayName = "bounded", Description = "", LoggerFactory = logger,
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(), StartupProgress = progress,
            });
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                var control = Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>());
                await control.BrowserReadyCompleted;
                var model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(control));
                await model.InitialDisplayReady;
                await store.Display.OlderReadEntered.Task;
                var browser = Assert.Single(browsers);
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call [data-display-tool-payload]') !== null");
                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                Assert.Equal(0, store.Display.ToolReads);
                await browser.InvokeScript("""
                    window.boundedDocument = document;
                    window.boundedCall = document.querySelector('.chat-tool-call [data-display-tool-payload]').closest('.chat-tool-call');
                    window.boundedRecent = Array.from(document.querySelectorAll('.chat-message')).find(x => x.textContent.includes('bounded ordinary 4502'));
                    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: {
                      writeText: text => { window.boundedCopy = text; document.body.setAttribute('data-bounded-copy', 'done'); return Promise.resolve(); }
                    } });
                    for (var item = window.boundedCall; item; item = item.parentElement && item.parentElement.closest('details')) { item.open = true; }
                    window.boundedCall.querySelector('.copy-gutter-btn').click();
                    """);
                await store.BodyEntered.Task;
                using var address = JsonDocument.Parse(Assert.IsType<string>(
                    await browser.InvokeScript("({ target: window.boundedCall.id })")));
                var target = address.RootElement.GetProperty("target").GetString()!;
                var reference = Assert.IsType<AgentDisplayToolPayloadReference>(store.LastToolReference);
                var duplicate = Task.WhenAll(model.LoadToolBodyAsync(target, reference), model.LoadToolBodyAsync(target, reference));
                Assert.Equal(1, store.BodyRequests);
                store.ReleaseBody.TrySetResult();
                await duplicate;
                if (retryBody)
                {
                    await WaitForNativeHistoryConditionAsync(browser, "window.boundedCall.querySelector('[data-display-tool-retry]') !== null");
                    Assert.Equal("true", await browser.InvokeScript("window.boundedCopy === undefined"));
                    await browser.InvokeScript("window.boundedCall.querySelector('[data-display-tool-retry]').click()");
                }
                await WaitForNativeHistoryConditionAsync(browser, "window.boundedCall.hasAttribute('data-details-target')");
                var expected = JsonSerializer.Serialize<AIContent>(call);
                Assert.Equal("true", await browser.InvokeScript($$"""
                    JSON.stringify(JSON.parse(ChatDomStream.read(window.boundedCall, 'data-details-target'))) ===
                    JSON.stringify({{expected}})
                    """));
                await WaitForNativeHistoryConditionAsync(browser, "window.boundedCopy !== undefined");
                var expectedBody = "payload: " + payload;
                await AssertNativeToolPayloadAsync(browser, target, call, expectedBody);
                Assert.Equal("true", await browser.InvokeScript($$"""window.boundedCopy.includes({{JsonSerializer.Serialize(payload)}})"""));
                Assert.Equal(retryBody ? 2 : 1, store.Display.ToolReads);
                var activeSlot = Assert.Single(model.RunningModels).MessageSlots.Last();
                var expectedActive = Assert.IsType<FunctionCallContent>(Assert.Single(activeMessages[1].Contents));
                Assert.Equal(expectedActive.CallId,
                    Assert.IsType<FunctionCallContent>(Assert.Single(activeSlot.Model.Source.Contents)).CallId);
                await model.DrainHistoryAsync();
                await browser.EndBatchAsync();
                await WaitForFrameSyncAsync(browser);
                Assert.Equal(0, browser.PendingPublicationRecords);
                var activeCallId = activeSlot.Model.ElementId + "-0-call";
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('{activeCallId}') != null");
                var activeGroupId = Assert.IsType<ToolCallGroupHtmlModel>(activeSlot.Group).GroupId;
                await browser.InvokeScript($$"""
                    window.boundedActive = document.getElementById('{{activeCallId}}');
                    window.boundedActiveGroup = document.getElementById('{{activeGroupId}}');
                    for (var item = window.boundedActive; item; item = item.parentElement && item.parentElement.closest('details')) { item.open = true; }
                    """);
                Assert.Equal("true", await browser.InvokeScript("""
                    document.getElementById('chat-history-container').contains(boundedActiveGroup) &&
                    boundedActiveGroup.contains(boundedActive)
                    """));
                await WaitForNativeToolInspectorAsync(browser, activeCallId, expectedActive);
                chat.CompleteRunningItem(active);
                await model.DrainHistoryAsync();
                await WaitForNativeToolInspectorAsync(browser, activeCallId, expectedActive);
                Assert.Contains(model.HistorySlots, slot => ReferenceEquals(slot, activeSlot));
                Assert.Empty(model.RunningModels);
                Assert.Equal("true", await browser.InvokeScript("""
                    window.boundedActive.isConnected && window.boundedActive.open &&
                    window.boundedActive === document.getElementById(window.boundedActive.id) &&
                    window.boundedActiveGroup === document.getElementById(window.boundedActiveGroup.id) &&
                    window.boundedActiveGroup.contains(window.boundedActive)
                    """));
                progress.CompleteReady(agent);
                editor.DataContext = agent;
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                chat.TurnCompleted += (_, item) => { if (item.Role == ChatRole.Assistant) completed.TrySetResult(); };
                chat.EnqueueUserMessage("native input before older EOF");
                await completed.Task;
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, "document.body.textContent.includes('native input before older EOF')");
                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                Assert.True(progress.Conversation.IsReady);
                store.Display.ReleaseOlderReads.TrySetResult();
                await model.DisplayHistoryHydrated;
                browser.FlushPendingMessages();
                this.output.WriteLine("BOUNDED ORIGINAL OWNERS " + await browser.InvokeScript("""
                    ({ document: document === window.boundedDocument,
                       callConnected: window.boundedCall.isConnected,
                       sameCall: window.boundedCall === document.getElementById(window.boundedCall.id),
                       callOpen: window.boundedCall.open,
                       recentConnected: window.boundedRecent.isConnected,
                       activeConnected: window.boundedActive.isConnected,
                       activeOpen: window.boundedActive.open,
                       sameActive: window.boundedActive === document.getElementById(window.boundedActive.id) })
                    """));
                Assert.Equal("true", await browser.InvokeScript("""
                    document === window.boundedDocument && window.boundedCall.isConnected &&
                    window.boundedCall === document.getElementById(window.boundedCall.id) &&
                    window.boundedCall.open && window.boundedRecent.isConnected &&
                    window.boundedActive.isConnected && window.boundedActive.open &&
                    window.boundedActive === document.getElementById(window.boundedActive.id)
                    """));
                Assert.Single(browsers);
                Assert.Equal(retryBody ? 2 : 1, store.Display.ToolReads);
                Assert.Equal(4508, model.LogicalHistoryCount);
            }
            finally
            {
                store.Display.ReleaseOlderReads.TrySetResult();
                store.ReleaseBody.TrySetResult();
                window.Close();
                ControllableBrowserFactory.Create = previousFactory;
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BoundedProductionEditor_ReadFailureRetriesTheSavedCursorAndPreservesNavigationOwnership(bool navigateOlder)
        => this.fixture.InvokeAsync(async () =>
        {
            var store = new ProductionPrefixStore { FailFirstOlderRead = true };
            await store.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = "native-history-retry" },
                NewMessages = Enumerable.Range(0, 2301)
                    .Select(index => new ChatMessage(ChatRole.User, "retry ordinary " + index)).ToArray(),
            });
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = "native-history-retry", ConfiguredStore = store,
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"retry","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            });
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var browsers = new List<ControllableWebViewControl>();
            var previousFactory = ControllableBrowserFactory.Create;
            ControllableBrowserFactory.Create = () =>
            {
                var browser = new ControllableWebViewControl();
                browsers.Add(browser);
                browser.Ready += (_, _) => ready.TrySetResult();
                return browser;
            };
            var editor = new AgentChatEditorControl { StartupProgress = progress };
            var window = CreateOffscreenWindow(editor);
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                var control = Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>());
                await control.BrowserReadyCompleted;
                var model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(control));
                await model.InitialDisplayReady;
                await store.Display.OlderReadEntered.Task;
                var originalAttempt = model.DisplayHistoryHydrated;
                var browser = Assert.Single(browsers);
                await WaitForNativeHistoryConditionAsync(browser, "document.body.textContent.includes('retry ordinary 2300')");
                await browser.InvokeScript("""
                    window.retryDocument = document;
                    window.retryRecent = Array.from(document.querySelectorAll('.chat-message'))
                      .find(node => node.textContent.includes('retry ordinary 2300'));
                    true
                    """);
                Assert.Equal("true", await browser.InvokeScript(
                    "document.querySelector('[data-history-find], [data-history-tool-find], #history-search-status, #history-tool-search-status') === null"));
                Assert.False(originalAttempt.IsCompleted);
                store.Display.ReleaseOlderReads.TrySetResult();
                await Assert.ThrowsAsync<IOException>(() => originalAttempt);
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelector('[data-display-history-retry]') !== null");
                Assert.Equal("true", await browser.InvokeScript("""
                    window.retryDocument === document && window.retryRecent.isConnected &&
                    window.retryRecent === document.getElementById(window.retryRecent.id)
                    """));
                await browser.InvokeScript("document.querySelector('[data-display-history-retry]').click()");
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.getElementById('history-loading-state').textContent.includes('History loaded (2301')");
                await model.DisplayHistoryHydrated;
                if (navigateOlder)
                {
                    await model.NavigateHistoryAsync(0);
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(browser,
                        "document.querySelector('#chat-history-container [data-history-index=\"0\"]') !== null");
                }
                Assert.Equal("true", await browser.InvokeScript(
                    "document.querySelector('[data-history-find], [data-history-tool-find], #history-search-status, #history-tool-search-status') === null"));
                Assert.True(originalAttempt.IsFaulted);
                Assert.Equal(2, store.OlderRequests.Count);
                Assert.Equal(store.OlderRequests[0], store.OlderRequests[1]);
                Assert.Equal(0, store.Display.ToolReads);
                Assert.Single(browsers);
                Assert.Equal("true", await browser.InvokeScript("window.retryDocument === document"));
                if (!navigateOlder)
                    Assert.Equal("true", await browser.InvokeScript("""
                        window.retryRecent.isConnected &&
                        window.retryRecent === document.getElementById(window.retryRecent.id)
                        """));
                var all = await model.CaptureCanonicalDisplayHistoryAsync();
                Assert.Equal(Enumerable.Range(0, 2301).Select(index => "retry ordinary " + index),
                    all.Select(item => Assert.IsType<TextContent>(Assert.Single(item.Contents)).Text));
            }
            finally
            {
                store.Display.ReleaseOlderReads.TrySetResult();
                window.Close();
                ControllableBrowserFactory.Create = previousFactory;
            }
        });

    private sealed class ProductionPrefixStore : IAgentPersistenceStore, IAgentDisplayHistoryPrefixStore
    {
        private readonly InMemoryAgentPersistenceStore inner = new();
        internal HeldOlderDisplayStore Display { get; }
        internal bool FailFirstBody { get; init; }
        internal bool FailFirstOlderRead { get; init; }
        internal List<string> OlderRequests { get; } = [];
        private AgentDisplayHistoryPosition? failedOlderCursor;
        private int RecordOlderRequest(string evidence)
        {
            lock (this.OlderRequests)
            {
                this.OlderRequests.Add(evidence);
                return this.OlderRequests.Count;
            }
        }
        internal int BodyRequests;
        internal AgentDisplayToolPayloadReference? LastToolReference;
        internal TaskCompletionSource BodyEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseBody { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ProductionPrefixStore() => this.Display = new(this.inner);
        public ValueTask StoreAsync(StoreRequestAgent request, CancellationToken token = default) => this.inner.StoreAsync(request, token);
        public ValueTask<PersistedAgent?> RestoreAsync(RestoreRequest request, CancellationToken token = default) => this.inner.RestoreAsync(request, token);
        public ValueTask<ChatMessage[]> ReadMessagesAsync(ReadMessagesRequest request, CancellationToken token = default) => this.inner.ReadMessagesAsync(request, token);
        public ValueTask<AgentDisplayRestoreMessage[]> ReadDisplayRestoreAsync(AgentDisplayHistorySnapshot snapshot, CancellationToken token = default) => this.inner.ReadDisplayRestoreAsync(snapshot, token);
        public async ValueTask<AgentDisplayHistoryPage> ReadDisplayOccurrencesAsync(
            AgentDisplayHistorySnapshot snapshot, IReadOnlyList<AgentDisplayHistoryPosition> positions,
            CancellationToken token = default)
        {
            if (positions.Any(position => position.Sequence == 0))
            {
                var attempt = this.RecordOlderRequest(JsonSerializer.Serialize(new
                {
                    Route = "addressed", Snapshot = snapshot, Positions = positions,
                }));
                this.Display.OlderReadEntered.TrySetResult();
                await this.Display.ReleaseOlderReads.Task.WaitAsync(token);
                if (this.FailFirstOlderRead && attempt == 1)
                    throw new IOException("Synthetic first older display read failure.");
            }
            var rows = await this.inner.ReadDisplayOccurrencesAsync(snapshot, positions, token);
            if (rows.Messages.SelectMany(row => row.ToolPayloads).FirstOrDefault() is { } reference)
                this.LastToolReference = reference;
            return rows;
        }
        public ValueTask AddSubAgentLinkAsync(string parent, string child, CancellationToken token = default) => this.inner.AddSubAgentLinkAsync(parent, child, token);
        public ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(string parent, CancellationToken token = default) => this.inner.ReadSubAgentChildIdsAsync(parent, token);
        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(ReadMessagesRequest request, CancellationToken token = default) => this.Display.OpenDisplayHistoryAsync(request, token);
        public async ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request, CancellationToken token = default)
        {
            if (this.FailFirstOlderRead && request.Before is { } before &&
                (this.failedOlderCursor is null || this.failedOlderCursor == before))
            {
                this.failedOlderCursor = before;
                var attempt = this.RecordOlderRequest(JsonSerializer.Serialize(new { Route = "sequential", Request = request }));
                this.Display.OlderReadEntered.TrySetResult();
                await this.Display.ReleaseOlderReads.Task.WaitAsync(token);
                if (attempt == 1) throw new IOException("Synthetic first older display read failure.");
            }
            var page = await this.Display.ReadDisplayHistoryAsync(request, token);
            if (page.Messages.SelectMany(row => row.ToolPayloads).FirstOrDefault() is { } reference)
                this.LastToolReference = reference;
            return page;
        }
        public async ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request, CancellationToken token = default)
        {
            var attempt = Interlocked.Increment(ref this.BodyRequests);
            var content = await this.Display.ReadDisplayToolPayloadAsync(request, token);
            this.BodyEntered.TrySetResult();
            await this.ReleaseBody.Task.WaitAsync(token);
            if (this.FailFirstBody && attempt == 1) throw new IOException("Synthetic first addressed read failure.");
            return content;
        }
        public ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot, CancellationToken token = default) => this.Display.ReleaseDisplayHistoryAsync(snapshot, token);
    }

    [Fact]
    public Task StartupEditor_ReadyKeepsTheActualNativeSurfaceAndOwners()
        => this.fixture.InvokeAsync(async () =>
        {
            var definition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"surface","model":{"id":"echo","provider":"echo","apiType":"Echo"}}""");
            await using var chat = await AgentFactory.CreateAgentChatAsync(new() { AgentDefinition = definition });
            chat.History.Add(new() { Role = ChatRole.User, Contents = [new TextContent("retained startup surface")] });
            var running = chat.CreateRunningItem(new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("startup-tool", "read",
                    new Dictionary<string, object?> { ["path"] = "synthetic.txt" })],
            });
            running.AssistantRunId = "startup-native-owner";
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var created = new List<ControllableWebViewControl>();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readyCount = 0;
            ChatOutputHtmlModel? model = null;
            AgentViewModel? agent = null;
            var previousFactory = ControllableBrowserFactory.Create;
            ControllableBrowserFactory.Create = () =>
            {
                var browser = new ControllableWebViewControl();
                created.Add(browser);
                browser.Ready += (_, _) => { readyCount++; ready.TrySetResult(); };
                return browser;
            };
            var editor = new AgentChatEditorControl { StartupProgress = progress };
            var window = CreateOffscreenWindow(editor);
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                var control = Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>());
                await control.BrowserReadyCompleted;
                model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(control));
                await model.HistoryLoaded;
                await model.DisplayHistoryHydrated;
                await model.DrainHistoryAsync();
                var browser = Assert.Single(created);
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call') !== null");
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelector('#chat-history-container .chat-message')?.textContent.includes('retained startup surface')");
                var nativeOwner = Assert.Single(model.RunningModels);
                var slots = nativeOwner.MessageSlots.ToArray();
                await browser.InvokeScript("""
                    window.startupDocument = document;
                    window.startupCall = document.querySelector('.chat-tool-call');
                    window.startupCall.open = true;
                    window.startupOwner = document.querySelector('#chat-history-container .chat-message');
                    """);
                using var logger = new ObservableLoggerFactory();
                agent = new AgentViewModel(new AgentViewModelOptions
                {
                    AgentChat = chat, DisplayName = "surface", Description = "",
                    LoggerFactory = logger, ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                    StartupProgress = progress,
                });
                progress.CompleteReady(agent);
                editor.DataContext = agent;
                await model.DrainHistoryAsync();
                Assert.Same(control, Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>()));
                Assert.Same(model, typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(control));
                Assert.Same(nativeOwner, Assert.Single(model.RunningModels));
                Assert.Equal(slots, nativeOwner.MessageSlots);
                Assert.Single(created);
                Assert.Equal(1, readyCount);
                browser.FlushPendingMessages();
                Assert.Equal("true", await browser.InvokeScript("""
                    window.startupDocument === document &&
                    window.startupOwner === document.querySelector('#chat-history-container .chat-message') &&
                    window.startupCall === document.querySelector('.chat-tool-call') && window.startupCall.open
                    """));
            }
            finally
            {
                window.Close();
                if (model is not null) await model.HistoryProjectionSettled;
                ControllableBrowserFactory.Create = previousFactory;
                if (agent is not null) await agent.DisposeAsync();
            }
        });

    [Theory]
    [InlineData(2000)]
    [InlineData(4000)]
    public Task DisplaySource_BackwardHydration_RetainsRecentNativeNodes(int count)
        => this.fixture.InvokeAsync(async () =>
        {
            var store = new InMemoryAgentPersistenceStore();
            await store.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = "native-display-source" },
                NewMessages = System.Linq.Enumerable.Range(0, count)
                    .Select(index => new ChatMessage(ChatRole.Assistant, $"source ordinary {index}")).ToArray(),
            }, TestContext.Current.CancellationToken);
            await using var publisher = new AgentDisplayHistoryPublisher(store);
            await using var subscription = await publisher.SubscribeAsync("native-display-source",
                (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
            var (browser, window) = await ShowReadyBrowserAsync();
            var held = new HeldOlderDisplayStore(subscription.Store);
            using var graph = new VirtualChatHistoryProjection([], Guid.NewGuid().ToString("N"),
                () => true, false, [], new BrowserSink(browser), null, null, null,
                Task.CompletedTask, sourceSnapshotCount: checked((int)subscription.Snapshot.Count));
            await graph.Initialized;
            await using var load = new AgentDisplayHistoryLoad(held, "native-display-source", () => true,
                _ => graph.CapacityAvailable(), graph.AdmitDisplayHistoryBatchAsync,
                async token => await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                    () => token.ThrowIfCancellationRequested(), Avalonia.Threading.DispatcherPriority.Background));
            try
            {
                await held.OlderReadEntered.Task;
                await load.InitialDisplayReady;
                Assert.False(load.HistoryHydrated.IsCompleted);
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('{ChatOutputHtmlRenderer.HistoryContainerId}')?.querySelectorAll('.chat-message').length === 200");
                Assert.Equal("200", await browser.InvokeScript($$"""
                    (() => {
                      window.displaySourceRetained = Array.from(document.getElementById('{{ChatOutputHtmlRenderer.HistoryContainerId}}')
                        .querySelectorAll('.chat-message'));
                      return window.displaySourceRetained.length;
                    })()
                    """));
                held.ReleaseOlderReads.TrySetResult();
                await load.HistoryHydrated;
                await subscription.CompleteSnapshotAsync();
                browser.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    ChatOutputHtmlRenderer.HistoryContainerId, "append", "<span id=\"display-source-eof\"></span>"));
                await WaitForNativeHistoryConditionAsync(browser, "document.getElementById('display-source-eof') !== null");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const current = Array.from(document.getElementById('{{ChatOutputHtmlRenderer.HistoryContainerId}}')
                        .querySelectorAll('.chat-message'));
                      return current.length === 200 && current.every((node, index) => node === window.displaySourceRetained[index]);
                    })()
                    """));
                Assert.Equal(((long)count, (long)count, 0), (graph.MetadataVisits, graph.SourceCatalogWrites, held.ToolReads));
                Assert.Equal(0, await graph.FindAsync("source ordinary 0", 0));
                this.output.WriteLine($"Source/native count={count}; metadata={graph.MetadataVisits}; writes={graph.SourceCatalogWrites}; full-fragment-characters={graph.FullFragmentCharacters}; tool-reads={held.ToolReads}.");
            }
            finally
            {
                held.ReleaseOlderReads.TrySetResult();
                await load.DisposeAsync();
                graph.Dispose();
                await graph.Settled;
                window.Close();
            }
        });

    private sealed class HeldOlderDisplayStore(IAgentDisplayHistoryStore inner) : IAgentDisplayHistoryStore
    {
        internal TaskCompletionSource OlderReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseOlderReads { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ToolReads { get; private set; }
        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(ReadMessagesRequest request, CancellationToken token = default)
            => inner.OpenDisplayHistoryAsync(request, token);
        public async ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request, CancellationToken token = default)
        {
            if (request.Before is not null)
            {
                this.OlderReadEntered.TrySetResult();
                await this.ReleaseOlderReads.Task.WaitAsync(token);
            }
            return await inner.ReadDisplayHistoryAsync(request, token);
        }
        public ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request, CancellationToken token = default)
        {
            this.ToolReads++;
            return inner.ReadDisplayToolPayloadAsync(request, token);
        }
        public ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot, CancellationToken token = default)
            => inner.ReleaseDisplayHistoryAsync(snapshot, token);
    }

    [Fact]
    public Task MarkdownFallback_NativeShellPreservesCompleteTextInspectionAndCopy()
        => this.fixture.InvokeAsync(async () =>
        {
            var text = string.Concat(System.Linq.Enumerable.Repeat("[literal ", 377)) +
                "end]\r\n<script>literal & quoted</script>\nlast line";
            var html = ChatOutputHtmlRenderer.RenderContent("markdown-fallback",
                new TextContent(text), includeReasoning: false, isDiagnostic: false);
            var (browser, window) = await ShowReadyBrowserAsync();
            try
            {
                await browser.InvokeScript("""
                    window.markdownClipboard = '';
                    Object.defineProperty(navigator, 'clipboard', {
                      value: { writeText: text => { window.markdownClipboard = text; return Promise.resolve(); } },
                      configurable: true
                    });
                    """);
                browser.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    ChatOutputHtmlRenderer.HistoryContainerId, "append", html!));
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelector('#markdown-fallback .copy-gutter-btn') !== null");
                var check = await browser.InvokeScript($$"""
                    (() => {
                      const owner = document.getElementById('markdown-fallback');
                      const original = {{JsonSerializer.Serialize(text)}};
                      const displayed = original.replace(/\r\n/g, '\n');
                      owner.querySelector('.copy-gutter-btn').click();
                      return owner.querySelector('[role=note]')?.textContent.includes('Markdown formatting unavailable') === true
                        && owner.querySelector('pre')?.textContent === displayed
                        && owner.querySelector('script') === null
                        && owner.hasAttribute('data-inspect-target')
                        && JSON.parse(owner.dataset.detailsTarget).Text === original
                        && window.markdownClipboard === displayed;
                    })()
                    """);
                Assert.Equal("true", check);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualLocal_PromotionAndContinuingPrefix_RetainNativeOwnersAndState(bool prefix)
        => this.fixture.InvokeAsync(() => this.ActualPromotionNativeAsync(prefix, remote: false));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualRemote_PromotionAndContinuingPrefix_RetainNativeOwnersAndState(bool prefix)
        => this.fixture.InvokeAsync(() => this.ActualPromotionNativeAsync(prefix, remote: true));

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public Task ActualVirtual_PromotionAndContinuingPrefix_RetainNativeOwnersAndState(
        bool remote, bool initialVirtual, bool prefix)
        => this.fixture.InvokeAsync(() => this.ActualPromotionNativeAsync(prefix, remote,
            initialVirtual ? 2 : 1));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task ActualPromotion_ContiguousSegments_LateCompletionReplayAndHistoryAdoptionRetainNativeOwners(
        bool remote, bool virtualHistory)
        => this.fixture.InvokeAsync(() => this.ActualPromotionNativeAsync(
            prefix: true, remote, virtualHistory ? 2 : 0, twoSegments: true));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualHistory_NaturalScrollCrossesFormerWindowBoundaries_WithMeasuredHeightsAndRetainedAnchors(bool narrow)
        => this.fixture.InvokeAsync(() => this.ActualNaturalHistoryAsync(narrow, tools: false));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualHistory_NaturalScrollRetainsIndependentToolDisclosuresAcrossLiveAppendAndResize(bool narrow)
        => this.fixture.InvokeAsync(() => this.ActualNaturalHistoryAsync(narrow, tools: true));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualHistory_SelectionDuringNativeResize_IsAdmittedBeforeViewportRestoration(bool narrow)
        => this.fixture.InvokeAsync(() => this.ActualNaturalHistoryAsync(narrow, tools: true, selectDuringResize: true));

    private async Task ActualNaturalHistoryAsync(bool narrow, bool tools, bool selectDuringResize = false)
        {
            const int count = 2400;
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = Guid.NewGuid().ToString("N"),
                ConfiguredStore = new InMemoryAgentPersistenceStore(),
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"natural-history","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            });
            await chat.HistoryPopulated;
            var messages = Enumerable.Range(0, count).Select(index => new AgentChatHistoryItem
            {
                Role = index % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                Contents = [new TextContent($"Natural message {index:D4}: " +
                    string.Join("\n\n", Enumerable.Repeat(
                        "Complete ordinary content whose measured wrapping depends on the actual native viewport width.",
                        1 + index % 7)))],
            }).ToArray();
            if (tools)
                foreach (var (position, call) in new[] { (1180, 0), (1181, 1), (1183, 2), (1184, 3) })
                    messages[position] = new AgentChatHistoryItem
                    {
                        Role = ChatRole.Assistant, AssistantRunId = "natural-contiguous",
                        Contents = [new FunctionCallContent($"natural-call-{call}", $"natural-tool-{call}",
                            new Dictionary<string, object?> { ["argument"] = call })],
                    };
            chat.CompleteRunningItem(chat.CreateRunningItem(messages));
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var requests = new List<string>();
            var viewportReceipts = new Queue<string>();
            void Observe(object? sender, string body)
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.TryGetProperty("type", out var type) &&
                    type.GetString() is { } name && name.StartsWith("history", StringComparison.Ordinal))
                {
                    requests.Add(name);
                    if (name == "historyViewport")
                    {
                        viewportReceipts.Enqueue(body);
                        while (viewportReceipts.Count > 8) viewportReceipts.Dequeue();
                    }
                }
            }
            browser.JavaScriptMessageReceived += Observe;
            var window = CreateOffscreenWindow(control);
            window.Width = narrow ? 620 : 1000;
            ChatOutputHtmlModel? model = null;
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
                Assert.Equal(count, model.LogicalHistoryCount);
                Assert.Equal(count, model.HistoryMetadataVisits);
                Assert.Empty(requests);
                Assert.Equal("true", await browser.InvokeScript("!!window.ChatHistoryViewport"));

                await browser.InvokeScript("""
                    window.dispatchEvent(new WheelEvent('wheel', {deltaY:-window.innerHeight}));
                    window.scrollTo(0, 0);
                    true
                    """);
                await WaitForNativeHistoryConditionAsync(browser, """
                    [...document.querySelectorAll('#chat-history-container [data-history-index]')]
                      .some(row => row.dataset.historyIndex === '0' && row.getBoundingClientRect().bottom > 0)
                    """);
                Assert.Equal("true", await browser.InvokeScript("""
                    document.getElementById('chat-history-container').textContent.includes('Natural message 0000:')
                    """));

                var crossed = false;
                for (var step = 0; step < 160 && !crossed; step++)
                {
                    await browser.InvokeScript("""
                        window.dispatchEvent(new WheelEvent('wheel', {deltaY:window.innerHeight}));
                        window.scrollBy(0, window.innerHeight * 0.8);
                        true
                        """);
                    await model.DrainHistoryAsync();
                    crossed = await browser.InvokeScript("""
                        [...document.querySelectorAll('#chat-history-container [data-history-index]')]
                          .some(row => Number(row.dataset.historyIndex) >= 220 &&
                            row.getBoundingClientRect().top < innerHeight &&
                            row.getBoundingClientRect().bottom > 0)
                        """) == "true";
                }
                Assert.True(crossed, "Natural native scrolling must reach ordinary rows beyond the former 200-entry boundary.");
                Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      const row = [...document.querySelectorAll('#chat-history-container .chat-message[data-history-index]')]
                        .find(node => node.getBoundingClientRect().top >= 0 &&
                          node.getBoundingClientRect().bottom < innerHeight);
                      if (!row) return false;
                      const text = document.createTreeWalker(row.querySelector('.chat-text'), NodeFilter.SHOW_TEXT, {
                        acceptNode: node => node.textContent.startsWith('Natural message ')
                          ? NodeFilter.FILTER_ACCEPT : NodeFilter.FILTER_SKIP
                      }).nextNode();
                      if (!text || text.length < 13) return false;
                      row.tabIndex = 0; row.focus({preventScroll:true});
                      document.addEventListener('selectionchange', function accepted() {
                        if (getSelection().anchorNode !== text || getSelection().anchorOffset !== 12) return;
                        document.removeEventListener('selectionchange', accepted);
                        document.body.setAttribute('data-natural-reading-selection', 'applied');
                      });
                      getSelection().setBaseAndExtent(text, 12, text, 2);
                      window.naturalReading = {row, text, top:row.getBoundingClientRect().top, width:innerWidth};
                      return getSelection().anchorNode === text && getSelection().anchorOffset === 12;
                    })()
                    """));
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.body.getAttribute('data-natural-reading-selection') === 'applied'");
                window.Width = narrow ? 1000 : 620;
                await WaitForNativeHistoryConditionAsync(browser, """
                    (() => {
                      const saved = window.naturalReading, selection = getSelection();
                      return innerWidth !== saved.width &&
                        saved.row.isConnected && saved.row === document.getElementById(saved.row.id) &&
                        document.activeElement === saved.row &&
                        selection.anchorNode === saved.text && selection.anchorOffset === 12 &&
                        selection.focusNode === saved.text && selection.focusOffset === 2 &&
                        Math.abs(saved.row.getBoundingClientRect().top - saved.top) < 1;
                    })()
                    """);
                var selectedId = JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                    await browser.InvokeScript("window.naturalReading.row.id")))!;
                var selectedIndex = int.Parse(JsonSerializer.Deserialize<string>(Assert.IsType<string>(
                    await browser.InvokeScript("window.naturalReading.row.dataset.historyIndex")))!,
                    System.Globalization.CultureInfo.InvariantCulture);
                var selectedSlot = Assert.Single(model.HistorySlots, slot => slot.Model.ElementId == selectedId);
                await browser.InvokeScript("""
                    window.dispatchEvent(new WheelEvent('wheel', {deltaY:innerHeight}));
                    window.scrollTo(0, document.scrollingElement.scrollHeight);
                    true
                    """);
                await WaitForNativeHistoryConditionAsync(browser, """
                    [...document.querySelectorAll('#chat-history-container [data-history-index]')]
                      .some(row => row.dataset.historyIndex === '2399' &&
                        row.getBoundingClientRect().top < innerHeight)
                    """);
                Assert.Contains(selectedSlot, model.HistorySlots);
                Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
                Assert.Equal("true", await browser.InvokeScript("""
                    window.naturalReading.row === document.getElementById(window.naturalReading.row.id) &&
                    document.activeElement === window.naturalReading.row &&
                    getSelection().anchorNode === window.naturalReading.text &&
                    getSelection().anchorOffset === 12 &&
                    getSelection().focusNode === window.naturalReading.text &&
                    getSelection().focusOffset === 2
                    """));
                await browser.InvokeScript("""
                    window.dispatchEvent(new WheelEvent('wheel', {deltaY:-innerHeight}));
                    window.scrollBy(0, window.naturalReading.row.getBoundingClientRect().top - window.naturalReading.top);
                    true
                    """);
                await WaitForNativeHistoryConditionAsync(browser, """
                    window.naturalReading.row.isConnected &&
                    !window.naturalReading.row.hasAttribute('data-history-pinned') &&
                    Math.abs(window.naturalReading.row.getBoundingClientRect().top - window.naturalReading.top) < 1
                    """);
                Assert.Same(selectedSlot, Assert.Single(model.HistorySlots, slot => slot.Model.ElementId == selectedId));
                var inspector = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript(
                    "ChatDomStream.read(window.naturalReading.row.querySelector('.chat-text'), 'data-details-target')")))!;
                var complete = Assert.IsType<TextContent>(JsonSerializer.Deserialize<AIContent>(
                    inspector, AIJsonUtilities.DefaultOptions));
                var expected = Assert.IsType<TextContent>(messages[selectedIndex].Contents[0]);
                Assert.Equal(expected.Text, complete.Text);
                await SessionHistoryLoadAcceptanceTests.AssertCopyAsync(browser, selectedId, ".chat-text",
                    expected.Text!.Replace("\n\n", "\n", StringComparison.Ordinal), TestContext.Current.CancellationToken);
                if (tools)
                {
                    await browser.InvokeScript("""
                        getSelection().removeAllRanges(); document.activeElement.blur();
                        window.dispatchEvent(new WheelEvent('wheel', {deltaY:innerHeight}));
                        window.scrollTo(0, document.scrollingElement.scrollHeight * 0.49);
                        true
                        """);
                    await WaitForNativeHistoryConditionAsync(browser, """
                        [...document.querySelectorAll('#chat-history-container .chat-tool-call > summary')]
                          .some(summary => summary.textContent.includes('natural-tool-3'))
                        """);
                    await browser.InvokeScript("""
                        const last = [...document.querySelectorAll('#chat-history-container .chat-tool-call')]
                          .find(call => call.querySelector('summary').textContent.includes('natural-tool-3'));
                        const summary = last.closest('details.chat-tool-group').querySelector(':scope > summary');
                        window.dispatchEvent(new WheelEvent('wheel', {deltaY:-innerHeight}));
                        window.scrollBy(0, summary.getBoundingClientRect().top - 120);
                        true
                        """);
                    await WaitForNativeHistoryConditionAsync(browser, """
                        ['natural-tool-0','natural-tool-3'].every(name =>
                          [...document.querySelectorAll('#chat-history-container .chat-tool-call > summary')]
                            .some(summary => summary.textContent.includes(name)))
                        """);
                    Assert.Equal("true", await browser.InvokeScript("""
                        (() => {
                          const calls = [...document.querySelectorAll('#chat-history-container .chat-tool-call')];
                          const first = calls.find(call => call.querySelector('summary').textContent.includes('natural-tool-0'));
                          const second = calls.find(call => call.querySelector('summary').textContent.includes('natural-tool-3'));
                          const group = first.closest('details.chat-tool-group');
                          const other = second.closest('details.chat-tool-group');
                          group.open = true; other.open = false;
                          first.parentElement.open = first.open = true;
                          window.naturalTools = {first, group, other,
                            summary:group.querySelector(':scope > summary')};
                          return group !== other &&
                            [group, other].every(owner => owner.querySelector('.tool-count-badge').textContent === '2 calls');
                        })()
                        """));
                    await WaitForNativeHistoryConditionAsync(browser,
                        "window.naturalTools.first.querySelector('pre') !== null");
                    Assert.Equal("true", await browser.InvokeScript(
                        "window.naturalSelectDuringResize = " + JsonSerializer.Serialize(selectDuringResize) + ";" + """
                        (() => {
                        const saved = window.naturalTools;
                        saved.pre = saved.first.querySelector('pre');
                        saved.text = document.createTreeWalker(saved.pre, NodeFilter.SHOW_TEXT).nextNode();
                        saved.width = innerWidth;
                        function selectReadingBody() {
                          saved.pre.tabIndex = 0; saved.pre.focus({preventScroll:true});
                          document.addEventListener('selectionchange', function accepted() {
                            if (getSelection().anchorNode !== saved.text || getSelection().anchorOffset !== 5) return;
                            document.removeEventListener('selectionchange', accepted);
                            document.body.setAttribute('data-natural-tool-selection', 'applied');
                          });
                          getSelection().setBaseAndExtent(saved.text, 5, saved.text, 1);
                          window.scrollBy(0, saved.pre.getBoundingClientRect().top - 120);
                          saved.top = saved.pre.getBoundingClientRect().top;
                          saved.presented = Math.abs(saved.top - 120) < 1 && saved.pre.getBoundingClientRect().height > 0;
                          return saved.presented;
                        }
                        if (window.naturalSelectDuringResize) {
                          // Native resize precedes viewport frames; selectionchange is a later task.
                          window.addEventListener('resize', selectReadingBody, {once:true, capture:true});
                          return true;
                        }
                        return selectReadingBody();
                        })()
                        """));
                    if (!selectDuringResize)
                        await WaitForNativeHistoryConditionAsync(browser,
                            "document.body.getAttribute('data-natural-tool-selection') === 'applied'");
                    chat.CompleteRunningItem(chat.CreateRunningItem([TextItem("Natural live append after complete EOF")]));
                    await model.DrainHistoryAsync();
                    window.Width = narrow ? 620 : 1000;
                    if (selectDuringResize)
                    {
                        await WaitForNativeHistoryConditionAsync(browser,
                            "document.body.getAttribute('data-natural-tool-selection') === 'applied'");
                        Assert.Equal("true", await browser.InvokeScript("window.naturalTools.presented"));
                    }
                    await WaitForNativeHistoryConditionAsync(browser, """
                        innerWidth !== window.naturalTools.width &&
                        window.naturalTools.group.open && !window.naturalTools.other.open &&
                        Math.abs(window.naturalTools.pre.getBoundingClientRect().top - window.naturalTools.top) < 1
                        """);
                    await browser.InvokeScript("""
                        window.dispatchEvent(new WheelEvent('wheel', {deltaY:innerHeight}));
                        window.scrollTo(0, document.scrollingElement.scrollHeight);
                        true
                        """);
                    await WaitForNativeHistoryConditionAsync(browser, """
                        [...document.querySelectorAll('#chat-history-container [data-history-index]')]
                          .some(row => row.dataset.historyIndex === '2400' && row.getBoundingClientRect().top < innerHeight)
                        """);
                    Assert.Equal("true", await browser.InvokeScript("""
                        (() => {
                          const saved = window.naturalTools, selection = getSelection();
                          return saved.first === document.getElementById(saved.first.id) &&
                            saved.group.isConnected && saved.group.open &&
                            saved.pre === saved.first.querySelector('pre') && document.activeElement === saved.pre &&
                            selection.anchorNode === saved.text && selection.anchorOffset === 5 &&
                            selection.focusNode === saved.text && selection.focusOffset === 1;
                        })()
                        """));
                    Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
                    await browser.InvokeScript("""
                        window.dispatchEvent(new WheelEvent('wheel', {deltaY:-innerHeight}));
                        window.scrollBy(0, window.naturalTools.pre.getBoundingClientRect().top - window.naturalTools.top);
                        true
                        """);
                    await WaitForNativeHistoryConditionAsync(browser, """
                        (() => {
                          const saved = window.naturalTools;
                          const second = [...document.querySelectorAll('#chat-history-container .chat-tool-call')]
                            .find(call => call.querySelector('summary').textContent.includes('natural-tool-3'));
                          const other = second?.closest('details.chat-tool-group');
                          return saved.group.open && other && !other.open && other !== saved.group &&
                            saved.summary === saved.group.querySelector(':scope > summary') &&
                            other.querySelector('.tool-count-badge').textContent === '2 calls' &&
                            Math.abs(saved.pre.getBoundingClientRect().top - saved.top) < 1;
                        })()
                        """);
                }
                Assert.Contains("historyViewport", requests);
                Assert.DoesNotContain(requests, type => type is "historyPage" or "historyFind" or "historyToolFind");
            }
            finally
            {
                foreach (var receipt in viewportReceipts) this.output.WriteLine($"Actual viewport request: {receipt}");
                browser.JavaScriptMessageReceived -= Observe;
                window.Close();
                control.DataContext = null;
                progress.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
            }
        }

    private async Task ActualPromotionNativeAsync(bool prefix, bool remote, int virtualMode = 0, bool twoSegments = false)
    {
            var baseline = Enumerable.Range(0, virtualMode == 0 ? 0 :
                ChatOutputHtmlModel.HistoryVirtualizationThreshold + (virtualMode == 2 ? 1 : 0))
                .Select(index => new AgentChatHistoryItem
                {
                    Role = ChatRole.User,
                    Contents = [new TextContent($"history-{index}")],
                }).ToArray();
            var calls = Enumerable.Range(0, twoSegments ? 4 : 3).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant, AssistantRunId = "native-adoption",
                Contents = [new FunctionCallContent($"call-{index}", twoSegments ? $"tool-{index}" : "tool",
                    new Dictionary<string, object?> { ["argument"] = index })],
            }).ToArray();
            var messages = twoSegments
                ? new[] { TextItem("adoption narration A") with { AssistantRunId = "native-adoption" },
                    calls[0], calls[1],
                    TextItem("adoption narration B") with { AssistantRunId = "native-adoption" },
                    calls[2], calls[3] }
                : calls;
            var initialCount = twoSegments ? 2 : 3;
            AgentChat? local = null;
            BrowserRemoteTransport? transport = null;
            AgentRunningItems? producer = null;
            AgentChatRunningItem? source = null;
            IAgentChat chat;
            AgentChatRunningItem running;
            if (remote)
            {
                producer = new(new AgentChatRunningItemCollection());
                source = producer.Create(messages);
                source.AssistantRunId = "native-adoption";
                (transport, var attached) = await AttachBrowserRemoteAsync(RemoteBrowserSnapshot(
                    baseline.Select(item => JsonSerializer.SerializeToElement(item, AIJsonUtilities.DefaultOptions)).ToArray(), []) with
                {
                    RunningItems = [JsonSerializer.SerializeToElement(new
                    {
                        RunId = "run", source.AssistantRunId, Items = messages,
                        Revision = source.OwnedItems.Revision, Tokens = source.OwnedItems.CaptureTokens(),
                    }, AIJsonUtilities.DefaultOptions)],
                });
                chat = attached;
                running = Assert.Single(chat.RunningItems);
            }
            else
            {
                local = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
                {
                    AgentSessionId = Guid.NewGuid().ToString("N"),
                    ConfiguredStore = new InMemoryAgentPersistenceStore(),
                    ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                    AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                        """{"kind":"prompt","name":"native-adoption","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
                });
                await local.HistoryPopulated;
                if (baseline.Length != 0)
                    local.CompleteRunningItem(local.CreateRunningItem(baseline));
                chat = local;
                running = local.CreateRunningItem(messages);
                running.AssistantRunId = "native-adoption";
            }
            await using var lifetime = chat;
            long sequence = 1;
            long marker = 90;
            async Task AcceptRemote(AgentSessionServerEvent frame)
            {
                var expected = ++marker;
                var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void UsageChanged(object? sender, EventArgs args)
                {
                    if (chat.Usage.TotalInputTokenCount == expected) accepted.TrySetResult();
                }
                chat.UsageChanged += UsageChanged;
                try
                {
                    await transport!.SendAsync(RemoteBrowserFrame(++sequence, frame));
                    await transport.SendAsync(RemoteBrowserFrame(++sequence,
                        new UsageChangedEvent { Usage = new Usage { TotalInputTokenCount = expected } }));
                    await accepted.Task;
                }
                finally { chat.UsageChanged -= UsageChanged; }
            }
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var errors = new List<string>();
            void Error(object? sender, string body)
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.TryGetProperty("type", out var type) &&
                    type.GetString() is "error" or "commandFailed") errors.Add(body);
            }
            browser.JavaScriptMessageReceived += Error;
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            INotifyCollectionChanged? admittedSource = null;
            NotifyCollectionChangedEventHandler? admittedChange = null;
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
                var original = Assert.Single(model.RunningModels).MessageSlots.ToArray();
                if (twoSegments)
                {
                    var sourceItems = Assert.Single(model.RunningModels).Source!.Items;
                    admittedChange = (_, change) =>
                    {
                        if (change.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Replace)
                            for (var index = 0; index < change.NewItems!.Count; index++)
                                Assert.Same(sourceItems[change.NewStartingIndex + index], change.NewItems[index]);
                    };
                    admittedSource = sourceItems;
                    admittedSource.CollectionChanged += admittedChange;
                }
                var formats = original.Sum(slot => slot.Model.ToolBindingRenderCount);
                var groupId = original[twoSegments ? 1 : 0].Group!.GroupId;
                var secondGroupId = twoSegments ? original[4].Group!.GroupId : null;
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('{groupId}')?.querySelectorAll('.chat-tool-call').length === {initialCount}");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const root = document.getElementById('{{groupId}}');
                      const details = document.getElementById('{{groupId}}-details');
                      const calls = Array.from(root.querySelectorAll('.chat-tool-call'));
                      details.open = true;
                      calls[0].parentElement.open = calls[1].parentElement.open = true;
                      calls[0].open = calls[1].open = true;
                      if (calls.length > 2) calls[2].open = false;
                      return calls.length === {{initialCount}};
                    })()
                    """));
                await WaitForNativeHistoryConditionAsync(browser, $$"""
                    Array.from(document.getElementById('{{groupId}}').querySelectorAll('.chat-tool-call'))
                      .slice(0,2).every(call => call.querySelector('pre') !== null)
                    """);
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const root = document.getElementById('{{groupId}}');
                      const calls = Array.from(root.querySelectorAll('.chat-tool-call'));
                      const body = document.getElementById('{{groupId}}-body');
                      body.style.maxHeight = '64px'; body.style.overflow = 'auto'; body.scrollTop = 8;
                      const text = document.createTreeWalker(calls[1].querySelector('pre'), NodeFilter.SHOW_TEXT).nextNode();
                      calls[0].querySelector('summary').focus();
                      window.getSelection().setBaseAndExtent(text, 3, text, 1);
                      window.nativeAdoption = {
                        root, calls, pairs:calls.map(call => call.parentElement),
                        summaries:calls.map(call => call.querySelector('summary')),
                        details:document.getElementById('{{groupId}}-details'),
                        summary:document.getElementById('{{groupId}}-summary'), body, scroll:body.scrollTop,
                        text, focus:document.activeElement, codes:calls.slice(0,2).map(call => call.querySelector('pre')),
                        receive:window.hostBridge.receiveMessages, post:window.chrome.webview.postMessage.bind(window.chrome.webview),
                        errors:[], commands:[]
                      };
                      window.hostBridge.receiveMessages = function(messages) {
                        for (const payload of messages) {
                          if (window.nativeAdoption.commands.length >= 64) break;
                          const {type, path, location, destination, operation} = JSON.parse(payload);
                          window.nativeAdoption.commands.push([type, path, location, destination, operation?.[0]]);
                        }
                        return window.nativeAdoption.receive.call(this, messages);
                      };
                      window.chrome.webview.postMessage = function(message) {
                        const value = typeof message === 'string' ? JSON.parse(message) : message;
                        if (value.type === 'error' || value.type === 'commandFailed') {
                          window.nativeAdoption.errors.push(value);
                          document.documentElement.setAttribute('data-adoption-error', '1');
                        }
                        return window.nativeAdoption.post(message);
                      };
                      return text.length > 3 && body.scrollTop > 0 &&
                        getSelection().anchorNode === text && getSelection().anchorOffset === 3 &&
                        getSelection().focusNode === text && getSelection().focusOffset === 1;
                    })()
                    """));
                if (twoSegments)
                {
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const roots = [document.getElementById('{{groupId}}'), document.getElementById('{{secondGroupId}}')];
                          const details = roots.map(root => root.querySelector('details.chat-tool-group'));
                          const summaries = details.map(group => group.querySelector(':scope > summary'));
                          const hosts = details.map(group => group.previousElementSibling);
                          details[1].open = false;
                          const nodes = roots.flatMap(root => [...root.querySelectorAll('details, summary, pre')]);
                          window.contiguousAdoption = { roots, details, summaries, hosts, nodes,
                            calls: roots.map(root => [...root.querySelectorAll('.chat-tool-call')]),
                            buttons: hosts.map(host => [...host.querySelectorAll('button')]), disconnected: 0 };
                          window.contiguousAdoptionObserver = new MutationObserver(records => records.forEach(record =>
                            record.removedNodes.forEach(node => {
                              if (nodes.some(owner => (node === owner || node.contains(owner)) && !owner.isConnected))
                                window.contiguousAdoption.disconnected++;
                            })));
                          window.contiguousAdoptionObserver.observe(document.body, { childList: true, subtree: true });
                          return roots[0] !== roots[1] && details[0].open && !details[1].open &&
                            summaries.every(summary => !summary.hidden && summary.querySelector('.tool-count-badge').textContent === '2 calls') &&
                            hosts.every(host => host.querySelectorAll('button.inspect-gutter-btn').length === 2);
                        })()
                        """));
                    await browser.InvokeScript("""
                        window.contiguousAdoption.details[1].open = true;
                        window.contiguousAdoption.calls[1].forEach(call => call.parentElement.open = call.open = true);
                        true
                        """);
                    await WaitForNativeHistoryConditionAsync(browser,
                        "window.contiguousAdoption.calls.flat().every(call => call.querySelector('pre') !== null)");
                    for (var index = 0; index < calls.Length; index++)
                    {
                        var target = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript(
                            $"window.contiguousAdoption.calls.flat()[{index}].id")))!;
                        await AssertNativeToolPayloadAsync(browser, target, calls[index].Contents[0], $"argument: {index}");
                    }
                    await browser.InvokeScript("""
                        window.contiguousAdoption.nodes.push(...window.contiguousAdoption.calls[1]
                          .flatMap(call => [...call.querySelectorAll('pre')]));
                        window.contiguousAdoption.details[1].open = false;
                        true
                        """);
                }
                var hasLateResult = false;
                async Task Check(int count, string step)
                {
                    await model.DrainHistoryAsync();
                    try
                    {
                        await WaitForNativeHistoryConditionAsync(browser, $$"""
                            document.documentElement.hasAttribute('data-adoption-error') ||
                            (document.getElementById('{{groupId}}')?.parentElement.id === '{{ChatOutputHtmlRenderer.HistoryContainerId}}' &&
                             document.getElementById('{{groupId}}').querySelectorAll('.chat-tool-call').length === {{count}})
                            """);
                    }
                    catch (TimeoutException)
                    {
                        this.output.WriteLine(await browser.InvokeScript($$"""
                            JSON.stringify({
                              step:{{JsonSerializer.Serialize(step)}},
                              originalConnected:window.nativeAdoption.root.isConnected,
                              originalParent:window.nativeAdoption.root.parentElement?.id,
                              currentId:document.getElementById('{{groupId}}')?.id,
                              currentParent:document.getElementById('{{groupId}}')?.parentElement?.id,
                              originalCalls:window.nativeAdoption.root.querySelectorAll('.chat-tool-call').length,
                              currentCalls:document.getElementById('{{groupId}}')?.querySelectorAll('.chat-tool-call').length,
                              runningCalls:document.getElementById('running-items-container').querySelectorAll('.chat-tool-call').length,
                              historyCalls:document.getElementById('chat-history-container').querySelectorAll('.chat-tool-call').length,
                              errors:window.nativeAdoption.errors, commands:window.nativeAdoption.commands
                            })
                            """) ?? "<null native diagnostic>");
                        this.output.WriteLine(JsonSerializer.Serialize(model.RunningModels.Select(owner =>
                            owner.MessageSlots.Select(slot => new
                            {
                                slot.Model.ElementId, slot.SourceOwnerId, slot.SourceMessageOccurrence,
                                slot.IsAdoptedIntoHistory, slot.Model.IsInserted, Group = slot.Group?.GroupId,
                            }))));
                        throw;
                    }
                    var encoded = await browser.InvokeScript($$"""
                        (() => {
                          const old = window.nativeAdoption, selection = window.getSelection();
                          const calls = Array.from(old.root.querySelectorAll('.chat-tool-call'));
                          const ids = Array.from(document.querySelectorAll('[id]')).map(node => node.id);
                          const checks = {
                            group: old.root === document.getElementById('{{groupId}}') && old.root.isConnected,
                            historyParent: old.root.parentElement.id === '{{ChatOutputHtmlRenderer.HistoryContainerId}}',
                            details: old.details === document.getElementById('{{groupId}}-details') && old.details.open,
                            summary: old.summary === document.getElementById('{{groupId}}-summary'),
                            body: old.body === document.getElementById('{{groupId}}-body'),
                            calls: old.calls.every((call,index) => calls[index] === call && call.isConnected),
                            pairs: old.calls.every((call,index) => call.parentElement === old.pairs[index]),
                            callSummaries: old.calls.every((call,index) => call.querySelector('summary') === old.summaries[index]),
                            expanded: old.calls[0].open && old.calls[1].open,
                            codes: old.codes.every((code,index) => old.calls[index].querySelector('pre') === code && code.isConnected),
                            selectedTextOwner: old.codes[1].contains(old.text),
                            focus: document.activeElement === old.focus,
                            selection: selection.anchorNode === old.text && selection.anchorOffset === 3 &&
                              selection.focusNode === old.text && selection.focusOffset === 1,
                            scroll: old.body.scrollTop === old.scroll && old.scroll > 0,
                            count: calls.length === {{count}},
                            duplicates: ids.length === new Set(ids).size,
                            errors: old.errors.length === 0
                          };
                          return JSON.stringify({checks, observed: {
                            step:{{JsonSerializer.Serialize(step)}}, parent:old.root.parentElement?.id,
                            rootId:old.root.id, connected:old.root.isConnected, generation:old.root.dataset.chatGeneration,
                            occurrence:old.root.dataset.chatOccurrence,
                            destination:document.getElementById('{{ChatOutputHtmlRenderer.HistoryContainerId}}')?.dataset,
                            focus:document.activeElement?.id, anchor:selection.anchorOffset, extent:selection.focusOffset,
                            scroll:old.body.scrollTop, expectedScroll:old.scroll,
                            moveBeforeSupported:typeof old.body.moveBefore === 'function', errors:old.errors, commands:old.commands
                          } });
                        })()
                        """);
                    using var outer = JsonDocument.Parse(Assert.IsType<string>(encoded));
                    using var state = JsonDocument.Parse(Assert.IsType<string>(outer.RootElement.GetString()));
                    this.output.WriteLine(state.RootElement.GetRawText());
                    foreach (var check in state.RootElement.GetProperty("checks").EnumerateObject())
                        Assert.True(check.Value.GetBoolean(), $"{check.Name}: {state.RootElement.GetRawText()}");
                    if (twoSegments)
                    {
                        var segmentState = await browser.InvokeScript($$"""
                            (() => {
                              const old = window.contiguousAdoption;
                              const details = [...document.querySelectorAll('details.chat-tool-group[data-assistant-run-id="native-adoption"]')];
                              const checks = {
                                count: details.length === 2,
                                roots: old.roots.every(root => root.isConnected && root === document.getElementById(root.id)),
                                details: old.details.every((group, i) => group === details[i]),
                                independent: old.details[0].open && !old.details[1].open,
                                summaries: old.summaries.every((summary, i) => summary === details[i].querySelector(':scope > summary') &&
                                  !summary.hidden && summary.querySelector('.tool-count-badge').textContent === '2 calls'),
                                names: old.summaries[0].textContent.includes('tool-0, tool-1') &&
                                  old.summaries[1].textContent.includes('tool-2, tool-3'),
                                calls: old.calls.every((members, i) => members.every((call, j) =>
                                  call === old.roots[i].querySelectorAll('.chat-tool-call')[j])),
                                nodes: old.nodes.every(node => node.isConnected && (!node.id || node === document.getElementById(node.id))),
                                actions: old.buttons.every((buttons, i) => buttons.every(button => button.parentElement === old.hosts[i])),
                                actionCounts: old.hosts[0].querySelectorAll('button.inspect-gutter-btn').length === 2 &&
                                  old.hosts[1].querySelectorAll('button.inspect-gutter-btn').length === {{(hasLateResult ? 3 : 2)}},
                                noDisconnection: old.disconnected === 0,
                                narration: ['adoption narration A', 'adoption narration B'].every(text =>
                                  [...document.querySelectorAll('.chat-text')].some(node =>
                                    node.textContent.includes(text) && !node.closest('details.chat-tool-group'))),
                                payload: {{(hasLateResult ? "true" : "false")}} === false ||
                                  (ChatDomStream.read(old.calls[1][1].parentElement.querySelector('.chat-tool-result'), 'data-details-target')
                                    ?.includes('late-complete-contiguous-result') &&
                                   !old.roots[0].textContent.includes('late-complete-contiguous-result'))
                              };
                              return Object.values(checks).every(Boolean) ? true : checks;
                            })()
                            """);
                        if (segmentState != "true")
                        {
                            var captured = Assert.Single(model.RunningModels).Source!;
                            var receipt = captured.OwnedItems.CaptureTokens();
                            var ownership = original.Select((slot, index) => new
                            {
                                index, slot.SourceOwnerId, slot.SourceMessageOccurrence, slot.IsAdoptedIntoHistory,
                                capturedOwner = captured.PresentationOwnerId, tokens = receipt[index],
                                prefix = slot.Model.HasOwnedContentPrefix(receipt[index].Contents),
                                count = slot.Model.Source.Contents.Count,
                                incoming = captured.Items[index].Contents.Count,
                            });
                            Assert.Fail($"{step}: {segmentState}; ownership={JsonSerializer.Serialize(ownership)}");
                        }
                    }
                    Assert.Equal(formats, original.Sum(slot => slot.Model.ToolBindingRenderCount));
                    if (virtualMode != 0)
                        Assert.Equal("true", await browser.InvokeScript(
                            $"document.getElementById('{groupId}').dataset.historyIndex === '{baseline.Length + (twoSegments ? 1 : 0)}'"));
                    Assert.Empty(errors);
                }
                if (prefix)
                {
                    var prefixCount = twoSegments ? 3 : 1;
                    if (local is not null) local.PromoteItemsToHistory(running, messages.Take(prefixCount).ToArray(), 0);
                    else foreach (var index in Enumerable.Range(0, prefixCount)) await AcceptRemote(new HistoryAppendedEvent
                    {
                        Item = JsonSerializer.SerializeToElement(messages[index], AIJsonUtilities.DefaultOptions),
                        Promotion = new("run", source!.OwnedItems.Revision, source.OwnedItems.CaptureTokens()[index]),
                    });
                    await Check(initialCount, "prefix");
                    var lateResult = new FunctionResultContent("call-3", "late-complete-contiguous-result:" + new string('x', 8192));
                    var extended = (twoSegments ? messages.Select((message, index) => index == 5
                        ? message with { Contents = [.. message.Contents, lateResult] }
                        : index == 3 ? message with { Contents = [new TextContent("adoption narration B streamed")] } : message)
                        : messages.Append(messages[0] with
                    {
                        Contents = [new FunctionCallContent("call-3", "tool",
                            new Dictionary<string, object?> { ["argument"] = 3 })],
                    })).Select(message => message with { Contents = message.Contents.ToArray() }).ToArray();
                    if (local is not null) local.UpdateRunningItem(running, extended);
                    else
                    {
                        producer!.Update(source!, extended);
                        await AcceptRemote(new StreamingUpdatedEvent
                        {
                            RunId = "run", Update = JsonSerializer.SerializeToElement(extended, AIJsonUtilities.DefaultOptions),
                            Revision = source!.OwnedItems.Revision, Tokens = source.OwnedItems.CaptureTokens(),
                        });
                    }
                    if (twoSegments)
                    {
                        await model.DrainHistoryAsync();
                        await browser.EndBatchAsync();
                        await browser.InvokeScript("""
                            window.contiguousAdoption.details[1].open = true;
                            window.contiguousAdoption.calls[1][1].parentElement.querySelector('.chat-tool-result').open = true;
                            true
                            """);
                        await WaitForNativeHistoryConditionAsync(browser, $$"""
                            window.contiguousAdoption.calls[1][1].parentElement.querySelector('.chat-tool-result > pre')
                              ?.textContent === {{JsonSerializer.Serialize(Assert.IsType<string>(lateResult.Result))}}
                            """);
                        await browser.InvokeScript("window.contiguousAdoption.details[1].open = false; true");
                    }
                    hasLateResult = twoSegments;
                    await Check(twoSegments ? 2 : 4, "continuing-prefix-snapshot-and-append");
                    if (twoSegments)
                    {
                        if (local is not null) local.UpdateRunningItem(running, extended);
                        else await AcceptRemote(new StreamingUpdatedEvent
                        {
                            RunId = "run", Update = JsonSerializer.SerializeToElement(extended, AIJsonUtilities.DefaultOptions),
                            Revision = source!.OwnedItems.Revision, Tokens = source.OwnedItems.CaptureTokens(),
                        });
                        await Check(2, "same-owned-snapshot-replay");
                        var resultId = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript(
                            "window.contiguousAdoption.calls[1][1].parentElement.querySelector('.chat-tool-result').id")))!;
                        await AssertNativeToolPayloadAsync(browser, resultId, lateResult, Assert.IsType<string>(lateResult.Result));
                    }
                }
                if (local is not null) local.CompleteRunningItem(running);
                else
                {
                    var start = prefix ? twoSegments ? 3 : 1 : 0;
                    await AcceptRemote(new StreamingCompletedEvent
                    {
                        RunId = "run",
                        Item = JsonSerializer.SerializeToElement(source!.Items[start], AIJsonUtilities.DefaultOptions),
                        Items = source.Items.Skip(start).Select(message =>
                            JsonSerializer.SerializeToElement(message, AIJsonUtilities.DefaultOptions)).ToArray(),
                        Promotions = source.OwnedItems.CaptureTokens().Skip(start).Select(token =>
                            (RemoteHistoryPromotion?)new("run", source.OwnedItems.Revision, token)).ToArray(),
                    });
                }
                await Check(twoSegments ? 2 : prefix ? 4 : 3, "completion");
                if (local is not null) Assert.True(model.MaterializedPromotionTransfers > 0);
                Assert.Empty(model.RunningModels);
                for (var index = 0; index < original.Length; index++)
                    if (virtualMode == 0) Assert.Same(original[index], model.HistorySlots[index]);
                    else Assert.Same(original[index], Assert.Single(model.HistorySlots, slot =>
                        slot.SourceOwnerId == original[index].SourceOwnerId &&
                        slot.SourceMessageOccurrence == original[index].SourceMessageOccurrence));
                if (!twoSegments)
                {
                    Assert.Equal("true", await browser.InvokeScript(
                        "window.nativeAdoption.calls[2].parentElement.open = window.nativeAdoption.calls[2].open = true"));
                    await WaitForNativeHistoryConditionAsync(browser,
                        "window.nativeAdoption.calls[2].querySelector('pre') !== null");
                    await Check(prefix ? 4 : 3, "late-lazy-materialization");
                }
            }
            finally
            {
                await browser.InvokeScript("""
                    window.contiguousAdoptionObserver?.disconnect();
                    if (window.nativeAdoption) {
                      window.hostBridge.receiveMessage = window.nativeAdoption.receive;
                      window.chrome.webview.postMessage = window.nativeAdoption.post;
                    }
                    """);
                if (admittedSource is not null) admittedSource.CollectionChanged -= admittedChange;
                window.Close();
                model?.Dispose();
                browser.JavaScriptMessageReceived -= Error;
            }
    }

    [Theory]
    [InlineData("completed-run", false, false)]
    [InlineData(null, false, true)]
    [InlineData("completed-run", true, false)]
    public Task VirtualHistory_SequentialResults_ClosedReplacementReplayAndRetiredGenerationReachNativeConsumer(
        string? run,
        bool mixed,
        bool callOpen)
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            using var replacementProgress = new AgentStartupProgress();
            for (var index = 0; index < 2000; index++)
                progress.History.Add(new() { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] });
            var calls = Enumerable.Range(0, 3).Select(index => new FunctionCallContent(
                $"native-call-{index}", $"read-{index}",
                new Dictionary<string, object?> { ["path"] = $"file-{index}.txt", ["line"] = index + 10 })).ToArray();
            var callBodies = Enumerable.Range(0, 3)
                .Select(index => $"path: file-{index}.txt\nline: {index + 10}").ToArray();
            var contents = calls.Cast<AIContent>().ToList();
            if (mixed) contents.Insert(0, new TextContent("complete owner prose"));
            progress.History.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run, Contents = contents });
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(control)!;
            ChatOutputHtmlModel GetModel() => Assert.IsType<ChatOutputHtmlModel>(
                typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(control));
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            var errors = new List<string>();
            void ReadError(object? sender, string body)
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("type", out var type) &&
                    type.GetString() is "error" or "commandFailed") errors.Add(body);
            }
            browser.JavaScriptMessageReceived += ReadError;
            ChatOutputHtmlModel? model = null;
            ChatOutputHtmlModel? replacementModel = null;
            Exception? primaryFailure = null;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                model = GetModel();
                await model.HistoryLoaded;
                Assert.Equal(2001, model.LogicalHistoryCount);
                Assert.Equal(2001, model.HistoryMetadataVisits);
                Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
                var owner = Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 2000).Model;
                var targets = Enumerable.Range(0, calls.Length).Select(index =>
                    run is not null && !mixed
                        ? ChatOutputHtmlRenderer.ContentId(owner.ElementId, index)
                        : ChatOutputHtmlRenderer.ContentId(owner.ElementId, mixed ? 1 : 0) +
                            (mixed ? "-tool" : "") + $"-{index}").ToArray();
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('{targets[2]}-call') !== null");
                this.output.WriteLine($"NATIVE host={Environment.ProcessId}; assembly={typeof(ChatOutputBrowserIntegrationTests).Assembly.Location}; " +
                    $"base={AppContext.BaseDirectory}; generation={model.GenerationId}; run={run ?? "null"}; mixed={mixed}");
                for (var index = 0; index < calls.Length; index++)
                    await AssertNativeToolPayloadAsync(browser, targets[index] + "-call", calls[index], callBodies[index]);
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const owner = document.getElementById('{{owner.ElementId}}');
                      window.nativeOriginalCalls = Array.from(owner.querySelectorAll('.chat-tool-call'));
                      window.nativeOriginalOwner = owner;
                      return window.nativeOriginalCalls.length === 3 &&
                        {{(mixed ? "owner.textContent.includes('complete owner prose')" : "true")}};
                    })()
                    """));

                FunctionResultContent Result(int index, string marker) => new(calls[index].CallId,
                    new Dictionary<string, object?> { ["marker"] = marker, ["number"] = index, ["complete"] = true });
                AgentChatHistoryItem Envelope(FunctionResultContent result) => new()
                    { Role = ChatRole.Tool, AssistantRunId = run, Contents = [result] };
                var results = Enumerable.Range(0, calls.Length).Select(index => Result(index, $"initial-result-{index}")).ToArray();
                static string ResultBody(int index, string marker)
                    => $"marker  : {marker}\nnumber  : {index}\ncomplete: True";
                var resultBodies = Enumerable.Range(0, calls.Length)
                    .Select(index => ResultBody(index, $"initial-result-{index}")).ToArray();
                for (var index = 0; index < results.Length; index++)
                {
                    progress.History.Add(Envelope(results[index]));
                    await model.WaitForProjectionCapacityAsync();
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"document.getElementById('{targets[index]}-result') !== null");
                    await AssertNativeToolPayloadAsync(browser, targets[index] + "-result", results[index], resultBodies[index]);
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        window.nativeOriginalOwner === document.getElementById('{{owner.ElementId}}') &&
                        window.nativeOriginalCalls.every(node => node === document.getElementById(node.id)) &&
                        document.getElementById('{{targets[index]}}-result').parentElement ===
                          document.getElementById('{{targets[index]}}-call').parentElement
                        """));
                }
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const result = document.getElementById('{{targets[0]}}-result');
                      const call = document.getElementById('{{targets[0]}}-call');
                      window.nativeAncestors = [];
                      for (let ancestor = result.parentElement; ancestor; ancestor = ancestor.parentElement) {
                        if (!ancestor.matches('details')) continue;
                        ancestor.open = window.nativeAncestors.length % 2 === 0;
                        window.nativeAncestors.push({node:ancestor, open:ancestor.open});
                      }
                      call.open = {{(callOpen ? "true" : "false")}};
                      result.open = false;
                      window.nativeClosedResult = result;
                      window.nativeSiblingNodes = Array.from(document.getElementById('{{owner.ElementId}}')
                        .querySelectorAll('details')).filter(node => node !== result);
                      return window.nativeAncestors.length >= 2 && !result.open &&
                        call.open === {{(callOpen ? "true" : "false")}};
                    })()
                    """));
                results[0] = Result(0, "updated-closed-result");
                resultBodies[0] = ResultBody(0, "updated-closed-result");
                progress.History.Add(Envelope(results[0]));
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('{targets[0]}-result')?.textContent.includes('updated-closed-result')");
                for (var index = 0; index < calls.Length; index++)
                {
                    await AssertNativeToolPayloadAsync(browser, targets[index] + "-call", calls[index], callBodies[index]);
                    await AssertNativeToolPayloadAsync(browser, targets[index] + "-result", results[index], resultBodies[index]);
                }
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const result = document.getElementById('{{targets[0]}}-result');
                      const ids = Array.from(document.querySelectorAll('[id]'), node => node.id);
                      const siblings = Array.from(document.getElementById('{{owner.ElementId}}')
                        .querySelectorAll('details')).filter(node => node !== result);
                      return result === window.nativeClosedResult && !result.open &&
                        window.nativeOriginalOwner === document.getElementById('{{owner.ElementId}}') &&
                        siblings.length === window.nativeSiblingNodes.length &&
                        siblings.every((node, index) => node === window.nativeSiblingNodes[index]) &&
                        window.nativeAncestors.every(state => state.node.isConnected && state.node.open === state.open) &&
                        document.getElementById('{{targets[0]}}-call').open === {{(callOpen ? "true" : "false")}} &&
                        document.querySelectorAll('.chat-tool-result').length === 3 &&
                        ids.length === new Set(ids).size;
                    })()
                    """));
                this.output.WriteLine("Reached: three single-envelope inserts; complete call/result/inspector payloads; actual closed-result replacement; ancestor/call states; sibling JS object identity.");

                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      window.nativeRetainedHistory = document.getElementById('chat-history-container');
                      window.nativeRetainedTools = Array.from(document.getElementById('{{owner.ElementId}}')
                        .querySelectorAll('details, summary, pre'));
                      window.nativeRemovedRetainedTool = false;
                      window.nativeHistoryObserver = new MutationObserver(records => records.forEach(record =>
                        record.removedNodes.forEach(removed => {
                          if (removed === window.nativeOriginalOwner || removed.contains(window.nativeOriginalOwner) ||
                              window.nativeRetainedTools.some(node => removed === node || removed.contains(node))) {
                            window.nativeRemovedRetainedTool = true;
                          }
                        })));
                      window.nativeHistoryObserver.observe(window.nativeRetainedHistory.parentNode,
                        {childList:true, subtree:true});
                      return window.nativeRetainedTools.length > 10;
                    })()
                    """));
                var appendedCall = new FunctionCallContent("native-appended-call", "appended-tool",
                    new Dictionary<string, object?> { ["path"] = "appended-native-file" });
                progress.History.Add(new() { Role = ChatRole.Assistant,
                    AssistantRunId = run ?? "separate-native-run", Contents = [appendedCall] });
                await model.DrainHistoryAsync();
                var appendedOwner = model.HistorySlots.Last().Model;
                var appendedTarget = ChatOutputHtmlRenderer.ContentId(appendedOwner.ElementId, 0) + "-call";
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{appendedTarget}') !== null");
                await AssertNativeToolPayloadAsync(browser, appendedTarget, appendedCall, "path: appended-native-file");
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      window.nativeMovedHistory = document.getElementById('virtual-history-1998');
                      window.nativeFollowingHistory = document.getElementById('virtual-history-1999');
                      return !!window.nativeMovedHistory && !!window.nativeFollowingHistory;
                    })()
                    """));
                progress.History.Move(1998, 1999);
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.getElementById('virtual-history-1999')?.nextElementSibling?.id === 'virtual-history-1998'");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const ids = Array.from(document.querySelectorAll('[id]'), node => node.id);
                      const retained = window.nativeRetainedTools.every(node => node.isConnected &&
                        (!node.id || node === document.getElementById(node.id)));
                      const result = retained && !window.nativeRemovedRetainedTool &&
                        window.nativeRetainedHistory === document.getElementById('chat-history-container') &&
                        window.nativeOriginalOwner === document.getElementById('{{owner.ElementId}}') &&
                        window.nativeMovedHistory === document.getElementById('virtual-history-1998') &&
                        window.nativeFollowingHistory === document.getElementById('virtual-history-1999') &&
                        window.nativeAncestors.every(state => state.node.isConnected && state.node.open === state.open) &&
                        document.getElementById('{{targets[0]}}-result') === window.nativeClosedResult &&
                        !window.nativeClosedResult.open &&
                        document.querySelectorAll('.chat-tool-call').length === 4 &&
                        document.querySelectorAll('.chat-tool-result').length === 3 &&
                        ids.length === new Set(ids).size;
                      window.nativeHistoryObserver.disconnect();
                      return result;
                    })()
                    """));
                this.output.WriteLine("Reached: separately drained result then visible new call; retained native history/group/owner/tool/summary/body objects, expansion and no removal/reinsertion.");

                await model.NavigateHistoryAsync(0);
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('history-0') !== null && !document.getElementById('{owner.ElementId}')");
                await model.NavigateHistoryAsync(2000);
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('{targets[0]}-result')?.textContent.includes('updated-closed-result')");
                for (var index = 0; index < calls.Length; index++)
                {
                    await AssertNativeToolPayloadAsync(browser, targets[index] + "-call", calls[index], callBodies[index]);
                    await AssertNativeToolPayloadAsync(browser, targets[index] + "-result", results[index], resultBodies[index]);
                }
                Assert.Equal("true", await browser.InvokeScript($$"""
                    document.querySelectorAll('.chat-tool-call').length === 4 &&
                    document.querySelectorAll('.chat-tool-result').length === 3 &&
                    {{(mixed ? $"document.getElementById('{owner.ElementId}').textContent.includes('complete owner prose')" : "true")}}
                    """));

                // Retain real production prepared actions, then retire their generation by rebinding
                // the actual control. They must not touch the new page's deliberately identical IDs.
                var staleResult = control.PrepareUpdateContent(targets[0] + "-result", ChatOutputUpdateLocation.Replace,
                    ChatOutputHtmlRenderer.RenderToolResult(targets[0], Result(0, "stale-old-generation")));
                var staleRemoval = control.PrepareRemoveContent(targets[0] + "-call");
                var staleNavigation = control.PrepareUpdateContent("history-navigation-state", ChatOutputUpdateLocation.Replace,
                    $"<span id=\"history-navigation-state\" data-history-generation=\"{model.GenerationId}\">stale-old-generation</span>");
                foreach (var item in progress.History) replacementProgress.History.Add(item);
                results[0] = Result(0, "current-generation-result");
                resultBodies[0] = ResultBody(0, "current-generation-result");
                replacementProgress.History.Add(Envelope(results[0]));
                var readyAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                browser.Ready += (_, _) => readyAgain.TrySetResult();
                control.DataContext = replacementProgress;
                await readyAgain.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                replacementModel = GetModel();
                Assert.NotEqual(model.GenerationId, replacementModel.GenerationId);
                await model.HistoryProjectionSettled;
                await replacementModel.HistoryLoaded;
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('{targets[0]}-result')?.textContent.includes('current-generation-result')");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      window.nativeCurrentResult = document.getElementById('{{targets[0]}}-result');
                      window.nativeCurrentCall = document.getElementById('{{targets[0]}}-call');
                      window.nativeCurrentOwner = document.getElementById('{{owner.ElementId}}');
                      return !!window.nativeCurrentResult && !!window.nativeCurrentCall && !!window.nativeCurrentOwner;
                    })()
                    """));
                staleResult();
                staleRemoval();
                staleNavigation();
                progress.History.Add(Envelope(Result(0, "stale-source-notification")));
                model.Refresh();
                results[2] = Result(2, "current-generation-barrier");
                resultBodies[2] = ResultBody(2, "current-generation-barrier");
                replacementProgress.History.Add(Envelope(results[2]));
                await replacementModel.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('{targets[2]}-result')?.textContent.includes('current-generation-barrier')");
                for (var index = 0; index < calls.Length; index++)
                {
                    await AssertNativeToolPayloadAsync(browser, targets[index] + "-call", calls[index], callBodies[index]);
                    await AssertNativeToolPayloadAsync(browser, targets[index] + "-result", results[index], resultBodies[index]);
                }
                Assert.Equal("true", await browser.InvokeScript($$"""
                    window.nativeCurrentResult === document.getElementById('{{targets[0]}}-result') &&
                    window.nativeCurrentCall === document.getElementById('{{targets[0]}}-call') &&
                    window.nativeCurrentOwner === document.getElementById('{{owner.ElementId}}') &&
                    document.getElementById('history-navigation-state').getAttribute('data-history-generation') ===
                      '{{replacementModel.GenerationId}}' &&
                    !document.getElementById('chat-history-container').textContent.includes('stale-') &&
                    document.querySelectorAll('.chat-tool-call').length === 4 &&
                    document.querySelectorAll('.chat-tool-result').length === 3
                    """));
                Assert.Equal(replacementProgress.History.Count, replacementModel.HistoryMetadataVisits);
                Assert.Empty(errors);
                this.output.WriteLine("Reached: away/back complete current replay; real control rebind; retired prepared replace/remove/navigation and old-source notification cannot mutate current native nodes; current generation still publishes.");
            }
            catch (Exception exception)
            {
                primaryFailure = exception;
                throw;
            }
            finally
            {
                try
                {
                    window.Close();
                    model?.Dispose();
                    replacementModel?.Dispose();
                    if (model is not null) await model.HistoryProjectionSettled;
                    if (replacementModel is not null) await replacementModel.HistoryProjectionSettled;
                    browser.JavaScriptMessageReceived -= ReadError;
                }
                catch (Exception cleanupFailure) when (primaryFailure is not null)
                {
                    this.output.WriteLine($"Cleanup after primary failure: {cleanupFailure}");
                }
            }
        });

    private static async Task AssertNativeToolPayloadAsync(
        ControllableWebViewControl browser,
        string target,
        AIContent content,
        string expectedBody)
    {
        var options = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" };
        var inspector = JsonSerializer.Serialize(content, options);
        var readback = await browser.InvokeScript($$"""
            (() => {
              const element = document.getElementById({{JsonSerializer.Serialize(target)}});
              const actualDetails = ChatDomStream.read(element, 'data-details-target') ?? null;
              const actualFormattedText = element?.querySelector(':scope > pre')?.textContent ?? null;
              const clauses = {
                target: element !== null,
                inspector: actualDetails === {{JsonSerializer.Serialize(inspector)}},
                formattedBody: actualFormattedText === {{JsonSerializer.Serialize(expectedBody)}},
                inspectMarker: element?.hasAttribute('data-inspect-target') === true,
                copyMarker: element?.hasAttribute('data-copy-target') === true
              };
              return {
                call: {{JsonSerializer.Serialize(content is FunctionCallContent call ? call.CallId : ((FunctionResultContent)content).CallId)}},
                selector: {{JsonSerializer.Serialize(target)}},
                actualFormattedText, actualDetails, clauses,
                firstFailedClause: Object.keys(clauses).find(clause => !clauses[clause]) ?? null
              };
            })()
            """);
        using var document = JsonDocument.Parse(Assert.IsType<string>(readback));
        var root = document.RootElement;
        var facts = $"Native tool payload target={target}; content={inspector}; " +
            $"expected formatted text={JsonSerializer.Serialize(expectedBody)}; readback={readback}";
        Assert.True(root.ValueKind == JsonValueKind.Object,
            $"Expected a diagnostic object, got {root.ValueKind}. {facts}");
        Assert.True(
            root.TryGetProperty("call", out var callId) && callId.ValueKind == JsonValueKind.String &&
            root.TryGetProperty("selector", out var selector) && selector.ValueKind == JsonValueKind.String &&
            root.TryGetProperty("actualFormattedText", out var formattedText) &&
                formattedText.ValueKind is JsonValueKind.String or JsonValueKind.Null &&
            root.TryGetProperty("actualDetails", out var details) &&
                details.ValueKind is JsonValueKind.String or JsonValueKind.Null &&
            root.TryGetProperty("clauses", out var clauses) && clauses.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("firstFailedClause", out var firstFailedClause) &&
                firstFailedClause.ValueKind is JsonValueKind.String or JsonValueKind.Null,
            $"Incomplete diagnostic object. {facts}");
        foreach (var clause in new[] { "target", "inspector", "formattedBody", "inspectMarker", "copyMarker" })
            Assert.True(root.GetProperty("clauses").TryGetProperty(clause, out var value) &&
                value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                $"Missing or non-Boolean clause '{clause}'. {facts}");
        Assert.True(
            root.GetProperty("firstFailedClause").ValueKind == JsonValueKind.Null,
            $"Native tool payload mismatch. {facts}");
    }

    private static async Task WaitForNativeHistoryConditionAsync(
        ControllableWebViewControl browser,
        string condition)
    {
        var token = Guid.NewGuid().ToString("N");
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Readback(object? sender, string body)
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("type", out var type) &&
                type.GetString() == token) applied.TrySetResult();
        }
        browser.JavaScriptMessageReceived += Readback;
        try
        {
            await browser.InvokeScript($$"""
                (() => {
                  const observer = new MutationObserver(check);
                  function check() {
                    if (!({{condition}})) return;
                    observer.disconnect();
                    window.removeEventListener('scroll', check);
                    window.removeEventListener('resize', check);
                    window.chrome.webview.postMessage(JSON.stringify({type:{{JsonSerializer.Serialize(token)}}}));
                  }
                  observer.observe(document.body, {childList:true,subtree:true,attributes:true,characterData:true});
                  window.addEventListener('scroll', check, {passive:true});
                  window.addEventListener('resize', check, {passive:true});
                  check();
                  return true;
                })()
                """);
            await applied.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException error)
        {
            var geometry = await browser.InvokeScript("""
                JSON.stringify({
                  scroll:scrollY, height:innerHeight, extent:document.scrollingElement.scrollHeight,
                  navigation:document.getElementById('history-navigation-state')?.outerHTML,
                  retained:window.naturalReading && {
                    id:window.naturalReading.row.id, connected:window.naturalReading.row.isConnected,
                    top:window.naturalReading.row.getBoundingClientRect().top,
                    expectedTop:window.naturalReading.top,
                    pinned:window.naturalReading.row.hasAttribute('data-history-pinned')
                  },
                  tools:window.naturalTools && {
                    id:window.naturalTools.first.id, connected:window.naturalTools.first.isConnected,
                    open:window.naturalTools.group.open, otherOpen:window.naturalTools.other.open,
                    preConnected:window.naturalTools.pre?.isConnected,
                    top:window.naturalTools.pre?.getBoundingClientRect().top,
                    expectedTop:window.naturalTools.top,
                    row:window.naturalTools.first.closest('[data-history-offset]')?.dataset,
                    focused:document.activeElement === window.naturalTools.pre,
                    collapsed:getSelection().isCollapsed,
                    anchor:getSelection().anchorNode === window.naturalTools.text,
                    anchorOffset:getSelection().anchorOffset,
                    focus:getSelection().focusNode === window.naturalTools.text,
                    focusOffset:getSelection().focusOffset
                  },
                  visible:[...document.querySelectorAll('#chat-history-container [data-history-index]')]
                    .filter(row => row.getBoundingClientRect().bottom > 0 && row.getBoundingClientRect().top < innerHeight)
                    .slice(0,8).map(row => ({id:row.id, index:row.dataset.historyIndex,
                      top:row.getBoundingClientRect().top, height:row.getBoundingClientRect().height}))
                })
                """);
            throw new TimeoutException($"Native history condition did not settle: {condition}. Geometry: {geometry}", error);
        }
        finally { browser.JavaScriptMessageReceived -= Readback; }
    }

    [Fact]
    public Task VirtualHistory_StraddlingNarrations_RetireInsideSuffixResultsInBothDirections()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var history = new ObservableCollection<AgentChatHistoryItem>(
                Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
                { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
            history.Add(TextItem("before owner;") with { AssistantRunId = "active" });
            history.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "completed",
                Contents = [new TextContent("owner prose;"), new FunctionCallContent("first", "read"),
                    new FunctionCallContent("second", "write")] });
            history.Add(TextItem("after owner;") with { AssistantRunId = "active" });
            var active = new AgentChatRunningItem { AssistantRunId = "active" };
            active.Items.Add(TextItem("live narration;"));
            var running = new ObservableCollection<AgentChatRunningItem> { active };
            using var model = CreateModel(web, history, running);
            try
            {
                await model.HistoryLoaded;
                var results = Enumerable.Range(0, 2).Select(index => new FunctionResultContent(
                    index == 0 ? "first" : "second", new Dictionary<string, object?>
                    { ["marker"] = $"payload-{index} <tag> & \"quoted\";", ["number"] = 17, ["flag"] = true })).ToArray();
                string Target(int index) => $"history-2001-1-tool-{index}";
                string Body(int index) => $"marker: payload-{index} <tag> & \"quoted\";\nnumber: 17\nflag  : True";
                for (var index = 0; index < results.Length; index++)
                {
                    history.Add(new() { Role = ChatRole.Tool, AssistantRunId = "completed", Contents = [results[index]] });
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(web, $"document.getElementById('{Target(index)}-result') !== null");
                    await AssertNativeToolPayloadAsync(web, Target(index) + "-result", results[index], Body(index));
                }
                Assert.Equal("true", await web.InvokeScript("""
                    (() => {
                      document.querySelectorAll('#chat-history-container details').forEach(node => node.open = true);
                      document.getElementById('history-2001-1-tool-1-call').querySelector(':scope > summary').click();
                      document.getElementById('history-2001-1-tool-0-result').querySelector(':scope > summary').click();
                      return document.getElementById('history-2001-1-tool-0-call').open &&
                        !document.getElementById('history-2001-1-tool-1-call').open &&
                        !document.getElementById('history-2001-1-tool-0-result').open;
                    })()
                    """));
                foreach (var suppressed in new[] { false, true, false })
                {
                    if (suppressed) running.Add(active); else running.Remove(active);
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(web, suppressed
                        ? "document.getElementById('history-2001-1-tool-1-result') !== null && !document.getElementById('history-2004')"
                        : "document.getElementById('history-2004-0') !== null && !document.getElementById('history-2001-1-tool-1-result')");
                    for (var index = 0; index < results.Length; index++)
                        await AssertNativeToolPayloadAsync(web,
                            suppressed ? Target(index) + "-result" : $"history-{2003 + index}-0", results[index], Body(index));
                    Assert.Equal("true", await web.InvokeScript($$"""
                        (() => {
                          const root = document.getElementById('chat-history-container');
                          const ids = Array.from(root.querySelectorAll('[id]'), node => node.id);
                          const owner = document.getElementById('history-2001');
                          return ids.length === new Set(ids).size &&
                            root.querySelectorAll('.chat-tool-result').length === {{(suppressed ? 2 : 0)}} &&
                            document.getElementById('history-2001-1-tool-0-call').open &&
                            !document.getElementById('history-2001-1-tool-1-call').open &&
                            {{(suppressed
                                ? "!document.getElementById('history-2000') && !document.getElementById('history-2002')"
                                : "!owner.textContent.includes('payload-') && " +
                                  "(document.getElementById('history-2000').compareDocumentPosition(owner) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0 && " +
                                  "(owner.compareDocumentPosition(document.getElementById('history-2002')) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0 && " +
                                  "(document.getElementById('history-2002').compareDocumentPosition(document.getElementById('history-2003')) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0 && " +
                                  "(document.getElementById('history-2003').compareDocumentPosition(document.getElementById('history-2004')) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0")}};
                        })()
                        """));
                }
                await model.NavigateHistoryAsync(0);
                await model.NavigateHistoryAsync(2004);
                await WaitForNativeHistoryConditionAsync(web, "document.getElementById('history-2004-0') !== null");
                for (var index = 0; index < results.Length; index++)
                    await AssertNativeToolPayloadAsync(web, $"history-{2003 + index}-0", results[index], Body(index));
                model.Dispose();
                await model.HistoryProjectionSettled;
                history.Add(TextItem("retired-straddling;"));
                Assert.Equal("true", await web.InvokeScript(
                    "!document.getElementById('chat-history-container').textContent.includes('retired-straddling;')"));
                this.output.WriteLine($"NATIVE1764-STRADDLING host={Environment.ProcessId}; assembly={typeof(ChatOutputBrowserIntegrationTests).Assembly.Location}; " +
                    "two separately delivered typed results, two narration barriers, inside-suffix retirement/reinjection, exact standalone order, asymmetric native call toggles, replay and disposal reached.");
            }
            finally { model.Dispose(); await model.HistoryProjectionSettled; window.Close(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualRunning_ChangedCallCorrelation_RetainsNativeOwnersAndState(bool inline)
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            string Payload(int index) => string.Join("\n",
                Enumerable.Range(0, 80).Select(line => $"correlation result {index}; complete line {line:D3};"));
            var manager = new AgentRunningItems(new());
            var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant,
                AssistantRunId = inline ? null : "correlation-native",
                Contents = inline
                    ? [new FunctionCallContent("call-0", "tool-0"), new FunctionResultContent("call-0", Payload(0)),
                        new FunctionCallContent("call-1", "tool-1"), new FunctionResultContent("call-1", Payload(1))]
                    : [new FunctionCallContent("shared", "tool-0")] });
            run.AssistantRunId = inline ? null : "correlation-native";
            if (!inline)
                for (var index = 0; index < 3; index++)
                {
                    if (index != 0) run.Items.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run.AssistantRunId,
                        Contents = [new FunctionCallContent("shared", $"tool-{index}")] });
                    run.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = run.AssistantRunId,
                        Contents = [new FunctionResultContent("shared", Payload(index))] });
                }
            progress.RunningItems.Add(run);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            var errors = new List<string>();
            void ReadError(object? sender, string body)
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("type", out var type) &&
                    type.GetString() is "error" or "commandFailed") errors.Add(body);
            }
            browser.JavaScriptMessageReceived += ReadError;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control));
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                var running = Assert.Single(model.RunningModels);
                var owner = running.MessageSlots[inline ? 0 : 4].Model;
                var protectedOwner = running.MessageSlots[0].Model;
                var protectedId = inline ? owner.ElementId + "-tool-token-3" :
                    ChatOutputHtmlRenderer.ContentId(protectedOwner.ElementId, 0);
                var changedId = inline ? owner.ElementId + "-tool-token-1" :
                    ChatOutputHtmlRenderer.ContentId(owner.ElementId, 0);
                var middleId = inline ? protectedId :
                    ChatOutputHtmlRenderer.ContentId(running.MessageSlots[2].Model.ElementId, 0);
                var owners = running.MessageSlots.Select(slot => slot.Model).ToArray();
                var passes = owners.Select(item => item.RenderPasses).ToArray();
                var renders = owners.Select(item => item.ToolBindingRenderCount).ToArray();
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{protectedId}-result') !== null");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const call = document.getElementById('{{protectedId}}-call');
                      const result = document.getElementById('{{protectedId}}-result');
                      const pair = call.closest('details.chat-tool-group-item');
                      const group = pair.closest('details.chat-tool-group, details.chat-tool-group-wrapper');
                      if (group) group.open = true;
                      pair.open = true; call.open = false; result.open = true;
                      const summary = call.querySelector(':scope > summary');
                      const body = result.querySelector(':scope > .chat-collapsible-body');
                      body.style.height = '32px'; body.style.maxHeight = '32px'; body.style.overflow = 'auto';
                      summary.tabIndex = 0; summary.focus();
                      const text = document.createTreeWalker(body, NodeFilter.SHOW_TEXT).nextNode();
                      if (!text || text.length < 18) return false;
                      getSelection().setBaseAndExtent(text, 18, text, 2); body.scrollTop = 71;
                      window.correlationNative = {call, result, pair, group, summary, body, text, scroll: body.scrollTop,
                        middle: document.getElementById('{{middleId}}-result'),
                        changedCall: document.getElementById('{{changedId}}-call'), disconnected: 0};
                      window.correlationNativeObserver = new MutationObserver(records => records.forEach(record =>
                        record.removedNodes.forEach(node => {
                          const old = window.correlationNative;
                          if ([pair, call, result, summary, body, old.middle, old.changedCall]
                            .some(owner => (node === owner || node.contains(owner)) && !owner.isConnected)) old.disconnected++;
                        })));
                      window.correlationNativeObserver.observe(document.getElementById('running-items-container'),
                        { childList: true, subtree: true });
                      return document.activeElement === summary && body.scrollTop > 0;
                    })()
                    """));
                for (var step = 0; step < 4; step++)
                {
                    var away = step % 2 == 0;
                    manager.ApplyDeltas(run, new(step, step + 1,
                        [new(new(inline ? 1 : 5), RunningMessageChangeKind.Replace, inline ? 0 : 4, -1, null,
                            [new(new(1), RunningContentChangeKind.Replace, 0, new FunctionCallContent(
                                inline ? away ? "call-1" : "call-0" : away ? "other" : "shared",
                                inline ? "tool-0" : "tool-2"))], IsContentDelta: true)]));
                    await model.DrainHistoryAsync();
                    var changedCondition = inline
                        ? $"document.getElementById('{changedId}-result')?.textContent.includes('correlation result {(away ? 1 : 0)};')"
                        : $"document.getElementById('{middleId}-result')?.textContent.includes('correlation result {(away ? 2 : 1)};') && " +
                            (away ? $"!document.getElementById('{changedId}-result')" : $"!!document.getElementById('{changedId}-result')");
                    await WaitForNativeHistoryConditionAsync(browser, changedCondition);
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const old = window.correlationNative, ids = Array.from(
                            document.querySelectorAll('#running-items-container [id]'), node => node.id);
                          return old.call === document.getElementById('{{protectedId}}-call') &&
                            old.result === document.getElementById('{{protectedId}}-result') &&
                            old.pair === old.call.closest('details.chat-tool-group-item') &&
                            old.group === old.pair.closest('details.chat-tool-group, details.chat-tool-group-wrapper') &&
                            old.middle === document.getElementById('{{middleId}}-result') &&
                            old.changedCall === document.getElementById('{{changedId}}-call') &&
                            old.summary === old.call.querySelector(':scope > summary') &&
                            old.body === old.result.querySelector(':scope > .chat-collapsible-body') &&
                            old.pair.open && !old.call.open && old.result.open &&
                            document.activeElement === old.summary && old.body.scrollTop === old.scroll &&
                            getSelection().anchorNode === old.text && getSelection().anchorOffset === 18 &&
                            getSelection().focusNode === old.text && getSelection().focusOffset === 2 &&
                            old.disconnected === 0 && ids.length === new Set(ids).size;
                        })()
                        """));
                    for (var index = 0; index < owners.Length; index++)
                    {
                        Assert.Equal(passes[index], owners[index].RenderPasses);
                        Assert.Equal(renders[index], owners[index].ToolBindingRenderCount);
                    }
                    Assert.Empty(errors);
                }
            }
            finally
            {
                await browser.InvokeScript("window.correlationNativeObserver?.disconnect()");
                browser.JavaScriptMessageReceived -= ReadError;
                window.Close();
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
            }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task VirtualHistory_VisibleTailOutsidePinnedWindow_PreservesNativeIdentitySelectionAndNavigation(
        bool sharedGroup, bool unrelatedRoots)
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var history = new ObservableCollection<AgentChatHistoryItem>
            {
                new() { Role = ChatRole.Assistant, AssistantRunId = "completed",
                    Contents = Enumerable.Range(0, 128).Select(index => (AIContent)new FunctionCallContent(
                        $"pinned-{index}", "read", new Dictionary<string, object?> { ["path"] = $"file-{index};" })).ToArray() },
            };
            foreach (var index in Enumerable.Range(0, 2200))
                history.Add(sharedGroup
                    ? new() { Role = ChatRole.Assistant, AssistantRunId = "completed",
                        Contents = [new FunctionCallContent($"prefix-{index}", "read")] }
                    : TextItem($"prefix-{index};") with { Role = ChatRole.User });
            var running = new ObservableCollection<AgentChatRunningItem>();
            using var model = CreateModel(web, history, running);
            try
            {
                await model.HistoryLoaded;
                await model.NavigateHistoryAsync(0);
                await WaitForNativeHistoryConditionAsync(web, "document.getElementById('history-0-127-call') !== null");
                Assert.Equal("true", await web.InvokeScript("""
                    (() => {
                      const owner = document.getElementById('history-0');
                      for (let node = owner; node; node = node.parentElement) {
                        if (node.matches('details')) node.open = true;
                      }
                      owner.querySelectorAll('details').forEach(node => node.open = true);
                      window.pinnedOwner = owner;
                      window.pinnedCall = document.getElementById('history-0-0-call');
                      window.pinnedFocus = window.pinnedCall.querySelector(':scope > summary');
                      window.pinnedFocus.tabIndex = 0;
                      window.pinnedFocus.focus();
                      const range = document.createRange();
                      range.selectNodeContents(window.pinnedCall.querySelector('pre'));
                      window.getSelection().removeAllRanges();
                      window.getSelection().addRange(range);
                      window.pinnedSelection = window.getSelection().toString();
                      // Compare the resolved box, not a viewport-relative rectangle whose height
                      // can lose precision when the same retained call is far from the scroll origin.
                      window.readPinnedBox = node => {
                        const style = getComputedStyle(node);
                        return JSON.stringify([style.boxSizing, style.width, style.height,
                          style.paddingBlockStart, style.paddingBlockEnd, style.paddingInlineStart, style.paddingInlineEnd,
                          style.borderBlockStartWidth, style.borderBlockEndWidth, style.borderInlineStartWidth,
                          style.borderInlineEndWidth, style.transform, node.currentCSSZoom, visualViewport.scale]);
                      };
                      window.pinnedGeometry = window.readPinnedBox(window.pinnedCall);
                      return window.pinnedSelection === 'path: file-0;' &&
                        window.pinnedCall.getBoundingClientRect().height > 0;
                    })()
                    """));
                for (var index = 0; index < 4; index++)
                {
                    if (unrelatedRoots)
                    {
                        foreach (var run in new string?[] { null, "absent-from-history" })
                        {
                            var root = new AgentChatRunningItem { AssistantRunId = run };
                            root.Items.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run,
                                Contents = [new FunctionCallContent($"unrelated-{index}", "write")] });
                            running.Add(root);
                            await model.DrainHistoryAsync();
                            await WaitForNativeHistoryConditionAsync(web,
                                "document.querySelector('#running-items-container .chat-tool-call') !== null");
                            Assert.Equal("true", await web.InvokeScript(
                                "window.pinnedOwner === document.getElementById('history-0') && " +
                                "window.pinnedCall === document.getElementById('history-0-0-call') && " +
                                "document.activeElement === window.pinnedFocus && " +
                                "window.getSelection().toString() === window.pinnedSelection"));
                            running.Remove(root);
                            await model.DrainHistoryAsync();
                            await WaitForNativeHistoryConditionAsync(web,
                                "document.querySelector('#running-items-container .chat-tool-call') === null");
                        }
                    }
                    history.Add(sharedGroup
                        ? new() { Role = ChatRole.Assistant, AssistantRunId = "completed",
                            Contents = [new FunctionCallContent($"visible-pinned-tail-{index};", "read",
                                new Dictionary<string, object?> { ["path"] = $"visible-pinned-tail-{index};" })] }
                        : TextItem($"visible-pinned-tail-{index};") with { Role = ChatRole.User });
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(web,
                        $"document.getElementById('history-navigation-state')?.getAttribute('data-history-count') === '{history.Count}'");
                    await web.EndBatchAsync();
                    await WaitForFrameSyncAsync(web);
                    Assert.Equal("true", await web.InvokeScript($$"""
                        window.pinnedOwner === document.getElementById('history-0') &&
                        window.pinnedCall === document.getElementById('history-0-0-call') &&
                        document.activeElement === window.pinnedFocus &&
                        window.getSelection().toString() === window.pinnedSelection &&
                        window.readPinnedBox(window.pinnedCall) === window.pinnedGeometry &&
                        document.querySelectorAll('#chat-history-container .chat-tool-call').length === {{(sharedGroup ? 327 : 128)}} &&
                        !document.getElementById('chat-history-container').textContent.includes('visible-pinned-tail-')
                        """));
                    if (sharedGroup)
                        Assert.Equal("true", await web.InvokeScript($$"""
                            (() => {
                              const summary = document.getElementById('tool-group-0-summary');
                              return summary.getAttribute('data-segment-call-count') === '{{2329 + index}}' &&
                                summary.getAttribute('data-segment-tool-names') === '["read"]' &&
                                summary.querySelector('.tool-count-badge').textContent === '{{2329 + index}} calls' &&
                                summary.querySelector('.tool-name').textContent === 'read';
                            })()
                            """));
                }
                if (unrelatedRoots)
                {
                    var related = new AgentChatRunningItem { AssistantRunId = "completed" };
                    running.Add(related);
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(web, "document.getElementById('history-0') === null");
                    running.Remove(related);
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(web, "document.getElementById('history-0-127-call') !== null");
                    await AssertNativeToolPayloadAsync(web, "history-0-0-call",
                        new FunctionCallContent("pinned-0", "read",
                            new Dictionary<string, object?> { ["path"] = "file-0;" }), "path: file-0;");
                }
                Assert.Equal(history.Count - 1, await model.FindHistoryAsync("visible-pinned-tail-3;", 0));
                await WaitForNativeHistoryConditionAsync(web,
                    "document.getElementById('chat-history-container').textContent.includes('visible-pinned-tail-3;')");
                history.Add(TextItem("visible-in-current-tail;") with { Role = ChatRole.User });
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(web,
                    "document.getElementById('chat-history-container').textContent.includes('visible-in-current-tail;')");
                await model.NavigateHistoryAsync(0);
                await WaitForNativeHistoryConditionAsync(web, "document.getElementById('history-0-127-call') !== null");
                for (var index = 0; index < 128; index++)
                    await AssertNativeToolPayloadAsync(web, $"history-0-{index}-call",
                        new FunctionCallContent($"pinned-{index}", "read",
                            new Dictionary<string, object?> { ["path"] = $"file-{index};" }), $"path: file-{index};");
                model.Dispose();
                await model.HistoryProjectionSettled;
                history.Add(TextItem("retired-pinned-tail;"));
                Assert.Equal("true", await web.InvokeScript(
                    "!document.getElementById('chat-history-container').textContent.includes('retired-pinned-tail;')"));
                this.output.WriteLine($"NATIVE1775-1786 host={Environment.ProcessId}; assembly={typeof(ChatOutputBrowserIntegrationTests).Assembly.Location}; " +
                    $"sharedGroup={sharedGroup}; unrelatedRoots={unrelatedRoots}; " +
                    "128-call pinned window, separately drained visible outside appends, stable owner/call identity, selection/focus/geometry, navigation/search/current-tail/complete replay and retirement reached.");
            }
            finally { model.Dispose(); await model.HistoryProjectionSettled; window.Close(); }
        });

    [Fact]
    public Task RetainedBridge_PreparedPatchAndMove_PreserveNativeOwnersAndInteractionState()
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            var errors = new List<string>();
            void ReadBridgeError(object? sender, string body)
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("type", out var type) &&
                    (type.GetString() == "error" || type.GetString() == "commandFailed" &&
                        document.RootElement.GetProperty("path").GetString() != "bridge-missing"))
                    errors.Add(body);
            }
            browser.JavaScriptMessageReceived += ReadBridgeError;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(control));
                await model.HistoryLoaded;
                var generation = model.GenerationId;
                control.UpdateContent("running-items-container", ChatOutputUpdateLocation.Append, $$"""
                    <div id="bridge-source">
                      <details id="bridge-pair" data-chat-occurrence="pair" data-chat-generation="{{generation}}" open>
                        <summary>tool</summary><button id="bridge-focus">focus</button>
                        <span id="bridge-selection">preserve selection endpoints</span>
                        <pre id="bridge-scroll" style="width:40px;height:20px;overflow:auto">long horizontal content to retain scroll
                    second line
                    third line</pre>
                        <details class="chat-tool-result" id="bridge-result" data-chat-occurrence="result"
                            data-chat-generation="{{generation}}" data-chat-payload-revision="0">
                          <summary>old summary</summary><pre class="chat-collapsible-body">old body</pre>
                        </details>
                      </details>
                    </div>
                    <div id="bridge-destination" data-chat-occurrence="destination" data-chat-generation="{{generation}}">
                      <span id="bridge-before" data-chat-occurrence="before" data-chat-generation="{{generation}}">following</span>
                    </div>
                    """);
                await WaitForNativeHistoryConditionAsync(browser, "document.getElementById('bridge-result') !== null");
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      window.bridgePair = document.getElementById('bridge-pair');
                      window.bridgeResult = document.getElementById('bridge-result');
                      window.bridgeSummary = bridgeResult.querySelector(':scope > summary');
                      window.bridgeBody = bridgeResult.querySelector(':scope > pre');
                      window.bridgeFocus = document.getElementById('bridge-focus');
                      bridgeFocus.focus();
                      window.bridgeText = document.getElementById('bridge-selection').firstChild;
                      getSelection().setBaseAndExtent(bridgeText, 18, bridgeText, 2);
                      window.bridgeScroll = document.getElementById('bridge-scroll');
                      bridgeScroll.scrollLeft = 17; bridgeScroll.scrollTop = 9;
                      window.bridgeScrollPosition = [bridgeScroll.scrollLeft, bridgeScroll.scrollTop];
                      window.bridgeMutations = 0;
                      window.bridgeObserver = new MutationObserver(records => bridgeMutations += records.length);
                      bridgeObserver.observe(bridgeResult, { attributes: true, childList: true, subtree: true, characterData: true });
                      return bridgePair.open && !bridgeResult.open && document.activeElement === bridgeFocus &&
                        getSelection().anchorNode === bridgeText && getSelection().anchorOffset === 18 &&
                        getSelection().focusNode === bridgeText && getSelection().focusOffset === 2;
                    })()
                    """));
                var payload = "complete <tag> & \"quoted\"; " + new string('x', 8192);
                var inspector = JsonSerializer.Serialize(new { full = payload, number = 9007199254740993L });
                var patch = new ChatOutputToolContentPatch("bridge-result", "result", 1, "new summary",
                    "<span>" + System.Net.WebUtility.HtmlEncode(payload) + "</span>", inspector);
                control.PreparePatchToolContent(patch)();
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('bridge-result')?.querySelector(':scope > pre')?.textContent === {JsonSerializer.Serialize(payload)}");
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      bridgeMutations = 0;
                      return document.activeElement === bridgeFocus &&
                        getSelection().anchorNode === bridgeText && getSelection().anchorOffset === 18 &&
                        getSelection().focusNode === bridgeText && getSelection().focusOffset === 2;
                    })()
                    """));
                control.PatchToolContent(patch with { BodyHtml = "duplicate must not apply" });
                control.PatchToolContent(patch with { Occurrence = "retired", Revision = 2, BodyHtml = "retired must not apply" });
                browser.PostMessageToJavaScript(ChatOutputBrowserCommands.PatchToolContent(
                    patch with { Revision = 2, BodyHtml = "old generation must not apply" }, "retired-generation"));
                control.PrepareMoveContent(new("bridge-pair", "pair", "bridge-destination", "destination",
                    "bridge-before", "before"))();
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.getElementById('bridge-pair')?.parentElement.id === 'bridge-destination'");
                var nativeState = await browser.InvokeScript($$"""
                    (() => {
                      const result = document.getElementById('bridge-result');
                      const selection = getSelection();
                      return JSON.stringify({ checks: {
                        pair: document.getElementById('bridge-pair') === bridgePair && bridgePair.isConnected,
                        result: result === bridgeResult,
                        summary: result.querySelector(':scope > summary') === bridgeSummary,
                        body: result.querySelector(':scope > pre') === bridgeBody,
                        expansion: !result.open && bridgePair.open,
                        payload: bridgeBody.textContent === {{JsonSerializer.Serialize(payload)}},
                        inspector: ChatDomStream.read(result, 'data-details-target') === {{JsonSerializer.Serialize(inspector)}},
                        revision: result.getAttribute('data-chat-payload-revision') === '1',
                        focus: document.activeElement === bridgeFocus,
                        anchor: selection.anchorNode === bridgeText && selection.anchorOffset === 18,
                        selectionFocus: selection.focusNode === bridgeText && selection.focusOffset === 2,
                        scrollX: bridgeScroll.scrollLeft === bridgeScrollPosition[0],
                        scrollY: bridgeScroll.scrollTop === bridgeScrollPosition[1],
                        order: bridgePair.nextElementSibling.id === 'bridge-before',
                        noDuplicateMutations: bridgeMutations === 0
                      }, observed: {
                        focus: document.activeElement.id,
                        anchor: selection.anchorOffset, selectionFocus: selection.focusOffset,
                        scroll: [bridgeScroll.scrollLeft, bridgeScroll.scrollTop],
                        originalScroll: bridgeScrollPosition, mutations: bridgeMutations,
                        moveBeforeSupported: typeof document.getElementById('bridge-destination').moveBefore === 'function'
                      } });
                    })()
                    """);
                using var encodedState = JsonDocument.Parse(nativeState!);
                using var state = JsonDocument.Parse(encodedState.RootElement.GetString()!);
                foreach (var check in state.RootElement.GetProperty("checks").EnumerateObject())
                    Assert.True(check.Value.GetBoolean(), $"{check.Name}: {state.RootElement.GetRawText()}");
                var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void ObserveFailure(object? sender, string body)
                {
                    using var document = JsonDocument.Parse(body);
                    if (document.RootElement.TryGetProperty("type", out var type) && type.GetString() == "commandFailed" &&
                        document.RootElement.GetProperty("path").GetString() == "bridge-missing")
                        failed.TrySetResult();
                }
                browser.JavaScriptMessageReceived += ObserveFailure;
                try
                {
                    control.PatchToolContent(patch with { Path = "bridge-missing" });
                    await failed.Task.WaitAsync(TestContext.Current.CancellationToken);
                }
                finally { browser.JavaScriptMessageReceived -= ObserveFailure; }
                Assert.Empty(errors);
            }
            finally
            {
                browser.JavaScriptMessageReceived -= ReadBridgeError;
                if (model is not null)
                {
                    await browser.InvokeScript("window.bridgeObserver?.disconnect()");
                    model.Dispose();
                    await model.HistoryProjectionSettled;
                }
                window.Close();
            }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ActualRunning_MessageReorder_PreservesNativeOwnersAndChronology(bool tagged, bool within)
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            var runId = tagged ? "reorder-native-run" : null;
            AgentChatHistoryItem Call(int index) => new() { Role = ChatRole.Assistant, AssistantRunId = runId,
                Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}",
                    new Dictionary<string, object?> { ["payload"] = $"retained argument {index}; horizontal selection;" })] };
            var manager = new AgentRunningItems(new());
            var running = manager.Create(Call(0), Call(1), Call(2),
                new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = runId,
                    Contents = [new TextContent("chronological native narration;")] },
                Call(3), Call(4), new AgentChatHistoryItem { Role = ChatRole.User,
                    Contents = [new TextContent("unaffected native boundary;")] }, Call(5), Call(6));
            running.AssistantRunId = runId;
            progress.RunningItems.Add(running);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control)!;
            var bridgeErrors = new List<string>();
            void ReadReorderError(object? sender, string body)
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.TryGetProperty("type", out var type) &&
                    type.GetString() is "error" or "commandFailed") bridgeErrors.Add(body);
            }
            browser.JavaScriptMessageReceived += ReadReorderError;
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
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control));
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                var slots = Assert.Single(model.RunningModels).MessageSlots;
                var original = slots.ToArray();
                var first = Assert.IsType<ToolCallGroupHtmlModel>(original[0].Group);
                var second = Assert.IsType<ToolCallGroupHtmlModel>(original[4].Group);
                var untouched = Assert.IsType<ToolCallGroupHtmlModel>(original[7].Group);
                var callIdBySlot = original.Select((slot, index) => (slot, index))
                    .Where(item => item.slot.Model.IsToolCallOnly)
                    .ToDictionary(item => item.slot, item => !tagged && item.index != 2
                        ? item.slot.Model.ElementId + "-tool-token-1-call"
                        : ChatOutputHtmlRenderer.ContentId(item.slot.Model.ElementId, 0) + "-call");
                var callIds = original.Where(callIdBySlot.ContainsKey).Select(slot => callIdBySlot[slot]).ToArray();
                var movedId = callIds[within ? 0 : 2];
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{callIds[^1]}') !== null");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const root = document.getElementById('{{first.GroupId}}').parentElement;
                      root.querySelectorAll('details').forEach(node => node.open = true);
                      const calls = {{JsonSerializer.Serialize(callIds)}}.map(id => document.getElementById(id));
                      const call = document.getElementById('{{movedId}}');
                      call.open = false;
                      const summary = call.querySelector(':scope > summary');
                      const body = call.querySelector(':scope > pre');
                      summary.tabIndex = 0; summary.focus();
                      const walker = document.createTreeWalker(body, NodeFilter.SHOW_TEXT);
                      let text;
                      while ((text = walker.nextNode()) && text.length < 20) {}
                      if (!text) return false;
                      getSelection().setBaseAndExtent(text, 18, text, 2);
                      body.style.width = '40px'; body.style.overflow = 'auto'; body.scrollLeft = 13;
                      window.reorderNative = { root, calls, pairs: calls.map(node => node.closest('details.chat-tool-group-item')),
                        groups: ['{{first.GroupId}}', '{{second.GroupId}}', '{{untouched.GroupId}}']
                          .map(id => document.getElementById(id)),
                        disclosures: ['{{ChatOutputHtmlRenderer.ToolGroupDetailsId(first.GroupId)}}',
                          '{{ChatOutputHtmlRenderer.ToolGroupDetailsId(second.GroupId)}}',
                          '{{ChatOutputHtmlRenderer.ToolGroupDetailsId(untouched.GroupId)}}']
                          .map(id => document.getElementById(id)),
                        call, summary, body, text, scroll: body.scrollLeft, errors: 0 };
                      window.reorderObserver = new MutationObserver(() => {
                        const old = window.reorderNative;
                        if (![...old.calls, ...old.pairs, ...old.groups, ...old.disclosures, old.body, old.summary]
                            .every(node => node.isConnected)) old.errors++;
                      });
                      window.reorderObserver.observe(root, { childList: true, subtree: true });
                      window.reorderCommands = [];
                      const receive = window.hostBridge.receiveMessage;
                      window.reorderReceive = receive;
                      const describe = node => node && ({ id: node.id, connected: node.isConnected,
                        parent: node.parentElement?.id, occurrence: node.getAttribute('data-chat-occurrence'),
                        generation: node.getAttribute('data-chat-generation') });
                      window.hostBridge.receiveMessage = function(payload) {
                        const command = typeof payload === 'string' ? JSON.parse(payload) : payload;
                        const record = { index: window.reorderCommands.length, type: command.type,
                          path: command.path, location: command.location, occurrence: command.occurrence,
                          generation: command.generation, destination: command.destination,
                          destinationOccurrence: command.destinationOccurrence, before: command.before,
                          beforeOccurrence: command.beforeOccurrence,
                          target: describe(document.getElementById(command.path)),
                          destinationNode: describe(document.getElementById(command.destination)),
                          beforeNode: describe(document.getElementById(command.before)) };
                        window.reorderCommands.push(record);
                        const result = receive.call(this, payload);
                        record.after = describe(document.getElementById(command.path));
                        return result;
                      };
                      const send = window.chrome.webview.postMessage;
                      window.reorderPost = send;
                      window.reorderFailures = [];
                      window.chrome.webview.postMessage = function(payload) {
                        const message = typeof payload === 'string' ? JSON.parse(payload) : payload;
                        if (message.type === 'error' || message.type === 'commandFailed') {
                          const old = window.reorderNative;
                          window.reorderFailures.push({ message, command: window.reorderCommands.at(-1),
                            savedConnected: [...old.calls, ...old.groups, old.body, old.summary].map(node => node.isConnected),
                            focusIsSaved: document.activeElement === old.summary,
                            scroll: old.body.scrollLeft, anchorIsSaved: getSelection().anchorNode === old.text,
                            anchorOffset: getSelection().anchorOffset,
                            focusIsSavedText: getSelection().focusNode === old.text,
                            focusOffset: getSelection().focusOffset });
                        }
                        return send.call(this, payload);
                      };
                      const old = window.reorderNative;
                      return document.activeElement === summary && body.scrollLeft > 0 && !call.open &&
                        old.disclosures.every(node => node.tagName === 'DETAILS' && node.open) &&
                        calls.every((node, index) => node?.textContent.includes(`retained argument ${index};`) &&
                          root.querySelectorAll(`[id="${node.id}"]`).length === 1) &&
                        root.querySelectorAll('.chat-tool-call').length === 7;
                    })()
                    """));
                RenderSlot? insertedCallSlot = null;
                string? insertedCallId = null;
                var genericCall = Assert.IsType<FunctionCallContent>(Assert.Single(Call(7).Contents));
                var genericResult = new FunctionResultContent("call-7", "general retained native result;");
                var genericCallId = original[0].Model.ElementId + "-tool-token-3-call";
                for (var step = 0; step < 12; step++)
                {
                    var away = step % 2 == 0;
                    string? barrierId = null;
                    var inserted = step is 4 or 6 or 10;
                    var change = step < 4
                        ? new RunningMessageDelta(new(within ? 1 : 3), RunningMessageChangeKind.Move,
                            within ? (away ? 2 : 0) : (away ? 5 : 2),
                            within ? (away ? 0 : 2) : (away ? 2 : 5), null, [])
                        : inserted
                            ? new RunningMessageDelta(new(10 + (step - 4) / 2), RunningMessageChangeKind.Append, 2, -1,
                                new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = runId,
                                    Contents = [new TextContent("inserted native chronological narration;")] }, [])
                            : new RunningMessageDelta(new(10 + (step - 4) / 2), RunningMessageChangeKind.Remove, 2, -1, null, []);
                    if (step is 5 or 7) barrierId = slots[2].Model.ElementId;
                    var insertionIndex = within ? 0 : 2;
                    var appendedCall = Call(7);
                    var appendedResult = new FunctionResultContent("call-7", "inserted native result;");
                    IReadOnlyList<RunningMessageDelta> changes = step == 10
                        ? [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                            [new(new(2), RunningContentChangeKind.Append, 1, new TextContent("general earlier-member narration;")),
                             new(new(3), RunningContentChangeKind.Append, 2, genericCall),
                             new(new(4), RunningContentChangeKind.Append, 3, genericResult)], IsContentDelta: true)]
                        : step == 11
                            ? [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                                [new(new(4), RunningContentChangeKind.Remove, 3, null),
                                 new(new(3), RunningContentChangeKind.Remove, 2, null),
                                 new(new(2), RunningContentChangeKind.Remove, 1, null)], IsContentDelta: true)]
                        : step == 8
                        ? [new(new(12), RunningMessageChangeKind.Append, insertionIndex, -1, appendedCall, []),
                           new(new(13), RunningMessageChangeKind.Append, insertionIndex + 1, -1,
                               new AgentChatHistoryItem { Role = ChatRole.Tool, AssistantRunId = runId,
                                   Contents = [appendedResult] }, [])]
                        : step == 9
                            ? [new(new(13), RunningMessageChangeKind.Remove, insertionIndex + 1, -1, null, []),
                               new(new(12), RunningMessageChangeKind.Remove, insertionIndex, -1, null, [])]
                            : [change];
                    manager.ApplyDeltas(running, new(step, step + 1, changes));
                    await model.DrainHistoryAsync();
                    if (step is 4 or 6) barrierId = slots[2].Model.ElementId;
                    if (step >= 10) barrierId = original[0].Model.ElementId + "-content-token-2";
                    if (step == 8)
                    {
                        insertedCallSlot = slots[insertionIndex];
                        insertedCallId = insertedCallSlot.Model.ElementId + "-tool-token-1-call";
                        callIdBySlot.Add(insertedCallSlot, insertedCallId);
                    }
                    else if (step == 9) callIdBySlot.Remove(insertedCallSlot!);
                    var expectedIds = slots.Where(callIdBySlot.ContainsKey).SelectMany(slot =>
                        step == 10 && ReferenceEquals(slot, original[0])
                            ? new[] { callIdBySlot[slot], genericCallId } : [callIdBySlot[slot]]);
                    var order = JsonSerializer.Serialize(expectedIds);
                    var boundaryReady = barrierId is null ? "" :
                        $" && (document.getElementById('{barrierId}') !== null) === {(inserted ? "true" : "false")}";
                    if (step == 8)
                        boundaryReady += $" && document.getElementById('{insertedCallId![..^5]}-result') !== null";
                    if (step == 10)
                        boundaryReady += $" && document.getElementById('{genericCallId[..^5]}-result') !== null";
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"JSON.stringify([...window.reorderNative.root.querySelectorAll('.chat-tool-call')].map(node => node.id)) === JSON.stringify({order}){boundaryReady}");
                    if (step == 8)
                    {
                        await AssertNativeToolPayloadAsync(browser, insertedCallId!,
                            Assert.IsType<FunctionCallContent>(Assert.Single(appendedCall.Contents)),
                            "payload: retained argument 7; horizontal selection;");
                        await AssertNativeToolPayloadAsync(browser, insertedCallId![..^5] + "-result", appendedResult,
                            "inserted native result;");
                    }
                    if (step == 10)
                    {
                        await AssertNativeToolPayloadAsync(browser, genericCallId, genericCall,
                            "payload: retained argument 7; horizontal selection;");
                        await AssertNativeToolPayloadAsync(browser, genericCallId[..^5] + "-result", genericResult,
                            "general retained native result;");
                    }
                    var result = await browser.InvokeScript($$"""
                        (() => {
                          const old = window.reorderNative;
                          const ids = [...old.root.querySelectorAll('[id]')].map(node => node.id);
                          const barrier = document.getElementById({{JsonSerializer.Serialize(barrierId)}});
                          const checks = {
                            calls: old.calls.every(node => node === document.getElementById(node.id)),
                            pairs: old.pairs.every((node, index) => node === old.calls[index].closest('details.chat-tool-group-item')),
                            groups: old.groups.every(node => node === document.getElementById(node.id)),
                            disclosures: old.disclosures.every(node => node.tagName === 'DETAILS' &&
                              node === document.getElementById(node.id)),
                            connected: old.errors === 0 && [...old.calls, ...old.pairs, ...old.groups, ...old.disclosures,
                              old.summary, old.body].every(node => node.isConnected),
                            callOpen: !old.call.open,
                            groupOpen: old.disclosures.every(node => node.open),
                            focus: document.activeElement === old.summary,
                            scroll: old.body.scrollLeft === old.scroll,
                            anchor: getSelection().anchorNode === old.text && getSelection().anchorOffset === 18,
                            extent: getSelection().focusNode === old.text && getSelection().focusOffset === 2,
                            count: old.calls.length === 7 && old.root.querySelectorAll('.chat-tool-call').length === {{(step is 8 or 10 ? 8 : 7)}},
                            boundary: {{(step == 10 ? "true" : "false")}} ? barrier !== null &&
                              !!(old.calls[0].compareDocumentPosition(barrier) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                              !!(barrier.compareDocumentPosition(document.getElementById('{{genericCallId}}')) & Node.DOCUMENT_POSITION_FOLLOWING) :
                              {{(inserted ? "true" : "false")}} ? barrier !== null &&
                              !!(old.calls[1].compareDocumentPosition(barrier) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                              !!(barrier.compareDocumentPosition(old.calls[2]) & Node.DOCUMENT_POSITION_FOLLOWING) : barrier === null,
                            ids: ids.length === new Set(ids).size,
                            wrappers: old.root.querySelectorAll('details.chat-tool-group details.chat-tool-group-wrapper').length === 0
                          };
                          return JSON.stringify({ checks, step: {{step}},
                            actualOrder: [...old.root.querySelectorAll('.chat-tool-call')].map(node => node.id),
                            expectedOrder: {{order}}, scroll: old.body.scrollLeft, expectedScroll: old.scroll,
                            parents: old.pairs.map(node => ({ id: node.id, parent: node.parentElement?.id })),
                            commands: window.reorderCommands, failures: window.reorderFailures,
                            errors: old.errors });
                        })()
                        """);
                    using var encoded = JsonDocument.Parse(Assert.IsType<string>(result));
                    using var state = JsonDocument.Parse(Assert.IsType<string>(encoded.RootElement.GetString()));
                    this.output.WriteLine(state.RootElement.GetRawText());
                    this.output.WriteLine("bridgeErrors: " + JsonSerializer.Serialize(bridgeErrors));
                    foreach (var check in state.RootElement.GetProperty("checks").EnumerateObject())
                        Assert.True(check.Value.GetBoolean(), $"{check.Name}: {state.RootElement.GetRawText()}");
                    Assert.Empty(bridgeErrors);
                }
            }
            finally
            {
                await browser.InvokeScript("window.reorderObserver?.disconnect()");
                await browser.InvokeScript("if (window.reorderReceive) window.hostBridge.receiveMessage = window.reorderReceive; if (window.reorderPost) window.chrome.webview.postMessage = window.reorderPost");
                browser.JavaScriptMessageReceived -= ReadReorderError;
                window.Close();
                model?.Dispose();
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualRunning_ResultAdmissionBoundary_PreservesMovedNativeOwners(bool runContext)
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            var runId = runContext ? "admission-native-run" : null;
            AgentChatHistoryItem Call(int index) => new() { Role = ChatRole.Assistant, AssistantRunId = runId,
                Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}",
                    new Dictionary<string, object?> { ["payload"] = $"original argument {index}; retained horizontal selection;" })] };
            AgentChatHistoryItem Result(string id, string value) => new() { Role = ChatRole.Tool, AssistantRunId = runId,
                Contents = [new FunctionResultContent(id, value)] };
            var manager = new AgentRunningItems(new());
            var running = manager.Create(Call(0));
            running.AssistantRunId = runId;
            running.Items.Add(Call(1));
            running.Items.Add(Result("call-1", "result-one;"));
            running.Items.Add(Result("call-0", "result-zero;"));
            running.Items.Add(Call(2));
            running.Items.Add(Call(3));
            running.Items.Add(Result("call-3", "result-three;"));
            running.Items.Add(new() { Role = ChatRole.User, Contents = [new TextContent("unaffected native boundary;")] });
            progress.RunningItems.Add(running);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control)!;
            var bridgeErrors = new List<string>();
            void ReadAdmissionError(object? sender, string body)
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.TryGetProperty("type", out var type) &&
                    type.GetString() is "error" or "commandFailed")
                    bridgeErrors.Add(body);
            }
            browser.JavaScriptMessageReceived += ReadAdmissionError;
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
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control));
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                var slots = Assert.Single(model.RunningModels).MessageSlots;
                var group = Assert.IsType<ToolCallGroupHtmlModel>(slots[0].Group);
                var movedCall = ChatOutputHtmlRenderer.ContentId(slots[4].Model.ElementId, 0) + "-call";
                var result = ChatOutputHtmlRenderer.ContentId(slots[5].Model.ElementId, 0) + "-result";
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{result}') !== null");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const root = document.getElementById('{{group.GroupId}}');
                      root.querySelectorAll('details').forEach(node => node.open = true);
                      const call = document.getElementById('{{movedCall}}');
                      const result = document.getElementById('{{result}}');
                      call.open = false; result.open = false;
                      const summary = call.querySelector(':scope > summary');
                      const body = call.querySelector(':scope > pre');
                      summary.tabIndex = 0; summary.focus();
                      const walker = document.createTreeWalker(body, NodeFilter.SHOW_TEXT);
                      let text;
                      while ((text = walker.nextNode()) && text.length < 20) {}
                      if (!text) return false;
                      getSelection().setBaseAndExtent(text, 18, text, 2);
                      body.style.width = '40px'; body.style.overflow = 'auto'; body.scrollLeft = 13;
                      window.admissionNative = { root, call, result, summary, body, text,
                        scroll: body.scrollLeft, pair: call.closest('details.chat-tool-group-item'),
                        resultBody: result.querySelector(':scope > pre'), errors: 0 };
                      window.admissionNativeObserver = new MutationObserver(() => {
                        const old = window.admissionNative;
                        if (![old.root, old.call, old.result, old.summary, old.body].every(node => node.isConnected))
                          old.errors++;
                      });
                      window.admissionNativeObserver.observe(root.parentNode, { childList: true, subtree: true });
                      window.admissionCommands = [];
                      const receive = window.hostBridge.receiveMessage;
                      window.admissionReceive = receive;
                      window.hostBridge.receiveMessage = function(payload) {
                        const command = typeof payload === 'string' ? JSON.parse(payload) : payload;
                        window.admissionCommands.push({
                          type: command.type, path: command.path, location: command.location,
                          occurrence: command.occurrence, destination: command.destination,
                          destinationOccurrence: command.destinationOccurrence, before: command.before,
                          beforeOccurrence: command.beforeOccurrence
                        });
                        return receive.call(this, payload);
                      };
                      return document.activeElement === summary && body.scrollLeft > 0;
                    })()
                    """));
                for (var step = 0; step < 4; step++)
                {
                    var away = step % 2 == 0;
                    manager.ApplyDeltas(running, new(step, step + 1,
                        [new(new(2), RunningMessageChangeKind.Replace, 1, -1, null,
                            [new(new(1), RunningContentChangeKind.Replace, 0,
                                new FunctionCallContent(away ? "other" : "call-1", "tool-1"))], IsContentDelta: true)]));
                    await model.DrainHistoryAsync();
                    var standalone = slots[2].Model.ElementId;
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"(document.getElementById('{standalone}') !== null) === {(away ? "true" : "false")}");
                    var nativeState = await browser.InvokeScript($$"""
                        (() => {
                          const old = window.admissionNative;
                          const ids = [...old.root.parentNode.querySelectorAll('[id]')].map(node => node.id);
                          const checks = {
                            root: old.root === document.getElementById('{{group.GroupId}}'),
                            call: old.call === document.getElementById('{{movedCall}}'),
                            result: old.result === document.getElementById('{{result}}'),
                            pair: old.pair === old.call.closest('details.chat-tool-group-item'),
                            summary: old.summary === old.call.querySelector(':scope > summary'),
                            body: old.body === old.call.querySelector(':scope > pre'),
                            resultBody: old.resultBody === old.result.querySelector(':scope > pre'),
                            callOpen: !old.call.open, resultOpen: !old.result.open,
                            connected: old.errors === 0 &&
                              [old.root, old.pair, old.call, old.result, old.summary, old.body, old.resultBody]
                                .every(node => node.isConnected),
                            focus: document.activeElement === old.summary,
                            scroll: old.body.scrollLeft === old.scroll,
                            anchor: getSelection().anchorNode === old.text && getSelection().anchorOffset === 18,
                            extent: getSelection().focusNode === old.text && getSelection().focusOffset === 2,
                            calls: old.root.parentNode.querySelectorAll('.chat-tool-call').length === 4,
                            ids: ids.length === new Set(ids).size
                          };
                          const describe = node => node && ({
                            id: node.id, connected: node.isConnected, parent: node.parentElement?.id,
                            open: node.open, occurrence: node.getAttribute('data-chat-occurrence'),
                            generation: node.getAttribute('data-chat-generation')
                          });
                          const selection = getSelection();
                          const commands = window.admissionCommands;
                          window.admissionCommands = [];
                          return JSON.stringify({ checks, observed: {
                            step: {{step}}, away: {{(away ? "true" : "false")}},
                            runContext: {{(runContext ? "true" : "false")}},
                            root: describe(old.root), pair: describe(old.pair),
                            call: describe(old.call), result: describe(old.result),
                            summary: describe(old.summary), body: describe(old.body),
                            resultBody: describe(old.resultBody),
                            focus: describe(document.activeElement),
                            scroll: old.body.scrollLeft, expectedScroll: old.scroll,
                            anchorIsSavedText: selection.anchorNode === old.text,
                            anchorOffset: selection.anchorOffset,
                            focusIsSavedText: selection.focusNode === old.text,
                            focusOffset: selection.focusOffset,
                            expectedAnchorOffset: 18, expectedFocusOffset: 2,
                            errors: old.errors,
                            calls: old.root.parentNode.querySelectorAll('.chat-tool-call').length,
                            duplicateIds: ids.filter((id, index) => ids.indexOf(id) !== index),
                            moveBeforeSupported: typeof old.call.parentElement.moveBefore === 'function',
                            commands
                          } });
                        })()
                        """);
                    using var encodedState = JsonDocument.Parse(Assert.IsType<string>(nativeState));
                    using var state = JsonDocument.Parse(Assert.IsType<string>(encodedState.RootElement.GetString()));
                    this.output.WriteLine(state.RootElement.GetRawText());
                    foreach (var check in state.RootElement.GetProperty("checks").EnumerateObject())
                        Assert.True(check.Value.GetBoolean(), $"{check.Name}: {state.RootElement.GetRawText()}");
                    Assert.Empty(bridgeErrors);
                }
            }
            finally
            {
                await browser.InvokeScript("window.admissionNativeObserver?.disconnect()");
                await browser.InvokeScript("if (window.admissionReceive) window.hostBridge.receiveMessage = window.admissionReceive");
                browser.JavaScriptMessageReceived -= ReadAdmissionError;
                window.Close();
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualRunning_InlineCorrectionRemovalAndNarrationInsertion_RetainNativeOwners(bool runContext)
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            var runId = runContext ? "inline-native-run" : null;
            AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
            var manager = new AgentRunningItems(new());
            var running = manager.Create(Metadata() with { Contents =
                [new TextContent("original native narration;"), new FunctionCallContent("first", "read"),
                    new FunctionResultContent("first", "original inline result;"),
                    new TextContent("original boundary;"), new FunctionCallContent("second", "write",
                        new Dictionary<string, object?> { ["payload"] = "retained selection and horizontal scroll argument;" })] });
            running.AssistantRunId = runId;
            progress.RunningItems.Add(running);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control)!;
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
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control));
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                var owner = Assert.Single(model.RunningModels).MessageSlots[0].Model;
                var first = owner.ElementId + "-tool-token-2";
                var second = owner.ElementId + "-tool-token-5";
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{first}-result') !== null");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const root = document.getElementById('{{owner.ElementId}}');
                      root.querySelectorAll('details').forEach(node => node.open = true);
                      const call = document.getElementById('{{first}}-call');
                      const result = document.getElementById('{{first}}-result');
                      call.open = false; result.open = false;
                      const summary = call.querySelector(':scope > summary');
                      const body = document.getElementById('{{second}}-call').querySelector(':scope > pre');
                      summary.tabIndex = 0; summary.focus();
                      const walker = document.createTreeWalker(body, NodeFilter.SHOW_TEXT);
                      let text;
                      while ((text = walker.nextNode()) && text.length < 20) {}
                      if (!text) return false;
                      getSelection().setBaseAndExtent(text, 18, text, 2);
                      body.style.width = '40px'; body.style.overflow = 'auto'; body.scrollLeft = 13;
                      window.inlineNative = { root, call, result, summary, body, text,
                        scroll: body.scrollLeft, resultSummary: result.querySelector(':scope > summary'),
                        resultBody: result.querySelector(':scope > pre'),
                        owners: [...root.querySelectorAll('details')], removed: 0 };
                      window.inlineNativeObserver = new MutationObserver(records => records.forEach(record =>
                        record.removedNodes.forEach(node => {
                          const old = window.inlineNative;
                          if ([old.root, old.call, old.summary, old.body, ...old.owners.filter(owner => owner !== old.result)]
                              .some(owner => node === owner || node.contains(owner))) old.removed++;
                        })));
                      window.inlineNativeObserver.observe(root, { childList: true, subtree: true });
                      return document.activeElement === summary && body.scrollLeft > 0;
                    })()
                    """));
                var visits = owner.ContentIndexVisits;
                var passes = owner.RenderPasses;
                var replacement = new FunctionResultContent("first", "complete corrected inline result;");
                manager.ApplyDeltas(running, new(0, 1,
                    [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                        [new(new(3), RunningContentChangeKind.Replace, 2, replacement)], IsContentDelta: true)]));
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('{first}-result')?.textContent.includes('complete corrected inline result;')");
                await AssertNativeToolPayloadAsync(browser, first + "-result", replacement, "complete corrected inline result;");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const old = window.inlineNative;
                      return old.result === document.getElementById('{{first}}-result') && !old.result.open &&
                        old.resultSummary === old.result.querySelector(':scope > summary') &&
                        old.resultBody === old.result.querySelector(':scope > pre') && old.removed === 0;
                    })()
                    """));
                manager.ApplyDeltas(running, new(1, 2,
                    [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                        [new(new(3), RunningContentChangeKind.Remove, 2, null)], IsContentDelta: true)]));
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{first}-result') === null");
                Assert.False(owner.HasResultForCall("first"));
                manager.ApplyDeltas(running, new(2, 3,
                    [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                        [new(new(6), RunningContentChangeKind.Append, 4, new TextContent("new native narration;")),
                            new(new(7), RunningContentChangeKind.Append, 5, new FunctionCallContent("third", "search",
                                new Dictionary<string, object?> { ["payload"] = "new complete native call;" }))], IsContentDelta: true)]));
                await model.DrainHistoryAsync();
                var third = owner.ElementId + "-tool-token-7-call";
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{third}') !== null");
                manager.ApplyDeltas(running, new(3, 4,
                    [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                        [new(new(8), RunningContentChangeKind.Append, 6, new FunctionResultContent("third", "complete newly appended inline result;"))],
                        IsContentDelta: true)]));
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('{owner.ElementId}-tool-token-7-result')?.textContent.includes('complete newly appended inline result;')");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const old = window.inlineNative;
                      const ids = [...old.root.querySelectorAll('[id]')].map(node => node.id);
                      return old.root === document.getElementById('{{owner.ElementId}}') &&
                        old.call === document.getElementById('{{first}}-call') && !old.call.open &&
                        old.summary === old.call.querySelector(':scope > summary') &&
                        old.body === document.getElementById('{{second}}-call').querySelector(':scope > pre') &&
                        old.owners.filter(owner => owner !== old.result).every(owner => owner.isConnected) &&
                        !old.result.isConnected && old.removed === 0 &&
                        document.activeElement === old.summary && old.body.scrollLeft === old.scroll &&
                        getSelection().anchorNode === old.text && getSelection().anchorOffset === 18 &&
                        getSelection().focusNode === old.text && getSelection().focusOffset === 2 &&
                        old.root.querySelectorAll('.chat-tool-call').length === 3 && ids.length === new Set(ids).size &&
                        old.root.textContent.indexOf('new native narration;') < old.root.textContent.indexOf('new complete native call;');
                    })()
                    """));
                Assert.Equal(passes, owner.RenderPasses);
                Assert.Equal(visits + 3, owner.ContentIndexVisits);
            }
            finally
            {
                await browser.InvokeScript("window.inlineNativeObserver?.disconnect()");
                window.Close();
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
            }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task ActualRunning_MemberRemovalAndSingletonTransitions_RetainNativeOwners(bool tagged, bool range)
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            AgentChatHistoryItem Message(int index) => new() { Role = ChatRole.Assistant,
                AssistantRunId = tagged ? "member-run" : null, Timestamp = DateTimeOffset.FromUnixTimeSeconds(index),
                Contents = [new FunctionCallContent($"member-{index}", $"tool-{index}",
                    new Dictionary<string, object?> { ["payload"] = $"complete original argument {index};" })] };
            var manager = new AgentRunningItems(new());
            var running = manager.Create(Message(0));
            running.AssistantRunId = tagged ? "member-run" : null;
            var initialCount = range ? 4 : 3;
            var protectedIndex = range ? 2 : 1;
            for (var index = 1; index < initialCount; index++) running.Items.Add(Message(index));
            running.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = running.AssistantRunId,
                Contents = [new FunctionResultContent($"member-{protectedIndex}",
                    string.Join("\n", Enumerable.Range(0, 80).Select(index => $"complete retained line {index:D3};")))] });
            progress.RunningItems.Add(running);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            var errors = new List<string>();
            void ReadError(object? sender, string body)
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("type", out var type) &&
                    type.GetString() is "error" or "commandFailed") errors.Add(body);
            }
            browser.JavaScriptMessageReceived += ReadError;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control));
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                var slot = Assert.Single(model.RunningModels).MessageSlots[protectedIndex];
                var originalOwner = slot.Model;
                var originalGroup = Assert.IsType<ToolCallGroupHtmlModel>(slot.Group);
                // A third member is born flat; the second untagged member keeps its pre-promotion pair address.
                var id = tagged || range ? ChatOutputHtmlRenderer.ContentId(originalOwner.ElementId, 0) :
                    originalOwner.ElementId + "-tool-token-1";
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{id}-result') !== null");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const call = document.getElementById('{{id}}-call');
                      const result = document.getElementById('{{id}}-result');
                      const pair = call.closest('details.chat-tool-group-item');
                      const group = pair.closest('details.chat-tool-group');
                      group.open = true; pair.open = true; call.open = false; result.open = true;
                      const summary = call.querySelector(':scope > summary');
                      const body = result.querySelector(':scope > .chat-collapsible-body');
                      body.style.height = '32px'; body.style.maxHeight = '32px'; body.style.overflow = 'auto';
                      summary.tabIndex = 0; summary.focus();
                      const text = document.createTreeWalker(body, NodeFilter.SHOW_TEXT).nextNode();
                      if (!text || text.length < 18) return false;
                      getSelection().setBaseAndExtent(text, 18, text, 2);
                      body.scrollTop = 71;
                      window.memberNative = { call, result, pair, group, summary, body, text,
                        pairSummary: pair.querySelector(':scope > summary'),
                        resultSummary: result.querySelector(':scope > summary'), scroll: body.scrollTop, disconnected: 0 };
                      window.memberNativeObserver = new MutationObserver(records => records.forEach(record =>
                        record.removedNodes.forEach(node => {
                          const old = window.memberNative;
                          if ([pair, call, result, summary, body, old.pairSummary, old.resultSummary]
                              .some(owner => (node === owner || node.contains(owner)) && !owner.isConnected))
                            old.disconnected++;
                        })));
                      window.memberNativeObserver.observe(document.getElementById('running-items-container'),
                        { childList: true, subtree: true });
                      return document.activeElement === summary && body.scrollTop > 0;
                    })()
                    """));
                if (range)
                    running.OwnedItems.Apply(new(System.Collections.Specialized.NotifyCollectionChangedAction.Remove,
                        running.Items.Take(2).ToArray(), 0), []);
                else running.Items.RemoveAt(0);
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelectorAll('#running-items-container .chat-tool-call').length === 2");
                Assert.Same(originalGroup, Assert.Single(model.RunningModels).MessageSlots[0].Group);
                Assert.Equal("true", await browser.InvokeScript(
                    "window.memberNative.group === window.memberNative.pair.closest('details.chat-tool-group')"));
                await AssertState();
                running.Items.RemoveAt(1);
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelectorAll('#running-items-container .chat-tool-call').length === 1");
                Assert.Same(originalOwner, Assert.Single(model.RunningModels).MessageSlots[0].Model);
                if (tagged) Assert.Same(originalGroup, Assert.Single(model.RunningModels).MessageSlots[0].Group);
                else Assert.Null(Assert.Single(model.RunningModels).MessageSlots[0].Group);
                await AssertState();
                running.Items.Add(Message(initialCount));
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelectorAll('#running-items-container .chat-tool-call').length === 2");
                var slots = Assert.Single(model.RunningModels).MessageSlots;
                Assert.Same(slots[0].Group, slots[^1].Group);
                Assert.Equal([$"tool-{protectedIndex}", $"tool-{initialCount}"], slots[0].Group!.DistinctToolNames);
                await AssertState();
                Assert.Empty(errors);

                async Task AssertState()
                {
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const old = window.memberNative;
                          const root = document.getElementById('running-items-container');
                          const ids = Array.from(root.querySelectorAll('[id]'), node => node.id);
                          return old.call === document.getElementById('{{id}}-call') &&
                            old.result === document.getElementById('{{id}}-result') &&
                            old.pair === old.call.closest('details.chat-tool-group-item') &&
                            old.pairSummary === old.pair.querySelector(':scope > summary') &&
                            old.resultSummary === old.result.querySelector(':scope > summary') &&
                            old.summary === old.call.querySelector(':scope > summary') &&
                            old.body === old.result.querySelector(':scope > .chat-collapsible-body') &&
                            [old.call, old.result, old.pair, old.summary, old.body].every(node => node.isConnected) &&
                            old.pair.open && !old.call.open && old.result.open &&
                            document.activeElement === old.summary && old.body.scrollTop === old.scroll &&
                            getSelection().anchorNode === old.text && getSelection().anchorOffset === 18 &&
                            getSelection().focusNode === old.text && getSelection().focusOffset === 2 &&
                            old.disconnected === 0 && ids.length === new Set(ids).size;
                        })()
                        """));
                }
            }
            finally
            {
                await browser.InvokeScript("window.memberNativeObserver?.disconnect()");
                browser.JavaScriptMessageReceived -= ReadError;
                window.Close();
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
            }
        });

    [Theory]
    [InlineData(false, "owned-native-run", false)]
    [InlineData(true, "owned-native-run", false)]
    [InlineData(false, null, false)]
    [InlineData(false, "owned-native-run", true)]
    public Task ActualRunning_OwnedGrowthAndPlaceholderBatches_PreserveNativeOwnersAndInteractionState(
        bool placeholder, string? runId, bool mixed)
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
            FunctionCallContent Call(int index) => new($"native-owned-{index}", $"tool-{index}",
                new Dictionary<string, object?> { ["payload"] = $"complete native argument {index};" });
            var manager = new AgentRunningItems(new());
            var running = manager.Create(Metadata() with
                { Contents = mixed ? [new TextContent("retained native prose;"), Call(0)] : [Call(0)] });
            running.AssistantRunId = runId;
            var originalResult = new FunctionResultContent("native-owned-0",
                string.Join("\n", Enumerable.Range(0, 80).Select(index => $"complete result line {index:D3};")));
            running.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = runId, Contents = [originalResult] });
            if (placeholder) running.Items.Add(Metadata());
            progress.RunningItems.Add(running);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            var errors = new List<string>();
            void ReadError(object? sender, string body)
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("type", out var type) &&
                    type.GetString() is "error" or "commandFailed") errors.Add(body);
            }
            browser.JavaScriptMessageReceived += ReadError;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control));
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                var first = Assert.Single(model.RunningModels).MessageSlots[0];
                var flat = first.Group is not null;
                var id = flat ? ChatOutputHtmlRenderer.ContentId(first.Model.ElementId, 0) :
                    $"{first.Model.ElementId}-tool-token-{(mixed ? 2 : 1)}";
                var hostId = flat ? first.Group!.GroupId :
                    ChatOutputHtmlRenderer.ContentId(first.Model.ElementId, mixed ? 1 : 0) + (mixed ? "" : "-host");
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{id}-result') !== null");
                var setupJson = await browser.InvokeScript($$"""
                    (() => {
                      const host = document.getElementById('{{hostId}}');
                      const call = document.getElementById('{{id}}-call');
                      const result = document.getElementById('{{id}}-result');
                      const pair = call.closest('details.chat-tool-group-item');
                      const group = pair.closest('details.chat-tool-group');
                      pair.open = true;
                      if (group) group.open = true;
                      call.open = false; result.open = true;
                      const summary = call.querySelector(':scope > summary');
                      const body = result.querySelector(':scope > .chat-collapsible-body');
                      body.style.height = '32px'; body.style.maxHeight = '32px'; body.style.overflow = 'auto';
                      summary.tabIndex = 0; summary.focus();
                      const text = document.createTreeWalker(body, NodeFilter.SHOW_TEXT).nextNode();
                      if (!text || text.length < 18) return { textReady: false };
                      getSelection().setBaseAndExtent(text, 18, text, 2);
                      body.scrollTop = 71;
                      window.ownedNative = { group, host, pair, call, result, summary, body, text,
                        pairSummary: pair.querySelector(':scope > summary'),
                        resultSummary: result.querySelector(':scope > summary'), scroll: body.scrollTop, removed: 0 };
                      const activity = window.ownedNative.pairSummary.querySelector(':scope > .tool-invocation-status');
                      window.ownedNative.pairActivity = activity;
                      window.ownedNative.pairActivityState = activity?.dataset.active;
                      window.ownedNativeObserver = new MutationObserver(records => records.forEach(record =>
                        record.removedNodes.forEach(node => {
                          if (node === pair && pair.isConnected) return;
                          if ([host, group, pair, call, result, summary, body].filter(Boolean)
                            .some(owner => node === owner || node.contains(owner)))
                            window.ownedNative.removed++;
                        })));
                      window.ownedNativeObserver.observe(document.getElementById('running-items-container'),
                        { childList: true, subtree: true });
                      return { textReady: true, focus: document.activeElement === summary,
                        scroll: body.scrollTop > 0, pairOpen: pair.open,
                        anchor: getSelection().anchorNode === text && getSelection().anchorOffset === 18,
                        selectionEnd: getSelection().focusNode === text && getSelection().focusOffset === 2 };
                    })()
                    """);
                using var setup = JsonDocument.Parse(Assert.IsType<string>(setupJson));
                foreach (var check in setup.RootElement.EnumerateObject())
                    Assert.True(check.Value.ValueKind == JsonValueKind.True, $"{check.Name}: {setup.RootElement}");
                var callIndex = mixed ? 1 : 0;
                manager.ApplyDeltas(running, new(0, 1,
                    [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                        [new(new(callIndex + 1), RunningContentChangeKind.Replace, callIndex,
                            new FunctionCallContent("native-owned-0", "renamed native <tool> &",
                                new Dictionary<string, object?> { ["payload"] = "complete native argument 0;" }))],
                        IsContentDelta: true)]));
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('{id}-call')?.textContent.includes('renamed native <tool> &')");
                var renameState = await browser.InvokeScript($$"""
                    (() => {
                      const old = window.ownedNative;
                      const selection = getSelection();
                      const activities = old.pairSummary.querySelectorAll(':scope > .tool-invocation-status');
                      const activity = activities[0] ?? null;
                      const pairText = Array.from(old.pairSummary.childNodes)
                        .filter(node => node !== activity).map(node => node.textContent).join('');
                      const revision = old.call.getAttribute('data-chat-payload-revision');
                      const checks = {
                        call: old.call === document.getElementById('{{id}}-call'),
                        pairSummary: old.pairSummary === old.pair.querySelector(':scope > summary'),
                        pairText: pairText === 'tool renamed native <tool> &(…)',
                        pairActivity: activities.length <= 1 && activity === old.pairActivity &&
                          activity?.dataset.active === old.pairActivityState,
                        callSummary: old.summary === old.call.querySelector(':scope > summary'),
                        result: old.result === document.getElementById('{{id}}-result'),
                        body: old.body === old.result.querySelector(':scope > .chat-collapsible-body'),
                        revision: revision === '1',
                        pairOpen: old.pair.open, callClosed: !old.call.open, resultOpen: old.result.open,
                        focus: document.activeElement === old.summary, scroll: old.body.scrollTop === old.scroll,
                        anchorNode: selection.anchorNode === old.text, anchorOffset: selection.anchorOffset === 18,
                        focusNode: selection.focusNode === old.text, focusOffset: selection.focusOffset === 2,
                        noRemovedOwners: old.removed === 0
                      };
                      return Object.values(checks).every(Boolean) ? true : { checks, pairText, revision,
                        activityState: activity?.dataset.active };
                    })()
                    """);
                Assert.True(renameState == "true", renameState);
                for (var index = 1; index <= 8; index++)
                {
                    RunningMessageDelta[] changes = placeholder
                        ? [
                            new(new(index + 2), RunningMessageChangeKind.Replace, index + 1, -1, Metadata(),
                                [new(new(1), RunningContentChangeKind.Append, 0, Call(index))], IsContentDelta: true),
                            new(new(index + 3), RunningMessageChangeKind.Append, index + 2, -1, Metadata(), [], IsContentDelta: true),
                        ]
                        : [
                            new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                                [new(new(index + (mixed ? 2 : 1)), RunningContentChangeKind.Append,
                                    index + (mixed ? 1 : 0), Call(index))], IsContentDelta: true),
                        ];
                    manager.ApplyDeltas(running, new(index, index + 1, changes));
                    await model.DrainHistoryAsync();
                    var newSlot = Assert.Single(model.RunningModels).MessageSlots[placeholder ? index + 1 : 0];
                    var newId = flat ? ChatOutputHtmlRenderer.ContentId(newSlot.Model.ElementId, placeholder ? 0 : index) :
                        $"{newSlot.Model.ElementId}-tool-token-{index + (mixed ? 2 : 1)}";
                    await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{newId}-call') !== null");
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const old = window.ownedNative;
                          const root = document.getElementById('running-items-container');
                          const ids = Array.from(root.querySelectorAll('[id]'), node => node.id);
                          const selection = getSelection();
                          return old.host === document.getElementById('{{hostId}}') &&
                            (!old.group || old.group === old.pair.closest('details.chat-tool-group')) &&
                            old.call === document.getElementById('{{id}}-call') &&
                            old.result === document.getElementById('{{id}}-result') &&
                            old.summary === old.call.querySelector(':scope > summary') &&
                            old.resultSummary === old.result.querySelector(':scope > summary') &&
                            old.body === old.result.querySelector(':scope > .chat-collapsible-body') &&
                            old.pair === old.call.closest('details.chat-tool-group-item') &&
                            [old.host, old.group, old.pair, old.call, old.result, old.summary, old.body]
                              .filter(Boolean).every(node => node.isConnected) &&
                            (!old.group || old.group.open) && old.pair.open && !old.call.open && old.result.open &&
                            document.activeElement === old.summary && old.body.scrollTop === old.scroll &&
                            selection.anchorNode === old.text && selection.anchorOffset === 18 &&
                            selection.focusNode === old.text && selection.focusOffset === 2 &&
                            old.removed === 0 && root.querySelectorAll('.chat-tool-call').length === {{index + 1}} &&
                            root.querySelectorAll('.chat-tool-result').length === 1 && ids.length === new Set(ids).size;
                        })()
                        """));
                }
                if (flat && !placeholder)
                {
                    var inlineCallId = first.Model.ElementId + "-8-call";
                    var inlineResultId = first.Model.ElementId + "-8-result";
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const call = document.getElementById('{{inlineCallId}}');
                          window.ownedNative.inlineCall = call;
                          window.ownedNative.inlinePair = call.closest('details.chat-tool-group-item');
                          return !!call;
                        })()
                        """));
                    manager.ApplyDeltas(running, new(9, 10,
                        [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                            [new(new(10), RunningContentChangeKind.Append, 9,
                                new FunctionResultContent("native-owned-8", "complete flat inline result;"))],
                            IsContentDelta: true)]));
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"document.getElementById('{inlineResultId}')?.textContent.includes('complete flat inline result;')");
                    await browser.InvokeScript($"window.ownedNative.inlineResult = document.getElementById('{inlineResultId}')");
                    var afterInline = new FunctionCallContent("native-owned-9", "after-inline",
                        new Dictionary<string, object?> { ["payload"] = "complete new call after inline result;" });
                    manager.ApplyDeltas(running, new(10, 11,
                        [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                            [new(new(11), RunningContentChangeKind.Append, 10, afterInline)], IsContentDelta: true)]));
                    await model.DrainHistoryAsync();
                    var afterInlineId = first.Model.ElementId + "-9";
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"document.getElementById('{afterInlineId}-call')?.textContent.includes('complete new call after inline result;')");
                    await AssertNativeToolPayloadAsync(browser, afterInlineId + "-call", afterInline,
                        "payload: complete new call after inline result;");
                    Assert.Equal(10, first.Group!.CallCount);
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const old = window.ownedNative;
                          const added = document.getElementById('{{afterInlineId}}-call');
                          return old.inlineCall === document.getElementById('{{inlineCallId}}') &&
                            old.inlineResult === document.getElementById('{{inlineResultId}}') &&
                            old.inlinePair === old.inlineCall.closest('details.chat-tool-group-item') &&
                            old.group === old.inlinePair.closest('details.chat-tool-group') &&
                            old.group.contains(added) && old.call === document.getElementById('{{id}}-call') &&
                            old.result === document.getElementById('{{id}}-result') &&
                            document.activeElement === old.summary && old.body.scrollTop === old.scroll &&
                            getSelection().anchorNode === old.text && getSelection().anchorOffset === 18 &&
                            getSelection().focusNode === old.text && getSelection().focusOffset === 2 &&
                            old.removed === 0;
                        })()
                        """));
                    var standaloneId = first.Model.ElementId + "-content-token-10";
                    var standalone = new FunctionResultContent("unmatched-native", "first complete standalone <value> &;");
                    ReplaceInline(11, standalone);
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{standaloneId}') !== null");
                    await AssertNativeToolPayloadAsync(browser, standaloneId, standalone, (string)standalone.Result!);
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const result = document.getElementById('{{standaloneId}}');
                          result.open = true;
                          window.ownedNative.standalone = result;
                          window.ownedNative.standaloneSummary = result.querySelector(':scope > summary');
                          window.ownedNative.standaloneBody = result.querySelector(':scope > .chat-collapsible-body');
                          return result.hasAttribute('data-chat-owned-result') &&
                            !document.getElementById('{{inlineResultId}}');
                        })()
                        """));
                    standalone = new FunctionResultContent("unmatched-native", "corrected complete standalone <value> &;");
                    ReplaceInline(12, standalone);
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"document.getElementById('{standaloneId}')?.textContent.includes('corrected complete standalone')");
                    await AssertNativeToolPayloadAsync(browser, standaloneId, standalone, (string)standalone.Result!);
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const old = window.ownedNative;
                          return old.standalone === document.getElementById('{{standaloneId}}') &&
                            old.standaloneSummary === old.standalone.querySelector(':scope > summary') &&
                            old.standaloneBody === old.standalone.querySelector(':scope > .chat-collapsible-body') &&
                            old.standalone.open;
                        })()
                        """));
                    ReplaceInline(13, new FunctionResultContent("native-owned-8", "restored complete inline result;"));
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"!document.getElementById('{standaloneId}') && document.getElementById('{inlineResultId}') !== null");
                    manager.ApplyDeltas(running, new(14, 15,
                        [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                            [new(new(10), RunningContentChangeKind.Remove, 9, null)], IsContentDelta: true)]));
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{inlineResultId}') === null");
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const old = window.ownedNative;
                          return old.inlineCall === document.getElementById('{{inlineCallId}}') &&
                            old.inlinePair === old.inlineCall.closest('details.chat-tool-group-item') &&
                            old.group === old.inlinePair.closest('details.chat-tool-group') &&
                            old.call === document.getElementById('{{id}}-call') &&
                            old.result === document.getElementById('{{id}}-result') &&
                            old.body === old.result.querySelector(':scope > .chat-collapsible-body') &&
                            old.pairSummary === old.pair.querySelector(':scope > summary') &&
                            old.summary === old.call.querySelector(':scope > summary') &&
                            old.group.open && old.pair.open && !old.call.open && old.result.open &&
                            document.activeElement === old.summary && old.body.scrollTop === old.scroll &&
                            getSelection().anchorNode === old.text && getSelection().anchorOffset === 18 &&
                            getSelection().focusNode === old.text && getSelection().focusOffset === 2 &&
                            old.removed === 0;
                        })()
                        """));
                    manager.ApplyDeltas(running, new(15, 16,
                        [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                            [new(new(12), RunningContentChangeKind.Append, 10, new TextContent("narration after retained flat group;")),
                                new(new(13), RunningContentChangeKind.Append, 11,
                                    new FunctionCallContent("after-narration", "search",
                                        new Dictionary<string, object?> { ["payload"] = "new call after flat group;" }))],
                            IsContentDelta: true)]));
                    await model.DrainHistoryAsync();
                    var tailCallId = first.Model.ElementId + "-tool-token-13-call";
                    await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{tailCallId}') !== null");
                    Assert.Equal(10, first.Group!.CallCount);
                    Assert.Equal("true", await browser.InvokeScript($$"""
                        (() => {
                          const old = window.ownedNative;
                          const tail = document.getElementById('{{tailCallId}}');
                          const frame = document.getElementById('{{hostId}}');
                          return old.group === old.pair.closest('details.chat-tool-group') &&
                            old.host === frame && old.group.contains(old.call) && !old.group.contains(tail) &&
                            frame.contains(tail) && old.call === document.getElementById('{{id}}-call') &&
                            old.result === document.getElementById('{{id}}-result') &&
                            old.pairSummary === old.pair.querySelector(':scope > summary') &&
                            old.summary === old.call.querySelector(':scope > summary') &&
                            old.body === old.result.querySelector(':scope > .chat-collapsible-body') &&
                            old.group.open && old.pair.open && !old.call.open && old.result.open &&
                            document.activeElement === old.summary && old.body.scrollTop === old.scroll &&
                            getSelection().anchorNode === old.text && getSelection().anchorOffset === 18 &&
                            getSelection().focusNode === old.text && getSelection().focusOffset === 2 &&
                            old.removed === 0 &&
                            frame.textContent.indexOf('narration after retained flat group;') <
                              frame.textContent.indexOf('new call after flat group;');
                        })()
                        """));
                    void ReplaceInline(long revision, FunctionResultContent value) => manager.ApplyDeltas(running,
                        new(revision, revision + 1,
                            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                                [new(new(10), RunningContentChangeKind.Replace, 9, value)], IsContentDelta: true)]));
                }
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      const old = window.ownedNative;
                      window.ownedNativeObserver.disconnect();
                      old.call.open = true;
                      old.callBody = old.call.querySelector(':scope > .chat-collapsible-body');
                      old.pairSummary = old.pair.querySelector(':scope > summary');
                      old.summary.focus();
                      const walker = document.createTreeWalker(old.callBody, NodeFilter.SHOW_TEXT);
                      let text;
                      while ((text = walker.nextNode()) && text.length < 18) {}
                      if (!text) return false;
                      old.callText = text;
                      getSelection().setBaseAndExtent(text, 18, text, 2);
                      old.callBody.style.width = '40px'; old.callBody.style.overflow = 'auto';
                      old.callBody.scrollLeft = 13;
                      old.callScroll = old.callBody.scrollLeft;
                      window.ownedNativeObserver = new MutationObserver(records => records.forEach(record =>
                        record.removedNodes.forEach(node => {
                          if ([old.host, old.group, old.pair, old.call, old.summary, old.pairSummary, old.callBody]
                              .filter(Boolean).some(owner => node === owner || node.contains(owner))) old.removed++;
                        })));
                      window.ownedNativeObserver.observe(document.getElementById('running-items-container'),
                        { childList: true, subtree: true });
                      return document.activeElement === old.summary && old.callScroll > 0;
                    })()
                    """));
                running.Items.RemoveAt(1);
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{id}-result') === null");
                Assert.False(first.Model.HasResultForCall("native-owned-0"));
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const old = window.ownedNative;
                      return old.call === document.getElementById('{{id}}-call') &&
                        old.pair === old.call.closest('details.chat-tool-group-item') &&
                        old.callBody === old.call.querySelector(':scope > .chat-collapsible-body') &&
                        old.pairSummary === old.pair.querySelector(':scope > summary') &&
                        old.summary === old.call.querySelector(':scope > summary') &&
                        old.host === document.getElementById('{{hostId}}') &&
                        !old.result.isConnected && old.pair.open && old.call.open &&
                        document.activeElement === old.summary && old.callBody.scrollLeft === old.callScroll &&
                        getSelection().anchorNode === old.callText && getSelection().anchorOffset === 18 &&
                        getSelection().focusNode === old.callText && getSelection().focusOffset === 2 &&
                        old.removed === 0;
                    })()
                    """));
                running.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = runId,
                    Contents = [new FunctionResultContent("native-owned-0", "new complete result after retirement;")] });
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{id}-result') !== null");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const old = window.ownedNative;
                      const result = document.getElementById('{{id}}-result');
                      return result !== old.result && result.parentElement === old.pair &&
                        result.textContent.includes('new complete result after retirement;') &&
                        old.call === document.getElementById('{{id}}-call') && old.call.isConnected &&
                        document.activeElement === old.summary && old.callBody.scrollLeft === old.callScroll &&
                        getSelection().anchorNode === old.callText && getSelection().anchorOffset === 18 &&
                        getSelection().focusNode === old.callText && getSelection().focusOffset === 2 &&
                        old.removed === 0 &&
                        document.querySelectorAll('[id="{{id}}-result"]').length === 1;
                    })()
                    """));
                Assert.Empty(errors);
            }
            finally
            {
                await browser.InvokeScript("window.ownedNativeObserver?.disconnect()");
                browser.JavaScriptMessageReceived -= ReadError;
                window.Close();
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
            }
        });

    [Theory]
    [InlineData("running", false)]
    [InlineData(null, false)]
    [InlineData("running", true)]
    public Task ActualRunning_ResultReplacements_PreserveNativeUserExpansionAndFullPayload(string? run, bool mixed)
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            using var replacementProgress = new AgentStartupProgress();
            var running = new AgentChatRunningItem { AssistantRunId = run };
            var contents = new List<AIContent>
            {
                new FunctionCallContent("first", "read", new Dictionary<string, object?> { ["payload"] = "original argument;" }),
                new FunctionCallContent("second", "write"),
            };
            if (mixed) contents.Insert(0, new TextContent("running owner prose;"));
            running.Items.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run, Contents = contents });
            progress.RunningItems.Add(running);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control)!;
            ChatOutputHtmlModel GetModel() => Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control));
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            ChatOutputHtmlModel? replacementModel = null;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                model = GetModel();
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                var owner = Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model;
                string Target(int index) => run is not null && !mixed
                    ? $"{owner.ElementId}-{index}"
                    : $"{owner.ElementId}-tool-token-{index + (mixed ? 2 : 1)}";
                FunctionResultContent Result(int index, string marker) => new(index == 0 ? "first" : "second",
                    new Dictionary<string, object?> { ["marker"] = marker, ["number"] = 17, ["flag"] = true });
                AgentChatHistoryItem Envelope(FunctionResultContent result) => new()
                    { Role = ChatRole.Tool, AssistantRunId = run, Contents = [result] };
                var results = new[] { Result(0, "initial-0;"), Result(1, "initial-1;") };
                string Body(string marker) => $"marker: {marker}\nnumber: 17\nflag  : True";
                for (var index = 0; index < results.Length; index++)
                {
                    running.Items.Add(Envelope(results[index]));
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{Target(index)}-result') !== null");
                    await AssertNativeToolPayloadAsync(browser, Target(index) + "-result", results[index], Body($"initial-{index};"));
                }
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const root = document.getElementById('running-items-container');
                      root.querySelectorAll('details').forEach(node => node.open = true);
                      document.getElementById('{{Target(1)}}-call').querySelector(':scope > summary').click();
                      const result = document.getElementById('{{Target(0)}}-result');
                      result.querySelector(':scope > summary').click();
                      window.runningSiblings = Array.from(root.querySelectorAll('details')).filter(node => node !== result);
                      window.runningExpansion = window.runningSiblings.map(node => node.open);
                      window.runningOldResult = result;
                      window.runningResultSummary = result.querySelector(':scope > summary');
                      window.runningResultBody = result.querySelector(':scope > .chat-collapsible-body');
                      window.runningFocusedSummary = document.getElementById('{{Target(0)}}-call').querySelector(':scope > summary');
                      window.runningCallBody = document.getElementById('{{Target(0)}}-call').querySelector(':scope > .chat-collapsible-body');
                      window.runningPairSummary = document.getElementById('{{Target(0)}}-call')
                        .closest('details.chat-tool-group-item').querySelector(':scope > summary');
                      window.runningPairActivity = window.runningPairSummary.querySelector(':scope > .tool-invocation-status');
                      window.runningPairActivityState = window.runningPairActivity?.dataset.active;
                      window.runningFocusedSummary.tabIndex = 0;
                      window.runningFocusedSummary.focus();
                      const siblingBody = document.getElementById('{{Target(1)}}-result').querySelector(':scope > .chat-collapsible-body');
                      const walker = document.createTreeWalker(siblingBody, NodeFilter.SHOW_TEXT);
                      let text;
                      while ((text = walker.nextNode()) && text.length < 4) {}
                      if (!text) return false;
                      getSelection().setBaseAndExtent(text, 3, text, 1);
                      window.runningSelectionText = text;
                      siblingBody.style.height = '16px'; siblingBody.style.maxHeight = '16px';
                      siblingBody.style.overflow = 'auto'; siblingBody.scrollTop = 9;
                      window.runningScrollBody = siblingBody;
                      window.runningScrollTop = siblingBody.scrollTop;
                      window.runningRemovedOwners = 0;
                      window.runningPatchObserver = new MutationObserver(records => records.forEach(record =>
                        record.removedNodes.forEach(node => {
                          if ([result, window.runningResultSummary, window.runningResultBody,
                              window.runningFocusedSummary, window.runningCallBody, ...window.runningSiblings]
                            .some(owner => owner === node || node.contains(owner))) window.runningRemovedOwners++;
                        })));
                      window.runningPatchObserver.observe(root, { childList: true, subtree: true });
                      return !result.open && document.getElementById('{{Target(0)}}-call').open &&
                        !document.getElementById('{{Target(1)}}-call').open &&
                        document.activeElement === window.runningFocusedSummary &&
                        getSelection().anchorNode === text && getSelection().anchorOffset === 3 &&
                        getSelection().focusNode === text && getSelection().focusOffset === 1 &&
                        window.runningScrollTop > 0;
                    })()
                    """));
                foreach (var marker in new[] { "replacement <tag> & \"quoted\";", "final replacement;" })
                {
                    results[0] = Result(0, marker);
                    running.Items.Add(Envelope(results[0]));
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"document.getElementById('{Target(0)}-result')?.textContent.includes({JsonSerializer.Serialize(marker)})");
                    await AssertNativeToolPayloadAsync(browser, Target(0) + "-result", results[0], Body(marker));
                    await AssertNativeToolPayloadAsync(browser, Target(1) + "-result", results[1], Body("initial-1;"));
                    var resultState = await browser.InvokeScript($$"""
                        (() => {
                          const result = document.getElementById('{{Target(0)}}-result');
                          const root = document.getElementById('running-items-container');
                          const ids = Array.from(root.querySelectorAll('[id]'), node => node.id);
                          const siblings = Array.from(root.querySelectorAll('details')).filter(node => node !== result);
                          const checks = {
                            result:result === window.runningOldResult,
                            closed:!result.open,
                            summary:result.querySelector(':scope > summary') === window.runningResultSummary,
                            body:result.querySelector(':scope > .chat-collapsible-body') === window.runningResultBody,
                            focus:document.activeElement === window.runningFocusedSummary,
                            anchorNode:getSelection().anchorNode === window.runningSelectionText,
                            anchorOffset:getSelection().anchorOffset === 3,
                            focusNode:getSelection().focusNode === window.runningSelectionText,
                            focusOffset:getSelection().focusOffset === 1,
                            scroll:window.runningScrollBody.scrollTop === window.runningScrollTop,
                            noRemovedOwners:window.runningRemovedOwners === 0,
                            siblingCount:siblings.length === window.runningSiblings.length,
                            siblingIdentity:siblings.every((node, index) => node === window.runningSiblings[index]),
                            siblingExpansion:siblings.every((node, index) => node.open === window.runningExpansion[index]),
                            resultCount:root.querySelectorAll('.chat-tool-result').length === 2,
                            uniqueIds:ids.length === new Set(ids).size,
                            order:(document.getElementById('{{Target(0)}}-call').compareDocumentPosition(
                              document.getElementById('{{Target(1)}}-call')) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0
                          };
                          return Object.values(checks).every(Boolean) ? true : checks;
                        })()
                        """);
                    Assert.True(resultState == "true", $"Result {marker}: {resultState}");
                }
                var callManager = new AgentRunningItems(new());
                for (var revision = 1; revision <= 3; revision++)
                {
                    var arguments = new Dictionary<string, object?> { ["payload"] = $"complete retained call correction {revision};" };
                    var name = revision == 3 ? "renamed <tool> &" : "read";
                    var call = new FunctionCallContent("first", name, arguments)
                        { InformationalOnly = true, AdditionalProperties = new() { ["revision"] = revision } };
                    var callIndex = mixed ? 1 : 0;
                    callManager.ApplyDeltas(running, new(revision - 1, revision,
                        [new(new(1), RunningMessageChangeKind.Replace, 0, -1,
                            new() { Role = ChatRole.Assistant, AssistantRunId = run },
                            [new(new(callIndex + 1), RunningContentChangeKind.Replace, callIndex, call)], IsContentDelta: true)]));
                    arguments["payload"] = "mutated after admission";
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"document.getElementById('{Target(0)}-call')?.textContent.includes('complete retained call correction {revision};')");
                    var expectedCall = new FunctionCallContent("first", name,
                        new Dictionary<string, object?> { ["payload"] = $"complete retained call correction {revision};" })
                        { InformationalOnly = true, AdditionalProperties = new() { ["revision"] = revision } };
                    await AssertNativeToolPayloadAsync(browser, Target(0) + "-call", expectedCall,
                        $"payload: complete retained call correction {revision};");
                    var callState = await browser.InvokeScript($$"""
                        (() => {
                          const call = document.getElementById('{{Target(0)}}-call');
                          const pairSummary = call.closest('details.chat-tool-group-item').querySelector(':scope > summary');
                          const activities = pairSummary.querySelectorAll(':scope > .tool-invocation-status');
                          const activity = activities[0] ?? null;
                          // The activity badge has its own label, including when CSS hides it.
                          const pairText = Array.from(pairSummary.childNodes)
                            .filter(node => node !== activity).map(node => node.textContent).join('');
                          const siblings = Array.from(document.querySelectorAll('#running-items-container details'))
                            .filter(node => node !== window.runningOldResult);
                          const checks = {
                            callSummary:call.querySelector(':scope > summary') === window.runningFocusedSummary,
                            callBody:call.querySelector(':scope > .chat-collapsible-body') === window.runningCallBody,
                            pairSummary:pairSummary === window.runningPairSummary,
                            pairText:pairText === {{JsonSerializer.Serialize($"tool {name}(…)")}},
                            pairActivity:activities.length <= 1 && activity === window.runningPairActivity &&
                              activity?.dataset.active === window.runningPairActivityState,
                            focus:document.activeElement === window.runningFocusedSummary,
                            revision:call.getAttribute('data-chat-payload-revision') === '{{revision}}',
                            siblingCount:siblings.length === window.runningSiblings.length,
                            siblingIdentity:siblings.every((node, index) => node === window.runningSiblings[index]),
                            siblingExpansion:siblings.every((node, index) => node.open === window.runningExpansion[index]),
                            anchorNode:getSelection().anchorNode === window.runningSelectionText,
                            anchorOffset:getSelection().anchorOffset === 3,
                            focusNode:getSelection().focusNode === window.runningSelectionText,
                            focusOffset:getSelection().focusOffset === 1,
                            scroll:window.runningScrollBody.scrollTop === window.runningScrollTop,
                            result:window.runningOldResult === document.getElementById('{{Target(0)}}-result'),
                            resultBody:window.runningResultBody === window.runningOldResult.querySelector(':scope > .chat-collapsible-body'),
                            noRemovedOwners:window.runningRemovedOwners === 0
                          };
                          return Object.values(checks).every(Boolean) ? true : {checks, pairText,
                            revision:call.getAttribute('data-chat-payload-revision'),
                            expectedScroll:window.runningScrollTop, scroll:window.runningScrollBody.scrollTop};
                        })()
                        """);
                    Assert.True(callState == "true", $"Call revision {revision}: {callState}");
                }
                await browser.InvokeScript("window.runningPatchObserver.disconnect()");
                var stale = control.PrepareRemoveContent(Target(0) + "-call");
                foreach (var item in running.Items) progress.History.Add(item);
                progress.RunningItems.Remove(running);
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelectorAll('#running-items-container .chat-tool-result').length === 0 && " +
                    "document.querySelectorAll('#chat-history-container .chat-tool-result').length === 2");
                foreach (var item in progress.History) replacementProgress.History.Add(item);
                var readyAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                browser.Ready += (_, _) => readyAgain.TrySetResult();
                control.DataContext = replacementProgress;
                await readyAgain.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                replacementModel = GetModel();
                await model.HistoryProjectionSettled;
                await replacementModel.HistoryLoaded;
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelectorAll('#chat-history-container .chat-tool-result').length === 2");
                stale();
                running.Items.Add(Envelope(Result(0, "retired notification;")));
                await replacementModel.DrainHistoryAsync();
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      const results = Array.from(document.querySelectorAll('#chat-history-container .chat-tool-result'));
                      return results.length === 2 && results[0].textContent.includes('final replacement;') &&
                        results[1].textContent.includes('initial-1;') &&
                        !document.body.textContent.includes('retired notification;');
                    })()
                    """));
                for (var index = 0; index < results.Length; index++)
                {
                    var target = run is not null && !mixed ? $"history-0-{index}-result"
                        : $"history-0-{(mixed ? 1 : 0)}{(mixed ? "-tool" : "")}-{index}-result";
                    await AssertNativeToolPayloadAsync(browser, target, results[index],
                        Body(index == 0 ? "final replacement;" : "initial-1;"));
                }
                this.output.WriteLine($"NATIVE1776 host={Environment.ProcessId}; assembly={typeof(ChatOutputBrowserIntegrationTests).Assembly.Location}; " +
                    $"run={run ?? "null"}; mixed={mixed}; actual running/control path, native summary-click collapse, separately delivered replacements, " +
                    "full typed escaped body/inspector, exact IDs/order/count, sibling identity/asymmetric expansion, terminal promotion/replay/control retirement reached.");
            }
            finally
            {
                window.Close();
                model?.Dispose();
                replacementModel?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
                if (replacementModel is not null) await replacementModel.HistoryProjectionSettled;
            }
        });

    [Fact]
    public Task VirtualHistory_NarrationPromotion_RetiresEarlierResultDomAndPreservesCallExpansion()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var history = new ObservableCollection<AgentChatHistoryItem>(
                Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
                { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }));
            history.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "completed",
                Contents = [new FunctionCallContent("first", "read")] });
            history.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "completed",
                Contents = [new FunctionCallContent("second", "write")] });
            history.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "active",
                Contents = [new TextContent("complete promoted narration;")] });
            var active = new AgentChatRunningItem { AssistantRunId = "active" };
            active.Items.Add(new() { Role = ChatRole.Assistant,
                Contents = [new TextContent("complete current running output;")] });
            var running = new ObservableCollection<AgentChatRunningItem> { active };
            using var model = CreateModel(web, history, running);
            try
            {
                await model.HistoryLoaded;
                var firstOwner = Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 2000).Model;
                var secondOwner = Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == 2001).Model;
                var firstTarget = ChatOutputHtmlRenderer.ContentId(firstOwner.ElementId, 0);
                var secondTarget = ChatOutputHtmlRenderer.ContentId(secondOwner.ElementId, 0);
                var first = new FunctionResultContent("first", "complete first payload;\nsecond line;");
                var second = new FunctionResultContent("second", "complete second payload;\nlast line;");
                AgentChatHistoryItem Envelope(FunctionResultContent result) => new()
                    { Role = ChatRole.Tool, AssistantRunId = "completed", Contents = [result] };
                history.Add(Envelope(first));
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(web,
                    $"document.getElementById('{firstTarget}-result') !== null");
                await AssertNativeToolPayloadAsync(web, firstTarget + "-result", first,
                    "complete first payload;\nsecond line;");
                history.Add(Envelope(second));
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(web,
                    $"document.getElementById('{secondTarget}-result') !== null");
                await AssertNativeToolPayloadAsync(web, secondTarget + "-result", second,
                    "complete second payload;\nlast line;");
                Assert.Equal("true", await web.InvokeScript($$"""
                    (() => {
                      document.getElementById('{{firstTarget}}-call').open = true;
                      document.getElementById('{{secondTarget}}-call').open = false;
                      document.querySelector('#chat-history-container details.chat-tool-group').open = true;
                      return !document.getElementById('history-2002') &&
                        document.getElementById('running-items-container').textContent.includes('complete current running output;');
                    })()
                    """));

                running.Remove(active);
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(web,
                    "document.getElementById('history-2004-0') !== null");
                await AssertNativeToolPayloadAsync(web, "history-2003-0", first,
                    "complete first payload;\nsecond line;");
                await AssertNativeToolPayloadAsync(web, "history-2004-0", second,
                    "complete second payload;\nlast line;");
                Assert.Equal("true", await web.InvokeScript($$"""
                    (() => {
                      const firstOwner = document.getElementById('{{firstOwner.ElementId}}');
                      const secondOwner = document.getElementById('{{secondOwner.ElementId}}');
                      const narration = document.getElementById('history-2002');
                      const firstResult = document.getElementById('history-2003');
                      const secondResult = document.getElementById('history-2004');
                      const ids = Array.from(document.querySelectorAll('[id]'), node => node.id);
                      return !document.getElementById('{{firstTarget}}-result') &&
                        !document.getElementById('{{secondTarget}}-result') &&
                        !firstOwner.textContent.includes('complete first payload;') &&
                        !secondOwner.textContent.includes('complete second payload;') &&
                        narration.textContent.includes('complete promoted narration;') &&
                        !!(narration.compareDocumentPosition(firstResult) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                        !!(firstResult.compareDocumentPosition(secondResult) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                        document.getElementById('{{firstTarget}}-call').open &&
                        !document.getElementById('{{secondTarget}}-call').open &&
                        document.querySelector('#chat-history-container details.chat-tool-group').open &&
                        document.querySelectorAll('#chat-history-container [data-details-target] pre').length === 2 &&
                        ids.length === new Set(ids).size;
                    })()
                    """));
                running.Add(active);
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(web,
                    $"document.getElementById('{secondTarget}-result') !== null && !document.getElementById('history-2004')");
                await AssertNativeToolPayloadAsync(web, firstTarget + "-result", first,
                    "complete first payload;\nsecond line;");
                await AssertNativeToolPayloadAsync(web, secondTarget + "-result", second,
                    "complete second payload;\nlast line;");
                Assert.Equal("true", await web.InvokeScript($$"""
                    !document.getElementById('history-2002') &&
                    !document.getElementById('history-2003') &&
                    document.getElementById('{{firstTarget}}-call').open &&
                    !document.getElementById('{{secondTarget}}-call').open &&
                    document.querySelectorAll('#chat-history-container .chat-tool-result').length === 2
                    """));
                this.output.WriteLine($"NATIVE1764 host={Environment.ProcessId}; assembly={typeof(ChatOutputBrowserIntegrationTests).Assembly.Location}; " +
                    "reached separately drained results, complete formatted/inspector payloads, real RunningItems promotion, " +
                    "both earlier owner DOM retirements, exact standalone order/cardinality, stable call IDs/expansion, reverse suppression.");
            }
            finally
            {
                model.Dispose();
                await model.HistoryProjectionSettled;
                window.Close();
            }
        });

    [Fact]
    public Task VirtualHistory_LongToolRun_NavigationAndReplacementPreserveOwnershipOpenStateAndBoundedDom()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var history = new ObservableCollection<AgentChatHistoryItem>();
            for (var index = 0; index < 3000; index++)
            {
                history.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run",
                    Contents = [new FunctionCallContent($"call-{index}", "read")] });
                history.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run",
                    Contents = [new FunctionResultContent($"call-{index}", $"result-{index};")] });
            }
            using var model = CreateModel(web, history);
            try
            {
                await model.HistoryLoaded;
                Assert.Equal(6000, model.LogicalHistoryCount);
                Assert.Equal(0, await model.FindHistoryAsync("result-0;", 0));
                Assert.Equal("true", await EvalAsync(web, """
                    (() => {
                      const group = document.querySelector('details.chat-tool-group');
                      group.open = true;
                      return document.getElementById('history-0').textContent.includes('result-0;') &&
                        document.querySelectorAll('.chat-message').length <= 200 &&
                        document.querySelectorAll('.chat-tool-call').length <= 200 &&
                        document.querySelectorAll('.chat-tool-result').length <= 200;
                    })()
                    """));
                history[0] = new() { Role = ChatRole.Assistant, AssistantRunId = "run",
                    Contents = [new FunctionCallContent("call-0", "changed")] };
                await model.DrainHistoryAsync();
                Assert.Equal("true", await EvalAsync(web, """
                    (() => {
                      const ids = Array.from(document.querySelectorAll('[id]'), node => node.id);
                      return new Set(ids).size === ids.length &&
                        document.querySelector('details.chat-tool-group').open &&
                        document.getElementById('history-0').textContent.includes('result-0;') &&
                        document.getElementById('history-0').textContent.includes('changed') &&
                        document.querySelectorAll('.chat-tool-call').length <= 200;
                    })()
                    """));
                await model.NavigateHistoryAsync(5999);
                Assert.Equal("true", await EvalAsync(web, """
                    (() => {
                      const last = document.getElementById('history-5998');
                      last.querySelectorAll('details').forEach(details => details.open = true);
                      window.getSelection().selectAllChildren(last);
                      return window.getSelection().toString().includes('result-2999;');
                    })()
                    """));
                history.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run",
                    Contents = [new FunctionCallContent("tail", "read")] });
                history.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run",
                    Contents = [new FunctionResultContent("tail", "tail-result")] });
                await model.DrainHistoryAsync();
                Assert.Equal("true", await EvalAsync(web, """
                    (() => {
                      const ids = Array.from(document.querySelectorAll('[id]'), node => node.id);
                      return window.getSelection().toString().includes('result-2999;') &&
                        document.getElementById('history-6000').textContent.includes('tail-result') &&
                        new Set(ids).size === ids.length &&
                        document.querySelectorAll('.chat-tool-call').length <= 200;
                    })()
                    """));
            }
            finally
            {
                model.Dispose();
                await model.HistoryProjectionSettled;
                window.Close();
            }
        });

    [Theory]
    [InlineData(256, 1)]
    [InlineData(512, 1)]
    [InlineData(256, 8)]
    [InlineData(512, 8)]
    public Task Running_SegmentedRun_UsesChangedSegmentMetadataAndViewportGeometry(int count, int batchSize)
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var source = new RangeHistory();
            var slots = new List<RenderSlot>();
            using var transformer = new ChatMessageHtmlTransformer(source, slots, new BrowserSink(web), () => false,
                "chat-history-container", index => $"live-{index}", index => $"live-group-{index}",
                new(StringComparer.Ordinal), isRunning: true);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                await web.InvokeScript("""
                    (() => {
                      const counters = window.__chatPerformanceCounters;
                      counters.gutterSelectorCandidates = 0;
                      for (const prototype of [Document.prototype, Element.prototype]) {
                        for (const name of ['querySelector', 'querySelectorAll']) {
                          const original = prototype[name];
                          prototype[name] = function(selector) {
                            if (selector.includes('data-segment-origin-id')) {
                              counters.gutterSelectorCandidates += this instanceof Document
                                ? this.getElementsByTagName('*').length : this.children.length;
                            }
                            return original.call(this, selector);
                          };
                        }
                      }
                      return true;
                    })()
                    """).WaitAsync(deadline.Token);
                for (var start = 0; start < count; start += batchSize)
                {
                    var end = Math.Min(count, start + batchSize);
                    var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Readback(object? sender, string body)
                    {
                        using var document = JsonDocument.Parse(body);
                        if (document.RootElement.TryGetProperty("type", out var type) &&
                            type.GetString() == "liveSegmentApplied") applied.TrySetResult();
                    }
                    web.JavaScriptMessageReceived += Readback;
                    try
                    {
                        await web.InvokeScript($$"""
                            (() => {
                              const observer = new MutationObserver(() => {
                                const leader = document.getElementById('live-group-{{(end - 1) * 4}}-summary');
                                if (leader?.querySelector('.tool-count-badge')?.textContent !== '1 calls' ||
                                    !document.getElementById('live-{{end * 4 - 1}}')) return;
                                observer.disconnect();
                                document.getElementById('live-{{end * 4 - 1}}').scrollIntoView();
                                window._stickyScrollEngine.update();
                                window.chrome.webview.postMessage(JSON.stringify({type:'liveSegmentApplied'}));
                              });
                              observer.observe(document.body, {childList:true,subtree:true});
                              return true;
                            })()
                            """).WaitAsync(deadline.Token);
                        var items = new List<AgentChatHistoryItem>();
                        for (var index = start; index < end; index++)
                        {
                            items.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run",
                                Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}")] });
                            items.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run",
                                Contents = [new FunctionResultContent($"call-{index}", $"result-{index};")] });
                            items.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run",
                                Contents = [new TextContent($"prose-{index};")] });
                            items.Add(new() { Role = ChatRole.System, Contents = [new TextContent($"notice-{index};")] });
                        }
                        source.Append(items.ToArray());
                        web.FlushPendingMessages();
                        await applied.Task.WaitAsync(deadline.Token);
                    }
                    finally { web.JavaScriptMessageReceived -= Readback; }
                }
                using var counters = JsonDocument.Parse(Assert.IsType<string>(
                    await web.InvokeScript("window.__chatPerformanceCounters").WaitAsync(deadline.Token)));
                this.output.WriteLine($"LIVE native segments={count}; batch={batchSize}; counters={counters.RootElement.GetRawText()}");
                Assert.Equal(0, counters.RootElement.GetProperty("gutterSelectorCandidates").GetInt64());
                Assert.InRange(counters.RootElement.GetProperty("gutterObserverCalls").GetInt64(), count, count * 64L);
                Assert.InRange(counters.RootElement.GetProperty("gutterObserverNodeVisits").GetInt64(), count, count * 512L);
                Assert.InRange(counters.RootElement.GetProperty("gutterIndexedNodes").GetInt64(), count, count * 512L);
                Assert.InRange(counters.RootElement.GetProperty("gutterTargetVisits").GetInt64(), count, count * 64L);
                Assert.InRange(counters.RootElement.GetProperty("gutterButtonVisits").GetInt64(), count, count * 64L);
                Assert.InRange(counters.RootElement.GetProperty("runGroupVisits").GetInt64(), count, count * 12L);
                Assert.InRange(counters.RootElement.GetProperty("runSummaryParses").GetInt64(), count, count * 4L);
                Assert.InRange(counters.RootElement.GetProperty("runGutterVisits").GetInt64(), count, count * 12L);
                Assert.InRange(counters.RootElement.GetProperty("stickyGeometryReads").GetInt64(), count, count * 256L);
                Assert.InRange(counters.RootElement.GetProperty("stickyWrites").GetInt64(), 1, count * 32L);
                Assert.Equal("true", await web.InvokeScript($$"""
                    (() => {
                      const groups = document.querySelectorAll('details.chat-tool-group');
                      const summaries = document.querySelectorAll('details.chat-tool-group > summary:not([hidden])');
                      return groups.length === {{count}} && summaries.length === {{count}} &&
                        Array.from(summaries).every(summary => summary.textContent.includes('1 calls')) &&
                        summaries[0].textContent.includes('tool-0') &&
                        document.getElementById('live-group-{{(count - 1) * 4}}').textContent.includes('result-{{count - 1}};') &&
                        document.querySelectorAll('.chat-system-message').length === {{count}};
                    })()
                    """).WaitAsync(deadline.Token));
                var repaired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OwnershipReadback(object? sender, string body)
                {
                    using var document = JsonDocument.Parse(body);
                    if (document.RootElement.TryGetProperty("type", out var type) &&
                        type.GetString() == "gutterOwnershipRepaired") repaired.TrySetResult();
                }
                web.JavaScriptMessageReceived += OwnershipReadback;
                try
                {
                    await web.InvokeScript("""
                        (() => {
                          const groups = Array.from(document.querySelectorAll('details.chat-tool-group'));
                          const host = groups.at(-1).previousElementSibling;
                          const origin = groups.at(-1).closest('.chat-contents').id;
                          const button = Array.from(host.children).find(element =>
                            element.classList.contains('inspect-gutter-btn') &&
                            element.getAttribute('data-segment-origin-id') === origin);
                          const wrongHost = groups[0].previousElementSibling;
                          const duplicate = button.cloneNode(true);
                          const observer = new MutationObserver(() => {
                            if (button.parentElement !== host || duplicate.isConnected) return;
                            observer.disconnect();
                            window.chrome.webview.postMessage(JSON.stringify({type:'gutterOwnershipRepaired'}));
                          });
                          observer.observe(document.body, {childList:true,subtree:true});
                          wrongHost.appendChild(button);
                          wrongHost.appendChild(duplicate);
                          return true;
                        })()
                        """).WaitAsync(deadline.Token);
                    await repaired.Task.WaitAsync(deadline.Token);
                }
                finally { web.JavaScriptMessageReceived -= OwnershipReadback; }
            }
            finally { window.Close(); }
        });

    private sealed class RangeHistory : ObservableCollection<AgentChatHistoryItem>
    {
        internal void Append(AgentChatHistoryItem[] items)
        {
            var index = this.Count;
            foreach (var item in items) this.Items.Add(item);
            this.OnCollectionChanged(new(NotifyCollectionChangedAction.Add, items, index));
        }
    }

    [Theory]
    [InlineData(128, 1)]
    [InlineData(256, 1)]
    [InlineData(128, 8)]
    [InlineData(256, 8)]
    public Task Gutter_OneGrowingOrigin_VisitsOnlyChangedTargetIds(int count, int batchSize)
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("chat-history-container", "append",
                    ChatOutputHtmlRenderer.RenderToolCallGroup("growing", ["read"], 0, "", assistantRunId: "run")));
                web.FlushPendingMessages();
                for (var start = 0; start < count; start += batchSize)
                {
                    var end = Math.Min(count, start + batchSize);
                    var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Readback(object? sender, string body)
                    {
                        using var document = JsonDocument.Parse(body);
                        if (document.RootElement.TryGetProperty("type", out var type) &&
                            type.GetString() == "growingOriginApplied") applied.TrySetResult();
                    }
                    web.JavaScriptMessageReceived += Readback;
                    try
                    {
                        await web.InvokeScript($$"""
                            (() => {
                              const observer = new MutationObserver(() => {
                                const badge = document.getElementById('growing-summary')?.querySelector('.tool-count-badge');
                                if (badge?.textContent !== '{{end}} calls' ||
                                    !document.getElementById('target-{{end - 1}}')) return;
                                observer.disconnect();
                                window.chrome.webview.postMessage(JSON.stringify({type:'growingOriginApplied'}));
                              });
                              observer.observe(document.body, {childList:true,subtree:true});
                              return true;
                            })()
                            """).WaitAsync(deadline.Token);
                        var html = string.Concat(Enumerable.Range(start, end - start).Select(index =>
                            ChatOutputHtmlRenderer.RenderToolGroup($"target-{index}",
                                [new FunctionCallContent($"call-{index}", "read")], null)));
                        web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("growing-body", "append", html));
                        web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("growing-summary", "replace",
                            ChatOutputHtmlRenderer.RenderToolCallGroupSummary("growing", ["read"], end)));
                        web.FlushPendingMessages();
                        await applied.Task.WaitAsync(deadline.Token);
                    }
                    finally { web.JavaScriptMessageReceived -= Readback; }
                }
                using var counters = JsonDocument.Parse(Assert.IsType<string>(
                    await web.InvokeScript("window.__chatPerformanceCounters").WaitAsync(deadline.Token)));
                this.output.WriteLine($"GROWING native origin targets={count}; batch={batchSize}; counters={counters.RootElement.GetRawText()}");
                Assert.InRange(counters.RootElement.GetProperty("gutterObserverNodeVisits").GetInt64(), count, count * 512L);
                Assert.InRange(counters.RootElement.GetProperty("gutterTargetVisits").GetInt64(), count, count * 16L);
                Assert.InRange(counters.RootElement.GetProperty("gutterButtonVisits").GetInt64(), count, count * 16L);
                Assert.Equal("true", await web.InvokeScript($$"""
                    (() => {
                      const host = document.getElementById('growing-details').previousElementSibling;
                      const buttons = Array.from(host.children).filter(element => element.classList.contains('inspect-gutter-btn'));
                      return buttons.length === {{count}} &&
                        new Set(buttons.map(button => button.getAttribute('data-segment-target-id'))).size === {{count}} &&
                        buttons.every(button => !!document.getElementById(button.getAttribute('data-segment-target-id')));
                    })()
                    """).WaitAsync(deadline.Token));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task VirtualHistory_MiddleStructuralEditsAndReset_KeepNativeOccurrenceAndResultOwnership()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            AgentChatHistoryItem[] Segment(string id) =>
            [
                new() { Role = ChatRole.Assistant, AssistantRunId = id,
                    Contents = [new FunctionCallContent($"call-{id}", $"tool-{id}")] },
                new() { Role = ChatRole.Tool, AssistantRunId = id,
                    Contents = [new FunctionResultContent($"call-{id}", $"result-{id};")] },
                new() { Role = ChatRole.Assistant, AssistantRunId = id,
                    Contents = [new TextContent($"prose-{id};")] },
                new() { Role = ChatRole.System, Contents = [new TextContent($"notice-{id};")] },
            ];
            var original = Enumerable.Range(0, 750).SelectMany(index => Segment($"original-{index}")).ToArray();
            var source = new ObservableCollection<AgentChatHistoryItem>(original);
            using var model = CreateModel(web, source);
            try
            {
                await model.HistoryLoaded;
                var owner = await AssertNativeOwnerAsync(web, model, "result-original-375;", 1500, 3000);
                var inserted = Segment("inserted");
                for (var index = 0; index < inserted.Length; index++) source.Insert(1500 + index, inserted[index]);
                await model.DrainHistoryAsync();
                await AssertNativeOwnerAsync(web, model, "result-inserted;", 1500, 3004);
                Assert.Equal(owner, await AssertNativeOwnerAsync(web, model, "result-original-375;", 1504, 3004));
                source.Remove(inserted[1]);
                source.Remove(inserted[0]);
                await model.DrainHistoryAsync();
                Assert.Equal(owner, await AssertNativeOwnerAsync(web, model, "result-original-375;", 1502, 3002));
                source.Move(source.IndexOf(original[1501]), 16);
                source.Move(source.IndexOf(original[1500]), 16);
                await model.DrainHistoryAsync();
                Assert.Equal(owner, await AssertNativeOwnerAsync(web, model, "result-original-375;", 16, 3002));
                source.Insert(1500, Segment("retired")[0]);
                source.Clear();
                foreach (var item in original) source.Add(item);
                await model.DrainHistoryAsync();
                Assert.NotEqual(owner, await AssertNativeOwnerAsync(web, model, "result-original-375;", 1500, 3000));
                Assert.Equal(-1, await model.FindHistoryAsync("tool-retired", 0));
            }
            finally
            {
                model.Dispose();
                await model.HistoryProjectionSettled;
                window.Close();
            }
        });

    private static async Task<string> AssertNativeOwnerAsync(ControllableWebViewControl web,
        ChatOutputHtmlModel model, string query, int position, int count)
    {
        var applied = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Readback(object? sender, string body)
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("type", out var type) &&
                type.GetString() == "virtualOwnerApplied")
                applied.TrySetResult(document.RootElement.GetProperty("target").GetString()!);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        web.JavaScriptMessageReceived += Readback;
        try
        {
            await web.InvokeScript($$"""
                (() => {
                  const observer = new MutationObserver(() => {
                    const state = document.getElementById('history-navigation-state');
                    const target = state?.querySelector('[data-history-target]')?.getAttribute('data-history-target');
                    const element = target && document.getElementById(target);
                    if (state?.getAttribute('data-history-count') !== '{{count}}' || !element ||
                        element.getAttribute('data-history-index') !== '{{position}}' ||
                        !element.textContent.includes({{JsonSerializer.Serialize(query)}})) return;
                    observer.disconnect();
                    window.chrome.webview.postMessage(JSON.stringify({type:'virtualOwnerApplied',target}));
                  });
                  observer.observe(document.getElementById('history-navigation'), {childList:true,subtree:true});
                  return true;
                })()
                """).WaitAsync(deadline.Token);
            Assert.Equal(position, await model.FindHistoryAsync(query, 0).WaitAsync(deadline.Token));
            web.FlushPendingMessages();
            var target = await applied.Task.WaitAsync(deadline.Token);
            Assert.Equal(Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == position).Model.ElementId, target);
            Assert.Equal("true", await web.InvokeScript("""
                (() => {
                  const root = document.getElementById('chat-history-container');
                  const ids = Array.from(root.querySelectorAll('[id]'), element => element.id);
                  return root.querySelectorAll('.chat-message').length <= 200 &&
                    root.querySelectorAll('.chat-tool-call').length <= 200 &&
                    root.querySelectorAll('.chat-tool-result').length <= 200 &&
                    ids.length === new Set(ids).size;
                })()
                """).WaitAsync(deadline.Token));
            return target;
        }
        finally { web.JavaScriptMessageReceived -= Readback; }
    }

    [Fact]
    public Task ToolRun_InvisibleTextAndPlaceholder_LivePromotionAndReloadHaveNoCircleSeparators()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var history = new ObservableCollection<AgentChatHistoryItem>();
            var running = new ObservableCollection<AgentChatRunningItem>();
            using var model = CreateModel(web, history, running);
            try
            {
                await model.HistoryLoaded;
                var run = new AgentChatRunningItem { AssistantRunId = "screenshot-run" };
                running.Add(run);
                run.Items.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = run.AssistantRunId, Contents = [new TextContent(""), new FunctionCallContent("c1", "read_agent")] });
                run.Items.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [] });
                run.Items.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = run.AssistantRunId, Contents = [new TextContent(" "), new FunctionCallContent("c2", "powershell")] });
                run.Items.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = run.AssistantRunId, Contents = [new TextContent(""), new FunctionCallContent("c3", "view")] });
                run.Items.Add(new AgentChatHistoryItem { Role = ChatRole.Tool, AssistantRunId = run.AssistantRunId, Contents = [new FunctionResultContent("c1", "first"), new FunctionResultContent("c2", "second"), new FunctionResultContent("c3", "third")] });

                async Task AssertTranscriptAsync()
                {
                    web.EndBatch();
                    var result = await EvalAsync(web, """
                        (function(){
                        var ids=Array.from(document.querySelectorAll('[id]')).map(e=>e.id);
                        var headers=Array.from(document.querySelectorAll('.chat-header'));
                        return document.querySelectorAll('.chat-tool-group').length===1
                          && document.querySelectorAll('.chat-tool-call').length===3
                          && document.querySelectorAll('.chat-tool-result').length===3
                          && new Set(ids).size===ids.length
                          && headers.every(h=>getComputedStyle(h).display==='none'
                            || h.querySelector('.chat-sender').textContent.trim().length>0);
                        })()
                        """);
                    Assert.Contains("true", result, StringComparison.Ordinal);
                }
                await AssertTranscriptAsync();
                foreach (var item in run.Items)
                    history.Add(item);
                running.Remove(run);
                await AssertTranscriptAsync();
                model.Dispose();

                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                web.Ready += (_, _) => ready.TrySetResult();
                web.LoadShell(ShellHtml);
                await ready.Task;
                using var reload = CreateModel(web, history);
                await reload.HistoryLoaded;
                await AssertTranscriptAsync();
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task Append_AddsMessageElementWithContent()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    Message("msg-0", "hello world")));

                var text = await EvalAsync(web, "document.getElementById('msg-0-c0').textContent");
                Assert.Contains("hello world", text, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task After_InsertsAsFollowingSibling()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("chat-history-container", "append", Message("msg-0", "first")));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("msg-0", "after", Message("msg-1", "second")));

                var order = await EvalAsync(
                    web,
                    "Array.from(document.querySelectorAll('.chat-message')).map(function(e){return e.id;}).join(',')");
                Assert.Contains("msg-0,msg-1", order, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task Before_InsertsAsPrecedingSibling()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("chat-history-container", "append", Message("msg-1", "second")));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("msg-1", "before", Message("msg-0", "first")));

                var order = await EvalAsync(
                    web,
                    "Array.from(document.querySelectorAll('.chat-message')).map(function(e){return e.id;}).join(',')");
                Assert.Contains("msg-0,msg-1", order, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task Replace_SwapsElementContent()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("chat-history-container", "append", Message("msg-0", "before-text")));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("msg-0", "replace", Message("msg-0", "after-text")));

                var text = await EvalAsync(web, "document.getElementById('msg-0').textContent");
                Assert.Contains("after-text", text, StringComparison.Ordinal);
                Assert.DoesNotContain("before-text", text, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task Remove_DeletesElement()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("chat-history-container", "append", Message("msg-0", "doomed")));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Remove("msg-0"));

                var missing = await EvalAsync(web, "document.getElementById('msg-0') === null");
                Assert.Contains("true", missing, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task Theme_SetsCssVariableOnRoot()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Theme(new System.Collections.Generic.Dictionary<string, string>
                {
                    ["--chat-background"] = "#123456",
                }));

                var value = await EvalAsync(
                    web,
                    "getComputedStyle(document.documentElement).getPropertyValue('--chat-background').trim()");
                Assert.Contains("#123456", value, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task Page_PostsReadyMessageToHost()
        => this.fixture.InvokeAsync(async () =>
        {
            var web = new ControllableWebViewControl();
            var readyMessage = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            web.JavaScriptMessageReceived += (_, body) =>
            {
                if (body.Contains("\"ready\"", StringComparison.Ordinal))
                {
                    readyMessage.TrySetResult(body);
                }
            };

            var window = CreateOffscreenWindow(web);
            try
            {
                window.Show();
                web.HtmlShell = ShellHtml;

                var body = await readyMessage.Task.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Contains("\"ready\"", body, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task CopyGutter_BlockWithDataCopyTarget_InjectsCopyButton()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithCopyTarget("cg-0", "copy me")));

                var present = await EvalAsync(
                    web,
                    "document.querySelector('#cg-0 .copy-gutter-btn') !== null");
                Assert.Contains("true", present, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task CopyGutter_CopyButton_DefaultOpacityIsZero()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithCopyTarget("cg-1", "hidden button")));

                var opacity = await EvalAsync(
                    web,
                    "getComputedStyle(document.querySelector('#cg-1 .copy-gutter-btn')).opacity");
                Assert.Contains("0", opacity, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task CopyGutter_NewBlockAddedDynamically_InjectsCopyButton()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                // Inject a block after initial load — MutationObserver must pick it up.
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithCopyTarget("cg-2", "dynamic block")));

                var present = await EvalAsync(
                    web,
                    "document.querySelector('#cg-2 .copy-gutter-btn') !== null");
                Assert.Contains("true", present, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task CopyGutter_ClickButton_CopiesBlockTextToClipboard()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                // Set up a synchronous clipboard mock so the captured text is readable immediately.
                await EvalAsync(
                    web,
                    "window._clipboardCapture = '';"
                    + "Object.defineProperty(navigator, 'clipboard', {"
                    + "  value: { writeText: function(t) { window._clipboardCapture = t; return Promise.resolve(); } },"
                    + "  configurable: true"
                    + "});");

                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithCopyTarget("cg-3", "clipboard text")));

                // The InvokeScript queue guarantees the previous PostMessage delivery
                // script has completed (and MutationObserver has fired) before this eval runs.
                var captured = await EvalAsync(
                    web,
                    "document.querySelector('#cg-3 .copy-gutter-btn').click();"
                    + "window._clipboardCapture");
                Assert.Contains("clipboard text", captured, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task DetailsGutter_BlockWithDataDetailsTarget_DoesNotInjectDotsButton()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithDetailsTarget("dg-0", "raw json")));

                var present = await EvalAsync(
                    web,
                    "document.querySelector('.details-gutter-btn') !== null");
                Assert.Contains("false", present, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task DetailsGutter_NoRawDetailsDialogElementExists()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithDetailsTarget("dg-1", "raw json")));

                var dialogPresent = await EvalAsync(
                    web,
                    "document.querySelector('#raw-details-dialog') !== null");
                Assert.Contains("false", dialogPresent, StringComparison.Ordinal);

                var gutterDefined = await EvalAsync(web, "typeof DetailsGutter");
                Assert.Equal("\"undefined\"", gutterDefined);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task InspectGutter_BlockWithDataDetailsTarget_InjectsInfoButtonInHeader()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithDetailsTarget("dg-2", "raw json")));

                var present = await EvalAsync(
                    web,
                    "document.querySelector('#dg-2-header .inspect-gutter-btn') !== null");
                Assert.Contains("true", present, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ToolBlocks_WithCopyAndInspectMarkers_InjectButtonsButNotDotsButton()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var group = ChatOutputHtmlRenderer.RenderToolGroup(
                    "history-0-0",
                    new List<FunctionCallContent> { new("call-1", "powershell", null) },
                    null);
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    "<div class=\"chat-message\" id=\"tgm-0\"><div class=\"chat-header\" id=\"tgm-0-header\">"
                        + "<span class=\"chat-sender\">assistant</span><span class=\"chat-meta\"></span></div>"
                        + "<div class=\"chat-contents\" id=\"tgm-0-contents\">"
                        + group + "</div></div>"));

                var copyPresent = await EvalAsync(
                    web,
                    "document.querySelector('.chat-tool-call .copy-gutter-btn') !== null");
                var inspectPresent = await EvalAsync(
                    web,
                    "document.querySelector('#tgm-0 .chat-header .inspect-gutter-btn') !== null");
                var dotsPresent = await EvalAsync(
                    web,
                    "document.querySelector('.details-gutter-btn') !== null");
                Assert.Contains("true", copyPresent, StringComparison.Ordinal);
                Assert.Contains("true", inspectPresent, StringComparison.Ordinal);
                Assert.Contains("false", dotsPresent, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task HorizontalOverflow_HeaderAffordancesRendered_BodyHasNoHorizontalScroll()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithHeaderAffordances("layout-0")));

                var noOverflow = await EvalAsync(web, "document.body.scrollWidth <= document.body.clientWidth");
                Assert.Contains("true", noOverflow, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ChatHeader_InspectAndUsage_RenderedInsideHeader()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithHeaderAffordances("layout-1")));

                var result = await EvalAsync(
                    web,
                    "(function(){var h=document.getElementById('layout-1-header');"
                    + "return h.contains(h.querySelector('.inspect-gutter-btn'))"
                    + "&&h.contains(h.querySelector('.usage-gutter-btn'));})()");
                Assert.Contains("true", result, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ChatHeader_MetaGroup_RightAlignedAndSenderCentered()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithHeaderAffordances("layout-2")));

                var result = await EvalAsync(
                    web,
                    "(function(){var h=document.getElementById('layout-2-header');"
                    + "var s=h.querySelector('.chat-sender').getBoundingClientRect();"
                    + "var m=h.querySelector('.chat-meta').getBoundingClientRect();"
                    + "var r=h.getBoundingClientRect();"
                    + "return Math.abs((s.left+s.right)/2-(r.left+r.right)/2)<1"
                    + "&&m.right<=r.right+0.5;})()");
                Assert.Contains("true", result, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ChatHeader_Order_TimestampThenInspectThenUsage()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithHeaderAffordances("layout-3")));

                var order = await EvalAsync(
                    web,
                    "Array.from(document.querySelector('#layout-3-header .chat-meta').children)"
                    + ".map(function(e){return e.classList.contains('chat-timestamp')?'timestamp':"
                    + "e.classList.contains('inspect-gutter-btn')?'inspect':'usage';}).join(',')");
                Assert.Contains("timestamp,inspect,usage", order, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task Timestamp_Hover_TitleShowsFullDateTimeToSeconds()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithTimestamp("ts-title", "2000-06-15T10:30:45.000Z")));

                var result = await EvalAsync(
                    web,
                    "(function(){var t=document.getElementById('ts-title-ts').title;"
                    + "return t.length>0&&/\\d{1,2}:\\d{2}:\\d{2}/.test(t);})()");
                Assert.Contains("true", result, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task WideContent_ScrollClassApplied_ScrollsBlockNotBody()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var wideText = new string('x', 4000);
                var content = ChatOutputHtmlRenderer.RenderContent(
                    "wide-0-c0",
                    new TextContent($"```\n{wideText}\n```"),
                    includeReasoning: true,
                    isDiagnostic: false)!;
                var message = ChatOutputHtmlRenderer.RenderMessage(
                    "wide-0",
                    "assistant",
                    [("wide-0-c0", content)]);
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    message));

                var result = await EvalAsync(
                    web,
                    "(function(){var b=document.querySelector('#wide-0 .chat-scroll-x');"
                    + "return !!b&&b.scrollWidth>b.clientWidth"
                    + "&&document.body.scrollWidth<=document.body.clientWidth;})()");
                Assert.Contains("true", result, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task CopyAffordance_RenderedInFlowWithinBlock_DoesNotOverflow()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithCopyTarget("copy-layout", "copy me")));

                var result = await EvalAsync(
                    web,
                    "(function(){var b=document.querySelector('#copy-layout [data-copy-target]').getBoundingClientRect();"
                    + "var c=document.querySelector('#copy-layout .copy-gutter-btn').getBoundingClientRect();"
                    + "return c.left>=b.left-1&&c.right<=b.right+1"
                    + "&&getComputedStyle(document.querySelector('#copy-layout .copy-gutter-btn')).position!=='absolute'"
                    + "&&document.body.scrollWidth<=document.body.clientWidth;})()");
                Assert.Contains("true", result, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task CopyAffordance_Click_StillCopiesBlock()
        => CopyGutter_ClickButton_CopiesBlockTextToClipboard();

    [Fact]
    public Task UsageAffordance_Click_StillInvokesInspect()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            web.JavaScriptMessageReceived += (_, body) =>
            {
                if (body.Contains("\"contentId\":\"usage-click-usage\"", StringComparison.Ordinal))
                {
                    received.TrySetResult(body);
                }
            };
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithHeaderAffordances("usage-click")));
                await EvalAsync(web, "document.querySelector('#usage-click-header .usage-gutter-btn').click();'clicked'");

                var body = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Contains("\"type\":\"inspect\"", body, StringComparison.Ordinal);
                Assert.Contains("usage payload", body, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task InspectAffordance_Click_InvokesMessageLevelInspect()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            web.JavaScriptMessageReceived += (_, body) =>
            {
                if (body.Contains("\"contentId\":\"inspect-click-c0\"", StringComparison.Ordinal))
                {
                    received.TrySetResult(body);
                }
            };
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithHeaderAffordances("inspect-click")));
                await EvalAsync(web, "document.querySelector('#inspect-click-header .inspect-gutter-btn').click();'clicked'");

                var body = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Contains("\"type\":\"inspect\"", body, StringComparison.Ordinal);
                Assert.Contains("inspect payload", body, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task HeaderAffordances_HeaderAndTargetsReplaced_RebindToCurrentDom()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithHeaderAffordances("replace-actions")));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "replace-actions-header",
                    "replace",
                    "<div class=\"chat-header\" id=\"replace-actions-header\">"
                    + "<span class=\"chat-sender\">assistant</span><span class=\"chat-meta\"></span></div>"));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "replace-actions-c0",
                    "replace",
                    "<div data-inspect-target data-details-target=\"replacement\" id=\"replace-actions-c0\"></div>"));

                var result = await EvalAsync(
                    web,
                    "(function(){var h=document.getElementById('replace-actions-header');"
                    + "return !!h.querySelector('.inspect-gutter-btn')&&!!h.querySelector('.usage-gutter-btn')"
                    + "&&document.getElementById('replace-actions').getAttribute('data-message-inspect-target')"
                    + "==='replace-actions-c0';})()");
                Assert.Contains("true", result, StringComparison.Ordinal);

                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "replace-actions-c0",
                    "replace",
                    "<div id=\"replace-actions-c0\"></div>"));
                var fallbackTarget = await EvalAsync(
                    web,
                    "document.getElementById('replace-actions').getAttribute('data-message-inspect-target')");
                Assert.Contains("replace-actions-c1", fallbackTarget, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ChatHeader_VisibleAssistant_SuppressAndRestore_ReconcilesComputedMarkerAndLabel()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container", "append",
                    ChatOutputHtmlRenderer.RenderMessage("marker", "assistant",
                        [("marker-c0", "<div id=\"marker-c0\">Visible prose</div>")])));
                const string visible = "(function(){var h=document.getElementById('marker-header');"
                    + "var s=h.querySelector('.chat-sender');"
                    + "return !h.hidden&&getComputedStyle(h).display!=='none'&&h.getBoundingClientRect().height>0"
                    + "&&s.textContent==='assistant'&&getComputedStyle(s,'::before').content.includes('\\u25c9');})()";
                Assert.Contains("true", await EvalAsync(web, visible), StringComparison.Ordinal);
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "marker-header", "replace",
                    ChatOutputHtmlRenderer.RenderHeader("marker", "assistant", suppressed: true)));
                Assert.Contains("true", await EvalAsync(web,
                    "(function(){var h=document.getElementById('marker-header');"
                    + "var s=h.querySelector('.chat-sender');var c=getComputedStyle(s,'::before').content;"
                    + "return h.hidden&&s.textContent===''&&getComputedStyle(h).display==='none'"
                    + "&&h.getBoundingClientRect().height===0&&(c==='none'||c==='normal'||c==='\"\"');})()"),
                    StringComparison.Ordinal);
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "marker-header", "replace",
                    ChatOutputHtmlRenderer.RenderHeader("marker", "assistant")));
                Assert.Contains("true", await EvalAsync(web, visible), StringComparison.Ordinal);
                Assert.Contains("true", await EvalAsync(web,
                    "document.querySelectorAll('#marker-header').length===1"
                    + "&&document.getElementById('marker-c0').textContent==='Visible prose'"), StringComparison.Ordinal);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task ChatOutput_SuppressedAssistantHeaderWithInspectTargets_RemainsHiddenAndActionsUsable()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var messages = new List<string>();
            web.JavaScriptMessageReceived += (_, body) =>
            {
                if (body.Contains("\"type\":\"inspect\"", StringComparison.Ordinal)) messages.Add(body);
            };
            try
            {
                var content = ChatOutputHtmlRenderer.RenderContent(
                    "suppressed-c0",
                    new TextContent("inspect me"),
                    includeReasoning: true,
                    isDiagnostic: false)!;
                var message = ChatOutputHtmlRenderer.RenderMessage(
                    "suppressed",
                    "assistant",
                    [("suppressed-c0", content),
                     ("suppressed-usage", "<div class=\"chat-content chat-usage\" data-usage-inspect-target data-details-target=\"usage payload\" id=\"suppressed-usage\"></div>")],
                    suppressRoleHeader: true);
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    message));

                var result = await EvalAsync(
                    web,
                    "(function(){var m=document.getElementById('suppressed');var h=document.getElementById('suppressed-header');"
                    + "var c=m.querySelector(':scope > .chat-contents');"
                    + "var marker=getComputedStyle(h.querySelector('.chat-sender'),'::before').content;"
                    + "return h.hidden&&getComputedStyle(h).display==='none'&&h.getBoundingClientRect().height===0"
                    + "&&(marker==='none'||marker==='normal'||marker==='\"\"')&&!h.querySelector('.inspect-gutter-btn')"
                    + "&&!!c.querySelector(':scope > .inspect-gutter-btn')"
                    + "&&!!c.querySelector(':scope > .usage-gutter-btn')"
                    + "&&!!c.querySelector('[data-copy-target]');})()");
                Assert.Contains("true", result, StringComparison.Ordinal);
                var activated = await EvalAsync(web,
                    "(function(){var m=document.getElementById('suppressed');"
                    + "var c=m.querySelector(':scope > .chat-contents');"
                    + "c.querySelector(':scope > .inspect-gutter-btn').click();"
                    + "c.querySelector(':scope > .usage-gutter-btn').click();"
                    + "return m.querySelector(':scope > .chat-header').hidden;})()");
                Assert.Contains("true", activated, StringComparison.Ordinal);
                await WaitForFrameSyncAsync(web);
                Assert.Contains(messages, body => body.Contains("\"contentId\":\"suppressed-c0\"", StringComparison.Ordinal));
                Assert.Contains(messages, body => body.Contains("\"contentId\":\"suppressed-usage\"", StringComparison.Ordinal)
                    && body.Contains("usage payload", StringComparison.Ordinal));
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ToolGroup_PromotedFromRunningToHistory_RetainsExpandedState()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container", "append",
                    ChatOutputHtmlRenderer.RenderToolCallGroup("group-running", ["read"], 1, "<div>read</div>",
                        assistantRunId: "stable-run")));
                await EvalAsync(web,
                    "(function(){var g=document.getElementById('group-running-details');g.open=true;"
                    + "g.dispatchEvent(new Event('toggle', { bubbles: true }));return 'opened';})()");
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Remove("group-running"));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container", "append",
                    ChatOutputHtmlRenderer.RenderToolCallGroup("group-history", ["read", "write"], 2, "<div>calls</div>",
                        assistantRunId: "stable-run")));
                var expanded = await EvalAsync(web,
                    "document.getElementById('group-history-details').open && document.querySelectorAll('[data-assistant-run-id=\"stable-run\"]').length === 1");
                Assert.Contains("true", expanded, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ToolGroup_HiddenHeader_InspectAndUsageStayOnVisibleChromeAndTargetOwnGroup()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var messages = new List<string>();
            web.JavaScriptMessageReceived += (_, body) =>
            {
                if (body.Contains("\"type\":\"inspect\"", StringComparison.Ordinal)) messages.Add(body);
            };
            try
            {
                foreach (var id in new[] { "group-a", "group-b" })
                {
                    var body = $"<div id=\"{id}-call\" data-inspect-target data-details-target=\"{id}-inspect\"></div>";
                    web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("chat-history-container", "append",
                        ChatOutputHtmlRenderer.RenderToolCallGroup(id, ["read"], 1, body +
                            $"<div id=\"{id}-usage\" data-usage-inspect-target data-details-target=\"{id}-tokens\"></div>")));
                }
                var structure = await EvalAsync(web,
                    "(function(){return ['group-a','group-b'].every(function(id){var m=document.getElementById(id);"
                    + "var a=m.querySelector('.chat-tool-group-actions');"
                    + "return a && a.querySelectorAll('button').length===2"
                    + " && !m.querySelector(':scope > .chat-contents > .inspect-gutter-btn')"
                    + " && !m.querySelector(':scope > .chat-contents > .usage-gutter-btn')"
                    + " && m.querySelector('details').previousElementSibling===a;});})()");
                Assert.Contains("true", structure, StringComparison.Ordinal);
                var state = await EvalAsync(web,
                    "(function(){var d=document.getElementById('group-b-details');"
                    + "d.open=false;document.querySelector('#group-b .inspect-gutter-btn').click();"
                    + "document.querySelector('#group-b .usage-gutter-btn').click();return !d.open;})()");
                Assert.Contains("true", state, StringComparison.Ordinal);
                await WaitForFrameSyncAsync(web);
                Assert.Contains(messages, m => m.Contains("\"contentId\":\"group-b-call\"", StringComparison.Ordinal));
                Assert.Contains(messages, m => m.Contains("\"contentId\":\"group-b-usage\"", StringComparison.Ordinal));
                Assert.DoesNotContain(messages, m => m.Contains("\"contentId\":\"group-a-call\"", StringComparison.Ordinal));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task ToolRun_DistinctMessageGroups_RouteActionsToVisibleSummaryAcrossCollapseMutationAndReload()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var messages = new List<string>();
            web.JavaScriptMessageReceived += (_, body) =>
            {
                if (body.Contains("\"type\":\"inspect\"", StringComparison.Ordinal)) messages.Add(body);
            };
            try
            {
                static AgentChatHistoryItem Call(string id) => new()
                {
                    Role = ChatRole.Assistant, AssistantRunId = "message-run",
                    Contents =
                    [
                        new FunctionCallContent(id, "read", new Dictionary<string, object?>()),
                        new UsageContent(new UsageDetails { InputTokenCount = id == "c1" ? 11 : 22 }),
                    ],
                };
                var items = new[] { Call("c1"), TextItem("between message groups") with
                    { AssistantRunId = "message-run" }, Call("c2") };
                var history = new ObservableCollection<AgentChatHistoryItem>();
                using var live = CreateModel(web, history);
                await live.HistoryLoaded;
                foreach (var item in items) history.Add(item);

                async Task AssertActionsAsync(string secondCall, bool expanded)
                {
                    var state = await EvalAsync(web, """
                        (() => {
                          const groups = Array.from(document.querySelectorAll('details.chat-tool-group[data-assistant-run-id="message-run"]'));
                          if (groups.length !== 2 || groups[0].closest('.chat-message') === groups[1].closest('.chat-message')) return false;
                          const host = groups[0].previousElementSibling;
                          const secondHost = groups[1].previousElementSibling;
                          const buttons = Array.from(host?.querySelectorAll(':scope > button') || []);
                          const secondButtons = Array.from(secondHost?.querySelectorAll(':scope > button') || []);
                          const targets = [...buttons, ...secondButtons].map(b => document.getElementById(b.getAttribute('data-segment-target-id')));
                          const ids = Array.from(document.querySelectorAll('[id]')).map(e => e.id);
                          const summary = groups[0].querySelector(':scope > summary');
                          const valid = host?.matches('.chat-tool-group-actions') && secondHost?.matches('.chat-tool-group-actions') &&
                            buttons.length === 2 && secondButtons.length === 2 &&
                            targets.every(t => t && t.hasAttribute('data-details-target')) &&
                            buttons.filter(b => b.classList.contains('inspect-gutter-btn')).length === 1 &&
                            buttons.filter(b => b.classList.contains('usage-gutter-btn')).length === 1 &&
                            secondButtons.every(b => b.getAttribute('data-segment-target-id')?.includes('history-2')) &&
                            targets.some(t => ChatDomStream.read(t, 'data-details-target')?.includes('SECOND')) &&
                            buttons.every(b => b.getClientRects().length > 0 && b.tabIndex >= 0 && !b.disabled &&
                              b.getAttribute('aria-label') && b.parentElement === host) &&
                            host.getBoundingClientRect().bottom <= summary.getBoundingClientRect().top + 2 &&
                            !summary.hidden && !groups[1].querySelector(':scope > summary').hidden &&
                            groups.every(g => g.querySelector('.tool-count-badge').textContent === '1 calls') &&
                            groups[0].open === EXPANDED && groups[1].open && ids.length === new Set(ids).size;
                          return valid ? true : {
                            first: buttons.map(b => b.getAttribute('data-segment-target-id')),
                            second: secondButtons.map(b => b.getAttribute('data-segment-target-id')),
                            targets: targets.map(t => ChatDomStream.read(t, 'data-details-target')),
                            summaries: groups.map(g => ({ hidden: g.querySelector(':scope > summary').hidden,
                              count: g.querySelector('.tool-count-badge').textContent, open: g.open }))
                          };
                        })()
                        """.Replace("SECOND", secondCall, StringComparison.Ordinal)
                            .Replace("EXPANDED", expanded ? "true" : "false", StringComparison.Ordinal));
                    Assert.Contains("true", state, StringComparison.Ordinal);
                }

                await AssertActionsAsync("c2", true);
                await EvalAsync(web, "document.querySelector('details.chat-tool-group[data-assistant-run-id=\"message-run\"] > summary').click();'collapsed'");
                await AssertActionsAsync("c2", false);
                var activated = await EvalAsync(web, """
                    (() => {
                      const groups = Array.from(document.querySelectorAll('details.chat-tool-group[data-assistant-run-id="message-run"]'));
                      const buttons = document.querySelectorAll('#chat-history-container .chat-tool-group-actions > button');
                      buttons.forEach(b => { b.focus(); b.click(); });
                      return document.activeElement === buttons[buttons.length - 1] && !groups[0].open && groups[1].open;
                    })()
                    """);
                Assert.Contains("true", activated, StringComparison.Ordinal);
                await WaitForFrameSyncAsync(web);
                Assert.Equal(4, messages.Count);
                Assert.Equal(4, messages.Select(m => JsonDocument.Parse(m).RootElement.GetProperty("contentId").GetString())
                    .Distinct().Count());
                Assert.Contains(messages, m => m.Contains("c1", StringComparison.Ordinal));
                Assert.Contains(messages, m => m.Contains("c2", StringComparison.Ordinal));

                history[2] = Call("c3");
                await AssertActionsAsync("c3", false);
                messages.Clear();
                await EvalAsync(web, """
                    (() => {
                      document.querySelectorAll('#chat-history-container .chat-tool-group-actions > button')
                        .forEach(b => b.click());
                      return 'clicked';
                    })()
                    """);
                await WaitForFrameSyncAsync(web);
                Assert.Equal(4, messages.Count);
                Assert.Contains(messages, m => m.Contains("c3", StringComparison.Ordinal));
                Assert.DoesNotContain(messages, m => m.Contains("c2", StringComparison.Ordinal));

                live.Dispose();
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container", "replace", "<div id=\"chat-history-container\"></div>"));
                using var reload = CreateModel(web, new ObservableCollection<AgentChatHistoryItem>
                    { items[0], items[1], Call("c3") });
                await reload.HistoryLoaded;
                await AssertActionsAsync("c3", false);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task MixedMessage_TwoToolSegments_InspectResultAndUsageActionsSurviveMutationAndReload()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var messages = new List<string>();
            web.JavaScriptMessageReceived += (_, body) =>
            {
                if (body.Contains("\"type\":\"inspect\"", StringComparison.Ordinal)) messages.Add(body);
            };
            try
            {
                static AgentChatHistoryItem Item(string secondCallId) => new()
                {
                    Role = ChatRole.Assistant, AssistantRunId = "mixed-run",
                    Contents =
                    [
                        new FunctionCallContent("c1", "read"),
                        new UsageContent(new UsageDetails { InputTokenCount = 10 }),
                        new TextContent("between calls"),
                        new FunctionCallContent(secondCallId, "write"),
                        new FunctionResultContent(secondCallId, "done"),
                        new UsageContent(new UsageDetails { OutputTokenCount = 20 }),
                    ],
                };
                var history = new ObservableCollection<AgentChatHistoryItem> { Item("c2") };
                using var model = CreateModel(web, history);
                await model.HistoryLoaded;
                var initial = await EvalAsync(web, """
                    (() => {
                      const segments = document.querySelectorAll('#history-0 .chat-tool-segment');
                      const host = segments[0]?.querySelector(':scope > .chat-tool-group-actions');
                      return segments.length === 2 && host &&
                        host.querySelectorAll(':scope > .inspect-gutter-btn').length === 1 &&
                        host.querySelectorAll(':scope > .usage-gutter-btn').length === 1 &&
                        segments[1].querySelectorAll(':scope > .chat-tool-group-actions > button').length === 3 &&
                        new Set(Array.from(host.querySelectorAll('button'),
                          button => button.getAttribute('aria-label'))).size === 2;
                    })()
                    """);
                Assert.Contains("true", initial, StringComparison.Ordinal);

                var targetIds = await EvalAsync(web, """
                    (() => {
                      const segments = document.querySelectorAll('#history-0 .chat-tool-segment');
                      const buttons = document.querySelectorAll('#history-0 .chat-tool-group-actions > button');
                      buttons.forEach(b => b.click());
                      return Array.from(segments).map(s => s.querySelector('details').open).join(',');
                    })()
                    """);
                Assert.Contains("true,true", targetIds, StringComparison.Ordinal);
                await WaitForFrameSyncAsync(web);
                Assert.Equal(5, messages.Count(m => m.Contains("\"type\":\"inspect\"", StringComparison.Ordinal)));
                Assert.Equal(5, messages.Select(m => System.Text.Json.JsonDocument.Parse(m))
                    .Select(json => json.RootElement.GetProperty("contentId").GetString()).Distinct().Count());

                history[0] = Item("c3");
                var rebound = await EvalAsync(web, """
                    (() => {
                      const segments = document.querySelectorAll('#history-0 .chat-tool-segment');
                      const host = segments[1].querySelector(':scope > .chat-tool-group-actions');
                      const second = Array.from(host.querySelectorAll('button'))
                        .filter(b => b.getAttribute('data-segment-origin-id') === segments[1].id);
                      second[0]?.click();
                      return second.length === 3 &&
                        segments[0].querySelectorAll(':scope > .chat-tool-group-actions > button').length === 2;
                    })()
                    """);
                Assert.Contains("true", rebound, StringComparison.Ordinal);
                await WaitForFrameSyncAsync(web);
                Assert.Contains(messages, m => m.Contains("\"CallId\": \"c3\"", StringComparison.Ordinal)
                    || m.Contains("\\\"CallId\\\": \\\"c3\\\"", StringComparison.Ordinal));

                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container", "replace", "<div id=\"chat-history-container\"></div>"));
                using var reload = CreateModel(web, new ObservableCollection<AgentChatHistoryItem> { Item("c3") });
                await reload.HistoryLoaded;
                var restored = await EvalAsync(web, """
                    (() => {
                      const segments = document.querySelectorAll('#history-0 .chat-tool-segment');
                      return segments.length === 2 &&
                        segments[0].querySelectorAll(':scope > .chat-tool-group-actions > button').length === 2 &&
                        segments[1].querySelectorAll(':scope > .chat-tool-group-actions > button').length === 3 &&
                        Array.from(document.querySelectorAll('[id]')).every(e => document.querySelectorAll(
                          '[id="' + CSS.escape(e.id) + '"]').length === 1);
                    })()
                    """);
                Assert.Contains("true", restored, StringComparison.Ordinal);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task MixedMessage_SecondaryActions_StayAdjacentToVisibleSummaryAndKeyboardReachableWhenCollapsed()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            var messages = new List<string>();
            web.JavaScriptMessageReceived += (_, body) =>
            {
                if (body.Contains("\"type\":\"inspect\"", StringComparison.Ordinal)) messages.Add(body);
            };
            try
            {
                var history = new ObservableCollection<AgentChatHistoryItem>
                {
                    new()
                    {
                        Role = ChatRole.Assistant, AssistantRunId = "run",
                        Contents =
                        [
                            new FunctionCallContent("c1", "read"),
                            new UsageContent(new UsageDetails { InputTokenCount = 10 }),
                            new TextContent("narration"),
                            new FunctionCallContent("c2", "write"),
                            new FunctionResultContent("c2", "done"),
                            new UsageContent(new UsageDetails { OutputTokenCount = 20 }),
                        ],
                    },
                };
                using var model = CreateModel(web, history);
                await model.HistoryLoaded;
                async Task AssertChromeAsync(bool expanded)
                {
                    var visible = await EvalAsync(web, """
                        (() => {
                          const segments = document.querySelectorAll('#history-0 .chat-tool-segment');
                          const leader = segments[0].querySelector(':scope > .chat-tool-group-actions');
                          const summary = segments[0].querySelector(':scope > details > summary');
                          const secondSummary = segments[1].querySelector(':scope > details > summary');
                          const secondHost = segments[1].querySelector(':scope > .chat-tool-group-actions');
                          const actions = Array.from(document.querySelectorAll('#history-0 .chat-tool-group-actions > button'));
                          const second = Array.from(actions).filter(b =>
                            b.getAttribute('data-segment-origin-id') === segments[1].id);
                          return segments.length === 2 && !summary.hidden &&
                            actions.length === 5 && second.length === 3 &&
                            second.every(b => b.parentElement === secondHost &&
                              b.getClientRects().length > 0 && b.tabIndex >= 0 &&
                              b.getAttribute('aria-label') && !b.disabled) &&
                            leader.getBoundingClientRect().bottom <= summary.getBoundingClientRect().top + 2 &&
                            leader.getBoundingClientRect().width <= segments[0].getBoundingClientRect().width &&
                            !secondSummary.hidden &&
                            secondHost.getBoundingClientRect().bottom <= secondSummary.getBoundingClientRect().top + 2 &&
                            segments[0].querySelector(':scope > details').open === EXPANDED &&
                            segments[1].querySelector(':scope > details').open;
                        })()
                        """.Replace("EXPANDED", expanded ? "true" : "false", StringComparison.Ordinal));
                    Assert.Contains("true", visible, StringComparison.Ordinal);
                }
                await AssertChromeAsync(true);
                await EvalAsync(web, "document.querySelector('#history-0 .chat-tool-segment summary').click();'collapsed'");
                await AssertChromeAsync(false);
                var focused = await EvalAsync(web, """
                    (() => {
                      const b = Array.from(document.querySelectorAll('#history-0 .chat-tool-group-actions > button'))
                        .find(x => x.getAttribute('data-segment-target-id').endsWith('-result'));
                      b.focus(); b.click(); return document.activeElement === b;
                    })()
                    """);
                Assert.Contains("true", focused, StringComparison.Ordinal);
                await WaitForFrameSyncAsync(web);
                Assert.Contains(messages, m => m.Contains("-result\"", StringComparison.Ordinal));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task ToolRun_UnmatchedResultBetweenCalls_LiveAndReloadKeepResultInDomOrder()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var items = new[]
                {
                    ToolCallItem("first_tool", "c1") with { AssistantRunId = "run" },
                    new AgentChatHistoryItem { Role = ChatRole.Tool, AssistantRunId = "run",
                        Contents = [new FunctionResultContent("unmatched", "unmatched-result")] },
                    ToolCallItem("second_tool", "c2") with { AssistantRunId = "run" },
                };
                var history = new ObservableCollection<AgentChatHistoryItem>();
                using var live = CreateModel(web, history);
                await live.HistoryLoaded;
                foreach (var item in items) history.Add(item);
                async Task AssertOrderAsync()
                {
                    var order = await EvalAsync(web, """
                        (() => {
                          const root = document.getElementById('chat-history-container');
                          const calls = Array.from(root.querySelectorAll('details.chat-tool-group'));
                          const result = Array.from(root.querySelectorAll('.chat-tool'))
                            .find(e => e.textContent.includes('unmatched-result'));
                          const ids = Array.from(root.querySelectorAll('[id]')).map(e => e.id);
                          return calls.length === 2 && !!result &&
                            !!(calls[0].compareDocumentPosition(result) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                            !!(result.compareDocumentPosition(calls[1]) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                            !result.closest('details.chat-tool-group') && ids.length === new Set(ids).size;
                        })()
                        """);
                    Assert.Contains("true", order, StringComparison.Ordinal);
                }
                await AssertOrderAsync();
                live.Dispose();
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container", "replace", "<div id=\"chat-history-container\"></div>"));
                using var reload = CreateModel(web, new ObservableCollection<AgentChatHistoryItem>(items));
                await reload.HistoryLoaded;
                await AssertOrderAsync();
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task ToolRun_NotificationBetweenCalls_LiveAndReloadKeepSystemOutsideCollapsedSegments()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var items = new[]
                {
                    ToolCallItem("first_tool", "c1") with { AssistantRunId = "ordered-run" },
                    TextItem("agent idle") with { Role = ChatRole.System, AssistantRunId = "ordered-run" },
                    ToolCallItem("second_tool", "c2") with { AssistantRunId = "ordered-run" },
                };
                var history = new ObservableCollection<AgentChatHistoryItem>();
                var subAgents = new ObservableCollection<IRunningSubAgentDisplay>
                    { new StubSubAgentDisplay("child", "Background agent") };
                using var model = CreateModel(web, history, new ObservableCollection<AgentChatRunningItem>(),
                    subAgents: subAgents);
                await model.HistoryLoaded;
                foreach (var item in items) history.Add(item);
                var live = await EvalAsync(web, """
                    (() => {
                      const root = document.getElementById('chat-history-container');
                      const system = root.querySelector('.chat-system-message');
                      const groups = root.querySelectorAll('details.chat-tool-group');
                      return JSON.stringify({
                        ordered: groups.length === 2 &&
                          !!(groups[0].compareDocumentPosition(system) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                          !!(system.compareDocumentPosition(groups[1]) & Node.DOCUMENT_POSITION_FOLLOWING),
                        role: system.querySelector('.chat-sender').textContent,
                        outside: !system.closest('details.chat-tool-group'),
                        summaries: Array.from(groups).filter(g => !g.querySelector(':scope > summary').hidden).length,
                        panel: document.getElementById('subagent-panel-inner').textContent.includes('Background agent')
                      });
                    })()
                    """);
                Assert.Contains("\\\"ordered\\\":true", live, StringComparison.Ordinal);
                Assert.Contains("\\\"role\\\":\\\"system\\\"", live, StringComparison.Ordinal);
                Assert.Contains("\\\"outside\\\":true", live, StringComparison.Ordinal);
                Assert.Contains("\\\"summaries\\\":2", live, StringComparison.Ordinal);
                Assert.Contains("\\\"panel\\\":true", live, StringComparison.Ordinal);

                await EvalAsync(web, "document.querySelector('details.chat-tool-group > summary').click();'collapsed'");
                var collapsed = await EvalAsync(web, """
                    (() => {
                      const groups = document.querySelectorAll('details.chat-tool-group');
                      return !groups[0].open && groups[1].open &&
                        document.querySelector('.chat-system-message').getClientRects().length > 0;
                    })()
                    """);
                Assert.Contains("true", collapsed, StringComparison.Ordinal);

                await EvalAsync(web,
                    "window.notificationCollapsedKey=document.querySelector('details.chat-tool-group').dataset.toolSegmentId;true");
                var regionCleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Cleared(object? sender, string body)
                {
                    using var document = System.Text.Json.JsonDocument.Parse(body);
                    if (document.RootElement.TryGetProperty("type", out var type) &&
                        type.GetString() == "historyRegionCleared")
                        regionCleared.TrySetResult();
                }
                web.JavaScriptMessageReceived += Cleared;
                await web.InvokeScript("""
                    (() => {
                      const observer = new MutationObserver(() => {
                        if (!document.getElementById('chat-history-container').childNodes.length) {
                          observer.disconnect();
                          window.chrome.webview.postMessage(JSON.stringify({type:'historyRegionCleared'}));
                        }
                      });
                      observer.observe(document.body, {childList:true,subtree:true});
                      return true;
                    })()
                    """);
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container", "replace", "<div id=\"chat-history-container\"></div>"));
                web.FlushPendingMessages();
                try { await regionCleared.Task; }
                finally { web.JavaScriptMessageReceived -= Cleared; }
                Assert.Equal("true", await web.InvokeScript("""
                    (() => {
                      const counts = InlineToolSegmentGutter.cacheCounts;
                      return counts.origins === 0 && counts.runs === 0;
                    })()
                    """));
                using var reload = CreateModel(web, new ObservableCollection<AgentChatHistoryItem>(items),
                    new ObservableCollection<AgentChatRunningItem>(), subAgents:
                    new ObservableCollection<IRunningSubAgentDisplay>
                        { new StubSubAgentDisplay("child", "Background agent") });
                await reload.HistoryLoaded;
                var restored = await EvalAsync(web,
                    "(function(){var root=document.getElementById('chat-history-container');"
                    + "var groups=root.querySelectorAll('details.chat-tool-group');"
                    + "var system=root.querySelector('.chat-system-message');"
                    + "var ids=Array.from(root.querySelectorAll('[id]')).map(e=>e.id);"
                    + "var valid=groups.length===2 && !!(groups[0].compareDocumentPosition(system)&4)"
                    + " && !!(system.compareDocumentPosition(groups[1])&4)"
                    + " && system.querySelector('.chat-sender').textContent==='system'"
                    + " && !system.closest('details.chat-tool-group')"
                    + " && Array.from(groups).filter(g=>!g.querySelector(':scope > summary').hidden).length===2"
                    + " && !groups[0].open && groups[1].open"
                    + " && document.getElementById('subagent-panel-inner').textContent.includes('Background agent')"
                    + " && ids.length===new Set(ids).size;"
                    + "return valid ? true : {collapsedKey:window.notificationCollapsedKey,groups:Array.from(groups).map(g=>({id:g.id,key:g.dataset.toolSegmentId,"
                    + "open:g.open,hidden:g.querySelector(':scope > summary').hidden})),"
                    + "system:system.outerHTML,unique:ids.length===new Set(ids).size};})()");
                Assert.True(restored == "true", restored);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task ToolRun_NotificationBeforeCallAndBetweenCallResult_LiveAndReloadDomOrder()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                async Task AssertSequenceAsync(AgentChatHistoryItem[] items, bool beforeCall)
                {
                    var history = new ObservableCollection<AgentChatHistoryItem>();
                    using var live = CreateModel(web, history);
                    await live.HistoryLoaded;
                    foreach (var item in items) history.Add(item);

                    async Task AssertDomAsync()
                    {
                        var actual = await EvalAsync(web, """
                            (() => {
                              const root = document.getElementById('chat-history-container');
                              const system = root.querySelector('.chat-system-message');
                              const call = root.querySelector('details.chat-tool-group');
                              const result = root.querySelector('.chat-tool:not(.chat-tool-group)');
                              const ids = Array.from(root.querySelectorAll('[id]')).map(e => e.id);
                              return JSON.stringify({
                                beforeCall: !!(system.compareDocumentPosition(call) & Node.DOCUMENT_POSITION_FOLLOWING),
                                callBeforeSystem: !!(call.compareDocumentPosition(system) & Node.DOCUMENT_POSITION_FOLLOWING),
                                systemBeforeResult: result
                                  ? !!(system.compareDocumentPosition(result) & Node.DOCUMENT_POSITION_FOLLOWING)
                                  : null,
                                resultOutside: result ? !result.closest('details.chat-tool-group') : null,
                                role: system.querySelector('.chat-sender').textContent,
                                unique: ids.length === new Set(ids).size
                              });
                            })()
                            """);
                        Assert.Contains($"\\\"beforeCall\\\":{beforeCall.ToString().ToLowerInvariant()}", actual, StringComparison.Ordinal);
                        Assert.Contains($"\\\"callBeforeSystem\\\":{(!beforeCall).ToString().ToLowerInvariant()}", actual, StringComparison.Ordinal);
                        Assert.Contains("\\\"role\\\":\\\"system\\\"", actual, StringComparison.Ordinal);
                        Assert.Contains("\\\"unique\\\":true", actual, StringComparison.Ordinal);
                        if (!beforeCall)
                        {
                            Assert.Contains("\\\"systemBeforeResult\\\":true", actual, StringComparison.Ordinal);
                            Assert.Contains("\\\"resultOutside\\\":true", actual, StringComparison.Ordinal);
                        }
                    }

                    await AssertDomAsync();
                    live.Dispose();
                    web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                        "chat-history-container", "replace", "<div id=\"chat-history-container\"></div>"));
                    using var reload = CreateModel(web, new ObservableCollection<AgentChatHistoryItem>(items));
                    await reload.HistoryLoaded;
                    await AssertDomAsync();
                    reload.Dispose();
                    web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                        "chat-history-container", "replace", "<div id=\"chat-history-container\"></div>"));
                    await EvalAsync(web, "'cleared'");
                }

                var notification = TextItem("agent idle") with { Role = ChatRole.System, AssistantRunId = "run" };
                var call = ToolCallItem("parent_task", "c1") with { AssistantRunId = "run" };
                await AssertSequenceAsync([notification, call], beforeCall: true);
                var result = new AgentChatHistoryItem { Role = ChatRole.Tool, AssistantRunId = "run",
                    Contents = [new FunctionResultContent("c1", "completed")] };
                await AssertSequenceAsync([call, notification, result], beforeCall: false);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task RemoteNotification_ActualStreamingAndSnapshotCollections_RenderInNativeBrowser()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var events = Channel.CreateUnbounded<SessionEvent>();
                events.Writer.TryWrite(new ToolExecutionStartEvent
                {
                    AgentId = string.Empty,
                    Data = new ToolExecutionStartData { ToolCallId = "parent", ToolName = "task" },
                });
                events.Writer.TryWrite(new SystemNotificationEvent
                {
                    AgentId = string.Empty,
                    Data = new SystemNotificationData
                    {
                        Content = "<system_notification>child idle</system_notification>",
                        Kind = new SystemNotificationAgentIdle
                        {
                            AgentId = "child", AgentType = "background", Description = "idle",
                        },
                    },
                });
                events.Writer.TryWrite(new ToolExecutionCompleteEvent
                {
                    AgentId = string.Empty,
                    Data = new ToolExecutionCompleteData
                    {
                        ToolCallId = "parent", Success = true,
                        Result = new ToolExecutionCompleteResult { Content = "done" },
                    },
                });
                events.Writer.Complete();
                var updates = new List<AgentResponseUpdate>();
                await foreach (var update in CopilotSdkStreamAdapter.TranslateCopilotSdkSessionEvents(
                    events.Reader, CancellationToken.None))
                    updates.Add(new AgentResponseUpdate { Role = update.Role, Contents = update.Contents });
                var items = AgentResponseUpdateCoalescer.Coalesce(updates.ToArray(), TimeProvider.System)
                    .Select(item => item with { AssistantRunId = "remote-run" }).ToArray();
                Assert.Equal(new[] { ChatRole.Assistant, ChatRole.System, ChatRole.Tool },
                    items.Select(item => item.Role));
                static JsonElement Json(object value)
                    => JsonSerializer.SerializeToElement(value, AIJsonUtilities.DefaultOptions);
                var child = Json(new
                {
                    AgentId = "child", Name = "background", DisplayName = "Background agent",
                    Description = "Child running", CompletionState = AgentChatCompletionState.Running,
                    LastUpdatedAt = DateTime.UnixEpoch, SubAgents = Array.Empty<object>(),
                });
                var renamedChild = Json(new
                {
                    AgentId = "child", Name = "background", DisplayName = "Renamed child",
                    Description = "Child running", CompletionState = AgentChatCompletionState.Running,
                    LastUpdatedAt = DateTime.UnixEpoch, SubAgents = Array.Empty<object>(),
                });
                var initialSnapshot = RemoteBrowserSnapshot([], [child]);
                var (transport, chat) = await AttachBrowserRemoteAsync(initialSnapshot);
                await using (chat)
                {
                    using var loggerFactory = new ObservableLoggerFactory();
                    await using var viewModel = new AgentViewModel(new AgentViewModelOptions
                    {
                        AgentChat = chat, DisplayName = "parent", Description = "",
                        LoggerFactory = loggerFactory,
                        ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                        RemoteChildResolver = (_, _, _) =>
                            throw new InvalidOperationException("Child transcript should remain unopened."),
                    });
                    var childNavigation = Assert.Single(
                        Assert.Single(viewModel.EditorItems).Children
                            .Single(item => item.Id == "chat-sub-agents").Children);
                    Assert.Equal("Background agent", childNavigation.Name);
                    using var model = CreateModel(web, chat.History, chat.RunningItems,
                        viewModel.SubAgentDisplays);
                    await model.HistoryLoaded;

                    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += (_, _) =>
                    {
                        if (chat.RunningItems.Count == 1) started.TrySetResult();
                    };
                    await transport.SendAsync(RemoteBrowserFrame(2, new StreamingStartedEvent
                    {
                        RunId = "stream", Item = Json(items[0]),
                    }));
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(15));

                    var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var running = Assert.Single(chat.RunningItems);
                    running.Items.CollectionChanged += (_, _) =>
                    {
                        if (running.Items.Count == items.Length) updated.TrySetResult();
                    };
                    await transport.SendAsync(RemoteBrowserFrame(3, new StreamingUpdatedEvent
                    {
                        RunId = "stream", Update = Json(items),
                    }));
                    await updated.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.Contains("true", await EvalAsync(web, """
                        (() => {
                          const run = document.querySelector('.chat-running-item');
                          const call = run?.querySelector('.chat-tool-call');
                          const notice = run?.querySelector('.chat-system-message');
                          const result = Array.from(run?.querySelectorAll('.chat-tool') || [])
                            .find(e => e.textContent.includes('done'));
                          return !!call && !!notice && !!result &&
                            !!(call.compareDocumentPosition(notice) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                            !!(notice.compareDocumentPosition(result) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                            document.getElementById('subagent-panel-inner').textContent.includes('Background agent');
                        })()
                        """), StringComparison.Ordinal);

                    var promoted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    ((INotifyCollectionChanged)chat.History).CollectionChanged += (_, _) =>
                    {
                        if (chat.History.Count == items.Length) promoted.TrySetResult();
                    };
                    var renamed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    viewModel.SubAgentDisplays[0].CompletionStateChanged += (_, _) =>
                    {
                        if (viewModel.SubAgentDisplays.Count == 1 &&
                            viewModel.SubAgentDisplays[0].DisplayName == "Renamed child")
                            renamed.TrySetResult();
                    };
                    await transport.SendAsync(RemoteBrowserFrame(4, new SubagentsChangedEvent
                    {
                        Subagents = [renamedChild],
                    }));
                    await renamed.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.Same(childNavigation, Assert.Single(
                        Assert.Single(viewModel.EditorItems).Children
                            .Single(item => item.Id == "chat-sub-agents").Children));
                    Assert.Equal("Renamed child", childNavigation.Name);
                    await transport.SendAsync(RemoteBrowserFrame(5, new StreamingCompletedEvent
                    {
                        RunId = "stream", Item = Json(items[^1]), Items = items.Select(Json).ToArray(),
                    }));
                    await promoted.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    await AssertRemoteBrowserOrderAsync(web, "Renamed child");
                }

                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container", "replace", "<div id=\"chat-history-container\"></div>"));
                var (_, reloaded) = await AttachBrowserRemoteAsync(
                    RemoteBrowserSnapshot(items.Select(Json).ToArray(), [renamedChild]));
                await using (reloaded)
                {
                    using var loggerFactory = new ObservableLoggerFactory();
                    await using var viewModel = new AgentViewModel(reloaded, "parent", "", loggerFactory,
                        TaskScheduler.FromCurrentSynchronizationContext());
                    using var model = CreateModel(web, reloaded.History, reloaded.RunningItems,
                        viewModel.SubAgentDisplays);
                    await model.HistoryLoaded;
                    await AssertRemoteBrowserOrderAsync(web, "Renamed child");
                }
            }
            finally { window.Close(); }
        });

    private static async Task AssertRemoteBrowserOrderAsync(ControllableWebViewControl web, string displayName)
    {
        var actual = await EvalAsync(web, """
            (() => {
              const root = document.getElementById('chat-history-container');
              const call = root.querySelector('details.chat-tool-group');
              const notice = root.querySelector('.chat-system-message');
              const result = Array.from(root.querySelectorAll('.chat-tool'))
                .find(e => e.textContent.includes('done'));
              const ids = Array.from(root.querySelectorAll('[id]')).map(e => e.id);
              return !!call && !!notice && !!result &&
                !!(call.compareDocumentPosition(notice) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                !!(notice.compareDocumentPosition(result) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                !result.closest('details.chat-tool-group') &&
                notice.querySelector('.chat-sender').textContent === 'system' &&
                document.getElementById('subagent-panel-inner').textContent.includes('DISPLAY_NAME') &&
                ids.length === new Set(ids).size;
            })()
            """.Replace("DISPLAY_NAME", displayName, StringComparison.Ordinal));
        Assert.Contains("true", actual, StringComparison.Ordinal);
    }

    private static AgentSessionSnapshot RemoteBrowserSnapshot(
        IReadOnlyList<JsonElement> history, IReadOnlyList<JsonElement> subagents) => new()
    {
        Information = new AgentInformation
        {
            AgentSessionId = "session", AgentId = "parent", Name = "parent",
            DisplayName = "Parent", Description = "Remote parent", AcceptsUserInput = false,
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {"kind":"prompt","name":"parent","model":{"id":"echo","provider":"echo","apiType":"Echo"}}
                """),
        },
        Usage = new Usage(),
        InputQueues = new AgentInputQueuesSnapshot { Revision = 0, Queues = [] },
        IsBusy = false, History = history, RunningItems = [], Subagents = subagents,
        Tools = [], Modals = [], ViewerCount = 1, ContinueInBackground = false,
    };

    private static async Task<(BrowserRemoteTransport Transport, RemoteAgentChat Chat)> AttachBrowserRemoteAsync(
        AgentSessionSnapshot snapshot)
    {
        var transport = new BrowserRemoteTransport();
        var attaching = RemoteAgentChat.AttachAsync(new RemoteAgentChatAttachOptions
        {
            Client = new RemoteAgentSessionClient(transport),
            OpenRequest = new AgentSessionOpenRequest
            {
                ProtocolVersion = Phantom.Workspaces.Llm.Remote.AgentSessionProtocol.Version, AgentSessionId = "session",
                ExpectedOwningProfileEntityId = "profile", ExpectedOwnershipGeneration = 2,
                OpenIntent = AgentSessionOpenIntent.Attach, AttachmentToken = "00112233445566778899aabbccddeeff",
                Capabilities = ["queue", "replay"],
            },
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
        });
        await transport.SendAsync(RemoteBrowserFrame(1, new SessionSnapshotEvent { Snapshot = snapshot }));
        return (transport, await attaching.WaitAsync(TimeSpan.FromSeconds(15)));
    }

    private static JsonElement RemoteBrowserFrame(long sequence, AgentSessionServerEvent value)
        => AgentSessionProtocolCodec.SerializeFrame(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                new RuntimeEpoch { Value = Guid.Parse("11111111-1111-1111-1111-111111111111") },
                sequence, Guid.NewGuid(), value));

    private sealed class BrowserRemoteTransport : ITransport, IMessageChannel
    {
        private readonly Channel<JsonElement> incoming = Channel.CreateUnbounded<JsonElement>();
        private readonly Channel<JsonElement> outgoing = Channel.CreateUnbounded<JsonElement>();

        public ChannelWriter<JsonElement> Writer => this.outgoing.Writer;
        public ChannelReader<JsonElement> Reader => this.incoming.Reader;
        public Task<IMessageChannel> ConnectToMessageChannelAsync(JsonElement request, CancellationToken ct = default)
            => Task.FromResult<IMessageChannel>(this);
        public Task<Stream> ConnectToStreamAsync(JsonElement request, CancellationToken ct = default)
            => throw new NotSupportedException();
        public ValueTask SendAsync(JsonElement frame) => this.incoming.Writer.WriteAsync(frame);
        public ValueTask DisposeAsync()
        {
            this.incoming.Writer.TryComplete();
            this.outgoing.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<(ControllableWebViewControl Web, Window Window)> ShowReadyBrowserAsync()
    {
        var web = new ControllableWebViewControl();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        web.Ready += (_, _) => ready.TrySetResult();
        var window = CreateOffscreenWindow(web);
        window.Show();
        web.HtmlShell = ShellHtml;
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return (web, window);
    }

    private static Window CreateOffscreenWindow(Control content) => new()
    {
        Width = 600,
        Height = 400,
        ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.Manual,
        Position = new PixelPoint(-4000, -4000),
        Content = content,
    };

    private static async Task<string> EvalAsync(ControllableWebViewControl web, string expression)
    {
        if (Projections.TryGetValue(web, out var model)) await model.DrainHistoryAsync();
        // Flushing alone only enqueues commands behind the active native publication.
        // Await the exact publication receipt before reading its DOM effects.
        await web.EndBatchAsync();
        return await web.InvokeScript(expression) ?? string.Empty;
    }

    private static string Message(string id, string text)
        => $"<div class=\"chat-message\" id=\"{id}\">"
            + $"<div class=\"chat-header\" id=\"{id}-header\"><span class=\"chat-sender\">assistant</span><span class=\"chat-meta\"></span></div>"
            + $"<div class=\"chat-contents\" id=\"{id}-contents\">"
            + $"<div class=\"chat-content chat-text\" id=\"{id}-c0\">{text}</div>"
            + "</div></div>";

    private static string MessageWithCopyTarget(string id, string text)
        => $"<div class=\"chat-message\" id=\"{id}\">"
            + $"<div class=\"chat-header\" id=\"{id}-header\"><span class=\"chat-sender\">assistant</span><span class=\"chat-meta\"></span></div>"
            + $"<div class=\"chat-contents\" id=\"{id}-contents\">"
            + $"<div class=\"chat-content chat-text\" data-copy-target id=\"{id}-c0\">{text}</div>"
            + "</div></div>";

    private static string MessageWithDetailsTarget(string id, string json)
        => $"<div class=\"chat-message\" id=\"{id}\">"
            + $"<div class=\"chat-header\" id=\"{id}-header\"><span class=\"chat-sender\">assistant</span><span class=\"chat-meta\"></span></div>"
            + $"<div class=\"chat-contents\" id=\"{id}-contents\">"
            + $"<div class=\"chat-content chat-text\" data-copy-target data-details-target=\"{json}\" data-inspect-target id=\"{id}-c0\">{json}</div>"
            + "</div></div>";

    private static string MessageWithTimestamp(string id, string utcIso)
        => $"<div class=\"chat-message\" id=\"{id}\">"
            + $"<div class=\"chat-header\" id=\"{id}-header\">"
            + "<span class=\"chat-sender\">assistant</span><span class=\"chat-meta\">"
            + $"<span class=\"chat-timestamp\" data-utc=\"{utcIso}\" id=\"{id}-ts\"></span></span>"
            + "</div>"
            + $"<div class=\"chat-contents\" id=\"{id}-contents\"></div>"
            + "</div>";

    private static string MessageWithHeaderAffordances(string id)
        => $"<div class=\"chat-message chat-assistant-message\" id=\"{id}\">"
            + $"<div class=\"chat-header\" id=\"{id}-header\">"
            + "<span class=\"chat-sender\">assistant</span><span class=\"chat-meta\">"
            + "<span class=\"chat-timestamp\" data-utc=\"2000-06-15T10:30:45.000Z\"></span></span></div>"
            + $"<div class=\"chat-contents\" id=\"{id}-contents\">"
            + $"<div class=\"chat-content chat-text\" data-copy-target data-inspect-target data-details-target=\"inspect payload\" id=\"{id}-c0\">text</div>"
            + $"<div class=\"chat-content chat-text\" data-inspect-target data-details-target=\"secondary payload\" id=\"{id}-c1\">more</div>"
            + $"<div class=\"chat-content chat-usage\" data-usage-inspect-target data-details-target=\"usage payload\" id=\"{id}-usage\"></div>"
            + "</div></div>";

    [Fact]
    public Task TimestampFormatter_InitOrder_NoTypeError()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var result = await EvalAsync(web, "typeof TimestampFormatter");
                Assert.Equal("\"object\"", result);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task TimestampFormatter_SameDay_FormatsTimeOnly()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var nowIso = await EvalAsync(web, "new Date().toISOString()");
                // nowIso is JSON-encoded, strip surrounding quotes
                var iso = nowIso.Trim('"');

                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithTimestamp("ts-0", iso)));

                var text = await EvalAsync(web, "document.getElementById('ts-0-ts').textContent");
                // Same-day format contains only a time component (colon between digits), no month names
                Assert.Matches(@"\d{1,2}:\d{2}", text.Trim('"'));
                Assert.DoesNotMatch(@"[A-Za-z]{3}", text.Trim('"'));
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task TimestampFormatter_DifferentDay_FormatsDateAndTime()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                // Year 2000 is guaranteed to be a different day from now
                var oldIso = "2000-06-15T10:30:00.000Z";
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithTimestamp("ts-1", oldIso)));

                var text = await EvalAsync(web, "document.getElementById('ts-1-ts').textContent");
                var stripped = text.Trim('"');
                // Different-day format contains a short month abbreviation
                Assert.Matches(@"[A-Za-z]{3}", stripped);
                // And a time component
                Assert.Matches(@"\d{1,2}:\d{2}", stripped);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task TimestampFormatter_InvalidDate_IsIgnored()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithTimestamp("ts-2", "not-a-date")));

                var text = await EvalAsync(web, "document.getElementById('ts-2-ts').textContent");
                // Formatter skips invalid dates; span has no original text content
                Assert.Equal("\"\"", text);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task TimestampFormatter_StreamingUpdate_FormatsNewSpan()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var oldIso = "2000-06-15T10:30:00.000Z";
                // Dynamically appended via the streaming update path - MutationObserver must format it
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                    "chat-history-container",
                    "append",
                    MessageWithTimestamp("ts-3", oldIso)));

                var text = await EvalAsync(web, "document.getElementById('ts-3-ts').textContent");
                var stripped = text.Trim('"');
                // If the MutationObserver is registered, the span is formatted (non-empty, contains month)
                Assert.NotEmpty(stripped);
                Assert.Matches(@"[A-Za-z]{3}", stripped);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ChatOutput_StreamingTokens_Batched()
        => this.fixture.InvokeAsync(async () =>
        {
            var web = new ControllableWebViewControl();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            web.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(web);
            try
            {
                window.Show();
                web.HtmlShell = ShellHtml;
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                
                for (int i = 0; i < 10; i++)
                {
                    web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                        "chat-history-container",
                        "append",
                        Message($"msg-{i}", $"token{i}")));
                    await Task.Delay(5);
                }

                await Task.Delay(50);

                var lastElementText = await EvalAsync(web, "document.getElementById('msg-9-c0')?.textContent || 'not-found'");
                Assert.Contains("token9", lastElementText, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ChatOutput_LongChat_RenderLatencyStable()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                for (int i = 0; i < 100; i++)
                {
                    web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                        "chat-history-container",
                        "append",
                        Message($"history-{i}", $"Historical message {i}")));
                }

                await Task.Delay(500);

                var startTime = DateTime.UtcNow;
                
                for (int i = 0; i < 50; i++)
                {
                    web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                        "chat-history-container",
                        "append",
                        Message($"stream-{i}", $"Streaming token {i}")));
                }

                var lastElementText = string.Empty;
                var attempts = 0;
                while (attempts < 100 && !lastElementText.Contains("Streaming token 49"))
                {
                    lastElementText = await EvalAsync(web, "document.getElementById('stream-49-c0')?.textContent || ''");
                    if (!lastElementText.Contains("Streaming token 49"))
                    {
                        await Task.Delay(10);
                    }
                    attempts++;
                }

                var elapsed = DateTime.UtcNow - startTime;
                
                Assert.Contains("Streaming token 49", lastElementText, StringComparison.Ordinal);
                Assert.True(elapsed.TotalMilliseconds < 2000, $"Render took {elapsed.TotalMilliseconds}ms, expected < 2000ms");
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ChatOutput_RenderGating_NoDroppedUpdates()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                for (int i = 0; i < 20; i++)
                {
                    web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(
                        "chat-history-container",
                        "append",
                        Message($"rapid-{i}", $"Token {i}")));
                    await Task.Delay(1);
                }

                await Task.Delay(500);

                for (int i = 0; i < 20; i++)
                {
                    var elementText = await EvalAsync(web, $"document.getElementById('rapid-{i}-c0')?.textContent || 'missing'");
                    Assert.Contains($"Token {i}", elementText, StringComparison.Ordinal);
                }
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task HistoryLoad_MultichunkHistory_AllItemsVisibleInDOM()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var history = new ObservableCollection<AgentChatHistoryItem>();
                for (var i = 0; i < 500; i++)
                {
                    history.Add(TextItem($"message {i}"));
                }

                using var model = CreateModel(web, history);
                await model.HistoryLoaded;

                var count = await EvalAsync(
                    web,
                    "document.querySelectorAll('#chat-history-container .chat-message').length.toString()");
                Assert.Equal("\"500\"", count);

                var order = await EvalAsync(
                    web,
                    "(function(){var m=document.querySelectorAll('#chat-history-container > .chat-message');"
                    + "return m[0].id + ',' + m[m.length-1].id;})()");
                Assert.Equal("\"history-0,history-499\"", order);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task LiveItem_AfterHistoryLoad_AppearsAfterLastHistoryItemOrGroup()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var history = new ObservableCollection<AgentChatHistoryItem>
                {
                    TextItem("first"),
                    TextItem("second"),
                };

                using var model = CreateModel(web, history);
                await model.HistoryLoaded;

                history.Add(TextItem("live message"));

                var previousSibling = await EvalAsync(
                    web,
                    "document.getElementById('history-2').previousElementSibling.id");
                Assert.Equal("\"history-1\"", previousSibling);

                var parent = await EvalAsync(
                    web,
                    "document.getElementById('history-2').parentElement.id");
                Assert.Equal("\"chat-history-container\"", parent);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ToolGroup_PromotedInLiveStream_SummaryAndBodyCorrect()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var history = new ObservableCollection<AgentChatHistoryItem>();
                using var model = CreateModel(web, history);
                await model.HistoryLoaded;

                history.Add(ToolCallItem("write_file", "call-1"));
                history.Add(ToolCallItem("write_file", "call-2"));

                var groupExists = await EvalAsync(web, "(document.getElementById('tool-group-0') !== null).toString()");
                Assert.Equal("\"true\"", groupExists);

                var summaryText = await EvalAsync(web, "document.getElementById('tool-group-0-summary').textContent");
                Assert.Contains("2", summaryText, StringComparison.Ordinal);

                var bodyMessages = await EvalAsync(
                    web,
                    "document.querySelectorAll('#tool-group-0-body .chat-message').length.toString()");
                // Issue #1225: grouped members no longer emit per-member <div class="chat-message">
                // frames — the group itself owns the single outer message frame.
                Assert.Equal("\"0\"", bodyMessages);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ToolGroup_PromotedInLiveStream_NoDanglingInsertAfterDiv()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var history = new ObservableCollection<AgentChatHistoryItem>();
                using var model = CreateModel(web, history);
                await model.HistoryLoaded;

                history.Add(ToolCallItem("write_file", "call-1"));
                history.Add(ToolCallItem("write_file", "call-2"));

                var danglingCount = await EvalAsync(
                    web,
                    "document.querySelectorAll('.insert-after, [id*=\"insert-after\"]').length.toString()");
                Assert.Equal("\"0\"", danglingCount);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task RunningItem_StartsEmpty_StreamingAppendsIntoContents()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var running = new ObservableCollection<AgentChatRunningItem>();
                using var model = CreateModel(web, [], running);
                await model.HistoryLoaded;

                var runningItem = new AgentChatRunningItem();
                running.Add(runningItem);

                var runId = ChatOutputHtmlRenderer.RunningItemId(model.GenerationId, 0);
                var wrapperParent = await EvalAsync(web, $"document.getElementById('{runId}').parentElement.id");
                Assert.Equal("\"running-items-container\"", wrapperParent);

                var initiallyEmpty = await EvalAsync(
                    web,
                    $"document.querySelectorAll('#{runId}-contents .chat-message').length.toString()");
                Assert.Equal("\"0\"", initiallyEmpty);

                runningItem.Items.Add(TextItem("streaming text"));

                var streamed = await EvalAsync(web, $"document.getElementById('{runId}-contents').textContent");
                Assert.Contains("streaming text", streamed, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task RunningItem_AssistantReplyAfterReadAgentResult_IsVisible()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var runningItem = new AgentChatRunningItem { AssistantRunId = "parent-run" };
                using var model = CreateModel(web, [], new ObservableCollection<AgentChatRunningItem> { runningItem });
                await model.HistoryLoaded;
                runningItem.Items.Add(ToolCallItem("read_agent", "c1") with { AssistantRunId = runningItem.AssistantRunId });
                runningItem.Items.Add(new AgentChatHistoryItem
                {
                    Role = ChatRole.Tool,
                    Contents = [new FunctionResultContent("c1", "child still working")],
                });
                foreach (var placeholder in new AgentChatHistoryItem[]
                {
                    new() { Role = ChatRole.Assistant },
                    TextItem(""),
                    TextItem(" \r\n "),
                })
                {
                    var index = runningItem.Items.Count;
                    runningItem.Items.Add(placeholder with { AssistantRunId = runningItem.AssistantRunId });
                    var messageId = ChatOutputHtmlRenderer.RunningMessageId(
                        ChatOutputHtmlRenderer.RunningItemId(model.GenerationId, 0), index);
                    Assert.Equal("true", await EvalAsync(web, $"document.getElementById('{messageId}') === null"));
                    runningItem.Items[index] = TextItem("Yes, reruns are still running.") with { AssistantRunId = runningItem.AssistantRunId };
                    await AssertVisibleReplyAsync(web, messageId, "Yes, reruns are still running.");
                    runningItem.Items[index] = TextItem("Yes, reruns are still running. Continued.") with { AssistantRunId = runningItem.AssistantRunId };
                    await AssertVisibleReplyAsync(web, messageId, "Continued.");
                }
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ChatOutput_ActiveRunCompletesAfterPlaceholderReply_ShowsReplyExactlyOnce()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var history = new ObservableCollection<AgentChatHistoryItem>();
                var run = new AgentChatRunningItem { AssistantRunId = "parent-run" };
                var running = new ObservableCollection<AgentChatRunningItem> { run };
                using var model = CreateModel(web, history, running);
                await model.HistoryLoaded;
                run.Items.Add(TextItem("") with { AssistantRunId = run.AssistantRunId });
                history.Add(TextItem("") with { AssistantRunId = run.AssistantRunId });
                var reply = TextItem("Parent reply after placeholder.") with { AssistantRunId = run.AssistantRunId };
                run.Items[0] = reply;
                var messageId = ChatOutputHtmlRenderer.RunningMessageId(
                    ChatOutputHtmlRenderer.RunningItemId(model.GenerationId, 0), 0);
                await AssertVisibleReplyAsync(web, messageId, "Parent reply");
                history[0] = reply;
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('.chat-text')).filter(element => element.textContent.includes('Parent reply after placeholder.')).length.toString()"));
                run.Items.Clear();
                running.Remove(run);
                await AssertVisibleReplyAsync(web, ChatOutputHtmlRenderer.MessageId(0), "Parent reply");
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('.chat-text')).filter(element => element.textContent.includes('Parent reply after placeholder.')).length.toString()"));
                Assert.Equal("\"1\"", await EvalAsync(web, "document.querySelectorAll('.chat-sender').length.toString()"));
            }
            finally
            {
                window.Close();
            }
        });

    private static async Task AssertVisibleReplyAsync(
        ControllableWebViewControl web,
        string messageId,
        string text)
    {
        var state = await EvalAsync(web, $$"""
            (() => {
              const message = document.getElementById('{{messageId}}');
              const content = message && message.querySelector('.chat-text');
              return JSON.stringify({
                visible: !!content && content.getClientRects().length > 0 &&
                  getComputedStyle(content).visibility === 'visible',
                text: content && content.textContent
              });
            })()
            """);
        Assert.Contains("\\\"visible\\\":true", state, StringComparison.Ordinal);
        Assert.Contains(text, state, StringComparison.Ordinal);
    }

    [Fact]
    public Task RunningPlaceholderBetweenCalls_BecomesVisibleAtEncounterPosition()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var run = new AgentChatRunningItem { AssistantRunId = "parent-run" };
                using var model = CreateModel(web, [], new ObservableCollection<AgentChatRunningItem> { run });
                await model.HistoryLoaded;
                run.Items.Add(ToolCallItem("first_tool", "c1") with { AssistantRunId = run.AssistantRunId });
                run.Items.Add(TextItem("") with { AssistantRunId = run.AssistantRunId });
                run.Items.Add(ToolCallItem("second_tool", "c2") with { AssistantRunId = run.AssistantRunId });
                run.Items[1] = TextItem("intervening parent reply") with { AssistantRunId = run.AssistantRunId };
                var messageId = ChatOutputHtmlRenderer.RunningMessageId(
                    ChatOutputHtmlRenderer.RunningItemId(model.GenerationId, 0), 1);
                await AssertVisibleReplyAsync(web, messageId, "intervening parent reply");
                var runId = ChatOutputHtmlRenderer.RunningItemId(model.GenerationId, 0);
                var firstCallId = ChatOutputHtmlRenderer.ContentId(ChatOutputHtmlRenderer.RunningMessageId(runId, 0), 0);
                var secondCallId = ChatOutputHtmlRenderer.ContentId(ChatOutputHtmlRenderer.RunningMessageId(runId, 2), 0);
                Assert.Equal("true", await EvalAsync(web, $$"""
                    (() => {
                      const first = document.getElementById('{{firstCallId}}');
                      const reply = document.getElementById('{{messageId}}');
                      const second = document.getElementById('{{secondCallId}}');
                      return first.textContent.includes('first_tool') && second.textContent.includes('second_tool') &&
                        !!(first.compareDocumentPosition(reply) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                        !!(reply.compareDocumentPosition(second) & Node.DOCUMENT_POSITION_FOLLOWING);
                    })()
                    """));
                Assert.Equal("\"2\"", await EvalAsync(web, "document.querySelectorAll('details.chat-tool-group').length.toString()"));
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task PlaceholderReply_ResultOwnershipRemainsExactlyOnceAcrossBoundaryChanges()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var run = new AgentChatRunningItem { AssistantRunId = "parent-run" };
                using var model = CreateModel(web, [], new ObservableCollection<AgentChatRunningItem> { run });
                await model.HistoryLoaded;
                run.Items.Add(ToolCallItem("read_agent", "c1") with { AssistantRunId = run.AssistantRunId });
                run.Items.Add(TextItem("") with { AssistantRunId = run.AssistantRunId });
                run.Items.Add(new AgentChatHistoryItem
                {
                    Role = ChatRole.Tool,
                    AssistantRunId = run.AssistantRunId,
                    Contents = [new FunctionResultContent("c1", "original-result-marker")],
                });
                var runId = ChatOutputHtmlRenderer.RunningItemId(model.GenerationId, 0);
                var replyId = ChatOutputHtmlRenderer.RunningMessageId(runId, 1);
                var resultId = ChatOutputHtmlRenderer.RunningMessageId(runId, 2);
                run.Items[1] = TextItem("parent reply") with { AssistantRunId = run.AssistantRunId };
                await AssertVisibleReplyAsync(web, replyId, "parent reply");
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('pre')).filter(element => element.textContent.includes('original-result-marker')).length.toString()"));
                Assert.Equal("true", await EvalAsync(web, $$"""
                    !!(document.getElementById('{{replyId}}').compareDocumentPosition(
                        document.getElementById('{{resultId}}')) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                    document.querySelectorAll('.chat-tool-result').length === 0
                    """));
                run.Items[2] = new AgentChatHistoryItem
                {
                    Role = ChatRole.Tool,
                    AssistantRunId = run.AssistantRunId,
                    Contents = [new FunctionResultContent("c1", "replacement-result-marker")],
                };
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('pre')).filter(element => element.textContent.includes('replacement-result-marker')).length.toString()"));
                Assert.DoesNotContain("original-result-marker", await EvalAsync(web, "document.getElementById('running-items-container').textContent"), StringComparison.Ordinal);
                run.Items[1] = TextItem(" ") with { AssistantRunId = run.AssistantRunId };
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('pre')).filter(element => element.textContent.includes('replacement-result-marker')).length.toString()"));
                Assert.Equal("true", await EvalAsync(web, $$"""
                    !document.getElementById('{{replyId}}') && !document.getElementById('{{resultId}}') &&
                    document.querySelectorAll('.chat-tool-result').length === 1
                    """));
                run.Items[1] = TextItem("reply again") with { AssistantRunId = run.AssistantRunId };
                await AssertVisibleReplyAsync(web, replyId, "reply again");
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('pre')).filter(element => element.textContent.includes('replacement-result-marker')).length.toString()"));
                run.Items.RemoveAt(2);
                Assert.DoesNotContain("result-marker", await EvalAsync(web, "document.getElementById('running-items-container').textContent"), StringComparison.Ordinal);
                run.Items[1] = TextItem("") with { AssistantRunId = run.AssistantRunId };
                run.Items.Add(new AgentChatHistoryItem
                {
                    Role = ChatRole.Tool,
                    AssistantRunId = run.AssistantRunId,
                    Contents = [new FunctionResultContent("c1", "reinjected-result-marker")],
                });
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('pre')).filter(element => element.textContent.includes('reinjected-result-marker')).length.toString()"));
                Assert.Equal("\"1\"", await EvalAsync(web, "document.querySelectorAll('.chat-tool-result').length.toString()"));
                run.Items[2] = new AgentChatHistoryItem
                {
                    Role = ChatRole.Tool,
                    AssistantRunId = run.AssistantRunId,
                    Contents = [new FunctionResultContent("c1", "updated-injected-result-marker")],
                };
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('pre')).filter(element => element.textContent.includes('updated-injected-result-marker')).length.toString()"));
                Assert.DoesNotContain("reinjected-result-marker", await EvalAsync(web, "document.getElementById('running-items-container').textContent"), StringComparison.Ordinal);
                run.Items[2] = new AgentChatHistoryItem
                {
                    Role = ChatRole.Tool,
                    AssistantRunId = run.AssistantRunId,
                    Contents = [new FunctionResultContent("unmatched", "unmatched-result-marker")],
                };
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('pre')).filter(element => element.textContent.includes('unmatched-result-marker')).length.toString()"));
                Assert.Equal("\"0\"", await EvalAsync(web, "document.querySelectorAll('.chat-tool-result').length.toString()"));
                Assert.DoesNotContain("updated-injected-result-marker", await EvalAsync(web, "document.getElementById('running-items-container').textContent"), StringComparison.Ordinal);
                run.Items[2] = new AgentChatHistoryItem
                {
                    Role = ChatRole.Tool,
                    AssistantRunId = run.AssistantRunId,
                    Contents = [new FunctionResultContent("c1", "matched-again-result-marker")],
                };
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('pre')).filter(element => element.textContent.includes('matched-again-result-marker')).length.toString()"));
                Assert.Equal("\"1\"", await EvalAsync(web, "document.querySelectorAll('.chat-tool-result').length.toString()"));
                Assert.DoesNotContain("unmatched-result-marker", await EvalAsync(web, "document.getElementById('running-items-container').textContent"), StringComparison.Ordinal);
                run.Items.RemoveAt(2);
                Assert.DoesNotContain("result-marker", await EvalAsync(web, "document.getElementById('running-items-container').textContent"), StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ResultOwnership_MultipleRemovalsKeepExactlyOnceResultsAndEncounterOrder()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var run = new AgentChatRunningItem { AssistantRunId = "parent-run" };
                using var model = CreateModel(web, [], new ObservableCollection<AgentChatRunningItem> { run });
                await model.HistoryLoaded;
                run.Items.Add(ToolCallItem("first_tool", "c1") with { AssistantRunId = run.AssistantRunId });
                run.Items.Add(TextItem("prose"));
                run.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = run.AssistantRunId, Contents = [new FunctionResultContent("c1", "first-result-marker")] });
                run.Items.Add(ToolCallItem("second_tool", "c2") with { AssistantRunId = run.AssistantRunId });
                run.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = run.AssistantRunId, Contents = [new FunctionResultContent("c2", "second-result-marker")] });
                var runId = ChatOutputHtmlRenderer.RunningItemId(model.GenerationId, 0);
                var firstCallId = ChatOutputHtmlRenderer.ContentId(ChatOutputHtmlRenderer.RunningMessageId(runId, 0), 0);
                var secondCallId = ChatOutputHtmlRenderer.ContentId(ChatOutputHtmlRenderer.RunningMessageId(runId, 3), 0);
                var firstResultMessageId = ChatOutputHtmlRenderer.RunningMessageId(runId, 2);
                run.Items.RemoveAt(1);
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('pre')).filter(element => element.textContent.includes('first-result-marker')).length.toString()"));
                Assert.Equal("true", await EvalAsync(web, $$"""
                    !document.getElementById('{{firstResultMessageId}}') &&
                    document.querySelectorAll('details.chat-tool-group').length === 1 &&
                    document.querySelectorAll('.chat-tool-result').length === 2 &&
                    !!(document.getElementById('{{firstCallId}}').compareDocumentPosition(
                        document.getElementById('{{secondCallId}}')) & Node.DOCUMENT_POSITION_FOLLOWING)
                    """));
                run.Items.RemoveAt(3);
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('pre')).filter(element => element.textContent.includes('first-result-marker')).length.toString()"));
                Assert.DoesNotContain("second-result-marker", await EvalAsync(web, "document.getElementById('running-items-container').textContent"), StringComparison.Ordinal);
                run.Items.RemoveAt(0);
                Assert.Equal("\"1\"", await EvalAsync(web,
                    "Array.from(document.querySelectorAll('pre')).filter(element => element.textContent.includes('first-result-marker')).length.toString()"));
                Assert.Equal("true", await EvalAsync(web, $$"""
                    document.querySelectorAll('.chat-tool-result').length === 0 &&
                    !!(document.getElementById('{{firstResultMessageId}}').compareDocumentPosition(
                        document.getElementById('{{secondCallId}}')) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                    (() => { const ids = Array.from(document.querySelectorAll('[id]')).map(element => element.id);
                      return ids.length === new Set(ids).size; })()
                    """));
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task RunningDescendantCommandFailure_WithExistingWrapper_RepairsWithoutDuplicateIds()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var running = new ObservableCollection<AgentChatRunningItem>();
                using var model = CreateModel(web, [], running);
                await model.HistoryLoaded;
                for (var index = 0; index < 3; index++)
                {
                    var run = new AgentChatRunningItem();
                    run.Items.Add(TextItem($"sibling reply {index}"));
                    running.Add(run);
                }
                var order = await EvalAsync(web, "Array.from(document.querySelectorAll('.chat-running-item')).map(element => element.id).join(',')");
                var runId = ChatOutputHtmlRenderer.RunningItemId(model.GenerationId, 1);
                var messageId = ChatOutputHtmlRenderer.RunningMessageId(runId, 0);
                foreach (var failedPath in new[]
                {
                    ChatOutputHtmlRenderer.ContentsContainerId(messageId),
                    ChatOutputHtmlRenderer.ContentId(messageId, 0),
                })
                {
                    var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnMessage(object? sender, string body)
                    {
                        using var document = JsonDocument.Parse(body);
                        var message = document.RootElement;
                        if (message.TryGetProperty("type", out var type) &&
                            type.GetString() == "commandFailed" &&
                            message.GetProperty("path").GetString() == failedPath)
                        {
                            model.NotifyInsertionFailed(failedPath);
                            failure.TrySetResult();
                        }
                    }
                    web.JavaScriptMessageReceived += OnMessage;
                    try
                    {
                        await EvalAsync(web, $"document.getElementById('{failedPath}').remove();'removed'");
                        web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(failedPath, "append", "<span>lost payload</span>"));
                        web.FlushPendingMessages();
                        await failure.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        await AssertVisibleReplyAsync(web, messageId, "sibling reply 1");
                        running[1].Items[0] = TextItem("sibling reply 1 continued");
                        await AssertVisibleReplyAsync(web, messageId, "continued");
                        Assert.Equal(order, await EvalAsync(web, "Array.from(document.querySelectorAll('.chat-running-item')).map(element => element.id).join(',')"));
                        Assert.Equal("true", await EvalAsync(web,
                            "(() => {const ids = Array.from(document.querySelectorAll('[id]')).map(element => element.id); return ids.length === new Set(ids).size;})()"));
                    }
                    finally
                    {
                        web.JavaScriptMessageReceived -= OnMessage;
                    }
                }
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ToolRun_InterleavedTextAndMixedCalls_KeepEncounterOrderInLiveBrowser()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var running = new ObservableCollection<AgentChatRunningItem>();
                using var model = CreateModel(web, [], running);
                await model.HistoryLoaded;
                var run = new AgentChatRunningItem { AssistantRunId = "run-interleaved" };
                running.Add(run);
                run.Items.Add(ToolCallItem("read", "c1") with { AssistantRunId = run.AssistantRunId });
                run.Items.Add(TextItem("between calls") with { AssistantRunId = run.AssistantRunId });
                run.Items.Add(new AgentChatHistoryItem
                {
                    Role = ChatRole.Assistant,
                    AssistantRunId = run.AssistantRunId,
                    Contents = [new TextContent("before write"), new FunctionCallContent("c2", "write")],
                });
                var order = await EvalAsync(web, """
                    (() => {
                      const group = document.querySelector('#running-items-container details.chat-tool-group');
                      const root = document.querySelector('#running-items-container');
                      const texts = Array.from(root.querySelectorAll('.chat-text'));
                      return JSON.stringify({
                        groups: root.querySelectorAll('details.chat-tool-group').length,
                        open: group.open,
                        items: root.querySelectorAll('details.chat-tool-group-item').length,
                        proseOutside: texts.every(t => !t.closest('details.chat-tool-group')),
                        summaries: Array.from(root.querySelectorAll('details.chat-tool-group > summary'))
                          .filter(s => !s.hidden).length,
                        total: group.querySelector('.tool-count-badge').textContent,
                        text: root.textContent
                      });
                    })()
                    """);
                Assert.Contains("\\\"groups\\\":2", order, StringComparison.Ordinal);
                Assert.Contains("\\\"open\\\":true", order, StringComparison.Ordinal);
                Assert.Contains("\\\"items\\\":2", order, StringComparison.Ordinal);
                Assert.Contains("\\\"proseOutside\\\":true", order, StringComparison.Ordinal);
                Assert.Contains("\\\"summaries\\\":2", order, StringComparison.Ordinal);
                Assert.Contains("1 calls", order, StringComparison.Ordinal);
                var read = order.IndexOf("read", StringComparison.Ordinal);
                var between = order.IndexOf("between calls", StringComparison.Ordinal);
                var beforeWrite = order.IndexOf("before write", StringComparison.Ordinal);
                var write = order.IndexOf("write", beforeWrite + "before write".Length, StringComparison.Ordinal);
                Assert.True(read < between && between < beforeWrite && beforeWrite < write);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task ToolRun_StreamingTextBecomesMixedCall_ReclassifiesIntoSingleGroup()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var running = new ObservableCollection<AgentChatRunningItem>();
                using var model = CreateModel(web, [], running);
                await model.HistoryLoaded;
                var run = new AgentChatRunningItem { AssistantRunId = "run-changing" };
                running.Add(run);
                run.Items.Add(TextItem("thinking") with { AssistantRunId = run.AssistantRunId });
                run.Items[0] = new AgentChatHistoryItem
                {
                    Role = ChatRole.Assistant,
                    AssistantRunId = run.AssistantRunId,
                    Contents = [new TextContent("thinking"), new FunctionCallContent("c1", "read")],
                };
                var state = await EvalAsync(web, """
                    (() => {
                      const root = document.querySelector('#running-items-container');
                      return JSON.stringify({ count: root.querySelectorAll('details.chat-tool-group-item').length,
                        proseOutside: !root.querySelector('.chat-text')?.closest('details.chat-tool-group-item'),
                        text: root.textContent });
                    })()
                    """);
                Assert.Contains("\\\"count\\\":1", state, StringComparison.Ordinal);
                Assert.Contains("\\\"proseOutside\\\":true", state, StringComparison.Ordinal);
                Assert.Contains("thinking", state, StringComparison.Ordinal);
                Assert.Contains("read", state, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task SubAgentPanel_Update_SentinelPresent_InnerReplaced()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var subAgents = new ObservableCollection<IRunningSubAgentDisplay>();
                using var model = CreateModel(web, [], subAgents: subAgents);
                await model.HistoryLoaded;

                var subAgent = new StubSubAgentDisplay("agent-1", "Research Agent");
                subAgents.Add(subAgent);

                var sentinelPresent = await EvalAsync(
                    web,
                    "(document.getElementById('subagent-panel-sentinel') !== null).toString()");
                Assert.Equal("\"true\"", sentinelPresent);

                var innerText = await EvalAsync(
                    web,
                    "document.getElementById('subagent-panel-inner')?.textContent || 'missing'");
                Assert.Contains("Research Agent", innerText, StringComparison.Ordinal);

                subAgent.Complete();

                sentinelPresent = await EvalAsync(
                    web,
                    "(document.getElementById('subagent-panel-sentinel') !== null).toString()");
                Assert.Equal("\"true\"", sentinelPresent);

                var innerGone = await EvalAsync(
                    web,
                    "(document.getElementById('subagent-panel-inner') === null).toString()");
                Assert.Equal("\"true\"", innerGone);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task HeadlessBrowser_CommandFailure_ReInsertStillTargetsRunningContainer()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                var running = new ObservableCollection<AgentChatRunningItem>();
                using var model = CreateModel(web, [], running);
                await model.HistoryLoaded;

                var runningItem = new AgentChatRunningItem();
                runningItem.Items.Add(TextItem("in flight"));
                running.Add(runningItem);
                await model.DrainHistoryAsync();

                var runId = ChatOutputHtmlRenderer.RunningItemId(model.GenerationId, 0);
                // Simulate the wrapper element being lost in the browser (the failure mode the
                // shell reports as commandFailed for subsequent commands targeting it).
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Remove(runId));
                var removed = await EvalAsync(web, $"(document.getElementById('{runId}') === null).toString()");
                Assert.Equal("\"true\"", removed);

                // Recovery: the model re-inserts using a stable Append into the persistent
                // running-items region rather than a sibling anchor.
                model.NotifyInsertionFailed(runId + "-contents");

                var wrapperParent = await EvalAsync(web, $"document.getElementById('{runId}').parentElement.id");
                Assert.Equal("\"running-items-container\"", wrapperParent);

                var contents = await EvalAsync(web, $"document.getElementById('{runId}-contents').textContent");
                Assert.Contains("in flight", contents, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "WebView")]
    public Task RunningCommandFailure_ActualControlRepairsOwnerAndIgnoresRetiredCallback(bool contentPath)
        => this.fixture.InvokeAsync(async () =>
        {
            using var progress = new AgentStartupProgress();
            var first = new AgentChatRunningItem();
            first.Items.Add(TextItem("first native owner"));
            first.Items.Add(TextItem("second native message"));
            var foreign = new AgentChatRunningItem();
            foreign.Items.Add(TextItem("independent native reading"));
            progress.RunningItems.Add(first);
            progress.RunningItems.Add(foreign);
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
                await model.HistoryLoaded;
                var owners = model.RunningModels.ToArray();
                var revision = first.OwnedItems.Revision;
                var occurrences = first.OwnedItems.CaptureTokens();
                var message = owners[0].MessageSlots[0].Model.ElementId;
                var failedPath = contentPath ? ChatOutputHtmlRenderer.ContentId(message, 0)
                    : ChatOutputHtmlRenderer.ContentsContainerId(message);
                await WaitForNativeHistoryConditionAsync(browser, $"document.getElementById('{failedPath}') !== null");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const root = document.getElementById('{{owners[1].ElementId}}');
                      const text = root.querySelector('.chat-text p').firstChild;
                      root.tabIndex = 0; root.focus();
                      getSelection().setBaseAndExtent(text, 15, text, 2);
                      window.failureForeign = { root, text };
                      document.getElementById('{{failedPath}}').remove();
                      return true;
                    })()
                    """));
                var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var failures = new List<string>();
                void ObserveFailure(object? sender, string body)
                {
                    using var document = JsonDocument.Parse(body);
                    var value = document.RootElement;
                    if (value.TryGetProperty("type", out var type))
                    {
                        if (type.GetString() is "error" or "commandFailed") failures.Add(body);
                        if (type.GetString() == "commandFailed" && value.GetProperty("path").GetString() == failedPath)
                            failed.TrySetResult(value.GetProperty("generation").GetString()!);
                    }
                }
                browser.JavaScriptMessageReceived += ObserveFailure;
                try
                {
                    control.UpdateContent(failedPath, ChatOutputUpdateLocation.Append, "<span>failed native command</span>");
                    Assert.Equal(model.GenerationId, await failed.Task.WaitAsync(TestContext.Current.CancellationToken));
                    await model.DrainHistoryAsync();
                    await WaitForNativeHistoryConditionAsync(browser,
                        $"document.getElementById('{message}')?.textContent.includes('first native owner') && " +
                        $"document.getElementById('{owners[0].ElementId}')?.textContent.includes('second native message')");
                }
                finally { browser.JavaScriptMessageReceived -= ObserveFailure; }
                Assert.Single(failures);
                Assert.Equal(owners, model.RunningModels);
                Assert.Equal(revision, first.OwnedItems.Revision);
                Assert.Equal(occurrences.Select(token => token.Message),
                    first.OwnedItems.CaptureTokens().Select(token => token.Message));
                first.Items[0] = TextItem("continued native owner");
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    $"document.getElementById('{message}')?.textContent.includes('continued native owner')");
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const old = window.failureForeign, selection = getSelection();
                      const ids = [...document.querySelectorAll('[id]')].map(node => node.id);
                      return old.root === document.getElementById('{{owners[1].ElementId}}') &&
                        document.activeElement === old.root && selection.anchorNode === old.text &&
                        selection.focusNode === old.text && selection.anchorOffset === 15 && selection.focusOffset === 2 &&
                        ids.length === new Set(ids).size &&
                        [...document.querySelectorAll('.chat-running-item')].map(node => node.id).join(',') ===
                          '{{owners[0].ElementId}},{{owners[1].ElementId}}';
                    })()
                    """));
                model.Dispose();
                await model.HistoryProjectionSettled;
                var publication = model.SinkPublicationsSettled;
                model.NotifyInsertionFailed(failedPath);
                Assert.Same(publication, model.SinkPublicationsSettled);
                Assert.Equal(0, model.PendingSinkRecords);
                Assert.Equal(0, model.PendingSinkBytes);
            }
            finally
            {
                if (model is not null)
                {
                    model.Dispose();
                    await model.HistoryProjectionSettled;
                }
                window.Close();
            }
        });

    [Fact]
    [Trait("Category", "WebView")]
    public Task ScrollState_ProgrammaticHeightGrowthWithoutUserGesture_DoesNotLatchAutoScrollOff()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, scrollStates) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                await MakePageScrollableAndScrollToBottomAsync(web);
                scrollStates.Clear();

                // Programmatic append that grows document.body.scrollHeight WITHOUT any user gesture
                // (no wheel/touch/keydown/mousedown). The listener must treat the resulting scroll
                // transient as programmatic: re-stick to the new bottom and post no atBottom:false.
                await EvalAsync(web, "(function(){var d=document.createElement('div');d.style.height='1000px';d.id='grow-1';document.body.appendChild(d);})();'x'");
                await WaitForFrameSyncAsync(web);

                Assert.DoesNotContain(false, scrollStates);

                var nearBottom = await EvalAsync(web, "((window.innerHeight + window.scrollY) >= (document.body.scrollHeight - 24)).toString()");
                Assert.Contains("true", nearBottom, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    [Trait("Category", "WebView")]
    public Task AutoScroll_UserScrollsUp_DisablesAutoScroll()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, scrollStates) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                await MakePageScrollableAndScrollToBottomAsync(web);
                scrollStates.Clear();

                // Simulate a genuine user gesture (wheel) followed by a scroll-up. The listener
                // must post scrollState { atBottom: false } so the host can latch auto-scroll off.
                await EvalAsync(web, "window.dispatchEvent(new WheelEvent('wheel',{deltaY:-100}));window.scrollTo(0,0);'x'");
                await WaitForFrameSyncAsync(web);

                Assert.Contains(false, scrollStates);
            }
            finally
            {
                window.Close();
            }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Category", "WebView")]
    public Task AutoScroll_QueuedAutomaticCommandPreservesNativeReading_ExplicitRequestStillFollows(
        bool selected, bool duringMutation)
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, _) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                await EvalAsync(web, """
                    document.body.insertAdjacentHTML('beforeend',
                      '<div class="chat-message" id="automatic-scroll-reader" tabindex="0" style="height:40px">selected native reading</div>');
                    'x'
                    """);
                await MakePageScrollableAndScrollToBottomAsync(web);
                var unchanged = await EvalAsync(web, $$"""
                    (() => {
                      if ({{JsonSerializer.Serialize(duringMutation)}})
                        window.hostBridge.receiveMessage(JSON.stringify({type:'remove',path:'absent-owned-scroll-probe'}));
                      if ({{JsonSerializer.Serialize(selected)}}) {
                        const owner = document.getElementById('automatic-scroll-reader');
                        owner.focus({preventScroll:true});
                        const range = document.createRange();
                        range.selectNodeContents(owner);
                        getSelection().removeAllRanges();
                        getSelection().addRange(range);
                      } else {
                        window.dispatchEvent(new WheelEvent('wheel',{deltaY:-100}));
                        window.scrollBy(0,-100);
                      }
                      const before = window.scrollY;
                      window.hostBridge.receiveMessage({{JsonSerializer.Serialize(ChatOutputBrowserCommands.ScrollAutomatically())}});
                      return (window.scrollY === before).toString();
                    })()
                    """);
                Assert.Equal("true", JsonSerializer.Deserialize<string>(unchanged));
                await WaitForFrameSyncAsync(web);
                if (selected)
                    Assert.Equal("selected native reading",
                        JsonSerializer.Deserialize<string>(await EvalAsync(web, "getSelection().toString()")));
                else
                    Assert.Equal("false", JsonSerializer.Deserialize<string>(
                        await EvalAsync(web, "((innerHeight+scrollY)>=document.body.scrollHeight-24).toString()")));

                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Scroll());
                web.EndBatch();
                await WaitForFrameSyncAsync(web);
                Assert.Equal("true", JsonSerializer.Deserialize<string>(
                    await EvalAsync(web, "((innerHeight+scrollY)>=document.body.scrollHeight-24).toString()")));

                await EvalAsync(web, "getSelection().removeAllRanges();'x'");
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update("chat-history-container", "append",
                    "<div style='height:1800px'>continued automatic output</div>"));
                web.PostMessageToJavaScript(ChatOutputBrowserCommands.ScrollAutomatically());
                web.EndBatch();
                await WaitForFrameSyncAsync(web);
                Assert.Equal("true", JsonSerializer.Deserialize<string>(
                    await EvalAsync(web, "((innerHeight+scrollY)>=document.body.scrollHeight-24).toString()")));
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("none")]
    [InlineData("stale")]
    [InlineData("during")]
    [InlineData("before-pending-scroll")]
    [Trait("Category", "WebView")]
    public Task AutoScroll_OnlyANewUserGestureOverridesAnInFlightHostMutation(string gesture)
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, scrollStates) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                await MakePageScrollableAndScrollToBottomAsync(web);
                scrollStates.Clear();
                await EvalAsync(web, $$"""
                    (() => {
                      if ({{JsonSerializer.Serialize(gesture)}} === 'stale')
                        window.dispatchEvent(new WheelEvent('wheel', {deltaY:-100}));
                      if ({{JsonSerializer.Serialize(gesture)}} === 'before-pending-scroll') {
                        window.dispatchEvent(new WheelEvent('wheel', {deltaY:-100}));
                        window.scrollTo(0, 0);
                      }
                      window.hostBridge.receiveMessage(JSON.stringify({
                        type:'remove', path:'absent-owned-scroll-probe'
                      }));
                      if ({{JsonSerializer.Serialize(gesture)}} === 'during')
                        window.dispatchEvent(new WheelEvent('wheel', {deltaY:-100}));
                      window.scrollTo(0, 0);
                      window.dispatchEvent(new Event('scroll'));
                    })();
                    'x'
                    """);
                await WaitForFrameSyncAsync(web);
                Assert.Equal(gesture is "during" or "before-pending-scroll",
                    scrollStates.Contains(false));
                Assert.Equal(gesture is "during" or "before-pending-scroll" ? "true" : "false",
                    JsonSerializer.Deserialize<string>(
                        await EvalAsync(web, "(window.scrollY === 0).toString()")));
            }
            finally { window.Close(); }
        });

    [Fact]
    [Trait("Category", "WebView")]
    public Task AutoScroll_UserScrollsBackToBottom_ReEnablesAutoScroll()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, scrollStates) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                await MakePageScrollableAndScrollToBottomAsync(web);

                // User scrolls up first (mark auto-scroll off).
                await EvalAsync(web, "window.dispatchEvent(new WheelEvent('wheel',{deltaY:-100}));window.scrollTo(0,0);'x'");
                await WaitForFrameSyncAsync(web);
                scrollStates.Clear();

                // Then the user scrolls back down to the bottom with a real gesture.
                await EvalAsync(web, "window.dispatchEvent(new WheelEvent('wheel',{deltaY:100}));window.scrollTo(0,document.body.scrollHeight);'x'");
                await WaitForFrameSyncAsync(web);

                Assert.Contains(true, scrollStates);
                Assert.DoesNotContain(false, scrollStates);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    [Trait("Category", "WebView")]
    public Task AutoScroll_SubAgentPanelAppendedWhileAtBottom_RemainsEnabledAndScrollsToNewBottom()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, scrollStates) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                // Fill the history so the page is scrollable and land at the bottom.
                var history = new ObservableCollection<AgentChatHistoryItem>();
                for (var i = 0; i < 30; i++)
                {
                    history.Add(TextItem($"message {i}"));
                }

                var subAgents = new ObservableCollection<IRunningSubAgentDisplay>();
                using var model = CreateModel(web, history, subAgents: subAgents);
                await model.HistoryLoaded;
                await MakePageScrollableAndScrollToBottomAsync(web);
                scrollStates.Clear();

                // Append the sub-agent panel via the real transformer path.
                subAgents.Add(new StubSubAgentDisplay("agent-1", "Research Agent"));
                await WaitForFrameSyncAsync(web);

                // Fix A: no atBottom:false messages posted; the WebView remains at the new bottom.
                Assert.DoesNotContain(false, scrollStates);

                var nearBottom = await EvalAsync(web, "((window.innerHeight + window.scrollY) >= (document.body.scrollHeight - 24)).toString()");
                Assert.Contains("true", nearBottom, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    [Trait("Category", "WebView")]
    public Task AutoScroll_SubAgentPanelAppendedAfterUserScrolledUp_DoesNotForceScroll()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, scrollStates) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                var history = new ObservableCollection<AgentChatHistoryItem>();
                for (var i = 0; i < 30; i++)
                {
                    history.Add(TextItem($"message {i}"));
                }

                var subAgents = new ObservableCollection<IRunningSubAgentDisplay>();
                // Use a gated sink that mirrors AgentChatOutputControl's production behaviour:
                // ScrollToBottom is short-circuited whenever the host-tracked AutoScrollEnabled is
                // false. This is essential for the "user scrolled up" scenario — without the gate,
                // the transformer's request would re-stick the viewport and defeat fix B.
                var gate = new GatedBrowserSink(web);
                using var model = new ChatOutputHtmlModel(
                    history,
                    [],
                    () => true,
                    gate,
                    subAgents: subAgents);
                await model.HistoryLoaded;
                await MakePageScrollableAndScrollToBottomAsync(web);

                // User scrolls up (real gesture). The host would set AutoScrollEnabled=false on
                // seeing scrollState { atBottom: false }. Reflect that in the sink gate here.
                await EvalAsync(web, "window.dispatchEvent(new WheelEvent('wheel',{deltaY:-100}));window.scrollTo(0,0);'x'");
                await WaitForFrameSyncAsync(web);
                gate.AutoScrollEnabled = false;
                var scrollYBefore = await EvalAsync(web, "window.scrollY.toString()");
                scrollStates.Clear();

                // Sub-agent append while auto-scroll is off. The sink drops ScrollToBottom so no
                // programmatic scroll is issued; the JS-side guard also holds wasAtBottom=false, so
                // the transient scroll from scrollHeight growth does not re-stick either.
                subAgents.Add(new StubSubAgentDisplay("agent-2", "Late Agent"));
                await WaitForFrameSyncAsync(web);

                // The viewport must remain where the user left it (near scrollY=0), NOT at bottom.
                var nearBottomAfter = await EvalAsync(web, "((window.innerHeight + window.scrollY) >= (document.body.scrollHeight - 24)).toString()");
                Assert.Contains("false", nearBottomAfter, StringComparison.Ordinal);
                // No scrollState { atBottom: true } message should be posted from a programmatic
                // transient after the user has already opted out.
                Assert.DoesNotContain(true, scrollStates);
                _ = scrollYBefore;
            }
            finally
            {
                window.Close();
            }
        });

    private static async Task<(ControllableWebViewControl Web, Window Window, System.Collections.Generic.List<bool> ScrollStates)> ShowReadyBrowserWithScrollCaptureAsync()
    {
        var web = new ControllableWebViewControl();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scrollStates = new System.Collections.Generic.List<bool>();
        web.Ready += (_, _) => ready.TrySetResult();
        web.JavaScriptMessageReceived += (_, body) =>
        {
            if (body.Contains("\"scrollState\"", StringComparison.Ordinal))
            {
                var atBottom = body.Contains("\"atBottom\":true", StringComparison.Ordinal);
                scrollStates.Add(atBottom);
            }
        };
        var window = CreateOffscreenWindow(web);
        window.Show();
        web.HtmlShell = ShellHtml;
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return (web, window, scrollStates);
    }

    /// <summary>
    /// Message-based synchronization barrier: post a marker through the page's own bridge and
    /// wait for it. When the marker arrives, every JavaScript task queued before us — including
    /// any pending scroll-event handlers — has already run. Also flushes any pending
    /// PostMessageToJavaScript auto-batch so the marker's InvokeScript runs after them.
    /// </summary>
    private static Task WaitForFrameSyncAsync(ControllableWebViewControl web)
        => WaitForFrameObservationAsync(web, awaitPublication: true);

    private static async Task WaitForHeldPublicationFrameAsync(ControllableWebViewControl web, Task receipt)
    {
        Assert.False(receipt.IsCompleted);
        // Observe the applied DOM without waiting for or retiring the receipt deliberately held by this fixture.
        await WaitForFrameObservationAsync(web, awaitPublication: false);
        Assert.False(receipt.IsCompleted);
    }

    private static async Task WaitForFrameObservationAsync(ControllableWebViewControl web, bool awaitPublication)
    {
        var syncId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? _, string body)
        {
            if (body.Contains(syncId, StringComparison.Ordinal))
            {
                tcs.TrySetResult();
            }
        }

        web.JavaScriptMessageReceived += Handler;
        try
        {
            var script = $"requestAnimationFrame(function(){{requestAnimationFrame(function(){{window.chrome.webview.postMessage(JSON.stringify({{type:'testSync',id:'{syncId}'}}));}});}});'x'";
            if (awaitPublication)
            {
                web.EndBatch();
                await EvalAsync(web, script);
            }
            else
            {
                await web.InvokeScript(script);
            }
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            web.JavaScriptMessageReceived -= Handler;
        }
    }

    private static async Task MakePageScrollableAndScrollToBottomAsync(ControllableWebViewControl web)
    {
        // Force a scrollable body and land at the bottom, then drain any scroll events this triggers
        // before the caller starts capturing. Flush any queued PostMessageToJavaScript batch so the
        // subsequent InvokeScript doesn't race the batch's dispatcher timer.
        web.EndBatch();
        await EvalAsync(web, "document.body.style.minHeight='1200px';window.scrollTo(0,document.body.scrollHeight);'x'");
        await WaitForFrameSyncAsync(web);
    }

    private static ChatOutputHtmlModel CreateModel(
        ControllableWebViewControl web,
        IReadOnlyList<AgentChatHistoryItem> history,
        IReadOnlyList<AgentChatRunningItem>? running = null,
        IReadOnlyList<IRunningSubAgentDisplay>? subAgents = null,
        bool automaticScroll = false,
        Action<Task>? publicationAdmitted = null)
    {
        var sink = new BrowserSink(web, automaticScroll) { PublicationAdmitted = publicationAdmitted };
        var model = new ChatOutputHtmlModel(
            history,
            running ?? [],
            () => true,
            sink,
            subAgents: subAgents);
        Projections.Remove(web);
        Projections.Add(web, model);
        return model;
    }

    private static AgentChatHistoryItem TextItem(string text)
        => new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] };

    private static AgentChatHistoryItem ToolCallItem(string toolName, string callId)
        => new()
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent(callId, toolName, new Dictionary<string, object?>())],
        };

    /// <summary>
    /// Bridges <see cref="IChatOutputHtmlSink"/> operations to the real browser by posting the
    /// same JSON commands the production control emits.
    /// </summary>
    private sealed class BrowserSink : IChatOutputHtmlSink
    {
        public bool SupportsCanonicalSource => true;
        public async Task RetirePreparedContentAsync()
            => await this.web.RetireGenerationAsync(this.generation);

        private readonly ControllableWebViewControl web;
        private readonly string generation = Guid.NewGuid().ToString("N");
        private readonly bool automaticScroll;

        public BrowserSink(ControllableWebViewControl web, bool automaticScroll = false)
        {
            this.web = web;
            this.automaticScroll = automaticScroll;
            this.web.PostMessageToJavaScript(ChatOutputBrowserCommands.BeginGeneration(this.generation));
        }

        public void BeginBatch() => this.web.BeginBatch();
        public void EndBatch() => this.web.EndBatch();
        internal Func<Task>? PublicationGate;
        internal Action<Task>? PublicationAdmitted;
        public async Task EndBatchAsync()
        {
            var receipt = this.web.EndBatchAsync();
            this.PublicationAdmitted?.Invoke(receipt);
            await receipt;
            if (this.PublicationGate is { } gate) await gate();
        }

        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => this.web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(path, ToWireLocation(location), content, this.generation));

        public void RemoveContent(string path)
            => this.web.PostMessageToJavaScript(ChatOutputBrowserCommands.Remove(path));

        public Action PrepareUpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            var command = ChatOutputBrowserCommands.Update(path, ToWireLocation(location), content, this.generation);
            return () => this.web.PostMessageToJavaScript(command);
        }

        public IEnumerable<ChatOutputPreparedMutation> PrepareUpdateParts(string path, ChatOutputUpdateLocation location, string content)
            => ChatOutputDomCommands.Update(path, ToWireLocation(location), content, this.generation)
                .Select(command => new ChatOutputPreparedMutation(
                    () => this.web.PostMessageToJavaScript(command), ChatOutputDomCommands.EncodedBytes(command) + 512));

        public IEnumerable<ChatOutputPreparedMutation> PrepareTextUpdateParts(string path, ChatOutputUpdateLocation location,
            string elementId, IEnumerable<string> text)
            => ChatOutputDomCommands.TextUpdate(path, ToWireLocation(location), elementId, text, this.generation)
                .Select(command => new ChatOutputPreparedMutation(
                    () => this.web.PostMessageToJavaScript(command), ChatOutputDomCommands.EncodedBytes(command) + 512));

        public IEnumerable<ChatOutputPreparedMutation> PrepareSourceParts(string path, ChatOutputUpdateLocation location,
            IEnumerable<ChatOutputSourceOperation> source)
            => ChatOutputDomCommands.SourceUpdate(path, ToWireLocation(location), source, this.generation)
                .Select(command => new ChatOutputPreparedMutation(
                    () => this.web.PostMessageToJavaScript(command), ChatOutputDomCommands.EncodedBytes(command) + 512));

        public Action PrepareRemoveContent(string path)
        {
            var command = ChatOutputBrowserCommands.Remove(path);
            return () => this.web.PostMessageToJavaScript(command);
        }

        public void PatchToolContent(ChatOutputToolContentPatch patch)
            => this.web.PostMessageToJavaScript(ChatOutputBrowserCommands.PatchToolContent(patch, this.generation));

        public void PatchActivity(ChatOutputActivityPatch patch)
        {
            foreach (var command in ChatOutputBrowserCommands.Activity(patch, this.generation))
                this.web.PostMessageToJavaScript(command);
        }

        public IEnumerable<ChatOutputPreparedMutation> PrepareActivityParts(ChatOutputActivityPatch patch)
            => ChatOutputBrowserCommands.Activity(patch, this.generation).Select(command =>
                new ChatOutputPreparedMutation(() => this.web.PostMessageToJavaScript(command),
                    ChatOutputDomCommands.EncodedBytes(command) + 512));

        public Action PreparePatchToolContent(ChatOutputToolContentPatch patch)
        {
            var command = ChatOutputBrowserCommands.PatchToolContent(patch, this.generation);
            return () => this.web.PostMessageToJavaScript(command);
        }

        public IEnumerable<ChatOutputPreparedMutation> PreparePatchParts(ChatOutputToolContentPatch patch)
            => ChatOutputDomCommands.Patch(patch, this.generation)
                .Select(command => new ChatOutputPreparedMutation(
                    () => this.web.PostMessageToJavaScript(command), ChatOutputDomCommands.EncodedBytes(command) + 512));

        public void MoveContent(ChatOutputContentMove move)
            => this.web.PostMessageToJavaScript(ChatOutputBrowserCommands.MoveContent(move, this.generation));

        public Action PrepareMoveContent(ChatOutputContentMove move)
        {
            var command = ChatOutputBrowserCommands.MoveContent(move, this.generation);
            return () => this.web.PostMessageToJavaScript(command);
        }

        public void ScrollToBottom()
            => this.web.PostMessageToJavaScript(this.automaticScroll
                ? ChatOutputBrowserCommands.ScrollAutomatically() : ChatOutputBrowserCommands.Scroll());

        private static string ToWireLocation(ChatOutputUpdateLocation location) => location switch
        {
            ChatOutputUpdateLocation.Replace => "replace",
            ChatOutputUpdateLocation.Before => "before",
            ChatOutputUpdateLocation.After => "after",
            ChatOutputUpdateLocation.Append => "append",
            ChatOutputUpdateLocation.Prepend => "prepend",
            ChatOutputUpdateLocation.HistoryPosition => "history-position",
            ChatOutputUpdateLocation.ToolSegmentOwner => "tool-segment-owner",
            _ => throw new ArgumentOutOfRangeException(nameof(location), location, null),
        };
    }

    /// <summary>
    /// <see cref="IChatOutputHtmlSink"/> mirroring <c>AgentChatOutputControl</c>'s production
    /// gating: ScrollToBottom is dropped when <see cref="AutoScrollEnabled"/> is false, matching
    /// the host contract that JS scroll commands are only posted while auto-scroll is active.
    /// </summary>
    private sealed class GatedBrowserSink : IChatOutputHtmlSink
    {
        private readonly ControllableWebViewControl web;
        private readonly string generation = Guid.NewGuid().ToString("N");

        public GatedBrowserSink(ControllableWebViewControl web)
        {
            this.web = web;
            this.web.PostMessageToJavaScript(ChatOutputBrowserCommands.BeginGeneration(this.generation));
        }

        public void BeginBatch() => this.web.BeginBatch();
        public void EndBatch() => this.web.EndBatch();
        public Task EndBatchAsync() => this.web.EndBatchAsync();

        public IEnumerable<ChatOutputPreparedMutation> PrepareUpdateParts(string path, ChatOutputUpdateLocation location, string content)
            => ChatOutputDomCommands.Update(path, ToWireLocation(location), content, this.generation)
                .Select(command => new ChatOutputPreparedMutation(
                    () => this.web.PostMessageToJavaScript(command), ChatOutputDomCommands.EncodedBytes(command) + 512));

        public IEnumerable<ChatOutputPreparedMutation> PreparePatchParts(ChatOutputToolContentPatch patch)
            => ChatOutputDomCommands.Patch(patch, this.generation)
                .Select(command => new ChatOutputPreparedMutation(
                    () => this.web.PostMessageToJavaScript(command), ChatOutputDomCommands.EncodedBytes(command) + 512));

        public bool AutoScrollEnabled { get; set; } = true;

        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => this.web.PostMessageToJavaScript(ChatOutputBrowserCommands.Update(path, ToWireLocation(location), content, this.generation));

        public void RemoveContent(string path)
            => this.web.PostMessageToJavaScript(ChatOutputBrowserCommands.Remove(path));

        public Action PrepareUpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            var command = ChatOutputBrowserCommands.Update(path, ToWireLocation(location), content, this.generation);
            return () => this.web.PostMessageToJavaScript(command);
        }

        public Action PrepareRemoveContent(string path)
        {
            var command = ChatOutputBrowserCommands.Remove(path);
            return () => this.web.PostMessageToJavaScript(command);
        }

        public void PatchToolContent(ChatOutputToolContentPatch patch)
            => this.web.PostMessageToJavaScript(ChatOutputBrowserCommands.PatchToolContent(patch, this.generation));

        public Action PreparePatchToolContent(ChatOutputToolContentPatch patch)
        {
            var command = ChatOutputBrowserCommands.PatchToolContent(patch, this.generation);
            return () => this.web.PostMessageToJavaScript(command);
        }

        public void ScrollToBottom()
        {
            if (!this.AutoScrollEnabled)
            {
                return;
            }

            this.web.PostMessageToJavaScript(ChatOutputBrowserCommands.Scroll());
        }

        private static string ToWireLocation(ChatOutputUpdateLocation location) => location switch
        {
            ChatOutputUpdateLocation.Replace => "replace",
            ChatOutputUpdateLocation.Before => "before",
            ChatOutputUpdateLocation.After => "after",
            ChatOutputUpdateLocation.Append => "append",
            ChatOutputUpdateLocation.Prepend => "prepend",
            ChatOutputUpdateLocation.HistoryPosition => "history-position",
            ChatOutputUpdateLocation.ToolSegmentOwner => "tool-segment-owner",
            _ => throw new ArgumentOutOfRangeException(nameof(location), location, null),
        };
    }

    private sealed class StubSubAgentDisplay : IRunningSubAgentDisplay
    {
        private AgentChatCompletionState completionState = AgentChatCompletionState.Running;

        public StubSubAgentDisplay(string agentId, string displayName)
        {
            this.AgentId = agentId;
            this.DisplayName = displayName;
        }

        public string AgentId { get; }

        public string DisplayName { get; }

        public string Description { get; } = string.Empty;

        public AgentChatCompletionState CompletionState => this.completionState;

        public IReadOnlyList<SubAgentActivityLine> RecentActivity { get; init; } = [];

        public IReadOnlyList<IRunningSubAgentDisplay> SubAgents => [];

        public event EventHandler? ActivityChanged;

        public event EventHandler? CompletionStateChanged;

        public void Complete()
        {
            this.completionState = AgentChatCompletionState.Succeeded;
            this.CompletionStateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void RaiseActivityChanged() => this.ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string LoadShellHtml()
    {
        var assembly = typeof(ChatOutputBrowserCommands).Assembly;
        var resourceName = Array.Find(
            assembly.GetManifestResourceNames(),
            name => name.EndsWith("chat-output-shell.html", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Embedded chat-output-shell.html resource was not found.");
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("Could not open the chat-output-shell.html resource stream.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
