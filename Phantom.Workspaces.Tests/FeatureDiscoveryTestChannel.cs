using System.Text.Json;
using System.Threading.Channels;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

// Snapshot-only test peers understand the extended schema but have no CONTROL implementation.
internal sealed class FeatureDiscoveryTestChannel : IMessageChannel
{
    private readonly Channel<JsonElement> messages = Channel.CreateBounded<JsonElement>(1);

    internal static IMessageChannel? Open(JsonElement request)
    {
        if (request.GetProperty("type").GetString() != AgentSessionFeatureDiscovery.Route) return null;
        var discovery = request.Deserialize<AgentSessionFeatureRequest>(AgentSessionProtocolCodec.Options)!;
        var result = new AgentSessionFeatureResult(discovery.CorrelationId, AgentSessionProtocol.Version,
            discovery.Session.AgentSessionId, discovery.Session.ExpectedOwningProfileEntityId,
            discovery.Session.ExpectedOwnershipGeneration, AgentSessionFeatureDiscovery.OpenSchemaVersion, []);
        var channel = new FeatureDiscoveryTestChannel();
        if (!channel.messages.Writer.TryWrite(JsonSerializer.SerializeToElement(result, AgentSessionProtocolCodec.Options)))
            throw new InvalidOperationException("The synthetic feature response could not be admitted.");
        return channel;
    }

    public ChannelReader<JsonElement> Reader => this.messages.Reader;
    public ChannelWriter<JsonElement> Writer => this.messages.Writer;
    public ValueTask DisposeAsync()
    {
        this.messages.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
