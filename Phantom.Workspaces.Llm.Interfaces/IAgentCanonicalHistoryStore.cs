using System.Collections.Specialized;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Interfaces;

/// <summary>Canonical presentation history, deliberately separate from the SDK transcript.</summary>
public interface IAgentCanonicalHistoryStore
{
    ValueTask<AgentCanonicalHistoryHead?> ReadCanonicalHeadAsync(
        string sessionId, CancellationToken cancellationToken = default);
    ValueTask<AgentCanonicalHistoryHead> ClaimCanonicalWriterAsync(
        string sessionId, AgentCanonicalHistoryHead? expected, Guid writerId,
        CancellationToken cancellationToken = default);
    ValueTask<AgentCanonicalHistoryHead> CommitCanonicalHistoryAsync(
        AgentCanonicalHistoryWrite request, CancellationToken cancellationToken = default);
    ValueTask<AgentCanonicalHistoryHead> DiscardTransientCanonicalHistoryAsync(
        AgentCanonicalHistoryHead head, CancellationToken cancellationToken = default);
    ValueTask<AgentDisplayHistorySnapshot> OpenCanonicalSnapshotAsync(
        string sessionId, AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken = default);
    ValueTask<AgentDisplayHistoryPage> ReadCanonicalPageAsync(
        ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default);
    ValueTask<AgentCanonicalHistoryChange[]> ReadCanonicalChangesAsync(
        string sessionId, AgentCanonicalHistoryCursor after, AgentCanonicalHistoryCursor through,
        int maximumChanges = 64, CancellationToken cancellationToken = default);
    ValueTask<ChatMessage> ReadCanonicalMessageAsync(
        string sessionId, Guid streamId, AgentCanonicalHistoryOccurrence occurrence,
        CancellationToken cancellationToken = default);
    ValueTask<AIContent> ReadCanonicalToolAsync(
        string sessionId, Guid streamId, AgentDisplayToolPayloadReference payload,
        CancellationToken cancellationToken = default);
}

public interface IAgentCanonicalHistoryIngestionStore
{
    ValueTask<AgentCanonicalHistoryHead> AdoptPendingCanonicalHistoryAsync(
        AgentCanonicalHistoryHead head, bool includeNewOccurrences, CancellationToken cancellationToken = default);
}

public sealed record AgentCanonicalHistoryCursor(Guid StreamId, long Version);
public sealed record AgentCanonicalHistoryOccurrence(
    AgentDisplayHistoryPosition Position, long Revision,
    AgentCanonicalHistoryPromotion? Promotion = null, bool IsTransient = false);
public sealed record AgentCanonicalHistoryPromotion(
    Guid OwnerId, long OwnerRevision, long MessageOccurrence, long[] ContentOccurrences, long LastContent);
public sealed record AgentCanonicalHistoryRow(
    AgentCanonicalHistoryOccurrence Occurrence, ChatMessage? Message)
{
    /// <summary>Authoritative existing immutable tool parts; null positions serialize the supplied content.</summary>
    public AgentCanonicalContentReference?[] ContentReferences { get; init; } = [];
}
public sealed record AgentCanonicalContentReference(string Occurrence, long Revision, int ContentIndex);
public sealed record AgentCanonicalHistoryMutation(
    NotifyCollectionChangedAction Action, int OldIndex, int NewIndex, int OldCount,
    AgentCanonicalHistoryRow[] Rows);
public sealed record AgentCanonicalHistoryWrite(
    string SessionId, Guid WriterId, Guid CommandId, AgentCanonicalHistoryCursor Expected,
    AgentCanonicalHistoryMutation Mutation);
public sealed record AgentCanonicalHistoryHead(
    string SessionId, AgentCanonicalHistoryCursor Cursor, Guid WriterId, Guid? RootId, int Count);
