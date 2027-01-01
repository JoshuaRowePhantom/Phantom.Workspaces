using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Headless.XUnit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;
using Phantom.Workspaces.Transport.Http;
using Phantom.Workspaces.Services.AgentSessions;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaFact(Timeout = 30000)]
    public Task DisposalWithoutFutureCarrier_FailsExplicitlyAndRetainsUnprovenQueryOwnership()
        => this.ExerciseNoFutureCarrierAsync(production: false, reverse: false);

    private async Task ExerciseNoFutureCarrierAsync(bool production, bool reverse)
    {
        var reporter = TestContext.Current.TestOutputHelper!;
        await using var wire = await CanonicalRecoveryWire.CreateAsync(message => reporter.WriteLine(message));
        wire.UseReverse = reverse;
        var fixture = await ControlRecoveryFixture.CreateAsync(wire, production);
        var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var queries = 0;
        var failures = new List<Exception>();
        Exception? primary = null;
        try
        {
            var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
            await output.AttachDisplayHistoryAsync(source);
            await output.DisplayHistoryHydrated;
            wire.WrapLease = (request, owner) => request.GetProperty("type").GetString() == "retire-agent-canonical-control" &&
                Interlocked.Increment(ref queries) == 1
                    ? new GatedQueryRetirement(Assert.IsAssignableFrom<IRetirementResponseMessageChannelLease>(owner),
                        queryEntered, queryRelease) : owner;
            wire.WrapOpened = async (request, channel) =>
            {
                if (request.GetProperty("type").GetString() == "read-agent-canonical-changes")
                {
                    await entered.Task;
                    return new FailedControlChannel(channel, null);
                }
                if (request.GetProperty("type").GetString() == "retire-agent-canonical-control")
                {
                    await cancelled.Task;
                    wire.AbortControl(request.GetProperty(MessageChannelRecoveryTicket.RequestProperty)
                        .Deserialize<MessageChannelRecoveryTicket>()!);
                    throw new RecoverableChannelOpenException(new EndOfStreamException("synthetic lost query OPEN"), channel);
                }
                return channel;
            };
            fixture.Runtime.BeforeCanonicalControlReadAsync = async token =>
            {
                Assert.Equal(1, Interlocked.Increment(ref reads));
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await release.Task;
            };
            await fixture.ReconnectWithChangesAsync(() =>
                fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("corrected")] }));
            await queryEntered.Task;
            await wire.RecoveryControlEntered.Task;
            wire.RejectMainOpen = true;
            wire.AbortMain();
            await wire.MainOpenRejected.Task;
            var disposal = fixture.Remote.DisposeAsync().AsTask();
            Assert.Same(disposal, fixture.Remote.DisposeAsync().AsTask());
            Assert.False(disposal.IsCompleted);
            Assert.False(source.Failure.IsCompleted);
            Assert.Equal(1, fixture.Client.UnprovenCanonicalQueryCount);
            Assert.Single(wire.RecoveryBatches);
            queryRelease.TrySetResult();
            release.TrySetResult();
            await source.Failure;
            var failure = await Record.ExceptionAsync(() => disposal);
            Assert.NotNull(failure);
            Assert.Contains("No admitted recovery carrier", failure.ToString(), StringComparison.Ordinal);
            Assert.Equal(1, fixture.Client.UnprovenCanonicalQueryCount);
        }
        catch (Exception error) { primary = error; }
        finally
        {
            queryRelease.TrySetResult();
            release.TrySetResult();
            output.Dispose();
            async Task RetireAsync(Func<ValueTask> retire)
            {
                if (await Record.ExceptionAsync(() => retire().AsTask()) is { } error) failures.Add(error);
            }
            await RetireAsync(() => new(output.HistoryProjectionSettled));
            await RetireAsync(fixture.Remote.DisposeAsync);
            if (fixture.Owner is RootFixture original)
            {
                foreach (var attachment in original.Attachments) await RetireAsync(attachment.DisposeAsync);
                foreach (var runtime in original.Runtimes) await RetireAsync(runtime.DisposeAsync);
                foreach (var source in original.Sources) await RetireAsync(source.DisposeAsync);
                await RetireAsync(original.ControlListener.DisposeAsync);
                original.Queues.Dispose();
            }
            else await RetireAsync(fixture.DisposeAsync);
        }
        if (primary is not null)
            throw new AggregateException("The terminal carrier lifecycle regression and cleanup failed.", [primary, .. failures]);
        Assert.NotEmpty(failures);
        Assert.All(failures, error => Assert.Contains("No admitted recovery carrier", error.ToString(), StringComparison.Ordinal));
        Assert.True(output.GraphRetirement.IsCompletedSuccessfully);
        Assert.Equal(0, output.PendingBytes);
        Assert.Equal(0, output.PendingRecords);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, 0, false)]
    [InlineData(true, 0, false)]
    [InlineData(false, 1, false)]
    [InlineData(true, 2, false)]
    [InlineData(true, 0, true)]
    public async Task BrokenQueryOpenOrWholeResult_UsesExistingMainControlAndWaitsForExactQueryAndReadOwners(
        bool loseOpen, int supersession, bool delayedOpen)
        => await this.ExerciseOwnedQueryRecoveryAsync(loseOpen, supersession, delayedOpen, production: false);

    private async Task ExerciseOwnedQueryRecoveryAsync(bool loseOpen, int supersession, bool delayedOpen, bool production,
        bool reverse = false, bool loseControlReply = false)
    {
        var reporter = TestContext.Current.TestOutputHelper
            ?? throw new InvalidOperationException("The query lifecycle test requires captured output.");
        await using var wire = await CanonicalRecoveryWire.CreateAsync(message => reporter.WriteLine(message));
        wire.UseReverse = reverse;
        var retainedControlCarrier = supersession is 3 or 6;
        wire.ReuseMainTransport = production && retainedControlCarrier;
        var lostControlReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementReplyRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controlReplies = 0;
        if (loseControlReply)
        {
            wire.BeforeReverseServerFrameAsync = async (frame, cancellationToken) =>
            {
                if (frame.GetProperty("type").GetString() != "channel-recovery-result") return true;
                Assert.Contains(":", frame.GetProperty("channelId").GetString(), StringComparison.Ordinal);
                var reply = frame.GetProperty("payload").Deserialize<ChannelRecoveryControlReply>()!;
                Assert.Null(reply.Error);
                var receipt = reply.Result!.Value.Deserialize<CanonicalQueryRetirementResult>(
                    AgentSessionProtocolCodec.Options)!;
                Assert.Null(receipt.Error);
                Assert.Equal(wire.RecoveryBatches.First().Query.Ticket, receipt.Query?.Ticket);
                Assert.Equal(wire.RecoveryBatches.First().Read.Ticket, receipt.Read?.Ticket);
                if (Interlocked.Increment(ref controlReplies) == 1)
                {
                    lostControlReply.TrySetResult();
                    return false;
                }
                replacementReply.TrySetResult();
                await replacementReplyRelease.Task.WaitAsync(cancellationToken);
                return true;
            };
        }
        var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryDisposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryOpening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryOpenings = 0;
        Guid replayRead = Guid.Empty;
        bool IsReplayRetirement(JsonElement request) =>
            request.GetProperty("type").GetString() == "retire-agent-canonical-control" &&
            request.GetProperty("request").Deserialize<CanonicalReplayRetirementRequest>(
                AgentSessionProtocolCodec.Options)!.Identity.CommandId == replayRead;
        if (delayedOpen)
        {
            wire.WrapLeaseAsync = async (request, owner) =>
            {
                if (IsReplayRetirement(request) &&
                    Interlocked.Increment(ref queryOpenings) == 1)
                {
                    queryOpening.TrySetResult();
                    await openRelease.Task;
                }
                return owner;
            };
        }
        var reboundControl = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controlAttempts = 0;
        wire.RecoveryControlObserved = _ =>
        {
            if (Interlocked.Increment(ref controlAttempts) == 2) reboundControl.TrySetResult();
        };
        var queries = 0;
        var reads = 0;
        wire.WrapLease = (request, owner) => IsReplayRetirement(request) &&
            Interlocked.Increment(ref queries) == 1
                ? new GatedQueryRetirement(Assert.IsAssignableFrom<IRetirementResponseMessageChannelLease>(owner),
                    queryDisposing, queryRelease) : owner;
        var openedReads = 0;
        var openedQueries = 0;
        wire.WrapOpened = async (request, channel) =>
        {
            if (request.GetProperty("type").GetString() == "read-agent-canonical-changes" &&
                Interlocked.Increment(ref openedReads) == 1)
            {
                replayRead = request.GetProperty("request").Deserialize<CanonicalReplayControlRequest>(
                    AgentSessionProtocolCodec.Options)!.Identity.CommandId;
                await readEntered.Task;
                return new FailedControlChannel(channel, null);
            }
            if (IsReplayRetirement(request) &&
                Interlocked.Increment(ref openedQueries) == 1)
            {
                await readCancelled.Task;
                var ticket = request.GetProperty(MessageChannelRecoveryTicket.RequestProperty)
                    .Deserialize<MessageChannelRecoveryTicket>()!;
                Assert.Equal(MessageChannelRecoveryBank.Query, ticket.Bank);
                wire.AbortControl(ticket);
                if (loseOpen)
                    throw new RecoverableChannelOpenException(new EndOfStreamException("synthetic lost query OPEN"), channel);
            }
            return channel;
        };
        await using var fixture = await ControlRecoveryFixture.CreateAsync(wire, production);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        var graph = output.GraphRetirement;
        var original = output.HistorySlots.ToArray();
        var before = Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume());
        var page = await source.ReadDisplayHistoryAsync(new() { Snapshot = source.Snapshot });
        var bodyReference = Assert.Single(page.Messages.SelectMany(row => row.ToolPayloads));
        fixture.Runtime.BeforeCanonicalControlReadAsync = async token =>
        {
            if (Interlocked.Increment(ref reads) != 1) return;
            using var registration = token.Register(() => readCancelled.TrySetResult());
            readEntered.TrySetResult();
            await readRelease.Task;
        };
        Task? publication = null;
        Task? transition = null;
        try
        {
            await fixture.ReconnectWithChangesAsync(() =>
            {
                using var batch = AgentChatProjectionBatch.Begin();
                fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("corrected")] });
            });
            await (delayedOpen ? queryOpening.Task : queryDisposing.Task);
            await wire.RecoveryControlEntered.Task;
            var recovery = fixture.Remote.DrainCanonicalRecoveryAsync();
            Assert.False(recovery.IsCompleted);
            Assert.Equal(1, fixture.Client.UnprovenCanonicalQueryCount);
            Assert.Equal(before.Applied, Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied);
            if (supersession != 0 && !loseControlReply)
            {
                var previousConnections = fixture.MainConnectionCount();
                var previousPhysical = wire.AuthenticatedConnections;
                var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void ObserveAdmission(object? sender, AgentSessionServerFrame frame)
                {
                    if (AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is SessionSnapshotEvent &&
                        fixture.MainConnectionCount() > previousConnections) admitted.TrySetResult();
                }
                fixture.Client.FrameReceived += ObserveAdmission;
                transition = supersession switch
                {
                    1 or 3 or 6 => fixture.ReconnectAcrossReplayGapAsync(),
                    4 => fixture.ReconnectAcrossParentLossAsync(),
                    _ => fixture.ReplaceEpochAsync(static _ => { }),
                };
                try
                {
                    if (retainedControlCarrier) await admitted.Task;
                    else await reboundControl.Task;
                }
                finally { fixture.Client.FrameReceived -= ObserveAdmission; }
                Assert.Equal(previousConnections + 1, fixture.MainConnectionCount());
                Assert.False(transition.IsCompleted);
                Assert.False(recovery.IsCompleted);
                Assert.Equal(1, fixture.Client.UnprovenCanonicalQueryCount);
                var attempts = wire.RecoveryBatches.ToArray();
                Assert.Equal(retainedControlCarrier ? 1 : 2, attempts.Length);
                if (retainedControlCarrier) Assert.Equal(previousPhysical, wire.AuthenticatedConnections);
                else Assert.Equal(JsonSerializer.Serialize(attempts[0], AgentSessionProtocolCodec.Options),
                    JsonSerializer.Serialize(attempts[1], AgentSessionProtocolCodec.Options));
                Assert.Equal(before.Applied, Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied);
                if (supersession == 6)
                {
                    var secondAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void ObserveSecondAdmission(object? sender, AgentSessionServerFrame frame)
                    {
                        if (AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is SessionSnapshotEvent &&
                            fixture.MainConnectionCount() == previousConnections + 2) secondAdmitted.TrySetResult();
                    }
                    fixture.Client.FrameReceived += ObserveSecondAdmission;
                    var secondTransition = fixture.ReconnectAcrossReplayGapAsync();
                    transition = Task.WhenAll(transition, secondTransition);
                    try { await secondAdmitted.Task; }
                    finally { fixture.Client.FrameReceived -= ObserveSecondAdmission; }
                    Assert.False(transition.IsCompleted);
                    Assert.False(recovery.IsCompleted);
                    Assert.Single(wire.RecoveryBatches);
                    Assert.Equal(1, fixture.Client.UnprovenCanonicalQueryCount);
                    Assert.Equal(previousPhysical, wire.AuthenticatedConnections);
                    Assert.Equal(before.Applied, Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied);
                }
            }
            fixture.CurrentWriter().HoldWrites = true;
            publication = fixture.CurrentRuntime().PublishAsync(new ProjectionCheckpointEvent()).AsTask();
            await fixture.CurrentWriter().WriteBlocked.Task;
            if (delayedOpen)
            {
                Assert.False(queryDisposing.Task.IsCompleted);
                openRelease.TrySetResult();
                await queryDisposing.Task;
                Assert.False(recovery.IsCompleted);
                Assert.Equal(1, fixture.Client.UnprovenCanonicalQueryCount);
            }
            queryRelease.TrySetResult();
            Assert.False(recovery.IsCompleted);
            Assert.Equal(1, fixture.Client.UnprovenCanonicalQueryCount);
            readRelease.TrySetResult();
            if (loseControlReply)
            {
                await lostControlReply.Task;
                Assert.False(recovery.IsCompleted);
                Assert.Equal(1, fixture.Client.UnprovenCanonicalQueryCount);
                Assert.Equal(before.Applied, Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied);
                Assert.False(publication.IsCompleted);
                fixture.CurrentWriter().ReleaseWrites.TrySetResult();
                await publication;
                publication = null;
                var previousConnections = fixture.MainConnectionCount();
                var previousPhysical = wire.AuthenticatedConnections;
                transition = fixture.ReconnectAcrossParentLossAsync();
                await replacementReply.Task;
                fixture.CurrentWriter().HoldWrites = true;
                publication = fixture.CurrentRuntime().PublishAsync(new ProjectionCheckpointEvent()).AsTask();
                await fixture.CurrentWriter().WriteBlocked.Task;
                Assert.Equal(previousConnections + 1, fixture.MainConnectionCount());
                Assert.True(wire.AuthenticatedConnections > previousPhysical);
                Assert.False(recovery.IsCompleted);
                Assert.Equal(1, fixture.Client.UnprovenCanonicalQueryCount);
                Assert.Equal(before.Applied, Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied);
                Assert.Equal(2, wire.RecoveryBatches.Count);
                Assert.Equal(JsonSerializer.Serialize(wire.RecoveryBatches.First(), AgentSessionProtocolCodec.Options),
                    JsonSerializer.Serialize(wire.RecoveryBatches.Last(), AgentSessionProtocolCodec.Options));
                replacementReplyRelease.TrySetResult();
            }
            if (transition is null) await recovery;
            else
            {
                await transition;
                await fixture.Remote.DrainCanonicalRecoveryAsync();
            }
            await output.DrainHistoryAsync();
            Assert.False(publication.IsCompleted);
            Assert.Equal(0, fixture.Client.UnprovenCanonicalQueryCount);
            Assert.Equal(supersession is 0 or 3 or 6 ? 1 : 2, wire.RecoveryBatches.Count);
            Assert.Equal(2, fixture.ControlRequests.Count);
            Assert.Equal(before.Applied, Assert.IsType<ReadCanonicalDisplayChanges>(fixture.ControlRequests.Last().Range).After);
            if (supersession != 0)
            {
                Assert.NotEqual(fixture.ControlRequests.First().Identity.AttachmentGenerationId,
                    fixture.ControlRequests.Last().Identity.AttachmentGenerationId);
                if (supersession == 2)
                {
                    Assert.NotEqual(fixture.ControlRequests.First().Identity.RuntimeEpoch,
                        fixture.ControlRequests.Last().Identity.RuntimeEpoch);
                    Assert.NotEqual(fixture.ControlRequests.First().Identity.AllocationId,
                        fixture.ControlRequests.Last().Identity.AllocationId);
                    Assert.NotEqual(wire.RetirementRequests.First().Ticket.ScopeId,
                        wire.RetirementRequests.Last().Ticket.ScopeId);
                }
            }
            Assert.Same(source, fixture.Source);
            Assert.Same(graph, output.GraphRetirement);
            Assert.False(source.Failure.IsCompleted);
            Assert.Equal(["corrected", "", "last"], (await output.CaptureCanonicalDisplayHistoryAsync())
                .Select(item => string.Concat(item.Contents.OfType<TextContent>().Select(text => text.Text))));
            for (var index = 0; index < original.Length; index++)
            {
                Assert.Same(original[index], output.HistorySlots[index]);
                Assert.Same(original[index].Model, output.HistorySlots[index].Model);
                Assert.Same(original[index].Group, output.HistorySlots[index].Group);
            }
        }
        finally
        {
            openRelease.TrySetResult();
            queryRelease.TrySetResult();
            readRelease.TrySetResult();
            replacementReplyRelease.TrySetResult();
            fixture.CurrentWriter().ReleaseWrites.TrySetResult();
            if (publication is not null) await publication;
            if (transition is not null) await transition;
        }
        var body = Assert.IsType<FunctionCallContent>(await source.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = source.Snapshot.AgentSessionId, Payload = bodyReference,
        }));
        Assert.Equal("call", body.CallId);
        Assert.Equal(new string('x', 8192),
            JsonSerializer.SerializeToElement(body.Arguments).GetProperty("complete").GetString());
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    private sealed class GatedQueryRetirement(IRetirementResponseMessageChannelLease inner,
        TaskCompletionSource entered, TaskCompletionSource release) : IRetirementResponseMessageChannelLease
    {
        private readonly Lazy<Task> retirement = new(async () =>
        {
            await inner.DisposeAsync();
            entered.TrySetResult();
            await release.Task;
        });
        public Task Completion => inner.Completion;
        public JsonElement? RetirementResponse => inner.RetirementResponse;
        public ValueTask DisposeAsync() => new(this.retirement.Value);
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task OriginalAuthority_GenuinePrivateCancellationCleanupFailureStaysOwnedAndNeverBecomesRetired()
    {
        var reporter = TestContext.Current.TestOutputHelper
            ?? throw new InvalidOperationException("The failure test requires captured output.");
        var wire = await CanonicalRecoveryWire.CreateAsync(message => reporter.WriteLine(message));
        var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire);
        var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidDataException("synthetic private cancellation cleanup failure");
        var cleanupCalls = 0;
        IMessageChannel? control = null;
        Exception? primary = null;
        List<Exception> cleanup = [];
        Task? graph = null;
        try
        {
            await output.AttachDisplayHistoryAsync(fixture.Source);
            await output.DisplayHistoryHydrated;
            graph = output.GraphRetirement;
            await fixture.ReconnectWithChangesAsync(() =>
            {
                using var batch = AgentChatProjectionBatch.Begin();
                fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("baseline")] });
            });
            await fixture.Remote.DrainCanonicalRecoveryAsync();
            var prior = Assert.Single(fixture.ControlRequests);
            var original = Assert.Single(wire.RetirementRequests);
            var ticket = original.Ticket with { Slot = 7, Generation = 100, AllocationId = Guid.NewGuid() };
            var retirement = original with { Identity = original.Identity with { CommandId = ticket.AllocationId }, Ticket = ticket };
            var read = prior with { Identity = prior.Identity with { CommandId = ticket.AllocationId } };
            var scope = wire.Registry.RecoveryRegistry.GetScope(ticket.ScopeId);
            fixture.Runtime.BeforeCanonicalControlReadAsync = async token =>
            {
                using var registration = token.Register(() =>
                {
                    Interlocked.Increment(ref cleanupCalls);
                    cancelled.TrySetResult();
                    throw cleanupFailure;
                });
                entered.TrySetResult();
                await release.Task;
            };
            control = await wire.OpenAsync(JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = "read-agent-canonical-changes", ["request"] = read,
                ["transport-acknowledged-lifetime"] = true,
                [MessageChannelRecoveryTicket.RequestProperty] = ticket,
            }, AgentSessionProtocolCodec.Options), CancellationToken.None);
            await entered.Task;
            Assert.IsAssignableFrom<IMessageChannelRecoveryClient>(control).MaskRetiringMessages();
            var disposal = scope.DisposeAsync().AsTask();
            await cancelled.Task;
            Assert.False(disposal.IsCompleted);
            Assert.Same(disposal, scope.DisposeAsync().AsTask());
            release.TrySetResult();
            var failure = Assert.IsType<AggregateException>(await Record.ExceptionAsync(() => disposal));
            Assert.All(failure.Flatten().InnerExceptions, error => Assert.Same(cleanupFailure, error));
            var peer = new TransportPeerIdentity
            {
                AuthenticationScheme = "synthetic", StablePeerId = "peer",
                UserEntityId = "11111111-1111-1111-1111-111111111111",
            };
            for (var index = 0; index < 2; index++)
            {
                var repeated = Assert.IsType<AggregateException>(await Record.ExceptionAsync(() =>
                    fixture.Host.RetireCanonicalControlAsync(peer, retirement,
                        CancellationToken.None, wire.Registry.RecoveryRegistry)));
                Assert.All(repeated.Flatten().InnerExceptions, error => Assert.Same(cleanupFailure, error));
                Assert.Same(scope, wire.Registry.RecoveryRegistry.GetScope(ticket.ScopeId));
            }
            await using var query = await wire.OpenAsync(JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = "retire-agent-canonical-control", ["request"] = retirement,
                ["transport-acknowledged-lifetime"] = true, ["transport-retirement-query"] = true,
            }, AgentSessionProtocolCodec.Options), CancellationToken.None);
            var response = (await query.Reader.ReadAsync()).Deserialize<CanonicalReplayControlMessage>(
                AgentSessionProtocolCodec.Options)!;
            Assert.Null(response.Result);
            Assert.Equal(retirement.Identity, response.Identity);
            Assert.Equal("canonical-retirement-failed", response.Error?.Code);
            Assert.Equal(ticket.AllocationId, response.Error?.CorrelationId);
            Assert.Equal(1, cleanupCalls);
            Assert.Same(scope, wire.Registry.RecoveryRegistry.GetScope(ticket.ScopeId));
            var addressedFailure = await Record.ExceptionAsync(() => control.DisposeAsync().AsTask());
            Assert.IsType<TransportException>(addressedFailure);
            control = null;
        }
        catch (Exception error) { primary = error; }
        finally
        {
            release.TrySetResult();
            async Task RetireAsync(Func<ValueTask> retire)
            {
                var failure = await Record.ExceptionAsync(() => retire().AsTask());
                if (failure is not null) cleanup.Add(failure);
            }
            if (control is not null) await RetireAsync(control.DisposeAsync);
            output.Dispose();
            await RetireAsync(() => new(output.HistoryProjectionSettled));
            await RetireAsync(fixture.DisposeAsync);
            await RetireAsync(wire.DisposeAsync);
        }
        if (primary is not null)
            throw new AggregateException("The negative lifecycle regression and its cleanup failed.", [primary, .. cleanup]);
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

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OriginalRetirementAuthority_SurvivesAttachmentRootAndEpochSupersessionAndLostPostDrainReply(int supersession)
    {
        var reporter = TestContext.Current.TestOutputHelper
            ?? throw new InvalidOperationException("The lifecycle test requires captured output.");
        await using var wire = await CanonicalRecoveryWire.CreateAsync(message => reporter.WriteLine(message));
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        await fixture.ReconnectWithChangesAsync(() =>
        {
            using var batch = AgentChatProjectionBatch.Begin();
            fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("baseline")] });
        });
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        await output.DrainHistoryAsync();
        var original = output.HistorySlots.ToArray();
        var graph = output.GraphRetirement;
        var bodyPage = await source.ReadDisplayHistoryAsync(new() { Snapshot = source.Snapshot });
        var bodyReference = Assert.Single(bodyPage.Messages.SelectMany(row => row.ToolPayloads));
        var priorRead = Assert.Single(fixture.ControlRequests);
        var priorRetirement = Assert.Single(wire.RetirementRequests);
        Assert.NotNull(priorRetirement.Authority);
        var command = Guid.NewGuid();
        var ticket = new MessageChannelRecoveryTicket(priorRetirement.Ticket.ScopeId, 7, 100, command);
        var read = priorRead with { Identity = priorRead.Identity with { CommandId = command } };
        var retirement = priorRetirement with
        {
            Identity = priorRetirement.Identity with { CommandId = command }, Ticket = ticket,
        };
        var scope = wire.Registry.RecoveryRegistry.GetScope(ticket.ScopeId);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime.BeforeCanonicalControlReadAsync = async token =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
        };
        var rawRead = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["type"] = "read-agent-canonical-changes", ["request"] = read,
            ["transport-acknowledged-lifetime"] = true,
            [MessageChannelRecoveryTicket.RequestProperty] = ticket,
        }, AgentSessionProtocolCodec.Options);
        await using var control = await wire.OpenAsync(rawRead, CancellationToken.None);
        await entered.Task;
        Assert.IsAssignableFrom<IMessageChannelRecoveryClient>(control).MaskRetiringMessages();
        var lostReplies = 0;
        wire.WrapOpened = async (request, channel) =>
        {
            if (request.GetProperty("type").GetString() == "retire-agent-canonical-control" &&
                request.GetProperty("request").Deserialize<CanonicalReplayRetirementRequest>(
                    AgentSessionProtocolCodec.Options)!.Ticket == ticket &&
                Interlocked.Increment(ref lostReplies) == 1)
            {
                var delivered = (await channel.Reader.ReadAsync()).Deserialize<CanonicalReplayControlMessage>(
                    AgentSessionProtocolCodec.Options)!;
                Assert.Null(delivered.Error);
                Assert.Equal(retirement.Identity, delivered.Identity);
                if (supersession != 0) await scope.DisposeAsync();
                return new FailedControlChannel(channel, null);
            }
            return channel;
        };
        async Task<CanonicalReplayControlMessage> QueryMessageAsync()
        {
            await using var query = await wire.OpenAsync(JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = "retire-agent-canonical-control", ["request"] = retirement,
                ["transport-acknowledged-lifetime"] = true, ["transport-retirement-query"] = true,
                ["transport-retirement-response"] = true,
            }, AgentSessionProtocolCodec.Options), CancellationToken.None);
            var message = (await query.Reader.ReadAsync()).Deserialize<CanonicalReplayControlMessage>(
                AgentSessionProtocolCodec.Options)!;
            Assert.Equal(retirement.Identity, message.Identity);
            Assert.Equal(CanonicalReplayControlKind.Retired, message.Kind);
            return message;
        }
        async Task<MessageChannelRecoveryReceipt> QueryAsync()
        {
            var message = await QueryMessageAsync();
            Assert.Null(message.Error);
            return message.Result!.Value.Deserialize<MessageChannelRecoveryReceipt>()!;
        }
        Task? runtimeRetirement = null;
        try
        {
            var lost = QueryAsync();
            await cancelled.Task;
            Assert.False(lost.IsCompleted);
            Assert.Same(scope, wire.Registry.RecoveryRegistry.GetScope(ticket.ScopeId));
            if (supersession == 0)
                await fixture.ReconnectAcrossReplayGapAsync();
            else if (supersession == 1)
                await fixture.ReconnectWithChangesAsync(() =>
                {
                    using var batch = AgentChatProjectionBatch.Begin();
                    fixture.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("replacement tail")] });
                });
            else
            {
                await fixture.ReplaceEpochAsync(history =>
                {
                    using var batch = AgentChatProjectionBatch.Begin();
                    history.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("replacement tail")] });
                });
                runtimeRetirement = fixture.Runtime.DisposeAsync().AsTask();
            }
            await fixture.Remote.InterruptAsync(CancellationToken.None);
            var peer = new TransportPeerIdentity
            {
                AuthenticationScheme = "synthetic", StablePeerId = "peer",
                UserEntityId = "11111111-1111-1111-1111-111111111111",
            };
            await Assert.ThrowsAsync<AgentSessionUnavailableException>(() =>
                fixture.Host.OpenCanonicalReplayControlAsync(peer, read, CancellationToken.None));
            Assert.False(lost.IsCompleted);
            Assert.Same(scope, wire.Registry.RecoveryRegistry.GetScope(ticket.ScopeId));
            if (supersession != 0) Assert.False(scope.DisposeAsync().IsCompleted);
            release.TrySetResult();
            await Assert.ThrowsAsync<ChannelClosedException>(() => lost);
            if (runtimeRetirement is not null) await runtimeRetirement;
            if (supersession != 0)
                Assert.Throws<TransportException>(() => wire.Registry.RecoveryRegistry.GetScope(ticket.ScopeId));
            await fixture.Remote.DrainCanonicalRecoveryAsync();
            await output.DrainHistoryAsync();
            fixture.Authorizer.Setup(value => value.AuthorizeAsync(It.IsAny<TransportPeerIdentity>(),
                It.IsAny<AgentSessionAuthorizationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AgentSessionAuthorizationDecision { IsAllowed = false });
            try
            {
                var denied = await QueryMessageAsync();
                Assert.Null(denied.Result);
                Assert.Equal("canonical-retirement-failed", denied.Error?.Code);
                Assert.Equal(command, denied.Error?.CorrelationId);
            }
            finally
            {
                fixture.Authorizer.Setup(value => value.AuthorizeAsync(It.IsAny<TransportPeerIdentity>(),
                    It.IsAny<AgentSessionAuthorizationRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new AgentSessionAuthorizationDecision { IsAllowed = true });
            }
            var replayed = await QueryAsync();
            Assert.Equal(ticket, replayed.Ticket);
            Assert.Equal(ticket.Generation, replayed.RetiredThrough);
            Assert.Equal(3, lostReplies);
            Assert.Same(source, fixture.Source);
            Assert.Same(graph, output.GraphRetirement);
            Assert.False(source.Failure.IsCompleted);
            var ordinary = (await output.CaptureCanonicalDisplayHistoryAsync()).Select(item =>
                string.Concat(item.Contents.OfType<TextContent>().Select(text => text.Text))).ToArray();
            Assert.Equal(supersession == 0 ? ["baseline", "", "last"]
                : new[] { "baseline", "", "last", "replacement tail" }, ordinary);
            for (var index = 0; index < original.Length; index++)
            {
                Assert.Same(original[index], output.HistorySlots[index]);
                Assert.Same(original[index].Model, output.HistorySlots[index].Model);
                Assert.Same(original[index].Group, output.HistorySlots[index].Group);
            }
            var body = Assert.IsType<FunctionCallContent>(await source.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = source.Snapshot.AgentSessionId, Payload = bodyReference,
            }));
            Assert.Equal("call", body.CallId);
            Assert.Equal(new string('x', 8192),
                JsonSerializer.SerializeToElement(body.Arguments).GetProperty("complete").GetString());
        }
        finally { release.TrySetResult(); }
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task CanonicalRetirementAuthority_RejectsWrongEpochAttachmentRootScopeAndRevokedAuthorization()
    {
        var reporter = TestContext.Current.TestOutputHelper
            ?? throw new InvalidOperationException("The authority test requires its captured output helper.");
        await using var wire = await CanonicalRecoveryWire.CreateAsync(message => reporter.WriteLine(message));
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(fixture.Source);
        await output.DisplayHistoryHydrated;
        await fixture.ReconnectWithChangesAsync(() =>
        {
            using var owner = AgentChatProjectionBatch.Begin();
            fixture.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("authorized")] });
        });
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        await output.DrainHistoryAsync();
        var valid = Assert.Single(wire.RetirementRequests);
        var peer = new TransportPeerIdentity
        {
            AuthenticationScheme = "synthetic", StablePeerId = "peer",
            UserEntityId = "11111111-1111-1111-1111-111111111111",
        };
        var otherAttachment = Guid.NewGuid();
        CanonicalReplayRetirementRequest[] invalid =
        [
            valid with { Identity = valid.Identity with { RuntimeEpoch = new() { Value = Guid.NewGuid() } } },
            valid with { Identity = valid.Identity with { SnapshotId = "another immutable snapshot" } },
            valid with { Identity = valid.Identity with { DisplayGeneration = valid.Identity.DisplayGeneration + 1 } },
            valid with { Identity = valid.Identity with { AllocationId = Guid.NewGuid() } },
            valid with { Session = valid.Session with { AttachmentToken = Guid.NewGuid().ToString("N") } },
            valid with { Session = valid.Session with { ExpectedOwningProfileEntityId = "another-owner" } },
            valid with { Session = valid.Session with { ExpectedOwnershipGeneration = 2 } },
            valid with { Authority = valid.Authority! with
            {
                Credential = valid.Authority.Credential with { Proof = new string('0', 64) },
            } },
            valid with
            {
                Session = valid.Session with { AttachmentGenerationId = otherAttachment },
                Identity = valid.Identity with { AttachmentGenerationId = otherAttachment },
            },
            valid with { Ticket = valid.Ticket with { ScopeId = Guid.NewGuid() } },
        ];
        foreach (var request in invalid)
            await Assert.ThrowsAsync<AgentSessionUnavailableException>(() =>
                fixture.Host.RetireCanonicalControlAsync(peer, request, CancellationToken.None, wire.Registry.RecoveryRegistry));
        await Assert.ThrowsAsync<RemoteAgentProtocolException>(() =>
            fixture.Host.RetireCanonicalControlAsync(peer,
                valid with { Ticket = valid.Ticket with { AllocationId = Guid.NewGuid() } }, CancellationToken.None,
                wire.Registry.RecoveryRegistry));
        fixture.Authorizer.Setup(value => value.AuthorizeAsync(It.IsAny<TransportPeerIdentity>(),
            It.IsAny<AgentSessionAuthorizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentSessionAuthorizationDecision { IsAllowed = false });
        try
        {
            await Assert.ThrowsAsync<AgentSessionUnavailableException>(() =>
                fixture.Host.RetireCanonicalControlAsync(peer, valid, CancellationToken.None, wire.Registry.RecoveryRegistry));
        }
        finally
        {
            fixture.Authorizer.Setup(value => value.AuthorizeAsync(It.IsAny<TransportPeerIdentity>(),
                It.IsAny<AgentSessionAuthorizationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AgentSessionAuthorizationDecision { IsAllowed = true });
        }
        Assert.Equal(valid.Ticket, (await fixture.Host.RetireCanonicalControlAsync(
            peer, valid, CancellationToken.None, wire.Registry.RecoveryRegistry)).Ticket);
        Assert.False(Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source).Failure.IsCompleted);
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task PartialGraphAck_PhysicalControlLossReplaysFromExactAckWhileLivePressureAndPublicationAreHeld()
    {
        var reporter = TestContext.Current.TestOutputHelper
            ?? throw new InvalidOperationException("The pressure test requires its captured output helper.");
        await using var wire = await CanonicalRecoveryWire.CreateAsync(message => reporter.WriteLine(message));
        await this.RunCanonicalControlPressureAsync(wire, partialAckLoss: true);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task ControlOnlyLoss_ReconcilesExactTicketAcrossHttpConnectionsWithoutAnotherMainAttachment(int loss)
    {
        var reporter = TestContext.Current.TestOutputHelper
            ?? throw new InvalidOperationException("The recovery test requires its captured output helper.");
        reporter.WriteLine($"control recovery: starting loss={loss}");
        await using var wire = await CanonicalRecoveryWire.CreateAsync(message => reporter.WriteLine(message));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var queries = 0;
        var readsAtServer = 0;
        Task? concurrentRetirement = null;
        wire.DropOriginalRetirementAcknowledgement = loss is 3 or 5;
        wire.WrapOpened = async (request, channel) =>
        {
            if (request.GetProperty("type").GetString() == "read-agent-canonical-changes" &&
                Interlocked.Increment(ref reads) == 1)
            {
                await entered.Task;
                if (loss == 1)
                    throw new RecoverableChannelOpenException(new EndOfStreamException("synthetic lost open result"), channel);
                if (loss == 4)
                {
                    wire.Observe("control recovery: aborting admitted physical control");
                    wire.AbortControl(request.GetProperty(MessageChannelRecoveryTicket.RequestProperty)
                        .Deserialize<MessageChannelRecoveryTicket>()!);
                    return channel;
                }
                if (loss == 5)
                {
                    concurrentRetirement = channel.DisposeAsync().AsTask();
                    Assert.Same(concurrentRetirement, channel.DisposeAsync().AsTask());
                }
                return new FailedControlChannel(channel, null);
            }
            if (request.GetProperty("type").GetString() == "retire-agent-canonical-control" &&
                Interlocked.Increment(ref queries) == 1 && loss == 2)
                return new FailedControlChannel(channel, null);
            return channel;
        };
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire);
        wire.BeforeRetirementReceipt = () => Assert.Equal(0, fixture.ControlListener.ActiveHandleCount);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        var graph = output.GraphRetirement;
        var original = output.HistorySlots.ToArray();
        var before = Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume());
        var page = await source.ReadDisplayHistoryAsync(new() { Snapshot = source.Snapshot });
        var bodyReference = Assert.Single(page.Messages.SelectMany(row => row.ToolPayloads));
        fixture.Runtime.BeforeCanonicalControlReadAsync = async token =>
        {
            if (Interlocked.Increment(ref readsAtServer) != 1) return;
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            wire.Observe("control recovery: server read entered");
            await release.Task;
        };
        try
        {
            await fixture.ReconnectWithChangesAsync(() =>
            {
                using var owner = AgentChatProjectionBatch.Begin();
                fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("corrected")] });
            });
            await entered.Task;
            wire.Observe("control recovery: admitted read observed");
            await cancelled.Task;
            wire.Observe("control recovery: read cancellation observed");
            var mainConnections = fixture.MainConnectionCount();
            var recovery = fixture.Remote.DrainCanonicalRecoveryAsync();
            Assert.False(recovery.IsCompleted);
            Assert.Equal(before.Applied, Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied);
            Assert.False(source.Failure.IsCompleted);
            await fixture.Remote.InterruptAsync(CancellationToken.None);
            wire.Observe("control recovery: healthy main interrupt acknowledged");
            Assert.Equal(mainConnections, fixture.MainConnectionCount());
            release.TrySetResult();
            await recovery;
            if (concurrentRetirement is not null) await concurrentRetirement;
            wire.Observe("control recovery: graph recovery acknowledged");
            await output.DrainHistoryAsync();
            Assert.Equal(mainConnections, fixture.MainConnectionCount());
            Assert.Same(source, fixture.Source);
            Assert.Same(graph, output.GraphRetirement);
            Assert.False(source.Failure.IsCompleted);
            var requests = fixture.ControlRequests.ToArray();
            Assert.Equal(2, requests.Length);
            Assert.Equal(before.Applied, Assert.IsType<ReadCanonicalDisplayChanges>(requests[0].Range).After);
            Assert.Equal(before.Applied, Assert.IsType<ReadCanonicalDisplayChanges>(requests[1].Range).After);
            Assert.NotEqual(requests[0].Identity.CommandId, requests[1].Identity.CommandId);
            Assert.Equal(requests[0].Identity.AttachmentGenerationId, requests[1].Identity.AttachmentGenerationId);
            Assert.Equal(requests[0].Identity.AllocationId, requests[1].Identity.AllocationId);
            Assert.Equal(loss == 2 ? 3 : 2, wire.RetirementRequests.Count);
            if (loss == 2)
                Assert.Equal(
                    JsonSerializer.Serialize(wire.RetirementRequests.ElementAt(0), AgentSessionProtocolCodec.Options),
                    JsonSerializer.Serialize(wire.RetirementRequests.ElementAt(1), AgentSessionProtocolCodec.Options));
            Assert.Equal(["corrected", "", "last"],
                (await output.CaptureCanonicalDisplayHistoryAsync()).Select(item =>
                    string.Concat(item.Contents.OfType<TextContent>().Select(text => text.Text))));
            var body = Assert.IsType<FunctionCallContent>(await source.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = source.Snapshot.AgentSessionId, Payload = bodyReference,
            }));
            Assert.Equal("call", body.CallId);
            Assert.Equal(new string('x', 8192),
                JsonSerializer.SerializeToElement(body.Arguments).GetProperty("complete").GetString());
            for (var index = 0; index < original.Length; index++)
            {
                Assert.Same(original[index], output.HistorySlots[index]);
                Assert.Same(original[index].Model, output.HistorySlots[index].Model);
                Assert.Same(original[index].Group, output.HistorySlots[index].Group);
            }
            Assert.Equal(0, fixture.ControlListener.ActiveHandleCount);
            Assert.True(wire.AuthenticatedConnections >= 4);
            if (loss is 3 or 5) await wire.RetirementAcknowledgementDropped.Task;
        }
        finally { release.TrySetResult(); }
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    private sealed class RecoveryServerChannel(
        IMessageChannel inner, MessageChannelRecoveryRegistry registry) : IMessageChannel, IMessageChannelRecoveryServer
    {
        public MessageChannelRecoveryRegistry RecoveryRegistry => registry;
        public ChannelReader<JsonElement> Reader => inner.Reader;
        public ChannelWriter<JsonElement> Writer => inner.Writer;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class ObservedRootServerChannel(IMessageChannel inner, ChannelReader<JsonElement> reader,
        ChannelWriter<JsonElement> writer) : IMessageChannel, IMessageChannelRecoveryServer
    {
        public object AdmissionIdentity => inner.AdmissionIdentity;
        public MessageChannelRecoveryRegistry? RecoveryRegistry => (inner as IMessageChannelRecoveryServer)?.RecoveryRegistry;
        public bool SupportsRecoveryControl => (inner as IMessageChannelRecoveryServer)?.SupportsRecoveryControl == true;
        public ChannelReader<JsonElement> Reader => reader;
        public ChannelWriter<JsonElement> Writer => writer;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class RootMainListener(Func<JsonElement, IMessageChannel, CancellationToken, Task<IAsyncDisposable>> open)
        : ITransportListener
    {
        public async Task<IAsyncDisposable?> OnChannelOpenAsync(JsonElement request, IMessageChannel channel,
            CancellationToken ct = default)
            => request.GetProperty("type").GetString() == "attach-agent-session" ? await open(request, channel, ct) : null;
        public Task<IAsyncDisposable?> OnStreamOpenAsync(JsonElement request, Stream stream, CancellationToken ct = default)
            => Task.FromResult<IAsyncDisposable?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RootMainOwner(RemoteAgentAttachmentLease attachment) : IAsyncDisposable
    {
        private readonly Lazy<Task> retirement = new(async () =>
        {
            await attachment.MarkTransportLostAsync();
            await attachment.DisposeAsync();
        });
        public ValueTask DisposeAsync() => new(this.retirement.Value);
    }

    private sealed class RecoveryListenerDecorator(AgentSessionTransportListener inner, CanonicalRecoveryWire wire)
        : ITransportListener, IChannelRecoveryControlListener
    {
        public async Task<IAsyncDisposable?> OnChannelOpenAsync(JsonElement request, IMessageChannel channel,
            CancellationToken ct = default)
        {
            var owner = await inner.OnChannelOpenAsync(request, channel, ct);
            if (owner is not null && wire.WrapLeaseAsync is { } wrapAsync)
                owner = await wrapAsync(request, owner);
            return owner is not null && wire.WrapLease is { } wrap ? wrap(request, owner) : owner;
        }
        public async Task<JsonElement?> OnRecoveryControlAsync(JsonElement request, IMessageChannel admittedChannel,
            CancellationToken cancellationToken)
        {
            if (request.GetProperty("type").GetString() is "execute-agent-interaction" or "reconcile-agent-interaction" or
                "read-agent-interaction" or "ack-agent-interaction")
                wire.InteractionRequests.Enqueue((request.GetProperty("type").GetString()!,
                    request.GetProperty("request").Deserialize<AgentSessionInteractionRequest>(AgentSessionProtocolCodec.Options)!));
            if (wire.BeforeRecoveryControlAsync is { } beforeControl)
                await beforeControl(request, cancellationToken);
            if (request.GetProperty("type").GetString() == "ack-agent-main-delivery")
                wire.MainDeliveryRequests.Enqueue(request.GetProperty("request")
                    .Deserialize<AgentSessionMainDeliveryAcknowledgement>(AgentSessionProtocolCodec.Options)!);
            if (request.GetProperty("type").GetString() == "retire-canonical-query")
            {
                var batch = request.GetProperty("request").Deserialize<CanonicalQueryRetirementBatch>(
                    AgentSessionProtocolCodec.Options)!;
                wire.RecoveryBatches.Enqueue(batch);
                wire.RecoveryControlObserved?.Invoke(batch);
                wire.RecoveryControlEntered.TrySetResult();
            }
            return await inner.OnRecoveryControlAsync(request, admittedChannel, cancellationToken);
        }
        public Task<IAsyncDisposable?> OnStreamOpenAsync(JsonElement request, Stream stream, CancellationToken ct = default)
            => inner.OnStreamOpenAsync(request, stream, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task OwnedPhysicalConnectCancellation_RetiresFailedOpeningWithoutAReplacementCarrier()
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wire.OpenAsync(
            JsonSerializer.SerializeToElement(new { type = "synthetic-owned-canceled-connect" }), cancellation.Token));
        await wire.DisposeAsync();
        var sockets = wire.SocketOwners;
        Assert.Equal(1, sockets.Attempts);
        Assert.Equal(1, sockets.Failed);
        Assert.Equal(1, sockets.FailedClosed);
        Assert.Equal(0, sockets.Pending);
        Assert.Equal(0, sockets.Clients);
        Assert.Equal(0, sockets.Servers);
        Assert.Equal(0, sockets.Reads);
        Assert.Equal(0, sockets.Writes);
    }

    private sealed class CanonicalRecoveryWire : IAsyncDisposable
    {
        private readonly Lazy<Task> retirement;
        private readonly CancellationTokenSource stopping = new();
        private readonly ConcurrentBag<HttpTransport> clients = [];
        private readonly ConcurrentBag<RetirementLossSocket> clientSockets = [];
        private readonly ConcurrentBag<RetirementLossSocket> serverSockets = [];
        private int socketAttempts;
        private int pendingSockets;
        private int peakPendingSockets;
        private int failedSockets;
        private int failedSocketsClosed;
        private readonly ConcurrentBag<Task> serverRuns = [];
        private readonly ConcurrentBag<Task> reverseInterruptions = [];
        private WebApplication application = null!;
        private Uri address = null!;
        private int authenticated;
        private long transportFrames;
        private long transportBytes;
        internal (long Frames, long Bytes) TransportWork =>
            (Interlocked.Read(ref this.transportFrames), Interlocked.Read(ref this.transportBytes));
        internal void ObserveTransportWork(long frames, long bytes)
        {
            Interlocked.Add(ref this.transportFrames, frames);
            Interlocked.Add(ref this.transportBytes, bytes);
        }
        internal void ObserveTransportFrame(JsonElement frame) =>
            this.ObserveTransportWork(1, System.Text.Encoding.UTF8.GetByteCount(frame.GetRawText()));
        private readonly ConcurrentDictionary<string, byte> controlAllocations = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<Guid, (ClientWebSocket Socket, string Connection)> openedControls = [];
        private readonly ConcurrentDictionary<string, byte> abortedConnections = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, (string Kind, Guid? Allocation)> physicalAborts = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<Exception, PhysicalReceiveObservation> physicalReceiveFailures =
            new(ReferenceEqualityComparer.Instance);
        internal IReadOnlyDictionary<Exception, PhysicalReceiveObservation> PhysicalReceiveFailures => this.physicalReceiveFailures;
        internal sealed record PhysicalReceiveObservation(WebSocket Socket, WebSocket PhysicalSocket, Guid SocketId,
            string? Connection, bool AbortRequested, string? AbortKind, Guid? AbortAllocation,
            (int Reads, int Writes, bool Retired) AtReceive, WebSocketState State,
            WebSocketError ErrorCode, bool Stopping, Task PhysicalRetirement);
        private readonly ConcurrentDictionary<Exception, (RetirementLossSocket Socket, string Connection, string Channel, Guid Operation)> physicalReplyFailures =
            new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentQueue<(string Connection, Exception Error)> retiredPhysicalFailures = [];
        private (ClientWebSocket Socket, string Connection)? main;
        private HttpTransport? mainTransport;
        private TaskCompletionSource? nextMainOpen;
        private readonly ConcurrentDictionary<string, TaskCompletionSource> attachmentMainGates = new(StringComparer.Ordinal);
        private readonly AsyncLocal<TransportPeerIdentity?> serverPeer = new();
        internal TransportPeerIdentity? AuthenticatedServerPeer { get; set; }
        internal bool ReuseMainTransport { get; set; }
        internal bool UseReverse { get; set; }
        internal bool ForceDisposedMainReceiveAfterAbort { get; set; }
        internal int DisposedMainReceives;
        internal Func<JsonElement, CancellationToken, ValueTask<bool>>? BeforeReverseServerFrameAsync { get; set; }
        internal Func<JsonElement, CancellationToken, ValueTask<bool>>? BeforeServerFrameAsync { get; set; }
        internal Action<JsonElement>? AfterServerFrame { get; set; }
        internal Func<JsonElement, bool>? DropClientFrame { get; set; }
        internal Func<JsonElement, CancellationToken, Task>? BeforeRecoveryControlAsync { get; set; }
        internal ConcurrentQueue<(string Operation, AgentSessionInteractionRequest Request)> InteractionRequests { get; } = new();
        internal ConcurrentQueue<AgentSessionMainDeliveryAcknowledgement> MainDeliveryRequests { get; } = new();
        internal Func<JsonElement, string?, CancellationToken, Task<IMessageChannel>>? OpenReverseAsync { get; set; }
        internal Func<MessageChannelRecoveryTicket, Task>? AbortReverseControlAsync { get; set; }
        internal Func<Task>? AbortReverseMainAsync { get; set; }
        internal void RecordReverseConnection() => Interlocked.Increment(ref this.authenticated);
        internal TransportPeerIdentity RequireAuthenticatedServerPeer() => this.serverPeer.Value
            ?? throw new UnauthorizedAccessException("No authenticated HTTP connection peer is available.");
        internal TaskCompletionSource BlockNextMainOpen(string? attachmentToken = null)
        {
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (attachmentToken is not null)
            {
                if (!this.attachmentMainGates.TryAdd(attachmentToken, next))
                    throw new InvalidOperationException("The attachment already owns a MAIN opening gate.");
                return next;
            }
            if (Interlocked.CompareExchange(ref this.nextMainOpen, next, null) is not null)
                throw new InvalidOperationException("A main opening gate is already owned.");
            return next;
        }
        internal bool DropOriginalRetirementAcknowledgement { get; set; }
        internal TaskCompletionSource RetirementAcknowledgementDropped { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TransportRegistry Registry { get; } = new();
        internal ConcurrentQueue<CanonicalReplayRetirementRequest> RetirementRequests { get; } = new();
        internal ConcurrentQueue<CanonicalReplayControlRequest> DisplayReadRequests { get; } = new();
        internal ConcurrentQueue<CanonicalQueryRetirementBatch> RecoveryBatches { get; } = new();
        internal TaskCompletionSource RecoveryControlEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Action<CanonicalQueryRetirementBatch>? RecoveryControlObserved { get; set; }
        internal bool RejectMainOpen { get; set; }
        internal TaskCompletionSource MainOpenRejected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<JsonElement, IMessageChannel, Task<IMessageChannel>>? WrapOpened { get; set; }
        internal Func<JsonElement, IMessageChannel, IMessageChannel>? WrapServerControlChannel { get; set; }
        internal bool DeclineInteractionControl { get; set; }
        internal bool StrictLegacyServer { get; set; }
        internal int StrictLegacyMainOpens;
        internal Func<JsonElement, Task>? BeforeChannelOpenAsync { get; set; }
        internal Func<JsonElement, IAsyncDisposable, IAsyncDisposable>? WrapLease { get; set; }
        internal Func<JsonElement, IAsyncDisposable, Task<IAsyncDisposable>>? WrapLeaseAsync { get; set; }
        internal int AuthenticatedConnections => Volatile.Read(ref this.authenticated);
        internal SocketOwnerSnapshot SocketOwners
        {
            get
            {
                var clients = this.clientSockets.Select(socket => socket.Owners).ToArray();
                var servers = this.serverSockets.Select(socket => socket.Owners).ToArray();
                return new(Volatile.Read(ref this.socketAttempts), Volatile.Read(ref this.pendingSockets),
                    Volatile.Read(ref this.peakPendingSockets), Volatile.Read(ref this.failedSockets),
                    Volatile.Read(ref this.failedSocketsClosed), clients.Length, clients.Count(socket => socket.Retired),
                    servers.Length, servers.Count(socket => socket.Retired),
                    clients.Sum(socket => socket.Reads) + servers.Sum(socket => socket.Reads),
                    clients.Sum(socket => socket.Writes) + servers.Sum(socket => socket.Writes));
            }
        }
        internal readonly record struct SocketOwnerSnapshot(
            int Attempts, int Pending, int PeakPending, int Failed, int FailedClosed,
            int Clients, int RetiredClients, int Servers, int RetiredServers, int Reads, int Writes);
        internal void ObserveSocketOwners(string stage) =>
            this.Observe($"owned socket scope {stage}; loopback-port={this.address.Port}; {this.SocketOwners}");
        internal required Action<string> Observe { get; init; }
        internal Action? BeforeRetirementReceipt { get; set; }

        private CanonicalRecoveryWire() => this.retirement = new(this.RetireAsync);

        internal static async Task<CanonicalRecoveryWire> CreateAsync(Action<string> observe)
        {
            var wire = new CanonicalRecoveryWire { Observe = observe };
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Tests", ContentRootPath = AppContext.BaseDirectory,
            });
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            builder.Services.AddRouting();
            var application = wire.application = builder.Build();
            application.UseWebSockets();
            application.Run(async context =>
            {
                if (context.Request.Headers.Authorization != "Bearer synthetic-canonical-recovery")
                {
                    context.Response.StatusCode = 401;
                    return;
                }
                Interlocked.Increment(ref wire.authenticated);
                wire.serverPeer.Value = wire.AuthenticatedServerPeer;
                using var accepted = await context.WebSockets.AcceptWebSocketAsync();
                var connection = context.Request.Headers["X-Synthetic-Connection"].ToString();
                using var socket = wire.CreatePhysicalServerSocket(accepted, connection);
                var server = new ServerHttpTransport(socket, wire.Registry);
                async Task RunServerAsync()
                {
                    List<Exception> failures = [];
                    Task? execution = null;
                    Task? retirement = null;
                    try { await (execution = server.RunAsync(wire.stopping.Token)); }
                    catch (Exception error) { failures.Add(error); }
                    try { await (retirement = server.DisposeAsync().AsTask()); }
                    catch (Exception error)
                    {
                        if (!failures.Any(previous => ReferenceEquals(previous, error))) failures.Add(error);
                    }
                    List<Exception> unexpected = [];
                    foreach (var error in failures)
                    {
                        wire.ObservePhysicalReceiveRetirement(error, socket, connection, execution, retirement);
                        if (wire.IsRetiredPhysicalFailure(error, socket, connection))
                        {
                            wire.retiredPhysicalFailures.Enqueue((connection, error));
                            wire.Observe($"control recovery: exact physical server failure retained after socket/read/write retirement; connection={connection}");
                        }
                        else unexpected.Add(error);
                    }
                    if (unexpected.Count == 1)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(unexpected[0]).Throw();
                    if (unexpected.Count > 1)
                        throw new AggregateException("Synthetic server execution and retirement failed.", unexpected);
                }
                var running = RunServerAsync();
                wire.serverRuns.Add(running);
                try { await running; }
                catch (OperationCanceledException) when (wire.stopping.IsCancellationRequested) { }
            });
            await application.StartAsync();
            wire.address = new UriBuilder(application.Urls.Single()) { Scheme = "ws" }.Uri;
            return wire;
        }

        internal WebSocket CreatePhysicalServerSocket(WebSocket inner, string connection)
        {
            var socket = new RetirementLossSocket(inner, this, connection: connection);
            this.serverSockets.Add(socket);
            return socket;
        }

        internal void RecordPhysicalAbort(string connection, string kind, Guid? allocation)
        {
            this.physicalAborts.TryAdd(connection, (kind, allocation));
            this.abortedConnections.TryAdd(connection, 0);
        }

        internal bool IsRetiredPhysicalReceiveFailure(Exception error)
            => this.physicalReceiveFailures.TryGetValue(error, out var observed) &&
                observed.Connection is { } connection &&
                this.IsRetiredPhysicalFailure(error, observed.Socket, connection);

        private void ObservePhysicalReceiveRetirement(Exception error, WebSocket socket, string connection,
            Task? execution, Task? retirement)
        {
            IEnumerable<Exception> errors = error is AggregateException aggregate ? aggregate.Flatten().InnerExceptions : [error];
            foreach (var original in errors)
                if (this.physicalReceiveFailures.TryGetValue(original, out var observed) &&
                    ReferenceEquals(observed.Socket, socket) && observed.Connection == connection)
                {
                    var owners = ((RetirementLossSocket)socket).Owners;
                    this.Observe($"control recovery: physical receive attribution; connection={connection}; " +
                        $"socket={observed.SocketId}; abort={observed.AbortRequested}/{observed.AbortKind}/{observed.AbortAllocation}; " +
                        $"atReceive={observed.AtReceive}; state={observed.State}; error={observed.ErrorCode}; " +
                        $"stopping={observed.Stopping}; atClassification={owners}; " +
                        $"physicalReceipt={observed.PhysicalRetirement.Status}; " +
                        $"serverExecution={execution?.Status}; serverRetirement={retirement?.Status}");
                }
        }

        private bool IsRetiredPhysicalFailure(Exception error, WebSocket socket, string connection)
        {
            if (!this.abortedConnections.ContainsKey(connection) ||
                socket is not RetirementLossSocket { PhysicallyRetired: true }) return false;
            if (error is WebSocketException) return true;
            if (error is not AggregateException aggregate) return false;
            var failures = aggregate.Flatten().InnerExceptions;
            // A completed server task is not proof: only exact observed reply failures
            // after this socket's physical IO scopes and disposal are eligible.
            return failures.Count > 0 && failures.All(failure =>
                this.physicalReplyFailures.TryGetValue(failure, out var owned)
                && ReferenceEquals(owned.Socket, socket) && owned.Connection == connection);
        }

        internal HttpTransport MainHttpTransport => this.mainTransport
            ?? throw new InvalidOperationException("No owned main HTTP transport exists.");
        internal Func<TransportFrame, Task>? BeforeClientSendAsync { get; set; }
        internal bool ObservePhysicalMainWrites { get; set; }

        internal async Task<IMessageChannel> OpenAsync(JsonElement request, CancellationToken cancellationToken,
            string? attachmentContext = null)
        {
            this.Observe($"control recovery: independent open {request.GetProperty("type").GetString()}");
            if (request.GetProperty("type").GetString() == "attach-agent-session" && this.RejectMainOpen)
            {
                this.MainOpenRejected.TrySetResult();
                throw RemoteAgentSessionException.FromWire(new()
                {
                    Message = "synthetic authorization was revoked", Code = "unauthorized",
                    Operation = "attach-agent-session", IsRetryable = false, CorrelationId = Guid.NewGuid(),
                });
            }

            if (request.GetProperty("type").GetString() is "read-agent-canonical-changes" or "read-agent-canonical-display")
            {
                var ticket = request.GetProperty(MessageChannelRecoveryTicket.RequestProperty)
                    .Deserialize<MessageChannelRecoveryTicket>()!;
                this.controlAllocations.TryAdd(ticket.AllocationId.ToString("D"), 0);
            }
            if (request.GetProperty("type").GetString() == "retire-agent-canonical-control")
                this.RetirementRequests.Enqueue(request.GetProperty("request")
                    .Deserialize<CanonicalReplayRetirementRequest>(AgentSessionProtocolCodec.Options)!);
            var mainOpen = request.GetProperty("type").GetString() == "attach-agent-session";
            if (mainOpen && this.attachmentMainGates.TryRemove(
                AgentSessionProtocolCodec.DeserializeOpen(request).AttachmentToken, out var attachmentGate))
                await attachmentGate.Task.WaitAsync(cancellationToken);
            if (mainOpen && Interlocked.Exchange(ref this.nextMainOpen, null) is { } nextOpen)
                await nextOpen.Task.WaitAsync(cancellationToken);
            if (this.OpenReverseAsync is { } openReverse)
            {
                var reverseChannel = await openReverse(request, attachmentContext, cancellationToken);
                return this.WrapOpened is { } reverseWrap ? await reverseWrap(request, reverseChannel) : reverseChannel;
            }
            if ((mainOpen || request.GetProperty("type").GetString() is "observe-agent-session-restart" or AgentSessionFeatureDiscovery.Route) &&
                this.ReuseMainTransport && this.mainTransport is { } existing)
            {
                var reused = await existing.ConnectToMessageChannelAsync(request, cancellationToken);
                return this.WrapOpened is { } reuseWrap ? await reuseWrap(request, reused) : reused;
            }
            var socket = new ClientWebSocket();
            var connection = Guid.NewGuid().ToString("N");
            socket.Options.SetRequestHeader("Authorization", "Bearer synthetic-canonical-recovery");
            socket.Options.SetRequestHeader("X-Synthetic-Connection", connection);
            Interlocked.Increment(ref this.socketAttempts);
            var pending = Interlocked.Increment(ref this.pendingSockets);
            int previous;
            do { previous = Volatile.Read(ref this.peakPendingSockets); }
            while (pending > previous && Interlocked.CompareExchange(ref this.peakPendingSockets, pending, previous) != previous);
            var connected = false;
            try
            {
                await socket.ConnectAsync(this.address, cancellationToken);
                connected = true;
            }
            finally
            {
                Interlocked.Decrement(ref this.pendingSockets);
                if (!connected)
                {
                    Interlocked.Increment(ref this.failedSockets);
                    if (socket.State == WebSocketState.Closed) Interlocked.Increment(ref this.failedSocketsClosed);
                    this.Observe($"owned socket OPEN failed; connection={connection}; operation={request.GetProperty("type").GetString()}; " +
                        $"state={socket.State}; canceled={cancellationToken.IsCancellationRequested}");
                    this.ObserveSocketOwners("failed-opening");
                }
            }
            var physical = new RetirementLossSocket(socket, this, observeReceive: true,
                receiveFailure: mainOpen ? error =>
                {
                    if (!this.ForceDisposedMainReceiveAfterAbort || !this.abortedConnections.ContainsKey(connection))
                        return error;
                    Interlocked.Increment(ref this.DisposedMainReceives);
                    return new ObjectDisposedException("Synthetic actual aborted MAIN receive.", error);
                } : null);
            this.clientSockets.Add(physical);
            var client = new HttpTransport(physical) { RecoveryControlObserved = this.Observe };
            this.clients.Add(client);
            if (mainOpen) this.mainTransport = client;
            var channel = await client.ConnectToMessageChannelAsync(request, cancellationToken);
            if (request.TryGetProperty(MessageChannelRecoveryTicket.RequestProperty, out var openedTicket))
            {
                var ticket = openedTicket.Deserialize<MessageChannelRecoveryTicket>()!;
                this.openedControls.TryAdd(ticket.AllocationId, (socket, connection));
            }
            if (request.GetProperty("type").GetString() == "attach-agent-session") this.main = (socket, connection);
            return this.WrapOpened is { } wrap ? await wrap(request, channel) : channel;
        }

        internal void AbortMain()
        {
            if (this.AbortReverseMainAsync is { } interrupt)
            {
                this.reverseInterruptions.Add(interrupt());
                return;
            }
            var owned = this.main ?? throw new InvalidOperationException("No owned main connection exists.");
            this.mainTransport = null;
            this.RecordPhysicalAbort(owned.Connection, "main", null);
            this.Observe($"control recovery: intentional MAIN abort connection={owned.Connection}");
            owned.Socket.Abort();
        }

        internal void AbortControl(MessageChannelRecoveryTicket ticket)
        {
            if (this.AbortReverseControlAsync is { } interrupt)
            {
                this.reverseInterruptions.Add(interrupt(ticket));
                return;
            }
            var owned = this.openedControls[ticket.AllocationId];
            this.RecordPhysicalAbort(owned.Connection, "control", ticket.AllocationId);
            this.Observe($"control recovery: intentional CONTROL abort connection={owned.Connection}");
            owned.Socket.Abort();
        }

        public ValueTask DisposeAsync() => new(this.retirement.Value);

        private async Task RetireAsync()
        {
            List<Exception> failures = [];
            async Task RetireAsync(Func<ValueTask> retire)
            {
                try { await retire(); }
                catch (Exception error) { failures.Add(error); }
            }
            this.Observe("control recovery: final wire stopping cancellation");
            this.ObserveSocketOwners("before-wire-retirement");
            await RetireAsync(() => new(this.stopping.CancelAsync()));
            foreach (var interruption in this.reverseInterruptions)
                await RetireAsync(() => new(interruption));
            foreach (var client in this.clients) await RetireAsync(client.DisposeAsync);
            foreach (var running in this.serverRuns)
            {
                await RetireAsync(async () =>
                {
                    try { await running; }
                    catch (OperationCanceledException) when (this.stopping.IsCancellationRequested) { }
                });
            }
            await RetireAsync(() => new(this.application.StopAsync()));
            await RetireAsync(this.application.DisposeAsync);
            this.stopping.Dispose();
            this.ObserveSocketOwners("after-wire-retirement");
            if (failures.Count > 0) throw new AggregateException("Synthetic recovery wire retirement failed.", failures);
        }

        private sealed class RetirementLossSocket(WebSocket inner, CanonicalRecoveryWire wire,
            bool observeReceive = false, Func<Exception, Exception>? receiveFailure = null,
            string? connection = null) : WebSocket
        {
            private int disposed;
            private int reads;
            private int writes;
            private readonly Guid socketId = Guid.NewGuid();
            private readonly TaskCompletionSource physicalRetirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal (int Reads, int Writes, bool Retired) Owners =>
                (Volatile.Read(ref this.reads), Volatile.Read(ref this.writes), this.PhysicallyRetired);
            internal bool PhysicallyRetired => Volatile.Read(ref this.disposed) != 0
                && Volatile.Read(ref this.reads) == 0 && Volatile.Read(ref this.writes) == 0;
            public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
            public override string? CloseStatusDescription => inner.CloseStatusDescription;
            public override WebSocketState State => inner.State;
            public override string? SubProtocol => inner.SubProtocol;
            public override void Abort() => inner.Abort();
            public override void Dispose()
            {
                inner.Dispose();
                Volatile.Write(ref this.disposed, 1);
                this.ObservePhysicalRetirement();
            }
            private void ObservePhysicalRetirement()
            {
                if (this.PhysicallyRetired) this.physicalRetirement.TrySetResult();
            }
            public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken cancellationToken)
                => inner.CloseAsync(status, description, cancellationToken);
            public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken cancellationToken)
                => inner.CloseOutputAsync(status, description, cancellationToken);
            public override async Task<WebSocketReceiveResult> ReceiveAsync(
                ArraySegment<byte> buffer, CancellationToken cancellationToken)
            {
                using var readOwner = new PhysicalOwner(this, read: true);
                try
                {
                    var received = await inner.ReceiveAsync(buffer, cancellationToken);
                    if (!observeReceive && received.MessageType == WebSocketMessageType.Text)
                        wire.ObserveTransportWork(received.EndOfMessage ? 1 : 0, received.Count);
                    if (wire.ReuseMainTransport && received.MessageType == WebSocketMessageType.Text &&
                        received.EndOfMessage && buffer.AsSpan(0, received.Count).StartsWith("{\"type\":\"channel-close\""u8))
                        wire.Observe($"control recovery: logical CLOSE received; client={observeReceive}");
                    return received;
                }
                catch (Exception error) when (observeReceive)
                {
                    wire.Observe($"control recovery: physical receive {error.GetType().Name}; stopping={wire.stopping.IsCancellationRequested}");
                    if (receiveFailure is not null) throw receiveFailure(error);
                    throw;
                }
                catch (WebSocketException error)
                {
                    var marked = connection is not null && wire.abortedConnections.ContainsKey(connection);
                    var abort = connection is not null ? wire.physicalAborts.GetValueOrDefault(connection) : default;
                    var observed = new PhysicalReceiveObservation(this, inner, this.socketId, connection, marked,
                        abort.Kind, abort.Allocation, this.Owners, inner.State, error.WebSocketErrorCode,
                        wire.stopping.IsCancellationRequested, this.physicalRetirement.Task);
                    wire.physicalReceiveFailures.TryAdd(error, observed);
                    error.Data["CanonicalRecovery.PhysicalReceive"] = observed;
                    wire.Observe($"control recovery: server receive {error.GetType().Name}; connection={connection}; " +
                        $"stopping={wire.stopping.IsCancellationRequested}; marked={connection is not null && wire.abortedConnections.ContainsKey(connection)}; state={inner.State}");
                    throw;
                }
            }
            public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type,
                bool endOfMessage, CancellationToken cancellationToken)
            {
                using var writeOwner = new PhysicalOwner(this, read: false);
                if (observeReceive && type == WebSocketMessageType.Text && wire.DropClientFrame is { } drop)
                {
                    using var frame = JsonDocument.Parse(buffer.AsMemory());
                    if (drop(frame.RootElement)) return;
                }
                if (observeReceive && type == WebSocketMessageType.Text && wire.BeforeClientSendAsync is { } beforeSend)
                    await beforeSend(JsonSerializer.Deserialize<TransportFrame>(buffer.AsSpan())!);
                if (!observeReceive && type == WebSocketMessageType.Text)
                {
                    using var frame = JsonDocument.Parse(buffer.AsMemory());
                    var value = frame.RootElement;
                    if (wire.BeforeServerFrameAsync is { } beforeFrame &&
                        !await beforeFrame(value, cancellationToken)) return;
                    if (wire.ReuseMainTransport && value.GetProperty("type").GetString() == "channel-close")
                        wire.Observe("control recovery: server logical CLOSE send");
                    if (value.GetProperty("type").GetString() == "channel-retired" &&
                        value.TryGetProperty("payload", out var response) && response.ValueKind == JsonValueKind.Object)
                        wire.BeforeRetirementReceipt?.Invoke();
                    if (value.GetProperty("type").GetString() == "channel-retired" &&
                        value.TryGetProperty("channel-id", out var id) &&
                        wire.DropOriginalRetirementAcknowledgement &&
                        wire.controlAllocations.ContainsKey(id.GetString()!))
                    {
                        wire.RetirementAcknowledgementDropped.TrySetResult();
                        return;
                    }
                }
                if (observeReceive && wire.ReuseMainTransport && type == WebSocketMessageType.Text &&
                    buffer.AsSpan().StartsWith("{\"type\":\"channel-close\""u8))
                    wire.Observe("control recovery: client logical CLOSE send");
                var mainWrite = !observeReceive && wire.ObservePhysicalMainWrites && type == WebSocketMessageType.Text
                    ? JsonSerializer.Deserialize<TransportFrame>(buffer.AsSpan()) : null;
                var observeMain = mainWrite?.Type == TransportFrame.Types.ChannelMessage;
                using var cancellationObservation = observeMain
                    ? cancellationToken.Register(() => wire.Observe(
                        $"physical MAIN write token canceled connection={connection}; channel={mainWrite!.ChannelId}; " +
                        $"state={inner.State}; stopping={wire.stopping.IsCancellationRequested}"))
                    : default;
                if (observeMain)
                    wire.Observe($"physical MAIN socket write enter connection={connection}; channel={mainWrite!.ChannelId}; " +
                        $"state={inner.State}; canceled={cancellationToken.IsCancellationRequested}");
                try { await inner.SendAsync(buffer, type, endOfMessage, cancellationToken); }
                catch (OperationCanceledException error) when (observeMain)
                {
                    wire.Observe($"physical MAIN socket write canceled connection={connection}; channel={mainWrite!.ChannelId}; " +
                        $"state={inner.State}; suppliedCanceled={cancellationToken.IsCancellationRequested}; " +
                        $"sameToken={error.CancellationToken == cancellationToken}; stopping={wire.stopping.IsCancellationRequested}");
                    throw;
                }
                catch (WebSocketException error) when (!observeReceive && type == WebSocketMessageType.Text)
                {
                    var frame = JsonSerializer.Deserialize<TransportFrame>(buffer.AsSpan())!;
                    var operation = frame.Type == "channel-recovery-result"
                        ? frame.Payload?.Deserialize<ChannelRecoveryControlReply>()?.OperationId.ToString() : null;
                    if (frame.Type == "channel-recovery-result" && frame.ChannelId is { } channel
                        && Guid.TryParse(operation, out var operationId) && operationId != Guid.Empty
                        && inner.State == WebSocketState.Aborted
                        && connection is not null && wire.abortedConnections.ContainsKey(connection))
                        wire.physicalReplyFailures.TryAdd(error, (this, connection, channel, operationId));
                    wire.Observe($"control recovery: server send FAILED connection={connection}; type={frame.Type}; " +
                        $"operation={operation}; channel={frame.ChannelId}; stopping={wire.stopping.IsCancellationRequested}; " +
                        $"marked={connection is not null && wire.abortedConnections.ContainsKey(connection)}; state={inner.State}; " +
                        $"writeCancelled={cancellationToken.IsCancellationRequested}");
                    throw;
                }
                finally
                {
                    if (observeMain)
                        wire.Observe($"physical MAIN socket write settled connection={connection}; channel={mainWrite!.ChannelId}; " +
                            $"state={inner.State}; canceled={cancellationToken.IsCancellationRequested}");
                }
                if (!observeReceive && type == WebSocketMessageType.Text)
                {
                    wire.ObserveTransportWork(endOfMessage ? 1 : 0, buffer.Count);
                    using var frame = JsonDocument.Parse(buffer.AsMemory());
                    wire.AfterServerFrame?.Invoke(frame.RootElement);
                }
            }

            private sealed class PhysicalOwner : IDisposable
            {
                private readonly RetirementLossSocket socket;
                private readonly bool read;
                internal PhysicalOwner(RetirementLossSocket socket, bool read)
                {
                    this.socket = socket;
                    this.read = read;
                    if (read) Interlocked.Increment(ref socket.reads);
                    else Interlocked.Increment(ref socket.writes);
                }
                public void Dispose()
                {
                    if (this.read) Interlocked.Decrement(ref this.socket.reads);
                    else Interlocked.Decrement(ref this.socket.writes);
                    this.socket.ObservePhysicalRetirement();
                }
            }
        }
    }
}
