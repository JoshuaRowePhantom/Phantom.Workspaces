using Avalonia.Headless.XUnit;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Xunit;

using Phantom.Workspaces.Testing.Gui;

namespace Phantom.Workspaces.Agent.Gui.Tests;

/// <summary>
/// Structural invariants for the chat HTML output pipeline (issue #893): a representative
/// end-to-end scenario is driven through <see cref="ChatOutputHtmlModel"/> and every recorded sink
/// operation is checked against the pipeline-wide invariants — no removed shell ids, no mutation
/// of persistent containers, approved id namespaces only, nested diff-target ids preserved by
/// grouping, and no duplicate element ids in the composed DOM content.
/// </summary>
public sealed class ChatOutputHtmlStructuralInvariantsTests
{
    private sealed record Operation(string Kind, string Path, ChatOutputUpdateLocation Location, string Content,
        ChatOutputToolContentPatch? ToolPatch = null, ChatOutputContentMove? Move = null);

    private sealed class RecordingSink : IChatOutputHtmlSink
    {
        public List<Operation> Operations { get; } = [];
        public void PatchToolContent(ChatOutputToolContentPatch patch)
            => this.Operations.Add(new("patch", patch.Path, ChatOutputUpdateLocation.Replace, patch.BodyHtml, patch));
        public void MoveContent(ChatOutputContentMove move)
            => this.Operations.Add(new("move", move.Path, ChatOutputUpdateLocation.Append, "", Move: move));

        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => this.Operations.Add(new Operation("update", path, location, content));

        public void RemoveContent(string path)
            => this.Operations.Add(new Operation("remove", path, ChatOutputUpdateLocation.Replace, string.Empty));

        public void ScrollToBottom()
            => this.Operations.Add(new Operation("scroll", string.Empty, ChatOutputUpdateLocation.Replace, string.Empty));

        public void BeginBatch() { }

        public void EndBatch() { }
    }

    private static AgentChatHistoryItem TextMessage(ChatRole role, string text)
        => new() { Role = role, Contents = [new TextContent(text)] };

    private static AgentChatHistoryItem ToolCallMessage(string toolName, string callId)
        => new() { Role = ChatRole.Assistant, Contents = [new FunctionCallContent(callId, toolName)] };

