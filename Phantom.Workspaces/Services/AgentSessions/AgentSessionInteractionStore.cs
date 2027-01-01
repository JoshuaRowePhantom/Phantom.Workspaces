using System.Text.Json;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Services.AgentSessions;

internal sealed class AgentSessionInteractionStore
{
    private readonly object gate = new();
    private readonly Entry?[] entries = new Entry?[8];
    private readonly SemaphoreSlim[] encoders = [new(1, 1), new(1, 1)];
    private readonly AgentSessionInteractionByteBudget[] budgets = [new(), new()];
    private readonly ProjectionOwnershipAccounting[] prepared = [new(), new()];
    internal ProjectionOwnershipSnapshot[] PreparedOwnership => this.prepared.Select(bank => bank.Snapshot).ToArray();
    private readonly Lazy<Task> retirement;
    private int activeRequests;
    private TaskCompletionSource requestsIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool closed;

    internal AgentSessionInteractionStore() => this.retirement = new(this.RetireAsync);

    internal async Task<AgentSessionInteractionPage> RequestAsync(string operation,
        AgentSessionInteractionRequest request, AgentSessionCommand command,
        Func<Task<AgentSessionInteractionOutcome>> execute, CancellationToken lifetime, CancellationToken wait)
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.closed, this);
            if (this.activeRequests++ == 0)
                this.requestsIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try { return await this.RequestCoreAsync(operation, request, command, execute, lifetime, wait).ConfigureAwait(false); }
        finally
        {
            lock (this.gate)
                if (--this.activeRequests == 0) this.requestsIdle.TrySetResult();
        }
    }

    private async Task<AgentSessionInteractionPage> RequestCoreAsync(string operation,
        AgentSessionInteractionRequest request, AgentSessionCommand command,
        Func<Task<AgentSessionInteractionOutcome>> execute, CancellationToken lifetime, CancellationToken wait)
    {
        var binding = AgentSessionInteractionControl.Fingerprint(request.Session, command);
        var urgent = command is InterruptCommand;
        var prepare = false;
        Entry entry;
        lock (this.gate)
        {
            entry = this.entries.FirstOrDefault(value => value?.CommandId == command.CommandId)!;
            if (operation is "execute-agent-interaction" or "reconcile-agent-interaction")
            {
                if (request.Offset != 0 || operation == "execute-agent-interaction" && request.Nonce != Guid.Empty)
                    throw new RemoteAgentProtocolException("Interaction execution has unexpected result authority.");
                if (entry is null)
                {
                    var first = urgent ? 6 : 0;
                    var count = urgent ? 2 : 6;
                    var slot = Enumerable.Range(first, count).FirstOrDefault(
                        index => this.entries[index] is null or { Acknowledged: true }, -1);
                    if (slot < 0) throw new RemoteAgentProtocolException("Interaction ownership capacity is full.");
                    entry = new(command.CommandId, command.CorrelationId, command.RuntimeEpoch,
                        request.Session.AttachmentGenerationId, binding);
                    this.entries[slot] = entry;
                    // Publish ownership before execution, including synchronously reentrant commands.
                    prepare = true;
                }
            }
            else if (entry is null || request.Nonce == Guid.Empty || request.Nonce != entry.Nonce)
                throw new RemoteAgentProtocolException("Interaction result authority is unavailable.");
            if (entry.Binding != binding)
                throw new RemoteAgentProtocolException("Interaction identity was reused with another immutable request.");
        }
        if (prepare) _ = this.PrepareAsync(entry, urgent ? 1 : 0, execute, lifetime);
        await entry.Ready.Task.WaitAsync(wait).ConfigureAwait(false);
        lock (this.gate)
        {
            if (operation == "ack-agent-interaction")
            {
                if (request.Offset != entry.Length)
                    throw new RemoteAgentProtocolException("Interaction application acknowledgement has the wrong frontier.");
                entry.Acknowledged = true;
                entry.Body = [];
                entry.Reservation?.Dispose();
                entry.Reservation = null;
                entry.PreparedOwnership?.Dispose();
                entry.PreparedOwnership = null;
                return Page(entry, request, entry.Length, [], acknowledged: true);
            }
            if (operation == "reconcile-agent-interaction" && entry.Acknowledged)
                return Page(entry, request, entry.Length, [], acknowledged: true);
            if (entry.Acknowledged || request.Offset < 0 || request.Offset >= entry.Length)
                throw new RemoteAgentProtocolException("Interaction result is retired or its position is invalid.");
            var length = Math.Min(AgentSessionInteractionControl.PageByteLimit, entry.Length - request.Offset);
            return Page(entry, request, request.Offset, entry.Body.AsSpan(request.Offset, length).ToArray());
        }
    }

    private static AgentSessionInteractionPage Page(Entry entry, AgentSessionInteractionRequest request,
        int offset, byte[] data, bool acknowledged = false)
        => new(entry.CommandId, entry.CorrelationId, entry.Epoch,
            (request.DeliverySession ?? request.Session).AttachmentGenerationId,
            entry.Nonce, entry.Length, offset, data, acknowledged);

    private async Task PrepareAsync(Entry entry, int bank, Func<Task<AgentSessionInteractionOutcome>> execute,
        CancellationToken lifetime)
    {
        try
        {
            var result = await execute().ConfigureAwait(false);
            await this.encoders[bank].WaitAsync(lifetime).ConfigureAwait(false);
            try
            {
                // One encoder may prepare one indivisible result beyond the retained-byte
                // budget. Further encoding waits; wire pages themselves have a fixed limit.
                await this.budgets[bank].WaitForRoomAsync(lifetime).ConfigureAwait(false);
                var body = JsonSerializer.SerializeToUtf8Bytes(result, AgentSessionProtocolCodec.Options);
                var ownership = this.prepared[bank].Rent(1, body.Length);
                try
                {
                    var reservation = await this.budgets[bank].RentAsync(body.Length, lifetime).ConfigureAwait(false);
                    lock (this.gate)
                    {
                        entry.Reservation = reservation;
                        entry.Body = body;
                        entry.Length = body.Length;
                        entry.PreparedOwnership = ownership;
                    }
                }
                catch { ownership.Dispose(); throw; }
            }
            finally { this.encoders[bank].Release(); }
            entry.Ready.TrySetResult();
        }
        catch (Exception error) { entry.Ready.TrySetException(error); }
    }

    internal Task DisposeAsync() => this.retirement.Value;

    private async Task RetireAsync()
    {
        Task requests;
        lock (this.gate)
        {
            this.closed = true;
            requests = this.activeRequests == 0 ? Task.CompletedTask : this.requestsIdle.Task;
        }
        await requests.ConfigureAwait(false);
        Entry[] owned;
        lock (this.gate) owned = this.entries.OfType<Entry>().ToArray();
        var drain = Task.WhenAll(owned.Select(entry => entry.Ready.Task));
        try { await drain.ConfigureAwait(false); }
        catch when (drain.Exception is { InnerExceptions.Count: > 1 }) { throw drain.Exception; }
        finally
        {
            lock (this.gate)
                foreach (var entry in owned)
                {
                    entry.Body = [];
                    entry.Reservation?.Dispose();
                    entry.Reservation = null;
                    entry.PreparedOwnership?.Dispose();
                    entry.PreparedOwnership = null;
                }
        }
    }

    private sealed class Entry(Guid commandId, Guid correlationId, RuntimeEpoch epoch, Guid generation, string binding)
    {
        internal Guid CommandId { get; } = commandId;
        internal Guid CorrelationId { get; } = correlationId;
        internal RuntimeEpoch Epoch { get; } = epoch;
        internal Guid Generation { get; } = generation;
        internal string Binding { get; } = binding;
        internal Guid Nonce { get; } = Guid.NewGuid();
        internal byte[] Body { get; set; } = [];
        internal int Length { get; set; }
        internal bool Acknowledged { get; set; }
        internal IDisposable? Reservation { get; set; }
        internal IDisposable? PreparedOwnership { get; set; }
        internal TaskCompletionSource Ready { get; } = NewReady();

        private static TaskCompletionSource NewReady()
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = ready.Task.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return ready;
        }
    }
}
