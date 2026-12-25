using System.Text.Json;

namespace Phantom.Workspaces.Transport;

public interface IChannelRecoveryControlClient
{
    bool SupportsRecoveryControl => true;
    /// <summary>Carrier input termination, independent of buffered messages; not an operation-drain receipt.</summary>
    Task<Exception?>? CarrierEnded => null;
    Task<JsonElement> RecoverAsync(Guid operationId, JsonElement request, CancellationToken cancellationToken);
}

public interface IChannelRecoveryControlListener
{
    Task<JsonElement?> OnRecoveryControlAsync(JsonElement request, IMessageChannel admittedChannel,
        CancellationToken cancellationToken);
}

public sealed class ChannelAdmissionCreditRejectedException(string message) : TransportException(message);

public sealed class MainDeliveryCreditCarrierEndedException : TransportException
{
    internal MainDeliveryCreditCarrierEndedException()
        : base("The exact MAIN credit exchange was refused because its carrier admission ended.") { }
}

public sealed class MainDeliveryCreditCarrierLostException : TransportException
{
    internal MainDeliveryCreditCarrierLostException(IMessageChannel carrier, AggregateException failures)
        : base("MAIN credit delivery failed after its local send owners drained; no allocation retirement is implied.", failures)
        => this.Carrier = carrier;

    public IMessageChannel Carrier { get; }
    public bool ContainsExchangeFailure(Exception failure)
        => this.InnerException is AggregateException failures &&
            failures.Flatten().InnerExceptions.Any(error => ReferenceEquals(error, failure));
}

internal sealed class MainDeliveryCreditWriteLostException(
    string channelId, Guid operationId, Exception failure)
    : TransportException("An attachment-bound MAIN credit write lost its physical carrier.", failure)
{
    internal string ChannelId { get; } = channelId;
    internal Guid OperationId { get; } = operationId;
}

internal sealed class PhysicalControlWriteInterruptedException(Exception failure)
    : TransportException("The physical CONTROL write was interrupted.", failure);

internal enum ChannelRecoveryControlBank { Recovery, DeliveryCredit, Interaction, Interrupt }

internal sealed record ChannelRecoveryControlRequest(Guid OperationId, JsonElement Request)
{
    internal static bool IsAttachmentDeliveryCredit(JsonElement request)
        => Bank(request) == ChannelRecoveryControlBank.DeliveryCredit &&
            request.TryGetProperty("attachment-bound", out var bound) && bound.ValueKind == JsonValueKind.True;

    internal static ChannelRecoveryControlBank Bank(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("type", out var type))
            return ChannelRecoveryControlBank.Recovery;
        if (type.GetString() == "ack-agent-main-delivery") return ChannelRecoveryControlBank.DeliveryCredit;
        if (type.GetString() is "execute-agent-interaction" or "reconcile-agent-interaction" or
            "read-agent-interaction" or "ack-agent-interaction")
            return request.TryGetProperty("interrupt", out var urgent) && urgent.ValueKind == JsonValueKind.True
                ? ChannelRecoveryControlBank.Interrupt : ChannelRecoveryControlBank.Interaction;
        return ChannelRecoveryControlBank.Recovery;
    }

    internal static int Limit(ChannelRecoveryControlBank bank) => bank switch
    {
        ChannelRecoveryControlBank.Interaction => 6,
        ChannelRecoveryControlBank.Interrupt => 2,
        _ => 8,
    };
}
internal sealed record ChannelRecoveryControlReply(Guid OperationId, JsonElement? Result, string? Error = null);

