using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionBodyInitial_UnobservedStartKeepsCompleteFrozenCanonicalReplayWithoutEarlyEncoding(bool reverse)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        var call = new FunctionCallContent("frozen-start", "synthetic",
            new Dictionary<string, object?> { ["complete"] = new string('b', 131072) });
        var result = new FunctionResultContent("frozen-start", new string('r', 131072));
        var row = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [call, result] };
        var expected = JsonSerializer.Serialize(row, AIJsonUtilities.DefaultOptions);
        var running = new AgentChatRunningItem();
        running.Items.Add(row);
        var tokens = JsonSerializer.Serialize(running.OwnedItems.CaptureTokens());
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire,
            normalProductionRequests: true, prepareRuntime: async runtime =>
            {
                var producer = Assert.IsType<AgentChat>(runtime.Chat);
                await producer.History.WaitForProjectionCapacityAsync();
                using (AgentChatProjectionBatch.Begin()) producer.RunningItems.Add(running);
                await producer.History.WaitForProjectionCapacityAsync();
                call.Arguments!["complete"] = "later producer mutation";
                result.Result = "later producer mutation";
            });
        var encodedBeforeReplayDemand = fixture.Runtime.Replay.MaterializedFrameUtf8Bytes;
        Assert.Equal(fixture.Runtime.GlobalMainSerializedUtf8Bytes, encodedBeforeReplayDemand);
        var startFrame = Assert.Single(fixture.Runtime.Replay.ReadAfter(new()
            { Epoch = fixture.Runtime.Epoch, Sequence = 0 }).Frames, frame => frame.Type == "streaming-started");
        var start = Assert.IsType<StreamingStartedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(startFrame));
        Assert.Equal(running.PresentationOwnerId.ToString("N"), start.RunId);
        Assert.Equal(tokens, JsonSerializer.Serialize(start.Tokens));
        Assert.Equal(expected, JsonSerializer.Serialize(start.Item, AIJsonUtilities.DefaultOptions));
        Assert.Equal(expected, JsonSerializer.Serialize(Assert.Single(start.Items!), AIJsonUtilities.DefaultOptions));
        var encodedAfterReplayDemand = fixture.Runtime.Replay.MaterializedFrameUtf8Bytes;
        Assert.True(encodedAfterReplayDemand > encodedBeforeReplayDemand);
        _ = fixture.Runtime.Replay.ReadAfter(new() { Epoch = fixture.Runtime.Epoch, Sequence = 0 });
        Assert.Equal(encodedAfterReplayDemand, fixture.Runtime.Replay.MaterializedFrameUtf8Bytes);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionBodyInitial_ForeignPrivateSnapshotKeepsSequenceWithoutOriginOrReset(bool reverse)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        var initial = Assert.Single(fixture.Runtime.Replay.ReadAfter(new()
            { Epoch = fixture.Runtime.Epoch, Sequence = fixture.Runtime.Replay.HighWaterMark - 1 }).Frames,
            frame => frame.Type == "session-snapshot");
        Assert.NotNull(((SessionSnapshotEvent)AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(initial)).ToolBodies);
        var frames = System.Threading.Channels.Channel.CreateUnbounded<JsonElement>();
        var channel = new Moq.Mock<IMessageChannel>();
        channel.SetupGet(value => value.Writer).Returns(frames.Writer);
        channel.SetupGet(value => value.Reader).Returns(frames.Reader);
        await using var other = fixture.Runtime.Attach(new()
        {
            AttachmentToken = Guid.NewGuid().ToString("N"), Channel = channel.Object,
            AttachmentGenerationId = Guid.NewGuid(),
        });
        var privateReset = initial with
        {
            ReplayResetCursor = new() { Epoch = initial.RuntimeEpoch, Sequence = 0 },
        };
        var projected = other.ProjectFrame(privateReset);
        Assert.Equal("projection-checkpoint", projected.Type);
        Assert.Equal(initial.Sequence, projected.Sequence);
        Assert.Equal(initial.RuntimeEpoch, projected.RuntimeEpoch);
        Assert.Null(projected.ReplayResetCursor);
        Assert.Null(projected.ToolBodyGrant);
        var serialized = AgentSessionProtocolCodec.SerializeFrame(projected);
        Assert.Equal(serialized.GetRawText(), AgentSessionProtocolCodec.SerializeFrame(
            AgentSessionProtocolCodec.DeserializeFrame(serialized)).GetRawText());
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, 128, 131072)]
    [InlineData(false, 256, 131072)]
    [InlineData(false, 128, 262144)]
    [InlineData(true, 128, 131072)]
    [InlineData(true, 256, 131072)]
    [InlineData(true, 128, 262144)]
    public async Task ProductionBodyInitial_FirstPrivateSnapshotSerializesMetadataBeforeGlobalReplay(
        bool reverse, int count, int size)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        var call = new FunctionCallContent("normal-first-cut", "synthetic",
            new Dictionary<string, object?> { ["complete"] = new string('b', size) });
        var result = new FunctionResultContent("normal-first-cut", new string('r', size));
        var running = new AgentChatRunningItem();
        running.Items.Add(new() { Role = ChatRole.Assistant, Contents = [call, result] });
        var messages = Enumerable.Range(0, count).Select(index => new ChatMessage(ChatRole.User,
            $"complete ordinary row {index:D4}")).ToArray();
        long precedingProducerBytes = 0;
        long precedingReplayBytes = 0;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, messages,
            normalProductionRequests: true, prepareRuntime: async runtime =>
            {
                var chat = Assert.IsType<AgentChat>(runtime.Chat);
                await chat.History.WaitForProjectionCapacityAsync();
                using (AgentChatProjectionBatch.Begin()) chat.RunningItems.Add(running);
                await chat.History.WaitForProjectionCapacityAsync();
                precedingProducerBytes = runtime.GlobalMainSerializedUtf8Bytes;
                precedingReplayBytes = runtime.Replay.MaterializedFrameUtf8Bytes;
            });
        Assert.Equal(0, fixture.Runtime.CompleteSnapshotRunningRows);
        Assert.Equal(precedingProducerBytes, precedingReplayBytes);
        var firstReplayBytes = fixture.Runtime.Replay.MaterializedFrameUtf8Bytes;
        Assert.Equal(fixture.Runtime.GlobalMainSerializedUtf8Bytes, firstReplayBytes);
        var initial = Assert.Single(fixture.Runtime.Replay.ReadAfter(new()
            { Epoch = fixture.Runtime.Epoch, Sequence = fixture.Runtime.Replay.HighWaterMark - 1 }).Frames,
            frame => frame.Type == "session-snapshot");
        Assert.Equal(firstReplayBytes, fixture.Runtime.Replay.MaterializedFrameUtf8Bytes);
        var encoded = AgentSessionProtocolCodec.SerializeFrame(initial).GetRawText();
        var metadata = AgentSessionProtocolCodec.SerializeFrame(initial with { LiveToolBodies = null }).GetRawText();
        Assert.DoesNotContain(new string('b', size), metadata, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('r', size), metadata, StringComparison.Ordinal);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(encoded), fixture.Runtime.GlobalSnapshotSerializedUtf8Bytes);
        var owner = Assert.Single(fixture.Remote.RunningItems);
        Assert.Equal(running.PresentationOwnerId, owner.PresentationOwnerId);
        Assert.Equal(JsonSerializer.Serialize(running.OwnedItems.CaptureTokens()),
            JsonSerializer.Serialize(owner.OwnedItems.CaptureTokens()));
        var source = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
            fixture.Remote.GetService(typeof(IAgentChatPresentationSource)));
        var sink = new RecordingChatOutputHtmlSink();
        using var output = new ChatOutputHtmlModel("first-private-cut", () => true,
            [], fixture.Remote.RunningItems, () => false, sink, deferLiveToolFormatting: true);
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        await output.DrainHistoryAsync();
        Assert.Equal(count, output.LogicalHistoryCount);
        var beforeDemand = sink.Commands.Select(command => JsonSerializer.Serialize(command)).ToArray();
        var beforeDemandWire = wire.TransportWork;
        var commandBytes = beforeDemand.Sum(command => (long)System.Text.Encoding.UTF8.GetByteCount(command));
        var displayReads = wire.DisplayReadRequests.Count;
        var hydrated = await output.CaptureCanonicalDisplayHistoryAsync();
        Assert.Equal(displayReads, wire.DisplayReadRequests.Count);
        Assert.Equal(fixture.History.Select(item => JsonSerializer.Serialize(item, AIJsonUtilities.DefaultOptions)),
            hydrated.Select(item => JsonSerializer.Serialize(item, AIJsonUtilities.DefaultOptions)));
        Assert.DoesNotContain(beforeDemand, command => command.Contains(new string('b', size), StringComparison.Ordinal));
        Assert.DoesNotContain(beforeDemand, command => command.Contains(new string('r', size), StringComparison.Ordinal));
        var references = Assert.Single(owner.Items).Contents.Select(content =>
            Assert.IsType<AgentDisplayToolPayloadReference>(AgentDisplayHistorySerialization.LazyPayloadReference(content))).ToArray();
        var deliveries = Assert.IsType<RemoteLiveToolBody[]>(initial.LiveToolBodies);
        var expectedBodies = new AIContent[] { call, result };
        Assert.Equal(expectedBodies.Length, deliveries.Length);
        var projected = Assert.Single(owner.Items).Contents;
        for (var index = 0; index < expectedBodies.Length; index++)
        {
            var capture = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(projected[index]));
            var delivery = Assert.Single(deliveries, body => body.Reference == references[index]);
            Assert.Equal(references[index], capture.Reference);
            Assert.Equal(capture.Version, delivery.CaptureVersion);
            Assert.True(delivery.CaptureVersion > 0);
            Assert.Equal(JsonSerializer.Serialize(expectedBodies[index], AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(delivery.Content.Deserialize<AIContent>(AIJsonUtilities.DefaultOptions),
                    AIJsonUtilities.DefaultOptions));
        }
        var markers = sink.Commands.SelectMany(command => System.Text.RegularExpressions.Regex.Matches(
            command.Content ?? "", "id=\"([^\"]+)-lazy\" data-live-tool-payload data-display-tool-payload=\"([^\"]+)\"")
            .Cast<System.Text.RegularExpressions.Match>())
            .Select(match => (Target: match.Groups[1].Value, Capture:
                JsonSerializer.Deserialize<ChatOutputLazyToolBody.LiveCapture>(
                    System.Net.WebUtility.HtmlDecode(match.Groups[2].Value))!))
            .Distinct().ToArray();
        foreach (var delivery in deliveries)
        {
            var marker = Assert.Single(markers, item => item.Capture.Reference == delivery.Reference);
            Assert.Equal(delivery.CaptureVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                marker.Capture.Version);
            await output.FormatLiveToolBodyAsync(marker.Target, marker.Capture);
        }
        var inspectorOptions = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" };
        foreach (var content in new AIContent[] { call, result })
            Assert.Contains(sink.Commands, command => command.ToolPatch?.InspectorJson ==
                JsonSerializer.Serialize(content, inspectorOptions) && command.ToolPatch.DisplayFailureHtml is null);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"FIRST CUT reverse={reverse}; N={count}; body={size}; preceding producer MAIN UTF8={precedingProducerBytes}; " +
            $"preceding replay UTF8={precedingReplayBytes}; first replay UTF8={firstReplayBytes}; " +
            $"all global MAIN UTF8={fixture.Runtime.GlobalMainSerializedUtf8Bytes}; snapshot UTF8={fixture.Runtime.GlobalSnapshotSerializedUtf8Bytes}; " +
            $"wire before demand={beforeDemandWire}; wire after demand={wire.TransportWork}; " +
            $"GUI commands={beforeDemand.Length}; GUI command UTF8={commandBytes}");
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    public async Task ProductionBodyInitial_TerminalModelWaitsForActualCarrierRetirement(bool reverse, int holdStage)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        Assert.True(fixture.Client.HasToolBodyGrant);
        var source = Assert.IsType<AgentChatPresentationSource>(
            fixture.Runtime.Chat.GetService(typeof(IAgentChatPresentationSource)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalReceipt = new TaskCompletionSource<AgentSessionMainDeliveryStamp>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        long terminalOrdinal = 0;
        void ObserveMain(object? sender, AgentSessionServerFrame frame)
        {
            if (frame.Type == "session-terminal")
                Volatile.Write(ref terminalOrdinal, frame.MainDelivery!.Ordinal);
        }
        fixture.Client.FrameReceived += ObserveMain;
        fixture.Client.MainDeliveryAcknowledged = stamp =>
        {
            wire.Observe($"terminal client receipt: nonce={stamp.Nonce}; through={stamp.Ordinal}");
            if (stamp.Ordinal == Volatile.Read(ref terminalOrdinal)) terminalReceipt.TrySetResult(stamp);
        };
        void ObserveFrame(string stage, JsonElement frame)
        {
            var type = frame.GetProperty("type").GetString();
            if (type == "channel-recovery-result")
            {
                var reply = frame.GetProperty("payload").Deserialize<ChannelRecoveryControlReply>()!;
                if (reply.Result is not { } result || !result.TryGetProperty("nonce", out var nonce)) return;
                wire.Observe($"terminal reply {stage}: operation={reply.OperationId}; nonce={nonce}; through={result.GetProperty("through")}; fenced={fixture.Runtime.IsFenced}");
            }
            else if (type is "channel-close" or "channel-closed")
                wire.Observe($"terminal carrier {stage}: {type}");
        }
        wire.AfterServerFrame = frame => ObserveFrame("written", frame);
        wire.BeforeRecoveryControlAsync = async (request, token) =>
        {
            if (request.GetProperty("type").GetString() != "ack-agent-main-delivery") return;
            var acknowledgement = request.GetProperty("request")
                .Deserialize<AgentSessionMainDeliveryAcknowledgement>(AgentSessionProtocolCodec.Options)!;
            wire.Observe($"terminal acknowledgement entered: nonce={acknowledgement.Nonce}; through={acknowledgement.Through}; fenced={fixture.Runtime.IsFenced}");
            if (holdStage == 1 && fixture.Runtime.IsFenced)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                wire.Observe("terminal acknowledgement gate released");
            }
        };
        wire.BeforeServerFrameAsync = async (frame, token) =>
        {
            ObserveFrame("writing", frame);
            if (holdStage is 2 or 3)
            {
                if (frame.GetProperty("type").GetString() != "channel-recovery-result" || !fixture.Runtime.IsFenced)
                    return true;
                var reply = frame.GetProperty("payload").Deserialize<ChannelRecoveryControlReply>()!;
                if (reply.Result is not { } result || !result.TryGetProperty("nonce", out _)) return true;
                if (holdStage == 3 && result.GetProperty("through").GetInt64() != Volatile.Read(ref terminalOrdinal))
                    return true;
                wire.Observe("terminal reply gate entered");
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                wire.Observe("terminal reply gate released");
            }
            return true;
        };
        try
        {
            wire.Observe("terminal termination requested");
            var terminating = fixture.Remote.TerminateAsync(TestContext.Current.CancellationToken);
            if (holdStage != 0)
            {
                wire.Observe("terminal awaiting gate entry");
                await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
                wire.Observe("terminal test observed gate entry");
                Assert.True(fixture.Runtime.IsFenced);
                var disposing = fixture.Remote.DisposeAsync().AsTask();
                Assert.False(disposing.IsCompleted);
                release.TrySetResult();
                wire.Observe("terminal test released gate");
                await terminating;
                Assert.True(fixture.Remote.IsTerminal);
                wire.Observe("terminal termination completed");
                await disposing;
                wire.Observe("terminal model disposal completed");
            }
            else
            {
                await terminating;
                await fixture.Remote.DisposeAsync();
            }
            Assert.True(terminalReceipt.Task.IsCompletedSuccessfully);
            var received = await terminalReceipt.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(Volatile.Read(ref terminalOrdinal), received.Ordinal);
            Assert.Contains(wire.MainDeliveryRequests, request =>
                request.Nonce == received.Nonce && request.Through == received.Ordinal);
            await Assert.IsType<ProductionRecoveryFixture>(fixture.Owner).DrainReverseRecoveryControlsAsync();
            wire.Observe("terminal server CONTROL fence drained");
        }
        finally
        {
            release.TrySetResult();
            wire.BeforeRecoveryControlAsync = null;
            wire.BeforeServerFrameAsync = null;
            wire.AfterServerFrame = null;
            fixture.Client.FrameReceived -= ObserveMain;
            fixture.Client.MainDeliveryAcknowledged = null;
        }
        Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
        Assert.Equal(0, source.PrivateToolPayloadLeaseOwnership.Records);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task ProductionBodyInitial_NormalGrantOwnsFrozenBodiesAcrossCurrentBuildReattachment(
        bool reverse, bool physicalParentLoss, bool repeatedRecoveries = false)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        var call = new FunctionCallContent("normal-initial", "synthetic",
            new Dictionary<string, object?> { ["complete"] = new string('b', 131072) });
        var result = new FunctionResultContent("normal-initial", new string('r', 262144));
        var running = new AgentChatRunningItem();
        running.Items.Add(new() { Role = ChatRole.Assistant, Contents = [call, result] });
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire,
            normalProductionRequests: true, prepareRuntime: async runtime =>
            {
                var chat = Assert.IsType<AgentChat>(runtime.Chat);
                await chat.History.WaitForProjectionCapacityAsync();
                using (AgentChatProjectionBatch.Begin()) chat.RunningItems.Add(running);
                await chat.History.WaitForProjectionCapacityAsync();
            });
        Assert.True(fixture.Client.HasToolBodyGrant);
        var owner = Assert.Single(fixture.Remote.RunningItems);
        Assert.Equal(running.PresentationOwnerId, owner.PresentationOwnerId);
        var references = Assert.Single(owner.Items).Contents.Select(content =>
            Assert.IsType<AgentDisplayToolPayloadReference>(AgentDisplayHistorySerialization.LazyPayloadReference(content))).ToArray();
        Assert.Null(Assert.IsType<FunctionCallContent>(owner.Items[0].Contents[0]).Arguments);
        Assert.Null(Assert.IsType<FunctionResultContent>(owner.Items[0].Contents[1]).Result);
        var source = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
            fixture.Remote.GetService(typeof(IAgentChatPresentationSource)));
        await using var bodies = Assert.IsAssignableFrom<IAgentToolBodySource>(source)
            .RetainToolBodyOwner(referencesOnly: true);
        using var frozenCall = bodies.RetainReference(references[0]);
        using var frozenResult = bodies.RetainReference(references[1]);
        var expected = new AIContent[] { call, result }
            .Select(content => JsonSerializer.Serialize(content, AIJsonUtilities.DefaultOptions)).ToArray();
        async Task AssertCompleteBodiesAsync()
        {
            for (var index = 0; index < references.Length; index++)
                Assert.Equal(expected[index], JsonSerializer.Serialize(
                    await bodies.ReadAsync(references[index], TestContext.Current.CancellationToken),
                    AIJsonUtilities.DefaultOptions));
        }
        await AssertCompleteBodiesAsync();
        var originalGeneration = fixture.Client.CanonicalAttachmentGeneration;
        var originalReads = wire.DisplayReadRequests.Count;
        if (physicalParentLoss) await fixture.ReconnectAcrossParentLossAsync();
        else await fixture.ReconnectAcrossReplayGapAsync();
        await fixture.Remote.DrainAdmittedFramesAsync();
        Assert.NotEqual(originalGeneration, fixture.Client.CanonicalAttachmentGeneration);
        Assert.Same(owner, Assert.Single(fixture.Remote.RunningItems));
        await AssertCompleteBodiesAsync();
        Assert.All(wire.DisplayReadRequests.Skip(originalReads), request =>
        {
            Assert.Equal(fixture.Client.CanonicalAttachmentGeneration, request.Identity.AttachmentGenerationId);
            Assert.Equal(references[0].OriginId, request.Identity.SnapshotId);
        });
        var local = Assert.IsType<AgentChatPresentationSource>(fixture.Runtime.Chat.GetService(typeof(IAgentChatPresentationSource)));
        Assert.Equal(0, local.PrivateToolPayloadCaptures);
        Assert.Equal(2, local.PrivateToolPayloadOwnership.Records);
        var chat = Assert.IsType<AgentChat>(fixture.Runtime.Chat);
        for (var revision = 0; revision < 24; revision++)
        {
            AIContent[] changed =
            [
                new FunctionCallContent(call.CallId, call.Name,
                    new Dictionary<string, object?> { ["complete"] = $"revision-{revision}:" + new string('c', 131072) }),
                new FunctionResultContent(call.CallId, $"revision-{revision}:" + new string('s', 262144)),
            ];
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void ObserveUpdate(object? sender, AgentSessionServerFrame frame)
            {
                if (frame.Type == "streaming-updated") received.TrySetResult();
            }
            fixture.Client.FrameReceived += ObserveUpdate;
            try
            {
                await chat.History.WaitForProjectionCapacityAsync();
                using (AgentChatProjectionBatch.Begin())
                    running.Items[0] = running.Items[0] with { Contents = changed };
                await received.Task.WaitAsync(TestContext.Current.CancellationToken);
                await fixture.Remote.DrainAdmittedFramesAsync();
                await fixture.Client.ToolBodies.DrainReferencesAsync();
                Assert.Same(owner, Assert.Single(fixture.Remote.RunningItems));
                if (repeatedRecoveries)
                {
                    await fixture.Remote.DrainCanonicalRecoveryAsync();
                    await fixture.Client.ToolBodies.DrainReferencesAsync();
                    var bank = await fixture.Runtime.OpenToolBodyOriginAsync(fixture.Client.AttachmentToken!,
                        TestContext.Current.CancellationToken);
                    var model = Assert.Single(owner.Items).Contents
                        .Select(AgentDisplayHistorySerialization.LazyPayloadReference).ToHashSet();
                    Assert.All(fixture.Client.ToolBodies.CaptureReferenceOwnership(), state =>
                    {
                        Assert.Equal(0, state.RecoveryOwners);
                        Assert.True(model.Contains(state.Reference) || references.Contains(state.Reference));
                    });
                    var versions = bank.CaptureVersionOwnership();
                    foreach (var version in versions.Where(version =>
                        !model.Contains(version.Reference) && !references.Contains(version.Reference)))
                    {
                        Assert.False(version.Current);
                        Assert.False(version.Pending);
                        Assert.True(version.ReleasedThrough >= version.PublishedThrough);
                        Assert.Contains(version.RecoverySequences, fixture.Runtime.Replay.Retains);
                    }
                    var atomicPublicationBytes = versions.Where(version => model.Contains(version.Reference))
                        .Sum(version => version.Bytes);
                    Assert.InRange(versions.Where(version => !version.Current).Sum(version => version.Bytes),
                        0, 8 * 1024 * 1024 + atomicPublicationBytes);
                    Assert.Equal(versions.Length, local.PrivateToolPayloadOwnership.Records);
                }
                else Assert.InRange(local.PrivateToolPayloadOwnership.Records, 2, 4);
                var current = Assert.Single(owner.Items).Contents;
                for (var index = 0; index < current.Count; index++)
                    Assert.Equal(JsonSerializer.Serialize(changed[index], AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(await bodies.ReadAsync(
                            AgentDisplayHistorySerialization.LazyPayloadReference(current[index])!,
                            TestContext.Current.CancellationToken), AIJsonUtilities.DefaultOptions));
            }
            finally { fixture.Client.FrameReceived -= ObserveUpdate; }
            if (repeatedRecoveries && revision % 4 == 3)
            {
                if (physicalParentLoss) await fixture.ReconnectAcrossParentLossAsync();
                else await fixture.ReconnectAcrossReplayGapAsync();
                await fixture.Remote.DrainAdmittedFramesAsync();
                Assert.Same(owner, Assert.Single(fixture.Remote.RunningItems));
            }
        }
        await AssertCompleteBodiesAsync();
        frozenCall.Dispose();
        frozenResult.Dispose();
        await fixture.Client.ToolBodies.DrainReferencesAsync();
        Assert.Equal(2, local.PrivateToolPayloadOwnership.Records);
        await bodies.DisposeAsync();
        await fixture.Remote.DisposeAsync();
        Assert.Equal(0, local.PrivateToolPayloadOwnership.Records);
        Assert.Equal(0, local.PrivateToolPayloadLeaseOwnership.Records);
        wire.ObserveSocketOwners($"body-pressure reverse={reverse} physical={physicalParentLoss} repeated={repeatedRecoveries}");
        await fixture.DisposeAsync();
        await wire.DisposeAsync();
        var sockets = wire.SocketOwners;
        Assert.Equal(0, sockets.Pending);
        Assert.Equal(sockets.Attempts, sockets.Clients + sockets.Failed);
        Assert.Equal(sockets.Failed, sockets.FailedClosed);
        Assert.Equal(sockets.Clients, sockets.RetiredClients);
        Assert.Equal(sockets.Servers, sockets.RetiredServers);
        Assert.Equal(0, sockets.Reads);
        Assert.Equal(0, sockets.Writes);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, true)]
    public Task ProductionBodySnapshot_ActualRuntimeCutReachesGuiOriginReader(
        bool reverse, bool replaceOrdinaryRoot, bool holdPreviousOwnerPublication, bool captureGuiAdmissionAtRetirement)
        => WithNativeToolBodySnapshotAsync(reverse, 131072, async scenario =>
        {
            var sink = new RecordingChatOutputHtmlSink();
            using var output = new ChatOutputHtmlModel([], scenario.Remote.RunningItems, () => false, sink);
            var source = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
                scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
            if (replaceOrdinaryRoot) output.AttachToolBodySource(Assert.IsAssignableFrom<IAgentToolBodySource>(source));
            else
            {
                await output.AttachDisplayHistoryAsync(source);
                await output.DisplayHistoryHydrated;
            }
            await using var first = replaceOrdinaryRoot
                ? await source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken) : null;
            var owner = Assert.Single(scenario.Remote.RunningItems);
            var frameBytes = await scenario.PublishCutAsync();
            Assert.Same(owner, Assert.Single(scenario.Remote.RunningItems));
            await output.DrainHistoryAsync();
            var references = Assert.Single(owner.Items).Contents
                .Select(content => AgentDisplayHistorySerialization.LazyPayloadReference(content)!).ToArray();
            // A saved identifier alone is not ownership after the ordinary-root handoff replaces the model cut.
            await using var frozenBodies = Assert.IsAssignableFrom<IAgentToolBodySource>(source)
                .RetainToolBodyOwner(referencesOnly: true);
            using var frozenCall = frozenBodies.RetainReference(references[0]);
            using var frozenResult = frozenBodies.RetainReference(references[1]);
            async Task ReadBodiesAsync()
            {
                for (var index = 0; index < references.Length; index++)
                    await output.LoadToolBodyAsync(index == 0 ? "actual-call" : "actual-result", references[index]);
            }
            if (first is not null)
            {
                var previous = first.Snapshot.SnapshotId;
                await first.DisposeAsync();
                await using var replacement = await source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
                Assert.NotEqual(previous, replacement.Snapshot.SnapshotId);
                Assert.All(references, reference => Assert.NotEqual(replacement.Snapshot.SnapshotId, reference.OriginId));
                await ReadBodiesAsync();
            }
            else await ReadBodiesAsync();
            var patches = sink.Commands.Where(command => command.ToolPatch is not null).Select(command => command.ToolPatch!).ToArray();
            Assert.Contains(patches, patch => patch.ExpectedDisplayPayload is not null && patch.DisplayFailureHtml is null);
            var options = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" };
            foreach (var content in new AIContent[] { scenario.Call, scenario.Result })
                Assert.Contains(patches, patch => patch.InspectorJson == JsonSerializer.Serialize(content, options)
                    && patch.ExpectedDisplayPayload is not null && patch.DisplayFailureHtml is null);
            Assert.Equal(2, scenario.Ownership().Bodies);
            Assert.Equal(0, scenario.Ownership().Captures);
            TestContext.Current.TestOutputHelper!.WriteLine($"Actual metadata MAIN UTF8 bytes: {frameBytes}");
            frozenCall.Dispose();
            frozenResult.Dispose();
            if (captureGuiAdmissionAtRetirement) TestContext.Current.TestOutputHelper!.WriteLine("captured retirement: reference drain entered");
            await scenario.DrainBodyRetirementsAsync();
            if (captureGuiAdmissionAtRetirement) TestContext.Current.TestOutputHelper!.WriteLine("captured retirement: reference drain completed; output disposal entered");
            output.Dispose();
            await output.HistoryProjectionSettled;
            if (captureGuiAdmissionAtRetirement) TestContext.Current.TestOutputHelper!.WriteLine("captured retirement: original output worker settled; frozen owner disposal entered");
            await frozenBodies.DisposeAsync();
            if (captureGuiAdmissionAtRetirement) TestContext.Current.TestOutputHelper!.WriteLine("captured retirement: exercise frozen owner disposed");
        }, holdPreviousOwnerPublication, captureGuiAdmissionAtRetirement);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ProductionBodyOrigin_SignedFrozenReadsSurviveOrdinaryRootReplacement(bool reverse, bool result)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        await using var registration = await fixture.Runtime.OpenToolBodyOriginAsync(
            fixture.Client.AttachmentToken!, TestContext.Current.CancellationToken);
        var source = Assert.IsType<AgentChatPresentationSource>(fixture.Runtime.Chat.GetService(typeof(IAgentChatPresentationSource)));
        var first = await fixture.Source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
        var firstSnapshot = first.Snapshot;
        var firstPage = await first.ReadDisplayHistoryAsync(new() { Snapshot = firstSnapshot });
        AIContent content = result
            ? new FunctionResultContent("repeated", new Dictionary<string, object?> { ["complete"] = new string('b', 262144) })
            : new FunctionCallContent("repeated", "synthetic",
                new Dictionary<string, object?> { ["complete"] = new string('b', 131072) });
        var expected = JsonSerializer.Serialize(content, AIJsonUtilities.DefaultOptions);
        var prepared = AgentChatPayloadCapture.CaptureMessage(new() { Role = ChatRole.Assistant, Contents = [content] });
        var identity = new AgentDisplayToolPayloadArchive.Identity(Guid.NewGuid(), new(1), new(1), 3);
        using var owner = registration.Origin.RetainCaptured(identity, 0, prepared.Value.Contents[0]);
        var request = new ReadAgentDisplayToolPayloadRequest
        {
            AgentSessionId = firstSnapshot.AgentSessionId, Payload = owner.Reference,
        };
        async Task<string> ReadAsync() => JsonSerializer.Serialize(
            (await fixture.Client.ReadToolBodyAsync(registration.Binding, request, TestContext.Current.CancellationToken))
                .Deserialize<AIContent>(AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions);
        Assert.Equal(expected, await ReadAsync());
        var original = Assert.Single(wire.DisplayReadRequests, value => value.Identity.SnapshotId == registration.Origin.Id);
        Assert.Equal(registration.Binding.ReadOrigin.AllocationId, original.Identity.AllocationId);
        Assert.Equal(registration.Binding.RuntimeEpoch, original.Identity.RuntimeEpoch);
        await first.DisposeAsync();
        await using var next = await fixture.Source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
        Assert.NotEqual(firstSnapshot.SnapshotId, next.Snapshot.SnapshotId);
        var nextPage = await next.ReadDisplayHistoryAsync(new() { Snapshot = next.Snapshot });
        Assert.Equal(firstPage.Messages.Select(row => JsonSerializer.Serialize(row, AIJsonUtilities.DefaultOptions)),
            nextPage.Messages.Select(row => JsonSerializer.Serialize(row, AIJsonUtilities.DefaultOptions)));
        Assert.Equal(expected, await ReadAsync());
        if (content is FunctionCallContent call) call.Arguments!["complete"] = "changed";
        else ((FunctionResultContent)content).Result = "changed";
        using var changed = registration.Origin.RetainCaptured(identity with { Revision = 4 }, 0,
            AgentChatPayloadCapture.Capture(content).Value);
        var changedRead = await fixture.Client.ReadToolBodyAsync(registration.Binding,
            request with { Payload = changed.Reference }, TestContext.Current.CancellationToken);
        Assert.Equal(JsonSerializer.Serialize(content, AIJsonUtilities.DefaultOptions),
            JsonSerializer.Serialize(changedRead.Deserialize<AIContent>(AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions));
        Assert.Equal(expected, await ReadAsync());
        Assert.Equal(0, source.PrivateToolPayloadCaptures);
        Assert.Equal(2, source.PrivateToolPayloadOwnership.Records);
        Assert.Equal(0, fixture.Client.ReadResultOwnership.Records);
        Assert.Equal(0, fixture.Client.UnprovenCanonicalQueryCount);
        Assert.All(wire.DisplayReadRequests.Where(value => value.Identity.SnapshotId == registration.Origin.Id),
            value => Assert.Equal(DisplayHistoryOperation.Tool, value.Operation));
        Assert.Contains(wire.RetirementRequests, value => value.Identity.SnapshotId == registration.Origin.Id);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionBodyOrigin_ReadReauthorizesCurrentPolicyAndDoesNotRetryDenial(bool reverse)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        var production = Assert.IsType<ProductionRecoveryFixture>(fixture.Owner);
        await using var registration = await fixture.Runtime.OpenToolBodyOriginAsync(
            fixture.Client.AttachmentToken!, TestContext.Current.CancellationToken);
        using var owner = registration.Origin.RetainCaptured(
            new(Guid.NewGuid(), new(1), new(1), 1), 0,
            AgentChatPayloadCapture.Capture(new FunctionCallContent("same", "synthetic",
                new Dictionary<string, object?> { ["complete"] = "exact" })).Value);
        var request = new ReadAgentDisplayToolPayloadRequest
        {
            AgentSessionId = fixture.Runtime.SessionId, Payload = owner.Reference,
        };
        await fixture.Client.ReadToolBodyAsync(registration.Binding, request, TestContext.Current.CancellationToken);
        var reads = wire.DisplayReadRequests.Count;
        var denied = 0;
        wire.BeforeChannelOpenAsync = async open =>
        {
            if (open.GetProperty("type").GetString() == "read-agent-canonical-display") denied++;
            // Restore only for the separately authenticated actual-owner retirement, not the read.
            if (open.GetProperty("type").GetString() == "retire-agent-canonical-control")
                await production.SetCallerAuthorizationAsync(allowed: true);
        };
        try
        {
            await production.SetCallerAuthorizationAsync(allowed: false);
            var failure = await Assert.ThrowsAsync<RemoteAgentSessionException>(() => fixture.Client.ReadToolBodyAsync(
                registration.Binding, request, TestContext.Current.CancellationToken));
            Assert.Equal("not-found", failure.Code);
            Assert.False(failure.IsRetryable);
            Assert.Equal(1, denied);
            Assert.Equal(reads, wire.DisplayReadRequests.Count);
            Assert.Equal(0, fixture.Client.UnprovenCanonicalQueryCount);
        }
        finally
        {
            wire.BeforeChannelOpenAsync = null;
            await production.SetCallerAuthorizationAsync(allowed: true);
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionBodyOrigin_CancellationWaitsForActualSignedReadOwnerAndPublicationRetirement(bool reverse)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        await using var registration = await fixture.Runtime.OpenToolBodyOriginAsync(
            fixture.Client.AttachmentToken!, TestContext.Current.CancellationToken);
        using var owner = registration.Origin.RetainCaptured(
            new(Guid.NewGuid(), new(1), new(1), 1), 0,
            AgentChatPayloadCapture.Capture(new FunctionResultContent("same", "complete")).Value);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime.BeforeDisplayToolReadAsync = async (_, token) =>
        {
            using var cancellation = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
            token.ThrowIfCancellationRequested();
        };
        using var cancellation = new CancellationTokenSource();
        var reading = fixture.Client.ReadToolBodyAsync(registration.Binding, new()
        {
            AgentSessionId = fixture.Runtime.SessionId, Payload = owner.Reference,
        }, cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            cancellation.Cancel();
            await cancelled.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(reading.IsCompleted);
            var retiring = registration.DisposeAsync().AsTask();
            Assert.False(retiring.IsCompleted);
            owner.Dispose();
            Assert.False(retiring.IsCompleted);
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
            await retiring;
            Assert.Equal(0, fixture.Client.ReadResultOwnership.Records);
            Assert.Equal(0, fixture.Client.UnprovenCanonicalQueryCount);
        }
        finally
        {
            release.TrySetResult();
            owner.Dispose();
            fixture.Runtime.BeforeDisplayToolReadAsync = null;
        }
    }
}
