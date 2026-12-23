using System.Runtime.ExceptionServices;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Core.Tests;

internal sealed class LifecycleReceiverReader
{
    internal const string CleanupFaultsKey = "LifecycleReceiverCleanupFaults";
    private readonly IAsyncEnumerator<ChatResponseUpdate> enumerator;
    private Task<bool>? pending;

    private LifecycleReceiverReader(IAsyncEnumerator<ChatResponseUpdate> enumerator)
    {
        this.enumerator = enumerator;
    }

    internal ChatResponseUpdate Current => this.enumerator.Current;

    internal Task<bool> StartRead()
    {
        if (this.pending is not null)
            throw new InvalidOperationException("The preceding receiver read has not been observed.");
        return this.pending = this.enumerator.MoveNextAsync().AsTask();
    }

    internal async Task<bool> ObserveReadAsync()
    {
        var read = this.pending ?? throw new InvalidOperationException("No receiver read is owned.");
        try { return await read; }
        finally { this.pending = null; }
    }

    internal static async Task RunAsync(
        Func<CancellationToken, IAsyncEnumerator<ChatResponseUpdate>> createEnumerator,
        Func<LifecycleReceiverReader, Task> body)
    {
        using var cancellation = new CancellationTokenSource();
        var reader = new LifecycleReceiverReader(createEnumerator(cancellation.Token));
        ExceptionDispatchInfo? primary = null;
        try { await body(reader); }
        catch (Exception exception) { primary = ExceptionDispatchInfo.Capture(exception); }

        var cleanupFaults = new List<Exception>();
        if (reader.pending is { } pending)
        {
            if (!pending.IsCompleted)
            {
                try { cancellation.Cancel(); }
                catch (Exception exception) { cleanupFaults.Add(exception); }
            }
            try { await reader.ObserveReadAsync(); }
            catch (OperationCanceledException exception) when (
                cancellation.IsCancellationRequested && exception.CancellationToken == cancellation.Token)
            {
                // Cancellation requested by this owner is the expected way to join a pending read.
            }
            catch (Exception exception) { cleanupFaults.Add(exception); }
        }
        try { await reader.enumerator.DisposeAsync(); }
        catch (Exception exception) { cleanupFaults.Add(exception); }

        if (primary is not null)
        {
            if (cleanupFaults.Count != 0)
                primary.SourceException.Data[CleanupFaultsKey] = new AggregateException(cleanupFaults);
            primary.Throw();
        }
        if (cleanupFaults.Count == 1) ExceptionDispatchInfo.Capture(cleanupFaults[0]).Throw();
        if (cleanupFaults.Count > 1) throw new AggregateException(cleanupFaults);
    }
}
