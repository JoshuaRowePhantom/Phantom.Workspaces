using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Services.AgentSessions;

namespace Phantom.Workspaces.Tests;

public sealed class AgentSessionReplayBufferTests
{
    [Fact]
    public void MetadataReplayChargesItsPrivateBodiesBeforeAdmittingTheNextPublication()
    {
        var epoch = Epoch();
        var replay = new AgentSessionReplayBuffer(epoch);
        var first = replay.Append(Guid.NewGuid(), new BusyChangedEvent { IsBusy = true },
            retainedByteEstimate: 8 * 1024 * 1024);
        Assert.True(replay.Retains(first.Sequence));
        var encoded = replay.MaterializedFrameUtf8Bytes;
        Assert.InRange(encoded, 1, 1024);
        replay.AppendDeferred(Guid.NewGuid(), () => new BusyChangedEvent { IsBusy = false }, 128);
        Assert.False(replay.Retains(first.Sequence));
        Assert.Equal(encoded, replay.MaterializedFrameUtf8Bytes);
        Assert.False(replay.ReadAfter(new() { Epoch = epoch, Sequence = 0 }).IsCovered);
        Assert.Equal(1, replay.Ownership.Records);
    }

    [Fact]
    public void DeferredReplay_EncodesOnceOnlyWhenCanonicalConsumerRequestsIt()
    {
        var epoch = Epoch();
        var replay = new AgentSessionReplayBuffer(epoch);
        var encodings = 0;
        var correlation = Guid.NewGuid();
        replay.AppendDeferred(correlation, () =>
        {
            encodings++;
            return new BusyChangedEvent { IsBusy = true };
        }, 1024);
        Assert.Equal(1, replay.HighWaterMark);
        Assert.Equal(0, encodings);
        Assert.Equal(0, replay.MaterializedFrameUtf8Bytes);
        var first = Assert.Single(replay.ReadAfter(new() { Epoch = epoch, Sequence = 0 }).Frames);
        var again = Assert.Single(replay.ReadAfter(new() { Epoch = epoch, Sequence = 0 }).Frames);
        Assert.Same(first, again);
        Assert.Equal(correlation, first.CorrelationId);
        Assert.True(Assert.IsType<BusyChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(first)).IsBusy);
        Assert.Equal(1, encodings);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(
            AgentSessionProtocolCodec.SerializeFrame(first).GetRawText()), replay.MaterializedFrameUtf8Bytes);
    }

    [Fact]
    public void DeferredReplay_AgeAndByteEvictionNeverDemandEncodesAnUnobservedBody()
    {
        var epoch = Epoch();
        var time = new FakeTimeProvider();
        var replay = new AgentSessionReplayBuffer(epoch, time);
        var encodings = 0;
        AgentSessionServerEvent Encode() { encodings++; return new BusyChangedEvent { IsBusy = true }; }
        replay.AppendDeferred(Guid.NewGuid(), Encode, 5 * 1024 * 1024);
        replay.AppendDeferred(Guid.NewGuid(), Encode, 5 * 1024 * 1024);
        Assert.False(replay.ReadAfter(new() { Epoch = epoch, Sequence = 0 }).IsCovered);
        Assert.Equal(0, encodings);
        Assert.Equal(1, replay.Ownership.Records);
        time.Advance(TimeSpan.FromMinutes(16));
        Assert.False(replay.ReadAfter(new() { Epoch = epoch, Sequence = 1 }).IsCovered);
        Assert.Equal(0, encodings);
        Assert.Equal(0, replay.Ownership.Records);
    }

    [Fact]
    public void DeferredReplay_EventLimitAndEmptyReadsDoNotMaterializeBodies()
    {
        var epoch = Epoch();
        var replay = new AgentSessionReplayBuffer(epoch);
        var encodings = 0;
        for (var index = 0; index < 4097; index++)
            replay.AppendDeferred(Guid.NewGuid(), () =>
            {
                encodings++;
                return new BusyChangedEvent { IsBusy = true };
            }, 1);
        Assert.False(replay.ReadAfter(new() { Epoch = epoch, Sequence = 0 }).IsCovered);
        Assert.Empty(replay.ReadAfter(new() { Epoch = epoch, Sequence = 4097 }).Frames);
        Assert.Equal(0, encodings);
        Assert.Single(replay.ReadAfter(new() { Epoch = epoch, Sequence = 4096 }).Frames);
        Assert.Equal(1, encodings);
    }

    [Fact(Timeout = 30000)]
    public async Task DeferredReplay_ConsumerOwnsFrozenCutWithoutHoldingGlobalAdmissionDuringEncoding()
    {
        var epoch = Epoch();
        var replay = new AgentSessionReplayBuffer(epoch);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        replay.AppendDeferred(Guid.NewGuid(), () =>
        {
            entered.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
            return new BusyChangedEvent { IsBusy = true };
        }, 1024);
        var reading = Task.Run(() => replay.ReadAfter(new() { Epoch = epoch, Sequence = 0 }));
        try
        {
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            var later = await Task.Run(() => replay.Append(Guid.NewGuid(), new BusyChangedEvent { IsBusy = false }));
            Assert.Equal(2, later.Sequence);
            Assert.False(reading.IsCompleted);
            release.Set();
            Assert.Equal(1, Assert.Single((await reading).Frames).Sequence);
        }
        finally { release.Set(); }
    }

    [Fact]
    public void ReplayBuffer_Over4096Events_DropsOldest()
    {
        var epoch = Epoch();
        var replay = new AgentSessionReplayBuffer(epoch);
        for (var index = 0; index < 4097; index++)
            replay.Append(Guid.NewGuid(), new BusyChangedEvent { IsBusy = index % 2 == 0 });

        Assert.False(replay.ReadAfter(new ReplayCursor { Epoch = epoch, Sequence = 0 }).IsCovered);
        Assert.True(replay.ReadAfter(new ReplayCursor { Epoch = epoch, Sequence = 1 }).IsCovered);
    }

    [Fact]
    public void ReplayBuffer_Over8MiB_DropsOldest()
    {
        var epoch = Epoch();
        var replay = new AgentSessionReplayBuffer(epoch);
        var payload = JsonSerializer.SerializeToElement(new string('x', 5 * 1024 * 1024));
        replay.Append(Guid.NewGuid(), new HistoryAppendedEvent { Item = payload });
        replay.Append(Guid.NewGuid(), new HistoryAppendedEvent { Item = payload });

        Assert.False(replay.ReadAfter(new ReplayCursor { Epoch = epoch, Sequence = 0 }).IsCovered);
    }

    [Fact]
    public void ReplayBuffer_Over15Minutes_ForcesSnapshotFallback()
    {
        var epoch = Epoch();
        var time = new FakeTimeProvider();
        var replay = new AgentSessionReplayBuffer(epoch, time);
        replay.Append(Guid.NewGuid(), new BusyChangedEvent { IsBusy = true });
        time.Advance(TimeSpan.FromMinutes(16));

        Assert.False(replay.ReadAfter(new ReplayCursor { Epoch = epoch, Sequence = 0 }).IsCovered);
    }

    private static RuntimeEpoch Epoch() => new() { Value = Guid.NewGuid() };
}
