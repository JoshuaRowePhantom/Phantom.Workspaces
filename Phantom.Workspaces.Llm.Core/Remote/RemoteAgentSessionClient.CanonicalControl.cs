using System.Text.Json;
using System.Threading.Channels;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Llm.Remote;

public sealed partial class RemoteAgentSessionClient
{
    private RemoteToolBodySource? toolBodies;
    internal RemoteToolBodySource ToolBodies => LazyInitializer.EnsureInitialized(ref this.toolBodies, () => new(this));
    internal string CanonicalSessionId => this.canonicalControlOpenRequest?.AgentSessionId
        ?? throw new InvalidOperationException("The client has no admitted session.");
    internal bool HasToolBodyGrant => this.toolBodies?.HasGrant == true;
    internal Task<bool> ReleaseToolBodyOriginAsync(RemoteToolBodyOriginBinding binding)
        => this.SendResultAsync<bool>(new ReleaseToolBodyOriginCommand
        {
            CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RuntimeEpoch = binding.RuntimeEpoch,
            OriginId = binding.ReadOrigin.SnapshotId, AllocationId = binding.ReadOrigin.AllocationId,
        }, CancellationToken.None);
    internal async Task RetireToolBodyOriginAsync(RemoteToolBodyOriginBinding binding)
    {
        if (this.terminal)
        {
            // Terminal MAIN cannot accept commands. Its actual carrier/listener drain owns cleanup.
            await this.terminalMainAdmission.ConfigureAwait(false);
            await this.CloseChannelAsync().ConfigureAwait(false);
        }
        else if (!await this.ReleaseToolBodyOriginAsync(binding).ConfigureAwait(false))
            throw new RemoteAgentProtocolException("The granted tool-body origin retirement was not acknowledged.");
    }
    internal Task RetireToolBodiesAsync() => this.ToolBodies.RetireAsync();
    private readonly ProjectionOwnershipAccounting mainReceiveOwnership = new();
    private readonly object mainReceiveGate = new();
    private readonly HashSet<TaskCompletionSource> admittedMainReceives = [];
    private readonly ProjectionOwnershipAccounting featureDiscoveryOwnership = new();
    internal ProjectionOwnershipSnapshot FeatureDiscoveryOwnership => this.featureDiscoveryOwnership.Snapshot;
    private readonly ProjectionOwnershipAccounting readResultOwnership = new();
    internal ProjectionOwnershipSnapshot MainReceiveOwnership => this.mainReceiveOwnership.Snapshot;
    internal Task DrainAdmittedMainReceivesAsync()
    {
        lock (this.mainReceiveGate)
            return Task.WhenAll(this.admittedMainReceives.Select(receive => receive.Task));
    }

    private IDisposable OwnMainReceive(long bytes)
    {
        var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (this.mainReceiveGate)
        {
            var reservation = this.mainReceiveOwnership.Rent(1, bytes);
            this.admittedMainReceives.Add(receipt);
            return new MainReceiveOwner(this, reservation, receipt);
        }
    }

    private sealed class MainReceiveOwner(RemoteAgentSessionClient client, IDisposable reservation,
        TaskCompletionSource receipt) : IDisposable
    {
        private IDisposable? ownership = reservation;
        public void Dispose()
        {
            var actual = Interlocked.Exchange(ref this.ownership, null);
            if (actual is null) return;
            actual.Dispose();
            lock (client.mainReceiveGate)
            {
                client.admittedMainReceives.Remove(receipt);
                receipt.TrySetResult();
            }
        }
    }

