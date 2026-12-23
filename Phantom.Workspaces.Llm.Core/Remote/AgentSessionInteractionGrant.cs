using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Llm.Remote;

public sealed record AgentSessionInteractionGrant(
    string AgentSessionId, string OwningProfileEntityId, long OwnershipGeneration,
    string AttachmentToken, Guid AttachmentGenerationId, RuntimeEpoch RuntimeEpoch);

internal sealed class AgentSessionInteractionNegotiation(AgentSessionOpenRequest session, IMessageChannel channel)
{
    private bool initialized;
    internal bool Granted { get; private set; }

    internal void Validate(AgentSessionServerFrame frame)
    {
        if (!this.initialized && frame.Type == "session-restarting" &&
            session.ReplayCursor is not null && frame.InteractionGrant is null) return;
        if (this.initialized)
        {
            if (frame.InteractionGrant is not null)
                throw new RemoteAgentProtocolException("Interaction admission grant changed within one attachment.");
            return;
        }
        this.initialized = true;
        if (frame.InteractionGrant is not { } grant) return;
        if (!session.Capabilities.Contains(AgentSessionInteractionControl.Capability, StringComparer.Ordinal) ||
            channel is not IChannelRecoveryControlClient { SupportsRecoveryControl: true } ||
            grant.AgentSessionId != session.AgentSessionId ||
            !string.Equals(grant.OwningProfileEntityId, session.ExpectedOwningProfileEntityId, StringComparison.OrdinalIgnoreCase) ||
            grant.OwnershipGeneration != session.ExpectedOwnershipGeneration ||
            grant.AttachmentToken != session.AttachmentToken ||
            grant.AttachmentGenerationId == Guid.Empty || grant.AttachmentGenerationId != session.AttachmentGenerationId ||
            grant.RuntimeEpoch != frame.RuntimeEpoch)
            throw new RemoteAgentProtocolException("Interaction admission grant crossed its authenticated attachment.");
        this.Granted = true;
    }
}
