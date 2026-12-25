namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class ToolCallGroupHtmlModel
{
    internal sealed record DisplayHistoryAggregate(int Count, IReadOnlyList<string> Names,
        DateTimeOffset? Timestamp, string? AssistantRunId);

    private Func<DisplayHistoryAggregate>? displayHistoryAggregate;
    private Func<IReadOnlyList<string>>? displayHistoryNames;
    private bool updatingDisplayWindow;

    internal void ConfigureDisplayWindow(IReadOnlyList<ChatMessageHtmlModel> models,
        Func<DisplayHistoryAggregate> aggregate, Func<IReadOnlyList<string>> names)
    {
        this.displayHistoryAggregate = aggregate;
        this.displayHistoryNames = names;
        if (this.members.SequenceEqual(models)) return;
        this.updatingDisplayWindow = true;
        try
        {
            this.RemoveMembers(this.members.ToHashSet());
            foreach (var model in models) this.AddMember(model);
        }
        finally { this.updatingDisplayWindow = false; }
    }
}
