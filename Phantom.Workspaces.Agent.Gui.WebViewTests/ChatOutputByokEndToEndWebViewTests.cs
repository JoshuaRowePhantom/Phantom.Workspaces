using System;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AgentSchema;
using GitHub.Copilot;
using Avalonia;
using Avalonia.Controls;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Core.Tests;
using Phantom.Workspaces.Llm.Copilot;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Transport.Tests.Infrastructure;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

/// <summary>
/// Full-stack deterministic reproduction harness for issue #912 (live chat output not rendered
/// until refresh). Drives the ENTIRE production pipeline: a real Copilot CLI session in BYOK mode
/// against a scripted local OpenAI-compatible server → <see cref="AgentChat"/> (real
/// partial-response conflator, real foreground scheduler per #909) → <see cref="AgentViewModel"/>
/// → <see cref="AgentChatOutputControl"/> → a real Win32 WebView DOM — for the parent chat and
/// each sub-agent chat view. The chat client is resolved from an <see cref="AgentDefinition"/>
/// (provider <c>openai</c> — the BYOK provider string per issue #896 — with the scripted
/// server as the connection endpoint) through the production <c>AgentFactory</c> path — no
/// hand-constructed client, no override. The scripted responses are
/// expressed as <see cref="DeterministicTestChatClient"/> queues (one per conversation) behind
/// the protocol-generic <see cref="ScriptedByokChatServer"/> wire adapter. Synchronisation is
/// exclusively event-driven: WebView <c>Ready</c>/<c>HistoryLoaded</c>, collection-changed waits,
/// the deterministic client's readiness gating, and explicit <c>EndBatch</c> flushes (the same
/// deterministic flush the production sink exposes). The scripted wire shapes (tool names
/// <c>task</c>/<c>read_agent</c>/<c>powershell</c>, runtime-assigned background agent ids,
/// blocking <c>read_agent</c> waits) were captured from a real CLI exchange before
/// being hard-coded here — and live only in this test body, never in the harness classes.
/// </summary>
[Collection(WebViewTestCollection.Name)]
[Trait("Category", "WebView")]
public sealed class ChatOutputByokEndToEndWebViewTests
{
    private readonly WebViewAppFixture fixture;
    private readonly ITestOutputHelper output;

    public ChatOutputByokEndToEndWebViewTests(WebViewAppFixture fixture, ITestOutputHelper output)
    {
        this.fixture = fixture;
        this.output = output;
    }

    [Theory]
    [InlineData("agent ({0}): running")]
    [InlineData("Agent started in background with agent_id: {0}.")]
    public void RuntimeAgentIds_UsesBothCapturedToolResultsRatherThanProjectedHistory(string resultFormat)
    {
        var request = CapturedRequest.Parse("/chat/completions", $$"""
            {
              "messages": [
                { "role": "assistant", "content": "agent (00000000-0000-0000-0000-000000000003):" },
                { "role": "tool", "content": "{{string.Format(resultFormat, "00000000-0000-0000-0000-000000000001")}}" },
                { "role": "tool", "content": "{{string.Format(resultFormat, "00000000-0000-0000-0000-000000000002")}}" },
                { "role": "tool", "content": "{{string.Format(resultFormat, "00000000-0000-0000-0000-000000000001")}}" }
              ]
            }
            """);

        Assert.Equal(
            ["00000000-0000-0000-0000-000000000001", "00000000-0000-0000-0000-000000000002"],
            RuntimeAgentIds(request));
    }

