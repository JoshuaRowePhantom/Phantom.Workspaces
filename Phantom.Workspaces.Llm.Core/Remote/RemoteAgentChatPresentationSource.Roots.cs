using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm.Remote;

internal sealed class RemoteAgentChatPresentationSource : IAgentChatPresentationSource, IAgentChatPresentationSubscription, IAgentToolBodySource
{
    public IAgentToolBodyOwner RetainToolBodyOwner(
        AgentToolBodyPublicationObserver? publications = null, bool referencesOnly = false)
        => this.client.ToolBodies.RetainToolBodyOwner(publications, referencesOnly);
    internal Task DrainToolBodyReferencesAsync() => this.client.ToolBodies.DrainReferencesAsync();
    private readonly RemoteAgentSessionClient client;
    private readonly Func<RemoteHistoryPromotion, AgentChatHistoryItem, AgentChatHistoryPromotion> resolvePromotion;
    private readonly Func<AgentCanonicalHistoryPromotion, AgentChatHistoryItem, AgentChatHistoryPromotion?> resolveReplayPromotion;
    private readonly Func<Action, Task> dispatchReplay;
    private readonly object gate = new();
    private readonly List<RemoteAgentChatPresentationSubscription> roots = [];
    private readonly List<Acquisition> acquisitions = [];
    private RemoteAgentChatPresentationSubscription current;
    private Acquisition? opening;
    private Task? disposal;

    private sealed class Acquisition(long generation, Guid allocation, RuntimeEpoch epoch)
    {
        private readonly object gate = new();
        private Task? stopping;
        internal long Generation { get; } = generation;
        internal Guid Allocation { get; } = allocation;
        internal RuntimeEpoch Epoch { get; } = epoch;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal TaskCompletionSource<RemoteAgentChatPresentationSubscription> Ready { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Driver { get; set; } = Task.CompletedTask;

        internal bool IsStopped => this.stopping?.IsCompletedSuccessfully == true;
        internal Task StopAsync()
        {
            lock (this.gate) return this.stopping ??= this.StopCoreAsync();
        }
        private async Task StopCoreAsync()
        {
            await this.Cancellation.CancelAsync().ConfigureAwait(false);
            try { await this.Driver.ConfigureAwait(false); }
            catch (OperationCanceledException) when (this.Cancellation.IsCancellationRequested) { }
            finally { this.Cancellation.Dispose(); }
        }
    }

    internal RemoteAgentChatPresentationSource(RemoteAgentSessionClient client,
        RemoteDisplayHistoryBinding binding,
        Func<RemoteHistoryPromotion, AgentChatHistoryItem, AgentChatHistoryPromotion> resolvePromotion,
        Func<AgentCanonicalHistoryPromotion, AgentChatHistoryItem, AgentChatHistoryPromotion?> resolveReplayPromotion,
        Func<Action, Task> dispatchReplay)
    {
        this.client = client;
        this.resolvePromotion = resolvePromotion;
        this.resolveReplayPromotion = resolveReplayPromotion;
        this.dispatchReplay = dispatchReplay;
        this.current = new(client, binding, resolvePromotion, resolveReplayPromotion, dispatchReplay);
        this.roots.Add(this.current);
        this.client.ObserveDisplayGeneration(binding.DisplayGeneration);
    }

    public AgentDisplayHistorySnapshot Snapshot { get { lock (this.gate) return this.current.Snapshot; } }
    public Task<Exception> Failure { get { lock (this.gate) return this.current.Failure; } }
    internal void Fail(Exception error) { lock (this.gate) this.current.Fail(error); }
    internal void Accept(AgentChatPresentationSource.Append change) { lock (this.gate) this.current.Accept(change); }
    internal Task WaitForCapacityAsync() { lock (this.gate) return this.current.WaitForCapacityAsync(); }
    internal Task Recovery { get { lock (this.gate) return this.current.Recovery; } }
    internal Func<Task> CaptureRecoveryRetirement()
    {
        lock (this.gate) return this.current.CaptureRecoveryRetirement();
    }
    internal Task RetireRecoveryAsync()
    {
        RemoteAgentChatPresentationSubscription root;
        lock (this.gate) root = this.current;
        return root.RetireRecoveryAsync();
    }
    internal AgentCanonicalDisplayResume? CaptureResume() { lock (this.gate) return this.current.CaptureResume(); }
    internal Task WaitForAppliedCursorAsync(AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken)
    {
        lock (this.gate) return this.current.WaitForAppliedCursorAsync(cursor, cancellationToken);
    }

    internal static AgentChatPresentationSource.Row Decode(RemoteDisplayHistoryRow row,
        Func<RemoteHistoryPromotion, AgentChatHistoryItem, AgentChatHistoryPromotion> resolvePromotion)
        => RemoteAgentChatPresentationSubscription.Decode(row, resolvePromotion);

