extern alias ProductionRecovery;

using LocalFactoryTests = ProductionRecovery::Phantom.Workspaces.Tests.LocalOwnerFactoryNativeFixture;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Avalonia.VisualTree;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Fact]
    [Trait("Category", "SlowDocker")]
    public Task LocalOwnerFactoryRestart_OriginalNativeOwnersAdoptCurrentSourceAndExactTransientRepair()
        => this.fixture.InvokeAsync(async () =>
        {
            await LocalFactoryTests.WithLocalOwnerFactoryNativeAsync(async scenario =>
            {
                await using var native = await this.OpenNativeBodyRecipientAsync(scenario.OriginalChat, scenario.Startup);
                var editor = native.Editor;
                var model = native.Model;
                var browser = native.Browser;
                var control = Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>());
                await native.ExpandAsync([scenario.Call, scenario.Result]);
                await native.CloseBodiesAsync();
                var owner = Assert.IsType<LocalAgentToolBodyOwner>(model.LocalToolBodies);
                var reference = owner.CurrentReferences()[0];
                using var pin = owner.RetainReference(reference);
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releasedSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var release = new ManualResetEventSlim();
                owner.BeforeReadCapture = () =>
                {
                    entered.TrySetResult();
                    // Hold the actual archive capture only on its worker, not the native/UI thread.
                    release.Wait();
                };
                owner.SourceReleaseObserved = () => releasedSource.TrySetResult();
                var reading = owner.ReadAsync(reference, TestContext.Current.CancellationToken);
                Task? restarting = null;
                try
                {
                    await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
                    await native.CaptureInteractionAsync();
                    await browser.InvokeScript("window.holdNativeAck = true;");
                    var changedBodies = scenario.ChangeOriginalBody();
                    await native.NativeAckHeld.WaitAsync(TestContext.Current.CancellationToken);
                    scenario.PromoteOriginal();
                    var publication = model.DrainHistoryAsync();
                    restarting = scenario.Restart();
                    await scenario.RetirementEntered.WaitAsync(TestContext.Current.CancellationToken);
                    await releasedSource.Task.WaitAsync(TestContext.Current.CancellationToken);
                    Assert.False(restarting.IsCompleted);
                    Assert.False(reading.IsCompleted);
                    Assert.False(publication.IsCompleted);
                    release.Set();
                    Assert.Equal(JsonSerializer.Serialize<AIContent>(scenario.Call, AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(await reading, AIJsonUtilities.DefaultOptions));
                    Assert.False(restarting.IsCompleted);
                    await browser.InvokeScript("releaseNativeAcks();");
                    await publication;
                    await restarting;
                    Assert.Same(editor, native.Editor);
                    Assert.Same(browser, native.Browser);
                    Assert.Same(model, native.Model);
                    Assert.Same(control, Assert.Single(editor.GetVisualDescendants().OfType<AgentChatOutputControl>()));
                    Assert.Same(model, typeof(AgentChatOutputControl).GetField("outputModel",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control));
                    Assert.Same(owner, model.LocalToolBodies);
                    await model.DisplayHistoryHydrated;
                    await model.DrainHistoryAsync();
                    await native.AssertOwnersAsync();
                    await native.AssertInteractionAsync();
                    await native.ExpandAsync(changedBodies);
                    await native.CloseBodiesAsync();
                    await native.AssertOwnersAsync();
                    var complete = await model.CaptureCanonicalDisplayHistoryAsync();
                    Assert.Equal(1, model.CapturedUnavailableDisplayRows);
                    Assert.Contains(complete, item => item.Contents.OfType<TextContent>().Any(content =>
                        content.Text == "exact covering local producer repair"));
                    Assert.DoesNotContain(complete, item => item.Contents.OfType<TextContent>().Any(content =>
                        content.Text == "unavailable local transient revision"));
                    Assert.Equal(JsonSerializer.Serialize<AIContent>(scenario.Call, AIJsonUtilities.DefaultOptions),
                        JsonSerializer.Serialize(await owner.ReadAsync(reference, TestContext.Current.CancellationToken),
                            AIJsonUtilities.DefaultOptions));
                    await scenario.RunReplacementProvider();
                    await model.DrainHistoryAsync();
                    await native.AssertOwnersAsync();
                    await native.AssertInteractionAsync();
                }
                finally
                {
                    release.Set();
                    owner.BeforeReadCapture = null;
                    owner.SourceReleaseObserved = null;
                    await browser.InvokeScript("releaseNativeAcks();");
                    await reading;
                    if (restarting is not null) await restarting;
                }
            });
        });
}