    internal ProjectionOwnershipSnapshot ReadResultOwnership => this.readResultOwnership.Snapshot;
    private volatile AgentSessionOpenRequest? canonicalControlOpenRequest;
    internal Guid? CanonicalAttachmentGeneration => this.canonicalControlOpenRequest?.AttachmentGenerationId;
    internal event Action<Guid>? RecoveryCarrierAdmitted;
    internal Task<Exception?>? MainCarrierEnded => (this.channel as IChannelRecoveryControlClient)?.CarrierEnded;
    private readonly SemaphoreSlim canonicalControlCapacity = new(8, 8);
    private readonly CanonicalControlRecoverySlots canonicalRecoverySlots = new();
    private readonly CanonicalControlRecoverySlots canonicalQuerySlots = new(MessageChannelRecoveryBank.Query);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, OwnedCanonicalQuery> ownedCanonicalQueries = new();
    private readonly object recoveryCarrierGate = new();
    private TaskCompletionSource<RecoveryCarrier> recoveryCarrierReady = NewRecoveryCarrierReady();
    private RecoveryCarrier? recoveryCarrier;
    private RecoveryCarrier? retiredRecoveryCarrier;
    private readonly TaskCompletionSource recoveryStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task CanonicalCarrierStopped => this.recoveryStopped.Task;
    private bool recoveryCarrierStopping;
    internal int UnprovenCanonicalQueryCount => this.ownedCanonicalQueries.Count;

    private sealed record OwnedCanonicalQuery(CanonicalQueryRetirementBatch Batch)
    {
        internal IMessageChannel? Channel { get; set; }
    }
    internal sealed record RecoveryCarrier(
        IMessageChannel Channel, IChannelRecoveryControlClient Control, AgentSessionOpenRequest Session)
    {
        internal Guid Generation => this.Session.AttachmentGenerationId;
        internal bool InteractionGranted { get; init; }
        internal Exception? Failure { get; set; }
        private bool physicalDeliveryLossProven;
        private bool retirementSucceeded;
        internal bool TransportInterrupted => this.Settled.Task.IsCompletedSuccessfully && this.retirementSucceeded &&
            (this.physicalDeliveryLossProven || this.Failure is { } failure && IsCanonicalTransportLoss(failure));
        internal CancellationTokenSource Closed { get; } = new();
        internal TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Settle(Exception? failure, MainDeliveryCreditCarrierLostException? deliveryLoss,
            Exception? retirementFailure)
        {
            this.physicalDeliveryLossProven = retirementFailure is null && deliveryLoss is not null &&
                ReferenceEquals(deliveryLoss.Carrier, this.Channel) &&
                (failure is TransportReceiveInterruptedException ||
                    failure is not null && deliveryLoss.ContainsExchangeFailure(failure));
            this.retirementSucceeded = retirementFailure is null && (deliveryLoss is null || this.physicalDeliveryLossProven);
            this.Failure = retirementFailure is not null ? retirementFailure
                : deliveryLoss is not null ? new AggregateException(
                    "MAIN lost delivery credit after actual local send drain.",
                    failure is null ? [deliveryLoss] : [failure, deliveryLoss])
                : failure ?? this.Failure ?? new EndOfStreamException("The admitted MAIN attachment ended.");
            this.Settled.TrySetResult();
        }
    }
    private static TaskCompletionSource<RecoveryCarrier> NewRecoveryCarrierReady()
    {
        var ready = new TaskCompletionSource<RecoveryCarrier>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = ready.Task.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return ready;
    }

    internal void StopCanonicalRecoveryCarrierWaits()
    {
        lock (this.recoveryCarrierGate)
        {
            this.recoveryCarrierStopping = true;
            this.recoveryStopped.TrySetResult();
            this.recoveryCarrierReady.TrySetException(
                new TransportException("No admitted recovery carrier remains available; allocations are not proven retired."));
        }
    }

    private void AdmitRecoveryCarrier(bool interactionGranted)
    {
        if (this.channel is not { } channel ||
            channel is not IChannelRecoveryControlClient { SupportsRecoveryControl: true } control) return;
        Guid generation;
        lock (this.recoveryCarrierGate)
        {
            if (this.recoveryCarrier?.Channel == channel) return;
            this.recoveryCarrier = new(channel, control, this.canonicalControlOpenRequest
                ?? throw new RemoteAgentProtocolException("Admitted recovery carrier has no immutable session."))
            { InteractionGranted = interactionGranted };
            this.recoveryCarrierReady.TrySetResult(this.recoveryCarrier);
            generation = this.recoveryCarrier.Generation;
        }
        this.RecoveryCarrierAdmitted?.Invoke(generation);
    }

