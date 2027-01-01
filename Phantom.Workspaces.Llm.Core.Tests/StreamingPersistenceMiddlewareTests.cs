using AgentSchema;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using Phantom.Workspaces.Llm.Interfaces;
using System.Collections.Concurrent;
using System.Text.Json;
using Phantom.Workspaces.Llm.Tests;

namespace Phantom.Workspaces.Llm.Core.Tests;

public class StreamingPersistenceMiddlewareTests
{
    [Theory]
    [InlineData(64)]
    [InlineData(128)]
    public async Task GrowingMessage_CoalescesOnlyWhenStableAndVisitsEachInputOnce(int count)
    {
        var updates = Enumerable.Range(0, count).Select(index => new ChatResponseUpdate
        {
            MessageId = "growing",
            Role = ChatRole.Assistant,
            Contents = [new TextContent($"{index:D4}"), new FunctionCallContent($"call-{index}", "tool",
                new Dictionary<string, object?> { ["complete"] = new string('a', 65536) })],
        }).Append(new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop }).ToArray();
        var store = new SpyAgentPersistenceStore();
        var (middleware, _) = CreateMiddleware(store, updates);
        middleware.SetAssistantRunId("growing-run");
        await using var iterator = middleware.GetStreamingResponseAsync([]).GetAsyncEnumerator();
        for (var index = 0; index < count; index++)
        {
            Assert.True(await iterator.MoveNextAsync());
            Assert.Same(updates[index], iterator.Current);
            Assert.Empty(store.StoredMessages);
            Assert.Equal(0, middleware.CoalescedUpdates);
            Assert.Equal(0, middleware.MessageMaterializations);
        }
        Assert.True(await iterator.MoveNextAsync());
        Assert.Equal(count + 1, middleware.AcceptedUpdates);
        Assert.Equal(count * 2, middleware.InputContents);
        Assert.Equal(count + 1, middleware.CoalescedUpdates);
        Assert.Equal(count * 2, middleware.CoalescedContents);
        Assert.Equal(1, middleware.MessageMaterializations);
        var actual = Assert.Single(store.StoredMessages);
        var expected = Assert.Single(updates.ToChatResponse().Messages);
        expected.CreatedAt = actual.CreatedAt;
        expected.AdditionalProperties = new() { [StreamingPersistenceMiddleware.AssistantRunIdProperty] = "growing-run" };
        Assert.Equal(JsonSerializer.Serialize(expected, AIJsonUtilities.DefaultOptions),
            JsonSerializer.Serialize(actual, AIJsonUtilities.DefaultOptions));
        Assert.False(await iterator.MoveNextAsync());
        Assert.Equal(1, middleware.MessageMaterializations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MessageBoundariesAndMetadata_MatchSdkWithoutReprocessingStablePrefix(bool terminal)
    {
        var timestamp = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        ChatResponseUpdate[] updates =
        [
            new() { Contents = [new TextContent("first")], CreatedAt = DateTimeOffset.UnixEpoch },
            new() { MessageId = "a", AuthorName = "writer", CreatedAt = timestamp,
                AdditionalProperties = new() { ["first"] = 1 }, Contents = [new TextContent(" next")] },
            new() { MessageId = "", AuthorName = "", AdditionalProperties = new() { ["response-only"] = true },
                Contents = [new TextContent(" empty")] },
            new() { MessageId = "a", AuthorName = "writer", CreatedAt = timestamp.AddDays(1),
                AdditionalProperties = new() { ["second"] = 2 }, Contents = [new FunctionCallContent("call", "read")] },
            new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent("call", "complete")] },
            new() { MessageId = "b", Contents = [new TextContent("second message")] },
            new() { MessageId = "c", Role = ChatRole.Assistant, Contents = [new TextContent("third")] },
            new() { AuthorName = "different", Contents = [new TextContent("fourth")],
                FinishReason = terminal ? ChatFinishReason.Stop : null },
        ];
        var store = new SpyAgentPersistenceStore();
        var (middleware, session) = CreateMiddleware(store, updates);
        middleware.SetAssistantRunId("boundary-run");
        var received = await ConsumeAsync(middleware, session);
        Assert.Equal(updates, received);
        var expected = updates.ToChatResponse().Messages;
        Assert.Equal(expected.Count, store.StoredMessages.Count);
        for (var index = 0; index < expected.Count; index++)
        {
            expected[index].CreatedAt ??= store.StoredMessages[index].CreatedAt;
            expected[index].AdditionalProperties ??= [];
            expected[index].AdditionalProperties![StreamingPersistenceMiddleware.AssistantRunIdProperty] =
                "boundary-run";
            Assert.Equal(JsonSerializer.Serialize(expected[index], AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(store.StoredMessages[index], AIJsonUtilities.DefaultOptions));
        }
        Assert.Equal(updates.Length, middleware.AcceptedUpdates);
        Assert.Equal(updates.Length, middleware.CoalescedUpdates);
        Assert.Equal(updates.Sum(update => update.Contents.Count), middleware.InputContents);
        Assert.Equal(middleware.InputContents, middleware.CoalescedContents);
        Assert.Equal(expected.Count, middleware.MessageMaterializations);
    }

