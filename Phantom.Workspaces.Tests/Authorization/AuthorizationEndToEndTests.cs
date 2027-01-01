using System.IO;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Llm.Interfaces.Authorization;
using Phantom.Workspaces.Llm.Secrets;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.Access;
using Phantom.Workspaces.Services.Authorization;
using Phantom.Workspaces.Tests.Access;
using Phantom.Workspaces.ViewModels;

namespace Phantom.Workspaces.Tests.Authorization;

public sealed class AuthorizationEndToEndTests : MainGuiTest
{
    [AvaloniaFact(Timeout = 15_000)]
    public async Task AuthorizationEndToEnd_AllowMatchingDisplayedRequests_ResolvesEachRequestWithoutSavingApproval()
    {
        var source = new StoredSecretAccessExecutorTests.Source();
        await using var executor = new StoredSecretAccessExecutor(source);
        var (broker, registry) = StoredSecretAccessExecutorTests.Create(executor);
        await using var owned = broker;
        using var rows = new AuthorizationRequestRowsViewModel { Registry = registry };
        rows.SetPresentationMode(AuthorizationRowsPresentationMode.Runtime);
        var request = StoredSecretAccessExecutorTests.NamedMcpRequest();
        var token = TestContext.Current.CancellationToken;
        var first = broker.AcquireAsync(request, token);
        var second = broker.AcquireAsync(request, token);
        var before = registry.GetSnapshot().ToArray();
        Assert.Equal(2, before.Length);
        Assert.NotEqual(before[0].SelectedMemory, before[1].SelectedMemory);
        Assert.Empty(source.Reads);

        await ClickRequestAsync(rows, "Allow");
        await using var firstResult = Assert.IsType<AccessSucceeded<StoredSecretAccessResult>>(await first.WaitAsync(token)).Result;
        await using var secondResult = Assert.IsType<AccessSucceeded<StoredSecretAccessResult>>(await second.WaitAsync(token)).Result;
        Assert.NotSame(firstResult.Lease, secondResult.Lease);
        Assert.All(before, entry =>
        {
            var after = registry.GetSnapshot().Single(snapshot => snapshot.Identifier == entry.Identifier);
            Assert.Equal(entry.SelectedMemory, after.SelectedMemory);
            Assert.Equal(entry.Revision + 2, after.Revision);
            Assert.Equal(UserAuthorizationState.Completed, after.State);
        });
        Assert.Equal(2, source.Reads.Count);
        Assert.Empty(await Assert.IsType<ReleaseAuthorizationPolicy>(broker.Policy).ListAsync(token));
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AuthorizationEndToEnd_DenyMatchingDisplayedRequests_DeniesEachWithoutProviderExecution()
    {
        var source = new StoredSecretAccessExecutorTests.Source();
        source.MissingOnInspection.Add(CredentialSourceKind.Environment);
        source.MissingOnInspection.Add(CredentialSourceKind.SecretStore);
        await using var executor = new StoredSecretAccessExecutor(source);
        var (broker, registry) = StoredSecretAccessExecutorTests.Create(executor);
        await using var owned = broker;
        using var rows = new AuthorizationRequestRowsViewModel { Registry = registry };
        rows.SetPresentationMode(AuthorizationRowsPresentationMode.Runtime);
        var token = TestContext.Current.CancellationToken;
        var request = StoredSecretAccessExecutorTests.NamedMcpRequest();
        var first = broker.AcquireAsync(request, token);
        var second = broker.AcquireAsync(request, token);
        var other = broker.AcquireAsync(request with { Use = request.Use with
        {
            CohortDestination = CredentialIdentityFactory.CreateLineageIdentifier("mcp-destination", "other-server"),
        } }, token);

        await ClickRequestAsync(rows, "Deny");
        foreach (var task in new[] { first, second })
        {
            Assert.Equal(AccessDenialReason.UserDenied, Assert.IsType<AccessDenied<StoredSecretAccessResult>>(await task.WaitAsync(token)).Reason);
        }
        Assert.False(other.IsCompleted);
        Assert.Equal(UserAuthorizationState.Pending, registry.GetSnapshot()[2].State);
        Assert.Empty(source.Reads);
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AuthorizationEndToEnd_FilteredTerminalAndNewRows_AreExcludedFromClickSnapshot()
    {
        var source = new StoredSecretAccessExecutorTests.Source();
        await using var executor = new StoredSecretAccessExecutor(source);
        var (broker, registry) = StoredSecretAccessExecutorTests.Create(executor);
        await using var owned = broker;
        using var rows = new AuthorizationRequestRowsViewModel { Registry = registry };
        var token = TestContext.Current.CancellationToken;
        var request = StoredSecretAccessExecutorTests.NamedMcpRequest() with { PresentationScope = AccessPresentationScope.Bootstrap };
        var anchor = broker.AcquireAsync(request, token);
        var peer = broker.AcquireAsync(request, token);
        var hidden = broker.AcquireAsync(request with { PresentationScope = AccessPresentationScope.Runtime }, token);
        var anchorSnapshot = registry.GetSnapshot()[0];
        var retained = new[]
        {
            UserAuthorizationState.Completed, UserAuthorizationState.Denied, UserAuthorizationState.Cancelled,
            UserAuthorizationState.Failed, UserAuthorizationState.RenewalNeeded,
        }.Select(state => anchorSnapshot with { Identifier = new() { Value = Guid.NewGuid() }, State = state, CanAct = state is
            UserAuthorizationState.Failed or UserAuthorizationState.RenewalNeeded }).ToArray();
        var identity = new CredentialCohortIdentity(request.Requestor.Identifier, request.Requestor.Kind,
            request.Use.Kind, request.Use.Fingerprint, request.Use.Lineage with { ApprovalOrigin = null }, request.Use.CohortDestination!, request.Credential);
        foreach (var snapshot in retained) { registry.Add(snapshot, identity); }
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(7, rows.Rows.Count);
        Task<AccessOutcome<StoredSecretAccessResult>>? late = null;
        rows.Rows[0].PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AuthorizationRequestRowViewModel.CanAct) && !rows.Rows[0].CanAct && late is null)
            {
                late = broker.AcquireAsync(request, token);
            }
        };