    internal void Bind(RemoteDisplayHistoryBinding binding)
    {
        lock (this.gate)
        {
            if (this.disposal is not null)
            {
                if (this.acquisitions.Any(value => value.Generation == binding.DisplayGeneration &&
                    value.Allocation == binding.AllocationId)) return; // Its ticket already has a cleanup owner.
                throw new ObjectDisposedException(nameof(RemoteAgentChatPresentationSource));
            }
            this.client.ObserveDisplayGeneration(binding.DisplayGeneration);
            if (this.current.Snapshot == binding.Snapshot)
            {
                if (binding.ResumeThrough is not null) this.current.Rebind(binding);
                return;
            }
            var acquisition = this.opening;
            if (acquisition is null || acquisition.Generation != binding.DisplayGeneration ||
                acquisition.Allocation != binding.AllocationId)
            {
                this.current.Fail(new RemoteAgentProtocolException(
                    "Canonical replay coverage was replaced; the retained display remains incomplete."));
                return;
            }
            var next = new RemoteAgentChatPresentationSubscription(this.client, binding, this.resolvePromotion, this.resolveReplayPromotion,
                this.dispatchReplay,
                acquisition.StopAsync);
            this.current = next;
            this.roots.RemoveAll(root => root.IsRetired);
            this.acquisitions.RemoveAll(value => value.IsStopped);
            this.roots.Add(next);
            this.opening = null;
            this.client.ObserveDisplayGeneration(binding.DisplayGeneration);
            acquisition.Ready.TrySetResult(next);
        }
    }

    public Task<IAgentChatPresentationSubscription> SubscribeAsync(
        Action<AgentChatPresentationSource.Append> accept, CancellationToken cancellationToken,
        Func<Task>? capacity = null)
    {
        Acquisition acquisition;
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposal is not null, this);
            if (!this.current.IsDisposed)
                return this.current.SubscribeAsync(accept, cancellationToken, capacity);
            if (this.opening is not null)
                throw new InvalidOperationException("Another display generation is already opening.");
            var ticket = this.client.AllocateDisplayRoot();
            this.opening = acquisition = new(ticket.Generation, ticket.Allocation, ticket.Epoch);
            this.acquisitions.Add(acquisition);
            acquisition.Driver = Task.Run(() => this.AcquireAsync(acquisition));
            ProjectionCompletion.ObserveFault(acquisition.Driver);
        }
        return this.CompleteSubscribeAsync(acquisition, accept, cancellationToken, capacity);
    }

    private async Task<IAgentChatPresentationSubscription> CompleteSubscribeAsync(Acquisition acquisition,
        Action<AgentChatPresentationSource.Append> accept, CancellationToken cancellationToken, Func<Task>? capacity)
    {
        try
        {
            // The descriptor admits the consumer before a potentially backpressured command ACK.
            var root = await acquisition.Ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await root.SubscribeAsync(accept, cancellationToken, capacity).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await acquisition.StopAsync().ConfigureAwait(false);
            await this.client.ReleaseDisplayRootAsync(acquisition.Generation, acquisition.Allocation,
                acquisition.Epoch).ConfigureAwait(false);
            lock (this.gate)
                if (ReferenceEquals(this.opening, acquisition)) this.opening = null;
            throw;
        }
    }

    private async Task AcquireAsync(Acquisition acquisition)
    {
        try
        {
            if (!await this.client.AcquireDisplayRootAsync(acquisition.Generation, acquisition.Allocation,
                acquisition.Epoch, acquisition.Cancellation.Token).ConfigureAwait(false))
                throw new NotSupportedException("The runtime has no canonical display source.");
        }
        catch (OperationCanceledException) when (acquisition.Cancellation.IsCancellationRequested)
        {
            acquisition.Ready.TrySetCanceled(acquisition.Cancellation.Token);
            throw;
        }
        catch (Exception error)
        {
            acquisition.Ready.TrySetException(error);
            lock (this.gate)
            {
                if (ReferenceEquals(this.opening, acquisition)) this.opening = null;
                else this.current.Fail(error);
            }
            throw;
        }
    }

    public (int Index, AgentChatPresentationSource.Row Row)[] ActivePromotions(IEnumerable<AgentChatRunningItem> owners)
    {
        lock (this.gate) return this.current.ActivePromotions(owners);
    }
    public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(ReadMessagesRequest request,
        CancellationToken cancellationToken = default)
    {
        lock (this.gate) return this.current.OpenDisplayHistoryAsync(request, cancellationToken);
    }
    public ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request,
        CancellationToken cancellationToken = default)
    {
        lock (this.gate) return this.current.ReadDisplayHistoryAsync(request, cancellationToken);
    }
    public ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request,
        CancellationToken cancellationToken = default)
    {
        lock (this.gate) return this.current.ReadDisplayToolPayloadAsync(request, cancellationToken);
    }
    internal Task<AgentCanonicalHistoryChange[]> ReadCanonicalChangesAsync(
        ReadCanonicalDisplayChanges request, CancellationToken cancellationToken)
    {
        lock (this.gate) return this.current.ReadCanonicalChangesAsync(request, cancellationToken);
    }
    public ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        lock (this.gate) return this.current.ReleaseDisplayHistoryAsync(snapshot, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        lock (this.gate) return new(this.disposal ??= this.DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        var retirement = this.roots.Select(root => root.DisposeAsync().AsTask()).ToList();
        foreach (var acquisition in this.acquisitions) retirement.Add(this.RetireAllocationAsync(acquisition));
        try { await Task.WhenAll(retirement).ConfigureAwait(false); }
        finally
        {
            foreach (var acquisition in this.acquisitions) acquisition.Cancellation.Dispose();
        }
    }

    private async Task RetireAllocationAsync(Acquisition acquisition)
    {
        await acquisition.StopAsync().ConfigureAwait(false);
        if (this.client.OwnsDisplayRoot(acquisition.Epoch))
            await this.client.ReleaseDisplayRootAsync(acquisition.Generation, acquisition.Allocation,
                acquisition.Epoch).ConfigureAwait(false);
    }
}
