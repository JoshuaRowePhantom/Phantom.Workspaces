using AgentSchema;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm.Tests;

public sealed partial class AgentChatFactoryTests
{
    [Theory]
    [InlineData("factory")]
    [InlineData("direct-termination")]
    [InlineData("exact-termination")]
    public async Task DisposeAsync_OnlyReportsCleanupFailureItOwns(string owner)
    {
        var factory = CreateFactory();
        var id = new AgentSessionId("cleanup-failure-owner");
        await using var lease = await factory.GetOrCreateAsync(id, EchoAgentDefinition);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("Controlled owned resource cleanup failure.");
        var resource = new Moq.Mock<IAsyncDisposable>();
        resource.Setup(value => value.DisposeAsync()).Returns(async () =>
        {
            entered.TrySetResult();
            await release.Task;
            throw failure;
        });
        lease.LocalAgentChat.RegisterOwnedResource(resource.Object);
        Task cleanup = owner switch
        {
            "factory" => factory.DisposeAsync().AsTask(),
            "direct-termination" => lease.LocalAgentChat.TerminateAsync(),
            _ => factory.TerminateExactAsync(id, lease.AgentChat),
        };
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var disposing = factory.DisposeAsync().AsTask();
            Assert.False(disposing.IsCompleted);
            release.TrySetResult();
            var original = await Assert.ThrowsAsync<AggregateException>(() => cleanup);
            Assert.Contains(failure, original.Flatten().InnerExceptions);
            Assert.Same(original, await Record.ExceptionAsync(() => lease.LocalAgentChat.ResourceCleanupCompletion));
            Assert.Same(owner == "factory" ? original : null, await Record.ExceptionAsync(() => disposing));
            Assert.False(lease.LocalAgentChat.IsTerminal);
            resource.Verify(value => value.DisposeAsync(), Moq.Times.Once);
        }
        finally
        {
            release.TrySetResult();
            await Record.ExceptionAsync(() => cleanup);
            await Record.ExceptionAsync(() => factory.DisposeAsync().AsTask());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartSession_FailedReplacementConstruction_RequiresResourceCleanupBeforeRetry(bool failCleanup)
    {
        var store = new FactoryBarrierStore(new InMemoryAgentPersistenceStore()) { BlockRestores = false };
        var factory = CreateFactory(store);
        var id = new AgentSessionId("blocked");
        var original = await factory.GetOrCreateAsync(id, EchoAgentDefinition);
        var startupFailure = new IOException("Controlled replacement initialization failure.");
        var cleanupFailure = new IOException("Controlled replacement resource cleanup failure.");
        var resource = new Moq.Mock<IAsyncDisposable>();
        resource.Setup(value => value.DisposeAsync()).Returns(() => failCleanup
            ? ValueTask.FromException(cleanupFailure) : ValueTask.CompletedTask);
        using var progress = new AgentChatAcquisitionProgress("blocked", chat =>
            Assert.IsType<AgentChat>(chat).RegisterOwnedResource(resource.Object));
        store.BlockRestores = true;
        store.Failure = startupFailure;
        store.Release.TrySetResult();
        try
        {
            var failure = await Record.ExceptionAsync(() => factory.RestartExactAsync(
                id, original.AgentChat, null, (_, _) => ValueTask.CompletedTask));
            Assert.NotNull(failure);
            if (failCleanup)
                Assert.Contains(cleanupFailure, Assert.IsType<AggregateException>(failure).Flatten().InnerExceptions);
            else
                Assert.Same(startupFailure, failure);
            Assert.Same(failure, await Record.ExceptionAsync(() => factory.GetAsync(id)));
            progress.Dispose();
            store.Failure = null;
            if (failCleanup)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => factory.RestartExactAsync(
                    id, original.AgentChat, null, (_, _) => ValueTask.CompletedTask));
                Assert.Equal(1, store.BlockedRestores);
            }
            else
            {
                await using var retry = await factory.RestartExactAsync(
                    id, original.AgentChat, null, (_, _) => ValueTask.CompletedTask);
                Assert.NotSame(original.AgentChat, retry.AgentChat);
                Assert.Equal(2, store.BlockedRestores);
                Assert.False(await factory.TerminateExactAsync(id, original.AgentChat));
            }
            var disposalFailure = await Record.ExceptionAsync(() => factory.DisposeAsync().AsTask());
            if (failCleanup)
                Assert.Contains(cleanupFailure, Assert.IsType<AggregateException>(disposalFailure).Flatten().InnerExceptions);
            else
                Assert.Null(disposalFailure);
            resource.Verify(value => value.DisposeAsync(), Moq.Times.Once);
        }
        finally
        {
            await Record.ExceptionAsync(() => factory.DisposeAsync().AsTask());
            await original.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task DisposeAsync_RestartConstructionRace_ConfirmsUnpublishedReplacementCleanup(
        bool lateConstruction, bool failCleanup, bool completeBeforeCatch)
    {
        var store = new FactoryBarrierStore(new InMemoryAgentPersistenceStore())
        {
            BlockRestores = false,
            IgnoreCancellation = true,
            BlockChildRestoreInstead = completeBeforeCatch,
        };
        var factory = CreateFactory(store);
        var id = new AgentSessionId("blocked");
        var original = await factory.GetOrCreateAsync(id, EchoAgentDefinition);
        store.BlockRestores = true;
        using var lifetime = new CancellationTokenSource();
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new IOException("Controlled replacement resource cleanup failure.");
        var resource = new Moq.Mock<IAsyncDisposable>();
        resource.Setup(value => value.DisposeAsync()).Returns(async () =>
        {
            cleanupEntered.TrySetResult();
            await releaseCleanup.Task;
            if (failCleanup)
                throw cleanupFailure;
        });
        AgentChat? replacement = null;
        using var progress = new AgentChatAcquisitionProgress("blocked", chat =>
        {
            replacement = Assert.IsType<AgentChat>(chat);
            replacement.RegisterOwnedResource(resource.Object);
        });
        Task<AgentChat>? cancelledWait = null;
        var restarting = factory.RestartExactAsync(id, original.AgentChat, null,
            (_, _) => ValueTask.CompletedTask, CancellationToken.None,
            _ => ValueTask.CompletedTask, lifetime.Token,
            beforeAwaitingReplacementForTesting: completeBeforeCatch ? async (creating, waiting) =>
            {
                await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(creating.IsCompleted);
                lifetime.Cancel();
                await Assert.ThrowsAsync<TaskCanceledException>(
                    () => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.True(waiting.IsCanceled);
                cancelledWait = waiting;
                store.Release.TrySetResult();
                Assert.Same(replacement, await creating.WaitAsync(TimeSpan.FromSeconds(10)));
            } : null);
        Task? disposing = null;
        try
        {
            await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(replacement);
            Assert.NotSame(original.AgentChat, replacement);
            if (lateConstruction)
            {
                if (!completeBeforeCatch)
                    lifetime.Cancel();
                var failure = await Assert.ThrowsAsync<AgentRuntimeRestartCleanupUnconfirmedException>(
                    () => restarting.WaitAsync(TimeSpan.FromSeconds(10)));
                if (completeBeforeCatch)
                    Assert.Same(cancelledWait, Assert.IsType<TaskCanceledException>(failure.InnerException).Task);
            }
            disposing = factory.DisposeAsync().AsTask();
            Assert.False(disposing.IsCompleted);
            store.Release.TrySetResult();
            await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(disposing.IsCompleted);
            Assert.False(replacement.ResourceCleanupCompletion.IsCompleted);
            releaseCleanup.TrySetResult();
            var restartFailure = await Record.ExceptionAsync(() => restarting);
            Assert.NotNull(restartFailure);
            if (!lateConstruction && !failCleanup)
                Assert.IsType<ObjectDisposedException>(restartFailure);
            var disposalFailure = await Record.ExceptionAsync(() => disposing);
            if (failCleanup)
            {
                Assert.Contains(cleanupFailure,
                    Assert.IsType<AggregateException>(disposalFailure).Flatten().InnerExceptions);
                await Assert.ThrowsAsync<AggregateException>(() => replacement.ResourceCleanupCompletion);
            }
            else
            {
                Assert.Null(disposalFailure);
                await replacement.ResourceCleanupCompletion;
            }
            await original.LocalAgentChat.ResourceCleanupCompletion;
            Assert.Empty(factory.RunningSessions);
            resource.Verify(value => value.DisposeAsync(), Moq.Times.Once);
            Assert.Same(disposalFailure, await Record.ExceptionAsync(() => factory.DisposeAsync().AsTask()));
        }
        finally
        {
            store.Release.TrySetResult();
            releaseCleanup.TrySetResult();
            await Record.ExceptionAsync(() => restarting);
            // Don't strand the test host if the regression leaves a successfully created chat unowned.
            if (completeBeforeCatch && disposing is null && replacement is not null)
                await Record.ExceptionAsync(() => replacement.DisposeAsync().AsTask());
            await Record.ExceptionAsync(() => disposing ?? factory.DisposeAsync().AsTask());
            await original.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_MultipleChats_SerializesCollectionCallbacksButNotResourceCleanup()
    {
        var scheduler = new GatedForegroundScheduler();
        await using var factory = CreateFactory(foregroundScheduler: scheduler);
        await using var first = await factory.GetOrCreateAsync(new("dispose-first"), EchoAgentDefinition);
        await using var second = await factory.GetOrCreateAsync(new("dispose-second"), EchoAgentDefinition);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstResource = new Moq.Mock<IAsyncDisposable>();
        firstResource.Setup(value => value.DisposeAsync()).Returns(() =>
        {
            firstEntered.TrySetResult();
            return new ValueTask(release.Task);
        });
        var secondResource = new Moq.Mock<IAsyncDisposable>();
        secondResource.Setup(value => value.DisposeAsync()).Returns(() =>
        {
            secondEntered.TrySetResult();
            return new ValueTask(release.Task);
        });
        first.LocalAgentChat.RegisterOwnedResource(firstResource.Object);
        second.LocalAgentChat.RegisterOwnedResource(secondResource.Object);
        scheduler.Pause();
        var disposing = factory.DisposeAsync().AsTask();
        try
        {
            await scheduler.Queued.Task;
            Assert.Equal(1, scheduler.QueuedTaskCount);
            scheduler.Resume();
            await Task.WhenAll(firstEntered.Task, secondEntered.Task).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(disposing.IsCompleted);
            Assert.Empty(factory.RunningSessions);
        }
        finally
        {
            scheduler.Resume();
            release.TrySetResult();
            await disposing;
        }
        firstResource.Verify(value => value.DisposeAsync(), Moq.Times.Once);
        secondResource.Verify(value => value.DisposeAsync(), Moq.Times.Once);
    }

    [Theory]
    [InlineData("release", false)]
    [InlineData("release", true)]
    [InlineData("terminate", false)]
    [InlineData("terminate", true)]
    [InlineData("factory", false)]
    [InlineData("factory", true)]
    public async Task Teardown_ForegroundRemovalFails_StillCleansCapturedRuntime(string operation, bool failCleanup)
    {
        var factory = CreateFactory();
        var id = new AgentSessionId("remove-failure");
        var lease = await factory.GetOrCreateAsync(id, EchoAgentDefinition);
        var notificationFailure = new InvalidOperationException("Controlled removal notification failure.");
        var cleanupFailure = new IOException("Controlled resource cleanup failure.");
        var resource = new Moq.Mock<IAsyncDisposable>();
        resource.Setup(value => value.DisposeAsync()).Returns(() => failCleanup
            ? ValueTask.FromException(cleanupFailure) : ValueTask.CompletedTask);
        lease.LocalAgentChat.RegisterOwnedResource(resource.Object);
        void FailRemove(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs change)
        {
            if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Remove)
                throw notificationFailure;
        }
        factory.RunningSessions.CollectionChanged += FailRemove;
        try
        {
            Task stopping = operation switch
            {
                "release" => lease.DisposeAsync().AsTask(),
                "terminate" => factory.TerminateExactAsync(id, lease.AgentChat),
                _ => factory.DisposeAsync().AsTask(),
            };
            var failure = await Record.ExceptionAsync(() => stopping);
            Assert.NotNull(failure);
            IEnumerable<Exception> errors = failure is AggregateException aggregate
                ? aggregate.Flatten().InnerExceptions : [failure];
            Assert.Contains(notificationFailure, errors);
            resource.Verify(value => value.DisposeAsync(), Moq.Times.Once);
            Assert.True(lease.LocalAgentChat.ResourceCleanupCompletion.IsCompleted);
            Assert.Empty(factory.RunningSessions);
            if (failCleanup)
            {
                Assert.Contains(cleanupFailure, errors);
                await Assert.ThrowsAsync<AggregateException>(() =>
                    lease.LocalAgentChat.ResourceCleanupCompletion);
            }
            else
            {
                await lease.LocalAgentChat.ResourceCleanupCompletion;
                Assert.True(lease.LocalAgentChat.IsTerminal);
            }
            if (operation != "factory")
                Assert.Same(failure, await Record.ExceptionAsync(() => factory.GetAsync(id)));
            var factoryFailure = await Record.ExceptionAsync(() => factory.DisposeAsync().AsTask());
            if (operation == "factory")
                Assert.Same(failure, factoryFailure);
            else
                Assert.Null(factoryFailure);
            resource.Verify(value => value.DisposeAsync(), Moq.Times.Once);
        }
        finally
        {
            factory.RunningSessions.CollectionChanged -= FailRemove;
            await Record.ExceptionAsync(() => factory.DisposeAsync().AsTask());
            await Record.ExceptionAsync(() => lease.LocalAgentChat.DisposeAsync().AsTask());
            await lease.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Teardown_RemovalNotificationFails_FactoryDisposalWaitsForOwnedCleanup(bool restart)
    {
        var factory = CreateFactory();
        var id = new AgentSessionId("remove-failure-drain");
        var lease = await factory.GetOrCreateAsync(id, EchoAgentDefinition);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resource = new Moq.Mock<IAsyncDisposable>();
        resource.Setup(value => value.DisposeAsync()).Returns(() =>
        {
            entered.TrySetResult();
            return new ValueTask(release.Task);
        });
        lease.LocalAgentChat.RegisterOwnedResource(resource.Object);
        var failure = new InvalidOperationException("Controlled removal notification failure.");
        void FailRemove(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs change)
        {
            if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Remove)
                throw failure;
        }
        factory.RunningSessions.CollectionChanged += FailRemove;
        var stopping = restart
            ? factory.RestartExactAsync(id, lease.AgentChat, null, (_, _) => ValueTask.CompletedTask)
            : (Task)lease.DisposeAsync().AsTask();
        try
        {
            if (restart)
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            else
                await Task.WhenAny(entered.Task, stopping).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(entered.Task.IsCompletedSuccessfully);
            if (restart)
                Assert.Same(failure, await Record.ExceptionAsync(() => stopping));
            else
                Assert.False(stopping.IsCompleted);
            var acquisition = factory.GetAsync(id);
            var disposing = factory.DisposeAsync().AsTask();
            Assert.False(disposing.IsCompleted);
            Assert.False(lease.LocalAgentChat.ResourceCleanupCompletion.IsCompleted);
            if (!restart)
                Assert.False(acquisition.IsCompleted);
            release.TrySetResult();
            Assert.Same(failure, await Record.ExceptionAsync(() => stopping));
            Assert.Same(failure, await Record.ExceptionAsync(() => acquisition));
            await disposing;
            await lease.LocalAgentChat.ResourceCleanupCompletion;
            resource.Verify(value => value.DisposeAsync(), Moq.Times.Once);
            Assert.True(lease.LocalAgentChat.IsTerminal);
        }
        finally
        {
            release.TrySetResult();
            factory.RunningSessions.CollectionChanged -= FailRemove;
            await Record.ExceptionAsync(() => stopping);
            await Record.ExceptionAsync(() => factory.DisposeAsync().AsTask());
            await lease.LocalAgentChat.DisposeAsync();
            await lease.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAsync_UnrelatedRestoreIsBlocked_AcquiresIndependentSession(bool ready)
    {
        var store = new FactoryBarrierStore(await CreatePopulatedStoreAsync(new("blocked")));
        await using var factory = CreateFactory(store);
        await using var previous = ready ? await factory.GetOrCreateAsync(new("independent"), EchoAgentDefinition) : null;
        var blocked = factory.GetAsync(new("blocked"));
        await store.Entered.Task;
        try
        {
            await using var independent = await factory.GetOrCreateAsync(new("independent"), EchoAgentDefinition)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(blocked.IsCompleted);
            if (previous is not null)
                Assert.Same(previous.AgentChat, independent.AgentChat);
        }
        finally { store.Release.TrySetResult(); }
        await using var restored = await blocked;
    }

    [Fact]
    public async Task GetOrCreateAsync_UnrelatedHistoryReadIsBlocked_AcquiresIndependentSessionAndSends()
    {
        var backing = await CreatePopulatedStoreAsync(new("history-read"));
        await backing.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "history-read" },
            NewMessages = [new(ChatRole.User, "persisted")],
        });
        // This baseline reads the persisted transcript before publishing it on foreground.
        var store = new FactoryBarrierStore(backing) { BlockHistoryReadForSession = "history-read" };
        AgentChat? constructing = null;
        var client = new DeterministicTestChatClient();
        var logger = new FactoryPhaseLogger();
        await using var factory = new AgentChatFactory(store,
            new() { ChatClientOverride = client, LoggerFactory = logger }, TaskScheduler.Default);
        using var progress = new AgentChatAcquisitionProgress("history-read",
            chat => constructing = Assert.IsType<AgentChat>(chat));
        var blocked = factory.GetOrCreateAsync(new("history-read"));
        try
        {
            await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains(logger.Messages, value => value.Contains("stage history-read") && value.Contains("started"));
            Assert.DoesNotContain(logger.Messages, HistoryReadCompleted);
            await using var independent = await factory.GetOrCreateAsync(new("independent"), EchoAgentDefinition)
                .WaitAsync(TimeSpan.FromSeconds(10));
            var response = client.EnqueueStreamingResponse();
            response.EnqueueUpdate(new(ChatRole.Assistant, "answer") { FinishReason = ChatFinishReason.Stop });
            response.Complete();
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            independent.LocalAgentChat.TurnCompleted += (_, _) => completed.TrySetResult();
            independent.LocalAgentChat.EnqueueUserMessage("request");
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(blocked.IsCompleted);
            Assert.False(constructing!.HistoryPopulated.IsCompleted);
            Assert.Single(logger.Messages, HistoryReadCompleted);
        }
        finally { store.Release.TrySetResult(); }
        await using var restored = await blocked;
        Assert.Single(restored.LocalAgentChat.History);
        Assert.Equal(2, logger.Messages.Count(HistoryReadCompleted));

        static bool HistoryReadCompleted(string value) =>
            value.Contains("stage history-read") && value.Contains("outcome completed");
    }

    [Fact]
    public async Task GetAsync_ConcurrentSameSessionInitialization_CreatesOneOwnedRuntime()
    {
        var store = new FactoryBarrierStore(await CreatePopulatedStoreAsync(new("blocked")));
        await using var factory = CreateFactory(store);
        var first = factory.GetAsync(new("blocked"));
        await store.Entered.Task;
        var second = factory.GetAsync(new("blocked"));
        store.Release.TrySetResult();
        var one = await first;
        var two = await second;
        Assert.Same(one.AgentChat, two.AgentChat);
        Assert.Equal(1, store.BlockedRestores);
        await one.DisposeAsync();
        Assert.Single(factory.RunningSessions);
        await two.DisposeAsync();
        Assert.Empty(factory.RunningSessions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAsync_OneWaiterCancels_PreservesOtherWaiterAndIndependentSession(bool cancelFirst)
    {
        var store = new FactoryBarrierStore(await CreatePopulatedStoreAsync(new("blocked")));
        await using var factory = CreateFactory(store);
        using var cancellation = new CancellationTokenSource();
        var first = factory.GetAsync(new("blocked"), ct: cancelFirst ? cancellation.Token : default);
        await store.Entered.Task;
        var second = factory.GetAsync(new("blocked"), ct: cancelFirst ? default : cancellation.Token);
        cancellation.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelFirst ? first : second);
            await using var independent = await factory.GetOrCreateAsync(new("independent"), EchoAgentDefinition)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False((cancelFirst ? second : first).IsCompleted);
        }
        finally { store.Release.TrySetResult(); }
        await using var survivor = await (cancelFirst ? second : first);
        Assert.Equal(1, store.BlockedRestores);
        Assert.Single(factory.RunningSessions);
    }

    [Fact]
    public async Task GetOrCreateAsync_BlockedSecretMaterialization_PreservesJoinedViewerAndIndependentSession()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var environment = new Core.Tests.McpCredentialTestEnvironment();
        environment.Acquire = async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return environment.Success();
        };
        await using var factory = new AgentChatFactory(new InMemoryAgentPersistenceStore(),
            environment.Services(new DeterministicTestChatClient()), TaskScheduler.Default);
        using var cancellation = new CancellationTokenSource();
        var first = factory.GetOrCreateAsync(new("secret-startup"), RequiredSecretDefinition(), ct: cancellation.Token);
        await entered.Task;
        var joined = factory.GetAsync(new("secret-startup"));
        cancellation.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            await using var independent = await factory.GetOrCreateAsync(new("independent"), EchoAgentDefinition)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(joined.IsCompleted);
            Assert.Single(environment.Requests);
            Assert.Empty(environment.HttpRequests);
        }
        finally { release.TrySetResult(); }
        await using var survivor = await joined;
        Assert.Single(environment.Requests);
        Assert.Single(factory.RunningSessions);
    }

