using System.Text.Json;

namespace Phantom.Workspaces.Transport;

public sealed class ChannelOpenRejectedException : TransportException
{
    public const string CorrelationProperty = "transport-open-correlation-id";
    public string ChannelId { get; }
    public Guid CorrelationId { get; }
    public string? ErrorCode { get; }

    private ChannelOpenRejectedException(string channelId, Guid correlationId, string? errorCode, string message)
        : base(message) => (this.ChannelId, this.CorrelationId, this.ErrorCode) = (channelId, correlationId, errorCode);

    private ChannelOpenRejectedException(string channelId, Guid correlationId, string? errorCode, string message,
        TransportErrorDetails details) : base(message, details)
        => (this.ChannelId, this.CorrelationId, this.ErrorCode) = (channelId, correlationId, errorCode);

    internal static Guid? ReadCorrelation(JsonElement request)
        => request.ValueKind == JsonValueKind.Object &&
            request.TryGetProperty(CorrelationProperty, out var value) && value.ValueKind == JsonValueKind.String &&
            value.TryGetGuid(out var correlation) && correlation != Guid.Empty ? correlation : null;

    internal static TransportException Create(string channelId, Guid? correlation, string? code, string message,
        TransportErrorDetails? details = null)
        => correlation is { } id
            ? details is null ? new ChannelOpenRejectedException(channelId, id, code, message)
                : new ChannelOpenRejectedException(channelId, id, code, message, details)
            : details is null ? new TransportException(message) : new TransportException(message, details);
}
