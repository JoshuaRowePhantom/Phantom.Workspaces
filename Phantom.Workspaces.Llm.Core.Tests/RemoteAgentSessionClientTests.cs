using System.Text.Json;
using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Llm.Tests;

public sealed partial class RemoteAgentSessionClientTests
{
    [Fact]
    public async Task CancelledRestartAcknowledgement_RetiresItsExactCompletionBeforeLatePumpClosure()
    {
        await using var transport = new TestTransport();
        await using var client = await ConnectAsync(transport);
        using var cancellation = new CancellationTokenSource();
        var acknowledgement = client.AcknowledgeRestartProjectionAsync(cancellation.Token);
        var command = Assert.IsType<RestartViewerReadyCommand>(
            AgentSessionProtocolCodec.DeserializeCommand(await transport.ServerReadAsync()));
        var pending = Assert.IsAssignableFrom<System.Collections.IDictionary>(typeof(RemoteAgentSessionClient)
            .GetField("pending", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(client));
        var entry = pending[command.CorrelationId];
        Assert.NotNull(entry);
        var completion = Assert.IsType<TaskCompletionSource<AgentSessionServerFrame>>(
            entry.GetType().GetProperty("Completion")!.GetValue(entry));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acknowledgement);
        Assert.True(completion.Task.IsCanceled);
        Assert.Empty(pending);
        Assert.False(completion.TrySetException(new RemoteAgentProtocolException("The remote session channel closed.")));
        transport.CompleteServer();
        await client.DisposeAsync();
        Assert.True(completion.Task.IsCanceled);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PassiveFault1792_PumpRetainsOriginalBeforeDisposal(bool enabled, bool decode)
        => await AssertPumpBoundaries1793Async(enabled, decode, cleanupFault: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PassiveFault1792_IndependentCleanupFault_RetainsSeparateObjectsAndTexts(bool enabled)
        => await AssertPumpBoundaries1793Async(enabled, decode: false, cleanupFault: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PassiveFault1793_LiteralFullText_DistinctCleanupOwner_RetainsCompleteBoundaryBytes(bool enabled)
        => await AssertPumpBoundaries1793Async(enabled, decode: false, cleanupFault: true, literal: true);

    [Fact]
    public async Task PassiveFault1793_DistinctCleanupOwner_RetainsOwnerAndReceiptIdentity()
        => await AssertPumpBoundaries1793Async(enabled: true, decode: false, cleanupFault: true);

    private static async Task AssertPumpBoundaries1793Async(bool enabled, bool decode, bool cleanupFault, bool literal = false)
    {
        await using var transport = new TestTransport();
        var client = new RemoteAgentSessionClient(transport);
        using var cancellation = new CancellationTokenSource();
        using var capture = new Fault1793Capture();
        const string primaryLiteral = "Fixture1793.DispatchException: primary-dispatch\n"
            + " ---> System.IO.IOException: inner-primary\n"
            + "   --- End of inner exception stack trace ---\n"
            + "   at Fixture1793.Dispatch.Throw() in fixture1793.cs:line 23\n"
            + "FULL-TEXT-SUFFIX: primary-1793";
        const string cleanupLiteral = "Fixture1793.CleanupException: independent-cleanup\n"
            + " ---> System.InvalidOperationException: cleanup-inner\n"
            + "   --- End of inner exception stack trace ---\n"
            + "   at Fixture1793.Cleanup.Throw() in fixture1793.cs:line 47\n"
            + "FULL-TEXT-SUFFIX: cleanup-1793";
        var queue = new ConcurrentQueue<RemoteSessionFaultRecord>();
        client.FaultObservations = enabled ? queue : null;
        var retained = new List<(RemoteSessionFaultRecord Record, Fault1793Text Text, string Raw)>();
        transport.BeforeChannelDispose = () =>
        {
            while (queue.TryDequeue(out var record))
                retained.Add((record, capture.Take("B/pre-channel-dispose", record.Error, record,
                    expectedFullText: literal ? primaryLiteral : null),
                    record.Frame!.Raw.GetRawText()));
        };
        var original = literal
            ? new Fault1793KnownTextException("primary-dispatch", new IOException("inner-primary"), "Dispatch", 23, "primary-1793")
            : new Fault1793Exception("primary-dispatch", new IOException("inner-primary"));
        Exception cleanup = literal
            ? new Fault1793KnownTextException("independent-cleanup", new InvalidOperationException("cleanup-inner"),
                "Cleanup", 47, "cleanup-1793")
            : new IOException("independent-cleanup", new InvalidOperationException("cleanup-inner"));
        var cleanupOwner = cleanupFault ? new Fault1793CleanupLease(cleanup) : null;
        Fault1793Text? cleanupBoundary = null;
        if (cleanupOwner is not null && enabled)
            cleanupOwner.BeforeFailure = error => cleanupBoundary = capture.Take(
                "D/distinct-resource-cleanup-boundary", error, owner: cleanupOwner, resource: cleanupOwner.Resource,
                primaryChannel: transport.Channel, expectedFullText: literal ? cleanupLiteral : null);
        if (!decode) client.FrameReceived += (_, _) => throw original;
        var request = AgentSessionProtocolCodecTests.Open();
        var connecting = client.ConnectAsync(request, cancellation.Token);
        var raw = decode ? JsonSerializer.SerializeToElement(new { undecodable = "full-raw-marker" })
            : Frame(1, new SessionSnapshotEvent { Snapshot = AgentSessionProtocolCodecTests.Snapshot() });
        Exception? escaped = null;
        Exception? cleanupEscaped = null;
        Fault1793Text? escapedText = null;
        Fault1793Text? cleanupText = null;
        Task? cleanupReceipt = null;
        try
        {
            await transport.ServerSendAsync(raw);
            escaped = await Record.ExceptionAsync(() => connecting);
            if (enabled && escaped is not null)
                escapedText = capture.Take("C/readiness-escape", escaped, receipt: connecting,
                    expectedFullText: literal ? primaryLiteral : null);
        }
        finally
        {
            cancellation.Cancel();
            await Record.ExceptionAsync(() => connecting);
            transport.BeforeChannelDispose = null;
            try
            {
                await client.DisposeAsync();
            }
            finally
            {
                if (cleanupOwner is not null)
                {
                    cleanupReceipt = cleanupOwner.DisposeAsync().AsTask();
                    cleanupEscaped = await Record.ExceptionAsync(() => cleanupReceipt);
                    if (enabled && cleanupEscaped is not null)
                        cleanupText = capture.Take("D/independent-cleanup-escape", cleanupEscaped, receipt: cleanupReceipt,
                            owner: cleanupOwner, resource: cleanupOwner.Resource, primaryChannel: transport.Channel,
                            expectedFullText: literal ? cleanupLiteral : null);
                }
                queue.Clear();
                client.FaultObservations = null;
            }
        }
        Assert.NotNull(escaped);
        if (!decode) Assert.Same(original, escaped);
        Assert.True(transport.ChannelDisposed);
        Assert.Equal(1, transport.ChannelDisposeCount);
        Assert.Equal(decode ? null : new ReplayCursor { Epoch = AgentSessionProtocolCodecTests.Epoch(), Sequence = 1 },
            client.LastAppliedCursor);
        if (enabled)
        {
            var observed = Assert.Single(retained);
            Assert.Same(escaped, observed.Record.Error);
            Assert.Same(escaped.InnerException, observed.Text.Inner);
            capture.AssertSameObjects(observed.Text, escapedText!);
            capture.AssertImmutable(observed.Text);
            capture.AssertImmutable(escapedText!);
            Assert.Equal(raw.GetRawText(), observed.Raw);
            Assert.Null(observed.Record.Frame!.PrecedingCursor);
            Assert.Null(observed.Record.Frame.PrecedingEpoch);
            Assert.Same(request, observed.Record.Frame.Request);
            Assert.Equal(AgentSessionProtocolCodec.SerializeOpen(request).GetRawText(), transport.LastOpen.GetRawText());
            Assert.Same(observed.Record.Channel, observed.Record.Frame.Channel);
            Assert.Same(observed.Record.Receipt, observed.Record.Frame.OpenReceipt);
            Assert.Equal(request.AgentSessionId, observed.Record.SessionId);
            Assert.Equal(request.ExpectedOwnershipGeneration, observed.Record.OwnershipGeneration);
            Assert.Equal(request.AttachmentToken, observed.Record.AttachmentToken);
            Assert.Equal(decode ? "client-pump/decode" : "client-pump/dispatch", observed.Record.Boundary);
            Assert.False(observed.Record.CancellationRequested);
            Assert.Equal(decode, observed.Record.Frame.Frame is null);
            Assert.Equal(TaskStatus.WaitingForActivation, observed.Record.ReceiptStatus);
            Assert.True(observed.Record.Receipt!.IsFaulted);
            Assert.True(connecting.IsFaulted);
            if (cleanupFault)
            {
                Assert.Same(cleanup, cleanupText!.Error);
                Assert.Same(cleanup.InnerException, cleanupText.Inner);
                Assert.NotEqual(observed.Text.Identity, cleanupText.Identity);
                Assert.NotEqual(observed.Text.InnerIdentity, cleanupText.InnerIdentity);
                Assert.Same(cleanupOwner, cleanupText.Owner);
                Assert.Same(cleanupOwner!.Resource, cleanupText.Resource);
                Assert.NotSame(observed.Record.Owner, cleanupText.Owner);
                Assert.NotSame(observed.Record.Channel, cleanupText.Owner);
                Assert.NotSame(observed.Record.Channel, cleanupText.Resource);
                Assert.Same(cleanupReceipt, cleanupText.Receipt);
                Assert.True(cleanupReceipt!.IsFaulted);
                capture.AssertSameObjects(cleanupBoundary!, cleanupText);
                capture.AssertDistinctOwners(observed.Record.Channel!, cleanupText.Owner!);
                capture.AssertImmutable(cleanupBoundary!);
                capture.AssertImmutable(cleanupText);
            }
            if (literal)
            {
                capture.AssertLiteral(primaryLiteral, observed.Text);
                capture.AssertLiteral(primaryLiteral, escapedText!);
                capture.AssertLiteral(cleanupLiteral, cleanupBoundary!);
                capture.AssertLiteral(cleanupLiteral, cleanupText!);
                Assert.Equal("System.IO.IOException: inner-primary", original.InnerException!.ToString());
                Assert.Equal("System.InvalidOperationException: cleanup-inner", cleanup.InnerException!.ToString());
                foreach (var changed in new[]
                {
                    primaryLiteral.Replace("primary-dispatch", "changed-primary", StringComparison.Ordinal),
                    primaryLiteral[..primaryLiteral.IndexOf("FULL-TEXT-SUFFIX:", StringComparison.Ordinal)],
                    primaryLiteral.Replace("inner-primary", "changed-inner", StringComparison.Ordinal),
                })
                {
                    Assert.False(Fault1793Capture.FullTextMatches(primaryLiteral, changed));
                    Assert.ThrowsAny<Exception>(() => Fault1793Capture.AssertFullText(primaryLiteral, changed));
                    capture.RejectedLiteral(primaryLiteral, changed);
                }
            }
        }
        else Assert.Empty(retained);
        if (cleanupFault)
        {
            Assert.Same(cleanup, cleanupEscaped);
            Assert.Same(cleanup.InnerException, cleanupEscaped!.InnerException);
            Assert.NotSame(escaped, cleanupEscaped);
            Assert.NotSame(escaped.InnerException, cleanupEscaped.InnerException);
            Assert.Equal(1, cleanupOwner!.DisposeCount);
            Assert.False(cleanupOwner.Resource.CanRead);
            Assert.Same(cleanup, cleanupOwner.Failure);
        }
        Assert.Null(client.ActiveObservedFrame);
        if (!decode) Assert.Equal(enabled, original.FormattingCount > 0);
        retained.Clear();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PassiveFault1792_AsyncProjectionRetainsAdmittedContext(bool enabled)
    {
        await using var transport = new TestTransport();
        await using var client = new RemoteAgentSessionClient(transport);
        using var capture = new Fault1793Capture();
        using var cancellation = new CancellationTokenSource();
        var queue = new ConcurrentQueue<RemoteSessionFaultRecord>();
        var applications = new ConcurrentQueue<RemoteSessionApplicationReceipt>();
        client.FaultObservations = enabled ? queue : null;
        client.ApplicationReceiptObservations = enabled ? applications : null;
        var scheduler = new Fault1792Scheduler();
        var attaching = RemoteAgentChat.AttachAsync(new()
        {
            Client = client, OpenRequest = AgentSessionProtocolCodecTests.Open(), ForegroundScheduler = scheduler,
        }, cancellation.Token);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new InvalidOperationException("projection-primary", new IOException("projection-inner"));
        var raw = Frame(2, new BusyChangedEvent { IsBusy = true });
        RemoteAgentChat? chat = null;
        Task? application = null;
        Exception? escaped = null;
        Exception? disposal = null;
        Fault1793Text? text = null;
        try
        {
            await transport.ServerSendAsync(Frame(1, new SessionSnapshotEvent { Snapshot = AgentSessionProtocolCodecTests.Snapshot() }));
            chat = await attaching;
            client.FrameReceived += (_, frame) => { if (frame.Sequence == 2) admitted.TrySetResult(); };
            scheduler.Failure = primary;
            await transport.ServerSendAsync(raw);
            await admitted.Task.WaitAsync(cancellation.Token);
            application = (Task)typeof(RemoteAgentChat)
                .GetField("frameApplication", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(chat)!;
            escaped = await Record.ExceptionAsync(() => application);
            if (enabled && escaped is not null)
                text = capture.Take("C/projection-escape", escaped, receipt: application);
        }
        finally
        {
            if (chat is not null)
            {
                disposal = await Record.ExceptionAsync(() => chat.DisposeAsync().AsTask());
                if (enabled && disposal is not null) capture.Take("D/projection-cleanup-propagation", disposal);
            }
            cancellation.Cancel();
            await client.DisposeAsync();
            await Record.ExceptionAsync(() => attaching);
            if (application is not null) await Record.ExceptionAsync(() => application);
            client.ApplicationReceiptObservations = null;
            client.FaultObservations = null;
        }
        Assert.IsType<TaskSchedulerException>(escaped);
        Assert.Same(primary, escaped.InnerException);
        Assert.Same(primary.InnerException, escaped.InnerException!.InnerException);
        Assert.Equal(2, client.LastAppliedCursor!.Value.Sequence);
        if (enabled)
        {
            var observed = Assert.Single(queue);
            Assert.Equal("chat-async-projection", observed.Boundary);
            Assert.Same(escaped, observed.Error);
            Assert.Null(observed.Receipt);
            Assert.Null(observed.ReceiptStatus);
            var actual = Assert.Single(applications, item => ReferenceEquals(item.DispatchIdentity, observed.DispatchIdentity));
            Assert.Same(application, actual.Receipt);
            Assert.True(actual.Receipt.IsFaulted);
            Assert.NotSame(applications.First().Receipt, actual.Receipt);
            Assert.True(applications.First().Receipt.IsCompletedSuccessfully);
            var observedText = capture.Take("D/drained-projection-catch-reference", observed.Error, observed, actual.Receipt);
            capture.AssertSameObjects(text!, observedText);
            capture.AssertImmutable(text!);
            capture.AssertImmutable(observedText);
            Assert.Equal(raw.GetRawText(), observed.Frame!.Raw.GetRawText());
            Assert.Equal(1, observed.Frame.PrecedingCursor!.Value.Sequence);
            Assert.Equal(2, observed.Frame.Frame!.Sequence);
            Assert.False(observed.CancellationRequested);
        }
        else
        {
            Assert.Empty(queue);
            Assert.Empty(applications);
        }
        Assert.Same(escaped, disposal);
        Assert.True(transport.ChannelDisposed);
        queue.Clear();
        applications.Clear();
        client.FaultObservations = null;
    }

    private sealed class Fault1792Scheduler : TaskScheduler
    {
        internal Exception? Failure { get; set; }
        protected override IEnumerable<Task>? GetScheduledTasks() => [];
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        protected override void QueueTask(Task task)
        {
            if (this.Failure is { } failure) throw failure;
            ThreadPool.QueueUserWorkItem(_ => this.TryExecuteTask(task));
        }
    }

    private static void RetainFault1792(IEnumerable<RemoteSessionFaultRecord> records)
    {
        using var capture = new Fault1793Capture();
        foreach (var record in records) capture.Take("B/test-drain-not-catch-text", record.Error, record);
    }

    private sealed record Fault1793Text(Exception Error, Exception? Inner, int Identity, int? InnerIdentity,
        string Text, byte[] Expected, byte[] Actual, bool IndependentLiteral, object? Owner, object? Resource, Task? Receipt);

    private class Fault1793Exception(string message, Exception inner) : InvalidOperationException(message, inner)
    {
        internal int FormattingCount { get; private protected set; }
        public override string ToString()
        {
            this.FormattingCount++;
            return base.ToString();
        }
    }

    // Test-owned deterministic formatter; the complete expected strings are authored separately at the call site.
    private sealed class Fault1793KnownTextException(string message, Exception inner, string operation, int line, string suffix)
        : Fault1793Exception(message, inner)
    {
        public override string ToString()
        {
            this.FormattingCount++;
            return $"Fixture1793.{operation}Exception: {this.Message}\n ---> {this.InnerException}\n"
                + "   --- End of inner exception stack trace ---\n"
                + $"   at Fixture1793.{operation}.Throw() in fixture1793.cs:line {line}\n"
                + $"FULL-TEXT-SUFFIX: {suffix}";
        }
    }

    private sealed class Fault1793CleanupLease(Exception failure) : IAsyncDisposable
    {
        internal MemoryStream Resource { get; } = new([0x17, 0x93]);
        internal Exception Failure { get; } = failure;
        internal int DisposeCount { get; private set; }
        internal Action<Exception>? BeforeFailure { get; set; }

        public async ValueTask DisposeAsync()
        {
            this.DisposeCount++;
            await this.Resource.DisposeAsync();
            this.BeforeFailure?.Invoke(this.Failure);
            throw this.Failure;
        }
    }

    private sealed class Fault1793Capture : IDisposable
    {
        private readonly Dictionary<object, int> identities = new(ReferenceEqualityComparer.Instance);
        private readonly Guid captureId = Guid.NewGuid();
        private int? Identity(object? value)
        {
            if (value is null) return null;
            if (!this.identities.TryGetValue(value, out var identity))
                this.identities.Add(value, identity = this.identities.Count + 1);
            return identity;
        }

        internal Fault1793Text Take(string cut, Exception error, RemoteSessionFaultRecord? record = null, Task? receipt = null,
            object? owner = null, object? resource = null, object? primaryChannel = null, string? expectedFullText = null)
        {
            // A is a passive production reference; B/C/D text belongs only to its own test-owned cut.
            var expected = System.Text.Encoding.UTF8.GetBytes(expectedFullText ?? error.ToString());
            var actual = error.ToString();
            var snapshot = new Fault1793Text(error, error.InnerException, this.Identity(error)!.Value,
                this.Identity(error.InnerException), actual, expected, System.Text.Encoding.UTF8.GetBytes(actual),
                expectedFullText is not null, owner ?? record?.Owner, resource, receipt ?? record?.Receipt);
            if (Environment.GetEnvironmentVariable("PHANTOM_1792_CAPTURE") is { Length: > 0 } directory)
                File.WriteAllText(Path.Combine(directory, $"{Guid.NewGuid():N}.json"), JsonSerializer.Serialize(new
                {
                    CaptureId = this.captureId, Cut = cut, record?.Boundary, snapshot.Identity, snapshot.InnerIdentity,
                    FullError = snapshot.Text, ExpectedFullError = System.Text.Encoding.UTF8.GetString(expected),
                    ExpectedUtf8Base64 = Convert.ToBase64String(snapshot.Expected),
                    ActualUtf8Base64 = Convert.ToBase64String(snapshot.Actual),
                    snapshot.IndependentLiteral,
                    InnerChain = this.ExceptionChain(error),
                    Raw = (record?.Raw ?? record?.Frame?.Raw)?.GetRawText(),
                    Request = record?.Request ?? record?.Frame?.Request,
                    Channel = this.Identity(record?.Channel ?? record?.Frame?.Channel),
                    Owner = this.Identity(snapshot.Owner),
                    Resource = this.Identity(snapshot.Resource),
                    PrimaryChannel = this.Identity(primaryChannel),
                    PrimaryChannelDisposeCount = (primaryChannel as TestMessageChannel)?.DisposeCount,
                    CleanupDisposeCount = (snapshot.Owner as Fault1793CleanupLease)?.DisposeCount,
                    CleanupResourceReleased = snapshot.Resource is MemoryStream stream ? !stream.CanRead : (bool?)null,
                    record?.Epoch, record?.SessionId, record?.OwnershipGeneration,
                    record?.AttachmentToken, record?.AttachmentGeneration,
                    record?.Frame?.PrecedingCursor, record?.Frame?.PrecedingEpoch,
                    DecodedFrame = record?.Frame?.Frame,
                    OpenReceipt = this.Identity(record?.Frame?.OpenReceipt),
                    DispatchIdentity = this.Identity(record?.DispatchIdentity),
                    Receipt = this.Identity(receipt ?? record?.Receipt),
                    ReceiptStatus = (receipt ?? record?.Receipt)?.Status.ToString(),
                    CapturedReceiptStatus = record?.ReceiptStatus?.ToString(),
                    record?.CancellationRequested, CanBeCanceled = record?.Cancellation.CanBeCanceled,
                    ReferenceLedger = this.identities.Select(pair => new { Identity = pair.Value, Type = pair.Key.GetType().FullName }).ToArray(),
                }, AgentSessionProtocolCodec.Options));
            return snapshot;
        }

        private object ExceptionChain(Exception error) => new
        {
            Identity = this.Identity(error), FullError = error.ToString(),
            Inners = (error is AggregateException aggregate ? aggregate.InnerExceptions
                : error.InnerException is { } inner ? new[] { inner } : Enumerable.Empty<Exception>())
                .Select(this.ExceptionChain).ToArray(),
        };

        internal void AssertImmutable(Fault1793Text snapshot)
        {
            Assert.Equal(snapshot.Expected, System.Text.Encoding.UTF8.GetBytes(snapshot.Text));
            Assert.Equal(snapshot.Actual, System.Text.Encoding.UTF8.GetBytes(snapshot.Text));
        }

        internal static bool FullTextMatches(string expected, string actual)
            => System.Text.Encoding.UTF8.GetBytes(expected).AsSpan().SequenceEqual(System.Text.Encoding.UTF8.GetBytes(actual));

        internal static void AssertFullText(string expected, string actual)
            => Assert.Equal(System.Text.Encoding.UTF8.GetBytes(expected), System.Text.Encoding.UTF8.GetBytes(actual));

        internal void AssertLiteral(string expected, Fault1793Text snapshot)
        {
            Assert.True(snapshot.IndependentLiteral);
            AssertFullText(expected, snapshot.Text);
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(expected), snapshot.Expected);
            this.AssertImmutable(snapshot);
        }

        internal void RejectedLiteral(string expected, string actual)
        {
            if (Environment.GetEnvironmentVariable("PHANTOM_1792_CAPTURE") is { Length: > 0 } directory)
                File.WriteAllText(Path.Combine(directory, $"{Guid.NewGuid():N}.json"), JsonSerializer.Serialize(new
                {
                    CaptureId = this.captureId, Cut = "oracle/negative-full-text-control",
                    ExpectedFullError = expected, FullError = actual,
                    ExpectedUtf8Base64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(expected)),
                    ActualUtf8Base64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(actual)),
                    IndependentLiteral = true, Rejected = !FullTextMatches(expected, actual),
                }, AgentSessionProtocolCodec.Options));
        }

        internal void AssertDistinctOwners(object primaryChannel, object cleanupOwner)
        {
            Assert.NotSame(primaryChannel, cleanupOwner);
            Assert.NotEqual(this.Identity(primaryChannel), this.Identity(cleanupOwner));
        }

        internal void AssertSameObjects(Fault1793Text earlier, Fault1793Text later)
        {
            Assert.Same(earlier.Error, later.Error);
            Assert.Same(earlier.Inner, later.Inner);
            Assert.Equal(earlier.Identity, later.Identity);
            Assert.Equal(earlier.InnerIdentity, later.InnerIdentity);
        }

        public void Dispose() => this.identities.Clear();
    }

    [Fact]
    public async Task AttachAsync_MalformedAttachmentToken_RejectsBeforeTransportConnection()
    {
        await using var rejectedTransport = new TestTransport();
        await using var rejectedClient = new RemoteAgentSessionClient(rejectedTransport);
        var error = await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => RemoteAgentChat.AttachAsync(new()
        {
            Client = rejectedClient,
            ForegroundScheduler = TaskScheduler.Default,
            OpenRequest = AgentSessionProtocolCodecTests.Open() with { AttachmentToken = "during-snapshot" },
        }, CancellationToken.None));
        Assert.Equal("Attachment token must be a 128-bit hexadecimal value.", error.Message);
        Assert.Equal(JsonValueKind.Undefined, rejectedTransport.LastOpen.ValueKind);
        Assert.False(rejectedTransport.ChannelDisposed);

        await using var transport = new TestTransport();
        await using var client = new RemoteAgentSessionClient(transport);
        var request = AgentSessionProtocolCodecTests.Open() with { AttachmentToken = Guid.NewGuid().ToString("N") };
        var attaching = RemoteAgentChat.AttachAsync(new()
        {
            Client = client, ForegroundScheduler = TaskScheduler.Default, OpenRequest = request,
        }, CancellationToken.None);
        await transport.ServerSendAsync(Frame(1, new SessionSnapshotEvent
        {
            Snapshot = AgentSessionProtocolCodecTests.Snapshot(),
        }));
        await using var proxy = await attaching;
        var connected = AgentSessionProtocolCodec.DeserializeOpen(transport.LastOpen);
        Assert.Equal(request.AttachmentToken, connected.AttachmentToken);
        Assert.Equal(request.AgentSessionId, connected.AgentSessionId);
        Assert.Equal(request.ExpectedOwningProfileEntityId, connected.ExpectedOwningProfileEntityId);
        Assert.Equal(request.ExpectedOwnershipGeneration, connected.ExpectedOwnershipGeneration);
        Assert.Equal(request.Capabilities, connected.Capabilities);
        Assert.Equal(AgentSessionProtocolCodecTests.Snapshot().Information.AgentSessionId, proxy.Information.AgentSessionId);
        await proxy.DisposeAsync();
        Assert.True(transport.ChannelDisposed);
    }

    [Fact]
    public async Task RemoteAgentSessionClient_StatusFirstFrameStalls_ReportsBoundedStageFailure()
    {
        var clock = new FakeTimeProvider();
        var transport = new TestTransport();
        var stages = new List<string>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new AgentSessionStatusRequest
        {
            Transport = transport,
            OpenRequest = AgentSessionProtocolCodecTests.Open() with
            {
                OpenIntent = AgentSessionOpenIntent.Status,
            },
        };
        var status = RemoteAgentSessionClient.GetStatusAsync(request, CancellationToken.None,
            TimeSpan.FromSeconds(5), clock, stage =>
            {
                stages.Add(stage);
                if (stage == "status-first-frame") waiting.TrySetResult();
            });
        await waiting.Task;
        clock.Advance(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<RemoteAgentStatusTimeoutException>(() => status);
        Assert.Equal("status-first-frame", error.Stage);
        Assert.Equal(["status-channel-open", "status-first-frame"], stages);
        Assert.DoesNotContain("http", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RemoteAgentSessionClient_StatusChannelOpenStalls_ReportsBoundedStageFailure()
    {
        var clock = new FakeTimeProvider();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new PendingStatusTransport(() => opened.TrySetResult());
        var status = RemoteAgentSessionClient.GetStatusAsync(StatusRequest(transport),
            stageDeadline: TimeSpan.FromSeconds(5), timeProvider: clock);
        await opened.Task;
        clock.Advance(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<RemoteAgentStatusTimeoutException>(() => status);
        Assert.Equal("status-channel-open", error.Stage);
    }

    [Fact]
    public async Task RemoteAgentSessionClient_StatusTransportFailure_ReportsSafeStageNotUnavailable()
    {
        var transport = new PendingStatusTransport(
            () => throw new HttpRequestException("private-address-and-credential"));
        var error = await Assert.ThrowsAsync<RemoteAgentStatusException>(() =>
            RemoteAgentSessionClient.GetStatusAsync(StatusRequest(transport)));
        Assert.Equal("status-channel-open", error.Stage);
        Assert.Equal("status-transport-failure", error.ReasonCode);
        Assert.DoesNotContain("private-address", error.Message);
    }

    [Fact]
    public async Task RemoteAgentSessionClient_StatusChannelOpensAfterDeadline_DisposesLateChannel()
    {
        var clock = new FakeTimeProvider();
        var stageEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new LateStatusTransport();
        var status = RemoteAgentSessionClient.GetStatusAsync(StatusRequest(transport),
            stageDeadline: TimeSpan.FromSeconds(5), timeProvider: clock,
            reportStage: stage =>
            {
                if (stage == "status-channel-open") stageEntered.TrySetResult();
            });
        await stageEntered.Task;
        clock.Advance(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<RemoteAgentStatusTimeoutException>(() => status);
        Assert.Equal("status-channel-open", error.Stage);
        var channel = new LateStatusChannel();
        transport.Complete(channel);
        await channel.Disposed.Task.WaitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
    }

    private sealed class LateStatusTransport : ITransport
    {
        private readonly TaskCompletionSource<IMessageChannel> pending =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IMessageChannel> ConnectToMessageChannelAsync(JsonElement request, CancellationToken ct = default)
            => this.pending.Task;
        public Task<Stream> ConnectToStreamAsync(JsonElement request, CancellationToken ct = default)
            => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Complete(IMessageChannel channel) => this.pending.TrySetResult(channel);
    }

    private sealed class LateStatusChannel : IMessageChannel
    {
        private readonly Channel<JsonElement> channel = Channel.CreateUnbounded<JsonElement>();
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ChannelReader<JsonElement> Reader => this.channel.Reader;
        public ChannelWriter<JsonElement> Writer => this.channel.Writer;
        public ValueTask DisposeAsync()
        {
            this.channel.Writer.TryComplete();
            this.Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static AgentSessionStatusRequest StatusRequest(ITransport transport) => new()
    {
        Transport = transport,
        OpenRequest = AgentSessionProtocolCodecTests.Open() with
        {
            OpenIntent = AgentSessionOpenIntent.Status,
        },
    };

    private sealed class PendingStatusTransport(Action onConnect) : ITransport
    {
        public Task<IMessageChannel> ConnectToMessageChannelAsync(JsonElement request, CancellationToken ct = default)
        {
            onConnect();
            return new TaskCompletionSource<IMessageChannel>(TaskCreationOptions.RunContinuationsAsynchronously)
                .Task.WaitAsync(ct);
        }

        public Task<Stream> ConnectToStreamAsync(JsonElement request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void Constructor_NullTransport_ThrowsArgumentNullException()
        => Assert.Throws<ArgumentNullException>(() => new RemoteAgentSessionClient(null!));

    [Fact]
    public void LastAppliedCursor_NoFrames_IsNull()
        => Assert.Null(new RemoteAgentSessionClient(new TestTransport()).LastAppliedCursor);

    [Fact]
    public async Task Constructor_ProcessScopedTransport_DoesNotDisposeBorrowedTransport()
    {
        var transport = new TestTransport();
        await new RemoteAgentSessionClient(transport).DisposeAsync();
        Assert.False(transport.Disposed);
    }

    [Fact]
    public void ClientRequestTypes_RequiredInitProperties_AreMarkedRequired()
    {
        AssertRequired<AgentSessionStatusRequest>(nameof(AgentSessionStatusRequest.Transport), nameof(AgentSessionStatusRequest.OpenRequest));
        AssertRequired<TerminateAgentSessionRequest>(nameof(TerminateAgentSessionRequest.Reason), nameof(TerminateAgentSessionRequest.CommandId));
        AssertRequired<OpenAgentSubagentRequest>(nameof(OpenAgentSubagentRequest.AgentId), nameof(OpenAgentSubagentRequest.CommandId));
        AssertRequired<RespondToAgentModalRequest>(nameof(RespondToAgentModalRequest.ModalId), nameof(RespondToAgentModalRequest.Response), nameof(RespondToAgentModalRequest.CommandId));
        AssertRequired<SetAgentToolEnabledRequest>(nameof(SetAgentToolEnabledRequest.ToolId), nameof(SetAgentToolEnabledRequest.Enabled), nameof(SetAgentToolEnabledRequest.CommandId));
        AssertRequired<SetAgentSessionRetentionRequest>(nameof(SetAgentSessionRetentionRequest.ContinueInBackground), nameof(SetAgentSessionRetentionRequest.CommandId));
    }

    [Fact]
    public void ClientRequestTypes_NamedInitializers_PreserveStatusAndCommandPayloads()
    {
        var id = Guid.NewGuid();
        var status = new AgentSessionStatusRequest { Transport = new TestTransport(), OpenRequest = AgentSessionProtocolCodecTests.Open() };
        var terminate = new TerminateAgentSessionRequest { Reason = "done", CommandId = id };
        var subagent = new OpenAgentSubagentRequest { AgentId = "agent", CommandId = id };
        var response = JsonDocument.Parse("""{"answer":"yes"}""").RootElement.Clone();
        var modal = new RespondToAgentModalRequest { ModalId = "modal", Response = response, CommandId = id };
        var tool = new SetAgentToolEnabledRequest { ToolId = "tool", Enabled = true, CommandId = id };
        var retention = new SetAgentSessionRetentionRequest { ContinueInBackground = true, CommandId = id };
        Assert.Equal("session", status.OpenRequest.AgentSessionId);
        Assert.Equal(("done", id), (terminate.Reason, terminate.CommandId));
        Assert.Equal(("agent", id), (subagent.AgentId, subagent.CommandId));
        Assert.Equal(("modal", "yes", id), (modal.ModalId, modal.Response.GetProperty("answer").GetString(), modal.CommandId));
        Assert.Equal(("tool", true, id), (tool.ToolId, tool.Enabled, tool.CommandId));
        Assert.Equal((true, id), (retention.ContinueInBackground, retention.CommandId));
    }

    [Theory]
    [InlineData(AgentSessionRemoteStatus.Running)]
    [InlineData(AgentSessionRemoteStatus.NotRunning)]
    [InlineData(AgentSessionRemoteStatus.Unavailable)]
    public async Task GetStatusAsync_AuthorizedRunningOrStopped_ReturnsAuthoritativeStatusOnly(
        AgentSessionRemoteStatus status)
    {
        var transport = new TestTransport();
        await transport.ServerSendAsync(Frame(1, new SessionStatusEvent { Status = status }));
        var result = await RemoteAgentSessionClient.GetStatusAsync(new AgentSessionStatusRequest
        {
            Transport = transport,
            OpenRequest = AgentSessionProtocolCodecTests.Open() with
            {
                OpenIntent = AgentSessionOpenIntent.Status,
            },
        });
        Assert.Equal(status, result);
        Assert.False(transport.Disposed);
    }

    [Fact]
    public async Task ConnectAsync_SnapshotThenDelta_UpdatesCursorAndRaisesFramesInOrder()
    {
        var transport = new TestTransport();
        await using var client = new RemoteAgentSessionClient(transport);
        var observed = new List<long>();
        var allObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameReceived += (_, frame) =>
        {
            Assert.Equal(frame.Sequence, client.LastAppliedCursor!.Value.Sequence);
            observed.Add(frame.Sequence);
            if (observed.Count == 2) allObserved.TrySetResult();
        };
        var connecting = client.ConnectAsync(AgentSessionProtocolCodecTests.Open());
        await transport.ServerSendAsync(Frame(1, new SessionSnapshotEvent
        {
            Snapshot = AgentSessionProtocolCodecTests.Snapshot(),
        }));
        await connecting;
        await transport.ServerSendAsync(Frame(2, new BusyChangedEvent { IsBusy = true }));
        await allObserved.Task;
        Assert.Equal([1L, 2L], observed);
        Assert.Equal(2, client.LastAppliedCursor!.Value.Sequence);
    }

    [Fact]
    public async Task ConnectAsync_SecondCall_ThrowsInvalidOperationException()
    {
        var transport = new TestTransport();
        await using var client = new RemoteAgentSessionClient(transport);
        var connecting = client.ConnectAsync(AgentSessionProtocolCodecTests.Open());
        await transport.ServerSendAsync(Frame(1, new SessionSnapshotEvent
        {
            Snapshot = AgentSessionProtocolCodecTests.Snapshot(),
        }));
        await connecting;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ConnectAsync(AgentSessionProtocolCodecTests.Open()));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(4, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(4, true)]
    public async Task ConnectAsync_SequenceGap_ClosesWithProtocolException(long sequence, bool observe)
    {
        var transport = new TestTransport();
        await using var client = await ConnectAsync(transport);
        var observations = new ConcurrentQueue<RemoteSessionFaultRecord>();
        client.FaultObservations = observe ? observations : null;
        var advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameReceived += (_, frame) =>
        {
            if (frame.Sequence == 2) advanced.TrySetResult();
        };
        await transport.ServerSendAsync(Frame(2, new BusyChangedEvent { IsBusy = false }));
        await advanced.Task;
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.UnexpectedlyDisconnected += (_, _) => disconnected.TrySetResult();
        await transport.ServerSendAsync(Frame(sequence, new BusyChangedEvent { IsBusy = true }));
        await disconnected.Task;
        Assert.Equal(2, client.LastAppliedCursor!.Value.Sequence);
        if (observe)
        {
            var fault = Assert.Single(observations);
            Assert.IsType<RemoteAgentProtocolException>(fault.Error);
            Assert.Equal("client-pump/admission", fault.Boundary);
            Assert.Equal(2, fault.Frame!.PrecedingCursor!.Value.Sequence);
            Assert.Equal(sequence, fault.Frame.Frame!.Sequence);
            Assert.Equal(fault.Frame.PrecedingEpoch, fault.Frame.Frame.RuntimeEpoch);
            Assert.False(fault.CancellationRequested);
        }
        else Assert.Empty(observations);
        RetainFault1792(observations);
        observations.Clear();
        client.FaultObservations = null;
    }

    [Fact]
    public async Task CreateQueueAsync_Connected_SerializesCommandAndAwaitsResult()
    {
        var transport = new TestTransport();
        await using var client = await ConnectAsync(transport);
        var commandId = Guid.NewGuid();
        var operation = client.CreateQueueAsync(new CreateAgentInputQueueRequest
        {
            Configuration = new AgentInputQueueConfiguration
            {
                Name = "later", Immediacy = AgentInputQueueImmediacy.Queue, Priority = 4,
            },
            CommandId = commandId, ExpectedRevision = 1,
        });
        var commandJson = await transport.ServerReadAsync();
        var command = Assert.IsType<CreateQueueCommand>(
            AgentSessionProtocolCodec.DeserializeCommand(commandJson));
        Assert.Equal(commandId, command.CommandId);
        var result = new AgentInputQueueCommandResult
        {
            CommandId = commandId, Status = AgentInputQueueCommandStatus.Applied,
            QueueId = "later-id", Revision = 2,
        };
        await transport.ServerSendAsync(Frame(2, new CommandCompletedEvent
        {
            CommandId = commandId,
            Result = JsonSerializer.SerializeToElement(result, AgentSessionProtocolCodec.Options),
        }, command.CorrelationId));
        Assert.Equal("later-id", (await operation).QueueId);
    }

    [Fact]
    public async Task RemoteAgentSessionException_WireError_ExposesOnlySafeFields()
    {
        var transport = new TestTransport();
        await using var client = await ConnectAsync(transport);
        var operation = client.InterruptAsync(Guid.NewGuid());
        var command = AgentSessionProtocolCodec.DeserializeCommand(await transport.ServerReadAsync());
        var correlation = command.CorrelationId;
        await transport.ServerSendAsync(Frame(2, new OperationErrorEvent
        {
            Error = new RemoteAgentOperationError
            {
                Code = "runtime-changed", Operation = "interrupt", IsRetryable = true,
                Message = "The runtime changed.", CorrelationId = correlation,
            },
        }, correlation));
        var error = await Assert.ThrowsAsync<RemoteAgentSessionException>(() => operation);
        Assert.Equal("runtime-changed", error.Code);
        Assert.Equal("interrupt", error.Operation);
        Assert.True(error.IsRetryable);
        Assert.Equal(correlation, error.CorrelationId);
        Assert.Equal("The runtime changed.", error.Message);
    }

    [Fact]
    public async Task RemoteAgentSessionClient_AttachTerminalFailure_PreservesCategoryAndDiagnosticId()
    {
        var transport = new TestTransport();
        await using var client = new RemoteAgentSessionClient(transport);
        var connecting = client.ConnectAsync(AgentSessionProtocolCodecTests.Open());
        var diagnosticId = Guid.NewGuid();

        // The owner answers the attach with a sanitized terminal frame carrying the same diagnostic
        // id it logged, instead of streaming the opening snapshot.
        await transport.ServerSendAsync(Frame(1, new SessionTerminalEvent
        {
            Reason = "not-found",
            CompletionState = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["code"] = "not-found",
                ["operation"] = "attach",
                ["retryable"] = false,
                ["message"] = "The agent session is unavailable.",
                ["correlation-id"] = diagnosticId,
            }),
        }, diagnosticId));

        var error = await Assert.ThrowsAsync<RemoteAgentSessionException>(() => connecting);
        // Wire category/operation survive instead of collapsing into a generic session-load reason.
        Assert.Equal("not-found", error.Code);
        Assert.Equal("attach", error.Operation);
        Assert.False(error.IsRetryable);
        Assert.Equal("The agent session is unavailable.", error.Message);
        // The owner's diagnostic id reaches the caller so loading logs can join owner diagnostics
        // rather than losing the correlation.
        Assert.Equal(diagnosticId, error.CorrelationId);
    }

    [Fact]
    public async Task MalformedOperationError_PendingRequest_FailsWithProtocolException()
    {
        var transport = new TestTransport();
        await using var client = await ConnectAsync(transport);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.UnexpectedlyDisconnected += (_, _) => disconnected.TrySetResult();
        var operation = client.InterruptAsync(Guid.NewGuid());
        var command = AgentSessionProtocolCodec.DeserializeCommand(await transport.ServerReadAsync());

        await transport.ServerSendAsync(Frame(2, new OperationErrorEvent
        {
            Error = new RemoteAgentOperationError
            {
                Code = "conflict", Operation = command.Type, IsRetryable = true,
                Message = "The queue changed before this command was applied.",
                CorrelationId = Guid.NewGuid(),
            },
        }, command.CorrelationId));
        await disconnected.Task;

        var error = await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => operation);
        Assert.Contains("mismatched correlation id", error.Message);
        Assert.True(transport.ChannelDisposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedCommandAcknowledgement_PendingRequest_FailsWithProtocolException(bool terminate)
    {
        var transport = new TestTransport();
        await using var client = await ConnectAsync(transport);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.UnexpectedlyDisconnected += (_, _) => disconnected.TrySetResult();
        var operation = terminate
            ? client.TerminateAsync(new TerminateAgentSessionRequest { CommandId = Guid.NewGuid(), Reason = "user-requested" })
            : client.InterruptAsync(Guid.NewGuid());
        var command = AgentSessionProtocolCodec.DeserializeCommand(await transport.ServerReadAsync());

        await transport.ServerSendAsync(Frame(2, new CommandCompletedEvent
        {
            CommandId = Guid.NewGuid(),
        }, command.CorrelationId));
        await disconnected.Task;

        var error = await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => operation);
        Assert.Contains("mismatched command id", error.Message);
        Assert.True(transport.ChannelDisposed);
    }

    [Fact]
    public async Task TerminateAsync_Connected_SerializesReasonAndAwaitsTerminal()
    {
        var transport = new TestTransport();
        await using var client = await ConnectAsync(transport);
        var commandId = Guid.NewGuid();
        var operation = client.TerminateAsync(new TerminateAgentSessionRequest
        {
            Reason = "user-requested", CommandId = commandId,
        });
        var command = Assert.IsType<TerminateSessionCommand>(
            AgentSessionProtocolCodec.DeserializeCommand(await transport.ServerReadAsync()));
        await transport.ServerSendAsync(Frame(2, new CommandCompletedEvent
        {
            CommandId = commandId,
        }, command.CorrelationId));
        Assert.False(operation.IsCompleted);
        await transport.ServerSendAsync(Frame(3, new SessionTerminalEvent
        {
            Reason = "user-requested",
            CompletionState = JsonDocument.Parse("""{"state":"completed"}""").RootElement.Clone(),
        }, Guid.NewGuid()));
        await operation;
    }

    [Fact]
    public async Task TerminalFrame_PendingNonTerminateCommand_FailsWithoutHanging()
    {
        var transport = new TestTransport();
        await using var client = await ConnectAsync(transport);
        var operation = client.SetContinueInBackgroundAsync(new SetAgentSessionRetentionRequest
        {
            ContinueInBackground = true,
            CommandId = Guid.NewGuid(),
        });
        _ = Assert.IsType<SetContinueInBackgroundCommand>(
            AgentSessionProtocolCodec.DeserializeCommand(await transport.ServerReadAsync()));

        await transport.ServerSendAsync(Frame(2, new SessionTerminalEvent
        {
            Reason = "runtime-stopped",
            CompletionState = JsonDocument.Parse("""{"state":"completed"}""").RootElement.Clone(),
        }, Guid.NewGuid()));

        await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => operation);
    }

    [Fact]
    public async Task DetachAsync_RepeatedCall_IsIdempotent()
    {
        var transport = new TestTransport();
        await using var client = await ConnectAsync(transport);
        await client.DetachAsync();
        await client.DetachAsync();
        Assert.IsType<DetachCommand>(
            AgentSessionProtocolCodec.DeserializeCommand(await transport.ServerReadAsync()));
        Assert.False(transport.ClientWrites.Reader.TryRead(out _));
    }

    private static async Task<RemoteAgentSessionClient> ConnectAsync(TestTransport transport)
    {
        var client = new RemoteAgentSessionClient(transport);
        var connecting = client.ConnectAsync(AgentSessionProtocolCodecTests.Open());
        await transport.ServerSendAsync(Frame(1, new SessionSnapshotEvent
        {
            Snapshot = AgentSessionProtocolCodecTests.Snapshot(),
        }));
        await connecting;
        return client;
    }

    private static JsonElement Frame(
        long sequence,
        AgentSessionServerEvent value,
        Guid? correlation = null,
        RuntimeEpoch? epoch = null,
        ReplayCursor? replayResetCursor = null)
        => AgentSessionProtocolCodec.SerializeFrame(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                epoch ?? AgentSessionProtocolCodecTests.Epoch(),
                sequence,
                correlation ?? Guid.NewGuid(),
                value) with
            {
                ReplayResetCursor = replayResetCursor,
            });

    private sealed class TestTransport : ITransport
    {
        private readonly TestMessageChannel channel = new();
        public Channel<JsonElement> ClientWrites => this.channel.ClientWrites;
        public JsonElement LastOpen { get; private set; }
        public bool ChannelDisposed => this.channel.Disposed;
        internal int ChannelDisposeCount => this.channel.DisposeCount;
        internal IMessageChannel Channel => this.channel;
        internal Action? BeforeChannelDispose { get => this.channel.BeforeDispose; set => this.channel.BeforeDispose = value; }
        public Task<IMessageChannel> ConnectToMessageChannelAsync(JsonElement request, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal("attach-agent-session", request.GetProperty("type").GetString());
            this.LastOpen = request.Clone();
            return Task.FromResult<IMessageChannel>(this.channel);
        }
        public Task<Stream> ConnectToStreamAsync(JsonElement request, CancellationToken ct = default)
            => throw new NotSupportedException();
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync()
        {
            this.Disposed = true;
            return ValueTask.CompletedTask;
        }
        public ValueTask ServerSendAsync(JsonElement value) => this.channel.ServerWrites.Writer.WriteAsync(value);
        public ValueTask<JsonElement> ServerReadAsync() => this.channel.ClientWrites.Reader.ReadAsync();
        public void CompleteServer() => this.channel.ServerWrites.Writer.TryComplete();
    }

    private sealed class TestMessageChannel : IMessageChannel
    {
        internal Action? BeforeDispose { get; set; }
        internal int DisposeCount { get; private set; }
        public bool Disposed { get; private set; }
        public Channel<JsonElement> ClientWrites { get; } = Channel.CreateUnbounded<JsonElement>();
        public Channel<JsonElement> ServerWrites { get; } = Channel.CreateUnbounded<JsonElement>();
        public ChannelWriter<JsonElement> Writer => this.ClientWrites.Writer;
        public ChannelReader<JsonElement> Reader => this.ServerWrites.Reader;
        public ValueTask DisposeAsync()
        {
            this.DisposeCount++;
            this.BeforeDispose?.Invoke();
            this.Disposed = true;
            this.ClientWrites.Writer.TryComplete();
            this.ServerWrites.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