    [Fact]
    public async Task GetOrCreateAsync_InitializationFails_SettlesFlightAndAllowsExactRetry()
    {
        var failure = new IOException("Controlled restore failure.");
        var store = new FactoryBarrierStore(await CreatePopulatedStoreAsync(new("blocked"))) { Failure = failure };
        await using var factory = CreateFactory(store);
        var owned = new Moq.Mock<IAsyncDisposable>();
        owned.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        using var progress = new AgentChatAcquisitionProgress("blocked", chat =>
            Assert.IsType<AgentChat>(chat).RegisterOwnedResource(owned.Object));
        var first = factory.GetOrCreateAsync(new("blocked"));
        await store.Entered.Task;
        var second = factory.GetOrCreateAsync(new("blocked"));
        store.Release.TrySetResult();
        Assert.Same(failure, await Record.ExceptionAsync(() => first));
        Assert.Same(failure, await Record.ExceptionAsync(() => second));
        Assert.Equal(1, store.BlockedRestores);
        Assert.Empty(factory.RunningSessions);
        owned.Verify(value => value.DisposeAsync(), Moq.Times.Once);
        progress.Dispose();
        store.Failure = null;
        await using var retry = await factory.GetOrCreateAsync(new("blocked"));
        Assert.Equal(2, store.BlockedRestores);
        Assert.Single(factory.RunningSessions);
    }

