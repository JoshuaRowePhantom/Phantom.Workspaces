using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Llm.Remote;

internal sealed class CanonicalControlRecoverySlots(MessageChannelRecoveryBank bankKind = MessageChannelRecoveryBank.Read)
{
    private readonly MessageChannelRecoveryBank bank = bankKind;
    private readonly SemaphoreSlim capacity = new(8, 8);
    private readonly System.Collections.Concurrent.ConcurrentQueue<int> available = new(Enumerable.Range(0, 8));
    private readonly long[] generations = new long[8];

    internal async Task<Lease> RentAsync(Guid scopeId, CancellationToken cancellationToken)
    {
        await this.capacity.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!this.available.TryDequeue(out var slot))
            throw new InvalidOperationException("Recovery slot accounting is inconsistent.");
        return new(this, scopeId, slot);
    }

    internal sealed class Lease(CanonicalControlRecoverySlots owner, Guid scopeId, int slot) : IDisposable
    {
        private bool retired = true;
        internal MessageChannelRecoveryTicket Next(Guid allocation)
        {
            if (!this.retired) throw new InvalidOperationException("The previous recovery allocation is not retired.");
            this.retired = false;
            return new(scopeId, slot, checked(++owner.generations[slot]), allocation, owner.bank);
        }

        internal void Confirm() => this.retired = true;
        public void Dispose()
        {
            if (!this.retired) return;
            owner.available.Enqueue(slot);
            owner.capacity.Release();
        }
    }
}
