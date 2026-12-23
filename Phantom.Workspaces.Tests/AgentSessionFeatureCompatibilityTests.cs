using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Transport;
using System.Threading.Channels;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FeatureCompatibility_DiscoveryReauthorizesWithoutAttachingOrStartingAnotherRuntime(bool reverse)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire);
        var production = Assert.IsType<ProductionRecoveryFixture>(fixture.Owner);
        var desired = LegacyCompatibilityOpen(fixture.Runtime.SessionId) with
        {
            Capabilities = ["bounded-history", "main-admission-credit", AgentSessionInteractionControl.Capability],
        };
        var accounting = new ProjectionOwnershipAccounting();
        var viewers = fixture.Runtime.ViewerCount;
        var connections = fixture.MainConnectionCount();
        var transport = new RecoveryWireTransport(wire);
        var supported = await AgentSessionFeatureDiscovery.DiscoverAsync(transport, desired, accounting,
            TestContext.Current.CancellationToken);
        Assert.Equal(AgentSessionFeatureDiscovery.ExtendedCapabilities, supported!.Capabilities);
        try
        {
            await production.SetCallerAuthorizationAsync(false);
            var failure = await Assert.ThrowsAsync<RemoteAgentSessionException>(() =>
                AgentSessionFeatureDiscovery.DiscoverAsync(transport, desired, accounting, TestContext.Current.CancellationToken));
            Assert.Equal("feature-discovery-denied", failure.Code);
            Assert.Equal(viewers, fixture.Runtime.ViewerCount);
            Assert.Equal(connections, fixture.MainConnectionCount());
            Assert.Equal(0, fixture.Runtime.InteractionExecutions);
            Assert.Equal(0, accounting.Snapshot.Records);
            Assert.Equal(0, accounting.Snapshot.Bytes);
            Assert.Equal(1, accounting.Snapshot.PeakRecords);
        }
        finally { await production.SetCallerAuthorizationAsync(true); }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public async Task FeatureCompatibility_NormalProductionRequestNegotiatesActualGrantsOrStrictLegacyPeer(
        bool reverse, bool legacyPeer, bool clientControl)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        wire.StrictLegacyServer = legacyPeer;
        AgentSessionOpenRequest? main = null;
        wire.WrapOpened = (request, channel) =>
        {
            if (request.GetProperty("type").GetString() == "attach-agent-session")
                main = AgentSessionProtocolCodec.DeserializeOpen(request);
            return Task.FromResult(clientControl ? channel : new ControlHiddenChannel(channel));
        };
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        Assert.NotNull(main);
        var controlExpected = !legacyPeer && clientControl;
        Assert.Equal(controlExpected, main.Capabilities.Contains("main-admission-credit"));
        Assert.Equal(controlExpected, main.Capabilities.Contains(AgentSessionInteractionControl.Capability));
        Assert.Equal(!controlExpected, main.AttachmentGenerationId == Guid.Empty);
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        var page = await source.ReadDisplayHistoryAsync(new() { Snapshot = source.Snapshot });
        Assert.Equal(source.Snapshot.Count, page.Messages.LongLength);
        Assert.Equal("first", page.Messages[0].Message.Text);
        Assert.Equal("last", page.Messages[^1].Message.Text);
        Assert.Null(page.Continuation);
        var commandId = Guid.NewGuid();
        var outcome = await fixture.Remote.InputQueues.CreateQueueAsync(new()
        {
            CommandId = commandId, ExpectedRevision = fixture.Remote.InputQueues.Snapshot.Revision,
            Configuration = new() { Name = "Normal production admission", Immediacy = AgentInputQueueImmediacy.Held, Priority = 1 },
        }, TestContext.Current.CancellationToken);
        Assert.Equal(commandId, outcome.CommandId);
        Assert.Equal(AgentInputQueueCommandStatus.Applied, outcome.Status);
        await fixture.Client.DrainInteractionOperationsAsync();
        Assert.Equal(1, fixture.Runtime.InteractionExecutions);
        Assert.Equal(controlExpected ? 1 : 0, fixture.Client.InteractionCommandOwnership.AdmittedRecords);
        Assert.Equal(0, fixture.Client.InteractionCommandOwnership.Records);
        Assert.Equal(0, fixture.Client.InteractionCommandOwnership.Bytes);
        Assert.Equal(controlExpected, fixture.Runtime.MainDeliveryOwnership.AdmittedRecords > 0);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FeatureCompatibility_StrictLegacyServerReceivesOnlyBaselineOpenAndPreservesOrdinaryHistory(bool reverse)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        wire.StrictLegacyServer = true;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, mainAdmissionCredit: true, interactionControl: true);
        Assert.Equal(1, wire.StrictLegacyMainOpens);
        Assert.Equal(Guid.Empty, fixture.Client.CanonicalAttachmentGeneration);
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        Assert.Null(source.Snapshot.CanonicalCursor);
        var page = await source.ReadDisplayHistoryAsync(new() { Snapshot = source.Snapshot });
        Assert.Equal(source.Snapshot.Count, page.Messages.LongLength);
        Assert.Null(page.Continuation);
        Assert.Equal("first", page.Messages[0].Message.Text);
        Assert.Equal("last", page.Messages[^1].Message.Text);
        var payload = Assert.Single(page.Messages.SelectMany(row => row.ToolPayloads));
        var body = Assert.IsType<FunctionCallContent>(await source.ReadDisplayToolPayloadAsync(
            new() { AgentSessionId = source.Snapshot.AgentSessionId, Payload = payload }));
        Assert.Equal(JsonSerializer.Serialize(new string('x', 8192)),
            JsonSerializer.Serialize(body.Arguments!["complete"], AIJsonUtilities.DefaultOptions));
        Assert.Equal(0, fixture.Client.InteractionCommandOwnership.AdmittedRecords);
        Assert.Equal(0, fixture.Runtime.MainDeliveryOwnership.AdmittedRecords);
        Assert.Equal(0, fixture.Client.FeatureDiscoveryOwnership.Records);
        Assert.Equal(0, fixture.Client.FeatureDiscoveryOwnership.Bytes);
        Assert.Equal(1, fixture.Client.FeatureDiscoveryOwnership.PeakRecords);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FeatureCompatibility_StrictLegacyClientReceivesOnlyBaselineBindingAndReadsItsImmutableCut(bool reverse)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire);
        var legacy = LegacyCompatibilityOpen(fixture.Runtime.SessionId);
        var request = AgentSessionProtocolCodec.SerializeOpen(legacy);
        AssertStrictLegacyOpen(request);
        await using var channel = await wire.OpenAsync(request, TestContext.Current.CancellationToken);
        var raw = await channel.Reader.ReadAsync(TestContext.Current.CancellationToken);
        AssertStrictLegacyFrame(raw);
        Assert.Equal("session-snapshot", raw.GetProperty("type").GetString());
        var encodedBinding = raw.GetProperty("payload").GetProperty("display-history");
        var binding = encodedBinding.Deserialize<RemoteDisplayHistoryBinding>(AgentSessionProtocolCodec.Options)!;
        Assert.Null(binding.Snapshot.CanonicalCursor);
        Assert.Equal(Guid.Empty, binding.RecoveryScopeId);
        var command = new DisplayHistoryCommand
        {
            CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(),
            RuntimeEpoch = raw.GetProperty("runtime-epoch").Deserialize<RuntimeEpoch>(AgentSessionProtocolCodec.Options),
            SnapshotId = binding.Snapshot.SnapshotId, Operation = DisplayHistoryOperation.Page,
            Request = JsonSerializer.SerializeToElement(new ReadAgentDisplayHistoryRequest { Snapshot = binding.Snapshot },
                AIJsonUtilities.DefaultOptions),
        };
        await channel.Writer.WriteAsync(AgentSessionProtocolCodec.SerializeCommand(command), TestContext.Current.CancellationToken);
        while (true)
        {
            raw = await channel.Reader.ReadAsync(TestContext.Current.CancellationToken);
            AssertStrictLegacyFrame(raw);
            var frame = AgentSessionProtocolCodec.DeserializeFrame(raw);
            if (frame.CorrelationId != command.CorrelationId) continue;
            var completed = Assert.IsType<CommandCompletedEvent>(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame));
            var page = completed.Result!.Value.Deserialize<AgentDisplayHistoryPage>(AIJsonUtilities.DefaultOptions)!;
            Assert.Equal(binding.Snapshot.Count, page.Messages.LongLength);
            Assert.Equal("first", page.Messages[0].Message.Text);
            Assert.Equal("last", page.Messages[^1].Message.Text);
            Assert.Null(page.Continuation);
            break;
        }
    }

    private static AgentSessionOpenRequest LegacyCompatibilityOpen(string sessionId) => new()
    {
        ProtocolVersion = AgentSessionProtocol.Version, AgentSessionId = sessionId,
        ExpectedOwningProfileEntityId = "22222222-2222-2222-2222-222222222222",
        ExpectedOwnershipGeneration = 1, OpenIntent = AgentSessionOpenIntent.Attach,
        AttachmentToken = Guid.NewGuid().ToString("N"), Capabilities = ["bounded-history", "replay"],
    };

    private sealed class ControlHiddenChannel(IMessageChannel inner) : IMessageChannel
    {
        public ChannelReader<JsonElement> Reader => inner.Reader;
        public ChannelWriter<JsonElement> Writer => inner.Writer;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    // Frozen baseline b2d23ce wire members, deliberately independent of current codec allowlists.
    private static void AssertStrictLegacyOpen(JsonElement value)
    {
        AssertWireMembers(value,
            ["type", "protocol-version", "agent-session-id", "expected-owning-profile-entity-id",
             "expected-ownership-generation", "open-intent", "attachment-token", "diagnostic-attempt", "replay-cursor", "capabilities"],
            "diagnostic-attempt", "replay-cursor");
        var allowed = new HashSet<string>(["queue", "tools", "modals", "subagents", "background", "replay", "bounded-history"]);
        Assert.All(value.GetProperty("capabilities").EnumerateArray(), item => Assert.Contains(Assert.IsType<string>(item.GetString()), allowed));
    }

    private static void AssertStrictLegacyFrame(JsonElement value)
    {
        AssertWireMembers(value,
            ["protocol-version", "type", "correlation-id", "runtime-epoch", "sequence", "replay-reset-cursor", "payload"],
            "replay-reset-cursor");
        var payload = value.GetProperty("payload");
        if (value.GetProperty("type").GetString() == "session-snapshot")
        {
            AssertWireMembers(payload, ["snapshot", "bounded-history", "display-history"], "display-history");
            if (payload.GetProperty("display-history") is { ValueKind: JsonValueKind.Object } binding)
            {
                AssertWireMembers(binding, ["attachment-token", "snapshot", "promotions", "display-generation", "allocation-id"]);
                AssertWireMembers(binding.GetProperty("snapshot"),
                    ["agent-session-id", "snapshot-id", "count", "last-position", "read-timestamp"],
                    "last-position", "read-timestamp");
            }
        }
        else if (value.GetProperty("type").GetString() == "display-history-changed")
            AssertWireMembers(payload, ["attachment-token", "snapshot-id", "rows", "action", "old-index", "new-index", "old-count"]);
    }

    private static void AssertWireMembers(JsonElement value, string[] allowed, params string[] optional)
    {
        var actual = value.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Subset(allowed.ToHashSet(StringComparer.Ordinal), actual);
        Assert.All(allowed.Except(optional, StringComparer.Ordinal), name => Assert.Contains(name, actual));
    }
}
