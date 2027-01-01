using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class ChatMessageHtmlModel
{
    internal bool HasOwnedCallCorrelation(RunningMessageDelta change) => change.IsContentDelta &&
        change.Contents.Any(content => content.OwnedValue is FunctionCallContent call &&
            this.ownedCalls.TryGetValue(content.Content, out var previous) && previous.Call.CallId != call.CallId);

    private sealed class CallCorrelationCorrection
    {
        internal readonly Dictionary<string, bool> PreviousClaims = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, FunctionResultContent?> PreviousWinners = new(StringComparer.Ordinal);
        internal readonly Dictionary<OwnedCallTarget, ResultTarget> Targets = [];
    }

    private CallCorrelationCorrection BeginOwnedCallCorrelation(RunningMessageDelta change)
    {
        var correction = new CallCorrelationCorrection();
        foreach (var content in change.Contents)
        {
            var target = this.ownedCalls[content.Content];
            var call = (FunctionCallContent)content.OwnedValue!;
            if (target.Call.CallId == call.CallId) continue;
            Remember(target.Call.CallId);
            Remember(call.CallId);
            correction.Targets[target] = target.Call.CallId is { } oldId
                ? this.resultTargets[oldId].First(item => ReferenceEquals(item.CallTarget, target))
                : new(target.Id, false, false, target);
        }
        return correction;

        void Remember(string? callId)
        {
            if (callId is null || correction.PreviousClaims.ContainsKey(callId)) return;
            correction.PreviousClaims.Add(callId, this.ClaimsOwnedResults(callId));
            correction.PreviousWinners.Add(callId,
                this.inlineResultsByCall.TryGetValue(callId, out var results) ? results.First?.Value.Value : null);
        }
    }

    private void ReindexOwnedCallTarget(OwnedCallTarget target, string? oldId)
    {
        var previous = new ResultTarget(target.Id, false, false, target);
        if (oldId is not null)
        {
            var oldTargets = this.resultTargets[oldId];
            var position = oldTargets.FindIndex(item => ReferenceEquals(item.CallTarget, target));
            previous = oldTargets[position];
            oldTargets.RemoveAt(position);
            if (oldTargets.Count == 0)
            {
                this.resultTargets.Remove(oldId);
                this.contentCallIds.Remove(oldId);
            }
        }
        if (target.Call.CallId is not { } callId) return;
        this.contentCallIds.Add(callId);
        if (!this.resultTargets.TryGetValue(callId, out var targets)) this.resultTargets[callId] = targets = [];
        var next = targets.FindIndex(item => item.CallTarget!.Occurrence.Value > target.Occurrence.Value);
        targets.Insert(next < 0 ? targets.Count : next, previous);
    }

    private void EndOwnedCallCorrelation(CallCorrelationCorrection correction, string? flatDestination)
    {
        foreach (var target in correction.Targets.Keys)
        {
            if (!this.resultsAdjacentToCall.TryGetValue(target.Occurrence, out var results)) continue;
            foreach (var token in results)
            {
                this.ResultEligibilityVisits++;
                if (this.ownedInlineResults.Remove(token, out var previous))
                    this.inlineResultsByCall[previous.Value.CallId!].Remove(previous.Position);
                var owned = this.ownedResultOccurrences[token];
                if (ChatToolResultEligibility.IsInline(owned.Value, owned.AdjacentCallId))
                    this.InsertOwnedInlineResult(token, owned.Value);
            }
        }
        foreach (var (callId, winner) in correction.PreviousWinners)
            this.PublishOwnedInlineWinner(callId, winner);
        foreach (var (call, previous) in correction.Targets)
        {
            if (call.Call.CallId is not { } callId)
            {
                call.InlineResult = null;
                this.PublishFrozenResult(previous, null);
                continue;
            }
            var targets = this.resultTargets[callId];
            var position = targets.FindIndex(item => ReferenceEquals(item.CallTarget, call));
            var current = targets[position];
            var winner = this.inlineResultsByCall.TryGetValue(callId, out var eligible) ? eligible.First?.Value.Value : null;
            call.InlineResult = winner;
            if (!ReferenceEquals(correction.PreviousWinners[callId], winner)) continue;
            FunctionResultContent? effective = winner;
            if (effective is null) this.supplementalResults?.TryGetValue(callId, out effective);
            this.PublishFrozenResult(current, effective);
            targets[position] = current with { HasInlineResult = winner is not null, HasResult = effective is not null };
        }
        foreach (var (callId, claimed) in correction.PreviousClaims)
        {
            if (claimed == this.ClaimsOwnedResults(callId) ||
                !this.resultOccurrencesByCall.TryGetValue(callId, out var results)) continue;
            foreach (var token in results)
            {
                this.ResultClaimVisits++;
                var result = this.ownedResultOccurrences[token];
                if (this.ClaimsOwnedResults(callId)) this.RemoveOwnedStandaloneResult(result);
                else this.PublishOwnedStandaloneResult(result, flatDestination);
            }
        }
        this.ResetEmptyOwnedResultTail();
    }

    internal bool SetOwnedSupplementalWinner(string callId, FunctionResultContent? result)
    {
        FunctionResultContent? previous = null;
        this.supplementalResults?.TryGetValue(callId, out previous);
        if (ReferenceEquals(previous, result)) return false;
        var claimed = this.ClaimsOwnedResults(callId);
        if (result is null) this.supplementalResults?.Remove(callId);
        else (this.supplementalResults ??= new(StringComparer.Ordinal))[callId] = result;
        if (this.resultTargets.TryGetValue(callId, out var targets))
            for (var index = 0; index < targets.Count; index++)
            {
                var target = targets[index];
                if (target.HasInlineResult) continue;
                if (this.IsInserted) this.PublishFrozenResult(target, result);
                targets[index] = target with { HasResult = result is not null };
                if (target.CallTarget?.HasLiveBinding != true) this.bindingsNeedResults = true;
            }
        this.ReconcileOwnedResultClaims(callId, claimed);
        return true;
    }
}

internal sealed partial class ToolCallGroupHtmlModel
{
    internal void ReindexOwnedCallCorrelation(ChatMessageHtmlModel model, int ordinal, string? oldId, string? callId)
    {
        if (!this.isRunning) return;
        var positions = this.pendingPositionsByMember[model];
        if (oldId is not null)
        {
            var previous = positions[oldId];
            this.PendingMetadataVisits++;
            if (!previous.Remove(ordinal))
                throw new InvalidOperationException("A call correction lost its pending ordinal.");
            if (previous.Count == 0) positions.Remove(oldId);
        }
        if (callId is not null)
        {
            if (!positions.TryGetValue(callId, out var current)) positions[callId] = current = [];
            this.PendingMetadataVisits++;
            if (!current.Add(ordinal))
                throw new InvalidOperationException("A call correction duplicated its pending ordinal.");
        }
        var states = this.pendingByMember[model];
        var old = states[ordinal];
        var pending = !model.HasResultForCall(callId);
        if (old.Pending != pending)
        {
            states[ordinal] = (old.Name, pending);
            if (pending)
            {
                this.AddPending(old.Name);
                this.ReorderPendingName(old.Name);
            }
            else this.RemovePending(old.Name);
        }
        this.EmitSummaryUpdate();
    }
}
