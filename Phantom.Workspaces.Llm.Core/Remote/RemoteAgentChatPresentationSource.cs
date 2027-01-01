using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Llm.Remote;

internal sealed class RemoteAgentChatPresentationSubscription : IAgentChatPresentationSource, IAgentChatPresentationSubscription
{
    private readonly RemoteAgentSessionClient client;
    private RemoteDisplayHistoryBinding binding;
    private RuntimeEpoch epoch;
    private readonly Func<Task>? stopAllocation;
    private readonly object gate = new();
    private readonly List<AgentChatPresentationSource.Append> pending = [];
    private readonly TaskCompletionSource<Exception> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<AgentChatRunningItem,
        List<(int Ordinal, int Index, AgentChatPresentationSource.Row Row)>> promotions =
        new(ReferenceEqualityComparer.Instance);
    private Action<AgentChatPresentationSource.Append>? accept;
    private Func<Task>? capacity;
    private bool subscribed;
    private volatile bool disposed;
    private long pendingBytes;
    private int pendingRecords;
    private int operations;
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? disposal;
    private readonly List<RemoteDisplayReadCleanupException> cleanupFailures = [];
    private readonly TaskCompletionSource attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private AgentCanonicalHistoryCursor? received;
    private AgentCanonicalHistoryCursor? applied;
    private readonly List<AgentChatPresentationSource.Append> recoveryLive = [];
    private readonly Dictionary<long, TaskCompletionSource> appliedWaiters = [];
    private readonly Func<AgentCanonicalHistoryPromotion, AgentChatHistoryItem, AgentChatHistoryPromotion?> resolveReplayPromotion;
    private readonly Func<Action, Task> dispatchReplay;
    private sealed class RecoveryOperation(CancellationTokenSource? cancellation, AgentCanonicalHistoryCursor? publishedThrough)
    {
        internal CancellationTokenSource? Cancellation { get; } = cancellation;
        internal Task Completion { get; set; } = Task.CompletedTask;
        internal Task? Retirement { get; set; }
        internal AgentCanonicalHistoryCursor? PublishedThrough { get; set; } = publishedThrough;
    }
    private RecoveryOperation recovery = new(null, null);
    private bool recovering;
    private Exception? graphFailure;
    private TaskCompletionSource rebound = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long promotionQueryWork;
    internal long PromotionQueryWork => Interlocked.Read(ref this.promotionQueryWork);

    internal RemoteAgentChatPresentationSubscription(
        RemoteAgentSessionClient client,
        RemoteDisplayHistoryBinding binding,
        Func<RemoteHistoryPromotion, AgentChatHistoryItem, AgentChatHistoryPromotion> resolvePromotion,
        Func<AgentCanonicalHistoryPromotion, AgentChatHistoryItem, AgentChatHistoryPromotion?> resolveReplayPromotion,
        Func<Action, Task> dispatchReplay,
        Func<Task>? stopAllocation = null)
    {
        this.client = client;
        this.binding = binding;
        this.epoch = client.DisplayRuntimeEpoch;
        this.stopAllocation = stopAllocation;
        this.resolveReplayPromotion = resolveReplayPromotion;
        this.dispatchReplay = dispatchReplay;
        this.Snapshot = binding.Snapshot;
        this.received = this.applied = this.Snapshot.CanonicalCursor;
        for (var ordinal = 0; ordinal < binding.Promotions.Length; ordinal++)
        {
            var value = binding.Promotions[ordinal];
            var row = Decode(value.Row, resolvePromotion);
            var owner = row.Promotion?.Owner
                ?? throw new RemoteAgentProtocolException("Display promotion requires an authoritative source owner.");
            if (!this.promotions.TryGetValue(owner, out var entries))
                this.promotions.Add(owner, entries = []);
            entries.Add((ordinal, value.Index, row));
        }
    }

