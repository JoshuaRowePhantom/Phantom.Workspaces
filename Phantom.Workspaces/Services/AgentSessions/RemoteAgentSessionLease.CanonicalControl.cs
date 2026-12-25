using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Services.AgentSessions;

internal sealed partial class RemoteAgentSessionLease
{
    private CanonicalReplayRetirementAuthority? CreateCanonicalRetirementAuthority(
        AttachmentState state, string token, string snapshotId,
        Phantom.Workspaces.Transport.MessageChannelRecoveryBank bank = Phantom.Workspaces.Transport.MessageChannelRecoveryBank.Read)
        => state.RecoveryScope is { } scope
            ? new(state.AttachmentGenerationId, scope.CreateRetirementAuthority(
                CanonicalReplayRetirementBinding.Serialize(this.SessionId, state.OwningProfileEntityId,
                    this.OwnershipGeneration, token, new(Guid.Empty, this.Epoch, state.AttachmentGenerationId,
                        snapshotId, state.DisplayGeneration, state.DisplayAllocationId), bank)))
            : null;

    private CanonicalReplayRetirementAuthority? CreateCanonicalQueryAuthority(
        AttachmentState state, string token, string snapshotId)
        => (state.Channel as Phantom.Workspaces.Transport.IMessageChannelRecoveryServer)?.SupportsRecoveryControl == true
            ? this.CreateCanonicalRetirementAuthority(state, token, snapshotId,
                Phantom.Workspaces.Transport.MessageChannelRecoveryBank.Query) : null;

    internal Phantom.Workspaces.Transport.MessageChannelRecoveryScope GetCanonicalRecoveryScope(
        CanonicalReplayRetirementRequest request, DisplayHistoryOperation? operation = null)
    {
        lock (this.gate)
        {
            var identity = request.Identity;
            var state = this.RequireCanonicalAttachment(request.Session, identity, operation, request.Ticket);
            if (state.BodyOrigin is { } body && body.Matches(identity) && body.Scope.Id == request.Ticket.ScopeId)
                return body.Scope;
            if (state.DisplayRootReleased || state.DisplayGeneration != identity.DisplayGeneration ||
                state.DisplayAllocationId != identity.AllocationId ||
                state.Presentation?.Snapshot.SnapshotId != identity.SnapshotId ||
                state.RecoveryScope is not { } scope || scope.Id != request.Ticket.ScopeId)
                throw new AgentSessionUnavailableException();
            return scope;
        }
    }

    internal Func<CancellationToken, Task>? BeforeCanonicalControlReadAsync { get; set; }

    private AttachmentState RequireCanonicalAttachment(AgentSessionOpenRequest session,
        CanonicalReplayControlIdentity identity, DisplayHistoryOperation? operation,
        Phantom.Workspaces.Transport.MessageChannelRecoveryTicket? ticket)
    {
        if (this.fenced || identity.RuntimeEpoch != this.Epoch ||
            !this.attachments.TryGetValue(session.AttachmentToken, out var state))
            throw new AgentSessionUnavailableException();
        if (state.Disconnected || state.InboundFenced ||
            state.AttachmentGenerationId != identity.AttachmentGenerationId)
        {
            // This is a refusal, not admission. Policy and signed Query authorization
            // precede this lookup; only the same private origin can report regrant-needed.
            if (operation == DisplayHistoryOperation.ToolReferences &&
                ticket is { Bank: Phantom.Workspaces.Transport.MessageChannelRecoveryBank.Read } &&
                state.BodyOrigin is { } body && body.MatchesOrigin(identity) && body.Scope.Id == ticket.ScopeId)
                throw new AgentToolReferenceAttachmentLostException();
            throw new AgentSessionUnavailableException();
        }
        return state;
    }

