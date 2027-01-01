using System.Text.Json;
using System.Threading.Channels;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.AgentSessions;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

public sealed partial class DataAccessAgentSessionRuntimeHostFactoryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnershipLease_AcquisitionPersistenceFailure_PreservesOriginalExceptionAndDoesNotStartRuntime(
        bool cancellation)
    {
        await using var environment = new RestartEnvironment();
        Exception failure = cancellation
            ? new OperationCanceledException("Acquisition cancelled.")
            : new IOException("Durable acquisition acknowledgement failed.");
        environment.AfterUpdateAsync = update =>
            update.UpdateMetadata.Comment.Text == "Acquire agent session runtime lease"
                ? Task.FromException(failure) : Task.CompletedTask;
        var intent = new AgentSessionRuntimeContextFactory(null).Create(Entity().Data!.Value).Intent;

        var observed = await Record.ExceptionAsync(() =>
            environment.RuntimeFactory.StartAsync(intent, TestContext.Current.CancellationToken));

        Assert.Same(failure, observed);
        Assert.Empty(environment.Table.RunningSessions);
        Assert.Null(await environment.Registry.TryGetAsync("session", 3, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(6, 14)]
    [InlineData(14, -14)]
    public async Task OwnershipLease_DelayedSuccessfulRenewal_FencesRuntimeAndDisposesChannelBeforeDurableExpiry(
        int querySeconds, int callerClockSkewYears)
    {
        var time = new RestartTestTimeProvider();
        var callerTime = new LeaseCallerTimeProvider(time)
        {
            WallClockOffset = TimeSpan.FromDays(365 * callerClockSkewYears),
        };
        await using var environment = new RestartEnvironment(timeProvider: time, runtimeTimeProvider: callerTime);
        await using var viewer = await environment.AcquireAsync();
        var runtime = (await environment.Registry.TryGetAsync(
            "session", 3, TestContext.Current.CancellationToken))!;
        await using var channel = new LeaseDisposalChannel();
        await using var attachment = runtime.Attach(new()
        {
            AttachmentToken = "lease-latency",
            Channel = channel,
        });
        var originalTime = time.GetUtcNow();
        Assert.Equal(originalTime.AddSeconds(30), DurableExpiry(environment));
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryCaptured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returnQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Terminated += (_, _) => terminated.TrySetResult();
        environment.AfterQueryAsync = async _ =>
        {
            environment.AfterQueryAsync = null;
            queryCaptured.TrySetResult();
            await returnQuery.Task;
        };
        environment.AfterUpdateAsync = async update =>
        {
            if (update.UpdateMetadata.Comment.Text == "Renew agent session runtime lease")
            {
                committed.TrySetResult();
                await acknowledge.Task;
            }
        };
        try
        {
            time.Advance(TimeSpan.FromSeconds(10));
            await queryCaptured.Task.WaitAsync(TestContext.Current.CancellationToken);
            time.Advance(TimeSpan.FromSeconds(querySeconds));
            returnQuery.SetResult();
            await committed.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(originalTime.AddSeconds(40), DurableExpiry(environment));
            time.Advance(TimeSpan.FromSeconds(14 - querySeconds));
            // Only the caller wall clock changes; authoritative time and monotonic
            // elapsed time remain independent of it.
            if (callerClockSkewYears != 0)
                callerTime.WallClockOffset = -callerTime.WallClockOffset;
            environment.BeforeQueryAsync = () => releaseQuery.Task;
            var deadline = ObserveOwnershipDeadline(time);
            acknowledge.SetResult();
            Assert.Equal(TimeSpan.FromSeconds(11),
                await deadline.WaitAsync(TestContext.Current.CancellationToken));
            Assert.False(runtime.IsFenced);
            time.Advance(TimeSpan.FromSeconds(11));

            await channel.Disposing.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(runtime.IsFenced);
            Assert.False(channel.Disposed.Task.IsCompleted);
            Assert.Equal(originalTime.AddSeconds(40), DurableExpiry(environment));
            Assert.Equal(originalTime.AddSeconds(35), time.GetUtcNow());
            channel.AllowDisposal.TrySetResult();
            releaseQuery.TrySetResult();
            await channel.Disposed.Task.WaitAsync(TestContext.Current.CancellationToken);
            // The held DAL query ignores cancellation. Fencing is successful,
            // but its uncertain persistence must not be reported as a clean stop.
            var failure = await Assert.ThrowsAsync<AggregateException>(() => runtime.DisposeAsync().AsTask());
            Assert.Contains(failure.Flatten().InnerExceptions, error => error is TimeoutException);
            Assert.False(terminated.Task.IsCompleted);
            Assert.False(runtime.HasTerminated);
            Assert.Empty(environment.Table.RunningSessions);
        }
        finally
        {
            time.TimerScheduled = null;
            acknowledge.TrySetResult();
            returnQuery.TrySetResult();
            releaseQuery.TrySetResult();
            channel.AllowDisposal.TrySetResult();
        }
    }

    [Theory]
    [InlineData(11)]
    [InlineData(16)]
    [InlineData(17)]
    public async Task OwnershipLease_AcquisitionAcknowledgedAtOrBeyondFence_RejectsStartupWithoutPublishingRuntime(
        int querySeconds)
    {
        var time = new RestartTestTimeProvider();
        await using var environment = new RestartEnvironment(timeProvider: time);
        var originalTime = time.GetUtcNow();
        DateTimeOffset? acquiredExpiry = null;
        environment.AfterQueryAsync = _ =>
        {
            environment.AfterQueryAsync = null;
            time.Advance(TimeSpan.FromSeconds(querySeconds));
            return Task.CompletedTask;
        };
        environment.AfterUpdateAsync = update =>
        {
            if (update.UpdateMetadata.Comment.Text == "Acquire agent session runtime lease")
            {
                acquiredExpiry = DurableExpiry(environment);
                time.Advance(TimeSpan.FromSeconds(14));
            }
            return Task.CompletedTask;
        };
        var intent = new AgentSessionRuntimeContextFactory(null).Create(Entity().Data!.Value).Intent;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            environment.RuntimeFactory.StartAsync(intent, TestContext.Current.CancellationToken));

        Assert.Equal(originalTime.AddSeconds(30), acquiredExpiry);
        Assert.Empty(environment.Table.RunningSessions);
        Assert.Null(await environment.Registry.TryGetAsync("session", 3, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(10, 0)]
    [InlineData(0, 10)]
    [InlineData(6, 8)]
    public async Task OwnershipLease_DelayedAcquisition_DeductsQueryAndAcknowledgementLatency(
        int querySeconds, int acknowledgementSeconds)
    {
        var time = new RestartTestTimeProvider();
        await using var environment = new RestartEnvironment(timeProvider: time);
        var originalTime = time.GetUtcNow();
        var releaseQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<TimeSpan>? deadline = null;
        environment.AfterQueryAsync = _ =>
        {
            environment.AfterQueryAsync = null;
            time.Advance(TimeSpan.FromSeconds(querySeconds));
            return Task.CompletedTask;
        };
        environment.AfterUpdateAsync = update =>
        {
            if (update.UpdateMetadata.Comment.Text == "Acquire agent session runtime lease")
            {
                time.Advance(TimeSpan.FromSeconds(acknowledgementSeconds));
                environment.BeforeQueryAsync = () => releaseQuery.Task;
                deadline = ObserveOwnershipDeadline(time);
            }
            return Task.CompletedTask;
        };
        // Use the real factory directly: no separate intent load should consume
        // the acquisition query delay.
        var intent = new AgentSessionRuntimeContextFactory(null).Create(Entity().Data!.Value).Intent;
        var runtime = await environment.RuntimeFactory.StartAsync(
            intent, TestContext.Current.CancellationToken);
        Assert.Equal(originalTime.AddSeconds(30), DurableExpiry(environment));
        try
        {
            Assert.NotNull(deadline);
            Assert.Equal(TimeSpan.FromSeconds(25 - querySeconds - acknowledgementSeconds),
                await deadline.WaitAsync(TestContext.Current.CancellationToken));
            var failure = await Assert.ThrowsAsync<AggregateException>(() => runtime.DisposeAsync().AsTask());
            Assert.Contains(failure.Flatten().InnerExceptions, error => error is TimeoutException);
            Assert.True(runtime.IsFenced);
            Assert.Empty(environment.Table.RunningSessions);
        }
        finally
        {
            time.TimerScheduled = null;
            releaseQuery.TrySetResult();
        }
    }

    private static DateTimeOffset DurableExpiry(RestartEnvironment environment)
        => environment.Persisted.Data!.Value.GetProperty("runtime-lease-expiry").GetDateTimeOffset();

    private static Task<TimeSpan> ObserveOwnershipDeadline(RestartTestTimeProvider time)
    {
        var scheduled = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        time.TimerScheduled = delay =>
        {
            // The first timer bounds the DAL query acknowledgement; the second
            // bounds the ownership renewal against the confirmed lease.
            if (Interlocked.Increment(ref count) == 2)
                scheduled.TrySetResult(delay);
        };
        return scheduled.Task;
    }

    private sealed class LeaseCallerTimeProvider(TimeProvider clock) : TimeProvider
    {
        internal TimeSpan WallClockOffset { get; set; }
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow() + this.WallClockOffset;
        public override long GetTimestamp() => clock.GetTimestamp();
        public override long TimestampFrequency => clock.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => clock.CreateTimer(callback, state, dueTime, period);
    }

    private sealed class LeaseDisposalChannel : IMessageChannel
    {
        private readonly Channel<JsonElement> incoming = Channel.CreateUnbounded<JsonElement>();
        private readonly Channel<JsonElement> outgoing = Channel.CreateUnbounded<JsonElement>();
        internal TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AllowDisposal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ChannelReader<JsonElement> Reader => this.incoming.Reader;
        public ChannelWriter<JsonElement> Writer => this.outgoing.Writer;
        public async ValueTask DisposeAsync()
        {
            this.Disposing.TrySetResult();
            await this.AllowDisposal.Task;
            this.incoming.Writer.TryComplete();
            this.outgoing.Writer.TryComplete();
            this.Disposed.TrySetResult();
        }

    }
}
