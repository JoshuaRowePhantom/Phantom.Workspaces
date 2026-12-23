using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using Phantom.Workspaces.Llm;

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
    public object OutputContext { get; }
    public bool IsReady => this.Agent is not null;
    private IAgentChat? startupChat;
    private InputQueueViewModel? startupInputQueue;
    private TaskScheduler? startupScheduler;
    public InputQueueViewModel? InputQueue => this.Agent?.InputQueue ?? this.startupInputQueue;
    public bool IsInputGated => this.Agent?.IsInputGated ?? this.startupChat?.Modals.Count > 0;

    internal void ObserveStartupInput(IAgentChat chat, TaskScheduler foregroundScheduler)
    {
        if (this.Agent is not null || ReferenceEquals(this.startupChat, chat)) return;
        this.RetireStartupInput();
        this.startupChat = chat;
        this.startupScheduler = foregroundScheduler;
        chat.InformationChanged += this.StartupInformationChanged;
        this.UpdateStartupInput(chat, foregroundScheduler);
        ((INotifyCollectionChanged)chat.Modals).CollectionChanged += this.StartupModalsChanged;
        this.NotifyRuntimeBindingChanged();
    }

    private void UpdateStartupInput(IAgentChat chat, TaskScheduler foregroundScheduler)
    {
        if (chat.Information.AcceptsUserInput && this.startupInputQueue is null)
        {
            var input = new InputQueueViewModel(new InputQueueViewModelOptions
            {
                AgentChat = chat,
                ForegroundScheduler = foregroundScheduler,
            });
            input.DefaultComposer.RequireSlashCommandRouting = true;
            this.startupInputQueue = input;
        }
        else if (!chat.Information.AcceptsUserInput)
        {
            this.startupInputQueue?.Dispose();
            this.startupInputQueue = null;
        }
    }

    private async void StartupInformationChanged(object? sender, EventArgs args)
    {
        if (this.startupChat is not { } chat || this.startupScheduler is not { } scheduler) return;
        if (!ReferenceEquals(sender, chat)) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!ReferenceEquals(this.startupChat, chat)) return;
            this.UpdateStartupInput(chat, scheduler);
            this.NotifyRuntimeBindingChanged();
        });
    }

    internal InputQueueViewModel? BorrowStartupInput(IAgentChat chat)
        => ReferenceEquals(this.startupChat, chat) ? this.startupInputQueue : null;

    private void StartupModalsChanged(object? sender, NotifyCollectionChangedEventArgs args)
        => this.RaisePropertyChanged(nameof(this.IsInputGated));

    private void AgentPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(AgentViewModel.IsInputGated))
            this.RaisePropertyChanged(nameof(this.IsInputGated));
    }

    internal void RetireStartupInput()
    {
        if (this.startupChat is { } chat)
        {
            ((INotifyCollectionChanged)chat.Modals).CollectionChanged -= this.StartupModalsChanged;
            chat.InformationChanged -= this.StartupInformationChanged;
        }
        this.startupChat = null;
        this.startupScheduler = null;
        this.startupInputQueue?.Dispose();
        this.startupInputQueue = null;
    }

    public AgentChatStatusLineViewModel? StatusLine { get; private set; }

    internal void Attach(AgentViewModel agent)
    {
        if (this.Agent is not null)
            throw new InvalidOperationException("The conversation surface already belongs to a ready agent.");
        // The successful ready owner takes the same queue, including its draft and receipts.
        if (ReferenceEquals(this.startupInputQueue, agent.InputQueue)) this.startupInputQueue = null;
        this.RetireStartupInput();
        this.Agent = agent;
        agent.PropertyChanged += this.AgentPropertyChanged;
        this.StatusLine = new AgentChatStatusLineViewModel(agent);
        this.NotifyRuntimeBindingChanged();
    }

    internal void NotifyRuntimeBindingChanged()
    {
        this.RaisePropertyChanged(nameof(this.Agent));
        this.RaisePropertyChanged(nameof(this.StatusLine));
        this.RaisePropertyChanged(nameof(this.InputQueue));
        this.RaisePropertyChanged(nameof(this.IsReady));
        this.RaisePropertyChanged(nameof(this.IsInputGated));
    }

    internal void DetachForRuntimeReplacement(AgentViewModel original)
    {
        if (!ReferenceEquals(this.Agent, original))
            throw new InvalidOperationException("Runtime replacement does not own the retained conversation.");
        this.StatusLine?.Dispose();
        this.StatusLine = null;
        original.PropertyChanged -= this.AgentPropertyChanged;
        this.Agent = null;
    }

    public void Dispose()
    {
        this.RetireStartupInput();
        if (this.Agent is { } agent) agent.PropertyChanged -= this.AgentPropertyChanged;
        this.StatusLine?.Dispose();
        this.NotifyRuntimeBindingChanged();
    }
}
