using System.Text.Json;
using System.Threading.Channels;
using Phantom.Workspaces.Transport.ReverseHttp;

namespace Phantom.Workspaces.Transport.Tests;

public sealed partial class ReverseRecoveryControlTests
{
    [Fact(Timeout = 30000)]
    public async Task RegistrationPumpFailure_PreservesActualOwnerCleanupFailureAndDrainsOtherRelays()
    {
        await using var worker = new RawChannel();
        await using var first = new RawChannel();
        await using var second = new RawChannel();
        var primary = new IOException("Synthetic actual server registration pump failure.");
        var cleanup = new InvalidDataException("Synthetic actual relay owner retirement failure.");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var survivorEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var survivorRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        survivorRelease.TrySetResult();
        var status = new ReverseConnectionStatusRegistry();
        await using var factory = new ReverseHttpServerTransportFactory(status);
        var entity = Guid.NewGuid().ToString("D");
        var registration = await factory.OnChannelOpenAsync(JsonSerializer.SerializeToElement(
            new Dictionary<string, string> { ["type"] = "reverse-register", ["entity-id"] = entity }), worker)
            ?? throw new InvalidOperationException("The synthetic registration is missing.");
        var old = await factory.OnChannelOpenAsync(RelayRequest(entity),
            new GatedOwnerChannel(first, entered, release, cleanup))
            ?? throw new InvalidOperationException("The actual first relay is missing.");
        var survivor = await factory.OnChannelOpenAsync(RelayRequest(entity),
            new GatedOwnerChannel(second, survivorEntered, survivorRelease))
            ?? throw new InvalidOperationException("The actual survivor relay is missing.");
        var retirementFailures = new List<Exception>();
        Exception? parentFailure = null;
        try
        {
            worker.Inbound.TryComplete(primary);
            await entered.Task;
            var retirement = registration.DisposeAsync().AsTask();
            Assert.Same(retirement, registration.DisposeAsync().AsTask());
            Assert.False(retirement.IsCompleted);
            Assert.Null(await factory.ConnectToRegisteredAsync(entity, Peer));
            release.TrySetResult();
            parentFailure = await Record.ExceptionAsync(() => retirement);
        }
        finally
        {
            release.TrySetResult();
            async Task Drain(IAsyncDisposable owner)
            {
                if (await Record.ExceptionAsync(() => owner.DisposeAsync().AsTask()) is { } error)
                    retirementFailures.Add(error);
            }
            await Drain(old);
            await Drain(survivor);
            await Drain(registration);
        }
        Assert.True(survivorEntered.Task.IsCompletedSuccessfully);
        Assert.NotNull(parentFailure);
        Assert.Contains(FailureTree(parentFailure), error => ReferenceEquals(primary, error));
        Assert.Contains(FailureTree(parentFailure), error => ReferenceEquals(cleanup, error));
        Assert.All(retirementFailures.SelectMany(FailureTree).Where(error => error is not AggregateException),
            error => Assert.True(ReferenceEquals(primary, error) || ReferenceEquals(cleanup, error), error.ToString()));
    }

