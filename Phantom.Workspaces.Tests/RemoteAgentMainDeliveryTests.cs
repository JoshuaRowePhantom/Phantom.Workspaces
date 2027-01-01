using System.Text.Json;
using Avalonia.Headless.XUnit;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ProductionMainCredit_LostBootstrapReceiptRebindsAndRejectsStaleFutureAndRevokedCredit(
        bool reverse, bool physicalParentLoss)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        wire.ReuseMainTransport = !physicalParentLoss;
        IChannelRecoveryControlClient? carrier = null;
        wire.WrapOpened = (request, channel) =>
        {
            if (request.GetProperty("type").GetString() == "attach-agent-session")
                carrier = Assert.IsAssignableFrom<IChannelRecoveryControlClient>(channel);
            return Task.FromResult(channel);
        };
        var lost = new TaskCompletionSource<AgentSessionMainDeliveryReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = new TaskCompletionSource<AgentSessionMainDeliveryReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.BeforeServerFrameAsync = (frame, cancellationToken) =>
        {
            if (frame.GetProperty("type").GetString() != "channel-recovery-result") return ValueTask.FromResult(true);
            var reply = frame.GetProperty("payload").Deserialize<ChannelRecoveryControlReply>()!;
            if (reply.Result is not { } raw || !raw.TryGetProperty("through", out _))
                return ValueTask.FromResult(true);
            var receipt = raw.Deserialize<AgentSessionMainDeliveryReceipt>(AgentSessionProtocolCodec.Options)!;
            Assert.Null(receipt.Error);
            if (lost.TrySetResult(receipt)) return ValueTask.FromResult(false);
            replacement.TrySetResult(receipt);
            return ValueTask.FromResult(true);
        };
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire,
            mainAdmissionCredit: true, interactionControl: true, boundedHistory: false);
        var originalReceipt = await lost.Task.WaitAsync(TestContext.Current.CancellationToken);
        var originalRequest = Assert.Single(wire.MainDeliveryRequests);
        var runtime = fixture.Runtime;
        if (physicalParentLoss) await fixture.ReconnectAcrossParentLossAsync();
        else await fixture.ReconnectWithChangesAsync(static () => { });
        var currentReceipt = await replacement.Task.WaitAsync(TestContext.Current.CancellationToken);
        wire.BeforeServerFrameAsync = null;
        var currentRequest = wire.MainDeliveryRequests.Last();
        Assert.NotEqual(originalReceipt.Nonce, currentReceipt.Nonce);
        Assert.NotEqual(originalRequest.Session.AttachmentGenerationId, currentRequest.Session.AttachmentGenerationId);
        Assert.Equal(fixture.Client.CanonicalAttachmentGeneration, currentRequest.Session.AttachmentGenerationId);
        Assert.Equal(originalRequest.Epoch, currentRequest.Epoch);
        Assert.Same(runtime, fixture.CurrentRuntime());
        foreach (var invalid in new[]
        {
            originalRequest,
            currentRequest with { Through = long.MaxValue },
            currentRequest with { Nonce = Guid.NewGuid() },
            currentRequest with { Through = 0 },
        })
            Assert.Equal("main-admission-denied", (await CreditAsync(invalid)).Error?.Code);
        Assert.Equal(currentReceipt, await CreditAsync(currentRequest));
        var production = Assert.IsType<ProductionRecoveryFixture>(fixture.Owner);
        try
        {
            await production.SetCallerAuthorizationAsync(allowed: false);
            Assert.Equal("main-admission-denied", (await CreditAsync(currentRequest)).Error?.Code);
        }
        finally { await production.SetCallerAuthorizationAsync(allowed: true); }
        Assert.Equal(currentReceipt, await CreditAsync(currentRequest));
        var retiring = fixture.Client.DisposeAsync().AsTask();
        Assert.Same(retiring, fixture.Client.DisposeAsync().AsTask());
        await retiring;

        async Task<AgentSessionMainDeliveryReceipt> CreditAsync(AgentSessionMainDeliveryAcknowledgement request)
        {
            var raw = await carrier!.RecoverAsync(Guid.NewGuid(), JsonSerializer.SerializeToElement(new
            {
                type = "ack-agent-main-delivery", request,
            }, AgentSessionProtocolCodec.Options), TestContext.Current.CancellationToken);
            return raw.Deserialize<AgentSessionMainDeliveryReceipt>(AgentSessionProtocolCodec.Options)!;
        }
    }
}
