using System.Text.Json;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    public sealed record NativeCanonicalRecoveryScenario(
        RemoteAgentChat Remote,
        Task OlderReadEntered,
        Action ReleaseOlder,
        Func<Func<Task>, Task> RecoverAsync,
        Func<AgentChatHistoryItem[]> ServerHistory,
        Func<(long Frames, long Bytes)> ReceivedWork,
        Func<string, Task> PublishOrdinaryAsync,
        Func<AgentCanonicalHistoryCursor> AppliedCursor,
        Func<Func<bool>, Action<int, int, long>, CancellationToken, Task<int>> PublishPressureAsync,
        Func<(long CapturedRows, long PositionVisits, long SnapshotVisits, int PressureAccepted)> SourceHistoryWork,
        Action<Action<int, long>?> ObserveRecoveryPressure,
        Action PermitOlderPage,
        Func<Task> StartCancellationTargetAsync,
        Func<Task> CompleteHeldInteractionsAsync,
        Action ReleaseCancellationTarget,
        Func<IReadOnlyDictionary<string, JsonElement>> OwnershipMetrics,
        Action<string> ObserveOwnership,
        Func<Task> DrainUpstreamAsync,
        Action StopUnavailableCarrierWaits);

    // Shares the actual authenticated listener, persisted policy, runtime factory and signed wire
    // with managed recovery coverage; the caller owns the real native application and output.
    public static async Task WithNativeCanonicalRecoveryAsync(int count, bool reverse,
        Func<NativeCanonicalRecoveryScenario, Task> exercise, bool recoverInteractions = false)
    {
        var output = TestContext.Current.TestOutputHelper!;
        void ObserveCarrier(string message)
        {
            if (message.Contains("transition", StringComparison.Ordinal) ||
                message.Contains("intentional", StringComparison.Ordinal) ||
                message.Contains("main loss", StringComparison.Ordinal) ||
                message.Contains("listener owner", StringComparison.Ordinal) ||
                message.Contains("mutations admitted", StringComparison.Ordinal) ||
                message.Contains("replacement main", StringComparison.Ordinal) ||
                message.Contains("chat connected", StringComparison.Ordinal) ||
                message.Contains("physical receive", StringComparison.Ordinal) ||
                message.Contains("server send FAILED", StringComparison.Ordinal) ||
                message.Contains("write canceled", StringComparison.Ordinal) ||
                message.Contains("token canceled", StringComparison.Ordinal) ||
                message.Contains("physical-end", StringComparison.Ordinal) ||
                message.Contains("final wire", StringComparison.Ordinal))
                output.WriteLine(message);
        }
        var wire = await CanonicalRecoveryWire.CreateAsync(ObserveCarrier);
        wire.ObservePhysicalMainWrites = true;
        wire.UseReverse = reverse;
        wire.ReuseMainTransport = recoverInteractions;
        var canonicalFrames = new System.Collections.Concurrent.ConcurrentQueue<object>();
        var messages = Enumerable.Range(0, count - 2)
            .Select(index => new ChatMessage(ChatRole.User, $"native ordinary {index}")).ToList();
        for (var index = 0; index < 2; index++)
            messages.Add(new(ChatRole.Assistant, [new FunctionCallContent($"native-call-{index}", "synthetic",
                new Dictionary<string, object?> { ["complete"] = new string('x', 8192) + $" native body {index}" })])
            {
                AdditionalProperties = new() { ["phantomAssistantRunId"] = "native-canonical-run" },
            });
        ControlRecoveryFixture fixture;
        CancellationTargetEcho? cancellationTarget = null;
        try
        {
            fixture = await ProductionRecoveryFixture.CreateAsync(wire, messages.ToArray(),
                decorateProvider: provider => cancellationTarget = new(provider), normalProductionRequests: true);
        }
        catch (Exception primary)
        {
            try { await wire.DisposeAsync(); }
            catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
            throw;
        }
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        fixture.Client.FaultObservations = new();
        fixture.Runtime.FaultObservations = new();
        fixture.Client.ApplicationReceiptObservations = new();
        void ObserveOwnership(string stage)
        {
            if (stage.EndsWith("failed-before-cleanup", StringComparison.Ordinal) &&
                fixture.Client.FaultObservations?.FirstOrDefault(fault => fault.Error is RemoteAgentProtocolException)
                    ?.Frame?.Frame is { } failedFrame)
            {
                var replay = fixture.Runtime.Replay.ReadAfter(new ReplayCursor
                {
                    Epoch = failedFrame.RuntimeEpoch,
                    Sequence = Math.Max(0, failedFrame.Sequence - 8),
                });
                output.WriteLine($"NATIVE PUBLISHED GAP covered={replay.IsCovered}: " +
                    JsonSerializer.Serialize(replay.Frames.Take(16).Select(frame =>
                    {
                        var value = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame);
                        var change = value as DisplayHistoryChangedEvent;
                        return new
                        {
                            frame.Sequence,
                            frame.Type,
                            SnapshotId = change?.SnapshotId,
                            MatchesAttachment = change is null ? (bool?)null :
                                change.AttachmentToken == fixture.Client.AttachmentToken,
                            BeforeVersion = change?.Before?.Version,
                            AfterVersion = change?.After?.Version,
                        };
                    })));
            }
            TestContext.Current.TestOutputHelper!.WriteLine($"NATIVE UPSTREAM reverse={reverse} N={count} stage={stage}: " +
                JsonSerializer.Serialize(new
                {
                    Publications = fixture.Runtime.PublicationOwnership,
                    Admission = fixture.Remote.FrameOwnership,
                    Receive = fixture.Client.MainReceiveOwnership,
                    Main = fixture.Runtime.MainDeliveryOwnership,
                    Applications = fixture.Client.ApplicationReceiptObservations.Where(receipt => !receipt.Receipt.IsCompleted)
                        .Select(receipt => new { receipt.FrameType, receipt.FrameSequence, receipt.Receipt.Status }).ToArray(),
                    ApplicationDrain = fixture.Remote.DrainAdmittedFramesAsync().Status,
                    CanonicalFrames = canonicalFrames.ToArray(),
                    Connected = fixture.Remote.IsConnected,
                    CarrierEnded = fixture.Client.MainCarrierEnded?.Status,
                    FaultCount = fixture.Client.FaultObservations?.Count,
                    RuntimeFaultCount = fixture.Runtime.FaultObservations?.Count,
                    RuntimeFaults = fixture.Runtime.FaultObservations?.Take(8).Select(fault => new
                    {
                        fault.Boundary,
                        ErrorType = fault.Error.GetType().Name,
                        ErrorMessage = fault.Error.Message.Length <= 1024 ? fault.Error.Message :
                            fault.Error.Message[..1024],
                        ErrorStack = fault.Error.StackTrace?.Split('\n').Take(16).ToArray(),
                        OwnerBatch = fault.Error.Data["OwnerBatch"],
                        RacedOwnerBatch = fault.Error.Data["RacedOwnerBatch"],
                        PendingRecords = fault.Error.Data["PendingRecords"],
                        PendingBytes = fault.Error.Data["PendingBytes"],
                        fault.CancellationRequested,
                    }).ToArray(),
                    Faults = fixture.Client.FaultObservations?.Take(8).Select(fault => new
                    {
                        fault.Boundary,
                        ErrorType = fault.Error.GetType().Name,
                        RemoteFailureCode = (fault.Error as RemoteAgentSessionException)?.Code,
                        RemoteFailureMessage = fault.Error is RemoteAgentSessionException
                            ? fault.Error.Message.Length <= 1024 ? fault.Error.Message : fault.Error.Message[..1024]
                            : null,
                        ProtocolFailure = fault.Error is RemoteAgentProtocolException ? fault.Error.Message : null,
                        ReceivedVersion = fault.Error.Data["ReceivedVersion"],
                        BeforeVersion = fault.Error.Data["BeforeVersion"],
                        AfterVersion = fault.Error.Data["AfterVersion"],
                        SnapshotVersion = fault.Error.Data["SnapshotVersion"],
                        ResumeThroughVersion = fault.Error.Data["ResumeThroughVersion"],
                        Recovering = fault.Error.Data["Recovering"],
                        RecoveryStatus = fault.Error.Data["RecoveryStatus"],
                        ErrorStack = fault.Error.StackTrace?.Split('\n').Take(8).ToArray(),
                        OwnerType = fault.Owner.GetType().Name,
                        fault.CancellationRequested,
                        FrameType = fault.Frame?.Frame?.Type,
                        FrameSequence = fault.Frame?.Frame?.Sequence,
                        PrecedingCursor = fault.Frame?.PrecedingCursor,
                        PrecedingEpoch = fault.Frame?.PrecedingEpoch,
                        FrameEpoch = fault.Frame?.Frame?.RuntimeEpoch,
                        FrameResetCursor = fault.Frame?.Frame?.ReplayResetCursor,
                        RequestReplayCursor = fault.Frame?.Request.ReplayCursor,
                        RequestAttachmentGeneration = fault.Frame?.Request.AttachmentGenerationId,
                        OpenReceiptStatus = fault.Frame?.OpenReceipt.Status,
                        AttachmentGeneration = fault.Request?.AttachmentGenerationId,
                        fault.Epoch,
                        fault.ReceiptStatus,
                    }).ToArray(),
                }));
        }
        var olderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var olderPages = Channel.CreateBounded<bool>(1);
        fixture.Runtime.BeforeDisplayPageReadAsync = async (request, token) =>
        {
            if (request.Before is null) return;
            olderEntered.TrySetResult();
            while (await olderPages.Reader.WaitToReadAsync(token))
                if (olderPages.Reader.TryRead(out _)) break;
        };
        var firstCut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedUpdates = 0;
        var captures = 0;
        var admittedDeltas = 0;
        var pressureAccepted = 0;
        var chat = Assert.IsType<AgentChat>(fixture.Runtime.Chat);
        chat.BeforeStreamingBatchCaptureAsync = () => Interlocked.Increment(ref captures) switch
        {
            1 => firstCut.Task,
            2 => secondCut.Task,
            _ => Task.CompletedTask,
        };
        chat.AfterStreamingUpdateAcceptedAsync = async () =>
        {
            var accepted = Interlocked.Increment(ref acceptedUpdates);
            if (accepted == 64)
            {
                firstCut.TrySetResult();
                await firstAdmitted.Task;
            }
            if (accepted == "native live before EOF ".Length + 512)
            {
                secondCut.TrySetResult();
                await secondAdmitted.Task;
            }
        };
        void Observe(object? sender, AgentSessionServerFrame frame)
        {
            var value = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame);
            if (value is DisplayHistoryChangedEvent change)
                canonicalFrames.Enqueue(new
                {
                    frame.Sequence,
                    frame.Type,
                    change.SnapshotId,
                    MatchesAttachment = change.AttachmentToken == fixture.Client.AttachmentToken,
                    BeforeVersion = change.Before?.Version,
                    AfterVersion = change.After?.Version,
                    StreamId = change.After?.StreamId,
                });
            else if (value is SessionSnapshotEvent { DisplayHistory: { } history })
                canonicalFrames.Enqueue(new
                {
                    frame.Sequence,
                    frame.Type,
                    history.Snapshot.SnapshotId,
                    SnapshotVersion = history.Snapshot.CanonicalCursor?.Version,
                    ResumeThroughVersion = history.ResumeThrough?.Version,
                });
            else canonicalFrames.Enqueue(new { frame.Sequence, frame.Type });
            while (canonicalFrames.Count > 128) canonicalFrames.TryDequeue(out _);
            if (value is StreamingDeltaEvent)
            {
                if (Interlocked.Increment(ref admittedDeltas) == 1) firstAdmitted.TrySetResult();
                else secondAdmitted.TrySetResult();
            }
        }
        fixture.Client.FrameReceived += Observe;
        async Task<T> WithInteractionLossAsync<T>(Guid commandId, int loss, Func<Task<T>> execute)
        {
            if (!recoverInteractions) return await execute();
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            AgentSessionInteractionRequest? unsent = null;
            wire.DropClientFrame = frame =>
            {
                if (loss is not (0 or 3) || frame.GetProperty("type").GetString() != "channel-recovery-control")
                    return false;
                var control = frame.GetProperty("payload").Deserialize<ChannelRecoveryControlRequest>()!;
                if (control.Request.GetProperty("type").GetString() !=
                    (loss == 0 ? "execute-agent-interaction" : "ack-agent-interaction")) return false;
                var request = control.Request.GetProperty("request").Deserialize<AgentSessionInteractionRequest>(
                    AgentSessionProtocolCodec.Options)!;
                if (AgentSessionProtocolCodec.DeserializeCommand(request.Command).CommandId != commandId ||
                    !lost.TrySetResult()) return false;
                unsent = request;
                return true;
            };
            wire.BeforeServerFrameAsync = (frame, cancellationToken) =>
            {
                if (loss is 0 or 3 || frame.GetProperty("type").GetString() != "channel-recovery-result")
                    return ValueTask.FromResult(true);
                var reply = frame.GetProperty("payload").Deserialize<ChannelRecoveryControlReply>()!;
                if (reply.Result is not { } raw || !raw.TryGetProperty("command-id", out _))
                    return ValueTask.FromResult(true);
                var page = raw.Deserialize<AgentSessionInteractionPage>(AgentSessionProtocolCodec.Options)!;
                return ValueTask.FromResult(page.CommandId != commandId ||
                    (loss == 1 ? page.Acknowledged : !page.Acknowledged) || !lost.TrySetResult());
            };
            var previousGeneration = fixture.Client.CanonicalAttachmentGeneration;
            var executions = fixture.Runtime.InteractionExecutions;
            var pending = execute();
            Task? reconnect = null;
            var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Runtime.AttachmentAdmissionBackpressureObserved = () => blocked.TrySetResult();
            try
            {
                await lost.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.False(pending.IsCompleted);
                Assert.Equal(1, fixture.Client.OwnedInteractionCount);
                output.WriteLine($"NATIVE INTERACTION loss={loss} reconnect-enter command={commandId}; " +
                    $"generation={fixture.Client.CanonicalAttachmentGeneration}; cursor={fixture.Client.LastAppliedCursor}");
                reconnect = fixture.ReconnectCarrierUnderPressureAsync(loss % 2 != 0);
                Assert.Same(reconnect, await Task.WhenAny(reconnect, blocked.Task));
                await reconnect;
                output.WriteLine($"NATIVE INTERACTION loss={loss} reconnect-completed command={commandId}; " +
                    $"generation={fixture.Client.CanonicalAttachmentGeneration}; cursor={fixture.Client.LastAppliedCursor}");
                var result = await pending.WaitAsync(TestContext.Current.CancellationToken);
                Assert.Equal(executions + 1, fixture.Runtime.InteractionExecutions);
                Assert.NotEqual(previousGeneration, fixture.Client.CanonicalAttachmentGeneration);
                var requests = wire.InteractionRequests.Where(value =>
                    AgentSessionProtocolCodec.DeserializeCommand(value.Request.Command).CommandId == commandId).ToArray();
                var original = loss == 0 ? unsent! :
                    Assert.Single(requests, value => value.Operation == "execute-agent-interaction").Request;
                var recovery = Assert.Single(requests, value => value.Operation == "reconcile-agent-interaction").Request;
                Assert.Equal(original.Command.GetRawText(), recovery.Command.GetRawText());
                Assert.Equal(AgentSessionProtocolCodec.SerializeOpen(original.Session).GetRawText(),
                    AgentSessionProtocolCodec.SerializeOpen(recovery.Session).GetRawText());
                Assert.Equal(previousGeneration, recovery.Session.AttachmentGenerationId);
                Assert.Equal(fixture.Client.CanonicalAttachmentGeneration, recovery.DeliverySession?.AttachmentGenerationId);
                Assert.Equal(0, fixture.Client.OwnedInteractionCount);
                return result;
            }
            catch
            {
                ObserveOwnership($"interaction-loss-{loss}/failed-before-cleanup");
                throw;
            }
            finally
            {
                fixture.Runtime.AttachmentAdmissionBackpressureObserved = null;
                wire.DropClientFrame = null;
                wire.BeforeServerFrameAsync = null;
                // The enclosing native exercise owns pressure release and final client drain.
                if (reconnect is not null)
                    _ = reconnect.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        async Task RecoverAsync(Func<Task> whileHeld)
        {
            var precedingBatches = wire.RecoveryBatches.Count;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var queryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var queryRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = 0;
            var queries = 0;
            var openedReads = 0;
            var openedQueries = 0;
            Guid replayRead = Guid.Empty;
            wire.WrapLease = (request, owner) =>
                request.GetProperty("type").GetString() == "retire-agent-canonical-control" &&
                request.GetProperty("request").Deserialize<CanonicalReplayRetirementRequest>(
                    AgentSessionProtocolCodec.Options)!.Identity.CommandId == replayRead &&
                Interlocked.Increment(ref queries) == 1
                    ? new GatedQueryRetirement(Assert.IsAssignableFrom<IRetirementResponseMessageChannelLease>(owner),
                        queryEntered, queryRelease) : owner;
            wire.WrapOpened = async (request, channel) =>
            {
                if (request.GetProperty("type").GetString() == "read-agent-canonical-changes" &&
                    Interlocked.Increment(ref openedReads) == 1)
                {
                    replayRead = request.GetProperty("request").Deserialize<CanonicalReplayControlRequest>(
                        AgentSessionProtocolCodec.Options)!.Identity.CommandId;
                    await entered.Task;
                    return new FailedControlChannel(channel, null);
                }
                if (request.GetProperty("type").GetString() == "retire-agent-canonical-control" &&
                    request.GetProperty("request").Deserialize<CanonicalReplayRetirementRequest>(
                        AgentSessionProtocolCodec.Options)!.Identity.CommandId == replayRead &&
                    Interlocked.Increment(ref openedQueries) == 1)
                {
                    await cancelled.Task;
                    wire.AbortControl(request.GetProperty(MessageChannelRecoveryTicket.RequestProperty)
                        .Deserialize<MessageChannelRecoveryTicket>()!);
                    throw new RecoverableChannelOpenException(new EndOfStreamException("Synthetic lost native query OPEN."), channel);
                }
                return channel;
            };
            fixture.Runtime.BeforeCanonicalControlReadAsync = async token =>
            {
                if (Interlocked.Increment(ref reads) != 1) return;
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await release.Task;
            };
            var before = Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied;
            try
            {
                await fixture.ReconnectWithChangesAsync(() => fixture.History.Replace(0,
                    new() { Role = ChatRole.User, Contents = [new TextContent("native corrected first")] }));
                await queryEntered.Task;
                await wire.RecoveryControlEntered.Task;
                Assert.Equal(1, fixture.Client.UnprovenCanonicalQueryCount);
                Assert.Equal(before, Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied);
                await whileHeld();
                queryRelease.TrySetResult();
                Assert.Equal(1, fixture.Client.UnprovenCanonicalQueryCount);
                release.TrySetResult();
                if (recoverInteractions)
                {
                    await fixture.Remote.DrainReconnectAsync();
                    Assert.True(fixture.Remote.IsConnected);
                }
                await fixture.Remote.DrainCanonicalRecoveryAsync();
                Assert.Equal(0, fixture.Client.UnprovenCanonicalQueryCount);
                if (!recoverInteractions) Assert.Equal(precedingBatches + 1, wire.RecoveryBatches.Count);
                else
                {
                    var batches = wire.RecoveryBatches.Skip(precedingBatches).ToArray();
                    Assert.InRange(batches.Length, 1, 5);
                    var immutable = JsonSerializer.Serialize(batches[0], AgentSessionProtocolCodec.Options);
                    Assert.All(batches, batch => Assert.Equal(immutable,
                        JsonSerializer.Serialize(batch, AgentSessionProtocolCodec.Options)));
                }
                Assert.Same(source, fixture.Source);
            }
            finally
            {
                queryRelease.TrySetResult();
                release.TrySetResult();
            }
        }
        Exception? exerciseFailure = null;
        try
        {
            await exercise(new(fixture.Remote, olderEntered.Task, () => olderPages.Writer.TryComplete(),
                RecoverAsync, () => fixture.History.ToArray(),
                () => wire.TransportWork, async text =>
                {
                    fixture.History.Replace(count - 3, new() { Role = ChatRole.User, Contents = [new TextContent(text)] });
                    await fixture.History.WaitForProjectionCapacityAsync();
                }, () => Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied,
                async (keepProducing, blocked, token) =>
                {
                    await Task.Yield();
                    var accepted = 0;
                    while (keepProducing())
                    {
                        token.ThrowIfCancellationRequested();
                        fixture.History.Replace(0, new()
                        {
                            Role = ChatRole.User,
                            Contents = [new TextContent($"native pressure {accepted:D4} " + new string('q', 8192))],
                        });
                        accepted++;
                        pressureAccepted = accepted;
                        var capacity = fixture.History.WaitForProjectionCapacityAsync();
                        var pending = fixture.Runtime.PendingPublications;
                        if (pending.Records >= 4096 || pending.Bytes >= 4 * 1024 * 1024)
                        {
                            Assert.False(capacity.IsCompleted);
                            blocked(accepted, pending.Records, pending.Bytes);
                        }
                        await capacity.WaitAsync(token);
                    }
                    return accepted;
                }, () => (fixture.Runtime.CapturedHistoryRows, fixture.Runtime.HistoryPositionVisits,
                    fixture.Runtime.SnapshotHistoryPositionVisits, pressureAccepted),
                observer => fixture.Remote.CanonicalRecoveryBackpressureObserved = observer,
                () => Assert.True(olderPages.Writer.TryWrite(true)),
                async () =>
                {
                    var userAdmitted = new TaskCompletionSource<AgentCanonicalHistoryCursor>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void ObserveTarget(object? sender, AgentSessionServerFrame frame)
                    {
                        if (AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is DisplayHistoryChangedEvent change &&
                            change.After is { } after &&
                            change.Rows.Any(row => row.Projection.GetRawText().Contains(CancellationTargetEcho.Marker, StringComparison.Ordinal)))
                            userAdmitted.TrySetResult(after);
                    }
                    fixture.Client.FrameReceived += ObserveTarget;
                    var queues = fixture.Remote.InputQueues;
                    try
                    {
                        var result = await queues.EnqueueAsync(new()
                        {
                            CommandId = Guid.NewGuid(), ExpectedRevision = queues.Snapshot.Revision,
                            TargetQueueId = queues.DefaultQueue.Snapshot.QueueId,
                            Messages = [new ChatMessage(ChatRole.User, CancellationTargetEcho.Marker)],
                        }, TestContext.Current.CancellationToken);
                        Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
                        await cancellationTarget!.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
                        var cursor = await userAdmitted.Task.WaitAsync(TestContext.Current.CancellationToken);
                        await source.WaitForAppliedCursorAsync(cursor, TestContext.Current.CancellationToken);
                        Assert.True(chat.IsBusy);
                        Assert.False(cancellationTarget.Cancelled.Task.IsCompleted);
                    }
                    finally { fixture.Client.FrameReceived -= ObserveTarget; }
                },
                async () =>
                {
                    var queues = fixture.Remote.InputQueues;
                    var createId = Guid.NewGuid();
                    var created = await WithInteractionLossAsync(createId, 0, () => queues.CreateQueueAsync(new()
                    {
                        CommandId = createId, ExpectedRevision = queues.Snapshot.Revision,
                        Configuration = new()
                        {
                            Name = "Native pressure held input", Immediacy = AgentInputQueueImmediacy.Held, Priority = 1,
                        },
                    }, TestContext.Current.CancellationToken));
                    Assert.Equal(AgentInputQueueCommandStatus.Applied, created.Status);
                    var held = Assert.Single(queues.Snapshot.Queues, queue => queue.Name == "Native pressure held input");
                    for (var index = 0; index < 5; index++)
                    {
                        var enqueueId = Guid.NewGuid();
                        Task<AgentInputQueueCommandResult> EnqueueAsync() => queues.EnqueueAsync(new()
                        {
                            CommandId = enqueueId, ExpectedRevision = queues.Snapshot.Revision,
                            TargetQueueId = held.QueueId,
                            Messages = [new ChatMessage(ChatRole.User, $"native held {index} " + new string('i', 8192))],
                        }, TestContext.Current.CancellationToken);
                        var result = index < 2
                            ? await WithInteractionLossAsync(enqueueId, index + 1, EnqueueAsync)
                            : await EnqueueAsync();
                        Assert.Equal(AgentInputQueueCommandStatus.Applied, result.Status);
                        Assert.Equal(result.Revision, queues.Snapshot.Revision);
                        Assert.Equal(fixture.Runtime.Chat.InputQueues.Snapshot.Revision, queues.Snapshot.Revision);
                    }
                    var retained = Assert.Single(queues.Snapshot.Queues, queue => queue.QueueId == held.QueueId);
                    Assert.Equal(5, retained.Items.Length);
                    for (var index = 0; index < retained.Items.Length; index++)
                        Assert.Equal($"native held {index} " + new string('i', 8192), Assert.Single(retained.Items[index].Messages).Text);
                    var interruptId = Guid.NewGuid();
                    await WithInteractionLossAsync(interruptId, 3, async () =>
                    {
                        await fixture.Client.InterruptAsync(interruptId, TestContext.Current.CancellationToken);
                        return true;
                    });
                    await cancellationTarget!.Cancelled.Task.WaitAsync(TestContext.Current.CancellationToken);
                    Assert.False(cancellationTarget.Release.Task.IsCompleted);
                },
                () => cancellationTarget!.Release.TrySetResult(),
                () => new Dictionary<string, JsonElement>
                {
                    ["server-publications"] = JsonSerializer.SerializeToElement(fixture.Runtime.PublicationOwnership),
                    ["server-publication-transaction-allowance"] = JsonSerializer.SerializeToElement(new
                    {
                        fixture.Runtime.PublicationTransactionAllowance.Records,
                        fixture.Runtime.PublicationTransactionAllowance.CostBytes,
                    }),
                    ["server-MAIN"] = JsonSerializer.SerializeToElement(fixture.Runtime.MainDeliveryOwnership),
                    ["server-replay"] = JsonSerializer.SerializeToElement(fixture.Runtime.Replay.Ownership),
                    ["client-receive"] = JsonSerializer.SerializeToElement(fixture.Client.MainReceiveOwnership),
                    ["client-admission"] = JsonSerializer.SerializeToElement(fixture.Remote.FrameOwnership),
                    ["client-envelope-allowance"] = JsonSerializer.SerializeToElement(fixture.Remote.LargestFrameEnvelopeBytes),
                    ["client-recovery"] = JsonSerializer.SerializeToElement(fixture.Remote.RecoveryOwnership),
                    ["client-read-results"] = JsonSerializer.SerializeToElement(fixture.Client.ReadResultOwnership),
                    ["client-commands"] = JsonSerializer.SerializeToElement(fixture.Client.InteractionCommandOwnership),
                    ["server-prepared-normal"] = JsonSerializer.SerializeToElement(fixture.Runtime.Interactions.PreparedOwnership[0]),
                    ["server-prepared-interrupt"] = JsonSerializer.SerializeToElement(fixture.Runtime.Interactions.PreparedOwnership[1]),
                    ["client-body-normal"] = JsonSerializer.SerializeToElement(fixture.Client.InteractionBodyOwnership[0]),
                    ["client-body-interrupt"] = JsonSerializer.SerializeToElement(fixture.Client.InteractionBodyOwnership[1]),
                }, ObserveOwnership, async () =>
                {
                    await fixture.Runtime.DrainPublicationsAsync();
                    await fixture.Runtime.WrittenPublicationsReleased;
                    await fixture.Remote.DrainAdmittedFramesAsync();
                    await fixture.Remote.DrainCanonicalRecoveryAsync();
                    await fixture.Client.DrainAdmittedMainReceivesAsync();
                }, fixture.Client.StopCanonicalRecoveryCarrierWaits));
            Assert.Equal(2, admittedDeltas);
            Assert.Equal("native live before EOF ".Length + 512, acceptedUpdates);
            Assert.Contains(wire.DisplayReadRequests, request => request.Operation == DisplayHistoryOperation.Page);
            Assert.Contains(wire.DisplayReadRequests, request => request.Operation == DisplayHistoryOperation.Tool);
            Assert.Empty(fixture.Client.FaultObservations
                .Where(fault => fault.Boundary == "client-pump/admission" &&
                    fault.Error is RemoteAgentProtocolException)
                .Select(fault => new
                {
                    fault.Error.Message,
                    FrameSequence = fault.Frame?.Frame?.Sequence,
                    PrecedingCursor = fault.Frame?.PrecedingCursor,
                    ResetCursor = fault.Frame?.Frame?.ReplayResetCursor,
                }));
        }
        catch (Exception error) { exerciseFailure = error; }
        finally
        {
            olderPages.Writer.TryComplete();
            cancellationTarget!.Release.TrySetResult();
            firstCut.TrySetResult();
            secondCut.TrySetResult();
            firstAdmitted.TrySetResult();
            secondAdmitted.TrySetResult();
            chat.BeforeStreamingBatchCaptureAsync = null;
            chat.AfterStreamingUpdateAcceptedAsync = null;
            fixture.Client.FrameReceived -= Observe;
        }
        List<Exception> failures = exerciseFailure is null ? [] : [exerciseFailure];
        try { await fixture.DisposeAsync(); }
        catch (Exception cleanup) { failures.Add(cleanup); }
        ObserveOwnership("actual-fixture-retired");
        try { await wire.DisposeAsync(); }
        catch (Exception cleanup) { failures.Add(cleanup); }
        if (failures.Count > 1)
            throw new AggregateException("Native production exercise, fixture or wire retirement failed.", failures);
        if (failures.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures[0]);
    }

    private sealed class CancellationTargetEcho(IChatClient inner) : DelegatingChatClient(inner)
    {
        internal const string Marker = "native separately gated active cancellation target";
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var captured = messages.ToArray();
            if (captured.Any(message => message.Role == ChatRole.User && message.Text == Marker))
            {
                using var observed = cancellationToken.Register(() => this.Cancelled.TrySetResult());
                this.Started.TrySetResult();
                // This separately gated provider invocation makes actual cancellation observable;
                // its cleanup gate is not claimed to be natural-provider pressure parity.
                await this.Release.Task;
                cancellationToken.ThrowIfCancellationRequested();
            }
            await foreach (var update in base.GetStreamingResponseAsync(captured, options, cancellationToken))
                yield return update;
        }
    }
}
