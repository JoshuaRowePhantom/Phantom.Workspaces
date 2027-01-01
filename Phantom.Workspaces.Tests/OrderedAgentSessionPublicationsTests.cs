using Phantom.Workspaces.Services.AgentSessions;
using System.Runtime.CompilerServices;

namespace Phantom.Workspaces.Tests;

public sealed class OrderedAgentSessionPublicationsTests
{
    [Fact]
    public async Task HistoryNotification_RacedReadinessKeepsEverySubscriberInOneOwnerTransaction()
    {
        var queue = new OrderedAgentSessionPublications();
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var history = new Phantom.Workspaces.Llm.AgentChatHistoryCollection();
        var callbacks = new List<Task<int>>();
        ((System.Collections.Specialized.INotifyCollectionChanged)history).CollectionChanged +=
            (_, _) => callbacks.Add(queue.Enqueue(() => 1));
        ((System.Collections.Specialized.INotifyCollectionChanged)history).CollectionChanged +=
            (_, _) => callbacks.Add(queue.Enqueue(() => 2));
        try
        {
            await queue.CapacityAsync();
            await queue.Enqueue(() => true, retainUntilWritten: _ => written.Task,
                outputBytes: _ => OrderedAgentSessionPublications.ByteLimit + 1, terminal: true);
            await queue.DrainAsync();
            history.Add(new());
            Assert.Equal(new[] { 1, 2 }, await Task.WhenAll(callbacks));
            await queue.DrainAsync();
            Assert.Equal(2L, queue.TransactionAllowance.Records);
            Assert.False(queue.CapacityAsync().IsCompleted);
            Assert.False(queue.ReleasedAsync().IsCompleted);
            var error = Assert.Throws<InvalidOperationException>(() => { _ = queue.Enqueue(() => 3); });
            Assert.Equal("Await runtime projection capacity between owner batches.", error.Message);
        }
        finally
        {
            written.TrySetResult();
            await queue.CompleteAsync();
            await queue.ReleasedAsync();
        }
        Assert.Equal(0, queue.Pending.Records);
        Assert.Equal(0L, queue.Pending.Bytes);
    }

    [Theory]
    [InlineData("apply", false, false)]
    [InlineData("apply", true, false)]
    [InlineData("output-size", false, false)]
    [InlineData("output-size", true, false)]
    [InlineData("retain-write", false, false)]
    [InlineData("retain-write", true, false)]
    [InlineData("apply", false, true)]
    [InlineData("apply", true, true)]
    [InlineData("output-size", false, true)]
    [InlineData("output-size", true, true)]
    [InlineData("retain-write", false, true)]
    [InlineData("retain-write", true, true)]
    public async Task PreparationFailure_PostSettlementBeforeWorkerCleanup_PreservesOriginalCoordinationReceipts(
        string stage, bool foreignCancellation, bool queuedReservation)
    {
        using var foreign = new CancellationTokenSource();
        foreign.Cancel();
        Exception error = foreignCancellation
            ? new OperationCanceledException("foreign preparation cancellation", foreign.Token)
            : new FormatException("original preparation failure");
        var queue = new OrderedAgentSessionPublications();
        var observed = new TaskCompletionSource<FailureSettlementReceipts>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var applications = 0;
        var captures = 0;
        queue.AfterPreparationSettled = () =>
        {
            var drain = queue.DrainAsync();
            var capacity = queue.CapacityAsync();
            var released = queue.ReleasedAsync();
            var asynchronousAdmission = queue.EnqueueAsync(() => ++applications);
            Exception? admission = null;
            Exception? readyAdmission = null;
            try { _ = queue.Enqueue(() => ++applications); }
            catch (Exception actual) { admission = actual; }
            try { queue.TryEnqueueReady<int>(() => { captures++; return () => ++applications; }, out _); }
            catch (Exception actual) { readyAdmission = actual; }
            observed.TrySetResult(new(drain, capacity, released, asynchronousAdmission,
                drain.IsCompleted, capacity.IsCompleted, released.IsCompleted,
                asynchronousAdmission.IsCompleted, admission, readyAdmission));
        };
        Task<int> first;
        Task<int> sameBatch;
        var obligations = new List<Task>();
        Task waitingCapacity;
        Task waitingDrain;
        Task waitingReleased;
        using (Phantom.Workspaces.Llm.AgentChatProjectionBatch.Begin())
        {
            first = queue.Enqueue(() => stage == "apply" ? throw error : 1,
                outputBytes: _ => stage == "output-size" ? throw error : 1,
                retainUntilWritten: _ => stage == "retain-write" ? throw error : Task.CompletedTask);
            sameBatch = queue.Enqueue(() => ++applications);
            if (queuedReservation)
                obligations.Add(queue.Enqueue(() => ++applications, captureOwnerBatch: false));
            waitingCapacity = queue.CapacityAsync();
            waitingDrain = queue.DrainAsync();
            waitingReleased = queue.ReleasedAsync();
        }
        var receipts = await observed.Task;
        var completionError = await Record.ExceptionAsync(queue.CompleteAsync);
        Assert.True(receipts.DrainCompleted);
        Assert.True(receipts.CapacityCompleted);
        Assert.True(receipts.ReleasedCompleted);
        Assert.True(receipts.AsynchronousAdmissionCompleted);
        obligations.AddRange([first, sameBatch, waitingCapacity, waitingDrain,
            waitingReleased, receipts.Drain, receipts.Capacity, receipts.Released, receipts.AsynchronousAdmission]);
        foreach (var task in obligations)
            Assert.Same(error, await Record.ExceptionAsync(() => task));
        Assert.Same(error, receipts.AdmissionError);
        Assert.Same(error, receipts.ReadyAdmissionError);
        Assert.Same(error, completionError);
        Assert.Equal(0, applications);
        Assert.Equal(0, captures);
        Assert.Same(error, await Record.ExceptionAsync(queue.DrainAsync));
    }

