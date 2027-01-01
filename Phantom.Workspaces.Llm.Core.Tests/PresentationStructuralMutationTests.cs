using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class PresentationStructuralMutationTests
{
    [Theory]
    [InlineData(2000)]
    [InlineData(4000)]
    public async Task ReorderedSnapshot_ReadsBoundedAddressedBatchesInsteadOfOneStoreRoundtripPerRow(int count)
    {
        var store = new CountingPrefixStore();
        await store.Inner.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "batch" },
            NewMessages = Enumerable.Range(0, count).Select(index => new ChatMessage(ChatRole.User, "row-" + index)).ToArray(),
        });
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(store, history);
        await source.InitializeAsync("batch", CancellationToken.None);
        var receipts = (await source.ReadRestoreAsync(CancellationToken.None))!;
        history.AddRange(receipts.Select(row => new AgentChatHistoryItem
            { Role = row.Message.Role, Contents = row.Message.Contents.ToArray() }).ToArray());
        source.BeginRuntimePublication();
        history.Move(0, count - 1);
        await using var view = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        var rows = await ReadAll(view, 200);
        Assert.Equal(Enumerable.Range(1, count - 1).Select(index => "row-" + index).Append("row-0"),
            rows.Select(row => row.Message.Text));
        Assert.Equal(count / 200, store.AddressedReads);
        Assert.Equal(200, store.LargestBatch);
    }

    [Fact]
    public async Task StoreRestoreReceipt_PairsDuplicateOccurrencesWithTheirActualFencedPayloads()
    {
        var store = new InMemoryAgentPersistenceStore();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "paired" },
            NewMessages = [new(ChatRole.User, "equal"), new(ChatRole.User, "equal")],
        });
        var fence = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = "paired" });
        try
        {
            await store.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = "paired" },
                NewMessages = [new(ChatRole.User, "outside fence")],
            });
            var restored = await store.ReadDisplayRestoreAsync(fence);
            var page = await store.ReadDisplayHistoryAsync(new() { Snapshot = fence });
            Assert.Equal(page.Messages.Select(row => row.Position), restored.Select(row => row.Position));
            Assert.Equal(["equal", "equal"], restored.Select(row => row.Message.Text));
            Assert.Equal(2, restored.Select(row => row.Position.Occurrence).Distinct().Count());
            Assert.Equal(3, (await store.ReadMessagesAsync(new() { AgentSessionId = "paired" })).Length);
        }
        finally { await store.ReleaseDisplayHistoryAsync(fence); }
    }

    [Fact]
    public async Task CanonicalEdits_PreserveOldSnapshotsAndExplicitResetOccurrences()
    {
        var store = new InMemoryAgentPersistenceStore();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "edits" },
            NewMessages = [new(ChatRole.User, "same"), new(ChatRole.User, "same"),
                new(ChatRole.Assistant, "middle"), new(ChatRole.Assistant, "tail")],
        });
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(store, history);
        await source.InitializeAsync("edits", CancellationToken.None);
        var receipts = (await source.ReadRestoreAsync(CancellationToken.None))!;
        history.AddRange(receipts.Select(row => new AgentChatHistoryItem
        {
            Role = row.Message.Role, Contents = row.Message.Contents.ToArray(),
        }).ToArray());
        source.BeginRuntimePublication();
        var changes = new List<AgentChatPresentationSource.Append>();
        await using var original = await source.SubscribeAsync(changes.Add, CancellationToken.None);
        var before = await ReadAll(original);
        history.Replace(0, Item("revised"));
        history.Insert(1, Item("inserted"));
        history.RemoveAt(3);
        history.Move(2, 3);
        await using var edited = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        var after = await ReadAll(edited);
        Assert.Equal(["revised", "inserted", "tail", "same"], after.Select(row => row.Message.Text));
        Assert.Equal(before[0].Position.Occurrence, after[0].Position.Occurrence);
        Assert.Equal(before[1].Position.Occurrence, after[3].Position.Occurrence);
        Assert.Equal(before[3].Position.Occurrence, after[2].Position.Occurrence);
        Assert.Equal(before.Select(row => (row.Position, row.Message.Text)),
            (await ReadAll(original)).Select(row => (row.Position, row.Message.Text)));
        history.ReplaceAll([Item("tail"), Item("new reset row")],
            [new(before[3].Position.Occurrence, 1), null]);
        await using var reset = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        var resetRows = await ReadAll(reset);
        Assert.Equal(["tail", "new reset row"], resetRows.Select(row => row.Message.Text));
        Assert.Equal(before[3].Position.Occurrence, resetRows[0].Position.Occurrence);
        Assert.Equal(after.Select(row => (row.Position, row.Message.Text)),
            (await ReadAll(edited)).Select(row => (row.Position, row.Message.Text)));
        Assert.Equal(5, changes.Count);
    }

    private static AgentChatHistoryItem Item(string text)
        => new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] };

    private static async Task<AgentDisplayHistoryMessage[]> ReadAll(AgentChatPresentationSource.Subscription view,
        int maximumMessages = 2)
    {
        var rows = new List<AgentDisplayHistoryMessage>();
        AgentDisplayHistoryPosition? before = null;
        do
        {
            var page = await view.ReadDisplayHistoryAsync(new()
            {
                Snapshot = view.Snapshot, Before = before, MaximumMessages = maximumMessages,
            });
            rows.InsertRange(0, page.Messages);
            before = page.Continuation;
        } while (before is not null);
        return rows.ToArray();
    }

    private sealed class CountingPrefixStore : IAgentDisplayHistoryPrefixStore
    {
        internal InMemoryAgentPersistenceStore Inner { get; } = new();
        internal int AddressedReads;
        internal int LargestBatch;
        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(ReadMessagesRequest request,
            CancellationToken cancellationToken = default) => this.Inner.OpenDisplayHistoryAsync(request, cancellationToken);
        public ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request,
            CancellationToken cancellationToken = default) => this.Inner.ReadDisplayHistoryAsync(request, cancellationToken);
        public ValueTask<AgentDisplayRestoreMessage[]> ReadDisplayRestoreAsync(AgentDisplayHistorySnapshot snapshot,
            CancellationToken cancellationToken = default) => this.Inner.ReadDisplayRestoreAsync(snapshot, cancellationToken);
        public ValueTask<AgentDisplayHistoryPage> ReadDisplayOccurrencesAsync(AgentDisplayHistorySnapshot snapshot,
            IReadOnlyList<AgentDisplayHistoryPosition> positions, CancellationToken cancellationToken = default)
        {
            this.AddressedReads++;
            this.LargestBatch = Math.Max(this.LargestBatch, positions.Count);
            return this.Inner.ReadDisplayOccurrencesAsync(snapshot, positions, cancellationToken);
        }
        public ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request,
            CancellationToken cancellationToken = default) => this.Inner.ReadDisplayToolPayloadAsync(request, cancellationToken);
        public ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot,
            CancellationToken cancellationToken = default) => this.Inner.ReleaseDisplayHistoryAsync(snapshot, cancellationToken);
    }
}
