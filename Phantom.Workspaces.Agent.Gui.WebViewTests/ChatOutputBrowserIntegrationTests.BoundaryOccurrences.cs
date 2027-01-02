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
    public Task ActualCanonicalBoundaryOccurrences_InvisibleInsertionsCannotExchangeDisclosureState(
        bool remote, bool reverse, bool virtualHistory)
        => this.fixture.InvokeAsync(async () =>
        {
            const string run = "boundary-occurrences";
            var calls = Enumerable.Range(0, 2).Select(index => new FunctionCallContent(
                $"occurrence-{index}", $"occurrence-tool-{index}",
                new Dictionary<string, object?> { ["argument"] = $"owned argument {index}" })).ToArray();
            var message = new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant, AssistantRunId = run,
                Contents = [new TextContent("occurrence narration A"), calls[0],
                    new TextContent("occurrence narration B"), calls[1]],
            };
            var baseline = Enumerable.Range(0, virtualHistory ? 2001 : 0).Select(index =>
                new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"prefix-{index}")] }).ToArray();
            AgentChat? local = null;
            BrowserRemoteTransport? transport = null;
            AgentChatRunningItem? source = null;
            IAgentChat chat;
            AgentChatRunningItem running;
            if (remote)
            {
                source = new AgentRunningItems(new AgentChatRunningItemCollection()).Create([message]);
                source.AssistantRunId = run;
                (transport, var attached) = await AttachBrowserRemoteAsync(RemoteBrowserSnapshot(
                    baseline.Select(item => JsonSerializer.SerializeToElement(item, AIJsonUtilities.DefaultOptions)).ToArray(), []) with
                {
                    RunningItems = [JsonSerializer.SerializeToElement(new
                    {
                        RunId = "run", source.AssistantRunId, Items = new[] { message },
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
                        """{"kind":"prompt","name":"boundary-occurrences","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
                });
                await local.HistoryPopulated;
                if (baseline.Length != 0) local.CompleteRunningItem(local.CreateRunningItem(baseline));
                chat = local;
                running = local.CreateRunningItem([message]);
                running.AssistantRunId = run;
            }
            await using var lifetime = chat;
            long sequence = 1, marker = 100;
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
            ChatOutputHtmlModel? model = null;
            ChatOutputHtmlModel Model() => model = Assert.IsType<ChatOutputHtmlModel>(typeof(AgentChatOutputControl)
                .GetField("outputModel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(control));
            var window = CreateOffscreenWindow(control);
            try
            {
                window.Show();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await control.BrowserReadyCompleted;
                await Model().HistoryLoaded;
                await Settle();
                await browser.InvokeScript($$"""
                    window.occurrenceGroups = () => [...document.querySelectorAll(
                      'details.chat-tool-group[data-assistant-run-id="{{run}}"]')];
                    occurrenceGroups().forEach(group => group.open = true);
                    document.querySelectorAll('[data-assistant-run-id="{{run}}"] .chat-tool-call')
                      .forEach(call => call.parentElement.open = call.open = true);
                    true
                    """);
                await WaitForNativeHistoryConditionAsync(browser, """
                    occurrenceGroups().length === 2 &&
                    occurrenceGroups().every(group => group.querySelector('.chat-tool-call pre'))
                    """);
                await Payloads();
                await Capture();
                var owner = source ?? running;
                for (var insertion = 0; insertion < 2; insertion++)
                {
                    var receipt = owner.OwnedItems.CaptureTokens()[0];
                    message = message with { Contents =
                        [new UsageContent(new UsageDetails()), new UsageContent(new UsageDetails()), .. message.Contents] };
                    await Publish(receipt with
                    {
                        Contents = [new(receipt.LastContent + 1), new(receipt.LastContent + 2), .. receipt.Contents],
                        LastContent = receipt.LastContent + 2,
                    });
                    await Retained($"two-invisible-insertions-{insertion}");
                }

                // A real merge/split changes membership, unlike the metadata-only key collision.
                await browser.InvokeScript("""
                    getSelection().removeAllRanges();
                    window.occurrenceSummary = occurrenceGroups()[0].querySelector(':scope > summary');
                    occurrenceSummary.focus();
                    true
                    """);
                var boundary = message.Contents.ToList().FindIndex(content =>
                    content is TextContent { Text: "occurrence narration B" });
                var contents = message.Contents.ToArray();
                contents[boundary] = new UsageContent(new UsageDetails());
                message = message with { Contents = contents };
                await Publish(owner.OwnedItems.CaptureTokens()[0]);
                Assert.Equal("true", await browser.InvokeScript($$"""
                    (() => {
                      const leaders = occurrenceGroups().filter(group => !group.querySelector(':scope > summary').hidden);
                      return leaders.length === 1 && leaders[0].open === {{(!reverse ? "true" : "false")}} &&
                        leaders[0].querySelector('.tool-count-badge').textContent === '2 calls' &&
                        window.occurrenceOwners.calls.every(call => call === document.getElementById(call.id)) &&
                        occurrenceSummary === leaders[0].querySelector(':scope > summary') &&
                        document.activeElement === occurrenceSummary;
                    })()
                    """));
                contents[boundary] = new TextContent("occurrence narration B streamed");
                message = message with { Contents = contents };
                await Publish(owner.OwnedItems.CaptureTokens()[0]);
                await Independent();
                await Capture();
                if (local is not null) local.CompleteRunningItem(running);
                else await Accept(new StreamingCompletedEvent
                {
                    RunId = "run", Item = JsonSerializer.SerializeToElement(message, AIJsonUtilities.DefaultOptions),
                    Items = [JsonSerializer.SerializeToElement(message, AIJsonUtilities.DefaultOptions)],
                    Promotions = [new("run", source!.OwnedItems.Revision, source.OwnedItems.CaptureTokens()[0])],
                });
                await Settle();
                await Retained("completion-adoption");
                reconstructed.Observe(chat);
                var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void ReconstructedReady(object? sender, EventArgs args) => reloaded.TrySetResult();
                browser.Ready += ReconstructedReady;
                try
                {
                    control.DataContext = reconstructed;
                    await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    await control.BrowserReadyCompleted;
                }
                finally { browser.Ready -= ReconstructedReady; }
                await Model().HistoryLoaded;
                await Settle();
                Assert.Equal("true", await browser.InvokeScript($$"""
                    window.occurrenceGroups = () => [...document.querySelectorAll(
                      'details.chat-tool-group[data-assistant-run-id="{{run}}"]')];
                    (() => {
                      const groups = occurrenceGroups();
                      const valid = groups.length === 2 && new Set(groups.map(group => group.dataset.toolSegmentId)).size === 2 &&
                        groups.every((group, index) => !group.querySelector(':scope > summary').hidden &&
                          group.querySelector('.tool-count-badge').textContent === '1 calls' &&
                          group.querySelector(':scope > summary').textContent.includes('occurrence-tool-' + index));
                      groups.forEach(group => {
                        group.open = true;
                        const call = group.querySelector('.chat-tool-call');
                        call.open = call.parentElement.open = true;
                      });
                      return valid;
                    })()
                    """));
                await WaitForNativeHistoryConditionAsync(browser,
                    "occurrenceGroups().every(group => group.querySelector('.chat-tool-call pre'))");
                await Payloads();
            }
            finally { window.Close(); model?.Dispose(); }

            async Task Settle()
            {
                await Model().DrainHistoryAsync();
                await browser.EndBatchAsync();
            }
            async Task Publish(RunningMessageTokens receipt)
            {
                using (AgentChatProjectionBatch.Begin())
                    (source ?? running).OwnedItems.RestoreCanonicalOccurrence(message, receipt,
                        checked((source ?? running).OwnedItems.Revision + 1));
                if (remote) await Accept(new StreamingUpdatedEvent
                {
                    RunId = "run", Update = JsonSerializer.SerializeToElement(new[] { message }, AIJsonUtilities.DefaultOptions),
                    Revision = source!.OwnedItems.Revision, Tokens = source.OwnedItems.CaptureTokens(),
                });
                await Settle();
            }
            async Task Payloads()
            {
                for (var index = 0; index < calls.Length; index++)
                {
                    var id = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript(
                        $"document.querySelectorAll('[data-assistant-run-id=\"{run}\"] .chat-tool-call')[{index}].id")))!;
                    await AssertNativeToolPayloadAsync(browser, id, calls[index], $"argument: owned argument {index}");
                }
            }
            async Task Capture()
            {
                await browser.InvokeScript($$"""
                    (() => {
                      const groups = occurrenceGroups();
                      window.occurrenceStateReady = false;
                      let pending = 0;
                      groups.forEach((group, index) => {
                        const open = index === {{(reverse ? 1 : 0)}};
                        if (group.open === open) return;
                        pending++;
                        group.addEventListener('toggle', () => {
                          if (--pending === 0) window.occurrenceStateReady = true;
                        }, {once:true});
                        group.open = open;
                      });
                      if (!pending) window.occurrenceStateReady = true;
                      const calls = groups.map(group => group.querySelector('.chat-tool-call'));
                      const active = calls[{{(reverse ? 1 : 0)}}];
                      active.open = active.parentElement.open = true;
                      const text = document.createTreeWalker(active.querySelector('pre'), NodeFilter.SHOW_TEXT).nextNode();
                      active.querySelector('summary').focus();
                      getSelection().setBaseAndExtent(text, 3, text, 1);
                      window.occurrenceOwners = {groups, calls, text, focus:document.activeElement,
                        keys:groups.map(group => group.dataset.toolSegmentId),
                        gutters:groups.map(group => group.previousElementSibling),
                        buttons:groups.flatMap(group => [...group.previousElementSibling.querySelectorAll('button')]),
                        nodes:groups.flatMap(group => [...group.querySelectorAll('details, summary, pre')])};
                      return true;
                    })()
                    """);
                await WaitForNativeHistoryConditionAsync(browser, "window.occurrenceStateReady");
            }
            async Task Independent()
            {
                var state = await browser.InvokeScript($$"""
                    (() => {
                      const groups = occurrenceGroups(), old = window.occurrenceOwners;
                      const valid = groups.length === 2 && groups.every((group, index) =>
                        group.dataset.toolSegmentId === old.keys[index] &&
                        group.open === (index === {{(reverse ? 1 : 0)}}) &&
                        !group.querySelector(':scope > summary').hidden &&
                        group.querySelector('.tool-count-badge').textContent === '1 calls' &&
                        group.querySelector(':scope > summary').textContent.includes('occurrence-tool-' + index) &&
                        group.previousElementSibling.querySelectorAll('button.inspect-gutter-btn').length === 1 &&
                        [...group.previousElementSibling.querySelectorAll('button.inspect-gutter-btn')].every(button =>
                          document.getElementById(button.dataset.segmentTargetId)?.closest('details.chat-tool-group') === group));
                      return valid ? true : {old:old.keys, expectedOpen:{{(reverse ? 1 : 0)}},
                        groups:groups.map(group => ({key:group.dataset.toolSegmentId, open:group.open,
                          hidden:group.querySelector(':scope > summary').hidden,
                          count:group.querySelector('.tool-count-badge').textContent}))};
                    })()
                    """);
                Assert.True(state == "true", state);
            }
            async Task Retained(string phase)
            {
                await Independent();
                var state = await browser.InvokeScript($$"""
                    (() => {
                      const old = window.occurrenceOwners, selection = getSelection(), groups = occurrenceGroups();
                      const checks = {
                        roots:groups.every((group, index) => group === old.groups[index]),
                        gutters:groups.every((group, index) => group.previousElementSibling === old.gutters[index]),
                        buttons:old.buttons.every(button => button.isConnected && old.gutters.some(gutter => gutter.contains(button))),
                        nodes:old.nodes.every(node => node.isConnected && (!node.id || document.getElementById(node.id) === node)),
                        focus:document.activeElement === old.focus,
                        selection:selection.anchorNode === old.text && selection.anchorOffset === 3 &&
                          selection.focusNode === old.text && selection.focusOffset === 1
                      };
                      return Object.values(checks).every(Boolean) ? true : {phase:{{JsonSerializer.Serialize(phase)}}, checks};
                    })()
                    """);
                Assert.True(state == "true", state);
            }
        });
}
