using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Services.AgentSessions;

internal sealed partial class RemoteAgentSessionLease
{
    private readonly List<Task> presentationRetirements = [];
    private readonly List<Task> presentationObservers = [];
    private readonly HashSet<AgentChatPresentationSource.Subscription> monitoredPresentations = [];
    internal Action? BeforeDisplayPublication { get; set; }
    internal Func<Task>? BeforeDisplayRootCaptureAsync { get; set; }
    internal Func<ReadAgentDisplayHistoryRequest, CancellationToken, Task>? BeforeDisplayPageReadAsync { get; set; }
    internal Func<ReadAgentDisplayToolPayloadRequest, CancellationToken, Task>? BeforeDisplayToolReadAsync { get; set; }

    private sealed class DisplayRootOpening
    {
        internal CancellationTokenSource Cancellation { get; } = new();
        internal TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private Task RetireDisplayRootUnderLock(AttachmentState state)
    {
        foreach (var completed in state.DisplayRetirements.Where(pair => pair.Value.IsCompletedSuccessfully)
            .Select(pair => pair.Key).ToArray())
            state.DisplayRetirements.Remove(completed);
        this.presentationRetirements.RemoveAll(task => task.IsCompletedSuccessfully);
        var key = (state.DisplayGeneration, state.DisplayAllocationId);
        if (state.DisplayRetirements.TryGetValue(key, out var existing)) return existing;
        var presentation = state.Presentation;
        var opening = state.DisplayOpening;
        var recoveryScope = state.RecoveryScope;
        state.Presentation = null;
        state.DisplayOpening = null;
        state.RecoveryScope = null;
        state.DisplayRootReleased = true;
        if (presentation is null && opening is null && recoveryScope is null)
        {
            state.DisplayRetirements.Add(key, Task.CompletedTask);
            return Task.CompletedTask;
        }
        // Never acquire the source gate or drain storage while holding runtime admission.
        var retirement = Task.Run(async () =>
        {
            if (opening is not null)
            {
                await opening.Cancellation.CancelAsync().ConfigureAwait(false);
                await opening.Drained.Task.ConfigureAwait(false);
                opening.Cancellation.Dispose();
            }
            var retiring = new List<Task>();
            if (presentation is not null)
                retiring.Add(Task.Run(async () => await presentation.DisposeAsync().ConfigureAwait(false)));
            if (recoveryScope is not null)
                retiring.Add(recoveryScope.DisposeAsync().AsTask());
            var drain = Task.WhenAll(retiring);
            try { await drain.ConfigureAwait(false); }
            catch when (drain.Exception is { InnerExceptions.Count: > 1 }) { throw drain.Exception; }
        });
        state.DisplayRetirements.Add(key, retirement);
        this.presentationRetirements.Add(retirement);
        ObserveBackgroundFault(retirement);
        return retirement;
    }

    internal Task ReleaseDisplayRootAsync(RemoteAgentAttachmentLease attachment, long generation, Guid allocation)
    {
        lock (this.gate)
        {
            attachment.EnsureConnected();
            var state = this.attachments[attachment.AttachmentToken];
            var key = (generation, allocation);
            if (state.DisplayRetirements.TryGetValue(key, out var pending)) return pending;
            if (generation < state.DisplayGeneration) return Task.CompletedTask;
            if (generation == state.DisplayGeneration && allocation != state.DisplayAllocationId)
                throw new ArgumentException("Display allocation does not belong to this generation.");
            var retirement = this.RetireDisplayRootUnderLock(state);
            if (generation > state.DisplayGeneration)
            {
                // A release may beat allocation admission or its private response.
                state.DisplayGeneration = generation;
                state.DisplayAllocationId = allocation;
                state.DisplayRootReleased = true;
                state.DisplayRetirements.Add(key, retirement);
            }
            return retirement;
        }
    }

