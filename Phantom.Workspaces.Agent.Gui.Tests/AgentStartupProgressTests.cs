using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Microsoft.Extensions.AI;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class AgentStartupProgressTests
{
    [AvaloniaTheory]
    [InlineData("running-add", "append")]
    [InlineData("running-add", "remove")]
    [InlineData("running-add", "range")]
    [InlineData("running-add", "reset-edit")]
    [InlineData("running-add", "reset-chain")]
    [InlineData("running-remove", "append")]
    [InlineData("running-remove", "remove")]
    [InlineData("running-remove", "range")]
    [InlineData("running-remove", "reset-edit")]
    [InlineData("running-remove", "reset-chain")]
    [InlineData("history-reset", "append")]
    [InlineData("history-reset", "remove")]
    [InlineData("history-reset", "range")]
    [InlineData("history-reset", "reset-edit")]
    [InlineData("history-reset", "reset-chain")]
    [InlineData("history-count", "append")]
    [InlineData("history-count", "remove")]
    [InlineData("history-count", "range")]
    [InlineData("history-count", "reset-edit")]
    [InlineData("history-count", "reset-chain")]
    public async Task Observe_ReentrantSourceChanges_BaselineAndQueuedDeltasOwnEachOccurrenceOnce(
        string boundary,
        string operation)
    {
        var definition = AgentDefinitionLoader.LoadAgentFromJson(
            """{"kind":"prompt","name":"observer","model":{"id":"echo","provider":"echo","apiType":"Echo"}}""");
        await using var previous = await AgentFactory.CreateAgentChatAsync(new() { AgentDefinition = definition });
        await using var chat = await AgentFactory.CreateAgentChatAsync(new() { AgentDefinition = definition });
        var original = new AgentChatHistoryItem { Role = ChatRole.User };
        var added = new AgentChatHistoryItem { Role = ChatRole.Assistant };
        var replacement = new AgentChatHistoryItem { Role = ChatRole.System };
        chat.History.Add(original);
        chat.History.Add(original);
        var running = chat.CreateRunningItem(new AgentChatHistoryItem { Role = ChatRole.Assistant });
        using var progress = new AgentStartupProgress();
        progress.ReportFailure("retained local failure");
        var failure = Assert.Single(progress.History);
        progress.Observe(previous);
        if (boundary == "running-remove") progress.Report("observer", "owner-decision");
        using var output = new ChatOutputHtmlModel(progress.History, progress.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.HistoryLoaded;
        var reentered = false;
        void ChangeSource()
        {
            if (reentered || !ReferenceEquals(progress.ObservedChat, chat)) return;
            reentered = true;
            switch (operation)
            {
                case "append":
                    chat.History.Add(added);
                    break;
                case "remove":
                    chat.History.RemoveAt(0);
                    chat.History.RemoveAt(0);
                    break;
                case "range":
                    chat.History.AddRange([added, added]);
                    break;
                case "reset-edit":
                    chat.History.ReplaceAll([replacement, original]);
                    chat.History.RemoveAt(1);
                    chat.History.Add(added);
                    break;
                case "reset-chain":
                    chat.History.Clear();
                    chat.History.Add(replacement);
                    chat.History.Clear();
                    chat.History.AddRange([original, original, added]);
                    chat.History.RemoveAt(1);
                    break;
            }
        }
        if (boundary == "history-reset") progress.History.CollectionChanged += (_, _) => ChangeSource();
        else if (boundary == "history-count")
            ((System.ComponentModel.INotifyPropertyChanged)progress.History).PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(progress.History.Count)) ChangeSource();
            };
        else progress.RunningItems.CollectionChanged += (_, _) => ChangeSource();

        progress.Observe(chat);

        Assert.True(reentered);
        Assert.Same(chat, progress.ObservedChat);
        Assert.False(progress.IsRetired);
        Assert.Same(running, Assert.Single(progress.RunningItems));
        AssertHistoryReferences(progress, [failure, .. chat.History]);
        var later = new AgentChatHistoryItem { Role = ChatRole.Tool };
        chat.History.Add(later);
        chat.History.RemoveAt(0);
        previous.History.Add(new());
        AssertHistoryReferences(progress, [failure, .. chat.History]);
        await output.DrainHistoryAsync();
        progress.Dispose();
        AssertHistoryReferences(progress, [failure]);
        Assert.Same(running, Assert.Single(chat.RunningItems));
        chat.History.Add(original);
        Assert.Same(original, chat.History[^1]);
        AssertHistoryReferences(progress, [failure]);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Observe_ReentrantQueuedDiagnostics_UseTheirOrderedMirrorCursor(bool reset)
    {
        var definition = AgentDefinitionLoader.LoadAgentFromJson(
            """{"kind":"prompt","name":"observer","model":{"id":"echo","provider":"echo","apiType":"Echo"}}""");
        await using var chat = await AgentFactory.CreateAgentChatAsync(new() { AgentDefinition = definition });
        var original = new AgentChatHistoryItem { Role = ChatRole.User };
        var added = new AgentChatHistoryItem { Role = ChatRole.Assistant };
        var inserted = new AgentChatHistoryItem { Role = ChatRole.System };
        chat.History.Add(original);
        chat.CreateRunningItem(new AgentChatHistoryItem { Role = ChatRole.Assistant });
        using var progress = new AgentStartupProgress();
        progress.ReportFailure("retained");
        var retained = Assert.Single(progress.History);
        var reentered = false;
        progress.RunningItems.CollectionChanged += (_, _) =>
        {
            if (reentered) return;
            reentered = true;
            if (reset) chat.History.ReplaceAll([original]);
            progress.ReportFailure("first queued");
            chat.History.Add(added);
            progress.ReportFailure("second queued");
            chat.History.Insert(0, inserted);
            chat.History.RemoveAt(1);
        };

        progress.Observe(chat);

        Assert.True(reentered);
        var first = Assert.Single(progress.History, item =>
            item.Contents.OfType<TextContent>().Any(content => content.Text == "first queued"));
        var second = Assert.Single(progress.History, item =>
            item.Contents.OfType<TextContent>().Any(content => content.Text == "second queued"));
        AssertHistoryReferences(progress, [retained, inserted, first, added, second]);
        chat.History.Add(original);
        AssertHistoryReferences(progress, [retained, inserted, first, added, second, original]);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Observe_QueuedResetPublication_RetirementOrSameSourceRebindOwnsLaterDeltas(bool retire)
    {
        var definition = AgentDefinitionLoader.LoadAgentFromJson(
            """{"kind":"prompt","name":"observer","model":{"id":"echo","provider":"echo","apiType":"Echo"}}""");
        await using var chat = await AgentFactory.CreateAgentChatAsync(new() { AgentDefinition = definition });
        var original = new AgentChatHistoryItem { Role = ChatRole.User };
        var added = new AgentChatHistoryItem { Role = ChatRole.Assistant };
        chat.History.Add(original);
        chat.CreateRunningItem(new AgentChatHistoryItem { Role = ChatRole.Assistant });
        using var progress = new AgentStartupProgress();
        var queued = false;
        var reentered = false;
        progress.RunningItems.CollectionChanged += (_, _) =>
        {
            if (queued) return;
            queued = true;
            chat.History.ReplaceAll([original]);
            chat.History.Add(added);
        };
        progress.History.CollectionChanged += (_, change) =>
        {
            if (!queued || reentered || change.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Reset) return;
            reentered = true;
            if (retire) progress.Dispose();
            else progress.Observe(chat);
        };

        progress.Observe(chat);

        Assert.True(queued);
        Assert.True(reentered);
        Assert.Equal(retire, progress.IsRetired);
        Assert.Same(retire ? null : chat, progress.ObservedChat);
        AssertHistoryReferences(progress, retire ? [] : [original, added]);
        chat.History.RemoveAt(0);
        AssertHistoryReferences(progress, retire ? [] : [added]);
    }

    private static void AssertHistoryReferences(
        AgentStartupProgress progress,
        AgentChatHistoryItem[] expected)
    {
        Assert.Equal(expected.Length, progress.History.Count);
        for (var index = 0; index < expected.Length; index++)
            Assert.Same(expected[index], progress.History[index]);
    }

    [AvaloniaTheory]
    [InlineData("history", false)]
    [InlineData("history", true)]
    [InlineData("running-add", false)]
    [InlineData("running-add", true)]
    [InlineData("running-remove", false)]
    [InlineData("running-remove", true)]
    public async Task Observe_ReentrantMirrorPublication_DoesNotResumeSupersededMutation(string boundary, bool retire)
    {
        var definition = AgentDefinitionLoader.LoadAgentFromJson(
            """{"kind":"prompt","name":"observer","model":{"id":"echo","provider":"echo","apiType":"Echo"}}""");
        await using var a = await AgentFactory.CreateAgentChatAsync(new() { AgentDefinition = definition });
        await using var b = await AgentFactory.CreateAgentChatAsync(new() { AgentDefinition = definition });
        a.History.Add(new() { Role = ChatRole.User });
        b.History.Add(new() { Role = ChatRole.System });
        var aRun = a.CreateRunningItem(new AgentChatHistoryItem { Role = ChatRole.Assistant });
        var bRun = b.CreateRunningItem(new AgentChatHistoryItem { Role = ChatRole.Assistant });
        using var progress = new AgentStartupProgress();
        progress.Observe(a);
        // A real output consumer makes nested ObservableCollection notifications unsafe unless
        // observation changes are serialized after the current publication.
        using var output = new ChatOutputHtmlModel(progress.History, progress.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.HistoryLoaded;
        var reentered = false;
        void ChangeObservation()
        {
            if (reentered) return;
            reentered = true;
            if (retire) progress.Dispose();
            else progress.Observe(b);
        }
        if (boundary == "history") progress.History.CollectionChanged += (_, _) => ChangeObservation();
        else progress.RunningItems.CollectionChanged += (_, _) => ChangeObservation();
        if (boundary == "history") a.History.Add(new() { Role = ChatRole.Assistant });
        else if (boundary == "running-remove") a.CompleteRunningItem(aRun, false);
        else a.CreateRunningItem(new AgentChatHistoryItem { Role = ChatRole.Assistant });
        Assert.True(reentered);
        Assert.Same(retire ? null : b, progress.ObservedChat);
        Assert.Equal(retire, progress.IsRetired);
        Assert.Equal(retire ? [] : b.History.ToArray(), progress.History.ToArray());
        Assert.Equal(retire ? [] : new[] { bRun }, progress.RunningItems.ToArray());
        await output.DrainHistoryAsync();
        a.History.Add(new());
        Assert.Equal(retire ? 0 : b.History.Count, progress.History.Count);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Observe_ReentrantReset_RetirementOrLatestObservationWins(bool retire)
    {
        var definition = AgentDefinitionLoader.LoadAgentFromJson(
            """{"kind":"prompt","name":"observer","model":{"id":"echo","provider":"echo","apiType":"Echo"}}""");
        await using var a = await AgentFactory.CreateAgentChatAsync(new() { AgentDefinition = definition });
        await using var b = await AgentFactory.CreateAgentChatAsync(new() { AgentDefinition = definition });
        await using var c = await AgentFactory.CreateAgentChatAsync(new() { AgentDefinition = definition });
        a.History.Add(new() { Role = ChatRole.User });
        b.History.Add(new() { Role = ChatRole.Assistant });
        c.History.Add(new() { Role = ChatRole.System });
        using var progress = new AgentStartupProgress();
        progress.Observe(a);
        var reentered = false;
        progress.History.CollectionChanged += (_, change) =>
        {
            if (reentered || change.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Reset) return;
            reentered = true;
            if (retire) progress.Dispose();
            else progress.Observe(c);
        };
        progress.Observe(b);
        Assert.Equal(retire, progress.IsRetired);
        Assert.Same(retire ? null : c, progress.ObservedChat);
        var count = progress.History.Count;
        a.History.Add(new());
        b.History.Add(new());
        Assert.Equal(count, progress.History.Count);
        c.History.Add(new());
        Assert.Equal(retire ? 0 : count + 1, progress.History.Count);
        progress.Dispose();
        Assert.Null(progress.ObservedChat);
        Assert.Empty(progress.RunningItems);
    }

    [AvaloniaFact]
    public async Task Observe_RestoreAppendsAndRetirement_UsesOnlyChangedItemsAndOneReset()
    {
        await using var chat = await AgentFactory.CreateAgentChatAsync(new CreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {"kind":"prompt","name":"startup","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}
                """),
        });
        using var progress = new AgentStartupProgress();
        progress.Observe(chat);
        for (var index = 0; index < 4000; index++)
            chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"message-{index}")] });
        Assert.Equal(4000, progress.History.Count);
        Assert.Equal(4000, progress.HistoryItemVisits);
        for (var index = 0; index < chat.History.Count; index++)
            Assert.Same(chat.History[index], progress.History[index]);
        var resets = 0;
        var removals = 0;
        var retiredBeforeReset = false;
        progress.Retired += (_, _) => retiredBeforeReset = progress.History.Count == 4000;
        progress.History.CollectionChanged += (_, change) =>
        {
            if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
            if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Remove) removals++;
        };
        progress.Dispose();
        progress.Dispose();
        Assert.True(retiredBeforeReset);
        Assert.Equal(1, resets);
        Assert.Equal(0, removals);
        Assert.Equal(4000, chat.History.Count);
        Assert.Null(progress.ObservedChat);
    }

    [AvaloniaFact]
    public async Task Observe_RebindingAndSourceEdits_PreservesOccurrencesAndLocalFailures()
    {
        await using var first = await AgentFactory.CreateAgentChatAsync(new CreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {"kind":"prompt","name":"first","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}
                """),
        });
        await using var second = await AgentFactory.CreateAgentChatAsync(new CreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {"kind":"prompt","name":"second","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}
                """),
        });
        var item = new AgentChatHistoryItem { Role = ChatRole.User };
        first.History.Add(item);
        first.History.Add(item);
        using var progress = new AgentStartupProgress();
        progress.ReportFailure("local failure");
        var failure = Assert.Single(progress.History);
        progress.Observe(first);
        Assert.Equal(3, progress.History.Count);
        first.History.Insert(1, item with { Role = ChatRole.Assistant });
        first.History.RemoveAt(0);
        Assert.Same(first.History[0], progress.History[1]);
        Assert.Same(first.History[1], progress.History[2]);
        progress.ReportFailure("later local failure");
        var laterFailure = progress.History[^1];
        first.History.Add(item);
        Assert.Same(laterFailure, progress.History[^2]);
        Assert.Same(item, progress.History[^1]);
        second.History.Add(item);
        progress.Observe(second);
        Assert.Same(failure, progress.History[0]);
        Assert.Same(laterFailure, progress.History[1]);
        Assert.Same(item, progress.History[2]);
        first.History.Add(item);
        Assert.Equal(3, progress.History.Count);
        second.History.Clear();
        Assert.Equal(2, progress.History.Count);
        Assert.Same(failure, progress.History[0]);
        Assert.Same(laterFailure, progress.History[1]);
    }

    [AvaloniaFact]
    public async Task Observe_EmptyConstructingChat_RetainsLifecycleUntilRealDiagnosticsAndForwardsLaterStages()
    {
        await using var chat = await AgentFactory.CreateAgentChatAsync(new CreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {"kind":"prompt","name":"startup","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}
                """),
        });
        using var progress = new AgentStartupProgress();
        progress.Report("Research", "service-initialization");
        progress.Observe(chat);
        Assert.Contains("Preparing session", Assert.Single(Assert.Single(progress.RunningItems).Items).Contents.OfType<TextContent>().Single().Text);
        progress.Report("Research", "remote-flight-chat-acquisition");
        Assert.Contains("Loading session and history", Assert.Single(Assert.Single(progress.RunningItems).Items).Contents.OfType<TextContent>().Single().Text);
        var diagnostic = chat.CreateRunningItem(new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.DiagnosticChatRole,
            Contents = [new TextContent("Loading tools from Example MCP")],
        });
        Assert.Same(diagnostic, Assert.Single(progress.RunningItems));
        progress.Report("Research", "ready-publication");
        Assert.Same(diagnostic, Assert.Single(progress.RunningItems));
        chat.CompleteRunningItem(diagnostic, false);
        Assert.Contains("Opening chat", Assert.Single(Assert.Single(progress.RunningItems).Items).Contents.OfType<TextContent>().Single().Text);
    }

    [AvaloniaFact]
    public async Task Observe_ConstructingChat_ForwardsLiveDiagnosticsWithoutOwningRuntime()
    {
        await using var chat = await AgentFactory.CreateAgentChatAsync(new CreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {"kind":"prompt","name":"startup","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}
                """),
        });
        using var progress = new AgentStartupProgress();
        progress.Observe(chat);
        var item = chat.CreateRunningItem(new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.DiagnosticChatRole,
            Contents = [new TextContent("Waiting for your authorization: GitHub")],
        });
        Assert.Contains(item, progress.RunningItems);
        progress.Report("session", "ready-publication");
        Assert.Contains(item, progress.RunningItems);
        chat.CompleteRunningItem(item, false);
        Assert.DoesNotContain(item, progress.RunningItems);
        var failed = new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.DiagnosticChatRole,
            Contents = [new TextContent("Example MCP tool loading failed")],
        };
        chat.CompleteRunningItem(chat.CreateRunningItem(failed));
        Assert.Contains(failed, progress.History);
        progress.Dispose();
        chat.CreateRunningItem(new AgentChatHistoryItem { Role = ChatRole.Assistant });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User });
        Assert.Empty(progress.RunningItems);
        Assert.Empty(progress.History);
    }

    [AvaloniaFact]
    public async Task IsChatRunning_StartupDiagnostics_DoNotImpersonateTurns()
    {
        await using var chat = await AgentFactory.CreateAgentChatAsync(new CreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {"kind":"prompt","name":"startup","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}
                """),
        });
        using var logger = new ObservableLoggerFactory();
        await using var view = new AgentViewModel(chat, "startup", "", logger, TaskScheduler.Default);
        var startup = chat.CreateRunningItem(new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.DiagnosticChatRole,
            Contents = [new TextContent("Waiting for your authorization: GitHub")],
        });
        Assert.False(view.IsChatRunning);
        chat.CompleteRunningItem(startup, false);
        Assert.False(view.IsChatRunning);
        var turn = chat.CreateRunningItem(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("working")] });
        Assert.True(view.IsChatRunning);
        chat.CompleteRunningItem(turn, false);
        Assert.False(view.IsChatRunning);
    }

    [Theory]
    [InlineData("service-initialization", "Preparing session")]
    [InlineData("owner-decision", "Waiting for your owner selection")]
    [InlineData("transport-choice", "Connecting to owner")]
    [InlineData("remote-flight-chat-acquisition", "Loading session and history")]
    [InlineData("ready-publication", "Opening chat")]
    [InlineData("toolset", "Loading toolset")]
    public void Report_NamedStartupStep_UsesTransientEncodedDiagnostic(string stage, string expected)
    {
        var progress = new AgentStartupProgress();
        progress.Report("<session>", stage);
        var item = Assert.Single(Assert.Single(progress.RunningItems).Items);
        var html = ChatOutputHtmlRenderer.RenderContent("startup", item.Contents[0], false, true)!;
        Assert.Contains(expected, html);
        Assert.Contains("&lt;session&gt;", html);
        Assert.Empty(progress.History);
        progress.Report("next", "ready-publication");
        Assert.Single(progress.RunningItems);
    }
}
