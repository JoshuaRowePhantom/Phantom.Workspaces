using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class ChatMessageHtmlModel
{
    internal bool HasOwnedContentOccurrences => this.ownsFrozenContents && this.ownedContentOccurrences is not null;
    internal bool HasOwnedCalls => this.sourceCallCount != 0;
    private readonly HashSet<string> allocatedOwnedCallIds = new(StringComparer.Ordinal);
    private long nextOwnedCallAddress;

    private string AllocateOwnedCallId(ContentOccurrence token, string proposed)
    {
        if (this.allocatedOwnedCallIds.Add(proposed)) return proposed;
        var id = $"{this.ElementId}-tool-token-{token.Value}";
        if (this.allocatedOwnedCallIds.Add(id)) return id;
        id += "-owner-" + ++this.nextOwnedCallAddress;
        if (!this.allocatedOwnedCallIds.Add(id))
            throw new InvalidOperationException("An owned tool address was allocated twice.");
        return id;
    }

    private static string OwnedHtml(ContentBinding binding, string? html = null)
    {
        html ??= binding.Html;
        var id = html.IndexOf("id=\"" + binding.ElementId + "\"", StringComparison.Ordinal);
        if (id < 0) throw new InvalidOperationException("An owned content binding has no root address.");
        var start = html.LastIndexOf('<', id);
        var end = html.IndexOf('>', id);
        return html.AsSpan(start, end - start).Contains("data-chat-owned-region", StringComparison.Ordinal)
            ? html : html.Insert(id, "data-chat-owned-region ");
    }

    private void EmitRetainedContentDiff(List<ContentBinding> next, string role)
    {
        if (!string.Equals(this.renderedRoleLabel, role, StringComparison.Ordinal))
            this.sink.UpdateContent(ChatOutputHtmlRenderer.HeaderId(this.ElementId), ChatOutputUpdateLocation.Replace,
                ChatOutputHtmlRenderer.RenderHeader(this.ElementId, role, this.source.Timestamp, this.SuppressRoleHeader));

        static IEnumerable<OwnedCallTarget> Calls(ContentBinding binding) =>
            binding.FlatTool is { } flat ? [flat.Target] : binding.ToolSegment?.Members ?? [];
        var oldPairs = this.bindings.SelectMany(Calls).ToDictionary(target => target.Id, StringComparer.Ordinal);
        var nextPairs = next.SelectMany(Calls).ToDictionary(target => target.Id, StringComparer.Ordinal);
        var oldSegments = this.bindings.Where(binding => binding.ToolSegment is not null)
            .ToDictionary(binding => binding.ElementId, binding => binding.ToolSegment!, StringComparer.Ordinal);
        var nextSegments = next.Where(binding => binding.ToolSegment is not null)
            .ToDictionary(binding => binding.ElementId, binding => binding.ToolSegment!, StringComparer.Ordinal);
        var oldPlain = this.bindings.Where(binding => binding.ToolSegment is null && binding.FlatTool is null)
            .ToDictionary(binding => binding.ElementId, StringComparer.Ordinal);
        var nextPlain = next.Where(binding => binding.ToolSegment is null && binding.FlatTool is null)
            .ToDictionary(binding => binding.ElementId, StringComparer.Ordinal);
        var retainedTail = this.isInsideMessageLevelToolGroup && this.hasGroupedNarrationTail;
        var contents = retainedTail ? this.displayHistoryTargets?.Post ?? this.ownedAppendDestination ??
            throw new InvalidOperationException("A retained grouped tail lost its post-content destination.") :
            ChatOutputHtmlRenderer.ContentsContainerId(this.ElementId);
        var flatContents = retainedTail ? this.displayHistoryTargets?.Contents ?? this.ownedGroupBodyDestination ??
            throw new InvalidOperationException("A retained flat prefix lost its group-body destination.") : contents;
        var nextRoots = next.Where(binding => !retainedTail || binding.FlatTool is null)
            .Select(binding => binding.FlatTool?.Target.PairId ?? binding.ElementId).ToArray();
        var nextRootIds = nextRoots.ToHashSet(StringComparer.Ordinal);
        var rootOrderUnchanged = this.bindings.Where(binding => !retainedTail || binding.FlatTool is null)
            .Select(binding => binding.FlatTool?.Target.PairId ?? binding.ElementId)
            .Where(nextRootIds.Contains).SequenceEqual(nextRoots, StringComparer.Ordinal);
        var nextFlatRoots = retainedTail ? next.Where(binding => binding.FlatTool is not null)
            .Select(binding => binding.FlatTool!.Target.PairId).ToArray() : [];
        var nextFlatIds = nextFlatRoots.ToHashSet(StringComparer.Ordinal);
        var flatOrderUnchanged = this.bindings.Where(binding => binding.FlatTool is not null)
            .Select(binding => binding.FlatTool!.Target.PairId).Where(nextFlatIds.Contains)
            .SequenceEqual(nextFlatRoots, StringComparer.Ordinal);

        foreach (var (id, target) in oldPairs)
            if (!nextPairs.ContainsKey(id)) this.sink.RemoveContent(target.PairId);
        foreach (var (id, _) in oldPlain)
            if (!nextPlain.ContainsKey(id)) this.sink.RemoveContent(id);
        foreach (var (id, segment) in nextSegments)
        {
            if (!oldSegments.TryGetValue(id, out var previous))
                this.sink.UpdateContent(contents, ChatOutputUpdateLocation.Append, segment.BuildEmptyHtml());
            else if (segment.RunId is null && previous.Members.Count == 1 && segment.Members.Count > 1)
            {
                segment.ExpandedOnPromotion = true;
                this.sink.UpdateContent(segment.HostId, ChatOutputUpdateLocation.Append, segment.EmptyAggregate());
            }
            else if ((segment.RunId is not null || segment.Members.Count > 1) &&
                previous.SummaryHtml() != segment.SummaryHtml())
                this.sink.UpdateContent(ChatOutputHtmlRenderer.ToolGroupSummaryId(segment.AggregateId),
                    ChatOutputUpdateLocation.Replace, segment.SummaryHtml());
        }
        foreach (var binding in next)
        {
            if (binding.ToolSegment is { } segment)
            {
                var body = segment.RunId is null && segment.Members.Count == 1 ? segment.HostId : segment.BodyId;
                var samePlacement = oldSegments.TryGetValue(binding.ElementId, out var previous) &&
                    (previous.RunId is null && previous.Members.Count == 1 ? previous.HostId : previous.BodyId) == body &&
                    previous.Members.Select(target => target.PairId)
                        .SequenceEqual(segment.Members.Select(target => target.PairId), StringComparer.Ordinal);
                foreach (var target in segment.Members) PublishPair(target, body, move: !samePlacement);
            }
            else if (binding.FlatTool is { } flat) PublishPair(flat.Target, flatContents, move: false);
            else if (!oldPlain.TryGetValue(binding.ElementId, out var previous))
                this.sink.UpdateContent(contents, ChatOutputUpdateLocation.Append, OwnedHtml(binding));
            else if (binding.OwnedResult is { } result && previous.OwnedResult is { } oldResult)
            {
                if (ReferenceEquals(oldResult.Value, result.Value)) continue;
                var html = binding.Html;
                if (oldResult.UsesNativeDetails && result.UsesNativeDetails)
                    this.sink.PatchToolContent(ChatOutputHtmlRenderer.PrepareStandaloneResultPatch(binding.ElementId,
                        NextRevision(binding.ElementId), result.Value));
                else this.sink.UpdateContent(binding.ElementId, ChatOutputUpdateLocation.Replace, OwnedHtml(binding, html));
            }
            else if (previous.InitialHtml != binding.InitialHtml)
                this.sink.UpdateContent(binding.ElementId, ChatOutputUpdateLocation.Replace, OwnedHtml(binding));
        }

        foreach (var (id, segment) in oldSegments)
        {
            if (!nextSegments.TryGetValue(id, out var replacement))
            {
                segment.Retire();
                this.sink.RemoveContent(id);
            }
            else if (!ReferenceEquals(segment, replacement)) segment.Retire();
            if (replacement is not null && segment.RunId is null &&
                segment.Members.Count > 1 && replacement.Members.Count == 1)
                this.sink.RemoveContent(segment.AggregateId);
        }
        string? before = null;
        for (var index = next.Count - 1; index >= 0; index--)
        {
            var binding = next[index];
            if (retainedTail && binding.FlatTool is not null) continue;
            var id = binding.FlatTool?.Target.PairId ?? binding.ElementId;
            if (!rootOrderUnchanged) this.sink.MoveContent(new(id, id, contents, contents, before, before));
            before = id;
        }
        if (retainedTail && !flatOrderUnchanged)
        {
            before = null;
            for (var index = nextFlatRoots.Length - 1; index >= 0; index--)
            {
                var id = nextFlatRoots[index];
                this.sink.MoveContent(new(id, id, flatContents, flatContents, before, before));
                before = id;
            }
        }
        return;

        long NextRevision(string path)
        {
            var revision = this.toolPayloadRevisions.TryGetValue(path, out var previous) ? checked(previous + 1) : 1;
            this.toolPayloadRevisions[path] = revision;
            return revision;
        }

        void PublishPair(OwnedCallTarget target, string destination, bool move)
        {
            if (!oldPairs.TryGetValue(target.Id, out var previous))
                this.sink.UpdateContent(destination, ChatOutputUpdateLocation.Append, this.BuildOwnedPair(target));
            else
            {
                if (!ReferenceEquals(previous.Call, target.Call) &&
                    ToolPayloadSnapshot.Capture(previous.Call, null)?.Matches(target.Call, null) != true)
                    this.sink.PatchToolContent(ChatOutputLazyToolBody.RetainDisclosedCapture(
                        ChatOutputHtmlRenderer.PrepareToolCallPatch(target.Id, NextRevision(target.Id + "-call"),
                            target.Call, previous.Call.Name != target.Call.Name), previous.Call, target.Call));
                FunctionResultContent? oldResult = previous.InlineResult;
                FunctionResultContent? result = target.InlineResult;
                if (oldResult is null && previous.Call.CallId is { } previousId)
                    this.supplementalResults?.TryGetValue(previousId, out oldResult);
                if (result is null && target.Call.CallId is { } callId)
                    this.supplementalResults?.TryGetValue(callId, out result);
                if (!ReferenceEquals(oldResult, result))
                {
                    if (result is null) this.sink.RemoveContent(target.Id + "-result");
                    else if (oldResult is null)
                        this.sink.UpdateContent(target.Id + "-call", ChatOutputUpdateLocation.After,
                            ChatOutputHtmlRenderer.RenderToolResult(target.Id, result));
                    else this.sink.PatchToolContent(ChatOutputLazyToolBody.RetainDisclosedCapture(
                        ChatOutputHtmlRenderer.PrepareToolResultPatch(target.Id, NextRevision(target.Id + "-result"),
                            result), oldResult, result));
                }
            }
            if (move) this.sink.MoveContent(new(target.PairId, target.PairId, destination, destination));
        }
    }
}

