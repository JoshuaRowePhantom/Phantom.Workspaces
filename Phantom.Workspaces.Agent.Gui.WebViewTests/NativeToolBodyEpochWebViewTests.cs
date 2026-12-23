extern alias ProductionRecovery;

using ProductionRecoveryTests = ProductionRecovery::Phantom.Workspaces.Tests.RemoteCanonicalHistoryTests;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Fact]
    public Task ProductionEpochReplacement_HeldActualControlAndNativeReceiptKeepExactOriginalOwners()
        => this.fixture.InvokeAsync(async () =>
        {
            await ProductionRecoveryTests.WithNativeToolBodySnapshotAsync(false, 131072, async scenario =>
            {
                await using var native = await this.OpenNativeBodyRecipientAsync(scenario.Remote);
                var bodies = Assert.IsAssignableFrom<IAgentToolBodySource>(
                    scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
                await using var reader = bodies.RetainToolBodyOwner(referencesOnly: true);
                var reference = Assert.IsType<AgentDisplayToolPayloadReference>(
                    AgentDisplayHistorySerialization.LazyPayloadReference(
                        Assert.Single(Assert.Single(scenario.Remote.RunningItems).Items).Contents[0]));
                using var pin = reader.RetainReference(reference);
                var gates = scenario.HoldNextOriginalRead();
                Task? restart = null;
                Task<AIContent>? reading = null;
                var phase = "holding admitted original immutable body";
                try
                {
                    reading = reader.ReadAsync(reference, TestContext.Current.CancellationToken);
                    await gates.ReadEntered.WaitAsync(TestContext.Current.CancellationToken);
                    Assert.False(reading.IsCompleted);
                    gates.ReleaseRead();
                    await gates.ControlEntered.WaitAsync(TestContext.Current.CancellationToken);
                    Assert.False(reading.IsCompleted);
                    await native.CaptureInteractionAsync();
                    await native.Browser.InvokeScript("window.holdNativeAck = true;");
                    var changed = await scenario.ChangeBodiesAsync(false);
                    await native.NativeAckHeld.WaitAsync(TestContext.Current.CancellationToken);
                    await scenario.PromoteAsync();
                    var publication = native.Model.DrainHistoryAsync();
                    Assert.False(publication.IsCompleted);
                    phase = "crossing actual committed restart presentation fence";
                    var oldEpoch = scenario.Remote.RestartClient.RestartIdentity!.RuntimeEpoch;
                    restart = scenario.RestartRuntimeAsync();
                    await scenario.RestartRetirementEntered.WaitAsync(TestContext.Current.CancellationToken);
                    Assert.False(restart.IsCompleted);
                    Assert.False(reading.IsCompleted);
                    Assert.False(publication.IsCompleted);
                    await native.AssertOwnersAsync();
                    await native.AssertInteractionAsync();
                    phase = "retiring exact admitted CONTROL result";
                    gates.ReleaseControl();
                    Assert.Equal(JsonSerializer.Serialize<AIContent>(scenario.Call, AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(await reading, AIJsonUtilities.DefaultOptions));
                    Assert.False(publication.IsCompleted);
                    phase = "retiring original native receipt and recovering replacement";
                    await native.Browser.InvokeScript("releaseNativeAcks();");
                    await publication;
                    await restart;
                    await native.Model.DrainHistoryAsync();
                    Assert.NotEqual(oldEpoch, scenario.Remote.RestartClient.RestartIdentity!.RuntimeEpoch);
                    await native.AssertOwnersAsync();
                    await native.AssertInteractionAsync();
                    await native.ExpandAsync(changed);
                    await native.AssertOwnersAsync();
                    await scenario.AssertRetiredContentReadRefusedAsync();
                }
                catch (Exception error)
                {
                    this.output.WriteLine($"HELD EPOCH primary phase={phase}; {error}");
                    throw;
                }
                finally
                {
                    gates.ReleaseRead();
                    gates.ReleaseControl();
                    await native.Browser.InvokeScript("releaseNativeAcks();");
                    if (reading is not null) await reading;
                    if (restart is not null) await restart;
                }
            }, normalInitial: true, retainOriginalBodies: false, diagnostics: true);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionCanonicalAppend_AdoptedNativeFramesSurviveNeighboringToolRows(bool transient)
        => this.fixture.InvokeAsync(async () =>
        {
            await ProductionRecoveryTests.WithNativeToolBodySnapshotAsync(false, 65536, async scenario =>
            {
                await using var native = await this.OpenNativeBodyRecipientAsync(scenario.Remote);
                await native.ExpandAsync([scenario.Call, scenario.Result]);
                await native.CloseBodiesAsync();
                await scenario.PromoteAsync();
                await native.Model.DrainHistoryAsync();
                await native.AssertOwnersAsync();
                await native.CaptureInteractionAsync();
                await scenario.AppendHistoryAsync(transient);
                await native.Model.DrainHistoryAsync();
                await native.AssertOwnersAsync();
                await native.AssertInteractionAsync();
                await native.ExpandAsync([scenario.Call, scenario.Result]);
                await native.AssertOwnersAsync();
            }, normalInitial: true, retainOriginalBodies: false, ordinaryCount: 64);
        });

    [Fact]
    public Task ProductionEpochReplacement_RealRestartRetainsOriginalNativeCanonicalOwners()
        => this.fixture.InvokeAsync(async () =>
        {
            await ProductionRecoveryTests.WithNativeToolBodySnapshotAsync(false, 131072, async scenario =>
            {
                await using var native = await this.OpenNativeBodyRecipientAsync(scenario.Remote);
                var phase = "expanding original complete bodies";
                try
                {
                    await native.ExpandAsync([scenario.Call, scenario.Result]);
                    phase = "closing original bodies";
                    await native.CloseBodiesAsync();
                    phase = "promoting original producer";
                    await scenario.PromoteAsync();
                    phase = "draining canonical promotion";
                    await native.Model.DrainHistoryAsync();
                    phase = "asserting canonical owners";
                    await native.AssertOwnersAsync();
                    phase = "capturing original interaction";
                    await native.CaptureInteractionAsync();
                    var previous = scenario.Remote.RestartClient.RestartIdentity!;

                    phase = "restarting actual runtime";
                    await scenario.RestartRuntimeAsync();
                    phase = "draining replacement canonical history";
                    await native.Model.DrainHistoryAsync();

                    Assert.NotEqual(previous.RuntimeEpoch,
                        scenario.Remote.RestartClient.RestartIdentity!.RuntimeEpoch);
                    phase = "asserting replacement owners and interaction";
                    await native.AssertOwnersAsync();
                    await native.AssertInteractionAsync();
                    phase = "publishing from the actual replacement provider and repairing its transient slot";
                    var repaired = await scenario.ExerciseReplacementProducerAsync();
                    await native.Model.DrainHistoryAsync();
                    var complete = await native.Model.CaptureCanonicalDisplayHistoryAsync();
                    var subscription = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(
                        scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
                    var disclosed = new AIContent[repaired.Contents.Length];
                    for (var index = 0; index < disclosed.Length; index++)
                    {
                        var reference = Assert.IsType<AgentDisplayToolPayloadReference>(
                            AgentDisplayHistorySerialization.LazyPayloadReference(complete[repaired.Index].Contents[index]));
                        disclosed[index] = await subscription.ReadDisplayToolPayloadAsync(new()
                        {
                            AgentSessionId = subscription.Snapshot.AgentSessionId, Payload = reference,
                        }, TestContext.Current.CancellationToken);
                    }
                    Assert.Equal(JsonSerializer.Serialize(repaired.Contents, AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(disclosed, AIJsonUtilities.DefaultOptions));
                    Assert.Equal("replacement provider complete", string.Concat(complete
                        .Last(item => item.Role == ChatRole.Assistant).Contents.OfType<TextContent>().Select(item => item.Text)));
                    Assert.Contains("replacement provider complete", scenario.ReadCompleteCanonicalReplay(), StringComparison.Ordinal);
                    await native.AssertOwnersAsync();
                    await native.AssertInteractionAsync();
                    phase = "reading complete replacement bodies";
                    await native.ExpandAsync([scenario.Call, scenario.Result]);
                    await native.AssertOwnersAsync();
                }
                catch (Exception error)
                {
                    this.output.WriteLine($"EPOCH primary phase={phase}; {error}");
                    ObserveRemoteErrors(error);
                    throw;
                }
            }, normalInitial: true, retainOriginalBodies: false, diagnostics: true, ordinaryCount: 64);

            void ObserveRemoteErrors(Exception error)
            {
                if (error is Phantom.Workspaces.Llm.Remote.RemoteAgentSessionException remote)
                    this.output.WriteLine($"EPOCH remote code={remote.Code}; operation={remote.Operation}; " +
                        $"retryable={remote.IsRetryable}; correlation={remote.CorrelationId}");
                if (error is AggregateException aggregate)
                    foreach (var inner in aggregate.InnerExceptions) ObserveRemoteErrors(inner);
                else if (error.InnerException is { } inner) ObserveRemoteErrors(inner);
            }
        });
}
