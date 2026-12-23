using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm;

// This lifetime owns private tool references, not an ordinary-history snapshot or order.
internal sealed class AgentToolBodyOrigin(
    AgentDisplayToolPayloadArchive archive, string agentSessionId, CancellationToken sourceLifetime,
    Guid? canonicalStreamId = null) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(sourceLifetime);
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int owners;
    private bool retiring;
    private Task? retirement;

    internal string Id { get; } = "tool-body:" + Guid.NewGuid().ToString("N");
    internal Guid? CanonicalStreamId { get; } = canonicalStreamId;
    internal CancellationToken LifetimeToken => this.lifetime.Token;
    internal bool IsRetiring { get { lock (this.gate) return this.retiring; } }
    internal bool AuthenticatesReference(AgentDisplayToolPayloadReference reference)
        => archive.AuthenticatesReference(reference, this.Id);

    internal Publication RetainCaptured(
        AgentDisplayToolPayloadArchive.Identity identity, int contentIndex, AIContent content)
    {
        lock (this.gate)
        {
            this.ThrowIfUnavailable();
            var retained = archive.RetainCaptured(identity, contentIndex, content, this.Id);
            this.owners++;
            return new(this, retained);
        }
    }

    internal AIContent Read(ReadAgentDisplayToolPayloadRequest request, CancellationToken cancellationToken,
        Action? beforeCapture = null)
    {
        using var operation = this.AcquireRead(request, cancellationToken);
        return operation.Capture(cancellationToken, beforeCapture);
    }

    internal ReadOperation AcquireRead(ReadAgentDisplayToolPayloadRequest request, CancellationToken cancellationToken)
    {
        AgentDisplayToolPayloadArchive.ReadLease read;
        lock (this.gate)
        {
            this.ThrowIfUnavailable();
            cancellationToken.ThrowIfCancellationRequested();
            if (request.AgentSessionId != agentSessionId || request.Payload.OriginId != this.Id)
                throw new KeyNotFoundException("The private tool body does not belong to this origin.");
            read = archive.AcquireRead(request.Payload, this.Id);
            this.owners++;
        }
        return new(this, read);
    }

    internal sealed class ReadOperation(AgentToolBodyOrigin origin, AgentDisplayToolPayloadArchive.ReadLease read) : IDisposable
    {
        private int disposed;
        internal AIContent Capture(CancellationToken cancellationToken, Action? beforeCapture)
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, origin.lifetime.Token);
            beforeCapture?.Invoke();
            return read.Capture(cancellation.Token);
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) != 0) return;
            read.Dispose();
            origin.Release();
        }
    }

    internal ValueTask SealForRestartAsync()
    {
        lock (this.gate)
        {
            if (this.retirement is not null) return new(this.retirement);
            this.retiring = true;
            if (this.owners == 0) this.drained.TrySetResult();
            return new(this.retirement = this.DrainSealedAsync());
        }
    }

    private async Task DrainSealedAsync()
    {
        await Task.Yield();
        await this.drained.Task.ConfigureAwait(false);
        this.lifetime.Dispose();
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(this.retiring, this);
        this.lifetime.Token.ThrowIfCancellationRequested();
    }

    private void Release()
    {
        lock (this.gate)
            if (--this.owners == 0 && this.retiring) this.drained.TrySetResult();
    }

    public ValueTask DisposeAsync()
    {
        lock (this.gate)
        {
            if (this.retirement is not null) return new(this.retirement);
            this.retiring = true;
            if (this.owners == 0) this.drained.TrySetResult();
            return new(this.retirement = this.RetireAsync());
        }
    }

    private async Task RetireAsync()
    {
        // Cancellation callbacks and storage drain must not run under origin admission.
        await Task.Yield();
        await this.lifetime.CancelAsync().ConfigureAwait(false);
        await this.drained.Task.ConfigureAwait(false);
        this.lifetime.Dispose();
    }

    internal sealed class Publication(
        AgentToolBodyOrigin origin, AgentDisplayToolPayloadArchive.Lease retained) : IDisposable
    {
        private readonly object gate = new();
        private bool disposed;
        internal AgentDisplayToolPayloadReference Reference => retained.Reference;
        internal AIContent CreateProjection(bool live = false) => retained.CreateProjection(live);

        public void Dispose()
        {
            lock (this.gate)
            {
                if (this.disposed) return;
                this.disposed = true;
                retained.Dispose();
                origin.Release();
            }
        }
    }
}
