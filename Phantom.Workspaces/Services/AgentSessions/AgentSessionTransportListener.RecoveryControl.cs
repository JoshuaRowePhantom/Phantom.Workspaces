using System.Text.Json;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Services.AgentSessions;

public sealed partial class AgentSessionTransportListener
{
    public async Task<JsonElement?> OnRecoveryControlAsync(JsonElement request, IMessageChannel admittedChannel,
        CancellationToken cancellationToken)
    {
        if (!request.TryGetProperty("type", out var type))
            return null;
        if (type.GetString() is "execute-agent-interaction" or "reconcile-agent-interaction" or
            "read-agent-interaction" or "ack-agent-interaction")
        {
            var interaction = request.GetProperty("request").Deserialize<AgentSessionInteractionRequest>(
                AgentSessionProtocolCodec.Options)
                ?? throw new RemoteAgentProtocolException("Interaction request is missing.");
            var peer = this.peerIdentityProvider.GetRequiredIdentity(admittedChannel);
            return JsonSerializer.SerializeToElement(await this.host.InteractionAsync(peer, admittedChannel,
                type.GetString()!, request.GetProperty("interrupt").GetBoolean(), interaction, cancellationToken)
                .ConfigureAwait(false), AgentSessionProtocolCodec.Options);
        }
        if (type.GetString() == "ack-agent-main-delivery")
        {
            var acknowledgement = request.GetProperty("request").Deserialize<AgentSessionMainDeliveryAcknowledgement>(
                AgentSessionProtocolCodec.Options)
                ?? throw new RemoteAgentProtocolException("MAIN admission acknowledgement is missing.");
            AgentSessionMainDeliveryReceipt receipt;
            try
            {
                var peer = this.peerIdentityProvider.GetRequiredIdentity(admittedChannel);
                receipt = await this.host.AcknowledgeMainDeliveryAsync(peer, acknowledgement,
                    admittedChannel, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is RemoteAgentProtocolException or AgentSessionUnavailableException)
            {
                receipt = new(acknowledgement.Nonce, acknowledgement.Through, new()
                {
                    Code = "main-admission-denied", Operation = "ack-agent-main-delivery", IsRetryable = false,
                    Message = "MAIN admission credit could not be authorized.",
                    CorrelationId = acknowledgement.Nonce,
                });
            }
            return JsonSerializer.SerializeToElement(receipt, AgentSessionProtocolCodec.Options);
        }
        if (type.GetString() != "retire-canonical-query") return null;
        var batch = request.GetProperty("request").Deserialize<CanonicalQueryRetirementBatch>(
            AgentSessionProtocolCodec.Options)
            ?? throw new RemoteAgentProtocolException("Query retirement batch is missing.");
        CanonicalQueryRetirementResult result;
        try
        {
            if (batch.Query.Ticket.Bank != MessageChannelRecoveryBank.Query ||
                batch.Read.Ticket.Bank != MessageChannelRecoveryBank.Read ||
                batch.Query.Session.AgentSessionId != batch.Read.Session.AgentSessionId ||
                batch.Query.Session.ExpectedOwningProfileEntityId != batch.Read.Session.ExpectedOwningProfileEntityId ||
                batch.Query.Session.ExpectedOwnershipGeneration != batch.Read.Session.ExpectedOwnershipGeneration)
                throw new RemoteAgentProtocolException("Query retirement crossed its issued ownership namespace.");
            var peer = this.peerIdentityProvider.GetRequiredIdentity(admittedChannel);
            var registry = (admittedChannel as IMessageChannelRecoveryServer)?.RecoveryRegistry
                ?? throw new AgentSessionUnavailableException();
            var query = await this.host.RetireCanonicalControlAsync(peer, batch.Query, cancellationToken, registry)
                .ConfigureAwait(false);
            var read = await this.host.RetireCanonicalControlAsync(peer, batch.Read, cancellationToken, registry)
                .ConfigureAwait(false);
            result = new(query, read);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            result = new(null, null, new()
            {
                Code = error is RemoteAgentProtocolException ? "canonical-retirement-invalid" : "canonical-retirement-failed",
                Operation = "retire-canonical-query", IsRetryable = false,
                Message = "The query allocation could not be retired.",
                CorrelationId = batch.Query.Ticket.AllocationId,
            });
        }
        return JsonSerializer.SerializeToElement(result, AgentSessionProtocolCodec.Options);
    }
}
