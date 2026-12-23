using System.Collections.ObjectModel;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class StreamedChatPublicationTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyWaitingCommands_RejectOversizedInputsWithoutExemptingActiveRetention(bool virtualHistory)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, virtualHistory ? 2001 : 1).Select(index => Message($"initial-{index}")));
        var sink = new StreamingSink();
        using var model = new ChatOutputHtmlModel(source, [], () => true, sink);
        try
        {
            await model.HistoryLoaded;
            await model.DrainHistoryAsync();
            var command = new SinkCommand("running-items-container", ChatOutputUpdateLocation.Append,
                StreamingSink.Probe + new string('x', 64 * 1024));
            model.EnqueueSinkCommand(command);
            await sink.FirstPublication.Task.WaitAsync(TestContext.Current.CancellationToken);
            var tail = model.SinkPublicationsSettled;
            Assert.Equal(1, model.PendingSinkRecords);
            Assert.Equal(command.EstimatedBytes, model.PendingSinkBytes);
            var oversized = new SinkCommand("not-admitted", ChatOutputUpdateLocation.Append,
                new string('x', 50 * 1024 * 1024));
            Assert.Throws<InvalidOperationException>(() => model.EnqueueSinkCommand(oversized));
            Assert.Same(tail, model.SinkPublicationsSettled);
            Assert.Equal(command.EstimatedBytes, model.PendingSinkBytes);
            Assert.InRange(sink.Prepared, 1, ChatOutputHtmlModel.PublicationOperationLimit);
            sink.Release.TrySetResult();
            await tail;
            Assert.Equal(StreamingSink.PartCount, sink.Prepared);
            Assert.Equal(sink.Prepared, sink.Retired);
            Assert.Equal(0, model.PendingSinkRecords);
            Assert.Equal(0, model.PendingSinkBytes);
            model.EnqueueSinkCommand(new("bounded-after-retirement", null, null));
            await model.SinkPublicationsSettled;
            Assert.Equal(0, model.PendingSinkBytes);
        }
        finally
        {
            sink.Release.TrySetResult();
            model.Dispose();
            await model.HistoryProjectionSettled;
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData("success")]
    [InlineData("primary")]
    [InlineData("cleanup")]
    public async Task ReceiverRetirement_PreservesPrimaryAndObservableCleanupFailureEvenAfterOwnerRetirement(string outcome)
    {
        var primary = new InvalidDataException("Original producer failure.");
        var cleanup = new InvalidOperationException("Original receiver retirement failure.");
        var receiver = new RetirementSink(outcome == "primary" ? primary : outcome == "cleanup" ? cleanup : null);
        var sink = new GenerationBoundChatOutputSink(receiver, null, () => false);
        if (outcome == "cleanup")
        {
            var aggregate = await Assert.ThrowsAsync<AggregateException>(
                () => ChatOutputPreparedMutation.RetireAfterFailureAsync(sink, primary));
            Assert.Equal(2, aggregate.InnerExceptions.Count);
            Assert.Same(primary, aggregate.InnerExceptions[0]);
            Assert.Same(cleanup, aggregate.InnerExceptions[1]);
        }
        else await ChatOutputPreparedMutation.RetireAfterFailureAsync(sink, primary);
        Assert.Equal(1, receiver.Retirements);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LegacyWaitingCommands_ReserveCapacityBeforeAllocatingTheTaskChain(bool virtualHistory, bool recordBound)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, virtualHistory ? 2001 : 1).Select(index => Message($"initial-{index}")));
        var sink = new StreamingSink();
        using var model = new ChatOutputHtmlModel(source, [], () => true, sink);
        try
        {
            await model.HistoryLoaded;
            await model.DrainHistoryAsync();
            model.EnqueueSinkCommand(new("running-items-container", ChatOutputUpdateLocation.Append,
                StreamingSink.Probe + new string('x', 64 * 1024)));
            await sink.FirstPublication.Task.WaitAsync(TestContext.Current.CancellationToken);
            var activeBytes = model.PendingSinkBytes;
            var content = recordBound ? "y" : new string('y', 64 * 1024);
            var accepted = 0;
            long bytes = 0;
            var capacity = recordBound ? ChatOutputHtmlModel.PendingRecordLimit - 1 :
                (ChatOutputHtmlModel.PendingByteLimit - activeBytes) / (content.Length * 6L);
            while (accepted < capacity)
            {
                var command = new SinkCommand($"waiting-{accepted}", ChatOutputUpdateLocation.Append, content);
                if (bytes + command.EstimatedBytes > ChatOutputHtmlModel.PendingByteLimit - activeBytes) break;
                model.EnqueueSinkCommand(command);
                bytes += command.EstimatedBytes;
                accepted++;
            }
            var tail = model.SinkPublicationsSettled;
            var error = Assert.Throws<InvalidOperationException>(() => model.EnqueueSinkCommand(
                new("not-admitted", ChatOutputUpdateLocation.Append, content)));
            Assert.Contains("capacity", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Same(tail, model.SinkPublicationsSettled);
            Assert.Equal(accepted + 1, model.PendingSinkRecords);
            Assert.Equal(activeBytes + bytes, model.PendingSinkBytes);
            Assert.InRange(model.PendingSinkBytes, 1, ChatOutputHtmlModel.PendingByteLimit);
            sink.Release.TrySetResult();
            await tail;
            Assert.Equal(0, model.PendingSinkRecords);
            Assert.Equal(0, model.PendingSinkBytes);
            Assert.Equal(Enumerable.Range(0, accepted).Select(index => $"waiting-{index}"), sink.WaitingPaths);
            model.EnqueueSinkCommand(new("retry-after-capacity", ChatOutputUpdateLocation.Append, content));
            await model.SinkPublicationsSettled;
            Assert.Equal("retry-after-capacity", sink.WaitingPaths[^1]);
        }
        finally
        {
            sink.Release.TrySetResult();
            model.Dispose();
            await model.HistoryProjectionSettled;
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, "applied")]
    [InlineData(true, "applied")]
    [InlineData(false, "failure")]
    [InlineData(true, "failure")]
    [InlineData(false, "dispose")]
    [InlineData(true, "dispose")]
    public async Task LegacyCommands_ShareTheOrderedBoundedOwnerAndRetireEveryQueuedReceipt(
        bool virtualHistory, string outcome)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, virtualHistory ? 2001 : 1).Select(index => Message($"initial-{index}")));
        var sink = new StreamingSink();
        using var model = new ChatOutputHtmlModel(source, [], () => true, sink);
        var observedFailure = false;
        try
        {
            await model.HistoryLoaded;
            await model.DrainHistoryAsync();
            var first = model.PublishSinkAsync(receiver => receiver.PrepareUpdateParts(
                "history-items-container", ChatOutputUpdateLocation.Append,
                StreamingSink.Probe + new string('x', 1024 * 1024)));
            await sink.FirstPublication.Task.WaitAsync(TestContext.Current.CancellationToken);
            model.EnqueueSinkCommand(new("legacy-remove-after-publication", null, null));
            var tail = model.SinkPublicationsSettled;
            Assert.False(first.IsCompleted);
            Assert.False(tail.IsCompleted);
            Assert.InRange(sink.Prepared, 1, ChatOutputHtmlModel.PublicationOperationLimit);
            Assert.False(sink.RemovedAfterCompletePublication);
            if (outcome == "failure")
            {
                var original = new InvalidOperationException("Original legacy publication failure.");
                sink.Release.TrySetException(original);
                Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => first));
                Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => tail));
                Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => model.HistoryProjectionSettled));
                observedFailure = true;
            }
            else if (outcome == "dispose")
            {
                model.Dispose();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tail);
            }
            else
            {
                sink.Release.TrySetResult();
                await tail;
                await first;
                Assert.Equal(StreamingSink.PartCount, sink.Prepared);
                Assert.Equal(sink.Prepared, sink.Retired);
                Assert.True(sink.RemovedAfterCompletePublication);
            }
            Assert.Equal(0, model.PendingSinkRecords);
            Assert.Equal(0, model.PendingSinkBytes);
        }
        finally
        {
            sink.Release.TrySetResult();
            model.Dispose();
            if (!observedFailure) await model.HistoryProjectionSettled;
        }
        Assert.Equal(sink.Started, sink.Disposed);
        Assert.InRange(sink.Peak, 1, ChatOutputHtmlModel.PublicationOperationLimit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelledPreparation_NeverAdvancesTheProducerIntoAnotherWindow(bool initiallyCancelled)
    {
        using var cancellation = new CancellationTokenSource();
        var prepared = 0;
        var disposed = 0;
        IEnumerable<ChatOutputPreparedMutation> Produce()
        {
            try
            {
                for (var index = 0; index < 129; index++)
                {
                    prepared++;
                    yield return new(() => { }, 2048);
                }
            }
            finally { disposed++; }
        }
        if (initiallyCancelled) cancellation.Cancel();
        using var reader = ChatOutputPreparedMutation.ReadParts([Produce()], cancellation.Token)
            .Chunk(ChatOutputHtmlModel.PublicationOperationLimit).GetEnumerator();
        if (!initiallyCancelled)
        {
            Assert.True(reader.MoveNext());
            Assert.Equal(ChatOutputHtmlModel.PublicationOperationLimit, prepared);
            cancellation.Cancel();
        }
        Assert.Throws<OperationCanceledException>(() => reader.MoveNext());
        Assert.Equal(initiallyCancelled ? 0 : ChatOutputHtmlModel.PublicationOperationLimit, prepared);
        Assert.Equal(initiallyCancelled ? 0 : 1, disposed);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChangedOrdinaryContent_PreparesOnlyABoundedWindowUntilItsPublicationRetires(
        bool virtualHistory, bool replace)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, virtualHistory ? 2001 : 1).Select(index => Message($"initial-{index}")));
        var sink = new StreamingSink();
        using var model = new ChatOutputHtmlModel(source, [], () => true, sink);
        try
        {
            await model.HistoryLoaded;
            await model.DrainHistoryAsync();
            if (replace) source[^1] = Message(StreamingSink.Probe);
            else source.Add(Message(StreamingSink.Probe));
            var drained = model.DrainHistoryAsync();
            await sink.FirstPublication.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(drained.IsCompleted);
            Assert.InRange(sink.Prepared, 1, ChatOutputHtmlModel.PublicationOperationLimit);
            Assert.Equal(0, sink.Retired);
            sink.Release.TrySetResult();
            await drained;
            Assert.True(sink.Started > 0);
            Assert.Equal(sink.Started * StreamingSink.PartCount, sink.Prepared);
            Assert.Equal(sink.Prepared, sink.Retired);
            Assert.Equal(sink.Started, sink.Disposed);
            Assert.InRange(sink.Peak, 1, ChatOutputHtmlModel.PublicationOperationLimit);
            foreach (var stream in sink.Applied.GroupBy(part => part.Stream))
                Assert.Equal(Enumerable.Range(0, StreamingSink.PartCount), stream.Select(part => part.Index));
        }
        finally
        {
            sink.Release.TrySetResult();
            model.Dispose();
            await model.HistoryProjectionSettled;
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposalWhilePublicationIsHeld_DisposesTheIncompleteProducerWithoutPreparingItsTail(bool virtualHistory)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, virtualHistory ? 2001 : 1).Select(index => Message($"initial-{index}")));
        var sink = new StreamingSink();
        using var model = new ChatOutputHtmlModel(source, [], () => true, sink);
        try
        {
            await model.HistoryLoaded;
            source.Add(Message(StreamingSink.Probe));
            await sink.FirstPublication.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.InRange(sink.Prepared, 1, ChatOutputHtmlModel.PublicationOperationLimit);
            model.Dispose();
        }
        finally
        {
            sink.Release.TrySetResult();
            model.Dispose();
            await model.HistoryProjectionSettled;
        }
        Assert.Equal(sink.Started, sink.Disposed);
        Assert.Equal(sink.Applied.Count, sink.Retired);
        Assert.InRange(sink.Prepared, 1, ChatOutputHtmlModel.PublicationOperationLimit);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPublication_PreservesThePrimaryErrorAndDisposesItsIncompleteProducer(bool virtualHistory)
    {
        var source = new ObservableCollection<AgentChatHistoryItem>(
            Enumerable.Range(0, virtualHistory ? 2001 : 1).Select(index => Message($"initial-{index}")));
        var sink = new StreamingSink();
        using var model = new ChatOutputHtmlModel(source, [], () => true, sink);
        var observed = false;
        try
        {
            await model.HistoryLoaded;
            source.Add(Message(StreamingSink.Probe));
            var drained = model.DrainHistoryAsync();
            await sink.FirstPublication.Task.WaitAsync(TestContext.Current.CancellationToken);
            var original = new InvalidOperationException("Original prepared-stream publication failure.");
            sink.Release.TrySetException(original);
            Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => drained));
            Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => model.HistoryProjectionSettled));
            observed = true;
            Assert.Equal(sink.Started, sink.Disposed);
            Assert.Equal(sink.Applied.Count, sink.Retired);
            Assert.InRange(sink.Prepared, 1, ChatOutputHtmlModel.PublicationOperationLimit);
        }
        finally
        {
            sink.Release.TrySetResult();
            model.Dispose();
            if (!observed) await model.HistoryProjectionSettled;
        }
    }

    private static AgentChatHistoryItem Message(string text)
        => new() { Role = ChatRole.User, Contents = [new TextContent(text)] };

    private sealed class RetirementSink(Exception? error) : IChatOutputHtmlSink
    {
        internal int Retirements { get; private set; }
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content) { }
        public void RemoveContent(string path) { }
        public void ScrollToBottom() { }
        public Task RetirePreparedContentAsync()
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            this.Retirements++;
            return error is null ? Task.CompletedTask : Task.FromException(error);
        }
    }

    private sealed class StreamingSink : IChatOutputHtmlSink
    {
        internal const string Probe = "bounded-prepared-publication-probe";
        internal const int PartCount = 129;
        internal readonly TaskCompletionSource FirstPublication = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<(int Stream, int Index)> Applied = [];
        internal readonly List<string> WaitingPaths = [];
        private int prepared, retired, started, disposed, inBatch, peak;
        internal int Prepared => Volatile.Read(ref this.prepared);
        internal int Retired => Volatile.Read(ref this.retired);
        internal int Started => Volatile.Read(ref this.started);
        internal int Disposed => Volatile.Read(ref this.disposed);
        internal int Peak => Volatile.Read(ref this.peak);
        internal bool RemovedAfterCompletePublication { get; private set; }

        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            if (path.StartsWith("waiting-", StringComparison.Ordinal) || path == "retry-after-capacity")
                this.WaitingPaths.Add(path);
        }
        public void RemoveContent(string path)
        {
            if (path == "legacy-remove-after-publication")
                this.RemovedAfterCompletePublication = this.Prepared == PartCount && this.Retired == PartCount;
        }
        public void ScrollToBottom() { }

        public IEnumerable<ChatOutputPreparedMutation> PrepareUpdateParts(
            string path, ChatOutputUpdateLocation location, string content)
        {
            if (!content.Contains(Probe, StringComparison.Ordinal))
            {
                yield return new(() => this.UpdateContent(path, location, content), content.Length * 6L);
                yield break;
            }
            var stream = Interlocked.Increment(ref this.started);
            try
            {
                for (var index = 0; index < PartCount; index++)
                {
                    Assert.False(Dispatcher.UIThread.CheckAccess());
                    var prepared = Interlocked.Increment(ref this.prepared);
                    this.peak = Math.Max(this.peak, prepared - this.Retired);
                    var part = index;
                    yield return new(() =>
                    {
                        Assert.True(Dispatcher.UIThread.CheckAccess());
                        this.Applied.Add((stream, part));
                        this.inBatch++;
                    }, 2048);
                }
            }
            finally { Interlocked.Increment(ref this.disposed); }
        }

        public Task EndBatchAsync()
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            var count = this.inBatch;
            this.inBatch = 0;
            return count == 0 ? Task.CompletedTask : this.RetireAsync(count);
        }

        private async Task RetireAsync(int count)
        {
            this.FirstPublication.TrySetResult();
            try { await this.Release.Task; }
            finally { Interlocked.Add(ref this.retired, count); }
        }
    }
}
