using Microsoft.Extensions.AI;
using System.Reflection;
using System.Runtime.CompilerServices;
using AgentSchema;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class CopilotReceiverOwnedTailTests
{
    [Fact]
    public async Task HostedReceiver_NonemptyTypedTailAndDiagnostic_ReachCompleteHistoryBeforeFailureCleanup()
        => await AssertHostedTailAsync(blockProjection: false);

    [Fact]
    public async Task HostedReceiver_FailureCannotWriteOutsideTheBlockedProviderOccurrenceOwner()
        => await AssertHostedTailAsync(blockProjection: true);

    private static async Task AssertHostedTailAsync(bool blockProjection)
    {
        using var receiver = new CopilotSubAgentChatClient();
        using var hosted = new EnteredHostedReceiver(receiver);
        var store = new InMemoryAgentPersistenceStore();
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {"kind":"prompt","name":"hosted","model":{"id":"github-copilot-subagent","provider":"github-copilot-subagent"},"tools":[]}
                """),
            ConfiguredStore = store,
            ClientOverride = hosted,
            TimeProvider = new FrozenTailTime(),
        });
        await hosted.Entered.Task;
        var completion = (TaskCompletionSource)typeof(AgentChat)
            .GetField("activeTurnCompletion", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(chat)!;
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var capacity = blockProjection ? chat.History.RegisterProjectionCapacity(() =>
        {
            blocked.TrySetResult();
            return release.Task;
        }) : null;
        void ObserveFailure(object? sender, EventArgs args)
        {
            if (chat.CompletionState == AgentChatCompletionState.Failed) failed.TrySetResult();
        }
        chat.CompletionStateChanged += ObserveFailure;
        try
        {
            foreach (var update in Tail()) receiver.Push(update);
            receiver.Fail(new AgentSubagentFailedException("latest failure"));
            if (blockProjection)
            {
                await Task.WhenAll(blocked.Task, failed.Task);
                Assert.False(completion.Task.IsCompleted);
                var pending = Assert.Single(Assert.Single(chat.RunningItems).Items);
                Assert.Equal(ChatRole.Assistant, pending.Role);
                Assert.Empty(pending.Contents);
                release.TrySetResult();
            }
            await completion.Task;
        }
        finally
        {
            release.TrySetResult();
            chat.CompletionStateChanged -= ObserveFailure;
        }
        Assert.Equal(AgentChatCompletionState.Failed, chat.CompletionState);
        Assert.Empty(chat.RunningItems);
        Assert.Equal(3, chat.History.Count);
        Assert.Equal(new[] { ChatRole.Assistant, ChatRole.Assistant, new ChatRole("diagnostic") },
            chat.History.Select(item => item.Role));
        foreach (var item in chat.History)
        {
            Assert.Equal(DateTimeOffset.Parse("2026-01-02T03:04:05Z"), item.Timestamp);
            Assert.False(string.IsNullOrEmpty(item.AssistantRunId));
        }
        Assert.Single(chat.History.Select(item => item.AssistantRunId).Distinct());
        AssertContents(chat.History.Select(item => item.Contents).ToArray());
    }

    [Fact]
    public async Task ReopenedReceiver_DrainsIndependentTypedTail_ThenExactGenerationFailure()
    {
        using var receiver = new CopilotSubAgentChatClient();
        var oldFailure = new AgentSubagentFailedException("old failure");
        var latestFailure = new AgentSubagentFailedException("latest failure");
        receiver.Push(new ChatResponseUpdate(ChatRole.Assistant, "old body") { MessageId = "old-message" });
        receiver.Fail(oldFailure);
        Assert.True(receiver.HasCompletedInvocation);
        await LifecycleReceiverReader.RunAsync(
            token => receiver.GetStreamingResponseAsync([], cancellationToken: token).GetAsyncEnumerator(),
            async old =>
            {
                Assert.True(old.StartRead().IsCompleted);
                Assert.True(await old.ObserveReadAsync());
                Assert.Equal("old-message", old.Current.MessageId);
                Assert.Equal("old body", Assert.IsType<TextContent>(Assert.Single(old.Current.Contents)).Text);
                Assert.True(receiver.BeginInvocation());
                Assert.False(receiver.HasCompletedInvocation);
                foreach (var update in Tail()) receiver.Push(update);
                receiver.Fail(latestFailure);
                Assert.True(receiver.HasCompletedInvocation);
                Assert.True(old.StartRead().IsCompleted);
                Assert.Same(oldFailure, await Assert.ThrowsAsync<AgentSubagentFailedException>(() => old.ObserveReadAsync()));
                await LifecycleReceiverReader.RunAsync(
                    token => receiver.GetStreamingResponseAsync([], cancellationToken: token).GetAsyncEnumerator(),
                    async current =>
                    {
                        var actual = new List<ChatResponseUpdate>();
                        for (var index = 0; index < 3; index++)
                        {
                            Assert.True(current.StartRead().IsCompleted);
                            Assert.True(await current.ObserveReadAsync());
                            actual.Add(current.Current);
                        }
                        AssertTail(actual);
                        Assert.True(current.StartRead().IsCompleted);
                        Assert.Same(latestFailure,
                            await Assert.ThrowsAsync<AgentSubagentFailedException>(() => current.ObserveReadAsync()));
                    });
            });
    }

    [Theory]
    [InlineData("lost-tail")]
    [InlineData("reordered")]
    [InlineData("wrong-type")]
    [InlineData("wrong-role")]
    [InlineData("wrong-generation")]
    [InlineData("lost-diagnostic")]
    [InlineData("null-annotations")]
    [InlineData("empty-annotations")]
    [InlineData("wrong-protected-data")]
    [InlineData("wrong-argument")]
    [InlineData("wrong-result")]
    [InlineData("wrong-error-details")]
    [InlineData("extra-content")]
    public void IndependentTailOracle_RejectsContractViolations(string mutation)
    {
        var actual = Tail();
        switch (mutation)
        {
            case "lost-tail": actual.RemoveAt(1); break;
            case "reordered": (actual[0], actual[1]) = (actual[1], actual[0]); break;
            case "wrong-type": actual[0].Contents[0] = new TextReasoningContent("new body"); break;
            case "wrong-role": actual[0].Role = ChatRole.User; break;
            case "wrong-generation": actual[0].MessageId = "old-message"; break;
            case "lost-diagnostic": actual[2].Contents.Clear(); break;
            case "null-annotations": actual[1].Contents[0].Annotations = null; break;
            case "empty-annotations": actual[0].Contents[0].Annotations = []; break;
            case "wrong-protected-data": ((TextReasoningContent)actual[1].Contents[0]).ProtectedData = "old-opaque"; break;
            case "wrong-argument": ((FunctionCallContent)actual[1].Contents[1]).Arguments!["argument"] = "old-value"; break;
            case "wrong-result": ((Dictionary<string, object?>)((FunctionResultContent)actual[1].Contents[2]).Result!)["result"] = "old-result"; break;
            case "wrong-error-details": ((ErrorContent)actual[2].Contents[0]).Details = "old-details"; break;
            case "extra-content": actual[1].Contents.Add(new TextContent("unowned")); break;
        }
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertTail(actual));
    }

    private static List<ChatResponseUpdate> Tail() =>
    [
        new(ChatRole.Assistant, "new body") { MessageId = "new-message" },
        new()
        {
            Role = ChatRole.Assistant,
            MessageId = "new-tail",
            Contents =
            [
                new TextReasoningContent("new reasoning") { ProtectedData = "opaque-new", Annotations = [] },
                new FunctionCallContent("new-call", "new-tool", new Dictionary<string, object?>
                {
                    ["argument"] = "new-value", ["nested"] = new List<string> { "new-first", "new-second" },
                }),
                new FunctionResultContent("new-call", new Dictionary<string, object?>
                {
                    ["result"] = "new-result", ["nested"] = new Dictionary<string, object?> { ["generation"] = 4L },
                }),
                new UsageContent(new UsageDetails { InputTokenCount = 11, OutputTokenCount = 7, TotalTokenCount = 18 }),
            ],
        },
        new()
        {
            Role = new ChatRole("diagnostic"),
            MessageId = "new-diagnostic",
            Contents = [new ErrorContent("retained diagnostic") { ErrorCode = "new-code", Details = "new-details" }],
        },
    ];

    private static void AssertTail(IReadOnlyList<ChatResponseUpdate> actual)
    {
        Assert.Equal(3, actual.Count);
        Assert.Equal(new[] { "new-message", "new-tail", "new-diagnostic" }, actual.Select(update => update.MessageId));
        Assert.Equal(new ChatRole?[] { ChatRole.Assistant, ChatRole.Assistant, new ChatRole("diagnostic") },
            actual.Select(update => update.Role));
        foreach (var update in actual)
        {
            Assert.Null(update.AdditionalProperties);
            Assert.Null(update.AuthorName);
            Assert.Null(update.ResponseId);
            Assert.Null(update.FinishReason);
            Assert.Null(update.CreatedAt);
            Assert.Null(update.ModelId);
            Assert.Null(update.RawRepresentation);
        }
        AssertContents(actual.Select(update => (IReadOnlyList<AIContent>)update.Contents.ToArray()).ToArray());
    }

    private static void AssertContents(IReadOnlyList<IReadOnlyList<AIContent>> contents)
    {
        Assert.Equal(3, contents.Count);
        var text = Assert.IsType<TextContent>(Assert.Single(contents[0]));
        Assert.Equal("new body", text.Text);
        Assert.Null(text.Annotations);
        Assert.Null(text.AdditionalProperties);
        Assert.Null(text.RawRepresentation);
        Assert.Equal(4, contents[1].Count);
        var reasoning = Assert.IsType<TextReasoningContent>(contents[1][0]);
        Assert.Equal("new reasoning", reasoning.Text);
        Assert.Equal("opaque-new", reasoning.ProtectedData);
        Assert.NotNull(reasoning.Annotations);
        Assert.Empty(reasoning.Annotations);
        Assert.Null(reasoning.AdditionalProperties);
        Assert.Null(reasoning.RawRepresentation);
        var call = Assert.IsType<FunctionCallContent>(contents[1][1]);
        Assert.Equal("new-call", call.CallId);
        Assert.Equal("new-tool", call.Name);
        Assert.NotNull(call.Arguments);
        Assert.Equal(2, call.Arguments.Count);
        Assert.Equal("new-value", call.Arguments!["argument"]);
        Assert.Equal(new[] { "new-first", "new-second" }, Assert.IsType<List<string>>(call.Arguments["nested"]));
        var result = Assert.IsType<FunctionResultContent>(contents[1][2]);
        Assert.Equal("new-call", result.CallId);
        Assert.Null(result.Exception);
        var value = Assert.IsType<Dictionary<string, object?>>(result.Result);
        Assert.Equal(2, value.Count);
        Assert.Equal("new-result", value["result"]);
        var nested = Assert.IsType<Dictionary<string, object?>>(value["nested"]);
        Assert.Equal("generation", Assert.Single(nested).Key);
        Assert.Equal(4L, Assert.IsType<long>(nested["generation"]));
        var usage = Assert.IsType<UsageContent>(contents[1][3]);
        Assert.Equal(11L, usage.Details.InputTokenCount);
        Assert.Equal(7L, usage.Details.OutputTokenCount);
        Assert.Equal(18L, usage.Details.TotalTokenCount);
        Assert.Null(usage.Details.AdditionalCounts);
        var diagnostic = Assert.IsType<ErrorContent>(Assert.Single(contents[2]));
        Assert.Equal("retained diagnostic", diagnostic.Message);
        Assert.Equal("new-code", diagnostic.ErrorCode);
        Assert.Equal("new-details", diagnostic.Details);
        foreach (var content in new AIContent[] { call, result, usage, diagnostic })
        {
            Assert.Null(content.Annotations);
            Assert.Null(content.AdditionalProperties);
            Assert.Null(content.RawRepresentation);
        }
    }

    private sealed class FrozenTailTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-01-02T03:04:05Z");
    }

    private sealed class EnteredHostedReceiver(CopilotSubAgentChatClient receiver) :
        IChatClient, IHostedAgentChatClient, ISelfInvokingToolChatClient
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            this.Entered.TrySetResult();
            await foreach (var update in receiver.GetStreamingResponseAsync(messages, options, cancellationToken))
                yield return update;
        }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ISelfInvokingToolChatClient) ? this :
            serviceType == typeof(ICopilotSubAgentReceiver) ? receiver : null;
        public void Dispose() { }
    }
}
