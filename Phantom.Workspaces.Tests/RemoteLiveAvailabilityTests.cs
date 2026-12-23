using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaFact(Timeout = 30000)]
    public async Task ProductionLive_OversizedBodyOwnsEveryAdmissionPermitWhileProjectionBlocked()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        await fixture.Remote.DrainAdmittedFramesAsync();
        var bodyAdmitted = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var admissionBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Client.FrameReceived += (_, frame) =>
        {
            if (frame.LiveToolBodies is { Length: > 0 }) bodyAdmitted.TrySetResult(frame);
        };
        using var hold = fixture.Remote.History.RegisterProjectionCapacity(() => release.Task);
        fixture.Remote.FrameAdmissionBackpressureObserved = _ => admissionBlocked.TrySetResult();
        var contents = new AIContent[] { new FunctionResultContent("large", new string('x', 5 * 1024 * 1024)) };
        var running = new AgentChatRunningItem();
        running.Items.Add(new() { Role = ChatRole.Assistant, Contents = contents });
        var producer = Assert.IsType<AgentChat>(fixture.Runtime.Chat);
        try
        {
            using (AgentChatProjectionBatch.Begin()) producer.RunningItems.Add(running);
            var admitted = await bodyAdmitted.Task.WaitAsync(ct);
            var bytes = System.Text.Encoding.UTF8.GetByteCount(AgentSessionProtocolCodec.SerializeFrame(admitted).GetRawText());
            Assert.True(bytes > 4 * 1024 * 1024);
            Assert.Equal(1, fixture.Remote.FrameOwnership.Records);
            Assert.Equal(bytes, fixture.Remote.FrameOwnership.Bytes);
            Assert.Equal(0, fixture.Client.ToolBodies.LiveDeliveries);
            var next = new AgentChatRunningItem();
            next.Items.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("queued behind the body")] });
            using (AgentChatProjectionBatch.Begin()) producer.RunningItems.Add(next);
            await admissionBlocked.Task.WaitAsync(ct);
            Assert.Equal(1, fixture.Remote.FrameOwnership.Records);
            Assert.Equal(bytes, fixture.Remote.FrameOwnership.Bytes);
        }
        finally
        {
            release.TrySetResult();
            fixture.Remote.FrameAdmissionBackpressureObserved = null;
        }
        await fixture.Remote.DrainAdmittedFramesAsync();
        Assert.Equal(1, fixture.Client.ToolBodies.LiveDeliveries);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionLive_LostOutgoingMainAckReoffersTheAlreadyAppliedBody(bool reverse)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        var bodyApplied = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var offeredAgain = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Client.FrameReceived += (_, frame) =>
        {
            if (frame.LiveToolBodies is not { Length: > 0 }) return;
            if (!bodyApplied.TrySetResult(frame)) offeredAgain.TrySetResult(frame);
        };
        wire.DropClientFrame = frame =>
        {
            if (!bodyApplied.Task.IsCompletedSuccessfully ||
                frame.GetProperty("type").GetString() != "channel-recovery-control") return false;
            var control = frame.GetProperty("payload").Deserialize<ChannelRecoveryControlRequest>()!;
            if (control.Request.GetProperty("type").GetString() != "ack-agent-main-delivery") return false;
            var ack = control.Request.GetProperty("request").Deserialize<AgentSessionMainDeliveryAcknowledgement>(
                AgentSessionProtocolCodec.Options)!;
            var stamp = bodyApplied.Task.Result.MainDelivery!;
            if (ack.Nonce != stamp.Nonce || ack.Through < stamp.Ordinal) return false;
            dropped.TrySetResult();
            return true;
        };
        var content = new FunctionCallContent("lost-main-ack", "synthetic",
            new Dictionary<string, object?> { ["body"] = new string('x', 4096) });
        var running = new AgentChatRunningItem();
        running.Items.Add(new() { Role = ChatRole.Assistant, Contents = [content] });
        var producer = Assert.IsType<AgentChat>(fixture.Runtime.Chat);
        await producer.History.WaitForProjectionCapacityAsync();
        using (AgentChatProjectionBatch.Begin()) producer.RunningItems.Add(running);
        await dropped.Task.WaitAsync(ct);
        await fixture.Remote.DrainAdmittedFramesAsync();
        var initial = Assert.Single((await bodyApplied.Task).LiveToolBodies!);
        Assert.Equal(1, fixture.Client.ToolBodies.LiveDeliveries);
        Assert.DoesNotContain(wire.MainDeliveryRequests, request => request.Nonce == bodyApplied.Task.Result.MainDelivery!.Nonce &&
            request.Through >= bodyApplied.Task.Result.MainDelivery.Ordinal);
        var originalBytes = fixture.Client.ToolBodies.LiveDeliveryBytes;
        await fixture.ReconnectCarrierUnderPressureAsync(false);
        var reoffer = Assert.Single((await offeredAgain.Task.WaitAsync(ct)).LiveToolBodies!);
        await fixture.Remote.DrainAdmittedFramesAsync();
        Assert.Equal(initial.Reference, reoffer.Reference);
        Assert.Equal(initial.CaptureVersion, reoffer.CaptureVersion);
        Assert.Equal(initial.Content.GetRawText(), reoffer.Content.GetRawText());
        Assert.Equal(1, fixture.Client.ToolBodies.LiveDeliveries);
        Assert.Equal(originalBytes, fixture.Client.ToolBodies.LiveDeliveryBytes);
        Assert.Empty(wire.DisplayReadRequests);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, 8)]
    [InlineData(false, 16)]
    [InlineData(true, 8)]
    [InlineData(true, 16)]
    public async Task ProductionLive_DroppedBodyBeforeAcknowledgementRecoversExactFrozenVersions(bool reverse, int count)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        var dropped = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? lostChannel = null;
        wire.BeforeServerFrameAsync = (frame, _) =>
        {
            if (lostChannel is not null && frame.TryGetProperty("channel-id", out var channel) &&
                channel.GetString() == lostChannel)
                return ValueTask.FromResult(false);
            if (frame.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object &&
                payload.TryGetProperty("type", out var type) && type.GetString() == "streaming-started")
            {
                var bodyFrame = AgentSessionProtocolCodec.DeserializeFrame(payload);
                if (bodyFrame.LiveToolBodies is { Length: > 0 } && dropped.TrySetResult(bodyFrame))
                {
                    lostChannel = frame.GetProperty("channel-id").GetString();
                    return ValueTask.FromResult(false);
                }
            }
            return ValueTask.FromResult(true);
        };
        var running = new AgentChatRunningItem();
        var contents = Enumerable.Range(0, count).SelectMany(index => new AIContent[]
        {
            new FunctionCallContent($"lost-{index}", "synthetic",
                new Dictionary<string, object?> { ["complete"] = new string('b', 4096) }),
            new FunctionResultContent($"lost-{index}", new string('r', 4096)),
        }).ToArray();
        running.Items.Add(new() { Role = ChatRole.Assistant, Contents = contents });
        try
        {
        var producer = Assert.IsType<AgentChat>(fixture.Runtime.Chat);
        await producer.History.WaitForProjectionCapacityAsync();
        using (AgentChatProjectionBatch.Begin()) producer.RunningItems.Add(running);
        var missing = await dropped.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(count * 2, missing.LiveToolBodies!.Length);
        Assert.Equal(0, fixture.Client.ToolBodies.LiveDeliveries);
        Assert.DoesNotContain(wire.MainDeliveryRequests, request => request.Through >= missing.MainDelivery!.Ordinal &&
            request.Nonce == missing.MainDelivery.Nonce);
        var replay = fixture.Runtime.Replay.ReadAfter(new() { Epoch = fixture.Runtime.Epoch, Sequence = missing.Sequence - 1 });
        var replayed = Assert.Single(replay.Frames, frame => frame.Sequence == missing.Sequence);
        Assert.Contains(new string('b', 4096), AgentSessionProtocolCodec.SerializeFrame(replayed).GetRawText());
        Assert.Contains(new string('r', 4096), AgentSessionProtocolCodec.SerializeFrame(replayed).GetRawText());
        var replacementSnapshotApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void ObserveReplacementSnapshot(object? sender, AgentSessionServerFrame frame)
        {
            if (frame.Sequence > missing.Sequence &&
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is SessionSnapshotEvent)
                replacementSnapshotApplied.TrySetResult();
        }
        fixture.Client.FrameReceived += ObserveReplacementSnapshot;
        try
        {
            await fixture.ReconnectCarrierUnderPressureAsync(false);
            wire.BeforeServerFrameAsync = null;
            // Connected denotes carrier readiness; it can precede the replacement snapshot.
            // FrameReceived runs after projection accepts the frame.
            await replacementSnapshotApplied.Task.WaitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            fixture.Client.FrameReceived -= ObserveReplacementSnapshot;
        }
        await fixture.Remote.DrainAdmittedFramesAsync();
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        var recovered = Assert.Single(Assert.Single(fixture.Remote.RunningItems).Items).Contents;
        Assert.Equal(count * 2, fixture.Client.ToolBodies.LiveDeliveries);
        for (var index = 0; index < recovered.Count; index++)
        {
            var available = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(recovered[index]));
            Assert.Equal(missing.LiveToolBodies[index].CaptureVersion, available.Version);
            Assert.Equal(JsonSerializer.Serialize(contents[index], AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(available.Content, AIJsonUtilities.DefaultOptions));
        }
        var bytes = fixture.Client.ToolBodies.LiveDeliveryBytes;
        Assert.InRange(bytes, count * 8192L, count * 12288L);
        await fixture.Runtime.DrainPublicationsAsync();
        await fixture.Runtime.PublishToolBodySnapshotAsync(fixture.Client.AttachmentToken!, TestContext.Current.CancellationToken);
        await fixture.Remote.DrainAdmittedFramesAsync();
        Assert.Equal(count * 2, fixture.Client.ToolBodies.LiveDeliveries);
        Assert.Equal(bytes, fixture.Client.ToolBodies.LiveDeliveryBytes);
        Assert.Empty(wire.DisplayReadRequests);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"LOST BODY N={count}, attempted={missing.LiveToolBodies.Length}, recovered={fixture.Client.ToolBodies.LiveDeliveries}, " +
            $"recoveryBytes={bytes}, wire={wire.TransportWork}; exact frozen arguments/results; no historical reads");
        }
        catch (Exception error)
        {
            TestContext.Current.TestOutputHelper!.WriteLine($"ORIGINAL BODY RECOVERY FAILURE: {error}");
            throw;
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, 8)]
    [InlineData(false, 16)]
    [InlineData(true, 8)]
    [InlineData(true, 16)]
    public Task ProductionLive_RemoteChangedFrozenBodiesArriveOnceBeforeExpansion(bool reverse, int count)
        => WithNativeToolBodySnapshotAsync(reverse, 4096, async scenario =>
        {
            var source = scenario.Remote.RestartClient.ToolBodies;
            Assert.Equal(count * 2, source.LiveDeliveries);
            var initialBytes = source.LiveDeliveryBytes;
            Assert.InRange(initialBytes, count * 8192L, count * 12288L);
            foreach (var content in scenario.Remote.RunningItems.Single().Items.Single().Contents)
                Assert.NotNull(AgentLiveToolBody.Available(content));
            var first = scenario.Remote.RunningItems.Single().Items.Single().Contents
                .Take(2).Select(content => AgentLiveToolBody.Available(content)!).ToArray();
            for (var update = 0; update < 2; update++)
            {
                var expected = await scenario.ChangeBodiesAsync(update == 1);
                var current = scenario.Remote.RunningItems.Single().Items.Single().Contents;
                for (var index = 0; index < 2; index++)
                {
                    var available = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(current[index]));
                    Assert.NotEqual(first[index].Version, available.Version);
                    Assert.Equal(JsonSerializer.Serialize(expected[index], AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(available.Content, AIJsonUtilities.DefaultOptions));
                }
                Assert.Equal(count * 2 + (update + 1) * 2, source.LiveDeliveries);
                await scenario.DrainBodyRetirementsAsync();
            }
            var deliveries = source.LiveDeliveries;
            var bytes = source.LiveDeliveryBytes;
            await scenario.PublishUnchangedBodyChangesAsync();
            Assert.Equal(deliveries, source.LiveDeliveries);
            Assert.Equal(bytes, source.LiveDeliveryBytes);
            Assert.InRange(bytes - initialBytes, 16384, 24576);
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"LIVE CHANGED BODY N={count}, deliveries={deliveries}, initialBytes={initialBytes}, changedBytes={bytes-initialBytes}; wire={scenario.TransportWork()}");
        }, normalInitial: true, ordinaryCount: 16, retainOriginalBodies: false, toolCount: count);
}
