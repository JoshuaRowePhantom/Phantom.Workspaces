using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class ChatMessageHtmlTransformer
{
    private readonly Dictionary<string, SortedSet<int>> callOwnersById = new(StringComparer.Ordinal);
    private readonly Dictionary<RenderSlot, int> indexedCallPositions = [];
    private readonly Dictionary<string, SortedSet<int>> resultRowsByCallId = new(StringComparer.Ordinal);
    private readonly Dictionary<int, HashSet<string>> indexedResultIds = [];
    private readonly Dictionary<int, List<(RenderSlot MatchedSlot, FunctionResultContent Result)>> resultAdmissions = [];
    private readonly Dictionary<(RenderSlot Owner, string CallId), SortedList<int, FunctionResultContent>> resultContributions = [];
    private bool ownershipLedgerDirty;
    internal long OwnershipMetadataVisits { get; private set; }

    private void ClearOwnershipIndex()
    {
        this.callOwnersById.Clear();
        this.indexedCallPositions.Clear();
        this.resultRowsByCallId.Clear();
        this.indexedResultIds.Clear();
        this.resultAdmissions.Clear();
        this.resultContributions.Clear();
        this.ownershipLedgerDirty = false;
    }

    private void RefreshOwnershipPositions()
    {
        this.callOwnersById.Clear();
        this.indexedCallPositions.Clear();
        this.resultRowsByCallId.Clear();
        this.indexedResultIds.Clear();
        this.ownershipLedgerDirty = this.Target.Count != 0;
        for (var index = 0; index < this.Target.Count; index++)
        {
            var slot = this.Target[index];
            this.OwnershipMetadataVisits++;
            if (this.isRunActive?.Invoke(slot.Model.Source.AssistantRunId) == true) continue;
            foreach (var callId in slot.Model.ContentCallIds) this.IndexCallOwner(callId, slot);
            if (IsToolResultOnlyItem(slot.Model.Source)) this.IndexResultRow(index);
        }
    }

    private void IndexCallOwner(string callId, RenderSlot slot)
    {
        this.OwnershipMetadataVisits++;
        if (!this.callOwnersById.TryGetValue(callId, out var owners))
            this.callOwnersById[callId] = owners = [];
        owners.Add(this.positions[slot]);
        this.indexedCallPositions[slot] = this.positions[slot];
    }

    private void UnindexCallOwner(string callId, RenderSlot slot)
    {
        this.OwnershipMetadataVisits++;
        if (this.indexedCallPositions.TryGetValue(slot, out var position) &&
            this.callOwnersById.TryGetValue(callId, out var owners))
        {
            owners.Remove(position);
            if (owners.Count == 0) this.callOwnersById.Remove(callId);
        }
    }

    private RenderSlot? FindIndexedCallOwner(string callId, int beforeIndex)
    {
        this.OwnershipMetadataVisits++;
        if (beforeIndex == 0 || !this.callOwnersById.TryGetValue(callId, out var owners)) return null;
        using var preceding = owners.GetViewBetween(0, beforeIndex - 1).Reverse().GetEnumerator();
        return preceding.MoveNext() ? this.Target[preceding.Current] : null;
    }

    private void ReindexOwnedCallSlot(RenderSlot slot, IReadOnlyList<string> callIds)
    {
        foreach (var callId in callIds)
        {
            this.OwnershipMetadataVisits++;
            if (!slot.Model.HasCallWithId(callId))
            {
                if (!slot.RegisteredCallIds.Remove(callId)) continue;
                this.UnindexCallOwner(callId, slot);
                this.RestoreSharedCallOwner(callId, slot);
            }
            else
            {
                if (slot.RegisteredCallIds.Add(callId)) this.IndexCallOwner(callId, slot);
                this.sharedSlotByCallId[callId] = this.Target[this.callOwnersById[callId].Max];
            }
        }
    }

    private void IndexResultRow(int index)
    {
        if (this.indexedResultIds.Remove(index, out var previous))
            foreach (var callId in previous)
            {
                var rows = this.resultRowsByCallId[callId];
                rows.Remove(index);
                if (rows.Count == 0) this.resultRowsByCallId.Remove(callId);
            }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var result in this.Target[index].Model.Source.Contents.Cast<FunctionResultContent>())
        {
            this.OwnershipMetadataVisits++;
            if (result.CallId is not { } callId || !ids.Add(callId)) continue;
            if (!this.resultRowsByCallId.TryGetValue(callId, out var rows))
                this.resultRowsByCallId[callId] = rows = [];
            rows.Add(index);
        }
        this.indexedResultIds[index] = ids;
    }

    private void RestoreSharedCallOwner(string callId, RenderSlot removed)
    {
        if (!this.sharedSlotByCallId.TryGetValue(callId, out var current) || !ReferenceEquals(current, removed)) return;
        if (this.callOwnersById.TryGetValue(callId, out var owners) && owners.Count != 0)
            this.sharedSlotByCallId[callId] = this.Target[owners.Max];
        else this.sharedSlotByCallId.Remove(callId);
    }

    private bool TryMatchResultRow(AgentChatHistoryItem item, int resultIndex,
        out List<(RenderSlot MatchedSlot, FunctionResultContent Result)> matches)
    {
        matches = [];
        foreach (var content in item.Contents)
        {
            this.OwnershipMetadataVisits++;
            var result = (FunctionResultContent)content;
            var owner = result.CallId is { } callId ? this.FindIndexedCallOwner(callId, resultIndex) : null;
            if (owner is null ||
                item.AssistantRunId is not null && owner.Model.Source.AssistantRunId is not null &&
                    item.AssistantRunId != owner.Model.Source.AssistantRunId ||
                resultIndex > 0 && this.Target[resultIndex - 1].VisibleBarrierAfter > this.positions[owner])
            {
                matches.Clear();
                return false;
            }
            matches.Add((owner, result));
        }
        return matches.Count != 0;
    }

    private void RecordResultAdmission(int index, List<(RenderSlot MatchedSlot, FunctionResultContent Result)> matches)
    {
        if (this.resultAdmissions.Remove(index, out var previous))
            foreach (var (owner, result) in previous)
            {
                var key = (owner, result.CallId!);
                if (!this.resultContributions.TryGetValue(key, out var rows)) continue;
                var position = rows.IndexOfKey(index);
                if (position < 0) continue;
                this.OwnershipMetadataVisits += rows.Count - position;
                rows.RemoveAt(position);
                if (rows.Count == 0) this.resultContributions.Remove(key);
            }
        this.resultAdmissions[index] = matches;
        foreach (var (owner, result) in matches)
        {
            this.OwnershipMetadataVisits++;
            var key = (owner, result.CallId!);
            if (!this.resultContributions.TryGetValue(key, out var rows))
                this.resultContributions[key] = rows = [];
            var position = rows.IndexOfKey(index);
            if (position < 0)
            {
                var insertion = 0;
                var end = rows.Count;
                while (insertion < end)
                {
                    this.OwnershipMetadataVisits++;
                    var middle = insertion + (end - insertion) / 2;
                    if (rows.Keys[middle] < index) insertion = middle + 1;
                    else end = middle;
                }
                this.OwnershipMetadataVisits += rows.Count - insertion;
            }
            rows[index] = result;
        }
    }

    private void RestoreOwnershipLedger(SupplementalResultPlan plan)
    {
        this.resultAdmissions.Clear();
        this.resultContributions.Clear();
        foreach (var (index, matches) in plan.MatchesByResult) this.RecordResultAdmission(index, matches);
        this.ownershipLedgerDirty = false;
    }

    private void EnsureOwnershipLedger()
    {
        if (this.ownershipLedgerDirty) this.RestoreOwnershipLedger(this.PlanSupplementalResults());
    }

    private void RepairOwnedCallResultOwners(int changedIndex, IReadOnlyList<string> callIds)
    {
        var candidates = new SortedSet<int>();
        foreach (var callId in callIds)
        {
            this.OwnershipMetadataVisits++;
            if (!this.resultRowsByCallId.TryGetValue(callId, out var rows)) continue;
            var end = this.Target.Count;
            if (this.callOwnersById.TryGetValue(callId, out var owners))
            {
                using var next = owners.GetViewBetween(changedIndex + 1, int.MaxValue).GetEnumerator();
                if (next.MoveNext()) end = next.Current;
            }
            if (end <= changedIndex + 1) continue;
            foreach (var index in rows.GetViewBetween(changedIndex + 1, end - 1))
            {
                this.OwnershipMetadataVisits++;
                candidates.Add(index);
            }
        }
        var changed = new HashSet<(RenderSlot Owner, string CallId)>();
        foreach (var index in candidates)
        {
            this.OwnershipMetadataVisits++;
            var slot = this.Target[index];
            var admitted = this.TryMatchResultRow(slot.Model.Source, index, out var matches);
            if (admitted == slot.HasDomElement)
            {
                this.ReconcileRetainedResultAdmission(index, candidates.Max, changed);
                return;
            }
            this.resultAdmissions.TryGetValue(index, out var previous);
            if (previous is not null && previous.SequenceEqual(matches)) continue;
            if (previous is not null)
                foreach (var (owner, result) in previous) changed.Add((owner, result.CallId!));
            foreach (var (owner, result) in matches) changed.Add((owner, result.CallId!));
            this.RecordResultAdmission(index, matches);
        }
        foreach (var (owner, callId) in changed)
        {
            this.OwnershipMetadataVisits++;
            var winner = this.resultContributions.TryGetValue((owner, callId), out var rows) ? rows.Values[^1] : null;
            if (this.SetOwnedSupplementalWinner(owner, callId, winner))
                owner.Group?.RefreshOwnedInlineResults(owner.Model, [callId]);
        }
    }
}