    [Fact]
    public async Task GetOrCreateAsync_ForegroundPublicationFails_CleansReadyRuntimeAndAllowsRetry()
    {
        await using var factory = CreateFactory();
        var failure = new InvalidOperationException("Controlled publication failure.");
        void FailAdd(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs change)
        {
            if (change.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add)
                throw failure;
        }
        factory.RunningSessions.CollectionChanged += FailAdd;
        var resource = new Moq.Mock<IAsyncDisposable>();
        resource.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        using var progress = new AgentChatAcquisitionProgress("publication", chat =>
            Assert.IsType<AgentChat>(chat).RegisterOwnedResource(resource.Object));
        try
        {
            Assert.Same(failure, await Record.ExceptionAsync(() =>
                factory.GetOrCreateAsync(new("publication"), EchoAgentDefinition)));
            Assert.Empty(factory.RunningSessions);
            resource.Verify(value => value.DisposeAsync(), Moq.Times.Once);
        }
        finally { factory.RunningSessions.CollectionChanged -= FailAdd; }
        progress.Dispose();
        await using var retry = await factory.GetAsync(new("publication"));
        Assert.Single(factory.RunningSessions);
    }

    [Fact]
    public async Task GetAsync_AllWaitersCancel_DrainsOldFlightBeforeExactRetry()
    {
        var store = new FactoryBarrierStore(await CreatePopulatedStoreAsync(new("blocked"))) { IgnoreCancellation = true };
        await using var factory = CreateFactory(store);
        using var cancellation = new CancellationTokenSource();
        var first = factory.GetAsync(new("blocked"), ct: cancellation.Token);
        await store.Entered.Task;
        var joined = factory.GetAsync(new("blocked"), ct: cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => joined);
        await store.CancellationObserved.Task;
        var retry = factory.GetAsync(new("blocked"));
        try
        {
            Assert.False(retry.IsCompleted);
            Assert.Equal(1, store.BlockedRestores);
            await using var independent = await factory.GetOrCreateAsync(new("independent"), EchoAgentDefinition);
        }
        finally { store.Release.TrySetResult(); }
        await using var replacement = await retry;
        Assert.Equal(2, store.BlockedRestores);
        Assert.Same(replacement.AgentChat, Assert.Single(factory.RunningSessions).AgentChat);
    }

