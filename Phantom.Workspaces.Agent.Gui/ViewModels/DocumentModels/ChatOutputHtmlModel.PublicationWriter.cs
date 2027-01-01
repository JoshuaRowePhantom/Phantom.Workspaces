using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

public sealed partial class ChatOutputHtmlModel
{
    private async Task PublishDecorationsAsync(Func<Action<IChatOutputHtmlSink>> capture)
    {
        await using var writer = await this.AcquireSinkPublicationAsync();
        // Keep the notification's foreground context for the immutable source cut.
        // Only frozen inputs cross to the worker and survive native receipts.
        var render = capture();
        await writer.PublishAsync(sink => CaptureDecorationParts(sink, render));
    }

    private static IEnumerable<ChatOutputPreparedMutation> CaptureDecorationParts(
        IChatOutputHtmlSink sink, Action<IChatOutputHtmlSink> render)
    {
        var captured = new DecorationSink(sink);
        render(captured);
        foreach (var parts in captured.Parts)
            foreach (var part in parts) yield return part;
    }

    private sealed class DecorationSink(IChatOutputHtmlSink sink) : IChatOutputHtmlSink, IChatOutputSourceSink
    {
        public bool SupportsCanonicalSource => sink.SupportsCanonicalSource;
        internal readonly List<IEnumerable<ChatOutputPreparedMutation>> Parts = [];
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => this.Parts.Add(sink.PrepareUpdateParts(path, location, content));
        public void RemoveContent(string path)
            => this.Parts.Add([new(sink.PrepareRemoveContent(path), path.Length * 6L)]);
        public void ScrollToBottom() => this.Parts.Add([new(sink.ScrollToBottom, 0)]);
        public void UpdateSource(string path, ChatOutputUpdateLocation location, IEnumerable<ChatOutputSourceOperation> source)
            => this.Parts.Add(sink.PrepareSourceParts(path, location, source));
    }

    public async Task PublishSinkAsync(Func<IChatOutputHtmlSink, IEnumerable<ChatOutputPreparedMutation>> producer,
        CancellationToken cancellationToken = default)
    {
        await using var writer = await this.AcquireSinkPublicationAsync(cancellationToken);
        await writer.PublishAsync(producer);
    }

    public async Task<ChatOutputPublicationWriter> AcquireSinkPublicationAsync(CancellationToken cancellationToken = default)
    {
        var completion = NewCompletion();
        Task previous;
        Task retirement;
        lock (this.gate)
        {
            if (this.failure is { } error)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            this.cancellation.Token.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            if (this.pendingSinkRecords >= PendingRecordLimit)
                throw new InvalidOperationException("Chat output publication credit capacity exceeded.");
            previous = this.sinkPublications;
            this.pendingSinkRecords++;
            this.sinkPublications = retirement = RetireCreditAsync();
            ProjectionCompletion.ObserveFault(this.sinkPublications);
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, this.cancellation.Token);
            await previous.WaitAsync(linked.Token).ConfigureAwait(false);
            await PublishPartsAsync(null).ConfigureAwait(false);
            return new ChatOutputPublicationWriter(PublishPartsAsync, completion, retirement);
        }
        catch
        {
            completion.TrySetResult();
            throw;
        }

        async Task RetireCreditAsync()
        {
            try
            {
                await previous.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
                await completion.Task.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (this.gate) this.pendingSinkRecords--;
            }
        }

        async Task PublishPartsAsync(Func<IChatOutputHtmlSink, IEnumerable<ChatOutputPreparedMutation>>? producer)
        {
            var applied = NewCompletion();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, this.cancellation.Token);
            while (true)
            {
                Task capacity;
                lock (this.gate)
                {
                    if (this.failure is { } error)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
                    linked.Token.ThrowIfCancellationRequested();
                    if (!this.IsActive)
                        throw new OperationCanceledException("The output owner has retired.");
                    if (this.outstandingBytes < PendingByteLimit && this.outstandingRecords < PendingRecordLimit)
                    {
                        this.Enqueue(() =>
                        {
                            if (producer is not null) this.publications.Add(new(BoundedParts(producer(this.sink))));
                        }, 0,
                            acknowledge: () => applied.TrySetResult(),
                            reject: error => applied.TrySetException(error));
                        break;
                    }
                    capacity = this.capacity.Task;
                }
                await capacity.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            try { await applied.Task.WaitAsync(linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (linked.IsCancellationRequested && producer is not null)
            {
                this.Dispose();
                await this.worker.ConfigureAwait(false);
                throw;
            }
        }
    }

    private static IEnumerable<ChatOutputPreparedMutation> BoundedParts(IEnumerable<ChatOutputPreparedMutation> parts)
    {
        foreach (var part in parts)
        {
            if (part.Bytes < 0 || part.Bytes > PublicationByteLimit)
                throw new InvalidDataException("An owned structural producer exceeded its prepared part bound.");
            yield return part;
        }
    }
}
