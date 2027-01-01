using AgentSchema;
using Microsoft.Extensions.AI;
using System.Collections.Specialized;
using static Phantom.Workspaces.Llm.Tests.AgentChatForegroundContextTests;

namespace Phantom.Workspaces.Llm.Tests;

public class AgentChatHistoryPromotionTests
{
    [Theory]
    [InlineData(64)]
    [InlineData(128)]
    public async Task ProviderPull_GrowingMessageVisitsEachInputOnceAndKeepsPublishedSnapshots(int count)
    {
        using var pump = new SingleThreadPump(installSynchronizationContext: true);
        await pump.PostAsync(async () =>
        {
            var client = new DeterministicTestChatClient();
            var stream = client.EnqueueStreamingResponse(isReady: false);
            await using var chat = await CreateChatAsync(client,
                new SynchronizationContextTaskScheduler(SynchronizationContext.Current!));
            var observed = Enumerable.Range(0, count).Select(_ =>
                new TaskCompletionSource<AgentChatHistoryItem>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += (_, change) =>
            {
                if (change.NewItems is null) return;
                foreach (AgentChatRunningItem run in change.NewItems)
                    run.Items.CollectionChanged += (_, _) =>
                    {
                        if (run.Items.Count == 1 && run.Items[0].Contents.Count is > 0 and var size && size <= count)
                            observed[size - 1].TrySetResult(run.Items[0]);
                    };
            };
            var args = Enumerable.Range(0, count).Select(index =>
                new Dictionary<string, object?> { ["index"] = index }).ToArray();
            var updates = args.Select((value, index) => stream.EnqueueUpdate(new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                MessageId = "growing",
                Contents = [new FunctionCallContent($"call-{index}", "tool", value)],
            }, isReady: false)).ToArray();
            var eof = stream.Complete(isReady: false);
            chat.EnqueueUserMessage("hi");
            stream.MarkReady();
            for (var i = 0; i < count; i++)
            {
                updates[i].MarkReady();
                await observed[i].Task.WaitAsync(TimeSpan.FromSeconds(10));
                args[i]["index"] = -1;
            }
            Assert.Single(chat.History);
            Assert.Equal(count, chat.StreamingAcceptedUpdates);
            Assert.Equal(count, chat.StreamingContentVisits);
            Assert.Equal(0, Assert.IsType<FunctionCallContent>(Assert.Single((await observed[0].Task).Contents)).Arguments!["index"]);
            eof.MarkReady();
            await WaitForRunningItemsEmptyAsync(chat.RunningItems);
            Assert.Equal(2, chat.History.Count);
            var calls = chat.History[1].Contents.Cast<FunctionCallContent>().ToArray();
            Assert.Equal(Enumerable.Range(0, count).Select(i => $"call-{i}"), calls.Select(call => call.CallId));
            Assert.Equal(Enumerable.Range(0, count).Cast<object>(), calls.Select(call => call.Arguments!["index"]));
            return true;
        });
    }

