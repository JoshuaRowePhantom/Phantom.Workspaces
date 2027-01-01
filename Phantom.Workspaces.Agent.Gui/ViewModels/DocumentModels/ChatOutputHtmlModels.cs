using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.Collections;
using Phantom.Workspaces.Agent.Gui.ViewModels.Visualization;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

/// <summary>
/// Renders a single chat message as incremental HTML operations against an
/// <see cref="IChatOutputHtmlSink"/>. The full element is produced once via <see cref="BuildHtml"/>
/// (for insertion); subsequent <see cref="Update"/>/<see cref="Refresh"/> calls emit only the
/// per-content operations needed to reconcile the DOM, reusing stable element ids so unchanged nodes
/// are preserved. The element id is injected at construction and is immutable: history callers pass
/// <see cref="ChatOutputHtmlRenderer.MessageId"/>, running-item callers pass
/// <see cref="ChatOutputHtmlRenderer.RunningMessageId"/>.
/// </summary>
internal sealed partial class ChatMessageHtmlModel
{
    private sealed record ContentBinding(
        string Key,
        string ElementId,
        string InitialHtml,
        bool IsUsageInspect = false,
        ToolBindingSnapshot? ToolSnapshot = null,
        OwnedToolSegment? ToolSegment = null,
        OwnedFlatBinding? FlatTool = null,
        OwnedResultOccurrence? OwnedResult = null,
        long OwnedOrder = 0,
        FrozenToolPair? FrozenPair = null)
    {
        internal bool IsTool;
        internal bool IsInlineSegment;
        internal string? ToolBoundaryOwner;
        internal string? CanonicalOwner;
        internal string? PublishedCanonicalOwner;
        internal string Html
        {
            get
            {
                var html = this.ToolSegment?.BuildHtml() ?? this.FlatTool?.BuildHtml() ??
                    this.OwnedResult?.BuildHtml() ?? this.InitialHtml;
                return this.ToolSegment is null && this.IsInlineSegment && this.CanonicalOwner is { } owner
                    ? html.Replace("data-tool-segment-id=\"" + ChatOutputHtmlRenderer.HtmlEscape(this.ElementId) + "\"",
                        "data-tool-segment-id=\"" + ChatOutputHtmlRenderer.HtmlEscape(owner) + "\"", StringComparison.Ordinal)
                    : html;
            }
        }
    }

    private sealed record FrozenToolPair(FunctionCallContent Call, FunctionResultContent? Result);

    // Snapshot only immutable leaves. Unknown mutable objects deliberately render again rather
    // than treating a stable object reference or CallId as a payload version.
    private sealed record ToolPayloadSnapshot(
        string? CallId,
        string? Name,
        bool InformationalOnly,
        KeyValuePair<string, object?>[]? Arguments,
        KeyValuePair<string, object?>[]? CallProperties,
        bool HasResult,
        object? Result,
        KeyValuePair<string, object?>[]? ResultProperties)
    {
        public static ToolPayloadSnapshot? Capture(
            FunctionCallContent call,
            FunctionResultContent? result)
        {
            // Annotation objects are mutable and serialize into inspector data. Even an empty
            // annotation list differs from null, so annotated contents cannot reuse this snapshot.
            if (call.GetType() != typeof(FunctionCallContent) ||
                result is not null && result.GetType() != typeof(FunctionResultContent) ||
                call.Annotations is not null ||
                result?.Annotations is not null ||
                !CanSnapshot(call.Arguments) ||
                !CanSnapshot(call.AdditionalProperties) ||
                !IsImmutable(result?.Result) ||
                !CanSnapshot(result?.AdditionalProperties))
                return null;

            return new(
                call.CallId,
                call.Name,
                call.InformationalOnly,
                call.Arguments?.ToArray(),
                call.AdditionalProperties?.ToArray(),
                result is not null,
                result?.Result,
                result?.AdditionalProperties?.ToArray());
        }

        public bool Matches(FunctionCallContent call, FunctionResultContent? result)
            => call.GetType() == typeof(FunctionCallContent) &&
               (result is null || result.GetType() == typeof(FunctionResultContent)) &&
               call.Annotations is null &&
               result?.Annotations is null &&
               this.CallId == call.CallId &&
               this.Name == call.Name &&
               this.InformationalOnly == call.InformationalOnly &&
               MatchesDictionary(this.Arguments, call.Arguments) &&
               MatchesDictionary(this.CallProperties, call.AdditionalProperties) &&
               this.HasResult == (result is not null) &&
               IsImmutable(result?.Result) &&
               MatchesValue(this.Result, result?.Result) &&
               MatchesDictionary(this.ResultProperties, result?.AdditionalProperties);

        private static bool IsImmutable(object? value)
            => value is null or string or bool or char or byte or sbyte or short or ushort or
                int or uint or long or ulong or float or double or decimal or Guid or
                DateTime or DateTimeOffset or TimeSpan or JsonElement;

        private static bool CanSnapshot(IEnumerable<KeyValuePair<string, object?>>? values)
            => values is null || values.All(pair => IsImmutable(pair.Value));

        private static bool MatchesValue(object? snapshot, object? value)
            => snapshot is JsonElement before && value is JsonElement after
                ? before.ValueKind == after.ValueKind && before.GetRawText() == after.GetRawText()
                : Equals(snapshot, value);

        private static bool MatchesDictionary(
            KeyValuePair<string, object?>[]? snapshot,
            IDictionary<string, object?>? values)
        {
            if (snapshot is null || values is null)
                return snapshot is null && values is null;
            if (snapshot.Length != values.Count)
                return false;
            foreach (var pair in snapshot)
                if (!values.TryGetValue(pair.Key, out var value) ||
                    !IsImmutable(value) || !MatchesValue(pair.Value, value))
                    return false;
            return true;
        }
    }

    private sealed record ToolBindingSnapshot(string Placement, ToolPayloadSnapshot[] Payloads)
    {
        public bool Matches(
            string placement,
            IReadOnlyList<FunctionCallContent> calls,
            IReadOnlyDictionary<string, FunctionResultContent>? results)
        {
            if (this.Placement != placement || this.Payloads.Length != calls.Count)
                return false;
            for (var index = 0; index < calls.Count; index++)
            {
                FunctionResultContent? result = null;
                if (calls[index].CallId is { } callId)
                    results?.TryGetValue(callId, out result);
                if (!this.Payloads[index].Matches(calls[index], result))
                    return false;
            }
            return true;
        }
    }

    private readonly IChatOutputHtmlSink sink;
    private readonly Func<bool> isReasoningVisible;
    private readonly IToolVisualizerFactory? toolFactory;
    private readonly IAgentStatusSink? statusSink;
    private readonly Func<string, string?>? resolveSubAgentId;
    private readonly bool ownsFrozenContents;
    // Indexed AVL storage avoids shifting untouched bindings on result claim/unclaim.
    private readonly System.Collections.Immutable.ImmutableList<ContentBinding>.Builder bindings =
        System.Collections.Immutable.ImmutableList.CreateBuilder<ContentBinding>();
    private AgentChatHistoryItem source;
    private string? renderedRoleLabel;
    private bool hasRendered;
    private bool lastReasoningVisible;
    private int visibleNonCallCount;
    private int usageContentCount;
    private int sourceCallCount;
    private bool isInsideMessageLevelToolGroup;
    private Dictionary<string, FunctionResultContent>? supplementalResults;
    private readonly HashSet<string> contentCallIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> contentResultIds = new(StringComparer.Ordinal);
    private sealed record ResultTarget(string Id, bool HasInlineResult, bool HasResult, OwnedCallTarget? CallTarget = null);
    private readonly Dictionary<string, List<ResultTarget>> resultTargets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> toolPayloadRevisions = new(StringComparer.Ordinal);
    private sealed class OwnedCallTarget(string id, FunctionCallContent call)
    {
        internal readonly string Id = id;
        internal FunctionCallContent Call = call;
        internal int CallOrdinal;
        internal ContentOccurrence Occurrence;
        internal string PairId = id;
        internal FunctionResultContent? InlineResult;
        internal OwnedToolSegment? Segment;
        internal bool IsLiveFlatBinding;
        internal bool HasLiveBinding => this.IsLiveFlatBinding || this.Segment is not null;
    }
    private List<ContentOccurrence>? ownedContentOccurrences;
    private readonly Dictionary<ContentOccurrence, OwnedCallTarget> ownedCalls = [];
    private HashSet<string>? renderedInlineResultIds;
    private bool bindingsNeedResults;
    internal long OwnedCallPatchCount { get; private set; }
    internal long OwnedNameRepairVisits { get; private set; }
    internal long ContentIndexVisits { get; private set; }
    internal long ClassificationVisits { get; private set; }
    internal long RenderPasses { get; private set; }
    internal long SupplementalResultRenderCount { get; private set; }
    internal bool OwnsFrozenContents => this.ownsFrozenContents;

    public ChatMessageHtmlModel(
        int sourceIndex,
        string elementId,
        AgentChatHistoryItem source,
        Func<bool> isReasoningVisible,
        IChatOutputHtmlSink sink,
        IToolVisualizerFactory? toolFactory = null,
        IAgentStatusSink? statusSink = null,
        Func<string, string?>? resolveSubAgentId = null,
        bool ownsFrozenContents = false,
        IReadOnlyList<ContentOccurrence>? contentOccurrences = null)
    {
        ArgumentNullException.ThrowIfNull(elementId);
        ArgumentNullException.ThrowIfNull(isReasoningVisible);
        ArgumentNullException.ThrowIfNull(sink);
        this.SourceIndex = sourceIndex;
        this.ElementId = elementId;
        this.source = source;
        this.isReasoningVisible = isReasoningVisible;
        this.sink = sink;
        this.toolFactory = toolFactory;
        this.statusSink = statusSink;
        this.resolveSubAgentId = resolveSubAgentId;
        this.ownsFrozenContents = ownsFrozenContents;
        this.ownedContentOccurrences = ownsFrozenContents ? contentOccurrences?.ToList() : null;
        this.Render(emit: false);
    }

    /// <summary>The logical index of this message in its current source collection.</summary>
    public int SourceIndex { get; internal set; }

    /// <summary>The immutable DOM element id of this message's outer element.</summary>
    public string ElementId { get; }

    /// <summary>The source item this model currently renders.</summary>
    public AgentChatHistoryItem Source => this.source;

    internal int ToolBindingRenderCount { get; private set; }

    /// <summary>Set once the message element has been inserted into the DOM by its transformer.</summary>
    public bool IsInserted { get; set; }

    /// <summary>
    /// True when this message is a member of a message-level <c>chat-tool-group</c> — i.e. its
    /// element lives inside a <c>chat-tool-group-body</c>. While set, any run of
    /// <see cref="FunctionCallContent"/> in this message renders as flat
    /// <c>chat-tool-group-item</c> sibling bindings rather than being wrapped in an inner
    /// <c>chat-tool-group-wrapper</c>. This preserves the structural invariant that a
    /// <c>tools (…)</c> group is never a descendant of another <c>tools (…)</c> group even when
    /// streaming grows a grouped member's tool-call count past 1 (issue #1123).
    /// </summary>
    public bool IsInsideMessageLevelToolGroup => this.isInsideMessageLevelToolGroup;

    /// <summary>
    /// Sets <see cref="IsInsideMessageLevelToolGroup"/>. When the value changes the content
    /// bindings are recomputed so subsequent <see cref="BuildHtml"/> reflects the new mode.
    /// Emits DOM operations only when <paramref name="emit"/> is true (used when the flag flips
    /// while the message is live and no enclosing Replace will subsume the change).
    /// </summary>
    internal void SetIsInsideMessageLevelToolGroup(bool value, bool emit)
    {
        if (this.isInsideMessageLevelToolGroup == value)
        {
            return;
        }

        this.EnsureResultBindings();
        this.isInsideMessageLevelToolGroup = value;
        if (value) this.RetainsDemotedGroupRoot = false;
        if (!value)
        {
            this.hasGroupedNarrationTail = false;
            this.ownedAppendDestination = null;
            this.ownedGroupBodyDestination = null;
            this.groupedPrefixBindingCount = 0;
        }
        this.Render(emit);
    }

    /// <summary>
    /// True when this message is a non-leader member of a consecutive same-role run and the DOM
    /// should render an empty placeholder in place of the role header (#1222). The transformer's
    /// <c>ReconcileRoleHeaders</c> pass owns this flag; models never toggle it themselves.
    /// </summary>
    public bool SuppressRoleHeader { get; private set; }

    /// <summary>
    /// Sets <see cref="SuppressRoleHeader"/>. When <paramref name="emit"/> is true and the flag
    /// changes for a message already in the DOM, replaces the header element in place.
    /// </summary>
    internal void SetSuppressRoleHeader(bool value, bool emit)
    {
        if (this.SuppressRoleHeader == value)
        {
            return;
        }

        this.SuppressRoleHeader = value;
        if (emit)
        {
            this.sink.UpdateContent(
                ChatOutputHtmlRenderer.HeaderId(this.ElementId),
                ChatOutputUpdateLocation.Replace,
                ChatOutputHtmlRenderer.RenderHeader(this.ElementId, this.source.Role.Value, this.source.Timestamp, value));
        }
    }

    /// <summary>
    /// True when the message has been rendered and produced no visible content bindings (an empty
    /// message, a whitespace-only message, or a message whose contents were all filtered out — e.g.
    /// reasoning while reasoning is hidden). Such messages render no visible DOM element and must be
    /// transparent to tool-call grouping.
    /// </summary>
    public bool ProducesNoVisibleContent => this.hasRendered && this.bindings.Count == 0;

    internal bool IsToolCallOnly => this.HasOnlyVisibleCalls(this.isReasoningVisible());
    internal bool WasRenderedToolCallOnly => this.HasOnlyVisibleCalls(this.lastReasoningVisible);

    private bool HasOnlyVisibleCalls(bool includeReasoning)
    {
        if (this.ownsFrozenContents && this.hasRendered && includeReasoning == this.lastReasoningVisible)
            return this.sourceCallCount != 0 &&
                this.visibleNonCallCount == this.usageContentCount + this.ownedInlineResults.Count;
        var result = IsToolCallOnlyItem(this.source, includeReasoning, out var visits);
        this.ClassificationVisits += visits;
        return result;
    }

    internal static bool IsToolCallOnlyItem(AgentChatHistoryItem source, bool includeReasoning)
        => IsToolCallOnlyItem(source, includeReasoning, out _);

    private static bool IsToolCallOnlyItem(AgentChatHistoryItem source, bool includeReasoning, out int visits)
    {
        visits = 0;
        var hasCall = false;
        string? adjacentCallId = null;
        foreach (var content in source.Contents)
        {
            visits++;
            if (content is FunctionCallContent) hasCall = true;
            if (IsToolBoundary(content, includeReasoning, ref adjacentCallId)) return false;
        }
        return hasCall;
    }

    /// <summary>
    /// Returns true if this message's source contains a <see cref="FunctionCallContent"/> with the
    /// given <paramref name="callId"/>. Used by the transformer to locate the matching call slot when
    /// a tool-result message arrives in a separate message.
    /// </summary>
    public bool HasCallWithId(string? callId)
    {
        if (callId is null)
        {
            return false;
        }

        return this.contentCallIds.Contains(callId);
    }
    internal IReadOnlySet<string> ContentCallIds => this.contentCallIds;

    internal bool HasResultForCall(string? callId)
        => ChatToolResultEligibility.IsClaimed(callId, callId is not null && this.contentCallIds.Contains(callId),
            callId is not null && (this.ownedContentOccurrences is not null
                ? this.inlineResultsByCall.TryGetValue(callId, out var results) && results.Count != 0
                : this.renderedInlineResultIds?.Contains(callId) == true),
            callId is not null && this.supplementalResults?.ContainsKey(callId) == true);

    /// <summary>
    /// Injects a <see cref="FunctionResultContent"/> from a separate tool-role message into this
    /// message's rendering so the result appears nested under its matching call item. Recomputes the
    /// content bindings immediately (so a later <see cref="BuildHtml"/> includes the result) and
    /// emits reconciliation operations only when the message is already in the DOM.
    /// </summary>
    public void AddSupplementalResult(FunctionResultContent result)
        => this.AddSupplementalResults([result]);

    internal bool AddSupplementalResults(IEnumerable<FunctionResultContent> results)
    {
        if (this.ownsFrozenContents)
        {
            this.ApplyFrozenSupplementalResults(results);
            return true;
        }
        var changed = false;
        foreach (var result in results)
        {
            if (result.CallId is null ||
                this.supplementalResults?.TryGetValue(result.CallId, out var previous) == true &&
                ReferenceEquals(previous, result)) continue;
            this.supplementalResults ??= new Dictionary<string, FunctionResultContent>(StringComparer.Ordinal);
            this.supplementalResults[result.CallId] = result;
            changed = true;
        }
        if (changed) this.Render(emit: this.IsInserted);
        return changed;
    }

    internal bool ReconcileSupplementalResults(Dictionary<string, FunctionResultContent>? results)
    {
        if ((this.supplementalResults?.Count ?? 0) == (results?.Count ?? 0) &&
            (results is null || results.All(result =>
                this.supplementalResults?.TryGetValue(result.Key, out var previous) == true &&
                ReferenceEquals(previous, result.Value))))
        {
            return false;
        }

        if (this.ownsFrozenContents)
        {
            var previous = this.supplementalResults;
            this.supplementalResults = results is null ? null : new(results, StringComparer.Ordinal);
            foreach (var (callId, targets) in this.resultTargets)
            {
                var previouslyClaimed = this.inlineResultsByCall.TryGetValue(callId, out var eligible) && eligible.Count != 0 ||
                    previous?.ContainsKey(callId) == true;
                FunctionResultContent? current = null;
                results?.TryGetValue(callId, out current);
                if (previous?.TryGetValue(callId, out var old) == true && ReferenceEquals(old, current))
                    continue;
                for (var index = 0; index < targets.Count; index++)
                {
                    if (targets[index].HasInlineResult) continue;
                    if (this.IsInserted) this.PublishFrozenResult(targets[index], current);
                    targets[index] = targets[index] with { HasResult = current is not null };
                    if (targets[index].CallTarget?.HasLiveBinding != true) this.bindingsNeedResults = true;
                }
                this.ReconcileOwnedResultClaims(callId, previouslyClaimed);
            }
            return true;
        }
        this.EnsureResultBindings();
        this.supplementalResults = results is null ? null : new(results, StringComparer.Ordinal);
        this.Render(emit: this.IsInserted);
        return true;
    }

    // The projection worker owns frozen source contents and supplies explicit deltas. Only those
    // deltas are authoritative here; mutable ordinary-model Refresh still rebuilds all bindings.
    internal void ApplyFrozenSupplementalResults(IEnumerable<FunctionResultContent> results)
    {
        foreach (var result in results)
        {
            if (result.CallId is not { } callId) continue;
            var previouslyClaimed = this.ClaimsOwnedResults(callId);
            (this.supplementalResults ??= new(StringComparer.Ordinal))[callId] = result;
            if (!this.resultTargets.TryGetValue(callId, out var targets)) continue;
            for (var index = 0; index < targets.Count; index++)
            {
                var target = targets[index];
                if (target.HasInlineResult) continue;
                if (target.CallTarget?.HasLiveBinding != true) this.bindingsNeedResults = true;
                this.PublishFrozenResult(target, result);
                targets[index] = target with { HasResult = true };
            }
            this.ReconcileOwnedResultClaims(callId, previouslyClaimed);
        }
    }

    private void PublishFrozenResult(ResultTarget target, FunctionResultContent? result)
    {
        if (result is null)
        {
            if (target.HasResult) this.sink.RemoveContent(target.Id + "-result");
            return;
        }
        this.SupplementalResultRenderCount++;
        if (target.HasResult)
        {
            var path = target.Id + "-result";
            var revision = this.toolPayloadRevisions.TryGetValue(path, out var previous) ? checked(previous + 1) : 1;
            this.toolPayloadRevisions[path] = revision;
            this.sink.PatchToolContent(ChatOutputHtmlRenderer.PrepareToolResultPatch(target.Id, revision, result));
        }
        else this.sink.UpdateContent(target.Id + "-call", ChatOutputUpdateLocation.After,
            ChatOutputHtmlRenderer.RenderToolResult(target.Id, result));
    }

    private void EnsureResultBindings()
    {
        if (this.bindingsNeedResults) this.Render(emit: false);
    }

    /// <summary>Builds the full message element for initial insertion from the current bindings.</summary>
    public string BuildHtml()
    {
        this.EnsureResultBindings();
        var roleLabel = this.source.Role.Value;
        this.renderedRoleLabel = roleLabel;
        string? jumpLinkHtml = null;
        var parentToolCallId = this.source.Contents
            .Select(CopilotSdkStreamAdapter.GetParentToolCallId)
            .FirstOrDefault(id => id is not null);
        if (parentToolCallId is not null && this.resolveSubAgentId is not null)
        {
            var subAgentId = this.resolveSubAgentId(parentToolCallId);
            if (subAgentId is not null)
            {
                jumpLinkHtml = ChatOutputHtmlRenderer.RenderSubAgentJumpLink(subAgentId);
            }
        }

        return ChatOutputHtmlRenderer.RenderMessage(
            this.ElementId,
            roleLabel,
            this.bindings.Select(binding => (binding.ElementId, binding.Html)).ToList(),
            this.source.Timestamp,
            jumpLinkHtml,
            this.SuppressRoleHeader,
            this.source.AssistantRunId,
            retained: this.ownsFrozenContents);
    }

    /// <summary>
    /// Returns only the concatenated binding HTML without the outer <c>&lt;div class="chat-message"&gt;</c>
    /// frame or role header. Used when this message is a grouped member inside a
    /// <see cref="ToolCallGroupHtmlModel"/> — the group itself owns the single message frame and header
    /// (issue #1225).
    /// </summary>
    public string BuildGroupedMemberHtml()
    {
        this.EnsureResultBindings();
        var contents = this.hasGroupedNarrationTail ? this.bindings.Take(this.groupedPrefixBindingCount) : this.bindings;
        return string.Concat(contents.Where(b => !b.IsUsageInspect).Select(b => b.Html));
    }

    /// <summary>
    /// Returns usage-inspect bindings that must remain outside closed message-level tool groups so
    /// their gutter affordances are visible even when tool details stay collapsed.
    /// </summary>
    public string BuildGroupedMemberPostGroupHtml()
    {
        this.EnsureResultBindings();
        return string.Concat(this.bindings.Where((binding, index) => binding.IsUsageInspect ||
            this.hasGroupedNarrationTail && index >= this.groupedPrefixBindingCount).Select(b => b.Html));
    }

    public void Update(AgentChatHistoryItem newSource)
    {
        if (ReferenceEquals(newSource, this.source))
        {
            return;
        }

        this.EnsureResultBindings();
        this.source = newSource;
        this.Render(emit: true);
    }