public sealed record AgentCanonicalHistoryChange(
    AgentCanonicalHistoryCursor Before, AgentCanonicalHistoryCursor After,
    NotifyCollectionChangedAction Action, int OldIndex, int NewIndex, int OldCount,
    AgentDisplayHistoryMessage[] Rows, AgentCanonicalHistoryPromotion?[] Promotions)
{
    public AgentCanonicalHistoryUnavailableRow[] UnavailableRows { get; init; } = [];
}

public sealed record AgentCanonicalHistoryUnavailableRow(int Offset, AgentCanonicalHistoryOccurrence Occurrence);

/// <summary>The committed transient marker survives, but its process-private body does not.</summary>
public sealed class AgentCanonicalHistoryTransientUnavailableException()
    : KeyNotFoundException("The committed transient canonical revision is no longer retained.");

/// <summary>Immutable indexed nodes and payloads become visible in the same commit as the head.</summary>
public interface IAgentCanonicalHistoryBackend
{
    ValueTask<AgentCanonicalHistoryHead?> ReadHeadAsync(string sessionId, CancellationToken cancellationToken);
    ValueTask<AgentCanonicalHistoryHead> ClaimAsync(string sessionId, AgentCanonicalHistoryHead? expected,
        Guid writerId, CancellationToken cancellationToken);
    ValueTask<AgentCanonicalHistoryCommit?> ReadCommandAsync(string sessionId, Guid streamId, Guid commandId,
        CancellationToken cancellationToken);
    ValueTask<AgentCanonicalHistoryCommit> ReadCommitAsync(string sessionId, AgentCanonicalHistoryCursor cursor,
        CancellationToken cancellationToken);
    ValueTask<AgentCanonicalHistoryHead> ReadVersionHeadAsync(string sessionId, AgentCanonicalHistoryCursor cursor,
        CancellationToken cancellationToken);
    ValueTask<AgentCanonicalOrderNode> ReadNodeAsync(string sessionId, Guid streamId, Guid nodeId,
        CancellationToken cancellationToken);
    ValueTask<AgentCanonicalHistoryHead> PublishAsync(AgentCanonicalHistoryPlan plan, CancellationToken cancellationToken);
    ValueTask<string> ReadPayloadAsync(string sessionId, Guid streamId, string occurrence, long revision,
        int part, CancellationToken cancellationToken);
    ValueTask<bool> ContainsOccurrenceAsync(string sessionId, Guid streamId, string occurrence,
        CancellationToken cancellationToken);
    ValueTask ValidateContentReferenceAsync(string sessionId, Guid streamId,
        AgentCanonicalContentReference reference, CancellationToken cancellationToken);
}

public sealed record AgentCanonicalOrderNode(
    Guid Id, AgentCanonicalHistoryOccurrence Value, uint Priority,
    Guid? Left, Guid? Right, int Count, int TransientCount);
public sealed record AgentCanonicalHistoryCommit(
    AgentCanonicalHistoryHead Head, Guid CommandId, string Digest,
    NotifyCollectionChangedAction Action, int OldIndex, int NewIndex, int OldCount,
    AgentCanonicalHistoryOccurrence[] Rows);
public sealed record AgentCanonicalHistoryBody(
    string Occurrence, long Revision, string Metadata, string Projection, string[] Contents, bool IsTransient = false)
{
    public AgentCanonicalContentReference?[] ContentReferences { get; init; } = [];
}
public sealed record AgentCanonicalHistoryPlan(
    AgentCanonicalHistoryHead Expected, AgentCanonicalHistoryCommit Commit,
    AgentCanonicalOrderNode[] Nodes, AgentCanonicalHistoryBody[] Bodies);
public sealed record AgentCanonicalHistoryCommitTimings(
    int Rows, TimeSpan Prepare, TimeSpan Digest, TimeSpan Order, TimeSpan Publish)
{
    public long SerializedPayloadCharacters { get; init; }
    public long SerializedContentCharacters { get; init; }
    public int ReferencedContentParts { get; init; }
    public long ReferencedProjectionCharacters { get; init; }
    public int FusedScalarDigestRows { get; init; }
    public int MaximumFusedDigestChunkBytes { get; init; }
}
