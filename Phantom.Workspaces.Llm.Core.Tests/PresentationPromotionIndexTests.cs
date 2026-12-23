using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;
using Xunit.Abstractions;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class PresentationPromotionIndexTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(512, false)]
    [InlineData(1024, false)]
    [InlineData(512, true)]
    [InlineData(1024, true)]
    public async Task ActivePromotions_QueriesVisitOnlyRequestedOwnersAndTheirPromotions(int count, bool canonical)
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(Store(canonical), history);
        await source.InitializeAsync("promotion-query", CancellationToken.None);
        source.BeginRuntimePublication();
        history.AddRange(Enumerable.Range(0, count).Select(_ => Item("ordinary")).ToArray());
        var operations = new AgentRunningItems(new());
        var repeated = Item("same");
        var owner = operations.Create(repeated, repeated);
        var other = operations.Create(repeated);
        var tickets = operations.CapturePromotions(owner, 0, 2);
        history.AddPromoted([repeated, repeated], tickets);
        history.AddPromoted([repeated], operations.CapturePromotions(other, 0, 1));
        var snapshotWork = source.PromotionSnapshotWork;
        await using var view = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        Assert.InRange(source.PromotionSnapshotWork - snapshotWork, 0, 2);
        var expected = view.ActivePromotions([owner]);
        Assert.Equal([count, count + 1], expected.Select(row => row.Index));
        Assert.NotEqual(expected[0].Row.Position.Occurrence, expected[1].Row.Position.Occurrence);
        Assert.Equal(tickets.Select(ticket => ticket.Tokens.Message),
            expected.Select(row => row.Row.Promotion!.Tokens.Message));
        var before = source.PromotionQueryWork;
        for (var index = 0; index < count; index++)
            Assert.Equal(expected, view.ActivePromotions([owner]));
        var queryWork = source.PromotionQueryWork - before;
        output.WriteLine($"Local: canonical={canonical}, history={count}, queries={count}, requested-owners=1, returned-rows=2, metadata-visits={queryWork}");
        Assert.InRange(queryWork, count, 3L * count);
        before = source.PromotionQueryWork;
        Assert.Empty(view.ActivePromotions([]));
        Assert.Equal(before, source.PromotionQueryWork);
        var mutationWork = source.PromotionMutationWork;
        history.AddRange(Enumerable.Range(0, count).Select(_ => Item("later ordinary")).ToArray());
        Assert.Equal(count, source.PromotionMutationWork - mutationWork);
        var later = operations.Create(repeated);
        history.AddPromoted([repeated], operations.CapturePromotions(later, 0, 1));
        Assert.Empty(view.ActivePromotions([later]));
        Assert.Equal(expected, view.ActivePromotions([owner]));
        await using var following = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        Assert.Equal(2 * count + 3, Assert.Single(following.ActivePromotions([later])).Index);
        Assert.Equal(expected, following.ActivePromotions([owner]));
    }

    [Theory]
    [InlineData(512, false)]
    [InlineData(1024, false)]
    [InlineData(512, true)]
    [InlineData(1024, true)]
    public async Task ActivePromotions_StructuralEditsPreserveFrozenCutsAndExactOccurrenceRevisions(int count, bool canonical)
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(Store(canonical), history);
        await source.InitializeAsync("promotion-edits", CancellationToken.None);
        source.BeginRuntimePublication();
        history.AddRange(Enumerable.Range(0, count).Select(_ => Item("ordinary")).ToArray());
        var repeated = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent("same", "same",
                new Dictionary<string, object?> { ["complete"] = new string('x', 8192) })],
        };
        var operations = new AgentRunningItems(new());
        var owner = operations.Create(repeated, repeated);
        var other = operations.Create(repeated);
        var tickets = operations.CapturePromotions(owner, 0, 2);
        history.AddPromoted([repeated, repeated, repeated],
            [tickets[0], operations.CapturePromotions(other, 0, 1)[0], tickets[1]]);
        await using var original = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        var initial = original.ActivePromotions([owner, other]);
        Assert.Equal([count, count + 2, count + 1], initial.Select(row => row.Index));
        var first = initial[0].Row;
        var last = initial[1].Row;
        var secondOwner = initial[2].Row;
        var bodies = initial.Select(row => JsonSerializer.Serialize(row.Row.Item, AIJsonUtilities.DefaultOptions)).ToArray();
        Assert.Equal(3, initial.Select(row => row.Row.Position.Occurrence).Distinct().Count());
        Assert.Same(owner, first.Promotion!.Owner);
        Assert.Same(other, secondOwner.Promotion!.Owner);
        Assert.Equal(tickets[1].Tokens.Message, last.Promotion!.Tokens.Message);
        ((FunctionCallContent)repeated.Contents[0]).Arguments!["complete"] = "mutated producer";
        var views = new List<AgentChatPresentationSource.Subscription>();
        var cuts = new List<(int Index, AgentChatPresentationSource.Row Row)[]>();
        try
        {
            async Task CheckBody(AgentChatPresentationSource.Subscription view,
                AgentDisplayHistoryMessage projection, AgentChatPresentationSource.Row expected)
            {
                var reference = Assert.Single(projection.ToolPayloads);
                var body = await view.ReadDisplayToolPayloadAsync(new()
                {
                    AgentSessionId = view.Snapshot.AgentSessionId, Payload = reference,
                });
                Assert.Equal(JsonSerializer.Serialize<AIContent>(Assert.Single(expected.Item.Contents), AIJsonUtilities.DefaultOptions),
                    JsonSerializer.Serialize(body, AIJsonUtilities.DefaultOptions));
            }

            async Task Check(params (int Index, AgentChatPresentationSource.Row Row)[] expected)
            {
                var view = await source.SubscribeAsync(_ => { }, CancellationToken.None);
                views.Add(view);
                cuts.Add(expected);
                Assert.Equal(expected, view.ActivePromotions([owner, other]));
                var rows = new List<Phantom.Workspaces.Llm.Interfaces.AgentDisplayHistoryMessage>();
                Phantom.Workspaces.Llm.Interfaces.AgentDisplayHistoryPosition? before = null;
                do
                {
                    var page = await view.ReadDisplayHistoryAsync(new()
                    {
                        Snapshot = view.Snapshot, Before = before, MaximumMessages = 127,
                    }, CancellationToken.None);
                    rows.InsertRange(0, page.Messages);
                    before = page.Continuation;
                } while (before is not null);
                Assert.Equal(view.Snapshot.Count, rows.Count);
                foreach (var promoted in expected)
                {
                    Assert.Equal(promoted.Row.Position.Occurrence, rows[promoted.Index].Position.Occurrence);
                    Assert.Equal(promoted.Row.Revision, rows[promoted.Index].Revision);
                    Assert.Same(promoted.Row, Assert.Single(view.ActivePromotions([promoted.Row.Promotion!.Owner]),
                        row => row.Row.Position.Occurrence == promoted.Row.Position.Occurrence).Row);
                    await CheckBody(view, rows[promoted.Index], promoted.Row);
                }
                Assert.Equal(initial, original.ActivePromotions([owner, other]));
                Assert.Equal(bodies, original.ActivePromotions([owner, other])
                    .Select(row => JsonSerializer.Serialize(row.Row.Item, AIJsonUtilities.DefaultOptions)));
                for (var index = 0; index < views.Count; index++)
                    Assert.Equal(cuts[index], views[index].ActivePromotions([owner, other]));
            }

            var work = source.PromotionMutationWork;
            history.Insert(0, Item("inserted"));
            await Check((count + 1, first), (count + 3, last), (count + 2, secondOwner));
            history.RemoveAt(0);
            await Check((count, first), (count + 2, last), (count + 1, secondOwner));
            history.Insert(0, Item("inserted again"));
            await Check((count + 1, first), (count + 3, last), (count + 2, secondOwner));
            history.Move(count + 3, 1);
            await Check((count + 2, first), (1, last), (count + 3, secondOwner));
            history.Move(1, count + 3);
            await Check((count + 1, first), (count + 3, last), (count + 2, secondOwner));
            history.Move(count + 3, 1);
            await Check((count + 2, first), (1, last), (count + 3, secondOwner));
            history.RemoveAt(count + 3);
            await Check((count + 2, first), (1, last));
            history.Replace(count + 2, Item("replacement, not a promotion"));
            await Check((1, last));
            history.ReplaceAll([history[1], Item("reset")],
                [new(last.Position.Occurrence, last.Revision), null]);
            await Check((0, last));
            history.ReplaceAll([repeated]);
            await Check();
            var mutationWork = source.PromotionMutationWork - work;
            output.WriteLine($"Local: canonical={canonical}, history={count}, structural-mutations=10, initial-promotion-rows=3, metadata-visits={mutationWork}");
            Assert.InRange(mutationWork, 1, 100);
            var latePage = await original.ReadDisplayHistoryAsync(new() { Snapshot = original.Snapshot, MaximumMessages = 127 });
            foreach (var promoted in initial)
            {
                var row = Assert.Single(latePage.Messages,
                    row => row.Position.Occurrence == promoted.Row.Position.Occurrence);
                Assert.Equal(promoted.Row.Revision, row.Revision);
                await CheckBody(original, row, promoted.Row);
            }
        }
        finally
        {
            foreach (var view in views) await view.DisposeAsync();
        }
    }

    private static AgentChatHistoryItem Item(string text)
        => new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] };

    [Theory]
    [InlineData(512, false)]
    [InlineData(1024, false)]
    [InlineData(512, true)]
    [InlineData(1024, true)]
    public async Task StructuralMovesAndReceiptReset_ReuseImmutableBodiesWithoutReadingProducerContents(int count, bool canonical)
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(Store(canonical), history);
        await source.InitializeAsync("capture-reuse", CancellationToken.None);
        source.BeginRuntimePublication();
        history.AddRange(Enumerable.Range(0, count).Select(index => Item($"ordinary-{index}")).ToArray());
        var body = new string('p', count * 1024);
        var contents = new GuardedContents(
        [
            new FunctionCallContent("same", "synthetic",
                new Dictionary<string, object?> { ["complete"] = JsonSerializer.SerializeToElement(body) }),
            new FunctionResultContent("same", JsonSerializer.SerializeToElement(body)),
        ]);
        var repeated = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = contents };
        history.AddRange([repeated, repeated]);
        var receipts = source.CaptureOccurrences();
        var changes = new List<AgentChatPresentationSource.Append>();
        await using var original = await source.SubscribeAsync(changes.Add, CancellationToken.None);
        var originalPage = await original.ReadDisplayHistoryAsync(new()
            { Snapshot = original.Snapshot, MaximumMessages = 2 });
        Assert.Equal(2, originalPage.Messages.Length);
        Assert.NotEqual(receipts[count].Occurrence, receipts[count + 1].Occurrence);
        var expected = contents.Select(value => JsonSerializer.Serialize(value, AIJsonUtilities.DefaultOptions)).ToArray();
        var rows = source.CapturedSourceRows;
        var bytes = source.CapturedSourceByteEstimate;
        contents.ForbidReads = true;
        history.Move(count + 1, 0);
        var move = Assert.Single(changes);
        Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Move, move.Action);
        Assert.Equal(count + 1, move.OldIndex);
        Assert.Equal(0, move.NewIndex);
        Assert.Equal(1, move.OldCount);
        Assert.Empty(move.Rows);
        Assert.Equal(rows, source.CapturedSourceRows);
        Assert.Equal(bytes, source.CapturedSourceByteEstimate);
        history.ReplaceAll([repeated, repeated],
            [receipts[count + 1], receipts[count]]);
        Assert.Equal(rows, source.CapturedSourceRows);
        Assert.Equal(bytes, source.CapturedSourceByteEstimate);
        await using var reset = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        var resetPage = await reset.ReadDisplayHistoryAsync(new() { Snapshot = reset.Snapshot });
        Assert.Equal([receipts[count + 1].Occurrence, receipts[count].Occurrence],
            resetPage.Messages.Select(row => row.Position.Occurrence));
        foreach (var view in new[] { original, reset })
        {
            var page = await view.ReadDisplayHistoryAsync(new() { Snapshot = view.Snapshot, MaximumMessages = 2 });
            foreach (var row in page.Messages)
            {
                Assert.Equal(1, row.Revision);
                Assert.Equal(2, row.ToolPayloads.Length);
                foreach (var reference in row.ToolPayloads)
                {
                    var actual = await view.ReadDisplayToolPayloadAsync(new()
                    {
                        AgentSessionId = view.Snapshot.AgentSessionId, Payload = reference,
                    });
                    Assert.Equal(expected[reference.ContentIndex],
                        JsonSerializer.Serialize(actual, AIJsonUtilities.DefaultOptions));
                }
            }
        }
        var frozenRows = new List<AgentDisplayHistoryMessage>();
        AgentDisplayHistoryPosition? continuation = null;
        do
        {
            var page = await original.ReadDisplayHistoryAsync(new()
            {
                Snapshot = original.Snapshot, Before = continuation,
            });
            frozenRows.InsertRange(0, page.Messages);
            continuation = page.Continuation;
        } while (continuation is not null);
        Assert.Equal(receipts.Select(receipt => receipt.Occurrence),
            frozenRows.Select(row => row.Position.Occurrence));
        Assert.Equal(receipts.Select(receipt => receipt.Revision),
            frozenRows.Select(row => row.Revision));
        for (var index = 0; index < count; index++)
            Assert.Equal($"ordinary-{index}", Assert.IsType<TextContent>(
                Assert.Single(frozenRows[index].Message.Contents)).Text);
        output.WriteLine($"Capture reuse: canonical={canonical}, ordinary={count}, body-characters={body.Length}, move-and-receipt-reset captured-rows={source.CapturedSourceRows - rows}, capture-byte-estimate={source.CapturedSourceByteEstimate - bytes}");
    }

    private sealed class GuardedContents(AIContent[] values) : IReadOnlyList<AIContent>
    {
        internal bool ForbidReads { get; set; }
        public int Count => this.ForbidReads ? throw new InvalidOperationException("Unchanged producer contents were read.") : values.Length;
        public AIContent this[int index] => this.ForbidReads
            ? throw new InvalidOperationException("Unchanged producer contents were read.") : values[index];
        public IEnumerator<AIContent> GetEnumerator()
        {
            for (var index = 0; index < this.Count; index++) yield return this[index];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this.GetEnumerator();
    }

    private static IAgentDisplayHistoryStore Store(bool canonical)
        => canonical ? new InMemoryAgentPersistenceStore() : new LegacyDisplayStore();

    private sealed class LegacyDisplayStore : IAgentDisplayHistoryStore
    {
        private readonly InMemoryAgentPersistenceStore inner = new();
        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(ReadMessagesRequest request,
            CancellationToken cancellationToken = default) => this.inner.OpenDisplayHistoryAsync(request, cancellationToken);
        public ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request,
            CancellationToken cancellationToken = default) => this.inner.ReadDisplayHistoryAsync(request, cancellationToken);
        public ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request,
            CancellationToken cancellationToken = default) => this.inner.ReadDisplayToolPayloadAsync(request, cancellationToken);
        public ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot,
            CancellationToken cancellationToken = default) => this.inner.ReleaseDisplayHistoryAsync(snapshot, cancellationToken);
    }
}
