using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm.Remote;

internal sealed class RemoteToolBodySource(RemoteAgentSessionClient client) : IAgentToolBodySource
{
    private readonly object gate = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RemoteToolBodyOriginBinding? binding;
    private Task? bindingMainLoss;
    private int owners;
    private int reads;
    private bool closing;
    private Task? retirement;
    private sealed class ReferenceState(RemoteToolBodyOriginBinding binding, Task? mainLoss)
    {
        internal RemoteToolBodyOriginBinding Binding = binding;
        internal Task? MainLoss = mainLoss;
        internal bool RegrantRequired;
        internal bool Model;
        internal int Pins;
        internal int Reads;
        internal long Generation;
        internal bool Retiring;
        internal int RecoveryOwners;
        internal Task PublicationReceipt = Task.CompletedTask;
        internal AgentLiveToolBody.Body? LiveBody;
        internal byte[]? LiveBodyDigest;
    }
    private readonly Dictionary<AgentDisplayToolPayloadReference, ReferenceState> references = [];
    private readonly HashSet<Owner> viewers = [];
    private readonly List<(ReferenceState State, Task Completion)> referenceRetirements = [];
    private TaskCompletionSource referenceChanged = NewSignal();
    private int wholeOriginOwners;
    private int referencePins;
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Task MergeReceipts(Task previous, Task next)
        => previous.IsCompletedSuccessfully ? next : next.IsCompletedSuccessfully ? previous : Task.WhenAll(previous, next);
    internal bool HasGrant { get { lock (this.gate) return this.binding is not null; } }
    internal long LiveDeliveryBytes { get; private set; }
    internal long LiveDeliveries { get; private set; }

    internal void ReceiveLiveBodies(RemoteLiveToolBody[] deliveries)
    {
        lock (this.gate)
            foreach (var delivery in deliveries)
            {
                var state = this.GetReference(delivery.Reference);
                var encodedBody = Encoding.UTF8.GetBytes(delivery.Content.GetRawText());
                var digest = SHA256.HashData(encodedBody);
                if (state.LiveBody is { } received)
                {
                    if (received.Version != delivery.CaptureVersion ||
                        !digest.AsSpan().SequenceEqual(state.LiveBodyDigest))
                        throw new RemoteAgentProtocolException("A repeated frozen live body conflicts with its accepted delivery.");
                    continue;
                }
                var content = delivery.Content.Deserialize<AIContent>(AIJsonUtilities.DefaultOptions)
                    ?? throw new RemoteAgentProtocolException("A frozen live body is missing.");
                if (delivery.CaptureVersion <= 0 || content is not (FunctionCallContent or FunctionResultContent))
                    throw new RemoteAgentProtocolException("A frozen live body has no exact version.");
                state.LiveBody = new(delivery.Reference, content, delivery.CaptureVersion);
                state.LiveBodyDigest = digest;
                this.LiveDeliveries++;
                this.LiveDeliveryBytes += encodedBody.Length;
            }
    }

    internal void BindLiveBody(AIContent projection)
    {
        if (AgentDisplayHistorySerialization.LazyPayloadReference(projection) is not { OriginId: not null } reference)
            return;
        lock (this.gate)
        {
            if (!this.references.TryGetValue(reference, out var state) || state.LiveBody is not { } body)
                throw new RemoteAgentProtocolException("Live metadata arrived without its received frozen body.");
            AgentLiveToolBody.Bind(projection, reference, body.Content, body.Version);
        }
    }
    internal (AgentDisplayToolPayloadReference Reference, bool Model, int Pins, int Reads,
        int RecoveryOwners, bool Retiring, bool PublicationReceived)[] CaptureReferenceOwnership()
    {
        lock (this.gate)
            return this.references.Select(pair => (pair.Key, pair.Value.Model, pair.Value.Pins,
                pair.Value.Reads, pair.Value.RecoveryOwners, pair.Value.Retiring,
                pair.Value.PublicationReceipt.IsCompletedSuccessfully)).ToArray();
    }