    public void Refresh()
    {
        this.EnsureResultBindings();
        this.Render(emit: true);
    }

    internal bool UpdateForReplacement(
        AgentChatHistoryItem newSource,
        bool hasDomElement,
        RunningMessageDelta? ownedChange = null,
        IReadOnlyList<ContentOccurrence>? baselineTokens = null,
        bool retainedDiff = false,
        bool preserveUnchangedBindings = false,
        List<ContentOccurrence>? preparedOccurrences = null)
    {
        var wasEmpty = this.ProducesNoVisibleContent;
        var hadOwnedContentOccurrences = this.ownedContentOccurrences is not null;
        this.EnsureResultBindings();
        if (preparedOccurrences is not null)
        {
            if (!this.HasOwnedContentOccurrences || preparedOccurrences.Count != newSource.Contents.Count)
                throw new InvalidOperationException("A prepared owned replacement has a different occurrence partition.");
            this.ownedContentOccurrences = preparedOccurrences;
        }
        else if (ownedChange?.IsContentDelta == true && this.ownedContentOccurrences is { } occurrences)
            ApplyOwnedContentChanges(occurrences, ownedChange);
        else if (!preserveUnchangedBindings || !this.CanRetainOwnedContentOccurrences(newSource))
            this.ownedContentOccurrences = this.ownsFrozenContents ? baselineTokens?.ToList() : null;
        if (this.ownedContentOccurrences is null) this.ownedCalls.Clear();
        this.source = newSource;
        this.Render(emit: hasDomElement, deferVisibilityTransition: true,
            retainedDiff: retainedDiff || preserveUnchangedBindings &&
                (hadOwnedContentOccurrences || this.ownedContentOccurrences is not null),
            preserveUnchangedBindings: preserveUnchangedBindings);
        return wasEmpty != this.ProducesNoVisibleContent;
    }

    internal List<ContentOccurrence> PrepareOwnedContentReplacement(RunningMessageDelta change)
    {
        var occurrences = this.ownedContentOccurrences?.ToList() ??
            throw new InvalidOperationException("An owned structural replacement requires content occurrences.");
        ApplyOwnedContentChanges(occurrences, change);
        return occurrences;
    }

    private static void ApplyOwnedContentChanges(List<ContentOccurrence> occurrences, RunningMessageDelta change)
    {
        foreach (var content in change.Contents)
            switch (content.Kind)
            {
                case RunningContentChangeKind.Append:
                    if (content.Index != occurrences.Count)
                        throw new InvalidOperationException("An owned binding append requires the next content position.");
                    occurrences.Add(content.Content);
                    break;
                case RunningContentChangeKind.Replace:
                case RunningContentChangeKind.Remove:
                    if (occurrences[content.Index] != content.Content)
                        throw new InvalidOperationException("An owned binding delta targets a different content occurrence.");
                    if (content.Kind == RunningContentChangeKind.Remove) occurrences.RemoveAt(content.Index);
                    break;
            }
    }

    private bool CanRetainOwnedContentOccurrences(AgentChatHistoryItem replacement)
    {
        if (!this.ownsFrozenContents || this.ownedContentOccurrences is not { } tokens ||
            tokens.Count != this.source.Contents.Count || tokens.Count != replacement.Contents.Count ||
            this.source.Role != replacement.Role || this.source.AssistantRunId != replacement.AssistantRunId ||
            this.source.Timestamp != replacement.Timestamp) return false;
        // Retain already published tokens only for compatible positions, not by message-object identity.
        for (var index = 0; index < tokens.Count; index++)
        {
            var previous = this.source.Contents[index];
            var current = replacement.Contents[index];
            if (previous.GetType() != current.GetType() || (previous switch
                {
                    FunctionCallContent call => ((FunctionCallContent)current).CallId != call.CallId,
                    FunctionResultContent result => ((FunctionResultContent)current).CallId != result.CallId,
                    _ => false,
                })) return false;
        }
        return true;
    }

    internal bool OwnsElement(string path)
        => path == this.ElementId ||
           path == ChatOutputHtmlRenderer.ContentsContainerId(this.ElementId) ||
           path == ChatOutputHtmlRenderer.HeaderId(this.ElementId) ||
           this.ownedCalls.Values.Any(call => path == call.PairId ||
               path == call.Id + "-call" || path == call.Id + "-result") ||
           this.bindings.Any(binding => path == binding.ElementId ||
               path.StartsWith(binding.ElementId + "-", StringComparison.Ordinal));

    internal bool TryAppendOwnedCalls(AgentChatHistoryItem newSource, RunningMessageDelta change, string destination)
        => this.TryAppendOwnedCalls(newSource, change, destination, out _);

    internal bool TryAppendOwnedCalls(AgentChatHistoryItem newSource, RunningMessageDelta change, string destination,
        out List<string> changedResultClaims)
    {
        changedResultClaims = [];
        if (!this.ownsFrozenContents || !this.isInsideMessageLevelToolGroup ||
            this.hasGroupedNarrationTail || this.ownedContentOccurrences is not { } tokens ||
            this.source.Role != newSource.Role || this.source.AssistantRunId != newSource.AssistantRunId ||
            this.source.Timestamp != newSource.Timestamp || !change.IsContentDelta || change.Contents.Count == 0 ||
            this.source.Contents.Count != tokens.Count || this.sourceCallCount != this.bindings.Count)
            return false;
        var adjacentCallId = this.source.Contents.Count != 0 && this.source.Contents[^1] is UsageContent
            ? null : this.bindings.LastOrDefault()?.FlatTool?.Target.Call.CallId;
        for (var index = 0; index < change.Contents.Count; index++)
        {
            var content = change.Contents[index];
            if (content.Kind != RunningContentChangeKind.Append || content.Index != tokens.Count + index)
                return false;
            if (content.OwnedValue is FunctionCallContent call) adjacentCallId = call.CallId;
            else if (content.OwnedValue is not FunctionResultContent result ||
                !ChatToolResultEligibility.IsInline(result, adjacentCallId)) return false;
        }

        foreach (var content in change.Contents)
        {
            if (content.OwnedValue is FunctionResultContent result)
            {
                tokens.Add(content.Content);
                if (this.AppendOwnedInlineResult(content.Index, result, this.bindings[^1].FlatTool!.Target.Occurrence))
                    changedResultClaims.Add(result.CallId!);
                this.ContentIndexVisits++;
                continue;
            }
            var call = (FunctionCallContent)content.OwnedValue!;
            this.groupedPrefixHasResults |= this.ownedResultOccurrences.Count != 0;
            var sourceIndex = tokens.Count;
            var ordinal = this.sourceCallCount;
            var id = ChatOutputHtmlRenderer.ContentId(this.ElementId, this.bindings.Count);
            var key = "flat:" + ChatOutputHtmlRenderer.ComputeContentKey(call, false);
            tokens.Add(content.Content);
            var initialResults = this.GetOwnedAppendResults(call, out var inlineIds);
            var binding = this.GetOwnedFlatBinding(key, id, call, sourceIndex, ordinal, inlineIds, initialResults);
            this.bindings.Add(binding);
            this.sourceCallCount++;
            if (call.CallId is { } callId) this.contentCallIds.Add(callId);
            if (binding.FlatTool is null) this.RegisterResultTarget(call, id, null, this.supplementalResults, sourceIndex);
            this.ContentIndexVisits++;
            this.sink.UpdateContent(destination, ChatOutputUpdateLocation.Append, binding.Html);
        }
        this.source = newSource;
        return true;
    }

    internal bool TryPatchOwnedCalls(AgentChatHistoryItem newSource, RunningMessageDelta change,
        out List<string> correlatedIds, string? flatDestination,
        Action<int, string, string>? renamed = null, Action<int, string?, string?>? correlated = null)
    {
        correlatedIds = [];
        if (!this.ownsFrozenContents || this.ownedContentOccurrences is null ||
            this.source.Role != newSource.Role || this.source.AssistantRunId != newSource.AssistantRunId ||
            this.source.Timestamp != newSource.Timestamp || !change.IsContentDelta || change.Contents.Count == 0)
            return false;
        foreach (var content in change.Contents)
            if (content is not { Kind: RunningContentChangeKind.Replace, OwnedValue: FunctionCallContent call } ||
                !this.ownedCalls.ContainsKey(content.Content))
                return false;
        var correction = this.BeginOwnedCallCorrelation(change);
        foreach (var content in change.Contents)
        {
            var call = (FunctionCallContent)content.OwnedValue!;
            var previous = this.ownedCalls[content.Content];
            var oldCallId = previous.Call.CallId;
            var path = previous.Id + "-call";
            var revision = this.toolPayloadRevisions.TryGetValue(path, out var oldRevision) ? checked(oldRevision + 1) : 1;
            this.toolPayloadRevisions[path] = revision;
            var nameChanged = (previous.Call.Name ?? "") != (call.Name ?? "");
            if (nameChanged)
            {
                if (previous.Segment is { } segment) segment.Rename(previous, call.Name ?? "");
                else renamed?.Invoke(previous.CallOrdinal, previous.Call.Name ?? "", call.Name ?? "");
            }
            previous.Call = call;
            if (oldCallId != call.CallId)
            {
                this.ReindexOwnedCallTarget(previous, oldCallId);
                if (previous.Segment is null) correlated?.Invoke(previous.CallOrdinal, oldCallId, call.CallId);
            }
            this.sink.PatchToolContent(ChatOutputHtmlRenderer.PrepareToolCallPatch(previous.Id, revision, call, nameChanged));
            this.OwnedCallPatchCount++;
        }
        this.source = newSource;
        this.EndOwnedCallCorrelation(correction, flatDestination);
        correlatedIds.AddRange(correction.PreviousClaims.Keys);
        if (change.Contents.Any(content => !this.ownedCalls[content.Content].HasLiveBinding))
            this.bindingsNeedResults = true;
        return true;
    }

    internal bool TryApplyUnchangedOwnedMetadata(AgentChatHistoryItem newSource, RunningMessageDelta change)
    {
        if (!this.ownsFrozenContents || !change.IsContentDelta || change.Contents.Count != 0 ||
            this.source.Role != newSource.Role || this.source.AssistantRunId != newSource.AssistantRunId ||
            this.source.Timestamp != newSource.Timestamp || this.source.DocumentOrigin != newSource.DocumentOrigin)
            return false;
        this.source = newSource;
        return true;
    }

    internal void Render(
        bool emit,
        bool deferVisibilityTransition = false,
        bool retainedDiff = false,
        bool preserveUnchangedBindings = false)
    {
        this.RenderPasses++;
        this.dirtyContiguousBindings.Clear();
        this.bindingsNeedResults = false;
        this.resultTargets.Clear();
        this.ownedInlineResults.Clear();
        this.ownedResultOccurrences.Clear();
        this.resultOccurrencesByCall.Clear();
        this.resultsAdjacentToCall.Clear();
        this.inlineResultsByCall.Clear();
        this.contentResultCounts.Clear();
        if (this.ownedContentOccurrences is null) this.ownedCalls.Clear();
        this.tailOwnedToolSegment = null;
        this.renderedSegmentIds.Clear();
        var includeReasoning = this.isReasoningVisible();
        var reasoningChanged = !this.hasRendered || includeReasoning != this.lastReasoningVisible;
        var visibilityChanged = reasoningChanged;

        var roleLabel = this.source.Role.Value;
        var isDiagnostic = string.Equals(
            roleLabel,
            AgentChatHistoryItem.DiagnosticChatRole.Value,
            StringComparison.OrdinalIgnoreCase);
        var isHelp = string.Equals(
            roleLabel,
            AgentChatHistoryItem.HelpChatRole.Value,
            StringComparison.OrdinalIgnoreCase);

        // Rebuild from current contents on every render, including explicit mutable-payload
        // refresh. Results/blanks preserve the nearest call; all other contents are barriers.
        Dictionary<string, FunctionResultContent>? resultLookup = null;
        this.contentCallIds.Clear();
        this.contentResultIds.Clear();
        this.sourceCallCount = 0;
        this.visibleNonCallCount = 0;
        this.usageContentCount = 0;
        string? adjacentCallId = null;
        var adjacentCallIndex = -1;
        var hasNonCallContent = false;
        var callRuns = new Dictionary<int, (List<FunctionCallContent> Calls, List<int> Indices, int Offset)>();
        List<FunctionCallContent>? runCalls = null;
        List<int>? runIndices = null;
        string? boundaryCallId = null;
        for (var i = 0; i < this.source.Contents.Count; i++)
        {
            this.ContentIndexVisits++;
            var content = this.source.Contents[i];
            var eligibleResult = ChatToolResultEligibility.Advance(content, i, ref adjacentCallId, ref adjacentCallIndex);
            if (IsToolBoundary(content, includeReasoning, ref boundaryCallId))
            {
                runCalls = null;
                runIndices = null;
            }
            if (content is FunctionCallContent call)
            {
                if (runCalls is null)
                {
                    runCalls = [];
                    runIndices = [];
                }
                callRuns.Add(i, (runCalls, runIndices!, runCalls.Count));
                runCalls.Add(call);
                runIndices!.Add(i);
                this.sourceCallCount++;
                if (call.CallId is not null) this.contentCallIds.Add(call.CallId);
            }
            else
            {
                if (ChatOutputHtmlRenderer.IsContentVisible(content, includeReasoning)) this.visibleNonCallCount++;
                if (content is UsageContent) this.usageContentCount++;
                hasNonCallContent = true;
                if (content is FunctionResultContent result)
                {
                    this.RegisterOwnedResultOccurrence(i, result, adjacentCallIndex >= 0
                        ? this.ownedContentOccurrences?[adjacentCallIndex] : null);
                    if (result.CallId is not null)
                    {
                        this.contentResultIds.Add(result.CallId);
                        this.contentResultCounts[result.CallId] = this.contentResultCounts.GetValueOrDefault(result.CallId) + 1;
                        if (eligibleResult)
                        {
                            resultLookup ??= new Dictionary<string, FunctionResultContent>(StringComparer.Ordinal);
                            resultLookup.TryAdd(result.CallId, result);
                            this.RegisterOwnedInlineResult(i, result);
                        }
                    }
                }
            }
        }

        var resultClaims = ChatToolResultEligibility.Complete(this.contentCallIds, resultLookup, this.supplementalResults);
        resultLookup = resultClaims.Results;
        this.renderedInlineResultIds = resultClaims.InlineIds;
        var inlineResultIds = this.ownsFrozenContents ? resultClaims.InlineIds : null;
        var claimedResultCallIds = resultClaims.ClaimedIds;

        var newBindings = new List<ContentBinding>(this.source.Contents.Count);
        var contentIndex = 0;
        var contentCount = this.source.Contents.Count;
        var callOrdinal = 0;
        var groupedCallsThrough = -1;
        var toolBoundary = -1;
        var encounteredResult = false;
        this.groupedPrefixHasResults = false;

        while (contentIndex < contentCount)
        {
            var content = this.source.Contents[contentIndex];
            if (content is FunctionResultContent) encounteredResult = true;

            if (content is FunctionCallContent firstCall)
            {
                if (contentIndex <= groupedCallsThrough)
                {
                    contentIndex++;
                    continue;
                }
                // Grouped-member mode: never emit an inner content-level `chat-tool-group-wrapper`
                // inside the enclosing message-level group body. Each FunctionCallContent becomes
                // its own flat `chat-tool-group-item` binding (issue #1123).
                if (this.isInsideMessageLevelToolGroup && (!this.hasGroupedNarrationTail ||
                    this.ownedContentOccurrences is { } flatTokens &&
                    this.ownedCalls.TryGetValue(flatTokens[contentIndex], out var flatTarget) && flatTarget.IsLiveFlatBinding))
                {
                    this.groupedPrefixHasResults |= encounteredResult;
                    var flatContentId = ChatOutputHtmlRenderer.ContentId(this.ElementId, newBindings.Count);
                    var flatKeyParts = new List<string>(2)
                    {
                        ChatOutputHtmlRenderer.ComputeContentKey(firstCall, isDiagnostic),
                    };
                    if (firstCall.CallId is not null &&
                        resultLookup is not null &&
                        resultLookup.TryGetValue(firstCall.CallId, out var flatMatchedResult))
                    {
                        flatKeyParts.Add(ChatOutputHtmlRenderer.ComputeContentKey(flatMatchedResult, isDiagnostic));
                    }

                    var flatKey = "flat:" + string.Join("\x02", flatKeyParts);
                    if (this.ownedContentOccurrences is not null)
                        newBindings.Add(this.GetOwnedFlatBinding(flatKey, flatContentId, firstCall, contentIndex,
                            callOrdinal, inlineResultIds, resultLookup));
                    else
                    {
                        newBindings.Add(this.GetToolBinding(
                            newBindings.Count, flatKey, flatContentId, "flat", [firstCall], resultLookup));
                        this.RegisterResultTarget(firstCall, flatContentId, inlineResultIds, resultLookup, contentIndex);
                    }
                    callOrdinal++;
                    this.SetToolBoundary(newBindings[^1], toolBoundary);
                    contentIndex++;
                    continue;
                }

                // Usage and eligible inline results do not split a contiguous disclosure.
                var (run, indices, offset) = callRuns[contentIndex];
                // Retained flat members can consume a prefix before this grouped branch.
                // Each run shares storage; its remaining suffix is materialized at most once.
                var calls = offset == 0 ? run : run.GetRange(offset, run.Count - offset);
                var callIndices = offset == 0 ? indices : indices.GetRange(offset, indices.Count - offset);
                groupedCallsThrough = callIndices[^1];
                contentIndex++;

                var elementId = ChatOutputHtmlRenderer.ContentId(this.ElementId, newBindings.Count);

                // Composite key: concatenation of each call's key and its matched result's key.
                var keyParts = new List<string>(calls.Count * 2);
                foreach (var call in calls)
                {
                    keyParts.Add(ChatOutputHtmlRenderer.ComputeContentKey(call, isDiagnostic));
                    if (call.CallId is not null && resultLookup is not null && resultLookup.TryGetValue(call.CallId, out var matchedResult))
                    {
                        keyParts.Add(ChatOutputHtmlRenderer.ComputeContentKey(matchedResult, isDiagnostic));
                    }
                }

                var groupKey = "group:" + string.Join("\x02", keyParts);
                var mixedRunId = this.source.AssistantRunId is { } runId &&
                    this.source.Role == ChatRole.Assistant &&
                    hasNonCallContent
                    ? runId : null;
                var toolBinding = this.ownedContentOccurrences is not null
                    ? this.GetOwnedToolBinding(groupKey, elementId, calls, inlineResultIds, resultLookup, mixedRunId, callIndices)
                    : this.GetToolBinding(newBindings.Count, groupKey, elementId, "group:" + mixedRunId,
                        calls, resultLookup, mixedRunId);
                newBindings.Add(toolBinding);
                this.SetToolBoundary(toolBinding, toolBoundary);
                this.tailOwnedToolSegment = toolBinding.ToolSegment;
                for (var callIndex = 0; callIndex < calls.Count; callIndex++)
                    this.RegisterResultTarget(calls[callIndex],
                        (mixedRunId is null ? elementId : elementId + "-tool") + (calls.Count == 1 ? "" : $"-{callIndex}"),
                        inlineResultIds, resultLookup, callIndices[callIndex],
                        toolBinding.ToolSegment?.Members[callIndex]);
                callOrdinal += calls.Count;
                continue;
            }

            // Skip FunctionResultContent items claimed by a tool group.
            if (content is FunctionResultContent claimedResult &&
                claimedResult.CallId is not null &&
                claimedResultCallIds is not null &&
                claimedResultCallIds.Contains(claimedResult.CallId))
            {
                if (this.tailOwnedToolSegment is { } segment && segment.LastSourceIndex == contentIndex - 1 &&
                    segment.Members[^1].Call.CallId == claimedResult.CallId)
                    segment.LastSourceIndex = contentIndex;
                contentIndex++;
                continue;
            }

            var contentId = this.ownedContentOccurrences is { } contentTokens &&
                this.ownedPlainContentIds.TryGetValue(contentTokens[contentIndex], out var retainedId)
                    ? retainedId : retainedDiff && this.ownedContentOccurrences is { } replacedTokens
                        ? $"{this.ElementId}-content-token-{replacedTokens[contentIndex].Value}"
                        : ChatOutputHtmlRenderer.ContentId(this.ElementId, newBindings.Count);
            var ownedResult = this.ownedContentOccurrences is { } rawTokens
                ? this.ownedResultOccurrences.GetValueOrDefault(rawTokens[contentIndex]) : null;
            if (ownedResult is not null) ownedResult.ElementId = contentId;
            var html = ownedResult?.BuildHtml() ??
                ChatOutputHtmlRenderer.RenderContent(contentId, content, includeReasoning, isDiagnostic, isHelp, this.toolFactory, this.statusSink);
            if (html is not null)
            {
                if (content is not UsageContent) toolBoundary = contentIndex;
                var key = ChatOutputHtmlRenderer.ComputeContentKey(content, isDiagnostic);
                newBindings.Add(new ContentBinding(key, contentId, html, content is UsageContent,
                    OwnedResult: ownedResult, OwnedOrder: this.ownedContentOccurrences?[contentIndex].Value ?? 0));
                if (ownedResult is not null) ownedResult.IsStandalone = true;
                if (this.ownedContentOccurrences is { } plainTokens)
                    this.ownedPlainContentIds[plainTokens[contentIndex]] = contentId;
            }
            if (content is UsageContent && this.tailOwnedToolSegment is { } metadataSegment &&
                metadataSegment.LastSourceIndex == contentIndex - 1)
                metadataSegment.LastSourceIndex = contentIndex;

            contentIndex++;
        }

        if (this.hasGroupedNarrationTail)
            this.groupedPrefixBindingCount = newBindings.TakeWhile(binding =>
                binding.FlatTool is not null || binding.IsUsageInspect).Count();

        // The transformer must create/remove the message owner before diffing descendants
        // when a transparent placeholder changes visibility.
        if (emit && (!deferVisibilityTransition || (this.bindings.Count == 0) == (newBindings.Count == 0)))
        {
            if (retainedDiff) this.EmitRetainedContentDiff(newBindings, roleLabel);
            else this.EmitDiff(newBindings, roleLabel, visibilityChanged && !preserveUnchangedBindings,
                preserveToolOwners: preserveUnchangedBindings);
        }

        // Non-emitting regrouping also supersedes inline owners and their queued summaries.
        if (this.bindings.Any(binding => binding.ToolSegment is not null))
        {
            var liveSegments = newBindings.Where(binding => binding.ToolSegment is not null)
                .Select(binding => binding.ToolSegment!).ToHashSet();
            foreach (var binding in this.bindings)
                if (binding.ToolSegment is { } segment && !liveSegments.Contains(segment))
                    segment.Retire();
        }
        this.bindings.Clear();
        this.bindings.AddRange(newBindings);
        if (this.tailOwnedToolSegment?.LastSourceIndex != this.source.Contents.Count - 1)
            this.tailOwnedToolSegment = null;
        if (this.ownedContentOccurrences is { } tokens)
        {
            var live = tokens.Where((_, index) => this.source.Contents[index] is FunctionCallContent).ToHashSet();
            foreach (var token in this.ownedCalls.Keys.Where(token => !live.Contains(token)).ToList())
                this.ownedCalls.Remove(token);
            foreach (var token in this.ownedFlatBindings.Keys.Where(token => !live.Contains(token)).ToList())
                this.ownedFlatBindings.Remove(token);
        }
        this.hasRendered = true;
        this.lastToolBoundaryOwner = toolBoundary >= 0 ? this.ToolBoundaryAddress(toolBoundary) : null;
        this.lastReasoningVisible = includeReasoning;
        this.renderedRoleLabel = roleLabel;
    }

