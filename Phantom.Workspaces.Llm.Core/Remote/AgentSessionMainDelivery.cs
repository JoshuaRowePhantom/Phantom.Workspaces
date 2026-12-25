using System.Text.Json;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Llm.Remote;

public sealed record AgentSessionMainDeliveryStamp(
    Guid Nonce, Guid AttachmentGenerationId, long Ordinal, int Index, int Count);

internal sealed record AgentSessionMainDeliveryAcknowledgement(
    AgentSessionOpenRequest Session, RuntimeEpoch Epoch, Guid Nonce, long Through);

internal sealed record AgentSessionMainDeliveryReceipt(
    Guid Nonce, long Through, RemoteAgentOperationError? Error = null);

internal sealed class AgentSessionMainDeliveryReceiver(
    AgentSessionOpenRequest session, IMessageChannel channel, Action<long> observeControlBytes)
{
    private Guid? nonce;
    private bool? negotiated;
    private long ordinal = 1;
    private int index;
    private int count;

    internal void Validate(AgentSessionServerFrame frame)
    {
        // A proven restart prelude belongs to the preceding epoch, before the new attachment's cut.
        if (this.negotiated is null && frame.Type == "session-restarting" &&
            session.ReplayCursor is not null && frame.MainDelivery is null) return;
        this.negotiated ??= frame.MainDelivery is not null;
        if (this.negotiated == false)
        {
            if (frame.MainDelivery is not null)
                throw new RemoteAgentProtocolException("MAIN delivery negotiation changed within one attachment.");
            return;
        }
        var delivery = frame.MainDelivery
            ?? throw new RemoteAgentProtocolException("A negotiated MAIN delivery stamp is missing.");
        if (!session.Capabilities.Contains("main-admission-credit", StringComparer.Ordinal) ||
            delivery.AttachmentGenerationId != session.AttachmentGenerationId ||
            channel is not IChannelRecoveryControlClient { SupportsRecoveryControl: true })
            throw new RemoteAgentProtocolException("MAIN delivery crossed its negotiated attachment.");
        this.nonce ??= delivery.Nonce;
        if (delivery.Nonce != this.nonce || delivery.Ordinal != this.ordinal ||
            delivery.Index != this.index || (this.index > 0 && delivery.Count != this.count))
            throw new RemoteAgentProtocolException("MAIN delivery skipped or replaced an issued batch.");
        if (this.ordinal != 1 && delivery.Count != 1)
            throw new RemoteAgentProtocolException("Only the initial replay cut may contain multiple MAIN frames.");
        this.count = delivery.Count;
    }

    internal async Task AcknowledgeAsync(AgentSessionServerFrame frame, CancellationToken cancellationToken)
    {
        if (frame.MainDelivery is not { } delivery) return;
        this.index++;
        if (this.index < this.count) return;
        var request = new AgentSessionMainDeliveryAcknowledgement(session, frame.RuntimeEpoch, delivery.Nonce, this.ordinal);
        var operation = Guid.NewGuid();
        var payload = JsonSerializer.SerializeToElement(new { type = "ack-agent-main-delivery", request, attachmentBound = true },
            AgentSessionProtocolCodec.Options);
        observeControlBytes(JsonSerializer.SerializeToUtf8Bytes(new { OperationId = operation, Request = payload }).LongLength);
        var control = (IChannelRecoveryControlClient)channel;
        var receiving = control.RecoverAsync(operation, payload, cancellationToken);
        _ = receiving.ContinueWith(failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        // Terminal MAIN EOF is expected, not a verdict on its separately owned CONTROL reply.
        // The attachment-bound exchange itself faults if it closes without receiving that reply.
        if (frame.Type is not ("session-terminal" or "session-restarting") &&
            control.CarrierEnded is { } ended && await Task.WhenAny(receiving, ended).ConfigureAwait(false) == ended)
        {
            var failure = await ended.ConfigureAwait(false)
                ?? new EndOfStreamException("MAIN ended before its admission-credit reply was proven.");
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        var raw = await receiving.ConfigureAwait(false);
        observeControlBytes(JsonSerializer.SerializeToUtf8Bytes(
            new { OperationId = operation, Result = raw, Error = (string?)null }).LongLength);
        var receipt = raw.Deserialize<AgentSessionMainDeliveryReceipt>(AgentSessionProtocolCodec.Options)
            ?? throw new RemoteAgentProtocolException("MAIN admission credit returned no receipt.");
        if (receipt.Error is { } error) throw RemoteAgentSessionException.FromWire(error);
        if (receipt.Nonce != delivery.Nonce || receipt.Through != this.ordinal)
            throw new RemoteAgentProtocolException("MAIN admission credit returned another attachment's receipt.");
        this.ordinal++;
        this.index = 0;
    }
}
