using System.Text.Json;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Phantom.Workspaces.Services.AgentSessions;

public sealed partial class AgentSessionTransportListener : ITransportListener, IChannelRecoveryControlListener
{
    private readonly RemoteAgentSessionHost host;
    private readonly ITransportPeerIdentityProvider peerIdentityProvider;
    private readonly ILogger<AgentSessionTransportListener> logger;
    private readonly object gate = new();
    private readonly HashSet<IAsyncDisposable> active = [];
    private readonly Lazy<Task> retirement;
    private readonly CancellationTokenSource openingLifetime = new();
    private readonly TaskCompletionSource openingsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int openings;
    private readonly SemaphoreSlim canonicalOpeningCapacity = new(8, 8);
    private readonly Dictionary<CanonicalOpeningRoot, int> canonicalOpeningRoots = [];
    private readonly record struct CanonicalOpeningRoot(
        TransportPeerIdentity Peer,
        string AgentSessionId,
        string OwningProfileEntityId,
        long OwnershipGeneration,
        string AttachmentToken,
        RuntimeEpoch RuntimeEpoch,
        Guid AttachmentGenerationId,
        string SnapshotId,
        long DisplayGeneration,
        Guid AllocationId);
    private readonly SemaphoreSlim canonicalQueryCapacity = new(8, 8);
    private int featureOpenings;
    private bool disposed;

    internal AgentSessionTransportListener(
        RemoteAgentSessionHost host,
        ITransportPeerIdentityProvider peerIdentityProvider,
        ILogger<AgentSessionTransportListener>? logger = null)
    {
        this.host = host;
        this.peerIdentityProvider = peerIdentityProvider;
        this.logger = logger ?? NullLogger<AgentSessionTransportListener>.Instance;
        this.retirement = new(this.RetireAsync, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    internal event Action<AgentSessionAttachFailure>? AttachFailed;
    internal int ActiveHandleCount { get { lock (this.gate) return this.active.Count; } }
    internal CancellationToken OpeningCancellationToken => this.openingLifetime.Token;

    public async Task<IAsyncDisposable?> OnChannelOpenAsync(
        JsonElement request, IMessageChannel channel, CancellationToken ct = default)
    {
        if (request.ValueKind != JsonValueKind.Object
            || !request.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String
            || type.GetString() is not ("attach-agent-session" or "take-over-agent-session"
                or "restart-agent-session" or "agent-session-restart-status" or "observe-agent-session-restart"
                or "read-agent-canonical-changes" or "read-agent-canonical-display" or "retire-agent-canonical-control"
                or AgentSessionFeatureDiscovery.Route))
            return null;
        var features = type.GetString() == AgentSessionFeatureDiscovery.Route;
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (features && this.featureOpenings >= 8)
                throw new RemoteAgentProtocolException("Feature discovery opening capacity is full.");
            this.openings++;
            if (features) this.featureOpenings++;
        }
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, this.openingLifetime.Token);
            var admitted = false;
            CanonicalOpeningRoot root = default;
            async Task<bool> AdmitCanonicalAsync(TransportPeerIdentity peer, CanonicalReplayControlRequest replay)
            {
                root = new(peer, replay.Session.AgentSessionId,
                    replay.Session.ExpectedOwningProfileEntityId, replay.Session.ExpectedOwnershipGeneration,
                    replay.Session.AttachmentToken, replay.Identity.RuntimeEpoch,
                    replay.Identity.AttachmentGenerationId, replay.Identity.SnapshotId,
                    replay.Identity.DisplayGeneration, replay.Identity.AllocationId);
                lock (this.gate)
                    if (this.canonicalOpeningRoots.TryGetValue(root, out var active) && active >= 8)
                        return false;
                // Independent signed slot banks share this opening budget without losing their allocations.
                await this.canonicalOpeningCapacity.WaitAsync(cancellation.Token).ConfigureAwait(false);
                admitted = true;
                lock (this.gate)
                    this.canonicalOpeningRoots[root] =
                        this.canonicalOpeningRoots.GetValueOrDefault(root) + 1;
                return true;
            }
            try
            {
                return await this.OpenChannelCoreAsync(
                    request, channel, cancellation.Token, AdmitCanonicalAsync).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (ct.IsCancellationRequested &&
                error.CancellationToken == cancellation.Token)
            {
                throw new OperationCanceledException("The channel opening was cancelled.", error, ct);
            }
            finally
            {
                if (admitted)
                {
                    lock (this.gate)
                    {
                        var remaining = this.canonicalOpeningRoots[root] - 1;
                        if (remaining == 0) this.canonicalOpeningRoots.Remove(root);
                        else this.canonicalOpeningRoots[root] = remaining;
                    }
                    this.canonicalOpeningCapacity.Release();
                }
            }
        }
        finally
        {
            lock (this.gate)
            {
                if (features) this.featureOpenings--;
                if (--this.openings == 0 && this.disposed) this.openingsDrained.TrySetResult();
            }
        }
    }