    private void RegisterResultTarget(FunctionCallContent call, string id, HashSet<string>? inlineResultIds,
        IReadOnlyDictionary<string, FunctionResultContent>? results, int sourceIndex, OwnedCallTarget? ownedTarget = null)
    {
        if (this.ownedContentOccurrences is { } occurrences)
        {
            ownedTarget ??= new(id, call) { CallOrdinal = this.ownedCalls.Count };
            this.ownedCalls[occurrences[sourceIndex]] = ownedTarget;
            this.allocatedOwnedCallIds.Add(ownedTarget.Id);
            ownedTarget.Occurrence = occurrences[sourceIndex];
            id = ownedTarget.Id;
        }
        if (!this.ownsFrozenContents || call.CallId is not { } callId) return;
        if (!this.resultTargets.TryGetValue(callId, out var targets)) this.resultTargets[callId] = targets = [];
        targets.Add(new(id, inlineResultIds?.Contains(callId) == true, results?.ContainsKey(callId) == true, ownedTarget));
    }

    private ContentBinding GetToolBinding(
        int index,
        string key,
        string elementId,
        string placement,
        IReadOnlyList<FunctionCallContent> calls,
        IReadOnlyDictionary<string, FunctionResultContent>? results,
        string? mixedRunId = null)
    {
        if (index < this.bindings.Count &&
            this.bindings[index] is { } previous &&
            previous.ElementId == elementId &&
            previous.ToolSnapshot?.Matches(placement, calls, results) == true)
            return previous;

        var snapshots = new List<ToolPayloadSnapshot>(calls.Count);
        foreach (var call in calls)
        {
            FunctionResultContent? result = null;
            if (call.CallId is { } callId)
                results?.TryGetValue(callId, out result);
            if (ToolPayloadSnapshot.Capture(call, result) is { } snapshot)
                snapshots.Add(snapshot);
        }
        var html = mixedRunId is not null
            ? ChatOutputHtmlRenderer.RenderInlineToolSegment(elementId, mixedRunId, calls,
                ChatOutputHtmlRenderer.RenderToolGroup(elementId + "-tool", calls, results), retained: true)
            : ChatOutputHtmlRenderer.RenderToolGroup(elementId, calls, results);
        this.ToolBindingRenderCount++;
        return new(key, elementId, html, ToolSnapshot: snapshots.Count == calls.Count
            ? new ToolBindingSnapshot(placement, snapshots.ToArray()) : null,
            FrozenPair: this.ownsFrozenContents && calls.Count == 1
                ? new(calls[0], calls[0].CallId is { } singleCallId ? results?.GetValueOrDefault(singleCallId) : null) : null)
            { IsInlineSegment = mixedRunId is not null };
    }

    private void EmitDiff(List<ContentBinding> newBindings, string roleLabel, bool visibilityChanged,
        bool preserveToolOwners = false)
    {
        if (!string.Equals(this.renderedRoleLabel, roleLabel, StringComparison.Ordinal))
        {
            this.sink.UpdateContent(
                ChatOutputHtmlRenderer.HeaderId(this.ElementId),
                ChatOutputUpdateLocation.Replace,
                ChatOutputHtmlRenderer.RenderHeader(this.ElementId, roleLabel, this.source.Timestamp, this.SuppressRoleHeader));
        }

        for (var index = 0; index < newBindings.Count; index++)
        {
            if (index < this.bindings.Count)
            {
                if (!visibilityChanged &&
                    (ReferenceEquals(this.bindings[index], newBindings[index]) ||
                     this.bindings[index].Key == newBindings[index].Key &&
                     this.bindings[index].Html == newBindings[index].Html))
                {
                    continue;
                }

                if (!visibilityChanged && preserveToolOwners &&
                    this.TryPatchFrozenToolPair(this.bindings[index], newBindings[index]))
                    continue;

                this.sink.UpdateContent(newBindings[index].ElementId, ChatOutputUpdateLocation.Replace,
                    this.ownedContentOccurrences is not null ? OwnedHtml(newBindings[index]) : newBindings[index].Html);
            }
            else
            {
                this.sink.UpdateContent(
                    preserveToolOwners && this.isInsideMessageLevelToolGroup &&
                        this.displayHistoryTargets is { } targets
                        ? newBindings[index].IsUsageInspect ||
                            this.hasGroupedNarrationTail && index >= this.groupedPrefixBindingCount
                            ? targets.Post : targets.Contents
                        : ChatOutputHtmlRenderer.ContentsContainerId(this.ElementId),
                    ChatOutputUpdateLocation.Append,
                    this.ownedContentOccurrences is not null ? OwnedHtml(newBindings[index]) : newBindings[index].Html);
            }
        }

        for (var index = newBindings.Count; index < this.bindings.Count; index++)
        {
            this.sink.RemoveContent(this.bindings[index].ElementId);
        }
    }

    private bool TryPatchFrozenToolPair(ContentBinding previous, ContentBinding current)
    {
        if (previous.ElementId != current.ElementId ||
            previous.ToolSnapshot is not { Payloads.Length: 1 } beforeSnapshot ||
            current.ToolSnapshot is not { Payloads.Length: 1 } afterSnapshot ||
            beforeSnapshot.Placement != afterSnapshot.Placement ||
            previous.FrozenPair is not { } before || current.FrozenPair is not { } after ||
            before.Call.CallId != after.Call.CallId ||
            before.Call.InformationalOnly != after.Call.InformationalOnly ||
            (before.Result is null) != (after.Result is null))
            return false;

        if (!ReferenceEquals(before.Call, after.Call))
            this.sink.PatchToolContent(ChatOutputLazyToolBody.RetainDisclosedCapture(ChatOutputHtmlRenderer.PrepareToolCallPatch(
                current.ElementId, NextRevision(current.ElementId + "-call"), after.Call,
                before.Call.Name != after.Call.Name), before.Call, after.Call));
        if (after.Result is { } result && !ReferenceEquals(before.Result, result))
            this.sink.PatchToolContent(ChatOutputLazyToolBody.RetainDisclosedCapture(ChatOutputHtmlRenderer.PrepareToolResultPatch(
                current.ElementId, NextRevision(current.ElementId + "-result"), result), before.Result!, result));
        return true;

        long NextRevision(string path)
        {
            var revision = this.toolPayloadRevisions.TryGetValue(path, out var value) ? checked(value + 1) : 1;
            this.toolPayloadRevisions[path] = revision;
            return revision;
        }

    }

    private (string Contents, string Post)? displayHistoryTargets;

    internal void SetDisplayHistoryTargets(string contents, string post)
        => this.displayHistoryTargets = (contents, post);
}

/// <summary>
/// Renders the tool calls of one assistant invocation as a single collapsible
/// <c>details</c> element. Children are <see cref="ChatMessageHtmlModel"/> instances whose HTML
/// is placed intact inside the expanded body (so later per-content diffs can still target their
/// child ids). The summary line lists the distinct tool names across all members (in first-seen
/// encounter order across the members' <see cref="FunctionCallContent"/> items) and the total
/// call count. The group id is derived from the first member's source index and never changes
/// for the life of the group.
/// </summary>
internal sealed partial class ToolCallGroupHtmlModel
{
    private readonly IChatOutputHtmlSink sink;
    private readonly List<ChatMessageHtmlModel> members = [];
    private bool isRunning;
    private readonly OrderedToolNames toolNames = new();
    private readonly Dictionary<ChatMessageHtmlModel, List<long>> namePositionsByMember = [];
    private long nextNameOrder;
    private int callCount;
    private string? lastSummary;
    private readonly bool expandedOnPromotion;

    public ToolCallGroupHtmlModel(int firstHistoryIndex, string groupId, IChatOutputHtmlSink sink,
        ChatMessageHtmlModel firstMember, bool isRunning = false, bool expandedOnPromotion = false)
    {
        this.FirstHistoryIndex = firstHistoryIndex;
        this.GroupId = groupId;
        this.sink = sink;
        this.isRunning = isRunning;
        this.expandedOnPromotion = expandedOnPromotion;
        this.AddMember(firstMember);
    }

    /// <summary>The source index of the first (top-level) member the group replaced.</summary>
    public int FirstHistoryIndex { get; }

    public string GroupId { get; }
    internal bool CanAppendNarrationTail(ChatMessageHtmlModel model) => ReferenceEquals(this.members[^1], model);

    /// <summary>Grouped runs omit redundant assistant role chrome; inspect and usage
    /// actions remain accessible from the group contents.</summary>
    public bool SuppressRoleHeader { get; private set; } = true;

    internal void SetSuppressRoleHeader(bool value, bool emit)
    {
        if (this.SuppressRoleHeader == value)
        {
            return;
        }

        this.SuppressRoleHeader = value;
        if (emit)
        {
            this.sink.UpdateContent(
                ChatOutputHtmlRenderer.HeaderId(this.GroupId),
                ChatOutputUpdateLocation.Replace,
                ChatOutputHtmlRenderer.RenderHeader(this.GroupId, "assistant", this.members[0].Source.Timestamp, value));
        }
    }

    /// <summary>The distinct tool names in the group, in first-seen (encounter) order across all
    /// members' <see cref="FunctionCallContent"/> items.</summary>
    public IReadOnlyList<string> DistinctToolNames => this.displayHistoryNames?.Invoke() ?? this.toolNames.Names;
    internal long NameRepairVisits => this.toolNames.RepairVisits;

    /// <summary>Total number of <see cref="FunctionCallContent"/> items across all members.</summary>
    public int CallCount => this.displayHistoryAggregate?.Invoke().Count ?? this.callCount;

    private readonly Dictionary<ChatMessageHtmlModel, List<(string Name, bool Pending)>> pendingByMember = [];
    private readonly Dictionary<ChatMessageHtmlModel, Dictionary<string, HashSet<int>>> pendingPositionsByMember = [];
    private readonly LinkedList<string> pendingNames = [];
    private readonly Dictionary<string, (int Count, LinkedListNode<string> Node)> pendingCounts = new(StringComparer.Ordinal);
    internal long PendingMetadataVisits { get; private set; }
    internal IReadOnlyList<string> PendingToolNames => this.isRunning ? this.pendingNames.ToArray() : [];
    private IReadOnlyList<string> PendingToolNamePreview => [];

    private static IReadOnlyList<string> Preview(IEnumerable<string> names, int count)
    {
        var preview = names.Take(16).ToList();
        if (count > preview.Count) preview.Add($"+{count - preview.Count} more (inspect calls)");
        return preview;
    }

    private void UpdatePending(ChatMessageHtmlModel model)
    {
        if (!this.isRunning) return;
        if (!this.pendingByMember.TryGetValue(model, out var previous))
            this.pendingByMember[model] = previous = [];
        Dictionary<string, HashSet<int>>? positions = null;
        if (model.OwnsFrozenContents)
            this.pendingPositionsByMember[model] = positions = new(StringComparer.Ordinal);
        var index = 0;
        foreach (var call in model.GroupedCalls)
        {
            this.PendingMetadataVisits++;
            if (positions is not null && call.CallId is { } callId)
            {
                if (!positions.TryGetValue(callId, out var indices)) positions[callId] = indices = [];
                indices.Add(index);
            }
            var name = call.Name ?? "";
            var pending = !model.HasResultForCall(call.CallId);
            if (index < previous.Count && previous[index] == (name, pending)) { index++; continue; }
            if (index < previous.Count && previous[index].Pending) this.RemovePending(previous[index].Name);
            if (index < previous.Count) previous[index] = (name, pending);
            else previous.Add((name, pending));
            index++;
            if (pending) this.AddPending(name);
        }
        for (var oldIndex = index; oldIndex < previous.Count; oldIndex++)
            if (previous[oldIndex].Pending) this.RemovePending(previous[oldIndex].Name);
        previous.RemoveRange(index, previous.Count - index);
    }

    private void RemovePending(string name)
    {
        var state = this.pendingCounts[name];
        if (state.Count == 1) { this.pendingNames.Remove(state.Node); this.pendingCounts.Remove(name); }
        else this.pendingCounts[name] = (state.Count - 1, state.Node);
    }

    private void AddPending(string name)
    {
        if (this.pendingCounts.TryGetValue(name, out var state))
            this.pendingCounts[name] = (state.Count + 1, state.Node);
        else this.pendingCounts.Add(name, (1, this.pendingNames.AddLast(name)));
    }

    internal void AppendOwnedCalls(ChatMessageHtmlModel model, IReadOnlyList<RunningContentDelta> changes,
        IEnumerable<string>? changedResultClaims = null)
    {
        foreach (var change in changes)
        {
            if (change.OwnedValue is not FunctionCallContent call) continue;
            this.callCount++;
            var name = call.Name ?? "";
            var order = this.nextNameOrder++;
            this.namePositionsByMember[model].Add(order);
            this.toolNames.Add(order, name);
            if (!this.isRunning) continue;
            this.PendingMetadataVisits++;
            var previous = this.pendingByMember[model];
            var positions = this.pendingPositionsByMember[model];
            if (call.CallId is { } callId)
            {
                if (!positions.TryGetValue(callId, out var indices)) positions[callId] = indices = [];
                indices.Add(previous.Count);
            }
            var pending = !model.HasResultForCall(call.CallId);
            previous.Add((name, pending));
            if (pending) this.AddPending(name);
        }
        if (this.isRunning && changedResultClaims is not null)
            this.RefreshOwnedInlineResultState(model, changedResultClaims);
        this.EmitSummaryUpdate();
    }

    internal void RenameOwnedCall(ChatMessageHtmlModel model, int ordinal, string oldName, string newName)
    {
        this.toolNames.Rename(this.namePositionsByMember[model][ordinal], newName);
        if (this.isRunning)
        {
            var previous = this.pendingByMember[model];
            var pending = previous[ordinal].Pending;
            previous[ordinal] = (newName, pending);
            if (pending)
            {
                this.RemovePending(oldName);
                this.AddPending(newName);
            }
            this.ReorderPendingName(oldName);
            this.ReorderPendingName(newName);
        }
        this.EmitSummaryUpdate();
    }

    private void ReorderPendingName(string name)
    {
        if (!this.pendingCounts.TryGetValue(name, out var state)) return;
        if (this.pendingCounts.Count == 1) return;
        var previous = this.toolNames.PreviousNames(name).FirstOrDefault(candidate => this.pendingCounts.ContainsKey(candidate));
        this.pendingNames.Remove(state.Node);
        if (previous is null) this.pendingNames.AddFirst(state.Node);
        else this.pendingNames.AddAfter(this.pendingCounts[previous].Node, state.Node);
    }

    internal void RefreshSupplementalResults(
        IEnumerable<(ChatMessageHtmlModel Model, List<FunctionResultContent> Results)> changed)
    {
        foreach (var (model, results) in changed)
        {
            if (!model.OwnsFrozenContents)
            {
                this.UpdatePending(model);
                continue;
            }
            if (!this.isRunning) continue;
            var positions = this.pendingPositionsByMember[model];
            var previous = this.pendingByMember[model];
            foreach (var result in results)
            {
                if (result.CallId is not { } callId || !positions.TryGetValue(callId, out var indices)) continue;
                foreach (var index in indices)
                {
                    this.PendingMetadataVisits++;
                    if (!previous[index].Pending) continue;
                    this.RemovePending(previous[index].Name);
                    previous[index] = (previous[index].Name, false);
                }
            }
        }
        this.EmitSummaryUpdate();
    }

    internal void RefreshOwnedInlineResults(ChatMessageHtmlModel model, IEnumerable<string> callIds)
    {
        if (!this.isRunning) return;
        this.RefreshOwnedInlineResultState(model, callIds);
        this.EmitSummaryUpdate();
    }

    private void RefreshOwnedInlineResultState(ChatMessageHtmlModel model, IEnumerable<string> callIds)
    {
        var positions = this.pendingPositionsByMember[model];
        var previous = this.pendingByMember[model];
        foreach (var callId in callIds.Distinct(StringComparer.Ordinal))
        {
            if (!positions.TryGetValue(callId, out var indices)) continue;
            var pending = !model.HasResultForCall(callId);
            foreach (var index in indices)
            {
                this.PendingMetadataVisits++;
                var old = previous[index];
                if (old.Pending == pending) continue;
                previous[index] = (old.Name, pending);
                if (pending)
                {
                    this.AddPending(old.Name);
                    this.ReorderPendingName(old.Name);
                }
                else this.RemovePending(old.Name);
            }
        }
    }

    /// <summary>
    /// Builds the complete group element for DOM insertion, with <paramref name="firstMessageHtml"/>
    /// (or the concatenated member HTML) pre-placed inside the body container.
    /// The group owns the single <c>&lt;div class="chat-message assistant"&gt;</c> frame and header
    /// so grouped members contribute only their binding HTML (issue #1225).
    /// </summary>
    public string BuildHtml(string firstMessageHtml, string? postGroupHtml = null)
    {
        this.lastSummary = this.RenderSummary();
        var display = this.displayHistoryAggregate?.Invoke();
        return ChatOutputHtmlRenderer.RenderToolCallGroup(
            this.GroupId,
            display?.Names ?? this.toolNames.Preview,
            this.CallCount,
            firstMessageHtml,
            display is not null ? display.Timestamp : this.members[0].Source.Timestamp,
            postGroupHtml ?? this.members[0].BuildGroupedMemberPostGroupHtml(),
            this.SuppressRoleHeader,
            this.PendingToolNamePreview,
            display is not null ? display.AssistantRunId : this.members[0].Source.AssistantRunId,
            this.expandedOnPromotion,
            retained: this.members[0].CanRetainGroupMembership || this.expandedOnPromotion ||
                this.members[0].Source.AssistantRunId is not null,
            segmentOwner: this.contiguousOwner);
    }

    private string? contiguousOwner;
    internal void SetContiguousOwner(string owner, bool emit)
    {
        if (this.contiguousOwner == owner) return;
        this.contiguousOwner = owner;
        if (emit) this.sink.UpdateContent(this.GroupId, ChatOutputUpdateLocation.ToolSegmentOwner, owner);
    }

    /// <summary>Appends <paramref name="model"/> to the group body in the DOM and updates the summary badge.</summary>
    public void AppendItem(ChatMessageHtmlModel model)
    {
        this.AddMember(model);

        var groupedMemberHtml = model.BuildGroupedMemberHtml();
        if (!string.IsNullOrEmpty(groupedMemberHtml))
        {
            this.sink.UpdateContent(
                ChatOutputHtmlRenderer.ToolGroupBodyId(this.GroupId),
                ChatOutputUpdateLocation.Append,
                groupedMemberHtml);
        }

        var postGroupHtml = model.BuildGroupedMemberPostGroupHtml();
        if (!string.IsNullOrEmpty(postGroupHtml))
        {
            this.sink.UpdateContent(
                ChatOutputHtmlRenderer.ContentsContainerId(this.GroupId),
                ChatOutputUpdateLocation.Append,
                postGroupHtml);
        }
        model.IsInserted = true;

        this.EmitSummaryUpdate();
    }

    /// <summary>
    /// Updates group state (call count, tool names) without emitting any sink operations.
    /// Used by render-plan/chunk generation and run rebuilds, where the group HTML is produced
    /// as one blob rather than by incremental DOM operations.
    /// </summary>
    internal void AppendItemStateOnly(ChatMessageHtmlModel model)
    {
        this.AddMember(model);
    }

    private void AddMember(ChatMessageHtmlModel model)
    {
        model.SetRetainedGroupTargets(ChatOutputHtmlRenderer.ToolGroupBodyId(this.GroupId),
            ChatOutputHtmlRenderer.ContentsContainerId(this.GroupId));
        this.members.Add(model);
        this.namePositionsByMember[model] = [];
        foreach (var call in model.GroupedCalls)
        {
            this.callCount++;
            var name = call.Name ?? string.Empty;
            var order = this.nextNameOrder++;
            this.namePositionsByMember[model].Add(order);
            this.toolNames.Add(order, name);
        }
        this.UpdatePending(model);
    }

    /// <summary>
    /// Re-emits the group summary from the current member set. Called after a grouped member's
    /// tool-call composition changes during streaming so that the outer <c>tools (…)</c> label
    /// reflects the current set of tool names and total call count (issue #1123).
    /// </summary>
    public void RefreshSummary(ChatMessageHtmlModel changed)
        => this.RefreshSummary([changed]);

    internal void RefreshSummary(IEnumerable<ChatMessageHtmlModel> changed)
    {
        foreach (var model in changed) this.UpdatePending(model);
        this.EmitSummaryUpdate();
    }

    private void EmitSummaryUpdate()
    {
        if (this.updatingDisplayWindow) return;
        if (!AgentChatProjectionBatch.TryCapture(this, true, _ => this.PublishSummaryUpdate()))
            this.PublishSummaryUpdate();
    }

    private void PublishSummaryUpdate()
    {
        if (this.retired || this.members.Count == 0) return;
        var summary = this.RenderSummary();
        if (summary == this.lastSummary) return;
        this.lastSummary = summary;
        this.sink.UpdateContent(
            ChatOutputHtmlRenderer.ToolGroupSummaryId(this.GroupId),
            ChatOutputUpdateLocation.Replace,
            summary);
    }

    private string RenderSummary() => ChatOutputHtmlRenderer.RenderToolCallGroupSummary(
        this.GroupId, this.displayHistoryAggregate?.Invoke().Names ?? this.toolNames.Preview,
        this.CallCount, this.PendingToolNamePreview);
}

/// <summary>
/// Discriminated render target for <see cref="ChatMessageHtmlTransformer"/> and the history render
/// plan. Each source item maps to a model plus an optional group; the group is set when the item
/// belongs to a tool-call run. <see cref="HasDomElement"/> is false for slots that render no DOM
/// element of their own (suppressed diagnostics and result-only messages injected into a call).
/// </summary>
internal sealed class RenderSlot
{
    internal ContiguousToolContext ContiguousAfter;
    internal string? SourceOwnerId { get; set; }
    internal MessageOccurrence? SourceMessageOccurrence { get; set; }
    internal bool IsAdoptedIntoHistory { get; set; }
    internal RenderSlot? PreviousDomAfter { get; set; }
    internal RenderSlot? GroupingAnchorAfter { get; set; }
    internal int VisibleBarrierAfter { get; set; } = -1;
    public RenderSlot(ChatMessageHtmlModel model)
    {
        this.Model = model;
        foreach (var call in model.Source.Contents.OfType<FunctionCallContent>())
            if (call.CallId is { } callId)
                this.RegisteredCallIds.Add(callId);
    }

