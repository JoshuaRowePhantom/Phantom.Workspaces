using System.Collections.ObjectModel;
using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.SlashCommands;

namespace Phantom.Workspaces.Llm.Remote;

public sealed record RemoteAgentChatAttachOptions
{
    public required RemoteAgentSessionClient Client { get; init; }
    public required AgentSessionOpenRequest OpenRequest { get; init; }
    public required TaskScheduler ForegroundScheduler { get; init; }
    internal Action<IAgentChat>? ObserveInitializingChat { get; init; }
}

public sealed class RemoteAgentChat : IAgentChat
{
    private readonly RemoteAgentSessionClient client;
    private readonly TaskScheduler foregroundScheduler;
    private readonly TaskCompletionSource initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ObservableCollection<IRunningSubAgent> subagents = [];
    private readonly ObservableCollection<AgentChatModal> modals = [];
    private readonly List<AgentChatToolItem> tools = [];
    private readonly Dictionary<string, AgentChatRunningItem> runningById = new(StringComparer.Ordinal);
    private readonly SlashCommandRegistry slashCommands = new();
    private readonly RemoteInputQueues inputQueues;
    private readonly CancellationTokenSource lifetimeCancellation = new();
    private readonly object frameApplicationLock = new();
    private Task frameApplication = Task.CompletedTask;
    private readonly SemaphoreSlim frameCapacity = new(64, 64);
    private readonly ProjectionOwnershipAccounting frameOwnership = new();
    private readonly ProjectionOwnershipAccounting recoveryOwnership = new();
    internal ProjectionOwnershipSnapshot FrameOwnership => this.frameOwnership.Snapshot;
    internal ProjectionOwnershipSnapshot RecoveryOwnership => this.recoveryOwnership.Snapshot;
    internal long LargestFrameEnvelopeBytes { get; private set; }
    private Task reconnectAfterLoss = Task.CompletedTask;
    private TaskCompletionSource? reconnectAfterLossOwner;
    private TaskCompletionSource reconnectLoss = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool reconnectRequested;
    private Task? disposalTask;
    private readonly HashSet<Task> terminations = [];
    private readonly TaskCompletionSource terminalApplied = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool disposed;
    private bool detached;
    private bool isConnected = true;
    private bool isTerminal;
    private AgentInformation information;
    private Usage usage;
    private readonly AgentExecutionActivitySource executionActivity = new();
    private RuntimeEpoch? appliedRuntimeEpoch;
    private RemoteAgentChatPresentationSource? presentationSource;
    private readonly bool initiallyRequestedBoundedHistory;
    private bool boundedHistoryUnavailable;
    private readonly SemaphoreSlim presentationAcquisition = new(1, 1);
    private readonly SemaphoreSlim runtimeHistoryAcquisition = new(1, 1);
    private readonly TaskCompletionSource presentationApplied = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource runtimeHistoryApplied = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action<IAgentChat>? initializingObserver;
    private event Action<IAgentChat>? PresentationAvailable;
    private readonly Dictionary<string, AgentChatRunningItem> recoveryOwners = new(StringComparer.Ordinal);
    private readonly Queue<(AgentSessionServerFrame Frame, PreparedFrame Prepared, long Bytes, IDisposable Ownership)> recoveryFrames = [];
    private RemoteRunningItemState[]? recoveryRunningSnapshot;
    private bool recoveringCanonical;
    private bool canonicalRecoveryRetired;
    private long recoveryFrameBytes;
    private Task canonicalRecovery = Task.CompletedTask;
    private readonly IDisposable recoveryCapacity;
    private readonly IAgentToolBodyOwner toolBodyModelOwner;
    private readonly Func<Task> recoveryCapacityObserver;
    internal Action<int, long>? CanonicalRecoveryBackpressureObserved { get; set; }
    internal Action<Task>? FrameAdmissionBackpressureObserved { get; set; }
    internal Func<AgentSessionServerFrame, CancellationToken, Task>? BeforeFrameAdmissionAsync { get; set; }

    private RemoteAgentChat(RemoteAgentSessionClient client, TaskScheduler foregroundScheduler,
        Action<IAgentChat>? initializingObserver, bool initiallyRequestedBoundedHistory)
    {
        this.client = client;
        ProjectionCompletion.ObserveFault(this.terminalApplied.Task);
        this.foregroundScheduler = foregroundScheduler;
        this.initializingObserver = initializingObserver;
        this.initiallyRequestedBoundedHistory = initiallyRequestedBoundedHistory;
        this.toolBodyModelOwner = client.ToolBodies.RetainToolBodyOwner(referencesOnly: true);
        this.inputQueues = new RemoteInputQueues(client, this.QueueForeground);
        if (client.ApplyInteractionOutcomeAsync is not null)
            throw new InvalidOperationException("The remote client already has an interaction application owner.");
        client.ApplyInteractionOutcomeAsync = (command, completed, generation) => this.ObservePresentationAsync(() =>
        {
            if (this.disposed || this.appliedRuntimeEpoch != command.RuntimeEpoch)
                throw new RemoteAgentProtocolException("Interaction application lost its exact foreground generation.");
            if (this.client.CanonicalAttachmentGeneration != generation)
                throw new InteractionApplicationSupersededException();
            if (command is InterruptCommand) return;
            var result = completed.Result?.Deserialize<AgentInputQueueCommandResult>(AgentSessionProtocolCodec.Options)
                ?? throw new RemoteAgentProtocolException("Applied queue interaction has no authoritative receipt.");
            if (result.CommandId != command.CommandId || result.CurrentSnapshot is not { } current ||
                current.Revision < result.Revision)
                throw new RemoteAgentProtocolException("Applied queue interaction has a mismatched authoritative snapshot.");
            this.inputQueues.ApplyInteractionSnapshot(current, generation);
        });
        this.SubAgents = new(this.subagents);
        this.Modals = new(this.modals);
        if (this.client.ApplyProjectionAsync is not null)
            throw new InvalidOperationException("The remote client already has a projection owner.");
        this.client.ApplyProjectionAsync = this.OnFrameReceivedAsync;
        this.client.CaptureCanonicalDisplayResume = () => this.presentationSource?.CaptureResume();
        this.recoveryCapacityObserver = () =>
        {
            if (this.recoveryFrames.Count < 4096 && this.recoveryFrameBytes < 4 * 1024 * 1024)
                return Task.CompletedTask;
            var recovery = this.presentationSource?.Recovery ?? Task.CompletedTask;
            if (!recovery.IsCompleted)
                this.CanonicalRecoveryBackpressureObserved?.Invoke(this.recoveryFrames.Count, this.recoveryFrameBytes);
            return recovery.IsCompletedSuccessfully ? this.canonicalRecovery : recovery;
        };
        this.recoveryCapacity = this.History.RegisterProjectionCapacity(this.recoveryCapacityObserver);
        this.client.UnexpectedlyDisconnected += this.OnUnexpectedlyDisconnected;
    }

    public static async Task<RemoteAgentChat> AttachAsync(
        RemoteAgentChatAttachOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Client);
        ArgumentNullException.ThrowIfNull(options.OpenRequest);
        ArgumentNullException.ThrowIfNull(options.ForegroundScheduler);
        var chat = new RemoteAgentChat(options.Client, options.ForegroundScheduler, options.ObserveInitializingChat,
            options.OpenRequest.Capabilities.Contains("bounded-history", StringComparer.Ordinal));
        try
        {
            await options.Client.ConnectAsync(options.OpenRequest, ct).ConfigureAwait(false);
            await chat.initialized.Task.WaitAsync(ct).ConfigureAwait(false);
            return chat;
        }
        catch
        {
            await chat.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public AgentInformation Information
    {
        get { this.ThrowIfDisposed(); return this.information; }
    }
    public Usage Usage
    {
        get { this.ThrowIfDisposed(); return this.usage; }
    }
    public bool IsBusy { get; private set; }
    public AgentChatHistoryCollection History { get; } = new();
    public Task HistoryPopulated => this.initialized.Task;
    public AgentChatRunningItemCollection RunningItems { get; } = new();
    public IAgentInputQueues InputQueues => this.inputQueues;
    public ReadOnlyObservableCollection<IRunningSubAgent> SubAgents { get; }
    public Task<RemoteSubagentDescriptor> OpenSubagentAsync(string agentId, CancellationToken ct = default)
    {
        this.ThrowIfDisposed();
        if (!this.subagents.Any(child => child.AgentId == agentId))
            throw new InvalidOperationException("The child is not present in this session.");
        return this.client.OpenSubagentAsync(new OpenAgentSubagentRequest
        {
            AgentId = agentId, CommandId = Guid.NewGuid(),
        }, ct);
    }
    public ReadOnlyObservableCollection<AgentChatModal> Modals { get; }
    public ISlashCommandRegistry SlashCommands => this.slashCommands;
    public bool ContinueInBackground { get; private set; }
    public int ViewerCount { get; private set; }
    internal bool IsConnected => this.isConnected;
    internal bool IsTerminal => this.isTerminal;
    internal RemoteAgentSessionClient RestartClient => this.client;

    public event EventHandler? InformationChanged;
    public event EventHandler? ToolsChanged;
    public event EventHandler? UsageChanged;
    public event EventHandler<AgentChatHistoryItem>? TurnCompleted;
    public event EventHandler? RetentionChanged;
    internal event EventHandler? RuntimeStateChanged;

    public IReadOnlyList<AgentChatToolItem> GetToolSnapshot()
    {
        this.ThrowIfDisposed();
        return this.tools.ToArray();
    }

    public async Task SetToolEnabledAsync(string toolId, bool enabled, CancellationToken ct = default)
    {
        this.ThrowIfDisposed();
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, EventArgs args)
        {
            if (this.tools.Any(tool => tool.Id == toolId && tool.IsEnabled == enabled))
                applied.TrySetResult();
        }
        this.ToolsChanged += OnChanged;
        try
        {
            await this.client.SetToolEnabledAsync(new SetAgentToolEnabledRequest
            {
                ToolId = toolId, Enabled = enabled, CommandId = Guid.NewGuid(),
            }, ct).ConfigureAwait(false);
            OnChanged(this, EventArgs.Empty);
            await applied.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            this.ToolsChanged -= OnChanged;
        }
    }

