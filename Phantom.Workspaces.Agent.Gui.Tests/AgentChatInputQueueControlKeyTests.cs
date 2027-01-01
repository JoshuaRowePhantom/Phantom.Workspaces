using Avalonia.Headless.XUnit;
using AgentSchema;
using Avalonia.Input;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Llm;
using System.Collections.Generic;

using Phantom.Workspaces.Testing.Gui;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class AgentChatInputQueueControlKeyTests
{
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

    private static Task<AgentChat> CreateChatAsync(AgentServices? agentServices = null)
        => AgentFactory.CreateAgentChatAsync(
            new CreateAgentChatRequest
            {
                AgentDefinition = CreateAgentDefinition(),
                AgentServices = agentServices,
            });

    [Fact]
    public async Task HoldAllQueuesCommand_HoldsAllQueues()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        viewModel.InputText = "hello";
        viewModel.SubmitToNewQueue();

        viewModel.HoldAllQueuesCommand.Execute(null);
        Assert.All(chat.InputQueues, queue => Assert.True(queue.IsHeld));
    }

    [Fact]
    public async Task UnholdAllQueuesCommand_UnholdsAllQueues()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        viewModel.InputText = "hello";
        viewModel.SubmitToNewQueue();
        viewModel.HoldAllQueues();

        viewModel.UnholdAllQueuesCommand.Execute(null);
        Assert.All(chat.InputQueues, queue => Assert.False(queue.IsHeld));
    }

    [Fact]
    public async Task ToggleHoldAllQueuesCommand_TogglesHoldState()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        viewModel.InputText = "hello";
        viewModel.SubmitToNewQueue();

        viewModel.ToggleHoldAllQueuesCommand.Execute(null);
        Assert.All(chat.InputQueues, queue => Assert.True(queue.IsHeld));
    }

    [Fact]
    public async Task HandleInputKey_CtrlShiftQ_WhenQueuesAreHeld_CreatesHeldQueue()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        viewModel.InputText = "create";
        viewModel.HoldAllQueues();

        var handled = QueueComposerControl.HandleInputKey(viewModel.DefaultComposer, Key.Q, KeyModifiers.Control | KeyModifiers.Shift);

        Assert.True(handled);
        Assert.Equal(2, chat.InputQueues.Count);
        Assert.True(chat.InputQueues[1].IsHeld);
        Assert.Single(viewModel.Queues[1].Items);
    }

    [Fact]
    public async Task HandleInputKey_Return_SubmitsToDefaultQueue()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat })
        {
            InputText = "hello from return",
        };

        var handled = QueueComposerControl.HandleInputKey(viewModel.DefaultComposer, Key.Return, KeyModifiers.None);
        await WaitForConditionAsync(chat.History, () => chat.History.Count >= 2, "return key submission to complete");

        Assert.True(handled);
        Assert.Equal(2, chat.History.Count);
        Assert.Equal("hello from return", string.Concat(chat.History[0].Contents.OfType<TextContent>().Select(static content => content.Text)));
    }

    [Fact]
    public async Task HandleInputKey_CtrlEnter_InNormalMode_SubmitsToCurrentQueue()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat })
        {
            InputText = "hello ctrl enter",
        };

        var handled = QueueComposerControl.HandleInputKey(viewModel.DefaultComposer, Key.Enter, KeyModifiers.Control);
        await WaitForConditionAsync(chat.History, () => chat.History.Count >= 2, "ctrl+enter normal-mode submission to complete");

        Assert.True(handled);
        Assert.Single(chat.InputQueues);
        Assert.Equal(2, chat.History.Count);
        Assert.Equal("hello ctrl enter", string.Concat(chat.History[0].Contents.OfType<TextContent>().Select(static content => content.Text)));
    }

    [Fact]
    public async Task HandleInputKey_CtrlEnter_InFormattedMode_Submits()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat })
        {
            InputText = "multi-line submit",
        };
        viewModel.DefaultComposer.EnterFormattedMode();

        var handled = QueueComposerControl.HandleInputKey(viewModel.DefaultComposer, Key.Enter, KeyModifiers.Control);
        await WaitForConditionAsync(chat.History, () => chat.History.Count >= 2, "ctrl+enter formatted submission to complete");

        Assert.True(handled);
        Assert.Equal(2, chat.History.Count);
    }

    [Fact]
    public Task HandleEditKey_Enter_SavesEditAndExitsEditMode() =>
        InputQueueForegroundFixture.RunAsync(CreateAgentDefinition(), async fixture =>
    {
        var chat = fixture.Chat;
        var viewModel = fixture.CreateViewModel();
        var queue = chat.QueueManager.CreateInputQueue(immediacy: AgentInputQueueImmediacy.Held);
        await fixture.AppendAsync(viewModel, queue.Queue.QueueId, "original");
        var entry = Assert.Single(viewModel.Queues[1].Items);
        entry.EditCommand.Execute(null);
        entry.EditText = "edited";

        var handled = false;
        await fixture.ChangeAsync(
            () => handled = AgentChatInputQueueControl.HandleEditKey(entry, Key.Enter, KeyModifiers.None),
            snapshot => InputQueueForegroundFixture.ReadText(snapshot.Queues.Single(q => q.QueueId == queue.Queue.QueueId).Items.Single()) == "edited");
        await InputQueueForegroundFixture.WaitForEditCompletionAsync(entry);

        Assert.True(handled);
        Assert.False(entry.IsEditing);
        Assert.Equal("edited", Assert.Single(queue.Items).Text);
        Assert.Empty(chat.History);
    });

    [Fact]
    public Task HandleEditKey_ShiftEnter_IsNotHandledSoNewlineInserts() =>
        InputQueueForegroundFixture.RunAsync(CreateAgentDefinition(), async fixture =>
    {
        var chat = fixture.Chat;
        var viewModel = fixture.CreateViewModel();
        var queue = chat.QueueManager.CreateInputQueue(immediacy: AgentInputQueueImmediacy.Held);
        await fixture.AppendAsync(viewModel, queue.Queue.QueueId, "original");
        var entry = Assert.Single(viewModel.Queues[1].Items);
        entry.EditCommand.Execute(null);
        entry.EditText = "edited";

        var handled = AgentChatInputQueueControl.HandleEditKey(entry, Key.Enter, KeyModifiers.Shift);

        Assert.False(handled);
        Assert.True(entry.IsEditing);
        Assert.Equal("original", Assert.Single(queue.Items).Text);
    });

    [Fact]
    public Task HandleEditKey_OrdinaryKey_IsNotHandled() =>
        InputQueueForegroundFixture.RunAsync(CreateAgentDefinition(), async fixture =>
    {
        var chat = fixture.Chat;
        var viewModel = fixture.CreateViewModel();
        var queue = chat.QueueManager.CreateInputQueue(immediacy: AgentInputQueueImmediacy.Held);
        await fixture.AppendAsync(viewModel, queue.Queue.QueueId, "original");
        var entry = Assert.Single(viewModel.Queues[1].Items);
        entry.EditCommand.Execute(null);
        entry.EditText = "edited";

        var handled = AgentChatInputQueueControl.HandleEditKey(entry, Key.A, KeyModifiers.None);

        Assert.False(handled);
        Assert.True(entry.IsEditing);
        Assert.Equal("edited", entry.EditText);
        Assert.Equal("original", Assert.Single(queue.Items).Text);
    });

    [Fact]
    public Task HandleEditKey_CtrlEnter_RemovesFromQueueAndPostsToDefaultQueue() =>
        InputQueueForegroundFixture.RunAsync(CreateAgentDefinition(), async fixture =>
    {
        var chat = fixture.Chat;
        var viewModel = fixture.CreateViewModel();
        var queue = chat.QueueManager.CreateInputQueue(immediacy: AgentInputQueueImmediacy.Held);
        await fixture.AppendAsync(viewModel, queue.Queue.QueueId, "original");
        var entry = Assert.Single(viewModel.Queues[1].Items);
        entry.EditCommand.Execute(null);
        entry.EditText = "send now";

        var handled = false;
        await fixture.ChangeAsync(
            () => handled = AgentChatInputQueueControl.HandleEditKey(entry, Key.Enter, KeyModifiers.Control),
            snapshot => snapshot.Queues.Single(q => q.QueueId == queue.Queue.QueueId).Items.IsEmpty);
        await InputQueueForegroundFixture.WaitForEditCompletionAsync(entry);
        await WaitForConditionAsync(chat.History, () => chat.History.Count >= 2, "edited queue item submission to complete");

        Assert.True(handled);
        Assert.False(entry.IsEditing);
        Assert.Empty(queue.Items);
        Assert.Equal("send now", string.Concat(chat.History[0].Contents.OfType<TextContent>().Select(static content => content.Text)));
    });

    [Fact]
    public Task HandleEditKey_Escape_CancelsEditWithoutSaving() =>
        InputQueueForegroundFixture.RunAsync(CreateAgentDefinition(), async fixture =>
    {
        var chat = fixture.Chat;
        var viewModel = fixture.CreateViewModel();
        var queue = chat.QueueManager.CreateInputQueue(immediacy: AgentInputQueueImmediacy.Held);
        await fixture.AppendAsync(viewModel, queue.Queue.QueueId, "original");
        var entry = Assert.Single(viewModel.Queues[1].Items);
        entry.EditCommand.Execute(null);
        entry.EditText = "discarded";

        var handled = AgentChatInputQueueControl.HandleEditKey(entry, Key.Escape, KeyModifiers.None);

        Assert.True(handled);
        Assert.False(entry.IsEditing);
        Assert.Equal("original", entry.EditText);
        Assert.Equal("original", Assert.Single(queue.Items).Text);
    });

    [Fact]
    public async Task HandleInputKey_CtrlQ_WithEmptyComposer_ReturnsFalse()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        // Composer is empty — no text, no attachments
        viewModel.InputText = string.Empty;

        var handled = QueueComposerControl.HandleInputKey(viewModel.DefaultComposer, Key.Q, KeyModifiers.Control);

        Assert.False(handled);
        Assert.Empty(chat.History);
    }

    [Fact]
    public async Task HandleInputKey_CtrlQ_WithText_ReturnsTrue()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        viewModel.InputText = "route to most recent";

        var handled = QueueComposerControl.HandleInputKey(viewModel.DefaultComposer, Key.Q, KeyModifiers.Control);
        await WaitForConditionAsync(chat.History, () => chat.History.Count >= 2, "Ctrl+Q submission to complete");

        Assert.True(handled);
    }

    [Fact]
    public async Task PlaceholderText_DefaultComposer_ShowsShortcuts()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });

        Assert.Contains("Enter", viewModel.DefaultComposer.PlaceholderText);
        Assert.Contains("Shift+Enter", viewModel.DefaultComposer.PlaceholderText);
        Assert.Contains("Ctrl+Q", viewModel.DefaultComposer.PlaceholderText);
        Assert.DoesNotContain("send to new queue", viewModel.DefaultComposer.PlaceholderText);
    }

    [Fact]
    public async Task PlaceholderText_DefaultComposer_FormattedMode_ShowsFormattedShortcuts()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        viewModel.DefaultComposer.EnterFormattedMode();

        // Placeholder is simplified in formatted mode; shortcuts are in FormattedModeHint.
        Assert.Equal("Multi-line mode", viewModel.DefaultComposer.PlaceholderText);
        Assert.Contains("Ctrl+Enter", viewModel.DefaultComposer.FormattedModeHint);
        Assert.Contains("Esc", viewModel.DefaultComposer.FormattedModeHint);
        Assert.DoesNotContain("Shift+Enter", viewModel.DefaultComposer.FormattedModeHint);
    }

    [Fact]
    public async Task PlaceholderText_ChangesWhenFormattedModeChanges()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var changedProperties = new List<string?>();
        viewModel.DefaultComposer.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        viewModel.DefaultComposer.EnterFormattedMode();

        Assert.Contains(nameof(viewModel.DefaultComposer.PlaceholderText), changedProperties);
    }

    [Fact]
    public async Task HandleInputKey_Escape_WhenCompletionsVisible_DismissesCompletions()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        composer.Completions.SetItems([new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("working-directory", "/working-directory", "desc")]);
        Assert.True(composer.Completions.IsVisible);

        var handled = QueueComposerControl.HandleInputKey(composer, Key.Escape, KeyModifiers.None);

        Assert.True(handled);
        Assert.False(composer.Completions.IsVisible);
    }

    [Fact]
    public async Task HandleInputKey_Enter_WhenCompletionsVisible_DoesNotSubmit()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;
        composer.InputText = "hello";

        composer.Completions.SetItems([new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("working-directory", "/working-directory", "desc")]);

        var handled = QueueComposerControl.HandleInputKey(composer, Key.Enter, KeyModifiers.None);

        Assert.True(handled);
        Assert.Empty(chat.DefaultInputQueue.Items);
    }

    [Fact]
    public async Task HandleInputKey_Tab_WhenCompletionsVisible_AndNothingSelected_SelectsFirst()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("alpha", "/alpha", "desc"),
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("beta", "/beta", "desc"),
        ]);

        var handled = QueueComposerControl.HandleInputKey(composer, Key.Tab, KeyModifiers.None);

        Assert.True(handled);
        Assert.Equal(0, composer.Completions.SelectedIndex);
        Assert.True(composer.Completions.IsVisible);
    }

    [Fact]
    public async Task HandleInputKey_Tab_WhenItemSelected_AcceptsCompletionAndDismisses()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        composer.InputText = "/wo";
        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("working-directory", "/working-directory", "desc"),
        ]);
        composer.Completions.SelectedIndex = 0;

        var handled = QueueComposerControl.HandleInputKey(composer, Key.Tab, KeyModifiers.None);

        Assert.True(handled);
        Assert.False(composer.Completions.IsVisible);
        Assert.Equal("/working-directory", composer.InputText);
    }

    [AvaloniaFact]
    public async Task HandleInputKey_AcceptingCompletion_SetsNewText()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        composer.InputText = "/wo";
        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("working-directory", "/working-directory", "desc"),
        ]);
        composer.Completions.SelectedIndex = 0;

        QueueComposerControl.HandleInputKey(composer, Key.Tab, KeyModifiers.None, caretLine: 0, out var newText, out _);

        Assert.Equal("/working-directory", newText);
    }

    [AvaloniaFact]
    public async Task HandleInputKey_AcceptingCompletion_MovesCursorToEnd()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        composer.InputText = "/wo";
        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("working-directory", "/working-directory", "desc"),
        ]);
        composer.Completions.SelectedIndex = 0;

        QueueComposerControl.HandleInputKey(composer, Key.Tab, KeyModifiers.None, caretLine: 0, out var newText, out var newCaretIndex);

        Assert.NotNull(newText);
        Assert.Equal(newText!.Length, newCaretIndex);
    }

    // ── Issue #1380: Tab-completing an ARGUMENT must replace only the argument token ──

    [AvaloniaFact]
    public async Task HandleInputKey_Tab_ArgumentCompletion_ReplacesOnlyArgumentToken()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        // Argument completion values are bare tokens (no leading slash).
        composer.InputText = "/model gpt";
        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("gpt-5", "gpt-5", "GPT-5"),
        ]);
        composer.Completions.SelectedIndex = 0;

        QueueComposerControl.HandleInputKey(
            composer,
            Key.Tab,
            KeyModifiers.None,
            caretLine: 0,
            caretIndex: "/model gpt".Length,
            out var newText,
            out _);

        Assert.Equal("/model gpt-5", newText);
        Assert.Equal("/model gpt-5", composer.InputText);
    }

    [AvaloniaFact]
    public async Task HandleInputKey_Tab_ArgumentCompletion_DoesNotPrependSlash()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        composer.InputText = "/model gpt";
        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("gpt-5", "gpt-5", "GPT-5"),
        ]);
        composer.Completions.SelectedIndex = 0;

        QueueComposerControl.HandleInputKey(
            composer,
            Key.Tab,
            KeyModifiers.None,
            caretLine: 0,
            caretIndex: "/model gpt".Length,
            out var newText,
            out _);

        Assert.NotNull(newText);
        Assert.DoesNotContain("/gpt-5", newText);
    }

    [AvaloniaFact]
    public async Task HandleInputKey_Tab_ArgumentCompletion_PreservesCommandPrefix()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        composer.InputText = "/model gpt";
        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("gpt-5", "gpt-5", "GPT-5"),
        ]);
        composer.Completions.SelectedIndex = 0;

        QueueComposerControl.HandleInputKey(
            composer,
            Key.Tab,
            KeyModifiers.None,
            caretLine: 0,
            caretIndex: "/model gpt".Length,
            out var newText,
            out _);

        Assert.NotNull(newText);
        Assert.StartsWith("/model ", newText);
    }

    [AvaloniaFact]
    public async Task HandleInputKey_Tab_ArgumentCompletion_PlacesCaretAfterInsertedArgument()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        composer.InputText = "/model gpt";
        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("gpt-5", "gpt-5", "GPT-5"),
        ]);
        composer.Completions.SelectedIndex = 0;

        QueueComposerControl.HandleInputKey(
            composer,
            Key.Tab,
            KeyModifiers.None,
            caretLine: 0,
            caretIndex: "/model gpt".Length,
            out var newText,
            out var newCaretIndex);

        Assert.Equal("/model gpt-5".Length, newCaretIndex);
        Assert.Equal("/model gpt-5", newText![..newCaretIndex]);
    }

    [AvaloniaFact]
    public async Task HandleInputKey_Tab_ArgumentCompletionWithTrailingText_PreservesTextAfterCaret()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        // Caret sits after "gpt"; the trailing " more" text must be preserved.
        composer.InputText = "/model gpt more";
        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("gpt-5", "gpt-5", "GPT-5"),
        ]);
        composer.Completions.SelectedIndex = 0;

        QueueComposerControl.HandleInputKey(
            composer,
            Key.Tab,
            KeyModifiers.None,
            caretLine: 0,
            caretIndex: "/model gpt".Length,
            out var newText,
            out var newCaretIndex);

        Assert.Equal("/model gpt-5 more", newText);
        Assert.Equal("/model gpt-5".Length, newCaretIndex);
    }

    [AvaloniaFact]
    public async Task HandleInputKey_Tab_CommandNameCompletion_StillReplacesNameToken()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        // Command-name completion values carry a trailing space and no slash
        // (RootSlashCommandCompletionsHandler). The leading slash comes from the input.
        composer.InputText = "/mod";
        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("model ", "/model", "desc"),
        ]);
        composer.Completions.SelectedIndex = 0;

        QueueComposerControl.HandleInputKey(
            composer,
            Key.Tab,
            KeyModifiers.None,
            caretLine: 0,
            caretIndex: "/mod".Length,
            out var newText,
            out var newCaretIndex);

        Assert.Equal("/model ", newText);
        Assert.Equal("/model ".Length, newCaretIndex);
    }

    [AvaloniaFact]
    public async Task HandleInputKey_Tab_DirectoryArgumentCompletion_InsertsPathVerbatim()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        // Directory completions are bare path tokens with a trailing separator
        // (DirectoryBrowserCompletionHelper); they must be inserted verbatim.
        composer.InputText = "/working-directory s";
        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("src\\", "src\\", "Directory"),
        ]);
        composer.Completions.SelectedIndex = 0;

        QueueComposerControl.HandleInputKey(
            composer,
            Key.Tab,
            KeyModifiers.None,
            caretLine: 0,
            caretIndex: "/working-directory s".Length,
            out var newText,
            out var newCaretIndex);

        Assert.Equal("/working-directory src\\", newText);
        Assert.Equal("/working-directory src\\".Length, newCaretIndex);
    }

    [Fact]
    public async Task HandleInputKey_Down_WhenCompletionsVisible_SelectsNext()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("alpha", "/alpha", "desc"),
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("beta", "/beta", "desc"),
        ]);

        var handled = QueueComposerControl.HandleInputKey(composer, Key.Down, KeyModifiers.None);

        Assert.True(handled);
        Assert.Equal(0, composer.Completions.SelectedIndex);
    }

    [Fact]
    public async Task HandleInputKey_Up_WhenCompletionsVisible_SelectsPrevious()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;

        composer.Completions.SetItems([
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("alpha", "/alpha", "desc"),
            new Phantom.Workspaces.Llm.SlashCommands.SlashCommandCompletion("beta", "/beta", "desc"),
        ]);
        composer.Completions.SelectedIndex = 1;

        var handled = QueueComposerControl.HandleInputKey(composer, Key.Up, KeyModifiers.None);

        Assert.True(handled);
        Assert.Equal(0, composer.Completions.SelectedIndex);
    }

    [Fact]
    public async Task HandleInputKey_CtrlShiftEnter_InNormalMode_SubmitsBeforeCursor()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;
        composer.InputText = "hello world";

        // Caret after "hello " (index 6): submit "hello", keep "world".
        var handled = QueueComposerControl.HandleInputKey(
            composer,
            Key.Enter,
            KeyModifiers.Control | KeyModifiers.Shift,
            caretLine: 0,
            caretIndex: 6,
            out var newText,
            out var newCaretIndex);

        Assert.True(handled);
        Assert.False(composer.IsFormattedMode);
        Assert.Equal("world", newText);
        Assert.Equal(0, newCaretIndex);

        await WaitForConditionAsync(chat.History, () => chat.History.Count >= 2,
            "ctrl+shift+enter submit-before-cursor to complete");
        Assert.Equal("hello",
            string.Concat(chat.History[0].Contents.OfType<TextContent>().Select(static content => content.Text)));
    }

    [Fact]
    public async Task HandleInputKey_CtrlShiftEnter_InFormattedMode_SubmitsBeforeCursor()
    {
        await using var chat = await CreateChatAsync();
        var viewModel = new InputQueueViewModel(new InputQueueViewModelOptions { AgentChat = chat });
        var composer = viewModel.DefaultComposer;
        composer.InputText = "line1\nline2";
        composer.EnterFormattedMode();

        // Caret after "line1\n" (index 6): submit "line1", keep "line2".
        var handled = QueueComposerControl.HandleInputKey(
            composer,
            Key.Return,
            KeyModifiers.Control | KeyModifiers.Shift,
            caretLine: 1,
            caretIndex: 6,
            out var newText,
            out var newCaretIndex);

        Assert.True(handled);
        Assert.Equal("line2", newText);
        Assert.Equal(0, newCaretIndex);

        await WaitForConditionAsync(chat.History, () => chat.History.Count >= 2,
            "ctrl+shift+enter formatted-mode submit-before-cursor to complete");
        Assert.Equal("line1",
            string.Concat(chat.History[0].Contents.OfType<TextContent>().Select(static content => content.Text)));
    }

    private static async Task WaitForConditionAsync(
        System.Collections.Specialized.INotifyCollectionChanged collection,
        Func<bool> condition,
        string description)
    {
        if (condition())
        {
            return;
        }

        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (condition())
            {
                signal.TrySetResult();
            }
        }

        collection.CollectionChanged += OnCollectionChanged;
        try
        {
            if (condition())
            {
                return;
            }

            await signal.Task;
        }
        finally
        {
            collection.CollectionChanged -= OnCollectionChanged;
        }
    }
}
