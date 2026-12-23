namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

public sealed record ChatOutputToolContentPatch(
    string Path, string Occurrence, long Revision, string SummaryHtml, string BodyHtml, string? InspectorJson,
    string? PairSummaryHtml = null)
{
    public string? ExpectedDisplayPayload { get; init; }
    internal string? PreviousLiveCapture { get; init; }
    internal string? PromotedLiveCapture { get; init; }
    public string? DisplayFailureHtml { get; init; }
    internal long EstimatedBytes => (this.Path.Length + this.Occurrence.Length +
        this.SummaryHtml.Length + this.BodyHtml.Length + (this.InspectorJson?.Length ?? 0) +
        (this.PairSummaryHtml?.Length ?? 0) + (this.ExpectedDisplayPayload?.Length ?? 0) +
        (this.DisplayFailureHtml?.Length ?? 0) + (this.PreviousLiveCapture?.Length ?? 0) +
        (this.PromotedLiveCapture?.Length ?? 0)) * 6L + 128;
}

public sealed record ChatOutputContentMove(
    string Path, string Occurrence, string Destination, string DestinationOccurrence,
    string? Before = null, string? BeforeOccurrence = null)
{
    internal long EstimatedBytes => (this.Path.Length + this.Occurrence.Length + this.Destination.Length +
        this.DestinationOccurrence.Length + (this.Before?.Length ?? 0) + (this.BeforeOccurrence?.Length ?? 0)) * 6L + 128;
}

/// <summary>Where an <see cref="IChatOutputHtmlSink.UpdateContent"/> payload is placed relative to its target node.</summary>
public enum ChatOutputUpdateLocation
{
    /// <summary>Replace the target element's outer HTML with the payload.</summary>
    Replace,

    /// <summary>Insert the payload as the previous sibling of the target element.</summary>
    Before,

    /// <summary>Insert the payload as the next sibling of the target element.</summary>
    After,

    /// <summary>Append the payload as the last child of the target element (used for container nodes).</summary>
    Append,

    /// <summary>Insert the payload as the first child of the target element.</summary>
    Prepend,

    /// <summary>Updates only the retained owner's logical history position; content is a decimal index.</summary>
    HistoryPosition,

    /// <summary>Changes only the retained fragment's canonical contiguous disclosure owner.</summary>
    ToolSegmentOwner,
}

/// <summary>
/// Receives incremental HTML update operations produced by <see cref="ChatOutputHtmlModel"/>. The
/// browser-hosted renderer implements this by forwarding the operations to the page's JavaScript
/// update surface; tests implement it with a recorder to assert the produced operation sequence.
/// </summary>
public interface IChatOutputHtmlSink
{
    bool SupportsCanonicalSource => false;

    /// <summary>Updates the DOM by placing <paramref name="content"/> relative to <paramref name="path"/>.</summary>
    /// <param name="path">Element id (or container id for <see cref="ChatOutputUpdateLocation.Append"/>) to update.</param>
    /// <param name="location">Where to place the content relative to the target.</param>
    /// <param name="content">The HTML payload to insert.</param>
    /// <remarks>Synchronous queued surfaces reject unavailable/oversized admission explicitly;
    /// acquire an owned asynchronous publication before producing oversized derived content.</remarks>
    void UpdateContent(string path, ChatOutputUpdateLocation location, string content);

    /// <summary>Removes the element identified by <paramref name="path"/> from the DOM.</summary>
    void RemoveContent(string path);

    void PatchToolContent(ChatOutputToolContentPatch patch)
        => throw new NotSupportedException("This sink does not support retained tool-content patches.");

    void MoveContent(ChatOutputContentMove move)
        => throw new NotSupportedException("This sink does not support retained node moves.");

    void PatchActivity(ChatOutputActivityPatch patch) { }
    Action PrepareActivity(ChatOutputActivityPatch patch) => () => this.PatchActivity(patch);
    IEnumerable<ChatOutputPreparedMutation> PrepareActivityParts(ChatOutputActivityPatch patch)
        => [new(this.PrepareActivity(patch), patch.EstimatedBytes)];

    /// <summary>Requests that the page scroll to the bottom (honored only when scroll lock is enabled).</summary>
    void ScrollToBottom();

    /// <summary>Begins a batch of DOM operations for efficient coalesced delivery.</summary>
    void BeginBatch() { }

    /// <summary>Ends the current batch and flushes accumulated operations.</summary>
    void EndBatch() { }

    /// <summary>Ends the batch and retains publication ownership until the receiving surface acknowledges it.</summary>
    Task EndBatchAsync()
    {
        this.EndBatch();
        return Task.CompletedTask;
    }

    /// <summary>Prepares pure serialization off-thread; the returned action is owner-affine.</summary>
    Action PrepareUpdateContent(string path, ChatOutputUpdateLocation location, string content)
        => () => this.UpdateContent(path, location, content);

    IEnumerable<ChatOutputPreparedMutation> PrepareUpdateParts(string path, ChatOutputUpdateLocation location, string content)
        => [new(this.PrepareUpdateContent(path, location, content), content.Length * 6L)];

    IEnumerable<ChatOutputPreparedMutation> PrepareTextUpdateParts(string path, ChatOutputUpdateLocation location,
        string elementId, IEnumerable<string> text)
        => throw new NotSupportedException("This sink does not support source-streamed text publications.");

    IEnumerable<ChatOutputPreparedMutation> PrepareSourceParts(string path, ChatOutputUpdateLocation location,
        IEnumerable<ChatOutputSourceOperation> source)
        => throw new NotSupportedException("This sink does not support canonical tree publications.");

    Action PrepareRemoveContent(string path) => () => this.RemoveContent(path);

    Action PreparePatchToolContent(ChatOutputToolContentPatch patch) => () => this.PatchToolContent(patch);

    IEnumerable<ChatOutputPreparedMutation> PreparePatchParts(ChatOutputToolContentPatch patch)
        => [new(this.PreparePatchToolContent(patch), patch.EstimatedBytes)];

    Action PrepareMoveContent(ChatOutputContentMove move) => () => this.MoveContent(move);

    /// <summary>Retires incomplete receiver state after preparation fails or is cancelled.</summary>
    Task RetirePreparedContentAsync() => Task.CompletedTask;
}

public sealed record ChatOutputPreparedMutation(Action Apply, long Bytes)
{
    internal static async Task RetireAfterFailureAsync(IChatOutputHtmlSink sink, Exception primary)
    {
        try
        {
            Task? retirement = null;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                () => { retirement = sink.RetirePreparedContentAsync(); });
            await retirement!.ConfigureAwait(false);
        }
        catch (Exception cleanup)
        {
            if (!ReferenceEquals(primary, cleanup))
                throw new AggregateException("Prepared chat publication and receiver retirement failed.", primary, cleanup);
        }
    }

    internal static IEnumerable<ChatOutputPreparedMutation> ReadParts(
        IEnumerable<IEnumerable<ChatOutputPreparedMutation>> publications, CancellationToken cancellation)
    {
        foreach (var parts in publications)
        {
            cancellation.ThrowIfCancellationRequested();
            using var producer = parts.GetEnumerator();
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!producer.MoveNext()) break;
                yield return producer.Current;
            }
        }
    }
}