    private RecoveryCarrier? CloseRecoveryCarrier(IMessageChannel channel, Exception? failure = null)
    {
        RecoveryCarrier closed;
        lock (this.recoveryCarrierGate)
        {
            if (this.recoveryCarrier?.Channel != channel)
                return this.retiredRecoveryCarrier?.Channel == channel ? this.retiredRecoveryCarrier : null;
            closed = this.recoveryCarrier;
            this.recoveryCarrier = null;
            this.retiredRecoveryCarrier = closed;
            this.recoveryCarrierReady = NewRecoveryCarrierReady();
            if (this.recoveryCarrierStopping || this.disposed || this.terminal)
                this.recoveryCarrierReady.TrySetException(
                    new TransportException("No admitted recovery carrier remains available; allocations are not proven retired."));
        }
        // Cancellation may synchronously retry: publish the replacement waiter first.
        closed.Failure = failure ?? new EndOfStreamException("The admitted MAIN attachment ended.");
        closed.Ended.TrySetResult();
        closed.Closed.Cancel();
        return closed;
    }

    internal RecoveryCarrier? CaptureDisplayReadCarrier(RemoteDisplayHistoryBinding binding)
    {
        lock (this.recoveryCarrierGate)
        {
            var generation = binding.RecoveryAuthority?.AttachmentGenerationId;
            return this.recoveryCarrier is { } carrier && carrier.Generation == generation ? carrier
                : this.retiredRecoveryCarrier is { } retired && retired.Generation == generation ? retired : null;
        }
    }

    internal async Task<JsonElement> ReadCanonicalReplayControlAsync(
        RemoteDisplayHistoryBinding binding,
        RuntimeEpoch epoch,
        ReadCanonicalDisplayChanges range,
        CancellationToken cancellationToken)
    {
        return await this.ReadCanonicalControlAsync(RemoteAgentReadOrigin.FromDisplay(binding), epoch, range, DisplayHistoryOperation.Changes, null,
            cancellationToken).ConfigureAwait(false);
    }

    internal Task<JsonElement> ReadPrivateDisplayAsync(RemoteDisplayHistoryBinding binding, RuntimeEpoch epoch,
        DisplayHistoryOperation operation, JsonElement request, CancellationToken cancellationToken)
        => this.ReadCanonicalControlAsync(RemoteAgentReadOrigin.FromDisplay(binding), epoch, null, operation, request, cancellationToken);

    internal Task<JsonElement> ReadToolBodyAsync(RemoteToolBodyOriginBinding binding,
        Phantom.Workspaces.Llm.Interfaces.ReadAgentDisplayToolPayloadRequest request, CancellationToken cancellationToken)
    {
        if (request.Payload.OriginId != binding.ReadOrigin.SnapshotId)
            throw new RemoteAgentProtocolException("A tool body read crossed its granted origin.");
        return this.ReadCanonicalControlAsync(binding.ReadOrigin, binding.RuntimeEpoch, null,
            DisplayHistoryOperation.Tool, JsonSerializer.SerializeToElement(request, Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions),
            cancellationToken);
    }

    internal async Task<bool> RetireToolBodyReferenceAsync(RemoteToolBodyOriginBinding binding,
        Phantom.Workspaces.Llm.Interfaces.AgentDisplayToolPayloadReference reference, long throughSequence)
    {
        var result = await this.ReadCanonicalControlAsync(binding.ReadOrigin, binding.RuntimeEpoch, null,
            DisplayHistoryOperation.ToolReferences,
            JsonSerializer.SerializeToElement(new RetireToolBodyReferences(throughSequence, [reference]),
                AgentSessionProtocolCodec.Options), CancellationToken.None).ConfigureAwait(false);
        return result.ValueKind is JsonValueKind.True or JsonValueKind.False ? result.GetBoolean()
            : throw new RemoteAgentProtocolException("The exact tool-reference retirement receipt was not a boolean.");
    }

    private sealed class ReadResponseOwnership(ProjectionOwnershipAccounting accounting) : IDisposable
    {
        private IDisposable? ownership;
        internal void Capture(JsonElement response)
            => this.ownership ??= accounting.Rent(1, System.Text.Encoding.UTF8.GetByteCount(response.GetRawText()));
        public void Dispose() => this.ownership?.Dispose();
    }

