using System.Collections.Specialized;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Threading.Channels;
using AgentSchema;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class AgentViewModelHostedSubAgentTests
{
    [AvaloniaFact]
    public async Task RestoredChild_FailedUiPublicationReleasesLeaseAndRetryReacquiresRuntime()
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var parent = await CreateChatAsync("parent", scheduler);
        await using var first = await CreateChatAsync("restored-child", scheduler, hosted: true);
        await using var replacement = await CreateChatAsync("restored-child", scheduler, hosted: true);
        replacement.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("restored actual transcript")] });
        var factory = new RestoredProjectionLeaseFactory(first, replacement);
        using var logs = new ObservableLoggerFactory();
        await using var view = new AgentViewModel(parent, "parent", "", logs, scheduler);
        var slots = (INotifyCollectionChanged)view.SubAgentsContainer.Slots;
        void FailPublication(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (args.Action != NotifyCollectionChangedAction.Add) return;
            slots.CollectionChanged -= FailPublication;
            throw new InvalidOperationException("synthetic UI slot publication failure");
        }
        slots.CollectionChanged += FailPublication;
        var stub = new SubAgent(new AgentSessionId(first.AgentSessionId), factory);
        stub.SetRestoredCompletionState(AgentChatCompletionState.Succeeded);
        var members = Assert.IsType<ObservableCollection<IRunningSubAgent>>(typeof(AgentChat)
            .GetField("subAgentItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(parent));
        members.Add(stub);
        await view.ChildCollectionPublication;
        await view.WaitForLocalChildAsync(first.AgentSessionId);
        Assert.Equal(1, factory.Acquisitions);
        Assert.Equal(1, factory.Releases);
        Assert.True(first.IsTerminal);
        Assert.Same(first, stub.AgentChat);
        Assert.Empty(view.SubAgentsContainer.Slots);
        Assert.Empty(view.SubAgentDisplays);
        var failed = Assert.Single(view.AllDetailContents, item => item.Content is AgentChatPlaceholderDetailViewModel);
        Assert.Contains("UI projection failed", Assert.IsType<AgentChatPlaceholderDetailViewModel>(failed.Content).Description);
        view.NavigateToAgent(first.AgentSessionId);
        var document = view.SelectedDetailDocument;
        await view.WaitForLocalChildAsync(first.AgentSessionId);
        Assert.Equal(2, factory.Acquisitions);
        Assert.Equal(1, factory.Releases);
        Assert.Same(replacement, stub.AgentChat);
        var slot = Assert.Single(view.SubAgentsContainer.Slots);
        Assert.Same(replacement, slot.SubAgentViewModel.AgentChat);
        Assert.Same(replacement.History, slot.SubAgentViewModel.History);
        Assert.Equal("restored actual transcript", Assert.IsType<TextContent>(Assert.Single(slot.SubAgentViewModel.History).Contents[0]).Text);
        Assert.Same(document, view.SelectedDetailDocument);
        view.SubAgentsContainer.RemoveSlot(replacement.AgentId);
        view.NavigateToAgent(first.AgentSessionId);
        Assert.Same(slot.SubAgentViewModel, Assert.Single(view.SubAgentsContainer.Slots).SubAgentViewModel);
        Assert.Equal(2, factory.Acquisitions);
        await view.DisposeViewResourcesAsync();
        Assert.Equal(2, factory.Releases);
    }

    private sealed class RestoredProjectionLeaseFactory(AgentChat first, AgentChat replacement) : Phantom.Workspaces.Llm.IRunningAgentChatFactory
    {
        public int Acquisitions { get; private set; }
        public int Releases { get; private set; }
        public ObservableCollection<RunningAgentChat> RunningSessions { get; } = [];
        public Task<RunningAgentChatLease> GetAsync(AgentSessionId sessionId, bool registerAsRunningAgent = true, CancellationToken ct = default)
        {
            Assert.False(registerAsRunningAgent);
            var chat = ++this.Acquisitions == 1 ? first : replacement;
            return Task.FromResult(new RunningAgentChatLease(sessionId, chat, async () =>
            {
                this.Releases++;
                await chat.DisposeAsync();
            }));
        }
        public Task<RunningAgentChatLease> CreateAsync(AgentDefinition definition, AgentSessionId sessionId,
            AgentServices? services = null, string? displayNameOverride = null, string? descriptionOverride = null,
            string? nameOverride = null, CancellationToken ct = default) => throw new InvalidOperationException("Must not create a child.");
        public Task<RunningAgentChatLease> GetOrCreateAsync(AgentSessionId sessionId, AgentDefinition? definition = null,
            AgentServices? services = null, string? displayNameOverride = null, string? descriptionOverride = null,
            bool registerAsRunningAgent = true, CancellationToken ct = default)
            => throw new InvalidOperationException("Must not start a child.");
    }

    [AvaloniaFact]
    public async Task ExistingChild_EnginePublicationAndMissingSlotReuseStayOnViewerScheduler()
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var parent = await CreateChatAsync("parent", TaskScheduler.Default);
        await using var child = await CreateChatAsync("existing-child", TaskScheduler.Default, hosted: true);
        child.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("existing transcript")] });
        using var logs = new ObservableLoggerFactory();
        await using var view = new AgentViewModel(parent, "parent", "", logs, scheduler);
        var publications = new List<bool>();
        ((INotifyCollectionChanged)view.AllDetailContents).CollectionChanged += (_, _) =>
            publications.Add(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
        await Task.Run(() => RegisterAsync(parent, child));
        await view.ChildCollectionPublication;
        view.NavigateToAgent(child.AgentSessionId);
        var document = view.SelectedDetailDocument;
        var navigation = view.SelectedEditorItem;
        var childView = Assert.Single(view.SubAgentsContainer.Slots).SubAgentViewModel;
        var display = Assert.Single(view.SubAgentDisplays);
        view.SubAgentsContainer.RemoveSlot(child.AgentId);
        Assert.Empty(view.SubAgentsContainer.Slots);
        view.NavigateToAgent(child.AgentSessionId);
        Assert.Same(childView, Assert.Single(view.SubAgentsContainer.Slots).SubAgentViewModel);
        Assert.Same(display, Assert.Single(view.SubAgentDisplays));
        Assert.Same(document, view.SelectedDetailDocument);
        Assert.Same(navigation, view.SelectedEditorItem);
        Assert.Same(child.History, childView.History);
        Assert.NotEmpty(publications);
        Assert.All(publications, value => Assert.True(value));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingChild_RemovalOrViewerDisposalFencesPendingProjection(bool dispose)
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var parent = await CreateChatAsync("parent", TaskScheduler.Default);
        await using var child = await CreateChatAsync("existing-child", TaskScheduler.Default, hosted: true);
        using var logs = new ObservableLoggerFactory();
        await using var view = new AgentViewModel(parent, "parent", "", logs, scheduler);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.BeforeLocalChildProjection = _ => { entered.TrySetResult(); return release.Task; };
        await RegisterAsync(parent, child);
        await view.ChildCollectionPublication;
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        view.NavigateToAgent(child.AgentId);
        var document = view.SelectedDetailDocument!;
        var projection = view.WaitForLocalChildAsync(child.AgentId);
        if (dispose) await view.DisposeViewResourcesAsync();
        else
        {
            var members = Assert.IsType<ObservableCollection<IRunningSubAgent>>(typeof(AgentChat)
                .GetField("subAgentItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(parent));
            var member = Assert.Single(parent.SubAgents);
            await Task.Run(() => members.Remove(member));
            await view.ChildCollectionPublication;
            Assert.DoesNotContain(view.AllDetailContents, item => ReferenceEquals(item.Content, document.DetailContent));
            view.NavigateToAgent(parent.AgentId);
        }
        var selection = view.SelectedEditorItem;
        release.TrySetResult();
        await projection;
        Assert.Empty(view.SubAgentsContainer.Slots);
        Assert.Empty(view.SubAgentDisplays);
        Assert.Same(selection, view.SelectedEditorItem);
        Assert.IsType<AgentChatPlaceholderDetailViewModel>(document.DetailContent);
        child.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("runtime remains owned")] });
        Assert.Single(child.History);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingChild_PendingProjectionKeepsOneDocumentAndDoesNotStealNewSelection(bool moveAway)
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var parent = await CreateChatAsync("parent", TaskScheduler.Default);
        await using var child = await CreateChatAsync("existing-child", TaskScheduler.Default, hosted: true);
        child.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("actual child history")] });
        using var logs = new ObservableLoggerFactory();
        await using var view = new AgentViewModel(parent, "parent", "", logs, scheduler);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.BeforeLocalChildProjection = _ => { entered.TrySetResult(); return release.Task; };
        await RegisterAsync(parent, child);
        await view.ChildCollectionPublication;
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        view.NavigateToAgent(child.AgentSessionId);
        var navigation = view.SelectedEditorItem;
        var document = view.SelectedDetailDocument;
        Assert.IsType<AgentChatPlaceholderDetailViewModel>(document!.DetailContent);
        Assert.Empty(view.SubAgentsContainer.Slots);
        view.NavigateToAgent(child.AgentId);
        Assert.Same(navigation, view.SelectedEditorItem);
        Assert.Same(document, view.SelectedDetailDocument);
        if (moveAway) view.NavigateToAgent(parent.AgentId);
        var selected = view.SelectedEditorItem;
        release.TrySetResult();
        await view.WaitForLocalChildAsync(child.AgentId);
        var slot = Assert.Single(view.SubAgentsContainer.Slots);
        Assert.Same(child, slot.SubAgentViewModel.AgentChat);
        Assert.Same(child.History, slot.SubAgentViewModel.History);
        Assert.Single(view.SubAgentDisplays);
        Assert.Single(view.AllDetailContents, item => ReferenceEquals(item.Content, slot.SubAgentViewModel.ConversationDetail));
        Assert.Same(selected, view.SelectedEditorItem);
        if (!moveAway)
        {
            Assert.Same(document, view.SelectedDetailDocument);
            Assert.Same(slot.SubAgentViewModel.ConversationDetail, document.DetailContent);
        }
    }

    [AvaloniaFact]
    public async Task ExistingChild_ProjectionFailureRetriesSameEmptyAvailableConversation()
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var parent = await CreateChatAsync("parent", TaskScheduler.Default);
        await using var child = await CreateChatAsync("empty-child", TaskScheduler.Default, hosted: true);
        using var logs = new ObservableLoggerFactory();
        await using var view = new AgentViewModel(parent, "parent", "", logs, scheduler);
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.BeforeLocalChildProjection = _ => failure.Task;
        await RegisterAsync(parent, child);
        await view.ChildCollectionPublication;
        view.NavigateToAgent(child.AgentId);
        var document = view.SelectedDetailDocument;
        failure.SetException(new InvalidOperationException("synthetic UI construction failure"));
        await view.WaitForLocalChildAsync(child.AgentId);
        Assert.Contains("UI projection failed",
            Assert.IsType<AgentChatPlaceholderDetailViewModel>(document!.DetailContent).Description);
        Assert.Empty(view.SubAgentDisplays);
        view.BeforeLocalChildProjection = null;
        view.NavigateToAgent(child.AgentId);
        var slot = Assert.Single(view.SubAgentsContainer.Slots);
        Assert.Same(child, slot.SubAgentViewModel.AgentChat);
        Assert.Empty(slot.SubAgentViewModel.History);
        Assert.Same(document, view.SelectedDetailDocument);
        Assert.Single(parent.SubAgents);
    }

    [AvaloniaFact]
    public async Task UnresolvedChildLink_ShowsExplicitFailureInsteadOfGenericBrowser()
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var parent = await CreateChatAsync("parent", scheduler);
        using var logs = new ObservableLoggerFactory();
        await using var view = new AgentViewModel(parent, "parent", "", logs, scheduler);

        view.NavigateToAgentHandler!("unresolved-child");

        Assert.IsType<AgentChatPlaceholderDetailViewModel>(view.SelectedDetailDocument!.DetailContent);
        Assert.Equal("sub-agent-unresolved-child", view.SelectedEditorItem!.Id);
        view.NavigateToAgentHandler!("another-unresolved-child");
        Assert.Single(view.AllDetailContents, item => item.Content is AgentChatPlaceholderDetailViewModel);

        await using var child = await CreateChatAsync("late-child", scheduler, hosted: true);
        view.NavigateToAgentHandler!(child.AgentId);
        await RegisterAsync(parent, child);
        Assert.Same(Assert.Single(view.SubAgentsContainer.Slots).SubAgentViewModel.ConversationDetail,
            view.SelectedDetailDocument!.DetailContent);
        Assert.DoesNotContain(view.AllDetailContents, item => item.Content is AgentChatPlaceholderDetailViewModel);
    }

    [AvaloniaFact]
    public async Task BackgroundTaskRouter_RealFactoryDescriptor_RunningLinkOpensHostedTranscript()
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var parent = await CreateChatAsync("parent", scheduler);
        await using var factory = new AgentChatFactory(
            new InMemoryAgentPersistenceStore(), new AgentServices(), scheduler);
        using var logs = new ObservableLoggerFactory();
        await using var view = new AgentViewModel(parent, "parent", "", logs, scheduler);
        var router = new CopilotSubAgentRouter(
            Channel.CreateUnbounded<ChatResponseUpdate>().Writer, factory, parent);
        var registered = new TaskCompletionSource<SubAgent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = (INotifyCollectionChanged)parent.SubAgents;
        void OnChanged(object? sender, NotifyCollectionChangedEventArgs arguments)
        {
            if (parent.SubAgents.OfType<SubAgent>().FirstOrDefault() is { } child)
                registered.TrySetResult(child);
        }
        source.CollectionChanged += OnChanged;
        try
        {
            await router.RouteAsync(new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents =
                [
                    new FunctionCallContent("task-call", "task", new Dictionary<string, object?>
                    {
                        ["mode"] = "background",
                        ["name"] = "release-candidate-gate",
                        ["description"] = "Verify release",
                        ["prompt"] = "Run targeted validation",
                    }),
                ],
            });
            var child = await registered.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal("release-candidate-gate", ((IRunningSubAgent)child).Name);
            Assert.False(child.AgentChat!.AcceptsUserInput);
            var display = Assert.Single(view.SubAgentDisplays);
            var html = RunningSubAgentsHtmlTransformer.BuildPanelHtml(view.SubAgentDisplays, []);
            Assert.Contains($"data-navigate-agent-id=\"{display.AgentId}\"", html);
            view.NavigateToAgentHandler!(display.AgentId);
            var childView = Assert.Single(view.SubAgentsContainer.Slots).SubAgentViewModel;
            Assert.Same(child.AgentChat, childView.AgentChat);
            Assert.Same(childView.ConversationDetail, view.SelectedDetailDocument!.DetailContent);
            var transcript = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var history = (INotifyCollectionChanged)child.AgentChat.History;
            void OnHistoryChanged(object? sender, NotifyCollectionChangedEventArgs arguments)
            {
                if (child.AgentChat.History.Any(item => item.Contents.OfType<TextContent>()
                        .Any(content => content.Text == "release validation transcript")))
                    transcript.TrySetResult();
            }
            history.CollectionChanged += OnHistoryChanged;
            try
            {
                await router.RouteAsync(new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents =
                    [
                        new TextContent("release validation transcript")
                        {
                            AdditionalProperties = new()
                            {
                                [CopilotSdkStreamAdapter.ParentToolCallIdPropertyName] = "native-agent",
                                [CopilotSdkStreamAdapter.SourceToolCallIdPropertyName] = "task-call",
                            },
                        },
                    ],
                });
                ((ICopilotSubAgentReceiver)child.AgentChat.GetService(typeof(ICopilotSubAgentReceiver))!).Complete();
                await transcript.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.DoesNotContain(parent.History, item => item.Contents.OfType<TextContent>()
                    .Any(content => content.Text == "release validation transcript"));
            }
            finally
            {
                history.CollectionChanged -= OnHistoryChanged;
            }
        }
        finally
        {
            source.CollectionChanged -= OnChanged;
            await router.DisposeRemainingLeasesAsync();
        }
    }

    [AvaloniaFact]
    public async Task NativeChild_SessionAliasNavigatesToCanonicalRunningLink()
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var parent = await CreateChatAsync("parent", scheduler);
        using var logs = new ObservableLoggerFactory();
        await using var view = new AgentViewModel(parent, "parent", "", logs, scheduler);
        var definition = CopilotSubAgentDefinitionDefaults.Create(
            subAgentSessionId: "native-child", displayName: "release-candidate-gate",
            description: "Verify release", name: "release-candidate-gate");
        await parent.GetOrCreateAsync("native-child", definition, "task-call");
        var child = (AgentChat)Assert.Single(parent.SubAgents);

        view.NavigateToAgentHandler!(child.AgentSessionId);

        Assert.Same(Assert.Single(view.SubAgentsContainer.Slots).SubAgentViewModel.ConversationDetail,
            view.SelectedDetailDocument!.DetailContent);
        Assert.Equal(child.AgentId, child.Information.AgentId);
    }

    [AvaloniaFact]
    public async Task HostedSdkChild_WithNestedRegisteredWrapper_RunningLinkOpensOwnTranscript()
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var parent = await CreateChatAsync("parent", scheduler);
        await using var child = await CreateChatAsync("release-candidate-gate", scheduler, hosted: true);
        await using var nested = await CreateChatAsync("nested-verification", scheduler, hosted: true);
        await RegisterAsync(child, nested);
        await RegisterAsync(parent, child);
        child.SetCompletionState(AgentChatCompletionState.Running);
        nested.SetCompletionState(AgentChatCompletionState.Running);
        using var logs = new ObservableLoggerFactory();
        await using var view = new AgentViewModel(parent, "parent", "", logs, scheduler);

        var display = Assert.Single(view.SubAgentDisplays);
        var html = RunningSubAgentsHtmlTransformer.BuildPanelHtml(view.SubAgentDisplays, []);
        Assert.Contains($"data-navigate-agent-id=\"{display.AgentId}\"", html);
        view.NavigateToAgentHandler!(display.AgentId);
        var childView = Assert.Single(view.SubAgentsContainer.Slots).SubAgentViewModel;
        Assert.Same(childView.ConversationDetail, view.SelectedDetailDocument!.DetailContent);

        view.NavigateToAgentHandler!(Assert.Single(display.SubAgents).AgentId);
        var nestedView = Assert.Single(childView.SubAgentsContainer.Slots).SubAgentViewModel;
        Assert.Same(nestedView.ConversationDetail, view.SelectedDetailDocument!.DetailContent);
        nested.SetCompletionState(AgentChatCompletionState.Succeeded);
        view.NavigateToAgentHandler!(nested.AgentSessionId);
        Assert.Same(nestedView.ConversationDetail, view.SelectedDetailDocument!.DetailContent);
        var document = view.SelectedDetailDocument;
        var navigation = view.SelectedEditorItem;
        childView.SubAgentsContainer.RemoveSlot(nested.AgentId);
        view.NavigateToAgentHandler!(nested.AgentSessionId);
        Assert.Same(nestedView, Assert.Single(childView.SubAgentsContainer.Slots).SubAgentViewModel);
        Assert.Same(document, view.SelectedDetailDocument);
        Assert.Same(navigation, view.SelectedEditorItem);
        Assert.Single(childView.SubAgentDisplays);
    }

    [AvaloniaFact]
    public async Task HostedSdkWrapper_BrowserRendersNameAndCommandOpensTranscript()
    {
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        await using var parent = await CreateChatAsync("parent", scheduler);
        await using var child = await CreateChatAsync("release-candidate-gate", scheduler, hosted: true);
        await RegisterAsync(parent, child);
        using var logs = new ObservableLoggerFactory();
        await using var view = new AgentViewModel(parent, "parent", "", logs, scheduler);
        view.SelectedEditorItem = view.EditorItems.Single().Children.Single(item => item.Id == "chat-sub-agents");
        var control = new AgentChatEditorControl { DataContext = view };
        var browser = view.SubAgentsContainer.Browser;
        var template = control.DataTemplates.Single(item => item.Match(browser));
        var browserControl = template.Build(browser)!;
        browserControl.DataContext = browser;
        var window = new Window { Width = 1000, Height = 700, Content = browserControl };
        try
        {
            window.Show();
            window.UpdateLayout();
            var card = browserControl.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Command == browser.OpenChildCommand);
            Assert.Contains(card.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == "release-candidate-gate");
            Assert.Equal(child.AgentId, card.CommandParameter);
            card.Command!.Execute(card.CommandParameter);
            Assert.Same(Assert.Single(view.SubAgentsContainer.Slots).SubAgentViewModel.ConversationDetail,
                view.SelectedDetailDocument!.DetailContent);
        }
        finally
        {
            window.Close();
        }
    }

    private static Task<AgentChat> CreateChatAsync(string name, TaskScheduler scheduler, bool hosted = false)
        => AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = hosted
                ? CopilotSubAgentDefinitionDefaults.Create(
                    subAgentSessionId: name, displayName: name, description: "Verify release", name: name)
                : AgentDefinitionLoader.LoadAgentFromJson(
                    """{"kind":"prompt","name":"parent","model":{"id":"test","provider":"echo","apiType":"Echo"},"tools":[]}"""),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = scheduler,
            DisplayNameOverride = name,
        });

    private static async Task RegisterAsync(AgentChat parent, AgentChat child)
    {
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = (INotifyCollectionChanged)parent.SubAgents;
        void OnChanged(object? sender, NotifyCollectionChangedEventArgs arguments)
        {
            if (parent.SubAgents.OfType<SubAgent>().Any(agent => agent.SessionId.Value == child.AgentSessionId))
                registered.TrySetResult();
        }
        source.CollectionChanged += OnChanged;
        try
        {
            await ((ISubAgentTable)parent).Add(child);
            await registered.Task.WaitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            source.CollectionChanged -= OnChanged;
        }
    }
}
