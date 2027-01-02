using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed record AgentDisplayHistoryBatch(
    AgentDisplayHistorySnapshot Snapshot,
    AgentDisplayHistoryPage Page,
    long FirstSourceIndex,
    long LoadedCount);

internal sealed record AgentDisplayHistoryProgress(
    long LoadedCount = 0,
    long? TotalCount = null,
    bool ReachedEof = false,
    bool CanRetry = false,
    Exception? Failure = null);

/// <summary>
/// Owns view-only I/O, not another transcript or formatting worker. Admission and yielding
/// are supplied by the existing ordered projection owner; readiness follows its receipt.
/// </summary>
internal sealed class AgentDisplayHistoryLoad : IAsyncDisposable
{
    private IAgentDisplayHistoryStore store;
    private readonly string agentSessionId;
    private readonly Func<bool> isCurrent;
    private readonly Func<CancellationToken, Task> capacity;
    private readonly Func<AgentDisplayHistoryBatch, CancellationToken, Task> admit;
    private readonly Func<CancellationToken, Task> yield;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationToken sourceLifetime;
    private readonly object gate = new();
    private TaskCompletionSource initialDisplayReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<AgentDisplayHistoryProgress>? report;
    private AgentDisplayHistorySnapshot? originalSnapshot;
    private AgentDisplayHistoryPosition? continuation;
    private long loaded;
    private AgentDisplayHistoryProgress progress = new();
    private Task attempt;
    private Task? disposal;

    internal AgentDisplayHistoryLoad(
        IAgentDisplayHistoryStore store,
        string agentSessionId,
        Func<bool> isCurrent,
        Func<CancellationToken, Task> capacity,
        Func<AgentDisplayHistoryBatch, CancellationToken, Task> admit,
        Func<CancellationToken, Task> yield,
        Action<AgentDisplayHistoryProgress>? report = null,
        CancellationToken sourceLifetime = default)
    {
        this.store = store;
        this.agentSessionId = agentSessionId;
        this.isCurrent = isCurrent;
        this.capacity = capacity;
        this.admit = admit;
        this.yield = yield;
        this.report = report;
        this.sourceLifetime = sourceLifetime;
        this.attempt = Task.Run(this.ReadHistoryAsync);
    }

    internal Task InitialDisplayReady => this.initialDisplayReady.Task;
    internal Task HistoryHydrated => Volatile.Read(ref this.attempt);
    internal AgentDisplayHistoryProgress Progress => Volatile.Read(ref this.progress);

