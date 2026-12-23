extern alias ProductionRecovery;

using System.Text.Json;
using AgentSchema;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using ProductionRecoveryTests = ProductionRecovery::Phantom.Workspaces.Tests.RemoteCanonicalHistoryTests;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Fact]
    public Task ProductionLive_LocalUnexpandedCanonicalReattachmentAndEviction_RetainsBothExactFrozenBodies()
        => this.fixture.InvokeAsync(async () =>
        {
            await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
            {
                AgentSessionId = Guid.NewGuid().ToString("N"),
                ConfiguredStore = new InMemoryAgentPersistenceStore(),
                ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"local-live","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            });
            await chat.HistoryPopulated;
            chat.CompleteRunningItem(chat.CreateRunningItem(Enumerable.Range(0, 401).Select(index =>
                new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"ordinary-{index}")] }).ToArray()));
            var argument = new string('a', 4096);
            var result = new string('z', 4096);
            var running = chat.CreateRunningItem([new()
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("local-live", "synthetic",
                    new Dictionary<string, object?> { ["complete"] = argument }),
                    new FunctionResultContent("local-live", result)],
            }]);
            var (browser, window) = await ShowReadyBrowserAsync();
            var source = Assert.IsAssignableFrom<IAgentChatPresentationSource>(chat.PresentationSource);
            using var model = new ChatOutputHtmlModel(Guid.NewGuid().ToString("N"), () => true, [],
                chat.RunningItems, () => false, new BrowserSink(browser), displaySource: source);
            try
            {
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
                var frozen = slot.Model.Source.Contents.Select(content =>
                    Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(content))).ToArray();
                Assert.Equal(2, frozen.Length);
                void AssertFrozen(AgentChatHistoryItem item)
                {
                    Assert.Equal(frozen.Length, item.Contents.Count);
                    for (var index = 0; index < frozen.Length; index++)
                    {
                        var body = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(item.Contents[index]));
                        Assert.Equal(frozen[index].Version, body.Version);
                        Assert.Equal(JsonSerializer.Serialize(frozen[index].Content), JsonSerializer.Serialize(body.Content));
                        Assert.Null(ChatOutputLazyToolBody.Reference(item.Contents[index]));
                    }
                }
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call') !== null");
                await browser.InvokeScript("window.localLiveCall = document.querySelector('.chat-tool-call'); window.localLiveDocument = document;");
                chat.CompleteRunningItem(running);
                await model.DrainHistoryAsync();
                await model.ReattachLocalDisplayHistoryAsync(source);
                await model.DrainHistoryAsync();
                AssertFrozen(model.HistorySlots.Last().Model.Source);
                Assert.Equal("true", await EvalAsync(browser,
                    "document === localLiveDocument && localLiveCall === document.querySelector('.chat-tool-call')"));
                await model.NavigateHistoryAsync(0);
                await model.DrainHistoryAsync();
                Assert.Equal("true", await EvalAsync(browser, "!localLiveCall.isConnected"));
                await model.NavigateHistoryAsync(401);
                await model.DrainHistoryAsync();
                AssertFrozen(model.HistorySlots.Last().Model.Source);
                await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call') !== null");
                await browser.InvokeScript("""
                    for (let element = document.querySelector('.chat-tool-call'); element; element = element.parentElement?.closest('details'))
                      element.open = true;
                    """);
                await model.DrainHistoryAsync();
                Assert.Equal("true", await EvalAsync(browser, $$"""
                    !document.querySelector('[data-display-tool-payload]') &&
                    document.querySelector('.chat-tool-call').textContent.includes({{JsonSerializer.Serialize(argument)}}) &&
                    document.querySelector('.chat-tool-call').parentElement.textContent.includes({{JsonSerializer.Serialize(result)}})
                    """));
                Assert.Equal(0, model.CachedToolPayloadCount);
            }
            finally { model.Dispose(); await model.HistoryProjectionSettled; window.Close(); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionLive_UnexpandedCanonicalReconnectAndEviction_NativeExpansionNeedsNoHistoricalFetch(bool reverse)
        => this.fixture.InvokeAsync(async () =>
        {
            await ProductionRecoveryTests.WithNativeToolBodySnapshotAsync(reverse, 4096, async scenario =>
            {
                var (browser, window) = await ShowReadyBrowserAsync();
                using var model = new ChatOutputHtmlModel(Guid.NewGuid().ToString("N"), () => true, [],
                    scenario.Remote.RunningItems, () => false, new BrowserSink(browser),
                    displaySource: Assert.IsAssignableFrom<IAgentChatPresentationSource>(
                        scenario.Remote.GetService(typeof(IAgentChatPresentationSource))));
                try
                {
                    await model.HistoryLoaded;
                    await model.DrainHistoryAsync();
                    var slot = Assert.Single(Assert.Single(model.RunningModels).MessageSlots);
                    var body = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(slot.Model.Source.Contents[0]));
                    var frozen = slot.Model.Source.Contents.Select(content =>
                        Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(content))).ToArray();
                    Assert.Equal(2, frozen.Length);
                    void AssertFrozen(AgentChatHistoryItem item)
                    {
                        Assert.Equal(frozen.Length, item.Contents.Count);
                        for (var index = 0; index < frozen.Length; index++)
                        {
                            var current = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(item.Contents[index]));
                            Assert.Equal(frozen[index].Version, current.Version);
                            Assert.Equal(JsonSerializer.Serialize(frozen[index].Content), JsonSerializer.Serialize(current.Content));
                            Assert.Null(ChatOutputLazyToolBody.Reference(item.Contents[index]));
                        }
                    }
                    await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call') !== null");
                    await browser.InvokeScript("""
                        window.originalLiveCall = document.querySelector('.chat-tool-call');
                        window.originalLivePair = originalLiveCall.parentElement;
                        window.originalLiveDocument = document;
                        """);
                    Assert.Equal("true", await EvalAsync(browser,
                        "!document.querySelector('[data-display-tool-payload]') && originalLiveCall.textContent.includes('bbbbbbbbbbbbbbbb')"));
                    await scenario.PromoteAsync();
                    await model.DrainHistoryAsync();
                    await scenario.ReconnectAsync(false);
                    await model.DrainHistoryAsync();
                    Assert.Equal("true", await EvalAsync(browser,
                        "document === originalLiveDocument && originalLiveCall === document.querySelector('.chat-tool-call') && originalLivePair.isConnected"));
                    var promoted = model.HistorySlots.Last();
                    AssertFrozen(promoted.Model.Source);
                    var promotedBody = Assert.IsType<AgentLiveToolBody.Body>(AgentLiveToolBody.Available(promoted.Model.Source.Contents[0]));
                    Assert.Equal(body.Version, promotedBody.Version);
                    Assert.Equal(JsonSerializer.Serialize(body.Content), JsonSerializer.Serialize(promotedBody.Content));
                    await model.NavigateHistoryAsync(0);
                    await model.DrainHistoryAsync();
                    Assert.Equal("true", await EvalAsync(browser, "!originalLiveCall.isConnected"));
                    await model.NavigateHistoryAsync(401);
                    await model.DrainHistoryAsync();
                    AssertFrozen(model.HistorySlots.Last().Model.Source);
                    await WaitForNativeHistoryConditionAsync(browser, "document.querySelector('.chat-tool-call') !== null");
                    var wire = scenario.TransportWork();
                    await browser.InvokeScript("""
                        window.restoredLiveCall = document.querySelector('.chat-tool-call');
                        for (let element = restoredLiveCall; element; element = element.parentElement?.closest('details'))
                          element.open = true;
                        """);
                    await model.DrainHistoryAsync();
                    Assert.Equal("true", await EvalAsync(browser,
                        "!document.querySelector('[data-display-tool-payload]') && restoredLiveCall.textContent.includes('bbbbbbbbbbbbbbbb')"));
                    Assert.Equal(wire, scenario.TransportWork());
                    Assert.Equal(0, model.CachedToolPayloadCount);
                }
                finally { model.Dispose(); await model.HistoryProjectionSettled; window.Close(); }
            }, normalInitial: true, ordinaryCount: 401, retainOriginalBodies: false);
        });
}
