using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Llm.Remote;

public sealed partial class RemoteAgentSessionClient
{
    private readonly object interactionGate = new();
    private readonly SemaphoreSlim[] interactionSlots = [new(6, 6), new(2, 2)];
    private readonly AgentSessionInteractionByteBudget[] interactionBytes = [new(), new()];
    private readonly HashSet<Task> interactionOperations = [];
    private readonly ProjectionOwnershipAccounting interactionCommandOwnership = new();
    internal ProjectionOwnershipSnapshot InteractionCommandOwnership => this.interactionCommandOwnership.Snapshot;
    internal ProjectionOwnershipSnapshot[] InteractionBodyOwnership => this.interactionBytes.Select(bank => bank.Ownership).ToArray();
    internal Func<AgentSessionCommand, CommandCompletedEvent, Guid, Task>? ApplyInteractionOutcomeAsync { get; set; }
    internal Func<Task>? BeforeInteractionCarrierRejoinAsync { get; set; }

    private bool TrySendInteraction(AgentSessionCommand command, CancellationToken caller,
        out Task<CommandCompletedEvent> completion)
    {
        completion = null!;
        var session = this.canonicalControlOpenRequest;
        if (session is null || !session.Capabilities.Contains(AgentSessionInteractionControl.Capability, StringComparer.Ordinal) ||
            !AgentSessionInteractionControl.Supports(command)) return false;
        if (this.channel is { } channel && channel is not IChannelRecoveryControlClient { SupportsRecoveryControl: true })
            return false;
        var encoded = AgentSessionProtocolCodec.SerializeCommand(command);
        if (Encoding.UTF8.GetByteCount(encoded.GetRawText()) > AgentSessionInteractionControl.CommandByteLimit)
            return false;
        this.ThrowIfDisposed();
        caller.ThrowIfCancellationRequested();
        RecoveryCarrier carrier;
        lock (this.recoveryCarrierGate)
        {
            carrier = this.recoveryCarrier is { } current && current.Generation == session.AttachmentGenerationId
                ? current : throw new EndOfStreamException("No admitted interaction carrier is available.");
            if (!carrier.InteractionGranted) return false;
        }
        var bank = command is InterruptCommand ? 1 : 0;
        if (!this.interactionSlots[bank].Wait(0))
            throw new TransportException("Interaction application ownership capacity is full.");
        var owned = new TaskCompletionSource<CommandCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (this.interactionGate)
        {
            if (this.disposed)
            {
                this.interactionSlots[bank].Release();
                throw new ObjectDisposedException(nameof(RemoteAgentSessionClient));
            }
            this.interactionOperations.Add(owned.Task);
        }
        var commandOwnership = this.interactionCommandOwnership.Rent(1, Encoding.UTF8.GetByteCount(encoded.GetRawText()));
        _ = this.RunInteractionAsync(command, new(session, encoded), carrier, bank, owned, commandOwnership);
        completion = owned.Task.WaitAsync(caller);
        return true;
    }

