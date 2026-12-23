using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Phantom.Workspaces.Transport.Http;

public sealed class HttpTransport : ITransport
{
    private readonly WebSocket socket;
    private readonly ConcurrentDictionary<string, HttpTransportChannel> channels = new();
    private readonly ConcurrentDictionary<string, HttpTransportStream> streams = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly SemaphoreSlim acknowledgedChannelCapacity = new(8, 8);
    private readonly SemaphoreSlim retirementQueryCapacity = new(8, 8);
    private readonly ChannelRecoveryControlClient recoveryControls = new();
    private readonly ChannelRecoveryControlSends ordinaryCloseSends = new();
    private readonly CancellationTokenSource keepaliveShutdown = new();
    private readonly Task readLoop;
    private readonly Task keepaliveLoop;
    private readonly Lazy<Task> retirement;
    private int disposed;
    private readonly object admissionGate = new();
    private Task? controlDrain;

    public HttpTransport(WebSocket socket, TimeSpan? keepaliveInterval = null)
    {
        this.socket = socket ?? throw new ArgumentNullException(nameof(socket));
        this.retirement = new(this.RetireAsync);
        this.readLoop = Task.Run(this.ReadLoopAsync);
        this.keepaliveLoop = Task.Run(() => this.KeepaliveLoopAsync(keepaliveInterval ?? TimeSpan.FromSeconds(30)));
    }

