using AgentSchema;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using System.Collections.ObjectModel;

namespace Phantom.Workspaces.Llm.Tests;

public abstract class AgentPersistenceStoreContractTests
{
    [Fact]
    public async Task DisplayHistory_AppendReceiptMatchesStoredOccurrencesWithoutLoadingToolBodies()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var writer = Assert.IsAssignableFrom<IAgentDisplayHistoryWriter>(store);
        Assert.True(await writer.SupportsDisplayHistoryWritesAsync());
        var display = Assert.IsAssignableFrom<IAgentDisplayHistoryStore>(store);
        var agent = CreatePersistedAgent("display-append-receipt", "display-agent");
        var original = new ChatMessage(ChatRole.Assistant, [
            new TextContent("duplicate ordinary content"),
            new FunctionCallContent("duplicate-call", "read",
                new Dictionary<string, object?> { ["complete"] = new string('p', 4096) }),
        ]);
        var first = await writer.StoreDisplayHistoryAsync(new() { Agent = agent, NewMessages = [original] });
        var second = await writer.StoreDisplayHistoryAsync(new() { Agent = agent, NewMessages = [original] });
        var firstRow = Assert.Single(first.Messages);
        var secondRow = Assert.Single(second.Messages);
        Assert.NotEqual(firstRow.Position, secondRow.Position);
        Assert.Null(Assert.IsType<FunctionCallContent>(firstRow.Message.Contents[1]).Arguments);
        var snapshot = await display.OpenDisplayHistoryAsync(new() { AgentSessionId = agent.AgentSessionId });
        try
        {
            var page = await display.ReadDisplayHistoryAsync(new() { Snapshot = snapshot });
            Assert.Equal(new[] { firstRow.Position, secondRow.Position }, page.Messages.Select(row => row.Position));
            Assert.Equal(firstRow.ToolPayloads, page.Messages[0].ToolPayloads);
            Assert.Equal(2, (await store.ReadMessagesAsync(new() { AgentSessionId = agent.AgentSessionId })).Length);
            var body = await display.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = agent.AgentSessionId,
                Payload = Assert.Single(firstRow.ToolPayloads),
            });
            Assert.Equal(4096, Assert.IsType<FunctionCallContent>(body).Arguments!["complete"]!.ToString()!.Length);
        }
        finally { await display.ReleaseDisplayHistoryAsync(snapshot); }
    }

    [Fact]
    public async Task DisplayHistory_BoundedSnapshotPreservesDuplicatesAndDefersCompleteToolBodies()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var display = Assert.IsAssignableFrom<IAgentDisplayHistoryStore>(store);
        var agent = CreatePersistedAgent("display-contract", "display-agent");
        var privateBody = "TOOL-BODY-NOT-FOR-AUTOMATIC-HYDRATION-" + new string('x', 100_000);
        ChatMessage[] messages =
        [
            new(ChatRole.User, "equal ordinary text"),
            new(ChatRole.User, "equal ordinary text"),
            new(ChatRole.Assistant, [
                new TextContent("complete ordinary text\r\n<tag>"),
                new FunctionCallContent("duplicate-call", "read", new Dictionary<string, object?> { ["body"] = privateBody })
                {
                    AdditionalProperties = new() { ["hierarchical-owner"] = "parent-owner" },
                },
            ]),
            new(ChatRole.Tool, [new FunctionResultContent("duplicate-call", privateBody)
            {
                AdditionalProperties = new() { ["completion-state"] = "failed" },
            }]),
            new(ChatRole.Assistant, "latest ordinary text"),
        ];
        await store.StoreAsync(new() { Agent = agent, NewMessages = messages });
        var snapshot = await display.OpenDisplayHistoryAsync(new() { AgentSessionId = agent.AgentSessionId });
        try
        {
            Assert.Equal(5, snapshot.Count);
            await store.StoreAsync(new() { Agent = agent, NewMessages = [new(ChatRole.User, "after snapshot")] });
            var accepted = new List<AgentDisplayHistoryMessage>();
            AgentDisplayHistoryPosition? continuation = null;
            do
            {
                var request = new ReadAgentDisplayHistoryRequest
                {
                    Snapshot = snapshot,
                    Before = continuation,
                    MaximumMessages = 2,
                    MaximumBytes = 4096,
                };
                var page = await display.ReadDisplayHistoryAsync(request);
                var retried = await display.ReadDisplayHistoryAsync(request);
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(page, AIJsonUtilities.DefaultOptions),
                    System.Text.Json.JsonSerializer.Serialize(retried, AIJsonUtilities.DefaultOptions));
                Assert.InRange(page.Messages.Length, 1, 2);
                Assert.Equal(page.Messages.OrderBy(row => row.Position.Sequence).Select(row => row.Position),
                    page.Messages.Select(row => row.Position));
                Assert.DoesNotContain(privateBody,
                    System.Text.Json.JsonSerializer.Serialize(page, AIJsonUtilities.DefaultOptions));
                Assert.Equal(0, page.LegacyPayloadBytesRead);
                accepted.InsertRange(0, page.Messages);
                continuation = page.Continuation;
            }
            while (continuation is not null);
            Assert.Equal(5, accepted.Count);
            Assert.Equal(5, accepted.Select(row => row.Position.Occurrence).Distinct().Count());
            Assert.Equal("equal ordinary text", accepted[0].Message.Text);
            Assert.Equal("equal ordinary text", accepted[1].Message.Text);
            Assert.Equal("complete ordinary text\r\n<tag>", accepted[2].Message.Text);
            Assert.Equal("latest ordinary text", accepted[^1].Message.Text);
            Assert.Null(Assert.IsType<FunctionCallContent>(accepted[2].Message.Contents[1]).Arguments);
            Assert.Null(Assert.IsType<FunctionResultContent>(accepted[3].Message.Contents[0]).Result);
            Assert.Equal("parent-owner", accepted[2].Message.Contents[1].AdditionalProperties!["hierarchical-owner"]!.ToString());
            Assert.Equal("failed", accepted[3].Message.Contents[0].AdditionalProperties!["completion-state"]!.ToString());
            var call = Assert.IsType<FunctionCallContent>(await display.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = agent.AgentSessionId,
                Payload = Assert.Single(accepted[2].ToolPayloads),
            }));
            Assert.Equal(privateBody, call.Arguments!["body"]!.ToString());
            var result = Assert.IsType<FunctionResultContent>(await display.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = agent.AgentSessionId,
                Payload = Assert.Single(accepted[3].ToolPayloads),
            }));
            Assert.Equal(privateBody, result.Result!.ToString());
            Assert.Equal(6, (await store.ReadMessagesAsync(new() { AgentSessionId = agent.AgentSessionId })).Length);
        }
        finally { await display.ReleaseDisplayHistoryAsync(snapshot); }
        await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            await display.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }));
    }

    [Fact]
    public async Task DisplayHistory_ByteBudgetAndCancellationPreserveCompleteOrdinaryMessages()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var display = Assert.IsAssignableFrom<IAgentDisplayHistoryStore>(store);
        var agent = CreatePersistedAgent("display-budget", "display-agent");
        var text = new string('o', 8192) + "\r\ncomplete";
        await store.StoreAsync(new() { Agent = agent, NewMessages = [new(ChatRole.User, text), new(ChatRole.User, text)] });
        var snapshot = await display.OpenDisplayHistoryAsync(new() { AgentSessionId = agent.AgentSessionId });
        try
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await display.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }, cancelled.Token));
            var page = await display.ReadDisplayHistoryAsync(new() { Snapshot = snapshot, MaximumBytes = 512 });
            Assert.Equal(text, Assert.Single(page.Messages).Message.Text);
            Assert.NotNull(page.Continuation);
            var older = await display.ReadDisplayHistoryAsync(new()
            {
                Snapshot = snapshot,
                Before = page.Continuation,
                MaximumBytes = 512,
            });
            Assert.Equal(text, Assert.Single(older.Messages).Message.Text);
            Assert.Null(older.Continuation);
            Assert.NotEqual(page.Messages[0].Position, older.Messages[0].Position);
        }
        finally { await display.ReleaseDisplayHistoryAsync(snapshot); }
    }

    [Fact]
    public async Task DisplayHistory_PayloadsAreFrozenAndSnapshotHandlesAreSessionScoped()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var display = Assert.IsAssignableFrom<IAgentDisplayHistoryStore>(store);
        var agent = CreatePersistedAgent("display-lifetimes", "display-agent");
        var arguments = new Dictionary<string, object?> { ["value"] = "accepted original" };
        await store.StoreAsync(new()
        {
            Agent = agent,
            NewMessages = [new(ChatRole.Assistant, [
                new TextContent("original ordinary"),
                new FunctionCallContent("call", "read", arguments),
            ])],
        });
        arguments["value"] = "changed producer";
        var snapshot = await display.OpenDisplayHistoryAsync(new() { AgentSessionId = agent.AgentSessionId });
        try
        {
            var wrongSession = snapshot with { AgentSessionId = "different-session" };
            await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
                await display.ReadDisplayHistoryAsync(new() { Snapshot = wrongSession }));
            await display.ReleaseDisplayHistoryAsync(wrongSession);
            var page = await display.ReadDisplayHistoryAsync(new() { Snapshot = snapshot });
            var row = Assert.Single(page.Messages);
            var reference = Assert.Single(row.ToolPayloads);
            await Assert.ThrowsAsync<KeyNotFoundException>(async () => await display.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = agent.AgentSessionId,
                Payload = reference with { Revision = 2 },
            }));
            await Assert.ThrowsAsync<KeyNotFoundException>(async () => await display.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = "different-session",
                Payload = reference,
            }));
            var payload = Assert.IsType<FunctionCallContent>(await display.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = agent.AgentSessionId,
                Payload = reference,
            }));
            Assert.Equal("accepted original", payload.Arguments!["value"]!.ToString());
            payload.Arguments["value"] = "changed consumer";
            row.Message.Contents[0] = new TextContent("changed consumer");
            var reread = Assert.Single((await display.ReadDisplayHistoryAsync(new() { Snapshot = snapshot })).Messages);
            Assert.Equal("original ordinary", reread.Message.Text);
            var original = Assert.IsType<FunctionCallContent>(await display.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = agent.AgentSessionId,
                Payload = reference,
            }));
            Assert.Equal("accepted original", original.Arguments!["value"]!.ToString());
        }
        finally { await display.ReleaseDisplayHistoryAsync(snapshot); }
        await display.ReleaseDisplayHistoryAsync(snapshot);
        var empty = await display.OpenDisplayHistoryAsync(new() { AgentSessionId = "empty-display" });
        try
        {
            Assert.Equal(0, empty.Count);
            var page = await display.ReadDisplayHistoryAsync(new() { Snapshot = empty });
            Assert.Empty(page.Messages);
            Assert.Null(page.Continuation);
        }
        finally { await display.ReleaseDisplayHistoryAsync(empty); }
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("failed")]
    [InlineData("idle")]
    [InlineData("unknown")]
    [InlineData("running")]
    [InlineData("completed")]
    public async Task StoreAsync_LifecycleOnlyThenTranscriptWrite_PreservesOutcomeAndHistory(string state)
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var agent = CreatePersistedAgent("lifecycle-contract", "child");
        await store.StoreAsync(new() { Agent = agent, NewMessages = [new(ChatRole.Assistant, "retained answer")] });
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = agent.AgentSessionId, SubAgentLifecycleState = state },
        });
        await store.StoreAsync(new() { Agent = agent, NewMessages = [new(ChatRole.Assistant, "later answer")] });
        var restored = await store.RestoreAsync(new() { AgentSessionId = agent.AgentSessionId });
        Assert.Equal(state, restored!.Value.SubAgentLifecycleState);
        Assert.Equal(agent.AgentDefinitionJson, restored.Value.AgentDefinitionJson);
        Assert.Equal(agent.AgentSessionJson, restored.Value.AgentSessionJson);
        var messages = await store.ReadMessagesAsync(new() { AgentSessionId = agent.AgentSessionId });
        Assert.Equal(2, messages.Length);
        Assert.Equal("retained answer", messages[0].Text);
    }

    protected abstract ValueTask<IAgentPersistenceStore> CreateStoreAsync();

    protected virtual ValueTask ResetStoreAsync()
    {
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task StoreAsync_ThenReadMessagesAsync_ReturnsStoredMessagesInOrder()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var persistedAgent = CreatePersistedAgent("session-contract-1", "contract-agent-1");
        var messages = new[]
        {
            new ChatMessage(ChatRole.User, "hello"),
            new ChatMessage(ChatRole.Assistant, "world"),
        };

        await store.StoreAsync(
            new StoreRequestAgent
            {
                Agent = persistedAgent,
                NewMessages = messages,
            },
            CancellationToken.None);

        var restoredMessages = await store.ReadMessagesAsync(
            new ReadMessagesRequest { AgentSessionId = persistedAgent.AgentSessionId },
            CancellationToken.None);

        Assert.Equal(2, restoredMessages.Length);
        Assert.Equal("hello", Assert.Single(restoredMessages[0].Contents.OfType<TextContent>()).Text);
        Assert.Equal("world", Assert.Single(restoredMessages[1].Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task StoreAsync_ThenReadMessagesAsync_PreservesUsageContentWithTokenDetails()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var persistedAgent = CreatePersistedAgent("session-contract-usage-content", "contract-agent-usage-content");
        var usageDetails = new UsageDetails
        {
            InputTokenCount = 10,
            OutputTokenCount = 5,
            TotalTokenCount = 15,
            AdditionalCounts = new()
            {
                ["copilot.sdk.reasoning_tokens"] = 2,
                ["copilot.sdk.cache_read_tokens"] = 3,
                ["copilot.sdk.cache_write_tokens"] = 4,
                ["copilot.sdk.cost_micro_usd"] = 5,
            },
        };
        var messages = new[]
        {
            new ChatMessage(ChatRole.Assistant, [new TextContent("done"), new UsageContent(usageDetails)]),
        };

        await store.StoreAsync(
            new StoreRequestAgent
            {
                Agent = persistedAgent,
                NewMessages = messages,
            },
            CancellationToken.None);

        var restoredMessages = await store.ReadMessagesAsync(
            new ReadMessagesRequest { AgentSessionId = persistedAgent.AgentSessionId },
            CancellationToken.None);

        var restoredMessage = Assert.Single(restoredMessages);
        Assert.Equal(ChatRole.Assistant, restoredMessage.Role);
        Assert.Equal("done", Assert.Single(restoredMessage.Contents.OfType<TextContent>()).Text);
        var restoredUsage = Assert.Single(restoredMessage.Contents.OfType<UsageContent>());
        Assert.Equal(10, restoredUsage.Details.InputTokenCount);
        Assert.Equal(5, restoredUsage.Details.OutputTokenCount);
        Assert.Equal(15, restoredUsage.Details.TotalTokenCount);
        var additionalCounts = restoredUsage.Details.AdditionalCounts;
        Assert.NotNull(additionalCounts);
        Assert.Equal(2, additionalCounts!["copilot.sdk.reasoning_tokens"]);
        Assert.Equal(3, additionalCounts["copilot.sdk.cache_read_tokens"]);
        Assert.Equal(4, additionalCounts["copilot.sdk.cache_write_tokens"]);
        Assert.Equal(5, additionalCounts["copilot.sdk.cost_micro_usd"]);
    }

    [Fact]
    public async Task StoreAsync_CalledTwice_AppendsMessages()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var persistedAgent = CreatePersistedAgent("session-contract-2", "contract-agent-2");

        await store.StoreAsync(
            new StoreRequestAgent
            {
                Agent = persistedAgent,
                NewMessages = [new ChatMessage(ChatRole.User, "first")],
            },
            CancellationToken.None);
        await store.StoreAsync(
            new StoreRequestAgent
            {
                Agent = persistedAgent,
                NewMessages = [new ChatMessage(ChatRole.Assistant, "second")],
            },
            CancellationToken.None);

        var restoredMessages = await store.ReadMessagesAsync(
            new ReadMessagesRequest { AgentSessionId = persistedAgent.AgentSessionId },
            CancellationToken.None);

        Assert.Equal(2, restoredMessages.Length);
        Assert.Equal("first", Assert.Single(restoredMessages[0].Contents.OfType<TextContent>()).Text);
        Assert.Equal("second", Assert.Single(restoredMessages[1].Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task StoreAsync_ThenRestoreAsync_ReturnsPersistedAgent()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var persistedAgent = CreatePersistedAgent("session-contract-3", "contract-agent-3");

        await store.StoreAsync(
            new StoreRequestAgent
            {
                Agent = persistedAgent,
                NewMessages = [],
            },
            CancellationToken.None);

        var restoredAgent = await store.RestoreAsync(
            new RestoreRequest { AgentSessionId = persistedAgent.AgentSessionId },
            CancellationToken.None);

        Assert.NotNull(restoredAgent);
        Assert.Equal(persistedAgent.AgentSessionId, restoredAgent.Value.AgentSessionId);
        Assert.Equal(persistedAgent.AgentDefinitionJson!.ToJson(), restoredAgent.Value.AgentDefinitionJson!.ToJson());
    }

    [Fact]
    public async Task StoreAsync_WhenCalledWithoutMessages_StillPersistsAgent()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var persistedAgent = CreatePersistedAgent("session-contract-4", "contract-agent-4");

        await store.StoreAsync(
            new StoreRequestAgent
            {
                Agent = persistedAgent,
            },
            CancellationToken.None);

        var restoredAgent = await store.RestoreAsync(
            new RestoreRequest { AgentSessionId = persistedAgent.AgentSessionId },
            CancellationToken.None);

        Assert.NotNull(restoredAgent);
        Assert.Equal(persistedAgent.AgentSessionId, restoredAgent.Value.AgentSessionId);
    }

    [Fact]
    public async Task ReadMessagesAsync_WhenSessionDoesNotExist_ReturnsEmpty()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();

        var restoredMessages = await store.ReadMessagesAsync(
            new ReadMessagesRequest { AgentSessionId = "does-not-exist" },
            CancellationToken.None);

        Assert.Empty(restoredMessages);
    }

    [Fact]
    public async Task RestoreAsync_WhenSessionDoesNotExist_ReturnsNull()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();

        var restoredAgent = await store.RestoreAsync(
            new RestoreRequest { AgentSessionId = "does-not-exist" },
            CancellationToken.None);

        Assert.Null(restoredAgent);
    }

    [Fact]
    public async Task StoreAsync_WhenDefinitionIsMissing_DoesNotClearStoredDefinition()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var persistedAgent = CreatePersistedAgent("session-contract-5", "contract-agent-5");

        await store.StoreAsync(
            new StoreRequestAgent
            {
                Agent = persistedAgent,
            },
            CancellationToken.None);

        await store.StoreAsync(
            new StoreRequestAgent
            {
                Agent = persistedAgent with { AgentDefinitionJson = null },
                NewMessages = [new ChatMessage(ChatRole.User, "hello")],
            },
            CancellationToken.None);

        var restoredAgent = await store.RestoreAsync(
            new RestoreRequest { AgentSessionId = persistedAgent.AgentSessionId },
            CancellationToken.None);

        Assert.NotNull(restoredAgent);
        Assert.Equal(persistedAgent.AgentDefinitionJson!.ToJson(), restoredAgent.Value.AgentDefinitionJson!.ToJson());
    }

    [Fact]
    public async Task ReadBeforeStore_ForSession_ReturnsNoMessagesAndNoAgent()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        const string agentSessionId = "session-contract-not-yet-stored";

        var restoredMessages = await store.ReadMessagesAsync(
            new ReadMessagesRequest { AgentSessionId = agentSessionId },
            CancellationToken.None);
        var restoredAgent = await store.RestoreAsync(
            new RestoreRequest { AgentSessionId = agentSessionId },
            CancellationToken.None);

        Assert.Empty(restoredMessages);
        Assert.Null(restoredAgent);
    }

    [Fact]
    public async Task StoreAsync_ThenRestoreAsync_PreservesCopilotSdkSessionId()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var persistedAgent = CreatePersistedAgent("session-contract-copilot-1", "contract-agent-copilot-1")
            with { CopilotSdkSessionId = "copilot-sdk-session-abc" };

        await store.StoreAsync(
            new StoreRequestAgent { Agent = persistedAgent },
            CancellationToken.None);

        var restoredAgent = await store.RestoreAsync(
            new RestoreRequest { AgentSessionId = persistedAgent.AgentSessionId },
            CancellationToken.None);

        Assert.NotNull(restoredAgent);
        Assert.Equal("copilot-sdk-session-abc", restoredAgent.Value.CopilotSdkSessionId);
    }

    [Fact]
    public async Task StoreAsync_WhenCopilotSdkSessionIdMissing_DoesNotClearStored()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var persistedAgent = CreatePersistedAgent("session-contract-copilot-2", "contract-agent-copilot-2")
            with { CopilotSdkSessionId = "copilot-sdk-session-xyz" };

        await store.StoreAsync(
            new StoreRequestAgent { Agent = persistedAgent },
            CancellationToken.None);

        await store.StoreAsync(
            new StoreRequestAgent
            {
                Agent = persistedAgent with { CopilotSdkSessionId = null },
                NewMessages = [new ChatMessage(ChatRole.User, "hello")],
            },
            CancellationToken.None);

        var restoredAgent = await store.RestoreAsync(
            new RestoreRequest { AgentSessionId = persistedAgent.AgentSessionId },
            CancellationToken.None);

        Assert.NotNull(restoredAgent);
        Assert.Equal("copilot-sdk-session-xyz", restoredAgent.Value.CopilotSdkSessionId);
    }

    // #1140: Every IAgentPersistenceStore implementation must surface a persisted
    // last-activity timestamp on restore so AgentChat can seed lastUpdatedAt from it rather
    // than the reload time. Stores that do not track a timestamp may return null; stores
    // that do (Mongo's UpdatedUtc, InMemory) must return a non-null value once a write has
    // occurred.
    [Fact]
    public async Task RestoreAsync_ReturnsPersistedLastUpdatedUtc()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();
        var persistedAgent = CreatePersistedAgent("session-contract-lastupdated", "contract-agent-lastupdated");

        var beforeUtc = DateTime.UtcNow;
        await store.StoreAsync(
            new StoreRequestAgent { Agent = persistedAgent },
            CancellationToken.None);
        var afterUtc = DateTime.UtcNow;

        var restoredAgent = await store.RestoreAsync(
            new RestoreRequest { AgentSessionId = persistedAgent.AgentSessionId },
            CancellationToken.None);

        Assert.NotNull(restoredAgent);
        Assert.NotNull(restoredAgent.Value.LastUpdatedUtc);
        // The stamped timestamp must lie within the window bracketing the StoreAsync call.
        // Allow a 5-second slack on the upper bound to tolerate Mongo/round-trip skew.
        Assert.InRange(
            restoredAgent.Value.LastUpdatedUtc!.Value,
            beforeUtc.AddSeconds(-1),
            afterUtc.AddSeconds(5));
    }

    private static PersistedAgent CreatePersistedAgent(string agentSessionId, string agentName)
    {
        return new PersistedAgent
        {
            AgentSessionId = agentSessionId,
            AgentDefinitionJson = BsonDocument.Parse(
                $$"""
                {
                  "kind": "prompt",
                  "name": "{{agentName}}",
                  "model": {
                    "id": "echo",
                    "provider": "echo",
                    "apiType": "Echo"
                  },
                  "tools": []
                }
                """),
            AgentSessionJson = BsonDocument.Parse(
                $$"""
                {
                  "session-id": "{{agentSessionId}}"
                }
                """),
        };
    }

    [Fact]
    public async Task AddSubAgentLink_WritesParentChildPair()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();

        await store.AddSubAgentLinkAsync("parent-link-1", "child-link-1", CancellationToken.None);

        var childIds = await store.ReadSubAgentChildIdsAsync("parent-link-1", CancellationToken.None);

        var returned = Assert.Single(childIds);
        Assert.Equal("child-link-1", returned.Value);
    }

    [Fact]
    public async Task AddSubAgentLink_SameParentMultipleChildren_AllReturned()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();

        await store.AddSubAgentLinkAsync("parent-link-2", "child-link-2a", CancellationToken.None);
        await store.AddSubAgentLinkAsync("parent-link-2", "child-link-2b", CancellationToken.None);

        var childIds = await store.ReadSubAgentChildIdsAsync("parent-link-2", CancellationToken.None);

        Assert.Equal(2, childIds.Count);
        Assert.Contains(childIds, id => id.Value == "child-link-2a");
        Assert.Contains(childIds, id => id.Value == "child-link-2b");
    }

    [Fact]
    public async Task AddSubAgentLink_CalledTwiceWithSamePair_IsIdempotent()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();

        await store.AddSubAgentLinkAsync("parent-link-3", "child-link-3", CancellationToken.None);
        await store.AddSubAgentLinkAsync("parent-link-3", "child-link-3", CancellationToken.None);

        var childIds = await store.ReadSubAgentChildIdsAsync("parent-link-3", CancellationToken.None);

        Assert.Single(childIds);
        Assert.Equal("child-link-3", childIds[0].Value);
    }

    [Fact]
    public async Task ReadSubAgentChildIds_UnknownParent_ReturnsEmpty()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();

        var childIds = await store.ReadSubAgentChildIdsAsync("parent-link-unknown", CancellationToken.None);

        Assert.Empty(childIds);
    }

    [Fact]
    public async Task ReadSubAgentChildIds_DoesNotReturnEntriesForOtherParents()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();

        await store.AddSubAgentLinkAsync("parent-link-4a", "child-link-4", CancellationToken.None);

        var childIds = await store.ReadSubAgentChildIdsAsync("parent-link-4b", CancellationToken.None);

        Assert.Empty(childIds);
    }

    [Fact]
    public async Task SessionReopenRoundTrip_SubAgentsRestored()
    {
        await this.ResetStoreAsync();
        var store = await this.CreateStoreAsync();

        // Manually persist parent and child sessions with a parent→child link
        var parentSessionId = Guid.NewGuid().ToString("n");
        var childSessionId = Guid.NewGuid().ToString("n");

        var parentDefinition = BsonDocument.Parse(
            """
            {
              "kind": "prompt",
              "name": "parent-agent",
              "model": {
                "id": "echo",
                "provider": "echo",
                "apiType": "Echo"
              },
              "tools": []
            }
            """);

        var childDefinition = BsonDocument.Parse(
            """
            {
              "kind": "prompt",
              "name": "child-agent",
              "model": {
                "id": "echo",
                "provider": "echo",
                "apiType": "Echo"
              },
              "tools": []
            }
            """);

        // Store parent agent
        await store.StoreAsync(new StoreRequestAgent
        {
            Agent = new PersistedAgent
            {
                AgentSessionId = parentSessionId,
                AgentDefinitionJson = parentDefinition,
            }
        });

        // Store child agent
        await store.StoreAsync(new StoreRequestAgent
        {
            Agent = new PersistedAgent
            {
                AgentSessionId = childSessionId,
                AgentDefinitionJson = childDefinition,
            }
        });

        // Create parent→child link
        await store.AddSubAgentLinkAsync(parentSessionId, childSessionId);

        // Verify the link can be read back
        var childIds = await store.ReadSubAgentChildIdsAsync(parentSessionId);
        Assert.Single(childIds);
        Assert.Equal(childSessionId, childIds[0].Value);
    }
}
