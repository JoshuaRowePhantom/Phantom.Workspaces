using System.Collections.Immutable;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AgentSchema;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class AgentSessionProtocolCodecTests
{
    [Fact]
    public void BodyOriginGrant_RoundTripsCurrentMainEnvelopeAndRejectsCrossedOrIncompleteAuthority()
    {
        var epoch = new RuntimeEpoch { Value = Guid.NewGuid() };
        var generation = Guid.NewGuid();
        var binding = new RemoteToolBodyOriginBinding(epoch, new("attachment", "tool-body:synthetic", 1,
            Guid.NewGuid(), Guid.NewGuid(), new(generation, new(1, "synthetic-read")),
            new(generation, new(2, "synthetic-query"))));
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(epoch, 1, Guid.NewGuid(),
            new ProjectionCheckpointEvent()) with { ToolBodyGrant = binding };
        var encoded = AgentSessionProtocolCodec.SerializeFrame(frame);
        Assert.True(encoded.TryGetProperty("tool-body-grant", out _));
        Assert.Equal(binding, AgentSessionProtocolCodec.DeserializeFrame(encoded).ToolBodyGrant);
        Assert.False(AgentSessionProtocolCodec.SerializeFrame(frame with { ToolBodyGrant = null })
            .TryGetProperty("tool-body-grant", out _));
        foreach (var invalid in new[]
        {
            binding with { RuntimeEpoch = new() { Value = Guid.NewGuid() } },
            binding with { ReadOrigin = binding.ReadOrigin with { AttachmentToken = "" } },
            binding with { ReadOrigin = binding.ReadOrigin with { SnapshotId = "ordinary-root" } },
            binding with { ReadOrigin = binding.ReadOrigin with { Generation = 2 } },
            binding with { ReadOrigin = binding.ReadOrigin with { AllocationId = Guid.Empty } },
            binding with { ReadOrigin = binding.ReadOrigin with { RecoveryScopeId = Guid.Empty } },
            binding with { ReadOrigin = binding.ReadOrigin with { RecoveryAuthority = null } },
            binding with { ReadOrigin = binding.ReadOrigin with { QueryRecoveryAuthority = new(Guid.NewGuid(), new(1, "other")) } },
        })
            Assert.Throws<RemoteAgentProtocolException>(() =>
                AgentSessionProtocolCodec.SerializeFrame(frame with { ToolBodyGrant = invalid }));
        var unknown = JsonNode.Parse(encoded.GetRawText())!;
        unknown["tool-body-grant"]!["unadmitted"] = true;
        Assert.Throws<JsonException>(() => AgentSessionProtocolCodec.DeserializeFrame(JsonSerializer.SerializeToElement(unknown)));
    }

    [Fact]
    public void CanonicalResume_RoundTripsItsExactCutAndRejectsCrossSessionOrUnacknowledgedOrigins()
    {
        var cursor = new AgentCanonicalHistoryCursor(Guid.NewGuid(), 7);
        var snapshot = new AgentDisplayHistorySnapshot
        {
            AgentSessionId = "session", SnapshotId = "retained-root", Count = 2,
            LastPosition = new() { Sequence = 1, Occurrence = "explicit-occurrence" }, CanonicalCursor = cursor,
        };
        var request = Open() with
        {
            Capabilities = ["bounded-history", "replay"],
            CanonicalDisplayResume = new(snapshot, cursor with { Version = 11 }),
        };
        var restored = AgentSessionProtocolCodec.DeserializeOpen(AgentSessionProtocolCodec.SerializeOpen(request));
        Assert.Equal(request.CanonicalDisplayResume, restored.CanonicalDisplayResume);
        foreach (var invalid in new[]
        {
            request with { Capabilities = ["replay"] },
            request with { CanonicalDisplayResume = new(snapshot with { AgentSessionId = "different" }, cursor) },
            request with { CanonicalDisplayResume = new(snapshot, cursor with { StreamId = Guid.NewGuid() }) },
            request with { CanonicalDisplayResume = new(snapshot, cursor with { Version = 6 }) },
            request with { CanonicalDisplayResume = new(snapshot with { Count = 0 }, cursor) },
            request with { CanonicalDisplayResume = new(snapshot with { LastPosition = null }, cursor) },
        })
            Assert.Throws<RemoteAgentProtocolException>(() => AgentSessionProtocolCodec.SerializeOpen(invalid));
        var missing = JsonNode.Parse(AgentSessionProtocolCodec.SerializeOpen(request).GetRawText())!;
        missing["canonical-display-resume"]!["snapshot"] = null;
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.DeserializeOpen(JsonSerializer.SerializeToElement(missing)));
    }

    [Fact]
    public void DisplayRootCommands_PreserveAllocationIdentityAndRejectIncompleteTickets()
    {
        var acquire = new AcquireHistoryProjectionCommand
        {
            CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = new() { Value = Guid.NewGuid() }, BoundedHistory = true,
            DisplayGeneration = 3, AllocationId = Guid.NewGuid(),
        };
        Assert.Equal(acquire, AgentSessionProtocolCodec.DeserializeCommand(AgentSessionProtocolCodec.SerializeCommand(acquire)));
        var release = new ReleaseDisplayRootCommand
        {
            CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RuntimeEpoch = acquire.RuntimeEpoch,
            DisplayGeneration = acquire.DisplayGeneration, AllocationId = acquire.AllocationId,
        };
        Assert.Equal(release, AgentSessionProtocolCodec.DeserializeCommand(AgentSessionProtocolCodec.SerializeCommand(release)));
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeCommand(acquire with { AllocationId = Guid.Empty }));
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeCommand(release with { DisplayGeneration = -1 }));
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeCommand(release with { AllocationId = Guid.Empty }));
        var initial = release with { DisplayGeneration = 0, AllocationId = Guid.Empty };
        Assert.Equal(initial, AgentSessionProtocolCodec.DeserializeCommand(AgentSessionProtocolCodec.SerializeCommand(initial)));
    }

    [Fact]
    public void DisplayReadCancellation_PreservesTheAddressedReadAndRejectsAnEmptyIdentity()
    {
        var command = new CancelDisplayReadCommand
        {
            CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = Epoch(),
            SnapshotId = "immutable-view",
            ReadCommandId = Guid.NewGuid(),
        };
        var serialized = AgentSessionProtocolCodec.SerializeCommand(command);
        Assert.Equal(command, AgentSessionProtocolCodec.DeserializeCommand(serialized));
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeCommand(command with { ReadCommandId = Guid.Empty }));
        var invalid = JsonNode.Parse(serialized.GetRawText())!;
        invalid["read-command-id"] = Guid.Empty;
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.DeserializeCommand(JsonSerializer.SerializeToElement(invalid)));
    }

    [Theory]
    [InlineData("correlation", "Correlation id cannot be empty.")]
    [InlineData("version", "Unsupported protocol version.")]
    [InlineData("zero-sequence", "Server frame sequence must be positive.")]
    [InlineData("negative-sequence", "Server frame sequence must be positive.")]
    [InlineData("payload", "Server frame payload must be an object.")]
    [InlineData("reset-on-history", "Replay reset metadata is invalid.")]
    public void ServerFrame_InvalidEnvelope_RejectsBothCodecDirections(string invalid, string diagnostic)
    {
        using var expected = JsonDocument.Parse("""{"role":"assistant","contents":[{"$type":"reasoning","text":"","protectedData":"opaque Ω"}]}""");
        var baseline = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            Epoch(), 2, Guid.Parse("cd873e9c-9e45-48ca-bac1-3368bd12c173"),
            new HistoryAppendedEvent { Item = expected.RootElement });
        var validWire = AgentSessionProtocolCodec.SerializeFrame(baseline);
        var validReadback = AgentSessionProtocolCodec.DeserializeFrame(validWire);
        JsonPayloadAssert.Equal(expected.RootElement.GetRawText(), Assert.IsType<HistoryAppendedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(validReadback)).Item);
        var frame = invalid switch
        {
            "correlation" => baseline with { CorrelationId = Guid.Empty },
            "version" => baseline with { ProtocolVersion = 1 },
            "zero-sequence" => baseline with { Sequence = 0 },
            "negative-sequence" => baseline with { Sequence = -1 },
            "payload" => baseline with { Payload = JsonSerializer.SerializeToElement(new[] { 1 }) },
            "reset-on-history" => baseline with { ReplayResetCursor = new ReplayCursor { Epoch = baseline.RuntimeEpoch, Sequence = 1 } },
            _ => throw new ArgumentOutOfRangeException(nameof(invalid)),
        };
        var channel = Channel.CreateUnbounded<JsonElement>();
        Assert.Equal(diagnostic, Assert.Throws<RemoteAgentProtocolException>(() =>
        {
            var value = AgentSessionProtocolCodec.SerializeFrame(frame);
            Assert.True(channel.Writer.TryWrite(value));
        }).Message);
        Assert.False(channel.Reader.TryRead(out _));
        var inbound = JsonNode.Parse(validWire.GetRawText())!;
        switch (invalid)
        {
            case "correlation": inbound["correlation-id"] = Guid.Empty; break;
            case "version": inbound["protocol-version"] = 1; break;
            case "zero-sequence": inbound["sequence"] = 0; break;
            case "negative-sequence": inbound["sequence"] = -1; break;
            case "payload": inbound["payload"] = new JsonArray(1); break;
            case "reset-on-history":
                inbound["replay-reset-cursor"] = JsonNode.Parse(
                    $$"""{"epoch":{"value":"{{baseline.RuntimeEpoch.Value}}"},"sequence":1}""");
                break;
        }
        Assert.Equal(diagnostic, Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.DeserializeFrame(JsonSerializer.SerializeToElement(inbound))).Message);
        channel.Writer.Complete();
    }

    [Theory]
    [InlineData("unknown-type", "Unknown server frame discriminator 'not-registered'.")]
    [InlineData("unknown-member", "Unknown member 'extra'.")]
    public void ServerFrame_UnknownInboundEnvelope_RejectsExactDiagnostic(string invalid, string diagnostic)
    {
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            Epoch(), 1, Guid.Parse("cd873e9c-9e45-48ca-bac1-3368bd12c173"),
            new HistoryAppendedEvent { Item = JsonSerializer.SerializeToElement(new { complete = "payload" }) });
        var inbound = JsonNode.Parse(AgentSessionProtocolCodec.SerializeFrame(frame).GetRawText())!;
        if (invalid == "unknown-type") inbound["type"] = "not-registered";
        else inbound["extra"] = true;
        Assert.Equal(diagnostic, Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.DeserializeFrame(JsonSerializer.SerializeToElement(inbound))).Message);
    }

    [Fact]
    public void ServerFrame_DefaultEpochAndMissingHistoryItem_RejectAtTheirOwnLayers()
    {
        var baseline = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            Epoch(), 1, Guid.Parse("cd873e9c-9e45-48ca-bac1-3368bd12c173"),
            new HistoryAppendedEvent { Item = JsonSerializer.SerializeToElement(new { complete = "payload" }) });
        var validWire = AgentSessionProtocolCodec.SerializeFrame(baseline);
        Assert.Equal("Runtime epoch cannot be empty.", Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeFrame(baseline with { RuntimeEpoch = default })).Message);
        var inbound = JsonNode.Parse(validWire.GetRawText())!;
        inbound["payload"] = new JsonObject();
        Assert.Throws<JsonException>(() => AgentSessionProtocolCodec.DeserializeFrame(
            JsonSerializer.SerializeToElement(inbound)));
        Assert.Throws<InvalidOperationException>(() =>
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                Epoch(), 1, baseline.CorrelationId, new HistoryAppendedEvent { Item = default }));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t")]
    public void StreamingCompleted_InvalidOutboundFrame_RejectsBeforeChannelWrite(string runId)
    {
        var channel = System.Threading.Channels.Channel.CreateUnbounded<JsonElement>();
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            Epoch(), 2, Guid.NewGuid(), new StreamingCompletedEvent
            {
                RunId = "complete",
                Item = JsonSerializer.SerializeToElement(new { }),
            });
        using var payload = JsonDocument.Parse(
            $$"""{"run-id":{{JsonSerializer.Serialize(runId)}},"item":{},"items":[]}""");
        var error = Assert.Throws<ArgumentException>(() =>
        {
            var wire = AgentSessionProtocolCodec.SerializeFrame(frame with { Payload = payload.RootElement });
            Assert.True(channel.Writer.TryWrite(wire));
        });
        Assert.Equal("RunId", error.ParamName);
        Assert.False(channel.Reader.TryRead(out _));
        channel.Writer.Complete();
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("nonempty")]
    public void StreamingCompleted_WireItems_PreservesPresenceAndOrderedOccurrences(string listKind)
    {
        var fallback = JsonSerializer.SerializeToElement(new { marker = "legacy" });
        var typed = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            Epoch(), 1, Guid.NewGuid(), new StreamingCompletedEvent
            {
                RunId = "completion",
                Item = fallback,
            });
        Assert.False(typed.Payload.TryGetProperty("items", out _));
        var payload = JsonNode.Parse("""{"run-id":"completion","item":{"marker":"legacy"}}""")!;
        if (listKind == "null")
            payload["items"] = null;
        else if (listKind == "empty")
            payload["items"] = new JsonArray();
        else if (listKind == "nonempty")
            payload["items"] = JsonNode.Parse(
                """[{"marker":"first"},{"marker":"last"},{"marker":"first"},{"marker":"first"}]""");
        var frame = typed with { Payload = JsonSerializer.SerializeToElement(payload) };
        var wire = AgentSessionProtocolCodec.SerializeFrame(frame);
        var wirePayload = wire.GetProperty("payload");
        var present = wirePayload.TryGetProperty("items", out var items);
        Assert.Equal(listKind != "absent", present);
        if (present)
            Assert.Equal(listKind == "null" ? JsonValueKind.Null : JsonValueKind.Array, items.ValueKind);
        var readback = AgentSessionProtocolCodec.DeserializeFrame(wire);
        var decoded = Assert.IsType<StreamingCompletedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(readback));
        Assert.Equal("completion", decoded.RunId);
        Assert.Equal(typed.RuntimeEpoch, readback.RuntimeEpoch);
        Assert.Equal(typed.Sequence, readback.Sequence);
        Assert.Equal(typed.CorrelationId, readback.CorrelationId);
        JsonPayloadAssert.Equal("""{"marker":"legacy"}""", decoded.Item);
        if (listKind is "absent" or "null")
            Assert.Null(decoded.Items);
        else
        {
            Assert.NotNull(decoded.Items);
            JsonPayloadAssert.Equal(listKind == "empty" ? "[]" :
                """[{"marker":"first"},{"marker":"last"},{"marker":"first"},{"marker":"first"}]""",
                JsonSerializer.SerializeToElement(decoded.Items));
            Assert.Equal(listKind == "empty" ? Array.Empty<string>() : ["first", "last", "first", "first"],
                decoded.Items.Select(item => item.GetProperty("marker").GetString()));
        }
    }

    [Fact]
    public void StreamingCompleted_JsonFormattingAndEscapes_PreservesCompletePayload()
    {
        const string expected = """
            {"run-id":"complete","item":{"text":"A\nΩ \"quoted\"","present":null,"flag":true,
            "integer":9007199254740993,"fraction":1.25,"ordered":[{"role":"diag"},{"role":"assistant"},{"role":"diag"}]},
            "items":[{"text":"first"},{"text":"last"},{"text":"first"},{"text":"first"}]}
            """;
        const string formatted = """
            {
              "items": [ { "text": "first" }, { "text": "last" }, { "text": "first" }, { "text": "first" } ],
              "item": {
                "ordered": [ { "role": "diag" }, { "role": "assistant" }, { "role": "diag" } ],
                "fraction": 1.25, "integer": 9007199254740993, "flag": true,
                "present": null, "text": "\u0041\n\u03a9 \u0022quoted\u0022"
              },
              "run-id": "complete"
            }
            """;
        using var input = JsonDocument.Parse(formatted);
        var original = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            Epoch(), 7, Guid.NewGuid(), new StreamingCompletedEvent
            {
                RunId = "complete",
                Item = input.RootElement.GetProperty("item"),
                Items = input.RootElement.GetProperty("items").EnumerateArray().ToArray(),
            });
        var wire = AgentSessionProtocolCodec.SerializeFrame(original);
        JsonPayloadAssert.Equal(expected, wire.GetProperty("payload"));
        var readback = AgentSessionProtocolCodec.DeserializeFrame(wire);
        Assert.Equal(original.RuntimeEpoch, readback.RuntimeEpoch);
        Assert.Equal(original.Sequence, readback.Sequence);
        Assert.Equal(original.CorrelationId, readback.CorrelationId);
        var decoded = Assert.IsType<StreamingCompletedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(readback));
        using var independent = JsonDocument.Parse(expected);
        Assert.Equal("complete", decoded.RunId);
        JsonPayloadAssert.Equal(independent.RootElement.GetProperty("item").GetRawText(), decoded.Item);
        Assert.NotNull(decoded.Items);
        JsonPayloadAssert.Equal(independent.RootElement.GetProperty("items").GetRawText(),
            JsonSerializer.SerializeToElement(decoded.Items));
    }

    [Theory]
    [InlineData("""{"value":null}""", """{}""")]
    [InlineData("""{"value":1}""", """{"value":1,"extra":null}""")]
    [InlineData("""{"value":1}""", """{"Value":1}""")]
    [InlineData("""{"value":"A"}""", """{"value":"a"}""")]
    [InlineData("""{"value":"a b"}""", """{"value":"ab"}""")]
    [InlineData("""{"value":"a\nb"}""", """{"value":"a b"}""")]
    [InlineData("""{"value":1}""", """{"value":"1"}""")]
    [InlineData("""{"value":9007199254740993}""", """{"value":9007199254740992}""")]
    [InlineData("""{"value":1.25}""", """{"value":1.26}""")]
    [InlineData("""{"value":true}""", """{"value":false}""")]
    [InlineData("""{"role":"diag"}""", """{"role":"assistant"}""")]
    [InlineData("""[1,2,1]""", """[1,1,2]""")]
    [InlineData("""[1,2,1]""", """[1,2]""")]
    [InlineData("""[1,2,1]""", """[1,2,1,1]""")]
    [InlineData("""{"value":1,"value":2}""", """{"value":2}""")]
    [InlineData("""{"value":1,"value":2}""", """{"value":2,"value":1}""")]
    public void StreamingCompleted_JsonComparison_RejectsMeaningfulPayloadDifferences(
        string expected, string actual)
    {
        using var document = JsonDocument.Parse(actual);
        var error = Assert.ThrowsAny<Xunit.Sdk.XunitException>(
            () => JsonPayloadAssert.Equal(expected, document.RootElement));
        Assert.Contains(expected, error.Message);
        Assert.Contains(actual, error.Message);
    }

    [Fact]
    public void RuntimeEpoch_EmptyValue_RejectsInitialization()
        => Assert.Throws<ArgumentException>(() => new RuntimeEpoch { Value = Guid.Empty });

    [Fact]
    public void ReplayCursor_NegativeSequence_RejectsInitialization()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new ReplayCursor
        {
            Epoch = Epoch(), Sequence = -1,
        });

    [Fact]
    public void TransportPeerIdentity_BlankAuthenticatedIdentity_RejectsInitialization()
    {
        Assert.Throws<ArgumentException>(() => new TransportPeerIdentity
        {
            AuthenticationScheme = " ",
            StablePeerId = "peer",
        });
        Assert.Throws<ArgumentException>(() => new TransportPeerIdentity
        {
            AuthenticationScheme = "mxc",
            StablePeerId = "",
        });
    }

    [Fact]
    public void ProtocolDtos_RequiredInitProperties_AreMarkedRequired()
    {
        AssertRequired<AgentSessionOpenRequest>(
            nameof(AgentSessionOpenRequest.ProtocolVersion),
            nameof(AgentSessionOpenRequest.AgentSessionId),
            nameof(AgentSessionOpenRequest.ExpectedOwningProfileEntityId),
            nameof(AgentSessionOpenRequest.ExpectedOwnershipGeneration),
            nameof(AgentSessionOpenRequest.OpenIntent),
            nameof(AgentSessionOpenRequest.AttachmentToken),
            nameof(AgentSessionOpenRequest.Capabilities));
        AssertRequired<RemoteSubagentDescriptor>(
            nameof(RemoteSubagentDescriptor.AgentSessionId),
            nameof(RemoteSubagentDescriptor.AgentId),
            nameof(RemoteSubagentDescriptor.OwningProfileEntityId),
            nameof(RemoteSubagentDescriptor.OwnershipGeneration),
            nameof(RemoteSubagentDescriptor.RuntimeEpoch));
        AssertRequired<RuntimeEpoch>(nameof(RuntimeEpoch.Value));
        AssertRequired<ReplayCursor>(nameof(ReplayCursor.Epoch), nameof(ReplayCursor.Sequence));
        AssertRequired<AgentSessionServerFrame>(
            nameof(AgentSessionServerFrame.ProtocolVersion),
            nameof(AgentSessionServerFrame.CorrelationId),
            nameof(AgentSessionServerFrame.RuntimeEpoch),
            nameof(AgentSessionServerFrame.Sequence),
            nameof(AgentSessionServerFrame.Payload));
        AssertRequired<AgentSessionTakeoverRequest>(
            nameof(AgentSessionTakeoverRequest.AgentSessionId),
            nameof(AgentSessionTakeoverRequest.ExpectedOwningProfileEntityId),
            nameof(AgentSessionTakeoverRequest.ExpectedOwnershipGeneration),
            nameof(AgentSessionTakeoverRequest.NewOwningProfileEntityId),
            nameof(AgentSessionTakeoverRequest.CorrelationId));
        AssertRequired<RemoteAgentOperationError>(
            nameof(RemoteAgentOperationError.Code), nameof(RemoteAgentOperationError.Operation),
            nameof(RemoteAgentOperationError.IsRetryable), nameof(RemoteAgentOperationError.Message),
            nameof(RemoteAgentOperationError.CorrelationId));

        AssertCommandRequired<CreateQueueCommand>("ExpectedRevision", "Configuration");
        AssertCommandRequired<DeleteQueueCommand>("ExpectedRevision", "QueueId");
        AssertCommandRequired<EnqueueInputCommand>("ExpectedRevision", "TargetQueueId", "Messages");
        AssertCommandRequired<EditQueueItemCommand>("ExpectedRevision", "QueueId", "ItemId", "Messages");
        AssertCommandRequired<RemoveQueueItemCommand>("ExpectedRevision", "QueueId", "ItemId");
        AssertCommandRequired<MoveQueueItemCommand>("ExpectedRevision", "SourceQueueId", "ItemId", "TargetQueueId");
        AssertCommandRequired<ConfigureQueueCommand>("ExpectedRevision", "QueueId", "Configuration");
        AssertCommandRequired<InterruptCommand>();
        AssertCommandRequired<TerminateSessionCommand>("Reason");
        AssertCommandRequired<OpenSubagentCommand>("AgentId");
        AssertCommandRequired<ModalResponseCommand>("ModalId", "Response");
        AssertCommandRequired<SetToolEnabledCommand>("ToolId", "Enabled");
        AssertCommandRequired<SetContinueInBackgroundCommand>("ContinueInBackground");
        AssertCommandRequired<DetachCommand>();

        AssertRequired<SessionStatusEvent>("Status");
        AssertRequired<SessionSnapshotEvent>("Snapshot");
        AssertRequired<HistoryAppendedEvent>("Item");
        AssertRequired<UsageChangedEvent>("Usage");
        AssertRequired<AgentInformationChangedEvent>("Information");
        AssertRequired<QueueChangedEvent>("Revision", "Queues", "RemovedQueueIds");
        AssertRequired<StreamingStartedEvent>("RunId", "Item");
        AssertRequired<StreamingUpdatedEvent>("RunId", "Update");
        AssertRequired<StreamingCompletedEvent>("RunId", "Item");
        AssertRequired<BusyChangedEvent>("IsBusy");
        AssertRequired<ToolsSnapshotEvent>("Tools");
        AssertRequired<ToolsChangedEvent>("Tools");
        AssertRequired<SubagentsSnapshotEvent>("Subagents");
        AssertRequired<SubagentsChangedEvent>("Subagents");
        AssertRequired<ModalRaisedEvent>("Modal");
        AssertRequired<ModalUpdatedEvent>("Modal");
        AssertRequired<ModalDismissedEvent>("ModalId");
        AssertRequired<SessionRetentionChangedEvent>("ContinueInBackground", "ViewerCount");
        AssertRequired<CommandCompletedEvent>("CommandId");
        AssertRequired<OperationErrorEvent>("Error");
        AssertRequired<SessionTerminalEvent>("Reason", "CompletionState");
        AssertRequired<AgentSessionSnapshot>(
            "Information", "Usage", "InputQueues", "IsBusy", "History", "RunningItems",
            "Tools", "Subagents", "Modals", "ContinueInBackground", "ViewerCount");
    }

    [Fact]
    public void ProtocolDtos_OptionalProperties_UseDocumentedDefaults()
    {
        var open = Open();
        Assert.Null(open.ReplayCursor);
        var move = new MoveQueueItemCommand
        {
            ExpectedRevision = 0, SourceQueueId = "a", ItemId = "i", TargetQueueId = "b",
            CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RuntimeEpoch = Epoch(),
        };
        Assert.Null(move.BeforeItemId);
    }

    [Fact]
    public void ProtocolDtos_NamedInitializers_PreserveFixedDiscriminators()
    {
        AgentSessionCommand[] commands =
        [
            new InterruptCommand { CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RuntimeEpoch = Epoch() },
            new DetachCommand { CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RuntimeEpoch = Epoch() },
            new SetContinueInBackgroundCommand
            {
                ContinueInBackground = true, CommandId = Guid.NewGuid(),
                CorrelationId = Guid.NewGuid(), RuntimeEpoch = Epoch(),
            },
        ];

        Assert.Equal(["interrupt", "detach", "set-continue-in-background"], commands.Select(c => c.Type));
    }

    [Fact]
    public void RemoteSubagentDescriptor_ValidValues_RoundTrips()
    {
        var value = new RemoteSubagentDescriptor
        {
            AgentSessionId = "child", AgentId = "agent", OwningProfileEntityId = "profile",
            OwnershipGeneration = 4, RuntimeEpoch = Epoch(),
        };
        var copy = JsonSerializer.Deserialize<RemoteSubagentDescriptor>(
            JsonSerializer.Serialize(value, AgentSessionProtocolCodec.Options),
            AgentSessionProtocolCodec.Options)!;
        Assert.Equal(value, copy);
    }

    [Fact]
    public void RoundTrip_AgentSessionTakeoverRequest_PreservesProfilesGenerationAndCorrelation()
    {
        var value = new AgentSessionTakeoverRequest
        {
            AgentSessionId = "session", ExpectedOwningProfileEntityId = "old",
            ExpectedOwnershipGeneration = 8, NewOwningProfileEntityId = "new",
            CorrelationId = Guid.NewGuid(),
        };
        var copy = JsonSerializer.Deserialize<AgentSessionTakeoverRequest>(
            JsonSerializer.Serialize(value, AgentSessionProtocolCodec.Options),
            AgentSessionProtocolCodec.Options)!;
        Assert.Equal(value, copy);
    }

    [Fact]
    public void TakeoverCodec_UsesFixedDiscriminatorAndRejectsUnknownMembers()
    {
        var value = new AgentSessionTakeoverRequest
        {
            AgentSessionId = "session",
            ExpectedOwningProfileEntityId = "owner",
            ExpectedOwnershipGeneration = 8,
            NewOwningProfileEntityId = "new-owner",
            CorrelationId = Guid.NewGuid(),
        };
        var wire = AgentSessionProtocolCodec.SerializeTakeover(value);

        Assert.Equal("take-over-agent-session", wire.GetProperty("type").GetString());
        Assert.Equal(value, AgentSessionProtocolCodec.DeserializeTakeover(wire));
        var members = wire.EnumerateObject().ToDictionary(
            property => property.Name,
            property => (object?)property.Value.Clone());
        members["unexpected"] = true;
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.DeserializeTakeover(
                JsonSerializer.SerializeToElement(members)));
    }

    [Theory]
    [InlineData(AgentSessionOpenIntent.Status, "status")]
    [InlineData(AgentSessionOpenIntent.Start, "start")]
    [InlineData(AgentSessionOpenIntent.Attach, "attach")]
    [InlineData(AgentSessionOpenIntent.StartOrAttach, "start-or-attach")]
    [InlineData(AgentSessionOpenIntent.Resume, "resume")]
    public void Serialize_AllOpenIntents_UsesVersionThreeDiscriminators(
        AgentSessionOpenIntent intent, string expected)
    {
        var json = AgentSessionProtocolCodec.SerializeOpen(Open() with { OpenIntent = intent });
        Assert.Equal("attach-agent-session", json.GetProperty("type").GetString());
        Assert.Equal(3, json.GetProperty("protocol-version").GetInt32());
        Assert.Equal(expected, json.GetProperty("open-intent").GetString());
        Assert.Equal(intent, AgentSessionProtocolCodec.DeserializeOpen(json).OpenIntent);
    }

    [Fact]
    public void VersionTwoPeerCannotOpenVersionThreeSession()
    {
        var current = AgentSessionProtocolCodec.SerializeOpen(Open());
        var members = current.EnumerateObject().ToDictionary(property => property.Name,
            property => (object?)property.Value);
        members["protocol-version"] = 2;
        var legacy = JsonSerializer.SerializeToElement(members);
        Assert.Equal(2, legacy.GetProperty("protocol-version").GetInt32());
        Assert.Equal("Unsupported protocol version.", Assert.Throws<RemoteAgentProtocolException>(
            () => AgentSessionProtocolCodec.DeserializeOpen(legacy)).Message);
    }

    [Fact]
    public void AgentSessionOpenRequest_DiagnosticAttempt_IsOptionalAndValidated()
    {
        var attempt = Guid.NewGuid().ToString("N");
        var withAttempt = AgentSessionProtocolCodec.SerializeOpen(
            Open() with { DiagnosticAttempt = attempt });
        Assert.Equal(attempt, withAttempt.GetProperty("diagnostic-attempt").GetString());
        Assert.Equal(attempt, AgentSessionProtocolCodec.DeserializeOpen(withAttempt).DiagnosticAttempt);

        var withoutAttempt = AgentSessionProtocolCodec.SerializeOpen(
            Open() with { DiagnosticAttempt = null });
        Assert.False(withoutAttempt.TryGetProperty("diagnostic-attempt", out _));
        Assert.Null(AgentSessionProtocolCodec.DeserializeOpen(withoutAttempt).DiagnosticAttempt);

        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeOpen(Open() with { DiagnosticAttempt = "not-a-guid" }));
    }

    [Fact]
    public void AgentSessionProtocolCodec_DiagnosticMetadata_IsValidatedAndOptional()
    {
        // Valid bounded correlation metadata round-trips through serialize/deserialize unchanged.
        var attempt = Guid.NewGuid().ToString("N");
        var wire = AgentSessionProtocolCodec.SerializeOpen(Open() with { DiagnosticAttempt = attempt });
        Assert.Equal(attempt, wire.GetProperty("diagnostic-attempt").GetString());
        Assert.Equal(attempt, AgentSessionProtocolCodec.DeserializeOpen(wire).DiagnosticAttempt);

        // Metadata-free old peers stay compatible: the property is omitted on the wire and a payload
        // that never carries it still deserializes.
        var withoutMetadata = AgentSessionProtocolCodec.SerializeOpen(Open());
        Assert.False(withoutMetadata.TryGetProperty("diagnostic-attempt", out _));
        Assert.Null(AgentSessionProtocolCodec.DeserializeOpen(withoutMetadata).DiagnosticAttempt);

        // Malformed and oversized values follow a safe codec policy on both the write and read paths,
        // never flowing an unbounded or ill-formed correlation token into routing.
        var oversized = new string('a', 1024);
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeOpen(Open() with { DiagnosticAttempt = oversized }));
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeOpen(Open() with { DiagnosticAttempt = "not-a-guid" }));

        var malformedWire = JsonDocument.Parse(
            withoutMetadata.GetRawText().TrimEnd('}') + $",\"diagnostic-attempt\":\"{oversized}\"}}").RootElement;
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.DeserializeOpen(malformedWire));
    }

    [Fact]
    public void AgentSessionOpenRequest_InvalidVersionOrGeneration_RejectsInitialization()
    {
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeOpen(Open() with { ProtocolVersion = 1 }));
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeOpen(Open() with { ExpectedOwnershipGeneration = -1 }));
    }

    [Fact]
    public void Deserialize_UnknownMember_RejectsFrame()
    {
        var open = AgentSessionProtocolCodec.SerializeOpen(Open());
        var json = open.GetRawText().TrimEnd('}') + ",\"compiled-policy\":{}}";
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.DeserializeOpen(JsonDocument.Parse(json).RootElement));
    }

    [Fact]
    public void RoundTrip_AllCommandDiscriminators_PreservesIdsEpochAndPayload()
    {
        var json = JsonDocument.Parse("""[{"value":"payload"}]""").RootElement.Clone();
        var configuration = new AgentInputQueueConfiguration
        { Name = "queue", Immediacy = AgentInputQueueImmediacy.Queue, Priority = 3 };
        static (Guid CommandId, Guid CorrelationId, RuntimeEpoch Epoch) Identity()
            => (Guid.NewGuid(), Guid.NewGuid(), Epoch());
        var i = Identity();
        AgentSessionCommand[] commands =
        [
            new CreateQueueCommand
            { ExpectedRevision = 1, Configuration = configuration, CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
            new DeleteQueueCommand
            { ExpectedRevision = 2, QueueId = "queue", CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
            new EnqueueInputCommand
            { ExpectedRevision = 3, TargetQueueId = "queue", Messages = json, CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
            new EditQueueItemCommand
            { ExpectedRevision = 4, QueueId = "queue", ItemId = "item", Messages = json, CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
            new RemoveQueueItemCommand
            { ExpectedRevision = 5, QueueId = "queue", ItemId = "item", CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
            new MoveQueueItemCommand
            {
                ExpectedRevision = 6, SourceQueueId = "source", ItemId = "item",
                TargetQueueId = "target", BeforeItemId = "before",
                CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch,
            },
            new ConfigureQueueCommand
            { ExpectedRevision = 7, QueueId = "queue", Configuration = configuration, CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
            new InterruptCommand
            { CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
            new TerminateSessionCommand
            { Reason = "done", CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
            new OpenSubagentCommand
            { AgentId = "agent", CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
            new ModalResponseCommand
            { ModalId = "modal", Response = json, CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
            new SetToolEnabledCommand
            { ToolId = "tool", Enabled = true, CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
            new SetContinueInBackgroundCommand
            { ContinueInBackground = true, CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
            new DetachCommand
            { CommandId = (i = Identity()).CommandId, CorrelationId = i.CorrelationId, RuntimeEpoch = i.Epoch },
        ];

        foreach (var command in commands)
        {
            var encoded = AgentSessionProtocolCodec.SerializeCommand(command);
            var copy = AgentSessionProtocolCodec.DeserializeCommand(encoded);
            Assert.IsType(command.GetType(), copy);
            Assert.Equal(command.Type, copy.Type);
            Assert.Equal(command.CommandId, copy.CommandId);
            Assert.Equal(command.CorrelationId, copy.CorrelationId);
            Assert.Equal(encoded.GetRawText(), AgentSessionProtocolCodec.SerializeCommand(copy).GetRawText());
        }
        Assert.Equal(14, commands.Select(command => command.Type).Distinct().Count());
    }

    [Fact]
    public void AgentSessionServerFrame_Type_IsCodecAssignedFromEventDiscriminator()
    {
        Assert.False(typeof(AgentSessionServerFrame).GetProperty(nameof(AgentSessionServerFrame.Type))!
            .SetMethod!.IsPublic);
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            Epoch(), 1, Guid.NewGuid(), new BusyChangedEvent { IsBusy = true });
        Assert.Equal("busy-changed", frame.Type);
        var copy = AgentSessionProtocolCodec.DeserializeFrame(
            AgentSessionProtocolCodec.SerializeFrame(frame));
        Assert.True(Assert.IsType<BusyChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(copy)).IsBusy);
    }

    [Fact]
    public void RoundTrip_SessionSnapshot_PreservesUsageInformationAndFullQueues()
    {
        var snapshot = Snapshot();
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            Epoch(), 1, Guid.NewGuid(), new SessionSnapshotEvent { Snapshot = snapshot });
        var copy = Assert.IsType<SessionSnapshotEvent>(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
            AgentSessionProtocolCodec.DeserializeFrame(AgentSessionProtocolCodec.SerializeFrame(frame))));
        Assert.Equal("session", copy.Snapshot.Information.AgentSessionId);
        Assert.Equal("test-agent", copy.Snapshot.Information.AgentDefinition.Name);
        Assert.Equal(7, copy.Snapshot.Usage.TotalInputTokenCount);
        Assert.Equal(2, copy.Snapshot.InputQueues.Queues.Length);
    }

    [Fact]
    public void RoundTrip_StateOnlyIdleSubagentUpdate_PreservesNonrunningCompletionState()
    {
        var idle = JsonSerializer.SerializeToElement(new
        {
            AgentId = "child", CompletionState = AgentChatCompletionState.Succeeded,
        }, Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions);
        var update = RoundTrip(new SubagentsChangedEvent { Subagents = [idle] });
        Assert.Equal("child", update.Subagents.Single().GetProperty("agentId").GetString());
        Assert.Equal(AgentChatCompletionState.Succeeded,
            update.Subagents.Single().GetProperty("completionState")
                .Deserialize<AgentChatCompletionState>(AgentSessionProtocolCodec.Options));
    }

    [Fact]
    public void RoundTrip_ReplayResetSnapshot_PreservesReplacedCursor()
    {
        var epoch = Epoch();
        var reset = new ReplayCursor { Epoch = epoch, Sequence = 4 };
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            epoch,
            9,
            Guid.NewGuid(),
            new SessionSnapshotEvent { Snapshot = Snapshot() }) with
        {
            ReplayResetCursor = reset,
        };

        var copy = AgentSessionProtocolCodec.DeserializeFrame(
            AgentSessionProtocolCodec.SerializeFrame(frame));

        Assert.Equal(reset, copy.ReplayResetCursor);
    }

    [Fact]
    public void Serialize_ReplayResetOnDelta_RejectsFrame()
    {
        var epoch = Epoch();
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            epoch,
            9,
            Guid.NewGuid(),
            new BusyChangedEvent { IsBusy = true }) with
        {
            ReplayResetCursor = new ReplayCursor { Epoch = epoch, Sequence = 4 },
        };

        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeFrame(frame));
    }

    [Fact]
    public void Serialize_ReplayResetFromDifferentEpoch_RejectsFrame()
    {
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            Epoch(),
            9,
            Guid.NewGuid(),
            new SessionSnapshotEvent { Snapshot = Snapshot() }) with
        {
            ReplayResetCursor = new ReplayCursor
            {
                Epoch = new RuntimeEpoch
                {
                    Value = Guid.Parse("22222222-2222-2222-2222-222222222222"),
                },
                Sequence = 4,
            },
        };

        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeFrame(frame));
    }

    [Fact]
    public void Serialize_ReplayResetWithoutAdvancingSequence_RejectsFrame()
    {
        var epoch = Epoch();
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            epoch,
            9,
            Guid.NewGuid(),
            new SessionSnapshotEvent { Snapshot = Snapshot() }) with
        {
            ReplayResetCursor = new ReplayCursor { Epoch = epoch, Sequence = 9 },
        };

        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeFrame(frame));
    }

    [Fact]
    public void RoundTrip_SessionRetentionChanged_PreservesPreferenceAndViewerCount()
    {
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(Epoch(), 1, Guid.NewGuid(),
            new SessionRetentionChangedEvent { ContinueInBackground = true, ViewerCount = 3 });
        var copy = Assert.IsType<SessionRetentionChangedEvent>(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
            AgentSessionProtocolCodec.DeserializeFrame(AgentSessionProtocolCodec.SerializeFrame(frame))));
        Assert.True(copy.ContinueInBackground);
        Assert.Equal(3, copy.ViewerCount);
    }

    [Fact]
    public void RoundTrip_AllServerEventDiscriminators_PreservesSequenceAndCorrelation()
    {
        long sequence = 0;
        foreach (var value in ServerEvents())
        {
            var correlation = Guid.NewGuid();
            var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                Epoch(), ++sequence, correlation, value);
            var copy = AgentSessionProtocolCodec.DeserializeFrame(AgentSessionProtocolCodec.SerializeFrame(frame));
            Assert.Equal(value.Type, copy.Type);
            Assert.Equal(sequence, copy.Sequence);
            Assert.Equal(correlation, copy.CorrelationId);
            Assert.IsType(value.GetType(), AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(copy));
        }
        Assert.Equal(22, sequence);
    }

    [Fact]
    public void RoundTrip_SessionSnapshot_PreservesBackgroundPreferenceViewerCountAndFullDefinition()
    {
        var snapshot = Snapshot() with { ContinueInBackground = true, ViewerCount = 3 };
        var copy = RoundTrip(new SessionSnapshotEvent { Snapshot = snapshot });
        Assert.True(copy.Snapshot.ContinueInBackground);
        Assert.Equal(3, copy.Snapshot.ViewerCount);
        Assert.Equal(snapshot.Information.AgentDefinition.ToJson(), copy.Snapshot.Information.AgentDefinition.ToJson());
    }

    [Fact]
    public void RoundTrip_SetContinueInBackgroundCommand_PreservesCommandAndCorrelationIds()
    {
        var value = new SetContinueInBackgroundCommand
        {
            ContinueInBackground = true, CommandId = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(), RuntimeEpoch = Epoch(),
        };
        var copy = Assert.IsType<SetContinueInBackgroundCommand>(
            AgentSessionProtocolCodec.DeserializeCommand(AgentSessionProtocolCodec.SerializeCommand(value)));
        Assert.True(copy.ContinueInBackground);
        Assert.Equal(value.CommandId, copy.CommandId);
        Assert.Equal(value.CorrelationId, copy.CorrelationId);
    }

    [Fact]
    public void RoundTrip_QueueChanged_PreservesStableIdsRevisionsAndOrdering()
    {
        var queues = Snapshot().InputQueues.Queues.Reverse().ToArray();
        var copy = RoundTrip(new QueueChangedEvent
        {
            Revision = 9, Queues = queues, RemovedQueueIds = ["removed"],
        });
        Assert.Equal(9, copy.Revision);
        Assert.Equal(queues.Select(q => q.QueueId), copy.Queues.Select(q => q.QueueId));
        Assert.Equal(["removed"], copy.RemovedQueueIds);
    }

    [Fact]
    public void RoundTrip_AgentInformation_ClonesDefinitionJsonElements()
    {
        var copy = RoundTrip(new AgentInformationChangedEvent { Information = Snapshot().Information });
        Assert.Equal("test-agent", copy.Information.AgentDefinition.Name);
        Assert.Equal("prompt", JsonDocument.Parse(copy.Information.AgentDefinition.ToJson()).RootElement.GetProperty("kind").GetString());
    }

    [Fact]
    public void Deserialize_CompiledPolicyMember_RejectsFrame()
    {
        var node = JsonNode.Parse(AgentSessionProtocolCodec.SerializeFrame(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                Epoch(), 1, Guid.NewGuid(),
                new AgentInformationChangedEvent { Information = Snapshot().Information })).GetRawText())!;
        node["payload"]!["information"]!["compiled-policy"] = new JsonObject();
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.DeserializeFrame(JsonSerializer.SerializeToElement(node)));
    }

    [Fact]
    public void Deserialize_EmptyRequiredId_RejectsFrame()
    {
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            Epoch(), 1, Guid.NewGuid(), new ModalDismissedEvent { ModalId = "modal" });
        var node = JsonNode.Parse(AgentSessionProtocolCodec.SerializeFrame(frame).GetRawText())!;
        node["payload"]!["modal-id"] = "";
        Assert.Throws<ArgumentException>(() =>
            AgentSessionProtocolCodec.DeserializeFrame(JsonSerializer.SerializeToElement(node)));
    }

    [Fact]
    public async Task ServerFrames_ConcurrentPublish_AreStrictlyOrdered()
    {
        var channel = new PublisherChannel();
        var publisher = new AgentSessionFramePublisher(channel, Epoch());
        var publishes = Enumerable.Range(0, 128)
            .Select(index => Task.Run(() => publisher.PublishAsync(
                new BusyChangedEvent { IsBusy = index % 2 == 0 }, Guid.NewGuid())))
            .ToArray();
        await Task.WhenAll(publishes);

        var delivered = new List<long>();
        while (channel.Outgoing.Reader.TryRead(out var raw))
            delivered.Add(AgentSessionProtocolCodec.DeserializeFrame(raw).Sequence);
        Assert.Equal(Enumerable.Range(1, 128).Select(index => (long)index), delivered);
    }

    internal static AgentSessionOpenRequest Open() => new()
    {
        ProtocolVersion = AgentSessionProtocol.Version,
        AgentSessionId = "session",
        ExpectedOwningProfileEntityId = "profile",
        ExpectedOwnershipGeneration = 2,
        OpenIntent = AgentSessionOpenIntent.Attach,
        AttachmentToken = "00112233445566778899aabbccddeeff",
        Capabilities = ["queue", "replay"],
    };

    internal static RuntimeEpoch Epoch() => new() { Value = Guid.Parse("11111111-1111-1111-1111-111111111111") };

    internal static AgentSessionSnapshot Snapshot() => new()
    {
        Information = new AgentInformation
        {
            AgentSessionId = "session", AgentId = "agent", Name = "test-agent",
            DisplayName = "Test agent", Description = "A test agent", AcceptsUserInput = true,
            CurrentModelId = "echo", AgentDefinition = MakeDefinition(),
        },
        Usage = new Usage { TotalInputTokenCount = 7, TotalSessionCostUsd = 0.1 },
        InputQueues = new AgentInputQueuesSnapshot
        {
            Revision = 1,
            Queues =
            [
                Queue("immediate", true, false),
                Queue("default", false, true),
            ],
        },
        IsBusy = false,
        History = [], RunningItems = [], Tools = [], Subagents = [], Modals = [],
        ContinueInBackground = false, ViewerCount = 1,
    };

    private static AgentInputQueueSnapshot Queue(string id, bool immediate, bool isDefault) => new()
    {
        QueueId = id, Name = id, IsDefault = isDefault, IsImmediate = immediate,
        Immediacy = immediate ? AgentInputQueueImmediacy.Immediate : AgentInputQueueImmediacy.Queue,
        Priority = 0, Revision = 0, Items = ImmutableArray<AgentInputItemSnapshot>.Empty,
    };

    private static AgentDefinition MakeDefinition() => AgentDefinitionLoader.LoadAgentFromJson("""
    {
      "kind": "prompt",
      "name": "test-agent",
      "model": { "id": "echo", "provider": "echo", "apiType": "Echo" }
    }
    """);

    private static T RoundTrip<T>(T value) where T : AgentSessionServerEvent
        => Assert.IsType<T>(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
            AgentSessionProtocolCodec.DeserializeFrame(AgentSessionProtocolCodec.SerializeFrame(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                    Epoch(), 1, Guid.NewGuid(), value)))));

    private static IEnumerable<AgentSessionServerEvent> ServerEvents()
    {
        var json = JsonDocument.Parse("""{"value":"x"}""").RootElement.Clone();
        var commandId = Guid.NewGuid();
        var modal = new AgentChatModal
        {
            Id = "modal", OwnerAgentId = "agent", Title = "Title", Body = "Body",
            Content = new FreeformModalContent { IsRequired = false },
        };
        yield return new SessionStatusEvent { Status = AgentSessionRemoteStatus.Running };
        yield return new SessionSnapshotEvent { Snapshot = Snapshot() };
        yield return new HistoryAppendedEvent { Item = json };
        yield return new UsageChangedEvent { Usage = new Usage() };
        yield return new AgentInformationChangedEvent { Information = Snapshot().Information };
        yield return new QueueChangedEvent { Revision = 2, Queues = Snapshot().InputQueues.Queues, RemovedQueueIds = [] };
        yield return new StreamingStartedEvent { RunId = "run", Item = json };
        yield return new StreamingUpdatedEvent { RunId = "run", Update = json };
        yield return new StreamingDeltaEvent { RunId = "run", BaseRevision = 0, Revision = 1, Changes = [] };
        yield return new StreamingCompletedEvent { RunId = "run", Item = json };
        yield return new BusyChangedEvent { IsBusy = true };
        yield return new ToolsSnapshotEvent { Tools = [json] };
        yield return new ToolsChangedEvent { Tools = [json] };
        yield return new SubagentsSnapshotEvent { Subagents = [json] };
        yield return new SubagentsChangedEvent { Subagents = [json] };
        yield return new ModalRaisedEvent { Modal = modal };
        yield return new ModalUpdatedEvent { Modal = modal };
        yield return new ModalDismissedEvent { ModalId = "modal" };
        yield return new SessionRetentionChangedEvent { ContinueInBackground = true, ViewerCount = 1 };
        yield return new CommandCompletedEvent { CommandId = commandId };
        yield return new OperationErrorEvent
        {
            Error = new RemoteAgentOperationError
            {
                Code = "cancelled", Operation = "test", IsRetryable = true,
                Message = "Cancelled.", CorrelationId = Guid.NewGuid(),
            },
        };
        yield return new SessionTerminalEvent { Reason = "done", CompletionState = json };
    }

    private static void AssertRequired<T>(params string[] propertyNames)
    {
        foreach (var name in propertyNames)
            Assert.NotNull(typeof(T).GetProperty(name)!.GetCustomAttribute<System.Runtime.CompilerServices.RequiredMemberAttribute>());
    }

    private static void AssertCommandRequired<T>(params string[] payloadPropertyNames)
        where T : AgentSessionCommand
        => AssertRequired<T>(
            [nameof(AgentSessionCommand.CommandId), nameof(AgentSessionCommand.CorrelationId),
             nameof(AgentSessionCommand.RuntimeEpoch), .. payloadPropertyNames]);

    private sealed class PublisherChannel : IMessageChannel
    {
        public Channel<JsonElement> Outgoing { get; } = Channel.CreateUnbounded<JsonElement>();
        public ChannelWriter<JsonElement> Writer => this.Outgoing.Writer;
        public ChannelReader<JsonElement> Reader => Channel.CreateUnbounded<JsonElement>().Reader;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