internal sealed class ChannelRecoveryControlClient
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, Pending> pending = [];
    private Exception? closed;

    internal async Task<JsonElement> RequestAsync(string channelId, Guid operationId, JsonElement request,
        Func<JsonElement, Task> send, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Pending owner;
        var admitted = false;
        lock (this.gate)
        {
            if (this.closed is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            if (operationId == Guid.Empty)
                throw new TransportException("Recovery control identity is missing.");
            if (this.pending.TryGetValue(operationId, out owner!))
            {
                if (!JsonElement.DeepEquals(owner.Request, request))
                    throw new TransportException("Recovery control identity was reused for another request.");
            }
            else
            {
                var bank = ChannelRecoveryControlRequest.Bank(request);
                if (this.pending.Values.Count(value => value.Bank == bank) == ChannelRecoveryControlRequest.Limit(bank))
                    throw bank == ChannelRecoveryControlBank.DeliveryCredit
                        ? new ChannelAdmissionCreditRejectedException("MAIN admission credit capacity is full.")
                        : new TransportException("Recovery control capacity is full.");
                owner = new(channelId, request);
                this.pending.Add(operationId, owner);
                admitted = true;
            }
        }
        if (admitted)
        {
            try
            {
                await send(JsonSerializer.SerializeToElement(new ChannelRecoveryControlRequest(operationId, request)))
                    .ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // The parent transport still owns any admitted server work. This does not
                // establish retirement of the allocation named by the control request.
                this.Fail(operationId, owner, error);
                throw;
            }
        }
        return await owner.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal void Receive(string channelId, JsonElement payload, Func<bool>? isCarrierAdmitted = null)
    {
        ChannelRecoveryControlReply reply;
        Pending owner;
        lock (this.gate)
        {
            // This masks an ended exchange carrier, not retirement of the command
            // or signed allocation it carried. Those owners still require authority.
            var admitted = isCarrierAdmitted?.Invoke() ?? true;
            if (!admitted && !this.pending.Values.Any(value => value.ChannelId == channelId)) return;
            reply = payload.Deserialize<ChannelRecoveryControlReply>()
                ?? throw new TransportException("Recovery control reply is missing.");
            if (!this.pending.TryGetValue(reply.OperationId, out owner!) || owner.ChannelId != channelId)
            {
                if (!admitted) return;
                throw new TransportException("Recovery control reply does not belong to its carrier.");
            }
            this.pending.Remove(reply.OperationId);
        }
        if (reply.Error == "main-credit-carrier-ended" && owner.DeliveryCredit && owner.AttachmentBound)
            owner.Completion.TrySetException(new MainDeliveryCreditCarrierEndedException());
        else if (reply.Error is not null)
            owner.Completion.TrySetException(owner.DeliveryCredit
                ? new ChannelAdmissionCreditRejectedException("MAIN admission credit was rejected.")
                : new TransportException("Recovery control could not be completed."));
        else if (reply.Result is { } result) owner.Completion.TrySetResult(result);
        else owner.Completion.TrySetException(new TransportException("Recovery control result is missing."));
    }

    internal void CloseAttachmentCarrier(string channelId, Exception error)
    {
        Pending[] owners;
        lock (this.gate)
        {
            // Generic recovery/credit retain their exact-ID rejoin contract.
            // Attachment-bound drivers separately retain their actual logical owners.
            var matches = this.pending.Where(value => value.Value.ChannelId == channelId &&
                value.Value.AttachmentBound).ToArray();
            owners = matches.Select(value => value.Value).ToArray();
            foreach (var match in matches) this.pending.Remove(match.Key);
        }
        foreach (var owner in owners) owner.Completion.TrySetException(error);
    }

    internal void Close(Exception error)
    {
        Pending[] owners;
        lock (this.gate)
        {
            this.closed ??= error;
            owners = this.pending.Values.ToArray();
            this.pending.Clear();
        }
        foreach (var owner in owners) owner.Completion.TrySetException(error);
    }

    private void Fail(Guid id, Pending owner, Exception error)
    {
        lock (this.gate)
            if (this.pending.GetValueOrDefault(id) == owner) this.pending.Remove(id);
        owner.Completion.TrySetException(error);
    }

    private sealed class Pending
    {
        internal Pending(string channelId, JsonElement request)
        {
            this.ChannelId = channelId;
            this.Request = request.Clone();
            _ = this.Completion.Task.ContinueWith(completed => _ = completed.Exception,
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        internal string ChannelId { get; }
        internal JsonElement Request { get; }
        internal ChannelRecoveryControlBank Bank => ChannelRecoveryControlRequest.Bank(this.Request);
        internal bool DeliveryCredit => this.Bank == ChannelRecoveryControlBank.DeliveryCredit;
        internal bool AttachmentBound => this.Bank is ChannelRecoveryControlBank.Interaction or ChannelRecoveryControlBank.Interrupt ||
            this.DeliveryCredit && this.Request.TryGetProperty("attachment-bound", out var bound) &&
            bound.ValueKind == JsonValueKind.True;
        internal TaskCompletionSource<JsonElement> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

internal sealed class ChannelRecoveryControlSends
{
    private readonly object gate = new();
    private Task writes = Task.CompletedTask;
    private bool closed;

    internal Task SendAsync(Func<Task> send)
        => this.Reserve().RunAsync(send);

    internal Reservation Reserve()
        => this.TryReserve(out var reservation) ? reservation! :
            throw new EndOfStreamException("The recovery carrier is retiring; no new CONTROL was sent.");

    internal bool TryReserve(out Reservation? reservation)
    {
        TaskCompletionSource completion;
        lock (this.gate)
        {
            if (this.closed)
            {
                reservation = null;
                return false;
            }
            if (this.writes.IsCompleted && !this.writes.IsCompletedSuccessfully)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(this.writes.Exception!).Throw();
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.writes = this.writes.IsCompletedSuccessfully
                ? completion.Task : Task.WhenAll(this.writes, completion.Task);
        }
        reservation = new(completion);
        return true;
    }

    internal sealed class Reservation(TaskCompletionSource completion)
    {
        private int started;
        internal Task RunAsync(Func<Task> send)
        {
            if (Interlocked.Exchange(ref this.started, 1) != 0)
                throw new InvalidOperationException("The admitted CONTROL send owner already started.");
            _ = ChannelRecoveryControlSends.RunAsync(send, completion);
            return completion.Task;
        }
    }

    internal Task Close()
    {
        lock (this.gate)
        {
            this.closed = true;
            return this.writes;
        }
    }

    internal static bool OnlyPhysicalCreditWritesFailed(Task writes)
        => writes.Exception is { } failure &&
            failure.Flatten().InnerExceptions is { Count: > 0 } errors &&
            errors.All(error => error is MainDeliveryCreditWriteLostException);

    internal static async Task DrainLocalOwnersAsync(Task writes)
    {
        try { await writes.ConfigureAwait(false); }
        catch (Exception) when (OnlyPhysicalCreditWritesFailed(writes))
        {
            // Each exact exchange still fails. Parent disposal joins local writers;
            // it does not acknowledge credit or retire a signed allocation.
        }
    }

    private static async Task RunAsync(Func<Task> send, TaskCompletionSource completion)
    {
        try { await send().ConfigureAwait(false); completion.TrySetResult(); }
        catch (Exception error) { completion.TrySetException(error); }
    }
}

internal sealed class ChannelRecoveryControlServer
{
    private readonly object gate = new();
    private readonly HashSet<Task> operations = [];
    private readonly HashSet<Task> deliveryCredits = [];
    private readonly HashSet<Task> interactions = [];
    private readonly HashSet<Task> interrupts = [];
    private readonly SemaphoreSlim interactionExecution = new(6, 6);
    private readonly SemaphoreSlim interruptExecution = new(2, 2);
    private readonly Lazy<Task> retirement;
    private bool closed;
    internal Func<Task>? BeforeOperationAsync { get; set; }

    internal ChannelRecoveryControlServer() => this.retirement = new(this.RetireAsync);

    internal bool Start(Func<Task> run, ChannelRecoveryControlBank kind = ChannelRecoveryControlBank.Recovery,
        ChannelRecoveryControlSends? deliveryReplies = null)
    {
        lock (this.gate)
        {
            var bank = kind switch
            {
                ChannelRecoveryControlBank.DeliveryCredit => this.deliveryCredits,
                ChannelRecoveryControlBank.Interaction => this.interactions,
                ChannelRecoveryControlBank.Interrupt => this.interrupts,
                _ => this.operations,
            };
            var execution = kind switch
            {
                ChannelRecoveryControlBank.Interaction => this.interactionExecution,
                ChannelRecoveryControlBank.Interrupt => this.interruptExecution,
                _ => null,
            };
            // A reply can be received before its send task drains. Keep that actual
            // owner, plus one bounded successor per client slot, without running it early.
            var limit = ChannelRecoveryControlRequest.Limit(kind) * (execution is null ? 1 : 2);
            if (this.closed || bank.Count >= limit)
                throw new TransportException("Recovery control admission is closed or full.");
            ChannelRecoveryControlSends.Reservation? reply = null;
            if (kind == ChannelRecoveryControlBank.DeliveryCredit && deliveryReplies is not null &&
                !deliveryReplies.TryReserve(out reply)) return false;
            async Task ExecuteAsync()
            {
                if (this.BeforeOperationAsync is { } beforeOperation) await beforeOperation().ConfigureAwait(false);
                if (execution is not null)
                {
                    await execution.WaitAsync().ConfigureAwait(false);
                    lock (this.gate)
                        if (this.closed) throw new EndOfStreamException("Queued interaction carrier retired before execution.");
                }
                await run().ConfigureAwait(false);
            }
            var operation = Task.Run(() => reply is null ? ExecuteAsync() : reply.RunAsync(ExecuteAsync));
            bank.Add(operation);
            _ = operation.ContinueWith(completed =>
            {
                lock (this.gate)
                {
                    if (completed.IsCompletedSuccessfully) bank.Remove(completed);
                    else _ = completed.Exception;
                }
                execution?.Release();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return true;
        }
    }

    internal Task DisposeAsync() => this.retirement.Value;

    internal Task DrainAsync()
    {
        lock (this.gate)
            return Task.WhenAll(this.operations.Concat(this.deliveryCredits).Concat(this.interactions).Concat(this.interrupts));
    }

    private async Task RetireAsync()
    {
        Task[] owned;
        lock (this.gate)
        {
            this.closed = true;
            owned = this.operations.Concat(this.deliveryCredits).Concat(this.interactions).Concat(this.interrupts).ToArray();
        }
        var drain = Task.WhenAll(owned);
        try { await drain.ConfigureAwait(false); }
        catch when (drain.Exception is { InnerExceptions.Count: > 1 }) { throw drain.Exception; }
        lock (this.gate)
        {
            this.operations.Clear(); this.deliveryCredits.Clear(); this.interactions.Clear(); this.interrupts.Clear();
        }
    }
}
