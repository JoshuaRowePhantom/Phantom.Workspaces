using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

namespace Phantom.Workspaces.Llm.Remote;

internal sealed record AgentSessionInteractionRequest(
    AgentSessionOpenRequest Session, JsonElement Command, Guid Nonce = default, int Offset = 0,
    AgentSessionOpenRequest? DeliverySession = null);

internal sealed record AgentSessionInteractionPage(
    Guid CommandId, Guid CorrelationId, RuntimeEpoch Epoch, Guid AttachmentGeneration,
    Guid Nonce, int Length, int Offset, byte[] Data, bool Acknowledged = false);

internal sealed record AgentSessionInteractionOutcome(
    CommandCompletedEvent? Completion = null, RemoteAgentOperationError? Error = null);

internal sealed class InteractionApplicationSupersededException()
    : Exception("The interaction's foreground attachment was superseded before application.");

internal static class AgentSessionInteractionControl
{
    internal const string Capability = "interaction-control";
    internal const int CommandByteLimit = 32 * 1024;
    internal const int PageByteLimit = 32 * 1024;

    internal static string Fingerprint(AgentSessionOpenRequest session, AgentSessionCommand command)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            AgentSessionProtocolCodec.SerializeOpen(session).GetRawText() + "\n" +
            AgentSessionProtocolCodec.SerializeCommand(command).GetRawText())));

    internal static bool Supports(AgentSessionCommand command) =>
        command is CreateQueueCommand or DeleteQueueCommand or EnqueueInputCommand or EditQueueItemCommand or
            RemoveQueueItemCommand or MoveQueueItemCommand or ConfigureQueueCommand or InterruptCommand;
}

// An oversized indivisible outcome is admitted alone, never alongside another outcome.
internal sealed class AgentSessionInteractionByteBudget
{
    internal const long Limit = 4 * 1024 * 1024;
    private readonly object gate = new();
    private TaskCompletionSource changed = NewSignal();
    private long bytes;
    private readonly ProjectionOwnershipAccounting ownership = new();
    internal ProjectionOwnershipSnapshot Ownership => this.ownership.Snapshot;
    internal long PendingBytes { get { lock (this.gate) return this.bytes; } }

    internal async Task WaitForRoomAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task wait;
            lock (this.gate)
            {
                if (this.bytes < Limit) return;
                wait = this.changed.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task<IDisposable> RentAsync(int length, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        while (true)
        {
            Task wait;
            lock (this.gate)
            {
                if (this.bytes == 0 || length <= Limit - this.bytes)
                {
                    this.bytes += length;
                    return new Reservation(this, length, this.ownership.Rent(1, length));
                }
                wait = this.changed.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Reservation(AgentSessionInteractionByteBudget owner, int length, IDisposable ownership) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.released, 1) != 0) return;
            TaskCompletionSource signal;
            lock (owner.gate)
            {
                owner.bytes -= length;
                ownership.Dispose();
                signal = owner.changed;
                owner.changed = NewSignal();
            }
            signal.TrySetResult();
        }
    }
}