    public async Task<IMessageChannel> ConnectToMessageChannelAsync(JsonElement request, CancellationToken ct = default)
    {
        this.ThrowIfDisposed();
        var acknowledged = AcknowledgedChannelLifetime.IsRequested(request);
        var retirementQuery = MessageChannelRecoveryTicket.IsRetirementQuery(request);
        var ticket = MessageChannelRecoveryTicket.Read(request);
        if (acknowledged) await (retirementQuery ? this.retirementQueryCapacity : this.acknowledgedChannelCapacity)
            .WaitAsync(ct).ConfigureAwait(false);
        var channelId = (ticket?.AllocationId ?? Guid.NewGuid()).ToString("D");
        var channel = new HttpTransportChannel(this, channelId, acknowledged, retirementQuery)
        { OpenCorrelationId = ChannelOpenRejectedException.ReadCorrelation(request) };
        lock (this.admissionGate)
        {
            if (this.controlDrain is not null || Volatile.Read(ref this.disposed) != 0)
            {
                if (acknowledged) (retirementQuery ? this.retirementQueryCapacity : this.acknowledgedChannelCapacity).Release();
                throw new ObjectDisposedException(nameof(HttpTransport));
            }
            this.channels[channelId] = channel;
        }

        try
        {
            await this.SendFrameAsync(new TransportFrame
            {
                Type = TransportFrame.Types.ChannelOpen,
                ChannelId = channelId,
                Request = request.Clone(),
            }, ct).ConfigureAwait(false);
        }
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
        this.ThrowIfDisposed();
        var streamId = Guid.NewGuid().ToString("D");
        var stream = new HttpTransportStream(this, streamId);
        this.streams[streamId] = stream;

        try
        {
            await this.SendFrameAsync(new TransportFrame
            {
                Type = TransportFrame.Types.StreamOpen,
                StreamId = streamId,
                Request = request.Clone(),
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            this.streams.TryRemove(streamId, out _);
            throw;
        }

        return stream;
    }

    internal void NotifyStreamDisposed(string streamId)
    {
        if (this.streams.TryRemove(streamId, out _) && Volatile.Read(ref this.disposed) == 0)
        {
            _ = this.SendStreamCloseAsync(streamId, CancellationToken.None);
        }
    }

    internal Task SendChannelMessageAsync(string channelId, JsonElement payload, CancellationToken ct)
        => this.SendFrameAsync(new TransportFrame
        {
            Type = TransportFrame.Types.ChannelMessage,
            ChannelId = channelId,
            Payload = payload.Clone(),
        }, ct);

    internal Func<Task>? BeforeRecoveryControlSendAsync { get; set; }
    internal Action<string>? RecoveryControlObserved { get; set; }

    internal Task<JsonElement> RecoverAsync(string channelId, Guid operationId, JsonElement request,
        CancellationToken cancellationToken, Func<Func<Task>, Task> admitSend)
        => this.recoveryControls.RequestAsync(channelId, operationId, request, payload => admitSend(async () =>
        {
            void Observe(string stage) => this.RecoveryControlObserved?.Invoke(
                $"CONTROL channel={channelId}; operation={operationId}; bank={ChannelRecoveryControlRequest.Bank(request)}; {stage}");
            Observe("write-owner-enter");
            if (this.BeforeRecoveryControlSendAsync is { } beforeSend)
                await beforeSend().ConfigureAwait(false);
            try
            {
                await this.SendFrameAsync(new()
                {
                    Type = "channel-recovery-control", ChannelId = channelId, Payload = payload,
                }, CancellationToken.None, Observe).ConfigureAwait(false);
                Observe("write-completed");
            }
            catch (PhysicalControlWriteInterruptedException error) when (ChannelRecoveryControlRequest.IsAttachmentDeliveryCredit(request))
            {
                Observe($"write-failed={error.GetType().Name}");
                throw new MainDeliveryCreditWriteLostException(channelId, operationId, error);
            }
            catch (Exception error) { Observe($"write-failed={error.GetType().Name}"); throw; }
            finally { Observe("write-owner-drained"); }
        }), cancellationToken);

    internal Task SendChannelCloseAsync(string channelId, CancellationToken ct, bool acknowledged = false)
    {
        Task SendAsync() => this.SendFrameAsync(new TransportFrame
        {
            Type = TransportFrame.Types.ChannelClose, ChannelId = channelId, AcknowledgedLifetime = acknowledged,
        }, ct);
        if (acknowledged) return SendAsync();
        // Physical retirement owns later ordinary closes, but never a signed allocation receipt.
        return this.ordinaryCloseSends.TryReserve(out var owner)
            ? owner!.RunAsync(SendAsync) : Task.CompletedTask;
    }

    internal void ReleaseAcknowledgedChannel(string id, HttpTransportChannel channel, bool retirementQuery)
    {
        this.channels.TryRemove(new KeyValuePair<string, HttpTransportChannel>(id, channel));
        (retirementQuery ? this.retirementQueryCapacity : this.acknowledgedChannelCapacity).Release();
    }

    internal void EndRecoveryCarrier(string id, HttpTransportChannel channel)
    {
        if (!channel.IsAcknowledged)
            this.channels.TryRemove(new KeyValuePair<string, HttpTransportChannel>(id, channel));
        this.recoveryControls.CloseAttachmentCarrier(id,
            new EndOfStreamException("The logical CONTROL carrier's admitted sends have drained."));
    }

    internal Task SendStreamDataAsync(string streamId, ReadOnlyMemory<byte> payload, CancellationToken ct)
        => this.SendFrameAsync(new TransportFrame
        {
            Type = TransportFrame.Types.StreamData,
            StreamId = streamId,
            Data = Convert.ToBase64String(payload.Span),
        }, ct);

    internal Task SendStreamCloseAsync(string streamId, CancellationToken ct)
        => this.SendFrameAsync(new TransportFrame { Type = TransportFrame.Types.StreamClose, StreamId = streamId }, ct);

    public ValueTask DisposeAsync() => new(this.retirement.Value);

    private async Task RetireAsync()
    {
        Volatile.Write(ref this.disposed, 1);
        this.CloseControlAdmission();
        var ordinaryCloseDrain = this.ordinaryCloseSends.Close();
        try
        {
            await ordinaryCloseDrain.ConfigureAwait(false);
            try
            {
                if (this.socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await this.SendFrameAsync(new TransportFrame { Type = TransportFrame.Types.TransportClose }, CancellationToken.None).ConfigureAwait(false);
                    await this.sendLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        await this.socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "disposed", CancellationToken.None).ConfigureAwait(false);
                    }
                    finally { this.sendLock.Release(); }
                }
            }
            catch
            {
            }
        }
        finally
        {
            this.keepaliveShutdown.Cancel();

            // Force the read loop to exit while letting it drain any frames already
            // buffered on the socket first. Disposing the socket signals EOF /
            // aborts pending ReceiveAsync calls, so the read loop dispatches any
            // remaining inbound frames (delivering them to their channels/streams)
            // before returning. Only AFTER that draining is complete do we call
            // CompleteAll, so channels never lose an inbound ChannelMessage /
            // streams never lose an inbound StreamData that had already been
            // received when dispose was requested.
            try
            {
                this.socket.Dispose();
            }
            catch
            {
            }

            await Task.WhenAll(this.readLoop, this.keepaliveLoop).ConfigureAwait(false);

            this.CompleteAll(new ObjectDisposedException(nameof(HttpTransport)));
            try { await Task.WhenAll(ordinaryCloseDrain, this.controlDrain!).ConfigureAwait(false); }
            finally
            {
                this.keepaliveShutdown.Dispose();
                this.sendLock.Dispose();
            }
        }
    }