    [Fact]
    public async Task GetAsync_FailedConstructionCleanup_RetainsExactFenceAndDisposesOnce()
    {
        var store = new FactoryBarrierStore(await CreatePopulatedStoreAsync(new("blocked")))
        {
            Failure = new IOException("Controlled initialization failure."),
        };
        var factory = CreateFactory(store);
        var resource = new Moq.Mock<IAsyncDisposable>();
        resource.Setup(value => value.DisposeAsync()).Returns(() =>
            ValueTask.FromException(new InvalidOperationException("Controlled cleanup failure.")));
        using var progress = new AgentChatAcquisitionProgress("blocked", chat =>
            Assert.IsType<AgentChat>(chat).RegisterOwnedResource(resource.Object));
        var first = factory.GetAsync(new("blocked"));
        await store.Entered.Task;
        var second = factory.GetAsync(new("blocked"));
        store.Release.TrySetResult();
        var failure = await Assert.ThrowsAsync<AggregateException>(() => first);
        Assert.Same(failure, await Record.ExceptionAsync(() => second));
        Assert.Same(failure, await Record.ExceptionAsync(() => factory.GetAsync(new("blocked"))));
        Assert.Same(failure, await Record.ExceptionAsync(() => factory.TerminateAsync(new("blocked"))));
        Assert.Same(failure, await Record.ExceptionAsync(() => factory.DisposeAsync().AsTask()));
        Assert.Equal(1, store.BlockedRestores);
        Assert.Empty(factory.RunningSessions);
        resource.Verify(value => value.DisposeAsync(), Moq.Times.Once);
    }

