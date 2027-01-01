using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AgentSchema;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using Moq;
using Phantom.Workspaces.Data;
using Phantom.Workspaces.Data.Offline;
using Phantom.Workspaces.Agent.Gui;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Core.Manifest;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Services.Logging;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.AgentSessions;
using Phantom.Workspaces.Transport;
using Phantom.Workspaces.Transport.Local;
using Phantom.Workspaces.ViewModels;

namespace Phantom.Workspaces.Tests.Scenarios;

public sealed class RemoteAgentSessionScenarioTests : MainGuiTest
{
    [AvaloniaFact(Timeout = 30000)]
    public async Task ConcurrentRestartObservationAndAttach_DisposingObservationPreservesAttachmentAndFreshHistory()
    {
        const string sessionId = "concurrent-observation-and-attach";
        const string note = "authoritative singleton Ω";
        var cancellation = TestContext.Current.CancellationToken;
        await using var fixture = await ScenarioFixture.CreateAsync(Session(sessionId, background: true));
        await using var observationTransport = fixture.CreateTransport();
        await using var attachmentTransport = fixture.CreateTransport();
        await using var attachmentClient = new RemoteAgentSessionClient(attachmentTransport, fixture.Time);
        var observationAllocated = new TaskCompletionSource<ObservableChannel>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var attachmentAllocated = new TaskCompletionSource<ObservableChannel>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseObservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAttachment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AsyncWriteGate? observationWrite = null;
        AsyncWriteGate? attachmentWrite = null;
        IMessageChannel? observationChannel = null;
        Task<RemoteAgentChat>? attaching = null;
        RemoteAgentChat? attached = null;
        var cleanupStarted = false;
        var errors = new List<Exception>();
        try
        {
            await using var started = await fixture.OpenProxyAsync(sessionId, AgentSessionOpenIntent.Start);
            var runtime = await fixture.RuntimeAsync(sessionId, 0);
            var owner = await fixture.OwnerChatAsync(sessionId, 0);
            await owner.HistoryPopulated;
            owner.EnqueueSystemNote(note);
            await WaitForHistoryCountAsync(owner, 1);
            await WaitForHistoryCountAsync(started.Chat, 1);
            await runtime.DrainPublicationsAsync();
            await WaitForCursorAsync(started.Client, runtime.Replay.HighWaterMark);
            var originalCursor = started.Client.LastAppliedCursor!.Value;
            var lastHealthyCursor = originalCursor;
            var identity = Assert.IsType<AgentSessionRuntimeIdentity>(started.Client.RestartIdentity);
            Assert.Equal(sessionId, identity.AgentSessionId);
            Assert.Equal(ScenarioFixture.DefaultOwner, identity.OwningProfileEntityId);
            Assert.Equal(0, identity.OwnershipGeneration);
            Assert.Equal(runtime.Epoch, identity.RuntimeEpoch);
            Assert.Equal(originalCursor.Epoch, identity.RuntimeEpoch);
            await started.DisposeAsync();
            await runtime.DrainPublicationsAsync();

            var observationRequest = JsonSerializer.SerializeToElement(new
            {
                type = "observe-agent-session-restart", expectedRuntime = identity,
            }, AgentSessionProtocolCodec.Options);
            var open = fixture.OpenRequest(
                sessionId, AgentSessionOpenIntent.Attach, ScenarioFixture.DefaultOwner, 0, Guid.NewGuid().ToString("N"));
            var attachmentRequest = AgentSessionProtocolCodec.SerializeOpen(open);
            fixture.Listener.AfterChannelAllocatedAsync = async (request, channel, token) =>
            {
                if (request.GetRawText() == observationRequest.GetRawText())
                {
                    var writeGate = channel.ArmNextAsyncWrite();
                    observationWrite = writeGate;
                    Assert.True(observationAllocated.TrySetResult(channel));
                    await releaseObservation.Task.WaitAsync(token);
                    if (Volatile.Read(ref cleanupStarted))
                        writeGate.Release();
                }
                else if (request.GetRawText() == attachmentRequest.GetRawText())
                {
                    var writeGate = channel.ArmNextAsyncWrite();
                    attachmentWrite = writeGate;
                    Assert.True(attachmentAllocated.TrySetResult(channel));
                    await releaseAttachment.Task.WaitAsync(token);
                    if (Volatile.Read(ref cleanupStarted))
                        writeGate.Release();
                }
            };

            // A is paused after allocation, then B publishes a different diagnostic LastChannel.
            observationChannel = await observationTransport.ConnectToMessageChannelAsync(observationRequest, cancellation);
            var observationServer = await observationAllocated.Task.WaitAsync(cancellation);
            var attachmentFrames = new ConcurrentQueue<AgentSessionServerFrame>();
            attachmentClient.FrameReceived += (_, frame) => attachmentFrames.Enqueue(frame);
            var expectedSnapshot = await runtime.CaptureSnapshotAsync();
            attaching = RemoteAgentChat.AttachAsync(new RemoteAgentChatAttachOptions
            {
                Client = attachmentClient, OpenRequest = open, ForegroundScheduler = TaskScheduler.Default,
            }, cancellation);
            var attachmentServer = await attachmentAllocated.Task.WaitAsync(cancellation);
            Assert.NotSame(observationServer, attachmentServer);
            Assert.Same(attachmentServer, fixture.Listener.LastChannel);
            Assert.NotNull(observationWrite);
            Assert.NotNull(attachmentWrite);
            var observationWriting = observationWrite.Started;
            var attachmentWriting = attachmentWrite.Started;
            releaseObservation.SetResult();

            // Only A's writer may see the observation. Shared routing starts B's writer instead.
            Assert.Same(observationWriting, await Task.WhenAny(observationWriting, attachmentWriting));
            await observationWriting;
            Assert.False(attachmentWriting.IsCompleted);
            Assert.False(attaching.IsCompleted);
            await observationChannel.DisposeAsync();
            await observationTransport.DisposeAsync(); // Joins A's actual server session and observation lease.
            await observationChannel.Reader.Completion.WaitAsync(cancellation);
            await observationServer.Reader.Completion.WaitAsync(cancellation);
            Assert.False(attachmentTransport.LastChannelCompletion.IsCompleted);
            Assert.False(attachmentServer.Reader.Completion.IsCompleted);
            Assert.Empty(attachmentFrames);

            observationWrite.Release();
            attachmentWrite.Release();
            releaseAttachment.SetResult();
            attached = await attaching;
            await attachmentWriting;
            await attachmentWrite.Completed;
            await AssertHealthyAttachmentAsync(attachmentClient, attached, open, expectedSnapshot, attachmentFrames);
            Assert.False(attachmentTransport.LastChannelCompletion.IsCompleted);
            Assert.False(attachmentServer.Reader.Completion.IsCompleted);
            await attached.DisposeAsync();
            attached = null;
            attaching = null;
            await attachmentTransport.DisposeAsync();
            fixture.Listener.AfterChannelAllocatedAsync = null;
            await runtime.DrainPublicationsAsync();

            // C is a new explicit attachment after A/B have drained, never a retained-cursor reconnect.
            expectedSnapshot = await runtime.CaptureSnapshotAsync();
            await using var freshTransport = fixture.CreateTransport();
            await using var freshClient = new RemoteAgentSessionClient(freshTransport, fixture.Time);
            var freshFrames = new ConcurrentQueue<AgentSessionServerFrame>();
            freshClient.FrameReceived += (_, frame) => freshFrames.Enqueue(frame);
            var freshOpen = fixture.OpenRequest(
                sessionId, AgentSessionOpenIntent.Attach, ScenarioFixture.DefaultOwner, 0, Guid.NewGuid().ToString("N"));
            Assert.NotEqual(open.AttachmentToken, freshOpen.AttachmentToken);
            await using var freshChat = await RemoteAgentChat.AttachAsync(new RemoteAgentChatAttachOptions
            {
                Client = freshClient, OpenRequest = freshOpen, ForegroundScheduler = TaskScheduler.Default,
            }, cancellation);
            await AssertHealthyAttachmentAsync(freshClient, freshChat, freshOpen, expectedSnapshot, freshFrames);

            async Task AssertHealthyAttachmentAsync(
                RemoteAgentSessionClient client,
                RemoteAgentChat chat,
                AgentSessionOpenRequest request,
                AgentSessionSnapshot snapshot,
                ConcurrentQueue<AgentSessionServerFrame> frames)
            {
                await chat.HistoryPopulated;
                Assert.Same(runtime, await fixture.RuntimeAsync(sessionId, 0));
                Assert.Equal(AgentSessionOpenIntent.Attach, request.OpenIntent);
                Assert.Equal(sessionId, request.AgentSessionId);
                Assert.Equal(ScenarioFixture.DefaultOwner, request.ExpectedOwningProfileEntityId);
                Assert.Equal(0, request.ExpectedOwnershipGeneration);
                Assert.Null(request.ReplayCursor);
                Assert.Equal(identity, Assert.IsType<AgentSessionRuntimeIdentity>(client.RestartIdentity));
                Assert.True(chat.IsConnected);
                Assert.Equal([note], TextHistory(chat));
                Assert.Single(owner.History);
                Assert.Single(chat.History);
                Assert.Empty(chat.RunningItems);
                Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
                    JsonSerializer.Serialize(owner.History.ToArray(), AIJsonUtilities.DefaultOptions),
                    JsonSerializer.SerializeToElement(chat.History.ToArray(), AIJsonUtilities.DefaultOptions));
                Assert.Equal(originalCursor.Epoch, client.LastAppliedCursor!.Value.Epoch);
                Assert.True(client.LastAppliedCursor.Value.Sequence > lastHealthyCursor.Sequence);
                var initial = Assert.Single(frames, frame => frame.Type == "session-snapshot");
                Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
                    JsonSerializer.Serialize(snapshot with { ViewerCount = 1 }, AIJsonUtilities.DefaultOptions),
                    JsonSerializer.SerializeToElement(
                        Assert.IsType<SessionSnapshotEvent>(
                            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(initial)).Snapshot,
                        AIJsonUtilities.DefaultOptions));

                var before = client.LastAppliedCursor.Value;
                var revision = chat.InputQueues.Snapshot.Revision;
                var queueRequest = CreateQueue($"health-{revision}", revision);
                var commandPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnCommandPublished(object? sender, AgentSessionServerFrame frame)
                {
                    if (ReferenceEquals(sender, client)
                        && frame.RuntimeEpoch == before.Epoch
                        && frame.Sequence > before.Sequence
                        && frame.Type == "command-completed"
                        && AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)
                            is CommandCompletedEvent completed
                        && completed.CommandId == queueRequest.CommandId)
                        commandPublished.TrySetResult();
                }
                client.FrameReceived += OnCommandPublished;
                try
                {
                    var result = await chat.InputQueues.CreateQueueAsync(queueRequest, cancellation);
                    Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
                    // Command completion can precede public frame dispatch.
                    await commandPublished.Task.WaitAsync(cancellation);
                }
                finally { client.FrameReceived -= OnCommandPublished; }
                await WaitForQueueRevisionAsync(chat, revision + 1);
                await runtime.DrainPublicationsAsync();
                await WaitForCursorAsync(client, runtime.Replay.HighWaterMark);
                Assert.True(client.LastAppliedCursor!.Value.Sequence > before.Sequence);
                Assert.Equal(before.Epoch, client.LastAppliedCursor.Value.Epoch);
                AssertQueueStateEqual(((IAgentChat)owner).InputQueues.Snapshot, chat.InputQueues.Snapshot);
                Assert.Equal([note], TextHistory(chat));
                Assert.Single(chat.History);
                Assert.True(chat.IsConnected);
                var received = frames.ToArray();
                Assert.Equal(["session-snapshot", "queue-changed", "command-completed"],
                    received.Select(frame => frame.Type));
                Assert.True(IsStrictlyIncreasing(received.Select(frame => frame.Sequence)));
                Assert.All(received, frame =>
                {
                    Assert.Equal(AgentSessionProtocol.Version, frame.ProtocolVersion);
                    Assert.Equal(runtime.Epoch, frame.RuntimeEpoch);
                    Assert.NotEqual(Guid.Empty, frame.CorrelationId);
                    Assert.Null(frame.ReplayResetCursor);
                });
                lastHealthyCursor = client.LastAppliedCursor.Value;
            }
        }
        catch (Exception error) { errors.Add(error); }
        finally
        {
            Volatile.Write(ref cleanupStarted, true);
            releaseObservation.TrySetResult();
            releaseAttachment.TrySetResult();
            observationWrite?.Release();
            attachmentWrite?.Release();
            fixture.Listener.AfterChannelAllocatedAsync = null;
            if (observationChannel is not null)
                await CleanupAsync(() => observationChannel.DisposeAsync().AsTask());
            await CleanupAsync(() => observationTransport.DisposeAsync().AsTask());
            if (attaching is not null && attached is null)
                await CleanupAsync(async () => { attached = await attaching; });
            if (attached is not null)
                await CleanupAsync(() => attached.DisposeAsync().AsTask());
            await CleanupAsync(() => attachmentClient.DisposeAsync().AsTask());
            await CleanupAsync(() => attachmentTransport.DisposeAsync().AsTask());
        }
        if (errors.Count != 0)
            throw new AggregateException(errors);

        async Task CleanupAsync(Func<Task> cleanup)
        {
            try { await cleanup(); }
            catch (Exception error) { errors.Add(error); }
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task HistoryPromotion_InterleavedIndependentNotes_KeepAuthoritativeOccurrenceFrontier(
        bool complete, bool reverse)
        => await AssertInterleavedPromotionAsync(complete, reverse, "nonempty");

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false, "empty")]
    [InlineData(true, false, "empty")]
    [InlineData(false, true, "empty")]
    [InlineData(true, true, "empty")]
    [InlineData(false, false, "gap")]
    [InlineData(true, false, "gap")]
    [InlineData(false, true, "gap")]
    [InlineData(true, true, "gap")]
    [InlineData(false, false, "held-join")]
    [InlineData(true, false, "held-join")]
    [InlineData(false, true, "held-join")]
    [InlineData(true, true, "held-join")]
    public async Task HistoryPromotion_DistinctAdmissionRegimes_PreserveCompleteAuthoritativeState(
        bool complete, bool reverse, string regime)
        => await AssertInterleavedPromotionAsync(complete, reverse, regime);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryPromotion_InterleavedBarrier_JoinsMatchingPublicReceipt(bool holdPublicDispatch)
        => await AssertInterleavedPromotionAsync(true, true, "gap", holdPublicDispatch);

    private static async Task AssertInterleavedPromotionAsync(
        bool complete, bool reverse, string regime, bool? holdPublicDispatch = null)
    {
        const string sessionId = "interleaved-promotion";
        await using var fixture = await ScenarioFixture.CreateAsync(Session(sessionId, background: true));
        await using var viewer = await fixture.OpenProxyAsync(sessionId, AgentSessionOpenIntent.Start);
        var owner = await fixture.OwnerChatAsync(sessionId, 0);
        await owner.HistoryPopulated;
        var runtime = await fixture.RuntimeAsync(sessionId, 0);
        var first = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant, AssistantRunId = "first-run",
            Timestamp = fixture.Time.GetUtcNow(), Contents = [new TextContent("promoted Ω")],
        };
        var equal = first with { };
        var later = first with { AssistantRunId = "later-run", Contents = [new TextContent("later owner")] };
        var a = owner.CreateRunningItem(first, equal);
        a.AssistantRunId = "first-run";
        var b = owner.CreateRunningItem(later);
        b.AssistantRunId = "later-run";
        var frames = new ConcurrentQueue<AgentSessionServerFrame>();
        viewer.Client.FrameReceived += (_, frame) => frames.Enqueue(frame);
        owner.History.Add(first);
        owner.History.Add(new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.HelpChatRole,
            Timestamp = fixture.Time.GetUtcNow(), Contents = [new TextContent("independent help")],
        });
        owner.History.AddRange([first, equal, later]);
        owner.History.Add(new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.DiagnosticChatRole,
            Timestamp = fixture.Time.GetUtcNow(), Contents = [new TextContent("independent diagnostic")],
        });
        await SynchronizeAsync();
        Assert.Empty(viewer.Chat.History);
        Assert.DoesNotContain(frames, frame => frame.Type == "history-appended");
        Assert.Equal(6, owner.History.Count);
        Assert.Same(first, owner.History[0]);
        Assert.Same(first, owner.History[2]);
        Assert.Same(equal, owner.History[3]);
        Assert.Equal(first, equal);
        Assert.NotSame(first, equal);
        var cuts = new ConcurrentQueue<RemoteAgentSessionLease.SnapshotReplayCut>();
        runtime.ReplayCutObserved = cut => cuts.Enqueue(cut);
        if (regime == "held-join")
        {
            var expectedSnapshot = await runtime.CaptureSnapshotAsync();
            await using var heldJoining = await fixture.OpenProxyAsync(sessionId, AgentSessionOpenIntent.Attach);
            await runtime.DrainPublicationsAsync();
            var cut = Assert.Single(cuts);
            Assert.Null(cut.Cursor);
            Assert.Equal(1, cut.Generation);
            Assert.Equal(runtime.Epoch, cut.Epoch);
            var snapshotFrame = Assert.Single(runtime.Replay.ReadAfter(new ReplayCursor
            {
                Epoch = cut.Epoch, Sequence = cut.HighWaterMark,
            }).Frames, frame => frame.Type == "session-snapshot");
            Assert.Equal(cut.HighWaterMark + 1, snapshotFrame.Sequence);
            Assert.Null(snapshotFrame.ReplayResetCursor);
            var snapshot = Assert.IsType<SessionSnapshotEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(snapshotFrame)).Snapshot;
            AssertFullSnapshot(expectedSnapshot with { ViewerCount = 2 }, snapshot);
            await SynchronizeAsync();
            AssertHistoryPrefix(6);
            Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(Expected(6),
                JsonSerializer.SerializeToElement(heldJoining.Chat.History.ToArray(), AIJsonUtilities.DefaultOptions));
            Assert.Equal(2, heldJoining.Chat.RunningItems.Count);
            var coveredSequence = snapshotFrame.Sequence;
            Release(reverse ? b : a);
            await SynchronizeAsync();
            AssertHistoryPrefix(6);
            Release(reverse ? a : b);
            await SynchronizeAsync();
            AssertHistoryPrefix(6);
            Assert.Empty(viewer.Chat.RunningItems);
            Assert.DoesNotContain(frames, frame => frame.Sequence > coveredSequence &&
                frame.Type == "history-appended");
            Assert.All(frames.Where(frame => frame.Sequence > coveredSequence && frame.Type == "streaming-completed"),
                frame => Assert.Empty(Assert.IsType<StreamingCompletedEvent>(
                    AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)).Items!));
            owner.History.Add(first);
            await SynchronizeAsync();
            Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
                Expected(6)[..^1] + "," + Expected(1)[1..],
                JsonSerializer.SerializeToElement(viewer.Chat.History.ToArray(), AIJsonUtilities.DefaultOptions));
            Assert.Single(frames, frame => frame.Sequence > coveredSequence && frame.Type == "history-appended");
            return;
        }
        Release(reverse ? b : a);
        await SynchronizeAsync();
        Assert.Equal(reverse ? 0 : 4, viewer.Chat.History.Count);
        AssertHistoryPrefix(reverse ? 0 : 4);
        Release(reverse ? a : b);
        await SynchronizeAsync();
        AssertHistoryPrefix(6);
        Assert.Empty(viewer.Chat.RunningItems);
        Assert.DoesNotContain(frames, frame => frame.Type == "session-snapshot");
        var actual = frames.ToArray();
        Assert.Equal(actual.Length, actual.Select(frame => frame.CorrelationId).Distinct().Count());
        Assert.Equal(Enumerable.Range(0, actual.Length).Select(index => actual[0].Sequence + index),
            actual.Select(frame => frame.Sequence));
        Assert.All(actual, frame =>
        {
            Assert.Equal(AgentSessionProtocol.Version, frame.ProtocolVersion);
            Assert.Equal(runtime.Epoch, frame.RuntimeEpoch);
            Assert.NotEqual(Guid.Empty, frame.CorrelationId);
            Assert.Null(frame.ReplayResetCursor);
        });
        var cursor = viewer.Client.LastAppliedCursor!.Value;
        var disconnected = WaitForDisconnectAsync(viewer.Client);
        await viewer.Transport.DropConnectionsAsync();
        await disconnected;
        await runtime.MarkTransportLostAsync(viewer.OpenRequest.AttachmentToken, 1);
        var queues = ((IAgentChat)owner).InputQueues;
        long seededRevision = queues.Snapshot.Revision;
        if (regime == "nonempty")
        {
            var result = queues.CreateQueue(CreateQueue("offline-replay-seed", seededRevision));
            Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
            Assert.Equal(++seededRevision, result.Revision);
        }
        else if (regime == "gap")
        {
            for (var index = 0; index < 4097; index++)
                await runtime.PublishAsync(new BusyChangedEvent { IsBusy = owner.IsBusy },
                    ct: TestContext.Current.CancellationToken);
        }
        await runtime.DrainPublicationsAsync();
        Assert.Equal(cursor, viewer.Client.LastAppliedCursor);
        var highWater = runtime.Replay.HighWaterMark;
        var replay = runtime.Replay.ReadAfter(cursor);
        Assert.Equal(regime != "gap", replay.IsCovered);
        if (regime == "nonempty") Assert.NotEmpty(replay.Frames);
        else Assert.Empty(replay.Frames);
        if (regime == "empty") Assert.Equal(cursor.Sequence, highWater);
        if (regime == "gap") Assert.True(highWater > cursor.Sequence + 1);
        var expectedReconnectSnapshot = await runtime.CaptureSnapshotAsync();
        var beforeReconnect = frames.Count;
        await viewer.Chat.ReconnectNowAsync(TestContext.Current.CancellationToken);
        await WaitForQueueRevisionAsync(viewer.Chat, seededRevision);
        await runtime.DrainPublicationsAsync();
        var admission = Assert.Single(cuts);
        Assert.Equal(cursor, admission.Cursor);
        Assert.Equal(viewer.OpenRequest.AttachmentToken, admission.AttachmentToken);
        Assert.Equal(2, admission.Generation);
        Assert.Equal(runtime.Epoch, admission.Epoch);
        Assert.Equal(highWater, admission.HighWaterMark);
        Assert.Equal(replay.IsCovered, admission.IsCovered);
        Assert.Equal(replay.Frames.Count, admission.ReplayCount);
        var reconnectFrames = frames.Skip(beforeReconnect).ToArray();
        Assert.NotEmpty(reconnectFrames);
        if (regime == "nonempty")
            Assert.DoesNotContain(frames, frame => frame.Type == "session-snapshot");
        else
        {
            var replacement = Assert.Single(reconnectFrames, frame => frame.Type == "session-snapshot");
            Assert.Equal(highWater + 1, replacement.Sequence);
            Assert.Equal(regime == "gap" ? cursor : (ReplayCursor?)null, replacement.ReplayResetCursor);
            AssertFullSnapshot(expectedReconnectSnapshot with { ViewerCount = 1 },
                Assert.IsType<SessionSnapshotEvent>(
                    AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(replacement)).Snapshot);
        }
        Assert.Equal(Enumerable.Range(0, reconnectFrames.Length)
            .Select(index => (regime == "gap" ? highWater : cursor.Sequence) + 1 + index),
            reconnectFrames.Select(frame => frame.Sequence));
        Assert.All(reconnectFrames, frame =>
        {
            Assert.Equal(AgentSessionProtocol.Version, frame.ProtocolVersion);
            Assert.Equal(runtime.Epoch, frame.RuntimeEpoch);
            Assert.NotEqual(Guid.Empty, frame.CorrelationId);
            if (regime != "gap" || frame.Type != "session-snapshot") Assert.Null(frame.ReplayResetCursor);
        });
        var reconnectCursor = viewer.Client.LastAppliedCursor!.Value;
        await SynchronizeAsync(controlObservation: holdPublicDispatch is not null);
        await runtime.DrainPublicationsAsync();
        Assert.True(viewer.Client.LastAppliedCursor!.Value.Sequence > reconnectCursor.Sequence);
        Assert.Equal(seededRevision + 1, viewer.Chat.InputQueues.Snapshot.Revision);
        AssertQueueStateEqual(queues.Snapshot, viewer.Chat.InputQueues.Snapshot);
        Assert.Equal(frames.Count, frames.Select(frame => frame.CorrelationId).Distinct().Count());
        AssertHistoryPrefix(6);
        Assert.Empty(viewer.Chat.RunningItems);
        if (regime == "nonempty")
            Assert.DoesNotContain(frames, frame => frame.Type == "session-snapshot");
        runtime.ReplayCutObserved = null;
        await using var joining = await fixture.OpenProxyAsync(sessionId, AgentSessionOpenIntent.Attach);
        await runtime.DrainPublicationsAsync();
        Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
            Expected(6), JsonSerializer.SerializeToElement(joining.Chat.History.ToArray(), AIJsonUtilities.DefaultOptions));

        void Release(AgentChatRunningItem item)
        {
            if (!complete) owner.UpdateRunningItem(item, []);
            owner.CompleteRunningItem(item);
        }

        void AssertHistoryPrefix(int count)
        {
            Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(Expected(count),
                JsonSerializer.SerializeToElement(viewer.Chat.History.ToArray(), AIJsonUtilities.DefaultOptions));
        }

        static string Expected(int count)
        {
            string[] items = [
                """{"role":"assistant","timestamp":"2026-09-14T00:00:00+00:00","assistantRunId":"first-run","contents":[{"$type":"text","text":"promoted Ω"}]}""",
                """{"role":"help","timestamp":"2026-09-14T00:00:00+00:00","contents":[{"$type":"text","text":"independent help"}]}""",
                """{"role":"assistant","timestamp":"2026-09-14T00:00:00+00:00","assistantRunId":"first-run","contents":[{"$type":"text","text":"promoted Ω"}]}""",
                """{"role":"assistant","timestamp":"2026-09-14T00:00:00+00:00","assistantRunId":"first-run","contents":[{"$type":"text","text":"promoted Ω"}]}""",
                """{"role":"assistant","timestamp":"2026-09-14T00:00:00+00:00","assistantRunId":"later-run","contents":[{"$type":"text","text":"later owner"}]}""",
                """{"role":"diagnostic","timestamp":"2026-09-14T00:00:00+00:00","contents":[{"$type":"text","text":"independent diagnostic"}]}""",
            ];
            return "[" + string.Join(",", items.Take(count)) + "]";
        }

        async Task SynchronizeAsync(bool controlObservation = false)
        {
            var queues = ((IAgentChat)owner).InputQueues;
            var revision = queues.Snapshot.Revision;
            var request = CreateQueue($"frontier-{revision + 1}", revision);
            var epoch = viewer.Client.LastAppliedCursor!.Value.Epoch;
            var applied = WaitForQueueRevisionAsync(viewer.Chat, revision + 1);
            var received = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dispatchHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var projectionReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var applyProjection = viewer.Client.ApplyProjectionAsync;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            viewer.Client.FrameReceived += OnBarrierFrame;
            if (controlObservation && holdPublicDispatch == true)
                viewer.Client.ApplyProjectionAsync = HoldDispatchAsync;
            try
            {
                var result = queues.CreateQueue(request);
                Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
                Assert.Equal(revision + 1, result.Revision);
                var synchronized = Task.WhenAll(applied, received.Task);
                if (controlObservation)
                {
                    if (holdPublicDispatch == true)
                    {
                        await Task.WhenAll(applied, dispatchHeld.Task).WaitAsync(timeout.Token);
                        Assert.Equal(revision + 1, viewer.Chat.InputQueues.Snapshot.Revision);
                        Assert.False(received.Task.IsCompleted);
                        Assert.False(synchronized.IsCompleted);
                        Assert.DoesNotContain(frames, IsBarrierFrame);
                        releaseDispatch.TrySetResult();
                    }
                    else
                    {
                        await received.Task.WaitAsync(timeout.Token);
                        Assert.True(received.Task.IsCompletedSuccessfully);
                        Assert.Single(frames, IsBarrierFrame);
                    }
                }
                await synchronized.WaitAsync(timeout.Token);
                Assert.Contains(
                    Assert.IsType<QueueChangedEvent>(
                        AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(await received.Task)).Queues,
                    queue => queue.QueueId == result.QueueId && queue.Name == request.Configuration.Name);
                await runtime.DrainPublicationsAsync();
                if (controlObservation)
                    Assert.Single(frames, IsBarrierFrame);
            }
            finally
            {
                releaseDispatch.TrySetResult();
                if (controlObservation && holdPublicDispatch == true)
                    viewer.Client.ApplyProjectionAsync = applyProjection;
                viewer.Client.FrameReceived -= OnBarrierFrame;
                if (dispatchHeld.Task.IsCompletedSuccessfully)
                    await projectionReleased.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await applied;
            }

            bool IsBarrierFrame(AgentSessionServerFrame frame) =>
                frame.RuntimeEpoch == epoch
                && frame.Type == "queue-changed"
                && AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is QueueChangedEvent changed
                && changed.Revision == revision + 1
                && changed.Queues.Any(queue => queue.Name == request.Configuration.Name
                    && queue.Immediacy == request.Configuration.Immediacy
                    && queue.Priority == request.Configuration.Priority);

            void OnBarrierFrame(object? sender, AgentSessionServerFrame frame)
            {
                if (ReferenceEquals(sender, viewer.Client) && IsBarrierFrame(frame))
                    received.TrySetResult(frame);
            }

            async ValueTask HoldDispatchAsync(AgentSessionServerFrame frame)
            {
                if (applyProjection is not null)
                    await applyProjection(frame);
                if (!IsBarrierFrame(frame)) return;
                dispatchHeld.TrySetResult();
                try { await releaseDispatch.Task.WaitAsync(timeout.Token); }
                finally { projectionReleased.TrySetResult(); }
            }
        }
    }

    private static void AssertFullSnapshot(AgentSessionSnapshot expected, AgentSessionSnapshot actual)
    {
        var expectedJson = JsonSerializer.Serialize(expected, AIJsonUtilities.DefaultOptions);
        Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(expectedJson,
            JsonSerializer.SerializeToElement(actual, AIJsonUtilities.DefaultOptions));
        var baseline = JsonNode.Parse(expectedJson)!.AsObject();
        foreach (var property in baseline)
        {
            var missing = baseline.DeepClone().AsObject();
            missing.Remove(property.Key);
            AssertRejected(missing);
            var changed = baseline.DeepClone().AsObject();
            changed[property.Key] = JsonValue.Create("not the authoritative field");
            AssertRejected(changed);
        }
        var historyProperty = baseline.Single(property =>
            property.Key.Equals("history", StringComparison.OrdinalIgnoreCase)).Key;
        var history = baseline[historyProperty]!.AsArray();
        foreach (var indexes in new[]
        {
            new[] { 1, 0, 2, 3, 4, 5 },
            new[] { 0, 1, 3, 4, 5 },
            new[] { 0, 1, 2, 4, 5 },
            new[] { 0, 1, 2, 3, 4, 5, 0 },
        })
        {
            var changed = baseline.DeepClone().AsObject();
            changed[historyProperty] = new JsonArray(indexes.Select(index => history[index]!.DeepClone()).ToArray());
            AssertRejected(changed);
        }
        foreach (var property in history[0]!.AsObject())
        {
            var changed = baseline.DeepClone().AsObject();
            changed[historyProperty]![0]![property.Key] = JsonValue.Create("changed role/run/timestamp/typed content");
            AssertRejected(changed);
        }

        void AssertRejected(JsonNode changed)
            => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(expectedJson,
                    JsonSerializer.SerializeToElement(changed, AIJsonUtilities.DefaultOptions)));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"role":"diagnostic","contents":[{"$type":"text","text":"tail"}],"extra":null}""")]
    [InlineData("""{"role":"diagnostic","contents":"tail"}""")]
    [InlineData("""{"role":"diagnostic","contents":[{"$type":"other","text":"tail"}]}""")]
    [InlineData("""{"role":"assistant","contents":[{"$type":"text","text":"tail"}]}""")]
    [InlineData("""{"role":"diagnostic","contents":[{"$type":"text","text":"other"}]}""")]
    [InlineData("""{"role":"diagnostic","contents":[{"$type":"text","text":1}]}""")]
    [InlineData("""{"role":"diagnostic","contents":[{"$type":"text","text":"tail"},{"$type":"text","text":"tail"}]}""")]
    public void HistoryPromotion_CompleteJsonOracle_RejectsMeaningfulDifferences(string actual)
    {
        const string expected = """{"role":"diagnostic","contents":[{"$type":"text","text":"tail"}]}""";
        using var document = JsonDocument.Parse(actual);
        var error = Assert.ThrowsAny<Xunit.Sdk.XunitException>(
            () => Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(expected, document.RootElement));
        Assert.Contains(expected, error.Message);
        Assert.Contains(actual, error.Message);
    }

    [Theory]
    [InlineData("""[{"value":"a"},{"value":"b"},{"value":"a"}]""", true)]
    [InlineData("""[{"value":"a"},{"value":"a"},{"value":"b"}]""", false)]
    [InlineData("""[{"value":"a"},{"value":"b"}]""", false)]
    [InlineData("""[{"value":"a"},{"value":"b"},{"value":"a"},{"value":"a"}]""", false)]
    public void HistoryPromotion_CompleteJsonOracle_PreservesOrderedOccurrences(string actual, bool equal)
    {
        const string expected = """[{"value":"a"},{"value":"b"},{"value":"a"}]""";
        using var document = JsonDocument.Parse(actual);
        if (equal)
            Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(expected, document.RootElement);
        else
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(
                () => Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(expected, document.RootElement));
    }

    [Fact]
    public void HistoryPromotion_CompleteJsonOracle_AcceptsPresentationOnlyDifferences()
    {
        using var actual = JsonDocument.Parse("""
            { "contents": [ { "text": "\u0074ail", "$type": "text" } ],
              "role": "diagnostic" }
            """);
        Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
            """{"role":"diagnostic","contents":[{"$type":"text","text":"tail"}]}""",
            actual.RootElement);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task HistoryPromotion_NonemptyCompletion_PublishesOnlyUnpublishedHistoryOccurrences(
        bool partialPromotion,
        bool reconnect,
        bool diagnostic)
    {
        const string sessionId = "nonempty-promotion";
        await using var fixture = await ScenarioFixture.CreateAsync(Session(sessionId, background: true));
        await using var first = await fixture.OpenProxyAsync(sessionId, AgentSessionOpenIntent.Start);
        var owner = await fixture.OwnerChatAsync(sessionId, 0);
        await owner.HistoryPopulated;
        var runtime = await fixture.RuntimeAsync(sessionId, 0);
        var promoted = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Timestamp = fixture.Time.GetUtcNow(),
            AssistantRunId = "nonempty-run",
            Contents = [new TextContent("promoted occurrence")],
        };
        var equal = promoted with { };
        var tail = promoted with
        {
            Role = diagnostic ? AgentChatHistoryItem.DiagnosticChatRole : ChatRole.Assistant,
            Contents = [new TextContent("completion tail")],
        };
        var running = owner.CreateRunningItem(promoted, equal, tail);
        Assert.Null(running.AssistantRunId);
        Assert.Equal("nonempty-run", promoted.AssistantRunId);
        running.AssistantRunId = "nonempty-run";
        Assert.Equal("nonempty-run", running.AssistantRunId);
        Assert.Equal(promoted, equal);
        Assert.NotSame(promoted, equal);
        owner.History.AddRange(partialPromotion ? [promoted, promoted, equal] : [promoted, promoted, equal, tail]);
        AgentChatHistoryItem[] expected = partialPromotion
            ? [promoted, promoted, equal]
            : [promoted, promoted, equal, tail];
        await using var joining = await fixture.OpenProxyAsync(sessionId, AgentSessionOpenIntent.Attach);
        await SynchronizeAsync();
        AssertHistories();
        var retired = Assert.Single(first.Chat.RunningItems);
        if (reconnect)
        {
            var disconnected = WaitForDisconnectAsync(first.Client);
            await first.Transport.DropConnectionsAsync();
            await disconnected;
            await runtime.MarkTransportLostAsync(first.OpenRequest.AttachmentToken, 1);
            await first.Chat.ReconnectNowAsync(TestContext.Current.CancellationToken);
            await SynchronizeAsync();
            AssertHistories();
        }
        var frames = new ConcurrentQueue<AgentSessionServerFrame>();
        first.Client.FrameReceived += (_, frame) => frames.Enqueue(frame);
        owner.CompleteRunningItem(running);
        expected = [promoted, promoted, equal, tail];
        await SynchronizeAsync();
        AssertHistories();
        Assert.Equal(4, owner.History.Count);
        Assert.Same(promoted, owner.History[0]);
        Assert.Same(promoted, owner.History[1]);
        Assert.Same(equal, owner.History[2]);
        Assert.Same(tail, owner.History[3]);
        Assert.Empty(first.Chat.RunningItems);
        Assert.Empty(joining.Chat.RunningItems);
        var completed = Assert.IsType<StreamingCompletedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                Assert.Single(frames, frame => frame.Type == "streaming-completed")));
        Assert.Equal(partialPromotion ? 1 : 0, completed.Items!.Count);
        if (partialPromotion)
        {
            var expectedTail = diagnostic
                ? """{"role":"diagnostic","timestamp":"2026-09-14T00:00:00+00:00","assistantRunId":"nonempty-run","contents":[{"$type":"text","text":"completion tail"}]}"""
                : """{"role":"assistant","timestamp":"2026-09-14T00:00:00+00:00","assistantRunId":"nonempty-run","contents":[{"$type":"text","text":"completion tail"}]}""";
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"Expected complete completion item:\n{expectedTail}\nActual complete completion item:\n{completed.Items[0].GetRawText()}");
            Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(expectedTail, completed.Items[0]);
        }
        var ordered = frames.ToArray();
        Assert.Equal(ordered.Select(frame => frame.Sequence).Order(), ordered.Select(frame => frame.Sequence));
        Assert.DoesNotContain(frames, frame => frame.Type == "history-appended");

        // A new occurrence is still publishable even when its exact reference was in the snapshot.
        owner.History.Add(promoted);
        expected = [promoted, promoted, equal, tail, promoted];
        await SynchronizeAsync();
        AssertHistories();
        Assert.Equal(5, first.Chat.History.Count);
        Assert.Single(frames, frame => frame.Type == "history-appended");
        await joining.Chat.DisposeAsync();
        retired.Items.Add(tail);
        await SynchronizeAsync(includeJoining: false);
        AssertHistories(includeJoining: false);
        Assert.Empty(first.Chat.RunningItems);
        Assert.Equal(5, joining.Chat.History.Count);
        Assert.True(first.Chat.IsConnected);

        void AssertHistories(bool includeJoining = true)
        {
            var payload = JsonSerializer.Serialize(expected, AIJsonUtilities.DefaultOptions);
            Assert.Equal(payload, JsonSerializer.Serialize(owner.History.ToArray(), AIJsonUtilities.DefaultOptions));
            Assert.Equal(payload, JsonSerializer.Serialize(first.Chat.History.ToArray(), AIJsonUtilities.DefaultOptions));
            if (includeJoining)
                Assert.Equal(payload, JsonSerializer.Serialize(joining.Chat.History.ToArray(), AIJsonUtilities.DefaultOptions));
        }

        async Task SynchronizeAsync(bool includeJoining = true)
        {
            var queues = ((IAgentChat)owner).InputQueues;
            var revision = queues.Snapshot.Revision;
            var firstApplied = WaitForQueueRevisionAsync(first.Chat, revision + 1);
            var joiningApplied = includeJoining
                ? WaitForQueueRevisionAsync(joining.Chat, revision + 1) : Task.CompletedTask;
            var result = queues.CreateQueue(CreateQueue($"barrier-{revision + 1}", revision));
            Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
            Assert.Equal(revision + 1, result.Revision);
            await Task.WhenAll(firstApplied, joiningApplied);
        }
    }

    [Theory]
    [InlineData("history", false, false)]
    [InlineData("history", true, false)]
    [InlineData("running", false, false)]
    [InlineData("running", true, false)]
    [InlineData("attach", false, false)]
    [InlineData("attach", true, false)]
    [InlineData("attach", true, true)]
    public async Task HistoryPromotion_SnapshotThenRelease_PreservesOrderedOccurrencesAcrossViewers(
        string snapshotSource,
        bool reconnectBeforeRelease,
        bool forceReplayGap)
        => await AssertSnapshotPromotionAsync(snapshotSource, reconnectBeforeRelease, forceReplayGap);

    [Theory]
    [InlineData("history", false, false, false)]
    [InlineData("history", true, false, false)]
    [InlineData("running", false, false, false)]
    [InlineData("running", true, false, false)]
    [InlineData("attach", false, false, false)]
    [InlineData("attach", true, false, false)]
    [InlineData("attach", true, true, false)]
    [InlineData("history", false, false, true)]
    [InlineData("history", true, false, true)]
    [InlineData("running", false, false, true)]
    [InlineData("running", true, false, true)]
    [InlineData("attach", false, false, true)]
    [InlineData("attach", true, false, true)]
    [InlineData("attach", true, true, true)]
    public async Task HistoryPromotion_QueueFrameReceipt_OrdersProjectionAndPublicDispatch(
        string snapshotSource,
        bool reconnectBeforeRelease,
        bool forceReplayGap,
        bool holdPublicDispatch)
        => await AssertSnapshotPromotionAsync(
            snapshotSource, reconnectBeforeRelease, forceReplayGap, holdPublicDispatch);

    private static async Task AssertSnapshotPromotionAsync(
        string snapshotSource,
        bool reconnectBeforeRelease,
        bool forceReplayGap,
        bool? holdPublicDispatch = null)
    {
        const string sessionId = "snapshot-promotion";
        await using var fixture = await ScenarioFixture.CreateAsync(Session(sessionId, background: true));
        await using var first = await fixture.OpenProxyAsync(sessionId, AgentSessionOpenIntent.Start);
        var owner = await fixture.OwnerChatAsync(sessionId, 0);
        await owner.HistoryPopulated;
        var runtime = await fixture.RuntimeAsync(sessionId, 0);
        var promoted = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Timestamp = fixture.Time.GetUtcNow(),
            AssistantRunId = "promoted-run",
            Contents = [new TextContent("promoted")],
        };
        var equal = promoted with { };
        var other = promoted with { AssistantRunId = "other-run", Contents = [new TextContent("other")] };
        Assert.Equal(promoted, equal);
        Assert.NotSame(promoted, equal);
        var running = owner.CreateRunningItem(promoted, equal);
        owner.History.AddRange([promoted, other, promoted, equal]);
        if (snapshotSource == "history")
            owner.History.ReplaceAll([promoted, other, promoted, equal]);
        else if (snapshotSource == "running")
            owner.RunningItems.ReplaceAll([running]);

        await using var joining = await fixture.OpenProxyAsync(sessionId, AgentSessionOpenIntent.Attach);
        await SynchronizeAsync();
        AssertHistories();
        Assert.Equal(4, owner.History.Count);
        Assert.Same(promoted, owner.History[0]);
        Assert.Same(other, owner.History[1]);
        Assert.Same(promoted, owner.History[2]);
        Assert.Same(equal, owner.History[3]);
        Assert.Equal(2, Assert.Single(first.Chat.RunningItems).Items.Count);
        Assert.Equal(2, Assert.Single(joining.Chat.RunningItems).Items.Count);
        var retired = Assert.Single(first.Chat.RunningItems);
        var appendEvents = new ConcurrentQueue<AgentSessionServerFrame>();
        first.Client.FrameReceived += (_, frame) =>
        {
            if (frame.Type == "history-appended") appendEvents.Enqueue(frame);
        };
        if (reconnectBeforeRelease)
        {
            var disconnected = WaitForDisconnectAsync(first.Client);
            await first.Transport.DropConnectionsAsync();
            await disconnected;
            await runtime.MarkTransportLostAsync(first.OpenRequest.AttachmentToken, generation: 1);
            var cursor = first.Client.LastAppliedCursor!.Value;
            if (forceReplayGap)
            {
                // Evict the actual client's cursor using the production retention bound.
                for (var index = 0; index < 4097; index++)
                    await runtime.PublishAsync(new BusyChangedEvent { IsBusy = owner.IsBusy },
                        ct: TestContext.Current.CancellationToken);
                Assert.False(runtime.Replay.ReadAfter(cursor).IsCovered);
            }
            else
                Assert.True(runtime.Replay.ReadAfter(cursor).IsCovered);
            var reconnectFrames = new ConcurrentQueue<AgentSessionServerFrame>();
            void OnReconnectFrame(object? sender, AgentSessionServerFrame frame) => reconnectFrames.Enqueue(frame);
            first.Client.FrameReceived += OnReconnectFrame;
            var collectorRegistered = true;
            try
            {
                await first.Chat.ReconnectNowAsync(TestContext.Current.CancellationToken);
                await SynchronizeAsync(
                    controlObservation: holdPublicDispatch.HasValue,
                    assertCollectorRegistered: () => Assert.True(collectorRegistered),
                    observedFrames: reconnectFrames);
            }
            finally
            {
                first.Client.FrameReceived -= OnReconnectFrame;
                collectorRegistered = false;
            }
            AssertHistories();
            if (forceReplayGap)
            {
                Assert.NotSame(retired, Assert.Single(first.Chat.RunningItems));
                var snapshotFrame = Assert.Single(reconnectFrames, frame => frame.Type == "session-snapshot");
                Assert.Equal(cursor, snapshotFrame.ReplayResetCursor);
                Assert.Equal(2, Assert.IsType<SessionSnapshotEvent>(
                    AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(snapshotFrame)).Snapshot.ViewerCount);
            }
            else
            {
                Assert.Same(retired, Assert.Single(first.Chat.RunningItems));
                Assert.DoesNotContain(reconnectFrames, frame => frame.Type == "session-snapshot");
                Assert.Contains(reconnectFrames, frame => frame.Type == "session-retention-changed"
                    && Assert.IsType<SessionRetentionChangedEvent>(
                        AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)).ViewerCount == 2);
            }
            var frames = reconnectFrames.ToArray();
            Assert.NotEmpty(frames);
            Assert.Equal(Enumerable.Range(0, frames.Length).Select(offset => frames[0].Sequence + offset),
                frames.Select(frame => frame.Sequence));
            Assert.Contains(frames, frame => frame.Type == "queue-changed");
            Assert.True(first.Chat.IsConnected);
            Assert.Equal(2, first.Chat.ViewerCount);
        }
        else if (holdPublicDispatch.HasValue)
        {
            var frames = new ConcurrentQueue<AgentSessionServerFrame>();
            void OnFrame(object? sender, AgentSessionServerFrame frame) => frames.Enqueue(frame);
            first.Client.FrameReceived += OnFrame;
            var collectorRegistered = true;
            try
            {
                await SynchronizeAsync(
                    controlObservation: true,
                    assertCollectorRegistered: () => Assert.True(collectorRegistered),
                    observedFrames: frames);
            }
            finally
            {
                first.Client.FrameReceived -= OnFrame;
                collectorRegistered = false;
            }
            Assert.NotEmpty(frames);
            Assert.Equal(Enumerable.Range(0, frames.Count).Select(offset => frames.First().Sequence + offset),
                frames.Select(frame => frame.Sequence));
            Assert.Contains(frames, frame => frame.Type == "queue-changed");
            AssertHistories();
        }

        owner.UpdateRunningItem(running, []);
        owner.CompleteRunningItem(running);
        await SynchronizeAsync();
        AssertHistories();
        Assert.Equal(4, owner.History.Count);
        Assert.Empty(first.Chat.RunningItems);
        Assert.Empty(joining.Chat.RunningItems);
        Assert.Empty(appendEvents);

        // A later occurrence of exactly the same reference is not owned by the earlier snapshot.
        var next = owner.CreateRunningItem(promoted, equal);
        owner.History.AddRange([equal, promoted, promoted]);
        owner.UpdateRunningItem(next, []);
        owner.CompleteRunningItem(next);
        await SynchronizeAsync();
        AssertHistories();
        Assert.Equal(7, owner.History.Count);
        Assert.Same(equal, owner.History[4]);
        Assert.Same(promoted, owner.History[5]);
        Assert.Same(promoted, owner.History[6]);
        Assert.Equal(3, appendEvents.Count);
        Assert.All(appendEvents, frame => Assert.Equal("promoted-run",
            Assert.IsType<HistoryAppendedEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame))
                .Item.Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!.AssistantRunId));

        // A replacement generation reuses positions without inheriting their publication ownership.
        owner.History.ReplaceAll([other]);
        var final = owner.CreateRunningItem(promoted, equal);
        owner.History.AddRange([promoted, equal, promoted]);
        owner.UpdateRunningItem(final, []);
        owner.CompleteRunningItem(final);
        await SynchronizeAsync();
        AssertHistories();
        Assert.Equal(4, owner.History.Count);
        Assert.Equal(6, appendEvents.Count);
        Assert.Same(promoted, owner.History[1]);
        Assert.Same(equal, owner.History[2]);
        Assert.Same(promoted, owner.History[3]);

        await joining.Chat.DisposeAsync();
        retired.Items.Add(other);
        owner.History.Add(other);
        await SynchronizeAsync(includeJoining: false);
        Assert.Equal(SerializeHistory(owner), SerializeHistory(first.Chat));
        Assert.Equal(4, joining.Chat.History.Count);
        Assert.Empty(first.Chat.RunningItems);
        Assert.False(first.Chat.IsBusy);
        Assert.True(first.Chat.IsConnected);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"REACHED snapshot-promotion/full-oracles source={snapshotSource} reconnect={reconnectBeforeRelease} gap={forceReplayGap} hold={holdPublicDispatch}");

        void AssertHistories()
        {
            Assert.Equal(SerializeHistory(owner), SerializeHistory(first.Chat));
            Assert.Equal(SerializeHistory(owner), SerializeHistory(joining.Chat));
            Assert.Equal(owner.History.Count, first.Chat.History.Count);
            Assert.Equal(owner.History.Count, joining.Chat.History.Count);
        }

        static string SerializeHistory(IAgentChat chat) =>
            JsonSerializer.Serialize(chat.History.ToArray(), AIJsonUtilities.DefaultOptions);

        async Task SynchronizeAsync(
            bool includeJoining = true,
            bool controlObservation = false,
            Action? assertCollectorRegistered = null,
            ConcurrentQueue<AgentSessionServerFrame>? observedFrames = null)
        {
            var queues = ((IAgentChat)owner).InputQueues;
            var currentRevision = queues.Snapshot.Revision;
            var revision = currentRevision + 1;
            var request = CreateQueue($"barrier-{revision}", currentRevision);
            var epoch = first.Client.LastAppliedCursor!.Value.Epoch;
            var received = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dispatchHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var projectionReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var applyProjection = first.Client.ApplyProjectionAsync;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var firstApplied = WaitForQueueRevisionAsync(first.Chat, revision);
            var joiningApplied = includeJoining ? WaitForQueueRevisionAsync(joining.Chat, revision) : Task.CompletedTask;
            first.Client.FrameReceived += OnBarrierFrame;
            if (controlObservation && holdPublicDispatch == true)
                first.Client.ApplyProjectionAsync = HoldDispatchAsync;
            try
            {
                var result = queues.CreateQueue(request);
                Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
                Assert.Equal(revision, result.Revision);
                if (controlObservation)
                {
                    if (holdPublicDispatch == true)
                    {
                        var synchronized = Task.WhenAll(firstApplied, joiningApplied, received.Task);
                        await Task.WhenAll(firstApplied, joiningApplied, dispatchHeld.Task).WaitAsync(timeout.Token);
                        Assert.Equal(revision, first.Chat.InputQueues.Snapshot.Revision);
                        Assert.Equal(revision, joining.Chat.InputQueues.Snapshot.Revision);
                        Assert.False(received.Task.IsCompleted);
                        Assert.False(synchronized.IsCompleted);
                        assertCollectorRegistered!();
                        Assert.DoesNotContain(observedFrames!, IsBarrierFrame);
                        TestContext.Current.TestOutputHelper!.WriteLine(
                            $"REACHED projection-before-public revision={revision} queue={result.QueueId} epoch={epoch} collector=registered receipt=pending");
                        releaseDispatch.TrySetResult();
                    }
                    else
                    {
                        await received.Task.WaitAsync(timeout.Token);
                        Assert.True(received.Task.IsCompletedSuccessfully);
                        assertCollectorRegistered!();
                        Assert.Single(observedFrames!, IsBarrierFrame);
                        TestContext.Current.TestOutputHelper!.WriteLine(
                            $"REACHED public-before-wait revision={revision} queue={result.QueueId} epoch={epoch} collector=registered receipt=completed");
                    }
                }
                await Task.WhenAll(firstApplied, joiningApplied, received.Task).WaitAsync(timeout.Token);
                Assert.Contains(
                    Assert.IsType<QueueChangedEvent>(
                        AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(await received.Task)).Queues,
                    queue => queue.QueueId == result.QueueId && queue.Name == request.Configuration.Name);
                if (controlObservation)
                {
                    Assert.Single(observedFrames!, IsBarrierFrame);
                    TestContext.Current.TestOutputHelper!.WriteLine(
                        $"REACHED matching-public-receipt revision={revision} queue={result.QueueId} sequence={(await received.Task).Sequence}");
                }
            }
            finally
            {
                releaseDispatch.TrySetResult();
                if (controlObservation && holdPublicDispatch == true)
                    first.Client.ApplyProjectionAsync = applyProjection;
                first.Client.FrameReceived -= OnBarrierFrame;
                if (dispatchHeld.Task.IsCompletedSuccessfully)
                    await projectionReleased.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await Task.WhenAll(firstApplied, joiningApplied);
            }

            bool IsBarrierFrame(AgentSessionServerFrame frame) =>
                frame.RuntimeEpoch == epoch
                && frame.Type == "queue-changed"
                && AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is QueueChangedEvent changed
                && changed.Revision == revision
                && changed.Queues.Any(queue => queue.Name == request.Configuration.Name
                    && queue.Immediacy == request.Configuration.Immediacy
                    && queue.Priority == request.Configuration.Priority);

            void OnBarrierFrame(object? sender, AgentSessionServerFrame frame)
            {
                if (ReferenceEquals(sender, first.Client) && IsBarrierFrame(frame))
                    received.TrySetResult(frame);
            }

            async ValueTask HoldDispatchAsync(AgentSessionServerFrame frame)
            {
                if (applyProjection is not null)
                    await applyProjection(frame);
                if (!IsBarrierFrame(frame))
                    return;
                dispatchHeld.TrySetResult();
                try { await releaseDispatch.Task.WaitAsync(timeout.Token); }
                finally { projectionReleased.TrySetResult(); }
            }
        }
    }

    private static async Task WaitForViewerCountAsync(RemoteAgentSessionLease runtime, int expected)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCountChanged(int count)
        {
            if (count == expected) changed.TrySetResult();
        }
        runtime.ViewerCountChanged += OnCountChanged;
        try
        {
            if (runtime.ViewerCount == expected) changed.TrySetResult();
            await changed.Task.WaitAsync(timeout.Token);
        }
        finally { runtime.ViewerCountChanged -= OnCountChanged; }
    }

    [Fact]
    public async Task OwnerRunningRow_RemoteAndLocalViewers_TracksAuthoritativeCountWithoutOwnerLease()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("viewer-count", background: true));
        await using var first = await fixture.OpenProxyAsync("viewer-count", AgentSessionOpenIntent.Start);
        var runtime = await fixture.RuntimeAsync("viewer-count", 0);
        var row = Assert.Single(fixture.RunningChats.RunningSessions);
        Assert.Equal(1, row.ViewerCount);
        Assert.Same(runtime.Chat, fixture.RetainedChat("viewer-count"));
        await using var second = await fixture.OpenProxyAsync("viewer-count", AgentSessionOpenIntent.Attach);
        await using var local = await fixture.AcquireOwnerViewerAsync("viewer-count");
        Assert.Equal(3, row.ViewerCount);
        await local.DisposeAsync();
        Assert.Equal(2, row.ViewerCount);
        var oneRemaining = WaitForCountAsync(1);
        await runtime.ReleaseAsync(second.OpenRequest.AttachmentToken, 1);
        Assert.Equal(1, row.ViewerCount);
        await second.DisposeAsync();
        await oneRemaining;
        await first.Chat.SetContinueInBackgroundAsync(false, TestContext.Current.CancellationToken);
        Assert.False(row.ContinueInBackground);
        Assert.Null(fixture.RetainedChat("viewer-count"));
        await first.Chat.SetContinueInBackgroundAsync(true, TestContext.Current.CancellationToken);
        Assert.True(row.ContinueInBackground);
        Assert.Same(runtime.Chat, fixture.RetainedChat("viewer-count"));
        var noViewers = WaitForCountAsync(0);
        await first.Transport.DropConnectionsAsync();
        await noViewers;
        Assert.False(runtime.IsFenced);
        Assert.Same(runtime.Chat, fixture.RetainedChat("viewer-count"));
        await using var reconnected = await fixture.OpenProxyAsync(
            "viewer-count", AgentSessionOpenIntent.Attach,
            attachmentToken: first.OpenRequest.AttachmentToken,
            cursor: new ReplayCursor { Epoch = runtime.Epoch, Sequence = runtime.Replay.HighWaterMark });
        Assert.Equal(1, row.ViewerCount);
        await runtime.ReleaseAsync(reconnected.OpenRequest.AttachmentToken, 2);
        Assert.Equal(0, row.ViewerCount);

        async Task WaitForCountAsync(int expected)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs arguments)
            {
                if (row.ViewerCount == expected)
                    changed.TrySetResult();
            }
            row.PropertyChanged += OnChanged;
            try
            {
                if (row.ViewerCount == expected)
                    changed.TrySetResult();
                await changed.Task.WaitAsync(TestContext.Current.CancellationToken);
            }
            finally { row.PropertyChanged -= OnChanged; }
        }
    }

    [Fact]
    public async Task TransportFrames_SnapshotAndConcurrentDeltas_ArriveInSequence()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("frames", background: true));
        await using var first = await fixture.OpenProxyAsync("frames", AgentSessionOpenIntent.Start);
        await using var second = await fixture.OpenProxyAsync("frames", AgentSessionOpenIntent.Attach);
        var firstSequences = new ConcurrentQueue<long>();
        var secondSequences = new ConcurrentQueue<long>();
        first.Client.FrameReceived += (_, frame) => firstSequences.Enqueue(frame.Sequence);
        second.Client.FrameReceived += (_, frame) => secondSequences.Enqueue(frame.Sequence);
        var firstReady = WaitForQueueRevisionAsync(first.Chat, 2);
        var secondReady = WaitForQueueRevisionAsync(second.Chat, 2);
        await first.Chat.InputQueues.CreateQueueAsync(
            CreateQueue("delta-one", 0),
            TestContext.Current.CancellationToken);
        await second.Chat.InputQueues.CreateQueueAsync(
            CreateQueue("delta-two", 1),
            TestContext.Current.CancellationToken);

        await Task.WhenAll(firstReady, secondReady);
        var runtime = await fixture.RuntimeAsync("frames", 0);
        var highWaterMark = runtime.Replay.HighWaterMark;
        await Task.WhenAll(
            WaitForCursorAsync(first.Client, highWaterMark),
            WaitForCursorAsync(second.Client, highWaterMark));
        var ownerQueues = ((IAgentChat)runtime.Chat).InputQueues;
        AssertQueueStateEqual(first.Chat.InputQueues.Snapshot, second.Chat.InputQueues.Snapshot);
        AssertQueueStateEqual(ownerQueues.Snapshot, first.Chat.InputQueues.Snapshot);
        Assert.True(IsStrictlyIncreasing(firstSequences));
        Assert.True(IsStrictlyIncreasing(secondSequences));
        Assert.Equal(first.Client.LastAppliedCursor?.Epoch, second.Client.LastAppliedCursor?.Epoch);
        Assert.True(first.Client.LastAppliedCursor?.Sequence >= highWaterMark);
        Assert.True(second.Client.LastAppliedCursor?.Sequence >= highWaterMark);
    }

    [Fact]
    public async Task Reconnect_RetainedCursor_ReplaysExactlyOnce()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("replay", background: true));
        await using var proxy = await fixture.OpenProxyAsync("replay", AgentSessionOpenIntent.Start);
        var original = proxy.Client.LastAppliedCursor!.Value;
        var disconnected = WaitForDisconnectAsync(proxy.Client);

        await proxy.Transport.DropConnectionsAsync();
        await disconnected;
        var owner = await fixture.OwnerChatAsync("replay", 0);
        var ownerUpdated = WaitForHistoryCountAsync(owner, 1);
        owner.EnqueueSystemNote("while-disconnected");
        await ownerUpdated;
        var replayed = WaitForHistoryCountAsync(proxy.Chat, 1);

        await proxy.Chat.ReconnectNowAsync(TestContext.Current.CancellationToken);
        await replayed;

        Assert.Equal(["while-disconnected"], TextHistory(proxy.Chat));
        Assert.Equal(original.Epoch, proxy.Client.LastAppliedCursor!.Value.Epoch);
        Assert.True(proxy.Client.LastAppliedCursor.Value.Sequence > original.Sequence);
    }

    [Fact]
    public async Task Reconnect_ReplayGap_UsesSnapshotAtHighWaterMark()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("gap", background: true));
        var token = Guid.NewGuid().ToString("N");
        await using var original = await fixture.OpenProxyAsync(
            "gap", AgentSessionOpenIntent.Start, attachmentToken: token);
        var disconnected = WaitForDisconnectAsync(original.Client);
        await original.Transport.DropConnectionsAsync();
        await disconnected;
        await original.Chat.DisposeAsync();
        var owner = await fixture.OwnerChatAsync("gap", 0);
        var ownerUpdated = WaitForHistoryCountAsync(owner, 1);
        owner.EnqueueSystemNote("authoritative-snapshot");
        await ownerUpdated;

        await using var replacement = await fixture.OpenProxyAsync(
            "gap",
            AgentSessionOpenIntent.Attach,
            attachmentToken: token,
            cursor: new ReplayCursor
            {
                Epoch = new RuntimeEpoch { Value = Guid.NewGuid() },
                Sequence = 0,
            });

        Assert.Equal(["authoritative-snapshot"], TextHistory(replacement.Chat));
        Assert.Equal(
            (await fixture.RuntimeAsync("gap", 0)).Replay.HighWaterMark,
            replacement.Client.LastAppliedCursor!.Value.Sequence);
    }

    [Fact]
    public async Task PausableTaskScheduler_AfterLastTaskRuns_WaitsForNextAdmission()
    {
        var scheduler = new PausableTaskScheduler();
        var releaseAdmission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admissionHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipts = new List<int>();
        scheduler.Pause();
        var first = Task.Factory.StartNew(
            () => receipts.Add(1), CancellationToken.None, TaskCreationOptions.None, scheduler);
        Task second = Task.CompletedTask;
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task availability = Task.CompletedTask;
        try
        {
            await scheduler.WaitForQueuedTaskAsync(waiting.Token);
            scheduler.RunNext();
            await first;
            Assert.Equal([1], receipts);

            second = AdmitSecondAsync();
            await admissionHeld.Task.WaitAsync(waiting.Token);
            availability = scheduler.WaitForQueuedTaskAsync(waiting.Token);
            Assert.False(availability.IsCompleted);
            Assert.False(second.IsCompleted);

            releaseAdmission.SetResult();
            await admitted.Task.WaitAsync(waiting.Token);
            await availability;
            Assert.Equal([1], receipts);
            scheduler.RunNext();
            await second;
            Assert.Equal([1, 2], receipts);
        }
        finally
        {
            releaseAdmission.TrySetResult();
            waiting.Cancel();
            scheduler.Resume();
            await Task.WhenAll(first, second);
            if (availability.IsCanceled)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => availability);
        }

        async Task AdmitSecondAsync()
        {
            admissionHeld.SetResult();
            await releaseAdmission.Task;
            var execution = Task.Factory.StartNew(
                () => receipts.Add(2), CancellationToken.None, TaskCreationOptions.None, scheduler);
            admitted.SetResult();
            await execution;
        }
    }

    [Fact]
    public async Task PausableTaskScheduler_RepeatedEmptyTransitions_ExecutesEachAdmittedTaskOnce()
    {
        var scheduler = new PausableTaskScheduler();
        var receipts = new List<int>();
        var executions = new List<Task>();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task availability = Task.CompletedTask;
        scheduler.Pause();
        try
        {
            for (var cycle = 1; cycle <= 3; cycle++)
            {
                availability = scheduler.WaitForQueuedTaskAsync(waiting.Token);
                Assert.False(availability.IsCompleted);
                var identity = cycle;
                var execution = Task.Factory.StartNew(
                    () => receipts.Add(identity), CancellationToken.None, TaskCreationOptions.None, scheduler);
                executions.Add(execution);
                await availability;
                Assert.Equal(Enumerable.Range(1, cycle - 1), receipts);
                scheduler.RunNext();
                await execution;
                Assert.Equal(Enumerable.Range(1, cycle), receipts);
            }

            executions.Add(Task.Factory.StartNew(
                () => receipts.Add(4), CancellationToken.None, TaskCreationOptions.None, scheduler));
            executions.Add(Task.Factory.StartNew(
                () => receipts.Add(5), CancellationToken.None, TaskCreationOptions.None, scheduler));
            scheduler.RunNext();
            await scheduler.WaitForQueuedTaskAsync(waiting.Token);
            scheduler.RunNext();
            await Task.WhenAll(executions);
            Assert.Equal([1, 2, 3, 4, 5], receipts);
            availability = scheduler.WaitForQueuedTaskAsync(waiting.Token);
            Assert.False(availability.IsCompleted);
        }
        finally
        {
            waiting.Cancel();
            scheduler.Resume();
            await Task.WhenAll(executions);
            if (availability.IsCanceled)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => availability);
        }
    }

    [Fact]
    public async Task PausableTaskScheduler_EmptyQueueWaitCancellation_DoesNotConsumeFutureTask()
    {
        var scheduler = new PausableTaskScheduler();
        var receipts = new List<int>();
        using var cancelled = new CancellationTokenSource();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task execution = Task.CompletedTask;
        Task availability = Task.CompletedTask;
        scheduler.Pause();
        var cancelledWait = scheduler.WaitForQueuedTaskAsync(cancelled.Token);
        try
        {
            Assert.False(cancelledWait.IsCompleted);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait);
            availability = scheduler.WaitForQueuedTaskAsync(waiting.Token);
            Assert.False(availability.IsCompleted);
            execution = Task.Factory.StartNew(
                () => receipts.Add(1), CancellationToken.None, TaskCreationOptions.None, scheduler);
            await availability;
            Assert.Empty(receipts);
            Assert.False(execution.IsCompleted);
            scheduler.RunNext();
            await execution;
            Assert.Equal([1], receipts);
            Assert.True(cancelledWait.IsCanceled);
            availability = scheduler.WaitForQueuedTaskAsync(waiting.Token);
            Assert.False(availability.IsCompleted);
        }
        finally
        {
            cancelled.Cancel();
            waiting.Cancel();
            scheduler.Resume();
            await execution;
            if (availability.IsCanceled)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => availability);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait);
        }
    }

    [Fact]
    public async Task Reconnect_RepeatedReplayGaps_CompleteAfterSameProxyProjectionConverges()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(
            Session("repeated-projection-gap", background: true));
        var scheduler = new PausableTaskScheduler();
        var attachmentToken = Guid.NewGuid().ToString("N");
        await using var proxy = await fixture.OpenProxyAsync(
            "repeated-projection-gap",
            AgentSessionOpenIntent.Start,
            attachmentToken: attachmentToken,
            foregroundScheduler: scheduler);
        var runtime = await fixture.RuntimeAsync("repeated-projection-gap", 0);
        var owner = await fixture.OwnerChatAsync("repeated-projection-gap", 0);

        for (var cycle = 1; cycle <= 2; cycle++)
        {
            var disconnected = WaitForDisconnectAsync(proxy.Client);
            await proxy.Transport.DropConnectionsAsync();
            await disconnected;
            await runtime.MarkTransportLostAsync(attachmentToken, generation: cycle);

            var ownerUpdated = WaitForHistoryCountAsync(owner, cycle);
            owner.EnqueueSystemNote($"authoritative-{cycle}");
            await ownerUpdated;
            for (var index = 0; index < 4097; index++)
            {
                await runtime.PublishAsync(
                    new BusyChangedEvent { IsBusy = index % 2 == 0 },
                    ct: TestContext.Current.CancellationToken);
            }

            scheduler.Pause();
            Task reconnecting = Task.CompletedTask;
            try
            {
                reconnecting = proxy.Chat.ReconnectNowAsync(TestContext.Current.CancellationToken);
                await scheduler.WaitForQueuedTaskAsync(TestContext.Current.CancellationToken);

                Assert.False(reconnecting.IsCompleted, reconnecting.Exception?.ToString());
                Assert.Equal(cycle - 1, TextHistory(proxy.Chat).Length);

                scheduler.RunNext();
                Assert.Equal(
                    Enumerable.Range(1, cycle).Select(index => $"authoritative-{index}"),
                    TextHistory(proxy.Chat));
                Assert.False(reconnecting.IsCompleted, reconnecting.Exception?.ToString());

                await scheduler.WaitForQueuedTaskAsync(TestContext.Current.CancellationToken);
                scheduler.RunNext();
                await reconnecting;
            }
            finally
            {
                scheduler.Resume();
                await reconnecting;
            }

            Assert.Equal(runtime.Replay.HighWaterMark, proxy.Client.LastAppliedCursor!.Value.Sequence);
            Assert.Equal(owner.IsBusy, proxy.Chat.IsBusy);
        }
    }

    [Fact]
    public async Task Reconnect_ReplayGap_SameClientReplacesSnapshotAndContinuesContiguously()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(
            Session("same-client-gap", background: true));
        await using var transport = fixture.CreateTransport();
        await using var client = new RemoteAgentSessionClient(transport, fixture.Time);
        var attachmentToken = Guid.NewGuid().ToString("N");
        var request = fixture.OpenRequest(
            "same-client-gap",
            AgentSessionOpenIntent.Start,
            ScenarioFixture.DefaultOwner,
            generation: 0,
            attachmentToken);
        await client.ConnectAsync(request, TestContext.Current.CancellationToken);
        var owner = await fixture.OwnerChatAsync("same-client-gap", 0);
        var ownerQueues = ((IAgentChat)owner).InputQueues;
        var queueReceived = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameReceived += OnInitialFrame;
        var initialResult = ownerQueues.CreateQueue(CreateQueue("before-gap", 0));
        Assert.Equal(AgentInputQueueCommandStatus.Applied, initialResult.Status);
        await queueReceived.Task;
        client.FrameReceived -= OnInitialFrame;
        var retained = client.LastAppliedCursor!.Value;
        var disconnected = WaitForDisconnectAsync(client);
        await transport.DropConnectionsAsync();
        await disconnected;
        var runtime = await fixture.RuntimeAsync("same-client-gap", 0);
        await runtime.MarkTransportLostAsync(attachmentToken, generation: 1);
        var changedResult = ownerQueues.CreateQueue(CreateQueue("after-gap", 1));
        Assert.Equal(AgentInputQueueCommandStatus.Applied, changedResult.Status);
        for (var index = 0; index < 4097; index++)
        {
            await runtime.PublishAsync(
                new BusyChangedEvent { IsBusy = index % 2 == 0 },
                ct: TestContext.Current.CancellationToken);
        }
        var reconnectFrames = new List<AgentSessionServerFrame>();
        var snapshotReceived = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameReceived += OnReconnectFrame;

        await client.ReconnectAsync(TestContext.Current.CancellationToken);
        await snapshotReceived.Task;
        client.FrameReceived -= OnReconnectFrame;
        var snapshotFrame = reconnectFrames[0];
        var snapshot = Assert.IsType<SessionSnapshotEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(snapshotFrame));
        var reset = client.LastAppliedCursor!.Value;
        Assert.Equal(retained.Epoch, reset.Epoch);
        Assert.Equal(runtime.Replay.HighWaterMark, reset.Sequence);
        Assert.Equal("session-snapshot", snapshotFrame.Type);
        Assert.Equal(retained, snapshotFrame.ReplayResetCursor);
        Assert.Equal(
            ["session-snapshot"],
            reconnectFrames.Select(frame => frame.Type));
        AssertQueueStateEqual(ownerQueues.Snapshot, snapshot.Snapshot.InputQueues);

        var following = new List<long>();
        var bothReceived = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameReceived += OnFrame;
        await runtime.PublishAsync(
            new BusyChangedEvent { IsBusy = true },
            ct: TestContext.Current.CancellationToken);
        await runtime.PublishAsync(
            new BusyChangedEvent { IsBusy = false },
            ct: TestContext.Current.CancellationToken);
        await bothReceived.Task;
        client.FrameReceived -= OnFrame;

        Assert.Equal([reset.Sequence + 1, reset.Sequence + 2], following);

        void OnInitialFrame(object? sender, AgentSessionServerFrame frame)
        {
            if (frame.Type == "queue-changed")
                queueReceived.TrySetResult();
        }

        void OnFrame(object? sender, AgentSessionServerFrame frame)
        {
            if (frame.Type != "busy-changed")
                return;
            following.Add(frame.Sequence);
            if (following.Count == 2)
                bothReceived.TrySetResult();
        }

        void OnReconnectFrame(object? sender, AgentSessionServerFrame frame)
        {
            reconnectFrames.Add(frame);
            if (frame.Type == "session-snapshot")
                snapshotReceived.TrySetResult();
        }
    }

    [Fact]
    public async Task ConcurrentViewers_OneDetaches_OtherContinuesAndRuntimeSurvives()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("detach-one"));
        await using var first = await fixture.OpenProxyAsync("detach-one", AgentSessionOpenIntent.Start);
        await using var second = await fixture.OpenProxyAsync("detach-one", AgentSessionOpenIntent.Attach);
        var runtime = await fixture.RuntimeAsync("detach-one", 0);

        var detached = WaitForViewerCountAsync(runtime, 1);
        await first.Chat.DetachAsync(TestContext.Current.CancellationToken);
        await detached;
        var changed = WaitForQueueRevisionAsync(second.Chat, 1);
        var result = await second.Chat.InputQueues.CreateQueueAsync(
            CreateQueue("survivor", second.Chat.InputQueues.Snapshot.Revision),
            TestContext.Current.CancellationToken);
        await changed;

        Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
        Assert.Equal(1, runtime.ViewerCount);
        Assert.False(runtime.IsFenced);
        Assert.Contains(second.Chat.InputQueues.Snapshot.Queues, queue => queue.Name == "survivor");
    }

    [Fact]
    public async Task ConcurrentViewers_LastDetaches_DefaultPolicy_RuntimeStops()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("detach-last"));
        await using var proxy = await fixture.OpenProxyAsync("detach-last", AgentSessionOpenIntent.Start);
        var runtime = await fixture.RuntimeAsync("detach-last", 0);
        var terminated = WaitForRuntimeTerminationAsync(runtime);

        await proxy.Chat.DetachAsync(TestContext.Current.CancellationToken);
        await terminated;

        Assert.True(runtime.IsFenced);
        Assert.True(runtime.HasTerminated);
        Assert.Null(await fixture.TryRuntimeAsync("detach-last", 0));
        Assert.Equal("stopped", (await fixture.ReadSessionAsync("detach-last"))
            .GetProperty("runtime-state").GetString());
    }

    [Fact]
    public async Task ConcurrentViewers_LastDetaches_BackgroundEnabled_RuntimeContinues()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("background", background: true));
        await using var proxy = await fixture.OpenProxyAsync("background", AgentSessionOpenIntent.Start);
        var runtime = await fixture.RuntimeAsync("background", 0);

        var detached = WaitForViewerCountAsync(runtime, 0);
        await proxy.Chat.DetachAsync(TestContext.Current.CancellationToken);
        await detached;

        Assert.Equal(0, runtime.ViewerCount);
        Assert.False(runtime.IsFenced);
        Assert.True((await fixture.ReadSessionAsync("background"))
            .GetProperty("continue-in-background").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_SendWaitCancelled_CommandDeduplicatesOnRetry(bool conflict)
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("cancel", background: true));
        await using var proxy = await fixture.OpenProxyAsync("cancel", AgentSessionOpenIntent.Start);
        var initialRevision = proxy.Chat.InputQueues.Snapshot.Revision;
        var request = CreateQueue("only-once", initialRevision + (conflict ? 1 : 0));
        var writeGate = fixture.Listener.LastChannel.ArmNextAsyncWrite();
        using var cancellation = new CancellationTokenSource();
        var first = proxy.Chat.InputQueues.CreateQueueAsync(request, cancellation.Token);
        await writeGate.Started;

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        writeGate.Release();
        await writeGate.Completed;
        var retry = proxy.Chat.InputQueues.CreateQueueAsync(
            request, TestContext.Current.CancellationToken);
        var runtime = await fixture.RuntimeAsync("cancel", 0);

        if (conflict)
        {
            var error = await Assert.ThrowsAsync<RemoteAgentSessionException>(() => retry);
            Assert.Equal("conflict", error.Code);
            Assert.Equal(initialRevision, runtime.Chat.InputQueues.Snapshot.Revision);
            Assert.DoesNotContain(runtime.Chat.InputQueues.Snapshot.Queues, queue => queue.Name == "only-once");
        }
        else
        {
            Assert.Equal(AgentInputQueueCommandStatus.Applied, (await retry).Status);
            Assert.Equal(initialRevision + 1, runtime.Chat.InputQueues.Snapshot.Revision);
            Assert.Single(runtime.Chat.InputQueues.Snapshot.Queues, queue => queue.Name == "only-once");
        }
        Assert.Equal(2, fixture.Listener.LastChannel.ReceivedMessages.Count(
            value => value.GetRawText().Contains(request.CommandId.ToString(), StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task Queues_TwoGuisConcurrentCommands_ConvergeOnOwnerState()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("two-guis", background: true));
        await using var first = await fixture.OpenProxyAsync("two-guis", AgentSessionOpenIntent.Start);
        await using var second = await fixture.OpenProxyAsync("two-guis", AgentSessionOpenIntent.Attach);
        var firstCommand = first.Chat.InputQueues.CreateQueueAsync(
            CreateQueue("first", 0), TestContext.Current.CancellationToken);
        var secondCommand = second.Chat.InputQueues.CreateQueueAsync(
            CreateQueue("second", 0), TestContext.Current.CancellationToken);

        var firstOutcome = await ObserveAsync(firstCommand);
        var secondOutcome = await ObserveAsync(secondCommand);
        Assert.NotEqual(firstOutcome is null, secondOutcome is null);
        await Task.WhenAll(
            WaitForQueueRevisionAsync(first.Chat, 1),
            WaitForQueueRevisionAsync(second.Chat, 1));
        var retrying = firstOutcome is null ? first : second;
        var retryName = firstOutcome is null ? "first" : "second";
        var converged = Task.WhenAll(
            WaitForQueueRevisionAsync(first.Chat, 2),
            WaitForQueueRevisionAsync(second.Chat, 2));

        var retry = await retrying.Chat.InputQueues.CreateQueueAsync(
            CreateQueue(retryName, retrying.Chat.InputQueues.Snapshot.Revision),
            TestContext.Current.CancellationToken);
        await converged;

        Assert.Equal(AgentInputQueueCommandStatus.Applied, retry.Status);
        AssertQueueStateEqual(
            first.Chat.InputQueues.Snapshot,
            second.Chat.InputQueues.Snapshot);
        AssertQueueStateEqual(
            first.Chat.InputQueues.Snapshot,
            ((IAgentChat)(await fixture.RuntimeAsync("two-guis", 0)).Chat).InputQueues.Snapshot);
        Assert.Contains(first.Chat.InputQueues.Snapshot.Queues, queue => queue.Name == "first");
        Assert.Contains(first.Chat.InputQueues.Snapshot.Queues, queue => queue.Name == "second");
    }

    [Fact]
    public async Task Queues_ReconnectSnapshot_ContainsDefaultImmediateHeldAndCustomQueues()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("queue-snapshot", background: true));
        var token = Guid.NewGuid().ToString("N");
        await using var original = await fixture.OpenProxyAsync(
            "queue-snapshot", AgentSessionOpenIntent.Start, attachmentToken: token);
        await original.Chat.InputQueues.CreateQueueAsync(
            CreateQueue("held", 0, AgentInputQueueImmediacy.Held),
            TestContext.Current.CancellationToken);
        await original.Chat.InputQueues.CreateQueueAsync(
            CreateQueue("custom", 1),
            TestContext.Current.CancellationToken);
        var disconnected = WaitForDisconnectAsync(original.Client);
        await original.Transport.DropConnectionsAsync();
        await disconnected;
        await original.Chat.DisposeAsync();

        await using var replacement = await fixture.OpenProxyAsync(
            "queue-snapshot",
            AgentSessionOpenIntent.Attach,
            attachmentToken: token,
            cursor: new ReplayCursor
            {
                Epoch = new RuntimeEpoch { Value = Guid.NewGuid() },
                Sequence = 0,
            });
        var queues = replacement.Chat.InputQueues.Snapshot.Queues;

        Assert.Contains(queues, queue => queue.IsImmediate);
        Assert.Contains(queues, queue => queue.IsDefault);
        Assert.Contains(queues, queue => queue.Name == "held" && queue.Immediacy == AgentInputQueueImmediacy.Held);
        Assert.Contains(queues, queue => queue.Name == "custom");
    }

    [Fact]
    public async Task Queues_ReconnectReplay_AppliesDeltasByEpochAndGlobalSequence()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("queue-replay", background: true));
        await using var proxy = await fixture.OpenProxyAsync("queue-replay", AgentSessionOpenIntent.Start);
        var before = proxy.Client.LastAppliedCursor!.Value;
        var disconnected = WaitForDisconnectAsync(proxy.Client);
        await proxy.Transport.DropConnectionsAsync();
        await disconnected;
        var runtime = await fixture.RuntimeAsync("queue-replay", 0);
        var ownerQueues = ((IAgentChat)runtime.Chat).InputQueues;
        ownerQueues.CreateQueue(CreateQueue("replayed-one", 0));
        ownerQueues.CreateQueue(CreateQueue("replayed-two", 1));
        await runtime.DrainPublicationsAsync();
        var applied = WaitForQueueRevisionAsync(proxy.Chat, 2);
        // Queue change notifications precede the client's replay cursor update.
        var cursorApplied = WaitForCursorAsync(proxy.Client, runtime.Replay.HighWaterMark);

        await proxy.Chat.ReconnectNowAsync(TestContext.Current.CancellationToken);
        await Task.WhenAll(applied, cursorApplied);

        Assert.Equal(before.Epoch, proxy.Client.LastAppliedCursor!.Value.Epoch);
        Assert.True(proxy.Client.LastAppliedCursor.Value.Sequence >= before.Sequence + 2);
        AssertQueueStateEqual(ownerQueues.Snapshot, proxy.Chat.InputQueues.Snapshot);
    }

    [Fact]
    public async Task Queues_PublicationAdmittedAfterReconnectCut_ReachesReplacementContiguously()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("queue-late-admission", background: true));
        await using var proxy = await fixture.OpenProxyAsync("queue-late-admission", AgentSessionOpenIntent.Start);
        var disconnected = WaitForDisconnectAsync(proxy.Client);
        await proxy.Transport.DropConnectionsAsync();
        await disconnected;
        var runtime = await fixture.RuntimeAsync("queue-late-admission", 0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.BeforeQueuePublicationAdmissionAsync = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        try
        {
            var owner = await fixture.OwnerChatAsync("queue-late-admission", 0);
            var queues = ((IAgentChat)owner).InputQueues;
            queues.CreateQueue(CreateQueue("after-replay-cut", queues.Snapshot.Revision));
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            await runtime.PublishAsync(new BusyChangedEvent { IsBusy = false }, ct: TestContext.Current.CancellationToken);
            await proxy.Chat.ReconnectNowAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, proxy.Chat.InputQueues.Snapshot.Revision);
            var admitted = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnFrame(object? sender, AgentSessionServerFrame frame)
            {
                if (frame.Type == "busy-changed")
                    admitted.TrySetResult((Task)typeof(RemoteAgentChat).GetField("frameApplication",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(proxy.Chat)!);
            }
            void OnLoss(object? sender, EventArgs args) => lost.TrySetResult();
            proxy.Client.FrameReceived += OnFrame;
            proxy.Client.UnexpectedlyDisconnected += OnLoss;
            try
            {
                release.TrySetResult();
                await runtime.DrainPublicationsAsync();
                await runtime.PublishAsync(new BusyChangedEvent { IsBusy = false }, ct: TestContext.Current.CancellationToken);
                Assert.Same(admitted.Task, await Task.WhenAny(admitted.Task, lost.Task)
                    .WaitAsync(TestContext.Current.CancellationToken));
                await await admitted.Task;
                AssertQueueStateEqual(queues.Snapshot, proxy.Chat.InputQueues.Snapshot);
                Assert.False(lost.Task.IsCompleted);
            }
            finally
            {
                proxy.Client.FrameReceived -= OnFrame;
                proxy.Client.UnexpectedlyDisconnected -= OnLoss;
            }
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Queues_ReplayGap_RefreshesFromAuthoritativeSnapshot()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("queue-gap", background: true));
        var token = Guid.NewGuid().ToString("N");
        await using var stale = await fixture.OpenProxyAsync(
            "queue-gap", AgentSessionOpenIntent.Start, attachmentToken: token);
        var disconnected = WaitForDisconnectAsync(stale.Client);
        await stale.Transport.DropConnectionsAsync();
        await disconnected;
        await stale.Chat.DisposeAsync();
        var owner = await fixture.OwnerChatAsync("queue-gap", 0);
        var ownerQueues = ((IAgentChat)owner).InputQueues;
        ownerQueues.CreateQueue(CreateQueue("authoritative", 0));

        await using var refreshed = await fixture.OpenProxyAsync(
            "queue-gap",
            AgentSessionOpenIntent.Attach,
            attachmentToken: token,
            cursor: new ReplayCursor
            {
                Epoch = new RuntimeEpoch { Value = Guid.NewGuid() },
                Sequence = long.MaxValue,
            });

        AssertQueueStateEqual(ownerQueues.Snapshot, refreshed.Chat.InputQueues.Snapshot);
        Assert.Contains(refreshed.Chat.InputQueues.Snapshot.Queues, queue => queue.Name == "authoritative");
    }

    [Fact]
    public async Task Queues_ActiveRunEnqueue_UsesSameCommandAsFutureTurn()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("active", background: true));
        await using var proxy = await fixture.OpenProxyAsync("active", AgentSessionOpenIntent.Start);
        await proxy.Chat.InputQueues.CreateQueueAsync(
            CreateQueue("held", 0, AgentInputQueueImmediacy.Held),
            TestContext.Current.CancellationToken);
        var heldQueue = proxy.Chat.InputQueues.Snapshot.Queues.Single(queue => queue.Name == "held");
        var stream = fixture.Model.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "working"));
        var terminal = stream.Complete(isReady: false);
        var owner = await fixture.OwnerChatAsync("active", 0);
        var ownerRunning = WaitForRunningItemsAsync(owner, 1);
        owner.EnqueueUserMessage("begin active turn");
        await stream.WaitForClaimedAsync(TestContext.Current.CancellationToken);
        await ownerRunning;
        await WaitForBusyStateAsync(proxy.Chat, isBusy: true);
        await WaitForQueueRevisionAsync(
            proxy.Chat,
            ((IAgentChat)owner).InputQueues.Snapshot.Revision);
        var ownerBecameIdle = WaitForRunningItemsAsync(owner, 0);

        await proxy.Chat.InputQueues.EnqueueAsync(Enqueue(
            heldQueue.QueueId, "during", proxy.Chat.InputQueues.Snapshot.Revision),
            TestContext.Current.CancellationToken);
        terminal.MarkReady();
        await terminal.WaitForClaimedAsync(TestContext.Current.CancellationToken);
        await ownerBecameIdle;
        await WaitForQueueRevisionAsync(
            proxy.Chat,
            ((IAgentChat)owner).InputQueues.Snapshot.Revision);
        await proxy.Chat.InputQueues.EnqueueAsync(Enqueue(
            heldQueue.QueueId, "future", proxy.Chat.InputQueues.Snapshot.Revision),
            TestContext.Current.CancellationToken);

        Assert.False(proxy.Chat.IsBusy);
        Assert.Empty(proxy.Chat.RunningItems);
        var enqueueFrames = fixture.Listener.LastChannel.ReceivedMessages
            .Select(AgentSessionProtocolCodec.DeserializeCommand)
            .OfType<EnqueueInputCommand>()
            .ToArray();
        Assert.Equal(2, enqueueFrames.Length);
        Assert.DoesNotContain(
            fixture.Listener.LastChannel.ReceivedMessages,
            value => value.GetRawText().Contains("steer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PersistedSession_SourceQueue_AgentResultPublishesToRemoteProjection()
    {
        const string prompt = "opening-query-visible";
        const string answer = "agent-initiated-result";
        await using var fixture = await ScenarioFixture.CreateAsync(
            Session("source-agent-result", background: true));
        var stream = fixture.Model.EnqueueStreamingResponse();
        stream.EnqueueUpdate(
            new ChatResponseUpdate(ChatRole.Assistant, answer)
            {
                FinishReason = ChatFinishReason.Stop,
            });
        stream.Complete();
        await using var proxy = await fixture.OpenProxyAsync(
            "source-agent-result",
            AgentSessionOpenIntent.StartOrAttach);
        var owner = await fixture.OwnerChatAsync("source-agent-result", 0);
        var projected = WaitForHistoryTextAsync(proxy.Chat, answer);
        var persistedAnswer = WaitForPersistedTextAsync(
            owner);
        var running = WaitForRunningItemsAsync(proxy.Chat, 1);

        var result = await proxy.Chat.InputQueues.EnqueueAsync(
            Enqueue(
                proxy.Chat.InputQueues.DefaultQueue.Snapshot.QueueId,
                prompt,
                proxy.Chat.InputQueues.Snapshot.Revision),
            TestContext.Current.CancellationToken);
        await running;
        var idle = WaitForRunningItemsAsync(proxy.Chat, 0);
        var notBusy = WaitForBusyStateAsync(proxy.Chat, isBusy: false);
        await projected;
        await persistedAnswer;
        await idle;
        await notBusy;

        Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
        var history = proxy.Chat.History.ToArray();
        Assert.Contains(
            history,
            item => item.Role == ChatRole.User
                && item.Contents.OfType<TextContent>().Any(
                    content => content.Text.Contains(prompt, StringComparison.Ordinal)));
        Assert.Single(history,
            item => item.Role == ChatRole.Assistant
                && item.Contents.OfType<TextContent>().Any(content => content.Text == answer));
        Assert.Empty(proxy.Chat.RunningItems);
        Assert.False(proxy.Chat.IsBusy);

        var persisted = await fixture.Persistence.ReadMessagesAsync(
            new ReadMessagesRequest
            {
                AgentSessionId = "source-agent-result",
            },
            TestContext.Current.CancellationToken);
        Assert.Contains(
            persisted,
            message => message.Role == ChatRole.User
                && message.Contents.OfType<TextContent>().Any(content => content.Text == prompt));
        Assert.Contains(
            persisted,
            message => message.Role == ChatRole.Assistant
                && message.Contents.OfType<TextContent>().Any(content => content.Text == answer));
    }

    [Fact]
    public async Task Disposal_ClientChannelLost_ReconnectWithinGrace_RuntimeAndChildrenSurvive()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("grace"));
        await using var proxy = await fixture.OpenProxyAsync("grace", AgentSessionOpenIntent.Start);
        var runtime = await fixture.RuntimeAsync("grace", 0);
        var resources = await AddOwnedRuntimeTreeAsync(runtime);
        var epoch = runtime.Epoch;
        var disconnected = WaitForDisconnectAsync(proxy.Client);

        await proxy.Transport.DropConnectionsAsync();
        await disconnected;
        Assert.False(resources.RootProcess.IsDisposed);
        Assert.False(resources.ChildProcess.IsDisposed);
        Assert.False(runtime.IsFenced);

        await proxy.Chat.ReconnectNowAsync(TestContext.Current.CancellationToken);

        Assert.True(proxy.Chat.IsConnected);
        Assert.Equal(epoch, proxy.Client.LastAppliedCursor!.Value.Epoch);
        Assert.Same(runtime, await fixture.RuntimeAsync("grace", 0));
        Assert.False(resources.RootProcess.IsDisposed);
        Assert.False(resources.ChildProcess.IsDisposed);
    }

    [Fact]
    public async Task Disposal_ClientChannelLost_GraceExpiresDefaultPolicy_DisposesRuntimeAndChildren()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("expiry"));
        await using var proxy = await fixture.OpenProxyAsync("expiry", AgentSessionOpenIntent.Start);
        var runtime = await fixture.RuntimeAsync("expiry", 0);
        var resources = await AddOwnedRuntimeTreeAsync(runtime);
        var oldEpoch = runtime.Epoch;
        var released = runtime.GetReleaseTask(proxy.OpenRequest.AttachmentToken, 1);
        var terminated = WaitForRuntimeTerminationAsync(runtime);
        var disconnected = WaitForDisconnectAsync(proxy.Client);
        await proxy.Transport.DropConnectionsAsync();
        await disconnected;
        await proxy.Chat.DisposeAsync();

        fixture.Time.Advance(TimeSpan.FromSeconds(5));
        await released;
        await Task.WhenAll(resources.RootProcess.Disposed, resources.ChildProcess.Disposed);
        await terminated;

        Assert.True(runtime.IsFenced);
        Assert.Null(await fixture.TryRuntimeAsync("expiry", 0));
        var stopped = await fixture.ReadSessionAsync("expiry");
        Assert.Equal("stopped", stopped.GetProperty("runtime-state").GetString());
        Assert.Equal(oldEpoch.Value.ToString("D"), stopped.GetProperty("last-stopped-runtime-epoch").GetString());

        await using var restarted = await fixture.OpenProxyAsync("expiry", AgentSessionOpenIntent.Start);
        Assert.NotEqual(oldEpoch, restarted.Client.LastAppliedCursor!.Value.Epoch);
    }

    [Fact]
    public async Task Disposal_ClientChannelLost_GraceExpiresBackgroundEnabled_PreservesRuntimeAndChildren()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("background-expiry", background: true));
        var token = Guid.NewGuid().ToString("N");
        await using var proxy = await fixture.OpenProxyAsync(
            "background-expiry", AgentSessionOpenIntent.Start, attachmentToken: token);
        var runtime = await fixture.RuntimeAsync("background-expiry", 0);
        var resources = await AddOwnedRuntimeTreeAsync(runtime);
        var released = runtime.GetReleaseTask(token, 1);
        var disconnected = WaitForDisconnectAsync(proxy.Client);
        await proxy.Transport.DropConnectionsAsync();
        await disconnected;
        await proxy.Chat.DisposeAsync();

        fixture.Time.Advance(TimeSpan.FromSeconds(5));
        await released;
        await using var reattached = await fixture.OpenProxyAsync(
            "background-expiry", AgentSessionOpenIntent.Attach);

        Assert.Same(runtime, await fixture.RuntimeAsync("background-expiry", 0));
        Assert.Equal(runtime.Epoch, reattached.Client.LastAppliedCursor!.Value.Epoch);
        Assert.False(resources.RootProcess.IsDisposed);
        Assert.False(resources.ChildProcess.IsDisposed);
    }

    [Fact]
    public async Task OpenSubagent_Authorized_ReturnsIndependentChildProxy()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("parent", background: true));
        await using var parent = await fixture.OpenProxyAsync("parent", AgentSessionOpenIntent.Start);
        var parentRuntime = await fixture.RuntimeAsync("parent", 0);
        var parentOwner = Assert.IsType<AgentChat>(parentRuntime.Chat);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => parent.Chat.OpenSubagentAsync("unknown-child", TestContext.Current.CancellationToken));
        var childProjected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChildChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (parent.Chat.SubAgents.Any(child => child.AgentId == "child-agent"))
                childProjected.TrySetResult();
        }
        ((INotifyCollectionChanged)parent.Chat.SubAgents).CollectionChanged += OnChildChanged;
        await parentOwner.GetOrCreateAsync(
            "child-agent",
            Definition("child"),
            "tool-call",
            TestContext.Current.CancellationToken);
        OnChildChanged(null, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        await childProjected.Task;
        ((INotifyCollectionChanged)parent.Chat.SubAgents).CollectionChanged -= OnChildChanged;
        var canonicalChildId = parentOwner.SubAgents.Single(child => child.AgentId == "child-agent") switch
        {
            SubAgent sub => sub.SessionId.Value,
            AgentChat chat => chat.AgentSessionId,
            _ => throw new InvalidOperationException("Missing canonical child identity."),
        };
        await fixture.SeedAsync(Session(canonicalChildId));

        var descriptor = await parent.Chat.OpenSubagentAsync(
            "child-agent", TestContext.Current.CancellationToken);
        var repeated = await parent.Chat.OpenSubagentAsync(
            "child-agent", TestContext.Current.CancellationToken);
        Assert.Equal(descriptor.RuntimeEpoch, repeated.RuntimeEpoch);
        await using var child = await fixture.OpenProxyAsync(
            descriptor.AgentSessionId,
            AgentSessionOpenIntent.Attach,
            descriptor.OwningProfileEntityId,
            descriptor.OwnershipGeneration);
        var childRuntime = await fixture.RuntimeAsync(
            descriptor.AgentSessionId, descriptor.OwnershipGeneration);
        var childOwner = Assert.IsType<AgentChat>(childRuntime.Chat);
        var childResource = new TrackingOwnedProcess();
        childOwner.RegisterOwnedResource(childResource);
        await child.Chat.InputQueues.CreateQueueAsync(
            CreateQueue("child-only", child.Chat.InputQueues.Snapshot.Revision),
            TestContext.Current.CancellationToken);

        Assert.Equal("child-agent", descriptor.AgentId);
        Assert.Equal(canonicalChildId, descriptor.AgentSessionId);
        Assert.NotSame(parentRuntime, childRuntime);
        Assert.NotSame(parentOwner, childOwner);
        Assert.Equal("parent", parentRuntime.SessionId);
        Assert.Equal(canonicalChildId, childRuntime.SessionId);
        Assert.NotEqual(parentRuntime.SessionId, childRuntime.SessionId);
        Assert.DoesNotContain(parent.Chat.InputQueues.Snapshot.Queues, queue => queue.Name == "child-only");

        await child.Chat.DetachAsync(TestContext.Current.CancellationToken);
        Assert.Same(childRuntime, await fixture.RuntimeAsync(canonicalChildId, 0));
        Assert.False(childResource.IsDisposed);
        await childRuntime.SetContinueInBackgroundAsync(true, TestContext.Current.CancellationToken);
        await childRuntime.SetContinueInBackgroundAsync(false, TestContext.Current.CancellationToken);
        Assert.Same(childRuntime, await fixture.RuntimeAsync(canonicalChildId, 0));
        await parentRuntime.TryTerminateAsync(TestContext.Current.CancellationToken);
        await childResource.Disposed;
        Assert.Null(await fixture.TryRuntimeAsync(canonicalChildId, 0));
    }

    [Fact]
    public async Task RemoteSubagent_ChildAgentIdDiffersFromSessionId_AttachesCanonicalSession()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("parent-alias", background: true));
        await using var parent = await fixture.OpenProxyAsync("parent-alias", AgentSessionOpenIntent.Start);
        var owner = Assert.IsType<AgentChat>((await fixture.RuntimeAsync("parent-alias", 0)).Chat);
        await owner.GetOrCreateAsync("child-alias", Definition("child"), "tool-call",
            TestContext.Current.CancellationToken);
        var canonical = Assert.IsType<AgentChat>(Assert.Single(owner.SubAgents)).AgentSessionId;
        Assert.NotEqual("child-alias", canonical);
        await fixture.SeedAsync(Session(canonical, background: true));

        var descriptor = await parent.Client.OpenSubagentAsync(new OpenAgentSubagentRequest
        {
            AgentId = "child-alias", CommandId = Guid.NewGuid(),
        }, TestContext.Current.CancellationToken);
        await using var child = await fixture.OpenProxyAsync(
            descriptor.AgentSessionId, AgentSessionOpenIntent.Attach,
            descriptor.OwningProfileEntityId, descriptor.OwnershipGeneration);
        Assert.Equal(canonical, descriptor.AgentSessionId);
        Assert.Equal(canonical, child.Chat.Information.AgentSessionId);
        Assert.Equal("child-alias", descriptor.AgentId);
    }

    [Fact]
    public async Task RemoteSubagent_ParentAndChildViewers_CloseChildWithoutTerminatingOwner()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("parent-viewers", background: true));
        await using var parent = await fixture.OpenProxyAsync("parent-viewers", AgentSessionOpenIntent.Start);
        var parentRuntime = await fixture.RuntimeAsync("parent-viewers", 0);
        var owner = Assert.IsType<AgentChat>(parentRuntime.Chat);
        await owner.GetOrCreateAsync("child-viewer", Definition("child"), "tool-call",
            TestContext.Current.CancellationToken);
        var canonical = Assert.IsType<AgentChat>(Assert.Single(owner.SubAgents)).AgentSessionId;
        await fixture.SeedAsync(Session(canonical));
        var descriptor = await parent.Client.OpenSubagentAsync(new OpenAgentSubagentRequest
        {
            AgentId = "child-viewer", CommandId = Guid.NewGuid(),
        }, TestContext.Current.CancellationToken);
        var childRuntime = await fixture.RuntimeAsync(canonical, 0);
        Assert.False(childRuntime.ContinueInBackground);
        var childResource = new TrackingOwnedProcess();
        Assert.IsType<AgentChat>(childRuntime.Chat).RegisterOwnedResource(childResource);
        await using (var child = await fixture.OpenProxyAsync(
            descriptor.AgentSessionId, AgentSessionOpenIntent.Attach,
            descriptor.OwningProfileEntityId, descriptor.OwnershipGeneration))
        {
            Assert.NotSame(parentRuntime, await fixture.RuntimeAsync(canonical, 0));
            Assert.True(parent.Chat.IsConnected);
        }

        Assert.Same(childRuntime, await fixture.RuntimeAsync(canonical, 0));
        Assert.False(childRuntime.IsFenced);
        Assert.False(childResource.IsDisposed);
        Assert.Same(parentRuntime, await fixture.RuntimeAsync("parent-viewers", 0));
        Assert.False(parentRuntime.IsFenced);
        Assert.True(parent.Chat.IsConnected);
    }

    [Fact]
    public async Task RemoteSubagent_ChildViewerRemainsAttachedAfterParentOwnerStops()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("parent-stops"));
        await using var parent = await fixture.OpenProxyAsync(
            "parent-stops", AgentSessionOpenIntent.Start);
        var owner = await fixture.OwnerChatAsync("parent-stops", 0);
        await owner.GetOrCreateAsync("surviving-child", Definition("child"), "tool-call",
            TestContext.Current.CancellationToken);
        var canonical = Assert.IsType<AgentChat>(Assert.Single(owner.SubAgents)).AgentSessionId;
        await fixture.SeedAsync(Session(canonical));
        await WaitForSubagentAsync(parent.Chat, "surviving-child");
        var descriptor = await parent.Chat.OpenSubagentAsync(
            "surviving-child", TestContext.Current.CancellationToken);
        await using var child = await fixture.OpenProxyAsync(
            canonical, AgentSessionOpenIntent.Attach,
            descriptor.OwningProfileEntityId, descriptor.OwnershipGeneration);
        var runtime = await fixture.RuntimeAsync(canonical, 0);
        var childResource = new TrackingOwnedProcess();
        Assert.IsType<AgentChat>(runtime.Chat).RegisterOwnedResource(childResource);
        var parentRuntime = await fixture.RuntimeAsync("parent-stops", 0);
        var parentTerminated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        parentRuntime.Terminated += (_, _) => parentTerminated.TrySetResult();
        var childTerminated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Terminated += (_, _) => childTerminated.TrySetResult();

        await parent.Chat.DetachAsync(TestContext.Current.CancellationToken);
        await parentTerminated.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(await fixture.TryRuntimeAsync("parent-stops", 0));
        Assert.Same(runtime, await fixture.RuntimeAsync(canonical, 0));
        Assert.True(child.Chat.IsConnected);
        Assert.False(childResource.IsDisposed);

        await child.Chat.DetachAsync(TestContext.Current.CancellationToken);
        await childResource.Disposed;
        await childTerminated.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(await fixture.TryRuntimeAsync(canonical, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenSubagent_RestoredIdleOrCompletedChild_AttachReadsPersistedTranscript(bool completed)
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("parent-history", background: true));
        await fixture.EnableStoredAuthorizationAsync();
        var restoredId = "restored-child-history";
        if (completed)
        {
            await fixture.SeedAsync(Session(restoredId));
            await fixture.PersistHistoryAsync(
                restoredId, "child persisted question", "child persisted answer");
            await fixture.Persistence.AddSubAgentLinkAsync(
                "parent-history", restoredId, TestContext.Current.CancellationToken);
        }
        await using var parent = await fixture.OpenProxyAsync("parent-history", AgentSessionOpenIntent.Start);
        var owner = await fixture.OwnerChatAsync("parent-history", 0);
        string canonical;
        string alias;
        if (completed)
        {
            await owner.RestoreCompleted;
            var restored = Assert.IsType<SubAgent>(Assert.Single(owner.SubAgents));
            canonical = restored.SessionId.Value;
            alias = ((IRunningSubAgent)restored).AgentId;
            Assert.Equal(restoredId, canonical);
        }
        else
        {
            await owner.GetOrCreateAsync("child-history", Definition("child"), "tool-call",
                TestContext.Current.CancellationToken);
            var localChild = Assert.IsType<AgentChat>(Assert.Single(owner.SubAgents));
            canonical = localChild.AgentSessionId;
            alias = "child-history";
            await fixture.SeedAsync(Session(canonical));
            await fixture.PersistHistoryAsync(
                canonical, "child persisted question", "child persisted answer");
        }

        await using var restoredParent = await fixture.OpenProxyAsync(
            "parent-history", AgentSessionOpenIntent.Attach);
        Assert.Equal(completed ? AgentChatCompletionState.Succeeded : AgentChatCompletionState.Running,
            Assert.Single(restoredParent.Chat.SubAgents).CompletionState);
        var descriptor = await restoredParent.Chat.OpenSubagentAsync(
            alias, TestContext.Current.CancellationToken);
        Assert.Equal(canonical, descriptor.AgentSessionId);
        await using var child = await fixture.OpenProxyAsync(
            descriptor.AgentSessionId, AgentSessionOpenIntent.Attach,
            descriptor.OwningProfileEntityId, descriptor.OwnershipGeneration);
        Assert.Equal(["child persisted question", "child persisted answer"], TextHistory(child.Chat));
        Assert.DoesNotContain(restoredParent.Chat.History,
            item => item.Contents.OfType<TextContent>().Any(
                text => text.Text == "child persisted answer"));
        Assert.Equal(completed ? AgentChatCompletionState.Succeeded : AgentChatCompletionState.Running,
            Assert.Single(owner.SubAgents).CompletionState);
    }

    [AvaloniaFact]
    public async Task ProductionComposition_RemoteChild_AttachesThroughRegistryAndDisplaysPersistedHistoryFailureAndViewerRelease()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("gui-parent", background: true));
        await fixture.EnableStoredAuthorizationAsync();
        await using var ownerViewer = await fixture.OpenProxyAsync("gui-parent", AgentSessionOpenIntent.Start);
        var owner = await fixture.OwnerChatAsync("gui-parent", 0);
        await owner.GetOrCreateAsync("gui-child", Definition("child"), "tool-call",
            TestContext.Current.CancellationToken);
        var canonical = Assert.IsType<AgentChat>(Assert.Single(owner.SubAgents)).AgentSessionId;
        await fixture.SeedAsync(Session(canonical));
        await fixture.PersistHistoryAsync(canonical, "real child question", "real child answer");

        await using var parent = await fixture.OpenProxyAsync(
            "gui-parent", AgentSessionOpenIntent.Attach,
            foregroundScheduler: TaskScheduler.FromCurrentSynchronizationContext());
        Assert.Single(parent.Chat.SubAgents);
        await using var window = MainWindowIntegrationTests.CreateTestMainWindowViewModel();
        await window.InitializeAsync();
        var id = new EntityId();
        var entity = await MainWindowIntegrationTests.UpsertEntityAndLoadAsync(
            MainWindowIntegrationTests.GetEntityBroker(window), id,
            $$"""
            {
              "entity-id": "{{id}}",
              "entity-types": ["entity", "agent-session"],
              "names": [["tests", "agent-sessions", "gui-parent"]],
              "display-name": { "default": "GUI Parent" },
              "agent-session-id": "gui-parent",
              "host-profile-entity-id": "{{ScenarioFixture.DefaultOwner}}"
            }
            """);
        Assert.NotNull(entity);
        var registry = fixture.CreateProfileTransportRegistry();
        await using var handler = new OpenAgentSessionShortcutHandler(
            new AgentSessionShortcutContext(),
            MainWindowIntegrationTests.CreateLocalTrustedExecutorSelector(),
            MainWindowIntegrationTests.CreateTestRunningAgentChatTable(),
            new AgentSessionOwnerDecisionProvider(),
            registry);
        using var logger = new ObservableLoggerFactory();
        var tab = new AgentSessionWorkspaceTabViewModel { Id = id.ToString(), Title = "GUI Parent", Entity = entity };
        await using var view = handler.ComposeSessionAgentViewModel(new ComposeSessionAgentViewModelOptions
        {
            MainWindowViewModel = window,
            AgentSessionEntity = entity,
            Tab = tab,
            AgentChat = parent.Chat,
            LoggerFactory = logger,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
        });

        fixture.DeniedSessionId = canonical;
        view.NavigateToAgent("gui-child");
        await view.WaitForRemoteChildAsync("gui-child");
        Assert.Equal("sub-agent-gui-child", view.SelectedEditorItem?.Id);
        Assert.IsType<Phantom.Workspaces.Agent.Gui.ViewModels.AgentChatPlaceholderDetailViewModel>(
            view.SelectedEditorItem?.DetailContent);
        Assert.Null(await fixture.TryRuntimeAsync(canonical, 0));

        fixture.DeniedSessionId = null;
        view.NavigateToAgent(canonical);
        await view.WaitForRemoteChildAsync("gui-child");
        var slot = Assert.Single(view.SubAgentsContainer.Slots);
        Assert.Same(slot.SubAgentViewModel.ConversationDetail, view.SelectedEditorItem?.DetailContent);
        Assert.Equal(canonical, slot.SubAgentViewModel.AgentChat.Information.AgentSessionId);
        Assert.Contains(slot.SubAgentViewModel.History,
            item => item.Contents.OfType<TextContent>().Any(text => text.Text == "real child answer"));
        Assert.DoesNotContain(view.History,
            item => item.Contents.OfType<TextContent>().Any(text => text.Text == "real child answer"));
        Assert.Equal(1, (await fixture.RuntimeAsync(canonical, 0)).ViewerCount);
        Assert.Equal(ScenarioFixture.DefaultOwner, Assert.Single(fixture.ProfileConnections));

        var childRuntime = await fixture.RuntimeAsync(canonical, 0);
        var childViewerReleased = WaitForViewerCountAsync(childRuntime, 0);
        await view.DisposeViewResourcesAsync();
        await childViewerReleased;
        Assert.Equal(0, (await fixture.RuntimeAsync(canonical, 0)).ViewerCount);
        Assert.False((await fixture.RuntimeAsync(canonical, 0)).IsFenced);
        Assert.True(parent.Chat.IsConnected);
    }

    [Fact]
    public async Task ProductionBoundary_UnauthenticatedTransport_CannotOpenRemoteSession()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("authenticated-parent"));
        await using var anonymous = fixture.CreateUnauthenticatedTransport();
        var failure = await Assert.ThrowsAsync<RemoteAgentStatusException>(() =>
            RemoteAgentSessionClient.GetStatusAsync(new AgentSessionStatusRequest
            {
                Transport = anonymous,
                OpenRequest = fixture.OpenRequest(
                    "authenticated-parent", AgentSessionOpenIntent.Status,
                    ScenarioFixture.DefaultOwner, 0, Guid.NewGuid().ToString("N")),
            }, TestContext.Current.CancellationToken));
        Assert.Equal("status-transport-failure", failure.ReasonCode);
        Assert.Null(await fixture.TryRuntimeAsync("authenticated-parent", 0));
    }

    [Fact]
    public async Task RemoteSubagent_UnauthorizedChild_DoesNotStartRuntime()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("parent-allowed", background: true));
        await using var parent = await fixture.OpenProxyAsync("parent-allowed", AgentSessionOpenIntent.Start);
        var owner = Assert.IsType<AgentChat>((await fixture.RuntimeAsync("parent-allowed", 0)).Chat);
        await owner.GetOrCreateAsync("child-denied", Definition("child"), "tool-call",
            TestContext.Current.CancellationToken);
        var canonical = Assert.IsType<AgentChat>(Assert.Single(owner.SubAgents)).AgentSessionId;
        await fixture.SeedAsync(Session(canonical));
        fixture.DeniedSessionId = canonical;

        var rejected = await Assert.ThrowsAsync<RemoteAgentSessionException>(async () =>
            await parent.Client.OpenSubagentAsync(new OpenAgentSubagentRequest
            {
                AgentId = "child-denied", CommandId = Guid.NewGuid(),
            }, TestContext.Current.CancellationToken));
        Assert.Equal("unauthorized", rejected.Code);
        Assert.Null(await fixture.TryRuntimeAsync(canonical, 0));
        Assert.True(parent.Chat.IsConnected);
    }

    [Fact]
    public async Task ModalResponse_ConcurrentViewers_AcceptsFirstAndRejectsStaleSecond()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("modal", background: true));
        await using var first = await fixture.OpenProxyAsync("modal", AgentSessionOpenIntent.Start);
        await using var second = await fixture.OpenProxyAsync("modal", AgentSessionOpenIntent.Attach);
        var firstVisible = WaitForModalCountAsync(first.Chat, 1);
        var secondVisible = WaitForModalCountAsync(second.Chat, 1);
        var owner = await fixture.OwnerChatAsync("modal", 0);
        owner.PublishModal(new AgentChatModal
        {
            Id = "approval",
            OwnerAgentId = "owner",
            Title = "Approve",
            Body = "Continue?",
            Content = new ApprovalModalContent
            {
                ApproveLabel = "Yes",
                RejectLabel = "No",
            },
        });
        await Task.WhenAll(firstVisible, secondVisible);
        var response = JsonSerializer.SerializeToElement(new { approved = true });
        var responseAttempts = WaitForModalResponseAttemptsAsync(owner, 2);
        var firstResponse = first.Chat.RespondToModalAsync(
            "approval", response, TestContext.Current.CancellationToken);
        var secondResponse = second.Chat.RespondToModalAsync(
            "approval", response, TestContext.Current.CancellationToken);
        await responseAttempts;
        var firstDismissed = WaitForModalCountAsync(first.Chat, 0);
        var secondDismissed = WaitForModalCountAsync(second.Chat, 0);
        owner.PublishModalDismiss("approval");
        var outcomes = await Task.WhenAll(
            ObserveFailureAsync(firstResponse),
            ObserveFailureAsync(secondResponse));
        Assert.Single(outcomes, outcome => outcome is null);
        Assert.Single(outcomes, outcome => outcome is RemoteAgentSessionException);
        await Task.WhenAll(firstDismissed, secondDismissed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Takeover_ActiveOldRuntime_FencesOldProxyBeforeNewRuntimeMutates(bool background)
    {
        var newOwner = "22222222-2222-2222-2222-222222222222";
        await using var fixture = await ScenarioFixture.CreateAsync(Session("takeover", background: background));
        await using var oldProxy = await fixture.OpenProxyAsync("takeover", AgentSessionOpenIntent.Start);
        var oldRuntime = await fixture.RuntimeAsync("takeover", 0);
        var resources = await AddOwnedRuntimeTreeAsync(oldRuntime);
        var oldViewer = await fixture.AcquireOwnerViewerAsync("takeover");
        var stream = fixture.Model.EnqueueStreamingResponse();
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "old owner working"));
        var oldChat = Assert.IsType<AgentChat>(oldRuntime.Chat);
        var oldRunning = WaitForRunningItemsAsync(oldChat, 1);
        oldChat.EnqueueUserMessage("active takeover");
        await stream.WaitForClaimedAsync(TestContext.Current.CancellationToken);
        await oldRunning;
        var oldTerminal = WaitForTerminalAsync(oldProxy.Chat);
        var oldChannelEof = oldProxy.Transport.LastChannelCompletion;
        await using var takeoverTransport = fixture.CreateTransport();
        var statusRequest = fixture.OpenRequest(
            "takeover",
            AgentSessionOpenIntent.Status,
            ScenarioFixture.DefaultOwner,
            0,
            Guid.NewGuid().ToString("N"));

        await RemoteAgentSessionClient.TakeOverAsync(
            takeoverTransport,
            statusRequest,
            newOwner,
            TestContext.Current.CancellationToken);
        await oldTerminal;
        await oldChannelEof;

        Assert.True(oldRuntime.IsFenced);
        await Assert.ThrowsAnyAsync<Exception>(() => oldProxy.Chat.InputQueues.CreateQueueAsync(
            CreateQueue("old-rejected", oldProxy.Chat.InputQueues.Snapshot.Revision),
            TestContext.Current.CancellationToken));
        await using var newProxy = await fixture.OpenProxyAsync(
            "takeover", AgentSessionOpenIntent.Attach, newOwner, 1);
        var replacement = await fixture.RuntimeAsync("takeover", 1);
        Assert.NotSame(oldRuntime.Chat, replacement.Chat);
        var context = ChatContext(replacement.Chat);
        Assert.NotSame(ChatContext(oldRuntime.Chat), context);
        Assert.Equal(newOwner, context.OwningProfileEntityId);
        Assert.Equal(1, context.OwnershipGeneration);
        Assert.Equal(replacement.Epoch, context.RuntimeEpoch);
        Assert.NotEqual(oldRuntime.Epoch, context.RuntimeEpoch);
        await oldViewer.DisposeAsync();
        Assert.False(await fixture.RunningChats.TerminateExactAsync(
            oldViewer.SessionId, oldRuntime.Chat, TestContext.Current.CancellationToken));
        var row = Assert.Single(fixture.RunningChats.RunningSessions);
        Assert.Equal(1, row.ViewerCount);
        Assert.Equal(background, row.ContinueInBackground);
        Assert.Equal(background ? replacement.Chat : null, fixture.RetainedChat("takeover"));
        Assert.Equal(1, resources.RootProcess.DisposeCount);
        Assert.Equal(1, resources.ChildProcess.DisposeCount);
        Assert.Equal(1, stream.DisposalCount);
        var result = await newProxy.Chat.InputQueues.CreateQueueAsync(
            CreateQueue("new-owner", newProxy.Chat.InputQueues.Snapshot.Revision),
            TestContext.Current.CancellationToken);
        var persisted = await fixture.ReadSessionAsync("takeover");

        Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
        Assert.Equal(1, persisted.GetProperty("ownership-generation").GetInt64());
        Assert.Equal(newOwner, persisted.GetProperty("owning-profile-entity-id").GetString());
        Assert.Equal(background, persisted.GetProperty("continue-in-background").GetBoolean());
        Assert.NotEqual(oldRuntime.Epoch, newProxy.Client.LastAppliedCursor!.Value.Epoch);
        Assert.Equal(1, (await fixture.RuntimeAsync("takeover", 1)).SessionContext!.OwnershipGeneration);
    }

    [Fact]
    public async Task OwnerTermination_AwaitsProviderCleanupAfterChatDisposal()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(Session("provider-cleanup", background: true));
        await using var proxy = await fixture.OpenProxyAsync("provider-cleanup", AgentSessionOpenIntent.Start);
        var chat = await fixture.OwnerChatAsync("provider-cleanup", 0);
        var stream = fixture.Model.EnqueueStreamingResponse(isDisposalReady: false);
        chat.EnqueueUserMessage("active provider cleanup");
        await stream.WaitForClaimedAsync(TestContext.Current.CancellationToken);
        var disposal = chat.TerminateAsync(TestContext.Current.CancellationToken);
        Task<bool>? termination = null;
        Task? providerCleanup = null;
        try
        {
            await stream.WaitForDisposalStartedAsync(TestContext.Current.CancellationToken);
            await disposal;
            var sessionId = new AgentSessionId("provider-cleanup");
            var factory = new Mock<Phantom.Workspaces.Llm.IRunningAgentChatFactory>();
            factory.SetupGet(value => value.RunningSessions).Returns(new ObservableCollection<RunningAgentChat>());
            factory.Setup(value => value.GetOrCreateAsync(
                    sessionId, It.IsAny<AgentDefinition?>(), It.IsAny<AgentServices?>(),
                    It.IsAny<string?>(), It.IsAny<string?>(), true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RunningAgentChatLease(sessionId, chat, () => ValueTask.CompletedTask));
            factory.Setup(value => value.TerminateExactAsync(sessionId, chat, It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var table = new RunningAgentChatTable(factory.Object);
            await using var lease = await table.AcquireAsync(new AcquireAgentChatRequest
            {
                AgentSessionId = sessionId,
                OwnerRuntimeAcquisition = true,
                EntityName = "provider-cleanup",
            }, TestContext.Current.CancellationToken);
            providerCleanup = chat.WaitForProviderCleanupAsync(TestContext.Current.CancellationToken);
            termination = table.TerminateOwnerRuntimeExactAsync(
                sessionId, chat, TestContext.Current.CancellationToken, fixture.Time);
            Assert.False(providerCleanup.IsCompleted);
            Assert.False(termination.IsCompleted);
            Assert.Equal(0, stream.DisposalCount);
        }
        finally
        {
            stream.ReleaseDisposal();
            await disposal;
            if (providerCleanup is not null)
                await providerCleanup;
            if (termination is not null)
                Assert.True(await termination);
        }
        Assert.Equal(1, stream.DisposalCount);
        Assert.True(chat.IsTerminal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Takeover_CleanupBlocked_FencesOldEpochAndAwaitsExactCleanup(bool background)
    {
        const string newOwner = "22222222-2222-2222-2222-222222222222";
        await using var fixture = await ScenarioFixture.CreateAsync(Session("blocked-takeover", background: background));
        await using var oldProxy = await fixture.OpenProxyAsync("blocked-takeover", AgentSessionOpenIntent.Start);
        var oldRuntime = await fixture.RuntimeAsync("blocked-takeover", 0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resource = new GatedOwnedProcess(started, release.Task);
        Assert.IsType<AgentChat>(oldRuntime.Chat).RegisterOwnedResource(resource);
        await using var transport = fixture.CreateTransport();
        var takeover = RemoteAgentSessionClient.TakeOverAsync(
            transport,
            fixture.OpenRequest("blocked-takeover", AgentSessionOpenIntent.Status,
                ScenarioFixture.DefaultOwner, 0, Guid.NewGuid().ToString("N")),
            newOwner, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        using var canceled = new CancellationTokenSource();
        var waiter = oldRuntime.TryTerminateAsync(canceled.Token).AsTask();
        canceled.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
            Assert.False(takeover.IsCompleted);
            Assert.True(oldRuntime.IsFenced);
            Assert.False(oldRuntime.HasTerminated);
            Assert.False(oldProxy.Chat.IsTerminal);
            Assert.Null(await fixture.TryRuntimeAsync("blocked-takeover", 1));
            Assert.Equal(0, (await fixture.ReadSessionAsync("blocked-takeover"))
                .GetProperty("ownership-generation").GetInt64());
            await Assert.ThrowsAnyAsync<Exception>(() => oldProxy.Chat.InputQueues.CreateQueueAsync(
                CreateQueue("fenced-during-cleanup", oldProxy.Chat.InputQueues.Snapshot.Revision),
                TestContext.Current.CancellationToken));
        }
        finally { release.TrySetResult(); }
        await takeover;
        var replacement = await fixture.RuntimeAsync("blocked-takeover", 1);
        Assert.NotSame(oldRuntime.Chat, replacement.Chat);
        Assert.Equal(newOwner, ChatContext(replacement.Chat).OwningProfileEntityId);
        Assert.Equal(1, resource.DisposeCount);
        Assert.Equal(background ? replacement.Chat : null, fixture.RetainedChat("blocked-takeover"));
    }

    [Fact]
    public async Task Takeover_CleanupFails_DoesNotPublishSuccessfulTerminalOrStartReplacement()
    {
        var fixture = await ScenarioFixture.CreateAsync(Session("failed-takeover", background: true));
        var cleanupFailure = new InvalidOperationException("owned cleanup failed");
        try
        {
            await using var proxy = await fixture.OpenProxyAsync("failed-takeover", AgentSessionOpenIntent.Start);
            var runtime = await fixture.RuntimeAsync("failed-takeover", 0);
            var resource = new GatedOwnedProcess(
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                Task.FromException(cleanupFailure));
            Assert.IsType<AgentChat>(runtime.Chat).RegisterOwnedResource(resource);
            var terminated = 0;
            runtime.Terminated += (_, _) => Interlocked.Increment(ref terminated);
            await using var transport = fixture.CreateTransport();
            await Assert.ThrowsAnyAsync<Exception>(() => RemoteAgentSessionClient.TakeOverAsync(
                transport,
                fixture.OpenRequest("failed-takeover", AgentSessionOpenIntent.Status,
                    ScenarioFixture.DefaultOwner, 0, Guid.NewGuid().ToString("N")),
                "22222222-2222-2222-2222-222222222222", TestContext.Current.CancellationToken));
            Assert.True(runtime.IsFenced);
            Assert.False(runtime.HasTerminated);
            Assert.False(proxy.Chat.IsTerminal);
            Assert.Equal(0, terminated);
            Assert.Null(await fixture.TryRuntimeAsync("failed-takeover", 1));
            var persisted = await fixture.ReadSessionAsync("failed-takeover");
            Assert.Equal(0, persisted.GetProperty("ownership-generation").GetInt64());
            Assert.Equal(runtime.Epoch.Value, persisted.GetProperty("runtime-epoch").GetGuid());
            await Assert.ThrowsAnyAsync<Exception>(() => fixture.AcquireOwnerViewerAsync("failed-takeover"));
            Assert.Equal(1, resource.DisposeCount);
        }
        finally
        {
            try { await fixture.DisposeAsync(); }
            catch (AggregateException error) when (error.Flatten().InnerExceptions is [var failure]
                && ReferenceEquals(failure, cleanupFailure))
            {
                // The factory can re-report the already asserted owned-resource failure.
            }
        }
    }

    private static CurrentSessionContext ChatContext(IAgentChat chat)
    {
        var requestField = typeof(AgentChat).GetField(
            "request", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(requestField);
        var request = requestField.GetValue(Assert.IsType<AgentChat>(chat));
        Assert.NotNull(request);
        var services = Assert.IsType<AgentServices>(request.GetType().GetProperty("AgentServices")!.GetValue(request));
        return Assert.IsType<CurrentSessionContext>(services.CurrentSessionContext);
    }

    [Fact]
    public async Task CurrentSessionContext_TwoRemoteSessions_DoNotCrossContaminate()
    {
        await using var fixture = await ScenarioFixture.CreateAsync(
            Session("context-a", background: true),
            Session("context-b", background: true));
        await using var first = await fixture.OpenProxyAsync("context-a", AgentSessionOpenIntent.Start);
        await using var second = await fixture.OpenProxyAsync("context-b", AgentSessionOpenIntent.Start);
        var firstRuntime = await fixture.RuntimeAsync("context-a", 0);
        var secondRuntime = await fixture.RuntimeAsync("context-b", 0);
        var firstOwner = Assert.IsType<AgentChat>(firstRuntime.Chat);
        var secondOwner = Assert.IsType<AgentChat>(secondRuntime.Chat);
        var firstContext = Assert.IsType<CurrentSessionContext>(firstRuntime.SessionContext);
        var secondContext = Assert.IsType<CurrentSessionContext>(secondRuntime.SessionContext);

        Assert.Equal("context-a", first.Chat.Information.AgentSessionId);
        Assert.Equal("context-b", second.Chat.Information.AgentSessionId);
        Assert.Equal("context-a", firstContext.AgentSessionId);
        Assert.Equal("context-b", secondContext.AgentSessionId);
        Assert.NotEqual(firstContext.RuntimeEpoch, secondContext.RuntimeEpoch);
        Assert.NotSame(firstOwner, secondOwner);
    }

    private static ScenarioSession Session(string id, bool background = false) =>
        new(id, ScenarioFixture.DefaultOwner, 0, background, Definition(id));

    private static AgentDefinition Definition(string name) =>
        AgentDefinitionLoader.LoadAgentFromJson(
            $$"""
            {
              "kind": "prompt",
              "name": "{{name}}",
              "model": { "id": "echo", "provider": "echo", "apiType": "Echo" },
              "tools": []
            }
            """);

    private static CreateAgentInputQueueRequest CreateQueue(
        string name,
        long revision,
        AgentInputQueueImmediacy immediacy = AgentInputQueueImmediacy.Queue) => new()
    {
        CommandId = Guid.NewGuid(),
        ExpectedRevision = revision,
        Configuration = new AgentInputQueueConfiguration
        {
            Name = name,
            Immediacy = immediacy,
            Priority = 10,
        },
    };

    private static EnqueueAgentInputRequest Enqueue(
        string queueId, string text, long revision) => new()
    {
        TargetQueueId = queueId,
        Messages = [new ChatMessage(ChatRole.User, text)],
        CommandId = Guid.NewGuid(),
        ExpectedRevision = revision,
    };

    private static async Task<AgentInputQueueCommandResult?> ObserveAsync(
        Task<AgentInputQueueCommandResult> operation)
    {
        try
        {
            return await operation;
        }
        catch (RemoteAgentSessionException)
        {
            return null;
        }
    }

    private static async Task<Exception?> ObserveFailureAsync(Task operation)
    {
        try
        {
            await operation;
            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }

    private static string[] TextHistory(RemoteAgentChat chat) =>
        chat.History
            .SelectMany(item => item.Contents.OfType<TextContent>())
            .Select(content => content.Text)
            .ToArray();

    private static void AssertQueueStateEqual(
        AgentInputQueuesSnapshot expected,
        AgentInputQueuesSnapshot actual)
    {
        Assert.Equal(expected.Revision, actual.Revision);
        Assert.Equal(
            expected.Queues.OrderBy(queue => queue.QueueId).Select(queue => (
                queue.QueueId,
                queue.Name,
                queue.IsDefault,
                queue.IsImmediate,
                queue.Immediacy,
                queue.Priority,
                queue.Revision,
                Items: string.Join(",", queue.Items.Select(item => item.ItemId)))),
            actual.Queues.OrderBy(queue => queue.QueueId).Select(queue => (
                queue.QueueId,
                queue.Name,
                queue.IsDefault,
                queue.IsImmediate,
                queue.Immediacy,
                queue.Priority,
                queue.Revision,
                Items: string.Join(",", queue.Items.Select(item => item.ItemId)))));
    }

    private static bool IsStrictlyIncreasing(IEnumerable<long> values)
    {
        var sequence = values.ToArray();
        return sequence.Length >= 2
            && sequence.Zip(sequence.Skip(1)).All(pair => pair.First < pair.Second);
    }

    private static Task WaitForDisconnectAsync(RemoteAgentSessionClient client)
    {
        var disconnected = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.UnexpectedlyDisconnected += OnDisconnected;
        return WaitAndUnsubscribeAsync(disconnected.Task, Remove);

        void OnDisconnected(object? sender, EventArgs args) => disconnected.TrySetResult();
        void Remove() => client.UnexpectedlyDisconnected -= OnDisconnected;
    }

    private static Task WaitForQueueRevisionAsync(RemoteAgentChat chat, long revision)
    {
        if (chat.InputQueues.Snapshot.Revision >= revision)
            return Task.CompletedTask;
        var changed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        chat.InputQueues.Changed += OnChanged;
        OnChanged(null, EventArgs.Empty);
        return WaitAndUnsubscribeAsync(changed.Task, Remove);

        void OnChanged(object? sender, EventArgs args)
        {
            if (chat.InputQueues.Snapshot.Revision >= revision)
                changed.TrySetResult();
        }
        void Remove() => chat.InputQueues.Changed -= OnChanged;
    }

    private static Task WaitForCursorAsync(RemoteAgentSessionClient client, long sequence)
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameReceived += OnFrame;
        if (client.LastAppliedCursor?.Sequence >= sequence)
            arrived.TrySetResult();
        return WaitAndUnsubscribeAsync(arrived.Task, Remove);

        void OnFrame(object? sender, AgentSessionServerFrame frame)
        {
            if (frame.Sequence >= sequence) arrived.TrySetResult();
        }

        void Remove() => client.FrameReceived -= OnFrame;
    }

    private static Task WaitForSubagentAsync(RemoteAgentChat chat, string agentId)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyCollectionChanged)chat.SubAgents).CollectionChanged += OnChanged;
        OnChanged(null, default!);
        return WaitAndUnsubscribeAsync(changed.Task, Remove);

        void OnChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (chat.SubAgents.Any(child => child.AgentId == agentId))
                changed.TrySetResult();
        }

        void Remove() => ((INotifyCollectionChanged)chat.SubAgents).CollectionChanged -= OnChanged;
    }

    private static Task WaitForHistoryCountAsync(IAgentChat chat, int count)
    {
        if (chat.History.Count >= count)
            return Task.CompletedTask;
        var changed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyCollectionChanged)chat.History).CollectionChanged += OnChanged;
        OnChanged(null, default!);
        return WaitAndUnsubscribeAsync(changed.Task, Remove);

        void OnChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (chat.History.Count >= count)
                changed.TrySetResult();
        }

        void Remove() => ((INotifyCollectionChanged)chat.History).CollectionChanged -= OnChanged;
    }

    private static Task WaitForHistoryTextAsync(IAgentChat chat, string expected)
    {
        if (Contains())
            return Task.CompletedTask;
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyCollectionChanged)chat.History).CollectionChanged += OnChanged;
        if (Contains())
            Complete();
        return WaitAndUnsubscribeAsync(completion.Task, Remove);

        bool Contains() => chat.History.Any(
            item => item.Contents.OfType<TextContent>().Any(
                content => content.Text == expected));

        void OnChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (Contains())
                Complete();
        }

        void Complete()
        {
            completion.TrySetResult();
        }

        void Remove() => ((INotifyCollectionChanged)chat.History).CollectionChanged -= OnChanged;
    }

    private static Task WaitForPersistedTextAsync(
        AgentChat chat)
    {
        var middleware = Assert.IsType<StreamingPersistenceMiddleware>(
            chat.GetService(typeof(StreamingPersistenceMiddleware)));
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        middleware.MessagePersisted += OnPersisted;
        return completion.Task;

        void OnPersisted(ChatMessage message)
        {
            _ = message;
            middleware.MessagePersisted -= OnPersisted;
            completion.TrySetResult();
        }
    }

    private static Task WaitForModalCountAsync(RemoteAgentChat chat, int count)
    {
        if (chat.Modals.Count == count)
            return Task.CompletedTask;
        var changed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyCollectionChanged)chat.Modals).CollectionChanged += OnChanged;
        OnChanged(null, default!);
        return WaitAndUnsubscribeAsync(changed.Task, Remove);

        void OnChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (chat.Modals.Count == count)
                changed.TrySetResult();
        }
        void Remove() => ((INotifyCollectionChanged)chat.Modals).CollectionChanged -= OnChanged;
    }

    private static Task WaitForModalResponseAttemptsAsync(AgentChat chat, int count)
    {
        var attempts = 0;
        var reached = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        chat.ModalResponseAttempted += OnAttempted;
        return WaitAndUnsubscribeAsync(reached.Task, Remove);

        void OnAttempted(object? sender, EventArgs args)
        {
            if (Interlocked.Increment(ref attempts) == count)
                reached.TrySetResult();
        }
        void Remove() => chat.ModalResponseAttempted -= OnAttempted;
    }

    private static Task WaitForBusyStateAsync(RemoteAgentChat chat, bool isBusy)
    {
        if (chat.IsBusy == isBusy)
            return Task.CompletedTask;
        var changed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        chat.RuntimeStateChanged += OnChanged;
        OnChanged(null, EventArgs.Empty);
        return WaitAndUnsubscribeAsync(changed.Task, Remove);

        void OnChanged(object? sender, EventArgs args)
        {
            if (chat.IsBusy == isBusy)
                changed.TrySetResult();
        }
        void Remove() => chat.RuntimeStateChanged -= OnChanged;
    }

    private static Task WaitForRunningItemsAsync(IAgentChat chat, int count)
    {
        if (chat.RunningItems.Count == count)
            return Task.CompletedTask;
        var changed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var collection = (INotifyCollectionChanged)chat.RunningItems;
        collection.CollectionChanged += OnChanged;
        OnChanged(null, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        return WaitAndUnsubscribeAsync(changed.Task, Remove);

        void OnChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (chat.RunningItems.Count == count)
                changed.TrySetResult();
        }
        void Remove() => collection.CollectionChanged -= OnChanged;
    }

    private static Task WaitForRuntimeTerminationAsync(RemoteAgentSessionLease runtime)
    {
        if (runtime.HasTerminated)
            return Task.CompletedTask;
        var terminated = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Terminated += OnTerminated;
        if (runtime.HasTerminated)
            terminated.TrySetResult();
        return WaitAndUnsubscribeAsync(terminated.Task, Remove);

        void OnTerminated(object? sender, EventArgs args) => terminated.TrySetResult();
        void Remove() => runtime.Terminated -= OnTerminated;
    }

    private static Task WaitForTerminalAsync(RemoteAgentChat chat)
    {
        if (chat.IsTerminal)
            return Task.CompletedTask;
        var changed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        chat.RuntimeStateChanged += OnChanged;
        OnChanged(null, EventArgs.Empty);
        return WaitAndUnsubscribeAsync(changed.Task, Remove);

        void OnChanged(object? sender, EventArgs args)
        {
            if (chat.IsTerminal)
                changed.TrySetResult();
        }
        void Remove() => chat.RuntimeStateChanged -= OnChanged;
    }

    private static async Task WaitAndUnsubscribeAsync(Task task, Action unsubscribe)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
        finally
        {
            unsubscribe();
        }
    }

    private static async Task<RuntimeResources> AddOwnedRuntimeTreeAsync(
        RemoteAgentSessionLease runtime)
    {
        var owner = Assert.IsType<AgentChat>(runtime.Chat);
        var rootProcess = new TrackingOwnedProcess();
        owner.RegisterOwnedResource(rootProcess);
        await owner.GetOrCreateAsync(
            "owned-child",
            Definition("owned-child"),
            "owned-tool-call",
            TestContext.Current.CancellationToken);
        var child = Assert.IsType<AgentChat>(
            Assert.Single(owner.SubAgents, subagent => subagent.AgentId == "owned-child"));
        var childProcess = new TrackingOwnedProcess();
        child.RegisterOwnedResource(childProcess);
        return new RuntimeResources(rootProcess, childProcess);
    }

    private sealed record ScenarioSession(
        string SessionId,
        string Owner,
        long Generation,
        bool ContinueInBackground,
        AgentDefinition Definition);

    private sealed record RuntimeResources(
        TrackingOwnedProcess RootProcess,
        TrackingOwnedProcess ChildProcess);

    private sealed class TrackingOwnedProcess : IAsyncDisposable
    {
        private readonly TaskCompletionSource disposed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int disposeCount;

        internal bool IsDisposed => Volatile.Read(ref this.disposeCount) != 0;
        internal int DisposeCount => Volatile.Read(ref this.disposeCount);
        internal Task Disposed => this.disposed.Task;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Increment(ref this.disposeCount) == 1)
                this.disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class GatedOwnedProcess(TaskCompletionSource started, Task completion) : IAsyncDisposable
    {
        private int disposeCount;
        internal int DisposeCount => Volatile.Read(ref this.disposeCount);

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref this.disposeCount);
            started.TrySetResult();
            await completion;
        }
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueCommand_ResponseBeforeDeferredNotification_PreservesProjectionAndConflictContract(bool conflict)
    {
        var scheduler = new PausableTaskScheduler();
        await using var fixture = await ScenarioFixture.CreateWithSchedulerAsync(
            scheduler, Session("deferred-queue", background: true));
        await using var proxy = await fixture.OpenProxyAsync("deferred-queue", AgentSessionOpenIntent.Start);
        var attached = NextQueueFrameAppliedAsync(proxy, "session-snapshot");
        await using var observer = await fixture.OpenProxyAsync("deferred-queue", AgentSessionOpenIntent.Attach);
        await attached;
        var owner = await fixture.OwnerChatAsync("deferred-queue", 0);
        await owner.HistoryPopulated;
        var baseline = proxy.Chat.InputQueues.Snapshot.Revision;
        var notifications = 0;
        proxy.Chat.InputQueues.Changed += (_, _) => notifications++;
        scheduler.Pause();
        try
        {
            if (conflict)
                ((IAgentChat)owner).InputQueues.CreateQueue(CreateQueue("owner", baseline, AgentInputQueueImmediacy.Held));
            var command = proxy.Chat.InputQueues.CreateQueueAsync(
                CreateQueue("remote", baseline, AgentInputQueueImmediacy.Held), TestContext.Current.CancellationToken);
            if (conflict)
                Assert.Equal("conflict", (await Assert.ThrowsAsync<RemoteAgentSessionException>(() => command)).Code);
            else
            {
                var result = await command;
                Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
                Assert.Equal(baseline + 1, Assert.IsType<AgentInputQueuesSnapshot>(result.CurrentSnapshot).Revision);
                Assert.Equal(result.Revision, proxy.Chat.InputQueues.Snapshot.Revision);
                Assert.Equal(1, notifications);
            }
            await scheduler.WaitForQueuedTaskAsync(TestContext.Current.CancellationToken);
            Assert.Equal(baseline, observer.Chat.InputQueues.Snapshot.Revision);
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"Deferred queue publication: baseline={baseline}, visible={proxy.Chat.InputQueues.Snapshot.Revision}, conflict={conflict}.");
            var projected = NextQueueFrameAppliedAsync(proxy, "queue-changed");
            var observed = NextQueueFrameAppliedAsync(observer, "queue-changed");
            scheduler.Resume();
            await projected;
            await observed;
            Assert.Equal(1, notifications);
            AssertQueueStateEqual(((IAgentChat)owner).InputQueues.Snapshot, proxy.Chat.InputQueues.Snapshot);
            AssertQueueStateEqual(((IAgentChat)owner).InputQueues.Snapshot, observer.Chat.InputQueues.Snapshot);
            await proxy.DisposeAsync();
        }
        finally { scheduler.Resume(); }
    }

    [Fact(Timeout = 30000)]
    public async Task QueueCommand_SelectedNotificationAdmissionPrecedesMainCompletion()
    {
        await using var fixture = await ScenarioFixture.CreateWithSchedulerAsync(
            new PausableTaskScheduler(), Session("selected-queue-order", background: true));
        await using var proxy = await fixture.OpenProxyAsync("selected-queue-order", AgentSessionOpenIntent.Start);
        var runtime = await fixture.RuntimeAsync("selected-queue-order", 0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new System.Collections.Concurrent.ConcurrentQueue<string>();
        runtime.BeforeQueuePublicationAdmissionAsync = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        runtime.MainCompletionQueueAdmissionDeferred = () => deferred.TrySetResult();
        void OnFrame(object? sender, AgentSessionServerFrame frame)
        {
            frames.Enqueue(frame.Type);
            if (frame.Type == "command-completed") completed.TrySetResult();
        }
        proxy.Client.FrameReceived += OnFrame;
        Task<AgentInputQueueCommandResult>? command = null;
        try
        {
            command = proxy.Chat.InputQueues.CreateQueueAsync(
                CreateQueue("ordered", proxy.Chat.InputQueues.Snapshot.Revision, AgentInputQueueImmediacy.Held),
                TestContext.Current.CancellationToken);
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Same(deferred.Task, await Task.WhenAny(deferred.Task, completed.Task)
                .WaitAsync(TestContext.Current.CancellationToken));
            Assert.False(command.IsCompleted);
            Assert.False(release.Task.IsCompleted);
            release.TrySetResult();
            Assert.Equal(AgentInputQueueCommandStatus.Applied, (await command).Status);
            await completed.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(["queue-changed", "command-completed"], frames.ToArray());
            Assert.Equal(1, proxy.Chat.InputQueues.Snapshot.Revision);
        }
        finally
        {
            release.TrySetResult();
            proxy.Client.FrameReceived -= OnFrame;
            if (command is not null) await command;
        }
    }

    private static async Task NextQueueFrameAppliedAsync(ProxyHandle proxy, string frameType)
    {
        var received = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrame(object? sender, AgentSessionServerFrame frame)
        {
            if (frame.Type != frameType) return;
            received.TrySetResult((Task)typeof(RemoteAgentChat).GetField("frameApplication",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(proxy.Chat)!);
        }
        proxy.Client.FrameReceived += OnFrame;
        try { await await received.Task.WaitAsync(TestContext.Current.CancellationToken); }
        finally { proxy.Client.FrameReceived -= OnFrame; }
    }

    private sealed class ScenarioFixture : IAsyncDisposable
    {
        internal const string DefaultOwner = "11111111-1111-1111-1111-111111111111";

        private readonly InMemoryDataAccessLayer data;
        private readonly AgentChatFactory chatFactory;
        private readonly RunningAgentChatTable runningChats;
        private readonly RemoteAgentSessionRuntimeRegistry runtimes;
        private readonly AgentSessionTransportListener productionListener;
        private readonly TransportRegistry transportRegistry = new();
        private readonly TransportPeerIdentityProvider peerIdentities = new();
        private readonly Dictionary<string, EntityId> sessionEntities = new(StringComparer.Ordinal);
        private readonly List<ReconnectableLocalTransport> transports = [];
        private readonly FaultCapture1792 capture = new();

        private ScenarioFixture(TaskScheduler? ownerScheduler = null)
        {
            this.data = new InMemoryDataAccessLayer(timeProvider: this.Time);
            this.Persistence = new InMemoryAgentPersistenceStore(this.Time);
            this.chatFactory = new AgentChatFactory(
                this.Persistence,
                new AgentServices { ChatClientOverride = this.Model },
                ownerScheduler ?? TaskScheduler.Default);
            this.runningChats = new RunningAgentChatTable(this.chatFactory);
            this.runtimes = new RemoteAgentSessionRuntimeRegistry(Time);
            var runtimeFactory = new DataAccessAgentSessionRuntimeHostFactory(
                this.data,
                this.runningChats,
                new AgentSessionRuntimeContextFactory(null),
                Time,
                new AgentServices { ChatClientOverride = this.Model });
            var host = new RemoteAgentSessionHost(
                new AllowAllAuthorizer(this),
                this.runtimes,
                runtimeFactory);
            host.FaultObservations = this.capture.Faults;
            this.productionListener = new AgentSessionTransportListener(
                host, this.peerIdentities, this.capture);
            this.productionListener.AttachFailed += failure =>
                this.capture.Record("listener-AttachFailed", error: failure.Error,
                    context: $"{failure.Stage}/{failure.Category}");
            this.Listener = new ObservableTransportListener(
                this.productionListener, this.peerIdentities, this.capture);
            this.transportRegistry.Register(this.Listener);
        }

        internal FakeTimeProvider Time { get; } =
            new(DateTimeOffset.Parse("2026-09-14T00:00:00Z"));
        internal DeterministicTestChatClient Model { get; } = new();
        internal InMemoryAgentPersistenceStore Persistence { get; }
        internal RunningAgentChatTable RunningChats => this.runningChats;
        internal IAgentChat? RetainedChat(string sessionId)
        {
            var field = typeof(RunningAgentChatTable).GetField(
                "_continueInBackgroundLeases", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(field);
            var leases = Assert.IsType<Dictionary<AgentSessionId, RunningAgentChatLease>>(field.GetValue(this.runningChats));
            return leases.GetValueOrDefault(new AgentSessionId(sessionId))?.AgentChat;
        }

        internal async Task<RunningAgentChatLease> AcquireOwnerViewerAsync(string sessionId)
            => await this.runningChats.AcquireAsync(new AcquireAgentChatRequest
            {
                AgentSessionId = new AgentSessionId(sessionId),
                AgentSessionEntity = await this.ReadSessionAsync(sessionId),
                EntityName = sessionId,
            }, TestContext.Current.CancellationToken);
        internal ObservableTransportListener Listener { get; }
        internal string? DeniedSessionId { get; set; }
        internal bool EnforceStoredAuthorization { get; private set; }
        internal List<string> ProfileConnections { get; } = [];

        internal ValueTask<AgentSessionAuthorizationDecision> AuthorizeStoredAsync(
            TransportPeerIdentity peer, AgentSessionAuthorizationRequest request, CancellationToken ct)
            => new AgentSessionAttachAuthorizer(this.data, this.runtimes)
                .AuthorizeAsync(peer, request, ct);

        internal async Task EnableStoredAuthorizationAsync()
        {
            using var profile = JsonDocument.Parse(
                $$"""
                {
                  "entity-id": "{{DefaultOwner}}",
                  "entity-types": ["entity", "user-computer-profile"],
                  "names": [["tests", "scenario-owner"]],
                  "user-entity-id": "{{DefaultOwner}}"
                }
                """);
            var result = await this.data.UpdateAsync(new UpdateRequest
            {
                UpdateMetadata = new UpdateMetadata
                {
                    Comment = new Markdown { Text = "Seed authenticated scenario owner" },
                },
                Changes =
                [
                    new EntityChange
                    {
                        EntityId = new EntityId(DefaultOwner),
                        Data = profile.RootElement.Clone(),
                        EntityChangeMode = EntityChangeMode.Replace,
                    },
                ],
            }, TestContext.Current.CancellationToken);
            Assert.Empty(Assert.Single(result.EntityResults).Errors);
            this.EnforceStoredAuthorization = true;
        }

        internal ITransportFactoryRegistry CreateProfileTransportRegistry()
        {
            var factory = new TransportFactoryRegistry();
            factory.Register(new ScenarioProfileTransportFactory(this));
            return factory;
        }

        internal async Task PersistHistoryAsync(string sessionId, string question, string answer)
        {
            await this.Persistence.StoreAsync(new StoreRequestAgent
            {
                Agent = new PersistedAgent
                {
                    AgentSessionId = sessionId,
                    AgentDefinitionJson = BsonDocument.Parse(Definition("child").ToJson()),
                    AgentSessionJson = BsonDocument.Parse($$"""{"session-id":"{{sessionId}}"}"""),
                },
                NewMessages =
                [
                    new ChatMessage(ChatRole.User, question),
                    new ChatMessage(ChatRole.Assistant, answer),
                ],
            }, TestContext.Current.CancellationToken);
        }

        internal static async Task<ScenarioFixture> CreateAsync(params ScenarioSession[] sessions)
        {
            var fixture = new ScenarioFixture();
            foreach (var session in sessions)
                await fixture.SeedAsync(session);
            return fixture;
        }

        internal static async Task<ScenarioFixture> CreateWithSchedulerAsync(TaskScheduler scheduler, params ScenarioSession[] sessions)
        {
            var fixture = new ScenarioFixture(scheduler);
            foreach (var session in sessions)
                await fixture.SeedAsync(session);
            return fixture;
        }

        private sealed class ScenarioProfileTransportFactory(ScenarioFixture fixture) : ITransportFactory
        {
            public Task<ITransport?> ConnectToAsync(JsonElement descriptor, CancellationToken ct = default)
            {
                if (!descriptor.TryGetProperty("type", out var type)
                    || type.GetString() != "user-computer-profile")
                    return Task.FromResult<ITransport?>(null);
                var owner = descriptor.GetProperty("entity-id").GetString()!;
                fixture.ProfileConnections.Add(owner);
                return Task.FromResult<ITransport?>(owner == ScenarioFixture.DefaultOwner
                    ? fixture.CreateTransport() : null);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        internal async Task SeedAsync(ScenarioSession session)
        {
            var entityData = AgentSessionEntityFactory.CreateEntityData(
                new CreateAgentSessionEntityDataRequest
                {
                    AgentDefinitionEntityId = new EntityId(),
                    AgentDisplayName = session.Definition.DisplayName ?? session.SessionId,
                    AgentSessionId = session.SessionId,
                    AgentSessionNames = [new EntityName("tests", session.SessionId)],
                    CurrentTime = Time.GetUtcNow(),
                    ComputerName = "scenario-host",
                    HostProfileEntityId = new EntityId(session.Owner),
                    OwnershipGeneration = session.Generation,
                    ContinueInBackground = session.ContinueInBackground,
                });
            var values = entityData.EnumerateObject().ToDictionary(
                property => property.Name,
                property => (object?)property.Value.Clone(),
                StringComparer.Ordinal);
            values["definition"] = JsonDocument.Parse(session.Definition.ToJson()).RootElement.Clone();
            var data = JsonSerializer.SerializeToElement(values);
            var entityId = new EntityId(data.GetProperty("entity-id").GetString()!);
            var result = await this.data.UpdateAsync(new UpdateRequest
            {
                UpdateMetadata = new UpdateMetadata
                {
                    Comment = new Markdown { Text = $"Seed {session.SessionId}" },
                },
                Changes =
                [
                    new EntityChange
                    {
                        EntityId = entityId,
                        Data = data,
                        EntityChangeMode = EntityChangeMode.Replace,
                    },
                ],
            }, TestContext.Current.CancellationToken);
            Assert.Empty(Assert.Single(result.EntityResults).Errors);
            this.sessionEntities.Add(session.SessionId, entityId);
        }

        internal ReconnectableLocalTransport CreateTransport()
        {
            var transport = new ReconnectableLocalTransport(
                this.transportRegistry, channel => this.peerIdentities.SetIdentity(channel,
                    new TransportPeerIdentity
                    {
                        AuthenticationScheme = "scenario-local",
                        StablePeerId = "gui-client",
                        UserEntityId = DefaultOwner,
                    }), this.capture);
            this.transports.Add(transport);
            return transport;
        }

        internal LocalTransport CreateUnauthenticatedTransport() => new(this.transportRegistry);

        internal async Task<ProxyHandle> OpenProxyAsync(
            string sessionId,
            AgentSessionOpenIntent intent,
            string owner = DefaultOwner,
            long generation = 0,
            string? attachmentToken = null,
            ReplayCursor? cursor = null,
            TaskScheduler? foregroundScheduler = null)
        {
            var transport = this.CreateTransport();
            var client = new RemoteAgentSessionClient(transport, Time);
            client.FaultObservations = this.capture.Faults;
            client.ApplicationReceiptObservations = this.capture.Applications;
            var request = this.OpenRequest(
                sessionId,
                intent,
                owner,
                generation,
                attachmentToken ?? Guid.NewGuid().ToString("N"),
                cursor);
            var chat = await RemoteAgentChat.AttachAsync(new RemoteAgentChatAttachOptions
            {
                Client = client,
                OpenRequest = request,
                ForegroundScheduler = foregroundScheduler ?? TaskScheduler.Default,
            }, TestContext.Current.CancellationToken);
            return new ProxyHandle(transport, client, chat, request);
        }

        internal AgentSessionOpenRequest OpenRequest(
            string sessionId,
            AgentSessionOpenIntent intent,
            string owner,
            long generation,
            string attachmentToken,
            ReplayCursor? cursor = null) => new()
        {
            ProtocolVersion = Phantom.Workspaces.Llm.Remote.AgentSessionProtocol.Version,
            AgentSessionId = sessionId,
            ExpectedOwningProfileEntityId = owner,
            ExpectedOwnershipGeneration = generation,
            OpenIntent = intent,
            AttachmentToken = attachmentToken,
            Capabilities = [],
            ReplayCursor = cursor,
        };

        internal async Task<RemoteAgentSessionLease> RuntimeAsync(
            string sessionId, long generation) =>
            await this.TryRuntimeAsync(sessionId, generation)
            ?? throw new Xunit.Sdk.XunitException("Expected a running remote session.");

        internal ValueTask<RemoteAgentSessionLease?> TryRuntimeAsync(
            string sessionId, long generation) =>
            this.runtimes.TryGetAsync(
                sessionId, generation, TestContext.Current.CancellationToken);

        internal async Task<AgentChat> OwnerChatAsync(string sessionId, long generation) =>
            Assert.IsType<AgentChat>((await this.RuntimeAsync(sessionId, generation)).Chat);

        internal async Task<JsonElement> ReadSessionAsync(string sessionId)
        {
            var result = await this.data.GetAsync(new GetRequest
            {
                Entities =
                [
                    new GetEntityRequest { EntityId = this.sessionEntities[sessionId] },
                ],
            }, TestContext.Current.CancellationToken);
            return Assert.Single(result.Batches.SelectMany(batch => batch.Entities)).Data!.Value;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                this.capture.Drain();
                foreach (var transport in this.transports)
                    await transport.DisposeAsync();
                await this.productionListener.DisposeAsync();
                await this.chatFactory.DisposeAsync();
            }
            catch (Exception error) { this.capture.Record("fixture-cleanup/fault", this, error); throw; }
            finally { this.capture.Dispose(); }
        }
    }

    private sealed class ProxyHandle(
        ReconnectableLocalTransport transport,
        RemoteAgentSessionClient client,
        RemoteAgentChat chat,
        AgentSessionOpenRequest openRequest) : IAsyncDisposable
    {
        internal ReconnectableLocalTransport Transport { get; } = transport;
        internal RemoteAgentSessionClient Client { get; } = client;
        internal RemoteAgentChat Chat { get; } = chat;
        internal AgentSessionOpenRequest OpenRequest { get; } = openRequest;

        public async ValueTask DisposeAsync()
        {
            await this.Chat.DisposeAsync();
            await this.Transport.DisposeAsync();
        }
    }

    private sealed class ReconnectableLocalTransport(
        TransportRegistry registry, Action<IMessageChannel> authenticateServerChannel, FaultCapture1792 capture) : ITransport
    {
        private readonly object gate = new();
        private readonly List<LocalTransport> connections = [];
        private bool disposed;

        internal Task LastChannelCompletion { get; private set; } = Task.CompletedTask;

        public async Task<IMessageChannel> ConnectToMessageChannelAsync(
            JsonElement request, CancellationToken ct = default)
        {
            LocalTransport connection;
            lock (this.gate)
            {
                ObjectDisposedException.ThrowIf(this.disposed, this);
                connection = new LocalTransport(registry, authenticateServerChannel);
                this.connections.Add(connection);
            }
            var channel = await connection.ConnectToMessageChannelAsync(request, ct);
            this.LastChannelCompletion = channel.Reader.Completion;
            var context = request.GetRawText();
            capture.Record("client-open", channel, raw: request, receipt: this.LastChannelCompletion);
            return new FaultCapture1792.Channel(channel, capture, context);
        }

        public Task<Stream> ConnectToStreamAsync(
            JsonElement request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        internal async Task DropConnectionsAsync()
        {
            LocalTransport[] current;
            lock (this.gate)
            {
                current = this.connections.ToArray();
                this.connections.Clear();
            }
            foreach (var connection in current)
                await connection.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            lock (this.gate)
            {
                if (this.disposed)
                    return;
                this.disposed = true;
            }
            await this.DropConnectionsAsync();
        }
    }

    private sealed class ObservableTransportListener(
        AgentSessionTransportListener inner, TransportPeerIdentityProvider peerIdentities, FaultCapture1792 capture)
        : ITransportListener
    {
        internal ObservableChannel LastChannel { get; private set; } = null!;

        internal Func<JsonElement, ObservableChannel, CancellationToken, Task>? AfterChannelAllocatedAsync { get; set; }

        public async Task<IAsyncDisposable?> OnChannelOpenAsync(
            JsonElement request, IMessageChannel channel, CancellationToken ct = default)
        {
            var context = request.GetRawText();
            capture.Record("server-open", channel, raw: request);
            var observableChannel = new ObservableChannel(channel, capture, context);
            this.LastChannel = observableChannel;
            if (this.AfterChannelAllocatedAsync is { } afterChannelAllocated)
                await afterChannelAllocated(request, observableChannel, ct);
            peerIdentities.SetIdentity(
                observableChannel, peerIdentities.GetRequiredIdentity(channel));
            try
            {
                return await inner.OnChannelOpenAsync(request, observableChannel, ct);
            }
            catch (Exception error)
            {
                capture.Drain();
                capture.Record("listener-escaped/channel-completion", observableChannel, error, context: context);
                throw;
            }
        }

        public Task<IAsyncDisposable?> OnStreamOpenAsync(
            JsonElement request, Stream stream, CancellationToken ct = default) =>
            inner.OnStreamOpenAsync(request, stream, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ObservableChannel : IMessageChannel
    {
        private readonly IMessageChannel inner;
        private readonly ObservableWriter writer;
        private readonly RecordingReader reader;
        private readonly FaultCapture1792 capture;
        private readonly string context;

        internal ObservableChannel(IMessageChannel inner, FaultCapture1792 capture, string context)
        {
            this.inner = inner;
            this.capture = capture;
            this.context = context;
            this.writer = new ObservableWriter(inner.Writer, capture, context);
            this.reader = new RecordingReader(inner.Reader);
        }

        public ChannelWriter<JsonElement> Writer => this.writer;
        public ChannelReader<JsonElement> Reader => this.reader;
        internal IReadOnlyList<JsonElement> ReceivedMessages => this.reader.Messages;
        internal AsyncWriteGate ArmNextAsyncWrite() => this.writer.ArmNext();
        public async ValueTask DisposeAsync()
        {
            this.capture.Drain();
            this.capture.Record("server-channel/pre-dispose", this, context: this.context);
            try { await this.inner.DisposeAsync(); }
            catch (Exception error) { this.capture.Record("server-channel/dispose-fault", this, error, context: this.context); throw; }
            finally { this.capture.Drain(); }
        }
    }

    private sealed class RecordingReader(ChannelReader<JsonElement> inner)
        : ChannelReader<JsonElement>
    {
        private readonly ConcurrentQueue<JsonElement> messages = [];

        internal IReadOnlyList<JsonElement> Messages => this.messages.ToArray();
        public override Task Completion => inner.Completion;
        public override bool TryRead(out JsonElement item)
        {
            if (!inner.TryRead(out item))
                return false;
            this.messages.Enqueue(item.Clone());
            return true;
        }
        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
            inner.WaitToReadAsync(cancellationToken);
    }

    private sealed class ObservableWriter(ChannelWriter<JsonElement> inner, FaultCapture1792 capture, string context)
        : ChannelWriter<JsonElement>
    {
        private readonly object gate = new();
        private AsyncWriteGate? next;

        internal AsyncWriteGate ArmNext()
        {
            lock (this.gate)
            {
                Assert.Null(this.next);
                return this.next = new AsyncWriteGate();
            }
        }

        public override bool TryComplete(Exception? error = null)
        {
            capture.Record("server-writer/complete", this, error, context: context);
            return inner.TryComplete(error);
        }

        public override bool TryWrite(JsonElement item) =>
            inner.TryWrite(item);

        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default) =>
            inner.WaitToWriteAsync(cancellationToken);

        public override async ValueTask WriteAsync(
            JsonElement item, CancellationToken cancellationToken = default)
        {
            capture.Record("server-writer/before-write", this, raw: item, context: context);
            AsyncWriteGate? armed;
            lock (this.gate)
            {
                armed = this.next;
                this.next = null;
            }
            if (armed is not null)
            {
                armed.MarkStarted();
                await armed.WaitForReleaseAsync(cancellationToken);
            }
            try { await inner.WriteAsync(item, cancellationToken); }
            catch (Exception error)
            {
                capture.Drain();
                capture.Record("server-writer/write-fault", this, error, item, context);
                throw;
            }
            armed?.MarkCompleted();
        }
    }

    private sealed class AsyncWriteGate
    {
        private readonly TaskCompletionSource started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource completed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Started => this.started.Task.WaitAsync(TestContext.Current.CancellationToken);
        internal Task Completed => this.completed.Task.WaitAsync(TestContext.Current.CancellationToken);
        internal void MarkStarted() => this.started.TrySetResult();
        internal void Release() => this.release.TrySetResult();
        internal Task WaitForReleaseAsync(CancellationToken ct) => this.release.Task.WaitAsync(ct);
        internal void MarkCompleted() => this.completed.TrySetResult();
    }

    private sealed class PausableTaskScheduler : TaskScheduler
    {
        private readonly object gate = new();
        private readonly Queue<Task> queued = [];
        private TaskCompletionSource queuedSignal = NewSignal();
        private bool paused;

        internal void Pause()
        {
            lock (this.gate)
            {
                Assert.Empty(this.queued);
                this.paused = true;
                this.queuedSignal = NewSignal();
            }
        }

        internal void Resume()
        {
            Task[] pending;
            lock (this.gate)
            {
                this.paused = false;
                pending = this.queued.ToArray();
                this.queued.Clear();
                this.queuedSignal = NewSignal();
            }

            foreach (var task in pending)
                Assert.True(this.TryExecuteTask(task));
        }

        internal async Task WaitForQueuedTaskAsync(CancellationToken ct)
        {
            while (true)
            {
                Task available;
                lock (this.gate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (this.queued.Count > 0)
                        return;
                    available = this.queuedSignal.Task;
                }

                await available.WaitAsync(ct);
            }
        }

        internal void RunNext()
        {
            Task task;
            lock (this.gate)
            {
                task = this.queued.Dequeue();
                if (this.queued.Count == 0)
                    this.queuedSignal = NewSignal();
            }
            Assert.True(this.TryExecuteTask(task));
        }

        protected override void QueueTask(Task task)
        {
            lock (this.gate)
            {
                if (this.paused)
                {
                    this.queued.Enqueue(task);
                    this.queuedSignal.TrySetResult();
                    return;
                }
            }

            Assert.True(this.TryExecuteTask(task));
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued)
        {
            lock (this.gate)
            {
                if (this.paused)
                    return false;
            }

            return this.TryExecuteTask(task);
        }

        protected override IEnumerable<Task> GetScheduledTasks()
        {
            lock (this.gate)
                return this.queued.ToArray();
        }

        private static TaskCompletionSource NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class AllowAllAuthorizer(ScenarioFixture fixture) : IAgentSessionAttachAuthorizer
    {
        public async ValueTask<AgentSessionAuthorizationDecision> AuthorizeAsync(
            TransportPeerIdentity peer,
            AgentSessionAuthorizationRequest request,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.AgentSessionId == fixture.DeniedSessionId)
                return new AgentSessionAuthorizationDecision { IsAllowed = false };
            return fixture.EnforceStoredAuthorization
                ? await fixture.AuthorizeStoredAsync(peer, request, ct)
                : new AgentSessionAuthorizationDecision { IsAllowed = true };
        }
    }

}