    internal CanonicalReplayRead OpenCanonicalReplayControl(CanonicalReplayControlRequest request,
        Phantom.Workspaces.Transport.MessageChannelRecoveryTicket? ticket = null)
    {
        lock (this.gate)
        {
            var identity = request.Identity;
            var state = this.RequireCanonicalAttachment(request.Session, identity, request.Operation, ticket);
            AgentToolBodyOrigin? bodyOrigin = null;
            ToolBodyOriginRegistration? bodyRegistration = null;
            AgentChatPresentationSource.Subscription? presentation = null;
            CancellationToken lifetime;
            if (state.BodyOrigin is { } body && body.Matches(identity))
            {
                if (request.Operation is not (DisplayHistoryOperation.Tool or DisplayHistoryOperation.ToolReferences) || ticket is null ||
                    ticket.Bank != Phantom.Workspaces.Transport.MessageChannelRecoveryBank.Read ||
                    ticket.ScopeId != body.Scope.Id)
                    throw new RemoteAgentProtocolException("A private tool origin cannot read ordinary history.");
                bodyOrigin = body.Origin;
                bodyRegistration = body;
                lifetime = bodyOrigin.LifetimeToken;
            }
            else
            {
                if (request.Operation == DisplayHistoryOperation.ToolReferences)
                    throw new RemoteAgentProtocolException("Tool-reference retirement requires its private body origin.");
                if (state.DisplayRootReleased || state.DisplayGeneration != identity.DisplayGeneration ||
                    state.DisplayAllocationId != identity.AllocationId ||
                    state.Presentation is not { } selected ||
                    selected.Snapshot.SnapshotId != identity.SnapshotId)
                    throw new AgentSessionUnavailableException();
                presentation = selected;
                lifetime = selected.LifetimeToken;
            }
            if (state.CanonicalControlOperations.Count >= 8 ||
                !state.CanonicalControlOperations.Add(identity.CommandId))
                throw new RemoteAgentProtocolException("Canonical control admission is full or duplicated.");
            if (bodyRegistration is not null) bodyRegistration.ReadTickets[ticket!.Slot] = ticket;
            return new(presentation, state.ReceiveCancellation.Token,
                this.commandAdmissionCancellation.Token, lifetime,
                this.BeforeCanonicalControlReadAsync, this.BeforeDisplayPageReadAsync, this.BeforeDisplayToolReadAsync, () =>
                {
                    lock (this.gate)
                    {
                        state.CanonicalControlOperations.Remove(identity.CommandId);
                    }
                }, bodyOrigin, bodyRegistration);
        }
    }

    internal sealed class CanonicalReplayRead(
        AgentChatPresentationSource.Subscription? presentation,
        CancellationToken attachmentCancellation,
        CancellationToken runtimeCancellation,
        CancellationToken presentationCancellation,
        Func<CancellationToken, Task>? beforeRead,
        Func<ReadAgentDisplayHistoryRequest, CancellationToken, Task>? beforePage,
        Func<ReadAgentDisplayToolPayloadRequest, CancellationToken, Task>? beforeTool,
        Action release, AgentToolBodyOrigin? bodyOrigin = null,
        ToolBodyOriginRegistration? bodyRegistration = null) : IDisposable
    {
        internal CancellationTokenSource CreateCancellation(CancellationToken cancellationToken)
            => CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, attachmentCancellation, runtimeCancellation, presentationCancellation);

        internal async Task<JsonElement> ReadAsync(
            CanonicalReplayControlRequest request,
            CancellationToken cancellationToken)
        {
            switch (request.Operation)
            {
                case DisplayHistoryOperation.ToolReferences:
                    var retirement = request.DisplayRequest?.Deserialize<RetireToolBodyReferences>(AgentSessionProtocolCodec.Options)
                        ?? throw new RemoteAgentProtocolException("Tool-reference retirement is missing.");
                    cancellationToken.ThrowIfCancellationRequested();
                    return JsonSerializer.SerializeToElement((bodyRegistration ??
                        throw new RemoteAgentProtocolException("Tool-reference retirement has no origin."))
                        .ReleaseReferences(retirement));
                case DisplayHistoryOperation.Changes:
                    var range = request.Range ?? throw new RemoteAgentProtocolException("Canonical range is missing.");
                    if (beforeRead is not null) await beforeRead(cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(await presentation!.ReadCanonicalChangesAsync(
                        range.After, range.Through, cancellationToken).ConfigureAwait(false), AIJsonUtilities.DefaultOptions);
                case DisplayHistoryOperation.Page:
                    var page = request.DisplayRequest?.Deserialize<ReadAgentDisplayHistoryRequest>(AIJsonUtilities.DefaultOptions)
                        ?? throw new RemoteAgentProtocolException("Canonical page request is missing.");
                    if (beforePage is not null) await beforePage(page, cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(await presentation!.ReadDisplayHistoryAsync(page, cancellationToken)
                        .ConfigureAwait(false), AIJsonUtilities.DefaultOptions);
                case DisplayHistoryOperation.Tool:
                    var tool = request.DisplayRequest?.Deserialize<ReadAgentDisplayToolPayloadRequest>(AIJsonUtilities.DefaultOptions)
                        ?? throw new RemoteAgentProtocolException("Canonical tool request is missing.");
                    if (beforeTool is not null) await beforeTool(tool, cancellationToken).ConfigureAwait(false);
                    var content = bodyOrigin is not null ? bodyOrigin.Read(tool, cancellationToken)
                        : await presentation!.ReadDisplayToolPayloadAsync(tool, cancellationToken).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement<AIContent>(content, AIJsonUtilities.DefaultOptions);
                default:
                    throw new RemoteAgentProtocolException("Unknown canonical private read operation.");
            }
        }

        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) == 0) release();
        }
    }
}