    private async Task<IAsyncDisposable?> OpenChannelCoreAsync(
        JsonElement request, IMessageChannel channel, CancellationToken ct,
        Func<TransportPeerIdentity, CanonicalReplayControlRequest, Task<bool>> admitCanonical)
    {
        var type = request.GetProperty("type");
        var stage = "validate-request";
        var attempt = SessionAttachDiagnosticScope.ReadValidated(request);
        string? agentSessionId = null;
        string? ownerProfileEntityId = null;
        var openingCapacityRejected = false;
        try
        {
            var peer = this.peerIdentityProvider.GetRequiredIdentity(channel);
            if (type.GetString() == AgentSessionFeatureDiscovery.Route)
            {
                if (System.Text.Encoding.UTF8.GetByteCount(request.GetRawText()) > AgentSessionFeatureDiscovery.RequestByteLimit)
                    throw new RemoteAgentProtocolException("Feature discovery request exceeds its bounded schema.");
                var discovery = request.Deserialize<AgentSessionFeatureRequest>(AgentSessionProtocolCodec.Options)
                    ?? throw new RemoteAgentProtocolException("Feature discovery request is missing.");
                _ = AgentSessionProtocolCodec.SerializeOpen(discovery.Session);
                if (discovery.CorrelationId == Guid.Empty || discovery.Session is null ||
                    discovery.Session.OpenIntent != AgentSessionOpenIntent.Status ||
                    discovery.Session.AttachmentGenerationId != Guid.Empty || discovery.Session.CanonicalDisplayResume is not null ||
                    discovery.Session.Capabilities.Intersect(AgentSessionFeatureDiscovery.ExtendedCapabilities, StringComparer.Ordinal).Any())
                    throw new RemoteAgentProtocolException("Feature discovery is not a read-only legacy-shaped request.");
                var status = await this.host.GetStatusAsync(peer, discovery.Session, ct).ConfigureAwait(false);
                // Linked cancellation can lag retirement while an admitted authorizer drains.
                this.openingLifetime.Token.ThrowIfCancellationRequested();
                ct.ThrowIfCancellationRequested();
                var denied = status == AgentSessionRemoteStatus.Unavailable;
                var result = new AgentSessionFeatureResult(discovery.CorrelationId, AgentSessionProtocol.Version,
                    discovery.Session.AgentSessionId, discovery.Session.ExpectedOwningProfileEntityId,
                    discovery.Session.ExpectedOwnershipGeneration, AgentSessionFeatureDiscovery.OpenSchemaVersion,
                    !denied && channel is IMessageChannelRecoveryServer { SupportsRecoveryControl: true }
                        ? AgentSessionFeatureDiscovery.ExtendedCapabilities.ToArray() : [],
                    denied ? new()
                    {
                        Code = "feature-discovery-denied", Operation = AgentSessionFeatureDiscovery.Route,
                        IsRetryable = false, Message = "Session feature discovery could not be authorized.",
                        CorrelationId = discovery.CorrelationId,
                    } : null);
                await channel.Writer.WriteAsync(JsonSerializer.SerializeToElement(result, AgentSessionProtocolCodec.Options), ct)
                    .ConfigureAwait(false);
                return FeatureResponseOwner.Instance;
            }
            if (type.GetString() == "retire-agent-canonical-control")
            {
                var retirement = request.GetProperty("request").Deserialize<CanonicalReplayRetirementRequest>(
                    AgentSessionProtocolCodec.Options)
                    ?? throw new RemoteAgentProtocolException("Canonical retirement request is missing.");
                if (request.TryGetProperty(MessageChannelRecoveryTicket.RequestProperty, out var queryTicket))
                {
                    var ticket = queryTicket.Deserialize<MessageChannelRecoveryTicket>()
                        ?? throw new RemoteAgentProtocolException("Query allocation ticket is missing.");
                    var carrier = request.GetProperty("carrier").Deserialize<CanonicalReplayRetirementRequest>(
                        AgentSessionProtocolCodec.Options)
                        ?? throw new RemoteAgentProtocolException("Query carrier authority is missing.");
                    await this.host.ValidateQueryCarrierAsync(peer, carrier, ticket,
                        (channel as IMessageChannelRecoveryServer)?.RecoveryRegistry
                            ?? throw new AgentSessionUnavailableException(), ct).ConfigureAwait(false);
                }
                await this.canonicalQueryCapacity.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    lock (this.gate)
                    {
                        ct.ThrowIfCancellationRequested();
                        var query = new CanonicalRetirementQueryHandle(this.host, peer, retirement, channel, owner =>
                        {
                            // A completed response is not retirement of its actual query owner.
                            this.RemoveActive(owner);
                            this.canonicalQueryCapacity.Release();
                        }, deferResponse: request.TryGetProperty("transport-retirement-response", out var responseMode) &&
                            responseMode.ValueKind == JsonValueKind.True);
                        this.active.Add(query);
                        return query;
                    }
                }
                catch { this.canonicalQueryCapacity.Release(); throw; }
            }
            if (type.GetString() is "read-agent-canonical-changes" or "read-agent-canonical-display")
            {
                stage = "canonical-control";
                var replay = request.GetProperty("request").Deserialize<CanonicalReplayControlRequest>(
                    AgentSessionProtocolCodec.Options)
                    ?? throw new RemoteAgentProtocolException("Canonical control request is missing.");
                if ((type.GetString() == "read-agent-canonical-changes") !=
                    (replay.Operation == DisplayHistoryOperation.Changes))
                    throw new RemoteAgentProtocolException("Canonical read discriminator does not match its operation.");
                if (!await admitCanonical(peer, replay).ConfigureAwait(false))
                {
                    openingCapacityRejected = true;
                    throw new RemoteAgentProtocolException("Canonical control root opening capacity is full.");
                }
                var ticket = request.TryGetProperty(MessageChannelRecoveryTicket.RequestProperty, out var rawTicket)
                    ? rawTicket.Deserialize<MessageChannelRecoveryTicket>() : null;
                var admission = await this.host.OpenCanonicalReplayControlAsync(peer, replay, ct, ticket).ConfigureAwait(false);
                var control = new CanonicalReplayControlHandle(admission, replay, channel, this.logger, this.RemoveActive);
                lock (this.gate) this.active.Add(control);
                return control;
            }
            if (type.GetString() == "observe-agent-session-restart")
            {
                var expected = request.GetProperty("expected-runtime").Deserialize<AgentSessionRuntimeIdentity>(
                    AgentSessionProtocolCodec.Options) ?? throw new RemoteAgentProtocolException("Restart identity was null.");
                var observation = new RestartObservation(this.host, peer, expected, channel, this.RemoveActive);
                lock (this.gate) this.active.Add(observation);
                return observation;
            }
            if (type.GetString() is "restart-agent-session" or "agent-session-restart-status")
            {
                var restart = JsonSerializer.Deserialize<AgentSessionOwnerRestartRequest>(
                    request.GetProperty("request"), AgentSessionProtocolCodec.Options)
                    ?? throw new RemoteAgentProtocolException("Restart request was null.");
                var result = type.GetString() == "agent-session-restart-status"
                    ? await this.host.GetRestartStatusAsync(peer, restart, ct).ConfigureAwait(false)
                    : await this.host.RestartAsync(peer, restart, ct).ConfigureAwait(false);
                await channel.Writer.WriteAsync(
                    JsonSerializer.SerializeToElement(result, AgentSessionProtocolCodec.Options), ct).ConfigureAwait(false);
                return null;
            }
            if (type.GetString() == "take-over-agent-session")
            {
                stage = "deserialize-takeover";
                var takeover = AgentSessionProtocolCodec.DeserializeTakeover(request);
                stage = "takeover";
                await this.host.TakeOverAsync(peer, takeover, ct).ConfigureAwait(false);
                var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                    new RuntimeEpoch { Value = Guid.NewGuid() },
                    1,
                    takeover.CorrelationId,
                    new CommandCompletedEvent
                    {
                        CommandId = takeover.CorrelationId,
                        Result = JsonSerializer.SerializeToElement(new { takenOver = true }),
                    });
                await channel.Writer.WriteAsync(
                    AgentSessionProtocolCodec.SerializeFrame(frame), ct).ConfigureAwait(false);
                return null;
            }