    private async Task<JsonElement> ReadCanonicalControlAsync(
        RemoteAgentReadOrigin binding, RuntimeEpoch epoch, ReadCanonicalDisplayChanges? range,
        DisplayHistoryOperation operation, JsonElement? displayRequest, CancellationToken cancellationToken)
    {
        if (binding.RecoveryScopeId == Guid.Empty)
            return await this.ReadCanonicalReplayAttemptAsync(binding, epoch, range, cancellationToken,
                operation: operation, displayRequest: displayRequest).ConfigureAwait(false);
        var session = this.canonicalControlOpenRequest ?? throw new InvalidOperationException("The client is not connected.");
        using var slot = await this.canonicalRecoverySlots.RentAsync(binding.RecoveryScopeId, cancellationToken).ConfigureAwait(false);
        for (var attempt = 0; ; attempt++)
        {
            var ticket = slot.Next(Guid.NewGuid());
            try
            {
                return await this.ReadCanonicalReplayAttemptAsync(binding, epoch, range, cancellationToken, ticket, slot,
                    operation, displayRequest, session)
                    .ConfigureAwait(false);
            }
            catch (CanonicalRecoveryInterruptedException) when (attempt == 0 &&
                !cancellationToken.IsCancellationRequested && this.runtimeEpoch == epoch &&
                this.canonicalControlOpenRequest?.AttachmentGenerationId == session.AttachmentGenerationId)
            {
                // The attempt's finally obtained the authenticated actual-owner receipt.
                // No payload from that attempt escaped to the graph.
            }
        }
    }

