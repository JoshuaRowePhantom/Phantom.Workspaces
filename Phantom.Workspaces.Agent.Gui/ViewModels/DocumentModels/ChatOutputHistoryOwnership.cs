using System.Collections.Specialized;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class ChatMessageHtmlModel
{
    internal void AdoptFrozenPromotion(AgentChatHistoryItem source, AgentChatHistoryPromotion promotion)
    {
        foreach (var transfer in promotion.MaterializedTransfers)
            if (transfer.OwnerId != promotion.Owner.PresentationOwnerId ||
                transfer.OwnerRevision != promotion.Revision || transfer.Message != promotion.Tokens.Message ||
                !promotion.Tokens.Contents.Contains(transfer.Content) ||
                transfer.PreviousCaptureVersion <= 0 || transfer.CaptureVersion <= 0 ||
                !promotion.PayloadReferences.Contains(transfer.Reference))
                throw new InvalidOperationException("Materialized history adoption lost its exact promotion authority.");
        this.AdoptFrozenSource(source, promotion.Tokens);
    }

    internal void AdoptFrozenSource(AgentChatHistoryItem source, RunningMessageTokens tokens)
    {
        if (!this.ownsFrozenContents || this.ownedContentOccurrences is null ||
            !this.ownedContentOccurrences.SequenceEqual(tokens.Contents))
            throw new InvalidOperationException("History adoption requires the published content occurrences.");
        this.source = source;
        this.UpdateForReplacement(source, this.IsInserted, preserveUnchangedBindings: true);
    }

    internal bool HasOwnedContents(IReadOnlyList<ContentOccurrence> contents)
        => this.ownsFrozenContents && this.ownedContentOccurrences?.SequenceEqual(contents) == true;

    internal bool HasOwnedContentPrefix(IReadOnlyList<ContentOccurrence> contents)
        => this.ownsFrozenContents && this.ownedContentOccurrences is { } previous &&
            previous.Count <= contents.Count && previous.SequenceEqual(contents.Take(previous.Count));

    internal bool ContainsOwnedContentSequence(IReadOnlyList<ContentOccurrence> contents)
    {
        if (!this.ownsFrozenContents || this.ownedContentOccurrences is not { } previous ||
            previous.Count > contents.Count) return false;
        var index = 0;
        foreach (var content in contents)
            if (index < previous.Count && previous[index] == content) index++;
        return index == previous.Count;
    }

    internal static bool HasToolBodyOrigin(AgentChatHistoryItem source)
        // Availability controls disclosure, not whether a snapshot owns this occurrence.
        => source.Contents.Any(content =>
            (AgentLiveToolBody.Available(content)?.Reference ??
                Llm.Interfaces.AgentDisplayHistorySerialization.LazyPayloadReference(content))?.OriginId is not null);
}

internal sealed partial class ToolCallGroupHtmlModel
{
    internal string? HistoryOwnerContainer { get; set; }
    internal string BuildRetainedHtml() => this.BuildHtml(
        string.Concat(this.members.Select(member => member.BuildGroupedMemberHtml())),
        string.Concat(this.members.Select(member => member.BuildGroupedMemberPostGroupHtml())));

    internal void CompleteSourceOwnership()
    {
        if (!this.isRunning) return;
        this.isRunning = false;
        this.EmitSummaryUpdate();
    }
}

internal sealed partial class ChatMessageHtmlTransformer
{
    private readonly Dictionary<MessageOccurrence, RenderSlot> messageSlotsByOccurrence = [];
    private readonly Dictionary<int, RenderSlot> historyAdoptions = [];
    internal readonly HashSet<ToolCallGroupHtmlModel> HistoryOwnedGroups = [];

    private void DetachUncommittedHistoryMembers()
    {
        foreach (var cohort in this.Target.Where(slot => !slot.IsAdoptedIntoHistory &&
                     slot.Group?.HistoryOwnerContainer is not null).GroupBy(slot => slot.Group!))
        {
            var removed = new HashSet<ChatMessageHtmlModel>();
            foreach (var slot in cohort)
            {
                slot.Model.RemoveRetainedGroupedElements();
                slot.Model.IsInserted = false;
                removed.Add(slot.Model);
            }

            cohort.Key.RemoveMembers(removed);
        }
    }

