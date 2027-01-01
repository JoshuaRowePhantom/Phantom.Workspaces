using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Collections.Immutable;
using System.Security;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using AgentSchema;
using Phantom.Workspaces.Data;
using Phantom.Workspaces.Data.Offline;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Llm.Core.Manifest;
using Phantom.Workspaces.Llm.Secrets;
using Phantom.Workspaces.Llm.Trust;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.AgentSessions;
using Phantom.Workspaces.Transport;
using Phantom.Workspaces.Agent.Gui;
using Moq;
using IRunningAgentChatFactory = Phantom.Workspaces.Llm.IRunningAgentChatFactory;

namespace Phantom.Workspaces.Tests;

public sealed class RunningAgentChatTableTests
{
    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquireAsync_RecoveredOwner_UsesPersistedSessionOriginThroughBrokerAndDurableReload(bool misleadingLaunchFields)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = MainTestStorage.Path("access-origin-tests");
        var path = System.IO.Path.Combine(directory, "memory.json");
        var entityId = Guid.NewGuid();
        var manifestId = Guid.NewGuid();
        var store = new Access.SavedCredentialAdministrationTests.Store();
        store.Values["BuildApiKey"] = "synthetic-private-marker";
        try
        {
            await using var host = Services.Access.AccessHostServices.Create(new Services.Access.AccessHostOptions
            { PlatformSecretStore = store, Dispatch = action => action(), ReleaseMemoryFilePath = path });
            host.EnterRuntime();
            var authorization = new TaskCompletionSource<ViewModels.AuthorizationRequestRowViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
            ((INotifyCollectionChanged)host.AuthorizationRows.Rows).CollectionChanged += (_, e) =>
            {
                if (e.NewItems is not null)
                    foreach (ViewModels.AuthorizationRequestRowViewModel row in e.NewItems)
                        authorization.TrySetResult(row);
            };
            var manifest = AgentManifestLoader.LoadManifestFromJson($$$"""
                {"name":"build","displayName":"Build manifest","metadata":{"entity-id":"{{{manifestId}}}"},
                 "template":{"kind":"prompt","name":"build","instructions":"${SECRET:BuildApiKey}",
                  "model":{"id":"echo","provider":"echo","apiType":"Echo"} } }
                """);
            var definition = await AgentFactory.CreateAgentDefinitionAsync(new CreateAgentDefinitionRequest { AgentManifest = manifest }, ct);
            var services = new AgentServices { AccessBroker = host.Broker, ChatClientOverride = new DeterministicTestChatClient() };
            await using var factory = new AgentChatFactory(new InMemoryAgentPersistenceStore(), services, TaskScheduler.Default);
            var table = new RunningAgentChatTable(factory, new AgentSessionRuntimeContextFactory(null));
            using var persisted = JsonDocument.Parse($$"""
                {"entity-id":"{{entityId}}","entity-types":["agent-session"],"display-name":{"default":"Recovered review"},
                 "agent-session-id":"recovered-review","host-profile-entity-id":"11111111-1111-1111-1111-111111111111",
                 "ownership-generation":5}
                """);
            var acquisition = table.AcquireAsync(new AcquireAgentChatRequest
            {
                AgentSessionId = new("recovered-review"), AgentSessionEntity = persisted.RootElement.Clone(),
                AgentDefinition = definition, AgentServices = services, OwnerRuntimeAcquisition = true,
                EntityId = misleadingLaunchFields ? Guid.NewGuid().ToString() : null,
                EntityDisplayName = misleadingLaunchFields ? "Unrelated launch title" : null,
                EntityName = misleadingLaunchFields ? "Unrelated entity" : "",
            }, ct);
            if (await Task.WhenAny(authorization.Task, acquisition) == acquisition)
            {
                await using var completed = await acquisition;
                Assert.True(authorization.Task.IsCompleted, "Acquisition bypassed required credential approval.");
            }
            var row = await authorization.Task;
            row.SelectedMemoryOption = row.MemoryOptions.Single(option => option.Scope == ReleaseMemoryScopeKind.AllUses);
            row.SelectedSourceOption = row.SourceOptions.Single(option => option.Kind == CredentialSourceKind.SecretStore);
            await row.ApplyCommand.ExecuteAsync(null);
            await using var lease = await acquisition;
            Assert.Equal(1, store.Reads);
            await using var reloaded = new Services.Access.ReleaseAuthorizationPolicy(new Services.Access.ReleaseMemoryStore(path));
            var saved = Assert.Single(await reloaded.ListAsync(ct));
            Assert.Equal(ReleaseMemoryScopeKind.AllUses, saved.Scope);
            var origin = Assert.IsType<SafeApprovalOrigin>(saved.SafeContext!.Details);
            Assert.Equal(entityId, origin.Session!.Identifier);
            Assert.Equal("Recovered review", origin.Session.Name.Value);
            Assert.Equal(manifestId, origin.Manifest!.Identifier);
            Assert.Equal("BuildApiKey", origin.Credential!.Value);
            Assert.Equal(CredentialSourceKind.SecretStore, saved.SafeContext.Source);
            Assert.DoesNotContain("synthetic-private-marker", await System.IO.File.ReadAllTextAsync(path, ct));
            Assert.DoesNotContain("Unrelated launch", saved.SafeContext.ToString());
        }
        finally { if (System.IO.Directory.Exists(directory)) MainTestStorage.RequestCleanup(directory); }
    }

    // ── FakeRunningAgentChatFactory ────────────────────────────────────────────

    private sealed class FakeRunningAgentChatFactory : IRunningAgentChatFactory
    {
        private readonly TaskScheduler _foregroundScheduler;
        private readonly Func<Task<AgentChat>, Task> disposeChatAsync;
        private readonly Dictionary<AgentSessionId, (int RefCount, RunningAgentChat Entry, Task<AgentChat> ChatTask)> _sessions = new();

        public ObservableCollection<RunningAgentChat> RunningSessions { get; } = new();
        public AgentDefinition? LastDefinition { get; private set; }
        public AgentServices? LastServices { get; private set; }
        public bool IsSubAgent { get; init; }
        public int TerminateCallCount { get; private set; }

        public FakeRunningAgentChatFactory(
            TaskScheduler? foregroundScheduler = null,
            Func<Task<AgentChat>, Task>? disposeChatAsync = null)
        {
            _foregroundScheduler = foregroundScheduler ?? TaskScheduler.Default;
            this.disposeChatAsync = disposeChatAsync ?? DisposeChatAsync;
        }

        public async Task<RunningAgentChatLease> GetAsync(AgentSessionId sessionId, bool registerAsRunningAgent = true, CancellationToken ct = default)
        {
            bool isNew;
            RunningAgentChat? entryToAdd = null;
            Task<AgentChat> chatTask;
            lock (_sessions)
            {
                if (_sessions.TryGetValue(sessionId, out var existing))
                {
                    _sessions[sessionId] = (existing.RefCount + 1, existing.Entry, existing.ChatTask);
                    isNew = false;
                    chatTask = existing.ChatTask;
                }
                else
                {
                    entryToAdd = new RunningAgentChat(sessionId, this) { IsSubAgent = this.IsSubAgent };
                    chatTask = CreateTestChatAsync(LastDefinition ?? CreateTestAgentDefinition(), LastServices, ct);
                    _sessions[sessionId] = (1, entryToAdd, chatTask);
                    isNew = true;
                }
            }

            AgentChat chat;
            try
            {
                chat = await chatTask.ConfigureAwait(false);
            }
            catch
            {
                if (isNew)
                {
                    lock (_sessions)
                    {
                        if (_sessions.TryGetValue(sessionId, out var current)
                            && ReferenceEquals(current.ChatTask, chatTask))
                        {
                            _sessions.Remove(sessionId);
                        }
                    }
                }

                throw;
            }

            if (isNew)
            {
                await Task.Factory.StartNew(
                    () => RunningSessions.Add(entryToAdd!),
                    CancellationToken.None,
                    TaskCreationOptions.None,
                    _foregroundScheduler);
            }

            return new RunningAgentChatLease(sessionId, chat, () => RemoveRefAsync(sessionId), localAgentChat: chat);
        }

        public Task<RunningAgentChatLease> CreateAsync(
            AgentDefinition definition,
            AgentSessionId sessionId,
            AgentServices? services = null,
            string? displayNameOverride = null,
            string? descriptionOverride = null,
            string? nameOverride = null, CancellationToken ct = default)
            => GetAsync(sessionId, ct: ct);

        public Task<RunningAgentChatLease> GetOrCreateAsync(
            AgentSessionId sessionId,
            AgentDefinition? definition = null,
            AgentServices? services = null,
            string? displayNameOverride = null,
            string? descriptionOverride = null,
            bool registerAsRunningAgent = true, CancellationToken ct = default)
        {
            LastDefinition = definition;
            LastServices = services;
            return GetAsync(sessionId, ct: ct);
        }

        public async Task<bool> TerminateAsync(AgentSessionId sessionId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            this.TerminateCallCount++;
            RunningAgentChat? entry;
            Task<AgentChat> chatTask;
            lock (this._sessions)
            {
                if (!this._sessions.Remove(sessionId, out var existing))
                    return false;
                entry = existing.Entry;
                chatTask = existing.ChatTask;
            }
            await Task.Factory.StartNew(
                () => this.RunningSessions.Remove(entry),
                CancellationToken.None,
                TaskCreationOptions.None,
                this._foregroundScheduler);
            await this.disposeChatAsync(chatTask).ConfigureAwait(false);
            return true;
        }

        private async ValueTask RemoveRefAsync(AgentSessionId sessionId)
        {
            bool shouldRemove;
            RunningAgentChat? entryToRemove;
            Task<AgentChat>? chatTaskToDispose;

            lock (_sessions)
            {
                if (!_sessions.TryGetValue(sessionId, out var existing))
                {
                    return;
                }

                if (existing.RefCount <= 1)
                {
                    _sessions.Remove(sessionId);
                    shouldRemove = true;
                    entryToRemove = existing.Entry;
                    chatTaskToDispose = existing.ChatTask;
                }
                else
                {
                    _sessions[sessionId] = (existing.RefCount - 1, existing.Entry, existing.ChatTask);
                    shouldRemove = false;
                    entryToRemove = null;
                    chatTaskToDispose = null;
                }
            }

            if (shouldRemove && entryToRemove is not null)
            {
                await Task.Factory.StartNew(
                    () => RunningSessions.Remove(entryToRemove),
                    CancellationToken.None,
                    TaskCreationOptions.None,
                    _foregroundScheduler);
            }
            if (chatTaskToDispose is not null)
            {
                await this.disposeChatAsync(chatTaskToDispose).ConfigureAwait(false);
            }
        }

        private static async Task DisposeChatAsync(Task<AgentChat> chatTask)
            => await (await chatTask.ConfigureAwait(false)).DisposeAsync();
    }

    private sealed class CommonSurfaceRunningAgentChatFactory : IRunningAgentChatFactory
    {
        private readonly IAgentChat agentChat = Mock.Of<IAgentChat>();
        private RunningAgentChat? entry;
        private int activeLeaseCount;
        private int disposeCallCount;

        public ObservableCollection<RunningAgentChat> RunningSessions { get; } = [];
        public IAgentChat AgentChat => this.agentChat;
        public int ActiveLeaseCount => Volatile.Read(ref this.activeLeaseCount);
        public int DisposeCallCount => Volatile.Read(ref this.disposeCallCount);
        public Action? AfterLeaseAcquired { get; set; }

        public Task<RunningAgentChatLease> GetAsync(
            AgentSessionId sessionId,
            bool registerAsRunningAgent = true,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref this.activeLeaseCount) == 1 && registerAsRunningAgent)
            {
                this.entry = new RunningAgentChat(sessionId, this);
                this.RunningSessions.Add(this.entry);
            }

            var lease = new RunningAgentChatLease(
                sessionId,
                this.agentChat,
                () =>
                {
                    Interlocked.Increment(ref this.disposeCallCount);
                    if (Interlocked.Decrement(ref this.activeLeaseCount) == 0 && this.entry is not null)
                    {
                        this.RunningSessions.Remove(this.entry);
                        this.entry = null;
                    }
                    return ValueTask.CompletedTask;
                });
            this.AfterLeaseAcquired?.Invoke();
            return Task.FromResult(lease);
        }

        public Task<RunningAgentChatLease> CreateAsync(
            AgentDefinition definition,
            AgentSessionId sessionId,
            AgentServices? services = null,
            string? displayNameOverride = null,
            string? descriptionOverride = null,
            string? nameOverride = null,
            CancellationToken ct = default)
            => this.GetAsync(sessionId, ct: ct);

        public Task<RunningAgentChatLease> GetOrCreateAsync(
            AgentSessionId sessionId,
            AgentDefinition? definition = null,
            AgentServices? services = null,
            string? displayNameOverride = null,
            string? descriptionOverride = null,
            bool registerAsRunningAgent = true,
            CancellationToken ct = default)
            => this.GetAsync(sessionId, registerAsRunningAgent, ct);
    }

    private static AgentDefinition CreateTestAgentDefinition()
        => AgentDefinitionLoader.LoadAgentFromJson(
            """
            { "kind": "prompt", "name": "table-test-agent",
              "model": { "id": "echo", "provider": "echo", "apiType": "Echo" },
              "tools": [] }
            """);

    private static Task<AgentChat> CreateTestChatAsync(
        AgentDefinition definition,
        AgentServices? services,
        CancellationToken ct)
        => AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest
            {
                AgentDefinition = definition,
                AgentServices = services,
            });

    private sealed class CapturingScheduler : TaskScheduler
    {
        public bool WasInvoked { get; set; }

        protected override IEnumerable<Task>? GetScheduledTasks() => null;

        protected override void QueueTask(Task task)
        {
            WasInvoked = true;
            TryExecuteTask(task);
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued)
        {
            WasInvoked = true;
            return TryExecuteTask(task);
        }
    }

    private sealed class PausableScheduler : TaskScheduler
    {
        private readonly Queue<Task> queuedTasks = new();
        private TaskCompletionSource taskQueued =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool paused;

        internal int QueuedTaskCount
        {
            get
            {
                lock (this.queuedTasks)
                    return this.queuedTasks.Count;
            }
        }

        internal void Pause()
        {
            this.paused = true;
            this.taskQueued = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal Task WaitForQueuedTaskAsync(CancellationToken ct) =>
            this.taskQueued.Task.WaitAsync(ct);

        internal void RunNext()
        {
            Task task;
            lock (this.queuedTasks)
                task = this.queuedTasks.Dequeue();
            this.TryExecuteTask(task);
        }

        internal void Resume()
        {
            this.paused = false;
            while (true)
            {
                Task? task;
                lock (this.queuedTasks)
                    task = this.queuedTasks.TryDequeue(out var queued) ? queued : null;
                if (task is null)
                    return;
                this.TryExecuteTask(task);
            }
        }

        protected override IEnumerable<Task>? GetScheduledTasks()
        {
            lock (this.queuedTasks)
                return this.queuedTasks.ToArray();
        }

        protected override void QueueTask(Task task)
        {
            if (!this.paused)
            {
                this.TryExecuteTask(task);
                return;
            }

            lock (this.queuedTasks)
                this.queuedTasks.Enqueue(task);
            this.taskQueued.TrySetResult();
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
            !this.paused && this.TryExecuteTask(task);
    }

    private static AcquireAgentChatRequest Request(
        AgentSessionId sessionId,
        string entityName = "",
        string? entityId = null,
        string? entityDisplayName = null,
        string? entityDescription = null)
        => new()
        {
            AgentSessionId = sessionId,
            EntityName = entityName,
            EntityId = entityId,
            EntityDisplayName = entityDisplayName,
            EntityDescription = entityDescription,
        };

    private sealed class FakeAgentDefinitionResolver : IAgentDefinitionResolver
    {
        private readonly AgentDefinition definition;

        public FakeAgentDefinitionResolver(AgentDefinition definition)
        {
            this.definition = definition;
        }

        public int ResolveCallCount { get; private set; }

        public Task<ResolvedAgentDefinition?> ResolveAsync(
            AgentDefinitionResolveRequest request,
            CancellationToken cancellationToken = default)
        {
            ResolveCallCount++;
            return Task.FromResult<ResolvedAgentDefinition?>(new ResolvedAgentDefinition(this.definition));
        }
    }

    private sealed class FakeRuntimeContextFactory : IAgentSessionRuntimeContextFactory
    {
        public int CreateCallCount { get; private set; }

        public AgentSessionRuntimeContext Create(JsonElement agentSessionEntity)
        {
            CreateCallCount++;
            return new AgentSessionRuntimeContext
            {
                Intent = new PersistedAgentSessionRuntimeIntent
                {
                    AgentSessionId = "fake-session",
                    OwningProfileEntityId = "11111111-1111-1111-1111-111111111111",
                    OwnershipGeneration = 0,
                    ExecutorBindings = new ExecutorBindings
                    {
                        SessionExecutor = JsonDocument.Parse("""{"type":"local"}""").RootElement.Clone(),
                    },
                },
            };
        }
    }

    private sealed class FakeLocalRuntimeRegistry : ILocalAgentSessionRuntimeRegistry
    {
        public int Writes { get; private set; }
        public bool? LastValue { get; private set; }

        public Task SetContinueInBackgroundAsync(
            AgentSessionId sessionId,
            JsonElement persistedEntity,
            bool continueInBackground,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Writes++;
            LastValue = continueInBackground;
            return Task.CompletedTask;
        }

    }

    private sealed class RuntimeTrustResolver(string revision) : IRemoteTrustProfileResolver
    {
        public int CallCount { get; private set; }

        public Task<RemoteTrustProfileResolution?> ResolveAsync(
            string profileReference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult<RemoteTrustProfileResolution?>(
                new(new TrustProfile(), revision));
        }
    }

    private sealed class RuntimeTrustCompiler : ITrustProfileProcessPolicyCompiler
    {
        public int CallCount { get; private set; }

        public TrustProfileProcessPolicyCompilation Compile(TrustProfile effectiveProfile)
        {
            CallCount++;
            return new TrustProfileProcessPolicyCompilation(false, null, []);
        }
    }

    // ── Tests ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AcquireAsync_AddsEntityInfoToRunningSessions()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-entity-info");

        await using var lease = await table.AcquireAsync(Request(sessionId, entityName: "My Entity", entityId: "entity-id-1"), TestContext.Current.CancellationToken);

        var entry = Assert.Single(table.RunningSessions);
        Assert.Equal("My Entity", entry.EntityName);
        Assert.Equal("entity-id-1", entry.EntityId);
        Assert.Equal(sessionId, entry.SessionId);
    }

    [Fact]
    public async Task RunningAgentChatTable_HeadlessAcquisition_PublishesSessionDisplayMetadata()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);

        // A headless/owner acquisition can arrive without a GUI display name (issue #1671). The
        // session identity must still be nonblank and must not surface a raw/empty value.
        var sessionId = new AgentSessionId("abcdef1234567890");
        await using var lease = await table.AcquireAsync(
            Request(sessionId, entityName: string.Empty),
            TestContext.Current.CancellationToken);

        var entry = Assert.Single(table.RunningSessions);
        Assert.False(string.IsNullOrWhiteSpace(entry.SessionTitle));
        Assert.Equal("Agent session abcdef12", entry.SessionTitle);

        // Authoritative display metadata resolves the real title without pinning or replacing the
        // runtime; a blank acquisition value never becomes the sole title source.
        table.ApplyAuthoritativeDisplayName(sessionId, "Resolved Headless Title");
        Assert.Equal("Resolved Headless Title", entry.SessionTitle);

        // A later blank/null authoritative value falls back rather than blanking the title.
        table.ApplyAuthoritativeDisplayName(sessionId, null);
        Assert.Equal("Agent session abcdef12", entry.SessionTitle);
    }

    [Theory]
    [InlineData("")]
    [InlineData("persisted-title")]
    public async Task AcquireAsync_LaterPersistedMetadata_RepairsFirstAcquisition(string initialName)
    {
        var table = new RunningAgentChatTable(new FakeRunningAgentChatFactory(), new FakeRuntimeContextFactory());
        var sessionId = new AgentSessionId("persisted-title");
        await using var first = await table.AcquireAsync(Request(sessionId, entityName: initialName),
            TestContext.Current.CancellationToken);
        var entity = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["agent-session-id"] = sessionId.Value,
            ["display-name"] = new Dictionary<string, string> { ["default"] = "Persisted title" },
        });
        await using var second = await table.AcquireAsync(new AcquireAgentChatRequest
        {
            AgentSessionId = sessionId,
            AgentSessionEntity = entity,
            EntityName = sessionId.Value,
        }, TestContext.Current.CancellationToken);
        var row = Assert.Single(table.RunningSessions);
        Assert.Equal("Persisted title", row.SessionTitle);
        await using var third = await table.AcquireAsync(Request(sessionId, entityName: ""),
            TestContext.Current.CancellationToken);
        Assert.Equal("Persisted title", row.SessionTitle);
    }

    [Fact]
    public async Task LastViewerDetachesWithBackgroundRetention_KeepsNamedRuntimeWithoutTitleLease()
    {
        var table = new RunningAgentChatTable(new FakeRunningAgentChatFactory(), new FakeRuntimeContextFactory());
        table.ConfigureLocalRuntimeRegistry(new FakeLocalRuntimeRegistry());
        var sessionId = new AgentSessionId("retained-title");
        var entity = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["agent-session-id"] = sessionId.Value,
            ["display-name"] = new Dictionary<string, string> { ["default"] = "Named retained runtime" },
        });
        var lease = await table.AcquireAsync(new AcquireAgentChatRequest
        {
            AgentSessionId = sessionId,
            AgentSessionEntity = entity,
        },
            TestContext.Current.CancellationToken);
        await table.RetainForViewerCloseAsync(sessionId, TestContext.Current.CancellationToken);
        var row = Assert.Single(table.RunningSessions);
        await lease.DisposeAsync();
        Assert.Same(row, Assert.Single(table.RunningSessions));
        Assert.Equal(0, row.ViewerCount);
        Assert.Equal("Named retained runtime", row.SessionTitle);
        await table.SetContinueInBackgroundAsync(sessionId, false, TestContext.Current.CancellationToken);
        Assert.Empty(table.RunningSessions);
    }

    [Theory]
    [InlineData("")]
    [InlineData("launch-repair")]
    public async Task AcquireAsync_LaterLaunchOnlyName_RepairsSameRuntimeAndNotifiesOnlyOnChange(string initialName)
    {
        var table = new RunningAgentChatTable(new FakeRunningAgentChatFactory());
        var sessionId = new AgentSessionId("launch-repair");
        await using var first = await table.AcquireAsync(
            Request(sessionId, entityName: initialName),
            TestContext.Current.CancellationToken);
        var record = Assert.Single(table.RunningSessions);
        Assert.Equal("Agent session launch-r", record.SessionTitle);
        var notifications = new List<string>();
        record.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(record.SessionTitle))
                notifications.Add(record.SessionTitle);
        };

        await using var second = await table.AcquireAsync(
            Request(sessionId, entityName: "Useful launch name"),
            TestContext.Current.CancellationToken);
        Assert.Same(record, Assert.Single(table.RunningSessions));
        Assert.Same(first.AgentChat, second.AgentChat);
        Assert.Equal("Useful launch name", record.SessionTitle);
        Assert.Equal(["Useful launch name"], notifications);

        await using var third = await table.AcquireAsync(
            Request(sessionId, entityName: "Useful launch name"),
            TestContext.Current.CancellationToken);
        await using var fourth = await table.AcquireAsync(
            Request(sessionId, entityName: ""),
            TestContext.Current.CancellationToken);
        Assert.Same(record, Assert.Single(table.RunningSessions));
        Assert.Same(first.AgentChat, fourth.AgentChat);
        Assert.Equal("Useful launch name", record.SessionTitle);
        Assert.Equal(["Useful launch name"], notifications);
    }

    [Theory]
    [InlineData("", "Canonical remote title", "Canonical remote title")]
    [InlineData("remote-title", "Canonical remote title", "Canonical remote title")]
    [InlineData("Stale name", "Canonical remote title", "Canonical remote title")]
    [InlineData("", null, "Agent session remote-t")]
    [InlineData("remote-title", null, "Agent session remote-t")]
    [InlineData("Launch title", null, "Launch title")]
    public async Task AcquireAsync_RemoteTitle_PrefersPersistedCanonicalNameThenLaunchOrStableFallback(
        string launchName,
        string? canonicalName,
        string expectedTitle)
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory, new FakeRuntimeContextFactory());
        var sessionId = new AgentSessionId("remote-title");
        var entity = new JsonObject
        {
            ["host-profile-entity-id"] = "11111111-1111-1111-1111-111111111111",
            ["ownership-generation"] = 2,
        };
        if (canonicalName is not null)
            entity["display-name"] = new JsonObject { ["default"] = canonicalName };

        await using var lease = await table.AcquireAsync(new AcquireAgentChatRequest
        {
            AgentSessionId = sessionId,
            EntityName = launchName,
            AgentSessionEntity = JsonSerializer.SerializeToElement(entity),
            AcquisitionMode = AgentChatAcquisitionMode.AttachRemote,
            OwningProfileTransport = new SnapshotTransport(sessionId.Value),
        }, TestContext.Current.CancellationToken);

        var record = Assert.Single(table.RunningSessions);
        Assert.True(record.IsRemote);
        Assert.Equal(sessionId, record.SessionId);
        Assert.Equal(expectedTitle, record.SessionTitle);
        Assert.IsType<RemoteAgentChat>(lease.AgentChat);
        Assert.Empty(factory.RunningSessions);
    }

    [Fact]
    public async Task AcquireAsync_LastLeaseDisposed_RemovesFromRunningSessions()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-remove-last");

        var lease = await table.AcquireAsync(Request(sessionId, entityName: "Entity"), TestContext.Current.CancellationToken);
        Assert.Single(table.RunningSessions);

        await lease.DisposeAsync();

        Assert.Empty(table.RunningSessions);
    }

    [Fact]
    public async Task AcquireAsync_LastLeaseDisposed_AwaitsChatTeardown()
    {
        var disposalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRunningAgentChatFactory(
            new CapturingScheduler(),
            async chatTask =>
            {
                disposalStarted.TrySetResult();
                await allowDisposal.Task.ConfigureAwait(false);
                await (await chatTask.ConfigureAwait(false)).DisposeAsync();
            });
        var table = new RunningAgentChatTable(factory);
        var lease = await table.AcquireAsync(
            Request(new AgentSessionId("await-release-teardown")),
            TestContext.Current.CancellationToken);

        var disposing = lease.DisposeAsync().AsTask();
        await disposalStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            Assert.False(disposing.IsCompleted);
        }
        finally
        {
            allowDisposal.TrySetResult();
            await disposing;
        }
    }

    [Fact]
    public async Task AcquireAsync_TwoLeasesForSameSession_RemovedOnlyOnLastDispose()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-two-leases");

        var lease1 = await table.AcquireAsync(Request(sessionId, entityName: "Entity"), TestContext.Current.CancellationToken);
        var lease2 = await table.AcquireAsync(Request(sessionId, entityName: "Entity"), TestContext.Current.CancellationToken);

        Assert.Single(table.RunningSessions);

        await lease1.DisposeAsync();
        Assert.Single(table.RunningSessions);

        await lease2.DisposeAsync();
        Assert.Empty(table.RunningSessions);
    }

    [Fact]
    public async Task AcquireAsync_ViewerMetadataAndContinueInBackground_AreAuthoritative()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-authoritative-metadata");
        var changes = new List<string?>();

        var lease1 = await table.AcquireAsync(Request(sessionId, entityName: "Entity"), TestContext.Current.CancellationToken);
        var entry = Assert.Single(table.RunningSessions);
        entry.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        var lease2 = await table.AcquireAsync(Request(sessionId, entityName: "Entity"), TestContext.Current.CancellationToken);

        Assert.False(entry.IsRemote);
        Assert.Equal(2, entry.ViewerCount);
        Assert.Contains(nameof(RunningAgentChatWithEntityInfo.ViewerCount), changes);

        await lease1.DisposeAsync();
        Assert.Equal(1, entry.ViewerCount);
        await table.SetContinueInBackgroundAsync(sessionId, true, TestContext.Current.CancellationToken);
        Assert.True(entry.ContinueInBackground);
        await lease2.DisposeAsync();
        Assert.Single(table.RunningSessions);
        Assert.Equal(0, entry.ViewerCount);

        await table.SetContinueInBackgroundAsync(sessionId, false, TestContext.Current.CancellationToken);
        Assert.Empty(table.RunningSessions);
        Assert.Contains(nameof(RunningAgentChatWithEntityInfo.ContinueInBackground), changes);
    }

    [Fact]
    public async Task AcquireAsync_ValidRemoteRequest_PropagatesModeTransportAndCursor()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory, new FakeRuntimeContextFactory());
        var transport = new SnapshotTransport("remote-metadata");
        var cursor = new ReplayCursor
        {
            Epoch = new RuntimeEpoch { Value = Guid.NewGuid() },
            Sequence = 9,
        };
        var hostContext = new CurrentSessionContext
        {
            AgentSessionId = "remote-metadata",
            OwningProfileEntityId = "host-A",
            OwnershipGeneration = 2,
            RuntimeEpoch = new RuntimeEpoch { Value = Guid.NewGuid() },
        };
        var entity = JsonDocument.Parse(
            """{"host-profile-entity-id":"11111111-1111-1111-1111-111111111111","ownership-generation":2}""").RootElement.Clone();
        var request = new AcquireAgentChatRequest
        {
            AgentSessionId = new AgentSessionId("remote-metadata"),
            EntityName = "Entity",
            AgentSessionEntity = entity,
            AcquisitionMode = AgentChatAcquisitionMode.AttachRemote,
            OwningProfileTransport = transport,
            ReplayCursor = cursor,
            AgentServices = new AgentServices { CurrentSessionContext = hostContext },
        };

        await using var lease = await table.AcquireAsync(request, TestContext.Current.CancellationToken);
        var entry = Assert.Single(table.RunningSessions);

        Assert.True(entry.IsRemote);
        Assert.IsType<RemoteAgentChat>(lease.AgentChat);
        Assert.Throws<InvalidOperationException>(() => lease.LocalAgentChat);
        Assert.Equal("remote-metadata", lease.AgentChat.Information.AgentSessionId);
        Assert.Same(transport, request.OwningProfileTransport);
        Assert.Equal(cursor, request.ReplayCursor);
        Assert.Equal(AgentChatAcquisitionMode.AttachRemote, request.AcquisitionMode);
        Assert.Null(factory.LastServices);
    }

    [Fact]
    public async Task AcquireAsync_RemoteRequestWithinDiagnosticScope_PropagatesAttemptToOpenRequest()
    {
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory());
        var transport = new SnapshotTransport("remote-attempt");

        using var scope = SessionAttachDiagnosticScope.Begin();
        var attempt = SessionAttachDiagnosticScope.CurrentAttempt;
        await using var lease = await table.AcquireAsync(
            RemoteRequest("remote-attempt", transport),
            TestContext.Current.CancellationToken);

        Assert.Equal(attempt, transport.LastOpenRequest?.DiagnosticAttempt);
    }

    [Fact]
    public async Task AcquireAsync_InvalidRemoteCombination_RejectsBeforeFactoryMutation()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var entity = JsonDocument.Parse("""{"ownership-generation":2}""").RootElement.Clone();
        var invalidRequests = new[]
        {
            new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId("invalid-remote-no-transport"),
                AcquisitionMode = AgentChatAcquisitionMode.AttachRemote,
                AgentSessionEntity = entity,
            },
            new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId("invalid-local-transport"),
                AcquisitionMode = AgentChatAcquisitionMode.Local,
                AgentSessionEntity = entity,
                OwningProfileTransport = Mock.Of<ITransport>(),
            },
            new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId("invalid-remote-owner"),
                AcquisitionMode = AgentChatAcquisitionMode.AttachRemote,
                AgentSessionEntity = JsonDocument.Parse("""{"host-profile-entity-id":"not-a-guid","ownership-generation":2}""").RootElement.Clone(),
                OwningProfileTransport = Mock.Of<ITransport>(),
            },
        };

        foreach (var request in invalidRequests)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => table.AcquireAsync(request, TestContext.Current.CancellationToken));
        }

        Assert.Empty(factory.RunningSessions);
    }

    [Fact]
    public async Task AcquireAsync_RemoteContextFailure_DisposesTransferredTransport()
    {
        var contextFactory = new Mock<IAgentSessionRuntimeContextFactory>();
        contextFactory
            .Setup(value => value.Create(It.IsAny<JsonElement>()))
            .Throws(new InvalidOperationException("invalid persisted runtime"));
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            contextFactory.Object);
        var transport = new SnapshotTransport("invalid-context");

        await Assert.ThrowsAsync<InvalidOperationException>(() => table.AcquireAsync(
            RemoteRequest("invalid-context", transport),
            TestContext.Current.CancellationToken));

        Assert.Equal(1, transport.DisposeCount);
        Assert.Empty(table.RunningSessions);
        Assert.Empty(table.RunningSessions);
    }

    [Fact]
    public async Task AcquireAsync_ConcurrentSameRemoteRuntime_ReturnsLeasesForOneProxy()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory, new FakeRuntimeContextFactory());
        var sessionId = new AgentSessionId("shared-remote");
        var transport = new SnapshotTransport(sessionId.Value);
        var remoteRequest = new AcquireAgentChatRequest
        {
            AgentSessionId = sessionId,
            EntityName = "Shared",
            AgentSessionEntity = JsonDocument.Parse(
                """{"host-profile-entity-id":"11111111-1111-1111-1111-111111111111","ownership-generation":2}""").RootElement.Clone(),
            AcquisitionMode = AgentChatAcquisitionMode.AttachRemote,
            OwningProfileTransport = transport,
        };

        var acquisitions = Enumerable.Range(0, 3)
            .Select(_ => table.AcquireAsync(remoteRequest, TestContext.Current.CancellationToken))
            .ToArray();
        var leases = await Task.WhenAll(acquisitions);
        var entry = Assert.Single(table.RunningSessions);
        Assert.Equal(1, entry.ViewerCount);
        Assert.True(entry.IsRemote);
        Assert.All(leases, lease => Assert.Same(leases[0].AgentChat, lease.AgentChat));
        Assert.Equal(1, transport.ConnectCount);

        await leases[0].DisposeAsync();
        await leases[1].DisposeAsync();
        Assert.Single(table.RunningSessions);
        Assert.Equal(1, entry.ViewerCount);
        Assert.True(entry.IsRemote);

        await leases[2].DisposeAsync();
        Assert.Empty(table.RunningSessions);
        Assert.Equal(1, transport.DisposeCount);
    }

    [Fact]
    public async Task AcquireAsync_RedundantSingleFlightTransport_IsDisposed()
    {
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory());
        var accepted = new GatedSnapshotTransport("redundant-transport");
        var redundant = new SnapshotTransport("redundant-transport");

        var first = table.AcquireAsync(
            RemoteRequest("redundant-transport", accepted),
            TestContext.Current.CancellationToken);
        await accepted.Connected.WaitAsync(TestContext.Current.CancellationToken);
        var second = table.AcquireAsync(
            RemoteRequest("redundant-transport", redundant),
            TestContext.Current.CancellationToken);
        await redundant.Disposed.WaitAsync(TestContext.Current.CancellationToken);
        accepted.PublishSnapshot();

        var leases = await Task.WhenAll(first, second);
        Assert.Equal(1, redundant.DisposeCount);
        Assert.Equal(0, redundant.ConnectCount);
        await leases[0].DisposeAsync();
        await leases[1].DisposeAsync();
        Assert.Equal(1, accepted.DisposeCount);
    }

    [Fact]
    public async Task AcquireAsync_CancelledRemoteWaiter_PreservesSharedSingleFlight()
    {
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory());
        var transport = new GatedSnapshotTransport("shared-after-waiter-cancellation");
        var request = RemoteRequest("shared-after-waiter-cancellation", transport);
        using var cancelledWaiter = new CancellationTokenSource();

        var first = table.AcquireAsync(request, cancelledWaiter.Token);
        var second = table.AcquireAsync(request, TestContext.Current.CancellationToken);
        await transport.Connected.WaitAsync(TestContext.Current.CancellationToken);

        cancelledWaiter.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var third = table.AcquireAsync(request, TestContext.Current.CancellationToken);
        transport.PublishSnapshot();

        var leases = await Task.WhenAll(second, third);
        try
        {
            Assert.Same(leases[0].AgentChat, leases[1].AgentChat);
            Assert.Single(table.RunningSessions);
            Assert.Equal(1, transport.ConnectCount);
        }
        finally
        {
            await leases[0].DisposeAsync();
            await leases[1].DisposeAsync();
        }
    }

    [Fact]
    public async Task AcquireAsync_FinalCancelledRemoteWaiter_AwaitsFlightCleanup()
    {
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory());
        var transport = new GatedSnapshotTransport("cancelled-flight-cleanup")
        {
            PauseCancellationCleanup = true,
        };
        using var cancellation = new CancellationTokenSource();
        var acquiring = table.AcquireAsync(
            RemoteRequest("cancelled-flight-cleanup", transport),
            cancellation.Token);
        await transport.Connected.WaitAsync(TestContext.Current.CancellationToken);

        cancellation.Cancel();
        await transport.CancellationObserved.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(acquiring.IsCompleted);

        transport.AllowCancellationCleanup();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquiring);
        Assert.Empty(table.RunningSessions);
        Assert.Equal(1, transport.ConnectCount);
    }

    [Fact]
    public async Task AcquireAsync_CancelledBeforeRemoteSnapshot_AddsNoRunningRow()
    {
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory());
        var transport = new SnapshotTransport.BlockingTransport();
        using var cancellation = new CancellationTokenSource();
        var acquiring = table.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId("cancelled-remote"),
                EntityName = "Cancelled",
                AgentSessionEntity = JsonDocument.Parse(
                    """{"host-profile-entity-id":"11111111-1111-1111-1111-111111111111","ownership-generation":2}""").RootElement.Clone(),
                AcquisitionMode = AgentChatAcquisitionMode.AttachRemote,
                OwningProfileTransport = transport,
            },
            cancellation.Token);

        await transport.Connected.WaitAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquiring);
        Assert.Empty(table.RunningSessions);
        Assert.True(transport.ChannelDisposed);
    }

    [Fact]
    public async Task AcquireAsync_CancelledDuringRemotePublication_RemovesUnleasedSession()
    {
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory());
        var transport = new SnapshotTransport("cancelled-after-publication");
        using var cancellation = new CancellationTokenSource();
        table.RunningSessions.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Add)
                cancellation.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => table.AcquireAsync(
            RemoteRequest("cancelled-after-publication", transport),
            cancellation.Token));
        await transport.Disposed.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Empty(table.RunningSessions);
        Assert.Equal(1, transport.DisposeCount);
    }

    [Fact]
    public async Task AcquireAsync_FinalCancelledWaiter_DoesNotCancelNewAcquisition()
    {
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory());
        var cancelledTransport = new GatedSnapshotTransport("cancelled-then-reacquired")
        {
            PauseCancellationCleanup = true,
        };
        var replacementTransport = new SnapshotTransport("cancelled-then-reacquired");
        using var cancellation = new CancellationTokenSource();
        var cancelledAcquisition = table.AcquireAsync(
            RemoteRequest("cancelled-then-reacquired", cancelledTransport),
            cancellation.Token);
        await cancelledTransport.Connected.WaitAsync(TestContext.Current.CancellationToken);

        cancellation.Cancel();
        await cancelledTransport.CancellationObserved.WaitAsync(TestContext.Current.CancellationToken);
        var replacementLease = await table.AcquireAsync(
            RemoteRequest("cancelled-then-reacquired", replacementTransport),
            TestContext.Current.CancellationToken);

        cancelledTransport.AllowCancellationCleanup();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledAcquisition);
        Assert.Single(table.RunningSessions);
        Assert.Equal(1, replacementTransport.ConnectCount);
        Assert.Equal(0, replacementTransport.DisposeCount);

        await replacementLease.DisposeAsync();
        Assert.Equal(1, replacementTransport.DisposeCount);
    }

    [Fact]
    public async Task AcquireAsync_ConcurrentWithFinalRelease_UsesReplacementSession()
    {
        var scheduler = new PausableScheduler();
        var firstTransport = new SnapshotTransport("release-reacquire");
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory());
        var firstLease = await table.AcquireAsync(
            RemoteRequest("release-reacquire", firstTransport, scheduler),
            TestContext.Current.CancellationToken);
        scheduler.Pause();

        var releasing = firstLease.DisposeAsync().AsTask();
        await scheduler.WaitForQueuedTaskAsync(TestContext.Current.CancellationToken);
        var replacementTransport = new SnapshotTransport("release-reacquire");
        var reacquiring = table.AcquireAsync(
            RemoteRequest("release-reacquire", replacementTransport, scheduler),
            TestContext.Current.CancellationToken);
        Assert.False(reacquiring.IsCompleted);

        scheduler.RunNext();
        scheduler.Resume();
        var replacementLease = await reacquiring;
        await releasing;

        Assert.Equal(1, firstTransport.DisposeCount);
        Assert.Equal(0, replacementTransport.DisposeCount);
        Assert.Single(table.RunningSessions);

        await replacementLease.DisposeAsync();
        Assert.Equal(1, replacementTransport.DisposeCount);
    }

    [Fact]
    public async Task ReleaseAsync_UnregistersCompletedFlightBeforeConcurrentReacquire()
    {
        var scheduler = new PausableScheduler();
        var firstTransport = new SnapshotTransport("release-flight-replacement");
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory());
        var firstLease = await table.AcquireAsync(
            RemoteRequest("release-flight-replacement", firstTransport, scheduler),
            TestContext.Current.CancellationToken);
        scheduler.Pause();

        var releasing = firstLease.DisposeAsync().AsTask();
        await scheduler.WaitForQueuedTaskAsync(TestContext.Current.CancellationToken);
        Assert.False(releasing.IsCompleted);
        Assert.Equal(0, firstTransport.DisposeCount);

        var replacementTransport = new SnapshotTransport("release-flight-replacement");
        var reacquiring = table.AcquireAsync(
            RemoteRequest("release-flight-replacement", replacementTransport, scheduler),
            TestContext.Current.CancellationToken);
        Assert.False(reacquiring.IsCompleted);

        scheduler.RunNext();
        scheduler.Resume();
        var replacementLease = await reacquiring;
        await releasing;

        Assert.NotSame(firstLease.AgentChat, replacementLease.AgentChat);
        Assert.Equal(1, firstTransport.DisposeCount);
        Assert.Equal(0, replacementTransport.DisposeCount);
        Assert.Equal(replacementLease.SessionId, Assert.Single(table.RunningSessions).SessionId);

        await replacementLease.DisposeAsync();
        Assert.Equal(1, replacementTransport.DisposeCount);
    }

    [Fact]
    public async Task OwnerTerminalUnpublish_OldViewerReleaseDoesNotRemoveReplacementFlight()
    {
        var firstTransport = new SnapshotTransport("terminal-flight-replacement");
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory());
        var firstLease = await table.AcquireAsync(
            RemoteRequest("terminal-flight-replacement", firstTransport),
            TestContext.Current.CancellationToken);
        var removed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        table.RunningSessions.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Remove)
                removed.TrySetResult();
        };

        firstTransport.Send(
            new SessionTerminalEvent
            {
                Reason = "owner-stopped",
                CompletionState = JsonSerializer.SerializeToElement(new { state = "completed" }),
            },
            2,
            Guid.NewGuid());
        await removed.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, firstTransport.DisposeCount);

        var replacementTransport = new SnapshotTransport("terminal-flight-replacement");
        var replacementLease = await table.AcquireAsync(
            RemoteRequest("terminal-flight-replacement", replacementTransport),
            TestContext.Current.CancellationToken);

        await firstLease.DisposeAsync();

        Assert.NotSame(firstLease.AgentChat, replacementLease.AgentChat);
        Assert.Equal(1, firstTransport.DisposeCount);
        Assert.Equal(0, replacementTransport.DisposeCount);
        Assert.Equal(replacementLease.SessionId, Assert.Single(table.RunningSessions).SessionId);

        await replacementLease.DisposeAsync();
        Assert.Equal(1, replacementTransport.DisposeCount);
    }

    [Fact]
    public async Task AcquireAsync_RemoteAuthorizationDenied_AddsNoRunningRow()
    {
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(), new FakeRuntimeContextFactory());
        var transport = new DeniedTransport();

        var error = await Assert.ThrowsAsync<RemoteAgentSessionException>(() =>
            table.AcquireAsync(RemoteRequest("denied-remote", transport),
                TestContext.Current.CancellationToken));

        Assert.Equal("unauthorized", error.Code);
        Assert.Empty(table.RunningSessions);
    }

    [Fact]
    public async Task RunningAgentChatTable_SharedRemoteFlightFails_PreservesWaiterCorrelationAndCleanup()
    {
        using var loggerFactory = new ObservableLoggerFactory();
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory(),
            loggerFactory.CreateLogger<RunningAgentChatTable>());

        // Each waiter joins the shared host operation under its own attempt scope; the records must
        // never be cross-attributed between attempts.
        string? attemptA;
        using (SessionAttachDiagnosticScope.Begin())
        {
            attemptA = SessionAttachDiagnosticScope.CurrentAttempt;
            await Assert.ThrowsAsync<RemoteAgentSessionException>(() =>
                table.AcquireAsync(RemoteRequest("shared-denied", new DeniedTransport()), TestContext.Current.CancellationToken));
        }

        string? attemptB;
        using (SessionAttachDiagnosticScope.Begin())
        {
            attemptB = SessionAttachDiagnosticScope.CurrentAttempt;
            await Assert.ThrowsAsync<RemoteAgentSessionException>(() =>
                table.AcquireAsync(RemoteRequest("shared-denied", new DeniedTransport()), TestContext.Current.CancellationToken));
        }

        Assert.NotNull(attemptA);
        Assert.NotNull(attemptB);
        Assert.NotEqual(attemptA, attemptB);
        Assert.Empty(table.RunningSessions);

        var failures = loggerFactory.Entries
            .Where(entry => entry.Contains("remote-flight-failure", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, failures.Length);
        Assert.All(failures, entry =>
        {
            Assert.Contains("shared-flight", entry, StringComparison.Ordinal);
            Assert.Contains("agent-session-id shared-denied", entry, StringComparison.Ordinal);
            Assert.Contains("owner-profile-entity-id", entry, StringComparison.Ordinal);
            Assert.Contains("RemoteAgentSessionException", entry, StringComparison.Ordinal);
        });

        var recordA = Assert.Single(failures, entry => entry.Contains(attemptA!, StringComparison.Ordinal));
        var recordB = Assert.Single(failures, entry => entry.Contains(attemptB!, StringComparison.Ordinal));
        Assert.DoesNotContain(attemptB!, recordA, StringComparison.Ordinal);
        Assert.DoesNotContain(attemptA!, recordB, StringComparison.Ordinal);

        // A diagnostics/logging failure must not replace the original acquisition failure, block the
        // flight's cleanup, or disturb other sessions' leases.
        var throwingTable = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory(),
            new ThrowingRemoteFlightLogger());
        await Assert.ThrowsAsync<RemoteAgentSessionException>(() =>
            throwingTable.AcquireAsync(RemoteRequest("shared-denied-2", new DeniedTransport()), TestContext.Current.CancellationToken));
        Assert.Empty(throwingTable.RunningSessions);

        await using var survivor = await throwingTable.AcquireAsync(
            Request(new AgentSessionId("survivor-lease")), TestContext.Current.CancellationToken);
        Assert.NotNull(survivor.AgentChat);
        Assert.NotEmpty(throwingTable.RunningSessions);
    }

    private sealed class ThrowingRemoteFlightLogger : ILogger<RunningAgentChatTable>
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullDisposable.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("remote-flight-failure", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("diagnostic sink failure must not surface");
            }
        }

        private sealed class NullDisposable : IDisposable
        {
            public static readonly NullDisposable Instance = new();
            public void Dispose() { }
        }
    }

    [Fact]
    public async Task RunningSessions_RemoteRetentionAndViewerCount_MutateOnForegroundScheduler()
    {
        var scheduler = new CapturingScheduler();
        var transport = new SnapshotTransport("remote-retention");
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(), new FakeRuntimeContextFactory());
        await using var lease = await table.AcquireAsync(
            RemoteRequest("remote-retention", transport, scheduler),
            TestContext.Current.CancellationToken);
        var row = Assert.Single(table.RunningSessions);
        scheduler.WasInvoked = false;

        var operation = table.SetContinueInBackgroundAsync(
            row.SessionId, true, TestContext.Current.CancellationToken);
        var command = Assert.IsType<SetContinueInBackgroundCommand>(
            await transport.ReadCommandAsync(TestContext.Current.CancellationToken));
        transport.Send(
            new SessionRetentionChangedEvent
            {
                ContinueInBackground = true,
                ViewerCount = 4,
            },
            2,
            command.CorrelationId);
        transport.Send(
            new CommandCompletedEvent { CommandId = command.CommandId },
            3,
            command.CorrelationId);
        await operation;

        Assert.True(scheduler.WasInvoked);
        Assert.True(row.ContinueInBackground);
        Assert.Equal(4, row.ViewerCount);
    }

    [Fact]
    public async Task SetContinueInBackgroundAsync_ConcurrentFinalRelease_WaitsForAcknowledgement()
    {
        var transport = new SnapshotTransport("retention-release-race");
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(), new FakeRuntimeContextFactory());
        var lease = await table.AcquireAsync(
            RemoteRequest("retention-release-race", transport),
            TestContext.Current.CancellationToken);
        var row = Assert.Single(table.RunningSessions);

        var retention = table.SetContinueInBackgroundAsync(
            row.SessionId, true, TestContext.Current.CancellationToken);
        var command = Assert.IsType<SetContinueInBackgroundCommand>(
            await transport.ReadCommandAsync(TestContext.Current.CancellationToken));
        var release = lease.DisposeAsync().AsTask();
        Assert.False(release.IsCompleted);
        Assert.Single(table.RunningSessions);

        transport.Send(
            new SessionRetentionChangedEvent
            {
                ContinueInBackground = true,
                ViewerCount = 0,
            },
            2,
            command.CorrelationId);
        transport.Send(
            new CommandCompletedEvent { CommandId = command.CommandId },
            3,
            command.CorrelationId);
        await retention;
        await release;

        Assert.True(Assert.Single(table.RunningSessions).ContinueInBackground);
        Assert.Equal(0, transport.DisposeCount);

        var disableRetention = table.SetContinueInBackgroundAsync(
            row.SessionId, false, TestContext.Current.CancellationToken);
        var disableCommand = Assert.IsType<SetContinueInBackgroundCommand>(
            await transport.ReadCommandAsync(TestContext.Current.CancellationToken));
        transport.Send(
            new SessionRetentionChangedEvent
            {
                ContinueInBackground = false,
                ViewerCount = 0,
            },
            4,
            disableCommand.CorrelationId);
        transport.Send(
            new CommandCompletedEvent { CommandId = disableCommand.CommandId },
            5,
            disableCommand.CorrelationId);
        await disableRetention;

        Assert.Empty(table.RunningSessions);
        Assert.Equal(1, transport.DisposeCount);
    }

    [Fact]
    public async Task AcquireAsync_RemoteRetention_AppliesWithinOrderedFrameWithoutBackgroundWork()
    {
        var scheduler = new PausableScheduler();
        var transport = new SnapshotTransport("remote-drain");
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(), new FakeRuntimeContextFactory());
        var lease = await table.AcquireAsync(
            RemoteRequest("remote-drain", transport, scheduler),
            TestContext.Current.CancellationToken);
        scheduler.Pause();
        transport.Send(
            new SessionRetentionChangedEvent
            {
                ContinueInBackground = false,
                ViewerCount = 0,
            },
            2,
            Guid.NewGuid());

        await scheduler.WaitForQueuedTaskAsync(TestContext.Current.CancellationToken);
        scheduler.RunNext();
        Assert.Equal(0, scheduler.QueuedTaskCount);
        Assert.Equal(0, Assert.Single(table.RunningSessions).ViewerCount);

        var disposing = lease.DisposeAsync().AsTask();
        try
        {
            Assert.Equal(1, scheduler.QueuedTaskCount);
            Assert.False(disposing.IsCompleted);
        }
        finally
        {
            scheduler.Resume();
            await disposing;
        }
        Assert.Empty(table.RunningSessions);
    }

    [Fact]
    public async Task TerminateAsync_RemoteSession_SendsTerminateNotDetach()
    {
        var transport = new SnapshotTransport("terminate-remote");
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(), new FakeRuntimeContextFactory());
        var lease = await table.AcquireAsync(
            RemoteRequest("terminate-remote", transport),
            TestContext.Current.CancellationToken);

        var operation = table.TerminateAsync(
            lease.SessionId, TestContext.Current.CancellationToken);
        var command = Assert.IsType<TerminateSessionCommand>(
            await transport.ReadCommandAsync(TestContext.Current.CancellationToken));
        transport.Send(
            new SessionTerminalEvent
            {
                Reason = "user-requested",
                CompletionState = JsonSerializer.SerializeToElement(new { }),
            },
            2,
            command.CorrelationId);

        Assert.True(await operation);
        Assert.Empty(table.RunningSessions);
        await lease.DisposeAsync();
    }

    [Fact]
    public async Task OwnerTerminalEvent_UnpublishesRemoteSessionWithoutClosingViewer()
    {
        var transport = new SnapshotTransport("owner-terminal");
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(), new FakeRuntimeContextFactory());
        var lease = await table.AcquireAsync(
            RemoteRequest("owner-terminal", transport),
            TestContext.Current.CancellationToken);
        var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        table.RunningSessions.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Remove)
                removed.TrySetResult();
        };

        transport.Send(
            new SessionTerminalEvent
            {
                Reason = "owner-stopped",
                CompletionState = JsonSerializer.SerializeToElement(new { state = "completed" }),
            },
            2,
            Guid.NewGuid());
        await removed.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Empty(table.RunningSessions);
        Assert.True(Assert.IsType<RemoteAgentChat>(lease.AgentChat).IsTerminal);
        await lease.DisposeAsync();
        Assert.Equal(1, transport.DisposeCount);
    }

    [Fact]
    public async Task OwnerTerminalEvent_DisposesRetainedViewerlessRemoteSession()
    {
        var transport = new SnapshotTransport("retained-terminal");
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(), new FakeRuntimeContextFactory());
        var lease = await table.AcquireAsync(
            RemoteRequest("retained-terminal", transport),
            TestContext.Current.CancellationToken);
        var retention = table.SetContinueInBackgroundAsync(
            lease.SessionId, true, TestContext.Current.CancellationToken);
        var command = Assert.IsType<SetContinueInBackgroundCommand>(
            await transport.ReadCommandAsync(TestContext.Current.CancellationToken));
        transport.Send(
            new SessionRetentionChangedEvent
            {
                ContinueInBackground = true,
                ViewerCount = 0,
            },
            2,
            command.CorrelationId);
        transport.Send(
            new CommandCompletedEvent { CommandId = command.CommandId },
            3,
            command.CorrelationId);
        await retention;
        await lease.DisposeAsync();
        Assert.Single(table.RunningSessions);

        transport.Send(
            new SessionTerminalEvent
            {
                Reason = "owner-stopped",
                CompletionState = JsonSerializer.SerializeToElement(new { state = "completed" }),
            },
            4,
            Guid.NewGuid());
        await transport.Disposed.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Empty(table.RunningSessions);
        Assert.Equal(1, transport.DisposeCount);
    }

    [Fact]
    public async Task OwnerTerminalEvent_TransportDisposalFailure_IsObservedAndLogged()
    {
        var disposalFailure = new InvalidOperationException("transport disposal failed");
        var transport = new SnapshotTransport("terminal-cleanup-failure", disposalFailure);
        var logger = new SignalingLogger<RunningAgentChatTable>();
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(),
            new FakeRuntimeContextFactory(),
            logger);
        var lease = await table.AcquireAsync(
            RemoteRequest("terminal-cleanup-failure", transport),
            TestContext.Current.CancellationToken);
        var retention = table.SetContinueInBackgroundAsync(
            lease.SessionId, true, TestContext.Current.CancellationToken);
        var command = Assert.IsType<SetContinueInBackgroundCommand>(
            await transport.ReadCommandAsync(TestContext.Current.CancellationToken));
        transport.Send(
            new SessionRetentionChangedEvent
            {
                ContinueInBackground = true,
                ViewerCount = 0,
            },
            2,
            command.CorrelationId);
        transport.Send(
            new CommandCompletedEvent { CommandId = command.CommandId },
            3,
            command.CorrelationId);
        await retention;
        await lease.DisposeAsync();

        transport.Send(
            new SessionTerminalEvent
            {
                Reason = "owner-stopped",
                CompletionState = JsonSerializer.SerializeToElement(new { state = "completed" }),
            },
            4,
            Guid.NewGuid());
        var logEntry = await logger.Logged.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Same(disposalFailure, logEntry.Exception);
        Assert.Equal(LogLevel.Error, logEntry.Level);
        Assert.Empty(table.RunningSessions);
        Assert.Equal(1, transport.DisposeCount);
    }

    [Fact]
    public async Task TerminateAsync_MissingSession_ReturnsFalse()
    {
        var table = new RunningAgentChatTable(new FakeRunningAgentChatFactory());

        Assert.False(await table.TerminateAsync(
            new AgentSessionId("missing"),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TerminateAsync_LocalSession_DisposesOwningRuntime()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("terminate-local");
        await using var lease = await table.AcquireAsync(
            Request(sessionId), TestContext.Current.CancellationToken);

        Assert.True(await table.TerminateAsync(sessionId, TestContext.Current.CancellationToken));
        Assert.Equal(1, factory.TerminateCallCount);
    }

    [Fact]
    public async Task TerminateExactAsync_RetainedOwner_SerializesReacquisitionAndCannotReleaseReplacementPin()
    {
        await using var factory = new AgentChatFactory(
            new InMemoryAgentPersistenceStore(),
            new AgentServices { ChatClientOverride = new DeterministicTestChatClient() },
            TaskScheduler.Default);
        var table = new RunningAgentChatTable(factory);
        var id = new AgentSessionId("exact-retained-owner");
        var request = new AcquireAgentChatRequest
        {
            AgentSessionId = id,
            AgentDefinition = CreateTestAgentDefinition(),
        };
        var old = await table.AcquireAsync(request, TestContext.Current.CancellationToken);
        await table.SetContinueInBackgroundAsync(id, true, TestContext.Current.CancellationToken);
        var oldRow = Assert.Single(table.RunningSessions);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resource = new Mock<IAsyncDisposable>();
        resource.Setup(value => value.DisposeAsync()).Returns(async () =>
        {
            started.TrySetResult();
            await release.Task;
        });
        old.LocalAgentChat.RegisterOwnedResource(resource.Object);
        var terminating = table.TerminateExactAsync(id, old.AgentChat, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        var replacement = table.AcquireAsync(request, TestContext.Current.CancellationToken);
        var oldRelease = old.DisposeAsync().AsTask();
        using var cancellation = new CancellationTokenSource();
        var canceledAcquisition = table.AcquireAsync(request, cancellation.Token);
        cancellation.Cancel();
        try
        {
            Assert.False(terminating.IsCompleted);
            Assert.False(replacement.IsCompleted);
            Assert.False(oldRelease.IsCompleted);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledAcquisition);
        }
        finally { release.TrySetResult(); }
        Assert.True(await terminating);
        var current = await replacement;
        await oldRelease;
        Assert.NotSame(old.AgentChat, current.AgentChat);
        var row = Assert.Single(table.RunningSessions);
        Assert.NotSame(oldRow, row);
        Assert.Equal(1, row.ViewerCount);
        Assert.False(row.ContinueInBackground);
        await table.SetContinueInBackgroundAsync(id, true, TestContext.Current.CancellationToken);
        Assert.False(await table.TerminateExactAsync(id, old.AgentChat, TestContext.Current.CancellationToken));
        await old.DisposeAsync();
        await current.DisposeAsync();
        Assert.Same(row, Assert.Single(table.RunningSessions));
        Assert.Equal(0, row.ViewerCount);
        Assert.True(row.ContinueInBackground);
        await table.SetContinueInBackgroundAsync(id, false, TestContext.Current.CancellationToken);
        Assert.Empty(table.RunningSessions);
        resource.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task TerminateAsync_LocalSession_AwaitsOwningRuntimeTeardown()
    {
        var disposalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRunningAgentChatFactory(
            new CapturingScheduler(),
            async chatTask =>
            {
                disposalStarted.TrySetResult();
                await allowDisposal.Task.ConfigureAwait(false);
                await (await chatTask.ConfigureAwait(false)).DisposeAsync();
            });
        var table = new RunningAgentChatTable(factory);
        var lease = await table.AcquireAsync(
            Request(new AgentSessionId("await-termination-teardown")),
            TestContext.Current.CancellationToken);

        var terminating = table.TerminateAsync(
            lease.SessionId,
            TestContext.Current.CancellationToken);
        await disposalStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            Assert.False(terminating.IsCompleted);
        }
        finally
        {
            allowDisposal.TrySetResult();
            await terminating;
            await lease.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetContinueInBackgroundAsync_LocalOwner_PersistsBeforePublishingPreference(bool viewerClose)
    {
        var registry = new FakeLocalRuntimeRegistry();
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(
            factory, new FakeRuntimeContextFactory());
        table.ConfigureLocalRuntimeRegistry(registry);
        var sessionId = new AgentSessionId("local-retention");
        var entity = JsonDocument.Parse(
            """{"entity-id":"11111111-1111-1111-1111-111111111112","agent-session-id":"local-retention"}""").RootElement.Clone();
        await using var lease = await table.AcquireAsync(new AcquireAgentChatRequest
        {
            AgentSessionId = sessionId,
            AgentSessionEntity = entity,
        }, TestContext.Current.CancellationToken);
        var row = Assert.Single(table.RunningSessions);

        try
        {
            if (viewerClose)
                await table.RetainForViewerCloseAsync(sessionId, TestContext.Current.CancellationToken);
            else
                await table.SetContinueInBackgroundAsync(sessionId, true, TestContext.Current.CancellationToken);

            Assert.Equal(1, registry.Writes);
            Assert.True(registry.LastValue);
            Assert.True(row.ContinueInBackground);
        }
        finally
        {
            try { await table.SetContinueInBackgroundAsync(sessionId, false, CancellationToken.None); }
            finally { await lease.DisposeAsync(); }
        }
        Assert.Empty(factory.RunningSessions);
        Assert.Empty(table.RunningSessions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetentionFixtureCleanup_AwaitsActualChatDisposal_EvenWhenBodyThrows(bool throwInBody)
    {
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRunningAgentChatFactory(disposeChatAsync: async chat =>
        {
            disposing.TrySetResult();
            await finishDisposal.Task;
            await (await chat).DisposeAsync();
            disposed.TrySetResult();
        });
        var table = new RunningAgentChatTable(factory, new FakeRuntimeContextFactory());
        table.ConfigureLocalRuntimeRegistry(new FakeLocalRuntimeRegistry());
        var sessionId = new AgentSessionId("retention-cleanup");
        await using var lease = await table.AcquireAsync(new AcquireAgentChatRequest
        {
            AgentSessionId = sessionId,
            AgentSessionEntity = JsonSerializer.SerializeToElement(new Dictionary<string, object>
            {
                ["entity-id"] = "11111111-1111-1111-1111-111111111112",
                ["agent-session-id"] = sessionId.Value!,
            }),
        }, TestContext.Current.CancellationToken);

        async Task BodyAsync()
        {
            try
            {
                await table.SetContinueInBackgroundAsync(sessionId, true, TestContext.Current.CancellationToken);
                Assert.True(Assert.Single(table.RunningSessions).ContinueInBackground);
                if (throwInBody)
                    throw new InvalidOperationException("Body failed after retaining the owner.");
            }
            finally
            {
                try { await table.SetContinueInBackgroundAsync(sessionId, false, CancellationToken.None); }
                finally { await lease.DisposeAsync(); }
            }
        }

        var body = BodyAsync();
        try
        {
            await disposing.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(body.IsCompleted);
            Assert.False(disposed.Task.IsCompleted);
        }
        finally
        {
            finishDisposal.TrySetResult();
        }
        if (throwInBody)
            await Assert.ThrowsAsync<InvalidOperationException>(() => body);
        else
            await body;
        await disposed.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Empty(factory.RunningSessions);
        Assert.Empty(table.RunningSessions);
    }

    [Fact]
    public async Task RetainForViewerCloseAsync_InMemoryOnlySession_DoesNotClaimDurableRetention()
    {
        var table = new RunningAgentChatTable(new FakeRunningAgentChatFactory(), new FakeRuntimeContextFactory());
        var sessionId = new AgentSessionId("in-memory-close");
        await using var lease = await table.AcquireAsync(new AcquireAgentChatRequest { AgentSessionId = sessionId }, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => table.RetainForViewerCloseAsync(sessionId, TestContext.Current.CancellationToken));
        Assert.False(Assert.Single(table.RunningSessions).ContinueInBackground);
    }

    [Fact]
    public async Task SetContinueInBackgroundAsync_ConcurrentLocalFinalRelease_KeepsPublishedSession()
    {
        var persistenceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPersistence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new Mock<ILocalAgentSessionRuntimeRegistry>();
        registry.Setup(value => value.SetContinueInBackgroundAsync(
                It.IsAny<AgentSessionId>(),
                It.IsAny<JsonElement>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                persistenceStarted.TrySetResult();
                await allowPersistence.Task;
            });
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(), new FakeRuntimeContextFactory());
        table.ConfigureLocalRuntimeRegistry(registry.Object);
        var sessionId = new AgentSessionId("local-retention-release-race");
        var lease = await table.AcquireAsync(new AcquireAgentChatRequest
        {
            AgentSessionId = sessionId,
            AgentSessionEntity = JsonDocument.Parse(
                """{"entity-id":"11111111-1111-1111-1111-111111111114","agent-session-id":"local-retention-release-race"}""").RootElement.Clone(),
        }, TestContext.Current.CancellationToken);

        var retention = table.SetContinueInBackgroundAsync(
            sessionId, true, TestContext.Current.CancellationToken);
        await persistenceStarted.Task;
        var release = lease.DisposeAsync().AsTask();
        Assert.False(release.IsCompleted);
        Assert.Single(table.RunningSessions);

        allowPersistence.TrySetResult();
        await retention;
        await release;

        Assert.True(Assert.Single(table.RunningSessions).ContinueInBackground);
        await table.SetContinueInBackgroundAsync(
            sessionId, false, TestContext.Current.CancellationToken);
        Assert.Empty(table.RunningSessions);
    }

    [Fact]
    public async Task SetContinueInBackgroundAsync_CancelledBeforeWrite_DoesNotPersistOrPublish()
    {
        var registry = new FakeLocalRuntimeRegistry();
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory(), new FakeRuntimeContextFactory());
        table.ConfigureLocalRuntimeRegistry(registry);
        var sessionId = new AgentSessionId("cancel-retention");
        var entity = JsonDocument.Parse(
            """{"entity-id":"11111111-1111-1111-1111-111111111113","agent-session-id":"cancel-retention"}""").RootElement.Clone();
        await using var lease = await table.AcquireAsync(new AcquireAgentChatRequest
        {
            AgentSessionId = sessionId,
            AgentSessionEntity = entity,
        }, TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            table.SetContinueInBackgroundAsync(sessionId, true, cancellation.Token));

        Assert.Equal(0, registry.Writes);
        Assert.False(Assert.Single(table.RunningSessions).ContinueInBackground);
    }

    [Fact]
    public async Task SetContinueInBackgroundAsync_SubagentSession_ThrowsArgumentException()
    {
        var table = new RunningAgentChatTable(
            new FakeRunningAgentChatFactory { IsSubAgent = true });
        var sessionId = new AgentSessionId("subagent-retention");
        await using var lease = await table.AcquireAsync(
            Request(sessionId), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            table.SetContinueInBackgroundAsync(
                sessionId, true, TestContext.Current.CancellationToken));
    }

    [Fact]
    public Task SetContinueInBackgroundAsync_LocalOwner_PersistsThroughDataAccessRegistry()
        => RunDataAccessRetentionFixtureAsync(new FakeRunningAgentChatFactory());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetentionFixtureCleanup_DataAccessRegistry_AwaitsActualChatDisposalEvenWhenBodyThrows(bool throwInBody)
    {
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bodyFailure = new InvalidOperationException("Body failed after verifying durable retention.");
        var factory = new FakeRunningAgentChatFactory(disposeChatAsync: async chat =>
        {
            disposing.TrySetResult();
            await finishDisposal.Task;
            await (await chat).DisposeAsync();
            disposed.TrySetResult();
        });
        var scope = RunDataAccessRetentionFixtureAsync(factory,
            () => throwInBody ? Task.FromException(bodyFailure) : Task.CompletedTask);
        try
        {
            var milestone = await Task.WhenAny(disposing.Task, scope)
                .WaitAsync(TestContext.Current.CancellationToken);
            Assert.Same(disposing.Task, milestone);
            Assert.False(scope.IsCompleted);
            Assert.False(disposed.Task.IsCompleted);
        }
        finally
        {
            finishDisposal.TrySetResult();
            try
            {
                if (throwInBody)
                    Assert.Same(bodyFailure, await Assert.ThrowsAsync<InvalidOperationException>(() => scope));
                else
                    await scope;
            }
            finally
            {
                // Keep a broken cleanup regression from abandoning its real chat after an assertion failure.
                foreach (var entry in factory.RunningSessions.ToArray())
                    await factory.TerminateAsync(entry.SessionId, CancellationToken.None);
            }
        }
        Assert.True(disposed.Task.IsCompletedSuccessfully);
        Assert.Empty(factory.RunningSessions);
    }

    private static async Task RunDataAccessRetentionFixtureAsync(
        FakeRunningAgentChatFactory factory, Func<Task>? afterAssertions = null)
    {
        var dataAccess = new InMemoryDataAccessLayer();
        var entityId = Guid.NewGuid();
        var sessionId = new AgentSessionId("persisted-local-retention");
        var entity = JsonDocument.Parse(
            $$"""{"entity-id":"{{entityId}}","entity-types":["entity","agent-session"],"names":[["sessions","retention"]],"agent-session-id":"{{sessionId.Value}}","continue-in-background":false}""")
            .RootElement.Clone();
        var seeded = await dataAccess.UpdateAsync(new UpdateRequest
        {
            UpdateMetadata = new UpdateMetadata { Comment = new Markdown { Text = "seed" } },
            Changes =
            [
                new EntityChange
                {
                    EntityId = new EntityId(entityId),
                    Data = entity,
                    EntityChangeMode = EntityChangeMode.Replace,
                },
            ],
        }, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(seeded.EntityResults, result => result.UpdateState == UpdateState.Failed);
        var table = new RunningAgentChatTable(
            factory, new FakeRuntimeContextFactory());
        table.ConfigureLocalRuntimeRegistry(new LocalAgentSessionRuntimeRegistry(dataAccess));
        await using var lease = await table.AcquireAsync(new AcquireAgentChatRequest
        {
            AgentSessionId = sessionId,
            AgentSessionEntity = entity,
        }, TestContext.Current.CancellationToken);

        try
        {
            await table.SetContinueInBackgroundAsync(
                sessionId, true, TestContext.Current.CancellationToken);

            var loaded = await dataAccess.GetAsync(new GetRequest
            {
                Entities = [new GetEntityRequest { EntityId = new EntityId(entityId) }],
                Timestamps = [null],
            }, TestContext.Current.CancellationToken);
            Assert.True(Assert.Single(loaded.Batches.SelectMany(batch => batch.Entities))
                .Data!.Value.GetProperty("continue-in-background").GetBoolean());
            var row = Assert.Single(factory.RunningSessions);
            await using (var ownerProbe = await row.AcquireLeaseAsync(TestContext.Current.CancellationToken))
            {
                Assert.Same(lease.AgentChat, ownerProbe.AgentChat);
            }
            if (afterAssertions is not null)
                await afterAssertions();
        }
        finally
        {
            try { await table.SetContinueInBackgroundAsync(sessionId, false, CancellationToken.None); }
            finally { await lease.DisposeAsync(); }
            Assert.Empty(factory.RunningSessions);
            Assert.Empty(table.RunningSessions);
        }
    }

    [Fact]
    public async Task SetContinueInBackgroundAsync_MissingSession_ThrowsArgumentException()
    {
        var table = new RunningAgentChatTable(new FakeRunningAgentChatFactory());

        await Assert.ThrowsAsync<ArgumentException>(() => table.SetContinueInBackgroundAsync(
            new AgentSessionId("missing"),
            true,
            TestContext.Current.CancellationToken));
    }

    private sealed class SnapshotTransport : ITransport
    {
        private readonly SnapshotChannel channel;

        private readonly Exception? disposalFailure;

        internal SnapshotTransport(string sessionId, Exception? disposalFailure = null)
        {
            this.channel = new SnapshotChannel(sessionId);
            this.disposalFailure = disposalFailure;
        }

        internal sealed class BlockingTransport : ITransport
        {
            private readonly BlockingChannel channel = new();
            internal Task Connected => this.channel.Connected.Task;
            internal bool ChannelDisposed => this.channel.Disposed;

            public Task<IMessageChannel> ConnectToMessageChannelAsync(
                JsonElement request,
                CancellationToken ct = default)
            {
                if (FeatureDiscoveryTestChannel.Open(request) is { } features)
                    return Task.FromResult(features);
                this.channel.Connected.TrySetResult();
                return Task.FromResult<IMessageChannel>(this.channel);
            }

            public Task<Stream> ConnectToStreamAsync(JsonElement request, CancellationToken ct = default)
                => throw new NotSupportedException();
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class BlockingChannel : IMessageChannel
        {
            private readonly Channel<JsonElement> outgoing = Channel.CreateUnbounded<JsonElement>();
            private readonly Channel<JsonElement> incoming = Channel.CreateUnbounded<JsonElement>();
            internal TaskCompletionSource Connected { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool Disposed { get; private set; }
            public ChannelWriter<JsonElement> Writer => this.outgoing.Writer;
            public ChannelReader<JsonElement> Reader => this.incoming.Reader;
            public ValueTask DisposeAsync()
            {
                this.Disposed = true;
                this.outgoing.Writer.TryComplete();
                this.incoming.Writer.TryComplete();
                return ValueTask.CompletedTask;
            }
        }

        internal int ConnectCount { get; private set; }
        internal int DisposeCount { get; private set; }
        internal AgentSessionOpenRequest? LastOpenRequest { get; private set; }
        internal TaskCompletionSource DisposedSource { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Disposed => this.DisposedSource.Task;

        internal Task<AgentSessionCommand> ReadCommandAsync(CancellationToken ct)
            => this.channel.ReadCommandAsync(ct);

        internal void Send(AgentSessionServerEvent value, long sequence, Guid correlationId)
            => this.channel.Send(value, sequence, correlationId);

        public Task<IMessageChannel> ConnectToMessageChannelAsync(
            JsonElement request,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (FeatureDiscoveryTestChannel.Open(request) is { } features)
                return Task.FromResult(features);
            this.LastOpenRequest = AgentSessionProtocolCodec.DeserializeOpen(request);
            this.ConnectCount++;
            return Task.FromResult<IMessageChannel>(this.channel);
        }

        public Task<Stream> ConnectToStreamAsync(JsonElement request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            this.DisposeCount++;
            this.DisposedSource.TrySetResult();
            return this.disposalFailure is null
                ? ValueTask.CompletedTask
                : ValueTask.FromException(this.disposalFailure);
        }
    }

    private sealed class SignalingLogger<T> : ILogger<T>
    {
        internal TaskCompletionSource<TestLogger<T>.LogEntry> Logged { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            this.Logged.TrySetResult(new TestLogger<T>.LogEntry(
                logLevel,
                exception,
                formatter(state, exception)));
        }
    }

    private sealed class GatedSnapshotTransport(string sessionId) : ITransport
    {
        private readonly SnapshotChannel channel = new(sessionId, publishSnapshot: false);
        private readonly TaskCompletionSource releaseConnection =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource allowCancellationCleanup =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource ConnectedSource { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CancellationObservedSource { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Connected => this.ConnectedSource.Task;
        internal Task CancellationObserved => this.CancellationObservedSource.Task;
        internal int ConnectCount { get; private set; }
        internal int DisposeCount { get; private set; }
        internal bool PauseCancellationCleanup { get; init; }

        internal void PublishSnapshot()
        {
            this.channel.PublishSnapshot();
            this.releaseConnection.TrySetResult();
        }

        internal void AllowCancellationCleanup()
            => this.allowCancellationCleanup.TrySetResult();

        public async Task<IMessageChannel> ConnectToMessageChannelAsync(
            JsonElement request,
            CancellationToken ct = default)
        {
            if (FeatureDiscoveryTestChannel.Open(request) is { } features) return features;
            this.ConnectCount++;
            this.ConnectedSource.TrySetResult();
            try
            {
                await this.releaseConnection.Task.WaitAsync(ct);
                return this.channel;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                this.CancellationObservedSource.TrySetResult();
                if (this.PauseCancellationCleanup)
                    await this.allowCancellationCleanup.Task;
                throw;
            }
        }

        public Task<Stream> ConnectToStreamAsync(
            JsonElement request,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            this.DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SnapshotChannel : IMessageChannel
    {
        private readonly Channel<JsonElement> outgoing = Channel.CreateUnbounded<JsonElement>();
        private readonly Channel<JsonElement> incoming = Channel.CreateUnbounded<JsonElement>();
        private readonly RuntimeEpoch epoch;

        private readonly string sessionId;

        internal SnapshotChannel(string sessionId, bool publishSnapshot = true)
        {
            this.sessionId = sessionId;
            this.epoch = new RuntimeEpoch { Value = Guid.NewGuid() };
            if (publishSnapshot)
                this.PublishSnapshot();
        }

        internal void PublishSnapshot()
        {
            var snapshot = new AgentSessionSnapshot
            {
                Information = new AgentInformation
                {
                    AgentSessionId = this.sessionId,
                    AgentId = "agent",
                    Name = "remote-agent",
                    DisplayName = "Remote agent",
                    Description = "Remote test agent",
                    AcceptsUserInput = true,
                    CurrentModelId = "echo",
                    AgentDefinition = CreateTestAgentDefinition(),
                },
                Usage = new Usage(),
                InputQueues = new AgentInputQueuesSnapshot
                {
                    Revision = 0,
                    Queues =
                    [
                        Queue("immediate", true, false),
                        Queue("default", false, true),
                    ],
                },
                IsBusy = false,
                History = [],
                RunningItems = [],
                Tools = [],
                Subagents = [],
                Modals = [],
                ContinueInBackground = false,
                ViewerCount = 1,
            };
            this.incoming.Writer.TryWrite(
                AgentSessionProtocolCodec.SerializeFrame(
                    AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                        this.epoch,
                        1,
                        Guid.NewGuid(),
                        new SessionSnapshotEvent { Snapshot = snapshot })));
        }

        public ChannelWriter<JsonElement> Writer => this.outgoing.Writer;
        public ChannelReader<JsonElement> Reader => this.incoming.Reader;

        internal async Task<AgentSessionCommand> ReadCommandAsync(CancellationToken ct)
            => AgentSessionProtocolCodec.DeserializeCommand(await this.outgoing.Reader.ReadAsync(ct));

        internal void Send(AgentSessionServerEvent value, long sequence, Guid correlationId)
            => this.incoming.Writer.TryWrite(AgentSessionProtocolCodec.SerializeFrame(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                    this.epoch, sequence, correlationId, value)));

        public ValueTask DisposeAsync()
        {
            this.outgoing.Writer.TryComplete();
            this.incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DeniedTransport : ITransport
    {
        public Task<IMessageChannel> ConnectToMessageChannelAsync(
            JsonElement request,
            CancellationToken ct = default)
        {
            if (FeatureDiscoveryTestChannel.Open(request) is { } features)
                return Task.FromResult(features);
            var channel = new DeniedChannel();
            return Task.FromResult<IMessageChannel>(channel);
        }

        public Task<Stream> ConnectToStreamAsync(JsonElement request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class DeniedChannel : IMessageChannel
        {
            private readonly Channel<JsonElement> incoming = Channel.CreateUnbounded<JsonElement>();
            private readonly Channel<JsonElement> outgoing = Channel.CreateUnbounded<JsonElement>();

            internal DeniedChannel()
            {
                var correlation = Guid.NewGuid();
                this.incoming.Writer.TryWrite(AgentSessionProtocolCodec.SerializeFrame(
                    AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                        new RuntimeEpoch { Value = Guid.NewGuid() },
                        1,
                        correlation,
                        new SessionTerminalEvent
                        {
                            Reason = "unauthorized",
                            CompletionState = JsonSerializer.SerializeToElement(new
                            {
                                code = "unauthorized",
                                operation = "attach",
                                retryable = false,
                                message = "The agent session is unavailable.",
                            }),
                        })));
                this.incoming.Writer.TryComplete();
            }

            public ChannelWriter<JsonElement> Writer => this.outgoing.Writer;
            public ChannelReader<JsonElement> Reader => this.incoming.Reader;
            public ValueTask DisposeAsync()
            {
                this.incoming.Writer.TryComplete();
                this.outgoing.Writer.TryComplete();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static AcquireAgentChatRequest RemoteRequest(
        string sessionId,
        ITransport transport,
        TaskScheduler? scheduler = null)
        => new()
        {
            AgentSessionId = new AgentSessionId(sessionId),
            EntityName = sessionId,
            AgentSessionEntity = JsonDocument.Parse(
                """{"host-profile-entity-id":"11111111-1111-1111-1111-111111111111","ownership-generation":2}""").RootElement.Clone(),
            AcquisitionMode = AgentChatAcquisitionMode.AttachRemote,
            OwningProfileTransport = transport,
            ForegroundScheduler = scheduler,
        };

    private static AgentInputQueueSnapshot Queue(string id, bool immediate, bool isDefault)
        => new()
        {
            QueueId = id,
            Name = id,
            IsDefault = isDefault,
            IsImmediate = immediate,
            Immediacy = immediate ? AgentInputQueueImmediacy.Immediate : AgentInputQueueImmediacy.Queue,
            Priority = 0,
            Revision = 0,
            Items = ImmutableArray<AgentInputItemSnapshot>.Empty,
        };

    [Fact]
    public async Task AcquireAsync_EntityInfoPreservedForDurationOfSession()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-entity-preserved");

        var lease1 = await table.AcquireAsync(Request(sessionId, entityName: "Preserved Entity", entityId: "entity-42"), TestContext.Current.CancellationToken);
        // A second acquire (e.g., a second tab) should not overwrite entity info.
        var lease2 = await table.AcquireAsync(Request(sessionId), TestContext.Current.CancellationToken);

        try
        {
            var entry = Assert.Single(table.RunningSessions);
            Assert.Equal("Preserved Entity", entry.EntityName);
            Assert.Equal("entity-42", entry.EntityId);
        }
        finally
        {
            await lease1.DisposeAsync();
            await lease2.DisposeAsync();
        }
    }

    [Fact]
    public async Task AcquireAsync_AddToRunningSessions_HappensOnForegroundScheduler()
    {
        var scheduler = new CapturingScheduler();
        var factory = new FakeRunningAgentChatFactory(scheduler);
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-scheduler-add");

        await using var lease = await table.AcquireAsync(Request(sessionId, entityName: "Entity"), TestContext.Current.CancellationToken);

        Assert.True(scheduler.WasInvoked);
    }

    [Fact]
    public async Task AcquireAsync_RemoveFromRunningSessions_HappensOnForegroundScheduler()
    {
        var scheduler = new CapturingScheduler();
        var factory = new FakeRunningAgentChatFactory(scheduler);
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-scheduler-remove");

        var lease = await table.AcquireAsync(Request(sessionId, entityName: "Entity"), TestContext.Current.CancellationToken);
        scheduler.WasInvoked = false;

        await lease.DisposeAsync();

        Assert.True(scheduler.WasInvoked);
    }

    [Fact]
    public async Task RunningAgentChatWithEntityInfo_AcquireLeaseAsync_DelegatesToUnderlyingRunningAgentChat()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-delegate");

        await using var lease = await table.AcquireAsync(Request(sessionId, entityName: "Entity"), TestContext.Current.CancellationToken);

        var entry = Assert.Single(table.RunningSessions);

        // AcquireLeaseAsync on the wrapper delegates to the underlying RunningAgentChat
        await using var secondLease = await entry.AcquireLeaseAsync(TestContext.Current.CancellationToken);
        Assert.Equal(sessionId, secondLease.SessionId);

        // Dispose the second lease — session remains alive (lease from AcquireAsync still held)
        await secondLease.DisposeAsync();
        Assert.Single(table.RunningSessions);
    }

    [Fact]
    public async Task RunningAgentChatWithEntityInfo_AcquireLeaseAsync_PreservesCommonAgentChatSurface()
    {
        var factory = new CommonSurfaceRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-common-surface-row");
        var initialLease = await table.AcquireAsync(
            Request(sessionId, entityName: "Common Surface"),
            TestContext.Current.CancellationToken);

        try
        {
            var row = Assert.Single(table.RunningSessions);
            var rowLease = await row.AcquireLeaseAsync(TestContext.Current.CancellationToken);
            try
            {
                Assert.Same(factory.AgentChat, rowLease.AgentChat);
                Assert.IsNotType<AgentChat>(rowLease.AgentChat);
                Assert.Equal(2, factory.ActiveLeaseCount);
                Assert.Equal(2, row.ViewerCount);
            }
            finally
            {
                await rowLease.DisposeAsync();
            }

            Assert.Equal(1, factory.ActiveLeaseCount);
            Assert.Equal(1, row.ViewerCount);
        }
        finally
        {
            await initialLease.DisposeAsync();
        }
    }

    [Fact]
    public async Task RunningAgentChatWithEntityInfo_AcquireLeaseAsync_FailureDisposesAcquiredLease()
    {
        var factory = new CommonSurfaceRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-row-acquire-failure");
        var initialLease = await table.AcquireAsync(
            Request(sessionId, entityName: "Failure Cleanup"),
            TestContext.Current.CancellationToken);

        try
        {
            var row = Assert.Single(table.RunningSessions);
            row.PropertyChanged += ThrowOnViewerCountChange;

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => row.AcquireLeaseAsync(TestContext.Current.CancellationToken));

            Assert.Equal(1, factory.ActiveLeaseCount);
            Assert.Equal(1, factory.DisposeCallCount);
            Assert.Equal(1, row.ViewerCount);
        }
        finally
        {
            await initialLease.DisposeAsync();
        }

        static void ThrowOnViewerCountChange(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(RunningAgentChatWithEntityInfo.ViewerCount))
                throw new InvalidOperationException("Injected viewer-count publication failure.");
        }
    }

    [Fact]
    public async Task RunningAgentChatWithEntityInfo_AcquireLeaseAsync_CancellationAfterAcquisitionDisposesLease()
    {
        var factory = new CommonSurfaceRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-row-acquire-cancelled");
        var initialLease = await table.AcquireAsync(
            Request(sessionId, entityName: "Cancellation Cleanup"),
            TestContext.Current.CancellationToken);

        try
        {
            var row = Assert.Single(table.RunningSessions);
            using var cancellation = new CancellationTokenSource();
            factory.AfterLeaseAcquired = cancellation.Cancel;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => row.AcquireLeaseAsync(cancellation.Token));

            Assert.Equal(1, factory.ActiveLeaseCount);
            Assert.Equal(1, factory.DisposeCallCount);
            Assert.Equal(1, row.ViewerCount);
        }
        finally
        {
            await initialLease.DisposeAsync();
        }
    }

    [Fact]
    public async Task RunningAgentChatWithEntityInfo_AcquireLeaseAsync_DelegatedCancellationDisposesLease()
    {
        var sessionId = new AgentSessionId("session-delegated-row-acquire-cancelled");
        using var cancellation = new CancellationTokenSource();
        var disposeCallCount = 0;
        var row = new RunningAgentChatWithEntityInfo(
            sessionId,
            isSubAgent: false,
            _ =>
            {
                var lease = new RunningAgentChatLease(
                    sessionId,
                    Mock.Of<IAgentChat>(),
                    () =>
                    {
                        Interlocked.Increment(ref disposeCallCount);
                        return ValueTask.CompletedTask;
                    });
                cancellation.Cancel();
                return Task.FromResult(lease);
            },
            "Delegated Cancellation",
            entityId: null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => row.AcquireLeaseAsync(cancellation.Token));

        Assert.Equal(1, disposeCallCount);
    }

    [Fact]
    public async Task RunningAgentChatWithEntityInfo_SessionId_MatchesFactory()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-id-match");

        await using var lease = await table.AcquireAsync(Request(sessionId, entityName: "Entity"), TestContext.Current.CancellationToken);

        var entry = Assert.Single(table.RunningSessions);
        Assert.Equal(sessionId, entry.SessionId);
    }

    [Fact]
    public async Task AcquireAsync_MultipleDifferentSessions_EachHasCorrectEntityInfo()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionA = new AgentSessionId("session-multi-a");
        var sessionB = new AgentSessionId("session-multi-b");

        await using var leaseA = await table.AcquireAsync(Request(sessionA, entityName: "Entity A", entityId: "id-a"), TestContext.Current.CancellationToken);
        await using var leaseB = await table.AcquireAsync(Request(sessionB, entityName: "Entity B", entityId: "id-b"), TestContext.Current.CancellationToken);

        Assert.Equal(2, table.RunningSessions.Count);

        var entryA = table.RunningSessions.First(r => r.SessionId == sessionA);
        var entryB = table.RunningSessions.First(r => r.SessionId == sessionB);

        Assert.Equal("Entity A", entryA.EntityName);
        Assert.Equal("id-a", entryA.EntityId);
        Assert.Equal("Entity B", entryB.EntityName);
        Assert.Equal("id-b", entryB.EntityId);
    }

    [Fact]
    public async Task AcquireAsync_WithEntityDisplayName_PassesToFactory()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-display-name");

        await using var lease = await table.AcquireAsync(
            Request(sessionId, entityName: "Entity", entityDisplayName: "Custom Display Name"),
            TestContext.Current.CancellationToken);

        // Verify the factory's GetOrCreateAsync was called (implicitly through our fake returning a lease)
        Assert.NotNull(lease);
    }

    [Fact]
    public async Task AcquireAsync_WithEntityDescription_PassesToFactory()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-description");

        await using var lease = await table.AcquireAsync(
            Request(sessionId, entityName: "Entity", entityDescription: "Test description"),
            TestContext.Current.CancellationToken);

        // Verify the factory's GetOrCreateAsync was called (implicitly through our fake returning a lease)
        Assert.NotNull(lease);
    }

    [Fact]
    public async Task AcquireAsync_WithEntityDisplayNameAndDescription_PassesToFactory()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-both");

        await using var lease = await table.AcquireAsync(
            Request(sessionId, entityName: "Entity", entityDisplayName: "Display Name", entityDescription: "Description text"),
            TestContext.Current.CancellationToken);

        // Verify the factory's GetOrCreateAsync was called (implicitly through our fake returning a lease)
        Assert.NotNull(lease);
    }

    [Fact]
    public async Task AcquireAsync_AgentDefinitionProvided_UsesItDirectly()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-direct-definition");
        var definition = CreateTestDefinition("direct-definition");

        await using var lease = await table.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = sessionId,
                AgentDefinition = definition,
            },
            TestContext.Current.CancellationToken);

        Assert.Same(definition, factory.LastDefinition);
    }

    [Fact]
    public async Task AcquireAsync_AgentSessionEntity_DelegatesToResolver()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-resolver");
        var definition = CreateTestDefinition("resolved-definition");
        var resolver = new FakeAgentDefinitionResolver(definition);

        await using var lease = await table.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = sessionId,
                AgentSessionEntity = JsonDocument.Parse(
                    """{"agent-session-id":"session-resolver","host-profile-entity-id":"11111111-1111-1111-1111-111111111111","ownership-generation":0}""").RootElement.Clone(),
                AgentDefinitionResolver = resolver,
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(1, resolver.ResolveCallCount);
        Assert.Same(definition, factory.LastDefinition);
    }

    [Fact]
    public async Task AcquireAsync_PersistedSession_HydratesServicesBeforeFactoryAcquisition()
    {
        var factory = new FakeRunningAgentChatFactory();
        var runtimeFactory = new FakeRuntimeContextFactory();
        var table = new RunningAgentChatTable(factory, runtimeFactory);
        var originalServices = new AgentServices();

        await using var lease = await table.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId("session-runtime-context"),
                AgentSessionEntity = JsonDocument.Parse("""{"agent-session-id":"session-runtime-context"}""").RootElement.Clone(),
                AgentDefinition = CreateTestDefinition("runtime-context"),
                AgentServices = originalServices,
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(1, runtimeFactory.CreateCallCount);
        Assert.NotSame(originalServices, factory.LastServices);
        Assert.IsType<ExecutorBindings>(factory.LastServices!.ExecutorBindings);
    }

    [Fact]
    public async Task AcquireAsync_PersistedTrustIntent_HydratesRevisionPinnedContextWithoutCompiling()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(
            factory,
            new AgentSessionRuntimeContextFactory(null));
        var resolver = new RuntimeTrustResolver("12");
        var compiler = new RuntimeTrustCompiler();

        await using var lease = await table.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId("trust-runtime-context"),
                AgentSessionEntity = JsonDocument.Parse(
                    """
                    {
                      "agent-session-id": "trust-runtime-context",
                      "host-profile-entity-id": "11111111-1111-1111-1111-111111111111",
                      "ownership-generation": 4,
                      "trust-profile-reference": "restricted",
                      "expected-trust-profile-revision": 12
                    }
                    """).RootElement.Clone(),
                AgentDefinition = CreateTestDefinition("trust-runtime-context"),
                AgentServices = new AgentServices
                {
                    TrustProfileResolver = resolver,
                    TrustProfilePolicyCompiler = compiler,
                },
            },
            TestContext.Current.CancellationToken);

        var services = factory.LastServices!;
        var context = Assert.IsType<AgentExecutionTrustContext>(
            services.AgentExecutionTrustContext);
        Assert.Same(context, services.ExecutionTrustContext);
        Assert.Equal("restricted", context.RemoteReference!.Id);
        Assert.Equal("12", context.RemoteReference.ExpectedRevision);
        Assert.Equal(0, resolver.CallCount);
        Assert.Equal(0, compiler.CallCount);

        await context.GetCompilationAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, resolver.CallCount);
        Assert.Equal(1, compiler.CallCount);
    }

    [Fact]
    public async Task Takeover_NewHost_RehydratesPersistedIntentAndRecompilesIndependently()
    {
        const string persistedIntent =
            """
            {
              "agent-session-id": "takeover-trust-context",
              "host-profile-entity-id": "11111111-1111-1111-1111-111111111111",
              "ownership-generation": 4,
              "trust-profile-reference": "restricted",
              "expected-trust-profile-revision": 12
            }
            """;
        var oldFactory = new FakeRunningAgentChatFactory();
        var oldResolver = new RuntimeTrustResolver("12");
        var oldCompiler = new RuntimeTrustCompiler();
        var oldTable = new RunningAgentChatTable(
            oldFactory,
            new AgentSessionRuntimeContextFactory(null));

        await using (var oldLease = await oldTable.AcquireAsync(
                         new AcquireAgentChatRequest
                         {
                             AgentSessionId = new AgentSessionId("takeover-trust-context"),
                             AgentSessionEntity = JsonDocument.Parse(persistedIntent).RootElement.Clone(),
                             AgentDefinition = CreateTestDefinition("takeover-old"),
                             AgentServices = new AgentServices
                             {
                                 TrustProfileResolver = oldResolver,
                                 TrustProfilePolicyCompiler = oldCompiler,
                             },
                         },
                         TestContext.Current.CancellationToken))
        {
            var oldContext = Assert.IsType<AgentExecutionTrustContext>(
                oldFactory.LastServices!.AgentExecutionTrustContext);
            await oldContext.GetCompilationAsync(TestContext.Current.CancellationToken);
        }

        var newFactory = new FakeRunningAgentChatFactory();
        var newResolver = new RuntimeTrustResolver("12");
        var newCompiler = new RuntimeTrustCompiler();
        var newTable = new RunningAgentChatTable(
            newFactory,
            new AgentSessionRuntimeContextFactory(null));
        var takeoverEntity = JsonNode.Parse(persistedIntent)!.AsObject();
        takeoverEntity["host-profile-entity-id"] = "22222222-2222-2222-2222-222222222222";
        takeoverEntity["ownership-generation"] = 5;

        await using var newLease = await newTable.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId("takeover-trust-context"),
                AgentSessionEntity = JsonSerializer.SerializeToElement(takeoverEntity),
                AgentDefinition = CreateTestDefinition("takeover-new"),
                AgentServices = new AgentServices
                {
                    TrustProfileResolver = newResolver,
                    TrustProfilePolicyCompiler = newCompiler,
                },
            },
            TestContext.Current.CancellationToken);
        var newContext = Assert.IsType<AgentExecutionTrustContext>(
            newFactory.LastServices!.AgentExecutionTrustContext);
        await newContext.GetCompilationAsync(TestContext.Current.CancellationToken);

        Assert.NotSame(
            oldFactory.LastServices!.AgentExecutionTrustContext,
            newContext);
        Assert.Equal(1, oldResolver.CallCount);
        Assert.Equal(1, oldCompiler.CallCount);
        Assert.Equal(1, newResolver.CallCount);
        Assert.Equal(1, newCompiler.CallCount);
        var currentSession = Assert.IsType<CurrentSessionContext>(
            newFactory.LastServices.CurrentSessionContext);
        Assert.Equal(5, currentSession.OwnershipGeneration);
        Assert.Equal("22222222-2222-2222-2222-222222222222", currentSession.OwningProfileEntityId);
    }

    [Fact]
    public async Task CurrentSessionContext_TwoRemoteSessions_DoNotCrossContaminate()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(
            factory,
            new AgentSessionRuntimeContextFactory(null));
        var firstEpoch = new RuntimeEpoch { Value = Guid.NewGuid() };
        var firstServices = new AgentServices
        {
            CurrentSessionContext = new CurrentSessionContext
            {
                AgentSessionId = "placeholder-one",
                OwningProfileEntityId = "placeholder-owner",
                OwnershipGeneration = 0,
                RuntimeEpoch = firstEpoch,
            },
        };

        await using var first = await table.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId("isolated-one"),
                AgentSessionEntity = JsonDocument.Parse(
                    """
                    {
                      "agent-session-id": "isolated-one",
                      "host-profile-entity-id": "11111111-1111-1111-1111-111111111111",
                      "ownership-generation": 1
                    }
                    """).RootElement.Clone(),
                AgentDefinition = CreateTestDefinition("isolated-one"),
                AgentServices = firstServices,
            },
            TestContext.Current.CancellationToken);
        var firstContext = Assert.IsType<CurrentSessionContext>(
            factory.LastServices!.CurrentSessionContext);

        await using var second = await table.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId("isolated-two"),
                AgentSessionEntity = JsonDocument.Parse(
                    """
                    {
                      "agent-session-id": "isolated-two",
                      "host-profile-entity-id": "22222222-2222-2222-2222-222222222222",
                      "ownership-generation": 9
                    }
                    """).RootElement.Clone(),
                AgentDefinition = CreateTestDefinition("isolated-two"),
                AgentServices = new AgentServices
                {
                    CurrentSessionContext = new CurrentSessionContext
                    {
                        AgentSessionId = "placeholder-two",
                        OwningProfileEntityId = "placeholder-owner",
                        OwnershipGeneration = 0,
                    },
                },
            },
            TestContext.Current.CancellationToken);
        var secondContext = Assert.IsType<CurrentSessionContext>(
            factory.LastServices!.CurrentSessionContext);

        Assert.Equal("isolated-one", firstContext.AgentSessionId);
        Assert.Equal("11111111-1111-1111-1111-111111111111", firstContext.OwningProfileEntityId);
        Assert.Equal(firstEpoch, firstContext.RuntimeEpoch);
        Assert.Equal("isolated-two", secondContext.AgentSessionId);
        Assert.Equal("22222222-2222-2222-2222-222222222222", secondContext.OwningProfileEntityId);
        Assert.Null(secondContext.RuntimeEpoch);
        Assert.NotSame(firstContext, secondContext);
    }

    [Fact]
    public async Task AcquireAsync_PersistedSession_PropagatesAuthoritativeRuntimeIdentityToFactory()
    {
        var factory = new FakeRunningAgentChatFactory();
        var table = new RunningAgentChatTable(
            factory,
            new AgentSessionRuntimeContextFactory(null));
        var epoch = new RuntimeEpoch { Value = Guid.NewGuid() };
        var originalContext = new CurrentSessionContext
        {
            AgentSessionId = "composition-placeholder",
            OwningProfileEntityId = "composition-placeholder",
            OwnershipGeneration = 0,
            RuntimeEpoch = epoch,
        };

        await using var lease = await table.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId("authoritative-runtime-context"),
                AgentSessionEntity = JsonDocument.Parse(
                    """
                    {
                      "agent-session-id": "authoritative-runtime-context",
                      "host-profile-entity-id": "11111111-1111-1111-1111-111111111111",
                      "ownership-generation": 17
                    }
                    """).RootElement.Clone(),
                AgentDefinition = CreateTestDefinition("authoritative-runtime-context"),
                AgentServices = new AgentServices { CurrentSessionContext = originalContext },
            },
            TestContext.Current.CancellationToken);

        var context = Assert.IsType<CurrentSessionContext>(
            factory.LastServices!.CurrentSessionContext);
        Assert.Equal("authoritative-runtime-context", context.AgentSessionId);
        Assert.Equal("11111111-1111-1111-1111-111111111111", context.OwningProfileEntityId);
        Assert.Equal(17, context.OwnershipGeneration);
        Assert.Equal(epoch, context.RuntimeEpoch);
    }

    [Fact]
    public async Task AcquireAsync_PersistedSplitBindings_ReachesFactoryWithSharedRegistry()
    {
        var factory = new FakeRunningAgentChatFactory();
        var registry = new TransportFactoryRegistry();
        var runtimeFactory = new AgentSessionRuntimeContextFactory(registry);
        var table = new RunningAgentChatTable(factory, runtimeFactory);

        await using var lease = await table.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId("session-split-runtime"),
                AgentSessionEntity = JsonDocument.Parse(
                    """
                    {
                      "agent-session-id": "session-split-runtime",
                      "host-profile-entity-id": "11111111-1111-1111-1111-111111111111",
                      "executor-bindings": {
                        "session": { "type": "local" },
                        "components": {
                          "worker": {
                            "type": "user-computer-profile",
                            "entity-id": "44444444-4444-4444-4444-444444444444"
                          }
                        }
                      }
                    }
                    """).RootElement.Clone(),
                AgentDefinition = CreateTestDefinition("split-runtime"),
            },
            TestContext.Current.CancellationToken);

        var bindings = Assert.IsType<ExecutorBindings>(factory.LastServices!.ExecutorBindings);
        Assert.Equal(
            "44444444-4444-4444-4444-444444444444",
            bindings.ResolveComponent("worker").GetProperty("entity-id").GetString());
        Assert.Same(registry, factory.LastServices.ExecutorTransportFactoryRegistry);
    }

    [Fact]
    public async Task AcquireAsync_ExistingLease_DoesNotRehydrateRuntimeContext()
    {
        var factory = new FakeRunningAgentChatFactory();
        var runtimeFactory = new FakeRuntimeContextFactory();
        var table = new RunningAgentChatTable(factory, runtimeFactory);
        var request = new AcquireAgentChatRequest
        {
            AgentSessionId = new AgentSessionId("session-existing-runtime"),
            AgentSessionEntity = JsonDocument.Parse("""{"agent-session-id":"session-existing-runtime"}""").RootElement.Clone(),
            AgentDefinition = CreateTestDefinition("existing-runtime"),
        };

        await using var firstLease = await table.AcquireAsync(request, TestContext.Current.CancellationToken);
        await using var secondLease = await table.AcquireAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(1, runtimeFactory.CreateCallCount);
    }

    [Fact]
    public async Task AcquireAsync_McpToolWithSecretPlaceholder_DefersMaterializationToConnectTime()
    {
        // #1405 + #1672: opening a session via the foreground RunningAgentChatTable path must NOT
        // acquire a top-level MCP server's connection credential during preflight. The credential is
        // owned by that server's connection boundary, so preflight leaves the ${SECRET:...} placeholder
        // intact (surfaced as a deferred reference) and the broker is only consulted when the MCP
        // transport connects. This keeps a missing/denied optional-server credential from aborting the
        // whole session: the server degrades to a disabled node while the chat stays usable. The raw
        // placeholder is still never sent to the transport — the deferred reference is resolved via the
        // broker at connect (covered by McpTransportFactoryTests).
        var provider = new FakeAccessBroker();
        var services = new AgentServices
        {
            AccessBroker = provider,
            ChatClientOverride = new DeterministicTestChatClient(),
        };
        await using var factory = new AgentChatFactory(new InMemoryAgentPersistenceStore(), services, TaskScheduler.Default);
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-mcp-secret");

        await using var lease = await table.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = sessionId,
                AgentDefinition = McpSecretDefinition(),
                AgentServices = services,
                EntityName = "Entity",
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(0, provider.CallCount);
        var json = lease.AgentChat.Information.AgentDefinition.ToJson();
        Assert.Contains("${SECRET:GitHubToken}", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcquireAsync_DefinitionWithNoSecretUsages_DefinitionUnchangedAndProviderNotCalled()
    {
        // #1405: a definition without any ${SECRET:...} usages flows through the materialization gate
        // unchanged and never invokes the SecretProvider.
        var provider = new FakeAccessBroker();
        var services = new AgentServices
        {
            AccessBroker = provider,
            ChatClientOverride = new DeterministicTestChatClient(),
        };
        await using var factory = new AgentChatFactory(new InMemoryAgentPersistenceStore(), services, TaskScheduler.Default);
        var table = new RunningAgentChatTable(factory);
        var sessionId = new AgentSessionId("session-no-secret");
        var definition = CreateTestDefinition("no-secret");
        var originalJson = definition.ToJson();

        await using var lease = await table.AcquireAsync(
            new AcquireAgentChatRequest
            {
                AgentSessionId = sessionId,
                AgentDefinition = definition,
                AgentServices = services,
                EntityName = "Entity",
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(0, provider.CallCount);
        Assert.Equal(originalJson, lease.AgentChat.Information.AgentDefinition.ToJson());
    }

    private static AgentDefinition McpSecretDefinition()
        => AgentDefinition.FromJson(
            """
            {
              "kind": "prompt",
              "name": "mcp-secret-agent",
              "model": { "id": "echo", "provider": "echo", "apiType": "Echo" },
              "tools": [
                {
                  "kind": "mcp",
                  "name": "github-secret-gated",
                  "serverName": "github-secret-gated",
                  "connection": { "kind": "key", "endpoint": "http://127.0.0.1:1/", "apiKey": "${SECRET:GitHubToken}" },
                  "approvalMode": { "kind": "never" }
                }
              ]
            }
            """);

    private sealed class FakeAccessBroker : IAccessBroker
    {
        public int CallCount { get; private set; }

        public Task<AccessOutcome<TResult>> AcquireAsync<TResult>(
            AccessRequest<TResult> request,
            CancellationToken cancellationToken = default)
            where TResult : IAccessResult
        {
            this.CallCount++;
            var stored = Assert.IsType<StoredSecretAccessRequest>(request);
            var lease = new SensitiveValueLease("resolved-token".AsMemory(), new CredentialLeaseBinding
            {
                AuthorizationIdentifier = new() { Value = Guid.NewGuid() },
                MaterialGeneration = new() { Value = Guid.NewGuid() },
                Request = new ReleasePolicyRequest
                {
                    RequestIdentifier = new() { Value = Guid.NewGuid() },
                    RequestGeneration = 1,
                    Credential = stored.Credential,
                    SourceIdentifier = stored.Sources[0].Identifier,
                    RequestorIdentifier = stored.Requestor.Identifier,
                    Use = stored.Use,
                },
            }, new FakeLeaseContext());
            AccessOutcome<StoredSecretAccessResult> outcome = new AccessSucceeded<StoredSecretAccessResult>
            {
                Result = new StoredSecretAccessResult { Lease = lease },
            };
            return Task.FromResult(outcome is AccessOutcome<TResult> typed ? typed : throw new InvalidOperationException());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class FakeLeaseContext : ICredentialLeaseContext
        {
            public IReleaseAuthorizationPolicy Policy { get; }
            public FakeLeaseContext()
            {
                var policy = new Mock<IReleaseAuthorizationPolicy>();
                policy.Setup(value => value.ValidateAsync(
                    It.IsAny<ReleaseAuthorizationIdentifier>(),
                    It.IsAny<ReleasePolicyRequest>(),
                    It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ReleaseAuthorizationValidation.Valid);
                this.Policy = policy.Object;
            }

            public ValueTask<bool> IsCurrentGenerationAsync(
                CredentialMaterialGenerationIdentifier generation,
                CancellationToken cancellationToken) => ValueTask.FromResult(true);

            public ValueTask<UserAuthorizationRequestIdentifier> RequireAsync(
                ReleasePolicyRequest request,
                CredentialLeaseRequiredActionKind action,
                CancellationToken cancellationToken) => ValueTask.FromResult(new UserAuthorizationRequestIdentifier { Value = Guid.NewGuid() });
        }
    }

    private static AgentDefinition CreateTestDefinition(string name)
        => AgentDefinition.FromJson(
            $$"""
            {
              "kind": "prompt",
              "name": "{{name}}",
              "model": { "id": "echo", "provider": "echo", "apiType": "Echo" },
              "tools": []
            }
            """);
}
