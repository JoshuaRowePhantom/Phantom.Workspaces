using Moq;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

public sealed class RecoveryCarrierSettlementTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PhysicalCreditLoss_RequiresSettledExactCarrierAndOriginalFailure(bool receiveFirst)
    {
        var channel = new Mock<IMessageChannel>().Object;
        var carrier = new RemoteAgentSessionClient.RecoveryCarrier(channel,
            new Mock<IChannelRecoveryControlClient>().Object, Session());
        var write = new MainDeliveryCreditWriteLostException("original", Guid.NewGuid(),
            new PhysicalControlWriteInterruptedException(new ObjectDisposedException("owned socket")));
        Exception primary = receiveFirst
            ? new TransportReceiveInterruptedException(new EndOfStreamException("owned receive"))
            : write;
        carrier.Failure = primary;
        carrier.Ended.TrySetResult();
        carrier.Closed.Cancel();
        Assert.False(carrier.Settled.Task.IsCompleted);
        Assert.False(carrier.TransportInterrupted);
        var drain = new MainDeliveryCreditCarrierLostException(channel, new AggregateException(write));
        carrier.Settle(primary, drain, null);
        Assert.True(carrier.Settled.Task.IsCompletedSuccessfully);
        Assert.True(carrier.TransportInterrupted);
        Assert.Equal(new Exception[] { primary, drain }, Assert.IsType<AggregateException>(carrier.Failure).InnerExceptions);
    }

    [Theory]
    [InlineData("wrong-carrier")]
    [InlineData("different-exchange")]
    [InlineData("foreign-cancel")]
    [InlineData("retirement-failure")]
    public void PhysicalCreditLoss_DoesNotAuthorizeForeignOrUnsettledRetirementFailures(string failureKind)
    {
        var channel = new Mock<IMessageChannel>().Object;
        var carrier = new RemoteAgentSessionClient.RecoveryCarrier(channel,
            new Mock<IChannelRecoveryControlClient>().Object, Session());
        var write = new MainDeliveryCreditWriteLostException("original", Guid.NewGuid(),
            new PhysicalControlWriteInterruptedException(new ObjectDisposedException("owned socket")));
        Exception primary = failureKind == "foreign-cancel"
            ? new OperationCanceledException(new CancellationToken(canceled: true)) : write;
        var drain = new MainDeliveryCreditCarrierLostException(
            failureKind == "wrong-carrier" ? new Mock<IMessageChannel>().Object : channel,
            new AggregateException(failureKind == "different-exchange"
                ? new MainDeliveryCreditWriteLostException("original", write.OperationId, write.InnerException!) : write));
        var retirement = failureKind == "retirement-failure" ? new InvalidDataException("actual drain failed") : null;
        carrier.Settle(primary, drain, retirement is null ? null : new AggregateException(primary, retirement));
        Assert.True(carrier.Settled.Task.IsCompletedSuccessfully);
        Assert.False(carrier.TransportInterrupted);
        var errors = Assert.IsType<AggregateException>(carrier.Failure).InnerExceptions;
        Assert.Contains(primary, errors);
        Assert.Contains(retirement ?? (Exception)drain, errors);
    }

    [Fact]
    public void OrdinaryReceiveLoss_IsNotReusableUntilActualRetirementCompletes()
    {
        var channel = new Mock<IMessageChannel>().Object;
        var carrier = new RemoteAgentSessionClient.RecoveryCarrier(channel,
            new Mock<IChannelRecoveryControlClient>().Object, Session());
        var failure = new EndOfStreamException("owned receive");
        carrier.Failure = failure;
        carrier.Ended.TrySetResult();
        Assert.False(carrier.TransportInterrupted);
        carrier.Settle(failure, null, null);
        Assert.True(carrier.TransportInterrupted);
        Assert.Same(failure, carrier.Failure);
    }

    private static AgentSessionOpenRequest Session() => new()
    {
        ProtocolVersion = AgentSessionProtocol.Version,
        AgentSessionId = "synthetic", ExpectedOwningProfileEntityId = "synthetic-owner",
        ExpectedOwnershipGeneration = 1, OpenIntent = AgentSessionOpenIntent.Attach,
        AttachmentToken = "synthetic-token", AttachmentGenerationId = Guid.NewGuid(), Capabilities = [],
    };
}
