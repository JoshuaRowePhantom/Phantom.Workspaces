using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    public sealed record NativeToolBodySnapshotScenario(
        RemoteAgentChat Remote, FunctionCallContent Call, FunctionResultContent Result,
        Func<Task<long>> PublishCutAsync, Func<(long Captures, long Bodies)> Ownership,
        Func<(long Main, long Replay)> SourceEncoding,
        Func<bool, Task<AIContent[]>> ChangeBodiesAsync,
        Func<Task> PromoteAsync,
        Func<Task<AIContent[]>> ReadOriginalBodiesAsync,
        Func<(long Frames, long Bytes)> TransportWork,
        Func<string> ReadCompleteCanonicalReplay,
        Func<Task> PublishUnchangedBodyChangesAsync,
        Func<long> RunningCaptureEstimate,
        Func<Task> DrainBodyRetirementsAsync,
        Func<Task> BodyPressureAsync,
        Func<AgentDisplayToolPayloadReference, Task<bool>> RetireReferenceAsync,
        Func<Task> PromotePrefixAsync,
        Func<bool, Task<AIContent[]>> AppendHistoryAsync,
        Func<IDisposable> RetainRecoverySubset,
        Func<bool, Task> ReconnectAsync,
        Func<int> RecoveryReferenceOwners)
    {
        public required Func<Task<NativeToolBodyPeer>> AttachPeerAsync { get; init; }
        public required Func<Task<(AIContent[] Contents, long MainBodyBytes, long WireBodyBytes)>> MeasureClosedUpdateAsync { get; init; }
        public required Func<(long MainBodyBytes, long WireBodyBytes)> MeasureInitialActiveBodies { get; init; }
        public required Func<(long MainBodyBytes, long WireBodyBytes)> MeasureStartedBodies { get; init; }
        public required Func<bool, Task<(AIContent[] Contents, long MainBodyBytes, long WireBodyBytes)>> MeasureChangedBodiesAsync { get; init; }
        public required Func<NativeToolBodyReadGates> HoldNextOriginalRead { get; init; }
        public required Func<Task> RestartRuntimeAsync { get; init; }
        public required Func<Task<(int Index, AIContent[] Contents)>> ExerciseReplacementProducerAsync { get; init; }
        public required Func<int, Task<(AIContent Content, long MainBodyBytes, long WireBodyBytes)>> MeasureOwnedCorrectionAsync { get; init; }
        public required Func<AIContent[]> ReadProducerContents { get; init; }
        public required Func<int, int, Task> ReorderCanonicalAsync { get; init; }
        public required Func<(long Capture, long SerializedCharacters)> CanonicalSourceWork { get; init; }
        public required Func<int, int, bool, Task<AIContent>> ReplaceHistoricalContentAsync { get; init; }
        public required Func<(long SourceVisits, long LeaseCapture, long ContentCharacters, long ReferencedParts,
            long ReferencedProjectionCharacters)> GenericHistoryWork { get; init; }
        public required Func<Task<NativeCanonicalFrozenHistory>> CaptureFrozenCanonicalAsync { get; init; }
        public required Task RestartRetirementEntered { get; init; }
        public required Func<Task> AssertRetiredContentReadRefusedAsync { get; init; }
    }

    public sealed record NativeToolBodyPeer(RemoteAgentChat Remote, Func<Task> RefreshAsync,
        Func<bool, Task> ReconnectAsync, Func<Task> DrainReferencesAsync, Func<Task> RetireAsync) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(this.RetireAsync());
    }

    public sealed record NativeToolBodyReadGates(Task ReadEntered, Task ControlEntered,
        Action ReleaseRead, Action ReleaseControl);

    public sealed record NativeCanonicalFrozenHistory(IAgentDisplayHistoryStore Store,
        AgentDisplayHistorySnapshot Snapshot, Func<ValueTask> Retirement) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => this.Retirement();
    }

    public static async Task WithNativeToolBodySnapshotAsync(
        bool reverse, int size, Func<NativeToolBodySnapshotScenario, Task> exercise,
        bool holdPreviousOwnerPublication = false, bool captureGuiAdmissionAtRetirement = false,
        bool normalInitial = false, int? ordinaryCount = null, bool retainOriginalBodies = true,
        bool diagnostics = false, int toolCount = 1, bool immutableBodies = false)
    {
        diagnostics |= captureGuiAdmissionAtRetirement;
        var diagnostic = TestContext.Current.TestOutputHelper!;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        await using var wire = await CanonicalRecoveryWire.CreateAsync(message =>
        {
            if (diagnostics) diagnostic.WriteLine($"[{elapsed.Elapsed.TotalMilliseconds:F0}ms] {message}");
        });
        wire.UseReverse = reverse;
        var initialWire = new System.Collections.Concurrent.ConcurrentQueue<JsonElement>();
        if (normalInitial)
            wire.AfterServerFrame = outer => ObserveLiveFrame(outer, initialWire);
        var call = new FunctionCallContent("actual-running-call", "synthetic",
            new Dictionary<string, object?> { ["complete"] = new string('b', size) });
        if (immutableBodies)
            call.Arguments = System.Collections.Immutable.ImmutableDictionary<string, object?>.Empty
                .Add("complete", new string('b', size));
        var result = new FunctionResultContent("actual-running-call",
            JsonSerializer.SerializeToElement(new { complete = new string('r', size) }));
        var running = new AgentChatRunningItem { AssistantRunId = "actual-body-cut" };
        ArgumentOutOfRangeException.ThrowIfLessThan(toolCount, 1);
        var initialContents = new List<AIContent> { call, result };
        for (var index = 1; index < toolCount; index++)
        {
            var id = $"actual-running-call-{index:D4}";
            initialContents.Add(new FunctionCallContent(id, "synthetic",
                immutableBodies
                    ? System.Collections.Immutable.ImmutableDictionary<string, object?>.Empty.Add("complete", new string('b', size))
                    : new Dictionary<string, object?> { ["complete"] = new string('b', size) }));
            initialContents.Add(new FunctionResultContent(id,
                JsonSerializer.SerializeToElement(new { complete = new string('r', size) })));
        }
        running.Items.Add(new() { Role = ChatRole.Assistant, Contents = initialContents });
        var ordinaryMessages = ordinaryCount is { } count
            ? Enumerable.Range(0, count).Select(index => new ChatMessage(ChatRole.User, $"complete ordinary row {index:D4}")).ToArray()
            : null;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, ordinaryMessages, normalProductionRequests: true,
            prepareRuntime: normalInitial ? async runtime =>
            {
                var producer = Assert.IsType<AgentChat>(runtime.Chat);
                await producer.History.WaitForProjectionCapacityAsync();
                using (AgentChatProjectionBatch.Begin()) producer.RunningItems.Add(running);
                await producer.History.WaitForProjectionCapacityAsync();
            } : null);
        wire.AfterServerFrame = null;
        static void ObserveLiveFrame(JsonElement outer, System.Collections.Concurrent.ConcurrentQueue<JsonElement> received)
        {
            if (outer.GetProperty("type").GetString() == "channel-message" &&
                outer.GetProperty("payload").TryGetProperty("live-tool-bodies", out var bodies) &&
                bodies.GetArrayLength() > 0)
                received.Enqueue(outer.GetProperty("payload").Clone());
        }
        static long ContentBytes(JsonElement encodedFrame) => encodedFrame.GetProperty("live-tool-bodies")
            .EnumerateArray().Sum(body => (long)System.Text.Encoding.UTF8.GetByteCount(body.GetProperty("content").GetRawText()));

        void VerifyBodies(RemoteLiveToolBody[] deliveries, IReadOnlyList<AIContent> contents, int firstIndex = 0)
        {
            Assert.Equal(contents.Count, deliveries.Length);
            var projected = Assert.Single(Assert.Single(fixture.Remote.RunningItems).Items).Contents;
            for (var index = 0; index < contents.Count; index++)
            {
                var contentIndex = firstIndex + index;
                var available = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(projected[contentIndex]));
                var delivery = Assert.Single(deliveries, item => item.Reference == available.Reference);
                Assert.Equal(AgentDisplayHistorySerialization.LazyPayloadReference(projected[contentIndex]), delivery.Reference);
                Assert.Equal(contentIndex, delivery.Reference.ContentIndex);
                Assert.Equal(available.Version, delivery.CaptureVersion);
                Assert.True(delivery.CaptureVersion > 0);
                Assert.Equal(JsonSerializer.Serialize(contents[index], AIJsonUtilities.DefaultOptions),
                    JsonSerializer.Serialize(delivery.Content.Deserialize<AIContent>(AIJsonUtilities.DefaultOptions),
                        AIJsonUtilities.DefaultOptions));
            }
        }

        (long MainBodyBytes, long WireBodyBytes) MeasureInitialActiveBodies()
        {
            Assert.True(normalInitial);
            Assert.True(fixture.Client.HasToolBodyGrant);
            var received = Assert.Single(initialWire);
            var snapshot = AgentSessionProtocolCodec.DeserializeFrame(received);
            Assert.IsType<SessionSnapshotEvent>(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(snapshot));
            VerifyBodies(Assert.IsType<RemoteLiveToolBody[]>(snapshot.LiveToolBodies), initialContents);
            return (ContentBytes(AgentSessionProtocolCodec.SerializeFrame(snapshot)), ContentBytes(received));
        }
        AgentChat CurrentChat() => Assert.IsType<AgentChat>(fixture.CurrentRuntime().Chat);
        AgentChat CurrentRunningChat()
        {
            var producer = CurrentChat();
            Assert.Contains(running, producer.RunningItems);
            return producer;
        }
        var chat = CurrentChat();
        var started = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedWire = new System.Collections.Concurrent.ConcurrentQueue<JsonElement>();
        void ObserveStart(object? sender, AgentSessionServerFrame frame)
        {
            if (AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is StreamingStartedEvent)
                started.TrySetResult(frame);
        }
        if (!normalInitial)
        {
            fixture.Client.FrameReceived += ObserveStart;
            wire.AfterServerFrame = outer => ObserveLiveFrame(outer, startedWire);
            try
            {
                await chat.History.WaitForProjectionCapacityAsync().WaitAsync(TestContext.Current.CancellationToken);
                using (AgentChatProjectionBatch.Begin()) chat.RunningItems.Add(running);
                await started.Task.WaitAsync(TestContext.Current.CancellationToken);
                await fixture.Remote.DrainAdmittedFramesAsync();
            }
            finally
            {
                fixture.Client.FrameReceived -= ObserveStart;
                wire.AfterServerFrame = null;
            }
        }
        (long MainBodyBytes, long WireBodyBytes) MeasureStartedBodies()
        {
            Assert.True(started.Task.IsCompletedSuccessfully);
            var frame = started.Task.GetAwaiter().GetResult();
            var wireFrame = Assert.Single(startedWire);
            var decoded = AgentSessionProtocolCodec.DeserializeFrame(wireFrame);
            Assert.Equal(frame.Sequence, decoded.Sequence);
            Assert.Equal(frame.CorrelationId, decoded.CorrelationId);
            VerifyBodies(Assert.IsType<RemoteLiveToolBody[]>(decoded.LiveToolBodies), [call, result]);
            return (ContentBytes(AgentSessionProtocolCodec.SerializeFrame(frame)), ContentBytes(wireFrame));
        }
        var source = Assert.IsType<AgentChatPresentationSource>(chat.GetService(typeof(IAgentChatPresentationSource)));
        var restartRetirementEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime.RestartPresentationRetirementObserved = () => restartRetirementEntered.TrySetResult();
        var bodyPressure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime.ToolBodyVersionAdmissionBackpressureObserved = () => bodyPressure.TrySetResult();
        async Task<long> PublishAsync()
        {
            var runtime = fixture.CurrentRuntime();
            Assert.Same(runtime.Chat, CurrentRunningChat());
            if (normalInitial)
            {
                Assert.True(fixture.Client.HasToolBodyGrant);
                Assert.Equal(0, runtime.CompleteSnapshotRunningRows);
                Assert.All(Assert.Single(fixture.Remote.RunningItems).Items.SelectMany(item => item.Contents),
                    content => Assert.NotNull(AgentDisplayHistorySerialization.LazyPayloadReference(content)));
                return runtime.GlobalSnapshotSerializedUtf8Bytes;
            }
            var received = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe(object? sender, AgentSessionServerFrame frame)
            {
                if (AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is SessionSnapshotEvent { ToolBodies: not null })
                    received.TrySetResult(frame);
            }
            fixture.Client.FrameReceived += Observe;
            try
            {
                if (holdPreviousOwnerPublication)
                {
                    await CurrentChat().History.WaitForProjectionCapacityAsync().WaitAsync(TestContext.Current.CancellationToken);
                    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var release = new ManualResetEventSlim();
                    runtime.BeforePublicationSerialization = _ =>
                    {
                        runtime.BeforePublicationSerialization = null;
                        entered.TrySetResult();
                        release.Wait(TestContext.Current.CancellationToken);
                    };
                    runtime.ToolBodySnapshotAdmissionBackpressureObserved = () => blocked.TrySetResult();
                    try
                    {
                        using (AgentChatProjectionBatch.Begin())
                            running.Items[0] = running.Items[0] with { Timestamp = DateTimeOffset.UtcNow };
                        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
                        var pending = runtime.PublishToolBodySnapshotAsync(fixture.Client.AttachmentToken!,
                            TestContext.Current.CancellationToken);
                        await blocked.Task.WaitAsync(TestContext.Current.CancellationToken);
                        Assert.False(pending.IsCompleted);
                        release.Set();
                        await pending;
                    }
                    finally
                    {
                        release.Set();
                        runtime.BeforePublicationSerialization = null;
                        runtime.ToolBodySnapshotAdmissionBackpressureObserved = null;
                    }
                }
                else await runtime.PublishToolBodySnapshotAsync(fixture.Client.AttachmentToken!,
                    TestContext.Current.CancellationToken);
                var frame = await received.Task.WaitAsync(TestContext.Current.CancellationToken);
                await fixture.Remote.DrainAdmittedFramesAsync();
                var encoded = AgentSessionProtocolCodec.SerializeFrame(frame with { LiveToolBodies = null }).GetRawText();
                Assert.DoesNotContain(new string('b', size), encoded, StringComparison.Ordinal);
                Assert.DoesNotContain(new string('r', size), encoded, StringComparison.Ordinal);
                if (frame.LiveToolBodies is { Length: > 0 } liveBodies)
                {
                    Assert.Equal(2, liveBodies.Length);
                    foreach (var expected in new AIContent[] { call, result })
                        Assert.Contains(liveBodies, body =>
                            JsonSerializer.Serialize(expected, AIJsonUtilities.DefaultOptions) ==
                            JsonSerializer.Serialize(body.Content.Deserialize<AIContent>(AIJsonUtilities.DefaultOptions),
                                AIJsonUtilities.DefaultOptions));
                }
                var projected = Assert.Single(fixture.Remote.RunningItems);
                Assert.Equal(running.PresentationOwnerId, projected.PresentationOwnerId);
                Assert.Equal(JsonSerializer.Serialize(running.OwnedItems.CaptureTokens()),
                    JsonSerializer.Serialize(projected.OwnedItems.CaptureTokens()));
                var metadata = Assert.Single(projected.Items).Contents;
                Assert.All(metadata, content => Assert.NotNull(AgentDisplayHistorySerialization.LazyPayloadReference(content)));
                Assert.Null(Assert.IsType<FunctionCallContent>(metadata[0]).Arguments);
                Assert.Null(Assert.IsType<FunctionResultContent>(metadata[1]).Result);
                return System.Text.Encoding.UTF8.GetByteCount(encoded);
            }
            finally { fixture.Client.FrameReceived -= Observe; }
        }
        var originalReferences = normalInitial
            ? Assert.Single(Assert.Single(fixture.Remote.RunningItems).Items).Contents.Select(content =>
                Assert.IsType<AgentDisplayToolPayloadReference>(
                    AgentDisplayHistorySerialization.LazyPayloadReference(content))).ToArray()
            : [];
        var originalBodyBinding = normalInitial
            ? (await fixture.Runtime.OpenToolBodyOriginAsync(fixture.Client.AttachmentToken!,
                TestContext.Current.CancellationToken)).Binding : null;
        await using var frozenBodies = normalInitial && retainOriginalBodies
            ? fixture.Client.ToolBodies.RetainToolBodyOwner(referencesOnly: true) : null;
        using var frozenCall = frozenBodies?.RetainReference(originalReferences[0]);
        using var frozenResult = frozenBodies?.RetainReference(originalReferences[1]);
        List<RemoteAgentChat> viewers = [fixture.Remote];
        async Task ObserveMutationAsync(Action mutate, Func<AgentSessionServerEvent, bool> matches)
        {
            var producer = CurrentChat();
            var receipts = viewers.Select(viewer =>
            {
                var received = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Observe(object? sender, AgentSessionServerFrame frame)
                {
                    if (matches(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)))
                        received.TrySetResult(frame);
                }
                viewer.RestartClient.FrameReceived += Observe;
                return (Viewer: viewer, Received: received.Task, Handler: (EventHandler<AgentSessionServerFrame>)Observe);
            }).ToArray();
            try
            {
                await producer.History.WaitForProjectionCapacityAsync().WaitAsync(TestContext.Current.CancellationToken);
                using (AgentChatProjectionBatch.Begin())
                {
                    Assert.Same(producer, CurrentChat());
                    mutate();
                }
                var frames = await Task.WhenAll(receipts.Select(receipt => receipt.Received))
                    .WaitAsync(TestContext.Current.CancellationToken);
                Assert.All(frames, frame =>
                {
                    Assert.Equal(frames[0].Sequence, frame.Sequence);
                    Assert.Equal(frames[0].RuntimeEpoch, frame.RuntimeEpoch);
                });
                foreach (var receipt in receipts) await receipt.Viewer.DrainAdmittedFramesAsync();
            }
            finally
            {
                foreach (var receipt in receipts) receipt.Viewer.RestartClient.FrameReceived -= receipt.Handler;
            }
        }
        var bodyVersion = 0;
        AgentChatHistoryItem? historicalOwner = null;
        async Task<AIContent> ReplaceHistoricalContentAsync(int rowIndex, int contentIndex, bool mutateSameDictionary)
        {
            var producer = CurrentChat();
            historicalOwner ??= running.Items[0];
            Assert.Same(historicalOwner, producer.History[rowIndex]);
            var contents = historicalOwner.Contents.ToArray();
            var target = Assert.IsType<FunctionCallContent>(contents[contentIndex]);
            var body = $"historical-{++bodyVersion}:" + new string(mutateSameDictionary ? 'd' : 'c', size);
            if (mutateSameDictionary) Assert.IsType<Dictionary<string, object?>>(target.Arguments)["complete"] = body;
            else target.Arguments = new Dictionary<string, object?> { ["complete"] = body };
            var canonical = Assert.IsType<AgentChatPresentationSource>(producer.PresentationSource);
            var occurrence = canonical.CaptureOccurrences()[rowIndex];
            await ObserveMutationAsync(() =>
            {
                Assert.Same(target, historicalOwner.Contents[contentIndex]);
                producer.History.Replace(rowIndex, historicalOwner with { Contents = contents });
                historicalOwner = producer.History[rowIndex];
            }, value => value is DisplayHistoryChangedEvent
                { Action: System.Collections.Specialized.NotifyCollectionChangedAction.Replace });
            var after = canonical.CaptureOccurrences()[rowIndex];
            Assert.Equal(occurrence.Occurrence, after.Occurrence);
            Assert.Equal(occurrence.Revision + 1, after.Revision);
            for (var index = 0; index < contents.Length; index++)
                Assert.Same(contents[index], historicalOwner.Contents[index]);
            return target;
        }
        async Task<AIContent> CorrectOwnedContentAsync(int index)
        {
            _ = CurrentRunningChat();
            var previous = running.Items[0].Contents[index];
            var version = ++bodyVersion;
            AIContent replacement = previous switch
            {
                FunctionCallContent value => new FunctionCallContent(value.CallId, value.Name,
                    new Dictionary<string, object?> { ["complete"] = $"version-{version}:" + new string('c', size) }),
                FunctionResultContent value => new FunctionResultContent(value.CallId,
                    JsonSerializer.SerializeToElement(new { complete = $"version-{version}:" + new string('s', size) })),
                _ => throw new ArgumentException("The correction requires an actual tool content occurrence.", nameof(index)),
            };
            var before = running.Items[0].Contents.ToArray();
            await ObserveMutationAsync(() =>
            {
                var tokens = running.OwnedItems.CaptureTokens()[0];
                var revision = running.OwnedItems.Revision;
                Assert.True(running.OwnedItems.ApplyDeltas(new(revision, revision + 1,
                    [new(tokens.Message, RunningMessageChangeKind.Replace, 0, 0, null,
                        [new(tokens.Contents[index], RunningContentChangeKind.Replace, index, replacement)],
                        IsContentDelta: true)])));
                for (var content = 0; content < before.Length; content++)
                    Assert.Same(content == index ? replacement : before[content], running.Items[0].Contents[content]);
            }, value => value is StreamingDeltaEvent delta &&
                delta.RunId == running.PresentationOwnerId.ToString("N"));
            return replacement;
        }
        async Task<AIContent[]> ChangeAsync(bool ownedDelta)
        {
            _ = CurrentRunningChat();
            var version = ++bodyVersion;
            var replacementCall = new FunctionCallContent(call.CallId, call.Name,
                new Dictionary<string, object?> { ["complete"] = $"version-{version}:" + new string('c', size) });
            var replacementResult = new FunctionResultContent(call.CallId,
                JsonSerializer.SerializeToElement(new { complete = $"version-{version}:" + new string('s', size) }));
            await ObserveMutationAsync(() =>
            {
                if (!ownedDelta)
                {
                    running.Items[0] = running.Items[0] with { Contents = [replacementCall, replacementResult] };
                    return;
                }
                var tokens = running.OwnedItems.CaptureTokens()[0];
                var revision = running.OwnedItems.Revision;
                Assert.True(running.OwnedItems.ApplyDeltas(new(revision, revision + 1,
                    [new(tokens.Message, RunningMessageChangeKind.Replace, 0, 0, null,
                        [new(tokens.Contents[0], RunningContentChangeKind.Replace, 0, replacementCall),
                            new(tokens.Contents[1], RunningContentChangeKind.Replace, 1, replacementResult)],
                        IsContentDelta: true)])));
            }, value => ownedDelta
                ? value is StreamingDeltaEvent delta && delta.RunId == running.PresentationOwnerId.ToString("N")
                : value is StreamingUpdatedEvent update && update.RunId == running.PresentationOwnerId.ToString("N"));
            return [replacementCall, replacementResult];
        }
        async Task<(AIContent Content, long MainBodyBytes, long WireBodyBytes)> MeasureOwnedCorrectionAsync(int index)
        {
            var before = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(
                Assert.Single(Assert.Single(fixture.Remote.RunningItems).Items).Contents[index]));
            var (contents, mainBytes, wireBytes) = await MeasureLiveUpdateAsync(
                async () => [await CorrectOwnedContentAsync(index)], "streaming-delta", index);
            var after = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(
                Assert.Single(Assert.Single(fixture.Remote.RunningItems).Items).Contents[index]));
            Assert.NotEqual(before.Reference, after.Reference);
            Assert.True(after.Version > before.Version);
            Assert.True(mainBytes > 0);
            Assert.True(wireBytes > 0);
            return (Assert.Single(contents), mainBytes, wireBytes);
        }

        async Task<(AIContent[] Contents, long MainBodyBytes, long WireBodyBytes)> MeasureLiveUpdateAsync(
            Func<Task<AIContent[]>> change, string frameType, int firstIndex = 0)
        {
            Assert.Single(viewers);
            Assert.True(fixture.Client.HasToolBodyGrant);
            var observed = new System.Collections.Concurrent.ConcurrentQueue<JsonElement>();
            var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.Null(wire.AfterServerFrame);
            wire.AfterServerFrame = outer =>
            {
                ObserveLiveFrame(outer, observed);
                if (!observed.IsEmpty) written.TrySetResult();
            };
            var client = fixture.Remote.RestartClient;
            var received = new System.Collections.Concurrent.ConcurrentQueue<AgentSessionServerFrame>();
            void Observe(object? sender, AgentSessionServerFrame frame)
            {
                if (frame.LiveToolBodies is { Length: > 0 }) received.Enqueue(frame);
            }
            client.FrameReceived += Observe;
            try
            {
                var contents = await change();
                await written.Task.WaitAsync(TestContext.Current.CancellationToken);
                var wireFrame = Assert.Single(observed);
                var frame = Assert.Single(received);
                Assert.Equal(frameType, frame.Type);
                var decodedWire = AgentSessionProtocolCodec.DeserializeFrame(wireFrame);
                Assert.Equal(frameType, decodedWire.Type);
                Assert.Equal(frame.RuntimeEpoch, decodedWire.RuntimeEpoch);
                Assert.Equal(frame.Sequence, decodedWire.Sequence);
                Assert.Equal(frame.CorrelationId, decodedWire.CorrelationId);
                var deliveries = Assert.IsType<RemoteLiveToolBody[]>(decodedWire.LiveToolBodies);
                VerifyBodies(deliveries, contents, firstIndex);
                Assert.Equal(deliveries.Length, frame.LiveToolBodies!.Length);
                foreach (var delivery in deliveries)
                {
                    var admitted = Assert.Single(frame.LiveToolBodies!, item => item.Reference == delivery.Reference);
                    Assert.Equal(delivery.CaptureVersion, admitted.CaptureVersion);
                    Assert.Equal(delivery.Content.GetRawText(), admitted.Content.GetRawText());
                }
                return (contents, ContentBytes(AgentSessionProtocolCodec.SerializeFrame(frame)), ContentBytes(wireFrame));
            }
            finally
            {
                client.FrameReceived -= Observe;
                wire.AfterServerFrame = null;
            }
        }

        Task PromoteAsync() => ObserveMutationAsync(() => CurrentRunningChat().CompleteRunningItem(running),
            value => value is StreamingCompletedEvent completed && completed.RunId == running.PresentationOwnerId.ToString("N"));
        Task PromotePrefixAsync() => ObserveMutationAsync(() => CurrentRunningChat().PromoteItemsToHistory(running, [running.Items[0]]),
            value => value is HistoryAppendedEvent { Promotion: not null });
        async Task<AIContent[]> AppendHistoryAsync(bool transient)
        {
            AIContent[] contents =
            [
                new FunctionCallContent(call.CallId, call.Name,
                    new Dictionary<string, object?> { ["complete"] = new string('h', size) }),
                new FunctionResultContent(call.CallId,
                    JsonSerializer.SerializeToElement(new { complete = new string('i', size) })),
            ];
            await ObserveMutationAsync(() => CurrentChat().History.Add(new()
                { Role = ChatRole.Assistant, Contents = contents, IsTransient = transient }),
                value => value is HistoryAppendedEvent { Promotion: null });
            Assert.Equal(transient, CurrentChat().History.Last().IsTransient);
            return contents;
        }
        async Task PublishUnchangedAsync()
        {
            _ = CurrentRunningChat();
            bool Matches(AgentSessionServerEvent value)
                => value is StreamingUpdatedEvent update && update.RunId == running.PresentationOwnerId.ToString("N");
            await ObserveMutationAsync(() => running.Items[0] = running.Items[0] with
                { Timestamp = DateTimeOffset.UnixEpoch }, Matches);
            await ObserveMutationAsync(() => running.Items.Add(new()
                { Role = ChatRole.Assistant, Contents = [new TextContent("complete ordinary live narration")] }), Matches);
            await ObserveMutationAsync(() => running.Items.Move(0, 1), Matches);
        }
        async Task<AIContent[]> ReadOriginalAsync()
        {
            Assert.Equal(2, originalReferences.Length);
            var bodies = Assert.IsAssignableFrom<IAgentToolBodySource>(
                fixture.Remote.GetService(typeof(IAgentChatPresentationSource)));
            await using var owner = bodies.RetainToolBodyOwner();
            var contents = new AIContent[originalReferences.Length];
            for (var index = 0; index < contents.Length; index++)
                contents[index] = await owner.ReadAsync(originalReferences[index], TestContext.Current.CancellationToken);
            return contents;
        }
        var production = Assert.IsType<ProductionRecoveryFixture>(fixture.Owner);
        async Task<(int Index, AIContent[] Contents)> ExerciseReplacementProducerAsync()
        {
            var replacement = fixture.CurrentRuntime();
            Assert.NotSame(fixture.Runtime, replacement);
            var producer = CurrentChat();
            Assert.Same(replacement.Chat, producer);
            Assert.Equal(replacement.Epoch, fixture.Remote.RestartClient.RestartIdentity!.RuntimeEpoch);
            var contents = await AppendHistoryAsync(transient: true);
            var index = producer.History.Count - 1;
            var transient = producer.History[index];
            var canonical = Assert.IsType<AgentChatPresentationSource>(
                producer.GetService(typeof(IAgentChatPresentationSource)));
            var before = canonical.CaptureOccurrences()[index];
            await ObserveMutationAsync(() =>
            {
                Assert.Same(transient, producer.History[index]);
                producer.History.Replace(index, transient with { IsTransient = false });
            }, value => value is DisplayHistoryChangedEvent
                { Action: System.Collections.Specialized.NotifyCollectionChangedAction.Replace });
            var repaired = canonical.CaptureOccurrences()[index];
            Assert.Equal(before.Occurrence, repaired.Occurrence);
            Assert.True(repaired.Revision > before.Revision);
            Assert.False(producer.History[index].IsTransient);
            Assert.Equal(JsonSerializer.Serialize(contents, AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(producer.History[index].Contents, AIJsonUtilities.DefaultOptions));

            var completed = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            void ObserveCompletion(object? sender, AgentSessionServerFrame frame)
            {
                if (AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is StreamingCompletedEvent)
                    completed.TrySetResult(frame);
            }
            fixture.Client.FrameReceived += ObserveCompletion;
            try
            {
                var queues = fixture.Remote.InputQueues;
                var queued = await queues.EnqueueAsync(new()
                {
                    CommandId = Guid.NewGuid(), ExpectedRevision = queues.Snapshot.Revision,
                    TargetQueueId = queues.DefaultQueue.Snapshot.QueueId,
                    Messages = [new ChatMessage(ChatRole.User, "content-tokens: replacement provider complete")],
                }, TestContext.Current.CancellationToken);
                Assert.Equal(AgentInputQueueCommandStatus.Applied, queued.Status);
                var frame = await completed.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.Equal(replacement.Epoch, frame.RuntimeEpoch);
                await fixture.Remote.DrainAdmittedFramesAsync();
                await producer.History.WaitForProjectionCapacityAsync();
                Assert.Same(replacement, fixture.CurrentRuntime());
                Assert.Equal("replacement provider complete", string.Concat(producer.History
                    .Last(item => item.Role == ChatRole.Assistant).Contents.OfType<TextContent>().Select(item => item.Text)));
                Assert.Equal(0, canonical.PrivateToolPayloadCaptures);
            }
            finally { fixture.Client.FrameReceived -= ObserveCompletion; }
            return (index, contents);
        }
        async Task<NativeToolBodyPeer> AttachPeerAsync()
        {
            var lease = await production.AttachViewerAsync();
            var peer = Assert.IsType<RemoteAgentChat>(lease.AgentChat);
            viewers.Add(peer);
            var firstReverseParent = reverse ? production.GetReverseParent(fixture.Remote) : null;
            if (reverse) Assert.NotSame(firstReverseParent, production.GetReverseParent(peer));
            var retirement = new Lazy<Task>(async () =>
            {
                await peer.DisposeAsync();
                await lease.DisposeAsync();
                Assert.True(viewers.Remove(peer));
            });
            return new(peer,
                async () =>
                {
                    var refreshed = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var checkpointed = new TaskCompletionSource<AgentSessionServerFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Observe(object? sender, AgentSessionServerFrame frame)
                    {
                        if (frame.Type == "session-snapshot") refreshed.TrySetResult(frame);
                    }
                    void ObserveCheckpoint(object? sender, AgentSessionServerFrame frame)
                    {
                        if (frame.Type == "projection-checkpoint") checkpointed.TrySetResult(frame);
                    }
                    peer.RestartClient.FrameReceived += Observe;
                    fixture.Client.FrameReceived += ObserveCheckpoint;
                    try
                    {
                        await fixture.CurrentRuntime().PublishToolBodySnapshotAsync(peer.RestartClient.AttachmentToken!,
                            TestContext.Current.CancellationToken);
                        var refresh = await refreshed.Task.WaitAsync(TestContext.Current.CancellationToken);
                        var checkpoint = await checkpointed.Task.WaitAsync(TestContext.Current.CancellationToken);
                        Assert.Equal(refresh.Sequence, checkpoint.Sequence);
                        Assert.Equal(refresh.RuntimeEpoch, checkpoint.RuntimeEpoch);
                        Assert.Null(checkpoint.ToolBodyGrant);
                        await peer.DrainAdmittedFramesAsync();
                        await fixture.Remote.DrainAdmittedFramesAsync();
                    }
                    finally
                    {
                        peer.RestartClient.FrameReceived -= Observe;
                        fixture.Client.FrameReceived -= ObserveCheckpoint;
                    }
                },
                async physical =>
                {
                    var previousReverseParent = reverse ? production.GetReverseParent(peer) : null;
                    wire.ReuseMainTransport = !physical;
                    await production.ReconnectViewerAsync(peer, physical);
                    await peer.DrainAdmittedFramesAsync();
                    await peer.DrainCanonicalRecoveryAsync();
                    if (reverse)
                    {
                        Assert.Same(firstReverseParent, production.GetReverseParent(fixture.Remote));
                        Assert.NotSame(firstReverseParent, production.GetReverseParent(peer));
                        if (physical) Assert.NotSame(previousReverseParent, production.GetReverseParent(peer));
                        else Assert.Same(previousReverseParent, production.GetReverseParent(peer));
                    }
                },
                () => peer.RestartClient.ToolBodies.DrainReferencesAsync(),
                () => retirement.Value);
        }
        NativeToolBodyReadGates HoldNextOriginalRead()
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var controlEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var controlReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Guid? command = null;
            wire.BeforeChannelOpenAsync = request =>
            {
                if (request.GetProperty("type").GetString() == "read-agent-canonical-display")
                {
                    var read = request.GetProperty("request").Deserialize<CanonicalReplayControlRequest>(
                        AgentSessionProtocolCodec.Options)!;
                    if (read.Session.AttachmentToken == fixture.Client.AttachmentToken &&
                        read.Operation == DisplayHistoryOperation.Tool)
                    {
                        command = read.Identity.CommandId;
                        wire.BeforeChannelOpenAsync = null;
                        fixture.Runtime.BeforeDisplayToolReadAsync = async (tool, _) =>
                        {
                            fixture.Runtime.BeforeDisplayToolReadAsync = null;
                            Assert.True(JsonElement.DeepEquals(read.DisplayRequest!.Value,
                                JsonSerializer.SerializeToElement(tool, AIJsonUtilities.DefaultOptions)));
                            entered.TrySetResult();
                            await released.Task;
                        };
                    }
                }
                return Task.CompletedTask;
            };
            wire.WrapLease = (request, owner) =>
            {
                if (request.GetProperty("type").GetString() == "retire-agent-canonical-control" &&
                    request.GetProperty("request").Deserialize<CanonicalReplayRetirementRequest>(
                        AgentSessionProtocolCodec.Options)!.Identity.CommandId == command)
                    return new GatedQueryRetirement(
                        Assert.IsAssignableFrom<Phantom.Workspaces.Transport.IRetirementResponseMessageChannelLease>(owner),
                        controlEntered, controlReleased);
                return owner;
            };
            return new(entered.Task, controlEntered.Task,
                () => released.TrySetResult(), () => controlReleased.TrySetResult());
        }
        await exercise(new(fixture.Remote, call, result, PublishAsync,
            () => (source.PrivateToolPayloadCaptures, source.PrivateToolPayloadOwnership.Records),
            () =>
            {
                var runtime = fixture.CurrentRuntime();
                return (runtime.GlobalMainSerializedUtf8Bytes, runtime.Replay.MaterializedFrameUtf8Bytes);
            },
            ChangeAsync, PromoteAsync, ReadOriginalAsync, () => wire.TransportWork,
            () =>
            {
                var runtime = fixture.CurrentRuntime();
                return JsonSerializer.Serialize(runtime.Replay.ReadAfter(new()
                    { Epoch = runtime.Epoch, Sequence = 0 }).Frames
                    .Select(frame => AgentSessionProtocolCodec.SerializeFrame(frame)));
            },
            PublishUnchangedAsync, () => fixture.CurrentRuntime().RunningCapturedByteEstimate,
            () => fixture.Client.ToolBodies.DrainReferencesAsync(), () => bodyPressure.Task,
            async reference => await fixture.Client.RetireToolBodyReferenceAsync(
                (await fixture.Runtime.OpenToolBodyOriginAsync(fixture.Client.AttachmentToken!,
                    TestContext.Current.CancellationToken)).Binding, reference,
                fixture.Client.LastAppliedCursor?.Sequence ??
                    throw new InvalidOperationException("The viewer has no applied publication witness.")),
            PromotePrefixAsync, AppendHistoryAsync,
            fixture.Client.ToolBodies.RetainRecoveryReferences,
            async physical =>
            {
                if (diagnostics) TestContext.Current.TestOutputHelper!.WriteLine("body recovery: reconnect enter");
                if (!reverse) wire.ReuseMainTransport = !physical;
                if (physical) await fixture.ReconnectAcrossParentLossAsync();
                else await fixture.ReconnectAcrossReplayGapAsync();
                if (diagnostics) TestContext.Current.TestOutputHelper!.WriteLine("body recovery: connected; drain frames enter");
                await fixture.Remote.DrainAdmittedFramesAsync();
                if (diagnostics) TestContext.Current.TestOutputHelper!.WriteLine("body recovery: frames applied; drain canonical enter");
                await fixture.Remote.DrainCanonicalRecoveryAsync();
                if (diagnostics) TestContext.Current.TestOutputHelper!.WriteLine("body recovery: canonical projection complete");
            },
            () => fixture.Client.ToolBodies.CaptureReferenceOwnership().Sum(state => state.RecoveryOwners))
        {
            AttachPeerAsync = AttachPeerAsync,
            MeasureClosedUpdateAsync = () => MeasureLiveUpdateAsync(() => ChangeAsync(false), "streaming-updated"),
            MeasureInitialActiveBodies = MeasureInitialActiveBodies,
            MeasureStartedBodies = MeasureStartedBodies,
            MeasureChangedBodiesAsync = ownedDelta => MeasureLiveUpdateAsync(() => ChangeAsync(ownedDelta),
                ownedDelta ? "streaming-delta" : "streaming-updated"),
            HoldNextOriginalRead = HoldNextOriginalRead,
            RestartRuntimeAsync = () => Assert.IsType<ProductionRecoveryFixture>(fixture.Owner)
                .ReplaceEpochAsync(static _ => { }),
            ExerciseReplacementProducerAsync = ExerciseReplacementProducerAsync,
            MeasureOwnedCorrectionAsync = MeasureOwnedCorrectionAsync,
            ReadProducerContents = () => running.Items[0].Contents.ToArray(),
            ReplaceHistoricalContentAsync = ReplaceHistoricalContentAsync,
            GenericHistoryWork = () =>
            {
                var runtime = fixture.CurrentRuntime();
                var canonical = Assert.IsType<AgentChatPresentationSource>(CurrentChat().PresentationSource);
                return (canonical.CapturedSourceContentVisits, runtime.CapturedHistoryByteEstimate,
                    production.Store.CanonicalCommittedContentCharacters, production.Store.CanonicalReferencedContentParts,
                    production.Store.CanonicalReferencedProjectionCharacters);
            },
            CaptureFrozenCanonicalAsync = async () =>
            {
                var retained = await Assert.IsType<AgentChatPresentationSource>(CurrentChat().PresentationSource)
                    .SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
                return new(retained, retained.Snapshot, retained.DisposeAsync);
            },
            ReorderCanonicalAsync = (oldIndex, newIndex) => ObserveMutationAsync(
                () => CurrentChat().History.Move(oldIndex, newIndex),
                value => value is DisplayHistoryChangedEvent
                    { Action: System.Collections.Specialized.NotifyCollectionChangedAction.Move }),
            CanonicalSourceWork = () =>
            {
                var producer = CurrentChat();
                var canonical = Assert.IsType<AgentChatPresentationSource>(producer.PresentationSource);
                return (canonical.CapturedSourceByteEstimate,
                    production.Store.CanonicalCommittedPayloadCharacters);
            },
            RestartRetirementEntered = restartRetirementEntered.Task,
            AssertRetiredContentReadRefusedAsync = async () =>
            {
                var failure = await Record.ExceptionAsync(() => fixture.Client.ReadToolBodyAsync(
                    Assert.IsType<RemoteToolBodyOriginBinding>(originalBodyBinding),
                    new() { AgentSessionId = fixture.Runtime.SessionId, Payload = originalReferences[0] },
                    TestContext.Current.CancellationToken));
                var rejected = failure is System.Threading.Channels.ChannelClosedException closed
                    ? Assert.IsType<Phantom.Workspaces.Transport.ChannelOpenRejectedException>(closed.InnerException)
                    : Assert.IsType<Phantom.Workspaces.Transport.ChannelOpenRejectedException>(failure);
                Assert.Equal("recovery-fenced", rejected.ErrorCode);
                Assert.NotEqual(Guid.Empty, rejected.CorrelationId);
                Assert.Equal(0, fixture.Client.UnprovenCanonicalQueryCount);
            },
        });
        if (diagnostics) diagnostic.WriteLine("body exercise and subscription retirement completed");
        Assert.Equal(0, source.PrivateToolPayloadCaptures);
        if (captureGuiAdmissionAtRetirement)
        {
            diagnostic.WriteLine("captured retirement: installing actual frame-admission gate");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Remote.BeforeFrameAdmissionAsync = async (frame, token) =>
            {
                if (frame.Type != "streaming-updated") return;
                fixture.Remote.BeforeFrameAdmissionAsync = null;
                diagnostic.WriteLine("captured retirement: actual streaming frame gate entered");
                entered.TrySetResult();
                try { await held.Task.WaitAsync(token); }
                finally
                {
                    diagnostic.WriteLine($"captured retirement: actual frame gate exited; tokenCancelled={token.IsCancellationRequested}");
                }
            };
            diagnostic.WriteLine("captured retirement: producer capacity wait entered");
            await chat.History.WaitForProjectionCapacityAsync().WaitAsync(TestContext.Current.CancellationToken);
            diagnostic.WriteLine("captured retirement: producer capacity acquired; narration append");
            using (AgentChatProjectionBatch.Begin())
                running.Items.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("captured GUI admission during body retirement")] });
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            diagnostic.WriteLine("captured retirement: observed actual gate; retiring original owners");
        }
        frozenCall?.Dispose();
        frozenResult?.Dispose();
        if (frozenBodies is not null) await frozenBodies.DisposeAsync();
        if (diagnostics) diagnostic.WriteLine("body retirement: original remote disposal entered");
        await fixture.Remote.DisposeAsync();
        if (diagnostics) diagnostic.WriteLine("body retirement: original remote disposal completed");
        Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
        Assert.Equal(0, source.PrivateToolPayloadLeaseOwnership.Records);
    }
}