    [Fact(Timeout = 30000)]
    public async Task RegistrationRetirement_OwnsPendingRelayAdmissionAndConcurrentCallersJoin()
    {
        await using var worker = new RawChannel();
        await using var caller = new RawChannel();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gated = new ObservedRegistration(caller, _ => { }, async (frame, ct) =>
        {
            if (frame.GetProperty("type").GetString() != "channel-open-ack") return;
            entered.TrySetResult();
            try { await release.Task.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled.TrySetResult();
                await release.Task;
                throw;
            }
        });
        var status = new ReverseConnectionStatusRegistry();
        await using var factory = new ReverseHttpServerTransportFactory(status);
        var entity = Guid.NewGuid().ToString("D");
        var registration = await factory.OnChannelOpenAsync(JsonSerializer.SerializeToElement(
            new Dictionary<string, string> { ["type"] = "reverse-register", ["entity-id"] = entity }), worker)
            ?? throw new InvalidOperationException("The synthetic registration is missing.");
        var opening = factory.OnChannelOpenAsync(RelayRequest(entity), gated);
        Task? retirement = null;
        IAsyncDisposable? unexpectedLease = null;
        try
        {
            await entered.Task;
            retirement = registration.DisposeAsync().AsTask();
            Assert.Same(cancelled.Task, await Task.WhenAny(cancelled.Task, retirement));
            Assert.False(retirement.IsCompleted);
            Assert.Same(retirement, registration.DisposeAsync().AsTask());
            Assert.False(factory.IsRegistered(entity));
            Assert.Null(await factory.ConnectToRegisteredAsync(entity, Peer));
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
            await retirement;
            Assert.Empty(status.GetConnectedInstances());
        }
        finally
        {
            release.TrySetResult();
            try { unexpectedLease = await opening; }
            catch (Exception error) when (error is OperationCanceledException or ChannelClosedException) { }
            if (unexpectedLease is not null) await unexpectedLease.DisposeAsync();
            if (retirement is not null) await retirement;
            await registration.DisposeAsync();
        }
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispatcher_PreservesActualPumpFailureAndActualOwnerCleanupFailureAfterDrain(bool ordinaryClose)
    {
        await using var registration = new RawChannel();
        var primary = new IOException("Synthetic actual registration pump failure.");
        var cleanup = new InvalidOperationException("Synthetic actual owner retirement failure.");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new TransportRegistry();
        registry.Register(new CleanupFailureListener(entered, release, cleanup));
        var dispatcher = new ReverseExecutionDispatcher(registration, registry);
        Exception? retirementError = null;
        try
        {
            await registration.Inbound.WriteAsync(JsonSerializer.SerializeToElement(new
            {
                type = "channel-open", channelId = "actual-owned-main", recoveryControl = true,
                request = new { type = "main" },
            }));
            Assert.Equal("channel-recovery-admitted", (await registration.Outbound.ReadAsync()).GetProperty("type").GetString());
            if (ordinaryClose)
            {
                await registration.Inbound.WriteAsync(JsonSerializer.SerializeToElement(new
                {
                    type = "channel-close", channelId = "actual-owned-main",
                }));
                await entered.Task;
                registration.Inbound.TryComplete(primary);
            }
            else
            {
                registration.Inbound.TryComplete(primary);
                await entered.Task;
            }
            var retirement = dispatcher.DisposeAsync().AsTask();
            Assert.Same(retirement, dispatcher.DisposeAsync().AsTask());
            Assert.False(retirement.IsCompleted);
            release.TrySetResult();
            var failure = await Record.ExceptionAsync(() => dispatcher.Completion);
            Assert.NotNull(failure);
            Assert.Contains(FailureTree(failure), error => ReferenceEquals(primary, error));
            Assert.Contains(FailureTree(failure), error => ReferenceEquals(cleanup, error));
        }
        finally
        {
            release.TrySetResult();
            retirementError = await Record.ExceptionAsync(() => dispatcher.DisposeAsync().AsTask());
        }
        Assert.NotNull(retirementError);
        Assert.Contains(FailureTree(retirementError), error => ReferenceEquals(primary, error));
        Assert.Contains(FailureTree(retirementError), error => ReferenceEquals(cleanup, error));
    }

    private static IEnumerable<Exception> FailureTree(Exception error)
    {
        yield return error;
        if (error is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
                foreach (var nested in FailureTree(inner)) yield return nested;
        }
        else if (error.InnerException is { } inner)
            foreach (var nested in FailureTree(inner)) yield return nested;
    }

    private sealed class CleanupFailureListener(TaskCompletionSource entered, TaskCompletionSource release, Exception failure)
        : ITransportListener
    {
        public Task<IAsyncDisposable?> OnChannelOpenAsync(JsonElement request, IMessageChannel channel, CancellationToken ct = default)
            => Task.FromResult<IAsyncDisposable?>(new FailedOwner(entered, release, failure));
        public Task<IAsyncDisposable?> OnStreamOpenAsync(JsonElement request, Stream stream, CancellationToken ct = default)
            => Task.FromResult<IAsyncDisposable?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        private sealed class FailedOwner(TaskCompletionSource entered, TaskCompletionSource release, Exception failure)
            : IAsyncDisposable
        {
            private readonly Lazy<Task> retirement = new(async () =>
            {
                entered.TrySetResult();
                await release.Task;
                throw failure;
            });
            public ValueTask DisposeAsync() => new(this.retirement.Value);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task LateControlReply_WhileOldRelayDrainPending_DoesNotWriteToRetiringOrReplacementOwner()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var oldOperation = Guid.NewGuid();
        var oldSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new TransportRegistry();
        var identities = new TransportPeerIdentityProvider();
        var listener = new Listener(identities, expectedControls: 2, secondReplyGate: oldSent.Task);
        registry.Register(listener);
        await using var worker = new RawChannel();
        await using var dispatcher = new ReverseExecutionDispatcher(new OppositeChannel(worker, frame =>
        {
            if (frame.GetProperty("type").GetString() == "channel-recovery-result" &&
                frame.GetProperty("payload").Deserialize<ChannelRecoveryControlReply>()!.OperationId == oldOperation)
                oldSent.TrySetResult();
        }), registry, identities);
        var status = new ReverseConnectionStatusRegistry();
        await using var factory = new ReverseHttpServerTransportFactory(status);
        var entity = Guid.NewGuid().ToString("D");
        await using var registration = await factory.OnChannelOpenAsync(
            JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["type"] = "reverse-register", ["entity-id"] = entity,
            }), worker);
        await using var caller = new RawChannel();
        var lateWrites = 0;
        var observed = new ObservedRegistration(caller, frame =>
        {
            if (frame.GetProperty("type").GetString() == "channel-recovery-result")
                Interlocked.Increment(ref lateWrites);
        });
        await using var owner = new GatedOwnerChannel(observed, entered, release);
        await using var lease = await factory.OnChannelOpenAsync(RelayRequest(entity), owner)
            ?? throw new InvalidOperationException("The original relay was not attached.");
        await using var originalTransport = new ReverseHttpTransport(new OppositeChannel(caller));
        await using var original = await originalTransport.ConnectToMessageChannelAsync(
            JsonSerializer.SerializeToElement(new { type = "original" }), lifetime.Token);
        var oldWait = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(original).RecoverAsync(
            oldOperation, JsonSerializer.SerializeToElement(new { index = 0 }), CancellationToken.None);
        await listener.FirstControlEntered.Task;
        var retirement = lease.DisposeAsync().AsTask();
        Exception? primary = null;
        List<Exception> cleanup = [];
        try
        {
            await entered.Task;
            Assert.False(retirement.IsCompleted);
            await using var replacementTransport = await factory.ConnectToRegisteredAsync(entity, Peer, lifetime.Token)
                ?? throw new InvalidOperationException("The replacement relay is missing.");
            await using var replacement = await replacementTransport.ConnectToMessageChannelAsync(
                JsonSerializer.SerializeToElement(new { type = "replacement" }), lifetime.Token);
            var request = JsonSerializer.SerializeToElement(new { index = 1 });
            var current = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(replacement).RecoverAsync(
                Guid.NewGuid(), request, CancellationToken.None);
            await listener.AllControlsEntered.Task;
            listener.ControlsRelease.TrySetResult();
            Assert.True(JsonElement.DeepEquals(request, await current));
            await oldSent.Task;
            Assert.Equal(0, Volatile.Read(ref lateWrites));
            Assert.False(retirement.IsCompleted);
            Assert.Equal(2, Assert.Single(status.GetConnectedInstances()).InFlightCount);
            release.TrySetResult();
            await retirement;
            await Assert.ThrowsAsync<TransportReceiveInterruptedException>(() => oldWait);
            Assert.Equal(1, Assert.Single(status.GetConnectedInstances()).InFlightCount);
            Assert.Equal("unread", (await replacement.Reader.ReadAsync()).GetProperty("ordinary").GetString());
        }
        catch (Exception error) { primary = error; }
        finally
        {
            listener.ControlsRelease.TrySetResult();
            release.TrySetResult();
            if (await Record.ExceptionAsync(() => retirement) is { } retirementError) cleanup.Add(retirementError);
            if (await Record.ExceptionAsync(() => originalTransport.DisposeAsync().AsTask()) is { } transportError)
                cleanup.Add(transportError);
            if (await Record.ExceptionAsync(() => oldWait) is { } oldError and not TransportReceiveInterruptedException)
                cleanup.Add(oldError);
            if (await Record.ExceptionAsync(() => dispatcher.DisposeAsync().AsTask()) is { } dispatchError)
                cleanup.Add(dispatchError);
        }
        if (primary is not null) throw new AggregateException("The pending-relay reply regression failed.", [primary, .. cleanup]);
        if (cleanup.Count != 0) throw new AggregateException("The pending-relay reply cleanup failed.", cleanup);
    }

