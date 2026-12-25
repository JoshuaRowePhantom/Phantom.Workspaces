using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Phantom.Workspaces.Transport.Logging;

namespace Phantom.Workspaces.Transport.Tests;

public sealed class RecoveryControlCapabilityTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task NestedLogging_ReportsActualClientCapabilityWithoutInventingServerAuthority(int kind)
    {
        IMessageChannel original = kind == 0 ? new FakeMessageChannel() : new ControlChannel(kind == 2);
        await using var inner = new LoggingMessageChannel(original, NullLogger.Instance, "synthetic-inner");
        await using var outer = new LoggingMessageChannel(inner, NullLogger.Instance, "synthetic-outer");
        var client = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(outer);
        Assert.Equal(kind == 2, client.SupportsRecoveryControl);
        Assert.False(Assert.IsAssignableFrom<IMessageChannelRecoveryServer>(outer).SupportsRecoveryControl);
        var request = JsonSerializer.SerializeToElement(new { type = "synthetic-capability" });
        if (kind == 2)
            Assert.True(JsonElement.DeepEquals(request,
                await client.RecoverAsync(Guid.NewGuid(), request, CancellationToken.None)));
        else
            await Assert.ThrowsAsync<TransportException>(() =>
                client.RecoverAsync(Guid.NewGuid(), request, CancellationToken.None));
    }

    private sealed class ControlChannel(bool supported) : IMessageChannel, IChannelRecoveryControlClient
    {
        private readonly FakeMessageChannel inner = new();
        public ChannelReader<JsonElement> Reader => this.inner.Reader;
        public ChannelWriter<JsonElement> Writer => this.inner.Writer;
        public bool SupportsRecoveryControl => supported;
        public Task<JsonElement> RecoverAsync(Guid operationId, JsonElement request, CancellationToken cancellationToken)
        {
            Assert.True(supported);
            return Task.FromResult(request);
        }
        public ValueTask DisposeAsync() => this.inner.DisposeAsync();
    }
}
