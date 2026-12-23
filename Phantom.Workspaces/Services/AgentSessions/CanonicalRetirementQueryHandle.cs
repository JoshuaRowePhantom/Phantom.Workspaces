using System.Text.Json;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Services.AgentSessions;

internal sealed class CanonicalRetirementQueryHandle : IRetirementResponseMessageChannelLease
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Lazy<Task> retirement;
    private readonly Action<IAsyncDisposable> remove;

    internal CanonicalRetirementQueryHandle(
        RemoteAgentSessionHost host, TransportPeerIdentity peer,
        CanonicalReplayRetirementRequest request, IMessageChannel channel,
        Action<IAsyncDisposable> remove, bool deferResponse = false)
    {
        this.remove = remove;
        this.retirement = new(this.RetireAsync);
        this.Completion = Task.Run(async () =>
        {
            CanonicalReplayControlMessage response;
            try
            {
                var receipt = await host.RetireCanonicalControlAsync(peer, request, this.lifetime.Token,
                    (channel as IMessageChannelRecoveryServer)?.RecoveryRegistry)
                    .ConfigureAwait(false);
                response = new(request.Identity, CanonicalReplayControlKind.Retired,
                    JsonSerializer.SerializeToElement(receipt));
            }
            catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested) { return; }
            catch (Exception)
            {
                response = new(request.Identity, CanonicalReplayControlKind.Retired, Error: new()
                {
                    Code = "canonical-retirement-failed", Operation = "retire-agent-canonical-control",
                    IsRetryable = false, Message = "The canonical allocation could not be retired.",
                    CorrelationId = request.Identity.CommandId,
                });
            }
            var serialized = JsonSerializer.SerializeToElement(response, AgentSessionProtocolCodec.Options);
            if (deferResponse) this.RetirementResponse = serialized;
            else await channel.Writer.WriteAsync(serialized, this.lifetime.Token).ConfigureAwait(false);
        });
        _ = this.Completion.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public Task Completion { get; }
    public JsonElement? RetirementResponse { get; private set; }
    public ValueTask DisposeAsync() => new(this.retirement.Value);

    private async Task RetireAsync()
    {
        var drain = Task.WhenAll(this.lifetime.CancelAsync(), this.Completion);
        try
        {
            try { await drain.ConfigureAwait(false); }
            catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested) { }
            catch when (drain.Exception is { InnerExceptions.Count: > 1 }) { throw drain.Exception; }
        }
        finally { this.lifetime.Dispose(); this.remove(this); }
    }
}
