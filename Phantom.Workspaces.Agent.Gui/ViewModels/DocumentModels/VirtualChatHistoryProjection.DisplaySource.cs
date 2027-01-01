using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class VirtualChatHistoryProjection
{
    private readonly int sourceSnapshotCount;
    private readonly bool sourceMode;
    private readonly Dictionary<string, SortedSet<int>> sourceCalls = new(StringComparer.Ordinal);
    private readonly SortedSet<int> sourceCallRows = [];
    private readonly SortedSet<int> sourceBarriers = [];
    private readonly SortedSet<int> sourceGroupBarriers = [];
    private readonly SortedSet<int> sourceRunTokens = [];
    private readonly SortedSet<int> sourceRunTransitions = [];
    private readonly Dictionary<string, HashSet<Entry>> sourceWaitingCalls = new(StringComparer.Ordinal);
    private readonly Dictionary<Entry, HashSet<Entry>> sourceWaitingBarriers = [];
    private readonly Queue<Entry> sourceRepairs = [];
    private readonly HashSet<Entry> sourceRepairSet = [];
    private readonly Dictionary<Entry, (string? Call, Entry? Barrier)> sourceDependencies = [];
    private readonly Dictionary<long, AgentDisplayHistoryMessage> sourceOccurrences = [];
    private bool sourceSnapshotRetired;
    private bool sourcePagePublication;
    private bool sourceFirstPagePublished;
    private bool sourceLivePublication;
    private string? sourceProgressHtml;
    private AgentDisplayHistorySnapshot? sourceSnapshot;
    internal Task BindDisplayHistorySnapshotAsync(AgentDisplayHistorySnapshot snapshot)
        => this.ExecuteGraphAsync(() =>
        {
            if (this.sourceSnapshot is not null && this.sourceSnapshot != snapshot)
                throw new InvalidOperationException("The canonical actor already belongs to a different display snapshot.");
            this.sourceSnapshot = snapshot;
        }, publicationBarrier: true);
    private readonly Dictionary<Group, ToolCallGroupHtmlModel> sourceNativeGroups = [];

    internal int FirstLoadedHistoryIndex => this.entries.FirstLoadedIndex;
    internal long SourceCatalogWrites => this.entries.WriteCount;
    internal long SourceGroupMutationVisits { get; private set; }
    internal long SourceOrdinalMutationVisits { get; private set; }
    internal async Task<AgentChatHistoryItem[]> CaptureCanonicalDisplayHistoryAsync()
    {
        AgentChatHistoryItem[] result = [];
        await this.ExecuteGraphAsync(() =>
        {
            if (this.entries.LoadedCount != this.entries.Count)
                throw new InvalidOperationException("The canonical display catalogue is not completely hydrated.");
            result = this.entries.Select(entry => entry.Item).ToArray();
        }).ConfigureAwait(false);
        return result;
    }

    internal Task AdmitDisplayHistoryBatchAsync(AgentDisplayHistoryBatch batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return this.ExecuteGraphAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (this.sourceSnapshot is { } expected && batch.Snapshot != expected)
                throw new InvalidDataException("Display history batch belongs to a different immutable snapshot.");
            this.sourceSnapshot ??= batch.Snapshot;
            // An authoritative captured Reset retires this reader's original snapshot.
            if (this.sourceSnapshotRetired) return;
            if (batch.Snapshot.Count != this.sourceSnapshotCount ||
                batch.FirstSourceIndex < 0 ||
                batch.FirstSourceIndex + batch.Page.Messages.Length != this.entries.OriginalFrontier)
                throw new InvalidDataException("Display history batch does not extend its canonical snapshot.");
            var firstIndex = checked((int)batch.FirstSourceIndex);
            var incoming = new Entry[batch.Page.Messages.Length];
            for (var offset = 0; offset < incoming.Length; offset++)
            {
                var row = batch.Page.Messages[offset];
                var item = PrepareSourceItem(row);
                var adopted = this.stagedAdoptions.GetValueOrDefault(firstIndex + offset);
                incoming[offset] = new(this.nextIdentity++, adopted?.Model.Source ?? item)
                {
                    Position = this.entries.OriginalIndex(firstIndex + offset),
                    ImportedSlot = adopted,
                };
            }
            this.entries.AdoptPrefix(firstIndex, incoming);
            var accepted = incoming.Where(entry => entry.Position >= 0 &&
                this.entries.TryGet(entry.Position, out var retained) && ReferenceEquals(retained, entry)).ToArray();
            for (var offset = 0; offset < incoming.Length; offset++)
            {
                var entry = incoming[offset];
                if (entry.Position < 0 || !this.entries.TryGet(entry.Position, out var retained) ||
                    !ReferenceEquals(entry, retained)) continue;
                this.sourceOccurrences.Add(entry.Identity, batch.Page.Messages[offset]);
                this.RegisterRun(entry);
                this.RegisterSourceStructure(entry);
            }
            foreach (var entry in accepted) this.ClassifySourceEntry(entry);
            foreach (var entry in accepted)
            {
                this.IndexSourceGroup(entry);
                if (!entry.Visible && !entry.CallsOnly) this.JoinSourceNeighbors(entry.Position);
            }
            this.RepairSourceDependencies();
            foreach (var entry in accepted) this.IndexSourceSearch(entry);
            this.sourcePagePublication = true;
            this.sourceProgressHtml = ChatOutputHtmlModel.RenderDisplayProgress(this.generation,
                new(batch.LoadedCount, batch.Snapshot.Count), complete: batch.Page.Continuation is null);
            this.graphHistoryChanged = true;
            this.onlyNonStructuralChanges = false;
        });
    }

    internal async Task ApplyDisplayHistoryMutationAsync(AgentChatPresentationSource.Append change)
    {
        Exception? rejection = null;
        await this.ExecuteGraphAsync(() => rejection = this.ApplyDisplayHistoryMutation(change)).ConfigureAwait(false);
        if (rejection is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(rejection);
    }

    internal Exception? ApplyDisplayHistoryMutation(AgentChatPresentationSource.Append change)
    {
        if (change.RequireResolvedTransients && this.RemainingUnavailableTransients(change) != 0)
            return new InvalidDataException("The acknowledged recovery frontier still contains unavailable transient revisions.");
        var projected = change.Rows.Select(AgentChatPresentationSource.Subscription.Project).ToArray();
        var prepared = projected.Select(PrepareSourceItem).ToArray();
        for (var index = 0; index < prepared.Length; index++)
        {
            if (change.Rows[index].Promotion is not { MaterializedTransfers.IsEmpty: false } promotion) continue;
            var contents = prepared[index].Contents.ToArray();
            foreach (var transfer in promotion.MaterializedTransfers)
            {
                var content = -1;
                for (var candidate = 0; candidate < promotion.Tokens.Contents.Count; candidate++)
                    if (promotion.Tokens.Contents[candidate] == transfer.Content) { content = candidate; break; }
                if (content < 0 || transfer.OwnerId != promotion.Owner.PresentationOwnerId ||
                    transfer.OwnerRevision != promotion.Revision || transfer.Message != promotion.Tokens.Message ||
                    transfer.CaptureVersion <= 0 || transfer.PreviousCaptureVersion <= 0 ||
                    !promotion.PayloadReferences.Contains(transfer.Reference) ||
                    !projected[index].ToolPayloads.Contains(transfer.Reference))
                    throw new InvalidDataException("Materialized promotion crossed its exact owner, revision or body capture.");
                contents[content] = PrepareFrozenContent(change.Rows[index].Item.Contents[content]);
            }
            prepared[index] = prepared[index] with { Contents = contents };
        }
        foreach (var item in prepared) PrepareFrozenMessage(item);
        var unavailable = change.UnavailableRows.ToDictionary(row => row.Offset, row => row.Occurrence);
        var rows = new AgentDisplayHistoryMessage?[change.RowCount];
        var items = new AgentChatHistoryItem?[change.RowCount];
        var availableOffset = 0;
        for (var offset = 0; offset < items.Length; offset++)
        {
            if (unavailable.ContainsKey(offset)) continue;
            rows[offset] = projected[availableOffset];
            items[offset] = prepared[availableOffset++];
        }
        Entry NewEntry(int offset)
        {
            var entry = new Entry(this.nextIdentity++, items[offset] ??
                throw new InvalidDataException("An unavailable transient row cannot create an ordinary display owner."));
            this.sourceOccurrences[entry.Identity] = rows[offset]!;
            return entry;
        }
        if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add &&
            change.NewIndex == this.entries.Count && unavailable.Count == 0)
        {
            var promotion = new AgentChatHistoryPromotionEventArgs(prepared, change.NewIndex,
                change.Rows.Select(row => row.Promotion).ToArray());
            this.ApplyCaptured(new(System.Collections.Specialized.NotifyCollectionChangedAction.Add,
                -1, change.NewIndex, prepared, 0, 0, promotion));
            for (var offset = 0; offset < rows.Length; offset++)
            {
                this.sourceOccurrences[this.entries[change.NewIndex + offset].Identity] = rows[offset]!;
                this.IndexSourceSearch(this.entries[change.NewIndex + offset]);
            }
            return null;
        }
        if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Replace &&
            change.OldCount == 1 && change.RowCount == 1 && unavailable.Count == 0 &&
            change.OldIndex == change.NewIndex &&
            this.entries.TryGet(change.NewIndex, out var addressed) &&
            this.sourceOccurrences[addressed!.Identity].Position == projected[0].Position &&
            this.TryReplacePayload(addressed, prepared[0]))
        {
            // Same occurrence and structural shape: keep source dependency/group indexes intact.
            // Result bindings contain source positions, so only their latest payload owner changes.
            this.sourceOccurrences[addressed.Identity] = projected[0];
            this.IndexSourceSearch(addressed);
            this.sourceLivePublication = true;
            this.graphHistoryChanged = true;
            return null;
        }
        this.InvalidateSourceSearch();
        var resetImports = change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset
            ? this.entries.Where(entry => entry.ImportedSlot is not null).ToArray() : [];
        var mutation = change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset
            ? null : this.PrepareSourceMutation(change, items);
        switch (change.Action)
        {
            case System.Collections.Specialized.NotifyCollectionChangedAction.Add:
                for (var offset = 0; offset < items.Length; offset++)
                    if (unavailable.TryGetValue(offset, out var occurrence))
                        this.entries.InsertUnavailable(change.NewIndex + offset, occurrence);
                    else this.entries.InsertRange(change.NewIndex + offset, [NewEntry(offset)]);
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Replace:
            case System.Collections.Specialized.NotifyCollectionChangedAction.Move:
                for (var offset = 0; offset < items.Length; offset++)
                {
                    var index = change.OldIndex + offset;
                    if (unavailable.TryGetValue(offset, out var occurrence))
                    {
                        if (this.entries.TryGet(index, out var known) &&
                            this.sourceOccurrences[known!.Identity] is { } knownRow &&
                            knownRow.Position.Occurrence == occurrence.Position.Occurrence &&
                            knownRow.Revision == occurrence.Revision)
                            continue;
                        if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move &&
                            (known is not null || this.entries.UnavailableAt(index) is
                                AgentCanonicalHistoryOccurrence previousOccurrence && previousOccurrence != occurrence))
                            throw new InvalidDataException("A moved transient row changed its canonical provenance.");
                        this.entries.RemoveRange(index, 1);
                        this.entries.InsertUnavailable(index, occurrence);
                        continue;
                    }
                    if (!this.entries.TryGet(index, out var entry)) this.entries[index] = entry = NewEntry(offset);
                    else if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Replace)
                    {
                        entry!.Item = items[offset]!;
                        this.sourceOccurrences[entry.Identity] = rows[offset]!;
                    }
                }
                if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move)
                    this.entries.MoveRange(change.OldIndex, change.NewIndex, change.OldCount);
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Remove:
                this.entries.RemoveRange(change.OldIndex, change.OldCount);
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Reset:
                var previous = this.entries.ToDictionary(
                    entry => this.sourceOccurrences[entry.Identity].Position.Occurrence, StringComparer.Ordinal);
                this.entries.Clear();
                for (var offset = 0; offset < items.Length; offset++)
                {
                    if (unavailable.TryGetValue(offset, out var occurrence))
                    {
                        if (previous.TryGetValue(occurrence.Position.Occurrence, out var retained) &&
                            this.sourceOccurrences[retained.Identity].Revision == occurrence.Revision)
                            this.entries.Add(retained);
                        else this.entries.InsertUnavailable(offset, occurrence);
                    }
                    else
                    {
                        var row = rows[offset]!;
                        var entry = previous.TryGetValue(row.Position.Occurrence, out var retained)
                            ? retained : NewEntry(offset);
                        entry.Item = items[offset]!;
                        this.sourceOccurrences[entry.Identity] = row;
                        this.entries.Add(entry);
                    }
                }
                this.sourceSnapshotRetired = true;
                break;
            default:
                throw new InvalidDataException("Unsupported canonical display mutation.");
        }
        if (mutation is not null) this.CompleteSourceMutation(change, mutation);
        else
        {
            foreach (var (index, entry) in this.entries.Indexed()) entry.Position = index;
            var retainedIdentities = this.entries.Select(entry => entry.Identity).ToHashSet();
            foreach (var entry in resetImports)
                if (!retainedIdentities.Contains(entry.Identity))
                {
                    entry.Visible = false;
                    ReconcileImportedOwnership(entry);
                }
            foreach (var identity in this.sourceOccurrences.Keys.Where(identity => !retainedIdentities.Contains(identity)).ToArray())
                this.sourceOccurrences.Remove(identity);
            this.RebuildSourceMetadata();
        }
        this.sourceLivePublication = true;
        this.graphHistoryChanged = true;
        return null;
    }

    private int RemainingUnavailableTransients(AgentChatPresentationSource.Append change)
    {
        if (this.entries.UnavailableCount == 0 && change.UnavailableRows.Length == 0) return 0;
        var remaining = this.entries.UnavailableCount;
        switch (change.Action)
        {
            case System.Collections.Specialized.NotifyCollectionChangedAction.Add:
                return checked(remaining + change.UnavailableRows.Length);
            case System.Collections.Specialized.NotifyCollectionChangedAction.Remove:
                return remaining - this.entries.UnavailableBetween(change.OldIndex, change.OldCount);
            case System.Collections.Specialized.NotifyCollectionChangedAction.Replace:
            case System.Collections.Specialized.NotifyCollectionChangedAction.Move:
                remaining -= this.entries.UnavailableBetween(change.OldIndex, change.OldCount);
                foreach (var unavailable in change.UnavailableRows)
                {
                    var index = change.OldIndex + unavailable.Offset;
                    if (!this.entries.TryGet(index, out var entry) ||
                        this.sourceOccurrences[entry!.Identity] is not { } known ||
                        known.Position.Occurrence != unavailable.Occurrence.Position.Occurrence ||
                        known.Revision != unavailable.Occurrence.Revision)
                        remaining++;
                }
                return remaining;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Reset:
                var knownRevisions = this.sourceOccurrences.Values
                    .Select(row => (row.Position.Occurrence, row.Revision)).ToHashSet();
                return change.UnavailableRows.Count(row => !knownRevisions.Contains(
                    (row.Occurrence.Position.Occurrence, row.Occurrence.Revision)));
            default:
                throw new InvalidDataException("Unsupported canonical display mutation.");
        }
    }

    private static AgentChatHistoryItem PrepareSourceItem(AgentDisplayHistoryMessage row)
    {
        ChatOutputLazyToolBody.Mark(row);
        var message = row.Message;
        var item = Freeze(new AgentChatHistoryItem
        {
            Role = message.Role, Contents = message.Contents.ToArray(), Timestamp = message.CreatedAt,
            AssistantRunId = message.AdditionalProperties?.TryGetValue(
                StreamingPersistenceMiddleware.AssistantRunIdProperty, out var run) == true ? run?.ToString() : null,
            DocumentOrigin = AgentDocumentOrigin.Read(message),
        });
        PrepareFrozenMessage(item);
        return item;
    }

    private static int? Before(SortedSet<int> positions, int position)
        => position <= 0 ? null : FirstOrNull(positions.GetViewBetween(0, position - 1), last: true);

    private static int? After(SortedSet<int> positions, int position)
        => position == int.MaxValue ? null : FirstOrNull(positions.GetViewBetween(position + 1, int.MaxValue), last: false);

    private static int? FirstOrNull(SortedSet<int> positions, bool last)
    {
        // SortedSet view.Count walks its range. A seek/enumerator only descends the tree.
        using var enumerator = (last ? positions.Reverse() : positions).GetEnumerator();
        return enumerator.MoveNext() ? enumerator.Current : null;
    }

    private void IndexSourceEntry(Entry entry)
    {
        this.RegisterSourceStructure(entry);
        this.ClassifySourceEntry(entry);
        this.IndexSourceGroup(entry);
        this.RepairSourceDependencies();
    }

    private void RegisterSourceStructure(Entry entry)
    {
        var item = entry.Item;
        var callsOnly = item.Contents.Any(content => content is FunctionCallContent) &&
            item.Contents.All(content => content is FunctionCallContent ||
                !ChatOutputHtmlRenderer.IsContentVisible(content, this.reasoningVisible));
        if (!callsOnly && item.Contents.Any(content =>
                ChatOutputHtmlRenderer.IsContentVisible(content, this.reasoningVisible)))
            this.sourceBarriers.Add(entry.Position);
        if (IsSourceGroupBarrier(entry, this.sourceBarriers.Contains(entry.Position)))
            this.sourceGroupBarriers.Add(entry.Position);
        if (callsOnly || item.Role != ChatRole.Assistant || item.AssistantRunId is not null)
        {
            var previous = Before(this.sourceRunTokens, entry.Position);
            var next = After(this.sourceRunTokens, entry.Position);
            this.sourceRunTokens.Add(entry.Position);
            if (previous is { } previousIndex &&
                this.entries[previousIndex].Item.AssistantRunId != item.AssistantRunId)
                this.sourceRunTransitions.Add(entry.Position);
            if (next is { } nextIndex)
            {
                this.sourceRunTransitions.Remove(nextIndex);
                if (this.entries[nextIndex].Item.AssistantRunId != item.AssistantRunId)
                    this.sourceRunTransitions.Add(nextIndex);
            }
        }
        this.RegisterSourceCalls(entry);
        this.RegisterSourceResults(entry);
    }

    private static bool IsSourceGroupBarrier(Entry entry, bool isContentBarrier)
        => HasImportedNativeOwner(entry) || isContentBarrier ||
            entry.Item.Role == ChatRole.User || entry.Item.Role == ChatRole.System;

    private static bool HasImportedNativeOwner(Entry entry)
        => entry.ImportedSlot is { HasDomElement: true };

    private readonly HashSet<ChatMessageHtmlModel> pendingImportedRetirements = [];
    private readonly Dictionary<ChatMessageHtmlModel, Entry> deferredImportedRetirements = [];

    private void ReconcileImportedOwnership(Entry entry)
    {
        if (entry.ImportedSlot is not { } slot) return;
        if (entry.Position >= 0) slot.Model.SourceIndex = entry.Position;
        if (slot.HasDomElement && (!entry.Visible ||
                !entry.Item.Contents.Any(content => content is FunctionCallContent)) && slot.Group is { } group)
        {
            // Retire only this member; its new frame must not replace the retained group's root.
            if (slot.Model.IsInserted) this.pendingImportedRetirements.Add(slot.Model);
            slot.Model.RemoveRetainedGroupedElements(retireInsertion: false);
            group.RemoveMembers([slot.Model]);
            slot.Group = null;
            slot.IsTopLevelFirstGroupMember = false;
            slot.Model.SetIsInsideMessageLevelToolGroup(false, false);
            slot.Model.UpdateForReplacement(entry.Item, false, preserveUnchangedBindings: true);
        }
        if (slot.Model.IsInserted && !this.pendingImportedRetirements.Contains(slot.Model))
        {
            // A singleton fold is only an intent until the final root delta is prepared.
            // Keep its applied model as the diff baseline if later edits retain that root.
            if (entry.Visible) this.deferredImportedRetirements.Remove(slot.Model);
            else this.deferredImportedRetirements[slot.Model] = entry;
        }
        slot.HasDomElement = entry.Visible;
        if (!entry.Visible && !ReferenceEquals(slot.Model.Source, entry.Item) &&
            (!slot.Model.IsInserted || this.pendingImportedRetirements.Contains(slot.Model)))
            slot.Model.UpdateForReplacement(entry.Item, false, preserveUnchangedBindings: true);
    }

    private bool CanUpdateImportedOwner(Entry entry)
        => entry.ImportedSlot is not { } slot || !this.pendingImportedRetirements.Contains(slot.Model);

    private void CompleteImportedRetirements(IEnumerable<ChatMessageHtmlModel> models)
    {
        foreach (var model in models)
        {
            model.IsInserted = false;
            this.pendingImportedRetirements.Remove(model);
            if (this.deferredImportedRetirements.Remove(model, out var entry))
                model.UpdateForReplacement(entry.Item, false, preserveUnchangedBindings: true);
        }
    }

    private void PrepareImportedRetirements(List<PreparedOperation> prepared, HashSet<string> emittedRoots)
    {
        foreach (var (model, entry) in this.deferredImportedRetirements)
        {
            if (entry.Visible || emittedRoots.Contains(model.ElementId))
                throw new InvalidOperationException("A retained imported root still has a deferred retirement.");
            if (!this.hasPublished || !this.publishedFragments.Contains(model.ElementId))
                prepared.Add(new(this.sink.PrepareRemoveContent(model.ElementId), model.ElementId.Length * 6L));
            this.pendingImportedRetirements.Add(model);
        }
    }

    private void IndexSourceGroup(Entry entry, bool retainsNativeBoundary = false)
    {
        // Imported slots already own a published frame or shared group. A new
        // source-only group cannot adopt or replace that native ownership.
        if (HasImportedNativeOwner(entry) && entry.ImportedSlot?.Group is null) return;
        var item = entry.Item;
        if (entry.Visible && entry.CallsOnly)
        {
            this.sourceCallRows.Add(entry.Position);
            entry.SourceGroup = new(entry)
            {
                SourceMemberCount = 1,
                RetainsNativeBoundary = retainsNativeBoundary || HasImportedNativeOwner(entry),
            };
            entry.SourceGroup.SourceMembers.Add(entry);
            for (var contentIndex = 0; contentIndex < item.Contents.Count; contentIndex++)
            {
                if (item.Contents[contentIndex] is not FunctionCallContent call) continue;
                entry.SourceGroup.Count++;
                AddSourceName(entry.SourceGroup, call.Name ?? "", (entry.Position, contentIndex));
            }
            this.JoinSourceNeighbors(entry.Position);
        }
    }

    private void RemoveSourceDependency(Entry entry)
    {
        if (!this.sourceDependencies.Remove(entry, out var dependency)) return;
        if (dependency.Call is { } call && this.sourceWaitingCalls.TryGetValue(call, out var calls))
        {
            calls.Remove(entry);
            if (calls.Count == 0) this.sourceWaitingCalls.Remove(call);
        }
        if (dependency.Barrier is { } barrier && this.sourceWaitingBarriers.TryGetValue(barrier, out var barriers))
        {
            barriers.Remove(entry);
            if (barriers.Count == 0) this.sourceWaitingBarriers.Remove(barrier);
        }
    }

    private void WaitForSourceCall(Entry entry, string callId)
    {
        if (!this.sourceWaitingCalls.TryGetValue(callId, out var waiting))
            this.sourceWaitingCalls.Add(callId, waiting = []);
        waiting.Add(entry);
        this.sourceDependencies.Add(entry, (callId, null));
    }

    private void WaitForSourceBarrier(Entry entry, Entry barrier)
    {
        if (!this.sourceWaitingBarriers.TryGetValue(barrier, out var waiting))
            this.sourceWaitingBarriers.Add(barrier, waiting = []);
        waiting.Add(entry);
        this.sourceDependencies.Add(entry, (null, barrier));
    }

    private void ClassifySourceEntry(Entry entry)
    {
        this.cancellation.Token.ThrowIfCancellationRequested();
        this.metadataVisits++;
        this.RemoveSourceDependency(entry);
        var previousBindings = this.UnbindSourceResults(entry);
        var wasBarrier = this.sourceBarriers.Contains(entry.Position);
        var wasGroupBarrier = this.sourceGroupBarriers.Contains(entry.Position);
        var item = entry.Item;
        entry.CallsOnly = ChatMessageHtmlModel.IsToolCallOnlyItem(item, this.reasoningVisible);
        entry.Visible = (entry.ImportedSlot?.IsAdoptedIntoHistory == true ||
            !(item.AssistantRunId is { } run && this.activeRuns.Contains(run))) &&
            item.Contents.Any(content => ChatOutputHtmlRenderer.IsContentVisible(content, this.reasoningVisible));
        if (entry.Visible && ChatMessageHtmlTransformer.IsToolResultOnlyItem(item))
        {
            var owners = new List<Entry>();
            foreach (var result in item.Contents.Cast<FunctionResultContent>())
            {
                if (result.CallId is not { } callId) break;
                var ownerIndex = this.sourceCalls.TryGetValue(callId, out var positions)
                    ? Before(positions, entry.Position) : null;
                if (ownerIndex is null)
                {
                    this.WaitForSourceCall(entry, callId);
                    break;
                }
                var owner = this.entries[ownerIndex.Value];
                if (item.AssistantRunId is not null && owner.Item.AssistantRunId is not null &&
                    item.AssistantRunId != owner.Item.AssistantRunId) break;
                var barrier = Before(this.sourceBarriers, entry.Position);
                if (barrier > owner.Position)
                {
                    this.WaitForSourceBarrier(entry, this.entries[barrier.Value]);
                    break;
                }
                owners.Add(owner);
            }
            if (owners.Count == item.Contents.Count)
            {
                entry.ResultOwners = owners.ToArray();
                entry.Visible = false;
                for (var offset = 0; offset < owners.Count; offset++)
                {
                    var owner = owners[offset];
                    var result = (FunctionResultContent)item.Contents[offset];
                    this.BindSourceResult(entry, owner, result.CallId!, offset);
                }
            }
        }
        if (entry.Visible) this.visiblePositions.Add(entry.Position);
        else this.visiblePositions.Remove(entry.Position);
        ReconcileImportedOwnership(entry);
        this.ClassifyContiguousBoundary(entry);
        var isBarrier = entry.Visible && !entry.CallsOnly;
        if (isBarrier) this.sourceBarriers.Add(entry.Position);
        else this.sourceBarriers.Remove(entry.Position);
        if (IsSourceGroupBarrier(entry, isBarrier))
            this.sourceGroupBarriers.Add(entry.Position);
        else this.sourceGroupBarriers.Remove(entry.Position);
        if (wasBarrier != isBarrier) this.QueueSourceResultsAfterBarrier(entry.Position);
        if (wasBarrier && !isBarrier ||
            wasGroupBarrier && !this.sourceGroupBarriers.Contains(entry.Position))
        {
            if (this.sourceWaitingBarriers.TryGetValue(entry, out var waiting))
                foreach (var dependent in waiting) this.QueueSourceRepair(dependent);
            this.JoinSourceNeighbors(entry.Position);
        }
        this.RefreshSourceResultBindings(entry, previousBindings);
        entry.Version++;
    }

    private void QueueSourceRepair(Entry entry)
    {
        if (this.sourceRepairSet.Add(entry)) this.sourceRepairs.Enqueue(entry);
    }

    private void RepairSourceDependencies()
    {
        while (this.sourceRepairs.TryDequeue(out var entry))
        {
            if (!this.sourceRepairSet.Remove(entry)) continue;
            this.ClassifySourceEntry(entry);
        }
    }

    private void JoinSourceNeighbors(int position)
    {
        if (Before(this.sourceCallRows, position) is { } previous)
            this.JoinSourceGroups(this.entries[previous], this.entries[position].CallsOnly
                ? this.entries[position] : After(this.sourceCallRows, position) is { } next ? this.entries[next] : null);
        if (this.entries[position].CallsOnly && After(this.sourceCallRows, position) is { } following)
            this.JoinSourceGroups(this.entries[position], this.entries[following]);
    }

    private void JoinSourceGroups(Entry left, Entry? right)
    {
        if (right?.SourceGroup is null || left.SourceGroup is null ||
            (HasImportedNativeOwner(left) || HasImportedNativeOwner(right)) &&
                !ReferenceEquals(left.ImportedSlot?.Group, right.ImportedSlot?.Group) ||
            this.entries.HasUnloadedBetween(left.Position + 1, right.Position - 1) ||
            left.Item.Role == ChatRole.User ||
            left.Item.AssistantRunId != right.Item.AssistantRunId ||
            right.Position - left.Position > 1 &&
                FirstOrNull(this.sourceGroupBarriers.GetViewBetween(left.Position + 1, right.Position - 1), false) is not null ||
            FirstOrNull(this.sourceRunTransitions.GetViewBetween(left.Position + 1, right.Position), false) is not null)
            return;
        var first = left.SourceGroup.Root;
        var second = right.SourceGroup.Root;
        if (ReferenceEquals(first, second)) return;
        // Prefer a retained native root; extending a prefix never renames that owner.
        var retained = this.publishedGroupIds.ContainsKey(first) ? first :
            this.publishedGroupIds.ContainsKey(second) ? second :
            first.SourceMemberCount >= second.SourceMemberCount ? first : second;
        var merged = ReferenceEquals(retained, first) ? second : first;
        merged.Parent = retained;
        retained.Count += merged.Count;
        retained.SourceMemberCount += merged.SourceMemberCount;
        retained.SourceMembers.UnionWith(merged.SourceMembers);
        merged.SourceMembers.Clear();
        retained.RetainsNativeBoundary |= merged.RetainsNativeBoundary;
        if (merged.Earliest.Position < retained.Earliest.Position) retained.Earliest = merged.Earliest;
        foreach (var name in merged.SourceNames) AddSourceName(retained, name.Key, name.Value);
        merged.SourceNames.Clear();
        merged.SourceNameOrder.Clear();
        if (this.dirtyGroupIds.Add(retained)) this.dirtyGroups.Enqueue(retained);
    }

    private static void AddSourceName(Group group, string name, (int Position, int Content) position)
    {
        if (group.SourceNames.TryGetValue(name, out var previous))
        {
            if (previous.CompareTo(position) <= 0) return;
            group.SourceNameOrder.Remove(previous);
        }
        group.SourceNames[name] = position;
        group.SourceNameOrder.Add(position, name);
    }

    private ToolCallGroupHtmlModel SourceNativeGroup(Group group, string groupId, IReadOnlyList<WindowModel> members)
    {
        group.RetainsNativeBoundary = true;
        if (!this.sourceNativeGroups.TryGetValue(group, out var owner))
        {
            owner = new(group.Earliest.Position, groupId, this.recorder, members[0].Slot.Model);
            this.sourceNativeGroups.Add(group, owner);
        }
        if (members[0].Slot.Model.FirstContiguousToolOwner is { } contiguous)
            owner.SetContiguousOwner(contiguous, emit: false);
        owner.ConfigureDisplayWindow(members.Select(member => member.Slot.Model).ToArray(), () =>
        {
            var names = group.OrderedNames.Take(32).ToList();
            if (group.NameCount > names.Count) names.Add($"+{group.NameCount - names.Count} more (find all history)");
            return new(group.Count, names, group.Earliest.Item.Timestamp, group.First.Item.AssistantRunId);
        }, () => group.OrderedNames.ToArray());
        foreach (var member in members) member.Slot.Group = owner;
        return owner;
    }

    private void RebuildSourceMetadata()
    {
        this.onlyNonStructuralChanges = false;
        var nativeBoundaries = this.entries.Where(entry => entry.SourceGroup?.Root.RetainsNativeBoundary == true).ToHashSet();
        this.ClearSourceIndex(retainOccurrencesAndOwners: true);
        this.runs.Clear();
        foreach (var entry in this.entries)
        {
            entry.Version++;
            entry.RequiresReconcile = true;
            entry.Results = null;
            entry.PendingResults = null;
            entry.ResultOwners = null;
            entry.SourceGroup = null;
            entry.Group = null;
            this.RegisterRun(entry);
            this.RegisterSourceStructure(entry);
        }
        foreach (var entry in this.entries) this.ClassifySourceEntry(entry);
        foreach (var entry in this.entries) this.IndexSourceGroup(entry, nativeBoundaries.Contains(entry));
        this.RepairSourceDependencies();
        this.ReuseSourceNativeOwners(this.entries);
    }

    private void ReuseSourceNativeOwners(IEnumerable<Entry> changed)
    {
        // A visibility change can split an old component. Keep its native owner on
        // the component containing the original anchor, never on both halves.
        var published = this.publishedGroups.Values.Select(group => group.Source).ToHashSet();
        var retained = new Dictionary<Group, Group>();
        foreach (var owner in this.sourceNativeGroups.Keys)
        {
            if (owner.First.SourceGroup?.Root is not { } component) continue;
            if (!retained.TryGetValue(component, out var previous) ||
                !published.Contains(previous) && published.Contains(owner))
                retained[component] = owner;
        }
        foreach (var (component, owner) in retained)
        {
            if (ReferenceEquals(component, owner)) continue;
            owner.Parent = null;
            owner.Count = component.Count;
            owner.SourceMemberCount = component.SourceMemberCount;
            owner.SourceMembers.Clear();
            owner.SourceMembers.UnionWith(component.SourceMembers);
            owner.RetainsNativeBoundary = component.RetainsNativeBoundary;
            owner.Earliest = component.Earliest;
            owner.SourceNames.Clear();
            owner.SourceNameOrder.Clear();
            foreach (var name in component.SourceNames) AddSourceName(owner, name.Key, name.Value);
            if (this.dirtyGroupIds.Add(owner)) this.dirtyGroups.Enqueue(owner);
        }
        foreach (var entry in changed)
            if (entry.SourceGroup?.Root is { } component && retained.TryGetValue(component, out var owner))
                entry.SourceGroup = owner;
    }

    private bool RetainHiddenSourceOwner(Group group, int end)
        => group.First.Item.AssistantRunId is { } run && this.activeRuns.Contains(run) &&
            this.sourceNativeGroups[group].Members.Any(member =>
                member.SourceIndex >= Math.Max(this.entries.FirstLoadedIndex, end - ChatOutputHtmlModel.HistoryChunkSize) &&
                member.SourceIndex < end);

    private void CaptureSourceMemberMoves(IReadOnlyDictionary<string, WindowGroup> current,
        Dictionary<long, WindowGroup> moved)
    {
        if (!this.sourceMode || !this.hasPublished) return;
        var previous = this.publishedGroups.Values.SelectMany(group =>
            group.Members.Select(member => (member.Entry.Identity, Group: group.Id))).ToDictionary(
                item => item.Identity, item => item.Group);
        foreach (var group in current.Values)
            foreach (var member in group.Members)
                if (member.Entry.ImportedSlot is null &&
                    previous.TryGetValue(member.Entry.Identity, out var oldGroup) && oldGroup != group.Id)
                    moved.Add(member.Entry.Identity, group);
    }

    private void PrepareSourceMove(string path, string destination, string? before,
        List<PreparedOperation> prepared)
    {
        var move = new ChatOutputContentMove(path, path, destination, destination, before, before);
        prepared.Add(new(this.sink.PrepareMoveContent(move), move.EstimatedBytes));
    }

    private void ParkSourceMembers(IReadOnlyDictionary<long, WindowGroup> moved, List<PreparedOperation> prepared)
    {
        // Keep native members connected before removing an obsolete group shell.
        // Their new shells omit these rows; no duplicate native subtree is created.
        foreach (var identity in moved.Keys)
        {
            this.PrepareSourceMove($"history-{identity}", ChatOutputHtmlRenderer.HistoryContainerId, null, prepared);
            this.PrepareSourceMove($"virtual-post-history-{identity}", ChatOutputHtmlRenderer.HistoryContainerId, null, prepared);
        }
    }

    private void PlaceSourceMembers(IReadOnlyDictionary<string, WindowGroup> current,
        IReadOnlyDictionary<long, WindowGroup> moved, List<PreparedOperation> prepared)
    {
        if (moved.Count == 0) return;
        foreach (var group in current.Values)
        {
            string? before = null;
            string? beforePost = null;
            foreach (var member in group.Members.Reverse())
            {
                var identity = member.Entry.Identity;
                var path = $"history-{identity}";
                var post = $"virtual-post-history-{identity}";
                if (moved.ContainsKey(identity))
                {
                    this.PrepareSourceMove(path, ChatOutputHtmlRenderer.ToolGroupBodyId(group.Id), before, prepared);
                    this.PrepareSourceMove(post, $"virtual-post-{group.Id}", beforePost, prepared);
                }
                before = path;
                beforePost = post;
            }
        }
    }

    private void ClearSourceIndex(bool retainOccurrencesAndOwners = false)
    {
        this.InvalidateSourceSearch();
        this.sourceCalls.Clear();
        this.sourceCallRows.Clear();
        this.sourceBarriers.Clear();
        this.sourceGroupBarriers.Clear();
        this.sourceToolBoundaries.Clear();
        this.sourceRunTokens.Clear();
        this.sourceRunTransitions.Clear();
        this.sourceWaitingCalls.Clear();
        this.sourceWaitingBarriers.Clear();
        this.sourceRepairs.Clear();
        this.sourceRepairSet.Clear();
        this.sourceDependencies.Clear();
        this.sourceResultRowsByCall.Clear();
        this.sourceResultRows.Clear();
        this.sourceResultBindings.Clear();
        this.sourceOwnerResults.Clear();
        if (!retainOccurrencesAndOwners)
        {
            this.sourceOccurrences.Clear();
            this.sourceNativeGroups.Clear();
        }
        this.visiblePositions.Clear();
    }
}
