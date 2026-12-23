using System.Collections.Specialized;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm;

/// <summary>
/// Joins the immutable pre-runtime store prefix to explicitly published runtime occurrences.
/// SDK persistence is deliberately not the live presentation producer: its coalescing differs
/// from the conflator, particularly across steering boundaries.
/// </summary>
internal sealed class AgentChatPresentationSource : IAgentChatPresentationSource, IAsyncDisposable
{
    internal sealed record Row(AgentDisplayHistoryPosition Position, AgentChatHistoryItem Item,
        AgentChatHistoryPromotion? Promotion, long Revision = 1, AgentDisplayHistoryMessage? Projection = null);
    internal sealed record Append(Row[] Rows, NotifyCollectionChangedAction Action = NotifyCollectionChangedAction.Add,
        int OldIndex = -1, int NewIndex = -1, int OldCount = 0,
        Task? Durability = null, AgentCanonicalHistoryCursor? Before = null, AgentCanonicalHistoryCursor? After = null,
        Action? Applied = null, Action<Exception>? Rejected = null)
    {
        internal AgentCanonicalHistoryUnavailableRow[] UnavailableRows { get; init; } = [];
        internal bool RequireResolvedTransients { get; init; }
        internal int RowCount => checked(this.Rows.Length + this.UnavailableRows.Length);
    }
    internal sealed record SourceSlot(AgentDisplayHistoryPosition Position, Row? Row = null, long Revision = 1);

    private readonly IAgentDisplayHistoryStore store;
    private readonly AgentChatHistoryCollection history;
    private readonly object gate = new();
    private ImmutableList<SourceSlot>? order;
    private ImmutableList<SourceSlot>? originalOrder;
    private readonly Dictionary<(string Occurrence, long Revision), Row> revisions = [];
    private readonly Dictionary<long, AgentCanonicalContentReference> canonicalContentVersions = [];
    private readonly AgentDisplayToolPayloadArchive privateToolPayloads = new();
    private sealed class PromotionRows
    {
        internal ImmutableList<(int Index, Row Row)> Rows = [];
    }

    private readonly ConditionalWeakTable<AgentChatRunningItem, PromotionRows> promotions = new();
    private readonly ConditionalWeakTable<NotifyCollectionChangedEventArgs, Append> canonicalChanges = new();
    private readonly HashSet<Subscription> subscriptions = [];
    private readonly ConditionalWeakTable<LocalAgentToolBodyOwner, object> localToolBodyOwners = new();
    private bool retainLocalReferencesForRestart;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource<AgentDisplayHistorySnapshot> bootstrap =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<AgentDisplayHistorySnapshot> restoreFence =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool capturing;
    private bool retired;
    private Exception? failure;
    private Task? disposal;
    private AgentDisplayHistorySnapshot? prefixFence;
    private long publicationRevision;
    private readonly Guid writerId = Guid.NewGuid();
    private readonly IAgentCanonicalHistoryStore? canonical;
    private AgentCanonicalHistoryHead? canonicalHead;
    private AgentCanonicalHistoryCursor? canonicalCursor;
    private Task canonicalWrites = Task.CompletedTask;
    private readonly Dictionary<long, Task> canonicalWriteReceipts = [];
    private readonly Dictionary<(string Occurrence, long Revision), long> pendingCanonicalBodies = [];
    private int pendingCanonicalWrites;
    private IDisposable? canonicalCapacity;
    // Logical promotion metadata visits, not heap/allocation or whole-pipeline work.
    internal long PromotionQueryWork { get; private set; }
    internal long PromotionMutationWork { get; private set; }
    internal long PromotionSnapshotWork { get; private set; }
    internal long CapturedSourceRows { get; private set; }
    internal long CapturedSourceByteEstimate { get; private set; }
    internal long CapturedSourceContentVisits { get; private set; }
    internal long PrivateToolPayloadCaptures => this.privateToolPayloads.Captures;
    internal ProjectionOwnershipSnapshot PrivateToolPayloadOwnership => this.privateToolPayloads.Ownership;
    internal ProjectionOwnershipSnapshot PrivateToolPayloadLeaseOwnership => this.privateToolPayloads.LeaseOwnership;

    internal AgentChatPresentationSource(IAgentDisplayHistoryStore store, AgentChatHistoryCollection history)
    {
        this.store = store;
        this.history = history;
        this.canonical = store as IAgentCanonicalHistoryStore;
        ProjectionCompletion.ObserveFault(this.bootstrap.Task);
        ProjectionCompletion.ObserveFault(this.restoreFence.Task);
        ((INotifyCollectionChanged)history).CollectionChanged += this.HistoryChanged;
    }

