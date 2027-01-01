using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class LifecycleReceiverReaderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingRead_JoinsBeforeDispose_PreservesExactPrimaryAndSecondaryFaults(bool faults)
    {
        var primary = new InvalidOperationException("initiating assertion");
        var readFailure = new FormatException("genuine read failure");
        var disposeFailure = new ArgumentException("genuine disposal failure");
        ControlledEnumerator? enumerator = null;
        var observed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LifecycleReceiverReader.RunAsync(
                token => enumerator = new ControlledEnumerator(
                    token,
                    faults ? readFailure : null,
                    faults ? disposeFailure : null),
                reader =>
                {
                    Assert.False(reader.StartRead().IsCompleted);
                    return ThrowPrimaryAsync(primary);
                }));
        Assert.Same(primary, observed);
        Assert.Contains(nameof(ThrowPrimaryAsync), observed.StackTrace);
        Assert.True(enumerator!.ReadSettledBeforeDispose);
        Assert.Equal(1, enumerator.MoveNextCount);
        Assert.Equal(1, enumerator.DisposeCount);
        if (faults)
        {
            var secondary = Assert.IsType<AggregateException>(observed.Data[LifecycleReceiverReader.CleanupFaultsKey]);
            Assert.Collection(secondary.InnerExceptions,
                exception => Assert.Same(readFailure, exception),
                exception => Assert.Same(disposeFailure, exception));
        }
        else Assert.False(observed.Data.Contains(LifecycleReceiverReader.CleanupFaultsKey));
    }

    [Fact]
    public async Task UnexpectedReadOrDisposeFailure_WithoutPrimary_RemainsFailure()
    {
        var failure = new FormatException("unexpected disposal");
        var observed = await Assert.ThrowsAsync<FormatException>(() =>
            LifecycleReceiverReader.RunAsync(
                token => new ControlledEnumerator(token, null, failure),
                reader =>
                {
                    Assert.False(reader.StartRead().IsCompleted);
                    return Task.CompletedTask;
                }));
        Assert.Same(failure, observed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonOwnedCancellation_IsNeverSuppressed(bool withPrimary)
    {
        using var foreign = new CancellationTokenSource();
        foreign.Cancel();
        var failure = new OperationCanceledException(foreign.Token);
        var primary = new FormatException("primary before foreign cancellation");
        ControlledEnumerator? enumerator = null;
        var observed = await Record.ExceptionAsync(() => LifecycleReceiverReader.RunAsync(
            token => enumerator = new ControlledEnumerator(token, failure, null),
            reader =>
            {
                Assert.False(reader.StartRead().IsCompleted);
                return withPrimary ? ThrowPrimaryAsync(primary) : Task.CompletedTask;
            }));
        if (withPrimary)
        {
            Assert.Same(primary, observed);
            var secondary = Assert.IsType<AggregateException>(primary.Data[LifecycleReceiverReader.CleanupFaultsKey]);
            Assert.Same(failure, Assert.Single(secondary.InnerExceptions));
        }
        else Assert.Same(failure, observed);
        Assert.Equal(foreign.Token, failure.CancellationToken);
        Assert.True(enumerator!.ReadSettledBeforeDispose);
        Assert.Equal(1, enumerator.MoveNextCount);
        Assert.Equal(1, enumerator.DisposeCount);
    }

    private static async Task ThrowPrimaryAsync(Exception primary)
    {
        await Task.CompletedTask;
        throw primary;
    }

    private sealed class ControlledEnumerator : IAsyncEnumerator<ChatResponseUpdate>
    {
        private readonly TaskCompletionSource<bool> read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenRegistration registration;
        private readonly Exception? disposeFailure;
        public ControlledEnumerator(CancellationToken token, Exception? readFailure, Exception? disposeFailure)
        {
            this.disposeFailure = disposeFailure;
            this.registration = token.Register(() =>
            {
                if (readFailure is not null) this.read.TrySetException(readFailure);
                else this.read.TrySetCanceled(token);
            });
        }
        public ChatResponseUpdate Current => throw new InvalidOperationException();
        public int MoveNextCount { get; private set; }
        public int DisposeCount { get; private set; }
        public bool ReadSettledBeforeDispose { get; private set; }
        public ValueTask<bool> MoveNextAsync()
        {
            this.MoveNextCount++;
            return new(this.read.Task);
        }
        public ValueTask DisposeAsync()
        {
            this.DisposeCount++;
            this.ReadSettledBeforeDispose = this.read.Task.IsCompleted;
            this.registration.Dispose();
            return this.disposeFailure is { } failure ? ValueTask.FromException(failure) : ValueTask.CompletedTask;
        }
    }
}