    private async Task<JsonElement> ReadCanonicalReplayAttemptAsync(
        RemoteAgentReadOrigin binding, RuntimeEpoch epoch, ReadCanonicalDisplayChanges? range,
        CancellationToken cancellationToken, MessageChannelRecoveryTicket? ticket = null,
        CanonicalControlRecoverySlots.Lease? slot = null,
        DisplayHistoryOperation operation = DisplayHistoryOperation.Changes, JsonElement? displayRequest = null,
        AgentSessionOpenRequest? capturedSession = null)
    {
        this.ThrowIfDisposed();
        if (ticket is null)
            await this.canonicalControlCapacity.WaitAsync(cancellationToken).ConfigureAwait(false);
        IMessageChannel? ownedControl = null;
        using var responses = new ReadResponseOwnership(this.readResultOwnership);
        Exception? primaryFailure = null;
        MessageChannelRecoveryReceipt? retirementReceipt = null;
        var session = capturedSession ?? this.canonicalControlOpenRequest
            ?? throw new InvalidOperationException("The client is not connected.");
        if (operation != DisplayHistoryOperation.Changes)
            session = session with
            {
                AttachmentToken = binding.AttachmentToken,
                AttachmentGenerationId = binding.RecoveryAuthority?.AttachmentGenerationId
                    ?? throw new RemoteAgentProtocolException("A private display read requires signed attachment authority."),
            };
        var identity = new CanonicalReplayControlIdentity(ticket?.AllocationId ?? Guid.NewGuid(), epoch,
            session.AttachmentGenerationId, binding.SnapshotId,
            binding.Generation, binding.AllocationId);
        try
        {
            var request = new Dictionary<string, object?>
                {
                    ["type"] = operation == DisplayHistoryOperation.Changes
                        ? "read-agent-canonical-changes" : "read-agent-canonical-display",
                    ["request"] = new CanonicalReplayControlRequest(session, identity, range, operation, displayRequest),
                    ["transport-acknowledged-lifetime"] = true,
                    [ChannelOpenRejectedException.CorrelationProperty] = identity.CommandId,
                };
            if (ticket is not null) request[MessageChannelRecoveryTicket.RequestProperty] = ticket;
            IMessageChannel control;
            try
            {
                control = await this.transport.ConnectToMessageChannelAsync(
                    JsonSerializer.SerializeToElement(request, AgentSessionProtocolCodec.Options), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (RecoverableChannelOpenException error) when (ticket is not null)
            {
                ownedControl = error.Channel;
                if (error.InnerException is EndOfStreamException or System.Net.WebSockets.WebSocketException
                    or ChannelClosedException { InnerException: null or EndOfStreamException })
                    throw new CanonicalRecoveryInterruptedException(error);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.InnerException ?? error);
                throw;
            }
            ownedControl = control;
            var receiving = control.Reader.ReadAsync().AsTask();
            // A failed cancel write can retire this read before its channel-close fault arrives.
            _ = receiving.ContinueWith(failed => _ = failed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            CanonicalReplayControlMessage response;
            try
            {
                response = Decode(await receiving.WaitAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await WriteAsync(CanonicalReplayControlKind.Cancel).ConfigureAwait(false);
                    response = Decode(await receiving.ConfigureAwait(false));
                    await CompleteAndDrainAsync(response).ConfigureAwait(false);
                }
                catch (Exception cleanup)
                {
                    throw new RemoteDisplayReadCleanupException(error, cleanup);
                }
                if (response.Error is { Code: not "operation-cancelled" } failed)
                    throw RemoteAgentSessionException.FromWire(failed);
                throw;
            }
            await CompleteAndDrainAsync(response).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (response.Error is { } failure)
                throw RemoteAgentSessionException.FromWire(failure);
            return response.Result ?? throw new RemoteAgentProtocolException("Canonical control result is missing.");

            CanonicalReplayControlMessage Decode(JsonElement raw)
            {
                var message = DecodeCanonicalControlMessage(raw);
                if (message.Kind == CanonicalReplayControlKind.Result)
                    responses.Capture(raw);
                if (message.Identity != identity || message.Error is { } error && error.CorrelationId != identity.CommandId)
                    throw new RemoteAgentProtocolException("Canonical control response belongs to another operation.");
                return message;
            }

            ValueTask WriteAsync(CanonicalReplayControlKind kind)
                => control.Writer.WriteAsync(JsonSerializer.SerializeToElement(
                    new CanonicalReplayControlMessage(identity, kind), AgentSessionProtocolCodec.Options));

            async Task CompleteAndDrainAsync(CanonicalReplayControlMessage message)
            {
                if (message.Kind != CanonicalReplayControlKind.Result)
                    throw new RemoteAgentProtocolException("Canonical control returned an unexpected result.");
                // Cancellation does not release ownership before the explicit server drain receipt.
                await WriteAsync(CanonicalReplayControlKind.Finish).ConfigureAwait(false);
                var drained = Decode(await control.Reader.ReadAsync().ConfigureAwait(false));
                if (drained.Kind != CanonicalReplayControlKind.Drained)
                    throw new RemoteAgentProtocolException("Canonical control did not acknowledge drain.");
            }
        }
        catch (Exception error) when (IsRecoveryScopeRefusal(error))
        {
            // Refusal is not carrier loss. Reference-only cleanup needs explicit
            // signed whole-scope proof below; ordinary reads keep their failure.
            primaryFailure = error;
        }
        catch (Exception error) when (ownedControl is not null && (error is EndOfStreamException
            or ChannelClosedException { InnerException: null or EndOfStreamException }
            || ticket is not null && (error is System.Net.WebSockets.WebSocketException
                or TransportReceiveInterruptedException
                or ChannelClosedException
                {
                    InnerException: System.Net.WebSockets.WebSocketException or TransportReceiveInterruptedException,
                })))
        {
            var interruption = new CanonicalRecoveryInterruptedException(error);
            primaryFailure = interruption;
            throw interruption;
        }
        catch (Exception error)
        {
            primaryFailure = error;
            throw;
        }
        finally
        {
            try
            {
                if (ticket is not null)
                {
                    try
                    {
                        var recoveryClient = ownedControl as IMessageChannelRecoveryClient;
                        if (ownedControl is not null && recoveryClient is null)
                            throw new RemoteAgentProtocolException("The recovery channel does not preserve its allocation ticket.");
                        recoveryClient?.MaskRetiringMessages();
                        var retirementSession = binding.RecoveryAuthority is { } authority
                            ? session with { AttachmentGenerationId = authority.AttachmentGenerationId } : session;
                        var retirementIdentity = identity with
                        {
                            AttachmentGenerationId = retirementSession.AttachmentGenerationId,
                        };
                        var receipt = await this.QueryCanonicalRetirementAsync(
                            new(retirementSession, retirementIdentity, ticket, binding.RecoveryAuthority), binding).ConfigureAwait(false);
                        recoveryClient?.ConfirmRetirement(ticket, receipt);
                        slot!.Confirm();
                        retirementReceipt = receipt;
                    }
                    catch (Exception cleanup)
                    {
                        Exception retirementFailure = cleanup;
                        if (ownedControl is not null)
                        {
                            try
                            {
                                await ownedControl.DisposeAsync().ConfigureAwait(false);
                                slot!.Confirm();
                            }
                            catch (Exception physicalCleanup)
                            {
                                retirementFailure = new AggregateException(
                                    "Canonical authority and addressed channel retirement failed.", cleanup, physicalCleanup);
                            }
                        }
                        throw primaryFailure is null
                            ? new RemoteDisplayReadCleanupException(retirementFailure)
                            : new RemoteDisplayReadCleanupException(primaryFailure, retirementFailure);
                    }
                    try
                    {
                        if (ownedControl is not null)
                            await ownedControl.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception cleanup)
                    {
                        throw primaryFailure is null
                            ? new RemoteDisplayReadCleanupException(cleanup)
                            : new RemoteDisplayReadCleanupException(primaryFailure, cleanup);
                    }
                }
                else if (ownedControl is not null)
                {
                    try { await ownedControl.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception cleanup)
                    {
                        throw primaryFailure is null
                            ? new RemoteDisplayReadCleanupException(cleanup)
                            : new RemoteDisplayReadCleanupException(primaryFailure, cleanup);
                    }
                }
            }
            finally { if (ticket is null) this.canonicalControlCapacity.Release(); }
        }
        if (operation == DisplayHistoryOperation.ToolReferences && retirementReceipt?.ScopeRetired == true)
            return JsonSerializer.SerializeToElement(true);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primaryFailure ??
            new RemoteAgentProtocolException("A refused allocation lost its original failure.")).Throw();
        throw new System.Diagnostics.UnreachableException();
    }

    private async Task<MessageChannelRecoveryReceipt> QueryCanonicalRetirementAsync(
        CanonicalReplayRetirementRequest request, RemoteAgentReadOrigin binding)
    {
        if (binding.QueryRecoveryAuthority is not null)
            return await this.QueryCanonicalRetirementOwnedAsync(request, binding).ConfigureAwait(false);
        for (var attempt = 0; ; attempt++)
        {
            try { return await this.QueryCanonicalRetirementOnceAsync(request).ConfigureAwait(false); }
            catch (RetirementResponseLostException) when (attempt == 0) { }
        }
    }

        private async Task<MessageChannelRecoveryReceipt> QueryCanonicalRetirementOwnedAsync(
            CanonicalReplayRetirementRequest request, RemoteAgentReadOrigin binding)
        {
            using var slot = await this.canonicalQuerySlots.RentAsync(binding.RecoveryScopeId, CancellationToken.None)
                .ConfigureAwait(false);
            var ticket = slot.Next(Guid.NewGuid());
            var authority = binding.QueryRecoveryAuthority
                ?? throw new RemoteAgentProtocolException("Query authority is missing.");
            var carrier = new CanonicalReplayRetirementRequest(
                request.Session with { AttachmentGenerationId = authority.AttachmentGenerationId },
                request.Identity with { CommandId = ticket.AllocationId, AttachmentGenerationId = authority.AttachmentGenerationId },
                ticket, authority);
            var owner = new OwnedCanonicalQuery(new(carrier, request));
            if (!this.ownedCanonicalQueries.TryAdd(ticket.AllocationId, owner))
                throw new RemoteAgentProtocolException("Query allocation identity was reused.");
            MessageChannelRecoveryReceipt? result = null;
            Exception? primary = null;
            try
            {
                try
                {
                    owner.Channel = await this.transport.ConnectToMessageChannelAsync(JsonSerializer.SerializeToElement(
                        new Dictionary<string, object?>
                        {
                            ["type"] = "retire-agent-canonical-control", ["request"] = request, ["carrier"] = carrier,
                            ["transport-acknowledged-lifetime"] = true, ["transport-retirement-query"] = true,
                            ["transport-retirement-response"] = true, [MessageChannelRecoveryTicket.RequestProperty] = ticket,
                            [ChannelOpenRejectedException.CorrelationProperty] = ticket.AllocationId,
                        }, AgentSessionProtocolCodec.Options), CancellationToken.None).ConfigureAwait(false);
                }
                catch (RecoverableChannelOpenException error)
                {
                    owner.Channel = error.Channel;
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.InnerException ?? error);
                    throw;
                }
                var response = DecodeCanonicalControlMessage(
                    await owner.Channel.Reader.ReadAsync().ConfigureAwait(false));
                if (response.Identity != request.Identity || response.Kind != CanonicalReplayControlKind.Retired ||
                    response.Error is { } invalid && invalid.CorrelationId != request.Identity.CommandId)
                    throw new RemoteAgentProtocolException("Query result belongs to another operation.");
                if (response.Error is { } responseFailure) throw RemoteAgentSessionException.FromWire(responseFailure);
                result = response.Result?.Deserialize<MessageChannelRecoveryReceipt>()
                    ?? throw new RemoteAgentProtocolException("Query receipt is missing.");
                ValidateReceipt(result, request.Ticket);
            }
            catch (Exception error) { primary = error; }
            try
            {
                if (primary is not null && (owner.Channel is null || IsCanonicalTransportLoss(primary) ||
                    IsRecoveryScopeRefusal(primary)))
                {
                    (owner.Channel as IMessageChannelRecoveryClient)?.MaskRetiringMessages();
                    var proof = await this.RecoverCanonicalQueryAsync(owner.Batch).ConfigureAwait(false);
                    if (owner.Channel is IMessageChannelRecoveryClient recovery) recovery.ConfirmRetirement(ticket, proof.Query!);
                    result = proof.Read;
                    if (IsRecoveryScopeRefusal(primary) && proof.Query!.ScopeRetired && proof.Read!.ScopeRetired)
                        primary = null;
                }
                if (owner.Channel is not null) await owner.Channel.DisposeAsync().ConfigureAwait(false);
                slot.Confirm();
                this.ownedCanonicalQueries.TryRemove(ticket.AllocationId, out _);
            }
            catch (Exception cleanup)
            {
                throw primary is null ? new RemoteDisplayReadCleanupException(cleanup)
                    : new RemoteDisplayReadCleanupException(primary, cleanup);
            }
            if (primary is not null && !IsCanonicalTransportLoss(primary))
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(primary);
            return result ?? throw new RemoteAgentProtocolException("Query retirement has no proven result.");
        }

