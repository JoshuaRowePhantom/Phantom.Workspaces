using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace Phantom.Workspaces.Transport.ReverseHttp;

/// <summary>
/// Client-side transport that multiplexes many logical message channels over a single reverse-HTTP
/// registration or relay channel. Outbound logical writes are wrapped as <c>channel-message</c>
/// frames; a background read loop demultiplexes inbound frames back to the originating logical
/// channel by <c>channelId</c>, completing duplex round-trips.
/// </summary>
public sealed class ReverseHttpTransport : ITransport
{
    private readonly IMessageChannel registrationChannel;
    private readonly TransportPeerIdentity? authenticatedPeer;
    private readonly ConcurrentDictionary<string, ReverseHttpMessageChannel> channels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DispatchedStream> streams = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource shutdown = new();
    private readonly SemaphoreSlim acknowledgedChannelCapacity = new(8, 8);
    private readonly SemaphoreSlim retirementQueryCapacity = new(8, 8);
    private readonly ChannelRecoveryControlClient recoveryControls = new();
    private readonly Lazy<Task> retirement;
    private readonly object admissionGate = new();
    private int transportEnded;
    private Exception? physicalFailure;
    private Task controlDrain = Task.CompletedTask;
    internal Action<string>? RecoveryControlObserved { get; set; }

    // Completes with null once the relay is acknowledged (channel-open-ack) or with a TransportException
    // when the relay reports a channel-open-error or closes before it is established. Never faults the
    // task itself, so callers that never observe it (e.g. the direct registration path) do not produce
    // unobserved-exception warnings.
    private readonly TaskCompletionSource<TransportException?> relayReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task readLoop;

    public ReverseHttpTransport(
        IMessageChannel registrationChannel,
        TransportPeerIdentity? authenticatedPeer = null)
    {
        this.registrationChannel = registrationChannel ?? throw new ArgumentNullException(nameof(registrationChannel));
        this.authenticatedPeer = authenticatedPeer;
        this.retirement = new(this.RetireAsync);
        this.readLoop = this.RunReadLoopAsync();
    }

