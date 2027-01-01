using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Llm.Remote;

internal sealed record RemoteSessionFrameContext(
    AgentSessionOpenRequest Request, IMessageChannel Channel, Task OpenReceipt,
    JsonElement Raw, ReplayCursor? PrecedingCursor, RuntimeEpoch? PrecedingEpoch,
    AgentSessionServerFrame? Frame);

internal sealed record RemoteSessionApplicationReceipt(object DispatchIdentity, Task Receipt,
    string? FrameType = null, long FrameSequence = 0);

internal sealed record RemoteSessionFaultRecord(
    string Boundary, Exception Error, object Owner,
    CancellationToken Cancellation, bool CancellationRequested,
    RemoteSessionFrameContext? Frame = null,
    Task? Receipt = null, Task? PublicationReceipt = null,
    AgentSessionOpenRequest? Request = null, IMessageChannel? Channel = null,
    RuntimeEpoch? Epoch = null, string? SessionId = null,
    long? OwnershipGeneration = null, string? AttachmentToken = null,
    long? AttachmentGeneration = null, JsonElement? Raw = null,
    TaskStatus? ReceiptStatus = null, object? DispatchIdentity = null);

public sealed partial class RemoteAgentSessionClient : IAsyncDisposable
{
    private readonly ITransport transport;
    private readonly TimeProvider timeProvider;
    private readonly Lazy<Task> retirement;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, PendingCommand> pending = new();
    private readonly ConcurrentDictionary<Guid, AbandonedCommand> abandonedCommands = new();
    private IMessageChannel? channel;
    private CancellationTokenSource? pumpCancellation;
    private Task? pump;
    private AgentSessionOpenRequest? openRequest;
    private RuntimeEpoch? runtimeEpoch;
    private DateTimeOffset? reconnectDeadline;
    private bool connectAttempted;
    private bool reconnecting;
    private bool detached;
    private bool terminal;
    private Task terminalMainAdmission = Task.CompletedTask;
    private bool disposed;
    private Task? reconnectAttempt;
    private RuntimeEpoch? replacementEpoch;
    internal ConcurrentQueue<RemoteSessionFaultRecord>? FaultObservations { get; set; }
    internal ConcurrentQueue<RemoteSessionApplicationReceipt>? ApplicationReceiptObservations { get; set; }
    internal RemoteSessionFrameContext? ActiveObservedFrame { get; private set; }
    internal Func<Task>? BeforeOpenCompletionAsync { get; set; }
    private string observedStage = "read";
    private long mainDeliveryControlFrames;
    private long mainDeliveryControlBytes;
    internal (long Frames, long Bytes) MainDeliveryControlWork
        => (Interlocked.Read(ref this.mainDeliveryControlFrames), Interlocked.Read(ref this.mainDeliveryControlBytes));

    public RemoteAgentSessionClient(ITransport transport)
        : this(transport, TimeProvider.System)
    {
    }

