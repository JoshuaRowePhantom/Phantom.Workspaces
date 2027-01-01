using System.Text.Json;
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

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public Task ActualCanonicalBoundaries_MixedAndUsageLeadingRetainOwnersAcrossUpdatesAdoptionAndReconstruction(
        bool usageLeading, bool remote, bool virtualHistory)
        => this.fixture.InvokeAsync(async () =>
        {
            const string run = "review-boundary-native";
            AgentChatHistoryItem Item(params AIContent[] contents) => new()
            {
                Role = ChatRole.Assistant, AssistantRunId = run, Contents = contents,
            };
            var calls = Enumerable.Range(0, 4).Select(index => new FunctionCallContent(
                $"boundary-{index}", $"tool-{index}",
                new Dictionary<string, object?> { ["argument"] = $"exact argument {index}" })).ToArray();
            var messages = usageLeading
                ? new[] { Item(new TextContent("boundary narration A")),
                    Item(new UsageContent(new UsageDetails()), calls[0]),
                    Item(new UsageContent(new UsageDetails()), calls[1]),
                    Item(new TextContent("boundary narration B")),
                    Item(new UsageContent(new UsageDetails()), calls[2]),
                    Item(new UsageContent(new UsageDetails()), calls[3]) }
                : [Item(new TextContent("boundary narration A"), calls[0]),
                    Item(calls[1], new TextContent("boundary narration B"), calls[2]), Item(calls[3])];
            var baseline = Enumerable.Range(0, virtualHistory ? 2001 : 0).Select(index =>
                new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }).ToArray();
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
                source.AssistantRunId = run;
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
                        """{"kind":"prompt","name":"boundary","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
                });
                await local.HistoryPopulated;
                if (baseline.Length != 0) local.CompleteRunningItem(local.CreateRunningItem(baseline));
                chat = local;
                running = local.CreateRunningItem(messages);
                running.AssistantRunId = run;
            }
            await using var lifetime = chat;
            long sequence = 1, marker = 90;
            async Task Accept(AgentSessionServerEvent frame)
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
            using var reconstructed = new AgentStartupProgress(useBoundedHistory: true);
            progress.Observe(chat);
            var control = new AgentChatOutputControl { DataContext = progress };
            var browser = (ControllableWebViewControl)typeof(AgentChatOutputControl)
                .GetField("browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(control)!;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            ChatOutputHtmlModel? currentModel = null;
            ChatOutputHtmlModel Model() => currentModel = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(control));
            var window = CreateOffscreenWindow(control);
            var hasLateResult = false;
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                await Model().HistoryLoaded;
                await Check("initial");
                await browser.InvokeScript($$"""
                    (() => {
                      const groups = [...document.querySelectorAll('details.chat-tool-group[data-assistant-run-id="{{run}}"]')];
                      groups.forEach(group => group.open = true);
                      document.querySelectorAll('[data-assistant-run-id="{{run}}"] .chat-tool-call')
                        .forEach(call => call.parentElement.open = call.open = true);
                      return true;
                    })()
                    """);
                await WaitForNativeHistoryConditionAsync(browser, $$"""
                    [...document.querySelectorAll('[data-assistant-run-id="{{run}}"] .chat-tool-call')]
                      .every(call => call.querySelector('pre') !== null)
                    """);
                await Payloads();
                await browser.InvokeScript("""
                    window.boundaryFailedCommands = [];
                    const post = chrome.webview.postMessage.bind(chrome.webview);
                    chrome.webview.postMessage = message => {
                      const m = typeof message === 'string' ? JSON.parse(message) : message;
                      if (m.type === 'commandFailed' && window.boundaryFailedCommands.length < 16)
                        window.boundaryFailedCommands.push({path:m.path, generation:m.generation});
                      return post(message);
                    };
                    """);
                await browser.InvokeScript($$"""
                    (() => {
                      const groups = [...document.querySelectorAll('details.chat-tool-group[data-assistant-run-id="{{run}}"]')];
                      const calls = [...document.querySelectorAll('[data-assistant-run-id="{{run}}"] .chat-tool-call')];
                      const text = document.createTreeWalker(calls[1].querySelector('pre'), NodeFilter.SHOW_TEXT).nextNode();
                      calls[0].querySelector('summary').focus();
                      window.getSelection().setBaseAndExtent(text, 3, text, 1);
                      groups.filter(group => group.dataset.toolSegmentId === groups[groups.length - 1].dataset.toolSegmentId)
                        .forEach(group => group.open = false);
                      window.boundaryOwners = {groups, calls, text, focus:document.activeElement,
                        nodes:groups.flatMap(group => [...group.querySelectorAll('details, summary, pre')])};
                      return true;
                    })()
                    """);
                if (!usageLeading)
                {
                    messages[1] = messages[1] with { Contents = [new TextContent(" "), .. messages[1].Contents] };
                    var owner = source ?? running;
                    var receipt = owner.OwnedItems.CaptureTokens()[1];
                    var next = checked(receipt.LastContent + 1);
                    // Preserve explicit occurrences; positional snapshot tokens do not authorize a content move.
                    using (AgentChatProjectionBatch.Begin())
                        owner.OwnedItems.RestoreCanonicalOccurrence(messages[1],
                            receipt with { Contents = [new ContentOccurrence(next), .. receipt.Contents], LastContent = next },
                            checked(owner.OwnedItems.Revision + 1));
                    if (remote)
                    {
                        await Accept(new StreamingUpdatedEvent
                        {
                            RunId = "run", Update = JsonSerializer.SerializeToElement(messages, AIJsonUtilities.DefaultOptions),
                            Revision = source!.OwnedItems.Revision, Tokens = source.OwnedItems.CaptureTokens(),
                        });
                    }
                    await Check("invisible-prefix-boundary-rebase");
                    await Retained("invisible-prefix-boundary-rebase");
                }
                var prefixCount = usageLeading ? 3 : 1;
                if (local is not null) local.PromoteItemsToHistory(running, messages.Take(prefixCount).ToArray(), 0);
                else for (var index = 0; index < prefixCount; index++) await Accept(new HistoryAppendedEvent
                {
                    Item = JsonSerializer.SerializeToElement(messages[index], AIJsonUtilities.DefaultOptions),
                    Promotion = new("run", source!.OwnedItems.Revision, source.OwnedItems.CaptureTokens()[index]),
                });
                await Check("prefix-adoption");
                await Retained("prefix-adoption");
                var result = new FunctionResultContent("boundary-3", "exact late boundary result");
                var updated = messages.Select((message, index) => message with
                {
                    Contents = index == messages.Length - 1 ? [.. message.Contents, result] :
                        message.Contents.Select(content => content is TextContent { Text: "boundary narration B" }
                            ? new TextContent("boundary narration B streamed") : content).ToArray(),
                }).ToArray();
                async Task Update()
                {
                    if (local is not null) local.UpdateRunningItem(running, updated);
                    else
                    {
                        producer!.Update(source!, updated);
                        await Accept(new StreamingUpdatedEvent
                        {
                            RunId = "run", Update = JsonSerializer.SerializeToElement(updated, AIJsonUtilities.DefaultOptions),
                            Revision = source!.OwnedItems.Revision, Tokens = source.OwnedItems.CaptureTokens(),
                        });
                    }
                    hasLateResult = true;
                    await Check("stream-and-late-result");
                    await Retained("stream-and-late-result");
                }
                await Update();
                await Update();
                if (local is not null) local.CompleteRunningItem(running);
                else await Accept(new StreamingCompletedEvent
                {
                    RunId = "run",
                    Item = JsonSerializer.SerializeToElement(source!.Items[prefixCount], AIJsonUtilities.DefaultOptions),
                    Items = source.Items.Skip(prefixCount).Select(message =>
                        JsonSerializer.SerializeToElement(message, AIJsonUtilities.DefaultOptions)).ToArray(),
                    Promotions = source.OwnedItems.CaptureTokens().Skip(prefixCount).Select(token =>
                        (RemoteHistoryPromotion?)new("run", source.OwnedItems.Revision, token)).ToArray(),
                });
                await Check("completion");
                await Retained("completion");
                reconstructed.Observe(chat);
                var reconstructionReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void ReconstructedReady(object? sender, EventArgs args) => reconstructionReady.TrySetResult();
                browser.Ready += ReconstructedReady;
                try
                {
                    control.DataContext = reconstructed;
                    await reconstructionReady.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    await control.BrowserReadyCompleted;
                }
                finally { browser.Ready -= ReconstructedReady; }
                await Model().HistoryLoaded;
                await Check("fresh-reconstruction");
                await browser.InvokeScript($$"""
                    (() => {
                      document.querySelectorAll('details.chat-tool-group[data-assistant-run-id="{{run}}"]')
                        .forEach(group => group.open = true);
                      document.querySelectorAll('[data-assistant-run-id="{{run}}"] .chat-tool-call')
                        .forEach(call => call.parentElement.open = call.open = true);
                      return true;
                    })()
                    """);
                await WaitForNativeHistoryConditionAsync(browser, $$"""
                    [...document.querySelectorAll('[data-assistant-run-id="{{run}}"] .chat-tool-call')]
                      .every(call => call.querySelector('pre') !== null)
                    """);
                await Payloads();
                await browser.InvokeScript($$"""
                    (() => {
                      const result = document.querySelectorAll('[data-assistant-run-id="{{run}}"] .chat-tool-call')[3]
                        .parentElement.querySelector('.chat-tool-result');
                      result.open = true;
                      return true;
                    })()
                    """);
                await WaitForNativeHistoryConditionAsync(browser, $$"""
                    document.querySelectorAll('[data-assistant-run-id="{{run}}"] .chat-tool-call')[3]
                      .parentElement.querySelector('.chat-tool-result > pre')?.textContent === 'exact late boundary result'
                    """);
                var resultId = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript(
                    $"document.querySelectorAll('[data-assistant-run-id=\"{run}\"] .chat-tool-call')[3].parentElement.querySelector('.chat-tool-result').id")))!;
                await AssertNativeToolPayloadAsync(browser, resultId, result, "exact late boundary result");
            }
            finally
            {
                window.Close();
                currentModel?.Dispose();
            }

            async Task Payloads()
            {
                for (var index = 0; index < calls.Length; index++)
                {
                    var id = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript(
                        $"document.querySelectorAll('[data-assistant-run-id=\"{run}\"] .chat-tool-call')[{index}].id")))!;
                    await AssertNativeToolPayloadAsync(browser, id, calls[index], $"argument: exact argument {index}");
                }
            }

            async Task Retained(string phase)
            {
                var state = await browser.InvokeScript($$"""
                    (() => {
                      const old = window.boundaryOwners, selection = window.getSelection();
                      const keys = [...new Set(old.groups.map(group => group.dataset.toolSegmentId))];
                      const checks = {
                        noFailedCommands:window.boundaryFailedCommands.length === 0,
                        nodes:old.nodes.every(node => node.isConnected && (!node.id || document.getElementById(node.id) === node)),
                        groups:old.groups.every(group => group.isConnected && document.getElementById(group.id) === group),
                        independent:old.groups.every(group => group.open === (group.dataset.toolSegmentId === keys[0])),
                        focus:document.activeElement === old.focus,
                        selection:selection.anchorNode === old.text && selection.anchorOffset === 3 &&
                          selection.focusNode === old.text && selection.focusOffset === 1
                      };
                      return Object.values(checks).every(Boolean) ? true :
                        {phase:{{JsonSerializer.Serialize(phase)}}, checks, failedCommands:window.boundaryFailedCommands};
                    })()
                    """);
                Assert.True(state == "true", state);
            }

            async Task Check(string phase)
            {
                await Model().DrainHistoryAsync();
                await browser.EndBatchAsync();
                var state = await browser.InvokeScript($$"""
                    (() => {
                      const groups = [...document.querySelectorAll('details.chat-tool-group[data-assistant-run-id="{{run}}"]')];
                      const owners = [...new Set(groups.map(group => group.dataset.toolSegmentId))];
                      const leaders = groups.filter(group => !group.querySelector(':scope > summary').hidden);
                      const checks = {
                        fragments: groups.length === {{(usageLeading ? 2 : 4)}},
                        owners: owners.length === 2,
                        leaders: leaders.length === 2,
                        counts: leaders.every(group => group.querySelector('.tool-count-badge').textContent === '2 calls'),
                        names: leaders.length === 2 &&
                          leaders[0].querySelector(':scope > summary').textContent.includes('tool-0, tool-1') &&
                          leaders[1].querySelector(':scope > summary').textContent.includes('tool-2, tool-3'),
                        actions: leaders.every((group, index) => group.previousElementSibling
                          .querySelectorAll('button.inspect-gutter-btn').length === (index === 1 && {{(hasLateResult ? "true" : "false")}} ? 3 : 2)),
                        actionOwners: leaders.every(group => [...group.previousElementSibling.querySelectorAll('button')]
                          .every(button => {
                            const target = document.getElementById(button.dataset.segmentTargetId);
                            return target?.closest('details.chat-tool-group')?.dataset.toolSegmentId === group.dataset.toolSegmentId ||
                              ({{(usageLeading ? "true" : "false")}} && target?.hasAttribute('data-usage-inspect-target') &&
                               target.closest('.chat-message') === group.closest('.chat-message'));
                          })),
                        narration: ['boundary narration A', 'boundary narration B'].every(text =>
                          [...document.querySelectorAll('.chat-text')].some(node =>
                            node.textContent.includes(text) && !node.closest('details.chat-tool-group')))
                      };
                      return Object.values(checks).every(Boolean) ? true : {phase:{{JsonSerializer.Serialize(phase)}},
                        checks, groups:groups.map(group => ({key:group.dataset.toolSegmentId,
                          hidden:group.querySelector(':scope > summary').hidden,
                          summary:group.querySelector(':scope > summary').textContent}))};
                    })()
                    """);
                Assert.True(state == "true", state);
            }
        });
}
