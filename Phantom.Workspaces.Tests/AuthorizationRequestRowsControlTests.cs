using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Phantom.Workspaces.Controls;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.ViewModels;

namespace Phantom.Workspaces.Tests;

public sealed class AuthorizationRequestRowsControlTests
{
    [AvaloniaFact(Timeout = 15_000)]
    public async Task AuthorizationRows_NamedMcpUseAndMissingFields_RenderSafeVisibleAndAccessibleText()
    {
        await using var executor = new Services.Access.StoredSecretAccessExecutor(new Access.StoredSecretAccessExecutorTests.Source());
        var (broker, registry) = Access.StoredSecretAccessExecutorTests.Create(executor);
        await using var owned = broker;
        using var rows = new AuthorizationRequestRowsViewModel { Registry = registry };
        rows.SetPresentationMode(AuthorizationRowsPresentationMode.Runtime);
        var fixture = Access.StoredSecretAccessExecutorTests.NamedMcpRequest();
        var token = TestContext.Current.CancellationToken;
        _ = broker.AcquireAsync(fixture, token);
        var privateIdentifier = Guid.NewGuid().ToString();
        _ = broker.AcquireAsync(fixture with { Use = fixture.Use with
        {
            SafeDisplayName = "https://unsafe.invalid/private-config",
            Lineage = fixture.Use.Lineage with { ApprovalOrigin = fixture.Use.Lineage.ApprovalOrigin! with
            {
                Session = null,
                Requester = SafeApprovalLabel.FromName(privateIdentifier),
            } },
        } }, token);

        var control = new AuthorizationRequestRowsControl { DataContext = rows };
        var window = new Window { Content = control, Width = 960, Height = 540 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var visible = control.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? "").ToArray();
            var accessible = control.GetVisualDescendants().OfType<Button>().Select(button => AutomationProperties.GetName(button) ?? "").ToArray();
            const string named = "Session Example Design, MCP server 'github', needs 'TEST_SECRET'";
            const string partial = "Session name unavailable, MCP server name unavailable, needs 'TEST_SECRET'";
            Assert.Contains(named, visible);
            Assert.Contains(partial, visible);
            Assert.Contains($"Allow: {named}", accessible);
            Assert.Contains($"Deny: {partial}", accessible);
            Assert.All(visible.Concat(accessible), text =>
            {
                Assert.DoesNotContain(privateIdentifier, text);
                Assert.DoesNotContain("unsafe.invalid", text);
                Assert.DoesNotContain(fixture.Use.Fingerprint.Digest, text);
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AuthorizationRows_ProductionScopeOptions_RenderFriendlyLabelsWithoutChangingIdentifiers()
    {
        await using var executor = new Services.Access.StoredSecretAccessExecutor(
            new Moq.Mock<Services.Access.IStoredSecretAccessSource>().Object);
        var (broker, registry) = Access.StoredSecretAccessExecutorTests.Create(executor);
        await using var owned = broker;
        using var rows = new AuthorizationRequestRowsViewModel { Dispatch = action => action(), Registry = registry };
        rows.SetPresentationMode(AuthorizationRowsPresentationMode.Runtime);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rows.Changed += (_, _) => { if (rows.Rows.Count > 0) { entered.TrySetResult(); } };
        var request = Access.StoredSecretAccessExecutorTests.Request();
        request = request with { Use = request.Use with { MemoryScopes = Enum.GetValues<ReleaseMemoryScopeKind>() } };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pending = broker.AcquireAsync(request, cancellation.Token);
        var window = new Window();
        try
        {
            await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
            var snapshot = Assert.Single(registry.GetSnapshot());
            var control = new AuthorizationRequestRowsControl { DataContext = rows };
            window.Content = control;
            window.Show();
            window.UpdateLayout();
            var scope = Assert.Single(control.GetVisualDescendants().OfType<ComboBox>(),
                combo => AutomationProperties.GetName(combo) == "Saved approval scope");
            Assert.Equal(snapshot.MemoryOptions.Select(option => option.Identifier),
                scope.Items.Cast<ReleaseMemoryOptionDescriptor>().Select(option => option.Identifier));
            Assert.Equal(Enum.GetValues<ReleaseMemoryScopeKind>(), snapshot.MemoryOptions.Select(option => option.Scope));
            foreach (var option in snapshot.MemoryOptions)
            {
                scope.SelectedItem = option;
                window.UpdateLayout();
                Assert.Contains(scope.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text == Services.Access.CredentialAccessText.Scope(option.Scope));
                Assert.Equal(option.Identifier, Assert.Single(rows.Rows).SelectedMemory);
            }
            Assert.Contains(scope.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "All uses of this credential");
        }
        finally
        {
            cancellation.Cancel();
            await pending;
            window.Close();
        }
    }

    [AvaloniaFact(Timeout = 15_000)]
    public void AuthorizationRows_ScopeAccessibility_UsesFriendlyCredentialTerminology()
    {
        var snapshot = AuthorizationRequestRowsViewModelTests.Snapshot();
        var registry = new AuthorizationRequestRowsViewModelTests.Registry { Snapshot = [snapshot] };
        using var rows = new AuthorizationRequestRowsViewModel { Dispatch = action => action(), Registry = registry };
        var control = new AuthorizationRequestRowsControl { DataContext = rows };
        var window = new Window { Content = control };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var scope = Assert.Single(control.GetVisualDescendants().OfType<ComboBox>(),
                combo => AutomationProperties.GetName(combo) == "Saved approval scope");
            Assert.Equal(snapshot.MemoryOptions.Select(option => option.Identifier),
                scope.Items.Cast<ReleaseMemoryOptionDescriptor>().Select(option => option.Identifier));
            Assert.Contains(control.GetVisualDescendants().OfType<TextBlock>(), block => block.Text == "Approval");
        }
        finally
        {
            window.Close();
        }
    }

    [Theory]
    [InlineData(ReleaseMemoryScopeKind.AllowOnce, "This request only")]
    [InlineData(ReleaseMemoryScopeKind.ExactUse, "This exact use")]
    [InlineData(ReleaseMemoryScopeKind.SessionIdentity, "This session")]
    [InlineData(ReleaseMemoryScopeKind.KeyInSession, "This credential in this session")]
    [InlineData(ReleaseMemoryScopeKind.ManifestIdentity, "This manifest")]
    [InlineData(ReleaseMemoryScopeKind.ManifestContent, "This version of the manifest")]
    [InlineData(ReleaseMemoryScopeKind.KeyInManifestContent, "This credential in this manifest version")]
    [InlineData(ReleaseMemoryScopeKind.McpProviderOnManifest, "This MCP provider in this manifest")]
    [InlineData(ReleaseMemoryScopeKind.KeyInAnyManifest, "This credential in any manifest")]
    [InlineData(ReleaseMemoryScopeKind.AnyManifest, "Any manifest")]
    [InlineData(ReleaseMemoryScopeKind.AllUses, "All uses of this credential")]
    [InlineData((ReleaseMemoryScopeKind)999, "Details unavailable")]
    public void CredentialScopeLabels_AllScopes_HaveExplicitFriendlyText(ReleaseMemoryScopeKind scope, string expected)
        => Assert.Equal(expected, Services.Access.CredentialAccessText.Scope(scope));

    [AvaloniaFact]
    public void LoadingHostBindsExactSharedRowsBelowStatus()
    {
        var registry = new AuthorizationRequestRowsViewModelTests.Registry
        {
            Snapshot = [AuthorizationRequestRowsViewModelTests.Snapshot()],
        };
        using var rows = new AuthorizationRequestRowsViewModel { Dispatch = action => action(), Registry = registry };
        var window = new LoadingWindow(new LoadingWindowViewModel
        {
            AuthorizationRows = rows,
            StatusText = "Loading services.",
        });
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var control = Assert.Single(window.GetVisualDescendants().OfType<AuthorizationRequestRowsControl>());
        Assert.Same(rows, control.DataContext);
        Assert.True(control.IsBootstrap);
        Assert.Equal(3, Grid.GetRow(control));
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text =>
            text.Text == "Loading services." && Grid.GetRow(text) == 2);
        window.Close();
    }

    [AvaloniaFact]
    public void RendersLiveFourColumnGridAndDisablesPerformingActions()
    {
        var registry = new AuthorizationRequestRowsViewModelTests.Registry
        {
            Snapshot = [AuthorizationRequestRowsViewModelTests.Snapshot()],
        };
        using var rows = new AuthorizationRequestRowsViewModel { Dispatch = action => action(), Registry = registry };
        var control = new AuthorizationRequestRowsControl { DataContext = rows };
        var window = new Window { Content = control };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(control.GetVisualDescendants().OfType<Grid>(), grid => grid.ColumnDefinitions.Count == 4);
        Assert.Contains(control.GetVisualDescendants().OfType<Button>(), button => button.Content?.ToString() == "Allow");
        registry.Snapshot = [AuthorizationRequestRowsViewModelTests.Snapshot(2) with
        {
            State = Llm.Interfaces.Authorization.UserAuthorizationState.Performing,
            CanAct = false,
        }];
        registry.Notify();
        Dispatcher.UIThread.RunJobs();
        Assert.All(control.GetVisualDescendants().OfType<Button>(), button => Assert.False(button.IsEffectivelyEnabled));
        window.Close();
    }

    [AvaloniaFact]
    public void BootstrapFocusesOnceBlocksEscapeAndKeepsPoliteAccessibleStatus()
    {
        var registry = new AuthorizationRequestRowsViewModelTests.Registry
        {
            Snapshot = [AuthorizationRequestRowsViewModelTests.Snapshot()],
        };
        using var rows = new AuthorizationRequestRowsViewModel { Dispatch = action => action(), Registry = registry };
        var control = new AuthorizationRequestRowsControl { IsBootstrap = true, DataContext = rows };
        var sentinel = new TextBox();
        var panel = new StackPanel { Children = { sentinel, control } };
        var window = new Window { Content = panel };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(control.GetVisualDescendants().OfType<Button>(), button => button.IsFocused);
        Assert.Contains(control.GetVisualDescendants().OfType<ComboBox>(), combo =>
            AutomationProperties.GetName(combo) == "Credential source");
        Assert.Contains(control.GetVisualDescendants().OfType<TextBlock>(), text =>
            AutomationProperties.GetLiveSetting(text).ToString() == "Polite");
        var escape = new KeyEventArgs { Key = Key.Escape, RoutedEvent = InputElement.KeyDownEvent };
        control.RaiseEvent(escape);
        Assert.True(escape.Handled);
        Assert.True(sentinel.Focus());
        registry.Snapshot =
        [
            AuthorizationRequestRowsViewModelTests.Snapshot(2),
            AuthorizationRequestRowsViewModelTests.Snapshot() with { Identifier = new() { Value = Guid.NewGuid() } },
        ];
        registry.Notify();
        Dispatcher.UIThread.RunJobs();
        Assert.True(sentinel.IsFocused);
        window.Close();
    }

    [AvaloniaFact]
    public async Task BackgroundNotificationsAndDisposalMutateRowsOnlyThroughUiDispatcher()
    {
        var registry = new AuthorizationRequestRowsViewModelTests.Registry
        {
            Snapshot = [AuthorizationRequestRowsViewModelTests.Snapshot()],
        };
        var rows = new AuthorizationRequestRowsViewModel { Registry = registry };
        Dispatcher.UIThread.RunJobs();
        var row = Assert.Single(rows.Rows);
        var notifications = new List<bool>();
        ((System.Collections.Specialized.INotifyCollectionChanged)rows.Rows).CollectionChanged +=
            (_, _) => notifications.Add(Dispatcher.UIThread.CheckAccess());
        await Task.Run(() =>
        {
            registry.Snapshot = [AuthorizationRequestRowsViewModelTests.Snapshot(2)];
            registry.Notify();
        }, TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, row.Revision);
        await Task.Run(rows.Dispose, TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(rows.Rows);
        Assert.Equal(0, registry.Subscribers);
        Assert.NotEmpty(notifications);
        Assert.All(notifications, Assert.True);
    }

    [AvaloniaFact]
    public void LoadingToRuntimePreservesScrollSelectionsAndExplicitKeyboardFocusIntent()
    {
        var snapshots = Enumerable.Range(0, 30).Select(_ =>
        {
            var snapshot = AuthorizationRequestRowsViewModelTests.Snapshot();
            return snapshot with
            {
                Identifier = new() { Value = Guid.NewGuid() },
                MemoryOptions =
                [
                    snapshot.MemoryOptions[0],
                    snapshot.MemoryOptions[0] with
                    {
                        Identifier = new() { Value = Guid.NewGuid() },
                        Scope = ReleaseMemoryScopeKind.AllUses,
                        SafeDisplayName = "All uses",
                    },
                ],
                SourceOptions =
                [
                    snapshot.SourceOptions[0],
                    snapshot.SourceOptions[0] with
                    {
                        Identifier = new() { Digest = new string('b', 64) },
                        Usability = CredentialSourceUsability.AcquisitionRequired,
                        SafeDisplayName = "Provider",
                    },
                ],
            };
        }).ToArray();
        var registry = new AuthorizationRequestRowsViewModelTests.Registry { Snapshot = snapshots };
        using var rows = new AuthorizationRequestRowsViewModel { Dispatch = action => action(), Registry = registry };
        var loading = new LoadingWindow(new LoadingWindowViewModel { AuthorizationRows = rows });
        loading.Show();
        Dispatcher.UIThread.RunJobs();
        var loadingControl = Assert.Single(loading.GetVisualDescendants().OfType<AuthorizationRequestRowsControl>());
        var selected = rows.Rows[9];
        selected.SelectedMemoryOption = selected.MemoryOptions[1];
        selected.SelectedSourceOption = selected.SourceOptions[1];
        selected.IsDetailsExpanded = true;
        var loadingSource = FindTarget(loadingControl, selected, AuthorizationRowFocusTarget.Source);
        Assert.True(loadingSource.Focus());
        Dispatcher.UIThread.RunJobs();
        var loadingScroller = loadingControl.FindControl<ScrollViewer>("RowsScroller")!;
        loadingScroller.Offset = new Vector(0, 180);
        Dispatcher.UIThread.RunJobs();
        var savedOffset = loadingScroller.Offset;
        Assert.True(savedOffset.Y > 0);
        Assert.Equal(savedOffset, rows.Presentation.ScrollOffset);
        Assert.Equal(selected.Identifier, rows.Presentation.FocusedRequestIdentifier);
        Assert.Equal(AuthorizationRowFocusTarget.Source, rows.Presentation.FocusTarget);
        loading.Close();
        Dispatcher.UIThread.RunJobs();

        rows.SetPresentationMode(AuthorizationRowsPresentationMode.Runtime);
        var sentinel = new TextBox();
        var runtimeControl = new AuthorizationRequestRowsControl { DataContext = rows, Height = 260 };
        var runtime = new Window
        {
            Width = 900,
            Height = 400,
            Content = new StackPanel { Children = { sentinel, runtimeControl } },
        };
        runtime.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.True(sentinel.Focus());
        Assert.Same(rows, runtimeControl.DataContext);
        Assert.Same(selected, rows.Rows[9]);
        Assert.Equal(selected.MemoryOptions[1].Identifier, selected.SelectedMemory);
        Assert.Equal(selected.SourceOptions[1].Identifier, selected.SelectedSource);
        Assert.True(selected.IsDetailsExpanded);
        Assert.Equal(savedOffset, runtimeControl.FindControl<ScrollViewer>("RowsScroller")!.Offset);
        Assert.True(sentinel.IsFocused);

        PressTab(runtime);
        var runtimeSource = FindTarget(runtimeControl, selected, AuthorizationRowFocusTarget.Source);
        Assert.True(runtimeSource.IsKeyboardFocusWithin);
        PressTab(runtime);
        Assert.True(FindTarget(runtimeControl, selected, AuthorizationRowFocusTarget.PrimaryAction).IsFocused);
        Assert.Equal(AuthorizationRowFocusTarget.PrimaryAction, rows.Presentation.FocusTarget);
        var focused = runtime.FocusManager!.GetFocusedElement();
        var runtimeOffset = runtimeControl.FindControl<ScrollViewer>("RowsScroller")!.Offset;
        registry.Snapshot = snapshots.Append(AuthorizationRequestRowsViewModelTests.Snapshot() with
        {
            Identifier = new() { Value = Guid.NewGuid() },
        }).ToArray();
        registry.Notify();
        Dispatcher.UIThread.RunJobs();
        Assert.Same(focused, runtime.FocusManager.GetFocusedElement());
        Assert.Equal(runtimeOffset, runtimeControl.FindControl<ScrollViewer>("RowsScroller")!.Offset);
        runtime.Close();
        rows.Dispose();
        Assert.Equal(default, rows.Presentation.ScrollOffset);
        Assert.Null(rows.Presentation.FocusedRequestIdentifier);
        Assert.Null(rows.Presentation.FocusTarget);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletedOrHiddenRowsDiscardFocusAndShorterNewHostClampsSavedScroll(
        bool hiddenByBootstrap)
    {
        var snapshots = Enumerable.Range(0, 12).Select(index =>
            AuthorizationRequestRowsViewModelTests.Snapshot() with
            {
                Identifier = new() { Value = Guid.NewGuid() },
                IsBootstrapBlocking = index == 0,
            }).ToArray();
        var registry = new AuthorizationRequestRowsViewModelTests.Registry { Snapshot = snapshots };
        using var rows = new AuthorizationRequestRowsViewModel { Dispatch = action => action(), Registry = registry };
        rows.SetPresentationMode(AuthorizationRowsPresentationMode.Runtime);
        var control = new AuthorizationRequestRowsControl { DataContext = rows, Height = 220 };
        var window = new Window { Width = 900, Height = 300, Content = control };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var selected = rows.Rows[^1];
        Assert.True(FindTarget(control, selected, AuthorizationRowFocusTarget.Source).Focus());
        control.FindControl<ScrollViewer>("RowsScroller")!.Offset = new Vector(0, 180);
        Dispatcher.UIThread.RunJobs();
        Assert.True(rows.Presentation.ScrollOffset.Y > 0);
        Assert.Equal(selected.Identifier, rows.Presentation.FocusedRequestIdentifier);
        window.Close();
        Dispatcher.UIThread.RunJobs();

        if (hiddenByBootstrap)
        {
            rows.SetPresentationMode(AuthorizationRowsPresentationMode.Bootstrap);
        }
        else
        {
            registry.Snapshot = [snapshots[0]];
            registry.Notify();
        }
        Assert.Single(rows.Rows);
        Assert.Null(rows.Presentation.FocusedRequestIdentifier);
        Assert.Null(rows.Presentation.FocusTarget);

        var sentinel = new TextBox();
        var replacement = new AuthorizationRequestRowsControl { DataContext = rows, Height = 220 };
        var replacementWindow = new Window
        {
            Width = 900,
            Height = 300,
            Content = new StackPanel { Children = { sentinel, replacement } },
        };
        replacementWindow.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.True(sentinel.Focus());
        Assert.Equal(default, replacement.FindControl<ScrollViewer>("RowsScroller")!.Offset);
        Assert.Equal(default, rows.Presentation.ScrollOffset);
        Assert.False(replacement.RestoreKeyboardFocus());
        Assert.True(sentinel.IsFocused);
        replacementWindow.Close();
    }

    private static Control FindTarget(
        AuthorizationRequestRowsControl control,
        AuthorizationRequestRowViewModel row,
        AuthorizationRowFocusTarget target) =>
        control.GetVisualDescendants().OfType<Control>().Single(element =>
            ReferenceEquals(element.DataContext, row) && element.Tag is AuthorizationRowFocusTarget actual && actual == target);

    private static void PressTab(Window window)
    {
        window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
        window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
        Dispatcher.UIThread.RunJobs();
    }
}
