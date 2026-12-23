using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Phantom.Workspaces.Transport.Http;
using Phantom.Workspaces.Transport.Tests.Infrastructure;

namespace Phantom.Workspaces.Transport.Tests;

public sealed class AcknowledgedChannelLifetimeTests
{
    [Theory]
    [InlineData(MessageChannelRecoveryBank.Read, false)]
    [InlineData(MessageChannelRecoveryBank.Read, true)]
    [InlineData(MessageChannelRecoveryBank.Query, false)]
    [InlineData(MessageChannelRecoveryBank.Query, true)]
    public async Task SharedSignedAdmission_QueuesAcrossScopesUntilActualOwnerAndReceiptDrain(
        MessageChannelRecoveryBank bank, bool cancelQueued)
    {
        var registry = new MessageChannelRecoveryRegistry();
        await using var first = registry.CreateScope();
        await using var second = registry.CreateScope();
        var server = new AcknowledgedServerChannels();
        var allOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var independentOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerRetiring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOwner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiptSending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReceipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = 0;
        var ids = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid().ToString("D")).ToArray();
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        bool Open(int index, MessageChannelRecoveryScope scope, int slot, MessageChannelRecoveryBank selected)
        {
            var channel = new AdmissionChannel();
            return server.TryOpen(ids[index], channel, channel.Complete,
                _ => ValueTask.CompletedTask, _ =>
                {
                    if (index < 8 && Interlocked.Increment(ref opened) == 8) allOpened.TrySetResult();
                    if (index == 8) queuedOpened.TrySetResult();
                    if (index == 9) independentOpened.TrySetResult();
                    return Task.FromResult<IAsyncDisposable?>(new Retirement(async () =>
                    {
                        if (index != 0) return;
                        ownerRetiring.TrySetResult();
                        await releaseOwner.Task;
                    }));
                }, async (error, _) =>
                {
                    if (error is not null) failures.Enqueue(error);
                    if (index != 0) return;
                    receiptSending.TrySetResult();
                    await releaseReceipt.Task;
                }, scope, new(scope.Id, slot, 1, Guid.Parse(ids[index]), selected),
                retirementQuery: selected == MessageChannelRecoveryBank.Query);
        }
        try
        {
            for (var index = 0; index < 8; index++) Assert.True(Open(index, first, index, bank));
            await allOpened.Task.WaitAsync(Ct());
            Assert.True(Open(8, second, 0, bank));
            Assert.False(queuedOpened.Task.IsCompleted);
            var independent = bank == MessageChannelRecoveryBank.Read
                ? MessageChannelRecoveryBank.Query : MessageChannelRecoveryBank.Read;
            Assert.True(Open(9, second, 1, independent));
            await independentOpened.Task.WaitAsync(Ct());
            Assert.True(server.RequestClose(ids[9]));
            if (cancelQueued)
            {
                var ticket = new MessageChannelRecoveryTicket(second.Id, 0, 1, Guid.Parse(ids[8]), bank);
                var receipt = await second.RetireAsync(ticket, Ct());
                Assert.Equal(ticket, receipt.Ticket);
                Assert.False(queuedOpened.Task.IsCompleted);
            }
            Assert.True(server.RequestClose(ids[0]));
            await ownerRetiring.Task.WaitAsync(Ct());
            Assert.False(queuedOpened.Task.IsCompleted);
            releaseOwner.TrySetResult();
            await receiptSending.Task.WaitAsync(Ct());
            Assert.False(queuedOpened.Task.IsCompleted);
            releaseReceipt.TrySetResult();
            if (!cancelQueued) await queuedOpened.Task.WaitAsync(Ct());
        }
        finally
        {
            releaseOwner.TrySetResult();
            releaseReceipt.TrySetResult();
            await server.DisposeAsync();
        }
        Assert.Empty(failures);
        Assert.Equal(8, opened);
    }

    private sealed class AdmissionChannel : IMessageChannel
    {
        private readonly Channel<JsonElement> data = Channel.CreateUnbounded<JsonElement>();
        public ChannelReader<JsonElement> Reader => this.data.Reader;
        public ChannelWriter<JsonElement> Writer => this.data.Writer;
        internal void Complete() => this.data.Writer.TryComplete();
        public ValueTask DisposeAsync() { this.Complete(); return ValueTask.CompletedTask; }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task CompletingReply_OnlyVisibleInActualRetirementReceiptAfterOwnerDrain(bool reverse, bool hasResponse)
    {
        var listener = new GatedListener();
        await using var fixture = await Fixture.CreateAsync(listener, reverse);
        await using var owner = await fixture.Client.ConnectToMessageChannelAsync(
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = hasResponse ? "final" : "final-empty",
                ["transport-acknowledged-lifetime"] = true, ["transport-retirement-query"] = true,
            }), Ct());
        await listener.RetirementStarted.Task.WaitAsync(Ct());
        Assert.False(owner.Reader.TryRead(out _));
        Assert.Equal(0, listener.RetirementCount);
        listener.ReleaseRetirement.TrySetResult();
        if (hasResponse)
            Assert.Equal("final", (await owner.Reader.ReadAsync(Ct())).GetProperty("value").GetString());
        else
            await Assert.ThrowsAsync<ChannelClosedException>(() => owner.Reader.ReadAsync(Ct()).AsTask());
        Assert.Equal(1, listener.RetirementCount);
        var retirement = owner.DisposeAsync().AsTask();
        Assert.Same(retirement, owner.DisposeAsync().AsTask());
        await retirement.WaitAsync(Ct());
    }

    private static CancellationToken Ct() => new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;
    private static JsonElement Request(string name) => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
    {
        ["type"] = name, ["transport-acknowledged-lifetime"] = true,
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retirement_JoinsLateOpenAndCleanup_WithoutBlockingIndependentChannel(bool reverse)
    {
        var listener = new GatedListener();
        await using var fixture = await Fixture.CreateAsync(listener, reverse);
        var held = await fixture.Client.ConnectToMessageChannelAsync(Request("held"), Ct());
        await listener.Opened.Task.WaitAsync(Ct());
        var retiring = held.DisposeAsync().AsTask();
        Assert.Same(retiring, held.DisposeAsync().AsTask());
        await listener.Cancelled.Task.WaitAsync(Ct());
        Assert.False(retiring.IsCompleted);

        await using (var independent = await fixture.Client.ConnectToMessageChannelAsync(Request("ready"), Ct()))
            Assert.Equal("ready", (await independent.Reader.ReadAsync(Ct())).GetProperty("value").GetString());
        Assert.False(retiring.IsCompleted);

        listener.ReleaseOpen.TrySetResult();
        await listener.RetirementStarted.Task.WaitAsync(Ct());
        Assert.False(retiring.IsCompleted);
        Assert.False(held.Reader.TryRead(out _));
        listener.ReleaseRetirement.TrySetResult();
        await retiring.WaitAsync(Ct());
        Assert.Equal(1, listener.RetirementCount);
        Assert.False(held.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServerRetirement_IsOneReceiptAndJoinsTheExactLateAllocation(bool reverse)
    {
        var listener = new GatedListener();
        await using var fixture = await Fixture.CreateAsync(listener, reverse);
        var held = await fixture.Client.ConnectToMessageChannelAsync(Request("held"), Ct());
        await listener.Opened.Task.WaitAsync(Ct());
        var draining = fixture.StopServer();
        Assert.Same(draining, fixture.StopServer());
        await listener.Cancelled.Task.WaitAsync(Ct());
        Assert.False(draining.IsCompleted);
        listener.ReleaseOpen.TrySetResult();
        await listener.RetirementStarted.Task.WaitAsync(Ct());
        Assert.False(draining.IsCompleted);
        listener.ReleaseRetirement.TrySetResult();
        await draining.WaitAsync(Ct());
        Assert.Equal(1, listener.RetirementCount);
        await held.DisposeAsync().AsTask().WaitAsync(Ct());
    }

    [Fact]
    public async Task AmbiguousHttpOpen_DrainsItsExactTicketBeforeSurfacingOriginalWriteFailure()
    {
        var listener = new GatedListener();
        var original = new IOException("Synthetic open publication acknowledgement was lost.");
        await using var fixture = await Fixture.CreateAsync(listener, reverse: false, original);
        var opening = fixture.Client.ConnectToMessageChannelAsync(Request("held"), Ct());
        await listener.Opened.Task.WaitAsync(Ct());
        await listener.Cancelled.Task.WaitAsync(Ct());
        Assert.False(opening.IsCompleted);
        listener.ReleaseOpen.TrySetResult();
        await listener.RetirementStarted.Task.WaitAsync(Ct());
        Assert.False(opening.IsCompleted);
        listener.ReleaseRetirement.TrySetResult();
        Assert.Same(original, await Assert.ThrowsAsync<IOException>(() => opening));
        Assert.Equal(1, listener.RetirementCount);
        await using var independent = await fixture.Client.ConnectToMessageChannelAsync(Request("ready"), Ct());
        Assert.Equal("ready", (await independent.Reader.ReadAsync(Ct())).GetProperty("value").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Admission_HoldsCapacityUntilRetirementAndCancelsBeforeAllocatingNinthChannel(bool reverse)
    {
        var listener = new GatedListener(holdReadyRetirement: true);
        await using var fixture = await Fixture.CreateAsync(listener, reverse);
        List<IMessageChannel> owners = [];
        for (var index = 0; index < 8; index++)
        {
            var owner = await fixture.Client.ConnectToMessageChannelAsync(Request("ready"), Ct());
            await owner.Reader.ReadAsync(Ct());
            owners.Add(owner);
        }
        using var cancellation = new CancellationTokenSource();
        var ninth = fixture.Client.ConnectToMessageChannelAsync(Request("ready"), cancellation.Token);
        Assert.False(ninth.IsCompleted);
        var firstRetirement = owners[0].DisposeAsync().AsTask();
        await listener.RetirementStarted.Task.WaitAsync(Ct());
        Assert.False(firstRetirement.IsCompleted);
        Assert.False(ninth.IsCompleted);
        await cancellation.CancelAsync();
        var interrupted = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ninth);
        Assert.Equal(cancellation.Token, interrupted.CancellationToken);
        Assert.Equal(8, listener.OpenCount);
        listener.ReleaseRetirement.TrySetResult();
        await Task.WhenAll(owners.Select(owner => owner.DisposeAsync().AsTask())).WaitAsync(Ct());
        await using var next = await fixture.Client.ConnectToMessageChannelAsync(Request("ready"), Ct());
        await next.Reader.ReadAsync(Ct());
        Assert.Equal(9, listener.OpenCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupFailure_IsNotASuccessfulRetirement_AndTheServerRetainsItsOriginalFailure(bool reverse)
    {
        var original = new InvalidOperationException("Synthetic lease retirement failed.");
        var listener = new GatedListener { RetirementFailure = original };
        await using var fixture = await Fixture.CreateAsync(listener, reverse);
        fixture.ExpectedFailure = original;
        var owner = await fixture.Client.ConnectToMessageChannelAsync(Request("held"), Ct());
        await listener.Opened.Task.WaitAsync(Ct());
        var retirement = owner.DisposeAsync().AsTask();
        await listener.Cancelled.Task.WaitAsync(Ct());
        listener.ReleaseOpen.TrySetResult();
        await listener.RetirementStarted.Task.WaitAsync(Ct());
        Assert.False(retirement.IsCompleted);
        listener.ReleaseRetirement.TrySetResult();
        await Assert.ThrowsAsync<TransportException>(() => retirement);
        var failure = await Assert.ThrowsAsync<AggregateException>(() => fixture.StopServer());
        Assert.All(failure.Flatten().InnerExceptions, error => Assert.Same(original, error));
        Assert.Equal(1, listener.RetirementCount);
    }

    private sealed class GatedListener(bool holdReadyRetirement = false) : ITransportListener
    {
        internal readonly TaskCompletionSource Opened = NewSignal();
        internal readonly TaskCompletionSource Cancelled = NewSignal();
        internal readonly TaskCompletionSource ReleaseOpen = NewSignal();
        internal readonly TaskCompletionSource RetirementStarted = NewSignal();
        internal readonly TaskCompletionSource ReleaseRetirement = NewSignal();
        internal int RetirementCount;
        internal int OpenCount;
        internal Exception? RetirementFailure;
        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IAsyncDisposable?> OnChannelOpenAsync(JsonElement request, IMessageChannel channel, CancellationToken ct = default)
        {
            Interlocked.Increment(ref this.OpenCount);
            if (request.GetProperty("type").GetString() is "final" or "final-empty")
                return new FinalResponseRetirement(async () =>
                {
                    this.RetirementStarted.TrySetResult();
                    await this.ReleaseRetirement.Task;
                    Interlocked.Increment(ref this.RetirementCount);
                }, request.GetProperty("type").GetString() == "final");
            if (request.GetProperty("type").GetString() == "ready")
            {
                await channel.Writer.WriteAsync(JsonSerializer.SerializeToElement(new { value = "ready" }), ct);
                return new Retirement(async () =>
                {
                    if (!holdReadyRetirement) return;
                    this.RetirementStarted.TrySetResult();
                    await this.ReleaseRetirement.Task;
                });
            }
            using var registration = ct.Register(() => this.Cancelled.TrySetResult());
            this.Opened.TrySetResult();
            await this.ReleaseOpen.Task;
            await channel.Writer.WriteAsync(JsonSerializer.SerializeToElement(new { privateValue = "late synthetic body" }));
            return new Retirement(async () =>
            {
                Interlocked.Increment(ref this.RetirementCount);
                this.RetirementStarted.TrySetResult();
                await this.ReleaseRetirement.Task;
                if (this.RetirementFailure is { } failure) throw failure;
            });
        }

        public Task<IAsyncDisposable?> OnStreamOpenAsync(JsonElement request, Stream stream, CancellationToken ct = default)
            => Task.FromResult<IAsyncDisposable?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Retirement(Func<Task> retire) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(retire());
    }

    private sealed class FinalResponseRetirement(Func<Task> retire, bool hasResponse) : IRetirementResponseMessageChannelLease
    {
        private readonly Lazy<Task> retirement = new(retire);
        public Task Completion => Task.CompletedTask;
        public JsonElement? RetirementResponse => hasResponse ? JsonSerializer.SerializeToElement(new { value = "final" }) : null;
        public ValueTask DisposeAsync() => new(this.retirement.Value);
    }

    private sealed class Fixture(ITransport client, Func<Task> stopServer, Func<ValueTask> dispose) : IAsyncDisposable
    {
        internal ITransport Client => client;
        internal Task StopServer() => stopServer();
        internal Exception? ExpectedFailure;
        public async ValueTask DisposeAsync()
        {
            try { await dispose(); }
            catch (AggregateException error) when (this.ExpectedFailure is { } expected
                && error.Flatten().InnerExceptions.All(failure => ReferenceEquals(failure, expected))) { }
        }

        internal static async Task<Fixture> CreateAsync(GatedListener listener, bool reverse, IOException? failOpen = null)
        {
            var registry = new TransportRegistry();
            registry.Register(listener);
            if (reverse)
            {
                var relay = await HubRelayHarness.CreateAsync(registry, Ct());
                var client = await relay.ConnectMachineBAsync(Ct());
                return new(client, () => relay.ExecutorDispatcher.DisposeAsync().AsTask(), relay.DisposeAsync);
            }
            var (clientSocket, serverSocket) = PairedWebSocket.CreatePair();
            var server = new ServerHttpTransport(serverSocket, registry, TimeSpan.FromHours(1));
            var running = server.RunAsync();
            var http = new HttpTransport(failOpen is null ? clientSocket : new AmbiguousOpenSocket(clientSocket, failOpen),
                TimeSpan.FromHours(1));
            return new(http, () => server.DisposeAsync().AsTask(), async () =>
            {
                List<Exception> errors = [];
                try { await http.DisposeAsync(); }
                catch (Exception error) { errors.Add(error); }
                try { await server.DisposeAsync(); }
                catch (Exception error) { errors.Add(error); }
                try { await running; }
                catch (OperationCanceledException error) { Assert.True(error.CancellationToken.IsCancellationRequested); }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count != 0) throw new AggregateException(errors);
            });
        }
    }

    private sealed class AmbiguousOpenSocket(WebSocket inner, IOException failure) : WebSocket
    {
        private int failed;
        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
        public override string? CloseStatusDescription => inner.CloseStatusDescription;
        public override WebSocketState State => inner.State;
        public override string? SubProtocol => inner.SubProtocol;
        public override void Abort() => inner.Abort();
        public override void Dispose() => inner.Dispose();
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => inner.CloseAsync(closeStatus, statusDescription, cancellationToken);
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => inner.ReceiveAsync(buffer, cancellationToken);
        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            await inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
            if (messageType == WebSocketMessageType.Text &&
                JsonSerializer.Deserialize<TransportFrame>(buffer.AsSpan())?.Type == TransportFrame.Types.ChannelOpen
                && Interlocked.Exchange(ref this.failed, 1) == 0) throw failure;
        }
    }
}
