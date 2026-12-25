using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal readonly record struct ContiguousToolContext(string? Run, string? Boundary);

internal sealed partial class ChatMessageHtmlModel
{
    private string? lastToolBoundaryOwner;
    private string? contiguousBoundary;
    private readonly HashSet<ContentBinding> dirtyContiguousBindings =
        new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
    internal long ContiguousBindingVisits { get; private set; }
    internal bool HasInlineToolSegments => this.bindings.Any(binding => binding.IsInlineSegment);
    internal string? FirstContiguousToolOwner => this.source.Role == ChatRole.Assistant && this.source.AssistantRunId is not null
        ? this.bindings.FirstOrDefault(binding => binding.IsTool)?.CanonicalOwner : null;

    internal static string ToolBoundaryAddress(string message, int index) => $"{message}-tool-boundary-{index}";

    internal string ToolBoundaryAddress(int index)
        => index >= 0 && this.ownedContentOccurrences is { } occurrences
            ? $"{this.ElementId}-tool-boundary-occurrence-{occurrences[index].Value}"
            : ToolBoundaryAddress(this.ElementId, index);

    internal ContiguousToolContext ReconcileContiguousTools(ContiguousToolContext previous, bool emit)
    {
        if (this.source.Role != ChatRole.Assistant || this.source.AssistantRunId is not { } run)
            return default;
        var nextBoundary = previous.Run == run && previous.Boundary is { } boundary
            ? boundary : this.ToolBoundaryAddress(-1);
        if (this.contiguousBoundary != nextBoundary)
        {
            this.contiguousBoundary = nextBoundary;
            foreach (var binding in this.bindings)
                ReconcileBinding(binding);
        }
        else
            foreach (var binding in this.dirtyContiguousBindings) ReconcileBinding(binding);
        this.dirtyContiguousBindings.Clear();
        return new(run, this.lastToolBoundaryOwner ?? this.contiguousBoundary);

        void ReconcileBinding(ContentBinding binding)
        {
            this.ContiguousBindingVisits++;
            if (!binding.IsTool) return;
            var owner = this.ToolOwner(binding.ToolBoundaryOwner);
            binding.CanonicalOwner = owner;
            if (emit && binding.IsInlineSegment && binding.PublishedCanonicalOwner != owner)
                this.sink.UpdateContent(binding.ElementId, ChatOutputUpdateLocation.ToolSegmentOwner, owner);
            binding.PublishedCanonicalOwner = owner;
        }
    }

    private string ToolOwner(string? boundary) => boundary ??
        this.contiguousBoundary ?? this.ToolBoundaryAddress(-1);

    private void SetToolBoundary(ContentBinding binding, int boundary)
        => this.SetToolBoundaryOwner(binding, boundary >= 0 ? this.ToolBoundaryAddress(boundary) : null);

    private void SetToolBoundaryOwner(ContentBinding binding, string? boundary)
    {
        binding.IsTool = true;
        // Capture the occurrence address while the source index is authoritative. Indexed result
        // corrections can move a retained boundary without rebuilding its tool bindings.
        binding.ToolBoundaryOwner = boundary;
        binding.CanonicalOwner = this.ToolOwner(boundary);
        this.dirtyContiguousBindings.Add(binding);
    }

    internal static int LastToolBoundary(AgentChatHistoryItem item, bool reasoning)
    {
        var last = -1;
        string? adjacentCall = null;
        for (var index = 0; index < item.Contents.Count; index++)
            if (IsToolBoundary(item.Contents[index], reasoning, ref adjacentCall)) last = index;
        return last;
    }

    private static bool IsToolBoundary(AIContent content, bool reasoning, ref string? adjacentCall)
    {
        if (content is FunctionCallContent call)
        {
            adjacentCall = call.CallId;
            return false;
        }
        if (content is FunctionResultContent result && ChatToolResultEligibility.IsInline(result, adjacentCall))
            return false;
        if (content is UsageContent)
        {
            adjacentCall = null;
            return false;
        }
        if (content is not TextContent text || !string.IsNullOrWhiteSpace(text.Text)) adjacentCall = null;
        return ChatOutputHtmlRenderer.IsContentVisible(content, reasoning);
    }
}

internal static class ContiguousToolOwnership
{
    internal static ContiguousToolContext Reconcile(RenderSlot slot, ContiguousToolContext previous, bool emit)
    {
        if (!slot.HasDomElement)
            return slot.Model.Source.Role == ChatRole.User || slot.Model.Source.Role == ChatRole.System ||
                slot.Model.Source.AssistantRunId != previous.Run ? default : previous;
        var next = slot.Model.ReconcileContiguousTools(previous, emit);
        if (slot.IsTopLevelFirstGroupMember && slot.Model.FirstContiguousToolOwner is { } owner)
            slot.Group?.SetContiguousOwner(owner, emit);
        return next;
    }
}
