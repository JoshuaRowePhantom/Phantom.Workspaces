using Microsoft.Extensions.Time.Testing;
using Phantom.Workspaces.Services.AgentSessions;

namespace Phantom.Workspaces.Tests;

public sealed class AgentSessionOwnershipLeaseTests
{
    [Theory]
    [InlineData(0, 10)]
    [InlineData(9, 1)]
    [InlineData(10, 0)]
    [InlineData(14, 0)]
    public async Task OwnershipLease_ConsumedAcknowledgement_ReservesRenewalBudget(int consumed, int delay)
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-09-09T00:00:00Z"));
        var start = time.GetUtcNow();
        var anchor = time.GetTimestamp();
        var renewal = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        time.Advance(TimeSpan.FromSeconds(consumed));
        await using var lease = new AgentSessionOwnershipLease(
            time,
            async ct =>
            {
                renewal.TrySetResult(time.GetUtcNow());
                return await new TaskCompletionSource<AgentSessionOwnershipLeasePeriod?>().Task.WaitAsync(ct);
            },
            _ => ValueTask.CompletedTask,
            _ => ValueTask.CompletedTask);
        lease.Start(new(start, start.AddSeconds(30), anchor));

        time.Advance(TimeSpan.FromSeconds(delay));

        Assert.Equal(start.AddSeconds(consumed + delay),
            await renewal.Task.WaitAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(15)]
    [InlineData(20)]
    [InlineData(31)]
    public async Task OwnershipLease_SuccessfulAcknowledgementAfterOldFence_DoesNotReviveOwner(int acknowledgementSeconds)
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2040-01-01T00:00:00Z"));
        var authoritativeTime = DateTimeOffset.Parse("2026-09-09T00:00:00Z");
        var fenced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        await using var lease = new AgentSessionOwnershipLease(
            time,
            _ =>
            {
                attempts++;
                var anchor = time.GetTimestamp();
                time.Advance(TimeSpan.FromSeconds(acknowledgementSeconds));
                return ValueTask.FromResult<AgentSessionOwnershipLeasePeriod?>(
                    new(authoritativeTime.AddSeconds(10), authoritativeTime.AddSeconds(40), anchor));
            },
            _ => { fenced.TrySetResult(); return ValueTask.CompletedTask; },
            _ => ValueTask.CompletedTask);
        lease.Start(new(authoritativeTime, authoritativeTime.AddSeconds(30), time.GetTimestamp()));

        time.Advance(TimeSpan.FromSeconds(10));
        await fenced.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task OwnershipLease_RenewalEveryTenSeconds_ExtendsThirtySecondExpiry()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-09-09T00:00:00Z"));
        var renewed = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lease = new AgentSessionOwnershipLease(
            time,
            _ =>
            {
                var expiry = time.GetUtcNow() + TimeSpan.FromSeconds(30);
                renewed.TrySetResult(expiry);
                return ValueTask.FromResult<AgentSessionOwnershipLeasePeriod?>(
                    new(time.GetUtcNow(), expiry, time.GetTimestamp()));
            },
            _ => ValueTask.CompletedTask,
            _ => ValueTask.CompletedTask);
        lease.Start(new(time.GetUtcNow(), time.GetUtcNow() + TimeSpan.FromSeconds(30), time.GetTimestamp()));

        time.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(time.GetUtcNow() + TimeSpan.FromSeconds(30), await renewed.Task);
    }

    [Fact]
    public async Task OwnershipLease_RenewalUncertain_FencesBeforeSafetyDeadline()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-09-09T00:00:00Z"));
        var fenced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lease = new AgentSessionOwnershipLease(
            time,
            _ => ValueTask.FromResult<AgentSessionOwnershipLeasePeriod?>(null),
            _ => { fenced.TrySetResult(); return ValueTask.CompletedTask; },
            _ => ValueTask.CompletedTask);
        lease.Start(new(time.GetUtcNow(), time.GetUtcNow() + TimeSpan.FromSeconds(14), time.GetTimestamp()));

        time.Advance(TimeSpan.FromSeconds(10));

        await fenced.Task.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task OwnershipLease_RenewalBlockedAtSafetyDeadline_FencesDeterministically()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-09-09T00:00:00Z"));
        var renewalStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var neverRenewed = new TaskCompletionSource<AgentSessionOwnershipLeasePeriod?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var fenced = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lease = new AgentSessionOwnershipLease(
            time,
            async ct =>
            {
                renewalStarted.SetResult();
                return await neverRenewed.Task.WaitAsync(ct);
            },
            _ =>
            {
                fenced.SetResult();
                return ValueTask.CompletedTask;
            },
            _ => ValueTask.CompletedTask);
        lease.Start(new(time.GetUtcNow(), time.GetUtcNow() + TimeSpan.FromSeconds(16), time.GetTimestamp()));

        time.Advance(TimeSpan.FromSeconds(10));
        await renewalStarted.Task;
        time.Advance(TimeSpan.FromSeconds(1));

        await fenced.Task.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task OwnershipLease_QuiesceAsync_CancelsAndAwaitsInFlightRenewal()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-09-09T00:00:00Z"));
        var renewalStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var renewalExited = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var released = false;
        await using var lease = new AgentSessionOwnershipLease(
            time,
            async ct =>
            {
                renewalStarted.SetResult();
                try
                {
                    await Task.CompletedTask.WaitAsync(ct);
                    await new TaskCompletionSource().Task.WaitAsync(ct);
                    return null;
                }
                finally
                {
                    renewalExited.SetResult();
                }
            },
            _ => ValueTask.CompletedTask,
            _ =>
            {
                released = true;
                return ValueTask.CompletedTask;
            });
        lease.Start(new(time.GetUtcNow(), time.GetUtcNow() + TimeSpan.FromSeconds(30), time.GetTimestamp()));
        time.Advance(TimeSpan.FromSeconds(10));
        await renewalStarted.Task;

        await lease.QuiesceAsync();

        Assert.True(renewalExited.Task.IsCompleted);
        Assert.False(released);
    }
}
