using Avalonia.Headless.XUnit;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class AgentStartupSurfaceTests
{
    [AvaloniaFact]
    public async Task Ready_AdoptsTheExistingConversationDocumentAndLayoutWithoutRetiringItsSource()
    {
        var definition = AgentDefinitionLoader.LoadAgentFromJson(
            """{"kind":"prompt","name":"surface","model":{"id":"echo","provider":"echo","apiType":"Echo"}}""");
        await using var chat = await AgentFactory.CreateAgentChatAsync(new() { AgentDefinition = definition });
        using var progress = new AgentStartupProgress();
        progress.Observe(chat);
        var layout = progress.DetailLayout;
        var document = progress.DetailDockFactory.ActiveDocument;
        var conversation = progress.Conversation;
        using var logger = new ObservableLoggerFactory();
        await using var agent = new AgentViewModel(new()
        {
            AgentChat = chat,
            DisplayName = "surface",
            Description = "",
            LoggerFactory = logger,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            StartupProgress = progress,
        });
        progress.CompleteReady(agent);

        Assert.Same(layout, agent.DetailLayout);
        Assert.Same(document, agent.DetailDockFactory.ActiveDocument);
        Assert.Same(conversation, agent.ConversationDetail);
        Assert.Same(progress, conversation.OutputContext);
        Assert.Same(agent, progress.ReadyAgent);
        Assert.Same(agent, conversation.Agent);
        Assert.False(progress.IsRetired);
        Assert.Throws<InvalidOperationException>(() => progress.CompleteReady(agent));
        var retained = progress.History.ToArray();
        progress.Report("late stage", "owner-decision");
        progress.ReportFailure("late failure");
        Assert.Equal(retained, progress.History);
        var message = new AgentChatHistoryItem { Role = Microsoft.Extensions.AI.ChatRole.User };
        chat.History.Add(message);
        Assert.Same(message, progress.History[^1]);
        progress.Dispose();
        Assert.True(progress.IsRetired);
        Assert.Throws<ObjectDisposedException>(() => progress.CompleteReady(agent));
        Assert.Empty(progress.RunningItems);
    }
}
