using System.Text.Json;
using Phantom.Workspaces.Transport.ReverseHttp;

namespace Phantom.Workspaces.Transport.Tests;

public sealed partial class ReverseRecoveryControlTests
{
    [Theory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PhysicalParentRetirement_JoinsAdmittedWriteAndPreservesNonTransportFailure(
        bool failWrite, bool protocolFailure)
    {
        await using var raw = new RawChannel();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidDataException("Synthetic non-transport CONTROL writer failure.");
        var registration = new ObservedRegistration(raw, _ => { }, async (frame, _) =>
        {
            if (frame.GetProperty("type").GetString() != "channel-recovery-control") return;
            entered.TrySetResult();
            await release.Task;
            if (failWrite) throw failure;
        });
        var parent = new ReverseHttpTransport(registration);
        var channel = await parent.ConnectToMessageChannelAsync(JsonSerializer.SerializeToElement(new { type = "carrier" }));
        var open = await raw.Outbound.ReadAsync();
        await raw.Inbound.WriteAsync(JsonSerializer.SerializeToElement(new
        {
            type = "channel-recovery-admitted", channelId = open.GetProperty("channelId").GetString(),
        }));
        var exchange = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(channel).RecoverAsync(Guid.NewGuid(),
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = "ack-agent-main-delivery", ["attachment-bound"] = true,
            }), CancellationToken.None);
        try
        {
            await entered.Task;
            if (protocolFailure)
            {
                await raw.Inbound.WriteAsync(JsonSerializer.SerializeToElement(new
                {
                    type = "channel-recovery-result", channelId = open.GetProperty("channelId").GetString(),
                    payload = new ChannelRecoveryControlReply(Guid.NewGuid(), null),
                }));
                await Assert.IsAssignableFrom<IChannelRecoveryControlClient>(channel).CarrierEnded!;
            }
            var retirement = parent.DisposeAsync().AsTask();
            await Assert.IsAssignableFrom<IChannelRecoveryControlClient>(channel).CarrierEnded!;
            Assert.False(retirement.IsCompleted);
            var carrier = channel.DisposeAsync().AsTask();
            Assert.False(carrier.IsCompleted);
            Assert.False(exchange.IsCompleted);
            release.TrySetResult();
            Assert.NotNull(await Record.ExceptionAsync(() => exchange));
            if (failWrite)
            {
                var parentFailure = await Record.ExceptionAsync(() => retirement);
                if (protocolFailure)
                {
                    var errors = Assert.IsType<AggregateException>(parentFailure).Flatten().InnerExceptions;
                    Assert.Contains(errors, error => ReferenceEquals(error, failure));
                    Assert.Contains(errors, error => error is TransportException);
                }
                else Assert.Same(failure, parentFailure);
                var retired = Assert.IsType<AggregateException>(await Record.ExceptionAsync(() => carrier));
                Assert.Contains(retired.Flatten().InnerExceptions, error => ReferenceEquals(error, failure));
            }
            else if (protocolFailure)
            {
                await Assert.ThrowsAsync<TransportException>(() => retirement);
                await carrier;
            }
            else { await retirement; await carrier; }
        }
        finally
        {
            release.TrySetResult();
            var retired = await Record.ExceptionAsync(() => parent.DisposeAsync().AsTask());
            if (failWrite && protocolFailure) Assert.IsType<AggregateException>(retired);
            else if (failWrite) Assert.Same(failure, retired);
            else if (protocolFailure) Assert.IsType<TransportException>(retired);
            else Assert.Null(retired);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task PhysicalLossBeforeRecoveryAdmission_FailsExactCreditExchangeAfterItsWriteOwnerDrains()
    {
        await using var raw = new RawChannel();
        await using var parent = new ReverseHttpTransport(raw);
        var channel = await parent.ConnectToMessageChannelAsync(JsonSerializer.SerializeToElement(new { type = "carrier" }));
        _ = await raw.Outbound.ReadAsync();
        var operation = Guid.NewGuid();
        var exchange = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(channel).RecoverAsync(operation,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = "ack-agent-main-delivery", ["attachment-bound"] = true,
            }), CancellationToken.None);
        Assert.False(exchange.IsCompleted);
        await parent.DisposeAsync();
        var failedWrite = await Assert.ThrowsAsync<MainDeliveryCreditWriteLostException>(() => exchange);
        Assert.Equal(operation, failedWrite.OperationId);
        var retired = await Assert.ThrowsAsync<MainDeliveryCreditCarrierLostException>(() => channel.DisposeAsync().AsTask());
        Assert.Same(channel, retired.Carrier);
        Assert.True(retired.ContainsExchangeFailure(failedWrite));
    }

    [Theory(Timeout = 30000)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task DispatcherShutdownDrainsActualControlResponseWritesAndPreservesNonOwnerFailures(int failureKind)
    {
        await using var raw = new RawChannel();
        using var foreignCancellation = new CancellationTokenSource();
        foreignCancellation.Cancel();
        Exception? expectedFailure = failureKind switch
        {
            1 => new InvalidDataException("Synthetic actual CONTROL response write failure."),
            2 => new OperationCanceledException("Synthetic foreign cancellation.", foreignCancellation.Token),
            _ => null,
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        var cancellations = 0;
        var registration = new ObservedRegistration(raw, _ => { }, async (frame, token) =>
        {
            if (frame.GetProperty("type").GetString() != "channel-recovery-result") return;
            using var cancellation = token.Register(() =>
            {
                if (Interlocked.Increment(ref cancellations) == 2) cancelled.TrySetResult();
            });
            if (Interlocked.Increment(ref writes) == 2) entered.TrySetResult();
            await release.Task;
            if (expectedFailure is not null) throw expectedFailure;
            token.ThrowIfCancellationRequested();
        });
        var registry = new TransportRegistry();
        var identities = new TransportPeerIdentityProvider();
        var listener = new Listener(identities, expectedControls: 2);
        registry.Register(listener);
        var dispatcher = new ReverseExecutionDispatcher(registration, registry, identities);
        try
        {
            await raw.Inbound.WriteAsync(JsonSerializer.SerializeToElement(new
            {
                type = "channel-open", channelId = "carrier", recoveryControl = true,
                authenticatedPeer = new
                {
                    authenticationScheme = Peer.AuthenticationScheme, stablePeerId = Peer.StablePeerId,
                    userEntityId = Peer.UserEntityId,
                },
                request = new { type = "carrier" },
            }));
            Assert.Equal("channel-message", (await raw.Outbound.ReadAsync()).GetProperty("type").GetString());
            Assert.Equal("channel-recovery-admitted", (await raw.Outbound.ReadAsync()).GetProperty("type").GetString());
            listener.ControlsRelease.TrySetResult();
            for (var index = 0; index < 2; index++)
                await raw.Inbound.WriteAsync(JsonSerializer.SerializeToElement(new
                {
                    type = "channel-recovery-control", channelId = "carrier",
                    payload = new ChannelRecoveryControlRequest(Guid.NewGuid(), JsonSerializer.SerializeToElement(new { index })),
                }));
            await entered.Task;
            Assert.Equal(2, listener.Controls);
            var retirement = dispatcher.DisposeAsync().AsTask();
            await cancelled.Task;
            Assert.Same(retirement, dispatcher.DisposeAsync().AsTask());
            Assert.False(retirement.IsCompleted);
            Assert.False(dispatcher.Completion.IsCompleted);
            release.TrySetResult();
            if (expectedFailure is null)
            {
                await retirement;
                Assert.Equal(ReverseDispatchStopReason.Stopped, (await dispatcher.Completion).Reason);
            }
            else
            {
                var failure = await Assert.ThrowsAsync<AggregateException>(() => retirement);
                Assert.Contains(failure.Flatten().InnerExceptions, error => ReferenceEquals(error, expectedFailure));
            }
            Assert.Equal(2, writes);
            Assert.Equal(2, cancellations);
        }
        finally
        {
            release.TrySetResult();
            var failure = await Record.ExceptionAsync(() => dispatcher.DisposeAsync().AsTask());
            if (expectedFailure is null) Assert.Null(failure);
            else Assert.Contains(Assert.IsType<AggregateException>(failure).Flatten().InnerExceptions,
                error => ReferenceEquals(error, expectedFailure));
        }
    }
}
