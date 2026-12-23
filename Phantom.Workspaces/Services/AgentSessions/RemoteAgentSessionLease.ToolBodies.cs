using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Services.AgentSessions;

internal sealed partial class RemoteAgentSessionLease
{
    internal Action? ToolBodySnapshotAdmissionBackpressureObserved { get; set; }
    internal Action? ToolBodyVersionAdmissionBackpressureObserved { get; set; }

    // Explicit snapshot refresh shares the normal live origin's bounded version bank.
    internal async Task PublishToolBodySnapshotAsync(string attachmentToken, CancellationToken cancellationToken)
    {
        var registration = await this.OpenToolBodyOriginAsync(attachmentToken, cancellationToken).ConfigureAwait(false);
        try
        {
            Task<PublishedFrame>? publication = null;
            while (publication is null)
            {
                var capacity = this.publications.CapacityAsync();
                if (!capacity.IsCompleted) this.ToolBodySnapshotAdmissionBackpressureObserved?.Invoke();
                await capacity.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (this.gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    this.publications.TryEnqueueReady<PublishedFrame>(() =>
                    {
                        if (this.fenced || !this.attachments.TryGetValue(attachmentToken, out var state) ||
                            state.Disconnected || state.InboundFenced || !ReferenceEquals(state.BodyOrigin, registration))
                            throw new AgentSessionUnavailableException();
                        var owners = this.runningItemOrder.ToArray();
                        var recipients = this.CapturePublishersUnderLock();
                        JsonElement[]? metadata = null;
                        var prepare = this.CaptureSnapshotUnderLock(() => metadata);
                        registration.SnapshotCorrelation = Guid.NewGuid();
                        return () => this.SerializeAndQueue(() =>
                        {
                            registration.CaptureCut(owners.Select(owner =>
                                (owner.PresentationOwnerId, this.preparedRunning[owner])).ToArray());
                            metadata = registration.RunningMetadata;
                            var snapshot = prepare();
                            return new SessionSnapshotEvent
                            {
                                Snapshot = snapshot, BoundedHistory = true, ToolBodies = registration.Binding,
                            };
                        }, registration.SnapshotCorrelation, recipients);
                    }, out publication, retainUntilWritten: static value => Task.WhenAll(value.Admissions),
                        outputBytes: static value => value.Bytes);
                }
            }
            // After admission, actual publication/retirement owns the cut, not the caller's wait.
            await AwaitPublicationWritesAsync(publication).ConfigureAwait(false);
        }
        catch (Exception primary) when (registration.RunningMetadata is null)
        {
            try { await registration.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
            throw;
        }
    }

    internal async Task ReleaseToolBodyOriginAsync(RemoteAgentAttachmentLease attachment, ReleaseToolBodyOriginCommand command)
    {
        ToolBodyOriginRegistration registration;
        lock (this.gate)
        {
            attachment.EnsureConnected();
            registration = this.attachments[attachment.AttachmentToken].BodyOrigin
                ?? throw new AgentSessionUnavailableException();
            if (registration.Binding.ReadOrigin.SnapshotId != command.OriginId ||
                registration.Binding.ReadOrigin.AllocationId != command.AllocationId)
                throw new AgentSessionUnavailableException();
        }
        registration.ReleaseCut();
        await registration.DisposeAsync().ConfigureAwait(false);
    }

    internal async Task<ToolBodyOriginRegistration> OpenToolBodyOriginAsync(
        string attachmentToken, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (this.attachments.TryGetValue(attachmentToken, out var attached) &&
                attached.BodyOrigin is { Retirement: null } admitted)
            {
                if (this.fenced || attached.Disconnected || attached.InboundFenced)
                    throw new AgentSessionUnavailableException();
                return admitted;
            }
        }
        if (this.Chat.GetService(typeof(IAgentChatPresentationSource)) is not AgentChatPresentationSource source)
            throw new AgentSessionUnavailableException();
        var origin = await source.OpenToolBodyOriginAsync(cancellationToken).ConfigureAwait(false);
        MessageChannelRecoveryScope? scope = null;
        try
        {
            lock (this.gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (this.fenced || !this.attachments.TryGetValue(attachmentToken, out var state) ||
                    state.Disconnected || state.InboundFenced || !state.BoundedHistory ||
                    state.BodyOrigin is not null ||
                    state.Channel is not IMessageChannelRecoveryServer { SupportsRecoveryControl: true, RecoveryRegistry: { } registry })
                    throw new AgentSessionUnavailableException();
                scope = registry.CreateScope();
                return this.RegisterToolBodyOriginUnderLock(attachmentToken, state, origin, scope);
            }
        }
        catch (Exception primary)
        {
            try
            {
                await Task.WhenAll(origin.DisposeAsync().AsTask(),
                    scope?.DisposeAsync().AsTask() ?? Task.CompletedTask).ConfigureAwait(false);
            }
            catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
            throw;
        }
    }