    [Fact]
    public Task AgentChatOutput_ByokTwoSubagents_HelloWorlds_VisibleInParentAndSubagentDoms()
        => this.fixture.InvokeAsync(async () =>
        {
            var timeout = TimeSpan.FromSeconds(90);
            var completionEvents = new ConcurrentQueue<string>();
            await using var server = new ScriptedByokChatServer();

            // ---- Scripted wire exchange (captured-exchange derived) -------------------------
            // All copilot-level knowledge (tool names, agent-id conventions, prompt markers)
            // lives here in the test body; the server is a protocol-generic adapter.
            var main = server.AddConversation(
                "main",
                request => request.AnyMessageContains("user", "using two subagents"));
            var mainTurn0 = main.Client.EnqueueStreamingResponse();
            mainTurn0.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "Starting two subagents."));
            mainTurn0.EnqueueUpdate(new ChatResponseUpdate(
                ChatRole.Assistant,
                [new FunctionCallContent("call_task_1", "task", new Dictionary<string, object?>
                {
                    ["name"] = "sub-one",
                    ["description"] = "Print hello world 1",
                    ["agent_type"] = "general-purpose",
                    ["mode"] = "background",
                    ["prompt"] = "SUBAGENT-ONE: Use the powershell tool to run Write-Output \"hello world 1\".",
                })]));
            mainTurn0.EnqueueUpdate(new ChatResponseUpdate(
                ChatRole.Assistant,
                [new FunctionCallContent("call_task_2", "task", new Dictionary<string, object?>
                {
                    ["name"] = "sub-two",
                    ["description"] = "Print hello world 2",
                    ["agent_type"] = "general-purpose",
                    ["mode"] = "background",
                    ["prompt"] = "SUBAGENT-TWO: Use the powershell tool to run Write-Output \"hello world 2\".",
                })]));
            mainTurn0.Complete();

            var mainTurn1 = main.Client.EnqueueStreamingResponse();

