using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm;

internal sealed class AgentChatDisplayHistorySource(AgentDisplayHistoryPublisher publisher,
    Task<(string? SessionId, Exception? Failure)> session) : IAgentDisplayHistorySource, IAsyncDisposable
{
    private readonly object gate = new();
    private readonly HashSet<Lease> leases = [];
    private readonly CancellationTokenSource lifetime = new();
    private Task? disposal;
    private bool retired;
    private int requests;
    private TaskCompletionSource? requestsDrained;

    public async ValueTask<IAgentDisplayHistorySubscription> SubscribeAsync(
        Func<AgentDisplayHistoryCommit, CancellationToken, Task> acceptLive,
        CancellationToken cancellationToken = default)
    {
        CancellationTokenSource cancellation;
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.retired, this);
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.lifetime.Token);
            this.requests++;
        }
        using var requestCancellation = cancellation;
        try
        {
            var resolved = await session.WaitAsync(cancellation.Token).ConfigureAwait(false);
            if (resolved.Failure is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            var subscription = await publisher.SubscribeAsync(resolved.SessionId!, acceptLive, cancellation.Token).ConfigureAwait(false);
            var lease = new Lease(this, subscription);
            lock (this.gate)
            {
                if (!this.retired && !cancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    this.leases.Add(lease);
                    return lease;
                }
            }
            await lease.DisposeAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException("The admitted display acquisition was retired.", cancellation.Token);
        }
        finally
        {
            lock (this.gate)
                if (--this.requests == 0) this.requestsDrained?.TrySetResult();
        }
    }

    private sealed class Lease(AgentChatDisplayHistorySource owner,
        IAgentDisplayHistorySubscription inner) : IAgentDisplayHistorySubscription
    {
        private readonly object gate = new();
        private Task? disposal;
        public AgentDisplayHistorySnapshot Snapshot => inner.Snapshot;
        public IAgentDisplayHistoryStore Store => inner.Store;
        public Task<Exception> Failure => inner.Failure;
        public ValueTask CompleteSnapshotAsync() => inner.CompleteSnapshotAsync();
        public ValueTask DisposeAsync()
        {
            lock (this.gate) return new(this.disposal ??= this.DrainAsync());
        }
        private async Task DrainAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            lock (owner.gate) owner.leases.Remove(this);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (this.gate)
        {
            this.retired = true;
            return new(this.disposal ??= this.DrainAsync());
        }
    }

    private async Task DrainAsync()
    {
        Exception? failure = null;
        try { await this.lifetime.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        Task pending;
        lock (this.gate) pending = this.requests == 0 ? Task.CompletedTask
            : (this.requestsDrained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        await pending.ConfigureAwait(false);
        Lease[] subscriptions;
        lock (this.gate) subscriptions = this.leases.ToArray();
        try
        {
            await Task.WhenAll(subscriptions.Select(async lease => await lease.DisposeAsync())).ConfigureAwait(false);
        }
        catch (Exception cleanupFailure) when (failure is not null)
        {
            throw new AggregateException(failure, cleanupFailure);
        }
        finally
        {
            this.lifetime.Dispose();
        }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
