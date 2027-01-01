using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MainReceiveDrain_JoinsOriginalPumpReservationAfterActualDeliveryAcknowledgement(bool reverse)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        wire.UseReverse = reverse;
        await using var fixture = await ProductionRecoveryFixture.CreateAsync(wire, normalProductionRequests: true);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(fixture.Source);
        await output.DisplayHistoryHydrated;
        await fixture.Client.DrainAdmittedMainReceivesAsync();
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Client.MainDeliveryAcknowledged = _ =>
        {
            acknowledged.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        };
        try
        {
            fixture.Runtime.Chat.History.Add(new()
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("Original receive owner")],
            });
            await acknowledged.Task.WaitAsync(TestContext.Current.CancellationToken);
            var receiveRetirement = fixture.Client.DrainAdmittedMainReceivesAsync();
            Assert.False(receiveRetirement.IsCompleted);
            Assert.Equal(1, fixture.Client.MainReceiveOwnership.Records);
            release.Set();
            await receiveRetirement;
            await fixture.Runtime.DrainPublicationsAsync();
            await fixture.Runtime.WrittenPublicationsReleased;
            await fixture.Remote.DrainAdmittedFramesAsync();
            await fixture.Client.DrainAdmittedMainReceivesAsync();
            Assert.Equal(0, fixture.Client.MainReceiveOwnership.Records);
            Assert.Equal(0, fixture.Client.MainReceiveOwnership.Bytes);
        }
        finally
        {
            release.Set();
            fixture.Client.MainDeliveryAcknowledged = null;
        }
    }
}