    [Fact(Timeout = 30000)]
    public async Task OuterRelayLease_JoinsActualDrainAndAccountsOnlyItsOwnRetirementOnce()
    {
        var status = new ReverseConnectionStatusRegistry();
        await using var factory = new ReverseHttpServerTransportFactory(status);
        await using var worker = new RawChannel();
        var entity = Guid.NewGuid().ToString("D");
        await using var registration = await factory.OnChannelOpenAsync(
            JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["type"] = "reverse-register", ["entity-id"] = entity,
            }), worker);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var old = new GatedOwnerChannel(new RawChannel(), entered, release);
        await using var survivor = new RawChannel();
        var request = RelayRequest(entity);
        await using var originalLease = await factory.OnChannelOpenAsync(request, old)
            ?? throw new InvalidOperationException("The original relay was not attached.");
        await using var survivorLease = await factory.OnChannelOpenAsync(request, survivor)
            ?? throw new InvalidOperationException("The survivor relay was not attached.");
        Assert.Equal(2, Assert.Single(status.GetConnectedInstances()).InFlightCount);
        Task? first = null;
        Task? second = null;
        try
        {
            first = originalLease.DisposeAsync().AsTask();
            await entered.Task;
            second = originalLease.DisposeAsync().AsTask();
            Assert.Same(first, second);
            Assert.False(first.IsCompleted);
            Assert.Equal(2, Assert.Single(status.GetConnectedInstances()).InFlightCount);
            release.TrySetResult();
            await Task.WhenAll(first, second);
            Assert.Equal(1, Assert.Single(status.GetConnectedInstances()).InFlightCount);
            await originalLease.DisposeAsync();
            Assert.Equal(1, Assert.Single(status.GetConnectedInstances()).InFlightCount);
        }
        finally
        {
            release.TrySetResult();
            if (first is not null) await first;
            if (second is not null) await second;
        }
    }

    private static JsonElement RelayRequest(string entity)
        => JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["type"] = "reverse-http", ["entity-id"] = entity,
            ["authenticated-peer"] = new Dictionary<string, string>
            {
                ["authentication-scheme"] = Peer.AuthenticationScheme,
                ["stable-peer-id"] = Peer.StablePeerId,
                ["user-entity-id"] = Peer.UserEntityId!,
            },
        });

    private sealed class OppositeChannel(RawChannel inner, Action<JsonElement>? sent = null) : IMessageChannel
    {
        public ChannelReader<JsonElement> Reader => inner.Outbound;
        public ChannelWriter<JsonElement> Writer { get; } = new OppositeWriter(inner.Inbound, sent);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
        private sealed class OppositeWriter(ChannelWriter<JsonElement> inner, Action<JsonElement>? sent)
            : ChannelWriter<JsonElement>
        {
            public override bool TryComplete(Exception? error = null) => inner.TryComplete(error);
            public override bool TryWrite(JsonElement item)
            {
                if (!inner.TryWrite(item)) return false;
                sent?.Invoke(item);
                return true;
            }
            public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
                => inner.WaitToWriteAsync(cancellationToken);
            public override async ValueTask WriteAsync(JsonElement item, CancellationToken cancellationToken = default)
            {
                await inner.WriteAsync(item, cancellationToken);
                sent?.Invoke(item);
            }
        }
    }

    private sealed class GatedOwnerChannel : IMessageChannel
    {
        private readonly IMessageChannel inner;
        private readonly Lazy<Task> retirement;
        internal GatedOwnerChannel(IMessageChannel inner, TaskCompletionSource entered, TaskCompletionSource release,
            Exception? failure = null)
        {
            this.inner = inner;
            this.retirement = new(async () =>
            {
                entered.TrySetResult();
                await release.Task;
                await inner.DisposeAsync();
                if (failure is not null) throw failure;
            });
        }
        public ChannelReader<JsonElement> Reader => this.inner.Reader;
        public ChannelWriter<JsonElement> Writer => this.inner.Writer;
        public ValueTask DisposeAsync() => new(this.retirement.Value);
    }
}