    internal async Task ReattachStoreAsync(IAgentDisplayHistoryStore replacement, CancellationToken retiredSource,
        CancellationToken replacementSource = default)
    {
        try { await this.HistoryHydrated.ConfigureAwait(false); }
        catch (OperationCanceledException error) when (
            error.CancellationToken == retiredSource && retiredSource.IsCancellationRequested &&
            !this.lifetime.IsCancellationRequested) { }
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposal is not null, this);
            this.store = replacement;
            this.sourceLifetime = replacementSource;
            if (this.Progress.ReachedEof) return;
            if (!this.initialDisplayReady.Task.IsCompletedSuccessfully)
                this.initialDisplayReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.attempt = Task.Run(this.ReadHistoryAsync);
        }
    }

    internal Task RetryAsync()
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposal is not null, this);
            if (!this.attempt.IsCompleted) return this.attempt;
            if (!this.Progress.CanRetry)
                throw new InvalidOperationException("History loading has no retryable read continuation.");
            if (!this.initialDisplayReady.Task.IsCompletedSuccessfully)
                this.initialDisplayReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return this.attempt = Task.Run(this.ReadHistoryAsync);
        }
    }

    private void PublishProgress(Exception? failure = null, bool canRetry = false, bool eof = false)
    {
        var current = new AgentDisplayHistoryProgress(
            this.loaded, this.originalSnapshot?.Count, eof, canRetry, failure);
        Volatile.Write(ref this.progress, current);
        this.report?.Invoke(current);
    }

    private void EnsureCurrent(CancellationToken cancellationToken)
    {
        this.lifetime.Token.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        if (!this.isCurrent()) throw new OperationCanceledException(new CancellationToken(true));
    }

    private async Task ReadHistoryAsync()
    {
        var sourceLifetime = this.sourceLifetime;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token, sourceLifetime);
        AgentDisplayHistorySnapshot? snapshot = null;
        Exception? failure = null;
        var retryable = true;
        try
        {
            this.EnsureCurrent(cancellation.Token);
            this.PublishProgress();
            snapshot = await this.store.OpenDisplayHistoryAsync(
                new() { AgentSessionId = this.agentSessionId, DisplayHistoryFence = this.originalSnapshot },
                cancellation.Token).ConfigureAwait(false);
            if (snapshot.AgentSessionId != this.agentSessionId ||
                string.IsNullOrEmpty(snapshot.SnapshotId) || snapshot.Count < 0)
                throw new InvalidDataException("Display history returned an invalid snapshot.");
            if (this.originalSnapshot is { } original && snapshot != original &&
                (this.store is not IAgentDisplayHistoryPrefixStore || snapshot.Count != original.Count ||
                    snapshot.LastPosition != original.LastPosition || snapshot.ReadTimestamp != original.ReadTimestamp))
                throw new InvalidDataException("Display history cannot resume its original immutable snapshot.");
            this.originalSnapshot ??= snapshot;
            this.PublishProgress();
            do
            {
                retryable = false;
                await this.capacity(cancellation.Token).ConfigureAwait(false);
                this.EnsureCurrent(cancellation.Token);
                retryable = true;
                var page = await this.store.ReadDisplayHistoryAsync(new()
                {
                    Snapshot = snapshot,
                    Before = this.continuation,
                }, cancellation.Token).ConfigureAwait(false);
                this.EnsureCurrent(cancellation.Token);
                ValidatePage(snapshot, page, this.continuation, this.loaded);
                var accepted = this.loaded + page.Messages.Length;
                retryable = false;
                await this.admit(new(this.originalSnapshot, page, snapshot.Count - accepted, accepted),
                    cancellation.Token).ConfigureAwait(false);
                this.EnsureCurrent(cancellation.Token);
                this.loaded = accepted;
                this.continuation = page.Continuation;
                this.initialDisplayReady.TrySetResult();
                this.PublishProgress();
                if (this.continuation is not null)
                    await this.yield(cancellation.Token).ConfigureAwait(false);
            }
            while (this.continuation is not null);
        }
        catch (OperationCanceledException exception)
        {
            if (sourceLifetime.IsCancellationRequested && !this.lifetime.IsCancellationRequested &&
                exception.CancellationToken == cancellation.Token)
            {
                var cancelled = new OperationCanceledException(exception.Message, exception, sourceLifetime);
                failure = cancelled;
                this.initialDisplayReady.TrySetCanceled(sourceLifetime);
                throw cancelled;
            }
            failure = exception;
            this.initialDisplayReady.TrySetCanceled(exception.CancellationToken);
            throw;
        }
        catch (Exception exception)
        {
            failure = exception;
            this.initialDisplayReady.TrySetException(exception);
            throw;
        }
        finally
        {
            if (snapshot is not null)
            {
                try
                {
                    await this.store.ReleaseDisplayHistoryAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupFailure) when (failure is not null)
                {
                    this.PublishProgress(new AggregateException(failure, cleanupFailure));
                    throw new AggregateException(failure, cleanupFailure);
                }
            }
            this.PublishProgress(failure,
                canRetry: failure is not null && failure is not OperationCanceledException && retryable,
                eof: failure is null);
        }
    }

    internal static void ValidatePage(AgentDisplayHistorySnapshot snapshot, AgentDisplayHistoryPage page,
        AgentDisplayHistoryPosition? before, long loaded)
    {
        if (page.Messages.LongLength > snapshot.Count - loaded ||
            page.Messages.Length == 0 && loaded != snapshot.Count ||
            (page.Continuation is null) != (loaded + page.Messages.Length == snapshot.Count) ||
            page.Continuation is not null &&
                (page.Messages.Length == 0 || page.Continuation != page.Messages[0].Position))
            throw new InvalidDataException("Display history continuation made no valid progress.");
        AgentDisplayHistoryPosition? previous = null;
        foreach (var row in page.Messages)
        {
            if (string.IsNullOrEmpty(row.Position.Occurrence) ||
                previous is not null && Compare(previous, row.Position) >= 0 ||
                before is not null && Compare(row.Position, before) >= 0)
                throw new InvalidDataException("Display history page did not preserve occurrence order.");
            previous = row.Position;
        }
    }

    private static int Compare(AgentDisplayHistoryPosition first, AgentDisplayHistoryPosition second)
    {
        var sequence = first.Sequence.CompareTo(second.Sequence);
        return sequence != 0 ? sequence : StringComparer.Ordinal.Compare(first.Occurrence, second.Occurrence);
    }

    public ValueTask DisposeAsync()
    {
        lock (this.gate)
        {
            if (this.disposal is not null) return new(this.disposal);
            return new(this.disposal = this.DrainAsync());
        }
    }

    private async Task DrainAsync()
    {
        try
        {
            await Task.WhenAll(this.lifetime.CancelAsync(), this.HistoryHydrated).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested) { }
        finally
        {
            this.lifetime.Dispose();
        }
    }
}
