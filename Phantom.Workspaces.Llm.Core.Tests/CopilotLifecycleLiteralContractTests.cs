using System.Threading.Channels;
using GitHub.Copilot;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed partial class CopilotSdkChatClientTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LifecycleLiteralContract_PreservesCompleteOldAndNewRoutingMetadata(bool cancelled)
    {
        var oldStart = LifecycleStart();
        var oldEnd = LifecycleFinish();
        var newStart = LifecycleStart("new-call", 3);
        SessionEvent newEnd = cancelled ? LifecycleFinish("new-call", 4, true) : new SubagentFailedEvent
        {
            Id = Guid.NewGuid(), AgentId = "child", Timestamp = LifecycleTime.AddSeconds(4),
            Data = new() { ToolCallId = "new-call", AgentName = "task", AgentDisplayName = "Task", Error = "synthetic" },
        };
        var input = Channel.CreateUnbounded<SessionEvent>();
        foreach (var value in new[] { oldStart, oldEnd, newStart, newEnd }) input.Writer.TryWrite(value);
        input.Writer.Complete();
        var actual = new List<ChatResponseUpdate>();
        await foreach (var update in CopilotSdkStreamAdapter.TranslateCopilotSdkSessionEvents(input.Reader))
            actual.Add(update);
        Assert.Equal(4, actual.Count);
        AssertLiteralStart(actual[0], "call", oldStart.Id, LifecycleTime);
        AssertLiteralResult(actual[1], "call", oldEnd.Id, LifecycleTime.AddSeconds(1), """{"event":"completed"}""");
        AssertLiteralStart(actual[2], "new-call", newStart.Id, LifecycleTime.AddSeconds(3));
        AssertLiteralResult(actual[3], "new-call", newEnd.Id, LifecycleTime.AddSeconds(4),
            cancelled ? """{"event":"cancelled"}""" : """{"event":"failed","error":"synthetic"}""");
    }

    [Theory]
    [InlineData("outcome")]
    [InlineData("empty-annotations")]
    [InlineData("missing-metadata")]
    [InlineData("wrong-event")]
    [InlineData("wrong-generation")]
    [InlineData("parent-leak")]
    public void LifecycleLiteralContract_RejectsWrongOutcomeAndMetadata(string mutation)
    {
        var id = Guid.Parse("9461c0c6-7111-49f6-822c-6ba542becbca");
        var content = new FunctionResultContent("child", """{"event":"failed","error":"synthetic"}""")
        {
            AdditionalProperties = new()
            {
                ["copilot.sdk.content_type"] = "subagent_lifecycle",
                ["invocation-tool-call-id"] = "new-call",
                ["lifecycle-event-id"] = id,
                ["lifecycle-parent-event-id"] = null,
                ["lifecycle-timestamp"] = LifecycleTime.AddSeconds(4),
            },
        };
        var update = new ChatResponseUpdate { Contents = [content] };
        switch (mutation)
        {
            case "outcome": content.Result = """{"event":"completed"}"""; break;
            case "empty-annotations": content.Annotations = []; break;
            case "missing-metadata": content.AdditionalProperties.Remove("lifecycle-parent-event-id"); break;
            case "wrong-event": content.AdditionalProperties["lifecycle-event-id"] = Guid.Empty; break;
            case "wrong-generation": content.AdditionalProperties["invocation-tool-call-id"] = "call"; break;
            case "parent-leak": content.AdditionalProperties["copilot.sdk.parent_tool_call_id"] = "call"; break;
        }
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertLiteralResult(
            update, "new-call", id, LifecycleTime.AddSeconds(4), """{"event":"failed","error":"synthetic"}"""));
    }

    private static void AssertLiteralStart(ChatResponseUpdate update, string invocation, Guid id, DateTimeOffset timestamp)
    {
        var call = Assert.IsType<FunctionCallContent>(AssertLiteralEnvelope(update, invocation, id, timestamp));
        Assert.Equal("child", call.CallId);
        Assert.Equal("copilot.subagent.start", call.Name);
        Assert.NotNull(call.Arguments);
        Assert.Equal(8, call.Arguments.Count);
        Assert.Equal(invocation, Assert.IsType<string>(call.Arguments["parent-tool-call-id"]));
        Assert.Equal("Task", Assert.IsType<string>(call.Arguments["display-name"]));
        Assert.Equal("task", Assert.IsType<string>(call.Arguments["agent-name"]));
        Assert.Equal("test", Assert.IsType<string>(call.Arguments["description"]));
        foreach (var key in new[] { "execution-mode", "parent-task-id", "resumable", "model" })
            Assert.Null(call.Arguments[key]);
    }

    private static void AssertLiteralResult(ChatResponseUpdate update, string invocation, Guid id,
        DateTimeOffset timestamp, string result)
    {
        var content = Assert.IsType<FunctionResultContent>(AssertLiteralEnvelope(update, invocation, id, timestamp));
        Assert.Equal("child", content.CallId);
        Assert.Equal(result, Assert.IsType<string>(content.Result));
        Assert.Null(content.Exception);
    }

    private static AIContent AssertLiteralEnvelope(ChatResponseUpdate update, string invocation, Guid id,
        DateTimeOffset timestamp)
    {
        Assert.Null(update.Role);
        Assert.Null(update.AuthorName);
        Assert.Null(update.MessageId);
        Assert.Null(update.ResponseId);
        Assert.Null(update.ModelId);
        Assert.Null(update.CreatedAt);
        Assert.Null(update.FinishReason);
        Assert.Null(update.RawRepresentation);
        Assert.Null(update.AdditionalProperties);
        var content = Assert.Single(update.Contents);
        Assert.Null(content.Annotations);
        Assert.Null(content.RawRepresentation);
        Assert.NotNull(content.AdditionalProperties);
        Assert.Equal(5, content.AdditionalProperties.Count);
        Assert.Equal("subagent_lifecycle", Assert.IsType<string>(content.AdditionalProperties["copilot.sdk.content_type"]));
        Assert.Equal(invocation, Assert.IsType<string>(content.AdditionalProperties["invocation-tool-call-id"]));
        Assert.Equal(id, Assert.IsType<Guid>(content.AdditionalProperties["lifecycle-event-id"]));
        Assert.Null(content.AdditionalProperties["lifecycle-parent-event-id"]);
        Assert.Equal(timestamp, Assert.IsType<DateTimeOffset>(content.AdditionalProperties["lifecycle-timestamp"]));
        return content;
    }
}
