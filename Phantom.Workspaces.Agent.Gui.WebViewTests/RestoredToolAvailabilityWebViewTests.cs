using System.Text.Json;
using AgentSchema;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("retry")]
    [InlineData("cancel")]
    public Task RestoredAvailability_ExactNativeTargetCoalescesAndRetiresWithoutAffectingLiveBodies(string outcome)
        => this.fixture.InvokeAsync(async () =>
        {
            var store = new ProductionPrefixStore { FailFirstBody = outcome == "retry" };
            var payload = new string('x', 8192) + " complete restored argument";
            var call = new FunctionCallContent("restored-only", "synthetic",
                new Dictionary<string, object?> { ["payload"] = payload });
            var session = Guid.NewGuid().ToString("N");
            await store.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = session },
                NewMessages = Enumerable.Range(0, 401).Select(index => index == 400
                    ? new ChatMessage(ChatRole.Assistant, [call])
                    : new ChatMessage(ChatRole.User, $"restored ordinary {index}")).ToArray(),
            });
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = session, ConfiguredStore = store,
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"restored-only","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            });
            var (browser, window) = await ShowReadyBrowserAsync();
            using var model = new ChatOutputHtmlModel(Guid.NewGuid().ToString("N"), () => true, [],
                chat.RunningItems, () => false, new BrowserSink(browser), displaySource: chat.PresentationSource);
            try
            {
                await model.InitialDisplayReady;
                await store.Display.OlderReadEntered.Task;
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelector('.chat-tool-call [data-display-tool-payload]') !== null");
                Assert.Equal(0, store.Display.ToolReads);
                await browser.InvokeScript("""
                    window.restoredOnlyCall = document.querySelector('.chat-tool-call [data-display-tool-payload]').closest('.chat-tool-call');
                    """);
                using var address = JsonDocument.Parse(Assert.IsType<string>(await browser.InvokeScript("""
                    ({ target: restoredOnlyCall.id, reference: JSON.parse(
                      restoredOnlyCall.querySelector('[data-display-tool-payload]').dataset.displayToolPayload) })
                    """)));
                var target = Assert.IsType<string>(address.RootElement.GetProperty("target").GetString());
                var reference = Assert.IsType<AgentDisplayToolPayloadReference>(
                    address.RootElement.GetProperty("reference").Deserialize<AgentDisplayToolPayloadReference>());
                var first = model.LoadToolBodyAsync(target, reference);
                var second = model.LoadToolBodyAsync(target, reference);
                await store.BodyEntered.Task;
                Assert.Equal(1, store.BodyRequests);
                if (outcome == "cancel") model.Dispose();
                else store.ReleaseBody.TrySetResult();
                await Task.WhenAll(first, second);
                if (outcome == "cancel")
                {
                    Assert.Equal(0, model.CachedToolPayloadCount);
                    Assert.Equal("true", await EvalAsync(browser,
                        "!restoredOnlyCall.hasAttribute('data-details-target') && restoredOnlyCall.querySelector('[data-display-tool-payload]') !== null"));
                    return;
                }
                if (outcome == "retry")
                {
                    await WaitForNativeHistoryConditionAsync(browser,
                        "restoredOnlyCall.querySelector('[data-display-tool-retry]') !== null");
                    Assert.Equal(0, model.CachedToolPayloadCount);
                    await model.LoadToolBodyAsync(target, reference);
                }
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, "restoredOnlyCall.hasAttribute('data-details-target')");
                await AssertNativeToolPayloadAsync(browser, target, call, "payload: " + payload);
                Assert.Equal(outcome == "retry" ? 2 : 1, store.BodyRequests);
                Assert.Equal(outcome == "retry" ? 2 : 1, store.Display.ToolReads);
                Assert.Equal("true", await EvalAsync(browser,
                    "restoredOnlyCall === document.getElementById(restoredOnlyCall.id) && !restoredOnlyCall.querySelector('[data-display-tool-payload]')"));
            }
            finally
            {
                store.ReleaseBody.TrySetResult();
                store.Display.ReleaseOlderReads.TrySetResult();
                model.Dispose();
                await model.HistoryProjectionSettled;
                window.Close();
            }
        });
}
