using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class ImmutableHistoricalPayloadCaptureTests
{
    [Fact]
    public void ImmutableBody_DoesNotAuthorizeReuseOfChangedToolMetadataOrMutableRawRepresentation()
    {
        var call = new FunctionCallContent("call", "original",
            ImmutableDictionary<string, object?>.Empty.Add("complete", "immutable"));
        var first = AgentChatPayloadCapture.Capture(call);
        call.AdditionalProperties = new() { ["metadata"] = "changed" };
        var second = AgentChatPayloadCapture.Capture(call);
        Assert.NotEqual(AgentChatPayloadCapture.RequireCapturedToolPayload(first.Value).Version,
            AgentChatPayloadCapture.RequireCapturedToolPayload(second.Value).Version);
        Assert.Null(first.Value.AdditionalProperties);
        Assert.Equal("changed", second.Value.AdditionalProperties!["metadata"]);
        call.AdditionalProperties = null;
        var raw = new Dictionary<string, object?> { ["value"] = "first" };
        call.RawRepresentation = raw;
        var third = AgentChatPayloadCapture.Capture(call);
        var serialized = JsonSerializer.Serialize<AIContent>(third.Value, AIJsonUtilities.DefaultOptions);
        raw["value"] = "second";
        var fourth = AgentChatPayloadCapture.Capture(call);
        Assert.NotEqual(AgentChatPayloadCapture.RequireCapturedToolPayload(third.Value).Version,
            AgentChatPayloadCapture.RequireCapturedToolPayload(fourth.Value).Version);
        Assert.Same(raw, third.Value.RawRepresentation);
        Assert.Same(raw, fourth.Value.RawRepresentation);
        Assert.Equal(serialized, JsonSerializer.Serialize<AIContent>(third.Value, AIJsonUtilities.DefaultOptions));
        Assert.Equal(serialized, JsonSerializer.Serialize<AIContent>(fourth.Value, AIJsonUtilities.DefaultOptions));
    }

    [Fact]
    public void GenericCapture_ReusesProvenImmutableBodiesButNotMutableSameInstanceEdits()
    {
        var call = new FunctionCallContent("call", "read",
            ImmutableDictionary<string, object?>.Empty.Add("complete", new string('a', 65536)));
        var result = new FunctionResultContent("call", JsonSerializer.SerializeToElement(new { complete = new string('r', 65536) }));
        var item = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [call, result] };
        var first = AgentChatPayloadCapture.CaptureMessage(item);
        var second = AgentChatPayloadCapture.CaptureMessage(item);
        Assert.NotSame(first.Value.Contents[0], second.Value.Contents[0]);
        Assert.Equal(AgentChatPayloadCapture.RequireCapturedToolPayload(first.Value.Contents[0]).Version,
            AgentChatPayloadCapture.RequireCapturedToolPayload(second.Value.Contents[0]).Version);
        Assert.Equal(AgentChatPayloadCapture.RequireCapturedToolPayload(first.Value.Contents[1]).Version,
            AgentChatPayloadCapture.RequireCapturedToolPayload(second.Value.Contents[1]).Version);
        Assert.True(second.Bytes < first.Bytes / 100);
        var original = JsonSerializer.Serialize(first.Value, AIJsonUtilities.DefaultOptions);
        call.Arguments = new Dictionary<string, object?> { ["complete"] = "replacement" };
        var third = AgentChatPayloadCapture.CaptureMessage(item);
        Assert.NotEqual(AgentChatPayloadCapture.RequireCapturedToolPayload(first.Value.Contents[0]).Version,
            AgentChatPayloadCapture.RequireCapturedToolPayload(third.Value.Contents[0]).Version);
        call.Arguments["complete"] = "same-instance mutation";
        var fourth = AgentChatPayloadCapture.CaptureMessage(item);
        Assert.Contains("same-instance mutation", JsonSerializer.Serialize(fourth.Value, AIJsonUtilities.DefaultOptions));
        Assert.Contains("replacement", JsonSerializer.Serialize(third.Value, AIJsonUtilities.DefaultOptions));
        Assert.Equal(original, JsonSerializer.Serialize(first.Value, AIJsonUtilities.DefaultOptions));
        var supplied = AgentChatPayloadCapture.Capture(new FunctionCallContent("supplied", "read",
            ImmutableDictionary<string, object?>.Empty.Add("complete", "private baseline"))).Value;
        var held = AgentChatPayloadCapture.Capture(supplied).Value;
        supplied.Arguments = new Dictionary<string, object?> { ["complete"] = "later producer mutation" };
        var changed = AgentChatPayloadCapture.Capture(supplied).Value;
        Assert.Contains("private baseline", JsonSerializer.Serialize<AIContent>(held, AIJsonUtilities.DefaultOptions));
        Assert.Contains("later producer mutation", JsonSerializer.Serialize<AIContent>(changed, AIJsonUtilities.DefaultOptions));
        result.Result = JsonSerializer.SerializeToElement(new { complete = "result replacement" });
        var fifth = AgentChatPayloadCapture.CaptureMessage(item);
        Assert.NotEqual(AgentChatPayloadCapture.RequireCapturedToolPayload(first.Value.Contents[1]).Version,
            AgentChatPayloadCapture.RequireCapturedToolPayload(fifth.Value.Contents[1]).Version);
        Assert.Equal(original, JsonSerializer.Serialize(first.Value, AIJsonUtilities.DefaultOptions));
    }

    [Fact]
    public void ImmutableContainerWithMutableLeaf_DoesNotAuthorizeReuse()
    {
        var leaf = new Dictionary<string, object?> { ["complete"] = "original" };
        var call = new FunctionCallContent("call", "read",
            ImmutableDictionary<string, object?>.Empty.Add("leaf", leaf));
        var first = AgentChatPayloadCapture.Capture(call);
        leaf["complete"] = "mutated leaf";
        var second = AgentChatPayloadCapture.Capture(call);
        Assert.NotEqual(AgentChatPayloadCapture.RequireCapturedToolPayload(first.Value).Version,
            AgentChatPayloadCapture.RequireCapturedToolPayload(second.Value).Version);
        Assert.Contains("original", JsonSerializer.Serialize<AIContent>(first.Value, AIJsonUtilities.DefaultOptions));
        Assert.Contains("mutated leaf", JsonSerializer.Serialize<AIContent>(second.Value, AIJsonUtilities.DefaultOptions));
    }
}
