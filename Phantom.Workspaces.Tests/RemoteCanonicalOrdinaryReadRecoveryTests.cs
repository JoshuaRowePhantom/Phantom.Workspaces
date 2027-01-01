using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ProductionOrdinaryRead_GenuineOwnerCleanupFailureAcrossRebindIsFatalAndRetained(
        bool reverse, bool tool)
    {
        var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        var fixture = await ControlRecoveryFixture.CreateAsync(wire, production: true);
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        var page = await source.ReadDisplayHistoryAsync(new() { Snapshot = source.Snapshot });
        var payload = Assert.Single(page.Messages.SelectMany(row => row.ToolPayloads));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidDataException("Synthetic actual ordinary owner cleanup failure.");
        FailingOrdinaryReadOwner? failedOwner = null;
        CanonicalReplayControlRequest? original = null;
        var reads = wire.DisplayReadRequests.Count;
        wire.WrapLease = (open, owner) =>
        {
            if (open.GetProperty("type").GetString() != "read-agent-canonical-display" || failedOwner is not null)
                return owner;
            original = open.GetProperty("request").Deserialize<CanonicalReplayControlRequest>(AgentSessionProtocolCodec.Options)!;
            return failedOwner = new(owner, entered, release, failure);
        };
        wire.WrapOpened = (open, channel) => Task.FromResult<IMessageChannel>(
            open.GetProperty("type").GetString() == "read-agent-canonical-display"
                ? new FailedControlChannel(channel, null) : channel);
        Exception? primary = null;
        RemoteDisplayReadCleanupException? readFailure = null;
        List<Exception> cleanup = [];
        try
        {
            Task reading = tool
                ? source.ReadDisplayToolPayloadAsync(new() { AgentSessionId = source.Snapshot.AgentSessionId, Payload = payload }).AsTask()
                : source.ReadDisplayHistoryAsync(new() { Snapshot = source.Snapshot }).AsTask();
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(reading.IsCompleted);
            await fixture.ReconnectAcrossParentLossAsync();
            Assert.NotEqual(original!.Session.AttachmentGenerationId, fixture.Client.CanonicalAttachmentGeneration);
            Assert.False(reading.IsCompleted);
            release.TrySetResult();
            var actual = await Assert.ThrowsAsync<RemoteDisplayReadCleanupException>(() => reading);
            readFailure = actual;
            Assert.Contains(actual.Flatten().InnerExceptions, error => error is CanonicalRecoveryInterruptedException);
            Assert.Contains(actual.Flatten().InnerExceptions,
                error => error is RemoteAgentSessionException { Code: "canonical-retirement-failed" });
            Assert.Equal(reads + 1, wire.DisplayReadRequests.Count);
            Assert.Equal(1, failedOwner!.Calls);
            Assert.Same(failure, await Record.ExceptionAsync(() => failedOwner.DisposeAsync().AsTask()));
            var retirement = Assert.Single(wire.RetirementRequests, value => value.Identity == original.Identity);
            Assert.NotNull(wire.Registry.RecoveryRegistry.GetScope(retirement.Ticket.ScopeId));
            Assert.Same(source, fixture.Source);
        }
        catch (Exception error) { primary = error; }
        finally
        {
            release.TrySetResult();
            var retiring = await Record.ExceptionAsync(() => fixture.DisposeAsync().AsTask());
            if (retiring is not null) cleanup.Add(retiring);
            var closing = await Record.ExceptionAsync(() => wire.DisposeAsync().AsTask());
            if (closing is not null) cleanup.Add(closing);
        }
        if (primary is not null)
            throw new AggregateException("Ordinary cleanup failure qualification and teardown failed.", [primary, .. cleanup]);
        Assert.NotEmpty(cleanup);
        foreach (var error in cleanup.SelectMany(error => error is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions : [error]))
        {
            if (readFailure!.Flatten().InnerExceptions.Any(expected => ReferenceEquals(expected, error)))
                continue;
            if (error is RemoteAgentSessionException remote)
            {
                Assert.Equal("internal-error", remote.Code);
                Assert.Equal("release-display-root", remote.Operation);
            }
            else Assert.Same(failure, error);
        }
    }

    private sealed class FailingOrdinaryReadOwner(IAsyncDisposable inner, TaskCompletionSource entered,
        TaskCompletionSource release, Exception failure) : IAsyncDisposable
    {
        internal int Calls { get; private set; }
        private readonly object gate = new();
        private Task? retirement;
        public ValueTask DisposeAsync()
        {
            lock (this.gate) return new(this.retirement ??= this.RetireAsync());
        }
        private async Task RetireAsync()
        {
            this.Calls++;
            await inner.DisposeAsync();
            entered.TrySetResult();
            await release.Task;
            throw failure;
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ProductionOrdinaryRead_LostOpenOrResultRebindsOnlyAfterOriginalOwnerActuallyDrains(
        bool reverse, bool loseOpen)
        => this.ExerciseOrdinaryReadRebindAsync(reverse, loseOpen, revokeOnRebind: false);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionOrdinaryRead_RebindReauthorizesCurrentPersistedPolicyWithoutRetryingDenial(bool reverse)
        => this.ExerciseOrdinaryReadRebindAsync(reverse, loseOpen: false, revokeOnRebind: true);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ProductionOrdinaryTool_LostOpenOrResultWaitsForOriginalCancellationIgnoringOwner(bool reverse, bool loseOpen)
        => this.ExerciseOrdinaryReadRebindAsync(reverse, loseOpen, revokeOnRebind: false, tool: true);

    private async Task ExerciseOrdinaryReadRebindAsync(bool reverse, bool loseOpen, bool revokeOnRebind, bool tool = false)
    {
        var reporter = TestContext.Current.TestOutputHelper!;
        await using var wire = await CanonicalRecoveryWire.CreateAsync(reporter.WriteLine);
        wire.UseReverse = reverse;
        await using var fixture = await ControlRecoveryFixture.CreateAsync(wire, production: true);
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        var snapshot = source.Snapshot;
        var graph = output.GraphRetirement;
        var slots = output.HistorySlots.ToArray();
        var request = new ReadAgentDisplayHistoryRequest { Snapshot = snapshot };
        var expected = await source.ReadDisplayHistoryAsync(request);
        var bodyReference = Assert.Single(expected.Messages.SelectMany(row => row.ToolPayloads));
        var toolRequest = new ReadAgentDisplayToolPayloadRequest
        {
            AgentSessionId = snapshot.AgentSessionId, Payload = bodyReference,
        };
        async Task<string> ReadOrdinaryAsync() => tool
            ? JsonSerializer.Serialize(await source.ReadDisplayToolPayloadAsync(toolRequest), AIJsonUtilities.DefaultOptions)
            : JsonSerializer.Serialize(await source.ReadDisplayHistoryAsync(request), AIJsonUtilities.DefaultOptions);
        var expectedOrdinary = tool
            ? await ReadOrdinaryAsync() : JsonSerializer.Serialize(expected, AIJsonUtilities.DefaultOptions);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retirementEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCount = 0;
        var deniedReads = 0;
        CanonicalReplayControlRequest? original = null;
        MessageChannelRecoveryTicket? originalTicket = null;
        var production = Assert.IsType<ProductionRecoveryFixture>(fixture.Owner);
        bool IsReplacementRead(JsonElement open)
            => open.GetProperty("type").GetString() == "read-agent-canonical-display" && original is not null &&
                open.GetProperty("request").Deserialize<CanonicalReplayControlRequest>(
                    AgentSessionProtocolCodec.Options)!.Session.AttachmentGenerationId != original.Session.AttachmentGenerationId;
        if (revokeOnRebind)
        {
            wire.BeforeChannelOpenAsync = async open =>
            {
                if (!IsReplacementRead(open)) return;
                Assert.Equal(1, Interlocked.Increment(ref deniedReads));
                await production.SetCallerAuthorizationAsync(allowed: false);
            };
            wire.BeforeServerFrameAsync = async (frame, _) =>
            {
                if (frame.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object &&
                    payload.TryGetProperty("type", out var type) && type.GetString() == "session-terminal")
                    await production.SetCallerAuthorizationAsync(allowed: true);
                return true;
            };
        }
        async Task HoldOriginalReadAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref readCount) != 1) return;
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
        }
        if (tool) fixture.Runtime.BeforeDisplayToolReadAsync = (_, token) => HoldOriginalReadAsync(token);
        else fixture.Runtime.BeforeDisplayPageReadAsync = (_, token) => HoldOriginalReadAsync(token);
        wire.WrapLease = (open, owner) =>
        {
            if (open.GetProperty("type").GetString() == "retire-agent-canonical-control" &&
                open.GetProperty("request").Deserialize<CanonicalReplayRetirementRequest>(
                    AgentSessionProtocolCodec.Options)!.Identity.CommandId == original?.Identity.CommandId)
                retirementEntered.TrySetResult();
            return owner;
        };
        wire.WrapOpened = async (open, channel) =>
        {
            if (open.GetProperty("type").GetString() != "read-agent-canonical-display" || original is not null)
                return channel;
            original = open.GetProperty("request").Deserialize<CanonicalReplayControlRequest>(
                AgentSessionProtocolCodec.Options)!;
            originalTicket = open.GetProperty(MessageChannelRecoveryTicket.RequestProperty)
                .Deserialize<MessageChannelRecoveryTicket>()!;
            await entered.Task;
            if (loseOpen)
                throw new RecoverableChannelOpenException(new EndOfStreamException("Synthetic lost ordinary OPEN."), channel);
            return new FailedControlChannel(channel, null);
        };
        var reading = ReadOrdinaryAsync();
        try
        {
            await entered.Task;
            await cancelled.Task;
            await retirementEntered.Task;
            Assert.False(reading.IsCompleted);
            Assert.Equal(1, readCount);
            await fixture.ReconnectAcrossParentLossAsync();
            Assert.False(reading.IsCompleted);
            Assert.Equal(1, readCount);
            Assert.Same(source, fixture.Source);
            Assert.Same(snapshot, source.Snapshot);
            Assert.Same(graph, output.GraphRetirement);
            Assert.NotEqual(original!.Session.AttachmentGenerationId, fixture.Client.CanonicalAttachmentGeneration);
            Assert.Equal(original.Identity.CommandId, originalTicket!.AllocationId);
            Assert.Contains(wire.RetirementRequests, retirement =>
                retirement.Ticket == originalTicket && retirement.Identity == original.Identity);
            release.TrySetResult();
            if (revokeOnRebind)
            {
                var failure = await Assert.ThrowsAsync<RemoteAgentSessionException>(() => reading);
                Assert.Equal("not-found", failure.Code);
                Assert.False(failure.IsRetryable);
                Assert.Equal(1, deniedReads);
                Assert.Equal(1, readCount);
                Assert.Same(source, fixture.Source);
                Assert.Same(graph, output.GraphRetirement);
                await fixture.Remote.DrainCanonicalRecoveryAsync();
                return;
            }
            var actual = await reading;
            Assert.Equal(2, readCount);
            Assert.Equal(expectedOrdinary, actual);
            await fixture.Remote.DrainCanonicalRecoveryAsync();
            await output.DrainHistoryAsync();
            for (var index = 0; index < slots.Length; index++)
            {
                Assert.Same(slots[index], output.HistorySlots[index]);
                Assert.Same(slots[index].Model, output.HistorySlots[index].Model);
                Assert.Same(slots[index].Group, output.HistorySlots[index].Group);
            }
            var replacement = Assert.Single(wire.DisplayReadRequests, value =>
                value.Operation == (tool ? DisplayHistoryOperation.Tool : DisplayHistoryOperation.Page) &&
                value.Session.AttachmentGenerationId == fixture.Client.CanonicalAttachmentGeneration);
            Assert.Equal(original.Identity.SnapshotId, replacement.Identity.SnapshotId);
            Assert.Equal(original.Identity.DisplayGeneration, replacement.Identity.DisplayGeneration);
            Assert.Equal(original.Identity.AllocationId, replacement.Identity.AllocationId);
            Assert.True(JsonElement.DeepEquals(original.DisplayRequest!.Value, replacement.DisplayRequest!.Value));
            var body = Assert.IsType<FunctionCallContent>(await source.ReadDisplayToolPayloadAsync(toolRequest));
            Assert.Equal("call", body.CallId);
            Assert.Equal(new string('x', 8192),
                JsonSerializer.SerializeToElement(body.Arguments).GetProperty("complete").GetString());
            Assert.False(source.Failure.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            if (revokeOnRebind) await production.SetCallerAuthorizationAsync(allowed: true);
            output.Dispose();
            await output.HistoryProjectionSettled;
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionOrdinaryRead_DeniedRetirementPreservesAuthorizationFailureInsteadOfJsonError(bool reverse)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        var bindingReady = new TaskCompletionSource<RemoteDisplayHistoryBinding>(TaskCreationOptions.RunContinuationsAsynchronously);
        ProductionRecoveryFixture? production = null;
        wire.BeforeServerFrameAsync = async (frame, _) =>
        {
            if (frame.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object &&
                payload.TryGetProperty("type", out var type))
            {
                if (type.GetString() == "session-snapshot")
                {
                    var snapshot = Assert.IsType<SessionSnapshotEvent>(
                        AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(
                            AgentSessionProtocolCodec.DeserializeFrame(payload)));
                    bindingReady.TrySetResult(Assert.IsType<RemoteDisplayHistoryBinding>(snapshot.DisplayHistory));
                }
                if (type.GetString() == "session-terminal")
                    await production!.SetCallerAuthorizationAsync(allowed: true);
            }
            return true;
        };
        await using var fixture = await ControlRecoveryFixture.CreateAsync(wire, production: true);
        production = Assert.IsType<ProductionRecoveryFixture>(fixture.Owner);
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        var binding = await bindingReady.Task;
        var deniedQueries = 0;
        var initialReads = wire.DisplayReadRequests.Count;
        wire.BeforeChannelOpenAsync = async open =>
        {
            if (open.GetProperty("type").GetString() != "retire-agent-canonical-control") return;
            Assert.Equal(1, Interlocked.Increment(ref deniedQueries));
            await production.SetCallerAuthorizationAsync(allowed: false);
        };
        try
        {
            var failure = await Assert.ThrowsAsync<RemoteDisplayReadCleanupException>(() =>
                fixture.Client.ReadPrivateDisplayAsync(binding, fixture.Client.DisplayRuntimeEpoch,
                    DisplayHistoryOperation.Page, JsonSerializer.SerializeToElement(
                        new ReadAgentDisplayHistoryRequest { Snapshot = source.Snapshot }, AIJsonUtilities.DefaultOptions),
                    CancellationToken.None));
            var denial = Assert.IsType<RemoteAgentSessionException>(Assert.Single(failure.Flatten().InnerExceptions));
            Assert.Equal("not-found", denial.Code);
            Assert.False(denial.IsRetryable);
            Assert.Equal(1, deniedQueries);
            Assert.Equal(initialReads + 1, wire.DisplayReadRequests.Count);
            Assert.Equal(0, fixture.Client.UnprovenCanonicalQueryCount);
            Assert.False(source.Failure.IsCompleted);
        }
        finally
        {
            wire.BeforeChannelOpenAsync = null;
            await production.SetCallerAuthorizationAsync(allowed: true);
            output.Dispose();
            await output.HistoryProjectionSettled;
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionOrdinaryRead_PageToolAndChangesShareEightOwnersThroughCancellationAndConcurrentDisposal(
        bool reverse)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        await using var fixture = await ControlRecoveryFixture.CreateAsync(wire, production: true);
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        await fixture.ReconnectAcrossParentLossAsync();
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        var snapshot = source.Snapshot;
        var expected = await source.ReadDisplayHistoryAsync(new() { Snapshot = snapshot });
        var bodyReference = Assert.Single(expected.Messages.SelectMany(row => row.ToolPayloads));
        var requests = new ConcurrentQueue<(MessageChannelRecoveryTicket Ticket, CanonicalReplayControlRequest Request)>();
        var results = new ConcurrentQueue<(CanonicalReplayControlRequest Request, CanonicalReplayControlMessage Result)>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePageAndTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChanges = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalRetirements = wire.RetirementRequests.Count;
        var openedCount = 0;
        wire.WrapServerControlChannel = (open, channel) =>
        {
            if (open.GetProperty("type").GetString() is not ("read-agent-canonical-display" or "read-agent-canonical-changes"))
                return channel;
            var read = open.GetProperty("request").Deserialize<CanonicalReplayControlRequest>(
                AgentSessionProtocolCodec.Options)!;
            var ticket = open.GetProperty(MessageChannelRecoveryTicket.RequestProperty)
                .Deserialize<MessageChannelRecoveryTicket>()!;
            requests.Enqueue((ticket, read));
            return new ObservedRootServerChannel(channel, channel.Reader,
                new HeldOrdinaryResultWriter(channel.Writer, read, results, entered,
                    read.Operation == DisplayHistoryOperation.Changes ? releaseChanges : releasePageAndTool));
        };
        wire.WrapOpened = (open, channel) =>
        {
            if (open.GetProperty("type").GetString() is "read-agent-canonical-display" or "read-agent-canonical-changes" &&
                Interlocked.Increment(ref openedCount) == 8)
                opened.TrySetResult();
            return Task.FromResult(channel);
        };
        using var cancellation = new CancellationTokenSource();
        using var waitingCancellation = new CancellationTokenSource();
        List<Task> pageAndTool = [];
        List<Task> changes = [];
        try
        {
            for (var index = 0; index < 3; index++)
                pageAndTool.Add(source.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }, cancellation.Token).AsTask());
            for (var index = 0; index < 3; index++)
                pageAndTool.Add(source.ReadDisplayToolPayloadAsync(new()
                {
                    AgentSessionId = snapshot.AgentSessionId, Payload = bodyReference,
                }, cancellation.Token).AsTask());
            var cursor = Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied;
            for (var index = 0; index < 2; index++)
                changes.Add(source.ReadCanonicalChangesAsync(new(cursor, cursor), cancellation.Token));
            await entered.Task;
            await opened.Task;
            wire.Observe("ordinary read ownership: all eight results held");
            Assert.Equal(8, requests.Count);
            Assert.Equal(8, requests.Select(value => value.Ticket.Slot).Distinct().Count());
            Assert.Single(requests.Select(value => value.Ticket.ScopeId).Distinct());
            Assert.All(requests, value => Assert.Equal(MessageChannelRecoveryBank.Read, value.Ticket.Bank));
            Assert.Equal(3, requests.Count(value => value.Request.Operation == DisplayHistoryOperation.Page));
            Assert.Equal(3, requests.Count(value => value.Request.Operation == DisplayHistoryOperation.Tool));
            Assert.Equal(2, requests.Count(value => value.Request.Operation == DisplayHistoryOperation.Changes));
            var waiting = source.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }, waitingCancellation.Token).AsTask();
            Assert.False(waiting.IsCompleted);
            Assert.Equal(8, requests.Count);
            await waitingCancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            await cancellation.CancelAsync();
            var disposal = source.DisposeAsync().AsTask();
            Assert.Same(disposal, source.DisposeAsync().AsTask());
            Assert.False(disposal.IsCompleted);
            Assert.All(pageAndTool.Concat(changes), operation => Assert.False(operation.IsCompleted));
            Assert.Equal(originalRetirements, wire.RetirementRequests.Count);
            Assert.Equal(8, requests.Count);
            Assert.Equal(8, results.Count);
            foreach (var result in results)
            {
                Assert.Null(result.Result.Error);
                if (result.Request.Operation == DisplayHistoryOperation.Page)
                    Assert.Equal(JsonSerializer.Serialize(expected, AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(result.Result.Result!.Value.Deserialize<AgentDisplayHistoryPage>(
                            AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions));
                else if (result.Request.Operation == DisplayHistoryOperation.Tool)
                {
                    var body = Assert.IsType<FunctionCallContent>(result.Result.Result!.Value.Deserialize<AIContent>(
                        AIJsonUtilities.DefaultOptions));
                    Assert.Equal("call", body.CallId);
                    Assert.Equal(new string('x', 8192),
                        JsonSerializer.SerializeToElement(body.Arguments).GetProperty("complete").GetString());
                }
                else Assert.Empty(result.Result.Result!.Value.EnumerateArray());
            }
            releasePageAndTool.TrySetResult();
            foreach (var operation in pageAndTool)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            wire.Observe("ordinary read ownership: pages and tools retired, changes still held");
            Assert.False(disposal.IsCompleted);
            Assert.All(changes, operation => Assert.False(operation.IsCompleted));
            Assert.Equal(originalRetirements + 6, wire.RetirementRequests.Count);
            releaseChanges.TrySetResult();
            foreach (var operation in changes)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            await disposal;
            Assert.Equal(8, requests.Count);
            foreach (var request in requests)
                Assert.Single(wire.RetirementRequests, retirement =>
                    retirement.Ticket == request.Ticket && retirement.Identity == request.Request.Identity);
        }
        finally
        {
            releasePageAndTool.TrySetResult();
            releaseChanges.TrySetResult();
            output.Dispose();
            await output.HistoryProjectionSettled;
        }
    }

    private sealed class HeldOrdinaryResultWriter(ChannelWriter<JsonElement> inner, CanonicalReplayControlRequest request,
        ConcurrentQueue<(CanonicalReplayControlRequest Request, CanonicalReplayControlMessage Result)> results,
        TaskCompletionSource entered, TaskCompletionSource release) : ChannelWriter<JsonElement>
    {
        public override bool TryWrite(JsonElement item) => false;
        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
            => inner.WaitToWriteAsync(cancellationToken);
        public override async ValueTask WriteAsync(JsonElement item, CancellationToken cancellationToken = default)
        {
            var message = item.Deserialize<CanonicalReplayControlMessage>(AgentSessionProtocolCodec.Options)!;
            if (message.Kind == CanonicalReplayControlKind.Result)
            {
                results.Enqueue((request, message));
                if (results.Count == 8) entered.TrySetResult();
                await release.Task;
            }
            await inner.WriteAsync(item, cancellationToken);
        }
    }
}
