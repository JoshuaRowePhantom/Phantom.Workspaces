using System.Collections.ObjectModel;

namespace Phantom.Workspaces.Llm;

/// <summary>
/// A currently-running item with model payload for GUI data templates.
/// </summary>
public sealed class AgentChatRunningItem
{
    internal Guid PresentationOwnerId { get; init; } = Guid.NewGuid();

    public string? AssistantRunId { get; set; }

    internal AgentChatMessageCollection OwnedItems { get; } = [];

    public ObservableCollection<AgentChatHistoryItem> Items => this.OwnedItems;
}