    [Fact]
    public async Task BlankAuthorsAndMessageIds_FollowPinnedSdkBoundaryRules()
    {
        ChatResponseUpdate[] updates =
        [
            new() { Contents = [new TextContent("a")] },
            new() { Contents = [new TextContent("b")], AuthorName = "writer", MessageId = "one" },
            new() { Contents = [new TextContent("c")], AuthorName = "", MessageId = "" },
            new() { Contents = [new TextContent("d")], AuthorName = " \t" },
            new() { Contents = [new TextContent("e")], AuthorName = "other" }, // author alone splits
            new() { Contents = [new TextContent("f")], MessageId = "two" }, // first ID doesn't split
            new() { Contents = [new TextContent("g")], MessageId = "" }, // does not clear "two"
            new() { Contents = [new TextContent("h")], MessageId = " " }, // whitespace is a real ID
            new() { Contents = [new TextContent("i")], MessageId = "three" },
        ];
        var store = new SpyAgentPersistenceStore();
        var (middleware, _) = CreateMiddleware(store, updates);
        await using var iterator = middleware.GetStreamingResponseAsync([]).GetAsyncEnumerator();
        int[] expectedWritesBeforeYield = [0, 0, 0, 0, 1, 1, 1, 2, 3];
        for (var index = 0; index < updates.Length; index++)
        {
            Assert.True(await iterator.MoveNextAsync());
            Assert.Same(updates[index], iterator.Current);
            Assert.Equal(expectedWritesBeforeYield[index], store.StoredMessages.Count);
        }
        Assert.False(await iterator.MoveNextAsync());

        var expected = updates.ToChatResponse().Messages;
        Assert.Equal(["abcd", "efg", "h", "i"], expected.Select(GetText));
        Assert.Equal(expected.Select(GetText), store.StoredMessages.Select(GetText));
        Assert.Equal(expected.Select(message => message.AuthorName), store.StoredMessages.Select(message => message.AuthorName));
        Assert.Equal(expected.Select(message => message.MessageId), store.StoredMessages.Select(message => message.MessageId));
        Assert.Equal(updates.Length, middleware.CoalescedUpdates);
        Assert.Equal(expected.Count, middleware.MessageMaterializations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalThenFurtherUpdates_PreserveOriginalPersistenceCadence(bool reopen)
    {
        ChatResponseUpdate[] updates =
        [
            new() { MessageId = "one", Contents = [new TextContent("first")], FinishReason = ChatFinishReason.Stop },
            new() { MessageId = "one", Contents = [new TextContent(" continued")], FinishReason = ChatFinishReason.Stop },
            new() { MessageId = "one", FinishReason = reopen ? null : ChatFinishReason.Stop },
            new() { MessageId = "two", Contents = [new TextContent("second")], FinishReason = ChatFinishReason.Stop },
        ];
        var store = new SpyAgentPersistenceStore();
        var (middleware, _) = CreateMiddleware(store, updates);
        await using var iterator = middleware.GetStreamingResponseAsync([]).GetAsyncEnumerator();
        for (var index = 0; index < updates.Length; index++)
        {
            Assert.True(await iterator.MoveNextAsync());
            Assert.Same(updates[index], iterator.Current);
            if (index < updates.Length - 1)
                Assert.Equal("first", GetText(Assert.Single(store.StoredMessages)));
        }
        string[] expectedText = reopen ? ["first", "first continued", "second"] : ["first", "second"];
        string[] expectedIds = reopen ? ["one", "one", "two"] : ["one", "two"];
        Assert.Equal(expectedText, store.StoredMessages.Select(GetText));
        Assert.Equal(expectedIds, store.StoredMessages.Select(message => message.MessageId));
        Assert.False(await iterator.MoveNextAsync());
        Assert.Equal(expectedText.Length, middleware.MessageMaterializations);
    }

    [Fact]
    public async Task AdjacentTextAndReasoning_AreCoalescedOnlyOnceWithCompleteSdkContent()
    {
        var updates = Enumerable.Range(0, 128).Select(index => new ChatResponseUpdate
        {
            MessageId = "text",
            Contents = [new TextContent(new string('t', 8192))],
        }).Concat(
        [
            new ChatResponseUpdate { MessageId = "reasoning", Contents = [new TextReasoningContent("reason")] },
            new ChatResponseUpdate { Contents = [new TextReasoningContent(" continued") { ProtectedData = "protected" }] },
        ]).ToArray();
        var store = new SpyAgentPersistenceStore();
        var (middleware, session) = CreateMiddleware(store, updates);
        await ConsumeAsync(middleware, session);
        Assert.Equal(new string('t', 128 * 8192), GetText(store.StoredMessages[0]));
        var reasoning = Assert.IsType<TextReasoningContent>(Assert.Single(store.StoredMessages[1].Contents));
        Assert.Equal("reason continued", reasoning.Text);
        Assert.Equal("protected", reasoning.ProtectedData);
        Assert.Equal(2, middleware.MessageMaterializations);
        Assert.Equal(updates.Length, middleware.CoalescedUpdates);
        Assert.Equal(updates.Length, middleware.CoalescedContents);
    }

    [Fact]
    public async Task DocumentOrigin_MessagePersistenceAndJsonReload_PreserveGenerationDirectory()
    {
        var store = new SpyAgentPersistenceStore();
        var (middleware, session) = CreateMiddleware(store, [MakeUpdate("report.md", finishReason: "stop")]);
        var origin = new AgentDocumentOrigin(@"C:\original\directory", true);
        middleware.SetAssistantRunId("original-run", origin);
        await ConsumeAsync(middleware, session);
        var serialized = JsonSerializer.Serialize(Assert.Single(store.StoredMessages), AIJsonUtilities.DefaultOptions);
        var reloaded = JsonSerializer.Deserialize<ChatMessage>(serialized, AIJsonUtilities.DefaultOptions)!;
        Assert.Equal(origin, AgentDocumentOrigin.Read(reloaded));
        Assert.Null(AgentDocumentOrigin.Read(new ChatMessage(ChatRole.Assistant, "legacy report.md")));
        var persisted = new InMemoryAgentPersistenceStore();
        await persisted.StoreAsync(new StoreRequestAgent
        {
            Agent = new PersistedAgent
            {
                AgentSessionId = "origin-restart",
                AgentDefinitionJson = BsonDocument.Parse("""
                    {"kind":"prompt","name":"origin","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}
                    """),
            },
            NewMessages = [reloaded],
        });
        await using var factory = new AgentChatFactory(persisted, new AgentServices(), TaskScheduler.Default);
        await using var lease = await factory.GetAsync(new Phantom.Workspaces.Llm.Interfaces.AgentSessionId("origin-restart"));
        var restoredItem = Assert.Single(lease.AgentChat.History, item => item.Role == ChatRole.Assistant);
        Assert.Equal(origin, restoredItem.DocumentOrigin);
        Assert.Equal("original-run", restoredItem.AssistantRunId);
    }

    private const string AgentSessionId = "test-session-id";

    [Fact]
    public async Task SingleUpdate_FinishReason_PersistedOnStreamEnd()
    {
        var spyStore = new SpyAgentPersistenceStore();
        var (middleware, session) = CreateMiddleware(spyStore, [
            MakeUpdate("hello", finishReason: "stop"),
        ]);

        var updates = await ConsumeAsync(middleware, session);

        Assert.Single(updates);
        Assert.Single(spyStore.StoredMessages);
        Assert.Equal("hello", GetText(spyStore.StoredMessages[0]));
    }

    [Fact]
    public async Task SeparateServiceCallsWithinOneAssistantRun_PersistSameBoundary()
    {
        var store = new SpyAgentPersistenceStore();
        var (middleware, session) = CreateMiddleware(store, [MakeUpdate("one", finishReason: "stop")]);
        middleware.SetAssistantRunId("run-1");
        await ConsumeAsync(middleware, session);
        await ConsumeAsync(middleware, session);
        middleware.SetAssistantRunId("run-2");
        await ConsumeAsync(middleware, session);
        Assert.Equal(["run-1", "run-1", "run-2"], store.StoredMessages.Select(message =>
            message.AdditionalProperties?[StreamingPersistenceMiddleware.AssistantRunIdProperty]?.ToString() ?? string.Empty).ToArray());
    }

    [Fact]
    public async Task NormalStreamEndWithoutFinishReason_PersistsTrailingToolResult()
    {
        var store = new SpyAgentPersistenceStore();
        var (middleware, session) = CreateMiddleware(store,
        [
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("call", "read")] },
            new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new FunctionResultContent("call", "value")] },
        ]);
        await ConsumeAsync(middleware, session);
        Assert.Equal(2, store.StoredMessages.Count);
        Assert.Equal(store.StoredMessages[0].AdditionalProperties?[StreamingPersistenceMiddleware.AssistantRunIdProperty]?.ToString(),
            store.StoredMessages[1].AdditionalProperties?[StreamingPersistenceMiddleware.AssistantRunIdProperty]?.ToString());
    }

    [Fact]
    public async Task TwoUpdates_FirstPersistedBeforeSecondYielded()
    {
        // Two updates forming two separate messages via a role transition:
        //   update[0] = assistant FunctionCallContent  (no finish reason)
        //   update[1] = tool FunctionResultContent     (no finish reason)
        //
        // After buffering update[0]: 1 message, stableCount = max(0, 1-1) = 0 → nothing persisted.
        // After buffering update[1]: 2 messages, stableCount = max(0, 2-1) = 1 → message[0]
        //   is persisted BEFORE update[1] is yielded to the consumer.
        var spyStore = new SpyAgentPersistenceStore();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingClient = new GatingChatClient(gate, [
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c1", "tool", null)] },
            new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", "result")] },
        ]);

        var provider = CreateProvider(spyStore);
        var inner = new StreamingPersistenceMiddleware(blockingClient, provider, spyStore);
        var frameworkSession = CreateSession(provider);
        inner.SetCurrentSession(frameworkSession);

        var enumerator = inner.GetStreamingResponseAsync([], null, CancellationToken.None)
            .GetAsyncEnumerator(CancellationToken.None);

        // Consume update[0] — 1 message, stableCount = 0, nothing persisted yet.
        await enumerator.MoveNextAsync();
        Assert.Empty(spyStore.StoredMessages);

        // Release gate and consume update[1] — now 2 messages, stableCount = 1.
        // message[0] (the function call) is persisted BEFORE update[1] is yielded.
        gate.SetResult();
        await enumerator.MoveNextAsync();
        Assert.Single(spyStore.StoredMessages);
        Assert.Equal(ChatRole.Assistant, spyStore.StoredMessages[0].Role);
        Assert.Contains(spyStore.StoredMessages[0].Contents, c => c is FunctionCallContent fc && fc.CallId == "c1");

        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task StreamingPersistenceMiddleware_LastMessageStabilizedByTerminalFinishReason_IsPersistedBeforeStreamCompletes()
    {
        var spyStore = new SpyAgentPersistenceStore();
        var terminalGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalPullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new TerminalGatingChatClient(
            terminalGate,
            terminalPullStarted,
            [
                new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new FunctionCallContent("call-shell-1", "shell", null)],
                },
                new ChatResponseUpdate
                {
                    Role = ChatRole.Tool,
                    Contents = [new FunctionResultContent("call-shell-1", "shell-ok")],
                },
                new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    FinishReason = ChatFinishReason.Stop,
                },
            ]);
        var provider = CreateProvider(spyStore);
        var middleware = new StreamingPersistenceMiddleware(client, provider, spyStore);
        var session = CreateSession(provider);
        middleware.SetCurrentSession(session);
        var enumerator = middleware.GetStreamingResponseAsync([], null, CancellationToken.None)
            .GetAsyncEnumerator(CancellationToken.None);

        Assert.True(await enumerator.MoveNextAsync());
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Single(spyStore.StoredMessages);
        Assert.DoesNotContain(
            spyStore.StoredMessages,
            message => message.Contents.OfType<FunctionResultContent>()
                .Any(result => result.CallId == "call-shell-1"));

        var terminalMove = enumerator.MoveNextAsync().AsTask();
        await terminalPullStarted.Task;
        Assert.False(terminalMove.IsCompleted);

        terminalGate.SetResult();
        Assert.True(await terminalMove);
        Assert.Contains(
            spyStore.StoredMessages,
            message => message.Contents.OfType<FunctionResultContent>()
                .Any(result => result.CallId == "call-shell-1"));

        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task NUpdates_EachPersistedExactlyOnce()
    {
        // Four updates forming four distinct messages via alternating role transitions:
        //   u0: assistant FunctionCallContent("c0")   → message[0]
        //   u1: tool    FunctionResultContent("c0")   → message[1]
        //   u2: assistant FunctionCallContent("c1")   → message[2]
        //   u3: tool    FunctionResultContent("c1")   → message[3]  (finish reason)
        //
        // Persistence cadence:
        //   after u1: stableCount=1 → persist message[0]
        //   after u2: stableCount=2 → persist message[1]
        //   after u3: stableCount=4 → persist messages[2,3]
        //
        // Total stored messages = 4, each appearing exactly once.
        const int n = 4;
        var spyStore = new SpyAgentPersistenceStore();
        var updates = new ChatResponseUpdate[]
        {
            new() { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c0", "tool", null)] },
            new() { Role = ChatRole.Tool,      Contents = [new FunctionResultContent("c0", "r0")] },
            new() { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c1", "tool", null)] },
            new() { Role = ChatRole.Tool,      Contents = [new FunctionResultContent("c1", "r1")], FinishReason = ChatFinishReason.Stop },
        };

        var (middleware, session) = CreateMiddleware(spyStore, updates);
        await ConsumeAsync(middleware, session);

        Assert.Equal(n, spyStore.StoredMessages.Count);
        Assert.Equal(ChatRole.Assistant, spyStore.StoredMessages[0].Role);
        Assert.Equal(ChatRole.Tool,      spyStore.StoredMessages[1].Role);
        Assert.Equal(ChatRole.Assistant, spyStore.StoredMessages[2].Role);
        Assert.Equal(ChatRole.Tool,      spyStore.StoredMessages[3].Role);
        var runIds = spyStore.StoredMessages.Select(message =>
            message.AdditionalProperties?[StreamingPersistenceMiddleware.AssistantRunIdProperty]?.ToString()).ToArray();
        Assert.All(runIds, id => Assert.False(string.IsNullOrWhiteSpace(id)));
        Assert.Single(runIds.Distinct());
        var restored = spyStore.StoredMessages.Select(message =>
            JsonSerializer.Deserialize<ChatMessage>(
                JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions),
                AIJsonUtilities.DefaultOptions)!).ToArray();
        Assert.All(restored, message => Assert.Equal(runIds[0],
            message.AdditionalProperties?[StreamingPersistenceMiddleware.AssistantRunIdProperty]?.ToString()));
    }

    [Fact]
    public async Task AllUpdatesYieldedToConsumer_Regardless()
    {
        const int n = 5;
        var spyStore = new SpyAgentPersistenceStore();
        var updates = Enumerable.Range(0, n)
            .Select(i => MakeUpdate($"msg-{i}", finishReason: i == n - 1 ? "stop" : null))
            .ToArray();

        var (middleware, session) = CreateMiddleware(spyStore, updates);
        var received = await ConsumeAsync(middleware, session);

        Assert.Equal(n, received.Count);
        for (var i = 0; i < n; i++)
        {
            Assert.Equal($"msg-{i}", string.Concat(received[i].Contents.OfType<TextContent>().Select(c => c.Text)));
        }
    }

    [Fact]
    public async Task EmptyStream_NoPersistenceCalls()
    {
        var spyStore = new SpyAgentPersistenceStore();
        var (middleware, session) = CreateMiddleware(spyStore, []);

        await ConsumeAsync(middleware, session);

        Assert.Equal(0, spyStore.StoreCallCount);
    }

    [Fact]
    public async Task GetService_PropagatesInward()
    {
        var spyStore = new SpyAgentPersistenceStore();
        var innerClient = new ServiceExposingChatClient();
        var provider = CreateProvider(spyStore);
        var middleware = new StreamingPersistenceMiddleware(innerClient, provider, spyStore);

        var result = middleware.GetService(typeof(ServiceExposingChatClient));

        Assert.Same(innerClient, result);
    }

    [Fact]
    public void GetService_ReturnsSelf()
    {
        var spyStore = new SpyAgentPersistenceStore();
        var provider = CreateProvider(spyStore);
        var middleware = new StreamingPersistenceMiddleware(new EmptyChatClient(), provider, spyStore);

        var result = middleware.GetService(typeof(StreamingPersistenceMiddleware));

        Assert.Same(middleware, result);
    }

    [Fact]
    public async Task SetCurrentSession_UsedForStoreWrites()
    {
        var spyStore = new SpyAgentPersistenceStore();
        var (middleware, session) = CreateMiddleware(spyStore, [
            MakeUpdate("text", finishReason: "stop"),
        ]);

        await ConsumeAsync(middleware, session);

        Assert.Single(spyStore.StoredAgents);
        Assert.Equal(AgentSessionId, spyStore.StoredAgents[0].AgentSessionId);
    }

    [Fact]
    public async Task CancellationOfConsumer_DoesNotAbortInFlightPersistence()
    {
        // Arrange: three role-alternating updates forming three messages.
        //   u0: assistant FunctionCallContent("c0") → message[0]
        //   u1: tool    FunctionResultContent("c0") → message[1]   (stableCount=1 after u1 → message[0] persisted)
        //   u2: assistant text "final" (will not arrive — consumer cancels first)
        //
        // When u1 is processed by the middleware, message[0] is stable and is persisted using
        // CancellationToken.None. The consumer then cancels its token. The next MoveNextAsync
        // on the inner enumerator throws OperationCanceledException. Message[0] is already in
        // the store and must not be removed by the cancellation.
        var spyStore = new SpyAgentPersistenceStore();
        var updates = new ChatResponseUpdate[]
        {
            new() { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c0", "tool", null)] },
            new() { Role = ChatRole.Tool,      Contents = [new FunctionResultContent("c0", "result")] },
            new() { Role = ChatRole.Assistant, Contents = [new TextContent("final")], FinishReason = ChatFinishReason.Stop },
        };

        var provider = CreateProvider(spyStore);
        var inner = new StaticChatClient(updates);
        var middleware = new StreamingPersistenceMiddleware(inner, provider, spyStore);
        var session = CreateSession(provider);
        middleware.SetCurrentSession(session);

        using var cts = new CancellationTokenSource();

        var enumerator = middleware.GetStreamingResponseAsync([], null, cts.Token)
            .GetAsyncEnumerator(cts.Token);

        // Consume u0 — 1 message, stableCount = 0, nothing persisted yet.
        await enumerator.MoveNextAsync();
        Assert.Equal(0, spyStore.StoreCallCount);

        // Consume u1 — 2 messages, stableCount = 1; message[0] is persisted with CancellationToken.None.
        await enumerator.MoveNextAsync();
        Assert.Single(spyStore.StoredMessages);

        // Cancel the consumer token — the already-persisted message must remain in the store.
        await cts.CancelAsync();

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
        }
        finally
        {
            await enumerator.DisposeAsync();
        }

        // The stable call remains durable and cleanup stores only the already accepted result.
        Assert.Equal(2, spyStore.StoreCallCount);
        Assert.Equal(ChatRole.Assistant, spyStore.StoredMessages[0].Role);
        Assert.Contains(spyStore.StoredMessages[0].Contents, c => c is FunctionCallContent fc && fc.CallId == "c0");
        Assert.Equal("result", Assert.IsType<FunctionResultContent>(
            Assert.Single(spyStore.StoredMessages[1].Contents)).Result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlyDisposal_FlushesAcceptedTailOffForegroundWithoutAnotherPull(bool cancel)
    {
        using var pump = new AgentChatForegroundContextTests.SingleThreadPump(installSynchronizationContext: true);
        await pump.PostAsync(async () =>
        {
            var store = new SpyAgentPersistenceStore
            {
                AfterStore = (_, token) =>
                {
                    Assert.Null(SynchronizationContext.Current);
                    Assert.False(token.CanBeCanceled);
                },
            };
            var (middleware, _) = CreateMiddleware(store,
                [MakeUpdate("accepted"), MakeUpdate("must not pull", "stop")]);
            using var cts = new CancellationTokenSource();
            await using (var reader = middleware.GetStreamingResponseAsync([], cancellationToken: cts.Token).GetAsyncEnumerator())
            {
                Assert.True(await reader.MoveNextAsync());
                Assert.Empty(store.StoredMessages);
                if (cancel) await cts.CancelAsync();
            }
            Assert.Equal("accepted", GetText(Assert.Single(store.StoredMessages)));
            Assert.Equal(1, middleware.AcceptedUpdates);
            return true;
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ProviderFault_FlushesAcceptedTailAndPreservesPrimaryFailure(bool committedThenFailed, bool disposeFails)
    {
        var providerFailure = new InvalidOperationException("provider");
        var appendFailure = new IOException("append reported failure after commit");
        var disposalFailure = new IOException("provider disposal");
        var store = new SpyAgentPersistenceStore
        {
            AfterStore = (request, _) =>
            {
                if (committedThenFailed && GetText(Assert.Single(request.NewMessages!)) == "tail")
                    throw appendFailure;
            },
        };
        var provider = CreateProvider(store);
        var inner = new FaultingTailChatClient(
            [new() { MessageId = "stable", Contents = [new TextContent("stable")] },
             new() { MessageId = "tail", Contents = [new TextContent("tail")] }], providerFailure,
             disposeFails ? disposalFailure : null);
        var middleware = new StreamingPersistenceMiddleware(inner, provider, store);
        var session = CreateSession(provider);
        middleware.SetCurrentSession(session);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => ConsumeAsync(middleware, session));
        Assert.Same(providerFailure, thrown);
        var cleanup = thrown.Data[StreamingPersistenceMiddleware.SecondaryCleanupExceptionDataKey];
        if (committedThenFailed && disposeFails)
            Assert.Equal<Exception>([appendFailure, disposalFailure], Assert.IsType<AggregateException>(cleanup).InnerExceptions);
        else
            Assert.Same(committedThenFailed ? appendFailure : disposeFails ? disposalFailure : null, cleanup);
        Assert.Equal(["stable", "tail"], store.StoredMessages.Select(GetText));
        Assert.Equal(2, store.StoreCallCount);
    }

    [Fact]
    public async Task FailedBoundaryAppend_IsNotRetriedAndLaterMessageIsNotWrittenOutOfOrder()
    {
        var failure = new IOException("uncertain append");
        var store = new SpyAgentPersistenceStore { AfterStore = (_, _) => throw failure };
        var (middleware, session) = CreateMiddleware(store,
            [new() { MessageId = "one", Contents = [new TextContent("first")] },
             new() { MessageId = "two", Contents = [new TextContent("second")] }]);

        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => ConsumeAsync(middleware, session)));
        Assert.Equal("first", GetText(Assert.Single(store.StoredMessages)));
        Assert.Equal(1, store.StoreCallCount);
    }

    [Fact]
    public async Task EarlyDisposal_AfterTerminalReopen_WritesOnlyTheUncommittedSuffix()
    {
        var store = new SpyAgentPersistenceStore();
        var (middleware, _) = CreateMiddleware(store,
            [new() { Role = ChatRole.Tool, MessageId = "tool", Contents = [new TextContent("first")], FinishReason = ChatFinishReason.Stop },
             new() { Contents = [new TextContent(" suffix")] }]);
        await using (var reader = middleware.GetStreamingResponseAsync([]).GetAsyncEnumerator())
        {
            Assert.True(await reader.MoveNextAsync());
            Assert.True(await reader.MoveNextAsync());
            Assert.Single(store.StoredMessages);
        }
        Assert.Equal(["first", " suffix"], store.StoredMessages.Select(GetText));
        Assert.All(store.StoredMessages, message =>
        {
            Assert.Equal("tool", message.MessageId);
            Assert.Equal(ChatRole.Tool, message.Role);
        });
    }

    [Fact]
    public async Task NullStore_NoException()
    {
        var nullStore = NullAgentPersistenceStore.Instance;
        var (middleware, session) = CreateMiddleware(nullStore, [
            MakeUpdate("hello", finishReason: "stop"),
        ]);

        // Should complete without throwing.
        await ConsumeAsync(middleware, session);
    }

    [Fact]
    public async Task PersistMessage_WhenCreatedAtIsNull_SetsCreatedAtBeforeStoring()
    {
        var spyStore = new SpyAgentPersistenceStore();
        var (middleware, session) = CreateMiddleware(spyStore, [
            MakeUpdate("hello", finishReason: "stop"),
        ]);

        await ConsumeAsync(middleware, session);

        var message = Assert.Single(spyStore.StoredMessages);
        Assert.NotNull(message.CreatedAt);
    }

    [Fact]
    public async Task PersistMessage_WhenCreatedAtIsSet_PreservesOriginalValue()
    {
        var expected = new DateTimeOffset(2026, 7, 1, 12, 30, 0, TimeSpan.Zero);
        var spyStore = new SpyAgentPersistenceStore();
        var (middleware, session) = CreateMiddleware(spyStore, [
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("hello")],
                CreatedAt = expected,
                FinishReason = ChatFinishReason.Stop,
            },
        ]);

        await ConsumeAsync(middleware, session);

        var message = Assert.Single(spyStore.StoredMessages);
        Assert.Equal(expected, message.CreatedAt);
    }

    [Theory]
    [InlineData(null, "final reply", "final reply")]
    [InlineData("final ", "final reply", "final reply")]
    [InlineData("final reply", "final reply", "final reply")]
    [InlineData("streamed text", "rewritten final", "streamed text")]
    public async Task NoToolTurn_FinalAssistantMessage_IsRetainedInPersistedHistory(
        string? streamed, string final, string expectedText)
    {
        // Issue #1103: End-to-end for a plain no-tool turn — the CopilotSdkStreamAdapter now
        // emits a terminal ChatResponseUpdate carrying FinishReason on SessionIdleEvent, so the
        // single assistant message of the turn is treated as stable and persisted. Previously
        // the final message was dropped from persisted history (Count == 1 → stableCount == 0).
        var channel = System.Threading.Channels.Channel.CreateUnbounded<GitHub.Copilot.SessionEvent>();
        if (streamed is not null)
        {
            channel.Writer.TryWrite(new GitHub.Copilot.AssistantMessageDeltaEvent
            {
                Data = new GitHub.Copilot.AssistantMessageDeltaData { DeltaContent = streamed, MessageId = "msg-1" },
            });
        }
        channel.Writer.TryWrite(new GitHub.Copilot.AssistantMessageEvent
        {
            Data = new GitHub.Copilot.AssistantMessageData { Content = final, MessageId = "msg-1" },
        });
        channel.Writer.TryWrite(new GitHub.Copilot.SessionIdleEvent
        {
            Data = new GitHub.Copilot.SessionIdleData { Aborted = false },
        });
        channel.Writer.Complete();

        var adapterUpdates = new List<ChatResponseUpdate>();
        await foreach (var update in CopilotSdkStreamAdapter.TranslateCopilotSdkSessionEvents(channel.Reader, CancellationToken.None))
        {
            adapterUpdates.Add(update);
        }

        var spyStore = new SpyAgentPersistenceStore();
        var (middleware, session) = CreateMiddleware(spyStore, adapterUpdates.ToArray());

        await ConsumeAsync(middleware, session);

        var stored = Assert.Single(spyStore.StoredMessages);
        Assert.Equal(ChatRole.Assistant, stored.Role);
        Assert.Equal(expectedText, GetText(stored));
    }

    [Fact]
    public async Task StreamingPersistenceMiddleware_CoalescingRunsOffCapturedSynchronizationContext()
    {
        // #1327: when consumed from a thread carrying a (UI-like) SynchronizationContext, the
        // inner-stream enumeration + ToChatResponse coalescing must run off that context (on the
        // thread pool), never on the captured context.
        using var pump = new AgentChatForegroundContextTests.SingleThreadPump(installSynchronizationContext: true);
        var innerContexts = new ConcurrentBag<SynchronizationContext?>();
        var spyStore = new SpyAgentPersistenceStore();
        var innerClient = new ContextRecordingChatClient(RoleAlternatingUpdates(), innerContexts, storeContexts: null);

        var provider = CreateProvider(spyStore);
        var middleware = new StreamingPersistenceMiddleware(innerClient, provider, spyStore);
        var session = CreateSession(provider);
        middleware.SetCurrentSession(session);

        await pump.PostAsync(async () =>
        {
            Assert.Same(pump.Context, SynchronizationContext.Current);
            await foreach (var _ in middleware.GetStreamingResponseAsync([], null, CancellationToken.None))
            {
            }

            return true;
        });

        Assert.NotEmpty(innerContexts);
        Assert.All(innerContexts, ctx => Assert.NotSame(pump.Context, ctx));
    }

    [Fact]
    public async Task StreamingPersistenceMiddleware_PersistMessageAsyncRunsOffCapturedSynchronizationContext()
    {
        // #1327: the persistence-store write must also run off the captured (UI-like) context.
        using var pump = new AgentChatForegroundContextTests.SingleThreadPump(installSynchronizationContext: true);
        var storeContexts = new ConcurrentBag<SynchronizationContext?>();
        var spyStore = new ContextRecordingStore(storeContexts);
        var innerClient = new ContextRecordingChatClient(RoleAlternatingUpdates(), recordEnumeration: null, storeContexts: null);

        var provider = CreateProvider(spyStore);
        var middleware = new StreamingPersistenceMiddleware(innerClient, provider, spyStore);
        var session = CreateSession(provider);
        middleware.SetCurrentSession(session);

        await pump.PostAsync(async () =>
        {
            Assert.Same(pump.Context, SynchronizationContext.Current);
            await foreach (var _ in middleware.GetStreamingResponseAsync([], null, CancellationToken.None))
            {
            }

            return true;
        });

        Assert.NotEmpty(storeContexts);
        Assert.All(storeContexts, ctx => Assert.NotSame(pump.Context, ctx));
    }

    [Fact]
    public async Task StreamingPersistenceMiddleware_YieldOrdering_StableMessagePersistedBeforeNextUpdateYielded()
    {
        // #1327: after offloading, the ordering invariant must still hold — when message N
        // becomes stable, StoreAsync(N) completes before update N+1 is returned to the consumer.
        var spyStore = new SpyAgentPersistenceStore();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingClient = new GatingChatClient(gate, [
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c1", "tool", null)] },
            new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", "result")] },
        ]);

        var provider = CreateProvider(spyStore);
        var middleware = new StreamingPersistenceMiddleware(blockingClient, provider, spyStore);
        var frameworkSession = CreateSession(provider);
        middleware.SetCurrentSession(frameworkSession);

        var enumerator = middleware.GetStreamingResponseAsync([], null, CancellationToken.None)
            .GetAsyncEnumerator(CancellationToken.None);

        await enumerator.MoveNextAsync();
        Assert.Empty(spyStore.StoredMessages);

        gate.SetResult();
        await enumerator.MoveNextAsync();

        // The stable message[0] is durable before update[1] is observed by the consumer.
        Assert.Single(spyStore.StoredMessages);
        Assert.Equal(ChatRole.Assistant, spyStore.StoredMessages[0].Role);

        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task StreamingPersistenceMiddleware_CancellationTokenPropagates_ToInnerEnumerationAndPump()
    {
        // #1327: when the caller cancels, the offloaded work observes cancellation on the inner
        // enumeration and the consumer's MoveNextAsync surfaces an OperationCanceledException.
        var spyStore = new SpyAgentPersistenceStore();
        var innerClient = new CancellationObservingChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("first")] });

        var provider = CreateProvider(spyStore);
        var middleware = new StreamingPersistenceMiddleware(innerClient, provider, spyStore);
        var session = CreateSession(provider);
        middleware.SetCurrentSession(session);

        using var cts = new CancellationTokenSource();
        var enumerator = middleware.GetStreamingResponseAsync([], null, cts.Token)
            .GetAsyncEnumerator(cts.Token);

        Assert.True(await enumerator.MoveNextAsync());

        var pending = enumerator.MoveNextAsync();
        await innerClient.EnumerationBlocked;
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.True(innerClient.InnerObservedCancellation);

        await enumerator.DisposeAsync();
    }

    private static ChatResponseUpdate[] RoleAlternatingUpdates() =>
    [
        new() { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c0", "tool", null)] },
        new() { Role = ChatRole.Tool,      Contents = [new FunctionResultContent("c0", "r0")] },
        new() { Role = ChatRole.Assistant, Contents = [new TextContent("final")], FinishReason = ChatFinishReason.Stop },
    ];

    private static (StreamingPersistenceMiddleware Middleware, AgentSession Session) CreateMiddleware(
        IAgentPersistenceStore store,
        ChatResponseUpdate[] updates)
    {
        var provider = CreateProvider(store);
        var inner = new StaticChatClient(updates);
        var middleware = new StreamingPersistenceMiddleware(inner, provider, store);
        var session = CreateSession(provider);
        middleware.SetCurrentSession(session);
        return (middleware, session);
    }

    private static IncrementalPersistenceChatHistoryProvider CreateProvider(IAgentPersistenceStore store)
    {
        var provider = new IncrementalPersistenceChatHistoryProvider(agentDefinition: null, store: store);
        provider.SetSessionSerializer((_, _) =>
            ValueTask.FromResult(BsonDocument.Parse("{}")));
        provider.SetAgentSessionId(null, AgentSessionId);
        return provider;
    }

    private static AgentSession CreateSession(IncrementalPersistenceChatHistoryProvider provider)
    {
        var session = new TestAgentSession();
        provider.SetAgentSessionId(session, AgentSessionId);
        return session;
    }

    private static ChatResponseUpdate MakeUpdate(string text, string? finishReason = null)
    {
        return new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent(text)],
            FinishReason = finishReason is not null ? new ChatFinishReason(finishReason) : null,
        };
    }

    private static async Task<List<ChatResponseUpdate>> ConsumeAsync(
        StreamingPersistenceMiddleware middleware,
        AgentSession session)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in middleware.GetStreamingResponseAsync([], null, CancellationToken.None))
        {
            updates.Add(update);
        }

        return updates;
    }

    private static string GetText(ChatMessage message)
        => string.Concat(message.Contents.OfType<TextContent>().Select(c => c.Text));

    private sealed class TestAgentSession : AgentSession
    {
    }

    private sealed class SpyAgentPersistenceStore : IAgentPersistenceStore
    {
        private readonly List<ChatMessage> storedMessages = [];
        private readonly List<PersistedAgent> storedAgents = [];

        public int StoreCallCount { get; private set; }
        public Action<StoreRequestAgent, CancellationToken>? AfterStore { get; init; }

        public IReadOnlyList<ChatMessage> StoredMessages => this.storedMessages;

        public IReadOnlyList<PersistedAgent> StoredAgents => this.storedAgents;

        public ValueTask StoreAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
        {
            StoreCallCount++;
            this.storedAgents.Add(request.Agent);
            if (request.NewMessages is not null)
            {
                this.storedMessages.AddRange(request.NewMessages);
            }

            this.AfterStore?.Invoke(request, cancellationToken);
            return ValueTask.CompletedTask;
        }

        public ValueTask<PersistedAgent?> RestoreAsync(RestoreRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<PersistedAgent?>(null);

        public ValueTask<ChatMessage[]> ReadMessagesAsync(ReadMessagesRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Array.Empty<ChatMessage>());

        public ValueTask AddSubAgentLinkAsync(string parentSessionId, string childSessionId, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(string parentSessionId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentSessionId>>(Array.Empty<AgentSessionId>());
    }

    /// <summary>A chat client that yields a fixed list of updates.</summary>
    private sealed class StaticChatClient : IChatClient
    {
        private readonly ChatResponseUpdate[] updates;

        public StaticChatClient(ChatResponseUpdate[] updates) => this.updates = updates;

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in this.updates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return update;
            }

            await Task.CompletedTask;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse([]));

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(IChatClient) ? this : null;

        public void Dispose() { }
    }

    private sealed class FaultingTailChatClient(ChatResponseUpdate[] updates, Exception failure, Exception? disposalFailure)
        : IChatClient, IAsyncEnumerable<ChatResponseUpdate>, IAsyncEnumerator<ChatResponseUpdate>
    {
        private int index = -1;
        public ChatResponseUpdate Current => updates[this.index];
        public ValueTask<bool> MoveNextAsync() => ++this.index < updates.Length
            ? ValueTask.FromResult(true) : ValueTask.FromException<bool>(failure);
        public ValueTask DisposeAsync() => disposalFailure is null ? ValueTask.CompletedTask : ValueTask.FromException(disposalFailure);
        public IAsyncEnumerator<ChatResponseUpdate> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => this;
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>A chat client that blocks between update[0] and update[1] until a gate is opened.</summary>
    private sealed class GatingChatClient : IChatClient
    {
        private readonly TaskCompletionSource gate;
        private readonly ChatResponseUpdate[] updates;

        public GatingChatClient(TaskCompletionSource gate, ChatResponseUpdate[] updates)
        {
            this.gate = gate;
            this.updates = updates;
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (this.updates.Length > 0)
            {
                yield return this.updates[0];
            }

            await this.gate.Task.WaitAsync(cancellationToken);

            for (var i = 1; i < this.updates.Length; i++)
            {
                yield return this.updates[i];
            }
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse([]));

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(IChatClient) ? this : null;

        public void Dispose() { }
    }

    private sealed class TerminalGatingChatClient : IChatClient
    {
        private readonly TaskCompletionSource terminalGate;
        private readonly TaskCompletionSource terminalPullStarted;
        private readonly ChatResponseUpdate[] updates;

        public TerminalGatingChatClient(
            TaskCompletionSource terminalGate,
            TaskCompletionSource terminalPullStarted,
            ChatResponseUpdate[] updates)
        {
            this.terminalGate = terminalGate;
            this.terminalPullStarted = terminalPullStarted;
            this.updates = updates;
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return this.updates[0];
            yield return this.updates[1];

            this.terminalPullStarted.SetResult();
            await this.terminalGate.Task.WaitAsync(cancellationToken);
            yield return this.updates[2];
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse([]));

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(IChatClient) ? this : null;

        public void Dispose() { }
    }

    private sealed class ServiceExposingChatClient : IChatClient
    {
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => AsyncEnumerable.Empty<ChatResponseUpdate>();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse([]));

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ServiceExposingChatClient) ? this : null;

        public void Dispose() { }
    }

    private sealed class EmptyChatClient : IChatClient
    {
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => AsyncEnumerable.Empty<ChatResponseUpdate>();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse([]));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    /// <summary>
    /// A chat client that records <see cref="SynchronizationContext.Current"/> at the point each
    /// update is produced (i.e. where the middleware's inner enumeration + coalescing runs).
    /// </summary>
    private sealed class ContextRecordingChatClient : IChatClient
    {
        private readonly ChatResponseUpdate[] updates;
        private readonly ConcurrentBag<SynchronizationContext?>? recordEnumeration;

        public ContextRecordingChatClient(
            ChatResponseUpdate[] updates,
            ConcurrentBag<SynchronizationContext?>? recordEnumeration,
            ConcurrentBag<SynchronizationContext?>? storeContexts)
        {
            this.updates = updates;
            this.recordEnumeration = recordEnumeration;
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in this.updates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                this.recordEnumeration?.Add(SynchronizationContext.Current);
                yield return update;
            }

            await Task.CompletedTask;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse([]));

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(IChatClient) ? this : null;

        public void Dispose() { }
    }

    /// <summary>
    /// A persistence store that records <see cref="SynchronizationContext.Current"/> at each write.
    /// </summary>
    private sealed class ContextRecordingStore : IAgentPersistenceStore
    {
        private readonly ConcurrentBag<SynchronizationContext?> contexts;

        public ContextRecordingStore(ConcurrentBag<SynchronizationContext?> contexts)
            => this.contexts = contexts;

        public ValueTask StoreAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
        {
            this.contexts.Add(SynchronizationContext.Current);
            return ValueTask.CompletedTask;
        }

        public ValueTask<PersistedAgent?> RestoreAsync(RestoreRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<PersistedAgent?>(null);

        public ValueTask<ChatMessage[]> ReadMessagesAsync(ReadMessagesRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Array.Empty<ChatMessage>());

        public ValueTask AddSubAgentLinkAsync(string parentSessionId, string childSessionId, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(string parentSessionId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentSessionId>>(Array.Empty<AgentSessionId>());
    }

    /// <summary>
    /// Yields one update, then blocks (event-driven) until its enumeration token is cancelled,
    /// recording that the inner enumeration observed the cancellation.
    /// </summary>
    private sealed class CancellationObservingChatClient : IChatClient
    {
        private readonly ChatResponseUpdate first;
        private readonly TaskCompletionSource enumerationBlocked =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationObservingChatClient(ChatResponseUpdate first) => this.first = first;

        public bool InnerObservedCancellation { get; private set; }

        public Task EnumerationBlocked => this.enumerationBlocked.Task;

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return this.first;

            var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (cancellationToken.Register(() => wait.TrySetResult()))
            {
                this.enumerationBlocked.TrySetResult();
                await wait.Task.ConfigureAwait(false);
            }

            this.InnerObservedCancellation = cancellationToken.IsCancellationRequested;
            cancellationToken.ThrowIfCancellationRequested();
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse([]));

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(IChatClient) ? this : null;

        public void Dispose() { }
    }
}
