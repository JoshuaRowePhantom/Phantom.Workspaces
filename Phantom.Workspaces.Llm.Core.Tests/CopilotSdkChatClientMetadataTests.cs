using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using Phantom.Workspaces.Data.Web.Client;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Web.Server;
using Xunit.Abstractions;
using JsonPayloadAssert = Phantom.Workspaces.Llm.Tests.JsonPayloadAssert;

namespace Phantom.Workspaces.Llm.Core.Tests;

#pragma warning disable GHCP001
public sealed partial class CopilotSdkChatClientTests
{
    private readonly ITestOutputHelper output;

    public CopilotSdkChatClientTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task CopilotSdkChatClient_ObserverCompletesBeforeRouterAttaches_PreservesQueuedFinalChildText(string evidence)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var session = new Infrastructure.FakeCopilotSession();
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(new Infrastructure.FakeCopilotClient(session)));
        var factory = new DeferredLifecycleFactory();
        client.SetSubAgentDependencies(factory, new SubAgentTestFakes.FakeSubAgentTable());
        await InvokeEnsureSessionAsync(client);
        await using var parent = new LifecycleParentTurn(client, session, true);
        try
        {
            await EmitObservedAsync(client, session, LifecycleStart()).WaitAsync(timeout.Token);
            await factory.Entered.Task.WaitAsync(timeout.Token);
            await EmitObservedAsync(client, session, new AssistantMessageDeltaEvent
            {
                Id = Guid.NewGuid(), AgentId = "child", Timestamp = LifecycleTime.AddSeconds(1),
                Data = new() { MessageId = "final", DeltaContent = "queued child final" },
            }).WaitAsync(timeout.Token);
            await EmitObservedAsync(client, session, RetirementTerminal(evidence, 2)).WaitAsync(timeout.Token);
            factory.Continue.TrySetResult();
            await RouterBarrierAsync(client, session, parent.Pending!, 3).WaitAsync(timeout.Token);
            parent.Next();
            var chat = factory.Lease!.LocalAgentChat!;
            var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnHistoryChanged(object? sender, NotifyCollectionChangedEventArgs args)
            {
                if (chat.History.Any(item => item.Contents.OfType<TextContent>()
                        .Any(text => text.Text == "queued child final")))
                    published.TrySetResult();
            }
            ((INotifyCollectionChanged)chat.History).CollectionChanged += OnHistoryChanged;
            try
            {
                OnHistoryChanged(null, new(NotifyCollectionChangedAction.Reset));
                await published.Task.WaitAsync(timeout.Token);
                Assert.True(client.IsInvocationTerminal("call"));
                Assert.Equal(1, factory.Releases);
            }
            finally
            {
                ((INotifyCollectionChanged)chat.History).CollectionChanged -= OnHistoryChanged;
                await chat.DisposeAsync();
            }
        }
        finally { factory.Continue.TrySetResult(); }
    }

    public static IEnumerable<object[]> QueuedChildTerminalCases()
    {
        yield return ["snapshot-only", true, false];
        foreach (var snapshot in new[] { false, true })
        foreach (var evidence in new[] { "completed", "failed", "cancelled", "notification-idle", "notification-completed", "notification-failed" })
        {
            yield return [evidence, snapshot, false];
            if (evidence.StartsWith("notification-", StringComparison.Ordinal)) yield return [evidence, snapshot, true];
        }
    }

    [Theory]
    [InlineData("completed", false, false, false)]
    [InlineData("failed", false, false, false)]
    [InlineData("cancelled", false, false, false)]
    [InlineData("completed", true, false, false)]
    [InlineData("failed", true, false, false)]
    [InlineData("cancelled", true, false, false)]
    [InlineData("completed", false, true, false)]
    [InlineData("failed", false, true, false)]
    [InlineData("cancelled", false, true, false)]
    [InlineData("completed", false, true, true)]
    [InlineData("failed", false, true, true)]
    [InlineData("cancelled", false, true, true)]
    public async Task CopilotSdkChatClient_AmbiguousTerminalBeforeOtherCorrelation_PreservesBothOriginalReceivers(
        string outcome, bool resumed, bool terminalSnapshot, bool omitTerminal)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var session = new Infrastructure.FakeCopilotSession();
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(
            new Infrastructure.FakeCopilotClient(session)));
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        client.SetSubAgentDependencies(factory, table);
        await InvokeEnsureSessionAsync(client);
        var parent = new LifecycleParentTurn(client, session, true);
        try
        {
            foreach (var call in new[] { "call-1", "call-2" })
            {
                var start = LifecycleStart(call);
                start.AgentId = null;
                await EmitObservedAsync(client, session, start).WaitAsync(timeout.Token);
            }
            await RouterBarrierAsync(client, session, parent.Pending!, 0).WaitAsync(timeout.Token);
            parent.Next();
            Assert.Equal(2, factory.CreatedReceivers.Count);
            var first = factory.CreatedReceivers[0];
            var second = factory.CreatedReceivers[1];
            foreach (var agent in new[] { "agent-1", "agent-2" })
                await EmitObservedAsync(client, session, new AssistantUsageEvent
                {
                    Id = Guid.NewGuid(), AgentId = agent, Timestamp = LifecycleTime,
                    Data = new() { Model = "gpt-5" },
                }).WaitAsync(timeout.Token);
            await EmitObservedAsync(client, session, new AssistantMessageEvent
            {
                Id = Guid.NewGuid(), AgentId = "agent-2", Timestamp = LifecycleTime.AddSeconds(1),
                Data = new() { MessageId = "second", Content = "second final" },
            }).WaitAsync(timeout.Token);
            SessionEvent terminal = outcome == "failed"
                ? new SubagentFailedEvent
                {
                    Id = Guid.NewGuid(), AgentId = "agent-2", Timestamp = LifecycleTime.AddSeconds(2),
                    Data = new() { ToolCallId = "", AgentName = "task", AgentDisplayName = "Task", Error = "retained failure" },
                }
                : new SubagentCompletedEvent
                {
                    Id = Guid.NewGuid(), AgentId = "agent-2", Timestamp = LifecycleTime.AddSeconds(2),
                    Data = new() { ToolCallId = "", AgentName = "task", AgentDisplayName = "Task", Cancelled = outcome == "cancelled" },
                };
            if (!omitTerminal)
                await EmitObservedAsync(client, session, terminal).WaitAsync(timeout.Token);
            if (terminalSnapshot)
            {
                var firstTask = LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Running);
                firstTask.Id = "task-1";
                firstTask.ToolCallId = "call-1";
                var secondTask = LifecycleTask(outcome == "failed"
                    ? GitHub.Copilot.Rpc.TaskStatus.Failed : outcome == "cancelled"
                        ? new GitHub.Copilot.Rpc.TaskStatus("cancelled") : GitHub.Copilot.Rpc.TaskStatus.Completed);
                secondTask.Id = "task-2";
                secondTask.ToolCallId = "call-2";
                await SnapshotAsync(client, session, 2, firstTask, secondTask).WaitAsync(timeout.Token);
                await RouterBarrierAsync(client, session, parent.Pending!, 2).WaitAsync(timeout.Token);
                parent.Next();
                Assert.False(first.HasCompletedInvocation);
                Assert.False(second.HasCompletedInvocation);
            }
            if (resumed)
                await EmitObservedAsync(client, session, new AssistantTurnStartEvent
                {
                    Id = Guid.NewGuid(), AgentId = "agent-2", Timestamp = LifecycleTime.AddSeconds(3),
                    Data = new() { TurnId = "resumed" },
                }).WaitAsync(timeout.Token);
            await RouterBarrierAsync(client, session, parent.Pending!, 3).WaitAsync(timeout.Token);
            parent.Next();
            Assert.False(first.HasCompletedInvocation);
            Assert.False(second.HasCompletedInvocation);
            await EmitObservedAsync(client, session, new AssistantMessageEvent
            {
                Id = Guid.NewGuid(), AgentId = "agent-1", Timestamp = LifecycleTime.AddSeconds(4),
                Data = new() { MessageId = "first", Content = "first final", ParentToolCallId = "call-1" },
            }).WaitAsync(timeout.Token);
            await RouterBarrierAsync(client, session, parent.Pending!, 4).WaitAsync(timeout.Token);
            parent.Next();
            Assert.Equal(!resumed, second.HasCompletedInvocation);
            Assert.False(first.HasCompletedInvocation);
            if (resumed)
            {
                Assert.False(client.IsInvocationTerminal("call-2"));
                SessionEvent currentTerminal = outcome == "failed"
                    ? new SubagentFailedEvent
                    {
                        Id = Guid.NewGuid(), AgentId = "agent-2", Timestamp = LifecycleTime.AddSeconds(5),
                        Data = new() { ToolCallId = "call-2", AgentName = "task", AgentDisplayName = "Task", Error = "retained failure" },
                    }
                    : new SubagentCompletedEvent
                    {
                        Id = Guid.NewGuid(), AgentId = "agent-2", Timestamp = LifecycleTime.AddSeconds(5),
                        Data = new() { ToolCallId = "call-2", AgentName = "task", AgentDisplayName = "Task", Cancelled = outcome == "cancelled" },
                    };
                await EmitObservedAsync(client, session, currentTerminal).WaitAsync(timeout.Token);
                await RouterBarrierAsync(client, session, parent.Pending!, 5).WaitAsync(timeout.Token);
                parent.Next();
                Assert.True(second.HasCompletedInvocation);
            }
            Assert.True(client.IsInvocationTerminal("call-2"));
            var firstTerminal = LifecycleFinish("call-1", 5);
            firstTerminal.AgentId = "agent-1";
            foreach (var task in session.Tasks.OfType<TaskInfoAgent>().Where(task => task.ToolCallId == "call-1"))
                task.Status = GitHub.Copilot.Rpc.TaskStatus.Completed;
            await EmitObservedAsync(client, session, firstTerminal).WaitAsync(timeout.Token);
            await RouterBarrierAsync(client, session, parent.Pending!, 6).WaitAsync(timeout.Token);
            parent.Next();
            Assert.True(first.HasCompletedInvocation);
            var secondUpdates = new List<ChatResponseUpdate>();
            async Task DrainSecondAsync()
            {
                await foreach (var update in second.GetStreamingResponseAsync([], cancellationToken: timeout.Token))
                    secondUpdates.Add(update);
            }
            if (outcome == "cancelled")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(DrainSecondAsync);
            else if (outcome == "failed")
                Assert.Contains(omitTerminal ? "Sub-agent task failed." : "retained failure",
                    (await Assert.ThrowsAsync<AgentSubagentFailedException>(DrainSecondAsync)).Message);
            else await DrainSecondAsync();
            Assert.Equal("second final", Assert.Single(
                secondUpdates.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
            Assert.Single(secondUpdates.SelectMany(update => update.Contents).OfType<UsageContent>());
            var firstUpdates = new List<ChatResponseUpdate>();
            await foreach (var update in first.GetStreamingResponseAsync([], cancellationToken: timeout.Token))
                firstUpdates.Add(update);
            Assert.Equal("first final", Assert.Single(
                firstUpdates.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
            Assert.Single(firstUpdates.SelectMany(update => update.Contents).OfType<UsageContent>());
            Assert.Equal(2, factory.CreateCalls.Count);
            Assert.Equal(2, table.AddedChats.Count);
        }
        finally
        {
            try { await parent.DisposeAsync(); }
            finally { foreach (var chat in table.AddedChats) await chat.DisposeAsync(); }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopilotSdkChatClient_QueuedFinalBeforeRuntimeAlias_PrecedesTerminalEof(bool cancelled)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var session = new Infrastructure.FakeCopilotSession();
        var subscribers = new List<Action<SessionEvent>>();
        session.OnSubscribe = subscribers.Add;
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(
            new Infrastructure.FakeCopilotClient(session)));
        var factory = new DeferredLifecycleFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        client.SetSubAgentDependencies(factory, table);
        await InvokeEnsureSessionAsync(client);
        factory.Continue.TrySetResult();
        var receiver = factory.Receiver;
        AgentChat? chat = null;
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new LifecycleParentTurn(client, session, true);
        void OnHistoryChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (chat?.History.Any(item => item.Contents.OfType<TextContent>()
                    .Any(text => text.Text == "original owner's final")) == true)
                published.TrySetResult();
        }
        try
        {
            var start = LifecycleStart();
            start.AgentId = null;
            await EmitObservedAsync(client, session, start).WaitAsync(timeout.Token);
            await RouterBarrierAsync(client, session, parent.Pending!, 0).WaitAsync(timeout.Token);
            parent.Next();
            chat = factory.Lease!.LocalAgentChat!;
            ((INotifyCollectionChanged)chat.History).CollectionChanged += OnHistoryChanged;
            Assert.Equal(2, subscribers.Count);
            var final = new AssistantMessageEvent
            {
                Id = Guid.NewGuid(), AgentId = "late-runtime-alias", Timestamp = LifecycleTime.AddSeconds(1),
                Data = new() { MessageId = "final", Content = "original owner's final", ParentToolCallId = "call" },
            };
            var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnObserved(Guid id) { if (id == final.Id) observed.TrySetResult(); }
            client.StateEventProcessed += OnObserved;
            try
            {
                // Let the state subscriber run before the routing subscriber for this event.
                subscribers[0](final);
                await observed.Task.WaitAsync(timeout.Token);
            }
            finally { client.StateEventProcessed -= OnObserved; }
            session.Tasks = [LifecycleTask(cancelled
                ? new GitHub.Copilot.Rpc.TaskStatus("cancelled") : GitHub.Copilot.Rpc.TaskStatus.Completed)];
            await SnapshotAsync(client, session, 2, session.Tasks.ToArray()).WaitAsync(timeout.Token);
            await RouterBarrierAsync(client, session, parent.Pending!, 3).WaitAsync(timeout.Token);
            parent.Next();
            Assert.False(receiver.HasCompletedInvocation);
            subscribers[1](final);
            await RouterBarrierAsync(client, session, parent.Pending!, 4).WaitAsync(timeout.Token);
            parent.Next();
            await published.Task.WaitAsync(timeout.Token);
            Assert.True(receiver.HasCompletedInvocation);
            Assert.Same(chat, table.AddedChats[0]);
            Assert.True(client.IsInvocationTerminal("call"));
            Assert.Equal(cancelled ? AgentChatCompletionState.Failed : AgentChatCompletionState.Succeeded,
                chat.CompletionState);
        }
        finally
        {
            factory.Continue.TrySetResult();
            if (chat is not null)
                ((INotifyCollectionChanged)chat.History).CollectionChanged -= OnHistoryChanged;
            try { await parent.DisposeAsync(); }
            finally { if (chat is not null) await chat.DisposeAsync(); }
        }
    }

    [Theory]
    [MemberData(nameof(QueuedChildTerminalCases))]
    public async Task CopilotSdkChatClient_QueuedExistingChildContent_PrecedesTerminalEof(
        string evidence, bool terminalSnapshot, bool emptyNotification)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var session = new Infrastructure.FakeCopilotSession();
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(new Infrastructure.FakeCopilotClient(session)));
        var factory = new DeferredLifecycleFactory();
        client.SetSubAgentDependencies(factory, new SubAgentTestFakes.FakeSubAgentTable());
        await InvokeEnsureSessionAsync(client);
        var receiver = new CopilotSubAgentChatClient();
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = CopilotSubAgentIdentity.Create("child", "call").Value, AgentDefinition = LifecycleDefinition(),
            ConfiguredStore = new InMemoryAgentPersistenceStore(), ClientOverride = receiver,
            ForegroundScheduler = new LifecycleInlineScheduler(),
        });
        var child = new SubAgent(new AgentSessionId(chat.AgentSessionId), chat, null);
        client.RegisterRestoredSubAgent(child);
        await SnapshotAsync(client, session, 0, LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Running)).WaitAsync(timeout.Token);
        await EmitObservedAsync(client, session, LifecycleStart()).WaitAsync(timeout.Token);
        var parent = new LifecycleParentTurn(client, session, true);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnHistoryChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (chat.History.Any(item => item.Contents.OfType<TextContent>().Any(text => text.Text == "existing child final")))
                published.TrySetResult();
        }
        ((INotifyCollectionChanged)chat.History).CollectionChanged += OnHistoryChanged;
        try
        {
            var blocking = LifecycleStart("blocking-call");
            blocking.AgentId = "blocking-child";
            await EmitObservedAsync(client, session, blocking).WaitAsync(timeout.Token);
            await factory.Entered.Task.WaitAsync(timeout.Token);
            await EmitObservedAsync(client, session, new AssistantMessageDeltaEvent
            {
                Id = Guid.NewGuid(), AgentId = "child", Timestamp = LifecycleTime.AddSeconds(1),
                Data = new() { MessageId = "final", DeltaContent = "existing child final" },
            }).WaitAsync(timeout.Token);
            if (terminalSnapshot)
                await SnapshotAsync(client, session, 2, LifecycleTask(GitHub.Copilot.Rpc.TaskStatus.Completed)).WaitAsync(timeout.Token);
            session.Tasks = [LifecycleTask(evidence is "failed" or "notification-failed"
                ? GitHub.Copilot.Rpc.TaskStatus.Failed : evidence == "notification-idle"
                    ? GitHub.Copilot.Rpc.TaskStatus.Idle : GitHub.Copilot.Rpc.TaskStatus.Completed)];
            if (evidence != "snapshot-only")
            {
                var terminal = RetirementTerminal(evidence, 3);
                if (emptyNotification && terminal is SystemNotificationEvent notification) notification.Data.Content = "";
                await EmitObservedAsync(client, session, terminal).WaitAsync(timeout.Token);
            }
            Assert.False(ReceiverExecution(receiver).Closed);
            factory.Continue.TrySetResult();
            await RouterBarrierAsync(client, session, parent.Pending!, 4).WaitAsync(timeout.Token);
            parent.Next();
            await published.Task.WaitAsync(timeout.Token);
            Assert.True(ReceiverExecution(receiver).Closed);
            Assert.Same(chat, child.AgentChat);
            Assert.True(client.IsInvocationTerminal("call"));
            Assert.Equal(evidence is "failed" or "cancelled" or "notification-failed"
                ? AgentChatCompletionState.Failed : AgentChatCompletionState.Succeeded, ((IRunningSubAgent)child).CompletionState);
        }
        finally
        {
            factory.Continue.TrySetResult();
            ((INotifyCollectionChanged)chat.History).CollectionChanged -= OnHistoryChanged;
            try { await parent.DisposeAsync(); }
            finally { if (factory.Lease?.LocalAgentChat is { } blockingChat) await blockingChat.DisposeAsync(); }
        }
    }

    [Fact]
    public async Task CopilotSdkChatClient_HeldMetadataFromOldEpoch_CannotRetireResumedInvocation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var session = new Infrastructure.FakeCopilotSession();
        var sdk = new Infrastructure.FakeCopilotClient(session);
        await using var lease = AgentAccessTestBroker.CreateLease("metadata-test-credential");
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", lease, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        var child = new SubAgent(CopilotSubAgentIdentity.Create("child", "call"), null);
        client.RegisterRestoredSubAgent(child);
        await EmitObservedAsync(client, session, LifecycleStart()).WaitAsync(timeout.Token);
        await EmitObservedAsync(client, session, LifecycleFinish()).WaitAsync(timeout.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        sdk.ListLiveSessionStatesHandler = async _ =>
        {
            if (Interlocked.Increment(ref calls) != 1)
                return [new() { SessionId = "child", Status = AgentRegistryLiveTargetEntryStatus.Working, StatusRevision = 10 }];
            entered.TrySetResult();
            await release.Task;
            return [new() { SessionId = "child", Status = AgentRegistryLiveTargetEntryStatus.Done, StatusRevision = 9 }];
        };
        void OnApplied(IReadOnlyList<AgentRegistryLiveTargetEntry> entries)
        {
            if (entries.Any(entry => entry.StatusRevision == 9)) applied.TrySetResult();
        }
        client.LiveSessionSnapshotApplied += OnApplied;
        try
        {
            var invalidation = EmitObservedAsync(client, session, new SessionBackgroundTasksChangedEvent
            {
                Id = Guid.NewGuid(), Timestamp = LifecycleTime.AddSeconds(2), Data = new(),
            });
            await entered.Task.WaitAsync(timeout.Token);
            await invalidation.WaitAsync(timeout.Token);
            await EmitObservedAsync(client, session, LifecycleStart(epoch: 3)).WaitAsync(timeout.Token);
            Assert.Equal(AgentChatCompletionState.Running, ((IRunningSubAgent)child).CompletionState);
            release.TrySetResult();
            await applied.Task.WaitAsync(timeout.Token);
            Assert.Equal(AgentChatCompletionState.Running, ((IRunningSubAgent)child).CompletionState);
            Assert.False(client.IsInvocationTerminal("call"));
        }
        finally
        {
            release.TrySetResult();
            client.LiveSessionSnapshotApplied -= OnApplied;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopilotSdkChatClient_MetadataBurst_CoalescesAndJoinsBeforeNativeDisposal(bool failDispose)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var session = new Infrastructure.FakeCopilotSession();
        var sdk = new Infrastructure.FakeCopilotClient(session);
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var followUpEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var followUpRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        sdk.ListLiveSessionStatesHandler = async ct =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }
            else
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                followUpEntered.TrySetResult();
                await followUpRelease.Task;
            }
            return [];
        };
        try
        {
            var first = EmitObservedAsync(client, session, new SessionBackgroundTasksChangedEvent
            {
                Id = Guid.NewGuid(), Data = new(),
            });
            await entered.Task.WaitAsync(timeout.Token);
            await first.WaitAsync(timeout.Token);
            for (var index = 0; index < 128; index++)
                await EmitObservedAsync(client, session, new SessionBackgroundTasksChangedEvent
                {
                    Id = Guid.NewGuid(), Data = new(),
                }).WaitAsync(timeout.Token);
            Assert.Equal(1, Volatile.Read(ref calls));
            release.TrySetResult();
            await followUpEntered.Task.WaitAsync(timeout.Token);
            Assert.Equal(2, Volatile.Read(ref calls));
            var failure = new IOException("native disposal identity");
            sdk.DisposeHandler = () =>
            {
                Assert.True(followUpRelease.Task.IsCompletedSuccessfully);
                return failDispose ? ValueTask.FromException(failure) : ValueTask.CompletedTask;
            };
            var disposal = client.DisposeAsync().AsTask();
            await cancelled.Task.WaitAsync(timeout.Token);
            Assert.False(disposal.IsCompleted);
            Assert.Equal(0, sdk.DisposeAsyncCallCount);
            followUpRelease.TrySetResult();
            if (failDispose)
                Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => disposal.WaitAsync(timeout.Token)));
            else
                await disposal.WaitAsync(timeout.Token);
            Assert.Equal(1, sdk.DisposeAsyncCallCount);
        }
        finally
        {
            release.TrySetResult();
            followUpRelease.TrySetResult();
        }
    }

    [Fact]
    public async Task CopilotSdkChatClient_MetadataFailure_FaultsPendingLifecycleAcknowledgmentWithOriginalError()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var session = new Infrastructure.FakeCopilotSession();
        var sdk = new Infrastructure.FakeCopilotClient(session);
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var barriers = (Dictionary<Guid, TaskCompletionSource>)typeof(CopilotSdkChatClient)
            .GetField("terminalObservationBarriers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        barriers.Add(Guid.NewGuid(), pending);
        var failure = new IOException("authoritative metadata failure");
        sdk.ListLiveSessionStatesHandler = _ => Task.FromException<IReadOnlyList<AgentRegistryLiveTargetEntry>>(failure);
        session.Emit(new SessionBackgroundTasksChangedEvent { Id = Guid.NewGuid(), Data = new() });
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => pending.Task.WaitAsync(timeout.Token)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task CopilotSdkChatClient_HeldHostMetadata_ConsumedParentTurnsPreserveBothChildGenerations(
        bool credentialBound,
        bool finalOnlyChildren)
    {
        var foreground = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
        return Task.Factory.StartNew(
            () => VerifyConsumedParentTurnsPreserveBothChildGenerationsAsync(credentialBound, finalOnlyChildren, foreground),
            CancellationToken.None, TaskCreationOptions.DenyChildAttach, foreground).Unwrap();
    }

    private async Task VerifyConsumedParentTurnsPreserveBothChildGenerationsAsync(
        bool credentialBound,
        bool finalOnlyChildren,
        TaskScheduler foreground)
    {
        Assert.Same(foreground, TaskScheduler.Current);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var session = new Infrastructure.FakeCopilotSession();
        var sdk = new Infrastructure.FakeCopilotClient(session);
        await using var lease = AgentAccessTestBroker.CreateLease("metadata-test-credential");
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", credentialBound ? lease : null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        client.SetSubAgentDependencies(factory, new SubAgentTestFakes.FakeSubAgentTable());
        await InvokeEnsureSessionAsync(client);
        var backingStore = new InMemoryAgentPersistenceStore();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IAgentPersistenceStore>(backingStore);
        await using var application = builder.Build();
        application.MapAgentPersistenceEndpoints();
        await application.StartAsync(timeout.Token);
        using var storageClient = application.GetTestServer().CreateClient();
        var stores = new[] { new WebAgentPersistenceStore(storageClient), new WebAgentPersistenceStore(storageClient) };
        var receivers = new[] { new CopilotSubAgentChatClient(), new CopilotSubAgentChatClient() };
        var chats = new List<AgentChat>();
        var childIdentities = new List<AgentSessionId>();
        var generationRunIds = new List<string[]>();
        var previousChannels = new object?[2];
        var previousPersistedMessages = new JsonElement?[2];
        var metadataEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var metadataRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ChatResponseUpdate[]>? parent = null;
        Exception? primaryFailure = null;
        try
        {
            for (var index = 0; index < 2; index++)
            {
                var identity = CopilotSubAgentIdentity.Create($"child-{index}", $"call-{index}");
                childIdentities.Add(identity);
                var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
                {
                    AgentSessionId = identity.Value,
                    AgentDefinition = LifecycleDefinition(),
                    ConfiguredStore = stores[index],
                    ClientOverride = receivers[index],
                    ForegroundScheduler = foreground,
                });
                Assert.Equal(identity.Value, chat.AgentSessionId);
                chats.Add(chat);
                client.RegisterRestoredSubAgent(new SubAgent(identity, chat, null));
            }

            sdk.ListLiveSessionStatesHandler = async _ =>
            {
                metadataEntered.TrySetResult();
                await metadataRelease.Task;
                return [];
            };

            for (var generation = 0; generation < 2; generation++)
            {
                var epoch = generation * 10;
                var prefix = $"parent-{generation}-begin|";
                var suffix = $"parent-{generation}-final";
                var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                session.EnqueueEvent(new AssistantMessageDeltaEvent
                {
                    Id = Guid.NewGuid(), Timestamp = LifecycleTime.AddSeconds(epoch),
                    Data = new() { MessageId = $"parent-{generation}", DeltaContent = prefix },
                });
                parent = ConsumeParentAsync(prefix, consumed);
                // This gate is reached by the real stream consumer, after subscription, SendAsync,
                // adapter translation and routing; an observer acknowledgment cannot satisfy it.
                await WaitForConsumedParentPrefixAsync(consumed.Task, parent, timeout.Token);
                Assert.False(parent.IsCompleted);

                var childTurns = new Task[2];
                var channels = new System.Threading.Channels.Channel<ChatResponseUpdate>[2];
                var runIds = new string[2];
                for (var index = 0; index < 2; index++)
                {
                    await EmitObservedAsync(client, session, new SubagentStartedEvent
                    {
                        Id = Guid.NewGuid(), AgentId = $"child-{index}", Timestamp = LifecycleTime.AddSeconds(epoch + 1),
                        Data = new() { ToolCallId = $"call-{index}", AgentName = "task", AgentDisplayName = "Task", AgentDescription = "test" },
                    }).WaitAsync(timeout.Token);
                    await WaitForRunningItemCountAsync(chats[index], 1, timeout.Token);
                    var runId = Assert.Single(chats[index].RunningItems).AssistantRunId;
                    Assert.False(string.IsNullOrEmpty(runId));
                    Assert.DoesNotContain(runId, generationRunIds.SelectMany(ids => ids));
                    if (index > 0) Assert.NotEqual(runIds[0], runId);
                    runIds[index] = runId!;
                    // Observe the hosted consumer's real completion, not the earlier lifecycle
                    // projection. No private routing/receiver methods drive this test.
                    childTurns[index] = ((TaskCompletionSource)typeof(AgentChat)
                        .GetField("activeTurnCompletion", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(chats[index])!).Task;
                    var execution = ReceiverExecution(receivers[index]);
                    Assert.False(execution.Closed);
                    channels[index] = (System.Threading.Channels.Channel<ChatResponseUpdate>)execution.Channel;
                    if (generation > 0) Assert.NotSame(previousChannels[index], execution.Channel);
                    previousChannels[index] = execution.Channel;
                }
                generationRunIds.Add(runIds);

                await EmitObservedAsync(client, session, new SessionBackgroundTasksChangedEvent
                {
                    Id = Guid.NewGuid(), Timestamp = LifecycleTime.AddSeconds(epoch + 1), Data = new(),
                }).WaitAsync(timeout.Token);
                await metadataEntered.Task.WaitAsync(timeout.Token);

                // Interleave distinct child payloads. Final-only envelopes have no delta twin;
                // root output uses the SDK's supported delta path.
                for (var part = 0; part < 2; part++)
                for (var index = 0; index < 2; index++)
                {
                    var text = $"child-{index}-generation-{generation}-part-{part}|";
                    SessionEvent content = finalOnlyChildren ? new AssistantMessageEvent
                    {
                        Id = Guid.NewGuid(), AgentId = $"child-{index}", Timestamp = LifecycleTime.AddSeconds(epoch + 2 + part),
                        Data = new() { MessageId = $"child-{index}-{generation}-{part}", Content = text },
                    } : new AssistantMessageDeltaEvent
                    {
                        Id = Guid.NewGuid(), AgentId = $"child-{index}", Timestamp = LifecycleTime.AddSeconds(epoch + 2 + part),
                        Data = new() { MessageId = $"child-{index}-{generation}", DeltaContent = text },
                    };
                    await EmitObservedAsync(client, session, content).WaitAsync(timeout.Token);
                }

                for (var index = 1; index >= 0; index--)
                    await EmitObservedAsync(client, session, new SubagentCompletedEvent
                    {
                        Id = Guid.NewGuid(), AgentId = $"child-{index}", Timestamp = LifecycleTime.AddSeconds(epoch + 4),
                        Data = new() { ToolCallId = $"call-{index}", AgentName = "task", AgentDisplayName = "Task" },
                    }).WaitAsync(timeout.Token);
                await EmitObservedAsync(client, session, new AssistantMessageDeltaEvent
                {
                    Id = Guid.NewGuid(), Timestamp = LifecycleTime.AddSeconds(epoch + 5),
                    Data = new() { MessageId = $"parent-{generation}", DeltaContent = suffix },
                }).WaitAsync(timeout.Token);
                await EmitObservedAsync(client, session, new SessionIdleEvent
                {
                    Id = Guid.NewGuid(), Timestamp = LifecycleTime.AddSeconds(epoch + 6), Data = new(),
                }).WaitAsync(timeout.Token);

                var parentOutput = await parent.WaitAsync(timeout.Token);
                Assert.Equal(prefix + suffix, string.Concat(parentOutput.SelectMany(update => update.Contents).OfType<TextContent>().Select(text => text.Text)));
                Assert.Equal(ChatFinishReason.Stop, Assert.Single(parentOutput, update => update.FinishReason is not null).FinishReason);
                Assert.DoesNotContain(parentOutput.SelectMany(update => update.Contents), content => content is ErrorContent);
                Assert.Equal(1, session.SubscriberCount);
                for (var index = 0; index < 2; index++)
                {
                    await channels[index].Reader.Completion.WaitAsync(timeout.Token);
                    await childTurns[index].WaitAsync(timeout.Token);
                    Assert.True(ReceiverExecution(receivers[index]).Closed);
                    Assert.Equal(AgentChatCompletionState.Succeeded, chats[index].CompletionState);
                    Assert.Empty(chats[index].RunningItems);
                    Assert.DoesNotContain(chats[index].History.SelectMany(item => item.Contents), content => content is ErrorContent);
                    Assert.Equal(
                        string.Concat(Enumerable.Range(0, generation + 1).SelectMany(value => Enumerable.Range(0, 2)
                            .Select(part => $"child-{index}-generation-{value}-part-{part}|"))),
                        string.Concat(chats[index].History.SelectMany(item => item.Contents).OfType<TextContent>().Select(text => text.Text)));
                    Assert.True(client.IsInvocationTerminal($"call-{index}"));
                    await chats[index].WaitForLifecyclePersistenceAsync().WaitAsync(timeout.Token);
                    Assert.Equal("completed",
                        (await stores[index].RestoreAsync(new() { AgentSessionId = chats[index].AgentSessionId }))!.Value.SubAgentLifecycleState);

                    // Hosted turn completion joins the middleware's awaited EOF-tail StoreAsync;
                    // the HTTP store returns only after the endpoint acknowledges the backing write.
                    var identity = childIdentities[index].Value;
                    Assert.Equal(identity, chats[index].AgentSessionId);
                    Assert.True(CopilotSubAgentIdentity.TryRead(identity, out var agentId, out var toolCallId));
                    Assert.Equal($"child-{index}", agentId);
                    Assert.Equal($"call-{index}", toolCallId);
                    Assert.NotEqual(childIdentities[1 - index].Value, identity);
                    var persistedAgent = await backingStore.RestoreAsync(
                        new() { AgentSessionId = identity }, timeout.Token);
                    Assert.NotNull(persistedAgent);
                    Assert.Equal(identity, persistedAgent.Value.AgentSessionId);
                    Assert.Equal("completed", persistedAgent.Value.SubAgentLifecycleState);
                    var expectedMetadata = SnapshotPersistedMetadata(persistedAgent.Value);
                    var persistedBeforeReload = await backingStore.ReadMessagesAsync(
                        new() { AgentSessionId = identity }, timeout.Token);
                    Assert.Equal(generation + 1, persistedBeforeReload.Length);
                    Assert.Equal(generation + 1, chats[index].History.Count);
                    var expectedMessages = JsonSerializer.SerializeToElement(persistedBeforeReload, AIJsonUtilities.DefaultOptions);
                    if (previousPersistedMessages[index] is { } previousMessages)
                    {
                        for (var previousGeneration = 0; previousGeneration < previousMessages.GetArrayLength(); previousGeneration++)
                            JsonPayloadAssert.Equal(previousMessages[previousGeneration].GetRawText(), expectedMessages[previousGeneration]);
                    }

                    // No live chat, history or receiver is passed to the real restoration factory.
                    // A fresh HTTP client also forces a new production deserialization boundary.
                    using var reloadClient = application.GetTestServer().CreateClient();
                    await using var reloaded = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
                    {
                        AgentSessionId = identity,
                        AgentDefinition = null,
                        ConfiguredStore = new WebAgentPersistenceStore(reloadClient),
                        ClientOverride = new NoOpHostedAgentChatClient(),
                        ForegroundScheduler = foreground,
                        CancellationToken = timeout.Token,
                    });
                    // Creation restores history, but does not join the newly started hosted loop.
                    var reloadProcess = reloaded.ProcessTaskForTesting;
                    Assert.NotSame(Task.CompletedTask, reloadProcess);
                    await reloadProcess.WaitAsync(timeout.Token);
                    await reloaded.WaitForLifecyclePersistenceAsync().WaitAsync(timeout.Token);
                    Assert.Same(foreground, TaskScheduler.Current);
                    Assert.True(reloadProcess.IsCompletedSuccessfully);
                    Assert.Same(reloadProcess, reloaded.ProcessTaskForTesting);
                    Assert.NotSame(chats[index], reloaded);
                    Assert.NotSame(chats[index].History, reloaded.History);
                    Assert.Equal(identity, reloaded.AgentSessionId);
                    Assert.Equal(AgentChatCompletionState.Succeeded, reloaded.CompletionState);
                    Assert.Equal(generation + 1, reloaded.History.Count);
                    Assert.Empty(reloaded.RunningItems);

                    // Read again after hosted EOF and write acknowledgement: cached pre-reload
                    // payloads cannot detect an empty or duplicate response appended on reload.
                    var persistedAgentAfterReload = await backingStore.RestoreAsync(
                        new() { AgentSessionId = identity }, timeout.Token);
                    Assert.NotNull(persistedAgentAfterReload);
                    var actualMetadata = SnapshotPersistedMetadata(persistedAgentAfterReload.Value);
                    Assert.Equal(expectedMetadata, actualMetadata);
                    var persisted = await backingStore.ReadMessagesAsync(
                        new() { AgentSessionId = identity }, timeout.Token);
                    Assert.Equal(generation + 1, persisted.Length);
                    JsonPayloadAssert.Equal(
                        expectedMessages.GetRawText(),
                        JsonSerializer.SerializeToElement(persisted, AIJsonUtilities.DefaultOptions));
                    previousPersistedMessages[index] = expectedMessages;
                    Assert.Null(await stores[index].RestoreAsync(
                        new() { AgentSessionId = $"unallocated-child-{index}-generation-{generation}" }, timeout.Token));
                    Assert.Empty(await stores[index].ReadMessagesAsync(
                        new() { AgentSessionId = $"unallocated-child-{index}-generation-{generation}" }, timeout.Token));

                    for (var previousGeneration = 0; previousGeneration <= generation; previousGeneration++)
                    {
                        var expectedJson = $$$"""
                            [{"$type":"text",
                              "text":"child-{{{index}}}-generation-{{{previousGeneration}}}-part-0|child-{{{index}}}-generation-{{{previousGeneration}}}-part-1|",
                              "additionalProperties":{"copilot.sdk.parent_tool_call_id":"child-{{{index}}}"}}]
                            """;
                        var message = persisted[previousGeneration];
                        var liveItem = chats[index].History[previousGeneration];
                        var reloadedItem = reloaded.History[previousGeneration];
                        Assert.Equal(ChatRole.Assistant, message.Role);
                        Assert.Null(message.AuthorName);
                        Assert.Null(message.MessageId);
                        Assert.NotNull(message.CreatedAt);
                        Assert.IsType<TextContent>(Assert.Single(message.Contents));
                        Assert.IsType<TextContent>(Assert.Single(liveItem.Contents));
                        Assert.IsType<TextContent>(Assert.Single(reloadedItem.Contents));
                        Assert.Equal(2, message.AdditionalProperties!.Count);
                        var expectedOrigin = new AgentDocumentOrigin(
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                            false,
                            null,
                            Environment.MachineName);
                        Assert.Equal(expectedOrigin, AgentDocumentOrigin.Read(message));
                        Assert.Equal(expectedOrigin, liveItem.DocumentOrigin);
                        Assert.Equal(expectedOrigin, reloadedItem.DocumentOrigin);
                        Assert.Equal(generationRunIds[previousGeneration][index],
                            message.AdditionalProperties![StreamingPersistenceMiddleware.AssistantRunIdProperty]?.ToString());
                        Assert.Equal(ChatRole.Assistant, liveItem.Role);
                        Assert.Equal(ChatRole.Assistant, reloadedItem.Role);
                        Assert.Equal(generationRunIds[previousGeneration][index], liveItem.AssistantRunId);
                        Assert.Equal(generationRunIds[previousGeneration][index], reloadedItem.AssistantRunId);
                        Assert.Equal(message.CreatedAt, reloadedItem.Timestamp);
                        Assert.NotSame(liveItem, reloadedItem);
                        Assert.NotSame(message.Contents[0], liveItem.Contents[0]);
                        Assert.NotSame(message.Contents[0], reloadedItem.Contents[0]);
                        Assert.NotSame(liveItem.Contents[0], reloadedItem.Contents[0]);
                        JsonPayloadAssert.Equal(expectedJson,
                            JsonSerializer.SerializeToElement(message.Contents, AIJsonUtilities.DefaultOptions));
                        JsonPayloadAssert.Equal(expectedJson,
                            JsonSerializer.SerializeToElement(liveItem.Contents, AIJsonUtilities.DefaultOptions));
                        JsonPayloadAssert.Equal(expectedJson,
                            JsonSerializer.SerializeToElement(reloadedItem.Contents, AIJsonUtilities.DefaultOptions));
                    }
                    this.output.WriteLine("STORAGE-COVERAGE " + JsonSerializer.Serialize(new
                    {
                        credentialBound,
                        finalOnlyChildren,
                        generation,
                        child = index,
                        AgentSessionId = identity,
                        Barrier = "parent-complete; child-EOF; hosted-turn-complete; lifecycle-write-acknowledged; actual-reload-ProcessTaskForTesting-joined; reload-lifecycle-write-acknowledged; backing-metadata-and-messages-reread",
                        ReloadProcessCompletedSuccessfully = reloadProcess.IsCompletedSuccessfully,
                        SerializedForeground = TaskScheduler.Current == foreground,
                        StoragePath = "WebAgentPersistenceStore -> MapAgentPersistenceEndpoints -> InMemoryAgentPersistenceStore",
                        BackendLimit = "in-memory HTTP persistence API/payload/fresh-instance boundary; NOT disk/database/process-restart durability",
                        ReloadPath = "AgentChat.CreateAsync -> RestoreAsync + ReadMessagesAsync via fresh WebAgentPersistenceStore",
                        PersistedLifecycle = persistedAgent.Value.SubAgentLifecycleState,
                        PersistedBeforeReload = expectedMessages,
                        Persisted = persisted,
                        PersistedAgentBeforeReload = MetadataEvidence(expectedMetadata),
                        PersistedAgentAfterReload = MetadataEvidence(actualMetadata),
                        ReloadRunningItemCount = reloaded.RunningItems.Count,
                        Reloaded = reloaded.History.ToArray(),
                    }, AIJsonUtilities.DefaultOptions));
                }
                Assert.False(metadataRelease.Task.IsCompleted);
                Assert.Empty(factory.CreateCalls);
            }
        }
        catch (Exception error)
        {
            primaryFailure = error;
            throw;
        }
        finally
        {
            metadataRelease.TrySetResult();
            var cleanupFailures = new List<Exception>();
            try
            {
                if (parent is not null)
                {
                    if (!parent.IsCompleted)
                        session.Emit(new SessionIdleEvent { Id = Guid.NewGuid(), Data = new() });
                    await parent;
                }
            }
            catch (Exception error) { cleanupFailures.Add(error); }
            foreach (var chat in chats)
            {
                try { await chat.DisposeAsync(); }
                catch (Exception error) { cleanupFailures.Add(error); }
            }
            if (cleanupFailures.Count > 0)
            {
                if (primaryFailure is null) ExceptionDispatchInfo.Capture(cleanupFailures[0]).Throw();
                primaryFailure.Data["CleanupFailures"] = new AggregateException(cleanupFailures);
            }
        }

        async Task<ChatResponseUpdate[]> ConsumeParentAsync(string prefix, TaskCompletionSource consumed)
        {
            var output = new List<ChatResponseUpdate>();
            await foreach (var update in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, prefix)], cancellationToken: timeout.Token))
            {
                output.Add(update);
                if (update.Contents.OfType<TextContent>().Any(text => text.Text == prefix))
                    consumed.TrySetResult();
            }
            return output.ToArray();
        }
    }

    private sealed record PersistedBsonSnapshot(string BsonBase64, string CanonicalExtendedJson);

        private sealed record PersistedMetadataSnapshot(
            string AgentSessionId,
            PersistedBsonSnapshot? AgentSessionJson,
            PersistedBsonSnapshot? AgentDefinitionJson,
            string? CopilotSdkSessionId,
            DateTime? LastUpdatedUtc,
            string? SubAgentLifecycleState);

        private static PersistedMetadataSnapshot SnapshotPersistedMetadata(PersistedAgent agent) => new(
            agent.AgentSessionId,
            SnapshotDocument(agent.AgentSessionJson),
            SnapshotDocument(agent.AgentDefinitionJson),
            agent.CopilotSdkSessionId,
            agent.LastUpdatedUtc,
            agent.SubAgentLifecycleState);

        private static PersistedBsonSnapshot? SnapshotDocument(BsonDocument? document) => document is null
            ? null
            // BSON bytes retain ordered/duplicate fields and exact BSON types; immutable strings
            // freeze the oracle before reload can mutate a document owned by the backing store.
            : new(Convert.ToBase64String(document.ToBson()),
                document.ToJson(new JsonWriterSettings { OutputMode = JsonOutputMode.CanonicalExtendedJson }));

    private static JsonElement MetadataEvidence(PersistedMetadataSnapshot snapshot) =>
            JsonSerializer.SerializeToElement(snapshot);

        [Fact]
        public void CopilotSdkChatClient_PersistedMetadataOracle_PreservesCompleteBsonShape()
        {
            Assert.Equal(
                typeof(PersistedAgent).GetProperties().Select(property => property.Name).Order(),
                typeof(PersistedMetadataSnapshot).GetProperties().Select(property => property.Name).Order());
            var document = new BsonDocument
            {
                AllowDuplicateNames = true,
            };
            document.Add("nested", new BsonDocument
            {
                { "null", BsonNull.Value },
                { "empty", new BsonDocument() },
                { "encoded", "{\"value\":true}" },
                { "boolean", true },
                { "array", new BsonArray { new BsonInt32(1), new BsonInt64(1), new BsonDouble(1), new BsonDecimal128(1), BsonNull.Value } },
            });
            document.Add("duplicate", "first");
            document.Add("duplicate", "second");
            var original = new PersistedAgent
            {
                AgentSessionId = "synthetic-child",
                AgentSessionJson = document,
                AgentDefinitionJson = new BsonDocument(),
                CopilotSdkSessionId = "synthetic-sdk",
                LastUpdatedUtc = new DateTime(2026, 11, 19, 0, 0, 0, DateTimeKind.Utc),
                SubAgentLifecycleState = "completed",
            };
            var frozen = SnapshotPersistedMetadata(original);
            Assert.Equal(frozen, SnapshotPersistedMetadata(original with
            {
                AgentSessionJson = (BsonDocument)document.DeepClone(),
                AgentDefinitionJson = new BsonDocument(),
            }));
            foreach (var changed in new[]
            {
                original with { AgentSessionId = "other-child" },
                original with { AgentSessionJson = null },
                original with { AgentSessionJson = new BsonDocument() },
                original with { AgentDefinitionJson = null },
                original with { AgentDefinitionJson = new BsonDocument("field", BsonNull.Value) },
                original with { CopilotSdkSessionId = null },
                original with { CopilotSdkSessionId = "" },
                original with { LastUpdatedUtc = null },
                original with { LastUpdatedUtc = original.LastUpdatedUtc.Value.AddTicks(1) },
                original with { SubAgentLifecycleState = null },
                original with { SubAgentLifecycleState = "" },
            })
                Assert.NotEqual(frozen, SnapshotPersistedMetadata(changed));

            void RejectDocumentMutation(Action<BsonDocument> mutate)
            {
                var changed = (BsonDocument)document.DeepClone();
                mutate(changed);
                Assert.NotEqual(frozen, SnapshotPersistedMetadata(original with { AgentSessionJson = changed }));
            }

            RejectDocumentMutation(changed => changed["nested"].AsBsonDocument.Remove("null"));
            RejectDocumentMutation(changed => changed["nested"]["null"] = new BsonDocument());
            RejectDocumentMutation(changed => changed["nested"]["empty"] = BsonNull.Value);
            RejectDocumentMutation(changed => changed["nested"]["encoded"] = new BsonDocument("value", true));
            RejectDocumentMutation(changed => changed["nested"]["boolean"] = "true");
            RejectDocumentMutation(changed => changed["nested"]["array"].AsBsonArray[0] = new BsonInt64(1));
            RejectDocumentMutation(changed => changed["nested"]["array"].AsBsonArray[1] = new BsonInt32(1));
            RejectDocumentMutation(changed => changed["nested"]["array"].AsBsonArray[2] = new BsonDecimal128(1));
            RejectDocumentMutation(changed => changed["nested"]["array"].AsBsonArray[0] = new BsonInt32(2));
            RejectDocumentMutation(changed => changed["nested"]["array"] = new BsonArray());
            RejectDocumentMutation(changed => changed["nested"]["array"].AsBsonArray.RemoveAt(0));
            RejectDocumentMutation(changed => changed["nested"]["array"].AsBsonArray.Add(new BsonInt32(1)));
            RejectDocumentMutation(changed => changed["nested"]["array"] = new BsonArray(
                changed["nested"]["array"].AsBsonArray.AsEnumerable().Reverse()));
            RejectDocumentMutation(changed => changed.RemoveAt(1));
            RejectDocumentMutation(changed => changed.Add("duplicate", "second"));
            RejectDocumentMutation(changed =>
            {
                var first = changed.GetElement(0);
                changed.RemoveAt(0);
                changed.Add(first);
            });
            document["nested"]["boolean"] = false;
            Assert.NotEqual(frozen, SnapshotPersistedMetadata(original));
            using var frozenJson = JsonDocument.Parse(frozen.AgentSessionJson!.CanonicalExtendedJson);
            Assert.True(frozenJson.RootElement.GetProperty("nested").GetProperty("boolean").GetBoolean());
        }

        [Fact]
        public void CopilotSdkChatClient_StorageCoverageFormatting_PreservesMetadataAndPayloadInventory()
        {
            var agent = new PersistedAgent
            {
                AgentSessionId = "synthetic-child",
                AgentSessionJson = new BsonDocument("nested", new BsonDocument("value", BsonNull.Value)),
                AgentDefinitionJson = new BsonDocument(),
                CopilotSdkSessionId = null,
                LastUpdatedUtc = null,
                SubAgentLifecycleState = "completed",
            };
            var snapshot = SnapshotPersistedMetadata(agent);
            var messages = new ChatMessage[]
            {
                new(ChatRole.Assistant, [new TextContent("synthetic-first"), new TextContent("synthetic-first")]),
            };
            // Use the same explicit projection as STORAGE-COVERAGE, preserving nullable metadata
            // even though the outer AI wire options omit null properties.
            var serialized = JsonSerializer.Serialize(new
            {
                PersistedAgentAfterReload = MetadataEvidence(snapshot),
                Persisted = messages,
            }, AIJsonUtilities.DefaultOptions);
            using var parsed = JsonDocument.Parse(serialized);
            Assert.Equal(2, parsed.RootElement.EnumerateObject().Count());
            Assert.Equal(
                new[] { "persistedAgentAfterReload", "persisted" },
                parsed.RootElement.EnumerateObject().Select(property => property.Name));
            var metadata = parsed.RootElement.GetProperty("persistedAgentAfterReload");
            Assert.Equal(JsonValueKind.Object, metadata.ValueKind);
            Assert.Equal(JsonValueKind.Array, parsed.RootElement.GetProperty("persisted").ValueKind);
            Assert.Equal(6, metadata.EnumerateObject().Count());
            Assert.Equal(JsonValueKind.Null, metadata.GetProperty(nameof(PersistedAgent.CopilotSdkSessionId)).ValueKind);
            Assert.Equal(JsonValueKind.Null, metadata.GetProperty(nameof(PersistedAgent.LastUpdatedUtc)).ValueKind);
            Assert.Equal(snapshot, metadata.Deserialize<PersistedMetadataSnapshot>());
            Assert.Equal(Convert.ToBase64String(agent.AgentSessionJson.ToBson()),
                metadata.GetProperty(nameof(PersistedAgent.AgentSessionJson)).GetProperty(nameof(PersistedBsonSnapshot.BsonBase64)).GetString());
            Assert.Equal(Convert.ToBase64String(agent.AgentDefinitionJson.ToBson()),
                metadata.GetProperty(nameof(PersistedAgent.AgentDefinitionJson)).GetProperty(nameof(PersistedBsonSnapshot.BsonBase64)).GetString());
            JsonPayloadAssert.Equal("""
                [{"role":"assistant","contents":[
                    {"$type":"text","text":"synthetic-first"},
                    {"$type":"text","text":"synthetic-first"}]}]
                """, parsed.RootElement.GetProperty("persisted"));
        }

    private static async Task WaitForConsumedParentPrefixAsync(Task consumed, Task parent, CancellationToken token)
    {
        await Task.WhenAny(consumed, parent).WaitAsync(token);
        if (parent.IsCompleted)
        {
            await parent;
            if (!consumed.IsCompletedSuccessfully)
                throw new InvalidOperationException("Parent completed without consuming its prefix.");
        }
        await consumed.WaitAsync(token);
    }

    [Fact]
    public async Task CopilotSdkChatClient_ParentConsumptionStartupFails_SurfacesOriginalFailure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var session = new Infrastructure.FakeCopilotSession();
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(new Infrastructure.FakeCopilotClient(session)));
        await InvokeEnsureSessionAsync(client);
        var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = ConsumeAsync();
        var failure = await Assert.ThrowsAsync<ArgumentNullException>(
            () => WaitForConsumedParentPrefixAsync(consumed.Task, parent, timeout.Token));
        Assert.Equal("factory", failure.ParamName);
        Assert.Same(failure, await Assert.ThrowsAsync<ArgumentNullException>(() => parent));
        Assert.False(consumed.Task.IsCompleted);
        Assert.Equal(0, session.SendAsyncCallCount);

        async Task ConsumeAsync()
        {
            await foreach (var update in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "prefix")], cancellationToken: timeout.Token))
            {
                if (update.Contents.OfType<TextContent>().Any(text => text.Text == "prefix"))
                    consumed.TrySetResult();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopilotSdkChatClient_HeldHostMetadata_DoesNotBlockTwoChildFinalsAndOrderedAcknowledgments(bool credentialBound)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var session = new Infrastructure.FakeCopilotSession();
        var sdk = new Infrastructure.FakeCopilotClient(session);
        await using var lease = AgentAccessTestBroker.CreateLease("metadata-test-credential");
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", credentialBound ? lease : null, null);
        client.SetCopilotClientFactoryForTest(new Infrastructure.FakeCopilotClientFactory(sdk));
        await InvokeEnsureSessionAsync(client);
        var stores = new[] { new InMemoryAgentPersistenceStore(), new InMemoryAgentPersistenceStore() };
        var chats = new List<AgentChat>();
        var metadataEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var metadataRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? invalidationObserved = null;
        try
        {
            for (var index = 0; index < 2; index++)
            {
                var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
                {
                    AgentDefinition = LifecycleDefinition(), ConfiguredStore = stores[index],
                    ClientOverride = new CopilotSubAgentChatClient(), ForegroundScheduler = new LifecycleInlineScheduler(),
                });
                chats.Add(chat);
                var child = new SubAgent(new AgentSessionId(chat.AgentSessionId), chat, null);
                typeof(CopilotSdkChatClient).GetMethod("RegisterSubAgent", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(client, [$"child-{index}", $"call-{index}", child]);
                await EmitObservedAsync(client, session, new SubagentStartedEvent
                {
                    Id = Guid.NewGuid(), AgentId = $"child-{index}", Timestamp = LifecycleTime,
                    Data = new() { ToolCallId = $"call-{index}", AgentName = "task", AgentDisplayName = "Task", AgentDescription = "test" },
                }).WaitAsync(timeout.Token);
            }

            sdk.ListLiveSessionStatesHandler = async _ =>
            {
                metadataEntered.TrySetResult();
                await metadataRelease.Task;
                return [];
            };
            invalidationObserved = EmitObservedAsync(client, session, new SessionBackgroundTasksChangedEvent
            {
                Id = Guid.NewGuid(), Timestamp = LifecycleTime.AddSeconds(1), Data = new(),
            });
            await metadataEntered.Task.WaitAsync(timeout.Token);
            await invalidationObserved.WaitAsync(timeout.Token);

            for (var index = 0; index < 2; index++)
            {
                var chat = chats[index];
                var final = $"child-{index}-final";
                var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var completed = WaitForCompletionStateAsync(chat, AgentChatCompletionState.Succeeded, timeout.Token);
                ((INotifyCollectionChanged)chat.History).CollectionChanged += (_, _) =>
                {
                    if (chat.History.Any(item => item.Contents.OfType<TextContent>().Any(text => text.Text == final)))
                        published.TrySetResult();
                };
                await EmitObservedAsync(client, session, new AssistantMessageDeltaEvent
                {
                    Id = Guid.NewGuid(), AgentId = $"child-{index}", Timestamp = LifecycleTime.AddSeconds(2),
                    Data = new() { MessageId = $"message-{index}", DeltaContent = final },
                }).WaitAsync(timeout.Token);
                await EmitObservedAsync(client, session, new SubagentCompletedEvent
                {
                    Id = Guid.NewGuid(), AgentId = $"child-{index}", Timestamp = LifecycleTime.AddSeconds(3),
                    Data = new() { ToolCallId = $"call-{index}", AgentName = "task", AgentDisplayName = "Task" },
                }).WaitAsync(timeout.Token);
                await published.Task.WaitAsync(timeout.Token);
                await completed;
                await chat.WaitForLifecyclePersistenceAsync().WaitAsync(timeout.Token);
                Assert.True(client.IsInvocationTerminal($"call-{index}"));
                Assert.Equal("completed",
                    (await stores[index].RestoreAsync(new() { AgentSessionId = chat.AgentSessionId }))!.Value.SubAgentLifecycleState);
            }
            await EmitObservedAsync(client, session, new AssistantMessageDeltaEvent
            {
                Id = Guid.NewGuid(), Timestamp = LifecycleTime.AddSeconds(4),
                Data = new() { MessageId = "parent-final", DeltaContent = "parent-final" },
            }).WaitAsync(timeout.Token);
            await EmitObservedAsync(client, session, new SessionIdleEvent
            {
                Id = Guid.NewGuid(), Timestamp = LifecycleTime.AddSeconds(5), Data = new(),
            }).WaitAsync(timeout.Token);
            Assert.False(metadataRelease.Task.IsCompleted);
        }
        finally
        {
            metadataRelease.TrySetResult();
            if (invalidationObserved is not null) await invalidationObserved.WaitAsync(TimeSpan.FromSeconds(30));
            foreach (var chat in chats) await chat.DisposeAsync();
        }
    }
}
