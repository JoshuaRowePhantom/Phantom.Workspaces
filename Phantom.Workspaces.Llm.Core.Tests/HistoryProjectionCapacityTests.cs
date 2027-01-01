namespace Phantom.Workspaces.Llm.Tests;

public sealed class HistoryProjectionCapacityTests
{
    [Fact]
    public async Task Capture_ExcludedIngressObserver_DoesNotReleaseOtherConsumersOrInvokeItself()
    {
        var capacity = new AgentChatHistoryProjectionCapacity();
        var ingress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downstream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Func<Task> ingressObserver = () => { calls++; return ingress.Task; };
        using var first = capacity.RegisterProjectionCapacity(ingressObserver);
        using var second = capacity.RegisterProjectionCapacity(() => downstream.Task);
        var draining = capacity.WaitForProjectionCapacityAsync(ingressObserver);
        Assert.False(draining.IsCompleted);
        Assert.Equal(0, calls);
        downstream.TrySetResult();
        await draining;
        var ordinary = capacity.WaitForProjectionCapacityAsync();
        Assert.False(ordinary.IsCompleted);
        Assert.Equal(1, calls);
        ingress.TrySetResult();
        await ordinary;
    }

    [Fact]
    public async Task Capture_ExcludedIngressObserver_PreservesDownstreamFailure()
    {
        var capacity = new AgentChatHistoryProjectionCapacity();
        Func<Task> ingress = () => throw new InvalidOperationException("The drained ingress must not be invoked.");
        var failure = new InvalidDataException("synthetic actual downstream failure");
        using var first = capacity.RegisterProjectionCapacity(ingress);
        using var second = capacity.RegisterProjectionCapacity(() => Task.FromException(failure));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(() =>
            capacity.WaitForProjectionCapacityAsync(ingress)));
    }

    [Fact]
    public async Task Capture_UnregistrationDuringCapture_PreservesTheCapturedBarrier()
    {
        var capacity = new AgentChatHistoryProjectionCapacity();
        IDisposable? second = null;
        var calls = 0;
        using var first = capacity.RegisterProjectionCapacity(() =>
        {
            second!.Dispose();
            return Task.CompletedTask;
        });
        using (second = capacity.RegisterProjectionCapacity(() =>
        {
            calls++;
            return Task.CompletedTask;
        }))
        {
            await capacity.WaitForProjectionCapacityAsync();
            Assert.Equal(1, calls);
            await capacity.WaitForProjectionCapacityAsync();
            Assert.Equal(1, calls);
        }
    }

    [Fact]
    public async Task Capture_FailedProjection_PropagatesItsFailure()
    {
        var capacity = new AgentChatHistoryProjectionCapacity();
        using var subscription = capacity.RegisterProjectionCapacity(() =>
            Task.FromException(new InvalidOperationException("projection failed")));
        await Assert.ThrowsAsync<InvalidOperationException>(capacity.WaitForProjectionCapacityAsync);
    }

    [Fact]
    public void Registration_NullObserver_IsRejectedImmediately()
    {
        var capacity = new AgentChatHistoryProjectionCapacity();
        Assert.Throws<ArgumentNullException>(() => capacity.RegisterProjectionCapacity(null!));
    }

    [Fact]
    public async Task Capture_ConcurrentRegistrationAndDisposal_DoNotHoldObserverGate()
    {
        var capacity = new AgentChatHistoryProjectionCapacity();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var first = capacity.RegisterProjectionCapacity(async () =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        var captured = Task.Run(capacity.WaitForProjectionCapacityAsync);
        await entered.Task;
        var secondCalls = 0;
        await Task.Run(() =>
        {
            first.Dispose();
            using var second = capacity.RegisterProjectionCapacity(() =>
            {
                secondCalls++;
                return Task.CompletedTask;
            });
            Assert.True(capacity.WaitForProjectionCapacityAsync().IsCompletedSuccessfully);
        });
        Assert.False(captured.IsCompleted);
        release.TrySetResult();
        await captured;
        Assert.Equal(1, secondCalls);
    }
}
