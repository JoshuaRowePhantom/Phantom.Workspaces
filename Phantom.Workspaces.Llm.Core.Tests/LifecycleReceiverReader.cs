using System.Runtime.ExceptionServices;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Core.Tests;

internal sealed class LifecycleReceiverReader(IAsyncEnumerator<ChatResponseUpdate> enumerator)
{
    internal const string CleanupFaultsKey = "LifecycleReceiverCleanupFaults";
    private Task<bool>? pending;

    internal Task<bool> StartRead()
    {
        if (this.pending is not null)
            throw new InvalidOperationException("The preceding receiver read has not been observed.");
        return this.pending = enumerator.MoveNextAsync().AsTask();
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
        var enumerator = createEnumerator(cancellation.Token);
        var reader = new LifecycleReceiverReader(enumerator);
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
                // Only cancellation initiated by this owner is expected during cleanup.
            }
            catch (Exception exception) { cleanupFaults.Add(exception); }
        }
        try { await enumerator.DisposeAsync(); }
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
