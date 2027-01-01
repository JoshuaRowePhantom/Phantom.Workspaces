using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using AgentSchema;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Moq;
using System.Collections.ObjectModel;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Data;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Echo;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.AgentSessions;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Transport;
using Phantom.Workspaces.Transport.Tests.Infrastructure;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionMain_FixtureRetirementWaitsForPhysicalMainOwnerBeforeFencingRuntime(bool reverse)
    {
        var reporter = TestContext.Current.TestOutputHelper
            ?? throw new InvalidOperationException("The retirement test requires captured output.");
        await using var wire = await CanonicalRecoveryWire.CreateAsync(reporter.WriteLine);
        wire.UseReverse = reverse;
        var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        var owner = Assert.IsType<ProductionRecoveryFixture>(fixture.Owner);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drainEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.BeforeMainOwnerDrain = () => drainEntered.TrySetResult();
        owner.Observed.BeforeMainRetirementReceiptAsync = async () =>
        {
            entered.TrySetResult();
            await released.Task;
        };
        Task? retirement = null;
        Task? remoteRetirement = null;
        try
        {
            await fixture.Remote.DrainAdmittedFramesAsync();
            remoteRetirement = fixture.Remote.DisposeAsync().AsTask();
            await entered.Task;
            await remoteRetirement;
            retirement = fixture.DisposeAsync().AsTask();
            if (!reverse) await drainEntered.Task;
            Assert.False(retirement.IsCompleted);
            Assert.False(fixture.Runtime.IsFenced);
        }
        finally
        {
            released.TrySetResult();
            if (remoteRetirement is not null) await remoteRetirement;
            await (retirement ?? fixture.DisposeAsync().AsTask());
        }
        Assert.True(owner.Observed.MainOwner.Retired.IsCompletedSuccessfully);
        Assert.True(fixture.Runtime.IsFenced);
        Assert.Equal(0, fixture.Runtime.MainDeliveryOwnership.Records);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionCanonicalRecovery_CoveredReplayRenewsRetainedRootWithExactResetCursor(bool reverse)
    {
        var reporter = TestContext.Current.TestOutputHelper
            ?? throw new InvalidOperationException("The replay renewal test requires captured output.");
        await using var wire = await CanonicalRecoveryWire.CreateAsync(reporter.WriteLine);
        wire.UseReverse = reverse;
        wire.ReuseMainTransport = true;
        IMessageChannel? main = null;
        wire.WrapOpened = (request, channel) =>
        {
            if (request.GetProperty("type").GetString() == "attach-agent-session") main = channel;
            return Task.FromResult(channel);
        };
        var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        var cuts = new ConcurrentQueue<RemoteAgentSessionLease.SnapshotReplayCut>();
        var snapshots = new ConcurrentQueue<AgentSessionServerFrame>();
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Client.FaultObservations = new();
        Exception? primary = null;
        List<Exception> cleanup = [];
        void Observe(object? sender, AgentSessionServerFrame frame)
        {
            if (frame.Type != "session-snapshot") return;
            snapshots.Enqueue(frame);
            admitted.TrySetResult();
        }
        void ObserveLoss(object? sender, EventArgs args)
        {
            if (fixture.Client.FaultObservations.Any(fault => fault.Boundary == "client-pump/admission"))
                rejected.TrySetResult();
        }
        fixture.Client.FrameReceived += Observe;
        fixture.Client.UnexpectedlyDisconnected += ObserveLoss;
        try
        {
            await output.AttachDisplayHistoryAsync(fixture.Source);
            await output.DisplayHistoryHydrated;
            var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
            var snapshot = source.Snapshot;
            var slots = output.HistorySlots.ToArray();
            var cursor = Assert.IsType<ReplayCursor>(fixture.Client.LastAppliedCursor);
            fixture.Runtime.Replay.Append(Guid.NewGuid(), new ProjectionCheckpointEvent());
            var replay = fixture.Runtime.Replay.ReadAfter(cursor);
            Assert.True(replay.IsCovered);
            Assert.NotEmpty(replay.Frames);
            fixture.Runtime.ReplayCutObserved = cuts.Enqueue;
            await Assert.IsAssignableFrom<IMessageChannel>(main).DisposeAsync();
            Assert.Same(admitted.Task, await Task.WhenAny(admitted.Task, rejected.Task));
            await fixture.Remote.DrainReconnectAsync();
            await fixture.Remote.DrainCanonicalRecoveryAsync();
            await output.DrainHistoryAsync();
            Assert.DoesNotContain(fixture.Client.FaultObservations,
                fault => fault.Boundary == "client-pump/admission");
            var cut = Assert.Single(cuts);
            Assert.True(cut.IsCovered);
            Assert.Equal(cursor, cut.Cursor);
            var replacement = Assert.Single(snapshots);
            Assert.Equal(cursor, replacement.ReplayResetCursor);
            Assert.True(replacement.Sequence > cursor.Sequence + 1);
            Assert.Same(snapshot, source.Snapshot);
            Assert.Equal(slots.Length, output.HistorySlots.Count);
            for (var index = 0; index < slots.Length; index++)
                Assert.Same(slots[index], output.HistorySlots[index]);
        }
        catch (Exception error) { primary = error; }
        finally
        {
            fixture.Client.FrameReceived -= Observe;
            fixture.Client.UnexpectedlyDisconnected -= ObserveLoss;
            try
            {
                output.Dispose();
                await output.HistoryProjectionSettled;
            }
            catch (Exception error) { cleanup.Add(error); }
            try { await fixture.DisposeAsync(); }
            catch (Exception error) { cleanup.Add(error); }
        }
        if (primary is not null && cleanup.Count == 0)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(primary);
        if (primary is not null) cleanup.Insert(0, primary);
        if (cleanup.Count > 0)
            throw new AggregateException("Covered replay renewal or actual fixture retirement failed.", cleanup);
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task ProductionMain_RetiringCarrierFencesSignedQueryControlBeforePhysicalSend()
    {
        var reporter = TestContext.Current.TestOutputHelper
            ?? throw new InvalidOperationException("The carrier fence test requires captured output.");
        await using var wire = await CanonicalRecoveryWire.CreateAsync(reporter.WriteLine);
        wire.ReuseMainTransport = true;
        IMessageChannel? main = null;
        var issuedQuery = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.WrapOpened = (request, channel) =>
        {
            if (request.GetProperty("type").GetString() == "attach-agent-session") main = channel;
            if (request.GetProperty("type").GetString() == "retire-agent-canonical-control")
                issuedQuery.TrySetResult(request.Clone());
            return Task.FromResult(channel);
        };
        await using var fixture = await ControlRecoveryFixture.CreateAsync(wire, production: true);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(fixture.Source);
        await output.DisplayHistoryHydrated;
        var originalSlots = output.HistorySlots.ToArray();
        var template = await issuedQuery.Task;
        var query = template.GetProperty("carrier").Deserialize<CanonicalReplayRetirementRequest>(AgentSessionProtocolCodec.Options)!;
        var read = template.GetProperty("request").Deserialize<CanonicalReplayRetirementRequest>(AgentSessionProtocolCodec.Options)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.MainHttpTransport.BeforeRecoveryControlSendAsync = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var oldMain = Assert.IsAssignableFrom<IMessageChannel>(main);
        var control = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(oldMain).RecoverAsync(Guid.NewGuid(),
            JsonSerializer.SerializeToElement(new
            {
                type = "retire-canonical-query", request = new CanonicalQueryRetirementBatch(query, read),
            }, AgentSessionProtocolCodec.Options), CancellationToken.None);
        Task? retirement = null;
        try
        {
            await entered.Task;
            retirement = oldMain.DisposeAsync().AsTask();
            Assert.Same(retirement, oldMain.DisposeAsync().AsTask());
            Assert.False(retirement.IsCompleted);
            Assert.False(control.IsCompleted);
            release.TrySetResult();
            var result = (await control).Deserialize<CanonicalQueryRetirementResult>(AgentSessionProtocolCodec.Options)!;
            Assert.Null(result.Error);
            Assert.Equal(query.Ticket, Assert.IsType<MessageChannelRecoveryReceipt>(result.Query).Ticket);
            Assert.Equal(read.Ticket, Assert.IsType<MessageChannelRecoveryReceipt>(result.Read).Ticket);
            await retirement;
            await fixture.Remote.ReconnectNowAsync(TestContext.Current.CancellationToken);
            await fixture.Remote.DrainCanonicalRecoveryAsync();
            await output.DrainHistoryAsync();
            Assert.Equal(originalSlots.Length, output.HistorySlots.Count);
            for (var index = 0; index < originalSlots.Length; index++)
                Assert.Same(originalSlots[index], output.HistorySlots[index]);
        }
        finally
        {
            release.TrySetResult();
            wire.MainHttpTransport.BeforeRecoveryControlSendAsync = null;
            await control;
            if (retirement is not null) await retirement;
            output.Dispose();
            await output.HistoryProjectionSettled;
        }
    }

    [AvaloniaFact(Timeout = 30000)]
    public Task ProductionReverse_NoFutureCarrierRetainsExactUnprovenQueryAndDrainsOutput()
        => this.ExerciseNoFutureCarrierAsync(production: true, reverse: true);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, 0, false)]
    [InlineData(true, 0, false)]
    [InlineData(true, 0, true)]
    [InlineData(true, 3, false)]
    public Task ProductionMain_LostQueryRetainsExactCanonicalOwners(
        bool loseOpen, int supersession, bool delayedOpen)
        => this.ExerciseOwnedQueryRecoveryAsync(loseOpen, supersession, delayedOpen, production: true);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false, 3, false)]
    [InlineData(true, false, 3, false)]
    [InlineData(true, true, 3, false)]
    [InlineData(true, false, 4, false)]
    [InlineData(false, false, 4, false)]
    [InlineData(true, false, 4, true)]
    [InlineData(true, false, 6, false)]
    public Task ProductionReverse_LostQueryRetainsExactCanonicalOwners(
        bool loseOpen, bool delayedOpen, int supersession, bool loseControlReply)
        => this.ExerciseOwnedQueryRecoveryAsync(loseOpen, supersession, delayedOpen, production: true, reverse: true,
            loseControlReply: loseControlReply);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionMain_ConcurrentDirectOwnerDisposalJoinsInFlightRetirement(bool physicalTransport)
    {
        var reporter = TestContext.Current.TestOutputHelper
            ?? throw new InvalidOperationException("The disposal test requires captured output.");
        await using var wire = await CanonicalRecoveryWire.CreateAsync(reporter.WriteLine);
        await using var fixture = await ControlRecoveryFixture.CreateAsync(wire, production: true);
        var detachEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transportEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transportRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.BeforeClientSendAsync = async frame =>
        {
            if (frame.Type == TransportFrame.Types.ChannelMessage && frame.Payload is { } payload &&
                AgentSessionProtocolCodec.DeserializeCommand(payload) is DetachCommand)
            {
                detachEntered.TrySetResult();
                await detachRelease.Task;
            }
            if (frame.Type == TransportFrame.Types.TransportClose)
            {
                transportEntered.TrySetResult();
                await transportRelease.Task;
            }
        };
        var remoteRetirement = fixture.Remote.DisposeAsync().AsTask();
        Task? transportRetirement = null;
        try
        {
            await detachEntered.Task;
            if (physicalTransport)
            {
                transportRetirement = wire.MainHttpTransport.DisposeAsync().AsTask();
                detachRelease.TrySetResult();
                await transportEntered.Task;
                Assert.False(transportRetirement.IsCompleted);
                Assert.Same(transportRetirement, wire.MainHttpTransport.DisposeAsync().AsTask());
                Assert.False(wire.MainHttpTransport.DisposeAsync().IsCompleted);
            }
            else
            {
                Assert.False(remoteRetirement.IsCompleted);
                var clientRetirement = fixture.Client.DisposeAsync().AsTask();
                Assert.False(clientRetirement.IsCompleted);
                Assert.Same(clientRetirement, fixture.Client.DisposeAsync().AsTask());
            }
        }
        finally
        {
            detachRelease.TrySetResult();
            transportRelease.TrySetResult();
            await remoteRetirement;
            if (transportRetirement is not null) await transportRetirement;
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionMain_QueryOwnerCancellationFailureWaitsForActualDrainAndRetainsFailedTicket(bool reverse)
    {
        var reporter = TestContext.Current.TestOutputHelper
            ?? throw new InvalidOperationException("The query failure test requires captured output.");
        var wire = await CanonicalRecoveryWire.CreateAsync(reporter.WriteLine);
        wire.UseReverse = reverse;
        var fixture = await ControlRecoveryFixture.CreateAsync(wire, production: true);
        var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        var writeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var issuedQuery = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedOwner = new TaskCompletionSource<CanonicalRetirementQueryHandle>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidDataException("synthetic actual query cancellation callback failure");
        IMessageChannel? main = null;
        IMessageChannel? queryChannel = null;
        Task? graph = null;
        Exception? primary = null;
        List<Exception> cleanup = [];
        var injectFailure = false;
        Guid replayRead = Guid.Empty;
        wire.WrapOpened = (request, channel) =>
        {
            if (request.GetProperty("type").GetString() == "attach-agent-session") main = channel;
            if (request.GetProperty("type").GetString() == "read-agent-canonical-changes")
                replayRead = request.GetProperty("request").Deserialize<CanonicalReplayControlRequest>(
                    AgentSessionProtocolCodec.Options)!.Identity.CommandId;
            return Task.FromResult(channel);
        };
        wire.WrapLease = (request, owner) =>
        {
            if (request.GetProperty("type").GetString() == "retire-agent-canonical-control")
            {
                if (request.GetProperty("request").Deserialize<CanonicalReplayRetirementRequest>(
                    AgentSessionProtocolCodec.Options)!.Identity.CommandId == replayRead)
                    issuedQuery.TrySetResult(request.Clone());
                if (injectFailure) failedOwner.TrySetResult(Assert.IsType<CanonicalRetirementQueryHandle>(owner));
            }
            return owner;
        };
        wire.WrapServerControlChannel = (request, channel) =>
            injectFailure && request.GetProperty("type").GetString() == "retire-agent-canonical-control"
                ? new QueryCancellationFailureChannel(channel, writeEntered, cancelled, release, cleanupFailure) : channel;
        try
        {
            var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
            await output.AttachDisplayHistoryAsync(source);
            await output.DisplayHistoryHydrated;
            graph = output.GraphRetirement;
            await fixture.ReconnectWithChangesAsync(() =>
                fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("baseline")] }));
            await fixture.Remote.DrainCanonicalRecoveryAsync();
            var template = await issuedQuery.Task;
            var read = template.GetProperty("request").Deserialize<CanonicalReplayRetirementRequest>(
                AgentSessionProtocolCodec.Options)!;
            var original = template.GetProperty("carrier").Deserialize<CanonicalReplayRetirementRequest>(
                AgentSessionProtocolCodec.Options)!;
            var ticket = original.Ticket with { Slot = 7, Generation = 100, AllocationId = Guid.NewGuid() };
            var query = original with { Identity = original.Identity with { CommandId = ticket.AllocationId }, Ticket = ticket };
            var properties = template.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
            properties["carrier"] = JsonSerializer.SerializeToElement(query, AgentSessionProtocolCodec.Options);
            properties[MessageChannelRecoveryTicket.RequestProperty] = JsonSerializer.SerializeToElement(ticket);
            properties["transport-retirement-response"] = JsonSerializer.SerializeToElement(false);
            injectFailure = true;
            queryChannel = await wire.OpenAsync(JsonSerializer.SerializeToElement(properties), CancellationToken.None);
            await writeEntered.Task;
            var owner = await failedOwner.Task;
            var addressedRetirement = queryChannel.DisposeAsync().AsTask();
            await cancelled.Task;
            var ownerRetirement = owner.DisposeAsync().AsTask();
            Assert.Same(ownerRetirement, owner.DisposeAsync().AsTask());
            Assert.False(ownerRetirement.IsCompleted);
            Assert.False(addressedRetirement.IsCompleted);
            Assert.Same(addressedRetirement, queryChannel.DisposeAsync().AsTask());
            var carrier = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(main);
            var parentRecovery = carrier.RecoverAsync(Guid.NewGuid(), JsonSerializer.SerializeToElement(new
            {
                type = "retire-canonical-query", request = new CanonicalQueryRetirementBatch(query, read),
            }, AgentSessionProtocolCodec.Options), CancellationToken.None);
            await wire.RecoveryControlEntered.Task;
            Assert.False(parentRecovery.IsCompleted);
            release.TrySetResult();
            var actualFailure = Assert.IsType<AggregateException>(await Record.ExceptionAsync(() => ownerRetirement));
            Assert.All(actualFailure.Flatten().InnerExceptions, error => Assert.Same(cleanupFailure, error));
            Assert.IsType<TransportException>(await Record.ExceptionAsync(() => addressedRetirement));
            Assert.False(queryChannel.Reader.TryRead(out _));
            queryChannel = null;
            var result = (await parentRecovery).Deserialize<CanonicalQueryRetirementResult>(AgentSessionProtocolCodec.Options)!;
            Assert.Null(result.Query);
            Assert.Null(result.Read);
            Assert.Equal("canonical-retirement-failed", result.Error?.Code);
            Assert.Equal(ticket.AllocationId, result.Error?.CorrelationId);
            var scope = wire.Registry.RecoveryRegistry.GetScope(ticket.ScopeId);
            var scopeFailure = Assert.IsType<AggregateException>(await Record.ExceptionAsync(() => scope.DisposeAsync().AsTask()));
            Assert.All(scopeFailure.Flatten().InnerExceptions, error => Assert.Same(cleanupFailure, error));
            Assert.Same(scope, wire.Registry.RecoveryRegistry.GetScope(ticket.ScopeId));
        }
        catch (Exception error) { primary = error; }
        finally
        {
            release.TrySetResult();
            async Task Drain(Func<ValueTask> retire)
            {
                var failure = await Record.ExceptionAsync(() => retire().AsTask());
                if (failure is not null) cleanup.Add(failure);
            }
            if (queryChannel is not null) await Drain(queryChannel.DisposeAsync);
            output.Dispose();
            await Drain(() => new(output.HistoryProjectionSettled));
            await Drain(fixture.DisposeAsync);
            await Drain(wire.DisposeAsync);
        }
        if (primary is not null)
            throw new AggregateException("The production query failure regression or cleanup failed.", [primary, .. cleanup]);
        Assert.NotEmpty(cleanup);
        foreach (var error in cleanup.SelectMany(error => error is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions : [error]))
        {
            if (error is RemoteAgentSessionException remote)
            {
                Assert.Equal("internal-error", remote.Code);
                Assert.Equal("release-display-root", remote.Operation);
            }
            else Assert.Same(cleanupFailure, error);
        }
        Assert.True(graph!.IsCompletedSuccessfully);
        Assert.Equal(0, output.PendingBytes);
        Assert.Equal(0, output.PendingRecords);
    }

    private sealed class QueryCancellationFailureChannel(IMessageChannel inner, TaskCompletionSource entered,
        TaskCompletionSource cancelled, TaskCompletionSource release, Exception cleanupFailure)
        : IMessageChannel, IMessageChannelRecoveryServer
    {
        public ChannelReader<JsonElement> Reader => inner.Reader;
        public ChannelWriter<JsonElement> Writer { get; } = new FailingWriter(inner.Writer, entered, cancelled, release, cleanupFailure);
        public MessageChannelRecoveryRegistry? RecoveryRegistry => (inner as IMessageChannelRecoveryServer)?.RecoveryRegistry;
        public bool SupportsRecoveryControl => (inner as IMessageChannelRecoveryServer)?.SupportsRecoveryControl == true;
        public ValueTask DisposeAsync() => inner.DisposeAsync();

        private sealed class FailingWriter(ChannelWriter<JsonElement> inner, TaskCompletionSource entered,
            TaskCompletionSource cancelled, TaskCompletionSource release, Exception cleanupFailure) : ChannelWriter<JsonElement>
        {
            public override bool TryWrite(JsonElement item) => false;
            public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
                => inner.WaitToWriteAsync(cancellationToken);
            public override async ValueTask WriteAsync(JsonElement item, CancellationToken cancellationToken = default)
            {
                using var registration = cancellationToken.Register(() =>
                {
                    cancelled.TrySetResult();
                    throw cleanupFailure;
                });
                entered.TrySetResult();
                await release.Task;
                cancellationToken.ThrowIfCancellationRequested();
                await inner.WriteAsync(item, cancellationToken);
            }
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionMain_SignedQueryAndParentControlReauthorizePersistedCallerProfile(bool reverse)
    {
        var reporter = TestContext.Current.TestOutputHelper
            ?? throw new InvalidOperationException("The policy test requires captured output.");
        await using var wire = await CanonicalRecoveryWire.CreateAsync(reporter.WriteLine);
        wire.UseReverse = reverse;
        var issuedQuery = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        IMessageChannel? main = null;
        Guid replayRead = Guid.Empty;
        wire.WrapLease = (request, owner) =>
        {
            if (request.GetProperty("type").GetString() == "retire-agent-canonical-control" &&
                request.GetProperty("request").Deserialize<CanonicalReplayRetirementRequest>(
                    AgentSessionProtocolCodec.Options)!.Identity.CommandId == replayRead)
                issuedQuery.TrySetResult(request.Clone());
            return owner;
        };
        wire.WrapOpened = (request, channel) =>
        {
            if (request.GetProperty("type").GetString() == "attach-agent-session") main = channel;
            if (request.GetProperty("type").GetString() == "read-agent-canonical-changes")
                replayRead = request.GetProperty("request").Deserialize<CanonicalReplayControlRequest>(
                    AgentSessionProtocolCodec.Options)!.Identity.CommandId;
            return Task.FromResult(channel);
        };
        await using var fixture = await ControlRecoveryFixture.CreateAsync(wire, production: true);
        var production = Assert.IsType<ProductionRecoveryFixture>(fixture.Owner);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        var graph = output.GraphRetirement;
        var slots = output.HistorySlots.ToArray();
        var page = await source.ReadDisplayHistoryAsync(new() { Snapshot = source.Snapshot });
        var bodyReference = Assert.Single(page.Messages.SelectMany(row => row.ToolPayloads));
        await fixture.ReconnectWithChangesAsync(() =>
        {
            using var batch = AgentChatProjectionBatch.Begin();
            fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("authorized")] });
        });
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        await output.DrainHistoryAsync();
        var template = await issuedQuery.Task;
        var read = template.GetProperty("request").Deserialize<CanonicalReplayRetirementRequest>(
            AgentSessionProtocolCodec.Options)!;
        var originalQuery = template.GetProperty("carrier").Deserialize<CanonicalReplayRetirementRequest>(
            AgentSessionProtocolCodec.Options)!;
        CanonicalReplayRetirementRequest Query(long generation)
        {
            var ticket = originalQuery.Ticket with { Slot = 7, Generation = generation, AllocationId = Guid.NewGuid() };
            return originalQuery with
            {
                Identity = originalQuery.Identity with { CommandId = ticket.AllocationId }, Ticket = ticket,
            };
        }
        JsonElement Request(CanonicalReplayRetirementRequest query)
        {
            var properties = template.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
            properties["carrier"] = JsonSerializer.SerializeToElement(query, AgentSessionProtocolCodec.Options);
            properties[MessageChannelRecoveryTicket.RequestProperty] = JsonSerializer.SerializeToElement(query.Ticket);
            return JsonSerializer.SerializeToElement(properties);
        }
        async Task<CanonicalQueryRetirementResult> Recover(CanonicalReplayRetirementRequest query)
        {
            var carrier = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(main);
            var response = await carrier.RecoverAsync(Guid.NewGuid(), JsonSerializer.SerializeToElement(new
            {
                type = "retire-canonical-query", request = new CanonicalQueryRetirementBatch(query, read),
            }, AgentSessionProtocolCodec.Options), CancellationToken.None);
            return response.Deserialize<CanonicalQueryRetirementResult>(AgentSessionProtocolCodec.Options)!;
        }
        try
        {
            await production.SetCallerAuthorizationAsync(allowed: false);
            var denied = Query(100);
            await using (var query = await wire.OpenAsync(Request(denied), CancellationToken.None))
            {
                var frame = AgentSessionProtocolCodec.DeserializeFrame(await query.Reader.ReadAsync());
                var terminal = Assert.IsType<SessionTerminalEvent>(
                    AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame));
                Assert.Equal("not-found", terminal.Reason);
                Assert.False(terminal.CompletionState.GetProperty("retryable").GetBoolean());
            }
            var rejectedControl = await Recover(denied);
            Assert.Null(rejectedControl.Query);
            Assert.Null(rejectedControl.Read);
            Assert.Equal("canonical-retirement-failed", rejectedControl.Error?.Code);
            Assert.Equal(denied.Ticket.AllocationId, rejectedControl.Error?.CorrelationId);

            await production.SetCallerAuthorizationAsync(allowed: true);
            var permitted = Query(101);
            await using (var query = await wire.OpenAsync(Request(permitted), CancellationToken.None))
            {
                var response = (await query.Reader.ReadAsync()).Deserialize<CanonicalReplayControlMessage>(
                    AgentSessionProtocolCodec.Options)!;
                Assert.Null(response.Error);
                Assert.Equal(read.Identity, response.Identity);
                var receipt = response.Result!.Value.Deserialize<MessageChannelRecoveryReceipt>()!;
                Assert.Equal(read.Ticket, receipt.Ticket);
            }
            var recovered = await Recover(permitted);
            Assert.Null(recovered.Error);
            Assert.Equal(permitted.Ticket, recovered.Query?.Ticket);
            Assert.Equal(read.Ticket, recovered.Read?.Ticket);
            Assert.Same(source, fixture.Source);
            Assert.Same(graph, output.GraphRetirement);
            Assert.Equal(["authorized", "", "last"], (await output.CaptureCanonicalDisplayHistoryAsync())
                .Select(item => string.Concat(item.Contents.OfType<TextContent>().Select(text => text.Text))));
            for (var index = 0; index < slots.Length; index++)
            {
                Assert.Same(slots[index], output.HistorySlots[index]);
                Assert.Same(slots[index].Model, output.HistorySlots[index].Model);
                Assert.Same(slots[index].Group, output.HistorySlots[index].Group);
            }
            var body = Assert.IsType<FunctionCallContent>(await source.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = source.Snapshot.AgentSessionId, Payload = bodyReference,
            }));
            Assert.Equal("call", body.CallId);
            Assert.Equal(new string('x', 8192),
                JsonSerializer.SerializeToElement(body.Arguments).GetProperty("complete").GetString());
        }
        finally { await production.SetCallerAuthorizationAsync(allowed: true); }
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    private sealed record ControlRecoveryFixture(
        IAsyncDisposable Owner,
        RemoteAgentChat Remote,
        RemoteAgentSessionClient Client,
        RemoteAgentSessionLease Runtime,
        AgentChatHistoryCollection History,
        Func<RemoteAgentSessionLease> CurrentRuntime,
        Func<CheckpointingRootWriter> CurrentWriter,
        Func<int> MainConnectionCount,
        ConcurrentQueue<CanonicalReplayControlRequest> ControlRequests,
        Func<Action, Task> ReconnectWithChangesAsync,
        Func<Task> ReconnectAcrossReplayGapAsync,
        Func<Task> ReconnectAcrossParentLossAsync,
        Func<bool, Task> ReconnectCarrierUnderPressureAsync,
        Func<Action<AgentChatHistoryCollection>, Task> ReplaceEpochAsync) : IAsyncDisposable
    {
        internal IAgentChatPresentationSource Source =>
            Assert.IsAssignableFrom<IAgentChatPresentationSource>(this.Remote.GetService(typeof(IAgentChatPresentationSource)));
        public ValueTask DisposeAsync() => this.Owner.DisposeAsync();

        internal static async Task<ControlRecoveryFixture> CreateAsync(CanonicalRecoveryWire wire, bool production)
        {
            if (production) return await ProductionRecoveryFixture.CreateAsync(wire);
            var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire, realMain: true);
            return new(fixture, fixture.Remote, fixture.Client, fixture.Runtime, fixture.History,
                fixture.CurrentRuntime, fixture.CurrentWriter, fixture.MainConnectionCount, fixture.ControlRequests,
                fixture.ReconnectWithChangesAsync, fixture.ReconnectAcrossReplayGapAsync,
                fixture.ReconnectAcrossReplayGapAsync,
                _ => throw new NotSupportedException("Pressure turnover requires the production fixture."),
                fixture.ReplaceEpochAsync);
        }
    }

    private sealed class ObservedReverseRegistration(IMessageChannel inner, CanonicalRecoveryWire wire) : IMessageChannel
    {
        public object AdmissionIdentity => inner.AdmissionIdentity;
        public ChannelReader<JsonElement> Reader { get; } = new ObservedReader(inner.Reader, wire);
        public ChannelWriter<JsonElement> Writer { get; } = new ObservedWriter(inner.Writer, wire);
        public ValueTask DisposeAsync() => inner.DisposeAsync();

        private sealed class ObservedReader(ChannelReader<JsonElement> inner, CanonicalRecoveryWire wire)
            : ChannelReader<JsonElement>
        {
            public override Task Completion => inner.Completion;
            public override bool TryRead(out JsonElement item)
            {
                while (inner.TryRead(out item))
                {
                    wire.ObserveTransportFrame(item);
                    if (wire.DropClientFrame?.Invoke(item) != true) return true;
                }
                return false;
            }
            public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
                => inner.WaitToReadAsync(cancellationToken);
        }

        private sealed class ObservedWriter(ChannelWriter<JsonElement> inner, CanonicalRecoveryWire wire)
            : ChannelWriter<JsonElement>
        {
            public override bool TryComplete(Exception? error = null) => inner.TryComplete(error);
            public override bool TryWrite(JsonElement item)
            {
                if ((wire.BeforeReverseServerFrameAsync is not null || wire.BeforeServerFrameAsync is not null) &&
                    item.GetProperty("type").GetString() == "channel-recovery-result")
                    throw new InvalidOperationException("Observed recovery replies require the asynchronous writer.");
                if (!inner.TryWrite(item)) return false;
                wire.ObserveTransportFrame(item);
                wire.AfterServerFrame?.Invoke(item);
                return true;
            }
            public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
                => inner.WaitToWriteAsync(cancellationToken);
            public override async ValueTask WriteAsync(JsonElement item, CancellationToken cancellationToken = default)
            {
                if (wire.BeforeServerFrameAsync is { } beforeFrame &&
                    !await beforeFrame(item, cancellationToken)) return;
                if (wire.BeforeReverseServerFrameAsync is { } observe &&
                    !await observe(item, cancellationToken)) return;
                await inner.WriteAsync(item, cancellationToken);
                wire.ObserveTransportFrame(item);
                wire.AfterServerFrame?.Invoke(item);
            }
        }
    }

    private sealed class ProductionRecoveryFixture : IAsyncDisposable
    {
        internal InMemoryAgentPersistenceStore Store { get; }
        internal ProductionRecoveryListener Observed => this.observed;
        internal Action? BeforeMainOwnerDrain { get; set; }
        internal Task DrainReverseRecoveryControlsAsync()
            => this.reverseHub?.ExecutorDispatcher.DrainRecoveryControlsAsync() ?? Task.CompletedTask;
        private const string User = "11111111-1111-1111-1111-111111111111";
        private const string OwnerProfile = "22222222-2222-2222-2222-222222222222";
        private const string CallerProfile = "33333333-3333-3333-3333-333333333333";
        private const string Manifest = "66666666-6666-6666-6666-666666666666";
        private const string Session = "production-canonical-session";
        private readonly CanonicalRecoveryWire wire;
        private readonly ValidatingEntitySeedFixture seed;
        private readonly AgentChatFactory chatFactory;
        private readonly RunningAgentChatTable table;
        private readonly RemoteAgentSessionRuntimeRegistry registry;
        private readonly RemoteAgentSessionHost host;
        private readonly DataAccessAgentSessionRuntimeHostFactory runtimeFactory;
        private readonly AgentSessionTransportListener listener;
        private readonly ProductionRecoveryListener observed;
        private readonly TransportPeerIdentityProvider peerIdentities = new();
        private readonly ConcurrentBag<ITransport> reverseConnections = [];
        private readonly ConcurrentDictionary<Guid, ITransport> reverseControls = [];
        private HubRelayHarness? reverseHub;
        private readonly ConcurrentDictionary<string, (ITransport Parent, IMessageChannel? Channel)> reverseMains = new(StringComparer.Ordinal);
        private readonly Lazy<Task> retirement;
        private RemoteAgentChat remote = null!;
        private RemoteAgentSessionClient client = null!;
        private RemoteAgentSessionLease runtime = null!;
        private RunningAgentChatLease? normalRemoteLease;
        private JsonElement sessionEntity;

        private ProductionRecoveryFixture(CanonicalRecoveryWire wire, ValidatingEntitySeedFixture seed,
            InMemoryAgentPersistenceStore persistence, Func<IChatClient, IChatClient>? decorateProvider = null)
        {
            this.wire = wire;
            this.seed = seed;
            this.Store = persistence;
            var data = seed.DataAccessLayer;
            IChatClient provider = new EchoChatClient();
            var services = new AgentServices { ChatClientOverride = decorateProvider?.Invoke(provider) ?? provider };
            this.chatFactory = new(persistence, services, TaskScheduler.Default);
            this.table = new(this.chatFactory, new AgentSessionRuntimeContextFactory(null));
            this.registry = new(TimeProvider.System);
            var factory = new DataAccessAgentSessionRuntimeHostFactory(data, this.table,
                new AgentSessionRuntimeContextFactory(null), hostServices: services);
            this.runtimeFactory = factory;
            this.host = new(new AgentSessionAttachAuthorizer(data, this.registry), this.registry, factory);
            var identities = this.peerIdentities;
            this.listener = new(this.host, identities);
            this.observed = new(this.listener, identities, wire);
            wire.Registry.Register(this.observed);
            wire.AuthenticatedServerPeer = new()
            {
                AuthenticationScheme = "synthetic-loopback-bearer", StablePeerId = "canonical-caller",
                UserEntityId = User, UserComputerProfileEntityId = CallerProfile,
            };
            this.retirement = new(this.RetireAsync);
        }

        internal static async Task<ControlRecoveryFixture> CreateAsync(CanonicalRecoveryWire wire, ChatMessage[]? messages = null,
            bool mainAdmissionCredit = false, bool interactionControl = false,
            Func<IChatClient, IChatClient>? decorateProvider = null, bool boundedHistory = true,
            bool normalProductionRequests = false, Func<RemoteAgentSessionLease, Task>? prepareRuntime = null)
        {
            var seed = await ValidatingEntitySeedFixture.CreateAsync(TestContext.Current.CancellationToken);
            var session = AgentSessionEntityFactory.CreateEntityData(new()
            {
                AgentDefinitionEntityId = new EntityId(Manifest), AgentDisplayName = "Synthetic canonical recovery",
                AgentSessionId = Session, AgentSessionNames = [new EntityName("tests", Session)],
                CurrentTime = DateTimeOffset.UtcNow, ComputerName = "CANONICAL-OWNER",
                HostProfileEntityId = new EntityId(OwnerProfile), OwnershipGeneration = 1,
                ContinueInBackground = true,
            });
            await seed.SeedManyValidAsync(
            [
                JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["entity-id"] = User, ["entity-types"] = new[] { "entity", "user" },
                    ["names"] = new[] { new[] { "users", "username", "canonical-recovery" } },
                }),
                JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["entity-id"] = "77777777-7777-7777-7777-777777777777", ["entity-types"] = new[] { "entity", "user" },
                    ["names"] = new[] { new[] { "users", "username", "other-canonical-recovery" } },
                }),
                Computer("44444444-4444-4444-4444-444444444444", "CANONICAL-OWNER"),
                Computer("55555555-5555-5555-5555-555555555555", "CANONICAL-CALLER"),
                Profile(OwnerProfile, "CANONICAL-OWNER"), Profile(CallerProfile, "CANONICAL-CALLER"),
                JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["entity-id"] = Manifest, ["entity-types"] = new[] { "entity", "agent-manifest" },
                    ["names"] = new[] { new[] { "tests", "manifests", "canonical-recovery" } },
                    ["display-name"] = new { @default = "Synthetic canonical recovery" },
                    ["manifest"] = new
                    {
                        name = "canonical-recovery", displayName = "Synthetic canonical recovery",
                        template = new
                        {
                            kind = "prompt", name = "canonical-recovery",
                            model = new { id = "synthetic", provider = "openai" },
                            instructions = "Synthetic history fixture.", tools = Array.Empty<object>(),
                        },
                        resources = Array.Empty<object>(),
                    },
                }),
                session,
            ], TestContext.Current.CancellationToken);
            var persistence = new InMemoryAgentPersistenceStore();
            await persistence.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = Session },
                NewMessages = messages ??
                [
                    new(ChatRole.User, "first"),
                    new(ChatRole.Assistant, [new FunctionCallContent("call", "synthetic",
                        new Dictionary<string, object?> { ["complete"] = new string('x', 8192) })]),
                    new(ChatRole.Assistant, "last"),
                ],
            }, TestContext.Current.CancellationToken);
            var fixture = new ProductionRecoveryFixture(wire, seed, persistence, decorateProvider)
            {
                sessionEntity = session,
            };
            try
            {
                if (prepareRuntime is not null)
                {
                    var intent = await fixture.runtimeFactory.LoadIntentAsync(Session, TestContext.Current.CancellationToken)
                        ?? throw new InvalidOperationException("The synthetic startup intent is missing.");
                    fixture.runtime = await fixture.registry.GetOrStartAsync(intent, async token =>
                    {
                        var runtime = await fixture.runtimeFactory.StartAsync(intent, token);
                        await prepareRuntime(runtime);
                        return runtime;
                    }, TestContext.Current.CancellationToken);
                }
                if (wire.UseReverse)
                {
                    fixture.reverseHub = await HubRelayHarness.CreateAsync(
                        wire.Registry, TestContext.Current.CancellationToken, fixture.peerIdentities,
                        decorateExecutorRegistration: channel => new ObservedReverseRegistration(channel, wire));
                    wire.OpenReverseAsync = fixture.OpenReverseAsync;
                    wire.AbortReverseControlAsync = ticket => fixture.reverseControls[ticket.AllocationId].DisposeAsync().AsTask();
                    wire.AbortReverseMainAsync = () => fixture.RetireReverseMainAsync(fixture.client.AttachmentToken!);
                }

                if (normalProductionRequests)
                {
                    fixture.normalRemoteLease = await fixture.AttachViewerAsync(boundedHistory);
                    fixture.remote = Assert.IsType<RemoteAgentChat>(fixture.normalRemoteLease.AgentChat);
                    fixture.client = fixture.remote.RestartClient;
                }
                else
                {
                    fixture.client = new(new RecoveryWireTransport(wire));
                    fixture.remote = await RemoteAgentChat.AttachAsync(new()
                    {
                        Client = fixture.client, ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                        OpenRequest = new()
                        {
                            ProtocolVersion = AgentSessionProtocol.Version, AgentSessionId = Session,
                            ExpectedOwningProfileEntityId = OwnerProfile, ExpectedOwnershipGeneration = 1,
                            OpenIntent = AgentSessionOpenIntent.StartOrAttach, AttachmentToken = Guid.NewGuid().ToString("N"),
                            Capabilities = (boundedHistory ? new[] { "bounded-history", "replay" } : ["replay"])
                                .Concat(mainAdmissionCredit ? ["main-admission-credit"] : Array.Empty<string>())
                                .Concat(interactionControl ? [AgentSessionInteractionControl.Capability] : Array.Empty<string>())
                                .ToArray(),
                        },
                    });
                }
                fixture.runtime = await fixture.registry.TryGetAsync(Session, 1)
                    ?? throw new InvalidOperationException("The production factory did not publish its owning runtime.");
                fixture.client.UnexpectedlyDisconnected += (_, _) => wire.Observe("production recovery: client main disconnected");
                fixture.remote.FrameAdmissionBackpressureObserved = _ => wire.Observe("production recovery: main frame admission blocked");
                fixture.client.FrameReceived += (_, frame) => wire.Observe(
                    $"production recovery: main frame admitted {AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame).GetType().Name}");
                Assert.IsType<AgentChat>(fixture.runtime.Chat);
                return new(fixture, fixture.remote, fixture.client, fixture.runtime, fixture.runtime.Chat.History,
                    () => fixture.runtime, () => fixture.observed.CurrentWriter,
                    () => fixture.observed.MainConnections, fixture.observed.ControlRequests,
                    mutate => fixture.ReconnectAsync(mutate), () => fixture.ReconnectAsync(static () => { }),
                    () => fixture.ReconnectAsync(static () => { }, physicalParentLoss: true),
                    physical => fixture.ReconnectAsync(static () => { }, physicalParentLoss: physical,
                        waitForProjectionCapacity: false, forceReplayGap: false),
                    fixture.ReplaceEpochAsync);
            }
            catch (Exception primary)
            {
                try { await fixture.DisposeAsync(); }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }

        internal Task<RunningAgentChatLease> AttachViewerAsync(bool boundedHistory = true)
        {
            var unusedLocalFactory = new Mock<Phantom.Workspaces.Llm.IRunningAgentChatFactory>();
            unusedLocalFactory.SetupGet(value => value.RunningSessions).Returns(new ObservableCollection<RunningAgentChat>());
            var clientTable = new RunningAgentChatTable(unusedLocalFactory.Object);
            return clientTable.AcquireAsync(new()
            {
                AgentSessionId = new AgentSessionId(Session), AgentSessionEntity = this.sessionEntity,
                AcquisitionMode = AgentChatAcquisitionMode.StartOrAttachRemote,
                OwningProfileTransport = new RecoveryWireTransport(this.wire),
                UseBoundedDisplayHistory = boundedHistory,
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            }, TestContext.Current.CancellationToken);
        }

        internal Task ReconnectViewerAsync(RemoteAgentChat viewer, bool physical)
            => this.ReconnectAsync(static () => { }, physicalParentLoss: physical,
                forceReplayGap: false, selectedViewer: viewer);

        internal async Task ReplaceEpochAsync(Action<AgentChatHistoryCollection> mutate)
        {
            var previous = this.runtime;
            var identity = Assert.IsType<AgentSessionRuntimeIdentity>(this.client.RestartIdentity);
            Assert.Equal(previous.Epoch, identity.RuntimeEpoch);
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void ObserveLoss(object? sender, EventArgs args) => disconnected.TrySetResult();
            this.client.UnexpectedlyDisconnected += ObserveLoss;
            var phase = "requesting acknowledged owner restart";
            try
            {
                var result = await this.client.RestartAsync(new()
                {
                    CommandId = Guid.NewGuid(), ExpectedRuntime = identity,
                }, TestContext.Current.CancellationToken);
                Assert.Equal(AgentSessionOwnerRestartState.Succeeded, result.State);
                phase = "joining old MAIN disconnect";
                await disconnected.Task.WaitAsync(TestContext.Current.CancellationToken);
                this.runtime = await this.registry.TryGetAsync(Session, 1)
                    ?? throw new InvalidOperationException("The acknowledged restart did not publish its replacement runtime.");
                Assert.NotSame(previous, this.runtime);
                Assert.NotEqual(previous.Epoch, this.runtime.Epoch);
                Assert.Equal(result.ReplacementRuntime!.RuntimeEpoch, this.runtime.Epoch);
                phase = "mutating replacement canonical history";
                mutate(this.runtime.Chat.History);
                await this.runtime.Chat.History.WaitForProjectionCapacityAsync();
                phase = "joining production reconnect owner";
                this.wire.Observe($"production epoch: join reconnect connected={this.remote.IsConnected}; " +
                    $"clientEpoch={this.client.DisplayRuntimeEpoch}; replacement={this.runtime.Epoch}");
                await this.remote.DrainReconnectAsync().WaitAsync(TestContext.Current.CancellationToken);
                Assert.True(this.remote.IsConnected);
                phase = "draining admitted frames";
                await this.remote.DrainAdmittedFramesAsync();
                phase = "draining canonical recovery";
                await this.remote.DrainCanonicalRecoveryAsync();
                Assert.Equal(result.ReplacementRuntime, this.client.RestartIdentity);
            }
            catch (Exception error)
            {
                this.wire.Observe($"production epoch primary phase={phase}; {error}");
                throw;
            }
            finally { this.client.UnexpectedlyDisconnected -= ObserveLoss; }
        }

        internal ITransport GetReverseParent(RemoteAgentChat viewer)
            => this.reverseMains[viewer.RestartClient.AttachmentToken!].Parent;

        private async Task ReconnectAsync(Action mutate, bool physicalParentLoss = false,
            bool waitForProjectionCapacity = true, bool forceReplayGap = true, RemoteAgentChat? selectedViewer = null)
        {
            var remote = selectedViewer ?? this.remote;
            var client = remote.RestartClient;
            this.wire.Observe("production recovery: transition begins");
            var attachmentToken = client.AttachmentToken!;
            var nextOpen = this.wire.BlockNextMainOpen(attachmentToken);
            var previous = this.observed.GetMain(attachmentToken);
            var cursor = client.LastAppliedCursor!.Value;
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void ObserveLoss(object? sender, EventArgs args) => disconnected.TrySetResult();
            void Observe(object? sender, EventArgs args)
            {
                if (remote.IsConnected && this.observed.HasReplacement(attachmentToken, previous)) connected.TrySetResult();
            }
            void ObserveCarrier(Guid generation)
            {
                if (!waitForProjectionCapacity && this.observed.HasReplacement(attachmentToken, previous))
                    connected.TrySetResult();
            }
            remote.RuntimeStateChanged += Observe;
            client.RecoveryCarrierAdmitted += ObserveCarrier;
            client.UnexpectedlyDisconnected += ObserveLoss;
            try
            {
                if (this.wire.UseReverse)
                {
                    if (physicalParentLoss)
                    {
                        await this.RetireReverseMainAsync(attachmentToken);
                    }
                    else await (this.reverseMains[attachmentToken].Channel
                        ?? throw new InvalidOperationException("The selected reverse parent has no admitted MAIN.")).DisposeAsync();
                }
                else if (this.wire.ReuseMainTransport && !physicalParentLoss)
                    await previous.Channel.DisposeAsync();
                else this.wire.AbortMain();
                this.wire.Observe("production recovery: main loss sent, awaiting actual listener owner");
                await (await previous.Owner).Retired;
                this.wire.Observe("production recovery: actual listener owner retired");
                mutate();
                if (waitForProjectionCapacity) await this.runtime.Chat.History.WaitForProjectionCapacityAsync();
                this.wire.Observe("production recovery: mutations admitted");
                if (forceReplayGap)
                {
                    for (var index = 0; index < 4097; index++)
                        this.runtime.Replay.Append(Guid.NewGuid(), new ProjectionCheckpointEvent());
                    Assert.False(this.runtime.Replay.ReadAfter(cursor).IsCovered);
                }
                nextOpen.TrySetResult();
                this.wire.Observe("production recovery: replacement main may open");
                await disconnected.Task;
                var reconnect = remote.DrainReconnectAsync();
                if (await Task.WhenAny(connected.Task, reconnect) == reconnect)
                {
                    await reconnect;
                    Assert.True(connected.Task.IsCompletedSuccessfully,
                        "The actual reconnect owner completed without connecting its replacement MAIN.");
                }
                await connected.Task;
                Assert.NotSame(await previous.Owner, await this.observed.GetMain(attachmentToken).Owner);
                this.wire.Observe("production recovery: chat connected");
            }

            finally
            {
                nextOpen.TrySetResult();
                remote.RuntimeStateChanged -= Observe;
                client.RecoveryCarrierAdmitted -= ObserveCarrier;
                client.UnexpectedlyDisconnected -= ObserveLoss;
            }
        }

        private async Task RetireReverseMainAsync(string attachmentToken)
        {
            var owned = this.reverseMains[attachmentToken];
            // Fence new opens before actual physical retirement; the owned parent remains joined below.
            Assert.True(this.reverseMains.TryRemove(new KeyValuePair<string, (ITransport Parent, IMessageChannel? Channel)>(
                attachmentToken, owned)));
            await owned.Parent.DisposeAsync();
        }

        private async Task<IMessageChannel> OpenReverseAsync(JsonElement request, string? attachmentContext,
            CancellationToken cancellationToken)
        {
            var type = request.GetProperty("type").GetString();
            var main = type == "attach-agent-session";
            var attachmentToken = type switch
            {
                "attach-agent-session" => AgentSessionProtocolCodec.DeserializeOpen(request).AttachmentToken,
                AgentSessionFeatureDiscovery.Route => request.Deserialize<AgentSessionFeatureRequest>(
                    AgentSessionProtocolCodec.Options)!.Session.AttachmentToken,
                "observe-agent-session-restart" => attachmentContext
                    ?? throw new InvalidOperationException("Restart observation lost its actual attachment transport."),
                _ => null,
            };
            ITransport? transport = null;
            if (attachmentToken is not null && (main || type == "observe-agent-session-restart" || this.wire.ReuseMainTransport) &&
                this.reverseMains.TryGetValue(attachmentToken, out var bound))
                transport = bound.Parent;
            if (transport is null)
            {
                var hub = this.reverseHub ?? throw new InvalidOperationException("No isolated reverse hub exists.");
                transport = await hub.Fixture.ReverseHttpServer.ConnectToRegisteredAsync(
                    hub.ExecutorEntityId.ToString("D"),
                    this.wire.AuthenticatedServerPeer ?? throw new InvalidOperationException("No synthetic authenticated peer exists."),
                    cancellationToken) ?? throw new InvalidOperationException("The synthetic executor is not registered.");
                this.reverseConnections.Add(transport);
                Phantom.Workspaces.Transport.ReverseHttp.ReverseHttpServerTransportFactory
                    .ObserveRecoveryControl(transport, this.wire.Observe);
                this.wire.RecordReverseConnection();
                if (type == "observe-agent-session-restart") this.reverseMains[attachmentToken!] = (transport, null);
            }
            var channel = await transport.ConnectToMessageChannelAsync(request, cancellationToken);
            if (request.TryGetProperty(MessageChannelRecoveryTicket.RequestProperty, out var ticket))
                this.reverseControls.TryAdd(ticket.Deserialize<MessageChannelRecoveryTicket>()!.AllocationId, transport);
            if (type == "attach-agent-session") this.reverseMains[attachmentToken!] = (transport, channel);
            return channel;
        }

        private static JsonElement Computer(string id, string name) => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["entity-id"] = id, ["entity-types"] = new[] { "entity", "computer" },
            ["names"] = new[] { new[] { "computers", "hostname", name } },
        });
        internal async Task SetCallerAuthorizationAsync(bool allowed)
        {
            var data = this.seed.DataAccessLayer;
            var current = Assert.Single((await data.GetAsync(new GetRequest
            {
                Entities = [new GetEntityRequest { EntityId = new EntityId(CallerProfile) }],
                Timestamps = [null],
            }, TestContext.Current.CancellationToken)).Batches.SelectMany(batch => batch.Entities));
            var properties = Assert.IsType<JsonElement>(current.Data).EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.Clone());
            properties["user-reference"] = JsonSerializer.SerializeToElement(new[]
            {
                "users", "username", allowed ? "canonical-recovery" : "other-canonical-recovery",
            });
            var result = await data.UpdateAsync(new UpdateRequest
            {
                UpdateMetadata = new() { Comment = new Markdown { Text = "Change synthetic caller authorization." } },
                Changes =
                [
                    new EntityChange
                    {
                        EntityId = current.EntityId, ConcurrencyTag = current.ConcurrencyTag,
                        EntityChangeMode = EntityChangeMode.Replace, Data = JsonSerializer.SerializeToElement(properties),
                    },
                ],
            }, TestContext.Current.CancellationToken);
            Assert.All(result.EntityResults, change => Assert.NotEqual(UpdateState.Failed, change.UpdateState));
            Assert.Empty(Assert.Single(result.EntityResults).Errors);
        }

        private static JsonElement Profile(string id, string name) => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["entity-id"] = id, ["entity-types"] = new[] { "entity", "user-computer-profile" },
            ["names"] = new[] { new[] { "profiles", name } },
            ["computer-reference"] = new[] { "computers", "hostname", name },
            ["user-reference"] = new[] { "users", "username", "canonical-recovery" },
            ["display-name"] = new { @default = name },
        });

        public ValueTask DisposeAsync() => new(this.retirement.Value);
        private async Task RetireAsync()
        {
            List<Exception> errors = [];
            async Task Drain(Func<ValueTask> retire)
            {
                try { await retire(); }
                catch (Exception error) { errors.Add(error); }
            }
            if (this.normalRemoteLease is not null) await Drain(this.normalRemoteLease.DisposeAsync);
            if (this.remote is not null) await Drain(this.remote.DisposeAsync);
            foreach (var transport in this.reverseConnections) await Drain(transport.DisposeAsync);
            if (this.reverseHub is not null) await Drain(this.reverseHub.ExecutorDispatcher.DisposeAsync);
            this.BeforeMainOwnerDrain?.Invoke();
            // A client close can return before its server owner finishes marking transport loss.
            await Drain(() => new(this.observed.DrainMainOwnersAsync()));
            await Drain(this.listener.DisposeAsync);
            if (this.runtime is not null) await Drain(this.runtime.DisposeAsync);
            await Drain(this.host.DisposeAsync);
            await Drain(this.registry.DisposeAsync);
            await Drain(this.chatFactory.DisposeAsync);
            if (this.reverseHub is not null) await Drain(this.reverseHub.DisposeAsync);
            if (errors.Count != 0) throw new AggregateException("Production recovery fixture cleanup failed.", errors);
        }
    }

    private sealed class RecoveryWireTransport(CanonicalRecoveryWire wire) : ITransport
    {
        private string? attachmentToken;
        public Task<IMessageChannel> ConnectToMessageChannelAsync(JsonElement request, CancellationToken ct = default)
        {
            if (request.GetProperty("type").GetString() == "attach-agent-session")
                Volatile.Write(ref this.attachmentToken, AgentSessionProtocolCodec.DeserializeOpen(request).AttachmentToken);
            return wire.OpenAsync(request, ct, Volatile.Read(ref this.attachmentToken));
        }
        public Task<Stream> ConnectToStreamAsync(JsonElement request, CancellationToken ct = default)
            => throw new NotSupportedException("The canonical production fixture does not open streams.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ProductionRecoveryListener(AgentSessionTransportListener inner,
        TransportPeerIdentityProvider identities, CanonicalRecoveryWire wire) : ITransportListener, IChannelRecoveryControlListener
    {
        private readonly RecoveryListenerDecorator controls = new(inner, wire);
        internal CheckpointingRootWriter CurrentWriter { get; private set; } = null!;
        internal IMessageChannel CurrentChannel { get; private set; } = null!;
        internal MainOwnerReceipt MainOwner { get; private set; } = null!;
        internal Func<Task>? BeforeMainRetirementReceiptAsync { get; set; }
        internal int MainConnections { get; private set; }
        internal ConcurrentQueue<CanonicalReplayControlRequest> ControlRequests { get; } = new();
        internal sealed record ObservedMain(IMessageChannel Channel, Task<MainOwnerReceipt> Owner);
        private readonly ConcurrentDictionary<string, ObservedMain> mains = new(StringComparer.Ordinal);
        internal Task DrainMainOwnersAsync()
            => Task.WhenAll(this.mains.Values.Select(async main =>
                await (await main.Owner).Retired));
        internal ObservedMain GetMain(string attachmentToken) => this.mains[attachmentToken];
        internal bool HasReplacement(string attachmentToken, ObservedMain previous)
            => this.mains.TryGetValue(attachmentToken, out var current) && !ReferenceEquals(current, previous);
        public async Task<IAsyncDisposable?> OnChannelOpenAsync(JsonElement request, IMessageChannel channel,
            CancellationToken ct = default)
        {
            var peer = wire.UseReverse ? identities.GetRequiredIdentity(channel) : wire.RequireAuthenticatedServerPeer();
            identities.SetIdentity(channel, peer);
            var type = request.GetProperty("type").GetString();
            if (wire.StrictLegacyServer && type == AgentSessionFeatureDiscovery.Route) return null;
            if (wire.StrictLegacyServer && type == "attach-agent-session")
            {
                AssertStrictLegacyOpen(request);
                Interlocked.Increment(ref wire.StrictLegacyMainOpens);
            }
            if (type == "read-agent-canonical-changes")
                this.ControlRequests.Enqueue(request.GetProperty("request")
                    .Deserialize<CanonicalReplayControlRequest>(AgentSessionProtocolCodec.Options)!);
            if (type != "attach-agent-session")
            {
                if (wire.BeforeChannelOpenAsync is { } beforeOpen) await beforeOpen(request);
                var control = wire.WrapServerControlChannel?.Invoke(request, channel) ?? channel;
                identities.SetIdentity(control, peer);
                var controlOwner = await this.controls.OnChannelOpenAsync(request, control, ct);
                if (controlOwner is not null && type == "read-agent-canonical-display")
                    wire.DisplayReadRequests.Enqueue(request.GetProperty("request")
                        .Deserialize<CanonicalReplayControlRequest>(AgentSessionProtocolCodec.Options)!);
                return controlOwner;
            }
            var commands = new ConcurrentQueue<AgentSessionCommand>();
            var writer = new CheckpointingRootWriter(channel.Writer, commands);
            var observed = new ObservedRootServerChannel(channel, new CommandReader(channel.Reader, commands), writer);
            identities.SetIdentity(observed, peer);
            this.CurrentWriter = writer;
            this.CurrentChannel = channel;
            this.MainConnections++;
            if (wire.DeclineInteractionControl)
            {
                var open = AgentSessionProtocolCodec.DeserializeOpen(request);
                request = AgentSessionProtocolCodec.SerializeOpen(open with
                {
                    Capabilities = open.Capabilities.Where(value => value != AgentSessionInteractionControl.Capability).ToArray(),
                });
            }
            var attachmentToken = AgentSessionProtocolCodec.DeserializeOpen(request).AttachmentToken;
            var admitted = new TaskCompletionSource<MainOwnerReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
            var binding = new ObservedMain(channel, admitted.Task);
            this.mains[attachmentToken] = binding;
            try
            {
                var owner = await inner.OnChannelOpenAsync(request, observed, ct)
                    ?? throw new InvalidOperationException("The production listener rejected an authenticated fixture main.");
                var receipt = new MainOwnerReceipt(owner, wire.Observe,
                    () => this.mains.TryRemove(new KeyValuePair<string, ObservedMain>(attachmentToken, binding)),
                    () => this.BeforeMainRetirementReceiptAsync?.Invoke() ?? Task.CompletedTask);
                this.MainOwner = receipt;
                admitted.TrySetResult(receipt);
                return receipt;
            }
            catch (Exception error) { admitted.TrySetException(error); throw; }
        }
        public Task<JsonElement?> OnRecoveryControlAsync(JsonElement request, IMessageChannel admittedChannel, CancellationToken ct)
            => this.controls.OnRecoveryControlAsync(request, admittedChannel, ct);
        public Task<IAsyncDisposable?> OnStreamOpenAsync(JsonElement request, Stream stream, CancellationToken ct = default)
            => inner.OnStreamOpenAsync(request, stream, ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class MainOwnerReceipt(IAsyncDisposable inner, Action<string> observe,
        Action? onRetired = null, Func<Task>? beforeRetirementReceipt = null) : IAsyncDisposable
    {
        private readonly TaskCompletionSource retired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lazy<Task> retirement = new(async () =>
        {
            await inner.DisposeAsync();
            if (beforeRetirementReceipt is not null) await beforeRetirementReceipt();
            onRetired?.Invoke();
        });
        internal Task Retired => this.retired.Task;
        public async ValueTask DisposeAsync()
        {
            try
            {
                observe("production recovery: listener owner disposal entered");
                await this.retirement.Value;
                this.retired.TrySetResult();
                observe("production recovery: listener owner disposal completed");
            }
            catch (Exception error) { this.retired.TrySetException(error); throw; }
        }
    }
}