    [Fact]
    public async Task GetAsync_ForegroundAdmissionIsBlocked_CancelledViewerAndReadyLeaseRemainIndependent()
    {
        var store = new FactoryBarrierStore(await CreatePopulatedStoreAsync(new("blocked")));
        var scheduler = new GatedForegroundScheduler();
        await using var factory = CreateFactory(store, foregroundScheduler: scheduler);
        await using var ready = await factory.GetOrCreateAsync(new("independent"), EchoAgentDefinition);
        using var progress = new AgentChatAcquisitionProgress("blocked", _ => scheduler.Pause());
        var first = factory.GetAsync(new("blocked"));
        await store.Entered.Task;
        store.Release.TrySetResult();
        await scheduler.Queued.Task;
        using var cancellation = new CancellationTokenSource();
        var viewer = factory.GetAsync(new("blocked"), ct: cancellation.Token);
        cancellation.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => viewer);
            await using var joined = await factory.GetAsync(new("independent")).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(ready.AgentChat, joined.AgentChat);
            Assert.False(first.IsCompleted);
        }
        finally { scheduler.Resume(); }
        await using var restored = await first;
    }

    [Fact]
    public async Task TerminateExactAsync_CapturedStartup_DrainsOwnedCleanupBeforeReplacement()
    {
        var store = new FactoryBarrierStore(await CreatePopulatedStoreAsync(new("blocked")));
        await using var factory = CreateFactory(store);
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resource = new Moq.Mock<IAsyncDisposable>();
        resource.Setup(value => value.DisposeAsync()).Returns(() =>
        {
            disposing.TrySetResult();
            return new ValueTask(releaseCleanup.Task);
        });
        AgentChat? constructing = null;
        using var progress = new AgentChatAcquisitionProgress("blocked", chat =>
        {
            constructing = Assert.IsType<AgentChat>(chat);
            constructing.RegisterOwnedResource(resource.Object);
        });
        var first = factory.GetAsync(new("blocked"));
        await store.Entered.Task;
        var captured = constructing!;
        progress.Dispose();
        var stopping = factory.TerminateExactAsync(new("blocked"), captured);
        await disposing.Task;
        var retry = factory.GetAsync(new("blocked"));
        try
        {
            Assert.False(stopping.IsCompleted);
            Assert.False(retry.IsCompleted);
            Assert.Equal(1, store.BlockedRestores);
            Assert.False(await factory.TerminateExactAsync(new("blocked"), new Moq.Mock<IAgentChat>().Object));
            await using var independent = await factory.GetOrCreateAsync(new("independent"), EchoAgentDefinition)
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseCleanup.TrySetResult();
            store.Release.TrySetResult();
        }
        Assert.True(await stopping);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await using var replacement = await retry;
        Assert.NotSame(captured, replacement.AgentChat);
        Assert.False(await factory.TerminateExactAsync(new("blocked"), captured));
        Assert.Equal(2, store.BlockedRestores);
        resource.Verify(value => value.DisposeAsync(), Moq.Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeOrTerminate_InitializingFlight_CancelsAndCleansOwnedResourcesExactlyOnce(bool terminate)
    {
        var store = new FactoryBarrierStore(await CreatePopulatedStoreAsync(new("blocked")));
        await using var factory = CreateFactory(store);
        var owned = new Moq.Mock<IAsyncDisposable>();
        owned.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        using var progress = new AgentChatAcquisitionProgress("blocked", chat =>
            Assert.IsType<AgentChat>(chat).RegisterOwnedResource(owned.Object));
        var first = factory.GetAsync(new("blocked"));
        await store.Entered.Task;
        var joined = factory.GetAsync(new("blocked"));
        try
        {
            if (terminate)
                Assert.True(await factory.TerminateAsync(new("blocked")));
            else
                await Task.WhenAll(factory.DisposeAsync().AsTask(), factory.DisposeAsync().AsTask());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => joined);
            owned.Verify(value => value.DisposeAsync(), Moq.Times.Once);
            Assert.Empty(factory.RunningSessions);
            if (!terminate)
                await Assert.ThrowsAsync<ObjectDisposedException>(() => factory.GetAsync(new("blocked")));
        }
        finally { store.Release.TrySetResult(); }
    }

    [Fact]
    public async Task CreateAsync_ReservedInitialization_RejectsDuplicateAndSharesGetLease()
    {
        var store = new FactoryBarrierStore(new InMemoryAgentPersistenceStore());
        await using var factory = CreateFactory(store);
        var creating = factory.CreateAsync(EchoAgentDefinition, new("blocked"));
        await store.Entered.Task;
        var joining = factory.GetAsync(new("blocked"));
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                factory.CreateAsync(EchoAgentDefinition, new("blocked")));
            await using var independent = await factory.CreateAsync(EchoAgentDefinition, new("independent"));
            Assert.False(joining.IsCompleted);
        }
        finally { store.Release.TrySetResult(); }
        await using var owner = await creating;
        await using var viewer = await joining;
        Assert.Same(owner.AgentChat, viewer.AgentChat);
        Assert.Equal(1, store.BlockedRestores);
    }

    [Fact]
    public async Task RestartSession_BlockedCheckpointPersistence_DoesNotHoldSharedTable()
    {
        await using var factory = CreateFactory();
        await using var original = await factory.GetOrCreateAsync(new("checkpoint"), EchoAgentDefinition);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarting = factory.RestartExactAsync(new("checkpoint"), original.AgentChat, null, async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        await entered.Task;
        try
        {
            using var cancellation = new CancellationTokenSource();
            var sameSession = factory.GetAsync(new("checkpoint"), ct: cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sameSession);
            await using var independent = await factory.GetOrCreateAsync(new("independent"), EchoAgentDefinition)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(restarting.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await using var replacement = await restarting;
        Assert.True(original.LocalAgentChat.IsTerminal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FactoryPhaseTimings_SeparateTableFlightAndInitialization_ExcludePrivateValues(bool fail)
    {
        var logger = new FactoryPhaseLogger();
        var store = new FactoryBarrierStore(await CreatePopulatedStoreAsync(new("blocked")));
        if (fail)
            store.Failure = new IOException("private-failure-marker");
        await using var factory = new AgentChatFactory(store,
            new() { ChatClientOverride = new DeterministicTestChatClient(), LoggerFactory = logger }, TaskScheduler.Default);
        using var cancellation = new CancellationTokenSource();
        var creating = factory.GetAsync(new("blocked"));
        await store.Entered.Task;
        var cancelled = factory.GetAsync(new("blocked"), ct: cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        store.Release.TrySetResult();
        if (fail)
            await Assert.ThrowsAsync<IOException>(() => creating);
        else
        {
            await using var lease = await creating;
        }
        var logs = logger.Messages.ToArray();
        Assert.Contains(logs, value => value.Contains("table-wait") && value.Contains("acquired"));
        Assert.Contains(logs, value => value.Contains("session-flight") && value.Contains("cancelled"));
        Assert.Contains(logs, value => value.Contains("initialization") && value.Contains("started"));
        Assert.Contains(logs, value => value.Contains("session-flight") && value.Contains(fail ? "failed" : "ready"));
        Assert.Contains(logs, value => value.Contains("stage client-setup"));
        if (!fail)
        {
            Assert.Contains(logs, value => value.Contains("stage source-restore") && value.Contains("completed"));
            Assert.Contains(logs, value => value.Contains("stage foreground-admission"));
        }
        Assert.All(logs, value =>
        {
            Assert.Contains("elapsedMs", value);
            Assert.DoesNotContain("blocked", value);
            Assert.DoesNotContain("private-failure-marker", value);
        });
    }

    [Theory]
    [InlineData("phase table-wait")]
    [InlineData("phase initialization; outcome ready")]
    [InlineData("stage source-restore")]
    [InlineData("scope")]
    public async Task FactoryPhaseTimings_ThrowingDiagnosticSink_CannotOwnRuntimeAdmission(string failAt)
    {
        var logger = new FactoryPhaseLogger { ThrowWhenContains = failAt };
        await using var factory = new AgentChatFactory(new InMemoryAgentPersistenceStore(),
            new() { ChatClientOverride = new DeterministicTestChatClient(), LoggerFactory = logger }, TaskScheduler.Default);
        await using var first = await factory.GetOrCreateAsync(new("diagnostic-failure"), EchoAgentDefinition)
            .WaitAsync(TimeSpan.FromSeconds(10));
        await using var second = await factory.GetAsync(new("diagnostic-failure"));
        Assert.Same(first.AgentChat, second.AgentChat);
        Assert.Same(first.AgentChat, Assert.Single(factory.RunningSessions).AgentChat);
        Assert.False(first.LocalAgentChat.IsTerminal);
    }

    private sealed class FactoryPhaseLogger : ILoggerFactory, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();
        public string? ThrowWhenContains { get; init; }
        public ILogger CreateLogger(string categoryName) => categoryName == typeof(AgentChatFactory).FullName
            || categoryName == typeof(AgentChat).FullName
            ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            => ThrowWhenContains == "scope" ? throw new IOException("Controlled scope sink failure.") : null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.StartsWith("Agent factory ", StringComparison.Ordinal)
                || message.StartsWith("Agent initialization ", StringComparison.Ordinal))
            {
                if (ThrowWhenContains is { } failure && message.Contains(failure, StringComparison.Ordinal))
                    throw new IOException("Controlled diagnostic sink failure.");
                Messages.Enqueue(message);
            }
        }
    }

    [Fact]
    public async Task TerminateExactAsync_UnrelatedInitializationIsBlocked_TerminatesCapturedRuntime()
    {
        var store = new FactoryBarrierStore(await CreatePopulatedStoreAsync(new("blocked")));
        await using var factory = CreateFactory(store);
        await using var original = await factory.GetOrCreateAsync(new("independent"), EchoAgentDefinition);
        var blocked = factory.GetAsync(new("blocked"));
        await store.Entered.Task;
        try
        {
            Assert.True(await factory.TerminateExactAsync(new("independent"), original.AgentChat)
                .WaitAsync(TimeSpan.FromSeconds(10)));
            await original.DisposeAsync();
            await using var replacement = await factory.GetAsync(new("independent")).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotSame(original.AgentChat, replacement.AgentChat);
            Assert.False(await factory.TerminateExactAsync(new("independent"), original.AgentChat));
            Assert.False(blocked.IsCompleted);
        }
        finally { store.Release.TrySetResult(); }
        await using var restored = await blocked;
    }

    [Fact]
    public async Task RestartSession_UnrelatedInitializationIsBlocked_PreservesExactOwnerIsolation()
    {
        var store = new FactoryBarrierStore(await CreatePopulatedStoreAsync(new("blocked")));
        await using var factory = CreateFactory(store);
        await using var original = await factory.GetOrCreateAsync(new("independent"), EchoAgentDefinition);
        var blocked = factory.GetAsync(new("blocked"));
        await store.Entered.Task;
        try
        {
            var persisted = false;
            await using var replacement = await factory.RestartExactAsync(new("independent"), original.AgentChat, null,
                (_, _) => { persisted = true; return ValueTask.CompletedTask; })
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(persisted);
            Assert.True(original.LocalAgentChat.IsTerminal);
            Assert.NotSame(original.AgentChat, replacement.AgentChat);
            await original.DisposeAsync();
            Assert.False(await factory.TerminateExactAsync(new("independent"), original.AgentChat));
            await using var joined = await factory.GetAsync(new("independent"));
            Assert.Same(replacement.AgentChat, joined.AgentChat);
            Assert.False(blocked.IsCompleted);
        }
        finally { store.Release.TrySetResult(); }
        await using var restored = await blocked;
    }

    private sealed class FactoryBarrierStore(InMemoryAgentPersistenceStore backing) : IAgentPersistenceStore
    {
        public bool BlockRestores { get; set; } = true;
        public bool BlockChildRestoreInstead { get; init; }
        public string? BlockHistoryReadForSession { get; init; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? Failure { get; set; }
        public bool IgnoreCancellation { get; init; }
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int BlockedRestores;

        public async ValueTask<PersistedAgent?> RestoreAsync(RestoreRequest request, CancellationToken cancellationToken = default)
        {
            if (BlockRestores && !BlockChildRestoreInstead && request.AgentSessionId == "blocked")
            {
                Interlocked.Increment(ref BlockedRestores);
                using var registration = cancellationToken.Register(() => CancellationObserved.TrySetResult());
                Entered.TrySetResult();
                await Release.Task.WaitAsync(IgnoreCancellation ? CancellationToken.None : cancellationToken);
                if (Failure is { } failure)
                    throw failure;
            }
            return await backing.RestoreAsync(request, cancellationToken);
        }

        public ValueTask StoreAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
            => backing.StoreAsync(request, cancellationToken);
        public async ValueTask<ChatMessage[]> ReadMessagesAsync(ReadMessagesRequest request, CancellationToken cancellationToken = default)
        {
            if (BlockHistoryReadForSession is not null && request.AgentSessionId == BlockHistoryReadForSession)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return await backing.ReadMessagesAsync(request, cancellationToken);
        }
        public ValueTask AddSubAgentLinkAsync(string parentSessionId, string childSessionId, CancellationToken cancellationToken = default)
            => backing.AddSubAgentLinkAsync(parentSessionId, childSessionId, cancellationToken);
        public async ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(string parentSessionId, CancellationToken cancellationToken = default)
        {
            if (BlockRestores && BlockChildRestoreInstead && parentSessionId == "blocked")
            {
                Entered.TrySetResult();
                await Release.Task;
            }
            return await backing.ReadSubAgentChildIdsAsync(parentSessionId, cancellationToken);
        }
    }
}
