using System.Text.Json;
using Phantom.Workspaces.Agent.Gui.Controls;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Category", "WebView")]
    public Task NativeRetirement_QuarantinesOldSubtreeAndFencesReplacementGeneration(bool legacy, bool interrupt)
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, _) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                var generation = legacy ? null : "retiring-subtree";
                if (generation is not null)
                    web.PostMessageToJavaScript(ChatOutputBrowserCommands.BeginGeneration(generation));
                var content = "<div id=\"retiring-native-root\">" +
                    string.Concat(Enumerable.Repeat("<span>bounded retiring descendant</span>", 160)) + "</div>";
                web.PostMessageToJavaScript(generation is null
                    ? ChatOutputBrowserCommands.Update("chat-history-container", "append", content)
                    : ChatOutputBrowserCommands.Update("chat-history-container", "append", content, generation));
                var remove = generation is null ? ChatOutputBrowserCommands.Remove("retiring-native-root")
                    : ChatOutputBrowserCommands.Remove("retiring-native-root", generation);
                await web.EndBatchAsync();
                var applied = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                web.JavaScriptMessageReceived += (_, message) =>
                {
                    const string prefix = "native-retirement-complete:";
                    if (message.StartsWith(prefix, StringComparison.Ordinal))
                        applied.TrySetResult(message[prefix.Length..]);
                };
                await web.InvokeScript($$"""
                    (async () => {
                      const root = document.getElementById('retiring-native-root');
                      const retirement = hostBridge.receiveMessage(
                        {{JsonSerializer.Serialize(remove)}})
                        .then(() => 'applied', error => String(error));
                      const quarantined = !root.isConnected;
                      if ({{JsonSerializer.Serialize(interrupt)}}) {
                        await hostBridge.receiveMessage({{JsonSerializer.Serialize(
                            ChatOutputBrowserCommands.BeginGeneration("replacement-subtree"))}});
                        await hostBridge.receiveMessages([{{JsonSerializer.Serialize(
                            ChatOutputBrowserCommands.Update("chat-history-container", "append",
                                "<div id=\"retiring-native-root\">exact replacement owner</div>", "replacement-subtree"))}}]);
                      }
                      const outcome = await retirement;
                      chrome.webview.postMessage('native-retirement-complete:' + JSON.stringify({
                        quarantined, outcome, oldConnected:root.isConnected,
                        remaining:root.childNodes.length,
                        replacement:document.getElementById('retiring-native-root')?.textContent ?? null
                      }));
                    })()
                    """);
                using var result = JsonDocument.Parse(await applied.Task.WaitAsync(TestContext.Current.CancellationToken));
                Assert.True(result.RootElement.GetProperty("quarantined").GetBoolean());
                Assert.False(result.RootElement.GetProperty("oldConnected").GetBoolean());
                Assert.Equal(interrupt ? "Error: The retiring generation changed." : "applied",
                    result.RootElement.GetProperty("outcome").GetString());
                if (interrupt)
                    Assert.Equal("exact replacement owner", result.RootElement.GetProperty("replacement").GetString());
                else
                {
                    Assert.Equal(0, result.RootElement.GetProperty("remaining").GetInt32());
                    Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("replacement").ValueKind);
                }
            }
            finally { window.Close(); }
        });
}
