using System.Net.WebSockets;
using Avalonia.Headless.XUnit;
using Moq;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory]
    [InlineData("normal-close")]
    [InlineData("unmarked-fault")]
    [InlineData("intentional-abort")]
    [InlineData("foreign-abort")]
    public async Task OwnedPhysicalReceiveObservation_RetainsExactFailureAndRequiresActualSocketRetirement(string kind)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(_ => { });
        var received = new TaskCompletionSource<WebSocketReceiveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = WebSocketState.Open;
        var inner = new Mock<WebSocket>();
        inner.SetupGet(socket => socket.State).Returns(() => state);
        inner.Setup(socket => socket.ReceiveAsync(It.IsAny<ArraySegment<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(received.Task);
        inner.Setup(socket => socket.Abort()).Callback(() => state = WebSocketState.Aborted);
        inner.Setup(socket => socket.Dispose()).Callback(() => state = WebSocketState.Closed);
        var connection = Guid.NewGuid().ToString("N");
        var allocation = Guid.NewGuid();
        using var socket = wire.CreatePhysicalServerSocket(inner.Object, connection);
        var reading = socket.ReceiveAsync(new byte[32], TestContext.Current.CancellationToken);
        Assert.False(reading.IsCompleted);
        Assert.Empty(wire.PhysicalReceiveFailures);
        if (kind == "normal-close")
        {
            received.SetResult(new(0, WebSocketMessageType.Close, true));
            Assert.Equal(WebSocketMessageType.Close, (await reading).MessageType);
            Assert.Empty(wire.PhysicalReceiveFailures);
            return;
        }
        if (kind == "intentional-abort")
        {
            wire.RecordPhysicalAbort(connection, "control", allocation);
            socket.Abort();
        }
        else if (kind == "foreign-abort")
            wire.RecordPhysicalAbort(Guid.NewGuid().ToString("N"), "control", allocation);
        var original = new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "original owned receive failure");
        received.SetException(original);
        Assert.Same(original, await Assert.ThrowsAsync<WebSocketException>(() => reading));
        var observed = Assert.Single(wire.PhysicalReceiveFailures).Value;
        Assert.Same(observed, original.Data["CanonicalRecovery.PhysicalReceive"]);
        Assert.Same(socket, observed.Socket);
        Assert.Same(inner.Object, observed.PhysicalSocket);
        Assert.NotEqual(Guid.Empty, observed.SocketId);
        Assert.Equal(connection, observed.Connection);
        Assert.Equal(kind == "intentional-abort", observed.AbortRequested);
        Assert.Equal(kind == "intentional-abort" ? "control" : null, observed.AbortKind);
        Assert.Equal(kind == "intentional-abort" ? allocation : (Guid?)null, observed.AbortAllocation);
        Assert.Equal((1, 0, false), observed.AtReceive);
        Assert.Equal(WebSocketError.ConnectionClosedPrematurely, observed.ErrorCode);
        Assert.False(observed.PhysicalRetirement.IsCompleted);
        Assert.False(wire.IsRetiredPhysicalReceiveFailure(original));
        socket.Dispose();
        await observed.PhysicalRetirement.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(kind == "intentional-abort", wire.IsRetiredPhysicalReceiveFailure(original));
    }

    [AvaloniaTheory]
    [InlineData("unmarked-fault")]
    [InlineData("intentional-abort")]
    [InlineData("foreign-abort")]
    public async Task OwnedPhysicalShutdownPressure_RequiresExactMarkerAndRetirementOfTheHeldWrite(string kind)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(_ => { });
        var received = new TaskCompletionSource<WebSocketReceiveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = WebSocketState.Open;
        var inner = new Mock<WebSocket>();
        inner.SetupGet(socket => socket.State).Returns(() => state);
        inner.Setup(socket => socket.ReceiveAsync(It.IsAny<ArraySegment<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(received.Task);
        inner.Setup(socket => socket.SendAsync(It.IsAny<ArraySegment<byte>>(), WebSocketMessageType.Binary,
            true, It.IsAny<CancellationToken>())).Returns(sent.Task);
        inner.Setup(socket => socket.Abort()).Callback(() => state = WebSocketState.Aborted);
        inner.Setup(socket => socket.Dispose()).Callback(() => state = WebSocketState.Closed);
        var connection = Guid.NewGuid().ToString("N");
        var allocation = Guid.NewGuid();
        using var socket = wire.CreatePhysicalServerSocket(inner.Object, connection);
        var reading = socket.ReceiveAsync(new byte[32], TestContext.Current.CancellationToken);
        var writing = socket.SendAsync(new byte[32], WebSocketMessageType.Binary, true, TestContext.Current.CancellationToken);
        try
        {
            Assert.False(reading.IsCompleted);
            Assert.False(writing.IsCompleted);
            Assert.Equal(1, wire.SocketOwners.Reads);
            Assert.Equal(1, wire.SocketOwners.Writes);
            if (kind == "intentional-abort")
            {
                wire.RecordPhysicalAbort(connection, "control", allocation);
                socket.Abort();
            }
            else if (kind == "foreign-abort")
                wire.RecordPhysicalAbort(Guid.NewGuid().ToString("N"), "control", allocation);
            var original = new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "owned shutdown receive failure");
            received.SetException(original);
            Assert.Same(original, await Assert.ThrowsAsync<WebSocketException>(() => reading));
            var observed = Assert.Single(wire.PhysicalReceiveFailures).Value;
            Assert.Same(socket, observed.Socket);
            Assert.Same(inner.Object, observed.PhysicalSocket);
            Assert.Same(observed, original.Data["CanonicalRecovery.PhysicalReceive"]);
            Assert.Equal(connection, observed.Connection);
            Assert.Equal((1, 1, false), observed.AtReceive);
            Assert.Equal(kind == "intentional-abort", observed.AbortRequested);
            Assert.Equal(kind == "intentional-abort" ? allocation : (Guid?)null, observed.AbortAllocation);
            socket.Dispose();
            Assert.Equal(0, wire.SocketOwners.Reads);
            Assert.Equal(1, wire.SocketOwners.Writes);
            Assert.Equal(0, wire.SocketOwners.RetiredServers);
            Assert.False(writing.IsCompleted);
            Assert.False(observed.PhysicalRetirement.IsCompleted);
            Assert.False(wire.IsRetiredPhysicalReceiveFailure(original));
            sent.SetResult();
            await writing;
            await observed.PhysicalRetirement.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, wire.SocketOwners.Writes);
            Assert.Equal(1, wire.SocketOwners.RetiredServers);
            Assert.Equal(kind == "intentional-abort", wire.IsRetiredPhysicalReceiveFailure(original));
        }
        finally
        {
            received.TrySetResult(new(0, WebSocketMessageType.Close, true));
            sent.TrySetResult();
            await writing;
        }
    }
}
