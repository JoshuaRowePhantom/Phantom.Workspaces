using System.Net.WebSockets;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using Phantom.Workspaces.Transport.Http;
using Phantom.Workspaces.Transport.Tests.Infrastructure;

namespace Phantom.Workspaces.Transport.Tests;

public sealed class ChannelRecoveryControlTests
{
    [Theory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, true, true, true)]
    public async Task ServerRetirement_JoinsOwnedReplyWithoutCancelingItsWriteAndPreservesForeignFailure(
        bool deliveryCredit, bool failWrite, bool physical = false, bool stopViaRun = false)
    {
        var registry = new TransportRegistry();
        var listener = new Listener();
        listener.Release.TrySetResult();
        registry.Register(listener);
        using var outgoing = physical ? new TcpClient() : null;
        using var acceptor = physical ? new TcpListener(IPAddress.Loopback, 0) : null;
        TcpClient? accepted = null;
        WebSocket clientSocket;
        WebSocket serverSocket;
        if (physical)
        {
            acceptor!.Start();
            var accepting = acceptor.AcceptTcpClientAsync();
            await outgoing!.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)acceptor.LocalEndpoint).Port);
            accepted = await accepting;
            clientSocket = WebSocket.CreateFromStream(outgoing.GetStream(), false, null, Timeout.InfiniteTimeSpan);
            serverSocket = WebSocket.CreateFromStream(accepted.GetStream(), true, null, Timeout.InfiniteTimeSpan);
        }
        else (clientSocket, serverSocket) = PairedWebSocket.CreatePair();
        using var incoming = accepted;
        using var foreign = new CancellationTokenSource();
        await foreign.CancelAsync();
        var failure = failWrite ? new OperationCanceledException(foreign.Token) : null;
        using var held = new HeldReplySocket(serverSocket, failure);
        var server = new ServerHttpTransport(held, registry, TimeSpan.FromHours(1));
        using var stopping = new CancellationTokenSource();
        var running = server.RunAsync(stopping.Token);
        await using var client = new HttpTransport(clientSocket, TimeSpan.FromHours(1));
        try
        {
            await using var channel = await client.ConnectToMessageChannelAsync(
                JsonSerializer.SerializeToElement(new { type = "carrier" }));
            await listener.Opened.Task;
            var control = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(channel);
            var request = JsonSerializer.SerializeToElement(new
            {
                type = deliveryCredit ? "ack-agent-main-delivery" : "retire",
                value = "complete synthetic reply",
            });
            var pending = control.RecoverAsync(Guid.NewGuid(), request, CancellationToken.None);
            await held.Entered.Task;
            if (stopViaRun)
            {
                await stopping.CancelAsync();
                await listener.RetirementEntered.Task;
            }
            var retiring = server.DisposeAsync().AsTask();
            await listener.RetirementEntered.Task;
            Assert.False(retiring.IsCompleted);
            Assert.False(pending.IsCompleted);
            Assert.False(held.WriteToken.CanBeCanceled);
            if (physical) Assert.Equal(WebSocketState.Open, serverSocket.State);
            held.Release.TrySetResult();
            if (failure is null)
            {
                Assert.True(JsonElement.DeepEquals(request, await pending));
                await retiring;
            }
            else
            {
                var error = await Assert.ThrowsAsync<AggregateException>(() => retiring);
                Assert.All(error.Flatten().InnerExceptions, actual => Assert.Same(failure, actual));
                Assert.Contains(failure, error.Flatten().InnerExceptions);
                if (physical)
                {
                    var interrupted = await Assert.ThrowsAsync<WebSocketException>(() => pending);
                    Assert.Equal(WebSocketError.ConnectionClosedPrematurely, interrupted.WebSocketErrorCode);
                }
                else await Assert.ThrowsAsync<TransportReceiveInterruptedException>(() => pending);
            }
            if (physical)
            {
                // Join the actual peer-ended notification before disposing the
                // ordinary carrier; do not admit a new CLOSE onto a retired socket.
                Assert.NotNull(control.CarrierEnded);
                Assert.NotNull(await control.CarrierEnded);
            }
        }
        finally
        {
            held.Release.TrySetResult();
            await client.DisposeAsync();
            if (failure is null)
            {
                await server.DisposeAsync();
                var stopped = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
                Assert.True(stopped.CancellationToken.IsCancellationRequested);
            }
            else
            {
                var retired = await Assert.ThrowsAsync<AggregateException>(() => server.DisposeAsync().AsTask());
                Assert.All(retired.Flatten().InnerExceptions, actual => Assert.Same(failure, actual));
                var stopped = await Assert.ThrowsAsync<AggregateException>(() => running);
                Assert.All(stopped.Flatten().InnerExceptions, actual => Assert.Same(failure, actual));
            }
        }
    }

    private sealed class HeldReplySocket(WebSocket inner, OperationCanceledException? failure) : WebSocket
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken WriteToken { get; private set; }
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
            if (messageType == WebSocketMessageType.Text &&
                JsonSerializer.Deserialize<TransportFrame>(buffer.AsSpan())?.Type == "channel-recovery-result")
            {
                this.WriteToken = cancellationToken;
                this.Entered.TrySetResult();
                await this.Release.Task;
                cancellationToken.ThrowIfCancellationRequested();
                if (failure is not null) throw failure;
            }
            await inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
        }
    }

    [Fact]
    public async Task LogicalCarrierEnd_FailsOnlyItsWaitersAndMasksItsLateReplyWithoutRetiringCommandOwners()
    {
        var client = new ChannelRecoveryControlClient();
        var request = JsonSerializer.SerializeToElement(new { type = "execute-agent-interaction", interrupt = false });
        var originalIds = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        var original = originalIds.Select(id => client.RequestAsync("original", id, request,
            _ => Task.CompletedTask, CancellationToken.None)).ToArray();
        var loss = new EndOfStreamException("Actual logical carrier send lifetime ended.");
        var originalAdmitted = false;
        client.CloseAttachmentCarrier("original", loss);
        foreach (var pending in original)
            Assert.Same(loss, await Assert.ThrowsAsync<EndOfStreamException>(() => pending));
        var replacementId = Guid.NewGuid();
        var replacement = client.RequestAsync("replacement", replacementId, request,
            _ => Task.CompletedTask, CancellationToken.None);
        client.Receive("original", JsonSerializer.SerializeToElement(
            new ChannelRecoveryControlReply(originalIds[0], request)), () => originalAdmitted);
        Assert.False(replacement.IsCompleted);
        Assert.Throws<TransportException>(() => client.Receive("replacement", JsonSerializer.SerializeToElement(
            new ChannelRecoveryControlReply(originalIds[0], request)), () => true));
        client.Receive("replacement", JsonSerializer.SerializeToElement(
            new ChannelRecoveryControlReply(replacementId, request)), () => true);
        Assert.True(JsonElement.DeepEquals(request, await replacement));
    }

    [Theory(Timeout = 30000)]
    [InlineData(false, 6)]
    [InlineData(true, 2)]
    public async Task InteractionReplyTurnover_QueuesOneBoundedSuccessorPerOwnerUntilActualSendDrain(bool urgent, int limit)
    {
        var server = new ChannelRecoveryControlServer();
        var kind = urgent ? ChannelRecoveryControlBank.Interrupt : ChannelRecoveryControlBank.Interaction;
        var replyVisible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var successorsEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSuccessors = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visible = 0;
        var successors = 0;
        try
        {
            for (var index = 0; index < limit; index++)
                server.Start(async () =>
                {
                    if (Interlocked.Increment(ref visible) == limit) replyVisible.TrySetResult();
                    await releaseSend.Task;
                }, kind);
            await replyVisible.Task;
            for (var index = 0; index < limit; index++)
                server.Start(async () =>
                {
                    if (Interlocked.Increment(ref successors) == limit) successorsEntered.TrySetResult();
                    await releaseSuccessors.Task;
                }, kind);
            Assert.Equal(0, Volatile.Read(ref successors));
            Assert.Throws<TransportException>(() => server.Start(() => Task.CompletedTask, kind));
            releaseSend.TrySetResult();
            await successorsEntered.Task;
            var drain = server.DisposeAsync();
            Assert.Same(drain, server.DisposeAsync());
            Assert.False(drain.IsCompleted);
            Assert.Throws<TransportException>(() => server.Start(() => Task.CompletedTask, kind));
            releaseSuccessors.TrySetResult();
            await drain;
            Assert.Equal(limit, successors);
        }
        finally
        {
            releaseSend.TrySetResult();
            releaseSuccessors.TrySetResult();
            await server.DisposeAsync();
        }
    }

    [Fact(Timeout = 30000)]
    public async Task FourControlBanks_KeepIndependentBoundedReservesThroughActualRegistryAndCancelledRejoin()
    {
        var registry = new TransportRegistry();
        var listener = new Listener();
        registry.Register(listener);
        var (clientSocket, serverSocket) = PairedWebSocket.CreatePair();
        await using var server = new ServerHttpTransport(serverSocket, registry, TimeSpan.FromHours(1));
        using var stopping = new CancellationTokenSource();
        var running = server.RunAsync(stopping.Token);
        await using var client = new HttpTransport(clientSocket, TimeSpan.FromHours(1));
        await using var channel = await client.ConnectToMessageChannelAsync(JsonSerializer.SerializeToElement(new { type = "carrier" }));
        await listener.Opened.Task;
        var control = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(channel);
        var types = new[] { ("retire", false, 8), ("ack-agent-main-delivery", false, 8),
            ("execute-agent-interaction", false, 6), ("execute-agent-interaction", true, 2) };
        using var cancellation = new CancellationTokenSource();
        List<Task<JsonElement>> waits = [];
        var firstId = Guid.NewGuid();
        var firstRequest = JsonSerializer.SerializeToElement(new { type = "retire", interrupt = false, index = 0 });
        try
        {
            foreach (var (type, urgent, limit) in types)
            {
                for (var index = 0; index < limit; index++)
                {
                    var first = waits.Count == 0;
                    waits.Add(control.RecoverAsync(first ? firstId : Guid.NewGuid(),
                        first ? firstRequest : JsonSerializer.SerializeToElement(new { type, interrupt = urgent, index }),
                        first ? cancellation.Token : CancellationToken.None));
                }
                var overflow = control.RecoverAsync(Guid.NewGuid(),
                    JsonSerializer.SerializeToElement(new { type, interrupt = urgent, index = limit }), CancellationToken.None);
                if (type == "ack-agent-main-delivery")
                    await Assert.ThrowsAsync<ChannelAdmissionCreditRejectedException>(() => overflow);
                else await Assert.ThrowsAsync<TransportException>(() => overflow);
            }
            await listener.AllBanksEntered.Task;
            Assert.Equal(24, Volatile.Read(ref listener.Controls));
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waits[0]);
            var rejoined = control.RecoverAsync(firstId, firstRequest.Clone(), CancellationToken.None);
            Assert.False(rejoined.IsCompleted);
            await Assert.ThrowsAsync<TransportException>(() => control.RecoverAsync(Guid.NewGuid(),
                firstRequest, CancellationToken.None));
            listener.Release.TrySetResult();
            Assert.True(JsonElement.DeepEquals(firstRequest, await rejoined));
            await Task.WhenAll(waits.Skip(1));
            Assert.Equal(24, listener.Controls);
        }
        finally
        {
            listener.Release.TrySetResult();
            await client.DisposeAsync();
            await stopping.CancelAsync();
            try { await running; }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        }
    }

    [Fact(Timeout = 30000)]
    public async Task PhysicalLoss_MarksMainEndedBeforeFailingControlWaitersAndAdmittingTheirRetirement()
    {
        var registry = new TransportRegistry();
        var listener = new Listener();
        registry.Register(listener);
        var (clientSocket, serverSocket) = PairedWebSocket.CreatePair();
        await using var server = new ServerHttpTransport(serverSocket, registry, TimeSpan.FromHours(1));
        using var stopping = new CancellationTokenSource();
        var running = server.RunAsync(stopping.Token);
        await using var client = new HttpTransport(clientSocket, TimeSpan.FromHours(1));
        await using var channel = await client.ConnectToMessageChannelAsync(JsonSerializer.SerializeToElement(new { type = "carrier" }));
        await listener.Opened.Task;
        _ = await channel.Reader.ReadAsync();
        var entered = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.AfterRecoveryControlsClosed = () =>
        {
            try
            {
                Assert.True(channel.Reader.Completion.IsCompleted);
                var retiring = channel.DisposeAsync().AsTask();
                Assert.Same(retiring, channel.DisposeAsync().AsTask());
                entered.TrySetResult(retiring);
            }
            catch (Exception error) { entered.TrySetException(error); }
        };
        try
        {
            var control = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(channel);
            var operations = Enumerable.Range(0, 8).Select(index => control.RecoverAsync(Guid.NewGuid(),
                JsonSerializer.SerializeToElement(new { index }), CancellationToken.None)).ToArray();
            await listener.Entered.Task;
            serverSocket.Abort();
            await await entered.Task;
            foreach (var operation in operations)
                await Assert.ThrowsAsync<TransportReceiveInterruptedException>(() => operation);
            await Assert.ThrowsAsync<TransportReceiveInterruptedException>(() => channel.Reader.Completion);
        }
        finally
        {
            listener.Release.TrySetResult();
            client.AfterRecoveryControlsClosed = null;
            await stopping.CancelAsync();
            try { await running; }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        }
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CarrierRetirement_WaitsForAdmittedControlWriteAndPreservesCancelledOperationRejoin(bool deliveryCredit)
    {
        var registry = new TransportRegistry();
        var listener = new Listener();
        registry.Register(listener);
        var (clientSocket, serverSocket) = PairedWebSocket.CreatePair();
        await using var server = new ServerHttpTransport(serverSocket, registry, TimeSpan.FromHours(1));
        using var stopping = new CancellationTokenSource();
        var running = server.RunAsync(stopping.Token);
        await using var client = new HttpTransport(clientSocket, TimeSpan.FromHours(1));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.BeforeRecoveryControlSendAsync = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        try
        {
            await using var channel = await client.ConnectToMessageChannelAsync(JsonSerializer.SerializeToElement(new { type = "carrier" }));
            await listener.Opened.Task;
            var control = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(channel);
            var operation = Guid.NewGuid();
            var request = JsonSerializer.SerializeToElement(new
            {
                type = deliveryCredit ? "ack-agent-main-delivery" : "retire",
                generation = 7,
            });
            using var cancellation = new CancellationTokenSource();
            var original = control.RecoverAsync(operation, request, cancellation.Token);
            await entered.Task;
            await cancellation.CancelAsync();
            var retiring = channel.DisposeAsync().AsTask();
            Assert.Same(retiring, channel.DisposeAsync().AsTask());
            Assert.False(retiring.IsCompleted);
            await Assert.ThrowsAsync<EndOfStreamException>(() => control.RecoverAsync(Guid.NewGuid(),
                request, CancellationToken.None));
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original);
            await retiring;
            await using var replacement = await client.ConnectToMessageChannelAsync(JsonSerializer.SerializeToElement(new { type = "carrier" }));
            var rejoined = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(replacement)
                .RecoverAsync(operation, request.Clone(), CancellationToken.None);
            Assert.False(rejoined.IsCompleted);
            listener.Release.TrySetResult();
            Assert.True(JsonElement.DeepEquals(request, await rejoined));
            Assert.Equal(1, listener.Controls);
            Assert.Same(retiring, channel.DisposeAsync().AsTask());
        }
        finally
        {
            release.TrySetResult();
            listener.Release.TrySetResult();
            await client.DisposeAsync();
            await stopping.CancelAsync();
            try { await running; }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        }
    }

    [Fact(Timeout = 30000)]
    public async Task LogicalCarrierReplacement_JoinsExactOutstandingOperationWithoutAllocatingOrSendingAgain()
    {
        var client = new ChannelRecoveryControlClient();
        var originalCarrier = Guid.NewGuid().ToString();
        var replacementCarrier = Guid.NewGuid().ToString();
        var operation = Guid.NewGuid();
        var request = JsonSerializer.SerializeToElement(new { type = "retire", generation = 7 });
        var sent = 0;
        Task Send(JsonElement _) { Interlocked.Increment(ref sent); return Task.CompletedTask; }
        using var cancellation = new CancellationTokenSource();
        var first = client.RequestAsync(originalCarrier, operation, request, Send, cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var replacement = client.RequestAsync(replacementCarrier, operation, request.Clone(), Send, CancellationToken.None);
        Assert.False(replacement.IsCompleted);
        Assert.Equal(1, sent);
        await Assert.ThrowsAsync<TransportException>(() => client.RequestAsync(replacementCarrier, operation,
            JsonSerializer.SerializeToElement(new { type = "retire", generation = 8 }), Send, CancellationToken.None));
        var reply = JsonSerializer.SerializeToElement(new { retired = 7 });
        client.Receive(originalCarrier, JsonSerializer.SerializeToElement(new ChannelRecoveryControlReply(operation, reply)));
        Assert.True(JsonElement.DeepEquals(reply, await replacement));
        Assert.Equal(1, sent);
    }

    [Fact(Timeout = 30000)]
    public async Task ExistingCarrierControl_BypassesUnreadApplicationAndRetainsCancelledWaitCapacityUntilActualReply()
    {
        var registry = new TransportRegistry();
        var listener = new Listener();
        registry.Register(listener);
        var (clientSocket, serverSocket) = PairedWebSocket.CreatePair();
        await using var server = new ServerHttpTransport(serverSocket, registry, TimeSpan.FromHours(1));
        using var stopping = new CancellationTokenSource();
        var running = server.RunAsync(stopping.Token);
        await using var client = new HttpTransport(clientSocket, TimeSpan.FromHours(1));
        try
        {
            await using var channel = await client.ConnectToMessageChannelAsync(JsonSerializer.SerializeToElement(new { type = "carrier" }));
            await listener.Opened.Task;
            var control = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(channel);
            using var cancellation = new CancellationTokenSource();
            var waits = Enumerable.Range(0, 8).Select(index => control.RecoverAsync(Guid.NewGuid(),
                JsonSerializer.SerializeToElement(new { index }), index == 0 ? cancellation.Token : CancellationToken.None)).ToArray();
            await listener.Entered.Task;
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waits[0]);
            await Assert.ThrowsAsync<TransportException>(() => control.RecoverAsync(Guid.NewGuid(),
                JsonSerializer.SerializeToElement(new { index = 9 }), CancellationToken.None));
            Assert.All(waits.Skip(1), wait => Assert.False(wait.IsCompleted));
            listener.Release.TrySetResult();
            var replies = await Task.WhenAll(waits.Skip(1));
            Assert.Equal(Enumerable.Range(1, 7), replies.Select(reply => reply.GetProperty("index").GetInt32()));
            // Application messages were deliberately not consumed to make control
            // independence observable rather than inferred from a fast empty queue.
            Assert.Equal("unread", (await channel.Reader.ReadAsync()).GetProperty("ordinary").GetString());
            Assert.Equal(8, listener.Controls);
        }
        finally
        {
            listener.Release.TrySetResult();
            await client.DisposeAsync();
            await stopping.CancelAsync();
            try { await running; }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        }
    }

    private sealed class Listener : ITransportListener, IChannelRecoveryControlListener
    {
        internal TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RetirementEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AllBanksEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Controls;

        public async Task<IAsyncDisposable?> OnChannelOpenAsync(JsonElement request, IMessageChannel channel,
            CancellationToken ct = default)
        {
            await channel.Writer.WriteAsync(JsonSerializer.SerializeToElement(new { ordinary = "unread" }), ct);
            this.Opened.TrySetResult();
            return this;
        }
        public async Task<JsonElement?> OnRecoveryControlAsync(JsonElement request, IMessageChannel admittedChannel,
            CancellationToken cancellationToken)
        {
            var count = Interlocked.Increment(ref this.Controls);
            if (count == 8) this.Entered.TrySetResult();
            if (count == 24) this.AllBanksEntered.TrySetResult();
            await this.Release.Task;
            return request;
        }
        public Task<IAsyncDisposable?> OnStreamOpenAsync(JsonElement request, Stream stream, CancellationToken ct = default)
            => Task.FromResult<IAsyncDisposable?>(null);
        public ValueTask DisposeAsync()
        {
            this.RetirementEntered.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
