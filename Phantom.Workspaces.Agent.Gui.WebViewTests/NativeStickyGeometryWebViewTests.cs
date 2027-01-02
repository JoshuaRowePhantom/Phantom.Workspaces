namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Fact]
    public Task StickyScroll_UnchangedNativeGeometryDoesNotRewriteRetainedPins()
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                await web.InvokeScript("""
                    document.getElementById('chat-history-container').innerHTML =
                      '<div id="stable-sticky" data-sticky-level="1" style="height:40px">Retained header</div>' +
                      '<div style="height:2400px">Complete ordinary content</div>';
                    true
                    """);
                await WaitForFrameSyncAsync(web);
                var result = await web.InvokeScript("""
                    (() => {
                      window.scrollTo(0, 500);
                      const engine = window._stickyScrollEngine;
                      engine.update();
                      const header = document.getElementById('stable-sticky');
                      const previous = header.getBoundingClientRect().top;
                      const styles = header.getAttribute('style');
                      const writes = window.__chatPerformanceCounters.stickyWrites;
                      engine.update();
                      return {pinned:header.classList.contains('sticky-pinned'),
                        stable:Math.abs(previous - header.getBoundingClientRect().top) < 1 &&
                          styles === header.getAttribute('style'),
                        writes:window.__chatPerformanceCounters.stickyWrites - writes};
                    })()
                    """);
                using var state = System.Text.Json.JsonDocument.Parse(Assert.IsType<string>(result));
                Assert.True(state.RootElement.GetProperty("pinned").GetBoolean(), result);
                Assert.True(state.RootElement.GetProperty("stable").GetBoolean(), result);
                Assert.Equal(0, state.RootElement.GetProperty("writes").GetInt64());
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("insert")]
    [InlineData("hide")]
    [InlineData("resize")]
    public Task StickyScroll_ChangedNativeLayoutInvalidatesRetainedPinGeometry(string change)
        => this.fixture.InvokeAsync(async () =>
        {
            var (web, window) = await ShowReadyBrowserAsync();
            try
            {
                await web.InvokeScript("""
                    document.getElementById('chat-history-container').innerHTML =
                      '<div id="first-sticky" data-sticky-level="1" style="height:40px">First header</div>' +
                      '<div id="second-sticky" data-sticky-level="2" style="height:32px">Second header</div>' +
                      '<div style="height:2400px">Complete ordinary content</div>';
                    true
                    """);
                await WaitForFrameSyncAsync(web);
                var result = await web.InvokeScript($$"""
                    (() => {
                      window.scrollTo(0, 500);
                      const engine = window._stickyScrollEngine;
                      engine.update();
                      const first = document.getElementById('first-sticky');
                      const second = document.getElementById('second-sticky');
                      const change = {{System.Text.Json.JsonSerializer.Serialize(change)}};
                      if (change === 'insert')
                        first.insertAdjacentHTML('beforebegin', '<div style="height:100px">New content</div>');
                      else if (change === 'hide') first.hidden = true;
                      else first.style.height = '80px';
                      engine.update();
                      return {firstPinned:first.classList.contains('sticky-pinned'),
                        secondPinned:second.classList.contains('sticky-pinned'),
                        secondTop:second.getBoundingClientRect().top,
                        expected:change === 'hide' ? 0 : change === 'resize' ? 80 : 40};
                    })()
                    """);
                using var state = System.Text.Json.JsonDocument.Parse(Assert.IsType<string>(result));
                Assert.Equal(change != "hide", state.RootElement.GetProperty("firstPinned").GetBoolean());
                Assert.True(state.RootElement.GetProperty("secondPinned").GetBoolean(), result);
                Assert.InRange(Math.Abs(state.RootElement.GetProperty("secondTop").GetDouble() -
                    state.RootElement.GetProperty("expected").GetDouble()), 0, 0.999);
            }
            finally { window.Close(); }
        });
}
