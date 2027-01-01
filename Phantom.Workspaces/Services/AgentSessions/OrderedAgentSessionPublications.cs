using System.Threading.Channels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Services.AgentSessions;

internal sealed class OrderedAgentSessionPublications
{
    internal const int RecordLimit = 4096;
    internal const long ByteLimit = 4 * 1024 * 1024;
    private sealed record Work(Func<Task<Task>> Apply, Action<Exception> Fail, long Bytes, int Records, Task? Prerequisite)
    {
        internal long OutputBytes;
        internal IDisposable? Ownership;
        internal IDisposable? OutputOwnership;
        internal Transaction? Transaction;
    }
    private sealed class Transaction(long records, long costBytes)
    {
        internal readonly long Records = records;
        internal long CostBytes = costBytes;
    }
    private readonly object gate = new();
    private readonly ProjectionOwnershipAccounting ownership = new();
    internal ProjectionOwnershipSnapshot Ownership => this.ownership.Snapshot;
    private long largestTransactionRecords;
    private long largestTransactionCostBytes;
    internal (long Records, long CostBytes) TransactionAllowance
    {
        get { lock (this.gate) return (this.largestTransactionRecords, this.largestTransactionCostBytes); }
    }
    private readonly Channel<Task<Work[]>> channel = Channel.CreateUnbounded<Task<Work[]>>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private Task? worker;
    private TaskCompletionSource capacity = NewCompletion();
    private TaskCompletionSource idle = NewCompletion();
    private TaskCompletionSource released = NewCompletion();
    private long bytes;
    private int records;
    private int unprepared;
    private Exception? failure;
    private bool completed;
    private bool racedOwnerBatch;
    private bool producerWaitsStopped;

    internal Action? AfterPreparationSettled { get; set; }
    internal (int Records, long Bytes) Pending
    {
        get { lock (this.gate) return (this.records, this.bytes); }
    }

    internal Task<T> Enqueue<T>(Func<T> apply, long bytes = 0, int records = 1,
        Func<T, Task>? retainUntilWritten = null, Func<T, long>? outputBytes = null,
        bool terminal = false, bool captureOwnerBatch = true, Task? prerequisite = null)
        => this.EnqueueAwaited(() => Task.FromResult(apply()), bytes, records,
            retainUntilWritten, outputBytes, terminal, captureOwnerBatch, prerequisite);

