using System.Collections.ObjectModel;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Moq;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Services.AgentSessions;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

public sealed class RemoteAgentQueuePublicationTests
{
    [Fact(Timeout = 30000)]
    public async Task AttachSnapshot_DeferredNotificationDuringSerialization_RealClientReceivesOneBaselineThenNewerRevision()
    {
        var scheduler = new QueuedScheduler();
        var manager = new AgentInputQueueManager();
        var queue = new AgentInputQueue(new() { QueueId = "default-boundary" });
        manager.RegisterInputQueue(queue);
        using var adapter = new LocalAgentInputQueuesAdapter(manager, queue, scheduler);
        await using var lease = Lease(adapter);
        var added = new AgentInputQueue(new() { QueueId = "added-boundary" });
        manager.RegisterInputQueue(added);
        var enqueue = adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "complete <tag> & \"queued\";"));
        Assert.Equal(AgentInputQueueCommandStatus.Applied, enqueue.Status);
        Assert.Equal(3, enqueue.Revision);
        Assert.True(Guid.TryParseExact(enqueue.ItemId, "N", out _));
        var attachmentToken = Guid.NewGuid().ToString("N");
        var incoming = Channel.CreateUnbounded<JsonElement>();
        var outgoing = Channel.CreateUnbounded<JsonElement>();
        var server = new Mock<IMessageChannel>();
        server.SetupGet(value => value.Writer).Returns(incoming.Writer);
        server.SetupGet(value => value.Reader).Returns(outgoing.Reader);
        server.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var clientChannel = new Mock<IMessageChannel>();
        clientChannel.SetupGet(value => value.Reader).Returns(incoming.Reader);
        clientChannel.SetupGet(value => value.Writer).Returns(outgoing.Writer);
        clientChannel.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var transport = new Mock<ITransport>();
        transport.Setup(value => value.ConnectToMessageChannelAsync(It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .Returns((JsonElement request, CancellationToken _) =>
            {
                var open = AgentSessionProtocolCodec.DeserializeOpen(request);
                Assert.Equal(attachmentToken, open.AttachmentToken);
                Assert.Equal("queue-session", open.AgentSessionId);
                Assert.Equal("owner", open.ExpectedOwningProfileEntityId);
                Assert.Equal(1, open.ExpectedOwnershipGeneration);
                Assert.Equal(["queue", "replay"], open.Capabilities);
                return Task.FromResult(clientChannel.Object);
            });
        transport.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        await using var client = new RemoteAgentSessionClient(transport.Object);
        var disconnected = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.UnexpectedlyDisconnected += (_, _) => disconnected.TrySetResult(
            new InvalidOperationException("The real client disconnected before applying revision 4."));
        var proxyTask = RemoteAgentChat.AttachAsync(new RemoteAgentChatAttachOptions
        {
            Client = client, ForegroundScheduler = TaskScheduler.Default,
            OpenRequest = new AgentSessionOpenRequest
            {
                ProtocolVersion = Phantom.Workspaces.Llm.Remote.AgentSessionProtocol.Version, AgentSessionId = "queue-session", ExpectedOwningProfileEntityId = "owner",
                ExpectedOwnershipGeneration = 1, OpenIntent = AgentSessionOpenIntent.Attach,
                AttachmentToken = attachmentToken, Capabilities = ["queue", "replay"],
            },
        }, TestContext.Current.CancellationToken);
        var serializing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var snapshots = 0;
        var publications = 0;
        lease.BeforePublicationSerialization = held =>
        {
            Assert.False(held);
            Interlocked.Increment(ref publications);
        };
        lease.BeforeSnapshotSerialization = held =>
        {
            Assert.False(held);
            Interlocked.Increment(ref snapshots);
            serializing.TrySetResult();
            // Only the ordered worker is paused, outside the owner/runtime lock.
            release.Wait();
        };
        var opening = lease.AttachAndCaptureInitialStateAsync(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = attachmentToken, Channel = server.Object,
        }, TestContext.Current.CancellationToken).AsTask();
        try
        {
            var reached = await Task.WhenAny(serializing.Task, opening, proxyTask, disconnected.Task)
                .WaitAsync(TestContext.Current.CancellationToken);
            if (reached == disconnected.Task) throw await disconnected.Task;
            await reached;
            if (opening.IsCompleted) await opening;
            if (proxyTask.IsCompleted) await proxyTask;
            Assert.Same(serializing.Task, reached);
            Assert.Equal(1, snapshots);
            Assert.Equal(1, publications);
            scheduler.Drain();
            Assert.False(opening.IsCompleted);
            Assert.False(proxyTask.IsCompleted);
        }
        finally { release.Set(); }
        var initial = await opening;
        await using var attachment = initial.Attachment;
        foreach (var frame in initial.Frames)
            await server.Object.Writer.WriteAsync(AgentSessionProtocolCodec.SerializeFrame(frame),
                TestContext.Current.CancellationToken);
        Assert.True(await attachment.ActivateAsync(TestContext.Current.CancellationToken));
        await using var proxy = await proxyTask;
        AssertCompleteQueues(proxy.InputQueues.Snapshot, 3, manager.ImmediateQueue.QueueId, enqueue.ItemId!, includeAdded: true);
        var identity = proxy.InputQueues.Queues.Single(value => value.Snapshot.QueueId == queue.QueueId);
        var immediateIdentity = proxy.InputQueues.ImmediateQueue;
        var advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revisions = new List<long>();
        proxy.InputQueues.Changed += (_, _) =>
        {
            revisions.Add(proxy.InputQueues.Snapshot.Revision);
            if (proxy.InputQueues.Snapshot.Revision == 4) advanced.TrySetResult();
        };
        Assert.True(manager.UnregisterInputQueue(added));
        scheduler.Drain();
        await lease.DrainPublicationsAsync();
        var applied = await Task.WhenAny(advanced.Task, disconnected.Task).WaitAsync(TestContext.Current.CancellationToken);
        if (applied == disconnected.Task) throw await disconnected.Task;
        await applied;
        Assert.Equal([4L], revisions);
        Assert.Same(identity, proxy.InputQueues.Queues.Single(value => value.Snapshot.QueueId == queue.QueueId));
        Assert.Same(immediateIdentity, proxy.InputQueues.ImmediateQueue);
        AssertCompleteQueues(proxy.InputQueues.Snapshot, 4, manager.ImmediateQueue.QueueId, enqueue.ItemId!, includeAdded: false);
        AssertCompleteQueues(adapter.Snapshot, 4, manager.ImmediateQueue.QueueId, enqueue.ItemId!, includeAdded: false);
        var frames = lease.Replay.ReadAfter(new ReplayCursor { Epoch = lease.Epoch, Sequence = 0 }).Frames;
        Assert.Equal(["session-snapshot", "queue-changed"], frames.Select(frame => frame.Type));
        AssertCompleteQueues(Assert.IsType<SessionSnapshotEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frames[0])).Snapshot.InputQueues,
            3, manager.ImmediateQueue.QueueId, enqueue.ItemId!, includeAdded: true);
        var delta = Assert.Single(frames.Select(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize)
            .OfType<QueueChangedEvent>());
        Assert.Equal(4, delta.Revision);
        Assert.Equal([added.QueueId], delta.RemovedQueueIds);
        AssertCompleteQueues(new() { Revision = delta.Revision, Queues = [.. delta.Queues] },
            4, manager.ImmediateQueue.QueueId, enqueue.ItemId!, includeAdded: false);
        Assert.Equal(frames[0].Sequence + 1, frames[1].Sequence);
        Assert.All(frames, frame => Assert.Equal(lease.Epoch, frame.RuntimeEpoch));
        Assert.Equal(new ReplayCursor { Epoch = lease.Epoch, Sequence = frames[1].Sequence }, client.LastAppliedCursor);
        Assert.Equal(1, snapshots);
        Assert.Equal(2, publications);
        Assert.False(lease.IsFenced);
        await proxy.DisposeAsync();
        await attachment.DisposeAsync();
        Assert.Equal(0, lease.ViewerCount);
    }

    [Fact(Timeout = 30000)]
    public async Task AttachSnapshot_SingleViewerSnapshotBarrier_DoesNotWaitForExcludedRetention()
    {
        var scheduler = new QueuedScheduler();
        var manager = new AgentInputQueueManager();
        var queue = new AgentInputQueue();
        manager.RegisterInputQueue(queue);
        using var adapter = new LocalAgentInputQueuesAdapter(manager, queue, scheduler);
        await using var lease = Lease(adapter);
        var serializing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var publications = 0;
        lease.BeforePublicationSerialization = held =>
        {
            Assert.False(held);
            Interlocked.Increment(ref publications);
        };
        lease.BeforeSnapshotSerialization = held =>
        {
            Assert.False(held);
            serializing.TrySetResult();
            // Pauses the actual snapshot worker, not an owner callback or its lock.
            release.Wait();
        };
        var opening = lease.AttachAndCaptureInitialStateAsync(new()
        {
            AttachmentToken = Guid.NewGuid().ToString("N"), Channel = Mock.Of<IMessageChannel>(),
        }, TestContext.Current.CancellationToken).AsTask();
        try
        {
            var reached = await Task.WhenAny(serializing.Task, opening)
                .WaitAsync(TestContext.Current.CancellationToken);
            await reached;
            if (opening.IsCompleted) await opening;
            Assert.Same(serializing.Task, reached);
            Assert.Equal(1, publications);
            Assert.Equal(1, lease.ViewerCount);
            Assert.False(opening.IsCompleted);
        }
        finally { release.Set(); }
        var initial = await opening;
        try
        {
            Assert.Equal("session-snapshot", Assert.Single(initial.Frames).Type);
            Assert.Equal(1, publications);
        }
        finally { await initial.Attachment.AbortOpenAsync(); }
        Assert.Equal(0, lease.ViewerCount);
    }

    private static void AssertCompleteQueues(
        AgentInputQueuesSnapshot snapshot,
        long revision,
        string immediateQueueId,
        string itemId,
        bool includeAdded)
    {
        Assert.Equal(revision, snapshot.Revision);
        Assert.Equal(includeAdded ? 3 : 2, snapshot.Queues.Length);
        AssertQueue(snapshot.Queues[0], immediateQueueId, "Immediate Queue", false, true,
            AgentInputQueueImmediacy.Immediate, int.MaxValue, 0);
        AssertQueue(snapshot.Queues[1], "default-boundary", "Default Queue", true, false,
            AgentInputQueueImmediacy.Queue, 0, 1);
        var item = Assert.Single(snapshot.Queues[1].Items);
        Assert.Equal(itemId, item.ItemId);
        var message = Assert.Single(item.Messages);
        Assert.Equal(ChatRole.User, message.Role);
        Assert.Equal("complete <tag> & \"queued\";", Assert.IsType<TextContent>(Assert.Single(message.Contents)).Text);
        Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
            """{"role":"user","contents":[{"$type":"text","text":"complete <tag> & \"queued\";"}]}""",
            JsonSerializer.SerializeToElement(message, AIJsonUtilities.DefaultOptions));
        Assert.Empty(snapshot.Queues[0].Items);
        if (includeAdded)
        {
            AssertQueue(snapshot.Queues[2], "added-boundary", "Queue added-", false, false,
                AgentInputQueueImmediacy.Queue, 0, 0);
            Assert.Empty(snapshot.Queues[2].Items);
        }
    }

    private static void AssertQueue(
        AgentInputQueueSnapshot queue,
        string queueId,
        string name,
        bool isDefault,
        bool isImmediate,
        AgentInputQueueImmediacy immediacy,
        int priority,
        long revision)
    {
        Assert.Equal(queueId, queue.QueueId);
        Assert.Equal(name, queue.Name);
        Assert.Equal(isDefault, queue.IsDefault);
        Assert.Equal(isImmediate, queue.IsImmediate);
        Assert.Equal(immediacy, queue.Immediacy);
        Assert.Equal(priority, queue.Priority);
        Assert.Null(queue.CoalescingKey);
        Assert.Equal(revision, queue.Revision);
    }

    [Fact]
    public async Task AttachSnapshot_CoversDeferredQueueNotification_DoesNotPublishNonadvancingDelta()
    {
        var scheduler = new QueuedScheduler();
        var manager = new AgentInputQueueManager();
        var queue = new AgentInputQueue();
        manager.RegisterInputQueue(queue);
        using var adapter = new LocalAgentInputQueuesAdapter(manager, queue, scheduler);
        await using var lease = Lease(adapter);
        var cursor = new ReplayCursor { Epoch = lease.Epoch, Sequence = lease.Replay.HighWaterMark };
        var added = new AgentInputQueue();
        manager.RegisterInputQueue(added);
        adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "included in snapshot"));

        var initial = await lease.AttachAndCaptureInitialStateAsync(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "viewer",
            Channel = Mock.Of<IMessageChannel>(),
        }, TestContext.Current.CancellationToken);
        try
        {
            scheduler.Drain();
            await lease.DrainPublicationsAsync();

            Assert.Equal(adapter.Snapshot.Revision, initial.Snapshot!.InputQueues.Revision);
            Assert.DoesNotContain(lease.Replay.ReadAfter(cursor).Frames, frame => frame.Type == "queue-changed");

            Assert.True(manager.UnregisterInputQueue(added));
            scheduler.Drain();
            await lease.DrainPublicationsAsync();
            var delta = Assert.Single(lease.Replay.ReadAfter(cursor).Frames
                .Select(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize).OfType<QueueChangedEvent>());
            Assert.True(delta.Revision > initial.Snapshot.InputQueues.Revision);
            Assert.Equal([added.QueueId], delta.RemovedQueueIds);
            Assert.DoesNotContain(delta.Queues, q => q.QueueId == added.QueueId);
        }
        finally
        {
            // This test deliberately inspects a staged open without activating its publisher.
            await initial.Attachment.AbortOpenAsync();
        }
    }

    [Fact]
    public async Task ReentrantAggregateObserver_RemoteLeasePublishesCapturedSnapshotsInRevisionOrder()
    {
        var manager = new AgentInputQueueManager();
        var queue = new AgentInputQueue();
        manager.RegisterInputQueue(queue);
        using var adapter = new LocalAgentInputQueuesAdapter(manager, queue);
        var reentered = false;
        adapter.Changed += (_, _) =>
        {
            if (!reentered)
            {
                reentered = true;
                adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "second"));
            }
        };
        await using var lease = Lease(adapter);
        var cursor = new ReplayCursor { Epoch = lease.Epoch, Sequence = lease.Replay.HighWaterMark };

        adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "first"));
        await lease.DrainPublicationsAsync();

        var deltas = lease.Replay.ReadAfter(cursor).Frames
            .Select(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize).OfType<QueueChangedEvent>().ToArray();
        Assert.Equal(2, deltas.Length);
        Assert.True(deltas[0].Revision < deltas[1].Revision);
        Assert.Single(deltas[0].Queues.Single(q => q.IsDefault).Items);
        Assert.Equal(2, deltas[1].Queues.Single(q => q.IsDefault).Items.Length);
        Assert.Equal(adapter.Snapshot.Revision, deltas[1].Revision);
    }

    [Fact]
    public async Task ReentrantAggregateObserver_HeldPublicationAdmissionRetainsFirstCapturedRevision()
    {
        var manager = new AgentInputQueueManager();
        var queue = new AgentInputQueue();
        manager.RegisterInputQueue(queue);
        using var adapter = new LocalAgentInputQueuesAdapter(manager, queue);
        var reentered = false;
        adapter.Changed += (_, _) =>
        {
            if (reentered) return;
            reentered = true;
            adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "second"));
        };
        await using var lease = Lease(adapter);
        var cursor = new ReplayCursor { Epoch = lease.Epoch, Sequence = lease.Replay.HighWaterMark };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lease.BeforeQueuePublicationAdmissionAsync = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        try
        {
            adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "first"));
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Empty(lease.Replay.ReadAfter(cursor).Frames);
        }
        finally { release.TrySetResult(); }
        await lease.DrainPublicationsAsync();
        var deltas = lease.Replay.ReadAfter(cursor).Frames
            .Select(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize).OfType<QueueChangedEvent>().ToArray();
        Assert.Equal(2, deltas.Length);
        Assert.True(deltas[0].Revision < deltas[1].Revision);
        Assert.Single(deltas[0].Queues.Single(value => value.IsDefault).Items);
        Assert.Equal(2, deltas[1].Queues.Single(value => value.IsDefault).Items.Length);
        Assert.Equal(adapter.Snapshot.Revision, deltas[1].Revision);
    }

    [Fact]
    public async Task QueueAdmission_CancelledWaitDoesNotCancelSelectedOrPendingOwner()
    {
        var scheduler = new QueuedScheduler();
        var manager = new AgentInputQueueManager();
        var queue = new AgentInputQueue();
        manager.RegisterInputQueue(queue);
        using var adapter = new LocalAgentInputQueuesAdapter(manager, queue, scheduler);
        await using var lease = Lease(adapter);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lease.BeforeQueuePublicationAdmissionAsync = () => release.Task;
        using var cancellation = new CancellationTokenSource();
        try
        {
            adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "first"));
            scheduler.Drain();
            var cancelled = lease.WaitForSelectedQueueAdmissionAsync(cancellation.Token);
            adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "second"));
            scheduler.Drain();
            var pending = lease.WaitForSelectedQueueAdmissionAsync(TestContext.Current.CancellationToken);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            Assert.False(pending.IsCompleted);
            release.TrySetResult();
            await pending;
            await lease.DrainPublicationsAsync();
            var deltas = lease.Replay.ReadAfter(new ReplayCursor { Epoch = lease.Epoch, Sequence = 0 }).Frames
                .Select(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize).OfType<QueueChangedEvent>().ToArray();
            Assert.Equal(2, deltas.Length);
            Assert.Single(deltas[0].Queues.Single(value => value.IsDefault).Items);
            Assert.Equal(2, deltas[1].Queues.Single(value => value.IsDefault).Items.Length);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task QueueAdmission_CapturedFrontierDoesNotWaitForLaterSelectedSuccessor()
    {
        var scheduler = new QueuedScheduler();
        var manager = new AgentInputQueueManager();
        var queue = new AgentInputQueue();
        manager.RegisterInputQueue(queue);
        using var adapter = new LocalAgentInputQueuesAdapter(manager, queue, scheduler);
        await using var lease = Lease(adapter);
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admissions = 0;
        lease.BeforeQueuePublicationAdmissionAsync = () =>
        {
            if (Interlocked.Increment(ref admissions) == 1) return firstRelease.Task;
            secondEntered.TrySetResult();
            return secondRelease.Task;
        };
        try
        {
            adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "first"));
            scheduler.Drain();
            var first = lease.WaitForSelectedQueueAdmissionAsync(TestContext.Current.CancellationToken);
            adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "second"));
            scheduler.Drain();
            var second = lease.WaitForSelectedQueueAdmissionAsync(TestContext.Current.CancellationToken);
            firstRelease.TrySetResult();
            await secondEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
            await first;
            Assert.False(second.IsCompleted);
            Assert.False(secondRelease.Task.IsCompleted);
            secondRelease.TrySetResult();
            await second;
            await lease.DrainPublicationsAsync();
            Assert.Equal(2, admissions);
        }
        finally
        {
            firstRelease.TrySetResult();
            secondRelease.TrySetResult();
        }
    }

    [Fact]
    public async Task QueueAdmission_DisposalRetiresSelectedAndPendingWithoutSuccessfulAdmission()
    {
        var scheduler = new QueuedScheduler();
        var manager = new AgentInputQueueManager();
        var queue = new AgentInputQueue();
        manager.RegisterInputQueue(queue);
        using var adapter = new LocalAgentInputQueuesAdapter(manager, queue, scheduler);
        var lease = Lease(adapter);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lease.BeforeQueuePublicationAdmissionAsync = () => release.Task;
        try
        {
            adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "first"));
            scheduler.Drain();
            var selected = lease.WaitForSelectedQueueAdmissionAsync(TestContext.Current.CancellationToken);
            adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "second"));
            scheduler.Drain();
            var pending = lease.WaitForSelectedQueueAdmissionAsync(TestContext.Current.CancellationToken);
            var disposal = lease.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => selected);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            await disposal;
            Assert.True(lease.IsFenced);
        }
        finally
        {
            release.TrySetResult();
            await lease.DisposeAsync();
        }
    }

    [Fact]
    public async Task QueueAdmission_PreparationFailurePreservesOriginalForSelectedPendingAndLateWaiters()
    {
        var scheduler = new QueuedScheduler();
        var manager = new AgentInputQueueManager();
        var queue = new AgentInputQueue();
        manager.RegisterInputQueue(queue);
        using var adapter = new LocalAgentInputQueuesAdapter(manager, queue, scheduler);
        var lease = Lease(adapter);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new InvalidOperationException("Synthetic queue preparation failure.");
        lease.BeforeQueuePublicationAdmissionAsync = async () =>
        {
            await release.Task;
            throw original;
        };
        try
        {
            adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "first"));
            scheduler.Drain();
            var selected = lease.WaitForSelectedQueueAdmissionAsync(TestContext.Current.CancellationToken);
            adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "second"));
            scheduler.Drain();
            var pending = lease.WaitForSelectedQueueAdmissionAsync(TestContext.Current.CancellationToken);
            release.TrySetResult();
            Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => selected));
            Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => pending));
            Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() =>
                lease.WaitForSelectedQueueAdmissionAsync(TestContext.Current.CancellationToken)));
            Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => lease.DrainPublicationsAsync()));
        }
        finally
        {
            release.TrySetResult();
            var cleanup = await Assert.ThrowsAsync<AggregateException>(() => lease.DisposeAsync().AsTask());
            Assert.Contains(original, cleanup.Flatten().InnerExceptions);
        }
    }

    [Fact]
    public async Task FencedLease_PendingQueueNotification_DoesNotAppendReplay()
    {
        var scheduler = new QueuedScheduler();
        var manager = new AgentInputQueueManager();
        var queue = new AgentInputQueue();
        manager.RegisterInputQueue(queue);
        using var adapter = new LocalAgentInputQueuesAdapter(manager, queue, scheduler);
        var lease = Lease(adapter);
        adapter.Enqueue(Request(queue, adapter.Snapshot.Revision, "pending"));
        await lease.DisposeAsync();
        var terminalSequence = lease.Replay.HighWaterMark;

        scheduler.Drain();

        Assert.True(lease.IsFenced);
        Assert.Equal(terminalSequence, lease.Replay.HighWaterMark);
    }

    private static RemoteAgentSessionLease Lease(IAgentInputQueues queues)
    {
        var chat = new Mock<IAgentChat>();
        chat.SetupGet(value => value.InputQueues).Returns(queues);
        chat.SetupGet(value => value.RunningItems).Returns(new AgentChatRunningItemCollection());
        chat.SetupGet(value => value.SubAgents).Returns(
            new ReadOnlyObservableCollection<IRunningSubAgent>(new ObservableCollection<IRunningSubAgent>()));
        chat.SetupGet(value => value.Modals).Returns(
            new ReadOnlyObservableCollection<AgentChatModal>(new ObservableCollection<AgentChatModal>()));
        chat.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return new RemoteAgentSessionLease(
            "queue-session", 1, new RuntimeEpoch { Value = Guid.NewGuid() }, chat.Object,
            continueInBackground: true, () => new AgentSessionSnapshot
            {
                Information = new AgentInformation
                {
                    AgentSessionId = "queue-session", AgentId = "agent", Name = "agent", DisplayName = "Agent",
                    Description = "Queue publication test", AcceptsUserInput = true,
                    AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                        """{"kind":"prompt","name":"agent","model":{"id":"echo","provider":"echo","apiType":"Echo"}}"""),
                },
                Usage = new Usage(),
                InputQueues = queues.Snapshot,
                IsBusy = false,
                History = [],
                RunningItems = [],
                Tools = [],
                Subagents = [],
                Modals = [],
                ContinueInBackground = true,
                ViewerCount = 0,
            });
    }

    private static EnqueueAgentInputRequest Request(AgentInputQueue queue, long revision, string text) => new()
    {
        TargetQueueId = queue.QueueId,
        ExpectedRevision = revision,
        CommandId = Guid.NewGuid(),
        Messages = [new ChatMessage(ChatRole.User, text)],
    };

    private sealed class QueuedScheduler : TaskScheduler
    {
        private readonly Queue<Task> tasks = new();
        protected override IEnumerable<Task>? GetScheduledTasks() => this.tasks.ToArray();
        protected override void QueueTask(Task task) => this.tasks.Enqueue(task);
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        internal void Drain()
        {
            while (this.tasks.TryDequeue(out var task))
            {
                Assert.True(this.TryExecuteTask(task));
                Assert.Null(task.Exception);
            }
        }
    }
}
