using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm;
using System.Collections.Specialized;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class DisplayHistoryProjectionTests
{
    [AvaloniaTheory]
    [InlineData(400)]
    [InlineData(800)]
    public async Task BaselinePromotionAfterNewerOwnedRoot_UsesFollowingAnchorAndReusesLateHydration(int count)
    {
        var sink = new RecordingChatOutputHtmlSink();
        var messages = Enumerable.Range(0, count).Select(index =>
            new ChatMessage(ChatRole.User, index == count - 2 ? "older A" :
                index == count - 1 ? "newer B" : $"prefix-{index}")).ToArray();
        var batch = Batch(count, 0, messages);
        RenderSlot Slot(int index, string id)
        {
            var model = new ChatMessageHtmlModel(index, id,
                new() { Role = ChatRole.User, Contents = messages[index].Contents.ToArray() },
                () => false, sink, ownsFrozenContents: true) { IsInserted = true };
            return new(model) { HasDomElement = true, IsAdoptedIntoHistory = true };
        }
        var older = Slot(count - 2, "retained-older-A");
        var newer = Slot(count - 1, "retained-newer-B");
        using var projection = Create(count, sink, reasoning: false);
        await projection.Initialized;
        await projection.ExecuteGraphAsync(() =>
        {
            projection.StageAdoption(count - 1, newer, batch.Page.Messages[^1]);
            projection.StageAdoption(count - 2, older, batch.Page.Messages[^2]);
        });
        var moves = sink.Commands.Where(command => command.Move is not null).Select(command => command.Move!).ToArray();
        var move = Assert.Single(moves, move => move.Path == older.Model.ElementId);
        Assert.Equal(newer.Model.ElementId, move.Before);
        Assert.Equal(2, projection.SourceCatalogWrites);
        Assert.Same(older, projection.VisibleSlots[0]);
        Assert.Same(newer, projection.VisibleSlots[1]);
        var start = sink.Commands.Count;
        await projection.AdmitDisplayHistoryBatchAsync(batch, TestContext.Current.CancellationToken);
        Assert.Same(older, projection.VisibleSlots[^2]);
        Assert.Same(newer, projection.VisibleSlots[^1]);
        Assert.Equal(count, projection.SourceCatalogWrites);
        Assert.DoesNotContain(sink.Commands.Skip(start), command =>
            command.Content?.Contains($"id=\"{older.Model.ElementId}\"", StringComparison.Ordinal) == true ||
            command.Content?.Contains($"id=\"{newer.Model.ElementId}\"", StringComparison.Ordinal) == true);
        Assert.Equal(count, projection.Count);
    }

    [AvaloniaTheory]
    [InlineData("different")]
    [InlineData("same")]
    [InlineData("fold")]
    [InlineData("remove")]
    public async Task CoalescedImportedSingleton_PublishesFinalDeltaFromAppliedOwner(string final)
    {
        AgentChatHistoryItem Item(params AIContent[] contents) => new()
            { Role = ChatRole.Assistant, AssistantRunId = "same-run", Contents = contents };
        var items = new[] { Item(new FunctionCallContent("external", "read")),
            Item(new FunctionCallContent("original", "read"), new FunctionResultContent("original", "old payload")) };
        var sink = new RecordingChatOutputHtmlSink();
        var model = new ChatMessageHtmlModel(1, "coalesced-native", items[1], () => false, sink,
            ownsFrozenContents: true) { IsInserted = true };
        var imported = new RenderSlot(model) { HasDomElement = true, IsAdoptedIntoHistory = true };
        var batch = Batch(2, 0, items.Select(item => new ChatMessage(item.Role, item.Contents.ToArray())
            { AdditionalProperties = new() { ["phantomAssistantRunId"] = "same-run" } }).ToArray());
        using var projection = Create(2, sink, reasoning: false);
        await projection.Initialized;
        await projection.ExecuteGraphAsync(() => projection.StageAdoption(1, imported));
        await projection.AdmitDisplayHistoryBatchAsync(batch, TestContext.Current.CancellationToken);
        Assert.Null(imported.Group);
        var start = sink.Commands.Count;
        var call = final == "same" ? "original" : "replacement";
        var replacement = Item(new FunctionCallContent(call, "write"), new FunctionResultContent(call, "new payload"));
        var folded = Item(new FunctionResultContent("external", "folded payload"));
        long revision = 0;
        await projection.ExecuteGraphAsync(() =>
        {
            Replace(folded);
            Replace(replacement);
            if (final == "fold") Replace(folded);
            if (final == "remove")
                Assert.Null(projection.ApplyDisplayHistoryMutation(new([], NotifyCollectionChangedAction.Remove,
                    OldIndex: 1, OldCount: 1)));
        });
        var commands = sink.Commands.Skip(start).ToArray();
        var visible = final is "same" or "different";
        Assert.Equal(visible, model.IsInserted);
        Assert.Equal(visible, imported.HasDomElement);
        if (visible)
        {
            Assert.Same(imported, projection.VisibleSlots.Single(slot => slot.Model.ElementId == model.ElementId));
            Assert.Equal(call, Assert.Single(model.Source.Contents.OfType<FunctionCallContent>()).CallId);
            Assert.True(model.HasResultForCall(call));
            Assert.Contains("write", string.Join("", commands.Select(command =>
                command.Content + System.Text.Json.JsonSerializer.Serialize(command.ToolPatch))));
            Assert.DoesNotContain(commands, command => command.Path == model.ElementId && command.Content is null &&
                command.ToolPatch is null && command.Move is null);
        }
        else
            Assert.Contains(commands, command => command.Path == model.ElementId && command.Content is null &&
                command.ToolPatch is null && command.Move is null);

        void Replace(AgentChatHistoryItem item) => Assert.Null(projection.ApplyDisplayHistoryMutation(new(
            [new(batch.Page.Messages[1].Position, item, null, Revision: ++revision)],
            NotifyCollectionChangedAction.Replace, 1, 1, 1)));
    }

    [AvaloniaTheory]
    [InlineData("fold")]
    [InlineData("remove")]
    [InlineData("reset")]
    public async Task OffWindowImportedRetirement_CompletesPhysicalMemberInsertionReceipt(string mutation)
    {
        var items = Enumerable.Range(0, 240).Select(index => new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "same-run",
            Contents = [new FunctionCallContent($"call-{index}", "read"),
                new FunctionResultContent($"call-{index}", $"complete-{index}")],
        }).ToArray();
        var sink = new RecordingChatOutputHtmlSink();
        var originals = new List<RenderSlot>();
        using var running = new ChatMessageHtmlTransformer(items, originals, sink, () => false,
            "physical-running", index => $"physical-{index}", index => $"physical-group-{index}", [],
            isRunning: true);
        var retired = originals[1];
        var peer = originals[^1];
        var group = Assert.IsType<ToolCallGroupHtmlModel>(retired.Group);
        Assert.True(retired.Model.IsInserted);
        foreach (var slot in originals) slot.IsAdoptedIntoHistory = true;
        var messages = items.Select(item => new ChatMessage(item.Role, item.Contents.ToArray())
            { AdditionalProperties = new() { ["phantomAssistantRunId"] = "same-run" } }).ToArray();
        var batch = Batch(items.Length, 0, messages);
        using var projection = Create(items.Length, sink, reasoning: false);
        await projection.Initialized;
        await projection.ExecuteGraphAsync(() =>
        {
            for (var index = 0; index < originals.Count; index++) projection.StageAdoption(index, originals[index]);
        });
        await projection.AdmitDisplayHistoryBatchAsync(batch, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(retired, projection.VisibleSlots);
        Assert.True(retired.Model.IsInserted);
        Assert.True(group.ContainsMember(retired.Model));
        Assert.Equal(200, projection.VisibleSlots.Count);
        AgentChatPresentationSource.Row Row(int index) => new(batch.Page.Messages[index].Position, items[index], null);
        if (mutation == "fold")
        {
            items[1] = items[1] with { Contents = [new FunctionResultContent("call-0", "supplementary")] };
            await projection.ApplyDisplayHistoryMutationAsync(new([Row(1)],
                NotifyCollectionChangedAction.Replace, 1, 1, 1));
        }
        else if (mutation == "remove")
            await projection.ApplyDisplayHistoryMutationAsync(new([], NotifyCollectionChangedAction.Remove,
                OldIndex: 1, OldCount: 1));
        else
            await projection.ApplyDisplayHistoryMutationAsync(new(Enumerable.Range(0, items.Length)
                .Where(index => index != 1).Select(Row).ToArray(), NotifyCollectionChangedAction.Reset));
        Assert.False(retired.Model.IsInserted);
        Assert.False(retired.HasDomElement);
        Assert.False(group.ContainsMember(retired.Model));
        Assert.Same(group, peer.Group);
        Assert.True(peer.Model.IsInserted);
        Assert.Equal(239, group.CallCount);
        Assert.InRange(projection.VisibleSlots.Count, 1, 200);
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ImportedMaterialization_ReconcilesOneNativeOwnerAcrossCanonicalTransitions(bool result, bool reset)
    {
        var sink = new RecordingChatOutputHtmlSink();
        AgentChatHistoryItem Item(params AIContent[] contents) => new()
            { Role = ChatRole.Assistant, AssistantRunId = "same-run", Contents = contents };
        var items = new[] { Item(new FunctionCallContent("first", "read")),
            result ? Item(new FunctionResultContent("first", "first complete")) : Item(),
            Item(new FunctionCallContent("last", "write")) };
        var model = new ChatMessageHtmlModel(1, "original-ownerless", items[1], () => false, sink,
            ownsFrozenContents: true, contentOccurrences: result ? [new(1)] : []);
        var imported = new RenderSlot(model) { HasDomElement = false, IsAdoptedIntoHistory = true };
        var messages = items.Select(item => new ChatMessage(item.Role, item.Contents.ToArray())
            { AdditionalProperties = new() { ["phantomAssistantRunId"] = "same-run" } }).ToArray();
        var positions = Batch(3, 0, messages).Page.Messages.Select(row => row.Position).ToArray();
        long revision = 1;
        using var projection = Create(3, sink, reasoning: false);
        await projection.Initialized;
        await projection.ExecuteGraphAsync(() => projection.StageAdoption(1, imported));
        await projection.AdmitDisplayHistoryBatchAsync(Batch(3, 0, messages), TestContext.Current.CancellationToken);
        var first = projection.VisibleSlots[0].Model;
        var last = projection.VisibleSlots[1].Model;
        AssertState(false);
        await ReplaceAsync(Item(new FunctionCallContent("middle", "read"),
            new FunctionResultContent("middle", "middle complete")));
        AssertState(true);
        await ReplaceAsync(Item(new FunctionResultContent("first", "first revised")));
        AssertState(false);
        Assert.True(first.HasResultForCall("first"));
        await ReplaceAsync(Item(new FunctionCallContent("middle", "read"),
            new FunctionResultContent("middle", "middle revised")));
        AssertState(true);
        await ReplaceAsync(Item(new FunctionResultContent("missing", "standalone")));
        AssertState(true);
        await ReplaceAsync(Item(new TextReasoningContent("hidden")));
        AssertState(false);
        projection.Refresh(false, []);
        await projection.DrainAsync();
        AssertState(false);
        await projection.ApplyDisplayHistoryMutationAsync(new(Rows(), NotifyCollectionChangedAction.Reset));
        AssertState(false);
        await projection.ApplyDisplayHistoryMutationAsync(new([new(new() { Sequence = 0, Occurrence = "prefix" },
            new() { Role = ChatRole.User, Contents = [new TextContent("prefix")] }, null)], NewIndex: 0));
        AssertState(false);
        items[1] = Item(new FunctionCallContent("middle", "read"));
        revision++;
        await projection.ApplyDisplayHistoryMutationAsync(new([Rows()[1]],
            NotifyCollectionChangedAction.Replace, 2, 2, 1));
        AssertState(true);
        await projection.ApplyDisplayHistoryMutationAsync(new([], NotifyCollectionChangedAction.Remove,
            OldIndex: 2, OldCount: 1));
        Assert.False(imported.HasDomElement);
        Assert.False(model.IsInserted);

        AgentChatPresentationSource.Row[] Rows() => items.Select((item, index) =>
            new AgentChatPresentationSource.Row(positions[index], item, null, Revision: revision)).ToArray();
        async Task ReplaceAsync(AgentChatHistoryItem item)
        {
            var materializing = !imported.HasDomElement && item.Contents.Any(content =>
                content is FunctionCallContent || content is FunctionResultContent { CallId: "missing" });
            var start = sink.Commands.Count;
            items[1] = item;
            revision++;
            await projection.ApplyDisplayHistoryMutationAsync(reset
                ? new(Rows(), NotifyCollectionChangedAction.Reset)
                : new([Rows()[1]], NotifyCollectionChangedAction.Replace, 1, 1, 1));
            if (materializing)
                Assert.Equal(1, sink.Commands.Skip(start).Sum(command =>
                    System.Text.RegularExpressions.Regex.Matches(command.Content ?? "",
                        $"id=\"{model.ElementId}\"").Count));
        }
        void AssertState(bool visible)
        {
            Assert.Equal(visible, imported.HasDomElement);
            Assert.Equal(visible, model.IsInserted);
            Assert.Equal(visible, projection.VisibleSlots.Contains(imported));
            Assert.Same(first, projection.VisibleSlots.Single(slot => ReferenceEquals(slot.Model, first)).Model);
            Assert.Same(last, projection.VisibleSlots.Single(slot => ReferenceEquals(slot.Model, last)).Model);
            var calls = projection.VisibleSlots.Where(slot => ReferenceEquals(slot.Model, first) ||
                ReferenceEquals(slot.Model, last)).ToArray();
            if (visible)
            {
                Assert.Null(imported.Group);
                Assert.NotSame(calls[0].Group, calls[1].Group);
                var metadata = sink.Commands.Last(command => command.Path == model.ElementId &&
                    command.Location == ChatOutputUpdateLocation.HistoryPosition);
                Assert.Equal(model.SourceIndex, System.Text.Json.JsonSerializer.Deserialize<int[]>(metadata.Content!)![0]);
                Assert.NotNull(model.Source);
                Assert.Equal(items[1].Contents.Select(content => content.GetType()),
                    model.Source.Contents.Select(content => content.GetType()));
            }
            else
            {
                Assert.Same(calls[0].Group, calls[1].Group);
                Assert.Equal(2, calls[0].Group!.CallCount);
            }
        }
    }

    [AvaloniaTheory]
    [InlineData("result")]
    [InlineData("empty")]
    [InlineData("reasoning")]
    [InlineData("unmatched")]
    [InlineData("foreign-run")]
    [InlineData("mixed-results")]
    public async Task ImportedOwnerlessRows_PreserveOnlyEligibleSharedNativeGroupRanges(string kind)
    {
        var transparent = kind is "result" or "empty" or "reasoning";
        var middle = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = kind == "foreign-run" ? "foreign" : "same-run",
            Contents = kind switch
            {
                "empty" => [],
                "reasoning" => [new TextReasoningContent("hidden reasoning")],
                "unmatched" => [new FunctionResultContent("missing", "standalone")],
                "mixed-results" => [new FunctionResultContent("first", "complete"), new FunctionResultContent("missing", "standalone")],
                _ => [new FunctionResultContent("first", "complete")],
            },
        };
        var items = new[] { new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "same-run",
            Contents = [new FunctionCallContent("first", "read"), new UsageContent(new UsageDetails())],
        }, middle, new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "same-run",
            Contents = [new FunctionCallContent("last", "write")],
        } };
        var sink = new RecordingChatOutputHtmlSink();
        var originals = new List<RenderSlot>();
        using var running = new ChatMessageHtmlTransformer(items, originals, sink, () => false,
            "original-running", index => $"original-{index}", index => $"original-group-{index}", [],
            isRunning: true);
        Assert.Equal(3, originals.Count);
        Assert.Equal(!transparent, originals[1].HasDomElement);
        var group = originals[0].Group;
        if (transparent)
        {
            Assert.NotNull(group);
            Assert.Same(group, originals[2].Group);
            Assert.Equal(2, group.CallCount);
        }
        else Assert.NotEqual(group?.GroupId ?? originals[0].Model.ElementId,
            originals[2].Group?.GroupId ?? originals[2].Model.ElementId);
        var lastGroup = originals[2].Group;
        foreach (var slot in originals) slot.IsAdoptedIntoHistory = true;
        var messages = items.Select(item => new ChatMessage(item.Role, item.Contents.ToArray())
            { AdditionalProperties = new() { ["phantomAssistantRunId"] = item.AssistantRunId } }).ToArray();
        using var projection = Create(messages.Length, sink, reasoning: false);
        await projection.Initialized;
        await projection.ExecuteGraphAsync(() =>
        {
            for (var index = 0; index < originals.Count; index++) projection.StageAdoption(index, originals[index]);
        });
        await projection.AdmitDisplayHistoryBatchAsync(Batch(messages.Length, 0, messages),
            TestContext.Current.CancellationToken);
        AssertOwnersAndRange();
        var published = sink.Commands.Count;
        projection.Refresh(false, []);
        await projection.DrainAsync();
        AssertOwnersAndRange();
        var rows = Batch(messages.Length, 0, messages).Page.Messages.Select((row, index) =>
            new AgentChatPresentationSource.Row(row.Position, items[index], null, Projection: row)).ToArray();
        await projection.ApplyDisplayHistoryMutationAsync(new(rows, NotifyCollectionChangedAction.Reset));
        AssertOwnersAndRange();
        await projection.ApplyDisplayHistoryMutationAsync(new(rows, NotifyCollectionChangedAction.Reset));
        AssertOwnersAndRange();
        await projection.ApplyDisplayHistoryMutationAsync(new([new(new() { Sequence = 0, Occurrence = "prepend" },
            new() { Role = ChatRole.User, Contents = [new TextContent("prepend")] }, null)], NewIndex: 0));
        AssertOwnersAndRange();
        if (group is not null)
            Assert.DoesNotContain(sink.Commands.Skip(published), command => command.Path == group.GroupId &&
                (command.Location == ChatOutputUpdateLocation.Replace ||
                 command.Location is null && command.ToolPatch is null && command.Move is null));

        void AssertOwnersAndRange()
        {
            Assert.Contains(originals[0], projection.VisibleSlots);
            Assert.Contains(originals[2], projection.VisibleSlots);
            Assert.Equal(!transparent, projection.VisibleSlots.Contains(originals[1]));
            Assert.Same(group, originals[0].Group);
            Assert.Same(lastGroup, originals[2].Group);
            if (group is null) return;
            var navigation = sink.Commands.Last(command => command.Path == "history-navigation-state");
            var origin = int.Parse(System.Text.RegularExpressions.Regex.Match(navigation.Content!,
                "data-history-ordinal-origin=\"(-?[0-9]+)\"").Groups[1].Value,
                System.Globalization.CultureInfo.InvariantCulture);
            var ordinal = projection.VisibleSlots.ToList().IndexOf(originals[0]) - origin;
            var metadata = sink.Commands.Last(command => command.Path == group.GroupId &&
                command.Location == ChatOutputUpdateLocation.HistoryPosition);
            Assert.Equal(transparent
                    ? new[] { originals[0].Model.SourceIndex, ordinal, ordinal, ordinal + 2, 0 }
                    : [originals[0].Model.SourceIndex, ordinal],
                System.Text.Json.JsonSerializer.Deserialize<int[]>(metadata.Content!));
            Assert.Equal(transparent ? 2 : 1, group.CallCount);
            if (kind == "result") Assert.Contains("complete", originals[0].Model.BuildHtml());
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ImportedNativeFrame_SeparatesSameRunSourceGroupsAcrossClassificationAndReplay(bool grouped, bool paged)
    {
        var sink = new RecordingChatOutputHtmlSink();
        ChatMessage SourceCall(string id) => new(ChatRole.Assistant,
            [new FunctionCallContent(id, "read"), new UsageContent(new UsageDetails())])
            { AdditionalProperties = new() { ["phantomAssistantRunId"] = "same-run" } };
        var nativeItems = Enumerable.Range(0, grouped ? 2 : 1).Select(index => new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "same-run",
            Contents = [new FunctionCallContent($"native-{index}", "read"),
                new FunctionResultContent($"native-{index}", $"complete-{index}")],
        }).ToArray();
        var nativeModels = nativeItems.Select((item, index) => new ChatMessageHtmlModel(index,
            $"original-native-{index}", item, () => false, sink, ownsFrozenContents: true,
            contentOccurrences: [new(index * 2 + 1), new(index * 2 + 2)]) { IsInserted = true }).ToArray();
        var nativeGroup = grouped ? new ToolCallGroupHtmlModel(0, "original-native-group", sink, nativeModels[0]) : null;
        if (nativeGroup is not null) nativeGroup.AppendItem(nativeModels[1]);
        var imported = nativeModels.Select((model, index) => new RenderSlot(model)
        {
            Group = nativeGroup, IsAdoptedIntoHistory = true,
            SourceOwnerId = "native-producer", SourceMessageOccurrence = new MessageOccurrence(index + 1),
        }).ToArray();
        var messages = new[] { Text("oldest"), Text("older"), SourceCall("before-native") }
            .Concat(nativeItems.Select(item => new ChatMessage(item.Role, item.Contents.ToArray())
                { AdditionalProperties = new() { ["phantomAssistantRunId"] = "same-run" } }))
            .Concat([SourceCall("after-native"), Text("tail")]).ToArray();
        using var projection = Create(messages.Length, sink, reasoning: false);
        await projection.Initialized;
        await projection.ExecuteGraphAsync(() =>
        {
            for (var index = 0; index < imported.Length; index++) projection.StageAdoption(3 + index, imported[index]);
        });
        await projection.AdmitDisplayHistoryBatchAsync(Batch(messages.Length, paged ? 2 : 0,
            paged ? messages[2..] : messages), TestContext.Current.CancellationToken);
        AssertOrderAndRanges();
        var before = projection.VisibleSlots.Single(slot => slot.Model.Source.Contents.OfType<FunctionCallContent>()
            .Any(call => call.CallId == "before-native"));
        var after = projection.VisibleSlots.Single(slot => slot.Model.Source.Contents.OfType<FunctionCallContent>()
            .Any(call => call.CallId == "after-native"));
        var nativeRoot = nativeGroup?.GroupId ?? nativeModels[0].ElementId;
        var publishedHtml = sink.Commands.Last(command => command.Path == ChatOutputHtmlRenderer.HistoryContainerId &&
            command.Location == ChatOutputUpdateLocation.Replace).Content!;
        var beforeIndex = publishedHtml.IndexOf($"id=\"{before.Group!.GroupId}\"", StringComparison.Ordinal);
        var nativeIndex = publishedHtml.IndexOf($"id=\"{nativeRoot}\"", StringComparison.Ordinal);
        var afterIndex = publishedHtml.IndexOf($"id=\"{after.Group!.GroupId}\"", StringComparison.Ordinal);
        Assert.True(beforeIndex >= 0 && beforeIndex < nativeIndex && nativeIndex < afterIndex);
        var published = sink.Commands.Count;
        projection.Refresh(true, []);
        await projection.DrainAsync();
        AssertOrderAndRanges();
        projection.Refresh(false, []);
        await projection.DrainAsync();
        AssertOrderAndRanges();
        if (paged)
            await projection.AdmitDisplayHistoryBatchAsync(Batch(messages.Length, 0, messages[..2]),
                TestContext.Current.CancellationToken);
        AssertOrderAndRanges();
        var rows = Batch(messages.Length, 0, messages).Page.Messages.Select(row =>
            new AgentChatPresentationSource.Row(row.Position, new()
            {
                Role = row.Message.Role, Contents = row.Message.Contents.ToArray(),
                AssistantRunId = row.Message.AdditionalProperties?.GetValueOrDefault("phantomAssistantRunId")?.ToString(),
            }, null, Projection: row)).ToArray();
        await projection.ApplyDisplayHistoryMutationAsync(new(rows, NotifyCollectionChangedAction.Reset));
        AssertOrderAndRanges();
        await projection.ApplyDisplayHistoryMutationAsync(new(rows, NotifyCollectionChangedAction.Reset));
        AssertOrderAndRanges();
        await projection.ApplyDisplayHistoryMutationAsync(new([new(new() { Sequence = 0, Occurrence = "prepended" },
            new() { Role = ChatRole.User, Contents = [new TextContent("prepended")] }, null)], NewIndex: 0));
        AssertOrderAndRanges();
        Assert.Same(before.Model, projection.VisibleSlots.Single(slot => ReferenceEquals(slot.Model, before.Model)).Model);
        Assert.Same(after.Model, projection.VisibleSlots.Single(slot => ReferenceEquals(slot.Model, after.Model)).Model);
        Assert.DoesNotContain(sink.Commands.Skip(published), command => command.Path == nativeRoot &&
            (command.Location == ChatOutputUpdateLocation.Replace ||
             command.Location is null && command.ToolPatch is null && command.Move is null));

        void AssertOrderAndRanges()
        {
            var calls = projection.VisibleSlots.Where(slot => slot.Model.Source.Contents.OfType<FunctionCallContent>().Any()).ToArray();
            Assert.Equal(new[] { "before-native" }.Concat(nativeItems.Select((_, index) => $"native-{index}"))
                .Concat(["after-native"]), calls.Select(slot => slot.Model.Source.Contents.OfType<FunctionCallContent>().First().CallId));
            Assert.NotNull(calls[0].Group);
            Assert.NotNull(calls[^1].Group);
            Assert.NotSame(calls[0].Group, calls[^1].Group);
            Assert.Equal(1, calls[0].Group!.CallCount);
            Assert.Equal(1, calls[^1].Group!.CallCount);
            for (var index = 0; index < imported.Length; index++)
            {
                Assert.Same(imported[index], calls[index + 1]);
                Assert.Same(nativeGroup, imported[index].Group);
            }
            var navigation = sink.Commands.Last(command => command.Path == "history-navigation-state");
            var origin = int.Parse(System.Text.RegularExpressions.Regex.Match(navigation.Content!,
                "data-history-ordinal-origin=\"(-?[0-9]+)\"").Groups[1].Value,
                System.Globalization.CultureInfo.InvariantCulture);
            foreach (var call in new[] { calls[0], calls[^1] })
            {
                var metadata = sink.Commands.Last(command => command.Path == call.Model.ElementId &&
                    command.Location == ChatOutputUpdateLocation.HistoryPosition);
                Assert.Equal(new[] { call.Model.SourceIndex, projection.VisibleSlots.ToList().IndexOf(call) - origin },
                    System.Text.Json.JsonSerializer.Deserialize<int[]>(metadata.Content!));
            }
            if (nativeGroup is not null)
            {
                var metadata = sink.Commands.Last(command => command.Path == nativeGroup.GroupId &&
                    command.Location == ChatOutputUpdateLocation.HistoryPosition);
                var ordinal = projection.VisibleSlots.ToList().IndexOf(imported[0]) - origin;
                Assert.Equal(new[] { imported[0].Model.SourceIndex, ordinal, ordinal, ordinal + 2, 0 },
                    System.Text.Json.JsonSerializer.Deserialize<int[]>(metadata.Content!));
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceOnlyToolRows_TransparentContentStillAllowsSameRunGrouping(bool usage)
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(usage ? 2 : 3, sink, reasoning: false);
        ChatMessage CallInRun(string id) => new(ChatRole.Assistant, usage
            ? [new FunctionCallContent(id, "read"), new UsageContent(new UsageDetails())]
            : [new FunctionCallContent(id, "read")])
            { AdditionalProperties = new() { ["phantomAssistantRunId"] = "same-run" } };
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(usage ? 2 : 3, 0, usage
            ? [CallInRun("first"), CallInRun("second")]
            : [CallInRun("first"), new(ChatRole.Assistant, [new TextReasoningContent("hidden reasoning")]), CallInRun("second")]),
            TestContext.Current.CancellationToken);
        Assert.Equal(2, projection.VisibleSlots.Count);
        Assert.Same(projection.VisibleSlots[0].Group, projection.VisibleSlots[1].Group);
        Assert.Equal(2, Assert.IsType<ToolCallGroupHtmlModel>(projection.VisibleSlots[0].Group).CallCount);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedNativeOwner_RemainsAuthoritativeAcrossSameRunSourceGrouping(bool grouped)
    {
        var original = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "native-run",
            Contents = [new FunctionCallContent("original", "read"), new FunctionResultContent("original", "complete")],
        };
        var sink = new RecordingChatOutputHtmlSink();
        var model = new ChatMessageHtmlModel(0, "native-message", original, () => false, sink,
            ownsFrozenContents: true, contentOccurrences: [new(1), new(2)]) { IsInserted = true };
        var nativeGroup = grouped ? new ToolCallGroupHtmlModel(0, "native-group", sink, model) : null;
        model.SetIsInsideMessageLevelToolGroup(grouped, false);
        var imported = new RenderSlot(model)
        {
            Group = nativeGroup, IsAdoptedIntoHistory = true,
            SourceOwnerId = "native-producer", SourceMessageOccurrence = new MessageOccurrence(1),
        };
        var second = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "native-run",
            Contents = [new FunctionCallContent("second", "read"), new FunctionResultContent("second", "complete")],
        };
        var secondModel = new ChatMessageHtmlModel(1, "native-second", second, () => false, sink,
            ownsFrozenContents: true, contentOccurrences: [new(3), new(4)]) { IsInserted = true };
        if (nativeGroup is not null) nativeGroup.AppendItem(secondModel);
        var secondImported = new RenderSlot(secondModel)
        {
            Group = nativeGroup, IsAdoptedIntoHistory = true,
            SourceOwnerId = "native-producer", SourceMessageOccurrence = new MessageOccurrence(2),
        };
        var initialCount = grouped ? 2 : 1;
        using var projection = Create(initialCount, sink);
        try
        {
            await projection.Initialized;
            await projection.ExecuteGraphAsync(() => projection.StageAdoption(0, imported));
            if (grouped)
                await projection.ExecuteGraphAsync(() => projection.StageAdoption(1, secondImported));
            var message = new ChatMessage(original.Role, original.Contents.ToArray())
                { AdditionalProperties = new() { ["phantomAssistantRunId"] = "native-run" } };
            var secondMessage = new ChatMessage(second.Role, second.Contents.ToArray())
                { AdditionalProperties = new() { ["phantomAssistantRunId"] = "native-run" } };
            await projection.AdmitDisplayHistoryBatchAsync(Batch(initialCount, 0,
                grouped ? [message, secondMessage] : [message]),
                TestContext.Current.CancellationToken);
            if (grouped)
            {
                var positionMetadata = sink.Commands.Last(command => command.Path == nativeGroup!.GroupId &&
                    command.Location == ChatOutputUpdateLocation.HistoryPosition);
                var navigation = sink.Commands.Last(command => command.Path == "history-navigation-state");
                var origin = int.Parse(System.Text.RegularExpressions.Regex.Match(navigation.Content!,
                    "data-history-ordinal-origin=\"(-?[0-9]+)\"").Groups[1].Value,
                    System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(new[] { 0, -origin, -origin, 2 - origin, 0 },
                    System.Text.Json.JsonSerializer.Deserialize<int[]>(positionMetadata.Content!));
                Assert.Same(secondImported, projection.VisibleSlots[1]);
            }
            var firstCommand = sink.Commands.Count;
            var position = new AgentDisplayHistoryPosition { Sequence = initialCount, Occurrence = "neighbor" };
            var neighbor = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("neighbor", "write")])
                { AdditionalProperties = new() { ["phantomAssistantRunId"] = "native-run" } };
            await projection.ApplyDisplayHistoryMutationAsync(new([new(position,
                new() { Role = neighbor.Role, AssistantRunId = "native-run", Contents = neighbor.Contents.ToArray() },
                null, Projection: new() { Position = position, Message = neighbor, ToolPayloads = [] })], NewIndex: initialCount));
            Assert.Same(imported, projection.VisibleSlots[0]);
            Assert.Same(model, imported.Model);
            Assert.Same(nativeGroup, imported.Group);
            Assert.NotNull(projection.VisibleSlots[initialCount].Group);
            Assert.NotSame(nativeGroup, projection.VisibleSlots[initialCount].Group);
            var next = new AgentDisplayHistoryPosition { Sequence = initialCount + 1, Occurrence = "next-turn" };
            await projection.ApplyDisplayHistoryMutationAsync(new([new(next,
                new() { Role = ChatRole.User, Contents = [new TextContent("next turn")] }, null)], NewIndex: initialCount + 1));
            Assert.Same(imported, projection.VisibleSlots[0]);
            Assert.Same(nativeGroup, imported.Group);
            var root = nativeGroup?.GroupId ?? model.ElementId;
            Assert.DoesNotContain(sink.Commands.Skip(firstCommand), command => command.Path == root &&
                (command.Location == ChatOutputUpdateLocation.Replace ||
                 command.Location is null && command.ToolPatch is null && command.Move is null));
        }
        finally
        {
            projection.Dispose();
            await projection.Settled;
        }
    }

    [AvaloniaTheory]
    [InlineData(64)]
    [InlineData(128)]
    public async Task StructuralMove_RetainsPayloadBindingsAndRepairsShiftedResultVersions(int count)
    {
        var messages = Enumerable.Range(0, count).SelectMany(index => new[]
        {
            Call($"call-{index}"), Result($"call-{index}", $"complete-{index}"),
        }).ToArray();
        using var projection = Create(messages.Length, new RecordingChatOutputHtmlSink());
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(messages.Length, 0, messages),
            TestContext.Current.CancellationToken);
        var slots = projection.VisibleSlots.ToArray();
        var before = projection.MetadataVisits;
        var renders = slots.Sum(slot => slot.Model.RenderPasses);
        var rows = new[] { messages[^4], messages[^3] }.Select((message, offset) =>
            new AgentChatPresentationSource.Row(new()
                { Sequence = messages.Length - 4 + offset, Occurrence = $"occurrence-{messages.Length - 4 + offset}" },
                new() { Role = message.Role, Contents = message.Contents.ToArray() }, null)).ToArray();
        await projection.ApplyDisplayHistoryMutationAsync(new(rows,
            NotifyCollectionChangedAction.Move, messages.Length - 4, messages.Length - 2, 2));
        Assert.Equal(slots[..^2].Concat(new[] { slots[^1], slots[^2] }), projection.VisibleSlots);
        Assert.Equal(renders, slots.Sum(slot => slot.Model.RenderPasses));
        Assert.InRange(projection.MetadataVisits - before, 1, 4);
        var position = messages.Length - 3;
        var result = Result($"call-{count - 1}", "complete shifted replacement");
        var sourcePosition = new AgentDisplayHistoryPosition
            { Sequence = messages.Length - 1, Occurrence = $"occurrence-{messages.Length - 1}" };
        await projection.ApplyDisplayHistoryMutationAsync(new([new(sourcePosition,
            new() { Role = result.Role, Contents = result.Contents.ToArray() }, null, Revision: 2,
            Projection: new() { Position = sourcePosition, Message = result, Revision = 2, ToolPayloads = [] })],
            NotifyCollectionChangedAction.Replace, position, position, 1));
        Assert.Contains("complete shifted replacement", slots[^1].Model.BuildHtml());
        Assert.DoesNotContain("complete shifted replacement", slots[^2].Model.BuildHtml());
    }

    [AvaloniaTheory]
    [InlineData(64)]
    [InlineData(128)]
    public async Task StructuralToolEdits_ClassifyOnlyChangedRowsAndDependenciesWithoutRerenderingNeighbors(int count)
    {
        var messages = Enumerable.Range(0, count).SelectMany(index => new[]
        {
            Call($"call-{index}"), Result($"call-{index}", $"complete-{index}"),
        }).ToArray();
        using var projection = Create(messages.Length, new RecordingChatOutputHtmlSink());
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(messages.Length, 0, messages),
            TestContext.Current.CancellationToken);
        var slots = projection.VisibleSlots.ToArray();
        var group = Assert.IsType<ToolCallGroupHtmlModel>(slots[0].Group);
        var index = messages.Length - 4;
        var unchanged = slots.Where(slot => slot.Model.SourceIndex != index).ToArray();
        var before = projection.MetadataVisits;
        var renders = unchanged.Sum(slot => slot.Model.RenderPasses);
        var position = new AgentDisplayHistoryPosition { Sequence = index, Occurrence = $"occurrence-{index}" };
        var message = new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent($"call-{count - 2}", "renamed")]);
        var row = new AgentChatPresentationSource.Row(position,
            new() { Role = message.Role, Contents = message.Contents.ToArray() }, null, Revision: 2,
            Projection: new() { Position = position, Message = message, Revision = 2, ToolPayloads = [] });
        await projection.ApplyDisplayHistoryMutationAsync(new([row],
            NotifyCollectionChangedAction.Replace, index, index, 1));
        Assert.Equal(slots, projection.VisibleSlots);
        Assert.All(slots, slot => Assert.Same(group, slot.Group));
        Assert.Equal(count, group.CallCount);
        Assert.Equal(new[] { "read", "renamed" }, group.DistinctToolNames);
        Assert.InRange(projection.MetadataVisits - before, 1, 3);
        Assert.Equal(renders, unchanged.Sum(slot => slot.Model.RenderPasses));
        Assert.Contains("complete-" + (count - 2), slots[^2].Model.BuildHtml());
        Assert.Contains("renamed", slots[^2].Model.BuildHtml());
    }

    [AvaloniaTheory]
    [InlineData(64, false)]
    [InlineData(64, true)]
    [InlineData(128, false)]
    [InlineData(128, true)]
    public async Task AddressedPayloadReplacement_RetainsGroupAndTouchesOnlyItsOriginalOwner(int count, bool result)
    {
        var messages = Enumerable.Range(0, count).SelectMany(index => new[]
        {
            Call($"call-{index}"), Result($"call-{index}", $"original-{index}"),
        }).ToArray();
        using var projection = Create(messages.Length, new RecordingChatOutputHtmlSink());
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(messages.Length, 0, messages),
            TestContext.Current.CancellationToken);
        var slots = projection.VisibleSlots.ToArray();
        var group = Assert.IsType<ToolCallGroupHtmlModel>(slots[0].Group);
        Assert.All(slots, slot => Assert.Same(group, slot.Group));
        var old = await projection.CaptureCanonicalDisplayHistoryAsync();
        Assert.Equal(0, await projection.FindAsync("read", 0, metadataOnly: true));
        var metadata = projection.MetadataVisits;
        var dirty = projection.DirtyOwnerVisits;
        var fragments = projection.FullFragmentCharacters;
        var searches = projection.SourceSearchVisits;
        var unaffected = slots[..^1].Sum(slot => slot.Model.RenderPasses);
        var index = messages.Length - (result ? 1 : 2);
        var oldJson = System.Text.Json.JsonSerializer.Serialize(old[index]);
        AIContent changed = result ? new FunctionResultContent($"call-{count - 1}", "complete replacement")
            : new FunctionCallContent($"call-{count - 1}", "read",
                new Dictionary<string, object?> { ["complete"] = "complete replacement" });
        var position = new AgentDisplayHistoryPosition { Sequence = index, Occurrence = $"occurrence-{index}" };
        var message = new ChatMessage(messages[index].Role, [changed]);
        var row = new AgentChatPresentationSource.Row(position,
            new() { Role = message.Role, Contents = message.Contents.ToArray() }, null, Revision: 2,
            Projection: new() { Position = position, Message = message, Revision = 2, ToolPayloads = [] });
        await projection.ApplyDisplayHistoryMutationAsync(new([row],
            NotifyCollectionChangedAction.Replace, index, index, 1));
        Assert.Equal(slots, projection.VisibleSlots);
        Assert.All(slots, slot => Assert.Same(group, slot.Group));
        Assert.Equal(count, group.CallCount);
        Assert.Equal(metadata, projection.MetadataVisits);
        Assert.Equal(dirty + 1, projection.DirtyOwnerVisits);
        Assert.Equal(fragments, projection.FullFragmentCharacters);
        Assert.Equal(unaffected, slots[..^1].Sum(slot => slot.Model.RenderPasses));
        Assert.Equal(0, await projection.FindAsync("read", 0, metadataOnly: true));
        Assert.Equal(searches + 1, projection.SourceSearchVisits);
        Assert.Contains("complete replacement", slots[^1].Model.BuildHtml());
        Assert.Equal(oldJson, System.Text.Json.JsonSerializer.Serialize(old[index]));
    }

    [AvaloniaTheory]
    [InlineData(2000)]
    [InlineData(4000)]
    public async Task AddressedOrdinaryReplacement_RepairsFirstSearchMatchWithoutRescanningHistory(int count)
    {
        using var projection = Create(count, new RecordingChatOutputHtmlSink());
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(count, 0,
            Enumerable.Range(0, count).Select(index => Text(index is 0 or 10 ? "needle" : "ordinary")).ToArray()),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, await projection.FindAsync("needle", 0, metadataOnly: true));
        var visits = projection.SourceSearchVisits;
        foreach (var (index, text, match) in new[] { (0, "removed", 10), (5, "new needle", 5), (10, "removed", 5) })
        {
            var row = new AgentChatPresentationSource.Row(
                new() { Sequence = index, Occurrence = $"occurrence-{index}" },
                new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] }, null, Revision: 2);
            await projection.ApplyDisplayHistoryMutationAsync(new([row],
                NotifyCollectionChangedAction.Replace, index, index, 1));
            Assert.Equal(match, await projection.FindAsync("needle", 0, metadataOnly: true));
            Assert.Equal(++visits, projection.SourceSearchVisits);
        }
    }

    [AvaloniaFact]
    public async Task AddressedResultReplacement_PreservesLatestPrecedenceAndRepairsToTheUpdatedOlderRevision()
    {
        using var projection = Create(3, new RecordingChatOutputHtmlSink());
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(3, 0,
            [Call("call"), Result("call", "older"), Result("call", "latest")]),
            TestContext.Current.CancellationToken);
        var owner = Assert.Single(projection.VisibleSlots).Model;
        var position = new AgentDisplayHistoryPosition { Sequence = 1, Occurrence = "occurrence-1" };
        var replacement = Result("call", "complete revised older");
        var row = new AgentChatPresentationSource.Row(position,
            new() { Role = replacement.Role, Contents = replacement.Contents.ToArray() }, null, Revision: 2,
            Projection: new() { Position = position, Message = replacement, Revision = 2, ToolPayloads = [] });
        await projection.ApplyDisplayHistoryMutationAsync(new([row],
            NotifyCollectionChangedAction.Replace, 1, 1, 1));
        Assert.Same(owner, Assert.Single(projection.VisibleSlots).Model);
        Assert.Contains("latest", owner.BuildHtml());
        Assert.DoesNotContain("complete revised older", owner.BuildHtml());
        await projection.ApplyDisplayHistoryMutationAsync(new([],
            NotifyCollectionChangedAction.Remove, OldIndex: 2, OldCount: 1));
        Assert.Same(owner, Assert.Single(projection.VisibleSlots).Model);
        Assert.Contains("complete revised older", owner.BuildHtml());
        Assert.DoesNotContain("latest", owner.BuildHtml());
    }

    [AvaloniaFact]
    public async Task UnavailableTransientReplay_KeepsSparseLatePagesAndRetainedNativeOwnersThroughRevisionAndMove()
    {
        using var projection = Create(5, new RecordingChatOutputHtmlSink());
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(5, 2, [Call("call"), Call("second"), Text("tail")]),
            TestContext.Current.CancellationToken);
        var original = projection.VisibleSlots.ToArray();
        Assert.Equal(3, original.Length);
        var originalModels = original.Select(slot => slot.Model).ToArray();
        var originalGroups = original.Select(slot => slot.Group).ToArray();
        var group = Assert.IsType<ToolCallGroupHtmlModel>(originalGroups[0]);
        Assert.Equal(2, group.CallCount);
        Assert.Same(group, originalGroups[1]);
        var transient = new AgentCanonicalHistoryOccurrence(
            new() { Sequence = 0, Occurrence = "explicit-transient" }, 1, IsTransient: true);
        await projection.ApplyDisplayHistoryMutationAsync(new([], NewIndex: 0)
        {
            UnavailableRows = [new(0, transient)],
        });
        await projection.ApplyDisplayHistoryMutationAsync(new([new(
            new() { Sequence = 1, Occurrence = "durable-insertion" },
            new() { Role = ChatRole.Assistant, Contents = [new TextContent("durable")] }, null)], NewIndex: 1));
        transient = transient with { Revision = 2 };
        await projection.ApplyDisplayHistoryMutationAsync(new([], NotifyCollectionChangedAction.Replace, 0, 0, 1)
        {
            UnavailableRows = [new(0, transient)],
        });
        await projection.ApplyDisplayHistoryMutationAsync(new([], NotifyCollectionChangedAction.Move, 0, 4, 1)
        {
            UnavailableRows = [new(0, transient)],
        });
        await projection.AdmitDisplayHistoryBatchAsync(Batch(5, 0, [Text("head-0"), Text("head-1")]),
            TestContext.Current.CancellationToken);
        Assert.Equal(7, projection.Count);
        Assert.Equal(6, projection.VisibleSlots.Count);
        await projection.ApplyDisplayHistoryMutationAsync(new([], NotifyCollectionChangedAction.Remove, 4, -1, 1)
        {
            RequireResolvedTransients = true,
        });
        Assert.Equal(["durable", "head-0", "head-1", "", "", "tail"],
            (await projection.CaptureCanonicalDisplayHistoryAsync()).Select(item =>
                string.Concat(item.Contents.OfType<TextContent>().Select(content => content.Text))));
        for (var offset = 0; offset < original.Length; offset++)
        {
            Assert.Same(original[offset], projection.VisibleSlots[offset + 3]);
            Assert.Same(originalModels[offset], projection.VisibleSlots[offset + 3].Model);
            Assert.Same(originalGroups[offset], projection.VisibleSlots[offset + 3].Group);
        }
    }

    [AvaloniaFact]
    public async Task UnavailableTransientReset_RetainsExactKnownRevisionAndNeverCreatesAnOrdinaryPlaceholder()
    {
        using var projection = Create(2, new RecordingChatOutputHtmlSink());
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(2, 0, [Text("first"), Text("tail")]),
            TestContext.Current.CancellationToken);
        var original = projection.VisibleSlots.ToArray();
        Assert.Equal(2, original.Length);
        var known = new AgentCanonicalHistoryOccurrence(
            new() { Sequence = 0, Occurrence = "occurrence-0" }, 1, IsTransient: true);
        var unknown = new AgentCanonicalHistoryOccurrence(
            new() { Sequence = 0, Occurrence = "unknown-transient" }, 1, IsTransient: true);
        await projection.ApplyDisplayHistoryMutationAsync(new([new(
            new() { Sequence = 1, Occurrence = "occurrence-1" },
            new() { Role = ChatRole.Assistant, Contents = [new TextContent("tail")] }, null)],
            NotifyCollectionChangedAction.Reset)
        {
            UnavailableRows = [new(0, known), new(1, unknown)],
        });
        Assert.Equal(3, projection.Count);
        Assert.Equal(original, projection.VisibleSlots);
        await projection.ApplyDisplayHistoryMutationAsync(new([], NotifyCollectionChangedAction.Remove, 1, -1, 1)
        {
            RequireResolvedTransients = true,
        });
        Assert.Equal(["first", "tail"], (await projection.CaptureCanonicalDisplayHistoryAsync()).Select(item =>
            string.Concat(item.Contents.OfType<TextContent>().Select(content => content.Text))));
        Assert.Equal(original, projection.VisibleSlots);
    }

    [AvaloniaFact]
    public async Task UnavailableTransientAtRecoveryFrontier_IsAnIntegrityFailureRatherThanSuccessfulIncompleteHistory()
    {
        using var projection = Create(1, new RecordingChatOutputHtmlSink());
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(1, 0, [Text("retained")]),
            TestContext.Current.CancellationToken);
        var retained = Assert.Single(projection.VisibleSlots);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            projection.ApplyDisplayHistoryMutationAsync(new([], NewIndex: 0)
            {
                UnavailableRows = [new(0, new(new() { Sequence = 0, Occurrence = "unresolved" }, 1, IsTransient: true))],
                RequireResolvedTransients = true,
            }));
        Assert.Contains("frontier", failure.Message);
        Assert.Single(projection.VisibleSlots);
        Assert.Same(retained, projection.VisibleSlots[0]);
        Assert.Equal(1, projection.Count);
    }

    [AvaloniaTheory]
    [InlineData(2000)]
    [InlineData(4000)]
    public async Task OrdinarySearch_AutomaticPageReconciliationVisitsEachHydratedRowOnce(int count)
    {
        using var projection = Create(count, new RecordingChatOutputHtmlSink());
        await projection.Initialized;
        for (var first = count - 200; first >= 0; first -= 200)
        {
            await projection.AdmitDisplayHistoryBatchAsync(Batch(count, first,
                Enumerable.Range(first, 200).Select(index => Text("ordinary-" + index)).ToArray()),
                TestContext.Current.CancellationToken);
            Assert.Equal(-1, await projection.FindAsync("absent", 0, metadataOnly: true));
        }
        Assert.Equal(count, projection.SourceSearchVisits);
        Assert.Equal(-1, await projection.FindAsync("absent", 0, metadataOnly: true));
        Assert.Equal(count, projection.SourceSearchVisits);
        Assert.Equal(0, await projection.FindAsync("ordinary-0", 0, metadataOnly: true));
        Assert.Equal(count * 2, projection.SourceSearchVisits);
    }

    [AvaloniaFact]
    public async Task OrdinarySearch_ExcludesCompleteToolBodiesAndHiddenReasoningAndRepairsStructuralMatches()
    {
        using var projection = Create(4, new RecordingChatOutputHtmlSink(), reasoning: false);
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(4, 0,
        [
            Text("ordinary needle"),
            new(ChatRole.Assistant, [new FunctionCallContent("search-call", "search-name",
                new Dictionary<string, object?> { ["body"] = "private-tool-body" })]),
            Result("search-call", "private-tool-body"),
            new(ChatRole.Assistant, [new TextReasoningContent("hidden-reasoning")]),
        ]), TestContext.Current.CancellationToken);
        Assert.Equal(-1, await projection.FindAsync("private-tool-body", 0, metadataOnly: true));
        Assert.Equal(1, await projection.FindAsync("search-name", 0, metadataOnly: true));
        Assert.Equal(1, await projection.FindAsync("search-call", 0, metadataOnly: true));
        Assert.Equal(-1, await projection.FindAsync("hidden-reasoning", 0, metadataOnly: true));
        projection.Refresh(true, []);
        await projection.DrainAsync();
        Assert.Equal(3, await projection.FindAsync("hidden-reasoning", 0, metadataOnly: true));
        Assert.Equal(0, await projection.FindAsync("needle", 0, metadataOnly: true));
        await projection.ApplyDisplayHistoryMutationAsync(new([new(new()
            { Sequence = 0, Occurrence = "occurrence-0" }, new()
            { Role = ChatRole.Assistant, Contents = [new TextContent("ordinary needle")] }, null)],
            NotifyCollectionChangedAction.Move, 0, 3, 1));
        Assert.Equal(3, await projection.FindAsync("needle", 0, metadataOnly: true));
        await projection.ApplyDisplayHistoryMutationAsync(new([],
            NotifyCollectionChangedAction.Remove, OldIndex: 3, OldCount: 1));
        Assert.Equal(-1, await projection.FindAsync("needle", 0, metadataOnly: true));
        await projection.ApplyDisplayHistoryMutationAsync(new([new(new()
            { Sequence = 4, Occurrence = "new-match" }, new()
            { Role = ChatRole.Assistant, Contents = [new TextContent("new needle")] }, null)],
            NotifyCollectionChangedAction.Add, NewIndex: 3));
        Assert.Equal(3, await projection.FindAsync("needle", 0, metadataOnly: true));
    }

    [AvaloniaFact]
    public async Task PrefixSplice_RebasesUnchangedMultiNameGroupWithoutChangingItsNativeOwner()
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(6, sink);
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(6, 0, [Text("one"), Text("two"), Text("barrier"),
            new(ChatRole.Assistant, [new FunctionCallContent("a", "alpha")]),
            new(ChatRole.Assistant, [new FunctionCallContent("b", "beta")]), Text("tail")]),
            TestContext.Current.CancellationToken);
        var first = projection.VisibleSlots[3].Model;
        var second = projection.VisibleSlots[4].Model;
        var group = Assert.IsType<ToolCallGroupHtmlModel>(projection.VisibleSlots[3].Group);
        var before = projection.MetadataVisits;
        await projection.ApplyDisplayHistoryMutationAsync(new([new(new()
            { Sequence = 0, Occurrence = "insert" }, new()
            { Role = ChatRole.Assistant, Contents = [new TextContent("inserted")] }, null)],
            NotifyCollectionChangedAction.Add, NewIndex: 0));
        Assert.Same(first, projection.VisibleSlots[4].Model);
        Assert.Same(second, projection.VisibleSlots[5].Model);
        Assert.Same(group, projection.VisibleSlots[4].Group);
        Assert.Equal(2, group.CallCount);
        Assert.Equal(new[] { "alpha", "beta" }, group.DistinctToolNames);
        Assert.InRange(projection.MetadataVisits - before, 1, 2);
    }

    [AvaloniaTheory]
    [InlineData(2000)]
    [InlineData(4000)]
    public async Task StructuralOrdinarySplices_ClassifyOnlyTheirAffectedRowsAndRetainTheRecentOwner(int count)
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(count, sink);
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(count, 0,
            Enumerable.Range(0, count).Select(index => Text("ordinary-" + index)).ToArray()),
            TestContext.Current.CancellationToken);
        var tail = projection.VisibleSlots[^1].Model;
        var before = projection.MetadataVisits;
        AgentChatPresentationSource.Row Row(string occurrence, string text)
            => new(new() { Sequence = 0, Occurrence = occurrence },
                new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] }, null);
        await projection.ApplyDisplayHistoryMutationAsync(new([Row("insert", "inserted")],
            NotifyCollectionChangedAction.Add, NewIndex: 1));
        await projection.ApplyDisplayHistoryMutationAsync(new([Row("occurrence-2", "revised")],
            NotifyCollectionChangedAction.Replace, 3, 3, 1));
        await projection.ApplyDisplayHistoryMutationAsync(new([Row("occurrence-4", "ordinary-4")],
            NotifyCollectionChangedAction.Move, 5, 6, 1));
        await projection.ApplyDisplayHistoryMutationAsync(new([],
            NotifyCollectionChangedAction.Remove, OldIndex: 1, OldCount: 1));
        Assert.Same(tail, projection.VisibleSlots[^1].Model);
        Assert.InRange(projection.MetadataVisits - before, 1, 16);
        var all = await projection.CaptureCanonicalDisplayHistoryAsync();
        Assert.Equal(count, all.Length);
        Assert.Equal("revised", Assert.IsType<TextContent>(all[2].Contents[0]).Text);
        Assert.Equal("ordinary-5", Assert.IsType<TextContent>(all[4].Contents[0]).Text);
        Assert.Equal("ordinary-4", Assert.IsType<TextContent>(all[5].Contents[0]).Text);
    }

    [AvaloniaFact]
    public async Task StructuralBarrierAndCallEdits_RepairOnlyAffectedOwnersAndRetainCompleteResults()
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(6, sink);
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(6, 0,
            [Call("call"), Result("call", "complete first"), Call("call"), Result("call", "complete last"),
                Text("barrier"), Text("tail")]), TestContext.Current.CancellationToken);
        AgentChatPresentationSource.Row Row(string occurrence, ChatMessage message)
            => new(new() { Sequence = 0, Occurrence = occurrence }, new()
                { Role = message.Role, Contents = message.Contents.ToArray() }, null);
        await projection.ApplyDisplayHistoryMutationAsync(new([],
            NotifyCollectionChangedAction.Remove, OldIndex: 2, OldCount: 1));
        Assert.Equal(0, await projection.FindAsync("complete last", 0));
        var owner = projection.VisibleSlots.Single(slot => slot.Model.SourceIndex == 0).Model;
        Assert.Contains("complete last", owner.BuildHtml());
        await projection.ApplyDisplayHistoryMutationAsync(new([Row("new-barrier", Text("inserted barrier"))],
            NotifyCollectionChangedAction.Add, NewIndex: 2));
        Assert.Equal(3, await projection.FindAsync("complete last", 0));
        Assert.Contains("complete first", owner.BuildHtml());
        await projection.ApplyDisplayHistoryMutationAsync(new([Row("new-call", Call("call"))],
            NotifyCollectionChangedAction.Replace, 2, 2, 1));
        Assert.Equal(2, await projection.FindAsync("complete last", 0));
        await projection.ApplyDisplayHistoryMutationAsync(new([],
            NotifyCollectionChangedAction.Remove, OldIndex: 3, OldCount: 1));
        Assert.DoesNotContain("complete last", projection.VisibleSlots.Single(
            slot => slot.Model.SourceIndex == 2).Model.BuildHtml());
        Assert.Contains("complete first", owner.BuildHtml());
    }

    [AvaloniaFact]
    public async Task SnapshotBinding_IsOrderedBeforeSameCountForeignBatchAdmission()
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(2, sink);
        await projection.Initialized;
        var batch = Batch(2, 0, [Text("first"), Text("second")]);
        var binding = projection.BindDisplayHistorySnapshotAsync(batch.Snapshot with { SnapshotId = "bound-snapshot" });
        var admission = projection.AdmitDisplayHistoryBatchAsync(batch, TestContext.Current.CancellationToken);
        await binding;
        await Assert.ThrowsAsync<InvalidDataException>(() => admission);
        Assert.Equal(0, projection.SourceCatalogWrites);
    }

    [AvaloniaFact]
    public async Task StructuralReceipts_OverlayUnloadedRowsAndRejectTheirLateSnapshotPayloads()
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(6, sink);
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(6, 4, [Text("m4"), Text("m5")]),
            TestContext.Current.CancellationToken);
        var fourth = projection.VisibleSlots[0].Model;
        var fifth = projection.VisibleSlots[1].Model;
        AgentChatPresentationSource.Row Row(string occurrence, string text, long revision = 1)
            => new(new() { Sequence = 0, Occurrence = occurrence },
                new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] }, null, revision);
        await projection.ApplyDisplayHistoryMutationAsync(new([Row("insert", "inserted")],
            NotifyCollectionChangedAction.Add, NewIndex: 1));
        await projection.ApplyDisplayHistoryMutationAsync(new([Row("occurrence-3", "revised", 2)],
            NotifyCollectionChangedAction.Replace, 4, 4, 1));
        await projection.ApplyDisplayHistoryMutationAsync(new([Row("occurrence-0", "m0")],
            NotifyCollectionChangedAction.Move, 0, 6, 1));
        await projection.ApplyDisplayHistoryMutationAsync(new([],
            NotifyCollectionChangedAction.Remove, OldIndex: 1, OldCount: 1));
        await projection.AdmitDisplayHistoryBatchAsync(Batch(6, 0,
            [Text("m0"), Text("m1"), Text("m2"), Text("m3")]),
            TestContext.Current.CancellationToken);
        Assert.Equal(["inserted", "m2", "revised", "m4", "m5", "m0"],
            projection.VisibleSlots.Select(slot => Assert.IsType<TextContent>(slot.Model.Source.Contents[0]).Text));
        Assert.Same(fourth, projection.VisibleSlots[3].Model);
        Assert.Same(fifth, projection.VisibleSlots[4].Model);
        await projection.ApplyDisplayHistoryMutationAsync(new(
            [Row("occurrence-4", "m4"), Row("reset-new", "reset")], NotifyCollectionChangedAction.Reset));
        await projection.DrainAsync();
        Assert.Equal(2, projection.Count);
        Assert.Same(fourth, projection.VisibleSlots[0].Model);
        Assert.Equal(["m4", "reset"], projection.VisibleSlots.Select(slot =>
            Assert.IsType<TextContent>(slot.Model.Source.Contents[0]).Text));
    }

    [AvaloniaTheory]
    [InlineData(2000)]
    [InlineData(4000)]
    public async Task ActivityRepair_VisitsOnlyChangedRunAndItsResultDependencies(int count)
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(count, sink);
        await projection.Initialized;
        var messages = Enumerable.Range(0, count).Select(index => Text("ordinary-" + index)).ToArray();
        messages[0] = Call("reused");
        messages[1] = Result("reused", "earlier complete result");
        messages[count - 3] = Call("reused");
        messages[count - 3].AdditionalProperties = new() { ["phantomAssistantRunId"] = "changed-run" };
        messages[count - 2] = Result("reused", "latest complete result");
        await projection.AdmitDisplayHistoryBatchAsync(Batch(count, 0, messages),
            TestContext.Current.CancellationToken);
        var tail = projection.VisibleSlots[^1].Model;
        var before = projection.MetadataVisits;
        projection.Refresh(true, ["changed-run"]);
        await projection.DrainAsync();
        Assert.Equal(count - 2, await projection.FindAsync("latest complete result", 0));
        projection.Refresh(true, []);
        await projection.DrainAsync();
        Assert.Equal(count - 3, await projection.FindAsync("latest complete result", 0));
        Assert.Same(tail, projection.VisibleSlots[^1].Model);
        Assert.InRange(projection.MetadataVisits - before, 2, 16);
        Assert.Equal(0, await projection.FindAsync("earlier complete result", 0));
    }

    [AvaloniaFact]
    public async Task ActivityRepair_RemovingLatestResultRestoresThePrecedingAcceptedPayload()
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(4, sink);
        await projection.Initialized;
        var earlier = Result("call", "earlier payload");
        var latest = Result("call", "latest payload");
        earlier.AdditionalProperties = new() { ["phantomAssistantRunId"] = "earlier-run" };
        latest.AdditionalProperties = new() { ["phantomAssistantRunId"] = "latest-run" };
        await projection.AdmitDisplayHistoryBatchAsync(Batch(4, 0, [Call("call"), earlier, latest, Text("tail")]),
            TestContext.Current.CancellationToken);
        string Rendered() => projection.VisibleSlots.Single(slot => slot.Model.SourceIndex == 0).Model.BuildHtml();
        Assert.Contains("latest payload", Rendered());
        projection.Refresh(true, ["latest-run"]);
        await projection.DrainAsync();
        Assert.Contains("earlier payload", Rendered());
        Assert.DoesNotContain("latest payload", Rendered());
        projection.Refresh(true, ["earlier-run", "latest-run"]);
        await projection.DrainAsync();
        Assert.DoesNotContain("earlier payload", Rendered());
        projection.Refresh(true, ["earlier-run"]);
        await projection.DrainAsync();
        Assert.Contains("latest payload", Rendered());
        Assert.DoesNotContain("earlier payload", Rendered());
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReasoningChanges_WithReservedOlderPrefixSplitAndRejoinTheOriginalNativeGroup(bool assignedRun)
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(6, sink, reasoning: false);
        await projection.Initialized;
        var first = Call("first");
        var second = Call("second");
        if (assignedRun)
        {
            first.AdditionalProperties = new() { ["phantomAssistantRunId"] = "run" };
            second.AdditionalProperties = new() { ["phantomAssistantRunId"] = "run" };
        }
        await projection.AdmitDisplayHistoryBatchAsync(Batch(6, 2,
            [first, new(ChatRole.Assistant, [new TextReasoningContent("reasoning boundary")]), second, Text("tail")]),
            TestContext.Current.CancellationToken);
        var firstModel = projection.VisibleSlots[0].Model;
        var secondModel = projection.VisibleSlots[1].Model;
        var nativeGroup = Assert.IsType<ToolCallGroupHtmlModel>(projection.VisibleSlots[0].Group);
        var tail = projection.VisibleSlots[^1].Model;
        Assert.Equal(2, nativeGroup.CallCount);
        var commands = sink.Commands.Count;
        projection.Refresh(true, []);
        await projection.DrainAsync();
        Assert.Equal(4, projection.VisibleSlots.Count);
        Assert.Same(firstModel, projection.VisibleSlots[0].Model);
        Assert.Same(secondModel, projection.VisibleSlots[2].Model);
        Assert.Same(nativeGroup, projection.VisibleSlots[0].Group);
        Assert.NotSame(nativeGroup, projection.VisibleSlots[2].Group);
        Assert.Equal(1, nativeGroup.CallCount);
        projection.Refresh(false, []);
        await projection.DrainAsync();
        Assert.Equal(3, projection.VisibleSlots.Count);
        Assert.Same(nativeGroup, projection.VisibleSlots[0].Group);
        Assert.Same(nativeGroup, projection.VisibleSlots[1].Group);
        Assert.Equal(2, nativeGroup.CallCount);
        Assert.DoesNotContain(sink.Commands.Skip(commands), command =>
            command.Location == ChatOutputUpdateLocation.Replace &&
            (command.Path == firstModel.ElementId + "-0" || command.Path == secondModel.ElementId + "-0"));
        Assert.Contains(sink.Commands.Skip(commands), command => command.Move?.Path == secondModel.ElementId);
        await projection.AdmitDisplayHistoryBatchAsync(Batch(6, 0, [Text("oldest"), Text("older")]),
            TestContext.Current.CancellationToken);
        Assert.Same(nativeGroup, projection.VisibleSlots.Single(slot => slot.Model.SourceIndex == 2).Group);
        Assert.Same(tail, projection.VisibleSlots[^1].Model);
        Assert.Equal(0, projection.FirstLoadedHistoryIndex);
    }

    [AvaloniaFact]
    public async Task ActivityChanges_WithReservedOlderPrefixReconcileResultOwnershipUsingSourceIndexes()
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(5, sink, ["active-run"]);
        await projection.Initialized;
        var call = Call("active-call");
        call.AdditionalProperties = new() { ["phantomAssistantRunId"] = "active-run" };
        await projection.AdmitDisplayHistoryBatchAsync(Batch(5, 2,
            [call, Result("active-call", "complete result"), Text("tail")]),
            TestContext.Current.CancellationToken);
        var tail = projection.VisibleSlots[^1].Model;
        Assert.Equal(3, await projection.FindAsync("complete result", 0));
        projection.Refresh(true, []);
        await projection.DrainAsync();
        Assert.Equal(2, await projection.FindAsync("complete result", 0));
        var nativeGroup = Assert.IsType<ToolCallGroupHtmlModel>(projection.VisibleSlots[0].Group);
        projection.Refresh(true, ["active-run"]);
        await projection.DrainAsync();
        Assert.Equal(3, await projection.FindAsync("complete result", 0));
        projection.Refresh(true, []);
        await projection.DrainAsync();
        Assert.Equal(2, await projection.FindAsync("complete result", 0));
        Assert.Same(nativeGroup, projection.VisibleSlots[0].Group);
        Assert.Same(tail, projection.VisibleSlots[^1].Model);
        await projection.AdmitDisplayHistoryBatchAsync(Batch(5, 0, [Text("oldest"), Text("older")]),
            TestContext.Current.CancellationToken);
        Assert.Equal(2, await projection.FindAsync("complete result", 0));
        Assert.Same(nativeGroup, projection.VisibleSlots.Single(slot => slot.Model.SourceIndex == 2).Group);
    }

    [AvaloniaTheory]
    [InlineData(2000)]
    [InlineData(4000)]
    public async Task BackwardOrdinaryPages_RetainRecentModelsAndVisitEachRowOnce(int count)
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(count, sink);
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(count, count - 200,
            Enumerable.Range(count - 200, 200).Select(index => Text($"ordinary-{index}")).ToArray()),
            TestContext.Current.CancellationToken);
        var retained = projection.VisibleSlots.Select(slot => slot.Model).ToArray();
        for (var first = count - 400; first >= 0; first -= 200)
            await projection.AdmitDisplayHistoryBatchAsync(Batch(count, first,
                Enumerable.Range(first, 200).Select(index => Text($"ordinary-{index}")).ToArray()),
                TestContext.Current.CancellationToken);

        Assert.Equal(count, projection.Count);
        Assert.Equal(0, projection.FirstLoadedHistoryIndex);
        Assert.Equal(count, projection.MetadataVisits);
        Assert.Equal(count, projection.SourceCatalogWrites);
        Assert.Equal(retained, projection.VisibleSlots.Select(slot => slot.Model));
        Assert.Equal(0, await projection.FindAsync("ordinary-0", 0));
        await projection.NavigateAsync(0);
        Assert.Equal(0, projection.VisibleSlots[0].Model.SourceIndex);
        Assert.Equal("ordinary-0", Assert.IsType<TextContent>(
            projection.VisibleSlots[0].Model.Source.Contents[0]).Text);
    }

    [AvaloniaFact]
    public async Task BackwardCallGroup_ExtendsExistingOwnerWithoutRescanningItsMembers()
    {
        const int count = 2000;
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(count, sink);
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(count, count - 200,
            Enumerable.Range(count - 200, 200).Select(index => Call($"call-{index}")).ToArray()),
            TestContext.Current.CancellationToken);
        var retained = projection.VisibleSlots.Select(slot => slot.Model).ToArray();
        var group = Assert.IsType<ToolCallGroupHtmlModel>(projection.VisibleSlots[0].Group);
        var bindingRenders = retained.Sum(model => model.ToolBindingRenderCount);
        for (var first = count - 400; first >= 0; first -= 200)
            await projection.AdmitDisplayHistoryBatchAsync(Batch(count, first,
                Enumerable.Range(first, 200).Select(index => Call($"call-{index}")).ToArray()),
                TestContext.Current.CancellationToken);

        Assert.Equal(count, projection.MetadataVisits);
        Assert.Equal(count, projection.SourceCatalogWrites);
        Assert.Equal(retained, projection.VisibleSlots.Select(slot => slot.Model));
        Assert.All(projection.VisibleSlots, slot => Assert.Same(group, slot.Group));
        Assert.All(projection.VisibleSlots, slot => Assert.Equal(group.GroupId, slot.Group!.GroupId));
        Assert.Equal(count, group.CallCount);
        Assert.Equal(bindingRenders, retained.Sum(model => model.ToolBindingRenderCount));
        Assert.Contains(sink.Commands, command => command.Content?.Contains("2000", StringComparison.Ordinal) == true);
    }

    [AvaloniaFact]
    public async Task EarlierCalls_RepairResultDependenciesAcrossPageBoundaryWithoutCrossingOrdinaryBarrier()
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(6, sink);
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(6, 3,
            [Result("first", "first result"), Result("second", "second result"), Text("tail")]),
            TestContext.Current.CancellationToken);
        Assert.Equal(3, projection.VisibleSlots.Count);
        await projection.AdmitDisplayHistoryBatchAsync(Batch(6, 0,
            [Call("first"), Text("ordinary barrier"), Call("second")]),
            TestContext.Current.CancellationToken);

        Assert.Contains(projection.VisibleSlots, slot => slot.Model.SourceIndex == 3);
        Assert.Contains(projection.VisibleSlots, slot => slot.Model.SourceIndex == 4);
        Assert.Equal(6, projection.VisibleSlots.Count);
        Assert.Equal(3, await projection.FindAsync("first result", 0));
    }

    [AvaloniaFact]
    public async Task EarlierCalls_ResolveAnOrphanBarrierChainIntoTheExactPrecedingOwners()
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(5, sink);
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(5, 2,
            [Result("first", "first result"), Result("second", "second result"), Text("tail")]),
            TestContext.Current.CancellationToken);
        var tail = projection.VisibleSlots[^1].Model;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(5, 0, [Call("first"), Call("second")]),
            TestContext.Current.CancellationToken);

        Assert.Equal(3, projection.VisibleSlots.Count);
        Assert.Equal(0, await projection.FindAsync("first result", 0));
        Assert.Equal(1, await projection.FindAsync("second result", 0));
        Assert.Same(tail, projection.VisibleSlots[^1].Model);
        Assert.InRange(projection.MetadataVisits, 5, 9);
    }

    [AvaloniaFact]
    public async Task AnonymousCalls_DoNotGroupAcrossAnInvisibleDifferentRunBoundary()
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(3, sink);
        await projection.Initialized;
        var boundary = new ChatMessage(ChatRole.Tool, [])
        {
            AdditionalProperties = new() { ["phantomAssistantRunId"] = "different-run" },
        };
        await projection.AdmitDisplayHistoryBatchAsync(Batch(3, 0, [Call("first"), boundary, Call("second")]),
            TestContext.Current.CancellationToken);
        Assert.Equal(2, projection.VisibleSlots.Count);
        Assert.All(projection.VisibleSlots, slot => Assert.Null(slot.Group));
    }

    [AvaloniaFact]
    public async Task ReusedCallIdentifiers_ResolveByPrecedingOccurrenceNotLatestGlobalCall()
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(5, sink);
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(5, 2,
            [Call("reused"), Result("reused", "second occurrence result"), Text("tail")]),
            TestContext.Current.CancellationToken);
        await projection.AdmitDisplayHistoryBatchAsync(Batch(5, 0,
            [Call("reused"), Result("reused", "first occurrence result")]),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, await projection.FindAsync("first occurrence result", 0));
        Assert.Equal(2, await projection.FindAsync("second occurrence result", 0));
    }

    [AvaloniaTheory]
    [InlineData("user")]
    [InlineData("system")]
    public async Task InvisibleConversationBoundary_SeparatesGroupsWithoutRevokingResultOwnership(string role)
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(4, sink);
        await projection.Initialized;
        await projection.AdmitDisplayHistoryBatchAsync(Batch(4, 0,
            [Call("first"), new ChatMessage(new ChatRole(role), []), Result("first", "complete result"), Call("second")]),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, await projection.FindAsync("complete result", 0));
        Assert.Equal(2, projection.VisibleSlots.Count);
        Assert.All(projection.VisibleSlots, slot => Assert.Null(slot.Group));
    }

    [AvaloniaFact]
    public async Task HiddenActiveCall_DoesNotClaimAnUnscopedResult()
    {
        var sink = new RecordingChatOutputHtmlSink();
        using var projection = Create(2, sink, ["active-run"]);
        await projection.Initialized;
        var call = Call("active-call");
        call.AdditionalProperties = new() { ["phantomAssistantRunId"] = "active-run" };
        await projection.AdmitDisplayHistoryBatchAsync(Batch(2, 0, [call, Result("active-call", "unscoped result")]),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, await projection.FindAsync("unscoped result", 0));
        Assert.Equal(1, Assert.Single(projection.VisibleSlots).Model.SourceIndex);
    }

    private static VirtualChatHistoryProjection Create(int count, RecordingChatOutputHtmlSink sink,
        HashSet<string>? activeRuns = null, bool reasoning = true)
        => new([], Guid.NewGuid().ToString("N"), () => true, reasoning, activeRuns ?? [], sink, null, null, null,
            Task.CompletedTask, sourceSnapshotCount: count);

    private static AgentDisplayHistoryBatch Batch(int count, int first, ChatMessage[] messages)
    {
        var snapshot = new AgentDisplayHistorySnapshot { AgentSessionId = "synthetic", SnapshotId = "snapshot", Count = count };
        var rows = messages.Select((message, offset) => new AgentDisplayHistoryMessage
        {
            Message = message,
            Position = new() { Sequence = first + offset, Occurrence = $"occurrence-{first + offset}" },
            ToolPayloads = [],
        }).ToArray();
        return new(snapshot, new() { Messages = rows, Continuation = first == 0 ? null : rows[0].Position },
            first, count - first);
    }

    private static ChatMessage Text(string text) => new(ChatRole.Assistant, text);
    private static ChatMessage Call(string callId) => new(ChatRole.Assistant, [new FunctionCallContent(callId, "read")]);
    private static ChatMessage Result(string callId, string result) => new(ChatRole.Tool, [new FunctionResultContent(callId, result)]);
}