    public AgentDisplayHistorySnapshot Snapshot { get; }
    public Task<Exception> Failure => this.failure.Task;
    internal bool IsDisposed => this.disposed;
    internal bool IsRetired => this.disposal?.IsCompletedSuccessfully == true;
    internal Task Recovery { get { lock (this.gate) return this.recovery.Completion; } }
    internal Func<Task> CaptureRecoveryRetirement()
    {
        lock (this.gate)
        {
            var operation = this.recovery;
            return () => this.RetireRecoveryAsync(operation);
        }
    }
    internal AgentCanonicalDisplayResume? CaptureResume()
    {
        lock (this.gate)
            return this.disposed || this.Snapshot.CanonicalCursor is null || this.applied is null
                ? null : new(this.Snapshot, this.applied);
    }

    internal void Rebind(RemoteDisplayHistoryBinding binding)
    {
        lock (this.gate)
        {
            if (binding.Snapshot != this.Snapshot || binding.ResumeThrough is not { } through ||
                this.applied is null || through.StreamId != this.applied.StreamId ||
                through.Version < this.received!.Version)
                throw new RemoteAgentProtocolException("Canonical recovery replaced its declared immutable stream or frontier.");
            if (this.recovering)
                throw new RemoteAgentProtocolException("Canonical recovery is already in progress.");
            if (this.graphFailure is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            this.binding = binding;
            this.epoch = this.client.DisplayRuntimeEpoch;
            this.recovering = true;
            var operation = this.recovery = new(
                CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token), this.received);
            var token = operation.Cancellation!.Token;
            operation.Completion = Task.Run(() => this.RecoverAsync(operation, through, token));
            ProjectionCompletion.ObserveFault(operation.Completion);
            var previousBinding = this.rebound;
            this.rebound = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previousBinding.TrySetResult();
        }
    }

    internal Task RetireRecoveryAsync()
    {
        lock (this.gate) return this.RetireRecoveryAsync(this.recovery);
    }

    private Task RetireRecoveryAsync(RecoveryOperation operation)
    {
        lock (this.gate)
            return operation.Retirement ??= Task.Run(() => this.RetireRecoveryCoreAsync(operation));
    }

    private async Task RetireRecoveryCoreAsync(RecoveryOperation operation)
    {
        if (operation.Cancellation is { } cancellation) await cancellation.CancelAsync().ConfigureAwait(false);
        try { await operation.Completion.ConfigureAwait(false); }
        catch (CanonicalRecoveryInterruptedException) { }
        AgentCanonicalHistoryCursor? published;
        lock (this.gate)
        {
            if (this.graphFailure is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            published = operation.PublishedThrough;
        }
        if (published is not null)
            await this.WaitForAppliedCursorAsync(published, this.lifetime.Token).ConfigureAwait(false);
        lock (this.gate)
        {
            if (ReferenceEquals(this.recovery, operation)) this.recovering = false;
        }
        operation.Cancellation?.Dispose();
    }

    private async Task RecoverAsync(RecoveryOperation operation, AgentCanonicalHistoryCursor through,
        CancellationToken cancellationToken)
    {
        try
        {
            AgentCanonicalHistoryCursor after;
            lock (this.gate) after = this.applied!;
            while (after.Version < through.Version)
            {
                var changes = await this.ReadCanonicalChangesAsync(
                    new ReadCanonicalDisplayChanges(after, through), cancellationToken).ConfigureAwait(false);
                if (changes.Length == 0) throw new InvalidDataException("Canonical replay ended before its acknowledged frontier.");
                foreach (var change in changes)
                {
                    ValidateReplayChange(change, after, through);
                    var rows = change.Rows.Select(projection =>
                    {
                        AgentDisplayHistorySerialization.MarkLazyPayloads(projection);
                        var decoded = Decode(new(JsonSerializer.SerializeToElement(projection, AIJsonUtilities.DefaultOptions),
                            projection.Revision, null), static (_, _) =>
                                throw new InvalidOperationException("Replay promotion must use its durable producer receipt."));
                        return decoded;
                    }).ToArray();
                    await this.dispatchReplay(() =>
                    {
                        using var batch = AgentChatProjectionBatch.Begin();
                        for (var index = 0; index < rows.Length; index++)
                            if (change.Promotions[index] is { } promotion)
                                rows[index] = rows[index] with
                                {
                                    Promotion = this.resolveReplayPromotion(promotion, rows[index].Item),
                                };
                        lock (this.gate)
                        {
                            this.DeliverUnderLock(new(rows, change.Action, change.OldIndex, change.NewIndex,
                                change.OldCount, Before: change.Before, After: change.After)
                            {
                                UnavailableRows = change.UnavailableRows,
                                RequireResolvedTransients = change.After == through,
                            });
                            operation.PublishedThrough = change.After;
                        }
                    }).ConfigureAwait(false);
                    after = change.After;
                    await this.WaitForCapacityAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                await this.WaitForAppliedCursorAsync(after, cancellationToken).ConfigureAwait(false);
            }
            await this.WaitForAppliedCursorAsync(through, cancellationToken).ConfigureAwait(false);
            lock (this.gate)
            {
                foreach (var change in this.recoveryLive) this.DeliverUnderLock(change);
                this.recoveryLive.Clear();
                this.recovering = false;
            }
        }
        catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested) { }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            throw new CanonicalRecoveryInterruptedException(error);
        }
        catch (RemoteAgentSessionException error) when (error.Code == "operation-cancelled")
        {
            throw new CanonicalRecoveryInterruptedException(error);
        }
        catch (CanonicalRecoveryInterruptedException) { throw; }
        catch (Exception error) { this.Fail(error); throw; }
    }

