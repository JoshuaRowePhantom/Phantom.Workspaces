using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace Phantom.Workspaces.Transport.Http;

public sealed class ServerHttpTransport : IAsyncDisposable
{
    private readonly WebSocket socket;
    private readonly TransportRegistry registry;
    private readonly TimeSpan leaseDuration;
    private readonly ConcurrentDictionary<string, ChannelLease> channels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StreamLease> streams = new(StringComparer.Ordinal);
    private readonly AcknowledgedServerChannels acknowledgedChannels = new();
    private readonly ChannelRecoveryControlServer recoveryControls = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly CancellationTokenSource shutdown = new();
    private readonly CancellationTokenSource receiveShutdown = new();
    private long lastFrameTicks = DateTimeOffset.UtcNow.UtcTicks;
    private int disposed;
    private readonly Lazy<Task> retirement;

    public ServerHttpTransport(WebSocket socket, TransportRegistry registry, TimeSpan? leaseDuration = null)
    {
        this.socket = socket ?? throw new ArgumentNullException(nameof(socket));
        this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
        this.leaseDuration = leaseDuration ?? TimeSpan.FromSeconds(90);
        this.retirement = new(this.RetireAsync);
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() => stopRequested.TrySetResult());
        var leaseTask = this.LeaseLoopAsync(this.shutdown.Token);
        var reading = this.ReadLoopAsync(this.receiveShutdown.Token, this.shutdown.Token);
        try
        {
            await Task.WhenAny(reading, stopRequested.Task).ConfigureAwait(false);
            if (stopRequested.Task.IsCompleted)
                await this.DisposeAsync().ConfigureAwait(false);
            await reading.ConfigureAwait(false);
        }
        finally
        {
            await this.DisposeAsync().ConfigureAwait(false);
            await leaseTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    internal Task SendChannelMessageAsync(string channelId, JsonElement payload, CancellationToken ct)
        => this.SendFrameAsync(new TransportFrame
        {
            Type = TransportFrame.Types.ChannelMessage,
            ChannelId = channelId,
            Payload = payload.Clone(),
        }, ct);

    internal Task SendChannelCloseAsync(string channelId, CancellationToken ct)
        => this.SendFrameAsync(new TransportFrame { Type = TransportFrame.Types.ChannelClose, ChannelId = channelId }, ct);

    internal Task SendStreamDataAsync(string streamId, ReadOnlyMemory<byte> payload, CancellationToken ct)
        => this.SendFrameAsync(new TransportFrame
        {
            Type = TransportFrame.Types.StreamData,
            StreamId = streamId,
            Data = Convert.ToBase64String(payload.Span),
        }, ct);

    internal Task SendStreamCloseAsync(string streamId, CancellationToken ct)
        => this.SendFrameAsync(new TransportFrame { Type = TransportFrame.Types.StreamClose, StreamId = streamId }, ct);

    private async Task ReadLoopAsync(CancellationToken cancellationToken, CancellationToken handlerCancellation)
    {
        var buffer = new byte[64 * 1024];
        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref this.disposed) == 0 &&
            this.socket.State == WebSocketState.Open)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await this.socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Text && Volatile.Read(ref this.disposed) == 0)
            {
                Volatile.Write(ref this.lastFrameTicks, DateTimeOffset.UtcNow.UtcTicks);
                await this.DispatchFrameAsync(JsonSerializer.Deserialize<TransportFrame>(message.ToArray())!, handlerCancellation).ConfigureAwait(false);
            }
        }
    }

    private async Task DispatchFrameAsync(TransportFrame frame, CancellationToken cancellationToken)
    {
        switch (frame.Type)
        {
            case "channel-recovery-control":
                if (frame.ChannelId is not { } carrier || frame.Payload is not { } control ||
                    !this.channels.TryGetValue(carrier, out var admitted))
                    throw new TransportException("Recovery control requires an admitted carrier.");
                var recovery = control.Deserialize<ChannelRecoveryControlRequest>()
                    ?? throw new TransportException("Recovery control request is missing.");
                if (!this.recoveryControls.Start(async () =>
                {
                    ChannelRecoveryControlReply reply;
                    try
                    {
                        var result = await this.registry.OnRecoveryControlAsync(
                            recovery.Request, admitted.Channel, this.shutdown.Token).ConfigureAwait(false);
                        reply = new(recovery.OperationId, result);
                    }
                    catch (OperationCanceledException) when (this.shutdown.IsCancellationRequested) { return; }
                    catch (Exception) { reply = new(recovery.OperationId, null, "recovery-control-failed"); }
                    await this.SendFrameAsync(new()
                    {
                        Type = "channel-recovery-result", ChannelId = carrier,
                        Payload = JsonSerializer.SerializeToElement(reply),
                    // This reply is already owned; retirement must join its write, not cancel it.
                    }, CancellationToken.None).ConfigureAwait(false);
                }, ChannelRecoveryControlRequest.Bank(recovery.Request), admitted.Channel.DeliveryReplies))
                    await this.SendFrameAsync(new()
                    {
                        Type = "channel-recovery-result", ChannelId = carrier,
                        Payload = JsonSerializer.SerializeToElement(new ChannelRecoveryControlReply(
                            recovery.OperationId, null, "main-credit-carrier-ended")),
                    }, cancellationToken).ConfigureAwait(false);
                break;
            case TransportFrame.Types.ChannelOpen:
                await this.OpenChannelAsync(frame, cancellationToken).ConfigureAwait(false);
                break;
            case TransportFrame.Types.ChannelMessage:
                if (frame.ChannelId is not null && frame.Payload is { } acknowledgedPayload
                    && await this.acknowledgedChannels.ReceiveAsync(frame.ChannelId, acknowledgedPayload).ConfigureAwait(false))
                    break;
                if (frame.ChannelId is not null
                    && frame.Payload is { } payload
                    && this.channels.TryGetValue(frame.ChannelId, out var channelLease))
                {
                    await channelLease.Channel.ReceiveAsync(payload).ConfigureAwait(false);
                }
                break;
            case TransportFrame.Types.ChannelClose:
                if (frame.ChannelId is not null && frame.AcknowledgedLifetime)
                {
                    if (!this.acknowledgedChannels.RequestClose(frame.ChannelId))
                    {
                        if (this.channels.ContainsKey(frame.ChannelId))
                            throw new TransportException("A channel allocation has a different lifetime.");
                        await this.SendRetiredAsync(frame.ChannelId, null).ConfigureAwait(false);
                    }
                    break;
                }
                if (frame.ChannelId is not null && this.channels.TryRemove(frame.ChannelId, out var channel))
                {
                    channel.Channel.Complete();
                    await channel.Lease.DisposeAsync().ConfigureAwait(false);
                }
                break;
            case TransportFrame.Types.StreamOpen:
                await this.OpenStreamAsync(frame, cancellationToken).ConfigureAwait(false);
                break;
            case TransportFrame.Types.StreamData:
                if (frame.StreamId is not null
                    && frame.Data is not null
                    && this.streams.TryGetValue(frame.StreamId, out var streamLease))
                {
                    await streamLease.Stream.ReceiveAsync(Convert.FromBase64String(frame.Data), cancellationToken).ConfigureAwait(false);
                }
                break;
            case TransportFrame.Types.StreamClose:
                if (frame.StreamId is not null && this.streams.TryRemove(frame.StreamId, out var stream))
                {
                    stream.Stream.Complete();
                    await stream.Lease.DisposeAsync().ConfigureAwait(false);
                }
                break;
            case TransportFrame.Types.TransportClose:
                await this.DisposeAsync().ConfigureAwait(false);
                break;
        }
    }

    private async Task OpenChannelAsync(TransportFrame frame, CancellationToken cancellationToken)
    {
        if (frame.ChannelId is not { Length: > 0 } channelId || frame.Request is not { } request)
        {
            return;
        }

        var channel = new ServerMessageChannel(this, channelId,
            request.ValueKind == JsonValueKind.Object &&
            request.TryGetProperty(MessageChannelRecoveryTicket.RequestProperty, out _));
        if (AcknowledgedChannelLifetime.IsRequested(request))
        {
            var recoveryTicket = MessageChannelRecoveryTicket.Read(request);
            try
            {
            var recoveryScope = recoveryTicket is null ? null : this.registry.RecoveryRegistry.GetScope(recoveryTicket.ScopeId);
            if (this.channels.ContainsKey(channelId))
                throw new TransportException("A channel allocation identifier was reused.");
            if (!this.acknowledgedChannels.TryOpen(channelId, channel, () => channel.Complete(),
                channel.ReceiveAsync, async token =>
                {
                    var owner = await this.registry.OnChannelOpenAsync(request, channel, token).ConfigureAwait(false);
                    if (owner is null)
                        await this.SendFrameAsync(new TransportFrame
                        {
                            Type = TransportFrame.Types.ChannelOpenError, ChannelId = channelId,
                            ErrorCode = "not-found", Message = "No listener handled the channel request.",
                        }, CancellationToken.None).ConfigureAwait(false);
                    return owner;
                }, (error, response) => this.SendRetiredAsync(channelId, error, response), recoveryScope, recoveryTicket,
                request.TryGetProperty("transport-retirement-query", out var query) && query.ValueKind == JsonValueKind.True))
            {
                channel.Complete();
                await this.SendFrameAsync(new TransportFrame
                {
                    Type = TransportFrame.Types.ChannelOpenError, ChannelId = channelId,
                    ErrorCode = "capacity-exceeded", Message = "The channel allocation capacity was exceeded.",
                }, cancellationToken).ConfigureAwait(false);
                await this.SendRetiredAsync(channelId, null).ConfigureAwait(false);
            }
            }
            catch (TransportException) when (recoveryTicket is not null)
            {
                channel.Complete();
                await this.SendFrameAsync(new TransportFrame
                {
                    Type = TransportFrame.Types.ChannelOpenError, ChannelId = channelId,
                    ErrorCode = "recovery-fenced", Message = "The recovery allocation is unavailable.",
                }, cancellationToken).ConfigureAwait(false);
                await this.SendRetiredAsync(channelId, null).ConfigureAwait(false);
            }
            return;
        }
        var lease = await this.registry.OnChannelOpenAsync(request, channel, cancellationToken).ConfigureAwait(false);
        if (lease is null)
        {
            channel.Complete();
            await this.SendFrameAsync(new TransportFrame
            {
                Type = TransportFrame.Types.ChannelOpenError,
                ChannelId = channelId,
                ErrorCode = "not-found",
                Message = "No listener handled the channel request.",
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        this.channels[channelId] = new ChannelLease(channel, lease);
    }

    private async Task OpenStreamAsync(TransportFrame frame, CancellationToken cancellationToken)
    {
        if (frame.StreamId is not { Length: > 0 } streamId || frame.Request is not { } request)
        {
            return;
        }

        var stream = new ServerTransportStream(this, streamId);
        var lease = await this.registry.OnStreamOpenAsync(request, stream, cancellationToken).ConfigureAwait(false);
        if (lease is null)
        {
            stream.Complete();
            await this.SendFrameAsync(new TransportFrame
            {
                Type = TransportFrame.Types.ChannelOpenError,
                StreamId = streamId,
                ErrorCode = "not-found",
                Message = "No listener handled the stream request.",
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        this.streams[streamId] = new StreamLease(stream, lease);
    }

    private async Task LeaseLoopAsync(CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Max(10, this.leaseDuration.TotalMilliseconds / 3));
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var elapsed = DateTimeOffset.UtcNow - new DateTimeOffset(Volatile.Read(ref this.lastFrameTicks), TimeSpan.Zero);
                if (elapsed >= this.leaseDuration)
                {
                    await this.SendFrameAsync(new TransportFrame { Type = TransportFrame.Types.TransportClose }, CancellationToken.None).ConfigureAwait(false);
                    await this.DisposeAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SendFrameAsync(TransportFrame frame, CancellationToken ct)
    {
        if (this.socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        await this.sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await this.socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            this.sendLock.Release();
        }
    }

    private Task SendRetiredAsync(string id, Exception? error, JsonElement? response = null)
        => this.SendFrameAsync(new TransportFrame
        {
            Type = AcknowledgedChannelLifetime.RetiredFrame, ChannelId = id,
            ErrorCode = error is null ? null : "channel-retirement-failed",
            Payload = response,
        }, CancellationToken.None);

    public ValueTask DisposeAsync() => new(this.retirement.Value);

    private async Task RetireAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        List<Exception> errors = [];
        var recoveryRetirement = this.recoveryControls.DisposeAsync();
        try { await this.shutdown.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { errors.Add(error); }
        var acknowledgedRetirement = this.acknowledgedChannels.DisposeAsync();
        foreach (var (_, channel) in this.channels)
        {
            channel.Channel.Complete();
            try { await channel.Lease.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { errors.Add(error); }
        }

        foreach (var (_, stream) in this.streams)
        {
            stream.Stream.Complete();
            try { await stream.Lease.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { errors.Add(error); }
        }
        try { await acknowledgedRetirement.ConfigureAwait(false); }
        catch (Exception error) { errors.Add(error); }
        try { await recoveryRetirement.ConfigureAwait(false); }
        catch (Exception error) { errors.Add(error); }

        this.channels.Clear();
        this.streams.Clear();
        // Cancelling a real WebSocket receive aborts the entire socket. Fence
        // admission and join admitted replies before ending that physical read.
        try { await this.receiveShutdown.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { errors.Add(error); }
        if (this.socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await this.socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        this.socket.Dispose();
        this.shutdown.Dispose();
        this.receiveShutdown.Dispose();
        this.sendLock.Dispose();
        if (errors.Count != 0) throw new AggregateException("Transport retirement failed.", errors);
    }

    private sealed record ChannelLease(ServerMessageChannel Channel, IAsyncDisposable Lease);

    private sealed record StreamLease(ServerTransportStream Stream, IAsyncDisposable Lease);

    private sealed class ServerMessageChannel(ServerHttpTransport transport, string channelId, bool recoverable)
        : IMessageChannel, IMessageChannelRecoveryServer
    {
        public MessageChannelRecoveryRegistry RecoveryRegistry => transport.registry.RecoveryRegistry;
        public bool SupportsRecoveryControl => true;
        internal ChannelRecoveryControlSends DeliveryReplies { get; } = new();
        private readonly Channel<JsonElement> inbound = Channel.CreateUnbounded<JsonElement>();

        public ChannelWriter<JsonElement> Writer => new ForwardingWriter(transport, channelId);

        public ChannelReader<JsonElement> Reader => this.inbound.Reader;

        public ValueTask ReceiveAsync(JsonElement payload) => this.inbound.Writer.WriteAsync(payload.Clone());

        public void Complete(Exception? exception = null) => this.inbound.Writer.TryComplete(exception);

        public async ValueTask DisposeAsync()
        {
            await this.DeliveryReplies.Close().ConfigureAwait(false);
            this.Complete();
            if (!recoverable)
                await transport.SendChannelCloseAsync(channelId, CancellationToken.None).ConfigureAwait(false);
        }

        private sealed class ForwardingWriter(ServerHttpTransport transport, string channelId) : ChannelWriter<JsonElement>
        {
            public override bool TryWrite(JsonElement item)
            {
                _ = this.WriteAsync(item);
                return true;
            }

            public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
                => ValueTask.FromResult(true);

            public override async ValueTask WriteAsync(JsonElement item, CancellationToken cancellationToken = default)
                => await transport.SendChannelMessageAsync(channelId, item, cancellationToken).ConfigureAwait(false);
        }
    }
}
