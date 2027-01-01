using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, 65536)]
    [InlineData(false, 131072)]
    [InlineData(true, 65536)]
    [InlineData(true, 131072)]
    public async Task ProductionBodyRecipients_LaterNormalAttachPublishesPrivateMetadataAndKeepsIndependentExactVersions(
        bool reverse, int size)
    {
        var diagnostic = TestContext.Current.TestOutputHelper!;
        await using var wire = await CanonicalRecoveryWire.CreateAsync(_ => { });
        wire.UseReverse = reverse;
        var call = new FunctionCallContent("shared-call", "synthetic",
            new Dictionary<string, object?> { ["complete"] = new string('b', size) });
        var result = new FunctionResultContent("shared-call", new string('r', size));
        var running = new AgentChatRunningItem();
        running.Items.Add(new() { Role = ChatRole.Assistant, Contents = [call, result] });
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire,
            normalProductionRequests: true, prepareRuntime: async runtime =>
            {
                var producer = Assert.IsType<AgentChat>(runtime.Chat);
                await producer.History.WaitForProjectionCapacityAsync();
                using (AgentChatProjectionBatch.Begin()) producer.RunningItems.Add(running);
                await producer.History.WaitForProjectionCapacityAsync();
            });
        var producer = Assert.IsType<AgentChat>(fixture.Runtime.Chat);
        var canonical = Assert.IsType<AgentChatPresentationSource>(
            producer.GetService(typeof(IAgentChatPresentationSource)));
        var first = fixture.Remote;
        var firstRun = Assert.Single(first.RunningItems);
        var firstSource = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
            first.GetService(typeof(IAgentChatPresentationSource)));
        using var firstOutput = new ChatOutputHtmlModel("multiple-private-cuts", () => true,
            [], first.RunningItems, () => false, new RecordingChatOutputHtmlSink(), deferLiveToolFormatting: true);
        await firstOutput.AttachDisplayHistoryAsync(firstSource);
        await firstOutput.DisplayHistoryHydrated;
        var originalGraph = firstOutput.GraphRetirement;
        var originalSlots = firstOutput.HistorySlots.ToArray();
        var beforeSource = fixture.Runtime.GlobalMainSerializedUtf8Bytes;
        var beforeReplay = fixture.Runtime.Replay.MaterializedFrameUtf8Bytes;
        var beforeCursor = fixture.Runtime.Replay.HighWaterMark;
        var beforeWire = wire.TransportWork;
        var production = Assert.IsType<ProductionRecoveryFixture>(fixture.Owner);
        await using var viewer = await production.AttachViewerAsync();
        var second = Assert.IsType<RemoteAgentChat>(viewer.AgentChat);
        await first.DrainAdmittedFramesAsync();
        await second.DrainAdmittedFramesAsync();
        var sourceBytes = fixture.Runtime.GlobalMainSerializedUtf8Bytes - beforeSource;
        var replayBytes = fixture.Runtime.Replay.MaterializedFrameUtf8Bytes - beforeReplay;
        var wireBytes = wire.TransportWork.Bytes - beforeWire.Bytes;
        var attachFrame = Assert.Single(fixture.Runtime.Replay.ReadAfter(new()
            { Epoch = fixture.Runtime.Epoch, Sequence = beforeCursor }).Frames,
            frame => frame.Type == "session-snapshot");
        var liveAttachBytes = AssertLiveSnapshotBodies(attachFrame);
        diagnostic.WriteLine($"later-attach reverse={reverse} size={size} source={sourceBytes} replay={replayBytes} wire={wireBytes} authorized={liveAttachBytes}");
        Assert.Equal(0, fixture.Runtime.CompleteSnapshotRunningRows);
        Assert.InRange(sourceBytes - liveAttachBytes, 1, 16384);
        Assert.InRange(replayBytes - liveAttachBytes, 1, 16384);
        Assert.InRange(wireBytes - liveAttachBytes, 1, 32768);
        Assert.Same(firstRun, Assert.Single(first.RunningItems));
        Assert.Same(originalGraph, firstOutput.GraphRetirement);
        for (var index = 0; index < originalSlots.Length; index++)
        {
            Assert.Same(originalSlots[index], firstOutput.HistorySlots[index]);
            Assert.Same(originalSlots[index].Model, firstOutput.HistorySlots[index].Model);
            Assert.Same(originalSlots[index].Group, firstOutput.HistorySlots[index].Group);
        }
        var firstBodies = Assert.IsAssignableFrom<IAgentToolBodySource>(firstSource);
        var secondBodies = Assert.IsAssignableFrom<IAgentToolBodySource>(
            second.GetService(typeof(IAgentChatPresentationSource)));
        await using var firstReader = firstBodies.RetainToolBodyOwner(referencesOnly: true);
        await using var secondReader = secondBodies.RetainToolBodyOwner(referencesOnly: true);
        static AgentDisplayToolPayloadReference[] References(RemoteAgentChat remote) =>
            Assert.Single(Assert.Single(remote.RunningItems).Items).Contents.Select(content =>
                Assert.IsType<AgentDisplayToolPayloadReference>(
                    AgentDisplayHistorySerialization.LazyPayloadReference(content))).ToArray();
        var firstOriginal = References(first);
        var secondOriginal = References(second);
        Assert.NotEqual(firstOriginal[0].OriginId, secondOriginal[0].OriginId);
        Assert.NotEqual(fixture.Client.CanonicalAttachmentGeneration, second.RestartClient.CanonicalAttachmentGeneration);
        var secondRun = Assert.Single(second.RunningItems);
        var beforeRefresh = fixture.Runtime.GlobalMainSerializedUtf8Bytes;
        var refreshed = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkpointed = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshGate = new object();
        AgentSessionServerFrame? addressedRefresh = null;
        List<AgentSessionServerFrame> checkpoints = [];
        void MatchCheckpoint()
        {
            if (addressedRefresh is not { } expected) return;
            foreach (var frame in checkpoints)
                if (frame.Sequence == expected.Sequence && frame.RuntimeEpoch == expected.RuntimeEpoch)
                {
                    checkpointed.TrySetResult(frame);
                    break;
                }
        }
        void ObserveRefresh(object? sender, AgentSessionServerFrame frame)
        {
            if (frame.Type != "session-snapshot") return;
            lock (refreshGate)
            {
                addressedRefresh = frame;
                MatchCheckpoint();
                refreshed.TrySetResult(frame);
            }
        }
        void ObserveCheckpoint(object? sender, AgentSessionServerFrame frame)
        {
            if (frame.Type != "projection-checkpoint") return;
            lock (refreshGate)
            {
                // The preceding attach's checkpoint can still be on the other recipient's wire.
                checkpoints.Add(frame);
                MatchCheckpoint();
            }
        }
        second.RestartClient.FrameReceived += ObserveRefresh;
        fixture.Client.FrameReceived += ObserveCheckpoint;
        long liveRefreshBytes;
        try
        {
            await fixture.Runtime.PublishToolBodySnapshotAsync(second.RestartClient.AttachmentToken!,
                TestContext.Current.CancellationToken);
            var snapshotFrame = await refreshed.Task.WaitAsync(TestContext.Current.CancellationToken);
            var checkpointFrame = await checkpointed.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(snapshotFrame.Sequence, checkpointFrame.Sequence);
            Assert.Equal(snapshotFrame.RuntimeEpoch, checkpointFrame.RuntimeEpoch);
            Assert.Null(checkpointFrame.ToolBodyGrant);
            Assert.Null(checkpointFrame.LiveToolBodies);
            // An unchanged cut may reuse the admitted live bodies.
            liveRefreshBytes = snapshotFrame.LiveToolBodies is { Length: > 0 }
                ? AssertLiveSnapshotBodies(snapshotFrame) : 0;
            await first.DrainAdmittedFramesAsync();
            await second.DrainAdmittedFramesAsync();
            Assert.True(first.IsConnected);
            Assert.True(second.IsConnected);
        }
        finally
        {
            second.RestartClient.FrameReceived -= ObserveRefresh;
            fixture.Client.FrameReceived -= ObserveCheckpoint;
        }
        var refreshBytes = fixture.Runtime.GlobalMainSerializedUtf8Bytes - beforeRefresh;
        diagnostic.WriteLine($"later-refresh reverse={reverse} size={size} source={refreshBytes}");
        Assert.Equal(0, fixture.Runtime.CompleteSnapshotRunningRows);
        Assert.InRange(refreshBytes - liveRefreshBytes, 1, 16384);
        Assert.Equal(firstOriginal, References(first));
        Assert.Equal(secondOriginal, References(second));
        Assert.Same(firstRun, Assert.Single(first.RunningItems));
        Assert.Same(secondRun, Assert.Single(second.RunningItems));
        using var firstCall = firstReader.RetainReference(firstOriginal[0]);
        using var firstResult = firstReader.RetainReference(firstOriginal[1]);
        using var secondCall = secondReader.RetainReference(secondOriginal[0]);
        using var secondResult = secondReader.RetainReference(secondOriginal[1]);
        await Assert.ThrowsAsync<RemoteAgentProtocolException>(() =>
            firstReader.ReadAsync(secondOriginal[0], TestContext.Current.CancellationToken));
        AIContent[] expected = [call, result];
        for (var revision = 0; revision < 24; revision++)
        {
            var observed = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstObserved = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe(object? sender, AgentSessionServerFrame frame)
            {
                if (frame.Type == "streaming-updated") observed.TrySetResult(frame);
            }
            void ObserveFirst(object? sender, AgentSessionServerFrame frame)
            {
                if (frame.Type == "streaming-updated") firstObserved.TrySetResult(frame);
            }
            second.RestartClient.FrameReceived += Observe;
            fixture.Client.FrameReceived += ObserveFirst;
            try
            {
                expected =
                [
                    new FunctionCallContent(call.CallId, call.Name,
                        new Dictionary<string, object?> { ["complete"] = $"revision-{revision}:" + new string('c', size) }),
                    new FunctionResultContent(call.CallId, $"revision-{revision}:" + new string('s', size)),
                ];
                using (AgentChatProjectionBatch.Begin())
                    running.Items[0] = running.Items[0] with { Contents = expected };
                var secondFrame = await observed.Task.WaitAsync(TestContext.Current.CancellationToken);
                var firstFrame = await firstObserved.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.Equal(firstFrame.Sequence, secondFrame.Sequence);
                Assert.Equal(firstFrame.RuntimeEpoch, secondFrame.RuntimeEpoch);
                await first.DrainAdmittedFramesAsync();
                await second.DrainAdmittedFramesAsync();
                await fixture.Client.ToolBodies.DrainReferencesAsync();
                await second.RestartClient.ToolBodies.DrainReferencesAsync();
                Assert.InRange(canonical.PrivateToolPayloadOwnership.Records, 4, 8);
                Assert.True(first.IsConnected);
                Assert.True(second.IsConnected);
            }
            finally
            {
                second.RestartClient.FrameReceived -= Observe;
                fixture.Client.FrameReceived -= ObserveFirst;
            }
        }
        var firstCurrent = References(first);
        var secondCurrent = References(second);
        diagnostic.WriteLine("later-attach complete frozen/current reads enter");
        for (var index = 0; index < 2; index++)
        {
            AIContent original = index == 0 ? call : result;
            var reads = await Task.WhenAll(
                firstReader.ReadAsync(firstOriginal[index], TestContext.Current.CancellationToken),
                secondReader.ReadAsync(secondOriginal[index], TestContext.Current.CancellationToken),
                firstReader.ReadAsync(firstCurrent[index], TestContext.Current.CancellationToken),
                secondReader.ReadAsync(secondCurrent[index], TestContext.Current.CancellationToken));
            Assert.Equal(JsonSerializer.Serialize(original, AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(reads[0], AIJsonUtilities.DefaultOptions));
            Assert.Equal(JsonSerializer.Serialize(original, AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(reads[1], AIJsonUtilities.DefaultOptions));
            Assert.Equal(JsonSerializer.Serialize(expected[index], AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(reads[2], AIJsonUtilities.DefaultOptions));
            Assert.Equal(JsonSerializer.Serialize(expected[index], AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(reads[3], AIJsonUtilities.DefaultOptions));
        }
        firstCall.Dispose();
        diagnostic.WriteLine("later-attach complete frozen/current reads returned");
        firstResult.Dispose();
        secondCall.Dispose();
        secondResult.Dispose();
        await firstReader.DisposeAsync();
        await secondReader.DisposeAsync();
        await fixture.Client.ToolBodies.DrainReferencesAsync();
        await second.RestartClient.ToolBodies.DrainReferencesAsync();
        diagnostic.WriteLine($"later-attach frozen pins released bodies={canonical.PrivateToolPayloadOwnership.Records} leases={canonical.PrivateToolPayloadLeaseOwnership.Records}");
        Assert.Equal(2, canonical.PrivateToolPayloadOwnership.Records);
        Assert.Equal(8, canonical.PrivateToolPayloadLeaseOwnership.Records);
        await second.DisposeAsync();
        await viewer.DisposeAsync();
        await first.DrainAdmittedFramesAsync();
        Assert.Equal(2, canonical.PrivateToolPayloadOwnership.Records);
        Assert.Equal(4, canonical.PrivateToolPayloadLeaseOwnership.Records);
        firstOutput.Dispose();
        await firstOutput.HistoryProjectionSettled;
        await first.DisposeAsync();
        Assert.Equal(0, canonical.PrivateToolPayloadOwnership.Records);
        Assert.Equal(0, canonical.PrivateToolPayloadLeaseOwnership.Records);

        long AssertLiveSnapshotBodies(AgentSessionServerFrame frame)
        {
            var bodies = Assert.IsType<RemoteLiveToolBody[]>(frame.LiveToolBodies);
            var expectedBodies = new AIContent[] { call, result };
            Assert.Equal(expectedBodies.Length, bodies.Length);
            foreach (var expectedBody in expectedBodies)
                Assert.Contains(bodies, body =>
                    JsonSerializer.Serialize(expectedBody, AIJsonUtilities.DefaultOptions) ==
                    JsonSerializer.Serialize(body.Content.Deserialize<AIContent>(AIJsonUtilities.DefaultOptions),
                        AIJsonUtilities.DefaultOptions));
            var metadata = AgentSessionProtocolCodec.SerializeFrame(frame with { LiveToolBodies = null }).GetRawText();
            Assert.DoesNotContain(new string('b', size), metadata, StringComparison.Ordinal);
            Assert.DoesNotContain(new string('r', size), metadata, StringComparison.Ordinal);
            return System.Text.Encoding.UTF8.GetByteCount(AgentSessionProtocolCodec.SerializeFrame(frame).GetRawText())
                - System.Text.Encoding.UTF8.GetByteCount(metadata);
        }
    }
}
