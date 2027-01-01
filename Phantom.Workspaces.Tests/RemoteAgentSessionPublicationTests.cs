using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Avalonia.Headless.XUnit;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Services.AgentSessions;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteAgentSessionHostTests
{
    [Fact]
    public async Task PublicationOwnership_WholeTransactionAllowanceAndRetirementIncludeEveryPreparedPart()
    {
        var publications = new OrderedAgentSessionPublications();
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> first;
        Task<int> second;
        using (AgentChatProjectionBatch.Begin())
        {
            first = publications.Enqueue(() => 11, bytes: 3, records: 2,
                retainUntilWritten: _ => written.Task, outputBytes: value => value);
            second = publications.Enqueue(() => 13, bytes: 5, records: 4,
                retainUntilWritten: _ => written.Task, outputBytes: value => value);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
        }
        try
        {
            await Task.WhenAll(first, second);
            Assert.Equal((6L, 32L), publications.TransactionAllowance);
            Assert.Equal(6, publications.Ownership.Records);
            Assert.Equal(32, publications.Ownership.Bytes);
            Assert.Equal(13, publications.Ownership.LargestAdmissionBytes);
            Assert.Equal(0, publications.Ownership.RetiredRecords);
            Assert.Equal(0, publications.Ownership.RetiredBytes);
        }
        finally { written.TrySetResult(); }
        await publications.ReleasedAsync();
        await publications.CompleteAsync();
        var retired = publications.Ownership;
        Assert.Equal(0, retired.Records);
        Assert.Equal(0, retired.Bytes);
        Assert.Equal(6, retired.PeakRecords);
        Assert.Equal(32, retired.PeakBytes);
        Assert.Equal(retired.AdmittedRecords, retired.RetiredRecords);
        Assert.Equal(retired.AdmittedBytes, retired.RetiredBytes);
        Assert.Equal((6L, 32L), publications.TransactionAllowance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PassiveFault1792_PublisherRetainsOriginalAndOwningReceipts(bool enabled)
    {
        using var capture = new FaultCapture1792();
        await using var fixture = new HostFixture();
        fixture.Runtime.FaultObservations = enabled ? capture.Faults : null;
        await using var channel = new InitialWriteBlockingChannel();
        await using var attachment = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "publisher-control", Channel = channel,
        });
        attachment.StartReceiving((_, _) => ValueTask.CompletedTask);
        var cancellation = fixture.Runtime.GetReceiveCancellationToken("publisher-control", 1);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellation.Register(() => canceled.TrySetResult());
        using var ownerCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var primary = new InvalidOperationException("publisher-primary", new IOException("publisher-inner"));
        var publication = fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = true },
            ct: ownerCancellation.Token).AsTask();
        var released = false;
        Exception? escaped = null;
        try
        {
            await channel.InitialWriteStarted.WaitAsync(ownerCancellation.Token);
            channel.FailInitialWrite(primary);
            released = true;
            escaped = await Record.ExceptionAsync(() => publication);
            capture.Record("control/publisher-escape", error: escaped, receipt: publication);
            await canceled.Task.WaitAsync(ownerCancellation.Token);
        }
        finally
        {
            ownerCancellation.Cancel();
            if (!released) channel.FailInitialWrite(primary);
            await Record.ExceptionAsync(() => publication);
            canceled.TrySetCanceled(ownerCancellation.Token);
            await Record.ExceptionAsync(() => canceled.Task);
        }
        Assert.Same(primary, escaped);
        Assert.Equal(0, fixture.Runtime.ViewerCount);
        Assert.False(fixture.Runtime.IsFenced);
        if (enabled)
        {
            var observed = Assert.Single(capture.Faults);
            Assert.Equal("lease-publisher", observed.Boundary);
            Assert.Same(primary, observed.Error);
            Assert.Same(channel, observed.Channel);
            Assert.Equal("publisher-control", observed.AttachmentToken);
            Assert.Equal(1, observed.AttachmentGeneration);
            Assert.Equal(channel.InitialFrame.GetRawText(), observed.Raw!.Value.GetRawText());
            Assert.NotNull(observed.Receipt);
            Assert.NotNull(observed.PublicationReceipt);
            Assert.Same(primary, Assert.Single(observed.PublicationReceipt.Exception!.InnerExceptions));
            await observed.Receipt;
            Assert.True(observed.Receipt.IsCompletedSuccessfully);
        }
        else Assert.Empty(capture.Faults);
        capture.Drain();
        capture.AssertImmutableTexts();
        fixture.Runtime.FaultObservations = null;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PassiveFault1792_PublicationRetainsOriginalAndOwningTask(bool enabled)
    {
        using var capture = new FaultCapture1792();
        await using var fixture = new HostFixture();
        fixture.Runtime.FaultObservations = enabled ? capture.Faults : null;
        await using var attachment = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "ordered-control", Channel = fixture.Channel,
        });
        attachment.StartReceiving((_, _) => ValueTask.CompletedTask);
        var primary = new InvalidOperationException("ordered-primary", new IOException("ordered-inner"));
        var publication = Task.FromException(primary);
        var continuation = Assert.IsAssignableFrom<Task>(typeof(RemoteAgentSessionLease)
            .GetMethod("ObservePublicationFailure", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(fixture.Runtime, [publication]));
        await continuation.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(fixture.Runtime.IsFenced);
        if (enabled)
        {
            var observed = Assert.Single(capture.Faults);
            Assert.Equal("lease-ordered-publication", observed.Boundary);
            Assert.NotSame(primary, observed.Error);
            Assert.Same(primary, Assert.Single(Assert.IsType<AggregateException>(observed.Error).InnerExceptions));
            Assert.Same(publication, observed.Receipt);
            Assert.Same(primary, Assert.Single(observed.Receipt!.Exception!.InnerExceptions));
            Assert.True(observed.Receipt.IsFaulted);
            Assert.Equal(fixture.Runtime.Epoch, observed.Epoch);
            Assert.Null(observed.AttachmentGeneration);
        }
        else Assert.Empty(capture.Faults);
        capture.Drain();
        capture.AssertImmutableTexts();
        fixture.Runtime.FaultObservations = null;
    }

    private const string CompletedToolResultJson =
        """{"role":"tool","assistantRunId":"completed","contents":[{"$type":"functionResult","callId":"owned","result":{"marker":"complete <tag> & \"quoted\";","number":17,"flag":true}}]}""";
    private const string ReplacementMessageJson =
        """{"role":"assistant","contents":[{"$type":"text","text":"replacement full payload;"}]}""";

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialSnapshot_CancelDuringPreparation_RetainsOwnerUntilWorkerSettles(bool mainCredit)
    {
        await using var fixture = new HostFixture();
        using var cancellation = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captures = 0;
        fixture.Runtime.BeforeSnapshotSerialization = _ =>
        {
            if (Interlocked.Increment(ref captures) != 1) return;
            entered.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        };
        var opening = fixture.Runtime.AttachAndCaptureInitialStateAsync(new()
        {
            AttachmentToken = "cancelled-preparation", Channel = fixture.Channel,
            MainAdmissionCredit = mainCredit, AttachmentGenerationId = Guid.NewGuid(),
        }, cancellation.Token).AsTask();
        Task<RemoteAgentAttachmentLease>? replacement = null;
        try
        {
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            cancellation.Cancel();
            Assert.False(opening.IsCompleted);
            replacement = fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach),
                TestContext.Current.CancellationToken);
            Assert.False(replacement.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref captures));
        }
        finally { release.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        await using var attachment = await replacement!;
        var frame = AgentSessionProtocolCodec.DeserializeFrame(
            await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken));
        Assert.IsType<SessionSnapshotEvent>(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame));
        await fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = true },
            ct: TestContext.Current.CancellationToken);
        var following = AgentSessionProtocolCodec.DeserializeFrame(
            await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken));
        Assert.True(Assert.IsType<BusyChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(following)).IsBusy);
        await fixture.Runtime.DrainPublicationsAsync();
        Assert.False(fixture.Runtime.IsFenced);
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialSnapshot_ReadinessThenOwnerCompletion_AdmitsCoherentCutAndRetainsFollowingGeneration(bool cancel)
    {
        await using var fixture = new HostFixture();
        var producer = new AgentRunningItems(fixture.RunningItems);
        var completed = new AgentChatHistoryItem
        {
            Role = ChatRole.Tool, AssistantRunId = "completed",
            Contents = [new FunctionResultContent("owned", new Dictionary<string, object?>
                { ["marker"] = "complete <tag> & \"quoted\";", ["number"] = 17, ["flag"] = true })],
        };
        var running = producer.Create(completed);
        await fixture.Runtime.DrainPublicationsAsync();
        var retiredRunId = RunId(Assert.Single((await fixture.Runtime.CaptureSnapshotAsync()).RunningItems));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime.SnapshotAdmissionDeferred = () => deferred.TrySetResult();
        fixture.Runtime.BeforeSnapshotAdmissionAsync = async () =>
        {
            fixture.Runtime.BeforeSnapshotAdmissionAsync = null;
            ready.TrySetResult();
            await admit.Task;
        };
        using var cancellation = new CancellationTokenSource();
        var opening = fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach),
            cancellation.Token);
        await ready.Task;
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var complete = new ManualResetEventSlim();
        var owner = Task.Run(() =>
        {
            using var batch = AgentChatProjectionBatch.Begin();
            fixture.Chat.Object.History.Add(completed);
            reserved.TrySetResult();
            complete.Wait();
            producer.Remove(running);
        }, TestContext.Current.CancellationToken);
        try
        {
            await reserved.Task;
            if (cancel) cancellation.Cancel();
            admit.TrySetResult();
            if (!cancel) await deferred.Task;
            Assert.False(opening.IsCompletedSuccessfully);
        }
        finally { complete.Set(); admit.TrySetResult(); }
        await owner;
        RemoteAgentAttachmentLease attachment;
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
            attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach),
                TestContext.Current.CancellationToken);
        }
        else attachment = await opening;
        await using (attachment)
        {
            var frame = AgentSessionProtocolCodec.DeserializeFrame(
                await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken));
            var snapshot = Assert.IsType<SessionSnapshotEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)).Snapshot;
            Assert.Empty(snapshot.RunningItems);
            AssertCompleteToolResult(Assert.Single(snapshot.History));
            Assert.False(fixture.Runtime.IsFenced);
            var replacement = producer.Create(RunningText("replacement full payload;"));
            await fixture.Runtime.DrainPublicationsAsync();
            var following = await ReadFramesAsync(fixture.Channel.Output, 2);
            var started = Assert.IsType<StreamingStartedEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(following[0]));
            Assert.True(Guid.TryParseExact(started.RunId, "N", out _));
            Assert.NotEqual(retiredRunId, started.RunId);
            Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(ReplacementMessageJson, started.Item);
            Assert.IsType<TextContent>(Assert.Single(
                started.Item.Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!.Contents));
            Assert.True(Assert.IsType<BusyChangedEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(following[1])).IsBusy);
            var current = await fixture.Runtime.CaptureSnapshotAsync();
            Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
                $$"""{"runId":{{JsonSerializer.Serialize(started.RunId)}},"items":[{{ReplacementMessageJson}}],"revision":0,"tokens":[{"message":{"value":1},"contents":[{"value":1}],"lastContent":1}]}""",
                Assert.Single(current.RunningItems));
            AssertCompleteToolResult(Assert.Single(current.History));
            producer.Remove(replacement);
            await fixture.Runtime.DrainPublicationsAsync();
            var terminal = await ReadFramesAsync(fixture.Channel.Output, 2);
            var completion = Assert.IsType<StreamingCompletedEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(terminal[0]));
            Assert.Equal(started.RunId, completion.RunId);
            Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(ReplacementMessageJson, completion.Item);
            Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(ReplacementMessageJson, Assert.Single(completion.Items!));
            Assert.False(Assert.IsType<BusyChangedEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(terminal[1])).IsBusy);
            AgentSessionServerFrame[] frames = [frame, .. following, .. terminal];
            Assert.All(frames, value => Assert.Equal(fixture.Runtime.Epoch, value.RuntimeEpoch));
            Assert.Equal(Enumerable.Range(0, frames.Length).Select(index => frame.Sequence + index),
                frames.Select(value => value.Sequence));
            var finished = await fixture.Runtime.CaptureSnapshotAsync();
            Assert.Empty(finished.RunningItems);
            AssertCompleteToolResult(Assert.Single(finished.History));
            producer.Update(running, [RunningText("retired generation must not publish")]);
            producer.Update(replacement, [RunningText("retired replacement must not publish")]);
            await fixture.Runtime.DrainPublicationsAsync();
            Assert.False(fixture.Channel.Output.TryRead(out _));
        }
        Assert.Equal(0, fixture.Runtime.ViewerCount);
    }

    [Fact]
    public async Task HistoryPayload_NestedProtocolRoundTrip_PreservesCompleteTypedToolResult()
    {
        await using var fixture = new HostFixture();
        fixture.Chat.Object.History.Add(new AgentChatHistoryItem
        {
            Role = ChatRole.Tool,
            AssistantRunId = "completed",
            Contents = [new FunctionResultContent("owned", new Dictionary<string, object?>
            {
                ["marker"] = "complete <tag> & \"quoted\";", ["number"] = 17, ["flag"] = true,
            })],
        });
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach),
            TestContext.Current.CancellationToken);
        var frame = AgentSessionProtocolCodec.DeserializeFrame(
            await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken));
        var snapshot = Assert.IsType<SessionSnapshotEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)).Snapshot;
        AssertCompleteToolResult(Assert.Single(snapshot.History));
        Assert.Empty(snapshot.RunningItems);
        Assert.False(fixture.Channel.Output.TryRead(out _));
    }

    [Theory]
    [InlineData("""{"role":"assistant","assistantRunId":"completed","contents":[{"$type":"functionResult","callId":"owned","result":{"marker":"complete <tag> & \"quoted\";","number":17,"flag":true}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"other","contents":[{"$type":"functionResult","callId":"owned","result":{"marker":"complete <tag> & \"quoted\";","number":17,"flag":true}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"completed","contents":[{"$type":"text","callId":"owned","result":{"marker":"complete <tag> & \"quoted\";","number":17,"flag":true}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"completed","contents":[{"$type":"functionResult","callId":"other","result":{"marker":"complete <tag> & \"quoted\";","number":17,"flag":true}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"completed","contents":[{"$type":"functionResult","callId":"owned","result":{"marker":"changed","number":17,"flag":true}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"completed","contents":[{"$type":"functionResult","callId":"owned","result":{"marker":"complete <tag> & \"quoted\";","number":"17","flag":true}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"completed","contents":[{"$type":"functionResult","callId":"owned","result":{"marker":"complete <tag> & \"quoted\";","number":18,"flag":true}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"completed","contents":[{"$type":"functionResult","callId":"owned","result":{"marker":"complete <tag> & \"quoted\";","number":17,"flag":"true"}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"completed","contents":[{"$type":"functionResult","callId":"owned","result":{"marker":"complete <tag> & \"quoted\";","number":17,"flag":false}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"completed","contents":[{"$type":"functionResult","callId":"owned","result":{"marker":"complete <tag> & \"quoted\";","number":17}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"completed","contents":[{"$type":"functionResult","callId":"owned","result":{"marker":"complete <tag> & \"quoted\";","number":17,"flag":true,"extra":null}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"completed","contents":[{"$type":"functionResult","callId":"owned","result":{"marker":"complete <tag> & \"quoted\";","number":17,"flag":true,"flag":true}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"completed","timestamp":null,"contents":[{"$type":"functionResult","callId":"owned","result":{"marker":"complete <tag> & \"quoted\";","number":17,"flag":true}}]}""")]
    [InlineData("""{"role":"tool","assistantRunId":"completed","contents":[]}""")]
    public void HistoryPayload_CompleteToolOracle_RejectsMeaningfulDifferences(string actual)
    {
        using var document = JsonDocument.Parse(actual);
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertCompleteToolResult(document.RootElement));
    }

    [Fact]
    public async Task InitialSnapshot_RepeatedOwnedHistoryOccurrences_PreservesCountsOrderAndTypedPayload()
    {
        await using var fixture = new HostFixture();
        var producer = new AgentRunningItems(fixture.RunningItems);
        var tool = JsonSerializer.Deserialize<AgentChatHistoryItem>(CompletedToolResultJson, AIJsonUtilities.DefaultOptions)!;
        var text = RunningText("replacement full payload;");
        var running = producer.Create(tool, text, tool);
        using (AgentChatProjectionBatch.Begin())
        {
            fixture.Chat.Object.History.AddRange([tool, text, tool]);
            producer.Remove(running);
        }
        await using var attachment = await fixture.Host.OpenAsync(fixture.Request(AgentSessionOpenIntent.Attach),
            TestContext.Current.CancellationToken);
        var frame = AgentSessionProtocolCodec.DeserializeFrame(
            await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken));
        var snapshot = Assert.IsType<SessionSnapshotEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)).Snapshot;
        Assert.Equal(3, snapshot.History.Count);
        AssertCompleteToolResult(snapshot.History[0]);
        Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(ReplacementMessageJson, snapshot.History[1]);
        AssertCompleteToolResult(snapshot.History[2]);
        Assert.Empty(snapshot.RunningItems);
        Assert.False(fixture.Channel.Output.TryRead(out _));
        Assert.False(fixture.Runtime.IsFenced);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(512, false)]
    [InlineData(1024, false)]
    [InlineData(512, true)]
    [InlineData(1024, true)]
    public async Task HistoryStructuralEdits_CaptureOnlyChangedPayloadsAndPreserveCompleteLegacySnapshots(int count, bool bounded)
    {
        await using var owner = await CreatePublicationOwnerAsync(new FakeTimeProvider());
        await owner.HistoryPopulated;
        var body = new string('p', count * 256);
        var call = new FunctionCallContent("same", "synthetic",
            new Dictionary<string, object?> { ["complete"] = body });
        var repeated = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [call, new FunctionResultContent("same", JsonSerializer.SerializeToElement(new { complete = body }))],
        };
        owner.History.AddRange(Enumerable.Range(0, count).Select(index => RunningText($"ordinary-{index}"))
            .Concat([repeated, repeated]).ToArray());
        var expected = owner.History.Select(item => JsonSerializer.SerializeToElement(item, AIJsonUtilities.DefaultOptions)).ToList();
        var frozenExpected = expected.ToArray();
        await using var runtime = CreatePublicationRuntime(owner, continueInBackground: true);
        await using var channel = new DuplexChannel();
        var initial = await runtime.AttachAndCaptureInitialStateAsync(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "structural-work", Channel = channel, BoundedHistory = bounded,
        });
        await using var attachment = initial.Attachment;
        await attachment.ActivateAsync();
        call.Arguments!["complete"] = "mutated producer, not a new occurrence revision";
        long wireBytes = 0;
        var originalCapturedRows = runtime.CapturedHistoryRows;
        var originalIndexVisits = runtime.HistoryPositionVisits;
        var originalCaptureBytes = runtime.CapturedHistoryByteEstimate;
        for (var operation = 0; operation < 4; operation++)
        {
            var before = runtime.CapturedHistoryRows;
            var snapshots = runtime.SnapshotHistoryPositionVisits;
            if (operation == 0)
            {
                var inserted = RunningText("inserted");
                owner.History.Insert(0, inserted);
                expected.Insert(0, JsonSerializer.SerializeToElement(inserted, AIJsonUtilities.DefaultOptions));
            }
            else if (operation == 1)
            {
                owner.History.Move(count + 2, 1);
                var moved = expected[count + 2];
                expected.RemoveAt(count + 2);
                expected.Insert(1, moved);
            }
            else if (operation == 2)
            {
                owner.History.RemoveAt(count + 2);
                expected.RemoveAt(count + 2);
            }
            else
            {
                var replacement = RunningText("replacement");
                owner.History.Replace(0, replacement);
                expected[0] = JsonSerializer.SerializeToElement(replacement, AIJsonUtilities.DefaultOptions);
            }
            await runtime.DrainPublicationsAsync();
            Assert.Equal(operation is 0 or 3 ? 1 : 0, runtime.CapturedHistoryRows - before);
            Assert.Equal(bounded ? 0 : expected.Count, runtime.SnapshotHistoryPositionVisits - snapshots);
            var raw = await channel.Output.ReadAsync(TestContext.Current.CancellationToken);
            wireBytes += System.Text.Encoding.UTF8.GetByteCount(raw.GetRawText());
            var frame = AgentSessionProtocolCodec.DeserializeFrame(raw);
            if (bounded)
            {
                var changed = Assert.IsType<DisplayHistoryChangedEvent>(
                    AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame));
                Assert.DoesNotContain(body, raw.GetRawText(), StringComparison.Ordinal);
                if (operation == 1) Assert.Empty(changed.Rows);
            }
            else
            {
                var snapshot = Assert.IsType<SessionSnapshotEvent>(
                    AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)).Snapshot;
                Assert.Equal(expected.Count, snapshot.History.Count);
                for (var index = 0; index < expected.Count; index++)
                    Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(expected[index].GetRawText(), snapshot.History[index]);
            }
        }
        Assert.Equal(2, runtime.CapturedHistoryRows - originalCapturedRows);
        if (bounded)
        {
            var binding = Assert.IsType<SessionSnapshotEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                    attachment.ProjectFrame(Assert.Single(initial.Frames)))).DisplayHistory;
            Assert.NotNull(binding);
            var frozenRows = new List<AgentDisplayHistoryMessage>();
            AgentDisplayHistoryPosition? continuation = null;
            do
            {
                var response = await runtime.ReadDisplayAsync(attachment, new()
                {
                    CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RuntimeEpoch = runtime.Epoch,
                    Operation = DisplayHistoryOperation.Page,
                    SnapshotId = binding.Snapshot.SnapshotId,
                    Request = JsonSerializer.SerializeToElement(new ReadAgentDisplayHistoryRequest
                    {
                        Snapshot = binding.Snapshot, Before = continuation,
                    }, AIJsonUtilities.DefaultOptions),
                }, TestContext.Current.CancellationToken);
                var page = response.Deserialize<AgentDisplayHistoryPage>(AIJsonUtilities.DefaultOptions)!;
                frozenRows.InsertRange(0, page.Messages);
                continuation = page.Continuation;
            } while (continuation is not null);
            Assert.Equal(frozenExpected.Length, frozenRows.Count);
            Assert.Equal(frozenRows.Count, frozenRows.Select(row => row.Position.Occurrence).Distinct().Count());
            for (var index = 0; index < frozenRows.Count; index++)
            {
                var row = frozenRows[index];
                var expectedItem = frozenExpected[index].Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!;
                Assert.Equal(1, row.Revision);
                Assert.Equal(expectedItem.Role, row.Message.Role);
                Assert.Equal(expectedItem.Timestamp, row.Message.CreatedAt);
                var contents = row.Message.Contents.ToArray();
                foreach (var reference in row.ToolPayloads)
                {
                    Assert.Equal(row.Position.Occurrence, reference.Occurrence);
                    Assert.Equal(row.Revision, reference.Revision);
                    var payload = await runtime.ReadDisplayAsync(attachment, new()
                    {
                        CommandId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), RuntimeEpoch = runtime.Epoch,
                        Operation = DisplayHistoryOperation.Tool,
                        SnapshotId = binding.Snapshot.SnapshotId,
                        Request = JsonSerializer.SerializeToElement(new ReadAgentDisplayToolPayloadRequest
                        {
                            AgentSessionId = binding.Snapshot.AgentSessionId, Payload = reference,
                        }, AIJsonUtilities.DefaultOptions),
                    }, TestContext.Current.CancellationToken);
                    contents[reference.ContentIndex] = payload.Deserialize<AIContent>(AIJsonUtilities.DefaultOptions)!;
                }
                Assert.Equal(expectedItem.Contents.Count, contents.Length);
                for (var content = 0; content < contents.Length; content++)
                    Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
                        JsonSerializer.Serialize(expectedItem.Contents[content], AIJsonUtilities.DefaultOptions),
                        JsonSerializer.SerializeToElement(contents[content], AIJsonUtilities.DefaultOptions));
            }
        }
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"History splice: bounded={bounded}, ordinary={count}, body-characters={body.Length}, changed-captures={runtime.CapturedHistoryRows - originalCapturedRows}, capture-byte-estimate={runtime.CapturedHistoryByteEstimate - originalCaptureBytes}, mutation-wire-UTF8={wireBytes}, remaining-index-metadata-visits={runtime.HistoryPositionVisits - originalIndexVisits}");
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryReplacement_CapturesOnlyChangedOccurrencesAndPreservesLegacySnapshot(bool bounded)
    {
        var repeated = JsonSerializer.Deserialize<AgentChatHistoryItem>(
            CompletedToolResultJson, AIJsonUtilities.DefaultOptions)!;
        await using var owner = await CreatePublicationOwnerAsync(new FakeTimeProvider());
        await owner.HistoryPopulated;
        owner.History.AddRange([repeated, RunningText("original"), repeated, repeated]);
        await using var runtime = CreatePublicationRuntime(owner, continueInBackground: true);
        await using var channel = new DuplexChannel();
        var initial = await runtime.AttachAndCaptureInitialStateAsync(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "replacement-work", Channel = channel, BoundedHistory = bounded,
        });
        await using var attachment = initial.Attachment;
        await attachment.ActivateAsync();
        foreach (var position in new[] { 0, 2, 3, 1 })
        {
            var captured = runtime.CapturedHistoryRows;
            var visits = runtime.HistoryPositionVisits;
            var snapshotVisits = runtime.SnapshotHistoryPositionVisits;
            owner.History.Replace(position, RunningText($"replacement {position}"));
            await runtime.DrainPublicationsAsync();
            Assert.Equal(1, runtime.CapturedHistoryRows - captured);
            Assert.Equal(2, runtime.HistoryPositionVisits - visits);
            Assert.Equal(bounded ? 0 : 4, runtime.SnapshotHistoryPositionVisits - snapshotVisits);
            var frame = AgentSessionProtocolCodec.DeserializeFrame(
                await channel.Output.ReadAsync(TestContext.Current.CancellationToken));
            if (bounded)
                Assert.IsType<DisplayHistoryChangedEvent>(
                    AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame));
            else
            {
                var snapshot = Assert.IsType<SessionSnapshotEvent>(
                    AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)).Snapshot;
                Assert.Equal(4, snapshot.History.Count);
                for (var index = 0; index < snapshot.History.Count; index++)
                    Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
                        JsonSerializer.Serialize(owner.History[index], AIJsonUtilities.DefaultOptions),
                        snapshot.History[index]);
            }
        }
        await using var legacyChannel = new DuplexChannel();
        await using var legacy = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "later-legacy", Channel = legacyChannel,
        });
        var later = await runtime.CaptureSnapshotAsync();
        Assert.Equal(4, later.History.Count);
        for (var index = 0; index < later.History.Count; index++)
            Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
                JsonSerializer.Serialize(owner.History[index], AIJsonUtilities.DefaultOptions),
                later.History[index]);
    }

    private static void AssertCompleteToolResult(JsonElement actual)
    {
        Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(CompletedToolResultJson, actual);
        var typed = actual.Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!;
        Assert.Equal(ChatRole.Tool, typed.Role);
        Assert.Equal("completed", typed.AssistantRunId);
        Assert.Null(typed.DocumentOrigin);
        Assert.Null(typed.Timestamp);
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(typed.Contents));
        Assert.Equal("owned", result.CallId);
        var value = Assert.IsType<JsonElement>(result.Result);
        Assert.Equal("complete <tag> & \"quoted\";", value.GetProperty("marker").GetString());
        Assert.Equal(17, value.GetProperty("number").GetInt32());
        Assert.True(value.GetProperty("flag").GetBoolean());
    }

    [Fact]
    public async Task RuntimeRootReset_PublishesOneReplacementSnapshot_WithoutCommittingTransientHistory()
    {
        await using var fixture = new HostFixture();
        var producer = new AgentRunningItems(fixture.RunningItems);
        producer.Create(RunningText("uncommitted-before"));
        await fixture.Runtime.DrainPublicationsAsync();
        await using var attachment = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "root-reset", Channel = fixture.Channel,
        });
        var replacement = new AgentChatRunningItem();
        replacement.Items.Add(RunningText("replacement"));
        fixture.RunningItems.ReplaceAll([replacement]);
        var frame = AgentSessionProtocolCodec.DeserializeFrame(
            await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken));
        var snapshot = Assert.IsType<SessionSnapshotEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame)).Snapshot;
        Assert.Empty(snapshot.History);
        Assert.Equal(["replacement"], RunningTexts(Assert.Single(snapshot.RunningItems)));
        await fixture.Runtime.DrainPublicationsAsync();
        Assert.False(fixture.Channel.Output.TryRead(out _));
        Assert.Empty(fixture.Chat.Object.History);
        Assert.Empty((await fixture.Runtime.CaptureSnapshotAsync()).History);
    }

    [Fact]
    public async Task RuntimeSnapshot_ConcurrentOpenOwnerBatch_CannotOvertakeItsReservedChanges()
    {
        await using var fixture = new HostFixture();
        var producer = new AgentRunningItems(fixture.RunningItems);
        var running = producer.Create(RunningText("before"));
        await fixture.Runtime.DrainPublicationsAsync();
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var owner = Task.Run(() =>
        {
            using var batch = AgentChatProjectionBatch.Begin();
            producer.Update(running, [RunningText("accepted-before-snapshot")]);
            captured.TrySetResult();
            release.Wait();
        }, TestContext.Current.CancellationToken);
        Task<AgentSessionSnapshot> snapshot;
        try
        {
            await captured.Task;
            snapshot = fixture.Runtime.CaptureSnapshotAsync().AsTask();
        }
        finally { release.Set(); }
        await owner;
        Assert.Equal(["accepted-before-snapshot"], RunningTexts(Assert.Single((await snapshot).RunningItems)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeUpdate_SmallDeltaWithLargeWireSnapshot_HoldsOutputBudgetUntilWriteOrDetach(bool detach)
    {
        await using var fixture = new HostFixture();
        var producer = new AgentRunningItems(fixture.RunningItems);
        var messages = Enumerable.Range(0, 3000).Select(index =>
            RunningText($"unchanged-{index}-" + new string('x', 256))).ToArray();
        var running = producer.Create(messages);
        await fixture.Runtime.DrainPublicationsAsync();
        await fixture.Chat.Object.History.WaitForProjectionCapacityAsync();
        await using var channel = new InitialWriteBlockingChannel();
        await using var attachment = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "output-budget", Channel = channel,
        });
        var released = false;
        try
        {
            var before = fixture.Runtime.RunningMetadataVisits;
            messages[0] = RunningText("one-changed-record");
            producer.Update(running, messages);
            await channel.InitialWriteStarted;
            await fixture.Runtime.DrainPublicationsAsync();
            Assert.Equal(2, fixture.Runtime.RunningMetadataVisits - before);
            var capacity = fixture.Chat.Object.History.WaitForProjectionCapacityAsync();
            Assert.False(capacity.IsCompleted);
            if (detach) await attachment.DisposeAsync();
            else
            {
                channel.AllowInitialWrite();
                released = true;
                var frame = AgentSessionProtocolCodec.DeserializeFrame(
                    await channel.Output.ReadAsync(TestContext.Current.CancellationToken));
                var update = Assert.IsType<StreamingUpdatedEvent>(
                    AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame));
                Assert.Equal(3000, update.Update.GetArrayLength());
                Assert.Contains("one-changed-record", update.Update.GetRawText());
            }
            await capacity;
            Assert.False(fixture.Runtime.HasTerminated);
            messages[0] = RunningText("following-accepted-record");
            producer.Update(running, messages);
            await fixture.Chat.Object.History.WaitForProjectionCapacityAsync();
        }
        finally { if (!released) channel.AllowInitialWrite(); }
    }

    [Theory(Timeout = 30000)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task RuntimeUpdate_ExhaustedCapacityAndWriteFailure_SettlesReceiptsDespiteRetentionCallbackFailure(
        bool largeBytes,
        bool notificationThrows,
        bool reentrantCleanup)
    {
        await using var fixture = new HostFixture(started: false);
        var producer = new AgentRunningItems(fixture.RunningItems);
        var messages = largeBytes
            ? Enumerable.Range(0, 3000)
                .Select(index => RunningText($"unchanged-{index}-" + new string('x', 256))).ToArray()
            : [];
        var running = producer.Create(messages);
        await fixture.Runtime.DrainPublicationsAsync();
        await using var survivorChannel = new InitialWriteBlockingChannel(
            frame => AgentSessionProtocolCodec.DeserializeFrame(frame).Type == "streaming-updated");
        await using var survivor = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "surviving-viewer", Channel = survivorChannel,
        });
        await using var channel = new InitialWriteBlockingChannel();
        await using var failing = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "failing-viewer", Channel = channel,
        });
        var initialRetention = AgentSessionProtocolCodec.DeserializeFrame(
            await survivorChannel.Output.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, Assert.IsType<SessionRetentionChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(initialRetention)).ViewerCount);
        await fixture.Chat.Object.History.WaitForProjectionCapacityAsync();

        var transportError = new InvalidOperationException("original active transport write failure");
        var notificationError = new InvalidOperationException("disconnect retention observer failure");
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiveCancellation = fixture.Runtime.GetReceiveCancellationToken("failing-viewer", 1);
        using var cancellationRegistration = receiveCancellation.Register(() => disconnected.TrySetResult());
        var viewerCounts = new ConcurrentQueue<int>();
        Task? release = null;
        void OnViewerCountChanged(int count)
        {
            viewerCounts.Enqueue(count);
            if (reentrantCleanup) release = failing.ReleaseExplicitlyAsync().AsTask();
            notified.TrySetResult();
            if (notificationThrows) throw notificationError;
        }
        fixture.Runtime.ViewerCountChanged += OnViewerCountChanged;
        var released = false;
        var survivorReleased = false;
        try
        {
            var current = fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = true },
                ct: TestContext.Current.CancellationToken).AsTask();
            await channel.InitialWriteStarted;
            var currentFrame = AgentSessionProtocolCodec.DeserializeFrame(
                await survivorChannel.Output.ReadAsync(TestContext.Current.CancellationToken));
            await fixture.Runtime.DrainPublicationsAsync();
            var queued = fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = false },
                ct: TestContext.Current.CancellationToken).AsTask();
            var queuedFrame = AgentSessionProtocolCodec.DeserializeFrame(
                await survivorChannel.Output.ReadAsync(TestContext.Current.CancellationToken));
            await fixture.Runtime.DrainPublicationsAsync();
            if (largeBytes) messages[0] = RunningText("one-changed-record");
            else messages = Enumerable.Range(0, OrderedAgentSessionPublications.RecordLimit + 1)
                .Select(_ => new AgentChatHistoryItem { Role = ChatRole.Assistant }).ToArray();
            producer.Update(running, messages);
            await survivorChannel.InitialWriteStarted;
            var update = AgentSessionProtocolCodec.DeserializeFrame(survivorChannel.InitialFrame);
            Assert.Equal(messages.Length, Assert.IsType<StreamingUpdatedEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(update)).Update.GetArrayLength());
            Assert.Equal(!largeBytes, messages.Length > OrderedAgentSessionPublications.RecordLimit);
            // V2 occurrence metadata makes the record-pressure fixture exceed both budgets.
            Assert.True(AgentSessionProtocolCodec.SerializeFrame(update).GetRawText().Length * 6L
                >= OrderedAgentSessionPublications.ByteLimit);
            await fixture.Runtime.DrainPublicationsAsync();
            var capacity = fixture.Chat.Object.History.WaitForProjectionCapacityAsync();
            Assert.False(capacity.IsCompleted);
            Assert.False(current.IsCompleted);
            Assert.False(queued.IsCompleted);
            Assert.Equal(2, fixture.Runtime.ViewerCount);

            channel.FailInitialWrite(transportError);
            released = true;
            Assert.Same(transportError, await Assert.ThrowsAsync<InvalidOperationException>(() => current));
            Assert.Same(transportError, await Assert.ThrowsAsync<InvalidOperationException>(() => queued));
            await notified.Task.WaitAsync(TestContext.Current.CancellationToken);
            await disconnected.Task.WaitAsync(TestContext.Current.CancellationToken);
            if (reentrantCleanup)
                Assert.Same(notificationError, await Assert.ThrowsAsync<InvalidOperationException>(
                    () => Assert.IsAssignableFrom<Task>(release)));
            Assert.False(capacity.IsCompleted);
            Assert.Equal([1], viewerCounts);
            Assert.Equal(1, fixture.Runtime.ViewerCount);
            Assert.False(fixture.Runtime.IsFenced);
            survivorChannel.AllowInitialWrite();
            survivorReleased = true;
            Assert.Equal(survivorChannel.InitialFrame.GetRawText(),
                (await survivorChannel.Output.ReadAsync(TestContext.Current.CancellationToken)).GetRawText());
            await capacity.WaitAsync(TestContext.Current.CancellationToken);
            var retention = AgentSessionProtocolCodec.DeserializeFrame(
                await survivorChannel.Output.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(1, Assert.IsType<SessionRetentionChangedEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(retention)).ViewerCount);
            await fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = true },
                ct: TestContext.Current.CancellationToken);
            var following = AgentSessionProtocolCodec.DeserializeFrame(
                await survivorChannel.Output.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal("busy-changed", following.Type);
            AssertOrdered([initialRetention, currentFrame, queuedFrame, update, retention, following]);
            fixture.Runtime.ViewerCountChanged -= OnViewerCountChanged;

            var shutdown = fixture.Runtime.DisposeAsync().AsTask();
            if (notificationThrows && !reentrantCleanup)
            {
                var failure = await Assert.ThrowsAsync<AggregateException>(() => shutdown);
                Assert.Same(notificationError, Assert.Single(failure.Flatten().InnerExceptions));
            }
            else await shutdown;
            var terminal = AgentSessionProtocolCodec.DeserializeFrame(
                await survivorChannel.Output.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal("session-terminal", terminal.Type);
            Assert.True(terminal.Sequence > following.Sequence);
            Assert.True(fixture.Runtime.HasTerminated);
            Assert.Equal(0, fixture.Runtime.ViewerCount);
            await failing.Released;
            await survivor.Released;
            Assert.False(channel.Output.TryRead(out _));
            fixture.Chat.Verify(value => value.DisposeAsync(), Times.Once);
        }
        finally
        {
            fixture.Runtime.ViewerCountChanged -= OnViewerCountChanged;
            if (!released) channel.AllowInitialWrite();
            if (!survivorReleased) survivorChannel.AllowInitialWrite();
        }
    }

    [AvaloniaFact]
    public async Task RuntimeUpdate_JsonAndFrameSerialization_AreOutsideOwnerAndRuntimeGate()
    {
        await using var fixture = new HostFixture();
        var producer = new AgentRunningItems(fixture.RunningItems);
        var running = producer.Create(RunningText("initial"));
        await fixture.Runtime.DrainPublicationsAsync();
        var frames = new ConcurrentQueue<(int Thread, bool GateHeld)>();
        fixture.Runtime.BeforePublicationSerialization = held =>
            frames.Enqueue((Environment.CurrentManagedThreadId, held));
        RuntimePayloadConverter.Writes.Clear();
        var owner = Environment.CurrentManagedThreadId;
        var payload = new RuntimePayload { Values = ["owned-before"] };
        producer.Update(running,
        [
            new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent("call", payload)] },
        ]);
        await fixture.Runtime.DrainPublicationsAsync();
        Assert.NotEmpty(frames);
        Assert.All(frames, frame =>
        {
            Assert.NotEqual(owner, frame.Thread);
            Assert.False(frame.GateHeld);
        });
        Assert.NotEmpty(RuntimePayloadConverter.Writes);
        Assert.All(RuntimePayloadConverter.Writes, write => Assert.NotEqual(owner, write.Thread));
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task RuntimeUpdate_GatedSerialization_PreservesOwnedCaptureAndSourceOrder()
    {
        await using var fixture = new HostFixture();
        var producer = new AgentRunningItems(fixture.RunningItems);
        var running = producer.Create(RunningText("initial"));
        await fixture.Runtime.DrainPublicationsAsync();
        await using var attachment = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "ordered", Channel = fixture.Channel,
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var calls = 0;
        fixture.Runtime.BeforePublicationSerialization = _ =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            entered.TrySetResult();
            release.Wait();
        };
        try
        {
            var payload = new RuntimePayload { Values = ["owned-before"] };
            producer.Update(running,
                [new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent("call", payload)] }]);
            await entered.Task;
            Assert.False(fixture.Runtime.CanRestartIndependently);
            payload.Values[0] = "mutated-after";
            producer.Update(running, [RunningText("ordered-last")]);
        }
        finally { release.Set(); }
        await fixture.Runtime.DrainPublicationsAsync();
        var frames = new List<AgentSessionServerFrame>();
        for (var index = 0; index < 2; index++)
            frames.Add(AgentSessionProtocolCodec.DeserializeFrame(
                await fixture.Channel.Output.ReadAsync(TestContext.Current.CancellationToken)));
        Assert.Equal(["streaming-updated", "streaming-updated"], frames.Select(frame => frame.Type));
        Assert.Contains("owned-before", frames[0].Payload.GetRawText());
        Assert.DoesNotContain("mutated-after", frames[0].Payload.GetRawText());
        Assert.Contains("ordered-last", frames[1].Payload.GetRawText());
        AssertOrdered(frames);
    }

    [Fact]
    public async Task PublishAsync_CancelAfterWriteStarted_PreservesAcceptedFrameAndFollowingSource()
    {
        await using var fixture = new HostFixture();
        await using var channel = new InitialWriteBlockingChannel();
        await using var attachment = fixture.Runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "accepted-cancellation", Channel = channel,
        });
        using var cancellation = new CancellationTokenSource();
        var publication = fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = true },
            ct: cancellation.Token).AsTask();
        try
        {
            await channel.InitialWriteStarted;
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publication);
            Assert.False(fixture.Runtime.HasTerminated);
        }
        finally { channel.AllowInitialWrite(); }
        var accepted = AgentSessionProtocolCodec.DeserializeFrame(
            await channel.Output.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal("busy-changed", accepted.Type);
        await fixture.Runtime.PublishAsync(new BusyChangedEvent { IsBusy = false },
            ct: TestContext.Current.CancellationToken);
        var following = AgentSessionProtocolCodec.DeserializeFrame(
            await channel.Output.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal("busy-changed", following.Type);
        Assert.True(following.Sequence > accepted.Sequence);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeUpdate_LargeProductionBatch_AwaitsCapacityWithoutPartialFailure(bool largeBytes)
    {
        await using var fixture = new HostFixture();
        var producer = new AgentRunningItems(fixture.RunningItems);
        var running = producer.Create();
        await fixture.Runtime.DrainPublicationsAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Runtime.BeforePublicationSerialization = _ =>
        {
            entered.TrySetResult();
            release.Wait();
        };
        var messages = largeBytes
            ? new[] { RunningText(new string('x', 710_000)), RunningText("following") }
            : Enumerable.Range(0, 4097).Select(index => RunningText($"record-{index}")).ToArray();
        Task capacity;
        try
        {
            producer.Update(running, messages);
            await entered.Task;
            capacity = fixture.Chat.Object.History.WaitForProjectionCapacityAsync();
            Assert.False(capacity.IsCompleted);
        }
        finally { release.Set(); }
        await capacity;
        await fixture.Runtime.DrainPublicationsAsync();
        var snapshot = await fixture.Runtime.CaptureSnapshotAsync();
        Assert.Equal(messages.Length, Assert.Single(snapshot.RunningItems).GetProperty("items").GetArrayLength());
    }

    [JsonConverter(typeof(RuntimePayloadConverter))]
    public sealed class RuntimePayload
    {
        public List<string> Values { get; set; } = [];
    }

    public sealed class RuntimePayloadConverter : JsonConverter<RuntimePayload>
    {
        internal static readonly ConcurrentQueue<(int Thread, string Value)> Writes = new();
        public override RuntimePayload Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, RuntimePayload value, JsonSerializerOptions options)
        {
            Writes.Enqueue((Environment.CurrentManagedThreadId, value.Values[0]));
            writer.WriteStringValue(value.Values[0]);
        }
    }
}
