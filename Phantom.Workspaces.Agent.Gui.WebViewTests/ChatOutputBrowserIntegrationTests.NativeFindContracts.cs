using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Fact]
    public Task ChatOutput_ContentSearchRemoved_ActualShellHasNoControlsSpacerOrDocumentInterception()
        => this.fixture.InvokeAsync(async () =>
        {
            var (browser, window) = await ShowReadyBrowserAsync();
            var requests = new List<string>();
            void Observe(object? sender, string body)
            {
                using var message = JsonDocument.Parse(body);
                if (message.RootElement.TryGetProperty("type", out var type))
                    requests.Add(type.GetString()!);
            }
            browser.JavaScriptMessageReceived += Observe;
            var history = new ObservableCollection<AgentChatHistoryItem>(
                Enumerable.Range(0, 2400).Select(index => TextItem($"Rendered native document marker {index}")));
            var reference = new AgentDisplayToolPayloadReference
            {
                Occurrence = "unexpanded-native-document-tool", ContentIndex = 0, Revision = 1,
            };
            var row = AgentDisplayHistorySerialization.CreateProjection(
                new(ChatRole.Assistant, [new FunctionCallContent("native-document-call", "read",
                    new Dictionary<string, object?> { ["body"] = "unfetched full body" })]),
                new() { Sequence = 0, Occurrence = reference.Occurrence }) with { ToolPayloads = [reference] };
            ChatOutputLazyToolBody.Mark(row);
            history.Add(new() { Role = row.Message.Role, Contents = row.Message.Contents.ToArray() });
            using var model = new ChatOutputHtmlModel(history, [], () => false, new BrowserSink(browser));
            try
            {
                Assert.Equal("true", await browser.InvokeScript(
                    "document.querySelector('input[type=\"search\"], #history-search-status, #history-tool-search-status') === null"));
                await model.HistoryLoaded;
                await model.DrainHistoryAsync();
                await WaitForFrameSyncAsync(browser);
                await WaitForNativeHistoryConditionAsync(browser,
                    "document.querySelector('[data-display-tool-payload]') !== null");
                await browser.InvokeScript("""
                    window.nativeFindDocument = document;
                    window.nativeFindOwner = [...document.querySelectorAll('#chat-history-container .chat-message')].at(-1);
                    window.nativeFindTop = document.getElementById('chat-history-container').getBoundingClientRect().top;
                    true
                    """);
                await AssertDocumentContract();
                Assert.Equal(2401, model.LogicalHistoryCount);
                Assert.Equal("true", await browser.InvokeScript("""
                    document.querySelector('#history-navigation-state[data-history-generation]') !== null &&
                    !document.getElementById('chat-history-container').textContent.includes('Rendered native document marker 0') &&
                    document.querySelectorAll('#chat-history-container .chat-message').length <= 200
                    """));
                history.Add(TextItem("Newly rendered native document marker"));
                await model.DrainHistoryAsync();
                await WaitForFrameSyncAsync(browser);
                Assert.Equal("true", await browser.InvokeScript("""
                    document === nativeFindDocument && nativeFindOwner.isConnected &&
                    nativeFindOwner === document.getElementById(nativeFindOwner.id) &&
                    document.body.textContent.includes('Newly rendered native document marker')
                    """));
                await AssertDocumentContract();
                Assert.DoesNotContain(requests, type =>
                    type is "historyFind" or "historyToolFind" or "historyToolCancel" or "toolBody");
                Assert.Equal(0, model.CachedToolPayloadCount);
            }
            finally
            {
                browser.JavaScriptMessageReceived -= Observe;
                model.Dispose();
                await model.HistoryProjectionSettled;
                window.Close();
            }

            async Task AssertDocumentContract()
            {
                // DOM keyboard events prove only absence of page interception, not OS native-find UI.
                Assert.Equal("true", await browser.InvokeScript("""
                    (() => {
                      const removed = '[data-history-find], [data-history-tool-find], [data-history-tool-search], ' +
                        '[data-history-tool-cancel], #history-search-status, #history-tool-search-status, input[type="search"]';
                      if (document.querySelector(removed)) return false;
                      const navigation = document.getElementById('history-navigation');
                      if (!document.getElementById('history-navigation-state') ||
                          (parseFloat(getComputedStyle(navigation).minHeight) || 0) > 0 ||
                          getComputedStyle(navigation).paddingTop !== '0px' ||
                          getComputedStyle(navigation).paddingBottom !== '0px') return false;
                      const keys = [
                        {key:'f', ctrlKey:true}, {key:'f', metaKey:true}, {key:'F3'},
                        {key:'F3', shiftKey:true}, {key:'Escape'}
                      ];
                      const top = document.getElementById('chat-history-container').getBoundingClientRect().top;
                      for (const key of keys) {
                        const event = new KeyboardEvent('keydown', {...key, bubbles:true, cancelable:true});
                        if (!document.dispatchEvent(event) || event.defaultPrevented) return false;
                      }
                      return document.activeElement?.getAttribute('type') !== 'search' &&
                        document.getElementById('chat-history-container').getBoundingClientRect().top === top &&
                        document.querySelector('[data-display-tool-payload]') !== null;
                    })()
                    """));
            }
        });

    [Theory]
    [InlineData(Key.F, KeyModifiers.Control, true)]
    [InlineData(Key.F, KeyModifiers.Meta, true)]
    [InlineData(Key.F3, KeyModifiers.None, true)]
    [InlineData(Key.F3, KeyModifiers.Shift, true)]
    [InlineData(Key.Escape, KeyModifiers.None, true)]
    [InlineData(Key.W, KeyModifiers.Control, false)]
    [InlineData(Key.D1, KeyModifiers.Alt, false)]
    public Task ChatOutput_ProductionBrowserFindExclusions_PreserveOtherApplicationAccelerators(
        Key key, KeyModifiers modifiers, bool excluded)
        => this.fixture.InvokeAsync(async () =>
        {
            var browser = new ControllableWebViewControl();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var previousFactory = ControllableBrowserFactory.Create;
            ControllableBrowserFactory.Create = () => browser;
            Window? window = null;
            try
            {
                var control = new AgentChatOutputControl();
                window = CreateOffscreenWindow(control);
                var routed = 0;
                var bindings = 0;
                window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
                {
                    routed++;
                }, RoutingStrategies.Tunnel);
                window.KeyBindings.Add(new KeyBinding
                {
                    Gesture = new KeyGesture(key, modifiers),
                    Command = new FindContractCommand(() => bindings++),
                });
                window.Show();
                browser.LoadShell(ShellHtml);
                await ready.Task.WaitAsync(TestContext.Current.CancellationToken);
                await control.BrowserReadyCompleted;
                var args = new AcceleratorKeyEventArgs(0, key, modifiers);
                BrowserAcceleratorBehavior.Dispatch(browser, args);
                Assert.Equal(!excluded, args.Handled);
                Assert.Equal(excluded ? 0 : 1, routed);
                Assert.Equal(excluded ? 0 : 1, bindings);
            }
            finally
            {
                window?.Close();
                ControllableBrowserFactory.Create = previousFactory;
            }
        });

    private sealed class FindContractCommand(Action execute) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => execute();
    }
}
