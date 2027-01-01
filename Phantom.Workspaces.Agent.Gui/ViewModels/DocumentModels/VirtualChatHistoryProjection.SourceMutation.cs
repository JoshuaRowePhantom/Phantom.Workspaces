using System.Collections.Specialized;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class VirtualChatHistoryProjection
{
    private sealed class SourceMutation
    {
        internal readonly HashSet<Entry> Affected = [];
        internal readonly HashSet<Entry> Regroup = [];
        internal readonly HashSet<Entry> Retired = [];
        internal readonly HashSet<Entry> NativeBoundaries = [];
        internal readonly HashSet<(Entry Owner, string Call)> ChangedResults = [];
        internal readonly Dictionary<Entry, List<(Entry Owner, string Call, int Position, int Content)>> ShiftedResults = [];
        internal readonly HashSet<string> Calls = new(StringComparer.Ordinal);
    }

    private SourceMutation PrepareSourceMutation(AgentChatPresentationSource.Append change,
        AgentChatHistoryItem?[] incoming)
    {
        int Map(int position)
        {
            var oldEnd = change.OldIndex + change.OldCount;
            return change.Action switch
            {
                NotifyCollectionChangedAction.Add => position < change.NewIndex ? position : position + incoming.Length,
                NotifyCollectionChangedAction.Remove => position < change.OldIndex ? position :
                    position < oldEnd ? -1 : position - change.OldCount,
                NotifyCollectionChangedAction.Replace => position < oldEnd ? position :
                    position + incoming.Length - change.OldCount,
                NotifyCollectionChangedAction.Move => position >= change.OldIndex && position < oldEnd
                    ? change.NewIndex + position - change.OldIndex
                    : MoveOutside(position),
                _ => throw new InvalidOperationException("Reset uses its replacement snapshot, not ordinal repair."),
            };
        }
        int MoveOutside(int position)
        {
            var removed = position < change.OldIndex ? position : position - change.OldCount;
            return removed < change.NewIndex ? removed : removed + change.OldCount;
        }
        var mutation = new SourceMutation();
        var first = change.Action == NotifyCollectionChangedAction.Add ? change.NewIndex :
            change.Action == NotifyCollectionChangedAction.Move ? Math.Min(change.OldIndex, change.NewIndex) : change.OldIndex;
        var end = change.Action == NotifyCollectionChangedAction.Move
            ? Math.Max(change.OldIndex, change.NewIndex) + change.OldCount :
            change.Action == NotifyCollectionChangedAction.Replace && incoming.Length == change.OldCount
                ? change.OldIndex + change.OldCount : this.entries.Count;
        var shifted = this.entries.Indexed(first, end).ToArray();
        this.SourceOrdinalMutationVisits += shifted.Length;
        if (change.Action != NotifyCollectionChangedAction.Add)
            foreach (var (position, entry) in this.entries.Indexed(change.OldIndex, change.OldIndex + change.OldCount))
            {
                mutation.Affected.Add(entry);
                if (change.Action == NotifyCollectionChangedAction.Remove ||
                    change.Action == NotifyCollectionChangedAction.Replace &&
                    incoming[position - change.OldIndex] is null)
                    mutation.Retired.Add(entry);
            }
        foreach (var boundary in new[] { first, change.OldIndex, change.OldIndex + change.OldCount,
                     change.NewIndex, change.NewIndex + incoming.Length }.Where(index => index >= 0))
        {
            this.AddSourceMutationGroups(mutation, boundary);
            if (mutation.Affected.Any(entry => this.sourceBarriers.Contains(entry.Position)) ||
                incoming.Any(item => item is not null && item.Contents.Any(content =>
                    content is not FunctionCallContent &&
                    ChatOutputHtmlRenderer.IsContentVisible(content, this.reasoningVisible))))
            {
                var followingBarrier = After(this.sourceBarriers, Math.Max(-1, boundary - 1)) ?? int.MaxValue;
                foreach (var position in this.sourceResultRows.GetViewBetween(boundary, followingBarrier))
                    this.QueueSourceRepair(this.entries[position]);
            }
        }
        mutation.Regroup.UnionWith(mutation.Affected);
        foreach (var entry in mutation.Regroup)
            if (entry.SourceGroup?.Root.RetainsNativeBoundary == true) mutation.NativeBoundaries.Add(entry);
        foreach (var entry in mutation.Affected)
        {
            foreach (var call in entry.Item.Contents.OfType<FunctionCallContent>())
                if (call.CallId is { } callId) mutation.Calls.Add(callId);
        }
        foreach (var item in incoming.OfType<AgentChatHistoryItem>())
            foreach (var call in item.Contents.OfType<FunctionCallContent>())
                if (call.CallId is { } callId) mutation.Calls.Add(callId);
        foreach (var entry in mutation.Affected)
        {
            foreach (var call in entry.Item.Contents.OfType<FunctionCallContent>())
                if (call.CallId is { } callId) this.QueueSourceResultsForCall(callId, entry.Position);
            this.UnregisterSourceMutationEntry(entry, mutation,
                invalidatePayload: change.Action != NotifyCollectionChangedAction.Move);
        }
        foreach (var (_, entry) in shifted)
        {
            if (mutation.Affected.Contains(entry)) continue;
            if (this.UnbindSourceResults(entry) is { } bindings)
                mutation.ShiftedResults.Add(entry, bindings);
        }
        void Rebase(SortedSet<int> positions)
        {
            if (first >= end) return;
            var affected = positions.GetViewBetween(first, end - 1).ToArray();
            foreach (var position in affected) positions.Remove(position);
            foreach (var position in affected)
                if (Map(position) is var mapped && mapped >= 0) positions.Add(mapped);
        }
        Rebase(this.sourceCallRows);
        Rebase(this.sourceBarriers);
        Rebase(this.sourceGroupBarriers);
        Rebase(this.sourceToolBoundaries);
        Rebase(this.sourceRunTokens);
        Rebase(this.sourceRunTransitions);
        Rebase(this.sourceResultRows);
        foreach (var call in shifted.SelectMany(row => row.Value.Item.Contents.OfType<FunctionCallContent>())
                     .Select(call => call.CallId).OfType<string>().Distinct(StringComparer.Ordinal))
            if (this.sourceCalls.TryGetValue(call, out var positions)) Rebase(positions);
        foreach (var call in shifted.SelectMany(row => row.Value.Item.Contents.OfType<FunctionResultContent>())
                     .Select(result => result.CallId).OfType<string>().Distinct(StringComparer.Ordinal))
            if (this.sourceResultRowsByCall.TryGetValue(call, out var positions)) Rebase(positions);
        var visible = this.visiblePositions.Between(first, end).ToArray();
        foreach (var position in visible) this.visiblePositions.Remove(position);
        foreach (var position in visible)
            if (Map(position) is var mapped && mapped >= 0) this.visiblePositions.Add(mapped);
        foreach (var group in shifted.Select(row => row.Value.SourceGroup?.Root).OfType<Group>().Distinct())
        {
            var names = group.SourceNames.Select(pair =>
                (Name: pair.Key, Previous: pair.Value, Mapped: Map(pair.Value.Position)))
                .Where(name => name.Mapped != name.Previous.Position).ToArray();
            foreach (var name in names) group.SourceNameOrder.Remove(name.Previous);
            foreach (var name in names)
            {
                var position = (name.Mapped, name.Previous.Content);
                group.SourceNames[name.Name] = position;
                group.SourceNameOrder.Add(position, name.Name);
            }
        }
        foreach (var (position, entry) in shifted)
        {
            entry.Position = Map(position);
            if (entry.ImportedSlot is { } slot && entry.Position >= 0)
                slot.Model.SourceIndex = entry.Position;
        }
        return mutation;
    }

    private void AddSourceMutationGroups(SourceMutation mutation, int boundary)
    {
        void Add(int? position)
        {
            if (position is not { } index || this.entries[index].SourceGroup?.Root is not { } group) return;
            var first = Math.Min(index, boundary) + 1;
            var last = Math.Max(index, boundary) - 1;
            if (first <= last && FirstOrNull(this.sourceGroupBarriers.GetViewBetween(first, last), false) is not null)
                return;
            mutation.Regroup.UnionWith(group.SourceMembers);
        }
        Add(boundary == int.MaxValue ? null : Before(this.sourceCallRows, boundary + 1));
        Add(After(this.sourceCallRows, boundary - 1));
    }

    private void UnregisterSourceMutationEntry(Entry entry, SourceMutation mutation, bool invalidatePayload)
    {
        var position = entry.Position;
        this.RemoveSourceDependency(entry);
        if (this.sourceWaitingBarriers.TryGetValue(entry, out var waiting))
            foreach (var dependent in waiting) this.QueueSourceRepair(dependent);
        if (this.UnbindSourceResults(entry) is { } bindings)
            foreach (var binding in bindings) mutation.ChangedResults.Add((binding.Owner, binding.Call));
        foreach (var call in entry.Item.Contents.OfType<FunctionCallContent>())
            if (call.CallId is { } callId && this.sourceCalls.TryGetValue(callId, out var calls))
            {
                calls.Remove(position);
                if (calls.Count == 0) this.sourceCalls.Remove(callId);
            }
        foreach (var result in entry.Item.Contents.OfType<FunctionResultContent>())
            if (result.CallId is { } callId && this.sourceResultRowsByCall.TryGetValue(callId, out var results))
            {
                results.Remove(position);
                if (results.Count == 0) this.sourceResultRowsByCall.Remove(callId);
            }
        if (entry.Item.AssistantRunId is { } run && this.runs.TryGetValue(run, out var members))
        {
            members.Remove(entry);
            if (members.Count == 0) this.runs.Remove(run);
        }
        this.sourceCallRows.Remove(position);
        this.sourceResultRows.Remove(position);
        this.sourceBarriers.Remove(position);
        this.sourceGroupBarriers.Remove(position);
        this.sourceToolBoundaries.Remove(position);
        this.visiblePositions.Remove(position);
        this.sourceRunTokens.Remove(position);
        this.sourceRunTransitions.Remove(position);
        if (After(this.sourceRunTokens, position) is { } next)
        {
            this.sourceRunTransitions.Remove(next);
            if (Before(this.sourceRunTokens, next) is { } previous &&
                this.entries[previous].Item.AssistantRunId != this.entries[next].Item.AssistantRunId)
                this.sourceRunTransitions.Add(next);
        }
        entry.SourceGroup = null;
        entry.Group = null;
        if (invalidatePayload) entry.RequiresReconcile = true;
    }

    private void CompleteSourceMutation(AgentChatPresentationSource.Append change, SourceMutation mutation)
    {
        foreach (var entry in mutation.Retired)
        {
            entry.Visible = false;
            ReconcileImportedOwnership(entry);
            this.sourceOccurrences.Remove(entry.Identity);
            this.sourceRepairSet.Remove(entry);
            mutation.Affected.Remove(entry);
            mutation.Regroup.Remove(entry);
        }
        if (change.Action != NotifyCollectionChangedAction.Remove)
            foreach (var (position, entry) in this.entries.Indexed(change.NewIndex, change.NewIndex + change.RowCount))
            {
                entry.Position = position;
                mutation.Affected.Add(entry);
                mutation.Regroup.Add(entry);
            }
        foreach (var (entry, bindings) in mutation.ShiftedResults)
        {
            foreach (var binding in bindings)
                this.BindSourceResult(entry, binding.Owner, binding.Call, binding.Content);
            entry.ResultOwners = bindings.Select(binding => binding.Owner).ToArray();
        }
        // Group splits/joins need ordered structural metadata, not payload classification
        // or model invalidation for every otherwise unchanged member.
        foreach (var entry in mutation.Regroup)
        {
            this.sourceCallRows.Remove(entry.Position);
            entry.SourceGroup = null;
        }
        var affected = mutation.Affected.OrderBy(entry => entry.Position).ToArray();
        foreach (var entry in affected)
        {
            this.RegisterRun(entry);
            this.RegisterSourceStructure(entry);
        }
        foreach (var entry in affected)
        {
            this.sourceRepairSet.Remove(entry);
            if (change.Action != NotifyCollectionChangedAction.Move || entry.Version == 0 ||
                ChatMessageHtmlTransformer.IsToolResultOnlyItem(entry.Item))
                this.ClassifySourceEntry(entry);
            else
            {
                if (entry.Visible) this.visiblePositions.Add(entry.Position);
                this.ClassifyContiguousBoundary(entry);
            }
        }
        foreach (var entry in affected)
            foreach (var call in entry.Item.Contents.OfType<FunctionCallContent>())
                if (call.CallId is { } callId && mutation.Calls.Contains(callId))
                    this.QueueSourceResultsForCall(callId, entry.Position);
        this.RepairSourceDependencies();
        foreach (var entry in mutation.Regroup.OrderBy(entry => entry.Position))
        {
            this.SourceGroupMutationVisits++;
            this.IndexSourceGroup(entry, mutation.NativeBoundaries.Contains(entry));
        }
        foreach (var binding in mutation.ChangedResults)
            this.RefreshSourceOwnerResult(binding.Owner, binding.Call);
        this.ReuseSourceNativeOwners(mutation.Regroup);
        this.onlyNonStructuralChanges = false;
    }
}