    private bool TryReplayRetainedOwnedSnapshot(IReadOnlyList<NotifyCollectionChangedEventArgs> changes)
    {
        var reset = changes.Count == 1 && changes[0].Action == NotifyCollectionChangedAction.Reset;
        var replacementIndices = changes.Count > 0 && changes.All(change =>
            change.Action == NotifyCollectionChangedAction.Replace &&
            change.NewItems is { Count: > 0 } && change.NewItems.Count == change.OldItems?.Count)
                ? changes.SelectMany(change => Enumerable.Range(change.NewStartingIndex, change.NewItems!.Count)).ToArray()
                : [];
        var replacements = replacementIndices.Length > 0 && this.Source.Count == this.Target.Count &&
            replacementIndices.Distinct().Count() == replacementIndices.Length &&
            replacementIndices.Any(index => this.Source[index].Contents.Count >
                this.Target[index].Model.Source.Contents.Count);
        if (!this.isRunning || !this.ownsFrozenContents || this.sourceOwnerId is null ||
            !reset && !replacements ||
            this.Source.Count < this.Target.Count ||
            !this.Target.Any(slot => slot.IsAdoptedIntoHistory || slot.Model.HasInlineToolSegments ||
                ChatMessageHtmlModel.HasToolBodyOrigin(slot.Model.Source)) &&
                !this.Source.Any(ChatMessageHtmlModel.HasToolBodyOrigin))
            return false;
        var changed = replacements ? replacementIndices.ToHashSet() : null;
        var tokens = new RunningMessageTokens?[this.Source.Count];
        for (var index = 0; index < tokens.Length; index++)
        {
            if (changed is not null && !changed.Contains(index)) continue;
            var snapshot = this.applyingBaselines?.GetValueOrDefault((index, this.Source[index]));
            if (snapshot is null)
            {
                if (!this.creationTokens.TryGetValue(this.Source[index], out var captured) ||
                    !captured.TryPeek(out snapshot))
                    return false;
            }
            tokens[index] = snapshot;
            if (index < this.Target.Count &&
                (this.Target[index].SourceOwnerId != this.sourceOwnerId ||
                 this.Target[index].SourceMessageOccurrence != snapshot.Message ||
                 !(this.Target[index].Model.HasOwnedContents(snapshot.Contents) ||
                   !this.Target[index].IsAdoptedIntoHistory &&
                   this.Target[index].Model.ContainsOwnedContentSequence(snapshot.Contents))))
                return false;
        }
        var retainedCount = this.Target.Count;
        for (var index = 0; index < retainedCount; index++)
        {
            if (tokens[index] is not { } snapshot) continue;
            var item = this.Source[index];
            this.creationTokens.Remove(item);
            var previous = this.Target[index].Model.Source;
            var previousCount = previous.Contents.Count;
            if (previousCount == item.Contents.Count ||
                !this.Target[index].Model.HasOwnedContentPrefix(snapshot.Contents))
            {
                this.applyingBaselines![(index, item)] = snapshot;
                this.ApplySourceChange(new(NotifyCollectionChangedAction.Replace, item, previous, index));
                continue;
            }

            // Reconcile the captured prefix before applying its authorized new occurrences.
            // Treating the entire reset as a replacement would retire already-adopted owners.
            var prefix = item with { Contents = AgentChatContentSnapshot.From(item.Contents.Take(previousCount).ToArray()) };
            var prefixChanges = Enumerable.Range(0, previousCount)
                .Select(position => new RunningContentDelta(snapshot.Contents[position],
                    RunningContentChangeKind.Replace, position, prefix.Contents[position])).ToArray();
            this.ApplyRetainedSnapshotDelta(index, previous, prefix, new(snapshot.Message,
                RunningMessageChangeKind.Replace, index, -1, prefix, prefixChanges, IsContentDelta: true));
            var appended = Enumerable.Range(previousCount, item.Contents.Count - previousCount)
                .Select(position => new RunningContentDelta(snapshot.Contents[position],
                    RunningContentChangeKind.Append, position, item.Contents[position])).ToArray();
            var change = new RunningMessageDelta(snapshot.Message, RunningMessageChangeKind.Replace,
                index, -1, item, appended, IsContentDelta: true);
            this.ApplyRetainedSnapshotDelta(index, prefix, item, change);
        }
        if (this.Source.Count > retainedCount)
            this.ApplySourceChange(new(NotifyCollectionChangedAction.Add,
                this.Source.Skip(retainedCount).ToArray(), retainedCount));
        return true;
    }