    internal async Task InitializeAsync(string sessionId, CancellationToken cancellationToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.lifetime.Token);
        cancellationToken = operation.Token;
        AgentDisplayHistorySnapshot? snapshot = null;
        try
        {
            if (this.canonical is { } canonical)
            {
                var previous = await canonical.ReadCanonicalHeadAsync(sessionId, cancellationToken).ConfigureAwait(false);
                this.canonicalHead = await canonical.ClaimCanonicalWriterAsync(sessionId, previous,
                    this.writerId, cancellationToken).ConfigureAwait(false);
                this.canonicalHead = await canonical.DiscardTransientCanonicalHistoryAsync(
                    this.canonicalHead, cancellationToken).ConfigureAwait(false);
                if (this.canonicalHead.Cursor.Version != 0 && this.store is IAgentCanonicalHistoryIngestionStore ingestion)
                    this.canonicalHead = await ingestion.AdoptPendingCanonicalHistoryAsync(
                        this.canonicalHead, includeNewOccurrences: true, cancellationToken).ConfigureAwait(false);
                this.canonicalCursor = this.canonicalHead.Cursor;
                this.canonicalCapacity = this.history.RegisterProjectionCapacity(() =>
                {
                    // Capacity bounds the producer backlog; snapshot/publication durability is
                    // acknowledged separately and must not delay each inline host note.
                    lock (this.gate)
                        return this.pendingCanonicalWrites >= 32 || this.canonicalWrites.IsFaulted
                            ? this.canonicalWrites : Task.CompletedTask;
                });
                if (this.canonicalCursor.Version != 0)
                {
                    snapshot = await canonical.OpenCanonicalSnapshotAsync(sessionId, this.canonicalCursor,
                        cancellationToken).ConfigureAwait(false);
                    this.InstallBaseline(snapshot);
                    return;
                }
            }
            try
            {
                snapshot = await this.store.OpenDisplayHistoryAsync(new() { AgentSessionId = sessionId },
                    cancellationToken).ConfigureAwait(false);
                if (snapshot.Count != 0 && snapshot.LastPosition is null)
                    throw new InvalidDataException("Display store did not return its immutable prefix fence.");
            }
            finally
            {
                if (snapshot is not null)
                    await this.store.ReleaseDisplayHistoryAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
            }
            if (snapshot.Count == 0 && this.canonical is not null)
            {
                this.canonicalHead = await this.canonical.CommitCanonicalHistoryAsync(new(sessionId, this.writerId,
                    Guid.NewGuid(), this.canonicalCursor!, new(NotifyCollectionChangedAction.Reset, -1, -1, 0, [])),
                    cancellationToken).ConfigureAwait(false);
                this.canonicalCursor = this.canonicalHead.Cursor;
                snapshot = await this.canonical.OpenCanonicalSnapshotAsync(sessionId, this.canonicalCursor,
                    cancellationToken).ConfigureAwait(false);
            }
            if (this.canonical is not null && snapshot.CanonicalCursor is null && snapshot.Count != 0)
            {
                // The caller must restore/seed this legacy fence before it can become a
                // public canonical cut. Initialize cannot await its caller's restore.
                lock (this.gate) this.prefixFence = snapshot;
                this.restoreFence.TrySetResult(snapshot);
            }
            else this.InstallBaseline(snapshot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            this.bootstrap.TrySetCanceled(cancellationToken);
            this.restoreFence.TrySetCanceled(cancellationToken);
            throw;
        }
        catch (Exception error)
        {
            lock (this.gate) this.failure = error;
            this.bootstrap.TrySetException(error);
            this.restoreFence.TrySetException(error);
        }
    }

