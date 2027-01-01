namespace Phantom.Workspaces.Llm.Interfaces;

/// <summary>Accepted append receipts use the same immutable identities as snapshot reads.</summary>
public interface IAgentDisplayHistoryWriter
{
    ValueTask<bool> SupportsDisplayHistoryWritesAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(true);

    ValueTask<AgentDisplayHistoryCommit> StoreDisplayHistoryAsync(
        StoreRequestAgent request, CancellationToken cancellationToken = default);
}

public sealed record AgentDisplayHistoryCommit
{
    public required string AgentSessionId { get; init; }
    public required AgentDisplayHistoryMessage[] Messages { get; init; }
}

public interface IAgentDisplayHistorySource
{
    ValueTask<IAgentDisplayHistorySubscription> SubscribeAsync(
        Func<AgentDisplayHistoryCommit, CancellationToken, Task> acceptLive,
        CancellationToken cancellationToken = default);
}

/// <summary>The snapshot and its subsequent accepted writes share one writer fence.</summary>
public interface IAgentDisplayHistorySubscription : IAsyncDisposable
{
    AgentDisplayHistorySnapshot Snapshot { get; }
    /// <summary>Reads borrow this subscription's fenced snapshot; they cannot open a newer fence.</summary>
    IAgentDisplayHistoryStore Store { get; }
    Task<Exception> Failure { get; }
    /// <summary>Release the snapshot after successful EOF/frontier reconciliation, retaining the live subscription.</summary>
    ValueTask CompleteSnapshotAsync();
}