    private sealed record FailureSettlementReceipts(
        Task Drain, Task Capacity, Task Released, Task AsynchronousAdmission,
        bool DrainCompleted, bool CapacityCompleted, bool ReleasedCompleted,
        bool AsynchronousAdmissionCompleted, Exception? AdmissionError, Exception? ReadyAdmissionError);

    [Fact]
    public async Task SuccessfulSettlement_QueuedBatchesDrainBeforeHeldWritesReleaseCapacity()
    {
        var queue = new OrderedAgentSessionPublications();
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipts = new List<(Task Drain, bool Drained, Task Capacity, Task Released, bool Deferred)>();
        var captures = 0;
        queue.AfterPreparationSettled = () =>
        {
            var drain = queue.DrainAsync();
            var capacity = queue.CapacityAsync();
            var released = queue.ReleasedAsync();
            var admitted = queue.TryEnqueueReady<int>(() => { captures++; return () => 4; }, out _);
            receipts.Add((drain, drain.IsCompletedSuccessfully, capacity, released, !admitted));
            if (receipts.Count == 2) observed.TrySetResult();
        };
        try
        {
            Task<int> first;
            Task<int> sameBatch;
            Task<int> queued;
            using (Phantom.Workspaces.Llm.AgentChatProjectionBatch.Begin())
            {
                first = queue.Enqueue(() => 1, retainUntilWritten: _ => written.Task,
                    outputBytes: _ => OrderedAgentSessionPublications.ByteLimit + 1);
                sameBatch = queue.Enqueue(() => 2);
                queued = queue.Enqueue(() => 3, captureOwnerBatch: false);
            }
            await observed.Task;
            Assert.Equal(new[] { 1, 2, 3 }, await Task.WhenAll(first, sameBatch, queued));
            Assert.Equal(2, receipts.Count);
            Assert.False(receipts[0].Drained);
            Assert.True(receipts[1].Drained);
            foreach (var receipt in receipts)
            {
                await receipt.Drain;
                Assert.False(receipt.Capacity.IsCompleted);
                Assert.False(receipt.Released.IsCompleted);
                Assert.True(receipt.Deferred);
            }
            Assert.Equal(0, captures);
        }
        finally
        {
            written.TrySetResult();
            await queue.CompleteAsync();
        }
        foreach (var receipt in receipts)
        {
            await receipt.Capacity;
            await receipt.Released;
        }
    }

    [Fact]
    public async Task ReadyCapture_HeldOutputDefersCapture_ThenReservesImmutableCut()
    {
        var queue = new OrderedAgentSessionPublications();
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captures = 0;
        var source = "captured";
        Func<string> Capture()
        {
            captures++;
            var value = source;
            return () => value;
        }
        try
        {
            await queue.Enqueue(() => true, retainUntilWritten: _ => written.Task,
                outputBytes: _ => OrderedAgentSessionPublications.ByteLimit + 1);
            Assert.False(queue.TryEnqueueReady(Capture, out var deferred));
            Assert.Null(deferred);
            Assert.Equal(0, captures);
            written.TrySetResult();
            await queue.CapacityAsync();
            Assert.True(queue.TryEnqueueReady(Capture, out var accepted));
            source = "changed after admission";
            Assert.Equal("captured", await Assert.IsAssignableFrom<Task<string>>(accepted));
            Assert.Equal(1, captures);
            await queue.ReleasedAsync();
        }
        finally { written.TrySetResult(); await queue.CompleteAsync(); }
    }