    private void InstallBaseline(AgentDisplayHistorySnapshot snapshot)
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.retired, this);
            this.prefixFence = snapshot;
            this.restoreFence.TrySetResult(snapshot);
            this.bootstrap.TrySetResult(snapshot);
        }
    }

    internal void BeginRuntimePublication()
    {
        lock (this.gate)
        {
            if (this.failure is null)
            {
                if (this.prefixFence is null || this.prefixFence.Count != 0 && this.order is null)
                    throw new InvalidOperationException("Runtime publication requires paired store restore receipts.");
                this.order ??= ImmutableList<SourceSlot>.Empty;
            }
            this.capturing = true;
        }
    }

    internal AgentChatHistoryOccurrence[] CaptureOccurrences()
    {
        lock (this.gate)
            return (this.order ?? throw new InvalidOperationException("Canonical restore receipts are not bound."))
                .Select(slot => new AgentChatHistoryOccurrence(slot.Position.Occurrence, slot.Revision)).ToArray();
    }

    internal async Task<AgentDisplayRestoreMessage[]?> ReadRestoreAsync(CancellationToken cancellationToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.lifetime.Token);
        cancellationToken = operation.Token;
        try { return await this.ReadRestoreCoreAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            this.bootstrap.TrySetCanceled(cancellationToken);
            throw;
        }
        catch (Exception error)
        {
            lock (this.gate) this.failure ??= error;
            this.bootstrap.TrySetException(error);
            throw;
        }
    }

    private async Task<AgentDisplayRestoreMessage[]?> ReadRestoreCoreAsync(CancellationToken cancellationToken)
    {
        if (this.failure is not null) return null;
        var fence = await this.restoreFence.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (fence.CanonicalCursor is not null)
            return await this.ReadCanonicalRestoreAsync(fence, cancellationToken).ConfigureAwait(false);
        if (this.store is not IAgentDisplayHistoryPrefixStore prefix)
        {
            if (this.canonical is not null)
                throw new InvalidOperationException("Canonical legacy bootstrap requires paired restore receipts.");
            return null;
        }
        var lease = await prefix.OpenDisplayHistoryAsync(new()
        {
            AgentSessionId = fence.AgentSessionId, DisplayHistoryFence = fence,
        }, cancellationToken).ConfigureAwait(false);
        try
        {
            if (lease.Count == 0)
            {
                var receipts = await prefix.ReadDisplayRestoreAsync(lease, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (receipts.Length != 0)
                    throw new InvalidDataException("Paired runtime restore did not preserve its empty fenced occurrences.");
                lock (this.gate) this.originalOrder = this.order = ImmutableList<SourceSlot>.Empty;
                return receipts;
            }
            var restored = await Task.Run(async () =>
            {
                var receipts = await prefix.ReadDisplayRestoreAsync(lease, cancellationToken).ConfigureAwait(false);
                if (receipts.LongLength != lease.Count ||
                    receipts.Select(row => row.Position.Occurrence).Distinct(StringComparer.Ordinal).LongCount() != lease.Count)
                    throw new InvalidDataException("Paired runtime restore did not preserve its complete fenced occurrences.");
                return receipts;
            }, cancellationToken).ConfigureAwait(false);
            if (this.canonical is not null)
            {
                var seed = restored.Select(row => new AgentCanonicalHistoryRow(new(row.Position, 1),
                    row.Message)).ToArray();
                var seededHead = await this.canonical.CommitCanonicalHistoryAsync(new(fence.AgentSessionId,
                    this.writerId, Guid.NewGuid(), this.canonicalCursor!,
                    new(NotifyCollectionChangedAction.Reset, -1, -1, 0, seed)), cancellationToken).ConfigureAwait(false);
                this.canonicalHead = seededHead;
                if (this.store is IAgentCanonicalHistoryIngestionStore ingestion)
                    this.canonicalHead = await ingestion.AdoptPendingCanonicalHistoryAsync(
                        this.canonicalHead, includeNewOccurrences: false, cancellationToken).ConfigureAwait(false);
                lock (this.gate) this.canonicalCursor = this.canonicalHead.Cursor;
                var baseline = await this.canonical.OpenCanonicalSnapshotAsync(fence.AgentSessionId,
                    this.canonicalHead.Cursor, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (baseline.CanonicalCursor != this.canonicalHead.Cursor || baseline.Count != this.canonicalHead.Count)
                    throw new InvalidDataException("Canonical baseline does not match its accepted head.");
                // The accepted reset contains these exact revision-one occurrences in this order.
                // Ingress acknowledgement can reuse them only while the entire accepted head is unchanged.
                if (this.canonicalHead != seededHead)
                    restored = await this.ReadCanonicalRestoreAsync(baseline, cancellationToken).ConfigureAwait(false);
                else
                {
                    if (baseline.Count != restored.Length)
                        throw new InvalidDataException("Canonical reset did not preserve its complete seed.");
                    for (var index = 0; index < restored.Length; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var row = restored[index];
                        if (row.Position.Sequence != index)
                            restored[index] = row with { Position = row.Position with { Sequence = index } };
                    }
                    var order = restored.Select(row => new SourceSlot(row.Position)).ToImmutableList();
                    lock (this.gate) this.originalOrder = this.order = order;
                }
                this.InstallBaseline(baseline);
            }
            else
            {
                var order = restored.Select(row => new SourceSlot(row.Position)).ToImmutableList();
                lock (this.gate) this.originalOrder = this.order = order;
            }
            return restored;
        }
        finally { await prefix.ReleaseDisplayHistoryAsync(lease, CancellationToken.None).ConfigureAwait(false); }
    }

    private async Task<AgentDisplayRestoreMessage[]> ReadCanonicalRestoreAsync(
        AgentDisplayHistorySnapshot fence, CancellationToken cancellationToken)
    {
        var cursor = fence.CanonicalCursor
            ?? throw new InvalidDataException("Canonical restore requires its immutable cursor.");
        var receipts = new AgentDisplayRestoreMessage[checked((int)fence.Count)];
        var slots = new SourceSlot[receipts.Length];
        AgentDisplayHistoryPosition? before = null;
        do
        {
            var page = await this.canonical!.ReadCanonicalPageAsync(new() { Snapshot = fence, Before = before },
                cancellationToken).ConfigureAwait(false);
            foreach (var row in page.Messages)
            {
                var message = await this.canonical.ReadCanonicalMessageAsync(fence.AgentSessionId, cursor.StreamId,
                    new(row.Position, row.Revision), cancellationToken).ConfigureAwait(false);
                var index = checked((int)row.Position.Sequence);
                if (index < 0 || index >= receipts.Length || receipts[index] is not null)
                    throw new InvalidDataException("Canonical restore returned an invalid immutable rank.");
                receipts[index] = new(row.Position, message);
                slots[index] = new(row.Position, Revision: row.Revision);
            }
            before = page.Continuation;
        } while (before is not null);
        if (receipts.Any(row => row is null))
            throw new InvalidDataException("Canonical restore did not reach its complete immutable cut.");
        lock (this.gate) this.originalOrder = this.order = slots.ToImmutableList();
        return receipts;
    }

    private void HistoryChanged(object? sender, NotifyCollectionChangedEventArgs change)
    {
        lock (this.gate)
        {
            if (!this.capturing || this.retired || this.failure is not null) return;
            this.ApplyCanonicalChange(change);
        }
    }

    internal Append? CaptureCanonicalChange(NotifyCollectionChangedEventArgs change)
    {
        lock (this.gate)
            return this.canonicalChanges.TryGetValue(change, out var captured) ? captured : null;
    }

    private void ApplyCanonicalChange(NotifyCollectionChangedEventArgs change)
    {
        var current = this.order ?? ImmutableList<SourceSlot>.Empty;
        var previousCount = current.Count;
        var reset = change as AgentChatHistoryResetEventArgs;
        var items = change.Action == NotifyCollectionChangedAction.Reset
            ? reset?.Items ?? [] : change.NewItems?.Cast<AgentChatHistoryItem>().ToArray() ?? [];
        var oldCount = change.OldItems?.Count ?? 0;
        // A move addresses the existing immutable range; no message body is republished.
        var rows = new Row[change.Action == NotifyCollectionChangedAction.Move ? 0 : items.Length];
        var retained = reset?.Occurrences is null ? null :
            current.ToDictionary(slot => slot.Position.Occurrence, StringComparer.Ordinal);
        for (var index = 0; index < rows.Length; index++)
        {
            SourceSlot? previous = change.Action == NotifyCollectionChangedAction.Replace
                ? current[change.OldStartingIndex + index] : null;
            if (reset?.Occurrences?[index] is { } receipt)
            {
                if (!retained!.TryGetValue(receipt.Occurrence, out previous) || receipt.Revision != previous.Revision)
                    throw new InvalidDataException("Reset receipt does not address the accepted occurrence revision.");
                if (previous.Row is { } capturedRow)
                {
                    rows[index] = capturedRow;
                    continue;
                }
            }
            var item = items[index];
            var position = previous?.Position ?? new AgentDisplayHistoryPosition
            {
                Sequence = checked((this.prefixFence?.LastPosition?.Sequence ?? -1) + this.revisions.Count + 1),
                Occurrence = Guid.NewGuid().ToString("N"),
            };
            var revision = previous?.Revision ?? 1;
            if (change.Action == NotifyCollectionChangedAction.Replace) revision = checked(revision + 1);
            var promotion = (change as AgentChatHistoryPromotionEventArgs)?.Promotions[index]?.Capture();
            var captured = AgentChatPayloadCapture.CaptureMessage(item);
            if (promotion is not null)
                promotion = promotion with
                {
                    Payloads = captured.Value.Contents.Select(content =>
                        content is FunctionCallContent or FunctionResultContent
                            ? AgentChatPayloadCapture.RequireCapturedToolPayload(content) : null).ToImmutableArray(),
                };
            this.CapturedSourceRows++;
            this.CapturedSourceByteEstimate += captured.Bytes;
            this.CapturedSourceContentVisits += item.Contents.Count;
            rows[index] = new(position, captured.Value, promotion, revision);
            if (change.Action != NotifyCollectionChangedAction.Move &&
                !(reset?.Occurrences?[index] is not null))
                this.revisions[(position.Occurrence, revision)] = rows[index] with { Promotion = null };
        }
        var slots = rows.Select(row => new SourceSlot(row.Position, row with { Promotion = null }, row.Revision)).ToArray();
        switch (change.Action)
        {
            case NotifyCollectionChangedAction.Add:
                current = current.InsertRange(change.NewStartingIndex, slots);
                break;
            case NotifyCollectionChangedAction.Replace:
                current = current.RemoveRange(change.OldStartingIndex, oldCount)
                    .InsertRange(change.NewStartingIndex, slots);
                break;
            case NotifyCollectionChangedAction.Remove:
                current = current.RemoveRange(change.OldStartingIndex, oldCount);
                break;
            case NotifyCollectionChangedAction.Move:
                var moved = current.GetRange(change.OldStartingIndex, oldCount);
                current = current.RemoveRange(change.OldStartingIndex, oldCount).InsertRange(change.NewStartingIndex, moved);
                break;
            case NotifyCollectionChangedAction.Reset:
                current = slots.ToImmutableList();
                break;
        }
        this.order = current;
        this.publicationRevision = checked(this.publicationRevision + 1);
        var before = this.canonicalCursor;
        Task? durability = null;
        if (this.canonical is not null)
        {
            var newlyCapturedParts = new Dictionary<long, AgentCanonicalContentReference>();
            var persisted = change.Action == NotifyCollectionChangedAction.Move ? [] : rows.Select((row, index) =>
            {
                var occurrence = new AgentCanonicalHistoryOccurrence(row.Position, row.Revision,
                    row.Promotion is { } promotion ? new(promotion.Owner.PresentationOwnerId, promotion.Revision,
                        promotion.Tokens.Message.Value, promotion.Tokens.Contents.Select(content => content.Value).ToArray(),
                        promotion.Tokens.LastContent) : null, row.Item.IsTransient);
                if (reset?.Occurrences?[index] is not null) return new AgentCanonicalHistoryRow(occurrence, null);
                var references = new AgentCanonicalContentReference?[row.Item.Contents.Count];
                if (!row.Item.IsTransient)
                    for (var content = 0; content < references.Length; content++)
                        if (row.Item.Contents[content] is FunctionCallContent or FunctionResultContent)
                        {
                            var payload = AgentChatPayloadCapture.RequireCapturedToolPayload(row.Item.Contents[content]);
                            if (this.canonicalContentVersions.TryGetValue(payload.Version, out var reference))
                                references[content] = reference;
                            else newlyCapturedParts.TryAdd(payload.Version,
                                new(row.Position.Occurrence, row.Revision, content));
                        }
                var message = ToMessage(row);
                rows[index] = row with { Projection = AgentCanonicalHistoryLedger.CreateProjection(message, occurrence, references) };
                return new AgentCanonicalHistoryRow(occurrence, message) { ContentReferences = references };
            }).ToArray();
            // Parts in this mutation are not durable targets for another slot in the same mutation.
            foreach (var part in newlyCapturedParts)
                this.canonicalContentVersions.TryAdd(part.Key, part.Value);
            if (change.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Replace or
                NotifyCollectionChangedAction.Reset)
                for (var index = 0; index < rows.Length; index++)
                {
                    var position = change.Action == NotifyCollectionChangedAction.Reset ? index : change.NewStartingIndex + index;
                    this.order = this.order.SetItem(position,
                        new(rows[index].Position, rows[index] with { Promotion = null }, rows[index].Revision));
                    this.revisions[(rows[index].Position.Occurrence, rows[index].Revision)] =
                        rows[index] with { Promotion = null };
                }
            var request = new AgentCanonicalHistoryWrite(this.prefixFence!.AgentSessionId, this.writerId,
                Guid.NewGuid(), before!, new(change.Action, change.OldStartingIndex, change.NewStartingIndex,
                    oldCount, persisted));
            this.canonicalCursor = before! with { Version = checked(before.Version + 1) };
            this.pendingCanonicalWrites++;
            durability = this.canonicalWrites = this.PersistCanonicalAsync(this.canonicalWrites, request);
            this.canonicalWriteReceipts.Add(this.canonicalCursor.Version, durability);
            foreach (var row in persisted)
                if (row.Message is not null)
                    this.pendingCanonicalBodies[(row.Occurrence.Position.Occurrence, row.Occurrence.Revision)] =
                        this.canonicalCursor.Version;
            ProjectionCompletion.ObserveFault(durability);
        }
        this.UpdatePromotions(change, rows, oldCount, previousCount);
        var accepted = new Append(rows, change.Action, change.OldStartingIndex, change.NewStartingIndex, oldCount,
            durability, before, this.canonicalCursor);
        if (this.canonical is not null)
        {
            this.canonicalChanges.Remove(change);
            this.canonicalChanges.Add(change, accepted);
        }
        foreach (var subscription in this.subscriptions) subscription.Accept(accepted);
    }

    private void UpdatePromotions(NotifyCollectionChangedEventArgs change, Row[] rows, int oldCount, int previousCount)
    {
        Dictionary<(string Occurrence, long Revision), int>? retained = null;
        if (change is AgentChatHistoryResetEventArgs { Occurrences: { } receipts })
        {
            retained = [];
            for (var index = 0; index < receipts.Length; index++)
            {
                this.PromotionMutationWork++;
                if (receipts[index] is { } receipt) retained.Add((receipt.Occurrence, receipt.Revision), index);
            }
        }
        var splice = new AgentChatHistorySplice(change.Action, change.OldStartingIndex, change.NewStartingIndex,
            oldCount, rows.Length);
        int? Project(int index, Row row) => change.Action == NotifyCollectionChangedAction.Reset
            ? retained is not null && retained.TryGetValue((row.Position.Occurrence, row.Revision), out var rank) ? rank : null
            : splice.Map(index);
        // Ordinary tail appends cannot change an existing receipt's rank. Structural
        // edits touch only promotion metadata, never the ordinary history catalogue.
        if (change.Action != NotifyCollectionChangedAction.Add || change.NewStartingIndex != previousCount)
            foreach (var pair in this.promotions)
            {
                this.PromotionMutationWork++;
                var updated = ImmutableList.CreateBuilder<(int Index, Row Row)>();
                foreach (var entry in pair.Value.Rows)
                {
                    this.PromotionMutationWork++;
                    if (Project(entry.Index, entry.Row) is { } rank) updated.Add((rank, entry.Row));
                }
                if (updated.Count == 0) this.promotions.Remove(pair.Key);
                else pair.Value.Rows = updated.ToImmutable();
            }
        for (var index = 0; index < rows.Length; index++)
        {
            this.PromotionMutationWork++;
            if (rows[index].Promotion is not { } ticket) continue;
            var owner = this.promotions.GetOrCreateValue(ticket.Owner);
            owner.Rows = owner.Rows.Add((change.NewStartingIndex + index, rows[index]));
        }
    }

    private Task PersistCanonicalAsync(Task previous, AgentCanonicalHistoryWrite request)
        => Task.Run(async () =>
    {
        // Capture owner provenance in the caller's transaction; only storage work leaves that transaction.
        try
        {
            await previous.ConfigureAwait(false);
            var head = await this.canonical!.CommitCanonicalHistoryAsync(request, CancellationToken.None).ConfigureAwait(false);
            lock (this.gate)
            {
                this.canonicalHead = head;
                var version = checked(request.Expected.Version + 1);
                this.canonicalWriteReceipts.Remove(version);
                foreach (var row in request.Mutation.Rows)
                {
                    var key = (row.Occurrence.Position.Occurrence, row.Occurrence.Revision);
                    if (row.Message is not null &&
                        this.pendingCanonicalBodies.TryGetValue(key, out var pendingVersion) && pendingVersion == version)
                        this.pendingCanonicalBodies.Remove(key);
                }
            }
        }
        catch (Exception error)
        {
            lock (this.gate)
            {
                this.failure = error;
                foreach (var subscription in this.subscriptions) subscription.Fail(error);
            }
            throw;
        }
        finally
        {
            lock (this.gate) this.pendingCanonicalWrites--;
        }
    });

    private static ChatMessage ToMessage(Row row)
    {
        var message = new ChatMessage(row.Item.Role, row.Item.Contents.ToArray())
        {
            CreatedAt = row.Item.Timestamp,
            AdditionalProperties = new()
            {
                [StreamingPersistenceMiddleware.AssistantRunIdProperty] = row.Item.AssistantRunId,
            },
        };
        if (row.Item.DocumentOrigin is { } origin) message.AdditionalProperties[AgentDocumentOrigin.PropertyName] = origin;
        return message;
    }

    async Task<IAgentChatPresentationSubscription> IAgentChatPresentationSource.SubscribeAsync(
        Action<Append> accept,
        CancellationToken cancellationToken,
        Func<Task>? capacity)
        => await this.SubscribeAsync(accept, cancellationToken, capacity).ConfigureAwait(false);

    internal async Task<AgentToolBodyOrigin> OpenToolBodyOriginAsync(CancellationToken cancellationToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.lifetime.Token);
        var fence = await this.bootstrap.Task.WaitAsync(cancellation.Token).ConfigureAwait(false);
        lock (this.gate)
        {
            cancellation.Token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(this.retired, this);
            if (this.failure is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            return new(this.privateToolPayloads, fence.AgentSessionId, this.lifetime.Token,
                this.canonicalCursor?.StreamId);
        }

    }

    internal async Task<LocalAgentToolBodyOwner> OpenLocalToolBodyOwnerAsync(
        Action<IReadOnlyList<AgentDisplayToolPayloadReference>> retireCache, CancellationToken cancellationToken,
        Func<Task>? restartPublicationDrain = null)
    {
        var origin = await this.OpenToolBodyOriginAsync(cancellationToken).ConfigureAwait(false);
        var fence = await this.bootstrap.Task.ConfigureAwait(false);
        var owner = new LocalAgentToolBodyOwner(origin, fence.AgentSessionId, retireCache)
        {
            RestartPublicationDrain = restartPublicationDrain,
        };
        bool admitted;
        lock (this.gate)
        {
            admitted = !this.retired;
            if (admitted) this.localToolBodyOwners.Add(owner, new());
        }
        if (!admitted)
        {
            await owner.DisposeAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(AgentChatPresentationSource));
        }
        return owner;
    }

    internal void RetainLocalReferencesForRuntimeRestart()
    {
        lock (this.gate)
        {
            if (this.retainLocalReferencesForRestart) return;
            ObjectDisposedException.ThrowIf(this.retired, this);
            this.retainLocalReferencesForRestart = true;
        }
    }

    internal async Task AdoptLocalToolBodyOwnerAsync(LocalAgentToolBodyOwner owner, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.retired, this);
            if (this.localToolBodyOwners.TryGetValue(owner, out _)) return;
        }
        var origin = await this.OpenToolBodyOriginAsync(cancellationToken).ConfigureAwait(false);
        var adopted = false;
        try
        {
            var fence = await this.bootstrap.Task.ConfigureAwait(false);
            lock (this.gate)
            {
                ObjectDisposedException.ThrowIf(this.retired, this);
                owner.AdoptSource(origin, fence.AgentSessionId);
                this.localToolBodyOwners.Add(owner, new());
                adopted = true;
            }
        }
        finally
        {
            if (!adopted) await origin.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal async Task<Subscription> SubscribeAsync(Action<Append> accept, CancellationToken cancellationToken,
        Func<Task>? capacity = null, Action<Subscription>? capture = null,
        CancellationToken captureCancellation = default, AgentDisplayHistorySnapshot? resumeSnapshot = null)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, this.lifetime.Token, captureCancellation);
        var fence = await this.bootstrap.Task.WaitAsync(cancellation.Token);
        if (resumeSnapshot is not null)
        {
            if (resumeSnapshot.AgentSessionId != fence.AgentSessionId || resumeSnapshot.CanonicalCursor is not { } cursor ||
                this.canonical is null || cursor.StreamId != this.canonicalCursor?.StreamId)
                throw new InvalidDataException("A canonical resume must address this session's durable stream.");
            var reopened = await this.canonical.OpenCanonicalSnapshotAsync(fence.AgentSessionId, cursor,
                cancellation.Token).ConfigureAwait(false);
            if (reopened.Count != resumeSnapshot.Count || reopened.LastPosition != resumeSnapshot.LastPosition)
                throw new InvalidDataException("A canonical resume does not match its immutable cut.");
        }
        Subscription? subscription = null;
        try
        {
            lock (this.gate)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (!this.retired && this.failure is null)
                {
                    var capturedOrder = resumeSnapshot is not null || ReferenceEquals(this.order, this.originalOrder) ? null : this.order;
                    subscription = new Subscription(this, resumeSnapshot ?? fence, capturedOrder, accept, capacity,
                        cancellationToken, resumeSnapshot is not null);
                    this.subscriptions.Add(subscription);
                    // The runtime attachment admits its snapshot before this root can publish a later change.
                    capture?.Invoke(subscription);
                    return subscription;
                }
            }
        }
        catch
        {
            if (subscription is not null) await subscription.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        if (this.failure is { } failure)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        throw new ObjectDisposedException(nameof(AgentChatPresentationSource));
    }

    internal sealed class Subscription : IAgentChatPresentationSubscription
    {
        private readonly AgentChatPresentationSource owner;
        private readonly AgentDisplayHistorySnapshot prefix;
        private readonly ImmutableList<SourceSlot>? order;
        private readonly ConditionalWeakTable<AgentChatRunningItem, ImmutableList<(int Index, Row Row)>> promotions = new();
        private readonly long publicationRevision;
        private readonly Task durability;
        private readonly Action<Append> accept;
        private readonly Lazy<Task<AgentDisplayHistorySnapshot>> prefixLease;
        private readonly CancellationTokenSource lifetime;
        private readonly CancellationToken lifetimeToken;
        private Task lifetimeCancellation = Task.CompletedTask;
        private readonly IDisposable? capacityRegistration;
        private readonly TaskCompletionSource<Exception> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object operationGate = new();
        private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int operations;
        private Task? disposal;
        private int disposed;
        public Task<Exception> Failure => this.failure.Task;
        internal CancellationToken LifetimeToken => this.lifetimeToken;
        public AgentDisplayHistorySnapshot Snapshot { get; }
        internal AgentCanonicalHistoryCursor? ResumeThrough { get; }

        internal Subscription(AgentChatPresentationSource owner, AgentDisplayHistorySnapshot prefix,
            ImmutableList<SourceSlot>? order, Action<Append> accept, Func<Task>? capacity, CancellationToken cancellationToken,
            bool resume = false)
        {
            this.owner = owner;
            this.prefix = prefix;
            this.order = order;
            if (order is not null)
                foreach (var pair in owner.promotions)
                {
                    owner.PromotionSnapshotWork++;
                    this.promotions.Add(pair.Key, pair.Value.Rows);
                }
            this.publicationRevision = owner.publicationRevision;
            this.durability = owner.canonicalWrites;
            this.accept = accept;
            this.lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, owner.lifetime.Token);
            this.lifetimeToken = this.lifetime.Token;
            if (capacity is not null)
            {
                var token = this.lifetimeToken;
                this.capacityRegistration = owner.history.RegisterProjectionCapacity(
                    () => this.WaitForCapacityAsync(capacity, token));
            }
            this.prefixLease = new(() => this.owner.store.OpenDisplayHistoryAsync(new()
            {
                AgentSessionId = prefix.AgentSessionId,
                DisplayHistoryFence = prefix,
            }, this.lifetimeToken).AsTask());
            this.Snapshot = prefix with
            {
                SnapshotId = resume ? prefix.SnapshotId : Guid.NewGuid().ToString("N"),
                Count = order?.Count ?? prefix.Count,
                LastPosition = order is null ? prefix.LastPosition : order.Count == 0 ? null : new()
                {
                    Sequence = order.Count - 1,
                    Occurrence = order[^1].Position.Occurrence,
                },
                CanonicalCursor = resume ? prefix.CanonicalCursor :
                    owner.canonicalCursor?.Version > 0 ? owner.canonicalCursor : null,
            };
            this.ResumeThrough = resume ? owner.canonicalCursor : null;
        }

        internal async ValueTask<AgentCanonicalHistoryChange[]> ReadCanonicalChangesAsync(
            AgentCanonicalHistoryCursor after, AgentCanonicalHistoryCursor through, CancellationToken cancellationToken)
        {
            using var operation = this.BeginOperation(cancellationToken);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.lifetimeToken);
            if (this.Snapshot.CanonicalCursor is not { } original || original.StreamId != after.StreamId ||
                after.Version < original.Version)
                throw new InvalidDataException("Canonical replay is outside this root's declared cut.");
            Task pending;
            AgentCanonicalHistoryCursor? frontier;
            lock (this.owner.gate)
            {
                frontier = this.owner.canonicalCursor;
                if (frontier is null || through.StreamId != frontier.StreamId || through.Version > frontier.Version)
                    throw new InvalidDataException("Canonical replay exceeds this source's accepted frontier.");
                pending = this.owner.canonicalHead!.Cursor.Version >= through.Version
                    ? Task.CompletedTask : this.owner.canonicalWriteReceipts[through.Version];
            }
            try
            {
                await pending.WaitAsync(cancellation.Token).ConfigureAwait(false);
                return await this.owner.canonical!.ReadCanonicalChangesAsync(this.Snapshot.AgentSessionId,
                    after, through, cancellationToken: cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested &&
                error.CancellationToken == cancellation.Token)
            {
                throw new OperationCanceledException(error.Message, error, cancellationToken);
            }
        }

        internal bool HasSameCanonicalCut(Subscription other)
            => ReferenceEquals(this.owner, other.owner) && this.publicationRevision == other.publicationRevision;

        internal void Accept(Append append)
        {
            if (Volatile.Read(ref this.disposed) != 0) return;
            try { this.accept(append); }
            catch (Exception error) { this.Fail(error); }
        }

        internal void Fail(Exception error) => this.failure.TrySetResult(error);

        private async Task WaitForCapacityAsync(Func<Task> capacity, CancellationToken token)
        {
            if (token.IsCancellationRequested || Volatile.Read(ref this.disposed) != 0) return;
            try
            {
                var pending = capacity();
                ProjectionCompletion.ObserveFault(pending);
                await pending.WaitAsync(token).ConfigureAwait(false);
            }
            // A closed view no longer applies pressure to the runtime, including waits
            // captured before its registration was removed.
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        public (int Index, Row Row)[] ActivePromotions(IEnumerable<AgentChatRunningItem> owners)
        {
            lock (this.owner.gate)
            {
                var result = new List<(int Index, Row Row)>();
                foreach (var owner in owners)
                {
                    this.owner.PromotionQueryWork++;
                    if (!this.promotions.TryGetValue(owner, out var rows)) continue;
                    foreach (var row in rows)
                    {
                        this.owner.PromotionQueryWork++;
                        result.Add(row);
                    }
                }
                return result.ToArray();
            }
        }

        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(ReadMessagesRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed) != 0, this);
            if (request.AgentSessionId != this.Snapshot.AgentSessionId)
                throw new ArgumentException("Presentation subscription belongs to a different session.", nameof(request));
            return ValueTask.FromResult(this.Snapshot);
        }

        public async ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request,
            CancellationToken cancellationToken = default)
        {
            using var operation = this.BeginOperation(cancellationToken);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.lifetimeToken);
            try
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (request.Snapshot != this.Snapshot)
                    throw new ArgumentException("Presentation request belongs to a different snapshot.", nameof(request));
                if (this.Snapshot.CanonicalCursor is not null)
                {
                    await this.durability.WaitAsync(cancellation.Token).ConfigureAwait(false);
                    return await this.owner.canonical!.ReadCanonicalPageAsync(request, cancellation.Token).ConfigureAwait(false);
                }
                var limits = AgentDisplayHistorySerialization.PageLimits(request);
                if (this.order is not null)
                    return await this.ReadOrderedPageAsync(request, limits.Messages, limits.Bytes, cancellation.Token).ConfigureAwait(false);
                var lease = await this.prefixLease.Value.WaitAsync(cancellation.Token).ConfigureAwait(false);
                return await this.owner.store.ReadDisplayHistoryAsync(request with { Snapshot = lease },
                    cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (
                this.lifetimeToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested &&
                error.CancellationToken == cancellation.Token)
            {
                throw new OperationCanceledException(error.Message, error, this.lifetimeToken);
            }
        }

        private async Task<AgentDisplayHistoryPage> ReadOrderedPageAsync(
            ReadAgentDisplayHistoryRequest request, int maximumMessages, int maximumBytes, CancellationToken token)
        {
            var end = this.order!.Count;
            if (request.Before is { } before)
            {
                end = checked((int)before.Sequence);
                if (end < 0 || end >= this.order.Count || this.order[end].Position.Occurrence != before.Occurrence)
                    throw new InvalidDataException("Presentation cursor does not address its immutable ordering.");
            }
            var messages = new List<AgentDisplayHistoryMessage>();
            var bytes = 0;
            long legacyBytes = 0;
            var index = end - 1;
            while (index >= 0 && messages.Count < maximumMessages)
            {
                var slot = this.order[index];
                AgentDisplayHistoryMessage[] available;
                var requested = 1;
                if (slot.Row is { } live)
                    available = [Project(live)];
                else
                {
                    var prefixStore = this.owner.store as IAgentDisplayHistoryPrefixStore ??
                        throw new InvalidOperationException("Reordered history requires addressed prefix projections.");
                    var positions = new List<AgentDisplayHistoryPosition>();
                    for (var position = index; position >= 0 && positions.Count < maximumMessages - messages.Count &&
                         this.order[position].Row is null; position--)
                        positions.Add(this.order[position].Position);
                    var lease = await this.prefixLease.Value.WaitAsync(token).ConfigureAwait(false);
                    var page = await prefixStore.ReadDisplayOccurrencesAsync(lease, positions, token).ConfigureAwait(false);
                    available = page.Messages;
                    requested = positions.Count;
                    if (available.Length == 0 || available.Length > positions.Count ||
                        available.Where((row, offset) => row.Position != positions[offset]).Any())
                        throw new InvalidDataException("Addressed projections did not preserve their immutable requested occurrences.");
                    legacyBytes += page.LegacyPayloadBytesRead;
                }
                var full = false;
                foreach (var projected in available)
                {
                    var row = projected with
                    {
                        Position = new() { Sequence = index, Occurrence = this.order[index].Position.Occurrence },
                    };
                    var size = AgentDisplayHistorySerialization.Utf8Bytes(
                        System.Text.Json.JsonSerializer.Serialize(row, AIJsonUtilities.DefaultOptions));
                    if (messages.Count > 0 && size > maximumBytes - bytes) { full = true; break; }
                    messages.Add(row);
                    bytes += size;
                    index--;
                }
                if (full || available.Length < requested) break;
            }
            messages.Reverse();
            return new()
            {
                Messages = messages.ToArray(),
                LegacyPayloadBytesRead = legacyBytes,
                Continuation = messages.Count > 0 && messages[0].Position.Sequence > 0 ? messages[0].Position : null,
            };
        }

        internal static AgentDisplayHistoryMessage Project(Row row)
        {
            if (row.Projection is { } projection) return AgentChatPayloadCapture.Capture(projection).Value;
            var message = ToMessage(row);
            var projected = AgentChatPayloadCapture.Capture(
                AgentDisplayHistorySerialization.CreateProjection(message, row.Position)).Value;
            var references = projected.ToolPayloads.Select(payload => payload with { Revision = row.Revision }).ToArray();
            foreach (var reference in references)
                AgentLiveToolBody.Transfer(row.Item.Contents[reference.ContentIndex],
                    projected.Message.Contents[reference.ContentIndex], reference);
            return projected with { Revision = row.Revision, ToolPayloads = references };
        }

        internal AgentDisplayToolPayloadArchive.Lease RetainPrivateToolPayload(
            AgentDisplayToolPayloadArchive.Identity identity, int contentIndex, AIContent content)
        {
            using var operation = this.BeginOperation();
            this.lifetimeToken.ThrowIfCancellationRequested();
            return this.owner.privateToolPayloads.Retain(identity, contentIndex, content, this.Snapshot.SnapshotId);
        }

        public async ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request,
            CancellationToken cancellationToken = default)
        {
            using var operation = this.BeginOperation(cancellationToken);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.lifetimeToken);
            cancellation.Token.ThrowIfCancellationRequested();
            if (request.AgentSessionId != this.Snapshot.AgentSessionId)
                throw new ArgumentException("Tool payload belongs to a different session.", nameof(request));
            if (AgentDisplayToolPayloadArchive.IsPrivateReference(request.Payload))
            {
                using var read = this.owner.privateToolPayloads.AcquireRead(request.Payload, this.Snapshot.SnapshotId);
                return read.Capture(cancellation.Token);
            }
            if (this.Snapshot.CanonicalCursor is { } cursor)
            {
                Task pending;
                lock (this.owner.gate)
                    pending = this.owner.pendingCanonicalBodies.TryGetValue(
                        (request.Payload.Occurrence, request.Payload.Revision), out var version)
                        ? this.owner.canonicalWriteReceipts[version] : Task.CompletedTask;
                await pending.WaitAsync(cancellation.Token).ConfigureAwait(false);
                return await this.owner.canonical!.ReadCanonicalToolAsync(request.AgentSessionId, cursor.StreamId,
                    request.Payload, cancellation.Token).ConfigureAwait(false);
            }
            Row? revision;
            lock (this.owner.gate)
                this.owner.revisions.TryGetValue((request.Payload.Occurrence, request.Payload.Revision), out revision);
            if (revision is not null)
            {
                if (request.Payload.ContentIndex < 0 || request.Payload.ContentIndex >= revision.Item.Contents.Count ||
                    revision.Item.Contents[request.Payload.ContentIndex] is not (FunctionCallContent or FunctionResultContent))
                    throw new KeyNotFoundException("Presentation tool payload content is unavailable.");
                return AgentChatPayloadCapture.Capture(revision.Item.Contents[request.Payload.ContentIndex]).Value;
            }
            return await this.owner.store.ReadDisplayToolPayloadAsync(request, cancellation.Token).ConfigureAwait(false);
        }

        public ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot,
            CancellationToken cancellationToken = default)
        {
            if (snapshot != this.Snapshot)
                throw new ArgumentException("Presentation release belongs to a different snapshot.", nameof(snapshot));
            return ValueTask.CompletedTask;
        }

        private IDisposable BeginOperation(CancellationToken cancellationToken = default)
        {
            lock (this.operationGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(this.disposed != 0, this);
                this.operations++;
                return new Operation(this);
            }
        }

        private sealed class Operation(Subscription owner) : IDisposable
        {
            public void Dispose()
            {
                lock (owner.operationGate)
                {
                    if (--owner.operations == 0 && owner.disposed != 0) owner.drained.TrySetResult();
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            TaskCompletionSource completion;
            lock (this.operationGate)
            {
                if (this.disposal is not null) return new(this.disposal);
                // CancelAsync marks the token synchronously before later read admission sees retirement.
                this.lifetimeCancellation = this.lifetime.CancelAsync();
                Volatile.Write(ref this.disposed, 1);
                if (this.operations == 0) this.drained.TrySetResult();
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                this.disposal = completion.Task;
            }
            _ = CompleteDisposalAsync(this.DrainAsync, completion);
            return new(completion.Task);
        }

        private async Task DrainAsync()
        {
            this.capacityRegistration?.Dispose();
            await this.lifetimeCancellation.ConfigureAwait(false);
            await this.drained.Task.ConfigureAwait(false);
            try
            {
                if (this.prefixLease.IsValueCreated)
                {
                    try
                    {
                        var lease = await this.prefixLease.Value.ConfigureAwait(false);
                        await this.owner.store.ReleaseDisplayHistoryAsync(lease, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested) { }
                }
            }
            finally
            {
                this.lifetime.Dispose();
                lock (this.owner.gate) this.owner.subscriptions.Remove(this);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (this.gate)
        {
            if (this.disposal is not null) return new(this.disposal);
            this.retired = true;
            ((INotifyCollectionChanged)this.history).CollectionChanged -= this.HistoryChanged;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.disposal = completion.Task;
        }
        _ = CompleteDisposalAsync(this.DrainAsync, completion);
        return new(completion.Task);
    }

    private static async Task CompleteDisposalAsync(Func<Task> drain, TaskCompletionSource completion)
    {
        try
        {
            await drain().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private async Task DrainAsync()
    {
        LocalAgentToolBodyOwner[] localOwners;
        lock (this.gate) localOwners = this.retainLocalReferencesForRestart
            ? this.localToolBodyOwners.Select(pair => pair.Key).ToArray() : [];
        var localBodies = Task.WhenAll(localOwners.Select(ReleaseLocalOwnerAsync));
        // Source cancellation follows actual admitted captures, even though publications are released earlier.
        try { await localBodies.ConfigureAwait(false); }
        finally { await this.DrainSourceResourcesAsync(localBodies).ConfigureAwait(false); }
    }

    private async Task DrainSourceResourcesAsync(Task localBodies)
    {
        var privateBodies = this.privateToolPayloads.DisposeAsync();
        this.canonicalCapacity?.Dispose();
        await this.lifetime.CancelAsync().ConfigureAwait(false);
        Subscription[] subscriptions;
        lock (this.gate) subscriptions = this.subscriptions.ToArray();
        this.bootstrap.TrySetCanceled();
        this.restoreFence.TrySetCanceled();
        var draining = Task.WhenAll(subscriptions.Select(subscription => subscription.DisposeAsync().AsTask())
            .Append(this.canonicalWrites).Append(privateBodies.AsTask()).Append(localBodies));
        try { await draining.ConfigureAwait(false); }
        catch when (draining.Exception is { InnerExceptions.Count: > 1 }) { throw draining.Exception; }
        finally { this.lifetime.Dispose(); }
    }

    private static async Task ReleaseLocalOwnerAsync(LocalAgentToolBodyOwner owner)
        => await owner.ReleaseSourceForRestartAsync().ConfigureAwait(false);
}
