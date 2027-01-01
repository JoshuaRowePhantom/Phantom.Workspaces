using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace Phantom.Workspaces.Transport;

internal sealed class AcknowledgedChannelLifetime
{
    internal const string RequestProperty = "transport-acknowledged-lifetime";
    internal const string RetiredFrame = "channel-retired";
    private readonly TaskCompletionSource<Exception?> retired = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lazy<Task> retirement;
    private readonly Action release;
    private int released;
    private int authorityConfirmed;

    internal AcknowledgedChannelLifetime(Func<Task> close, Action release)
    {
        this.release = release;
        this.retirement = new(async () =>
        {
            if (Volatile.Read(ref this.authorityConfirmed) != 0) { this.Release(); return; }
            if (!this.retired.Task.IsCompleted) await close().ConfigureAwait(false);
            var failure = await this.retired.Task.ConfigureAwait(false);
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            this.Release();
        });
    }

    internal void ConfirmAuthority()
    {
        Volatile.Write(ref this.authorityConfirmed, 1);
        this.retired.TrySetResult(null);
        this.Release();
    }

    private void Release()
    {
        if (Interlocked.Exchange(ref this.released, 1) == 0) this.release();
    }

    internal static bool IsRequested(JsonElement request)
        => request.ValueKind == JsonValueKind.Object
            && request.TryGetProperty(RequestProperty, out var value) && value.ValueKind == JsonValueKind.True;

    internal Task RetireAsync() => this.retirement.Value;

    internal void Complete(Exception? error = null) => this.retired.TrySetResult(error);
}

internal sealed class AcknowledgedServerChannels
{
    private const int Capacity = 8;
    private readonly object gate = new();
    private readonly Dictionary<string, Allocation> allocations = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim readCapacity = new(Capacity, Capacity);
    private readonly SemaphoreSlim queryCapacity = new(Capacity, Capacity);
    private readonly Lazy<Task> retirement;
    private bool disposed;

    internal AcknowledgedServerChannels()
    {
        this.retirement = new(this.RetireAsync);
    }

