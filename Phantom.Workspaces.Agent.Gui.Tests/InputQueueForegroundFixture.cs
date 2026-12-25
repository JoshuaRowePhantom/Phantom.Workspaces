using System.ComponentModel;
using AgentSchema;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Testing.Gui;

namespace Phantom.Workspaces.Agent.Gui.Tests;

internal sealed class InputQueueForegroundFixture(
    AgentChat chat,
    TaskScheduler foreground,
    int ownerThread)
{
    private readonly List<InputQueueViewModel> models = [];
    public AgentChat Chat => chat;
    public IAgentInputQueues Queues => ((IAgentChat)chat).InputQueues;
    public static string ReadText(AgentInputItemSnapshot item) =>
        string.Concat(item.Messages.SelectMany(m => m.Contents).OfType<TextContent>().Select(c => c.Text));

    public static async Task RunAsync(
        AgentDefinition definition,
        Func<InputQueueForegroundFixture, Task> scenario)
    {
        using var pump = new SingleThreadPump(installSynchronizationContext: true);
        await pump.PostAsync(async () =>
        {
            var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
            await using var agent = await AgentFactory.CreateAgentChatAsync(new CreateAgentChatRequest
            {
                AgentDefinition = definition,
                ForegroundScheduler = scheduler,
            });
            var fixture = new InputQueueForegroundFixture(agent, scheduler, pump.ThreadId);
            try
            {
                await scenario(fixture);
                Assert.Equal(pump.ThreadId, Environment.CurrentManagedThreadId);
            }
            finally
            {
                foreach (var model in fixture.models)
                    model.Dispose();
            }
            return true;
        });
    }

    public InputQueueViewModel CreateViewModel(IAgentChat? agent = null)
    {
        Assert.Equal(ownerThread, Environment.CurrentManagedThreadId);
        var model = new InputQueueViewModel(new InputQueueViewModelOptions
        {
            AgentChat = agent ?? chat,
            ForegroundScheduler = foreground,
        });
        this.models.Add(model);
        return model;
    }

    public Task<AgentInputQueuesSnapshot> AppendAsync(InputQueueViewModel model, string queueId, string text) =>
        this.AppendAsync(model, queueId, [new TextContent(text)]);

    public Task<AgentInputQueuesSnapshot> AppendAsync(
        InputQueueViewModel model, string queueId, IReadOnlyList<AIContent> contents)
    {
        var priorIds = this.Queues.Snapshot.Queues.Single(q => q.QueueId == queueId).Items.Select(i => i.ItemId).ToHashSet();
        return this.ChangeAsync(
            () => model.AppendToQueue(queueId, contents),
            snapshot => snapshot.Queues.Single(q => q.QueueId == queueId).Items.Any(i => !priorIds.Contains(i.ItemId)));
    }

    public async Task<AgentInputQueuesSnapshot> ChangeAsync(
        Action operation,
        Func<AgentInputQueuesSnapshot, bool> matches)
    {
        Assert.Equal(ownerThread, Environment.CurrentManagedThreadId);
        var revision = this.Queues.Snapshot.Revision;
        var notified = new TaskCompletionSource<AgentInputQueuesSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, EventArgs args)
        {
            Assert.Equal(ownerThread, Environment.CurrentManagedThreadId);
            var snapshot = Assert.IsType<AgentInputQueuesChangedEventArgs>(args).Snapshot;
            if (snapshot.Revision <= revision || !matches(snapshot))
                return;
            // This marker belongs to this matching notification, after the VM's handler.
            // It is not a fixed number of dispatcher passes or an assumed history barrier.
            _ = Task.Factory.StartNew(
                () => notified.TrySetResult(snapshot),
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                foreground);
        }
        this.Queues.Changed += Changed;
        try
        {
            operation();
            return await notified.Task.WaitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            this.Queues.Changed -= Changed;
        }
    }

    public static async Task WaitForEditCompletionAsync(InputQueueEntryViewModel entry)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(entry.IsEditing) && !entry.IsEditing)
                completed.TrySetResult();
        }
        entry.PropertyChanged += Changed;
        try
        {
            if (!entry.IsEditing)
                completed.TrySetResult();
            await completed.Task.WaitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            entry.PropertyChanged -= Changed;
        }
    }
}
