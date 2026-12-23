using System;
using System.Collections.Generic;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class ChatMessageHtmlModel
{
    private sealed class OwnedInlineResult(FunctionResultContent value)
    {
        internal FunctionResultContent Value = value;
        internal ContentOccurrence Token;
        internal LinkedListNode<OwnedInlineResult> Position = null!;
    }

    private readonly Dictionary<ContentOccurrence, OwnedInlineResult> ownedInlineResults = [];
    private readonly Dictionary<string, LinkedList<OwnedInlineResult>> inlineResultsByCall = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> contentResultCounts = new(StringComparer.Ordinal);
    internal long InlineResultIndexVisits { get; private set; }

    private IReadOnlyDictionary<string, FunctionResultContent>? GetOwnedAppendResults(FunctionCallContent call,
        out HashSet<string>? inlineIds)
    {
        inlineIds = null;
        if (call.CallId is not { } callId ||
            !this.inlineResultsByCall.TryGetValue(callId, out var eligible) || eligible.First is not { } first)
            return this.supplementalResults;
        inlineIds = [callId];
        return new Dictionary<string, FunctionResultContent>(StringComparer.Ordinal) { [callId] = first.Value.Value };
    }

    private void RegisterOwnedInlineResult(int sourceIndex, FunctionResultContent result)
    {
        if (this.ownedContentOccurrences is not { } tokens || result.CallId is not { } callId) return;
        if (!this.inlineResultsByCall.TryGetValue(callId, out var results))
            this.inlineResultsByCall[callId] = results = [];
        var owned = new OwnedInlineResult(result) { Token = tokens[sourceIndex] };
        owned.Position = results.AddLast(owned);
        this.ownedInlineResults.Add(tokens[sourceIndex], owned);
    }

    internal bool TryApplyOwnedInlineResults(AgentChatHistoryItem newSource, RunningMessageDelta change,
        out List<string> changedCallIds)
    {
        changedCallIds = [];
        if (!this.ownsFrozenContents || this.ownedContentOccurrences is not { } tokens ||
            this.source.Role != newSource.Role || this.source.AssistantRunId != newSource.AssistantRunId ||
            this.source.Timestamp != newSource.Timestamp || !change.IsContentDelta || change.Contents.Count == 0)
            return false;
        foreach (var content in change.Contents)
            if (!this.ownedInlineResults.TryGetValue(content.Content, out var previous) ||
                content is not { Kind: RunningContentChangeKind.Replace, OwnedValue: FunctionResultContent result } ||
                result.CallId != previous.Value.CallId)
                return false;
        foreach (var content in change.Contents)
        {
            if (tokens[content.Index] != content.Content)
                throw new InvalidOperationException("An inline result delta targets a different content occurrence.");
            var owned = this.ownedInlineResults[content.Content];
            var callId = owned.Value.CallId!;
            changedCallIds.Add(callId);
            this.InlineResultIndexVisits++;
            var results = this.inlineResultsByCall[callId];
            var oldWinner = results.First!.Value.Value;
            owned.Value = (FunctionResultContent)content.OwnedValue!;
            this.ownedResultOccurrences[content.Content].Value = owned.Value;
            this.PublishOwnedInlineWinner(callId, oldWinner);
        }
        this.source = newSource;
        return true;
    }

    private void InsertOwnedInlineResult(ContentOccurrence token, FunctionResultContent result)
    {
        var callId = result.CallId!;
        if (!this.inlineResultsByCall.TryGetValue(callId, out var results))
            this.inlineResultsByCall[callId] = results = [];
        var item = new OwnedInlineResult(result) { Token = token };
        var next = results.First;
        while (next is not null)
        {
            this.ResultEligibilityVisits++;
            if (next.Value.Token.Value >= token.Value) break;
            next = next.Next;
        }
        item.Position = next is null ? results.AddLast(item) : results.AddBefore(next, item);
        this.ownedInlineResults.Add(token, item);
    }

    private bool AppendOwnedInlineResult(int sourceIndex, FunctionResultContent result, ContentOccurrence adjacentCall)
    {
        var callId = result.CallId!;
        var previouslyClaimed = this.ClaimsOwnedResults(callId);
        var previous = this.inlineResultsByCall.TryGetValue(callId, out var results) ? results.First?.Value.Value : null;
        this.contentResultCounts[callId] = this.contentResultCounts.GetValueOrDefault(callId) + 1;
        this.contentResultIds.Add(callId);
        this.visibleNonCallCount++;
        this.InlineResultIndexVisits++;
        this.RegisterOwnedResultOccurrence(sourceIndex, result, adjacentCall);
        this.RegisterOwnedInlineResult(sourceIndex, result);
        this.PublishOwnedInlineWinner(callId, previous);
        this.ReconcileOwnedResultClaims(callId, previouslyClaimed);
        return previouslyClaimed != this.ClaimsOwnedResults(callId);
    }

    private void PublishOwnedInlineWinner(string callId, FunctionResultContent? previous)
    {
        var winner = this.inlineResultsByCall.TryGetValue(callId, out var eligible) ? eligible.First?.Value.Value : null;
        if (ReferenceEquals(previous, winner)) return;
        FunctionResultContent? effective = winner;
        if (effective is null) this.supplementalResults?.TryGetValue(callId, out effective);
        if (!this.resultTargets.TryGetValue(callId, out var targets)) return;
        for (var index = 0; index < targets.Count; index++)
        {
            var target = targets[index];
            if (target.CallTarget is { } call) call.InlineResult = winner;
            this.PublishFrozenResult(target, effective);
            targets[index] = target with { HasInlineResult = winner is not null, HasResult = effective is not null };
            if (target.CallTarget?.HasLiveBinding != true) this.bindingsNeedResults = true;
        }
    }
}
