using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ProductionMutationShapeTests(ITestOutputHelper output)
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionInnerChange_ReentrantRootRetirement_DoesNotReplayRetiredSubscription(bool reinsert)
    {
        var roots = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(roots);
        var running = producer.Create(Messages(1, false));
        var retired = false;
        running.Items.CollectionChanged += (_, _) =>
        {
            if (retired) return;
            retired = true;
            producer.Remove(running);
            if (reinsert) roots.Add(running);
        };
        using var model = new ChatOutputHtmlModel([], roots, () => false, new RecordingChatOutputHtmlSink());
        await model.HistoryLoaded;
        producer.Update(running, Messages(2, false, "changed"));
        await model.DrainHistoryAsync();
        if (reinsert)
            Assert.Equal(Json(running.Items), Json(Assert.Single(model.RunningModels).MessageSlots.Select(slot => slot.Model.Source)));
        else Assert.Empty(model.RunningModels);
        Assert.Equal(reinsert ? 2 : 0, model.CapturedRunningIdentityCount);
    }

    public static IEnumerable<object[]> Cases =>
        from n in new[] { 128, 256 }
        from shape in new[] { "prefix-shrink", "suffix", "middle", "alternating", "grow", "reverse", "duplicates",
            "duplicate-shrink", "rotate", "insert-middle", "remove-middle", "presentation", "category", "clear" }
        from mixed in new[] { false, true }
        select new object[] { n, shape, mixed };

    internal static AgentChatHistoryItem[] Messages(int n, bool mixed, string prefix = "old")
        => Enumerable.Range(0, n).Select(i => mixed && i % 4 == 2
            ? new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent($"{prefix}-{i}")] }
            : new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant, AssistantRunId = "run",
                Contents = [new FunctionCallContent($"{prefix}-{i}", "tool",
                    new Dictionary<string, object?> { ["value"] = $"{prefix}-{i}" })],
            }).ToArray();

    internal static AgentChatHistoryItem[] Change(AgentChatHistoryItem[] before, string shape, bool mixed)
    {
        var changed = Messages(before.Length, mixed, "new");
        return shape switch
        {
            "prefix-shrink" => changed.Take(before.Length / 2).ToArray(),
            "suffix" => before.Take(before.Length / 2).Concat(changed.Skip(before.Length / 2)).ToArray(),
            "middle" => before.Take(before.Length / 4).Concat(changed.Skip(before.Length / 4).Take(before.Length / 2))
                .Concat(before.Skip(before.Length * 3 / 4)).ToArray(),
            "alternating" => before.Select((item, index) => index % 2 == 0 ? changed[index] : item).ToArray(),
            "grow" => changed.Concat(Messages(before.Length / 2, mixed, "added")).ToArray(),
            "reverse" => before.Reverse().ToArray(),
            "duplicates" => before.Where((_, i) => i % 2 == 0).SelectMany(item => new[] { item, item }).ToArray(),
            "duplicate-shrink" => Enumerable.Repeat(before[0], before.Length / 2).ToArray(),
            "rotate" => before.Skip(before.Length / 2).Concat(before.Take(before.Length / 2)).ToArray(),
            "insert-middle" => before.Take(before.Length / 2).Concat(changed).Concat(before.Skip(before.Length / 2)).ToArray(),
            "remove-middle" => before.Take(before.Length / 4).Concat(before.Skip(before.Length * 3 / 4)).ToArray(),
            "presentation" => before.Select(item => item with
            {
                Contents = item.Contents.Select(content => content is FunctionCallContent call
                    ? (AIContent)new FunctionCallContent(call.CallId, call.Name,
                        new Dictionary<string, object?> { ["changed"] = true })
                    : new TextContent("changed")).ToArray(),
            }).ToArray(),
            "category" => before.Select((_, index) => new AgentChatHistoryItem
            {
                Role = index % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                Contents = [new TextContent($"category-{index}")],
            }).ToArray(),
            "clear" => [],
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
    }

    [AvaloniaTheory(Timeout = 30000)]
    [MemberData(nameof(Cases))]
    public async Task ProductionUpdate_AllMutationShapes_RepairOnceAndPreserveOccurrences(int n, string shape, bool mixed)
    {
        var roots = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(roots);
        var before = Messages(n, mixed);
        var running = producer.Create(before);
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel([], roots, () => false, sink);
        await model.HistoryLoaded;
        var projection = Assert.Single(model.RunningModels);
        var oldSlots = projection.MessageSlots.ToArray();
        var oldModels = oldSlots.Select(slot => slot.Model).ToArray();
        var oldGroups = oldSlots.Select(slot => slot.Group).ToArray();
        var oldTokens = running.OwnedItems.CaptureTokens();
        var visits = projection.RemovalRepairVisits;
        var formatting = oldSlots.Sum(slot => slot.Model.ToolBindingRenderCount);
        var operations = sink.Commands.Count;
        var after = Change(before, shape, mixed);
        producer.Update(running, after);
        await model.DrainHistoryAsync();
        Assert.Equal(Json(after), Json(projection.MessageSlots.Select(slot => slot.Model.Source)));
        Assert.Equal(after.Distinct(ReferenceEqualityComparer.Instance).Count(), model.CapturedRunningIdentityCount);
        for (var index = 0; index < after.Length; index++)
        {
            var oldIndex = Array.FindIndex(before, item => ReferenceEquals(item, after[index]));
            if (oldIndex >= 0 && after.Take(index).All(item => !ReferenceEquals(item, after[index])))
                Assert.Same(oldSlots[oldIndex], projection.MessageSlots[index]);
        }
        var repaired = projection.RemovalRepairVisits - visits;
        var formats = oldSlots.Concat(projection.MessageSlots).Distinct()
            .Sum(slot => slot.Model.ToolBindingRenderCount) - formatting;
        var emitted = sink.Commands.Count - operations;
        var bytes = sink.Commands.Skip(operations).Sum(command => Encoding.UTF8.GetByteCount(command.Content ?? ""));
        output.WriteLine($"MUTATION n={n}; shape={shape}; mixed={mixed}; repairs={repaired}; formats={formats}; ops={emitted}; bytes={bytes}");
        Assert.InRange(formats, 0, n * 4);
        Assert.InRange(repaired, 0, n * 48L);
        Assert.InRange(emitted, 0, n * 16);
        Assert.InRange(bytes, 0, n * 32768L);
        if (after.Length == 0) Assert.Equal(0, bytes);
        if (shape == "presentation")
        {
            Assert.Equal(0, formats);
            Assert.Equal(n, emitted);
            Assert.InRange(repaired, 0, n * 3L);
            AssertPresentation(sink.Commands.Skip(operations).ToArray(), after);
            var restoreStart = sink.Commands.Count;
            var restoreVisits = projection.RemovalRepairVisits;
            producer.Update(running, before);
            await model.DrainHistoryAsync();
            Assert.Equal(Json(before), Json(projection.MessageSlots.Select(slot => slot.Model.Source)));
            AssertPresentation(sink.Commands.Skip(restoreStart).ToArray(), before);
            Assert.InRange(projection.RemovalRepairVisits - restoreVisits, 0, n * 3L);
            Assert.Equal(formatting, projection.MessageSlots.Sum(slot => slot.Model.ToolBindingRenderCount));
        }

        void AssertPresentation(IReadOnlyList<SinkCommand> commands, AgentChatHistoryItem[] expected)
        {
            Assert.Equal(n, commands.Count);
            var tokens = running.OwnedItems.CaptureTokens();
            for (var index = 0; index < n; index++)
            {
                Assert.Same(oldSlots[index], projection.MessageSlots[index]);
                Assert.Same(oldModels[index], projection.MessageSlots[index].Model);
                Assert.Same(oldGroups[index], projection.MessageSlots[index].Group);
                Assert.Equal(oldTokens[index].Message, tokens[index].Message);
                Assert.Equal(oldTokens[index].Contents, tokens[index].Contents);
                var path = ChatOutputHtmlRenderer.ContentId(oldSlots[index].Model.ElementId, 0);
                var command = commands[index];
                Assert.Null(command.Move);
                if (expected[index].Contents[0] is FunctionCallContent call)
                {
                    Assert.Null(command.Content);
                    Assert.Null(command.Location);
                    var patch = Assert.IsType<ChatOutputToolContentPatch>(command.ToolPatch);
                    Assert.Equal(path + "-call", command.Path);
                    Assert.Equal(command.Path, patch.Occurrence);
                    using var payload = JsonDocument.Parse(patch.InspectorJson!);
                    Assert.Equal(call.CallId, payload.RootElement.GetProperty("CallId").GetString());
                    Assert.Equal(call.Name, payload.RootElement.GetProperty("Name").GetString());
                    Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(call.Arguments),
                        payload.RootElement.GetProperty("Arguments")));
                }
                else
                {
                    Assert.Null(command.ToolPatch);
                    Assert.Equal(path, command.Path);
                    Assert.Equal(ChatOutputUpdateLocation.Replace, command.Location);
                    Assert.Contains(((TextContent)expected[index].Contents[0]).Text, command.Content);
                }
            }
        }
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task ProductionDuplicatesAndDirectEdits_PreserveOccurrenceOrderAndReleaseOwnedIdentities()
    {
        var roots = new AgentChatRunningItemCollection();
        var producer = new AgentRunningItems(roots);
        var messages = Messages(2, false);
        var a = messages[0];
        var b = messages[1];
        var running = producer.Create([a, a, b, b]);
        using var model = new ChatOutputHtmlModel([], roots, () => false, new RecordingChatOutputHtmlSink());
        await model.HistoryLoaded;
        var projection = Assert.Single(model.RunningModels);
        var old = projection.MessageSlots.ToArray();
        producer.Update(running, [b, a, b, a]);
        await model.DrainHistoryAsync();
        Assert.Equal(new[] { old[3], old[1], old[2], old[0] }, projection.MessageSlots);
        Assert.Equal(2, model.CapturedRunningIdentityCount);
        running.Items.Move(0, 3);
        await model.DrainHistoryAsync();
        Assert.Same(old[3], projection.MessageSlots[3]);
        using (AgentChatProjectionBatch.Begin())
        {
            running.Items.Move(0, 3);
            running.Items.Move(0, 2);
        }
        await model.DrainHistoryAsync();
        Assert.Equal(new[] { old[0], old[3], old[2], old[1] }, projection.MessageSlots);
        running.Items.Insert(2, Messages(1, false, "inserted")[0]);
        await model.DrainHistoryAsync();
        Assert.Equal(Json(running.Items), Json(projection.MessageSlots.Select(slot => slot.Model.Source)));
        Assert.Equal(3, model.CapturedRunningIdentityCount);
        running.Items[2] = Messages(1, false, "replacement")[0];
        running.Items.RemoveAt(0);
        await model.DrainHistoryAsync();
        Assert.Equal(Json(running.Items), Json(projection.MessageSlots.Select(slot => slot.Model.Source)));
        running.Items.Clear();
        await model.DrainHistoryAsync();
        Assert.Empty(projection.MessageSlots);
        Assert.Equal(0, model.CapturedRunningIdentityCount);
        running.Items.Add(a);
        await model.DrainHistoryAsync();
        Assert.Single(projection.MessageSlots);
        Assert.Equal(1, model.CapturedRunningIdentityCount);
        producer.Remove(running);
        await model.DrainHistoryAsync();
        Assert.Empty(model.RunningModels);
        Assert.Equal(0, model.CapturedRunningIdentityCount);
    }

    private static string Json(IEnumerable<AgentChatHistoryItem> items)
        => JsonSerializer.Serialize(items, AIJsonUtilities.DefaultOptions);
}