        await ClickRequestAsync(rows, "Deny");
        Assert.IsType<AccessDenied<StoredSecretAccessResult>>(await anchor.WaitAsync(token));
        Assert.IsType<AccessDenied<StoredSecretAccessResult>>(await peer.WaitAsync(token));
        Assert.False(hidden.IsCompleted);
        Assert.NotNull(late);
        Assert.False(late.IsCompleted);
        Assert.Equal(2, registry.GetSnapshot().Count(snapshot => snapshot.State == UserAuthorizationState.Pending));
        foreach (var snapshot in retained)
        {
            var after = registry.GetSnapshot().Single(entry => entry.Identifier == snapshot.Identifier);
            Assert.Equal(snapshot.Revision, after.Revision);
            Assert.Equal(snapshot.State, after.State);
        }
    }

    [AvaloniaFact(Timeout = 15_000)]
    public async Task AuthorizationEndToEnd_PartialDecisionOrExecutionFailure_ReportsActualPerEntryOutcome()
    {
        var source = new StoredSecretAccessExecutorTests.Source { MissingOnRead = true };
        await using var executor = new StoredSecretAccessExecutor(source);
        var (broker, registry) = StoredSecretAccessExecutorTests.Create(executor);
        await using var owned = broker;
        using var rows = new AuthorizationRequestRowsViewModel { Registry = registry };
        rows.SetPresentationMode(AuthorizationRowsPresentationMode.Runtime);
        var token = TestContext.Current.CancellationToken;
        var request = StoredSecretAccessExecutorTests.NamedMcpRequest();
        var anchor = broker.AcquireAsync(request, token);
        var peer = broker.AcquireAsync(request, token);
        var skipped = broker.AcquireAsync(request, token);
        Dispatcher.UIThread.RunJobs();
        rows.Rows[2].SelectedMemory = rows.Rows[2].MemoryOptions.Single(option => option.Scope == ReleaseMemoryScopeKind.ExactUse).Identifier;

        await ClickRequestAsync(rows, "Allow");
        Assert.IsType<AccessReacquisitionRequired<StoredSecretAccessResult>>(await anchor.WaitAsync(token));
        Assert.IsType<AccessReacquisitionRequired<StoredSecretAccessResult>>(await peer.WaitAsync(token));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(UserAuthorizationState.RenewalNeeded, rows.Rows[0].State);
        Assert.Equal(UserAuthorizationState.RenewalNeeded, rows.Rows[1].State);
        Assert.Contains("2 request(s); 1 other", rows.Rows[0].AdmissionStatus);
        Assert.Contains("this request only", rows.Rows[1].AdmissionStatus);
        Assert.Contains("incompatible", rows.Rows[2].AdmissionStatus);
        Assert.False(skipped.IsCompleted);
    }

    private static async Task ClickRequestAsync(AuthorizationRequestRowsViewModel rows, string action)
    {
        var control = new Controls.AuthorizationRequestRowsControl { DataContext = rows };
        var window = new Window { Content = control, Width = 960, Height = 540 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var anchor = rows.Rows[0];
            var button = Assert.Single(control.GetVisualDescendants().OfType<Button>(),
                candidate => ReferenceEquals(candidate.DataContext, anchor) && Equals(candidate.Content, action));
            button.BringIntoView();
            window.UpdateLayout();
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await Assert.IsAssignableFrom<Task>((action == "Allow" ? anchor.ApplyCommand : anchor.DenyCommand).ExecutionTask);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task LoadingToRuntime_PendingAuthorizationRetainsExactRowsBrokerAndRequest()
    {
        var platform = new Mock<IPlatformSecretStore>();
        platform.Setup(value => value.EnumerateNamesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { "TEST_SECRET" });
        await using var host = App.CreateAccessHostBeforeStartup(new AccessHostOptions
        {
            PlatformSecretStore = platform.Object,
            Dispatch = action => action(),
            ReleaseMemoryFilePath = MainTestStorage.Path("startup-authorization", "release-memory.json"),
        });
        var loading = new LoadingWindowViewModel { AuthorizationRows = host.AuthorizationRows };
        var loadingWindow = new LoadingWindow(loading);
        loadingWindow.Show();
        var request = StoredSecretAccessExecutorTests.Request() with { PresentationScope = AccessPresentationScope.Bootstrap };
        var pending = host.Broker.AcquireAsync(request, TestContext.Current.CancellationToken);
        var row = Assert.Single(loading.AuthorizationRows.Rows);
        await using var cache = new AgentPersistenceStoreCache(host.Broker, () => host.PresentationScope);
        var services = new ApplicationServices(
            MainWindowIntegrationTests.CreateTestRunningAgentChatTable(), cache, NullLoggerFactory.Instance,
            accessBroker: host.Broker, accessPresentationScope: () => host.PresentationScope);
        await using var viewModel = MainWindowIntegrationTests.CreateTestMainWindowViewModel(applicationServices: services);
        await viewModel.InitializeAsync();
        await using var popup = new AuthorizationRequestsPopupViewModel { Rows = host.AuthorizationRows };
        var window = new MainWindow(viewModel);
        window.AttachAccessHost(host, popup);

        Assert.True(loadingWindow.IsVisible);
        Assert.Same(host.AuthorizationRows,
            Assert.Single(loadingWindow.GetVisualDescendants().OfType<Controls.AuthorizationRequestRowsControl>()).DataContext);
        Assert.Null(window.LastAccessAdministrationWindow);
        Assert.False(popup.IsOpen);
        Assert.Same(loading.AuthorizationRows, popup.Rows);
        Assert.Same(row, Assert.Single(popup.Rows.Rows));
        Assert.Same(host.Broker, viewModel.ApplicationServices.AccessBroker);
        Assert.Same(host.Broker, viewModel.EntityBroker.EntityRepository.AccessBroker);
        Assert.Single(host.AuthorizationRegistry.GetSnapshot());
        Assert.False(pending.IsCompleted);
        Assert.Equal(AccessPresentationScope.Runtime, services.AccessPresentationScope());
        loadingWindow.Close();
        window.Show();
        await window.AccessAdministrationReady;
        var presentation = Assert.IsType<AccessAdministrationWindow>(window.LastAccessAdministrationWindow);
        Assert.True(presentation.IsVisible);
        Assert.False(presentation.ShowActivated);
        Assert.Equal(CredentialAccessPage.Requests, presentation.SelectedPage);
        Assert.Same(row, Assert.Single(presentation.RequestRows.Rows));
        presentation.Close();
        await window.DisposeClosedAccessAdministrationAsync();
        window.AttachAccessHost(host, popup);
        host.AuthorizationRows.SetPresentationMode(AuthorizationRowsPresentationMode.Bootstrap);
        host.EnterRuntime();
        await window.AccessAdministrationReady;
        Assert.Null(window.LastAccessAdministrationWindow);

        await host.DisposeAsync();
        Assert.IsType<AccessShuttingDown<StoredSecretAccessResult>>(await pending);
        Assert.Empty(popup.Rows.Rows);
        await window.DisposeAccessAdministrationAsync();
        window.Close();
    }

    [AvaloniaFact]
    public async Task AuthorizationEndToEnd_PendingRepositoryBootstrap_ShutdownDoesNotContactProviderOrRecreateRows()
    {
        var directory = MainTestStorage.Path("startup-repository");
        await using var host = App.CreateAccessHostBeforeStartup(new AccessHostOptions
        {
            PlatformSecretStore = new NullPlatformSecretStore(),
            Dispatch = action => action(),
            ReleaseMemoryFilePath = Path.Combine(directory, "release-memory.json"),
        });
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.AuthorizationRegistry.Changed += (_, _) =>
        {
            if (host.AuthorizationRegistry.GetSnapshot().Count > 0) { registered.TrySetResult(); }
        };
        await using var cache = new AgentPersistenceStoreCache(host.Broker, () => host.PresentationScope);
        var services = new ApplicationServices(
            MainWindowIntegrationTests.CreateTestRunningAgentChatTable(), cache, NullLoggerFactory.Instance,
            accessBroker: host.Broker, accessPresentationScope: () => host.PresentationScope);
        var viewModel = new MainWindowViewModel(
            new WebRepositorySource("https://repository-8080.euw.devtunnels.ms/", UseGitHubAuthToken: true),
            new Configuration.WorkspacesConfiguration { SkipStartupWorkspace = true },
            new ProfileStore(Path.Combine(directory, "profile.json")),
            services);
        var initialization = viewModel.InitializeAsync();
        await registered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Single(host.AuthorizationRows.Rows);
        Assert.False(initialization.IsCompleted);

        await host.DisposeAsync();
        await viewModel.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initialization);

        Assert.Empty(host.AuthorizationRows.Rows);
        Assert.Empty(host.AuthorizationRegistry.GetSnapshot());
        await viewModel.DisposeAsync();
    }

    [AvaloniaFact]
    public async Task AuthorizationEndToEnd_PendingPersistenceBootstrap_ShutdownCancelsWithoutProviderContact()
    {
        await using var host = App.CreateAccessHostBeforeStartup(new AccessHostOptions
        {
            PlatformSecretStore = new NullPlatformSecretStore(),
            Dispatch = action => action(),
            ReleaseMemoryFilePath = MainTestStorage.Path("startup-persistence", "release-memory.json"),
        });
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.AuthorizationRegistry.Changed += (_, _) =>
        {
            if (host.AuthorizationRegistry.GetSnapshot().Count > 0) { registered.TrySetResult(); }
        };
        await using var cache = new AgentPersistenceStoreCache(host.Broker, () => host.PresentationScope);
        var store = await cache.GetOrCreateAsync(
            new WebRepositorySource("https://persistence-8080.euw.devtunnels.ms/", UseGitHubAuthToken: true));
        var pending = store.ReadSubAgentChildIdsAsync("session", TestContext.Current.CancellationToken).AsTask();
        await registered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Single(host.AuthorizationRows.Rows);
        Assert.False(pending.IsCompleted);

        await host.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Empty(host.AuthorizationRegistry.GetSnapshot());
        Assert.Empty(host.AuthorizationRows.Rows);
    }

    [AvaloniaFact]
    public async Task MainWindowViewModel_DisposeAsync_IsExactlyOnceAndPreventsLateInitialization()
    {
        var viewModel = MainWindowIntegrationTests.CreateTestMainWindowViewModel();
        var initialization = viewModel.InitializeAsync();
        Assert.Same(initialization, viewModel.InitializeAsync());
        await initialization;
        await viewModel.DisposeAsync();
        await viewModel.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => viewModel.InitializeAsync());
    }
}
