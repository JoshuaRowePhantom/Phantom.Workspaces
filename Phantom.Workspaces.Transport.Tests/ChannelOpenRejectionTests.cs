using System.Text.Json;
using Phantom.Workspaces.Transport.Local;

namespace Phantom.Workspaces.Transport.Tests;

public sealed class ChannelOpenRejectionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DiscoveryRejection_LocalAndInProcessPreserveCorrelationAndGenuineListenerFailure(bool local, bool fails)
    {
        var registry = new TransportRegistry();
        var failure = new UnauthorizedAccessException("Synthetic current policy denial.");
        if (fails) registry.Register(new FailingListener(failure));
        var pair = local ? default : InProcessTransport.Create(registry);
        await using ITransport client = local ? new LocalTransport(registry) : pair.client!;
        await using ITransport? server = pair.server;
        var correlation = Guid.NewGuid();
        await using var channel = await client.ConnectToMessageChannelAsync(JsonSerializer.SerializeToElement(
            new Dictionary<string, object?>
            {
                ["type"] = "synthetic-read-only-discovery",
                [ChannelOpenRejectedException.CorrelationProperty] = correlation,
            }));
        var actual = await Record.ExceptionAsync(() => channel.Reader.Completion);
        if (fails) Assert.Same(failure, actual);
        else
        {
            var rejection = Assert.IsType<ChannelOpenRejectedException>(actual);
            Assert.Equal(correlation, rejection.CorrelationId);
            Assert.Equal("no-listener", rejection.ErrorCode);
            Assert.False(string.IsNullOrWhiteSpace(rejection.ChannelId));
        }
    }

    private sealed class FailingListener(Exception failure) : ITransportListener
    {
        public Task<IAsyncDisposable?> OnChannelOpenAsync(JsonElement request, IMessageChannel channel, CancellationToken ct = default)
            => Task.FromException<IAsyncDisposable?>(failure);
        public Task<IAsyncDisposable?> OnStreamOpenAsync(JsonElement request, Stream stream, CancellationToken ct = default)
            => Task.FromResult<IAsyncDisposable?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
