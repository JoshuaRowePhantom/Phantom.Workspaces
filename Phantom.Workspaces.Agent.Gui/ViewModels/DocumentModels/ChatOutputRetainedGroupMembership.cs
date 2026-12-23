using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class ChatMessageHtmlModel
{
    internal bool RetainsDemotedGroupRoot { get; private set; }
    private bool groupedPrefixHasResults;
    internal bool RequiresGroupedResultPartitionPreview => this.hasGroupedNarrationTail && this.groupedPrefixHasResults;
    internal bool NeedsGroupedResultPartitionPreview(RunningMessageDelta change)
    {
        if (!this.RequiresGroupedResultPartitionPreview || !change.IsContentDelta) return false;
        foreach (var content in change.Contents)
        {
            if (this.ownedCalls.TryGetValue(content.Content, out var call) &&
                (content.Kind == RunningContentChangeKind.Remove ||
                    content.OwnedValue is FunctionCallContent callReplacement && callReplacement.CallId != call.Call.CallId) &&
                (call.Call.CallId is { } oldId && this.resultOccurrencesByCall.ContainsKey(oldId) ||
                    content.OwnedValue is FunctionCallContent { CallId: { } newId } &&
                        this.resultOccurrencesByCall.ContainsKey(newId)))
                return true;
            if (this.ownedResultOccurrences.TryGetValue(content.Content, out var result) &&
                (content.Kind == RunningContentChangeKind.Remove ||
                    content.OwnedValue is not FunctionResultContent resultReplacement ||
                    resultReplacement.CallId != result.Value.CallId))
                return true;
        }
        return false;
    }

    internal bool NeedsGroupedSupplementalPartitionPreview(string callId, FunctionResultContent? result)
        => this.RequiresGroupedResultPartitionPreview && result is null &&
            this.supplementalResults?.ContainsKey(callId) == true &&
            (!this.inlineResultsByCall.TryGetValue(callId, out var inline) || inline.Count == 0);
    internal bool CanRetainGroupMembership => this.ownsFrozenContents && this.ownedContentOccurrences is not null &&
        this.bindings.Take(this.hasGroupedNarrationTail ? this.groupedPrefixBindingCount : this.bindings.Count)
            .All(binding => binding.FlatTool is not null || binding.ToolSegment is not null || binding.IsUsageInspect);

    internal bool CanRetainGroupedTail(AgentChatHistoryItem incoming,
        IReadOnlyList<ContentOccurrence> occurrences, out bool prefixChanged)
        => this.CanRetainGroupedTail(incoming, occurrences,
            ChatToolResultEligibility.Capture(incoming, this.supplementalResults), out prefixChanged);

    internal bool CanRetainGroupedSupplementalResults(IReadOnlyDictionary<string, FunctionResultContent>? results)
        => this.CanRetainGroupedTail(this.source, this.ownedContentOccurrences!,
            ChatToolResultEligibility.Capture(this.source, results), out _);

    internal bool CanRetainGroupedSupplementalChange(string callId, FunctionResultContent? result)
        => this.CanRetainGroupedTail(this.source, this.ownedContentOccurrences!,
            ChatToolResultEligibility.Capture(this.source, this.supplementalResults, callId, result), out _);

    private bool CanRetainGroupedTail(AgentChatHistoryItem incoming,
        IReadOnlyList<ContentOccurrence> occurrences, ToolResultClaims claims, out bool prefixChanged)
    {
        prefixChanged = false;
        if (!this.hasGroupedNarrationTail) return false;
        if (occurrences.Count != incoming.Contents.Count)
            throw new InvalidOperationException("A retained grouped tail requires the incoming occurrence partition.");
        var previous = this.bindings.Take(this.groupedPrefixBindingCount)
            .Where(binding => binding.FlatTool is not null)
            .Select(binding => binding.FlatTool!.Target.Occurrence).ToArray();
        var flat = previous.ToHashSet();
        var next = new List<ContentOccurrence>();
        var ended = false;
        var reasoning = this.isReasoningVisible();
        for (var index = 0; index < incoming.Contents.Count; index++)
        {
            var content = incoming.Contents[index];
            if (content is FunctionCallContent)
            {
                if (!flat.Contains(occurrences[index])) ended = true;
                else
                {
                    if (ended) return false;
                    next.Add(occurrences[index]);
                }
            }
            else if (content is not UsageContent &&
                !(content is FunctionResultContent result && claims.Claims(result)) &&
                ChatOutputHtmlRenderer.IsContentVisible(content, reasoning))
                ended = true;
        }
        // A surviving flat body must remain a prefix; a body with no calls must be
        // demoted while its old bindings and native destinations are still authoritative.
        prefixChanged = !previous.SequenceEqual(next);
        return next.Count != 0;
    }

    internal void FlattenRetainedTools(string? destination = null)
    {
        this.RetainsDemotedGroupRoot = false;
        var flat = new List<ContentBinding>();
        foreach (var binding in this.bindings)
        {
            if (binding.ToolSegment is not { } segment)
            {
                flat.Add(binding);
                continue;
            }
            // The inline wrapper is retired by regrouping; its queued ownership update is no longer valid.
            this.dirtyContiguousBindings.Remove(binding);
            foreach (var target in segment.Members)
            {
                target.CallOrdinal = flat.Count;
                target.IsLiveFlatBinding = true;
                target.Segment = null;
                flat.Add(new("owned-flat:" + target.Occurrence.Value, target.Id, "",
                    FlatTool: new(this, target), OwnedOrder: target.Occurrence.Value));
                if (destination is not null)
                    this.sink.MoveContent(new(target.PairId, target.PairId, destination, destination));
            }
            segment.Retire();
        }
        this.bindings.Clear();
        this.bindings.AddRange(flat);
        var encounteredResult = false;
        this.groupedPrefixHasResults = false;
        for (var index = 0; index < this.source.Contents.Count; index++)
        {
            if (this.source.Contents[index] is FunctionResultContent) encounteredResult = true;
            else if (this.source.Contents[index] is FunctionCallContent &&
                this.ownedContentOccurrences is { } tokens &&
                this.ownedCalls.TryGetValue(tokens[index], out var call) && call.IsLiveFlatBinding)
                this.groupedPrefixHasResults |= encounteredResult;
        }
        this.isInsideMessageLevelToolGroup = true;
        this.tailOwnedToolSegment = null;
    }

    internal void RemoveRetainedGroupedElements(bool retireInsertion = true)
    {
        foreach (var binding in this.bindings)
            this.sink.RemoveContent(binding.FlatTool?.Target.PairId ?? binding.ElementId);
        if (retireInsertion) this.IsInserted = false;
    }

    internal void MoveRetainedGroupElements(string groupId)
    {
        var body = ChatOutputHtmlRenderer.ToolGroupBodyId(groupId);
        var contents = ChatOutputHtmlRenderer.ContentsContainerId(groupId);
        this.SetRetainedGroupTargets(body, contents);
        foreach (var binding in this.bindings)
        {
            var id = binding.FlatTool?.Target.PairId ?? binding.ElementId;
            var destination = binding.FlatTool is not null ? body : contents;
            this.sink.MoveContent(new(id, id, destination, destination));
        }
    }

    internal void DemoteRetainedGroup(string oldGroupId)
    {
        var prefixCount = this.hasGroupedNarrationTail ? this.groupedPrefixBindingCount : this.bindings.Count;
        var prefix = this.bindings.Take(prefixCount).Where(binding => binding.FlatTool is not null)
            .Select(binding => binding.FlatTool!.Target).ToArray();
        if (prefix.Length == 0) throw new InvalidOperationException("A retained group has no tool pairs to demote.");
        var segment = new OwnedToolSegment(this, this.ElementId + "-retained-tools", this.source.AssistantRunId)
        {
            ExpandedOnPromotion = true,
            LastSourceIndex = this.ownedContentOccurrences!.Count - 1,
        };
        foreach (var target in prefix)
        {
            target.IsLiveFlatBinding = false;
            segment.Add(target);
        }
        var destination = ChatOutputHtmlRenderer.ContentsContainerId(this.ElementId);
        this.sink.UpdateContent(oldGroupId, ChatOutputUpdateLocation.Before, ChatOutputHtmlRenderer.RenderMessage(
            this.ElementId, this.source.Role.Value, [], this.source.Timestamp,
            suppressRoleHeader: this.SuppressRoleHeader, assistantRunId: this.source.AssistantRunId,
            retainedInspectTarget: prefix[0].Id + "-call",
            retainedUsageTarget: this.bindings.FirstOrDefault(binding => binding.IsUsageInspect)?.ElementId,
            retained: true));
        this.sink.UpdateContent(destination, ChatOutputUpdateLocation.Append, segment.BuildEmptyHtml());
        var body = segment.RunId is null && prefix.Length == 1 ? segment.HostId : segment.BodyId;
        foreach (var target in prefix)
            this.sink.MoveContent(new(target.PairId, target.PairId, body, body));
        var tail = this.bindings.Where((binding, index) => index >= prefixCount || binding.IsUsageInspect).ToArray();
        foreach (var binding in tail)
            this.sink.MoveContent(new(binding.ElementId, binding.ElementId, destination, destination));
        this.bindings.Clear();
        this.bindings.Add(new("owned-retained-tools", segment.HostId, "", ToolSegment: segment,
            OwnedOrder: prefix[0].Occurrence.Value));
        this.bindings.AddRange(tail);
        this.isInsideMessageLevelToolGroup = false;
        this.hasGroupedNarrationTail = false;
        this.groupedPrefixBindingCount = 0;
        this.ownedAppendDestination = null;
        this.ownedGroupBodyDestination = null;
        this.tailOwnedToolSegment = tail.Length == 0 ? segment : tail[^1].ToolSegment;
        this.RetainsDemotedGroupRoot = true;
    }
}