    internal bool TryOpen(string id, IMessageChannel channel, Action complete, Func<JsonElement, ValueTask> receive,
        Func<CancellationToken, Task<IAsyncDisposable?>> open,
        Func<Exception?, JsonElement?, Task> sendRetired,
        MessageChannelRecoveryScope? recoveryScope = null, MessageChannelRecoveryTicket? recoveryTicket = null,
        bool retirementQuery = false)
    {
        Allocation allocation;
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (this.allocations.ContainsKey(id)) throw new TransportException("A channel allocation identifier was reused.");
            if (recoveryTicket is null &&
                this.allocations.Values.Count(owner => owner.IsRetirementQuery == retirementQuery) >= Capacity) return false;
            allocation = new(channel, complete, receive, open, sendRetired,
                recoveryTicket is null ? null : error => recoveryScope!.RecordRetirement(recoveryTicket, error),
                retirementQuery ? this.queryCapacity : this.readCapacity);
            allocation.IsRetirementQuery = retirementQuery;
            try
            {
                if (recoveryTicket is not null)
                    (recoveryScope ?? throw new TransportException("Recovery authority is missing."))
                        .Admit(recoveryTicket, allocation.RetireOwnerAsync);
            }
            catch
            {
                allocation.AbandonUnstarted();
                throw;
            }
            this.allocations.Add(id, allocation);
        }
        allocation.Start(error =>
        {
            if (error is not null) return;
            lock (this.gate)
                if (this.allocations.GetValueOrDefault(id) == allocation) this.allocations.Remove(id);
        });
        return true;
    }

    internal async ValueTask<bool> ReceiveAsync(string id, JsonElement payload)
    {
        Allocation? allocation;
        lock (this.gate) allocation = this.allocations.GetValueOrDefault(id);
        if (allocation is null) return false;
        await allocation.Receive(payload).ConfigureAwait(false);
        return true;
    }

    internal bool RequestClose(string id)
    {
        Allocation? allocation;
        lock (this.gate) allocation = this.allocations.GetValueOrDefault(id);
        if (allocation is null) return false;
        allocation.RequestStop();
        return true;
    }

    internal Task DisposeAsync() => this.retirement.Value;

    private async Task RetireAsync()
    {
        Allocation[] owners;
        lock (this.gate)
        {
            this.disposed = true;
            owners = this.allocations.Values.ToArray();
        }
        var drains = owners.Select(owner => owner.RetireAsync()).ToArray();
        try { await Task.WhenAll(drains).ConfigureAwait(false); }
        catch
        {
            throw new AggregateException("Channel allocations could not be retired.",
                drains.Where(drain => drain.Exception is not null).SelectMany(drain => drain.Exception!.InnerExceptions));
        }
        lock (this.gate) this.allocations.Clear();
        this.readCapacity.Dispose();
        this.queryCapacity.Dispose();
    }

    private sealed class Allocation
    {
        private readonly Action complete;
        private readonly Func<CancellationToken, Task<IAsyncDisposable?>> open;
        private readonly Func<Exception?, JsonElement?, Task> sendRetired;
        private readonly Action<Exception?>? ownerRetired;
        private readonly CancellationTokenSource cancellation = new();
        private readonly TaskCompletionSource stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Exception?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Exception?> ownerDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lazy<Task> cancel;
        private readonly Lazy<Task> retirement;

        internal Allocation(IMessageChannel channel, Action complete, Func<JsonElement, ValueTask> receive,
            Func<CancellationToken, Task<IAsyncDisposable?>> open,
            Func<Exception?, JsonElement?, Task> sendRetired,
            Action<Exception?>? ownerRetired, SemaphoreSlim capacity)
        {
            this.Channel = channel;
            this.complete = complete;
            this.Receive = receive;
            this.open = open;
            this.sendRetired = sendRetired;
            this.ownerRetired = ownerRetired;
            this.capacity = capacity;
            this.cancel = new(() => this.cancellation.CancelAsync());
            this.retirement = new(this.StopAsync);
        }

        internal IMessageChannel Channel { get; }
        private readonly SemaphoreSlim capacity;
        internal bool IsRetirementQuery { get; set; }
        internal Func<JsonElement, ValueTask> Receive { get; }
        internal void Start(Action<Exception?> completed) => _ = this.RunAsync(completed);
        internal Task RetireAsync() => this.retirement.Value;
        internal void AbandonUnstarted() { this.complete(); this.cancellation.Dispose(); }
        internal async Task RetireOwnerAsync()
        {
            this.RequestStop();
            if (await this.ownerDrained.Task.ConfigureAwait(false) is { } failure)
                ExceptionDispatchInfo.Capture(failure).Throw();
        }
        internal void RequestStop()
        {
            this.stop.TrySetResult();
            _ = this.cancel.Value;
        }

        private async Task StopAsync()
        {
            this.stop.TrySetResult();
            List<Exception> errors = [];
            try { await this.cancel.Value.ConfigureAwait(false); }
            catch (Exception error) { errors.Add(error); }
            var failure = await this.completion.Task.ConfigureAwait(false);
            if (failure is not null && !errors.Contains(failure)) errors.Add(failure);
            Throw(errors);
        }

        private async Task RunAsync(Action<Exception?> completed)
        {
            List<Exception> errors = [];
            IAsyncDisposable? owner = null;
            var admitted = false;
            try
            {
                // Queue under the existing scope's slot ownership, never on the transport read loop.
                await this.capacity.WaitAsync(this.cancellation.Token).ConfigureAwait(false);
                admitted = true;
                owner = await this.open(this.cancellation.Token).ConfigureAwait(false);
                if (owner is ICompletingMessageChannelLease completing)
                    await Task.WhenAny(this.stop.Task, completing.Completion).ConfigureAwait(false);
                else if (owner is not null)
                    await this.stop.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (error.CancellationToken == this.cancellation.Token
                && this.cancellation.IsCancellationRequested) { }
            catch (Exception error) { errors.Add(error); }
            finally
            {
                try { this.complete(); }
                catch (Exception error) { errors.Add(error); }
                try { await this.cancel.Value.ConfigureAwait(false); }
                catch (Exception error) { errors.Add(error); }
                if (owner is not null)
                {
                    try { await owner.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { errors.Add(error); }
                }
                var failure = Combine(errors);
                try { this.ownerRetired?.Invoke(failure); }
                catch (Exception error) { errors.Add(error); failure = Combine(errors); }
                this.ownerDrained.TrySetResult(failure);
                // Deferred results and their allocation ACK share one frame, only after
                // the listener owner has actually drained and released its registration.
                try
                {
                    await this.sendRetired(failure, failure is null
                        ? (owner as IRetirementResponseMessageChannelLease)?.RetirementResponse : null).ConfigureAwait(false);
                }
                catch (Exception error) { errors.Add(error); }
                this.cancellation.Dispose();
                var result = Combine(errors);
                if (admitted && result is null) this.capacity.Release();
                this.completion.TrySetResult(result);
                completed(result);
            }
        }
    }

    private static Exception? Combine(List<Exception> errors) => errors.Count switch
    {
        0 => null,
        1 => errors[0],
        _ => new AggregateException("Channel retirement failed.", errors),
    };

    private static void Throw(List<Exception> errors)
    {
        if (Combine(errors) is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