    [Fact]
    public async Task ProviderPull_ReusePlaceholderWithoutPromotingAnOpenResult_ThenDrainInOrder()
    {
        using var pump = new SingleThreadPump(installSynchronizationContext: true);
        await pump.PostAsync(async () =>
        {
            var client = new DeterministicTestChatClient();
            var stream = client.EnqueueStreamingResponse(isReady: false);
            await using var chat = await CreateChatAsync(client,
                new SynchronizationContextTaskScheduler(SynchronizationContext.Current!));
            stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("a", "tool")]));
            stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Tool, [new FunctionResultContent("b", "B")])
                { MessageId = "results" });
            var second = stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Tool, [new FunctionResultContent("a", "A")])
                { MessageId = "results" }, isReady: false);
            var finish = stream.EnqueueUpdate(new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop }, isReady: false);
            var eof = stream.Complete(isReady: false);
            chat.EnqueueUserMessage("hi");
            stream.MarkReady();
            await WaitForRunningItemCountAsync(chat.RunningItems, 1, "active run");
            var running = chat.RunningItems[0].Items;
            await WaitForRunningItemCountAsync(running, 3, "tool result and placeholder");
            var originalResult = running[1];
            var placeholder = running[2];
            var extended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            running.CollectionChanged += (_, _) =>
            {
                if (running.Count == 3 && running[1].Contents.Count == 2) extended.TrySetResult();
            };
            second.MarkReady();
            await extended.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(placeholder, running[2]);
            Assert.Empty(placeholder.Contents);
            Assert.Single(originalResult.Contents);
            Assert.Equal(2, chat.History.Count);
            Assert.Same(running[0], chat.History[1]);
            finish.MarkReady();
            await WaitForRunningItemCountAsync(running, 2, "metadata-only terminal retires placeholder");
            eof.MarkReady();
            await WaitForRunningItemsEmptyAsync(chat.RunningItems);
            Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool], chat.History.Select(item => item.Role));
            Assert.Equal(["b", "a"], chat.History[2].Contents.Cast<FunctionResultContent>().Select(result => result.CallId));
            Assert.Equal(4, chat.StreamingAcceptedUpdates);
            Assert.Equal(3, chat.StreamingContentVisits);
            return true;
        });
    }

    [Fact]
    public async Task ProviderPull_SteeringSplitsOtherwiseMatchingUpdatesInHistoryOrder()
    {
        using var pump = new SingleThreadPump(installSynchronizationContext: true);
        await pump.PostAsync(async () =>
        {
            var client = new DeterministicTestChatClient();
            var queue = new AgentInputQueueManager();
            var middleware = new ToolResultSteeringMiddleware(client, queue);
            var stream = client.EnqueueStreamingResponse(isReady: false);
            await using var chat = await CreateChatAsync(middleware,
                new SynchronizationContextTaskScheduler(SynchronizationContext.Current!));
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ChatResponse>? lateSteering = null;
            ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += (_, change) =>
            {
                if (change.NewItems is null) return;
                foreach (AgentChatRunningItem run in change.NewItems)
                    run.Items.CollectionChanged += (_, _) =>
                    {
                        if (run.Items.Count == 1 && GetText(run.Items[0]) == "before") first.TrySetResult();
                        if (run.Items.Count == 0 && lateSteering is null)
                        {
                            queue.Enqueue(queue.ImmediateQueue,
                                [new AgentInputItem { Messages = [new ChatMessage(ChatRole.User, "late")] }]);
                            client.EnqueueResponse(new ChatResponse());
                            lateSteering = middleware.GetResponseAsync(
                                [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call", "result")])]);
                        }
                    };
            };
            stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "before") { MessageId = "same" });
            var second = stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "after")
                { MessageId = "same", FinishReason = ChatFinishReason.Stop }, isReady: false);
            var eof = stream.Complete(isReady: false);
            chat.EnqueueUserMessage("hi");
            stream.MarkReady();
            await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
            queue.Enqueue(queue.ImmediateQueue,
                [new AgentInputItem { Messages = [new ChatMessage(ChatRole.User, "steer")] }]);
            client.EnqueueResponse(new ChatResponse());
            await middleware.GetResponseAsync(
                [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call", "result")])]);
            second.MarkReady();
            eof.MarkReady();
            await WaitForRunningItemsEmptyAsync(chat.RunningItems);
            Assert.NotNull(lateSteering);
            await lateSteering;
            Assert.Equal(["hi", "before", "steer", "after", "late"], chat.History.Select(GetText));
            return true;
        });
    }

    private const string DefaultAgentDefinitionJson =
        """
        {
          "kind": "prompt",
          "name": "echo-agent",
          "model": {
            "id": "echo",
            "provider": "echo",
            "apiType": "Echo"
          },
          "tools": []
        }
        """;

    [Fact]
    public async Task SingleMessageStream_NotInHistory_UntilTurnEnd()
    {
        // With only one streaming message no items are promoted during streaming
        // (stableCount = max(0, 1-1) = 0). The single item should only reach History at DrainAsync.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse(isReady: false);

        await using var chat = await CreateChatAsync(client);

        var update1Holder = stream.EnqueueUpdate(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("partial")] },
            isReady: false);
        var terminalHolder = stream.Complete(isReady: false);

        chat.EnqueueUserMessage("hi");

        // User message appears in history quickly.
        await WaitForHistoryCountAsync(chat.History, 1, "user message");

        // No assistant items in History yet while only one update is in flight.
        Assert.Single(chat.History);

        // Now allow the stream to complete.
        update1Holder.MarkReady();
        stream.MarkReady();
        terminalHolder.MarkReady();

        // After the turn completes, the assistant item should be in History.
        await WaitForHistoryCountAsync(chat.History, 2, "assistant item after turn end");
        Assert.Equal(2, chat.History.Count);
        Assert.Equal(ChatRole.Assistant, chat.History[1].Role);
    }

    [Fact]
    public async Task TwoMessageStream_FirstInHistory_BeforeTurnEnd()
    {
        // A three-update sequence produces three distinct messages via role transitions:
        //   update[0]: assistant text "msg-one"    → message[0]
        //   update[1]: tool FunctionResultContent  → message[1]   (creates role boundary)
        //   update[2]: assistant text "msg-two"    → message[2]   (finish reason, GATED)
        //
        // The assistant message is stable when the result arrives; the open result is not.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse(isReady: false);

        await using var chat = await CreateChatAsync(client);

        // update[0] and update[1] are immediately ready; update[2] is gated.
        stream.EnqueueUpdate(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("msg-one")] },
            isReady: true);
        stream.EnqueueUpdate(
            new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", "r1")] },
            isReady: true);
        var update3 = stream.EnqueueUpdate(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("msg-two")], FinishReason = new ChatFinishReason("stop") },
            isReady: false);
        var terminal = stream.Complete(isReady: false);

        stream.MarkReady();
        chat.EnqueueUserMessage("hi");

        await WaitForHistoryCountAsync(chat.History, 2, "user + first stable message in history");

        Assert.Equal(2, chat.History.Count);
        Assert.Equal(ChatRole.Assistant, chat.History[1].Role);
        Assert.Equal("msg-one", GetText(chat.History[1]));

        // Now let the second and third messages arrive and complete.
        update3.MarkReady();
        terminal.MarkReady();

        // After the turn ends: user + msg-one + tool-result + msg-two = 4 items.
        await WaitForHistoryCountAsync(chat.History, 4, "all items in history");
        Assert.Equal(4, chat.History.Count);
    }

    [Fact]
    public async Task PromotedItems_NotDuplicated_AfterTurnEnd()
    {
        // Three updates forming three distinct messages via role transitions:
        //   u0: assistant FunctionCallContent → message[0]
        //   u1: tool    FunctionResultContent → message[1]
        //   u2: assistant text "done"         → message[2]  (finish reason)
        //
        // Promotions happen mid-stream and in DrainAsync. After the turn ends, History must
        // contain exactly four items (user + 3 response messages) with no duplicates.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c1", "tool", null)] });
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Tool,      Contents = [new FunctionResultContent("c1", "ok")] });
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("done")], FinishReason = new ChatFinishReason("stop") });
        stream.Complete();

        await using var chat = await CreateChatAsync(client);

        chat.EnqueueUserMessage("hi");
        await WaitForHistoryCountAsync(chat.History, 4, "user + three response items");

        // Must be exactly 4 items — no duplicates from mid-stream promotions.
        Assert.Equal(4, chat.History.Count);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant],
            chat.History.Select(h => h.Role).ToArray());
        Assert.NotNull(chat.History[1].AssistantRunId);
        Assert.Equal(chat.History[1].AssistantRunId, chat.History[2].AssistantRunId);
        Assert.Equal(chat.History[1].AssistantRunId, chat.History[3].AssistantRunId);
    }

    [Fact]
    public async Task CompleteRunningItem_SkipsAlreadyPromoted()
    {
        // All items should be promoted via PromoteItemsToHistory before CompleteRunningItem runs.
        // CompleteRunningItem should not add them again.
        // Use three role-alternating updates to produce three separate messages:
        //   u0: assistant FunctionCallContent → message[0]
        //   u1: tool    FunctionResultContent → message[1]
        //   u2: assistant text "done"         → message[2]  (finish reason)
        // The conflator pre-promotes items mid-stream; DrainAsync promotes the remainder.
        // CompleteRunningItem finds an empty running item and adds nothing to History.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c1", "tool", null)] });
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Tool,      Contents = [new FunctionResultContent("c1", "ok")] });
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("done")], FinishReason = new ChatFinishReason("stop") });
        stream.Complete();

        await using var chat = await CreateChatAsync(client);

        chat.EnqueueUserMessage("hi");
        await WaitForHistoryCountAsync(chat.History, 4, "turn complete");

        // Exactly 4 items: user + 3 response messages — CompleteRunningItem must not have re-added any.
        Assert.Equal(4, chat.History.Count);
        Assert.Equal(ChatRole.User,      chat.History[0].Role);
        Assert.Equal(ChatRole.Assistant, chat.History[1].Role);
        Assert.Equal(ChatRole.Tool,      chat.History[2].Role);
        Assert.Equal(ChatRole.Assistant, chat.History[3].Role);
        Assert.Equal("done", GetText(chat.History[3]));
    }

    [Fact]
    public async Task MultiMessageStream_IncrementalPromotion()
    {
        // Two pairs of role-alternating updates are promoted in two separate incremental steps,
        // followed by a gated final message at turn end.
        //
        // Pair 1 (u0+u1 immediately ready):
        //   u0: assistant FC("c0"), u1: tool FR("c0")
        //   → FC is sealed and promoted; FR stays open → History: user + FC = 2
        //
        // Pair 2 (u2+u3 released after step-1 verified):
        //   u2: assistant FC("c1"), u3: tool FR("c1")
        //   → FR and FC2 are sealed and promoted → History: user + FC + FR + FC2 = 4
        //
        // Final (u4 released after step-2 verified):
        //   u4: assistant "done" (finishReason=stop)
        //   → DrainAsync promotes last item → History: 6
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse(isReady: false);

        await using var chat = await CreateChatAsync(client);

        stream.EnqueueUpdate(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c0", "tool", null)] },
            isReady: true);
        stream.EnqueueUpdate(
            new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new FunctionResultContent("c0", "r0")] },
            isReady: true);

        var u2 = stream.EnqueueUpdate(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c1", "tool", null)] },
            isReady: false);
        var u3 = stream.EnqueueUpdate(
            new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", "r1")] },
            isReady: false);

        var u4 = stream.EnqueueUpdate(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("done")], FinishReason = new ChatFinishReason("stop") },
            isReady: false);
        var terminal = stream.Complete(isReady: false);

        stream.MarkReady();
        chat.EnqueueUserMessage("hi");

        await WaitForHistoryCountAsync(chat.History, 2, "step 1: user + FC promoted");
        Assert.Equal(2, chat.History.Count);

        u2.MarkReady();
        u3.MarkReady();

        await WaitForHistoryCountAsync(chat.History, 4, "step 2: + FR + FC2 promoted");
        Assert.Equal(4, chat.History.Count);

        u4.MarkReady();
        terminal.MarkReady();

        // Step 3: + "done" = 6 items after turn end.
        await WaitForHistoryCountAsync(chat.History, 6, "step 3: + done after turn end");
        Assert.Equal(6, chat.History.Count);
    }

    [Fact]
    public async Task EmptyStream_HistoryEmpty_AfterTurnEnd()
    {
        // A streaming response with zero updates must complete without throwing
        // and must not add any assistant items to History.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.Complete();

        await using var chat = await CreateChatAsync(client);
        chat.EnqueueUserMessage("hi");

        // Wait for the user message to appear in History.
        await WaitForHistoryCountAsync(chat.History, 1, "user message");

        // Wait for the running item to disappear, confirming the turn has fully completed.
        await WaitForRunningItemsEmptyAsync(chat.RunningItems);

        // No assistant items were added — History has only the user message.
        Assert.Single(chat.History);
        Assert.Equal(ChatRole.User, chat.History[0].Role);
    }

    [Fact]
    public async Task RunningItem_RetainsPromotedRunForGrouping_AfterPromotion()
    {
        // After the first two updates arrive (func-call and tool-result), the accumulator exposes a
        // blank assistant placeholder because the snapshot ends with a tool result. This produces:
        //   [assistant(func-call), tool-result, blank-placeholder]
        //   the assistant is promoted; the unsealed tool result remains in the running item
        //   running item retains the whole run for a single visible tool group
        //
        // While the third update (assistant text) is still gated, the running item must expose
        // all three items (including the blank placeholder).
        
        // Run the test body on a SingleThreadPump to avoid cross-thread enumeration issues.
        // All async continuations will resume on the pump's SynchronizationContext, so reads
        // of RunningItems/Items are serialized with UpdateRunningItem/SyncItems.
        using var pump = new SingleThreadPump(installSynchronizationContext: true);
        
        await pump.PostAsync(async () =>
        {
            var client = new DeterministicTestChatClient();
            var stream = client.EnqueueStreamingResponse(isReady: false);

            // Create chat with the foreground scheduler from the pump's SynchronizationContext
            var foregroundScheduler = new SynchronizationContextTaskScheduler(SynchronizationContext.Current!);
            await using var chat = await CreateChatAsync(client, foregroundScheduler);

            stream.EnqueueUpdate(
                new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c1", "tool")] },
                isReady: true);
            stream.EnqueueUpdate(
                new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", "result")] },
                isReady: true);
            var third = stream.EnqueueUpdate(
                new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("active")], FinishReason = new ChatFinishReason("stop") },
                isReady: false);
            var terminal = stream.Complete(isReady: false);

            stream.MarkReady();
            chat.EnqueueUserMessage("hi");

            await WaitForHistoryCountAsync(chat.History, 2, "stable call promoted");

            // Wait for the ExclusiveScheduler's UpdateRunningItem task (Step B) to complete.
            await WaitForRunningItemCountAsync(chat.RunningItems, 1, "active run");
            await WaitForRunningItemCountAsync(chat.RunningItems[0].Items, 3, "promoted run retained");

            // The awaits above resumed on the foreground SynchronizationContext, so we are
            // on the pump thread here. Reads are serialized with UpdateRunningItem / SyncItems
            // on the same ExclusiveScheduler — no race, no explicit scheduling.
            Assert.Single(chat.RunningItems);
            var runningItem = chat.RunningItems[0];
            Assert.Equal(3, runningItem.Items.Count);
            Assert.Equal(ChatRole.Assistant, runningItem.Items[0].Role);
            Assert.Equal(ChatRole.Tool, runningItem.Items[1].Role);
            Assert.Equal(runningItem.AssistantRunId, runningItem.Items[0].AssistantRunId);
            // Blank placeholder has no text content.
            Assert.Empty(string.Concat(runningItem.Items[2].Contents.OfType<TextContent>().Select(c => c.Text)));

            third.MarkReady();
            terminal.MarkReady();
            
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task AgentChat_WhenAssistantTurnHasPreambleThenToolCall_HistoryContainsBoth()
    {
        // Regression for #1221: an assistant turn that streams TextContent immediately followed by
        // a FunctionCallContent (both with MessageId = null, exactly as the Copilot adapter emits)
        // must retain BOTH the preamble text and the tool call, in that order, in History.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Here's the situation:")] });
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c1", "tool", null)], FinishReason = new ChatFinishReason("stop") });
        stream.Complete();

        await using var chat = await CreateChatAsync(client);

        chat.EnqueueUserMessage("hi");
        await WaitForHistoryCountAsync(chat.History, 2, "user + assistant preamble+tool call");

        Assert.Equal(2, chat.History.Count);
        var assistant = chat.History[1];
        Assert.Equal(ChatRole.Assistant, assistant.Role);
        Assert.Collection(
            assistant.Contents,
            c => Assert.Equal("Here's the situation:", Assert.IsType<TextContent>(c).Text),
            c => Assert.Equal("c1", Assert.IsType<FunctionCallContent>(c).CallId));
    }

    [Fact]
    public async Task AgentChat_WhenAssistantTurnStreamsMultipleTextDeltasBeforeToolCall_HistoryConcatenatesText()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("I've recovered ")] });
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("the queue state ")] });
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("and dispatched...")] });
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c1", "tool", null)], FinishReason = new ChatFinishReason("stop") });
        stream.Complete();

        await using var chat = await CreateChatAsync(client);

        chat.EnqueueUserMessage("hi");
        await WaitForHistoryCountAsync(chat.History, 2, "user + concatenated assistant text + tool call");

        Assert.Equal(2, chat.History.Count);
        var assistant = chat.History[1];
        Assert.Collection(
            assistant.Contents,
            c => Assert.Equal("I've recovered the queue state and dispatched...", Assert.IsType<TextContent>(c).Text),
            c => Assert.Equal("c1", Assert.IsType<FunctionCallContent>(c).CallId));
    }

    [Fact]
    public async Task AgentChat_WhenDispatchingSubAgent_ParentHistoryRetainsPreambleText()
    {
        // Mirrors the exact reported sequence: parent streams preamble text and then dispatches a
        // sub-agent via a tool call. The parent's History must retain the preamble.
        const string Preamble = "I've recovered the queue state and dispatched the recovered in-progress item. Here's the situation:";
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent(Preamble)] });
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("dispatch1", "dispatch_sub_agent", null)], FinishReason = new ChatFinishReason("stop") });
        stream.Complete();

        await using var chat = await CreateChatAsync(client);

        chat.EnqueueUserMessage("go");
        await WaitForHistoryCountAsync(chat.History, 2, "parent history retains preamble");

        var assistant = chat.History[1];
        Assert.Equal(Preamble, GetText(assistant));
        Assert.Contains(assistant.Contents, c => c is FunctionCallContent { CallId: "dispatch1" });
    }

    [Fact]
    public async Task AgentChat_WhenAssistantTurnStreamsOnlyToolCall_HistoryContainsToolCallOnly()
    {
        // Regression guard: a tool-only turn still promotes exactly one FunctionCallContent-only
        // assistant item — no phantom text is synthesized where none was streamed.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("c1", "tool", null)], FinishReason = new ChatFinishReason("stop") });
        stream.Complete();

        await using var chat = await CreateChatAsync(client);

        chat.EnqueueUserMessage("hi");
        await WaitForHistoryCountAsync(chat.History, 2, "user + tool-only assistant");

        Assert.Equal(2, chat.History.Count);
        var assistant = chat.History[1];
        Assert.Equal(ChatRole.Assistant, assistant.Role);
        var call = Assert.IsType<FunctionCallContent>(Assert.Single(assistant.Contents));
        Assert.Equal("c1", call.CallId);
        Assert.Equal(string.Empty, GetText(assistant));
    }

    [Fact]
    public async Task AgentChat_WhenMultipleAssistantMessagesSeparatedByToolResult_HistoryHasSeparateItems()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("calling"), new FunctionCallContent("c1", "tool", null)] });
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", "ok")] });
        stream.EnqueueUpdate(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("done")], FinishReason = new ChatFinishReason("stop") });
        stream.Complete();

        await using var chat = await CreateChatAsync(client);

        chat.EnqueueUserMessage("hi");
        await WaitForHistoryCountAsync(chat.History, 4, "user + assistant(call) + tool + assistant(done)");

        Assert.Equal(4, chat.History.Count);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant],
            chat.History.Select(h => h.Role).ToArray());

        Assert.Collection(
            chat.History[1].Contents,
            c => Assert.Equal("calling", Assert.IsType<TextContent>(c).Text),
            c => Assert.Equal("c1", Assert.IsType<FunctionCallContent>(c).CallId));
        Assert.Equal("c1", Assert.IsType<FunctionResultContent>(Assert.Single(chat.History[2].Contents)).CallId);
        Assert.Equal("done", GetText(chat.History[3]));
    }

    private static async Task<AgentChat> CreateChatAsync(IChatClient client, TaskScheduler? foregroundScheduler = null)
    {
        return await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ClientOverride = client,
            DisplayNameOverride = "test",
            ForegroundScheduler = foregroundScheduler,
        });
    }

    private static async Task WaitForRunningItemsEmptyAsync(
        System.Collections.Specialized.INotifyCollectionChanged collection)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = Task.Delay(TimeSpan.FromSeconds(30));

        void OnChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (((System.Collections.ICollection)collection).Count == 0)
            {
                signal.TrySetResult();
            }
        }

        collection.CollectionChanged += OnChanged;
        try
        {
            if (((System.Collections.ICollection)collection).Count == 0)
            {
                return;
            }

            var completed = await Task.WhenAny(signal.Task, timeout);
            if (completed == timeout)
            {
                throw new TimeoutException("Timeout waiting for running items to become empty.");
            }
        }
        finally
        {
            collection.CollectionChanged -= OnChanged;
        }
    }

    private static async Task WaitForRunningItemCountAsync(
        INotifyCollectionChanged collection,
        int expectedCount,
        string description)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = Task.Delay(TimeSpan.FromSeconds(30));

        void OnChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (TryCheckCount())
            {
                signal.TrySetResult();
            }
        }

        collection.CollectionChanged += OnChanged;
        try
        {
            if (TryCheckCount())
            {
                return;
            }

            var completed = await Task.WhenAny(signal.Task, timeout);
            if (completed == timeout)
            {
                throw new TimeoutException($"Timeout waiting for {description}.");
            }
        }
        finally
        {
            collection.CollectionChanged -= OnChanged;
        }

        bool TryCheckCount()
        {
            try
            {
                return ((System.Collections.ICollection)collection).Count >= expectedCount;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    private static async Task WaitForHistoryCountAsync(
        INotifyCollectionChanged collection,
        int expectedCount,
        string description)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = Task.Delay(TimeSpan.FromSeconds(30));

        void OnChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (TryCheckCount())
            {
                signal.TrySetResult();
            }
        }

        collection.CollectionChanged += OnChanged;
        try
        {
            if (TryCheckCount())
            {
                return;
            }

            var completed = await Task.WhenAny(signal.Task, timeout);
            if (completed == timeout)
            {
                throw new TimeoutException($"Timeout waiting for {description}.");
            }
        }
        finally
        {
            collection.CollectionChanged -= OnChanged;
        }

        bool TryCheckCount()
        {
            try
            {
                return ((System.Collections.ICollection)collection).Count >= expectedCount;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    private static string GetText(AgentChatHistoryItem item)
        => string.Concat(item.Contents.OfType<TextContent>().Select(c => c.Text));
}
