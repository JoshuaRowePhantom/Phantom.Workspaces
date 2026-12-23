using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Services.AgentSessions;

// The runtime publication budget owns queued and sent entries until application admission.
// The initial replay cut is one bounded, indivisible entry, before all staged live entries.
internal sealed class AgentSessionMainDeliveryLedger(Guid attachmentGeneration,
    ProjectionOwnershipAccounting? sharedOwnership = null)
{
    private readonly object gate = new();
    private readonly Guid nonce = Guid.NewGuid();
    private readonly SortedDictionary<long, TaskCompletionSource> pending = new()
    {
        [1] = ProjectionCompletion.Create(),
    };
    private readonly TaskCompletionSource initialWritten = ProjectionCompletion.Create();
    private long issued = 1;
    private long acknowledged;
    private Exception? failure;
    private bool initialPrepared;
    private readonly ProjectionOwnershipAccounting ownership = sharedOwnership ?? new();
    internal ProjectionOwnershipSnapshot Ownership => this.ownership.Snapshot;

    internal (AgentSessionServerFrame[] Frames, Task Admission) PrepareInitial(AgentSessionServerFrame[] frames)
    {
        lock (this.gate)
        {
            this.ThrowIfFailed();
            if (this.initialPrepared || frames.Length is < 1 or > 4097)
                throw new RemoteAgentProtocolException("MAIN initial delivery cut is invalid.");
            this.initialPrepared = true;
            var stamped = frames.Select((frame, index) => frame with
            {
                MainDelivery = new(this.nonce, attachmentGeneration, 1, index, frames.Length),
            }).ToArray();
            var admitted = Task.WhenAll(this.initialWritten.Task, this.pending[1].Task);
            this.Track(stamped, admitted);
            return (stamped, admitted);
        }
    }

    internal (AgentSessionServerFrame Frame, Task Admission) Issue(AgentSessionServerFrame frame, Task written)
    {
        lock (this.gate)
        {
            this.ThrowIfFailed();
            if (this.pending.Count >= 4098)
                throw new RemoteAgentProtocolException("MAIN admission ledger capacity was exceeded.");
            var ordinal = ++this.issued;
            var completion = ProjectionCompletion.Create();
            this.pending.Add(ordinal, completion);
            var stamped = frame with { MainDelivery = new(this.nonce, attachmentGeneration, ordinal, 0, 1) };
            var admitted = Task.WhenAll(written, completion.Task);
            this.Track([stamped], admitted);
            return (stamped, admitted);
        }
    }

    internal void InitialWritesCompleted() => this.initialWritten.TrySetResult();

    internal AgentSessionMainDeliveryReceipt Acknowledge(Guid nonce, long through)
    {
        lock (this.gate)
        {
            this.ThrowIfFailed();
            if (nonce != this.nonce || through <= 0 || through > this.issued || !this.initialPrepared)
                throw new RemoteAgentProtocolException("MAIN admission acknowledgement does not name issued delivery.");
            if (through <= this.acknowledged) return new(this.nonce, through);
            while (this.pending.Count > 0 && this.pending.First().Key <= through)
            {
                var entry = this.pending.First();
                this.pending.Remove(entry.Key);
                entry.Value.TrySetResult();
            }
            this.acknowledged = through;
            return new(this.nonce, through);
        }
    }

    internal void Abort(Exception error)
    {
        lock (this.gate)
        {
            this.failure ??= error;
            this.initialWritten.TrySetException(this.failure);
            foreach (var completion in this.pending.Values) completion.TrySetException(this.failure);
            this.pending.Clear();
        }
    }

    private void ThrowIfFailed()
    {
        if (this.failure is { } error)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }

    private void Track(AgentSessionServerFrame[] frames, Task admitted)
    {
        var reservation = this.ownership.Rent(frames.Length, frames.Sum(frame =>
            (long)System.Text.Encoding.UTF8.GetByteCount(AgentSessionProtocolCodec.SerializeFrame(frame).GetRawText())));
        _ = admitted.ContinueWith(completed =>
        {
            _ = completed.Exception;
            reservation.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
