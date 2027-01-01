using AgentSchema;
using GitHub.Copilot;
using Phantom.Workspaces.Llm.Copilot;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class ImmediateSteeringOwnershipTests
{
    [Theory]
    [InlineData("commit")]
    [InlineData("dispose-async")]
    [InlineData("dispose-sync")]
    public async Task ImmediateMultiMessageTerminalRetirement_NeverDispatchesRemainingMessage(string terminal)
    {
        await using var factory = CreateRuntimeFactory();
        var sessionId = new AgentSessionId("immediate-multi-message-terminal");
        await using var lease = await factory.GetOrCreateAsync(sessionId, RuntimeDefinition());
        var chat = lease.LocalAgentChat;
        var client = RuntimeClient(chat);
        var firstSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = new List<string>();
        using var subscription = client.SubscribeImmediateQueueSteering((options, _) =>
        {
            sends.Add(options.Prompt);
            return options.Prompt == "A1" ? firstSend.Task : Task.CompletedTask;
        });
        var result = await Queues(chat).EnqueueAsync(new()
        {
            TargetQueueId = Queues(chat).ImmediateQueue.Snapshot.QueueId,
            Messages = [new(ChatRole.User, "A1"), new(ChatRole.User, "A2")],
            CommandId = Guid.NewGuid(), ExpectedRevision = Queues(chat).Snapshot.Revision,
        });
        Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
        Assert.Equal(["A1"], sends);
        var dispatch = client.WaitForImmediateSteeringAsync(includeSettlement: false);
        var settlement = client.WaitForImmediateSteeringAsync();
        AgentRuntimeQueueCheckpoint? durable = null;
        RunningAgentChatLease? replacement = null;
        try
        {
            if (terminal == "dispose-async")
                await client.DisposeAsync();
            else if (terminal == "dispose-sync")
                client.Dispose();
            else
            {
                replacement = await factory.RestartExactAsync(sessionId, chat, null, (checkpoint, _) =>
                {
                    durable = checkpoint;
                    return ValueTask.CompletedTask;
                });
                Assert.True(chat.InputQueueManager.IsRuntimeHandoffCommitted);
            }
            firstSend.SetResult();
            await dispatch;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => settlement);
            Assert.Equal(["A1"], sends);
            Assert.Empty(UserTexts(chat));
            var retained = Assert.Single(Queues(replacement?.LocalAgentChat ?? chat).ImmediateQueue.Snapshot.Items);
            Assert.Equal(result.ItemId, retained.ItemId);
            Assert.Equal(["A1", "A2"], retained.Messages.Select(message => message.Text));
            if (replacement is not null)
            {
                Assert.Equal(result.ItemId, Assert.Single(durable!.InputQueues.Queues.Single(queue => queue.IsImmediate).Items).ItemId);
                Assert.Equal(AgentInputDeliveryState.DeliveryUncertain, retained.DeliveryState);
                var successor = RuntimeClient(replacement.LocalAgentChat);
                replacement.LocalAgentChat.InputQueueManager.ResumeAfterRuntimeHandoff();
                using var successorSubscription = successor.SubscribeImmediateQueueSteering((options, _) =>
                {
                    sends.Add(options.Prompt);
                    return Task.CompletedTask;
                });
                await EnqueueAsync(replacement.LocalAgentChat, "C");
                await successor.WaitForImmediateSteeringAsync();
                Assert.Equal(["A1", "C"], sends);
                Assert.Equal(["C"], UserTexts(replacement.LocalAgentChat));
            }
            else
            {
                using var successorSubscription = client.SubscribeImmediateQueueSteering((_, _) =>
                    throw new InvalidOperationException("Disposed client must not dispatch."));
                Assert.Equal(["A1"], sends);
            }
        }
        finally
        {
            firstSend.TrySetResult();
            if (replacement is not null) await replacement.DisposeAsync();
        }
    }

    [Fact]
    public async Task ImmediateSubscriptionPublicationFailure_RefreshesFailedSnapshotBeforeDismissal()
    {
        var manager = new AgentInputQueueManager();
        var defaultQueue = new AgentInputQueue(new AgentInputQueue.Parameters
        {
            Priority = 1, Immediacy = AgentInputQueueImmediacy.Queue,
        });
        manager.RegisterInputQueue(defaultQueue);
        using var queues = new LocalAgentInputQueuesAdapter(manager, defaultQueue);
        using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null, queueManager: manager);
        manager.Enqueue(manager.ImmediateQueue,
            [new AgentInputItem { Messages = [new(ChatRole.User, "exact subscription-time body")] }]);
        var error = new IOException("Subscription admission observer failed");
        var sends = 0;
        void FailSending(object? sender, AgentInputQueueManager.QueueStateChangedEventArgs args)
        {
            if (args.Queue.Items.Any(item => item.DeliveryState == AgentInputDeliveryState.Sending))
                throw error;
        }
        manager.QueueStateChanged += FailSending;
        try
        {
            Assert.Same(error, Record.Exception(() => client.SubscribeImmediateQueueSteering((_, _) =>
            {
                sends++;
                return Task.CompletedTask;
            })));
            var failed = Assert.Single(queues.ImmediateQueue.Snapshot.Items);
            Assert.Equal("exact subscription-time body", Assert.Single(failed.Messages).Text);
            Assert.Equal(AgentInputDeliveryState.Failed, failed.DeliveryState);
            Assert.Equal(manager.AggregateRevision, queues.Snapshot.Revision);
            Assert.Equal(AgentInputQueueCommandStatus.Applied, (await queues.RemoveAsync(new()
            {
                QueueId = queues.ImmediateQueue.Snapshot.QueueId, ItemId = failed.ItemId,
                CommandId = Guid.NewGuid(), ExpectedRevision = queues.Snapshot.Revision,
            })).Status);
            Assert.Empty(queues.ImmediateQueue.Snapshot.Items);
            Assert.Equal(0, sends);
        }
        finally { manager.QueueStateChanged -= FailSending; }
    }

    [Fact]
    public async Task ImmediateAdmissionPublicationFailure_RetainsExactUnsentDismissibleFailure()
    {
        var (chat, client) = await CreateChatAsync();
        await using var owner = chat;
        var sends = 0;
        using var subscription = client.SubscribeImmediateQueueSteering((_, _) =>
        {
            sends++;
            return Task.CompletedTask;
        });
        var error = new IOException("Sending observer failed before dispatch");
        void FailSending(object? sender, AgentInputQueueManager.QueueStateChangedEventArgs args)
        {
            if (args.Queue.Items.Any(item => item.DeliveryState == AgentInputDeliveryState.Sending))
                throw error;
        }
        chat.InputQueueManager.QueueStateChanged += FailSending;
        try
        {
            Assert.Same(error, await Record.ExceptionAsync(() => EnqueueAsync(chat, "exact unsent body")));
            Assert.Equal(0, sends);
            Assert.Empty(UserTexts(chat));
            var failed = Assert.Single(Queues(chat).ImmediateQueue.Snapshot.Items);
            Assert.Equal("exact unsent body", Assert.Single(failed.Messages).Text);
            Assert.Equal(AgentInputDeliveryState.Failed, failed.DeliveryState);
            Assert.False(chat.InputQueueManager.TryDequeueNextImmediateOrQueued(out _));
            using var successor = client.SubscribeImmediateQueueSteering((_, _) =>
                throw new InvalidOperationException("Failed admission must not retry."));
            await client.WaitForImmediateSteeringAsync();
            Assert.Equal(AgentInputQueueCommandStatus.Applied, (await Queues(chat).RemoveAsync(new()
            {
                QueueId = Queues(chat).ImmediateQueue.Snapshot.QueueId, ItemId = failed.ItemId,
                CommandId = Guid.NewGuid(), ExpectedRevision = Queues(chat).Snapshot.Revision,
            })).Status);
            Assert.Empty(Queues(chat).ImmediateQueue.Snapshot.Items);
            Assert.Equal(0, sends);
        }
        finally { chat.InputQueueManager.QueueStateChanged -= FailSending; }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ImmediateCompletionDuringFailedCheckpoint_RollbackSettlesAAndOrderedB(
        bool failA, bool admitBEarly)
    {
        await using var factory = CreateRuntimeFactory();
        var sessionId = new AgentSessionId("immediate-checkpoint-rollback");
        await using var lease = await factory.GetOrCreateAsync(sessionId, RuntimeDefinition());
        var chat = lease.LocalAgentChat;
        var client = RuntimeClient(chat);
        var sendA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkpointEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persist = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = new List<string>();
        using var subscription = client.SubscribeImmediateQueueSteering((options, _) =>
        {
            sends.Add(options.Prompt);
            return options.Prompt == "A" ? sendA.Task : Task.CompletedTask;
        });
        var a = await EnqueueAsync(chat, "A");
        if (admitBEarly) await EnqueueAsync(chat, "B");
        var settlement = client.WaitForImmediateSteeringAsync();
        var restarting = factory.RestartExactAsync(sessionId, chat, null, async (checkpoint, _) =>
        {
            Assert.Equal(a.ItemId, checkpoint.InputQueues.Queues.Single(queue => queue.IsImmediate).Items[0].ItemId);
            checkpointEntered.SetResult();
            await persist.Task;
        });
        await checkpointEntered.Task;
        var dispatch = client.WaitForImmediateSteeringAsync(includeSettlement: false);
        if (failA) sendA.SetException(new IOException("A send failed while frozen"));
        else sendA.SetResult();
        await dispatch;
        Assert.False(settlement.IsCompleted);
        Assert.Empty(UserTexts(chat));
        Assert.Equal(AgentInputDeliveryState.Sending, Queues(chat).ImmediateQueue.Snapshot.Items[0].DeliveryState);
        var failure = new IOException("checkpoint persistence failed");
        persist.SetException(failure);
        Assert.Same(failure, await Record.ExceptionAsync(() => restarting));
        await settlement;
        Assert.False(chat.InputQueueManager.IsRuntimeHandoff);
        Assert.Same(chat, Assert.Single(factory.RunningSessions).AgentChat);
        if (!admitBEarly)
        {
            await EnqueueAsync(chat, "B");
            await client.WaitForImmediateSteeringAsync();
        }
        Assert.Equal(["A", "B"], sends);
        Assert.Equal(failA ? ["B"] : ["A", "B"], UserTexts(chat));
        if (failA)
        {
            var failed = Assert.Single(Queues(chat).ImmediateQueue.Snapshot.Items);
            Assert.Equal(a.ItemId, failed.ItemId);
            Assert.Equal(AgentInputDeliveryState.DeliveryUncertain, failed.DeliveryState);
            Assert.Equal(AgentInputQueueCommandStatus.Applied, (await Queues(chat).RemoveAsync(new()
            {
                QueueId = Queues(chat).ImmediateQueue.Snapshot.QueueId, ItemId = failed.ItemId,
                CommandId = Guid.NewGuid(), ExpectedRevision = Queues(chat).Snapshot.Revision,
            })).Status);
        }
        Assert.Empty(Queues(chat).ImmediateQueue.Snapshot.Items);
        using var successor = client.SubscribeImmediateQueueSteering((_, _) =>
            throw new InvalidOperationException("settled inputs must never be resent"));
        Assert.Equal(["A", "B"], sends);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImmediateCommittedHandoff_TransfersTerminalReceiptAndNeverReplaysLateCompletion(bool completeWhileFrozen)
    {
        await using var factory = CreateRuntimeFactory();
        var sessionId = new AgentSessionId("immediate-checkpoint-commit");
        await using var lease = await factory.GetOrCreateAsync(sessionId, RuntimeDefinition());
        var chat = lease.LocalAgentChat;
        var client = RuntimeClient(chat);
        var sendA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkpointEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persist = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = new List<string>();
        using var subscription = client.SubscribeImmediateQueueSteering((options, _) =>
        {
            sends.Add(options.Prompt);
            return options.Prompt == "A" ? sendA.Task : Task.CompletedTask;
        });
        var a = await EnqueueAsync(chat, "A");
        var b = await EnqueueAsync(chat, "B");
        var settlement = client.WaitForImmediateSteeringAsync();
        var dispatch = client.WaitForImmediateSteeringAsync(includeSettlement: false);
        AgentRuntimeQueueCheckpoint? durable = null;
        var restarting = factory.RestartExactAsync(sessionId, chat, null, async (checkpoint, _) =>
        {
            durable = checkpoint;
            checkpointEntered.SetResult();
            await persist.Task;
        });
        await checkpointEntered.Task;
        if (completeWhileFrozen)
        {
            sendA.SetResult();
            await dispatch;
        }
        Assert.False(settlement.IsCompleted);
        Assert.Empty(UserTexts(chat));
        persist.SetResult();
        await using var replacement = await restarting;
        Assert.True(chat.InputQueueManager.IsRuntimeHandoffCommitted);
        if (!completeWhileFrozen) sendA.SetResult();
        await dispatch;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => settlement);
        Assert.Empty(UserTexts(chat));
        Assert.Equal([a.ItemId, b.ItemId], durable!.InputQueues.Queues.Single(queue => queue.IsImmediate)
            .Items.Select(item => item.ItemId));
        var restored = Queues(replacement.LocalAgentChat).ImmediateQueue.Snapshot.Items;
        Assert.Equal([a.ItemId, b.ItemId], restored.Select(item => item.ItemId));
        Assert.All(restored, item => Assert.Equal(AgentInputDeliveryState.DeliveryUncertain, item.DeliveryState));
        var newClient = RuntimeClient(replacement.LocalAgentChat);
        using var successor = newClient.SubscribeImmediateQueueSteering((options, _) =>
        {
            sends.Add(options.Prompt);
            return Task.CompletedTask;
        });
        Assert.Equal(["A", "B"], sends);
        Assert.True(replacement.LocalAgentChat.InputQueueManager.IsRuntimeHandoff);
        replacement.LocalAgentChat.InputQueueManager.ResumeAfterRuntimeHandoff();
        await EnqueueAsync(replacement.LocalAgentChat, "C");
        await newClient.WaitForImmediateSteeringAsync();
        Assert.Equal(["C"], UserTexts(replacement.LocalAgentChat));
        Assert.Equal(["A", "B", "C"], sends);
        Assert.Equal([a.ItemId, b.ItemId], Queues(replacement.LocalAgentChat).ImmediateQueue.Snapshot.Items
            .Select(item => item.ItemId));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task ImmediateSettlement_PrewriteRejectionBecomesRetryableInEncounterOrder(
        bool successorSteering, bool separateQueue, bool successorAmbiguity)
    {
        var queue = new AgentInputQueueManager();
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null, queueManager: queue);
        var a = new AgentInputItem { Messages = [new(ChatRole.User, "A")] };
        var b = new AgentInputItem { Messages = [new(ChatRole.User, "B")] };
        var c = new AgentInputItem { Messages = [new(ChatRole.User, "C")] };
        var sendA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = new List<string>();
        var receipts = new List<ChatMessage>();
        client.SteeringMessageForwarded += receipts.Add;
        using var subscription = client.SubscribeImmediateQueueSteering((options, _) =>
        {
            sends.Add(options.Prompt);
            return options.Prompt == "A" ? sendA.Task : Task.FromException(new CopilotSendNotDispatchedException());
        });

        var cQueue = separateQueue
            ? new AgentInputQueue(new AgentInputQueue.Parameters { Immediacy = AgentInputQueueImmediacy.Immediate })
            : queue.ImmediateQueue;
        if (separateQueue)
        {
            queue.RegisterInputQueue(cQueue);
            queue.Enqueue(queue.ImmediateQueue, [a, b]);
            queue.Enqueue(cQueue, [c]);
        }
        else
        {
            queue.Enqueue(queue.ImmediateQueue, [a, b, c]);
        }
        var settlement = client.WaitForImmediateSteeringAsync();
        var successorSends = new List<string>();
        using var successor = successorSteering ? client.SubscribeImmediateQueueSteering((options, _) =>
        {
            successorSends.Add(options.Prompt);
            if (successorAmbiguity && options.Prompt == "A")
                return Task.FromException(new IOException("Acknowledgement was not received."));
            return Task.CompletedTask;
        }) : null;
        try
        {
            Assert.Equal(["A", "B"], sends);
            Assert.Empty(successorSends);
            Assert.Equal(AgentInputDeliveryState.Pending, cQueue.Items.Single(item => item.ItemId == c.ItemId).DeliveryState);
            Assert.False(queue.TryDequeueNextImmediate(out _));
        }
        finally
        {
            sendA.SetException(new CopilotSendNotDispatchedException());
            await settlement;
        }

        if (successorSteering)
        {
            await client.WaitForImmediateSteeringAsync();
            Assert.Equal(["A", "B", "C"], successorSends);
            if (successorAmbiguity)
            {
                Assert.Equal(["B", "C"], receipts.Select(message => message.Text));
                var retained = Assert.Single(queue.ImmediateQueue.Items);
                Assert.Equal(a.ItemId, retained.ItemId);
                Assert.Equal(AgentInputDeliveryState.DeliveryUncertain, retained.DeliveryState);
            }
            else
            {
                Assert.Equal(["A", "B", "C"], receipts.Select(message => message.Text));
                Assert.Empty(queue.ImmediateQueue.Items);
            }
            Assert.False(queue.TryDequeueNextImmediate(out _));
            return;
        }

        Assert.Empty(receipts);
        Assert.True(queue.TryDequeueNextImmediate(out var first));
        Assert.Equal(a.ItemId, first.ItemId);
        Assert.True(queue.TryDequeueNextImmediate(out var second));
        Assert.Equal(b.ItemId, second.ItemId);
        Assert.True(queue.TryDequeueNextImmediate(out var third));
        Assert.Equal(c.ItemId, third.ItemId);
        Assert.False(queue.TryDequeueNextImmediate(out _));
    }

    [Fact]
    public async Task ImmediateSettlement_PendingObserverFailureDoesNotOverwriteSuccessorSend()
    {
        var manager = new AgentInputQueueManager();
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null, queueManager: manager);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var original = client.SubscribeImmediateQueueSteering((_, _) => first.Task);
        manager.Enqueue(manager.ImmediateQueue, [new AgentInputItem { Messages = [new(ChatRole.User, "retry")] }]);
        var originalSettlement = client.WaitForImmediateSteeringAsync();
        using var successor = client.SubscribeImmediateQueueSteering((_, _) => retry.Task);
        var fault = new IOException("Pending notification observer failed");
        var notifications = 0;
        void FailOuterNotification(object? sender, AgentInputQueueManager.QueueStateChangedEventArgs args)
        {
            if (ReferenceEquals(args.Queue, manager.ImmediateQueue) && ++notifications == 2)
                throw fault;
        }
        manager.QueueStateChanged += FailOuterNotification;
        try
        {
            first.SetException(new CopilotSendNotDispatchedException());
            Assert.Same(fault, await Assert.ThrowsAsync<IOException>(() => originalSettlement));
            Assert.Equal(AgentInputDeliveryState.Sending, Assert.Single(manager.ImmediateQueue.Items).DeliveryState);
        }
        finally
        {
            manager.QueueStateChanged -= FailOuterNotification;
            retry.TrySetResult();
            await client.WaitForImmediateSteeringAsync();
        }
        Assert.Empty(manager.ImmediateQueue.Items);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImmediateSettlement_ReentrantAdmissionPreservesBothTerminalReceipts(bool freezeSecondReceipt)
    {
        var (chat, client) = await CreateChatAsync();
        await using var owner = chat;
        var sendA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = new List<string>();
        using var subscription = client.SubscribeImmediateQueueSteering((options, _) =>
        {
            sends.Add(options.Prompt);
            return options.Prompt == "A" ? sendA.Task : Task.CompletedTask;
        });
        var admittedB = false;
        var frozen = false;
        void AdmitB(object? sender, AgentInputQueueManager.QueueStateChangedEventArgs args)
        {
            if (freezeSecondReceipt && !frozen && args.Queue.Items.Any(item =>
                item.DeliveryState == AgentInputDeliveryState.AwaitingOrderedReceipt &&
                item.Messages.Single().Text == "B"))
            {
                frozen = true;
                chat.InputQueueManager.BeginRuntimeHandoff(Queues(chat));
                return;
            }
            if (admittedB || !args.Queue.Items.Any(item => item.DeliveryState == AgentInputDeliveryState.AwaitingOrderedReceipt))
                return;
            admittedB = true;
            chat.InputQueueManager.Enqueue(chat.InputQueueManager.ImmediateQueue,
                [new AgentInputItem { Messages = [new(ChatRole.User, "B")] }]);
        }
        chat.InputQueueManager.QueueStateChanged += AdmitB;
        try
        {
            await EnqueueAsync(chat, "A");
            var settlement = client.WaitForImmediateSteeringAsync();
            sendA.SetResult();
            await settlement;
            if (freezeSecondReceipt)
            {
                Assert.True(frozen);
                Assert.Equal(["A"], UserTexts(chat));
                var remaining = client.WaitForImmediateSteeringAsync();
                Assert.False(remaining.IsCompleted);
                chat.InputQueueManager.ResumeAfterRuntimeHandoff();
                await remaining;
            }
            await client.WaitForImmediateSteeringAsync();
            Assert.True(admittedB);
            Assert.Equal(["A", "B"], sends);
            Assert.Equal(["A", "B"], UserTexts(chat));
            Assert.Empty(Queues(chat).ImmediateQueue.Snapshot.Items);
        }
        finally { chat.InputQueueManager.QueueStateChanged -= AdmitB; }
    }

    [Fact]
    public async Task ImmediateStatePublicationFailure_FaultsTerminalOwnerAndRetainsDismissibleInput()
    {
        var (chat, client) = await CreateChatAsync();
        await using var owner = chat;
        var send = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = client.SubscribeImmediateQueueSteering((_, _) => send.Task);
        await EnqueueAsync(chat, "A");
        var error = new IOException("delivery state publication failed");
        var failedOnce = false;
        void FailPublication(object? sender, EventArgs args)
        {
            // Settlement publishes while holding its receipt-owner gate. A concurrent
            // idle dequeue probe also raises MutationCompleted, but outside that gate.
            if (!Monitor.IsEntered(chat.InputQueueManager.SyncRoot) || failedOnce || !chat.InputQueueManager.ImmediateQueue.Items
                .Any(item => item.DeliveryState == AgentInputDeliveryState.AwaitingOrderedReceipt)) return;
            failedOnce = true;
            throw error;
        }
        chat.InputQueueManager.MutationCompleted += FailPublication;
        try
        {
            var settlement = client.WaitForImmediateSteeringAsync();
            send.SetResult();
            Assert.Same(error, await Record.ExceptionAsync(() => settlement));
            Assert.True(failedOnce);
            var failed = Assert.Single(Queues(chat).ImmediateQueue.Snapshot.Items);
            Assert.Equal(AgentInputDeliveryState.Failed, failed.DeliveryState);
            Assert.Equal(AgentInputQueueCommandStatus.Applied, (await Queues(chat).RemoveAsync(new()
            {
                QueueId = Queues(chat).ImmediateQueue.Snapshot.QueueId, ItemId = failed.ItemId,
                CommandId = Guid.NewGuid(), ExpectedRevision = Queues(chat).Snapshot.Revision,
            })).Status);
            await EnqueueAsync(chat, "B");
            await client.WaitForImmediateSteeringAsync();
            Assert.Equal(["A", "B"], UserTexts(chat));
            Assert.Empty(Queues(chat).ImmediateQueue.Snapshot.Items);
        }
        finally { chat.InputQueueManager.MutationCompleted -= FailPublication; }
    }

    [Fact]
    public async Task ImmediateReceiptFailure_FaultsTerminalOwnerAndDoesNotBlockLaterInput()
    {
        var (chat, client) = await CreateChatAsync();
        await using var owner = chat;
        var send = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = client.SubscribeImmediateQueueSteering((_, _) => send.Task);
        var error = new IOException("ordered receipt failed");
        void FailReceipt(ChatMessage message) => throw error;
        client.SteeringMessageForwarded += FailReceipt;
        await EnqueueAsync(chat, "A");
        var settlement = client.WaitForImmediateSteeringAsync();
        send.SetResult();
        Assert.Same(error, await Record.ExceptionAsync(() => settlement));
        Assert.Equal(AgentInputDeliveryState.Failed, Assert.Single(Queues(chat).ImmediateQueue.Snapshot.Items).DeliveryState);
        client.SteeringMessageForwarded -= FailReceipt;
        await EnqueueAsync(chat, "B");
        await client.WaitForImmediateSteeringAsync();
        Assert.Equal(["A", "B"], UserTexts(chat));
    }

    [Theory]
    [InlineData("synchronous")]
    [InlineData("asynchronous")]
    [InlineData("cancelled")]
    public async Task ImmediateFailure_RetainsExactAdmissionWithoutHistoryOrBlindResend(string failure)
    {
        var (chat, client) = await CreateChatAsync();
        await using var owner = chat;
        var send = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        Task Send(MessageOptions options, CancellationToken token)
        {
            sends++;
            Assert.Equal("accepted input", options.Prompt);
            if (failure == "synchronous") throw new IOException("synthetic pipe failure");
            return send.Task;
        }
        using var subscription = client.SubscribeImmediateQueueSteering(Send);
        var result = await EnqueueAsync(chat, "accepted input");
        Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
        if (failure != "synchronous")
        {
            Assert.Equal(AgentInputDeliveryState.Sending, Assert.Single(Queues(chat).ImmediateQueue.Snapshot.Items).DeliveryState);
            Assert.Empty(UserTexts(chat));
            if (failure == "cancelled") send.SetCanceled();
            else send.SetException(new IOException("synthetic ambiguous pipe failure"));
        }
        await client.WaitForImmediateSteeringAsync();
        var retained = Assert.Single(Queues(chat).ImmediateQueue.Snapshot.Items);
        Assert.Equal(result.ItemId, retained.ItemId);
        Assert.Equal("accepted input", Assert.Single(retained.Messages).Text);
        Assert.Equal(AgentInputDeliveryState.DeliveryUncertain, retained.DeliveryState);
        Assert.Empty(UserTexts(chat));
        Assert.False(chat.InputQueueManager.TryDequeueNextImmediateOrQueued(out _));
        using var successor = client.SubscribeImmediateQueueSteering(Send);
        Assert.Equal(1, sends);
        var edit = await Queues(chat).EditAsync(new()
        {
            QueueId = Queues(chat).ImmediateQueue.Snapshot.QueueId, ItemId = retained.ItemId,
            Messages = [new(ChatRole.User, "unsafe retry")], CommandId = Guid.NewGuid(),
            ExpectedRevision = Queues(chat).Snapshot.Revision,
        });
        Assert.Equal(AgentInputQueueCommandStatus.Rejected, edit.Status);
        Assert.Equal(AgentInputQueueErrorCodes.ItemAlreadyConsumed, edit.ErrorCode);
        var move = await Queues(chat).MoveAsync(new()
        {
            SourceQueueId = Queues(chat).ImmediateQueue.Snapshot.QueueId,
            TargetQueueId = Queues(chat).DefaultQueue.Snapshot.QueueId, ItemId = retained.ItemId,
            CommandId = Guid.NewGuid(), ExpectedRevision = Queues(chat).Snapshot.Revision,
        });
        Assert.Equal(AgentInputQueueCommandStatus.Rejected, move.Status);
        Assert.Equal(AgentInputQueueErrorCodes.ItemAlreadyConsumed, move.ErrorCode);
        var dismissed = await Queues(chat).RemoveAsync(new()
        {
            QueueId = Queues(chat).ImmediateQueue.Snapshot.QueueId, ItemId = retained.ItemId,
            CommandId = Guid.NewGuid(), ExpectedRevision = Queues(chat).Snapshot.Revision,
        });
        Assert.Equal(AgentInputQueueCommandStatus.Applied, dismissed.Status);
        Assert.Empty(Queues(chat).ImmediateQueue.Snapshot.Items);
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImmediateReceipts_HeldAAndSuccessfulB_PreserveOrderAndExplicitlySettleFailedPredecessor(bool failA)
    {
        var (chat, client) = await CreateChatAsync();
        await using var owner = chat;
        var firstSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = new List<string>();
        using var subscription = client.SubscribeImmediateQueueSteering((options, _) =>
        {
            sends.Add(options.Prompt);
            return options.Prompt == "A" ? firstSend.Task : Task.CompletedTask;
        });
        var a = await EnqueueAsync(chat, "A");
        var b = await EnqueueAsync(chat, "B");
        Assert.Equal(["A", "B"], sends);
        Assert.Empty(UserTexts(chat));
        var pending = Queues(chat).ImmediateQueue.Snapshot.Items;
        Assert.Equal([a.ItemId, b.ItemId], pending.Select(item => item.ItemId));
        Assert.Equal([AgentInputDeliveryState.Sending, AgentInputDeliveryState.AwaitingOrderedReceipt],
            pending.Select(item => item.DeliveryState));
        var settlement = client.WaitForImmediateSteeringAsync();
        Assert.False(settlement.IsCompleted);
        if (failA) firstSend.SetException(new IOException("A delivery uncertain"));
        else firstSend.SetResult();
        await settlement;
        Assert.Equal(failA ? ["B"] : ["A", "B"], UserTexts(chat));
        if (failA)
        {
            var failed = Assert.Single(Queues(chat).ImmediateQueue.Snapshot.Items);
            Assert.Equal(a.ItemId, failed.ItemId);
            Assert.Equal(AgentInputDeliveryState.DeliveryUncertain, failed.DeliveryState);
        }
        else Assert.Empty(Queues(chat).ImmediateQueue.Snapshot.Items);
        Assert.False(chat.InputQueueManager.TryDequeueNextImmediateOrQueued(out _));
        using var successor = client.SubscribeImmediateQueueSteering((_, _) => throw new InvalidOperationException("must not resend"));
        Assert.Equal(["A", "B"], sends);
    }

    [Fact]
    public async Task ImmediatePartialFailure_RecordsOnlySuccessfulPrefixAndRetainsWholeAdmission()
    {
        var (chat, client) = await CreateChatAsync();
        await using var owner = chat;
        var sends = new List<string>();
        using var subscription = client.SubscribeImmediateQueueSteering((options, _) =>
        {
            sends.Add(options.Prompt);
            return options.Prompt == "failed" ? Task.FromException(new IOException("ambiguous"))
                : Task.CompletedTask;
        });
        var result = await Queues(chat).EnqueueAsync(new()
        {
            TargetQueueId = Queues(chat).ImmediateQueue.Snapshot.QueueId,
            Messages = [new(ChatRole.User, "sent"), new(ChatRole.User, "failed"), new(ChatRole.User, "not attempted")],
            CommandId = Guid.NewGuid(), ExpectedRevision = Queues(chat).Snapshot.Revision,
        });
        await client.WaitForImmediateSteeringAsync();
        Assert.Equal(["sent", "failed"], sends);
        Assert.Equal(["sent"], UserTexts(chat));
        var failed = Assert.Single(Queues(chat).ImmediateQueue.Snapshot.Items);
        Assert.Equal(result.ItemId, failed.ItemId);
        Assert.Equal(3, failed.Messages.Length);
        Assert.Equal(AgentInputDeliveryState.DeliveryUncertain, failed.DeliveryState);
        Assert.False(chat.InputQueueManager.TryDequeueNextImmediate(out _));
    }

    [Fact]
    public async Task ImmediateUnsupportedInput_IsSurfacedFailedWithoutSuccessfulReceipt()
    {
        var (chat, client) = await CreateChatAsync();
        await using var owner = chat;
        using var subscription = client.SubscribeImmediateQueueSteering((_, _) => throw new InvalidOperationException("must not send"));
        await EnqueueAsync(chat, "");
        await client.WaitForImmediateSteeringAsync();
        Assert.Equal(AgentInputDeliveryState.Failed, Assert.Single(Queues(chat).ImmediateQueue.Snapshot.Items).DeliveryState);
        Assert.Empty(UserTexts(chat));
    }

    private static Task<AgentInputQueueCommandResult> EnqueueAsync(AgentChat chat, string text)
        => Queues(chat).EnqueueAsync(new()
        {
            TargetQueueId = Queues(chat).ImmediateQueue.Snapshot.QueueId, Messages = [new(ChatRole.User, text)],
            CommandId = Guid.NewGuid(), ExpectedRevision = Queues(chat).Snapshot.Revision,
        });

    private static string[] UserTexts(AgentChat chat) => chat.History.Where(item => item.Role == ChatRole.User)
        .Select(item => string.Concat(item.Contents.OfType<TextContent>().Select(content => content.Text))).ToArray();

    private static IAgentInputQueues Queues(AgentChat chat) => ((IAgentChat)chat).InputQueues;

    private static AgentChatFactory CreateRuntimeFactory()
        => new(new InMemoryAgentPersistenceStore(), new AgentServices(), TaskScheduler.Default);

    private static AgentSchema.AgentDefinition RuntimeDefinition()
        => AgentDefinitionLoader.LoadAgentFromJson(
            """{"kind":"prompt","name":"handoff-ownership","model":{"id":"model-a","provider":"github-copilot","apiType":"OpenAI"},"tools":[]}""");

    private static CopilotSdkChatClient RuntimeClient(AgentChat chat)
        => Assert.IsType<CopilotSdkChatClient>(((IChatClient)typeof(AgentChat)
            .GetField("client", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(chat)!).GetService(typeof(CopilotSdkChatClient)));

    private static async Task<(AgentChat Chat, CopilotSdkChatClient Client)> CreateChatAsync()
    {
        CopilotSdkChatClient? client = null;
        var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"ownership","model":{"id":"test","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            AgentServices = new AgentServices { RunningAgentChatFactory = new SubAgentTestFakes.FakeRunningAgentChatFactory() },
            ChatClientFactoryOverride = _ => Task.FromResult<IChatClient>(client!),
        }, created => client = new("gpt-5", "Copilot", null, null, queueManager: created.InputQueueManager));
        return (chat, client!);
    }
}
