using Avalonia.Headless.XUnit;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using AgentSchema;
using Avalonia.Controls;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Agent.Gui.ViewModels.Visualization;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.SlashCommands;

using Phantom.Workspaces.Testing.Gui;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class AgentChatOutputControlTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatOutput_LivePublicationFailure_IsVisibleOutsideFailedBrowser(bool startupOwner)
    {
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = CreateAgentDefinition(),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
        });
        using var progress = new AgentStartupProgress(useBoundedHistory: true);
        progress.Observe(chat);
        using var logger = new ObservableLoggerFactory();
        await using var agent = new AgentViewModel(chat, "publication-failure", "", logger,
            TaskScheduler.FromCurrentSynchronizationContext(), startupProgress: progress);
        var control = new AgentChatOutputControl { DataContext = startupOwner ? progress : agent };
        var window = new Window { Width = 600, Height = 300, Content = control };
        window.Show();
        var model = Assert.IsType<ChatOutputHtmlModel>(GetOutputModel(control));
        var browser = GetBrowser(control);
        try
        {
            await model.HistoryLoaded;
            await model.DrainHistoryAsync();
            var banner = control.FindControl<Border>("OutputFailureBanner");
            var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (banner is not null)
                banner.PropertyChanged += (_, args) =>
                {
                    if (args.Property == Border.IsVisibleProperty && banner.IsVisible)
                        shown.TrySetResult();
                };
            var original = new IOException("synthetic private publication exception");
            browser.EndBatchAsyncOverride = () => Task.FromException(original);
            var running = new AgentChatRunningItem();
            running.Items.Add(new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("synthetic active output")],
            });
            chat.RunningItems.Add(running);
            Assert.Same(original, await Assert.ThrowsAsync<IOException>(() => model.DrainHistoryAsync()));
            Assert.Same(original, await Assert.ThrowsAsync<IOException>(() => model.HistoryProjectionSettled));
            Assert.NotNull(banner);
            await shown.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(banner.IsEffectivelyVisible);
            Assert.Same(original, control.OutputFailure);
            var text = Assert.IsType<TextBlock>(banner.Child).Text!;
            Assert.Contains("stopped updating", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("reopen", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("do not resend", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(original.Message, text, StringComparison.Ordinal);
            Assert.Same(browser, control.FindControl<Border>("BrowserHost")!.Child);
            Assert.Empty(chat.History);
        }
        finally
        {
            browser.EndBatchAsyncOverride = null;
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatOutput_LateFailureFromReplacedGeneration_DoesNotMarkSuccessorStale(bool startupOwner)
    {
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = CreateAgentDefinition(),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
        });
        using var progress = new AgentStartupProgress(useBoundedHistory: true);
        progress.Observe(chat);
        using var logger = new ObservableLoggerFactory();
        await using var agent = new AgentViewModel(chat, "publication-generation", "", logger,
            TaskScheduler.FromCurrentSynchronizationContext(), startupProgress: progress);
        var control = new AgentChatOutputControl { DataContext = startupOwner ? progress : agent };
        var window = new Window { Width = 600, Height = 300, Content = control };
        window.Show();
        var browser = GetBrowser(control);
        var previous = Assert.IsType<ChatOutputHtmlModel>(GetOutputModel(control));
        try
        {
            await previous.HistoryLoaded;
            await previous.DrainHistoryAsync();
            var observation = control.OutputFailureObserved;
            var original = new IOException("synthetic retired generation failure");
            browser.EndBatchAsyncOverride = () =>
            {
                browser.EndBatchAsyncOverride = null;
                browser.FireReady();
                return Task.FromException(original);
            };
            var running = new AgentChatRunningItem();
            running.Items.Add(new AgentChatHistoryItem
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("synthetic current content")],
            });
            chat.RunningItems.Add(running);
            Assert.Same(original, await previous.FailureNotification);
            Assert.Same(original, await Assert.ThrowsAsync<IOException>(() => previous.HistoryProjectionSettled));
            await observation;
            var current = Assert.IsType<ChatOutputHtmlModel>(GetOutputModel(control));
            Assert.NotSame(previous, current);
            await current.HistoryLoaded;
            await current.DrainHistoryAsync();
            Assert.Null(control.OutputFailure);
            Assert.False(control.FindControl<Border>("OutputFailureBanner")!.IsVisible);
            Assert.Contains(browser.PostedMessages,
                message => IsCommand(message, "update", current.GenerationId, contentFragment: "synthetic current content"));
        }
        finally
        {
            browser.EndBatchAsyncOverride = null;
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("/model")]
    [InlineData("/working-directory C:\\project")]
    public async Task StartupSlashSubmission_PreservesDraftUntilNormalReadyRoutingExists(string slashCommand)
    {
        var store = new GatedDisplayPrefixStore { HoldRuntimeRestore = true };
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "startup-slash-routing" },
            NewMessages = [new(ChatRole.User, "original persisted history")],
        });
        using var progress = new AgentStartupProgress(useBoundedHistory: true);
        var inputAvailable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        progress.Conversation.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AgentChatConversationDetailViewModel.InputQueue) &&
                progress.Conversation.InputQueue is not null) inputAvailable.TrySetResult();
        };
        AgentChat? runtime = null;
        var creation = AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = "startup-slash-routing", ConfiguredStore = store,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = CreateAgentDefinition(),
        }, chat => { runtime = chat; progress.Observe(chat); });
        Window? window = null;
        try
        {
            await store.RuntimeRestoreEntered.Task;
            await inputAvailable.Task;
            Assert.False(creation.IsCompleted);
            Assert.NotNull(runtime);
            var input = Assert.IsType<InputQueueViewModel>(progress.Conversation.InputQueue);
            await input.HoldAllQueuesAsync();
            var queues = ((IAgentChat)runtime).InputQueues;
            var composer = input.DefaultComposer;
            var control = new QueueComposerControl { DataContext = composer };
            window = new Window { Width = 600, Height = 300, Content = control };
            window.Show();
            composer.InputText = slashCommand;
            var submit = Assert.IsType<AsyncRelayCommand>(composer.SubmitCommand);
            submit.Execute(null);
            await submit.LastExecutionTask!;
            await runtime.WaitForNotePublicationsAsync();
            Assert.Equal(slashCommand, composer.InputText);
            Assert.Empty(queues.DefaultQueue.Snapshot.Items);
            Assert.True(composer.HasSubmissionFeedback);
            Assert.Equal("Slash commands will be available when startup completes. Your draft was preserved.",
                composer.SubmissionFeedback);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var feedback = Assert.IsType<TextBlock>(control.FindControl<TextBlock>("SubmissionFeedbackText"));
            Assert.True(feedback.IsEffectivelyVisible);
            Assert.Equal(composer.SubmissionFeedback, feedback.Text);
            Assert.Empty(runtime.History);
            Assert.DoesNotContain(runtime.History, item => item.Role == ChatRole.User &&
                item.Contents.OfType<TextContent>().Any(content => content.Text == slashCommand));
            composer.InputText = slashCommand + " retained suffix";
            Assert.True(composer.SubmitBeforeCursor(slashCommand.Length, out _));
            await runtime.WaitForNotePublicationsAsync();
            Assert.Equal(slashCommand + " retained suffix", composer.InputText);
            Assert.Empty(queues.DefaultQueue.Snapshot.Items);
            Assert.True(composer.HasSubmissionFeedback);
            Assert.Empty(runtime.History);

            composer.InputText = "normal text before restore";
            submit.Execute(null);
            await submit.LastExecutionTask!;
            var queued = Assert.Single(queues.DefaultQueue.Snapshot.Items);
            Assert.Equal("normal text before restore", Assert.Single(queued.Messages).Text);
            Assert.Empty(composer.InputText);
            Assert.False(composer.HasSubmissionFeedback);
            Assert.False(feedback.IsVisible);
            Assert.Equal(AgentInputQueueCommandStatus.Applied,
                (await input.RemoveQueueItemAsync(queues.DefaultQueue.Snapshot.QueueId, queued.ItemId)).Status);
            composer.InputText = slashCommand;
            store.RuntimeRestoreAllowed.TrySetResult();
            await using var chat = await creation;
            using var logger = new ObservableLoggerFactory();
            await using var agent = new AgentViewModel(chat, "startup-slash-routing", "", logger,
                TaskScheduler.FromCurrentSynchronizationContext(), startupProgress: progress);
            progress.CompleteReady(agent);
            Assert.Same(input, agent.InputQueue);
            Assert.False(await composer.SubmitAsync(TestContext.Current.CancellationToken));
            Assert.Equal(slashCommand, composer.InputText);
            Assert.Empty(queues.DefaultQueue.Snapshot.Items);
            var contexts = 0;
            agent.ConfigureSlashCommands(() =>
            {
                contexts++;
                return new SlashCommandContext { AgentChat = chat };
            });
            Assert.NotNull(composer.SlashCommandInterceptorAsync);
            Assert.False(composer.HasSubmissionFeedback);
            Assert.Equal(slashCommand, composer.InputText);
            composer.InputText = "/help";
            submit.Execute(null);
            await submit.LastExecutionTask!;
            await chat.WaitForNotePublicationsAsync();
            Assert.Equal(1, contexts);
            Assert.Empty(composer.InputText);
            Assert.Empty(queues.DefaultQueue.Snapshot.Items);
            Assert.Contains(chat.History, item => item.Role == AgentChatHistoryItem.HelpChatRole);
            Assert.DoesNotContain(chat.History, item => item.Role == ChatRole.User &&
                item.Contents.OfType<TextContent>().Any(content =>
                    content.Text == slashCommand || content.Text == "/help"));
        }
        finally
        {
            window?.Close();
            store.RuntimeRestoreAllowed.TrySetResult();
            await using var chat = await creation;
        }
    }

    [AvaloniaTheory]
    [InlineData("complete")]
    [InlineData("retire")]
    [InlineData("disposal-failure")]
    [InlineData("partial")]
    public async Task DisplayHistory_WithoutContentSearch_HydratesWithoutReadingToolBodiesAndRetires(string outcome)
    {
        var partial = outcome is "partial" or "retire";
        var count = partial ? 404 : 4;
        var store = new GatedDisplayPrefixStore { HoldRuntimeRestore = true };
        if (!partial) store.OlderAllowed.TrySetResult();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "opt-in-tool-search" },
            NewMessages = Enumerable.Range(0, count).Select(index => index % 2 == 0
                ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"call-{index}", "read")])
                : new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"call-{index - 1}",
                    $"body-secret-{index}")])).ToArray(),
        });
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel([], [], () => false, sink);
        Task? attachment = null;
        var creation = AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = "opt-in-tool-search", ConfiguredStore = store,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = CreateAgentDefinition(),
        }, chat => attachment = model.AttachDisplayHistoryAsync(
            Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource)));
        InvalidOperationException? disposalFailure = null;
        try
        {
            await store.RuntimeRestoreEntered.Task;
            await attachment!;
            await model.InitialDisplayReady;
            store.RuntimeRestoreAllowed.TrySetResult();
            var chat = await creation;
            if (!partial) await model.HistoryLoaded;
            await model.DrainHistoryAsync();
            Assert.Equal(0, store.ToolReads);
            Assert.Equal(0, model.CachedToolPayloadCount);
            if (partial)
            {
                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                if (outcome != "retire") store.OlderAllowed.TrySetResult();
            }
            if (outcome != "retire")
            {
                await model.DisplayHistoryHydrated;
                await model.DrainHistoryAsync();
                Assert.Equal(count, (await model.CaptureCanonicalDisplayHistoryAsync()).Length);
            }
            Assert.DoesNotContain(sink.Commands, command =>
                command.Path is "history-search-status" or "history-tool-search-status");
            Assert.Equal(0, store.ToolReads);
            Assert.Equal(0, model.CachedToolPayloadCount);
            Assert.InRange(store.MaximumRequestedMessages, 1, 200);
            Assert.InRange(store.MaximumRequestedBytes, 1, 4 * 1024 * 1024);
            if (outcome == "disposal-failure")
                store.ReleaseFailure = disposalFailure = new InvalidOperationException("owned snapshot release failed");
        }
        finally
        {
            store.RuntimeRestoreAllowed.TrySetResult();
            store.OlderAllowed.TrySetResult();
            store.ToolReadAllowed.TrySetResult();
            model.Dispose();
            if (disposalFailure is null) await model.HistoryProjectionSettled;
            else Assert.Same(disposalFailure,
                await Assert.ThrowsAsync<InvalidOperationException>(() => model.HistoryProjectionSettled));
            var chat = await creation;
            await chat.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task DisplayHistory_SourceReplacementPreservesHydrationWithoutSearchOrPayloadReads()
    {
        var store = new CanonicalSearchStore();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "search-replacement" },
            NewMessages =
            [
                new(ChatRole.Assistant, [new FunctionCallContent("search-call", "read")]),
                new(ChatRole.Tool, [new FunctionResultContent("search-call", "complete body")]),
            ],
        });
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(store, history);
        await source.InitializeAsync("search-replacement", TestContext.Current.CancellationToken);
        foreach (var restored in (await source.ReadRestoreAsync(TestContext.Current.CancellationToken))!)
            history.Add(new() { Role = restored.Message.Role, Contents = restored.Message.Contents.ToArray() });
        source.BeginRuntimePublication();
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel("search-replacement", () => true, [], [], () => false,
            sink, displaySource: source);
        await model.AttachDisplayHistoryAsync(source);
        await model.DisplayHistoryHydrated;
        try
        {
            source.RetainLocalReferencesForRuntimeRestart();
            await source.DisposeAsync();
            var replacementHistory = new AgentChatHistoryCollection();
            await using var replacement = new AgentChatPresentationSource(store, replacementHistory);
            await replacement.InitializeAsync("search-replacement", TestContext.Current.CancellationToken);
            foreach (var restored in (await replacement.ReadRestoreAsync(TestContext.Current.CancellationToken))!)
                replacementHistory.Add(new() { Role = restored.Message.Role, Contents = restored.Message.Contents.ToArray() });
            replacement.BeginRuntimePublication();
            await model.ReattachLocalDisplayHistoryAsync(replacement);
            Assert.Same(replacement, model.AttachedDisplaySource);
            await model.DisplayHistoryHydrated;
            Assert.True(model.DisplayHistoryHydrated.IsCompletedSuccessfully);
            await model.DrainHistoryAsync();
            Assert.Equal(2, (await model.CaptureCanonicalDisplayHistoryAsync()).Length);
            Assert.DoesNotContain(sink.Commands, command =>
                command.Path is "history-search-status" or "history-tool-search-status");
            Assert.Equal(0, model.CachedToolPayloadCount);
            Assert.Equal(0, store.ToolReads);
        }
        finally
        {
            store.ToolReadRetirementAllowed.TrySetResult();
            model.Dispose();
            await model.HistoryProjectionSettled;
        }
    }

    [AvaloniaTheory]
    [InlineData("ready")]
    [InlineData("retire")]
    [InlineData("failure")]
    public async Task StartupInput_AppliesAndCancelsBeforeRuntimeRestoreAndRetainsDraftAtReady(string outcome)
    {
        var store = new GatedDisplayPrefixStore { HoldRuntimeRestore = true };
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "early-owned-input" },
            NewMessages = [new(ChatRole.User, "complete persisted history")],
        });
        using var progress = new AgentStartupProgress(useBoundedHistory: true);
        var inputAvailable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        progress.Conversation.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AgentChatConversationDetailViewModel.InputQueue) &&
                progress.Conversation.InputQueue is not null) inputAvailable.TrySetResult();
        };
        IAgentChat? constructed = null;
        var creation = AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = "early-owned-input", ConfiguredStore = store,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = CreateAgentDefinition(),
        }, chat => { constructed = chat; progress.Observe(chat); });
        try
        {
            await store.RuntimeRestoreEntered.Task;
            await inputAvailable.Task;
            Assert.False(creation.IsCompleted);
            Assert.False(progress.Conversation.IsReady);
            var input = Assert.IsType<InputQueueViewModel>(progress.Conversation.InputQueue);
            var runtime = Assert.IsType<AgentChat>(constructed);
            var modalApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var modalRemoved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            progress.Conversation.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(AgentChatConversationDetailViewModel.IsInputGated)) return;
                if (progress.Conversation.IsInputGated) modalApplied.TrySetResult();
                else modalRemoved.TrySetResult();
            };
            runtime.PublishModal(new()
            {
                Id = "startup-modal", OwnerAgentId = runtime.AgentId, Title = "Owned approval",
                Body = "Startup approval", Content = new ApprovalModalContent { ApproveLabel = "Y", RejectLabel = "N" },
            });
            await modalApplied.Task;
            Assert.True(progress.Conversation.IsInputGated);
            runtime.PublishModalDismiss("startup-modal");
            await modalRemoved.Task;
            Assert.False(progress.Conversation.IsInputGated);
            await input.HoldAllQueuesAsync();
            var runtimeQueue = ((IAgentChat)runtime).InputQueues.DefaultQueue;
            var submitted = await input.AppendToQueueAsync(runtimeQueue.Snapshot.QueueId,
                [new TextContent("accepted before restore")]);
            Assert.Equal(AgentInputQueueCommandStatus.Applied, submitted.Status);
            var queued = Assert.Single(runtimeQueue.Snapshot.Items);
            Assert.Equal("accepted before restore", Assert.Single(queued.Messages).Text);
            Assert.Equal(AgentInputQueueCommandStatus.Applied,
                (await input.RemoveQueueItemAsync(runtimeQueue.Snapshot.QueueId, queued.ItemId)).Status);
            Assert.Empty(runtimeQueue.Snapshot.Items);
            input.InputText = "retained startup draft";
            if (outcome != "ready")
            {
                if (outcome == "retire") progress.Dispose();
                else progress.ReportFailure("Owned startup failure");
                Assert.Null(progress.Conversation.InputQueue);
            }
            store.RuntimeRestoreAllowed.TrySetResult();
            await using var chat = await creation;
            if (outcome == "ready")
            {
                using var logger = new ObservableLoggerFactory();
                await using var agent = new AgentViewModel(chat, "early-owned-input", "", logger,
                    TaskScheduler.FromCurrentSynchronizationContext(), startupProgress: progress);
                progress.CompleteReady(agent);
                Assert.Same(input, agent.InputQueue);
                Assert.Same(input, progress.Conversation.InputQueue);
                Assert.Equal("retained startup draft", agent.InputQueue!.InputText);
                Assert.Single(chat.History);
                var readyModalApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                progress.Conversation.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(AgentChatConversationDetailViewModel.IsInputGated) &&
                        progress.Conversation.IsInputGated) readyModalApplied.TrySetResult();
                };
                runtime.PublishModal(new()
                {
                    Id = "ready-modal", OwnerAgentId = runtime.AgentId, Title = "Ready approval",
                    Body = "Ready approval", Content = new ApprovalModalContent { ApproveLabel = "Y", RejectLabel = "N" },
                });
                await readyModalApplied.Task;
                Assert.True(progress.Conversation.IsInputGated);
            }
        }
        finally
        {
            store.RuntimeRestoreAllowed.TrySetResult();
            await using var chat = await creation;
        }
    }

    [AvaloniaTheory]
    [InlineData("complete")]
    [InlineData("failure")]
    [InlineData("retire")]
    public async Task RecentNativeReceipt_AutomaticOlderHydrationIsIndependentOfRuntimeRestore(string outcome)
    {
        var store = new GatedDisplayPrefixStore();
        store.OlderAllowed.TrySetResult();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "runtime-priority" },
            NewMessages = Enumerable.Range(0, 4504)
                .Select(index => new ChatMessage(ChatRole.User, "ordinary-" + index)).ToArray(),
        });
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = "runtime-priority", ConfiguredStore = store,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = CreateAgentDefinition(),
        });
        var runtimePopulation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new RecordingChatOutputHtmlSink();
        using var model = new ChatOutputHtmlModel(
            "runtime-priority", static () => true, [], chat.RunningItems, () => false, sink,
            historyPopulation: () => runtimePopulation.Task,
            displaySource: Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource));
        InvalidDataException? expectedFailure = null;
        try
        {
            await model.InitialDisplayReady;
            await model.DisplayHistoryHydrated;
            await model.DrainHistoryAsync();
            Assert.False(runtimePopulation.Task.IsCompleted);
            Assert.False(model.HistoryLoaded.IsCompleted);
            Assert.Equal(23, store.DisplayReads);
            Assert.Equal(4504, model.HistoryMetadataVisits);
            Assert.Equal(4504, model.LogicalHistoryCount);
            Assert.Contains(sink.Commands, command => command.Content?.Contains("ordinary-4503") == true);
            if (outcome == "complete")
            {
                runtimePopulation.SetResult();
                await model.HistoryLoaded;
                Assert.Equal(23, store.DisplayReads);
                Assert.Equal(4504, model.HistoryMetadataVisits);
                Assert.Equal(4504, model.LogicalHistoryCount);
            }
            else if (outcome == "failure")
            {
                expectedFailure = new InvalidDataException("owned runtime restore failed");
                runtimePopulation.SetException(expectedFailure);
                Assert.Same(expectedFailure, await Assert.ThrowsAsync<InvalidDataException>(() => model.HistoryLoaded));
                Assert.Equal(23, store.DisplayReads);
                Assert.True(model.DisplayHistoryHydrated.IsCompletedSuccessfully);
            }
            else
            {
                model.Dispose();
                await model.HistoryProjectionSettled;
                Assert.False(runtimePopulation.Task.IsCompleted);
                Assert.Equal(23, store.DisplayReads);
            }
        }
        finally
        {
            runtimePopulation.TrySetResult();
            model.Dispose();
            await model.HistoryProjectionSettled;
        }
    }

    [AvaloniaFact]
    public async Task LateSourceStartup_HistoryLoadedJoinsOlderEofAcrossRetainedReadyTransition()
    {
        var store = new GatedDisplayPrefixStore();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "late-source-barrier" },
            NewMessages = Enumerable.Range(0, 4504)
                .Select(index => new ChatMessage(ChatRole.User, "ordinary-" + index)).ToArray(),
        });
        using var progress = new AgentStartupProgress(useBoundedHistory: true);
        var control = new AgentChatOutputControl();
        SetAttached(control);
        control.DataContext = progress;
        await control.BrowserReadyCompleted;
        var model = Assert.IsType<ChatOutputHtmlModel>(GetOutputModel(control));
        await model.DrainHistoryAsync();
        var browser = GetBrowser(control);
        Assert.Equal(0, browser.BatchCount);
        Assert.Equal(0, CountUpdateCommands(browser));
        Assert.DoesNotContain(browser.PostedMessages, message =>
        {
            using var document = JsonDocument.Parse(message);
            return document.RootElement.TryGetProperty("type", out var type) && type.GetString() == "scroll";
        });
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = "late-source-barrier", ConfiguredStore = store,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = CreateAgentDefinition(),
        }, progress.Observe);
        using var logger = new ObservableLoggerFactory();
        await using var agent = new AgentViewModel(chat, "late-source", "", logger,
            TaskScheduler.FromCurrentSynchronizationContext(), startupProgress: progress);
        Task? hydrated = null;
        try
        {
            await model.InitialDisplayReady;
            await store.OlderEntered.Task;
            hydrated = model.HistoryLoaded;
            Assert.False(hydrated.IsCompleted);
            Assert.Same(hydrated, control.HistoryLoaded);
            progress.CompleteReady(agent);
            Assert.Same(model, GetOutputModel(control));
            Assert.Same(hydrated, control.HistoryLoaded);
            Assert.False(control.HistoryLoaded.IsCompleted);
            Assert.Same(agent, progress.Conversation.Agent);
            var input = Assert.IsType<InputQueueViewModel>(progress.Conversation.InputQueue);
            await input.HoldAllQueuesAsync();
            var runtimeQueues = ((IAgentChat)chat).InputQueues;
            var queueId = runtimeQueues.DefaultQueue.Snapshot.QueueId;
            var submitted = await input.AppendToQueueAsync(queueId, [new TextContent("before older EOF")]);
            Assert.Equal(AgentInputQueueCommandStatus.Applied, submitted.Status);
            var queued = Assert.Single(runtimeQueues.DefaultQueue.Snapshot.Items);
            Assert.Equal("before older EOF", Assert.Single(queued.Messages).Text);
            var cancelled = await input.RemoveQueueItemAsync(queueId, queued.ItemId);
            Assert.Equal(AgentInputQueueCommandStatus.Applied, cancelled.Status);
            Assert.Empty(runtimeQueues.DefaultQueue.Snapshot.Items);
            Assert.False(control.HistoryLoaded.IsCompleted);
        }
        finally { store.OlderAllowed.TrySetResult(); }
        await control.HistoryLoaded;
        Assert.Same(hydrated, control.HistoryLoaded);
        Assert.True(control.HistoryLoaded.IsCompletedSuccessfully);
        Assert.Equal(4504, model.LogicalHistoryCount);
        Assert.Equal(4504, model.HistoryMetadataVisits);
        Assert.Equal(23, store.DisplayReads);
        Assert.Equal(0, store.ToolReads);
        control.DataContext = null;
        await model.HistoryProjectionSettled;
    }

    [AvaloniaFact]
    public async Task SourcePage_ScrollFollowsActualReceiptAndOlderHydrationDoesNotRepeatIt()
    {
        var store = new GatedDisplayPrefixStore();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "source-scroll-receipt" },
            NewMessages = Enumerable.Range(0, 4504)
                .Select(index => new ChatMessage(ChatRole.User, "ordinary-" + index)).ToArray(),
        });
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = "source-scroll-receipt", ConfiguredStore = store,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = CreateAgentDefinition(),
        });
        var sink = new HeldSourcePageReceiptSink();
        using var model = new ChatOutputHtmlModel([], chat.RunningItems, () => false, sink);
        await model.AttachDisplayHistoryAsync(Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource));
        try
        {
            await sink.Entered.Task;
            Assert.False(model.InitialDisplayReady.IsCompleted);
            Assert.Equal(0, sink.Scrolls);
            Assert.Contains(sink.Recorded.Commands, command => command.Path == "history-loading-state");
            sink.Release.TrySetResult();
            await model.InitialDisplayReady;
            await store.OlderEntered.Task;
            Assert.Equal(1, sink.Scrolls);
            Assert.False(sink.ScrolledInsideBatch);
            Assert.False(model.DisplayHistoryHydrated.IsCompleted);
            chat.History.Add(new() { Role = ChatRole.User, Contents = [new TextContent("live-follow")] });
            await model.DrainHistoryAsync();
            Assert.Equal(2, sink.Scrolls);
        }
        finally
        {
            sink.Release.TrySetResult();
            store.OlderAllowed.TrySetResult();
        }
        await model.DisplayHistoryHydrated;
        Assert.Equal(2, sink.Scrolls);
        Assert.False(sink.ScrolledInsideBatch);
        Assert.Contains(sink.Recorded.Commands, command =>
            command.Path == "history-loading-state" && command.Content!.Contains("History loaded (4504"));
        model.Dispose();
        await model.HistoryProjectionSettled;
    }

    private sealed class HeldSourcePageReceiptSink : IChatOutputHtmlSink
    {
        internal RecordingChatOutputHtmlSink Recorded { get; } = new();
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Scrolls { get; private set; }
        internal bool ScrolledInsideBatch { get; private set; }
        private bool inBatch;
        private bool pageStatusSeen;
        public void BeginBatch() => this.inBatch = true;
        public Task EndBatchAsync()
        {
            this.inBatch = false;
            if (!this.pageStatusSeen) return Task.CompletedTask;
            this.Entered.TrySetResult();
            return this.Release.Task;
        }
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            this.Recorded.UpdateContent(path, location, content);
            if (path == "history-loading-state") this.pageStatusSeen = true;
        }
        public void RemoveContent(string path) => this.Recorded.RemoveContent(path);
        public void MoveContent(ChatOutputContentMove move) => this.Recorded.MoveContent(move);
        public void PatchToolContent(ChatOutputToolContentPatch patch) => this.Recorded.PatchToolContent(patch);
        public void ScrollToBottom()
        {
            this.Scrolls++;
            this.ScrolledInsideBatch |= this.inBatch;
        }
    }

    [AvaloniaFact]
    public async Task ReadySourceControl_HistoryLoadedJoinsAuthoritativeEofWithoutBlockingRecentInteraction()
    {
        var store = new GatedDisplayPrefixStore();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "ready-source-barrier" },
            NewMessages = Enumerable.Range(0, 4504)
                .Select(index => new ChatMessage(ChatRole.User, "ordinary-" + index)).ToArray(),
        });
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = "ready-source-barrier", ConfiguredStore = store,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = CreateAgentDefinition(),
        });
        using var logger = new ObservableLoggerFactory();
        await using var agent = new AgentViewModel(chat, "ready-source", "", logger,
            TaskScheduler.FromCurrentSynchronizationContext());
        var control = new AgentChatOutputControl();
        SetAttached(control);
        control.DataContext = agent;
        await control.BrowserReadyCompleted;
        var model = Assert.IsType<ChatOutputHtmlModel>(GetOutputModel(control));
        try
        {
            await model.InitialDisplayReady;
            await store.OlderEntered.Task;
            Assert.False(model.HistoryLoaded.IsCompleted);
            Assert.False(control.HistoryLoaded.IsCompleted);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.TurnCompleted += (_, item) =>
            {
                if (item.Role == ChatRole.Assistant) completed.TrySetResult();
            };
            chat.EnqueueUserMessage("ready-source input before older EOF");
            await completed.Task;
            await model.DrainHistoryAsync();
            Assert.False(control.HistoryLoaded.IsCompleted);
            Assert.Contains(GetBrowser(control).PostedMessages,
                message => message.Contains("ready-source input before older EOF"));
        }
        finally { store.OlderAllowed.TrySetResult(); }
        await control.HistoryLoaded;
        Assert.True(model.DisplayHistoryHydrated.IsCompletedSuccessfully);
        Assert.True(model.LogicalHistoryCount >= 4506);
        Assert.Equal(23, store.DisplayReads);
        Assert.Equal(0, store.ToolReads);
        control.DataContext = null;
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundedProductionSource_LivePressureReachesRuntimeAndRetiringViewReleasesCapturedWait(bool closeView)
    {
        var store = new GatedDisplayPrefixStore();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "bounded-pressure" },
            NewMessages = Enumerable.Range(0, 4504)
                .Select(index => new ChatMessage(ChatRole.User, "ordinary-" + index)).ToArray(),
        });
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = "bounded-pressure", ConfiguredStore = store,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = CreateAgentDefinition(),
        });
        using var sink = new HeldPreparationSink();
        using var model = new ChatOutputHtmlModel([], chat.RunningItems, () => false, sink);
        await model.AttachDisplayHistoryAsync(Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource));
        await model.InitialDisplayReady;
        await store.OlderEntered.Task;
        try
        {
            sink.Armed = 1;
            chat.History.Add(new() { Role = ChatRole.User, Contents = [new TextContent("park-boundary")] });
            await sink.Entered.Task;
            chat.History.AddRange(Enumerable.Range(0, 4097).Select(index => new AgentChatHistoryItem
            {
                Role = ChatRole.User, Contents = [new TextContent("live-pressure-" + index)],
            }).ToArray());
            var pressure = chat.History.WaitForProjectionCapacityAsync();
            Assert.False(pressure.IsCompleted);
            Assert.False(model.DisplayHistoryHydrated.IsCompleted);
            if (closeView)
            {
                model.Dispose();
                await pressure.WaitAsync(TestContext.Current.CancellationToken);
                Assert.False(sink.Allowed.IsSet);
                Assert.False(store.OlderAllowed.Task.IsCompleted);
            }
            else
            {
                sink.Allowed.Set();
                await pressure;
                await model.DrainHistoryAsync();
                Assert.Equal(8602, model.LogicalHistoryCount);
                Assert.Contains(sink.Recorded.Commands,
                    command => command.Content?.Contains("live-pressure-4096", StringComparison.Ordinal) == true);
                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
            }
        }
        finally
        {
            sink.Allowed.Set();
            store.OlderAllowed.TrySetResult();
        }
        if (!closeView) await model.DisplayHistoryHydrated;
        model.Dispose();
        await model.HistoryProjectionSettled;
        await chat.History.WaitForProjectionCapacityAsync();
    }

    private sealed class HeldPreparationSink : IChatOutputHtmlSink, IDisposable
    {
        internal int Armed;
        internal RecordingChatOutputHtmlSink Recorded { get; } = new();
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Allowed { get; } = new();
        public Action PrepareUpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            if (content.Contains("park-boundary", StringComparison.Ordinal) && Interlocked.Exchange(ref this.Armed, 0) != 0)
            {
                Assert.False(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
                this.Entered.TrySetResult();
                // Deliberately park only pure preparation on the projection worker, never the UI.
                this.Allowed.Wait();
            }
            return () => this.Recorded.UpdateContent(path, location, content);
        }
        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
            => this.Recorded.UpdateContent(path, location, content);
        public void RemoveContent(string path) => this.Recorded.RemoveContent(path);
        public void MoveContent(ChatOutputContentMove move) => this.Recorded.MoveContent(move);
        public void PatchToolContent(ChatOutputToolContentPatch patch) => this.Recorded.PatchToolContent(patch);
        public void ScrollToBottom() { }
        public void Dispose() => this.Allowed.Dispose();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundedProductionSource_RecentReadyRuntimeRemainsInteractiveWhileOlderDisplayReadIsHeld(bool interrupt)
    {
        var store = new GatedDisplayPrefixStore();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "bounded-control" },
            NewMessages = Enumerable.Range(0, 4504)
                .Select(index => new ChatMessage(ChatRole.User, "ordinary-" + index)).ToArray(),
        });
        var client = interrupt ? new DeterministicTestChatClient() : null;
        var interrupted = client?.EnqueueStreamingResponse(isDisposalReady: false);
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = "bounded-control", ConfiguredStore = store,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = CreateAgentDefinition(),
            ClientOverride = client,
        });
        using var progress = new AgentStartupProgress(useBoundedHistory: true);
        progress.Observe(chat);
        Assert.Empty(progress.History);
        var control = new AgentChatOutputControl();
        SetAttached(control);
        control.DataContext = progress;
        await control.BrowserReadyCompleted;
        var model = Assert.IsType<ChatOutputHtmlModel>(GetOutputModel(control));
        using var logger = new ObservableLoggerFactory();
        await using var agent = new AgentViewModel(new()
        {
            AgentChat = chat, DisplayName = "bounded", Description = "", LoggerFactory = logger,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(), StartupProgress = progress,
        });
        try
        {
            await model.InitialDisplayReady;
            await store.OlderEntered.Task;
            Assert.False(model.DisplayHistoryHydrated.IsCompleted);
            Assert.Contains(GetBrowser(control).PostedMessages, message => message.Contains("ordinary-4503"));
            progress.CompleteReady(agent);
            Assert.True(progress.Conversation.IsReady);
            Assert.False(progress.Conversation.IsInputGated);
            if (interrupt)
            {
                var input = Assert.IsType<InputQueueViewModel>(progress.Conversation.InputQueue);
                var queue = ((IAgentChat)chat).InputQueues.DefaultQueue;
                var applied = await input.AppendToQueueAsync(queue.Snapshot.QueueId,
                    [new TextContent("interrupt an actual active provider request")]);
                Assert.Equal(AgentInputQueueCommandStatus.Applied, applied.Status);
                await interrupted!.WaitForClaimedAsync(TestContext.Current.CancellationToken);
                Assert.Contains(client!.LastRequestMessages,
                    message => message.Text == "interrupt an actual active provider request");
                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                await chat.InterruptAsync(TestContext.Current.CancellationToken);
                await interrupted.WaitForDisposalStartedAsync(TestContext.Current.CancellationToken);
                var cleanup = interrupted.WaitForDisposalAsync(TestContext.Current.CancellationToken);
                Assert.False(cleanup.IsCompleted);
                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                interrupted.ReleaseDisposal();
                await cleanup;
                await chat.WaitForProviderCleanupAsync(TestContext.Current.CancellationToken);
                Assert.Equal(1, interrupted.DisposalCount);
                var resumed = client.EnqueueStreamingResponse();
                resumed.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant,
                    "foreground accepted before older EOF"));
                resumed.Complete();
            }
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.TurnCompleted += (_, item) =>
            {
                if (item.Role == ChatRole.Assistant) completed.TrySetResult();
            };
            chat.EnqueueUserMessage("foreground accepted before older EOF");
            await completed.Task;
            await model.DrainHistoryAsync();
            Assert.False(model.DisplayHistoryHydrated.IsCompleted);
            Assert.Same(model, GetOutputModel(control));
            Assert.Contains(GetBrowser(control).PostedMessages,
                message => message.Contains("foreground accepted before older EOF"));
        }
        finally
        {
            interrupted?.ReleaseDisposal();
            store.OlderAllowed.TrySetResult();
        }
        await model.DisplayHistoryHydrated;
        Assert.True(model.LogicalHistoryCount >= 4506);
        Assert.Equal(23, store.DisplayReads);
        Assert.Equal(0, store.ToolReads);
        control.DataContext = null;
    }

    [AvaloniaFact]
    public async Task BoundedProductionSource_StructuralEditsSurviveTheHeldOriginalPageAndReachExactOrdinaryEof()
    {
        var store = new GatedDisplayPrefixStore();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "structural-control" },
            NewMessages = Enumerable.Range(0, 4504)
                .Select(index => new ChatMessage(ChatRole.User, "ordinary-" + index)).ToArray(),
        });
        await using var chat = await AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = "structural-control", ConfiguredStore = store,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            AgentDefinition = CreateAgentDefinition(),
        });
        using var progress = new AgentStartupProgress(useBoundedHistory: true);
        progress.Observe(chat);
        var control = new AgentChatOutputControl();
        SetAttached(control);
        control.DataContext = progress;
        await control.BrowserReadyCompleted;
        var model = Assert.IsType<ChatOutputHtmlModel>(GetOutputModel(control));
        try
        {
            await model.InitialDisplayReady;
            await store.OlderEntered.Task;
            var retained = model.HistorySlots[^1].Model;
            chat.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("revised complete first")] });
            chat.History.Insert(1, new() { Role = ChatRole.User, Contents = [new TextContent("inserted complete first")] });
            chat.History.Move(0, 4504);
            chat.History.RemoveAt(1);
            await model.DrainHistoryAsync();
            Assert.False(model.DisplayHistoryHydrated.IsCompleted);
            Assert.Equal(4504, model.LogicalHistoryCount);
            Assert.Same(retained, model.HistorySlots[^2].Model);
            Assert.Contains(GetBrowser(control).PostedMessages, message => message.Contains("revised complete first"));
            store.OlderAllowed.TrySetResult();
            await model.DisplayHistoryHydrated;
            var contents = await model.CaptureCanonicalDisplayHistoryAsync();
            Assert.Equal(new[] { "inserted complete first" }
                .Concat(Enumerable.Range(2, 4502).Select(index => "ordinary-" + index))
                .Append("revised complete first"),
                contents.Select(item => Assert.IsType<TextContent>(Assert.Single(item.Contents)).Text));
            Assert.Same(retained, model.HistorySlots[^2].Model);
            Assert.Equal(0, store.ToolReads);
        }
        finally
        {
            store.OlderAllowed.TrySetResult();
            control.DataContext = null;
        }
    }

    private class GatedDisplayPrefixStore : IAgentPersistenceStore, IAgentDisplayHistoryPrefixStore
    {
        protected readonly InMemoryAgentPersistenceStore inner = new();
        internal TaskCompletionSource OlderEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource OlderAllowed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool HoldRuntimeRestore { get; init; }
        internal TaskCompletionSource RuntimeRestoreEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RuntimeRestoreAllowed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int DisplayReads;
        internal int ToolReads;
        internal bool HoldToolReads { get; init; }
        internal Exception? ToolFailure { get; init; }
        internal Exception? ReleaseFailure;
        internal bool HoldToolReadRetirement { get; init; }
        internal TaskCompletionSource ToolReadCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ToolReadRetirementAllowed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int MaximumConcurrentToolReads;
        private int concurrentToolReads;
        internal int MaximumRequestedMessages;
        internal int MaximumRequestedBytes;
        internal TaskCompletionSource ToolReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ToolReadAllowed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask StoreAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
            => this.inner.StoreAsync(request, cancellationToken);
        public ValueTask<PersistedAgent?> RestoreAsync(RestoreRequest request, CancellationToken cancellationToken = default)
            => this.inner.RestoreAsync(request, cancellationToken);
        public ValueTask<ChatMessage[]> ReadMessagesAsync(ReadMessagesRequest request, CancellationToken cancellationToken = default)
            => this.inner.ReadMessagesAsync(request, cancellationToken);
        public async ValueTask<AgentDisplayRestoreMessage[]> ReadDisplayRestoreAsync(AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default)
        {
            if (this.HoldRuntimeRestore)
            {
                this.RuntimeRestoreEntered.TrySetResult();
                await this.RuntimeRestoreAllowed.Task.WaitAsync(cancellationToken);
            }
            return await this.inner.ReadDisplayRestoreAsync(snapshot, cancellationToken);
        }
        public ValueTask<AgentDisplayHistoryPage> ReadDisplayOccurrencesAsync(AgentDisplayHistorySnapshot snapshot, IReadOnlyList<AgentDisplayHistoryPosition> positions, CancellationToken cancellationToken = default)
            => this.inner.ReadDisplayOccurrencesAsync(snapshot, positions, cancellationToken);
        public ValueTask AddSubAgentLinkAsync(string parentSessionId, string childSessionId, CancellationToken cancellationToken = default)
            => this.inner.AddSubAgentLinkAsync(parentSessionId, childSessionId, cancellationToken);
        public ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(string parentSessionId, CancellationToken cancellationToken = default)
            => this.inner.ReadSubAgentChildIdsAsync(parentSessionId, cancellationToken);
        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(ReadMessagesRequest request, CancellationToken cancellationToken = default)
            => this.inner.OpenDisplayHistoryAsync(request, cancellationToken);
        public async ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
        {
            this.MaximumRequestedMessages = Math.Max(this.MaximumRequestedMessages, request.MaximumMessages);
            this.MaximumRequestedBytes = Math.Max(this.MaximumRequestedBytes, request.MaximumBytes);
            if (Interlocked.Increment(ref this.DisplayReads) == 2)
            {
                this.OlderEntered.TrySetResult();
                await this.OlderAllowed.Task.WaitAsync(cancellationToken);
            }
            return await this.inner.ReadDisplayHistoryAsync(request, cancellationToken);
        }
        public ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request, CancellationToken cancellationToken = default)
            => this.ReadToolAsync(token => this.inner.ReadDisplayToolPayloadAsync(request, token), cancellationToken);

        protected async ValueTask<AIContent> ReadToolAsync(Func<CancellationToken, ValueTask<AIContent>> read, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this.ToolReads);
            var concurrent = Interlocked.Increment(ref this.concurrentToolReads);
            this.MaximumConcurrentToolReads = Math.Max(this.MaximumConcurrentToolReads, concurrent);
            try
            {
                if (this.HoldToolReads)
                {
                    this.ToolReadEntered.TrySetResult();
                    await this.ToolReadAllowed.Task.WaitAsync(cancellationToken);
                }
                if (this.ToolFailure is { } failure) throw failure;
                return await read(cancellationToken);
            }
            finally
            {
                if (this.HoldToolReadRetirement && cancellationToken.IsCancellationRequested)
                {
                    this.ToolReadCancelled.TrySetResult();
                    await this.ToolReadRetirementAllowed.Task;
                }
                Interlocked.Decrement(ref this.concurrentToolReads);
            }
        }
        public async ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default)
        {
            await this.inner.ReleaseDisplayHistoryAsync(snapshot, cancellationToken);
            if (Interlocked.Exchange(ref this.ReleaseFailure, null) is { } failure) throw failure;
        }
    }

    private sealed class CanonicalSearchStore : GatedDisplayPrefixStore, IAgentCanonicalHistoryStore
    {
        private IAgentCanonicalHistoryStore Canonical => this.inner;
        public ValueTask<AgentCanonicalHistoryHead?> ReadCanonicalHeadAsync(string sessionId, CancellationToken cancellationToken = default)
            => this.Canonical.ReadCanonicalHeadAsync(sessionId, cancellationToken);
        public ValueTask<AgentCanonicalHistoryHead> ClaimCanonicalWriterAsync(string sessionId, AgentCanonicalHistoryHead? expected, Guid writerId, CancellationToken cancellationToken = default)
            => this.Canonical.ClaimCanonicalWriterAsync(sessionId, expected, writerId, cancellationToken);
        public ValueTask<AgentCanonicalHistoryHead> CommitCanonicalHistoryAsync(AgentCanonicalHistoryWrite request, CancellationToken cancellationToken = default)
            => this.Canonical.CommitCanonicalHistoryAsync(request, cancellationToken);
        public ValueTask<AgentCanonicalHistoryHead> DiscardTransientCanonicalHistoryAsync(AgentCanonicalHistoryHead head, CancellationToken cancellationToken = default)
            => this.Canonical.DiscardTransientCanonicalHistoryAsync(head, cancellationToken);
        public ValueTask<AgentDisplayHistorySnapshot> OpenCanonicalSnapshotAsync(string sessionId, AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken = default)
            => this.Canonical.OpenCanonicalSnapshotAsync(sessionId, cursor, cancellationToken);
        public ValueTask<AgentDisplayHistoryPage> ReadCanonicalPageAsync(ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
            => this.Canonical.ReadCanonicalPageAsync(request, cancellationToken);
        public ValueTask<AgentCanonicalHistoryChange[]> ReadCanonicalChangesAsync(string sessionId, AgentCanonicalHistoryCursor after, AgentCanonicalHistoryCursor through, int maximumChanges = 64, CancellationToken cancellationToken = default)
            => this.Canonical.ReadCanonicalChangesAsync(sessionId, after, through, maximumChanges, cancellationToken);
        public ValueTask<ChatMessage> ReadCanonicalMessageAsync(string sessionId, Guid streamId, AgentCanonicalHistoryOccurrence occurrence, CancellationToken cancellationToken = default)
            => this.Canonical.ReadCanonicalMessageAsync(sessionId, streamId, occurrence, cancellationToken);
        public ValueTask<AIContent> ReadCanonicalToolAsync(string sessionId, Guid streamId, AgentDisplayToolPayloadReference payload, CancellationToken cancellationToken = default)
            => this.ReadToolAsync(token => this.Canonical.ReadCanonicalToolAsync(sessionId, streamId, payload, token), cancellationToken);
    }

    [AvaloniaFact]
    public async Task StartupReady_PreservesPageScrollLockAndBufferedStatusWithoutReloadingTheModel()
    {
        await using var chat = await AgentFactory.CreateAgentChatAsync(
            new() { AgentDefinition = CreateAgentDefinition() });
        using var progress = new AgentStartupProgress();
        progress.Observe(chat);
        var control = new AgentChatOutputControl();
        SetAttached(control);
        control.DataContext = progress;
        await control.HistoryLoaded;
        var model = Assert.IsType<ChatOutputHtmlModel>(GetOutputModel(control));
        await model.DrainHistoryAsync();
        var browser = GetBrowser(control);
        browser.FireMessage("""{"type":"scrollState","atBottom":false}""");
        control.UpdateStatus(AgentStatusField.Intent, "retained startup intent");
        browser.PostedMessages.Clear();
        using var logger = new ObservableLoggerFactory();
        await using var agent = new AgentViewModel(new AgentViewModelOptions
        {
            AgentChat = chat, DisplayName = "scroll", Description = "", LoggerFactory = logger,
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(), StartupProgress = progress,
        });
        progress.CompleteReady(agent);
        await model.DrainHistoryAsync();
        Assert.Same(model, GetOutputModel(control));
        Assert.False(agent.AutoScrollEnabled);
        Assert.Equal("retained startup intent",
            Assert.IsType<AgentChatStatusLineViewModel>(agent.ConversationDetail.StatusLine).IntentDisplay);
        Assert.DoesNotContain(browser.PostedMessages, message =>
        {
            using var document = JsonDocument.Parse(message);
            return document.RootElement.GetProperty("type").GetString() == "scroll";
        });
        control.DataContext = null;
    }

    [AvaloniaFact]
    public async Task StartupRetirement_HiddenAttachedControl_DoesNotReactivateOnBrowserReady()
    {
        using var progress = new AgentStartupProgress();
        progress.Report("retirement", "owner-decision");
        var control = new AgentChatOutputControl();
        var browser = GetBrowser(control);
        SetAttached(control);
        control.DataContext = progress;
        await control.HistoryLoaded;
        control.IsVisible = false;
        progress.Dispose();
        var messageCount = browser.PostedMessages.Count;
        browser.LoadShell(ReadShellHtml());
        await control.BrowserReadyCompleted;
        Assert.DoesNotContain(browser.PostedMessages.Skip(messageCount),
            message => message.Contains("Waiting for your owner selection", StringComparison.Ordinal));
        progress.Report("late", "owner-decision");
        Assert.Empty(progress.RunningItems);
        control.DataContext = null;
    }

    [AvaloniaFact]
    public async Task AgentChatOutput_ConstructingChat_ShowsAuthorizationActionsBeforeLeasePublication()
    {
        using var progress = new AgentStartupProgress();
        progress.Report("Research assistant", "remote-flight-chat-acquisition");
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new GatedStartupStore(release.Task);
        await using var factory = new AgentChatFactory(store, new AgentServices(),
            TaskScheduler.FromCurrentSynchronizationContext());
        using var attempt = new AgentChatAcquisitionProgress("pending-html", chat =>
        {
            progress.Observe(chat);
            observed.TrySetResult();
        });
        var acquisition = factory.GetOrCreateAsync(new AgentSessionId("pending-html"), CreateAgentDefinition());
        await observed.Task;
        try
        {
            var control = new AgentChatOutputControl();
            var browser = GetBrowser(control);
            SetAttached(control);
            control.DataContext = progress;
            await control.HistoryLoaded;
            Assert.False(acquisition.IsCompleted);
            Assert.Empty(factory.RunningSessions);
            Assert.Contains(browser.PostedMessages, message =>
                message.Contains("Loading session and history", StringComparison.Ordinal)
                && message.Contains("Research assistant", StringComparison.Ordinal));
            await using var authorization = await AgentChatAcquisitionProgress.WaitingForAuthorizationAsync(
                "Example MCP", _ => Task.CompletedTask);
            await GetOutputModel(control)!.DrainHistoryAsync();
            Assert.Contains(browser.PostedMessages, message =>
                message.Contains("Example MCP", StringComparison.Ordinal)
                && message.Contains("Open sign-in", StringComparison.Ordinal)
                && message.Contains("Cancel startup", StringComparison.Ordinal)
                && message.Contains("phantom-startup:", StringComparison.Ordinal));
            control.DataContext = null;
        }
        finally { release.TrySetResult(); }
        await using var lease = await acquisition;
        Assert.Single(factory.RunningSessions);
    }

    private sealed class GatedStartupStore(Task release) : IAgentPersistenceStore
    {
        private readonly InMemoryAgentPersistenceStore inner = new();
        public ValueTask StoreAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
            => this.inner.StoreAsync(request, cancellationToken);
        public async ValueTask<PersistedAgent?> RestoreAsync(RestoreRequest request, CancellationToken cancellationToken = default)
        {
            await release.WaitAsync(cancellationToken);
            return await this.inner.RestoreAsync(request, cancellationToken);
        }
        public ValueTask<ChatMessage[]> ReadMessagesAsync(ReadMessagesRequest request, CancellationToken cancellationToken = default)
            => this.inner.ReadMessagesAsync(request, cancellationToken);
        public ValueTask AddSubAgentLinkAsync(string parentSessionId, string childSessionId, CancellationToken cancellationToken = default)
            => this.inner.AddSubAgentLinkAsync(parentSessionId, childSessionId, cancellationToken);
        public ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(string parentSessionId, CancellationToken cancellationToken = default)
            => this.inner.ReadSubAgentChildIdsAsync(parentSessionId, cancellationToken);
    }

    [AvaloniaFact]
    public async Task AgentChatOutput_StartupBeforeAcquisition_RendersNamedOrdinaryHtml()
    {
        var progress = new AgentStartupProgress();
        progress.Report("Research assistant", "owner-decision");
        var control = new AgentChatOutputControl();
        var browser = GetBrowser(control);
        SetAttached(control);
        control.DataContext = progress;
        await control.HistoryLoaded;

        Assert.Contains(browser.PostedMessages, message => message.Contains("Waiting for your owner selection", StringComparison.Ordinal));
        Assert.Contains(browser.PostedMessages, message => message.Contains("Research assistant", StringComparison.Ordinal));
        progress.Report("Research assistant", "remote-flight-chat-acquisition");
        await GetOutputModel(control)!.DrainHistoryAsync();
        Assert.Contains(browser.PostedMessages, message => message.Contains("Loading session and history", StringComparison.Ordinal));
    }

    [Fact]
    public void ChatOutputShellHtml_ContainsAnchorClickInterceptor()
    {
        // Verify the JS click handler that intercepts <a> clicks is present in the HTML shell.
        var html = ReadShellHtml();

        Assert.Contains("closest(\"a[href]\")", html, StringComparison.Ordinal);
        Assert.Contains("postToHost({ type: \"openUrl\", url: href, assistantRunId:", html, StringComparison.Ordinal);
        Assert.Contains("e.preventDefault()", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputShellHtml_DetailsGutterComponent_IsRemoved()
    {
        // #1038: the "..." raw-details gutter button and its modal must be removed entirely.
        var html = ReadShellHtml();

        Assert.DoesNotContain("DetailsGutter", html, StringComparison.Ordinal);
        Assert.DoesNotContain("details-gutter-btn", html, StringComparison.Ordinal);
        Assert.DoesNotContain("raw-details-dialog", html, StringComparison.Ordinal);
        Assert.DoesNotContain("raw-details-content", html, StringComparison.Ordinal);
        Assert.DoesNotContain("raw-details-close", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputShellHtml_CopyAndInspectAffordances_AreRetainedInFlow()
    {
        // #1038 regression guard: removing "..." must not remove the copy or inspect gutters.
        var html = ReadShellHtml();

        Assert.Contains("CopyGutter.init(document);", html, StringComparison.Ordinal);
        Assert.Contains("InspectGutter.init(document);", html, StringComparison.Ordinal);
        Assert.Contains("UsageInspectGutter.init(document);", html, StringComparison.Ordinal);
        Assert.Contains("inspect-gutter-btn", html, StringComparison.Ordinal);
        Assert.Contains("usage-gutter-btn", html, StringComparison.Ordinal);
        Assert.Contains("chat-affordance-btn", html, StringComparison.Ordinal);
        Assert.DoesNotContain("right: -3.6em", html, StringComparison.Ordinal);
        Assert.DoesNotContain("left: -2.2em", html, StringComparison.Ordinal);
        Assert.Contains("data-details-target", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputShellHtml_UsageInspectAffordance_AttachesHashToHeaderMeta()
    {
        var html = ReadShellHtml();

        Assert.Contains("InlineToolSegmentGutter.rememberButton(message, \"usage-gutter-btn\", button);", html, StringComparison.Ordinal);
        Assert.Contains("host.appendChild(button);", html, StringComparison.Ordinal);
        Assert.Contains("directChild(message, \"chat-header\")", html, StringComparison.Ordinal);
        Assert.Contains("meta: directChild(header, \"chat-meta\")", html, StringComparison.Ordinal);
        Assert.Contains(".chat-content.chat-usage", html, StringComparison.Ordinal);
        Assert.DoesNotContain(".chat-usage-marker { display: none; }", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutput_SuppressedAssistantHeaderWithInspectTargets_RemainsHiddenAndActionsUsable()
    {
        var html = ReadShellHtml();
        Assert.DoesNotContain("header.hidden = false", html, StringComparison.Ordinal);
        Assert.Contains("value.header?.hidden ? origins.get(value.contents)?.localHost || value.contents : value.meta", html, StringComparison.Ordinal);
        Assert.Contains("var host = InlineToolSegmentGutter.defaultHost(message);", html, StringComparison.Ordinal);
        Assert.Contains("directChild(message, \"chat-contents\")", html, StringComparison.Ordinal);
        Assert.Contains("postToHost({", html, StringComparison.Ordinal);
        Assert.Contains("type: \"inspect\"", html, StringComparison.Ordinal);
        Assert.Contains("CopyGutter.init(document)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutput_ActiveToolsWithReducedMotion_ShowsStaticStatusWithoutAnimation()
    {
        var html = ReadShellHtml();
        Assert.Contains("prefers-reduced-motion: reduce", html, StringComparison.Ordinal);
        Assert.Contains(".tool-invocation-dot { opacity: 1 !important; }", html, StringComparison.Ordinal);
        Assert.DoesNotContain("animation: tool-active-pulse", html, StringComparison.Ordinal);
        Assert.Contains("document.hidden || media.matches || !slots.size", html, StringComparison.Ordinal);
        Assert.Contains("document.documentElement.dataset.activityFrame = phase", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputShellHtml_UsageInspectAffordance_DeduplicatesPerMessage()
    {
        var html = ReadShellHtml();

        Assert.Contains("var leader = state.run && ToolRunIndex.leader(state.run);", html, StringComparison.Ordinal);
        Assert.Contains("var host = leader && leader.previousElementSibling;", html, StringComparison.Ordinal);
        Assert.Contains("var button = buttons.get(id), target = targets.get(id);", html, StringComparison.Ordinal);
        Assert.Contains("if (button) { return; }", html, StringComparison.Ordinal);
        Assert.Contains("buttons.delete(id); button.remove();", html, StringComparison.Ordinal);
        Assert.Contains("button.parentElement !== host) { host.appendChild(button); }", html, StringComparison.Ordinal);
        Assert.DoesNotContain("document.querySelectorAll(\".\" + buttonClass", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputShellHtml_DetailsGutterInit_IsNotInvoked()
    {
        // #1038: the bootstrap must no longer call DetailsGutter.init.
        var html = ReadShellHtml();

        Assert.DoesNotContain("DetailsGutter.init", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputShellHtml_VirtualResultReplacement_PreservesTargetAndDescendantExpansion()
    {
        var html = ReadShellHtml();
        var capture = html.IndexOf("if (target.matches(\"details[id]\"))", StringComparison.Ordinal);
        var target = html.IndexOf("openDetails.set(target.id, target.open);", capture, StringComparison.Ordinal);
        var descendants = html.IndexOf("target.querySelectorAll(\"details[id]\")", target, StringComparison.Ordinal);
        var replace = html.IndexOf("target.outerHTML = command.content;", descendants, StringComparison.Ordinal);
        var restore = html.IndexOf("details.open = open;", replace, StringComparison.Ordinal);
        Assert.True(capture >= 0 && target > capture && descendants > target && replace > descendants && restore > replace);
    }

    [Fact]
    public void ChatOutputShellHtml_CommandFailed_EchoesMutationGeneration()
    {
        var html = ReadShellHtml();

        Assert.Contains("type: \"commandFailed\"", html, StringComparison.Ordinal);
        Assert.Contains("generation: command.generation", html, StringComparison.Ordinal);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public void AgentChatOutputControl_OpenUrlMessage_RaisesUrlNavigationRequested()
    {
        // Verify that when the browser posts an "openUrl" JSON message, the control
        // raises UrlNavigationRequested with the correct URL.
        var control = new AgentChatOutputControl();

        // The ControllableBrowserFactory is swapped for HeadlessControllableBrowser in tests.
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        string? receivedUrl = null;
        control.UrlNavigationRequested += (_, url) => receivedUrl = url;

        browser.FireMessage("""{"type":"openUrl","url":"https://example.com"}""");

        Assert.Equal("https://example.com", receivedUrl);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public void AgentChatOutputControl_OpenUrlMessage_WithEmptyUrl_DoesNotRaiseEvent()
    {
        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var raised = false;
        control.UrlNavigationRequested += (_, _) => raised = true;

        browser.FireMessage("""{"type":"openUrl","url":""}""");

        Assert.False(raised);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AgentChatOutputControl_OpenUrlMessage_WithNullOpenUrlHandler_DoesNotThrow()
    {
        // Verify that when an openUrl message is received and the subscribed ViewModel
        // has a null OpenUrlHandler, no exception is thrown and no side-effect occurs.
        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default)
        {
            OpenUrlHandler = null,
        };

        control.DataContext = viewModel;

        string? receivedUrl = null;
        control.UrlNavigationRequested += (_, url) => receivedUrl = url;

        browser.FireMessage("""{"type":"openUrl","url":"https://example.com"}""");

        Assert.Equal("https://example.com", receivedUrl);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public void AgentChatOutputControl_OpenUrlMessage_WithNoViewModel_DoesNotThrow()
    {
        // Verify that when an openUrl message is received and no ViewModel is subscribed
        // (subscribedViewModel is null), no exception is thrown.
        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        string? receivedUrl = null;
        control.UrlNavigationRequested += (_, url) => receivedUrl = url;

        browser.FireMessage("""{"type":"openUrl","url":"https://example.com"}""");

        Assert.Equal("https://example.com", receivedUrl);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public void AgentChatOutputControl_UnknownMessageType_DoesNotThrow()
    {
        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        // Should be silently ignored.
        browser.FireMessage("""{"type":"unknownType","data":"anything"}""");
    }

    [AvaloniaFact(Timeout = 15_000)]
    public void ActualThemeVariantChanged_PostsThemeCommandToBrowser()
    {
        // Verify that when the actual theme variant changes, the control re-posts a "theme"
        // command so the live browser page adopts the new colour scheme.
        var control = new AgentChatOutputControl();

        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        browser.PostedMessages.Clear();

        // ActualThemeVariantChanged is a standard field-backed event on StyledElement.
        // Raise it via reflection to simulate a runtime theme switch.
        var eventField = typeof(Avalonia.StyledElement)
            .GetField("ActualThemeVariantChanged", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(eventField);
        var handler = (EventHandler?)eventField!.GetValue(control);
        handler?.Invoke(control, EventArgs.Empty);

        Assert.True(
            browser.PostedMessages.Any(msg =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(msg);
                    return doc.RootElement.TryGetProperty("type", out var t)
                        && t.GetString() == "theme";
                }
                catch (JsonException) { return false; }
            }),
            "Expected a 'theme' command to be posted after the theme variant changed.");
    }

    [Fact]
    public void HeadlessControllableBrowser_HtmlShellSet_RaisesReadySynchronously()
    {
        var browser = new HeadlessControllableBrowser();
        var readyCount = 0;
        browser.Ready += (_, _) => readyCount++;

        browser.HtmlShell = "<html></html>";

        Assert.Equal(1, readyCount);
    }

    [Fact]
    public void HeadlessControllableBrowser_HtmlShellSetToNull_DoesNotRaiseReady()
    {
        var browser = new HeadlessControllableBrowser();
        var readyCount = 0;
        browser.Ready += (_, _) => readyCount++;

        browser.HtmlShell = null;

        Assert.Equal(0, readyCount);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public void AgentChatOutputControl_OnBrowserReady_PostsThemeCommand()
    {
        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        browser.PostedMessages.Clear();
        browser.FireReady();

        Assert.True(
            browser.PostedMessages.Any(msg =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(msg);
                    return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "theme";
                }
                catch (JsonException) { return false; }
            }),
            "Expected a 'theme' command to be posted when the browser reports ready.");
    }

    [AvaloniaFact(Timeout = 15_000)]
    public void AgentChatOutputControl_SpuriousReload_PostsThemeCommandAgain()
    {
        // Verify that a spontaneous reload (Ready firing without HtmlShell being reassigned)
        // causes the control to re-post the theme command so the browser page is correctly
        // themed after the reload.
        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        browser.FireReady();
        browser.PostedMessages.Clear();

        // Simulate a spontaneous WebView reload.
        browser.FireReady();

        Assert.True(
            browser.PostedMessages.Any(msg =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(msg);
                    return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "theme";
                }
                catch (JsonException) { return false; }
            }),
            "Expected a 'theme' command to be re-posted after a spontaneous browser reload.");
    }

    [Fact]
    public void ThemeVariableResourceKeys_ContainsCopyBtnColor()
    {
        var keys = GetThemeVariableResourceKeys();
        Assert.True(keys.ContainsKey("--copy-btn-color"), "ThemeVariableResourceKeys must contain '--copy-btn-color'.");
    }

    [Fact]
    public void ThemeVariableResourceKeys_ContainsCopyBtnHoverColor()
    {
        var keys = GetThemeVariableResourceKeys();
        Assert.True(keys.ContainsKey("--copy-btn-hover-color"), "ThemeVariableResourceKeys must contain '--copy-btn-hover-color'.");
    }

    [Fact]
    public void ThemeVariableResourceKeys_ContainsCopyBtnConfirmedColor()
    {
        var keys = GetThemeVariableResourceKeys();
        Assert.True(keys.ContainsKey("--copy-btn-confirmed-color"), "ThemeVariableResourceKeys must contain '--copy-btn-confirmed-color'.");
    }

    [Fact]
    public void ThemeVariableResourceKeys_ChatBackground_MapsToThemeSurfaceChatBackground()
    {
        var keys = GetThemeVariableResourceKeys();

        Assert.Equal("Theme.Surface.Chat.Background", keys["--chat-background"]);
    }

    [Fact]
    public void ChatOutputShellHtml_DarkMode_ChatBackgroundIsTerminalBackground()
    {
        var html = ReadShellHtml();

        Assert.Contains("--terminal-background:   #000000;", html, StringComparison.Ordinal);
        Assert.Contains("--chat-background:          var(--terminal-background);", html, StringComparison.Ordinal);
    }

    [Fact]
    public void InjectThemeIntoHtml_EmptyVariables_InjectsEmptyStyleBeforeHeadClose()
    {
        var html = "<html><head><title>x</title></head><body></body></html>";
        var result = AgentChatOutputControl.InjectThemeIntoHtml(html, new Dictionary<string, string>());

        Assert.Contains("<style>:root{}</style></head>", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InjectThemeIntoHtml_WithVariables_InjectsVariablesIntoStyle()
    {
        var html = "<html><head><title>x</title></head><body></body></html>";
        var variables = new Dictionary<string, string> { ["--chat-background"] = "#123456" };
        var result = AgentChatOutputControl.InjectThemeIntoHtml(html, variables);

        Assert.Contains("--chat-background:#123456;", result, StringComparison.Ordinal);
        Assert.Contains("<style>:root{", result, StringComparison.Ordinal);
        Assert.Contains("}</style></head>", result, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AttachOutputModel_HtmlShellAlreadyContainsInjectedThemeStyle()
    {
        // Verify that HtmlShell is set with the theme <style> block baked in before Ready fires
        // (i.e., before any PostMessageToJavaScript call).
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        // Set isAttached = true so AttachOutputModel proceeds past its guard.
        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        // Setting DataContext triggers OnPropertyChanged → AttachOutputModel.
        control.DataContext = viewModel;

        // HtmlShell must contain the injected <style>:root{ block.
        Assert.NotNull(browser.HtmlShell);
        Assert.Contains("<style>:root{", browser.HtmlShell, StringComparison.Ordinal);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task OnBrowserReady_AfterHtmlShellSet_StillPostsThemeCommand()
    {
        // Even after the theme is baked into HtmlShell, OnBrowserReady must still post
        // a "theme" command so live theme-switching works while the page is running.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        // Trigger AttachOutputModel with a real DataContext.
        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);
        control.DataContext = viewModel;

        // Clear messages from the initial Ready, then fire Ready again (live theme-switch scenario).
        browser.PostedMessages.Clear();
        browser.FireReady();

        Assert.True(
            browser.PostedMessages.Any(msg =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(msg);
                    return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "theme";
                }
                catch (JsonException) { return false; }
            }),
            "Expected a 'theme' command to be posted by OnBrowserReady for live theme switching.");
    }

    [Fact]
    public void ChatOutputShellHtml_ConfirmedColor_UsesVariable()
    {
        var html = ReadShellHtml();
        // The .copy-gutter-btn.confirmed rule must use the CSS variable, not a hardcoded color.
        Assert.DoesNotContain(".confirmed {\r\n      color: #4ec9b0;", html, StringComparison.Ordinal);
        Assert.DoesNotContain(".confirmed {\n      color: #4ec9b0;", html, StringComparison.Ordinal);
        Assert.Contains("var(--copy-btn-confirmed-color)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void HeadlessControllableBrowser_BeginEndBatch_RecordsBatch()
    {
        // BeginBatch / EndBatch increments BatchCount and messages still appear in PostedMessages.
        var browser = new HeadlessControllableBrowser();

        browser.BeginBatch();
        browser.PostMessageToJavaScript("msg1");
        browser.PostMessageToJavaScript("msg2");
        browser.EndBatch();

        Assert.Equal(1, browser.BatchCount);
        Assert.Equal(2, browser.PostedMessages.Count);
        Assert.Contains("msg1", browser.PostedMessages);
        Assert.Contains("msg2", browser.PostedMessages);
    }

    [Fact]
    public void HeadlessControllableBrowser_EndBatchWithoutBeginBatch_IsNoOp()
    {
        var browser = new HeadlessControllableBrowser();

        browser.EndBatch();

        Assert.Equal(0, browser.BatchCount);
    }

    [Fact]
    public void HeadlessControllableBrowser_NestedBeginBatch_IsNoOp()
    {
        // A second BeginBatch while one is active is a no-op; EndBatch still closes the first.
        var browser = new HeadlessControllableBrowser();

        browser.BeginBatch();
        browser.BeginBatch();
        browser.EndBatch();

        Assert.Equal(1, browser.BatchCount);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AgentChatOutputControl_InitialHistoryWithMessages_UsesOneBatch()
    {
        // Verify that when OnBrowserReady fires with existing history, the entire initial
        // population is dispatched through a single BeginBatch/EndBatch pair, reducing
        // N IPC calls to 1.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("hello")] });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("hi")] });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("how are you?")] });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        // Setting DataContext triggers AttachOutputModel → HtmlShell → Ready → OnBrowserReady.
        control.DataContext = viewModel;
        await control.HistoryLoaded;

        // The initial population: 1 batch from OnBrowserReady (running items) + 1 batch from history chunk.
        Assert.Equal(2, browser.BatchCount);

        // Messages must still have been delivered (the batch was not empty).
        Assert.True(
            browser.PostedMessages.Any(msg =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(msg);
                    return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "update";
                }
                catch (JsonException) { return false; }
            }),
            "Expected at least one 'update' command for the initial history items.");
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AgentChatOutputControl_IncrementalMessageAfterInitial_UsesOneBoundedBatch()
    {
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("hello")] });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;
        await control.HistoryLoaded;
        Assert.Equal(2, browser.BatchCount);

        browser.PostedMessages.Clear();
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("reply")] });
        await GetOutputModel(control)!.DrainHistoryAsync();

        Assert.Equal(3, browser.BatchCount);
        Assert.True(browser.PostedMessages.Count > 0, "Expected incremental update messages.");
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task OnBrowserReady_ScrollsToBottom_AfterInitialContentLoad()
    {
        // Arrange: attach a view model with existing history, then trigger OnBrowserReady.
        // Assert: a "scroll" command is posted after the batch.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("hello")] });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("hi")] });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;
        await control.HistoryLoaded;

        // The scroll is posted by the model after the first history chunk, not synchronously.
        Assert.True(
            browser.PostedMessages.Any(msg =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(msg);
                    return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "scroll";
                }
                catch (JsonException) { return false; }
            }),
            "Expected a 'scroll' command to be posted after the initial content load.");
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task OnBrowserReady_WhenHistoryPopulatedAfterBrowserReady_RendersPersistedMessages()
    {
        // Startup diagnostics render immediately while the live model reconciles later history.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        // Simulate a session whose history is still loading when the browser becomes ready.
        var historyPopulated = new TaskCompletionSource();
        viewModel.SetHistoryPopulatedForTest(historyPopulated.Task);
        chat.CreateRunningItem(new AgentChatHistoryItem
        {
            Role = AgentChatHistoryItem.DiagnosticChatRole,
            Contents = [new TextContent("Waiting for your authorization: GitHub")],
        });

        var control = new AgentChatOutputControl();
        var browser = GetBrowser(control);
        SetAttached(control);

        // Fire the ready path before history is available.
        control.DataContext = viewModel;
        await GetOutputModel(control)!.DrainHistoryAsync();

        Assert.Contains(browser.PostedMessages, message => message.Contains("Waiting for your authorization", StringComparison.Ordinal));
        Assert.False(control.HistoryLoaded.IsCompleted);

        // History becomes available, then persistence signals completion.
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("one")] });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("two")] });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("three")] });
        historyPopulated.SetResult();

        await control.HistoryLoaded;

        // The persisted messages are now rendered.
        Assert.True(CountUpdateCommands(browser) > 0, "Expected persisted history to be rendered after HistoryPopulated completed.");
        Assert.Single(browser.PostedMessages, message => message.Contains("one", StringComparison.Ordinal)
            && message.Contains("chat-text", StringComparison.Ordinal));
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task OnBrowserReady_WhenHistoryAlreadyPopulated_RendersHistoryImmediately()
    {
        // #1009 regression guard: when history is already loaded, the deferred-await path must not
        // regress the common case — the initial render still happens.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("hello")] });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("hi")] });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browser = GetBrowser(control);
        SetAttached(control);

        control.DataContext = viewModel;
        await control.HistoryLoaded;

        Assert.True(CountUpdateCommands(browser) > 0, "Expected already-loaded history to be rendered immediately.");
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task OnBrowserReady_HistoryLoadedTask_DoesNotCompleteBeforeHistoryPopulated()
    {
        // #1009: HistoryLoaded must not complete until history has actually been populated and
        // rendered — it tracks the full ready → populated → rendered pipeline.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var historyPopulated = new TaskCompletionSource();
        viewModel.SetHistoryPopulatedForTest(historyPopulated.Task);

        var control = new AgentChatOutputControl();
        _ = GetBrowser(control);
        SetAttached(control);

        control.DataContext = viewModel;

        Assert.False(control.HistoryLoaded.IsCompleted);

        historyPopulated.SetResult();
        await control.HistoryLoaded;

        Assert.True(control.HistoryLoaded.IsCompleted);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AgentChatOutputControl_F5Reload_WhileRunningItemExists_DoesNotDuplicateRows()
    {
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        var runningItem = new AgentChatRunningItem();
        runningItem.Items.Add(new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("partial")],
        });
        chat.RunningItems.Add(runningItem);
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);
        var control = new AgentChatOutputControl();
        var browser = GetBrowser(control);
        SetAttached(control);

        control.DataContext = viewModel;
        await control.HistoryLoaded;
        browser.FireReady();
        await control.HistoryLoaded;
        browser.PostedMessages.Clear();
        browser.FireReady();
        await control.HistoryLoaded;

        var generation = GetActiveOutputGeneration(control);
        Assert.Single(
            browser.PostedMessages,
            message => IsCommand(message, "update", generation, contentFragment: "chat-running-item"));

        browser.PostedMessages.Clear();
        runningItem.Items[0] = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("complete text")],
        };
        await GetOutputModel(control)!.DrainHistoryAsync();

        Assert.Single(
            browser.PostedMessages,
            message => IsCommand(message, "update", generation, contentFragment: "complete text"));
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AgentChatOutputControl_OverlappingOnBrowserReadyCalls_UsesLatestGenerationOnly()
    {
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        var runningItem = new AgentChatRunningItem();
        runningItem.Items.Add(new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("streaming")],
        });
        chat.RunningItems.Add(runningItem);
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);
        var historyPopulated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.SetHistoryPopulatedForTest(historyPopulated.Task);
        var control = new AgentChatOutputControl();
        var browser = GetBrowser(control);
        SetAttached(control);

        control.DataContext = viewModel;
        var firstGeneration = GetActiveOutputGeneration(control);
        browser.PostedMessages.Clear();
        browser.FireReady();
        var latestGeneration = GetActiveOutputGeneration(control);
        Assert.NotEqual(firstGeneration, latestGeneration);

        historyPopulated.SetResult();
        await control.HistoryLoaded;

        Assert.Equal(latestGeneration, GetOutputModel(control)?.GenerationId);
        Assert.Single(
            browser.PostedMessages,
            message => IsCommand(message, "update", latestGeneration, contentFragment: "chat-running-item"));
        Assert.DoesNotContain(browser.PostedMessages, message =>
            IsCommand(message, "update", firstGeneration));
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AgentChatOutputControl_ConstructedReadyCandidateLosesBeforePublication_DisposesAllRunningTargets()
    {
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        var firstRunningItem = new AgentChatRunningItem();
        firstRunningItem.Items.Add(new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("first streaming")],
        });
        var secondRunningItem = new AgentChatRunningItem();
        secondRunningItem.Items.Add(new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("second streaming")],
        });
        chat.RunningItems.Add(firstRunningItem);
        chat.RunningItems.Add(secondRunningItem);
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);
        var control = new AgentChatOutputControl();
        var browser = GetBrowser(control);
        SetAttached(control);
        ChatOutputHtmlModel? losingCandidate = null;
        RunningChatItemHtmlModel[]? losingTargets = null;
        control.OutputModelCandidateCreated += candidate =>
        {
            if (losingCandidate is not null)
            {
                return;
            }

            losingCandidate = candidate;
            losingTargets = candidate.RunningModels.ToArray();
            browser.FireReady();
        };

        control.DataContext = viewModel;
        await control.HistoryLoaded;

        var currentModel = Assert.IsType<ChatOutputHtmlModel>(GetOutputModel(control));
        Assert.NotSame(losingCandidate, currentModel);
        await Assert.IsType<ChatOutputHtmlModel>(losingCandidate).HistoryProjectionSettled;
        var disposedTargets = Assert.IsType<RunningChatItemHtmlModel[]>(losingTargets);
        Assert.Empty(Assert.IsType<ChatOutputHtmlModel>(losingCandidate).RunningModels);
        Assert.All(disposedTargets, target =>
        {
            Assert.Null(target.Source);
            Assert.False(target.IsInserted);
        });

        browser.PostedMessages.Clear();
        foreach (var target in disposedTargets)
        {
            target.Update(firstRunningItem);
            target.Refresh();
            target.ReInsert(ChatOutputHtmlRenderer.RunningContainerId);
        }
        Assert.Empty(browser.PostedMessages);

        firstRunningItem.Items[0] = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("current generation only")],
        };
        await currentModel.DrainHistoryAsync();
        var currentGeneration = GetActiveOutputGeneration(control);
        Assert.Single(
            browser.PostedMessages,
            message => IsCommand(message, "update", currentGeneration, contentFragment: "current generation only"));
        Assert.DoesNotContain(
            browser.PostedMessages,
            message => IsCommand(message, "update", losingCandidate.GenerationId));
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AgentChatOutputControl_CommandFailedFromSupersededGeneration_IsIgnored()
    {
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        var runningItem = new AgentChatRunningItem();
        runningItem.Items.Add(new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("streaming")],
        });
        chat.RunningItems.Add(runningItem);
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);
        var control = new AgentChatOutputControl();
        var browser = GetBrowser(control);
        SetAttached(control);

        control.DataContext = viewModel;
        await control.HistoryLoaded;
        var staleGeneration = GetActiveOutputGeneration(control);
        browser.FireReady();
        await control.HistoryLoaded;
        var activeGeneration = GetActiveOutputGeneration(control);
        var activeRunningId = ViewModels.DocumentModels.ChatOutputHtmlRenderer.RunningItemId(activeGeneration, 0);
        var activeModel = Assert.IsType<ChatOutputHtmlModel>(GetOutputModel(control));
        var activeRunningModel = Assert.Single(activeModel.RunningModels);
        browser.PostedMessages.Clear();

        browser.FireMessage(JsonSerializer.Serialize(new
        {
            type = "commandFailed",
            path = activeRunningId,
        }));
        Assert.Same(activeModel, GetOutputModel(control));
        Assert.Same(activeRunningModel, Assert.Single(activeModel.RunningModels));
        Assert.True(activeRunningModel.IsInserted);
        Assert.Empty(browser.PostedMessages);

        browser.FireMessage(JsonSerializer.Serialize(new
        {
            type = "commandFailed",
            path = activeRunningId,
            generation = staleGeneration,
        }));
        Assert.Empty(browser.PostedMessages);

        browser.FireMessage(JsonSerializer.Serialize(new
        {
            type = "commandFailed",
            path = activeRunningId,
            generation = activeGeneration,
        }));
        await activeModel.DrainHistoryAsync();
        Assert.Contains(browser.PostedMessages, message =>
            IsCommand(message, "update", activeGeneration, contentFragment: "chat-running-item"));
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AgentChatOutputControl_ReadySupersededByRebind_DoesNotPublishDetachedGeneration()
    {
        var firstChat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        var staleRunningItem = new AgentChatRunningItem();
        staleRunningItem.Items.Add(new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("stale")],
        });
        firstChat.RunningItems.Add(staleRunningItem);
        var secondChat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        secondChat.History.Add(new AgentChatHistoryItem
        {
            Role = ChatRole.User,
            Contents = [new TextContent("current")],
        });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var firstViewModel = new AgentViewModel(firstChat, "first", "", loggerFactory, TaskScheduler.Default);
        await using var secondViewModel = new AgentViewModel(secondChat, "second", "", loggerFactory, TaskScheduler.Default);
        var firstHistoryPopulated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        firstViewModel.SetHistoryPopulatedForTest(firstHistoryPopulated.Task);
        var control = new AgentChatOutputControl();
        var browser = GetBrowser(control);
        SetAttached(control);

        control.DataContext = firstViewModel;
        var staleGeneration = GetActiveOutputGeneration(control);
        var staleReadyCompleted = control.BrowserReadyCompleted;
        Assert.False(staleReadyCompleted.IsCompleted);
        control.DataContext = secondViewModel;
        await control.HistoryLoaded;
        var currentModel = Assert.IsType<ChatOutputHtmlModel>(GetOutputModel(control));
        var currentGeneration = GetActiveOutputGeneration(control);
        Assert.NotEqual(staleGeneration, currentGeneration);

        firstHistoryPopulated.SetResult();
        await staleReadyCompleted;
        Assert.Same(currentModel, GetOutputModel(control));
        Assert.Equal(currentGeneration, GetActiveOutputGeneration(control));

        browser.PostedMessages.Clear();
        staleRunningItem.Items[0] = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("stale late update")],
        };
        Assert.Empty(browser.PostedMessages);
    }

    private static HeadlessControllableBrowser GetBrowser(AgentChatOutputControl control)
    {
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        return Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));
    }

    private static void SetAttached(AgentChatOutputControl control)
    {
        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);
    }

    private static int CountUpdateCommands(HeadlessControllableBrowser browser)
        => browser.PostedMessages.Count(msg =>
        {
            try
            {
                using var doc = JsonDocument.Parse(msg);
                return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "update";
            }
            catch (JsonException)
            {
                return false;
            }
        });

    private static string GetActiveOutputGeneration(AgentChatOutputControl control)
    {
        var field = typeof(AgentChatOutputControl)
            .GetField("activeOutputGeneration", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<string>(field!.GetValue(control));
    }

    private static bool IsCommand(
        string message,
        string type,
        string generation,
        string? contentFragment = null)
    {
        try
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            return root.TryGetProperty("type", out var typeProperty)
                && typeProperty.GetString() == type
                && root.TryGetProperty("generation", out var generationProperty)
                && generationProperty.GetString() == generation
                && (contentFragment is null
                    || (root.TryGetProperty("content", out var contentProperty)
                        && (contentProperty.GetString() ?? string.Empty).Contains(contentFragment, StringComparison.Ordinal)));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task OnBrowserReady_SetsAutoScrollEnabled_AfterInitialContentLoad()
    {
        // Arrange: attach a view model with AutoScrollEnabled = false, then trigger OnBrowserReady.
        // Assert: AutoScrollEnabled is true afterwards.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);
        viewModel.AutoScrollEnabled = false;

        var control = new AgentChatOutputControl();
        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;

        Assert.True(viewModel.AutoScrollEnabled, "AutoScrollEnabled must be true after OnBrowserReady.");
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task OnBrowserReady_DoesNotDoubleScroll_WhenSettingAutoScrollEnabled()
    {
        // Arrange: attach a view model with history so Phase B delivers a scroll.
        // Assert: exactly one "scroll" command is posted — the suppressScrollOnEnable guard
        // prevents the PropertyChanged side-effect from emitting a second scroll, and
        // the suppressSinkScroll flag prevents any spurious scroll during Phase A.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("hello")] });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;
        await control.HistoryLoaded;

        var scrollCount = browser.PostedMessages.Count(msg =>
        {
            try
            {
                using var doc = JsonDocument.Parse(msg);
                return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "scroll";
            }
            catch (JsonException) { return false; }
        });

        Assert.Equal(1, scrollCount);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task OnBrowserReady_ScrollIsPostedAfterAllBatchMessages()
    {
        // Verify that the "scroll" command appears in PostedMessages AFTER all "update" messages.
        // This ensures the scroll is sent in a separate IPC round-trip after EndBatch, so the
        // browser has already rendered the content before scrolling.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("hello")] });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("hi")] });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;
        await control.HistoryLoaded;

        var messages = browser.PostedMessages;
        var lastUpdateIndex = -1;
        var scrollIndex = -1;
        for (var i = 0; i < messages.Count; i++)
        {
            try
            {
                using var doc = JsonDocument.Parse(messages[i]);
                if (doc.RootElement.TryGetProperty("type", out var t))
                {
                    var type = t.GetString();
                    if (type == "update") lastUpdateIndex = i;
                    if (type == "scroll") scrollIndex = i;
                }
            }
            catch (JsonException) { }
        }

        Assert.True(lastUpdateIndex >= 0, "Expected at least one 'update' command.");
        Assert.True(scrollIndex >= 0, "Expected a 'scroll' command.");
        Assert.True(
            scrollIndex > lastUpdateIndex,
            $"Expected scroll (index {scrollIndex}) to appear after all update messages (last update index {lastUpdateIndex}).");
    }

    [AvaloniaFact]
    public void RendererScrollToBottom_PostsPassiveFollowRequest()
    {
        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField.GetValue(control));

        control.ScrollToBottom();

        Assert.Contains(ChatOutputBrowserCommands.ScrollAutomatically(), browser.PostedMessages);
    }

    [Trait("Category", "SlowLayout")]
    [AvaloniaFact(Timeout = 15_000)]
    public async Task AutoScrollEnabled_SetToTrue_PostsScrollCommandToBrowser()
    {
        // Arrange: attach a view model, then disable auto-scroll and clear messages so we
        // can isolate the re-enable action.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;

        viewModel.AutoScrollEnabled = false;
        browser.PostedMessages.Clear();

        // Act: re-enable auto-scroll — OnViewModelPropertyChanged must post a scroll command.
        viewModel.AutoScrollEnabled = true;

        Assert.True(
            browser.PostedMessages.Any(msg =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(msg);
                    return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "scroll";
                }
                catch (JsonException) { return false; }
            }),
            "Expected a 'scroll' command to be posted when AutoScrollEnabled is set to true.");
        Assert.Contains(ChatOutputBrowserCommands.Scroll(), browser.PostedMessages);
    }

    [Trait("Category", "SlowLayout")]
    [AvaloniaFact(Timeout = 15_000)]
    public async Task AutoScrollEnabled_SetToFalse_DoesNotPostScrollCommand()
    {
        // Arrange: attach a view model (AutoScrollEnabled starts true after OnBrowserReady).
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;
        browser.PostedMessages.Clear();

        // Act: disable auto-scroll — must NOT post any scroll command.
        viewModel.AutoScrollEnabled = false;

        Assert.False(
            browser.PostedMessages.Any(msg =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(msg);
                    return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "scroll";
                }
                catch (JsonException) { return false; }
            }),
            "Expected no 'scroll' command when AutoScrollEnabled is set to false.");
    }

    [Trait("Category", "SlowLayout")]
    [AvaloniaFact(Timeout = 15_000)]
    public async Task AutoScrollEnabled_SetToTrue_WhenSuppressed_DoesNotPostScrollCommand()
    {
        // Arrange: attach a view model, disable auto-scroll, and clear messages.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;
        viewModel.AutoScrollEnabled = false;
        browser.PostedMessages.Clear();

        // Act: simulate the page reporting atBottom=true — SetAutoScrollFromPage re-enables
        // AutoScrollEnabled under suppressScrollOnEnable, so no scroll command should be posted
        // (the page is already at the bottom; a redundant scroll would be wrong).
        browser.FireMessage("""{"type":"scrollState","atBottom":true}""");

        Assert.False(
            browser.PostedMessages.Any(msg =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(msg);
                    return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "scroll";
                }
                catch (JsonException) { return false; }
            }),
            "Expected no 'scroll' command when AutoScrollEnabled is re-enabled via SetAutoScrollFromPage (atBottom suppression).");
    }

    [Fact]
    public void ChatOutputShellHtml_HasStructuralProgrammaticMutationGate()
    {
        // #1259: host-driven DOM mutations must be wrapped in a structural programmatic-mutation gate
        // so the scroll listener never latches auto-scroll off for a programmatic append, independently
        // of the (idle-stale) #1202 userInteractedSinceStuck heuristic.
        var html = ReadShellHtml();

        Assert.Contains("var programmaticMutationDepth = 0;", html, StringComparison.Ordinal);
        Assert.Contains("function beginProgrammatic()", html, StringComparison.Ordinal);
        Assert.Contains("function endProgrammatic()", html, StringComparison.Ordinal);
        // The scroll listener must short-circuit while a programmatic mutation is in flight.
        Assert.Contains("if (programmaticMutationDepth > 0) {", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputShellHtml_ScrollCommand_ResetsStaleUserInteractionFlag()
    {
        // #1259 secondary hardening: an explicit host "scroll" command must reset the #1202 stale flag
        // so the heuristic safety net is re-armed after a host-driven scroll.
        var html = ReadShellHtml();

        // The reset must be co-located with the scroll command handling.
        var scrollCaseIndex = html.IndexOf("case \"scroll\":", StringComparison.Ordinal);
        Assert.True(scrollCaseIndex >= 0, "Expected a 'scroll' command case in applyCommand.");
        var resetIndex = html.IndexOf("userInteractedSinceStuck = false;", scrollCaseIndex, StringComparison.Ordinal);
        var scrollToBottomIndex = html.IndexOf("scrollToBottom();", scrollCaseIndex, StringComparison.Ordinal);
        Assert.True(resetIndex >= 0, "Expected the scroll command to reset userInteractedSinceStuck.");
        Assert.True(
            resetIndex < scrollToBottomIndex,
            "Expected userInteractedSinceStuck to be reset before scrollToBottom in the scroll command.");
    }

    [Trait("Category", "SlowLayout")]
    [AvaloniaFact(Timeout = 15_000)]
    public async Task UserScrollUp_AfterQueueSubmit_DisablesAutoScroll()
    {
        // #1259 regression guard (#518): a GENUINE user scroll-up — modelled as a scrollState
        // { atBottom:false } delivered OUTSIDE any programmatic-mutation gate — must still latch
        // AutoScrollEnabled=false. The structural gate only suppresses programmatic transients; it must
        // not swallow real user scroll reports.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;
        Assert.True(viewModel.AutoScrollEnabled, "Precondition: auto-scroll starts enabled.");

        // Act: the page reports the user scrolled away from the bottom.
        browser.FireMessage("""{"type":"scrollState","atBottom":false}""");

        Assert.False(viewModel.AutoScrollEnabled, "A genuine user scroll-up must disable auto-scroll.");
    }

    [Trait("Category", "SlowLayout")]
    [AvaloniaFact(Timeout = 15_000)]
    public async Task UserScrollBackToBottom_ReEnablesAutoScroll()
    {
        // #1259 regression guard: after a user-driven disable, a subsequent scrollState { atBottom:true }
        // must re-enable AutoScrollEnabled (existing SetAutoScrollFromPage behaviour). Guards against the
        // new gate over-suppressing legitimate re-enable reports.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;
        browser.FireMessage("""{"type":"scrollState","atBottom":false}""");
        Assert.False(viewModel.AutoScrollEnabled, "Precondition: user scroll-up disabled auto-scroll.");

        // Act: the user scrolls back to the bottom.
        browser.FireMessage("""{"type":"scrollState","atBottom":true}""");

        Assert.True(viewModel.AutoScrollEnabled, "Scrolling back to the bottom must re-enable auto-scroll.");
    }

    [AvaloniaFact(Timeout = 15_000)]
    public void InspectMessage_ForDiagnosticContent_OpensUnifiedInspector()
    {
        // Verify that an "inspect" message from the browser raises InspectorRequested on the
        // control — confirming that diagnostic items use the same AIContentInspectorWindow path.
        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        string? receivedContentId = null;
        control.InspectorRequested += (_, id) => receivedContentId = id;

        browser.FireMessage("""{"type":"inspect","contentId":"diag-0","contentJson":"{\"$type\":\"text\",\"text\":\"error occurred\"}"}""");

        Assert.Equal("diag-0", receivedContentId);
    }

    [AvaloniaFact(Timeout = 30_000)]
    public async Task OnBrowserReady_500ItemHistory_BrowserReceivesMultipleBatches()
    {
        // Control with a 500-item history receives multiple history batches, not one giant batch.
        // With HistoryChunkSize = 200, 500 items → 3 chunks, so:
        //   BatchCount = 1 (Phase A running-items) + 3 (history chunks) = 4 minimum.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        for (var i = 0; i < 500; i++)
        {
            chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"msg {i}")] });
        }

        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;
        await control.HistoryLoaded;

        // 3 history chunks + 1 Phase-A running-items batch = 4 batches minimum.
        Assert.True(
            browser.BatchCount >= 4,
            $"Expected at least 4 batches for 500 history items (Phase A + 3 history chunks), got {browser.BatchCount}.");
    }

    [AvaloniaFact(Timeout = 30_000)]
    public async Task OnBrowserReady_AllPostMessageCallsAreOnUIThread()
    {
        // All PostMessageToJavaScript calls must arrive on the Avalonia UI thread,
        // including those dispatched from the background history-loading task.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        for (var i = 0; i < 300; i++)
        {
            chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"msg {i}")] });
        }

        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;
        await control.HistoryLoaded;

        Assert.True(browser.PostedMessages.Count > 0, "Expected at least one posted message.");
        Assert.True(
            browser.PostedOnUIThread.All(onUI => onUI),
            "All PostMessageToJavaScript calls must be on the UI thread.");
    }

    [AvaloniaFact(Timeout = 30_000)]
    public async Task OnBrowserReady_ScrollsToBottomAfterFirstChunk()
    {
        // Auto-scroll is enabled from the start. ScrollToBottom() is called when the model
        // delivers the first (newest) history chunk. After HistoryLoaded, exactly one scroll
        // command must exist (from the first chunk).
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        for (var i = 0; i < 300; i++)
        {
            chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"msg {i}")] });
        }

        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;
        await control.HistoryLoaded;

        // Exactly one scroll command must have been posted (by the newest history chunk).
        var scrollCount = browser.PostedMessages.Count(msg =>
        {
            try
            {
                using var doc = JsonDocument.Parse(msg);
                return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "scroll";
            }
            catch (JsonException) { return false; }
        });

        Assert.Equal(1, scrollCount);
    }

    [AvaloniaFact(Timeout = 30_000)]
    public async Task OnBrowserReady_DisposingControlDuringBackgroundLoad_DoesNotCrash()
    {
        // Disposing the control (via DataContext = null) while the background history-loading task
        // is mid-flight must not throw. The CancellationToken cancels the task cleanly.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        for (var i = 0; i < 500; i++)
        {
            chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent($"msg {i}")] });
        }

        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;

        // Capture HistoryLoaded before disposal so we can await it even after the model is gone.
        var historyLoaded = control.HistoryLoaded;

        // Dispose the model by detaching the view model — simulates the control being reused or
        // the DataContext being cleared while background loading is mid-flight.
        control.DataContext = null;

        // Awaiting must complete without throwing (OperationCanceledException is swallowed).
        await historyLoaded;
    }

    [AvaloniaFact(Timeout = 30_000)]
    public async Task OnBrowserReady_RunningItemsDeliveredSynchronouslyInInitialBatch()
    {
        // The Phase-A BeginBatch/EndBatch (running-items) completes synchronously within
        // OnBrowserReady. History update commands arrive in later batches (Phase B).
        // Verify: CompletedBatches[0] (Phase A) contains no 'update' commands targeting the
        // history container; CompletedBatches[1+] contain history update commands.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("hello")] });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("hi")] });

        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var isAttachedField = typeof(AgentChatOutputControl)
            .GetField("isAttached", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isAttachedField);
        isAttachedField!.SetValue(control, true);

        control.DataContext = viewModel;
        await control.HistoryLoaded;

        // There must be at least 2 completed batches: Phase A and at least one history chunk.
        Assert.True(browser.CompletedBatches.Count >= 2, $"Expected at least 2 batches, got {browser.CompletedBatches.Count}.");

        // Phase A batch (index 0) must not contain any 'update' commands — running items are
        // empty in this test, so the batch is empty.
        var phaseABatch = browser.CompletedBatches[0];
        var phaseAUpdateCount = phaseABatch.Count(msg =>
        {
            try
            {
                using var doc = JsonDocument.Parse(msg);
                return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "update";
            }
            catch (JsonException) { return false; }
        });

        Assert.Equal(0, phaseAUpdateCount);

        // History batches (index 1+) must contain 'update' commands for the 2 history items.
        var historyUpdateCount = browser.CompletedBatches
            .Skip(1)
            .SelectMany(batch => batch)
            .Count(msg =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(msg);
                    return doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "update";
                }
                catch (JsonException) { return false; }
            });

        Assert.True(historyUpdateCount > 0, "Expected 'update' commands in history batches.");
    }

    [Fact]
    public void HeadlessControllableBrowser_HtmlShellSameValueReassigned_DoesNotRaiseReady()
    {
        // Mirrors the real ControllableWebViewControl: HtmlShell is a StyledProperty, and the
        // Avalonia property system suppresses same-value assignments, so no reload and no Ready.
        var browser = new HeadlessControllableBrowser();
        browser.HtmlShell = "<html></html>";

        var readyCount = 0;
        browser.Ready += (_, _) => readyCount++;

        browser.HtmlShell = "<html></html>";

        Assert.Equal(0, readyCount);
    }

    [Fact]
    public void HeadlessControllableBrowser_LoadShell_SameValue_RaisesReady()
    {
        // Mirrors ControllableWebViewControl.LoadShell: the reload is forced even when the markup
        // is unchanged, so Ready fires again.
        var browser = new HeadlessControllableBrowser();
        browser.HtmlShell = "<html></html>";

        var readyCount = 0;
        browser.Ready += (_, _) => readyCount++;

        browser.LoadShell("<html></html>");

        Assert.Equal(1, readyCount);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AgentChatOutputControl_DetachReattach_RebuildsOutputModel()
    {
        // Regression for issue #904: detaching disposes the output model; reattaching re-runs
        // AttachOutputModel with an unchanged shell string. The reload must still happen so a
        // fresh ChatOutputHtmlModel is built — otherwise the view is dead until a manual refresh.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("hello")] });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl { DataContext = viewModel };
        var window = new Window { Content = control };
        window.Show();
        try
        {
            await control.HistoryLoaded;
            Assert.NotNull(GetOutputModel(control));

            window.Content = null;
            Assert.Null(GetOutputModel(control));

            window.Content = control;

            Assert.NotNull(GetOutputModel(control));
            await control.HistoryLoaded;
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AgentChatOutputControl_DetachReattach_LiveHistoryAddPostsUpdate()
    {
        // Regression for issue #904 at the message level: after a detach/reattach cycle, a live
        // History.Add must still flow through a (rebuilt) ChatOutputHtmlModel to the browser sink.
        var chat = await AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest { AgentDefinition = CreateAgentDefinition() });
        chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.User, Contents = [new TextContent("hello")] });
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl { DataContext = viewModel };
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var window = new Window { Content = control };
        window.Show();
        try
        {
            await control.HistoryLoaded;

            window.Content = null;
            window.Content = control;
            await control.HistoryLoaded;

            browser.PostedMessages.Clear();
            chat.History.Add(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("live-reply")] });
            await GetOutputModel(control)!.DrainHistoryAsync();

            Assert.True(
                browser.PostedMessages.Any(msg =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(msg);
                        return doc.RootElement.TryGetProperty("type", out var t)
                            && t.GetString() == "update"
                            && doc.RootElement.TryGetProperty("content", out var content)
                            && (content.GetString() ?? string.Empty).Contains("live-reply", StringComparison.Ordinal);
                    }
                    catch (JsonException) { return false; }
                }),
                "Expected an 'update' command for the live history item added after reattach.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AgentChatOutputControl_ChatCreatedOnBackgroundThread_LiveTurnPostsOnUIThread()
    {
        // Regression for issue #908: production sessions (loaded and freshly launched) create their
        // AgentChat on a background thread, passing the captured UI scheduler as ForegroundScheduler.
        // Since 873bc7ae, StartProcessingLoop invoked the process loop eagerly on that background
        // thread, so live History/RunningItems mutations — and hence the sink's
        // PostMessageToJavaScript calls — happened off the UI thread, where the real WebView sink's
        // auto-flush DispatcherTimer never fires and live text silently never renders.
        var uiScheduler = TaskScheduler.FromCurrentSynchronizationContext();
        var chat = await Task.Run(() => AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest
            {
                AgentDefinition = CreateAgentDefinition(),
                ForegroundScheduler = uiScheduler,
            }));
        using var loggerFactory = new ObservableLoggerFactory();
        await using var viewModel = new AgentViewModel(chat, "test-agent", "", loggerFactory, TaskScheduler.Default);

        var control = new AgentChatOutputControl { DataContext = viewModel };
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(browserField);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var window = new Window { Content = control };
        window.Show();
        try
        {
            await control.HistoryLoaded;
            browser.PostedMessages.Clear();
            browser.PostedOnUIThread.Clear();

            var turnComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
            {
                if (chat.RunningItems.Count == 0
                    && chat.History.Count >= 2
                    && chat.History[^1].Role == ChatRole.Assistant)
                {
                    turnComplete.TrySetResult();
                }
            }

            var historyNotifications = (System.Collections.Specialized.INotifyCollectionChanged)chat.History;
            var runningItemsNotifications = (System.Collections.Specialized.INotifyCollectionChanged)chat.RunningItems;
            historyNotifications.CollectionChanged += OnCollectionChanged;
            runningItemsNotifications.CollectionChanged += OnCollectionChanged;
            try
            {
                chat.EnqueueUserMessage("hello-live");
                await turnComplete.Task;
            }
            finally
            {
                historyNotifications.CollectionChanged -= OnCollectionChanged;
                runningItemsNotifications.CollectionChanged -= OnCollectionChanged;
            }

            await Assert.IsType<ChatOutputHtmlModel>(GetOutputModel(control)).DrainHistoryAsync();

            Assert.True(
                browser.PostedMessages.Any(msg => msg.Contains("hello-live", StringComparison.Ordinal)),
                "Expected the live user message to be posted to the browser sink.");
            Assert.NotEmpty(browser.PostedOnUIThread);
            Assert.True(
                browser.PostedOnUIThread.All(onUI => onUI),
                "Expected every live PostMessageToJavaScript call to be made on the UI thread; " +
                "off-thread posts never render in the real WebView sink.");
        }
        finally
        {
            window.Close();
        }
    }

    private static ViewModels.DocumentModels.ChatOutputHtmlModel? GetOutputModel(AgentChatOutputControl control)
    {
        var field = typeof(AgentChatOutputControl)
            .GetField("outputModel", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return (ViewModels.DocumentModels.ChatOutputHtmlModel?)field!.GetValue(control);
    }

    [Fact]
    public void ChatOutputShellHtml_DarkMode_UsesCampbellBackground()
    {
        // Verify that the CSS :root block defines --terminal-background as Campbell Absolute's #000000.
        var html = ReadShellHtml();

        Assert.Contains("--terminal-background:", html, StringComparison.Ordinal);
        Assert.Contains("#000000", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputShellHtml_DarkMode_UsesCampbellForeground()
    {
        // Verify that the CSS :root block defines --terminal-foreground as Campbell's #CCCCCC.
        var html = ReadShellHtml();

        Assert.Contains("--terminal-foreground:", html, StringComparison.Ordinal);
        Assert.Contains("#CCCCCC", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputShellHtml_DarkMode_DefinesAll16AnsiColors()
    {
        // Verify that all 16 ANSI color CSS variables are defined in :root.
        var html = ReadShellHtml();

        // Normal colors
        Assert.Contains("--ansi-black:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-red:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-green:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-yellow:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-blue:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-magenta:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-cyan:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-white:", html, StringComparison.Ordinal);

        // Bright colors
        Assert.Contains("--ansi-bright-black:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-bright-red:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-bright-green:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-bright-yellow:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-bright-blue:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-bright-magenta:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-bright-cyan:", html, StringComparison.Ordinal);
        Assert.Contains("--ansi-bright-white:", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputShellHtml_DarkMode_ToolSummaryUsesCampbellBrightMagenta()
    {
        // Verify that --chat-tool-summary points to Campbell's bright magenta (#B4009E),
        // not the old hardcoded #c586c0.
        var html = ReadShellHtml();

        Assert.Contains("--ansi-bright-magenta:", html, StringComparison.Ordinal);
        Assert.Contains("#B4009E", html, StringComparison.Ordinal);
        Assert.Contains("--chat-tool-summary:", html, StringComparison.Ordinal);
        Assert.Contains("var(--ansi-bright-magenta)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputShellHtml_LightMode_OverridesBackgroundAndForeground()
    {
        // Verify that body.light provides light-mode overrides for background/foreground.
        var html = ReadShellHtml();

        Assert.Contains("body.light", html, StringComparison.Ordinal);
        Assert.Contains("--chat-background:", html, StringComparison.Ordinal);
        Assert.Contains("--chat-foreground:", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ChatOutputShellHtml_CampbellColorScheme_MatchesCSharpValues()
    {
        // Verify that key Campbell colors in the HTML match the CampbellColorScheme.cs constants.
        var html = ReadShellHtml();

        // Background and foreground
        Assert.Contains("#000000", html, StringComparison.Ordinal); // Background
        Assert.Contains("#CCCCCC", html, StringComparison.Ordinal); // Foreground/White

        // Sample ANSI colors (spot check a few key ones)
        Assert.Contains("#C50F1F", html, StringComparison.Ordinal); // Red
        Assert.Contains("#13A10E", html, StringComparison.Ordinal); // Green
        Assert.Contains("#0037DA", html, StringComparison.Ordinal); // Blue
        Assert.Contains("#881798", html, StringComparison.Ordinal); // Magenta
        Assert.Contains("#B4009E", html, StringComparison.Ordinal); // BrightMagenta
        Assert.Contains("#E74856", html, StringComparison.Ordinal); // BrightRed
        Assert.Contains("#16C60C", html, StringComparison.Ordinal); // BrightGreen
        Assert.Contains("#F2F2F2", html, StringComparison.Ordinal); // BrightWhite
    }

    private static IReadOnlyDictionary<string, string> GetThemeVariableResourceKeys()
    {
        var field = typeof(AgentChatOutputControl)
            .GetField("ThemeVariableResourceKeys", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(field!.GetValue(null));
    }

    private static string ReadShellHtml()
    {
        var assembly = typeof(AgentChatOutputControl).Assembly;
        var resourceName = Array.Find(
            assembly.GetManifestResourceNames(),
            name => name.EndsWith("chat-output-shell.html", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Embedded chat-output-shell.html not found.");
        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static AgentDefinition CreateAgentDefinition()
        => AgentDefinitionLoader.LoadAgentFromJson(
            """
            {
              "kind": "prompt",
              "name": "test-agent",
              "model": {
                "id": "test",
                "provider": "echo",
                "apiType": "Echo"
              },
              "tools": []
            }
            """);

    // --- Generic accelerator forwarding (issue #1168) --------------------------------------------

    [AvaloniaFact(Timeout = 15_000)]
    public void AgentChatOutputControl_WhenBrowserAcceleratorMatchesTopLevelKeyBinding_ExecutesBinding()
    {
        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var executed = 0;
        var command = new DelegateCommand(() => executed++);
        var window = new Window { Content = control };
        window.KeyBindings.Add(new Avalonia.Input.KeyBinding
        {
            Gesture = new Avalonia.Input.KeyGesture(Avalonia.Input.Key.K, Avalonia.Input.KeyModifiers.Control),
            Command = command,
        });
        window.Show();
        try
        {
            var args = new AcceleratorKeyEventArgs(
                keyEventKind: 0,
                Avalonia.Input.Key.K,
                Avalonia.Input.KeyModifiers.Control);
            browser.FireAcceleratorKeyPressed(args);

            Assert.Equal(1, executed);
            Assert.True(args.Handled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact(Timeout = 15_000)]
    public void AgentChatOutputControl_WhenBrowserAcceleratorHasNoMatchingBinding_DoesNotMarkHandled()
    {
        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var window = new Window { Content = control };
        window.KeyBindings.Add(new Avalonia.Input.KeyBinding
        {
            Gesture = new Avalonia.Input.KeyGesture(Avalonia.Input.Key.K, Avalonia.Input.KeyModifiers.Control),
            Command = new DelegateCommand(() => { }),
        });
        window.Show();
        try
        {
            var args = new AcceleratorKeyEventArgs(
                keyEventKind: 0,
                Avalonia.Input.Key.Q,
                Avalonia.Input.KeyModifiers.Control);
            browser.FireAcceleratorKeyPressed(args);

            Assert.False(args.Handled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact(Timeout = 15_000)]
    public void AgentChatOutputControl_WhenBrowserRaisesCtrlW_InvokesCloseActiveTabCommand()
    {
        // Regression guard for the previously-unsubscribed CloseTabRequested bug: firing a
        // Ctrl+W accelerator through the generic forwarding path must execute the top-level's
        // Ctrl+W KeyBinding (which in production is MainWindowViewModel.CloseActiveTabCommand).
        var control = new AgentChatOutputControl();
        var browserField = typeof(AgentChatOutputControl)
            .GetField("browser", BindingFlags.Instance | BindingFlags.NonPublic);
        var browser = Assert.IsType<HeadlessControllableBrowser>(browserField!.GetValue(control));

        var executed = 0;
        var closeCommand = new DelegateCommand(() => executed++);
        var window = new Window { Content = control };
        window.KeyBindings.Add(new Avalonia.Input.KeyBinding
        {
            Gesture = new Avalonia.Input.KeyGesture(Avalonia.Input.Key.W, Avalonia.Input.KeyModifiers.Control),
            Command = closeCommand,
        });
        window.Show();
        try
        {
            var args = new AcceleratorKeyEventArgs(
                keyEventKind: 0,
                Avalonia.Input.Key.W,
                Avalonia.Input.KeyModifiers.Control);
            browser.FireAcceleratorKeyPressed(args);

            Assert.Equal(1, executed);
            Assert.True(args.Handled);
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class DelegateCommand : System.Windows.Input.ICommand
    {
        private readonly Action action;
        public DelegateCommand(Action action) => this.action = action;
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => this.action();
    }
}
