using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class AgentDisplayHistoryStoreTests
{
    [Fact]
    public async Task NullStore_DisplaySnapshotRemainsEmptyDespiteDiscardedRuntimeWrites()
    {
        var store = NullAgentPersistenceStore.Instance;
        var session = Guid.NewGuid().ToString("N");
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = session },
            NewMessages = [new(ChatRole.User, "discarded")],
        });
        var snapshot = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = session });
        try
        {
            Assert.Equal(0, snapshot.Count);
            var page = await store.ReadDisplayHistoryAsync(new() { Snapshot = snapshot });
            Assert.Empty(page.Messages);
            Assert.Null(page.Continuation);
            await Assert.ThrowsAsync<KeyNotFoundException>(async () => await store.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = session,
                Payload = new() { Occurrence = "missing", ContentIndex = 0 },
            }));
        }
        finally { await store.ReleaseDisplayHistoryAsync(snapshot); }
        await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            await store.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }));
    }

    [Fact]
    public void Serialization_RejectsInvalidLimitsAndNonToolPayloadsWithoutFallback()
    {
        var snapshot = new AgentDisplayHistorySnapshot { AgentSessionId = "session", SnapshotId = "snapshot", Count = 0 };
        Assert.Throws<ArgumentOutOfRangeException>(() => AgentDisplayHistorySerialization.PageLimits(new()
        {
            Snapshot = snapshot,
            MaximumMessages = 0,
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => AgentDisplayHistorySerialization.PageLimits(new()
        {
            Snapshot = snapshot,
            MaximumBytes = -1,
        }));
        var limits = AgentDisplayHistorySerialization.PageLimits(new()
        {
            Snapshot = snapshot,
            MaximumMessages = int.MaxValue,
            MaximumBytes = int.MaxValue,
        });
        Assert.Equal(200, limits.Messages);
        Assert.Equal(4 * 1024 * 1024, limits.Bytes);
        Assert.Throws<System.Text.Json.JsonException>(() =>
            AgentDisplayHistorySerialization.DeserializeProjection("null"));
        Assert.Throws<InvalidOperationException>(() =>
            AgentDisplayHistorySerialization.DeserializeToolPayload("null"));
    }
}