    private static AgentChatHistoryItem ToolResultMessage(string callId)
        => new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent(callId, "result")] };

    [AvaloniaFact(Timeout = 15_000)]
    public async Task ChatOutput_PlaceholderBetweenGroupedCallsReceivesText_PreservesEncounterOrder()
    {
        var item = new AgentChatRunningItem { AssistantRunId = "parent-run" };
        var sink = new RecordingSink();
        using var model = new ChatOutputHtmlModel([], new ObservableCollection<AgentChatRunningItem> { item }, () => true, sink);
        await model.HistoryLoaded;
        item.Items.Add(ToolCallMessage("read", "c1") with { AssistantRunId = item.AssistantRunId });
        item.Items.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = item.AssistantRunId });
        item.Items.Add(ToolCallMessage("write", "c2") with { AssistantRunId = item.AssistantRunId });
        item.Items.Add(ToolResultMessage("c1"));
        item.Items.Add(ToolResultMessage("c2"));
        var root = MiniDom.CreateShellRoot();
        await ReplayOperationsAsync(root, sink, model);
        sink.Operations.Clear();
        item.Items[1] = TextMessage(ChatRole.Assistant, "parent reply") with { AssistantRunId = item.AssistantRunId };
        await ReplayOperationsAsync(root, sink, model);
        var runId = ChatOutputHtmlRenderer.RunningItemId(model.GenerationId, 0);
        var ids = root.AllIds().ToList();
        Assert.True(ids.IndexOf(runId + "-group-0") < ids.IndexOf(runId + "-msg-1"));
        Assert.True(ids.IndexOf(runId + "-msg-1") < ids.IndexOf(runId + "-group-2"));
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Contains(sink.Operations, operation => operation.Content.Contains("result", StringComparison.Ordinal));
        Assert.Null(root.FindById(ChatOutputHtmlRenderer.ContentId(runId + "-msg-0", 0) + "-result"));
        Assert.Null(root.FindById(ChatOutputHtmlRenderer.ContentId(runId + "-msg-2", 0) + "-result"));
        Assert.NotNull(root.FindById(ChatOutputHtmlRenderer.ContentId(runId + "-msg-3", 0)));
        Assert.NotNull(root.FindById(ChatOutputHtmlRenderer.ContentId(runId + "-msg-4", 0)));
        Assert.True(ids.IndexOf(runId + "-msg-1") < ids.IndexOf(runId + "-msg-3"));
        Assert.True(ids.IndexOf(runId + "-msg-3") < ids.IndexOf(runId + "-msg-4"));
        sink.Operations.Clear();
        item.Items[1] = TextMessage(ChatRole.Assistant, " ") with { AssistantRunId = item.AssistantRunId };
        await ReplayOperationsAsync(root, sink, model);
        Assert.Null(root.FindById(runId + "-msg-1"));
        Assert.Null(root.FindById(runId + "-group-2"));
        Assert.NotNull(root.FindById(ChatOutputHtmlRenderer.ContentId(runId + "-msg-2", 0)));
        Assert.NotNull(root.FindById(ChatOutputHtmlRenderer.ContentId(runId + "-msg-0", 0) + "-result"));
        Assert.NotNull(root.FindById(ChatOutputHtmlRenderer.ContentId(runId + "-msg-2", 0) + "-result"));
        Assert.Null(root.FindById(runId + "-msg-3"));
        Assert.Null(root.FindById(runId + "-msg-4"));
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task ResultOwnership_MultipleRemovalsKeepDomFlagsGroupsAndOrderConsistent()
    {
        var item = new AgentChatRunningItem { AssistantRunId = "parent-run" };
        var sink = new RecordingSink();
        using var model = new ChatOutputHtmlModel([], new ObservableCollection<AgentChatRunningItem> { item }, () => true, sink);
        await model.HistoryLoaded;
        item.Items.Add(ToolCallMessage("read", "c1") with { AssistantRunId = item.AssistantRunId });
        item.Items.Add(TextMessage(ChatRole.Assistant, "prose"));
        item.Items.Add(ToolResultMessage("c1") with { AssistantRunId = item.AssistantRunId });
        item.Items.Add(ToolCallMessage("write", "c2") with { AssistantRunId = item.AssistantRunId });
        item.Items.Add(ToolResultMessage("c2") with { AssistantRunId = item.AssistantRunId });
        var root = MiniDom.CreateShellRoot();
        await ReplayOperationsAsync(root, sink, model);
        var runId = ChatOutputHtmlRenderer.RunningItemId(model.GenerationId, 0);
        var firstResultId = ChatOutputHtmlRenderer.ContentId(runId + "-msg-0", 0) + "-result";
        var secondResultId = ChatOutputHtmlRenderer.ContentId(runId + "-msg-3", 0) + "-result";
        var firstCall = root.FindById(ChatOutputHtmlRenderer.ContentId(runId + "-msg-0", 0) + "-call");
        var secondCall = root.FindById(ChatOutputHtmlRenderer.ContentId(runId + "-msg-3", 0) + "-call");
        Assert.NotNull(firstCall);
        Assert.NotNull(secondCall);
        Assert.NotNull(root.FindById(runId + "-msg-2"));
        sink.Operations.Clear();
        item.Items.RemoveAt(1);
        await ReplayOperationsAsync(root, sink, model);
        Assert.Null(root.FindById(runId + "-msg-2"));
        Assert.NotNull(root.FindById(firstResultId));
        Assert.NotNull(root.FindById(secondResultId));
        Assert.Same(firstCall, root.FindById(firstCall.Id!));
        Assert.Same(secondCall, root.FindById(secondCall.Id!));
        Assert.Null(root.FindById(runId + "-group-3"));
        sink.Operations.Clear();
        item.Items.RemoveAt(3);
        await ReplayOperationsAsync(root, sink, model);
        Assert.Null(root.FindById(runId + "-msg-2"));
        Assert.NotNull(root.FindById(firstResultId));
        Assert.Null(root.FindById(secondResultId));
        sink.Operations.Clear();
        item.Items.RemoveAt(0);
        await ReplayOperationsAsync(root, sink, model);
        Assert.NotNull(root.FindById(runId + "-msg-2"));
        Assert.Null(root.FindById(firstResultId));
        var ids = root.AllIds().ToList();
        Assert.True(ids.IndexOf(runId + "-msg-2") < ids.IndexOf(runId + "-group-3"));
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task ChatOutput_DescendantRepairWithExistingWrapper_PreservesUniqueIdsAndSiblingOrder()
    {
        var running = new ObservableCollection<AgentChatRunningItem>();
        var sink = new RecordingSink();
        using var model = new ChatOutputHtmlModel([], running, () => true, sink);
        await model.HistoryLoaded;
        for (var index = 0; index < 3; index++)
        {
            var item = new AgentChatRunningItem();
            item.Items.Add(TextMessage(ChatRole.Assistant, $"reply {index}"));
            running.Add(item);
        }
        var root = MiniDom.CreateShellRoot();
        await ReplayOperationsAsync(root, sink, model);
        var before = root.AllIds().ToList();
        foreach (var index in new[] { 1, 0, 2 })
        {
            sink.Operations.Clear();
            var runId = ChatOutputHtmlRenderer.RunningItemId(model.GenerationId, index);
            var contentId = ChatOutputHtmlRenderer.ContentId(ChatOutputHtmlRenderer.RunningMessageId(runId, 0), 0);
            root.RemoveById(contentId);
            model.NotifyInsertionFailed(contentId);
            await ReplayOperationsAsync(root, sink, model);
            Assert.Equal(before, root.AllIds().ToList());
            Assert.DoesNotContain(sink.Operations, operation =>
                operation.Kind == "remove" && operation.Path != runId);
            sink.Operations.Clear();
            running[index].Items[0] = TextMessage(ChatRole.Assistant, "repaired streaming");
            await ReplayOperationsAsync(root, sink, model);
            Assert.Equal(before, root.AllIds().ToList());
        }
    }

    private static async Task ReplayOperationsAsync(MiniDom root, RecordingSink sink, ChatOutputHtmlModel model)
    {
        await model.DrainHistoryAsync();
        foreach (var operation in sink.Operations)
        {
            if (operation.Kind == "remove")
            {
                root.RemoveById(operation.Path);
            }
            else if (operation.Kind == "update")
            {
                var target = root.FindById(operation.Path);
                Assert.True(target is not null, $"Missing DOM owner '{operation.Path}'.");
                target!.Apply(operation.Location, MiniDom.ParseFragment(operation.Content));
            }
            else if (operation.ToolPatch is { } patch)
            {
                var target = root.FindById(patch.Path);
                Assert.NotNull(target);
                target.ApplyDetailsPatch(patch);
            }
            else if (operation.Move is { } move) root.ApplyMove(move);
            var ids = root.AllIds().ToList();
            Assert.Equal(ids.Count, ids.Distinct().Count());
        }
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task ChatOutput_SameRunPromotedAcrossHistoryAndRunning_UsesOneStableToolGroup()
    {
        var history = new ObservableCollection<AgentChatHistoryItem>();
        var runningItem = new AgentChatRunningItem { AssistantRunId = "run" };
        var running = new ObservableCollection<AgentChatRunningItem> { runningItem };
        var sink = new RecordingSink();
        using var model = new ChatOutputHtmlModel(history, running, () => true, sink);
        await model.HistoryLoaded;

        runningItem.Items.Add(ToolCallMessage("read", "c1") with { AssistantRunId = "run" });
        runningItem.Items.Add(TextMessage(ChatRole.Assistant, "working") with { AssistantRunId = "run" });
        runningItem.Items.Add(ToolCallMessage("write", "c2") with { AssistantRunId = "run" });
        history.Add(ToolCallMessage("read", "c1") with { AssistantRunId = "run" });
        history.Add(ToolResultMessage("c1") with { AssistantRunId = "run" });
        history.Add(TextMessage(ChatRole.Assistant, "working") with { AssistantRunId = "run" });
        await model.DrainHistoryAsync();
        Assert.DoesNotContain(sink.Operations, op => op.Path == ChatOutputHtmlRenderer.HistoryContainerId &&
            op.Content.Contains("id=\"tool-group-0\"", StringComparison.Ordinal));

        runningItem.Items.Clear();
        history.Add(ToolCallMessage("write", "c2") with { AssistantRunId = "run" });
        history.Add(ToolResultMessage("c2") with { AssistantRunId = "run" });
        await model.DrainHistoryAsync();
        Assert.DoesNotContain(sink.Operations, op =>
            op.Path == ChatOutputHtmlRenderer.HistoryContainerId &&
            op.Content.Contains("id=\"tool-group-0\"", StringComparison.Ordinal));
        running.Remove(runningItem);
        await model.DrainHistoryAsync();

        var groupId = ChatOutputHtmlRenderer.ToolGroupId(0);
        Assert.Contains(sink.Operations, op => op.Content.Contains($"id=\"{groupId}-details\"", StringComparison.Ordinal));
        Assert.Contains(sink.Operations, op => op.Content.Contains("working", StringComparison.Ordinal)
            && op.Path == groupId && op.Location == ChatOutputUpdateLocation.After);
        Assert.Contains(sink.Operations, op => op.Content.Contains("write", StringComparison.Ordinal)
            && op.Content.Contains("-group-2-details", StringComparison.Ordinal));
        Assert.DoesNotContain(sink.Operations, op => op.Path == ChatOutputHtmlRenderer.HistoryContainerId
            && op.Content.Contains("id=\"tool-group-1\"", StringComparison.Ordinal));
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task ChatOutput_HistoryReloadAfterCompletedRun_MatchesLiveGroupedShape()
    {
        var items = new[]
        {
            ToolCallMessage("read", "c1") with { AssistantRunId = "run" },
            ToolResultMessage("c1") with { AssistantRunId = "run" },
            TextMessage(ChatRole.Assistant, "working") with { AssistantRunId = "run" },
            ToolCallMessage("write", "c2") with { AssistantRunId = "run" },
            ToolResultMessage("c2") with { AssistantRunId = "run" },
        };
        var history = new ObservableCollection<AgentChatHistoryItem>();
        var liveSink = new RecordingSink();
        using var live = new ChatOutputHtmlModel(history, new ObservableCollection<AgentChatRunningItem>(), () => true, liveSink);
        await live.HistoryLoaded;
        foreach (var item in items) history.Add(item);
        await live.DrainHistoryAsync();

        var reloadSink = new RecordingSink();
        using var reload = new ChatOutputHtmlModel(new ObservableCollection<AgentChatHistoryItem>(items),
            new ObservableCollection<AgentChatRunningItem>(), () => true, reloadSink);
        await reload.HistoryLoaded;
        var html = string.Concat(reloadSink.Operations.Select(op => op.Content));
        Assert.Equal(2, Regex.Matches(html, "class=\"chat-content chat-tool-group\"").Count);
        Assert.Contains("working", html);
        Assert.Contains("read", html);
        Assert.Contains("write", html);
        Assert.Contains("result", html);
        Assert.True(html.IndexOf("read", StringComparison.Ordinal) <
            html.IndexOf("working", StringComparison.Ordinal));
        Assert.True(html.IndexOf("working", StringComparison.Ordinal) <
            html.IndexOf("write", StringComparison.Ordinal));
        Assert.Contains(liveSink.Operations, op => op.Content.Contains("id=\"tool-group-0-details\"", StringComparison.Ordinal));
        Assert.Contains(liveSink.Operations, op => op.Content.Contains("id=\"tool-group-3-details\"", StringComparison.Ordinal));
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task ChatOutput_HistoryReloadWithInterleavedSystemNotification_MatchesLiveDomOrder()
    {
        var items = new[]
        {
            ToolCallMessage("first_tool", "c1") with { AssistantRunId = "run" },
            TextMessage(ChatRole.System, "agent idle") with { AssistantRunId = "run" },
            ToolCallMessage("second_tool", "c2") with { AssistantRunId = "run" },
            TextMessage(ChatRole.Assistant, "after tools") with { AssistantRunId = "run" },
        };
        var history = new ObservableCollection<AgentChatHistoryItem>();
        var liveSink = new RecordingSink();
        using var live = new ChatOutputHtmlModel(history, new ObservableCollection<AgentChatRunningItem>(), () => true, liveSink);
        await live.HistoryLoaded;
        foreach (var item in items) history.Add(item);
        await live.DrainHistoryAsync();

        var reloadSink = new RecordingSink();
        using var reload = new ChatOutputHtmlModel(new ObservableCollection<AgentChatHistoryItem>(items),
            new ObservableCollection<AgentChatRunningItem>(), () => true, reloadSink);
        await reload.HistoryLoaded;
        var html = string.Concat(reloadSink.Operations.Select(op => op.Content));
        Assert.True(html.IndexOf("first_tool(…)", StringComparison.Ordinal) <
            html.IndexOf("agent idle", StringComparison.Ordinal));
        Assert.True(html.IndexOf("agent idle", StringComparison.Ordinal) <
            html.IndexOf("second_tool(…)", StringComparison.Ordinal));
        Assert.Contains("chat-sender\">system", html);
        Assert.Contains(liveSink.Operations, op => op.Content.Contains("agent idle", StringComparison.Ordinal)
            && op.Path == "tool-group-0" && op.Location == ChatOutputUpdateLocation.After);
        Assert.Contains(liveSink.Operations, op => op.Content.Contains("second_tool(…)", StringComparison.Ordinal)
            && op.Path == "history-1" && op.Location == ChatOutputUpdateLocation.After);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task ChatOutput_NotificationBeforeParentToolCall_ShowsSystemBeforeCallWithoutFalseReordering()
    {
        var items = new[]
        {
            TextMessage(ChatRole.System, "already idle") with { AssistantRunId = "run" },
            ToolCallMessage("parent_task", "c1") with { AssistantRunId = "run" },
        };
        var sink = new RecordingSink();
        using var model = new ChatOutputHtmlModel(new ObservableCollection<AgentChatHistoryItem>(items),
            new ObservableCollection<AgentChatRunningItem>(), () => true, sink);
        await model.HistoryLoaded;
        var html = string.Concat(sink.Operations.Select(op => op.Content));
        Assert.True(html.IndexOf("already idle", StringComparison.Ordinal) <
            html.IndexOf("parent_task(…)", StringComparison.Ordinal));
        Assert.Contains("chat-sender\">system", html);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task ChatOutput_NotificationBetweenCallAndResult_KeepsResultAfterSystemInLiveAndReload()
    {
        var items = new[]
        {
            ToolCallMessage("parent_task", "c1") with { AssistantRunId = "run" },
            TextMessage(ChatRole.System, "agent idle") with { AssistantRunId = "run" },
            ToolResultMessage("c1") with { AssistantRunId = "run" },
        };
        var liveHistory = new ObservableCollection<AgentChatHistoryItem>();
        var liveSink = new RecordingSink();
        using var live = new ChatOutputHtmlModel(liveHistory, new ObservableCollection<AgentChatRunningItem>(), () => true, liveSink);
        await live.HistoryLoaded;
        foreach (var item in items) liveHistory.Add(item);
        await live.DrainHistoryAsync();
        var reloadSink = new RecordingSink();
        using var reload = new ChatOutputHtmlModel(new ObservableCollection<AgentChatHistoryItem>(items),
            new ObservableCollection<AgentChatRunningItem>(), () => true, reloadSink);
        await reload.HistoryLoaded;
        foreach (var sink in new[] { liveSink, reloadSink })
        {
            var html = string.Concat(sink.Operations.Select(op => op.Content));
            Assert.True(html.IndexOf("parent_task(…)", StringComparison.Ordinal) <
                html.IndexOf("agent idle", StringComparison.Ordinal));
            Assert.True(html.IndexOf("agent idle", StringComparison.Ordinal) <
                html.IndexOf("tool result: c1", StringComparison.Ordinal));
            Assert.Contains("result", html);
        }
        Assert.Contains(liveSink.Operations, op => op.Content.Contains("tool result: c1", StringComparison.Ordinal)
            && op.Path == "history-1" && op.Location == ChatOutputUpdateLocation.After);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task ChatOutput_ConsecutiveSystemNotifications_KeepVisibleRoleHeaders()
    {
        var history = new ObservableCollection<AgentChatHistoryItem>
        {
            TextMessage(ChatRole.System, "first idle"),
            TextMessage(ChatRole.System, "second idle"),
        };
        var sink = new RecordingSink();
        using var model = new ChatOutputHtmlModel(history, new ObservableCollection<AgentChatRunningItem>(), () => true, sink);
        await model.HistoryLoaded;
        var html = string.Concat(sink.Operations.Select(op => op.Content));
        Assert.Equal(2, Regex.Matches(html, "class=\"chat-sender\">system").Count);
        Assert.Equal(2, Regex.Matches(html, "chat-system-message").Count);
    }

    /// <summary>
    /// Drives a representative multi-chunk scenario through the model: 205 history items with a
    /// tool run, live promotion/extension, a removal, a streaming running item, and a completion
    /// transition. Returns every recorded operation.
    /// </summary>
    private static async Task<(RecordingSink Sink, ChatOutputHtmlModel Model)> RunRepresentativeScenarioAsync()
    {
        var history = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 200).Select(i => TextMessage(ChatRole.User, $"text {i}")));
        history.Add(ToolCallMessage("tool_a", "c1"));
        history.Add(ToolResultMessage("c1"));
        history.Add(ToolCallMessage("tool_b", "c2"));
        history.Add(ToolResultMessage("c2"));
        history.Add(TextMessage(ChatRole.Assistant, "history reply"));

        var runningItem = new AgentChatRunningItem();
        var running = new ObservableCollection<AgentChatRunningItem> { runningItem };
        var sink = new RecordingSink();

        var model = new ChatOutputHtmlModel(history, running, () => true, sink);
        await model.HistoryLoaded;

        // Live tool-call promotion and extension.
        history.Add(ToolCallMessage("tool_c", "c3"));
        history.Add(ToolCallMessage("tool_d", "c4"));
        history.Add(ToolResultMessage("c3"));
        history.Add(ToolCallMessage("tool_e", "c5"));

        // Live text after a group, then removal of a grouped member.
        history.Add(TextMessage(ChatRole.Assistant, "after group"));
        history.RemoveAt(206); // remove tool_d from the live group

        // Streaming running item with its own tool call/result.
        runningItem.Items.Add(TextMessage(ChatRole.Assistant, "streaming"));
        runningItem.Items.Add(ToolCallMessage("running_tool", "run-c1"));
        runningItem.Items.Add(ToolResultMessage("run-c1"));
        runningItem.Items.Add(TextMessage(ChatRole.Assistant, "more streaming"));

        // Completion transition: running item is removed and its content lands in history.
        running.RemoveAt(0);
        history.Add(TextMessage(ChatRole.Assistant, "completed turn"));
        await model.DrainHistoryAsync();

        return (sink, model);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task Invariants_NoOperationTargetsRemovedShellIds()
    {
        var (sink, model) = await RunRepresentativeScenarioAsync();
        using var _ = model;

        string[] removedIds = ["load-after", "history-before", "running-items-inside", "subagent-items-inside"];
        foreach (var op in sink.Operations)
        {
            Assert.DoesNotContain(op.Path, removedIds);
            foreach (var removedId in removedIds)
            {
                Assert.DoesNotContain($"id=\"{removedId}\"", op.Content);
            }
        }
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task Invariants_NoOperationReplacesPersistentContainers()
    {
        var (sink, model) = await RunRepresentativeScenarioAsync();
        using var _ = model;

        string[] persistentIds =
        [
            ChatOutputHtmlRenderer.HistoryContainerId,
            ChatOutputHtmlRenderer.RunningContainerId,
            ChatOutputHtmlRenderer.SubAgentPanelSentinelId,
        ];

        foreach (var op in sink.Operations)
        {
            if (persistentIds.Contains(op.Path))
            {
                Assert.NotEqual("remove", op.Kind);
                Assert.NotEqual(ChatOutputUpdateLocation.Replace, op.Location);
            }
        }
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task Invariants_EveryEmittedIdUsesApprovedNamespace()
    {
        var (sink, model) = await RunRepresentativeScenarioAsync();
        using var _ = model;

        // Approved namespaces: positional history/tool-group ids, generation-scoped running ids,
        // and the persistent shell regions.
        var approvedPattern = new Regex(
            "^(history-\\d+|tool-group-\\d+|run-[0-9a-f]{32}-\\d+)(-.*)?$|" +
            $"^({ChatOutputHtmlRenderer.HistoryContainerId}|{ChatOutputHtmlRenderer.RunningContainerId}|{ChatOutputHtmlRenderer.SubAgentPanelSentinelId}|{ChatOutputHtmlRenderer.SubAgentPanelInnerId})$");

        foreach (var op in sink.Operations)
        {
            if (op.Kind is not ("update" or "remove"))
            {
                continue;
            }

            Assert.Matches(approvedPattern, op.Path);

            foreach (Match match in Regex.Matches(op.Content, "id=\"([^\"]+)\""))
            {
                Assert.Matches(approvedPattern, match.Groups[1].Value);
            }
        }
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task Invariants_GroupedMessagesRetainDiffTargetIds()
    {
        var history = new ObservableCollection<AgentChatHistoryItem>
        {
            ToolCallMessage("tool_a", "c1"),
            ToolCallMessage("tool_b", "c2"),
        };
        var sink = new RecordingSink();
        using var model = new ChatOutputHtmlModel(history, new ObservableCollection<AgentChatRunningItem>(), () => true, sink);
        await model.HistoryLoaded;

        // The grouped chunk blob must retain each member's per-content binding element ids so
        // per-content EmitDiff operations continue to resolve after grouping. The per-member
        // message frames are suppressed (issue #1225) — only binding ids are preserved.
        var blob = sink.Operations.Single(op => op.Kind == "update").Content;
        for (var i = 0; i < 2; i++)
        {
            var messageId = ChatOutputHtmlRenderer.MessageId(i);
            Assert.Contains($"id=\"{ChatOutputHtmlRenderer.ContentId(messageId, 0)}\"", blob);
        }

        // A per-content update after grouping targets the nested content id directly.
        history[1] = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent("c2", "tool_b_renamed")],
        };
        await model.DrainHistoryAsync();

        Assert.Contains(sink.Operations, op =>
            op.Kind == "update" &&
            op.Path.StartsWith(ChatOutputHtmlRenderer.MessageId(1), System.StringComparison.Ordinal) &&
            op.Content.Contains("tool_b_renamed"));
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task ChatOutput_GroupedToolCallHistoryItem_RendersCopyAndInspectTargetsOnToolBlocks()
    {
        var history = new ObservableCollection<AgentChatHistoryItem>
        {
            ToolCallMessage("tool_a", "c1"),
            ToolResultMessage("c1"),
        };
        var sink = new RecordingSink();
        using var model = new ChatOutputHtmlModel(history, new ObservableCollection<AgentChatRunningItem>(), () => true, sink);
        await model.HistoryLoaded;

        var blob = string.Concat(sink.Operations.Where(op => op.Kind == "update").Select(op => op.Content));

        var callBlock = ExtractOpeningTag(blob, "chat-tool-call");
        var resultBlock = ExtractOpeningTag(blob, "chat-tool-result");
        Assert.Contains("data-copy-target", callBlock);
        Assert.Contains("data-inspect-target", callBlock);
        Assert.Contains("data-copy-target", resultBlock);
        Assert.Contains("data-inspect-target", resultBlock);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task ChatOutput_GroupedToolBlocks_MatchParityWithGenericMessageBlockGutters()
    {
        var history = new ObservableCollection<AgentChatHistoryItem>
        {
            TextMessage(ChatRole.Assistant, "generic block"),
            ToolCallMessage("tool_a", "c1"),
            ToolResultMessage("c1"),
        };
        var sink = new RecordingSink();
        using var model = new ChatOutputHtmlModel(history, new ObservableCollection<AgentChatRunningItem>(), () => true, sink);
        await model.HistoryLoaded;

        var blob = string.Concat(sink.Operations.Where(op => op.Kind == "update").Select(op => op.Content));

        // The generic text block carries copy + inspect markers; the grouped tool-call/result blocks
        // must carry the same pair (parity).
        var genericBlock = ExtractOpeningTag(blob, "chat-text");
        var callBlock = ExtractOpeningTag(blob, "chat-tool-call");
        var resultBlock = ExtractOpeningTag(blob, "chat-tool-result");

        foreach (var marker in new[] { "data-copy-target", "data-inspect-target" })
        {
            Assert.Contains(marker, genericBlock);
            Assert.Contains(marker, callBlock);
            Assert.Contains(marker, resultBlock);
        }
    }

    private static string ExtractOpeningTag(string html, string cssClass)
    {
        var classIndex = html.IndexOf(cssClass, System.StringComparison.Ordinal);
        Assert.True(classIndex >= 0, $"Expected an element with class '{cssClass}' in output.");
        var start = html.LastIndexOf('<', classIndex);
        var end = html.IndexOf('>', classIndex);
        Assert.True(start >= 0 && end >= 0);
        return html.Substring(start, end - start + 1);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task LiveAndPlan_ToolCallsAcrossNonDisplayedItem_ProduceIdenticalGrouping()
    {
        AgentChatHistoryItem EmptyMessage() => new() { Role = ChatRole.Assistant, Contents = [] };

        // Plan (bulk) path.
        var snapshot = new List<AgentChatHistoryItem>
        {
            ToolCallMessage("tool_a", "c1"),
            EmptyMessage(),
            ToolCallMessage("tool_b", "c2"),
        };
        var planSink = new RecordingSink();
        var plan = ChatOutputHtmlModel.BuildHistoryRenderPlan(snapshot, planSink, () => true);
        var planHtml = ChatOutputHtmlModel.GenerateHistoryChunk(plan, 0, snapshot.Count);

        Assert.Single(Regex.Matches(planHtml, "chat-tool-group\""));
        Assert.Contains("2 calls", planHtml);
        Assert.Contains("tool_a", planHtml);
        Assert.Contains("tool_b", planHtml);

        // Live (incremental) path over the same logical sequence.
        var history = new ObservableCollection<AgentChatHistoryItem> { ToolCallMessage("tool_a", "c1") };
        var liveSink = new RecordingSink();
        using var model = new ChatOutputHtmlModel(history, new ObservableCollection<AgentChatRunningItem>(), () => true, liveSink);
        await model.HistoryLoaded;
        history.Add(EmptyMessage());
        history.Add(ToolCallMessage("tool_b", "c2"));
        await model.DrainHistoryAsync();

        // Replay the live operations into a mini DOM and assert the same grouped shape.
        var root = MiniDom.CreateShellRoot();
        foreach (var op in liveSink.Operations)
        {
            switch (op.Kind)
            {
                case "remove":
                    root.RemoveById(op.Path);
                    break;
                case "update":
                    root.FindById(op.Path)?.Apply(op.Location, MiniDom.ParseFragment(op.Content));
                    break;
                case "move":
                    root.ApplyMove(Assert.IsType<ChatOutputContentMove>(op.Move));
                    break;
            }
        }

        var liveSummaryUpdate = liveSink.Operations.Last(op => op.Kind == "update" && op.Path.Contains("summary"));
        Assert.Contains("2 calls", liveSummaryUpdate.Content);
        Assert.Contains("tool_a", liveSummaryUpdate.Content);
        Assert.Contains("tool_b", liveSummaryUpdate.Content);

        // The empty message produced no standalone element in the live DOM.
        Assert.Null(root.FindById(ChatOutputHtmlRenderer.MessageId(1)));
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task Invariants_NoDuplicateIdsInRepresentativeDom()
    {
        var (sink, model) = await RunRepresentativeScenarioAsync();
        using var _ = model;

        // Replay the recorded operations against a miniature DOM seeded with the persistent shell
        // regions, then assert that every element id in the final DOM is unique and that every
        // operation resolved its target (no silently dropped commands).
        var root = MiniDom.CreateShellRoot();

        foreach (var op in sink.Operations)
        {
            switch (op.Kind)
            {
                case "remove":
                    root.RemoveById(op.Path);
                    break;

                case "update":
                    var target = root.FindById(op.Path);
                    Assert.True(target is not null, $"Operation {op.Location} targeted missing element '{op.Path}'.");
                    target!.Apply(op.Location, MiniDom.ParseFragment(op.Content));
                    break;
                case "move":
                    root.ApplyMove(Assert.IsType<ChatOutputContentMove>(op.Move));
                    break;
            }
        }

        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var id in root.AllIds())
        {
            Assert.True(seen.Add(id), $"Duplicate id '{id}' in the final DOM.");
        }
    }

    /// <summary>
    /// Minimal DOM model for renderer-generated HTML: parses well-formed element markup (the
    /// renderer's output), supports the shell's applyCommand semantics, and enumerates ids.
    /// </summary>
    private sealed class MiniDom
    {
        private static readonly HashSet<string> VoidTags = new(System.StringComparer.OrdinalIgnoreCase)
        {
            "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr",
        };

        private readonly List<MiniDom> children = [];
        private MiniDom? parent;

        public string? Id { get; private init; }

        public static MiniDom CreateShellRoot()
        {
            var root = new MiniDom();
            root.AddChild(new MiniDom { Id = ChatOutputHtmlRenderer.HistoryContainerId });
            root.AddChild(new MiniDom { Id = ChatOutputHtmlRenderer.RunningContainerId });
            var sentinel = new MiniDom { Id = ChatOutputHtmlRenderer.SubAgentPanelSentinelId };
            sentinel.AddChild(new MiniDom { Id = ChatOutputHtmlRenderer.SubAgentPanelInnerId });
            root.AddChild(sentinel);
            return root;
        }

        public static List<MiniDom> ParseFragment(string html)
        {
            var result = new List<MiniDom>();
            var stack = new Stack<MiniDom>();
            foreach (Match tag in Regex.Matches(html, "<(/?)([a-zA-Z][a-zA-Z0-9-]*)((?:[^>\"]|\"[^\"]*\")*?)(/?)>"))
            {
                var isClosing = tag.Groups[1].Value == "/";
                var tagName = tag.Groups[2].Value;
                var attributes = tag.Groups[3].Value;
                var isSelfClosing = tag.Groups[4].Value == "/" || VoidTags.Contains(tagName);

                if (isClosing)
                {
                    if (stack.Count > 0)
                    {
                        stack.Pop();
                    }

                    continue;
                }

                var idMatch = Regex.Match(attributes, "\\bid=\"([^\"]*)\"");
                var element = new MiniDom { Id = idMatch.Success ? idMatch.Groups[1].Value : null };
                if (stack.Count > 0)
                {
                    stack.Peek().AddChild(element);
                }
                else
                {
                    result.Add(element);
                }

                if (!isSelfClosing)
                {
                    stack.Push(element);
                }
            }

            return result;
        }

        public void Apply(ChatOutputUpdateLocation location, List<MiniDom> fragment)
        {
            switch (location)
            {
                case ChatOutputUpdateLocation.Append:
                    foreach (var node in fragment)
                    {
                        this.AddChild(node);
                    }

                    break;

                case ChatOutputUpdateLocation.Prepend:
                    for (var i = 0; i < fragment.Count; i++)
                    {
                        fragment[i].parent = this;
                        this.children.Insert(i, fragment[i]);
                    }

                    break;

                case ChatOutputUpdateLocation.Replace:
                    this.SpliceIntoParent(fragment, offset: 0, removeSelf: true);
                    break;

                case ChatOutputUpdateLocation.After:
                    this.SpliceIntoParent(fragment, offset: 1, removeSelf: false);
                    break;

                case ChatOutputUpdateLocation.Before:
                    this.SpliceIntoParent(fragment, offset: 0, removeSelf: false);
                    break;
            }
        }

        public void ApplyDetailsPatch(ChatOutputToolContentPatch patch)
        {
            Assert.Equal(this.Id, patch.Occurrence);
            Assert.NotEmpty(this.children);
            this.children[0].children.Clear();
            foreach (var child in ParseFragment(patch.SummaryHtml)) this.children[0].AddChild(child);
            if (this.children.Count == 1) this.AddChild(new());
            this.children[1].children.Clear();
            foreach (var child in ParseFragment(patch.BodyHtml)) this.children[1].AddChild(child);
        }

        public void ApplyMove(ChatOutputContentMove move)
        {
            var target = this.FindById(move.Path);
            var destination = this.FindById(move.Destination);
            Assert.NotNull(target);
            Assert.NotNull(destination);
            Assert.Equal(target.Id, move.Occurrence);
            Assert.Equal(destination.Id, move.DestinationOccurrence);
            var before = move.Before is null ? null : this.FindById(move.Before);
            if (move.Before is not null)
            {
                Assert.NotNull(before);
                Assert.Equal(before.Id, move.BeforeOccurrence);
                Assert.Same(destination, before.parent);
            }
            for (var ancestor = destination; ancestor is not null; ancestor = ancestor.parent)
                Assert.NotSame(target, ancestor);
            if (ReferenceEquals(target, before)) return;
            Assert.NotNull(target.parent);
            Assert.True(target.parent.children.Remove(target));
            var index = before is null ? destination.children.Count : destination.children.IndexOf(before);
            Assert.InRange(index, 0, destination.children.Count);
            destination.children.Insert(index, target);
            target.parent = destination;
            Assert.Same(target, this.FindById(move.Path));
        }

        public MiniDom? FindById(string id)
        {
            if (this.Id == id)
            {
                return this;
            }

            foreach (var child in this.children)
            {
                if (child.FindById(id) is { } found)
                {
                    return found;
                }
            }

            return null;
        }

        public void RemoveById(string id)
        {
            var node = this.FindById(id);
            node?.parent?.children.Remove(node);
        }

        public IEnumerable<string> AllIds()
        {
            if (this.Id is not null)
            {
                yield return this.Id;
            }

            foreach (var child in this.children)
            {
                foreach (var id in child.AllIds())
                {
                    yield return id;
                }
            }
        }

        private void AddChild(MiniDom child)
        {
            child.parent = this;
            this.children.Add(child);
        }

        private void SpliceIntoParent(List<MiniDom> fragment, int offset, bool removeSelf)
        {
            var container = this.parent!;
            var index = container.children.IndexOf(this);
            if (removeSelf)
            {
                container.children.RemoveAt(index);
            }
            else
            {
                index += offset;
            }

            for (var i = 0; i < fragment.Count; i++)
            {
                fragment[i].parent = container;
                container.children.Insert(index + i, fragment[i]);
            }
        }
    }

    // ── Issue #1042: structural invariants for expand/collapse toggle ──────────

    [Fact]
    public void ToolGroup_AfterRender_InnerCallAndResultPanesAreOpen()
    {
        var call1 = new FunctionCallContent("c1", "tool_a");
        var call2 = new FunctionCallContent("c2", "tool_b");
        var result1 = new FunctionResultContent("c1", "ok");
        var result2 = new FunctionResultContent("c2", "ok");
        var lookup = new Dictionary<string, FunctionResultContent> { ["c1"] = result1, ["c2"] = result2 };

        var html = ChatOutputHtmlRenderer.RenderToolGroup("c0", new[] { call1, call2 }, lookup);

        // Every chat-tool-call and chat-tool-result must carry "open".
        var callMatches = Regex.Matches(html, "<details class=\"chat-tool-call\"[^>]*>");
        Assert.True(callMatches.Count >= 2);
        Assert.All(callMatches.Cast<Match>(), m => Assert.Contains("open", m.Value));

        var resultMatches = Regex.Matches(html, "<details class=\"chat-tool-result\"[^>]*>");
        Assert.True(resultMatches.Count >= 2);
        Assert.All(resultMatches.Cast<Match>(), m => Assert.Contains("open", m.Value));

        // The outer wrapper should not carry "open".
        var wrapperMatch = Regex.Match(html, "<details class=\"chat-content chat-tool-group-wrapper\"[^>]*>");
        Assert.True(wrapperMatch.Success);
        Assert.DoesNotContain("open", wrapperMatch.Value);
    }

    [Fact]
    public void ToolGroupSummary_ExpandCollapseToggle_IsChildOfGroupSummaryNotToolPane()
    {
        var call1 = new FunctionCallContent("c1", "tool_a");
        var call2 = new FunctionCallContent("c2", "tool_b");
        var result1 = new FunctionResultContent("c1", "ok");
        var lookup = new Dictionary<string, FunctionResultContent> { ["c1"] = result1 };

        // Message-level group
        var groupHtml = ChatOutputHtmlRenderer.RenderToolCallGroup(
            "grp-0", new[] { "tool_a", "tool_b" }, 2, "<div>body</div>");

        // Toggle button must be inside the <summary> of the group, not in any tool pane.
        var summaryMatch = Regex.Match(groupHtml, "<summary[^>]*>.*?</summary>", RegexOptions.Singleline);
        Assert.True(summaryMatch.Success);
        Assert.Contains("data-tool-expand-toggle", summaryMatch.Value);

        // Content-level wrapper
        var wrapperHtml = ChatOutputHtmlRenderer.RenderToolGroup(
            "c0", new[] { call1, call2 }, lookup);

        // The toggle is in the wrapper summary, not inside chat-tool-call / chat-tool-result.
        var callPanes = Regex.Matches(wrapperHtml, "<details class=\"chat-tool-call\"[\\s\\S]*?</details>");
        foreach (Match pane in callPanes)
        {
            Assert.DoesNotContain("data-tool-expand-toggle", pane.Value);
        }

        var resultPanes = Regex.Matches(wrapperHtml, "<details class=\"chat-tool-result\"[\\s\\S]*?</details>");
        foreach (Match pane in resultPanes)
        {
            Assert.DoesNotContain("data-tool-expand-toggle", pane.Value);
        }

        // But the wrapper itself contains the toggle.
        Assert.Contains("data-tool-expand-toggle", wrapperHtml);
    }
}
