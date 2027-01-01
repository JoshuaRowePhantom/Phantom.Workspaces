using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Services.AgentSessions;

internal sealed partial class RemoteAgentSessionHost
{
    internal async Task<AgentSessionMainDeliveryReceipt> AcknowledgeMainDeliveryAsync(
        TransportPeerIdentity peer, AgentSessionMainDeliveryAcknowledgement request,
        IMessageChannel admittedChannel, CancellationToken cancellationToken)
    {
        _ = AgentSessionProtocolCodec.SerializeOpen(request.Session);
        if (!request.Session.Capabilities.Contains("main-admission-credit", StringComparer.Ordinal) ||
            request.Session.AttachmentGenerationId == Guid.Empty || request.Nonce == Guid.Empty || request.Through <= 0)
            throw new RemoteAgentProtocolException("MAIN admission credit requires negotiated attachment authority.");
        if (!await this.AuthorizeAsync(peer, request.Session, AgentSessionAuthorizationOperation.Send, cancellationToken)
            .ConfigureAwait(false)) throw new AgentSessionUnavailableException();
        var runtime = await this.runtimeRegistry.TryGetForMainAcknowledgementAsync(request.Session.AgentSessionId,
            request.Session.ExpectedOwnershipGeneration, cancellationToken).ConfigureAwait(false)
            ?? throw new AgentSessionUnavailableException();
        cancellationToken.ThrowIfCancellationRequested();
        return runtime.AcknowledgeMainDelivery(request, admittedChannel);
    }

    internal async Task ValidateQueryCarrierAsync(TransportPeerIdentity peer,
        CanonicalReplayRetirementRequest carrier, MessageChannelRecoveryTicket ticket,
        MessageChannelRecoveryRegistry registry, CancellationToken cancellationToken)
    {
        _ = AgentSessionProtocolCodec.SerializeOpen(carrier.Session);
        if (carrier.Ticket != ticket || ticket.Bank != MessageChannelRecoveryBank.Query ||
            carrier.Identity.CommandId != ticket.AllocationId || carrier.Authority is not { } authority ||
            carrier.Session.AttachmentGenerationId != carrier.Identity.AttachmentGenerationId ||
            authority.AttachmentGenerationId != carrier.Identity.AttachmentGenerationId)
            throw new RemoteAgentProtocolException("Query carrier does not match its issued allocation.");
        if (!await this.AuthorizeAsync(peer, carrier.Session, AgentSessionAuthorizationOperation.Send, cancellationToken)
            .ConfigureAwait(false)) throw new AgentSessionUnavailableException();
        try { registry.VerifyAuthority(authority.Credential, CanonicalReplayRetirementBinding.Serialize(carrier), ticket); }
        catch (MessageChannelRecoveryAuthorityException) { throw new AgentSessionUnavailableException(); }
    }

    internal async Task<Phantom.Workspaces.Transport.MessageChannelRecoveryReceipt> RetireCanonicalControlAsync(
        TransportPeerIdentity peer, CanonicalReplayRetirementRequest request, CancellationToken cancellationToken,
        MessageChannelRecoveryRegistry? authorityRegistry = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = AgentSessionProtocolCodec.SerializeOpen(request.Session);
        if (request.Identity.CommandId != request.Ticket.AllocationId ||
            request.Session.AttachmentGenerationId != request.Identity.AttachmentGenerationId)
            throw new RemoteAgentProtocolException("Canonical retirement requires its exact allocation ticket.");
        if (!await this.AuthorizeAsync(peer, request.Session, AgentSessionAuthorizationOperation.Send,
                cancellationToken).ConfigureAwait(false))
            throw new AgentSessionUnavailableException();
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Authority is { } authority)
        {
            if (authorityRegistry is null || authority.AttachmentGenerationId != request.Identity.AttachmentGenerationId)
                throw new AgentSessionUnavailableException();
            try
            {
                return await authorityRegistry.RetireAsync(authority.Credential,
                    CanonicalReplayRetirementBinding.Serialize(request), request.Ticket, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (MessageChannelRecoveryAuthorityException) { throw new AgentSessionUnavailableException(); }
        }
        var runtime = await this.runtimeRegistry.TryGetAsync(request.Session.AgentSessionId,
            request.Session.ExpectedOwnershipGeneration, cancellationToken).ConfigureAwait(false)
            ?? throw new AgentSessionUnavailableException();
        cancellationToken.ThrowIfCancellationRequested();
        var scope = runtime.GetCanonicalRecoveryScope(request);
        return await scope.RetireAsync(request.Ticket, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<RemoteAgentSessionLease.CanonicalReplayRead> OpenCanonicalReplayControlAsync(
        TransportPeerIdentity peer,
        CanonicalReplayControlRequest request,
        CancellationToken cancellationToken,
        MessageChannelRecoveryTicket? ticket = null)
    {
        _ = AgentSessionProtocolCodec.SerializeOpen(request.Session);
        if (request.Operation == DisplayHistoryOperation.Changes
            ? request.Range is null || request.DisplayRequest is not null
            : request.Operation is not (DisplayHistoryOperation.Page or DisplayHistoryOperation.Tool or DisplayHistoryOperation.ToolReferences) ||
                request.Range is not null || request.DisplayRequest is not { ValueKind: System.Text.Json.JsonValueKind.Object } ||
                ticket is null)
            throw new RemoteAgentProtocolException("Canonical read requires its exact operation and bounded allocation.");
        if (request.Identity.CommandId == Guid.Empty ||
            request.Identity.AttachmentGenerationId == Guid.Empty ||
            request.Session.AttachmentGenerationId != request.Identity.AttachmentGenerationId)
            throw new RemoteAgentProtocolException("Canonical control requires its attachment generation.");
        if (!await this.AuthorizeAsync(peer, request.Session, AgentSessionAuthorizationOperation.Send,
                cancellationToken).ConfigureAwait(false))
            throw new AgentSessionUnavailableException();
        cancellationToken.ThrowIfCancellationRequested();
        var runtime = await this.runtimeRegistry.TryGetAsync(request.Session.AgentSessionId,
            request.Session.ExpectedOwnershipGeneration, cancellationToken).ConfigureAwait(false)
            ?? throw new AgentSessionUnavailableException();
        cancellationToken.ThrowIfCancellationRequested();
        if (ticket is not null)
        {
            if (ticket.AllocationId != request.Identity.CommandId)
                throw new RemoteAgentProtocolException("Canonical open does not name its admitted transport ticket.");
            _ = runtime.GetCanonicalRecoveryScope(new(request.Session, request.Identity, ticket), request.Operation);
        }
        return runtime.OpenCanonicalReplayControl(request, ticket);
    }
}