    private void ApplyRetainedSnapshotDelta(int index, AgentChatHistoryItem previous,
        AgentChatHistoryItem incoming, RunningMessageDelta change)
    {
        var notification = new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Replace, incoming, previous, index);
        this.applyingOwnedChange = change;
        try
        {
            if (!this.TryApplyOwnedChange(notification, change))
                this.ApplySourceChange(notification);
        }
        finally { this.applyingOwnedChange = null; }
    }

    internal RenderSlot? FindMessageOccurrence(MessageOccurrence occurrence)
        => this.messageSlotsByOccurrence.GetValueOrDefault(occurrence);

    internal void StageHistoryAdoption(int index, RenderSlot slot)
        => this.historyAdoptions.Add(index, slot);

    internal void DetachForVirtualOwnership() => this.DetachSourceNotifications();

    private void RegisterAdoptedCallIds(RenderSlot slot)
    {
        var published = slot.Model.ContentCallIds.Where(this.sharedSlotByCallId.ContainsKey)
            .ToDictionary(id => id, id => this.sharedSlotByCallId[id], StringComparer.Ordinal);
        this.AddCallIdsToIndex(slot.Model.Source, slot);
        foreach (var (id, owner) in published) this.sharedSlotByCallId[id] = owner;
    }

    protected override RenderSlot CreateForInsert(int index, AgentChatHistoryItem sourceItem)
    {
        if (!this.historyAdoptions.Remove(index, out var slot)) return base.CreateForInsert(index, sourceItem);
        this.nextCreateIndex++;
        slot.Model.SourceIndex = index;
        return slot;
    }
}

internal sealed partial class ChatOutputHtmlProjectionState
{
    private readonly Dictionary<AgentChatRunningItem, RunningChatItemHtmlModel> runningModelsByOwner =
        new(ReferenceEqualityComparer.Instance);

    internal void StageHistoryPromotion(AgentChatHistoryPromotionEventArgs change)
        => this.StageHistoryPromotion(change, null);

    internal void StageHistoryPromotion(AgentChatHistoryPromotionEventArgs change,
        AgentChatPresentationSource.Row? baseline)
    {
        for (var index = 0; index < change.Promotions.Length; index++)
        {
            if (change.Promotions[index] is not { } ticket) continue;
            var owner = this.runningModelsByOwner[ticket.Owner];
            var slot = owner.FindMessageOccurrence(ticket.Tokens.Message) ??
                throw new InvalidOperationException("History adoption requires its published message occurrence.");
            if (slot.SourceOwnerId != owner.ElementId)
                throw new InvalidOperationException("History adoption requires its exact source owner.");
            slot.Model.AdoptFrozenPromotion((AgentChatHistoryItem)change.NewItems![index]!, ticket);
            slot.IsAdoptedIntoHistory = true;
            if (this.virtualHistory is null)
                this.historyTransformer!.StageHistoryAdoption(change.NewStartingIndex + index, slot);
            else
                this.virtualHistory.StageAdoption(change.NewStartingIndex + index, slot,
                    baseline is null ? null : AgentChatPresentationSource.Subscription.Project(baseline));
            if (!slot.HasDomElement) continue;
            var root = slot.Group?.GroupId ?? slot.Model.ElementId;
            if (slot.Group is { } group)
            {
                if (group.HistoryOwnerContainer is not null) continue;
                group.HistoryOwnerContainer = ChatOutputHtmlRenderer.HistoryContainerId;
                owner.RecordHistoryOwnedGroup(group);
            }
            if (this.virtualHistory is null)
                this.sink.MoveContent(new(root, root, ChatOutputHtmlRenderer.HistoryContainerId,
                    ChatOutputHtmlRenderer.HistoryContainerId, null, null));
        }
    }
}
