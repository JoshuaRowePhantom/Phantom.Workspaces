using System;
using System.Collections.Generic;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal readonly record struct ToolResultClaims(
    Dictionary<string, FunctionResultContent>? Results,
    HashSet<string>? InlineIds,
    HashSet<string>? ClaimedIds)
{
    internal bool Claims(FunctionResultContent result)
        => result.CallId is { } callId && this.ClaimedIds?.Contains(callId) == true;
}

internal static class ChatToolResultEligibility
{
    internal static bool IsInline(FunctionResultContent result, string? precedingCallId)
        => result.CallId is not null && result.CallId == precedingCallId;

    internal static bool IsClaimed(string? callId, bool hasCall, bool hasInline, bool hasSupplemental)
        => callId is not null && hasCall && (hasInline || hasSupplemental);

    internal static bool Advance(AIContent content, int index, ref string? precedingCallId, ref int precedingCallIndex)
    {
        if (content is FunctionCallContent call)
        {
            precedingCallId = call.CallId;
            precedingCallIndex = index;
        }
        else if (content is FunctionResultContent result)
            return IsInline(result, precedingCallId);
        else if (content is not TextContent text || !string.IsNullOrWhiteSpace(text.Text))
        {
            precedingCallId = null;
            precedingCallIndex = -1;
        }
        return false;
    }

    internal static ToolResultClaims Complete(IReadOnlySet<string> calls,
        Dictionary<string, FunctionResultContent>? inline,
        IReadOnlyDictionary<string, FunctionResultContent>? supplemental,
        string? changedCallId = null, FunctionResultContent? changedResult = null)
    {
        var inlineIds = inline is null ? null : new HashSet<string>(inline.Keys, StringComparer.Ordinal);
        var results = inline;
        if (supplemental is not null)
            foreach (var (callId, result) in supplemental)
            {
                if (callId == changedCallId) continue;
                (results ??= new(StringComparer.Ordinal)).TryAdd(callId, result);
            }
        if (changedCallId is not null && changedResult is not null)
            (results ??= new(StringComparer.Ordinal)).TryAdd(changedCallId, changedResult);
        HashSet<string>? claimed = null;
        if (results is not null)
            foreach (var callId in calls)
                if (IsClaimed(callId, true, inlineIds?.Contains(callId) == true, results.ContainsKey(callId)))
                    (claimed ??= new(StringComparer.Ordinal)).Add(callId);
        return new(results, inlineIds, claimed);
    }

    internal static ToolResultClaims Capture(AgentChatHistoryItem item,
        IReadOnlyDictionary<string, FunctionResultContent>? supplemental,
        string? changedCallId = null, FunctionResultContent? changedResult = null)
    {
        var calls = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, FunctionResultContent>? inline = null;
        string? precedingCallId = null;
        var precedingCallIndex = -1;
        for (var index = 0; index < item.Contents.Count; index++)
        {
            var content = item.Contents[index];
            var eligible = Advance(content, index, ref precedingCallId, ref precedingCallIndex);
            if (content is FunctionCallContent { CallId: { } callId }) calls.Add(callId);
            if (eligible && content is FunctionResultContent { CallId: { } resultId } result)
                (inline ??= new(StringComparer.Ordinal)).TryAdd(resultId, result);
        }
        return Complete(calls, inline, supplemental, changedCallId, changedResult);
    }
}
