namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

/// <summary>
/// An ordered publication credit. Acquire before materializing derived output; producers
/// return lazy bounded parts from their immutable source, not a queued complete payload.
/// </summary>
public sealed class ChatOutputPublicationWriter : IAsyncDisposable
{
    private readonly Func<Func<IChatOutputHtmlSink, IEnumerable<ChatOutputPreparedMutation>>, Task> publish;
    private readonly TaskCompletionSource completion;
    private readonly Task retirement;
    private Exception? failure;
    private int disposed;
    private int publishing;

    internal ChatOutputPublicationWriter(
        Func<Func<IChatOutputHtmlSink, IEnumerable<ChatOutputPreparedMutation>>, Task> publish,
        TaskCompletionSource completion, Task retirement)
    {
        this.publish = publish;
        this.completion = completion;
        this.retirement = retirement;
    }

    public async Task PublishAsync(Func<IChatOutputHtmlSink, IEnumerable<ChatOutputPreparedMutation>> producer)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed) != 0, this);
        if (Interlocked.Exchange(ref this.publishing, 1) != 0)
            throw new InvalidOperationException("An owned publication already has a producer.");
        try { await this.publish(producer).ConfigureAwait(false); }
        catch (Exception error) { this.failure = error; throw; }
        finally { Volatile.Write(ref this.publishing, 0); }
    }

    public Task UpdateContentAsync(string path, ChatOutputUpdateLocation location, string ownedContent)
        => this.PublishAsync(sink => sink.PrepareUpdateParts(path, location, ownedContent));

    public Task PatchToolContentAsync(ChatOutputToolContentPatch ownedPatch)
        => this.PublishAsync(sink => sink.PreparePatchParts(ownedPatch));

    public Task UpdateTextAsync(string path, ChatOutputUpdateLocation location, string elementId,
        IEnumerable<string> immutableSource)
        => this.PublishAsync(sink => sink.PrepareTextUpdateParts(path, location, elementId, immutableSource));

    public ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref this.publishing) != 0)
            throw new InvalidOperationException("Await the owned producer before returning its publication credit.");
        if (Interlocked.Exchange(ref this.disposed, 1) == 0)
        {
            if (this.failure is { } error) this.completion.TrySetException(error);
            else this.completion.TrySetResult();
        }
        return new ValueTask(this.retirement);
    }
}
