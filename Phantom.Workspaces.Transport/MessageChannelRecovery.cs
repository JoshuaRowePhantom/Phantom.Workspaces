using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace Phantom.Workspaces.Transport;

public interface IMessageChannelRecoveryServer
{
    MessageChannelRecoveryRegistry? RecoveryRegistry { get; }
    bool SupportsRecoveryControl => false;
}

public interface ICompletingMessageChannelLease : IAsyncDisposable
{
    Task Completion { get; }
}

public interface IRetirementResponseMessageChannelLease : ICompletingMessageChannelLease
{
    JsonElement? RetirementResponse { get; }
}

public interface IMessageChannelRecoveryClient
{
    void MaskRetiringMessages();
    void ConfirmRetirement(MessageChannelRecoveryTicket ticket, MessageChannelRecoveryReceipt receipt);
}

public sealed class RecoverableChannelOpenException(
    Exception original, IMessageChannel channel) : TransportException(
        "A recoverable channel open requires authoritative retirement.", original)
{
    public IMessageChannel Channel { get; } = channel;
}

public sealed record MessageChannelRecoveryTicket(
    [property: JsonPropertyName("scope-id")] Guid ScopeId,
    [property: JsonPropertyName("slot")] int Slot,
    [property: JsonPropertyName("generation")] long Generation,
    [property: JsonPropertyName("allocation-id")] Guid AllocationId,
    [property: JsonPropertyName("bank"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    MessageChannelRecoveryBank Bank = MessageChannelRecoveryBank.Read)
{
    public const string RequestProperty = "transport-recovery-ticket";
    internal static bool IsRetirementQuery(JsonElement request)
        => request.ValueKind == JsonValueKind.Object &&
            request.TryGetProperty("transport-retirement-query", out var value) &&
            value.ValueKind == JsonValueKind.True;

    internal static MessageChannelRecoveryTicket? Read(JsonElement request)
        => request.ValueKind == JsonValueKind.Object && request.TryGetProperty(RequestProperty, out var value)
            ? value.Deserialize<MessageChannelRecoveryTicket>() ??
                throw new TransportException("A recovery allocation ticket is missing.")
            : null;
}

[JsonConverter(typeof(JsonStringEnumConverter<MessageChannelRecoveryBank>))]
public enum MessageChannelRecoveryBank
{
    [JsonStringEnumMemberName("read")] Read,
    [JsonStringEnumMemberName("query")] Query,
}

public sealed record MessageChannelRecoveryReceipt(
    [property: JsonPropertyName("ticket")] MessageChannelRecoveryTicket Ticket,
    [property: JsonPropertyName("retired-through")] long RetiredThrough)
{
    [JsonPropertyName("scope-retired")]
    public bool ScopeRetired { get; init; }
}

public sealed record MessageChannelRecoveryAuthority(long Sequence, string Proof);

public sealed class MessageChannelRecoveryAuthorityException()
    : TransportException("The issued retirement authority is unavailable or does not match.");

public sealed class MessageChannelRecoveryRegistry
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, MessageChannelRecoveryScope> scopes = [];
    private readonly byte[] signingKey = RandomNumberGenerator.GetBytes(32);
    private long issued;

    internal int ActiveScopeCount { get { lock (this.gate) return this.scopes.Count; } }

    public MessageChannelRecoveryScope CreateScope()
    {
        lock (this.gate)
        {
            var id = Guid.NewGuid();
            var sequence = checked(++this.issued);
            var scope = new MessageChannelRecoveryScope(id, value =>
            {
                lock (this.gate) this.scopes.Remove(value.Id);
            }, binding => new(sequence, this.Sign(id, sequence, binding)));
            this.scopes.Add(scope.Id, scope);
            return scope;
        }
    }

    public MessageChannelRecoveryScope GetScope(Guid id)
    {
        lock (this.gate)
            return this.scopes.GetValueOrDefault(id) ??
                throw new TransportException("The recovery authority is unavailable.");
    }

    public Task<MessageChannelRecoveryReceipt> RetireAsync(
        MessageChannelRecoveryAuthority authority, string binding,
        MessageChannelRecoveryTicket ticket, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MessageChannelRecoveryScope.ValidateTicket(ticket.ScopeId, ticket);
        var scope = this.VerifiedScope(authority, binding, ticket);
        return scope is not null ? scope.RetireAsync(ticket, cancellationToken)
            : Task.FromResult(new MessageChannelRecoveryReceipt(ticket, ticket.Generation) { ScopeRetired = true });
    }

    public void VerifyAuthority(MessageChannelRecoveryAuthority authority, string binding,
        MessageChannelRecoveryTicket ticket) => _ = this.VerifiedScope(authority, binding, ticket);

    private MessageChannelRecoveryScope? VerifiedScope(MessageChannelRecoveryAuthority authority, string binding,
        MessageChannelRecoveryTicket ticket)
    {
        MessageChannelRecoveryScope.ValidateTicket(ticket.ScopeId, ticket);
        lock (this.gate)
        {
            if (authority.Sequence <= 0 || authority.Sequence > this.issued ||
                authority.Proof is not { Length: 64 } ||
                !CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(authority.Proof),
                    Encoding.ASCII.GetBytes(this.Sign(ticket.ScopeId, authority.Sequence, binding))))
                throw new MessageChannelRecoveryAuthorityException();
            return this.scopes.GetValueOrDefault(ticket.ScopeId);
        }
    }

    private string Sign(Guid id, long sequence, string binding)
        => Convert.ToHexString(HMACSHA256.HashData(this.signingKey,
            JsonSerializer.SerializeToUtf8Bytes(new { Scope = id, Sequence = sequence, Binding = binding })));
}