    internal static void ValidateReplayChange(AgentCanonicalHistoryChange change,
        AgentCanonicalHistoryCursor after, AgentCanonicalHistoryCursor through)
    {
        if (change.Before != after || change.After.StreamId != through.StreamId ||
            change.After.Version != after.Version + 1 || change.After.Version > through.Version ||
            change.Promotions.Length != change.Rows.Length)
            throw new InvalidDataException("Canonical replay did not preserve its committed transaction sequence.");
        var rowCount = checked(change.Rows.Length + change.UnavailableRows.Length);
        var previousOffset = -1;
        foreach (var unavailable in change.UnavailableRows)
        {
            if (unavailable.Offset <= previousOffset || unavailable.Offset >= rowCount ||
                !unavailable.Occurrence.IsTransient || unavailable.Occurrence.Revision <= 0 ||
                string.IsNullOrWhiteSpace(unavailable.Occurrence.Position.Occurrence))
                throw new InvalidDataException("Canonical replay has invalid transient structural provenance.");
            previousOffset = unavailable.Offset;
        }
    }

    internal Task WaitForAppliedCursorAsync(AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            if (this.graphFailure is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            if (this.applied is null || cursor.StreamId != this.applied.StreamId)
                throw new RemoteAgentProtocolException("Canonical application wait crossed its immutable stream.");
            if (this.applied!.Version >= cursor.Version) return Task.CompletedTask;
            if (!this.appliedWaiters.TryGetValue(cursor.Version, out var waiter))
                this.appliedWaiters.Add(cursor.Version,
                    waiter = new(TaskCreationOptions.RunContinuationsAsynchronously));
            return waiter.Task.WaitAsync(cancellationToken);
        }
    }

    internal static AgentChatPresentationSource.Row Decode(
        RemoteDisplayHistoryRow row,
        Func<RemoteHistoryPromotion, AgentChatHistoryItem, AgentChatHistoryPromotion> resolvePromotion)
    {
        var projection = row.Projection.Deserialize<AgentDisplayHistoryMessage>(AIJsonUtilities.DefaultOptions)
            ?? throw new RemoteAgentProtocolException("Canonical display row is missing.");
        var message = projection.Message;
        var item = new AgentChatHistoryItem
        {
            Role = message.Role,
            Timestamp = message.CreatedAt,
            AssistantRunId = message.AdditionalProperties?.TryGetValue(
                StreamingPersistenceMiddleware.AssistantRunIdProperty, out var run) == true ? run?.ToString() : null,
            DocumentOrigin = AgentDocumentOrigin.Read(message),
            Contents = message.Contents.ToArray(),
        };
        return new(projection.Position, item,
            row.Promotion is { } promotion ? resolvePromotion(promotion, item) : null,
            row.Revision, projection);
    }

