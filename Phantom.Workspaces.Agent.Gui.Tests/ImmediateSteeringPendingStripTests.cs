using AgentSchema;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ImmediateSteeringPendingStripTests
{
    [AvaloniaFact]
    public async Task ImmediateAdmissionObserverFailure_ShowsExactFailedBodyAndAllowsDismissal()
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var factory = new AgentChatFactory(new InMemoryAgentPersistenceStore(), new AgentServices(), scheduler);
        CopilotSdkChatClient? client = null;
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"observer-failure","model":{"id":"test","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            ConfiguredStore = new InMemoryAgentPersistenceStore(), ForegroundScheduler = scheduler,
            AgentServices = new AgentServices { RunningAgentChatFactory = factory },
            ChatClientFactoryOverride = _ => Task.FromResult<IChatClient>(client!),
        }, created => client = new("gpt-5", "Copilot", null, null, queueManager: created.InputQueueManager));
        var queues = ((IAgentChat)chat).InputQueues;
        var sends = 0;
        using var subscription = client!.SubscribeImmediateQueueSteering((_, _) =>
        {
            sends++;
            return Task.CompletedTask;
        });
        var strip = new InputQueueViewModel(new() { AgentChat = chat, ForegroundScheduler = scheduler });
        var error = new IOException("Sending observer failed");
        void FailSending(object? sender, AgentInputQueueManager.QueueStateChangedEventArgs args)
        {
            if (args.Queue.Items.Any(item => item.DeliveryState == AgentInputDeliveryState.Sending))
                throw error;
        }
        chat.InputQueueManager.QueueStateChanged += FailSending;
        try
        {
            Assert.Same(error, await Record.ExceptionAsync(() => strip.AppendToQueueAsync(
                queues.ImmediateQueue.Snapshot.QueueId, [new TextContent("exact visible unsent body")])));
            await Task.Factory.StartNew(() => { }, CancellationToken.None, TaskCreationOptions.None, scheduler);
            var entry = Assert.Single(Assert.Single(strip.Queues, queue => queue.QueueId == queues.ImmediateQueue.Snapshot.QueueId).Items);
            Assert.Equal("exact visible unsent body", entry.Text);
            Assert.Contains("failed", entry.DeliveryStatus, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Not resent", entry.DeliveryStatus);
            Assert.True(entry.CanRemove);
            Assert.False(entry.CanEdit);
            Assert.Equal(0, sends);
            Assert.DoesNotContain(chat.History, item => item.Role == ChatRole.User);
            Assert.False(chat.InputQueueManager.TryDequeueNextImmediateOrQueued(out _));
            using var successor = client.SubscribeImmediateQueueSteering((_, _) =>
                throw new InvalidOperationException("Failed input must not retry."));
            await client.WaitForImmediateSteeringAsync();
            Assert.Equal(AgentInputQueueCommandStatus.Applied, (await strip.RemoveQueueItemAsync(
                queues.ImmediateQueue.Snapshot.QueueId, entry.ItemId)).Status);
            await Task.Factory.StartNew(() => { }, CancellationToken.None, TaskCreationOptions.None, scheduler);
            Assert.DoesNotContain(strip.Queues, queue => queue.QueueId == queues.ImmediateQueue.Snapshot.QueueId);
            Assert.Equal(0, sends);
        }
        finally { chat.InputQueueManager.QueueStateChanged -= FailSending; }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImmediateDelivery_PendingStripRetainsAcceptedInputUntilReceiptOrSurfacedFailure(bool fail)
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var factory = new AgentChatFactory(new InMemoryAgentPersistenceStore(), new AgentServices(), scheduler);
        CopilotSdkChatClient? client = null;
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"pending-strip","model":{"id":"test","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            ConfiguredStore = new InMemoryAgentPersistenceStore(), ForegroundScheduler = scheduler,
            AgentServices = new AgentServices { RunningAgentChatFactory = factory },
            ChatClientFactoryOverride = _ => Task.FromResult<IChatClient>(client!),
        }, created => client = new("gpt-5", "Copilot", null, null, queueManager: created.InputQueueManager));
        var inputQueues = ((IAgentChat)chat).InputQueues;
        var send = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        using var subscription = client!.SubscribeImmediateQueueSteering((_, _) => { sends++; return send.Task; });
        var strip = new InputQueueViewModel(new() { AgentChat = chat, ForegroundScheduler = scheduler });
        var result = await strip.AppendToQueueAsync(inputQueues.ImmediateQueue.Snapshot.QueueId,
            [new TextContent("accepted composer input")]);
        Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
        await Task.Factory.StartNew(() => { }, CancellationToken.None, TaskCreationOptions.None, scheduler);
        var entry = Assert.Single(Assert.Single(strip.Queues, queue => queue.QueueId == result.QueueId).Items);
        Assert.Equal(result.ItemId, entry.ItemId);
        Assert.Equal("accepted composer input", entry.Text);
        Assert.Contains("not yet confirmed", entry.DeliveryStatus);
        Assert.False(entry.CanEdit);
        Assert.False(entry.CanRemove);
        Assert.DoesNotContain(chat.History, item => item.Role == ChatRole.User);
        var settlement = client.WaitForImmediateSteeringAsync();
        if (fail) send.SetException(new IOException("synthetic ambiguous send failure"));
        else send.SetResult();
        await settlement;
        await Task.Factory.StartNew(() => { }, CancellationToken.None, TaskCreationOptions.None, scheduler);
        if (fail)
        {
            var failed = Assert.Single(Assert.Single(strip.Queues, queue => queue.QueueId == result.QueueId).Items);
            Assert.Same(entry, failed);
            Assert.Contains("Delivery uncertain", failed.DeliveryStatus);
            Assert.Contains("Not resent", failed.DeliveryStatus);
            Assert.True(failed.CanRemove);
            Assert.False(failed.CanEdit);
            Assert.DoesNotContain(chat.History, item => item.Role == ChatRole.User);
            Assert.False(chat.InputQueueManager.TryDequeueNextImmediateOrQueued(out _));
        }
        else
        {
            Assert.DoesNotContain(strip.Queues, queue => queue.QueueId == result.QueueId);
            Assert.Equal("accepted composer input", Assert.IsType<TextContent>(
                Assert.Single(chat.History, item => item.Role == ChatRole.User).Contents[0]).Text);
        }
        using var successor = client.SubscribeImmediateQueueSteering((_, _) => throw new InvalidOperationException("Must not resend."));
        Assert.Equal(1, sends);
    }
}
