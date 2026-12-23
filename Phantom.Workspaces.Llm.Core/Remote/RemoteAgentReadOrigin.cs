namespace Phantom.Workspaces.Llm.Remote;

internal sealed record RemoteAgentReadOrigin(
    string AttachmentToken,
    string SnapshotId,
    long Generation,
    Guid AllocationId,
    Guid RecoveryScopeId,
    CanonicalReplayRetirementAuthority? RecoveryAuthority,
    CanonicalReplayRetirementAuthority? QueryRecoveryAuthority)
{
    internal static RemoteAgentReadOrigin FromDisplay(RemoteDisplayHistoryBinding binding)
        => new(binding.AttachmentToken, binding.Snapshot.SnapshotId, binding.DisplayGeneration,
            binding.AllocationId, binding.RecoveryScopeId, binding.RecoveryAuthority, binding.QueryRecoveryAuthority);
}

internal sealed record RemoteToolBodyOriginBinding(RuntimeEpoch RuntimeEpoch, RemoteAgentReadOrigin ReadOrigin);
