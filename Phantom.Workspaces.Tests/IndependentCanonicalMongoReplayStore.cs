using Microsoft.Extensions.AI;
using Phantom.Workspaces.Data.MongoDB;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Tests;

// Only replay uses the independently opened Mongo reader. The producer and admitted
// complete-body reads keep their original writer authority; no transient bytes are persisted.
internal sealed class IndependentCanonicalMongoReplayStore(
    MongoDbAgentPersistenceStore writer,
    MongoDbAgentPersistenceStore replayReader)
    : IAgentPersistenceStore, IAgentDisplayHistoryPrefixStore, IAgentDisplayHistoryWriter,
      IAgentCanonicalHistoryStore, IAgentCanonicalHistoryIngestionStore
{
    public ValueTask StoreAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
        => writer.StoreAsync(request, cancellationToken);

    public ValueTask<PersistedAgent?> RestoreAsync(RestoreRequest request, CancellationToken cancellationToken = default)
        => writer.RestoreAsync(request, cancellationToken);

    public ValueTask<ChatMessage[]> ReadMessagesAsync(ReadMessagesRequest request, CancellationToken cancellationToken = default)
        => writer.ReadMessagesAsync(request, cancellationToken);

    public ValueTask AddSubAgentLinkAsync(
        string parentSessionId, string childSessionId, CancellationToken cancellationToken = default)
        => writer.AddSubAgentLinkAsync(parentSessionId, childSessionId, cancellationToken);

    public ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(
        string parentSessionId, CancellationToken cancellationToken = default)
        => writer.ReadSubAgentChildIdsAsync(parentSessionId, cancellationToken);

    public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(
        ReadMessagesRequest request, CancellationToken cancellationToken = default)
        => writer.OpenDisplayHistoryAsync(request, cancellationToken);

    public ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(
        ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
        => writer.ReadDisplayHistoryAsync(request, cancellationToken);

    public ValueTask<AIContent> ReadDisplayToolPayloadAsync(
        ReadAgentDisplayToolPayloadRequest request, CancellationToken cancellationToken = default)
        => writer.ReadDisplayToolPayloadAsync(request, cancellationToken);

    public ValueTask ReleaseDisplayHistoryAsync(
        AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default)
        => writer.ReleaseDisplayHistoryAsync(snapshot, cancellationToken);

    public ValueTask<AgentDisplayRestoreMessage[]> ReadDisplayRestoreAsync(
        AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default)
        => writer.ReadDisplayRestoreAsync(snapshot, cancellationToken);

    public ValueTask<AgentDisplayHistoryPage> ReadDisplayOccurrencesAsync(
        AgentDisplayHistorySnapshot snapshot, IReadOnlyList<AgentDisplayHistoryPosition> positions,
        CancellationToken cancellationToken = default)
        => writer.ReadDisplayOccurrencesAsync(snapshot, positions, cancellationToken);

    public ValueTask<AgentDisplayHistoryCommit> StoreDisplayHistoryAsync(
        StoreRequestAgent request, CancellationToken cancellationToken = default)
        => writer.StoreDisplayHistoryAsync(request, cancellationToken);

    public ValueTask<AgentCanonicalHistoryHead?> ReadCanonicalHeadAsync(
        string sessionId, CancellationToken cancellationToken = default)
        => writer.ReadCanonicalHeadAsync(sessionId, cancellationToken);

    public ValueTask<AgentCanonicalHistoryHead> ClaimCanonicalWriterAsync(
        string sessionId, AgentCanonicalHistoryHead? expected, Guid writerId,
        CancellationToken cancellationToken = default)
        => writer.ClaimCanonicalWriterAsync(sessionId, expected, writerId, cancellationToken);

    public ValueTask<AgentCanonicalHistoryHead> CommitCanonicalHistoryAsync(
        AgentCanonicalHistoryWrite request, CancellationToken cancellationToken = default)
        => writer.CommitCanonicalHistoryAsync(request, cancellationToken);

    public ValueTask<AgentCanonicalHistoryHead> DiscardTransientCanonicalHistoryAsync(
        AgentCanonicalHistoryHead head, CancellationToken cancellationToken = default)
        => writer.DiscardTransientCanonicalHistoryAsync(head, cancellationToken);

    public ValueTask<AgentDisplayHistorySnapshot> OpenCanonicalSnapshotAsync(
        string sessionId, AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken = default)
        => writer.OpenCanonicalSnapshotAsync(sessionId, cursor, cancellationToken);

    public ValueTask<AgentDisplayHistoryPage> ReadCanonicalPageAsync(
        ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
        => writer.ReadCanonicalPageAsync(request, cancellationToken);

    public ValueTask<AgentCanonicalHistoryChange[]> ReadCanonicalChangesAsync(
        string sessionId, AgentCanonicalHistoryCursor after, AgentCanonicalHistoryCursor through,
        int maximumChanges = 64, CancellationToken cancellationToken = default)
        => replayReader.ReadCanonicalChangesAsync(sessionId, after, through, maximumChanges, cancellationToken);

    public ValueTask<ChatMessage> ReadCanonicalMessageAsync(
        string sessionId, Guid streamId, AgentCanonicalHistoryOccurrence occurrence,
        CancellationToken cancellationToken = default)
        => writer.ReadCanonicalMessageAsync(sessionId, streamId, occurrence, cancellationToken);

    public ValueTask<AIContent> ReadCanonicalToolAsync(
        string sessionId, Guid streamId, AgentDisplayToolPayloadReference payload,
        CancellationToken cancellationToken = default)
        => writer.ReadCanonicalToolAsync(sessionId, streamId, payload, cancellationToken);

    public ValueTask<AgentCanonicalHistoryHead> AdoptPendingCanonicalHistoryAsync(
        AgentCanonicalHistoryHead head, bool includeNewOccurrences, CancellationToken cancellationToken = default)
        => writer.AdoptPendingCanonicalHistoryAsync(head, includeNewOccurrences, cancellationToken);
}
