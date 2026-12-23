using System.Reflection;
using System.Text.Json;
using AgentSchema;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    [Theory]
    [InlineData(400)]
    [InlineData(800)]
    public Task ChatOutput_SnapshotPromotionAfterEarlyAppend_PreservesOlderUserBeforeNewer(int count)
        => this.RunCanonicalPromotionScheduleAsync(count, "none");

    [Theory]
    [InlineData(400, "add")]
    [InlineData(800, "add")]
    [InlineData(400, "move")]
    [InlineData(800, "move")]
    [InlineData(400, "remove")]
    [InlineData(800, "remove")]
    [InlineData(400, "reset")]
    [InlineData(800, "reset")]
    public Task ChatOutput_BaselinePromotionAndEarlyMutation_PublishOneCanonicalNativeOrder(int count, string mutation)
        => this.RunCanonicalPromotionScheduleAsync(count, mutation);

    private Task RunCanonicalPromotionScheduleAsync(int count, string mutation)
        => this.fixture.InvokeAsync(async () =>
        {
            var token = TestContext.Current.CancellationToken;
            await using var chat = await CreateCanonicalReleaseChatAsync();
            for (var index = 0; index < count; index++)
                chat.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent($"prefix {index}")] });
            AgentChatHistoryItem User(string text) => new()
            {
                Role = ChatRole.User,
                Contents = [new TextContent(text), new DataContent(new byte[] { 1, 2, 3 }, "image/png")],
            };
            var older = User("older synthetic A");
            var olderOwner = chat.CreateRunningItem(older);
            chat.PromoteItemsToHistory(olderOwner, [older], 0);
            using var logger = new ObservableLoggerFactory();
            await using var view = new AgentViewModel(chat, "synthetic", "", logger,
                TaskScheduler.FromCurrentSynchronizationContext());
            var baselineEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var baselineRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var previousFactory = ControllableBrowserFactory.Create;
            var browser = new ControllableWebViewControl();
            ControllableBrowserFactory.Create = () => browser;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var control = new AgentChatOutputControl
            {
                DataContext = view,
                BeforeDisplayBaseline = () => { baselineEntered.TrySetResult(); return baselineRelease.Task; },
            };
            control.OutputModelCandidateCreated += model =>
                model.BeforeInitialDisplayRead = () => { readEntered.TrySetResult(); return readRelease.Task; };
            var window = CreateOffscreenWindow(control);
            try
            {
                window.Show();
                await ready.Task.WaitAsync(token);
                await baselineEntered.Task.WaitAsync(token);
                var newer = User("newer synthetic B");
                var newerOwner = chat.CreateRunningItem(newer);
                chat.PromoteItemsToHistory(newerOwner, [newer], 0);
                var expectedUsers = new[] { "older synthetic A", "newer synthetic B" };
                var expectedCount = count + 2;
                switch (mutation)
                {
                    case "add":
                        chat.History.Insert(0, new() { Role = ChatRole.Assistant,
                            Contents = [new TextContent("early canonical insertion")] });
                        expectedCount++;
                        break;
                    case "move":
                        chat.History.Move(count + 1, count);
                        expectedUsers = ["newer synthetic B", "older synthetic A"];
                        break;
                    case "remove":
                        Assert.True(chat.History.Remove(older));
                        expectedUsers = ["newer synthetic B"];
                        expectedCount--;
                        break;
                    case "reset":
                        var occurrences = chat.PresentationSource!.CaptureOccurrences();
                        chat.History.ReplaceAll([older, newer], [occurrences[count], occurrences[count + 1]]);
                        expectedCount = 2;
                        break;
                }
                var model = ReadAcceptedInputModel(control);
                await model.DrainHistoryInputAsync();
                baselineRelease.TrySetResult();
                if (mutation == "reset")
                {
                    await model.DisplayHistoryHydrated.WaitAsync(token);
                    Assert.False(readEntered.Task.IsCompleted);
                    Assert.Equal(expectedCount, (await model.CaptureCanonicalDisplayHistoryAsync()).Length);
                }
                else
                {
                    await Task.WhenAny(readEntered.Task, model.FailureNotification).WaitAsync(token);
                    if (!readEntered.Task.IsCompleted)
                        Assert.Fail((await model.FailureNotification)?.ToString() ?? "Output retired before its first read.");
                    Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                }
                var orderAndAttachments = $$"""
                    (() => {
                      const rows = [...document.querySelectorAll('#chat-history-container .chat-user-message')];
                      const expected = {{JsonSerializer.Serialize(expectedUsers)}};
                      return rows.length === expected.length &&
                        rows.every((row, index) => {
                          const attachments = [...row.querySelectorAll('.chat-meta[data-details-target]')];
                          return row.textContent.includes(expected[index]) && attachments.length === 1 &&
                            attachments[0].getAttribute('data-details-target').includes('image/png') &&
                            attachments[0].getAttribute('data-details-target').includes('AQID');
                        });
                    })()
                    """;
                await WaitForNativeHistoryConditionAsync(browser, orderAndAttachments);
                readRelease.TrySetResult();
                await model.DisplayHistoryHydrated;
                await model.DrainHistoryAsync();
                await WaitForNativeHistoryConditionAsync(browser, orderAndAttachments + """
                    && (() => {
                      return new Set([...document.querySelectorAll('[id]')].map(node => node.id)).size ===
                        document.querySelectorAll('[id]').length;
                    })()
                    """);
                await WaitForNativeHistoryConditionAsync(browser, $$"""
                    (() => {
                      const rows = [...document.querySelectorAll('.chat-user-message')];
                      return rows.length === {{expectedUsers.Length}};
                    })()
                    """);
                Assert.Equal(expectedCount, (await model.CaptureCanonicalDisplayHistoryAsync()).Length);
                Assert.Null(control.OutputFailure);
            }
            finally
            {
                baselineRelease.TrySetResult();
                readRelease.TrySetResult();
                window.Close();
                ControllableBrowserFactory.Create = previousFactory;
            }
        });

    [Fact]
    public Task ChatOutput_FrontierGap_RecoversSuccessorAndContinuesDecorations()
        => this.fixture.InvokeAsync(async () =>
        {
            var token = TestContext.Current.CancellationToken;
            await using var chat = await CreateCanonicalReleaseChatAsync();
            using var logger = new ObservableLoggerFactory();
            await using var view = new AgentViewModel(chat, "synthetic", "", logger,
                TaskScheduler.FromCurrentSynchronizationContext());
            var previousFactory = ControllableBrowserFactory.Create;
            var browser = new ControllableWebViewControl();
            ControllableBrowserFactory.Create = () => browser;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Ready += (_, _) => ready.TrySetResult();
            var successor = new TaskCompletionSource<ChatOutputHtmlModel>(TaskCreationOptions.RunContinuationsAsynchronously);
            var control = new AgentChatOutputControl { DataContext = view };
            ChatOutputHtmlModel? first = null;
            control.OutputModelCandidateCreated += model =>
            {
                if (first is null) first = model;
                else successor.TrySetResult(model);
            };
            var window = CreateOffscreenWindow(control);
            try
            {
                window.Show();
                await ready.Task.WaitAsync(token);
                await control.BrowserReadyCompleted;
                var original = ReadAcceptedInputModel(control);
                await original.HistoryLoaded;
                var captured = new TaskCompletionSource<AgentChatPresentationSource.Append>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                await using var subscription = await chat.PresentationSource!.SubscribeAsync(
                    append => captured.TrySetResult(append), token);
                chat.History.Add(new() { Role = ChatRole.User, Contents = [new TextContent("accepted synthetic user")] });
                var append = await captured.Task.WaitAsync(token);
                await append.Durability!;
                await original.DrainHistoryAsync();
                var acknowledged = original.AcknowledgedDisplayCursor;
                typeof(ChatOutputHtmlModel).GetMethod("CaptureDisplayAppend",
                    BindingFlags.Instance | BindingFlags.NonPublic, [typeof(AgentChatPresentationSource.Append)])!
                    .Invoke(original, [append]);
                var recovery = control.OutputFailureObserved;
                await Task.WhenAny(successor.Task, recovery).WaitAsync(token);
                if (!successor.Task.IsCompleted) await recovery;
                Assert.True(successor.Task.IsCompleted, "Failed output did not admit a successor.");
                var current = await successor.Task.WaitAsync(token);
                await current.HistoryLoaded;
                await current.DrainHistoryAsync();
                Assert.IsType<ChatOutputFrontierGapException>(control.OriginalOutputFailure);
                Assert.NotEqual(original.GenerationId, current.GenerationId);
                Assert.Equal(acknowledged, original.AcknowledgedDisplayCursor);
                chat.History.Add(new() { Role = ChatRole.Assistant,
                    Contents = [new TextContent("successor continues assistant"),
                        new FunctionCallContent("successor-tool", "synthetic_successor_tool")] });
                var child = await chat.GetOrCreateAsync("successor-child",
                    AgentDefinitionLoader.LoadAgentFromJson(
                        """{"kind":"prompt","name":"successor child","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
                    "successor-tool", token);
                child.Push(new(ChatRole.Assistant, "successor child continues"));
                await WaitForNativeHistoryConditionAsync(browser, """
                    document.body.textContent.includes('successor continues assistant') &&
                    document.body.textContent.includes('synthetic_successor_tool') &&
                    document.getElementById('subagent-panel-inner').textContent.includes('successor child continues') &&
                    [...document.querySelectorAll('.chat-user-message')].filter(node =>
                      node.textContent.includes('accepted synthetic user')).length === 1
                    """);
                await current.DrainHistoryAsync();
                Assert.Equal(2, chat.History.Count);
                Assert.Equal(acknowledged, original.AcknowledgedDisplayCursor);
                Assert.Null(control.OutputFailure);
            }
            finally
            {
                window.Close();
                ControllableBrowserFactory.Create = previousFactory;
            }
        });

    private static Task<AgentChat> CreateCanonicalReleaseChatAsync()
        => AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson(
                """{"kind":"prompt","name":"synthetic","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
        });
}