    private void StartPresentationMonitor(
        string attachmentToken,
        AgentChatPresentationSource.Subscription presentation)
    {
        if (!this.monitoredPresentations.Add(presentation)) return;
        var observer = this.MonitorPresentationAsync(attachmentToken, presentation);
        this.presentationObservers.RemoveAll(task => task.IsCompletedSuccessfully);
        this.presentationObservers.Add(observer);
        ObserveBackgroundFault(observer);
    }

    private async Task MonitorPresentationAsync(
        string attachmentToken,
        AgentChatPresentationSource.Subscription presentation)
    {
        try { await this.ObservePresentationFailureAsync(attachmentToken, presentation).ConfigureAwait(false); }
        finally { lock (this.gate) this.monitoredPresentations.Remove(presentation); }
    }

    private async Task ObservePresentationFailureAsync(
        string attachmentToken,
        AgentChatPresentationSource.Subscription presentation)
    {
        var cancellationToken = presentation.LifetimeToken;
        Exception failure;
        try { failure = await presentation.Failure.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        this.FaultObservations?.Enqueue(new(
            "lease-display-source", failure, presentation, cancellationToken,
            cancellationToken.IsCancellationRequested, Epoch: this.Epoch, SessionId: this.SessionId,
            OwnershipGeneration: this.OwnershipGeneration));
        Task<PublishedFrame> publication;
        IMessageChannel channel;
        long generation;
        lock (this.gate)
        {
            if (this.fenced || !this.attachments.TryGetValue(attachmentToken, out var state) ||
                !ReferenceEquals(state.Presentation, presentation)) return;
            channel = state.Channel;
            generation = state.Generation;
        }
        try
        {
            lock (this.gate)
                publication = this.EnqueueFrame(() => new DisplayHistoryFailedEvent
                {
                    AttachmentToken = attachmentToken,
                    SnapshotId = presentation.Snapshot.SnapshotId,
                    FailureType = failure.GetType().Name,
                }, Guid.NewGuid(), this.CapturePublishersUnderLock(), terminal: true);
            await AwaitPublicationWritesAsync(publication).ConfigureAwait(false);
        }
        catch
        {
            try { await this.AbortOpenAsync(attachmentToken, generation, failure).ConfigureAwait(false); }
            finally { await channel.DisposeAsync().ConfigureAwait(false); }
            throw;
        }
    }

    private void RetirePresentation(AgentChatPresentationSource.Subscription presentation)
    {
        // Removing the source registration takes the source gate, never the runtime gate.
        // A held old read must drain without delaying a replacement attachment's first write.
        var retirement = Task.Run(async () => await presentation.DisposeAsync().ConfigureAwait(false));
        lock (this.gate) this.presentationRetirements.Add(retirement);
        ObserveBackgroundFault(retirement);
    }

    private RemoteDisplayHistoryRow EncodeDisplayRow(AgentChatPresentationSource.Row row)
        => new(JsonSerializer.SerializeToElement(AgentChatPresentationSource.Subscription.Project(row),
                AIJsonUtilities.DefaultOptions),
            row.Revision, row.Promotion is { } promotion
                ? new(this.GetOrCreateRunningItemIdUnderLock(promotion.Owner), promotion.Revision, promotion.Tokens)
                : null);

    private void PublishDisplayChange(
        string attachmentToken,
        string snapshotId,
        AgentChatPresentationSource.Append change)
    {
        lock (this.gate)
        {
            if (this.fenced || !this.attachments.TryGetValue(attachmentToken, out var state) ||
                state.Presentation?.Snapshot.SnapshotId != snapshotId) return;
            this.BeforeDisplayPublication?.Invoke();
            var rows = change.Rows.Select(this.EncodeDisplayRow).ToArray();
            this.PublishPreparedFromOwner(() => new DisplayHistoryChangedEvent
            {
                AttachmentToken = attachmentToken,
                SnapshotId = snapshotId,
                Rows = rows,
                Action = change.Action,
                OldIndex = change.OldIndex,
                NewIndex = change.NewIndex,
                OldCount = change.OldCount,
                Before = change.Before,
                After = change.After,
            }, rows.Sum(row => (long)System.Text.Encoding.UTF8.GetByteCount(row.Projection.GetRawText())),
                Math.Max(1, rows.Length), change.Durability);
        }
    }

    internal AgentSessionServerFrame ProjectFrameForAttachment(
        string token,
        long generation,
        AgentSessionServerFrame frame)
    {
        lock (this.gate)
        {
            if (!this.attachments.TryGetValue(token, out var state) || state.Generation != generation)
                throw new ObjectDisposedException(nameof(RemoteAgentAttachmentLease));
            return this.ProjectToolBodyCut(state, ProjectFrame(token, state.BoundedHistory,
                state.AttachmentGenerationId != Guid.Empty, frame));
        }
    }

    private JsonElement ProjectFrameForChannel(
        IMessageChannel channel,
        AgentSessionServerFrame frame,
        JsonElement serialized)
    {
        var recipient = this.attachments.FirstOrDefault(pair => ReferenceEquals(pair.Value.Channel, channel));
        if (recipient.Value is null) return serialized;
        var projected = ProjectFrame(recipient.Key, recipient.Value.BoundedHistory,
            recipient.Value.AttachmentGenerationId != Guid.Empty, frame);
        projected = this.ProjectToolBodyCut(recipient.Value, projected);
        return ReferenceEquals(projected, frame) ? serialized : AgentSessionProtocolCodec.SerializeFrame(projected);
    }

    private AgentSessionServerFrame ProjectToolBodyCut(AttachmentState state, AgentSessionServerFrame projected)
    {
        if (projected.Type == "session-snapshot")
        {
            var snapshot = (SessionSnapshotEvent)AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(projected);
            var origin = state.BodyOrigin;
            if (origin is { Retirement: null, RunningMetadata: { } metadata } &&
                origin.SnapshotCorrelation == projected.CorrelationId)
            {
                projected = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                    projected.RuntimeEpoch, projected.Sequence, projected.CorrelationId,
                    snapshot with { ToolBodies = origin.Binding,
                        Snapshot = snapshot.Snapshot with { RunningItems = metadata } })
                    with { ReplayResetCursor = projected.ReplayResetCursor, InteractionGrant = projected.InteractionGrant,
                        LiveToolBodies = projected.LiveToolBodies };
            }
            else if (snapshot.ToolBodies is not null) throw new AgentSessionUnavailableException();
        }
        return projected;
    }

