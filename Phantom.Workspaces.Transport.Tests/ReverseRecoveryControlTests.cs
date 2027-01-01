using System.Text.Json;
using System.Threading.Channels;
using Phantom.Workspaces.Transport.ReverseHttp;
using Phantom.Workspaces.Transport.Tests.Infrastructure;

namespace Phantom.Workspaces.Transport.Tests;

public sealed partial class ReverseRecoveryControlTests
{
    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiredPhysicalParentRejectsNewOrdinaryAllocations(bool stream)
    {
        await using var registration = new RawChannel();
        await using var transport = new ReverseHttpTransport(registration);
        await transport.DisposeAsync();
        var request = JsonSerializer.SerializeToElement(new { type = "must-not-open" });
        if (stream)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => transport.ConnectToStreamAsync(request));
        else
            await Assert.ThrowsAsync<ObjectDisposedException>(() => transport.ConnectToMessageChannelAsync(request));
        Assert.False(registration.Outbound.TryRead(out _));
    }

    private static readonly TransportPeerIdentity Peer = new()
    {
        AuthenticationScheme = "synthetic-hub", StablePeerId = "synthetic-caller",
        UserEntityId = "11111111-1111-1111-1111-111111111111",
    };

    [Fact(Timeout = 30000)]
    public async Task HubControl_WaitsForActualAdmissionBoundsCancelledRequestsAndRejoinsOriginalCarrier()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var registry = new TransportRegistry();
        var identities = new TransportPeerIdentityProvider();
        var listener = new Listener(identities);
        registry.Register(listener);
        await using var hub = await HubRelayHarness.CreateAsync(registry, lifetime.Token, identities);
        await using var transport = await hub.Fixture.ReverseHttpServer.ConnectToRegisteredAsync(
            hub.ExecutorEntityId.ToString("D"), Peer, lifetime.Token)
            ?? throw new InvalidOperationException("The synthetic executor is not registered.");
        await using var original = await transport.ConnectToMessageChannelAsync(
            JsonSerializer.SerializeToElement(new { type = "held" }), lifetime.Token);
        await listener.OpenEntered.Task;
        var control = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(original);
        var ids = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();
        var requests = Enumerable.Range(0, 8).Select(index => JsonSerializer.SerializeToElement(new
        {
            index, ticket = new { allocation = Guid.NewGuid(), bank = "Query", generation = 7 },
        })).ToArray();
        using var cancellation = new CancellationTokenSource();
        Task<JsonElement>[] pending = [];
        try
        {
            pending = Enumerable.Range(0, 8).Select(index => control.RecoverAsync(ids[index], requests[index],
                index == 0 ? cancellation.Token : CancellationToken.None)).ToArray();
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending[0]);
            await Assert.ThrowsAsync<TransportException>(() => control.RecoverAsync(Guid.NewGuid(), requests[0], CancellationToken.None));
            Assert.Equal(0, listener.Controls);
            listener.OpenRelease.TrySetResult();
            await listener.AllControlsEntered.Task;
            Assert.All(pending.Skip(1), wait => Assert.False(wait.IsCompleted));
            await original.DisposeAsync();
            await using var replacement = await transport.ConnectToMessageChannelAsync(
                JsonSerializer.SerializeToElement(new { type = "replacement" }), lifetime.Token);
            var rebound = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(replacement);
            var joined = rebound.RecoverAsync(ids[0], requests[0].Clone(), CancellationToken.None);
            await Assert.ThrowsAsync<TransportException>(() => rebound.RecoverAsync(ids[0],
                JsonSerializer.SerializeToElement(new { changed = true }), CancellationToken.None));
            Assert.False(joined.IsCompleted);
            listener.ControlsRelease.TrySetResult();
            Assert.True(JsonElement.DeepEquals(requests[0], await joined));
            var replies = await Task.WhenAll(pending.Skip(1));
            for (var index = 0; index < replies.Length; index++)
                Assert.True(JsonElement.DeepEquals(requests[index + 1], replies[index]));
            Assert.Equal(8, listener.Controls);
            Assert.Equal("unread", (await original.Reader.ReadAsync()).GetProperty("ordinary").GetString());
        }
        finally
        {
            listener.OpenRelease.TrySetResult();
            listener.ControlsRelease.TrySetResult();
            await transport.DisposeAsync();
            await hub.ExecutorDispatcher.DisposeAsync();
        }
    }

    [Fact(Timeout = 30000)]
    public async Task Dispatcher_RejectsControlOnProvisionalOpenBeforeActualListenerAdmission()
    {
        await using var registration = new RawChannel();
        var registry = new TransportRegistry();
        var identities = new TransportPeerIdentityProvider();
        var listener = new Listener(identities);
        registry.Register(listener);
        await using var dispatcher = new ReverseExecutionDispatcher(registration, registry, identities);
        try
        {
            await registration.Inbound.WriteAsync(JsonSerializer.SerializeToElement(new
            {
                type = "channel-open", channelId = "carrier", recoveryControl = true,
                authenticatedPeer = new { authenticationScheme = Peer.AuthenticationScheme, stablePeerId = Peer.StablePeerId },
                request = new { type = "held" },
            }));
            await listener.OpenEntered.Task;
            await registration.Inbound.WriteAsync(JsonSerializer.SerializeToElement(new
            {
                type = "channel-recovery-control", channelId = "carrier",
                payload = new ChannelRecoveryControlRequest(Guid.NewGuid(), JsonSerializer.SerializeToElement(new { index = 0 })),
            }));
            var outcome = await dispatcher.Completion;
            Assert.Equal(ReverseDispatchStopReason.DispatchFailed, outcome.Reason);
            Assert.Equal(0, listener.Controls);
        }
        finally { listener.OpenRelease.TrySetResult(); }
    }

    [Fact(Timeout = 30000)]
    public async Task HubControl_LateRetiredParentReplyCannotEnterSoleReplacementRelay()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var oldOperation = Guid.NewGuid();
        var oldReplySent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new TransportRegistry();
        var identities = new TransportPeerIdentityProvider();
        var listener = new Listener(identities, expectedControls: 2, secondReplyGate: oldReplySent.Task);
        registry.Register(listener);
        await using var hub = await HubRelayHarness.CreateAsync(registry, lifetime.Token, identities,
            decorateExecutorRegistration: channel => new ObservedRegistration(channel, frame =>
            {
                if (frame.GetProperty("type").GetString() == "channel-recovery-result" &&
                    frame.GetProperty("payload").Deserialize<ChannelRecoveryControlReply>()!.OperationId == oldOperation)
                    oldReplySent.TrySetResult();
            }));
        await using var originalTransport = await hub.Fixture.ReverseHttpServer.ConnectToRegisteredAsync(
            hub.ExecutorEntityId.ToString("D"), Peer, lifetime.Token)
            ?? throw new InvalidOperationException("The synthetic executor is not registered.");
        await using var original = await originalTransport.ConnectToMessageChannelAsync(
            JsonSerializer.SerializeToElement(new { type = "original" }), lifetime.Token);
        var first = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(original).RecoverAsync(
            oldOperation, JsonSerializer.SerializeToElement(new { index = 0 }), CancellationToken.None);
        await listener.FirstControlEntered.Task;
        var retiring = originalTransport.DisposeAsync().AsTask();
        Assert.Same(retiring, originalTransport.DisposeAsync().AsTask());
        await retiring;
        await Assert.ThrowsAsync<TransportReceiveInterruptedException>(() => first);
        await using var replacementTransport = await hub.Fixture.ReverseHttpServer.ConnectToRegisteredAsync(
            hub.ExecutorEntityId.ToString("D"), Peer, lifetime.Token)
            ?? throw new InvalidOperationException("The replacement synthetic relay is not registered.");
        await using var replacement = await replacementTransport.ConnectToMessageChannelAsync(
            JsonSerializer.SerializeToElement(new { type = "replacement" }), lifetime.Token);
        var request = JsonSerializer.SerializeToElement(new { index = 1 });
        var second = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(replacement).RecoverAsync(
            Guid.NewGuid(), request, CancellationToken.None);
        try
        {
            await listener.AllControlsEntered.Task;
            Assert.False(second.IsCompleted);
            listener.ControlsRelease.TrySetResult();
            Assert.True(JsonElement.DeepEquals(request, await second));
            await oldReplySent.Task;
            Assert.Equal(2, listener.Controls);
            Assert.Equal("unread", (await replacement.Reader.ReadAsync()).GetProperty("ordinary").GetString());
        }
        finally
        {
            listener.ControlsRelease.TrySetResult();
            await replacementTransport.DisposeAsync();
            await hub.ExecutorDispatcher.DisposeAsync();
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ParentRetirementRetainsCloseWhoseWorkerForwardingWasCancelled()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var raw = new RawChannel();
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closes = 0;
        var registration = new ObservedRegistration(raw, _ => { }, async (frame, ct) =>
        {
            if (frame.GetProperty("type").GetString() == "channel-close" &&
                Interlocked.Increment(ref closes) == 1)
            {
                closeEntered.TrySetResult();
                try { await blocked.Task.WaitAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    closeCancelled.TrySetResult();
                    throw;
                }
            }
        });
        await using var factory = new ReverseHttpServerTransportFactory();
        var entity = Guid.NewGuid().ToString("D");
        await using var lease = await factory.OnChannelOpenAsync(
            JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["type"] = "reverse-register", ["entity-id"] = entity,
            }), registration, lifetime.Token);
        Assert.NotNull(lease);
        await using var transport = await factory.ConnectToRegisteredAsync(entity, Peer, lifetime.Token)
            ?? throw new InvalidOperationException("The synthetic registration is missing.");
        await using var main = await transport.ConnectToMessageChannelAsync(
            JsonSerializer.SerializeToElement(new { type = "main" }), lifetime.Token);
        var opening = await raw.Outbound.ReadAsync(lifetime.Token);
        await main.DisposeAsync();
        await closeEntered.Task;
        await transport.DisposeAsync();
        await closeCancelled.Task;
        var forwarded = await raw.Outbound.ReadAsync(lifetime.Token);
        Assert.Equal("channel-close", forwarded.GetProperty("type").GetString());
        Assert.Equal(opening.GetProperty("channelId").GetString(), forwarded.GetProperty("channelId").GetString());
    }

    private sealed class ObservedRegistration(IMessageChannel inner, Action<JsonElement> sent,
        Func<JsonElement, CancellationToken, ValueTask>? beforeWrite = null) : IMessageChannel
    {
        public ChannelReader<JsonElement> Reader => inner.Reader;
        public ChannelWriter<JsonElement> Writer { get; } = new ObservedWriter(inner.Writer, sent, beforeWrite);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
        private sealed class ObservedWriter(ChannelWriter<JsonElement> inner, Action<JsonElement> sent,
            Func<JsonElement, CancellationToken, ValueTask>? beforeWrite)
            : ChannelWriter<JsonElement>
        {
            public override bool TryComplete(Exception? error = null) => inner.TryComplete(error);
            public override bool TryWrite(JsonElement item)
            {
                if (beforeWrite is not null)
                    throw new InvalidOperationException("Gated registration frames require asynchronous writes.");
                if (!inner.TryWrite(item)) return false;
                sent(item);
                return true;
            }
            public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
                => inner.WaitToWriteAsync(cancellationToken);
            public override async ValueTask WriteAsync(JsonElement item, CancellationToken cancellationToken = default)
            {
                if (beforeWrite is not null) await beforeWrite(item, cancellationToken);
                await inner.WriteAsync(item, cancellationToken);
                sent(item);
            }
        }
    }

    private sealed class Listener(TransportPeerIdentityProvider identities, int expectedControls = 8,
        Task? secondReplyGate = null) : ITransportListener, IChannelRecoveryControlListener
    {
        internal TaskCompletionSource OpenEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource OpenRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AllControlsEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource FirstControlEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ControlsRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Controls;
        public async Task<IAsyncDisposable?> OnChannelOpenAsync(JsonElement request, IMessageChannel channel, CancellationToken ct = default)
        {
            if (request.GetProperty("type").GetString() == "held")
            {
                this.OpenEntered.TrySetResult();
                await this.OpenRelease.Task.WaitAsync(ct);
            }
            await channel.Writer.WriteAsync(JsonSerializer.SerializeToElement(new { ordinary = "unread" }), ct);
            return new Owner();
        }
        public async Task<JsonElement?> OnRecoveryControlAsync(JsonElement request, IMessageChannel admittedChannel, CancellationToken cancellationToken)
        {
            Assert.Equal(Peer, identities.GetRequiredIdentity(admittedChannel));
            var count = Interlocked.Increment(ref this.Controls);
            if (count == 1) this.FirstControlEntered.TrySetResult();
            if (count == expectedControls) this.AllControlsEntered.TrySetResult();
            await this.ControlsRelease.Task.WaitAsync(cancellationToken);
            if (request.GetProperty("index").GetInt32() == 1 && secondReplyGate is not null)
                await secondReplyGate.WaitAsync(cancellationToken);
            return request;
        }
        public Task<IAsyncDisposable?> OnStreamOpenAsync(JsonElement request, Stream stream, CancellationToken ct = default)
            => Task.FromResult<IAsyncDisposable?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        private sealed class Owner : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RawChannel : IMessageChannel
    {
        private readonly Channel<JsonElement> incoming = Channel.CreateUnbounded<JsonElement>();
        private readonly Channel<JsonElement> outgoing = Channel.CreateUnbounded<JsonElement>();
        internal ChannelWriter<JsonElement> Inbound => this.incoming.Writer;
        internal ChannelReader<JsonElement> Outbound => this.outgoing.Reader;
        public ChannelReader<JsonElement> Reader => this.incoming.Reader;
        public ChannelWriter<JsonElement> Writer => this.outgoing.Writer;
        public ValueTask DisposeAsync()
        {
            this.incoming.Writer.TryComplete();
            this.outgoing.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