internal sealed partial class ChatMessageHtmlTransformer
{
    private bool TryApplyOwnedStructuralChange(int index, RenderSlot slot, AgentChatHistoryItem incoming,
        RunningMessageDelta change)
    {
        if (!change.IsContentDelta || !slot.Model.HasOwnedContentOccurrences ||
            slot.Group is not null && !slot.Model.CanRetainGroupMembership)
            return false;
        if (IsToolResultOnlyItem(slot.Model.Source) && IsToolResultOnlyItem(incoming) &&
            slot.Model.Source.Role == incoming.Role && slot.Model.Source.AssistantRunId == incoming.AssistantRunId &&
            HaveSameToolComposition(slot.Model.Source, incoming))
            return false;
        if (slot.Group is null && !slot.Model.HasOwnedCalls &&
            slot.Model.Source.Role == incoming.Role && slot.Model.Source.AssistantRunId == incoming.AssistantRunId &&
            change.Contents.Count != 0 && change.Contents.All(content =>
                content is { Kind: RunningContentChangeKind.Replace, OwnedValue: TextContent replacement } &&
                slot.Model.Source.Contents[content.Index] is TextContent previous &&
                string.IsNullOrWhiteSpace(previous.Text) == string.IsNullOrWhiteSpace(replacement.Text)))
            return false;
        return this.TryApplyOwnedStructuralReplacement(index, slot, incoming,
            slot.Model.PrepareOwnedContentReplacement(change));
    }

