using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData(1, "remove-first")]
    [InlineData(4, "remove-first")]
    [InlineData(4, "remove-middle")]
    [InlineData(4, "remove-all")]
    [InlineData(4, "replace-first")]
    [InlineData(4, "reorder-prefix")]
    [InlineData(4, "move-after-barrier")]
    [InlineData(2, "move-after-barrier")]
    [InlineData(2, "leading-result")]
    [InlineData(2, "leading-result-inline")]
    [InlineData(2, "leading-result-inline-remove")]
    [InlineData(2, "leading-result-supplemental")]
    [InlineData(2, "adjacent-result")]
    public Task ActualRetainedFlatPrefix_MutationPreservesIndependentNativeTail(int count, string mutation)
        => this.fixture.InvokeAsync(async () =>
        {
            const string runId = "native-prefix-mutation";
            AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
            var prefix = Enumerable.Range(0, count).Select(index => new FunctionCallContent($"prefix-{index}", "read",
                new Dictionary<string, object?> { ["payload"] = $"complete prefix payload {index};" })).ToArray();
            var producer = new AgentRunningItems(new());
            var initial = prefix.Cast<AIContent>().ToList();
            if (mutation.StartsWith("leading-result-inline", StringComparison.Ordinal))
                initial.Add(new FunctionResultContent("prefix-1", "complete eligible inline result;"));
            var running = producer.Create(Metadata() with { Contents = initial });
            running.AssistantRunId = runId;
            using var progress = new AgentStartupProgress();
            progress.RunningItems.Add(running);
            if (mutation == "leading-result-supplemental")
                progress.History.Add(new() { Role = ChatRole.Tool,
                    Contents = [new FunctionResultContent("prefix-1", "complete supplemental result;")] });
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!.GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var failures = new List<string>();
            browser.JavaScriptMessageReceived += (_, message) =>
            {
                if (message.Contains("\"commandFailed\"", StringComparison.Ordinal)) failures.Add(message);
            };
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
                var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
                var owner = slot.Model;
                long revision = 0;
                await Append(new TextContent("first visible narration"));
                await Append(new FunctionCallContent("tail", "search",
                    new Dictionary<string, object?> { ["payload"] = "complete independent tail payload;" }));
                await Append(new TextContent("last visible narration"));
                Assert.Equal("true", await EvalAsync(browser, """
                    [...document.querySelectorAll('.chat-running-contents .chat-text')].length === 2 &&
                    [...document.querySelectorAll('.chat-running-contents .chat-text')].every(node =>
                      node.dataset.chatOccurrence === node.id && typeof node.dataset.chatGeneration === 'string')
                    """));
                await browser.InvokeScript($$"""
                    window.prefixMutationGroups = () => [...document.querySelectorAll(
                      'details.chat-tool-group[data-assistant-run-id="{{runId}}"]')];
                    prefixMutationGroups().forEach(group => group.open = true);
                    document.querySelectorAll('[data-assistant-run-id="{{runId}}"] .chat-tool-call')
                      .forEach(call => call.open = call.parentElement.open = true);
                    true
                    """);
                await WaitForNativeHistoryConditionAsync(browser, """
                    prefixMutationGroups().length === 2 &&
                    prefixMutationGroups().every(group => group.querySelector('.chat-tool-call pre'))
                    """);
                Assert.Equal("true", await EvalAsync(browser, """
                    (() => {
                      const groups = prefixMutationGroups(), tail = groups[1].querySelector('.chat-tool-call'),
                        body = tail.querySelector('pre'), text = document.createTreeWalker(body, NodeFilter.SHOW_TEXT).nextNode(),
                        focus = tail.querySelector('summary'), host = groups[1].closest('.chat-tool-group-wrapper') ??
                          groups[1].parentElement;
                      const actions = [...host.querySelectorAll('button.inspect-gutter-btn')]
                        .filter(action => action.getAttribute('data-segment-target-id') === tail.id);
                      focus.tabIndex = 0; focus.focus(); getSelection().setBaseAndExtent(text, 3, text, 1);
                      window.prefixMutationRetained = {groups, tail, body, text, focus, actions,
                        parents: actions.map(action => action.parentElement),
                        prefix: [...groups[0].querySelectorAll('.chat-tool-call')],
                        prefixBodies: [...groups[0].querySelectorAll('.chat-tool-call')].map(call => call.querySelector('pre'))};
                      return true;
                    })()
                    """));
                await WaitForFrameSyncAsync(browser);
                var tokens = running.OwnedItems.CaptureTokens()[0];
                var original = owner.Source.Contents.ToArray();
                var contents = owner.Source.Contents.ToList();
                var occurrences = tokens.Contents.ToList();
                var removed = mutation switch
                {
                    "remove-first" => new[] { 0 }, "remove-middle" => [count / 2],
                    "remove-all" => Enumerable.Range(0, count).ToArray(), _ => [],
                };
                var changes = new List<RunningContentDelta>();
                foreach (var index in removed.Reverse())
                {
                    changes.Add(new(tokens.Contents[index], RunningContentChangeKind.Remove, index, null));
                    contents.RemoveAt(index);
                    occurrences.RemoveAt(index);
                }
                if (mutation == "replace-first")
                {
                    contents[0] = new TextContent("replacement visible narration");
                    changes.Add(new(tokens.Contents[0], RunningContentChangeKind.Replace, 0, contents[0]));
                }
                if (mutation.StartsWith("leading-result", StringComparison.Ordinal) || mutation == "adjacent-result")
                {
                    var index = mutation == "adjacent-result" ? 1 : 0;
                    contents[index] = new FunctionResultContent(mutation == "adjacent-result" ? "prefix-0" : "prefix-1",
                        "complete replacement result payload;");
                    changes.Add(new(tokens.Contents[index], RunningContentChangeKind.Replace, index, contents[index]));
                }
                if (mutation == "reorder-prefix")
                {
                    (contents[0], contents[count - 1]) = (contents[count - 1], contents[0]);
                    (occurrences[0], occurrences[count - 1]) = (occurrences[count - 1], occurrences[0]);
                }
                if (mutation == "move-after-barrier")
                {
                    var call = contents[0];
                    contents.RemoveAt(0); occurrences.RemoveAt(0);
                    contents.Insert(count, call); occurrences.Insert(count, tokens.Contents[0]);
                }
                if (mutation is "reorder-prefix" or "move-after-barrier")
                    running.OwnedItems.RestoreCanonicalOccurrence(Metadata() with { Contents = contents },
                        tokens with { Contents = occurrences }, ++revision);
                else
                    producer.ApplyDeltas(running, new(revision, ++revision,
                        [new(tokens.Message, RunningMessageChangeKind.Replace, 0, -1, Metadata(), changes,
                            IsContentDelta: true)]));
                await Settle();
                await WaitForFrameSyncAsync(browser);
                if (mutation.StartsWith("leading-result", StringComparison.Ordinal))
                {
                    var current = running.OwnedItems.CaptureTokens()[0];
                    if (mutation == "leading-result-inline-remove")
                        producer.ApplyDeltas(running, new(revision, ++revision,
                            [new(current.Message, RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                                [new(current.Contents[2], RunningContentChangeKind.Remove, 2, null)], IsContentDelta: true)]));
                    else if (mutation == "leading-result-supplemental") progress.History.RemoveAt(0);
                    await Settle();
                    current = running.OwnedItems.CaptureTokens()[0];
                    producer.ApplyDeltas(running, new(revision, ++revision,
                        [new(current.Message, RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                            [new(current.Contents[1], RunningContentChangeKind.Replace, 1,
                                new FunctionCallContent(mutation == "leading-result-inline" ? "rekeyed-prefix-1" : "prefix-1",
                                    "renamed-tool", prefix[1].Arguments))],
                            IsContentDelta: true)]));
                    await Settle();
                    Assert.Same(owner, slot.Model);
                    Assert.Equal("true", await EvalAsync(browser, """
                        prefixMutationRetained.prefix[1] === document.getElementById(prefixMutationRetained.prefix[1].id) &&
                        prefixMutationRetained.prefix[1].querySelector('summary').textContent.includes('renamed-tool')
                        """));
                }
                var currentSlot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
                Assert.True(ReferenceEquals(slot, currentSlot) && ReferenceEquals(owner, currentSlot.Model),
                    $"retained owner; failures={string.Join("; ", failures)}");
                var expectedIds = owner.Source.Contents.OfType<FunctionCallContent>().Select(call => call.CallId).ToArray();
                var check = await EvalAsync(browser, $$"""
                    (() => {
                      const old = prefixMutationRetained, selection = getSelection(), groups = prefixMutationGroups(),
                        expected = {{System.Text.Json.JsonSerializer.Serialize(expectedIds)}},
                        removed = {{System.Text.Json.JsonSerializer.Serialize(removed)}},
                        calls = [...document.querySelectorAll('[data-assistant-run-id="{{runId}}"] .chat-tool-call')],
                        activePrefix = old.prefix.filter((call, index) => !removed.includes(index) &&
                          !(({{System.Text.Json.JsonSerializer.Serialize(mutation)}} === 'replace-first' ||
                            {{System.Text.Json.JsonSerializer.Serialize(mutation)}}.startsWith('leading-result')) && index === 0) &&
                          !({{System.Text.Json.JsonSerializer.Serialize(mutation)}} === 'adjacent-result' && index === 1)),
                        expectedCount = {{count - removed.Length - (mutation is "replace-first" or "adjacent-result" ||
                            mutation.StartsWith("leading-result", StringComparison.Ordinal) ? 1 : 0)}};
                      const checks = {
                        tail: old.tail === document.getElementById(old.tail.id) && old.tail.querySelector('pre') === old.body,
                        tailGroup: old.tail.closest('details.chat-tool-group') === old.groups[1],
                        payload: old.body.textContent.includes('complete independent tail payload;'),
                        prefix: activePrefix.every(call => call === document.getElementById(call.id) &&
                          call.querySelector('pre') === old.prefixBodies[old.prefix.indexOf(call)]),
                        actions: old.actions.length > 0 && old.actions.every((action, index) =>
                          action.isConnected && action.parentElement === old.parents[index]),
                        focus: document.activeElement === old.focus,
                        selection: selection.anchorNode === old.text && selection.anchorOffset === 3 &&
                          selection.focusNode === old.text && selection.focusOffset === 1,
                        narration: document.body.textContent.includes('first visible narration') &&
                          document.body.textContent.includes('last visible narration'),
                        count: calls.length === expected.length && activePrefix.length === expectedCount,
                        order: calls.map(call => JSON.parse(ChatDomStream.read(call, 'data-details-target')).CallId)
                          .every((id, index) => id === expected[index]),
                        disclosure: groups.every(group => group.open),
                        prefixCount: !old.groups[0].isConnected ||
                          old.groups[0].querySelector('.tool-count-badge').textContent === `${expectedCount} calls`,
                        result: !{{System.Text.Json.JsonSerializer.Serialize(mutation)}}.startsWith('leading-result') || (() => {
                          const result = [...document.querySelectorAll('[data-chat-owned-result]')]
                            .find(node => node.textContent.includes('complete replacement result payload;'));
                          return result && (result.compareDocumentPosition(old.prefix[1]) & Node.DOCUMENT_POSITION_FOLLOWING) &&
                            JSON.parse(ChatDomStream.read(result, 'data-details-target')).Result === 'complete replacement result payload;';
                        })(),
                        adjacentResult: {{System.Text.Json.JsonSerializer.Serialize(mutation)}} !== 'adjacent-result' ||
                          JSON.parse(ChatDomStream.read(old.prefix[0].parentElement.querySelector('.chat-tool-result'),
                            'data-details-target')).Result ===
                            'complete replacement result payload;'
                      };
                      return Object.values(checks).every(Boolean) ? true : {checks,
                        groups: groups.map(group => ({id: group.id, count: group.querySelector('.tool-count-badge')?.textContent})),
                        calls: calls.map(call => call.id),
                        text: document.querySelector('.chat-running-contents').textContent,
                        roots: [...document.querySelectorAll('.chat-running-contents > *')].map(node => node.outerHTML)};
                    })()
                    """);
                Assert.True(check == "true" && failures.Count == 0,
                    $"{mutation}/{count}: {check}; failures={string.Join("; ", failures)}");
                running.OwnedItems.RestoreCanonicalOccurrence(Metadata() with { Contents = original }, tokens, ++revision);
                await Settle();
                await Append(new FunctionCallContent("following", "write",
                    new Dictionary<string, object?> { ["payload"] = "complete following payload;" }));
                await WaitForFrameSyncAsync(browser);
                Assert.Same(slot, Assert.Single(Assert.Single(model.RunningModels).MessageSlots));
                Assert.Same(owner, slot.Model);
                Assert.True(await EvalAsync(browser, """
                    (() => {
                      const old = prefixMutationRetained, selection = getSelection(),
                        text = document.querySelector('.chat-running-contents').textContent;
                      return old.tail === document.getElementById(old.tail.id) &&
                        old.tail.querySelector('pre') === old.body &&
                        old.body.textContent.includes('complete independent tail payload;') &&
                        old.actions.every((action, index) => action.isConnected && action.parentElement === old.parents[index]) &&
                        document.activeElement === old.focus &&
                        selection.anchorNode === old.text && selection.anchorOffset === 3 &&
                        selection.focusNode === old.text && selection.focusOffset === 1 &&
                        text.includes('first visible narration') && text.includes('last visible narration') &&
                        text.includes('complete following payload;');
                    })()
                    """) == "true" && failures.Count == 0,
                    $"restored {mutation}/{count}; failures={string.Join("; ", failures)}");

                async Task Append(AIContent content)
                {
                    var current = running.OwnedItems.CaptureTokens()[0];
                    producer.ApplyDeltas(running, new(revision, ++revision,
                        [new(current.Message, RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                            [new(new(current.LastContent + 1), RunningContentChangeKind.Append,
                                owner.Source.Contents.Count, content)], IsContentDelta: true)]));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualRetainedFlatPrefix_BarrierRemovalRetainsNativeLeaves(bool canonicalRestore)
        => this.fixture.InvokeAsync(async () =>
        {
            const string runId = "native-flat-prefix";
            AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
            var first = new FunctionCallContent("first", "read",
                new Dictionary<string, object?> { ["payload"] = "complete retained first payload;" });
            var second = new FunctionCallContent("second", "search",
                new Dictionary<string, object?> { ["payload"] = "complete retained second payload;" });
            var producer = new AgentRunningItems(new());
            var running = producer.Create(Metadata() with { Contents = [first] });
            running.AssistantRunId = runId;
            using var progress = new AgentStartupProgress();
            progress.RunningItems.Add(running);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!.GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var failures = new List<string>();
            browser.JavaScriptMessageReceived += (_, message) =>
            {
                if (message.Contains("\"commandFailed\"", StringComparison.Ordinal)) failures.Add(message);
            };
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
                var owner = Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model;
                long revision = 0;
                await Append(new TextContent("first visible narration"));
                await Append(second);
                await Append(new TextContent("last visible narration"));
                await browser.InvokeScript($$"""
                    window.flatPrefixGroups = () => [...document.querySelectorAll(
                      'details.chat-tool-group[data-assistant-run-id="{{runId}}"]')];
                    flatPrefixGroups().forEach(group => group.open = true);
                    document.querySelectorAll('[data-assistant-run-id="{{runId}}"] .chat-tool-call')
                      .forEach(call => call.open = call.parentElement.open = true);
                    true
                    """);
                await WaitForNativeHistoryConditionAsync(browser, """
                    flatPrefixGroups().length === 2 &&
                    flatPrefixGroups().every(group => group.querySelector('.chat-tool-call pre'))
                    """);
                Assert.Equal("true", await EvalAsync(browser, """
                    (() => {
                      const groups = flatPrefixGroups();
                      const calls = groups.map(group => group.querySelector('.chat-tool-call'));
                      const bodies = calls.map(call => call.querySelector('pre'));
                      const text = document.createTreeWalker(bodies[0], NodeFilter.SHOW_TEXT).nextNode();
                      const focus = calls[0].querySelector('summary');
                      focus.tabIndex = 0; focus.focus();
                      getSelection().setBaseAndExtent(text, 3, text, 1);
                      groups[1].open = false;
                      const host = groups[0].closest('.chat-tool-group-wrapper') ?? groups[0].parentElement;
                      const actions = [...host.querySelectorAll('button.inspect-gutter-btn')]
                        .filter(action => action.getAttribute('data-segment-target-id') === calls[0].id);
                      window.flatPrefixRetained = {group: groups[0], groups, calls, bodies, text, focus, host,
                        key: groups[0].dataset.toolSegmentId,
                        summary: groups[0].querySelector(':scope > summary'),
                        actions, parents: actions.map(action => action.parentElement)};
                      return true;
                    })()
                    """));
                await WaitForFrameSyncAsync(browser);
                var tokens = running.OwnedItems.CaptureTokens()[0];
                var retainedSlot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
                Assert.Same(owner, retainedSlot.Model);
                Assert.True(owner.CanRetainGroupMembership);
                Assert.True(owner.ContainsOwnedContentSequence(tokens.Contents));
                Assert.Equal(tokens.Message, retainedSlot.SourceMessageOccurrence);
                var blank = new TextContent(" ");
                if (canonicalRestore)
                {
                    running.OwnedItems.RestoreCanonicalOccurrence(Metadata() with
                    {
                        Contents = [first, blank, second, owner.Source.Contents[3]],
                    }, tokens, ++revision);
                }
                else
                {
                    producer.ApplyDeltas(running, new(revision, ++revision,
                        [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                            [new(tokens.Contents[1], RunningContentChangeKind.Replace, 1, blank)],
                            IsContentDelta: true)]));
                }
                await Settle();
                await WaitForFrameSyncAsync(browser);
                var sameOwner = ReferenceEquals(owner,
                    Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model);
                var retained = await EvalAsync(browser, """
                    (() => {
                      const old = flatPrefixRetained, groups = flatPrefixGroups(), selection = getSelection();
                      const checks = {
                        group: groups.length === 2 && groups.every((group, index) => group === old.groups[index]) &&
                          groups.filter(group => !group.classList.contains('chat-tool-group-secondary')).length === 1,
                        key: groups.every(group => group.dataset.toolSegmentId === old.key),
                        summary: groups[0]?.querySelector(':scope > summary') === old.summary &&
                          groups[1]?.querySelector(':scope > summary').hidden === true,
                        disclosure: groups.every(group => group.open),
                        calls: old.calls.every(call => call === document.getElementById(call.id) &&
                          call.closest('details.chat-tool-group')?.dataset.toolSegmentId === old.key),
                        bodies: old.calls.every((call, index) => call.querySelector('pre') === old.bodies[index]),
                        actions: old.actions.length > 0 && old.actions.every((action, index) =>
                          action.isConnected && action.parentElement === old.parents[index]) &&
                          (groups[0]?.closest('.chat-tool-group-wrapper') ?? groups[0]?.parentElement) === old.host,
                        focus: document.activeElement === old.focus,
                        selection: selection.anchorNode === old.text && selection.anchorOffset === 3 &&
                          selection.focusNode === old.text && selection.focusOffset === 1,
                        firstPayload: old.bodies[0].textContent.includes('complete retained first payload;'),
                        secondPayload: old.bodies[1].textContent.includes('complete retained second payload;'),
                        narration: document.body.textContent.includes('last visible narration') &&
                          !document.body.textContent.includes('first visible narration'),
                        count: groups[0]?.querySelector('.tool-count-badge').textContent === '2 calls'
                      };
                      return Object.values(checks).every(Boolean) ? true : {checks,
                        groups: groups.map(group => ({id: group.id, key: group.dataset.toolSegmentId,
                          calls: [...group.querySelectorAll('.chat-tool-call')].map(call => call.id)})),
                        actions: old.actions.length};
                    })()
                    """);
                Assert.True(sameOwner && retained == "true" && failures.Count == 0,
                    $"managedOwner={sameOwner}; {retained}; failures={string.Join("; ", failures)}");

                async Task Append(AIContent content)
                {
                    var index = owner.Source.Contents.Count;
                    producer.ApplyDeltas(running, new(revision, ++revision,
                        [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                            [new(new(index + 1), RunningContentChangeKind.Append, index, content)],
                            IsContentDelta: true)]));
                    await Settle();
                    Assert.Same(owner, Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model);
                    Assert.True(owner.IsInsideMessageLevelToolGroup);
                    Assert.True(owner.HasGroupedNarrationTail);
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