    public Task RespondToModalAsync(string modalId, JsonElement response, CancellationToken ct = default)
        => this.client.RespondToModalAsync(new RespondToAgentModalRequest
        {
            ModalId = modalId, Response = response.Clone(), CommandId = Guid.NewGuid(),
        }, ct);

    public void EnqueueSystemNote(string text) => this.EnqueueLocalNote(text, AgentChatHistoryItem.DiagnosticChatRole);
    public void EnqueueHelpNote(string text) => this.EnqueueLocalNote(text, AgentChatHistoryItem.HelpChatRole);
    public void EnqueueTransientDiagnostic(string text) => this.EnqueueLocalNote(text, AgentChatHistoryItem.DiagnosticChatRole);

    public Task InterruptAsync(CancellationToken ct = default)
    {
        this.ThrowIfDisposed();
        return this.client.InterruptAsync(Guid.NewGuid(), ct);
    }

    public Task TerminateAsync(CancellationToken ct = default)
    {
        lock (this.frameApplicationLock)
        {
            this.ThrowIfDisposed();
            ObjectDisposedException.ThrowIf(this.disposalTask is not null, this);
            this.terminations.RemoveWhere(task => task.IsCompleted);
            var termination = this.TerminateCoreAsync(ct);
            this.terminations.Add(termination);
            return termination;
        }
    }

    private async Task TerminateCoreAsync(CancellationToken ct)
    {
        this.ThrowIfDisposed();
        await this.client.TerminateAsync(new TerminateAgentSessionRequest
        {
            Reason = "user-requested", CommandId = Guid.NewGuid(),
        }, ct).ConfigureAwait(false);
        await this.terminalApplied.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task SetContinueInBackgroundAsync(bool continueInBackground, CancellationToken ct = default)
    {
        this.ThrowIfDisposed();
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, EventArgs args)
        {
            if (this.ContinueInBackground == continueInBackground) applied.TrySetResult();
        }
        this.RetentionChanged += OnChanged;
        try
        {
            await this.client.SetContinueInBackgroundAsync(new SetAgentSessionRetentionRequest
            {
                ContinueInBackground = continueInBackground,
                CommandId = Guid.NewGuid(),
            }, ct).ConfigureAwait(false);
            if (this.ContinueInBackground == continueInBackground) applied.TrySetResult();
            await applied.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            this.RetentionChanged -= OnChanged;
        }
    }

    public async Task DetachAsync(CancellationToken ct = default)
    {
        if (this.detached) return;
        this.detached = true;
        Exception? primaryFailure = null;
        try
        {
            await this.toolBodyModelOwner.DisposeAsync().ConfigureAwait(false);
            await this.client.RetireToolBodiesAsync().ConfigureAwait(false);
            await this.client.DetachAsync(ct).ConfigureAwait(false);
        }

        catch (Exception exception)
        {
            primaryFailure = exception;
        }

        try
        {
            await this.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            primaryFailure = primaryFailure is null
                ? exception
                : new AggregateException(primaryFailure, exception);
        }

        if (primaryFailure is not null)
            ExceptionDispatchInfo.Capture(primaryFailure).Throw();
    }

    public Task<bool> TryDetachIdleAsync(CancellationToken ct = default, bool keepAttached = false)
        => this.client.TryDetachIdleAsync(ct, keepAttached);

    public object? GetService(Type serviceType)
        => serviceType == typeof(IAgentExecutionActivitySource) ? this.executionActivity
            : serviceType == typeof(IAgentChatPresentationSource) ? this.presentationSource : null;

    internal async Task EnsureHistoryProjectionAsync(bool boundedHistory, CancellationToken cancellationToken,
        Action<IAgentChat>? observeInitializingChat = null)
    {
        var observing = false;
        var unavailable = false;
        if (boundedHistory)
            await this.ObservePresentationAsync(() =>
            {
                unavailable = this.boundedHistoryUnavailable;
                if (observeInitializingChat is null) return;
                if (this.presentationSource is not null) observeInitializingChat(this);
                else
                {
                    this.PresentationAvailable += observeInitializingChat;
                    observing = true;
                }
            }).ConfigureAwait(false);
        try
        {
            if (unavailable) return;
            var admission = boundedHistory ? this.presentationAcquisition : this.runtimeHistoryAcquisition;
            var applied = boundedHistory ? this.presentationApplied.Task : this.runtimeHistoryApplied.Task;
            if (applied.IsCompletedSuccessfully) return;
            await admission.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (applied.IsCompletedSuccessfully) return;
                if (await this.client.AcquireHistoryProjectionAsync(boundedHistory, cancellationToken).ConfigureAwait(false))
                    await applied.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally { admission.Release(); }
        }
        finally
        {
            if (observing)
                await this.ObservePresentationAsync(() =>
                    this.PresentationAvailable -= observeInitializingChat).ConfigureAwait(false);
        }
    }

    private Task ObservePresentationAsync(Action observe)
        // Observation admits the display consumer that releases projection capacity.
        // It must not queue behind a frame already waiting for that consumer.
        => Task.Factory.StartNew(observe, CancellationToken.None,
            TaskCreationOptions.DenyChildAttach, this.foregroundScheduler);

    public ValueTask DisposeAsync()
    {
        lock (this.frameApplicationLock)
        {
            this.disposalTask ??= this.DisposeAfterTerminationsAsync(
                Task.WhenAll(this.terminations.Where(task => !task.IsCompleted)));
            return new ValueTask(this.disposalTask);
        }
    }

    private async Task DisposeAfterTerminationsAsync(Task pendingTerminations)
    {
        // A started termination owns its terminal projection until application succeeds
        // or fails. Unsubscribing first strands its application receipt permanently.
        Exception? terminationFailure = null;
        try { await pendingTerminations.ConfigureAwait(false); }
        catch (Exception error) { terminationFailure = error; }
        Task retirement;
        lock (this.frameApplicationLock) retirement = this.BeginDisposeLocked();
        try { await retirement.ConfigureAwait(false); }
        catch (Exception error) when (terminationFailure is not null)
        {
            throw new AggregateException("Termination and model retirement failed.", terminationFailure, error);
        }
        if (terminationFailure is not null) ExceptionDispatchInfo.Capture(terminationFailure).Throw();
    }

    private Task BeginDisposeLocked()
    {
        this.disposed = true;
        this.recoveryCapacity.Dispose();
        if (!this.client.HasToolBodyGrant) this.client.StopCanonicalRecoveryCarrierWaits();
        var pendingPresentation = this.presentationSource?.DisposeAsync().AsTask() ?? Task.CompletedTask;
        this.lifetimeCancellation.Cancel();
        this.SetConnected(false);
        this.inputQueues.StopAccepting(new ObjectDisposedException(nameof(RemoteAgentChat)));
        this.client.ApplyProjectionAsync = null;
        this.client.UnexpectedlyDisconnected -= this.OnUnexpectedlyDisconnected;
        return this.DisposeCoreAsync(this.frameApplication, this.reconnectAfterLoss, pendingPresentation);
    }

    private async Task DisposeCoreAsync(Task pendingFrameApplication, Task pendingReconnect, Task pendingPresentation)
    {
        Exception? primaryFailure = null;
        try
        {
            await pendingReconnect.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            primaryFailure = exception;
        }

        try
        {
            await pendingPresentation.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            primaryFailure = primaryFailure is null
                ? exception
                : new AggregateException(primaryFailure, exception);
        }

        try
        {
            await this.toolBodyModelOwner.DisposeAsync().ConfigureAwait(false);
            await this.client.RetireToolBodiesAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            primaryFailure = primaryFailure is null
                ? exception
                : new AggregateException(primaryFailure, exception);
        }

        try
        {
            this.client.StopCanonicalRecoveryCarrierWaits();
            await this.client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            primaryFailure = primaryFailure is null
                ? exception
                : new AggregateException(primaryFailure, exception);
        }

        try
        {
            await this.inputQueues.DrainAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            primaryFailure ??= exception;
        }

        try
        {
            await pendingFrameApplication.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            primaryFailure ??= exception;
        }
        finally
        {
            this.lifetimeCancellation.Dispose();
        }

        if (primaryFailure is not null) ExceptionDispatchInfo.Capture(primaryFailure).Throw();
    }

    internal sealed record PreparedFrame(
        AgentSessionServerEvent Event,
        AgentChatHistoryItem[] History,
        RemoteRunningItemState[] Running,
        RunningDeltaEnvelope? Delta = null,
        Guid? AdmittedAttachmentGeneration = null,
        Task? AdmittedMainLoss = null);

