using System.Collections.ObjectModel;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using System.Runtime.CompilerServices;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class OrderedChatOutputProjectionTests
{
    [AvaloniaFact(Timeout = 30000)]
    public async Task CanonicalMetadataOnlyMove_RetainsOnePendingRecordUntilOwnerRetires()
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), history);
        await source.InitializeAsync("metadata-move", CancellationToken.None);
        source.BeginRuntimePublication();
        history.AddRange([Message("first"), Message("second")]);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel([Message("worker gate")], [], () => true, new Sink(),
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        Task? attaching = null;
        try
        {
            await captured.Task;
            attaching = model.AttachDisplayHistoryAsync(source);
            var before = model.PendingRecords;
            history.Move(0, 1);
            Assert.Equal(before + 1, model.PendingRecords);
        }
        finally
        {
            model.Dispose();
            release.Set();
        }
        await attaching!;
        await model.HistoryProjectionSettled;
        Assert.Equal(0, model.PendingRecords);
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task OwnedPressure_SupersedingOversizedLeafReleasesExistingCapacityWaiterBeforeWorker()
    {
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents =
            [new FunctionCallContent("call", "read"), new FunctionResultContent("call", "original")] });
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel([Message("baseline")], runs, () => true, new Sink(),
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        try
        {
            await captured.Task;
            Replace(0, new string('x', 710000));
            Assert.True(model.PendingBytes >= ChatOutputHtmlModel.PendingByteLimit);
            var capacity = model.WaitForProjectionCapacityAsync();
            Assert.False(capacity.IsCompleted);
            Replace(1, "corrected terminal");
            Assert.InRange(model.PendingBytes, 1, 32768);
            await capacity.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, model.PendingRecords);
        }
        finally { release.Set(); }
        await model.HistoryLoaded;
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(model.RunningModels).Source!.Items[0].Contents[1]);
        Assert.Equal("corrected terminal", result.Result);
        Assert.Equal(1, model.AppliedRunningDeltaContents);
        void Replace(long revision, string value) => manager.ApplyDeltas(run, new(revision, revision + 1,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                [new(new(2), RunningContentChangeKind.Replace, 1, new FunctionResultContent("call", value))],
                IsContentDelta: true)]));
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedPressure_DistinctLeavesFaultAtCapacityAndPreserveOriginalError(bool batched)
    {
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var count = ChatOutputHtmlModel.PendingRecordLimit + 2;
        var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant,
            Contents = Enumerable.Range(0, count).Select(index => (AIContent)new TextContent($"baseline-{index}")).ToArray() });
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel([Message("baseline")], runs, () => true, new Sink(),
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        InvalidOperationException error;
        try
        {
            await captured.Task;
            error = Assert.Throws<InvalidOperationException>(() =>
            {
                using (batched ? AgentChatProjectionBatch.Begin() : null)
                    for (var index = 0; index < count; index++)
                        manager.ApplyDeltas(run, new(index, index + 1,
                            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                                [new(new(index + 1), RunningContentChangeKind.Replace, index, new TextContent($"changed-{index}"))],
                                IsContentDelta: true)]));
            });
            Assert.Contains("Await WaitForProjectionCapacityAsync between batches.", error.Message);
            Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(model.WaitForProjectionCapacityAsync));
            Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(model.DrainHistoryAsync));
        }
        finally { release.Set(); }
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => model.HistoryLoaded));
        await model.HistoryProjectionSettled;
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task OwnedPressure_OversizedTerminalMetadataAndRetirementStayInOneAcceptedOwnerTransaction()
    {
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents =
            [new FunctionCallContent("call", "read"), new FunctionResultContent("call", "original")] });
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel([Message("baseline")], runs, () => true, sink,
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        var terminal = "terminal-begin;" + new string('x', 710000) + ";terminal-end";
        try
        {
            await captured.Task;
            using (AgentChatProjectionBatch.Begin())
            {
                manager.ApplyDeltas(run, new(0, 1,
                    [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                        [new(new(2), RunningContentChangeKind.Replace, 1, new FunctionResultContent("call", terminal))],
                        IsContentDelta: true)]));
                manager.ApplyDeltas(run, new(1, 2,
                    [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null, [], IsContentDelta: true)]));
                runs.Remove(run);
            }
            Assert.True(model.PendingBytes >= ChatOutputHtmlModel.PendingByteLimit);
        }
        finally { release.Set(); }
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        Assert.Empty(model.RunningModels);
        Assert.Equal(1, model.AppliedRunningDeltaContents);
        var patch = Assert.Single(sink.Patches);
        Assert.Contains(terminal, patch.BodyHtml);
        Assert.True(sink.Events.IndexOf("patch:" + patch.Path) < sink.Events.IndexOf("remove:" + sink.Removed[^1]));
        Assert.True(model.WaitForProjectionCapacityAsync().IsCompletedSuccessfully);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedInput_LatestResultSurvivesMetadataFenceAndNullMetadataCorrections(bool batched)
    {
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents =
            [new FunctionCallContent("call", "read"), new FunctionResultContent("call", "original result")] });
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel([Message("baseline")], runs, () => true, new Sink(),
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        var timestamp = DateTimeOffset.FromUnixTimeSeconds(1809);
        long revision = 0;
        try
        {
            await captured.Task;
            using (batched ? AgentChatProjectionBatch.Begin() : null)
            {
                ReplaceResults("terminal");
                manager.ApplyDeltas(run, new(revision, ++revision,
                    [new(new(1), RunningMessageChangeKind.Replace, 0, -1,
                        new AgentChatHistoryItem { Role = ChatRole.Assistant, Timestamp = timestamp }, [],
                        IsContentDelta: true)]));
                ReplaceResults("corrected terminal");
            }
            Assert.InRange(model.PendingRecords, 1, 5);
        }
        finally { release.Set(); }
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var copy = Assert.Single(model.RunningModels).Source!;
        Assert.Equal(257, copy.OwnedItems.Revision);
        Assert.Equal(timestamp, copy.Items[0].Timestamp);
        var result = Assert.IsType<FunctionResultContent>(copy.Items[0].Contents[1]);
        Assert.Equal("corrected terminal-127", Assert.IsType<Dictionary<string, object?>>(result.Result)["payload"]);
        Assert.Equal(256, model.CapturedRunningDeltaContents);
        Assert.Equal(2, model.AppliedRunningDeltaContents);

        void ReplaceResults(string prefix)
        {
            for (var index = 0; index < 128; index++)
            {
                var payload = new Dictionary<string, object?> { ["payload"] = $"{prefix}-{index}" };
                manager.ApplyDeltas(run, new(revision, ++revision,
                    [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                        [new(new(2), RunningContentChangeKind.Replace, 1, new FunctionResultContent("call", payload))],
                        IsContentDelta: true)]));
                payload["payload"] = "mutated after capture";
            }
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OwnedInput_RepeatedDirtyOccurrencesCoalesceBeforeAdmissionAcrossOrderedFences(bool batched, bool separateMessages)
    {
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant };
        var first = new FunctionCallContent("first", "read");
        var second = new FunctionCallContent("second", "read");
        var run = manager.Create(Metadata() with { Contents = separateMessages ? [first] : [first, second] });
        if (separateMessages) run.Items.Add(Metadata() with { Contents = [second] });
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel([Message("baseline")], runs, () => true, new Sink(),
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        long revision = 0;
        try
        {
            await captured.Task;
            using (batched ? AgentChatProjectionBatch.Begin() : null)
            {
                ReplaceLeaves("before");
                manager.ApplyDeltas(run, new(revision, ++revision,
                    [new(new(separateMessages ? 3 : 2), RunningMessageChangeKind.Append, separateMessages ? 2 : 1, -1, Metadata(),
                        [new(new(1), RunningContentChangeKind.Append, 0, new TextContent("ordered fence;"))],
                        IsContentDelta: true)]));
                ReplaceLeaves("after");
            }
            Assert.InRange(model.PendingRecords, 1, separateMessages ? 10 : 8);
            Assert.InRange(model.PendingBytes, 1, 32768);
        }
        finally { release.Set(); }
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var copy = Assert.Single(model.RunningModels).Source!;
        Assert.Equal(revision, copy.OwnedItems.Revision);
        Assert.Equal(20001, revision);
        Assert.Equal(20001, model.CapturedRunningDeltaContents);
        Assert.Equal(5, model.AppliedRunningDeltaContents);
        Assert.Equal("ordered fence;", Assert.IsType<TextContent>(Assert.Single(copy.Items[separateMessages ? 2 : 1].Contents)).Text);
        Assert.Equal("after-9998", Assert.IsType<FunctionCallContent>(copy.Items[0].Contents[0]).Arguments!["payload"]);
        Assert.Equal("after-9999", Assert.IsType<FunctionCallContent>(copy.Items[separateMessages ? 1 : 0]
            .Contents[separateMessages ? 0 : 1]).Arguments!["payload"]);
        Assert.Equal(separateMessages ? [new ContentOccurrence(1)] : new[] { new ContentOccurrence(1), new ContentOccurrence(2) },
            copy.OwnedItems.CaptureTokens(0, 1)[0].Contents);
        if (separateMessages)
            Assert.Equal(new[] { new ContentOccurrence(1) }, copy.OwnedItems.CaptureTokens(1, 1)[0].Contents);

        void ReplaceLeaves(string prefix)
        {
            for (var index = 0; index < 10000; index++)
            {
                var leaf = index % 2;
                var arguments = new Dictionary<string, object?> { ["payload"] = $"{prefix}-{index}" };
                manager.ApplyDeltas(run, new(revision, ++revision,
                    [new(new(separateMessages ? leaf + 1 : 1), RunningMessageChangeKind.Replace, separateMessages ? leaf : 0, -1, Metadata(),
                        [new(new(separateMessages ? 1 : leaf + 1), RunningContentChangeKind.Replace, separateMessages ? 0 : leaf,
                            new FunctionCallContent(leaf == 0 ? "first" : "second", "read", arguments))],
                        IsContentDelta: true)]));
                arguments["payload"] = "mutated after capture";
            }
        }
    }

    [AvaloniaFact]
    public async Task OwnedRunningSnapshotCompatibility_CapturesFullExplicitInputAndKeepsFollowingDeltaRevision()
    {
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant });
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var arguments = new Dictionary<string, object?> { ["argument"] = "explicit snapshot" };
        manager.ApplyDeltas(run, new(0, 1,
        [
            new(new(1), RunningMessageChangeKind.Replace, 0, -1,
                new AgentChatHistoryItem
                {
                    Role = ChatRole.Assistant, Contents = [new FunctionCallContent("call", "tool", arguments)],
                }, []),
        ]));
        arguments["argument"] = "changed after snapshot capture";
        await model.DrainHistoryAsync();
        var copy = Assert.Single(model.RunningModels).Source!;
        Assert.Equal("explicit snapshot",
            Assert.IsType<FunctionCallContent>(Assert.Single(copy.Items[0].Contents)).Arguments!["argument"]);
        manager.ApplyDeltas(run, new(1, 2,
        [
            new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                [new(new(1), RunningContentChangeKind.Replace, 0,
                    new FunctionCallContent("call", "tool", new Dictionary<string, object?> { ["argument"] = "following delta" }))],
                IsContentDelta: true),
        ]));
        await model.DrainHistoryAsync();
        Assert.Equal(2, copy.OwnedItems.Revision);
        Assert.Equal(new ContentOccurrence(1), Assert.Single(Assert.Single(copy.OwnedItems.CaptureTokens()).Contents));
        Assert.Equal("following delta",
            Assert.IsType<FunctionCallContent>(Assert.Single(copy.Items[0].Contents)).Arguments!["argument"]);
        Assert.DoesNotContain(sink.Html, html => html.Contains("changed after snapshot capture", StringComparison.Ordinal));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedAndLegacyRunningChanges_InOneOwnerBatch_PreserveNotificationOrder(bool legacyFirst)
    {
        var manager = new AgentRunningItems(new());
        var run = manager.Create();
        run.AssistantRunId = "mixed-batch";
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = "mixed-batch" };
        var runs = new ObservableCollection<AgentChatRunningItem> { run };
        using var model = new ChatOutputHtmlModel([], runs, () => true, new Sink());
        await model.HistoryLoaded;
        using (AgentChatProjectionBatch.Begin())
        {
            if (legacyFirst) run.Items.Add(Metadata());
            manager.ApplyDeltas(run, new(0, 1,
            [
                new(new(1), legacyFirst ? RunningMessageChangeKind.Replace : RunningMessageChangeKind.Append,
                    0, -1, Metadata(),
                    [new(new(1), RunningContentChangeKind.Append, 0, new FunctionCallContent("first", "first-tool"))],
                    IsContentDelta: true),
            ]));
            if (!legacyFirst)
                run.Items[0] = Metadata() with
                {
                    Contents = [new FunctionCallContent("first", "first-tool",
                        new Dictionary<string, object?> { ["argument"] = "changed after owned delta" })],
                };
            run.Items.Add(Metadata() with { Contents = [new FunctionCallContent("second", "second-tool")] });
        }
        await model.DrainHistoryAsync();
        var running = Assert.Single(model.RunningModels);
        Assert.Equal(2, running.MessageSlots.Count);
        var group = Assert.IsType<ToolCallGroupHtmlModel>(running.MessageSlots[0].Group);
        Assert.Same(group, running.MessageSlots[1].Group);
        Assert.Equal(2, group.CallCount);
        Assert.Equal(new[] { "first-tool", "second-tool" }, group.DistinctToolNames);
        Assert.Equal(1, running.Source!.OwnedItems.Revision);
        Assert.Equal(new[] { new MessageOccurrence(1), new MessageOccurrence(2) },
            running.Source.OwnedItems.CaptureTokens().Select(tokens => tokens.Message));
        if (!legacyFirst)
            Assert.Equal("changed after owned delta",
                Assert.IsType<FunctionCallContent>(Assert.Single(running.MessageSlots[0].Model.Source.Contents)).Arguments!["argument"]);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(64)]
    [InlineData(128)]
    public async Task OwnedRunningDeltas_CaptureOnlyDeclaredLeavesAndRetainRevisionAndTokens(int count)
    {
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant });
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        for (var index = 0; index < count; index++)
        {
            var arguments = new Dictionary<string, object?> { ["argument"] = $"accepted-{index}" };
            manager.ApplyDeltas(run, new(index, index + 1,
            [
                new(new(1), RunningMessageChangeKind.Replace, 0, -1,
                    new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = new ForbiddenRunningContents() },
                    [new(new(index + 1), RunningContentChangeKind.Append, index,
                        new FunctionCallContent($"call-{index}", "tool", arguments))]),
            ]));
            arguments["argument"] = "mutated after admission";
            await model.DrainHistoryAsync();
        }
        var copy = Assert.Single(model.RunningModels).Source!;
        Assert.Equal(count, copy.OwnedItems.Revision);
        Assert.Equal(count, model.CapturedRunningDeltaContents);
        var tokens = Assert.Single(copy.OwnedItems.CaptureTokens());
        Assert.Equal(new MessageOccurrence(1), tokens.Message);
        Assert.Equal(Enumerable.Range(1, count).Select(value => new ContentOccurrence(value)), tokens.Contents);
        var calls = Assert.Single(copy.Items).Contents.Cast<FunctionCallContent>().ToArray();
        Assert.Equal(count, calls.Length);
        var move = Assert.Single(sink.Moves);
        Assert.Equal(move.Path, move.Occurrence);
        Assert.Equal(move.Destination, move.DestinationOccurrence);
        Assert.EndsWith("-tool-token-1", move.Path);
        Assert.EndsWith("-aggregate-body", move.Destination);
        for (var index = 0; index < count; index++)
            Assert.Equal($"accepted-{index}", calls[index].Arguments!["argument"]);
        Assert.All(sink.PreparationOnUi, onUi => Assert.False(onUi));
        Assert.All(sink.ApplicationOnUi, Assert.True);
    }

    private sealed class ForbiddenRunningContents : IReadOnlyList<AIContent>
    {
        public int Count => throw new InvalidOperationException("The whole source message was captured.");
        public AIContent this[int index] => throw new InvalidOperationException();
        public IEnumerator<AIContent> GetEnumerator() => throw new InvalidOperationException();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this.GetEnumerator();
    }

    private sealed class CapacityHistory : ObservableCollection<AgentChatHistoryItem>, IAgentChatHistoryProjectionSource
    {
        private readonly AgentChatHistoryProjectionCapacity capacity = new();
        public IDisposable RegisterProjectionCapacity(Func<Task> observer) => this.capacity.RegisterProjectionCapacity(observer);
        public Task WaitForProjectionCapacityAsync() => this.capacity.WaitForProjectionCapacityAsync();
    }

    private sealed class Sink : IChatOutputHtmlSink
    {
        internal readonly List<bool> PreparationOnUi = [];
        internal readonly List<bool> ApplicationOnUi = [];
        internal readonly List<string> Html = [];
        internal readonly List<string> Removed = [];
        internal readonly List<ChatOutputToolContentPatch> Patches = [];
        internal readonly List<ChatOutputContentMove> Moves = [];
        internal readonly List<string> Events = [];
        public void MoveContent(ChatOutputContentMove move)
        {
            this.ApplicationOnUi.Add(Dispatcher.UIThread.CheckAccess());
            this.Moves.Add(move);
        }
        public Action PrepareMoveContent(ChatOutputContentMove move)
        {
            this.PreparationOnUi.Add(Dispatcher.UIThread.CheckAccess());
            return () => this.MoveContent(move);
        }
        public void PatchToolContent(ChatOutputToolContentPatch patch)
        {
            this.Events.Add("patch:" + patch.Path);
            this.ApplicationOnUi.Add(Dispatcher.UIThread.CheckAccess());
            this.Patches.Add(patch);
        }
        public Action PreparePatchToolContent(ChatOutputToolContentPatch patch)
        {
            this.PreparationOnUi.Add(Dispatcher.UIThread.CheckAccess());
            return () => this.PatchToolContent(patch);
        }
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            this.ApplicationOnUi.Add(Dispatcher.UIThread.CheckAccess());
            this.Html.Add(content);
        }
        public Action PrepareUpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            this.PreparationOnUi.Add(Dispatcher.UIThread.CheckAccess());
            return () => this.UpdateContent(path, location, content);
        }
        public void RemoveContent(string path)
        {
            this.Events.Add("remove:" + path);
            this.ApplicationOnUi.Add(Dispatcher.UIThread.CheckAccess());
            this.Removed.Add(path);
        }
        public Action PrepareRemoveContent(string path)
        {
            this.PreparationOnUi.Add(Dispatcher.UIThread.CheckAccess());
            return () => this.RemoveContent(path);
        }
        public void ScrollToBottom() { }
    }

    private static AgentChatHistoryItem Message(string text)
        => new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] };

    [AvaloniaFact(Timeout = 15000)]
    public async Task SmallHistory_ResetThenAddBeforeBaselineCommit_AppliesEachOccurrenceExactlyOnce()
    {
        var source = new ObservableCollection<AgentChatHistoryItem> { Message("old") };
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel(source, [], () => true, new Sink(),
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        try
        {
            await captured.Task;
            source.Clear();
            source.Add(Message("survivor"));
        }
        finally { release.Set(); }
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var slot = Assert.Single(model.HistorySlots);
        Assert.Equal("survivor", Assert.IsType<TextContent>(Assert.Single(slot.Model.Source.Contents)).Text);
    }

    [AvaloniaTheory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SmallHistoryAndRunning_DeltasPrepareOffOwnerAndApplyOnUi(bool running)
    {
        var history = new ObservableCollection<AgentChatHistoryItem>();
        var item = new AgentChatRunningItem();
        var runs = new ObservableCollection<AgentChatRunningItem>();
        if (running) runs.Add(item);
        var source = running ? item.Items : history;
        source.Add(Message("initial"));
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel(history, runs, () => true, sink);
        await model.HistoryLoaded;
        sink.PreparationOnUi.Clear();
        sink.ApplicationOnUi.Clear();
        source.Add(Message("appended"));
        source[0] = Message("replaced");
        await model.DrainHistoryAsync();
        Assert.NotEmpty(sink.PreparationOnUi);
        Assert.All(sink.PreparationOnUi, onUi => Assert.False(onUi));
        Assert.NotEmpty(sink.ApplicationOnUi);
        Assert.All(sink.ApplicationOnUi, Assert.True);
        Assert.Contains(sink.Html, html => html.Contains("appended", StringComparison.Ordinal));
        Assert.Contains(sink.Html, html => html.Contains("replaced", StringComparison.Ordinal));
    }

    [AvaloniaTheory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PresentationReplacementBurst_IsBoundedWithoutDroppingStructuralFences(bool running)
    {
        var source = new ObservableCollection<AgentChatHistoryItem> { Message("initial") };
        var run = new AgentChatRunningItem();
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel(source,
            running ? new ObservableCollection<AgentChatRunningItem> { run } : [],
            () => true, new Sink(),
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        try
        {
            await captured.Task;
            var input = running ? run.Items : source;
            if (running) input.Add(Message("running"));
            for (var index = 0; index < 10000; index++) input[0] = Message($"first-{index}");
            input.Add(Message("structural-fence"));
            for (var index = 0; index < 10000; index++) input[0] = Message($"final-{index}");
            Assert.InRange(model.PendingRecords, 1, 6);
            Assert.InRange(model.PendingBytes, 1, ChatOutputHtmlModel.PendingByteLimit);
        }
        finally { release.Set(); }
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        IReadOnlyList<AgentChatHistoryItem> messages = running
            ? Assert.Single(model.RunningModels).Source!.Items
            : model.HistorySlots.Select(slot => slot.Model.Source).ToArray();
        Assert.Equal(2, messages.Count);
        Assert.Equal("final-9999", Assert.IsType<TextContent>(Assert.Single(messages[0].Contents)).Text);
        Assert.Equal("structural-fence", Assert.IsType<TextContent>(Assert.Single(messages[1].Contents)).Text);
    }

    [AvaloniaFact(Timeout = 15000)]
    public async Task CapturedToolArguments_AreOwnedBeforeWorkerReadsThem()
    {
        var source = new ObservableCollection<AgentChatHistoryItem> { Message("initial") };
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel(source, [], () => true, sink,
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        try
        {
            await captured.Task;
            var arguments = new Dictionary<string, object?> { ["command"] = "captured-before" };
            source[0] = new() { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("call", "shell", arguments)] };
            arguments["command"] = "mutated-after";
        }
        finally { release.Set(); }
        await model.HistoryLoaded;
        var html = string.Concat(sink.Html);
        Assert.Contains("captured-before", html);
        Assert.DoesNotContain("mutated-after", html);
    }

    [AvaloniaFact(Timeout = 15000)]
    public async Task QueuedBurst_UsesBoundedPreparedUiBatches()
    {
        var source = new ObservableCollection<AgentChatHistoryItem> { Message("initial") };
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel(source, [], () => true, sink,
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        try
        {
            await captured.Task;
            for (var index = 0; index < 128; index++) source.Add(Message($"burst-{index}"));
        }
        finally { release.Set(); }
        await model.HistoryLoaded;
        Assert.Equal(129, model.HistorySlots.Count);
        Assert.InRange(model.MaximumUiOperations, 2, ChatOutputHtmlModel.PublicationOperationLimit);
        Assert.InRange(model.MaximumUiBytes, 1, ChatOutputHtmlModel.PublicationByteLimit);
        Assert.All(sink.PreparationOnUi, onUi => Assert.False(onUi));
        Assert.All(sink.ApplicationOnUi, Assert.True);
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task CapacityWaiter_ResumesAfterOwnedRecordsAreApplied()
    {
        var source = new CapacityHistory { Message("initial") };
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel(source, [], () => true, new Sink(),
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        Task capacity;
        try
        {
            await captured.Task;
            for (var index = 0; index < ChatOutputHtmlModel.PendingRecordLimit; index++)
                source.Add(Message($"queued-{index}"));
            capacity = source.WaitForProjectionCapacityAsync();
            Assert.False(capacity.IsCompleted);
        }
        finally { release.Set(); }
        await capacity;
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        Assert.Equal(ChatOutputHtmlModel.PendingRecordLimit + 1, model.LogicalHistoryCount);
    }

    [AvaloniaFact(Timeout = 15000)]
    public async Task UncooperativeProducer_ReportsCapacityFailureAndPreservesOriginalError()
        => await AssertCapacityFailureAsync();

    [AvaloniaTheory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectionFailure_DoesNotLeaveUnobservedCoordinationSignals(bool virtualized)
    {
        var original = new InvalidOperationException("owned virtual preparation failure");
        var unobserved = new List<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (!args.Exception.Flatten().InnerExceptions.Any(error => virtualized ? ReferenceEquals(error, original)
                    : error is InvalidOperationException
                        && error.Message.Contains("Await WaitForProjectionCapacityAsync between batches.", StringComparison.Ordinal))) return;
            lock (unobserved) unobserved.Add(args.Exception);
            args.SetObserved();
        }
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await Task.Factory.StartNew(() => CompleteProjectionFailureScenario(virtualized, original),
                TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            lock (unobserved) Assert.Empty(unobserved);
        }
        finally { TaskScheduler.UnobservedTaskException -= OnUnobserved; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    // Called only on a dedicated non-UI producer thread, whose stack must end before finalization.
    private static void CompleteProjectionFailureScenario(bool virtualized, InvalidOperationException original) =>
        (virtualized ? AssertVirtualFailureAsync(original) : AssertCapacityFailureAsync()).GetAwaiter().GetResult();

    private sealed class FailingPreparationSink(Exception error) : IChatOutputHtmlSink
    {
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content) => throw error;
        public Action PrepareUpdateContent(string path, ChatOutputUpdateLocation location, string content) => throw error;
        public void RemoveContent(string path) { }
        public void ScrollToBottom() { }
    }

    private static async Task AssertVirtualFailureAsync(InvalidOperationException original)
    {
        using var projection = new VirtualChatHistoryProjection(VirtualChatHistoryProjection.Capture([Message("owned")]), "failure-generation",
            () => true, false, [], new FailingPreparationSink(original), null, null, null, Task.CompletedTask);
        Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => projection.Initialized));
        Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(projection.DrainAsync));
        await projection.DrainInputAsync();
        Assert.Equal(1, projection.Count);
        Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(projection.CapacityAvailable));
        Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => projection.Settled));
    }

    private static async Task AssertCapacityFailureAsync()
    {
        var source = new CapacityHistory { Message("initial") };
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel(source, [], () => true, new Sink(),
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        InvalidOperationException error;
        try
        {
            await captured.Task;
            for (var index = 0; index < ChatOutputHtmlModel.PendingRecordLimit; index++) source.Add(Message("queued"));
            error = Assert.Throws<InvalidOperationException>(() => source.Add(Message("overflow")));
            Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(source.WaitForProjectionCapacityAsync));
        }
        finally { release.Set(); }
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => model.HistoryLoaded));
        await model.HistoryProjectionSettled;
    }

    [AvaloniaTheory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedStructuralChanges_PreserveOccurrenceOrder(bool running)
    {
        var source = new ObservableCollection<AgentChatHistoryItem> { Message("initial") };
        var run = new AgentChatRunningItem();
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel(source,
            running ? new ObservableCollection<AgentChatRunningItem> { run } : [],
            () => true, new Sink(),
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        try
        {
            await captured.Task;
            var input = running ? run.Items : source;
            var repeated = Message("same occurrence value");
            input.Clear();
            input.Add(repeated);
            input.Add(Message("B"));
            input.Add(repeated);
            input.Move(2, 0);
            input[1] = Message("C");
            input.RemoveAt(0);
            input.Add(Message("D"));
        }
        finally { release.Set(); }
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var messages = running
            ? Assert.Single(model.RunningModels).Source!.Items.ToArray()
            : model.HistorySlots.Select(slot => slot.Model.Source).ToArray();
        Assert.Equal(["C", "B", "D"],
            messages.Select(item => Assert.IsType<TextContent>(Assert.Single(item.Contents)).Text));
    }

    [AvaloniaFact(Timeout = 15000)]
    public async Task ByteCapacity_IsObservedForOneLargeOwnedPayload()
    {
        var source = new CapacityHistory { Message("initial") };
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var model = new ChatOutputHtmlModel(source, [], () => true, new Sink(),
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        Task capacity;
        try
        {
            await captured.Task;
            source.Add(Message(new string('x', 1024 * 1024)));
            Assert.True(model.PendingBytes >= ChatOutputHtmlModel.PendingByteLimit);
            Assert.True(model.PendingRecords < ChatOutputHtmlModel.PendingRecordLimit);
            capacity = source.WaitForProjectionCapacityAsync();
            Assert.False(capacity.IsCompleted);
        }
        finally { release.Set(); }
        await capacity;
        await model.HistoryLoaded;
        Assert.Equal(2, model.HistorySlots.Count);
    }

    [AvaloniaFact(Timeout = 15000)]
    public async Task VirtualNavigation_RemovalsDoNotRequireAnotherOrdinaryProjectionEvent()
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 3000).Select(index => Message($"message-{index}")));
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel(source, [], () => true, sink);
        await model.HistoryLoaded;
        await model.NavigateHistoryAsync(0);
        sink.PreparationOnUi.Clear();
        sink.ApplicationOnUi.Clear();
        await model.NavigateHistoryAsync(1);
        Assert.Contains("virtual-history-0", sink.Removed);
        Assert.All(sink.PreparationOnUi, onUi => Assert.False(onUi));
        Assert.All(sink.ApplicationOnUi, Assert.True);
    }

    [AvaloniaFact(Timeout = 15000)]
    public async Task DisposalDuringInitialPreparation_RetiresRunningTargetsBeforeAnyUiPublication()
    {
        var source = new ObservableCollection<AgentChatHistoryItem> { Message("history") };
        var run = new AgentChatRunningItem();
        run.Items.Add(Message("running"));
        var runs = new ObservableCollection<AgentChatRunningItem> { run };
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var sink = new Sink();
        using var model = new ChatOutputHtmlModel(source, runs, () => true, sink,
            beforeDispatchHistoryChunk: () => { captured.TrySetResult(); release.Wait(); });
        try
        {
            await captured.Task;
            model.Dispose();
        }
        finally { release.Set(); }
        await model.HistoryProjectionSettled;
        await model.HistoryLoaded;
        source.Add(Message("late history"));
        run.Items.Add(Message("late running"));
        Assert.Empty(model.RunningModels);
        Assert.Empty(sink.Html);
        Assert.Empty(sink.Removed);
    }
}
