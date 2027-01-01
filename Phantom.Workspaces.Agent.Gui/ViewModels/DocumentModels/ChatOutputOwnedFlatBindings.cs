using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class ChatMessageHtmlModel
{
    private sealed record OwnedFlatBinding(ChatMessageHtmlModel Owner, OwnedCallTarget Target)
    {
        internal string BuildHtml() => this.Owner.BuildOwnedPair(this.Target);
    }

    private int groupedPrefixBindingCount;
    private bool hasGroupedNarrationTail;
    private string? ownedAppendDestination;
    private string? ownedGroupBodyDestination;
    private readonly Dictionary<ContentOccurrence, ContentBinding> ownedFlatBindings = [];
    internal bool HasGroupedNarrationTail => this.hasGroupedNarrationTail;

    internal void SetRetainedGroupTargets(string body, string contents)
    {
        this.ownedGroupBodyDestination = body;
        if (this.hasGroupedNarrationTail) this.ownedAppendDestination = contents;
    }

    internal IEnumerable<FunctionCallContent> GroupedCalls => this.hasGroupedNarrationTail
        ? this.bindings.Take(this.groupedPrefixBindingCount).Where(binding => binding.FlatTool is not null)
            .Select(binding => binding.FlatTool!.Target.Call)
        : this.source.Contents.OfType<FunctionCallContent>();

    private string BuildOwnedPair(OwnedCallTarget target)
    {
        FunctionResultContent? result = target.InlineResult;
        if (result is null && target.Call.CallId is { } callId)
            this.supplementalResults?.TryGetValue(callId, out result);
        this.ToolBindingRenderCount++;
        return ChatOutputHtmlRenderer.RenderOwnedToolCallPair(target.PairId, target.Id, target.Call, result);
    }

    private ContentBinding GetOwnedFlatBinding(string key, string proposedId, FunctionCallContent call,
        int sourceIndex, int ordinal, HashSet<string>? inlineIds,
        IReadOnlyDictionary<string, FunctionResultContent>? results)
    {
        var token = this.ownedContentOccurrences![sourceIndex];
        FunctionResultContent? result = null;
        if (call.CallId is { } resultId) results?.TryGetValue(resultId, out result);
        var retained = this.ownedFlatBindings.GetValueOrDefault(token);
        var priorResult = retained?.FlatTool?.Target.InlineResult;
        if (priorResult is null && retained?.FlatTool?.Target.Call.CallId is { } priorResultId)
            this.supplementalResults?.TryGetValue(priorResultId, out priorResult);
        if (retained?.FlatTool?.Target.IsLiveFlatBinding == true &&
            ReferenceEquals(this.ownedCalls.GetValueOrDefault(token), retained.FlatTool.Target) &&
            retained.ToolSnapshot?.Matches("flat", [call], results) == true &&
            retained.ToolSnapshot.Payloads[0].Matches(retained.FlatTool!.Target.Call, priorResult))
        {
            var retainedTarget = retained.FlatTool!.Target;
            retainedTarget.CallOrdinal = ordinal;
            retainedTarget.Call = call;
            retainedTarget.InlineResult = call.CallId is { } inlineId && inlineIds?.Contains(inlineId) == true
                ? result : null;
            this.RegisterResultTarget(call, retainedTarget.Id, inlineIds, results, sourceIndex, retainedTarget);
            return retained;
        }
        var id = this.ownedCalls.TryGetValue(token, out var previous) &&
            (previous.IsLiveFlatBinding || this.IsInserted)
            ? previous.Id : previous?.Id == proposedId ? proposedId : this.AllocateOwnedCallId(token, proposedId);
        var target = new OwnedCallTarget(id, call) { CallOrdinal = ordinal, IsLiveFlatBinding = true };
        if (call.CallId is { } callId && inlineIds?.Contains(callId) == true)
            results?.TryGetValue(callId, out target.InlineResult);
        this.RegisterResultTarget(call, id, inlineIds, results, sourceIndex, target);
        var binding = new ContentBinding(key, id, "", FlatTool: new(this, target), OwnedOrder: token.Value,
            ToolSnapshot: ToolPayloadSnapshot.Capture(call, result) is { } snapshot
                ? new("flat", [snapshot]) : null);
        this.ownedFlatBindings[token] = binding;
        return binding;
    }

    internal bool TryAppendOwnedFlatResults(AgentChatHistoryItem newSource, RunningMessageDelta change, out string callId)
    {
        callId = "";
        if (!this.ownsFrozenContents || !this.isInsideMessageLevelToolGroup || this.hasGroupedNarrationTail ||
            this.ownedContentOccurrences is not { } tokens || this.bindings.Count == 0 ||
            this.bindings[^1].FlatTool is not { } last || last.Target.Call.CallId is not { } adjacentCallId ||
            this.source.Role != newSource.Role || this.source.AssistantRunId != newSource.AssistantRunId ||
            this.source.Timestamp != newSource.Timestamp || !change.IsContentDelta || change.Contents.Count == 0)
            return false;
        for (var index = 0; index < change.Contents.Count; index++)
            if (change.Contents[index] is not
                { Kind: RunningContentChangeKind.Append, OwnedValue: FunctionResultContent result } content ||
                !ChatToolResultEligibility.IsInline(result, adjacentCallId) || content.Index != tokens.Count + index)
                return false;
        foreach (var content in change.Contents)
        {
            tokens.Add(content.Content);
            this.AppendOwnedInlineResult(content.Index, (FunctionResultContent)content.OwnedValue!, last.Target.Occurrence);
            this.ContentIndexVisits++;
        }
        callId = adjacentCallId;
        this.source = newSource;
        return true;
    }

    internal bool TryAppendOwnedGroupTail(AgentChatHistoryItem newSource, RunningMessageDelta change,
        string destination, string groupBody)
    {
        if (!this.isInsideMessageLevelToolGroup ||
            !this.hasGroupedNarrationTail && change.Contents.FirstOrDefault()?.OwnedValue is not TextContent ||
            !this.CanAppendOwnedSegmentContents(newSource, change))
            return false;
        if (!this.hasGroupedNarrationTail)
        {
            this.groupedPrefixBindingCount = this.bindings.Count;
            this.hasGroupedNarrationTail = true;
            this.ownedAppendDestination = destination;
            this.ownedGroupBodyDestination = groupBody;
        }
        return this.TryAppendOwnedSegmentCalls(newSource, change);
    }
}