    public ChatMessageHtmlModel Model { get; }

    internal HashSet<string> RegisteredCallIds { get; } = new(StringComparer.Ordinal);

    internal string? RoleAfter { get; set; }

    internal ToolCallGroupHtmlModel? HeaderGroupAfter { get; set; }

    /// <summary>Non-null when this item has been merged into a tool-call group.</summary>
    public ToolCallGroupHtmlModel? Group { get; set; }

    /// <summary>
    /// True when this slot owns (or will own) a DOM element — either top-level or nested inside a
    /// group body. False for suppressed diagnostics and result-only messages whose results were
    /// injected into matched call models.
    /// </summary>
    public bool HasDomElement { get; set; } = true;

    /// <summary>True only for the first rendered member that a group replaced at the top level.</summary>
    public bool IsTopLevelFirstGroupMember { get; set; }
}

/// <summary>
/// Transforms a chat-message source collection into <see cref="ChatMessageHtmlModel"/> instances,
/// emitting insertion/removal operations against a parent container in the DOM. Element ids are
/// produced by the injected <c>elementIdForSourceIndex</c>; tool-call group ids by
/// <c>groupIdForSourceIndex</c>. Call-id lookup uses the shared, model-level map so tool results
/// can match calls across chunks, phases, and running items.
/// </summary>
internal sealed partial class ChatMessageHtmlTransformer : CollectionTransformer<AgentChatHistoryItem, RenderSlot>
{
    private sealed record ProjectionChange(NotifyCollectionChangedEventArgs Notification, RunningMessageDelta? Owned,
        RunningMessageTokens[]? Baseline = null);

    private enum StructuralCategory
    {
        ToolCallOnly,
        ResultOnly,
        Normal,
    }

    private sealed record SupplementalResultPlan(
        Dictionary<RenderSlot, Dictionary<string, FunctionResultContent>> ResultsByOwner,
        int FirstChangedResultIndex,
        Dictionary<int, List<(RenderSlot MatchedSlot, FunctionResultContent Result)>> MatchesByResult);

    private readonly IChatOutputHtmlSink sink;
    private readonly Func<bool> isReasoningVisible;
    private readonly string containerPath;
    private readonly Func<int, string> elementIdForSourceIndex;
    private readonly Func<int, string> groupIdForSourceIndex;
    private readonly Dictionary<string, RenderSlot> sharedSlotByCallId;
    private readonly IToolVisualizerFactory? toolFactory;
    private readonly IAgentStatusSink? statusSink;
    private readonly Func<string, string?>? resolveSubAgentId;
    private readonly bool isRunning;
    private readonly bool ownsFrozenContents;
    private readonly Func<string?, bool>? isRunActive;
    private readonly string? sourceOwnerId;
    private readonly HashSet<string> suppressedRunIds = new(StringComparer.Ordinal);
    private int nextCreateIndex;
    private RunningMessageDelta? applyingOwnedChange;
    private Dictionary<(int Index, AgentChatHistoryItem Item), RunningMessageTokens>? applyingBaselines;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<AgentChatHistoryItem, Queue<RunningMessageTokens>> creationTokens = new();
    private bool deferReplacementRepair;
    private int replacementRepairStart = int.MaxValue;
    private readonly Dictionary<RenderSlot, int> positions = [];
    private readonly Dictionary<ChatMessageHtmlModel, RenderSlot> slotsByModel = [];
    internal long AppendMetadataVisits { get; private set; }

    private void CacheSlot(int index)
    {
        this.AppendMetadataVisits++;
        var slot = this.Target[index];
        var previous = index > 0 ? this.Target[index - 1] : null;
        slot.PreviousDomAfter = slot.HasDomElement ? slot : previous?.PreviousDomAfter;
        slot.VisibleBarrierAfter = slot.HasDomElement && !slot.Model.IsToolCallOnly
            ? index : previous?.VisibleBarrierAfter ?? -1;
        var anchor = previous?.GroupingAnchorAfter;
        var item = slot.Model.Source;
        slot.GroupingAnchorAfter = IsGroupingTransparent(slot) &&
            item.Role != ChatRole.User && item.Role != ChatRole.System &&
            (item.Role == ChatRole.Assistant && item.AssistantRunId is null ||
             anchor is not null && anchor.Model.Source.AssistantRunId == item.AssistantRunId)
            ? anchor : slot;
    }

    private void RefreshIndexes()
    {
        this.positions.Clear();
        this.slotsByModel.Clear();
        for (var index = 0; index < this.Target.Count; index++)
        {
            this.positions.Add(this.Target[index], index);
            this.slotsByModel.Add(this.Target[index].Model, this.Target[index]);
            this.CacheSlot(index);
        }
        this.RefreshOwnershipPositions();
    }

    internal long CallIndexRemovalVisits { get; private set; }

    internal long HeaderReconciliationVisits { get; private set; }

    public ChatMessageHtmlTransformer(
        IReadOnlyList<AgentChatHistoryItem> source,
        List<RenderSlot> target,
        IChatOutputHtmlSink sink,
        Func<bool> isReasoningVisible,
        string containerPath,
        Func<int, string> elementIdForSourceIndex,
        Func<int, string> groupIdForSourceIndex,
        Dictionary<string, RenderSlot> sharedSlotByCallId,
        IToolVisualizerFactory? toolFactory = null,
        IAgentStatusSink? statusSink = null,
        Func<string, string?>? resolveSubAgentId = null,
        int preloadedCount = 0,
        IReadOnlyList<NotifyCollectionChangedEventArgs>? bufferedEvents = null,
        bool isRunning = false,
        Func<string?, bool>? isRunActive = null,
        IReadOnlySet<string>? suppressedAtLoad = null,
        bool ownsFrozenContents = false,
        string? sourceOwnerId = null)
        : base(source, target)
    {
        ArgumentNullException.ThrowIfNull(elementIdForSourceIndex);
        ArgumentNullException.ThrowIfNull(groupIdForSourceIndex);
        ArgumentNullException.ThrowIfNull(sharedSlotByCallId);
        this.sink = sink;
        this.isReasoningVisible = isReasoningVisible;
        this.containerPath = containerPath;
        this.elementIdForSourceIndex = elementIdForSourceIndex;
        this.groupIdForSourceIndex = groupIdForSourceIndex;
        this.sharedSlotByCallId = sharedSlotByCallId;
        this.toolFactory = toolFactory;
        this.statusSink = statusSink;
        this.resolveSubAgentId = resolveSubAgentId;
        this.isRunning = isRunning;
        this.ownsFrozenContents = ownsFrozenContents;
        this.sourceOwnerId = sourceOwnerId;
        this.isRunActive = isRunActive;
        this.nextCreateIndex = preloadedCount;
        this.RefreshIndexes();
        foreach (var slot in target)
        {
            if (slot.Model.Source.AssistantRunId is { } id &&
                (isRunActive?.Invoke(id) == true || suppressedAtLoad?.Contains(id) == true))
            {
                this.suppressedRunIds.Add(id);
            }
        }
        if (target.Count > 0)
            this.ReconcileRoleHeaders();

        // Preloaded slots (from the Phase B render plan) are already in `target` and in the DOM.
        // When the buffered events captured during loading are supplied, replaying them applies
        // every mutation (tail adds, mid-list inserts, replaces, removes, moves) exactly once,
        // since the buffer is precisely the delta between the snapshot and the current source.
        // Without a buffer, only items appended after the snapshot are created and inserted.
        if (bufferedEvents is not null)
        {
            using var transaction = AgentChatProjectionBatch.Begin();
            foreach (var bufferedEvent in bufferedEvents)
            {
                this.ApplySourceEvent(bufferedEvent);
            }
        }
        else
        {
            for (var index = this.Target.Count; index < source.Count; index++)
            {
                var slot = this.CreateCurrentSource(index);
                this.Target.Add(slot);
                this.OnInsert(index, slot);
            }
        }
    }

    protected override RenderSlot Create(AgentChatHistoryItem sourceItem)
        => this.CreateCapturedModel(sourceItem, null);

    private RenderSlot CreateCurrentSource(int sourceIndex)
    {
        // DOM allocation never rewinds after removal; it is not the source's token address.
        var sourceItem = this.Source[sourceIndex];
        var tokens = this.ownsFrozenContents && this.Source is AgentChatMessageCollection messages
            ? messages.CaptureTokens(sourceIndex, 1)[0] : null;
        this.creationTokens.Remove(sourceItem);
        return this.CreateCapturedModel(sourceItem, tokens?.Contents, tokens?.Message);
    }

    private RenderSlot CreateCapturedModel(AgentChatHistoryItem sourceItem, IReadOnlyList<ContentOccurrence>? occurrences,
        MessageOccurrence? message = null)
    {
        var index = this.nextCreateIndex++;
        if (occurrences is null && this.creationTokens.TryGetValue(sourceItem, out var captured))
        {
            var tokens = captured.Dequeue();
            occurrences = tokens.Contents;
            message = tokens.Message;
            if (captured.Count == 0) this.creationTokens.Remove(sourceItem);
        }
        var slot = new RenderSlot(new ChatMessageHtmlModel(
            index,
            this.elementIdForSourceIndex(index),
            sourceItem,
            this.isReasoningVisible,
            this.sink,
            this.toolFactory,
            this.statusSink,
            this.resolveSubAgentId,
            ownsFrozenContents: this.ownsFrozenContents,
            contentOccurrences: occurrences))
        { SourceMessageOccurrence = message, SourceOwnerId = this.sourceOwnerId };
        if (message is { } occurrence) this.messageSlotsByOccurrence[occurrence] = slot;
        return slot;
    }

    protected override bool DeferSourceChange(NotifyCollectionChangedEventArgs change)
    {
        var owned = (this.Source as AgentChatMessageCollection)?.ApplyingChange;
        // A later operation in this batch may already replace the appended message before Create.
        var appended = this.ownsFrozenContents && change.Action == NotifyCollectionChangedAction.Add &&
            this.Source is AgentChatMessageCollection messages && change.NewItems is { } items
                ? messages.CaptureTokens(change.NewStartingIndex, items.Count) : null;
        if (appended is not null)
            for (var index = 0; index < appended.Length; index++)
                this.creationTokens.GetValue((AgentChatHistoryItem)change.NewItems![index]!, _ => new())
                    .Enqueue(appended[index]);
        if (this.ownsFrozenContents && change.Action == NotifyCollectionChangedAction.Reset &&
            this.Source is AgentChatMessageCollection reset)
        {
            var tokens = reset.CaptureTokens(0, reset.Count);
            for (var index = 0; index < tokens.Length; index++)
                this.creationTokens.GetValue(reset[index], _ => new()).Enqueue(tokens[index]);
        }
        // Full snapshot compatibility already pays input-size capture cost. Carry its actual
        // tokens at notification time rather than downgrading live bindings or guessing positions.
        var baseline = this.ownsFrozenContents && this.Source is AgentChatMessageCollection snapshot &&
            change.Action == NotifyCollectionChangedAction.Replace && change.NewItems is { } replaced &&
            owned is not { IsContentDelta: true } && (owned?.Contents.Count ?? 0) == 0
                ? snapshot.CaptureTokens(change.NewStartingIndex, replaced.Count) : null;
        var captured = new ProjectionChange(change, owned, baseline);
        if (!AgentChatProjectionBatch.TryCapture(this, captured, this.ApplyProjectionChanges))
            this.ApplyProjectionChanges([captured]);
        return true;
    }

    private void ApplyProjectionChanges(IReadOnlyList<ProjectionChange> changes)
    {
        if (this.IsDisposed) return;
        using var transaction = AgentChatProjectionBatch.Begin();
        var baselines = new Dictionary<(int, AgentChatHistoryItem), RunningMessageTokens>();
        foreach (var change in changes)
            if (change.Baseline is { } tokens)
                for (var index = 0; index < tokens.Length; index++)
                    baselines[(change.Notification.NewStartingIndex + index,
                        (AgentChatHistoryItem)change.Notification.NewItems![index]!)] = tokens[index];
        this.applyingBaselines = baselines;
        try
        {
            if (changes.All(change => change.Owned is null))
            {
                this.ApplyChanges(changes.Select(change => change.Notification).ToArray());
                return;
            }
            if (changes.All(change => change.Owned is null or { IsContentDelta: false, Contents.Count: 0 }) &&
                this.TryReplayRetainedOwnedSnapshot(changes.Select(change => change.Notification).ToArray()))
                return;
            // Captured notification values, not the already-advanced source, define mixed fences.
            foreach (var change in changes)
            {
                this.applyingOwnedChange = change.Owned;
                try
                {
                    if (change.Owned is null || !this.TryApplyOwnedChange(change.Notification, change.Owned))
                        this.ApplySourceChange(change.Notification);
                }
                finally { this.applyingOwnedChange = null; }
            }
        }
        finally { this.applyingBaselines = null; }
    }

    private bool TryApplyOwnedChange(NotifyCollectionChangedEventArgs notification, RunningMessageDelta change)
    {
        if (notification.Action != NotifyCollectionChangedAction.Replace || notification.NewItems?.Count != 1)
            return false;
        var index = notification.NewStartingIndex;
        var slot = this.Target[index];
        var incoming = (AgentChatHistoryItem)notification.NewItems[0]!;
        if (this.isRunning && slot.IsAdoptedIntoHistory) return true;
        if (slot.Model.TryApplyUnchangedOwnedMetadata(incoming, change)) return true;
        if (slot.Model.NeedsGroupedResultPartitionPreview(change))
        {
            var occurrences = slot.Model.PrepareOwnedContentReplacement(change);
            if (!slot.Model.CanRetainGroupedTail(incoming, occurrences, out _))
                return this.TryApplyOwnedStructuralReplacement(index, slot, incoming, occurrences);
        }
        if (slot.Model.HasOwnedCallCorrelation(change)) this.EnsureOwnershipLedger();
        if (slot.Model.TryPatchOwnedCalls(incoming, change, out var correlatedIds,
            slot.Group is { } callGroup ? ChatOutputHtmlRenderer.ContentsContainerId(callGroup.GroupId) : null,
            (ordinal, oldName, newName) => slot.Group?.RenameOwnedCall(slot.Model, ordinal, oldName, newName),
            (ordinal, oldId, callId) => slot.Group?.ReindexOwnedCallCorrelation(slot.Model, ordinal, oldId, callId)))
        {
            if (correlatedIds.Count != 0)
            {
                this.ReindexOwnedCallSlot(slot, correlatedIds);
                this.RepairOwnedCallResultOwners(index, correlatedIds);
                slot.Group?.RefreshOwnedInlineResults(slot.Model, correlatedIds);
                this.RepairOwnedContentBoundary(index, mayRemoveBarrier: true);
            }
            return true;
        }
        if (slot.HasDomElement && slot.Model.TryApplyOwnedInlineResults(incoming, change, out var changedInlineIds))
        {
            slot.Group?.RefreshOwnedInlineResults(slot.Model, changedInlineIds);
            this.RepairOwnedContentBoundary(index, mayRemoveBarrier: true);
            return true;
        }
        if (slot.HasDomElement && slot.Model.TryApplyOwnedResultCorrections(incoming, change,
            slot.Group is { } resultGroup ? ChatOutputHtmlRenderer.ContentsContainerId(resultGroup.GroupId) : null,
            out var correctedIds))
        {
            slot.Group?.RefreshOwnedInlineResults(slot.Model, correctedIds);
            this.RepairOwnedContentBoundary(index, mayRemoveBarrier: true);
            return true;
        }
        if (slot.Group is { } inlineGroup && inlineGroup.CanAppendNarrationTail(slot.Model) &&
            slot.Model.TryAppendOwnedFlatResults(incoming, change, out var appendedInlineId))
        {
            inlineGroup.RefreshOwnedInlineResults(slot.Model, [appendedInlineId]);
            this.RepairOwnedContentBoundary(index);
            return true;
        }
        if (slot.HasDomElement && slot.Group is { } tailGroup && tailGroup.CanAppendNarrationTail(slot.Model) &&
            slot.Model.TryAppendOwnedGroupTail(incoming, change,
                ChatOutputHtmlRenderer.ContentsContainerId(tailGroup.GroupId),
                ChatOutputHtmlRenderer.ToolGroupBodyId(tailGroup.GroupId)))
        {
            foreach (var content in change.Contents)
                if (content.OwnedValue is FunctionCallContent { CallId: { } callId })
                {
                    slot.RegisteredCallIds.Add(callId);
                    this.sharedSlotByCallId[callId] = slot;
                    this.IndexCallOwner(callId, slot);
                }
            this.RepairOwnedContentBoundary(index);
            return true;
        }
        if (slot.Group is { } group && slot.Model.TryAppendOwnedCalls(incoming, change,
            ChatOutputHtmlRenderer.ToolGroupBodyId(group.GroupId), out var appendedResultClaims))
        {
            foreach (var content in change.Contents)
                if (content.OwnedValue is FunctionCallContent { CallId: { } callId })
                {
                    slot.RegisteredCallIds.Add(callId);
                    this.sharedSlotByCallId[callId] = slot;
                    this.IndexCallOwner(callId, slot);
                }
            group.AppendOwnedCalls(slot.Model, change.Contents, appendedResultClaims);
            return true;
        }
        if (slot.HasDomElement && slot.Group is null && slot.Model.TryAppendOwnedSegmentCalls(incoming, change))
        {
            foreach (var content in change.Contents)
                if (content.OwnedValue is FunctionCallContent { CallId: { } callId })
                {
                    slot.RegisteredCallIds.Add(callId);
                    this.sharedSlotByCallId[callId] = slot;
                    this.IndexCallOwner(callId, slot);
                }
            if (change.Contents.Any(content => content.OwnedValue is TextContent))
                this.RepairOwnedContentBoundary(index);
            return true;
        }
        if (index == this.Target.Count - 1 && !slot.HasDomElement && slot.Model.ProducesNoVisibleContent &&
            this.isRunActive?.Invoke(incoming.AssistantRunId) != true &&
            slot.Model.Source.Role == incoming.Role && slot.Model.Source.AssistantRunId == incoming.AssistantRunId &&
            this.Categorize(incoming) == StructuralCategory.ToolCallOnly)
        {
            slot.Model.UpdateForReplacement(incoming, hasDomElement: false, ownedChange: change);
            this.AddCallIdsToIndex(incoming, slot);
            this.ClassifyAndInsert(index, slot);
            this.ReconcileRoleHeaders(index);
            return true;
        }
        if (this.TryApplyOwnedStructuralChange(index, slot, incoming, change)) return true;
        return false;
    }

    private void RepairOwnedContentBoundary(int start, bool mayRemoveBarrier = false)
    {
        this.ReconcileContiguousTools(start, stopAfterConvergence: true);
        if (!mayRemoveBarrier && this.Target[start].VisibleBarrierAfter == start) return;
        for (var index = start; index < this.Target.Count; index++)
        {
            var slot = this.Target[index];
            var previous = (slot.PreviousDomAfter, slot.VisibleBarrierAfter, slot.GroupingAnchorAfter);
            this.CacheSlot(index);
            if (previous == (slot.PreviousDomAfter, slot.VisibleBarrierAfter, slot.GroupingAnchorAfter)) break;
        }
    }