public sealed class MessageChannelRecoveryScope : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Slot[] slots = Enumerable.Range(0, 8).Select(_ => new Slot()).ToArray();
    private readonly Slot[] queries = Enumerable.Range(0, 8).Select(_ => new Slot()).ToArray();
    private readonly Action<MessageChannelRecoveryScope> remove;
    private readonly Lazy<Task> retirement;
    private readonly Func<string, MessageChannelRecoveryAuthority> issueAuthority;
    private bool closed;
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal MessageChannelRecoveryScope(Guid id, Action<MessageChannelRecoveryScope> remove,
        Func<string, MessageChannelRecoveryAuthority> issueAuthority)
    {
        this.Id = id;
        this.remove = remove;
        this.issueAuthority = issueAuthority;
        this.retirement = new(this.RetireScopeAsync);
    }

    public Guid Id { get; }
    public MessageChannelRecoveryAuthority CreateRetirementAuthority(string binding) => this.issueAuthority(binding);

    internal void Admit(MessageChannelRecoveryTicket ticket, Func<Task> retire)
    {
        lock (this.gate)
        {
            var slot = this.Validate(ticket);
            if (this.closed || ticket.Generation <= slot.RetiredThrough || slot.Owner is not null)
                throw new TransportException("The recovery allocation is fenced or already admitted.");
            slot.Owner = new(ticket, new(() => Task.Run(retire)));
        }
    }

    public async Task<MessageChannelRecoveryReceipt> RetireAsync(
        MessageChannelRecoveryTicket ticket, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task retirement;
        lock (this.gate)
        {
            var slot = this.Validate(ticket);
            if (ticket.Generation <= slot.RetiredThrough)
            {
                this.RecordRequestedRetirement(slot, ticket.Generation);
                return this.CreateReceiptUnderLock(ticket, slot.RetiredThrough);
            }
            if (slot.Owner is { } owner)
            {
                if (owner.Ticket != ticket)
                    throw new TransportException("The recovery ticket does not own this slot.");
                retirement = this.RetireOwnerAsync(slot, owner);
            }
            else
            {
                // Fence a not-yet-received open before acknowledging it. Each slot retains
                // a monotonic watermark, not an unbounded collection of old channel GUIDs.
                slot.RetiredThrough = ticket.Generation;
                this.RecordRequestedRetirement(slot, ticket.Generation);
                return this.CreateReceiptUnderLock(ticket, slot.RetiredThrough);
            }
        }
        await retirement.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (this.gate)
        {
            this.RecordRequestedRetirement(this.Validate(ticket), ticket.Generation);
            return this.CreateReceiptUnderLock(ticket, ticket.Generation);
        }
    }

    private MessageChannelRecoveryReceipt CreateReceiptUnderLock(MessageChannelRecoveryTicket ticket, long through)
        => new(ticket, through)
        {
            ScopeRetired = this.closed && this.slots.Concat(this.queries)
                .All(slot => slot.Owner is null && slot.Failure is null),
        };

    public ValueTask DisposeAsync() => new(this.retirement.Value);

    public async Task DisposeAfterRequestedRetirementsAsync(IReadOnlyCollection<MessageChannelRecoveryTicket> reads)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(reads.Count, this.slots.Length);
        var admitted = reads.ToArray();
        lock (this.gate)
            foreach (var ticket in admitted)
            {
                this.Validate(ticket);
                if (ticket.Bank != MessageChannelRecoveryBank.Read)
                    throw new TransportException("Graceful recovery retirement requires admitted read allocations.");
            }
        while (true)
        {
            Task progress;
            lock (this.gate)
            {
                var failures = this.slots.Concat(this.queries).Select(slot => slot.Failure).OfType<Exception>().ToArray();
                if (failures.Length == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures[0]);
                if (failures.Length > 1) throw new AggregateException("Recovery owners have not retired.", failures);
                if (admitted.All(ticket => this.slots[ticket.Slot].RequestedThrough >= ticket.Generation) &&
                    this.slots.All(slot => slot.Owner is null) && this.queries.All(slot => slot.Owner is null))
                {
                    this.closed = true;
                    break;
                }
                progress = this.changed.Task;
            }
            await progress.ConfigureAwait(false);
        }
        await this.DisposeAsync().ConfigureAwait(false);
    }

    private void RecordRequestedRetirement(Slot slot, long generation)
    {
        slot.RequestedThrough = Math.Max(slot.RequestedThrough, generation);
        this.SignalChanged();
    }

    private void SignalChanged()
    {
        var previous = this.changed;
        this.changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }

    internal void RecordRetirement(MessageChannelRecoveryTicket ticket, Exception? failure)
    {
        lock (this.gate)
        {
            var slot = this.Validate(ticket);
            if (ticket.Generation <= slot.RetiredThrough) return;
            if (slot.Owner?.Ticket != ticket)
                throw new TransportException("The drained allocation does not own its recovery slot.");
            if (failure is not null)
            {
                slot.Failure = failure;
                this.SignalChanged();
                return;
            }
            slot.RetiredThrough = ticket.Generation;
            slot.Owner = null;
            this.SignalChanged();
        }
    }

    private async Task RetireOwnerAsync(Slot slot, Owner owner)
    {
        try { await owner.Retirement.Value.ConfigureAwait(false); }
        catch (Exception failure)
        {
            lock (this.gate)
            {
                slot.Failure = failure;
                this.SignalChanged();
            }
            throw;
        }
        lock (this.gate)
        {
            if (!ReferenceEquals(slot.Owner, owner)) return;
            slot.RetiredThrough = owner.Ticket.Generation;
            slot.Owner = null;
            this.SignalChanged();
        }
    }

    private async Task RetireScopeAsync()
    {
        Task[] retiring;
        lock (this.gate)
        {
            this.closed = true;
            retiring = this.slots.Concat(this.queries).Select(slot => slot.Owner is { } owner
                ? this.RetireOwnerAsync(slot, owner) : Task.CompletedTask).ToArray();
        }
        var drain = Task.WhenAll(retiring);
        try { await drain.ConfigureAwait(false); }
        catch when (drain.Exception is { InnerExceptions.Count: > 1 }) { throw drain.Exception; }
        this.remove(this);
    }

    private Slot Validate(MessageChannelRecoveryTicket ticket)
    {
        ValidateTicket(this.Id, ticket);
        return (ticket.Bank == MessageChannelRecoveryBank.Query ? this.queries : this.slots)[ticket.Slot];
    }

    internal static void ValidateTicket(Guid scopeId, MessageChannelRecoveryTicket ticket)
    {
        if (scopeId == Guid.Empty || ticket.ScopeId != scopeId || ticket.AllocationId == Guid.Empty ||
            !Enum.IsDefined(ticket.Bank) ||
            ticket.Slot is < 0 or >= 8 || ticket.Generation <= 0)
            throw new TransportException("The recovery allocation ticket is invalid.");
    }

    private sealed class Slot
    {
        internal long RetiredThrough;
        internal long RequestedThrough;
        internal Exception? Failure;
        internal Owner? Owner;
    }

    private sealed record Owner(MessageChannelRecoveryTicket Ticket, Lazy<Task> Retirement);
}
