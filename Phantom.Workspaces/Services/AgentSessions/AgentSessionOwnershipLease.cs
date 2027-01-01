using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Phantom.Workspaces.Services.AgentSessions;

internal readonly record struct AgentSessionOwnershipLeasePeriod(
    DateTimeOffset AuthoritativeTime,
    DateTimeOffset Expiry,
    long RequestTimestamp)
{
    // The server samples time after this local monotonic anchor. Charging the
    // whole request conservatively includes both transport legs and the CAS ACK,
    // without comparing wall clocks belonging to different machines.
    internal TimeSpan Remaining(TimeProvider timeProvider)
        => this.Expiry - this.AuthoritativeTime
            - timeProvider.GetElapsedTime(this.RequestTimestamp);
}

internal sealed class AgentSessionOwnershipLease : IAsyncDisposable
{
    private static readonly TimeSpan RenewalInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SafetyMargin = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan AcknowledgementTimeout = TimeSpan.FromSeconds(15);
    private readonly TimeProvider timeProvider;
    private readonly Func<CancellationToken, ValueTask<AgentSessionOwnershipLeasePeriod?>> renewAsync;
    private readonly Func<CancellationToken, ValueTask> fenceAsync;
    private readonly Func<CancellationToken, ValueTask> releaseAsync;
    private readonly ILogger logger;
    private readonly string diagnosticAttempt = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource cancellation = new();
    private readonly object gate = new();
    private Task? runTask;
    private Task? quiesceTask;
    private AgentSessionOwnershipLeasePeriod confirmedPeriod;
    private int fencing;
    private int released;

    internal AgentSessionOwnershipLease(
        TimeProvider timeProvider,
        Func<CancellationToken, ValueTask<AgentSessionOwnershipLeasePeriod?>> renewAsync,
        Func<CancellationToken, ValueTask> fenceAsync,
        Func<CancellationToken, ValueTask> releaseAsync,
        ILogger? logger = null)
    {
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        this.renewAsync = renewAsync ?? throw new ArgumentNullException(nameof(renewAsync));
        this.fenceAsync = fenceAsync ?? throw new ArgumentNullException(nameof(fenceAsync));
        this.releaseAsync = releaseAsync ?? throw new ArgumentNullException(nameof(releaseAsync));
        this.logger = logger ?? NullLogger.Instance;
    }

    internal void Start(AgentSessionOwnershipLeasePeriod period)
    {
        var remaining = period.Expiry - period.AuthoritativeTime;
        if (remaining <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(period));
        if (this.runTask is not null)
            throw new InvalidOperationException("Ownership renewal already started.");
        this.confirmedPeriod = period;
        this.Report("started");
        this.runTask = this.RunAsync(this.cancellation.Token);
    }

    internal async ValueTask ReleaseAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref this.released, 1) != 0) return;
        await this.QuiesceAsync().ConfigureAwait(false);
        await this.releaseAsync(ct).ConfigureAwait(false);
    }

    internal ValueTask QuiesceAsync()
    {
        lock (this.gate)
            return new ValueTask(this.quiesceTask ??= this.QuiesceCoreAsync());
    }

    public async ValueTask DisposeAsync()
    {
        await this.QuiesceAsync().ConfigureAwait(false);
        this.cancellation.Dispose();
    }

    private async Task QuiesceCoreAsync()
    {
        this.cancellation.Cancel();
        if (Volatile.Read(ref this.fencing) != 0)
            return;
        var running = this.runTask;
        if (running is not null)
        {
            try { await running.ConfigureAwait(false); }
            catch (OperationCanceledException) when (this.cancellation.IsCancellationRequested) { }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var interval = RenewalInterval;
        while (!ct.IsCancellationRequested)
        {
            var untilSafetyDeadline = this.confirmedPeriod.Remaining(this.timeProvider) - SafetyMargin;
            if (untilSafetyDeadline <= TimeSpan.Zero)
            {
                await this.FenceAsync(ct).ConfigureAwait(false);
                return;
            }

            // A confirmed ACK may already have consumed much of its authority.
            // Reserve the existing persistence budget BEFORE the old safety fence.
            // Unconfirmed attempts retain bounded retry spacing rather than spinning.
            var maximumDelay = untilSafetyDeadline
                - (interval == RenewalInterval ? AcknowledgementTimeout : TimeSpan.Zero);
            var delay = maximumDelay <= TimeSpan.Zero ? TimeSpan.Zero
                : interval < maximumDelay ? interval : maximumDelay;
            await this.DelayAsync(delay, ct).ConfigureAwait(false);
            if (this.confirmedPeriod.Remaining(this.timeProvider) <= SafetyMargin)
            {
                await this.FenceAsync(ct).ConfigureAwait(false);
                return;
            }

            AgentSessionOwnershipLeasePeriod? renewed = null;
            this.Report("renewal-started");
            using var renewalCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var deadlineCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var renewal = this.renewAsync(renewalCancellation.Token).AsTask();
            var remainingToDeadline = this.confirmedPeriod.Remaining(this.timeProvider) - SafetyMargin;
            var deadline = this.DelayAsync(
                remainingToDeadline > TimeSpan.Zero ? remainingToDeadline : TimeSpan.Zero,
                deadlineCancellation.Token);
            try
            {
                if (await Task.WhenAny(renewal, deadline).ConfigureAwait(false) != renewal)
                {
                    this.Report("renewal-deadline");
                    renewalCancellation.Cancel();
                    if (!ct.IsCancellationRequested)
                        await this.FenceAsync(ct).ConfigureAwait(false);
                    try { await renewal.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (renewalCancellation.IsCancellationRequested) { }
                    catch (Exception error) { this.Report("renewal-failed", error); }
                    ct.ThrowIfCancellationRequested();
                    return;
                }
                deadlineCancellation.Cancel();
                renewed = await renewal.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            finally
            {
                deadlineCancellation.Cancel();
                try { await deadline.ConfigureAwait(false); }
                catch (OperationCanceledException) when (deadlineCancellation.IsCancellationRequested) { }
            }

            // A successful ACK must not revive an owner that has already crossed
            // its old fence, nor publish a new lease whose safe interval elapsed.
            if (this.confirmedPeriod.Remaining(this.timeProvider) <= SafetyMargin
                || renewed is { } unsafePeriod && unsafePeriod.Remaining(this.timeProvider) <= SafetyMargin)
            {
                await this.FenceAsync(ct).ConfigureAwait(false);
                return;
            }
            if (renewed is { } period && period.Expiry > period.AuthoritativeTime)
            {
                this.confirmedPeriod = period;
                interval = RenewalInterval;
                this.Report("renewal-confirmed");
                continue;
            }
            this.Report("renewal-unconfirmed");
            interval = RetryInterval;
        }
    }

    private async Task FenceAsync(CancellationToken ct)
    {
        this.Report("fencing");
        Volatile.Write(ref this.fencing, 1);
        await this.fenceAsync(ct).ConfigureAwait(false);
    }

    private Task DelayAsync(TimeSpan dueTime, CancellationToken ct)
        => Task.Delay(dueTime, this.timeProvider, ct);

    private void Report(string outcome, Exception? error = null)
        => this.logger.LogInformation(
            "Runtime ownership; attempt {Attempt}; outcome {Outcome}; remaining-ms {Remaining}; exception-type {ExceptionType}.",
            this.diagnosticAttempt, outcome,
            this.confirmedPeriod.Remaining(this.timeProvider).TotalMilliseconds,
            error?.GetType().Name ?? "none");
}
