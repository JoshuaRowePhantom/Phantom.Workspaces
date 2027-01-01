using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Services.AgentSessions;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteAgentSessionHostTests
{
    [Fact]
    public async Task HistoryOwner_ReconnectReplay_TransfersRetentionToNewGenerationExactlyOnce()
    {
        await using var fixture = new HostFixture();
        await using var original = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "reconnecting",
            Channel = fixture.Channel,
        });
        await using var observerChannel = new DuplexChannel();
        await using var observer = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "observer",
            Channel = observerChannel,
        });
        await fixture.Runtime.DrainPublicationsAsync();
        var cursor = new ReplayCursor { Epoch = fixture.Runtime.Epoch, Sequence = fixture.Runtime.Replay.HighWaterMark };
        await fixture.Runtime.MarkTransportLostAsync("reconnecting", generation: 1);
        await fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = true },
            ct: TestContext.Current.CancellationToken);
        var cut = fixture.Runtime.Replay.HighWaterMark;
        var expectedReplay = fixture.Runtime.Replay.ReadAfter(cursor).Frames;
        Assert.NotEmpty(expectedReplay);
        await using var replacementChannel = new DuplexChannel();
        var initial = await fixture.Runtime.AttachAndCaptureInitialStateAsync(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "reconnecting",
            Channel = replacementChannel,
            Cursor = cursor,
        }, TestContext.Current.CancellationToken);
        await using var replacement = initial.Attachment;
        Assert.Null(initial.Snapshot);
        Assert.Equal(expectedReplay.Select(frame => frame.Sequence),
            initial.Frames.Take(expectedReplay.Count).Select(frame => frame.Sequence));
        Assert.Equal(expectedReplay.Count + 1, initial.Frames.Count);
        var retention = initial.Frames[^1];
        Assert.Equal(cut + 1, retention.Sequence);
        var retained = Assert.IsType<SessionRetentionChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(retention));
        Assert.Equal(2, retained.ViewerCount);
        Assert.True(retained.ContinueInBackground);
        Assert.Equal(retention.Sequence, fixture.Runtime.Replay.HighWaterMark);
        _ = Assert.Single(initial.Writes);
        await Task.WhenAll(initial.Writes).WaitAsync(TestContext.Current.CancellationToken);
        foreach (var frame in initial.Frames)
            await replacementChannel.Writer.WriteAsync(AgentSessionProtocolCodec.SerializeFrame(frame),
                TestContext.Current.CancellationToken);

        await original.DisposeAsync();
        Assert.Equal(2, fixture.Runtime.ViewerCount);
        Assert.True(await replacement.ActivateAsync(TestContext.Current.CancellationToken));
        await fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = false },
            ct: TestContext.Current.CancellationToken);
        await fixture.Runtime.PublishAsync(new SessionTerminalEvent
        {
            Reason = "barrier",
            CompletionState = JsonSerializer.SerializeToElement(true),
        }, ct: TestContext.Current.CancellationToken);
        var received = await ReadThroughBarrierAsync(replacementChannel);
        Assert.Equal(initial.Frames.Select(frame => frame.Sequence),
            received.Take(initial.Frames.Count).Select(frame => frame.Sequence));
        Assert.Equal(initial.Frames.Count + 2, received.Count);
        Assert.Equal(retention.Sequence + 1, received[^2].Sequence);
        Assert.False(Assert.IsType<BusyChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(received[^2])).IsBusy);
        Assert.Equal(Enumerable.Range(1, received.Count).Select(offset => cursor.Sequence + offset),
            received.Select(frame => frame.Sequence));
        var observed = await ReadThroughBarrierAsync(observerChannel);
        Assert.Single(observed, frame => frame.Sequence == retention.Sequence);
        Assert.Equal(received[^1].Sequence, observed[^1].Sequence);
        AssertOrdered(observed);

        static async Task<List<AgentSessionServerFrame>> ReadThroughBarrierAsync(DuplexChannel channel)
        {
            var frames = new List<AgentSessionServerFrame>();
            while (true)
            {
                var frame = AgentSessionProtocolCodec.DeserializeFrame(
                    await channel.Output.ReadAsync(TestContext.Current.CancellationToken));
                frames.Add(frame);
                if (frame.Type == "session-terminal") return frames;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryOwner_CaptureOrPublishedSnapshot_TransfersEachPositionExactlyOnce(bool publishSnapshot)
    {
        await using var fixture = new HostFixture();
        await using var attachment = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "occurrences",
            Channel = fixture.Channel,
        });
        var first = RunningText("first");
        var equal = first with { };
        var second = RunningText("second");
        Assert.NotSame(first, equal);
        Assert.Equal(first, equal);
        var producer = new AgentRunningItems(fixture.RunningItems);
        var running = producer.Create(first, equal, second);
        var history = fixture.Chat.Object.History;
        history.AddRange([first, second, first, equal]);
        var snapshot = await fixture.Runtime.CaptureSnapshotAsync();
        Assert.Equal(4, snapshot.History.Count);
        if (publishSnapshot)
            history.ReplaceAll([first, second, first, equal]);
        producer.Update(running, []);
        producer.Remove(running);
        history.Add(first);

        await fixture.Runtime.PublishAsync(new SessionTerminalEvent
        {
            Reason = "barrier",
            CompletionState = JsonSerializer.SerializeToElement(true),
        },
            ct: TestContext.Current.CancellationToken);
        var frames = new List<AgentSessionServerFrame>();
        while (true)
        {
            var frame = AgentSessionProtocolCodec.DeserializeFrame(
                await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken));
            frames.Add(frame);
            if (frame.Type == "session-terminal")
                break;
        }
        var appended = frames.Where(frame => frame.Type == "history-appended").ToArray();
        Assert.Equal(publishSnapshot ? 1 : 5, appended.Length);
        Assert.Equal(publishSnapshot ? ["first"] : new[] { "first", "second", "first", "first", "first" },
            appended.Select(frame => Assert.IsType<HistoryAppendedEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame))
                .Item.Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!
                .Contents.OfType<TextContent>().Single().Text));
        Assert.Equal(publishSnapshot ? 1 : 0, frames.Count(frame => frame.Type == "session-snapshot"));
        Assert.Equal(5, history.Count);
        Assert.Same(first, history[0]);
        Assert.Same(first, history[2]);
        Assert.Same(equal, history[3]);
        Assert.Same(first, history[4]);
        AssertOrdered(frames);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryOwner_QueuedAttachDecisionBeforeRelease_DistinguishesReplayFromSnapshot(bool replay)
    {
        await using var fixture = new HostFixture();
        await using var attachment = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "existing",
            Channel = fixture.Channel,
        });
        await fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = false },
            ct: TestContext.Current.CancellationToken);
        var cursor = new ReplayCursor { Epoch = fixture.Runtime.Epoch, Sequence = fixture.Runtime.Replay.HighWaterMark };
        var producer = new AgentRunningItems(fixture.RunningItems);
        var promoted = RunningText("queued-promotion");
        var running = producer.Create(promoted);
        fixture.Chat.Object.History.AddRange([promoted, promoted]);
        await fixture.Runtime.DrainPublicationsAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Runtime.BeforePublicationSerialization = _ =>
        {
            entered.TrySetResult();
            release.Wait();
        };
        Task<RemoteAgentSessionLease.InitialAttachmentState> attaching;
        await using var joiningChannel = new DuplexChannel();
        try
        {
            attaching = fixture.Runtime.AttachAndCaptureInitialStateAsync(new AttachRemoteAgentSessionRequest
            {
                AttachmentToken = "joining",
                Channel = joiningChannel,
                Cursor = replay ? cursor : null,
            }, TestContext.Current.CancellationToken).AsTask();
            // This retention publication belongs to the admitted attach. Its snapshot/replay
            // decision is queued before AttachAndCaptureInitialStateAsync yields to us.
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, fixture.Runtime.ViewerCount);
            Assert.False(attaching.IsCompleted);
            producer.Update(running, []);
            fixture.Runtime.BeforePublicationSerialization = null;
            release.Set();
        }
        finally
        {
            fixture.Runtime.BeforePublicationSerialization = null;
            release.Set();
        }
        var initial = await attaching;
        await using var joining = initial.Attachment;
        Assert.Equal(replay, initial.Snapshot is null);
        if (!replay)
            Assert.Equal(2, initial.Snapshot!.History.Count);
        foreach (var frame in initial.Frames)
            await joiningChannel.Writer.WriteAsync(
                AgentSessionProtocolCodec.SerializeFrame(frame), TestContext.Current.CancellationToken);
        Assert.True(await joining.ActivateAsync(TestContext.Current.CancellationToken));
        await fixture.Runtime.PublishAsync(new SessionTerminalEvent
        {
            Reason = "barrier",
            CompletionState = JsonSerializer.SerializeToElement(true),
        }, ct: TestContext.Current.CancellationToken);
        var frames = new List<AgentSessionServerFrame>();
        while (true)
        {
            var frame = AgentSessionProtocolCodec.DeserializeFrame(
                await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken));
            frames.Add(frame);
            if (frame.Type == "session-terminal") break;
        }
        var appended = frames.Where(frame => frame.Type == "history-appended").ToArray();
        Assert.Equal(replay ? 2 : 0, appended.Length);
        Assert.All(appended, frame => Assert.Equal("queued-promotion",
            Assert.IsType<HistoryAppendedEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame))
                .Item.Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!
                .Contents.OfType<TextContent>().Single().Text));
        Assert.Equal(2, fixture.Chat.Object.History.Count);
        Assert.Same(promoted, fixture.Chat.Object.History[0]);
        Assert.Same(promoted, fixture.Chat.Object.History[1]);
        AssertOrdered(frames);
    }

    [Fact]
    public async Task HistoryOwner_RangeAndNonemptyReset_PublishOrderedRecordsAndOneReplacementSnapshot()
    {
        var queues = new Mock<IAgentInputQueues>();
        queues.SetupGet(value => value.Snapshot).Returns(new AgentInputQueuesSnapshot { Revision = 0, Queues = [] });
        var chat = Chat(queues);
        var history = chat.Object.History;
        await using var runtime = new RemoteAgentSessionLease("session", 1,
            new RuntimeEpoch { Value = Guid.NewGuid() }, chat.Object, true,
            () => Snapshot() with { History = history.Select(item => JsonSerializer.SerializeToElement(item, AIJsonUtilities.DefaultOptions)).ToArray() });
        await using var channel = new DuplexChannel();
        await using var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest { AttachmentToken = "history", Channel = channel });
        var first = RunningText("first");
        var second = RunningText("second");
        history.AddRange([first, second]);
        history.ReplaceAll([first, second, first]);
        await runtime.PublishAsync(new SessionTerminalEvent { Reason = "barrier", CompletionState = JsonSerializer.SerializeToElement(true) }, ct: TestContext.Current.CancellationToken);
        var frames = new List<AgentSessionServerFrame>();
        while (true)
        {
            var frame = AgentSessionProtocolCodec.DeserializeFrame(await channel.Output.ReadAsync(TestContext.Current.CancellationToken));
            if (frame.Type == "session-terminal") break;
            frames.Add(frame);
        }
        var appended = frames.Where(frame => frame.Type == "history-appended").ToArray();
        Assert.Equal(2, appended.Length);
        Assert.Contains("first", appended[0].Payload.GetRawText());
        Assert.Contains("second", appended[1].Payload.GetRawText());
        var snapshot = Assert.IsType<SessionSnapshotEvent>(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
            Assert.Single(frames, frame => frame.Type == "session-snapshot")));
        Assert.Equal(3, snapshot.Snapshot.History.Count);
        Assert.Equal(["first", "second", "first"], snapshot.Snapshot.History.Select(value =>
            ((TextContent)value.Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!.Contents[0]).Text));
        AssertOrdered(frames);
    }

    [Fact]
    public async Task HistoryOwner_RunningReset_ReleasesOnlyOwnedOccurrencesInChronologicalOrder()
    {
        var queues = new Mock<IAgentInputQueues>();
        queues.SetupGet(value => value.Snapshot).Returns(new AgentInputQueuesSnapshot { Revision = 0, Queues = [] });
        var runningItems = new AgentChatRunningItemCollection();
        var chat = Chat(queues, runningItems);
        var history = chat.Object.History;
        history.AddRange(Enumerable.Range(0, 12000).Select(index => RunningText($"prefix-{index}")).ToArray());
        await using var runtime = new RemoteAgentSessionLease("session", 1,
            new RuntimeEpoch { Value = Guid.NewGuid() }, chat.Object, true, Snapshot);
        await using var channel = new DuplexChannel();
        await using var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest { AttachmentToken = "owned", Channel = channel });
        var first = RunningText("owned-first");
        var second = RunningText("owned-second");
        var manager = new AgentRunningItems(runningItems);
        var running = manager.Create(second, first);
        history.AddRange([first, second, first]);
        manager.Update(running, []);
        manager.Remove(running);
        await runtime.PublishAsync(new SessionTerminalEvent { Reason = "barrier", CompletionState = JsonSerializer.SerializeToElement(true) }, ct: TestContext.Current.CancellationToken);
        var appended = new List<AgentSessionServerFrame>();
        while (true)
        {
            var frame = AgentSessionProtocolCodec.DeserializeFrame(await channel.Output.ReadAsync(TestContext.Current.CancellationToken));
            if (frame.Type == "session-terminal") break;
            if (frame.Type == "history-appended") appended.Add(frame);
        }
        Assert.Equal(3, appended.Count);
        Assert.Contains("owned-first", appended[0].Payload.GetRawText());
        Assert.Contains("owned-second", appended[1].Payload.GetRawText());
        Assert.Contains("owned-first", appended[2].Payload.GetRawText());
        AssertHistoryOwnerPayload(first, appended[0]);
        AssertHistoryOwnerPayload(second, appended[1]);
        AssertHistoryOwnerPayload(first, appended[2]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12000)]
    public async Task HistoryOwner_PreexistingBaseline_PreservesSharedOwnershipAndEarlierLiveGap(int baselineCount)
    {
        var queues = new Mock<IAgentInputQueues>();
        queues.SetupGet(value => value.Snapshot).Returns(new AgentInputQueuesSnapshot { Revision = 0, Queues = [] });
        var runningItems = new AgentChatRunningItemCollection();
        var chat = Chat(queues, runningItems);
        var first = RunningText("shared Ω <tag> & \"quoted\"") with
        {
            AssistantRunId = "baseline-and-live",
            Timestamp = new DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero),
            DocumentOrigin = new AgentDocumentOrigin(@"C:\owner", true, "profile", "machine"),
        };
        var equal = first with { };
        var second = RunningText("ordinary live append");
        Assert.Equal(first, equal);
        Assert.NotSame(first, equal);
        var history = chat.Object.History;
        if (baselineCount != 0)
            history.AddRange([.. Enumerable.Range(0, baselineCount - 2).Select(index => RunningText($"prefix-{index}")), first, first]);
        await using var channel = new DuplexChannel();
        var manager = new AgentRunningItems(runningItems);
        RemoteAgentSessionLease runtime;
        RemoteAgentAttachmentLease attachment;
        AgentChatRunningItem original;
        AgentChatRunningItem surviving;
        // Keep constructor preparation behind the same real owner transaction as later live
        // positions: consulting live History.Count instead of the captured prefix would skip them.
        using (AgentChatProjectionBatch.Begin())
        {
            runtime = new RemoteAgentSessionLease("session", 1,
                new RuntimeEpoch { Value = Guid.NewGuid() }, chat.Object, true, Snapshot);
            attachment = runtime.Attach(new AttachRemoteAgentSessionRequest
            {
                AttachmentToken = "baseline", Channel = channel,
            });
            original = manager.Create(first, equal);
            surviving = manager.Create(first);
            history.AddRange([first, second, first, equal]);
        }
        await using var ownedRuntime = runtime;
        await using var ownedAttachment = attachment;
        var held = await ReadHistoryOwnerBarrierAsync(runtime, channel);
        Assert.DoesNotContain(held, frame => frame.Type == "history-appended");
        var captured = await runtime.CaptureSnapshotAsync();
        Assert.Equal(baselineCount + 4, captured.History.Count);
        Assert.Equal(0, captured.InputQueues.Revision);
        var runIds = captured.RunningItems.Select(RunId).ToArray();
        Assert.Equal(2, runIds.Distinct().Count());

        manager.Update(original, []);
        var stillHeld = await ReadHistoryOwnerBarrierAsync(runtime, channel);
        Assert.DoesNotContain(stillHeld, frame => frame.Type == "history-appended");
        var afterFirstRelease = await runtime.CaptureSnapshotAsync();
        Assert.Equal(runIds, afterFirstRelease.RunningItems.Select(RunId));
        Assert.Equal(["shared Ω <tag> & \"quoted\""], RunningTexts(afterFirstRelease.RunningItems[1]));
        manager.Update(surviving, []);
        manager.Remove(original);
        manager.Remove(surviving);
        var released = await ReadHistoryOwnerBarrierAsync(runtime, channel);
        var appended = released.Where(frame => frame.Type == "history-appended").ToArray();
        Assert.Equal(4, appended.Length);
        AgentChatHistoryItem[] expected = [first, second, first, equal];
        for (var index = 0; index < expected.Length; index++)
            AssertHistoryOwnerPayload(expected[index], appended[index]);
        var frames = held.Concat(stillHeld).Concat(released).ToArray();
        Assert.DoesNotContain(frames, frame => frame.Type == "session-snapshot");
        AssertHistoryOwnerSequence(runtime, frames);
        Assert.Equal(1, runtime.OwnershipGeneration);
        Assert.Equal(1, attachment.Generation);
        Assert.Equal(baselineCount + 4, history.Count);
        Assert.Same(first, history[baselineCount]);
        Assert.Same(first, history[baselineCount + 2]);
        Assert.Same(equal, history[baselineCount + 3]);
        var finished = await runtime.CaptureSnapshotAsync();
        Assert.Empty(finished.RunningItems);
        Assert.Equal(baselineCount + 4, finished.History.Count);
        Assert.False(channel.Output.TryRead(out _));
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("replace")]
    [InlineData("move")]
    public async Task HistoryOwner_InnerDeltaAndOuterReset_PreservePublishedOccurrenceCoverage(string action)
    {
        await using var fixture = new HostFixture();
        await using var attachment = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "delta", Channel = fixture.Channel,
        });
        var first = RunningText("first");
        var second = RunningText("second");
        var manager = new AgentRunningItems(fixture.RunningItems);
        var running = manager.Create(first, second);
        var history = fixture.Chat.Object.History;
        history.AddRange([first, second, first]);
        if (action == "remove") running.Items.RemoveAt(0);
        else if (action == "replace") running.Items[0] = RunningText("uncommitted replacement");
        else running.Items.Move(0, 1);
        var delta = await ReadHistoryOwnerBarrierAsync(fixture.Runtime, fixture.Channel);
        var deltaAppends = delta.Where(frame => frame.Type == "history-appended").ToArray();
        Assert.Equal(action == "move" ? 0 : 1, deltaAppends.Length);
        if (deltaAppends.Length != 0) AssertHistoryOwnerPayload(first, deltaAppends[0]);
        manager.Update(running, []);
        var reset = await ReadHistoryOwnerBarrierAsync(fixture.Runtime, fixture.Channel);
        var appended = delta.Concat(reset).Where(frame => frame.Type == "history-appended").ToArray();
        Assert.Equal(3, appended.Length);
        AssertHistoryOwnerPayload(first, appended[0]);
        AssertHistoryOwnerPayload(second, appended[1]);
        AssertHistoryOwnerPayload(first, appended[2]);
        fixture.RunningItems.ReplaceAll([]);
        history.ReplaceAll([second, first, first]);
        history.Add(first);
        var replaced = await ReadHistoryOwnerBarrierAsync(fixture.Runtime, fixture.Channel);
        var snapshots = replaced.Where(frame => frame.Type == "session-snapshot")
            .Select(frame => Assert.IsType<SessionSnapshotEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)).Snapshot).ToArray();
        Assert.Equal(2, snapshots.Length);
        Assert.All(snapshots, snapshot =>
        {
            Assert.Empty(snapshot.RunningItems);
            Assert.Equal(3, snapshot.History.Count);
            Assert.Equal(0, snapshot.InputQueues.Revision);
        });
        AgentChatHistoryItem[][] expectedSnapshots = [[first, second, first], [second, first, first]];
        for (var snapshotIndex = 0; snapshotIndex < snapshots.Length; snapshotIndex++)
            for (var position = 0; position < 3; position++)
                Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
                    JsonSerializer.Serialize(expectedSnapshots[snapshotIndex][position], AIJsonUtilities.DefaultOptions),
                    snapshots[snapshotIndex].History[position]);
        AssertHistoryOwnerPayload(first, Assert.Single(replaced, frame => frame.Type == "history-appended"));
        AssertHistoryOwnerSequence(fixture.Runtime, delta.Concat(reset).Concat(replaced).ToArray());
        Assert.Equal(4, history.Count);
        Assert.False(fixture.Channel.Output.TryRead(out _));
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(12000)]
    public async Task HistoryOwner_PublicNotes_PreexistingBaselinePublishesOnlyNewOwnerNotes(int baselineCount)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero));
        await using var owner = await CreatePublicationOwnerAsync(clock);
        owner.History.AddRange(Enumerable.Range(0, baselineCount).Select(index => RunningText($"prefix-{index}")).ToArray());
        await using var runtime = CreatePublicationRuntime(owner);
        await using var channel = new DuplexChannel();
        await using var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "public-baseline", Channel = channel,
        });
        owner.EnqueueSystemNote("system Ω");
        owner.EnqueueHelpNote("help <tag>");
        owner.EnqueueTransientDiagnostic("diagnostic & \"quoted\"");
        await owner.WaitForNotePublicationsAsync();
        var frames = await ReadHistoryOwnerBarrierAsync(runtime, channel);
        var appended = frames.Where(frame => frame.Type == "history-appended").ToArray();
        Assert.Equal(3, appended.Length);
        var roles = new[] { "diagnostic", "help", "diagnostic" };
        var texts = new[] { "system Ω", "help <tag>", "diagnostic & \"quoted\"" };
        for (var index = 0; index < appended.Length; index++)
        {
            AssertHistoryOwnerPayload(owner.History[baselineCount + index], appended[index]);
            AssertPublicationNote(Assert.IsType<HistoryAppendedEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(appended[index])).Item,
                roles[index], texts[index]);
        }
        Assert.DoesNotContain(frames, frame => frame.Type == "session-snapshot");
        AssertHistoryOwnerSequence(runtime, frames);
        Assert.Equal(baselineCount + 3, owner.History.Count);
        Assert.False(owner.IsTerminal);
        Assert.False(runtime.IsFenced);
        Assert.False(channel.Output.TryRead(out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12000)]
    public async Task HistoryOwner_HostInitialBaselineAndCoveredReplay_DoNotDuplicateOccurrences(int baselineCount)
    {
        var first = RunningText("initial and later live");
        await using var fixture = new HostFixture(beforeHistoryLease: history =>
            history.AddRange(Enumerable.Repeat(first, baselineCount).ToArray()));
        var manager = new AgentRunningItems(fixture.RunningItems);
        var running = manager.Create(first);
        fixture.Chat.Object.History.AddRange([first, first]);
        await using var original = await fixture.Host.OpenAsync(
            fixture.Request(AgentSessionOpenIntent.Attach), TestContext.Current.CancellationToken);
        var initial = AgentSessionProtocolCodec.DeserializeFrame(
            await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken));
        var snapshot = Assert.IsType<SessionSnapshotEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(initial)).Snapshot;
        Assert.Equal(baselineCount + 2, snapshot.History.Count);
        Assert.All(snapshot.History, item => Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
            JsonSerializer.Serialize(first, AIJsonUtilities.DefaultOptions), item));
        Assert.Single(snapshot.RunningItems);
        Assert.Equal(0, snapshot.InputQueues.Revision);
        var cursor = new ReplayCursor { Epoch = fixture.Runtime.Epoch, Sequence = initial.Sequence };
        manager.Update(running, []);
        manager.Remove(running);
        var covered = await ReadHistoryOwnerBarrierAsync(fixture.Runtime, fixture.Channel);
        Assert.DoesNotContain(covered, frame => frame.Type == "history-appended");
        fixture.Chat.Object.History.Add(first);
        var live = await ReadHistoryOwnerBarrierAsync(fixture.Runtime, fixture.Channel);
        AssertHistoryOwnerPayload(first, Assert.Single(live, frame => frame.Type == "history-appended"));
        var expectedReplay = fixture.Runtime.Replay.ReadAfter(new ReplayCursor
        {
            Epoch = cursor.Epoch, Sequence = cursor.Sequence,
        });
        Assert.True(expectedReplay.IsCovered);
        await original.MarkTransportLostAsync();
        await using var joiningChannel = new DuplexChannel();
        await using var joining = await fixture.Host.OpenAsync(
            fixture.Request(AgentSessionOpenIntent.Attach, joiningChannel, cursor: cursor),
            TestContext.Current.CancellationToken);
        await original.DisposeAsync();
        joining.EnsureConnected();
        var replayed = await ReadFramesAsync(joiningChannel.Output, expectedReplay.Frames.Count + 1);
        Assert.DoesNotContain(replayed, frame => frame.Type == "session-snapshot");
        Assert.Equal(expectedReplay.Frames.Select(AgentSessionProtocolCodec.SerializeFrame)
                .Select(frame => frame.GetRawText()),
            replayed.Take(expectedReplay.Frames.Count).Select(AgentSessionProtocolCodec.SerializeFrame)
                .Select(frame => frame.GetRawText()));
        AssertHistoryOwnerPayload(first, Assert.Single(replayed, frame => frame.Type == "history-appended"));
        Assert.Equal(Enumerable.Range(1, replayed.Length).Select(offset => initial.Sequence + offset),
            replayed.Select(frame => frame.Sequence));
        Assert.All(replayed, frame =>
        {
            Assert.Equal(fixture.Runtime.Epoch, frame.RuntimeEpoch);
            Assert.NotEqual(Guid.Empty, frame.CorrelationId);
            Assert.Null(frame.ReplayResetCursor);
        });
        Assert.Equal(2, joining.Generation);
        Assert.Equal(1, fixture.Runtime.OwnershipGeneration);
        Assert.Equal(1, fixture.Runtime.ViewerCount);
        Assert.Equal(baselineCount + 3, fixture.Chat.Object.History.Count);
        Assert.False(joiningChannel.Output.TryRead(out _));
    }

    private static async Task<List<AgentSessionServerFrame>> ReadHistoryOwnerBarrierAsync(
        RemoteAgentSessionLease runtime,
        DuplexChannel channel)
    {
        await runtime.PublishAsync(new SessionTerminalEvent
        {
            Reason = "history-owner-barrier",
            CompletionState = JsonSerializer.SerializeToElement(true),
        }, ct: TestContext.Current.CancellationToken);
        var frames = new List<AgentSessionServerFrame>();
        while (true)
        {
            var frame = AgentSessionProtocolCodec.DeserializeFrame(
                await channel.Output.ReadAsync(TestContext.Current.CancellationToken));
            frames.Add(frame);
            if (frame.Type == "session-terminal") return frames;
        }
    }

    private static void AssertHistoryOwnerPayload(
        AgentChatHistoryItem expected,
        AgentSessionServerFrame frame)
    {
        var appended = Assert.IsType<HistoryAppendedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame));
        Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
            JsonSerializer.Serialize(expected, AIJsonUtilities.DefaultOptions), appended.Item);
        var typed = appended.Item.Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!;
        Assert.Equal(expected.Role, typed.Role);
        Assert.Equal(expected.Timestamp, typed.Timestamp);
        Assert.Equal(expected.AssistantRunId, typed.AssistantRunId);
        Assert.Equal(expected.DocumentOrigin, typed.DocumentOrigin);
        var content = Assert.IsType<TextContent>(Assert.Single(typed.Contents));
        Assert.Equal(Assert.IsType<TextContent>(Assert.Single(expected.Contents)).Text, content.Text);
        Assert.Null(content.Annotations);
        Assert.Null(content.AdditionalProperties);
        Assert.Null(content.RawRepresentation);
    }

    private static void AssertHistoryOwnerSequence(
        RemoteAgentSessionLease runtime,
        IReadOnlyList<AgentSessionServerFrame> frames)
    {
        Assert.Equal(Enumerable.Range(1, frames.Count).Select(index => (long)index),
            frames.Select(frame => frame.Sequence));
        Assert.Equal(frames.Count, frames.Select(frame => frame.CorrelationId).Distinct().Count());
        Assert.All(frames, frame =>
        {
            Assert.Equal(AgentSessionProtocol.Version, frame.ProtocolVersion);
            Assert.Equal(runtime.Epoch, frame.RuntimeEpoch);
            Assert.NotEqual(Guid.Empty, frame.CorrelationId);
            Assert.Null(frame.ReplayResetCursor);
        });
    }
}
