using System.Globalization;
using System.Reflection;
using System.Text.Json;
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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualMixedAppend_NonflatDuplicateRetainsNativeLeaves(bool run)
        => this.fixture.InvokeAsync(async () =>
        {
            var producer = new AgentRunningItems(new());
            var source = new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant, AssistantRunId = run ? "nonflat-native" : null,
                Contents = [new TextContent("retained narration"), new FunctionCallContent("a", "read",
                    new Dictionary<string, object?> { ["complete"] = "original retained arguments" })],
            };
            var running = producer.Create(source);
            using var progress = new AgentStartupProgress();
            progress.RunningItems.Add(running);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = Assert.IsType<ControllableWebViewControl>(typeof(AgentChatOutputControl)
                .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control));
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                await control.BrowserReadyCompleted;
                model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control));
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                await browser.EndBatchAsync();
                var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
                Assert.Null(slot.Group);
                await browser.InvokeScript("""
                    window.nonflatCall=document.querySelector('.chat-tool-call');
                    for(let node=nonflatCall;node;node=node.parentElement?.closest('details'))node.open=true;
                    true
                    """);
                await WaitForNativeHistoryConditionAsync(browser, "nonflatCall.querySelector('pre') !== null");
                await browser.InvokeScript("""
                    const body=nonflatCall.querySelector('pre'),
                      text=document.createTreeWalker(body,NodeFilter.SHOW_TEXT).nextNode(),
                      focus=nonflatCall.querySelector('summary');
                    focus.tabIndex=0;focus.focus();getSelection().setBaseAndExtent(text,3,text,1);
                    window.nonflatRetained={body,text,focus};true
                    """);
                var tokens = running.OwnedItems.CaptureTokens()[0];
                var revision = running.OwnedItems.Revision;
                AIContent[] contents = [new FunctionResultContent("a", "first winner"),
                    new FunctionCallContent("a", "write"), new FunctionResultContent("a", "shadow")];
                Assert.True(producer.ApplyDeltas(running, new(revision, revision + 1,
                    [new(tokens.Message, RunningMessageChangeKind.Replace, 0, -1, source with { Contents = [] },
                        contents.Select((content, index) => new RunningContentDelta(new(tokens.LastContent + index + 1),
                            RunningContentChangeKind.Append, 2 + index, content)).ToArray(), IsContentDelta: true)])));
                await model.DrainHistoryAsync();
                await browser.EndBatchAsync();
                Assert.Equal("true", await EvalAsync(browser, """
                    (() => {
                      const calls=[...document.querySelectorAll('.chat-tool-call')],old=nonflatRetained,selection=getSelection();
                      return calls.length===2 && calls[0]===nonflatCall && calls[0]!==calls[1] &&
                        nonflatCall.querySelector('pre')===old.body && document.activeElement===old.focus &&
                        selection.anchorNode===old.text && selection.anchorOffset===3 &&
                        selection.focusNode===old.text && selection.focusOffset===1 &&
                        calls.every(call => {
                          const result=call.parentElement.querySelector('.chat-tool-result');
                          return result && JSON.parse(ChatDomStream.read(result,'data-details-target')).Result==='first winner';
                        }) && document.body.textContent.includes('retained narration');
                    })()
                    """));
                Assert.Same(slot, Assert.Single(Assert.Single(model.RunningModels).MessageSlots));
            }
            finally
            {
                window.Close();
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
            }
        });

    [Theory]
    [InlineData(false, 65536)]
    [InlineData(true, 65536)]
    [InlineData(false, 131072)]
    [InlineData(true, 131072)]
    public Task ActualMixedAppend_RetainsNativeWinnerAndPendingAuthority(bool duplicate, int size)
        => this.fixture.InvokeAsync(async () =>
        {
            var token = TestContext.Current.CancellationToken;
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = Guid.NewGuid().ToString("N"),
                ConfiguredStore = new InMemoryAgentPersistenceStore(),
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"mixed-native","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            });
            await chat.HistoryPopulated;
            chat.CompleteRunningItem(chat.CreateRunningItem(new AgentChatHistoryItem
            {
                Role = ChatRole.User, Contents = [new TextContent("independent native reader")],
            }));
            var metadata = new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = "mixed-native" };
            var producer = new AgentRunningItems(chat.RunningItems);
            var running = producer.Create(metadata with
            {
                Contents = [new FunctionCallContent("a", "read",
                    new Dictionary<string, object?> { ["complete"] = "retained native arguments" })],
            });
            running.AssistantRunId = metadata.AssistantRunId;
            using var progress = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = Assert.IsType<ControllableWebViewControl>(typeof(AgentChatOutputControl)
                .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control));
            browser.AddStartupScript(NativeReceiverObservationScript + """
                window.mixedNative = {bytes:0, exposed:false};
                observeNativeReceiver(message => {
                  mixedNative.bytes += new TextEncoder().encode(message).length;
                  mixedNative.exposed ||= message.includes('r'.repeat(65536)) || message.includes('s'.repeat(65536));
                });
                """);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var window = CreateOffscreenWindow(control);
            ChatOutputHtmlModel? model = null;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(token);
                await control.BrowserReadyCompleted;
                model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                    .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control));
                await model.InitialDisplayReady;
                await model.DisplayHistoryHydrated;
                await Settle();
                var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
                var owner = slot.Model;
                var group = Assert.IsType<ToolCallGroupHtmlModel>(slot.Group);
                await browser.InvokeScript("""
                    window.mixedOriginalCall = document.querySelector('.chat-tool-call');
                    mixedOriginalCall.closest('details.chat-tool-group').open = true;
                    mixedOriginalCall.parentElement.open = mixedOriginalCall.open = true;
                    true
                    """);
                await WaitForNativeHistoryConditionAsync(browser, "mixedOriginalCall.querySelector('pre') !== null");
                await browser.InvokeScript("""
                    const body = mixedOriginalCall.querySelector('pre'),
                      focus = document.querySelector('#chat-history-container .chat-message'),
                      text = document.createTreeWalker(focus, NodeFilter.SHOW_TEXT).nextNode();
                    mixedOriginalCall.closest('details.chat-tool-group').open = false;
                    focus.tabIndex = 0; focus.focus({preventScroll:true});
                    getSelection().setBaseAndExtent(text,3,text,1);
                    window.mixedRetained = {body,text,focus,group:mixedOriginalCall.closest('details.chat-tool-group')};
                    mixedNative.bytes = 0;
                    true
                    """);
                var first = new FunctionResultContent("a", JsonSerializer.SerializeToElement(new { complete = new string('r', size) }));
                var second = new FunctionResultContent(duplicate ? "a" : "b",
                    JsonSerializer.SerializeToElement(new { complete = new string('s', size) }));
                await Append(first, new FunctionCallContent(duplicate ? "a" : "b", "write"), second);
                Assert.Empty(group.PendingToolNames);
                Assert.Equal(2, group.CallCount);
                Assert.Equal(["read", "write"], group.DistinctToolNames);
                using (var work = JsonDocument.Parse(Assert.IsType<string>(await browser.InvokeScript("mixedNative"))))
                {
                    Assert.InRange(work.RootElement.GetProperty("bytes").GetInt64(), 1, 16384);
                    Assert.False(work.RootElement.GetProperty("exposed").GetBoolean());
                }
                Assert.Equal("true", await EvalAsync(browser, """
                    (() => {
                      const old=mixedRetained, selection=getSelection();
                      return mixedOriginalCall===document.getElementById(mixedOriginalCall.id) &&
                        mixedOriginalCall.querySelector('pre')===old.body && document.activeElement===old.focus &&
                        selection.anchorNode===old.text && selection.anchorOffset===3 &&
                        selection.focusNode===old.text && selection.focusOffset===1 && !old.group.open &&
                        old.group.querySelector('.tool-count-badge').textContent==='2 calls' &&
                        !old.group.querySelector('summary').textContent.includes('PENDING');
                    })()
                    """));
                var resultIds = JsonSerializer.Deserialize<string[]>(Assert.IsType<string>(await browser.InvokeScript("""
                    [...document.querySelectorAll('.chat-tool-call')].map(call => call.id.slice(0,-5)+'-result')
                    """)))!;
                Assert.Equal(2, resultIds.Length);
                Assert.NotEqual(resultIds[0], resultIds[1]);
                var firstAuthority = AssertOwnedResult(1, first);
                var secondAuthority = AssertOwnedResult(3, second);
                Assert.NotEqual(firstAuthority.Reference, secondAuthority.Reference);
                Assert.Equal(firstAuthority.Reference.OriginId, secondAuthority.Reference.OriginId);
                await AssertNativeAuthorityAsync(resultIds[0], firstAuthority);
                await AssertNativeAuthorityAsync(resultIds[1], duplicate ? firstAuthority : secondAuthority);
                await browser.InvokeScript("""
                    mixedRetained.group.open = true;
                    document.querySelectorAll('.chat-tool-result').forEach(result => {
                      result.parentElement.open = result.open = true;
                    }); true
                    """);
                await WaitForNativeToolInspectorAsync(browser, resultIds[0], first);
                await WaitForNativeToolInspectorAsync(browser, resultIds[1], duplicate ? first : second);
                var frozenInspector = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript(
                    $"ChatDomStream.read(document.getElementById({JsonSerializer.Serialize(resultIds[0])}), 'data-details-target')")))!;
                using var original = JsonDocument.Parse(frozenInspector);
                Assert.Equal(JsonSerializer.Serialize(first.Result), JsonSerializer.Serialize(original.RootElement.GetProperty("Result")));
                var tokens = running.OwnedItems.CaptureTokens()[0];
                var revision = running.OwnedItems.Revision;
                var replacement = new FunctionResultContent("a", "revised first winner");
                Assert.True(producer.ApplyDeltas(running, new(revision, revision + 1,
                    [new(tokens.Message, RunningMessageChangeKind.Replace, 0, -1, metadata,
                        [new(tokens.Contents[1], RunningContentChangeKind.Replace, 1, replacement)], IsContentDelta: true)])));
                await Settle();
                var revisedAuthority = AssertOwnedResult(1, replacement);
                var revisedTokens = running.OwnedItems.CaptureTokens()[0];
                Assert.Equal(tokens.Message, revisedTokens.Message);
                Assert.Equal(tokens.Contents, revisedTokens.Contents);
                Assert.NotEqual(firstAuthority.Reference, revisedAuthority.Reference);
                Assert.NotEqual(firstAuthority.Version, revisedAuthority.Version);
                Assert.Equal(secondAuthority, AssertOwnedResult(3, second));
                await WaitForNativeToolInspectorAsync(browser, resultIds[0], replacement);
                if (duplicate) await WaitForNativeToolInspectorAsync(browser, resultIds[1], replacement);
                else await WaitForNativeToolInspectorAsync(browser, resultIds[1], second);
                Assert.Equal(JsonSerializer.Serialize(first.Result), JsonSerializer.Serialize(original.RootElement.GetProperty("Result")));
                chat.CompleteRunningItem(running);
                await Settle();
                Assert.Contains(model.HistorySlots, retained => ReferenceEquals(retained, slot));
                Assert.Same(owner, slot.Model);
                Assert.Same(group, slot.Group);
                Assert.Equal("true", await EvalAsync(browser, "mixedOriginalCall === document.getElementById(mixedOriginalCall.id)"));

                AgentLiveToolBody.Body AssertOwnedResult(int index, FunctionResultContent expected)
                {
                    var projection = Assert.IsType<FunctionResultContent>(owner.Source.Contents[index]);
                    var body = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(projection));
                    // The archive retains the immutable payload, not the running collection's input value.
                    var frozen = AgentChatPayloadCapture.RequireCapturedToolPayload(body.Content);
                    Assert.Same(frozen.Value, body.Content);
                    Assert.Equal(AgentDisplayHistorySerialization.LazyPayloadReference(projection), body.Reference);
                    Assert.NotNull(body.Reference.OriginId);
                    Assert.Equal(index, body.Reference.ContentIndex);
                    Assert.Equal(frozen.Version, body.Version);
                    Assert.Equal(frozen.Version, body.Reference.Revision);
                    Assert.Equal(JsonSerializer.Serialize<AIContent>(expected), JsonSerializer.Serialize(body.Content));
                    return body;
                }

                async Task AssertNativeAuthorityAsync(string target, AgentLiveToolBody.Body body)
                {
                    var json = Assert.IsType<string>(await browser.InvokeScript($"""
                        JSON.parse(document.getElementById({JsonSerializer.Serialize(target + "-lazy")})
                          .getAttribute('data-display-tool-payload'))
                        """));
                    Assert.Equal(new ChatOutputLazyToolBody.LiveCapture(body.Reference,
                            body.Version.ToString(CultureInfo.InvariantCulture)),
                        JsonSerializer.Deserialize<ChatOutputLazyToolBody.LiveCapture>(json));
                    Assert.Equal("true", await browser.InvokeScript(
                        $"document.getElementById({JsonSerializer.Serialize(target + "-lazy")}).hasAttribute('data-live-tool-payload')"));
                }

                async Task Append(params AIContent[] contents)
                {
                    var tokens = running.OwnedItems.CaptureTokens()[0];
                    var revision = running.OwnedItems.Revision;
                    Assert.True(producer.ApplyDeltas(running, new(revision, revision + 1,
                        [new(tokens.Message, RunningMessageChangeKind.Replace, 0, -1, metadata,
                            contents.Select((content, index) => new RunningContentDelta(new(tokens.LastContent + index + 1),
                                RunningContentChangeKind.Append, owner.Source.Contents.Count + index, content)).ToArray(),
                            IsContentDelta: true)])));
                    await Settle();
                }
            }
            finally
            {
                window.Close();
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
            }
            async Task Settle() { await model!.DrainHistoryAsync(); await browser.EndBatchAsync(); }
        });
}
