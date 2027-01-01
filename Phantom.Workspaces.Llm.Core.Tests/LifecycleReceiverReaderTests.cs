using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class LifecycleReceiverReaderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingRead_IsJoinedBeforeDisposal_AndDoesNotMaskPrimary(bool cleanupFails)
    {
        var primary = new InvalidOperationException("initiating failure");
        using var foreignCancellation = new CancellationTokenSource();
        foreignCancellation.Cancel();
        var readFault = new OperationCanceledException(foreignCancellation.Token);
        var disposeFault = new FormatException("disposal failure");
        ControlledReceiver? receiver = null;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LifecycleReceiverReader.RunAsync(
                token => receiver = new(token, cleanupFails ? readFault : null, cleanupFails ? disposeFault : null),
                reader =>
                {
                    Assert.False(reader.StartRead().IsCompleted);
                    throw primary;
                }));

        Assert.Same(primary, failure);
        Assert.True(receiver!.ReadSettledBeforeDisposal);
        Assert.Equal(1, receiver.Disposals);
        if (cleanupFails)
        {
            var secondary = Assert.IsType<AggregateException>(failure.Data[LifecycleReceiverReader.CleanupFaultsKey]);
            Assert.Collection(secondary.InnerExceptions,
                exception => Assert.Same(readFault, exception),
                exception => Assert.Same(disposeFault, exception));
        }
        else
            Assert.False(failure.Data.Contains(LifecycleReceiverReader.CleanupFaultsKey));
    }

    [Fact]
    public async Task DisposalFault_WithoutPrimary_IsPropagated()
    {
        var fault = new FormatException("disposal failure");
        var failure = await Assert.ThrowsAsync<FormatException>(() =>
            LifecycleReceiverReader.RunAsync(
                token => new ControlledReceiver(token, null, fault),
                reader =>
                {
                    Assert.False(reader.StartRead().IsCompleted);
                    return Task.CompletedTask;
                }));
        Assert.Same(fault, failure);
    }

    private sealed class ControlledReceiver : IAsyncEnumerator<ChatResponseUpdate>
    {
        private readonly TaskCompletionSource<bool> read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenRegistration registration;
        private readonly Exception? disposeFault;

        public ControlledReceiver(CancellationToken token, Exception? readFault, Exception? disposeFault)
        {
            this.disposeFault = disposeFault;
            this.registration = token.Register(() =>
            {
                if (readFault is not null) this.read.TrySetException(readFault);
                else this.read.TrySetCanceled(token);
            });
        }

        public ChatResponseUpdate Current => throw new NotSupportedException();
        public bool ReadSettledBeforeDisposal { get; private set; }
        public int Disposals { get; private set; }
        public ValueTask<bool> MoveNextAsync() => new(this.read.Task);

        public ValueTask DisposeAsync()
        {
            this.ReadSettledBeforeDisposal = this.read.Task.IsCompleted;
            this.Disposals++;
            this.registration.Dispose();
            return this.disposeFault is { } fault ? ValueTask.FromException(fault) : ValueTask.CompletedTask;
        }
    }
}