            stage = "deserialize-open";
            var open = AgentSessionProtocolCodec.DeserializeOpen(request);
            attempt ??= open.DiagnosticAttempt;
            agentSessionId = open.AgentSessionId;
            ownerProfileEntityId = open.ExpectedOwningProfileEntityId;
            if (open.OpenIntent == AgentSessionOpenIntent.Status)
            {
                stage = "status";
                var status = await this.host.GetStatusAsync(peer, open, ct).ConfigureAwait(false);
                var epoch = open.ReplayCursor?.Epoch ?? new RuntimeEpoch { Value = Guid.NewGuid() };
                var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                    epoch, 1, Guid.NewGuid(), new SessionStatusEvent { Status = status });
                await channel.Writer.WriteAsync(AgentSessionProtocolCodec.SerializeFrame(frame), ct).ConfigureAwait(false);
                return null;
            }
            stage = "host-open";
            var attachment = await this.host.OpenAsync(new OpenAgentSessionHostRequest
            {
                Peer = peer,
                OpenRequest = open,
                Channel = channel,
            }, ct).ConfigureAwait(false);
            var handle = new TransportAttachmentHandle(attachment, this.RemoveActive);
            lock (this.gate) this.active.Add(handle);
            return handle;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException error) when (this.openingLifetime.IsCancellationRequested &&
            error.CancellationToken == this.openingLifetime.Token) { throw; }
        catch (Exception error) when (!openingCapacityRejected)
        {
            var category = Categorize(error);
            var diagnosticId = Guid.NewGuid();
            this.logger.LogError(error,
                "Remote agent-session attach failed at {Stage} with category {ErrorCategory} and type {ErrorType}. "
                + "attempt {Attempt}; agent-session-id {AgentSessionId}; owner-profile-entity-id {OwnerProfileEntityId}; diagnostic-id {DiagnosticId}.",
                stage,
                category,
                error.GetType().Name,
                attempt ?? "none",
                agentSessionId ?? "unknown",
                ownerProfileEntityId ?? "unknown",
                diagnosticId);
            this.AttachFailed?.Invoke(
                new AgentSessionAttachFailure(stage, category, error));
            await WriteSanitizedErrorAsync(channel, error, diagnosticId, ct).ConfigureAwait(false);
            await channel.DisposeAsync().ConfigureAwait(false);
            return null;
        }

    }

    private sealed class FeatureResponseOwner : IAsyncDisposable
    {
        internal static FeatureResponseOwner Instance { get; } = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public Task<IAsyncDisposable?> OnStreamOpenAsync(
        JsonElement request, Stream stream, CancellationToken ct = default)
        => Task.FromResult<IAsyncDisposable?>(null);

    public ValueTask DisposeAsync() => new(this.retirement.Value);

    private async Task RetireAsync()
    {
        IAsyncDisposable[] leases;
        lock (this.gate)
        {
            this.disposed = true;
            if (this.openings == 0) this.openingsDrained.TrySetResult();
        }
        List<Exception> failures = [];
        try { await this.openingLifetime.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        await this.openingsDrained.Task.ConfigureAwait(false);
        lock (this.gate) leases = this.active.ToArray();
        // Start every cancellation before waiting for any gated read's actual drain.
        var retiring = leases.Select(RetireOwnerAsync).ToArray();
        foreach (var task in retiring)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
        }
        try { await this.host.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        lock (this.gate)
            foreach (var lease in leases) this.active.Remove(lease);
        this.openingLifetime.Dispose();
        this.canonicalOpeningCapacity.Dispose();
        this.canonicalQueryCapacity.Dispose();
        if (failures.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures[0]);
        if (failures.Count > 1)
            throw new AggregateException("Agent session listener retirement failed.", failures);

        static async Task RetireOwnerAsync(IAsyncDisposable lease)
        {
            if (lease is TransportAttachmentHandle attachment)
                await attachment.ShutdownAsync().ConfigureAwait(false);
            else
                await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async ValueTask WriteSanitizedErrorAsync(
        IMessageChannel channel, Exception error, Guid correlationId, CancellationToken ct)
    {
        var (code, operation, message) = error switch
        {
            AgentToolReferenceAttachmentLostException =>
                ("tool-reference-attachment-lost", "read-agent-canonical-display",
                    "The private reference requires its next authenticated attachment grant."),
            AgentSessionUnavailableException =>
                ("not-found", "attach", "The agent session is unavailable."),
            AgentSessionTakeoverBlockedException =>
                ("takeover-blocked", "takeover", "The agent session takeover could not be completed."),
            _ => ("invalid-request", "attach", "The attach request could not be processed."),
        };
        var completion = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["code"] = code,
            ["operation"] = operation,
            ["retryable"] = false,
            ["message"] = message,
            ["correlation-id"] = correlationId,
        });
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            new RuntimeEpoch { Value = Guid.NewGuid() }, 1, correlationId, new SessionTerminalEvent
            {
                Reason = code,
                CompletionState = completion,
            });
        await channel.Writer.WriteAsync(AgentSessionProtocolCodec.SerializeFrame(frame), ct).ConfigureAwait(false);
    }

    private static string Categorize(Exception error) => error switch
    {
        AgentSessionUnavailableException => "unavailable",
        AgentSessionTakeoverBlockedException => "takeover-blocked",
        RemoteAgentProtocolException => "invalid-protocol",
        InvalidOperationException => "invalid-operation",
        ArgumentException => "invalid-request",
        _ => "internal-error",
    };

    private void RemoveActive(IAsyncDisposable handle)
    {
        lock (this.gate) this.active.Remove(handle);
    }

    private sealed class RestartObservation : IAsyncDisposable
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly Action<IAsyncDisposable> remove;
        private readonly Task pump;
        private int disposed;

        internal RestartObservation(RemoteAgentSessionHost host, TransportPeerIdentity peer,
            AgentSessionRuntimeIdentity expected, IMessageChannel channel, Action<IAsyncDisposable> remove)
        {
            this.remove = remove;
            this.pump = this.RunAsync(host, peer, expected, channel);
            _ = this.pump.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private async Task RunAsync(RemoteAgentSessionHost host, TransportPeerIdentity peer,
            AgentSessionRuntimeIdentity expected, IMessageChannel channel)
        {
            var writing = WriteAsync();
            var closed = channel.Reader.ReadAsync(this.lifetime.Token).AsTask();
            try
            {
                await Task.WhenAny(writing, closed).ConfigureAwait(false);
                await this.lifetime.CancelAsync().ConfigureAwait(false);
                await writing.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested) { }
            finally
            {
                await ((Task)closed).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await channel.DisposeAsync().ConfigureAwait(false);
            }

            async Task WriteAsync()
            {
                await foreach (var result in host.ObserveRestartAsync(peer, expected, this.lifetime.Token).ConfigureAwait(false))
                {
                    await channel.Writer.WriteAsync(
                        JsonSerializer.SerializeToElement(result, AgentSessionProtocolCodec.Options), this.lifetime.Token).ConfigureAwait(false);
                    if (result is null || result.State is AgentSessionOwnerRestartState.Succeeded or AgentSessionOwnerRestartState.Blocked)
                        return;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) != 0) return;
            this.remove(this);
            await this.lifetime.CancelAsync().ConfigureAwait(false);
            try { await this.pump.ConfigureAwait(false); }
            finally { this.lifetime.Dispose(); }
        }
    }

    private sealed class TransportAttachmentHandle(
        RemoteAgentAttachmentLease attachment,
        Action<IAsyncDisposable> onDispose) : IAsyncDisposable
    {
        private int disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) != 0) return;
            onDispose(this);
            await attachment.MarkTransportLostAsync().ConfigureAwait(false);
        }

        internal async ValueTask ShutdownAsync()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) != 0) return;
            await attachment.DisposeAsync().ConfigureAwait(false);
        }
    }

}

internal sealed record AgentSessionAttachFailure(
    string Stage,
    string Category,
    Exception Error);