    private static AgentSessionServerFrame ProjectFrame(
        string attachmentToken,
        bool boundedHistory,
        bool extendedOpen,
        AgentSessionServerFrame frame)
    {
        AgentSessionServerEvent? replacement = null;
        if (frame.Type == "display-history-changed")
        {
            var change = (DisplayHistoryChangedEvent)AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame);
            if (change.AttachmentToken != attachmentToken) replacement = new ProjectionCheckpointEvent();
            else if (!extendedOpen) replacement = change with { Before = null, After = null };
        }
        else if (frame.Type == "display-history-failed")
        {
            var failure = (DisplayHistoryFailedEvent)AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame);
            if (failure.AttachmentToken != attachmentToken) replacement = new ProjectionCheckpointEvent();
        }
        else if (frame.Type == "session-snapshot")
        {
            var snapshot = (SessionSnapshotEvent)AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame);
            if (snapshot.ToolBodies is not null &&
                (!extendedOpen || snapshot.ToolBodies.ReadOrigin.AttachmentToken != attachmentToken))
                replacement = new ProjectionCheckpointEvent();
            else if (boundedHistory || snapshot.DisplayHistory?.AttachmentToken == attachmentToken)
                replacement = snapshot with
            {
                BoundedHistory = true,
                Snapshot = snapshot.Snapshot with { History = [] },
                DisplayHistory = snapshot.DisplayHistory?.AttachmentToken == attachmentToken
                    ? extendedOpen ? snapshot.DisplayHistory : LegacyDisplayBinding(snapshot.DisplayHistory) : null,
                ToolBodies = extendedOpen && snapshot.ToolBodies?.ReadOrigin.AttachmentToken == attachmentToken
                    ? snapshot.ToolBodies : null,
            };
        }
        return replacement is null ? frame
            : AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                frame.RuntimeEpoch, frame.Sequence, frame.CorrelationId, replacement)
                with
                {
                    ReplayResetCursor = replacement is ProjectionCheckpointEvent ? null : frame.ReplayResetCursor,
                    InteractionGrant = frame.InteractionGrant,
                    LiveToolBodies = replacement is ProjectionCheckpointEvent ? null : frame.LiveToolBodies,
                };
    }

    private static RemoteDisplayHistoryBinding LegacyDisplayBinding(RemoteDisplayHistoryBinding binding)
        => binding with
        {
            Snapshot = binding.Snapshot with { CanonicalCursor = null },
            ResumeThrough = null, RecoveryScopeId = Guid.Empty,
            RecoveryAuthority = null, QueryRecoveryAuthority = null, PrivateReads = false,
        };

    internal async Task<JsonElement> ReadDisplayAsync(
        RemoteAgentAttachmentLease attachment,
        DisplayHistoryCommand command,
        CancellationToken cancellationToken)
    {
        AgentChatPresentationSource.Subscription presentation;
        long generation;
        Guid allocation;
        bool legacy;
        lock (this.gate)
        {
            attachment.EnsureConnected();
            presentation = this.attachments[attachment.AttachmentToken].Presentation
                ?? throw new InvalidOperationException("The attachment has no canonical display source.");
            if (presentation.Snapshot.SnapshotId != command.SnapshotId)
                throw new ArgumentException("Canonical display reference belongs to another attachment.");
            generation = this.attachments[attachment.AttachmentToken].DisplayGeneration;
            allocation = this.attachments[attachment.AttachmentToken].DisplayAllocationId;
            legacy = this.attachments[attachment.AttachmentToken].AttachmentGenerationId == Guid.Empty;
        }
        switch (command.Operation)
        {
            case DisplayHistoryOperation.Changes:
                var replay = command.Request!.Value.Deserialize<ReadCanonicalDisplayChanges>(AIJsonUtilities.DefaultOptions)
                    ?? throw new InvalidDataException("A canonical replay range is required.");
                var changes = await presentation.ReadCanonicalChangesAsync(replay.After, replay.Through,
                    cancellationToken).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(changes, AIJsonUtilities.DefaultOptions);
            case DisplayHistoryOperation.Page:
                var request = command.Request!.Value.Deserialize<ReadAgentDisplayHistoryRequest>(AIJsonUtilities.DefaultOptions)
                    ?? throw new InvalidDataException("A canonical page request is required.");
                if (legacy)
                {
                    if (request.Snapshot != (presentation.Snapshot with { CanonicalCursor = null }))
                        throw new ArgumentException("Legacy page request belongs to another immutable snapshot.");
                    request = request with { Snapshot = presentation.Snapshot };
                }
                if (this.BeforeDisplayPageReadAsync is { } beforePage)
                    await beforePage(request, cancellationToken).ConfigureAwait(false);
                var page = await presentation.ReadDisplayHistoryAsync(request, cancellationToken).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(page, AIJsonUtilities.DefaultOptions);
            case DisplayHistoryOperation.Tool:
                var payload = command.Request!.Value.Deserialize<ReadAgentDisplayToolPayloadRequest>(AIJsonUtilities.DefaultOptions)
                    ?? throw new InvalidDataException("A canonical payload reference is required.");
                var content = await presentation.ReadDisplayToolPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement<AIContent>(content, AIJsonUtilities.DefaultOptions);
            case DisplayHistoryOperation.Release:
                await this.ReleaseDisplayRootAsync(attachment, generation, allocation).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(true);
            default:
                throw new InvalidDataException("Unknown canonical display operation.");
        }
    }

    internal async ValueTask PublishDisplayResultAsync(
        RemoteAgentAttachmentLease attachment,
        AgentSessionCommand command,
        JsonElement result,
        CancellationToken cancellationToken)
    {
        attachment.EnsureConnected();
        await this.publications.CapacityAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<PublishedFrame> publication;
        lock (this.gate)
            publication = this.EnqueuePrivateProjectionUnderLock(attachment, command,
                () => new CommandCompletedEvent { CommandId = command.CommandId, Result = result });
        await AwaitPublicationWritesAsync(publication).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<bool> EnablePresentationAsync(
        RemoteAgentAttachmentLease attachment,
        AcquireHistoryProjectionCommand command,
        CancellationToken cancellationToken)
    {
        DisplayRootOpening opening;
        lock (this.gate)
        {
            attachment.EnsureConnected();
            var state = this.attachments[attachment.AttachmentToken];
            if (command.DisplayGeneration < state.DisplayGeneration ||
                command.DisplayGeneration == state.DisplayGeneration &&
                (command.AllocationId != state.DisplayAllocationId || state.DisplayRootReleased))
                throw new InvalidOperationException("Display allocation was retired or superseded.");
            if (command.DisplayGeneration == state.DisplayGeneration && state.Presentation is not null) return true;
            if (state.DisplayOpening is not null && command.DisplayGeneration == state.DisplayGeneration)
                throw new InvalidOperationException("Display allocation is already opening.");
            _ = this.RetireDisplayRootUnderLock(state);
            state.DisplayGeneration = command.DisplayGeneration;
            state.DisplayAllocationId = command.AllocationId;
            state.DisplayRootReleased = false;
            state.DisplayOpening = opening = new();
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, opening.Cancellation.Token);
        cancellationToken = cancellation.Token;
        try
        {
        if (this.Chat.GetService(typeof(IAgentChatPresentationSource)) is not AgentChatPresentationSource source)
            return false;
        if (this.BeforeDisplayRootCaptureAsync is { } beforeCapture)
            await beforeCapture().WaitAsync(cancellationToken).ConfigureAwait(false);
        await this.publications.CapacityAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<PublishedFrame>? publication = null;
        string? snapshotId = null;
        var presentation = await source.SubscribeAsync(
            change => this.PublishDisplayChange(attachment.AttachmentToken, snapshotId!, change),
            this.commandAdmissionCancellation.Token,
            this.publications.CapacityAsync,
            captured =>
            {
                lock (this.gate)
                {
                    attachment.EnsureConnected();
                    cancellationToken.ThrowIfCancellationRequested();
                    snapshotId = captured.Snapshot.SnapshotId;
                    var state = this.attachments[attachment.AttachmentToken];
                    if (!ReferenceEquals(state.DisplayOpening, opening) || state.DisplayRootReleased)
                        throw new InvalidOperationException("Display allocation was retired before capture.");
                    state.Presentation = captured;
                    state.RecoveryScope = (state.Channel as IMessageChannelRecoveryServer)
                        ?.RecoveryRegistry?.CreateScope();
                    var binding = new RemoteDisplayHistoryBinding(attachment.AttachmentToken, captured.Snapshot,
                        captured.ActivePromotions(this.runningItemOrder)
                            .Select(row => new RemoteDisplayHistoryPromotion(row.Index, this.EncodeDisplayRow(row.Row))).ToArray(),
                        command.DisplayGeneration, command.AllocationId,
                        RecoveryScopeId: state.RecoveryScope?.Id ?? Guid.Empty,
                        RecoveryAuthority: this.CreateCanonicalRetirementAuthority(
                            state, attachment.AttachmentToken, captured.Snapshot.SnapshotId),
                        QueryRecoveryAuthority: this.CreateCanonicalQueryAuthority(
                            state, attachment.AttachmentToken, captured.Snapshot.SnapshotId));
                    binding = binding with { PrivateReads = binding.QueryRecoveryAuthority is not null };
                    var prepare = this.CaptureSnapshotUnderLock();
                    publication = this.EnqueueFrame(() => new SessionSnapshotEvent
                    {
                        Snapshot = prepare(), DisplayHistory = binding,
                    }, Guid.NewGuid(), this.CapturePublishersUnderLock(), terminal: true);
                }
            }, captureCancellation: cancellationToken).ConfigureAwait(false);
        lock (this.gate)
            this.StartPresentationMonitor(attachment.AttachmentToken, presentation);
        await AwaitPublicationWritesAsync(publication!).WaitAsync(cancellationToken).ConfigureAwait(false);
        return true;
        }
        catch
        {
            lock (this.gate)
                if (this.attachments.TryGetValue(attachment.AttachmentToken, out var state) &&
                    ReferenceEquals(state.DisplayOpening, opening))
                    _ = this.RetireDisplayRootUnderLock(state);
            throw;
        }
        finally { opening.Drained.TrySetResult(); }
    }

    internal async ValueTask PublishRuntimeHistoryAsync(
        RemoteAgentAttachmentLease attachment,
        AcquireHistoryProjectionCommand command,
        CancellationToken cancellationToken)
    {
        await this.publications.CapacityAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<PublishedFrame> publication;
        lock (this.gate)
        {
            attachment.EnsureConnected();
            this.attachments[attachment.AttachmentToken].BoundedHistory = false;
            var prepare = this.CaptureSnapshotUnderLock(includeHistory: true);
            publication = this.EnqueueFrame(() => new SessionSnapshotEvent { Snapshot = prepare() },
                command.CorrelationId, this.CapturePublishersUnderLock(), terminal: true);
        }
        await AwaitPublicationWritesAsync(publication).WaitAsync(cancellationToken).ConfigureAwait(false);
        await attachment.PublishAsync(new CommandCompletedEvent
        {
            CommandId = command.CommandId, Result = JsonSerializer.SerializeToElement(true),
        }, command.CorrelationId, cancellationToken).ConfigureAwait(false);
    }

    private Task<PublishedFrame> EnqueuePrivateProjectionUnderLock(
        RemoteAgentAttachmentLease attachment,
        AgentSessionCommand command,
        Func<AgentSessionServerEvent> prepare)
    {
        var recipients = this.CapturePublishersUnderLock();
        var requester = this.attachments[attachment.AttachmentToken].Publisher;
        return this.publications.Enqueue(() =>
        {
            var value = prepare();
            // Replay owns the acknowledgement, not a second cache of pages or private tool bodies.
            var checkpoint = this.Replay.Append(command.CorrelationId, new ProjectionCheckpointEvent());
            var response = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                this.Epoch, checkpoint.Sequence, command.CorrelationId, value);
            var serializedResponse = AgentSessionProtocolCodec.SerializeFrame(response);
            var serializedCheckpoint = AgentSessionProtocolCodec.SerializeFrame(checkpoint);
            (Task Written, Task Admitted)[] deliveries;
            lock (this.gate)
                deliveries = recipients.Select(publisher => publisher.QueueUnderLock(
                    ReferenceEquals(publisher, requester) ? serializedResponse : serializedCheckpoint,
                    waitForWrite: true)).ToArray();
            return new PublishedFrame(checkpoint, deliveries.Select(value => value.Written).ToArray(),
                serializedResponse.GetRawText().Length * 6L)
            {
                Admissions = deliveries.Select(value => value.Admitted).ToArray(),
            };
        }, retainUntilWritten: value => Task.WhenAll(value.Admissions), outputBytes: value => value.Bytes);
    }
}