        private static bool IsCanonicalTransportLoss(Exception error)
            => error is EndOfStreamException or System.Net.WebSockets.WebSocketException or TransportReceiveInterruptedException
                or ChannelClosedException { InnerException: null or EndOfStreamException
                    or System.Net.WebSockets.WebSocketException or TransportReceiveInterruptedException };

        private static bool IsRecoveryScopeRefusal(Exception error)
            => error is ChannelOpenRejectedException { ErrorCode: "recovery-fenced" } ||
                error is ChannelClosedException
                {
                    InnerException: ChannelOpenRejectedException { ErrorCode: "recovery-fenced" },
                };

        private static void ValidateReceipt(MessageChannelRecoveryReceipt receipt, MessageChannelRecoveryTicket ticket)
        {
            if (receipt.Ticket != ticket || receipt.RetiredThrough < ticket.Generation)
                throw new RemoteAgentProtocolException("Retirement receipt does not fence its exact allocation.");
        }

        private async Task<CanonicalQueryRetirementResult> RecoverCanonicalQueryAsync(CanonicalQueryRetirementBatch batch)
        {
            while (true)
            {
                Task<RecoveryCarrier> ready;
                lock (this.recoveryCarrierGate)
                {
                    if (this.recoveryCarrierStopping || this.disposed || this.terminal)
                        throw new TransportException("No admitted recovery carrier remains available.");
                    ready = this.recoveryCarrierReady.Task;
                }
                var carrier = await ready.ConfigureAwait(false);
                try
                {
                    var raw = await carrier.Control.RecoverAsync(batch.Query.Ticket.AllocationId,
                        JsonSerializer.SerializeToElement(new { type = "retire-canonical-query", request = batch },
                            AgentSessionProtocolCodec.Options), carrier.Closed.Token).ConfigureAwait(false);
                    var result = raw.Deserialize<CanonicalQueryRetirementResult>(AgentSessionProtocolCodec.Options)
                        ?? throw new RemoteAgentProtocolException("Query recovery proof is missing.");
                    if (result.Error is { } failure)
                    {
                        if (failure.CorrelationId != batch.Query.Ticket.AllocationId)
                            throw new RemoteAgentProtocolException("Query recovery error has another correlation.");
                        throw RemoteAgentSessionException.FromWire(failure);
                    }
                    ValidateReceipt(result.Query ?? throw new RemoteAgentProtocolException("Query proof is missing."), batch.Query.Ticket);
                    ValidateReceipt(result.Read ?? throw new RemoteAgentProtocolException("Read proof is missing."), batch.Read.Ticket);
                    return result;
                }
                catch (OperationCanceledException) when (carrier.Closed.IsCancellationRequested) { }
                catch (Exception error) when (IsCanonicalTransportLoss(error))
                {
                    await carrier.Ended.Task.ConfigureAwait(false);
                }
            }
        }

