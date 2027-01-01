using AgentSchema;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ChatOutputHtmlPerformanceTests(ITestOutputHelper output)
{
    [AvaloniaFact]
    public async Task ActualRunning_RetainedFlatPrefixResultPayloadCorrections_KeepLinearMetadataWork()
    {
        const int count = 512;
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = "prefix-result-linear" };
        var runs = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(runs);
        var initial = Enumerable.Range(0, count).SelectMany(index => new AIContent[]
        {
            new FunctionCallContent($"call-{index}", "read"),
            new FunctionResultContent($"call-{index}", $"complete original result {index};"),
        }).ToArray();
        var running = producer.Create(Metadata() with { Contents = initial });
        running.AssistantRunId = "prefix-result-linear";
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => false, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        var owner = slot.Model;
        var tokens = running.OwnedItems.CaptureTokens()[0];
        long revision = 0;
        producer.ApplyDeltas(running, new(revision, ++revision,
            [new(tokens.Message, RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(new(tokens.LastContent + 1), RunningContentChangeKind.Append, initial.Length,
                    new TextContent("retained visible tail"))], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        var group = Assert.IsType<ToolCallGroupHtmlModel>(slot.Group);
        var formats = owner.ToolBindingRenderCount;
        var visits = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        for (var index = 0; index < count; index++)
        {
            for (var offset = 0; offset < 2; offset++)
            {
                tokens = running.OwnedItems.CaptureTokens()[0];
                var position = index * 2 + offset;
                AIContent value = offset == 0 ? new FunctionCallContent($"call-{index}", "renamed-read") :
                    new FunctionResultContent($"call-{index}", $"complete corrected result {index};");
                var change = new RunningMessageDelta(tokens.Message, RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(tokens.Contents[position], RunningContentChangeKind.Replace, position, value)], IsContentDelta: true);
                Assert.False(owner.NeedsGroupedResultPartitionPreview(change));
                producer.ApplyDeltas(running, new(revision, ++revision, [change]));
                await model.DrainHistoryAsync();
            }
        }
        Assert.Same(group, slot.Group);
        Assert.True(owner.CanRetainGroupMembership);
        Assert.Equal(count, group.CallCount);
        Assert.Equal(formats, owner.ToolBindingRenderCount);
        Assert.Equal(visits, owner.ContentIndexVisits);
        Assert.Equal(renders, owner.RenderPasses);
        var html = owner.BuildHtml();
        foreach (var index in Enumerable.Range(0, count))
            Assert.Contains($"complete corrected result {index};", html);
        Assert.Contains("retained visible tail", html);
    }

    [AvaloniaTheory]
    [InlineData(1, "remove-first")]
    [InlineData(4, "remove-first")]
    [InlineData(4, "remove-middle")]
    [InlineData(4, "remove-many")]
    [InlineData(4, "remove-all")]
    [InlineData(4, "replace-first")]
    [InlineData(4, "replace-middle")]
    [InlineData(4, "reorder-prefix")]
    [InlineData(4, "move-after-barrier")]
    [InlineData(2, "move-after-barrier")]
    [InlineData(4, "usage")]
    [InlineData(4, "hidden-reasoning")]
    [InlineData(4, "visible-reasoning")]
    [InlineData(512, "remove-first")]
    [InlineData(512, "remove-middle")]
    [InlineData(512, "remove-all")]
    [InlineData(2, "leading-result")]
    [InlineData(2, "leading-result-inline")]
    [InlineData(2, "leading-result-inline-remove")]
    [InlineData(2, "leading-result-supplemental")]
    [InlineData(2, "adjacent-result")]
    public async Task ActualRunning_RetainedFlatPrefixMutation_RepairsTheOwnedPartition(int count, string mutation)
    {
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = "prefix-mutation" };
        var prefix = Enumerable.Range(0, count).Select(index => new FunctionCallContent($"prefix-{index}", "read",
            new Dictionary<string, object?> { ["payload"] = $"complete prefix payload {index};" })).ToArray();
        var runs = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(runs);
        var initial = prefix.Cast<AIContent>().ToList();
        if (mutation.StartsWith("leading-result-inline", StringComparison.Ordinal))
            initial.Add(new FunctionResultContent("prefix-1", "complete eligible inline result;"));
        var running = producer.Create(Metadata() with { Contents = initial });
        running.AssistantRunId = "prefix-mutation";
        var sink = new PreparedRunningSink();
        var history = new ObservableCollection<AgentChatHistoryItem>();
        if (mutation == "leading-result-supplemental")
            history.Add(new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent("prefix-1", "complete supplemental result;")] });
        using var model = new ChatOutputHtmlModel(history, runs, () => mutation == "visible-reasoning", sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        var owner = slot.Model;
        long revision = 0;
        await Append(new TextContent("first visible narration"));
        await Append(new FunctionCallContent("tail", "search",
            new Dictionary<string, object?> { ["payload"] = "complete independent tail payload;" }));
        await Append(new TextContent("last visible narration"));
        var tokens = running.OwnedItems.CaptureTokens()[0];
        var original = owner.Source.Contents.ToArray();
        var contents = original.ToList();
        var occurrences = tokens.Contents.ToList();
        var removed = mutation switch
        {
            "remove-first" => new[] { 0 },
            "remove-middle" => [count / 2],
            "remove-many" => Enumerable.Range(0, count - 1).ToArray(),
            "remove-all" => Enumerable.Range(0, count).ToArray(),
            _ => [],
        };
        var changes = new List<RunningContentDelta>();
        foreach (var index in removed.Reverse())
        {
            changes.Add(new(tokens.Contents[index], RunningContentChangeKind.Remove, index, null));
            contents.RemoveAt(index);
            occurrences.RemoveAt(index);
        }
        if (mutation.StartsWith("replace-", StringComparison.Ordinal))
        {
            var index = mutation == "replace-first" ? 0 : count / 2;
            contents[index] = new TextContent("replacement visible narration");
            changes.Add(new(tokens.Contents[index], RunningContentChangeKind.Replace, index, contents[index]));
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
            contents.RemoveAt(0);
            occurrences.RemoveAt(0);
            contents.Insert(count, original[0]);
            occurrences.Insert(count, tokens.Contents[0]);
        }
        if (mutation is "usage" or "hidden-reasoning" or "visible-reasoning")
        {
            contents[0] = mutation == "usage" ? new UsageContent(new UsageDetails { InputTokenCount = 3 }) :
                new TextReasoningContent("changed reasoning");
            changes.Add(new(tokens.Contents[0], RunningContentChangeKind.Replace, 0, contents[0]));
        }
        var formats = owner.ToolBindingRenderCount;
        var visits = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        if (mutation is "reorder-prefix" or "move-after-barrier")
            running.OwnedItems.RestoreCanonicalOccurrence(Metadata() with { Contents = contents },
                tokens with { Contents = occurrences }, ++revision);
        else
            producer.ApplyDeltas(running, new(revision, ++revision,
                [new(tokens.Message, RunningMessageChangeKind.Replace, 0, -1, Metadata(), changes, IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        if (mutation == "leading-result")
        {
            var current = running.OwnedItems.CaptureTokens()[0];
            producer.ApplyDeltas(running, new(revision, ++revision,
                [new(current.Message, RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(current.Contents[1], RunningContentChangeKind.Replace, 1,
                        new FunctionCallContent("prefix-1", "renamed-tool", prefix[1].Arguments))], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
        }
        Assert.Same(slot, Assert.Single(Assert.Single(model.RunningModels).MessageSlots));
        Assert.Same(owner, slot.Model);
        Assert.True(slot.Group is null || owner.CanRetainGroupMembership);
        Assert.Equal(contents.OfType<FunctionCallContent>().Select(call => call.CallId),
            owner.Source.Contents.OfType<FunctionCallContent>().Select(call => call.CallId));
        Assert.Equal(formats, owner.ToolBindingRenderCount);
        Assert.Equal((owner.RenderPasses - renders) * owner.Source.Contents.Count, owner.ContentIndexVisits - visits);
        if (slot.Group is { } group)
        {
            Assert.Equal(count - Math.Max(removed.Length,
                mutation is "usage" or "hidden-reasoning" or "adjacent-result" ||
                    mutation.StartsWith("leading-result", StringComparison.Ordinal) ? 1 : 0),
                group.CallCount);
            Assert.Equal(group.CallCount, owner.GroupedCalls.Count());
        }
        var html = owner.BuildHtml();
        Assert.Contains("first visible narration", html);
        Assert.Contains("last visible narration", html);
        Assert.Contains("complete independent tail payload;", html);
        foreach (var call in contents.OfType<FunctionCallContent>())
            Assert.Contains((string)call.Arguments!["payload"]!, html);
        foreach (var index in removed) Assert.DoesNotContain($"complete prefix payload {index};", html);
        if (mutation == "leading-result")
        {
            Assert.Null(slot.Group);
            Assert.True(html.IndexOf("complete replacement result payload;", StringComparison.Ordinal) <
                html.IndexOf("complete prefix payload 1;", StringComparison.Ordinal));
        }
        output.WriteLine($"PREFIX mutation={mutation}; count={count}; group={slot.Group is not null}; " +
            $"render passes={owner.RenderPasses - renders}; index visits={owner.ContentIndexVisits - visits}");
        if (slot.Group is { } retainedGroup)
        {
            var call = owner.GroupedCalls.Last();
            var index = Array.FindIndex(owner.Source.Contents.ToArray(), content => ReferenceEquals(content, call));
            var current = running.OwnedItems.CaptureTokens()[0];
            if (mutation is "leading-result-inline-remove" or "leading-result-supplemental")
            {
                var beforeRenders = owner.RenderPasses;
                var beforeVisits = owner.ContentIndexVisits;
                var beforeFormats = owner.ToolBindingRenderCount;
                if (mutation == "leading-result-inline-remove")
                    producer.ApplyDeltas(running, new(revision, ++revision,
                        [new(current.Message, RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                            [new(current.Contents[2], RunningContentChangeKind.Remove, 2, null)], IsContentDelta: true)]));
                else history.RemoveAt(0);
                await model.DrainHistoryAsync();
                Assert.Null(slot.Group);
                Assert.Equal((owner.RenderPasses - beforeRenders) * owner.Source.Contents.Count,
                    owner.ContentIndexVisits - beforeVisits);
                Assert.Equal(beforeFormats, owner.ToolBindingRenderCount);
                current = running.OwnedItems.CaptureTokens()[0];
            }
            producer.ApplyDeltas(running, new(revision, ++revision,
                [new(current.Message, RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(current.Contents[index], RunningContentChangeKind.Replace, index,
                        new FunctionCallContent("renamed-prefix", "renamed-tool", call.Arguments))], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
            if (mutation.StartsWith("leading-result", StringComparison.Ordinal))
            {
                Assert.Null(slot.Group);
                var repaired = owner.BuildHtml();
                Assert.True(repaired.IndexOf("complete replacement result payload;", StringComparison.Ordinal) <
                    repaired.IndexOf("complete prefix payload 1;", StringComparison.Ordinal));
                Assert.Contains("renamed-tool", repaired);
            }
            else
            {
                Assert.Same(retainedGroup, slot.Group);
                Assert.Contains("renamed-tool", retainedGroup.BuildHtml("", ""));
                Assert.Equal(owner.GroupedCalls.Count(), retainedGroup.CallCount);
            }
        }

        running.OwnedItems.RestoreCanonicalOccurrence(Metadata() with { Contents = original }, tokens, ++revision);
        await model.DrainHistoryAsync();
        await Append(new FunctionCallContent("following", "write",
            new Dictionary<string, object?> { ["payload"] = "complete following payload;" }));
        Assert.Same(owner, Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model);
        Assert.Contains("complete following payload;", owner.BuildHtml());

        async Task Append(AIContent content)
        {
            var current = running.OwnedItems.CaptureTokens()[0];
            producer.ApplyDeltas(running, new(revision, ++revision,
                [new(current.Message, RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(new(current.LastContent + 1), RunningContentChangeKind.Append, owner.Source.Contents.Count, content)],
                    IsContentDelta: true)]));
            await model.DrainHistoryAsync();
        }
    }

    [AvaloniaTheory]
    [InlineData(1, true)]
    [InlineData(64, true)]
    [InlineData(512, true)]
    [InlineData(1, false)]
    [InlineData(64, false)]
    [InlineData(512, false)]
    public async Task ActualRunning_RetainedFlatPrefixBarrierRemoval_ConsumesTheLinearRunSuffix(
        int count, bool canonicalRestore)
    {
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = "flat-prefix" };
        var calls = Enumerable.Range(0, count * 2).Select(index =>
            new FunctionCallContent($"call-{index}", "read",
                new Dictionary<string, object?> { ["payload"] = $"complete retained call {index};" })).ToArray();
        var runs = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(runs);
        var running = producer.Create(Metadata() with { Contents = calls.Take(count).Cast<AIContent>().ToList() });
        running.AssistantRunId = "flat-prefix";
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => false, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        var owner = slot.Model;
        Assert.IsType<ToolCallGroupHtmlModel>(slot.Group);
        long revision = 0;
        await Append([new TextContent("first visible narration")]);
        await Append(calls.Skip(count).Cast<AIContent>().ToArray());
        await Append([new TextContent("last visible narration")]);
        var tokens = running.OwnedItems.CaptureTokens()[0];
        var restoredContents = owner.Source.Contents.ToArray();
        var formats = owner.ToolBindingRenderCount;
        var visits = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        var replacement = new TextContent(" ");
        if (canonicalRestore)
        {
            var contents = owner.Source.Contents.ToArray();
            contents[count] = replacement;
            running.OwnedItems.RestoreCanonicalOccurrence(Metadata() with { Contents = contents },
                tokens, ++revision);
        }
        else
        {
            producer.ApplyDeltas(running, new(revision, ++revision,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(tokens.Contents[count], RunningContentChangeKind.Replace, count, replacement)],
                    IsContentDelta: true)]));
        }
        await model.DrainHistoryAsync();

        Assert.Same(slot, Assert.Single(Assert.Single(model.RunningModels).MessageSlots));
        Assert.Same(owner, slot.Model);
        Assert.Equal(calls.Select(call => call.CallId), owner.Source.Contents.OfType<FunctionCallContent>()
            .Select(call => call.CallId));
        Assert.Equal(calls.Select(call => call.Arguments!["payload"]), owner.Source.Contents
            .OfType<FunctionCallContent>().Select(call => call.Arguments!["payload"]));
        Assert.Equal(formats, owner.ToolBindingRenderCount);
        Assert.Equal((owner.RenderPasses - renders) * owner.Source.Contents.Count,
            owner.ContentIndexVisits - visits);
        var html = owner.BuildHtml();
        Assert.Contains("last visible narration", html);
        Assert.DoesNotContain("first visible narration", html);
        Assert.Single(Regex.Matches(html, "data-tool-segment-id=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal));
        foreach (var index in Enumerable.Range(0, count * 2))
            Assert.Contains($"complete retained call {index};", html);
        output.WriteLine($"FLAT suffix count={count}; restore={canonicalRestore}; " +
            $"render passes={owner.RenderPasses - renders}; index visits={owner.ContentIndexVisits - visits}");
        producer.ApplyDeltas(running, new(revision, ++revision,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(tokens.Contents[count], RunningContentChangeKind.Remove, count, null)], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        restoredContents[count] = replacement;
        running.OwnedItems.RestoreCanonicalOccurrence(Metadata() with { Contents = restoredContents },
            tokens, ++revision);
        await model.DrainHistoryAsync();
        await Append([new FunctionCallContent("following", "write",
            new Dictionary<string, object?> { ["payload"] = "complete following call;" })]);
        Assert.Same(owner, Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model);
        var appended = owner.BuildHtml();
        Assert.Equal(2, Regex.Matches(appended, "data-tool-segment-id=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("last visible narration", appended);
        Assert.Contains("complete following call;", appended);

        async Task Append(IReadOnlyList<AIContent> contents)
        {
            var start = owner.Source.Contents.Count;
            var last = running.OwnedItems.CaptureTokens()[0].LastContent;
            producer.ApplyDeltas(running, new(revision, ++revision,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    contents.Select((content, index) => new RunningContentDelta(new(last + index + 1),
                        RunningContentChangeKind.Append, start + index, content)).ToArray(), IsContentDelta: true)]));
            await model.DrainHistoryAsync();
        }
    }

    [AvaloniaFact]
    public async Task ActualRunning_CanonicalInlineResultRestoration_RetainsMessageAndCallOwners()
    {
        var runs = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(runs);
        var source = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "restored-result",
            Contents = [new FunctionCallContent("first", "read"), new TextContent("retained narration"),
                new FunctionCallContent("second", "search")],
        };
        var running = producer.Create(source);
        running.AssistantRunId = source.AssistantRunId;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => false, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        var owner = slot.Model;
        var formats = owner.ToolBindingRenderCount;
        var tokens = running.OwnedItems.CaptureTokens()[0];
        var restored = source with
        {
            Contents = [new FunctionCallContent("first", "read"),
                new FunctionResultContent("first", "restored complete result"), source.Contents[1], source.Contents[2]],
        };
        sink.Delivered.Clear();
        running.OwnedItems.RestoreCanonicalOccurrence(restored, tokens with
        {
            Contents = [tokens.Contents[0], new(tokens.LastContent + 1), .. tokens.Contents.Skip(1)],
            LastContent = tokens.LastContent + 1,
        }, running.OwnedItems.Revision + 1);
        await model.DrainHistoryAsync();

        Assert.Same(slot, Assert.Single(Assert.Single(model.RunningModels).MessageSlots));
        Assert.Same(owner, slot.Model);
        Assert.Equal(formats, owner.ToolBindingRenderCount);
        Assert.Contains(sink.Delivered, update => update.Location == ChatOutputUpdateLocation.After &&
            update.Html.Contains("restored complete result", StringComparison.Ordinal));
        Assert.DoesNotContain(sink.Delivered, update => update.Location == ChatOutputUpdateLocation.Replace);
        Assert.Empty(sink.Patches);
        Assert.Empty(sink.Removed);
    }

    [AvaloniaTheory]
    [InlineData("1", "2")]
    [InlineData("{\"nested\":[true,null,\"text\"]}", "{\"nested\":[false,null,\"text\"]}")]
    public async Task ActualRunning_ClonedImmutableJsonSnapshot_ReusesBindingsButPublishesChangedPayload(string initial, string changed)
    {
        AgentChatHistoryItem Message(int index, string payload)
        {
            using var document = JsonDocument.Parse(payload);
            return new()
            {
                Role = ChatRole.Assistant, AssistantRunId = "json-snapshot",
                Contents =
                [
                    new FunctionCallContent($"call-{index}", "tool",
                        new Dictionary<string, object?> { ["argument"] = document.RootElement.Clone() }),
                    new FunctionResultContent($"call-{index}", document.RootElement.Clone()),
                ],
            };
        }
        var runs = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(runs);
        var run = producer.Create(Message(0, initial), Message(1, initial));
        run.AssistantRunId = "json-snapshot";
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel([], runs, () => false, sink);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        var original = Assert.Single(model.RunningModels).MessageSlots.ToArray();
        var formats = original.Sum(slot => slot.Model.ToolBindingRenderCount);
        producer.Update(run, [Message(0, initial), Message(1, initial)]);
        await model.DrainHistoryAsync();
        Assert.Equal(formats, original.Sum(slot => slot.Model.ToolBindingRenderCount));
        for (var index = 0; index < original.Length; index++)
            Assert.Same(original[index], Assert.Single(model.RunningModels).MessageSlots[index]);
        var commands = sink.Commands.Count;
        producer.Update(run, [Message(0, changed), Message(1, initial)]);
        await model.DrainHistoryAsync();
        Assert.Equal(formats, original.Sum(slot => slot.Model.ToolBindingRenderCount));
        var changedCommands = sink.Commands.Skip(commands).ToArray();
        Assert.Equal(2, changedCommands.Count(command => command.ToolPatch is not null));
        Assert.All(changedCommands, command => Assert.StartsWith(original[0].Model.ElementId, command.Path));
        Assert.Contains(changedCommands, command => command.ToolPatch is { } patch &&
            patch == ChatOutputHtmlRenderer.PrepareToolCallPatch(patch.Path[..^5], patch.Revision,
                (FunctionCallContent)original[0].Model.Source.Contents[0], false));
        Assert.Contains(changedCommands, command => command.ToolPatch is { } patch &&
            patch == ChatOutputHtmlRenderer.PrepareToolResultPatch(patch.Path[..^7], patch.Revision,
                (FunctionResultContent)original[0].Model.Source.Contents[1]));
        Assert.DoesNotContain(changedCommands, command => command.Location == ChatOutputUpdateLocation.Replace);
        Assert.Same(original[0], Assert.Single(model.RunningModels).MessageSlots[0]);
        Assert.Same(original[1], Assert.Single(model.RunningModels).MessageSlots[1]);
        Assert.Equal(changed, ((JsonElement)original[0].Model.Source.Contents.OfType<FunctionResultContent>().Single().Result!).GetRawText());
    }

    [AvaloniaFact]
    public async Task ActualRunning_GeneralCallDeletionThenAppend_DoesNotReuseRetiredOrLiveAddresses()
    {
        FunctionCallContent Call(int index) => new($"call-{index}", "tool",
            new Dictionary<string, object?> { ["payload"] = $"retained indexed call {index};" });
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = "deleted-prefix",
            Contents = [Call(0), Call(1), Call(2), Call(3)] },
            new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = "deleted-prefix", Contents = [Call(4)] });
        run.AssistantRunId = "deleted-prefix";
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(model.RunningModels).MessageSlots[0];
        var group = Assert.IsType<ToolCallGroupHtmlModel>(slot.Group);
        var retired = ChatOutputHtmlRenderer.ContentId(slot.Model.ElementId, 1);
        manager.ApplyDeltas(run, new(0, 1, [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
            [new(new(2), RunningContentChangeKind.Remove, 1, null)], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        Assert.Same(group, slot.Group);
        sink.Delivered.Clear();
        manager.ApplyDeltas(run, new(1, 2, [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
            [new(new(5), RunningContentChangeKind.Append, 3, Call(5))], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        Assert.Same(group, slot.Group);
        Assert.Equal(5, group.CallCount);
        var html = slot.Model.BuildGroupedMemberHtml();
        var ids = Regex.Matches(html, "\\bid=\"([^\"]+)\"").Select(match => match.Groups[1].Value).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.DoesNotContain(retired, ids);
        Assert.Equal(4, Regex.Matches(html, "class=\"chat-tool-call\"").Count);
        Assert.Contains("retained indexed call 0;", html);
        Assert.Contains("retained indexed call 2;", html);
        Assert.Contains("retained indexed call 3;", html);
        Assert.Contains("retained indexed call 5;", html);
        Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("retained indexed call 0;") ||
            update.Html.Contains("retained indexed call 2;") || update.Html.Contains("retained indexed call 3;"));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualRunning_GeneralContentMutation_RetainsUnchangedCallsAcrossEarlierNarration(bool tagged)
    {
        var runId = tagged ? "general-content-run" : null;
        FunctionCallContent Call(int index) => new($"call-{index}", $"tool-{index}",
            new Dictionary<string, object?> { ["payload"] = $"unchanged generic argument {index};" });
        AgentChatHistoryItem Message(params AIContent[] contents) => new()
        {
            Role = ChatRole.Assistant, AssistantRunId = runId, Contents = contents,
        };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Message(Call(0), Call(1), Call(2), Call(3), Call(4)),
            Message(Call(5)), Message(Call(6)));
        run.AssistantRunId = runId;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slots = Assert.Single(model.RunningModels).MessageSlots.ToArray();
        var owners = slots.Select(slot => slot.Model).ToArray();
        var group = Assert.IsType<ToolCallGroupHtmlModel>(slots[0].Group);
        var renders = owners.Select(owner => owner.ToolBindingRenderCount).ToArray();
        sink.Delivered.Clear();
        sink.Removed.Clear();
        manager.ApplyDeltas(run, new(0, 1,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                [new(new(3), RunningContentChangeKind.Replace, 2, new TextContent("earlier-member narration;")),
                 new(new(4), RunningContentChangeKind.Remove, 3, null)], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        Assert.Null(slots[0].Group);
        Assert.Same(group, slots[1].Group);
        Assert.Same(group, slots[2].Group);
        Assert.Equal(2, group.CallCount);
        Assert.Equal(["tool-5", "tool-6"], group.PendingToolNames);
        Assert.DoesNotContain(group.GroupId, sink.Removed);
        Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("unchanged generic argument", StringComparison.Ordinal));
        for (var index = 0; index < owners.Length; index++)
            Assert.Equal(renders[index], owners[index].ToolBindingRenderCount);
        sink.Delivered.Clear();
        manager.ApplyDeltas(run, new(1, 2,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                [new(new(3), RunningContentChangeKind.Remove, 2, null),
                 new(new(2), RunningContentChangeKind.Replace, 1, new FunctionResultContent("unmatched", "standalone result;")),
                 new(new(6), RunningContentChangeKind.Append, 3, Call(7))], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        Assert.Null(slots[0].Group);
        Assert.Same(group, slots[1].Group);
        Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("unchanged generic argument 0;") ||
            update.Html.Contains("unchanged generic argument 4;") || update.Html.Contains("unchanged generic argument 5;") ||
            update.Html.Contains("unchanged generic argument 6;"));
        Assert.Equal(renders[0] + 1, owners[0].ToolBindingRenderCount);
        var replay = owners[0].BuildHtml();
        Assert.Contains("unchanged generic argument 0;", replay);
        Assert.Contains("unchanged generic argument 4;", replay);
        Assert.Contains("unchanged generic argument 7;", replay);
        Assert.Contains("standalone result;", replay);
        Assert.DoesNotContain("unchanged generic argument 1;", replay);
        Assert.DoesNotContain("unchanged generic argument 2;", replay);
        Assert.DoesNotContain("unchanged generic argument 3;", replay);
        Assert.DoesNotContain("earlier-member narration;", replay);
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ActualRunning_InsertedCallResultBatch_RetainsExistingGroupAndPayloads(bool tagged, bool before)
    {
        var runId = tagged ? "inserted-batch-run" : null;
        AgentChatHistoryItem Call(int index) => new() { Role = ChatRole.Assistant, AssistantRunId = runId,
            Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}",
                new Dictionary<string, object?> { ["payload"] = $"original batch argument {index};" })] };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Call(0), Call(1), Call(2), Call(3),
            new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("unaffected boundary;")] },
            Call(4), Call(5));
        run.AssistantRunId = runId;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slots = Assert.Single(model.RunningModels).MessageSlots;
        var original = slots.ToArray();
        var group = Assert.IsType<ToolCallGroupHtmlModel>(original[0].Group);
        var untouched = Assert.IsType<ToolCallGroupHtmlModel>(original[5].Group);
        var passes = original.Select(slot => slot.Model.RenderPasses).ToArray();
        var renders = original.Select(slot => slot.Model.ToolBindingRenderCount).ToArray();
        sink.Delivered.Clear();
        sink.Removed.Clear();
        var index = before ? 0 : 2;
        manager.ApplyDeltas(run, new(0, 1,
            [new(new(8), RunningMessageChangeKind.Append, index, -1, Call(6), []),
             new(new(9), RunningMessageChangeKind.Append, index + 1, -1,
                new AgentChatHistoryItem { Role = ChatRole.Tool, AssistantRunId = runId,
                    Contents = [new FunctionResultContent("call-6", "inserted result;")] }, [])]));
        await model.DrainHistoryAsync();
        Assert.Same(group, slots[index].Group);
        Assert.False(slots[index + 1].HasDomElement);
        Assert.Equal(5, group.CallCount);
        Assert.Equal(slots.Where(slot => ReferenceEquals(slot.Group, group)).Select(slot => slot.Model), group.Members);
        Assert.Equal(before ? ["tool-6", "tool-0", "tool-1", "tool-2", "tool-3"] :
            ["tool-0", "tool-1", "tool-6", "tool-2", "tool-3"], group.DistinctToolNames);
        Assert.Equal(["tool-0", "tool-1", "tool-2", "tool-3"], group.PendingToolNames);
        Assert.Same(untouched, original[5].Group);
        Assert.DoesNotContain(group.GroupId, sink.Removed);
        Assert.DoesNotContain(untouched.GroupId, sink.Removed);
        Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("original batch argument 0;") ||
            update.Html.Contains("original batch argument 1;") || update.Html.Contains("original batch argument 2;") ||
            update.Html.Contains("original batch argument 3;") || update.Html.Contains("original batch argument 4;") ||
            update.Html.Contains("original batch argument 5;"));
        Assert.Contains(sink.Delivered, update => update.Html.Contains("original batch argument 6;"));
        for (var originalIndex = 0; originalIndex < original.Length; originalIndex++)
        {
            Assert.Contains(original[originalIndex], slots);
            Assert.Equal(passes[originalIndex], original[originalIndex].Model.RenderPasses);
            Assert.Equal(renders[originalIndex], original[originalIndex].Model.ToolBindingRenderCount);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualRunning_InsertedNarrationBoundary_RetainsSplitAndMergedCallOwners(bool tagged)
    {
        var runId = tagged ? "inserted-boundary-run" : null;
        AgentChatHistoryItem Call(int index) => new() { Role = ChatRole.Assistant, AssistantRunId = runId,
            Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}",
                new Dictionary<string, object?> { ["payload"] = $"original boundary argument {index};" })] };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Call(0), Call(1), Call(2), Call(3),
            new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("unaffected boundary;")] },
            Call(4), Call(5));
        run.AssistantRunId = runId;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slots = Assert.Single(model.RunningModels).MessageSlots;
        var original = slots.ToArray();
        var group = Assert.IsType<ToolCallGroupHtmlModel>(original[0].Group);
        var untouched = Assert.IsType<ToolCallGroupHtmlModel>(original[5].Group);
        var passes = original.Select(slot => slot.Model.RenderPasses).ToArray();
        var renders = original.Select(slot => slot.Model.ToolBindingRenderCount).ToArray();
        for (var step = 0; step < 4; step++)
        {
            sink.Delivered.Clear();
            sink.Removed.Clear();
            sink.Moves.Clear();
            var inserted = step % 2 == 0;
            var occurrence = 8 + step / 2;
            var change = inserted
                ? new RunningMessageDelta(new(occurrence), RunningMessageChangeKind.Append, 2, -1,
                    new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = runId,
                        Contents = [new TextContent("inserted chronological narration;")] }, [])
                : new RunningMessageDelta(new(occurrence), RunningMessageChangeKind.Remove, 2, -1, null, []);
            manager.ApplyDeltas(run, new(step, step + 1, [change]));
            await model.DrainHistoryAsync();
            Assert.Same(group, original[0].Group);
            Assert.Same(group, original[1].Group);
            Assert.Same(untouched, original[5].Group);
            Assert.Equal(inserted ? 2 : 4, group.CallCount);
            if (inserted)
                Assert.NotSame(group, Assert.IsType<ToolCallGroupHtmlModel>(original[2].Group));
            else Assert.Same(group, original[2].Group);
            Assert.DoesNotContain(group.GroupId, sink.Removed);
            Assert.DoesNotContain(untouched.GroupId, sink.Removed);
            Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("original boundary argument", StringComparison.Ordinal));
            Assert.NotEmpty(sink.Moves);
            for (var index = 0; index < original.Length; index++)
            {
                Assert.Contains(original[index], slots);
                Assert.Equal(passes[index], original[index].Model.RenderPasses);
                Assert.Equal(renders[index], original[index].Model.ToolBindingRenderCount);
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ActualRunning_MessageReorder_RetainsChronologicalToolOwners(bool tagged, bool within)
    {
        var runId = tagged ? "reorder-run" : null;
        AgentChatHistoryItem Call(int index) => new() { Role = ChatRole.Assistant, AssistantRunId = runId,
            Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}",
                new Dictionary<string, object?> { ["payload"] = $"retained argument {index};" })] };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Call(0), Call(1), Call(2),
            new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = runId,
                Contents = [new TextContent("chronological narration;")] },
            Call(3), Call(4), new AgentChatHistoryItem { Role = ChatRole.User,
                Contents = [new TextContent("unaffected boundary;")] }, Call(5), Call(6));
        run.AssistantRunId = runId;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var running = Assert.Single(model.RunningModels);
        var original = running.MessageSlots.ToArray();
        var first = Assert.IsType<ToolCallGroupHtmlModel>(original[0].Group);
        var second = Assert.IsType<ToolCallGroupHtmlModel>(original[4].Group);
        var untouched = Assert.IsType<ToolCallGroupHtmlModel>(original[7].Group);
        var passes = original.Select(slot => slot.Model.RenderPasses).ToArray();
        var renders = original.Select(slot => slot.Model.ToolBindingRenderCount).ToArray();
        for (var step = 0; step < 4; step++)
        {
            sink.Delivered.Clear();
            sink.Removed.Clear();
            sink.Moves.Clear();
            var away = step % 2 == 0;
            var oldIndex = within ? (away ? 0 : 2) : (away ? 2 : 5);
            var newIndex = within ? (away ? 2 : 0) : (away ? 5 : 2);
            manager.ApplyDeltas(run, new(step, step + 1,
                [new(new(within ? 1 : 3), RunningMessageChangeKind.Move, newIndex, oldIndex, null, [])]));
            await model.DrainHistoryAsync();
            Assert.Same(first, original[1].Group);
            Assert.Same(second, original[4].Group);
            Assert.Same(untouched, original[7].Group);
            Assert.Equal(within || !away ? 3 : 2, first.CallCount);
            Assert.Equal(!within && away ? 3 : 2, second.CallCount);
            Assert.Equal(running.MessageSlots.Where(slot => ReferenceEquals(slot.Group, first)).Select(slot => slot.Model),
                first.Members);
            Assert.Equal(running.MessageSlots.Where(slot => ReferenceEquals(slot.Group, second)).Select(slot => slot.Model),
                second.Members);
            Assert.Empty(sink.Removed);
            Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("retained argument", StringComparison.Ordinal));
            Assert.NotEmpty(sink.Moves);
            for (var index = 0; index < original.Length; index++)
            {
                Assert.Contains(original[index], running.MessageSlots);
                Assert.Equal(passes[index], original[index].Model.RenderPasses);
                Assert.Equal(renders[index], original[index].Model.ToolBindingRenderCount);
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(64)]
    [InlineData(128)]
    public async Task ActualRunning_FlatCallAfterInlineResult_RetainsPrefixAndUsesContentPositions(int count)
    {
        const string runId = "flat-after-inline";
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = runId,
            Contents = Enumerable.Range(0, count).Select(index => (AIContent)new FunctionCallContent(
                $"call-{index}", "tool", new Dictionary<string, object?> { ["payload"] = $"original-{index};" })).ToArray() });
        run.AssistantRunId = runId;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        var group = Assert.IsType<ToolCallGroupHtmlModel>(slot.Group);
        var passes = slot.Model.RenderPasses;
        var renders = slot.Model.ToolBindingRenderCount;
        var visits = slot.Model.ContentIndexVisits;
        var token = count + 1L;
        var contentIndex = count;
        for (var step = 0; step < count; step++)
        {
            sink.Delivered.Clear();
            sink.Removed.Clear();
            manager.ApplyDeltas(run, new(step * 2, step * 2 + 1,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                    [new(new(token++), RunningContentChangeKind.Append, contentIndex++,
                        new FunctionResultContent($"call-{count + step - 1}", $"result-{step};"))], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
            Assert.Same(group, slot.Group);
            manager.ApplyDeltas(run, new(step * 2 + 1, step * 2 + 2,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                    [new(new(token++), RunningContentChangeKind.Append, contentIndex++,
                        new FunctionCallContent($"call-{count + step}", "tool",
                            new Dictionary<string, object?> { ["payload"] = $"new-{step};" }))], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
            Assert.Same(group, slot.Group);
            Assert.Equal(count + step + 1, group.CallCount);
            Assert.Equal(["tool"], group.PendingToolNames);
            Assert.Equal(passes, slot.Model.RenderPasses);
            Assert.Equal(renders + step + 1, slot.Model.ToolBindingRenderCount);
            Assert.Empty(sink.Removed);
            Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("original-", StringComparison.Ordinal));
        }
        Assert.Equal(visits + 2 * count, slot.Model.ContentIndexVisits);
        var replay = slot.Model.BuildGroupedMemberHtml();
        Assert.Equal(2 * count, Regex.Matches(replay, "class=\"chat-tool-call\"").Count);
        Assert.Equal(count, Regex.Matches(replay, "class=\"chat-tool-result\"").Count);
        for (var index = 0; index < count; index++)
            Assert.Contains($"result-{index};", replay);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualRunning_ResultAdmissionBoundary_SplitsAndMergesRetainedGroups(bool tagged)
    {
        var runId = tagged ? "admission-run" : null;
        AgentChatHistoryItem Call(int index) => new() { Role = ChatRole.Assistant, AssistantRunId = runId,
            Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}",
                new Dictionary<string, object?> { ["payload"] = $"original argument {index};" })] };
        AgentChatHistoryItem Result(string id, string value) => new() { Role = ChatRole.Tool, AssistantRunId = runId,
            Contents = [new FunctionResultContent(id, value)] };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Call(0));
        run.AssistantRunId = runId;
        run.Items.Add(Call(1));
        run.Items.Add(Result("call-1", "result-one;"));
        run.Items.Add(Result("call-0", "result-zero;"));
        run.Items.Add(Call(2));
        run.Items.Add(Call(3));
        run.Items.Add(Result("call-3", "result-three;"));
        run.Items.Add(new() { Role = ChatRole.User, Contents = [new TextContent("unaffected boundary;")] });
        run.Items.Add(Call(4));
        run.Items.Add(Call(5));
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var running = Assert.Single(model.RunningModels);
        var slots = running.MessageSlots.ToArray();
        var group = Assert.IsType<ToolCallGroupHtmlModel>(slots[0].Group);
        var untouched = Assert.IsType<ToolCallGroupHtmlModel>(slots[8].Group);
        var owners = slots.Where(slot => slot.Model.Source.Contents.Any(content => content is FunctionCallContent))
            .Select(slot => slot.Model).ToArray();
        var passes = owners.Select(owner => owner.RenderPasses).ToArray();
        var renders = owners.Select(owner => owner.ToolBindingRenderCount).ToArray();
        for (var step = 0; step < 4; step++)
        {
            sink.Delivered.Clear();
            sink.Removed.Clear();
            sink.Moves.Clear();
            var away = step % 2 == 0;
            manager.ApplyDeltas(run, new(step, step + 1,
                [new(new(2), RunningMessageChangeKind.Replace, 1, -1, null,
                    [new(new(1), RunningContentChangeKind.Replace, 0,
                        new FunctionCallContent(away ? "other" : "call-1", "tool-1"))], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
            Assert.Equal(away, slots[2].HasDomElement);
            Assert.Equal(away, slots[3].HasDomElement);
            Assert.False(slots[6].HasDomElement);
            Assert.Same(group, slots[0].Group);
            Assert.Same(group, slots[1].Group);
            Assert.Equal(away ? 2 : 4, group.MemberCount);
            Assert.Equal(away ? ["tool-0", "tool-1"] : ["tool-0", "tool-1", "tool-2", "tool-3"],
                group.DistinctToolNames);
            Assert.Equal(away ? ["tool-0", "tool-1"] : ["tool-2"], group.PendingToolNames);
            if (away) Assert.NotSame(group, Assert.IsType<ToolCallGroupHtmlModel>(slots[4].Group));
            else Assert.Same(group, slots[4].Group);
            Assert.Same(untouched, slots[8].Group);
            Assert.DoesNotContain(group.GroupId, sink.Removed);
            Assert.DoesNotContain(untouched.GroupId, sink.Removed);
            Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("original argument"));
            for (var index = 0; index < owners.Length; index++)
            {
                Assert.Equal(passes[index], owners[index].RenderPasses);
                Assert.Equal(renders[index], owners[index].ToolBindingRenderCount);
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualRunning_ContentKindReuse_DoesNotPatchRetiredCallTarget(bool changedId)
    {
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents =
            [new TextContent("visible prefix;"), new FunctionCallContent("call", "removed-name"),
                new FunctionCallContent("survivor", "survivor-name")] });
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        manager.ApplyDeltas(run, new(0, 1,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                [new(new(2), RunningContentChangeKind.Replace, 1, new TextContent("replacement narration;"))],
                IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        sink.Delivered.Clear();
        sink.Patches.Clear();
        manager.ApplyDeltas(run, new(1, 2,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                [new(new(2), RunningContentChangeKind.Replace, 1,
                    new FunctionCallContent(changedId ? "other" : "call", "regrown-kind-name"))],
                IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        Assert.Empty(sink.Patches);
        Assert.Contains(sink.Delivered, update => update.Html.Contains("regrown-kind-name"));
        Assert.True(Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model.HasCallWithId(
            changedId ? "other" : "call"));
    }

    [AvaloniaTheory]
    [InlineData(64, false)]
    [InlineData(128, false)]
    [InlineData(64, true)]
    [InlineData(128, true)]
    public async Task ActualRunning_ChangedCallCorrelation_RestoresIndexedGlobalPredecessor(int count, bool tail)
    {
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        AgentChatHistoryItem Message(int index) => new() { Role = ChatRole.Assistant, AssistantRunId = "run",
            Contents = [new FunctionCallContent("shared", $"tool-{index}",
                new Dictionary<string, object?> { ["payload"] = $"original argument {index};" })] };
        var run = manager.Create(Message(0));
        run.AssistantRunId = "run";
        for (var index = 0; index < count; index++)
        {
            if (index != 0) run.Items.Add(Message(index));
            run.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run",
                Contents = [new FunctionResultContent("shared", $"result-{index};")] });
        }
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var running = Assert.Single(model.RunningModels);
        var owners = running.MessageSlots.Where(slot => slot.Model.HasCallWithId("shared")).Select(slot => slot.Model).ToArray();
        var passes = owners.Select(owner => owner.RenderPasses).ToArray();
        var renders = owners.Select(owner => owner.ToolBindingRenderCount).ToArray();
        var group = Assert.IsType<ToolCallGroupHtmlModel>(running.MessageSlots[0].Group);
        var work = running.RemovalRepairVisits + group.PendingMetadataVisits + group.NameRepairVisits;
        var changed = tail ? count - 1 : count / 2;
        for (var step = 0; step < count; step++)
        {
            sink.Delivered.Clear();
            sink.Patches.Clear();
            var away = step % 2 == 0;
            var call = new FunctionCallContent(away ? "other" : "shared", $"tool-{changed}",
                new Dictionary<string, object?> { ["payload"] = "corrected last argument;" });
            manager.ApplyDeltas(run, new(step, step + 1,
                [new(new(changed * 2 + 1), RunningMessageChangeKind.Replace, changed * 2, -1, null,
                    [new(new(1), RunningContentChangeKind.Replace, 0, call)], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
            Assert.Same(group, running.MessageSlots[0].Group);
            Assert.All(running.MessageSlots.Where(slot => slot.Model.Source.Role == ChatRole.Tool),
                slot => Assert.False(slot.HasDomElement));
            Assert.Equal(away, owners[changed].HasCallWithId("other"));
            Assert.Equal(!away, owners[changed].HasCallWithId("shared"));
            Assert.Equal(away ? [$"tool-{changed}"] : Array.Empty<string>(), group.PendingToolNames);
            var precedingId = ChatOutputHtmlRenderer.ContentId(owners[changed - 1].ElementId, 0) + "-result";
            Assert.Contains(sink.Patches, patch => patch.Path == precedingId &&
                patch.BodyHtml.Contains($"result-{(away ? changed : changed - 1)};"));
            Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("original argument"));
            for (var index = 0; index < count; index++)
            {
                Assert.Equal(passes[index], owners[index].RenderPasses);
                Assert.Equal(renders[index], owners[index].ToolBindingRenderCount);
            }
        }
        var metadata = running.RemovalRepairVisits + group.PendingMetadataVisits + group.NameRepairVisits - work;
        Assert.True(metadata <= count * 32L, $"Ownership metadata work {metadata} exceeded the changed-range bound.");
    }

    [AvaloniaTheory]
    [InlineData(64)]
    [InlineData(128)]
    public async Task ActualRunning_ChangedCallCorrelation_RepairsOccurrenceAdjacentInlineEligibility(int count)
    {
        var contents = new List<AIContent>();
        for (var index = 0; index < count; index++)
        {
            contents.Add(new FunctionCallContent($"call-{index}", $"tool-{index}",
                new Dictionary<string, object?> { ["payload"] = $"original argument {index};" }));
            contents.Add(new FunctionResultContent($"call-{index}", $"inline-{index};"));
        }
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = contents });
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var owner = Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model;
        var passes = owner.RenderPasses;
        var renders = owner.ToolBindingRenderCount;
        var running = Assert.Single(model.RunningModels);
        var work = running.RemovalRepairVisits;
        var bindingPositions = owner.ResultPositionVisits;
        for (var step = 0; step < count; step++)
        {
            sink.Delivered.Clear();
            sink.Patches.Clear();
            var away = step % 2 == 0;
            manager.ApplyDeltas(run, new(step, step + 1,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                    [new(new(1), RunningContentChangeKind.Replace, 0,
                        new FunctionCallContent(away ? "call-1" : "call-0", "tool-0"))], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
            Assert.Equal(!away, owner.HasCallWithId("call-0"));
            Assert.Equal(passes, owner.RenderPasses);
            Assert.Equal(renders, owner.ToolBindingRenderCount);
            Assert.Contains(sink.Patches, patch => patch.Path == owner.ElementId + "-tool-token-1-result" &&
                patch.BodyHtml.Contains(away ? "inline-1;" : "inline-0;"));
            Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("original argument"));
            if (away) Assert.Contains(sink.Delivered, update => update.Html.Contains("inline-0;"));
        }
        Assert.True(running.RemovalRepairVisits - work <= count * 32L,
            $"Transformer inline correlation metadata work {running.RemovalRepairVisits - work} exceeded the changed-range bound.");
        Assert.True(owner.ResultPositionVisits - bindingPositions <= count * 32L,
            $"Indexed binding position probes/edits {owner.ResultPositionVisits - bindingPositions} exceeded the changed-range bound.");
        output.WriteLine($"Inline correlation indexed binding position probes/edits: {owner.ResultPositionVisits - bindingPositions}.");
    }

    [AvaloniaFact]
    public async Task ActualRunning_WholeGroupRangeRemoval_RetainsSeparatedSuffixGroup()
    {
        AgentChatHistoryItem Message(int index) => new() { Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}",
                new Dictionary<string, object?> { ["payload"] = $"original argument {index};" })] };
        var runs = new AgentChatRunningItemCollection();
        var run = new AgentRunningItems(runs).Create(Message(0));
        run.Items.Add(Message(1));
        run.Items.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("group boundary;")] });
        run.Items.Add(Message(2));
        run.Items.Add(Message(3));
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slots = Assert.Single(model.RunningModels).MessageSlots;
        var removedGroup = Assert.IsType<ToolCallGroupHtmlModel>(slots[0].Group);
        var suffixGroup = Assert.IsType<ToolCallGroupHtmlModel>(slots[^1].Group);
        var suffixOwners = slots.Skip(3).Select(slot => slot.Model).ToArray();
        var passes = suffixOwners.Select(owner => owner.RenderPasses).ToArray();
        var renders = suffixOwners.Select(owner => owner.ToolBindingRenderCount).ToArray();
        sink.Delivered.Clear();
        sink.Removed.Clear();
        run.OwnedItems.Apply(new(System.Collections.Specialized.NotifyCollectionChangedAction.Remove,
            run.Items.Take(2).ToArray(), 0), []);
        await model.DrainHistoryAsync();
        slots = Assert.Single(model.RunningModels).MessageSlots;
        Assert.Equal(3, slots.Count);
        Assert.Contains(removedGroup.GroupId, sink.Removed);
        Assert.DoesNotContain(suffixGroup.GroupId, sink.Removed);
        Assert.All(slots.Skip(1), slot => Assert.Same(suffixGroup, slot.Group));
        for (var index = 0; index < suffixOwners.Length; index++)
        {
            Assert.Same(suffixOwners[index], slots[index + 1].Model);
            Assert.Equal(passes[index], suffixOwners[index].RenderPasses);
            Assert.Equal(renders[index], suffixOwners[index].ToolBindingRenderCount);
        }
        Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("original argument"));
    }

    [AvaloniaFact]
    public async Task ActualRunning_RenameThenPromotion_RetiresOnlyDiscardedSegmentCallbacks()
    {
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents =
            [new FunctionCallContent("first", "read"), new FunctionCallContent("second", "write")] });
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var owner = Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model;
        var passes = owner.RenderPasses;
        var renders = owner.ToolBindingRenderCount;
        sink.Delivered.Clear();
        using (AgentChatProjectionBatch.Begin())
        {
            manager.ApplyDeltas(run, new(0, 1,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, null,
                    [new(new(1), RunningContentChangeKind.Replace, 0, new FunctionCallContent("first", "renamed"))],
                    IsContentDelta: true)]));
            manager.ApplyDeltas(run, new(1, 2,
                [new(new(2), RunningMessageChangeKind.Append, 1, -1,
                    new AgentChatHistoryItem { Role = ChatRole.Assistant },
                    [new(new(1), RunningContentChangeKind.Append, 0, new FunctionCallContent("third", "search"))],
                    IsContentDelta: true)]));
        }
        await model.DrainHistoryAsync();
        var group = Assert.IsType<ToolCallGroupHtmlModel>(Assert.Single(model.RunningModels).MessageSlots[0].Group);
        Assert.Equal(["renamed", "write", "search"], group.DistinctToolNames);
        Assert.DoesNotContain(sink.Delivered, update => update.Path ==
            ChatOutputHtmlRenderer.ToolGroupSummaryId(ChatOutputHtmlRenderer.ContentId(owner.ElementId, 0) + "-aggregate"));
        Assert.Equal(passes, owner.RenderPasses);
        Assert.Equal(renders, owner.ToolBindingRenderCount);
        Assert.Equal(2, sink.Moves.Count);
    }

    [AvaloniaTheory]
    [InlineData(64, false, false)]
    [InlineData(128, false, false)]
    [InlineData(64, true, false)]
    [InlineData(128, true, false)]
    [InlineData(64, false, true)]
    [InlineData(128, false, true)]
    [InlineData(64, true, true)]
    [InlineData(128, true, true)]
    public async Task ActualRunning_MemberRemovalAndSingletonTransitions_KeepSurvivorBindings(int count, bool tagged, bool range)
    {
        AgentChatHistoryItem Message(int index) => new() { Role = ChatRole.Assistant,
            AssistantRunId = tagged ? "run" : null, Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}",
                new Dictionary<string, object?> { ["payload"] = $"original argument {index:D4};" })] };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Message(0));
        run.AssistantRunId = tagged ? "run" : null;
        for (var index = 1; index < count; index++) run.Items.Add(Message(index));
        run.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = run.AssistantRunId,
            Contents = [new FunctionResultContent("call-0", "retained original result;")] });
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slots = Assert.Single(model.RunningModels).MessageSlots;
        var owners = slots.Take(count).Select(slot => slot.Model).ToArray();
        var passes = owners.Select(owner => owner.RenderPasses).ToArray();
        var tools = owners.Select(owner => owner.ToolBindingRenderCount).ToArray();
        var group = Assert.IsType<ToolCallGroupHtmlModel>(slots[0].Group);
        sink.Delivered.Clear();
        sink.Moves.Clear();
        var step = 0;
        while (run.Items.Count > 2)
        {
            var remaining = run.Items.Count - 1;
            var removedCount = range ? Math.Min(3, remaining - 1) : 1;
            var index = step++ % 2 == 0 ? remaining - removedCount : Math.Max(1, (remaining - removedCount) / 2);
            if (range)
                run.OwnedItems.Apply(new(System.Collections.Specialized.NotifyCollectionChangedAction.Remove,
                    run.Items.Skip(index).Take(removedCount).ToArray(), index), []);
            else run.Items.RemoveAt(index);
            await model.DrainHistoryAsync();
            slots = Assert.Single(model.RunningModels).MessageSlots;
            Assert.Same(owners[0], slots[0].Model);
            Assert.All(sink.Delivered, update =>
            {
                Assert.DoesNotContain("original argument", update.Html);
                Assert.DoesNotContain("retained original result;", update.Html);
            });
            foreach (var slot in slots.Where(slot => slot.Model.Source.Contents[0] is FunctionCallContent))
            {
                var original = Array.IndexOf(owners, slot.Model);
                Assert.True(original >= 0);
                Assert.Equal(passes[original], slot.Model.RenderPasses);
                Assert.Equal(tools[original], slot.Model.ToolBindingRenderCount);
            }
            if (tagged || remaining - removedCount > 1)
            {
                Assert.Same(group, slots[0].Group);
                Assert.Equal(remaining - removedCount, group.CallCount);
            }
            else Assert.Null(slots[0].Group);
            sink.Delivered.Clear();
        }
        run.Items.Add(Message(count));
        await model.DrainHistoryAsync();
        slots = Assert.Single(model.RunningModels).MessageSlots;
        Assert.Same(owners[0], slots[0].Model);
        Assert.Same(slots[0].Group, slots[^1].Group);
        Assert.Equal(2, Assert.IsType<ToolCallGroupHtmlModel>(slots[0].Group).CallCount);
        Assert.Equal(passes[0], owners[0].RenderPasses);
        Assert.Equal(tools[0], owners[0].ToolBindingRenderCount);
        Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("original argument 0000;") ||
            update.Html.Contains("retained original result;"));
        Assert.Equal(tagged ? 0 : 2, sink.Moves.Count);
        Assert.Equal(["tool-0", $"tool-{count}"], slots[0].Group!.DistinctToolNames);
    }

    [AvaloniaFact]
    public async Task ActualRunning_SupplementalClaimAndRetirement_ReconcileIneligibleInlineVisibilityWithoutReplay()
    {
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents =
            [new FunctionCallContent("call", "read"), new TextContent("visible barrier;"),
                new FunctionResultContent("call", "unclaimed standalone;")] });
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var owner = Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model;
        var renders = owner.RenderPasses;
        run.Items.Add(new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent("call", "supplemental winner;")] });
        await model.DrainHistoryAsync();
        Assert.Contains("supplemental winner;", owner.BuildHtml());
        Assert.DoesNotContain("unclaimed standalone;", owner.BuildHtml());
        run.Items.RemoveAt(1);
        await model.DrainHistoryAsync();
        var replay = owner.BuildHtml();
        Assert.DoesNotContain("supplemental winner;", replay);
        Assert.True(replay.IndexOf("visible barrier;", StringComparison.Ordinal) <
            replay.IndexOf("unclaimed standalone;", StringComparison.Ordinal));
        Assert.Same(owner, Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model);
        Assert.Equal(renders, owner.RenderPasses);
    }

    [AvaloniaTheory]
    [InlineData(64, false)]
    [InlineData(128, false)]
    [InlineData(64, true)]
    [InlineData(128, true)]
    public async Task ActualRunning_ResultCorrelationCycles_RetainToolsAndOnlyRenderAffectedCohort(int count, bool flat)
    {
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = "run" };
        var contents = Enumerable.Range(0, count).Select(index => (AIContent)new FunctionCallContent(
            $"call-{index}", "read", new Dictionary<string, object?> { ["payload"] = $"retained original {index:D4};" })).ToList();
        if (!flat)
        {
            contents.Insert(0, new TextContent("retained prose;"));
            contents.Add(new FunctionResultContent($"call-{count - 1}", "initial winner;"));
        }
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents = contents });
        run.AssistantRunId = "run";
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        var owner = slot.Model;
        var group = slot.Group;
        var token = new ContentOccurrence(count + (flat ? 1 : 2));
        var resultIndex = count + (flat ? 0 : 1);
        long revision = 0;
        if (flat)
        {
            manager.ApplyDeltas(run, new(revision, ++revision,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(token, RunningContentChangeKind.Append, resultIndex,
                        new FunctionResultContent($"call-{count - 1}", "initial winner;"))], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
        }
        var passes = owner.RenderPasses;
        var tools = owner.ToolBindingRenderCount;
        var visits = owner.ContentIndexVisits;
        var claims = owner.ResultClaimVisits;
        var positions = owner.ResultPositionVisits;
        var eligibility = owner.ResultEligibilityVisits;
        sink.Delivered.Clear();
        sink.Patches.Clear();
        for (var index = 0; index < count; index++)
        {
            Replace($"unmatched-{index}", $"complete standalone {index:D4};");
            await model.DrainHistoryAsync();
            Assert.Contains(sink.Delivered, update => update.Html.Contains($"complete standalone {index:D4};"));
            Assert.All(sink.Delivered, update => Assert.DoesNotContain("retained original", update.Html));
            sink.Delivered.Clear();
            Replace($"call-{count - 1}", $"complete winner {index:D4};");
            await model.DrainHistoryAsync();
            Assert.Same(owner, Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model);
            Assert.Same(group, slot.Group);
            Assert.All(sink.Delivered, update => Assert.DoesNotContain("retained original", update.Html));
            Assert.Empty(sink.Moves);
            sink.Delivered.Clear();
        }
        Assert.Equal(passes, owner.RenderPasses);
        Assert.Equal(tools, owner.ToolBindingRenderCount);
        Assert.Equal(visits, owner.ContentIndexVisits);
        Assert.InRange(owner.ResultClaimVisits - claims, count * 2, count * 4);
        Assert.InRange(owner.ResultPositionVisits - positions, count * 2, count * (flat ? 16 : 6));
        Assert.Equal(eligibility, owner.ResultEligibilityVisits);
        var replay = flat ? owner.BuildGroupedMemberHtml() + owner.BuildGroupedMemberPostGroupHtml() : owner.BuildHtml();
        Assert.Contains($"complete winner {count - 1:D4};", replay);
        Assert.DoesNotContain("complete standalone", replay);
        Assert.DoesNotContain("unmatched-", replay);
        for (var index = 0; index < count; index++) Assert.Contains($"retained original {index:D4};", replay);
        void Replace(string callId, string value) => manager.ApplyDeltas(run, new(revision, ++revision,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(token, RunningContentChangeKind.Replace, resultIndex, new FunctionResultContent(callId, value))],
                IsContentDelta: true)]));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualRunning_ResultEligibilityCorrections_PreserveWinnerOrderAndExposeUnclaimedOccurrences(bool tagged)
    {
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = tagged ? "run" : null };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents =
            [new FunctionCallContent("call", "read"), new FunctionResultContent("other", "standalone first;"),
                new FunctionResultContent("call", "original winner;"), new TextContent("visible barrier;"),
                new FunctionResultContent("call", "ineligible shadow;")] });
        run.AssistantRunId = tagged ? "run" : null;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var owner = Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model;
        var renders = owner.RenderPasses;
        var tools = owner.ToolBindingRenderCount;
        Replace(0, "call", "new earlier winner;");
        await model.DrainHistoryAsync();
        Assert.Contains("new earlier winner;", Assert.Single(sink.Patches).BodyHtml);
        Assert.DoesNotContain("standalone first;", owner.BuildHtml());
        Assert.DoesNotContain("ineligible shadow;", owner.BuildHtml());
        sink.Patches.Clear();
        Replace(1, "other", "restored standalone;");
        await model.DrainHistoryAsync();
        Assert.Contains("original winner;", Assert.Single(sink.Patches).BodyHtml);
        manager.ApplyDeltas(run, new(2, 3,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(new(3), RunningContentChangeKind.Remove, 2, null)], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        var replay = owner.BuildHtml();
        Assert.True(replay.IndexOf("restored standalone;", StringComparison.Ordinal) <
            replay.IndexOf("visible barrier;", StringComparison.Ordinal));
        Assert.True(replay.IndexOf("visible barrier;", StringComparison.Ordinal) <
            replay.IndexOf("ineligible shadow;", StringComparison.Ordinal));
        Assert.DoesNotContain("original winner;", replay);
        Assert.Equal(renders, owner.RenderPasses);
        Assert.Equal(tools + 3, owner.ToolBindingRenderCount);
        void Replace(long revision, string callId, string value) => manager.ApplyDeltas(run, new(revision, revision + 1,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(new(2), RunningContentChangeKind.Replace, 1, new FunctionResultContent(callId, value))],
                IsContentDelta: true)]));
    }

    [AvaloniaTheory]
    [InlineData(64)]
    [InlineData(128)]
    public async Task ActualRunning_FlatInlineResultCycles_OnlyVisitChangedOccurrences(int count)
    {
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = "run" };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents = Enumerable.Range(0, count).Select(index =>
            (AIContent)new FunctionCallContent($"call-{index}", $"tool-{index}",
                new Dictionary<string, object?> { ["payload"] = $"retained original {index:D4};" })).ToList() });
        run.AssistantRunId = "run";
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        var owner = slot.Model;
        var group = Assert.IsType<ToolCallGroupHtmlModel>(slot.Group);
        var visits = owner.ContentIndexVisits;
        var classificationVisits = owner.ClassificationVisits;
        var inlineVisits = owner.InlineResultIndexVisits;
        var renders = owner.RenderPasses;
        var tools = owner.ToolBindingRenderCount;
        var pendingVisits = group.PendingMetadataVisits;
        var bytes = sink.PreparedBytes;
        sink.Delivered.Clear();
        for (var index = 0; index < count; index++)
        {
            var token = new ContentOccurrence(count + index + 1);
            manager.ApplyDeltas(run, new(index * 2, index * 2 + 1,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(token, RunningContentChangeKind.Append, count,
                        new FunctionResultContent($"call-{count - 1}", $"complete inline result {index:D4};"))],
                    IsContentDelta: true)]));
            await model.DrainHistoryAsync();
            Assert.True(owner.IsToolCallOnly);
            Assert.DoesNotContain($"tool-{count - 1}", group.PendingToolNames);
            Assert.Contains(sink.Delivered, update => update.Path == owner.ElementId + $"-{count - 1}-call" &&
                update.Location == ChatOutputUpdateLocation.After && update.Html.Contains($"complete inline result {index:D4};"));
            Assert.All(sink.Delivered, update => Assert.DoesNotContain("retained original", update.Html));
            Assert.Equal(-1, Assert.Single(model.RunningModels).MessageSlots[0].VisibleBarrierAfter);
            sink.Delivered.Clear();
            manager.ApplyDeltas(run, new(index * 2 + 1, index * 2 + 2,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(token, RunningContentChangeKind.Remove, count, null)], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
            Assert.True(owner.IsToolCallOnly);
            Assert.Equal(Enumerable.Range(0, count).Select(i => $"tool-{i}"), group.PendingToolNames);
            Assert.Equal(-1, Assert.Single(model.RunningModels).MessageSlots[0].VisibleBarrierAfter);
            Assert.Equal(owner.ElementId + $"-{count - 1}-result", Assert.Single(sink.Removed));
            Assert.Same(owner, Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model);
            Assert.Same(group, slot.Group);
            Assert.Empty(sink.Moves);
            sink.Removed.Clear();
            sink.Delivered.Clear();
        }
        Assert.Equal(visits + count, owner.ContentIndexVisits);
        Assert.Equal(inlineVisits + count * 2, owner.InlineResultIndexVisits);
        Assert.Equal(classificationVisits, owner.ClassificationVisits);
        Assert.Equal(renders, owner.RenderPasses);
        Assert.Equal(tools, owner.ToolBindingRenderCount);
        Assert.Equal(pendingVisits + count * 2, group.PendingMetadataVisits);
        Assert.InRange(sink.PreparedBytes - bytes, count * 200L, count * 18000L);
        var replay = owner.BuildGroupedMemberHtml();
        Assert.DoesNotContain("complete inline result", replay);
        for (var index = 0; index < count; index++) Assert.Contains($"retained original {index:D4};", replay);
    }

    [AvaloniaTheory]
    [InlineData(64)]
    [InlineData(128)]
    public async Task ActualRunning_FlatGroupNarrationTail_RetainsPrefixAndOnlyFormatsNewOccurrences(int count)
    {
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = "run" };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents = Enumerable.Range(0, count).Select(index =>
            (AIContent)new FunctionCallContent($"prefix-{index}", "read",
                new Dictionary<string, object?> { ["payload"] = $"original prefix {index:D4};" })).ToList() });
        run.AssistantRunId = "run";
        run.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run",
            Contents = [new FunctionResultContent("prefix-0", "retained original result;")] });
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(model.RunningModels).MessageSlots[0];
        var owner = slot.Model;
        var group = Assert.IsType<ToolCallGroupHtmlModel>(slot.Group);
        manager.ApplyDeltas(run, new(0, 1,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(new(1), RunningContentChangeKind.Replace, 0, new FunctionCallContent("prefix-0", "read",
                    new Dictionary<string, object?> { ["payload"] = "corrected original prefix;" }))], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        var visits = owner.ContentIndexVisits;
        var passes = owner.RenderPasses;
        var tools = owner.ToolBindingRenderCount;
        var bytes = sink.PreparedBytes;
        sink.Delivered.Clear();
        for (var index = 0; index < count * 2; index++)
        {
            AIContent content = index % 2 == 0 ? new TextContent($"complete narration {index / 2:D4};") :
                new FunctionCallContent($"tail-{index / 2}", "search",
                    new Dictionary<string, object?> { ["payload"] = $"complete tail {index / 2:D4};" });
            manager.ApplyDeltas(run, new(index + 1, index + 2,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(new(count + index + 1), RunningContentChangeKind.Append, count + index, content)], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
            var update = Assert.Single(sink.Delivered);
            Assert.Equal(ChatOutputHtmlRenderer.ContentsContainerId(group.GroupId), update.Path);
            Assert.Equal(ChatOutputUpdateLocation.Append, update.Location);
            Assert.DoesNotContain("original prefix", update.Html);
            Assert.DoesNotContain("retained original result;", update.Html);
            Assert.Equal(count, group.CallCount);
            Assert.Same(group, slot.Group);
            Assert.Same(owner, Assert.Single(model.RunningModels).MessageSlots[0].Model);
            Assert.Empty(sink.Removed);
            Assert.Empty(sink.Moves);
            sink.Delivered.Clear();
        }
        Assert.Equal(visits + count * 2, owner.ContentIndexVisits);
        Assert.Equal(passes, owner.RenderPasses);
        Assert.Equal(tools + count, owner.ToolBindingRenderCount);
        Assert.InRange(sink.PreparedBytes - bytes, count * 500L, count * 18000L);
        var prefix = owner.BuildGroupedMemberHtml();
        Assert.Contains("corrected original prefix;", prefix);
        Assert.Contains("retained original result;", prefix);
        Assert.DoesNotContain("complete narration", prefix);
        Assert.DoesNotContain("complete tail", prefix);
        var tail = owner.BuildGroupedMemberPostGroupHtml();
        Assert.DoesNotContain("original prefix", tail);
        for (var index = 0; index < count; index++)
        {
            Assert.Contains($"complete narration {index:D4};", tail);
            Assert.Contains($"complete tail {index:D4};", tail);
        }
        Assert.Contains($"id=\"{owner.ElementId}-0-call\"", prefix);
        Assert.Contains($"id=\"{owner.ElementId}-tool-token-{count + 2}-call\"", tail);
        run.Items.Add(Metadata() with { Contents = [new FunctionCallContent("following-message", "write")] });
        await model.DrainHistoryAsync();
        var following = model.RunningModels[0].MessageSlots[^1];
        Assert.NotSame(group, following.Group);
        Assert.Equal(count, group.CallCount);
        Assert.DoesNotContain("following-message", owner.BuildGroupedMemberHtml());
        Assert.Empty(sink.Removed);
        Assert.Empty(sink.Moves);
    }

    [AvaloniaTheory]
    [InlineData(64, null)]
    [InlineData(128, null)]
    [InlineData(64, "run")]
    [InlineData(128, "run")]
    public async Task ActualRunning_NarrationSeparatedOwnedAppends_OnlyRenderNewSegments(int count, string? runId)
    {
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents = [new TextContent("original prose;")] });
        run.AssistantRunId = runId;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        var owner = slot.Model;
        var visits = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        var tools = owner.ToolBindingRenderCount;
        var canonicalVisits = owner.ContiguousBindingVisits;
        var bytes = sink.PreparedBytes;
        sink.Delivered.Clear();
        for (var index = 0; index < count * 2; index++)
        {
            AIContent content = index % 2 == 0 ? new TextContent($"complete narration {index / 2:D4};") :
                new FunctionCallContent($"call-{index / 2}", "read",
                    new Dictionary<string, object?> { ["payload"] = $"complete call {index / 2:D4};" });
            manager.ApplyDeltas(run, new(index, index + 1,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(new(index + 2), RunningContentChangeKind.Append, index + 1, content)], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
            var update = Assert.Single(sink.Delivered);
            Assert.Equal(ChatOutputHtmlRenderer.ContentsContainerId(owner.ElementId), update.Path);
            Assert.Equal(ChatOutputUpdateLocation.Append, update.Location);
            Assert.Contains(index % 2 == 0 ? $"complete narration {index / 2:D4};" : $"complete call {index / 2:D4};", update.Html);
            Assert.DoesNotContain("original prose;", update.Html);
            Assert.Empty(sink.Removed);
            Assert.Empty(sink.Moves);
            Assert.Same(owner, Assert.Single(Assert.Single(model.RunningModels).MessageSlots).Model);
            if (index % 2 != 0) Assert.Same(slot, model.SharedSlotByCallId[$"call-{index / 2}"]);
            sink.Delivered.Clear();
        }
        Assert.Equal(count * 2, owner.ContentIndexVisits - visits);
        Assert.Equal(renders, owner.RenderPasses);
        Assert.Equal(count, owner.ToolBindingRenderCount - tools);
        Assert.InRange(owner.ContiguousBindingVisits - canonicalVisits, 0, count * 2);
        output.WriteLine($"N={count}; changedContentVisits={owner.ContentIndexVisits - visits}; " +
            $"canonicalBindingVisits={owner.ContiguousBindingVisits - canonicalVisits}; " +
            $"changedPreparedBytes={sink.PreparedBytes - bytes}; fullRenderPasses={owner.RenderPasses - renders}");
        Assert.InRange(sink.PreparedBytes - bytes, count * 500L, count * 18000L);
        Assert.True(owner.OwnsElement($"{owner.ElementId}-tool-token-3-call"));
        Assert.True(owner.OwnsElement($"{owner.ElementId}-tool-token-{count * 2 + 1}-result"));
        var html = owner.BuildHtml();
        Assert.Contains("original prose;", html);
        for (var index = 0; index < count; index++)
        {
            var narration = html.IndexOf($"complete narration {index:D4};", StringComparison.Ordinal);
            var call = html.IndexOf($"complete call {index:D4};", StringComparison.Ordinal);
            Assert.True(narration >= 0 && call > narration);
            Assert.Contains($"id=\"{owner.ElementId}-tool-token-{index * 2 + 3}-call\"", html);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualRunning_OwnedInlineAppend_PreservesSupplementalFallbackAndOldBindings(bool runContext)
    {
        var runId = runContext ? "run" : null;
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents =
            [new TextContent("retained prose;"), new FunctionCallContent("call", "read")] });
        run.AssistantRunId = runId;
        run.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = runId,
            Contents = [new FunctionResultContent("call", "supplemental fallback;")] });
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var owner = Assert.Single(model.RunningModels).MessageSlots[0].Model;
        var passes = owner.RenderPasses;
        var tools = owner.ToolBindingRenderCount;
        sink.Delivered.Clear();
        manager.ApplyDeltas(run, new(0, 1,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(new(3), RunningContentChangeKind.Append, 2, new FunctionResultContent("call", "new inline winner;"))],
                IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        Assert.Contains("new inline winner;", Assert.Single(sink.Patches).BodyHtml);
        sink.Patches.Clear();
        manager.ApplyDeltas(run, new(1, 2,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(new(3), RunningContentChangeKind.Remove, 2, null)], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        Assert.Contains("supplemental fallback;", Assert.Single(sink.Patches).BodyHtml);
        Assert.Equal(2, sink.Patches[0].Revision);
        Assert.True(owner.HasResultForCall("call"));
        Assert.Equal(passes, owner.RenderPasses);
        Assert.Equal(tools, owner.ToolBindingRenderCount);
        Assert.Empty(sink.Delivered);
        Assert.Empty(sink.Removed);
        Assert.Contains("supplemental fallback;", owner.BuildHtml());
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualRunning_OwnedInlineResults_EditShadowRemoveAndRestoreOnlyAddressedResult(bool runContext)
    {
        var runId = runContext ? "run" : null;
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents =
            [new FunctionCallContent("call", "read"), new FunctionResultContent("call", "first winner;"),
                new FunctionResultContent("call", "shadow;"), new TextContent("retained prose;")] });
        run.AssistantRunId = runId;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var owner = Assert.Single(model.RunningModels).MessageSlots[0].Model;
        var indexed = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        var tools = owner.ToolBindingRenderCount;
        var resultId = owner.ElementId + "-tool-token-1-result";
        sink.Delivered.Clear();
        manager.ApplyDeltas(run, new(0, 1,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(new(3), RunningContentChangeKind.Replace, 2, new FunctionResultContent("call", "corrected shadow;"))], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        Assert.Empty(sink.Patches);
        manager.ApplyDeltas(run, new(1, 2,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(new(2), RunningContentChangeKind.Replace, 1, new FunctionResultContent("call", "corrected winner;"))], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        Assert.Contains("corrected winner;", Assert.Single(sink.Patches).BodyHtml);
        Assert.Equal(resultId, sink.Patches[0].Path);
        sink.Patches.Clear();
        manager.ApplyDeltas(run, new(2, 3,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(new(2), RunningContentChangeKind.Remove, 1, null)], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        Assert.Contains("corrected shadow;", Assert.Single(sink.Patches).BodyHtml);
        Assert.Equal(2, sink.Patches[0].Revision);
        sink.Patches.Clear();
        manager.ApplyDeltas(run, new(3, 4,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(new(3), RunningContentChangeKind.Remove, 1, null)], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        Assert.Equal(resultId, Assert.Single(sink.Removed));
        Assert.Empty(sink.Patches);
        Assert.Empty(sink.Delivered);
        Assert.False(owner.HasResultForCall("call"));
        Assert.Equal(indexed, owner.ContentIndexVisits);
        Assert.Equal(renders, owner.RenderPasses);
        Assert.Equal(tools, owner.ToolBindingRenderCount);
        var html = owner.BuildHtml();
        Assert.Contains("retained prose;", html);
        Assert.DoesNotContain("winner;", html);
        Assert.DoesNotContain("shadow;", html);
        Assert.Contains($"id=\"{owner.ElementId}-tool-token-1-call\"", html);
    }

    private sealed class PreparedRunningSink : IChatOutputHtmlSink
    {
        internal readonly List<(string Path, ChatOutputUpdateLocation Location, string Html)> Delivered = [];
        internal long PreparedBytes;
        internal long DeliveredBytes;
        internal long PreparedCharacters;
        internal long Commands;
        internal readonly List<string> Removed = [];
        internal readonly List<ChatOutputToolContentPatch> Patches = [];
        internal readonly List<ChatOutputContentMove> Moves = [];
        public Action PrepareMoveContent(ChatOutputContentMove move)
        {
            var command = ChatOutputBrowserCommands.MoveContent(move, "running-generation");
            this.PreparedBytes += Encoding.UTF8.GetByteCount(command);
            this.PreparedCharacters += command.Length;
            this.Commands++;
            return () =>
            {
                this.DeliveredBytes += Encoding.UTF8.GetByteCount(command);
                this.Moves.Add(move);
            };
        }
        public Action PrepareUpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            var command = ChatOutputBrowserCommands.Update(path, location.ToString().ToLowerInvariant(), content, "running-generation");
            this.PreparedBytes += Encoding.UTF8.GetByteCount(command);
            this.PreparedCharacters += content.Length + command.Length;
            this.Commands++;
            return () =>
            {
                using var document = JsonDocument.Parse(command);
                var payload = document.RootElement;
                this.DeliveredBytes += Encoding.UTF8.GetByteCount(command);
                this.Delivered.Add((payload.GetProperty("path").GetString()!, location,
                    payload.GetProperty("content").GetString()!));
            };
        }
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => throw new InvalidOperationException("Running publications must prepare serialized commands off owner.");
        public Action PrepareRemoveContent(string path) => () => this.Removed.Add(path);
        public void RemoveContent(string path) { }
        public Action PreparePatchToolContent(ChatOutputToolContentPatch patch)
        {
            var command = ChatOutputBrowserCommands.PatchToolContent(patch, "running-generation");
            this.PreparedBytes += Encoding.UTF8.GetByteCount(command);
            this.PreparedCharacters += patch.SummaryHtml.Length + patch.BodyHtml.Length + command.Length;
            this.Commands++;
            return () =>
            {
                this.DeliveredBytes += Encoding.UTF8.GetByteCount(command);
                this.Patches.Add(patch);
            };
        }
        public void ScrollToBottom() { }
    }

    [AvaloniaTheory]
    [InlineData("run", false)]
    [InlineData(null, false)]
    [InlineData("run", true)]
    public async Task ActualRunning_IndividuallyDrainedNameCorrections_DoNotWalkUnchangedOccurrenceSuffix(
        string? runId, bool mixed)
    {
        async Task<(long Work, long Bytes)> MeasureAsync(int count)
        {
            AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
            var calls = Enumerable.Range(0, count).Select(index => (AIContent)new FunctionCallContent(
                $"call-{index}", $"tool-{index % 2}")).ToList();
            if (mixed) calls.Insert(0, new TextContent("retained prose;"));
            var runs = new AgentChatRunningItemCollection();
            var manager = new AgentRunningItems(runs);
            var run = manager.Create(Metadata() with { Contents = calls });
            run.AssistantRunId = runId;
            var sink = new PreparedRunningSink();
            using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
            await model.HistoryLoaded;
            var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
            var owner = slot.Model;
            var indexed = owner.ContentIndexVisits;
            var renders = owner.RenderPasses;
            var tools = owner.ToolBindingRenderCount;
            var bytes = sink.PreparedBytes;
            sink.Delivered.Clear();
            for (var index = 0; index < count; index++)
            {
                var contentIndex = index + (mixed ? 1 : 0);
                manager.ApplyDeltas(run, new(index, index + 1,
                    [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                        [new(new(contentIndex + 1), RunningContentChangeKind.Replace, contentIndex,
                            new FunctionCallContent($"call-{index}", "tool-1",
                                new Dictionary<string, object?> { ["payload"] = $"complete correction {index:D4};" }))],
                        IsContentDelta: true)]));
                await model.DrainHistoryAsync();
                var patch = Assert.Single(sink.Patches);
                Assert.Contains($"complete correction {index:D4};", patch.BodyHtml);
                Assert.Equal(index % 2 == 0 ? "tool tool-1(…)" : null, patch.PairSummaryHtml);
                Assert.Equal(1, patch.Revision);
                sink.Patches.Clear();
            }
            Assert.Empty(sink.Removed);
            Assert.Empty(sink.Moves);
            Assert.Equal(2, sink.Delivered.Count);
            Assert.Equal(indexed, owner.ContentIndexVisits);
            Assert.Equal(renders, owner.RenderPasses);
            Assert.Equal(tools, owner.ToolBindingRenderCount);
            Assert.Equal(count, owner.OwnedCallPatchCount);
            var repairs = slot.Group?.NameRepairVisits ?? owner.OwnedNameRepairVisits;
            Assert.InRange(repairs, 0, count);
            return (owner.OwnedCallPatchCount + repairs, sink.PreparedBytes - bytes);
        }
        var smaller = await MeasureAsync(64);
        var larger = await MeasureAsync(128);
        Assert.InRange(larger.Work, smaller.Work, smaller.Work * 2.1);
        Assert.InRange(larger.Bytes, smaller.Bytes, smaller.Bytes * 2.1);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualRunning_OwnedSingletonRename_DoesNotInventAggregateOrReplacePair(bool grouped)
    {
        var runId = grouped ? "run" : null;
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents = [new FunctionCallContent("call", "old-name")] });
        run.AssistantRunId = runId;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
        var passes = slot.Model.RenderPasses;
        sink.Delivered.Clear();
        manager.ApplyDeltas(run, new(0, 1,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(new(1), RunningContentChangeKind.Replace, 0, new FunctionCallContent("call", "new-name"))],
                IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        Assert.Equal("tool new-name(…)", Assert.Single(sink.Patches).PairSummaryHtml);
        Assert.Equal(grouped ? 1 : 0, sink.Delivered.Count);
        Assert.Empty(sink.Removed);
        Assert.Empty(sink.Moves);
        Assert.Equal(passes, slot.Model.RenderPasses);
        var html = slot.Model.BuildHtml();
        Assert.Contains("tool new-name(…)", html);
        Assert.DoesNotContain("old-name", html);
        Assert.DoesNotContain("chat-tool-group-wrapper", html);
    }

    [AvaloniaTheory]
    [InlineData(64, "run", false)]
    [InlineData(128, "run", false)]
    [InlineData(64, null, false)]
    [InlineData(128, null, false)]
    [InlineData(64, "run", true)]
    [InlineData(128, "run", true)]
    public async Task ActualRunning_OwnedNameCorrections_RetainPairsAndUpdateEncounterOrderedAggregates(
        int count, string? runId, bool mixed)
    {
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
        var names = Enumerable.Range(0, count).Select(index => $"tool-{index % 3}").ToArray();
        var contents = Enumerable.Range(0, count).Select(index => (AIContent)new FunctionCallContent(
            $"call-{index}", names[index], new Dictionary<string, object?> { ["payload"] = $"original-{index};" })).ToList();
        if (mixed) contents.Insert(0, new TextContent("retained prose;"));
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents = contents });
        run.AssistantRunId = runId;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(model.RunningModels).MessageSlots[0];
        var owner = slot.Model;
        var group = slot.Group;
        var indexes = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        var tools = owner.ToolBindingRenderCount;
        var changes = new[] { (0, "new-name"), (1, "tool-0"), (0, "tool-2"), (5, "tool-1"), (5, "tool-1") };
        for (var revision = 0; revision < changes.Length; revision++)
        {
            var (index, name) = changes[revision];
            var oldName = names[index];
            var oldOrdered = names.Distinct(StringComparer.Ordinal).ToList();
            var contentIndex = index + (mixed ? 1 : 0);
            sink.Delivered.Clear();
            sink.Patches.Clear();
            var call = new FunctionCallContent($"call-{index}", name,
                new Dictionary<string, object?> { ["payload"] = $"complete rename-{revision};" });
            manager.ApplyDeltas(run, new(revision, revision + 1,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(new(contentIndex + 1), RunningContentChangeKind.Replace, contentIndex, call)], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
            names[index] = name;
            var ordered = names.Distinct(StringComparer.Ordinal).ToList();
            var patch = Assert.Single(sink.Patches);
            var id = group is not null ? ChatOutputHtmlRenderer.ContentId(owner.ElementId, index) :
                $"{owner.ElementId}-tool-token-{contentIndex + 1}";
            Assert.Equal(id + "-call", patch.Path);
            Assert.Equal(oldName == name ? null : $"tool {name}(…)", patch.PairSummaryHtml);
            Assert.Contains($"complete rename-{revision};", patch.BodyHtml);
            var captured = Assert.IsType<FunctionCallContent>(JsonSerializer.Deserialize<AIContent>(
                patch.InspectorJson!, AIJsonUtilities.DefaultOptions));
            Assert.Equal(name, captured.Name);
            var segmentId = ChatOutputHtmlRenderer.ContentId(owner.ElementId, mixed ? 1 : 0);
            // This running collection does not report provider execution. Pending results
            // remain indexed below, but cannot light the group clock or announce execution.
            var expected = group is not null
                ? ChatOutputHtmlRenderer.RenderToolCallGroupSummary(group.GroupId, ordered, count)
                : mixed ? ChatOutputHtmlRenderer.RenderToolCallGroupSummary(segmentId + "-segment", ordered, count)
                    : ChatOutputHtmlRenderer.RenderToolGroupWrapperSummary(segmentId + "-aggregate", count, ordered);
            if (oldOrdered.SequenceEqual(ordered)) Assert.Empty(sink.Delivered);
            else Assert.Equal(expected, Assert.Single(sink.Delivered).Html);
            if (group is not null)
            {
                Assert.Equal(count, group.CallCount);
                Assert.Equal(ordered, group.DistinctToolNames);
                Assert.Equal(ordered, group.PendingToolNames);
            }
            Assert.Same(owner, Assert.Single(model.RunningModels).MessageSlots[0].Model);
            Assert.Same(slot, model.SharedSlotByCallId[$"call-{index}"]);
            Assert.Same(group, slot.Group);
            Assert.Empty(sink.Removed);
        }
        Assert.Equal(indexes, owner.ContentIndexVisits);
        Assert.Equal(renders, owner.RenderPasses);
        Assert.Equal(tools, owner.ToolBindingRenderCount);
        var html = group is null ? owner.BuildHtml() : owner.BuildGroupedMemberHtml();
        Assert.Contains("complete rename-2;", html);
        Assert.Contains("complete rename-4;", html);
        Assert.DoesNotContain("new-name", html);
    }

    [AvaloniaTheory]
    [InlineData(64, false)]
    [InlineData(128, false)]
    [InlineData(64, true)]
    [InlineData(128, true)]
    public async Task ActualRunning_OwnedMixedAndUngroupedGrowth_RetainsTokenPairsAndOnlyFormatsNewPayload(
        int count, bool mixed)
    {
        var runId = mixed ? "mixed-run" : null;
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
        FunctionCallContent Call(int index) => new($"call-{index}", $"tool-{index % 3}",
            new Dictionary<string, object?> { ["payload"] = $"complete argument {index:D4};" });
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents = mixed ? [new TextContent("owner prose;"), Call(0)] : [Call(0)] });
        run.AssistantRunId = runId;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(model.RunningModels).MessageSlots[0];
        var owner = slot.Model;
        var originalId = $"{owner.ElementId}-tool-token-{(mixed ? 2 : 1)}";
        var indexed = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        var tools = owner.ToolBindingRenderCount;
        var bytes = sink.PreparedBytes;
        sink.Delivered.Clear();
        for (var index = 1; index < count; index++)
        {
            var contentIndex = index + (mixed ? 1 : 0);
            manager.ApplyDeltas(run, new(index - 1, index,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(new(contentIndex + 1), RunningContentChangeKind.Append, contentIndex, Call(index))], IsContentDelta: true)]));
            await model.DrainHistoryAsync();
            Assert.Same(slot, Assert.Single(model.RunningModels).MessageSlots[0]);
            Assert.Same(owner, slot.Model);
            Assert.Null(slot.Group);
            Assert.Empty(sink.Removed);
            Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("complete argument 0000;", StringComparison.Ordinal));
            var added = Assert.Single(sink.Delivered, update => update.Html.Contains($"complete argument {index:D4};", StringComparison.Ordinal));
            Assert.Contains($"id=\"{owner.ElementId}-tool-token-{contentIndex + 1}-call\"", added.Html);
            if (!mixed && index == 1)
            {
                var move = Assert.Single(sink.Moves);
                Assert.Equal(originalId, move.Path);
                Assert.Equal(move.Path, move.Occurrence);
                Assert.Equal(ChatOutputHtmlRenderer.ContentId(owner.ElementId, 0) + "-aggregate-body", move.Destination);
                Assert.Equal(move.Destination, move.DestinationOccurrence);
            }
            else Assert.Empty(sink.Moves);
            Assert.Equal(!mixed && index == 1 ? 0 : 1,
                sink.Delivered.Count(update => update.Path.EndsWith("-summary", StringComparison.Ordinal)));
            sink.Delivered.Clear();
            sink.Moves.Clear();
        }
        Assert.Equal(count - 1, owner.ContentIndexVisits - indexed);
        Assert.Equal(renders, owner.RenderPasses);
        Assert.Equal(count - 1, owner.ToolBindingRenderCount - tools);
        Assert.Equal(sink.PreparedBytes, sink.DeliveredBytes);
        Assert.InRange(sink.PreparedBytes - bytes, count * 500L, count * 14000L);
        var complete = owner.BuildHtml();
        Assert.Contains($"id=\"{originalId}-call\"", complete);
        Assert.DoesNotContain($"id=\"{originalId}-0-call\"", complete);
        for (var index = 0; index < count; index++) Assert.Contains($"complete argument {index:D4};", complete);
        if (mixed) Assert.Contains("owner prose;", complete);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualRunning_OwnedCallCorrection_AddressesOccurrenceWhenCallIdIsReused(bool separateMessages)
    {
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = "run" };
        FunctionCallContent Call(string value) => new("reused-call-id", "read",
            new Dictionary<string, object?> { ["payload"] = value });
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with
        { Contents = separateMessages ? [Call("original first;")] : [Call("original first;"), Call("original second;")] });
        run.AssistantRunId = "run";
        if (separateMessages) run.Items.Add(Metadata() with { Contents = [Call("original second;")] });
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slots = Assert.Single(model.RunningModels).MessageSlots;
        var indexedOwner = model.SharedSlotByCallId["reused-call-id"];
        var owner = slots[0].Model;
        var index = separateMessages ? 0 : 1;
        sink.Delivered.Clear();
        manager.ApplyDeltas(run, new(0, 1,
            [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                [new(new(index + 1), RunningContentChangeKind.Replace, index,
                    Call("complete exact occurrence correction;"))], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        var patch = Assert.Single(sink.Patches);
        Assert.Equal(ChatOutputHtmlRenderer.ContentId(owner.ElementId, index) + "-call", patch.Path);
        Assert.Equal(1, patch.Revision);
        Assert.Contains("complete exact occurrence correction;", patch.BodyHtml);
        Assert.Empty(sink.Delivered);
        Assert.Empty(sink.Removed);
        Assert.Same(indexedOwner, model.SharedSlotByCallId["reused-call-id"]);
        Assert.Contains("complete exact occurrence correction;", owner.BuildGroupedMemberHtml());
        if (separateMessages)
        {
            Assert.DoesNotContain("original first;", owner.BuildGroupedMemberHtml());
            Assert.Contains("original second;", slots[1].Model.BuildGroupedMemberHtml());
            Assert.DoesNotContain("complete exact occurrence correction;", slots[1].Model.BuildGroupedMemberHtml());
        }
        else
        {
            Assert.Contains("original first;", owner.BuildGroupedMemberHtml());
            Assert.DoesNotContain("original second;", owner.BuildGroupedMemberHtml());
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ActualRunning_OwnedCallAfterGrowth_CorrectsNewOccurrenceWithoutRebindingOldCalls(
        bool placeholder, bool appendMessage)
    {
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = "run" };
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents = [new FunctionCallContent("first", "read")] });
        run.AssistantRunId = "run";
        if (placeholder) run.Items.Add(Metadata());
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var first = Assert.Single(model.RunningModels).MessageSlots[0];
        var added = new FunctionCallContent("new-call", "write",
            new Dictionary<string, object?> { ["payload"] = "original new call;" });
        var separate = placeholder || appendMessage;
        manager.ApplyDeltas(run, new(0, 1,
            [new(new(separate ? 2 : 1), appendMessage ? RunningMessageChangeKind.Append : RunningMessageChangeKind.Replace,
                separate ? 1 : 0, -1, Metadata(),
                [new(new(separate ? 1 : 2), RunningContentChangeKind.Append, separate ? 0 : 1, added)], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        var owner = Assert.Single(model.RunningModels).MessageSlots[separate ? 1 : 0].Model;
        var indexed = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        var tools = owner.ToolBindingRenderCount;
        sink.Delivered.Clear();
        sink.Removed.Clear();
        sink.Patches.Clear();
        var corrected = new FunctionCallContent("new-call", "write",
            new Dictionary<string, object?> { ["payload"] = "complete corrected new call;" });
        manager.ApplyDeltas(run, new(1, 2,
            [new(new(separate ? 2 : 1), RunningMessageChangeKind.Replace, separate ? 1 : 0, -1, Metadata(),
                [new(new(separate ? 1 : 2), RunningContentChangeKind.Replace, separate ? 0 : 1, corrected)], IsContentDelta: true)]));
        await model.DrainHistoryAsync();
        var patch = Assert.Single(sink.Patches);
        Assert.Equal(ChatOutputHtmlRenderer.ContentId(owner.ElementId, separate ? 0 : 1) + "-call", patch.Path);
        Assert.Contains("complete corrected new call;", patch.BodyHtml);
        Assert.Equal(1, patch.Revision);
        Assert.Same(first, Assert.Single(model.RunningModels).MessageSlots[0]);
        Assert.Same(owner, Assert.Single(model.RunningModels).MessageSlots[separate ? 1 : 0].Model);
        Assert.Equal(indexed, owner.ContentIndexVisits);
        Assert.Equal(renders, owner.RenderPasses);
        Assert.Equal(tools, owner.ToolBindingRenderCount);
        Assert.Empty(sink.Delivered);
        Assert.Empty(sink.Removed);
    }

    [AvaloniaTheory]
    [InlineData(64, "run", false)]
    [InlineData(128, "run", false)]
    [InlineData(64, null, false)]
    [InlineData(128, null, false)]
    [InlineData(64, "run", true)]
    [InlineData(128, "run", true)]
    public async Task ActualRunning_OwnedCallCorrections_PatchTokenAddressWithoutRenderingSiblingTools(
        int count, string? runId, bool mixed)
    {
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = runId };
        var contents = Enumerable.Range(0, count).Select(index => (AIContent)new FunctionCallContent(
            $"call-{index}", $"tool-{index}", new Dictionary<string, object?> { ["path"] = $"original-{index}" })).ToList();
        if (mixed) contents.Insert(0, new TextContent("complete owner prose;"));
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents = contents });
        run.AssistantRunId = runId;
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var slot = Assert.Single(model.RunningModels).MessageSlots[0];
        var owner = slot.Model;
        var group = slot.Group;
        var indexes = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        var tools = owner.ToolBindingRenderCount;
        var bytes = sink.PreparedBytes;
        sink.Delivered.Clear();
        for (var index = count - 1; index >= 0; index--)
        {
            var value = new Dictionary<string, object?> { ["marker"] = $"complete correction {index} <tag> & \"quoted\";",
                ["integer"] = 9007199254740993L, ["tail"] = "last line;\ncomplete payload;" };
            var call = new FunctionCallContent($"call-{index}", $"tool-{index}",
                new Dictionary<string, object?> { ["value"] = value })
                { InformationalOnly = true, AdditionalProperties = new() { ["correction"] = index } };
            var contentIndex = index + (mixed ? 1 : 0);
            manager.ApplyDeltas(run, new(count - 1 - index, count - index,
                [new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                    [new(new(contentIndex + 1), RunningContentChangeKind.Replace, contentIndex, call)], IsContentDelta: true)]));
            value["marker"] = "mutated after admission";
            await model.DrainHistoryAsync();
            var patch = Assert.Single(sink.Patches);
            var id = runId is not null && !mixed ? $"{owner.ElementId}-{index}"
                : $"{owner.ElementId}-tool-token-{index + (mixed ? 2 : 1)}";
            Assert.Equal(id + "-call", patch.Path);
            Assert.Equal(patch.Path, patch.Occurrence);
            Assert.Equal(1, patch.Revision);
            Assert.Equal($"call  tool-{index}(…)", patch.SummaryHtml);
            Assert.Contains($"complete correction {index} &lt;tag&gt; &amp;", patch.BodyHtml);
            Assert.Contains("9007199254740993", patch.BodyHtml);
            Assert.Contains("complete payload;", patch.BodyHtml);
            var captured = Assert.IsType<FunctionCallContent>(JsonSerializer.Deserialize<AIContent>(
                patch.InspectorJson!, AIJsonUtilities.DefaultOptions));
            Assert.Equal(call.CallId, captured.CallId);
            Assert.Equal(call.Name, captured.Name);
            Assert.True(captured.InformationalOnly);
            var payload = Assert.IsType<JsonElement>(captured.Arguments!["value"]);
            Assert.Equal($"complete correction {index} <tag> & \"quoted\";", payload.GetProperty("marker").GetString());
            Assert.Equal(9007199254740993L, payload.GetProperty("integer").GetInt64());
            Assert.Equal(index, Assert.IsType<JsonElement>(captured.AdditionalProperties!["correction"]).GetInt32());
            Assert.Same(owner, Assert.Single(model.RunningModels).MessageSlots[0].Model);
            Assert.Same(group, slot.Group);
            Assert.Same(slot, model.SharedSlotByCallId[$"call-{index}"]);
            Assert.Empty(sink.Delivered);
            Assert.Empty(sink.Removed);
            sink.Patches.Clear();
        }
        Assert.Equal(indexes, owner.ContentIndexVisits);
        Assert.Equal(renders, owner.RenderPasses);
        Assert.Equal(tools, owner.ToolBindingRenderCount);
        Assert.Equal(count, owner.OwnedCallPatchCount);
        Assert.Equal(sink.PreparedBytes, sink.DeliveredBytes);
        Assert.InRange(sink.PreparedBytes - bytes, count * 500L, count * 15000L);
        var baseline = runId is not null && !mixed ? owner.BuildGroupedMemberHtml() : owner.BuildHtml();
        Assert.DoesNotContain("original-", baseline);
        for (var index = 0; index < count; index++) Assert.Contains($"complete correction {index} ", baseline);
        if (mixed) Assert.Contains("complete owner prose;", baseline);
    }

    [AvaloniaTheory]
    [InlineData(64, "run", false)]
    [InlineData(128, "run", false)]
    [InlineData(64, null, false)]
    [InlineData(128, null, false)]
    [InlineData(64, "run", true)]
    [InlineData(128, "run", true)]
    public async Task ActualRunning_ResultCorrections_PatchOnlyAddressedDetailsAndDoNotRepublishUnchangedSummary(
        int count, string? runId, bool mixed)
    {
        var contents = Enumerable.Range(0, count).Select(index => (AIContent)new FunctionCallContent(
            $"call-{index}", $"tool-{index}", new Dictionary<string, object?> { ["path"] = $"file-{index}" })).ToList();
        if (mixed) contents.Insert(0, new TextContent("complete owner prose;"));
        var running = new AgentChatRunningItem { AssistantRunId = runId };
        running.Items.Add(new() { Role = ChatRole.Assistant, AssistantRunId = runId, Contents = contents });
        for (var index = 0; index < count; index++)
            running.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = runId,
                Contents = [new FunctionResultContent($"call-{index}", $"initial result {index}")] });
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], new ObservableCollection<AgentChatRunningItem> { running }, () => true, sink);
        await model.HistoryLoaded;
        var owner = Assert.Single(model.RunningModels).MessageSlots[0].Model;
        var indexed = owner.ContentIndexVisits;
        var renders = owner.RenderPasses;
        var toolRenders = owner.ToolBindingRenderCount;
        var resultRenders = owner.SupplementalResultRenderCount;
        var bytes = sink.PreparedBytes;
        sink.Delivered.Clear();
        for (var index = count - 1; index >= 0; index--)
        {
            var payload = new Dictionary<string, object?>
            {
                ["marker"] = $"complete correction {index} <tag> & \"quoted\";",
                ["integer"] = 9007199254740993L,
                ["tail"] = "last line;\ncomplete payload;",
            };
            running.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = runId,
                Contents = [new FunctionResultContent($"call-{index}", payload)] });
            payload["marker"] = "mutated after admission";
            await model.DrainHistoryAsync();
            var patch = Assert.Single(sink.Patches);
            var target = runId is not null && !mixed ? $"{owner.ElementId}-{index}"
                : $"{owner.ElementId}-tool-token-{index + (mixed ? 2 : 1)}";
            Assert.Equal(target + "-result", patch.Path);
            Assert.Equal(patch.Path, patch.Occurrence);
            Assert.Equal(1, patch.Revision);
            Assert.Contains($"complete correction {index} &lt;tag&gt; &amp;", patch.BodyHtml);
            Assert.Contains("9007199254740993", patch.BodyHtml);
            Assert.Contains("complete payload;", patch.BodyHtml);
            var result = Assert.IsType<FunctionResultContent>(JsonSerializer.Deserialize<AIContent>(
                patch.InspectorJson!, AIJsonUtilities.DefaultOptions));
            var value = Assert.IsType<JsonElement>(result.Result);
            Assert.Equal($"complete correction {index} <tag> & \"quoted\";", value.GetProperty("marker").GetString());
            Assert.Equal(9007199254740993L, value.GetProperty("integer").GetInt64());
            Assert.DoesNotContain("file-", patch.BodyHtml);
            Assert.Empty(sink.Delivered);
            Assert.Empty(sink.Removed);
            sink.Patches.Clear();
        }
        Assert.Equal(indexed, owner.ContentIndexVisits);
        Assert.Equal(renders, owner.RenderPasses);
        Assert.Equal(toolRenders, owner.ToolBindingRenderCount);
        Assert.Equal(count, owner.SupplementalResultRenderCount - resultRenders);
        Assert.Equal(sink.PreparedBytes, sink.DeliveredBytes);
        Assert.InRange(sink.PreparedBytes - bytes, count * 500L, count * 10000L);
    }

    [AvaloniaTheory]
    [InlineData(64, false)]
    [InlineData(128, false)]
    [InlineData(64, true)]
    [InlineData(128, true)]
    public async Task ActualRunning_OwnedCallGrowthAndPlaceholderBatches_RetainGroupAndRenderOnlyNewCalls(
        int count, bool placeholder)
    {
        AgentChatHistoryItem Metadata() => new() { Role = ChatRole.Assistant, AssistantRunId = "owned-run" };
        FunctionCallContent Call(int index) => new($"call-{index}", $"tool-{index % 3}",
            new Dictionary<string, object?> { ["argument"] = $"payload-{index:D4}" });
        var runs = new AgentChatRunningItemCollection();
        var manager = new AgentRunningItems(runs);
        var run = manager.Create(Metadata() with { Contents = [Call(0)] });
        run.AssistantRunId = "owned-run";
        if (placeholder) run.Items.Add(Metadata());
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel([], runs, () => true, sink);
        await model.HistoryLoaded;
        var running = Assert.Single(model.RunningModels);
        var firstSlot = running.MessageSlots[0];
        var owner = firstSlot.Model;
        var group = Assert.IsType<ToolCallGroupHtmlModel>(firstSlot.Group);
        var initialRenders = owner.RenderPasses;
        var initialTools = owner.ToolBindingRenderCount;
        var initialVisits = owner.ContentIndexVisits;
        var initialPending = group.PendingMetadataVisits;
        sink.Delivered.Clear();
        sink.Removed.Clear();
        for (var index = 1; index < count; index++)
        {
            var oldPlaceholder = placeholder ? running.MessageSlots[^1] : null;
            RunningMessageDelta[] changes = placeholder
                ? [
                    new(new(index + 1), RunningMessageChangeKind.Replace, index, -1, Metadata(),
                        [new(new(1), RunningContentChangeKind.Append, 0, Call(index))], IsContentDelta: true),
                    new(new(index + 2), RunningMessageChangeKind.Append, index + 1, -1, Metadata(), [], IsContentDelta: true),
                ]
                : [
                    new(new(1), RunningMessageChangeKind.Replace, 0, -1, Metadata(),
                        [new(new(index + 1), RunningContentChangeKind.Append, index, Call(index))], IsContentDelta: true),
                ];
            manager.ApplyDeltas(run, new(index - 1, index, changes));
            await model.DrainHistoryAsync();
            Assert.Same(firstSlot, running.MessageSlots[0]);
            Assert.Same(owner, firstSlot.Model);
            Assert.Same(group, firstSlot.Group);
            if (placeholder)
            {
                Assert.Same(oldPlaceholder, running.MessageSlots[index]);
                Assert.Same(group, oldPlaceholder!.Group);
            }
            Assert.Equal(index + 1, group.CallCount);
            Assert.Equal(Enumerable.Range(0, Math.Min(index + 1, 3)).Select(value => $"tool-{value}"),
                group.DistinctToolNames);
            Assert.Same(placeholder ? running.MessageSlots[index] : firstSlot,
                model.SharedSlotByCallId[$"call-{index}"]);
            Assert.Empty(sink.Removed);
            Assert.DoesNotContain(sink.Delivered, command => command.Html.Contains("payload-0000", StringComparison.Ordinal));
            Assert.Single(sink.Delivered, command => command.Html.Contains($"payload-{index:D4}", StringComparison.Ordinal));
            Assert.Single(sink.Delivered, command => command.Path == ChatOutputHtmlRenderer.ToolGroupSummaryId(group.GroupId));
            sink.Delivered.Clear();
        }
        Assert.Equal(initialRenders, owner.RenderPasses);
        Assert.Equal(placeholder ? 0 : count - 1, owner.ToolBindingRenderCount - initialTools);
        Assert.Equal(placeholder ? 0 : count - 1, owner.ContentIndexVisits - initialVisits);
        Assert.Equal(count - 1, group.PendingMetadataVisits - initialPending);
        Assert.Equal(placeholder ? count + 1 : 1, running.MessageSlots.Count);
    }

    [AvaloniaTheory]
    [InlineData("run", false)]
    [InlineData(null, false)]
    [InlineData("run", true)]
    public async Task ActualRunning_SequentialSingleResults_TotalWorkAndSerializedBytesScaleLinearly(string? run, bool mixed)
    {
        async Task<(long Work, long Bytes, long Characters)> MeasureAsync(int count)
        {
            var contents = new CountingContents(Enumerable.Range(0, count).Select(index => (AIContent)new FunctionCallContent(
                $"call-{index:D4}", $"tool-{index:D4}",
                new Dictionary<string, object?> { ["path"] = $"file-{index:D4}" }))
                .Concat(mixed ? [new TextContent("complete owner prose;")] : []));
            var item = new AgentChatRunningItem { AssistantRunId = run };
            item.Items.Add(new() { Role = ChatRole.Assistant, AssistantRunId = run, Contents = contents });
            var runs = new ObservableCollection<AgentChatRunningItem> { item };
            var sink = new PreparedRunningSink();
            using var model = new ChatOutputHtmlModel([], runs, () => false, sink);
            await model.HistoryLoaded;
            var running = Assert.Single(model.RunningModels);
            var ownerSlot = Assert.Single(running.MessageSlots);
            var owner = ownerSlot.Model;
            var group = ownerSlot.Group;
            string Target(int index) => run is not null && !mixed
                ? ChatOutputHtmlRenderer.ContentId(owner.ElementId, index)
                : $"{owner.ElementId}-tool-token-{index + 1}";
            var initial = string.Concat(sink.Delivered.Select(value => value.Html));
            for (var index = 0; index < count; index++)
            {
                Assert.Contains($"file-{index:D4}", initial);
                Assert.Contains($"id=\"{Target(index)}-call\"", initial);
                Assert.Same(ownerSlot, model.SharedSlotByCallId[$"call-{index:D4}"]);
            }
            if (mixed) Assert.Contains("complete owner prose;", initial);
            var initialIndex = owner.ContentIndexVisits;
            var initialRenders = owner.RenderPasses;
            var initialTools = owner.ToolBindingRenderCount;
            var initialPending = group?.PendingMetadataVisits ?? 0;
            var initialBytes = sink.PreparedBytes;
            var initialCharacters = sink.PreparedCharacters;
            sink.Delivered.Clear();
            for (var index = 0; index < count; index++)
            {
                var result = new FunctionResultContent($"call-{index:D4}", $"complete-result-{index:D4};\nlast line;");
                item.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = run, Contents = [result] });
                await model.DrainHistoryAsync();
                var update = Assert.Single(sink.Delivered, value => !value.Path.EndsWith("-summary", StringComparison.Ordinal));
                Assert.Equal(Target(index) + "-call", update.Path);
                Assert.Equal(ChatOutputUpdateLocation.After, update.Location);
                Assert.Equal(ChatOutputHtmlRenderer.RenderToolResult(Target(index), result), update.Html);
                Assert.DoesNotContain("file-", update.Html);
                Assert.True(owner.HasResultForCall(result.CallId));
                Assert.False(running.MessageSlots[^1].HasDomElement);
                if (group is not null)
                    Assert.Equal(Enumerable.Range(index + 1, count - index - 1).Select(value => $"tool-{value:D4}"), group.PendingToolNames);
                sink.Delivered.Clear();
            }
            Assert.Equal(0, owner.ContentIndexVisits - initialIndex);
            Assert.Equal(0, owner.RenderPasses - initialRenders);
            Assert.Equal(0, owner.ToolBindingRenderCount - initialTools);
            Assert.Equal(count, owner.SupplementalResultRenderCount);
            Assert.Equal(group is null ? 0 : count, (group?.PendingMetadataVisits ?? 0) - initialPending);
            Assert.Equal(sink.PreparedBytes, sink.DeliveredBytes);
            var totalIndex = running.MessageSlots.Sum(slot => slot.Model.ContentIndexVisits);
            var totalRenders = running.MessageSlots.Sum(slot => slot.Model.RenderPasses);
            var totalTools = running.MessageSlots.Sum(slot => slot.Model.ToolBindingRenderCount);
            var work = contents.Visits + totalIndex + totalRenders + totalTools +
                owner.SupplementalResultRenderCount + (group?.PendingMetadataVisits ?? 0) + running.RemovalRepairVisits;
            Assert.InRange(work, count, count * 100L);
            Assert.InRange(sink.PreparedBytes, count * 500L, count * 20000L);
            Assert.InRange(sink.PreparedCharacters, count * 500L, count * 40000L);
            Assert.InRange(sink.Commands, count, count * 3L + 10);
            output.WriteLine($"ACTUAL RUNNING n={count}; run={run ?? "null"}; mixed={mixed}; sourceVisits={contents.Visits}; " +
                $"totalIndex={totalIndex}; totalRenders={totalRenders}; totalToolRenders={totalTools}; resultRenders={owner.SupplementalResultRenderCount}; " +
                $"pendingVisits={group?.PendingMetadataVisits ?? 0}; metadata={running.RemovalRepairVisits}; TOTALwork={work}; " +
                $"initialBytes={initialBytes}; resultBytes={sink.PreparedBytes - initialBytes}; TOTALpreparedBytes={sink.PreparedBytes}; " +
                $"TOTALdeliveredBytes={sink.DeliveredBytes}; initialCharacters={initialCharacters}; TOTALpreparedCharacters={sink.PreparedCharacters}; commands={sink.Commands}");
            var measured = (work, sink.PreparedBytes, sink.PreparedCharacters);

            var replacement = new FunctionResultContent("call-0000", "complete replacement;\nterminal line;");
            item.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = run, Contents = [replacement] });
            await model.DrainHistoryAsync();
            var replaced = Assert.Single(sink.Patches);
            Assert.Equal(Target(0) + "-result", replaced.Path);
            Assert.Equal(replaced.Path, replaced.Occurrence);
            Assert.Equal(1, replaced.Revision);
            var expectedPatch = ChatOutputHtmlRenderer.PrepareToolResultPatch(Target(0), 1, replacement);
            Assert.Equal(expectedPatch, replaced);
            Assert.Contains("complete replacement;", replaced.BodyHtml);
            Assert.Contains("terminal line;", replaced.BodyHtml);
            var replacementContent = Assert.IsType<FunctionResultContent>(JsonSerializer.Deserialize<AIContent>(
                replaced.InspectorJson!, AIJsonUtilities.DefaultOptions));
            Assert.Equal(replacement.CallId, replacementContent.CallId);
            Assert.Equal(replacement.Result, Assert.IsType<JsonElement>(replacementContent.Result).GetString());
            Assert.Empty(sink.Delivered);
            Assert.Empty(sink.Removed);
            var complete = owner.BuildHtml();
            Assert.DoesNotContain("complete-result-0000;", complete);
            Assert.Contains(ChatOutputHtmlRenderer.RenderToolResult(Target(0), replacement), complete);
            var previousPosition = -1;
            for (var index = 0; index < count; index++)
            {
                var position = complete.IndexOf($"id=\"{Target(index)}-call\"", StringComparison.Ordinal);
                Assert.True(position > previousPosition);
                previousPosition = position;
                Assert.Contains($"file-{index:D4}", complete);
                if (index > 0) Assert.Contains(ChatOutputHtmlRenderer.RenderToolResult(Target(index),
                    new FunctionResultContent($"call-{index:D4}", $"complete-result-{index:D4};\nlast line;")), complete);
            }
            item.Items.RemoveAt(item.Items.Count - 1);
            await model.DrainHistoryAsync();
            Assert.DoesNotContain("complete replacement;", owner.BuildHtml());
            Assert.Contains("complete-result-0000;", owner.BuildHtml());
            runs.Remove(item);
            await model.DrainHistoryAsync();
            Assert.Empty(model.RunningModels);
            Assert.Empty(model.SharedSlotByCallId);
            sink.Delivered.Clear();
            sink.Patches.Clear();
            item.Items.Add(new() { Role = ChatRole.Tool, Contents = [replacement] });
            await model.DrainHistoryAsync();
            Assert.Empty(sink.Delivered);
            Assert.Empty(sink.Patches);
            return measured;
        }
        var smaller = await MeasureAsync(128);
        var larger = await MeasureAsync(256);
        Assert.InRange(larger.Work, smaller.Work, smaller.Work * 2.1);
        Assert.InRange(larger.Bytes, smaller.Bytes, smaller.Bytes * 2.1);
        Assert.InRange(larger.Characters, smaller.Characters, smaller.Characters * 2.1);
    }

    [AvaloniaFact]
    public async Task ActualRunning_ResultDeltas_RespectInlinePrecedenceFrozenPayloadRemovalReplayAndTerminalOwnership()
    {
        var item = new AgentChatRunningItem { AssistantRunId = "run" };
        AgentChatHistoryItem Calls(string argument) => new()
        {
            Role = ChatRole.Assistant, AssistantRunId = "run",
            Contents =
            [
                new FunctionCallContent("supplemental", "read", new Dictionary<string, object?> { ["path"] = argument }),
                new FunctionCallContent("inline", "write"),
                new FunctionResultContent("inline", "complete-inline-winner;"),
            ],
        };
        item.Items.Add(Calls("original-owned-path"));
        var history = new ObservableCollection<AgentChatHistoryItem>();
        var runs = new ObservableCollection<AgentChatRunningItem> { item };
        var sink = new PreparedRunningSink();
        using var model = new ChatOutputHtmlModel(history, runs, () => false, sink);
        await model.HistoryLoaded;
        var running = Assert.Single(model.RunningModels);
        var owner = Assert.Single(running.MessageSlots).Model;
        var originalCallId = Regex.Match(string.Concat(sink.Delivered.Select(update => update.Html)),
            "id=\"([^\"]+)-call\"").Groups[1].Value;
        Assert.NotEmpty(originalCallId);
        var payload = new Dictionary<string, object?> { ["text"] = "captured-full-result;\nlast line;" };
        item.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run", Contents =
            [new FunctionResultContent("supplemental", payload), new FunctionResultContent("inline", "supplemental-loser;")] });
        payload["text"] = "mutated-after-capture;";
        await model.DrainHistoryAsync();
        Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("mutated-after-capture;", StringComparison.Ordinal));
        Assert.DoesNotContain(sink.Delivered, update => update.Html.Contains("supplemental-loser;", StringComparison.Ordinal));
        // Remove without building a snapshot first: lazy bindings must still retire the result DOM.
        sink.Delivered.Clear();
        sink.Removed.Clear();
        item.Items.RemoveAt(1);
        await model.DrainHistoryAsync();
        // Removing a result restores pending index state, not authoritative execution activity.
        Assert.Empty(sink.Delivered);
        var group = Assert.IsType<ToolCallGroupHtmlModel>(running.MessageSlots[0].Group);
        Assert.Equal(["read"], group.PendingToolNames);
        Assert.Equal(originalCallId + "-result", Assert.Single(sink.Removed));
        Assert.Same(owner, Assert.Single(running.MessageSlots).Model);
        var removedBaseline = owner.BuildHtml();
        Assert.Contains("original-owned-path", removedBaseline);
        Assert.Contains("complete-inline-winner;", removedBaseline);
        Assert.DoesNotContain("captured-full-result;", removedBaseline);
        Assert.False(owner.HasResultForCall("supplemental"));
        item.Items.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run",
            Contents = [new FunctionResultContent("supplemental", "complete-final-result;\nterminal line;")] });
        await model.DrainHistoryAsync();
        item.Items[0] = Calls("replacement-owned-path");
        await model.DrainHistoryAsync();
        var complete = owner.BuildHtml();
        Assert.Contains("replacement-owned-path", complete);
        Assert.DoesNotContain("original-owned-path", complete);
        Assert.Contains("complete-final-result;", complete);
        Assert.Contains("complete-inline-winner;", complete);
        Assert.DoesNotContain("supplemental-loser;", complete);
        sink.Delivered.Clear();
        model.NotifyInsertionFailed(owner.ElementId);
        await model.DrainHistoryAsync();
        Assert.Contains("complete-final-result;", string.Concat(sink.Delivered.Select(value => value.Html)));
        Assert.Contains("complete-inline-winner;", string.Concat(sink.Delivered.Select(value => value.Html)));
        // Promote the exact complete turn, then release the running owner in the normal transaction.
        using (AgentChatProjectionBatch.Begin())
        {
            foreach (var message in item.Items) history.Add(message);
            runs.Remove(item);
        }
        await model.DrainHistoryAsync();
        Assert.Empty(model.RunningModels);
        var terminal = model.SharedSlotByCallId["supplemental"].Model;
        Assert.NotSame(owner, terminal);
        Assert.Contains("complete-final-result;", terminal.BuildHtml());
        Assert.Contains("complete-inline-winner;", terminal.BuildHtml());
        Assert.DoesNotContain("mutated-after-capture;", terminal.BuildHtml());
        sink.Delivered.Clear();
        model.Dispose();
        item.Items.Clear();
        history.Add(new() { Role = ChatRole.User, Contents = [new TextContent("retired-source;")] });
        await model.HistoryProjectionSettled;
        Assert.Empty(sink.Delivered);
    }

    [Theory]
    [InlineData("Message 73: investigate the session history and preserve ordered results.")]
    [InlineData("Unicode caf\u00e9 \u65e5\u672c\u8a9e \ud83d\ude00 and ordinary (parentheses).")]
    [InlineData("1. ordered item")]
    [InlineData("- list item")]
    [InlineData(" leading space")]
    [InlineData("trailing space ")]
    [InlineData("first\nsecond")]
    [InlineData("**bold** and _emphasis_")]
    [InlineData("<script>alert('x')</script>")]
    [InlineData("A & B")]
    [InlineData("```json\n{\"ok\":true}\n```")]
    public void TextRendering_PlainAndMarkdownParagraphs_MatchesMarkdig(string text)
    {
        var pipeline = new Markdig.MarkdownPipelineBuilder();
        Markdig.MarkdownExtensions.DisableHtml(pipeline);
        Markdig.MarkdownExtensions.UsePipeTables(pipeline);
        Markdig.MarkdownExtensions.UseAutoLinks(pipeline);
        var expected = Markdig.Markdown.ToHtml(text, pipeline.Build())
            .Replace("<pre>", "<pre class=\"chat-scroll-x\">", StringComparison.Ordinal)
            .Replace("<table>", "<table class=\"chat-scroll-x\">", StringComparison.Ordinal)
            .TrimEnd('\n', '\r');
        var html = ChatOutputHtmlRenderer.RenderContent("text", new TextContent(text), false, false)!;
        Assert.EndsWith(expected + "</div>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Markdown_RepeatedRendering_DoesNotRetainPreviousDocumentOrLoseExternalLinks()
    {
        for (var index = 0; index < 1000; index++)
        {
            var html = ChatOutputHtmlRenderer.RenderContent("text", new TextContent(
                $"**Message {index}** [source](https://example.com/{index})"), false, false)!;
            Assert.Contains($"<strong>Message {index}</strong>", html);
            Assert.Contains($"href=\"https://example.com/{index}\"", html);
            Assert.DoesNotContain($"<strong>Message {index - 1}</strong>", html);
        }
    }

    [AvaloniaFact]
    public async Task Restore_OneMillionMessages_AppliesAndPreparesProductionHtmlWithinThirtySeconds()
    {
        const int messageCount = 1_000_000;
        var setup = Stopwatch.StartNew();
        var messages = new ChatMessage[messageCount];
        var timestamp = new DateTimeOffset(2026, 11, 12, 0, 0, 0, TimeSpan.Zero);
        for (var index = 0; index < messages.Length; index++)
            messages[index] = new ChatMessage(
                index % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                $"Message {index}: investigate the session history and preserve ordered results.")
            {
                MessageId = $"persisted-message-{index}",
                CreatedAt = timestamp.AddTicks(index),
            };
        var store = new InMemoryAgentPersistenceStore();
        await store.StoreAsync(new StoreRequestAgent
        {
            Agent = new PersistedAgent { AgentSessionId = "million-message-acceptance" },
            NewMessages = messages,
        });
        setup.Stop();
        using var progress = new AgentStartupProgress();
        var notifications = 0;
        var maximumBatch = 0;
        progress.History.CollectionChanged += (_, change) =>
        {
            if (change.NewItems is { } items)
            {
                notifications++;
                maximumBatch = Math.Max(maximumBatch, items.Count);
            }
        };
        var sink = new CountingSink();
        var elapsed = Stopwatch.StartNew();
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = "million-message-acceptance",
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {"kind":"prompt","name":"million","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}
                """),
            ConfiguredStore = store,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
        }, progress.Observe);
        await chat.HistoryPopulated;
        var restoreMilliseconds = elapsed.Elapsed.TotalMilliseconds;
        progress.Dispose();
        double? firstPreparedChunkMilliseconds = null;
        using var model = new ChatOutputHtmlModel(chat.History, chat.RunningItems, () => false, sink,
            beforeDispatchHistoryChunk: () => firstPreparedChunkMilliseconds ??= elapsed.Elapsed.TotalMilliseconds);
        await model.HistoryLoaded;
        await model.DrainHistoryAsync();
        Assert.Equal(messageCount, model.LogicalHistoryCount);
        Assert.Equal(messageCount, model.HistoryMetadataVisits);
        Assert.InRange(model.HistorySlots.Count, 1, ChatOutputHtmlModel.HistoryChunkSize);
        Assert.Contains("Message 999999:", sink.NewestChunk);
        await model.NavigateHistoryAsync(0);
        Assert.Contains("Message 0:", sink.OldestChunk);
        Assert.Equal(Enumerable.Range(0, ChatOutputHtmlModel.HistoryChunkSize)
            .Select(index => $"virtual-history-{index}"), sink.AppliedIds);
        Assert.Equal(999999, await model.FindHistoryAsync("Message 999999:", 0));
        Assert.Equal(Enumerable.Range(messageCount - ChatOutputHtmlModel.HistoryChunkSize, ChatOutputHtmlModel.HistoryChunkSize)
            .Select(index => $"virtual-history-{index}"), sink.AppliedIds);
        elapsed.Stop();
        output.WriteLine($"EXACT messages={messageCount}; setup={setup.Elapsed.TotalMilliseconds:F3}ms; measured production restore+managed HTML ready={elapsed.Elapsed.TotalMilliseconds:F3}ms; working set={Process.GetCurrentProcess().WorkingSet64}; batches={notifications}; max batch={maximumBatch}. Native DOM application is a separate browser acceptance boundary.");
        output.WriteLine($"Restore={restoreMilliseconds:F3}ms; first prepared chunk={firstPreparedChunkMilliseconds:F3}ms.");
        if (store.LargestCanonicalCommitTimings is { } canonical)
            output.WriteLine($"Canonical rows={canonical.Rows}; prepare={canonical.Prepare.TotalMilliseconds:F3}ms; digest={canonical.Digest.TotalMilliseconds:F3}ms; order={canonical.Order.TotalMilliseconds:F3}ms; publish={canonical.Publish.TotalMilliseconds:F3}ms; ingress acknowledgement={store.CanonicalIngestionDuration.TotalMilliseconds:F3}ms.");
        Assert.Equal(messageCount, chat.History.Count);
        Assert.Equal(ChatOutputHtmlModel.HistoryChunkSize * 3, sink.Messages);
        Assert.Equal(messageCount, progress.HistoryItemVisits);
        Assert.Equal((messageCount + 4095) / 4096, notifications);
        Assert.InRange(maximumBatch, 1, 4096);
        for (var index = 0; index < messageCount; index++)
            Assert.Equal(messages[index].CreatedAt, chat.History[index].Timestamp);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(30),
            $"Exactly {messageCount} messages took {elapsed.Elapsed.TotalMilliseconds:F3}ms; must be strictly <30000ms.");
    }

    private sealed class CountingSink : IChatOutputHtmlSink
    {
        private readonly List<(string Id, string Html)> fragments = [];
        internal int Messages { get; private set; }
        internal string? NewestChunk { get; private set; }
        internal string OldestChunk => string.Concat(this.fragments.Select(fragment => fragment.Html));
        internal IEnumerable<string> AppliedIds => this.fragments.Select(fragment => fragment.Id);
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            var container = path == ChatOutputHtmlRenderer.HistoryContainerId;
            if (!container && !path.StartsWith("virtual-history-", StringComparison.Ordinal))
                return;
            this.NewestChunk ??= content;
            var remaining = content.AsSpan();
            const string marker = "class=\"chat-message ";
            while (remaining.IndexOf(marker, StringComparison.Ordinal) is var index && index >= 0)
            {
                this.Messages++;
                remaining = remaining[(index + marker.Length)..];
            }
            var roots = Regex.Matches(content, "<div id=\"(virtual-history-[0-9]+)\"[^>]*>");
            Assert.NotEmpty(roots);
            var incoming = roots.Cast<Match>().Select((root, index) =>
            {
                var end = index + 1 < roots.Count ? roots[index + 1].Index :
                    container && location == ChatOutputUpdateLocation.Replace
                        ? content.LastIndexOf("</div>", StringComparison.Ordinal) : content.Length;
                return (Id: root.Groups[1].Value, Html: content[root.Index..end]);
            }).ToArray();
            if (container)
            {
                Assert.True(location is ChatOutputUpdateLocation.Replace or ChatOutputUpdateLocation.Append);
                if (location == ChatOutputUpdateLocation.Replace) this.fragments.Clear();
                this.fragments.AddRange(incoming);
            }
            else
            {
                var index = this.fragments.FindIndex(fragment => fragment.Id == path);
                Assert.True(index >= 0, $"Missing applied history target: {path}");
                Assert.True(location is ChatOutputUpdateLocation.Before or ChatOutputUpdateLocation.After or ChatOutputUpdateLocation.Replace);
                if (location == ChatOutputUpdateLocation.After) index++;
                if (location == ChatOutputUpdateLocation.Replace) this.fragments.RemoveAt(index);
                this.fragments.InsertRange(index, incoming);
            }
            Assert.InRange(this.fragments.Count, 0, ChatOutputHtmlModel.HistoryChunkSize);
            Assert.Equal(this.fragments.Count, this.fragments.Select(fragment => fragment.Id).Distinct().Count());
        }
        public void RemoveContent(string path)
        {
            if (!path.StartsWith("virtual-history-", StringComparison.Ordinal)) return;
            var index = this.fragments.FindIndex(fragment => fragment.Id == path);
            Assert.True(index >= 0, $"Missing removed history target: {path}");
            this.fragments.RemoveAt(index);
        }
        public void ScrollToBottom() { }
        public void BeginBatch() { }
        public void EndBatch() { }
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(2000)]
    public void BuildHistoryRenderPlan_AlternatingCallsAndResults_UsesIndexedOwnership(int count)
    {
        var history = new List<AgentChatHistoryItem>(count * 2);
        for (var index = 0; index < count; index++)
        {
            history.Add(new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant,
                AssistantRunId = $"run-{index}",
                Contents = [new FunctionCallContent($"call-{index}", "read")],
            });
            history.Add(new AgentChatHistoryItem
            {
                Role = ChatRole.Tool,
                AssistantRunId = $"run-{index}",
                Contents = [new FunctionResultContent($"call-{index}", "complete")],
            });
        }
        var plan = ChatOutputHtmlModel.BuildHistoryRenderPlan(history, new Sink(), () => false);
        Assert.Equal(count * 2, plan.Slots.Length);
        Assert.Equal(count, plan.ResultOwnershipLookups);
        Assert.Equal(count * 2, plan.GroupExtractionVisits);
        for (var index = 0; index < count; index++)
        {
            Assert.Same(plan.Slots[index * 2], plan.SlotByCallId[$"call-{index}"]);
            Assert.False(plan.Slots[index * 2 + 1].HasDomElement);
        }
        foreach (var (start, end) in plan.Chunks)
            _ = ChatOutputHtmlModel.GenerateHistoryChunk(plan, start, end);
        Assert.Equal(count, plan.GroupMemberRenderVisits);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(2000)]
    public void Append_GroupedCalls_ReconcilesOnlyTailHeaders(int count)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>();
        var sink = new Sink();
        var slots = new List<RenderSlot>();
        using var transformer = Transformer(source, slots, sink, new(StringComparer.Ordinal));
        for (var index = 0; index < count; index++)
            source.Add(new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant,
                AssistantRunId = "one-run",
                Contents = [new FunctionCallContent($"call-{index}", "read")],
            });
        Assert.InRange(transformer.HeaderReconciliationVisits, count, count + 1);
        Assert.Equal(count, slots[0].Group!.CallCount);
        Assert.Equal(["read"], slots[0].Group!.DistinctToolNames);
    }

    private sealed class Sink : IChatOutputHtmlSink
    {
        public List<(string Path, string Html)> Updates { get; } = [];
        public int Removes { get; private set; }
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => this.Updates.Add((path, content));
        public void RemoveContent(string path) => this.Removes++;
        public void ScrollToBottom() { }
        public void BeginBatch() { }
        public void EndBatch() { }
    }

    [Theory]
    [InlineData(1000, 1)]
    [InlineData(2000, 1)]
    [InlineData(1000, 8)]
    [InlineData(2000, 8)]
    public void Running_ResultsTransparentChainsAndDistinctNames_UseLinearMetadataAndSummaryBytes(int count, int batchSize)
    {
        var source = new RangeSource();
        var sink = new Sink();
        var slots = new List<RenderSlot>();
        using var transformer = new ChatMessageHtmlTransformer(source, slots, sink, () => false,
            "container", ChatOutputHtmlRenderer.MessageId, ChatOutputHtmlRenderer.ToolGroupId,
            new(StringComparer.Ordinal), isRunning: true);
        for (var start = 0; start < count; start += batchSize)
        {
            var items = new List<AgentChatHistoryItem>();
            for (var index = start; index < Math.Min(count, start + batchSize); index++)
            {
                items.Add(new() { Role = ChatRole.Assistant, AssistantRunId = "run",
                    Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}")] });
                items.Add(new() { Role = ChatRole.Tool, AssistantRunId = "run",
                    Contents = [new FunctionResultContent($"call-{index}", "completed")] });
                items.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("")] });
            }
            source.Append(items.ToArray());
        }
        Assert.Equal(count * 3, slots.Count);
        Assert.Equal(count, slots[0].Group!.CallCount);
        Assert.Equal(count, slots[0].Group!.DistinctToolNames.Count);
        Assert.Empty(slots[0].Group!.PendingToolNames);
        Assert.All(slots.Where(slot => slot.Model.Source.Role == ChatRole.Tool), slot => Assert.False(slot.HasDomElement));
        var summaryBytes = sink.Updates.Where(update => update.Path.EndsWith("-summary", StringComparison.Ordinal))
            .Sum(update => (long)update.Html.Length);
        Assert.InRange(summaryBytes, 1, count * 4096L);
        Assert.InRange(transformer.AppendMetadataVisits, count, count * 12L);
        Assert.InRange(slots[0].Group!.PendingMetadataVisits, count, count * 6L);
        output.WriteLine($"LIVE managed calls={count}; batch={batchSize}; append metadata visits={transformer.AppendMetadataVisits}; pending visits={slots[0].Group!.PendingMetadataVisits}; summary bytes={summaryBytes}");
    }

    [Fact]
    public void Running_PendingNames_UnchangedPayloadRefreshPreservesEncounterOrder()
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 40).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant, AssistantRunId = "run",
                Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}")],
            }));
        var slots = new List<RenderSlot>();
        using var transformer = new ChatMessageHtmlTransformer(source, slots, new Sink(), () => false,
            "container", ChatOutputHtmlRenderer.MessageId, ChatOutputHtmlRenderer.ToolGroupId,
            new(StringComparer.Ordinal), isRunning: true);
        var expected = slots[0].Group!.PendingToolNames.ToArray();
        Assert.Equal(40, expected.Length);
        source[0] = source[0] with { Contents = [new FunctionCallContent("call-0", "tool-0",
            new Dictionary<string, object?> { ["path"] = "updated" })] };
        slots[0].Group!.RefreshSummary(slots[0].Model);
        Assert.Equal(expected, slots[0].Group!.PendingToolNames);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(2000)]
    public void Running_LongTransparentContextAndResultsInterval_UseIncrementalAnchors(int count)
    {
        var source = new RangeSource();
        var slots = new List<RenderSlot>();
        using var transformer = new ChatMessageHtmlTransformer(source, slots, new Sink(), () => false,
            "container", ChatOutputHtmlRenderer.MessageId, ChatOutputHtmlRenderer.ToolGroupId,
            new(StringComparer.Ordinal), isRunning: true);
        AgentChatHistoryItem Call(int index) => new() { Role = ChatRole.Assistant, AssistantRunId = "run",
            Contents = [new FunctionCallContent($"call-{index}", $"tool-{index}")] };
        source.Append([Call(0)]);
        source.Append(Enumerable.Range(0, count).Select(_ => new AgentChatHistoryItem
            { Role = ChatRole.Assistant, Contents = [new TextContent("")] }).ToArray());
        source.Append(Enumerable.Range(1, count).Select(Call).ToArray());
        source.Append([new() { Role = ChatRole.Tool, AssistantRunId = "run",
            Contents = Enumerable.Range(0, count + 1)
                .Select(index => (AIContent)new FunctionResultContent($"call-{index}", $"result-{index}")).ToArray() }]);
        Assert.Same(slots[0].Group, slots[^2].Group);
        Assert.Equal(count + 1, slots[0].Group!.CallCount);
        Assert.False(slots[^1].HasDomElement);
        Assert.Empty(slots[0].Group!.PendingToolNames);
        Assert.InRange(transformer.AppendMetadataVisits, count, count * 12L);
        output.WriteLine($"LIVE transparent/result interval n={count}; metadata visits={transformer.AppendMetadataVisits}");
    }

    private sealed class RangeSource : ObservableCollection<AgentChatHistoryItem>
    {
        internal void Append(AgentChatHistoryItem[] values)
        {
            var start = this.Count;
            foreach (var value in values) this.Items.Add(value);
            this.OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
                System.Collections.Specialized.NotifyCollectionChangedAction.Add, values, start));
        }
    }

    [Theory]
    [InlineData(256, false)]
    [InlineData(512, false)]
    [InlineData(256, true)]
    [InlineData(512, true)]
    public void MultiContent_BaselineRegroupAndReset_VisitContentsLinearly(int count, bool withResults)
    {
        var contents = new CountingContents(Enumerable.Range(0, count)
            .Select(index => (AIContent)new FunctionCallContent($"call-{index}", $"tool-{index}"))
            .Concat(withResults ? Enumerable.Range(0, count).SelectMany(index => new AIContent[]
                { new TextContent(" "), new FunctionResultContent($"call-{index}", $"result-{index};") }) : []));
        var item = new AgentChatHistoryItem { Role = ChatRole.Assistant, AssistantRunId = "run", Contents = contents };
        var source = new ObservableCollection<AgentChatHistoryItem> { item };
        var slots = new List<RenderSlot>();
        using var transformer = new ChatMessageHtmlTransformer(source, slots, new Sink(), () => false,
            "container", ChatOutputHtmlRenderer.MessageId, ChatOutputHtmlRenderer.ToolGroupId,
            new(StringComparer.Ordinal), isRunning: true);
        Assert.InRange(contents.Visits, count, count * 64L);
        if (withResults)
        {
            Assert.All(Enumerable.Range(0, count), index =>
                Assert.Equal(index == count - 1, slots[0].Model.HasResultForCall($"call-{index}")));
            var html = slots[0].Model.BuildHtml();
            var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
            Assert.Equal(count - 1, document.QuerySelectorAll("details.chat-tool").Length);
            Assert.Single(document.QuerySelectorAll("details.chat-tool-result"));
            var payloads = new Dictionary<string, string>();
            foreach (var result in document.QuerySelectorAll("details.chat-tool, details.chat-tool-result"))
            {
                using var json = JsonDocument.Parse(result.GetAttribute("data-details-target")!);
                payloads.Add(json.RootElement.GetProperty("CallId").GetString()!,
                    json.RootElement.GetProperty("Result").GetString()!);
            }
            Assert.All(Enumerable.Range(0, count), index => Assert.Equal($"result-{index};", payloads[$"call-{index}"]));
        }
        else Assert.Equal(count, slots[0].Group!.PendingToolNames.Count);
        var baseline = contents.Visits;
        source.Clear();
        source.Add(item);
        Assert.InRange(contents.Visits - baseline, count, count * 64L);
        output.WriteLine($"MULTI baseline n={count}; local results={withResults}; initial/reset content visits={baseline}/{contents.Visits - baseline}");
    }

    [Theory]
    [InlineData(256)]
    [InlineData(512)]
    public void MultiContent_SupplementalDeliveryAndPayloadReplacement_UpdatesOwnerOnce(int count)
    {
        var contents = new CountingContents(Enumerable.Range(0, count)
            .Select(index => (AIContent)new FunctionCallContent($"call-{index}", $"tool-{index}")));
        var source = new ObservableCollection<AgentChatHistoryItem>
        {
            new() { Role = ChatRole.Assistant, AssistantRunId = "run", Contents = contents },
        };
        var slots = new List<RenderSlot>();
        var sink = new Sink();
        using var transformer = new ChatMessageHtmlTransformer(source, slots, sink, () => false,
            "container", ChatOutputHtmlRenderer.MessageId, ChatOutputHtmlRenderer.ToolGroupId,
            new(StringComparer.Ordinal), isRunning: true);
        var owner = slots[0].Model;
        var group = slots[0].Group!;
        AgentChatHistoryItem Results(string value) => new() { Role = ChatRole.Tool, AssistantRunId = "run",
            Contents = Enumerable.Range(0, count).Select(index =>
                (AIContent)new FunctionResultContent($"call-{index}", $"{value}-{index};")).ToArray() };
        var visits = contents.Visits;
        var pending = group.PendingMetadataVisits;
        var renders = owner.RenderPasses;
        var indexed = owner.ContentIndexVisits;
        sink.Updates.Clear();
        source.Add(Results("first"));
        Assert.InRange(contents.Visits - visits, count, count * 16L);
        Assert.Equal(count, group.PendingMetadataVisits - pending);
        Assert.Equal(1, owner.RenderPasses - renders);
        Assert.Equal(count, owner.ContentIndexVisits - indexed);
        // Missing results do not indicate execution. Attaching them must not republish unchanged group chrome.
        Assert.Equal(count, sink.Updates.Count);
        for (var index = 0; index < count; index++)
        {
            Assert.Equal(ChatOutputHtmlRenderer.ContentId(owner.ElementId, index), sink.Updates[index].Path);
            Assert.Contains($"first-{index};", sink.Updates[index].Html);
        }
        Assert.False(slots[1].HasDomElement);
        Assert.Empty(group.PendingToolNames);
        output.WriteLine($"MULTI supplemental n={count}; owner content visits={contents.Visits - visits}; indexed contents={owner.ContentIndexVisits - indexed}; render passes={owner.RenderPasses - renders}; pending visits={group.PendingMetadataVisits - pending}; owner publications={sink.Updates.Count}; summary publications=0");
        visits = contents.Visits;
        pending = group.PendingMetadataVisits;
        renders = owner.RenderPasses;
        source[1] = Results("updated");
        Assert.InRange(contents.Visits - visits, count, count * 16L);
        Assert.Equal(count, group.PendingMetadataVisits - pending);
        Assert.Equal(1, owner.RenderPasses - renders);
        Assert.Contains($"updated-{count - 1};", owner.BuildGroupedMemberHtml());
        Assert.DoesNotContain("first-", owner.BuildGroupedMemberHtml());
    }

    [Theory]
    [InlineData(256)]
    [InlineData(512)]
    public void MultiContent_ManySeparatedCallRuns_VisitContentsLinearly(int count)
    {
        var contents = new CountingContents(Enumerable.Range(0, count)
            .Select(index => (AIContent)new FunctionCallContent($"prefix-{index}", "prefix"))
            .Concat(Enumerable.Range(0, count).SelectMany(index => new AIContent[]
                { new TextContent($"prose-{index};"), new FunctionCallContent($"tail-{index}", "tail") })));
        var model = new ChatMessageHtmlModel(0, "mixed", new()
            { Role = ChatRole.Assistant, AssistantRunId = "run", Contents = contents }, () => false, new Sink());
        Assert.InRange(contents.Visits, count, count * 32L);
        Assert.Equal(count * 3, model.ContentIndexVisits);
        output.WriteLine($"MULTI separated runs n={count}; content visits={contents.Visits}; index visits={model.ContentIndexVisits}");
    }

    [Fact]
    public void MultiContent_DuplicateIdsBarriersAndMutableRefresh_PreserveFirstLocalLastSupplementalResults()
    {
        var contents = new List<AIContent>
        {
            new FunctionCallContent("same", "read"), new TextContent(" "),
            new FunctionResultContent("same", "first-local;"),
            new FunctionResultContent("same", "second-local;"),
            new TextContent("visible-barrier;"), new FunctionResultContent("same", "past-barrier;"),
            new FunctionCallContent("other", "write"), new FunctionResultContent("same", "wrong-anchor;"),
            new FunctionCallContent("same", "read"), new FunctionResultContent("same", "later-local;"),
        };
        var model = new ChatMessageHtmlModel(0, "duplicates", new()
            { Role = ChatRole.Assistant, Contents = contents }, () => false, new Sink());
        var html = model.BuildHtml();
        Assert.Contains("first-local;", html);
        Assert.DoesNotContain("second-local;", html);
        Assert.DoesNotContain("past-barrier;", html);
        Assert.DoesNotContain("wrong-anchor;", html);
        Assert.DoesNotContain("later-local;", html);
        Assert.True(model.HasResultForCall("same"));
        contents.RemoveAll(content => content is FunctionResultContent);
        model.Refresh();
        Assert.False(model.HasResultForCall("same"));
        var payload = new Dictionary<string, object?> { ["value"] = "supplemental-v2" };
        var renders = model.RenderPasses;
        model.AddSupplementalResults([
            new FunctionResultContent("same", "superseded-v1"),
            new FunctionResultContent("same", payload)]);
        Assert.Equal(1, model.RenderPasses - renders);
        Assert.Contains("supplemental-v2", model.BuildHtml());
        Assert.DoesNotContain("superseded-v1", model.BuildHtml());
        payload["value"] = "supplemental-v3";
        model.Refresh();
        Assert.Contains("supplemental-v3", model.BuildHtml());
        Assert.DoesNotContain("supplemental-v2", model.BuildHtml());
    }

    private sealed class CountingContents(IEnumerable<AIContent> values) : IReadOnlyList<AIContent>
    {
        private readonly AIContent[] contents = values.ToArray();
        internal long Visits { get; private set; }
        public int Count => this.contents.Length;
        public AIContent this[int index] { get { this.Visits++; return this.contents[index]; } }
        public IEnumerator<AIContent> GetEnumerator()
        {
            foreach (var content in this.contents) { this.Visits++; yield return content; }
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this.GetEnumerator();
    }

    private static AgentChatHistoryItem MixedMessage(string callId, string text, string argument = "before", string result = """{"done":true}""")
        => new()
        {
            Role = ChatRole.Assistant,
            Contents =
            [
                new FunctionCallContent(callId, "read", new Dictionary<string, object?> { ["path"] = argument }),
                new FunctionResultContent(callId, result),
                new TextContent(text),
            ],
        };

    private static ChatMessageHtmlTransformer Transformer(
        ObservableCollection<AgentChatHistoryItem> source,
        List<RenderSlot> target,
        Sink sink,
        Dictionary<string, RenderSlot> sharedMap)
        => new(source, target, sink, () => true, "container",
            ChatOutputHtmlRenderer.MessageId, ChatOutputHtmlRenderer.ToolGroupId, sharedMap);

    [Theory]
    [InlineData(0)]
    [InlineData(3000)]
    public void TextDelta_WithHistoricalCalls_DoesNotScanHistoryOrReformatCompletedTools(int historyCount)
    {
        var history = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, historyCount).Select(index => MixedMessage($"historic-{index}", $"message-{index}")));
        var sink = new Sink();
        var sharedMap = new Dictionary<string, RenderSlot>(StringComparer.Ordinal);
        using var historyTransformer = Transformer(history, [], sink, sharedMap);
        var message = MixedMessage("live", "partial");
        var running = new ObservableCollection<AgentChatHistoryItem> { message };
        var slots = new List<RenderSlot>();
        using var transformer = Transformer(running, slots, sink, sharedMap);
        var initialRenders = slots[0].Model.ToolBindingRenderCount;
        var initialVisits = transformer.CallIndexRemovalVisits;
        sink.Updates.Clear();
        var watch = Stopwatch.StartNew();
        for (var index = 1; index <= 100; index++)
            running[0] = message with { Contents = [message.Contents[0], message.Contents[1], new TextContent($"partial-{index}")] };
        watch.Stop();
        var renders = slots[0].Model.ToolBindingRenderCount - initialRenders;
        var visits = transformer.CallIndexRemovalVisits - initialVisits;
        output.WriteLine($"H={historyCount}; 100 mixed text publications: {watch.Elapsed.TotalMilliseconds:F3}ms; tool renders={renders}; index removal visits={visits}; DOM updates={sink.Updates.Count}");
        Assert.Equal(100, sink.Updates.Count);
        Assert.Equal(0, renders);
        Assert.Equal(0, visits);
        Assert.Equal(historyCount + 1, sharedMap.Count);
    }

    [Fact]
    public void ToolPayload_SameIdsAndArgumentCount_UpdatesVisibleAndInspectorPayload()
    {
        var sink = new Sink();
        var model = new ChatMessageHtmlModel(0, "message", MixedMessage("call", "text"), () => true, sink);
        model.Update(MixedMessage("call", "text", argument: "after", result: """{"done":false}"""));
        var update = Assert.Single(sink.Updates);
        Assert.Contains("after", update.Html);
        Assert.Contains("false", update.Html);
        Assert.Contains("data-inspect", update.Html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ToolPayload_MutatedDictionaryLeaf_RendersCurrentValue(bool nested)
    {
        var values = new Dictionary<string, object?> { ["value"] = "before" };
        var arguments = nested
            ? new Dictionary<string, object?> { ["nested"] = values }
            : values;
        var call = new FunctionCallContent("call", "read", arguments);
        var source = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [call] };
        var sink = new Sink();
        var model = new ChatMessageHtmlModel(0, "message", source, () => true, sink);
        values["value"] = "after";
        model.Update(source with { Contents = [call] });
        Assert.Contains("after", Assert.Single(sink.Updates).Html);
        Assert.Equal(2, model.ToolBindingRenderCount);
    }

    [Fact]
    public void ToolPayload_SupplementalResultAndInspectorMetadataChanges_InvalidateBinding()
    {
        var call = new FunctionCallContent("call", "read");
        var source = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [call] };
        var sink = new Sink();
        var model = new ChatMessageHtmlModel(0, "message", source, () => true, sink) { IsInserted = true };
        model.AddSupplementalResult(new FunctionResultContent("call", "before"));
        sink.Updates.Clear();
        model.AddSupplementalResult(new FunctionResultContent("call", "after"));
        Assert.Contains("after", Assert.Single(sink.Updates).Html);
        call.AdditionalProperties = new() { ["metadata"] = "new-metadata" };
        sink.Updates.Clear();
        model.Update(source with { Contents = [call] });
        Assert.Contains("new-metadata", Assert.Single(sink.Updates).Html);
    }

    [Fact]
    public void ToolPayload_InformationalOnlyChanges_UpdateInspectorPayload()
    {
        var call = new FunctionCallContent("call", "read");
        var source = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [call] };
        var sink = new Sink();
        var model = new ChatMessageHtmlModel(0, "message", source, () => true, sink);

        call.InformationalOnly = true;
        model.Update(source with { Contents = [call] });
        Assert.Contains("\"InformationalOnly\": true", System.Net.WebUtility.HtmlDecode(Assert.Single(sink.Updates).Html));
        sink.Updates.Clear();
        call.InformationalOnly = false;
        model.Refresh();
        Assert.DoesNotContain("\"InformationalOnly\": true", System.Net.WebUtility.HtmlDecode(Assert.Single(sink.Updates).Html));
        Assert.Equal(3, model.ToolBindingRenderCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ToolPayload_AnnotationsAddedMutatedRemoved_UpdateInspectorAndRestoreReuse(bool annotateResult)
    {
        var call = new FunctionCallContent("call", "read");
        var result = new FunctionResultContent("call", "done");
        AIContent annotated = annotateResult ? result : call;
        var source = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [call, result] };
        var sink = new Sink();
        var model = new ChatMessageHtmlModel(0, "message", source, () => true, sink);
        var annotation = new CitationAnnotation { Title = "citation-before" };

        annotated.Annotations = [annotation];
        model.Update(source with { Contents = [call, result] });
        Assert.Contains("citation-before", Assert.Single(sink.Updates).Html);
        sink.Updates.Clear();
        annotation.Title = "citation-after";
        model.Refresh();
        var mutation = Assert.Single(sink.Updates).Html;
        Assert.Contains("citation-after", mutation);
        Assert.DoesNotContain("citation-before", mutation);
        sink.Updates.Clear();
        annotated.Annotations.Clear();
        model.Refresh();
        Assert.DoesNotContain("citation-after", Assert.Single(sink.Updates).Html);
        sink.Updates.Clear();
        annotated.Annotations = null;
        model.Refresh();
        Assert.Single(sink.Updates);
        var renders = model.ToolBindingRenderCount;
        sink.Updates.Clear();
        model.Update(source with { Contents = [call, result, new TextContent("text delta")] });
        Assert.Equal(renders, model.ToolBindingRenderCount);
        Assert.Single(sink.Updates);
    }

    [Fact]
    public void ToolPayload_LargeCompletedJson_TextDeltaSkipsPayloadFormatting()
    {
        var message = MixedMessage("call", "partial", result: "{\"output\":\"" + new string('x', 65536) + "\"}");
        var sink = new Sink();
        var model = new ChatMessageHtmlModel(0, "message", message, () => true, sink);
        var watch = Stopwatch.StartNew();
        for (var index = 0; index < 100; index++)
            model.Update(message with { Contents = [message.Contents[0], message.Contents[1], new TextContent($"text-{index}")] });
        watch.Stop();
        Assert.Equal(1, model.ToolBindingRenderCount);
        Assert.Equal(100, sink.Updates.Count);
        output.WriteLine($"64KiB completed JSON; 100 text updates: {watch.Elapsed.TotalMilliseconds:F3}ms; additional tool renders=0");
    }

    [Fact]
    public void CallIndex_RemovingOldOwner_PreservesReboundCallId()
    {
        var sink = new Sink();
        var map = new Dictionary<string, RenderSlot>(StringComparer.Ordinal);
        var first = new ObservableCollection<AgentChatHistoryItem> { MixedMessage("same", "first") };
        var second = new ObservableCollection<AgentChatHistoryItem> { MixedMessage("same", "second") };
        using var firstTransformer = Transformer(first, [], sink, map);
        var secondSlots = new List<RenderSlot>();
        using var secondTransformer = Transformer(second, secondSlots, sink, map);
        first.Clear();
        Assert.Same(secondSlots[0], map["same"]);
    }

    [Fact]
    public void RunningItems_ClearingThousandsOfGroupedCalls_RemovesGroupOnce()
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 2000).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent($"call-{index}", "read")],
                AssistantRunId = "run",
            }));
        var sink = new Sink();
        var slots = new List<RenderSlot>();
        var map = new Dictionary<string, RenderSlot>(StringComparer.Ordinal);
        using var transformer = Transformer(source, slots, sink, map);
        Assert.All(slots, slot => Assert.Same(slots[0].Group, slot.Group));
        sink.Updates.Clear();
        var watch = Stopwatch.StartNew();
        source.Clear();
        watch.Stop();
        output.WriteLine($"R=2000; grouped clear: {watch.Elapsed.TotalMilliseconds:F3}ms; updates={sink.Updates.Count}; removals={sink.Removes}; call-id visits={transformer.CallIndexRemovalVisits}");
        Assert.Empty(slots);
        Assert.Empty(map);
        Assert.Empty(sink.Updates);
        Assert.Equal(1, sink.Removes);
        Assert.Equal(2000, transformer.CallIndexRemovalVisits);
    }

    [Fact]
    public void History_TailPromotions_ReconcileOnlyNewRoleBoundaries()
    {
        var history = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, 3000).Select(index => MixedMessage($"historic-{index}", $"message-{index}")));
        var sink = new Sink();
        using var transformer = Transformer(history, [], sink, new(StringComparer.Ordinal));
        var visits = transformer.HeaderReconciliationVisits;
        var watch = Stopwatch.StartNew();
        for (var index = 0; index < 100; index++)
            history.Add(MixedMessage($"promoted-{index}", $"message-{index}"));
        watch.Stop();
        output.WriteLine($"H=3000; 100 tail promotions: {watch.Elapsed.TotalMilliseconds:F3}ms; header visits={transformer.HeaderReconciliationVisits - visits}");
        Assert.Equal(100, transformer.HeaderReconciliationVisits - visits);
    }

    [AvaloniaFact]
    public async Task InputBox_QuiescentThousandsOfMessages_DoesNotPublishTranscript()
    {
        var definition = AgentDefinitionLoader.LoadAgentFromJson("""
            {"kind":"prompt","name":"test","model":{"id":"echo","provider":"echo","apiType":"Echo"}}
            """);
        await using var chat = await AgentFactory.CreateAgentChatAsync(new CreateAgentChatRequest { AgentDefinition = definition });
        for (var index = 0; index < 3000; index++)
            chat.History.Add(MixedMessage($"historic-{index}", $"message-{index}"));
        var sink = new Sink();
        using var renderer = new ChatOutputHtmlModel(chat.History, chat.RunningItems, () => true, sink);
        await renderer.HistoryLoaded;
        var inputQueue = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var control = new QueueComposerControl { DataContext = inputQueue.DefaultComposer };
        var window = new Window { Content = control, Width = 600, Height = 300 };
        window.Show();
        try
        {
            var input = control.FindControl<TextBox>("InputBox")!;
            input.Focus();
            Dispatcher.UIThread.RunJobs();
            sink.Updates.Clear();
            var historyNotifications = 0;
            ((System.Collections.Specialized.INotifyCollectionChanged)chat.History).CollectionChanged += (_, _) => historyNotifications++;
            var watch = Stopwatch.StartNew();
            foreach (var character in "plain draft with no tools executing")
                input.RaiseEvent(new TextInputEventArgs
                {
                    RoutedEvent = InputElement.TextInputEvent,
                    Source = input,
                    Text = character.ToString(),
                });
            watch.Stop();
            Assert.Equal("plain draft with no tools executing", inputQueue.DefaultComposer.InputText);
            Assert.Empty(sink.Updates);
            Assert.Equal(0, historyNotifications);
            Assert.Empty(chat.RunningItems);
            output.WriteLine($"H=3000; real TextInput + PropertyChanged binding: {watch.Elapsed.TotalMilliseconds:F3}ms total; transcript publications=0; history notifications=0");

            input.Text = string.Empty;
            var message = MixedMessage("live", "partial", result: "{\"output\":\"" + new string('x', 65536) + "\"}");
            var running = chat.CreateRunningItem(message);
            await renderer.DrainHistoryAsync();
            sink.Updates.Clear();
            var publications = 0;
            running.Items.CollectionChanged += (_, _) => publications++;
            watch.Restart();
            var textIndex = 0;
            foreach (var character in "typing during text publication")
            {
                chat.UpdateRunningItem(running,
                    [message with { Contents = [message.Contents[0], message.Contents[1], new TextContent($"partial-{textIndex++}")] }]);
                input.RaiseEvent(new TextInputEventArgs
                {
                    RoutedEvent = InputElement.TextInputEvent,
                    Source = input,
                    Text = character.ToString(),
                });
                await renderer.DrainHistoryAsync();
            }
            watch.Stop();
            Assert.Equal("typing during text publication", inputQueue.DefaultComposer.InputText);
            Assert.Equal(textIndex, publications);
            Assert.Equal(textIndex, sink.Updates.Count);
            Assert.Equal(0, historyNotifications);
            output.WriteLine($"H=3000 +64KiB completed tool JSON; {textIndex} production UpdateRunningItem/TextInput pairs: {watch.Elapsed.TotalMilliseconds:F3}ms; text DOM updates={sink.Updates.Count}; no tools invoked");
            chat.CompleteRunningItem(running, writeToHistory: false);
        }
        finally
        {
            window.Close();
            inputQueue.Dispose();
        }
    }
}
