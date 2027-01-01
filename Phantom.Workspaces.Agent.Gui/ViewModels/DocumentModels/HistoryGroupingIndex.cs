using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal static class HistoryGroupingIndex
{
    internal static int[] Build(IReadOnlyList<AgentChatHistoryItem> items, bool[] transparent)
    {
        var context = new string?[items.Count];
        string? adjacent = null;
        for (var index = 0; index < items.Count; index++)
        {
            context[index] = adjacent;
            adjacent = NextContext(items[index], transparent[index], adjacent);
        }
        adjacent = null;
        for (var index = items.Count - 1; index >= 0; index--)
        {
            var item = items[index];
            context[index] = item.AssistantRunId ??
                (item.Role == ChatRole.Assistant && transparent[index] && context[index] == adjacent
                    ? adjacent : null);
            adjacent = NextContext(item, transparent[index], adjacent);
        }
        var predecessors = new int[items.Count];
        var previous = -1;
        string? previousRun = null;
        for (var index = 0; index < items.Count; index++)
        {
            if (items[index].Role == ChatRole.User || context[index] != previousRun) previous = -1;
            predecessors[index] = previous;
            if (!transparent[index]) previous = index;
            previousRun = context[index];
        }
        return predecessors;
    }

    private static string? NextContext(AgentChatHistoryItem item, bool transparent, string? previous)
        => item.Role == ChatRole.User || item.Role == ChatRole.System ? null :
            item.AssistantRunId ?? (transparent ? previous : null);
}