    private sealed class RetirementResponseLostException(Exception error)
        : Exception("The owned retirement query lost its response after allocation.", error);

    private static CanonicalReplayControlMessage DecodeCanonicalControlMessage(JsonElement raw)
    {
        if (raw.TryGetProperty("type", out var type) && type.GetString() == "session-terminal")
        {
            var frame = AgentSessionProtocolCodec.DeserializeFrame(raw);
            throw CreateTerminalException(
                (SessionTerminalEvent)AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame),
                frame.CorrelationId);
        }
        return raw.Deserialize<CanonicalReplayControlMessage>(AgentSessionProtocolCodec.Options)
            ?? throw new RemoteAgentProtocolException("Canonical control response is missing.");
    }

    private async Task<MessageChannelRecoveryReceipt> QueryCanonicalRetirementOnceAsync(CanonicalReplayRetirementRequest request)
    {
        IMessageChannel? query = null;
        Exception? primaryFailure = null;
        try
        {
            query = await this.transport.ConnectToMessageChannelAsync(
                JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["type"] = "retire-agent-canonical-control", ["request"] = request,
                    ["transport-acknowledged-lifetime"] = true, ["transport-retirement-query"] = true,
                    ["transport-retirement-response"] = true,
                }, AgentSessionProtocolCodec.Options), CancellationToken.None).ConfigureAwait(false);
            var response = DecodeCanonicalControlMessage(await query.Reader.ReadAsync().ConfigureAwait(false));
            if (response.Identity != request.Identity || response.Kind != CanonicalReplayControlKind.Retired ||
                response.Error is { } invalid && invalid.CorrelationId != request.Identity.CommandId)
                throw new RemoteAgentProtocolException("Canonical retirement acknowledged another allocation.");
            if (response.Error is { } failure) throw RemoteAgentSessionException.FromWire(failure);
            var receipt = response.Result?.Deserialize<MessageChannelRecoveryReceipt>()
                ?? throw new RemoteAgentProtocolException("Canonical retirement authority result is missing.");
            if (receipt.Ticket != request.Ticket || receipt.RetiredThrough < request.Ticket.Generation)
                throw new RemoteAgentProtocolException("Canonical retirement did not fence the requested allocation.");
            return receipt;
        }
        catch (Exception error) when (query is not null && (error is EndOfStreamException
            or ChannelClosedException { InnerException: null or EndOfStreamException }))
        {
            var lost = new RetirementResponseLostException(error);
            primaryFailure = lost;
            throw lost;
        }
        catch (Exception error) { primaryFailure = error; throw; }
        finally
        {
            if (query is not null)
            {
                try { await query.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup)
                {
                    throw primaryFailure is null ? new RemoteDisplayReadCleanupException(cleanup)
                        : new RemoteDisplayReadCleanupException(primaryFailure, cleanup);
                }
            }
        }
    }
}