internal sealed partial class ToolCallGroupHtmlModel
{
    private bool retired;

    internal int MemberCount => this.members.Count;
    internal ChatMessageHtmlModel FirstMember => this.members[0];
    internal IReadOnlyList<ChatMessageHtmlModel> Members => this.members;
    internal bool ContainsMember(ChatMessageHtmlModel model) => this.namePositionsByMember.ContainsKey(model);
    internal void ReplaceRetainedMembers(IReadOnlyList<ChatMessageHtmlModel> models)
    {
        this.RemoveMembers(this.members.ToHashSet());
        foreach (var model in models) this.AddMember(model);
        this.EmitSummaryUpdate();
    }
    internal bool CanRetainRemovals(HashSet<ChatMessageHtmlModel> removed) =>
        removed.All(model => model.CanRetainGroupMembership) &&
        (this.members.Count - removed.Count != 1 ||
            this.members.First(model => !removed.Contains(model)).CanRetainGroupMembership);
    internal void Retire() => this.retired = true;

    internal void RemoveMembers(HashSet<ChatMessageHtmlModel> removed)
    {
        var changedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in removed)
        {
            var orders = this.namePositionsByMember[model];
            foreach (var order in orders) changedNames.Add(this.toolNames.Remove(order));
            this.callCount -= orders.Count;
            this.namePositionsByMember.Remove(model);
            if (this.pendingByMember.Remove(model, out var pending))
                foreach (var state in pending)
                    if (state.Pending) this.RemovePending(state.Name);
            this.pendingPositionsByMember.Remove(model);
        }
        if (this.members.RemoveAll(removed.Contains) != removed.Count)
            throw new InvalidOperationException("A tool group lost its members.");
        foreach (var name in changedNames) this.ReorderPendingName(name);
        if (this.members.Count != 0) this.EmitSummaryUpdate();
    }
}
