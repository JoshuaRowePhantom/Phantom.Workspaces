using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AgentSchema;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Xunit;

namespace Phantom.Workspaces.Llm.Core.Tests;

/// <summary>
/// Tests for <see cref="CopilotSubAgentRouter"/> in isolation over pre-recorded
/// <see cref="ChatResponseUpdate"/> streams (issue #808 / #866 / #1109 / #1110). All tests exercise
/// the unified factory path — the registry path was removed in issue #1109.
/// </summary>
public sealed class CopilotSubAgentRouterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopilotSubAgentRouter_CanonicalLifecycleOwnsReceiver_DelayedStartAndResultCannotReopenOrOverwrite(bool cancelled)
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        SubAgent? child = null;
        var router = new CopilotSubAgentRouter(Channel.CreateUnbounded<ChatResponseUpdate>().Writer, factory, table,
            registerChild: (_, _, value) => child = value, resolveChild: _ => child,
            canonicalLifecycle: true);
        await router.RouteAsync(LifecycleStart("child", "first"));
        var chat = Assert.Single(table.AddedChats);
        var receiver = factory.CreatedReceiver!;
        receiver.Fail(new OperationCanceledException());
        chat.SetCompletionState(AgentChatCompletionState.Failed);
        await router.RouteAsync(LifecycleCompleted("child"));
        await router.RouteAsync(LifecycleStart("child", "second"));
        Assert.Equal(AgentChatCompletionState.Failed, chat.CompletionState);
        Assert.True(receiver.BeginInvocation());
        chat.SetCompletionState(AgentChatCompletionState.Running);
        await router.RouteAsync(LifecycleResult("child", cancelled ? """{"event":"cancelled"}""" : """{"event":"completed"}"""));
        Assert.Equal(AgentChatCompletionState.Running, chat.CompletionState);
        Assert.False(receiver.BeginInvocation());
    }

    [Theory]
    [InlineData("child")]
    [InlineData("")]
    public async Task CopilotSubAgentRouter_RetiredNotificationReceiver_IsNotInterruptedAgainOrReplaced(string agentId)
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        var (router, _) = CreateRouter(factory, table);
        await router.RouteAsync(LifecycleStart(agentId, "call"));
        var child = Assert.Single(table.AddedChats);
        var receiver = factory.CreatedReceiver!;
        receiver.Complete();
        await router.RetireChildAsync(child);
        await router.RetireChildAsync(child);
        Assert.True(receiver.BeginInvocation());
        child.SetCompletionState(AgentChatCompletionState.Running);
        await router.RouteAsync(LifecycleStart("other", "other-call"));
        var other = factory.CreatedReceiver!;
        await router.TerminalizeRemainingChildrenAsync(new OperationCanceledException());
        Assert.Equal(AgentChatCompletionState.Running, child.CompletionState);
        Assert.False(receiver.BeginInvocation());
        Assert.True(other.BeginInvocation());
        Assert.Equal(2, table.AddedChats.Count);
    }

    [Fact]
    public async Task CopilotSubAgentRouter_TerminalWaitsForCanonicalObserver_RejectsStaleEpoch()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new CopilotSubAgentRouter(Channel.CreateUnbounded<ChatResponseUpdate>().Writer, factory, table,
            canFinishInvocation: _ =>
            {
                entered.TrySetResult();
                return new ValueTask<bool>(decision.Task);
            });
        await router.RouteAsync(LifecycleStart("child", "call"));
        var chat = Assert.Single(table.AddedChats);
        var terminal = router.RouteAsync(LifecycleCompleted("child"));
        await entered.Task;
        Assert.False(terminal.IsCompleted);
        Assert.Equal(AgentChatCompletionState.Running, chat.CompletionState);
        decision.SetResult(false);
        await terminal;
        Assert.Equal(AgentChatCompletionState.Running, chat.CompletionState);
        Assert.False(factory.CreatedReceiver!.BeginInvocation());
        await router.TerminalizeRemainingChildrenAsync(new OperationCanceledException());
    }

    private static (CopilotSubAgentRouter router, Channel<ChatResponseUpdate> channel)
        CreateRouter(
            SubAgentTestFakes.FakeRunningAgentChatFactory? factory = null,
            SubAgentTestFakes.FakeSubAgentTable? table = null)
    {
        var channel = Channel.CreateUnbounded<ChatResponseUpdate>();
        var router = new CopilotSubAgentRouter(
            channel.Writer,
            factory ?? new SubAgentTestFakes.FakeRunningAgentChatFactory(),
            table ?? new SubAgentTestFakes.FakeSubAgentTable());
        return (router, channel);
    }

    private static async Task<List<ChatResponseUpdate>> DrainAsync(Channel<ChatResponseUpdate> channel)
    {
        channel.Writer.Complete();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in channel.Reader.ReadAllAsync())
        {
            updates.Add(update);
        }

        return updates;
    }

    private static async Task<List<ChatResponseUpdate>> DrainReceiverAsync(CopilotSubAgentChatClient receiver)
    {
        receiver.Complete();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in receiver.GetStreamingResponseAsync([]))
            updates.Add(u);
        return updates;
    }

    // ─── pre-recorded update builders ───────────────────────────────────────────

    private static ChatResponseUpdate RootText(string text) =>
        new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] };

    private static ChatResponseUpdate SubAgentText(string agentId, string text)
    {
        var content = new TextContent(text)
        {
            AdditionalProperties = new()
            {
                [CopilotSdkStreamAdapter.ParentToolCallIdPropertyName] = agentId,
            },
        };
        return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [content] };
    }

    private static ChatResponseUpdate RootToolStart(string callId, string toolName = "my_tool") =>
        new()
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent(callId, toolName, new Dictionary<string, object?>())],
        };

    private static ChatResponseUpdate BackgroundTaskStart(string callId, string name) =>
        new()
        {
            Role = ChatRole.Assistant,
            Contents =
            [
                new FunctionCallContent(
                    callId,
                    "task",
                    new Dictionary<string, object?>
                    {
                        ["mode"] = JsonDocument.Parse("\"background\"").RootElement.Clone(),
                        ["name"] = JsonDocument.Parse(JsonSerializer.Serialize(name)).RootElement.Clone(),
                    }),
            ],
        };

    private static ChatResponseUpdate SubAgentFinal(string agentId, string toolCallId, string text)
    {
        var content = new TextContent(text)
        {
            AdditionalProperties = new()
            {
                [CopilotSdkStreamAdapter.ParentToolCallIdPropertyName] = agentId,
                [CopilotSdkStreamAdapter.SourceToolCallIdPropertyName] = toolCallId,
            },
        };
        return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [content] };
    }

    private static ChatResponseUpdate LifecycleStart(
        string agentId,
        string parentToolCallId,
        string displayName = "Sub Agent",
        string description = "desc",
        string? agentName = null)
    {
        var call = new FunctionCallContent(
            agentId,
            CopilotSdkStreamAdapter.SubAgentStartLifecycleName,
            new Dictionary<string, object?>
            {
                [CopilotSdkStreamAdapter.ParentToolCallIdArgumentName] = parentToolCallId,
                [CopilotSdkStreamAdapter.DisplayNameArgumentName] = displayName,
                [CopilotSdkStreamAdapter.DescriptionArgumentName] = description,
                [CopilotSdkStreamAdapter.AgentNameArgumentName] = agentName,
            })
        {
            AdditionalProperties = new()
            {
                [CopilotSdkStreamAdapter.ContentTypePropertyName] = CopilotSdkStreamAdapter.SubAgentLifecycleContentType,
            },
        };
        return new ChatResponseUpdate { Contents = [call] };
    }

    private static ChatResponseUpdate LifecycleResult(string agentId, string json)
    {
        var result = new FunctionResultContent(agentId, json)
        {
            AdditionalProperties = new()
            {
                [CopilotSdkStreamAdapter.ContentTypePropertyName] = CopilotSdkStreamAdapter.SubAgentLifecycleContentType,
            },
        };
        return new ChatResponseUpdate { Contents = [result] };
    }

    private static ChatResponseUpdate LifecycleCompleted(string agentId) =>
        LifecycleResult(agentId, """{"event":"completed"}""");

    private static ChatResponseUpdate LifecycleFailed(string agentId, string error = "boom") =>
        LifecycleResult(agentId, $$"""{"event":"failed","error":"{{error}}"}""");

    // ─── tests ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CopilotSubAgentRouter_TerminalInvocationThenNewInvocation_PreservesHistoryAndReactivatesChat()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        SubAgent? existing = null;
        var channel = Channel.CreateUnbounded<ChatResponseUpdate>();
        var router = new CopilotSubAgentRouter(channel.Writer, factory, table,
            registerChild: (_, _, child) => existing = child,
            resolveChild: _ => existing);

        await router.RouteAsync(LifecycleStart("child", "old-call"));
        var chat = Assert.Single(table.AddedChats);
        await router.RouteAsync(LifecycleCompleted("child"));
        Assert.Equal(AgentChatCompletionState.Succeeded, chat.CompletionState);
        await router.RouteAsync(RootToolStart("new-call", "task"));
        await router.RouteAsync(LifecycleStart("child", "new-call"));
        Assert.Single(table.AddedChats);
        Assert.Same(chat, existing!.AgentChat);
        Assert.Equal(AgentChatCompletionState.Running, chat.CompletionState);
        var updates = await DrainReceiverAsync(factory.CreatedReceiver!);
        Assert.Contains(updates, update => update.Role == ChatRole.User
            && update.Contents.OfType<FunctionCallContent>().Any(call => call.CallId == "new-call"));
    }

    [Fact]
    public async Task CopilotSubAgentRouter_WriteAgentFollowUpAfterIdle_ReactivatesExistingChatAndPreservesHistory()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        SubAgent? existing = null;
        var router = new CopilotSubAgentRouter(Channel.CreateUnbounded<ChatResponseUpdate>().Writer,
            factory, table, registerChild: (_, _, child) => existing = child,
            resolveTaskChild: _ => existing);
        await router.RouteAsync(LifecycleStart("child", "call"));
        var chat = existing!.AgentChat!;
        await router.RouteAsync(LifecycleCompleted("child"));
        Assert.Equal(AgentChatCompletionState.Succeeded, chat.CompletionState);
        await ApplyAndWaitAsync("running", AgentChatCompletionState.Running);
        await ApplyAndWaitAsync("idle", AgentChatCompletionState.Succeeded);
        Assert.Equal(AgentChatCompletionState.Succeeded, chat.CompletionState);
        await ApplyAndWaitAsync("running", AgentChatCompletionState.Running);
        Assert.Same(chat, Assert.Single(table.AddedChats));
        await ApplyAndWaitAsync("completed", AgentChatCompletionState.Succeeded);
        Assert.Equal(AgentChatCompletionState.Succeeded, chat.CompletionState);

        async Task ApplyAndWaitAsync(string state, AgentChatCompletionState expected)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler handler = (_, _) =>
            {
                if (chat.CompletionState == expected) changed.TrySetResult();
            };
            chat.CompletionStateChanged += handler;
            try
            {
                router.ApplyTaskState("call", state);
                await changed.Task;
            }

            finally
            {
                chat.CompletionStateChanged -= handler;
            }
        }
    }

    [Fact]
    public async Task CopilotSubAgentRouter_WriteAgentOutputWithoutStarted_RoutesToExistingChild()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        SubAgent? existing = null;
        var router = new CopilotSubAgentRouter(Channel.CreateUnbounded<ChatResponseUpdate>().Writer,
            factory, table, registerChild: (_, _, child) => existing = child, resolveChild: _ => existing);
        await router.RouteAsync(LifecycleStart("child", "call"));
        await router.RouteAsync(LifecycleCompleted("child"));
        await router.RouteAsync(SubAgentText("child", "follow-up reply"));
        var output = await DrainReceiverAsync(factory.CreatedReceiver!);
        Assert.Contains(output, update => update.Contents.OfType<TextContent>()
            .Any(content => content.Text == "follow-up reply"));
        Assert.Single(table.AddedChats);
    }

    [Fact]
    public async Task RouteAsync_RootUpdate_PushedToRootChannel()
    {
        var (router, channel) = CreateRouter();

        await router.RouteAsync(RootText("hello"));

        var updates = await DrainAsync(channel);
        var update = Assert.Single(updates);
        Assert.Equal("hello", ((TextContent)update.Contents.Single()).Text);
    }

    [Fact]
    public async Task RouteAsync_SubAgentUpdate_PushedToChildReceiver_NeverParent()
    {
        // Fix #1110 inverse-face: sub-agent-tagged updates route to the child receiver only.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, channel) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart("agent-1", "call-1"));
        await router.RouteAsync(SubAgentText("agent-1", "child text"));

        Assert.Empty(await DrainAsync(channel));
        var updates = await DrainReceiverAsync(factory.CreatedReceiver!);
        Assert.Contains(updates, u => u.Text == "child text");
    }

    [Fact]
    public async Task RouteAsync_LifecycleStart_CallsFactoryWithSubAgentDefinition()
    {
        // Fix #1109: sub-agent construction goes through the mandatory factory (no registry path).
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart("agent-1", "call-7", displayName: "Researcher"));

        var call = Assert.Single(factory.CreateCalls);
        Assert.Contains("github-copilot-subagent", call.Definition.ToJson());
    }

    [Fact]
    public async Task RouteAsync_DuplicateSdkLifecycle_CreatesSubAgentOnlyOnce()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        var (router, _) = CreateRouter(factory, table);

        await router.RouteAsync(LifecycleStart("agent-1", "call-1", agentName: "sub-one"));
        await router.RouteAsync(LifecycleStart("agent-1", "call-1", agentName: "sub-one"));
        await router.RouteAsync(SubAgentText("agent-1", "child output"));

        Assert.Single(factory.CreateCalls);
        Assert.Single(table.AddedChats);
        var updates = await DrainReceiverAsync(factory.CreatedReceiver!);
        Assert.Contains(updates, update => update.Text == "child output");
    }

    [Fact]
    public async Task RouteAsync_BackgroundTasks_CreateSlotsWithoutSdkLifecycleEvents()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        var (router, _) = CreateRouter(factory, table);

        await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
        await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));

        Assert.Equal(2, factory.CreateCalls.Count);
        Assert.Equal(2, table.AddedChats.Count);
    }

    [Fact]
    public async Task RouteAsync_ReverseOrderChildOutput_CorrelatesBySourceToolCallId()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
        var receiverOne = factory.CreatedReceivers[^1];
        await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
        var receiverTwo = factory.CreatedReceivers[^1];

        await router.RouteAsync(SubAgentFinal("agent-2", "call-2", "second"));
        await router.RouteAsync(SubAgentFinal("agent-1", "call-1", "first"));

        var updatesOne = await DrainReceiverAsync(receiverOne);
        var updatesTwo = await DrainReceiverAsync(receiverTwo);
        Assert.Contains(updatesOne, update => update.Text == "first");
        Assert.DoesNotContain(updatesOne, update => update.Text == "second");
        Assert.Contains(updatesTwo, update => update.Text == "second");
        Assert.DoesNotContain(updatesTwo, update => update.Text == "first");
    }

    [Theory]
    [InlineData("final")]
    [InlineData("start")]
    [InlineData("completion")]
    public async Task RouteAsync_UncorrelatedUsageBeforeReverseFinals_PreservesBothOriginalChildOwners(string correlation)
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        var root = Channel.CreateUnbounded<ChatResponseUpdate>();
        var byCall = new Dictionary<string, SubAgent>();
        var byAgent = new Dictionary<string, SubAgent>();
        var router = new CopilotSubAgentRouter(root.Writer, factory, table,
            registerChild: (agent, call, child) =>
            {
                if (call is not null) byCall[call] = child;
                if (agent.Length != 0) byAgent[agent] = child;
            },
            resolveChild: agent => byAgent.GetValueOrDefault(agent),
            resolveTaskChild: call => byCall.GetValueOrDefault(call));
        await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
        var firstChat = table.AddedChats[0];
        var first = factory.CreatedReceivers[0];
        await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
        var secondChat = table.AddedChats[1];
        var second = factory.CreatedReceivers[1];
        foreach (var id in new[] { "agent-2", "agent-1" })
            await router.RouteAsync(new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new UsageContent(new UsageDetails())
                {
                    AdditionalProperties = new()
                    {
                        [CopilotSdkStreamAdapter.ParentToolCallIdPropertyName] = id,
                    },
                }],
            });
        if (correlation == "start")
        {
            await router.RouteAsync(LifecycleStart("agent-2", "call-2"));
            await router.RouteAsync(LifecycleStart("agent-1", "call-1"));
        }
        foreach (var (agent, call, text) in new[]
        {
            ("agent-2", "call-2", "SUB-TWO-FINAL: hello world 2"),
            ("agent-1", "call-1", "SUB-ONE-FINAL: hello world 1"),
        })
        {
            await router.RouteAsync(correlation == "completion"
                ? SubAgentText(agent, text) : SubAgentFinal(agent, call, text));
            var completed = LifecycleCompleted(agent);
            completed.Contents[0].AdditionalProperties![
                CopilotSdkStreamAdapter.InvocationToolCallIdPropertyName] = call;
            await router.RouteAsync(completed);
        }

        var firstUpdates = await DrainReceiverAsync(first);
        var secondUpdates = await DrainReceiverAsync(second);
        Assert.Equal("SUB-ONE-FINAL: hello world 1", Assert.Single(
            firstUpdates.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
        Assert.Equal("SUB-TWO-FINAL: hello world 2", Assert.Single(
            secondUpdates.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
        Assert.Equal(2, factory.CreateCalls.Count);
        Assert.Same(firstChat, table.AddedChats[0]);
        Assert.Same(secondChat, table.AddedChats[1]);
        Assert.Same(firstChat, byAgent["agent-1"].AgentChat);
        Assert.Same(secondChat, byAgent["agent-2"].AgentChat);
        Assert.DoesNotContain(await DrainAsync(root), update => update.Contents.OfType<TextContent>().Any());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RouteAsync_ExplicitUnboundSpawn_DoesNotAdoptADifferentRemainingChild(bool previouslyUncorrelated)
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);
        try
        {
            await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
            await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
            var second = factory.CreatedReceivers[1];
            if (previouslyUncorrelated)
                await router.RouteAsync(SubAgentText("unrelated", "not yet correlated"));
            await router.RouteAsync(SubAgentFinal("unrelated", "different-call", "not sub-two"));
            await router.RouteAsync(SubAgentFinal("agent-1", "call-1", "first"));
            var unrelatedTerminal = LifecycleCompleted("never-seen");
            unrelatedTerminal.Contents[0].AdditionalProperties![
                CopilotSdkStreamAdapter.InvocationToolCallIdPropertyName] = "different-call";
            await router.RouteAsync(unrelatedTerminal);
            Assert.False(second.HasCompletedInvocation);
            await router.RouteAsync(SubAgentText("unrelated", "still not sub-two"));
            await router.RouteAsync(LifecycleCompleted("unrelated"));
            Assert.False(second.HasCompletedInvocation);
            await router.RouteAsync(SubAgentFinal("agent-2", "call-2", "second"));
            await router.RouteAsync(LifecycleCompleted("agent-2"));
            Assert.True(second.HasCompletedInvocation);
            Assert.Equal("second", Assert.Single(
                (await DrainReceiverAsync(second)).SelectMany(update => update.Contents).OfType<TextContent>()).Text);
            Assert.Equal(2, factory.CreateCalls.Count);
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Fact]
    public async Task RouteAsync_KnownAliasForTheSolePendingOwner_RemovesThatPendingSpawnBeforeTheNextChild()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var root = Channel.CreateUnbounded<ChatResponseUpdate>();
        SubAgent? known = null;
        var published = false;
        var router = new CopilotSubAgentRouter(root.Writer, factory, new SubAgentTestFakes.FakeSubAgentTable(),
            registerChild: (_, call, child) => { if (call == "call-2") known = child; },
            resolveChild: agent => agent == "alias" && published ? known : null);
        try
        {
            await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
            await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
            var second = factory.CreatedReceivers[1];
            await router.RouteAsync(SubAgentText("alias", "buffered second"));
            published = true;
            await router.RouteAsync(SubAgentFinal("agent-1", "call-1", "first final"));
            await router.RouteAsync(SubAgentText("alias", "second final"));
            await router.RouteAsync(LifecycleCompleted("alias"));
            Assert.True(second.HasCompletedInvocation);
            await router.RouteAsync(BackgroundTaskStart("call-3", "sub-three"));
            var third = factory.CreatedReceivers[2];
            await router.RouteAsync(SubAgentText("agent-3", "third final"));
            await router.RouteAsync(LifecycleCompleted("agent-3"));
            Assert.True(third.HasCompletedInvocation);
            Assert.Equal(new[] { "buffered second", "second final" },
                (await DrainReceiverAsync(second)).SelectMany(update => update.Contents).OfType<TextContent>()
                    .Select(content => content.Text));
            Assert.Equal("third final", Assert.Single(
                (await DrainReceiverAsync(third)).SelectMany(update => update.Contents).OfType<TextContent>()).Text);
            Assert.Equal(3, factory.CreateCalls.Count);
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Fact]
    public async Task RouteAsync_PreviouslyUnboundKnownAlias_DoesNotClaimTheRemainingPendingChild()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var root = Channel.CreateUnbounded<ChatResponseUpdate>();
        SubAgent? known = null;
        var router = new CopilotSubAgentRouter(root.Writer, factory, new SubAgentTestFakes.FakeSubAgentTable(),
            registerChild: (agent, _, child) => { if (agent == "known") known = child; },
            resolveChild: agent => agent == "alias" ? known : null);
        try
        {
            await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
            await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
            var second = factory.CreatedReceivers[1];
            await router.RouteAsync(SubAgentText("alias", "existing owner's buffered text"));
            await router.RouteAsync(LifecycleStart("known", "known-call"));
            var existing = factory.CreatedReceivers[2];
            await router.RouteAsync(SubAgentFinal("agent-1", "call-1", "first final"));
            await router.RouteAsync(SubAgentText("alias", "existing owner's final text"));
            await router.RouteAsync(LifecycleCompleted("alias"));
            Assert.False(second.HasCompletedInvocation);
            Assert.True(existing.HasCompletedInvocation);
            await router.RouteAsync(SubAgentFinal("agent-2", "call-2", "second final"));
            await router.RouteAsync(LifecycleCompleted("agent-2"));
            Assert.True(second.HasCompletedInvocation);
            Assert.Equal("second final", Assert.Single(
                (await DrainReceiverAsync(second)).SelectMany(update => update.Contents).OfType<TextContent>()).Text);
            Assert.Equal(new[] { "existing owner's buffered text", "existing owner's final text" },
                (await DrainReceiverAsync(existing)).SelectMany(update => update.Contents).OfType<TextContent>()
                    .Select(content => content.Text));
            Assert.Equal(3, factory.CreateCalls.Count);
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RouteAsync_PreviouslyAmbiguousChild_ReevaluatesTheRemainingOwnerAndCompletesItsOriginalStream(
        bool textBeforeOtherCorrelation)
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        var root = Channel.CreateUnbounded<ChatResponseUpdate>();
        var byCall = new Dictionary<string, SubAgent>();
        var byAgent = new Dictionary<string, SubAgent>();
        var router = new CopilotSubAgentRouter(root.Writer, factory, table,
            registerChild: (agent, call, child) =>
            {
                if (call is not null) byCall[call] = child;
                if (agent.Length != 0) byAgent[agent] = child;
            },
            resolveChild: agent => byAgent.GetValueOrDefault(agent),
            resolveTaskChild: call => byCall.GetValueOrDefault(call));
        try
        {
            await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
            await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
            var first = factory.CreatedReceivers[0];
            var second = factory.CreatedReceivers[1];
            foreach (var agent in new[] { "agent-1", "agent-2" })
                await router.RouteAsync(new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new UsageContent(new UsageDetails())
                    {
                        AdditionalProperties = new()
                        {
                            [CopilotSdkStreamAdapter.ParentToolCallIdPropertyName] = agent,
                        },
                    }],
                });
            if (textBeforeOtherCorrelation)
                await router.RouteAsync(SubAgentText("agent-2", "second final"));
            await router.RouteAsync(SubAgentFinal("agent-1", "call-1", "first final"));
            if (!textBeforeOtherCorrelation)
                await router.RouteAsync(SubAgentText("agent-2", "second final"));
            await router.RouteAsync(LifecycleCompleted("agent-1"));
            await router.RouteAsync(LifecycleCompleted("agent-2"));

            Assert.True(first.HasCompletedInvocation);
            Assert.True(second.HasCompletedInvocation);
            var firstUpdates = new List<ChatResponseUpdate>();
            await foreach (var update in first.GetStreamingResponseAsync([]))
                firstUpdates.Add(update);
            var secondUpdates = new List<ChatResponseUpdate>();
            await foreach (var update in second.GetStreamingResponseAsync([]))
                secondUpdates.Add(update);
            Assert.Equal("first final", Assert.Single(
                firstUpdates.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
            Assert.Equal("second final", Assert.Single(
                secondUpdates.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
            Assert.Single(firstUpdates.SelectMany(update => update.Contents).OfType<UsageContent>());
            Assert.Single(secondUpdates.SelectMany(update => update.Contents).OfType<UsageContent>());
            Assert.Equal(2, factory.CreateCalls.Count);
            Assert.Same(table.AddedChats[0], byAgent["agent-1"].AgentChat);
            Assert.Same(table.AddedChats[1], byAgent["agent-2"].AgentChat);
            Assert.DoesNotContain(await DrainAsync(root), update => update.Contents.OfType<TextContent>().Any());
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Theory]
    [InlineData("completed", false)]
    [InlineData("completed", true)]
    [InlineData("failed", false)]
    [InlineData("failed", true)]
    [InlineData("cancelled", false)]
    [InlineData("cancelled", true)]
    public async Task RouteAsync_AmbiguousTerminalBeforeOtherCorrelation_RetainsOriginalContentAndOutcome(
        string outcome, bool duplicateTerminal)
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        var root = Channel.CreateUnbounded<ChatResponseUpdate>();
        var byCall = new Dictionary<string, SubAgent>();
        var byAgent = new Dictionary<string, SubAgent>();
        var router = new CopilotSubAgentRouter(root.Writer, factory, table,
            registerChild: (agent, call, child) =>
            {
                if (call is not null) byCall[call] = child;
                if (agent.Length != 0) byAgent[agent] = child;
            },
            resolveChild: agent => byAgent.GetValueOrDefault(agent),
            resolveTaskChild: call => byCall.GetValueOrDefault(call));
        try
        {
            await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
            await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
            var first = factory.CreatedReceivers[0];
            var second = factory.CreatedReceivers[1];
            foreach (var agent in new[] { "agent-1", "agent-2" })
                await router.RouteAsync(new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new UsageContent(new UsageDetails())
                    {
                        AdditionalProperties = new()
                        {
                            [CopilotSdkStreamAdapter.ParentToolCallIdPropertyName] = agent,
                        },
                    }],
                });
            await router.RouteAsync(SubAgentText("agent-2", "second final"));
            var terminal = LifecycleResult("agent-2",
                $$"""{"event":"{{outcome}}","error":"retained failure"}""");
            await router.RouteAsync(terminal);
            if (duplicateTerminal) await router.RouteAsync(terminal);
            Assert.False(first.HasCompletedInvocation);
            Assert.False(second.HasCompletedInvocation);
            await router.RouteAsync(SubAgentFinal("agent-1", "call-1", "first final"));
            Assert.True(second.HasCompletedInvocation);
            Assert.False(first.HasCompletedInvocation);
            await router.RouteAsync(LifecycleCompleted("agent-1"));
            Assert.True(first.HasCompletedInvocation);
            var secondUpdates = new List<ChatResponseUpdate>();
            async Task DrainSecondAsync()
            {
                await foreach (var update in second.GetStreamingResponseAsync([]))
                    secondUpdates.Add(update);
            }
            if (outcome == "cancelled")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(DrainSecondAsync);
            else if (outcome == "failed")
                Assert.Contains("retained failure",
                    (await Assert.ThrowsAsync<AgentSubagentFailedException>(DrainSecondAsync)).Message);
            else await DrainSecondAsync();
            Assert.Equal("second final", Assert.Single(
                secondUpdates.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
            Assert.Single(secondUpdates.SelectMany(update => update.Contents).OfType<UsageContent>());
            var firstUpdates = new List<ChatResponseUpdate>();
            await foreach (var update in first.GetStreamingResponseAsync([])) firstUpdates.Add(update);
            Assert.Equal("first final", Assert.Single(
                firstUpdates.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
            Assert.Single(firstUpdates.SelectMany(update => update.Contents).OfType<UsageContent>());
            Assert.Same(table.AddedChats[0], byAgent["agent-1"].AgentChat);
            Assert.Same(table.AddedChats[1], byAgent["agent-2"].AgentChat);
            Assert.Equal(2, factory.CreateCalls.Count);
            Assert.DoesNotContain(await DrainAsync(root), update => update.Contents.OfType<TextContent>().Any());
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Fact]
    public async Task HasPendingContent_ExplicitDifferentSpawn_DoesNotFenceAnUnrelatedOriginal()
    {
        var (router, _) = CreateRouter();
        try
        {
            await router.RouteAsync(BackgroundTaskStart("original-call", "original"));
            await router.RouteAsync(SubAgentFinal("unrelated-agent", "different-call", "foreign final"));
            Assert.False(router.HasPendingContent(null, "original-call"));
            Assert.True(router.HasPendingContent("unrelated-agent", "different-call"));
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HasPendingContent_QueuedRuntime_FencesPendingOriginalOnlyUntilRuntimeIsOwned(bool knownRuntime)
    {
        var (router, _) = CreateRouter();
        try
        {
            await router.RouteAsync(BackgroundTaskStart("original-call", "original"));
            if (knownRuntime) await router.RouteAsync(LifecycleStart("runtime", "other-call"));
            router.EnqueueContent((true, "runtime"));
            Assert.Equal(!knownRuntime, router.HasPendingContent(null, "original-call"));
            Assert.True(router.HasPendingContent("runtime", null));
            router.ReleaseContent((true, "runtime"));
            Assert.False(router.HasPendingContent(null, "original-call"));
            Assert.False(router.HasPendingContent("runtime", null));
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HasPendingContent_UnresolvedOwnership_FencesOnlyPendingCandidatesUntilDelivery(bool terminalOnly)
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);
        try
        {
            await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
            await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
            await router.RouteAsync(LifecycleStart("unrelated-agent", "other-call"));
            await router.RouteAsync(terminalOnly
                ? LifecycleCompleted("agent-2") : SubAgentText("agent-2", "buffered final"));
            Assert.True(router.HasPendingContent(null, "call-1"));
            Assert.True(router.HasPendingContent(null, "call-2"));
            Assert.False(router.HasPendingContent("unrelated-agent", "other-call"));
            Assert.False(router.HasPendingContent(null, "unknown-call"));
            await router.RouteAsync(SubAgentFinal("agent-1", "call-1", "first final"));
            Assert.False(router.HasPendingContent("agent-1", "call-1"));
            Assert.False(router.HasPendingContent("agent-2", "call-2"));
            Assert.Equal(terminalOnly, factory.CreatedReceivers[1].HasCompletedInvocation);
            Assert.False(factory.CreatedReceivers[0].HasCompletedInvocation);
            Assert.False(factory.CreatedReceivers[2].HasCompletedInvocation);
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Fact]
    public async Task RouteAsync_AuthoritativeCompletionAfterAmbiguousTerminal_RetiresOnlyTheBoundOwner()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);
        try
        {
            await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
            await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
            var first = factory.CreatedReceivers[0];
            var second = factory.CreatedReceivers[1];
            await router.RouteAsync(SubAgentText("agent-2", "second final"));
            await router.RouteAsync(LifecycleCompleted("agent-2"));
            var authoritative = LifecycleCompleted("agent-2");
            authoritative.Contents[0].AdditionalProperties![
                CopilotSdkStreamAdapter.InvocationToolCallIdPropertyName] = "call-2";
            await router.RouteAsync(authoritative);
            Assert.True(second.HasCompletedInvocation);
            Assert.False(first.HasCompletedInvocation);
            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in second.GetStreamingResponseAsync([])) updates.Add(update);
            Assert.Equal("second final", Assert.Single(
                updates.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
            await router.RouteAsync(SubAgentFinal("agent-1", "call-1", "first final"));
            Assert.False(first.HasCompletedInvocation);
            Assert.Equal(2, factory.CreateCalls.Count);
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Fact]
    public async Task RouteAsync_RetainedDuplicateTerminal_CannotCompleteAnotherPendingChild()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);
        try
        {
            await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
            await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
            var first = factory.CreatedReceivers[0];
            var second = factory.CreatedReceivers[1];
            await router.RouteAsync(SubAgentText("agent-2", "buffered second"));
            var terminal = LifecycleCompleted("agent-2");
            await router.RouteAsync(terminal);
            await router.RouteAsync(terminal);
            await router.RouteAsync(SubAgentFinal("agent-2", "call-2", "second final"));
            Assert.True(second.HasCompletedInvocation);
            Assert.False(first.HasCompletedInvocation);
            await router.RouteAsync(SubAgentFinal("agent-1", "call-1", "first final"));
            Assert.False(first.HasCompletedInvocation);
            await router.RouteAsync(LifecycleCompleted("agent-1"));
            Assert.True(first.HasCompletedInvocation);
            Assert.Equal(2, factory.CreateCalls.Count);
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Fact]
    public async Task RouteAsync_AmbiguousTerminalWithoutContent_CompletesOnlyAfterOwnerCorrelation()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);
        try
        {
            await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
            await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
            var second = factory.CreatedReceivers[1];
            await router.RouteAsync(LifecycleCompleted("agent-2"));
            Assert.False(second.HasCompletedInvocation);
            await router.RouteAsync(SubAgentFinal("agent-1", "call-1", "first final"));
            Assert.True(second.HasCompletedInvocation);
            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in second.GetStreamingResponseAsync([])) updates.Add(update);
            Assert.Empty(updates.SelectMany(update => update.Contents).OfType<TextContent>());
            Assert.Single(updates.SelectMany(update => update.Contents).OfType<FunctionCallContent>());
            Assert.False(factory.CreatedReceivers[0].HasCompletedInvocation);
            Assert.Equal(2, factory.CreateCalls.Count);
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RouteAsync_RetainedTerminal_RevalidatesOriginalEvidenceAfterBinding(bool atomicGuard)
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var allow = true;
        var checkedResults = new List<FunctionResultContent>();
        var router = new CopilotSubAgentRouter(
            Channel.CreateUnbounded<ChatResponseUpdate>().Writer, factory, new SubAgentTestFakes.FakeSubAgentTable(),
            canFinishInvocation: result =>
            {
                checkedResults.Add(result);
                return ValueTask.FromResult(atomicGuard || allow);
            },
            tryCompleteInvocation: (result, finish) =>
            {
                if (!allow) return false;
                finish("completed");
                return true;
            });
        try
        {
            await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
            await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
            var second = factory.CreatedReceivers[1];
            await router.RouteAsync(SubAgentText("agent-2", "retained final"));
            var terminal = LifecycleCompleted("agent-2");
            var evidence = Assert.IsType<FunctionResultContent>(Assert.Single(terminal.Contents));
            evidence.AdditionalProperties!["original-evidence"] = Guid.NewGuid();
            await router.RouteAsync(terminal);
            allow = false;
            await router.RouteAsync(SubAgentFinal("agent-1", "call-1", "first final"));
            Assert.False(second.HasCompletedInvocation);
            Assert.Equal(2, checkedResults.Count);
            Assert.All(checkedResults, result => Assert.Same(evidence, result));
            allow = true;
            await router.RouteAsync(LifecycleCompleted("agent-2"));
            Assert.True(second.HasCompletedInvocation);
            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in second.GetStreamingResponseAsync([])) updates.Add(update);
            Assert.Equal("retained final", Assert.Single(
                updates.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RouteAsync_UnresolvedTerminal_IsDiscardedOnlyWithItsOwnedTurn(bool interrupt)
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);
        try
        {
            await router.RouteAsync(BackgroundTaskStart("call-1", "sub-one"));
            await router.RouteAsync(BackgroundTaskStart("call-2", "sub-two"));
            await router.RouteAsync(SubAgentText("agent-2", "old final"));
            await router.RouteAsync(LifecycleCompleted("agent-2"));
            if (interrupt) await router.TerminalizeRemainingChildrenAsync(new OperationCanceledException());
            else await router.DisposeRemainingLeasesAsync();
            Assert.All(factory.CreatedReceivers, receiver => Assert.True(receiver.HasCompletedInvocation));
            await router.RouteAsync(BackgroundTaskStart("call-3", "sub-three"));
            var third = factory.CreatedReceivers[2];
            Assert.False(third.HasCompletedInvocation);
            await router.RouteAsync(SubAgentText("agent-3", "new final"));
            await router.RouteAsync(LifecycleCompleted("agent-3"));
            Assert.True(third.HasCompletedInvocation);
            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in third.GetStreamingResponseAsync([])) updates.Add(update);
            Assert.Equal("new final", Assert.Single(
                updates.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
        }
        finally { await router.DisposeRemainingLeasesAsync(); }
    }

    [Fact]
    public async Task RouteAsync_ExplicitDifferentSpawn_DoesNotClaimTheSolePendingChild()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);
        await router.RouteAsync(BackgroundTaskStart("pending-call", "pending"));
        var pending = factory.CreatedReceivers[0];
        await router.RouteAsync(LifecycleStart("unrelated-agent", "different-call"));
        var unrelated = factory.CreatedReceivers[1];
        await router.RouteAsync(SubAgentText("unrelated-agent", "separate owner"));
        await router.RouteAsync(SubAgentFinal("pending-agent", "pending-call", "original owner"));
        Assert.Equal("original owner", Assert.Single(
            (await DrainReceiverAsync(pending)).SelectMany(update => update.Contents).OfType<TextContent>()).Text);
        Assert.Equal("separate owner", Assert.Single(
            (await DrainReceiverAsync(unrelated)).SelectMany(update => update.Contents).OfType<TextContent>()).Text);
        Assert.Equal(2, factory.CreateCalls.Count);
    }

    [Fact]
    public async Task RouteAsync_LifecycleUpdate_NotForwardedToRootChannel()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, channel) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart("agent-1", "call-1"));
        await router.RouteAsync(LifecycleCompleted("agent-1"));

        Assert.Empty(await DrainAsync(channel));
    }

    [Fact]
    public async Task RouteAsync_ToolStartBeforeLifecycleStart_InjectsBufferedToolCallIntoChild()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(RootToolStart("call-1", "spawn_agent"));
        await router.RouteAsync(LifecycleStart("agent-1", "call-1"));

        var updates = await DrainReceiverAsync(factory.CreatedReceiver!);
        var injected = Assert.Single(updates, u => u.Role == ChatRole.User);
        var call = Assert.IsType<FunctionCallContent>(injected.Contents.Single());
        Assert.Equal("call-1", call.CallId);
        Assert.Equal("spawn_agent", call.Name);
    }

    [Fact]
    public async Task RouteAsync_LifecycleStartBeforeToolStart_InjectsToolCallWhenToolStartArrives()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart("agent-1", "call-1"));
        await router.RouteAsync(RootToolStart("call-1", "spawn_agent"));

        var updates = await DrainReceiverAsync(factory.CreatedReceiver!);
        var injected = Assert.Single(updates, u => u.Role == ChatRole.User);
        Assert.Equal("spawn_agent", ((FunctionCallContent)injected.Contents.Single()).Name);
    }

    [Fact]
    public async Task RouteAsync_LifecycleCompleted_CompletesChildReceiver()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart("agent-1", "call-1"));
        await router.RouteAsync(LifecycleCompleted("agent-1"));

        // After Complete, the receiver's stream finishes without throwing.
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in factory.CreatedReceiver!.GetStreamingResponseAsync([]))
            updates.Add(u);
        // No assertion on count — merely that draining terminates gracefully.
    }

    [Fact]
    public async Task RouteAsync_LifecycleFailed_FailsChildReceiverWithError()
    {
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart("agent-1", "call-1"));
        await router.RouteAsync(LifecycleFailed("agent-1", "engine exploded"));

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in factory.CreatedReceiver!.GetStreamingResponseAsync([]))
            { }
        });
        Assert.Contains("engine exploded", ex.ToString());
    }

    [Fact]
    public async Task RouteAsync_UnknownSubAgentId_BufferedInChildSink_NeverParent()
    {
        // Fix #1109/#1110: a delta with a non-empty agentId for which no start has arrived is
        // buffered in a per-child sink — never falls back to the parent transcript. When start
        // eventually arrives, the buffered update is flushed to the real receiver in order.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, channel) = CreateRouter(factory);

        await router.RouteAsync(SubAgentText("late-agent", "buffered text"));

        // Fix #1110: parent transcript stays empty.
        Assert.Empty(await DrainAsync(channel));
    }

    [Fact]
    public async Task RouteAsync_BufferedSubAgentDelta_FlushedToChildReceiver_OnLateStart()
    {
        // Fix #1109: pre-start deltas are held on a BufferingSubAgentChat and flushed when the
        // real receiver is attached.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(SubAgentText("late-agent", "pre-start message"));
        await router.RouteAsync(LifecycleStart("late-agent", "call-late"));

        var updates = await DrainReceiverAsync(factory.CreatedReceiver!);
        Assert.Contains(updates, u => u.Text == "pre-start message");
    }

    [Fact]
    public void CopilotSubAgentRouter_NullFactory_Throws()
    {
        var channel = Channel.CreateUnbounded<ChatResponseUpdate>();
        Assert.Throws<ArgumentNullException>(() =>
            new CopilotSubAgentRouter(channel.Writer, factory: null!, new SubAgentTestFakes.FakeSubAgentTable()));
    }

    [Fact]
    public void CopilotSubAgentRouter_NullSubAgentTable_Throws()
    {
        var channel = Channel.CreateUnbounded<ChatResponseUpdate>();
        Assert.Throws<ArgumentNullException>(() =>
            new CopilotSubAgentRouter(channel.Writer, new SubAgentTestFakes.FakeRunningAgentChatFactory(), subAgentTable: null!));
    }

    [Fact]
    public async Task SubAgentStarted_WithProvidedName_UsesProvidedNameAsAgentChatDisplayName()
    {
        // Fix #1133 (data/model side): the caller-provided sub-agent name arrives on the
        // lifecycle-start "display-name" argument. The router must read it and pass it as
        // displayNameOverride to IRunningAgentChatFactory.CreateAsync so the sub-agent's
        // AgentChat.DisplayName carries the provided name — not a fresh session GUID.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart(
            agentId: "agent-1",
            parentToolCallId: "call-1",
            displayName: "fix-reload1",
            description: "reload the workspace"));

        var overrides302 = Assert.Single(factory.CreateCallOverrides);
        Assert.Equal("fix-reload1", overrides302.DisplayNameOverride);
        Assert.Equal("reload the workspace", overrides302.DescriptionOverride);
    }

    [Fact]
    public async Task SubAgentStarted_WithProvidedName_KeepsPersistedSessionIdentityIndependentOfDisplayName()
    {
        // Fix #1133: propagating the provided name into DisplayName MUST NOT change the
        // session id / AgentId, which remain the internally-generated GUID used as the routing
        // key (start.CallId → agentId → ChildRoutingEntry) and the persisted session identity.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart(
            agentId: "agent-1",
            parentToolCallId: "call-1",
            displayName: "fix-reload1"));

        var call = Assert.Single(factory.CreateCalls);
        // The persisted child id embeds SDK correlation keys for reconnect while retaining
        // a unique GUID component. The user-facing name never becomes the routing key.
        Assert.NotEqual("fix-reload1", call.SessionId.Value);
        Assert.True(CopilotSubAgentIdentity.TryRead(call.SessionId.Value, out var agentId, out var toolCallId));
        Assert.Equal("agent-1", agentId);
        Assert.Equal("call-1", toolCallId);
    }

    [Fact]
    public async Task SubAgentStarted_WithoutDisplayName_FallsBackToFactoryDefault()
    {
        // Fix #1133 fallback: when no display-name argument is provided (null OR whitespace),
        // the router must pass null so the AgentChat falls back to the client-info default —
        // never throw and never invent a fake name.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        // Case 1: whitespace display-name degrades to null.
        await router.RouteAsync(LifecycleStart(
            agentId: "agent-1",
            parentToolCallId: "call-1",
            displayName: "   ",
            description: "   "));

        var overrides = Assert.Single(factory.CreateCallOverrides);
        Assert.Null(overrides.DisplayNameOverride);
        Assert.Null(overrides.DescriptionOverride);
    }

    [Fact]
    public async Task SubAgentStarted_WithAgentTypeAndName_UsesNameNotAgentType()
    {
        // Fix #1133 (field choice): the SDK provides both an agent 'name' (surfaced as the
        // "display-name" argument) and an agent-type. Only the name should become the
        // AgentChat.DisplayName; agent-type is capability, not identity, and must not leak
        // into the sub-agent card.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        // The lifecycle stream only carries display-name/description arguments (per
        // CopilotSdkStreamAdapter). agent-type is not among them: the caller-provided name is
        // what the router propagates.
        await router.RouteAsync(LifecycleStart(
            agentId: "agent-1",
            parentToolCallId: "call-1",
            displayName: "fix-reload1"));

        var overrides = Assert.Single(factory.CreateCallOverrides);
        Assert.Equal("fix-reload1", overrides.DisplayNameOverride);
        Assert.DoesNotContain("general-purpose", overrides.DisplayNameOverride ?? string.Empty, StringComparison.Ordinal);
    }

    // ─── Fix #1151 tests ─────────────────────────────────────────────────────────

    [Fact]
    public async Task SubAgentStarted_WithCallerName_CapturesNameOntoAgentChat()
    {
        // Fix #1151: the caller-supplied AgentName arrives on the lifecycle-start
        // "agent-name" argument and must reach IRunningAgentChatFactory.CreateAsync as the
        // separate nameOverride so it can be stamped onto AgentChat.Name.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart(
            agentId: "agent-1",
            parentToolCallId: "call-1",
            displayName: "General purpose",
            description: "desc",
            agentName: "fix-crash1142"));

        var overrides = Assert.Single(factory.CreateCallOverrides);
        Assert.Equal("fix-crash1142", overrides.NameOverride);
    }

    [Fact]
    public async Task SubAgentStarted_WithAgentNameAndDisplayName_KeepsBothDistinct()
    {
        // Fix #1151: the caller-supplied name is orthogonal to the type-level display name;
        // both must flow through independently to preserve the type label (Fix #1133) and the
        // invoker-chosen identity.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart(
            agentId: "agent-1",
            parentToolCallId: "call-1",
            displayName: "General purpose",
            description: "desc",
            agentName: "fix-crash1142"));

        var overrides = Assert.Single(factory.CreateCallOverrides);
        Assert.Equal("General purpose", overrides.DisplayNameOverride);
        Assert.Equal("fix-crash1142", overrides.NameOverride);
        Assert.NotEqual(overrides.DisplayNameOverride, overrides.NameOverride);
    }

    [Fact]
    public async Task SubAgentStarted_WithoutAgentName_FallsBackGracefully()
    {
        // Fix #1151 fallback: when the agent-name argument is absent or whitespace, the router
        // must pass null (not throw, not synthesize a fake value) so downstream UI can fall back
        // to DisplayName / session id.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart(
            agentId: "agent-1",
            parentToolCallId: "call-1",
            displayName: "General purpose",
            description: "desc",
            agentName: "   "));

        var overrides = Assert.Single(factory.CreateCallOverrides);
        Assert.Null(overrides.NameOverride);
    }

    // ─── Fix #1139 tests ─────────────────────────────────────────────────────────

    private static ChatResponseUpdate LifecycleStartWithoutAgentId(
        string parentToolCallId,
        string displayName = "Sub Agent",
        string description = "desc",
        string? agentName = null)
    {
        // Mirrors the CopilotSdkStreamAdapter output when SubagentStartedEvent.AgentId is
        // empty: CallId is empty; the spawning tool-call id is surfaced only in the
        // ParentToolCallIdArgumentName argument for start-time correlation in the router.
        var call = new FunctionCallContent(
            string.Empty,
            CopilotSdkStreamAdapter.SubAgentStartLifecycleName,
            new Dictionary<string, object?>
            {
                [CopilotSdkStreamAdapter.ParentToolCallIdArgumentName] = parentToolCallId,
                [CopilotSdkStreamAdapter.DisplayNameArgumentName] = displayName,
                [CopilotSdkStreamAdapter.DescriptionArgumentName] = description,
                [CopilotSdkStreamAdapter.AgentNameArgumentName] = agentName,
            })
        {
            AdditionalProperties = new()
            {
                [CopilotSdkStreamAdapter.ContentTypePropertyName] = CopilotSdkStreamAdapter.SubAgentLifecycleContentType,
            },
        };
        return new ChatResponseUpdate { Contents = [call] };
    }

    [Fact]
    public async Task RouteAsync_StartedOmitsAgentId_RunningContentReachesChildReceiver_NotPending()
    {
        // Fix #1139 crux (router side): a SubagentStartedEvent that carries no AgentId parks
        // its ChildRoutingEntry in a pendingChildSinksByToolCall map keyed by the spawning
        // tool-call id. When the child's running content arrives tagged with its runtime
        // AgentId, the router adopts (re-keys) that pending entry under the AgentId and
        // delivers the content to the ALREADY-ATTACHED receiver — nothing is left parked in
        // ChildRoutingEntry.pending.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, channel) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStartWithoutAgentId("call-1"));
        // Content is stamped with the child's runtime AgentId, distinct from any tool-call id.
        await router.RouteAsync(SubAgentText("child-runtime-id", "live text"));

        Assert.Empty(await DrainAsync(channel));
        var updates = await DrainReceiverAsync(factory.CreatedReceiver!);
        // The content must appear on the child receiver — not silently buffered in pending.
        Assert.Contains(updates, u => u.Text == "live text");
    }

    [Fact]
    public async Task RouteAsync_MismatchedSinkAndContentId_NeverWrittenToRootWriter()
    {
        // Fix #1139: prior to the fix, a mismatch between the sink key and the content's
        // AgentId caused the update to fall into an orphan sink (never receiver-attached),
        // giving the appearance of a dropped update. This test asserts the invariant on the
        // NEGATIVE face: no sub-agent-tagged update ever reaches rootWriter, regardless of
        // whether it matches an existing sink.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, channel) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart("agent-known", "call-1"));
        // Content stamped with an AgentId that doesn't match any registered sink.
        await router.RouteAsync(SubAgentText("agent-mismatch", "child-only text"));

        Assert.Empty(await DrainAsync(channel));
    }

    [Fact]
    public async Task RouteAsync_TwoConcurrentSubAgents_EachContentRoutedByOwnAgentId()
    {
        // Fix #1139 concurrent-disambiguation: with two concurrently-active children, each
        // child's content (keyed by its own AgentId) lands in its own receiver, with no
        // cross-contamination.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, channel) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart("child-a", "call-a"));
        var receiverA = factory.CreatedReceivers[^1];

        await router.RouteAsync(LifecycleStart("child-b", "call-b"));
        var receiverB = factory.CreatedReceivers[^1];
        Assert.NotSame(receiverA, receiverB);

        await router.RouteAsync(SubAgentText("child-a", "hello from A"));
        await router.RouteAsync(SubAgentText("child-b", "hello from B"));
        await router.RouteAsync(SubAgentText("child-a", "more from A"));

        Assert.Empty(await DrainAsync(channel));

        var aUpdates = await DrainReceiverAsync(receiverA);
        var bUpdates = await DrainReceiverAsync(receiverB);

        Assert.Contains(aUpdates, u => u.Text == "hello from A");
        Assert.Contains(aUpdates, u => u.Text == "more from A");
        Assert.DoesNotContain(aUpdates, u => u.Text == "hello from B");

        Assert.Contains(bUpdates, u => u.Text == "hello from B");
        Assert.DoesNotContain(bUpdates, u => u.Text == "hello from A");
        Assert.DoesNotContain(bUpdates, u => u.Text == "more from A");
    }

    [Fact]
    public async Task RouteAsync_StartedOmitsAgentId_ThenLifecycleCompleted_CompletesChild()
    {
        // Edge case complement to RouteAsync_StartedOmitsAgentId_...: if no content arrived
        // between an AgentId-less start and its completion, the pending sink is still keyed
        // by tool-call id. The SDK's completion event carries the child AgentId at event
        // level; the router adopts the oldest pending entry to complete it, so the child
        // receiver is Complete()'d rather than leaked.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStartWithoutAgentId("call-1"));
        // Completion arrives with the child AgentId now known.
        await router.RouteAsync(LifecycleCompleted("child-runtime-id"));

        // Receiver's stream terminates gracefully.
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in factory.CreatedReceiver!.GetStreamingResponseAsync([]))
            updates.Add(u);
    }

    // ─── Fix #1154 tests ─────────────────────────────────────────────────────────
    //
    // Router-level live-incrementality regression coverage: prove that content routed
    // to an attached child receiver reaches the receiver at PUSH time, not only when
    // a terminal/complete signal drains a pending buffer. We consume the receiver's
    // stream via an IAsyncEnumerator so we can observe items WITHOUT calling
    // .Complete() on the receiver — a mid-run visibility test that the #1139 suite
    // (which always DrainReceiverAsync-then-Complete's first) does not perform.

    private static async Task<ChatResponseUpdate> ReadOneFromReceiverAsync(
        CopilotSubAgentChatClient receiver,
        CancellationToken cancellationToken)
    {
        await foreach (var update in receiver.GetStreamingResponseAsync([], cancellationToken: cancellationToken))
        {
            return update;
        }

        throw new InvalidOperationException("Receiver stream completed without emitting any update.");
    }

    [Fact]
    public async Task RouteAsync_StartedOmitsAgentId_RunningContent_ForwardedLive_PendingEmpty()
    {
        // Fix #1154 router-level crux: with an AgentId-less start correlated at start
        // time, a content update tagged with the child AgentId reaches the ALREADY-
        // ATTACHED receiver immediately — never held in ChildRoutingEntry.pending until
        // some terminal signal drains it. We observe the receiver's stream WITHOUT
        // calling Complete(), so if the router were still buffering content until
        // completion, the read would time out.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, channel) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStartWithoutAgentId("call-1"));

        var receiver = factory.CreatedReceiver!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var readTask = ReadOneFromReceiverAsync(receiver, cts.Token);

        // Content stamped with the child's runtime AgentId, distinct from any tool-call id.
        await router.RouteAsync(SubAgentText("child-runtime-id", "live text"));

        var update = await readTask;
        Assert.Equal("live text", update.Text);

        // Parent transcript stays empty.
        Assert.Empty(await DrainAsync(channel));
    }

    [Fact]
    public async Task RouteAsync_RunningContent_NotHeldUntilCompleteSignal()
    {
        // Fix #1154: content pushed before ANY terminal/complete signal reaches the child
        // receiver at push time; the receiver observes it prior to Complete(), confirming
        // updates are not released only when the sub-agent completes.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, channel) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart("agent-1", "call-1"));

        var receiver = factory.CreatedReceiver!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var readTask = ReadOneFromReceiverAsync(receiver, cts.Token);

        // No LifecycleCompleted, no Complete() on the receiver — content must still arrive
        // live because ChildRoutingEntry.Push forwards straight to the attached receiver.
        await router.RouteAsync(SubAgentText("agent-1", "live before complete"));

        var update = await readTask;
        Assert.Equal("live before complete", update.Text);

        // Parent transcript is untouched.
        Assert.Empty(await DrainAsync(channel));
    }

    // ─── Fix #1187: full, per-sub-agent AgentDefinition ─────────────────────────

    [Fact]
    public async Task CopilotSubAgentRouter_SubAgentDefinition_HasGithubCopilotSubagentProvider()
    {
        // Fix #1187: the definition the router hands to the factory always resolves to the
        // github-copilot-subagent provider so AgentFactory's provider fast-path fires
        // (composes with #912).
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart("agent-1187a", "call-1187a"));

        var call = Assert.Single(factory.CreateCalls);
        var promptAgent = Assert.IsType<PromptAgent>(call.Definition);
        Assert.Equal("github-copilot-subagent", promptAgent.Model?.Provider);
    }

    [Fact]
    public async Task CopilotSubAgentRouter_SubAgentDefinition_IsFullyPopulated()
    {
        // Fix #1187: hosted sub-agents are constructed from a full canonical definition —
        // non-null Model with a stable id, and non-empty Name/DisplayName — rather than the
        // pre-#1187 two-field synthetic that had no model.id, no name, no displayName.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart(
            agentId: "agent-1187b",
            parentToolCallId: "call-1187b",
            displayName: "Researcher",
            description: "Does research",
            agentName: "research-bot"));

        var call = Assert.Single(factory.CreateCalls);
        var promptAgent = Assert.IsType<PromptAgent>(call.Definition);
        Assert.NotNull(promptAgent.Model);
        Assert.False(string.IsNullOrEmpty(promptAgent.Model!.Id));
        Assert.False(string.IsNullOrEmpty(promptAgent.Name));
        Assert.False(string.IsNullOrEmpty(promptAgent.DisplayName));
    }

    [Fact]
    public async Task CopilotSubAgentRouter_SubAgentStarted_PassesPerSubAgentDefinition()
    {
        // Fix #1187: distinct SubAgentStarted events must produce distinct AgentDefinition
        // instances (per-sub-agent identity) — the previous implementation shared a single
        // static synthetic definition across every hosted sub-agent.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, _) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart(
            agentId: "agent-1187c1", parentToolCallId: "call-1187c1",
            displayName: "A", description: "a", agentName: "a"));
        await router.RouteAsync(LifecycleStart(
            agentId: "agent-1187c2", parentToolCallId: "call-1187c2",
            displayName: "B", description: "b", agentName: "b"));

        Assert.Equal(2, factory.CreateCalls.Count);
        Assert.NotSame(factory.CreateCalls[0].Definition, factory.CreateCalls[1].Definition);
    }

    // ─── Fix #1193: parent-interrupt terminalize-remaining-children ─────────────
    //
    // When the parent Copilot chat is interrupted, its SDK session is aborted before the
    // pending SubagentCompleted/SubagentFailed events are ever delivered. Nothing else on
    // the cancel path enumerates the router's ChildRoutingEntry bookkeeping, so running
    // sub-agent AgentChats stay non-terminal and the running-items UI never clears.
    // TerminalizeRemainingChildrenAsync sweeps both dictionaries and forces each entry to
    // Failed via ChildRoutingEntry.CompleteAsFailedAsync, which flips the child's
    // AgentChat.CompletionState through SetCompletionState.

    [Fact]
    public async Task TerminalizeRemainingChildrenAsync_WithRunningChildren_MarksEachAgentChatFailed()
    {
        // Fix #1193: after two ChildRoutingEntrys are registered via SubagentStarted lifecycles,
        // calling TerminalizeRemainingChildrenAsync must transition every associated child
        // AgentChat.CompletionState to Failed — mirroring the terminal state a real
        // SubagentFailed event would have produced.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        var (router, _) = CreateRouter(factory, table);

        await router.RouteAsync(LifecycleStart("agent-1", "call-1"));
        await router.RouteAsync(LifecycleStart("agent-2", "call-2"));

        Assert.Equal(2, table.AddedChats.Count);
        Assert.All(table.AddedChats, chat => Assert.Equal(AgentChatCompletionState.Running, chat.CompletionState));

        await router.TerminalizeRemainingChildrenAsync(new OperationCanceledException("parent interrupted"));

        Assert.All(table.AddedChats, chat => Assert.Equal(AgentChatCompletionState.Failed, chat.CompletionState));
    }

    [Fact]
    public async Task TerminalizeRemainingChildrenAsync_ClearsChildSinksAndPending()
    {
        // Fix #1193: after termination, both childSinks and pendingChildSinksByToolCall are
        // empty so a subsequent RouteAsync for the same agent id misses cleanly (the router
        // logs a warning and returns without throwing). This guarantees a late queued
        // SubagentCompleted arriving after the abort does not re-attach state.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, channel) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart("agent-1", "call-1"));
        // AgentId-less start parks the entry in pendingChildSinksByToolCall.
        await router.RouteAsync(LifecycleStartWithoutAgentId("call-2"));

        await router.TerminalizeRemainingChildrenAsync(new OperationCanceledException("parent interrupted"));

        // Late completion for agent-1 finds no entry and returns without throwing.
        await router.RouteAsync(LifecycleCompleted("agent-1"));
        // Late completion for the AgentId-less start also finds nothing — the pending entry
        // was terminalized and cleared, and pendingChildSinksToolCallOrder is empty so
        // TryAdoptPendingSinkForAgentId returns false.
        await router.RouteAsync(LifecycleCompleted("child-runtime-id"));

        // Parent transcript is untouched by any of this.
        Assert.Empty(await DrainAsync(channel));
    }

    [Fact]
    public async Task RouteAsync_LateCompletionAfterTerminalize_DoesNotDoubleTerminalize()
    {
        // Fix #1193 idempotency: after TerminalizeRemainingChildrenAsync flips the child's
        // AgentChat to Failed and raises CompletionStateChanged once, a late queued
        // SubagentCompleted for the same agent id must not fire CompletionStateChanged
        // again — SetCompletionState's equality guard already handles this, and the router's
        // dictionary clear makes the late event a lookup-miss no-op.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        var (router, _) = CreateRouter(factory, table);

        await router.RouteAsync(LifecycleStart("agent-1", "call-1"));
        var childChat = Assert.Single(table.AddedChats);

        var terminalTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventCount = 0;
        childChat.CompletionStateChanged += (_, _) =>
        {
            Interlocked.Increment(ref eventCount);
            if (childChat.CompletionState != AgentChatCompletionState.Running)
            {
                terminalTcs.TrySetResult();
            }
        };

        await router.TerminalizeRemainingChildrenAsync(new OperationCanceledException("parent interrupted"));

        // Wait until the CompletionStateChanged for the terminalize sweep has been marshaled
        // onto the child's foreground scheduler.
        await terminalTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(AgentChatCompletionState.Failed, childChat.CompletionState);
        var terminalCount = Volatile.Read(ref eventCount);
        Assert.Equal(1, terminalCount);

        // A late queued SubagentCompleted for the same agent must not throw and must not
        // re-fire CompletionStateChanged.
        await router.RouteAsync(LifecycleCompleted("agent-1"));

        // Give the scheduler a chance to raise any event that would have been raised.
        await Task.Yield();
        await Task.Yield();
        Assert.Equal(AgentChatCompletionState.Failed, childChat.CompletionState);
        Assert.Equal(terminalCount, Volatile.Read(ref eventCount));
    }

    [Fact]
    public async Task RouteAsync_LifecycleCompleted_WithoutInterrupt_StillCompletesChildReceiver()
    {
        // Fix #1193 regression guard: the normal (non-interrupted) path still runs
        // HandleSubAgentResultAsync → ChildRoutingEntry.CompleteAsync → child
        // AgentChat.SetCompletionState(Succeeded). Adding TerminalizeRemainingChildrenAsync
        // must not disturb this path when no cancellation occurs.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var table = new SubAgentTestFakes.FakeSubAgentTable();
        var (router, channel) = CreateRouter(factory, table);

        await router.RouteAsync(LifecycleStart("agent-1", "call-1"));
        await router.RouteAsync(LifecycleCompleted("agent-1"));

        var childChat = Assert.Single(table.AddedChats);
        Assert.Equal(AgentChatCompletionState.Succeeded, childChat.CompletionState);

        // Child receiver's stream terminates gracefully and the parent transcript is empty.
        Assert.Empty(await DrainAsync(channel));
        var updates = await DrainReceiverAsync(factory.CreatedReceiver!);
    }

    // ─── #1318: root-tagged built-in tool execution items land on the root/session sink ────

    private static ChatResponseUpdate RootToolStartFromAdapter(string callId, string toolName)
    {
        // Mirrors what CopilotSdkStreamAdapter emits for a ToolExecutionStartEvent with
        // AgentId == null: FunctionCallContent with NO ParentToolCallIdPropertyName so the
        // router treats it as root-agent content.
        var content = new FunctionCallContent(callId, toolName, new Dictionary<string, object?>())
        {
            AdditionalProperties = new(),
        };
        return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [content] };
    }

    private static ChatResponseUpdate RootToolCompleteFromAdapter(string callId, string result)
    {
        var content = new FunctionResultContent(callId, result)
        {
            AdditionalProperties = new(),
        };
        return new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [content] };
    }

    [Fact]
    public async Task CopilotSubAgentRouter_RootTaggedToolExecutionItems_RouteToRootSessionSink()
    {
        // Fix #1318: a REMOTE-emitted built-in shell/powershell ToolExecutionStart/CompleteEvent
        // pair with AgentId == null must land on the root/session sink and NOT be attributed to
        // any sub-agent. This mirrors the CopilotSdkStreamAdapter output for root-AgentId events
        // (no ParentToolCallIdPropertyName).
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, channel) = CreateRouter(factory);

        // A concurrent sub-agent is active so we can prove the root-tagged items do NOT leak
        // into its receiver.
        await router.RouteAsync(LifecycleStart("agent-child", "call-child"));
        var childReceiver = factory.CreatedReceivers[^1];

        await router.RouteAsync(RootToolStartFromAdapter("shell-1", "powershell"));
        await router.RouteAsync(RootToolCompleteFromAdapter("shell-1", "ok"));

        var rootUpdates = await DrainAsync(channel);
        Assert.Equal(2, rootUpdates.Count);
        var start = Assert.IsType<FunctionCallContent>(Assert.Single(rootUpdates[0].Contents));
        Assert.Equal("shell-1", start.CallId);
        Assert.Equal("powershell", start.Name);
        var complete = Assert.IsType<FunctionResultContent>(Assert.Single(rootUpdates[1].Contents));
        Assert.Equal("shell-1", complete.CallId);

        // Child receiver received nothing.
        var childUpdates = await DrainReceiverAsync(childReceiver);
        Assert.DoesNotContain(childUpdates, u => u.Contents.Any(c => c is FunctionCallContent fc && fc.CallId == "shell-1"));
        Assert.DoesNotContain(childUpdates, u => u.Contents.Any(c => c is FunctionResultContent fr && fr.CallId == "shell-1"));
    }

    [Fact]
    public async Task CopilotSubAgentRouter_SubAgentTaggedToolExecutionItems_RouteToMatchingSubAgentSink()
    {
        // Fix #1318 regression guard: sub-agent-tagged (AgentId non-null) tool events still route
        // to the matching sub-agent sink and never to the root writer. This prevents the #1312
        // default-arm work from accidentally stripping ParentToolCallIdPropertyName on known
        // tool-event mappings.
        var factory = new SubAgentTestFakes.FakeRunningAgentChatFactory();
        var (router, channel) = CreateRouter(factory);

        await router.RouteAsync(LifecycleStart("agent-1", "call-parent"));
        var receiver = factory.CreatedReceivers[^1];

        // Manually construct sub-agent-tagged tool content (mirrors adapter output for AgentId != null).
        var startCall = new FunctionCallContent("tool-call-42", "search", new Dictionary<string, object?>())
        {
            AdditionalProperties = new() { [CopilotSdkStreamAdapter.ParentToolCallIdPropertyName] = "agent-1" },
        };
        await router.RouteAsync(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [startCall] });

        Assert.Empty(await DrainAsync(channel));
        var childUpdates = await DrainReceiverAsync(receiver);
        Assert.Contains(childUpdates, u => u.Contents.Any(c => c is FunctionCallContent fc && fc.CallId == "tool-call-42"));
    }
}