    [Fact]
    public async Task ReadyCapture_NewOwnerReservationAfterReadiness_DefersUntilWholeTransactionIsPrepared()
    {
        var queue = new OrderedAgentSessionPublications();
        await queue.CapacityAsync();
        Task<int> owner;
        using (Phantom.Workspaces.Llm.AgentChatProjectionBatch.Begin())
        {
            owner = queue.Enqueue(() => 1);
            Assert.False(queue.TryEnqueueReady<int>(() => throw new InvalidOperationException("capture must not run"),
                out var deferred));
            Assert.Null(deferred);
        }
        Assert.Equal(1, await owner);
        await queue.CapacityAsync();
        Assert.True(queue.TryEnqueueReady<int>(() => () => 2, out var accepted));
        Assert.Equal(2, await Assert.IsAssignableFrom<Task<int>>(accepted));
        await queue.ReleasedAsync();
        await queue.CompleteAsync();
    }

    [Fact]
    public async Task SerializationFailure_FaultsQueuedWorkCapacityAndCompletionWithOriginalError()
        => await AssertOriginalFailureAsync(new InvalidOperationException("original serialization failure"));

    [Fact]
    public async Task SerializationFailure_DoesNotLeaveUnobservedCoordinationSignals()
    {
        var error = new InvalidOperationException("owned coordination failure");
        var unobserved = new List<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (!args.Exception.Flatten().InnerExceptions.Any(exception => ReferenceEquals(exception, error))) return;
            lock (unobserved) unobserved.Add(args.Exception);
            args.SetObserved();
        }
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            // End the producer's stack before collecting its unreachable coordination signals.
            await Task.Factory.StartNew(() => CompleteFailureScenario(error),
                TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            lock (unobserved) Assert.Empty(unobserved);
        }
        finally { TaskScheduler.UnobservedTaskException -= OnUnobserved; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    // Called only on a dedicated non-UI producer thread, whose stack must end before finalization.
    private static void CompleteFailureScenario(InvalidOperationException error) =>
        AssertOriginalFailureAsync(error).GetAwaiter().GetResult();

    private static async Task AssertOriginalFailureAsync(InvalidOperationException error)
    {
        var queue = new OrderedAgentSessionPublications();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var first = queue.Enqueue<int>(() =>
        {
            entered.TrySetResult();
            release.Wait();
            throw error;
        });
        Task<int> next;
        Task capacity;
        try
        {
            await entered.Task;
            next = queue.Enqueue(() => 2);
            capacity = queue.CapacityAsync();
        }
        finally { release.Set(); }
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => first));
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => next));
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => capacity));
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(queue.DrainAsync));
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(queue.ReleasedAsync));
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() =>
            queue.TryEnqueueReady<int>(() => throw new InvalidOperationException("failed capture must not run"), out _)));
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(queue.CompleteAsync));
    }

    [Fact]
    public async Task Fencing_ReleasesProducerWaitWithoutCancellingAcceptedWrites_ThenQuiesces()
    {
        var queue = new OrderedAgentSessionPublications();
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.Equal(1, await queue.Enqueue(() => 1,
                retainUntilWritten: _ => written.Task,
                outputBytes: _ => OrderedAgentSessionPublications.ByteLimit + 1));
            await queue.DrainAsync();
            var capacity = queue.CapacityAsync();
            Assert.False(capacity.IsCompleted);
            Assert.False(queue.ReleasedAsync().IsCompleted);
            queue.StopProducerWaiting();
            await capacity;
            Assert.False(written.Task.IsCompleted);
            Assert.Equal(2, await queue.Enqueue(() => 2, terminal: true));
            await queue.CompleteAsync();
            Assert.False(written.Task.IsCompleted);
        }
        finally { written.TrySetResult(); }
        await queue.ReleasedAsync();
        Assert.Throws<ObjectDisposedException>(() => { _ = queue.Enqueue(() => 3); });
    }

    [Fact]
    public async Task AsyncAdmission_WaitsForHeldOutputBeforeAcceptingNextControl()
    {
        var queue = new OrderedAgentSessionPublications();
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await queue.Enqueue(() => 1, retainUntilWritten: _ => written.Task,
                outputBytes: _ => OrderedAgentSessionPublications.ByteLimit + 1);
            var next = queue.EnqueueAsync(() => 2);
            Assert.False(next.IsCompleted);
            written.SetResult();
            Assert.Equal(2, await next);
            await queue.DrainAsync();
            await queue.ReleasedAsync();
        }
        finally
        {
            written.TrySetResult();
            await queue.CompleteAsync();
        }
    }
}
