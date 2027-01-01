using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Fact]
    public Task ActualOwnedResultCorrections_BeforeNarrationRetainNativeOccurrenceOwners()
        => this.fixture.InvokeAsync(async () =>
        {
            const string runId = "native-result-boundary";
            AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
            var first = new FunctionCallContent("first", "read",
                new Dictionary<string, object?> { ["argument"] = "retained first argument" });
            var second = new FunctionCallContent("second", "search",
                new Dictionary<string, object?> { ["argument"] = "retained second argument" });
            var narration = new TextContent("retained native narration");
            var producer = new AgentRunningItems(new());
            var running = producer.Create(Metadata() with
            {
                Contents = [first, new FunctionResultContent("first", "original winner"),
                    new FunctionResultContent("first", "original shadow"), narration, second],
            });
            running.AssistantRunId = runId;
            using var progress = new AgentStartupProgress();
            progress.RunningItems.Add(running);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!.GetValue(control)!;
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
                    .GetField("outputModel", System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.NonPublic)!.GetValue(control));
                await model.HistoryLoaded;
                await Settle();
                var managedOwner = Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model;
                await browser.InvokeScript($$"""
                    window.resultBoundaryGroups = () => [...document.querySelectorAll(
                      'details.chat-tool-group[data-assistant-run-id="{{runId}}"]')];
                    resultBoundaryGroups().forEach(group => group.open = true);
                    document.querySelectorAll('[data-assistant-run-id="{{runId}}"] .chat-tool-call')
                      .forEach(call => call.open = call.parentElement.open = true);
                    true
                    """);
                await WaitForNativeHistoryConditionAsync(browser, """
                    resultBoundaryGroups().length === 2 &&
                    resultBoundaryGroups().every(group => group.querySelector('.chat-tool-call pre'))
                    """);
                Assert.Equal("true", await EvalAsync(browser, """
                    (() => {
                      const groups = resultBoundaryGroups();
                      const calls = groups.map(group => group.querySelector('.chat-tool-call'));
                      const text = document.createTreeWalker(calls[1].querySelector('pre'),
                        NodeFilter.SHOW_TEXT).nextNode();
                      const focus = calls[1].querySelector('summary');
                      focus.tabIndex = 0;
                      focus.focus();
                      getSelection().setBaseAndExtent(text, 3, text, 1);
                      groups[0].open = false;
                      window.resultBoundaryOwners = {groups, calls, text, focus,
                        bodies: calls.map(call => call.querySelector('pre')),
                        keys: groups.map(group => group.dataset.toolSegmentId),
                        summaries: groups.map(group => group.querySelector(':scope > summary')),
                        actions: [...groups[1].previousElementSibling.querySelectorAll('button.inspect-gutter-btn')]};
                      return true;
                    })()
                    """));
                await WaitForFrameSyncAsync(browser);
                await Retained();
                long revision = 0;
                await Correct(RunningContentChangeKind.Replace, new(2),
                    new FunctionResultContent("first", "corrected winner"));
                await Correct(RunningContentChangeKind.Remove, new(2), null);
                await Correct(RunningContentChangeKind.Remove, new(3), null);
                Assert.Equal("true", await EvalAsync(browser, """
                    resultBoundaryGroups().every(group => !group.querySelector('.chat-tool-result'))
                    """));
                var tokens = running.OwnedItems.CaptureTokens()[0];
                var restored = Metadata() with
                {
                    Contents = [first, new FunctionResultContent("first", "restored complete result"), narration, second],
                };
                running.OwnedItems.RestoreCanonicalOccurrence(restored, tokens with
                {
                    Contents = [tokens.Contents[0], new(tokens.LastContent + 1), .. tokens.Contents.Skip(1)],
                    LastContent = tokens.LastContent + 1,
                }, ++revision);
                await Retained();
                Assert.Equal("true", await EvalAsync(browser, """
                    resultBoundaryGroups()[0].textContent.includes('restored complete result') &&
                    !resultBoundaryGroups()[1].textContent.includes('restored complete result')
                    """));
                var next = new FunctionCallContent("third", "write");
                producer.ApplyDeltas(running, new(revision, ++revision,
                    [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                        [new(new(tokens.LastContent + 2), RunningContentChangeKind.Append, 4, next)],
                        IsContentDelta: true)]));
                await Retained();
                Assert.Same(managedOwner, Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model);
                Assert.Equal("true", await EvalAsync(browser, """
                    resultBoundaryGroups()[0].querySelector('.tool-count-badge').textContent === '1 calls' &&
                    resultBoundaryGroups()[1].querySelector('.tool-count-badge').textContent === '2 calls'
                    """));

                async Task Correct(RunningContentChangeKind kind, ContentOccurrence token, AIContent? value)
                {
                    producer.ApplyDeltas(running, new(revision, ++revision,
                        [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                            [new(token, kind, 1, value)], IsContentDelta: true)]));
                    await Retained();
                }
                async Task Retained()
                {
                    await Settle();
                    var retained = await EvalAsync(browser, """
                        (() => {
                          const old = resultBoundaryOwners, groups = resultBoundaryGroups(), selection = getSelection();
                          const checks = {
                            count: groups.length === 2,
                            groups: groups.every((group, index) => group === old.groups[index]),
                            owners: groups.every((group, index) => group.dataset.toolSegmentId === old.keys[index]),
                            summaries: groups.every((group, index) =>
                              group.querySelector(':scope > summary') === old.summaries[index]),
                            disclosure: !groups[0].open && groups[1].open,
                            calls: old.calls.every(call => call === document.getElementById(call.id)),
                            bodies: old.calls.every((call, index) => call.querySelector('pre') === old.bodies[index]),
                            actions: old.actions.every(action => action.isConnected),
                            focus: document.activeElement === old.focus,
                            selection: selection.anchorNode === old.text && selection.anchorOffset === 3 &&
                              selection.focusNode === old.text && selection.focusOffset === 1,
                            firstPayload: old.calls[0].querySelector('pre')?.textContent.includes('retained first argument') === true,
                            secondPayload: old.calls[1].querySelector('pre')?.textContent.includes('retained second argument') === true
                          };
                          return Object.values(checks).every(Boolean) ? true : checks;
                        })()
                        """);
                    Assert.True(retained == "true", retained);
                }
            }
            finally
            {
                window.Close();
                model?.Dispose();
                if (model is not null) await model.HistoryProjectionSettled;
            }
            async Task Settle()
            {
                await model!.DrainHistoryAsync();
                await browser.EndBatchAsync();
            }
        });
}
