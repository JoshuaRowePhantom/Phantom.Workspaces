using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class StreamingDeltaProtocolTests
{
    [Fact]
    public void StreamingDelta_V2Codec_RoundTripsOnlyChangedOwnedContentsAndTokens()
    {
        var call = new FunctionCallContent("call", "tool",
            new Dictionary<string, object?> { ["argument"] = "changed <value> \"quoted\"" });
        var envelope = new RunningDeltaEnvelope(2, 3,
        [
            new(new(8), RunningMessageChangeKind.Replace, 0, -1,
                new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [] },
                [new(new(11), RunningContentChangeKind.Replace, 2, call)], IsContentDelta: true),
        ]);
        var value = StreamingDeltaEvent.FromOwned("run", envelope);
        var epoch = new RuntimeEpoch { Value = Guid.NewGuid() };
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(epoch, 1, Guid.NewGuid(), value);
        var wire = AgentSessionProtocolCodec.SerializeFrame(frame);
        Assert.Equal(3, wire.GetProperty("protocol-version").GetInt32());
        var decoded = Assert.IsType<StreamingDeltaEvent>(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
            AgentSessionProtocolCodec.DeserializeFrame(wire)));
        var delta = Assert.Single(decoded.Decode().Changes);
        Assert.Equal(new MessageOccurrence(8), delta.Message);
        Assert.Equal(new ContentOccurrence(11), Assert.Single(delta.Contents).Content);
        Assert.Empty(delta.Item!.Contents);
        var changed = Assert.IsType<FunctionCallContent>(Assert.Single(delta.Contents).OwnedValue);
        Assert.Equal(call.Arguments!["argument"], changed.Arguments!["argument"]!.ToString());
        Assert.Throws<RemoteAgentProtocolException>(() => AgentSessionProtocolCodec.SerializeFrame(frame with { ProtocolVersion = 1 }));
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    public void StreamingDelta_InvalidRevision_RejectsBothCodecDirections(long baseline, long revision)
    {
        var invalid = new StreamingDeltaEvent { RunId = "run", BaseRevision = baseline, Revision = revision, Changes = [] };
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            new RuntimeEpoch { Value = Guid.NewGuid() }, 1, Guid.NewGuid(), invalid);
        Assert.Throws<RemoteAgentProtocolException>(() => AgentSessionProtocolCodec.SerializeFrame(frame));
        var inbound = JsonSerializer.SerializeToElement(frame, AgentSessionProtocolCodec.Options);
        Assert.Throws<RemoteAgentProtocolException>(() => AgentSessionProtocolCodec.DeserializeFrame(inbound));
    }

    [Fact]
    public void StreamingDelta_RealChangedResult_ReachesItsOriginalContentOccurrence()
    {
        var result = new FunctionResultContent("call", JsonSerializer.SerializeToElement(new
            { full = new string('x', 8192), number = 9007199254740993L }));
        var envelope = new RunningDeltaEnvelope(8, 9,
            [new(new(3), RunningMessageChangeKind.Replace, 1, -1, null,
                [new(new(7), RunningContentChangeKind.Replace, 4, result)], IsContentDelta: true)]);
        var decoded = StreamingDeltaEvent.FromOwned("run", envelope).Decode();
        var changed = Assert.IsType<FunctionResultContent>(Assert.Single(Assert.Single(decoded.Changes).Contents).OwnedValue);
        Assert.Equal("call", changed.CallId);
        JsonPayloadAssert.Equal(JsonSerializer.Serialize(result.Result), Assert.IsType<JsonElement>(changed.Result));
    }
}
