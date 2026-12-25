using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm;

/// <summary>
/// Serializes a runtime's persistence commits and display snapshot acquisition. Tail admission
/// acknowledges presentation work, never changes whether the preceding store write succeeded.
/// </summary>
internal sealed class AgentDisplayHistoryPublisher : IAgentPersistenceStore,
    IAgentDisplayHistoryStore, IAgentDisplayHistoryWriter, IAsyncDisposable
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        IAgentPersistenceStore, AgentDisplayHistoryPublisher> Publishers = new();
    private readonly IAgentPersistenceStore inner;
    private readonly IAgentDisplayHistoryStore display;
    private readonly IAgentDisplayHistoryWriter writer;
    private readonly Dictionary<string, WriterGate> writers = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private readonly HashSet<Subscription> subscriptions = [];
    private bool disposed;

    internal AgentDisplayHistoryPublisher(IAgentPersistenceStore inner)
    {
        this.inner = inner;
        this.display = (IAgentDisplayHistoryStore)inner;
        this.writer = (IAgentDisplayHistoryWriter)inner;
    }

    internal static AgentDisplayHistoryPublisher For(IAgentPersistenceStore store)
        => store as AgentDisplayHistoryPublisher ?? Publishers.GetValue(store, static inner => new(inner));

    private sealed class WriterGate
    {
        internal readonly SemaphoreSlim Semaphore = new(1);
        internal int References;
    }

    private sealed class WriterTurn(AgentDisplayHistoryPublisher owner, string sessionId,
        WriterGate writer) : IDisposable
    {
        private AgentDisplayHistoryPublisher? current = owner;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.current, null) is not { } publisher) return;
            writer.Semaphore.Release();
            publisher.ReleaseWriter(sessionId, writer);
        }
    }

    private async ValueTask<WriterTurn> AcquireWriterAsync(string sessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        WriterGate writer;
        lock (this.gate)
        {
            if (!this.writers.TryGetValue(sessionId, out writer!))
                this.writers.Add(sessionId, writer = new());
            writer.References++;
        }
        try { await writer.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch
        {
            this.ReleaseWriter(sessionId, writer);
            throw;
        }
        return new(this, sessionId, writer);
    }

    private void ReleaseWriter(string sessionId, WriterGate writer)
    {
        lock (this.gate)
        {
            if (--writer.References != 0) return;
            this.writers.Remove(sessionId);
            writer.Semaphore.Dispose();
        }
    }

    public async ValueTask StoreAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
        => _ = await this.StoreCoreAsync(request, requireReceipt: false, cancellationToken).ConfigureAwait(false);

    public async ValueTask<AgentDisplayHistoryCommit> StoreDisplayHistoryAsync(
        StoreRequestAgent request, CancellationToken cancellationToken = default)
        => (await this.StoreCoreAsync(request, requireReceipt: true, cancellationToken).ConfigureAwait(false))!;

    public ValueTask<bool> SupportsDisplayHistoryWritesAsync(CancellationToken cancellationToken = default)
        => this.writer.SupportsDisplayHistoryWritesAsync(cancellationToken);

    private async ValueTask<AgentDisplayHistoryCommit?> StoreCoreAsync(
        StoreRequestAgent request, bool requireReceipt, CancellationToken cancellationToken)
    {
        request = request with { IsSdkTranscriptWrite = true };
        var turn = await this.AcquireWriterAsync(request.Agent.AgentSessionId, cancellationToken).ConfigureAwait(false);
        try
        {
            // Retiring a presentation source must not retire the borrowed durable writer.
            Subscription[] subscribers;
            lock (this.gate) subscribers = this.subscriptions
                .Where(subscription => subscription.Snapshot.AgentSessionId == request.Agent.AgentSessionId).ToArray();
            if (!requireReceipt && subscribers.Length == 0)
            {
                await this.inner.StoreAsync(request, cancellationToken).ConfigureAwait(false);
                return null;
            }
            var commit = await this.writer.StoreDisplayHistoryAsync(request, cancellationToken).ConfigureAwait(false);
            if (commit.Messages.Length > 0)
                foreach (var subscription in subscribers)
                    await subscription.AcceptAsync(commit).ConfigureAwait(false);
            return commit;
        }

        finally { turn.Dispose(); }
    }

    internal async ValueTask<IAgentDisplayHistorySubscription> SubscribeAsync(string sessionId,
        Func<AgentDisplayHistoryCommit, CancellationToken, Task> acceptLive,
        CancellationToken cancellationToken)
    {
        var turn = await this.AcquireWriterAsync(sessionId, cancellationToken).ConfigureAwait(false);
        AgentDisplayHistorySnapshot? snapshot = null;
        try
        {
            lock (this.gate) ObjectDisposedException.ThrowIf(this.disposed, this);
            if (!await this.writer.SupportsDisplayHistoryWritesAsync(cancellationToken).ConfigureAwait(false))
                throw new NotSupportedException("The selected persistence endpoint does not support display append receipts.");
            snapshot = await this.display.OpenDisplayHistoryAsync(
                new() { AgentSessionId = sessionId }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var subscription = new Subscription(this, snapshot, acceptLive);
            lock (this.gate)
            {
                ObjectDisposedException.ThrowIf(this.disposed, this);
                this.subscriptions.Add(subscription);
            }
            return subscription;
        }
        catch (Exception failure)
        {
            if (snapshot is not null)
            {
                try
                {
                    await this.display.ReleaseDisplayHistoryAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupFailure)
                {
                    throw new AggregateException(failure, cleanupFailure);
                }
            }
            throw;
        }
        finally { turn.Dispose(); }
    }

    private sealed class Subscription(AgentDisplayHistoryPublisher owner,
        AgentDisplayHistorySnapshot snapshot,
        Func<AgentDisplayHistoryCommit, CancellationToken, Task> accept) :
        IAgentDisplayHistorySubscription, IAgentDisplayHistoryStore
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly TaskCompletionSource<Exception> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object gate = new();
        private Task? disposal;
        private Task? snapshotRelease;
        private bool retired;
        private int readers;
        private int operations;
        private int snapshotOperations;
        private TaskCompletionSource? operationsDrained;
        private Exception? presentationFailure;
        public AgentDisplayHistorySnapshot Snapshot => snapshot;
        public IAgentDisplayHistoryStore Store => this;
        public Task<Exception> Failure => this.failure.Task;

        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(
            ReadMessagesRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.AgentSessionId != snapshot.AgentSessionId)
                throw new ArgumentException("Display subscription belongs to a different session.", nameof(request));
            lock (this.gate)
            {
                this.CheckActive(needsSnapshot: true);
                this.readers++;
                return ValueTask.FromResult(snapshot);
            }
        }

        public ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(
            ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Snapshot != snapshot)
                throw new ArgumentException("Display request belongs to a different snapshot.", nameof(request));
            return this.ReadAsync(token => owner.display.ReadDisplayHistoryAsync(request, token),
                needsSnapshot: true, cancellationToken);
        }

        public ValueTask<AIContent> ReadDisplayToolPayloadAsync(
            ReadAgentDisplayToolPayloadRequest request, CancellationToken cancellationToken = default)
        {
            if (request.AgentSessionId != snapshot.AgentSessionId)
                throw new ArgumentException("Tool payload belongs to a different session.", nameof(request));
            return this.ReadAsync(token => owner.display.ReadDisplayToolPayloadAsync(request, token),
                needsSnapshot: false, cancellationToken);
        }

        public ValueTask ReleaseDisplayHistoryAsync(
            AgentDisplayHistorySnapshot released, CancellationToken cancellationToken = default)
        {
            if (released != snapshot)
                throw new ArgumentException("Display release belongs to a different snapshot.", nameof(released));
            // A reader's finally releases its borrow, not the owner's retry/live fence.
            lock (this.gate)
                if (this.readers > 0) this.readers--;
            return ValueTask.CompletedTask;
        }

        public async ValueTask CompleteSnapshotAsync()
        {
            CancellationToken cancellationToken;
            lock (this.gate)
            {
                this.CheckActive(needsSnapshot: false);
                cancellationToken = this.lifetime.Token;
            }
            // The I/O owner calls this after EOF, outside projection admission. Taking the
            // writer turn acknowledges every preceding tail receipt, not a moving EOF guess.
            var turn = await owner.AcquireWriterAsync(snapshot.AgentSessionId, cancellationToken).ConfigureAwait(false);
            Task release;
            try
            {
                lock (this.gate)
                {
                    ObjectDisposedException.ThrowIf(this.retired, this);
                    if (this.presentationFailure is { } failure)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                    if (this.readers != 0 || this.snapshotOperations != 0)
                        throw new InvalidOperationException("Display snapshot still has active readers.");
                    release = this.snapshotRelease ??= owner.display.ReleaseDisplayHistoryAsync(
                        snapshot, CancellationToken.None).AsTask();
                }
            }
            finally { turn.Dispose(); }
            await release.ConfigureAwait(false);
        }

        private void CheckActive(bool needsSnapshot)
        {
            ObjectDisposedException.ThrowIf(this.retired, this);
            if (needsSnapshot && this.snapshotRelease is not null)
                throw new KeyNotFoundException("Display snapshot has already completed.");
        }

        private async ValueTask<T> ReadAsync<T>(Func<CancellationToken, ValueTask<T>> read,
            bool needsSnapshot, CancellationToken cancellationToken)
        {
            CancellationTokenSource cancellation;
            lock (this.gate)
            {
                this.CheckActive(needsSnapshot);
                cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, this.lifetime.Token);
                this.operations++;
                if (needsSnapshot) this.snapshotOperations++;
            }
            try
            {
                var result = await read(cancellation.Token).ConfigureAwait(false);
                lock (this.gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (this.retired)
                        throw new OperationCanceledException("The display subscription was retired.", this.lifetime.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    return result;
                }
            }
            finally
            {
                cancellation.Dispose();
                lock (this.gate)
                {
                    if (needsSnapshot) this.snapshotOperations--;
                    if (--this.operations == 0) this.operationsDrained?.TrySetResult();
                }
            }
        }

        internal async Task AcceptAsync(AgentDisplayHistoryCommit commit)
        {
            try
            {
                if (!this.lifetime.IsCancellationRequested)
                    await accept(commit, this.lifetime.Token).WaitAsync(this.lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested) { }
            catch (Exception exception)
            {
                lock (this.gate) this.presentationFailure = exception;
                this.failure.TrySetResult(exception);
                lock (owner.gate) owner.subscriptions.Remove(this);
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
            lock (owner.gate) owner.subscriptions.Remove(this);
            Exception? failure = null;
            try { await this.lifetime.CancelAsync().ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            this.failure.TrySetCanceled(this.lifetime.Token);
            Task pending;
            lock (this.gate) pending = this.operations == 0 ? Task.CompletedTask
                : (this.operationsDrained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            await pending.ConfigureAwait(false);
            try
            {
                Task release;
                lock (this.gate) release = this.snapshotRelease ??=
                    owner.display.ReleaseDisplayHistoryAsync(snapshot, CancellationToken.None).AsTask();
                await release.ConfigureAwait(false);
            }
            catch (Exception cleanupFailure) when (failure is not null)
            {
                throw new AggregateException(failure, cleanupFailure);
            }
            finally { this.lifetime.Dispose(); }
            if (failure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    public ValueTask<PersistedAgent?> RestoreAsync(RestoreRequest request, CancellationToken cancellationToken = default)
        => this.inner.RestoreAsync(request, cancellationToken);
    public ValueTask<ChatMessage[]> ReadMessagesAsync(ReadMessagesRequest request, CancellationToken cancellationToken = default)
        => this.inner.ReadMessagesAsync(request, cancellationToken);
    public ValueTask AddSubAgentLinkAsync(string parentSessionId, string childSessionId, CancellationToken cancellationToken = default)
        => this.inner.AddSubAgentLinkAsync(parentSessionId, childSessionId, cancellationToken);
    public ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(string parentSessionId, CancellationToken cancellationToken = default)
        => this.inner.ReadSubAgentChildIdsAsync(parentSessionId, cancellationToken);
    public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(ReadMessagesRequest request, CancellationToken cancellationToken = default)
        => this.display.OpenDisplayHistoryAsync(request, cancellationToken);
    public ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
        => this.display.ReadDisplayHistoryAsync(request, cancellationToken);
    public ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request, CancellationToken cancellationToken = default)
        => this.display.ReadDisplayToolPayloadAsync(request, cancellationToken);
    public ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default)
        => this.display.ReleaseDisplayHistoryAsync(snapshot, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        Subscription[] subscribers;
        lock (this.gate)
        {
            this.disposed = true;
            subscribers = this.subscriptions.ToArray();
        }
        await Task.WhenAll(subscribers.Select(async subscription => await subscription.DisposeAsync())).ConfigureAwait(false);
    }
}
