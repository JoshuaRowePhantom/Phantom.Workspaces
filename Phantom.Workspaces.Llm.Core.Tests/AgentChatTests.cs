using AgentSchema;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Moq;
using MongoDB.Bson;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Transport;
using System.Linq;
using System.Reflection;
using System.Security;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class AgentChatTests
{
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

    private static AgentChat CreateChat(params ChatResponseUpdate[] updates)
    {
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        var chatClient = new DeterministicTestChatClient();
        var stream = chatClient.EnqueueStreamingResponse();
        foreach (var update in updates)
        {
            stream.EnqueueUpdate(update);
        }

        stream.Complete();
        return AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = chatClient,
            DisplayNameOverride = "test-chat",
        }).GetAwaiter().GetResult();
    }

    private static AgentChat CreateChatFromJson(
        string agentDefinitionJson,
        IChatClient? client = null,
        AgentServices? agentServices = null)
    {
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(agentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        return AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = client ?? new DeterministicTestChatClient(),
            DisplayNameOverride = "test-chat",
            AgentServices = agentServices,
        }).GetAwaiter().GetResult();
    }

    private static AgentChat CreateChat(IChatClient client)
    {
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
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
            """);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        return AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = client,
            DisplayNameOverride = "test-chat",
        }).GetAwaiter().GetResult();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task CompleteRunningItem_ContainerIdentity_PreservesReferenceAndHistoryWritingSemantics(
        bool identifyContainer,
        bool writeToHistory)
    {
        await using var chat = CreateChat();
        await chat.HistoryPopulated;
        var promoted = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            AssistantRunId = "container-identity",
            Contents = [new TextContent("equal payload")],
        };
        var equal = promoted with { };
        var tail = promoted with { Contents = [new TextContent("tail")] };
        Assert.Equal(promoted, equal);
        Assert.NotSame(promoted, equal);
        var running = chat.CreateRunningItem(promoted, equal, tail);
        Assert.Null(running.AssistantRunId);
        if (identifyContainer)
            running.AssistantRunId = "container-identity";
        Assert.Equal(identifyContainer ? "container-identity" : null, running.AssistantRunId);
        chat.History.AddRange([promoted, promoted]);
        var completions = new List<AgentChatHistoryItem>();
        chat.TurnCompleted += (_, item) => completions.Add(item);

        chat.CompleteRunningItem(running, writeToHistory);

        AgentChatHistoryItem[] appended = !writeToHistory ? []
            : identifyContainer ? [equal, tail] : [promoted, equal, tail];
        AgentChatHistoryItem[] expected = [promoted, promoted, .. appended];
        Assert.Equal(expected.Length, chat.History.Count);
        for (var index = 0; index < expected.Length; index++)
            Assert.Same(expected[index], chat.History[index]);
        Assert.Equal(appended.Length, completions.Count);
        for (var index = 0; index < appended.Length; index++)
            Assert.Same(appended[index], completions[index]);
        Assert.Empty(chat.RunningItems);
    }

    [Fact]
    public async Task CurrentModelId_WhenModelClientChanges_UpdatesAndRaisesModelChanged()
    {
        var modelClient = new ModelTestChatClient("echo");
        await using var chat = CreateChat(modelClient);
        var modelChangedCount = 0;
        chat.ModelChanged += (_, _) => modelChangedCount++;

        await modelClient.SetModelIdAsync("gpt-5.6-sol", CancellationToken.None);

        Assert.Equal("gpt-5.6-sol", chat.CurrentModelId);
        Assert.Equal(1, modelChangedCount);
    }

    [Fact]
    public async Task CurrentModelId_WithoutModelClient_ReturnsAgentDefinitionModel()
    {
        await using var chat = CreateChat();

        Assert.Equal("echo", chat.CurrentModelId);
    }

    private static async Task WaitForConditionAsync(
        System.Collections.Specialized.INotifyCollectionChanged collection,
        Func<bool> condition,
        string description,
        CancellationToken cancellationToken = default)
        => await WaitForConditionAsync([collection], condition, description, cancellationToken);

    private static async Task WaitForConditionAsync(
        IReadOnlyList<System.Collections.Specialized.INotifyCollectionChanged> collections,
        Func<bool> condition,
        string description,
        CancellationToken cancellationToken = default)
    {
        // The agent mutates its observable collections on its foreground scheduler and raises
        // CollectionChanged on that thread, so evaluating the predicate from within the handler is
        // race-free. The initial sample runs on the test thread and may observe a collection while
        // the agent is mutating it on another thread; ConditionMet swallows the resulting transient
        // enumeration error and relies on the next (race-free) CollectionChanged to complete the
        // wait. Subscribing before the post-subscription sample guarantees no notification is missed,
        // so a condition that becomes true only via a mutation is always observed.
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (ConditionMet(condition))
            {
                signal.TrySetResult();
            }
        }

        foreach (var collection in collections)
        {
            collection.CollectionChanged += OnCollectionChanged;
        }

        try
        {
            if (ConditionMet(condition))
            {
                return;
            }

            await signal.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            foreach (var collection in collections)
            {
                collection.CollectionChanged -= OnCollectionChanged;
            }
        }
    }

    private static bool ConditionMet(Func<bool> condition)
    {
        try
        {
            return condition();
        }
        catch (InvalidOperationException)
        {
            // Transient "Collection was modified; enumeration operation may not execute." raised when
            // the predicate samples a collection the agent is concurrently mutating on its foreground
            // thread. Treat as not-yet-satisfied; the next CollectionChanged re-evaluates safely.
            return false;
        }
    }

    [Fact]
    public async Task CreateAsync_WithRestoredSession_LoadsPersistedMessagesIntoHistory()
    {
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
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
            """);
        var store = new InMemoryAgentPersistenceStore();
        var sessionId = "restored-history-session";
        var serializerAgent = new ChatClientAgent(new DeterministicTestChatClient(), new ChatClientAgentOptions { UseProvidedChatClientAsIs = true });
        var serializerSession = await serializerAgent.CreateSessionAsync(CancellationToken.None);
        var serializedSession = await serializerAgent.SerializeSessionAsync(serializerSession, cancellationToken: CancellationToken.None);

        await store.StoreAsync(
            new StoreRequestAgent
            {
                Agent = new PersistedAgent
                {
                    AgentSessionId = sessionId,
                    AgentSessionJson = BsonDocument.Parse(serializedSession.GetRawText()),
                    AgentDefinitionJson = BsonDocument.Parse(agentDefinition.ToJson()),
                },
                NewMessages =
                [
                    new ChatMessage(ChatRole.User, "hello"),
                    new ChatMessage(ChatRole.Assistant, "world"),
                ],
            },
            CancellationToken.None);

        await using var chat = await AgentChat.CreateAsync(
            new InternalCreateAgentChatRequest
            {
                AgentSessionId = sessionId,
                AgentDefinition = null,
                ConfiguredStore = store,
            });

        Assert.Equal(2, chat.History.Count);
        Assert.Equal("hello", GetText(chat.History[0].Contents));
        Assert.Equal("world", GetText(chat.History[1].Contents));
    }

    [Fact]
    public async Task EnqueueUserContents_AcceptsTextAndImageContent()
    {
        // Use a non-empty response so History reaches [user, assistant] and the condition resolves.
        await using var chat = CreateChat(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ok")] });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var image = new DataContent(new byte[] { 0x01, 0x02 }, "image/png");
        chat.EnqueueUserContents([new TextContent("hello"), image]);
        await WaitForConditionAsync(chat.History, () => chat.History.Count >= 2, "history to contain user and assistant placeholder", timeout.Token);

        Assert.Equal(2, chat.History.Count);
        var userHistory = chat.History[0];
        Assert.Equal(ChatRole.User, userHistory.Role);
        Assert.Equal("hello[image/png]", GetDisplayText(userHistory.Contents));
        Assert.Equal(2, userHistory.Contents.Count);
        Assert.IsType<TextContent>(userHistory.Contents[0]);
        Assert.IsType<DataContent>(userHistory.Contents[1]);

        var assistantPlaceholder = chat.History[1];
        Assert.Equal(ChatRole.Assistant, assistantPlaceholder.Role);
    }

    [Fact]
    public async Task InitializeTools_CreatesToggleableToolModels()
    {
        await using var chat = CreateChatFromJson(
            """
            {
              "kind": "prompt",
              "name": "echo-agent",
              "model": {
                "id": "echo",
                "provider": "echo",
                "apiType": "Echo"
              },
              "tools": [
                { "kind": "web_search", "description": "Search docs" },
                { "kind": "web_request", "description": "Fetch pages" }
              ]
            }
            """);

        await chat.Initialization;
        Assert.Collection(
            chat.Tools.OrderBy(static tool => tool.Kind),
            item =>
            {
                Assert.Equal("web_request", item.Kind);
                Assert.Equal("web_request", item.Name);
                Assert.True(item.IsEnabled);
                Assert.Empty(item.Children);
            },
            item =>
            {
                Assert.Equal("web_search", item.Kind);
                Assert.Equal("web_search", item.Name);
                Assert.True(item.IsEnabled);
                Assert.Empty(item.Children);
            });
        var requestTool = chat.Tools.Single(static tool => tool.Kind == "web_request");
        await chat.SetToolEnabledAsync(requestTool.Id, enabled: false);
        await chat.SetToolEnabledAsync(requestTool.Id, enabled: false);
        Assert.False(chat.Tools.Single(static tool => tool.Kind == "web_request").IsEnabled);
    }

    [Fact]
    public async Task InitializeTools_IncludesConfiguredToolsInFirstLlmRequest()
    {
        var client = new DeterministicTestChatClient();
        await using var chat = CreateChatFromJson(
            """
            {
              "kind": "prompt",
              "name": "echo-agent",
              "model": {
                "id": "echo",
                "provider": "echo",
                "apiType": "Echo"
              },
              "tools": [
                { "kind": "web_search", "description": "Search docs" },
                { "kind": "web_request", "description": "Fetch pages" }
              ]
            }
            """,
            client);

        await chat.Initialization;
        Assert.Equal(2, chat.Tools.Count);

        using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        chat.EnqueueUserMessage("hello");
        await client.WaitForRequestAsync(requestTimeout.Token);

        var toolNames = client.LastRequestOptions?.Tools?
            .Select(static tool => tool.Name)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray()
            ?? [];

        Assert.Equal(["web_request", "web_search"], toolNames);
    }

    [Fact]
    public async Task InitializeTools_DisabledToolIsExcludedFromFirstLlmRequest()
    {
        var client = new DeterministicTestChatClient();
        await using var chat = CreateChatFromJson(
            """
            {
              "kind": "prompt",
              "name": "echo-agent",
              "model": {
                "id": "echo",
                "provider": "echo",
                "apiType": "Echo"
              },
              "tools": [
                { "kind": "web_search", "description": "Search docs" },
                { "kind": "web_request", "description": "Fetch pages" }
              ]
            }
            """,
            client);

        await chat.Initialization;
        var requestTool = chat.Tools.Single(static tool => tool.Kind == "web_request");
        await chat.SetToolEnabledAsync(requestTool.Id, enabled: false);

        using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        chat.EnqueueUserMessage("hello");
        await client.WaitForRequestAsync(requestTimeout.Token);

        var toolNames = client.LastRequestOptions?.Tools?
            .Select(static tool => tool.Name)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray()
            ?? [];

        Assert.Equal(["web_search"], toolNames);
    }

    [Fact]
    public async Task InitializeTools_UnmappedToolCreatesErrorNode()
    {
        await using var chat = CreateChatFromJson(
            """
            {
              "kind": "prompt",
              "name": "echo-agent",
              "model": {
                "id": "echo",
                "provider": "echo",
                "apiType": "Echo"
              },
              "tools": [
                { "kind": "not-a-real-tool", "description": "Broken tool" }
              ]
            }
            """);

        await chat.Initialization;
        var tool = Assert.Single(chat.Tools);
        Assert.Equal("not-a-real-tool", tool.Kind);
        Assert.False(tool.IsEnabled);
        Assert.Contains("No tool provider is mapped", tool.Status ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(tool.Children);
    }

    private static AgentChat CreateChatWithTools(
        IReadOnlyList<Tool> tools,
        IChatClient? client = null)
    {
        // Placeholder tools (UnresolvedToolResourceTool) cannot be loaded from JSON — the AgentSchema
        // loader drops unknown kinds — so the definition is built from JSON and the tools are attached
        // programmatically, mirroring how AgentFactory materializes them (issue #1417).
        var agentDefinition = (PromptAgent)AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        agentDefinition.Tools = [.. tools];
        var persistenceStore = new InMemoryAgentPersistenceStore();
        return AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = client ?? new DeterministicTestChatClient(),
            DisplayNameOverride = "test-chat",
        }).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task InitializeAsync_WhenDefinitionHasUnresolvedPlaceholderTool_EmitsDiagnostic()
    {
        await using var chat = CreateChatWithTools(
            [new UnresolvedToolResourceTool { ResourceId = "mcp-server-entity", ResourceName = "IcM" }]);

        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Any(item =>
                item.Role == AgentChatHistoryItem.DiagnosticChatRole
                && item.Contents.OfType<ErrorContent>().Any(error =>
                    error.Message.Contains("mcp-server-entity:IcM", StringComparison.Ordinal))),
            "a diagnostic naming the unresolved tool resource to appear in history");

        var diagnostic = chat.History.Single(item =>
            item.Role == AgentChatHistoryItem.DiagnosticChatRole
            && item.Contents.OfType<ErrorContent>().Any());
        var error = Assert.Single(diagnostic.Contents.OfType<ErrorContent>());
        Assert.Contains("mcp-server-entity:IcM", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InitializeAsync_WhenDefinitionHasUnresolvedPlaceholderTool_DoesNotExposeItToModel()
    {
        var client = new DeterministicTestChatClient();
        await using var chat = CreateChatWithTools(
            [new UnresolvedToolResourceTool { ResourceId = "mcp-server-entity", ResourceName = "IcM" }],
            client);

        await chat.Initialization;

        // The placeholder must never appear in the UI tool tree.
        Assert.DoesNotContain(chat.Tools, tool => tool.Kind == UnresolvedToolResourceTool.KindValue);

        using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        chat.EnqueueUserMessage("hello");
        await client.WaitForRequestAsync(requestTimeout.Token);

        // The placeholder produced no AIContextProvider, so no tool is exposed to the model.
        var exposedTools = client.LastRequestOptions?.Tools ?? [];
        Assert.Empty(exposedTools);
    }

    [Fact]
    public async Task InitializeAsync_WhenDefinitionHasUnresolvedPlaceholderTool_DoesNotAbortSession()
    {
        var resolvedTool = new CustomTool { Kind = "web_search", Description = "Search docs" };
        await using var chat = CreateChatWithTools(
            [resolvedTool, new UnresolvedToolResourceTool { ResourceId = "mcp-server-entity", ResourceName = "IcM" }]);

        await chat.Initialization;

        // The resolved tool still attaches despite the unresolved placeholder.
        var searchTool = Assert.Single(chat.Tools, tool => tool.Kind == "web_search");
        Assert.True(searchTool.IsEnabled);

        // And the diagnostic for the unresolved resource is still surfaced.
        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Any(item =>
                item.Role == AgentChatHistoryItem.DiagnosticChatRole
                && item.Contents.OfType<ErrorContent>().Any(error =>
                    error.Message.Contains("mcp-server-entity:IcM", StringComparison.Ordinal))),
            "a diagnostic naming the unresolved tool resource to appear in history");
    }

    [Fact]
    public async Task EnqueueUserMessage_DoesNotDuplicateCurrentUserMessageInRequestHistory()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "ok")
        {
            FinishReason = ChatFinishReason.Stop,
        });
        stream.Complete();
        await using var chat = CreateChat(client);

        chat.EnqueueUserMessage("world");
        using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await client.WaitForRequestAsync(requestTimeout.Token);

        var matchingUserMessages = client.LastRequestMessages
            .Where(static message => message.Role == ChatRole.User)
            .SelectMany(static message => message.Contents.OfType<TextContent>())
            .Count(static content => string.Equals(content.Text, "world", StringComparison.Ordinal));

        Assert.Equal(1, matchingUserMessages);
    }

    [Fact]
    public async Task InitializeTools_FilesystemServiceToolset_UsesFilesystemRootAndChildTools()
    {
        await using var chat = CreateChatFromJson(
            """
            {
              "kind": "prompt",
              "name": "echo-agent",
              "model": {
                "id": "echo",
                "provider": "echo",
                "apiType": "Echo"
              },
              "tools": [
                { "kind": "filesystem", "description": "Workspace files" }
              ]
            }
            """);

        await chat.Initialization;
        var root = Assert.Single(chat.Tools);
        Assert.Equal("filesystem", root.Kind);
        Assert.Equal("filesystem", root.Name);
        Assert.True(root.IsEnabled);
        Assert.Contains(root.Children, static child => child.Name == "read");
        Assert.Contains(root.Children, static child => child.Name == "search");
        Assert.Contains(root.Children, static child => child.Name == "edit");
    }

    [Fact]
    public async Task InitializeTools_FilesystemServiceToolset_IncludesFilesystemToolsInFirstLlmRequest()
    {
        var client = new DeterministicTestChatClient();
        await using var chat = CreateChatFromJson(
            """
            {
              "kind": "prompt",
              "name": "echo-agent",
              "model": {
                "id": "echo",
                "provider": "echo",
                "apiType": "Echo"
              },
              "tools": [
                { "kind": "filesystem", "description": "Workspace files" }
              ]
            }
            """,
            client);

        await chat.Initialization;
        chat.EnqueueUserMessage("hello");
        using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await client.WaitForRequestAsync(requestTimeout.Token);

        var toolNames = client.LastRequestOptions?.Tools?
            .Select(static tool => tool.Name)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray()
            ?? [];

        Assert.Equal(
            ["describe_edit", "edit", "edit_apply", "make_directory", "move_item", "read", "remove_item", "search"],
            toolNames);
    }

    [Fact]
    public async Task InitializeTools_UsesAgentServicesToolsetFactory()
    {
        var underlyingToolsetFactory = new Mock<IToolsetFactory>();
        underlyingToolsetFactory
            .Setup(factory => factory.CreateToolsetAsync(It.IsAny<AgentSchema.Tool>(), It.IsAny<AgentServices>()))
            .ReturnsAsync((Microsoft.Agents.AI.AIContextProvider?)null);
        var toolsetFactory = ToolsetFactory.CreateNamedToolsetFactory(
            kind: "custom_kind",
            createToolsetAsync: static (_, _) =>
            {
                return Task.FromResult<Microsoft.Agents.AI.AIContextProvider?>(ToolsetFactory.CreateFixedToolset(new WebSearchTool()));
            },
            underlyingInstance: underlyingToolsetFactory.Object);
        var services = new AgentServices
        {
            ToolsetFactory = toolsetFactory,
        };

        await using var chat = CreateChatFromJson(
            """
            {
              "kind": "prompt",
              "name": "echo-agent",
              "model": {
                "id": "echo",
                "provider": "echo",
                "apiType": "Echo"
              },
              "tools": [
                { "kind": "custom_kind", "description": "Custom tools" }
              ]
            }
            """,
            agentServices: services);

        await chat.Initialization;
        var root = Assert.Single(chat.Tools);
        Assert.Equal("custom_kind", root.Kind);
        Assert.Single(root.Children);
        Assert.Equal("web_search", root.Children[0].Name);
    }

    [Fact]
    public async Task EnqueueUserMessage_AddsPendingAssistantItemImmediately()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "partial"));
        await using var chat = CreateChat(client);

        chat.EnqueueUserMessage("hello");
        await WaitForConditionAsync([chat.RunningItems, chat.History], () => chat.History.Count == 1 && chat.RunningItems.Count == 1, "history to contain user and running assistant items");

        Assert.Single(chat.History);
        Assert.Equal(ChatRole.User, chat.History[0].Role);
        var runningAssistant = Assert.Single(chat.RunningItems);
        Assert.Equal(ChatRole.Assistant, runningAssistant.Items[0].Role);
    }

    [Fact]
    public async Task StreamingCompletion_UpdatesAssistantPlaceholderInPlace()
    {
        await using var chat = CreateChat(
            new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent("An")]),
            new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent("swering")]),
            new ChatResponseUpdate(ChatRole.Assistant, "hello "),
            new ChatResponseUpdate(ChatRole.Assistant, "world")
            {
                FinishReason = ChatFinishReason.Stop,
            });
        chat.EnqueueUserMessage("hi");
        await WaitForConditionAsync([chat.RunningItems, chat.History], () =>
            chat.History.Count == 2
            && chat.RunningItems.Count == 0,
            "assistant running item to complete and move into history");

        Assert.Equal(2, chat.History.Count);
        var assistantItem = chat.History[1];
        Assert.Equal(ChatRole.Assistant, assistantItem.Role);
        Assert.Equal("hello world", GetText(assistantItem.Contents));
        Assert.Equal("Answering", GetReasoningText(assistantItem.Contents));
        Assert.Empty(chat.RunningItems);
    }

    [Fact]
    public async Task StreamingUsageContent_AccumulatesTokenTotalsAndRaisesUsageChanged()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, [
            new TextContent("usage "),
            new UsageContent(new UsageDetails
            {
                InputTokenCount = 1000,
                OutputTokenCount = 25,
            }),
        ]));
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, [
            new TextContent("tracked"),
            new UsageContent(new UsageDetails
            {
                InputTokenCount = 234,
                OutputTokenCount = 31,
            }),
        ])
        {
            FinishReason = ChatFinishReason.Stop,
        });
        stream.Complete();
        await using var chat = CreateChat(client);
        var usageChangedCount = 0;
        chat.UsageChanged += (_, _) => usageChangedCount++;

        chat.EnqueueUserMessage("hi");
        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Count == 2,
            "streaming usage response to complete");

        Assert.Equal(1234, chat.TotalInputTokenCount);
        Assert.Equal(56, chat.TotalOutputTokenCount);
        Assert.Equal(2, usageChangedCount);
    }

    [Fact]
    public async Task AccumulateUsage_WhenCacheReadPresent_AggregatesTotalCacheReadTokenCount()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, [
            new UsageContent(new UsageDetails
            {
                InputTokenCount = 1000,
                OutputTokenCount = 25,
                AdditionalCounts = new() { [CopilotSdkStreamAdapter.CacheReadTokensCountName] = 600 },
            }),
        ]));
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, [
            new UsageContent(new UsageDetails
            {
                InputTokenCount = 200,
                OutputTokenCount = 10,
                AdditionalCounts = new() { [CopilotSdkStreamAdapter.CacheReadTokensCountName] = 150 },
            }),
        ])
        {
            FinishReason = ChatFinishReason.Stop,
        });
        stream.Complete();
        await using var chat = CreateChat(client);
        var usageChangedCount = 0;
        chat.UsageChanged += (_, _) => usageChangedCount++;

        chat.EnqueueUserMessage("hi");
        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Count == 2,
            "streaming usage response to complete");

        Assert.Equal(750, chat.TotalCacheReadTokenCount);
        Assert.Equal(2, usageChangedCount);
    }

    [Fact]
    public async Task AccumulateUsage_WhenCostPresent_AggregatesTotalSessionCostUsd()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, [
            new UsageContent(new UsageDetails
            {
                InputTokenCount = 1000,
                OutputTokenCount = 25,
                AdditionalCounts = new() { [CopilotSdkStreamAdapter.CostMicroUsdCountName] = 1_230_000 },
            }),
        ]));
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, [
            new UsageContent(new UsageDetails
            {
                InputTokenCount = 200,
                OutputTokenCount = 10,
                AdditionalCounts = new() { [CopilotSdkStreamAdapter.CostMicroUsdCountName] = 450_000 },
            }),
        ])
        {
            FinishReason = ChatFinishReason.Stop,
        });
        stream.Complete();
        await using var chat = CreateChat(client);

        chat.EnqueueUserMessage("hi");
        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Count == 2,
            "streaming usage response to complete");

        Assert.Equal(1_680_000, chat.TotalSessionCostMicroUsd);
        Assert.Equal(1.68, chat.TotalSessionCostUsd);
    }

    [Fact]
    public async Task AccumulateUsage_WhenNoAdditionalCounts_LeavesCacheAndCostTotalsNull()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, [
            new UsageContent(new UsageDetails
            {
                InputTokenCount = 1000,
                OutputTokenCount = 25,
            }),
        ])
        {
            FinishReason = ChatFinishReason.Stop,
        });
        stream.Complete();
        await using var chat = CreateChat(client);

        chat.EnqueueUserMessage("hi");
        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Count == 2,
            "streaming usage response to complete");

        Assert.Equal(1000, chat.TotalInputTokenCount);
        Assert.Null(chat.TotalCacheReadTokenCount);
        Assert.Null(chat.TotalCacheWriteTokenCount);
        Assert.Null(chat.TotalReasoningTokenCount);
        Assert.Null(chat.TotalSessionCostMicroUsd);
        Assert.Null(chat.TotalSessionCostUsd);
    }

    [Fact]
    public async Task StreamingInProgress_UsesRunningItemBeforeCompletion()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "2+2 "));
        var blockedSecond = stream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, "equals 4.")
            {
                FinishReason = ChatFinishReason.Stop,
            },
            isReady: false);
        var blockedComplete = stream.Complete(isReady: false);
        await using var chat = CreateChat(client);
        chat.EnqueueUserMessage("What is 2+2?");
        await WaitForConditionAsync(
            [chat.RunningItems, chat.History],
            () => chat.History.Count == 1
                && chat.RunningItems.Count == 1,
            "running item to appear after first streamed token");

        Assert.Single(chat.History);
        Assert.Equal(ChatRole.User, chat.History[0].Role);
        Assert.Single(chat.RunningItems);
        blockedSecond.MarkReady();
        blockedComplete.MarkReady();
        await WaitForConditionAsync(
            chat.RunningItems,
            () => chat.RunningItems.Count == 0,
            "running item to complete after stream release");
        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Count == 2
                && chat.History[^1].Role == ChatRole.Assistant
                && GetText(chat.History[^1].Contents).Contains("2+2 equals 4.", StringComparison.Ordinal),
            "completed assistant response after stream release");
    }

    [Fact]
    public async Task StreamingInProgress_SurfacesSealedCallAndMutableResultBeforeCompletion()
    {
        // A presentation placeholder does not seal a provider segment. Both tools remain
        // observable mid-turn, but only the role-sealed call is safe to promote to History.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "Let me check. "));
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, [
            new FunctionCallContent("call-1", "search", new Dictionary<string, object?> { ["q"] = "widgets" }),
        ]));
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Tool, [
            new FunctionResultContent("call-1", "found 3 widgets"),
        ]));
        var blockedFinal = stream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, "Done.")
            {
                FinishReason = ChatFinishReason.Stop,
            },
            isReady: false);
        var blockedComplete = stream.Complete(isReady: false);

        await using var chat = CreateChat(client);
        chat.EnqueueUserMessage("search please");

        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));

        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Any(h => h.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == "call-1")),
            "sealed tool call to be promoted before final update is released",
            cts.Token);

        var running = Assert.Single(chat.RunningItems);
        await WaitForConditionAsync(
            running.Items,
            () => running.Items.Any(h => h.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == "call-1"))
                && running.Items.Any(h => h.Contents.OfType<FunctionResultContent>().Any(c => c.CallId == "call-1")),
            "call and mutable result to remain visible before final update is released",
            cts.Token);
        Assert.DoesNotContain(chat.History, h => h.Contents.OfType<FunctionResultContent>().Any());
        Assert.Same(chat.History.Single(h => h.Contents.OfType<FunctionCallContent>().Any()), running.Items[0]);

        blockedFinal.MarkReady();
        blockedComplete.MarkReady();
        await WaitForConditionAsync(chat.RunningItems, () => chat.RunningItems.Count == 0, "run to complete", cts.Token);
        Assert.Equal("found 3 widgets", Assert.Single(chat.History.SelectMany(h => h.Contents)
            .OfType<FunctionResultContent>()).Result);
    }

    [Fact]
    public async Task StreamingRun_SerializesRunningItemMutationsOnForegroundScheduler()
    {
        // The agent must mutate its running-item collections on a single serialized foreground
        // scheduler: the processing loop's lifecycle operations (create/update/complete) and the
        // partial-response conflator's population must never run concurrently, otherwise a consumer
        // enumerating RunningItems -> Items -> Contents (as the GUI data templates and the test
        // helpers do) could observe "Collection was modified; enumeration operation may not execute."
        // This asserts that CollectionChanged notifications are never raised concurrently and that a
        // foreground-thread reader (the notification handler) never observes a torn collection.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "Let me check. "));
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "Looking it up. "));
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, [
            new FunctionCallContent("call-1", "search", new Dictionary<string, object?> { ["q"] = "widgets" }),
        ]));
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Tool, [
            new FunctionResultContent("call-1", "found 3 widgets"),
        ]));
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "There are 3 "));
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "widgets. "));
        stream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, "Done.")
            {
                FinishReason = ChatFinishReason.Stop,
            });
        stream.Complete();

        await using var chat = CreateChat(client);

        var activeNotifications = 0;
        var maximumConcurrentNotifications = 0;
        Exception? enumerationFailure = null;

        void OnRunningItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            var current = System.Threading.Interlocked.Increment(ref activeNotifications);
            UpdateMaximum(ref maximumConcurrentNotifications, current);
            try
            {
                // Deep-enumerate exactly as the GUI data templates and existing assertions do; on the
                // buggy code a concurrent mutation on another thread surfaces here.
                foreach (var runningItem in chat.RunningItems)
                {
                    foreach (var item in runningItem.Items)
                    {
                        foreach (var content in item.Contents)
                        {
                            _ = content;
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                System.Threading.Volatile.Write(ref enumerationFailure, exception);
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref activeNotifications);
            }
        }

        var runningItemsNotifications = (System.Collections.Specialized.INotifyCollectionChanged)chat.RunningItems;
        runningItemsNotifications.CollectionChanged += OnRunningItemsChanged;
        try
        {
            chat.EnqueueUserMessage("search please");

            await WaitForConditionAsync(
                [chat.RunningItems, chat.History],
                () => chat.RunningItems.Count == 0
                    && chat.History.Any(item => item.Role == ChatRole.Assistant
                        && GetText(item.Contents).Contains("Done.", StringComparison.Ordinal)),
                "streaming run to complete");
        }
        finally
        {
            runningItemsNotifications.CollectionChanged -= OnRunningItemsChanged;
        }

        Assert.Null(System.Threading.Volatile.Read(ref enumerationFailure));
        Assert.Equal(1, System.Threading.Volatile.Read(ref maximumConcurrentNotifications));
    }

    private static void UpdateMaximum(ref int target, int candidate)
    {
        int observed;
        do
        {
            observed = System.Threading.Volatile.Read(ref target);
            if (candidate <= observed)
            {
                return;
            }
        }
        while (System.Threading.Interlocked.CompareExchange(ref target, candidate, observed) != observed);
    }

    private static IEnumerable<AIContent> RunningItemContents(AgentChat chat)
        => chat.RunningItems
            .SelectMany(runningItem => runningItem.Items)
            .SelectMany(item => item.Contents);


    [Fact]
    public async Task Interrupt_DuringRun_RecordsInterruptedDiagnosticAndCompletes()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "thinking... "));
        // A blocked update keeps the run in progress until the interrupt cancels it.
        stream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, "more")
            {
                FinishReason = ChatFinishReason.Stop,
            },
            isReady: false);
        stream.Complete(isReady: false);

        await using var chat = CreateChat(client);
        chat.EnqueueUserMessage("hello");

        await WaitForConditionAsync(
            chat.RunningItems,
            () => chat.RunningItems.Count == 1,
            "run to start");
        await WaitForConditionAsync(
            chat.RunningItems[0].Items,
            () => RunningItemContents(chat).OfType<TextContent>().Any(content => content.Text.Contains("thinking", StringComparison.Ordinal)),
            "run to stream initial content");

        await chat.InterruptAsync(CancellationToken.None);

        await WaitForConditionAsync(
            [chat.RunningItems, chat.History],
            () => chat.RunningItems.Count == 0
                && chat.History.Any(item => item.Role == AgentChatHistoryItem.DiagnosticChatRole
                    && GetText(item.Contents).Contains("Interrupted", StringComparison.Ordinal)),
            "interrupt to complete the run and record an interrupted diagnostic message");
    }

    [Fact]
    public async Task Interrupt_ThenNextMessage_RunsNewTurnOnRecoveredSession()
    {
        // GitHub issue #1142: after Ctrl-Break interrupts a live run, the user's NEXT typed
        // message must not be dropped — the AgentChat processing loop must dequeue it (from the
        // Immediate queue, per AgentChat's enqueue path) and run a full turn to completion on
        // the recovered session. This is the end-to-end recovery guarantee that pairs with the
        // CopilotSdkChatClient teardown-gate fix (which prevents the crash and prevents the
        // interrupting message from being dequeued-and-dropped by the dying turn's
        // OnQueueChanged handler).
        var client = new DeterministicTestChatClient();

        // First response: hangs on an unready update so the turn stays "in progress" until the
        // interrupt cancels it — mirroring Interrupt_DuringRun_RecordsInterruptedDiagnosticAndCompletes.
        var firstStream = client.EnqueueStreamingResponse();
        firstStream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "thinking... "));
        firstStream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, "more")
            {
                FinishReason = ChatFinishReason.Stop,
            },
            isReady: false);
        firstStream.Complete(isReady: false);

        // Second response: the recovery turn. Runs to completion normally.
        var secondStream = client.EnqueueStreamingResponse();
        secondStream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, "recovered answer.")
            {
                FinishReason = ChatFinishReason.Stop,
            });
        secondStream.Complete();

        await using var chat = CreateChat(client);
        chat.EnqueueUserMessage("first user message");

        await WaitForConditionAsync(
            chat.RunningItems,
            () => chat.RunningItems.Count == 1,
            "first run to start");
        await WaitForConditionAsync(
            chat.RunningItems[0].Items,
            () => RunningItemContents(chat).OfType<TextContent>().Any(c => c.Text.Contains("thinking", StringComparison.Ordinal)),
            "first run to stream initial content");

        await chat.InterruptAsync(CancellationToken.None);

        await WaitForConditionAsync(
            [chat.RunningItems, chat.History],
            () => chat.RunningItems.Count == 0
                && chat.History.Any(item => item.Role == AgentChatHistoryItem.DiagnosticChatRole
                    && GetText(item.Contents).Contains("Interrupted", StringComparison.Ordinal)),
            "interrupt to complete the first run");

        var historyCountAfterInterrupt = chat.History.Count;

        // Type a NEW message after the interrupt. This is the exact scenario from issue #1142.
        chat.EnqueueUserMessage("second user message after interrupt");

        // The new turn must run to completion — the message must not be silently dropped, and
        // the app must not crash (regression protection lives in CopilotSdkChatClientTests).
        await WaitForConditionAsync(
            [chat.RunningItems, chat.History],
            () => chat.RunningItems.Count == 0
                && chat.History.Count > historyCountAfterInterrupt
                && chat.History.Any(item => item.Role == ChatRole.Assistant
                    && GetText(item.Contents).Contains("recovered answer", StringComparison.Ordinal)),
            "second turn to run to completion after the interrupt");

        Assert.Contains(chat.History, item => item.Role == ChatRole.User
            && GetText(item.Contents).Contains("second user message after interrupt", StringComparison.Ordinal));
        Assert.Contains(chat.History, item => item.Role == ChatRole.Assistant
            && GetText(item.Contents).Contains("recovered answer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Completion_WritesFullyCoalescedStreamingResponseToHistory()
    {
        // Streaming updates are conflated (intermediate frames may be skipped while a coalesce is in
        // flight), but the run must not complete until the final accumulated frame has been fully
        // processed. Otherwise the running item would be committed to history while still partial,
        // producing duplicate/flickering content. Releasing the final fragments only after the first
        // is shown forces the final frame to arrive immediately before completion.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "alpha "));
        var blockedSecond = stream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, "beta "),
            isReady: false);
        var blockedThird = stream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, "gamma.")
            {
                FinishReason = ChatFinishReason.Stop,
            },
            isReady: false);
        var blockedComplete = stream.Complete(isReady: false);

        await using var chat = CreateChat(client);
        chat.EnqueueUserMessage("go");

        await WaitForConditionAsync(
            chat.RunningItems,
            () => chat.RunningItems.Count == 1,
            "running item to appear");
        await WaitForConditionAsync(
            chat.RunningItems[0].Items,
            () => RunningItemContents(chat).OfType<TextContent>().Any(content => content.Text.Contains("alpha", StringComparison.Ordinal)),
            "first streamed fragment to appear");

        blockedSecond.MarkReady();
        blockedThird.MarkReady();
        blockedComplete.MarkReady();

        await WaitForConditionAsync(
            [chat.RunningItems, chat.History],
            () => chat.RunningItems.Count == 0 && chat.History.Count == 2,
            "run to complete and commit the assistant response to history");

        // At the moment the history is updated, the full coalesced response must be present.
        Assert.Equal(2, chat.History.Count);
        Assert.Equal(ChatRole.Assistant, chat.History[1].Role);
        Assert.Equal("alpha beta gamma.", GetText(chat.History[1].Contents));
        Assert.Empty(chat.RunningItems);
    }

    [Fact]
    public async Task Interrupt_CommitsStreamedContentBeforeInterruptedDiagnostic()
    {
        // On interrupt the latest streamed frame must be drained before the diagnostic is recorded, so
        // the committed history shows the streamed content first and the "Interrupted" message last
        // (no late frame clobbering the diagnostic, no duplicate content).
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "partial answer "));
        stream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, "more")
            {
                FinishReason = ChatFinishReason.Stop,
            },
            isReady: false);
        stream.Complete(isReady: false);

        await using var chat = CreateChat(client);
        chat.EnqueueUserMessage("hello");

        await WaitForConditionAsync(
            chat.RunningItems,
            () => chat.RunningItems.Count == 1,
            "run to start");
        await WaitForConditionAsync(
            chat.RunningItems[0].Items,
            () => RunningItemContents(chat).OfType<TextContent>().Any(content => content.Text.Contains("partial answer", StringComparison.Ordinal)),
            "run to stream initial content");

        await chat.InterruptAsync(CancellationToken.None);

        await WaitForConditionAsync(
            [chat.History, chat.RunningItems],
            () => chat.History.Count == 3
                && chat.History[^1].Role == AgentChatHistoryItem.DiagnosticChatRole
                && chat.RunningItems.Count == 0,
            "interrupt to commit streamed content followed by the interrupted diagnostic");

        Assert.Equal(3, chat.History.Count);
        Assert.Equal(ChatRole.Assistant, chat.History[1].Role);
        Assert.Contains("partial answer", GetText(chat.History[1].Contents), StringComparison.Ordinal);
        Assert.Equal(AgentChatHistoryItem.DiagnosticChatRole, chat.History[2].Role);
        Assert.Contains("Interrupted", GetText(chat.History[2].Contents), StringComparison.Ordinal);
        Assert.Empty(chat.RunningItems);
    }

    [Fact]
    public void ResolveUseProvidedChatClientAsIs_TrueForOverride_SelfInvoking_OrServiceDiscovered()
    {
        var normalClient = new DeterministicTestChatClient();
        var selfInvokingClient = new SelfInvokingTestChatClient();
        var serviceDiscoveredClient = new ServiceDiscoveredSelfInvokingChatClient();

        // A normal resolved client (no override) needs the framework's function-invoking middleware.
        Assert.False(AgentChat.ResolveUseProvidedChatClientAsIs(hasClientOverride: false, normalClient));
        // An explicitly provided client is used as-is.
        Assert.True(AgentChat.ResolveUseProvidedChatClientAsIs(hasClientOverride: true, normalClient));
        // A self-invoking client (e.g. Copilot SDK) is used as-is so its streaming tool events aren't buffered.
        Assert.True(AgentChat.ResolveUseProvidedChatClientAsIs(hasClientOverride: false, selfInvokingClient));
        // Self-invocation is also honored when advertised via GetService (survives client wrappers).
        Assert.True(AgentChat.ResolveUseProvidedChatClientAsIs(hasClientOverride: false, serviceDiscoveredClient));
    }

    [Fact]
    public async Task CreateAsync_WithCopilotSdkClientAndNoFactory_ThrowsRunningAgentChatFactoryRequired()
    {
        // Regression pin for issue #1109 / #1180: when an AgentChat is constructed with a Copilot
        // SDK client but AgentServices.RunningAgentChatFactory is null, AgentChat.CreateAsync must
        // throw the "must be supplied at construction time" InvalidOperationException. Weakening
        // this guard would re-open the manifest-launchpad crash from #1180.
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        using var copilotClient = new CopilotSdkChatClient(
            "gpt-5", "GitHub Copilot (gpt-5)", gitHubToken: null, loggerFactory: null);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentDefinition = agentDefinition,
                ConfiguredStore = persistenceStore,
                ClientOverride = copilotClient,
                DisplayNameOverride = "test-chat",
                AgentServices = new AgentServices { RunningAgentChatFactory = null },
            }));

        Assert.Contains("RunningAgentChatFactory", ex.Message);
        Assert.Contains("must be supplied at construction time", ex.Message);
    }

    [Fact]
    public void CopilotSdkChatClient_IsSelfInvokingToolChatClient()
    {
        Assert.True(typeof(ISelfInvokingToolChatClient).IsAssignableFrom(typeof(CopilotSdkChatClient)));
    }

    [Fact]
    public void CopilotSubAgentChatClient_ImplementsISelfInvokingToolChatClient()
    {
        Assert.True(typeof(ISelfInvokingToolChatClient).IsAssignableFrom(typeof(CopilotSubAgentChatClient)));
    }

    [Fact]
    public void CopilotSubAgentChatClient_GetService_ReturnsSelfInvokingToolChatClientMarker()
    {
        var client = new CopilotSubAgentChatClient();
        Assert.NotNull(client.GetService(typeof(ISelfInvokingToolChatClient)));
    }

    [Fact]
    public void ResolveUseProvidedChatClientAsIs_HostedSubAgentClient_ReturnsTrue()
    {
        var client = new CopilotSubAgentChatClient();
        Assert.True(AgentChat.ResolveUseProvidedChatClientAsIs(hasClientOverride: false, client));
    }

    private sealed class SelfInvokingTestChatClient : IChatClient, ISelfInvokingToolChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    private sealed class ServiceDiscoveredSelfInvokingChatClient : IChatClient
    {
        private static readonly ISelfInvokingToolChatClient Marker = new MarkerOnly();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ISelfInvokingToolChatClient) ? Marker : null;

        public void Dispose()
        {
        }

        private sealed class MarkerOnly : ISelfInvokingToolChatClient
        {
        }
    }

    [Fact]
    public async Task CreateInputQueue_AddsQueueToInputQueues()
    {
        await using var chat = CreateChat();

        var created = chat.QueueManager.CreateInputQueue();

        Assert.Contains(created, chat.InputQueues);
        Assert.False(created.IsDefault);
        Assert.Equal(2, chat.InputQueues.Count);
    }

    [Fact]
    public async Task Constructor_DefaultQueueStartsImmediate_AndImmediateQueueStartsImmediate()
    {
        await using var chat = CreateChat();

        Assert.Equal(AgentInputQueueImmediacy.Immediate, chat.DefaultInputQueue.Immediacy);
        Assert.True(chat.ImmediateInputQueue.IsImmediate);
        Assert.Equal(AgentInputQueueImmediacy.Immediate, chat.ImmediateInputQueue.Immediacy);
    }

    [Fact]
    public async Task RemoveInputQueue_DefaultQueueCannotBeRemoved()
    {
        await using var chat = CreateChat();

        var removed = chat.QueueManager.RemoveInputQueue(chat.DefaultInputQueue);

        Assert.False(removed);
        Assert.Single(chat.InputQueues);
    }

    [Fact]
    public async Task EnqueueUserMessage_ToQueuedQueue_PublishesImmediatelyWhenIdle()
    {
        // CreateChat() with an empty streaming response produces no assistant item in History
        // (empty streams leave History with only the user message — see EmptyStream_HistoryEmpty_AfterTurnEnd).
        // Use a non-empty response so that History.Count >= 2 is satisfiable.
        await using var chat = CreateChat(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ok")] });
        var queue = chat.QueueManager.CreateInputQueue();

        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
        chat.EnqueueUserMessage("queued later", queue);
        await WaitForConditionAsync(chat.History, () => chat.History.Count >= 2, "queued message to publish to history", cts.Token);

        Assert.Equal(2, chat.History.Count);
        Assert.Equal("queued later", GetText(chat.History[0].Contents));
        Assert.Empty(queue.Items);
    }

    [Fact]
    public async Task EnqueueUserMessage_ToQueuedQueue_WaitsWhileBusy()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "working "));
        var blockedSecond = stream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, "done")
            {
                FinishReason = ChatFinishReason.Stop,
            },
            isReady: false);
        var blockedComplete = stream.Complete(isReady: false);
        await using var chat = CreateChat(client);

        var queue = chat.QueueManager.CreateInputQueue();
        chat.EnqueueUserMessage("start");
        await WaitForConditionAsync(chat.RunningItems, () => chat.RunningItems.Count > 0, "first queued run to start");

        chat.EnqueueUserMessage("queued while busy", queue);
        Assert.Single(queue.Items);
        Assert.Single(chat.History);

        blockedSecond.MarkReady();
        blockedComplete.MarkReady();
        await WaitForConditionAsync(chat.RunningItems, () => chat.RunningItems.Count == 0, "busy run to finish");
    }

    [Fact]
    public async Task UpdateQueueItem_PreservesImageAttachments()
    {
        await using var chat = CreateChat();
        var queue = chat.QueueManager.CreateInputQueue(immediacy: AgentInputQueueImmediacy.Held);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO3ZfV0AAAAASUVORK5CYII=");
        chat.EnqueueUserContents([new TextContent("hello"), new DataContent(png, "image/png")], chat.InputQueues[1]);

        var updated = chat.QueueManager.UpdateQueueItem(queue, 0, "edited");

        Assert.True(updated);
        Assert.Equal(2, queue.Items[0].Contents.Count);
        Assert.Equal("edited", queue.Items[0].Contents.OfType<TextContent>().Single().Text);
        Assert.IsType<DataContent>(queue.Items[0].Contents[1]);
    }

    [Fact]
    public void AgentInputQueue_RaisesChangedWhenItemsMutate()
    {
        var queue = new AgentInputQueue();
        var changedCount = 0;
        queue.Changed += (_, _) => changedCount++;

        queue.Enqueue([
            new AgentInputItem
            {
                Messages = [new ChatMessage(ChatRole.User, "hello")],
            },
        ]);
        var items = queue.Items;
        queue.TryRemoveAt(ref items, 0);

        Assert.Equal(2, changedCount);
    }

    [Fact]
    public async Task ProviderException_AppendsDiagnosticRoleErrorContent()
    {
        // Reproduces GitHub issue #267 (Bug 2): the provider error item must carry DiagnosticChatRole
        // so the renderer does not emit a second [assistant] header inside the same assistant turn.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueException(new InvalidOperationException("budget limit"));
        await using var chat = CreateChat(client);

        chat.EnqueueUserMessage("hello");
        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Any(item =>
                item.Role == AgentChatHistoryItem.DiagnosticChatRole &&
                item.Contents.OfType<ErrorContent>().Any()),
            "error content turn to be appended after provider exception");

        var diagnosticErrorTurn = Assert.Single(
            chat.History,
            item => item.Role == AgentChatHistoryItem.DiagnosticChatRole &&
                item.Contents.OfType<ErrorContent>().Any());
        var error = Assert.Single(diagnosticErrorTurn.Contents.OfType<ErrorContent>());
        Assert.Contains("budget limit", error.Message);
    }

    [Fact]
    public async Task ProviderException_RemoteWorkerCause_IsVisibleInDiagnosticErrorContent()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueException(new TransportException("Worker listener could not open.",
            TransportErrorDetails.FromException(new InvalidOperationException(
                "synthetic worker failure", new ArgumentException("synthetic inner cause")))));
        await using var chat = CreateChat(client);

        chat.EnqueueUserMessage("hello");
        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Any(item => item.Role == AgentChatHistoryItem.DiagnosticChatRole
                && item.Contents.OfType<ErrorContent>().Any()),
            "remote worker failure to appear in caller chat");

        var diagnostic = Assert.Single(chat.History, item =>
            item.Role == AgentChatHistoryItem.DiagnosticChatRole
            && item.Contents.OfType<ErrorContent>().Any());
        var message = Assert.Single(diagnostic.Contents.OfType<ErrorContent>()).Message;
        Assert.Contains("InvalidOperationException", message);
        Assert.Contains("synthetic worker failure", message);
        Assert.Contains("synthetic inner cause", message);
    }

    [Fact]
    public async Task CreateUpdateCompleteRunningItem_ChangesCollectionsAndSessionId()
    {
        await using var chat = CreateChat();

        var runningItem = chat.CreateRunningItem(
            new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("working")],
            });
        chat.UpdateRunningItem(
            runningItem,
            [
                new AgentChatHistoryItem
                {
                    Role = ChatRole.Assistant,
                    Contents = [new TextContent("done")],
                },
            ]);
        chat.CompleteRunningItem(runningItem, writeToHistory: false);
        chat.SetAgentSessionId("next-session-id");

        Assert.Empty(chat.RunningItems);
        Assert.Equal("next-session-id", chat.AgentSessionId);
    }

    [Fact]
    public async Task EnqueueUserMessage_UpdatesHistoryAndRunningCollections()
    {
        await using var chat = CreateChat(
            new ChatResponseUpdate(ChatRole.Assistant, "hello")
            {
                FinishReason = ChatFinishReason.Stop,
            });

        chat.EnqueueUserMessage("hi");
        await WaitForConditionAsync(
            [chat.RunningItems, chat.History],
            () => chat.History.Count == 2 && chat.RunningItems.Count == 0,
            "user message to complete and move the assistant response into history");

        Assert.Equal(2, chat.History.Count);
        Assert.Equal(ChatRole.User, chat.History[0].Role);
        Assert.Equal(ChatRole.Assistant, chat.History[1].Role);
        Assert.Equal("hello", GetText(chat.History[1].Contents));
        Assert.Empty(chat.RunningItems);
    }

    [Fact]
    public async Task EnqueueUserMessage_StartsProcessingLoopWhenItHasNotBegun()
    {
        await using var chat = await CreateUnstartedChatAsync();

        chat.EnqueueUserMessage("hi");

        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Any(item => item.Role == ChatRole.Assistant && GetText(item.Contents).Contains("hello", StringComparison.Ordinal)),
            "queued user message to start processing and produce assistant output");
    }

    [Fact]
    public async Task SteeringMessage_InjectedWhileRunActive_AppearsAtInjectionPointInRunningItem()
    {
        // Arrange: a chat client that exposes a ToolResultSteeringMiddleware via GetService while
        // delegating actual streaming to a DeterministicTestChatClient. This lets the test fire
        // MessagesInjected (via a real tool-result middleware call) mid-stream, verifying that the
        // steering message ends up at the update-count boundary where it was injected (#42).
        var innerClient = new DeterministicTestChatClient();
        var stream = innerClient.EnqueueStreamingResponse();

        // "first " arrives immediately; "second" is held until after steering injection.
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "first "));
        var blockedSecond = stream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, "second") { FinishReason = ChatFinishReason.Stop },
            isReady: false);
        var blockedComplete = stream.Complete(isReady: false);

        var queueManager = new AgentInputQueueManager();
        await using var compositeClient = new SteeringPassthroughChatClient(innerClient, queueManager);
        await using var chat = CreateChat(compositeClient);

        // Act: start the run, wait for "first " to land in the running item, then inject steering
        // at that boundary before releasing the rest of the stream.
        chat.EnqueueUserMessage("user turn");
        
        // Phase 1: wait for the running item to be created (outer collection notification)
        await WaitForConditionAsync(
            chat.RunningItems,
            () => chat.RunningItems.Count > 0,
            "running item to be created");
        
        // Phase 2: wait on the inner collection for the "first" token (inner collection notification)
        await WaitForConditionAsync(
            chat.RunningItems[0].Items,
            () => chat.RunningItems[0].Items.Count > 0
                  && GetText(chat.RunningItems[0].Items[0].Contents).Contains("first"),
            "first streaming update to appear in running item");

        queueManager.Enqueue(
            queueManager.ImmediateQueue,
            [new AgentInputItem { Messages = [new ChatMessage(ChatRole.User, "steer me")] }]);
        await compositeClient.SteeringMiddleware.GetResponseAsync(
            [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "done")])]);

        blockedSecond.MarkReady();
        blockedComplete.MarkReady();

        await WaitForConditionAsync(chat.History, () => chat.History.Count >= 4, "history to contain user + first + steer + second");

        // Assert: user turn, then assistant "first ", then steering user message, then assistant "second".
        // The steering appears at the update boundary where it was injected, not before or after the full turn.
        Assert.Equal(4, chat.History.Count);
        Assert.Equal(ChatRole.User, chat.History[0].Role);
        Assert.Equal(ChatRole.Assistant, chat.History[1].Role);
        Assert.Equal("first ", GetText(chat.History[1].Contents));
        Assert.Equal(ChatRole.User, chat.History[2].Role);
        Assert.Equal("steer me", GetText(chat.History[2].Contents));
        Assert.Equal(ChatRole.Assistant, chat.History[3].Role);
        Assert.Equal("second", GetText(chat.History[3].Contents));
    }

    [Fact]
    public async Task CreateAsync_OnTaskRunThread_WithExplicitForegroundScheduler_UsesThatSchedulerAndProcessesMessages()
    {
        // Regression test for GitHub issue #70: before e51ec14, AgentChat was created on the UI thread
        // so SynchronizationContext.Current was the Avalonia dispatcher. After e51ec14, creation moved
        // inside Task.Run where SynchronizationContext.Current is null, causing AgentChat to fall back
        // to its internal ConcurrentExclusiveSchedulerPair rather than the UI scheduler. The fix
        // captures the UI scheduler before entering Task.Run and passes it via ForegroundScheduler so
        // the processing loop always uses the correct scheduler regardless of the construction thread.

        // Arrange: set up a response stream and capture an explicit scheduler to simulate the UI
        // scheduler that would be captured on the real UI thread before Task.Run.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "pong")
        {
            FinishReason = ChatFinishReason.Stop,
        });
        stream.Complete();

        // Use a distinct ConcurrentExclusiveSchedulerPair as a stand-in for the UI scheduler.
        var uiSchedulerPair = new System.Threading.Tasks.ConcurrentExclusiveSchedulerPair();
        var capturedForegroundScheduler = uiSchedulerPair.ExclusiveScheduler;

        // Act: create the chat inside Task.Run (no SynchronizationContext on that thread), but
        // supply the pre-captured scheduler so the processing loop uses the right scheduler.
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        await using var chat = await Task.Run(async () =>
            await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentDefinition = agentDefinition,
                ConfiguredStore = persistenceStore,
                ClientOverride = client,
                DisplayNameOverride = "test-chat",
                ForegroundScheduler = capturedForegroundScheduler,
            }));

        // Assert: the private foregroundScheduler field is the one we passed in, not the internal
        // fallback ExclusiveScheduler that would be chosen when SynchronizationContext.Current is null.
        var foregroundSchedulerField = typeof(AgentChat).GetField(
            "foregroundScheduler",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(foregroundSchedulerField);
        var actualScheduler = foregroundSchedulerField!.GetValue(chat);
        Assert.Same(capturedForegroundScheduler, actualScheduler);

        // Also verify messages are processed end-to-end on that scheduler.
        chat.EnqueueUserMessage("ping");
        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Count == 2 && chat.History[^1].Role == ChatRole.Assistant,
            "assistant response to complete");

        Assert.Equal(2, chat.History.Count);
        Assert.Equal("pong", GetText(chat.History[1].Contents));
    }

    /// <summary>
    /// A <see cref="TaskScheduler"/> that executes all queued tasks on a single dedicated thread,
    /// so tests can assert that work actually ran on the foreground scheduler by comparing thread ids.
    /// </summary>
    private sealed class DedicatedThreadTaskScheduler : TaskScheduler, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Task> queue = [];
        private readonly Thread thread;

        public DedicatedThreadTaskScheduler()
        {
            this.thread = new Thread(() =>
            {
                foreach (var task in this.queue.GetConsumingEnumerable())
                {
                    this.TryExecuteTask(task);
                }
            })
            {
                IsBackground = true,
                Name = "test-foreground-scheduler",
            };
            this.thread.Start();
        }

        public int ThreadId => this.thread.ManagedThreadId;

        protected override IEnumerable<Task>? GetScheduledTasks() => null;

        protected override void QueueTask(Task task) => this.queue.Add(task);

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        public void Dispose() => this.queue.CompleteAdding();
    }

    [Fact]
    public async Task StartProcessingLoop_ChatCreatedOnBackgroundThread_HistoryMutationsRunOnForegroundScheduler()
    {
        // Regression test for GitHub issue #908: since 873bc7ae, StartProcessingLoop invoked
        // RunProcessLoopAsync eagerly on the calling thread, so Task.Factory.StartNew(...,
        // foregroundScheduler) wrapped an already-running task and scheduled nothing. A chat created
        // on a background thread (the production shape for loaded sessions) then mutated History on
        // thread-pool threads instead of the foreground scheduler.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "pong")
        {
            FinishReason = ChatFinishReason.Stop,
        });
        stream.Complete();

        using var scheduler = new DedicatedThreadTaskScheduler();
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        await using var chat = await Task.Run(() => AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = client,
            DisplayNameOverride = "test-chat",
            ForegroundScheduler = scheduler,
        }));

        var notificationThreadIds = new List<int>();
        void OnHistoryChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            lock (notificationThreadIds)
            {
                notificationThreadIds.Add(Environment.CurrentManagedThreadId);
            }
        }

        var historyNotifications = (System.Collections.Specialized.INotifyCollectionChanged)chat.History;
        historyNotifications.CollectionChanged += OnHistoryChanged;
        try
        {
            chat.EnqueueUserMessage("ping");
            await WaitForConditionAsync(
                chat.History,
                () => chat.History.Count == 2 && chat.History[^1].Role == ChatRole.Assistant,
                "assistant response to complete");
        }
        finally
        {
            historyNotifications.CollectionChanged -= OnHistoryChanged;
        }

        lock (notificationThreadIds)
        {
            Assert.NotEmpty(notificationThreadIds);
            Assert.All(notificationThreadIds, threadId => Assert.Equal(scheduler.ThreadId, threadId));
        }
    }

    [Fact]
    public async Task StartProcessingLoop_ChatCreatedOnBackgroundThread_RunningItemMutationsRunOnForegroundScheduler()
    {
        // Companion to the History test above (GitHub issue #908): the running-item container
        // lifecycle (CreateRunningItem/CompleteRunningItem) executes inline in the process loop, so
        // it must also land on the foreground scheduler when the chat is created on a background thread.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "pong")
        {
            FinishReason = ChatFinishReason.Stop,
        });
        stream.Complete();

        using var scheduler = new DedicatedThreadTaskScheduler();
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        await using var chat = await Task.Run(() => AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = client,
            DisplayNameOverride = "test-chat",
            ForegroundScheduler = scheduler,
        }));

        var notificationThreadIds = new List<int>();
        void OnRunningItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            lock (notificationThreadIds)
            {
                notificationThreadIds.Add(Environment.CurrentManagedThreadId);
            }
        }

        var runningItemsNotifications = (System.Collections.Specialized.INotifyCollectionChanged)chat.RunningItems;
        runningItemsNotifications.CollectionChanged += OnRunningItemsChanged;
        try
        {
            chat.EnqueueUserMessage("ping");
            await WaitForConditionAsync(
                [chat.RunningItems, chat.History],
                () => chat.RunningItems.Count == 0
                    && chat.History.Count == 2
                    && chat.History[^1].Role == ChatRole.Assistant,
                "streaming run to complete");
        }
        finally
        {
            runningItemsNotifications.CollectionChanged -= OnRunningItemsChanged;
        }

        lock (notificationThreadIds)
        {
            Assert.NotEmpty(notificationThreadIds);
            Assert.All(notificationThreadIds, threadId => Assert.Equal(scheduler.ThreadId, threadId));
        }
    }

    [Fact]
    public async Task PerServiceCallPersistence_AssistantResponsePersistedBeforeSecondServiceCallCompletes()
    {
        // Arrange: register a zero-argument tool so FunctionInvokingChatClient can execute the
        // tool call returned by the first LLM response and make a second service call.
        var simpleTool = AIFunctionFactory.Create(() => "tool result", "simple_tool", "A simple test tool.");
        var toolsetFactory = ToolsetFactory.CreateNamedToolsetFactory(
            "test_tools",
            (_, _) => Task.FromResult<Microsoft.Agents.AI.AIContextProvider?>(
                ToolsetFactory.CreateFixedToolset(simpleTool)));
        var agentServices = new AgentServices { ToolsetFactory = toolsetFactory };

        var client = new DeterministicTestChatClient();

        // First service call: the LLM invokes simple_tool.
        var firstStream = client.EnqueueStreamingResponse();
        firstStream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, [
            new FunctionCallContent("call-1", "simple_tool", new System.Collections.Generic.Dictionary<string, object?>()),
        ])
        {
            FinishReason = ChatFinishReason.ToolCalls,
        });
        firstStream.Complete();

        // Second service call: blocked until the test releases it, keeping the run in-flight.
        var secondStream = client.EnqueueStreamingResponse(isReady: false);

        var store = new SignalingPersistenceStore();
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
            """
            {
              "kind": "prompt",
              "name": "echo-agent",
              "model": { "id": "echo", "provider": "echo", "apiType": "Echo" },
              "tools": [{ "kind": "test_tools", "description": "Test tool set" }]
            }
            """);

        // OverrideUseProvidedChatClientAsIs = false so the framework inserts
        // FunctionInvokingChatClient and PerServiceCallChatHistoryPersistingChatClient.
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = store,
            ClientOverride = client,
            DisplayNameOverride = "test-chat",
            AgentServices = agentServices,
            OverrideUseProvidedChatClientAsIs = false,
        });

        // Act: send a user message to start the run.
        chat.EnqueueUserMessage("call the tool");

        // Wait for two StoreAsync calls:
        //   1st: ProvideChatHistoryAsync stores the user message before the first LLM call.
        //   2nd: StoreChatHistoryAsync stores the LLM's tool-call response after the first LLM call.
        await store.WaitForStoreAsync(CancellationToken.None);
        await store.WaitForStoreAsync(CancellationToken.None);

        // Assert: the run is still in-flight (second call is blocked) but the store already
        // contains the assistant's tool-call response from the first service call.
        var sessionId = chat.AgentSessionId;
        var messages = await store.ReadMessagesAsync(
            new ReadMessagesRequest { AgentSessionId = sessionId },
            CancellationToken.None);

        Assert.Contains(messages, m =>
            m.Role == ChatRole.Assistant &&
            m.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == "call-1"));

        // Release the second service call and let the run complete.
        secondStream.MarkReady();
        secondStream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "Done.")
        {
            FinishReason = ChatFinishReason.Stop,
        });
        secondStream.Complete();

        await WaitForConditionAsync(
            chat.RunningItems,
            () => chat.RunningItems.Count == 0,
            "run to complete after releasing the second stream");
    }

    private const string ScriptedToolsetAgentDefinitionJson =
        """
        {
          "kind": "prompt",
          "name": "echo-agent",
          "model": {
            "id": "echo",
            "provider": "echo",
            "apiType": "Echo"
          },
          "tools": [
            { "kind": "scripted_kind", "description": "Scripted toolset" }
          ]
        }
        """;

    private static DeterministicTestChatClient CreateEchoClient()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "pong")
        {
            FinishReason = ChatFinishReason.Stop,
        });
        stream.Complete();
        return client;
    }

    // Starts creation of a chat whose only toolset is backed by the supplied provider, returning the
    // in-flight creation task together with the constructed chat instance (captured via the
    // onConstructed hook before InitializeAsync runs) so a test can interact with the chat while
    // tool initialization is still in progress.
    private static (Task<AgentChat> CreateTask, AgentChat Chat) StartChatWithScriptedToolset(
        AIContextProvider provider,
        IChatClient? client = null)
    {
        var toolsetFactory = ToolsetFactory.CreateNamedToolsetFactory(
            kind: "scripted_kind",
            createToolsetAsync: (_, _) => Task.FromResult<AIContextProvider?>(provider));
        var request = new InternalCreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(ScriptedToolsetAgentDefinitionJson),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ClientOverride = client ?? new DeterministicTestChatClient(),
            DisplayNameOverride = "test-chat",
            AgentServices = new AgentServices { ToolsetFactory = toolsetFactory },
        };

        AgentChat? captured = null;
        var task = AgentChat.CreateAsync(request, c => captured = c);
        return (task, captured!);
    }

    [Fact]
    public async Task InitializeAsync_WithQueuedInputBeforeReady_WaitsForToolsBeforeFirstTurn()
    {
        var invoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = CreateEchoClient();
        var provider = new ScriptedToolsetContextProvider(
            tools: [new WebSearchTool()],
            invoked: invoked,
            release: release.Task);
        var (createTask, chat) = StartChatWithScriptedToolset(provider, client);
        await using var _ = chat;

        // Enqueue user input while tool initialization is still gated. The message remains queued,
        // and no model request starts with an incomplete tool list.
        await invoked.Task;
        chat.EnqueueUserMessage("early");
        await Task.Factory.StartNew(
            static () => { },
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            chat.ForegroundSchedulerForTesting);
        Assert.False(client.WaitForRequestAsync().IsCompleted);

        release.TrySetResult();
        await createTask;
        using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.WaitForRequestAsync(requestTimeout.Token);
        await WaitForConditionAsync(
            chat.RunningItems,
            () => chat.RunningItems.Count == 0,
            "all running items to clear with no orphan");

        Assert.Empty(chat.RunningItems);
        Assert.Contains(chat.History, item => item.Role == ChatRole.Assistant);
    }

    [Fact]
    public async Task InitializeMcpTools_QueuedInputRunsAfterInitializationWithoutRacingRunningItems()
    {
        var invoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ScriptedToolsetContextProvider(
            tools: [new WebSearchTool()],
            invoked: invoked,
            release: release.Task);
        var (createTask, chat) = StartChatWithScriptedToolset(provider, CreateEchoClient());
        await using var _ = chat;

        await invoked.Task;
        chat.EnqueueUserMessage("ping");
        release.TrySetResult();

        // Initialization and the queued turn complete in order without a concurrent-mutation
        // exception or leftover running item.
        await createTask;
        await chat.Initialization;
        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Any(item => item.Role == ChatRole.Assistant),
            "queued run to complete after tool init");
        await WaitForConditionAsync(
            chat.RunningItems,
            () => chat.RunningItems.Count == 0,
            "running items to drain");

        Assert.Empty(chat.RunningItems);
        Assert.Contains(chat.Tools, root => root.Kind == "scripted_kind");
    }

    [Fact]
    public async Task IsChatRunning_WhenRunningItemsEmptied_BecomesFalse()
    {
        // AgentViewModel.IsChatRunning is derived purely from RunningItems.Count > 0, so the
        // indicator turns off exactly when the running-item collection is cleared.
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();

        // Gate the turn's terminal update so the run is deterministically held in-flight. Without
        // this the loop can drive RunningItems 0 -> 1 -> 0 before the test observes the transient
        // count > 0 state, causing the untimeouted wait to miss it and hang under load. Holding the
        // gate guarantees the running item is present when we assert IsChatRunning is true; releasing
        // it lets the collection drain so IsChatRunning turns back off.
        var gate = stream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, "answer")
            {
                FinishReason = ChatFinishReason.Stop,
            },
            isReady: false);
        stream.Complete();
        await using var chat = CreateChat(client);

        // Bounded timeout so a regression fails fast with a clear message instead of hanging.
        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));

        bool IsChatRunning() => chat.RunningItems.Count > 0;

        chat.EnqueueUserMessage("hi");
        await WaitForConditionAsync(chat.RunningItems, () => chat.RunningItems.Count > 0, "run to start", cts.Token);
        Assert.True(IsChatRunning());

        gate.MarkReady();

        await WaitForConditionAsync(chat.RunningItems, () => chat.RunningItems.Count == 0, "run to finish", cts.Token);
        Assert.False(IsChatRunning());
    }

    private static string DiagnosticText(AgentChatHistoryItem item)
        => string.Concat(item.Contents.Select(static content => content switch
        {
            TextContent text => text.Text,
            ErrorContent error => error.Message,
            _ => string.Empty,
        }));

    private static string FirstDiagnosticText(AgentChatRunningItem runningItem)
        => runningItem.Items.Count > 0 ? DiagnosticText(runningItem.Items[0]) : string.Empty;

    [Fact]
    public async Task InitializeAsync_SessionInitialization_CreatesAndClearsRunningItem()
    {
        var seenRunningTexts = new List<string>();
        void Capture(AgentChat chat)
            => ((System.Collections.Specialized.INotifyCollectionChanged)chat.RunningItems).CollectionChanged +=
                (_, e) =>
                {
                    if (e.NewItems is null)
                    {
                        return;
                    }

                    foreach (AgentChatRunningItem item in e.NewItems)
                    {
                        lock (seenRunningTexts)
                        {
                            seenRunningTexts.Add(FirstDiagnosticText(item));
                        }
                    }
                };

        var request = new InternalCreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ClientOverride = new DeterministicTestChatClient(),
            DisplayNameOverride = "test-chat",
        };
        await using var chat = await AgentChat.CreateAsync(request, Capture);

        Assert.Contains(seenRunningTexts, text => text == "Loading session");
        Assert.Empty(chat.RunningItems);
    }

    [Fact]
    public async Task InitializeCustomTool_WhenToolsetLoadThrows_UnpersistedHistoryContainsExceptionAndFailedStep()
    {
        var failure = new InvalidOperationException("toolset boom");
        var provider = new ScriptedToolsetContextProvider(failure: failure);
        var (createTask, chat) = StartChatWithScriptedToolset(provider);
        await using var _ = chat;
        await createTask;
        await chat.Initialization;

        var diagnostics = chat.History.Select(DiagnosticText).ToArray();
        Assert.Contains(diagnostics, text =>
            text.Contains("Failed to load toolset 'scripted_kind'", StringComparison.Ordinal)
            && text.Contains("toolset boom", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, text => text.Contains("Agent startup failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InitializeMcpTools_MultipleToolsets_EmitsIndividualRunningItemsNotSingleLumpedItem()
    {
        var firstFactory = ToolsetFactory.CreateNamedToolsetFactory(
            kind: "kind_a",
            createToolsetAsync: (_, _) => Task.FromResult<AIContextProvider?>(
                ToolsetFactory.CreateFixedToolset(new WebSearchTool())));
        var toolsetFactory = ToolsetFactory.CreateNamedToolsetFactory(
            kind: "kind_b",
            createToolsetAsync: (_, _) => Task.FromResult<AIContextProvider?>(
                ToolsetFactory.CreateFixedToolset(new WebRequestTool())),
            underlyingInstance: firstFactory);

        var seenRunningTexts = new List<string>();
        void Capture(AgentChat chat)
            => ((System.Collections.Specialized.INotifyCollectionChanged)chat.RunningItems).CollectionChanged +=
                (_, e) =>
                {
                    if (e.NewItems is null)
                    {
                        return;
                    }

                    foreach (AgentChatRunningItem item in e.NewItems)
                    {
                        lock (seenRunningTexts)
                        {
                            seenRunningTexts.Add(FirstDiagnosticText(item));
                        }
                    }
                };

        var request = new InternalCreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """
                {
                  "kind": "prompt",
                  "name": "echo-agent",
                  "model": { "id": "echo", "provider": "echo", "apiType": "Echo" },
                  "tools": [
                    { "kind": "kind_a", "description": "Toolset A" },
                    { "kind": "kind_b", "description": "Toolset B" }
                  ]
                }
                """),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ClientOverride = new DeterministicTestChatClient(),
            DisplayNameOverride = "test-chat",
            AgentServices = new AgentServices { ToolsetFactory = toolsetFactory },
        };
        await using var chat = await AgentChat.CreateAsync(request, Capture);

        await chat.Initialization;

        Assert.Contains(seenRunningTexts, text => text == "Loading toolset kind_a");
        Assert.Contains(seenRunningTexts, text => text == "Loading toolset kind_b");
        Assert.DoesNotContain(seenRunningTexts, text => text.Contains("Agent ready", StringComparison.Ordinal));

        var diagnostics = chat.History.Select(DiagnosticText).ToArray();
        Assert.DoesNotContain(diagnostics, text => text.Contains("Agent ready", StringComparison.Ordinal));
        Assert.Equal(
            2,
            diagnostics.Count(text => text.Contains("Opened toolset", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task CreateAsync_ExposesInitializationTask_CompletesAfterBackgroundMcpInitFinishes()
    {
        // #1430: CreateAsync must return as soon as the chat object and history are available; the
        // toolset/MCP initialization runs in the background and is observable via Initialization.
        var invoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ScriptedToolsetContextProvider(
            tools: [new WebSearchTool()],
            invoked: invoked,
            release: release.Task);
        var (createTask, chat) = StartChatWithScriptedToolset(provider, CreateEchoClient());
        await using var _ = chat;

        // CreateAsync completes without waiting for the gated background tool initialization.
        await createTask;
        await invoked.Task;
        Assert.False(chat.Initialization.IsCompleted);

        // Once the background work is released, the Initialization task completes and the tools land.
        release.TrySetResult();
        await chat.Initialization;
        Assert.True(chat.Initialization.IsCompletedSuccessfully);
        Assert.Contains(chat.Tools, root => root.Kind == "scripted_kind");
    }

    [Fact]
    public async Task InitializeMcpToolsAsync_PerServer_CreatesRunningItemAndUpdatesStatusAsItProgresses()
    {
        // #1430: each background load operation gets its own running item whose status advances from
        // "loading" while in progress to the "opened tools" summary once it finishes.
        var invoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ScriptedToolsetContextProvider(
            tools: [new WebSearchTool()],
            invoked: invoked,
            release: release.Task);
        var (createTask, chat) = StartChatWithScriptedToolset(provider, CreateEchoClient());
        await using var _ = chat;

        await createTask;

        // While the operation is in progress the per-operation running item shows a live "loading"
        // status.
        await invoked.Task;
        await WaitForConditionAsync(
            chat.RunningItems,
            () => chat.RunningItems.Any(item => FirstDiagnosticText(item) == "Loading toolset scripted_kind"),
            "a per-operation 'loading' running item to appear while initialization is in progress");

        // Completing the operation updates that same running item to the opened-tools summary and
        // then drains it.
        release.TrySetResult();
        await chat.Initialization;
        await WaitForConditionAsync(
            chat.RunningItems,
            () => chat.RunningItems.Count == 0,
            "the per-operation running item to drain once initialization completes");
        Assert.Contains(
            chat.History.Select(DiagnosticText),
            text => text.Contains("Opened toolset", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InitializeMcpToolsAsync_SingleServerFails_ProducesFailedRunningItemButChatStaysUsable()
    {
        // #1430: a single toolset/server failing must surface a failed running item without faulting
        // Initialization or making the chat unusable.
        var failure = new InvalidOperationException("toolset boom");
        var provider = new ScriptedToolsetContextProvider(failure: failure);
        var (createTask, chat) = StartChatWithScriptedToolset(provider, CreateEchoClient());
        await using var _ = chat;

        await createTask;

        // The background initialization completes successfully (failures are caught per-operation).
        await chat.Initialization;
        Assert.True(chat.Initialization.IsCompletedSuccessfully);
        Assert.Contains(
            chat.History.Select(DiagnosticText),
            text => text.Contains("Failed to load toolset 'scripted_kind'", StringComparison.Ordinal)
                && text.Contains("toolset boom", StringComparison.Ordinal));

        // The chat is still usable: a queued turn is processed and answered.
        chat.EnqueueUserMessage("still-there");
        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Any(item => item.Role == ChatRole.Assistant),
            "the chat to answer a queued turn after a single server failed");
    }

    [Fact]
    public async Task InitializeMcpRuntimeToolAsync_InteractiveOAuth_ProducesGatheringCredentialsRunningItem()
    {
        // #1430: while an OAuth MCP server resolves its credentials during background connection, a
        // "gathering credentials" running item is surfaced so the otherwise-ready session shows the
        // in-flight authentication. The credential catalog signals and then throws so the assertion
        // is deterministic and no network connection is attempted.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new Mock<IMcpOAuthCredentialRequestCatalog>();
        catalog.Setup(value => value.CreateRequest(
                It.IsAny<McpTool>(), It.IsAny<AccessRequestor>(),
                It.IsAny<CredentialUseDescriptor>(), It.IsAny<AccessPresentationScope>()))
            .Callback(() => reached.TrySetResult())
            .Throws(new InvalidOperationException("credential configuration failed (test)."));

        var seenRunningTexts = new List<string>();
        var gatheringCredentialsObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Capture(AgentChat chat)
            => ((System.Collections.Specialized.INotifyCollectionChanged)chat.RunningItems).CollectionChanged +=
                (_, e) =>
                {
                    if (e.NewItems is null)
                    {
                        return;
                    }

                    foreach (AgentChatRunningItem item in e.NewItems)
                    {
                        lock (seenRunningTexts)
                        {
                            var text = FirstDiagnosticText(item);
                            seenRunningTexts.Add(text);
                            if (text.Contains("Gathering credentials for oauth-server", StringComparison.Ordinal))
                            {
                                gatheringCredentialsObserved.TrySetResult();
                            }
                        }
                    }
                };

        var agentDefinition = (PromptAgent)AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        agentDefinition.Tools =
        [
            new McpTool
            {
                ServerName = "oauth-server",
                Connection = new OAuthConnection
                {
                    Endpoint = "https://example.test/mcp",
                    ClientId = "public-test-client",
                },
            },
        ];
        var request = new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ClientOverride = CreateEchoClient(),
            DisplayNameOverride = "test-chat",
            AgentServices = new AgentServices
            {
                AccessBroker = Mock.Of<IAccessBroker>(),
                McpOAuthCredentials = catalog.Object,
            },
        };

        await using var chat = await AgentChat.CreateAsync(request, Capture);

        // The background init reached credential resolution, and Initialization completes (the OAuth
        // failure is caught per-server).
        await chat.Initialization;
        Assert.True(reached.Task.IsCompletedSuccessfully);

        // Initialization does not await the foreground collection notification.
        await gatheringCredentialsObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));

        List<string> Snapshot()
        {
            lock (seenRunningTexts)
            {
                return [.. seenRunningTexts];
            }
        }

        Assert.Contains(Snapshot(),
            text => text.Contains("Gathering credentials for oauth-server", StringComparison.Ordinal));
    }

    private static string GetText(IReadOnlyList<AIContent> contents)
        => string.Concat(contents.OfType<TextContent>().Select(static content => content.Text));

    private static string GetReasoningText(IReadOnlyList<AIContent> contents)
        => string.Concat(contents.OfType<TextReasoningContent>().Select(static content => content.Text));

    private static string GetDisplayText(IReadOnlyList<AIContent> contents)
        => string.Concat(contents.Select(static content => content switch
        {
            TextContent textContent => textContent.Text,
            TextReasoningContent => string.Empty,
            ToolCallContent => string.Empty,
            ToolResultContent => string.Empty,
            DataContent dataContent when !string.IsNullOrWhiteSpace(dataContent.MediaType) => $"[{dataContent.MediaType}]",
            DataContent => "[data]",
            UriContent uriContent when !string.IsNullOrWhiteSpace(uriContent.MediaType) => $"[{uriContent.MediaType}] {uriContent.Uri}",
            UriContent uriContent => uriContent.Uri.ToString(),
            _ => $"[{content.GetType().Name}]",
        }));

    private static async Task<AgentChat> CreateUnstartedChatAsync()
    {
        var testClient = new DeterministicTestChatClient();
        var stream = testClient.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "hello")
        {
            FinishReason = ChatFinishReason.Stop,
        });
        stream.Complete();

        var chatClientAgent = new ChatClientAgent(
            testClient,
            new ChatClientAgentOptions
            {
                UseProvidedChatClientAsIs = true,
            });

        var session = await chatClientAgent.CreateSessionAsync(CancellationToken.None);
        var agentChatSession = new AgentChatSession(chatClientAgent, session);

        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        var request = new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            DisplayNameOverride = "test-chat",
        };

        var constructor = typeof(AgentChat).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: new[] { typeof(InternalCreateAgentChatRequest) },
            modifiers: null);
        if (constructor is null)
        {
            throw new InvalidOperationException("AgentChat constructor not found.");
        }

        var chat = (AgentChat)constructor.Invoke(new object[] { request });
        var sessionField = typeof(AgentChat).GetField("session", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("session field not found.");
        sessionField.SetValue(chat, agentChatSession);
        return chat;
    }

    // Delegates streaming to an inner DeterministicTestChatClient while exposing a separate
    // ToolResultSteeringMiddleware via GetService so that AgentChat.InitializeAsync subscribes
    // to MessagesInjected. This lets tests fire steering injection mid-run by calling
    // SteeringMiddleware.GetResponseAsync with a tool-result message.
    private sealed class SteeringPassthroughChatClient : IAsyncDisposable, IChatClient
    {
        private readonly DeterministicTestChatClient inner;
        private readonly ToolResultSteeringMiddleware steeringMiddleware;

        public SteeringPassthroughChatClient(DeterministicTestChatClient inner, AgentInputQueueManager queueManager)
        {
            this.inner = inner;
            var stub = new StubInnerForSteering();
            this.steeringMiddleware = new ToolResultSteeringMiddleware(stub, queueManager);
        }

        public ToolResultSteeringMiddleware SteeringMiddleware => this.steeringMiddleware;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => this.inner.GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => this.inner.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ToolResultSteeringMiddleware)
                ? this.steeringMiddleware
                : this.inner.GetService(serviceType, serviceKey);

        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class StubInnerForSteering : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
                => Task.FromResult(new ChatResponse());

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask;
                yield break;
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public void Dispose() { }
        }
    }

    private sealed class ModelTestChatClient(string modelId) : IChatClient, Llm.SlashCommands.IModelSlashCommandClient
    {
        private readonly DeterministicTestChatClient inner = new();

        public event EventHandler? ModelChanged;

        public string ModelId { get; private set; } = modelId;

        public Task SetModelIdAsync(string newModelId, CancellationToken cancellationToken)
        {
            this.ModelId = newModelId;
            this.ModelChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<GitHub.Copilot.ModelInfo>> ListModelsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<GitHub.Copilot.ModelInfo>>([]);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => this.inner.GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => this.inner.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(Llm.SlashCommands.IModelSlashCommandClient)
                ? this
                : this.inner.GetService(serviceType, serviceKey);

        public void Dispose() => this.inner.Dispose();
    }

    [Fact]
    public async Task UpdateParameterValues_SetsWorkingDirectoryInAdditionalProperties()
    {
        await using var chat = await AgentFactory.CreateAgentChatAsync(new CreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {
                  "kind": "prompt",
                  "name": "test-agent",
                  "model": { "id": "echo", "provider": "echo", "apiType": "Echo" }
                }
                """),
        });

        chat.UpdateParameterValues(new Dictionary<string, string> { ["working-directory"] = @"C:\updated" });

        var chatOptions = (ChatClientAgentOptions?)typeof(AgentChat)
            .GetField("chatOptions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(chat);
        Assert.NotNull(chatOptions);
        var additionalProperties = chatOptions.ChatOptions!.AdditionalProperties;
        Assert.NotNull(additionalProperties);
        Assert.Equal(@"C:\updated", additionalProperties["working-directory"] as string);
    }

    [Fact]
    public async Task UpdateParameterValues_ChangesSessionSignatureForCopilotClient()
    {
        await using var chat = await AgentFactory.CreateAgentChatAsync(new CreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {
                  "kind": "prompt",
                  "name": "test-agent",
                  "model": {
                    "id": "echo",
                    "provider": "echo",
                    "apiType": "Echo",
                    "options": { "additionalProperties": { "working-directory": "C:\\original" } }
                  }
                }
                """),
        });

        var chatOptions = (ChatClientAgentOptions?)typeof(AgentChat)
            .GetField("chatOptions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(chat);
        var signatureBefore = CopilotSdkChatClient.ComputeSessionSignature(chatOptions!.ChatOptions);

        chat.UpdateParameterValues(new Dictionary<string, string> { ["working-directory"] = @"C:\updated" });

        var signatureAfter = CopilotSdkChatClient.ComputeSessionSignature(chatOptions.ChatOptions);
        Assert.NotEqual(signatureBefore, signatureAfter);
    }

    [Fact]
    public async Task RunSingleTurnAsync_WithDeterministicClient_StreamsUpdates()
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "hello-single-turn"));
        stream.Complete();

        await using var chat = CreateChat(client);

        var updates = new System.Collections.Generic.List<ChatResponseUpdate>();
        await foreach (var update in chat.RunSingleTurnAsync(
            [new ChatMessage(ChatRole.User, "prompt")],
            CancellationToken.None))
        {
            updates.Add(update);
        }

        var text = string.Concat(updates.Select(static u => u.Text));
        Assert.Contains("hello-single-turn", text);
    }

    [Fact]
    public async Task RunSingleTurnAsync_WithNullPersistenceStore_SendsOnlyLatestMessage()
    {
        var client = new DeterministicTestChatClient();
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);

        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = NullAgentPersistenceStore.Instance,
            ClientOverride = client,
            DisplayNameOverride = "null-store-test",
            OverrideUseProvidedChatClientAsIs = false,
        });

        // Turn 1
        var stream1 = client.EnqueueStreamingResponse();
        stream1.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "response-1"));
        stream1.Complete();
        await DrainSingleTurnAsync(chat.RunSingleTurnAsync(
            [new ChatMessage(ChatRole.User, "message-1")],
            CancellationToken.None));

        // Turn 2
        var stream2 = client.EnqueueStreamingResponse();
        stream2.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "response-2"));
        stream2.Complete();
        await DrainSingleTurnAsync(chat.RunSingleTurnAsync(
            [new ChatMessage(ChatRole.User, "message-2")],
            CancellationToken.None));

        // With NullAgentPersistenceStore, turn 2 should not prepend turn 1's message from storage.
        var lastMessages = client.LastRequestMessages;
        Assert.DoesNotContain(lastMessages, m => (m.Text ?? string.Empty).Contains("message-1"));
        Assert.Contains(lastMessages, m => (m.Text ?? string.Empty).Contains("message-2"));
    }

    private static async Task DrainSingleTurnAsync(IAsyncEnumerable<ChatResponseUpdate> source)
    {
        await foreach (var _ in source)
        {
        }
    }

    /// <summary>
    /// Wraps <see cref="InMemoryAgentPersistenceStore"/> and releases a semaphore after each
    /// <see cref="StoreAsync"/> call so tests can synchronise deterministically on store writes.
    /// </summary>
    private sealed class SignalingPersistenceStore : IAgentPersistenceStore
    {
        private readonly InMemoryAgentPersistenceStore inner = new();
        private readonly SemaphoreSlim storeSignal = new(0);

        public Task WaitForStoreAsync(CancellationToken cancellationToken)
            => this.storeSignal.WaitAsync(cancellationToken);

        public async ValueTask StoreAsync(
            StoreRequestAgent request,
            CancellationToken cancellationToken = default)
        {
            await this.inner.StoreAsync(request, cancellationToken).ConfigureAwait(false);
            this.storeSignal.Release();
        }

        public ValueTask<PersistedAgent?> RestoreAsync(
            RestoreRequest request,
            CancellationToken cancellationToken = default)
            => this.inner.RestoreAsync(request, cancellationToken);

        public ValueTask<Microsoft.Extensions.AI.ChatMessage[]> ReadMessagesAsync(
            ReadMessagesRequest request,
            CancellationToken cancellationToken = default)
            => this.inner.ReadMessagesAsync(request, cancellationToken);

        public ValueTask AddSubAgentLinkAsync(string parentSessionId, string childSessionId, CancellationToken cancellationToken = default)
            => this.inner.AddSubAgentLinkAsync(parentSessionId, childSessionId, cancellationToken);

        public ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(string parentSessionId, CancellationToken cancellationToken = default)
            => this.inner.ReadSubAgentChildIdsAsync(parentSessionId, cancellationToken);
    }

    [Fact]
    public void TryGetSubAgentIdByToolCallId_ReturnsNull_WhenNotRegistered()
    {
        // Verify that a fresh AgentChat returns null for any parentToolCallId
        // before any sub-agent has been registered.
        var chat = CreateChat();

        var result = chat.TryGetSubAgentIdByToolCallId("nonexistent-tool-call-id");

        Assert.Null(result);
    }

    [Fact]
    public async Task Description_DefaultsToEmpty()
    {
        // When no DescriptionOverride is provided, AgentChat.Description should be an empty string.
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = new DeterministicTestChatClient(),
        });

        Assert.Equal(string.Empty, chat.Description);
    }

    [Fact]
    public async Task Description_UsesDescriptionOverride()
    {
        // When DescriptionOverride is set, AgentChat.Description should return that value.
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        var expectedDescription = "This is a test agent description";
        var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = new DeterministicTestChatClient(),
            DescriptionOverride = expectedDescription,
        });

        Assert.Equal(expectedDescription, chat.Description);
    }

    [Fact]
    public async Task AgentChatFromEntity_DisplayName_ReadsFromEntityDisplayName()
    {
        // When creating an AgentChat from entity data with display-name.default,
        // the AgentChat.DisplayName should match the entity display-name value.
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        var entityDisplayName = "My Custom Entity Name";
        var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = new DeterministicTestChatClient(),
            DisplayNameOverride = entityDisplayName,
        });

        Assert.Equal(entityDisplayName, chat.DisplayName);
    }

    [Fact]
    public async Task AgentChatFromEntity_Description_ReadsFromEntityDescription()
    {
        // When creating an AgentChat from entity data with description,
        // the AgentChat.Description should match the entity description value.
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        var entityDescription = "Repository for handling user authentication";
        var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = new DeterministicTestChatClient(),
            DescriptionOverride = entityDescription,
        });

        Assert.Equal(entityDescription, chat.Description);
    }

    [Fact]
    public async Task AgentChatFromEntity_DisplayNameAndDescription_BothReadFromEntity()
    {
        // When creating an AgentChat from entity data with both display-name and description,
        // both AgentChat properties should reflect the entity values.
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        var entityDisplayName = "Authentication Service";
        var entityDescription = "Handles user login and token management";
        var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = new DeterministicTestChatClient(),
            DisplayNameOverride = entityDisplayName,
            DescriptionOverride = entityDescription,
        });

        Assert.Equal(entityDisplayName, chat.DisplayName);
        Assert.Equal(entityDescription, chat.Description);
    }

    // ── Issue #332: EnqueueHelpNote tests ─────────────────────────────────────

    [Fact]
    public async Task EnqueueHelpNote_AddsItemWithHelpRole()
    {
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = new DeterministicTestChatClient(),
            DisplayNameOverride = "test-chat",
        });

        chat.EnqueueHelpNote("Help text goes here");

        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Count > 0,
            "EnqueueHelpNote should add item to history",
            CancellationToken.None);

        var item = Assert.Single(chat.History);
        Assert.Equal(AgentChatHistoryItem.HelpChatRole, item.Role);
    }

    [Fact]
    public async Task EnqueueHelpNote_EmptyText_DoesNotAddItem()
    {
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = new DeterministicTestChatClient(),
            DisplayNameOverride = "test-chat",
        });

        chat.EnqueueHelpNote("");
        chat.EnqueueHelpNote("   ");
        chat.EnqueueHelpNote(null!);

        // Give a brief moment for any tasks to run
        await Task.Delay(50);

        Assert.Empty(chat.History);
    }

    // ── Issue #487: Exception format tests ────────────────────────────────────

    [Fact]
    public async Task ProviderError_IncludesExceptionTypeAndStackTrace()
    {
        // Arrange — create a chat client that throws an exception with a stack trace
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        var chatClient = new DeterministicTestChatClient();
        var stream = chatClient.EnqueueStreamingResponse();
        
        // Simulate a provider exception with a specific type and stack trace
        var exception = new InvalidOperationException("Provider communication failed");
        stream.EnqueueException(exception);
        
        var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = chatClient,
            DisplayNameOverride = "test-chat",
        });

        // Act — send a message that triggers the exception
        chat.EnqueueUserMessage("trigger error");
        
        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Any(h => h.Role == AgentChatHistoryItem.DiagnosticChatRole),
            "Provider error should add diagnostic item",
            CancellationToken.None);

        // Assert — the diagnostic message should include the full exception (type and stack trace)
        var diagnosticItem = chat.History.FirstOrDefault(h => h.Role == AgentChatHistoryItem.DiagnosticChatRole);
        Assert.NotNull(diagnosticItem);
        var errorContent = diagnosticItem.Contents.OfType<ErrorContent>().FirstOrDefault();
        Assert.NotNull(errorContent);
        Assert.Contains("InvalidOperationException", errorContent.Message);
        Assert.Contains("Provider error:", errorContent.Message);
        Assert.Contains("Provider communication failed", errorContent.Message);
    }

    [Fact]
    public async Task RunSlashCommand_TransientResult_IsNotPersistedToStore()
    {
        // Issue #1396: transient slash-command results are shown as non-persisted diagnostic
        // notes. They must land in the visible in-memory History but must NOT be written to
        // the configured store.
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var store = new InMemoryAgentPersistenceStore();
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = store,
            ClientOverride = new DeterministicTestChatClient(),
            DisplayNameOverride = "test-chat",
        });

        chat.EnqueueTransientDiagnostic("Active model: gpt-5");

        await WaitForConditionAsync(
            chat.History,
            () => chat.History.Any(h => h.Role == AgentChatHistoryItem.DiagnosticChatRole),
            "transient diagnostic note to appear in history");

        var note = chat.History.Single(h => h.Role == AgentChatHistoryItem.DiagnosticChatRole);
        Assert.Contains("Active model: gpt-5", note.Contents.OfType<TextContent>().Single().Text);

        // The note must not have been written to the store.
        var persisted = await store.ReadMessagesAsync(
            new ReadMessagesRequest { AgentSessionId = chat.AgentSessionId },
            CancellationToken.None);
        Assert.DoesNotContain(persisted, m =>
            m.Contents.OfType<TextContent>().Any(c => c.Text.Contains("Active model: gpt-5")));
    }

    [Fact]
    public async Task AgentChat_AfterReload_DoesNotContainTransientDiagnosticNotes()
    {
        // Issue #1396: a transient diagnostic note must not reappear after a reload, which
        // rebuilds History from ConfiguredStore.ReadMessagesAsync via LoadInitialHistory.
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var store = new InMemoryAgentPersistenceStore();

        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "world")
        {
            FinishReason = ChatFinishReason.Stop,
        });
        stream.Complete();

        string sessionId;
        await using (var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = store,
            ClientOverride = client,
            DisplayNameOverride = "test-chat",
        }))
        {
            sessionId = chat.AgentSessionId;

            // A real turn so the session is persisted with user + assistant messages.
            chat.EnqueueUserMessage("hello");
            await WaitForConditionAsync(
                chat.History,
                () => chat.History.Count == 2 && chat.History[^1].Role == ChatRole.Assistant,
                "assistant response to complete");

            // Transient diagnostic note — must NOT be persisted.
            chat.EnqueueTransientDiagnostic("Model set to: gpt-5");
            await WaitForConditionAsync(
                chat.History,
                () => chat.History.Any(h => h.Role == AgentChatHistoryItem.DiagnosticChatRole),
                "transient diagnostic note to appear in history");
        }

        // Reload the same session from the same store.
        await using var reloaded = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = sessionId,
            AgentDefinition = null,
            ConfiguredStore = store,
        });

        await reloaded.HistoryPopulated;

        // The persisted user + assistant messages survive; the transient diagnostic note does not.
        Assert.DoesNotContain(reloaded.History, h => h.Role == AgentChatHistoryItem.DiagnosticChatRole);
        Assert.Contains(reloaded.History, h => h.Role == ChatRole.User);
        Assert.Contains(reloaded.History, h => h.Role == ChatRole.Assistant);
    }

    [Fact]
    public void SlashCommandResult_StatusMessage_IsTransientByDefault()
    {
        var result = new Phantom.Workspaces.Llm.SlashCommands.SlashCommandResult { StatusMessage = "x" };
        Assert.True(result.IsTransient);
    }

    [Fact]
    public async Task CreateAsync_WithNameOverride_SetsAgentChatName()
    {
        // Fix #1151: NameOverride on the internal creation request flows onto AgentChat.Name,
        // independent of the DisplayName (which remains the type-level label from client info /
        // DisplayNameOverride).
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        var chatClient = new DeterministicTestChatClient();

        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = chatClient,
            DisplayNameOverride = "General purpose",
            NameOverride = "fix-crash1142",
        });

        Assert.Equal("fix-crash1142", chat.Name);
        Assert.Equal("General purpose", chat.DisplayName);
    }

    [Fact]
    public async Task CreateAsync_WithoutNameOverride_HasEmptyName()
    {
        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        var persistenceStore = new InMemoryAgentPersistenceStore();
        var chatClient = new DeterministicTestChatClient();

        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = persistenceStore,
            ClientOverride = chatClient,
            DisplayNameOverride = "General purpose",
        });

        Assert.Equal(string.Empty, chat.Name);
    }

    [Fact]
    public async Task SetCompletionState_StampsLastUpdatedAtFromInjectedTimeProvider()
    {
        // #1226: guards the write site at AgentChat.SetCompletionState — LastUpdatedAt must be
        // stamped from the injected TimeProvider, not the OS wall clock.
        var timeProvider = new FakeTimeProvider();
        timeProvider.SetUtcNow(new DateTimeOffset(2024, 3, 4, 5, 6, 7, TimeSpan.Zero));

        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ClientOverride = new DeterministicTestChatClient(),
            DisplayNameOverride = "chat",
            TimeProvider = timeProvider,
        });

        timeProvider.Advance(TimeSpan.FromSeconds(30));
        chat.SetCompletionState(AgentChatCompletionState.Succeeded);

        Assert.Equal(timeProvider.GetUtcNow().UtcDateTime, chat.LastUpdatedAt);
    }

    [Fact]
    public async Task SetCompletionState_SecondCallAfterAdvance_BumpsLastUpdatedAt()
    {
        // #1226: two completions on distinct chats with an Advance between them must yield strictly
        // increasing LastUpdatedAt — the ordering invariant the sub-agent tree relies on.
        var timeProvider = new FakeTimeProvider();
        timeProvider.SetUtcNow(new DateTimeOffset(2024, 3, 4, 5, 6, 7, TimeSpan.Zero));

        var agentDefinition = AgentDefinitionLoader.LoadAgentFromJson(DefaultAgentDefinitionJson);
        await using var first = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ClientOverride = new DeterministicTestChatClient(),
            DisplayNameOverride = "first",
            TimeProvider = timeProvider,
        });
        await using var second = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = agentDefinition,
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ClientOverride = new DeterministicTestChatClient(),
            DisplayNameOverride = "second",
            TimeProvider = timeProvider,
        });

        first.SetCompletionState(AgentChatCompletionState.Succeeded);
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        second.SetCompletionState(AgentChatCompletionState.Succeeded);

        Assert.True(second.LastUpdatedAt > first.LastUpdatedAt);
    }

}
