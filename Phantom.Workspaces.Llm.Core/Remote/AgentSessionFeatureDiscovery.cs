using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Llm.Remote;

internal sealed record AgentSessionFeatureRequest
{
    public string Type => AgentSessionFeatureDiscovery.Route;
    [JsonPropertyName(ChannelOpenRejectedException.CorrelationProperty)]
    public required Guid CorrelationId { get; init; }
    public required AgentSessionOpenRequest Session { get; init; }
}

internal sealed record AgentSessionFeatureResult(
    Guid CorrelationId, int ProtocolVersion, string AgentSessionId, string OwningProfileEntityId,
    long OwnershipGeneration, int OpenSchemaVersion, string[] Capabilities, RemoteAgentOperationError? Error = null);

internal static class AgentSessionFeatureDiscovery
{
    internal const string Route = "discover-agent-session-features";
    internal const int OpenSchemaVersion = 1;
    internal const int RequestByteLimit = 16 * 1024;
    internal const int ResponseByteLimit = 16 * 1024;
    internal static readonly string[] ExtendedCapabilities = ["main-admission-credit", AgentSessionInteractionControl.Capability];

    internal static AgentSessionOpenRequest Legacy(AgentSessionOpenRequest session) => session with
    {
        AttachmentGenerationId = Guid.Empty,
        CanonicalDisplayResume = null,
        Capabilities = session.Capabilities.Where(value => !ExtendedCapabilities.Contains(value, StringComparer.Ordinal)).ToArray(),
    };

    internal static async Task<AgentSessionFeatureResult?> DiscoverAsync(ITransport transport,
        AgentSessionOpenRequest desired, ProjectionOwnershipAccounting ownership, CancellationToken cancellationToken)
    {
        _ = AgentSessionProtocolCodec.SerializeOpen(desired);
        var request = new AgentSessionFeatureRequest
        {
            CorrelationId = Guid.NewGuid(),
            Session = Legacy(desired) with { OpenIntent = AgentSessionOpenIntent.Status, ReplayCursor = null },
        };
        var encoded = JsonSerializer.SerializeToElement(request, AgentSessionProtocolCodec.Options);
        var requestBytes = Encoding.UTF8.GetByteCount(encoded.GetRawText());
        if (requestBytes > RequestByteLimit)
            throw new RemoteAgentProtocolException("Feature discovery request exceeds its bounded schema.");
        using var sending = ownership.Rent(1, requestBytes);
        var channel = await transport.ConnectToMessageChannelAsync(encoded, cancellationToken).ConfigureAwait(false);
        IDisposable? receiving = null;
        Exception? primary = null;
        try
        {
            JsonElement response;
            try { response = await channel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false); }
            catch (ChannelClosedException error) when (error.InnerException is ChannelOpenRejectedException rejection &&
                rejection.CorrelationId == request.CorrelationId && rejection.ChannelId.Length > 0 &&
                rejection.RemoteError is null && rejection.ErrorCode is "not-found" or "no-listener")
            {
                return null;
            }
            var bytes = Encoding.UTF8.GetByteCount(response.GetRawText());
            receiving = ownership.Rent(0, bytes);
            if (bytes > ResponseByteLimit)
                throw new RemoteAgentProtocolException("Feature discovery response exceeds its bounded schema.");
            // Earlier hosts can answer a rejected discovery request with their terminal
            // frame rather than a discovery envelope. Reject its version before decoding.
            if (response.ValueKind == JsonValueKind.Object && response.TryGetProperty("protocol-version", out var version) &&
                version.TryGetInt32(out var wireVersion) && wireVersion != desired.ProtocolVersion)
                throw new RemoteAgentProtocolException("Unsupported protocol version.");
            var result = response.Deserialize<AgentSessionFeatureResult>(AgentSessionProtocolCodec.Options)
                ?? throw new RemoteAgentProtocolException("Feature discovery response is missing.");
            if (result.CorrelationId != request.CorrelationId ||
                result.AgentSessionId != desired.AgentSessionId ||
                !string.Equals(result.OwningProfileEntityId, desired.ExpectedOwningProfileEntityId, StringComparison.OrdinalIgnoreCase) ||
                result.OwnershipGeneration != desired.ExpectedOwnershipGeneration)
                throw new RemoteAgentProtocolException("Feature discovery response crossed its authenticated request.");
            if (result.ProtocolVersion != desired.ProtocolVersion)
                throw new RemoteAgentProtocolException("Unsupported protocol version.");
            if (result.Error is { } failure)
            {
                if (failure.CorrelationId != request.CorrelationId)
                    throw new RemoteAgentProtocolException("Feature discovery denial crossed its request.");
                throw RemoteAgentSessionException.FromWire(failure);
            }
            if (result.OpenSchemaVersion != OpenSchemaVersion || result.Capabilities is null ||
                result.Capabilities.Length > ExtendedCapabilities.Length ||
                result.Capabilities.Distinct(StringComparer.Ordinal).Count() != result.Capabilities.Length ||
                result.Capabilities.Except(ExtendedCapabilities, StringComparer.Ordinal).Any())
                throw new RemoteAgentProtocolException("Feature discovery advertised an unsupported schema.");
            return channel is IChannelRecoveryControlClient { SupportsRecoveryControl: true }
                ? result : result with { Capabilities = [] };
        }
        catch (Exception error)
        {
            primary = error;
            throw;
        }
        finally
        {
            try { await channel.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) when (primary is not null)
            {
                throw new AggregateException("Feature discovery and its channel retirement failed.", primary, cleanup);
            }
            finally { receiving?.Dispose(); }
        }
    }

    internal static AgentSessionOpenRequest Negotiate(AgentSessionOpenRequest desired, AgentSessionFeatureResult? features)
        => features is null || features.Capabilities.Length == 0 ? Legacy(desired) : desired with
        {
            AttachmentGenerationId = Guid.NewGuid(),
            Capabilities = desired.Capabilities.Where(value => !ExtendedCapabilities.Contains(value, StringComparer.Ordinal) ||
                features.Capabilities.Contains(value, StringComparer.Ordinal)).ToArray(),
        };
}
