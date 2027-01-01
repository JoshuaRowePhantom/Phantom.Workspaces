using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class AgentChatPayloadCaptureTests
{
    [Fact]
    public void CapturedToolVersions_ReuseOnlyExactKnownPayloadsWithoutSharingMutableSource()
    {
        var source = new FunctionCallContent("call", "tool", new Dictionary<string, object?>
        {
            ["nested"] = JsonNode.Parse("""{"array":[1,"complete",null]}"""),
            ["amount"] = 1.00m,
        });
        var first = AgentChatPayloadCapture.Capture<AIContent>(source).Value;
        var repeated = AgentChatPayloadCapture.Capture<AIContent>(source).Value;
        Assert.NotEqual(AgentChatPayloadCapture.RequireCapturedToolPayload(first).Version,
            AgentChatPayloadCapture.RequireCapturedToolPayload(repeated).Version);
        Assert.True(AgentChatPayloadCapture.SameCapturedToolPayload(first, repeated));
        source.Arguments!["amount"] = 1.0m;
        Assert.False(AgentChatPayloadCapture.SameCapturedToolPayload(first,
            AgentChatPayloadCapture.Capture<AIContent>(source).Value));
        source.Arguments["amount"] = 1.00m;
        Assert.False(AgentChatPayloadCapture.SameCapturedToolPayload(first,
            AgentChatPayloadCapture.Capture<AIContent>(
                new FunctionCallContent("call", "changed", source.Arguments)).Value));
        Assert.Equal("tool", Assert.IsType<FunctionCallContent>(first).Name);
    }

    [Theory]
    [InlineData("1", "1.0")]
    [InlineData("""{"first":1,"second":2}""", """{"second":2,"first":1}""")]
    [InlineData("0", "-0")]
    public void CapturedToolVersions_PreserveExactJsonRepresentation(string before, string after)
    {
        var first = AgentChatPayloadCapture.Capture<AIContent>(
            new FunctionResultContent("call", JsonSerializer.Deserialize<JsonElement>(before))).Value;
        var changed = AgentChatPayloadCapture.Capture<AIContent>(
            new FunctionResultContent("call", JsonSerializer.Deserialize<JsonElement>(after))).Value;
        Assert.False(AgentChatPayloadCapture.SameCapturedToolPayload(first, changed));
    }

    [Fact]
    public void CapturedToolVersions_CyclicContainersCompareWithoutRecursiveCalls()
    {
        var values = new Dictionary<string, object?>();
        values["cycle"] = values;
        var source = new FunctionResultContent("call", values);
        var first = AgentChatPayloadCapture.Capture<AIContent>(source).Value;
        var repeated = AgentChatPayloadCapture.Capture<AIContent>(source).Value;
        Assert.True(AgentChatPayloadCapture.SameCapturedToolPayload(first, repeated));
    }

    [Fact]
    public void CapturedToolVersions_UnknownMutableShapesAreNotComparedThroughUserCode()
    {
        var source = new FunctionResultContent("call", new UnknownVersionBody());
        var first = AgentChatPayloadCapture.Capture<AIContent>(source).Value;
        var repeated = AgentChatPayloadCapture.Capture<AIContent>(source).Value;
        Assert.False(AgentChatPayloadCapture.SameCapturedToolPayload(first, repeated));
    }

    private sealed class UnknownVersionBody
    {
        public override bool Equals(object? other) => throw new InvalidOperationException("User equality must not run.");
        public override int GetHashCode() => throw new InvalidOperationException("User hashing must not run.");
    }

    [Fact]
    public void CapturedToolVersions_KnownScalarsAndContainersUseBitExactEquality()
    {
        (object? Left, object? Right, bool Same)[] values =
        [
            (null, null, true), (null, "", false), ("a", "a", true), ("a", "b", false),
            (true, false, false), ((byte)1, (byte)1, true), ((sbyte)1, (sbyte)1, true),
            ((short)1, (short)1, true), ((ushort)1, (ushort)1, true),
            (1, 1, true), (1, 1L, false), (1U, 1U, true), (1L, 1L, true), (1UL, 1UL, true),
            ('a', 'a', true), (Guid.Empty, Guid.Empty, true), (0d, -0d, false), (0f, -0f, false),
            (1.00m, 1.00m, true), (DateTime.UnixEpoch, DateTime.UnixEpoch, true),
            (DateTime.UnixEpoch, DateTime.SpecifyKind(DateTime.UnixEpoch, DateTimeKind.Unspecified), false),
            (DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, true),
            (TimeSpan.FromTicks(1), TimeSpan.FromTicks(2), false), (DayOfWeek.Monday, DayOfWeek.Monday, true),
            (new object?[] { "a", null }, new object?[] { "a", null }, true),
            (new List<object?> { 1 }, new List<object?> { 1, 2 }, false),
            (new Dictionary<string, object?> { ["a"] = 1 }, new Dictionary<string, object?> { ["b"] = 1 }, false),
            (new Dictionary<string, object?>(), new Dictionary<string, object?> { ["a"] = 1 }, false),
        ];
        foreach (var (left, right, same) in values)
        {
            var first = AgentChatPayloadCapture.Capture<AIContent>(new FunctionResultContent("call", left)).Value;
            var second = AgentChatPayloadCapture.Capture<AIContent>(new FunctionResultContent("call", right)).Value;
            Assert.Equal(same, AgentChatPayloadCapture.SameCapturedToolPayload(first, second));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("reasoning text")]
    public void CaptureMessage_ReasoningProtectedData_SurvivesImmutableFullRemotePayload(string text)
    {
        var source = new TextReasoningContent(text) { ProtectedData = "opaque protected \u03a9" };
        var message = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [source] };
        var (captured, bytes) = AgentChatPayloadCapture.CaptureMessage(message);
        source.ProtectedData = "mutated";
        source.Text = "mutated text";
        var reasoning = Assert.IsType<TextReasoningContent>(Assert.Single(captured.Contents));
        Assert.NotSame(source, reasoning);
        Assert.Equal(text, reasoning.Text);
        Assert.Equal("opaque protected \u03a9", reasoning.ProtectedData);
        Assert.Null(reasoning.Annotations);
        Assert.Null(reasoning.AdditionalProperties);
        Assert.Null(reasoning.RawRepresentation);
        Assert.True(bytes >= 256 + 128 + (text.Length + "opaque protected \u03a9".Length) * 6L);
        var expected = $$"""{"role":"assistant","contents":[{"$type":"reasoning","text":{{JsonSerializer.Serialize(text)}},"protectedData":"opaque protected Ω"}]}""";
        var restored = RoundTrip(captured, expected);
        var roundTrip = Assert.IsType<TextReasoningContent>(Assert.Single(restored.Contents));
        Assert.Equal(ChatRole.Assistant, restored.Role);
        Assert.Equal(text, roundTrip.Text);
        Assert.Equal("opaque protected \u03a9", roundTrip.ProtectedData);
        Assert.Null(roundTrip.Annotations);
        Assert.Null(roundTrip.AdditionalProperties);
        Assert.Null(roundTrip.RawRepresentation);
    }

    private static AgentChatHistoryItem RoundTrip(AgentChatHistoryItem captured, string expected)
    {
        var payload = JsonSerializer.SerializeToElement(captured, AIJsonUtilities.DefaultOptions);
        JsonPayloadAssert.Equal(expected, payload);
        var epoch = new Remote.RuntimeEpoch { Value = Guid.Parse("b4a25229-abd5-4705-9cb6-d430ff3d45ab") };
        var correlation = Guid.Parse("b358b25c-03af-4800-8088-b0c2c83f6ea0");
        var frame = Remote.AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            epoch, 1, correlation,
            new Remote.HistoryAppendedEvent { Item = payload });
        var wire = Remote.AgentSessionProtocolCodec.SerializeFrame(frame);
        JsonPayloadAssert.Equal($$$"""
            {"protocol-version":3,"type":"history-appended",
            "correlation-id":"b358b25c-03af-4800-8088-b0c2c83f6ea0",
            "runtime-epoch":{"value":"b4a25229-abd5-4705-9cb6-d430ff3d45ab"},
            "sequence":1,"payload":{"item":{{{expected}}}}}
            """, wire);
        var readback = Remote.AgentSessionProtocolCodec.DeserializeFrame(wire);
        Assert.Equal(AgentSessionProtocol.Version, readback.ProtocolVersion);
        Assert.Equal("history-appended", readback.Type);
        Assert.Equal(correlation, readback.CorrelationId);
        Assert.Equal(epoch, readback.RuntimeEpoch);
        Assert.Equal(1, readback.Sequence);
        Assert.Null(readback.ReplayResetCursor);
        JsonPayloadAssert.Equal($$"""{"item":{{expected}}}""", readback.Payload);
        var value = Assert.IsType<Remote.HistoryAppendedEvent>(
            Remote.AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(readback));
        JsonPayloadAssert.Equal(expected, value.Item);
        var restored = value.Item.Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!;
        JsonPayloadAssert.Equal(expected, JsonSerializer.SerializeToElement(restored, AIJsonUtilities.DefaultOptions));
        return restored;
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData(null, "opaque Ω")]
    [InlineData("reasoning", null)]
    [InlineData("reasoning", "")]
    public void CaptureMessage_ReasoningNullAndEmptyValues_PreservesTypedRemoteContract(string? text, string? protectedData)
    {
        var source = new TextReasoningContent(text) { ProtectedData = protectedData };
        var (captured, _) = AgentChatPayloadCapture.CaptureMessage(
            new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [source] });
        source.Text = "changed";
        source.ProtectedData = "changed";
        var opaque = protectedData is null ? "" : $$""","protectedData":{{JsonSerializer.Serialize(protectedData)}}""";
        var expected = $$"""{"role":"assistant","contents":[{"$type":"reasoning","text":{{JsonSerializer.Serialize(text ?? "")}}{{opaque}}}]}""";
        var restored = RoundTrip(captured, expected);
        var reasoning = Assert.IsType<TextReasoningContent>(Assert.Single(restored.Contents));
        Assert.Equal(text ?? "", reasoning.Text);
        Assert.Equal(protectedData, reasoning.ProtectedData);
        Assert.Null(reasoning.Annotations);
        Assert.Null(reasoning.AdditionalProperties);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CaptureMessage_ReasoningMetadata_PreservesOwnedCompleteRemotePayload(bool populated)
    {
        var node = new JsonObject { ["ordered"] = new JsonArray("first", "last", "first"), ["present"] = null };
        var annotation = new CitationAnnotation { Title = "citation-before" };
        var reasoning = new TextReasoningContent("reasoning")
        {
            ProtectedData = "opaque Ω",
            Annotations = populated ? [annotation] : [],
            AdditionalProperties = populated ? new() { ["nested"] = node } : new(),
        };
        var message = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            AssistantRunId = "owned",
            Contents = [reasoning, new TextContent("middle"), reasoning],
        };
        var (captured, _) = AgentChatPayloadCapture.CaptureMessage(message);
        annotation.Title = "mutated";
        reasoning.Annotations.Clear();
        reasoning.AdditionalProperties.Clear();
        node["ordered"]![0] = "changed";
        reasoning.Text = "mutated";
        reasoning.ProtectedData = "mutated";
        var metadata = populated
            ? "\"annotations\":[{\"$type\":\"citation\",\"title\":\"citation-before\"}],\"additionalProperties\":{\"nested\":{\"ordered\":[\"first\",\"last\",\"first\"],\"present\":null}}"
            : "\"annotations\":[],\"additionalProperties\":{}";
        var expectedReasoning = $$"""{"$type":"reasoning","text":"reasoning","protectedData":"opaque Ω",{{metadata}}}""";
        var expected = $$"""{"role":"assistant","assistantRunId":"owned","contents":[{{expectedReasoning}},{"$type":"text","text":"middle"},{{expectedReasoning}}]}""";
        var restored = RoundTrip(captured, expected);
        node.Clear();
        annotation.Title = "mutated-again";
        RoundTrip(captured, expected);
        Assert.Equal(3, restored.Contents.Count);
        Assert.Equal("middle", Assert.IsType<TextContent>(restored.Contents[1]).Text);
        foreach (var index in new[] { 0, 2 })
        {
            var value = Assert.IsType<TextReasoningContent>(restored.Contents[index]);
            Assert.Equal("reasoning", value.Text);
            Assert.Equal("opaque Ω", value.ProtectedData);
            Assert.Equal(populated ? 1 : 0, value.Annotations!.Count);
            Assert.Equal(populated ? 1 : 0, value.AdditionalProperties!.Count);
            Assert.Null(value.RawRepresentation);
        }
    }

    [Fact]
    public void Capture_ReasoningMetadata_DoesNotInvokeConvertersOrBorrowParents()
    {
        PayloadConverter.Calls = 0;
        var payload = new Payload { Values = ["before"] };
        var owned = new JsonObject { ["custom"] = JsonValue.Create(payload) };
        var parent = new JsonObject { ["owned"] = owned, ["unrelated"] = "untouched" };
        var source = new TextReasoningContent("") { ProtectedData = "opaque Ω", AdditionalProperties = new() { ["owned"] = owned } };
        var (captured, _) = AgentChatPayloadCapture.CaptureMessage(
            new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [source] });
        Assert.Equal(0, PayloadConverter.Calls);
        payload.Values[0] = "changed";
        parent.Clear();
        owned.Clear();
        RoundTrip(captured, """{"role":"assistant","contents":[{"$type":"reasoning","text":"","protectedData":"opaque Ω","additionalProperties":{"owned":{"custom":"before"}}}]}""");
    }

    [Fact]
    public void Estimate_OpaqueMutablePayload_DoesNotSerializeOrChangeStorage()
    {
        PayloadConverter.Calls = 0;
        var source = new Payload { Values = [new string('x', 1000)] };
        var values = source.Values;
        Assert.InRange(AgentChatPayloadCapture.Estimate(source), 6000, 100000);
        Assert.Equal(0, PayloadConverter.Calls);
        Assert.Same(values, source.Values);
        Assert.Equal(new string('x', 1000), Assert.Single(source.Values));
    }

    [Fact]
    public void Capture_JsonNodes_CopyOnlyOwnedTreeWithoutRunningCustomConverter()
    {
        PayloadConverter.Calls = 0;
        var payload = new Payload { Values = ["before"] };
        var source = new JsonObject
        {
            ["custom"] = JsonValue.Create(payload),
            ["nested"] = new JsonArray("original"),
        };
        var (captured, bytes) = AgentChatPayloadCapture.Capture(source);
        Assert.Equal(0, PayloadConverter.Calls);
        payload.Values[0] = "after";
        source["nested"]![0] = "mutated";
        Assert.Equal("""{"custom":"before","nested":["original"]}""", captured.ToJsonString());
        Assert.InRange(bytes, 1, 100000);
    }

    [Fact]
    public void Capture_MutablePayload_PreservesOwnedValuesAliasesAndDictionaryComparer()
    {
        var nested = new List<string> { "captured" };
        var arguments = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["first"] = nested,
            ["second"] = nested,
        };
        var message = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent("call", "tool", arguments)],
        };
        var (captured, bytes) = AgentChatPayloadCapture.Capture(message);
        nested[0] = "mutated";
        arguments.Clear();
        var call = Assert.IsType<FunctionCallContent>(Assert.Single(captured.Contents));
        Assert.Equal("captured", Assert.Single(Assert.IsType<List<string>>(call.Arguments!["FIRST"])));
        Assert.Same(call.Arguments["first"], call.Arguments["second"]);
        Assert.InRange(bytes, 1, 100000);
    }

    [Fact]
    public void Capture_CustomConverter_IsNotInvokedDuringCapture()
    {
        PayloadConverter.Calls = 0;
        var value = new Payload { Values = ["before"] };
        var (captured, _) = AgentChatPayloadCapture.Capture(value);
        Assert.Equal(0, PayloadConverter.Calls);
        value.Values[0] = "after";
        Assert.Equal("\"before\"", JsonSerializer.Serialize(captured));
        Assert.Equal(1, PayloadConverter.Calls);
    }

    [Fact]
    public void Capture_CyclesAndArrayDimensions_DoesNotEnumerateOrSerializeProperties()
    {
        var source = new Payload { Values = ["owned"] };
        source.Next = source;
        var array = new Payload[1, 2] { { source, source } };
        var (captured, _) = AgentChatPayloadCapture.Capture(array);
        Assert.NotSame(array, captured);
        Assert.NotSame(source, captured[0, 0]);
        Assert.Same(captured[0, 0], captured[0, 1]);
        Assert.Same(captured[0, 0], captured[0, 0].Next);
    }

    [JsonConverter(typeof(PayloadConverter))]
    public sealed class Payload
    {
        public List<string> Values { get; set; } = [];
        public Payload? Next { get; set; }
    }

    public sealed class PayloadConverter : JsonConverter<Payload>
    {
        internal static int Calls;
        public override Payload Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, Payload value, JsonSerializerOptions options)
        {
            Calls++;
            writer.WriteStringValue(value.Values[0]);
        }
    }
}
