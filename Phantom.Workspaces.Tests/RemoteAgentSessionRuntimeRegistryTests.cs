using System.Text.Json;
using System.Threading.Channels;
using System.Collections.ObjectModel;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Core.Manifest;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.AgentSessions;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

public sealed class RemoteAgentSessionRuntimeRegistryTests
{
    [Fact]
    public async Task GetOrStartAsync_ConcurrentCallers_StartsFactoryOnce()
    {
        await using var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        var ready = new TaskCompletionSource<RemoteAgentSessionLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<RemoteAgentSessionLease> Start(CancellationToken _) { Interlocked.Increment(ref calls); return ready.Task; }

        var first = registry.GetOrStartAsync(Intent(), Start, TestContext.Current.CancellationToken).AsTask();
        var second = registry.GetOrStartAsync(Intent(), Start, TestContext.Current.CancellationToken).AsTask();
        var lease = Lease(background: true);
        ready.SetResult(lease);

        Assert.Same(await first, await second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task GetOrStartAsync_HistoryUnavailable_AllowsLifecycleCleanup()
    {
        var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        var chat = Chat();
        Assert.Null(chat.Object.History);
        var lease = Lease(background: true, chat: chat.Object);

        Assert.Same(
            lease,
            await registry.GetOrStartAsync(
                Intent(),
                _ => Task.FromResult(lease),
                TestContext.Current.CancellationToken));
        await registry.DisposeAsync();

        Assert.True(lease.IsFenced);
        chat.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task GetOrStartAsync_CancelledFactory_RemovesFailedEntry()
    {
        await using var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            registry.GetOrStartAsync(Intent(), _ => Task.FromCanceled<RemoteAgentSessionLease>(new(true)),
                TestContext.Current.CancellationToken).AsTask());
        var lease = Lease(background: true);
        Assert.Same(lease, await registry.GetOrStartAsync(
            Intent(), _ => Task.FromResult(lease), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetOrStartAsync_CancelledWaiter_DoesNotRemoveSharedFactory()
    {
        await using var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        var ready = new TaskCompletionSource<RemoteAgentSessionLease>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<RemoteAgentSessionLease> Start(CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            return ready.Task;
        }

        var first = registry.GetOrStartAsync(
            Intent(), Start, TestContext.Current.CancellationToken).AsTask();
        using var cancellation = new CancellationTokenSource();
        var cancelled = registry.GetOrStartAsync(Intent(), Start, cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        var third = registry.GetOrStartAsync(
            Intent(), Start, TestContext.Current.CancellationToken).AsTask();

        var lease = Lease(background: true);
        ready.SetResult(lease);

        Assert.Same(lease, await first);
        Assert.Same(lease, await third);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DisposeAsync_StartupInFlight_DisposesLeaseAndRejectsWaitingCaller()
    {
        var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        var ready = new TaskCompletionSource<RemoteAgentSessionLease>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = registry.GetOrStartAsync(
            Intent(), _ => ready.Task, TestContext.Current.CancellationToken).AsTask();
        var dispose = registry.DisposeAsync().AsTask();
        var chat = Chat();
        var lease = Lease(background: true, chat: chat.Object);

        ready.SetResult(lease);

        await dispose;
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);
        Assert.True(lease.IsFenced);
        chat.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task TryGetAsync_StartupInFlight_DisposalWinsAndReturnsNull()
    {
        var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        var ready = new TaskCompletionSource<RemoteAgentSessionLease>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var start = registry.GetOrStartAsync(
            Intent(), _ => ready.Task, TestContext.Current.CancellationToken).AsTask();
        var lookup = registry.TryGetAsync(
            "session", 1, TestContext.Current.CancellationToken).AsTask();
        var dispose = registry.DisposeAsync().AsTask();
        var chat = Chat();
        var lease = Lease(background: true, chat: chat.Object);

        ready.SetResult(lease);

        await dispose;
        await Assert.ThrowsAsync<ObjectDisposedException>(() => start);
        Assert.Null(await lookup);
        chat.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task TryGetAsync_WrongGeneration_ReturnsNull()
    {
        await using var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        var lease = Lease(background: true);
        await registry.GetOrStartAsync(Intent(), _ => Task.FromResult(lease), TestContext.Current.CancellationToken);
        Assert.Null(await registry.TryGetAsync("session", 2, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryTerminateAsync_StaleEpoch_ReturnsFalse()
    {
        await using var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        var lease = Lease(background: true);
        await registry.GetOrStartAsync(Intent(), _ => Task.FromResult(lease), TestContext.Current.CancellationToken);
        Assert.False(await registry.TryTerminateAsync(new TerminateAgentSessionRuntimeRequest
        {
            SessionId = "session", OwnershipGeneration = 1, Epoch = Epoch(),
        }, TestContext.Current.CancellationToken));
        Assert.False(lease.IsFenced);
    }

    [Fact]
    public async Task ActiveWriteFailure_OpenReaderStartsGraceAndAllowsSameTokenReconnect()
    {
        var time = new FakeTimeProvider();
        await using var lease = Lease(background: true, time: time);
        var failedChannel = new ActiveWriteFailingChannel();
        var first = lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "active-failure",
            Channel = failedChannel,
        });
        first.StartReceiving((_, _) => ValueTask.CompletedTask);
        await failedChannel.ReadStarted;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lease.PublishAsync(
                new BusyChangedEvent { IsBusy = true },
                ct: TestContext.Current.CancellationToken).AsTask());

        await failedChannel.ReadCanceled;
        Assert.Equal(0, lease.ViewerCount);
        Assert.Null(lease.GetConnectedChannel("active-failure", 1));
        Assert.False(failedChannel.Reader.Completion.IsCompleted);
        await using var replacement = lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "active-failure",
            Channel = new TestChannel(),
        });
        Assert.Equal(1, lease.ViewerCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            first.PublishAsync(
                new BusyChangedEvent { IsBusy = false },
                Guid.NewGuid(),
                TestContext.Current.CancellationToken).AsTask());
        await first.DisposeAsync();
        Assert.Equal(1, lease.ViewerCount);
    }

    [Fact]
    public async Task ActiveWriteFailure_MainCreditAbortCannotPoisonCapturedOwnerPublication()
    {
        var chat = Chat();
        var channel = new DelayedWriteFailureChannel();
        RemoteAgentSessionLease lease = null!;
        Exception? capturedPublicationFailure = null;
        var failureObserved = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var publisherFinalized = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lease = Lease(true, chat.Object, publisherLifetimeHooks: new AttachmentPublisherLifetimeHooks
        {
            AfterDeliveryAborted = ownerGateHeld =>
            {
                chat.Raise(value => value.ToolsChanged += null, EventArgs.Empty);
                // Without owner serialization, force the captured publication through the
                // partially closed publisher while its failed ledger is still visible.
                if (!ownerGateHeld)
                {
                    try { lease.DrainPublicationsAsync().GetAwaiter().GetResult(); }
                    catch (Exception error) { capturedPublicationFailure = error; }
                }
                failureObserved.TrySetResult(ownerGateHeld);
            },
            BeforeCancellationDisposed = () => publisherFinalized.TrySetResult(),
        });
        lease.FaultObservations = new System.Collections.Concurrent.ConcurrentQueue<RemoteSessionFaultRecord>();
        await using var ownedLease = lease;
        var attachment = lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "credit-failure",
            AttachmentGenerationId = Guid.NewGuid(),
            MainAdmissionCredit = true,
            Channel = channel,
        });
        var publication = lease.PublishAsync(new BusyChangedEvent { IsBusy = true },
            ct: TestContext.Current.CancellationToken).AsTask();
        await channel.WriteStarted;
        channel.FailWrite();
        var originalFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => publication);
        var ownerGateHeld = await failureObserved.Task;
        await publisherFinalized.Task;
        Assert.Same(originalFailure, Assert.Single(lease.FaultObservations).Error);
        Assert.Null(capturedPublicationFailure);
        Assert.True(ownerGateHeld);
        await lease.DrainPublicationsAsync();
        await lease.WrittenPublicationsReleased;
        Assert.False(lease.IsFenced);
        Assert.Equal(0, lease.PendingPublications.Records);
        await using var replacement = lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "credit-failure",
            AttachmentGenerationId = Guid.NewGuid(),
            MainAdmissionCredit = true,
            Channel = new TestChannel(),
        });
        await attachment.DisposeAsync();
        Assert.Equal(1, lease.ViewerCount);
    }

    [Fact]
    public async Task ActiveWriteFailure_StalePublisherCallbackCannotDisconnectReplacementGeneration()
    {
        var time = new FakeTimeProvider();
        await using var lease = Lease(background: true, time: time);
        var failedChannel = new DelayedWriteFailureChannel();
        var first = lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "stale-failure",
            Channel = failedChannel,
        });
        var publication = lease.PublishAsync(
            new BusyChangedEvent { IsBusy = true },
            ct: TestContext.Current.CancellationToken).AsTask();
        await failedChannel.WriteStarted;
        await first.MarkTransportLostAsync();
        await using var replacement = lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "stale-failure",
            Channel = new TestChannel(),
        });

        failedChannel.FailWrite();
        await Assert.ThrowsAsync<InvalidOperationException>(() => publication);

        Assert.Equal(1, lease.ViewerCount);
        Assert.NotNull(lease.GetConnectedChannel("stale-failure", 2));
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.False(lease.IsFenced);
    }

    [Fact]
    public async Task ActiveWriteFailure_GraceExpiryDisposesRuntimeAndChildren()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var root = Chat();
        var child = new Mock<IAsyncDisposable>();
        var childDisposed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        child.Setup(value => value.DisposeAsync())
            .Callback(() => childDisposed.TrySetResult())
            .Returns(ValueTask.CompletedTask);
        var publisherFinalized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = new RemoteAgentSessionLease(
            "session",
            1,
            Epoch(),
            root.Object,
            continueInBackground: false,
            () => null!,
            timeProvider: time,
            publisherLifetimeHooks: new AttachmentPublisherLifetimeHooks
            {
                BeforeCancellationDisposed = () => publisherFinalized.TrySetResult(),
            },
            runtimeLifetime: new RuntimeTree(root.Object, child.Object));
        var attachment = lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "expiring-failure",
            Channel = new ActiveWriteFailingChannel(),
        });
        var released = attachment.Released;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lease.PublishAsync(
                new BusyChangedEvent { IsBusy = true },
                ct: ct).AsTask());
        await publisherFinalized.Task.WaitAsync(ct);
        Assert.Equal(0, lease.ViewerCount);
        Assert.False(lease.IsFenced);

        time.Advance(TimeSpan.FromSeconds(5));
        await released;
        await childDisposed.Task;

        Assert.True(lease.IsFenced);
        root.Verify(value => value.DisposeAsync(), Times.Once);
        child.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task ActiveWriteFailure_ReconnectCancelsGraceExpiry()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var publisherFinalized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lease = Lease(background: false, time: time,
            publisherLifetimeHooks: new AttachmentPublisherLifetimeHooks
            {
                BeforeCancellationDisposed = () => publisherFinalized.TrySetResult(),
            });
        lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "recovered-failure",
            Channel = new ActiveWriteFailingChannel(),
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lease.PublishAsync(
                new BusyChangedEvent { IsBusy = true },
                ct: ct).AsTask());
        // The write receipt faults before the publisher marks the attachment disconnected.
        await publisherFinalized.Task.WaitAsync(ct);
        Assert.Equal(0, lease.ViewerCount);

        var replacementChannel = new TestChannel();
        await using var replacement = lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "recovered-failure",
            Channel = replacementChannel,
        });

        time.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(1, lease.ViewerCount);
        Assert.Same(replacementChannel, lease.GetConnectedChannel("recovered-failure", 2));
        Assert.False(lease.IsFenced);
    }

    [Fact]
    public async Task TryTerminateAsync_ExactEpoch_FencesThenDisposesOnce()
    {
        await using var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        var chat = Chat();
        var lease = Lease(background: true, chat: chat.Object);
        await registry.GetOrStartAsync(Intent(), _ => Task.FromResult(lease), TestContext.Current.CancellationToken);
        Assert.True(await registry.TryTerminateAsync(new TerminateAgentSessionRuntimeRequest
        {
            SessionId = "session", OwnershipGeneration = 1, Epoch = lease.Epoch,
        }, TestContext.Current.CancellationToken));
        Assert.True(lease.IsFenced);
        chat.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task Attach_MultipleViewers_UsesIndependentAttachmentLeases()
    {
        await using var lease = Lease(background: true);
        await using var first = lease.Attach(Attach("a"));
        await using var second = lease.Attach(Attach("b"));
        Assert.Equal(2, lease.ViewerCount);
        await first.DisposeAsync();
        Assert.Equal(1, lease.ViewerCount);
        Assert.False(lease.IsFenced);
    }

    [Fact]
    public async Task ExplicitDetach_RemovesAttachmentWithoutCreatingReconnectReservation()
    {
        var time = new FakeTimeProvider();
        await using var lease = Lease(background: true, time: time);
        var attachment = lease.Attach(Attach("explicit"));

        await attachment.ReleaseExplicitlyAsync();
        time.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(0, lease.ViewerCount);
        await using var replacement = lease.Attach(Attach("explicit"));
        Assert.Equal(1, lease.ViewerCount);
        await attachment.MarkTransportLostAsync();
        Assert.Equal(1, lease.ViewerCount);
        Assert.NotNull(lease.GetConnectedChannel("explicit", 2));
    }

    [Fact]
    public async Task AttachmentDispose_NonFinalViewer_DoesNotDisposeRuntime()
    {
        var chat = Chat();
        await using var lease = Lease(background: false, chat: chat.Object);
        var first = lease.Attach(Attach("a"));
        await using var second = lease.Attach(Attach("b"));
        await first.DisposeAsync();
        Assert.Equal(1, lease.ViewerCount);
        Assert.False(lease.IsFenced);
        chat.Verify(value => value.DisposeAsync(), Times.Never);
    }

    [Fact]
    public async Task AttachmentDispose_LastViewer_DefaultPolicy_DisposesRuntime()
    {
        var terminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lease = Lease(background: false, persistTerminal: _ => { terminal.SetResult(); return ValueTask.CompletedTask; });
        var attachment = lease.Attach(Attach("a"));
        await attachment.DisposeAsync();
        await terminal.Task;
        Assert.True(lease.IsFenced);
    }

    [Fact]
    public async Task AttachmentDispose_LastViewer_BackgroundEnabled_PreservesRuntime()
    {
        await using var lease = Lease(background: true);
        var attachment = lease.Attach(Attach("a"));
        await attachment.DisposeAsync();
        Assert.Equal(0, lease.ViewerCount);
        Assert.False(lease.IsFenced);
    }

    [Fact]
    public async Task TransportLoss_ReconnectWithinFiveSeconds_ReusesAttachmentAndEpoch()
    {
        var time = new FakeTimeProvider();
        await using var lease = Lease(background: false, time: time);
        var first = lease.Attach(Attach("a"));
        await first.MarkTransportLostAsync();
        time.Advance(TimeSpan.FromSeconds(4));
        await using var reconnected = lease.Attach(Attach("a"));
        Assert.Equal(1, lease.ViewerCount);
        Assert.False(lease.IsFenced);
    }

    [Fact]
    public async Task TransportLoss_TransportHandleDisposal_PreservesReservationUntilGraceExpires()
    {
        var time = new FakeTimeProvider();
        await using var lease = Lease(background: false, time: time);
        var attachment = lease.Attach(Attach("a"));

        await attachment.MarkTransportLostAsync();
        await attachment.DisposeAsync();

        Assert.Equal(0, lease.ViewerCount);
        Assert.False(lease.IsFenced);
        time.Advance(TimeSpan.FromSeconds(5));
        await attachment.Released;
        Assert.True(lease.IsFenced);
    }

    [Fact]
    public async Task TransportLoss_GraceExpiresAsLastViewer_DefaultPolicy_DisposesRuntimeAndChildren()
    {
        var time = new FakeTimeProvider();
        var terminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lease = Lease(false, time: time, persistTerminal: _ => { terminal.TrySetResult(); return ValueTask.CompletedTask; });
        var attachment = lease.Attach(Attach("a"));
        await attachment.MarkTransportLostAsync();
        time.Advance(TimeSpan.FromSeconds(5));
        await terminal.Task;
        Assert.True(lease.IsFenced);
    }

    [Fact]
    public async Task TransportLoss_GraceExpiresAsLastViewer_BackgroundEnabled_PreservesRuntimeAndChildren()
    {
        var time = new FakeTimeProvider();
        var chat = Chat();
        await using var lease = Lease(true, chat: chat.Object, time: time);
        var attachment = lease.Attach(Attach("a"));
        await attachment.MarkTransportLostAsync();
        var released = attachment.Released;
        time.Advance(TimeSpan.FromSeconds(5));
        await released;
        Assert.Equal(0, lease.ViewerCount);
        Assert.False(lease.IsFenced);
        chat.Verify(value => value.DisposeAsync(), Times.Never);
    }

    [Fact]
    public async Task SetContinueInBackground_FalseAtZeroViewers_StopsImmediately()
    {
        var terminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lease = Lease(true, persistTerminal: _ => { terminal.SetResult(); return ValueTask.CompletedTask; });
        await lease.SetContinueInBackgroundAsync(false, TestContext.Current.CancellationToken);
        await terminal.Task;
        Assert.True(lease.IsFenced);
    }

    [Fact]
    public async Task SetContinueInBackground_TrueWithViewers_PersistsWithoutStopping()
    {
        var persisted = false;
        await using var lease = Lease(false, persistRetention: (value, _) => { persisted = value; return ValueTask.CompletedTask; });
        await using var attachment = lease.Attach(Attach("a"));
        await lease.SetContinueInBackgroundAsync(true, TestContext.Current.CancellationToken);
        Assert.True(persisted);
        Assert.False(lease.IsFenced);
    }

    [Fact]
    public async Task SetContinueInBackground_FalseWithViewers_PersistsWithoutStopping()
    {
        bool? persisted = null;
        await using var lease = Lease(true, persistRetention: (value, _) =>
        {
            persisted = value;
            return ValueTask.CompletedTask;
        });
        await using var attachment = lease.Attach(Attach("a"));
        await lease.SetContinueInBackgroundAsync(false, TestContext.Current.CancellationToken);
        Assert.False(persisted);
        Assert.False(lease.IsFenced);
        Assert.Equal(1, lease.ViewerCount);
    }

    [Fact]
    public async Task TryTerminateAsync_ConcurrentAttachOrPreferenceChange_TerminateWins()
    {
        var persistStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPersist = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lease = Lease(false, persistRetention: async (_, ct) =>
        {
            persistStarted.SetResult();
            await allowPersist.Task.WaitAsync(ct);
        });
        await using var attachment = lease.Attach(Attach("a"));
        var preference = lease.SetContinueInBackgroundAsync(true, TestContext.Current.CancellationToken).AsTask();
        await persistStarted.Task;
        var terminate = lease.TryTerminateAsync(TestContext.Current.CancellationToken).AsTask();
        allowPersist.SetResult();
        await preference;
        Assert.True(await terminate);
        Assert.True(lease.IsFenced);
        Assert.Throws<InvalidOperationException>(() => lease.Attach(Attach("late")));
    }

    [Fact]
    public async Task TryTerminateAsync_FencedCleanupRejectsConcurrentAttachAndPreferenceChange()
    {
        var persistenceStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPersistence = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lease = Lease(true, persistTerminal: async _ =>
        {
            persistenceStarted.SetResult();
            await allowPersistence.Task;
        });

        var terminate = lease.TryTerminateAsync(TestContext.Current.CancellationToken).AsTask();
        await persistenceStarted.Task;

        Assert.True(lease.IsFenced);
        Assert.Throws<InvalidOperationException>(() => lease.Attach(Attach("late")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lease.SetContinueInBackgroundAsync(false, TestContext.Current.CancellationToken).AsTask());

        allowPersistence.SetResult();
        Assert.True(await terminate);
    }

    [Fact]
    public async Task TryTerminateAsync_CancelledWaiter_DoesNotCancelCommittedCleanup()
    {
        var persistenceStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPersistence = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var terminated = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = Chat();
        await using var lease = Lease(true, chat: chat.Object, persistTerminal: async _ =>
        {
            persistenceStarted.SetResult();
            await allowPersistence.Task;
        });
        lease.Terminated += (_, _) => terminated.SetResult();
        using var cancellation = new CancellationTokenSource();
        var terminate = lease.TryTerminateAsync(cancellation.Token).AsTask();
        await persistenceStarted.Task;

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => terminate);
        allowPersistence.SetResult();
        await terminated.Task;

        Assert.True(lease.HasTerminated);
        chat.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task RuntimeDispose_ActiveAttachments_DisposesChildrenPersistsThenEmitsOneTerminal()
    {
        var order = new List<string>();
        var channel = new TestChannel();
        var chat = Chat();
        var childRuntime = new Mock<IAsyncDisposable>();
        childRuntime.Setup(value => value.DisposeAsync())
            .Callback(() => order.Add("child"))
            .Returns(ValueTask.CompletedTask);
        chat.Setup(value => value.DisposeAsync())
            .Callback(() => order.Add("root"))
            .Returns(ValueTask.CompletedTask);
        var runtimeTree = new RuntimeTree(chat.Object, childRuntime.Object);
        await using var lease = new RemoteAgentSessionLease(
            "session", 1, Epoch(), chat.Object, true, () => null!,
            persistTerminalAsync: _ =>
            {
                order.Add("persist");
                return ValueTask.CompletedTask;
            },
            runtimeLifetime: runtimeTree);
        lease.Attach(new AttachRemoteAgentSessionRequest { AttachmentToken = "a", Channel = channel });
        await lease.DisposeAsync();
        var frames = new List<JsonElement>();
        while (channel.Reader.TryRead(out var frame)) frames.Add(frame);
        Assert.Equal(["child", "root", "persist"], order);
        Assert.Single(frames, frame => frame.GetRawText().Contains("session-terminal", StringComparison.Ordinal));
        Assert.True(channel.IsDisposed);
        childRuntime.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task RuntimeDispose_ActiveTurn_FencesInterruptsPersistsTerminalThenClosesChannels()
    {
        var order = new List<string>();
        TestChannel? channel = null;
        channel = new TestChannel(() =>
        {
            var sawTerminal = false;
            while (channel!.Reader.TryRead(out var frame))
                sawTerminal |= frame.GetRawText().Contains("session-terminal", StringComparison.Ordinal);
            Assert.True(sawTerminal);
            order.Add("close");
        });
        var chat = Chat();
        chat.SetupGet(value => value.IsBusy).Returns(true);
        chat.Setup(value => value.InterruptAsync(It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("interrupt"))
            .Returns(Task.CompletedTask);
        chat.Setup(value => value.DisposeAsync()).Callback(() => order.Add("dispose")).Returns(ValueTask.CompletedTask);
        var lease = Lease(true, chat: chat.Object, persistTerminal: _ =>
        {
            order.Add("persist");
            return ValueTask.CompletedTask;
        });
        lease.Attach(new AttachRemoteAgentSessionRequest { AttachmentToken = "active", Channel = channel });
        await lease.DisposeAsync();
        Assert.Equal(["interrupt", "dispose", "persist", "close"], order);
        Assert.True(lease.IsFenced);
    }

    [Fact]
    public async Task RuntimeDispose_CleanupFailure_ClosesChannelsWithoutSuccessfulTerminalOrPersistence()
    {
        TestChannel? channel = null;
        channel = new TestChannel(() =>
        {
            var sawTerminal = false;
            while (channel!.Reader.TryRead(out var frame))
                sawTerminal |= frame.GetRawText().Contains("session-terminal", StringComparison.Ordinal);
            Assert.False(sawTerminal);
        });
        var runtimeTree = new Mock<IAsyncDisposable>();
        runtimeTree.Setup(value => value.DisposeAsync())
            .ThrowsAsync(new InvalidOperationException("runtime cleanup failed"));
        var persisted = 0;
        var terminated = 0;
        var lease = new RemoteAgentSessionLease(
            "session", 1, Epoch(), Chat().Object, true, () => null!,
            persistTerminalAsync: _ =>
            {
                Interlocked.Increment(ref persisted);
                return ValueTask.CompletedTask;
            },
            runtimeLifetime: runtimeTree.Object);
        lease.Terminated += (_, _) => Interlocked.Increment(ref terminated);
        lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "active",
            Channel = channel,
        });

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => lease.DisposeAsync().AsTask());

        Assert.True(channel.IsDisposed);
        Assert.True(lease.IsFenced);
        Assert.Contains(failure.InnerExceptions,
            error => error.Message == "runtime cleanup failed");
        Assert.False(lease.HasTerminated);
        Assert.Equal(0, persisted);
        Assert.Equal(0, terminated);
        runtimeTree.Verify(value => value.DisposeAsync(), Times.Once);
        await Assert.ThrowsAsync<AggregateException>(() => lease.DisposeAsync().AsTask());
        runtimeTree.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task RuntimeDispose_TerminalPersistenceFailure_PreventsTerminalAndRegistryRemoval()
    {
        var channel = new TestChannel();
        var lease = Lease(
            true,
            persistTerminal: _ => ValueTask.FromException(
                new InvalidOperationException("persistence failed")));
        await using var registry = new RemoteAgentSessionRuntimeRegistry(TimeProvider.System);
        await registry.GetOrStartAsync(
            Intent(), _ => Task.FromResult(lease), TestContext.Current.CancellationToken);
        lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "active",
            Channel = channel,
        });

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => lease.DisposeAsync().AsTask());

        Assert.Contains(failure.InnerExceptions,
            error => error.Message == "persistence failed");
        Assert.False(lease.HasTerminated);
        Assert.False(channel.Reader.TryRead(out var frame)
            && frame.GetRawText().Contains("session-terminal", StringComparison.Ordinal));
        var replacementCalls = 0;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            registry.GetOrStartAsync(
                Intent(),
                _ =>
                {
                    Interlocked.Increment(ref replacementCalls);
                    return Task.FromResult(Lease(background: true));
                },
                cancellation.Token).AsTask());
        Assert.Equal(0, replacementCalls);
    }

    [Fact]
    public async Task RuntimeDispose_PumpFinalizesBetweenQueueCompletionAndAbortCancellation_PreservesPrimaryFailure()
    {
        using var allowAbortCancellation = new ManualResetEventSlim();
        var queueCompleted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pumpFinalizing = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var testCancellation = TestContext.Current.CancellationToken;
        var lease = Lease(
            true,
            persistTerminal: _ => ValueTask.FromException(
                new InvalidOperationException("persistence failed")),
            publisherLifetimeHooks: new AttachmentPublisherLifetimeHooks
            {
                AfterQueueCompletedBeforeAbortCancellation = () =>
                {
                    queueCompleted.TrySetResult();
                    allowAbortCancellation.Wait(testCancellation);
                },
                BeforeCancellationDisposed = () => pumpFinalizing.TrySetResult(),
            });
        lease.Attach(Attach("active"));
        var disposal = Task.Run(
            () => lease.DisposeAsync().AsTask(),
            TestContext.Current.CancellationToken);

        await queueCompleted.Task;
        await pumpFinalizing.Task;
        allowAbortCancellation.Set();
        var failure = await Assert.ThrowsAsync<AggregateException>(() => disposal);

        Assert.Contains(failure.InnerExceptions,
            error => error.Message == "persistence failed");
        Assert.DoesNotContain(failure.InnerExceptions,
            error => error is ObjectDisposedException);
    }

    [Fact]
    public async Task RuntimeDispose_ConcurrentAttachmentAbort_PreservesPrimaryPersistenceFailure()
    {
        var persistenceEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePersistence = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = Lease(true, persistTerminal: PersistTerminalAsync);
        var attachment = lease.Attach(Attach("active"));
        var disposal = lease.DisposeAsync().AsTask();
        await persistenceEntered.Task;

        await attachment.ReleaseExplicitlyAsync();
        releasePersistence.TrySetResult();
        var failure = await Assert.ThrowsAsync<AggregateException>(() => disposal);

        Assert.Contains(failure.InnerExceptions,
            error => error.Message == "persistence failed");
        Assert.DoesNotContain(failure.InnerExceptions,
            error => error is ObjectDisposedException);

        async ValueTask PersistTerminalAsync(CancellationToken _)
        {
            persistenceEntered.TrySetResult();
            await releasePersistence.Task;
            throw new InvalidOperationException("persistence failed");
        }
    }

    [Fact]
    public async Task RuntimeDispose_FencedOpenTerminalWriterFails_PreservesOriginalFailure()
    {
        await using var fixture = new RemoteAgentSessionHostTests.HostFixture();
        var expected = new InvalidOperationException("owned terminal writer failed");
        await using var channel = new RemoteAgentSessionHostTests.GatedOpenChannel { TerminalFailure = expected };
        var open = fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach) with { Channel = channel },
            TestContext.Current.CancellationToken);
        await channel.InitialWriteStarted.WaitAsync(TestContext.Current.CancellationToken);
        var serializationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseSerialization = new ManualResetEventSlim();
        fixture.Runtime.BeforePublicationSerialization = _ =>
        {
            serializationEntered.TrySetResult();
            releaseSerialization.Wait(TestContext.Current.CancellationToken);
        };
        fixture.Runtime.BeforeFencedOpenDrainAsync = _ =>
        {
            activated.TrySetResult();
            return Task.CompletedTask;
        };
        var disposal = fixture.Runtime.DisposeAsync().AsTask();
        var concurrent = fixture.Runtime.DisposeAsync().AsTask();
        try
        {
            await serializationEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
            channel.AllowInitialWrite();
            await activated.Task.WaitAsync(TestContext.Current.CancellationToken);
            releaseSerialization.Set();
            await channel.TerminalWriteStarted.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(disposal.IsCompleted);
            Assert.False(concurrent.IsCompleted);
            Assert.False(channel.IsDisposed);
            channel.AllowTerminalWrite();
            var failure = await Assert.ThrowsAsync<AggregateException>(() => disposal);
            Assert.Contains(failure.InnerExceptions, error => ReferenceEquals(expected, error));
            Assert.DoesNotContain(failure.InnerExceptions, error => error is ObjectDisposedException);
            Assert.Same(failure, await Record.ExceptionAsync(() => concurrent));
            Assert.Same(failure, await Record.ExceptionAsync(() => open));
            Assert.Same(failure, await Record.ExceptionAsync(() => fixture.Runtime.DisposeAsync().AsTask()));
            Assert.True(channel.IsDisposed);
            Assert.True(fixture.Runtime.IsFenced);
            Assert.Equal(0, fixture.Runtime.ViewerCount);
            var snapshot = AgentSessionProtocolCodec.DeserializeFrame(await channel.Output.ReadAsync(
                TestContext.Current.CancellationToken));
            Assert.Equal("session-snapshot", snapshot.Type);
            Assert.False(channel.Output.TryRead(out _));
        }
        finally
        {
            releaseSerialization.Set();
            channel.AllowInitialWrite();
            channel.AllowTerminalWrite();
            await Record.ExceptionAsync(() => open);
            await Record.ExceptionAsync(() => disposal);
            await Record.ExceptionAsync(() => concurrent);
        }
    }

    [Fact]
    public async Task RuntimeDispose_AwaitsTerminalWriteBeforeClosingChannel()
    {
        var channel = new BlockingWriteChannel();
        var lease = Lease(background: true);
        lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "active",
            Channel = channel,
        });

        var dispose = lease.DisposeAsync().AsTask();
        await channel.WriteStarted;

        Assert.False(channel.IsDisposed);
        channel.AllowWrite();
        await dispose;

        Assert.True(channel.IsDisposed);
        Assert.Contains("session-terminal", channel.Written!.Value.GetRawText(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimeDispose_TerminalWriteFailureDoesNotCreateReconnectGrace()
    {
        var time = new FakeTimeProvider();
        var lease = Lease(background: true, time: time);
        var attachment = lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "terminal-failure",
            Channel = new ActiveWriteFailingChannel(),
        });

        await Assert.ThrowsAsync<AggregateException>(() => lease.DisposeAsync().AsTask());
        await attachment.Released;
        time.Advance(TimeSpan.FromSeconds(10));

        Assert.True(lease.IsFenced);
        Assert.Equal(0, lease.ViewerCount);
        Assert.Throws<InvalidOperationException>(() => lease.Attach(Attach("terminal-failure")));
    }

    [Fact]
    public async Task RuntimeDispose_InterruptAndChannelFailures_DoNotStrandRemainingCleanup()
    {
        var order = new List<string>();
        var chat = Chat();
        chat.SetupGet(value => value.IsBusy).Returns(true);
        chat.Setup(value => value.InterruptAsync(It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("interrupt"))
            .Returns(Task.FromException(new InvalidOperationException("interrupt failed")));
        chat.Setup(value => value.DisposeAsync())
            .Callback(() => order.Add("runtime"))
            .Returns(ValueTask.CompletedTask);
        var failing = new ThrowingChannel(() => order.Add("failing-channel"));
        var remaining = new TestChannel(() => order.Add("remaining-channel"));
        var lease = Lease(true, chat: chat.Object, persistTerminal: _ =>
        {
            order.Add("persist");
            return ValueTask.CompletedTask;
        });
        lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "failing",
            Channel = failing,
        });
        lease.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "remaining",
            Channel = remaining,
        });

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => lease.DisposeAsync().AsTask());

        Assert.Equal(
            ["interrupt", "runtime", "failing-channel", "remaining-channel"],
            order);
        Assert.Equal(2, failure.InnerExceptions.Count);
        Assert.True(remaining.IsDisposed);
        Assert.False(lease.HasTerminated);
    }

    [Fact]
    public async Task RuntimeDispose_InactiveTurn_DoesNotInterrupt()
    {
        var chat = Chat();
        chat.SetupGet(value => value.IsBusy).Returns(false);
        await using var lease = Lease(true, chat: chat.Object);

        await lease.DisposeAsync();

        chat.Verify(
            value => value.InterruptAsync(It.IsAny<CancellationToken>()),
            Times.Never);
        chat.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task RuntimeDispose_InFlightOwnershipRenewal_QuiescesBeforeTerminalPersistence()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-09-09T00:00:00Z"));
        var renewalStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var renewalExited = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var ownership = new AgentSessionOwnershipLease(
            time,
            async ct =>
            {
                renewalStarted.SetResult();
                try
                {
                    await new TaskCompletionSource().Task.WaitAsync(ct);
                    return null;
                }
                finally
                {
                    renewalExited.SetResult();
                }
            },
            _ => ValueTask.CompletedTask,
            _ => ValueTask.CompletedTask);
        ownership.Start(new(time.GetUtcNow(), time.GetUtcNow() + TimeSpan.FromSeconds(30), time.GetTimestamp()));
        await using var lease = new RemoteAgentSessionLease(
            "session", 1, Epoch(), Chat().Object, true, () => null!,
            persistTerminalAsync: _ =>
            {
                Assert.True(renewalExited.Task.IsCompleted);
                persisted.SetResult();
                return ValueTask.CompletedTask;
            },
            timeProvider: time,
            ownershipLease: ownership);
        time.Advance(TimeSpan.FromSeconds(10));
        await renewalStarted.Task;

        await lease.DisposeAsync();

        Assert.True(persisted.Task.IsCompleted);
    }

    private static PersistedAgentSessionRuntimeIntent Intent() => new()
    {
        AgentSessionId = "session",
        OwningProfileEntityId = "11111111-1111-1111-1111-111111111111",
        OwnershipGeneration = 1,
        ExecutorBindings = new ExecutorBindings
        {
            SessionExecutor = JsonDocument.Parse("""{"type":"local"}""").RootElement.Clone(),
        },
    };

    private static RemoteAgentSessionLease Lease(
        bool background,
        IAgentChat? chat = null,
        TimeProvider? time = null,
        Func<bool, CancellationToken, ValueTask>? persistRetention = null,
        Func<CancellationToken, ValueTask>? persistTerminal = null,
        AttachmentPublisherLifetimeHooks? publisherLifetimeHooks = null)
        => new("session", 1, Epoch(), chat ?? Chat().Object, background, () => null!,
            persistRetention, persistTerminal, time,
            publisherLifetimeHooks: publisherLifetimeHooks);

    private static Mock<IAgentChat> Chat()
    {
        var chat = new Mock<IAgentChat>();
        chat.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        chat.SetupGet(value => value.InputQueues).Returns(Mock.Of<IAgentInputQueues>());
        chat.SetupGet(value => value.RunningItems).Returns(new AgentChatRunningItemCollection());
        chat.SetupGet(value => value.SubAgents).Returns(
            new ReadOnlyObservableCollection<IRunningSubAgent>(new ObservableCollection<IRunningSubAgent>()));
        chat.SetupGet(value => value.Modals).Returns(
            new ReadOnlyObservableCollection<AgentChatModal>(new ObservableCollection<AgentChatModal>()));
        chat.Setup(value => value.GetToolSnapshot()).Returns([]);
        return chat;
    }

    private sealed class RuntimeTree(IAgentChat root, IAsyncDisposable child) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await child.DisposeAsync();
            await root.DisposeAsync();
        }
    }

    private static RuntimeEpoch Epoch() => new() { Value = Guid.NewGuid() };
    private static AttachRemoteAgentSessionRequest Attach(string token) => new()
    {
        AttachmentToken = token,
        Channel = new TestChannel(),
    };

    private sealed class TestChannel(Action? onDispose = null) : IMessageChannel
    {
        private readonly Channel<JsonElement> channel = Channel.CreateUnbounded<JsonElement>();
        public ChannelWriter<JsonElement> Writer => this.channel.Writer;
        public ChannelReader<JsonElement> Reader => this.channel.Reader;
        public bool IsDisposed { get; private set; }
        public ValueTask DisposeAsync()
        {
            this.IsDisposed = true;
            onDispose?.Invoke();
            this.channel.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingChannel(Action onDispose) : IMessageChannel
    {
        private readonly Channel<JsonElement> channel = Channel.CreateUnbounded<JsonElement>();
        public ChannelWriter<JsonElement> Writer => this.channel.Writer;
        public ChannelReader<JsonElement> Reader => this.channel.Reader;

        public ValueTask DisposeAsync()
        {
            onDispose();
            this.channel.Writer.TryComplete();
            return ValueTask.FromException(new InvalidOperationException("channel cleanup failed"));
        }
    }

    private sealed class BlockingWriteChannel : IMessageChannel
    {
        private readonly TaskCompletionSource writeStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource allowWrite =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<JsonElement> input = Channel.CreateUnbounded<JsonElement>();
        private readonly BlockingWriter writer;

        internal BlockingWriteChannel()
        {
            this.writer = new BlockingWriter(this);
        }

        public ChannelWriter<JsonElement> Writer => this.writer;
        public ChannelReader<JsonElement> Reader => this.input.Reader;
        internal Task WriteStarted => this.writeStarted.Task;
        internal JsonElement? Written { get; private set; }
        internal bool IsDisposed { get; private set; }
        internal void AllowWrite() => this.allowWrite.SetResult();

        public ValueTask DisposeAsync()
        {
            this.IsDisposed = true;
            this.input.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        private sealed class BlockingWriter(BlockingWriteChannel owner) : ChannelWriter<JsonElement>
        {
            public override bool TryComplete(Exception? error = null) => true;
            public override bool TryWrite(JsonElement item) => false;
            public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
                => new(owner.WaitUntilAllowedAsync(cancellationToken));

            public override ValueTask WriteAsync(
                JsonElement item, CancellationToken cancellationToken = default)
                => new(owner.WriteAsync(item, cancellationToken));
        }

        private async Task<bool> WaitUntilAllowedAsync(CancellationToken cancellationToken)
        {
            this.writeStarted.TrySetResult();
            await this.allowWrite.Task.WaitAsync(cancellationToken);
            return true;
        }

        private async Task WriteAsync(JsonElement item, CancellationToken cancellationToken)
        {
            this.writeStarted.TrySetResult();
            await this.allowWrite.Task.WaitAsync(cancellationToken);
            this.Written = item;
        }
    }

    private sealed class ActiveWriteFailingChannel : IMessageChannel
    {
        private readonly Channel<JsonElement> input = Channel.CreateUnbounded<JsonElement>();
        private readonly TaskCompletionSource readStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource readCanceled =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TrackingReader reader;
        private readonly FailingWriter writer = new();

        internal ActiveWriteFailingChannel()
        {
            this.reader = new TrackingReader(this);
        }

        public ChannelWriter<JsonElement> Writer => this.writer;
        public ChannelReader<JsonElement> Reader => this.reader;
        internal Task ReadStarted => this.readStarted.Task;
        internal Task ReadCanceled => this.readCanceled.Task;

        public ValueTask DisposeAsync()
        {
            this.input.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        private sealed class FailingWriter : ChannelWriter<JsonElement>
        {
            public override bool TryComplete(Exception? error = null) => true;
            public override bool TryWrite(JsonElement item) => false;
            public override ValueTask<bool> WaitToWriteAsync(
                CancellationToken cancellationToken = default)
                => new(true);
            public override ValueTask WriteAsync(
                JsonElement item,
                CancellationToken cancellationToken = default)
                => ValueTask.FromException(
                    new InvalidOperationException("active write failed"));
        }

        private sealed class TrackingReader(ActiveWriteFailingChannel owner)
            : ChannelReader<JsonElement>
        {
            public override Task Completion => owner.input.Reader.Completion;

            public override bool TryRead(out JsonElement item)
                => owner.input.Reader.TryRead(out item);

            public override ValueTask<bool> WaitToReadAsync(
                CancellationToken cancellationToken = default)
            {
                owner.readStarted.TrySetResult();
                cancellationToken.Register(
                    () => owner.readCanceled.TrySetResult());
                return owner.input.Reader.WaitToReadAsync(cancellationToken);
            }
        }
    }

    private sealed class DelayedWriteFailureChannel : IMessageChannel
    {
        private readonly Channel<JsonElement> input = Channel.CreateUnbounded<JsonElement>();
        private readonly TaskCompletionSource writeStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource failWrite =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly DelayedFailingWriter writer;

        internal DelayedWriteFailureChannel()
        {
            this.writer = new DelayedFailingWriter(this);
        }

        public ChannelWriter<JsonElement> Writer => this.writer;
        public ChannelReader<JsonElement> Reader => this.input.Reader;
        internal Task WriteStarted => this.writeStarted.Task;
        internal void FailWrite() => this.failWrite.TrySetResult();

        public ValueTask DisposeAsync()
        {
            this.input.Writer.TryComplete();
            this.failWrite.TrySetResult();
            return ValueTask.CompletedTask;
        }

        private sealed class DelayedFailingWriter(DelayedWriteFailureChannel owner)
            : ChannelWriter<JsonElement>
        {
            public override bool TryComplete(Exception? error = null) => true;
            public override bool TryWrite(JsonElement item) => false;
            public override ValueTask<bool> WaitToWriteAsync(
                CancellationToken cancellationToken = default)
                => new(true);
            public override ValueTask WriteAsync(
                JsonElement item,
                CancellationToken cancellationToken = default)
                => new(owner.WriteAsync());
        }

        private async Task WriteAsync()
        {
            this.writeStarted.TrySetResult();
            await this.failWrite.Task;
            throw new InvalidOperationException("delayed active write failed");
        }
    }
}
