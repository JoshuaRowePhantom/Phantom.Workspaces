using System.Text;
using System.Text.Json;
using Phantom.Workspaces.Agent.Gui.Controls;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    internal const string NativeReceiverObservationScript = """
        window.observeNativeReceiver = function(observe) {
          const bridge = window.hostBridge;
          const single = bridge.receiveMessage;
          const batch = bridge.receiveMessages;
          bridge.receiveMessage = function(message) {
            observe(message);
            return single.call(this, message);
          };
          if (typeof batch === 'function') {
            bridge.receiveMessages = function(messages) {
              messages.forEach(observe);
              return batch.call(this, messages);
            };
          }
        };
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "WebView")]
    public Task NativeReceiverObservation_CountsExactAppliedPayloadsOnce(bool batch)
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window, _) = await ShowReadyBrowserWithScrollCaptureAsync();
            try
            {
                const string generation = "receiver-observation";
                string[] messages =
                [
                    ChatOutputBrowserCommands.BeginGeneration(generation),
                    ChatOutputBrowserCommands.Update("chat-history-container", "append",
                        "<div id=\"observed-native\">escape &quot; \\ first</div>", generation),
                    ChatOutputBrowserCommands.Update("observed-native", "append",
                        "<span> complete second</span>", generation),
                ];
                await web.InvokeScript(NativeReceiverObservationScript);
                var applied = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                web.JavaScriptMessageReceived += (_, message) =>
                {
                    const string prefix = "native-observation-complete:";
                    if (message.StartsWith(prefix, StringComparison.Ordinal))
                        applied.TrySetResult(message[prefix.Length..]);
                };
                await web.InvokeScript($$"""
                    (async () => {
                      const messages = {{JsonSerializer.Serialize(messages)}};
                      const received = [];
                      let bytes = 0;
                      observeNativeReceiver(message => {
                        received.push(message);
                        bytes += new TextEncoder().encode(message).length;
                      });
                      if ({{JsonSerializer.Serialize(batch)}})
                        await hostBridge.receiveMessages(messages);
                      else
                        for (const message of messages) await hostBridge.receiveMessage(message);
                      chrome.webview.postMessage('native-observation-complete:' +
                        JSON.stringify({received, bytes, text: document.getElementById('observed-native').textContent}));
                    })()
                    """);
                using var result = JsonDocument.Parse(await applied.Task.WaitAsync(TestContext.Current.CancellationToken));
                Assert.Equal(messages, result.RootElement.GetProperty("received").EnumerateArray()
                    .Select(message => message.GetString()).ToArray());
                Assert.Equal(messages.Sum(Encoding.UTF8.GetByteCount), result.RootElement.GetProperty("bytes").GetInt32());
                Assert.Equal("escape \" \\ first complete second", result.RootElement.GetProperty("text").GetString());
            }
            finally { window.Close(); }
        });
}