    private void ApplyChanges(IReadOnlyList<NotifyCollectionChangedEventArgs> changes)
    {
        if (this.IsDisposed) return;
        if (this.TryReplayRetainedOwnedSnapshot(changes)) return;
        if (this.isRunning && this.Source.Count == 0 &&
            (this.HistoryOwnedGroups.Count != 0 || this.Target.Any(slot => slot.IsAdoptedIntoHistory)))
        {
            this.ResetTarget();
            return;
        }
        if (this.isRunning && this.Target.Any(slot => slot.IsAdoptedIntoHistory) &&
            changes.All(change => change.Action is NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Add))
        {
            foreach (var change in changes) this.ApplySourceChange(change);
            return;
        }
        var count = this.Target.Count;
        var tailOnly = true;
        foreach (var change in changes)
        {
            if (change.Action != NotifyCollectionChangedAction.Add || change.NewStartingIndex != count)
            {
                tailOnly = false;
                break;
            }
            count += change.NewItems!.Count;
        }
        if (tailOnly || changes.Count == 1 &&
            (changes[0].Action == NotifyCollectionChangedAction.Replace && changes[0].NewItems!.Count == 1 ||
             changes[0].Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Move))
        {
            foreach (var change in changes) this.ApplySourceChange(change);
            return;
        }

        // Match all surviving occurrences before assigning replacement slots. Reserving them
        // first avoids stealing a slot from an unchanged suffix or a reordered duplicate.
        var identity = (this.Source as AgentChatMessageCollection)?.ItemIdentity;
        object Key(AgentChatHistoryItem item) => identity?.Invoke(item) ?? item;
        var old = this.Target.ToArray();
        var occurrences = new Dictionary<object, Queue<RenderSlot>>(ReferenceEqualityComparer.Instance);
        var exact = new Dictionary<AgentChatHistoryItem, Queue<RenderSlot>>(ReferenceEqualityComparer.Instance);
        foreach (var slot in old)
        {
            this.AppendMetadataVisits++;
            var key = Key(slot.Model.Source);
            if (!occurrences.TryGetValue(key, out var queue)) occurrences.Add(key, queue = new());
            queue.Enqueue(slot);
            if (!exact.TryGetValue(slot.Model.Source, out var same)) exact.Add(slot.Model.Source, same = new());
            same.Enqueue(slot);
        }
        var selected = new RenderSlot?[this.Source.Count];
        var reserved = new HashSet<RenderSlot>();
        for (var index = 0; index < selected.Length; index++)
        {
            this.AppendMetadataVisits++;
            if (exact.TryGetValue(this.Source[index], out var queue) && queue.TryDequeue(out var slot))
            {
                selected[index] = slot;
                reserved.Add(slot);
            }
        }
        for (var index = 0; index < selected.Length; index++)
        {
            this.AppendMetadataVisits++;
            if (selected[index] is not null) continue;
            if (occurrences.TryGetValue(Key(this.Source[index]), out var queue))
            {
                while (queue.TryDequeue(out var slot))
                {
                    if (!reserved.Add(slot)) continue;
                    selected[index] = slot;
                    break;
                }
            }
        }
        if (selected.Length == old.Length &&
            changes.All(change => change.Action == NotifyCollectionChangedAction.Replace) &&
            Enumerable.Range(0, old.Length).All(index =>
                (selected[index] is null || ReferenceEquals(selected[index], old[index])) &&
                this.isRunActive?.Invoke(this.Source[index].AssistantRunId) != true &&
                this.Categorize(old[index].Model.Source) == this.Categorize(this.Source[index]) &&
                HaveSameToolComposition(old[index].Model.Source, this.Source[index]) &&
                old[index].Model.Source.AssistantRunId == this.Source[index].AssistantRunId &&
                old[index].Model.Source.Role == this.Source[index].Role))
        {
            this.deferReplacementRepair = true;
            try
            {
                foreach (var change in changes) this.ApplySourceChange(change);
            }
            finally { this.deferReplacementRepair = false; }
            if (this.replacementRepairStart != int.MaxValue)
            {
                var start = this.replacementRepairStart;
                this.replacementRepairStart = int.MaxValue;
                this.RebuildFrom(this.GetRebuildStart(start));
            }
            return;
        }
        var owners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in old)
        {
            this.RemoveCallIdsFromIndex(slot);
            slot.Group?.Retire();
            if (slot.HasDomElement && owners.Add(slot.Group?.GroupId ?? slot.Model.ElementId))
                this.sink.RemoveContent(slot.Group?.GroupId ?? slot.Model.ElementId);
            slot.HasDomElement = false;
            slot.Model.IsInserted = false;
            slot.Group = null;
            slot.IsTopLevelFirstGroupMember = false;
        }
        this.Target.Clear();
        for (var index = 0; index < selected.Length; index++)
        {
            this.AppendMetadataVisits++;
            var slot = selected[index];
            if (slot is null && index < old.Length && !reserved.Contains(old[index]))
                slot = old[index];
            if (slot is null) slot = this.CreateCurrentSource(index);
            else if (!ReferenceEquals(slot.Model.Source, this.Source[index]))
                slot.Model.UpdateForReplacement(this.Source[index], hasDomElement: false, baselineTokens:
                    this.applyingBaselines?.GetValueOrDefault((index, this.Source[index]))?.Contents);
            this.Target.Add(slot);
        }
        this.RebuildFrom(0);
    }

    protected override void Update(RenderSlot target, AgentChatHistoryItem sourceItem)
    {
        if (this.isRunning && target.IsAdoptedIntoHistory) return;
        var oldSource = target.Model.Source;
        if (ReferenceEquals(oldSource, sourceItem))
        {
            return;
        }

        if (!target.HasDomElement && this.isRunActive?.Invoke(sourceItem.AssistantRunId) == true)
        {
            var hiddenIndex = this.positions[target];
            this.Target[hiddenIndex] = new RenderSlot(new ChatMessageHtmlModel(
                target.Model.SourceIndex, target.Model.ElementId, sourceItem,
                this.isReasoningVisible, this.sink, this.toolFactory, this.statusSink,
                this.resolveSubAgentId,
                ownsFrozenContents: this.ownsFrozenContents)) { HasDomElement = false };
            this.RefreshIndexes();
            return;
        }

        if (this.Categorize(oldSource) == this.Categorize(sourceItem))
        {
            var baseline = this.applyingBaselines?.GetValueOrDefault((this.positions[target], sourceItem));
            if (baseline is not null && this.sourceOwnerId is not null &&
                (target.Model.HasGroupedNarrationTail || target.Group is null && target.Model.RetainsDemotedGroupRoot) &&
                target.Model.HasOwnedContentOccurrences && (target.Group is null || target.Model.CanRetainGroupMembership) &&
                target.SourceOwnerId == this.sourceOwnerId && target.SourceMessageOccurrence == baseline.Message &&
                oldSource.Role == sourceItem.Role && oldSource.AssistantRunId == sourceItem.AssistantRunId)
            {
                this.TryApplyOwnedStructuralReplacement(this.positions[target], target, sourceItem,
                    baseline.Contents.ToList());
                return;
            }
            var retained = baseline is not null &&
                target.SourceOwnerId == this.sourceOwnerId && target.SourceMessageOccurrence == baseline.Message &&
                target.Model.ContainsOwnedContentSequence(baseline.Contents);
            var visibilityChanged = target.Model.UpdateForReplacement(sourceItem, target.HasDomElement, this.applyingOwnedChange,
                baseline?.Contents, retainedDiff: retained);
            var toolCompositionChanged = !HaveSameToolComposition(oldSource, sourceItem);
            var resultRunChanged = IsToolResultOnlyItem(sourceItem) &&
                oldSource.AssistantRunId != sourceItem.AssistantRunId;
            var groupingContextChanged = oldSource.AssistantRunId != sourceItem.AssistantRunId ||
                !string.Equals(oldSource.Role.Value, sourceItem.Role.Value, StringComparison.OrdinalIgnoreCase);
            if (visibilityChanged || toolCompositionChanged || resultRunChanged || groupingContextChanged)
            {
                var replacementIndex = this.positions[target];
                if (retained && !visibilityChanged && !resultRunChanged && !groupingContextChanged &&
                    this.TryReconcileRetainedStructure(replacementIndex, replacementIndex))
                {
                    this.ReconcileContiguousTools(replacementIndex);
                    return;
                }
                if (this.deferReplacementRepair)
                {
                    this.replacementRepairStart = Math.Min(this.replacementRepairStart, replacementIndex);
                    return;
                }
                this.RebuildFrom(this.GetRebuildStart(replacementIndex));
                return;
            }

            // A result-only message whose results are injected has no DOM element; keep the matched
            // call models up to date with the replacement results.
            if (!target.HasDomElement && IsToolResultOnlyItem(sourceItem))
            {
                this.TryInjectResults(sourceItem, this.positions[target]);
            }

            // The message's role label may have flipped in-place (Update path); reconcile role runs
            // so any header suppression state on either side of this slot stays consistent (#1222).
            if (!string.Equals(oldSource.Role.Value, sourceItem.Role.Value, StringComparison.OrdinalIgnoreCase))
            {
                this.ReconcileRoleHeaders();
            }
            else this.ReconcileContiguousTools(this.positions[target]);

            return;
        }

        // Structural category changes can alter ownership of later results and tool groups.
        var index = this.positions[target];
        this.RebuildForReplace(index, target, sourceItem);
    }

    protected override void OnInsert(int index, RenderSlot slot)
    {
        if (!this.isRunning && slot.IsAdoptedIntoHistory)
        {
            this.positions[slot] = index;
            this.slotsByModel[slot.Model] = slot;
            this.RegisterAdoptedCallIds(slot);
            this.CacheSlot(index);
            return;
        }
        this.positions[slot] = index;
        this.slotsByModel[slot.Model] = slot;
        if (index < this.Target.Count - 1)
        {
            if (this.ownsFrozenContents &&
                this.isRunActive?.Invoke(slot.Model.Source.AssistantRunId) != true)
            {
                this.AddCallIdsToIndex(slot.Model.Source, slot);
                if (this.TryReconcileRetainedStructure(index, index)) return;
            }
            this.RebuildFrom(this.GetRebuildStart(index));
            return;
        }

        if (this.isRunActive?.Invoke(slot.Model.Source.AssistantRunId) != true)
        {
            this.AddCallIdsToIndex(slot.Model.Source, slot);
        }
        this.ClassifyAndInsert(index, slot);
        // An ungrouped tail append cannot change any preceding role boundary. Mid-list
        // edits and group promotion still use the full structural reconciliation.
        this.ReconcileRoleHeaders(index);
    }

    protected override void OnRemoveAt(int index, RenderSlot slot)
    {
        if (slot.SourceMessageOccurrence is { } message) this.messageSlotsByOccurrence.Remove(message);
        if (this.isRunning && slot.IsAdoptedIntoHistory)
        {
            if (slot.SourceMessageOccurrence is { } occurrence) this.messageSlotsByOccurrence.Remove(occurrence);
            this.RefreshIndexes();
            return;
        }
        this.RefreshIndexes();
        this.RemoveCallIdsFromIndex(slot);

        if (slot.HasDomElement)
        {
            if (slot.Group is { } group)
            {
                this.RebuildGroupAfterRemoval(group, slot);
            }
            else
            {
                this.sink.RemoveContent(slot.Model.ElementId);
            }
        }

        if (slot.HasDomElement && !slot.Model.IsToolCallOnly &&
            this.TryReconcileRetainedStructure(index, index)) return;
        var plan = this.PlanSupplementalResults();
        var previous = this.FindPreviousDomSlot(index);
        var next = this.FindNextDomSlot(index - 1);
        var joinsCallSegments = slot.HasDomElement && !slot.Model.IsToolCallOnly &&
            previous is not null && next is not null &&
            previous.Model.IsToolCallOnly && next.Model.IsToolCallOnly &&
            previous.Model.Source.AssistantRunId == next.Model.Source.AssistantRunId;
        if (joinsCallSegments)
        {
            this.RebuildFrom(this.GetRebuildStart(index), plan);
            return;
        }

        if (plan.FirstChangedResultIndex < this.Target.Count)
        {
            this.RebuildFrom(this.GetRebuildStart(plan.FirstChangedResultIndex), plan);
            return;
        }

        this.ApplySupplementalResults(plan);
        this.ReconcileRoleHeaders();
    }

    protected override void RemoveRange(int start, int count)
    {
        if (this.isRunning && this.Target.Skip(start).Take(count).Any(slot => slot.IsAdoptedIntoHistory))
        {
            base.RemoveRange(start, count);
            return;
        }
        if (count == 1) { base.RemoveRange(start, count); return; }
        var target = (List<RenderSlot>)this.Target;
        var removed = target.GetRange(start, count);
        foreach (var slot in removed)
            if (slot.SourceMessageOccurrence is { } message) this.messageSlotsByOccurrence.Remove(message);
        target.RemoveRange(start, count);
        this.RefreshIndexes();
        var removedOwners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in removed)
        {
            this.RemoveCallIdsFromIndex(slot);
            if (slot.HasDomElement)
                removedOwners.Add(slot.Group?.GroupId ?? slot.Model.ElementId);
        }

        var groupedRemovals = removed.Where(slot => slot.HasDomElement && slot.Group is not null)
            .GroupBy(slot => slot.Group!).Select(group => (Group: group.Key, Slots: group.ToArray())).ToArray();
        if (removed.All(slot => !slot.HasDomElement || slot.Model.IsToolCallOnly) &&
            groupedRemovals.All(group => group.Group.CanRetainRemovals(
                group.Slots.Select(slot => slot.Model).ToHashSet())))
        {
            var standaloneRemovals = removed.Where(slot => slot.HasDomElement && slot.Group is null).ToArray();
            foreach (var group in groupedRemovals)
                if (!this.TryRemoveRetainedGroupMembers(group.Group, group.Slots))
                    throw new InvalidOperationException("A validated retained group changed membership during removal.");
            foreach (var slot in standaloneRemovals) this.sink.RemoveContent(slot.Model.ElementId);
            foreach (var slot in removed) slot.Model.IsInserted = false;
            var retainedPlan = this.PlanSupplementalResults();
            if (retainedPlan.FirstChangedResultIndex < target.Count)
                this.RebuildFrom(this.GetRebuildStart(retainedPlan.FirstChangedResultIndex), retainedPlan);
            else
            {
                this.ApplySupplementalResults(retainedPlan);
                this.ReconcileRoleHeaders();
            }
            foreach (var slot in removed) this.OnRemoved(slot);
            return;
        }

        var repairStart = start;
        for (var index = 0; index < target.Count; index++)
        {
            var slot = target[index];
            if (!slot.HasDomElement) continue;
            var owner = slot.Group?.GroupId ?? slot.Model.ElementId;
            if (removedOwners.Contains(owner))
                repairStart = Math.Min(repairStart, index);
        }
        // A shared owner with survivors is removed once by RebuildFrom; owners that disappeared
        // completely have no remaining slot from which that rebuild could discover them.
        var survivingOwners = target.Where(slot => slot.HasDomElement)
            .Select(slot => slot.Group?.GroupId ?? slot.Model.ElementId).ToHashSet(StringComparer.Ordinal);
        foreach (var owner in removedOwners)
            if (!survivingOwners.Contains(owner)) this.sink.RemoveContent(owner);
        foreach (var slot in removed)
            if (slot.Group is { } removedGroup && !survivingOwners.Contains(removedGroup.GroupId))
                removedGroup.Retire();

        var plan = this.PlanSupplementalResults();
        repairStart = Math.Min(repairStart, plan.FirstChangedResultIndex);
        if (repairStart < target.Count)
            this.RebuildFrom(this.GetRebuildStart(repairStart), plan);
        else
        {
            this.ApplySupplementalResults(plan);
            this.ReconcileRoleHeaders();
        }
        foreach (var slot in removed) this.OnRemoved(slot);
    }

    protected override void OnMove(int oldIndex, int newIndex, RenderSlot slot)
    {
        if (this.TryReconcileRetainedStructure(Math.Min(oldIndex, newIndex), Math.Max(oldIndex, newIndex))) return;
        this.RebuildFrom(0);
    }

    private void RebuildFrom(int start, SupplementalResultPlan? plan = null)
    {
        this.RefreshIndexes();
        plan ??= this.PlanSupplementalResults();
        if (plan.FirstChangedResultIndex < start)
        {
            start = this.GetRebuildStart(plan.FirstChangedResultIndex);
        }

        if (start < this.Target.Count && this.Target[start].Group is { } containingGroup)
        {
            start = this.Target.IndexOf(this.Target.First(slot => ReferenceEquals(slot.Group, containingGroup)));
        }

        var removedTopLevelIds = new HashSet<string>(StringComparer.Ordinal);
        for (var index = start; index < this.Target.Count; index++)
        {
            var existing = this.Target[index];
            if (!existing.HasDomElement)
            {
                continue;
            }

            var topLevelId = existing.Group?.GroupId ?? existing.Model.ElementId;
            if (removedTopLevelIds.Add(topLevelId))
            {
                existing.Group?.Retire();
                this.sink.RemoveContent(topLevelId);
            }
        }

        for (var index = start; index < this.Target.Count; index++)
        {
            var existing = this.Target[index];
            this.RemoveCallIdsFromIndex(existing);
            existing.Group = null;
            existing.IsTopLevelFirstGroupMember = false;
            existing.HasDomElement = false;
            existing.Model.IsInserted = false;
            if (this.isRunActive?.Invoke(existing.Model.Source.AssistantRunId) != true)
                existing.Model.SetIsInsideMessageLevelToolGroup(false, emit: false);
        }

        this.ApplySupplementalResults(plan);
        for (var index = start; index < this.Target.Count; index++)
        {
            if (this.isRunActive?.Invoke(this.Target[index].Model.Source.AssistantRunId) != true)
            {
                this.AddCallIdsToIndex(this.Target[index].Model.Source, this.Target[index]);
            }
            this.ClassifyAndInsert(index, this.Target[index]);
        }

        this.ReconcileRoleHeaders();
    }

    internal void RefreshContent()
    {
        var classificationChanged = this.Target.Any(slot => slot.Model.IsToolCallOnly != slot.Model.WasRenderedToolCallOnly);
        foreach (var slot in this.Target)
            slot.Model.Refresh();
        if (classificationChanged)
            this.RebuildFrom(0);
    }

    private int GetRebuildStart(int index)
    {
        var previous = this.FindPreviousDomSlot(index);
        if (previous is null)
        {
            return index;
        }

        return previous.Group is { } group
            ? this.Target.IndexOf(this.Target.First(slot => ReferenceEquals(slot.Group, group)))
            : this.Target.IndexOf(previous);
    }

    private SupplementalResultPlan PlanSupplementalResults()
    {
        // Plan ownership before changing bindings or DOM flags. Any result whose owner changes
        // must join the structural rebuild; a standalone result blocks later pairing.
        var calls = new Dictionary<string, (RenderSlot Slot, int Index)>(StringComparer.Ordinal);
        var resultsByOwner = new Dictionary<RenderSlot, Dictionary<string, FunctionResultContent>>();
        var matchesByResult = new Dictionary<int, List<(RenderSlot MatchedSlot, FunctionResultContent Result)>>();
        var lastVisibleBoundary = -1;
        var firstChangedResultIndex = this.Target.Count;
        for (var index = 0; index < this.Target.Count; index++)
        {
            var slot = this.Target[index];
            var source = slot.Model.Source;
            if (this.isRunActive?.Invoke(source.AssistantRunId) == true)
            {
                continue;
            }

            foreach (var call in source.Contents.OfType<FunctionCallContent>())
            {
                if (call.CallId is { } callId)
                {
                    calls[callId] = (slot, index);
                }
            }

            if (IsToolResultOnlyItem(source))
            {
                var matches = new List<(RenderSlot Owner, FunctionResultContent Result)>();
                foreach (var result in source.Contents.Cast<FunctionResultContent>())
                {
                    if (result.CallId is null || !calls.TryGetValue(result.CallId, out var call) ||
                        call.Index >= index || lastVisibleBoundary > call.Index ||
                        source.AssistantRunId is not null && call.Slot.Model.Source.AssistantRunId is not null &&
                        source.AssistantRunId != call.Slot.Model.Source.AssistantRunId)
                    {
                        matches.Clear();
                        break;
                    }
                    matches.Add((call.Slot, result));
                }
                if (matches.Count > 0)
                {
                    matchesByResult.Add(index, matches);
                    if (slot.HasDomElement)
                    {
                        firstChangedResultIndex = Math.Min(firstChangedResultIndex, index);
                    }
                    foreach (var (owner, result) in matches)
                    {
                        if (!resultsByOwner.TryGetValue(owner, out var results))
                        {
                            results = new Dictionary<string, FunctionResultContent>(StringComparer.Ordinal);
                            resultsByOwner.Add(owner, results);
                        }
                        results[result.CallId!] = result;
                    }
                    continue;
                }

                if (!slot.HasDomElement && !slot.Model.ProducesNoVisibleContent)
                {
                    firstChangedResultIndex = Math.Min(firstChangedResultIndex, index);
                }
            }

            if (!slot.Model.ProducesNoVisibleContent && !slot.Model.IsToolCallOnly)
            {
                lastVisibleBoundary = index;
            }
        }

        return new SupplementalResultPlan(resultsByOwner, firstChangedResultIndex, matchesByResult);
    }

    private void ApplySupplementalResults(SupplementalResultPlan plan)
    {
        this.RestoreOwnershipLedger(plan);
        foreach (var slot in this.Target)
        {
            plan.ResultsByOwner.TryGetValue(slot, out var results);
            if (slot.Group is not null && slot.Model.RequiresGroupedResultPartitionPreview &&
                !slot.Model.CanRetainGroupedSupplementalResults(results))
                this.DemoteRetainedSlot(slot);
            if (slot.Model.ReconcileSupplementalResults(results) && slot.Model.IsInserted)
            {
                slot.Group?.RefreshSummary(slot.Model);
            }
        }
    }

    protected override void ResetTarget()
    {
        // A reset removes the whole old region. Do not rebuild every shrinking group or
        // reconcile headers for intermediate states that can never be displayed.
        if (this.isRunning) this.DetachUncommittedHistoryMembers();
        var removedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in this.Target)
        {
            if (this.isRunning && slot.IsAdoptedIntoHistory) continue;
            this.RemoveCallIdsFromIndex(slot);
            if (!this.isRunning || slot.Group?.HistoryOwnerContainer is null) slot.Group?.Retire();
            if (slot.HasDomElement && (!this.isRunning || slot.Group?.HistoryOwnerContainer is null) &&
                removedIds.Add(slot.Group?.GroupId ?? slot.Model.ElementId))
                this.sink.RemoveContent(slot.Group?.GroupId ?? slot.Model.ElementId);
            slot.Model.IsInserted = false;
        }
        this.Target.Clear();
        this.positions.Clear();
        this.slotsByModel.Clear();
        this.messageSlotsByOccurrence.Clear();
        this.suppressedRunIds.Clear();
        this.ClearOwnershipIndex();
    }

    public override void Dispose()
    {
        base.Dispose();
        if (this.isRunning)
        {
            this.DetachUncommittedHistoryMembers();
            foreach (var group in this.HistoryOwnedGroups) group.CompleteSourceOwnership();
        }
        foreach (var slot in this.Target)
        {
            if (this.isRunning && slot.IsAdoptedIntoHistory) continue;
            this.RemoveCallIdsFromIndex(slot);
            if (!this.isRunning || slot.Group?.HistoryOwnerContainer is null) slot.Group?.Retire();
        }
        this.HistoryOwnedGroups.Clear();
        this.positions.Clear();
        this.slotsByModel.Clear();
        this.messageSlotsByOccurrence.Clear();
        this.ClearOwnershipIndex();
    }

    internal void RefreshActiveRuns()
    {
        var first = -1;
        for (var i = 0; i < this.Target.Count; i++)
        {
            if (this.Target[i].Model.Source.AssistantRunId is { } id &&
                this.suppressedRunIds.Contains(id) != (this.isRunActive?.Invoke(id) == true))
            {
                first = i;
                break;
            }
        }
        if (first < 0) return;
        this.suppressedRunIds.RemoveWhere(id => this.isRunActive?.Invoke(id) != true);

        this.RebuildFrom(first);
    }

    /// <summary>
    /// Classifies <paramref name="slot"/> (no-DOM, grouped, or standalone) and emits the DOM
    /// operations that realize it. This is the normative live-insert algorithm: the first
    /// renderable item appends into the configured container; later items insert after the previous
    /// renderable top-level element or its group.
    /// </summary>
    private void ClassifyAndInsert(int index, RenderSlot slot)
    {
        try { this.ClassifyAndInsertCore(index, slot); }
        finally { this.CacheSlot(index); }
    }

    private void ClassifyAndInsertCore(int index, RenderSlot slot)
    {
        var sourceItem = slot.Model.Source;
        if (this.isRunActive?.Invoke(sourceItem.AssistantRunId) == true)
        {
            this.suppressedRunIds.Add(sourceItem.AssistantRunId!);
            slot.HasDomElement = false;
            return;
        }

        // A message containing only FunctionResultContent items produces no DOM element of its own
        // when every result matches a known call: each result is injected into the matched call
        // model so it renders nested under its call item. Any unmatched result keeps the whole
        // message standalone.
        if (IsToolResultOnlyItem(sourceItem) && this.TryInjectResults(sourceItem, index))
        {
            slot.HasDomElement = false;
            return;
        }

        // A message that renders no visible content (empty, whitespace-only, or fully filtered — e.g.
        // reasoning while reasoning is hidden) produces no DOM element of its own. Suppressing it here
        // avoids a stray empty bubble and keeps it transparent to tool-call grouping.
        if (slot.Model.ProducesNoVisibleContent)
        {
            slot.HasDomElement = false;
            return;
        }

        slot.HasDomElement = true;

        var isToolCall = slot.Model.IsToolCallOnly;
        var groupablePredecessor = isToolCall ? this.FindGroupablePredecessor(index) : null;
        if (isToolCall)
        {
            if (groupablePredecessor is not null)
            {
                if (groupablePredecessor.Group is { } existingGroup)
                {
                    // Silently switch the joining member into grouped-member render mode so its
                    // BuildHtml emits flat `chat-tool-group-item` bindings rather than an inner
                    // `chat-tool-group-wrapper` (issue #1123).
                    slot.Model.SetIsInsideMessageLevelToolGroup(true, emit: false);
                    existingGroup.AppendItem(slot.Model);
                    slot.Group = existingGroup;
                    return;
                }

                // Previous item was a standalone tool call: promote both into a new group whose id
                // is derived from the previous item's global source index.
                if (groupablePredecessor.Model.CanRetainGroupMembership && slot.Model.CanRetainGroupMembership)
                {
                    var retainedGroup = new ToolCallGroupHtmlModel(
                        groupablePredecessor.Model.SourceIndex,
                        this.groupIdForSourceIndex(groupablePredecessor.Model.SourceIndex),
                        this.sink, groupablePredecessor.Model, this.isRunning, expandedOnPromotion: true);
                    this.sink.UpdateContent(groupablePredecessor.Model.ElementId,
                        ChatOutputUpdateLocation.Before, retainedGroup.BuildHtml("", ""));
                    groupablePredecessor.Model.FlattenRetainedTools(ChatOutputHtmlRenderer.ToolGroupBodyId(retainedGroup.GroupId));
                    this.sink.RemoveContent(groupablePredecessor.Model.ElementId);
                    slot.Model.FlattenRetainedTools();
                    groupablePredecessor.Group = retainedGroup;
                    groupablePredecessor.IsTopLevelFirstGroupMember = true;
                    retainedGroup.AppendItem(slot.Model);
                    slot.Group = retainedGroup;
                    return;
                }
                groupablePredecessor.Model.SetIsInsideMessageLevelToolGroup(true, emit: false);
                slot.Model.SetIsInsideMessageLevelToolGroup(true, emit: false);
                var group = new ToolCallGroupHtmlModel(
                    groupablePredecessor.Model.SourceIndex,
                    this.groupIdForSourceIndex(groupablePredecessor.Model.SourceIndex),
                    this.sink,
                    groupablePredecessor.Model,
                    this.isRunning);
                this.sink.UpdateContent(
                    groupablePredecessor.Model.ElementId,
                    ChatOutputUpdateLocation.Replace,
                    group.BuildHtml(groupablePredecessor.Model.BuildGroupedMemberHtml()));
                groupablePredecessor.Group = group;
                groupablePredecessor.IsTopLevelFirstGroupMember = true;

                group.AppendItem(slot.Model);
                slot.Group = group;
                return;
            }

            if (sourceItem.AssistantRunId is not null)
            {
                slot.Model.SetIsInsideMessageLevelToolGroup(true, emit: false);
                var group = new ToolCallGroupHtmlModel(
                    slot.Model.SourceIndex, this.groupIdForSourceIndex(slot.Model.SourceIndex),
                    this.sink, slot.Model, this.isRunning);
                slot.Group = group;
                slot.IsTopLevelFirstGroupMember = true;
            }
        }

        // Standalone insert (non-tool-call, or first/isolated tool call with no adjacent group).
        var previous = this.FindPreviousDomSlot(index);
        if (previous is not null)
        {
            this.sink.UpdateContent(
                previous.Group?.GroupId ?? previous.Model.ElementId,
                ChatOutputUpdateLocation.After,
                slot.Group?.BuildHtml(slot.Model.BuildGroupedMemberHtml()) ?? slot.Model.BuildHtml());
        }
        else
        {
            var next = this.FindNextDomSlot(index);
            if (next is not null)
            {
                this.sink.UpdateContent(
                    next.Group?.GroupId ?? next.Model.ElementId,
                    ChatOutputUpdateLocation.Before,
                    slot.Group?.BuildHtml(slot.Model.BuildGroupedMemberHtml()) ?? slot.Model.BuildHtml());
            }
            else
            {
                this.sink.UpdateContent(this.containerPath, ChatOutputUpdateLocation.Append,
                    slot.Group?.BuildHtml(slot.Model.BuildGroupedMemberHtml()) ?? slot.Model.BuildHtml());
            }
        }

        slot.Model.IsInserted = true;
    }

    private bool TryRemoveRetainedGroupMembers(ToolCallGroupHtmlModel group, IReadOnlyList<RenderSlot> excluded)
    {
        var removed = excluded.Select(slot => slot.Model).ToHashSet();
        if (!group.CanRetainRemovals(removed)) return false;
        var oldFirst = group.FirstMember;
        foreach (var slot in excluded) slot.Model.RemoveRetainedGroupedElements();
        group.RemoveMembers(removed);
        foreach (var slot in excluded)
        {
            slot.Group = null;
            slot.IsTopLevelFirstGroupMember = false;
        }
        if (group.MemberCount == 0)
        {
            group.Retire();
            this.sink.RemoveContent(group.GroupId);
            return true;
        }
        var retainedFirst = group.FirstMember;
        var firstSlot = this.slotsByModel[retainedFirst];
        firstSlot.IsTopLevelFirstGroupMember = true;
        if (group.MemberCount == 1 && retainedFirst.Source.AssistantRunId is null)
        {
            retainedFirst.DemoteRetainedGroup(group.GroupId);
            firstSlot.Group = null;
            firstSlot.IsTopLevelFirstGroupMember = false;
            group.Retire();
            this.sink.RemoveContent(group.GroupId);
        }
        else if (!ReferenceEquals(oldFirst, retainedFirst) && oldFirst.Source.Timestamp != retainedFirst.Source.Timestamp)
            this.sink.UpdateContent(ChatOutputHtmlRenderer.HeaderId(group.GroupId), ChatOutputUpdateLocation.Replace,
                ChatOutputHtmlRenderer.RenderHeader(group.GroupId, "assistant", retainedFirst.Source.Timestamp, group.SuppressRoleHeader));
        return true;
    }

    /// <summary>
    /// Rebuilds the tool-call group that <paramref name="excludedSlot"/> is leaving: the group's
    /// outer element is replaced by the rebuilt group (or the sole remaining member's standalone
    /// element), or removed entirely when no members remain. Never leaves an empty group or
    /// duplicate ids in the DOM.
    /// </summary>
    private void RebuildGroupAfterRemoval(ToolCallGroupHtmlModel group, RenderSlot excludedSlot)
    {
        if (this.TryRemoveRetainedGroupMembers(group, [excludedSlot])) return;
        group.Retire();
        var members = this.Target
            .Where(candidate => ReferenceEquals(candidate.Group, group) && !ReferenceEquals(candidate, excludedSlot))
            .ToList();

        if (members.Count == 0)
        {
            this.sink.RemoveContent(group.GroupId);
            return;
        }

        var first = members[0];
        if (members.Count == 1 && first.Model.Source.AssistantRunId is null)
        {
            first.Group = null;
            first.IsTopLevelFirstGroupMember = false;
            // Sole surviving member goes back to standalone rendering — content-level wrapper is
            // allowed again since there is no enclosing message-level group body (issue #1123).
            first.Model.SetIsInsideMessageLevelToolGroup(false, emit: false);
            this.sink.UpdateContent(group.GroupId, ChatOutputUpdateLocation.Replace, first.Model.BuildHtml());
            return;
        }

        var rebuiltGroup = new ToolCallGroupHtmlModel(
            first.Model.SourceIndex,
            this.groupIdForSourceIndex(first.Model.SourceIndex),
            this.sink,
            first.Model,
            this.isRunning);
        first.Model.SetIsInsideMessageLevelToolGroup(true, emit: false);
        var body = new StringBuilder(first.Model.BuildGroupedMemberHtml());
        var postGroup = new StringBuilder(first.Model.BuildGroupedMemberPostGroupHtml());
        first.Group = rebuiltGroup;
        first.IsTopLevelFirstGroupMember = true;

        for (var memberIndex = 1; memberIndex < members.Count; memberIndex++)
        {
            var member = members[memberIndex];
            member.Model.SetIsInsideMessageLevelToolGroup(true, emit: false);
            rebuiltGroup.AppendItemStateOnly(member.Model);
            member.Group = rebuiltGroup;
            member.IsTopLevelFirstGroupMember = false;
            body.Append(member.Model.BuildGroupedMemberHtml());
            postGroup.Append(member.Model.BuildGroupedMemberPostGroupHtml());
        }

        this.sink.UpdateContent(group.GroupId, ChatOutputUpdateLocation.Replace, rebuiltGroup.BuildHtml(body.ToString(), postGroup.ToString()));
    }

    private void RebuildForReplace(int index, RenderSlot slot, AgentChatHistoryItem newItem)
    {
        this.RemoveCallIdsFromIndex(slot);

        if (slot.HasDomElement)
        {
            if (slot.Group is { } group)
            {
                this.RebuildGroupAfterRemoval(group, slot);
            }
            else
            {
                this.sink.RemoveContent(slot.Model.ElementId);
            }
        }

        var fresh = new RenderSlot(new ChatMessageHtmlModel(
            slot.Model.SourceIndex,
            slot.Model.ElementId,
            newItem,
            this.isReasoningVisible,
            this.sink,
            this.toolFactory,
            this.statusSink,
            this.resolveSubAgentId,
            ownsFrozenContents: this.ownsFrozenContents)) { HasDomElement = false };
        this.Target[index] = fresh;

        this.RebuildFrom(this.GetRebuildStart(index));
    }

    /// <summary>
    /// Deterministically recovers from a DOM command that failed because the element with id
    /// <paramref name="failedPath"/> (a message element or tool-group wrapper owned by this
    /// transformer) was missing. The repair range starts at the matching slot — extended backward
    /// to the first member of its containing group, so groups are always rebuilt whole — and runs
    /// to the end of history: every top-level element in the range is removed (the browser treats
    /// removal of a missing element as a no-op) and re-inserted via <see cref="ClassifyAndInsert"/>.
    /// The first re-inserted slot anchors on the last still-attached slot before the range, or
    /// falls back to <c>Append</c> into the persistent container when none exists. Repairing the
    /// whole tail also restores any payload dropped by the failed command itself, since that
    /// payload's slot always follows the missing anchor. Returns false when no slot matches.
    /// </summary>
    internal bool RepairFailedElement(string failedPath)
    {
        var repairStart = -1;
        for (var i = 0; i < this.Target.Count; i++)
        {
            var slot = this.Target[i];
            if (slot.HasDomElement &&
                (slot.Model.ElementId == failedPath || slot.Group?.GroupId == failedPath))
            {
                repairStart = i;
                break;
            }
        }

        if (repairStart < 0)
        {
            return false;
        }

        if (this.Target[repairStart].Group is { } containingGroup)
        {
            for (var i = repairStart - 1; i >= 0; i--)
            {
                if (ReferenceEquals(this.Target[i].Group, containingGroup))
                {
                    repairStart = i;
                }
            }
        }

        this.RebuildFrom(repairStart);
        return true;
    }

    private StructuralCategory Categorize(AgentChatHistoryItem item)
    {
        if (ChatMessageHtmlModel.IsToolCallOnlyItem(item, this.isReasoningVisible()))
        {
            return StructuralCategory.ToolCallOnly;
        }

        if (IsToolResultOnlyItem(item))
        {
            return StructuralCategory.ResultOnly;
        }

        return StructuralCategory.Normal;
    }

    /// <summary>
    /// Attempts to inject every <see cref="FunctionResultContent"/> in <paramref name="item"/> into
    /// the call models matched via the shared call-id map. All results must match for injection to
    /// happen; returns false (and injects nothing) when any result is unmatched.
    /// </summary>
    private bool TryInjectResults(AgentChatHistoryItem item, int resultIndex)
    {
        this.IndexResultRow(resultIndex);
        if (!this.TryMatchResultRow(item, resultIndex, out var matches)) return false;
        if (!this.ownershipLedgerDirty) this.RecordResultAdmission(resultIndex, matches);
        ApplyMatchedResults(matches);

        return true;
    }

    internal static void ApplyMatchedResults(List<(RenderSlot MatchedSlot, FunctionResultContent Result)> matches)
    {
        var byOwner = new Dictionary<RenderSlot, List<FunctionResultContent>>();
        foreach (var (owner, result) in matches)
        {
            if (!byOwner.TryGetValue(owner, out var results)) byOwner.Add(owner, results = []);
            results.Add(result);
        }
        var groups = new Dictionary<ToolCallGroupHtmlModel, List<(ChatMessageHtmlModel Model, List<FunctionResultContent> Results)>>();
        foreach (var (owner, results) in byOwner)
        {
            if (!owner.Model.AddSupplementalResults(results) || owner.Group is not { } group) continue;
            if (!groups.TryGetValue(group, out var members)) groups.Add(group, members = []);
            members.Add((owner.Model, results));
        }
        foreach (var (group, members) in groups) group.RefreshSupplementalResults(members);
    }

    internal static bool HasInterveningVisibleContent(IList<RenderSlot> slots, int callIndex, int resultIndex)
    {
        // Other tool calls may share a grouped result message, but visible narration must retain its position.
        if (callIndex < 0 || callIndex >= resultIndex) return true;
        for (var i = callIndex + 1; i < resultIndex; i++)
        {
            if (slots[i].HasDomElement && !slots[i].Model.IsToolCallOnly)
                return true;
        }
        return false;
    }

    private void AddCallIdsToIndex(AgentChatHistoryItem sourceItem, RenderSlot slot)
    {
        foreach (var callId in slot.Model.ContentCallIds)
        {
            this.sharedSlotByCallId[callId] = slot;
            slot.RegisteredCallIds.Add(callId);
            this.IndexCallOwner(callId, slot);
        }
    }

    private void RemoveCallIdsFromIndex(RenderSlot slot)
    {
        foreach (var key in slot.RegisteredCallIds)
        {
            this.CallIndexRemovalVisits++;
            this.UnindexCallOwner(key, slot);
            this.RestoreSharedCallOwner(key, slot);
        }
        this.indexedCallPositions.Remove(slot);
        slot.RegisteredCallIds.Clear();
    }

    private static bool HaveSameToolComposition(AgentChatHistoryItem previous, AgentChatHistoryItem current)
        => previous.Contents.OfType<FunctionCallContent>().Select(call => (call.CallId, call.Name))
               .SequenceEqual(current.Contents.OfType<FunctionCallContent>().Select(call => (call.CallId, call.Name))) &&
           previous.Contents.OfType<FunctionResultContent>().Select(result => result.CallId)
               .SequenceEqual(current.Contents.OfType<FunctionResultContent>().Select(result => result.CallId));

    private static bool ContainsFunctionCalls(AgentChatHistoryItem item)
    {
        foreach (var content in item.Contents)
        {
            if (content is FunctionCallContent)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true when the item contains only <see cref="FunctionResultContent"/> items.
    /// Such messages are handled by cross-message result injection rather than message-level grouping.
    /// </summary>
    internal static bool IsToolResultOnlyItem(AgentChatHistoryItem item)
    {
        if (item.Contents.Count == 0)
        {
            return false;
        }

        foreach (var content in item.Contents)
        {
            if (content is not FunctionResultContent)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Looks up the slot whose source message contains a <see cref="FunctionCallContent"/> with the
    /// given <paramref name="callId"/> via the shared call-id map. Returns <see langword="null"/>
    /// if not found.
    /// </summary>
    internal RenderSlot? FindSlotWithCallId(string? callId)
    {
        if (callId is null)
        {
            return null;
        }

        this.sharedSlotByCallId.TryGetValue(callId, out var slot);
        return slot;
    }

    /// <summary>
    /// True when <paramref name="slot"/> renders no visible top-level DOM element and must be
    /// transparent to tool-call grouping: a result-only message injected into its matched call, a
    /// suppressed diagnostic or other slot with no DOM element, or a message that produced no
    /// visible content (empty / whitespace / fully-filtered).
    /// </summary>
    internal static bool IsGroupingTransparent(RenderSlot slot)
        => !slot.HasDomElement
            || slot.Model.ProducesNoVisibleContent;

    /// <summary>
    /// Finds the previous contiguous call in this assistant run. Visible prose and system
    /// notifications end a segment even when they share the same run id.
    /// </summary>
    internal RenderSlot? FindGroupablePredecessor(int index)
    {
        this.AppendMetadataVisits++;
        var runId = this.Target[index].Model.Source.AssistantRunId;
        var candidate = index > 0 ? this.Target[index - 1].GroupingAnchorAfter : null;
        return candidate is not null && candidate.Model.Source.Role != ChatRole.User &&
            candidate.Model.Source.AssistantRunId == runId && candidate.HasDomElement &&
            !candidate.Model.HasGroupedNarrationTail &&
            candidate.Model.IsToolCallOnly ? candidate : null;
    }

    internal static bool HasOwningRunContext(IList<RenderSlot> slots, int index, string runId)
    {
        foreach (var direction in new[] { -1, 1 })
        {
            var found = false;
            for (var candidateIndex = index + direction; candidateIndex >= 0 && candidateIndex < slots.Count; candidateIndex += direction)
            {
                var candidate = slots[candidateIndex];
                if (candidate.Model.Source.Role == ChatRole.User || candidate.Model.Source.Role == ChatRole.System)
                    return false;
                if (candidate.Model.Source.AssistantRunId is { } candidateRun)
                {
                    if (candidateRun != runId)
                        return false;
                    found = true;
                    break;
                }
                if (!IsGroupingTransparent(candidate))
                    return false;
            }
            if (!found)
                return false;
        }
        return true;
    }

    private RenderSlot? FindPreviousDomSlot(int index)
    {
        this.AppendMetadataVisits++;
        return index > 0 ? this.Target[Math.Min(index - 1, this.Target.Count - 1)].PreviousDomAfter : null;
    }

    private RenderSlot? FindNextDomSlot(int index)
    {
        for (var i = index + 1; i < this.Target.Count; i++)
        {
            if (this.Target[i].HasDomElement)
            {
                return this.Target[i];
            }
        }

        return null;
    }

    /// <summary>
    /// Walks the target list once and folds consecutive same-role DOM-owning slots into a single
    /// role run: the first (leader) slot keeps its role header visible; every subsequent same-role
    /// slot has its role header suppressed via <see cref="ChatMessageHtmlModel.SetSuppressRoleHeader"/>
    /// or <see cref="ToolCallGroupHtmlModel.SetSuppressRoleHeader"/>. The run breaks whenever the
    /// effective role changes. Header operations are emitted in-place for slots already inserted
    /// into the DOM so streaming inserts, removals, moves, and replacements always leave the DOM
    /// consistent with the invariant. Non-DOM slots (result-only injections, no-visible-content
    /// messages) and grouped non-leader slots are skipped (they never own a role header). See #1222.
    /// </summary>
    private void ReconcileRoleHeaders(int startIndex = 0)
    {
        this.ReconcileContiguousTools(startIndex);
        var previousRole = startIndex > 0 ? this.Target[startIndex - 1].RoleAfter : null;
        var previousGroupOwner = startIndex > 0 ? this.Target[startIndex - 1].HeaderGroupAfter : null;
        for (var i = startIndex; i < this.Target.Count; i++)
        {
            this.HeaderReconciliationVisits++;
            var slot = this.Target[i];
            slot.RoleAfter = previousRole;
            slot.HeaderGroupAfter = previousGroupOwner;
            if (!slot.HasDomElement)
            {
                continue;
            }

            if (slot.Group is { } g)
            {
                if (!slot.IsTopLevelFirstGroupMember || ReferenceEquals(g, previousGroupOwner))
                {
                    // Non-leader group members don't emit their own header — they're already part
                    // of the group body. Skip them without breaking the run.
                    continue;
                }

                g.SetSuppressRoleHeader(true, emit: slot.Model.IsInserted);
                previousGroupOwner = g;
                slot.HeaderGroupAfter = g;
                continue;
            }

            var effectiveRole = slot.Model.Source.Role.Value;
            // The "tool" role never emits a header (see RenderHeader) — leave it transparent so a
            // stray tool slot with a DOM element doesn't split a surrounding assistant run.
            if (string.Equals(effectiveRole, "tool", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isLeader = !string.Equals(previousRole, effectiveRole, StringComparison.OrdinalIgnoreCase);
            var suppress = !isLeader && !string.Equals(effectiveRole, "system", StringComparison.OrdinalIgnoreCase);

            slot.Model.SetSuppressRoleHeader(suppress, emit: slot.Model.IsInserted);
            previousGroupOwner = null;

            previousRole = effectiveRole;
            slot.RoleAfter = effectiveRole;
            slot.HeaderGroupAfter = null;
        }
    }

    private void ReconcileContiguousTools(int start, bool stopAfterConvergence = false)
    {
        var context = start > 0 ? this.Target[start - 1].ContiguousAfter : default;
        for (var index = start; index < this.Target.Count; index++)
        {
            var slot = this.Target[index];
            var previous = slot.ContiguousAfter;
            context = ContiguousToolOwnership.Reconcile(slot, context, slot.Model.IsInserted);
            slot.ContiguousAfter = context;
            if (stopAfterConvergence && context == previous) break;
        }
    }

    internal static string GetLastToolName(AgentChatHistoryItem item)
    {
        for (var i = item.Contents.Count - 1; i >= 0; i--)
        {
            if (item.Contents[i] is FunctionCallContent call)
            {
                return call.Name ?? string.Empty;
            }
        }

        return string.Empty;
    }
}

internal sealed class GenerationBoundChatOutputSink : IChatOutputHtmlSink, IAgentStatusSink
{
    public bool SupportsCanonicalSource => this.sink.SupportsCanonicalSource;
    public Task RetirePreparedContentAsync() => this.sink.RetirePreparedContentAsync();

    private readonly IChatOutputHtmlSink sink;
    private readonly IAgentStatusSink? statusSink;
    private readonly Func<bool> isActive;
    private readonly Stack<bool> forwardedBatches = new();

    public GenerationBoundChatOutputSink(
        IChatOutputHtmlSink sink,
        IAgentStatusSink? statusSink,
        Func<bool> isActive)
    {
        this.sink = sink;
        this.statusSink = statusSink;
        this.isActive = isActive;
    }

    public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
    {
        if (this.isActive())
        {
            this.sink.UpdateContent(path, location, content);
        }
    }

    public void RemoveContent(string path)
    {
        if (this.isActive())
        {
            this.sink.RemoveContent(path);
        }

    }

    public Action PrepareUpdateContent(string path, ChatOutputUpdateLocation location, string content)
    {
        var apply = this.sink.PrepareUpdateContent(path, location, content);
        return () => { if (this.isActive()) apply(); };
    }

    public IEnumerable<ChatOutputPreparedMutation> PrepareUpdateParts(
        string path, ChatOutputUpdateLocation location, string content)
    {
        foreach (var part in this.sink.PrepareUpdateParts(path, location, content))
        {
            var apply = part.Apply;
            yield return new(() => { if (this.isActive()) apply(); }, part.Bytes);
        }
    }

    public Action PrepareRemoveContent(string path)
    {
        var apply = this.sink.PrepareRemoveContent(path);
        return () => { if (this.isActive()) apply(); };
    }

    public IEnumerable<ChatOutputPreparedMutation> PrepareTextUpdateParts(string path,
        ChatOutputUpdateLocation location, string elementId, IEnumerable<string> text)
    {
        foreach (var part in this.sink.PrepareTextUpdateParts(path, location, elementId, text))
        {
            var apply = part.Apply;
            yield return new(() => { if (this.isActive()) apply(); }, part.Bytes);
        }
    }

    public IEnumerable<ChatOutputPreparedMutation> PrepareSourceParts(string path, ChatOutputUpdateLocation location,
        IEnumerable<ChatOutputSourceOperation> source)
    {
        foreach (var part in this.sink.PrepareSourceParts(path, location, source))
        {
            var apply = part.Apply;
            yield return new(() => { if (this.isActive()) apply(); }, part.Bytes);
        }
    }

    public void PatchToolContent(ChatOutputToolContentPatch patch)
    {
        if (this.isActive()) this.sink.PatchToolContent(patch);
    }

    public Action PreparePatchToolContent(ChatOutputToolContentPatch patch)
    {
        var apply = this.sink.PreparePatchToolContent(patch);
        return () => { if (this.isActive()) apply(); };
    }

    public IEnumerable<ChatOutputPreparedMutation> PreparePatchParts(ChatOutputToolContentPatch patch)
    {
        foreach (var part in this.sink.PreparePatchParts(patch))
        {
            var apply = part.Apply;
            yield return new(() => { if (this.isActive()) apply(); }, part.Bytes);
        }
    }

    public void MoveContent(ChatOutputContentMove move)
    {
        if (this.isActive()) this.sink.MoveContent(move);
    }

    public void PatchActivity(ChatOutputActivityPatch patch)
    {
        if (this.isActive()) this.sink.PatchActivity(patch);
    }

    public IEnumerable<ChatOutputPreparedMutation> PrepareActivityParts(ChatOutputActivityPatch patch)
    {
        foreach (var part in this.sink.PrepareActivityParts(patch))
        {
            var apply = part.Apply;
            yield return new(() => { if (this.isActive()) apply(); }, part.Bytes);
        }
    }

    public Action PrepareMoveContent(ChatOutputContentMove move)
    {
        var apply = this.sink.PrepareMoveContent(move);
        return () => { if (this.isActive()) apply(); };
    }

    public void ScrollToBottom()
    {
        if (this.isActive())
        {
            this.sink.ScrollToBottom();
        }
    }

    public void UpdateStatus(AgentStatusField field, string? value)
    {
        if (this.isActive())
        {
            this.statusSink?.UpdateStatus(field, value);
        }
    }

    public void BeginBatch()
    {
        var forward = this.isActive();
        this.forwardedBatches.Push(forward);
        if (forward)
        {
            this.sink.BeginBatch();
        }
    }

    public void EndBatch()
    {
        if (this.forwardedBatches.Count > 0 && this.forwardedBatches.Pop())
        {
            this.sink.EndBatch();
        }
    }

    public Task EndBatchAsync()
    {
        if (this.forwardedBatches.Count > 0 && this.forwardedBatches.Pop())
            return this.sink.EndBatchAsync();
        return this.isActive() ? Task.CompletedTask : Task.FromCanceled(new CancellationToken(true));
    }
}

/// <summary>Renders a single running (in-progress) turn: an empty container that hosts its streaming messages.</summary>
internal sealed class RunningChatItemHtmlModel : IDisposable
{
    private readonly IChatOutputHtmlSink sink;
    private readonly Func<bool> isReasoningVisible;
    private readonly Func<bool> isCurrentGeneration;
    private readonly Dictionary<string, RenderSlot> sharedSlotByCallId;
    private readonly IToolVisualizerFactory? toolFactory;
    private readonly IAgentStatusSink? statusSink;
    private readonly bool ownsFrozenContents;
    private readonly List<RenderSlot> messageSlots = [];
    private ChatMessageHtmlTransformer? transformer;
    private int disposeState;

    public RunningChatItemHtmlModel(
        string elementId,
        AgentChatRunningItem source,
        Func<bool> isReasoningVisible,
        Func<bool> isCurrentGeneration,
        IChatOutputHtmlSink sink,
        Dictionary<string, RenderSlot> sharedSlotByCallId,
        IToolVisualizerFactory? toolFactory = null,
        IAgentStatusSink? statusSink = null,
        bool ownsFrozenContents = false)
    {
        ArgumentNullException.ThrowIfNull(isReasoningVisible);
        ArgumentNullException.ThrowIfNull(isCurrentGeneration);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(sharedSlotByCallId);
        this.ElementId = elementId;
        this.Source = source;
        this.isReasoningVisible = isReasoningVisible;
        this.isCurrentGeneration = isCurrentGeneration;
        this.sink = sink;
        this.sharedSlotByCallId = sharedSlotByCallId;
        this.toolFactory = toolFactory;
        this.statusSink = statusSink;
        this.ownsFrozenContents = ownsFrozenContents;
    }

    public string ElementId { get; }

    public bool IsInserted { get; set; }

    public AgentChatRunningItem? Source { get; private set; }

    internal IReadOnlyList<RenderSlot> MessageSlots => this.messageSlots;
    internal long RemovalRepairVisits => this.transformer is { } current
        ? current.AppendMetadataVisits + current.HeaderReconciliationVisits + current.CallIndexRemovalVisits +
            current.OwnershipMetadataVisits
        : 0;
    internal RenderSlot? FindMessageOccurrence(MessageOccurrence occurrence)
        => this.transformer?.FindMessageOccurrence(occurrence);
    internal void RecordHistoryOwnedGroup(ToolCallGroupHtmlModel group)
        => this.transformer!.HistoryOwnedGroups.Add(group);

    private bool IsActive => Volatile.Read(ref this.disposeState) == 0 && this.isCurrentGeneration();

    /// <summary>The empty container element; messages are appended into it once it is activated.</summary>
    public string BuildHtml() => ChatOutputHtmlRenderer.RenderRunningItemContainer(this.ElementId);

    /// <summary>
    /// Builds the inner message transformer, which appends the current and future messages into the
    /// (now inserted) container. Must be called after the container element has been inserted.
    /// </summary>
    public void Activate()
    {
        if (!this.IsActive || this.Source is null || this.transformer is not null)
        {
            return;
        }

        this.transformer = new ChatMessageHtmlTransformer(
            this.Source.Items,
            this.messageSlots,
            this.sink,
            this.isReasoningVisible,
            containerPath: ChatOutputHtmlRenderer.RunningItemContentsId(this.ElementId),
            elementIdForSourceIndex: localIndex => ChatOutputHtmlRenderer.RunningMessageId(this.ElementId, localIndex),
            groupIdForSourceIndex: localIndex => $"{this.ElementId}-group-{localIndex}",
            sharedSlotByCallId: this.sharedSlotByCallId,
            toolFactory: this.toolFactory,
            statusSink: this.statusSink,
            preloadedCount: 0,
            isRunning: true,
            ownsFrozenContents: this.ownsFrozenContents,
            sourceOwnerId: this.ElementId);
    }

    public void Update(AgentChatRunningItem? source)
    {
        if (!this.IsActive)
        {
            return;
        }

        var previousItems = this.Source?.Items;
        this.Source = source;

        if (this.transformer is null)
        {
            // Recover from a deferred activation: if the item was inserted while its source was
            // null (so Activate() no-opped), build the transformer now that a valid source has
            // arrived. Otherwise streaming updates would be silently dropped forever.
            if (this.IsInserted && source is not null)
            {
                this.Activate();
            }

            return;
        }

        if (ReferenceEquals(previousItems, source?.Items))
        {
            return;
        }

        this.transformer.Dispose();
        this.transformer = null;
        this.messageSlots.Clear();
        this.sink.UpdateContent(
            ChatOutputHtmlRenderer.RunningItemContentsId(this.ElementId),
            ChatOutputUpdateLocation.Replace,
            $"<div class=\"chat-running-contents\" id=\"{ChatOutputHtmlRenderer.RunningItemContentsId(this.ElementId)}\"></div>");
        this.Activate();
    }

    public void Refresh()
    {
        if (!this.IsActive)
        {
            return;
        }

        this.transformer?.RefreshContent();
    }

    /// <summary>
    /// Re-establishes the insertion point after a DOM failure by discarding the current transformer,
    /// clearing message slots, removing any surviving wrapper, and inserting at the same
    /// sibling position. Activates a fresh transformer so subsequent streaming chunks arrive
    /// into the newly-placed contents div without duplicate wrapper ids.
    /// </summary>
    public void ReInsert(
        string containerPath,
        string? previousElementId = null,
        string? nextElementId = null)
    {
        if (!this.IsActive)
        {
            return;
        }

        this.IsInserted = false;
        this.transformer?.Dispose();
        this.transformer = null;
        this.messageSlots.Clear();
        this.sink.RemoveContent(this.ElementId);
        this.sink.UpdateContent(
            previousElementId ?? nextElementId ?? containerPath,
            previousElementId is not null ? ChatOutputUpdateLocation.After :
                nextElementId is not null ? ChatOutputUpdateLocation.Before : ChatOutputUpdateLocation.Append,
            this.BuildHtml());
        this.IsInserted = true;
        this.Activate();
    }

    internal bool OwnsElement(string path)
        => path == this.ElementId ||
           path == ChatOutputHtmlRenderer.RunningItemContentsId(this.ElementId) ||
           this.messageSlots.Any(slot => slot.Model.OwnsElement(path) ||
               slot.Group is { } group &&
               (path == group.GroupId || path.StartsWith(group.GroupId + "-", StringComparison.Ordinal)));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposeState, 1) != 0)
        {
            return;
        }

        var currentTransformer = this.transformer;
        this.transformer = null;
        currentTransformer?.Dispose();
        this.messageSlots.Clear();
        this.Source = null;
        this.IsInserted = false;
    }
}

/// <summary>Transforms the running-items source collection into <see cref="RunningChatItemHtmlModel"/> instances.</summary>
internal sealed class RunningChatItemsHtmlTransformer : CollectionTransformer<AgentChatRunningItem, RunningChatItemHtmlModel>
{
    private readonly IChatOutputHtmlSink sink;
    private readonly Func<bool> isReasoningVisible;
    private readonly Func<int> nextId;
    private readonly string generationId;
    private readonly Func<bool> isCurrentGeneration;
    private readonly Dictionary<string, RenderSlot> sharedSlotByCallId;
    private readonly IToolVisualizerFactory? toolFactory;
    private readonly IAgentStatusSink? statusSink;
    private readonly bool ownsFrozenContents;
    private int disposeState;

    public RunningChatItemsHtmlTransformer(
        IReadOnlyList<AgentChatRunningItem> source,
        List<RunningChatItemHtmlModel> target,
        IChatOutputHtmlSink sink,
        Func<bool> isReasoningVisible,
        Func<int> nextId,
        string generationId,
        Func<bool> isCurrentGeneration,
        Dictionary<string, RenderSlot> sharedSlotByCallId,
        IToolVisualizerFactory? toolFactory = null,
        IAgentStatusSink? statusSink = null,
        bool ownsFrozenContents = false)
        : base(source, target)
    {
        ArgumentNullException.ThrowIfNull(sharedSlotByCallId);
        ArgumentException.ThrowIfNullOrEmpty(generationId);
        ArgumentNullException.ThrowIfNull(isCurrentGeneration);
        this.sink = sink;
        this.isReasoningVisible = isReasoningVisible;
        this.nextId = nextId;
        this.generationId = generationId;
        this.isCurrentGeneration = isCurrentGeneration;
        this.sharedSlotByCallId = sharedSlotByCallId;
        this.toolFactory = toolFactory;
        this.statusSink = statusSink;
        this.ownsFrozenContents = ownsFrozenContents;
        this.ApplyInitialTransform();
    }

    public IReadOnlyList<RunningChatItemHtmlModel> Models => (List<RunningChatItemHtmlModel>)this.Target;

    protected override RunningChatItemHtmlModel Create(AgentChatRunningItem sourceItem)
        => new(
            ChatOutputHtmlRenderer.RunningItemId(this.generationId, this.nextId()),
            sourceItem,
            this.isReasoningVisible,
            this.isCurrentGeneration,
            this.sink,
            this.sharedSlotByCallId,
            this.toolFactory,
            this.statusSink,
            ownsFrozenContents: this.ownsFrozenContents);

    protected override void Update(RunningChatItemHtmlModel target, AgentChatRunningItem sourceItem)
    {
        if (this.IsActive)
        {
            target.Update(sourceItem);
        }
    }

    protected override void OnInsert(int index, RunningChatItemHtmlModel target)
    {
        if (!this.IsActive)
        {
            return;
        }

        this.sink.UpdateContent(
            ChatOutputHtmlRenderer.RunningContainerId,
            ChatOutputUpdateLocation.Append,
            target.BuildHtml());
        target.IsInserted = true;
        target.Activate();
    }

    protected override void OnRemoveAt(int index, RunningChatItemHtmlModel target)
    {
        if (this.IsActive)
        {
            this.sink.RemoveContent(target.ElementId);
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposeState, 1) != 0)
        {
            return;
        }

        base.Dispose();
        var models = this.Target.ToArray();
        this.Target.Clear();
        foreach (var model in models)
        {
            model.Dispose();
        }
    }

    private bool IsActive => Volatile.Read(ref this.disposeState) == 0 && this.isCurrentGeneration();
}

/// <summary>
/// Worker-owned projection of frozen history/running inputs. Ordinary transformers preserve
/// their incremental DOM identities and shared call ownership; large histories use a bounded
/// visible window. The owning model captures input and publishes the prepared operations.
/// </summary>
internal sealed partial class ChatOutputHtmlProjectionState : IDisposable
{
    /// <summary>Maximum number of history items processed in a single off-thread generation chunk.</summary>
    private const int HistoryChunkSize = ChatOutputHtmlModel.HistoryChunkSize;
    private const int HistoryVirtualizationThreshold = ChatOutputHtmlModel.HistoryVirtualizationThreshold;

    private readonly IChatOutputHtmlSink sink;
    private readonly IReadOnlyList<AgentChatHistoryItem> historyItems;
    private readonly IReadOnlyList<AgentChatRunningItem> runningItems;
    private readonly Func<bool> isReasoningVisible;
    private readonly IToolVisualizerFactory? toolFactory;
    private readonly IAgentStatusSink? statusSink;
    private readonly Func<string, string?>? resolveSubAgentId;
    private readonly Action? beforeDispatchHistoryChunk;
    private readonly Func<Task>? historyPopulation;
    private readonly HashSet<string> activeRunIdsAtLoad;
    private readonly Func<bool> isCurrentGeneration;
    private readonly RunningChatItemsHtmlTransformer runningTransformer;
    private readonly List<RenderSlot> historySlots = [];
    private readonly List<RunningChatItemHtmlModel> runningModels = [];
    private readonly Dictionary<AgentChatRunningItem, NotifyCollectionChangedEventHandler> runningItemHandlers = [];
    private readonly Dictionary<string, RenderSlot> sharedSlotByCallId = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource loadCts = new();
    private ChatMessageHtmlTransformer? historyTransformer;
    private ChatMessageHtmlTransformer? transferredHistoryTransformer;
    private bool historyLoading;
    private int idSequence;
    private int disposeState;
    private VirtualChatHistoryProjection? virtualHistory;
    private bool virtualTransitionRequested;
    internal VirtualChatHistoryProjection? VirtualOwner => this.virtualHistory;
    internal void CompleteOwnershipCut()
    {
        if (this.virtualTransitionRequested) this.StartVirtualHistory();
    }
    private Task initialHistoryLoaded = Task.CompletedTask;
    private bool legacyLoaderStarted;
    private IDisposable? projectionCapacity;

    /// <summary>
    /// Task that completes when the history has been fully loaded and the live transformer is ready.
    /// Exposed internally for tests to await before asserting history-related sink state.
    /// </summary>
    internal Task HistoryLoaded => this.virtualHistory?.Initialized ?? this.initialHistoryLoaded;
    internal int LogicalHistoryCount => this.virtualHistory?.Count ?? this.historyItems.Count;
    internal long HistoryMetadataVisits => this.virtualHistory?.MetadataVisits ?? this.historyItems.Count;
    internal long HistoryFullFragmentCharacters => this.virtualHistory?.FullFragmentCharacters ?? 0;
    internal long HistoryGroupSummaryCharacters => this.virtualHistory?.GroupSummaryCharacters ?? 0;
    internal Task DrainHistoryAsync() => this.virtualHistory?.DrainAsync() ?? this.HistoryLoaded;
    internal Task DrainHistoryInputAsync() => this.virtualHistory?.DrainInputAsync() ?? this.HistoryLoaded;
    internal Task HistoryProjectionSettled => this.virtualHistory?.Settled ?? this.initialHistoryLoaded;
    internal Task ProjectionCapacityAvailable() => this.virtualHistory?.CapacityAvailable() ?? Task.CompletedTask;
    internal Task NavigateHistoryAsync(int index) => this.virtualHistory?.NavigateAsync(index) ?? Task.CompletedTask;
    internal Task ViewportHistoryAsync(int ordinal, long request, string[] retained, string catalogue)
        => this.virtualHistory?.ViewportAsync(ordinal, request, retained, catalogue)
            ?? Task.FromException(new InvalidOperationException("The history viewport has no canonical owner."));
    internal Task<int> FindHistoryAsync(string text, int start, bool metadataOnly = false)
        => this.virtualHistory?.FindAsync(text, start, metadataOnly) ?? Task.FromResult(-1);
    internal Task<int> NavigateToolPayloadAsync(Phantom.Workspaces.Llm.Interfaces.AgentDisplayToolPayloadReference reference)
        => this.virtualHistory?.NavigateToolPayloadAsync(reference) ?? Task.FromResult(-1);

    /// <summary>Exposed internally for tests that assert publication/cancellation invariants.</summary>
    internal IReadOnlyList<RenderSlot> HistorySlots => this.virtualHistory?.VisibleSlots ?? this.historySlots;

    /// <summary>Exposed internally for tests that assert publication/cancellation invariants.</summary>
    internal IReadOnlyDictionary<string, RenderSlot> SharedSlotByCallId => this.sharedSlotByCallId;

    /// <summary>Exposed internally for tests that assert running-target lifetime invariants.</summary>
    internal IReadOnlyList<RunningChatItemHtmlModel> RunningModels => this.runningModels;

    internal string GenerationId { get; }

    internal ChatOutputHtmlProjectionState(
        string generationId,
        Func<bool> isCurrentGeneration,
        IReadOnlyList<AgentChatHistoryItem> historyItems,
        IReadOnlyList<AgentChatRunningItem> runningItems,
        Func<bool> isReasoningVisible,
        IChatOutputHtmlSink sink,
        IToolVisualizerFactory? toolFactory = null,
        IAgentStatusSink? statusSink = null,
        Func<string, string?>? resolveSubAgentId = null,
        Action? beforeDispatchHistoryChunk = null,
        Func<Task>? historyPopulation = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(generationId);
        ArgumentNullException.ThrowIfNull(isCurrentGeneration);
        ArgumentNullException.ThrowIfNull(historyItems);
        ArgumentNullException.ThrowIfNull(runningItems);
        ArgumentNullException.ThrowIfNull(isReasoningVisible);
        ArgumentNullException.ThrowIfNull(sink);

        this.GenerationId = generationId;
        this.isCurrentGeneration = isCurrentGeneration;
        this.historyItems = historyItems;
        this.runningItems = runningItems;
        this.sink = sink;
        this.isReasoningVisible = isReasoningVisible;
        this.toolFactory = toolFactory;
        this.statusSink = statusSink;
        this.resolveSubAgentId = resolveSubAgentId;
        this.beforeDispatchHistoryChunk = beforeDispatchHistoryChunk;
        this.historyPopulation = historyPopulation;
        this.activeRunIdsAtLoad = runningItems.Where(item => item?.AssistantRunId is not null)
            .Select(item => item.AssistantRunId!).ToHashSet(StringComparer.Ordinal);

        // The source is frozen and owned by this worker, not a live foreground collection.
        var snapshot = historyItems.Count > HistoryVirtualizationThreshold
            ? new List<AgentChatHistoryItem>() : new List<AgentChatHistoryItem>(historyItems);
        this.historyLoading = true;

        if (historyItems is INotifyCollectionChanged historyChanged)
        {
            historyChanged.CollectionChanged += this.OnHistoryCollectionChanged;
        }

        this.runningTransformer = new RunningChatItemsHtmlTransformer(
            runningItems,
            this.runningModels,
            this.sink,
            isReasoningVisible,
            this.NextId,
            generationId,
            () => this.IsActive,
            this.sharedSlotByCallId,
            toolFactory,
            this.statusSink,
            ownsFrozenContents: true);

        if (runningItems is INotifyCollectionChanged runningChanged)
        {
            runningChanged.CollectionChanged += this.OnRunningCollectionChanged;
        }

        this.SyncRunningItemSubscriptions();
        foreach (var model in this.runningModels)
            if (model.Source is { } owner) this.runningModelsByOwner.Add(owner, model);

        var loadToken = this.loadCts.Token;

        if (historyItems.Count > HistoryVirtualizationThreshold)
            this.StartVirtualHistory();
        else
        {
            this.legacyLoaderStarted = true;
            this.LoadHistoryChunks(snapshot, loadToken);
        }
    }

    internal void StartDisplayHistory(int snapshotCount)
    {
        if (this.virtualHistory is not null)
            throw new InvalidOperationException("Bounded history already owns its canonical actor.");
        this.historyTransformer?.DetachForVirtualOwnership();
        this.transferredHistoryTransformer = this.historyTransformer;
        this.historyTransformer = null;
        try { this.loadCts.Cancel(); }
        catch (ObjectDisposedException) { }
        this.virtualHistory = new VirtualChatHistoryProjection(
            this.historyItems.ToArray(), this.GenerationId, () => this.IsActive, this.isReasoningVisible(),
            this.runningItems.Where(item => item.AssistantRunId is not null)
                .Select(item => item.AssistantRunId!).ToHashSet(StringComparer.Ordinal),
            this.sink, this.toolFactory, this.statusSink, this.resolveSubAgentId,
            Task.CompletedTask, importedSlots: this.historySlots.ToArray(), promote: this.StageHistoryPromotion,
            requiresGraphHandoff: true, sourceSnapshotCount: snapshotCount, sourceMode: true);
        this.historyLoading = false;
    }

    private void StartVirtualHistory()
    {
        if (this.virtualHistory is not null || !this.IsActive) return;
        this.virtualTransitionRequested = false;
        this.historyTransformer?.DetachForVirtualOwnership();
        this.transferredHistoryTransformer = this.historyTransformer;
        this.historyTransformer = null;
        try { this.loadCts.Cancel(); }
        catch (ObjectDisposedException) { }
        this.virtualHistory = new VirtualChatHistoryProjection(
            this.historyItems.ToArray(),
            this.GenerationId, () => this.IsActive, this.isReasoningVisible(),
            this.runningItems.Where(item => item.AssistantRunId is not null).Select(item => item.AssistantRunId!).ToHashSet(StringComparer.Ordinal),
            this.sink, this.toolFactory, this.statusSink, this.resolveSubAgentId,
            this.historyPopulation?.Invoke() ?? Task.CompletedTask,
            this.historySlots.ToArray(), this.StageHistoryPromotion, requiresGraphHandoff: true);
        this.historyLoading = false;
        if (this.historyItems is IAgentChatHistoryProjectionSource source)
            this.projectionCapacity = source.RegisterProjectionCapacity(this.virtualHistory.CapacityAvailable);
    }

    /// <summary>
    /// Complete precomputed rendering state for a history snapshot: one slot per item (in snapshot
    /// order), a single call-id lookup spanning the whole snapshot, and newest-first chunk ranges.
    /// Built entirely off-thread before any chunk HTML is generated, so cross-chunk tool-result
    /// matching does not depend on chunk processing order.
    /// </summary>
    internal sealed class HistoryRenderPlan
    {
        public required RenderSlot[] Slots { get; init; }

        public required Dictionary<string, RenderSlot> SlotByCallId { get; init; }

        public required IReadOnlyList<(int Start, int End)> Chunks { get; init; }

        internal required Dictionary<ToolCallGroupHtmlModel, List<RenderSlot>> GroupMembers { get; init; }

        internal long ResultOwnershipLookups { get; init; }

        internal long GroupExtractionVisits { get; init; }

        internal long GroupMemberRenderVisits { get; set; }
    }

    /// <summary>
    /// Builds the full render plan for <paramref name="snapshot"/>: creates one slot per item with
    /// history-index element ids, registers every call id, injects fully-matched result-only
    /// messages into their call models, computes global tool-call groups (ids derived from the
    /// first member's history index), and computes newest-first chunk ranges. Performs no sink
    /// operations; callable off the UI thread.
    /// </summary>
    internal static HistoryRenderPlan BuildHistoryRenderPlan(
        IReadOnlyList<AgentChatHistoryItem> snapshot,
        IChatOutputHtmlSink sink,
        Func<bool> isReasoningVisible,
        IToolVisualizerFactory? toolFactory = null,
        IAgentStatusSink? statusSink = null,
        Func<string, string?>? resolveSubAgentId = null,
        Func<string?, bool>? isRunActive = null)
    {
        var slots = new RenderSlot[snapshot.Count];
        var slotByCallId = new Dictionary<string, RenderSlot>(StringComparer.Ordinal);

        // Text projection is pure and dominates very large ordinary transcripts. Keep a bounded
        // two-worker preparation stage; plugin/tool callbacks and ordered call registration stay
        // on the single projection owner below.
        if (snapshot.Count >= 10_000)
        {
            Parallel.For(0, snapshot.Count, new ParallelOptions { MaxDegreeOfParallelism = 2 }, index =>
            {
                var item = snapshot[index];
                if ((item.Role == ChatRole.User || item.Role == ChatRole.Assistant) &&
                    item.Contents.All(content => content.GetType() == typeof(TextContent)))
                    slots[index] = CreateSlot(index);
            });
        }

        RenderSlot CreateSlot(int index)
            => new(new ChatMessageHtmlModel(
                index,
                ChatOutputHtmlRenderer.MessageId(index),
                snapshot[index],
                isReasoningVisible,
                sink,
                toolFactory,
                statusSink,
                resolveSubAgentId));

        // Pass 1: create slots and register call ids across the whole snapshot.
        for (var i = 0; i < snapshot.Count; i++)
        {
            var slot = slots[i] ?? CreateSlot(i);
            slots[i] = slot;

            if (isRunActive?.Invoke(snapshot[i].AssistantRunId) == true)
            {
                slot.HasDomElement = false;
                continue;
            }
            foreach (var content in snapshot[i].Contents)
            {
                if (content is FunctionCallContent call && call.CallId is not null)
                {
                    slotByCallId[call.CallId] = slot;
                }
            }
        }

        // Pass 2: suppress diagnostics and inject fully-matched result-only messages; also suppress
        // any message that renders no visible content so it neither emits an empty bubble nor breaks
        // tool-call grouping.
        var lastVisibleBarrier = -1;
        long resultOwnershipLookups = 0;
        for (var i = 0; i < snapshot.Count; i++)
        {
            var item = snapshot[i];
            if (isRunActive?.Invoke(item.AssistantRunId) == true)
            {
                continue;
            }

            if (!ChatMessageHtmlTransformer.IsToolResultOnlyItem(item))
            {
                if (slots[i].Model.ProducesNoVisibleContent)
                {
                    slots[i].HasDomElement = false;
                }
                if (slots[i].HasDomElement && !slots[i].Model.IsToolCallOnly)
                    lastVisibleBarrier = i;

                continue;
            }

            List<(RenderSlot MatchedSlot, FunctionResultContent Result)>? matches = null;
            var allMatched = true;
            foreach (var content in item.Contents)
            {
                var result = (FunctionResultContent)content;
                resultOwnershipLookups++;
                if (result.CallId is null || !slotByCallId.TryGetValue(result.CallId, out var matchedSlot) ||
                    item.AssistantRunId is not null && matchedSlot.Model.Source.AssistantRunId is not null &&
                    item.AssistantRunId != matchedSlot.Model.Source.AssistantRunId ||
                    matchedSlot.Model.SourceIndex >= i ||
                    lastVisibleBarrier > matchedSlot.Model.SourceIndex)
                {
                    allMatched = false;
                    break;
                }

                (matches ??= []).Add((matchedSlot, result));
            }

            if (!allMatched || matches is null)
            {
                if (slots[i].HasDomElement && !slots[i].Model.IsToolCallOnly)
                    lastVisibleBarrier = i;
                continue;
            }

            ChatMessageHtmlTransformer.ApplyMatchedResults(matches);

            slots[i].HasDomElement = false;
        }

        // Pass 3: use explicit run boundaries where available; legacy messages retain contiguous grouping.
        var predecessors = HistoryGroupingIndex.Build(snapshot,
            slots.Select(ChatMessageHtmlTransformer.IsGroupingTransparent).ToArray());
        for (var i = 0; i < snapshot.Count; i++)
        {
            if (!slots[i].HasDomElement || !slots[i].Model.IsToolCallOnly)
            {
                continue;
            }

            var previousIndex = predecessors[i];
            var groupablePredecessor = previousIndex >= 0 &&
                (slots[previousIndex].Group is not null || slots[previousIndex].Model.IsToolCallOnly)
                ? slots[previousIndex] : null;

            if (groupablePredecessor is null)
            {
                if (snapshot[i].AssistantRunId is not null)
                {
                    slots[i].Model.SetIsInsideMessageLevelToolGroup(true, emit: false);
                    slots[i].Group = new ToolCallGroupHtmlModel(
                        i, ChatOutputHtmlRenderer.ToolGroupId(i), sink, slots[i].Model);
                    slots[i].IsTopLevelFirstGroupMember = true;
                }
                continue;
            }

            if (groupablePredecessor.Group is { } existingGroup)
            {
                slots[i].Model.SetIsInsideMessageLevelToolGroup(true, emit: false);
                existingGroup.AppendItemStateOnly(slots[i].Model);
                slots[i].Group = existingGroup;
            }
            else
            {
                var firstIndex = groupablePredecessor.Model.SourceIndex;
                groupablePredecessor.Model.SetIsInsideMessageLevelToolGroup(true, emit: false);
                slots[i].Model.SetIsInsideMessageLevelToolGroup(true, emit: false);
                var group = new ToolCallGroupHtmlModel(
                    firstIndex,
                    ChatOutputHtmlRenderer.ToolGroupId(firstIndex),
                    sink,
                    groupablePredecessor.Model);
                groupablePredecessor.Group = group;
                groupablePredecessor.IsTopLevelFirstGroupMember = true;
                group.AppendItemStateOnly(slots[i].Model);
                slots[i].Group = group;
            }
        }

        ContiguousToolContext toolContext = default;
        foreach (var slot in slots)
        {
            toolContext = ContiguousToolOwnership.Reconcile(slot, toolContext, emit: false);
            slot.ContiguousAfter = toolContext;
        }

        // Pass 4: collapse consecutive same-role runs into a single header (#1222). Mirrors
        // ChatMessageHtmlTransformer.ReconcileRoleHeaders but operates on the plan before chunk
        // HTML is generated; runs off the UI thread and never emits sink operations.
        string? previousRole = null;
        for (var i = 0; i < slots.Length; i++)
        {
            var slot = slots[i];
            if (!slot.HasDomElement)
            {
                continue;
            }

            string effectiveRole;
            if (slot.Group is { } g)
            {
                if (!slot.IsTopLevelFirstGroupMember)
                {
                    continue;
                }

                g.SetSuppressRoleHeader(true, emit: false);
                continue;
            }
            else
            {
                effectiveRole = snapshot[i].Role.Value;
                if (string.Equals(effectiveRole, "tool", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var suppress = string.Equals(previousRole, effectiveRole, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(effectiveRole, "system", StringComparison.OrdinalIgnoreCase);
                slot.Model.SetSuppressRoleHeader(suppress, emit: false);
            }

            previousRole = effectiveRole;
        }

        var groupMembers = new Dictionary<ToolCallGroupHtmlModel, List<RenderSlot>>();
        foreach (var slot in slots)
        {
            if (slot.Group is not { } group)
                continue;
            if (!groupMembers.TryGetValue(group, out var members))
                groupMembers[group] = members = [];
            members.Add(slot);
        }
        return new HistoryRenderPlan
        {
            Slots = slots,
            SlotByCallId = slotByCallId,
            Chunks = ComputeChunkRanges(snapshot),
            GroupMembers = groupMembers,
            ResultOwnershipLookups = resultOwnershipLookups,
            GroupExtractionVisits = slots.Length,
        };
    }

    /// <summary>
    /// Generates the HTML blob for plan slots in <c>[start, end)</c>. Slots without a DOM element
    /// are skipped; a group is emitted once (wrapping all member message HTML intact, so later
    /// per-content diffs can target the nested ids); everything else is emitted standalone.
    /// Never invokes <c>OnInsert</c> and never emits sink operations. Callable off the UI thread.
    /// </summary>
    internal static string GenerateHistoryChunk(HistoryRenderPlan plan, int start, int end)
    {
        var builder = new StringBuilder();
        for (var i = start; i < end; i++)
        {
            var slot = plan.Slots[i];
            if (!slot.HasDomElement)
            {
                continue;
            }

            if (slot.Group is { } group)
            {
                slot.Model.IsInserted = true;
                if (!slot.IsTopLevelFirstGroupMember)
                {
                    continue;
                }

                var body = new StringBuilder();
                var postGroup = new StringBuilder();
                foreach (var member in plan.GroupMembers[group])
                {
                    plan.GroupMemberRenderVisits++;
                    body.Append(member.Model.BuildGroupedMemberHtml());
                    postGroup.Append(member.Model.BuildGroupedMemberPostGroupHtml());
                    member.Model.IsInserted = true;
                }

                builder.Append(group.BuildHtml(body.ToString(), postGroup.ToString()));
            }
            else
            {
                builder.Append(slot.Model.BuildHtml());
                slot.Model.IsInserted = true;
            }
        }

        return builder.ToString();
    }

    private void LoadHistoryChunks(
        List<AgentChatHistoryItem> snapshot,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!this.IsActive)
            {
                return;
            }

            // Phase B: build the complete render plan off-thread before any chunk is generated.
            // Nothing is published to this model until every chunk has been delivered.
            var plan = BuildHistoryRenderPlan(
                snapshot,
                this.sink,
                this.isReasoningVisible,
                this.toolFactory,
                this.statusSink,
                this.resolveSubAgentId,
                runId => runId is not null && this.activeRunIdsAtLoad.Contains(runId));

            var scrolled = false;

            // Chunks are ordered newest-first so the user sees the most recent content immediately;
            // each chunk blob is prepended to the persistent history container, causing older chunks
            // to naturally stack in above previously-inserted ones.
            foreach (var (start, end) in plan.Chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!this.IsActive)
                {
                    return;
                }

                var chunkHtml = GenerateHistoryChunk(plan, start, end);
                this.beforeDispatchHistoryChunk?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                if (!this.IsActive)
                {
                    return;
                }

                if (chunkHtml.Length == 0)
                {
                    continue;
                }

                var scrollAfterThisChunk = !scrolled;
                scrolled = true;

                this.sink.UpdateContent(
                    ChatOutputHtmlRenderer.HistoryContainerId,
                    ChatOutputUpdateLocation.Prepend,
                    chunkHtml);
                if (scrollAfterThisChunk)
                    this.sink.ScrollToBottom();
            }

            // The owned source cannot advance during this worker operation. Later captured
            // deltas are applied to it in order after the baseline transformer is installed.
            if (cancellationToken.IsCancellationRequested || !this.IsActive)
                return;
            this.historySlots.AddRange(plan.Slots);
            foreach (var (callId, slot) in plan.SlotByCallId)
                this.sharedSlotByCallId[callId] = slot;

            this.historyTransformer = new ChatMessageHtmlTransformer(
                this.historyItems,
                this.historySlots,
                this.sink,
                this.isReasoningVisible,
                containerPath: ChatOutputHtmlRenderer.HistoryContainerId,
                elementIdForSourceIndex: ChatOutputHtmlRenderer.MessageId,
                groupIdForSourceIndex: ChatOutputHtmlRenderer.ToolGroupId,
                sharedSlotByCallId: this.sharedSlotByCallId,
                toolFactory: this.toolFactory,
                statusSink: this.statusSink,
                resolveSubAgentId: this.resolveSubAgentId,
                preloadedCount: snapshot.Count,
                isRunActive: this.IsAssistantRunActive,
                suppressedAtLoad: this.activeRunIdsAtLoad);
            this.historyTransformer.RefreshActiveRuns();
            this.historyLoading = false;

        }
        catch (OperationCanceledException)
        {
            // Disposed before loading completed; the plan is discarded without publishing partial
            // slots or call-map entries.
        }
        finally
        {
            this.loadCts.Dispose();
        }
    }

    /// <summary>Re-renders every message (for example, when reasoning visibility toggles).</summary>
    public void Refresh()
    {
        if (!this.IsActive)
        {
            return;
        }

        if (!this.historyLoading)
        {
            this.historyTransformer?.RefreshContent();
        }
        this.virtualHistory?.Refresh(this.isReasoningVisible(),
            this.runningItems.Where(item => item.AssistantRunId is not null).Select(item => item.AssistantRunId!).ToHashSet(StringComparer.Ordinal));

        foreach (var model in this.runningModels)
        {
            model.Refresh();
        }

        this.sink.ScrollToBottom();
    }

    /// <summary>
    /// Called when the browser reports that a DOM command targeting
    /// <paramref name="failedPath"/> was silently dropped because the element did not exist.
    /// Running items recover by rebuilding the affected container at its sibling position
    /// via <see cref="RunningChatItemHtmlModel.ReInsert"/>; history-side
    /// failures recover through <see cref="ChatMessageHtmlTransformer.RepairFailedElement"/>,
    /// which re-emits the affected slot and the rest of the history tail from a still-valid
    /// anchor (or the persistent history container).
    /// </summary>
    public void NotifyInsertionFailed(string failedPath)
    {
        if (!this.IsActive)
        {
            return;
        }

        for (var index = 0; index < this.runningModels.Count; index++)
        {
            var model = this.runningModels[index];
            if (model.OwnsElement(failedPath))
            {
                model.ReInsert(
                    ChatOutputHtmlRenderer.RunningContainerId,
                    index > 0 ? this.runningModels[index - 1].ElementId : null,
                    index + 1 < this.runningModels.Count ? this.runningModels[index + 1].ElementId : null);
                return;
            }
        }

        this.historyTransformer?.RepairFailedElement(failedPath);
        this.virtualHistory?.Refresh(this.isReasoningVisible(),
            this.runningItems.Where(item => item.AssistantRunId is not null).Select(item => item.AssistantRunId!).ToHashSet(StringComparer.Ordinal), force: true);
    }

    /// <summary>
    /// Returns a list of <c>(Start, End)</c> index ranges for chunks of <paramref name="snapshot"/>,
    /// newest-first. Each raw cut point (a multiple of <see cref="HistoryChunkSize"/> from the end)
    /// is snapped backward past any contiguous tool-related run it falls inside, ensuring that tool-call
    /// groups and their results are never split across independently generated chunks.
    ///
    /// <para>In pathological cases (e.g. a conversation consisting entirely of tool calls), snapping may
    /// produce a single chunk covering the entire snapshot. This is intentional: the whole run must be
    /// processed together for correct grouping.</para>
    /// </summary>
    internal static IReadOnlyList<(int Start, int End)> ComputeChunkRanges(
        IReadOnlyList<AgentChatHistoryItem> snapshot)
    {
        var chunks = new List<(int Start, int End)>();
        var i = snapshot.Count;
        while (i > 0)
        {
            var rawStart = Math.Max(0, i - HistoryChunkSize);
            var start = SnapCutPoint(snapshot, rawStart);
            chunks.Add((start, i));
            i = start;
        }

        return chunks;
    }

    private static int SnapCutPoint(IReadOnlyList<AgentChatHistoryItem> snapshot, int rawCut)
    {
        var k = rawCut;
        if (k < snapshot.Count && snapshot[k].AssistantRunId is { } runId)
        {
            while (k > 0 && snapshot[k - 1].AssistantRunId == runId)
            {
                k--;
            }
        }
        while (k > 0 && IsToolRelated(snapshot[k - 1]))
        {
            k--;
        }

        return k;
    }

    private static bool IsToolRelated(AgentChatHistoryItem item)
    {
        if (item.Contents.Count == 0)
        {
            return false;
        }

        var allCalls = true;
        var allResults = true;
        foreach (var content in item.Contents)
        {
            if (content is not FunctionCallContent) { allCalls = false; }
            if (content is not FunctionResultContent) { allResults = false; }
        }

        return allCalls || allResults;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposeState, 1) != 0)
        {
            return;
        }

        try
        {
            this.loadCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (this.historyItems is INotifyCollectionChanged historyChanged)
        {
            historyChanged.CollectionChanged -= this.OnHistoryCollectionChanged;
        }

        if (this.runningItems is INotifyCollectionChanged runningChanged)
        {
            runningChanged.CollectionChanged -= this.OnRunningCollectionChanged;
        }

        foreach (var pair in this.runningItemHandlers)
        {
            pair.Key.Items.CollectionChanged -= pair.Value;
        }

        this.runningItemHandlers.Clear();
        this.historyLoading = false;
        this.runningTransformer.Dispose();
        this.historyTransformer?.Dispose();
        this.transferredHistoryTransformer?.Dispose();
        this.transferredHistoryTransformer = null;
        this.historyTransformer = null;
        this.virtualHistory?.Dispose();
        this.projectionCapacity?.Dispose();
        if (!this.legacyLoaderStarted) this.loadCts.Dispose();
    }

    private int NextId() => this.idSequence++;

    private void OnHistoryCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!this.IsActive)
        {
            return;
        }

        if (this.virtualHistory is not null)
        {
            this.virtualHistory.SetPopulation(this.historyPopulation?.Invoke() ?? Task.CompletedTask);
            this.virtualHistory.CaptureChange(e, this.historyItems, alreadyFrozen: true);
            return;
        }
        if (e is AgentChatHistoryPromotionEventArgs promotion && this.historyTransformer is not null)
            this.StageHistoryPromotion(promotion);
        if (this.historyItems.Count > HistoryVirtualizationThreshold)
        {
            this.virtualTransitionRequested = true;
            return;
        }

        this.sink.ScrollToBottom();
    }

    private void OnRunningCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!this.IsActive)
        {
            return;
        }

        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            this.runningModelsByOwner.Clear();
            foreach (var model in this.runningModels)
                if (model.Source is { } owner) this.runningModelsByOwner.Add(owner, model);
        }
        else
        {
            if (e.OldItems is not null && e.Action != NotifyCollectionChangedAction.Move)
                foreach (var oldItem in e.OldItems)
                    if (oldItem is AgentChatRunningItem owner) this.runningModelsByOwner.Remove(owner);
            if (e.NewItems is not null && e.Action != NotifyCollectionChangedAction.Move)
                for (var offset = 0; offset < e.NewItems.Count; offset++)
                    if (e.NewItems[offset] is AgentChatRunningItem owner)
                        this.runningModelsByOwner[owner] = this.runningModels[e.NewStartingIndex + offset];
        }
        this.SyncRunningItemSubscriptions();
        this.virtualHistory?.Refresh(this.isReasoningVisible(),
            this.runningItems.Where(item => item.AssistantRunId is not null).Select(item => item.AssistantRunId!).ToHashSet(StringComparer.Ordinal));
        if (e.Action == NotifyCollectionChangedAction.Reset ||
            e.OldItems?.Cast<AgentChatRunningItem?>().Any(item => item?.AssistantRunId is not null) == true)
        {
            this.historyTransformer?.RefreshActiveRuns();
        }
        this.sink.ScrollToBottom();
    }

    private void OnRunningItemMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (this.IsActive)
        {
            this.sink.ScrollToBottom();
        }
    }

    internal void RunningIdentityChanged()
        => this.virtualHistory?.Refresh(this.isReasoningVisible(),
            this.runningItems.Where(item => item.AssistantRunId is not null)
                .Select(item => item.AssistantRunId!).ToHashSet(StringComparer.Ordinal));

    private bool IsAssistantRunActive(string? runId)
        => runId is not null && this.runningItems.Any(item =>
            item is not null && item.AssistantRunId == runId);

    private void SyncRunningItemSubscriptions()
    {
        if (!this.IsActive)
        {
            return;
        }

        var removedItems = this.runningItemHandlers.Keys.Except(this.runningItems).ToArray();
        foreach (var removedItem in removedItems)
        {
            removedItem.Items.CollectionChanged -= this.runningItemHandlers[removedItem];
            this.runningItemHandlers.Remove(removedItem);
        }

        foreach (var runningItem in this.runningItems)
        {
            if (runningItem is null)
            {
                continue;
            }

            if (this.runningItemHandlers.ContainsKey(runningItem))
            {
                continue;
            }

            NotifyCollectionChangedEventHandler handler = this.OnRunningItemMessagesChanged;
            runningItem.Items.CollectionChanged += handler;
            this.runningItemHandlers[runningItem] = handler;
        }
    }

    private bool IsActive
        => Volatile.Read(ref this.disposeState) == 0 && this.isCurrentGeneration();
}
