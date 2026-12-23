using System;
using System.Collections.Generic;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class ChatMessageHtmlModel
{
    private sealed class OwnedResultOccurrence(ChatMessageHtmlModel owner, ContentOccurrence token,
        FunctionResultContent value, ContentOccurrence? adjacentCall)
    {
        internal readonly ContentOccurrence Token = token;
        internal readonly ContentOccurrence? AdjacentCall = adjacentCall;
        internal string? AdjacentCallId => this.AdjacentCall is { } call &&
            owner.ownedCalls.TryGetValue(call, out var target) ? target.Call.CallId : null;
        internal FunctionResultContent Value = value;
        internal bool IsStandalone;
        internal bool UsesNativeDetails;
        internal string? ElementId;
        internal string BuildHtml() => ChatOutputHtmlRenderer.RenderOwnedStandaloneResult(
            this.ElementId!, this.Value, owner.toolFactory, owner.statusSink, out this.UsesNativeDetails);
    }

    private readonly Dictionary<ContentOccurrence, OwnedResultOccurrence> ownedResultOccurrences = [];
    private readonly Dictionary<string, HashSet<ContentOccurrence>> resultOccurrencesByCall = new(StringComparer.Ordinal);
    private readonly Dictionary<ContentOccurrence, HashSet<ContentOccurrence>> resultsAdjacentToCall = [];
    internal long ResultClaimVisits { get; private set; }
    internal long ResultPositionVisits { get; private set; }
    internal long ResultEligibilityVisits { get; private set; }

    private void RegisterOwnedResultOccurrence(int sourceIndex, FunctionResultContent result, ContentOccurrence? adjacentCall)
    {
        if (this.ownedContentOccurrences is not { } tokens) return;
        var token = tokens[sourceIndex];
        this.ownedResultOccurrences.Add(token, new(this, token, result, adjacentCall));
        if (adjacentCall is { } call)
        {
            if (!this.resultsAdjacentToCall.TryGetValue(call, out var results))
                this.resultsAdjacentToCall[call] = results = [];
            results.Add(token);
        }
        this.IndexOwnedResult(token, result.CallId);
    }

    private void IndexOwnedResult(ContentOccurrence token, string? callId)
    {
        if (callId is null) return;
        if (!this.resultOccurrencesByCall.TryGetValue(callId, out var results))
            this.resultOccurrencesByCall[callId] = results = [];
        results.Add(token);
    }

    private void UnindexOwnedResult(ContentOccurrence token, string? callId)
    {
        if (callId is null) return;
        var results = this.resultOccurrencesByCall[callId];
        results.Remove(token);
        if (results.Count == 0) this.resultOccurrencesByCall.Remove(callId);
        var remaining = this.contentResultCounts[callId] - 1;
        if (remaining == 0)
        {
            this.contentResultCounts.Remove(callId);
            this.contentResultIds.Remove(callId);
        }
        else this.contentResultCounts[callId] = remaining;
    }

    private bool ClaimsOwnedResults(string callId)
        => ChatToolResultEligibility.IsClaimed(callId, this.resultTargets.ContainsKey(callId),
            this.inlineResultsByCall.TryGetValue(callId, out var eligible) && eligible.Count != 0,
            this.supplementalResults?.ContainsKey(callId) == true);

    private void ReconcileOwnedResultClaims(string callId, bool previouslyClaimed)
    {
        var claimed = this.ClaimsOwnedResults(callId);
        if (claimed == previouslyClaimed || !this.resultOccurrencesByCall.TryGetValue(callId, out var results)) return;
        foreach (var token in results)
        {
            this.ResultClaimVisits++;
            var owned = this.ownedResultOccurrences[token];
            if (claimed) this.RemoveOwnedStandaloneResult(owned);
            else this.PublishOwnedStandaloneResult(owned, this.ownedAppendDestination);
        }
        this.ResetEmptyOwnedResultTail();
    }

    private void ResetEmptyOwnedResultTail()
    {
        if (!this.hasGroupedNarrationTail || this.bindings.Count != this.groupedPrefixBindingCount) return;
        this.hasGroupedNarrationTail = false;
        this.ownedAppendDestination = null;
    }

    internal bool TryApplyOwnedResultCorrections(AgentChatHistoryItem newSource, RunningMessageDelta change,
        string? flatDestination, out List<string> changedCallIds)
    {
        changedCallIds = [];
        if (!this.ownsFrozenContents || this.sourceCallCount == 0 ||
            this.ownedContentOccurrences is not { } tokens ||
            this.source.Role != newSource.Role || this.source.AssistantRunId != newSource.AssistantRunId ||
            this.source.Timestamp != newSource.Timestamp || !change.IsContentDelta || change.Contents.Count == 0)
            return false;
        foreach (var content in change.Contents)
            if (!this.ownedResultOccurrences.ContainsKey(content.Content) ||
                content.Kind != RunningContentChangeKind.Remove &&
                    content is not { Kind: RunningContentChangeKind.Replace, OwnedValue: FunctionResultContent })
                return false;

        var previousClaims = new Dictionary<string, bool>(StringComparer.Ordinal);
        var previousWinners = new Dictionary<string, FunctionResultContent?>(StringComparer.Ordinal);
        var dirty = new HashSet<OwnedResultOccurrence>();
        foreach (var content in change.Contents)
        {
            Remember(this.ownedResultOccurrences[content.Content].Value.CallId);
            if (content.OwnedValue is FunctionResultContent result) Remember(result.CallId);
        }
        foreach (var content in change.Contents)
        {
            if (tokens[content.Index] != content.Content)
                throw new InvalidOperationException("A result correction targets a different content occurrence.");
            var owned = this.ownedResultOccurrences[content.Content];
            dirty.Add(owned);
            this.InlineResultIndexVisits++;
            if (this.ownedInlineResults.Remove(content.Content, out var eligible))
                this.inlineResultsByCall[eligible.Value.CallId!].Remove(eligible.Position);
            this.UnindexOwnedResult(content.Content, owned.Value.CallId);
            if (content.Kind == RunningContentChangeKind.Remove)
            {
                this.RemoveOwnedStandaloneResult(owned);
                this.ownedResultOccurrences.Remove(content.Content);
                if (owned.AdjacentCall is { } adjacent)
                    this.resultsAdjacentToCall[adjacent].Remove(content.Content);
                this.ownedPlainContentIds.Remove(content.Content);
                if (owned.ElementId is { } retiredId) this.toolPayloadRevisions.Remove(retiredId);
                tokens.RemoveAt(content.Index);
                this.visibleNonCallCount--;
                if (this.tailOwnedToolSegment is { } tail && tail.LastSourceIndex >= content.Index)
                    tail.LastSourceIndex--;
                continue;
            }
            owned.Value = (FunctionResultContent)content.OwnedValue!;
            this.IndexOwnedResult(content.Content, owned.Value.CallId);
            if (owned.Value.CallId is { } callId)
            {
                this.contentResultIds.Add(callId);
                this.contentResultCounts[callId] = this.contentResultCounts.GetValueOrDefault(callId) + 1;
                if (ChatToolResultEligibility.IsInline(owned.Value, owned.AdjacentCallId))
                {
                    this.InsertOwnedInlineResult(content.Content, owned.Value);
                }
            }
        }
        foreach (var (callId, winner) in previousWinners)
        {
            this.PublishOwnedInlineWinner(callId, winner);
            if (previousClaims[callId] != this.ClaimsOwnedResults(callId) &&
                this.resultOccurrencesByCall.TryGetValue(callId, out var affected))
                foreach (var token in affected) dirty.Add(this.ownedResultOccurrences[token]);
        }
        foreach (var owned in dirty)
        {
            this.ResultClaimVisits++;
            if (!this.ownedResultOccurrences.ContainsKey(owned.Token)) continue;
            if (owned.Value.CallId is { } callId && this.ClaimsOwnedResults(callId))
                this.RemoveOwnedStandaloneResult(owned);
            else this.PublishOwnedStandaloneResult(owned, flatDestination);
        }
        if (tokens.Count != 0 && this.ownedResultOccurrences.TryGetValue(tokens[^1], out var last))
        {
            if (last.IsStandalone) this.tailOwnedToolSegment = null;
            else if (last.Value.CallId is { } callId && callId == last.AdjacentCallId &&
                this.resultTargets.TryGetValue(callId, out var targets) &&
                targets[^1].CallTarget?.Segment is { } segment)
            {
                this.tailOwnedToolSegment = segment;
                segment.LastSourceIndex = tokens.Count - 1;
            }
        }
        this.ResetEmptyOwnedResultTail();
        this.source = newSource;
        changedCallIds.AddRange(previousClaims.Keys);
        return true;

        void Remember(string? callId)
        {
            if (callId is null || previousClaims.ContainsKey(callId)) return;
            previousClaims.Add(callId, this.ClaimsOwnedResults(callId));
            previousWinners.Add(callId, this.inlineResultsByCall.TryGetValue(callId, out var list) ? list.First?.Value.Value : null);
        }
    }

    private void RemoveOwnedStandaloneResult(OwnedResultOccurrence owned)
    {
        if (!owned.IsStandalone) return;
        var index = this.FindOwnedResultPosition(owned.Token.Value);
        if (index < 0 || !ReferenceEquals(this.bindings[index].OwnedResult, owned))
            throw new InvalidOperationException("A standalone result lost its retained content binding.");
        this.ResultPositionVisits++;
        this.bindings.RemoveAt(index);
        if (this.IsInserted) this.sink.RemoveContent(owned.ElementId!);
        owned.IsStandalone = false;
    }

    private void PublishOwnedStandaloneResult(OwnedResultOccurrence owned, string? flatDestination)
    {
        if (owned.IsStandalone)
        {
            var path = owned.ElementId!;
            var wasNative = owned.UsesNativeDetails;
            var customHtml = this.toolFactory is null ? null : owned.BuildHtml();
            if (!wasNative || customHtml is not null && !owned.UsesNativeDetails)
            {
                this.sink.UpdateContent(path, ChatOutputUpdateLocation.Replace, customHtml ?? owned.BuildHtml());
                return;
            }
            var revision = this.toolPayloadRevisions.TryGetValue(path, out var previous) ? checked(previous + 1) : 1;
            this.toolPayloadRevisions[path] = revision;
            this.sink.PatchToolContent(ChatOutputHtmlRenderer.PrepareStandaloneResultPatch(path, revision, owned.Value));
            return;
        }
        if (this.isInsideMessageLevelToolGroup && !this.hasGroupedNarrationTail)
        {
            this.groupedPrefixBindingCount = this.bindings.Count;
            this.hasGroupedNarrationTail = true;
            this.ownedAppendDestination = flatDestination ??
                throw new InvalidOperationException("A retained flat result requires its group destination.");
        }
        owned.ElementId ??= $"{this.ElementId}-content-token-{owned.Token.Value}";
        this.ownedPlainContentIds[owned.Token] = owned.ElementId;
        var binding = new ContentBinding("owned-result:" + owned.Token.Value, owned.ElementId, "",
            OwnedResult: owned, OwnedOrder: owned.Token.Value);
        var index = this.FindOwnedResultPosition(owned.Token.Value);
        if (index >= 0) throw new InvalidOperationException("A result occurrence already owns a content binding.");
        index = ~index;
        this.ResultPositionVisits++;
        if (this.IsInserted)
        {
            var html = binding.Html;
            if (index < this.bindings.Count)
                this.sink.UpdateContent(this.bindings[index].ElementId, ChatOutputUpdateLocation.Before, html);
            else this.sink.UpdateContent(this.ownedAppendDestination ??
                ChatOutputHtmlRenderer.ContentsContainerId(this.ElementId), ChatOutputUpdateLocation.Append, html);
        }
        this.bindings.Insert(index, binding);
        owned.IsStandalone = true;
    }

    private int FindOwnedResultPosition(long order)
    {
        if (this.bindings.Count == 0) return ~0;
        this.ResultPositionVisits++;
        var last = this.bindings.Count - 1;
        var tailOrder = this.bindings[last].OwnedOrder;
        if (tailOrder == order) return last;
        if (tailOrder < order) return ~this.bindings.Count;
        var start = 0;
        var end = last - 1;
        while (start <= end)
        {
            this.ResultPositionVisits++;
            var middle = start + (end - start) / 2;
            var comparison = this.bindings[middle].OwnedOrder.CompareTo(order);
            if (comparison == 0) return middle;
            if (comparison < 0) start = middle + 1;
            else end = middle - 1;
        }
        return ~start;
    }
}
