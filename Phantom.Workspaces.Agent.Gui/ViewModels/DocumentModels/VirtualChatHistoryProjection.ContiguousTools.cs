using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class VirtualChatHistoryProjection
{
    private readonly SortedSet<int> sourceToolBoundaries = [];

    private static string ContiguousAddress(Entry entry)
        => entry.ImportedSlot?.Model.ElementId ?? $"history-{entry.Identity}";

    private static string ContiguousBoundaryAddress(Entry entry, int boundary)
        => entry.ImportedSlot?.Model.ToolBoundaryAddress(boundary) ??
            ChatMessageHtmlModel.ToolBoundaryAddress(ContiguousAddress(entry), boundary);

    private void ClassifyContiguousBoundary(Entry entry)
    {
        entry.ToolBoundary = entry.Item.AssistantRunId is null ? -1 :
            ChatMessageHtmlModel.LastToolBoundary(entry.Item, this.reasoningVisible);
        if (!this.sourceMode) return;
        if (entry.Visible && entry.ToolBoundary >= 0 ||
            entry.Item.Role == ChatRole.User || entry.Item.Role == ChatRole.System)
            this.sourceToolBoundaries.Add(entry.Position);
        else this.sourceToolBoundaries.Remove(entry.Position);
    }

    private ContiguousToolContext ContiguousBefore(Entry entry)
    {
        if (!this.sourceMode) return entry.ToolContextBefore;
        if (entry.Item.AssistantRunId is not { } run || entry.Item.Role != ChatRole.Assistant) return default;
        var transition = Before(this.sourceRunTransitions, entry.Position + 1);
        var start = transition ?? (this.sourceRunTokens.Count == 0 ? entry.Position : this.sourceRunTokens.Min);
        var boundary = Before(this.sourceToolBoundaries, entry.Position);
        var owner = boundary is { } position && position >= start
            ? this.entries[position] : this.entries[start];
        return new(run, ContiguousBoundaryAddress(owner,
            boundary == owner.Position ? owner.ToolBoundary : -1));
    }

    private void GroupContiguousEntry(Entry entry)
    {
        // Unowned ordinary history cannot participate in a run-scoped tool disclosure. Avoid
        // an extra source enumeration and predecessor lookup for every ordinary restored row.
        if (entry.Item.AssistantRunId is null ||
            entry.Item.Role == ChatRole.User || entry.Item.Role == ChatRole.System ||
            entry.Visible && entry.Item.Role != ChatRole.Assistant)
        {
            entry.ToolContextBefore = default;
            entry.ToolContextAfter = default;
            return;
        }
        var previous = entry.Position > 0 && this.entries.TryGet(entry.Position - 1, out var before)
            ? before!.ToolContextAfter : default;
        entry.ToolContextBefore = previous;
        if (!entry.Visible)
        {
            entry.ToolContextAfter = entry.Item.Role == ChatRole.User || entry.Item.Role == ChatRole.System ||
                entry.Item.AssistantRunId != previous.Run ? default : previous;
            return;
        }
        if (entry.Item.Role != ChatRole.Assistant || entry.Item.AssistantRunId is not { } run)
        {
            entry.ToolContextAfter = default;
            return;
        }
        entry.ToolContextAfter = new(run, entry.ToolBoundary >= 0
            ? ContiguousBoundaryAddress(entry, entry.ToolBoundary)
            : previous.Run == run && previous.Boundary is not null ? previous.Boundary :
                ContiguousBoundaryAddress(entry, -1));
    }
}
