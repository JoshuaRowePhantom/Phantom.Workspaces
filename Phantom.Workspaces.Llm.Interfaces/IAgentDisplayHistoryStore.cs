using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Interfaces;

/// <summary>
/// Bounded presentation reads, independent from the runtime's complete model context.
/// A snapshot must be released even when its reader is cancelled or retired.
/// </summary>
public interface IAgentDisplayHistoryStore
{
    ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(
        ReadMessagesRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(
        ReadAgentDisplayHistoryRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<AIContent> ReadDisplayToolPayloadAsync(
        ReadAgentDisplayToolPayloadRequest request,
        CancellationToken cancellationToken = default);

    ValueTask ReleaseDisplayHistoryAsync(
        AgentDisplayHistorySnapshot snapshot,
        CancellationToken cancellationToken = default);
}

/// <summary>Supports reopening the same immutable prefix after its original snapshot lease ends.</summary>
public interface IAgentDisplayHistoryPrefixStore : IAgentDisplayHistoryStore
{
    ValueTask<AgentDisplayRestoreMessage[]> ReadDisplayRestoreAsync(
        AgentDisplayHistorySnapshot snapshot,
        CancellationToken cancellationToken = default);

    /// <summary>Returns a byte-bounded prefix of the requested positions, in request order.</summary>
    ValueTask<AgentDisplayHistoryPage> ReadDisplayOccurrencesAsync(
        AgentDisplayHistorySnapshot snapshot,
        IReadOnlyList<AgentDisplayHistoryPosition> positions,
        CancellationToken cancellationToken = default);
}

public sealed record AgentDisplayRestoreMessage(AgentDisplayHistoryPosition Position, ChatMessage Message);

public sealed record AgentDisplayHistorySnapshot
{
    public required string AgentSessionId { get; init; }
    public required string SnapshotId { get; init; }
    public required long Count { get; init; }
    public AgentDisplayHistoryPosition? LastPosition { get; init; }
    public string? ReadTimestamp { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AgentCanonicalHistoryCursor? CanonicalCursor { get; init; }
}

public sealed record AgentDisplayHistoryPosition
{
    public required long Sequence { get; init; }
    public required string Occurrence { get; init; }
}

public sealed record AgentDisplayToolPayloadReference
{
    public required string Occurrence { get; init; }
    public required int ContentIndex { get; init; }
    public long Revision { get; init; } = 1;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginId { get; init; }
}

public sealed record AgentDisplayHistoryMessage
{
    public required AgentDisplayHistoryPosition Position { get; init; }
    public required ChatMessage Message { get; init; }
    public required AgentDisplayToolPayloadReference[] ToolPayloads { get; init; }
    public long Revision { get; init; } = 1;
}

public sealed record ReadAgentDisplayHistoryRequest
{
    public required AgentDisplayHistorySnapshot Snapshot { get; init; }
    public AgentDisplayHistoryPosition? Before { get; init; }
    public int MaximumMessages { get; init; } = 200;
    public int MaximumBytes { get; init; } = 4 * 1024 * 1024;
}

public sealed record AgentDisplayHistoryPage
{
    /// <summary>Each recent-first page is internally in chronological order.</summary>
    public required AgentDisplayHistoryMessage[] Messages { get; init; }
    public AgentDisplayHistoryPosition? Continuation { get; init; }
    public long LegacyPayloadBytesRead { get; init; }
}

public sealed record ReadAgentDisplayToolPayloadRequest
{
    public required string AgentSessionId { get; init; }
    public required AgentDisplayToolPayloadReference Payload { get; init; }
}
