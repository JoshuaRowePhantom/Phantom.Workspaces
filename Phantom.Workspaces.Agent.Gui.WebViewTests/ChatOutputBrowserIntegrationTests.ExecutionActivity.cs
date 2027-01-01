using System.Collections.ObjectModel;
using System.Text.Json;
using GitHub.Copilot;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Fact]
    public Task ExecutionActivity_OffscreenCompletionRetiresStateAndRemountIsIdle()
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            var source = new AgentExecutionActivitySource();
            var time = DateTimeOffset.Parse("2026-12-19T20:00:00Z");
            var start = new ToolExecutionStartEvent
            {
                Id = Guid.NewGuid(), Timestamp = time,
                Data = new ToolExecutionStartData { ToolCallId = "remount", ToolName = "task" },
            };
            using var model = new ChatOutputHtmlModel(new ObservableCollection<AgentChatHistoryItem>
            {
                new() { Role = ChatRole.Assistant, Contents = [CopilotToolEventMapper.MapToolStart(start)] },
            }, [], () => false, new BrowserSink(browser));
            try
            {
                model.AttachExecutionActivity(source);
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('[data-execution-key]') !== null");
                source.Observe(start);
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.tool-invocation-status').dataset.active === 'true'");
                await browser.InvokeScript("""
                    window.remountRow = document.querySelector('[data-execution-key]');
                    window.remountParent = remountRow.parentElement;
                    remountRow.remove();
                    """);
                await WaitForNativeHistoryConditionAsync(browser, "ChatExecutionActivity.diagnostics().rows === 0");
                await browser.InvokeScript("remountParent.append(remountRow)");
                await WaitForNativeHistoryConditionAsync(browser, "remountRow.querySelector('.tool-invocation-status').dataset.active === 'true'");
                await browser.InvokeScript("remountRow.remove()");
                await WaitForNativeHistoryConditionAsync(browser, "ChatExecutionActivity.diagnostics().rows === 0");
                source.Observe(new ToolExecutionCompleteEvent
                {
                    Id = Guid.NewGuid(), Timestamp = time.AddSeconds(1),
                    Data = new ToolExecutionCompleteData { ToolCallId = "remount", Success = true },
                });
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, "ChatExecutionActivity.diagnostics().states === 0");
                await browser.InvokeScript("remountParent.append(remountRow)");
                await WaitForNativeHistoryConditionAsync(browser,
                    "remountRow.isConnected && remountRow.querySelector('.tool-invocation-status').dataset.active === 'false'");
            }
            finally { model.Dispose(); await model.HistoryProjectionSettled; window.Close(); }
        });

    [Fact]
    public Task ExecutionActivity_ReturnedSpawn_AnimatesOnlyItsRealNativeAncestorNotItsRowOrIdleRoot()
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            var source = new AgentExecutionActivitySource();
            var time = DateTimeOffset.Parse("2026-12-19T20:00:00Z");
            var parent = new ToolExecutionStartEvent
            {
                Id = Guid.NewGuid(), Timestamp = time,
                Data = new ToolExecutionStartData { ToolCallId = "spawn", ToolName = "task" },
            };
            var first = new AgentChatHistoryItem { Role = ChatRole.Assistant,
                Contents = [CopilotToolEventMapper.MapToolStart(parent), new FunctionCallContent("idle", "task", null)],
                AssistantRunId = "ancestor-run" };
            var other = new AgentChatHistoryItem { Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("other", "task", null), new FunctionCallContent("other2", "task", null)],
                AssistantRunId = "ancestor-run" };
            using var model = new ChatOutputHtmlModel(new ObservableCollection<AgentChatHistoryItem>
                { first, new() { Role = ChatRole.Assistant, Contents = [new TextContent("narration barrier")], AssistantRunId = "ancestor-run" }, other },
                [], () => false, new BrowserSink(browser));
            try
            {
                model.AttachExecutionActivity(source);
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('[data-execution-key]') !== null");
                await browser.InvokeScript("""
                    ChatActivityClock.control(333);
                    window.spawnRow = document.querySelector('[data-execution-key]');
                    window.spawnGroup = spawnRow.closest('details.chat-tool-group, details.chat-tool-group-wrapper');
                    window.spawnSummary = spawnGroup.querySelector(':scope > summary');
                    """);
                source.Observe(parent);
                source.Observe(new SubagentStartedEvent
                {
                    Id = Guid.NewGuid(), AgentId = "child", Timestamp = time.AddSeconds(1),
                    Data = new SubagentStartedData { ToolCallId = "spawn", AgentName = "child", AgentDisplayName = "Child", AgentDescription = "Synthetic child" },
                });
                source.Observe(new ToolExecutionStartEvent
                {
                    Id = Guid.NewGuid(), AgentId = "child", Timestamp = time.AddSeconds(2),
                    Data = new ToolExecutionStartData { ToolCallId = "child-call", ToolName = "task" },
                });
                source.Observe(new ToolExecutionCompleteEvent
                {
                    Id = Guid.NewGuid(), Timestamp = time.AddSeconds(3),
                    Data = new ToolExecutionCompleteData { ToolCallId = "spawn", Success = true },
                });
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    "spawnSummary.querySelector('[data-group-activity]').dataset.active === 'true' && spawnRow.querySelector(':scope > summary .tool-invocation-status').dataset.active === 'false'");
                Assert.Equal("true", await EvalAsync(browser, """
                    spawnRow.isConnected && spawnGroup.isConnected &&
                    spawnSummary.querySelector('.tool-group-activity-label').textContent === 'Running: 1 invocation' &&
                    document.getElementById('chat-root-activity').querySelector('.chat-activity-clock').dataset.active === 'false' &&
                    Array.from(document.querySelectorAll('[data-group-activity]')).filter(marker => marker.dataset.active === 'true').length === 1 &&
                    Array.from(document.querySelectorAll('.tool-invocation-status')).every(marker => marker.dataset.active === 'false')
                    """));
                source.Observe(new ToolExecutionCompleteEvent
                {
                    Id = Guid.NewGuid(), AgentId = "child", Timestamp = time.AddSeconds(4),
                    Data = new ToolExecutionCompleteData { ToolCallId = "child-call", Success = true },
                });
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    "spawnSummary.querySelector('[data-group-activity]').dataset.active === 'false'");
                Assert.Equal("true", await EvalAsync(browser, "ChatActivityClock.diagnostics().active === 0"));
            }
            finally { model.Dispose(); await model.HistoryProjectionSettled; window.Close(); }
        });

    [Fact]
    public Task ExecutionActivity_T4OnlyExecuting_PreservesNativeRowsAndIndependentGroupClock()
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            var activity = new AgentExecutionActivitySource();
            var time = DateTimeOffset.Parse("2026-12-19T20:00:00Z");
            var starts = new[] { "read_agent", "powershell", "write_agent", "task" }.Select((name, index) =>
                new ToolExecutionStartEvent
                {
                    Id = Guid.NewGuid(), Timestamp = time.AddSeconds(index * 2),
                    Data = new ToolExecutionStartData { ToolCallId = "t" + index, ToolName = name },
                }).ToArray();
            var run = new AgentChatRunningItem();
            run.Items.Add(new() { Role = ChatRole.Assistant,
                Contents = starts.Select(CopilotToolEventMapper.MapToolStart).Cast<AIContent>().ToArray(), AssistantRunId = "activity-run" });
            using var model = new ChatOutputHtmlModel([], new ObservableCollection<AgentChatRunningItem> { run },
                () => false, new BrowserSink(browser));
            try
            {
                model.AttachExecutionActivity(activity);
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelectorAll('[data-execution-key]').length === 4");
                await browser.InvokeScript("""
                    ChatActivityClock.control(0);
                    window.activityRows = Array.from(document.querySelectorAll('[data-execution-key]'));
                    window.activitySummaries = activityRows.map(row => row.querySelector(':scope > summary'));
                    window.activityGroup = activityRows[0].closest('.chat-tool-group');
                    window.activityGroupSummary = activityGroup.querySelector(':scope > summary');
                    window.activityFooter = document.getElementById('chat-root-activity');
                    """);
                Assert.Equal("true", await EvalAsync(browser, """
                    activityRows.every(row => row.querySelector(':scope > summary > .tool-invocation-status').dataset.active === 'false') &&
                    activityGroupSummary.querySelector('[data-group-activity]').dataset.active === 'false' &&
                    ChatActivityClock.diagnostics().active === 0
                    """));
                for (var index = 0; index < starts.Length; index++)
                {
                    activity.Observe(starts[index]);
                    if (index < 3) activity.Observe(new ToolExecutionCompleteEvent
                    {
                        Id = Guid.NewGuid(), Timestamp = time.AddSeconds(index * 2 + 1),
                        Data = new ToolExecutionCompleteData { ToolCallId = "t" + index, Success = true },
                    });
                }
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    "activityRows[3].querySelector(':scope > summary > .tool-invocation-status').dataset.active === 'true'");
                Assert.Equal("true", await EvalAsync(browser, """
                    activityRows.every((row, i) => row === document.querySelectorAll('[data-execution-key]')[i] &&
                      activitySummaries[i] === row.querySelector(':scope > summary')) &&
                    activityRows.slice(0, 3).every(row => row.querySelector(':scope > summary > .tool-invocation-status').dataset.active === 'false') &&
                    activityRows[3].querySelector(':scope > summary .tool-invocation-label').textContent === '(Running)' &&
                    activityGroupSummary.querySelector('[data-group-activity]').dataset.active === 'true' &&
                    activityGroupSummary.querySelectorAll('[data-clock-frame]').length === 12 &&
                    activityFooter.querySelector('.chat-activity-clock').dataset.active === 'true'
                    """));
                await browser.InvokeScript("activityGroup.open = false;");
                Assert.Equal("true", await EvalAsync(browser, """
                    activityGroupSummary.querySelector('[data-group-activity]').dataset.active === 'true' &&
                    !activityGroup.open && !activityRows[3].checkVisibility() &&
                    activityGroupSummary.querySelector('.chat-activity-clock').checkVisibility() &&
                    activityFooter === document.getElementById('chat-root-activity')
                    """));
                await browser.InvokeScript("activityGroup.open = true;");
                Assert.Equal("true", await EvalAsync(browser, """
                    activityRows[3].getBoundingClientRect().height > 0 &&
                    activityRows[3].querySelector(':scope > summary .tool-invocation-label').textContent === '(Running)'
                    """));
                activity.Observe(new ToolExecutionCompleteEvent
                {
                    Id = Guid.NewGuid(), Timestamp = time.AddSeconds(8),
                    Data = new ToolExecutionCompleteData { ToolCallId = "t3", Success = true },
                });
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser,
                    "activityRows[3].querySelector(':scope > summary > .tool-invocation-status').dataset.active === 'false'");
                Assert.Equal("true", await EvalAsync(browser, """
                    activityRows.every(row => row.isConnected) &&
                    activityGroup === activityRows[3].closest('.chat-tool-group') &&
                    activityGroupSummary.querySelector('[data-group-activity]').dataset.active === 'false' &&
                    ChatActivityClock.diagnostics().active === 0 && ChatActivityClock.diagnostics().timers === 0
                    """));
            }
            finally { model.Dispose(); await model.HistoryProjectionSettled; window.Close(); }
        });

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public Task ExecutionActivity_AllNativeFrames_KeepFixedGeometryAndOnlyOneSharedPhaseMutation(int count)
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            var activity = new AgentExecutionActivitySource();
            var time = DateTimeOffset.Parse("2026-12-19T20:00:00Z");
            var starts = Enumerable.Range(0, count).Select(index => new ToolExecutionStartEvent
            {
                Id = Guid.NewGuid(), Timestamp = time.AddSeconds(index),
                Data = new ToolExecutionStartData { ToolCallId = "call" + index, ToolName = "synthetic" },
            }).ToArray();
            var run = new AgentChatRunningItem();
            run.Items.Add(new() { Role = ChatRole.Assistant,
                Contents = starts.Take(count - 1).Select(CopilotToolEventMapper.MapToolStart).Cast<AIContent>().ToArray(), AssistantRunId = "clock-run" });
            using var model = new ChatOutputHtmlModel([], new ObservableCollection<AgentChatRunningItem> { run },
                () => false, new BrowserSink(browser));
            try
            {
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                model.AttachExecutionActivity(activity);
                await browser.InvokeScript("ChatActivityClock.control(0);");
                foreach (var start in starts.Take(count - 1)) activity.Observe(start);
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('[data-group-activity]')?.dataset.active === 'true'");
                await browser.InvokeScript("ChatActivityClock.control(1998); window.earlyClockRow = document.querySelector('[data-execution-key]');");
                activity.Observe(starts[^1]);
                run.Items.Add(new() { Role = ChatRole.Assistant, Contents = [CopilotToolEventMapper.MapToolStart(starts[^1])],
                    AssistantRunId = "clock-run" });
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, $$"""
                    document.querySelectorAll('[data-execution-key]').length === {{count}} &&
                    Array.from(document.querySelectorAll('[data-execution-key]')).at(-1).querySelector(':scope > summary .tool-invocation-status').dataset.active === 'true'
                    """);
                Assert.Equal("true", await EvalAsync(browser, """
                    document.documentElement.dataset.activityFrame === '6' &&
                    earlyClockRow === document.querySelector('[data-execution-key]') &&
                    getComputedStyle(earlyClockRow.querySelector(':scope > summary .tool-invocation-dot')).opacity ===
                    getComputedStyle(Array.from(document.querySelectorAll('[data-execution-key]')).at(-1).querySelector(':scope > summary .tool-invocation-dot')).opacity &&
                    ChatActivityClock.diagnostics().timerStarts === 0
                    """));
                await browser.InvokeScript("ChatActivityClock.control(0);");
                await browser.InvokeScript("""
                    window.frameRows = Array.from(document.querySelectorAll('[data-execution-key]'));
                    window.frameSummary = frameRows[0].closest('.chat-tool-group').querySelector(':scope > summary');
                    window.frameFooter = document.getElementById('chat-root-activity');
                    window.frameTargets = [frameSummary, frameFooter, ...frameRows.map(row => row.querySelector(':scope > summary'))];
                    window.frameRects = frameTargets.map(node => JSON.stringify(node.getBoundingClientRect().toJSON()));
                    window.frameScroll = [document.documentElement.scrollHeight, scrollY];
                    window.frameMutations = [];
                    window.frameObserver = new MutationObserver(records => frameMutations.push(...records.map(record =>
                        ({type:record.type, target:record.target === document.documentElement ? 'root' : 'other', name:record.attributeName}))));
                    frameObserver.observe(document.documentElement, {subtree:true, attributes:true, childList:true, characterData:true});
                    """);
                for (var phase = 1; phase <= 12; phase++)
                {
                    await browser.InvokeScript($"ChatActivityClock.control({phase * 333});");
                    Assert.Equal("true", await EvalAsync(browser, $$"""
                        document.documentElement.dataset.activityFrame === '{{phase % 12}}' &&
                        frameTargets.every((node, i) => frameRects[i] === JSON.stringify(node.getBoundingClientRect().toJSON())) &&
                        frameFooter.getBoundingClientRect().bottom === innerHeight &&
                        document.documentElement.scrollHeight === frameScroll[0] && scrollY === frameScroll[1] &&
                        frameSummary.querySelectorAll('.chat-activity-clock > span').length === 12 &&
                        Array.from(frameSummary.querySelectorAll('.chat-activity-clock > span')).filter(node => getComputedStyle(node).opacity === '1').length === 1 &&
                        getComputedStyle(frameSummary.querySelector('[data-clock-frame="{{phase % 12}}"]')).opacity === '1' &&
                        frameRows.every(row => row.isConnected && row.querySelector(':scope > summary .tool-invocation-label').textContent === '(Running)')
                        """));
                }
                Assert.Equal("true", await EvalAsync(browser, $$"""
                    frameMutations.length === 12 &&
                    frameMutations.every(record => record.type === 'attributes' && record.target === 'root' && record.name === 'data-activity-frame') &&
                    ChatActivityClock.diagnostics().active === {{count * 2 + 2}} &&
                    ChatActivityClock.diagnostics().timers === 0
                    """));
                this.output.WriteLine(await EvalAsync(browser, "({clock:ChatActivityClock.diagnostics(),activity:ChatExecutionActivity.diagnostics(),mutations:frameMutations.length})"));
            }
            finally
            {
                await browser.InvokeScript("window.frameObserver?.disconnect();");
                model.Dispose(); await model.HistoryProjectionSettled; window.Close();
            }
        });

    [Fact]
    public Task ExecutionActivity_RootOnlyNativeFooter_HandlesMotionVisibilityAndDetachWithoutInventingTools()
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            var activity = new AgentExecutionActivitySource();
            using var model = new ChatOutputHtmlModel([], [], () => false, new BrowserSink(browser));
            try
            {
                model.AttachExecutionActivity(activity);
                await model.HistoryLoaded;
                await browser.InvokeScript("ChatActivityClock.control(0); window.rootFooter = document.getElementById('chat-root-activity');");
                activity.Observe(new AssistantReasoningDeltaEvent
                {
                    Id = Guid.NewGuid(), Timestamp = DateTimeOffset.Parse("2026-12-19T20:00:00Z"),
                    Data = new AssistantReasoningDeltaData { ReasoningId = "synthetic", DeltaContent = "test" },
                });
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, "document.getElementById('chat-root-activity-label').textContent === 'Thinking'");
                await browser.InvokeScript("""
                    Object.defineProperty(ChatActivityClock.motionQuery, 'matches', {configurable:true,value:true});
                    ChatActivityClock.motionQuery.dispatchEvent(new Event('change'));
                    ChatActivityClock.release();
                    """);
                Assert.Equal("true", await EvalAsync(browser, """
                    rootFooter === document.getElementById('chat-root-activity') &&
                    rootFooter.getBoundingClientRect().bottom === innerHeight &&
                    rootFooter.querySelector('.chat-activity-clock').dataset.active === 'true' &&
                    ChatActivityClock.diagnostics().reduced && ChatActivityClock.diagnostics().timers === 0 &&
                    document.querySelectorAll('[data-execution-key]').length === 0 &&
                    document.querySelectorAll('.chat-tool-group').length === 0
                    """));
                await browser.InvokeScript("""
                    Object.defineProperty(document, 'hidden', {configurable:true,value:true});
                    document.dispatchEvent(new Event('visibilitychange'));
                    Object.defineProperty(ChatActivityClock.motionQuery, 'matches', {configurable:true,value:false});
                    ChatActivityClock.motionQuery.dispatchEvent(new Event('change'));
                    """);
                Assert.Equal("true", await EvalAsync(browser,
                    "ChatActivityClock.diagnostics().hidden && ChatActivityClock.diagnostics().timers === 0 && document.getElementById('chat-root-activity-label').textContent === 'Thinking'"));
                await browser.InvokeScript("""
                    Object.defineProperty(document, 'hidden', {configurable:true,value:false});
                    document.dispatchEvent(new Event('visibilitychange'));
                    """);
                Assert.Equal("true", await EvalAsync(browser,
                    "ChatActivityClock.diagnostics().timers === 1 && rootFooter.querySelectorAll('[aria-hidden=\"true\"] > [data-clock-frame]').length === 12"));
                await browser.InvokeScript("window.dispatchEvent(new Event('pagehide'));");
                Assert.Equal("true", await EvalAsync(browser,
                    "ChatActivityClock.diagnostics().detached && ChatActivityClock.diagnostics().timers === 0 && rootFooter === document.getElementById('chat-root-activity')"));
            }
            finally { model.Dispose(); await model.HistoryProjectionSettled; window.Close(); }
        });
}
