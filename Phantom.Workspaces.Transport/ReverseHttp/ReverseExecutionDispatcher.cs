using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Phantom.Workspaces.Transport.Logging;

namespace Phantom.Workspaces.Transport.ReverseHttp;

public enum ReverseDispatchStopReason
{
    Stopped,
    ChannelClosed,
    DispatchFailed,
}

public readonly record struct ReverseDispatchOutcome(ReverseDispatchStopReason Reason, string? ExceptionType = null);

/// <summary>
/// Executor-side host that services a reverse-HTTP registration channel. It reads relayed
/// <c>channel-open</c> / <c>stream-open</c> frames (forwarded by the hub from a remote forwarding
/// client) and dispatches them to the local transport listeners registered in the supplied
/// <see cref="TransportRegistry"/> (for example <c>ChatClientTransportListener</c>,
/// <c>McpTransportListener</c> and <c>ShellTransportListener</c>), wiring inbound
/// <c>channel-message</c> frames back to the accepted logical channel and multiplexing the
/// listener's outbound writes back over the single registration channel.
/// </summary>
public sealed class ReverseExecutionDispatcher : IAsyncDisposable
{
    private readonly IMessageChannel registrationChannel;
    private readonly TransportRegistry registry;
    private readonly TransportPeerIdentityProvider? peerIdentities;
    private readonly Func<string, CancellationToken, Task>? registrationInfoHandler;
    private readonly ILogger logger;
    private readonly bool traceMetadata;
    private readonly ConcurrentDictionary<string, string> attempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DispatchedChannel> channels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingChannelOpen> pendingChannelOpens = new(StringComparer.Ordinal);
    private readonly AcknowledgedServerChannels acknowledgedChannels = new();
    private readonly ChannelRecoveryControlServer recoveryControls = new();
    internal Task DrainRecoveryControlsAsync() => this.recoveryControls.DrainAsync();
    private readonly ConcurrentDictionary<string, DispatchedStream> streams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IAsyncDisposable> sessions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task<ReverseDispatchOutcome> readLoop;
    private int sessionsClosed;
    private int disposed;
    private readonly Lazy<Task> retirement;

    public ReverseExecutionDispatcher(
        IMessageChannel registrationChannel,
        TransportRegistry registry,
        TransportPeerIdentityProvider? peerIdentities = null,
        Func<string, CancellationToken, Task>? registrationInfoHandler = null,
        ILoggerFactory? loggerFactory = null,
        TransportMetadataLoggingOptions? metadataLogging = null)
    {
        this.registrationChannel = registrationChannel ?? throw new ArgumentNullException(nameof(registrationChannel));
        this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
        this.peerIdentities = peerIdentities;
        this.registrationInfoHandler = registrationInfoHandler;
        this.logger = loggerFactory?.CreateLogger<ReverseExecutionDispatcher>()
            ?? NullLogger<ReverseExecutionDispatcher>.Instance;
        this.traceMetadata = (metadataLogging ?? TransportMetadataLoggingOptions.FromEnvironment()).Enabled;
        this.retirement = new(this.RetireAsync);
        this.readLoop = this.RunAsync();
    }

    public Task<ReverseDispatchOutcome> Completion => this.readLoop;

    public ValueTask DisposeAsync() => new(this.retirement.Value);