    private async Task SendFrameAsync(TransportFrame frame, CancellationToken ct, Action<string>? observe = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        await this.sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            observe?.Invoke("socket-write-enter");
            try { await this.socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false); }
            catch (OperationCanceledException error)
            {
                observe?.Invoke($"socket-write-canceled; suppliedRequested={ct.IsCancellationRequested}; tokenMatches={error.CancellationToken == ct}; errorCanCancel={error.CancellationToken.CanBeCanceled}; state={this.socket.State}");
                if (frame.Type == "channel-recovery-control" && !ct.CanBeCanceled &&
                    error.CancellationToken == ct && this.socket.State is WebSocketState.Aborted or WebSocketState.Closed)
                    throw new PhysicalControlWriteInterruptedException(error);
                throw;
            }
            catch (Exception error) when (frame.Type == "channel-recovery-control" &&
                error is WebSocketException or ObjectDisposedException &&
                this.socket.State is WebSocketState.Aborted or WebSocketState.Closed)
            {
                throw new PhysicalControlWriteInterruptedException(error);
            }
        }
        finally
        {
            this.sendLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        try
        {
            // Loop until the socket returns a Close frame or ReceiveAsync throws
            // (which happens when the socket is disposed / aborted). Do NOT gate
            // on this.socket.State: DisposeAsync calls socket.Dispose() to force
            // this loop to unblock, but any frames already buffered on the
            // transport (e.g. a ChannelMessage the peer sent right before
            // TransportClose) must still be dispatched to their channels before
            // we exit. A state-based check races with dispose and drops those
            // buffered frames, which is the #1183 dispose race.
            while (true)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    try
                    {
                        result = await this.socket.ReceiveAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException error) when (Volatile.Read(ref this.disposed) == 0)
                    {
                        // Socket abort can cancel its internal receive without an external token.
                        // Complete readers here, not around dispatch where cancellation may be an integrity failure.
                        this.CompleteAll(new TransportReceiveInterruptedException(error));
                        return;
                    }
                    catch (ObjectDisposedException error) when (Volatile.Read(ref this.disposed) == 0 &&
                        this.socket.State is WebSocketState.Aborted or WebSocketState.Closed)
                    {
                        this.CompleteAll(new TransportReceiveInterruptedException(error));
                        return;
                    }
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        if (Volatile.Read(ref this.disposed) == 0)
                        {
                            this.CompleteAll(new TransportReceiveInterruptedException(
                                new EndOfStreamException("HTTP transport closed.")));
                        }

                        return;
                    }

                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    await this.DispatchFrameAsync(JsonSerializer.Deserialize<TransportFrame>(message.ToArray())!).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException error)
        {
            if (Volatile.Read(ref this.disposed) == 0) this.CompleteAll(error);
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref this.disposed) == 0)
            {
                this.CompleteAll(ex);
            }
        }
    }

    private async Task DispatchFrameAsync(TransportFrame frame)
    {
        switch (frame.Type)
        {
            case "channel-recovery-result":
                if (frame.ChannelId is not { } carrier || frame.Payload is not { } recovery)
                    throw new TransportException("Recovery control reply has no carrier or result.");
                this.recoveryControls.Receive(carrier, recovery,
                    () => this.channels.TryGetValue(carrier, out var current) && current.IsRecoveryAdmitted);
                break;
            case TransportFrame.Types.ChannelMessage:
                if (frame.ChannelId is not null && this.channels.TryGetValue(frame.ChannelId, out var channel) && frame.Payload is { } payload)
                {
                    await channel.ReceiveAsync(payload).ConfigureAwait(false);
                }
                break;
            case TransportFrame.Types.ChannelOpenError:
                if (frame.ChannelId is not null)
                {
                    if (this.channels.TryGetValue(frame.ChannelId, out var failedChannel))
                    {
                        var error = ChannelOpenRejectedException.Create(frame.ChannelId, failedChannel.OpenCorrelationId,
                            frame.ErrorCode, frame.Message ?? "Channel open failed.", frame.ErrorDetails);
                        // Open rejection is not a transport-wide retirement receipt.
                        failedChannel.ReceiveOpenError(error);
                    }
                }
                else if (frame.StreamId is not null && this.streams.TryRemove(frame.StreamId, out var failedStream))
                {
                    failedStream.Fault(new TransportException(frame.Message ?? "Stream open failed."));
                }
                break;
            case TransportFrame.Types.ChannelClose:
                if (frame.ChannelId is not null && this.channels.TryGetValue(frame.ChannelId, out var closed))
                {
                    closed.MaskRetiringMessages();
                    closed.Complete();
                }
                break;
            case AcknowledgedChannelLifetime.RetiredFrame:
                if (frame.ChannelId is not null && this.channels.TryGetValue(frame.ChannelId, out var retired))
                    await retired.RetiredAsync(frame.ErrorCode is null ? null
                        : new TransportException("The remote channel could not be retired."), frame.Payload).ConfigureAwait(false);
                break;
            case TransportFrame.Types.StreamData:
                if (frame.StreamId is not null
                    && frame.Data is not null
                    && this.streams.TryGetValue(frame.StreamId, out var streamForData))
                {
                    await streamForData.ReceiveAsync(Convert.FromBase64String(frame.Data), CancellationToken.None).ConfigureAwait(false);
                }
                break;
            case TransportFrame.Types.StreamClose:
                if (frame.StreamId is not null && this.streams.TryRemove(frame.StreamId, out var closedStream))
                {
                    closedStream.Complete();
                }
                break;
            case TransportFrame.Types.TransportClose:
                this.CompleteAll(new TransportException("Remote transport closed."));
                break;
        }
    }

    private async Task KeepaliveLoopAsync(TimeSpan interval)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(this.keepaliveShutdown.Token).ConfigureAwait(false))
            {
                await this.SendFrameAsync(new TransportFrame { Type = TransportFrame.Types.Keepalive }, this.keepaliveShutdown.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void CompleteAll(Exception ex)
    {
        this.RecoveryControlObserved?.Invoke($"physical-end={ex.GetType().Name}");
        this.CloseControlAdmission();
        foreach (var channel in this.channels.Values)
        {
            channel.CompleteTransport(ex);
        }
        this.recoveryControls.Close(ex);
        this.AfterRecoveryControlsClosed?.Invoke();

        foreach (var stream in this.streams.Values)
        {
            stream.Fault(ex);
        }

        this.channels.Clear();
        this.streams.Clear();
    }

    internal Action? AfterRecoveryControlsClosed { get; set; }

    private void CloseControlAdmission()
    {
        lock (this.admissionGate)
            this.controlDrain ??= Task.WhenAll(this.channels.Values.Select(channel =>
                ChannelRecoveryControlSends.DrainLocalOwnersAsync(channel.CloseControlAdmission())));
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref this.disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(HttpTransport));
        }
    }
}
