using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class AgentStartupSurfaceTests
{
    [AvaloniaFact]
    public async Task Ready_RetainsOutputControlAndBrowserAndUsesTheLiveAgent()
    {
        var definition = AgentDefinitionLoader.LoadAgentFromJson(
            """{"kind":"prompt","name":"surface","model":{"id":"echo","provider":"echo","apiType":"Echo"}}""");
        await using var chat = await AgentFactory.CreateAgentChatAsync(new() { AgentDefinition = definition });
        using var progress = new AgentStartupProgress();
        progress.Observe(chat);
        progress.Report("surface", "ready-publication");
        var layout = progress.DetailLayout;
        var document = progress.DetailDockFactory.ActiveDocument;
        var conversation = progress.Conversation;
        var editor = new AgentChatEditorControl { StartupProgress = progress };
        var window = new Window { Width = 1000, Height = 700, Content = editor };
        var realized = new TaskCompletionSource<AgentChatOutputControl>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLayout(object? sender, EventArgs args)
        {
            if (editor.GetVisualDescendants().OfType<AgentChatOutputControl>().FirstOrDefault() is { } output)
                realized.TrySetResult(output);
        }
        window.LayoutUpdated += OnLayout;
        window.Show();
        try
        {
            Assert.Same(layout, editor.DetailLayout);
            Assert.Same(layout, Assert.Single(editor.GetVisualDescendants().OfType<global::Dock.Avalonia.Controls.DockControl>()).Layout);
            OnLayout(null, EventArgs.Empty);
            var output = await realized.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var browser = Assert.IsAssignableFrom<Control>(output.FindControl<Border>("BrowserHost")!.Child);
            Assert.Same(progress, output.DataContext);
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
            Assert.Same(progress, output.DataContext);
            Assert.True(progress.TryCompleteReady(agent));
            editor.DataContext = agent;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            Assert.Same(layout, agent.DetailLayout);
            Assert.Same(document, agent.DetailDockFactory.ActiveDocument);
            Assert.Same(conversation, agent.ConversationDetail);
            Assert.Same(output, Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>()));
            Assert.Same(browser, output.FindControl<Border>("BrowserHost")!.Child);
            Assert.Same(agent, output.DataContext);
            Assert.Null(progress.ObservedChat);
            Assert.False(progress.TryCompleteReady(agent));
            progress.Report("late stage", "owner-decision");
            progress.ReportFailure("late failure");
            Assert.Empty(progress.RunningItems);
            Assert.Empty(progress.History);
        }
        finally
        {
            window.LayoutUpdated -= OnLayout;
            window.Close();
        }
    }
}