    internal RemoteAgentSessionClient(ITransport transport, TimeProvider timeProvider)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        this.retirement = new(this.RetireAsync);
    }

    public event EventHandler<AgentSessionServerFrame>? FrameReceived;
    internal Action<AgentSessionMainDeliveryStamp>? MainDeliveryAcknowledged { get; set; }
    internal Func<AgentSessionServerFrame, ValueTask>? ApplyProjectionAsync { get; set; }
    internal event EventHandler? UnexpectedlyDisconnected;
    internal TimeProvider TimeProvider => this.timeProvider;
    internal string? AttachmentToken => this.openRequest?.AttachmentToken;
    private long displayGeneration;
    internal RuntimeEpoch DisplayRuntimeEpoch => this.RequireEpoch();
    internal bool OwnsDisplayRoot(RuntimeEpoch epoch) => !this.terminal && this.runtimeEpoch == epoch;
    internal void ObserveDisplayGeneration(long generation)
    {
        long current;
        do { current = Interlocked.Read(ref this.displayGeneration); }
        while (generation > current &&
            Interlocked.CompareExchange(ref this.displayGeneration, generation, current) != current);
    }
    internal (long Generation, Guid Allocation, RuntimeEpoch Epoch) AllocateDisplayRoot()
        => (Interlocked.Increment(ref this.displayGeneration), Guid.NewGuid(), this.RequireEpoch());
    internal Task<bool> AcquireDisplayRootAsync(long generation, Guid allocation, RuntimeEpoch epoch,
        CancellationToken cancellationToken)
        => this.SendResultAsync<bool>(new AcquireHistoryProjectionCommand
        {
            CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RuntimeEpoch = epoch,
            BoundedHistory = true, DisplayGeneration = generation, AllocationId = allocation,
        }, cancellationToken);
    internal Task<bool> ReleaseDisplayRootAsync(long generation, Guid allocation, RuntimeEpoch epoch)
        => this.SendResultAsync<bool>(new ReleaseDisplayRootCommand
        {
            CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RuntimeEpoch = epoch,
            DisplayGeneration = generation, AllocationId = allocation,
        }, CancellationToken.None);
    public ReplayCursor? LastAppliedCursor { get; private set; }
    internal Func<AgentCanonicalDisplayResume?>? CaptureCanonicalDisplayResume { get; set; }
    private readonly Dictionary<string, long> runningRevisions = new(StringComparer.Ordinal);
    private volatile bool snapshotRequired;
    private bool canRestartIndependently;
    internal string? RestartDisabledReason { get; private set; }
    internal RunningAgentChatLease.AgentSessionRestartCommandState RestartCommandState { get; } = new();
    internal bool HasRestartHandoff => this.replacementEpoch is not null;
    internal bool HasDurableRestartAuthority => this.canRestartIndependently;
    internal AgentSessionRuntimeIdentity? RestartIdentity => this.canRestartIndependently && this.channel is not null
        && this.RestartCommandState.Result?.State is not (AgentSessionOwnerRestartState.Stopped
            or AgentSessionOwnerRestartState.Blocked or AgentSessionOwnerRestartState.Committed)
        && this.openRequest is { } open
        && this.runtimeEpoch is { } epoch
        ? new AgentSessionRuntimeIdentity
        {
            AgentSessionId = open.AgentSessionId,
            OwningProfileEntityId = open.ExpectedOwningProfileEntityId,
            OwnershipGeneration = open.ExpectedOwnershipGeneration,
            RuntimeEpoch = epoch,
        }
        : null;

    internal async Task<AgentSessionOwnerRestartResult> RestartAsync(
        AgentSessionOwnerRestartRequest request,
        CancellationToken cancellationToken)
    {
        await using var restartChannel = await this.transport.ConnectToMessageChannelAsync(
            JsonSerializer.SerializeToElement(new
            {
                type = "restart-agent-session",
                request,
            }, AgentSessionProtocolCodec.Options),
            cancellationToken).ConfigureAwait(false);
        var response = await restartChannel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize<AgentSessionOwnerRestartResult>(
            response, AgentSessionProtocolCodec.Options)
            ?? throw new RemoteAgentProtocolException("Restart returned no result.");
        if (result.CommandId != request.CommandId)
            throw new RemoteAgentProtocolException("Restart returned a mismatched command id.");
        return result;
    }

    internal Task AcknowledgeRestartProjectionAsync(CancellationToken cancellationToken)
        => this.SendNoResultAsync(new RestartViewerReadyCommand
        {
            CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = this.RequireEpoch(),
        }, cancellationToken);

    internal async Task<AgentSessionOwnerRestartResult?> GetRestartStatusAsync(
        AgentSessionOwnerRestartRequest request,
        CancellationToken cancellationToken)
    {
        await using var statusChannel = await this.transport.ConnectToMessageChannelAsync(
            JsonSerializer.SerializeToElement(new
            {
                type = "agent-session-restart-status",
                request,
            }, AgentSessionProtocolCodec.Options), cancellationToken).ConfigureAwait(false);
        var response = await statusChannel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize<AgentSessionOwnerRestartResult>(
            response, AgentSessionProtocolCodec.Options);
        if (result is not null && result.CommandId != request.CommandId)
            throw new RemoteAgentProtocolException("Restart status returned a mismatched command id.");
        return result;
    }

    internal async Task<AgentSessionOwnerRestartState?> ObserveRestartAsync(
        Func<AgentSessionOwnerRestartResult, Task> applyState, CancellationToken cancellationToken)
    {
        var open = this.openRequest ?? throw new InvalidOperationException("The session has not been opened.");
        var expected = new AgentSessionRuntimeIdentity
        {
            AgentSessionId = open.AgentSessionId,
            OwningProfileEntityId = open.ExpectedOwningProfileEntityId,
            OwnershipGeneration = open.ExpectedOwnershipGeneration,
            RuntimeEpoch = this.RequireEpoch(),
        };
        await using var observation = await this.transport.ConnectToMessageChannelAsync(
            JsonSerializer.SerializeToElement(new { type = "observe-agent-session-restart", expectedRuntime = expected },
                AgentSessionProtocolCodec.Options), cancellationToken).ConfigureAwait(false);
        await foreach (var raw in observation.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty("protocol-version", out _))
            {
                var frame = AgentSessionProtocolCodec.DeserializeFrame(raw);
                if (AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is SessionTerminalEvent terminal)
                    throw CreateTerminalException(terminal, frame.CorrelationId);
                throw new RemoteAgentProtocolException("Restart observation returned an unexpected frame.");
            }
            AgentSessionOwnerRestartResult? result;
            try
            {
                result = raw.Deserialize<AgentSessionOwnerRestartResult>(AgentSessionProtocolCodec.Options);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                throw new RemoteAgentProtocolException("Restart observation returned a malformed result.");
            }
            if (result is null)
                return null;
            if (result.CommandId == Guid.Empty || result.ReplacementRuntime is not { } replacement
                || replacement.AgentSessionId != expected.AgentSessionId
                || replacement.OwningProfileEntityId != expected.OwningProfileEntityId
                || replacement.OwnershipGeneration != expected.OwnershipGeneration
                || replacement.RuntimeEpoch.Value == Guid.Empty || replacement.RuntimeEpoch == expected.RuntimeEpoch
                || result.State is not (AgentSessionOwnerRestartState.Committed or AgentSessionOwnerRestartState.Stopped
                    or AgentSessionOwnerRestartState.Blocked or AgentSessionOwnerRestartState.Succeeded))
                throw new RemoteAgentProtocolException("Restart observation returned a mismatched runtime.");
            this.RestartCommandState.Pending = new AgentSessionOwnerRestartRequest
            {
                CommandId = result.CommandId, ExpectedRuntime = expected,
            };
            this.RestartCommandState.Result = result;
            await applyState(result).ConfigureAwait(false);
            if (result.State == AgentSessionOwnerRestartState.Blocked)
                return result.State;
            if (result.State == AgentSessionOwnerRestartState.Succeeded)
            {
                this.RestartCommandState.Pending = null;
                this.replacementEpoch = this.runtimeEpoch == replacement.RuntimeEpoch ? null : replacement.RuntimeEpoch;
                this.reconnectDeadline = this.timeProvider.GetUtcNow().AddSeconds(5);
                return result.State;
            }
        }
        throw new RemoteAgentProtocolException("Restart observation closed before a terminal result.");
    }

    public static async Task<AgentSessionRemoteStatus> GetStatusAsync(
        AgentSessionStatusRequest request, CancellationToken ct = default,
        TimeSpan? stageDeadline = null, TimeProvider? timeProvider = null,
        Action<string>? reportStage = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Transport);
        ArgumentNullException.ThrowIfNull(request.OpenRequest);
        if (request.OpenRequest.OpenIntent != AgentSessionOpenIntent.Status)
            throw new ArgumentException("Status requests require the Status open intent.", nameof(request));

        IMessageChannel? channel = null;
        var stage = "status-channel-open";
        try
        {
            using (var stageTimer = new CancellationTokenSource(
                stageDeadline ?? TimeSpan.FromSeconds(15), timeProvider ?? TimeProvider.System))
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, stageTimer.Token))
            {
                reportStage?.Invoke(stage);
                var opening = request.Transport.ConnectToMessageChannelAsync(
                    AgentSessionProtocolCodec.SerializeOpen(request.OpenRequest), deadline.Token);
                try
                {
                    channel = await opening.WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    _ = DisposeLateStatusChannelAsync(opening);
                    throw;
                }
            }
            stage = "status-first-frame";
            JsonElement raw;
            using (var stageTimer = new CancellationTokenSource(
                stageDeadline ?? TimeSpan.FromSeconds(15), timeProvider ?? TimeProvider.System))
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, stageTimer.Token))
            {
                reportStage?.Invoke(stage);
                raw = await channel.Reader.ReadAsync(deadline.Token).ConfigureAwait(false);
            }
            var frame = AgentSessionProtocolCodec.DeserializeFrame(raw);
            var response = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame);
            if (response is SessionStatusEvent status)
                return status.Status;
            if (response is OperationErrorEvent { Error.Code: "unauthorized" or "not-found" })
                return AgentSessionRemoteStatus.Unavailable;
            throw new RemoteAgentStatusException(stage, "status-unexpected-frame");
        }

        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new RemoteAgentStatusTimeoutException(stage);
        }
        catch (Exception error) when (error is TransportException or HttpRequestException
            or IOException or ChannelClosedException or TimeoutException)
        {
            throw new RemoteAgentStatusException(stage, "status-transport-failure");
        }
        catch (JsonException)
        {
            throw new RemoteAgentStatusException(stage, "status-protocol-failure");
        }
        catch (RemoteAgentProtocolException)
        {
            throw new RemoteAgentStatusException(stage, "status-protocol-failure");
        }
        finally
        {
            if (channel is not null)
                await channel.DisposeAsync().ConfigureAwait(false);
        }

    }

    private static async Task DisposeLateStatusChannelAsync(Task<IMessageChannel> opening)
    {
        try
        {
            await (await opening.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            System.Diagnostics.Trace.TraceWarning("Remote session status late channel cleanup failed.");
        }
    }

    public static async Task TakeOverAsync(
        ITransport transport,
        AgentSessionOpenRequest statusRequest,
        string newOwningProfileEntityId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(statusRequest);
        if (statusRequest.OpenIntent != AgentSessionOpenIntent.Status)
            throw new ArgumentException("Takeover requires the status request used for owner authorization.", nameof(statusRequest));
        if (string.IsNullOrWhiteSpace(newOwningProfileEntityId))
            throw new ArgumentException("The new owning profile is required.", nameof(newOwningProfileEntityId));

        var correlationId = Guid.NewGuid();
        await using var channel = await transport.ConnectToMessageChannelAsync(
            AgentSessionProtocolCodec.SerializeTakeover(new AgentSessionTakeoverRequest
            {
                AgentSessionId = statusRequest.AgentSessionId,
                ExpectedOwningProfileEntityId = statusRequest.ExpectedOwningProfileEntityId,
                ExpectedOwnershipGeneration = statusRequest.ExpectedOwnershipGeneration,
                NewOwningProfileEntityId = newOwningProfileEntityId,
                CorrelationId = correlationId,
            }), ct).ConfigureAwait(false);
        var frame = AgentSessionProtocolCodec.DeserializeFrame(await channel.Reader.ReadAsync(ct).ConfigureAwait(false));
        var result = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame);
        if (result is CommandCompletedEvent && frame.CorrelationId == correlationId)
            return;
        if (result is OperationErrorEvent error)
            throw RemoteAgentSessionException.FromWire(error.Error);
        throw new RemoteAgentProtocolException("The takeover endpoint returned an unexpected response.");
    }

    public async Task ConnectAsync(AgentSessionOpenRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await this.lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            this.ThrowIfDisposed();
            if (this.connectAttempted) throw new InvalidOperationException("ConnectAsync may only be called once.");
            this.connectAttempted = true;
            AgentSessionProtocolCodec.SerializeOpen(request);
            this.openRequest = request;
            try
            {
                await this.OpenChannelAsync(request, ct).ConfigureAwait(false);
            }
            catch
            {
                this.connectAttempted = false;
                this.openRequest = null;
                throw;
            }
        }
        finally
        {
            this.lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Reopens the protocol channel and completes after the first replacement frame has been
    /// accepted and synchronously dispatched to frame consumers. Consumers that project frames
    /// asynchronously must await their own projection barrier before exposing usable state.
    /// </summary>
    public async Task ReconnectAsync(CancellationToken ct = default)
    {
        Task attempt;
        await this.lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            this.ThrowIfDisposed();
            if (this.reconnectAttempt is { IsCompleted: false } currentAttempt)
            {
                attempt = currentAttempt;
            }
            else
            {
                if (!this.connectAttempted || this.openRequest is null || this.channel is not null
                    || this.detached || this.terminal || this.reconnectDeadline is null
                    || this.timeProvider.GetUtcNow() >= this.reconnectDeadline)
                    throw new InvalidOperationException("The session is not eligible for reconnect.");

                var request = this.openRequest with
                {
                    OpenIntent = AgentSessionOpenIntent.Attach,
                    ReplayCursor = !this.snapshotRequired && this.replacementEpoch is null ? this.LastAppliedCursor : null,
                    CanonicalDisplayResume = this.CaptureCanonicalDisplayResume?.Invoke(),
                };
                if (this.snapshotRequired)
                {
                    this.LastAppliedCursor = null;
                    this.runningRevisions.Clear();
                    this.snapshotRequired = false;
                }
                this.reconnecting = true;
                attempt = this.OpenChannelAsync(request, ct);
                this.reconnectAttempt = attempt;
            }
        }
        finally
        {
            this.lifecycleGate.Release();
        }

        await attempt.WaitAsync(ct).ConfigureAwait(false);
    }

    public Task<AgentInputQueueCommandResult> CreateQueueAsync(
        CreateAgentInputQueueRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.SendResultAsync<AgentInputQueueCommandResult>(new CreateQueueCommand
        {
            ExpectedRevision = request.ExpectedRevision,
            Configuration = request.Configuration,
            CommandId = request.CommandId,
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = this.RequireEpoch(),
        }, ct);
    }

    public Task<AgentInputQueueCommandResult> DeleteQueueAsync(
        DeleteAgentInputQueueRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.SendResultAsync<AgentInputQueueCommandResult>(new DeleteQueueCommand
        {
            ExpectedRevision = request.ExpectedRevision,
            QueueId = RequireText(request.QueueId, nameof(request.QueueId)),
            CommandId = request.CommandId,
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = this.RequireEpoch(),
        }, ct);
    }

    public Task<AgentInputQueueCommandResult> EnqueueAsync(
        EnqueueAgentInputRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Messages);
        return this.SendResultAsync<AgentInputQueueCommandResult>(new EnqueueInputCommand
        {
            ExpectedRevision = request.ExpectedRevision,
            TargetQueueId = RequireText(request.TargetQueueId, nameof(request.TargetQueueId)),
            Messages = JsonSerializer.SerializeToElement(request.Messages, AIJsonUtilities.DefaultOptions),
            CommandId = request.CommandId,
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = this.RequireEpoch(),
        }, ct);
    }

    public Task<AgentInputQueueCommandResult> EditAsync(
        EditAgentInputQueueItemRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Messages);
        return this.SendResultAsync<AgentInputQueueCommandResult>(new EditQueueItemCommand
        {
            ExpectedRevision = request.ExpectedRevision,
            QueueId = RequireText(request.QueueId, nameof(request.QueueId)),
            ItemId = RequireText(request.ItemId, nameof(request.ItemId)),
            Messages = JsonSerializer.SerializeToElement(request.Messages, AIJsonUtilities.DefaultOptions),
            CommandId = request.CommandId,
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = this.RequireEpoch(),
        }, ct);
    }

    public Task<AgentInputQueueCommandResult> RemoveAsync(
        RemoveAgentInputQueueItemRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.SendResultAsync<AgentInputQueueCommandResult>(new RemoveQueueItemCommand
        {
            ExpectedRevision = request.ExpectedRevision,
            QueueId = RequireText(request.QueueId, nameof(request.QueueId)),
            ItemId = RequireText(request.ItemId, nameof(request.ItemId)),
            CommandId = request.CommandId,
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = this.RequireEpoch(),
        }, ct);
    }

    public Task<AgentInputQueueCommandResult> MoveAsync(
        MoveAgentInputQueueItemRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.SendResultAsync<AgentInputQueueCommandResult>(new MoveQueueItemCommand
        {
            ExpectedRevision = request.ExpectedRevision,
            SourceQueueId = RequireText(request.SourceQueueId, nameof(request.SourceQueueId)),
            ItemId = RequireText(request.ItemId, nameof(request.ItemId)),
            TargetQueueId = RequireText(request.TargetQueueId, nameof(request.TargetQueueId)),
            BeforeItemId = request.BeforeItemId,
            CommandId = request.CommandId,
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = this.RequireEpoch(),
        }, ct);
    }

    public Task<AgentInputQueueCommandResult> ConfigureAsync(
        ConfigureAgentInputQueueRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.SendResultAsync<AgentInputQueueCommandResult>(new ConfigureQueueCommand
        {
            ExpectedRevision = request.ExpectedRevision,
            QueueId = RequireText(request.QueueId, nameof(request.QueueId)),
            Configuration = request.Configuration,
            CommandId = request.CommandId,
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = this.RequireEpoch(),
        }, ct);
    }

    public Task InterruptAsync(Guid commandId, CancellationToken ct = default)
        => this.SendNoResultAsync(new InterruptCommand
        {
            CommandId = commandId, CorrelationId = Guid.NewGuid(), RuntimeEpoch = this.RequireEpoch(),
        }, ct);

    public async Task TerminateAsync(TerminateAgentSessionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var frame = await this.SendAsync(new TerminateSessionCommand
        {
            Reason = RequireText(request.Reason, nameof(request.Reason)),
            CommandId = request.CommandId,
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = this.RequireEpoch(),
        }, ct, acceptTerminal: true).ConfigureAwait(false);
        if (frame.Type != "session-terminal")
            ReadCompletion(frame);
    }

    public Task<RemoteSubagentDescriptor> OpenSubagentAsync(
        OpenAgentSubagentRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.SendResultAsync<RemoteSubagentDescriptor>(new OpenSubagentCommand
        {
            AgentId = RequireText(request.AgentId, nameof(request.AgentId)),
            CommandId = request.CommandId, CorrelationId = Guid.NewGuid(), RuntimeEpoch = this.RequireEpoch(),
        }, ct);
    }

    public Task RespondToModalAsync(RespondToAgentModalRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.SendNoResultAsync(new ModalResponseCommand
        {
            ModalId = RequireText(request.ModalId, nameof(request.ModalId)),
            Response = request.Response.Clone(), CommandId = request.CommandId,
            CorrelationId = Guid.NewGuid(), RuntimeEpoch = this.RequireEpoch(),
        }, ct);
    }

    public Task SetToolEnabledAsync(SetAgentToolEnabledRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.SendNoResultAndAuthoritativeEventAsync(new SetToolEnabledCommand
        {
            ToolId = RequireText(request.ToolId, nameof(request.ToolId)), Enabled = request.Enabled,
            CommandId = request.CommandId, CorrelationId = Guid.NewGuid(), RuntimeEpoch = this.RequireEpoch(),
        }, frame => AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)
            is ToolsChangedEvent changed
            && changed.Tools
                .Select(tool => JsonSerializer.Deserialize<AgentChatToolItem>(
                    tool.GetRawText(), AIJsonUtilities.DefaultOptions))
                .Any(tool => tool is not null
                    && tool.Id == request.ToolId
                    && tool.IsEnabled == request.Enabled), ct);
    }

    public Task SetContinueInBackgroundAsync(
        SetAgentSessionRetentionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.SendNoResultAndAuthoritativeEventAsync(new SetContinueInBackgroundCommand
        {
            ContinueInBackground = request.ContinueInBackground, CommandId = request.CommandId,
            CorrelationId = Guid.NewGuid(), RuntimeEpoch = this.RequireEpoch(),
        }, frame => AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)
            is SessionRetentionChangedEvent changed
            && changed.ContinueInBackground == request.ContinueInBackground, ct);
    }

    public async Task DetachAsync(CancellationToken ct = default)
    {
        if (this.disposed || this.detached) return;
        this.detached = true;
        try
        {
            await this.SendDetachIfConnectedAsync(ct).ConfigureAwait(false);
        }

        catch (Exception error) when (!ct.IsCancellationRequested && IsClosedChannelFailure(error)) { }
        finally
        {
            await this.CloseChannelAsync().ConfigureAwait(false);
        }
    }

    internal async Task<bool> TryDetachIdleAsync(CancellationToken ct = default, bool keepAttached = false)
    {
        var detached = await this.SendResultAsync<bool>(new DetachIfIdleCommand
        {
            CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RuntimeEpoch = this.RequireEpoch(),
            KeepAttached = keepAttached,
        }, ct).ConfigureAwait(false);
        if (detached && !keepAttached)
            this.detached = true;
        return detached;
    }

    public ValueTask DisposeAsync() => new(this.retirement.Value);

    private async Task RetireAsync()
    {
        this.disposed = true;
        this.StopCanonicalRecoveryCarrierWaits();
        List<Exception> failures = [];
        try
        {
            if (!this.detached)
            {
                this.detached = true;
                try
                {
                    await this.SendDetachIfConnectedAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error) when (IsClosedChannelFailure(error)) { }
            }
        }
        catch (Exception error) { failures.Add(error); }
        try { await this.CloseChannelAsync().ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        try { await this.DrainInteractionOperationsAsync().ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        finally { this.lifecycleGate.Dispose(); }
        if (failures.Count > 1) throw new AggregateException("Session client command and retirement ownership failed.", failures);
        if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
    }

    private async Task SendDetachIfConnectedAsync(CancellationToken ct)
    {
        if (this.channel is not { } activeChannel || this.runtimeEpoch is not { } epoch)
            return;

        await activeChannel.Writer.WriteAsync(AgentSessionProtocolCodec.SerializeCommand(new DetachCommand
        {
            CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = epoch,
        }), ct).ConfigureAwait(false);
    }

    private bool AcceptRunningRevision(AgentSessionServerEvent value, bool validateOnly = false)
    {
        switch (value)
        {
            case SessionSnapshotEvent snapshot:
                if (validateOnly) break;
                this.runningRevisions.Clear();
                foreach (var item in snapshot.Snapshot.RunningItems)
                {
                    var run = item.TryGetProperty("RunId", out var id) ? id : item.GetProperty("runId");
                    var revision = item.TryGetProperty("Revision", out var number) ||
                        item.TryGetProperty("revision", out number) ? number.GetInt64() : 0;
                    this.runningRevisions.Add(run.GetString()!, revision);
                }
                break;
            case StreamingStartedEvent started:
                if (!validateOnly) this.runningRevisions.Add(started.RunId, started.Revision);
                break;
            case StreamingUpdatedEvent updated:
                if (!validateOnly) this.runningRevisions[updated.RunId] = updated.Revision;
                break;
            case StreamingCompletedEvent completed:
                if (!validateOnly) this.runningRevisions.Remove(completed.RunId);
                break;
            case StreamingDeltaEvent delta:
                if (!this.runningRevisions.TryGetValue(delta.RunId, out var preceding) ||
                    delta.Revision > preceding && delta.BaseRevision != preceding)
                {
                    this.snapshotRequired = true;
                    throw new RemoteAgentProtocolException("A streaming revision gap requires an authoritative snapshot.");
                }
                if (delta.Revision <= preceding) return false;
                if (!validateOnly) this.runningRevisions[delta.RunId] = delta.Revision;
                break;
        }
        return true;
    }

    private static bool IsClosedChannelFailure(Exception error) =>
        error is ChannelClosedException
            or ObjectDisposedException
            or IOException
            or TransportException;

    private async Task OpenChannelAsync(AgentSessionOpenRequest request, CancellationToken ct)
    {
        AgentSessionFeatureResult? features = null;
        var discover = request.Capabilities.Contains("bounded-history", StringComparer.Ordinal) ||
            request.Capabilities.Intersect(AgentSessionFeatureDiscovery.ExtendedCapabilities, StringComparer.Ordinal).Any() ||
            request.CanonicalDisplayResume is not null;
        if (discover)
            features = await AgentSessionFeatureDiscovery.DiscoverAsync(this.transport, request,
                this.featureDiscoveryOwnership, ct).ConfigureAwait(false);
        var wireRequest = discover ? AgentSessionFeatureDiscovery.Negotiate(request, features) : request;
        this.canonicalControlOpenRequest = wireRequest;
        var opened = await this.transport.ConnectToMessageChannelAsync(
            AgentSessionProtocolCodec.SerializeOpen(wireRequest), ct).ConfigureAwait(false);
        var ready = new TaskCompletionSource<AgentSessionServerFrame>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        // Retire the preceding loss before publishing a carrier whose pump can report a newer loss.
        this.reconnectDeadline = null;
        this.channel = opened;
        this.pumpCancellation = new();
        var pumpToken = this.pumpCancellation.Token;
        this.pump = Task.Run(() => this.PumpAsync(opened, wireRequest, ready, pumpToken));
        try
        {
            await ready.Task.WaitAsync(ct).ConfigureAwait(false);
            if (this.BeforeOpenCompletionAsync is { } beforeCompletion)
                await beforeCompletion().ConfigureAwait(false);
        }
        catch
        {
            try { await this.CloseChannelAsync().ConfigureAwait(false); }
            finally { RetireCompletion(ready, ct); }
            throw;
        }
    }

    private async Task PumpAsync(
        IMessageChannel activeChannel,
        AgentSessionOpenRequest request,
        TaskCompletionSource<AgentSessionServerFrame> ready,
        CancellationToken ct)
    {
        Exception? failure = null;
        TaskCompletionSource? terminalAdmission = null;
        var delivery = new AgentSessionMainDeliveryReceiver(request, activeChannel, bytes =>
        {
            Interlocked.Increment(ref this.mainDeliveryControlFrames);
            Interlocked.Add(ref this.mainDeliveryControlBytes, bytes);
        });
        var interactions = new AgentSessionInteractionNegotiation(request, activeChannel);
        try
        {
            await foreach (var raw in activeChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                using var receiving = this.OwnMainReceive(
                    System.Text.Encoding.UTF8.GetByteCount(raw.GetRawText()));
                if (this.FaultObservations is not null)
                {
                    this.observedStage = "decode";
                    this.ActiveObservedFrame = new(request, activeChannel, ready.Task, raw,
                        this.LastAppliedCursor, this.runtimeEpoch, null);
                }
                var frame = AgentSessionProtocolCodec.DeserializeFrame(raw);
                try
                {
                    delivery.Validate(frame);
                    interactions.Validate(frame);
                }
                catch (RemoteAgentProtocolException)
                {
                    this.terminal = true;
                    this.StopCanonicalRecoveryCarrierWaits();
                    throw;
                }
                if (this.ActiveObservedFrame is { } observation)
                {
                    this.ActiveObservedFrame = observation with { Frame = frame };
                    this.observedStage = "admission";
                }
                if (frame.Type == "session-terminal")
                {
                    terminalAdmission = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    this.terminalMainAdmission = terminalAdmission.Task;
                    ProjectionCompletion.ObserveFault(terminalAdmission.Task);
                }
                await this.AcceptFrameAsync(frame, ready, interactions.Granted).ConfigureAwait(false);
                try { await delivery.AcknowledgeAsync(frame, ct).ConfigureAwait(false); }
                catch (Exception error) when (error is RemoteAgentProtocolException or RemoteAgentSessionException
                    or ChannelAdmissionCreditRejectedException)
                {
                    this.terminal = true;
                    this.StopCanonicalRecoveryCarrierWaits();
                    throw;
                }
                if (frame.MainDelivery is { } acknowledged && acknowledged.Index == acknowledged.Count - 1)
                    this.MainDeliveryAcknowledged?.Invoke(acknowledged);
                terminalAdmission?.TrySetResult();
                this.ActiveObservedFrame = null;
                this.observedStage = "read";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            this.FaultObservations?.Enqueue(new(
                $"client-pump/{this.observedStage}", ex, this, ct, ct.IsCancellationRequested,
                this.ActiveObservedFrame, ready.Task, Request: request, Channel: activeChannel,
                Epoch: this.ActiveObservedFrame?.PrecedingEpoch ?? this.runtimeEpoch,
                SessionId: request.AgentSessionId, OwnershipGeneration: request.ExpectedOwnershipGeneration,
                AttachmentToken: request.AttachmentToken, ReceiptStatus: ready.Task.Status));
            failure = ex;
        }
        finally
        {
            terminalAdmission?.TrySetException(failure ??
                new EndOfStreamException("Terminal MAIN admission was not acknowledged before carrier retirement."));
            this.ActiveObservedFrame = null;
            var closedCarrier = this.CloseRecoveryCarrier(activeChannel, failure);
            var processingFailure = failure;
            MainDeliveryCreditCarrierLostException? provenDeliveryLoss = null;
            Exception? retirementFailure = null;
            try { await activeChannel.DisposeAsync().ConfigureAwait(false); }
            catch (MainDeliveryCreditCarrierLostException deliveryLoss) when (
                !this.terminal && ReferenceEquals(deliveryLoss.Carrier, activeChannel) &&
                (failure is TransportReceiveInterruptedException ||
                    failure is not null && deliveryLoss.ContainsExchangeFailure(failure)))
            {
                provenDeliveryLoss = deliveryLoss;
                failure = new AggregateException("MAIN lost delivery credit after actual local send drain.", failure, deliveryLoss);
            }
            catch (Exception error)
            {
                retirementFailure = failure is null ? error : new AggregateException(
                    "MAIN processing and actual carrier retirement failed.", failure, error);
                failure = retirementFailure;
                this.terminal = true;
                this.StopCanonicalRecoveryCarrierWaits();
            }
            closedCarrier?.Settle(processingFailure, provenDeliveryLoss, retirementFailure);
            var notifyDisconnected = false;
            if (ReferenceEquals(this.channel, activeChannel))
            {
                this.channel = null;
                if (!this.detached && !this.disposed)
                {
                    if (!this.terminal) this.reconnectDeadline = this.timeProvider.GetUtcNow().AddSeconds(5);
                    notifyDisconnected = true;
                }
            }
            failure ??= new RemoteAgentProtocolException("The remote session channel closed.");
            ready.TrySetException(failure);
            foreach (var pendingCommand in this.pending.Values)
                pendingCommand.Completion.TrySetException(failure);
            if (notifyDisconnected)
                this.UnexpectedlyDisconnected?.Invoke(this, EventArgs.Empty);
            if (retirementFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(retirementFailure).Throw();
        }
    }

    private async Task AcceptFrameAsync(
        AgentSessionServerFrame frame,
        TaskCompletionSource<AgentSessionServerFrame> ready,
        bool interactionGranted)
    {
        var value = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame);
        if (this.reconnecting && value is SessionTerminalEvent reconnectFailure)
            throw CreateTerminalException(reconnectFailure, frame.CorrelationId);
        if (this.replacementEpoch is { } replacement
            && this.reconnecting && value is SessionSnapshotEvent)
        {
            if (frame.RuntimeEpoch != replacement)
                throw new RemoteAgentProtocolException("Restart did not attach the published replacement epoch.");
            this.runtimeEpoch = replacement;
            this.LastAppliedCursor = null;
            this.abandonedCommands.Clear();
            this.replacementEpoch = null;
        }
        if (this.runtimeEpoch is { } epoch && epoch != frame.RuntimeEpoch)
            throw new RemoteAgentProtocolException("The runtime epoch changed.");
        if (this.LastAppliedCursor is { } cursor && frame.Sequence != cursor.Sequence + 1)
        {
            var replacesReplayGap = this.reconnecting
                && value is SessionSnapshotEvent
                && frame.ReplayResetCursor is { } reset
                && reset == cursor
                && frame.Sequence > cursor.Sequence + 1;
            if (!replacesReplayGap)
                throw new RemoteAgentProtocolException(
                    "A server frame sequence gap or regression was detected.");
        }
        else if (this.LastAppliedCursor is null && frame.ReplayResetCursor is not null)
        {
            throw new RemoteAgentProtocolException(
                "An initial snapshot cannot replace a replay cursor.");
        }
        if (this.runtimeEpoch is null && value is SessionTerminalEvent terminal)
        {
            this.terminal = true;
            this.StopCanonicalRecoveryCarrierWaits();
            ready.TrySetException(CreateTerminalException(terminal, frame.CorrelationId));
            return;
        }
        if (this.runtimeEpoch is null && value is not SessionSnapshotEvent)
            throw new RemoteAgentProtocolException("The first attached-session frame must be a snapshot.");
        this.runtimeEpoch ??= frame.RuntimeEpoch;
        if (!this.AcceptRunningRevision(value, validateOnly: true))
        {
            this.LastAppliedCursor = new ReplayCursor { Epoch = frame.RuntimeEpoch, Sequence = frame.Sequence };
            return;
        }
        if (value is SessionSnapshotEvent snapshot)
        {
            this.canRestartIndependently = snapshot.Snapshot.CanRestartIndependently;
            this.RestartDisabledReason = snapshot.Snapshot.RestartDisabledReason;
        }
        if (value is SessionRestartCapabilityChangedEvent capability)
        {
            this.canRestartIndependently = capability.CanRestartIndependently;
            this.RestartDisabledReason = capability.DisabledReason;
        }
        if (value is SessionRestartStoppedEvent { Request: { } stoppedRequest, Result: { } stoppedResult })
        {
            if (stoppedRequest.CommandId != stoppedResult.CommandId
                || stoppedRequest.ExpectedRuntime.RuntimeEpoch != frame.RuntimeEpoch)
                throw new RemoteAgentProtocolException("Restart stopped-state identity is mismatched.");
            this.RestartCommandState.Pending = stoppedRequest;
            this.RestartCommandState.Result = stoppedResult;
        }
        if (value is SessionRestartingEvent restarting)
            this.replacementEpoch = restarting.ReplacementRuntimeEpoch;
        var completesOpen = value is SessionSnapshotEvent
            || this.reconnecting && value is not SessionRestartingEvent;
        if (completesOpen)
        {
            this.reconnecting = false;
            this.AdmitRecoveryCarrier(interactionGranted);
        }

        if (value is SessionTerminalEvent)
        {
            this.terminal = true;
            this.StopCanonicalRecoveryCarrierWaits();
        }
        var projectionFrame = frame;
        if (value is CommandCompletedEvent or OperationErrorEvent)
        {
            if (this.pending.TryGetValue(frame.CorrelationId, out var pendingCommand))
            {
                if (value is CommandCompletedEvent completed && completed.CommandId != pendingCommand.CommandId)
                    throw new RemoteAgentProtocolException("A command acknowledgement contained a mismatched command id.");
                if (value is OperationErrorEvent error && error.Error.CorrelationId != frame.CorrelationId)
                    throw new RemoteAgentProtocolException("An operation error contained a mismatched correlation id.");
                if (value is CommandCompletedEvent && pendingCommand.AcceptTerminal)
                {
                    await this.PublishFrameAsync(frame).ConfigureAwait(false);
                    if (completesOpen)
                        ready.TrySetResult(frame);
                    return;
                }
                this.pending.TryRemove(frame.CorrelationId, out _);
                pendingCommand.Completion.TrySetResult(frame);
                if (pendingCommand.PrivateProjection) projectionFrame = ProjectionCheckpoint(frame);
            }
            else
            {
                if (!this.abandonedCommands.TryRemove(frame.CorrelationId, out var abandonedCommand))
                {
                    // Responses use the session's global sequence and are broadcast to every
                    // attachment. Only the initiating client owns a matching local waiter.
                    await this.PublishFrameAsync(frame).ConfigureAwait(false);
                    return;
                }
                if (value is CommandCompletedEvent abandonedCompletion
                    && abandonedCompletion.CommandId != abandonedCommand.CommandId)
                    throw new RemoteAgentProtocolException("A command acknowledgement contained a mismatched command id.");
                if (value is OperationErrorEvent abandonedError
                    && abandonedError.Error.CorrelationId != frame.CorrelationId)
                    throw new RemoteAgentProtocolException("An operation error contained a mismatched correlation id.");
                if (abandonedCommand.PrivateProjection) projectionFrame = ProjectionCheckpoint(frame);
            }
        }
        else if (value is SessionTerminalEvent)
        {
            foreach (var (correlationId, pendingCommand) in this.pending)
            {
                if (this.pending.TryRemove(correlationId, out _))
                {
                    pendingCommand.Completion.TrySetResult(frame);
                }
            }
        }
        await this.PublishFrameAsync(projectionFrame).ConfigureAwait(false);
        if (completesOpen)
            ready.TrySetResult(frame);
    }

    private async ValueTask PublishFrameAsync(AgentSessionServerFrame frame)
    {
        if (this.ActiveObservedFrame is not null) this.observedStage = "dispatch";
        if (this.ApplyProjectionAsync is { } apply)
            await apply(frame).ConfigureAwait(false);
        this.AcceptRunningRevision(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame));
        this.LastAppliedCursor = new ReplayCursor { Epoch = frame.RuntimeEpoch, Sequence = frame.Sequence };
        this.FrameReceived?.Invoke(this, frame);
    }

    private static AgentSessionServerFrame ProjectionCheckpoint(AgentSessionServerFrame frame)
        => AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            frame.RuntimeEpoch, frame.Sequence, frame.CorrelationId, new ProjectionCheckpointEvent())
            with { MainDelivery = frame.MainDelivery, ToolBodyGrant = frame.ToolBodyGrant, LiveToolBodies = frame.LiveToolBodies };

    private static Exception CreateTerminalException(
        SessionTerminalEvent terminal,
        Guid correlationId)
    {
        var completion = terminal.CompletionState;
        return RemoteAgentSessionException.FromWire(new RemoteAgentOperationError
        {
            Code = completion.TryGetProperty("code", out var code)
                ? code.GetString() ?? terminal.Reason
                : terminal.Reason,
            Operation = completion.TryGetProperty("operation", out var operation)
                ? operation.GetString() ?? "attach"
                : "attach",
            IsRetryable = completion.TryGetProperty("retryable", out var retryable)
                && retryable.ValueKind is JsonValueKind.True,
            Message = completion.TryGetProperty("message", out var message)
                ? message.GetString() ?? "The agent session is unavailable."
                : "The agent session is unavailable.",
            CorrelationId = correlationId,
        });
    }

    internal async Task<JsonElement> ReadDisplayHistoryAsync(
        string snapshotId,
        DisplayHistoryOperation operation,
        JsonElement request,
        CancellationToken cancellationToken)
    {
        var command = new DisplayHistoryCommand
        {
            CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = this.RequireEpoch(),
            SnapshotId = snapshotId,
            Operation = operation,
            Request = request,
        };
        try { return await this.SendResultAsync<JsonElement>(command, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException cancelled) when (cancellationToken.IsCancellationRequested &&
            operation != DisplayHistoryOperation.Release)
        {
            try
            {
                await this.SendResultAsync<bool>(new CancelDisplayReadCommand
                {
                    CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(),
                    RuntimeEpoch = command.RuntimeEpoch, SnapshotId = snapshotId,
                    ReadCommandId = command.CommandId,
                }, CancellationToken.None).ConfigureAwait(false);
                this.abandonedCommands.TryRemove(command.CorrelationId, out _);
            }
            catch (Exception cleanup)
            {
                throw new RemoteDisplayReadCleanupException(cancelled, cleanup);
            }

            throw;
        }
    }

    internal async Task<bool> AcquireHistoryProjectionAsync(bool boundedHistory, CancellationToken cancellationToken)
    {
        if (boundedHistory)
        {
            var allocation = this.AllocateDisplayRoot();
            try
            {
                return await this.AcquireDisplayRootAsync(allocation.Generation, allocation.Allocation,
                    allocation.Epoch, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await this.ReleaseDisplayRootAsync(allocation.Generation, allocation.Allocation,
                    allocation.Epoch).ConfigureAwait(false);
                throw;
            }
        }
        return await this.SendResultAsync<bool>(new AcquireHistoryProjectionCommand
        {
            CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = this.RequireEpoch(),
            BoundedHistory = false,
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> SendResultAsync<T>(AgentSessionCommand command, CancellationToken ct)
    {
        var completed = this.TrySendInteraction(command, ct, out var interaction)
            ? await interaction.ConfigureAwait(false)
            : ReadCompletion(await this.SendAsync(command, ct).ConfigureAwait(false));
        if (completed.Result is not { } result)
            throw new RemoteAgentProtocolException("The command result was missing.");
        var value = JsonSerializer.Deserialize<T>(result.GetRawText(), AgentSessionProtocolCodec.Options)
            ?? throw new RemoteAgentProtocolException("The command result was null.");
        if (value is RemoteSubagentDescriptor descriptor
            && (string.IsNullOrWhiteSpace(descriptor.AgentSessionId)
                || string.IsNullOrWhiteSpace(descriptor.AgentId)
                || string.IsNullOrWhiteSpace(descriptor.OwningProfileEntityId)
                || descriptor.OwnershipGeneration < 0
                || descriptor.RuntimeEpoch.Value == Guid.Empty))
            throw new RemoteAgentProtocolException("The remote subagent descriptor is invalid.");
        if (value is AgentInputQueueCommandResult queueResult
            && (queueResult.CommandId != command.CommandId || queueResult.Revision < 0))
            throw new RemoteAgentProtocolException("The queue command result is invalid.");
        return value;
    }

    private async Task SendNoResultAsync(AgentSessionCommand command, CancellationToken ct)
    {
        if (this.TrySendInteraction(command, ct, out var interaction))
        {
            _ = await interaction.ConfigureAwait(false);
            return;
        }
        var frame = await this.SendAsync(command, ct).ConfigureAwait(false);
        _ = ReadCompletion(frame);
    }

    private async Task SendNoResultAndAuthoritativeEventAsync(
        AgentSessionCommand command,
        Func<AgentSessionServerFrame, bool> isAuthoritativeEvent,
        CancellationToken ct)
    {
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrame(object? sender, AgentSessionServerFrame frame)
        {
            if (isAuthoritativeEvent(frame))
                applied.TrySetResult();
        }

        this.FrameReceived += OnFrame;
        try
        {
            await this.SendNoResultAsync(command, ct).ConfigureAwait(false);
            await applied.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            this.FrameReceived -= OnFrame;
        }
    }

    private async Task<AgentSessionServerFrame> SendAsync(
        AgentSessionCommand command, CancellationToken ct, bool acceptTerminal = false)
    {
        this.ThrowIfDisposed();
        if (command.CommandId == Guid.Empty) throw new ArgumentException("Command id cannot be empty.");
        var activeChannel = this.channel ?? throw new InvalidOperationException("The client is not connected.");
        if (this.terminal) throw new InvalidOperationException("The session is terminal.");
        var completion = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!this.pending.TryAdd(
            command.CorrelationId,
            new PendingCommand(command.CommandId, completion, acceptTerminal, IsPrivateDisplayCommand(command))))
            throw new InvalidOperationException("Duplicate correlation id.");
        try
        {
            await activeChannel.Writer.WriteAsync(AgentSessionProtocolCodec.SerializeCommand(command), ct).ConfigureAwait(false);
            var frame = await completion.Task.WaitAsync(ct).ConfigureAwait(false);
            if (!acceptTerminal && frame.Type == "session-terminal")
                throw new RemoteAgentProtocolException("The session terminated before command completion.");
            return frame;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            this.abandonedCommands.TryAdd(command.CorrelationId,
                new(command.CommandId, IsPrivateDisplayCommand(command)));
            throw;
        }
        finally
        {
            this.pending.TryRemove(command.CorrelationId, out _);
            RetireCompletion(completion, ct);
        }
    }

    private static void RetireCompletion(TaskCompletionSource<AgentSessionServerFrame> completion,
        CancellationToken cancellationToken)
    {
        // WaitAsync cancellation detaches its caller, not this privately owned completion.
        // Settle it before a pump holding an older pending snapshot can fault an orphan;
        // if the pump already won, observe that same fault without changing the caller's error.
        completion.TrySetCanceled(cancellationToken);
        _ = completion.Task.Exception;
    }

    private static bool IsPrivateDisplayCommand(AgentSessionCommand command)
        => command is DisplayHistoryCommand or ReleaseDisplayRootCommand or
            AcquireHistoryProjectionCommand { BoundedHistory: true };

    private static CommandCompletedEvent ReadCompletion(AgentSessionServerFrame frame)
        => AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) switch
        {
            CommandCompletedEvent completed => completed,
            OperationErrorEvent error => throw RemoteAgentSessionException.FromWire(error.Error),
            _ => throw new RemoteAgentProtocolException("Expected command completion or operation error."),
        };

    private RuntimeEpoch RequireEpoch()
    {
        this.ThrowIfDisposed();
        return this.runtimeEpoch ?? throw new InvalidOperationException("The client is not connected.");
    }

    private async Task CloseChannelAsync()
    {
        var cancellation = Interlocked.Exchange(ref this.pumpCancellation, null);
        cancellation?.Cancel();
        var activeChannel = Interlocked.Exchange(ref this.channel, null);
        if (activeChannel is not null) this.CloseRecoveryCarrier(activeChannel);
        var activePump = Interlocked.Exchange(ref this.pump, null);
        Exception? primaryFailure = null;
        try
        {
            if (activeChannel is not null)
                await activeChannel.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            primaryFailure = exception;
        }

        try
        {
            if (activePump is not null)
                await activePump.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            primaryFailure = primaryFailure is null || ReferenceEquals(primaryFailure, exception)
                ? exception : new AggregateException("Channel and receive owner retirement failed.", primaryFailure, exception);
        }
        finally
        {
            cancellation?.Dispose();
        }

        if (primaryFailure is not null)
            ExceptionDispatchInfo.Capture(primaryFailure).Throw();
    }

    private void ThrowIfDisposed()
    {
        if (this.disposed || this.detached) throw new ObjectDisposedException(nameof(RemoteAgentSessionClient));
    }

    private static string RequireText(string? value, string name)
        => !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException($"{name} must be nonblank.", name);

    private sealed record PendingCommand(
        Guid CommandId,
        TaskCompletionSource<AgentSessionServerFrame> Completion,
        bool AcceptTerminal,
        bool PrivateProjection);

    private sealed record AbandonedCommand(Guid CommandId, bool PrivateProjection);
}

internal sealed class RemoteDisplayReadCleanupException : AggregateException
{
    internal RemoteDisplayReadCleanupException(Exception operation, Exception cleanup)
        : base("The display read could not be drained.", operation, cleanup) { }
    internal RemoteDisplayReadCleanupException(Exception cleanup)
        : base("The display read could not be drained.", cleanup) { }
}