    private bool TryApplyOwnedStructuralReplacement(int index, RenderSlot slot,
        AgentChatHistoryItem incoming, List<ContentOccurrence> occurrences)
    {
        this.EnsureOwnershipLedger();
        var ids = slot.Model.ContentCallIds.ToHashSet(StringComparer.Ordinal);
        var wasVisible = slot.HasDomElement;
        var prefixChanged = false;
        var retainsTail = slot.Model.HasGroupedNarrationTail &&
            this.Categorize(slot.Model.Source) == StructuralCategory.Normal &&
            this.Categorize(incoming) == StructuralCategory.Normal &&
            slot.Model.Source.Role == incoming.Role &&
            slot.Model.Source.AssistantRunId == incoming.AssistantRunId &&
            slot.Model.CanRetainGroupedTail(incoming, occurrences, out prefixChanged);
        if (slot.Group is not null && !retainsTail) this.DemoteRetainedSlot(slot);
        slot.Model.UpdateForReplacement(incoming, wasVisible, retainedDiff: true,
            preparedOccurrences: occurrences);
        if (retainsTail && prefixChanged && slot.Group is { } retainedGroup)
            retainedGroup.ReplaceRetainedMembers(retainedGroup.Members.ToArray());
        slot.HasDomElement = !slot.Model.ProducesNoVisibleContent;
        if (!slot.HasDomElement && slot.Model.IsInserted)
        {
            this.sink.RemoveContent(slot.Model.ElementId);
            slot.Model.IsInserted = false;
        }
        ids.UnionWith(slot.Model.ContentCallIds);
        this.ReindexOwnedCallSlot(slot, ids.ToArray());
        if (!this.TryReconcileRetainedStructure(index, index))
            throw new InvalidOperationException("An owned structural content repair lost exclusive retained ownership.");
        return true;
    }

    private void DemoteRetainedSlot(RenderSlot slot)
    {
        var group = slot.Group ?? throw new InvalidOperationException("A retained demotion requires its group owner.");
        slot.Model.DemoteRetainedGroup(group.GroupId);
        group.RemoveMembers([slot.Model]);
        slot.Group = null;
        slot.IsTopLevelFirstGroupMember = false;
        if (group.MemberCount == 0)
        {
            group.Retire();
            this.sink.RemoveContent(group.GroupId);
        }
    }

    private bool SetOwnedSupplementalWinner(RenderSlot owner, string callId, FunctionResultContent? winner)
    {
        if (owner.Group is not null && owner.Model.NeedsGroupedSupplementalPartitionPreview(callId, winner) &&
            !owner.Model.CanRetainGroupedSupplementalChange(callId, winner))
            this.DemoteRetainedSlot(owner);
        return owner.Model.SetOwnedSupplementalWinner(callId, winner);
    }
}
