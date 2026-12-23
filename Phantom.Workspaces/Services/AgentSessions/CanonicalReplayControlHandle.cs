using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Services.AgentSessions;

internal sealed class CanonicalReplayControlHandle : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Action<IAsyncDisposable> remove;
    private readonly Task operation;
    private readonly Lazy<Task> retirement;

    internal CanonicalReplayControlHandle(
        RemoteAgentSessionLease.CanonicalReplayRead admission,
        CanonicalReplayControlRequest request,
        IMessageChannel channel,
        ILogger logger,
        Action<IAsyncDisposable> remove)
    {
        this.remove = remove;
        this.retirement = new(this.RetireAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        this.operation = this.RunAsync(admission, request, channel, logger);
        _ = this.operation.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task RunAsync(
        RemoteAgentSessionLease.CanonicalReplayRead admission,
        CanonicalReplayControlRequest request,
        IMessageChannel channel,
        ILogger logger)
    {
        using (admission)
        using (var cancellation = admission.CreateCancellation(this.lifetime.Token))
        {
            var responseGate = new object();
            var cancelRequested = false;
            var controls = ReadControlsAsync();
            var result = ReadResultAsync();
            Exception? primaryFailure = null;
            try
            {
                var response = await result.ConfigureAwait(false);
                ValueTask writing;
                lock (responseGate)
                    writing = WriteAsync(cancelRequested && response.Error?.Code != "canonical-read-failed"
                        ? CancelledResult() : response);
                await writing.ConfigureAwait(false);
                await controls.ConfigureAwait(false);
                await WriteAsync(new(request.Identity, CanonicalReplayControlKind.Drained)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested) { }
            catch (ChannelClosedException error) when (error.InnerException is null or EndOfStreamException)
            {
                logger.LogWarning("Canonical control closed before its drain acknowledgement.");
            }
            catch (Exception error) { primaryFailure = error; throw; }
            finally
            {
                List<Exception> failures = [];
                async ValueTask RetireAsync(Func<ValueTask> retire)
                {
                    try { await retire().ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        if (!failures.Any(existing => ReferenceEquals(existing, error)))
                            failures.Add(error);
                    }
                }
                await RetireAsync(() => new(this.lifetime.CancelAsync())).ConfigureAwait(false);
                await RetireAsync(() => new(cancellation.CancelAsync())).ConfigureAwait(false);
                await RetireAsync(() => new(result)).ConfigureAwait(false);
                await RetireAsync(async () =>
                {
                    try { await controls.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested) { }
                    catch (ChannelClosedException error) when (error.InnerException is null or EndOfStreamException) { }
                }).ConfigureAwait(false);
                await RetireAsync(channel.DisposeAsync).ConfigureAwait(false);
                if (failures.Count > 0)
                {
                    if (primaryFailure is not null && !failures.Any(error => ReferenceEquals(error, primaryFailure)))
                        failures.Insert(0, primaryFailure);
                    if (failures.Count == 1)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures[0]);
                    throw new AggregateException("Canonical control retirement failed.", failures);
                }
            }

            async Task ReadControlsAsync()
            {
                try
                {
                    while (true)
                    {
                        var raw = await channel.Reader.ReadAsync(this.lifetime.Token).ConfigureAwait(false);
                        var message = raw.Deserialize<CanonicalReplayControlMessage>(AgentSessionProtocolCodec.Options)
                            ?? throw new RemoteAgentProtocolException("Canonical control is missing.");
                        if (message.Identity != request.Identity || message.Result is not null || message.Error is not null)
                            throw new RemoteAgentProtocolException("Canonical control identity is mismatched.");
                        switch (message.Kind)
                        {
                            case CanonicalReplayControlKind.Cancel:
                                lock (responseGate) cancelRequested = true;
                                await cancellation.CancelAsync().ConfigureAwait(false);
                                break;
                            case CanonicalReplayControlKind.Finish:
                                return;
                            default:
                                throw new RemoteAgentProtocolException("Unexpected canonical control command.");
                        }
                    }
                }
                finally { await cancellation.CancelAsync().ConfigureAwait(false); }
            }

            async Task<CanonicalReplayControlMessage> ReadResultAsync()
            {
                try
                {
                    var changes = await admission.ReadAsync(request, cancellation.Token).ConfigureAwait(false);
                    cancellation.Token.ThrowIfCancellationRequested();
                    return new(request.Identity, CanonicalReplayControlKind.Result,
                        changes);
                }
                catch (Exception error)
                {
                    var cancelled = error is OperationCanceledException interrupted &&
                        cancellation.IsCancellationRequested && interrupted.CancellationToken == cancellation.Token;
                    if (!cancelled)
                        logger.LogError(error, "Canonical control read failed.");
                    return new(request.Identity, CanonicalReplayControlKind.Result, Error: new()
                    {
                        Code = cancelled ? "operation-cancelled" : "canonical-read-failed",
                        Operation = request.Operation == DisplayHistoryOperation.Changes
                            ? "read-agent-canonical-changes" : "read-agent-canonical-display",
                        IsRetryable = false,
                        Message = "The canonical replay operation could not be completed.",
                        CorrelationId = request.Identity.CommandId,
                    });
                }
            }

            ValueTask WriteAsync(CanonicalReplayControlMessage message)
                => channel.Writer.WriteAsync(
                    JsonSerializer.SerializeToElement(message, AgentSessionProtocolCodec.Options), this.lifetime.Token);

            CanonicalReplayControlMessage CancelledResult()
                => new(request.Identity, CanonicalReplayControlKind.Result, Error: new()
                {
                    Code = "operation-cancelled", Operation = request.Operation == DisplayHistoryOperation.Changes
                        ? "read-agent-canonical-changes" : "read-agent-canonical-display",
                    IsRetryable = false, Message = "The canonical replay operation was cancelled.",
                    CorrelationId = request.Identity.CommandId,
                });
        }
    }

    public ValueTask DisposeAsync() => new(this.retirement.Value);

    private async Task RetireAsync()
    {
        var draining = Task.WhenAll(this.lifetime.CancelAsync(), this.operation);
        try
        {
            try { await draining.ConfigureAwait(false); }
            catch when (draining.Exception is { InnerExceptions.Count: > 1 })
            {
                throw draining.Exception;
            }
        }
        finally
        {
            this.lifetime.Dispose();
            this.remove(this);
        }
    }
}
