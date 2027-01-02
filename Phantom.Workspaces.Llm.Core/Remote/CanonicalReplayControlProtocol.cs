namespace Phantom.Workspaces.Llm.Remote;

internal sealed record RetireToolBodyReferences(
    long ThroughSequence,
    Phantom.Workspaces.Llm.Interfaces.AgentDisplayToolPayloadReference[] References);

internal sealed record CanonicalReplayControlIdentity(
    Guid CommandId,
    RuntimeEpoch RuntimeEpoch,
    Guid AttachmentGenerationId,
    string SnapshotId,
    long DisplayGeneration,
    Guid AllocationId);

internal sealed record CanonicalReplayControlRequest(
    AgentSessionOpenRequest Session,
    CanonicalReplayControlIdentity Identity,
    ReadCanonicalDisplayChanges? Range,
    DisplayHistoryOperation Operation = DisplayHistoryOperation.Changes,
    System.Text.Json.JsonElement? DisplayRequest = null);

internal sealed record CanonicalReplayRetirementRequest(
    AgentSessionOpenRequest Session,
    CanonicalReplayControlIdentity Identity,
    Phantom.Workspaces.Transport.MessageChannelRecoveryTicket Ticket,
    CanonicalReplayRetirementAuthority? Authority = null);

internal sealed record CanonicalReplayRetirementAuthority(
    Guid AttachmentGenerationId, Phantom.Workspaces.Transport.MessageChannelRecoveryAuthority Credential);

internal sealed record CanonicalQueryRetirementBatch(
    CanonicalReplayRetirementRequest Query, CanonicalReplayRetirementRequest Read);
internal sealed record CanonicalQueryRetirementResult(
    Phantom.Workspaces.Transport.MessageChannelRecoveryReceipt? Query,
    Phantom.Workspaces.Transport.MessageChannelRecoveryReceipt? Read,
    RemoteAgentOperationError? Error = null);

internal static class CanonicalReplayRetirementBinding
{
    internal static string Serialize(string sessionId, string ownerProfile, long ownershipGeneration,
        string attachmentToken, CanonicalReplayControlIdentity identity,
        Phantom.Workspaces.Transport.MessageChannelRecoveryBank bank = Phantom.Workspaces.Transport.MessageChannelRecoveryBank.Read)
        => System.Text.Json.JsonSerializer.Serialize(new
        {
            SessionId = sessionId, OwnerProfile = ownerProfile, OwnershipGeneration = ownershipGeneration,
            AttachmentToken = attachmentToken, identity.RuntimeEpoch, identity.AttachmentGenerationId,
            identity.SnapshotId, identity.DisplayGeneration, identity.AllocationId, Bank = bank,
        }, AgentSessionProtocolCodec.Options);

    internal static string Serialize(CanonicalReplayRetirementRequest request)
        => Serialize(request.Session.AgentSessionId, request.Session.ExpectedOwningProfileEntityId,
            request.Session.ExpectedOwnershipGeneration, request.Session.AttachmentToken, request.Identity, request.Ticket.Bank);
}

internal enum CanonicalReplayControlKind { Cancel, Finish, Result, Drained, Retired }

internal sealed record CanonicalReplayControlMessage(
    CanonicalReplayControlIdentity Identity,
    CanonicalReplayControlKind Kind,
    System.Text.Json.JsonElement? Result = null,
    RemoteAgentOperationError? Error = null);