    internal Task<T> EnqueueAwaited<T>(Func<Task<T>> apply, long bytes = 0, int records = 1,
        Func<T, Task>? retainUntilWritten = null, Func<T, long>? outputBytes = null,
        bool terminal = false, bool captureOwnerBatch = true, Task? prerequisite = null)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        ObserveFault(completion.Task);
        Work? work = null;
        work = new Work(async () =>
        {
            try
            {
                var result = await apply().ConfigureAwait(false);
                var retained = outputBytes?.Invoke(result) ?? 0;
                lock (this.gate)
                {
                    work!.OutputBytes = retained;
                    this.bytes += retained;
                    work.Transaction!.CostBytes += retained;
                    this.ObserveTransactionUnderLock(work.Transaction);
                    work.OutputOwnership = this.ownership.Rent(0, retained);
                }
                var written = retainUntilWritten?.Invoke(result) ?? Task.CompletedTask;
                completion.TrySetResult(result);
                return written;
            }
            catch (Exception error) { completion.TrySetException(error); throw; }
        }, error => completion.TrySetException(error), bytes, records, prerequisite);
        TaskCompletionSource<Work[]>? reservation = null;
        var accounted = false;
        try
        {
            if (captureOwnerBatch && AgentChatProjectionBatch.TryCapture(this, work,
                batch => this.Commit(reservation!, batch.ToArray()),
                () =>
                {
                    reservation = this.Reserve(work, terminal, ownerBatch: true);
                    accounted = true;
                }))
            {
                if (!accounted)
                    lock (this.gate)
                    {
                        if (this.failure is { } error)
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
                        this.bytes += work.Bytes;
                        this.records += work.Records;
                        work.Ownership = this.ownership.Rent(work.Records, work.Bytes);
                    }
            }
            else this.Commit(this.Reserve(work, terminal, ownerBatch: false), [work]);
        }
        catch (Exception error) { work.Fail(error); throw; }
        return completion.Task;
    }

    private void Commit(TaskCompletionSource<Work[]> reservation, Work[] batch)
    {
        lock (this.gate)
        {
            var transaction = new Transaction(batch.Sum(work => (long)work.Records), batch.Sum(work => work.Bytes));
            foreach (var work in batch) work.Transaction = transaction;
            this.ObserveTransactionUnderLock(transaction);
            reservation.TrySetResult(batch);
        }
    }

    private void ObserveTransactionUnderLock(Transaction transaction)
    {
        this.largestTransactionRecords = Math.Max(this.largestTransactionRecords, transaction.Records);
        this.largestTransactionCostBytes = Math.Max(this.largestTransactionCostBytes, transaction.CostBytes);
    }

    internal async Task<T> EnqueueAsync<T>(Func<T> apply, long bytes = 0, int records = 1,
        Func<T, Task>? retainUntilWritten = null, Func<T, long>? outputBytes = null)
    {
        while (true)
        {
            await this.CapacityAsync().ConfigureAwait(false);
            Task<T> accepted;
            lock (this.gate)
            {
                if (this.producerWaitsStopped) throw new ObjectDisposedException(nameof(OrderedAgentSessionPublications));
                if (this.bytes >= ByteLimit || this.records >= RecordLimit || this.unprepared > 0) continue;
                accepted = this.Enqueue(apply, bytes, records, retainUntilWritten, outputBytes,
                    captureOwnerBatch: false);
            }
            return await accepted.ConfigureAwait(false);
        }
    }

    internal bool TryEnqueueReady<T>(
        Func<Func<T>> capture,
        out Task<T>? accepted,
        Func<T, Task>? retainUntilWritten = null,
        Func<T, long>? outputBytes = null,
        bool terminal = false, bool reservedAdmission = false)
    {
        lock (this.gate)
        {
            if (this.failure is { } error)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            if (!reservedAdmission && !this.producerWaitsStopped &&
                (this.bytes >= ByteLimit || this.records >= RecordLimit || this.unprepared > 0))
            {
                accepted = null;
                return false;
            }
            // Capture and reserve one ordered cut before another owner transaction can reserve
            // ahead of it. Readiness alone does not own this interval.
            accepted = this.Enqueue(capture(), retainUntilWritten: retainUntilWritten,
                outputBytes: outputBytes, terminal: terminal, captureOwnerBatch: false);
            return true;
        }
    }

    private TaskCompletionSource<Work[]> Reserve(Work first, bool terminal, bool ownerBatch)
    {
        lock (this.gate)
        {
            var error = this.failure ?? (this.completed ? new ObjectDisposedException(nameof(OrderedAgentSessionPublications)) : null);
            if (error is null && !terminal && (this.bytes >= ByteLimit || this.records >= RecordLimit))
            {
                // A callback that already passed readiness can race an independent control's
                // newly prepared output. Finish that one captured owner transaction, then wait.
                if (ownerBatch && !this.racedOwnerBatch) this.racedOwnerBatch = true;
                else
                {
                    error = new InvalidOperationException("Await runtime projection capacity between owner batches.");
                    error.Data["OwnerBatch"] = ownerBatch;
                    error.Data["RacedOwnerBatch"] = this.racedOwnerBatch;
                    error.Data["PendingRecords"] = this.records;
                    error.Data["PendingBytes"] = this.bytes;
                }
            }
            if (error is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            if (this.records == 0) this.released = NewCompletion();
            this.bytes += first.Bytes;
            this.records += first.Records;
            first.Ownership = this.ownership.Rent(first.Records, first.Bytes);
            if (this.unprepared == 0) this.idle = NewCompletion();
            this.unprepared++;
            var ready = new TaskCompletionSource<Work[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            this.channel.Writer.TryWrite(ready.Task);
            if (this.worker is null)
            {
                this.worker = Task.Run(this.RunAsync);
                ObserveFault(this.worker);
            }
            return ready;
        }
    }

    internal async Task CapacityAsync()
    {
        Task preparation;
        lock (this.gate)
        {
            if (this.failure is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            if (this.producerWaitsStopped) return;
            preparation = this.unprepared == 0 ? Task.CompletedTask : this.idle.Task;
        }
        // The full-snapshot wire size is only known after preparation. Do not let another
        // producer batch pass an input-only low-water check before accounting for that output.
        await preparation.ConfigureAwait(false);
        Task available;
        lock (this.gate)
        {
            if (this.failure is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            if (this.producerWaitsStopped) return;
            available = this.bytes >= ByteLimit || this.records >= RecordLimit
                ? this.capacity.Task : Task.CompletedTask;
        }
        await available.ConfigureAwait(false);
    }

    internal void StopProducerWaiting()
    {
        lock (this.gate)
        {
            this.producerWaitsStopped = true;
            this.capacity.TrySetResult();
        }
    }

    internal Task DrainAsync()
    {
        lock (this.gate)
            return this.unprepared == 0 ? this.failure is { } error ? Task.FromException(error)
                : Task.CompletedTask : this.idle.Task;
    }

    internal Task ReleasedAsync()
    {
        lock (this.gate)
            return this.failure is { } error ? Task.FromException(error) :
                this.records == 0 ? Task.CompletedTask : this.released.Task;
    }

    internal async Task CompleteAsync()
    {
        Task? running;
        lock (this.gate)
        {
            this.completed = true;
            this.channel.Writer.TryComplete();
            running = this.worker;
        }
        if (running is not null) await running.ConfigureAwait(false);
    }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var ready in this.channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                var batch = await ready.ConfigureAwait(false);
                var index = 0;
                var succeeded = false;
                Exception? preparationFailure = null;
                var writes = new List<Task>();
                try
                {
                    for (; index < batch.Length; index++)
                    {
                        if (batch[index].Prerequisite is { } prerequisite)
                            await prerequisite.ConfigureAwait(false);
                        writes.Add(await batch[index].Apply().ConfigureAwait(false));
                    }
                    succeeded = true;
                }
                catch (Exception error)
                {
                    preparationFailure = error;
                    for (; index < batch.Length; index++) batch[index].Fail(error);
                    throw;
                }
                finally
                {
                    lock (this.gate)
                    {
                        // Failure must be visible before the final preparation reservation settles.
                        if (preparationFailure is not null) this.FailUnderLock(preparationFailure);
                        this.unprepared--;
                        if (succeeded && this.unprepared == 0) this.idle.TrySetResult();
                    }
                    this.AfterPreparationSettled?.Invoke();
                    ObserveFault(this.ReleaseWhenWrittenAsync(batch, writes, succeeded));
                }
            }
        }
        catch (Exception error)
        {
            lock (this.gate)
            {
                this.FailUnderLock(error);
                this.records = 0;
                this.bytes = 0;
                this.unprepared = 0;
            }
            throw;
        }
    }

    private void FailUnderLock(Exception error)
    {
        this.failure ??= error;
        this.channel.Writer.TryComplete(this.failure);
        this.capacity.TrySetException(this.failure);
        this.idle.TrySetException(this.failure);
        this.released.TrySetException(this.failure);
        while (this.channel.Reader.TryRead(out var remaining))
            ObserveFault(FailReservedAsync(remaining, this.failure));
    }

    private static TaskCompletionSource NewCompletion() => ProjectionCompletion.Create();

    private static void ObserveFault(Task task)
        => ProjectionCompletion.ObserveFault(task);

    private async Task ReleaseWhenWrittenAsync(Work[] batch, List<Task> writes, bool succeeded)
    {
        try { await Task.WhenAll(writes).ConfigureAwait(false); }
        // A closed attachment must release its budget without cancelling the owning chat.
        catch { }
        finally
        {
            foreach (var work in batch)
            {
                work.OutputOwnership?.Dispose();
                work.Ownership?.Dispose();
            }
            lock (this.gate)
            {
                if (succeeded && this.failure is null)
                {
                    this.bytes -= batch.Sum(work => work.Bytes + work.OutputBytes);
                    this.records -= batch.Sum(work => work.Records);
                    if (this.records == 0) this.released.TrySetResult();
                    if (this.bytes < ByteLimit && this.records < RecordLimit)
                    {
                        this.racedOwnerBatch = false;
                        this.capacity.TrySetResult();
                        this.capacity = NewCompletion();
                    }
                }
            }
        }
    }

    private static async Task FailReservedAsync(Task<Work[]> reservation, Exception error)
    {
        foreach (var work in await reservation.ConfigureAwait(false))
        {
            work.Fail(error);
            work.Ownership?.Dispose();
        }
    }
}
