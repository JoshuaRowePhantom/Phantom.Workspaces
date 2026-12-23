using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionBodyRecovery_ExactSubsetsTransferToHeldNativeReceiptWithoutPinningFutureVersions(bool reverse)
        => WithNativeToolBodySnapshotAsync(reverse, 786432, async scenario =>
        {
            var source = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
                scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
            var bodies = Assert.IsAssignableFrom<IAgentToolBodySource>(source);
            await using var reader = bodies.RetainToolBodyOwner(referencesOnly: true);
            await using var ordinary = await source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
            var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = false;
            await using var viewer = bodies.RetainToolBodyOwner(new(
                () =>
                {
                    if (!held) return Task.CompletedTask;
                    captured.TrySetResult();
                    return receipt.Task;
                }, _ => { }));
            var original = Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents
                .Select(content => AgentDisplayHistorySerialization.LazyPayloadReference(content)!).ToArray();
            using var first = scenario.RetainRecoverySubset();
            IDisposable? second = null;
            try
            {
                await scenario.ChangeBodiesAsync(false);
                second = scenario.RetainRecoverySubset();
                Assert.Equal(4, scenario.RecoveryReferenceOwners());
                var waiting = scenario.ChangeBodiesAsync(true);
                await scenario.BodyPressureAsync().WaitAsync(TestContext.Current.CancellationToken);
                Assert.False(waiting.IsCompleted);
                held = true;
                first.Dispose();
                await captured.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.False(waiting.IsCompleted);
                Assert.Equal(2, scenario.RecoveryReferenceOwners());
                AIContent[] expected = [scenario.Call, scenario.Result];
                for (var index = 0; index < original.Length; index++)
                    Assert.Equal(JsonSerializer.Serialize(expected[index], AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(await reader.ReadAsync(original[index],
                            TestContext.Current.CancellationToken), AIJsonUtilities.DefaultOptions));
                var page = await ordinary.ReadDisplayHistoryAsync(new() { Snapshot = ordinary.Snapshot },
                    TestContext.Current.CancellationToken);
                Assert.Equal("complete ordinary row 0000",
                    Assert.IsType<TextContent>(Assert.Single(Assert.Single(page.Messages).Message.Contents)).Text);
                receipt.TrySetResult();
                await waiting;
                await scenario.DrainBodyRetirementsAsync();
                Assert.Equal(4, scenario.Ownership().Bodies);
                second.Dispose();
                await scenario.DrainBodyRetirementsAsync();
                Assert.Equal(0, scenario.RecoveryReferenceOwners());
                for (var revision = 0; revision < 24; revision++)
                {
                    await scenario.ChangeBodiesAsync(revision % 2 == 0);
                    await scenario.DrainBodyRetirementsAsync();
                    Assert.Equal(2, scenario.Ownership().Bodies);
                }
                await scenario.PromoteAsync();
                await scenario.DrainBodyRetirementsAsync();
                Assert.Equal(0, scenario.Ownership().Bodies);
            }
            finally { receipt.TrySetResult(); second?.Dispose(); }
        }, normalInitial: true, ordinaryCount: 1, retainOriginalBodies: false);

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task ProductionBodyRecovery_RepeatedCanonicalRecoveryPreservesOriginalGraphAndExactFrozenReads(
        bool reverse, bool physical)
        => WithNativeToolBodySnapshotAsync(reverse, 131072, async scenario =>
        {
            var source = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
                scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
            using var output = new ChatOutputHtmlModel([], scenario.Remote.RunningItems, () => false,
                new RecordingChatOutputHtmlSink());
            try
            {
                await output.AttachDisplayHistoryAsync(source);
                await output.DisplayHistoryHydrated;
                await output.DrainHistoryAsync();
                var original = Assert.Single(output.RunningModels);
                var slot = Assert.Single(original.MessageSlots);
                for (var revision = 0; revision < 24; revision++)
                {
                    TestContext.Current.TestOutputHelper!.WriteLine($"body recovery: revision={revision}; change enter");
                    await scenario.ChangeBodiesAsync(revision % 2 == 0);
                    if (revision % 4 == 3) await scenario.ReconnectAsync(physical);
                    TestContext.Current.TestOutputHelper.WriteLine($"body recovery: revision={revision}; graph/reference drains enter");
                    await output.DrainHistoryAsync();
                    await scenario.DrainBodyRetirementsAsync();
                    Assert.Equal(0, scenario.RecoveryReferenceOwners());
                    Assert.Same(original, Assert.Single(output.RunningModels));
                    Assert.Same(slot, Assert.Single(original.MessageSlots));
                }
                var frozen = await scenario.ReadOriginalBodiesAsync();
                AIContent[] expected = [scenario.Call, scenario.Result];
                for (var index = 0; index < expected.Length; index++)
                    Assert.Equal(JsonSerializer.Serialize(expected[index], AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(frozen[index], AIJsonUtilities.DefaultOptions));
                await scenario.PromoteAsync();
                await output.DrainHistoryAsync();
                Assert.Empty(output.RunningModels);
                Assert.Same(slot.Model, output.HistorySlots.Last().Model);
            }
            catch (Exception primary)
            {
                TestContext.Current.TestOutputHelper!.WriteLine($"body recovery: PRIMARY before cleanup: {primary}");
                throw;
            }
            finally { output.Dispose(); await output.HistoryProjectionSettled; }
        }, normalInitial: true, ordinaryCount: 1, diagnostics: true);
}
