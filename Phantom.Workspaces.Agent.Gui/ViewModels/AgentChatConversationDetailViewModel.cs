namespace Phantom.Workspaces.Agent.Gui.ViewModels;

public sealed class AgentChatConversationDetailViewModel : ViewModelBase, IDisposable
{
    public AgentChatConversationDetailViewModel(AgentViewModel agent)
    {
        this.OutputContext = agent;
        this.Attach(agent);
    }

    internal AgentChatConversationDetailViewModel(AgentStartupProgress startup)
        => this.OutputContext = startup;

    public AgentViewModel? Agent { get; private set; }
    public object OutputContext { get; private set; }
    public InputQueueViewModel? InputQueue => this.Agent?.InputQueue;

    public AgentChatStatusLineViewModel? StatusLine { get; private set; }

    internal void PublishReady(AgentViewModel agent)
    {
        // Keep this document and its browser control, but let the normal ready renderer
        // bind directly to the agent rather than continuing to render the startup mirror.
        this.OutputContext = agent;
        this.RaisePropertyChanged(nameof(this.OutputContext));
    }

    internal void Attach(AgentViewModel agent)
    {
        if (this.Agent is not null)
            throw new InvalidOperationException("The conversation surface already belongs to a ready agent.");
        this.Agent = agent;
        this.StatusLine = new AgentChatStatusLineViewModel(agent);
        this.RaisePropertyChanged(nameof(this.Agent));
        this.RaisePropertyChanged(nameof(this.StatusLine));
        this.RaisePropertyChanged(nameof(this.InputQueue));
    }

    public void Dispose()
    {
        this.StatusLine?.Dispose();
    }
}