    internal void Accept(AgentChatPresentationSource.Append change)
    {
        lock (this.gate)
        {
            if (this.disposed) return;
            if (this.recovering) this.recoveryLive.Add(change);
            else this.DeliverUnderLock(change);
        }
    }

    private void DeliverUnderLock(AgentChatPresentationSource.Append change)
    {
        if (change.After is { } after)
        {
            if (this.received is null || after.StreamId != this.received.StreamId || change.Before is null ||
                change.Before.StreamId != after.StreamId || after.Version != change.Before.Version + 1)
                throw new RemoteAgentProtocolException("Canonical publication has no valid producer frontier.");
            if (after.Version <= this.received.Version) return;
            if (change.Before != this.received)
            {
                var error = new RemoteAgentProtocolException("Canonical publication skipped a committed transaction.");
                error.Data["ReceivedVersion"] = this.received.Version;
                error.Data["BeforeVersion"] = change.Before.Version;
                error.Data["AfterVersion"] = after.Version;
                error.Data["SnapshotVersion"] = this.Snapshot.CanonicalCursor?.Version;
                error.Data["ResumeThroughVersion"] = this.binding.ResumeThrough?.Version;
                error.Data["Recovering"] = this.recovering;
                error.Data["RecoveryStatus"] = this.recovery.Completion.Status;
                throw error;
            }
            this.received = after;
            change = change with { Applied = () => this.Acknowledge(after), Rejected = this.Fail };
        }
        if (this.accept is { } accept) accept(change);
        else
        {
            this.pending.Add(change);
            this.pendingRecords += Math.Max(1, change.RowCount);
            this.pendingBytes += change.Rows.Sum(row => (long)System.Text.Encoding.UTF8.GetByteCount(
                JsonSerializer.Serialize(row.Projection, AIJsonUtilities.DefaultOptions))) +
                System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(
                    change.UnavailableRows, AIJsonUtilities.DefaultOptions));
        }
    }

    private void Acknowledge(AgentCanonicalHistoryCursor cursor)
    {
        lock (this.gate)
        {
            if (this.applied is null || cursor.StreamId != this.applied.StreamId ||
                cursor.Version != this.applied.Version + 1)
                throw new InvalidDataException("Canonical graph acknowledgement is not contiguous.");
            this.applied = cursor;
            if (this.appliedWaiters.Remove(cursor.Version, out var waiter)) waiter.TrySetResult();
        }
    }

    internal void Fail(Exception error)
    {
        lock (this.gate)
        {
            this.failure.TrySetResult(error);
            this.graphFailure ??= error;
            foreach (var waiter in this.appliedWaiters.Values) waiter.TrySetException(error);
        }
    }

    internal Task WaitForCapacityAsync()
    {
        lock (this.gate)
            return this.disposed ? Task.CompletedTask
                : this.pendingRecords >= 4096 || this.pendingBytes >= 4 * 1024 * 1024 ? this.attached.Task
                : this.capacity?.Invoke() ?? Task.CompletedTask;
    }

    public Task<IAgentChatPresentationSubscription> SubscribeAsync(
        Action<AgentChatPresentationSource.Append> accept,
        CancellationToken cancellationToken,
        Func<Task>? capacity = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (this.subscribed)
                throw new InvalidOperationException("The remote attachment already owns a display generation.");
            this.subscribed = true;
            this.accept = accept;
            this.capacity = capacity;
            foreach (var change in this.pending) accept(change);
            this.pending.Clear();
            this.pendingBytes = 0;
            this.pendingRecords = 0;
            this.attached.TrySetResult();
            return Task.FromResult<IAgentChatPresentationSubscription>(this);
        }
    }

    public (int Index, AgentChatPresentationSource.Row Row)[] ActivePromotions(IEnumerable<AgentChatRunningItem> owners)
    {
        var active = new HashSet<AgentChatRunningItem>(ReferenceEqualityComparer.Instance);
        var selected = new List<(int Ordinal, int Index, AgentChatPresentationSource.Row Row)>();
        foreach (var owner in owners)
        {
            Interlocked.Increment(ref this.promotionQueryWork);
            if (!active.Add(owner) || !this.promotions.TryGetValue(owner, out var entries)) continue;
            foreach (var entry in entries)
            {
                Interlocked.Increment(ref this.promotionQueryWork);
                selected.Add(entry);
            }
        }
        // Keep the admitted binding order even when owners are requested in a
        // different order or their immutable snapshot ranks have been rearranged.
        selected.Sort((left, right) =>
        {
            Interlocked.Increment(ref this.promotionQueryWork);
            return left.Ordinal.CompareTo(right.Ordinal);
        });
        return selected.Select(entry =>
        {
            Interlocked.Increment(ref this.promotionQueryWork);
            return (entry.Index, entry.Row);
        }).ToArray();
    }

    public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(
        ReadMessagesRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(this.disposed, this);
        if (request.AgentSessionId != this.Snapshot.AgentSessionId)
            throw new ArgumentException("Canonical display belongs to another session.", nameof(request));
        return ValueTask.FromResult(this.Snapshot);
    }

    public async ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(
        ReadAgentDisplayHistoryRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Snapshot != this.Snapshot)
            throw new ArgumentException("Canonical display belongs to another snapshot.", nameof(request));
        return await this.ReadAsync<AgentDisplayHistoryPage>(
            DisplayHistoryOperation.Page, request, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AIContent> ReadDisplayToolPayloadAsync(
        ReadAgentDisplayToolPayloadRequest request,
        CancellationToken cancellationToken = default)
        => await this.ReadAsync<AIContent>(DisplayHistoryOperation.Tool, request, cancellationToken).ConfigureAwait(false);

    internal Task<AgentCanonicalHistoryChange[]> ReadCanonicalChangesAsync(
        ReadCanonicalDisplayChanges request, CancellationToken cancellationToken)
        => this.ReadAsync<AgentCanonicalHistoryChange[]>(DisplayHistoryOperation.Changes, request, cancellationToken);

    private async Task<T> ReadAsync<T>(
        DisplayHistoryOperation operation,
        object request,
        CancellationToken cancellationToken)
    {
        CancellationTokenSource cancellation;
        RemoteDisplayHistoryBinding binding;
        RuntimeEpoch epoch;
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.lifetime.Token);
            binding = this.binding;
            epoch = this.epoch;
            this.operations++;
        }
        try
        {
            while (true)
            {
                Task bindingChanged;
                lock (this.gate) { binding = this.binding; epoch = this.epoch; bindingChanged = this.rebound.Task; }
                JsonElement result;
                if (operation == DisplayHistoryOperation.Changes)
                    result = await this.client.ReadCanonicalReplayControlAsync(binding, epoch,
                        (ReadCanonicalDisplayChanges)request, cancellation.Token).ConfigureAwait(false);
                else if (!binding.PrivateReads)
                    result = await this.client.ReadDisplayHistoryAsync(this.Snapshot.SnapshotId, operation,
                        JsonSerializer.SerializeToElement(request, request.GetType(), AIJsonUtilities.DefaultOptions),
                        cancellation.Token).ConfigureAwait(false);
                else
                {
                    var main = this.client.CaptureDisplayReadCarrier(binding);
                    if (main is null)
                    {
                        await WaitForBindingAsync(bindingChanged).ConfigureAwait(false);
                        continue;
                    }
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellation.Token, main.Closed.Token);
                    try
                    {
                        result = await this.client.ReadPrivateDisplayAsync(binding, epoch, operation,
                            JsonSerializer.SerializeToElement(request, request.GetType(), AIJsonUtilities.DefaultOptions),
                            attempt.Token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (main.Closed.IsCancellationRequested &&
                        !cancellation.IsCancellationRequested &&
                        (error is OperationCanceledException or CanonicalRecoveryInterruptedException ||
                            error is RemoteAgentSessionException { Code: "operation-cancelled" }))
                    {
                        await main.Settled.Task.ConfigureAwait(false);
                        if (!main.TransportInterrupted)
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(main.Failure ?? error);
                        // The signed read's finally proved actual retirement before releasing its slot.
                        await WaitForBindingAsync(bindingChanged).ConfigureAwait(false);
                        continue;
                    }
                    if (main.Closed.IsCancellationRequested)
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                        await main.Settled.Task.ConfigureAwait(false);
                        if (!main.TransportInterrupted)
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(main.Failure
                                ?? new RemoteAgentProtocolException("The MAIN attachment failed without transport evidence."));
                        await WaitForBindingAsync(bindingChanged).ConfigureAwait(false);
                        continue;
                    }
                }
                return result.Deserialize<T>(AIJsonUtilities.DefaultOptions)
                    ?? throw new RemoteAgentProtocolException("Canonical display response is missing.");
            }

            async Task WaitForBindingAsync(Task changed)
            {
                var settled = await Task.WhenAny(changed, this.failure.Task, this.client.CanonicalCarrierStopped)
                    .WaitAsync(cancellation.Token).ConfigureAwait(false);
                if (settled == this.failure.Task)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(await this.failure.Task.ConfigureAwait(false));
                if (!changed.IsCompletedSuccessfully)
                    throw new TransportException("Ordinary history has no authenticated replacement binding.");
            }
        }
        catch (RemoteDisplayReadCleanupException error)
        {
            lock (this.gate) this.cleanupFailures.Add(error);
            throw;
        }
        finally
        {
            cancellation.Dispose();
            lock (this.gate)
                if (--this.operations == 0 && this.disposed) this.drained.TrySetResult();
        }
    }

    public ValueTask ReleaseDisplayHistoryAsync(
        AgentDisplayHistorySnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        if (snapshot != this.Snapshot)
            throw new ArgumentException("Canonical release belongs to another snapshot.", nameof(snapshot));
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (this.gate)
        {
            if (this.disposal is not null) return new(this.disposal);
            this.disposed = true;
            this.accept = null;
            this.capacity = null;
            this.pending.Clear();
            this.attached.TrySetResult();
            if (this.operations == 0) this.drained.TrySetResult();
            return new(this.disposal = this.DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        Exception? cancellationFailure = null;
        try { await this.lifetime.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { cancellationFailure = error; }
        await this.drained.Task.ConfigureAwait(false);
        Exception? recoveryFailure = null;
        try { await this.recovery.Completion.ConfigureAwait(false); }
        catch (CanonicalRecoveryInterruptedException) { }
        catch (Exception error) { recoveryFailure = error; }
        Exception? releaseFailure = null;
        try
        {
            if (this.stopAllocation is not null) await this.stopAllocation().ConfigureAwait(false);
            // A terminal or replaced runtime owns retirement of all of its attachment roots.
            if (this.client.OwnsDisplayRoot(this.epoch))
                await this.client.ReleaseDisplayRootAsync(this.binding.DisplayGeneration,
                    this.binding.AllocationId, this.epoch).ConfigureAwait(false);
        }
        catch (Exception error) { releaseFailure = error; }
        this.recovery.Cancellation?.Dispose();
        this.lifetime.Dispose();
        lock (this.gate)
        {
            if (this.cleanupFailures.Count != 0 || cancellationFailure is not null ||
                releaseFailure is not null || recoveryFailure is not null)
                throw new AggregateException("Display operation retirement was incomplete.",
                    this.cleanupFailures.Cast<Exception>()
                        .Concat(cancellationFailure is null ? [] : [cancellationFailure])
                        .Concat(recoveryFailure is null ? [] : [recoveryFailure])
                        .Concat(releaseFailure is null ? [] : [releaseFailure]));
        }
        if (cancellationFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cancellationFailure).Throw();
    }
}