            // The final replies stay gated (not ready) until the test releases them, so the DOMs
            // can be attached and observed before the closing text streams through.
            var mainFinalTurn = main.Client.EnqueueStreamingResponse(isReady: false);
            foreach (var delta in new[] { "FINAL-REPLY: ", "hello", " world", " 1", " and ", "hello", " world", " 2", "." })
            {
                mainFinalTurn.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, delta));
            }

            mainFinalTurn.Complete();

            // Each completed background task queues a system notification turn in current CLI
            // releases. They carry no additional model output, but the scripted endpoint must
            // acknowledge both turns so the production loop can return to idle cleanly.
            for (var i = 0; i < 2; i++)
            {
                main.Client.EnqueueStreamingResponse().Complete();
            }

            var subOne = server.AddConversation(
                "sub-one",
                request => request.AnyMessageContains("user", "SUBAGENT-ONE"));
            var subOneTurn0 = subOne.Client.EnqueueStreamingResponse();
            subOneTurn0.EnqueueUpdate(new ChatResponseUpdate(
                ChatRole.Assistant,
                [new FunctionCallContent("call_ps_1", "powershell", new Dictionary<string, object?>
                {
                    ["command"] = "Write-Output \"hello world 1\"",
                    ["description"] = "Print hello world 1",
                })]));
            subOneTurn0.Complete();
            var subOneFinalTurn = subOne.Client.EnqueueStreamingResponse(isReady: false);
            foreach (var delta in new[] { "SUB-ONE-FINAL: ", "hello", " world", " 1" })
            {
                subOneFinalTurn.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, delta));
            }

            subOneFinalTurn.Complete();

            var subTwo = server.AddConversation(
                "sub-two",
                request => request.AnyMessageContains("user", "SUBAGENT-TWO"));
            var subTwoTurn0 = subTwo.Client.EnqueueStreamingResponse();
            subTwoTurn0.EnqueueUpdate(new ChatResponseUpdate(
                ChatRole.Assistant,
                [new FunctionCallContent("call_ps_2", "powershell", new Dictionary<string, object?>
                {
                    ["command"] = "Write-Output \"hello world 2\"",
                    ["description"] = "Print hello world 2",
                })]));
            subTwoTurn0.Complete();
            var subTwoFinalTurn = subTwo.Client.EnqueueStreamingResponse(isReady: false);
            foreach (var delta in new[] { "SUB-TWO-FINAL: ", "hello", " world", " 2" })
            {
                subTwoFinalTurn.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, delta));
            }

            subTwoFinalTurn.Complete();

            // ---- Production pipeline wiring --------------------------------------------------
            using var loggerFactory = new ObservableLoggerFactory();

            var foregroundScheduler = SynchronizationContextTaskScheduler.FromCurrent();
            var store = new InMemoryAgentPersistenceStore();
            await using var credentials = new ByokScenarioCredentials();
            var credentialServices = credentials.Services with { LoggerFactory = loggerFactory };
            await using var factory = new AgentChatFactory(store, credentialServices, foregroundScheduler);

            // The chat client is resolved from this definition by AgentFactory inside
            // AgentChat.CreateAsync: the openai provider string selects the copilot-sdk BYOK
            // path (issue #896), the connection supplies the endpoint, and the cliPath model
            // option (interpreted by the client) pins the CLI executable.
            var parentDefinition = AgentDefinitionLoader.LoadAgentFromJson($$"""
                {
                  "kind": "prompt",
                  "name": "byok-e2e-parent",
                  "model": {
                    "id": "gpt-test",
                    "provider": "openai",
                    "connection": {
                      "kind": "key",
                      "endpoint": "{{server.BaseUrl}}",
                      "apiKey": "{{ByokScenarioCredentials.Reference}}"
                    },
                    "options": {
                      "additionalProperties": {
                        "cliPath": {{System.Text.Json.JsonSerializer.Serialize(CopilotCliLocator.FindOrThrow())}}
                      }
                    }
                  },
                  "tools": []
                }
                """);

            var parentServices = credentialServices with
            {
                LoggerFactory = loggerFactory,
                RunningAgentChatFactory = factory,
            };

            var lease = await factory.CreateAsync(
                parentDefinition,
                new AgentSessionId(Guid.NewGuid().ToString("n")),
                parentServices);
            try
            {
                var chat = lease.LocalAgentChat;
                await using var viewModel = new AgentViewModel(chat, "byok-e2e-parent", "", loggerFactory, TaskScheduler.Default);

                var parentControl = new AgentChatOutputControl { DataContext = viewModel };
                var parentBrowser = GetBrowser(parentControl);
                var parentReady = WaitForReady(parentBrowser);

                var parentWindow = CreateOffscreenWindow(parentControl);
                var subWindows = new List<Window>();
                try
                {
                    parentWindow.Show();
                    await parentReady.WaitAsync(timeout);
                    await parentControl.HistoryLoaded.WaitAsync(timeout);

                    // ---- Drive the scenario --------------------------------------------------
                    chat.EnqueueUserMessage("Print \"hello world 1\" and \"hello world 2\" using two subagents.");

                    // Both sub-agent chats surface as slots once the CLI raises
                    // SubagentStartedEvent for each background task.
                    try
                    {
                        await WaitForCollectionCountAsync(
                            viewModel.SubAgentsContainer.Slots,
                            expectedCount: 2,
                            timeout);
                    }
                    catch (TimeoutException)
                    {
                        throw new InvalidOperationException(
                            $"Timed out waiting for 2 sub-agent slots. Diagnostics:\n{Diagnostics(server, chat, loggerFactory)}");
                    }

                    // Current Copilot CLI releases assign opaque runtime IDs rather than using the
                    // caller's task name as the read_agent key. The task results in the next
                    // request are the authoritative public hand-off of those IDs.
                    var taskResultsRequest = await main.GetRequestAsync(1).WaitAsync(timeout);
                    var runtimeAgentIds = RuntimeAgentIds(taskResultsRequest);
                    this.output.WriteLine($"Captured native task-result IDs: {runtimeAgentIds.Length}.");
                    Assert.Equal(2, runtimeAgentIds.Length);
                    foreach (var (agentId, index) in runtimeAgentIds.Select((agentId, index) => (agentId, index)))
                    {
                        mainTurn1.EnqueueUpdate(new ChatResponseUpdate(
                            ChatRole.Assistant,
                            [new FunctionCallContent(
                                $"call_read_{index + 1}",
                                "read_agent",
                                new Dictionary<string, object?>
                                {
                                    ["agent_id"] = agentId,
                                    ["wait"] = true,
                                })]));
                    }
                    mainTurn1.Complete();

                    var subControls = new List<(string AgentId, AgentChat Chat, AgentChatOutputControl Control, ControllableWebViewControl Browser)>();
                    foreach (var slot in viewModel.SubAgentsContainer.Slots.ToArray())
                    {
                        var subViewModel = slot.SubAgentViewModel;
                        var subControl = new AgentChatOutputControl { DataContext = subViewModel };
                        var subBrowser = GetBrowser(subControl);
                        var subReady = WaitForReady(subBrowser);
                        var subWindow = CreateOffscreenWindow(subControl);
                        subWindows.Add(subWindow);
                        subWindow.Show();
                        await subReady.WaitAsync(timeout);
                        await subControl.HistoryLoaded.WaitAsync(timeout);
                        subControls.Add((slot.AgentId, subViewModel.LocalAgentChat, subControl, subBrowser));
                    }

                    // Release both sub-agent final replies in a single burst to stress the
                    // conflation windows, then let the main final reply through once the CLI has
                    // finished both read_agent waits and asked for the next main turn.
                    var provider = Assert.IsType<CopilotSdkChatClient>(chat.GetService(typeof(CopilotSdkChatClient)));
                    var session = Assert.IsAssignableFrom<ICopilotSession>(typeof(CopilotSdkChatClient)
                        .GetField("copilotSession", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(provider));
                    using var completionSubscription = session.Subscribe(value =>
                    {
                        if (value is AssistantMessageEvent final)
                            completionEvents.Enqueue($"{value.Type} agent={value.AgentId ?? "<root>"} " +
                                System.Text.Json.JsonSerializer.Serialize(final.Data));
                        else if (value is AssistantUsageEvent or SubagentCompletedEvent or SubagentFailedEvent
                            or SessionIdleEvent or AssistantTurnEndEvent)
                            completionEvents.Enqueue($"{value.Type} agent={value.AgentId ?? "<root>"}");
                    });
                    subOneFinalTurn.MarkReady();
                    subTwoFinalTurn.MarkReady();

                    await main.GetRequestAsync(2).WaitAsync(timeout);
                    mainFinalTurn.MarkReady();

                    // Model-layer completion: the final texts are promoted into each chat's
                    // history. Join retirement and projection before final DOM readback. Which
                    // slot hosts which sub-agent is not observable from the outside, so each sub
                    // chat waits for its own final marker and reports which one it saw.
                    var subMarkers = new List<(string Marker, string ExpectedText, ControllableWebViewControl Browser)>();
                    try
                    {
                        await WaitForHistoryTextAsync(chat, "FINAL-REPLY", timeout);
                        await ChatOutputControlLifecycleWebViewTests.GetOutputModel(parentControl)!.DrainHistoryAsync().WaitAsync(timeout);
                        foreach (var (_, subChat, subControl, subBrowser) in subControls)
                        {
                            await WaitForHistoryTextAsync(subChat, "-FINAL: hello world", timeout);
                            await ChatOutputControlLifecycleWebViewTests.GetOutputModel(subControl)!.DrainHistoryAsync().WaitAsync(timeout);
                            var isSubOne = subChat.History.Any(item => item.Contents.OfType<TextContent>()
                                .Any(text => text.Text?.Contains("SUB-ONE-FINAL", StringComparison.Ordinal) == true));
                            subMarkers.Add(isSubOne
                                ? ("SUB-ONE-FINAL", "hello world 1", subBrowser)
                                : ("SUB-TWO-FINAL", "hello world 2", subBrowser));
                        }
                    }
                    catch (TimeoutException)
                    {
                        var subDiag = string.Join(
                            "\n",
                            subControls.Select(s =>
                                $"Sub '{s.AgentId}' history ({s.Chat.History.Count}): " +
                                string.Join(" || ", s.Chat.History.Select(item =>
                                    string.Join(" | ", item.Contents.Select(c => c.GetType().Name + ":" + (c as TextContent)?.Text))))));
                        throw new InvalidOperationException(
                            $"Timed out waiting for final markers. Diagnostics:\n{Diagnostics(server, chat, loggerFactory)}\n{subDiag}\n" +
                            $"Owned completion events:\n{string.Join("\n", completionEvents)}");
                    }

                    // Each sub-agent chat rendered exactly one of the two scripted replies.
                    Assert.Equal(
                        new[] { "SUB-ONE-FINAL", "SUB-TWO-FINAL" },
                        subMarkers.Select(s => s.Marker).OrderBy(m => m, StringComparer.Ordinal).ToArray());

                    // ---- Assert the DOM without any refresh/reload ---------------------------
                    parentBrowser.EndBatch();
                    var parentDom = await WaitForDomTextAsync(parentBrowser, ["FINAL-REPLY", "hello world 1", "hello world 2"], timeout);
                    Assert.Contains("FINAL-REPLY", parentDom, StringComparison.Ordinal);
                    Assert.Contains("hello world 1", parentDom, StringComparison.Ordinal);
                    Assert.Contains("hello world 2", parentDom, StringComparison.Ordinal);

                    foreach (var (marker, expectedText, subBrowser) in subMarkers)
                    {
                        subBrowser.EndBatch();
                        var subDom = await WaitForDomTextAsync(subBrowser, [marker, expectedText], timeout);
                        Assert.Contains(marker, subDom, StringComparison.Ordinal);
                        Assert.Contains(expectedText, subDom, StringComparison.Ordinal);
                    }

                    Assert.Empty(server.Failures);
                    AssertCredentialUse(credentials, server);
                }
                finally
                {
                    this.output.WriteLine("Owned completion events:\n" + string.Join("\n", completionEvents));
                    foreach (var subWindow in subWindows)
                    {
                        subWindow.Close();
                    }

                    parentWindow.Close();
                }
            }
            finally
            {
                await lease.DisposeAsync();
            }
        });

    /// <summary>
    /// Production-wiring variant closing the coverage gap that let issue #913 slip through: the
    /// caller leaves <see cref="AgentServices.RunningAgentChatFactory"/> unset and the production
    /// factory injects itself, so real sub-agents use the factory/lease path. The original test called
    /// <c>EndBatch()</c> before reading the DOM, which synchronously flushes the message batch and
    /// masks a dead auto-flush timer. This variant uses production wiring (no
    /// caller-supplied <c>RunningAgentChatFactory</c>) and asserts the sub-agent DOM content arrives LIVE — via a
    /// MutationObserver posting back through the bridge, with no explicit flush — so a sub-agent
    /// chat bound to a non-pumping scheduler fails this test the way the real app failed.
    /// </summary>
    [Fact]
    public Task AgentChatOutput_ByokSubagents_ProductionWiring_SubAgentDomArrivesLiveWithoutExplicitFlush()
        => this.fixture.InvokeAsync(async () =>
        {
            var timeout = TimeSpan.FromSeconds(90);
            await using var server = new ScriptedByokChatServer();

            var main = server.AddConversation(
                "main",
                request => request.AnyMessageContains("user", "using one subagent"));
            var mainTurn0 = main.Client.EnqueueStreamingResponse();
            mainTurn0.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "Starting one subagent."));
            mainTurn0.EnqueueUpdate(new ChatResponseUpdate(
                ChatRole.Assistant,
                [new FunctionCallContent("call_task_1", "task", new Dictionary<string, object?>
                {
                    ["name"] = "sub-one",
                    ["description"] = "Print hello world 1",
                    ["agent_type"] = "general-purpose",
                    ["mode"] = "background",
                    ["prompt"] = "SUBAGENT-ONE: Use the powershell tool to run Write-Output \"hello world 1\".",
                })]));
            mainTurn0.Complete();

            var mainTurn1 = main.Client.EnqueueStreamingResponse();

            var mainFinalTurn = main.Client.EnqueueStreamingResponse(isReady: false);
            mainFinalTurn.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "FINAL-REPLY: hello world 1."));
            mainFinalTurn.Complete();

            // The completed background task queues one system notification turn after
            // the final reply, as in the two-subagent exchange above.
            main.Client.EnqueueStreamingResponse().Complete();

            var subOne = server.AddConversation(
                "sub-one",
                request => request.AnyMessageContains("user", "SUBAGENT-ONE"));
            var subOneTurn0 = subOne.Client.EnqueueStreamingResponse();
            subOneTurn0.EnqueueUpdate(new ChatResponseUpdate(
                ChatRole.Assistant,
                [new FunctionCallContent("call_ps_1", "powershell", new Dictionary<string, object?>
                {
                    ["command"] = "Write-Output \"hello world 1\"",
                    ["description"] = "Print hello world 1",
                })]));
            subOneTurn0.Complete();
            var subOneFinalTurn = subOne.Client.EnqueueStreamingResponse(isReady: false);
            foreach (var delta in new[] { "SUB-ONE-FINAL: ", "hello", " world", " 1" })
            {
                subOneFinalTurn.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, delta));
            }

            subOneFinalTurn.Complete();

            // ---- Production pipeline wiring: NO RunningAgentChatFactory ---------------------
            using var loggerFactory = new ObservableLoggerFactory();

            var foregroundScheduler = SynchronizationContextTaskScheduler.FromCurrent();
            var store = new InMemoryAgentPersistenceStore();
            await using var credentials = new ByokScenarioCredentials();
            var credentialServices = credentials.Services with { LoggerFactory = loggerFactory };
            await using var factory = new AgentChatFactory(store, credentialServices, foregroundScheduler);

            var parentDefinition = AgentDefinitionLoader.LoadAgentFromJson($$"""
                {
                  "kind": "prompt",
                  "name": "byok-e2e-parent",
                  "model": {
                    "id": "gpt-test",
                    "provider": "openai",
                    "connection": {
                      "kind": "key",
                      "endpoint": "{{server.BaseUrl}}",
                      "apiKey": "{{ByokScenarioCredentials.Reference}}"
                    },
                    "options": {
                      "additionalProperties": {
                        "cliPath": {{System.Text.Json.JsonSerializer.Serialize(CopilotCliLocator.FindOrThrow())}}
                      }
                    }
                  },
                  "tools": []
                }
                """);

            // Mirrors App.axaml.cs / AgentSessionShortcutContext: callers leave
            // RunningAgentChatFactory unset, but AgentChatFactory.WithSelfAsFactory injects
            // itself unconditionally, so sub-agents use the factory/table path.
            var parentServices = credentialServices with
            {
                LoggerFactory = loggerFactory,
            };

            var lease = await factory.CreateAsync(
                parentDefinition,
                new AgentSessionId(Guid.NewGuid().ToString("n")),
                parentServices);
            try
            {
                var chat = lease.LocalAgentChat;
                await using var viewModel = new AgentViewModel(chat, "byok-e2e-parent", "", loggerFactory, TaskScheduler.Default);

                var parentControl = new AgentChatOutputControl { DataContext = viewModel };
                var parentBrowser = GetBrowser(parentControl);
                var parentReady = WaitForReady(parentBrowser);

                var parentWindow = CreateOffscreenWindow(parentControl);
                Window? subWindow = null;
                try
                {
                    parentWindow.Show();
                    await parentReady.WaitAsync(timeout);
                    await parentControl.HistoryLoaded.WaitAsync(timeout);

                    chat.EnqueueUserMessage("Print \"hello world 1\" using one subagent.");

                    try
                    {
                        await WaitForCollectionCountAsync(
                            viewModel.SubAgentsContainer.Slots,
                            expectedCount: 1,
                            timeout);
                    }
                    catch (TimeoutException)
                    {
                        throw new InvalidOperationException(
                            $"Timed out waiting for the sub-agent slot. Diagnostics:\n{Diagnostics(server, chat, loggerFactory)}");
                    }

                    var taskResultsRequest = await main.GetRequestAsync(1).WaitAsync(timeout);
                    var runtimeAgentId = Assert.Single(RuntimeAgentIds(taskResultsRequest));
                    mainTurn1.EnqueueUpdate(new ChatResponseUpdate(
                        ChatRole.Assistant,
                        [new FunctionCallContent("call_read_1", "read_agent", new Dictionary<string, object?>
                        {
                            ["agent_id"] = runtimeAgentId,
                            ["wait"] = true,
                        })]));
                    mainTurn1.Complete();

                    // Factory/table-path scheduler assertion (issue #913): the child chat inherits
                    // the parent's UI foreground scheduler instead of a private fallback pair.
                    var subAgent = (SubAgent)chat.SubAgents.Single();
                    var childChat = subAgent.AgentChat
                        ?? throw new InvalidOperationException(
                            "Eager SubAgent wrapper should carry its AgentChat on the live tool-call path.");
                    Assert.Same(chat.ForegroundSchedulerForTesting, childChat.ForegroundSchedulerForTesting);

                    var slot = viewModel.SubAgentsContainer.Slots.Single();
                    var subViewModel = slot.SubAgentViewModel;
                    var subControl = new AgentChatOutputControl { DataContext = subViewModel };
                    var subBrowser = GetBrowser(subControl);

                    // Observe the sub-agent DOM live from inside the page: a MutationObserver
                    // posts back through the bridge the moment the final marker text lands in the
                    // DOM. No EndBatch and no DOM polling — content must arrive via the
                    // auto-flush timer alone, which only fires on the pumping UI dispatcher.
                    subBrowser.AddStartupScript(
                        """
                        (function () {
                            function check() {
                                if (document.body && document.body.innerHTML.indexOf('SUB-ONE-FINAL') !== -1) {
                                    window.chrome.webview.postMessage('live-dom:SUB-ONE-FINAL');
                                    return true;
                                }
                                return false;
                            }
                            if (!check()) {
                                new MutationObserver(function (mutations, observer) {
                                    if (check()) { observer.disconnect(); }
                                }).observe(document.documentElement, { childList: true, subtree: true, characterData: true });
                            }
                        }());
                        """);
                    var liveDomHit = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    subBrowser.JavaScriptMessageReceived += (_, body) =>
                    {
                        if (body.StartsWith("live-dom:", StringComparison.Ordinal))
                        {
                            liveDomHit.TrySetResult(body);
                        }
                    };

                    var subReady = WaitForReady(subBrowser);
                    subWindow = CreateOffscreenWindow(subControl);
                    subWindow.Show();
                    await subReady.WaitAsync(timeout);
                    await subControl.HistoryLoaded.WaitAsync(timeout);
                    Assert.Equal("true", await subBrowser.InvokeScript("""
                        (() => {
                            const badges = [...document.querySelectorAll('[data-execution-key] .tool-invocation-status')];
                            return badges.length > 0 && badges.every(badge =>
                                badge.querySelector(':scope > .tool-invocation-label') !== null &&
                                badge.querySelector(':scope > .tool-invocation-dot') !== null);
                        })()
                        """));

                    subOneFinalTurn.MarkReady();
                    await main.GetRequestAsync(2).WaitAsync(timeout);
                    mainFinalTurn.MarkReady();

                    try
                    {
                        // The core #913 assertion: the marker reaches the live DOM with no
                        // explicit flush and no refresh.
                        await liveDomHit.Task.WaitAsync(timeout);
                    }
                    catch (TimeoutException)
                    {
                        var subChat = subViewModel.AgentChat;
                        var subHistory = string.Join(" || ", subChat.History.Select(item =>
                            string.Join(" | ", item.Contents.Select(c => c.GetType().Name + ":" + (c as TextContent)?.Text))));
                        throw new InvalidOperationException(
                            "Timed out waiting for the sub-agent DOM to receive 'SUB-ONE-FINAL' live "
                            + $"(no EndBatch). Sub history: {subHistory}\nDiagnostics:\n{Diagnostics(server, chat, loggerFactory)}");
                    }

                    await WaitForHistoryTextAsync(chat, "FINAL-REPLY", timeout);
                    await ChatOutputControlLifecycleWebViewTests.GetOutputModel(parentControl)!.DrainHistoryAsync().WaitAsync(timeout);
                    await WaitForDomTextAsync(parentBrowser, ["FINAL-REPLY", "hello world 1"], timeout);
                    Assert.Empty(server.Failures);
                    AssertCredentialUse(credentials, server);
                }
                finally
                {
                    subWindow?.Close();
                    parentWindow.Close();
                }
            }
            finally
            {
                await lease.DisposeAsync();
            }
        });

    private static string[] RuntimeAgentIds(CapturedRequest request)
        => request.Messages
            .Where(message => string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase))
            .SelectMany(message => System.Text.RegularExpressions.Regex.Matches(
                message.Content, @"(?:agent \(|\bagent_id:\s*)(?<id>[0-9a-fA-F-]{36})(?:\):|\.)")
                .Cast<System.Text.RegularExpressions.Match>())
            .Select(match => match.Groups["id"].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static void AssertCredentialUse(ByokScenarioCredentials credentials, ScriptedByokChatServer server)
    {
        var request = Assert.Single(credentials.Requests);
        Assert.Equal(ByokScenarioCredentials.KeyName, request.Reference.Name);
        Assert.Equal(credentials.Services.AccessRequestor, request.Requestor);
        Assert.Equal(credentials.Services.AccessLineage!.Session, request.Use.Lineage.Session);
        Assert.Equal(AccessPresentationScope.Bootstrap, request.PresentationScope);
        Assert.Equal(CredentialSourceKind.Environment, Assert.Single(request.Sources).Kind);
        Assert.Single(credentials.Results);
        Assert.True(credentials.Validations > 0);
        Assert.True(credentials.GenerationChecks > 0);
        Assert.NotEmpty(server.RecordedRequests);
    }

    private static string Diagnostics(ScriptedByokChatServer server, AgentChat chat, ObservableLoggerFactory loggerFactory)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Server failures ({server.Failures.Count}):");
        foreach (var failure in server.Failures)
        {
            sb.AppendLine($"  {failure}");
        }

        sb.AppendLine($"Recorded requests ({server.RecordedRequests.Count}):");
        foreach (var request in server.RecordedRequests)
        {
            sb.AppendLine($"  conversation={request.Conversation ?? "?"} path={request.Path} messages={request.Messages.Count}");
        }

        sb.AppendLine($"Parent history ({chat.History.Count}):");
        foreach (var item in chat.History)
        {
            var text = string.Join(" | ", item.Contents.Select(c => c.GetType().Name + ":" + (c as TextContent)?.Text));
            sb.AppendLine($"  {item.Role}: {Truncate(text, 500)}");
            foreach (var error in item.Contents.OfType<ErrorContent>())
            {
                sb.AppendLine($"  Synthetic provider error: {error.Message}");
            }
        }

        sb.AppendLine($"SubAgents count: {chat.SubAgents.Count}");
        sb.AppendLine($"Log entries ({loggerFactory.Entries.Count}):");
        foreach (var entry in loggerFactory.Entries)
        {
            sb.AppendLine($"  {Truncate(entry, 400)}");
        }

        return sb.ToString();
    }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";

    private static Task WaitForReady(ControllableWebViewControl browser)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.Ready += (_, _) => ready.TrySetResult();
        return ready.Task;
    }

    private static async Task WaitForCollectionCountAsync<T>(
        System.Collections.ObjectModel.ReadOnlyObservableCollection<T> collection,
        int expectedCount,
        TimeSpan timeout)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (collection.Count >= expectedCount)
            {
                reached.TrySetResult();
            }
        }

        ((INotifyCollectionChanged)collection).CollectionChanged += OnChanged;
        try
        {
            if (collection.Count >= expectedCount)
            {
                return;
            }

            await reached.Task.WaitAsync(timeout);
        }
        finally
        {
            ((INotifyCollectionChanged)collection).CollectionChanged -= OnChanged;
        }
    }

    private static async Task WaitForHistoryTextAsync(AgentChat chat, string marker, TimeSpan timeout)
    {
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        bool HasRetiredMarker()
            => chat.RunningItems.Count == 0 && chat.History.Any(item => item.Contents.OfType<TextContent>()
                .Any(text => text.Text?.Contains(marker, StringComparison.Ordinal) == true));

        void OnChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (HasRetiredMarker())
            {
                found.TrySetResult();
            }
        }

        ((INotifyCollectionChanged)chat.History).CollectionChanged += OnChanged;
        ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged += OnChanged;
        try
        {
            if (HasRetiredMarker())
            {
                return;
            }

            await found.Task.WaitAsync(timeout);
        }
        finally
        {
            ((INotifyCollectionChanged)chat.History).CollectionChanged -= OnChanged;
            ((INotifyCollectionChanged)chat.RunningItems).CollectionChanged -= OnChanged;
        }
    }

    private static async Task<string> WaitForDomTextAsync(
        ControllableWebViewControl browser, string[] fragments, TimeSpan timeout)
    {
        var signal = $"dom-ready:{Guid.NewGuid():N}";
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnMessage(object? sender, string body)
        {
            if (body.StartsWith(signal + "\n", StringComparison.Ordinal))
            {
                ready.TrySetResult(body[(signal.Length + 1)..]);
            }
        }

        browser.JavaScriptMessageReceived += OnMessage;
        try
        {
            await browser.InvokeScript($$"""
                (function () {
                    const fragments = {{System.Text.Json.JsonSerializer.Serialize(fragments)}};
                    function check() {
                        const snapshot = document.body?.innerHTML;
                        if (snapshot && fragments.every(fragment => snapshot.includes(fragment))) {
                            window.chrome.webview.postMessage({{System.Text.Json.JsonSerializer.Serialize(signal + "\n")}} + snapshot);
                            return true;
                        }
                        return false;
                    }
                    if (!check()) {
                        new MutationObserver(function (mutations, observer) {
                            if (check()) { observer.disconnect(); }
                        }).observe(document.documentElement, { childList: true, subtree: true, characterData: true });
                    }
                }());
                """);
            return await ready.Task.WaitAsync(timeout);
        }
        finally
        {
            browser.JavaScriptMessageReceived -= OnMessage;
        }
    }

    private static ControllableWebViewControl GetBrowser(AgentChatOutputControl control)
    {
        var field = typeof(AgentChatOutputControl).GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (ControllableWebViewControl)field.GetValue(control)!;
    }

    private static Window CreateOffscreenWindow(Control content) => new()
    {
        Width = 600,
        Height = 400,
        ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.Manual,
        Position = new PixelPoint(-4000, -4000),
        Content = content,
    };

    private static async Task<string> EvalAsync(ControllableWebViewControl web, string expression)
        => await web.InvokeScript(expression) ?? string.Empty;
}
