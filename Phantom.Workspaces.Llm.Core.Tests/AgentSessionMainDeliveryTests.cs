using System.Text.Json;
using System.Threading.Channels;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class AgentSessionMainDeliveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalCredit_RequiresActualOwnedReplyEvenAfterMainInputEnds(bool restarting)
    {
        await using var channel = new CreditChannel { HoldReceipt = true };
        var session = Session();
        var receiver = new AgentSessionMainDeliveryReceiver(session, channel, _ => { });
        var stamped = Frame(session, Guid.NewGuid(), 1, 0, 1);
        AgentSessionServerEvent terminal = restarting
            ? new SessionRestartingEvent { ReplacementRuntimeEpoch = new() { Value = Guid.NewGuid() } }
            : new SessionTerminalEvent { Reason = "runtime-stopped", CompletionState = JsonSerializer.SerializeToElement(new { stopped = true }) };
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            stamped.RuntimeEpoch, stamped.Sequence, stamped.CorrelationId, terminal) with { MainDelivery = stamped.MainDelivery };
        receiver.Validate(frame);
        var acknowledging = receiver.AcknowledgeAsync(frame, CancellationToken.None);
        channel.Ended.TrySetResult(null);
        Assert.False(acknowledging.IsCompleted);
        Assert.False(channel.Receipt.Task.IsCompleted);
        var request = Assert.Single(channel.Requests);
        channel.Receipt.TrySetResult(JsonSerializer.SerializeToElement(
            new AgentSessionMainDeliveryReceipt(request.Nonce, request.Through), AgentSessionProtocolCodec.Options));
        await acknowledging;
    }

    [Fact]
    public async Task InteractionGrant_RequiresExactAuthenticatedAdmissionAndDoesNotSurviveTurnover()
    {
        await using var channel = new CreditChannel();
        var session = Session() with { Capabilities = [AgentSessionInteractionControl.Capability] };
        var frame = Frame(session, Guid.NewGuid(), 1, 0, 1) with { MainDelivery = null };
        var grant = new AgentSessionInteractionGrant(session.AgentSessionId, session.ExpectedOwningProfileEntityId,
            session.ExpectedOwnershipGeneration, session.AttachmentToken, session.AttachmentGenerationId, frame.RuntimeEpoch);
        foreach (var invalid in new[]
        {
            grant with { AgentSessionId = "another-session" },
            grant with { OwningProfileEntityId = "another-profile" },
            grant with { OwnershipGeneration = grant.OwnershipGeneration + 1 },
            grant with { AttachmentToken = "another-attachment" },
            grant with { AttachmentGenerationId = Guid.NewGuid() },
            grant with { RuntimeEpoch = new() { Value = Guid.NewGuid() } },
        })
            Assert.Throws<RemoteAgentProtocolException>(() =>
                new AgentSessionInteractionNegotiation(session, channel).Validate(frame with { InteractionGrant = invalid }));
        Assert.Throws<RemoteAgentProtocolException>(() =>
            new AgentSessionInteractionNegotiation(session with { Capabilities = [] }, channel)
                .Validate(frame with { InteractionGrant = grant }));
        await using var unsupported = new CreditChannel { SupportsRecoveryControl = false };
        Assert.Throws<RemoteAgentProtocolException>(() =>
            new AgentSessionInteractionNegotiation(session, unsupported).Validate(frame with { InteractionGrant = grant }));
        var receiver = new AgentSessionInteractionNegotiation(session, channel);
        receiver.Validate(frame with { InteractionGrant = grant });
        Assert.True(receiver.Granted);
        receiver.Validate(frame);
        Assert.True(receiver.Granted);
        Assert.Throws<RemoteAgentProtocolException>(() => receiver.Validate(frame with { InteractionGrant = grant }));
        var replacement = new AgentSessionInteractionNegotiation(session, channel);
        replacement.Validate(frame);
        Assert.False(replacement.Granted);
        Assert.Throws<RemoteAgentProtocolException>(() => replacement.Validate(frame with { InteractionGrant = grant }));
    }

    [Fact]
    public async Task InteractionGrant_InitialReplayFrameAndRestartPreludeHaveIndependentAttachmentNegotiation()
    {
        await using var channel = new CreditChannel();
        var session = Session() with
        {
            Capabilities = [AgentSessionInteractionControl.Capability],
            ReplayCursor = new() { Epoch = AgentSessionProtocolCodecTests.Epoch(), Sequence = 2 },
        };
        var frame = Frame(session, Guid.NewGuid(), 1, 0, 1) with { MainDelivery = null };
        var grant = new AgentSessionInteractionGrant(session.AgentSessionId, session.ExpectedOwningProfileEntityId,
            session.ExpectedOwnershipGeneration, session.AttachmentToken, session.AttachmentGenerationId, frame.RuntimeEpoch);
        var receiver = new AgentSessionInteractionNegotiation(session, channel);
        receiver.Validate(AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            session.ReplayCursor.Value.Epoch, 3, Guid.NewGuid(),
            new SessionRestartingEvent { ReplacementRuntimeEpoch = frame.RuntimeEpoch }));
        Assert.False(receiver.Granted);
        var granted = frame with { InteractionGrant = grant };
        receiver.Validate(granted);
        Assert.True(receiver.Granted);
        Assert.Equal(grant, AgentSessionProtocolCodec.DeserializeFrame(AgentSessionProtocolCodec.SerializeFrame(granted)).InteractionGrant);
        Assert.False(AgentSessionProtocolCodec.SerializeFrame(frame).TryGetProperty("interaction-grant", out _));
        Assert.Throws<RemoteAgentProtocolException>(() =>
            AgentSessionProtocolCodec.SerializeFrame(granted with { InteractionGrant = grant with { AttachmentGenerationId = Guid.Empty } }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostCreditReply_ObservesCarrierEndWithoutConsumingBufferedFramesOrProvingAdmission(bool genuineFailure)
    {
        await using var channel = new CreditChannel { HoldReceipt = true };
        var session = Session();
        var receiver = new AgentSessionMainDeliveryReceiver(session, channel, _ => { });
        var initial = Frame(session, Guid.NewGuid(), 1, 0, 1);
        receiver.Validate(initial);
        var pending = receiver.AcknowledgeAsync(initial, CancellationToken.None);
        Assert.False(pending.IsCompleted);
        await channel.Writer.WriteAsync(JsonSerializer.SerializeToElement(new { retained = "unconsumed MAIN payload" }));
        var failure = genuineFailure ? new InvalidDataException("Synthetic genuine carrier integrity failure.") : null;
        channel.Ended.TrySetResult(failure);
        if (failure is null) await Assert.ThrowsAsync<EndOfStreamException>(() => pending);
        else Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(() => pending));
        Assert.False(channel.Receipt.Task.IsCompleted);
        Assert.Throws<RemoteAgentProtocolException>(() => receiver.Validate(
            initial with { MainDelivery = initial.MainDelivery! with { Ordinal = 2 } }));
        Assert.True(channel.Reader.TryRead(out var buffered));
        Assert.Equal("unconsumed MAIN payload", buffered.GetProperty("retained").GetString());
        var acknowledgement = Assert.Single(channel.Requests);
        channel.Receipt.TrySetResult(JsonSerializer.SerializeToElement(
            new AgentSessionMainDeliveryReceipt(acknowledgement.Nonce, acknowledgement.Through),
            AgentSessionProtocolCodec.Options));
    }

    [Fact]
    public async Task InitialCut_AcknowledgesOnlyAfterEveryFrameWasAdmitted()
    {
        await using var channel = new CreditChannel();
        var session = Session();
        var receiver = new AgentSessionMainDeliveryReceiver(session, channel, _ => { });
        var first = Frame(session, Guid.NewGuid(), 1, 0, 2);
        receiver.Validate(first);
        await receiver.AcknowledgeAsync(first, CancellationToken.None);
        Assert.Empty(channel.Requests);
        var second = first with { MainDelivery = first.MainDelivery! with { Index = 1 } };
        receiver.Validate(second);
        await receiver.AcknowledgeAsync(second, CancellationToken.None);
        var acknowledgement = Assert.Single(channel.Requests);
        Assert.Equal(AgentSessionProtocolCodec.SerializeOpen(session).GetRawText(),
            AgentSessionProtocolCodec.SerializeOpen(acknowledgement.Session).GetRawText());
        Assert.Equal(second.MainDelivery!.Nonce, acknowledgement.Nonce);
        Assert.Equal(1, acknowledgement.Through);
        var live = first with { MainDelivery = first.MainDelivery! with { Ordinal = 2, Count = 1 } };
        receiver.Validate(live);
        await receiver.AcknowledgeAsync(live, CancellationToken.None);
        Assert.Equal([1L, 2L], channel.Requests.Select(request => request.Through));
    }

    [Fact]
    public async Task InvalidNonceOrdinalIndexGenerationAndNegotiation_AreFatalBeforeCredit()
    {
        await using var channel = new CreditChannel();
        var session = Session();
        var initial = Frame(session, Guid.NewGuid(), 1, 0, 1);
        foreach (var stamp in new[]
        {
            initial.MainDelivery! with { Ordinal = 2 },
            initial.MainDelivery! with { Index = 1, Count = 2 },
            initial.MainDelivery! with { AttachmentGenerationId = Guid.NewGuid() },
        })
            Assert.Throws<RemoteAgentProtocolException>(() =>
                new AgentSessionMainDeliveryReceiver(session, channel, _ => { })
                    .Validate(initial with { MainDelivery = stamp }));
        var receiver = new AgentSessionMainDeliveryReceiver(session, channel, _ => { });
        receiver.Validate(initial);
        await receiver.AcknowledgeAsync(initial, CancellationToken.None);
        Assert.Throws<RemoteAgentProtocolException>(() =>
            receiver.Validate(initial with { MainDelivery = initial.MainDelivery! with { Nonce = Guid.NewGuid(), Ordinal = 2 } }));
        Assert.Throws<RemoteAgentProtocolException>(() => receiver.Validate(initial with { MainDelivery = null }));
        var legacy = new AgentSessionMainDeliveryReceiver(session, channel, _ => { });
        legacy.Validate(initial with { MainDelivery = null });
        Assert.Throws<RemoteAgentProtocolException>(() => legacy.Validate(initial));
        Assert.Throws<RemoteAgentProtocolException>(() =>
            new AgentSessionMainDeliveryReceiver(session with { Capabilities = [] }, channel, _ => { }).Validate(initial));
        Assert.Single(channel.Requests);
    }

    [Fact]
    public async Task WrongReceipt_DoesNotAdvanceTheAttachmentAdmissionFrontier()
    {
        await using var channel = new CreditChannel { WrongReceipt = true };
        var session = Session();
        var receiver = new AgentSessionMainDeliveryReceiver(session, channel, _ => { });
        var initial = Frame(session, Guid.NewGuid(), 1, 0, 1);
        receiver.Validate(initial);
        await Assert.ThrowsAsync<RemoteAgentProtocolException>(
            () => receiver.AcknowledgeAsync(initial, CancellationToken.None));
        Assert.Throws<RemoteAgentProtocolException>(() =>
            receiver.Validate(initial with { MainDelivery = initial.MainDelivery! with { Ordinal = 2 } }));
    }

    [Fact]
    public void Codec_PreservesExactDeliveryIdentityAndRejectsMalformedStamps()
    {
        var session = Session();
        var frame = Frame(session, Guid.NewGuid(), 1, 0, 1);
        Assert.Equal(frame.MainDelivery, AgentSessionProtocolCodec.DeserializeFrame(
            AgentSessionProtocolCodec.SerializeFrame(frame)).MainDelivery);
        foreach (var invalid in new[]
        {
            frame.MainDelivery! with { Nonce = Guid.Empty },
            frame.MainDelivery! with { AttachmentGenerationId = Guid.Empty },
            frame.MainDelivery! with { Ordinal = 0 },
            frame.MainDelivery! with { Index = -1 },
            frame.MainDelivery! with { Index = 1 },
            frame.MainDelivery! with { Count = 0 },
            frame.MainDelivery! with { Count = 4098 },
        })
            Assert.Throws<RemoteAgentProtocolException>(() =>
                AgentSessionProtocolCodec.SerializeFrame(frame with { MainDelivery = invalid }));
    }

    private static AgentSessionOpenRequest Session() => AgentSessionProtocolCodecTests.Open() with
    {
        Capabilities = ["main-admission-credit"],
        AttachmentGenerationId = Guid.NewGuid(),
    };

    private static AgentSessionServerFrame Frame(AgentSessionOpenRequest session, Guid nonce, long ordinal, int index, int count)
        => AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            AgentSessionProtocolCodecTests.Epoch(), 1, Guid.NewGuid(), new BusyChangedEvent { IsBusy = false }) with
        {
            MainDelivery = new(nonce, session.AttachmentGenerationId, ordinal, index, count),
        };

    private sealed class CreditChannel : IMessageChannel, IChannelRecoveryControlClient
    {
        public bool SupportsRecoveryControl { get; init; } = true;
        private readonly Channel<JsonElement> messages = Channel.CreateUnbounded<JsonElement>();
        internal List<AgentSessionMainDeliveryAcknowledgement> Requests { get; } = [];
        internal bool WrongReceipt { get; init; }
        internal bool HoldReceipt { get; init; }
        internal TaskCompletionSource<JsonElement> Receipt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Exception?> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<Exception?> CarrierEnded => this.Ended.Task;
        public ChannelWriter<JsonElement> Writer => this.messages.Writer;
        public ChannelReader<JsonElement> Reader => this.messages.Reader;
        public Task<JsonElement> RecoverAsync(Guid operationId, JsonElement request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = request.GetProperty("request")
                .Deserialize<AgentSessionMainDeliveryAcknowledgement>(AgentSessionProtocolCodec.Options)!;
            this.Requests.Add(value);
            if (this.HoldReceipt) return this.Receipt.Task;
            return Task.FromResult(JsonSerializer.SerializeToElement(new AgentSessionMainDeliveryReceipt(
                this.WrongReceipt ? Guid.NewGuid() : value.Nonce, value.Through), AgentSessionProtocolCodec.Options));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