    internal IDisposable RetainRecoveryReferences()
    {
        lock (this.gate)
        {
            var states = this.references.Values.Where(state => state.Model).ToArray();
            foreach (var state in states) state.RecoveryOwners++;
            return new RecoveryReferences(this, states);
        }
    }

    private sealed class RecoveryReferences(RemoteToolBodySource source, ReferenceState[] states) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) != 0) return;
            lock (source.gate)
            {
                if (states.Length == 0) return;
                var receipt = Task.WhenAll(source.viewers.Select(owner =>
                    owner.Publications?.CaptureReceipt() ?? Task.CompletedTask));
                foreach (var state in states)
                {
                    // Transfer this exact subset to the native/publication fence, not EOF.
                    state.PublicationReceipt = MergeReceipts(state.PublicationReceipt, receipt);
                    state.RecoveryOwners--;
                }
                states = [];
                source.SignalReferenceChange();
            }
        }
    }

    internal void ObserveModelPublication(IEnumerable<AgentDisplayToolPayloadReference> current, long sequence,
        IEnumerable<AgentDisplayToolPayloadReference>? removed = null)
    {
        var retained = current.ToHashSet();
        lock (this.gate)
        {
            retained.RemoveWhere(reference => reference.OriginId != this.binding?.ReadOrigin.SnapshotId);
            foreach (var failed in this.referenceRetirements.Where(value => value.Completion.IsFaulted))
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed.Completion.Exception!);
            this.referenceRetirements.RemoveAll(value => value.Completion.IsCompletedSuccessfully);
            foreach (var reference in retained)
            {
                var state = this.GetReference(reference);
                if (!state.Model) { state.Model = true; state.Generation++; }
            }
            var receipt = Task.WhenAll(this.viewers.Select(owner =>
                owner.Publications?.CaptureReceipt() ?? Task.CompletedTask));
            var candidates = removed is null ? this.references.Keys.ToArray() : removed.ToArray();
            foreach (var reference in candidates)
            {
                if (!this.references.TryGetValue(reference, out var state)) continue;
                if (!state.Model || retained.Contains(reference)) continue;
                state.Model = false;
                var generation = ++state.Generation;
                state.PublicationReceipt = MergeReceipts(state.PublicationReceipt, receipt);
                var task = this.RetireReferenceAsync(reference, state, generation, sequence);
                this.referenceRetirements.Add((state, task));
            }
            this.SignalReferenceChange();
        }
    }

    internal Task DrainReferencesAsync()
    {
        lock (this.gate) return Task.WhenAll(this.referenceRetirements.Where(value =>
            this.closing || value.State.RecoveryOwners == 0 && this.wholeOriginOwners == 0 && value.State.Pins == 0)
            .Select(value => value.Completion));
    }

    private ReferenceState GetReference(AgentDisplayToolPayloadReference reference)
    {
        var binding = this.binding ?? throw new RemoteAgentProtocolException("No actual tool-body origin was granted.");
        if (reference.OriginId != binding.ReadOrigin.SnapshotId)
            throw new RemoteAgentProtocolException("A reference lease crossed its granted body origin.");
        if (!this.references.TryGetValue(reference, out var state))
            this.references.Add(reference, state = new(binding, this.bindingMainLoss));
        return state;
    }

    private void SignalReferenceChange()
    {
        var previous = this.referenceChanged;
        this.referenceChanged = NewSignal();
        previous.TrySetResult();
    }

    private async Task RetireReferenceAsync(AgentDisplayToolPayloadReference reference, ReferenceState state,
        long generation, long sequence)
    {
        // Never run transport admission or a viewer callback under source ownership.
        await Task.Yield();
        while (true)
        {
            RemoteToolBodyOriginBinding captured;
            Task? mainLoss;
            Owner[] caches;
            while (true)
            {
                Task changed;
                lock (this.gate)
                {
                    // Whole-origin retirement owns these publications after its actual viewer/read drain.
                    if (!state.PublicationReceipt.IsCompletedSuccessfully)
                        changed = state.PublicationReceipt;
                    else if (this.closing || state.Generation != generation || state.Model) return;
                    else if (state.RecoveryOwners == 0 && this.wholeOriginOwners == 0 && state.Pins == 0 &&
                        state.Reads == 0 && !state.RegrantRequired)
                    {
                        captured = state.Binding;
                        if (captured.ReadOrigin.SnapshotId != reference.OriginId)
                            throw new RemoteAgentProtocolException("Reference retirement crossed its exact body origin.");
                        mainLoss = state.MainLoss;
                        caches = this.viewers.ToArray();
                        state.Retiring = true;
                        break;
                    }
                    else changed = this.referenceChanged.Task;
                }
                await changed.ConfigureAwait(false);
            }
            bool released;
            try { released = await client.RetireToolBodyReferenceAsync(captured, reference, sequence).ConfigureAwait(false); }
            catch (RemoteAgentSessionException error) when (
                error.Code == "tool-reference-attachment-lost" && mainLoss is not null)
            {
                // The failed signed allocation has physically drained. No retirement
                // succeeded; wait for its actual MAIN loss and a newly validated grant.
                lock (this.gate)
                {
                    state.Retiring = false;
                    state.RegrantRequired = state.Binding == captured;
                }
                await mainLoss.ConfigureAwait(false);
                continue;
            }
            if (!released)
            {
                lock (this.gate) state.Retiring = false;
                return; // A later actual publication still owns this exact version.
            }
            lock (this.gate)
            {
                if (state.Generation != generation || state.Model || state.Pins != 0 || state.Reads != 0 ||
                    state.RecoveryOwners != 0)
                    throw new RemoteAgentProtocolException("A retired body reference acquired an owner during retirement.");
                this.references.Remove(reference);
            }
            foreach (var cache in caches)
                cache.Publications?.RetireCachedReferences([reference]);
            return;
        }
    }

    internal void Bind(RemoteToolBodyOriginBinding value, RuntimeEpoch epoch, Task? mainLoss)
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.closing, this);
            if (value.RuntimeEpoch != epoch || !client.OwnsDisplayRoot(epoch) ||
                value.ReadOrigin.AttachmentToken != client.AttachmentToken ||
                value.ReadOrigin.RecoveryAuthority?.AttachmentGenerationId != client.CanonicalAttachmentGeneration ||
                value.ReadOrigin.QueryRecoveryAuthority?.AttachmentGenerationId != client.CanonicalAttachmentGeneration ||
                value.ReadOrigin.RecoveryScopeId == Guid.Empty || this.owners == 0 ||
                this.binding is { } previous && previous.RuntimeEpoch == value.RuntimeEpoch &&
                    (previous.ReadOrigin.AttachmentToken != value.ReadOrigin.AttachmentToken ||
                        previous.ReadOrigin.SnapshotId != value.ReadOrigin.SnapshotId ||
                        previous.ReadOrigin.AllocationId != value.ReadOrigin.AllocationId ||
                        previous.ReadOrigin.Generation != value.ReadOrigin.Generation ||
                        previous.ReadOrigin.RecoveryScopeId != value.ReadOrigin.RecoveryScopeId))
                throw new RemoteAgentProtocolException("A tool-body grant does not match its actual viewer and origin.");
            this.binding = value;
            this.bindingMainLoss = mainLoss;
            foreach (var state in this.references.Values.Where(state =>
                state.Binding.RuntimeEpoch == value.RuntimeEpoch &&
                state.Binding.ReadOrigin.SnapshotId == value.ReadOrigin.SnapshotId &&
                state.Binding.ReadOrigin.AllocationId == value.ReadOrigin.AllocationId &&
                state.Binding.ReadOrigin.Generation == value.ReadOrigin.Generation &&
                state.Binding.ReadOrigin.RecoveryScopeId == value.ReadOrigin.RecoveryScopeId))
            {
                state.Binding = value;
                state.MainLoss = mainLoss;
                state.RegrantRequired = false;
            }
            this.SignalReferenceChange();
        }
    }

    public IAgentToolBodyOwner RetainToolBodyOwner(
        AgentToolBodyPublicationObserver? publications = null, bool referencesOnly = false)
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.closing, this);
            this.owners++;
            var owner = new Owner(this, publications, publications is null && !referencesOnly);
            this.viewers.Add(owner);
            if (owner.WholeOrigin) this.wholeOriginOwners++;
            return owner;
        }
    }

    private async Task<AIContent> ReadAsync(AgentDisplayToolPayloadReference reference, CancellationToken cancellationToken)
    {
        RemoteToolBodyOriginBinding captured;
        ReferenceState state;
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.owners == 0, this);
            captured = this.binding ?? throw new RemoteAgentProtocolException("No actual tool-body origin was granted.");
            if (reference.OriginId != captured.ReadOrigin.SnapshotId)
                throw new RemoteAgentProtocolException("The tool body belongs to another granted origin.");
            state = this.GetReference(reference);
            ObjectDisposedException.ThrowIf(state.Retiring && !state.Model, state);
            this.reads++;
            state.Reads++;
        }
        try
        {
            var value = await client.ReadToolBodyAsync(captured, new()
            {
                AgentSessionId = client.CanonicalSessionId, Payload = reference,
            }, cancellationToken).ConfigureAwait(false);
            return value.Deserialize<AIContent>(AIJsonUtilities.DefaultOptions)
                ?? throw new RemoteAgentProtocolException("The granted tool body was null.");
        }
        finally
        {
            lock (this.gate)
            {
                this.reads--;
                state.Reads--;
                this.SignalReferenceChange();
                this.CompleteDrain();
            }
        }
    }

    internal Task RetireAsync()
    {
        lock (this.gate)
        {
            if (this.retirement is not null) return this.retirement;
            this.closing = true;
            this.SignalReferenceChange();
            this.CompleteDrain();
            return this.retirement = this.RetireCoreAsync(this.binding);
        }
    }

    private void CompleteDrain()
    {
        if (this.closing && this.reads == 0 && this.referencePins == 0 &&
            (this.binding is null || this.owners == 0))
            this.drained.TrySetResult();
    }

    private async Task RetireCoreAsync(RemoteToolBodyOriginBinding? captured)
    {
        await this.drained.Task.ConfigureAwait(false);
        Exception? referenceFailure = null;
        try { await this.DrainReferencesAsync().ConfigureAwait(false); }
        catch (Exception error) { referenceFailure = error; }
        try
        {
            if (captured is not null)
                await client.RetireToolBodyOriginAsync(captured).ConfigureAwait(false);
        }
        catch (Exception cleanup) when (referenceFailure is not null)
        {
            throw new AggregateException(referenceFailure, cleanup);
        }
        if (referenceFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(referenceFailure);
    }

    private sealed class Owner(RemoteToolBodySource source,
        AgentToolBodyPublicationObserver? publications, bool wholeOrigin) : IAgentToolBodyOwner
    {
        internal AgentToolBodyPublicationObserver? Publications { get; } = publications;
        internal bool WholeOrigin { get; } = wholeOrigin;
        private int disposed;
        public IDisposable RetainReference(AgentDisplayToolPayloadReference reference)
        {
            lock (source.gate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed) != 0 || source.closing, this);
                var state = source.GetReference(reference);
                ObjectDisposedException.ThrowIf(state.Retiring && !state.Model, state);
                state.Pins++;
                source.referencePins++;
                return new ReferencePin(source, state);
            }
        }
        public Task<AIContent> ReadAsync(AgentDisplayToolPayloadReference reference, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposed) != 0, this);
            return source.ReadAsync(reference, cancellationToken);
        }
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) == 0)
                lock (source.gate)
                {
                    source.owners--;
                    source.viewers.Remove(this);
                    if (this.WholeOrigin) source.wholeOriginOwners--;
                    source.SignalReferenceChange();
                    source.CompleteDrain();
                }
            return ValueTask.CompletedTask;
        }

        private sealed class ReferencePin(RemoteToolBodySource source, ReferenceState state) : IDisposable
        {
            private int disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref this.disposed, 1) != 0) return;
                lock (source.gate)
                {
                    state.Pins--;
                    source.referencePins--;
                    source.SignalReferenceChange();
                    source.CompleteDrain();
                }
            }
        }
    }
}
