using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class ChatMessageHtmlModel
{
    // A segment is the existing content binding's live state, not a serialized copy of its tools.
    // Member addresses are allocated once and associated with their captured content occurrences.
    private sealed class OwnedToolSegment(ChatMessageHtmlModel owner, string id, string? runId)
    {
        internal readonly string Id = id;
        internal readonly string? RunId = runId;
        internal readonly List<OwnedCallTarget> Members = [];
        private readonly OrderedToolNames names = new();
        internal int LastSourceIndex;
        internal bool ExpandedOnPromotion;
        private string? lastSummary;
        private bool retired;
        internal ContentBinding? Binding;
        internal bool IsLive => !this.retired;
        internal void Retire() => this.retired = true;
        internal string HostId => this.RunId is null ? this.Id + "-host" : this.Id;
        internal string AggregateId => this.RunId is null ? this.Id + "-aggregate" : this.Id + "-segment";
        internal string BodyId => this.RunId is null ? this.AggregateId + "-body" : this.Id + "-body";

        private IReadOnlyList<string> Preview => this.names.Preview;

        internal void Add(OwnedCallTarget target)
        {
            target.Segment = this;
            target.CallOrdinal = this.Members.Count;
            this.Members.Add(target);
            this.names.Add(target.CallOrdinal, target.Call.Name ?? string.Empty);
        }

        internal void Rename(OwnedCallTarget target, string name)
        {
            var before = this.names.RepairVisits;
            this.names.Rename(target.CallOrdinal, name);
            owner.OwnedNameRepairVisits += this.names.RepairVisits - before;
            this.QueueSummary();
        }

        internal void QueueSummary()
        {
            if (!AgentChatProjectionBatch.TryCapture(this, true, _ => this.PublishSummary()))
                this.PublishSummary();
        }

        private void PublishSummary()
        {
            if (this.retired) return;
            if (this.RunId is null && this.Members.Count == 1) return;
            var summary = this.SummaryHtml();
            if (summary == this.lastSummary) return;
            owner.sink.UpdateContent(ChatOutputHtmlRenderer.ToolGroupSummaryId(this.AggregateId),
                ChatOutputUpdateLocation.Replace, summary);
            this.lastSummary = summary;
        }

        internal string BuildPair(OwnedCallTarget target) => owner.BuildOwnedPair(target);

        internal string SummaryHtml() => this.RunId is null
            ? ChatOutputHtmlRenderer.RenderToolGroupWrapperSummary(this.AggregateId, this.Members.Count, this.Preview)
            : ChatOutputHtmlRenderer.RenderToolCallGroupSummary(this.AggregateId, this.Preview, this.Members.Count);

        internal string EmptyAggregate()
        {
            this.lastSummary = this.SummaryHtml();
            return ChatOutputHtmlRenderer.RenderToolGroupWrapper(
                this.AggregateId, this.Members.Count, this.Preview, "", retained: true, expanded: this.ExpandedOnPromotion);
        }

        internal string BuildHtml()
        {
            var body = new StringBuilder();
            foreach (var target in this.Members) body.Append(this.BuildPair(target));
            return this.BuildChrome(body.ToString());
        }

        internal string BuildEmptyHtml() => this.BuildChrome("");

        private string BuildChrome(string body)
        {
            this.lastSummary = this.RunId is null && this.Members.Count == 1 ? null : this.SummaryHtml();
            if (this.RunId is { } run)
                return ChatOutputHtmlRenderer.RenderInlineToolSegment(
                    this.Id, run, this.Members.Count, this.Preview, body, retained: true,
                    segmentOwner: this.Binding?.CanonicalOwner);
            return "<div class=\"chat-tool-segment-host\" data-chat-owned-region id=\"" + this.HostId + "\">" +
                (this.Members.Count == 1 ? body : ChatOutputHtmlRenderer.RenderToolGroupWrapper(
                    this.AggregateId, this.Members.Count, this.Preview, body,
                    retained: true, expanded: this.ExpandedOnPromotion)) + "</div>";
        }
    }

    private OwnedToolSegment? tailOwnedToolSegment;
    private readonly HashSet<string> renderedSegmentIds = new(StringComparer.Ordinal);
    private long nextOwnedSegmentAddress;
    private readonly Dictionary<ContentOccurrence, string> ownedPlainContentIds = [];

    private ContentBinding GetOwnedToolBinding(string key, string elementId, IReadOnlyList<FunctionCallContent> calls,
        HashSet<string>? inlineIds, IReadOnlyDictionary<string, FunctionResultContent>? results,
        string? mixedRunId, IReadOnlyList<int> sourceIndices)
    {
        var sourceIndex = sourceIndices[0];
        var tokens = this.ownedContentOccurrences!;
        this.ownedCalls.TryGetValue(tokens[sourceIndex], out var first);
        var previous = first?.Segment;
        var candidates = new Dictionary<OwnedToolSegment, int>();
        foreach (var index in sourceIndices)
            if (this.ownedCalls.TryGetValue(tokens[index], out var member) &&
                member.Segment is { IsLive: true } candidate && candidate.RunId == mixedRunId &&
                !this.renderedSegmentIds.Contains(candidate.Id))
                candidates[candidate] = candidates.GetValueOrDefault(candidate) + 1;
        var retainedCount = previous is null ? 0 : candidates.GetValueOrDefault(previous);
        if (previous is null || retainedCount < previous.Members.Count)
        {
            foreach (var (candidate, count) in candidates)
            {
                // Repartitioned calls can share an old segment across new runs. Keep the
                // largest surviving cohort, preferring an unsplit owner when counts tie.
                if (count > retainedCount || count == retainedCount &&
                    previous is not null && candidate.Members.Count < previous.Members.Count)
                {
                    previous = candidate;
                    retainedCount = count;
                }
            }
        }
        var segmentId = previous?.Id ?? elementId;
        if (!this.renderedSegmentIds.Add(segmentId))
        {
            segmentId = $"{this.ElementId}-segment-token-{tokens[sourceIndex].Value}";
            if (!this.renderedSegmentIds.Add(segmentId))
            {
                segmentId += "-owner-" + checked(++this.nextOwnedSegmentAddress);
                if (!this.renderedSegmentIds.Add(segmentId))
                    throw new InvalidOperationException("Two retained tool segments share an owner address.");
            }
        }
        var placement = "owned:" + mixedRunId;
        if (previous is { IsLive: true, Binding.ToolSnapshot: { } snapshot } &&
            previous.Id == segmentId && previous.RunId == mixedRunId && previous.Members.Count == calls.Count &&
            snapshot.Matches(placement, calls, results))
        {
            var reusable = true;
            for (var index = 0; index < calls.Count; index++)
            {
                var target = previous.Members[index];
                var priorResult = target.InlineResult;
                if (priorResult is null && target.Call.CallId is { } priorResultId)
                    this.supplementalResults?.TryGetValue(priorResultId, out priorResult);
                if (target.IsLiveFlatBinding ||
                    !ReferenceEquals(this.ownedCalls.GetValueOrDefault(tokens[sourceIndices[index]]), target) ||
                    !snapshot.Payloads[index].Matches(target.Call, priorResult))
                    reusable = false;
            }
            if (reusable)
            {
                for (var index = 0; index < calls.Count; index++)
                {
                    var target = previous.Members[index];
                    target.Call = calls[index];
                    target.InlineResult = null;
                    if (target.Call.CallId is { } callId && inlineIds?.Contains(callId) == true)
                        results?.TryGetValue(callId, out target.InlineResult);
                }
                previous.LastSourceIndex = sourceIndices[^1];
                return previous.Binding!;
            }
        }
        var segment = new OwnedToolSegment(this, segmentId, mixedRunId)
        {
            LastSourceIndex = sourceIndices[^1],
            ExpandedOnPromotion = previous?.ExpandedOnPromotion == true,
        };
        for (var index = 0; index < calls.Count; index++)
        {
            var token = tokens[sourceIndices[index]];
            var id = this.ownedCalls.TryGetValue(token, out var old)
                ? old.Id : this.AllocateOwnedCallId(token, $"{this.ElementId}-tool-token-{token.Value}");
            var pairId = id;
            if (old is not null)
            {
                id = old.Id;
                pairId = old.PairId;
            }
            var target = new OwnedCallTarget(id, calls[index]) { PairId = pairId };
            if (calls[index].CallId is { } callId && inlineIds?.Contains(callId) == true)
                results?.TryGetValue(callId, out target.InlineResult);
            segment.Add(target);
        }
        var payloads = new List<ToolPayloadSnapshot>(calls.Count);
        foreach (var call in calls)
        {
            FunctionResultContent? result = null;
            if (call.CallId is { } callId) results?.TryGetValue(callId, out result);
            if (ToolPayloadSnapshot.Capture(call, result) is { } payload) payloads.Add(payload);
        }
        segment.Binding = new(key, segment.HostId, "", ToolSegment: segment, OwnedOrder: tokens[sourceIndex].Value,
            ToolSnapshot: payloads.Count == calls.Count ? new(placement, payloads.ToArray()) : null)
        {
            IsInlineSegment = mixedRunId is not null,
            PublishedCanonicalOwner = previous?.Id == segmentId && previous.RunId == mixedRunId
                ? previous.Binding?.PublishedCanonicalOwner : null,
        };
        return segment.Binding;
    }

    private bool CanAppendOwnedSegmentContents(AgentChatHistoryItem newSource, RunningMessageDelta change)
    {
        if (!this.ownsFrozenContents ||
            this.ownedContentOccurrences is not { } tokens ||
            this.source.Role != newSource.Role || this.source.AssistantRunId != newSource.AssistantRunId ||
            this.source.Timestamp != newSource.Timestamp || !change.IsContentDelta || change.Contents.Count == 0)
            return false;
        var adjacentCallId = this.source.Contents.Count != 0 && this.source.Contents[^1] is UsageContent
            ? null : this.tailOwnedToolSegment?.Members[^1].Call.CallId;
        for (var index = 0; index < change.Contents.Count; index++)
        {
            if (change.Contents[index] is not { Kind: RunningContentChangeKind.Append } content ||
                content.OwnedValue is not FunctionCallContent &&
                    content.OwnedValue is not TextContent && content.OwnedValue is not FunctionResultContent ||
                content.Index != tokens.Count + index ||
                content.OwnedValue is TextContent blank && string.IsNullOrWhiteSpace(blank.Text))
                return false;
            if (content.OwnedValue is FunctionResultContent result)
            {
                if (!ChatToolResultEligibility.IsInline(result, adjacentCallId)) return false;
            }
            else adjacentCallId = (content.OwnedValue as FunctionCallContent)?.CallId;
        }
        return true;
    }

    internal bool TryAppendOwnedSegmentCalls(AgentChatHistoryItem newSource, RunningMessageDelta change)
    {
        if (this.isInsideMessageLevelToolGroup && !this.hasGroupedNarrationTail ||
            !this.CanAppendOwnedSegmentContents(newSource, change))
            return false;
        var tokens = this.ownedContentOccurrences!;
        var destination = this.ownedAppendDestination ?? ChatOutputHtmlRenderer.ContentsContainerId(this.ElementId);
        foreach (var content in change.Contents)
        {
            if (content.OwnedValue is FunctionResultContent inline)
            {
                tokens.Add(content.Content);
                this.AppendOwnedInlineResult(content.Index, inline, this.tailOwnedToolSegment!.Members[^1].Occurrence);
                this.tailOwnedToolSegment!.LastSourceIndex = content.Index;
                this.ContentIndexVisits++;
                continue;
            }
            if (content.OwnedValue is TextContent narration)
            {
                if (ChatOutputHtmlRenderer.IsContentVisible(narration, this.lastReasoningVisible))
                    this.visibleNonCallCount++;
                var contentId = $"{this.ElementId}-content-token-{content.Content.Value}";
                var html = ChatOutputHtmlRenderer.RenderContent(contentId, narration, this.isReasoningVisible(),
                    this.source.Role == AgentChatHistoryItem.DiagnosticChatRole,
                    this.source.Role == AgentChatHistoryItem.HelpChatRole, this.toolFactory, this.statusSink);
                tokens.Add(content.Content);
                this.ownedPlainContentIds[content.Content] = contentId;
                if (html is not null)
                {
                    this.lastToolBoundaryOwner = this.ToolBoundaryAddress(content.Index);
                    var binding = new ContentBinding("owned:" + content.Content.Value, contentId, html,
                        OwnedOrder: content.Content.Value);
                    this.bindings.Add(binding);
                    this.sink.UpdateContent(destination, ChatOutputUpdateLocation.Append, OwnedHtml(binding));
                }
                this.tailOwnedToolSegment = null;
                this.ContentIndexVisits++;
                continue;
            }
            var call = (FunctionCallContent)content.OwnedValue!;
            this.sourceCallCount++;
            var id = $"{this.ElementId}-tool-token-{content.Content.Value}";
            var target = new OwnedCallTarget(id, call);
            var initialResults = this.GetOwnedAppendResults(call, out var inlineIds);
            if (call.CallId is { } inlineCallId && inlineIds?.Contains(inlineCallId) == true)
                initialResults?.TryGetValue(inlineCallId, out target.InlineResult);
            var segment = this.tailOwnedToolSegment;
            var created = segment is null;
            segment ??= new(this, $"{this.ElementId}-segment-token-{content.Content.Value}",
                this.source.Role == ChatRole.Assistant ? this.source.AssistantRunId : null);
            var promote = !created && segment.RunId is null && segment.Members.Count == 1;
            segment.Add(target);
            tokens.Add(content.Content);
            segment.LastSourceIndex = content.Index;
            if (call.CallId is { } callId) this.contentCallIds.Add(callId);
            this.RegisterResultTarget(call, id, inlineIds, initialResults, content.Index, target);
            this.ContentIndexVisits++;
            this.tailOwnedToolSegment = segment;
            if (created)
            {
                segment.Binding = new("owned:" + content.Content.Value, segment.HostId, "", ToolSegment: segment,
                    OwnedOrder: content.Content.Value) { IsInlineSegment = segment.RunId is not null };
                this.SetToolBoundaryOwner(segment.Binding, this.lastToolBoundaryOwner);
                this.bindings.Add(segment.Binding);
                this.sink.UpdateContent(destination, ChatOutputUpdateLocation.Append, segment.BuildHtml());
                segment.Binding.PublishedCanonicalOwner = segment.Binding.CanonicalOwner;
                continue;
            }
            if (promote)
            {
                // New chrome must not hide a previously visible singleton or its focused descendants.
                segment.ExpandedOnPromotion = true;
                var first = segment.Members[0];
                this.sink.UpdateContent(first.PairId, ChatOutputUpdateLocation.Before, segment.EmptyAggregate());
                this.sink.MoveContent(new(first.PairId, first.PairId, segment.BodyId, segment.BodyId));
            }
            this.sink.UpdateContent(segment.BodyId, ChatOutputUpdateLocation.Append, segment.BuildPair(target));
            segment.QueueSummary();
        }
        this.source = newSource;
        return true;
    }
}