    public async Task<IMessageChannel> ConnectToMessageChannelAsync(JsonElement request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this.transportEnded) != 0, this);
        var acknowledged = AcknowledgedChannelLifetime.IsRequested(request);
        var retirementQuery = MessageChannelRecoveryTicket.IsRetirementQuery(request);
        var ticket = MessageChannelRecoveryTicket.Read(request);
        if (acknowledged)
        {
            await (retirementQuery ? this.retirementQueryCapacity : this.acknowledgedChannelCapacity)
                .WaitAsync(ct).ConfigureAwait(false);
        }
        var channelId = (ticket?.AllocationId ?? Guid.NewGuid()).ToString("D");
        ReverseHttpMessageChannel channel;
        lock (this.admissionGate)
        {
            if (this.transportEnded != 0)
            {
                if (acknowledged)
                    (retirementQuery ? this.retirementQueryCapacity : this.acknowledgedChannelCapacity).Release();
                throw new ObjectDisposedException(nameof(ReverseHttpTransport));
            }
            channel = new ReverseHttpMessageChannel(this, channelId, acknowledged, retirementQuery)
            { OpenCorrelationId = ChannelOpenRejectedException.ReadCorrelation(request) };
            this.channels[channelId] = channel;
        }
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            type = "channel-open",
            channelId,
            recoveryControl = true,
            authenticatedPeer = this.authenticatedPeer is null ? null : new
            {
                authenticationScheme = this.authenticatedPeer.AuthenticationScheme,
                stablePeerId = this.authenticatedPeer.StablePeerId,
                userEntityId = this.authenticatedPeer.UserEntityId,
                userComputerProfileEntityId = this.authenticatedPeer.UserComputerProfileEntityId,
            },
            request = JsonSerializer.Deserialize<JsonElement>(request.GetRawText()),
        }));
        try { await this.registrationChannel.Writer.WriteAsync(document.RootElement.Clone(), ct).ConfigureAwait(false); }
        catch (Exception primary)
        {
            if (ticket is not null) throw new RecoverableChannelOpenException(primary, channel);
            if (channel.IsAcknowledged)
            {
                try { await channel.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException("Channel open and retirement failed.", primary, cleanup); }
            }
            else this.channels.TryRemove(channelId, out _);
            throw;
        }
        return channel;
    }

    public async Task<Stream> ConnectToStreamAsync(JsonElement request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var streamId = Guid.NewGuid().ToString("D");
        var stream = new DispatchedStream(this.registrationChannel.Writer, streamId);
        lock (this.admissionGate)
        {
            ObjectDisposedException.ThrowIf(this.transportEnded != 0, this);
            this.streams[streamId] = stream;
        }
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            type = "stream-open",
            streamId,
            request = JsonSerializer.Deserialize<JsonElement>(request.GetRawText()),
        }));
        await this.registrationChannel.Writer.WriteAsync(document.RootElement.Clone(), ct).ConfigureAwait(false);
        return stream;
    }

    /// <summary>
    /// Waits until the reverse-HTTP relay is established (the hub acknowledged the relay) or throws a
    /// <see cref="TransportException"/> if the relay reported a <c>channel-open-error</c> (for example
    /// because the target machine is not registered) or closed before it was established.
    /// </summary>
    public async Task WaitForRelayEstablishedAsync(CancellationToken ct = default)
    {
        var error = await this.relayReady.Task.WaitAsync(ct).ConfigureAwait(false);
        if (error is not null)
        {
            throw error;
        }
    }

    public ValueTask DisposeAsync() => new(this.retirement.Value);

    private async Task RetireAsync()
    {
        lock (this.admissionGate)
        {
            this.physicalFailure ??= new TransportReceiveInterruptedException(new EndOfStreamException("The owned reverse relay is retiring."));
            Volatile.Write(ref this.transportEnded, 1);
            this.CloseControlAdmission();
        }
        await this.shutdown.CancelAsync().ConfigureAwait(false);
        try
        {
            List<Exception> failures = [];
            try { await this.readLoop.ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
            try { await this.controlDrain.ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
            if (failures.Count == 1)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1)
                throw new AggregateException("Reverse reader and actual CONTROL writer retirement failed.", failures);
        }
        finally { this.shutdown.Dispose(); }
    }

    private async Task RunReadLoopAsync()
    {
        Exception? failure = null;
        try
        {
            await foreach (var frame in this.registrationChannel.Reader.ReadAllAsync(this.shutdown.Token).ConfigureAwait(false))
            {
                this.Dispatch(frame);
            }
        }
        catch (OperationCanceledException) when (this.shutdown.IsCancellationRequested)
        {
        }
        catch (ChannelClosedException error)
        {
            failure = error.InnerException ?? new TransportReceiveInterruptedException(new EndOfStreamException("The reverse relay closed."));
        }
        catch (InvalidOperationException error)
        {
            failure = error;
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            ReverseHttpMessageChannel[] ownedChannels;
            DispatchedStream[] ownedStreams;
            lock (this.admissionGate)
            {
                failure ??= this.physicalFailure ??
                    new TransportReceiveInterruptedException(new EndOfStreamException("The reverse relay ended."));
                this.physicalFailure ??= failure;
                Volatile.Write(ref this.transportEnded, 1);
                this.CloseControlAdmission();
                ownedChannels = this.channels.Values.ToArray();
                ownedStreams = this.streams.Values.ToArray();
            }
            failure ??= new TransportReceiveInterruptedException(new EndOfStreamException("The reverse relay ended."));
            this.RecoveryControlObserved?.Invoke($"physical-end={failure.GetType().Name}");
            this.recoveryControls.Close(failure);
            this.relayReady.TrySetResult(new TransportException("Reverse HTTP relay channel closed before it was established."));
            foreach (var channel in ownedChannels)
            {
                channel.TransportClosed(failure);
            }

            foreach (var stream in ownedStreams)
            {
                stream.CompleteIncoming();
            }
        }
    }

    private void CloseControlAdmission()
        => this.controlDrain = Task.WhenAll(this.controlDrain, Task.WhenAll(this.channels.Values.Select(channel =>
            ChannelRecoveryControlSends.DrainLocalOwnersAsync(channel.CloseControlAdmission()))));

    private void Dispatch(JsonElement frame)
    {
        if (frame.ValueKind != JsonValueKind.Object
            || !frame.TryGetProperty("type", out var typeProperty)
            || typeProperty.GetString() is not { } type)
        {
            return;
        }

        switch (type)
        {
            case "channel-recovery-admitted":
                if (TryGetChannelId(frame, out var admittedId) && this.channels.TryGetValue(admittedId, out var admitted))
                    admitted.AdmitRecovery();
                break;
            case "channel-recovery-result":
                if (!TryGetChannelId(frame, out var carrier) || !frame.TryGetProperty("payload", out var control))
                    throw new TransportException("Recovery control reply has no carrier or result.");
                this.recoveryControls.Receive(carrier, control,
                    () => this.channels.TryGetValue(carrier, out var current) && !current.IsRecoveryRetired);
                break;
            case "channel-open-ack":
                this.relayReady.TrySetResult(null);
                break;

            case "channel-open-error":
                var code = frame.TryGetProperty("error-code", out var codeProperty)
                    ? codeProperty.GetString()
                    : frame.TryGetProperty("errorCode", out var legacyCodeProperty)
                        ? legacyCodeProperty.GetString()
                        : null;
                var message = frame.TryGetProperty("message", out var messageProperty) ? messageProperty.GetString() : null;
                var display = message ?? $"Reverse HTTP relay rejected the connection: {code ?? "unknown"}.";
                var details = TransportErrorDetails.Read(frame);
                var error = details is null
                    ? new TransportException(display)
                    : new TransportException(display, details);
                if (TryGetChannelId(frame, out var rejectedChannelId))
                {
                    if (this.channels.TryGetValue(rejectedChannelId, out var rejectedChannel))
                    {
                        if (!rejectedChannel.IsAcknowledged) this.channels.TryRemove(rejectedChannelId, out _);
                        var malformedDiagnostic = rejectedChannel.OpenCorrelationId is not null && details is null &&
                            frame.TryGetProperty("error-details", out var diagnostic) && diagnostic.ValueKind != JsonValueKind.Null;
                        rejectedChannel.CompleteIncoming(malformedDiagnostic
                            ? new TransportException("The correlated channel rejection contains malformed diagnostics.")
                            : ChannelOpenRejectedException.Create(rejectedChannelId,
                                rejectedChannel.OpenCorrelationId, code, display, details));
                    }
                }
                else
                {
                    this.relayReady.TrySetResult(error);
                }
                break;

            case "channel-message":
                if (TryGetChannelId(frame, out var messageChannelId)
                    && this.channels.TryGetValue(messageChannelId, out var target)
                    && frame.TryGetProperty("payload", out var payload))
                {
                    target.DeliverIncoming(payload.Clone());
                }

                break;

            case "channel-close":
                if (TryGetChannelId(frame, out var closeChannelId)
                    && this.channels.TryGetValue(closeChannelId, out var closing))
                {
                    if (!closing.IsAcknowledged) this.channels.TryRemove(closeChannelId, out _);
                    closing.CompleteIncoming();
                }
                else if (!frame.TryGetProperty("channelId", out _))
                {
                    foreach (var channel in this.channels.Values)
                    {
                        channel.TransportClosed(new TransportException("The reverse relay closed before channel retirement."));
                    }

                    foreach (var stream in this.streams.Values)
                    {
                        stream.CompleteIncoming();
                    }
                }

                break;

            case AcknowledgedChannelLifetime.RetiredFrame:
                if (TryGetChannelId(frame, out var retiredId) && this.channels.TryGetValue(retiredId, out var retired))
                    retired.Retired(frame.TryGetProperty("error-code", out var retirementError)
                        && retirementError.ValueKind != JsonValueKind.Null
                            ? new TransportException("The remote channel could not be retired.") : null,
                        frame.TryGetProperty("payload", out var retirementResponse)
                            && retirementResponse.ValueKind != JsonValueKind.Null ? retirementResponse : null);
                break;

            case "stream-data":
                if (TryGetStreamId(frame, out var dataStreamId)
                    && this.streams.TryGetValue(dataStreamId, out var dataStream)
                    && frame.TryGetProperty("data", out var dataProperty)
                    && dataProperty.GetString() is { } base64)
                {
                    dataStream.DeliverIncoming(Convert.FromBase64String(base64));
                }

                break;

            case "stream-close":
                if (TryGetStreamId(frame, out var closeStreamId)
                    && this.streams.TryRemove(closeStreamId, out var closingStream))
                {
                    closingStream.CompleteIncoming();
                }

                break;
        }
    }

    private static bool TryGetStreamId(JsonElement frame, out string streamId)
    {
        if (frame.TryGetProperty("streamId", out var streamIdProperty)
            && streamIdProperty.GetString() is { Length: > 0 } value)
        {
            streamId = value;
            return true;
        }

        streamId = string.Empty;
        return false;
    }

    private static bool TryGetChannelId(JsonElement frame, out string channelId)
    {
        if (frame.TryGetProperty("channelId", out var channelIdProperty)
            && channelIdProperty.GetString() is { Length: > 0 } value)
        {
            channelId = value;
            return true;
        }

        channelId = string.Empty;
        return false;
    }

    private sealed class ReverseHttpMessageChannel : IMessageChannel, IMessageChannelRecoveryClient, IChannelRecoveryControlClient
    {
        internal Guid? OpenCorrelationId { get; init; }
        private readonly ReverseHttpTransport owner;
        private readonly string channelId;
        private readonly Channel<JsonElement> incoming = Channel.CreateUnbounded<JsonElement>();
        private readonly AcknowledgedChannelLifetime? lifetime;
        private int retiring;
        private int recoveryRetired;
        private readonly ChannelRecoveryControlSends controlSends = new();
        private readonly object retirementGate = new();
        private Task? disposal;
        private readonly bool retirementQuery;
        private readonly TaskCompletionSource recoveryAdmission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Exception?> carrierEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ReverseHttpMessageChannel(ReverseHttpTransport owner, string channelId, bool acknowledged = false,
            bool retirementQuery = false)
        {
            this.owner = owner;
            this.channelId = channelId;
            this.retirementQuery = retirementQuery;
            _ = this.recoveryAdmission.Task.ContinueWith(completed => _ = completed.Exception,
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            this.Writer = new MultiplexingChannelWriter(owner.registrationChannel.Writer, channelId);
            if (acknowledged)
            {
                this.incoming = Channel.CreateBounded<JsonElement>(4);
                this.lifetime = new(() => owner.registrationChannel.Writer.WriteAsync(
                    JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                    {
                        ["type"] = "channel-close", ["channelId"] = channelId, ["acknowledged-lifetime"] = true,
                    })).AsTask(), () =>
                    {
                        owner.channels.TryRemove(new KeyValuePair<string, ReverseHttpMessageChannel>(channelId, this));
                        (retirementQuery ? owner.retirementQueryCapacity : owner.acknowledgedChannelCapacity).Release();
                    });
            }
        }

        internal bool IsAcknowledged => this.lifetime is not null;
        internal bool IsRecoveryRetired => Volatile.Read(ref this.recoveryRetired) != 0;
        public Task<Exception?> CarrierEnded => this.carrierEnded.Task;
        internal void AdmitRecovery() => this.recoveryAdmission.TrySetResult();
        public Task<JsonElement> RecoverAsync(Guid operationId, JsonElement request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var owned = this.owner.recoveryControls.RequestAsync(this.channelId, operationId, request,
                payload => this.controlSends.SendAsync(async () =>
            {
                void Observe(string stage) => this.owner.RecoveryControlObserved?.Invoke(
                    $"CONTROL channel={this.channelId}; operation={operationId}; bank={ChannelRecoveryControlRequest.Bank(request)}; {stage}");
                Observe("write-owner-enter");
                try
                {
                    await this.recoveryAdmission.Task.ConfigureAwait(false);
                    if (Volatile.Read(ref this.owner.transportEnded) != 0)
                    {
                        var failure = this.owner.physicalFailure ??
                            throw new TransportException("The reverse relay ended without its physical outcome.");
                        if (failure is TransportReceiveInterruptedException &&
                            ChannelRecoveryControlRequest.IsAttachmentDeliveryCredit(request))
                            throw new MainDeliveryCreditWriteLostException(this.channelId, operationId, failure);
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                    }
                    Observe("relay-write-enter");
                    await this.owner.registrationChannel.Writer.WriteAsync(JsonSerializer.SerializeToElement(new
                    {
                        type = "channel-recovery-control", channelId = this.channelId, payload,
                    })).ConfigureAwait(false);
                    Observe("write-completed");
                }
                catch (TransportReceiveInterruptedException error) when (
                    ReferenceEquals(error, this.owner.physicalFailure) &&
                    ChannelRecoveryControlRequest.IsAttachmentDeliveryCredit(request))
                {
                    Observe($"write-failed={error.GetType().Name}");
                    throw new MainDeliveryCreditWriteLostException(this.channelId, operationId, error);
                }
                catch (Exception error) { Observe($"write-failed={error.GetType().Name}"); throw; }
                finally { Observe("write-owner-drained"); }
            }), CancellationToken.None);
            _ = owned.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return owned.WaitAsync(cancellationToken);
        }
        public void MaskRetiringMessages()
        {
            Interlocked.Exchange(ref this.retiring, 1);
            this.incoming.Writer.TryComplete();
        }

        public void ConfirmRetirement(MessageChannelRecoveryTicket ticket, MessageChannelRecoveryReceipt receipt)
        {
            if (receipt.Ticket != ticket || receipt.RetiredThrough < ticket.Generation ||
                ticket.AllocationId.ToString("D") != this.channelId || this.lifetime is null)
                throw new TransportException("A recovery receipt belongs to a different allocation.");
            this.lifetime.ConfirmAuthority();
        }
        public ChannelWriter<JsonElement> Writer { get; }

        public ChannelReader<JsonElement> Reader => this.incoming.Reader;

        public void DeliverIncoming(JsonElement payload)
        {
            if (Volatile.Read(ref this.retiring) != 0) return;
            if (!this.incoming.Writer.TryWrite(payload) && Volatile.Read(ref this.retiring) == 0)
                throw new TransportException("The channel receive capacity was exceeded or closed.");
        }

        public void CompleteIncoming(Exception? error = null)
        {
            this.carrierEnded.TrySetResult(error);
            this.recoveryAdmission.TrySetException(error ?? new TransportException("The reverse carrier closed before admission."));
            this.incoming.Writer.TryComplete(error);
        }
        internal void Retired(Exception? error, JsonElement? response)
        {
            this.lifetime?.Complete(error);
            if (error is not null) this.CompleteIncoming(error);
            else if (response is { } result) this.DeliverIncoming(result);
            else if (this.retirementQuery) this.CompleteIncoming();
        }
        internal void TransportClosed(Exception error)
        {
            this.CompleteIncoming(error);
            this.lifetime?.Complete(error);
        }

        public ValueTask DisposeAsync()
        {
            TaskCompletionSource completion;
            Task writes;
            lock (this.retirementGate)
            {
                if (this.disposal is not null) return new(this.disposal);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                this.disposal = completion.Task;
                Interlocked.Exchange(ref this.retiring, 1);
                writes = this.controlSends.Close();
            }
            this.CompleteIncoming();
            _ = this.RetireAsync(writes, completion);
            return new(completion.Task);
        }

        internal Task CloseControlAdmission() => this.controlSends.Close();

        private async Task RetireAsync(Task writes, TaskCompletionSource completion)
        {
            List<Exception> failures = [];
            try { await writes.ConfigureAwait(false); }
            catch (Exception error)
            {
                failures.Add(this.lifetime is null && ChannelRecoveryControlSends.OnlyPhysicalCreditWritesFailed(writes)
                    ? new MainDeliveryCreditCarrierLostException(this, writes.Exception!)
                    : writes.Exception ?? error);
            }
            try
            {
                if (this.lifetime is { } lifetime) await lifetime.RetireAsync().ConfigureAwait(false);
                else await this.RetireLegacyAsync().ConfigureAwait(false);
            }
            catch (Exception error) { failures.Add(error); }
            Volatile.Write(ref this.recoveryRetired, 1);
            this.owner.recoveryControls.CloseAttachmentCarrier(this.channelId,
                new EndOfStreamException("The logical CONTROL carrier's admitted sends have drained."));
            if (failures.Count == 0) completion.TrySetResult();
            else if (failures.Count == 1) completion.TrySetException(failures[0]);
            else completion.TrySetException(new AggregateException("Reverse CONTROL carrier retirement failed.", failures));
        }

        private async Task RetireLegacyAsync()
        {
            this.owner.channels.TryRemove(this.channelId, out _);
            try
            {
                using var document = JsonDocument.Parse($$"""{"type":"channel-close","channelId":"{{this.channelId}}"}""");
                await this.owner.registrationChannel.Writer.WriteAsync(document.RootElement.Clone()).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }
    }
}
