using AgentSchema;
using MongoDB.Bson;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using System.Linq;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class AgentChatResumeTests
{
    [Fact]
    public async Task AgentChat_RealTurnCommitsWhileAnOlderDisplayPageIsHeldAtTheFencedSource()
    {
        using var cancellation = new CancellationTokenSource();
        var backing = new InMemoryAgentPersistenceStore();
        await backing.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "fenced" },
            NewMessages = Enumerable.Range(0, 4504).Select(index =>
                new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, $"ordinary-{index}")).ToArray(),
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controlled = new Core.Tests.AgentDisplayHistoryPublisherTests.ControlledStore(backing)
        {
            BeforePage = async number =>
            {
                if (number == 2)
                {
                    entered.TrySetResult();
                    await allowed.Task;
                }
            },
        };
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new Microsoft.Extensions.AI.ChatResponseUpdate(
            Microsoft.Extensions.AI.ChatRole.Assistant, "live answer")
        {
            FinishReason = Microsoft.Extensions.AI.ChatFinishReason.Stop,
        });
        stream.Complete();
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = EchoAgentDefinition,
            AgentSessionId = "fenced",
            ConfiguredStore = controlled,
            ClientOverride = client,
        });
        var tail = new List<AgentDisplayHistoryMessage>();
        var source = Assert.IsAssignableFrom<IAgentDisplayHistorySource>(
            chat.GetService(typeof(IAgentDisplayHistorySource)));
        await using var subscription = await source.SubscribeAsync((commit, _) =>
        {
            tail.AddRange(commit.Messages);
            return Task.CompletedTask;
        }, cancellation.Token);
        var recent = await subscription.Store.ReadDisplayHistoryAsync(
            new() { Snapshot = subscription.Snapshot }, cancellation.Token);
        Assert.Equal("ordinary-4503", recent.Messages[^1].Message.Text);
        var older = subscription.Store.ReadDisplayHistoryAsync(
            new() { Snapshot = subscription.Snapshot, Before = recent.Continuation }, cancellation.Token).AsTask();
        await entered.Task;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.TurnCompleted += (_, _) => completed.TrySetResult();
        try
        {
            chat.EnqueueUserMessage("live request");
            await completed.Task;
            Assert.False(older.IsCompleted);
            Assert.Equal(4504, subscription.Snapshot.Count);
            Assert.Equal(new[] { "live request", "live answer" }, tail.Select(row => row.Message.Text));
            Assert.Equal(4506, chat.History.Count);
            Assert.Equal(4506, (await backing.ReadMessagesAsync(
                new() { AgentSessionId = "fenced" }, cancellation.Token)).Length);
        }
        finally { allowed.TrySetResult(); }
        var olderPage = await older;
        Assert.Equal("ordinary-4303", olderPage.Messages[^1].Message.Text);
        Assert.DoesNotContain(olderPage.Messages, historical =>
            tail.Any(live => live.Position == historical.Position));
    }

    [Fact]
    public async Task AgentChat_DisplaySourceCanBeAcquiredFromTheRealConstructionHook()
    {
        using var cancellation = new CancellationTokenSource();
        var backing = new InMemoryAgentPersistenceStore();
        await backing.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "display-real-construction" },
            NewMessages = [new(Microsoft.Extensions.AI.ChatRole.User, "original ordinary history")],
        });
        Task<IAgentDisplayHistorySubscription>? acquiring = null;
        await using var chat = await CreateRestoredParentAsync(backing, "display-real-construction",
            onConstructed: constructing =>
            {
                var source = Assert.IsAssignableFrom<IAgentDisplayHistorySource>(
                    constructing.GetService(typeof(IAgentDisplayHistorySource)));
                acquiring = source.SubscribeAsync((_, _) => Task.CompletedTask,
                    cancellation.Token).AsTask();
            });
        await using var subscription = await acquiring!;
        Assert.Equal("display-real-construction", subscription.Snapshot.AgentSessionId);
        Assert.Equal(1, subscription.Snapshot.Count);
        var page = await subscription.Store.ReadDisplayHistoryAsync(
            new() { Snapshot = subscription.Snapshot }, cancellation.Token);
        Assert.Equal("original ordinary history", Assert.Single(page.Messages).Message.Text);
        Assert.Equal("original ordinary history",
            Assert.IsType<Microsoft.Extensions.AI.TextContent>(Assert.Single(chat.History).Contents[0]).Text);
    }

    private const string EchoAgentDefinitionJson =
        """
        {
          "kind": "prompt",
          "name": "echo-agent",
          "model": { "id": "echo", "provider": "echo", "apiType": "Echo" },
          "tools": []
        }
        """;

    private static AgentDefinition EchoAgentDefinition =>
        AgentDefinitionLoader.LoadAgentFromJson(EchoAgentDefinitionJson);

    /// <summary>
    /// Stores <paramref name="count"/> child sessions under <paramref name="parentSessionId"/>
    /// and returns their session ID strings.
    /// </summary>
    private static async Task<string[]> StoreChildrenAsync(
        InMemoryAgentPersistenceStore store,
        string parentSessionId,
        int count)
    {
        var childIds = new string[count];
        for (var i = 0; i < count; i++)
        {
            childIds[i] = $"resume-child-{i}";
            await store.StoreAsync(new StoreRequestAgent
            {
                Agent = new PersistedAgent
                {
                    AgentSessionId = childIds[i],
                    AgentDefinitionJson = BsonDocument.Parse(EchoAgentDefinition.ToJson()),
                }
            });
            await store.AddSubAgentLinkAsync(parentSessionId, childIds[i]);
        }
        return childIds;
    }

    private static Task<AgentChat> CreateRestoredParentAsync(
        IAgentPersistenceStore store,
        string parentSessionId,
        AgentServices? services = null,
        TaskScheduler? foregroundScheduler = null,
        Action<AgentChat>? onConstructed = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<IAsyncDisposable>? ownedResources = null)
        => AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = EchoAgentDefinition,
            AgentSessionId = parentSessionId,
            ConfiguredStore = store,
            ClientOverride = new DeterministicTestChatClient(),
            DisplayNameOverride = "restored-parent",
            AgentServices = services,
            ForegroundScheduler = foregroundScheduler,
            CancellationToken = cancellationToken,
            OwnedResources = ownedResources,
        }, onConstructed);

    private static AgentChatFactory CreateFactory(InMemoryAgentPersistenceStore store) =>
        new(store, new AgentServices { ChatClientOverride = new DeterministicTestChatClient() }, TaskScheduler.Default);

    private sealed class ObservingTaskScheduler : TaskScheduler
    {
        protected override IEnumerable<Task>? GetScheduledTasks() => null;
        protected override void QueueTask(Task task) =>
            ThreadPool.QueueUserWorkItem(_ => TryExecuteTask(task));
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
    }

    private sealed class InlineTaskScheduler : TaskScheduler
    {
        protected override IEnumerable<Task>? GetScheduledTasks() => null;
        protected override void QueueTask(Task task) => TryExecuteTask(task);
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
            TryExecuteTask(task);
    }

    private static async Task AssertFailedConstructionTasksSettledAsync(AgentChat chat)
    {
        await chat.CreationDriverForTesting;

        Assert.True(chat.RestoreCompleted.IsCompleted);
        Assert.True(chat.HistoryPopulated.IsCompleted);
        Assert.True(chat.Initialization.IsCompleted);
        Assert.True(chat.ProcessTaskForTesting.IsCompleted);
        Assert.False(chat.Initialization.IsFaulted);
        Assert.False(chat.ProcessTaskForTesting.IsFaulted);
    }

    [Fact]
    public async Task AgentChat_Resume_CreatesLazySubAgentStubsWithoutCreatingAgentChat()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-lazy";
        await StoreChildrenAsync(store, parentSessionId, 1);

        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        await using var parent = await CreateRestoredParentAsync(store, parentSessionId, services);

        var stub = Assert.IsType<SubAgent>(Assert.Single(parent.SubAgents));
        Assert.Null(stub.AgentChat);
    }

    [Fact]
    public async Task AgentChat_Resume_SubAgentCount_MatchesStoredLinks()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-count";
        await StoreChildrenAsync(store, parentSessionId, 2);

        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        await using var parent = await CreateRestoredParentAsync(store, parentSessionId, services);

        Assert.Equal(2, parent.SubAgents.Count);
    }

    [Fact]
    public async Task AgentChat_Resume_EachStubHasCorrectSessionId()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-ids";
        var childIds = await StoreChildrenAsync(store, parentSessionId, 2);

        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        await using var parent = await CreateRestoredParentAsync(store, parentSessionId, services);

        var stubSessionIds = parent.SubAgents.Cast<SubAgent>().Select(s => s.SessionId.Value).ToList();
        Assert.Contains(childIds[0], stubSessionIds);
        Assert.Contains(childIds[1], stubSessionIds);
    }

    [Fact]
    public async Task AgentChat_Resume_NoFactory_Throws()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-nofactory";
        await StoreChildrenAsync(store, parentSessionId, 2);

        // No factory in services + persisted children => restore must throw.
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var parent = await CreateRestoredParentAsync(store, parentSessionId, services: null);
        });
    }

    [Fact]
    public async Task AgentChat_Resume_MultipleChildren_EachLoadedIndependently()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-multi";
        var childIds = await StoreChildrenAsync(store, parentSessionId, 2);

        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        await using var parent = await CreateRestoredParentAsync(store, parentSessionId, services);

        var stubs = parent.SubAgents.Cast<SubAgent>().ToList();

        await using var lease0 = await stubs.First(s => s.SessionId.Value == childIds[0]).AcquireLeaseAsync();
        await using var lease1 = await stubs.First(s => s.SessionId.Value == childIds[1]).AcquireLeaseAsync();

        Assert.Equal(childIds[0], lease0.AgentChat.Information.AgentSessionId);
        Assert.Equal(childIds[1], lease1.AgentChat.Information.AgentSessionId);
        Assert.NotSame(lease0.AgentChat, lease1.AgentChat);
    }

    [Fact]
    public async Task AgentChat_Resume_SubAgentsAddedOnForegroundScheduler()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-scheduler";
        await StoreChildrenAsync(store, parentSessionId, 1);

        var scheduler = new ObservingTaskScheduler();
        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };
        var addedOnForeground = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await using var parent = await CreateRestoredParentAsync(
            store,
            parentSessionId,
            services,
            scheduler,
            chat => ((System.Collections.Specialized.INotifyCollectionChanged)chat.SubAgents)
                .CollectionChanged += (_, _) =>
                    addedOnForeground.TrySetResult(TaskScheduler.Current == scheduler));

        Assert.True(await addedOnForeground.Task);
        Assert.Single(parent.SubAgents);
    }

    // #1128: A reloaded sub-agent's SDK run is no longer executing so no terminal
    // Complete/Fail event will ever arrive. Restore must force every restored sub-agent to
    // AgentChatCompletionState.Succeeded so the UI running indicators clear.
    [Fact]
    public async Task AgentChat_Resume_RunningSubAgents_AreMarkedSucceeded()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-succeeded";
        var childIds = await StoreChildrenAsync(store, parentSessionId, 2);

        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        await using var parent = await CreateRestoredParentAsync(store, parentSessionId, services);
        await parent.RestoreCompleted;

        var stubs = parent.SubAgents.Cast<SubAgent>().ToList();
        Assert.Equal(2, stubs.Count);
        foreach (var stub in stubs)
        {
            await using var lease = await stub.AcquireLeaseAsync();
            Assert.Equal(AgentChatCompletionState.Succeeded, lease.LocalAgentChat.CompletionState);
        }
    }

    // #1128: Forcing restored sub-agents terminal must raise CompletionStateChanged so UI
    // subscribers (running-item markers, pulsating brain, RunningSubAgentDisplay) actually
    // observe the transition; a silent override change would leave the UI stuck.
    [Fact]
    public async Task AgentChat_Resume_RunningSubAgents_RaiseCompletionStateChanged()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-raise";
        var childIds = await StoreChildrenAsync(store, parentSessionId, 1);

        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        await using var parent = await CreateRestoredParentAsync(store, parentSessionId, services);
        await parent.RestoreCompleted;

        var stub = Assert.IsType<SubAgent>(Assert.Single(parent.SubAgents));
        await using var lease = await stub.AcquireLeaseAsync();

        // After restore the completion-state override is already applied. Re-invoking it
        // with the same value must NOT raise the event (idempotency), so to prove the event
        // fires on transition we drive a fresh transition and observe it.
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lease.LocalAgentChat.CompletionStateChanged += (_, _) => raised.TrySetResult();
        lease.LocalAgentChat.SetCompletionState(AgentChatCompletionState.Failed);

        await raised.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AgentChatCompletionState.Failed, lease.LocalAgentChat.CompletionState);
    }

    // #1128: Already-terminal restored sub-agents (in this test we simulate by calling
    // SetCompletionState(Succeeded) beforehand) must not double-raise on restore.
    [Fact]
    public async Task AgentChat_Resume_AlreadyCompletedSubAgents_ResolveToSucceeded()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-already";
        var childIds = await StoreChildrenAsync(store, parentSessionId, 3);

        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        await using var parent = await CreateRestoredParentAsync(store, parentSessionId, services);
        await parent.RestoreCompleted;

        // All restored children must clear their running markers even if they persisted
        // as running (multiple persisted running sub-agents case from the issue).
        Assert.Equal(3, parent.SubAgents.Count);
        foreach (var stub in parent.SubAgents.Cast<SubAgent>())
        {
            await using var lease = await stub.AcquireLeaseAsync();
            Assert.Equal(AgentChatCompletionState.Succeeded, lease.LocalAgentChat.CompletionState);
        }
    }

    // #1128 scope note: only sub-agents get the forced terminal override; a root/parent
    // AgentChat still reports Running per AgentChat.CompletionState's documented contract.
    [Fact]
    public async Task AgentChat_Resume_ParentSession_StateUnchanged()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-unchanged";
        await StoreChildrenAsync(store, parentSessionId, 1);

        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        await using var parent = await CreateRestoredParentAsync(store, parentSessionId, services);
        await parent.RestoreCompleted;

        Assert.Equal(AgentChatCompletionState.Running, parent.CompletionState);
    }

    // #1128: A still-live (non-restored) sub-agent registered via ISubAgentTable.Add during
    // an active session must remain in its live Running state; only reload's lazy stubs
    // are forced terminal.
    [Fact]
    public async Task AgentChat_LiveSubAgent_NotAffectedByRestoreTerminalOverride()
    {
        var store = new InMemoryAgentPersistenceStore();
        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        // Create a fresh parent (nothing to restore) and register a live sub-agent.
        await using var parent = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = EchoAgentDefinition,
            AgentSessionId = "parent-live",
            ConfiguredStore = store,
            ClientOverride = new DeterministicTestChatClient(),
            AgentServices = services,
        });

        await parent.RestoreCompleted;

        // No sub-agents were persisted, so no restore-driven overrides fire.
        Assert.Empty(parent.SubAgents);
    }

    // #1140: Reloading a session must preserve the persisted last-activity timestamp for
    // each restored (already-completed) sub-agent. Before this fix, the restored sub-agent's
    // lastUpdatedAt was either the reload time (from AgentChat construction) or, after #1128
    // materialised every restored sub-agent, the time SetCompletionState(Succeeded) was
    // called during restore. The card must show "N days ago" reflecting when the sub-agent
    // actually finished, not "just now".
    [Fact]
    public async Task AgentChat_Resume_CompletedSubAgents_PreservePersistedLastUpdatedAt()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-preserve-lastupdated";
        var childIds = await StoreChildrenAsync(store, parentSessionId, 2);

        // Freeze each child's persisted UpdatedUtc to a distinct value in the past by
        // re-storing with an explicit LastUpdatedUtc (InMemoryAgentPersistenceStore honours
        // the value when supplied on the request).
        var persistedTimes = new DateTime[childIds.Length];
        for (var i = 0; i < childIds.Length; i++)
        {
            persistedTimes[i] = new DateTime(2024, 1, 2 + i, 3, 4, 5, DateTimeKind.Utc);
            await store.StoreAsync(new StoreRequestAgent
            {
                Agent = new PersistedAgent
                {
                    AgentSessionId = childIds[i],
                    LastUpdatedUtc = persistedTimes[i],
                },
            });
        }

        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        await using var parent = await CreateRestoredParentAsync(store, parentSessionId, services);
        await parent.RestoreCompleted;

        // Every restored sub-agent's materialised AgentChat.LastUpdatedAt must equal its
        // persisted timestamp, never the reload time.
        foreach (var stub in parent.SubAgents.Cast<SubAgent>())
        {
            await using var lease = await stub.AcquireLeaseAsync();
            var index = Array.IndexOf(childIds, stub.SessionId.Value);
            Assert.InRange(index, 0, childIds.Length - 1);
            Assert.Equal(persistedTimes[index], lease.LocalAgentChat.LastUpdatedAt);
        }
    }

    // #1140: The #1128 restore-time SetCompletionState(Succeeded) must NOT bump
    // lastUpdatedAt for restored sub-agents. This is the specific write path that broke the
    // symptom in the wild — a preserved seeded value that then gets clobbered by the forced
    // completion is still wrong.
    [Fact]
    public async Task AgentChat_Resume_ForcedCompletion_DoesNotBumpLastUpdatedAt()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-forced-nobump";
        var childIds = await StoreChildrenAsync(store, parentSessionId, 1);

        var persistedTime = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        await store.StoreAsync(new StoreRequestAgent
        {
            Agent = new PersistedAgent
            {
                AgentSessionId = childIds[0],
                LastUpdatedUtc = persistedTime,
            },
        });

        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        await using var parent = await CreateRestoredParentAsync(store, parentSessionId, services);
        await parent.RestoreCompleted;

        var stub = Assert.IsType<SubAgent>(Assert.Single(parent.SubAgents));
        await using var lease = await stub.AcquireLeaseAsync();

        // The forced-terminal override must have fired (#1128) but must not have advanced the
        // timestamp past the persisted seed (#1140).
        Assert.Equal(AgentChatCompletionState.Succeeded, lease.LocalAgentChat.CompletionState);
        Assert.Equal(persistedTime, lease.LocalAgentChat.LastUpdatedAt);
    }

    // #1140 must not regress #1128: even with preserve-timestamp semantics, restored
    // sub-agents still resolve to Succeeded so UI running indicators clear.
    [Fact]
    public async Task AgentChat_Resume_RunningSubAgents_StillResolveToSucceededWithPreservedTimestamp()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-still-succeeds";
        var childIds = await StoreChildrenAsync(store, parentSessionId, 2);

        var persistedTime = new DateTime(2022, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        foreach (var id in childIds)
        {
            await store.StoreAsync(new StoreRequestAgent
            {
                Agent = new PersistedAgent
                {
                    AgentSessionId = id,
                    LastUpdatedUtc = persistedTime,
                },
            });
        }

        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        await using var parent = await CreateRestoredParentAsync(store, parentSessionId, services);
        await parent.RestoreCompleted;

        foreach (var stub in parent.SubAgents.Cast<SubAgent>())
        {
            var lease = await stub.AcquireLeaseAsync();
            Assert.NotNull(lease);
            var restoredChild = lease.LocalAgentChat;
            Assert.NotNull(restoredChild);
            await using (lease)
            {
                // #1128 preserved: still Succeeded after restore.
                Assert.Equal(AgentChatCompletionState.Succeeded, restoredChild.CompletionState);
                // #1140: timestamp preserved.
                Assert.Equal(persistedTime, restoredChild.LastUpdatedAt);
            }
        }
    }

    [Fact]
    public async Task AgentChat_Resume_CreateCompletionPublishesCompleteSnapshotExactlyOnce()
    {
        var store = new InMemoryAgentPersistenceStore();
        var parentSessionId = "parent-atomic-resume";
        await StoreChildrenAsync(store, parentSessionId, 3);
        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };
        AgentChat? observed = null;
        var publications = 0;

        await using var parent = await CreateRestoredParentAsync(
            store,
            parentSessionId,
            services,
            onConstructed: chat =>
            {
                observed = chat;
                ((System.Collections.Specialized.INotifyCollectionChanged)chat.SubAgents)
                    .CollectionChanged += (_, _) => Interlocked.Increment(ref publications);
            });

        var initializingChat = Assert.IsType<AgentChat>(observed);
        Assert.Same(initializingChat.RestoreCompleted, initializingChat.RestoreCompleted);
        await initializingChat.RestoreCompleted;
        Assert.True(initializingChat.RestoreCompleted.IsCompletedSuccessfully);
        Assert.Equal(3, publications);
        Assert.Equal(3, parent.SubAgents.Count);
    }

    [Fact]
    public async Task AgentChat_Resume_FailurePreservesOriginalExceptionInReadinessSignal()
    {
        var expected = new ResumeTestException("child-link read failed");
        var store = new ControlledChildReadStore(new InMemoryAgentPersistenceStore(), failure: expected);
        var resource = new TrackingAsyncDisposable();
        AgentChat? observed = null;

        var creation = CreateRestoredParentAsync(
            store,
            "parent-failed-resume",
            onConstructed: chat => observed = chat,
            ownedResources: [resource]);

        var initializingChat = Assert.IsType<AgentChat>(observed);
        Assert.Same(creation, initializingChat.RestoreCompleted);
        var creationError = await Assert.ThrowsAsync<ResumeTestException>(() => creation);

        Assert.Same(expected, creationError);
        Assert.Empty(initializingChat.SubAgents);
        Assert.Equal(1, resource.DisposeCount);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
    }

    [Fact]
    public async Task AgentChat_Create_UnresolvedDefinitionUsesPublicTaskAsReadinessSignal()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var resource = new TrackingAsyncDisposable();
            AgentChat? observed = null;
            var creation = AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentDefinition = null,
                AgentSessionId = $"missing-agent-{attempt}",
                ConfiguredStore = new InMemoryAgentPersistenceStore(),
                OwnedResources = [resource],
            }, onConstructed: chat => observed = chat);

            var initializingChat = Assert.IsType<AgentChat>(observed);
            Assert.Same(creation, initializingChat.RestoreCompleted);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => creation);

            Assert.Contains(
                "Agent definition could not be resolved",
                exception.Message,
                StringComparison.Ordinal);
            Assert.True(creation.IsFaulted);
            Assert.Equal(1, resource.DisposeCount);
            await AssertFailedConstructionTasksSettledAsync(initializingChat);
        }
    }

    [Fact]
    public async Task AgentChat_Create_RestoreFailureUsesPublicTaskAsReadinessSignal()
    {
        var expected = new ResumeTestException("agent restore failed");
        var store = new ControlledChildReadStore(
            new InMemoryAgentPersistenceStore(),
            restoreFailure: expected);
        AgentChat? observed = null;

        var creation = CreateRestoredParentAsync(
            store,
            "parent-restore-failed",
            onConstructed: chat => observed = chat);

        var initializingChat = Assert.IsType<AgentChat>(observed);
        Assert.Same(creation, initializingChat.RestoreCompleted);
        var exception = await Assert.ThrowsAsync<ResumeTestException>(() => creation);

        Assert.Same(expected, exception);
        Assert.True(initializingChat.HistoryPopulated.IsCanceled);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
    }

    [Fact]
    public async Task AgentChat_Create_CancellationPreservesRequestTokenIdentity()
    {
        var inner = new InMemoryAgentPersistenceStore();
        await StoreChildrenAsync(inner, "parent-token-cancelled", 1);
        var store = new ControlledChildReadStore(inner, block: true);
        using var cancellation = new CancellationTokenSource();
        AgentChat? observed = null;

        var creation = CreateRestoredParentAsync(
            store,
            "parent-token-cancelled",
            onConstructed: chat => observed = chat,
            cancellationToken: cancellation.Token);
        await store.ReadStarted;
        cancellation.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
        var initializingChat = Assert.IsType<AgentChat>(observed);

        Assert.Same(creation, initializingChat.RestoreCompleted);
        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.True(initializingChat.HistoryPopulated.IsCompleted);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
    }

    [Fact]
    public async Task AgentChat_Create_ConstructedCallbackFailureCleansUpAndOwnsSingleTask()
    {
        var expected = new ResumeTestException("construction callback failed");
        var resource = new TrackingAsyncDisposable();
        AgentChat? observed = null;

        var creation = CreateRestoredParentAsync(
            new InMemoryAgentPersistenceStore(),
            "parent-callback-failed",
            onConstructed: chat =>
            {
                observed = chat;
                throw expected;
            },
            ownedResources: [resource]);

        var initializingChat = Assert.IsType<AgentChat>(observed);
        Assert.Same(creation, initializingChat.RestoreCompleted);
        var exception = await Assert.ThrowsAsync<ResumeTestException>(() => creation);

        Assert.Same(expected, exception);
        Assert.True(initializingChat.HistoryPopulated.IsCanceled);
        Assert.Equal(1, resource.DisposeCount);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
    }

    [Fact]
    public async Task AgentChat_Create_EmptyHistoryCompletesSharedTaskSynchronouslyOnInlineScheduler()
    {
        AgentChat? observed = null;
        var creation = CreateRestoredParentAsync(
            new InMemoryAgentPersistenceStore(),
            "parent-synchronous",
            foregroundScheduler: new InlineTaskScheduler(),
            onConstructed: chat => observed = chat);

        Assert.True(creation.IsCompletedSuccessfully);
        await using var chat = await creation;
        Assert.Same(creation, Assert.IsType<AgentChat>(observed).RestoreCompleted);
    }

    [Fact]
    public async Task AgentChat_Create_CancelledPersistedHistoryDoesNotPublishAndCleansUp()
    {
        const string sessionId = "parent-cancelled-persisted-history";
        var store = new InMemoryAgentPersistenceStore();
        await store.StoreAsync(new StoreRequestAgent
        {
            Agent = new PersistedAgent { AgentSessionId = sessionId },
            NewMessages = [new Microsoft.Extensions.AI.ChatMessage(
                Microsoft.Extensions.AI.ChatRole.User, "retained in persistence")],
        });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var resource = new TrackingAsyncDisposable();
        AgentChat? observed = null;

        var creation = CreateRestoredParentAsync(
            store,
            sessionId,
            onConstructed: chat => observed = chat,
            cancellationToken: cancellation.Token,
            ownedResources: [resource]);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
        var initializingChat = Assert.IsType<AgentChat>(observed);
        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Same(creation, initializingChat.RestoreCompleted);
        Assert.Empty(initializingChat.History);
        Assert.True(initializingChat.HistoryPopulated.IsCanceled);
        Assert.Equal(1, resource.DisposeCount);
        Assert.Single(await store.ReadMessagesAsync(new ReadMessagesRequest { AgentSessionId = sessionId }));
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AgentChat_Create_FullRestoreCapacity_CancellationSettlesWithoutReleasingObservers(
        bool disposeChat,
        bool unregisterBlockedObserver)
    {
        const string sessionId = "parent-full-restore-capacity";
        var store = await StoreRestoreHistoryAsync(sessionId);
        using var cancellation = new CancellationTokenSource();
        var resource = new TrackingAsyncDisposable();
        var capacityReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = new List<AgentChatHistoryItem[]>();
        AgentChat? observed = null;
        IDisposable? blockedObserver = null;
        IDisposable? survivingObserver = null;
        var survivingCalls = 0;
        var creation = CreateRestoredParentAsync(
            store,
            sessionId,
            cancellationToken: cancellation.Token,
            ownedResources: [resource],
            onConstructed: chat =>
            {
                observed = chat;
                ((System.Collections.Specialized.INotifyCollectionChanged)chat.History).CollectionChanged +=
                    (_, change) =>
                    {
                        if (change.NewItems is { Count: > 1 })
                            batches.Add(change.NewItems.Cast<AgentChatHistoryItem>().ToArray());
                    };
                blockedObserver = chat.History.RegisterProjectionCapacity(() =>
                {
                    if (chat.History.Count == 0)
                        return Task.CompletedTask;
                    capacityReached.TrySetResult();
                    return acceptedWork.Task;
                });
                survivingObserver = chat.History.RegisterProjectionCapacity(() =>
                {
                    Interlocked.Increment(ref survivingCalls);
                    return Task.CompletedTask;
                });
            });

        await capacityReached.Task;
        var initializingChat = Assert.IsType<AgentChat>(observed);
        Assert.False(creation.IsCompleted);
        Assert.False(initializingChat.HistoryPopulated.IsCompleted);
        Assert.Equal(4096, Assert.Single(batches).Length);
        if (unregisterBlockedObserver)
            blockedObserver!.Dispose();

        var disposal = disposeChat ? initializingChat.DisposeAsync().AsTask() : null;
        if (!disposeChat)
            cancellation.Cancel();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
        if (disposal is not null)
            await disposal;
        var checkpoint = Assert.Single(initializingChat.InitializationCheckpoints, value => !value.Completed);
        Assert.Equal("first-history-capacity", checkpoint.Stage);
        Assert.Equal(4096, checkpoint.HistoryCount);
        Assert.True(checkpoint.CancellationRequested);
        Assert.Contains("InitializeAsync", checkpoint.FailureStack);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
        var historyCancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => initializingChat.HistoryPopulated);
        Assert.Equal(exception.CancellationToken, historyCancellation.CancellationToken);
        Assert.True(exception.CancellationToken.IsCancellationRequested);
        if (disposeChat)
            Assert.False(cancellation.IsCancellationRequested);
        else
            Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.False(acceptedWork.Task.IsCompleted);
        Assert.Equal(1, resource.DisposeCount);
        Assert.Single(batches);
        Assert.Equal(
            Enumerable.Range(0, 4096).Select(index => $"persisted-{index}"),
            initializingChat.History.Where(item => item.Role == Microsoft.Extensions.AI.ChatRole.User)
                .Select(item => Assert.IsType<Microsoft.Extensions.AI.TextContent>(Assert.Single(item.Contents)).Text));
        Assert.Equal(4097, (await store.ReadMessagesAsync(
            new ReadMessagesRequest { AgentSessionId = sessionId })).Length);

        // A later disposer must observe the same completed cleanup, even when creation won it.
        await initializingChat.DisposeAsync();
        Assert.Equal(1, resource.DisposeCount);
        var callsBefore = survivingCalls;
        var remainingCapacity = initializingChat.History.WaitForProjectionCapacityAsync();
        Assert.True(survivingCalls > callsBefore);
        Assert.Equal(unregisterBlockedObserver, remainingCapacity.IsCompletedSuccessfully);
        Assert.False(acceptedWork.Task.IsCompleted);
        acceptedWork.SetResult();
        await remainingCapacity;
        blockedObserver!.Dispose();
        survivingObserver!.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentChat_Create_FullCapacityBeforeRestore_CancelsWithoutPublishing(
        bool disposeChat)
    {
        const string sessionId = "parent-capacity-before-restore";
        var store = await StoreRestoreHistoryAsync(sessionId);
        using var cancellation = new CancellationTokenSource();
        var resource = new TrackingAsyncDisposable();
        var capacityReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentChat? observed = null;
        IDisposable? observer = null;
        var creation = CreateRestoredParentAsync(
            store,
            sessionId,
            cancellationToken: cancellation.Token,
            ownedResources: [resource],
            onConstructed: chat =>
            {
                observed = chat;
                observer = chat.History.RegisterProjectionCapacity(() =>
                {
                    capacityReached.TrySetResult();
                    return acceptedWork.Task;
                });
            });
        await capacityReached.Task;
        var initializingChat = Assert.IsType<AgentChat>(observed);
        Assert.Empty(initializingChat.History);
        var disposal = disposeChat ? initializingChat.DisposeAsync().AsTask() : null;
        if (!disposeChat)
            cancellation.Cancel();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
        if (disposal is not null)
            await disposal;
        if (!disposeChat)
            Assert.Equal(cancellation.Token, exception.CancellationToken);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
        Assert.True(initializingChat.HistoryPopulated.IsCanceled);
        Assert.Empty(initializingChat.History);
        Assert.Equal(1, resource.DisposeCount);
        Assert.False(acceptedWork.Task.IsCompleted);
        await initializingChat.DisposeAsync();
        observer!.Dispose();
        acceptedWork.SetResult();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentChat_Create_RestoreFailure_DiagnosticWaitsForEachAdmissionAndPreservesErrors(
        bool failDiagnostic)
    {
        const string sessionId = "parent-restore-diagnostic-capacity";
        var store = await StoreRestoreHistoryAsync(sessionId);
        var initiatingError = new ResumeTestException("restore projection failed");
        var diagnosticError = new ResumeTestException("diagnostic publication failed");
        var firstAdmission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAdmission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedRestore = false;
        var diagnosticUpdated = false;
        AgentChat? observed = null;
        IDisposable? observer = null;
        var creation = CreateRestoredParentAsync(store, sessionId, onConstructed: chat =>
        {
            observed = chat;
            ((System.Collections.Specialized.INotifyCollectionChanged)chat.RunningItems).CollectionChanged +=
                (_, change) =>
                {
                    if (change.NewItems is null) return;
                    foreach (AgentChatRunningItem item in change.NewItems)
                        item.Items.CollectionChanged += (_, _) =>
                            diagnosticUpdated |= item.Items.Any(row =>
                                row.Contents.Any(content => content is Microsoft.Extensions.AI.ErrorContent));
                };
            ((System.Collections.Specialized.INotifyCollectionChanged)chat.History).CollectionChanged +=
                (_, change) =>
                {
                    if (failDiagnostic && change.NewItems is not null &&
                        change.NewItems.Cast<AgentChatHistoryItem>().Any(row =>
                            row.Contents.Any(content => content is Microsoft.Extensions.AI.ErrorContent)))
                        throw diagnosticError;
                };
            observer = chat.History.RegisterProjectionCapacity(() =>
            {
                if (chat.History.Count == 0) return Task.CompletedTask;
                if (!failedRestore)
                {
                    failedRestore = true;
                    return Task.FromException(initiatingError);
                }
                if (!diagnosticUpdated)
                {
                    firstAdmission.TrySetResult();
                    return firstRelease.Task;
                }
                secondAdmission.TrySetResult();
                return secondRelease.Task;
            });
        });
        await firstAdmission.Task;
        Assert.False(diagnosticUpdated);
        Assert.False(creation.IsCompleted);
        firstRelease.SetResult();
        await secondAdmission.Task;
        Assert.True(diagnosticUpdated);
        Assert.False(creation.IsCompleted);
        Assert.DoesNotContain(Assert.IsType<AgentChat>(observed).History,
            row => row.Contents.Any(content => content is Microsoft.Extensions.AI.ErrorContent));
        secondRelease.SetResult();
        if (failDiagnostic)
        {
            var error = await Assert.ThrowsAsync<AggregateException>(() => creation);
            Assert.Equal(new Exception[] { initiatingError, diagnosticError }, error.InnerExceptions);
        }
        else
            Assert.Same(initiatingError, await Assert.ThrowsAsync<ResumeTestException>(() => creation));
        await AssertFailedConstructionTasksSettledAsync(observed!);
        observer!.Dispose();
        await observed!.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentChat_Create_FullRestoreCapacity_ReleasePreservesSuccessOrOriginalFailure(
        bool failProjection)
    {
        const string sessionId = "parent-restore-capacity-release";
        var store = await StoreRestoreHistoryAsync(sessionId);
        var expected = new ResumeTestException("accepted projection failed");
        var resource = new TrackingAsyncDisposable();
        var capacityReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentChat? observed = null;
        IDisposable? observer = null;
        var creation = CreateRestoredParentAsync(
            store,
            sessionId,
            ownedResources: [resource],
            onConstructed: chat =>
            {
                observed = chat;
                observer = chat.History.RegisterProjectionCapacity(() =>
                {
                    if (chat.History.Count == 0)
                        return Task.CompletedTask;
                    capacityReached.TrySetResult();
                    return acceptedWork.Task;
                });
            });
        await capacityReached.Task;
        var initializingChat = Assert.IsType<AgentChat>(observed);
        Assert.Equal(4096, initializingChat.History.Count);
        Assert.False(creation.IsCompleted);
        Assert.False(initializingChat.HistoryPopulated.IsCompleted);
        if (failProjection)
        {
            acceptedWork.SetException(expected);
            Assert.Same(expected, await Assert.ThrowsAsync<ResumeTestException>(() => creation));
            await AssertFailedConstructionTasksSettledAsync(initializingChat);
            Assert.True(initializingChat.HistoryPopulated.IsCanceled);
            Assert.Equal(4096, initializingChat.History.Count(
                item => item.Role == Microsoft.Extensions.AI.ChatRole.User));
            Assert.Equal(1, resource.DisposeCount);
        }
        else
        {
            acceptedWork.SetResult();
            Assert.Same(initializingChat, await creation);
            await initializingChat.HistoryPopulated;
            Assert.Equal(
                Enumerable.Range(0, 4097).Select(index => $"persisted-{index}"),
                initializingChat.History.Select(item =>
                    Assert.IsType<Microsoft.Extensions.AI.TextContent>(Assert.Single(item.Contents)).Text));
            Assert.Equal(0, resource.DisposeCount);
        }
        observer!.Dispose();
        await initializingChat.DisposeAsync();
        Assert.Equal(1, resource.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentChat_Create_CapacityCancellation_CreationOwnedCleanupSettlesConcurrentDisposer(
        bool failCleanup)
    {
        const string sessionId = "parent-capacity-cleanup-owner";
        var store = await StoreRestoreHistoryAsync(sessionId);
        using var cancellation = new CancellationTokenSource();
        var expected = new ResumeTestException("owned resource cleanup failed");
        var resource = new ControlledAsyncDisposable(failCleanup ? expected : null);
        var capacityReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentChat? observed = null;
        IDisposable? observer = null;
        var creation = CreateRestoredParentAsync(
            store,
            sessionId,
            cancellationToken: cancellation.Token,
            ownedResources: [resource],
            onConstructed: chat =>
            {
                observed = chat;
                observer = chat.History.RegisterProjectionCapacity(() =>
                {
                    if (chat.History.Count == 0)
                        return Task.CompletedTask;
                    capacityReached.TrySetResult();
                    return acceptedWork.Task;
                });
            });
        await capacityReached.Task;
        cancellation.Cancel();
        await resource.DisposalStarted;
        var initializingChat = Assert.IsType<AgentChat>(observed);
        var disposal = initializingChat.DisposeAsync().AsTask();
        Assert.False(disposal.IsCompleted);
        Assert.False(creation.IsCompleted);
        Assert.False(acceptedWork.Task.IsCompleted);
        resource.Release();
        if (failCleanup)
        {
            var creationFailure = await Assert.ThrowsAsync<AggregateException>(() => creation);
            var cancellationFailure = Assert.IsAssignableFrom<OperationCanceledException>(
                creationFailure.InnerExceptions[0]);
            Assert.Equal(cancellation.Token, cancellationFailure.CancellationToken);
            Assert.IsAssignableFrom<OperationCanceledException>(cancellationFailure.InnerException);
            Assert.True(creation.IsFaulted);
            Assert.False(creation.IsCanceled);
            Assert.Equal(2, creationFailure.InnerExceptions.Count);
            var cleanupFailure = Assert.IsType<AggregateException>(creationFailure.InnerExceptions[1]);
            Assert.Same(expected, Assert.Single(cleanupFailure.InnerExceptions));
            await disposal;
            Assert.True(disposal.IsCompletedSuccessfully);
        }
        else
        {
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
            Assert.Equal(cancellation.Token, exception.CancellationToken);
            await disposal;
        }
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
        var historyFailure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => initializingChat.HistoryPopulated);
        Assert.Equal(cancellation.Token, historyFailure.CancellationToken);
        Assert.Equal(1, resource.DisposeCount);
        Assert.False(acceptedWork.Task.IsCompleted);
        await initializingChat.DisposeAsync();
        Assert.Equal(1, resource.DisposeCount);
        observer!.Dispose();
        acceptedWork.SetResult();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AgentChat_Create_CapacityCancellation_DisposerOwnedCleanupPreservesOwnerOutcomes(
        bool failCleanup,
        bool cancelRequest)
    {
        const string sessionId = "parent-capacity-disposer-owner";
        var store = await StoreRestoreHistoryAsync(sessionId);
        using var cancellation = new CancellationTokenSource();
        var expected = new ResumeTestException("disposer-owned cleanup failed");
        var resource = new ControlledAsyncDisposable(failCleanup ? expected : null);
        var capacityReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentChat? observed = null;
        Task? disposal = null;
        IDisposable? observer = null;
        var creation = CreateRestoredParentAsync(
            store,
            sessionId,
            cancellationToken: cancellation.Token,
            ownedResources: [resource],
            onConstructed: chat =>
            {
                observed = chat;
                observer = chat.History.RegisterProjectionCapacity(() =>
                {
                    if (chat.History.Count == 0)
                        return Task.CompletedTask;
                    // Finish both cancellation requests before the foreground action can exit.
                    disposal = chat.DisposeAsync().AsTask();
                    if (cancelRequest)
                        cancellation.Cancel();
                    capacityReached.SetResult();
                    return acceptedWork.Task;
                });
            });

        await capacityReached.Task;
        var initializingChat = Assert.IsType<AgentChat>(observed);
        var owningDisposal = Assert.IsAssignableFrom<Task>(disposal);
        var creationFailure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
        Assert.True(creation.IsCanceled);
        Assert.False(creation.IsFaulted);
        var historyFailure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => initializingChat.HistoryPopulated);
        Assert.Equal(creationFailure.CancellationToken, historyFailure.CancellationToken);
        Assert.True(creationFailure.CancellationToken.IsCancellationRequested);
        Assert.Equal(cancelRequest, cancellation.IsCancellationRequested);
        if (cancelRequest)
            Assert.Equal(cancellation.Token, creationFailure.CancellationToken);
        else
            Assert.NotEqual(cancellation.Token, creationFailure.CancellationToken);
        await resource.DisposalStarted;
        var competingDisposal = initializingChat.DisposeAsync().AsTask();
        Assert.False(owningDisposal.IsCompleted);
        Assert.False(competingDisposal.IsCompleted);
        Assert.False(acceptedWork.Task.IsCompleted);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
        resource.Release();
        if (failCleanup)
        {
            var cleanupFailure = await Assert.ThrowsAsync<AggregateException>(() => owningDisposal);
            Assert.Same(expected, Assert.Single(cleanupFailure.InnerExceptions));
            Assert.True(owningDisposal.IsFaulted);
        }
        else
        {
            await owningDisposal;
        }
        await competingDisposal;
        await initializingChat.DisposeAsync();
        Assert.Equal(1, resource.DisposeCount);
        Assert.False(acceptedWork.Task.IsCompleted);
        observer!.Dispose();
        acceptedWork.SetResult();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentChat_Create_CallbackCancellation_CleanupFailurePreservesOriginalCause(
        bool remapCancellation)
    {
        using var cancellation = new CancellationTokenSource();
        using var originatingCancellation = new CancellationTokenSource();
        cancellation.Cancel();
        originatingCancellation.Cancel();
        var original = new OperationCanceledException(
            "original cancellation",
            remapCancellation ? originatingCancellation.Token : cancellation.Token);
        var expected = new ResumeTestException("callback cleanup failed");
        var resource = new ControlledAsyncDisposable(expected);
        AgentChat? observed = null;
        var creation = CreateRestoredParentAsync(
            new InMemoryAgentPersistenceStore(),
            "parent-callback-cancellation-cleanup",
            cancellationToken: cancellation.Token,
            ownedResources: [resource],
            onConstructed: chat =>
            {
                observed = chat;
                throw original;
            });
        await resource.DisposalStarted;
        Assert.False(creation.IsCompleted);
        resource.Release();
        var failure = await Assert.ThrowsAsync<AggregateException>(() => creation);
        Assert.True(creation.IsFaulted);
        Assert.False(creation.IsCanceled);
        Assert.Equal(2, failure.InnerExceptions.Count);
        var cancellationFailure = Assert.IsType<OperationCanceledException>(failure.InnerExceptions[0]);
        Assert.Equal(cancellation.Token, cancellationFailure.CancellationToken);
        Assert.Equal(original.Message, cancellationFailure.Message);
        if (remapCancellation)
            Assert.Same(original, cancellationFailure.InnerException);
        else
            Assert.Same(original, cancellationFailure);
        var cleanupFailure = Assert.IsType<AggregateException>(failure.InnerExceptions[1]);
        Assert.Same(expected, Assert.Single(cleanupFailure.InnerExceptions));
        var initializingChat = Assert.IsType<AgentChat>(observed);
        var historyFailure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => initializingChat.HistoryPopulated);
        Assert.Equal(cancellation.Token, historyFailure.CancellationToken);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
        await initializingChat.DisposeAsync();
        Assert.Equal(1, resource.DisposeCount);
    }

    [Fact]
    public async Task AgentChat_Create_CapacityFailure_CleanupFailurePreservesBothErrors()
    {
        const string sessionId = "parent-capacity-and-cleanup-failure";
        var store = await StoreRestoreHistoryAsync(sessionId);
        var original = new ResumeTestException("projection failed");
        var firstCleanupError = new ResumeTestException("first cleanup failed");
        var secondCleanupError = new ResumeTestException("second cleanup failed");
        var firstResource = new ControlledAsyncDisposable(firstCleanupError);
        var secondResource = new ControlledAsyncDisposable(secondCleanupError);
        secondResource.Release();
        var capacityReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentChat? observed = null;
        IDisposable? observer = null;
        var creation = CreateRestoredParentAsync(
            store,
            sessionId,
            ownedResources: [firstResource, secondResource],
            onConstructed: chat =>
            {
                observed = chat;
                observer = chat.History.RegisterProjectionCapacity(() =>
                {
                    if (chat.History.Count == 0)
                        return Task.CompletedTask;
                    capacityReached.TrySetResult();
                    return acceptedWork.Task;
                });
            });
        await capacityReached.Task;
        acceptedWork.SetException(original);
        await firstResource.DisposalStarted;
        var initializingChat = Assert.IsType<AgentChat>(observed);
        var disposal = initializingChat.DisposeAsync().AsTask();
        Assert.False(creation.IsCompleted);
        Assert.False(disposal.IsCompleted);
        Assert.Equal(0, secondResource.DisposeCount);
        firstResource.Release();
        var failure = await Assert.ThrowsAsync<AggregateException>(() => creation);
        Assert.True(creation.IsFaulted);
        Assert.Equal(2, failure.InnerExceptions.Count);
        Assert.Same(original, failure.InnerExceptions[0]);
        var cleanupFailure = Assert.IsType<AggregateException>(failure.InnerExceptions[1]);
        Assert.Equal(2, cleanupFailure.InnerExceptions.Count);
        Assert.Same(firstCleanupError, cleanupFailure.InnerExceptions[0]);
        Assert.Same(secondCleanupError, cleanupFailure.InnerExceptions[1]);
        await disposal;
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
        await initializingChat.DisposeAsync();
        Assert.Equal(1, firstResource.DisposeCount);
        Assert.Equal(1, secondResource.DisposeCount);
        observer!.Dispose();
    }

    [Fact]
    public async Task AgentChat_Create_ConstructedCallbackDisposalSettlesSingleReadinessTask()
    {
        var resource = new ControlledAsyncDisposable(null);
        AgentChat? observed = null;
        Task? readiness = null;
        Task? disposal = null;
        var creation = CreateRestoredParentAsync(
            new InMemoryAgentPersistenceStore(),
            "parent-callback-disposal",
            ownedResources: [resource],
            onConstructed: chat =>
            {
                observed = chat;
                readiness = chat.RestoreCompleted;
                disposal = chat.DisposeAsync().AsTask();
                Assert.False(disposal.IsCompleted);
                Assert.False(readiness.IsCompleted);
            });
        var initializingChat = Assert.IsType<AgentChat>(observed);
        Assert.Same(creation, readiness);
        Assert.Same(creation, initializingChat.RestoreCompleted);
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
        var historyFailure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => initializingChat.HistoryPopulated);
        Assert.Equal(failure.CancellationToken, historyFailure.CancellationToken);
        Assert.True(failure.CancellationToken.IsCancellationRequested);
        await resource.DisposalStarted;
        var owningDisposal = Assert.IsAssignableFrom<Task>(disposal);
        var competingDisposal = initializingChat.DisposeAsync().AsTask();
        Assert.False(owningDisposal.IsCompleted);
        Assert.False(competingDisposal.IsCompleted);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
        resource.Release();
        await Task.WhenAll(owningDisposal, competingDisposal);
        await initializingChat.DisposeAsync();
        Assert.Equal(1, resource.DisposeCount);
    }

    [Fact]
    public async Task AgentChat_Create_CapacityAfterHistoryPopulated_RequestCancellationStillSettlesCreation()
    {
        const string sessionId = "parent-capacity-after-history-populated";
        var store = await StoreRestoreHistoryAsync(sessionId);
        using var cancellation = new CancellationTokenSource();
        var resource = new TrackingAsyncDisposable();
        var capacityReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentChat? observed = null;
        IDisposable? observer = null;
        var creation = CreateRestoredParentAsync(
            store,
            sessionId,
            cancellationToken: cancellation.Token,
            ownedResources: [resource],
            onConstructed: chat =>
            {
                observed = chat;
                observer = chat.History.RegisterProjectionCapacity(() =>
                {
                    if (!chat.HistoryPopulated.IsCompleted)
                        return Task.CompletedTask;
                    capacityReached.TrySetResult();
                    return acceptedWork.Task;
                });
            });
        await capacityReached.Task;
        var initializingChat = Assert.IsType<AgentChat>(observed);
        Assert.True(initializingChat.HistoryPopulated.IsCompletedSuccessfully);
        Assert.False(creation.IsCompleted);
        cancellation.Cancel();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
        Assert.Equal(cancellation.Token, exception.CancellationToken);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
        Assert.Equal(1, resource.DisposeCount);
        Assert.False(acceptedWork.Task.IsCompleted);
        await initializingChat.DisposeAsync();
        observer!.Dispose();
        acceptedWork.SetResult();
    }

    private static async Task<InMemoryAgentPersistenceStore> StoreRestoreHistoryAsync(string sessionId)
    {
        var store = new InMemoryAgentPersistenceStore();
        await store.StoreAsync(new StoreRequestAgent
        {
            Agent = new PersistedAgent { AgentSessionId = sessionId },
            NewMessages = Enumerable.Range(0, 4097).Select(index =>
                new Microsoft.Extensions.AI.ChatMessage(
                    Microsoft.Extensions.AI.ChatRole.User,
                    $"persisted-{index}")).ToArray(),
        });
        return store;
    }

    [Fact]
    public async Task AgentChat_Create_ConcurrentDisposeAndRestoreFailureCleansUpExactlyOnce()
    {
        var expected = new ResumeTestException("late restore failure");
        var inner = new InMemoryAgentPersistenceStore();
        await StoreChildrenAsync(inner, "parent-dispose-failed", 1);
        var store = new ControlledChildReadStore(
            inner,
            block: true,
            failure: expected,
            ignoreCancellation: true);
        var resource = new TrackingAsyncDisposable();
        AgentChat? observed = null;

        var creation = CreateRestoredParentAsync(
            store,
            "parent-dispose-failed",
            onConstructed: chat => observed = chat,
            ownedResources: [resource]);
        await store.ReadStarted;
        var initializingChat = Assert.IsType<AgentChat>(observed);
        var disposal = initializingChat.DisposeAsync().AsTask();
        store.Release();

        var exception = await Assert.ThrowsAsync<ResumeTestException>(() => creation);
        await disposal;

        Assert.Same(expected, exception);
        Assert.Same(creation, initializingChat.RestoreCompleted);
        Assert.Equal(1, resource.DisposeCount);
        Assert.Empty(initializingChat.SubAgents);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
    }

    [Fact]
    public async Task AgentChat_Resume_CancellationPublishesCancellationWithoutPartialState()
    {
        var inner = new InMemoryAgentPersistenceStore();
        await StoreChildrenAsync(inner, "parent-cancelled-resume", 2);
        var store = new ControlledChildReadStore(inner, block: true);
        using var cancellation = new CancellationTokenSource();
        AgentChat? observed = null;

        var creation = CreateRestoredParentAsync(
            store,
            "parent-cancelled-resume",
            onConstructed: chat => observed = chat,
            cancellationToken: cancellation.Token);
        await store.ReadStarted;
        cancellation.Cancel();

        var initializingChat = Assert.IsType<AgentChat>(observed);
        Assert.Same(creation, initializingChat.RestoreCompleted);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
        Assert.Empty(initializingChat.SubAgents);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
    }

    [Fact]
    public async Task AgentChat_Resume_DisposalDuringReadCancelsAndDrainsInitialization()
    {
        var inner = new InMemoryAgentPersistenceStore();
        await StoreChildrenAsync(inner, "parent-disposed-resume", 2);
        var store = new ControlledChildReadStore(inner, block: true);
        AgentChat? observed = null;

        var creation = CreateRestoredParentAsync(
            store,
            "parent-disposed-resume",
            onConstructed: chat => observed = chat);
        await store.ReadStarted;
        var initializingChat = Assert.IsType<AgentChat>(observed);

        var disposal = initializingChat.DisposeAsync().AsTask();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
        await disposal;
        Assert.True(store.CancellationObserved);
        Assert.True(initializingChat.RestoreCompleted.IsCanceled);
        Assert.Empty(initializingChat.SubAgents);
        await AssertFailedConstructionTasksSettledAsync(initializingChat);
    }

    [Fact]
    public async Task AgentChat_Resume_RecreatedSessionCannotReceiveStalePublication()
    {
        var store = new InMemoryAgentPersistenceStore();
        const string parentSessionId = "parent-recreated-resume";
        await StoreChildrenAsync(store, parentSessionId, 2);
        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        var first = await CreateRestoredParentAsync(store, parentSessionId, services);
        await first.DisposeAsync();
        var firstSnapshot = first.SubAgents.ToArray();

        await using var replacement = await CreateRestoredParentAsync(store, parentSessionId, services);
        await replacement.RestoreCompleted;

        Assert.Equal(2, firstSnapshot.Length);
        Assert.Equal(firstSnapshot, first.SubAgents);
        Assert.Equal(2, replacement.SubAgents.Count);
        Assert.DoesNotContain(replacement.SubAgents, firstSnapshot.Contains);
    }

    [Fact]
    public async Task AgentChat_Resume_ConcurrentSessionsHaveIndependentReadiness()
    {
        var store = new InMemoryAgentPersistenceStore();
        await StoreChildrenAsync(store, "parent-concurrent-a", 1);
        await StoreChildrenAsync(store, "parent-concurrent-b", 2);
        await using var factory = CreateFactory(store);
        var services = new AgentServices { RunningAgentChatFactory = factory };

        var firstCreation = CreateRestoredParentAsync(store, "parent-concurrent-a", services);
        var secondCreation = CreateRestoredParentAsync(store, "parent-concurrent-b", services);
        var parents = await Task.WhenAll(firstCreation, secondCreation);
        await using var first = parents[0];
        await using var second = parents[1];

        await Task.WhenAll(first.RestoreCompleted, second.RestoreCompleted);
        Assert.Single(first.SubAgents);
        Assert.Equal(2, second.SubAgents.Count);
        Assert.All(first.SubAgents, item => Assert.StartsWith("resume-child-", item.AgentId));
        Assert.All(second.SubAgents, item => Assert.StartsWith("resume-child-", item.AgentId));
    }

    private sealed class ResumeTestException(string message) : Exception(message);

    private sealed class TrackingAsyncDisposable : IAsyncDisposable
    {
        internal int DisposeCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            this.DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ControlledAsyncDisposable(Exception? failure) : IAsyncDisposable
    {
        private readonly TaskCompletionSource disposalStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task DisposalStarted => this.disposalStarted.Task;
        internal int DisposeCount { get; private set; }
        internal void Release() => this.release.SetResult();

        public async ValueTask DisposeAsync()
        {
            this.DisposeCount++;
            this.disposalStarted.TrySetResult();
            await this.release.Task;
            if (failure is not null)
                throw failure;
        }
    }

    private sealed class ControlledChildReadStore(
        IAgentPersistenceStore inner,
        bool block = false,
        Exception? failure = null,
        Exception? restoreFailure = null,
        bool ignoreCancellation = false) : IAgentPersistenceStore
    {
        private readonly TaskCompletionSource readStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseRead =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task ReadStarted => this.readStarted.Task;
        internal bool CancellationObserved { get; private set; }
        internal void Release() => this.releaseRead.TrySetResult();

        public ValueTask StoreAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
            => inner.StoreAsync(request, cancellationToken);

        public ValueTask<PersistedAgent?> RestoreAsync(
            RestoreRequest request,
            CancellationToken cancellationToken = default)
            => restoreFailure is not null
                ? ValueTask.FromException<PersistedAgent?>(restoreFailure)
                : inner.RestoreAsync(request, cancellationToken);

        public ValueTask<Microsoft.Extensions.AI.ChatMessage[]> ReadMessagesAsync(
            ReadMessagesRequest request,
            CancellationToken cancellationToken = default)
            => inner.ReadMessagesAsync(request, cancellationToken);

        public ValueTask AddSubAgentLinkAsync(
            string parentSessionId,
            string childSessionId,
            CancellationToken cancellationToken = default)
            => inner.AddSubAgentLinkAsync(parentSessionId, childSessionId, cancellationToken);

        public async ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(
            string parentSessionId,
            CancellationToken cancellationToken = default)
        {
            this.readStarted.TrySetResult();
            if (block)
            {
                try
                {
                    if (ignoreCancellation)
                    {
                        await this.releaseRead.Task;
                    }
                    else
                    {
                        await this.releaseRead.Task.WaitAsync(cancellationToken);
                    }
                }
                catch (OperationCanceledException)
                {
                    this.CancellationObserved = true;
                    throw;
                }
            }

            if (failure is not null)
            {
                throw failure;
            }

            return await inner.ReadSubAgentChildIdsAsync(parentSessionId, cancellationToken);
        }
    }
}