    private async Task RetireAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await this.shutdown.CancelAsync().ConfigureAwait(false);
            await this.readLoop.ConfigureAwait(false);
        }
        finally { this.shutdown.Dispose(); }
    }

    private async Task<ReverseDispatchOutcome> RunAsync()
    {
        var outcome = new ReverseDispatchOutcome(ReverseDispatchStopReason.ChannelClosed);
        Exception? primaryFailure = null;
        try
        {
            await foreach (var frame in this.registrationChannel.Reader.ReadAllAsync(this.shutdown.Token).ConfigureAwait(false))
            {
                try
                {
                    await this.DispatchAsync(frame).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    primaryFailure = error;
                    outcome = this.shutdown.IsCancellationRequested
                        ? new ReverseDispatchOutcome(ReverseDispatchStopReason.Stopped)
                        : new ReverseDispatchOutcome(ReverseDispatchStopReason.DispatchFailed, error.GetType().Name);
                    break;
                }
            }

            if (this.shutdown.IsCancellationRequested)
            {
                outcome = new ReverseDispatchOutcome(ReverseDispatchStopReason.Stopped);
            }
        }
        catch (OperationCanceledException) when (this.shutdown.IsCancellationRequested)
        {
            outcome = new ReverseDispatchOutcome(ReverseDispatchStopReason.Stopped);
        }
        catch (Exception error) when (this.registrationChannel.Reader.Completion.IsCompleted)
        {
            primaryFailure = error;
            outcome = new ReverseDispatchOutcome(ReverseDispatchStopReason.ChannelClosed, error.GetType().Name);
        }
        catch (Exception error)
        {
            primaryFailure = error;
            outcome = new ReverseDispatchOutcome(ReverseDispatchStopReason.DispatchFailed, error.GetType().Name);
        }
        finally
        {
            if (this.registrationChannel.Reader.Completion.IsFaulted)
            {
                try { await this.registrationChannel.Reader.Completion.ConfigureAwait(false); }
                catch (Exception readFailure)
                {
                    if (primaryFailure is null) primaryFailure = readFailure;
                    else if (!ReferenceEquals(primaryFailure, readFailure))
                        primaryFailure = new AggregateException("Reverse dispatch and registration pump failed.",
                            primaryFailure, readFailure);
                }
            }
            try { await this.CloseHostedSessionsAsync().ConfigureAwait(false); }
            catch (Exception cleanup) when (primaryFailure is not null)
            {
                throw new AggregateException("Reverse dispatch and actual owner retirement failed.", primaryFailure, cleanup);
            }
            this.logger.Log(
                outcome.Reason == ReverseDispatchStopReason.DispatchFailed ? LogLevel.Warning : LogLevel.Information,
                "Reverse worker dispatcher-stopped; stage {Stage}; stop-reason {StopReason}; exception-type {ExceptionType}; dispatch-active {DispatchActive}; registration-channel-open {RegistrationChannelOpen}.",
                "dispatch", outcome.Reason, outcome.ExceptionType ?? "none", false,
                !this.registrationChannel.Reader.Completion.IsCompleted);
        }

        return outcome;
    }

    private async Task CloseHostedSessionsAsync()
    {
        if (Interlocked.Exchange(ref this.sessionsClosed, 1) != 0)
        {
            return;
        }

        List<Exception> errors = [];
        try { await this.shutdown.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { errors.Add(error); }
        foreach (var channel in this.channels.Values)
        {
            channel.CompleteIncoming();
        }

        var acknowledgedRetirement = this.acknowledgedChannels.DisposeAsync();
        var controlRetirement = this.recoveryControls.DisposeAsync();
        var openings = this.pendingChannelOpens.Values.ToArray();
        foreach (var pending in openings)
        {
            try { pending.Cancel(); }
            catch (Exception error) { errors.Add(error); }
        }
        try { await Task.WhenAll(openings.Select(pending => pending.Completion)).ConfigureAwait(false); }
        catch (Exception error) { errors.Add(error); }

        foreach (var stream in this.streams.Values)
        {
            stream.CompleteIncoming();
        }

        foreach (var session in this.sessions.Values)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error) { errors.Add(error); }
        }
        try { await acknowledgedRetirement.ConfigureAwait(false); }
        catch (Exception error) { errors.Add(error); }
        try { await controlRetirement.ConfigureAwait(false); }
        catch (Exception error) { errors.Add(error); }

        this.channels.Clear();
        this.pendingChannelOpens.Clear();
        this.streams.Clear();
        this.sessions.Clear();
        this.attempts.Clear();
        if (errors.Count != 0) throw new AggregateException("Reverse hosted session retirement failed.", errors);
    }

    private async Task DispatchAsync(JsonElement frame)
    {
        if (frame.ValueKind != JsonValueKind.Object
            || !frame.TryGetProperty("type", out var typeProperty)
            || typeProperty.GetString() is not { } type)
        {
            return;
        }

        if (this.traceMetadata && this.logger.IsEnabled(LogLevel.Debug))
        {
            this.logger.LogDebug(
                "Reverse worker dispatch; attempt {Attempt}; frame {FrameType}; bytes {Bytes}; outcome received-at-worker.",
                this.MarkerFor(frame), TransportMetadataTrace.FrameType(frame),
                TransportMetadataTrace.ByteCount(frame));
        }

        switch (type)
        {
            case "channel-recovery-control":
                if (!TryGetId(frame, "channelId", out var carrierId) ||
                    !this.channels.TryGetValue(carrierId, out var carrier) || !carrier.IsRecoveryAdmitted ||
                    !frame.TryGetProperty("payload", out var control))
                    throw new TransportException("Recovery control requires an admitted reverse carrier.");
                _ = this.peerIdentities?.GetRequiredIdentity(carrier)
                    ?? throw new TransportException("Recovery control requires an authenticated reverse carrier.");
                var recovery = control.Deserialize<ChannelRecoveryControlRequest>()
                    ?? throw new TransportException("Recovery control request is missing.");
                if (!this.recoveryControls.Start(async () =>
                {
                    ChannelRecoveryControlReply reply;
                    try
                    {
                        var result = await this.registry.OnRecoveryControlAsync(
                            recovery.Request, carrier, this.shutdown.Token).ConfigureAwait(false);
                        reply = new(recovery.OperationId, result);
                    }
                    catch (OperationCanceledException) when (this.shutdown.IsCancellationRequested) { return; }
                    catch (Exception) { reply = new(recovery.OperationId, null, "recovery-control-failed"); }
                    try
                    {
                        await this.registrationChannel.Writer.WriteAsync(JsonSerializer.SerializeToElement(new
                        {
                            type = "channel-recovery-result", channelId = carrierId, payload = reply,
                        }), this.shutdown.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException error) when (this.shutdown.IsCancellationRequested &&
                        error.CancellationToken == this.shutdown.Token) { }
                }, ChannelRecoveryControlRequest.Bank(recovery.Request), carrier.DeliveryReplies))
                    await this.registrationChannel.Writer.WriteAsync(JsonSerializer.SerializeToElement(new
                    {
                        type = "channel-recovery-result", channelId = carrierId,
                        payload = new ChannelRecoveryControlReply(recovery.OperationId, null, "main-credit-carrier-ended"),
                    }), this.shutdown.Token).ConfigureAwait(false);
                break;

            case "reverse-registration-info":
                if (this.registrationInfoHandler is not null
                    && frame.TryGetProperty("hub-profile-entity-id", out var hubProfileEntityId)
                    && hubProfileEntityId.GetString() is { Length: > 0 } hubId)
                {
                    await this.registrationInfoHandler(hubId, this.shutdown.Token).ConfigureAwait(false);
                }

                break;

            case "channel-open":
                await this.StartChannelOpenAsync(frame).ConfigureAwait(false);
                break;

            case "channel-message":
                if (TryGetId(frame, "channelId", out var acknowledgedId)
                    && frame.TryGetProperty("payload", out var acknowledgedPayload)
                    && await this.acknowledgedChannels.ReceiveAsync(acknowledgedId, acknowledgedPayload).ConfigureAwait(false))
                    break;
                if (TryGetId(frame, "channelId", out var messageChannelId)
                    && this.channels.TryGetValue(messageChannelId, out var target)
                    && frame.TryGetProperty("payload", out var payload))
                {
                    target.DeliverIncoming(payload.Clone());
                }

                break;

            case "channel-close":
                if (TryGetId(frame, "channelId", out var closeChannelId))
                {
                    if (frame.TryGetProperty("acknowledged-lifetime", out var acknowledged)
                        && acknowledged.ValueKind == JsonValueKind.True)
                    {
                        if (!this.acknowledgedChannels.RequestClose(closeChannelId))
                        {
                            if (this.channels.ContainsKey(closeChannelId))
                                throw new TransportException("A channel allocation has a different lifetime.");
                            await this.SendRetiredAsync(closeChannelId, null).ConfigureAwait(false);
                        }
                        break;
                    }
                    await this.CloseChannelAsync(closeChannelId).ConfigureAwait(false);
                }

                break;

            case "stream-open":
                await this.HandleStreamOpenAsync(frame).ConfigureAwait(false);
                break;

            case "stream-data":
                if (TryGetId(frame, "streamId", out var dataStreamId)
                    && this.streams.TryGetValue(dataStreamId, out var dataStream)
                    && frame.TryGetProperty("data", out var dataProperty)
                    && dataProperty.GetString() is { } base64)
                {
                    dataStream.DeliverIncoming(Convert.FromBase64String(base64));
                }

                break;

            case "stream-close":
                if (TryGetId(frame, "streamId", out var closeStreamId))
                {
                    await this.CloseStreamAsync(closeStreamId).ConfigureAwait(false);
                }

                break;
        }
    }

    private string MarkerFor(JsonElement frame)
    {
        if (frame.TryGetProperty("channelId", out var property)
            && property.ValueKind == JsonValueKind.String
            && property.GetString() is { } id)
        {
            if (TransportMetadataTrace.FrameType(frame) == "channel-open")
                return this.attempts.GetOrAdd(id, _ => TransportMetadataTrace.MarkerForRequest(frame));
            if (TransportMetadataTrace.FrameType(frame) == "channel-close"
                && this.attempts.TryRemove(id, out var closedMarker))
                return closedMarker;
            if (this.attempts.TryGetValue(id, out var marker))
                return marker;
        }
        return TransportMetadataTrace.NewMarker();
    }

    private async Task StartChannelOpenAsync(JsonElement frame)
    {
        if (!TryGetId(frame, "channelId", out var channelId)
            || !frame.TryGetProperty("request", out var request))
        {
            return;
        }
        var diagnosticAttempt = SessionAttachDiagnosticScope.ReadValidated(frame);
        this.logger.LogInformation(
            "Reverse worker; attempt {Attempt}; stage worker-channel-open; outcome received.",
            diagnosticAttempt ?? "none");

        var acknowledged = AcknowledgedChannelLifetime.IsRequested(request);
        var channel = new DispatchedChannel(this.registrationChannel.Writer, channelId, this.registry.RecoveryRegistry,
            frame.TryGetProperty("recoveryControl", out var recoveryControl) && recoveryControl.ValueKind == JsonValueKind.True,
            acknowledged);
        if (acknowledged)
        {
            var recoveryTicket = MessageChannelRecoveryTicket.Read(request);
            try
            {
            var recoveryScope = recoveryTicket is null ? null : this.registry.RecoveryRegistry.GetScope(recoveryTicket.ScopeId);
            if (this.channels.ContainsKey(channelId))
                throw new TransportException("A channel allocation identifier was reused.");
            if (this.peerIdentities is not null && TryReadAuthenticatedPeer(frame, out var acknowledgedPeer))
                this.peerIdentities.SetIdentity(channel, acknowledgedPeer);
            if (!this.acknowledgedChannels.TryOpen(channelId, channel, channel.CompleteIncoming,
                payload =>
                {
                    channel.DeliverIncoming(payload.Clone());
                    return ValueTask.CompletedTask;
                }, async token =>
                {
                    var owner = await this.registry.OnChannelOpenAsync(request.Clone(), channel, token).ConfigureAwait(false);
                    if (owner is null)
                        await this.SendChannelOpenErrorAsync(channelId, "no-listener",
                            "No transport listener accepted the channel open request.").ConfigureAwait(false);
                    return owner;
                }, (error, response) => this.SendRetiredAsync(channelId, error, response), recoveryScope, recoveryTicket,
                request.TryGetProperty("transport-retirement-query", out var query) && query.ValueKind == JsonValueKind.True))
            {
                channel.CompleteIncoming();
                await this.RejectAcknowledgedCapacityAsync(channelId).ConfigureAwait(false);
            }
            }
            catch (TransportException) when (recoveryTicket is not null)
            {
                channel.CompleteIncoming();
                await this.SendChannelOpenErrorAsync(channelId, "recovery-fenced",
                    "The recovery allocation is unavailable.").ConfigureAwait(false);
                await this.SendRetiredAsync(channelId, null).ConfigureAwait(false);
            }
            return;
        }
        var pending = new PendingChannelOpen(
            channel,
            CancellationTokenSource.CreateLinkedTokenSource(this.shutdown.Token));
        if (!this.pendingChannelOpens.TryAdd(channelId, pending))
        {
            pending.Dispose();
            _ = this.SendChannelOpenErrorAsync(
                channelId,
                "duplicate-channel",
                "A channel with this identifier is already opening.");
            return;
        }

        this.channels[channelId] = channel;
        if (this.peerIdentities is not null && TryReadAuthenticatedPeer(frame, out var peer))
            this.peerIdentities.SetIdentity(channel, peer);

        _ = this.CompleteChannelOpenAsync(channelId, request.Clone(), pending, diagnosticAttempt);
    }

    private async Task CompleteChannelOpenAsync(
        string channelId,
        JsonElement request,
        PendingChannelOpen pending,
        string? diagnosticAttempt)
    {
        try
        {
            var session = await this.registry
                .OnChannelOpenAsync(request, pending.Channel, pending.Token)
                .ConfigureAwait(false);
            if (session is null)
            {
                this.logger.LogWarning(
                    "Reverse worker; attempt {Attempt}; stage worker-listener; outcome no-listener.",
                    diagnosticAttempt ?? "none");
                this.channels.TryRemove(
                    new KeyValuePair<string, DispatchedChannel>(channelId, pending.Channel));
                pending.Channel.CompleteIncoming();
                await this.SendChannelOpenErrorAsync(
                        channelId,
                        "no-listener",
                        "No transport listener accepted the channel open request.")
                    .ConfigureAwait(false);
                return;
            }

            if (pending.Token.IsCancellationRequested
                || !this.channels.TryGetValue(channelId, out var active)
                || !ReferenceEquals(active, pending.Channel))
            {
                await session.DisposeAsync().ConfigureAwait(false);
                return;
            }

            this.sessions[channelId] = session;
            if (pending.Channel.TryAdmitRecovery())
                await this.registrationChannel.Writer.WriteAsync(JsonSerializer.SerializeToElement(new
                {
                    type = "channel-recovery-admitted", channelId,
                }), this.shutdown.Token).ConfigureAwait(false);
            this.logger.LogInformation(
                "Reverse worker; attempt {Attempt}; stage worker-listener; outcome accepted.",
                diagnosticAttempt ?? "none");
            if (pending.Token.IsCancellationRequested
                || !this.channels.TryGetValue(channelId, out active)
                || !ReferenceEquals(active, pending.Channel))
            {
                if (this.sessions.TryRemove(
                        new KeyValuePair<string, IAsyncDisposable>(channelId, session)))
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (pending.Token.IsCancellationRequested)
        {
            this.logger.LogInformation(
                "Reverse worker; attempt {Attempt}; stage worker-listener; outcome cancelled.",
                diagnosticAttempt ?? "none");
            this.channels.TryRemove(
                new KeyValuePair<string, DispatchedChannel>(channelId, pending.Channel));
            pending.Channel.CompleteIncoming();
        }
        catch (Exception exception)
        {
            if (exception.Data["Phantom.Workspaces.Transport.WorkerFailureLogged"] is not true)
                this.logger.LogError(exception,
                    "Reverse worker; attempt {Attempt}; stage worker-listener; outcome failed.",
                    diagnosticAttempt ?? "none");
            this.channels.TryRemove(
                new KeyValuePair<string, DispatchedChannel>(channelId, pending.Channel));
            pending.Channel.CompleteIncoming();
            await this.SendChannelOpenErrorAsync(
                    channelId,
                    "listener-error",
                    "The remote channel listener failed to open the channel.",
                    exception)
                .ConfigureAwait(false);
        }
        finally
        {
            pending.Dispose();
            pending.Complete();
            if (this.pendingChannelOpens.TryGetValue(channelId, out var current)
                && ReferenceEquals(current, pending))
            {
                this.pendingChannelOpens.TryRemove(channelId, out _);
            }
        }
    }

    private Task SendRetiredAsync(string id, Exception? error, JsonElement? response = null)
        => this.registrationChannel.Writer.WriteAsync(JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["type"] = AcknowledgedChannelLifetime.RetiredFrame,
            ["channelId"] = id,
            ["error-code"] = error is null ? null : "channel-retirement-failed",
            ["payload"] = response,
        })).AsTask();

    private async Task RejectAcknowledgedCapacityAsync(string id)
    {
        await this.SendChannelOpenErrorAsync(id, "capacity-exceeded",
            "The channel allocation capacity was exceeded.").ConfigureAwait(false);
        await this.SendRetiredAsync(id, null).ConfigureAwait(false);
    }

    private async Task HandleStreamOpenAsync(JsonElement frame)
    {
        if (!TryGetId(frame, "streamId", out var streamId)
            || !frame.TryGetProperty("request", out var request))
        {
            return;
        }

        var stream = new DispatchedStream(this.registrationChannel.Writer, streamId);
        this.streams[streamId] = stream;
        var session = await this.registry.OnStreamOpenAsync(request.Clone(), stream, this.shutdown.Token).ConfigureAwait(false);
        if (session is null)
        {
            this.streams.TryRemove(streamId, out _);
            await stream.DisposeAsync().ConfigureAwait(false);
            await this.SendChannelOpenErrorAsync(streamId, "no-listener", "No transport listener accepted the stream open request.").ConfigureAwait(false);
            return;
        }

        this.sessions[streamId] = session;
    }

    private async Task CloseStreamAsync(string streamId)
    {
        if (this.streams.TryRemove(streamId, out var stream))
        {
            stream.CompleteIncoming();
        }

        if (this.sessions.TryRemove(streamId, out var session))
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private async Task CloseChannelAsync(string channelId)
    {
        if (this.pendingChannelOpens.TryRemove(channelId, out var pending))
        {
            pending.Cancel();
        }

        if (this.channels.TryRemove(channelId, out var channel))
        {
            channel.CompleteIncoming();
        }

        if (this.sessions.TryGetValue(channelId, out var session))
        {
            await session.DisposeAsync().ConfigureAwait(false);
            this.sessions.TryRemove(new KeyValuePair<string, IAsyncDisposable>(channelId, session));
        }
    }

    private async Task SendChannelOpenErrorAsync(string channelId, string code, string message, Exception? cause = null)
    {
        try
        {
            TransportErrorDetails? details = null;
            if (cause is not null)
            {
                try
                {
                    details = TransportErrorDetails.FromException(cause);
                }
                catch (Exception encodingError)
                {
                    this.logger.LogError(encodingError,
                        "Reverse worker; stage channel-error-encoding; outcome fallback.");
                    details = new TransportErrorDetails
                    {
                        ExceptionType = cause.GetType().FullName ?? "Exception",
                        Message = "The worker exception could not be encoded.",
                    };
                }
            }
            // Preserve the original wire names for older peers.
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["type"] = "channel-open-error",
                ["channelId"] = channelId,
                ["error-code"] = code,
                ["message"] = cause is null ? message : $"{message} {details!.ExceptionType}: {details.Message}",
                ["error-details"] = details,
            }));
            await this.registrationChannel.Writer.WriteAsync(document.RootElement.Clone()).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static bool TryGetId(JsonElement frame, string propertyName, out string value)
    {
        if (frame.TryGetProperty(propertyName, out var property)
            && property.GetString() is { Length: > 0 } id)
        {
            value = id;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryReadAuthenticatedPeer(JsonElement frame, out TransportPeerIdentity identity)
    {
        identity = null!;
        if (!frame.TryGetProperty("authenticatedPeer", out var peer)
            || peer.ValueKind != JsonValueKind.Object
            || !peer.TryGetProperty("authenticationScheme", out var scheme)
            || !peer.TryGetProperty("stablePeerId", out var stable)
            || string.IsNullOrWhiteSpace(scheme.GetString())
            || string.IsNullOrWhiteSpace(stable.GetString()))
            return false;
        identity = new TransportPeerIdentity
        {
            AuthenticationScheme = scheme.GetString()!,
            StablePeerId = stable.GetString()!,
            UserEntityId = peer.TryGetProperty("userEntityId", out var user) ? user.GetString() : null,
            UserComputerProfileEntityId = peer.TryGetProperty("userComputerProfileEntityId", out var profile)
                ? profile.GetString()
                : null,
        };
        return true;
    }

    private sealed class PendingChannelOpen(
        DispatchedChannel channel,
        CancellationTokenSource cancellation) : IDisposable
    {
        private readonly object gate = new();
        private bool disposed;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DispatchedChannel Channel { get; } = channel;
        public Task Completion => this.completion.Task;
        public void Complete() => this.completion.TrySetResult();

        public CancellationToken Token => cancellation.Token;

        public void Cancel()
        {
            lock (this.gate)
            {
                if (!this.disposed)
                {
                    cancellation.Cancel();
                }
            }
        }

        public void Dispose()
        {
            lock (this.gate)
            {
                if (this.disposed)
                {
                    return;
                }

                this.disposed = true;
                cancellation.Dispose();
            }
        }
    }

    private sealed class DispatchedChannel : IMessageChannel, IMessageChannelRecoveryServer
    {
        private readonly Channel<JsonElement> incoming = Channel.CreateUnbounded<JsonElement>();
        private readonly Lazy<Task> retirement;
        private int recoveryState;
        internal ChannelRecoveryControlSends DeliveryReplies { get; } = new();

        public DispatchedChannel(ChannelWriter<JsonElement> outbound, string channelId,
            MessageChannelRecoveryRegistry recoveryRegistry, bool supportsRecoveryControl, bool acknowledged)
        {
            this.RecoveryRegistry = recoveryRegistry;
            this.SupportsRecoveryControl = supportsRecoveryControl;
            this.Writer = new MultiplexingChannelWriter(outbound, channelId);
            this.retirement = new(async () =>
            {
                await this.DeliveryReplies.Close().ConfigureAwait(false);
                this.CompleteIncoming();
                // Acknowledged allocations publish retirement only after their actual owner drains.
                if (!acknowledged)
                    await outbound.WriteAsync(JsonSerializer.SerializeToElement(new
                    {
                        type = "channel-close", channelId,
                    })).ConfigureAwait(false);
            });
        }

        public ChannelWriter<JsonElement> Writer { get; }
        public MessageChannelRecoveryRegistry RecoveryRegistry { get; }
        public bool SupportsRecoveryControl { get; }
        internal bool IsRecoveryAdmitted => Volatile.Read(ref this.recoveryState) == 1;
        internal bool TryAdmitRecovery() => this.SupportsRecoveryControl &&
            Interlocked.CompareExchange(ref this.recoveryState, 1, 0) == 0;

        public ChannelReader<JsonElement> Reader => this.incoming.Reader;

        public void DeliverIncoming(JsonElement payload) => this.incoming.Writer.TryWrite(payload);

        public void CompleteIncoming()
        {
            Volatile.Write(ref this.recoveryState, 2);
            this.incoming.Writer.TryComplete();
        }

        public ValueTask DisposeAsync() => new(this.retirement.Value);
    }
}