    private ToolBodyOriginRegistration RegisterToolBodyOriginUnderLock(
        string token, AttachmentState state, AgentToolBodyOrigin origin, MessageChannelRecoveryScope scope)
    {
        var binding = this.CreateToolBodyBinding(token, state, origin, scope, Guid.NewGuid());
        var registration = new ToolBodyOriginRegistration(origin, scope, binding, selected =>
        {
            lock (this.gate) return selected.Retirement ?? this.RetireToolBodyOriginUnderLock(state);
        }, this.Replay.Retains);
        state.BodyOrigin = registration;
        return registration;
    }

    private RemoteToolBodyOriginBinding CreateToolBodyBinding(string token, AttachmentState state,
        AgentToolBodyOrigin origin, MessageChannelRecoveryScope scope, Guid allocation)
    {
        var identity = new CanonicalReplayControlIdentity(Guid.Empty, this.Epoch,
            state.AttachmentGenerationId, origin.Id, 1, allocation);
        CanonicalReplayRetirementAuthority Authority(MessageChannelRecoveryBank bank)
            => new(state.AttachmentGenerationId, scope.CreateRetirementAuthority(
                CanonicalReplayRetirementBinding.Serialize(this.SessionId, state.OwningProfileEntityId,
                    this.OwnershipGeneration, token, identity, bank)));
        return new(this.Epoch, new(token, origin.Id, 1, allocation, scope.Id,
            Authority(MessageChannelRecoveryBank.Read), Authority(MessageChannelRecoveryBank.Query)));
    }

    private Task RetireToolBodyOriginUnderLock(AttachmentState state)
    {
        if (state.BodyOrigin is not { } registration) return Task.CompletedTask;
        if (registration.Retirement is not null) return registration.Retirement;
        var reads = registration.ReadTickets.OfType<MessageChannelRecoveryTicket>().ToArray();
        registration.Retirement = Task.Run(async () =>
        {
            registration.ReleaseCut();
            var originRetirement = registration.Origin.DisposeAsync().AsTask();
            // Keep the signed Query bank usable until every admitted Read has its actual retirement request.
            var drain = Task.WhenAll(originRetirement, registration.Scope.DisposeAfterRequestedRetirementsAsync(reads));
            try { await drain.ConfigureAwait(false); }
            catch when (drain.Exception is { InnerExceptions.Count: > 1 }) { throw drain.Exception; }
            // Keep the exact retired identity for idempotent acknowledgement; unknown origins still fail.
        });
        this.presentationRetirements.RemoveAll(task => task.IsCompletedSuccessfully);
        this.presentationRetirements.Add(registration.Retirement);
        ObserveBackgroundFault(registration.Retirement);
        return registration.Retirement;
    }

