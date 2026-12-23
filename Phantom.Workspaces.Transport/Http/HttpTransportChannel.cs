using System.Text.Json;
using System.Threading.Channels;

namespace Phantom.Workspaces.Transport.Http;

internal sealed class HttpTransportChannel : IMessageChannel, IMessageChannelRecoveryClient, IChannelRecoveryControlClient
{
    private readonly Channel<JsonElement> inbound = Channel.CreateUnbounded<JsonElement>();
    private readonly HttpTransport transport;
    private readonly string channelId;
    private readonly AcknowledgedChannelLifetime? lifetime;
    private int retiring;
    private int transportEnded;
    private readonly bool retirementQuery;
    private readonly object controlGate = new();
    private readonly ChannelRecoveryControlSends controlSends = new();
    private int recoveryRetired;
    private Task? disposal;
    private readonly TaskCompletionSource<Exception?> carrierEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal HttpTransportChannel(HttpTransport transport, string channelId, bool acknowledged = false,
        bool retirementQuery = false)
    {
        this.transport = transport;
        this.channelId = channelId;
        this.retirementQuery = retirementQuery;
        if (acknowledged)
        {
            this.inbound = Channel.CreateBounded<JsonElement>(4);
            this.lifetime = new(() => transport.SendChannelCloseAsync(channelId, CancellationToken.None, acknowledged: true),
                () => transport.ReleaseAcknowledgedChannel(channelId, this, retirementQuery));
        }
    }

    internal bool IsAcknowledged => this.lifetime is not null;
    internal Guid? OpenCorrelationId { get; init; }
    internal bool IsRecoveryRetired => Volatile.Read(ref this.recoveryRetired) != 0;
    internal bool IsRecoveryAdmitted => !this.carrierEnded.Task.IsCompleted && !this.IsRecoveryRetired;
    public Task<Exception?> CarrierEnded => this.carrierEnded.Task;
    public Task<JsonElement> RecoverAsync(Guid operationId, JsonElement request, CancellationToken cancellationToken)
        => this.transport.RecoverAsync(this.channelId, operationId, request, cancellationToken, this.controlSends.SendAsync);
    public void MaskRetiringMessages()
    {
        Interlocked.Exchange(ref this.retiring, 1);
        this.inbound.Writer.TryComplete();
    }

    public void ConfirmRetirement(MessageChannelRecoveryTicket ticket, MessageChannelRecoveryReceipt receipt)
    {
        if (receipt.Ticket != ticket || receipt.RetiredThrough < ticket.Generation ||
            ticket.AllocationId.ToString("D") != this.channelId || this.lifetime is null)
            throw new TransportException("A recovery receipt belongs to a different allocation.");
        this.lifetime.ConfirmAuthority();
    }

    public ChannelWriter<JsonElement> Writer => new ForwardingWriter(transport, channelId);

    public ChannelReader<JsonElement> Reader => this.inbound.Reader;

    public ValueTask ReceiveAsync(JsonElement payload)
    {
        if (Volatile.Read(ref this.retiring) != 0) return ValueTask.CompletedTask;
        if (this.inbound.Writer.TryWrite(payload.Clone())) return ValueTask.CompletedTask;
        if (Volatile.Read(ref this.retiring) != 0) return ValueTask.CompletedTask;
        return ValueTask.FromException(new TransportException("The channel receive capacity was exceeded or closed."));
    }

    public void Complete(Exception? exception = null)
    {
        this.carrierEnded.TrySetResult(exception);
        this.inbound.Writer.TryComplete(exception);
        if (exception is not null) this.lifetime?.Complete(exception);
    }

    internal void CompleteTransport(Exception error)
    {
        Volatile.Write(ref this.transportEnded, 1);
        this.Complete(error);
    }

    internal async ValueTask RetiredAsync(Exception? error, JsonElement? response)
    {
        this.lifetime?.Complete(error);
        if (error is not null) this.inbound.Writer.TryComplete(error);
        else if (response is { } result) await this.ReceiveAsync(result).ConfigureAwait(false);
        else if (this.retirementQuery) this.inbound.Writer.TryComplete();
    }
    internal void ReceiveOpenError(Exception error) => this.inbound.Writer.TryComplete(error);

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        Task writes;
        lock (this.controlGate)
        {
            if (this.disposal is not null) return new(this.disposal);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.disposal = completion.Task;
            Interlocked.Exchange(ref this.retiring, 1);
            writes = this.controlSends.Close();
        }
        this.Complete();
        _ = this.RetireAsync(writes, completion);
        return new(completion.Task);
    }

    internal Task CloseControlAdmission() => this.controlSends.Close();

    private async Task RetireAsync(Task writes, TaskCompletionSource completion)
    {
        List<Exception> failures = [];
        try { await writes.ConfigureAwait(false); }
        catch (Exception error)
        {
            failures.Add(this.lifetime is null && ChannelRecoveryControlSends.OnlyPhysicalCreditWritesFailed(writes)
                ? new MainDeliveryCreditCarrierLostException(this, writes.Exception!)
                : writes.Exception ?? error);
        }
        // A dead physical transport needs no ordinary close write. Acknowledged
        // allocations still require their actual retirement receipt, never EOF.
        try
        {
            if (this.lifetime is { } lifetime) await lifetime.RetireAsync().ConfigureAwait(false);
            else if (Volatile.Read(ref this.transportEnded) == 0 &&
                !ChannelRecoveryControlSends.OnlyPhysicalCreditWritesFailed(writes))
                await this.transport.SendChannelCloseAsync(this.channelId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) { failures.Add(error); }
        Volatile.Write(ref this.recoveryRetired, 1);
        this.transport.EndRecoveryCarrier(this.channelId, this);
        if (failures.Count == 0) completion.TrySetResult();
        else if (failures.Count == 1) completion.TrySetException(failures[0]);
        else completion.TrySetException(new AggregateException("HTTP carrier retirement failed.", failures));
    }

    private sealed class ForwardingWriter(HttpTransport transport, string channelId) : ChannelWriter<JsonElement>
    {
        public override bool TryWrite(JsonElement item)
        {
            _ = this.WriteAsync(item);
            return true;
        }

        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);

        public override async ValueTask WriteAsync(JsonElement item, CancellationToken cancellationToken = default)
            => await transport.SendChannelMessageAsync(channelId, item, cancellationToken).ConfigureAwait(false);
    }
}
