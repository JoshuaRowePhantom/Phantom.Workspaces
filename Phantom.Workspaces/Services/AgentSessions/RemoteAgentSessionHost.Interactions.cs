using System.Text;
using System.Text.Json;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Services.AgentSessions;

internal sealed partial class RemoteAgentSessionHost
{
    internal async Task<AgentSessionInteractionPage> InteractionAsync(TransportPeerIdentity peer,
        IMessageChannel admittedChannel, string operation, bool interrupt,
        AgentSessionInteractionRequest request, CancellationToken cancellationToken)
    {
        _ = AgentSessionProtocolCodec.SerializeOpen(request.Session);
        var delivery = request.DeliverySession ?? request.Session;
        _ = AgentSessionProtocolCodec.SerializeOpen(delivery);
        var command = AgentSessionProtocolCodec.DeserializeCommand(request.Command);
        if (!AgentSessionInteractionControl.Supports(command) ||
            request.Session.AttachmentGenerationId == Guid.Empty ||
            delivery.AttachmentGenerationId == Guid.Empty ||
            delivery.AgentSessionId != request.Session.AgentSessionId ||
            delivery.ExpectedOwningProfileEntityId != request.Session.ExpectedOwningProfileEntityId ||
            delivery.ExpectedOwnershipGeneration != request.Session.ExpectedOwnershipGeneration ||
            delivery.AttachmentToken != request.Session.AttachmentToken ||
            interrupt != (command is InterruptCommand) ||
            !request.Session.Capabilities.Contains(AgentSessionInteractionControl.Capability, StringComparer.Ordinal) ||
            !delivery.Capabilities.Contains(AgentSessionInteractionControl.Capability, StringComparer.Ordinal) ||
            Encoding.UTF8.GetByteCount(request.Command.GetRawText()) > AgentSessionInteractionControl.CommandByteLimit)
            throw new RemoteAgentProtocolException("Interaction does not match its negotiated command envelope.");
        if (!await this.AuthorizeAsync(peer, delivery, command is InterruptCommand
            ? AgentSessionAuthorizationOperation.Interrupt : AgentSessionAuthorizationOperation.Send, cancellationToken)
            .ConfigureAwait(false)) throw new AgentSessionUnavailableException();
        var runtime = await this.runtimeRegistry.TryGetAsync(request.Session.AgentSessionId,
            request.Session.ExpectedOwnershipGeneration, cancellationToken).ConfigureAwait(false)
            ?? throw new AgentSessionUnavailableException();
        var attachment = runtime.RequireInteractionAttachment(delivery, command.RuntimeEpoch, admittedChannel);
        var replayOnly = operation == "reconcile-agent-interaction" && request.Nonce != Guid.Empty;
        var replay = replayOnly ? runtime.FindInteractionCommandOutcome(request, command) : null;
        return await runtime.Interactions.RequestAsync(operation, request, command, async () =>
        {
            AgentSessionServerEvent? outcome = null;
            if (replayOnly)
            {
                // A reclaimed result owner is reconstructed only from the actual
                // runtime command journal, never by admitting an uncertain mutation.
                outcome = await (replay ?? throw new RemoteAgentProtocolException(
                    "The original interaction command outcome cannot be proven.")).ConfigureAwait(false);
            }
            else await this.HandleCommandAsync(peer, delivery, runtime, attachment, command,
                runtime.CommandAdmissionCancellation, value =>
                {
                    outcome = value;
                    return Task.CompletedTask;
                }, AgentSessionInteractionControl.Fingerprint(request.Session, command)).ConfigureAwait(false);
            if (runtime.BeforeInteractionOutcomeAsync is { } beforeOutcome)
                await beforeOutcome(runtime.CommandAdmissionCancellation).ConfigureAwait(false);
            return outcome switch
            {
                CommandCompletedEvent completed => new(Completion: completed),
                OperationErrorEvent failed => new(Error: failed.Error),
                _ => throw new RemoteAgentProtocolException("Interaction execution did not produce its actual outcome."),
            };
        }, runtime.CommandAdmissionCancellation, cancellationToken).ConfigureAwait(false);
    }
}
