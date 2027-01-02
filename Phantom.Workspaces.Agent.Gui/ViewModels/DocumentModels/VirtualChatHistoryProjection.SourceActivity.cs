using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class VirtualChatHistoryProjection
{
    private readonly Dictionary<string, SortedSet<int>> sourceResultRowsByCall = new(StringComparer.Ordinal);
    private readonly SortedSet<int> sourceResultRows = [];
    private readonly Dictionary<Entry, List<(Entry Owner, string Call, int Position, int Content)>> sourceResultBindings = [];
    private readonly Dictionary<Entry, Dictionary<string, SortedSet<(int Position, int Content)>>> sourceOwnerResults = [];

    private void RegisterSourceCalls(Entry entry)
    {
        if (entry.ImportedSlot?.IsAdoptedIntoHistory != true &&
            entry.Item.AssistantRunId is { } activeRun && this.activeRuns.Contains(activeRun)) return;
        foreach (var call in entry.Item.Contents.OfType<FunctionCallContent>())
        {
            if (call.CallId is not { } callId) continue;
            if (!this.sourceCalls.TryGetValue(callId, out var positions))
                this.sourceCalls.Add(callId, positions = []);
            positions.Add(entry.Position);
            if (this.sourceWaitingCalls.TryGetValue(callId, out var waiting))
                foreach (var dependent in waiting) this.QueueSourceRepair(dependent);
        }
    }

    private void RegisterSourceResults(Entry entry)
    {
        if (!ChatMessageHtmlTransformer.IsToolResultOnlyItem(entry.Item)) return;
        this.sourceResultRows.Add(entry.Position);
        foreach (var result in entry.Item.Contents.Cast<FunctionResultContent>())
        {
            if (result.CallId is not { } call) continue;
            if (!this.sourceResultRowsByCall.TryGetValue(call, out var positions))
                this.sourceResultRowsByCall.Add(call, positions = []);
            positions.Add(entry.Position);
        }
    }

    private void RefreshSourceOwnerResult(Entry owner, string call)
    {
        var owned = this.sourceOwnerResults.GetValueOrDefault(owner);
        FunctionResultContent? current = null;
        if (owned is not null && owned.TryGetValue(call, out var positions) && positions.Count != 0)
        {
            var latest = positions.Max;
            current = (FunctionResultContent)this.entries[latest.Position].Item.Contents[latest.Content];
        }
        else
        {
            owned?.Remove(call);
            if (owned?.Count == 0) this.sourceOwnerResults.Remove(owner);
        }
        if (ReferenceEquals(owner.Results?.GetValueOrDefault(call), current)) return;
        if (current is null)
        {
            owner.Results?.Remove(call);
            owner.PendingResults?.Remove(call);
            owner.RequiresReconcile = true;
        }
        else
        {
            (owner.Results ??= new(StringComparer.Ordinal))[call] = current;
            if (this.window.ContainsKey(owner.Identity))
                (owner.PendingResults ??= new(StringComparer.Ordinal))[call] = current;
        }
        owner.Version++;
        if (this.window.ContainsKey(owner.Identity)) this.MarkDirtyOwner(owner);
    }

    private List<(Entry Owner, string Call, int Position, int Content)>? UnbindSourceResults(Entry entry)
    {
        entry.ResultOwners = null;
        if (!this.sourceResultBindings.Remove(entry, out var bindings)) return null;
        foreach (var binding in bindings)
            this.sourceOwnerResults[binding.Owner][binding.Call].Remove((binding.Position, binding.Content));
        return bindings;
    }

    private void BindSourceResult(Entry entry, Entry owner, string call, int content)
    {
        if (!this.sourceOwnerResults.TryGetValue(owner, out var calls))
            this.sourceOwnerResults.Add(owner, calls = new(StringComparer.Ordinal));
        if (!calls.TryGetValue(call, out var positions)) calls.Add(call, positions = []);
        positions.Add((entry.Position, content));
        if (!this.sourceResultBindings.TryGetValue(entry, out var bindings))
            this.sourceResultBindings.Add(entry, bindings = []);
        bindings.Add((owner, call, entry.Position, content));
    }

    private void RefreshSourceResultBindings(Entry entry,
        List<(Entry Owner, string Call, int Position, int Content)>? previous)
    {
        this.sourceResultBindings.TryGetValue(entry, out var current);
        if (previous is null && current is null) return;
        var changed = new HashSet<(Entry Owner, string Call)>();
        if (previous is not null)
            foreach (var binding in previous) changed.Add((binding.Owner, binding.Call));
        if (current is not null)
            foreach (var binding in current) changed.Add((binding.Owner, binding.Call));
        foreach (var binding in changed) this.RefreshSourceOwnerResult(binding.Owner, binding.Call);
    }

    private void QueueSourceResultsAfterBarrier(int position)
    {
        if (position == int.MaxValue) return;
        var end = After(this.sourceBarriers, position) ?? int.MaxValue;
        foreach (var index in this.sourceResultRows.GetViewBetween(position + 1, end))
            this.QueueSourceRepair(this.entries[index]);
    }

    private void QueueSourceResultsForCall(string call, int position)
    {
        if (position == int.MaxValue || !this.sourceResultRowsByCall.TryGetValue(call, out var results)) return;
        var next = this.sourceCalls.TryGetValue(call, out var positions)
            ? After(positions, position) : null;
        var end = next is { } following ? following - 1 : int.MaxValue;
        if (end <= position) return;
        foreach (var index in results.GetViewBetween(position + 1, end))
            this.QueueSourceRepair(this.entries[index]);
    }

    private void ApplySourceActivity(Entry[] affected)
    {
        this.onlyNonStructuralChanges = false;
        var ordered = affected.OrderBy(entry => entry.Position).ToArray();
        var nativeBoundaries = affected.Where(entry => entry.SourceGroup?.Root.RetainsNativeBoundary == true).ToHashSet();
        foreach (var entry in ordered)
        {
            foreach (var call in entry.Item.Contents.OfType<FunctionCallContent>())
                if (call.CallId is { } callId && this.sourceCalls.TryGetValue(callId, out var positions))
                {
                    positions.Remove(entry.Position);
                    if (positions.Count == 0) this.sourceCalls.Remove(callId);
                }
            this.sourceCallRows.Remove(entry.Position);
            entry.SourceGroup = null;
        }
        foreach (var entry in ordered) this.RegisterSourceCalls(entry);
        foreach (var entry in ordered)
        {
            this.ClassifySourceEntry(entry);
            foreach (var call in entry.Item.Contents.OfType<FunctionCallContent>())
                if (call.CallId is { } callId) this.QueueSourceResultsForCall(callId, entry.Position);
        }
        foreach (var entry in ordered) this.IndexSourceGroup(entry, nativeBoundaries.Contains(entry));
        this.RepairSourceDependencies();
        this.ReuseSourceNativeOwners(ordered);
    }
}
