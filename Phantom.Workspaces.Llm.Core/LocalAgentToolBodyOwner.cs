using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm;

// Local presentation uses the same immutable archive/origin as remote publication, without transport authority.
internal sealed class LocalAgentToolBodyOwner(
    AgentToolBodyOrigin origin, string sessionId,
    Action<IReadOnlyList<AgentDisplayToolPayloadReference>> retireCache) : IAgentToolBodyOwner
{
    private AgentToolBodyOrigin activeOrigin = origin;
    internal const long MaximumSupersededBytes = 8 * 1024 * 1024;
    private const int MaximumSupersededCount = 4096;
    internal sealed class Version(
        AgentDisplayToolPayloadArchive.Identity identity, AgentToolBodyOrigin.Publication publication,
        AgentChatPayloadCapture.CapturedToolPayload capture, long bytes)
    {
        internal readonly AgentDisplayToolPayloadArchive.Identity Identity = identity;
        internal readonly AgentToolBodyOrigin.Publication Publication = publication;
        internal readonly long Bytes = bytes;
        internal readonly AgentChatPayloadCapture.CapturedToolPayload Capture = capture;
        internal bool SourceReleased;
        internal bool Current = true;
        internal bool Received;
        internal int Pins;
    }

    private readonly object gate = new();
    private readonly Dictionary<(Guid Owner, MessageOccurrence Message, ContentOccurrence Content), Version> current = [];
    private readonly Dictionary<AgentDisplayToolPayloadReference, Version> retained = [];
    private readonly HashSet<Version> pendingReceipts = [];
    private TaskCompletionSource capacity = NewSignal();
    private TaskCompletionSource drained = NewSignal();
    private Task? retirement;
    private bool closing;
    private Task? sourceRetirement;
    private bool sourceSealed;
    private long supersededBytes;
    private int supersededCount;
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int RetainedCount { get { lock (this.gate) return this.retained.Count; } }
    internal int SupersededCount { get { lock (this.gate) return this.supersededCount; } }
    internal long SupersededBytes { get { lock (this.gate) return this.supersededBytes; } }
    internal long ProjectedContents { get; private set; }
    internal long ProjectedMetadataByteEstimate { get; private set; }
    internal Action? BeforeReadCapture { get; set; }
    internal Action? SourceReleaseObserved { get; set; }
    internal Func<Task>? RestartPublicationDrain { get; set; }
    internal CancellationToken SourceLifetimeToken => this.activeOrigin.LifetimeToken;
    internal AgentDisplayToolPayloadReference[] CurrentReferences()
    {
        lock (this.gate) return this.current.Values.Select(version => version.Publication.Reference)
            .OrderBy(reference => reference.ContentIndex).ToArray();
    }

    internal AgentToolBodyPromotionTransfer? ProvePromotion(
        AgentChatHistoryPromotion promotion, int index, AgentDisplayToolPayloadReference reference,
        Predicate<AgentDisplayToolPayloadReference>? isMaterialized = null)
    {
        if (promotion.Owner.OwnedItems.Revision != promotion.Revision ||
            index < 0 || index >= promotion.Tokens.Contents.Count ||
            promotion.Payloads.Length != promotion.Tokens.Contents.Count ||
            promotion.Payloads[index] is not { } payload || reference.ContentIndex != index ||
            reference.Revision < 1 || reference.OriginId is not null ||
            !promotion.PayloadReferences.Contains(reference) ||
            AgentChatPayloadCapture.RequireCapturedToolPayload(payload.Value).Version != payload.Version)
            return null;
        var key = (promotion.Owner.PresentationOwnerId, promotion.Tokens.Message, promotion.Tokens.Contents[index]);
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.closing, this);
            if (!this.current.TryGetValue(key, out var previous) ||
                previous.Publication.Reference.OriginId != this.activeOrigin.Id ||
                previous.Identity.CaptureVersion != previous.Capture.Version ||
                isMaterialized is not null && !isMaterialized(previous.Publication.Reference) ||
                payload.Version != previous.Capture.Version &&
                    !AgentChatPayloadCapture.SameCapturedToolPayload(previous.Capture.Value, payload.Value))
                return null;
            // Compare only the two owned frozen captures for this promoted body.
            // Unproven mutable producer references never authorize this handoff.
            return new(key.Item1, promotion.Revision, key.Message, key.Item3,
                previous.Capture.Version, payload.Version, previous.Publication.Reference, reference);
        }
    }

    internal Task CapacityAsync()
    {
        lock (this.gate)
            return this.supersededBytes >= MaximumSupersededBytes || this.supersededCount >= MaximumSupersededCount
                ? this.capacity.Task : Task.CompletedTask;
    }

    internal AgentChatHistoryItem[] ProjectSnapshot(Guid owner, IReadOnlyList<AgentChatHistoryItem> items,
        IReadOnlyList<RunningMessageTokens> tokens, bool replaceOwner = true)
    {
        if (items.Count != tokens.Count) throw new InvalidDataException("Local running cut lost its occurrence receipts.");
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.closing, this);
            ObjectDisposedException.ThrowIf(this.sourceSealed, this);
            HashSet<(Guid Owner, MessageOccurrence Message, ContentOccurrence Content)> cut = [];
            var result = new AgentChatHistoryItem[items.Count];
            for (var row = 0; row < items.Count; row++)
            {
                if (items[row].Contents.Count != tokens[row].Contents.Count)
                    throw new InvalidDataException("Local running content lost its occurrence receipts.");
                var contents = new AIContent[items[row].Contents.Count];
                for (var index = 0; index < contents.Length; index++)
                {
                    var key = (owner, tokens[row].Message, tokens[row].Contents[index]);
                    cut.Add(key);
                    contents[index] = this.ProjectContent(key, index, items[row].Contents[index]);
                }

                result[row] = items[row] with { Contents = contents };
            }
            foreach (var key in this.current.Keys.Where(key => key.Owner == owner && !cut.Contains(key) &&
                (replaceOwner || tokens.Any(token => token.Message == key.Message))).ToArray())
                this.RemoveCurrent(key);
            return result;
        }
    }

    internal AgentLiveToolBody.Body PromotionBody(AgentToolBodyPromotionTransfer proof)
    {
        lock (this.gate)
        {
            var version = this.retained[proof.PreviousReference];
            if (version.Capture.Version != proof.PreviousCaptureVersion)
                throw new InvalidDataException("Promotion lost its exact frozen body.");
            return new(proof.Reference, version.Capture.Value, version.Capture.Version);
        }
    }

    internal RunningDeltaEnvelope ProjectDelta(Guid owner, RunningDeltaEnvelope envelope,
        IReadOnlyDictionary<MessageOccurrence, RunningMessageTokens> snapshots)
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.closing, this);
            ObjectDisposedException.ThrowIf(this.sourceSealed, this);
            return envelope with { Changes = envelope.Changes.Select(change =>
            {
                if (change.Kind == RunningMessageChangeKind.Remove)
                    foreach (var key in this.current.Keys.Where(key => key.Owner == owner && key.Message == change.Message).ToArray())
                        this.RemoveCurrent(key);
                if (!change.IsContentDelta && change.Item is { } snapshot)
                    return change with { Item = this.ProjectSnapshot(owner, [snapshot], [snapshots[change.Message]], false)[0] };
                return change with { Contents = change.Contents.Select(content =>
                {
                    var key = (owner, change.Message, content.Content);
                    if (content.Kind == RunningContentChangeKind.Remove) this.RemoveCurrent(key);
                    return content.OwnedValue is null ? content : content with
                    {
                        OwnedValue = this.ProjectContent(key, content.Index, content.OwnedValue),
                    };
                }).ToArray() };
            }).ToArray() };
        }
    }

    private AIContent ProjectContent((Guid Owner, MessageOccurrence Message, ContentOccurrence Content) key,
        int index, AIContent value)
    {
        this.ProjectedContents++;
        if (AgentDisplayHistorySerialization.LazyPayloadReference(value) is { } reference)
        {
            if (reference.OriginId is null) this.RemoveCurrent(key);
            else if (reference.OriginId != this.activeOrigin.Id ||
                !this.current.TryGetValue(key, out var owned) || owned.Publication.Reference != reference)
                throw new InvalidDataException("A local projection crossed its actual body occurrence or origin.");
            return this.RecordMetadata(value);
        }
        if (value is not (FunctionCallContent or FunctionResultContent))
        {
            this.RemoveCurrent(key);
            return this.RecordMetadata(value);
        }
        var captured = AgentChatPayloadCapture.RequireCapturedToolPayload(value);
        var identity = new AgentDisplayToolPayloadArchive.Identity(
            key.Owner, key.Message, key.Content, captured.Version, captured.Version);
        if (this.current.TryGetValue(key, out var previous) &&
            (previous.Identity == identity ||
             AgentChatPayloadCapture.SameCapturedToolPayload(previous.Capture.Value, captured.Value)))
            return this.RecordMetadata(previous.Publication.CreateProjection(live: true));
        this.RemoveCurrent(key);
        var publication = this.activeOrigin.RetainCaptured(identity, index, value);
        var version = new Version(identity, publication, captured, captured.ByteEstimate);
        this.current.Add(key, version);
        this.retained.Add(publication.Reference, version);
        return this.RecordMetadata(publication.CreateProjection(live: true));
    }

    private AIContent RecordMetadata(AIContent content)
    {
        this.ProjectedMetadataByteEstimate += AgentChatPayloadCapture.Estimate(content);
        return content;
    }

    private void RemoveCurrent((Guid Owner, MessageOccurrence Message, ContentOccurrence Content) key)
    {
        if (!this.current.Remove(key, out var version)) return;
        version.Current = false;
        this.supersededBytes += version.Bytes;
        this.supersededCount++;
        this.pendingReceipts.Add(version);
    }

    internal void RemoveOwner(Guid owner)
    {
        lock (this.gate)
            foreach (var key in this.current.Keys.Where(key => key.Owner == owner).ToArray()) this.RemoveCurrent(key);
    }

    internal void RemoveMessages(Guid owner, IEnumerable<MessageOccurrence> messages)
    {
        var removed = messages.ToHashSet();
        lock (this.gate)
            foreach (var key in this.current.Keys.Where(key => key.Owner == owner && removed.Contains(key.Message)).ToArray())
                this.RemoveCurrent(key);
    }

    internal Version[] CaptureRetirements()
    {
        lock (this.gate)
        {
            var result = this.pendingReceipts.ToArray();
            this.pendingReceipts.Clear();
            return result;
        }
    }

    internal void Acknowledge(Version[] receipt)
    {
        List<AgentDisplayToolPayloadReference> removed = [];
        lock (this.gate)
            foreach (var version in receipt)
            {
                version.Received = true;
                this.ReleaseIfRetired(version, removed);
            }
        if (removed.Count != 0) retireCache(removed);
    }

    private void ReleaseIfRetired(Version version, List<AgentDisplayToolPayloadReference> removed)
    {
        if (version.Current || !version.Received || version.Pins != 0) return;
        var reference = version.Publication.Reference;
        if (!this.retained.Remove(reference)) return;
        this.supersededBytes -= version.Bytes;
        this.supersededCount--;
        version.Publication.Dispose();
        removed.Add(reference);
        if (this.supersededBytes < MaximumSupersededBytes && this.supersededCount < MaximumSupersededCount)
        {
            var previous = this.capacity;
            this.capacity = NewSignal();
            previous.TrySetResult();
        }
        if (this.closing && this.retained.Count == 0) this.drained.TrySetResult();
    }

    public IDisposable RetainReference(AgentDisplayToolPayloadReference reference)
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.closing, this);
            if (!this.retained.TryGetValue(reference, out var version))
                throw new KeyNotFoundException("The local presentation does not own this exact body version.");
            version.Pins++;
            return new Pin(this, version);
        }
    }

    private sealed class Pin(LocalAgentToolBodyOwner owner, Version version) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) != 0) return;
            List<AgentDisplayToolPayloadReference> removed = [];
            lock (owner.gate)
            {
                version.Pins--;
                owner.ReleaseIfRetired(version, removed);
            }
            if (removed.Count != 0) owner.RetireCache(removed);
        }
    }

    private void RetireCache(IReadOnlyList<AgentDisplayToolPayloadReference> references) => retireCache(references);

    public async Task<AIContent> ReadAsync(AgentDisplayToolPayloadReference reference, CancellationToken cancellationToken)
    {
        using var pin = this.RetainReference(reference);
        Version version;
        AgentToolBodyOrigin.ReadOperation? operation;
        lock (this.gate)
        {
            version = this.retained[reference];
            operation = version.SourceReleased ? null : this.activeOrigin.AcquireRead(new()
            {
                AgentSessionId = sessionId, Payload = reference,
            }, cancellationToken);
        }
        using (operation)
            return await Task.Run(() => operation is not null
                ? operation.Capture(cancellationToken, this.BeforeReadCapture)
                : AgentChatPayloadCapture.Capture(version.Capture.Value).Value, cancellationToken).ConfigureAwait(false);
    }

    internal Task ReleaseSourceForRestartAsync()
    {
        Task retirement;
        Action? observed;
        lock (this.gate)
        {
            if (this.sourceRetirement is not null) return this.sourceRetirement;
            this.sourceSealed = true;
            // Exact immutable captures stay under this owner; only the old archive's leases transfer.
            foreach (var version in this.retained.Values)
            {
                version.SourceReleased = true;
                version.Publication.Dispose();
            }
            var originRetirement = this.activeOrigin.SealForRestartAsync().AsTask();
            retirement = this.sourceRetirement = Task.Run(async () =>
            {
                await originRetirement.ConfigureAwait(false);
                if (this.RestartPublicationDrain is { } drain) await drain().ConfigureAwait(false);
            });
            observed = this.SourceReleaseObserved;
        }
        observed?.Invoke();
        return retirement;
    }

    internal void AdoptSource(AgentToolBodyOrigin replacement, string replacementSessionId)
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.closing, this);
            if (!this.sourceSealed || this.sourceRetirement?.IsCompletedSuccessfully != true)
                throw new InvalidOperationException("Local source adoption requires actual prior-source retirement.");
            if (replacementSessionId != sessionId || replacement.CanonicalStreamId != this.activeOrigin.CanonicalStreamId)
                throw new InvalidDataException("Local body adoption crossed its session or immutable stream.");
            this.activeOrigin = replacement;
            this.sourceRetirement = null;
            this.sourceSealed = false;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (this.gate)
        {
            if (this.retirement is not null) return new(this.retirement);
            this.closing = true;
            foreach (var key in this.current.Keys.ToArray()) this.RemoveCurrent(key);
            this.pendingReceipts.Clear();
            if (this.retained.Count == 0) this.drained.TrySetResult();
            return new(this.retirement = this.DrainAsync(this.retained.Values.ToArray()));
        }
    }

    private async Task DrainAsync(Version[] finalReceipt)
    {
        await Task.Yield();
        this.Acknowledge(finalReceipt);
        await this.drained.Task.ConfigureAwait(false);
        await this.activeOrigin.DisposeAsync().ConfigureAwait(false);
    }
}
