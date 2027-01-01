using System.Text.Json;
using System.Threading.Channels;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;
using Phantom.Workspaces.Transport.Local;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class AgentSessionFeatureDiscoveryTests
{
    [Fact]
    public async Task Discovery_ExplicitUnsupportedUsesExactLegacyOpenAndRetiresOwnership()
    {
        await using var transport = new LocalTransport(new TransportRegistry());
        var desired = Desired();
        var accounting = new ProjectionOwnershipAccounting();
        var features = await AgentSessionFeatureDiscovery.DiscoverAsync(transport, desired, accounting, CancellationToken.None);
        Assert.Null(features);
        var wire = AgentSessionProtocolCodec.SerializeOpen(AgentSessionFeatureDiscovery.Negotiate(desired, features));
        Assert.False(wire.TryGetProperty("attachment-generation-id", out _));
        Assert.False(wire.TryGetProperty("canonical-display-resume", out _));
        Assert.Equal(["bounded-history", "replay"], wire.GetProperty("capabilities").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(0, accounting.Snapshot.Records);
        Assert.Equal(0, accounting.Snapshot.Bytes);
        Assert.Equal(1, accounting.Snapshot.PeakRecords);
    }

    [Fact]
    public async Task Discovery_AuthenticatedSupportIsFreshInformationNotAnAttachmentGrantOrCache()
    {
        await using var transport = new FeatureTransport();
        var accounting = new ProjectionOwnershipAccounting();
        var desired = Desired();
        var first = await AgentSessionFeatureDiscovery.DiscoverAsync(transport, desired, accounting, CancellationToken.None);
        var second = await AgentSessionFeatureDiscovery.DiscoverAsync(transport, desired, accounting, CancellationToken.None);
        Assert.NotEqual(first!.CorrelationId, second!.CorrelationId);
        var initial = AgentSessionFeatureDiscovery.Negotiate(desired, first);
        var replacement = AgentSessionFeatureDiscovery.Negotiate(desired, second);
        Assert.NotEqual(Guid.Empty, initial.AttachmentGenerationId);
        Assert.NotEqual(initial.AttachmentGenerationId, replacement.AttachmentGenerationId);
        Assert.Equal(desired.Capabilities, initial.Capabilities);
        Assert.Equal(2, transport.Opens);
        Assert.Equal(2, transport.Disposals);
        Assert.Equal(0, accounting.Snapshot.Records);
        Assert.Equal(0, accounting.Snapshot.Bytes);
        Assert.Equal(1, accounting.Snapshot.PeakRecords);
    }

    [Theory]
    [InlineData("correlation")]
    [InlineData("schema")]
    [InlineData("identity")]
    [InlineData("capability")]
    [InlineData("denial")]
    [InlineData("eof")]
    [InlineData("integrity")]
    [InlineData("cleanup")]
    [InlineData("oversize")]
    [InlineData("unknown-member")]
    public async Task Discovery_GenuineFailuresNeverBecomeUnsupportedOrTriggerAnotherOpen(string fault)
    {
        var failure = new InvalidDataException("Synthetic genuine discovery failure.");
        await using var transport = new FeatureTransport { Fault = fault, Failure = failure };
        var accounting = new ProjectionOwnershipAccounting();
        var error = await Record.ExceptionAsync(() =>
            AgentSessionFeatureDiscovery.DiscoverAsync(transport, Desired(), accounting, CancellationToken.None));
        Assert.NotNull(error);
        if (fault == "cleanup") Assert.Same(failure, error);
        else if (fault == "integrity") Assert.Same(failure, Assert.IsType<ChannelClosedException>(error).InnerException);
        else if (fault == "denial") Assert.Equal("feature-discovery-denied", Assert.IsType<RemoteAgentSessionException>(error).Code);
        else if (fault == "unknown-member") Assert.IsType<JsonException>(error);
        else if (fault != "eof") Assert.IsType<RemoteAgentProtocolException>(error);
        Assert.Equal(1, transport.Opens);
        Assert.Equal(1, transport.Disposals);
        Assert.Equal(0, accounting.Snapshot.Records);
        Assert.Equal(0, accounting.Snapshot.Bytes);
    }

    [Fact]
    public async Task Discovery_ClientWithoutControlPreservesLegacyAdmissionDespiteServerSupport()
    {
        await using var transport = new FeatureTransport { SupportsControl = false };
        var desired = Desired();
        var features = await AgentSessionFeatureDiscovery.DiscoverAsync(transport, desired,
            new ProjectionOwnershipAccounting(), CancellationToken.None);
        Assert.NotNull(features);
        Assert.Empty(features.Capabilities);
        var negotiated = AgentSessionFeatureDiscovery.Negotiate(desired, features);
        Assert.Equal(Guid.Empty, negotiated.AttachmentGenerationId);
        Assert.Equal(["bounded-history", "replay"], negotiated.Capabilities);
        Assert.Equal(1, transport.Opens);
        Assert.Equal(1, transport.Disposals);
    }

    [Fact]
    public async Task Discovery_InvalidDesiredOpenCannotBeNormalizedIntoAProbeOrLegacyRetry()
    {
        await using var transport = new FeatureTransport();
        var accounting = new ProjectionOwnershipAccounting();
        var desired = Desired() with { Capabilities = ["replay", "replay"] };
        await Assert.ThrowsAsync<RemoteAgentProtocolException>(() =>
            AgentSessionFeatureDiscovery.DiscoverAsync(transport, desired, accounting, CancellationToken.None));
        Assert.Equal(0, transport.Opens);
        Assert.Equal(0, accounting.Snapshot.AdmittedRecords);
        await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => Task.FromResult(
            AgentSessionProtocolCodec.SerializeOpen(AgentSessionFeatureDiscovery.Legacy(desired))));
    }

    [Fact]
    public async Task Discovery_OversizeRequestCannotOpenAnotherOwnershipScope()
    {
        await using var transport = new FeatureTransport();
        var accounting = new ProjectionOwnershipAccounting();
        var desired = Desired() with { AgentSessionId = new string('x', AgentSessionFeatureDiscovery.RequestByteLimit) };
        await Assert.ThrowsAsync<RemoteAgentProtocolException>(() =>
            AgentSessionFeatureDiscovery.DiscoverAsync(transport, desired, accounting, CancellationToken.None));
        Assert.Equal(0, transport.Opens);
        Assert.Equal(0, accounting.Snapshot.AdmittedRecords);
        Assert.Equal(0, accounting.Snapshot.AdmittedBytes);
    }

    [Fact]
    public async Task Discovery_CancellationRetainsOwnershipUntilActualChannelRetirement()
    {
        using var cancellation = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retiring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var transport = new FeatureTransport
        {
            Fault = "hold",
            RetireAsync = async () => { retiring.TrySetResult(); await release.Task; },
        };
        var accounting = new ProjectionOwnershipAccounting();
        var pending = AgentSessionFeatureDiscovery.DiscoverAsync(transport, Desired(), accounting, cancellation.Token);
        try
        {
            cancellation.Cancel();
            await retiring.Task;
            Assert.False(pending.IsCompleted);
            Assert.Equal(1, accounting.Snapshot.Records);
            Assert.True(accounting.Snapshot.Bytes > 0);
            Assert.Equal(1, transport.Opens);
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, transport.Disposals);
        Assert.Equal(0, accounting.Snapshot.Records);
        Assert.Equal(0, accounting.Snapshot.Bytes);
    }

    [Fact]
    public async Task Discovery_PrimaryAndCleanupFailureRemainExplicitAndResultLivesUntilRetirement()
    {
        var cleanup = new InvalidDataException("Synthetic discovery cleanup failure.");
        var accounting = new ProjectionOwnershipAccounting();
        await using var transport = new FeatureTransport
        {
            Fault = "correlation",
            RetireAsync = () =>
            {
                Assert.Equal(1, accounting.Snapshot.Records);
                Assert.True(accounting.Snapshot.Bytes > 0);
                return ValueTask.FromException(cleanup);
            },
        };
        var error = await Assert.ThrowsAsync<AggregateException>(() =>
            AgentSessionFeatureDiscovery.DiscoverAsync(transport, Desired(), accounting, CancellationToken.None));
        Assert.IsType<RemoteAgentProtocolException>(error.InnerExceptions[0]);
        Assert.Same(cleanup, error.InnerExceptions[1]);
        Assert.Equal(1, transport.Opens);
        Assert.Equal(1, transport.Disposals);
        Assert.Equal(0, accounting.Snapshot.Records);
        Assert.Equal(0, accounting.Snapshot.Bytes);
    }

    [Fact]
    public async Task VersionThreeClientRejectsVersionTwoPeerBeforeAttachment()
    {
        var accounting = new ProjectionOwnershipAccounting();
        await using var transport = new FeatureTransport { Fault = "legacy-protocol" };
        var error = await Assert.ThrowsAsync<RemoteAgentProtocolException>(() =>
            AgentSessionFeatureDiscovery.DiscoverAsync(transport, Desired(), accounting, CancellationToken.None));
        Assert.Equal("Unsupported protocol version.", error.Message);
        Assert.Equal(1, transport.Opens);
        Assert.Equal(1, transport.Disposals);
        Assert.Equal(0, accounting.Snapshot.Records);
    }

    private static AgentSessionOpenRequest Desired() => AgentSessionProtocolCodecTests.Open() with
    {
        Capabilities = ["bounded-history", "replay", "main-admission-credit", AgentSessionInteractionControl.Capability],
    };

    private sealed class FeatureTransport : ITransport
    {
        internal int Opens;
        internal int Disposals;
        internal string? Fault { get; init; }
        internal Exception? Failure { get; init; }
        internal Func<ValueTask>? RetireAsync { get; init; }
        internal bool SupportsControl { get; init; } = true;
        public Task<IMessageChannel> ConnectToMessageChannelAsync(JsonElement raw, CancellationToken ct = default)
        {
            this.Opens++;
            Assert.Equal(AgentSessionFeatureDiscovery.Route, raw.GetProperty("type").GetString());
            var request = raw.Deserialize<AgentSessionFeatureRequest>(AgentSessionProtocolCodec.Options)!;
            Assert.Equal(AgentSessionOpenIntent.Status, request.Session.OpenIntent);
            Assert.Equal(Guid.Empty, request.Session.AttachmentGenerationId);
            Assert.DoesNotContain("main-admission-credit", request.Session.Capabilities);
            Assert.Null(request.Session.CanonicalDisplayResume);
            var response = new AgentSessionFeatureResult(request.CorrelationId, AgentSessionProtocol.Version,
                request.Session.AgentSessionId, request.Session.ExpectedOwningProfileEntityId,
                request.Session.ExpectedOwnershipGeneration, 1, AgentSessionFeatureDiscovery.ExtendedCapabilities);
            response = this.Fault switch
            {
                "correlation" => response with { CorrelationId = Guid.NewGuid() },
                "schema" => response with { OpenSchemaVersion = 2 },
                "legacy-protocol" => response with { ProtocolVersion = 2 },
                "identity" => response with { AgentSessionId = "another-session" },
                "capability" => response with { Capabilities = ["unknown-capability"] },
                "oversize" => response with { Capabilities = [new string('x', AgentSessionFeatureDiscovery.ResponseByteLimit)] },
                "denial" => response with { Error = new()
                {
                    Code = "feature-discovery-denied", Operation = AgentSessionFeatureDiscovery.Route,
                    Message = "Synthetic policy denial.", IsRetryable = false, CorrelationId = request.CorrelationId,
                } },
                _ => response,
            };
            var channel = new FeatureChannel(this);
            if (this.Fault == "integrity") channel.Writer.TryComplete(this.Failure);
            else if (this.Fault == "eof") channel.Writer.TryComplete();
            else if (this.Fault == "unknown-member")
                channel.Writer.TryWrite(JsonSerializer.SerializeToElement(new { unexpected = true }, AgentSessionProtocolCodec.Options));
            else if (this.Fault != "hold")
                channel.Writer.TryWrite(JsonSerializer.SerializeToElement(response, AgentSessionProtocolCodec.Options));
            return Task.FromResult<IMessageChannel>(channel);
        }
        public Task<Stream> ConnectToStreamAsync(JsonElement request, CancellationToken ct = default)
            => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        private sealed class FeatureChannel(FeatureTransport owner) : IMessageChannel, IChannelRecoveryControlClient
        {
            private readonly Channel<JsonElement> messages = Channel.CreateBounded<JsonElement>(1);
            public ChannelReader<JsonElement> Reader => this.messages.Reader;
            public ChannelWriter<JsonElement> Writer => this.messages.Writer;
            public bool SupportsRecoveryControl => owner.SupportsControl;
            public Task<JsonElement> RecoverAsync(Guid operationId, JsonElement request, CancellationToken cancellationToken)
                => throw new NotSupportedException("Discovery does not execute CONTROL commands.");
            public ValueTask DisposeAsync()
            {
                owner.Disposals++;
                return owner.RetireAsync is { } retire ? retire() :
                    owner.Fault == "cleanup" ? ValueTask.FromException(owner.Failure!) : ValueTask.CompletedTask;
            }
        }
    }
}