    internal sealed class ToolBodyOriginRegistration(
        AgentToolBodyOrigin origin, MessageChannelRecoveryScope scope, RemoteToolBodyOriginBinding binding,
        Func<ToolBodyOriginRegistration, Task> retire, Func<long, bool> replayRetains) : IAsyncDisposable
    {
        internal AgentToolBodyOrigin Origin { get; } = origin;
        internal MessageChannelRecoveryScope Scope { get; } = scope;
        internal RemoteToolBodyOriginBinding Binding { get; set; } = binding;
        internal Task? Retirement { get; set; }
        internal MessageChannelRecoveryTicket?[] ReadTickets { get; } = new MessageChannelRecoveryTicket?[8];
        internal Guid SnapshotCorrelation { get; set; }
        internal JsonElement[]? RunningMetadata { get; private set; }
        internal bool HasInitialCut { get; private set; }
        private long snapshotSequence;
        private readonly object cutGate = new();
        // Current publication/model bodies are unavoidable. Bound superseded ownership,
        // allowing one indivisible publication beyond the high-water mark.
        private const long MaximumRetainedVersionBytes = 8 * 1024 * 1024;
        private const int MaximumRetainedVersions = 4096;
        private sealed record RetainedVersion(
            AgentChatPayloadCapture.CapturedToolPayload Capture,
            AgentToolBodyOrigin.Publication Publication,
            long Revision)
        {
            internal long LatestCaptureVersion { get; set; } = Capture.Version;
            internal long PublishedThrough { get; set; }
            internal bool PendingPublication { get; set; }
            internal bool SourceCurrent { get; set; } = true;
            internal long ReleasedThrough { get; set; } = -1;
            internal HashSet<long> RecoverySequences { get; } = [];
            internal bool LiveDeliveryAcknowledged { get; set; }
        }
        private readonly Dictionary<(Guid Owner, MessageOccurrence Message, ContentOccurrence Content),
            List<RetainedVersion>> versions = [];
        private long retainedVersionBytes;
        private int retainedVersionCount;
        private long currentVersionBytes;
        private int currentVersionCount;
        private readonly HashSet<AgentDisplayToolPayloadReference> releasedRecoveryReferences = [];
        private readonly HashSet<AgentDisplayToolPayloadReference> pendingReferences = [];
        private readonly Dictionary<AgentDisplayToolPayloadReference, RemoteLiveToolBody> pendingLiveBodies = [];

        internal RemoteLiveToolBody[] TakeLiveBodies()
        {
            lock (this.cutGate)
            {
                var result = this.pendingLiveBodies.Values.ToArray();
                this.pendingLiveBodies.Clear();
                return result;
            }
        }
        internal void ObserveLiveBodyAdmission(IEnumerable<AgentSessionServerFrame> frames, Task admission)
        {
            var delivered = frames.SelectMany(frame => frame.LiveToolBodies ?? []).Select(body => body.Reference).ToArray();
            if (delivered.Length == 0) return;
            _ = admission.ContinueWith(completed =>
            {
                _ = completed.Exception;
                if (!completed.IsCompletedSuccessfully) return;
                lock (this.cutGate)
                    foreach (var reference in delivered)
                        if (this.references.TryGetValue(reference, out var retained))
                            retained.Version.LiveDeliveryAcknowledged = true;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        private bool capturingRecoveryCut;

        private void QueueLiveBody(RetainedVersion version)
        {
            if (version.LiveDeliveryAcknowledged) return;
            var reference = version.Publication.Reference;
            this.pendingLiveBodies.TryAdd(reference, new(reference, version.Capture.Version,
                JsonSerializer.SerializeToElement(version.Capture.Value, AIJsonUtilities.DefaultOptions)));
        }
        private readonly Dictionary<Guid, HashSet<RetainedVersion>> currentByOwner = [];
        private bool admittingNewVersions = true;
        private sealed class VersionCapacityRequiredException : Exception { }
        private readonly Dictionary<AgentDisplayToolPayloadReference,
            ((Guid Owner, MessageOccurrence Message, ContentOccurrence Content) Key, RetainedVersion Version)> references = [];
        private readonly Dictionary<(Guid Owner, MessageOccurrence Message, ContentOccurrence Content), long> revisions = [];
        private TaskCompletionSource versionCapacity = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool cutReleased;
        internal long MetadataAdmissionDeclines { get; private set; }
        internal (AgentDisplayToolPayloadReference Reference, bool Current, bool Pending,
            long PublishedThrough, long ReleasedThrough, long[] RecoverySequences, long Bytes)[] CaptureVersionOwnership()
        {
            lock (this.cutGate)
                return this.references.Select(pair => (pair.Key, pair.Value.Version.SourceCurrent,
                    pair.Value.Version.PendingPublication, pair.Value.Version.PublishedThrough,
                    pair.Value.Version.ReleasedThrough, pair.Value.Version.RecoverySequences.ToArray(),
                    pair.Value.Version.Capture.ByteEstimate)).ToArray();
        }
        internal long PendingReplayByteEstimate
        {
            get
            {
                lock (this.cutGate)
                    // Charge reference count too, so replay cannot pin the entire version bank
                    // while its tiny metadata entry blocks the publication that would evict it.
                    return this.pendingReferences.Sum(reference => Math.Max(
                        this.references[reference].Version.Capture.ByteEstimate,
                        MaximumRetainedVersionBytes / MaximumRetainedVersions));
            }
        }

        internal async Task<AgentSessionServerEvent> ProjectAsync(
            Func<ToolBodyOriginRegistration, AgentSessionServerEvent> project, Action? backpressure)
        {
            while (true)
            {
                Task capacity;
                lock (this.cutGate)
                {
                    capacity = this.VersionCapacityAsync();
                    this.admittingNewVersions = capacity.IsCompleted;
                    try
                    {
                        return project(this);
                    }
                    catch (VersionCapacityRequiredException) { }
                    finally { this.admittingNewVersions = true; }
                }
                backpressure?.Invoke();
                await capacity.ConfigureAwait(false);
            }
        }

        private void RetireCurrentVersion(RetainedVersion version)
        {
            if (!version.SourceCurrent) return;
            version.SourceCurrent = false;
            this.currentVersionCount--;
            this.currentVersionBytes -= version.Capture.ByteEstimate;
        }

        internal Task VersionCapacityAsync()
        {
            lock (this.cutGate)
            {
                if (this.cutReleased) return Task.CompletedTask;
                if (this.snapshotSequence > 0 && !replayRetains(this.snapshotSequence))
                    this.RunningMetadata = null;
                foreach (var reference in this.releasedRecoveryReferences.ToArray())
                {
                    var retained = this.references[reference];
                    retained.Version.RecoverySequences.RemoveWhere(sequence => !replayRetains(sequence));
                    if (retained.Version.ReleasedThrough >= retained.Version.PublishedThrough &&
                        !retained.Version.PendingPublication && retained.Version.RecoverySequences.Count == 0)
                        this.RemoveReference(reference, retained.Key, retained.Version);
                }
                return this.retainedVersionCount - this.currentVersionCount >= MaximumRetainedVersions ||
                    this.retainedVersionBytes - this.currentVersionBytes >= MaximumRetainedVersionBytes
                    ? this.versionCapacity.Task : Task.CompletedTask;
            }
        }

        internal void MarkPendingPublished(long sequence, bool recovery = false)
        {
            lock (this.cutGate)
            {
                foreach (var reference in this.pendingReferences)
                {
                    var version = this.references[reference].Version;
                    version.PublishedThrough = sequence;
                    version.PendingPublication = false;
                    if (recovery) version.RecoverySequences.Add(sequence);
                }
                this.pendingReferences.Clear();
                if (recovery) this.snapshotSequence = sequence;
            }
        }

        internal bool ReleaseReferences(RetireToolBodyReferences request)
        {
            if (request.ThroughSequence < 0 || request.References is not { Length: 1 } ||
                request.References[0] is not { } reference || reference.OriginId != this.Origin.Id)
                throw new RemoteAgentProtocolException("Reference retirement requires one exact version and its publication witness.");
            lock (this.cutGate)
            {
                ObjectDisposedException.ThrowIf(this.cutReleased, this);
                if (!this.references.TryGetValue(reference, out var retained))
                    return this.Origin.AuthenticatesReference(reference) ? true :
                        throw new RemoteAgentProtocolException("The private body reference was not issued by this origin.");
                if (retained.Version.PendingPublication || retained.Version.PublishedThrough > request.ThroughSequence)
                    return false;
                retained.Version.ReleasedThrough = request.ThroughSequence;
                this.RetireCurrentVersion(retained.Version);
                if (this.currentByOwner.TryGetValue(retained.Key.Owner, out var current))
                {
                    current.Remove(retained.Version);
                    if (current.Count == 0) this.currentByOwner.Remove(retained.Key.Owner);
                }
                retained.Version.RecoverySequences.RemoveWhere(sequence => !replayRetains(sequence));
                if (retained.Version.RecoverySequences.Count == 0)
                    this.RemoveReference(reference, retained.Key, retained.Version);
                else this.releasedRecoveryReferences.Add(reference);
                return true;
            }
        }

        private void RemoveReference(AgentDisplayToolPayloadReference reference,
            (Guid Owner, MessageOccurrence Message, ContentOccurrence Content) key, RetainedVersion version)
        {
            this.references.Remove(reference);
            this.releasedRecoveryReferences.Remove(reference);
            var versions = this.versions[key];
            versions.Remove(version);
            if (versions.Count == 0) this.versions.Remove(key);
            this.retainedVersionCount--;
            this.retainedVersionBytes -= version.Capture.ByteEstimate;
            this.RetireCurrentVersion(version);
            if (this.currentByOwner.TryGetValue(key.Owner, out var current))
            {
                current.Remove(version);
                if (current.Count == 0) this.currentByOwner.Remove(key.Owner);
            }
            version.Publication.Dispose();
            var available = this.versionCapacity;
            this.versionCapacity = new(TaskCreationOptions.RunContinuationsAsynchronously);
            available.TrySetResult();
        }

        internal AgentChatHistoryItem[] ProjectRunning(
            Guid owner, IReadOnlyList<AgentChatHistoryItem> items, IReadOnlyList<RunningMessageTokens> tokens)
        {
            var result = new AgentChatHistoryItem[items.Count];
            for (var message = 0; message < result.Length; message++)
            {
                var contents = items[message].Contents.Select((content, index) =>
                    this.ProjectContent(owner, tokens[message].Message, tokens[message].Contents[index], index, content)).ToArray();
                result[message] = items[message] with { Contents = contents };
            }
            return result;
        }

        internal RunningDeltaEnvelope ProjectDelta(Guid owner, RunningDeltaEnvelope envelope)
            => envelope with
            {
                Changes = envelope.Changes.Select(change => change with
                {
                    Contents = change.Contents.Select(content => content.OwnedValue is null ? content : content with
                    {
                        OwnedValue = this.ProjectContent(owner, change.Message, content.Content,
                            content.Index, content.OwnedValue),
                    }).ToArray(),
                }).ToArray(),
            };

        private AIContent ProjectContent(Guid owner, MessageOccurrence message,
            ContentOccurrence content, int index, AIContent value)
        {
            if (value is not (FunctionCallContent or FunctionResultContent)) return value;
            var captured = AgentChatPayloadCapture.RequireCapturedToolPayload(value);
            lock (this.cutGate)
            {
                if (this.cutReleased || this.Retirement is not null)
                    return value;
                var key = (owner, message, content);
                this.versions.TryGetValue(key, out var retained);
                var previous = retained?.LastOrDefault(version => version.SourceCurrent);
                if (previous is not null && (previous.LatestCaptureVersion == captured.Version ||
                    AgentChatPayloadCapture.SameCapturedToolPayload(previous.Capture.Value, captured.Value)))
                {
                    previous.LatestCaptureVersion = captured.Version;
                    previous.PendingPublication = true;
                    this.pendingReferences.Add(previous.Publication.Reference);
                    previous.ReleasedThrough = -1;
                    this.releasedRecoveryReferences.Remove(previous.Publication.Reference);
                    if (this.capturingRecoveryCut) this.QueueLiveBody(previous);
                    return previous.Publication.CreateProjection();
                }
                if (!this.admittingNewVersions) throw new VersionCapacityRequiredException();
                var revision = this.revisions.GetValueOrDefault(key) + 1;
                if (previous is not null)
                {
                    this.RetireCurrentVersion(previous);
                    this.currentByOwner[owner].Remove(previous);
                }
                var publication = this.Origin.RetainCaptured(
                    new(owner, message, content, revision, captured.Version), index, value);
                var version = new RetainedVersion(captured, publication, revision) { PendingPublication = true };
                this.QueueLiveBody(version);
                this.revisions[key] = revision;
                if (retained is null) this.versions.Add(key, retained = []);
                retained.Add(version);
                this.references.Add(publication.Reference, (key, version));
                this.pendingReferences.Add(publication.Reference);
                this.retainedVersionCount++;
                this.retainedVersionBytes += captured.ByteEstimate;
                this.currentVersionCount++;
                this.currentVersionBytes += captured.ByteEstimate;
                if (!this.currentByOwner.TryGetValue(owner, out var current))
                    this.currentByOwner.Add(owner, current = []);
                current.Add(version);
                return publication.CreateProjection();
            }
        }

        internal void CaptureCut((Guid Owner, AgentChatMessageCollection Items)[] running)
        {
            try { this.CaptureCutCore(running); }
            catch when (this.RunningMetadata is null)
            {
                this.ReleaseCut();
                throw;
            }
        }

        private void CaptureCutCore((Guid Owner, AgentChatMessageCollection Items)[] running)
        {
            lock (this.cutGate)
            {
                ObjectDisposedException.ThrowIf(this.cutReleased, this);
                var result = new JsonElement[running.Length];
                this.capturingRecoveryCut = true;
                try
                {
                    for (var index = 0; index < running.Length; index++)
                    {
                        var (ownerId, items) = running[index];
                        var tokens = items.CaptureTokens();
                        var messages = this.ProjectRunning(ownerId, items, tokens);
                        result[index] = JsonSerializer.SerializeToElement(new
                        {
                            RunId = ownerId.ToString("N"), Items = messages, Revision = items.Revision, Tokens = tokens,
                        }, AIJsonUtilities.DefaultOptions);
                    }
                }
                finally { this.capturingRecoveryCut = false; }
                this.RunningMetadata = result;
                this.HasInitialCut = true;
            }
        }

        internal void ReleaseCut()
        {
            lock (this.cutGate)
            {
                this.cutReleased = true;
                foreach (var version in this.versions.Values.SelectMany(value => value))
                    version.Publication.Dispose();
                this.versions.Clear();
                this.references.Clear();
                this.revisions.Clear();
                this.releasedRecoveryReferences.Clear();
                this.pendingReferences.Clear();
                this.pendingLiveBodies.Clear();
                this.currentByOwner.Clear();
                this.retainedVersionBytes = 0;
                this.retainedVersionCount = 0;
                this.currentVersionBytes = 0;
                this.currentVersionCount = 0;
                this.versionCapacity.TrySetResult();
            }
        }

        internal bool Matches(CanonicalReplayControlIdentity identity)
            => this.MatchesOrigin(identity) &&
                identity.AttachmentGenerationId == this.Binding.ReadOrigin.RecoveryAuthority!.AttachmentGenerationId;

        internal bool MatchesOrigin(CanonicalReplayControlIdentity identity)
            => this.Retirement is null && !this.Origin.IsRetiring &&
                identity.RuntimeEpoch == this.Binding.RuntimeEpoch &&
                identity.SnapshotId == this.Binding.ReadOrigin.SnapshotId &&
                identity.DisplayGeneration == this.Binding.ReadOrigin.Generation &&
                identity.AllocationId == this.Binding.ReadOrigin.AllocationId;

        public ValueTask DisposeAsync()
            => new(retire(this));
    }
}