    internal static PreparedFrame PrepareFrame(AgentSessionServerFrame frame)
    {
        var value = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame);
        AgentChatHistoryItem[] history = value switch
        {
            SessionSnapshotEvent e => e.Snapshot.History.Select(Deserialize<AgentChatHistoryItem>).ToArray(),
            HistoryAppendedEvent e => [Deserialize<AgentChatHistoryItem>(e.Item)],
            StreamingStartedEvent e => (e.Items ?? [e.Item]).Select(Deserialize<AgentChatHistoryItem>).ToArray(),
            StreamingUpdatedEvent e => DeserializeStreamingItems(e.Update).ToArray(),
            StreamingCompletedEvent e => (e.Items ?? [e.Item])
                .Select(Deserialize<AgentChatHistoryItem>).ToArray(),
            _ => [],
        };
        var snapshot = value switch
        {
            SessionSnapshotEvent session => session.Snapshot,
            _ => null,
        };
        return new(value, history,
            snapshot?.RunningItems.Select(Deserialize<RemoteRunningItemState>).ToArray() ?? [],
            value is StreamingDeltaEvent delta ? delta.Decode() : null);
    }

    private async ValueTask OnFrameReceivedAsync(AgentSessionServerFrame frame)
    {
        var attachmentGeneration = this.client.CanonicalAttachmentGeneration;
        Task mainLoss;
        CancellationToken lifetime;
        lock (this.frameApplicationLock)
        {
            if (this.disposed) return;
            mainLoss = this.reconnectLoss.Task;
            lifetime = this.lifetimeCancellation.Token;
        }
        var payloadBytes = Encoding.UTF8.GetByteCount(frame.Payload.GetRawText());
        var retainedBytes = Encoding.UTF8.GetByteCount(AgentSessionProtocolCodec.SerializeFrame(frame).GetRawText());
        var units = (int)Math.Clamp((retainedBytes + 65535L) / 65536, 1, 64);
        var acquired = 0;
        IDisposable? ownership = null;
        var ended = this.client.MainCarrierEnded;
        using var admissionCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        try
        {
            if (this.BeforeFrameAdmissionAsync is { } beforeAdmission)
                await beforeAdmission(frame, admissionCancellation.Token).ConfigureAwait(false);
            // At most 64 small frames / 4 MiB are admitted. An oversized snapshot exclusively
            // owns the budget. The single receive worker captures and decodes in wire order.
            for (; acquired < units; acquired++)
            {
                var admission = this.frameCapacity.WaitAsync(admissionCancellation.Token);
                if (!admission.IsCompleted) this.FrameAdmissionBackpressureObserved?.Invoke(admission);
                if (!admission.IsCompleted && ended is not null &&
                    await Task.WhenAny(admission, ended).ConfigureAwait(false) == ended)
                {
                    await admissionCancellation.CancelAsync().ConfigureAwait(false);
                    try
                    {
                        await admission.ConfigureAwait(false);
                        this.frameCapacity.Release();
                    }
                    catch (OperationCanceledException) when (admissionCancellation.IsCancellationRequested) { }
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(
                        await ended.ConfigureAwait(false) ?? new EndOfStreamException("MAIN ended during frame admission.")).Throw();
                }
                await admission.ConfigureAwait(false);
            }
            this.LargestFrameEnvelopeBytes = Math.Max(this.LargestFrameEnvelopeBytes, retainedBytes - payloadBytes);
            ownership = this.frameOwnership.Rent(1, retainedBytes);
            var prepared = PrepareFrame(frame) with
            {
                AdmittedAttachmentGeneration = attachmentGeneration,
                AdmittedMainLoss = mainLoss,
            };
            lock (this.frameApplicationLock)
            {
                if (this.disposed)
                {
                    this.frameCapacity.Release(acquired);
                    ownership.Dispose();
                    return;
                }
                var preceding = this.frameApplication;
                if (prepared.Event is SessionSnapshotEvent && preceding.IsFaulted)
                    preceding = Task.CompletedTask;
                else if (preceding.IsFaulted)
                    // IsFaulted guarantees completion: this cannot block under the lock and
                    // only rethrows the original failure before admitting another delta.
                    preceding.GetAwaiter().GetResult();
                var dispatchIdentity = this.client.FaultObservations is not null ? new object() : null;
                this.frameApplication = this.ApplyAdmittedFrameAsync(
                    preceding, frame, prepared, units, this.client.ActiveObservedFrame, dispatchIdentity, ownership);
                ownership = null;
                if (dispatchIdentity is not null)
                    this.client.ApplicationReceiptObservations?.Enqueue(new(dispatchIdentity, this.frameApplication,
                        frame.Type, frame.Sequence));
                acquired = 0;
            }
        }
        catch (OperationCanceledException error) when (this.disposed && lifetime.IsCancellationRequested &&
            error.CancellationToken == admissionCancellation.Token)
        {
            ownership?.Dispose();
            if (acquired > 0) this.frameCapacity.Release(acquired);
        }
        catch (Exception error)
        {
            ownership?.Dispose();
            if (acquired > 0) this.frameCapacity.Release(acquired);
            if (frame.Type == "session-terminal") this.terminalApplied.TrySetException(error);
            this.initialized.TrySetException(error);
            throw;
        }
    }

    private async Task ApplyAdmittedFrameAsync(Task preceding, AgentSessionServerFrame frame, PreparedFrame prepared, int units,
        RemoteSessionFrameContext? observation, object? dispatchIdentity, IDisposable ownership)
    {
        try
        {
            await preceding.ConfigureAwait(false);
            if (prepared.Event is SessionSnapshotEvent { DisplayHistory.ResumeThrough: not null })
                await this.RetireCanonicalRecoveryAsync().ConfigureAwait(false);
            await this.WaitForFrameProjectionTurnAsync(prepared).ConfigureAwait(false);
            if (this.presentationSource is { } source)
                await source.WaitForCapacityAsync().WaitAsync(this.lifetimeCancellation.Token).ConfigureAwait(false);
            var capacity = Task.CompletedTask;
            await Task.Factory.StartNew(async () =>
            {
                if (this.disposed) return;
                await this.WaitForFrameProjectionTurnAsync(prepared);
                if (this.disposed) return;
                this.ApplyFrame(frame, prepared);
                capacity = this.WaitForFrameProjectionTurnAsync(prepared);
            }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, this.foregroundScheduler)
                .Unwrap().ConfigureAwait(false);
            await capacity.WaitAsync(this.lifetimeCancellation.Token).ConfigureAwait(false);
            if (prepared.Event is SessionTerminalEvent) this.terminalApplied.TrySetResult();
        }
        catch (OperationCanceledException) when (this.disposed && this.lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (prepared.Event is SessionTerminalEvent) this.terminalApplied.TrySetException(error);
            this.client.FaultObservations?.Enqueue(new(
                "chat-async-projection", error, this, this.lifetimeCancellation.Token,
                this.lifetimeCancellation.IsCancellationRequested, observation,
                DispatchIdentity: dispatchIdentity));
            System.Diagnostics.Trace.TraceError($"Remote history projection failed: {error}");
            this.initialized.TrySetException(error);
            throw;
        }
        finally { ownership.Dispose(); this.frameCapacity.Release(units); }
    }

    private async Task WaitForFrameProjectionTurnAsync(PreparedFrame prepared)
    {
        var lost = prepared.AdmittedMainLoss?.IsCompleted == true;
        var replacement = prepared.Event is SessionSnapshotEvent { DisplayHistory.ResumeThrough: not null };
        var recovery = this.presentationSource?.Recovery;
        Func<Task>? excluded = null;
        if (this.canonicalRecoveryRetired && (lost || replacement))
        {
            await this.RetireCanonicalRecoveryAsync().ConfigureAwait(false);
            excluded = this.recoveryCapacityObserver;
        }
        try
        {
            await this.History.WaitForProjectionTurnAsync(this.lifetimeCancellation.Token, excluded)
                .ConfigureAwait(false);
        }
        catch (CanonicalRecoveryInterruptedException error) when (prepared.AdmittedMainLoss?.IsCompleted == true &&
            recovery?.Exception?.InnerException == error)
        {
            // Transfer only this lost carrier's already-admitted budget after actual
            // retirement. Downstream/native barriers and the covering cut still apply.
            await this.RetireCanonicalRecoveryAsync().ConfigureAwait(false);
            await this.History.WaitForProjectionTurnAsync(
                this.lifetimeCancellation.Token, this.recoveryCapacityObserver).ConfigureAwait(false);
        }
    }

    private void OnUnexpectedlyDisconnected(object? sender, EventArgs e)
    {
        TaskCompletionSource? start = null;
        lock (this.frameApplicationLock)
        {
            this.SetConnected(false);
            var lost = this.reconnectLoss;
            this.reconnectLoss = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lost.TrySetResult();
            this.reconnectRequested = true;
            if (!this.disposed && !this.detached && this.reconnectAfterLossOwner is null)
            {
                start = this.reconnectAfterLossOwner = new(TaskCreationOptions.RunContinuationsAsynchronously);
                this.reconnectAfterLoss = start.Task;
            }
        }
        // Publish the one owned completion before starting; losses coalesce without spawning waiters.
        if (start is not null) _ = this.CompleteReconnectAfterLossAsync(start);
    }

    private async Task CompleteReconnectAfterLossAsync(TaskCompletionSource owner)
    {
        try
        {
            while (true)
            {
                lock (this.frameApplicationLock) this.reconnectRequested = false;
                await this.ReconnectAfterLossAsync(this.lifetimeCancellation.Token).ConfigureAwait(false);
                lock (this.frameApplicationLock)
                {
                    if (this.reconnectRequested && !this.disposed && !this.detached) continue;
                    this.reconnectAfterLossOwner = null;
                    owner.TrySetResult();
                    return;
                }
            }
        }
        catch (Exception error)
        {
            lock (this.frameApplicationLock)
            {
                this.reconnectAfterLossOwner = null;
                owner.TrySetException(error);
            }
        }
    }

    internal async Task ReconnectNowAsync(CancellationToken ct = default)
    {
        this.ThrowIfDisposed();
        var retirement = this.RetireCanonicalRecoveryAsync();
        while (true)
        {
            if (retirement.IsCompleted)
            {
                await retirement.ConfigureAwait(false);
                retirement = this.RetireCanonicalRecoveryAsync();
            }
            Task lost;
            lock (this.frameApplicationLock)
            {
                this.reconnectRequested = false;
                lost = this.reconnectLoss.Task;
            }
            await this.client.ReconnectAsync(ct).ConfigureAwait(false);
            if (await Task.WhenAny(retirement, lost).WaitAsync(ct).ConfigureAwait(false) == lost) continue;
            await retirement.WaitAsync(ct).ConfigureAwait(false);
            Task projection;
            lock (this.frameApplicationLock) projection = this.frameApplication;
            // A replacement may itself be lost while old owners or projection capacity drain.
            // Retain those tasks, but do not make admission of the next carrier depend on them.
            if (await Task.WhenAny(projection, lost).WaitAsync(ct).ConfigureAwait(false) == lost) continue;
            await projection.WaitAsync(ct).ConfigureAwait(false);
            var connected = await Task.Factory.StartNew(() =>
            {
                lock (this.frameApplicationLock)
                {
                    if (this.disposed || this.detached || lost.IsCompleted) return false;
                    this.SetConnected(true);
                    return true;
                }
            }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, this.foregroundScheduler).ConfigureAwait(false);
            if (connected) return;
            ct.ThrowIfCancellationRequested();
            this.ThrowIfDisposed();
            if (this.detached) throw new InvalidOperationException("The session is detached.");
        }
    }

    private async Task ReconnectAfterLossAsync(CancellationToken ct)
    {
        if (this.client.HasRestartHandoff || this.client.HasDurableRestartAuthority)
        {
            try
            {
                var state = await this.ObserveRestartAsync(ct).ConfigureAwait(false);
                if (state == AgentSessionOwnerRestartState.Blocked)
                    return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (RemoteAgentSessionException error) when (error.Code is "unauthorized" or "runtime-changed") { return; }
            catch (RemoteAgentSessionException) { }
            catch (RemoteAgentProtocolException) { }
            catch (IOException) { }
            catch (System.Net.WebSockets.WebSocketException) { }
            catch (NotSupportedException) { }
        }
        foreach (var delay in new[] { 250, 500, 1000, 1000, 1000, 1000 })
        {
            if (this.disposed || this.detached) return;
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(delay), this.client.TimeProvider, ct)
                    .ConfigureAwait(false);
                await this.ReconnectNowAsync(ct).ConfigureAwait(false);
                return;
            }

            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (InvalidOperationException)
            {
                return;
            }
            catch (RemoteAgentSessionException error)
                when (error.Code is "not-found" or "runtime-changed" or "unauthorized" or "invalid-request")
            {
                if (error.Code is "not-found" or "invalid-request")
                {
                    try
                    {
                        if (await this.ObserveRestartAsync(ct).ConfigureAwait(false) == AgentSessionOwnerRestartState.Succeeded)
                            await this.ReconnectNowAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                }
                return;
            }
            catch when (!this.disposed && !this.detached) { }
        }
    }

    private Task<AgentSessionOwnerRestartState?> ObserveRestartAsync(CancellationToken ct)
        => this.client.ObserveRestartAsync(result => this.QueueForeground(() =>
        {
            if (result.State is AgentSessionOwnerRestartState.Stopped or AgentSessionOwnerRestartState.Blocked)
                this.ApplyRestartStopped(result.Message ?? "Restart stopped. Reconcile this operation before retrying.");
        }), ct);

    private void ApplyRestartStopped(string message)
    {
        this.IsBusy = false;
        this.isTerminal = true;
        this.History.Add(new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.DiagnosticChatRole,
            Timestamp = this.client.TimeProvider.GetUtcNow(),
            Contents = [new Microsoft.Extensions.AI.TextContent(message)],
        });
        this.SetConnected(false);
        this.RuntimeStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private AgentChatHistoryPromotion ResolvePromotion(RemoteHistoryPromotion promotion, AgentChatHistoryItem item)
    {
        if (!this.runningById.TryGetValue(promotion.RunId, out var owner))
            throw new RemoteAgentProtocolException("A promotion referenced an unknown source owner.");
        if (promotion.Revision > owner.OwnedItems.Revision ||
            !owner.OwnedItems.TryCaptureTokens(promotion.Tokens.Message, out var current) ||
            current!.LastContent != promotion.Tokens.LastContent ||
            !current.Contents.SequenceEqual(promotion.Tokens.Contents) ||
            current.Contents.Count != item.Contents.Count)
            throw new RemoteAgentProtocolException("A promotion requires its authoritative source occurrence.");
        if (owner.OwnedItems.TryCaptureTokens(promotion.Tokens.Message, out _))
        {
            var tokens = owner.OwnedItems.CaptureTokens();
            var sourceIndex = tokens.ToList().FindIndex(token => token.Message == promotion.Tokens.Message);
            if (sourceIndex >= 0)
                for (var index = 0; index < item.Contents.Count; index++)
                    AgentLiveToolBody.Transfer(owner.Items[sourceIndex].Contents[index], item.Contents[index],
                        AgentDisplayHistorySerialization.LazyPayloadReference(item.Contents[index]));
        }
        return new AgentChatHistoryPromotion(owner, promotion.Revision, promotion.Tokens).Capture();
    }

    private AgentChatHistoryPromotion? ResolveReplayPromotion(
        AgentCanonicalHistoryPromotion promotion, AgentChatHistoryItem item)
    {
        var id = promotion.OwnerId.ToString("N");
        var owner = this.recoveryOwners.GetValueOrDefault(id) ?? this.runningById.GetValueOrDefault(id);
        if (owner is null) return null;
        var tokens = new RunningMessageTokens(new(promotion.MessageOccurrence),
            promotion.ContentOccurrences.Select(value => new ContentOccurrence(value)).ToArray(), promotion.LastContent);
        owner.OwnedItems.RestoreCanonicalOccurrence(item, tokens, promotion.OwnerRevision);
        return new AgentChatHistoryPromotion(owner, promotion.OwnerRevision, tokens).Capture();
    }

    private Task DispatchCanonicalReplayAsync(Action action)
        => Task.Factory.StartNew(() =>
        {
            this.lifetimeCancellation.Token.ThrowIfCancellationRequested();
            action();
        }, this.lifetimeCancellation.Token, TaskCreationOptions.DenyChildAttach, this.foregroundScheduler);

    internal Task DrainCanonicalRecoveryAsync() => this.canonicalRecovery;
    internal Task DrainReconnectAsync()
    {
        lock (this.frameApplicationLock) return this.reconnectAfterLoss;
    }

    internal Task DrainAdmittedFramesAsync()
    {
        lock (this.frameApplicationLock) return this.frameApplication;
    }

    private async Task RetireCanonicalRecoveryAsync()
    {
        Task recovery;
        IDisposable? bodyReferences;
        Func<Task>? retire;
        lock (this.frameApplicationLock)
        {
            recovery = this.canonicalRecovery;
            bodyReferences = this.canonicalBodyReferences;
            retire = this.canonicalRecoveryRetirement;
        }
        if (retire is not null) await retire().ConfigureAwait(false);
        else if (this.presentationSource is { } source)
            await source.RetireRecoveryAsync().ConfigureAwait(false);
        try { await recovery.ConfigureAwait(false); }
        catch (CanonicalRecoveryInterruptedException) { }
        bodyReferences?.Dispose();
    }

    private IDisposable? canonicalBodyReferences;
    private Func<Task>? canonicalRecoveryRetirement;

    private async Task FinishCanonicalRecoveryAsync(Task recovery, IDisposable bodyReferences, long snapshotSequence)
    {
        try { await recovery.ConfigureAwait(false); }
        catch (CanonicalRecoveryInterruptedException)
        {
            await this.ObservePresentationAsync(() => this.canonicalRecoveryRetired = true).ConfigureAwait(false);
            throw;
        }
        await this.ApplyRecoveryTurnAsync(() =>
        {
            using (AgentChatProjectionBatch.Begin())
            {
                foreach (var state in this.recoveryRunningSnapshot ?? [])
                    if (this.runningById.TryGetValue(state.RunId, out var owner))
                        owner.OwnedItems.RestoreBaseline(state.Items, state.Tokens, state.Revision);
                this.recoveryRunningSnapshot = null;
            }
            if (this.client.HasToolBodyGrant) this.ObserveToolBodySnapshot(snapshotSequence);
        }).ConfigureAwait(false);
        var finished = false;
        var appliedSequence = snapshotSequence;
        while (!finished)
        {
            await this.ApplyRecoveryTurnAsync(() =>
            {
                if (this.recoveryFrames.TryPeek(out var next))
                {
                    // Retain ingress ownership until this original frame has entered its
                    // own capacity-checked projection turn, not one backlog-sized batch.
                    this.ApplyFrame(next.Frame, next.Prepared, replayingCanonical: true);
                    appliedSequence = next.Frame.Sequence;
                    this.recoveryFrames.Dequeue();
                    this.recoveryFrameBytes -= next.Bytes;
                    next.Ownership.Dispose();
                    return;
                }
                using (AgentChatProjectionBatch.Begin())
                {
                    this.recoveringCanonical = false;
                    var active = this.runningById.Values.ToHashSet(ReferenceEqualityComparer.Instance);
                    foreach (var owner in this.RunningItems.Where(owner => !active.Contains(owner)).ToArray())
                        this.RunningItems.Remove(owner);
                    this.recoveryOwners.Clear();
                }
                if (this.client.HasToolBodyGrant) this.ObserveToolBodySnapshot(appliedSequence);
                bodyReferences.Dispose();
                finished = true;
            }).ConfigureAwait(false);
        }
    }

    private Task ApplyRecoveryTurnAsync(Action apply)
        => Task.Factory.StartNew(async () =>
        {
            // Only the ingress budget being drained is excluded. Every downstream
            // projection consumer still admits each turn on the foreground owner.
            while (true)
            {
                await this.History.WaitForProjectionTurnAsync(this.lifetimeCancellation.Token,
                    this.recoveryCapacityObserver);
                var capacity = this.presentationSource?.WaitForCapacityAsync() ?? Task.CompletedTask;
                if (capacity.IsCompletedSuccessfully) break;
                await capacity.WaitAsync(this.lifetimeCancellation.Token);
            }
            this.lifetimeCancellation.Token.ThrowIfCancellationRequested();
            apply();
        }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, this.foregroundScheduler).Unwrap();

    private void ApplyFrame(AgentSessionServerFrame frame, PreparedFrame prepared, bool replayingCanonical = false)
    {
        if (this.disposed) return;
        if (!replayingCanonical && this.recoveringCanonical && prepared.Event is
            StreamingStartedEvent or StreamingUpdatedEvent or StreamingDeltaEvent or StreamingCompletedEvent or DisplayHistoryChangedEvent)
        {
            var bytes = System.Text.Encoding.UTF8.GetByteCount(
                AgentSessionProtocolCodec.SerializeFrame(frame).GetRawText());
            this.recoveryFrames.Enqueue((frame, prepared, bytes, this.recoveryOwnership.Rent(1, bytes)));
            this.recoveryFrameBytes += bytes;
            return;
        }
        if (frame.ToolBodyGrant is { } admittedBody &&
            prepared.AdmittedMainLoss?.IsCompleted != true &&
            (prepared.AdmittedAttachmentGeneration is null ||
                prepared.AdmittedAttachmentGeneration == this.client.CanonicalAttachmentGeneration))
            this.client.ToolBodies.Bind(admittedBody, frame.RuntimeEpoch, prepared.AdmittedMainLoss);
        IDisposable? snapshotReferences = null;
        try
        {
            if (prepared.Event is SessionSnapshotEvent { ToolBodies: { } snapshotGrant } &&
                prepared.AdmittedMainLoss?.IsCompleted != true)
                this.client.ToolBodies.Bind(snapshotGrant, frame.RuntimeEpoch, prepared.AdmittedMainLoss);
            if (frame.LiveToolBodies is { Length: > 0 } deliveries)
                this.client.ToolBodies.ReceiveLiveBodies(deliveries);
            foreach (var content in prepared.History.Concat(prepared.Running.SelectMany(state => state.Items))
                .SelectMany(item => item.Contents))
                this.client.ToolBodies.BindLiveBody(content);
            if (prepared.Delta is { } liveDelta)
                foreach (var change in liveDelta.Changes)
                {
                    foreach (var content in change.Item?.Contents ?? [])
                        this.client.ToolBodies.BindLiveBody(content);
                    foreach (var content in change.Contents)
                        if (content.OwnedValue is { } value) this.client.ToolBodies.BindLiveBody(value);
                }
            this.ApplyProjectedFrame(frame, prepared, out snapshotReferences);
            if (this.client.HasToolBodyGrant)
                this.ObserveToolBodyPublication(frame, prepared);
        }
        finally { snapshotReferences?.Dispose(); }
    }

    private readonly Dictionary<string, HashSet<AgentDisplayToolPayloadReference>> runningBodyReferences = [];
    private HashSet<AgentDisplayToolPayloadReference> historyBodyReferences = [];

    private static HashSet<AgentDisplayToolPayloadReference> CaptureBodyReferences(IEnumerable<AgentChatHistoryItem> items)
        => items.SelectMany(item => item.Contents).Select(AgentDisplayHistorySerialization.LazyPayloadReference)
            .OfType<AgentDisplayToolPayloadReference>().Where(reference => reference.OriginId is not null).ToHashSet();

    private void ObserveToolBodyPublication(AgentSessionServerFrame frame, PreparedFrame prepared)
    {
        if (prepared.Event is SessionSnapshotEvent)
        {
            this.ObserveToolBodySnapshot(frame.Sequence);
            return;
        }
        if (prepared.Event is HistoryAppendedEvent or StreamingCompletedEvent)
        {
            var appended = CaptureBodyReferences(prepared.History);
            this.historyBodyReferences.UnionWith(appended);
            this.client.ToolBodies.ObserveModelPublication(appended, frame.Sequence, []);
        }
        var runId = prepared.Event switch
        {
            StreamingStartedEvent value => value.RunId,
            StreamingUpdatedEvent value => value.RunId,
            StreamingDeltaEvent value => value.RunId,
            StreamingCompletedEvent value => value.RunId,
            _ => null,
        };
        if (runId is not null)
        {
            var current = this.runningById.TryGetValue(runId, out var owner)
                ? CaptureBodyReferences(owner.Items) : [];
            var previous = this.runningBodyReferences.GetValueOrDefault(runId) ?? [];
            this.client.ToolBodies.ObserveModelPublication(current, frame.Sequence,
                previous.Except(current).Except(this.historyBodyReferences));
            if (owner is null) this.runningBodyReferences.Remove(runId);
            else this.runningBodyReferences[runId] = current;
        }
        else if (prepared.Event is SessionTerminalEvent)
        {
            this.client.ToolBodies.ObserveModelPublication([], frame.Sequence,
                this.runningBodyReferences.Values.SelectMany(value => value).Except(this.historyBodyReferences));
            this.runningBodyReferences.Clear();
        }
    }

    private void ObserveToolBodySnapshot(long sequence)
    {
        this.runningBodyReferences.Clear();
        foreach (var (id, owner) in this.runningById)
            this.runningBodyReferences.Add(id, CaptureBodyReferences(owner.Items));
        this.historyBodyReferences = CaptureBodyReferences(this.History);
        this.client.ToolBodies.ObserveModelPublication(
            this.historyBodyReferences.Concat(this.runningBodyReferences.Values.SelectMany(value => value)), sequence);
    }

    private void ApplyProjectedFrame(AgentSessionServerFrame frame, PreparedFrame prepared,
        out IDisposable? snapshotReferences)
    {
        snapshotReferences = null;
        using var batch = AgentChatProjectionBatch.Begin();
        switch (prepared.Event)
        {
            case SessionRestartStoppedEvent stopped:
                this.ApplyRestartStopped(stopped.Message);
                break;
            case SessionSnapshotEvent e:
                // A later admitted MAIN supersedes this private binding before projection drains.
                if (prepared.AdmittedMainLoss?.IsCompleted == true ||
                    prepared.AdmittedAttachmentGeneration is { } generation &&
                        generation != this.client.CanonicalAttachmentGeneration ||
                    e.DisplayHistory is { } superseded &&
                        superseded.AttachmentToken != this.client.AttachmentToken) break;
                var canonicalResume = e.DisplayHistory?.ResumeThrough is not null && this.presentationSource is not null;
                snapshotReferences = this.client.ToolBodies.RetainRecoveryReferences();
                if (e.ToolBodies is { } bodyGrant)
                    this.client.ToolBodies.Bind(bodyGrant, frame.RuntimeEpoch, prepared.AdmittedMainLoss);
                if (canonicalResume)
                {
                    if (this.recoveringCanonical && !this.canonicalRecoveryRetired)
                        throw new RemoteAgentProtocolException("A canonical replacement overtook an unfinished recovery.");
                    if (this.canonicalRecoveryRetired)
                    {
                        foreach (var buffered in this.recoveryFrames)
                            if (buffered.Frame.RuntimeEpoch == frame.RuntimeEpoch && buffered.Frame.Sequence > frame.Sequence)
                                throw new RemoteAgentProtocolException("A replacement snapshot did not cover retired attachment frames.");
                        foreach (var buffered in this.recoveryFrames) buffered.Ownership.Dispose();
                        this.recoveryFrames.Clear();
                        this.recoveryFrameBytes = 0;
                    }
                    this.canonicalRecoveryRetired = false;
                    this.recoveringCanonical = true;
                    foreach (var pair in this.runningById)
                        if (!this.recoveryOwners.TryAdd(pair.Key, pair.Value) &&
                            !ReferenceEquals(this.recoveryOwners[pair.Key], pair.Value))
                            throw new RemoteAgentProtocolException("Canonical recovery replaced a retained source owner.");
                    this.recoveryRunningSnapshot = prepared.Running;
                }
                var acknowledgesReplacement = this.appliedRuntimeEpoch is { } previousEpoch
                    && previousEpoch != frame.RuntimeEpoch;
                if (this.appliedRuntimeEpoch != frame.RuntimeEpoch)
                    this.boundedHistoryUnavailable = this.appliedRuntimeEpoch is null &&
                        this.initiallyRequestedBoundedHistory && !e.BoundedHistory && e.DisplayHistory is null;
                this.ApplySnapshot(e.Snapshot, prepared.History, prepared.Running, frame.RuntimeEpoch,
                    preserveRunning: (e.BoundedHistory || this.presentationSource is not null) &&
                        (this.appliedRuntimeEpoch == frame.RuntimeEpoch || canonicalResume),
                    preserveHistory: e.BoundedHistory);
                if (!e.BoundedHistory) this.runtimeHistoryApplied.TrySetResult();
                if (e.DisplayHistory is { } binding && binding.AttachmentToken == this.client.AttachmentToken)
                {
                    this.boundedHistoryUnavailable = false;
                    if (this.presentationSource is { } previous) previous.Bind(binding);
                    else this.presentationSource = new(this.client, binding, this.ResolvePromotion,
                        this.ResolveReplayPromotion, this.DispatchCanonicalReplayAsync);
                    if (canonicalResume)
                    {
                        var bodyReferences = snapshotReferences;
                        snapshotReferences = null;
                        lock (this.frameApplicationLock)
                        {
                            this.canonicalBodyReferences = bodyReferences;
                            this.canonicalRecoveryRetirement = this.presentationSource.CaptureRecoveryRetirement();
                            this.canonicalRecovery = this.FinishCanonicalRecoveryAsync(
                                this.presentationSource.Recovery, bodyReferences, frame.Sequence);
                        }
                        ProjectionCompletion.ObserveFault(this.canonicalRecovery);
                    }
                    this.PresentationAvailable?.Invoke(this);
                    this.presentationApplied.TrySetResult();
                }
                this.appliedRuntimeEpoch = frame.RuntimeEpoch;
                this.SetConnected(true);
                var initializingObserver = this.initializingObserver;
                this.initializingObserver = null;
                initializingObserver?.Invoke(this);
                this.initialized.TrySetResult();
                if (acknowledgesReplacement)
                    _ = this.AcknowledgeRestartProjectionAsync();
                break;
            case HistoryAppendedEvent e:
                var item = prepared.History[0];
                if (e.Promotion is { } prefix)
                    this.History.AddPromoted([item], [this.ResolvePromotion(prefix, item)]);
                else this.History.Add(item);
                this.TurnCompleted?.Invoke(this, item);
                break;
            case DisplayHistoryChangedEvent e:
                if (e.AttachmentToken == this.client.AttachmentToken &&
                    this.presentationSource is { } presentation &&
                    e.SnapshotId == presentation.Snapshot.SnapshotId)
                {
                    var rows = e.Rows.Select(row =>
                        RemoteAgentChatPresentationSource.Decode(row, this.ResolvePromotion)).ToArray();
                    presentation.Accept(new(rows, e.Action, e.OldIndex, e.NewIndex, e.OldCount,
                        Before: e.Before, After: e.After));
                }
                break;
            case DisplayHistoryFailedEvent e:
                if (e.AttachmentToken == this.client.AttachmentToken &&
                    this.presentationSource is { } failed && failed.Snapshot.SnapshotId == e.SnapshotId)
                    failed.Fail(new RemoteAgentProtocolException(
                        $"Canonical history publication failed ({e.FailureType})."));
                break;
            case ExecutionActivityChangedEvent e:
                this.executionActivity.Apply(e.Activity);
                break;
            case UsageChangedEvent e:
                ProtocolValueValidator.Validate(e.Usage);
                this.usage = e.Usage;
                this.UsageChanged?.Invoke(this, EventArgs.Empty);
                break;
            case AgentInformationChangedEvent e:
                ProtocolValueValidator.Validate(e.Information);
                this.information = CloneInformation(e.Information);
                this.InformationChanged?.Invoke(this, EventArgs.Empty);
                break;
            case QueueChangedEvent e:
                this.inputQueues.ApplyDelta(e);
                break;
            case StreamingStartedEvent e:
                var running = CreateRunningOwner(e.RunId);
                running.AssistantRunId = prepared.History.FirstOrDefault(item => item.AssistantRunId is not null)?.AssistantRunId;
                running.OwnedItems.RestoreBaseline(prepared.History, e.Tokens, e.Revision);
                this.runningById.Add(e.RunId, running);
                this.RunningItems.Add(running);
                break;
            case StreamingUpdatedEvent e:
                if (!this.runningById.TryGetValue(e.RunId, out var updated))
                    throw new RemoteAgentProtocolException("A streaming update referenced an unknown run.");
                var updates = prepared.History;
                updated.AssistantRunId ??= updates.FirstOrDefault(item => item.AssistantRunId is not null)?.AssistantRunId;
                updated.OwnedItems.RestoreBaseline(updates, e.Tokens, e.Revision);
                break;
            case StreamingDeltaEvent e:
                if (!this.runningById.TryGetValue(e.RunId, out var deltaOwner))
                    throw new RemoteAgentProtocolException("A streaming delta referenced an unknown run.");
                deltaOwner.AssistantRunId ??= prepared.Delta!.Changes.Select(change => change.Item?.AssistantRunId)
                    .FirstOrDefault(id => id is not null);
                new AgentRunningItems(this.RunningItems).ApplyDeltas(deltaOwner, prepared.Delta!);
                break;
            case StreamingCompletedEvent e:
                if (!this.runningById.TryGetValue(e.RunId, out var completed))
                    throw new RemoteAgentProtocolException("A streaming completion referenced an unknown run.");
                if (e.Promotions is { } promotions)
                {
                    var tickets = promotions.Select((promotion, index) => promotion is null ? null :
                        this.ResolvePromotion(promotion, prepared.History[index])).ToArray();
                    this.History.AddPromoted(prepared.History, tickets);
                }
                else this.History.AddRange(prepared.History);
                foreach (var completedItem in prepared.History)
                {
                    this.TurnCompleted?.Invoke(this, completedItem);
                }
                this.runningById.Remove(e.RunId);
                this.RunningItems.Remove(completed);
                break;
            case SessionRestartCapabilityChangedEvent:
                this.RuntimeStateChanged?.Invoke(this, EventArgs.Empty);
                break;
            case BusyChangedEvent e:
                this.IsBusy = e.IsBusy;
                this.RuntimeStateChanged?.Invoke(this, EventArgs.Empty);
                break;
            case ToolsSnapshotEvent e:
                this.ReplaceTools(e.Tools);
                break;
            case ToolsChangedEvent e:
                this.ReplaceTools(e.Tools);
                break;
            case SubagentsSnapshotEvent e:
                this.ReplaceSubagents(e.Subagents);
                break;
            case SubagentsChangedEvent e:
                this.ReplaceSubagents(e.Subagents);
                break;
            case ModalRaisedEvent e:
                this.modals.Add(e.Modal);
                break;
            case ModalUpdatedEvent e:
                var index = this.modals.ToList().FindIndex(m => m.Id == e.Modal.Id);
                if (index >= 0) this.modals[index] = e.Modal;
                else this.modals.Add(e.Modal);
                break;
            case ModalDismissedEvent e:
                var modal = this.modals.FirstOrDefault(m => m.Id == e.ModalId);
                if (modal is not null) this.modals.Remove(modal);
                break;
            case SessionRetentionChangedEvent e:
                if (e.ViewerCount < 0) throw new RemoteAgentProtocolException("Viewer count cannot be negative.");
                this.ContinueInBackground = e.ContinueInBackground;
                this.ViewerCount = e.ViewerCount;
                this.RetentionChanged?.Invoke(this, EventArgs.Empty);
                break;
            case SessionTerminalEvent:
                this.IsBusy = false;
                this.RunningItems.Clear();
                this.runningById.Clear();
                this.modals.Clear();
                this.isTerminal = true;
                this.RuntimeStateChanged?.Invoke(this, EventArgs.Empty);
                this.inputQueues.StopAccepting(
                    new RemoteAgentProtocolException("The remote session is terminal."));
                break;
        }
    }

    private async Task AcknowledgeRestartProjectionAsync()
    {
        try
        {
            await this.client.AcknowledgeRestartProjectionAsync(this.lifetimeCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (this.lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            System.Diagnostics.Trace.TraceWarning("Agent session replacement projection acknowledgement failed.");
        }
    }

    private void ApplySnapshot(AgentSessionSnapshot snapshot, AgentChatHistoryItem[] history,
        RemoteRunningItemState[] runningStates, RuntimeEpoch epoch,
        bool preserveRunning = false, bool preserveHistory = false)
    {
        ProtocolValueValidator.Validate(snapshot.Information);
        ProtocolValueValidator.Validate(snapshot.Usage);
        if (snapshot.ViewerCount < 0) throw new RemoteAgentProtocolException("Viewer count cannot be negative.");
        this.information = CloneInformation(snapshot.Information);
        this.usage = snapshot.Usage;
        this.IsBusy = snapshot.IsBusy;
        if (snapshot.ExecutionActivity is { } activity) this.executionActivity.Apply(activity);
        this.isTerminal = false;
        this.ContinueInBackground = snapshot.ContinueInBackground;
        this.ViewerCount = snapshot.ViewerCount;
        if (!preserveHistory) this.History.ReplaceAll(history);
        var retained = preserveRunning
            ? new Dictionary<string, AgentChatRunningItem>(this.runningById, StringComparer.Ordinal) : [];
        this.runningById.Clear();
        var replacement = new List<AgentChatRunningItem>(runningStates.Length);
        foreach (var state in runningStates)
        {
            var running = retained.GetValueOrDefault(state.RunId) ?? CreateRunningOwner(state.RunId);
            running.AssistantRunId = state.Items.FirstOrDefault(item => item.AssistantRunId is not null)?.AssistantRunId;
            if (!this.recoveringCanonical || !retained.ContainsKey(state.RunId))
                running.OwnedItems.RestoreBaseline(state.Items, state.Tokens, state.Revision);
            this.runningById.Add(state.RunId, running);
            replacement.Add(running);
        }
        if (this.recoveringCanonical)
            foreach (var pair in retained)
                if (!this.runningById.ContainsKey(pair.Key)) replacement.Add(pair.Value);
        if (preserveRunning) this.ReconcileRunningOwners(replacement);
        else this.RunningItems.ReplaceAll(replacement.ToArray());
        this.inputQueues.ReplaceFromMain(snapshot.InputQueues, this.client.CanonicalAttachmentGeneration, epoch);
        this.ReplaceTools(snapshot.Tools);
        this.ReplaceSubagents(snapshot.Subagents);
        this.ReconcileModals(snapshot.Modals);
        this.InformationChanged?.Invoke(this, EventArgs.Empty);
        this.UsageChanged?.Invoke(this, EventArgs.Empty);
    }

    private static AgentChatRunningItem CreateRunningOwner(string runId)
        => Guid.TryParseExact(runId, "N", out var id)
            ? new() { PresentationOwnerId = id } : new();

    private void ReconcileRunningOwners(IReadOnlyList<AgentChatRunningItem> desired)
    {
        var retained = desired.ToHashSet(ReferenceEqualityComparer.Instance);
        for (var index = this.RunningItems.Count - 1; index >= 0; index--)
            if (!retained.Contains(this.RunningItems[index])) this.RunningItems.RemoveAt(index);
        for (var index = 0; index < desired.Count; index++)
        {
            if (index < this.RunningItems.Count && ReferenceEquals(this.RunningItems[index], desired[index])) continue;
            var old = this.RunningItems.IndexOf(desired[index]);
            if (old < 0) this.RunningItems.Insert(index, desired[index]);
            else this.RunningItems.Move(old, index);
        }
    }

    private void SetConnected(bool value)
    {
        if (this.isConnected == value)
        {
            return;
        }

        this.isConnected = value;
        this.RuntimeStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ReconcileModals(IReadOnlyList<AgentChatModal> desired)
    {
        for (var index = 0; index < desired.Count; index++)
        {
            var modal = desired[index];
            var currentIndex = this.modals
                .Select((value, valueIndex) => (value, valueIndex))
                .FirstOrDefault(item => string.Equals(item.value.Id, modal.Id, StringComparison.Ordinal))
                .valueIndex;
            if (currentIndex < index
                || currentIndex >= this.modals.Count
                || !string.Equals(this.modals[currentIndex].Id, modal.Id, StringComparison.Ordinal))
            {
                this.modals.Insert(index, modal);
                continue;
            }

            if (currentIndex != index)
            {
                this.modals.Move(currentIndex, index);
            }
            if (!Equals(this.modals[index], modal))
            {
                this.modals[index] = modal;
            }
        }

        while (this.modals.Count > desired.Count)
        {
            this.modals.RemoveAt(this.modals.Count - 1);
        }
    }

    private void ReplaceTools(IReadOnlyList<JsonElement> values)
    {
        this.tools.Clear();
        this.tools.AddRange(values.Select(Deserialize<AgentChatToolItem>));
        this.ToolsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ReplaceSubagents(IReadOnlyList<JsonElement> values)
    {
        var desired = values.Select(RemoteRunningSubagent.FromJson).ToArray();
        for (var index = 0; index < desired.Length; index++)
        {
            var incoming = desired[index];
            var existingIndex = -1;
            for (var search = index; search < this.subagents.Count; search++)
            {
                if (this.subagents[search].AgentId != incoming.AgentId) continue;
                existingIndex = search;
                break;
            }
            if (existingIndex < 0)
                this.subagents.Insert(index, incoming);
            else
            {
                if (existingIndex != index) this.subagents.Move(existingIndex, index);
                var current = (RemoteRunningSubagent)this.subagents[index];
                if (current.AgentSessionId != incoming.AgentSessionId)
                    this.subagents[index] = incoming;
                else
                    current.Update(incoming);
            }
        }
        while (this.subagents.Count > desired.Length)
            this.subagents.RemoveAt(this.subagents.Count - 1);
    }

    private void EnqueueLocalNote(string text, ChatRole role)
    {
        this.ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(text)) return;
        _ = this.QueueForeground(
            () => this.History.Add(new AgentChatHistoryItem
            {
                Role = role, Timestamp = DateTimeOffset.UtcNow, Contents = [new TextContent(text)],
            }));
    }

    private Task QueueForeground(Action action)
    {
        lock (this.frameApplicationLock)
        {
            if (this.disposed)
                return Task.CompletedTask;
            return this.frameApplication = this.frameApplication.ContinueWith(
                _ => action(),
                CancellationToken.None,
                TaskContinuationOptions.DenyChildAttach,
                this.foregroundScheduler);
        }
    }

    private static T Deserialize<T>(JsonElement value)
        => JsonSerializer.Deserialize<T>(value, AIJsonUtilities.DefaultOptions)
           ?? throw new RemoteAgentProtocolException($"A {typeof(T).Name} payload was null.");

    private static IReadOnlyList<AgentChatHistoryItem> DeserializeStreamingItems(JsonElement value)
        => value.ValueKind == JsonValueKind.Array
            ? Deserialize<AgentChatHistoryItem[]>(value)
            : [Deserialize<AgentChatHistoryItem>(value)];

    private static AgentInformation CloneInformation(AgentInformation value)
        => new()
        {
            AgentSessionId = value.AgentSessionId, AgentId = value.AgentId, Name = value.Name,
            DisplayName = value.DisplayName, Description = value.Description,
            AcceptsUserInput = value.AcceptsUserInput, CurrentModelId = value.CurrentModelId,
            AgentDefinition = value.AgentDefinition,
        };

    private void ThrowIfDisposed()
    {
        if (this.disposed) throw new ObjectDisposedException(nameof(RemoteAgentChat));
    }

    private sealed class RemoteInputQueues(
        RemoteAgentSessionClient client,
        Func<Action, Task> queueForeground) : IAgentInputQueues
    {
        private readonly object sync = new();
        private readonly Dictionary<string, RemoteInputQueue> queues = new(StringComparer.Ordinal);
        private readonly List<(long Revision, TaskCompletionSource Completion)> revisionWaiters = [];
        private readonly HashSet<IOwnedOperation> operations = [];
        private AgentInputQueuesSnapshot snapshot;
        private Exception? stoppedFailure;
        private bool accepting = true;
        private long streamRevision;
        private long snapshotCoverageRevision;
        private RuntimeEpoch runtimeEpoch;
        private long interactionCoverage = -1;
        private Guid? interactionGeneration;

        public AgentInputQueuesSnapshot Snapshot => this.snapshot;
        public IReadOnlyList<IAgentInputQueue> Queues => this.snapshot.Queues.Select(q => (IAgentInputQueue)this.queues[q.QueueId]).ToArray();
        public IAgentInputQueue DefaultQueue => this.Queues.Single(q => q.Snapshot.IsDefault);
        public IAgentInputQueue ImmediateQueue => this.Queues.Single(q => q.Snapshot.IsImmediate);
        public event EventHandler? Changed;

        public Task<AgentInputQueueCommandResult> CreateQueueAsync(CreateAgentInputQueueRequest request, CancellationToken ct = default)
            => this.ExecuteAsync(() => client.CreateQueueAsync(request, ct), ct);
        public Task<AgentInputQueueCommandResult> DeleteQueueAsync(DeleteAgentInputQueueRequest request, CancellationToken ct = default)
            => this.ExecuteAsync(() => client.DeleteQueueAsync(request, ct), ct);
        public Task<AgentInputQueueCommandResult> EnqueueAsync(EnqueueAgentInputRequest request, CancellationToken ct = default)
            => this.ExecuteAsync(() => client.EnqueueAsync(request, ct), ct);
        public Task<AgentInputQueueCommandResult> EditAsync(EditAgentInputQueueItemRequest request, CancellationToken ct = default)
            => this.ExecuteAsync(() => client.EditAsync(request, ct), ct);
        public Task<AgentInputQueueCommandResult> RemoveAsync(RemoveAgentInputQueueItemRequest request, CancellationToken ct = default)
            => this.ExecuteAsync(() => client.RemoveAsync(request, ct), ct);
        public Task<AgentInputQueueCommandResult> MoveAsync(MoveAgentInputQueueItemRequest request, CancellationToken ct = default)
            => this.ExecuteAsync(() => client.MoveAsync(request, ct), ct);
        public Task<AgentInputQueueCommandResult> ConfigureAsync(ConfigureAgentInputQueueRequest request, CancellationToken ct = default)
            => this.ExecuteAsync(() => client.ConfigureAsync(request, ct), ct);
        public AgentInputQueueCommandResult CreateQueue(CreateAgentInputQueueRequest request) => throw RemoteOnly();
        public AgentInputQueueCommandResult DeleteQueue(DeleteAgentInputQueueRequest request) => throw RemoteOnly();
        public AgentInputQueueCommandResult Enqueue(EnqueueAgentInputRequest request) => throw RemoteOnly();
        public AgentInputQueueCommandResult Edit(EditAgentInputQueueItemRequest request) => throw RemoteOnly();
        public AgentInputQueueCommandResult Remove(RemoveAgentInputQueueItemRequest request) => throw RemoteOnly();
        public AgentInputQueueCommandResult Move(MoveAgentInputQueueItemRequest request) => throw RemoteOnly();
        public AgentInputQueueCommandResult Configure(ConfigureAgentInputQueueRequest request) => throw RemoteOnly();

        internal void Replace(AgentInputQueuesSnapshot value)
        {
            AgentInputQueueSnapshotValidator.Validate(value);
            List<TaskCompletionSource> completed;
            lock (this.sync)
            {
                this.snapshot = value with { Queues = value.Queues.Select(RemoteAgentChatProxy.RoundTripQueueSnapshotForTransport).ToImmutableArray() };
                var live = this.snapshot.Queues.Select(q => q.QueueId).ToHashSet(StringComparer.Ordinal);
                foreach (var queue in this.snapshot.Queues)
                {
                    if (this.queues.TryGetValue(queue.QueueId, out var existing)) existing.Replace(queue);
                    else this.queues.Add(queue.QueueId, new RemoteInputQueue(queue));
                }
                foreach (var id in this.queues.Keys.Where(id => !live.Contains(id)).ToArray()) this.queues.Remove(id);
                completed = this.revisionWaiters.Where(w => w.Revision <= value.Revision).Select(w => w.Completion).ToList();
                this.revisionWaiters.RemoveAll(w => w.Revision <= value.Revision);
            }
            this.Changed?.Invoke(this, EventArgs.Empty);
            foreach (var completion in completed) completion.TrySetResult();
        }

        internal void ApplyDelta(QueueChangedEvent value)
        {
            // Authoritative receipts cover state without consuming its ordered MAIN events.
            if (value.Revision <= this.streamRevision)
                throw new RemoteAgentProtocolException("Queue revision did not advance.");
            if (value.Revision <= this.snapshotCoverageRevision)
            {
                this.streamRevision = value.Revision;
                return;
            }
            var next = this.snapshot.Queues.ToDictionary(q => q.QueueId, StringComparer.Ordinal);
            foreach (var id in value.RemovedQueueIds) next.Remove(id);
            foreach (var queue in value.Queues) next[queue.QueueId] = queue;
            this.Replace(new AgentInputQueuesSnapshot
            {
                Revision = value.Revision,
                Queues = next.Values.OrderBy(q => q.IsImmediate ? 0 : q.IsDefault ? 1 : 2).ThenBy(q => q.QueueId).ToImmutableArray(),
            });
            this.streamRevision = value.Revision;
        }

        internal void ApplyInteractionSnapshot(AgentInputQueuesSnapshot value, Guid generation)
        {
            AgentInputQueueSnapshotValidator.Validate(value);
            if (value.Revision > this.snapshot.Revision) this.Replace(value);
            this.snapshotCoverageRevision = Math.Max(this.snapshotCoverageRevision, value.Revision);
            this.interactionCoverage = Math.Max(this.interactionCoverage, value.Revision);
            this.interactionGeneration = generation;
        }

        internal void ReplaceFromMain(AgentInputQueuesSnapshot value, Guid? generation, RuntimeEpoch epoch)
        {
            AgentInputQueueSnapshotValidator.Validate(value);
            lock (this.sync)
            {
                if (this.runtimeEpoch != epoch || this.interactionGeneration != generation)
                    this.interactionCoverage = -1;
                this.runtimeEpoch = epoch;
                this.streamRevision = value.Revision;
                this.snapshotCoverageRevision = Math.Max(value.Revision, this.interactionCoverage);
            }
            if (value.Revision > this.interactionCoverage) this.Replace(value);
        }

        internal void StopAccepting(Exception failure)
        {
            ArgumentNullException.ThrowIfNull(failure);
            TaskCompletionSource[] waiters;
            lock (this.sync)
            {
                if (!this.accepting) return;
                this.accepting = false;
                this.stoppedFailure = failure;
                waiters = this.revisionWaiters.Select(waiter => waiter.Completion).ToArray();
                this.revisionWaiters.Clear();
            }

            foreach (var waiter in waiters)
                waiter.TrySetException(failure);
        }

        internal Task DrainAsync()
        {
            lock (this.sync)
                return Task.WhenAll(this.operations.Select(operation => operation.Drained));
        }

        private static NotSupportedException RemoteOnly()
            => new("Remote queue commands are asynchronous.");

        private Task<AgentInputQueueCommandResult> ExecuteAsync(
            Func<Task<AgentInputQueueCommandResult>> operation, CancellationToken ct)
        {
            OwnedOperation<AgentInputQueueCommandResult> owned;
            lock (this.sync)
            {
                if (!this.accepting)
                    return CreateObservedFailure<AgentInputQueueCommandResult>(
                        this.stoppedFailure ?? new ObjectDisposedException(nameof(RemoteAgentChat)));

                var epoch = this.runtimeEpoch;
                owned = new OwnedOperation<AgentInputQueueCommandResult>(
                    () => this.ExecuteCoreAsync(operation, ct, epoch),
                    this.CompleteOperation);
                this.operations.Add(owned);
            }

            owned.Start();
            return owned.Completion;
        }

        private async Task<AgentInputQueueCommandResult> ExecuteCoreAsync(
            Func<Task<AgentInputQueueCommandResult>> operation, CancellationToken ct, RuntimeEpoch epoch)
        {
            var result = await operation().ConfigureAwait(false);
            if (result.CurrentSnapshot is { } current)
            {
                AgentInputQueueSnapshotValidator.Validate(current);
                // An authenticated interaction may already have applied this exact runtime's
                // receipt independently of held MAIN presentation. No foreground mutation remains.
                lock (this.sync)
                    if (epoch != this.runtimeEpoch || this.snapshot.Revision >= current.Revision)
                        return result;
                await queueForeground(() =>
                {
                    // Replacement runtimes have independent revision spaces; a same-runtime
                    // full snapshot still permits a genuinely newer pending command receipt.
                    if (epoch == this.runtimeEpoch && current.Revision > this.snapshot.Revision)
                    {
                        this.snapshotCoverageRevision = current.Revision;
                        this.Replace(current);
                    }
                }).ConfigureAwait(false);
                return result;
            }
            if (result.Status is not (AgentInputQueueCommandStatus.Applied or AgentInputQueueCommandStatus.Duplicate))
                return result;

            Task wait;
            TaskCompletionSource completion;
            lock (this.sync)
            {
                if (!this.accepting)
                    throw this.stoppedFailure ?? new ObjectDisposedException(nameof(RemoteAgentChat));
                if (this.snapshot.Revision >= result.Revision) return result;
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                this.revisionWaiters.Add((result.Revision, completion));
                wait = completion.Task;
            }
            try
            {
                await wait.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                lock (this.sync)
                    this.revisionWaiters.RemoveAll(waiter => ReferenceEquals(waiter.Completion, completion));
            }
            return result;
        }

        private void CompleteOperation(IOwnedOperation operation)
        {
            lock (this.sync)
                this.operations.Remove(operation);
        }

        private static Task<T> CreateObservedFailure<T>(Exception failure)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            completion.SetException(failure);
            _ = completion.Task.Exception;
            return completion.Task;
        }

        private interface IOwnedOperation
        {
            Task Drained { get; }
        }

        private sealed class OwnedOperation<T> : IOwnedOperation
        {
            private readonly Func<Task<T>> operation;
            private readonly Action<IOwnedOperation> completed;
            private readonly TaskCompletionSource start =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<T> completion =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource drained =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task driver;

            internal OwnedOperation(Func<Task<T>> operation, Action<IOwnedOperation> completed)
            {
                this.operation = operation;
                this.completed = completed;
                this.driver = this.RunAsync();
            }

            internal Task<T> Completion => this.completion.Task;
            public Task Drained => this.drained.Task;

            internal void Start() => this.start.SetResult();

            private async Task RunAsync()
            {
                await this.start.Task.ConfigureAwait(false);
                try
                {
                    this.completion.TrySetResult(await this.operation().ConfigureAwait(false));
                }
                catch (OperationCanceledException exception)
                {
                    this.completion.TrySetCanceled(exception.CancellationToken);
                }
                catch (Exception exception)
                {
                    this.completion.TrySetException(exception);
                }
                finally
                {
                    if (this.completion.Task.IsFaulted)
                        _ = this.completion.Task.Exception;
                    this.drained.TrySetResult();
                    this.completed(this);
                }
            }
        }
    }

    private sealed class RemoteInputQueue(AgentInputQueueSnapshot snapshot) : IAgentInputQueue
    {
        public AgentInputQueueSnapshot Snapshot { get; private set; } = snapshot;
        public event EventHandler? Changed;
        internal void Replace(AgentInputQueueSnapshot value)
        {
            this.Snapshot = value;
            this.Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class RemoteRunningSubagent : IRemoteSubagentReference
    {
        public required string AgentId { get; init; }
        public string AgentSessionId { get; set; } = string.Empty;
        public required string DisplayName { get; set; }
        public required string Description { get; set; }
        public string Name { get; set; } = string.Empty;
        public AgentChatCompletionState CompletionState { get; set; }
        public DateTime LastUpdatedAt { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<IRunningSubAgent> SubAgents { get; private set; } = [];
        public event EventHandler? CompletionStateChanged;

        internal void Update(RemoteRunningSubagent incoming)
        {
            var presentationChanged = this.DisplayName != incoming.DisplayName
                || this.Description != incoming.Description
                || this.Name != incoming.Name
                || this.CompletionState != incoming.CompletionState
                || !this.SubAgents.Select(child => (child.AgentId, child.DisplayName, child.CompletionState))
                    .SequenceEqual(incoming.SubAgents.Select(child => (child.AgentId, child.DisplayName, child.CompletionState)));
            this.AgentSessionId = incoming.AgentSessionId;
            this.DisplayName = incoming.DisplayName;
            this.Description = incoming.Description;
            this.Name = incoming.Name;
            this.LastUpdatedAt = incoming.LastUpdatedAt;
            this.SubAgents = incoming.SubAgents;
            this.CompletionState = incoming.CompletionState;
            if (presentationChanged)
                this.CompletionStateChanged?.Invoke(this, EventArgs.Empty);
        }

        internal static RemoteRunningSubagent FromJson(JsonElement value)
        {
            var child = JsonSerializer.Deserialize<RemoteRunningSubagent>(
                value.GetRawText(), AIJsonUtilities.DefaultOptions)
                ?? throw new RemoteAgentProtocolException("Subagent payload was null.");
            child.SubAgents = (value.TryGetProperty("sub-agents", out var nested)
                || value.TryGetProperty("subAgents", out nested))
                    ? nested.EnumerateArray().Select(FromJson).ToArray()
                    : [];
            return child;
        }
    }

    internal sealed record RemoteRunningItemState
    {
        public required string RunId { get; init; }
        public required IReadOnlyList<AgentChatHistoryItem> Items { get; init; }
        public long Revision { get; init; }
        public IReadOnlyList<RunningMessageTokens>? Tokens { get; init; }
    }
}

internal static class ProtocolValueValidator
{
    internal static void Validate(Usage value)
    {
        if (value.TotalInputTokenCount < 0 || value.TotalOutputTokenCount < 0
            || value.TotalCacheReadTokenCount < 0 || value.TotalCacheWriteTokenCount < 0
            || value.TotalReasoningTokenCount < 0 || value.TotalSessionCostUsd < 0
            || double.IsNaN(value.TotalSessionCostUsd ?? 0)
            || double.IsInfinity(value.TotalSessionCostUsd ?? 0))
            throw new RemoteAgentProtocolException("Usage values must be finite and nonnegative.");
    }

    internal static void Validate(AgentInformation value)
    {
        if (string.IsNullOrWhiteSpace(value.AgentSessionId)
            || string.IsNullOrWhiteSpace(value.AgentId)
            || string.IsNullOrWhiteSpace(value.Name)
            || string.IsNullOrWhiteSpace(value.DisplayName)
            || string.IsNullOrWhiteSpace(value.Description)
            || (value.CurrentModelId is not null && string.IsNullOrWhiteSpace(value.CurrentModelId))
            || value.AgentDefinition is null)
            throw new RemoteAgentProtocolException("Agent information is incomplete.");
    }
}
