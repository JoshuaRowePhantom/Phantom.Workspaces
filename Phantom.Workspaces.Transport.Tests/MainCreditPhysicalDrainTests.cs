using System.Net.WebSockets;
using System.Text.Json;
using Phantom.Workspaces.Transport.Http;
using Phantom.Workspaces.Transport.Tests.Infrastructure;

namespace Phantom.Workspaces.Transport.Tests;

public sealed class MainCreditPhysicalDrainTests
{
    [Theory(Timeout = 30000)]
    [InlineData(true, "main-credit-carrier-ended")]
    [InlineData(false, "main-credit-carrier-ended")]
    [InlineData(true, "recovery-control-failed")]
    public async Task EndedCarrierRefusal_IsNotSuccessfulCreditOrAnAuthorizationFallback(bool bound, string error)
    {
        var client = new ChannelRecoveryControlClient();
        var operation = Guid.NewGuid();
        var request = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["type"] = "ack-agent-main-delivery", ["attachment-bound"] = bound,
        });
        var exchange = client.RequestAsync("original", operation, request, _ => Task.CompletedTask, CancellationToken.None);
        Assert.Throws<TransportException>(() => client.Receive("replacement", JsonSerializer.SerializeToElement(
            new ChannelRecoveryControlReply(operation, null, error))));
        Assert.False(exchange.IsCompleted);
        client.Receive("original", JsonSerializer.SerializeToElement(new ChannelRecoveryControlReply(operation, null, error)));
        if (bound && error == "main-credit-carrier-ended")
            await Assert.ThrowsAsync<MainDeliveryCreditCarrierEndedException>(() => exchange);
        else await Assert.ThrowsAsync<ChannelAdmissionCreditRejectedException>(() => exchange);
    }

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdmittedReply_RetainsExactCarrierBeforeQueuedExecutionAndPreservesWriteFailure(bool failWrite)
    {
        var server = new ChannelRecoveryControlServer();
        var replies = new ChannelRecoveryControlSends();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expected = new InvalidDataException("Synthetic independent admitted-reply failure.");
        server.BeforeOperationAsync = async () => { entered.TrySetResult(); await release.Task; };
        var executed = 0;
        server.Start(() =>
        {
            Interlocked.Increment(ref executed);
            if (failWrite) throw expected;
            return Task.CompletedTask;
        }, ChannelRecoveryControlBank.DeliveryCredit, replies);
        await entered.Task;
        var localDrain = replies.Close();
        var serverDrain = server.DisposeAsync();
        Assert.False(localDrain.IsCompleted);
        Assert.False(serverDrain.IsCompleted);
        Assert.Throws<EndOfStreamException>(() => replies.Reserve());
        var later = new ChannelRecoveryControlServer();
        Assert.False(later.Start(() => throw new InvalidOperationException("Late credit must not execute."),
            ChannelRecoveryControlBank.DeliveryCredit, replies));
        await later.DisposeAsync();
        release.TrySetResult();
        if (failWrite)
        {
            Assert.Same(expected, await Record.ExceptionAsync(() => localDrain));
            Assert.Same(expected, await Record.ExceptionAsync(() => serverDrain));
        }
        else { await localDrain; await serverDrain; }
        Assert.Equal(1, executed);
    }

    [Theory(Timeout = 30000)]
    [InlineData(true, 0, false)]
    [InlineData(false, 0, false)]
    [InlineData(true, 1, false)]
    [InlineData(true, 2, false)]
    [InlineData(true, 3, false)]
    [InlineData(true, 4, false)]
    [InlineData(true, 0, true)]
    public async Task HttpPhysicalLoss_JoinsActualWriteAndClassifiesOnlyBoundCreditDelivery(
        bool boundCredit, int failureKind, bool closeCarrierFirst)
    {
        var (clientSocket, serverSocket) = PairedWebSocket.CreatePair();
        using var socket = new HeldWriteSocket(clientSocket, failureKind);
        var parent = new HttpTransport(socket, TimeSpan.FromHours(1));
        var channel = await parent.ConnectToMessageChannelAsync(JsonSerializer.SerializeToElement(new { type = "carrier" }));
        var control = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(channel);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        parent.AfterRecoveryControlsClosed = () => ended.TrySetResult();
        var request = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["type"] = boundCredit ? "ack-agent-main-delivery" : "retire",
            ["attachment-bound"] = boundCredit,
        });
        var operation = Guid.NewGuid();
        var exchange = control.RecoverAsync(operation, request, CancellationToken.None);
        try
        {
            await socket.Entered.Task;
            if (closeCarrierFirst)
            {
                await serverSocket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new TransportFrame
                {
                    Type = TransportFrame.Types.ChannelClose, ChannelId = socket.ChannelId,
                }), WebSocketMessageType.Text, true, CancellationToken.None);
                await control.CarrierEnded!;
                Assert.False(exchange.IsCompleted);
            }
            serverSocket.Abort();
            await ended.Task;
            var parentDrain = parent.DisposeAsync().AsTask();
            var carrierDrain = channel.DisposeAsync().AsTask();
            Assert.False(parentDrain.IsCompleted);
            Assert.False(carrierDrain.IsCompleted);
            Assert.False(exchange.IsCompleted);
            await Assert.ThrowsAsync<TransportReceiveInterruptedException>(() =>
                control.RecoverAsync(Guid.NewGuid(), request, CancellationToken.None));
            socket.Release.TrySetResult();
            var exchangeFailure = await Record.ExceptionAsync(() => exchange);
            Assert.NotNull(exchangeFailure);
            if (boundCredit && failureKind is 0 or 2)
            {
                var failedWrite = Assert.IsType<MainDeliveryCreditWriteLostException>(exchangeFailure);
                Assert.Equal(operation, failedWrite.OperationId);
                var carrierLoss = await Assert.ThrowsAsync<MainDeliveryCreditCarrierLostException>(() => carrierDrain);
                Assert.Same(channel, carrierLoss.Carrier);
                Assert.True(carrierLoss.ContainsExchangeFailure(failedWrite));
                await parentDrain;
            }
            else
            {
                Assert.IsNotType<MainDeliveryCreditWriteLostException>(exchangeFailure);
                var carrierFailure = await Record.ExceptionAsync(() => carrierDrain);
                Assert.NotNull(carrierFailure);
                Assert.IsNotType<MainDeliveryCreditCarrierLostException>(carrierFailure);
                Assert.NotNull(await Record.ExceptionAsync(() => parentDrain));
            }
        }
        finally
        {
            socket.Release.TrySetResult();
            parent.AfterRecoveryControlsClosed = null;
            var failure = await Record.ExceptionAsync(() => parent.DisposeAsync().AsTask());
            if (boundCredit && failureKind is 0 or 2) Assert.Null(failure);
            else Assert.NotNull(failure);
        }
    }

    private sealed class HeldWriteSocket(WebSocket inner, int failureKind) : WebSocket
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? ChannelId { get; private set; }
        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
        public override string? CloseStatusDescription => inner.CloseStatusDescription;
        public override WebSocketState State => inner.State;
        public override string? SubProtocol => inner.SubProtocol;
        public override void Abort() => inner.Abort();
        public override void Dispose() => inner.Dispose();
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token)
            => inner.CloseAsync(status, description, token);
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token)
            => inner.CloseOutputAsync(status, description, token);
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
            => inner.ReceiveAsync(buffer, token);
        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type,
            bool endOfMessage, CancellationToken token)
        {
            using var frame = JsonDocument.Parse(buffer.AsMemory());
            if (frame.RootElement.GetProperty("type").GetString() == TransportFrame.Types.ChannelOpen)
                this.ChannelId = frame.RootElement.GetProperty("channel-id").GetString();
            if (frame.RootElement.GetProperty("type").GetString() == "channel-recovery-control")
            {
                this.Entered.TrySetResult();
                await this.Release.Task;
                if (failureKind == 1) throw new InvalidDataException("Synthetic non-transport writer failure.");
                Assert.Equal(WebSocketState.Closed, inner.State);
                if (failureKind == 2) throw new OperationCanceledException(CancellationToken.None);
                if (failureKind == 3) throw new OperationCanceledException(new CancellationToken(canceled: true));
                if (failureKind == 4) throw new AggregateException();
                throw new WebSocketException(WebSocketError.InvalidState);
            }
            await inner.SendAsync(buffer, type, endOfMessage, token);
        }
    }
}