    private async Task RunInteractionAsync(AgentSessionCommand command, AgentSessionInteractionRequest request,
        RecoveryCarrier carrier, int bank, TaskCompletionSource<CommandCompletedEvent> owned, IDisposable commandOwnership)
    {
        var retired = false;
        CommandCompletedEvent? result = null;
        Exception? failure = null;
        IDisposable? reservation = null;
        byte[]? body = null;
        byte[]? digest = null;
        var nonce = Guid.Empty;
        var appliedGeneration = Guid.Empty;
        var reconcile = false;
        try
        {
            while (true)
            {
                var delivery = request.DeliverySession ?? request.Session;
                try
                {
                    var first = await ExchangeAsync(reconcile ? "reconcile-agent-interaction" : "execute-agent-interaction",
                        request with { Nonce = reconcile ? nonce : Guid.Empty, Offset = 0 }).ConfigureAwait(false);
                    Validate(first, first.Acknowledged ? first.Length : 0, first.Acknowledged, first.Nonce, first.Length);
                    if (first.Acknowledged)
                    {
                        if (!reconcile || digest is null || body is null || first.Nonce != nonce || first.Length != body.Length)
                            throw new RemoteAgentProtocolException("Interaction retirement has no proven local application body.");
                    }
                    else
                    {
                        nonce = first.Nonce;
                        if (body is null)
                        {
                            try
                            {
                                reservation = await this.interactionBytes[bank].RentAsync(first.Length, carrier.Closed.Token)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException interruption) when (carrier.Closed.IsCancellationRequested)
                            {
                                throw new InteractionCarrierInterruptedException(interruption);
                            }
                            body = new byte[first.Length];
                        }
                        if (body.Length != first.Length)
                            throw new RemoteAgentProtocolException("Reconciled interaction changed its immutable result length.");
                        var page = first;
                        var offset = 0;
                        while (true)
                        {
                            Validate(page, offset, false, first.Nonce, first.Length);
                            page.Data.CopyTo(body, offset);
                            offset += page.Data.Length;
                            if (offset == body.Length) break;
                            page = await ExchangeAsync("read-agent-interaction",
                                request with { Nonce = nonce, Offset = offset }).ConfigureAwait(false);
                        }
                        var currentDigest = SHA256.HashData(body);
                        if (digest is not null && !CryptographicOperations.FixedTimeEquals(digest, currentDigest))
                            throw new RemoteAgentProtocolException("Reconciled interaction changed its immutable result body.");
                        digest = currentDigest;
                    }
                    var outcome = JsonSerializer.Deserialize<AgentSessionInteractionOutcome>(body, AgentSessionProtocolCodec.Options)
                        ?? throw new RemoteAgentProtocolException("Interaction outcome is missing.");
                    if ((outcome.Completion is null) == (outcome.Error is null) ||
                        outcome.Completion is { } completed && completed.CommandId != command.CommandId ||
                        outcome.Error is { } error && error.CorrelationId != command.CorrelationId)
                        throw new RemoteAgentProtocolException("Interaction outcome does not own its command.");
                    if (carrier.Closed.IsCancellationRequested)
                        throw new InteractionCarrierInterruptedException(
                            new OperationCanceledException(carrier.Closed.Token));
                    if (this.canonicalControlOpenRequest?.AttachmentGenerationId != delivery.AttachmentGenerationId ||
                        this.runtimeEpoch != command.RuntimeEpoch)
                        throw new RemoteAgentProtocolException("Interaction application crossed an attachment generation.");
                    if (outcome.Completion is { } applied && appliedGeneration != delivery.AttachmentGenerationId &&
                        this.ApplyInteractionOutcomeAsync is { } apply)
                    {
                        await apply(command, applied, delivery.AttachmentGenerationId).ConfigureAwait(false);
                        appliedGeneration = delivery.AttachmentGenerationId;
                    }
                    if (!first.Acknowledged)
                    {
                        var receipt = await ExchangeAsync("ack-agent-interaction",
                            request with { Nonce = nonce, Offset = body.Length }).ConfigureAwait(false);
                        Validate(receipt, body.Length, true, nonce, body.Length);
                    }
                    retired = true;
                    if (outcome.Error is { } remoteError) throw RemoteAgentSessionException.FromWire(remoteError);
                    result = outcome.Completion!;
                    break;
                }
                catch (Exception error) when (!retired &&
                    error is InteractionCarrierInterruptedException or InteractionApplicationSupersededException)
                {
                    carrier = await this.ReconcileInteractionCarrierAsync(carrier, command, error).ConfigureAwait(false);
                    if (this.BeforeInteractionCarrierRejoinAsync is { } beforeRejoin)
                        await beforeRejoin().ConfigureAwait(false);
                    request = request with { DeliverySession = carrier.Session };
                    reconcile = true;
                }

                void Validate(AgentSessionInteractionPage value, int expected, bool acknowledged,
                    Guid expectedNonce, int expectedLength)
                {
                    if (value.CommandId != command.CommandId || value.CorrelationId != command.CorrelationId ||
                        value.Epoch != command.RuntimeEpoch || value.AttachmentGeneration != delivery.AttachmentGenerationId ||
                        value.Data is null || value.Nonce == Guid.Empty || value.Nonce != expectedNonce || value.Length <= 0 ||
                        value.Length != expectedLength || value.Offset != expected || value.Acknowledged != acknowledged ||
                        (acknowledged ? value.Data.Length != 0 :
                            value.Data.Length != Math.Min(AgentSessionInteractionControl.PageByteLimit, value.Length - expected)))
                        throw new RemoteAgentProtocolException("Interaction page crossed its exact result frontier.");
                }
            }
        }
        catch (Exception error) { failure = error; }
        finally
        {
            reservation?.Dispose();
            // An unproven result/ACK keeps its bounded application slot occupied.
            if (retired)
            {
                commandOwnership.Dispose();
                this.interactionSlots[bank].Release();
            }
        }
        if (retired) lock (this.interactionGate) this.interactionOperations.Remove(owned.Task);
        if (failure is not null) owned.TrySetException(failure);
        else owned.TrySetResult(result!);
        _ = owned.Task.Exception;

        async Task<AgentSessionInteractionPage> ExchangeAsync(string type, AgentSessionInteractionRequest value)
        {
            JsonElement raw;
            try
            {
                raw = await carrier.Control.RecoverAsync(Guid.NewGuid(),
                    JsonSerializer.SerializeToElement(new { type, interrupt = bank == 1, request = value },
                        AgentSessionProtocolCodec.Options), carrier.Closed.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (IsCanonicalTransportLoss(error) ||
                error is OperationCanceledException && carrier.Closed.IsCancellationRequested)
            {
                throw new InteractionCarrierInterruptedException(error);
            }
            return raw.Deserialize<AgentSessionInteractionPage>(AgentSessionProtocolCodec.Options)
                ?? throw new RemoteAgentProtocolException("Interaction response is missing.");
        }
    }

    private sealed class InteractionCarrierInterruptedException(Exception error)
        : Exception("The interaction exchange lost its admitted transport carrier.", error);

    private async Task<RecoveryCarrier> ReconcileInteractionCarrierAsync(
        RecoveryCarrier previous, AgentSessionCommand command, Exception interruption)
    {
        // Input termination cancels the exchange; only actual writer retirement proves rejoin.
        await previous.Settled.Task.ConfigureAwait(false);
        if (previous.Failure is { } failure && !previous.TransportInterrupted)
            throw new AggregateException("Interaction recovery encountered a genuine carrier failure.", interruption, failure);
        Task<RecoveryCarrier> ready;
        lock (this.recoveryCarrierGate)
        {
            if (this.recoveryCarrierStopping || this.disposed || this.terminal)
                throw new TransportException("Interaction has no future admitted carrier; ownership remains unproven.", interruption);
            ready = this.recoveryCarrierReady.Task;
        }
        var replacement = await ready.ConfigureAwait(false);
        if (ReferenceEquals(previous, replacement) || !previous.TransportInterrupted ||
            this.runtimeEpoch != command.RuntimeEpoch || !replacement.InteractionGranted)
            throw new RemoteAgentProtocolException("Interaction cannot rejoin another runtime or an unretired carrier.");
        return replacement;
    }

    internal int OwnedInteractionCount { get { lock (this.interactionGate) return this.interactionOperations.Count; } }

    internal Task DrainInteractionOperationsAsync()
    {
        lock (this.interactionGate)
        {
            var drain = Task.WhenAll(this.interactionOperations);
            return RetainErrorsAsync(drain);
        }

        static async Task RetainErrorsAsync(Task drain)
        {
            try { await drain.ConfigureAwait(false); }
            catch when (drain.Exception is { InnerExceptions.Count: > 1 }) { throw drain.Exception; }
        }
    }
}
