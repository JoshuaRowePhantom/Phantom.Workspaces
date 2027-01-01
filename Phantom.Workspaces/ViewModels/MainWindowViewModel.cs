using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Mvvm.Controls;
using Dock.Serializer.SystemTextJson;
using Phantom.Workspaces.Agent.Gui.ViewModels;
using Phantom.Workspaces.Configuration;
using Phantom.Workspaces.Data;
using Phantom.Workspaces.Data.Web.Client;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.DevTunnel;
using Phantom.Workspaces.Services.Navigation;
using Phantom.Workspaces.Services.Notifications;
using Phantom.Workspaces.Services.TabCommands;
using Phantom.Workspaces.Transport;
using Phantom.Workspaces.Transport.ReverseHttp;
using Phantom.Workspaces.ViewModels.Configuration;

namespace Phantom.Workspaces.ViewModels;

public sealed class MainWindowViewModel : ViewModelBase, IProfileAppearanceController, IWorkspaceTabService, IActiveTabProvider, IAsyncDisposable, ITabNavigatorHost, IWorkspaceTabFactory
{
    private const string DefaultWorkspaceId = "default-workspace";
    private const string LoadingWorkspaceIdPrefix = "loading-workspace:";
    private static readonly ViewDefinitionViewModel EmptyView = new()
    {
        Id = "empty",
        Title = "No views",
        Description = string.Empty,
        IconGlyph = "◻",
    };
    private readonly Task<EntityBroker> entityBrokerTask;
    private WorkspacesConfiguration? configuration;
    private WorkspacesWebHost? webHost;
    private Services.WorkspacesTransportComposition? transportComposition;
    private readonly Trust.DeferredTrustedExecutorSelector trustedExecutorSelector;
    private Services.DevTunnel.IDevTunnelHostService? devTunnelHostService;
    private Task? devTunnelHostStartTask;
    internal Func<Services.DevTunnel.IDevTunnelHostService> DevTunnelHostServiceFactory { get; set; }
    private EntityBroker? entityBroker;
    private InterestCatalog? interestCatalog;
    private EntityTypeCatalog? entityTypeCatalog;
    private RunningAgentSessionDisplaySubscription? runningSessionDisplaySubscription;
    private EntityTypeViewCatalog? entityTypeViewCatalog;
    private FieldEditorFactory? fieldEditorFactory;
    private SubscribedEntityViewModel? mainNavigationView;
    private readonly ProfileStore profileStore;
    private readonly DispatcherTimer refreshTimer;
    private ViewPopulationViewModel currentPopulation = new();
    private readonly ShortcutManager shortcutManager = new();
    private EntityClickShortcutHandler? entityClickShortcutHandler;
    private OpenAgentSessionShortcutHandler? openAgentSessionShortcutHandler;
    private ViewDefinitionViewModel selectedTopLevelView = EmptyView;
    private WorkspacePaneViewModel selectedWorkspacePane;
    private string stickyParentContextText = string.Empty;
    private Profile currentProfile = Profile.Default;
    private string selectedThemeName = ProfileThemeSettings.Dark.Name;
    private bool suppressThemeSelectionChange;
    private bool showHiddenItems;
    private bool isLeftPaneCollapsed;
    private static readonly GridLength LeftPaneExpandedWidth = new(1, GridUnitType.Star);
    private static readonly GridLength LeftPaneCollapsedWidth = new(0, GridUnitType.Pixel);
    private readonly WorkspaceDockFactory dockFactory;
    private WorkspacePaneEnvironment? workspacePaneEnvironment;
    private IRootDock? layout;
    private ScheduledTools.ScheduledToolHost? scheduledToolHost;
    private ScheduledTools.ScheduledToolPauseStateService? scheduledToolPauseStateService;
    private ScheduledTools.ScheduledToolRunner? scheduledToolRunner;
    private ScheduledToolsPauseIndicatorViewModel? scheduledToolsPause;
    private ScheduledToolsRunningViewModel? scheduledToolsRunning;
    private RunningAgentBrainViewModel? runningAgentBrain;
    private IRunningAgentChatTable? runningAgentChats;
    private UsageTrackerViewModel? usageTracker;
    private Services.UsageMetricsService? usageMetricsService;
    private readonly Services.ApplicationServices applicationServices;
    private readonly Microsoft.Extensions.Logging.ILoggerFactory loggerFactory;
    private readonly bool ownsLoggerFactory;
    private Services.Access.AccessHostServices? ownedAccessHost;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object initializationGate = new();
    private Task? initializationTask;
    private Task? shellPreparationTask;
    private Task? visibleStartupTask;
    private WorkspaceStartupState startupState;

    public WorkspaceStartupState StartupState
    {
        get => this.startupState;
        private set
        {
            if (this.SetProperty(ref this.startupState, value))
            {
                this.RaisePropertyChanged(nameof(this.StartupStatus));
                this.RaisePropertyChanged(nameof(this.IsStartupReady));
            }
        }
    }

    public bool IsStartupReady => this.StartupState == WorkspaceStartupState.Ready;

    public string StartupStatus => this.StartupState switch
    {
        WorkspaceStartupState.PreparingShell => "Preparing workspace window…",
        WorkspaceStartupState.ShellPrepared => "Window ready. Workspaces have not finished loading.",
        WorkspaceStartupState.LoadingWorkspaces => "Loading workspaces and services…",
        WorkspaceStartupState.Failed => "Workspace loading failed. See the application log for details.",
        WorkspaceStartupState.Cancelled => "Workspace loading cancelled.",
        _ => string.Empty,
    };

    private string accessAdministrationStatus = string.Empty;
    public string AccessAdministrationStatus => this.accessAdministrationStatus;

    internal void ReportAccessAdministrationFailure()
    {
        this.accessAdministrationStatus = "Credential access is unavailable. Close the window and try again.";
        this.RaisePropertyChanged(nameof(this.AccessAdministrationStatus));
        this.loggerFactory.CreateLogger<MainWindowViewModel>().LogError("Credential access window operation failed.");
    }
    private int disposalStarted;
    private readonly Services.Logging.ILogDirectoryProvider? logDirectoryProvider;
    private readonly global::Phantom.Workspaces.Configuration.ConfigurationPersistenceService? configurationPersistence;

    /// <summary>The process log-directory provider (the single source of truth), or <c>null</c> when unwired.</summary>
    public Services.Logging.ILogDirectoryProvider? LogDirectoryProvider => this.logDirectoryProvider;

    public ConfigurationPersistenceService? ConfigurationStore => this.configurationPersistence;
    private readonly NotificationService notificationService;
    private NotificationsViewModel? notificationsViewModel;
    private readonly NavigationHistoryService navigationHistoryService = new();
    private bool navigatingViaHistory;
    private ITabNavigator tabNavigator = null!;
    private Action? focusWindowAction;
    private Action<Window> activateWindowAction = static window => window.Activate();
    private NavigationStackPopupViewModel? navStackPopup;
    private readonly Dictionary<string, bool> expandedEntityIds = new(StringComparer.Ordinal);
    private readonly List<RunningAgentChatLease> autoResumeLeases = [];

    public MainWindowViewModel(
        RepositorySource repositorySource,
        WorkspacesConfiguration? configuration = null,
        ProfileStore? profileStore = null,
        ApplicationServices? applicationServices = null)
        : this(repositorySource, configuration, profileStore, applicationServices, null)
    {
    }

    internal MainWindowViewModel(
        RepositorySource repositorySource,
        WorkspacesConfiguration? configuration,
        ProfileStore? profileStore,
        ApplicationServices? applicationServices,
        WorkspaceEntitySession? preparedSession)
    {
        var services = applicationServices ?? CreateDefaultApplicationServices(out this.ownedAccessHost);
        this.applicationServices = services;
        this.ownsLoggerFactory = applicationServices is null;
        this.loggerFactory = services.LoggerFactory;
        this.logDirectoryProvider = services.LogDirectoryProvider;
        this.configurationPersistence = services.ConfigurationPersistence;
        this.RepositorySource = repositorySource;
        this.configuration = configuration;
        this.DevTunnelHostServiceFactory = () =>
        {
            var factory = services.DevTunnelHostServiceFactory
                ?? throw new InvalidOperationException("Dev tunnel hosting access is not configured.");
            if (services.AccessBroker is not { } broker ||
                services.AccessPresentationScope is not { } presentationScope)
            {
                throw new DevTunnelCredentialAccessException(AccessErrorCode.UnsupportedRequest);
            }
            return factory(this.configuration?.DevTunnel?.Authentication, broker, presentationScope);
        };
        this.entityBrokerTask = EntityBroker.CreateInitializedAsync(
            new EntityRepositoryInitializationOptions
            {
                RepositorySource = repositorySource,
                UserComputerProfileOverride = configuration?.UserComputerProfileOverride,
                AccessBroker = services.AccessBroker,
                AccessPresentationScope = services.AccessPresentationScope,
                DevTunnelIdentityRoute = services.DevTunnelIdentityRouteFactory?.Invoke(repositorySource, CredentialUseKind.Repository),
                PreparedSession = preparedSession,
            }, this.lifetime.Token);
        this.profileStore = profileStore ?? ProfileStore.ForCurrentUser();

        this.TopLevelViews = new ObservableCollection<ViewDefinitionViewModel>();
        this.WorkspacePanes = new ObservableCollection<WorkspacePaneViewModel>();

        // #1341: dockFactory and notificationService must exist before the first workspace pane is
        // created, because the pane captures a WorkspacePaneEnvironment bundling these services.
        this.dockFactory = new WorkspaceDockFactory(this);
        this.notificationService = new NotificationService(this);
        this.TabCommandInvoker = new TabCommandInvoker(
            new NotificationTabCommandErrorSink(this.notificationService));

        this.selectedWorkspacePane = CreatePlaceholderWorkspacePane(DefaultWorkspaceId, "No workspace selected.");
        this.WorkspacePanes.Add(this.selectedWorkspacePane);
        
        this.ActivateShortcutCommand = new RelayCommand(async _ => await this.OnActivateShortcutAsync(_), this.CanActivateShortcut);
        this.SetDebuggingCommand = new RelayCommand(async parameter => await this.SetDebuggingAsync(ReadDebuggingParameter(parameter)));
        this.CloseWorkspaceCommand = new RelayCommand(this.OnCloseWorkspace, this.CanCloseWorkspace);
        this.CloseActiveTabCommand = new RelayCommand(_ => this.selectedWorkspacePane?.CloseActiveTab());
        this.CycleTabForwardCommand = new RelayCommand(_ => this.selectedWorkspacePane?.CycleTab(+1));
        this.CycleTabBackwardCommand = new RelayCommand(_ => this.selectedWorkspacePane?.CycleTab(-1));
        this.NavigateBackCommand = new RelayCommand(_ => this.OnNavigateBack());
        this.NavigateForwardCommand = new RelayCommand(_ => this.OnNavigateForward());
        this.DuplicateBrowserTabCommand = new RelayCommand(async _ => await this.DuplicateBrowserTabAsync());
        this.OpenAccessAdministrationCommand = new RelayCommand(_ => this.OpenAccessAdministrationRequested?.Invoke());
        var agentSessionShortcutContext = new AgentSessionShortcutContext(
            userComputerProfileOverride: configuration?.UserComputerProfileOverride,
            persistenceStoreCache: services.AgentPersistenceStoreCache);
        var trustedExecutorSelector = new Trust.DeferredTrustedExecutorSelector();
        this.trustedExecutorSelector = trustedExecutorSelector;
        this.openAgentSessionShortcutHandler = new OpenAgentSessionShortcutHandler(
            agentSessionShortcutContext, trustedExecutorSelector, services.RunningAgentChats);
        this.shortcutManager.AddShortcutHandler(new OpenAgentDefinitionShortcutHandler(agentSessionShortcutContext, this.openAgentSessionShortcutHandler));
        this.shortcutManager.AddShortcutHandler(new OpenAgentManifestShortcutHandler(agentSessionShortcutContext, this.openAgentSessionShortcutHandler));
        this.shortcutManager.AddShortcutHandler(this.openAgentSessionShortcutHandler);
        this.shortcutManager.AddShortcutHandler(new StartAgentSessionFromEntityShortcutHandler(agentSessionShortcutContext, this.openAgentSessionShortcutHandler));
        this.shortcutManager.AddShortcutHandler(new StartAgentSessionOnProfileShortcutHandler(agentSessionShortcutContext, this.openAgentSessionShortcutHandler));
        this.shortcutManager.AddShortcutHandler(new NewAgentOnWorkspaceShortcutHandler(agentSessionShortcutContext, this.openAgentSessionShortcutHandler));
        this.shortcutManager.AddShortcutHandler(new StartShellFromEntityShortcutHandler(trustedExecutorSelector));
        this.shortcutManager.AddShortcutHandler(new StartShellOnProfileShortcutHandler(trustedExecutorSelector));
        this.shortcutManager.AddShortcutHandler(new OpenExternalEntityShortcutHandler());
        this.shortcutManager.AddShortcutHandler(new OpenShellEntityShortcutHandler(trustedExecutorSelector));
        this.shortcutManager.AddShortcutHandler(new OpenEntityShortcutHandler());
        this.shortcutManager.AddShortcutHandler(new OpenAssociatedWorkspaceShortcutHandler());
        this.shortcutManager.AddShortcutHandler(new DeleteEntityShortcutHandler());
        this.shortcutManager.AddShortcutHandler(new EditAgentManifestShortcutHandler());
        this.shortcutManager.AddShortcutHandler(new CloneEntityShortcutHandler());
        this.shortcutManager.AddShortcutHandler(new ReviewWorktreeShortcutHandler());
        this.shortcutManager.AddShortcutHandler(new OpenInVsCodeShortcutHandler());
        this.shortcutManager.AddShortcutHandler(new OpenInVsCodeWebShortcutHandler());
        this.shortcutManager.AddShortcutHandler(new CopyEntityIdShortcutHandler());

        // The click handler opens configured entity types on a plain card click. It is intentionally
        // NOT registered with the shortcut manager, so it never produces a shortcut button; the entity
        // card click wiring invokes ActivateEntityClickCommand directly.
        this.entityClickShortcutHandler = new EntityClickShortcutHandler(["workspace"], this.shortcutManager);
        this.ActivateEntityClickCommand = new RelayCommand(async parameter => await this.OnActivateEntityClickAsync(parameter));

        this.refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        this.refreshTimer.Tick += this.OnRefreshTick;
        this.tabNavigator = new MainWindowTabNavigator(
            this,
            this.navigationHistoryService,
            this.notificationService);
        this.notificationsViewModel = new NotificationsViewModel(
            this.notificationService,
            this.tabNavigator);
        this.NavigateNextNotificationCommand = new RelayCommand(_ => this.OnNavigateNotification(+1));
        this.NavigatePreviousNotificationCommand = new RelayCommand(_ => this.OnNavigateNotification(-1));
        this.notificationService.NotificationsChanged += this.OnNotificationsChanged;
        this.dockFactory.ActiveDockableChanged += this.OnActiveDockableChanged;

        var runningAgentChats = services.RunningAgentChats;
        this.runningAgentChats = runningAgentChats;
        this.runningAgentBrain = new RunningAgentBrainViewModel(
            runningAgentChats,
            this.GetAllAgentTabs,
            this.tabNavigator,
            action => Dispatcher.UIThread.Post(action));
    }

    private static ApplicationServices CreateDefaultApplicationServices(out Services.Access.AccessHostServices accessHost)
    {
        var agentPersistenceStore = AgentPersistenceStoreFactory.CreateInMemory();
        var loggerFactory = Services.Logging.HostFileLoggerFactory.Create(
            Services.Logging.HostLogDirectoryResolver.Resolve(AppContext.BaseDirectory));
        accessHost = Services.Access.AccessHostServices.Create(new Services.Access.AccessHostOptions
        {
            PlatformSecretStore = new Llm.Secrets.NullPlatformSecretStore(),
            Dispatch = action => Dispatcher.UIThread.Post(action),
        });
        var ownedHost = accessHost;
        var presentationScope = ownedHost.GetPresentationScope;
        var agentChatFactory = new AgentChatFactory(
            agentPersistenceStore,
            AgentServicesComposition.ComposeHostServices(
                ownedHost.Broker, loggerFactory, ownedHost.McpOAuthCredentials,
                ownedHost.RemoteCopilotProviders, presentationScope),
            TaskScheduler.Current);
        var registryProvider = new TransportFactoryRegistryProvider();
        var agentPersistenceStoreCache = new AgentPersistenceStoreCache(
            ownedHost.Broker, presentationScope,
            source => ownedHost.CreateDevTunnelIdentityRoute(source, CredentialUseKind.Application));
        return new ApplicationServices(
            new RunningAgentChatTable(agentChatFactory, AgentSessionRuntimeContextFactory.FromProvider(registryProvider)),
            agentPersistenceStoreCache,
            loggerFactory,
            accessBroker: accessHost.Broker,
            accessPresentationScope: presentationScope,
            mcpOAuthCredentials: ownedHost.McpOAuthCredentials,
            transportFactoryRegistryProvider: registryProvider)
        {
            DevTunnelHostServiceFactory = ownedHost.CreateDevTunnelHostService,
            DevTunnelIdentityRouteFactory = ownedHost.CreateDevTunnelIdentityRoute,
            RemoteCopilotProviderCatalog = ownedHost.RemoteCopilotProviders,
        };
    }

    public RepositorySource RepositorySource { get; }

    /// <summary>The transport composition built during initialization (null before init / without configuration).</summary>
    internal Services.WorkspacesTransportComposition? TransportComposition => this.transportComposition;

    /// <summary>The transport-backed executor the production selector uses for non-local targets.</summary>
    internal Llm.Trust.ITrustedExecutor? ProductionRemoteExecutor => this.trustedExecutorSelector.RemoteExecutor;

    public ObservableCollection<ViewDefinitionViewModel> TopLevelViews { get; }

    public ObservableCollection<WorkspacePaneViewModel> WorkspacePanes { get; }

    public RelayCommand ActivateShortcutCommand { get; }

    public RelayCommand ActivateEntityClickCommand { get; }

    public RelayCommand SetDebuggingCommand { get; }

    public RelayCommand CloseWorkspaceCommand { get; }

    public RelayCommand CloseActiveTabCommand { get; }

    public RelayCommand CycleTabForwardCommand { get; }

    public RelayCommand CycleTabBackwardCommand { get; }

    public RelayCommand NavigateNextNotificationCommand { get; }
    public RelayCommand NavigatePreviousNotificationCommand { get; }
    public RelayCommand NavigateBackCommand { get; }
    public RelayCommand NavigateForwardCommand { get; }
    public RelayCommand DuplicateBrowserTabCommand { get; }

    /// <summary>
    /// Opens the credential/memorized-secrets manager dialog (#1267). Exposed as a command so the
    /// 🤫 top-right button and any keyboard binding open the same dialog through one path; the
    /// view raises the actual window via <see cref="OpenAccessAdministrationRequested"/>.
    /// </summary>
    public RelayCommand OpenAccessAdministrationCommand { get; }

    /// <summary>Raised when <see cref="OpenAccessAdministrationCommand"/> is invoked.</summary>
    public event Action? OpenAccessAdministrationRequested;

    /// <summary>
    /// Find (Ctrl-F) session over the active View's <see cref="ViewPopulationViewModel"/>. The population
    /// is replaced when the active tab changes; the same FindViewModel instance persists so bindings stay live.
    /// </summary>
    public FindViewModel Find => this.find ??= new FindViewModel(this.currentPopulation);
    private FindViewModel? find;

    public NotificationsViewModel? NotificationsViewModel
    {
        get => this.notificationsViewModel;
        private set => this.SetProperty(ref this.notificationsViewModel, value);
    }

    public NavigationStackPopupViewModel NavStackPopup =>
        this.navStackPopup ??= new NavigationStackPopupViewModel(
            this.navigationHistoryService,
            tabId => this.GetTabInfo(tabId));

    /// <summary>
    /// Navigate directly to the history entry at <paramref name="historyIndex"/> without
    /// pushing a new entry onto the navigation stack. Delegates to the shared
    /// <see cref="ITabNavigator"/> so the Ctrl nav-stack popup navigates identically to the
    /// brain button and notifications (issue #1254).
    /// </summary>
    public void NavigateToHistoryEntry(int historyIndex) =>
        _ = this.NavigateToHistoryEntryAsync(historyIndex);

    internal async Task NavigateToHistoryEntryAsync(int historyIndex)
    {
        if (!this.navigationHistoryService.GoToIndex(historyIndex, out var entry) || entry is null)
        {
            return;
        }

        // The guard is still required so OpenTabAsync's dock-factory re-entry does not re-push a
        // history entry while we are replaying one; NavigationOptions.PushHistory is false as well.
        this.navigatingViaHistory = true;
        try
        {
            await this.tabNavigator.NavigateAsync(
                new NavigationTarget { Path = entry.Path },
                new NavigationOptions { PushHistory = false });
        }
        finally
        {
            this.navigatingViaHistory = false;
        }
    }

    private NavigationTabInfo? GetTabInfo(string tabId)
    {
        foreach (var pane in this.WorkspacePanes)
        {
            var tab = pane.Tabs.FirstOrDefault(t => string.Equals(t.Id, tabId, StringComparison.Ordinal));
            if (tab is null) continue;

            var doc = pane.GetDocumentForTab(tabId);
            if (doc is null) continue;

            var statusIndicator = doc.EffectiveTabHeader.Items
                .OfType<StatusTabHeaderItemViewModel>()
                .FirstOrDefault();
            return new NavigationTabInfo(
                doc.Title,
                pane.Title,
                statusIndicator?.Status.RunningStatus == RunningStatus.Running,
                doc.HasUnreadNotification);
        }

        return null;
    }

    // IActiveTabProvider implementation
    public string? ActiveTabId
    {
        get
        {
            var layout = this.selectedWorkspacePane?.ContentLayout;
            if (layout is null) return null;
            var documentDock = this.FindDocumentDock(layout);
            return documentDock?.ActiveDockable?.Id;
        }
    }

    public AgentViewModel? ActiveAgentViewModel
    {
        get
        {
            var layout = this.selectedWorkspacePane?.ContentLayout;
            if (layout is null) return null;
            var documentDock = this.FindDocumentDock(layout);
            if (documentDock?.ActiveDockable is not WorkspaceDocument { TabViewModel: AgentSessionWorkspaceTabViewModel agentTab })
                return null;
            return agentTab.Agent;
        }
    }

    public INotificationService NotificationService=> this.notificationService;

    public ConnectionStatusViewModel? ConnectionStatus{ get; private set; }

    public IRootDock? Layout
    {
        get => this.layout;
        private set => this.SetProperty(ref this.layout, value);
    }

    public Profile CurrentProfile => this.currentProfile;

    public IReadOnlyList<string> ThemeNames => ProfileThemeSettings.ThemeNames;

    public string SelectedThemeName
    {
        get => this.selectedThemeName;
        set
        {
            var normalizedThemeName = ProfileThemeSettings.ForName(value).Name;
            if (!this.SetProperty(ref this.selectedThemeName, normalizedThemeName))
            {
                return;
            }

            if (this.suppressThemeSelectionChange)
            {
                return;
            }

            _ = this.SetThemeAsync(normalizedThemeName).ContinueWith(
                static t => Dispatcher.UIThread.Post(() =>
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(
                        t.Exception!.InnerException ?? t.Exception!)),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }
    }

    public bool IsDebuggingEnabled => this.CurrentProfile.Debugging;

    public bool IsDebuggingDisabled => !this.IsDebuggingEnabled;

    /// <summary>
    /// Whether entities marked with the <c>not-interesting</c> interest are shown. When false (the
    /// default), such entities are excluded from the view; toggling re-applies the selected view.
    /// </summary>
    public bool ShowHiddenItems
    {
        get => this.showHiddenItems;
        set
        {
            if (this.SetProperty(ref this.showHiddenItems, value))
            {
                _ = this.UpdateSelectedViewIncrementallyAsync(
                    changedEntityIds: null,
                    hasQueryMembershipChanges: true);
                _ = this.RefreshViewTabsAsync(changedEntityIds: null, hasQueryMembershipChanges: true);
            }
        }
    }

    public ViewDefinitionViewModel SelectedTopLevelView
    {
        get => this.selectedTopLevelView;
        set
        {
            var nextSelection = value ?? EmptyView;
            if (!this.SetProperty(ref this.selectedTopLevelView, nextSelection))
            {
                return;
            }

            // Issue #1120: navigating to a different top-level view auto-expands the left pane
            // so a freshly-navigated view is never hidden behind a still-collapsed collapser.
            this.IsLeftPaneCollapsed = false;

            _ = this.ApplySelectedViewAsync();
        }
    }

    /// <summary>
    /// Issue #1120: whether the MainWindow left navigation column is collapsed. Toggled via the
    /// shared <c>pane-collapser</c> ToggleButton on the inner (right) edge of the left column;
    /// auto-reset to false on top-level navigation.
    /// </summary>
    public bool IsLeftPaneCollapsed
    {
        get => this.isLeftPaneCollapsed;
        set
        {
            if (this.SetProperty(ref this.isLeftPaneCollapsed, value))
            {
                this.RaisePropertyChanged(nameof(this.LeftPaneColumnWidth));
            }
        }
    }

    /// <summary>
    /// Issue #1120: the MainWindow left column's <see cref="GridLength"/>. Collapses to 0px when
    /// <see cref="IsLeftPaneCollapsed"/> is true and restores to <c>*</c> (proportional) otherwise.
    /// </summary>
    public GridLength LeftPaneColumnWidth =>
        this.isLeftPaneCollapsed ? LeftPaneCollapsedWidth : LeftPaneExpandedWidth;

    public WorkspacePaneViewModel SelectedWorkspacePane
    {
        get => this.selectedWorkspacePane;
        set
        {
            if (this.SetProperty(ref this.selectedWorkspacePane, value))
            {
                this.RaisePropertyChanged(nameof(this.ActiveAgentViewModel));

            }
        }
    }

    public string RepositoryStatusText => this.RepositorySource switch
    {
        WebRepositorySource web => $"Web DAL source: {web.Endpoint}",
        LocalGitRepositorySource git => $"Local git source: {git.Path}",
        MongoDbRepositorySource mongo => $"MongoDb DAL source: {mongo.ContainerName}/{mongo.RootCollectionName}",
        _ => "In-memory repository source.",
    };

    public ViewPopulationViewModel CurrentViewPopulation
    {
        get => this.currentPopulation;
        private set
        {
            if (!this.SetProperty(ref this.currentPopulation, value))
            {
                return;
            }

            this.RaisePropertyChanged(nameof(this.HasStickyParentContext));
            this.find?.SetPopulation(value);
        }
    }

    public bool HasStickyParentContext => this.CurrentProfile.DebugOnlyIsVisible
        && !string.IsNullOrWhiteSpace(this.StickyParentContextText);

    public string StickyParentContextText
    {
        get => this.stickyParentContextText;
        private set
        {
            if (!this.SetProperty(ref this.stickyParentContextText, value))
            {
                return;
            }

            this.RaisePropertyChanged(nameof(this.HasStickyParentContext));
        }
    }

    /// <summary>
    /// Gets the initialized broker for view-layer data access.
    /// </summary>
    /// <remarks>
    /// View code should not access the repository/DAL directly. Always use broker subscriptions so
    /// view content remains live-updating as entities change.
    /// </remarks>
    internal EntityBroker EntityBroker => this.entityBroker
        ?? throw new InvalidOperationException("The view model has not been initialized.");

    internal ShortcutManager ShortcutManager => this.shortcutManager;

    /// <summary>#1461: the window-scoped lifetime, used to host background work (such as the
    /// agent-session chat wiring) that must outlive the short-lived tab that initiated it —
    /// notably the "New Agent" selection tab, which is dismissed the instant the launch begins.</summary>
    internal Phantom.Workspaces.Gui.Shared.Utilities.ViewModelLifetime BackgroundLifetime => this.Lifetime;

    /// <summary>#1172: shared services holder. Exposes <see cref="ApplicationServices.UrlOpener"/>
    /// once <c>App.axaml.cs</c> has registered it.</summary>
    internal Services.ApplicationServices ApplicationServices => this.applicationServices;

    public async Task<WorkspacesSettingsViewModel> CreateSettingsDialogViewModelAsync()
    {
        var store = this.configurationPersistence ?? new ConfigurationPersistenceService();
        var configuration = store.ConfigurationExists()
            ? await store.LoadAsync().ConfigureAwait(false)
            : new WorkspacesConfiguration();

        return new WorkspacesSettingsViewModel(
            store,
            configuration,
            this,
            this.applicationServices.UpdateController,
            action => Avalonia.Threading.Dispatcher.UIThread.Post(action),
            this.LogDirectoryProvider,
            new Phantom.Workspaces.Install.RealProcessLauncher(),
            runningSettings: true,
            updateUnavailableReason: this.applicationServices.UpdateUnavailableReason);
    }

    /// <summary>
    /// Reflects the persisted scheduled-tools pause state on the clock / scheduled-tools button, and
    /// toggles it. Null until <see cref="InitializeAsync"/> has composed the scheduled-tools runtime.
    /// </summary>
    public ScheduledToolsPauseIndicatorViewModel? ScheduledToolsPause
    {
        get => this.scheduledToolsPause;
        private set => this.SetProperty(ref this.scheduledToolsPause, value);
    }

    /// <summary>The running and historical tool executions for the main-window indicators.</summary>
    public ScheduledToolsRunningViewModel? ScheduledToolsRunning
    {
        get => this.scheduledToolsRunning;
        private set => this.SetProperty(ref this.scheduledToolsRunning, value);
    }

    /// <summary>
    /// The brain-button popup view model for running agent sessions.
    /// </summary>
    internal RunningAgentBrainViewModel? RunningAgentBrain
    {
        get => this.runningAgentBrain;
        private set => this.SetProperty(ref this.runningAgentBrain, value);
    }

    /// <summary>
    /// The usage-tracker toolbar button and popup view model.
    /// Null until <see cref="InitializeAsync"/> has initialized the usage tracker.
    /// </summary>
    internal UsageTrackerViewModel? UsageTracker
    {
        get => this.usageTracker;
        private set => this.SetProperty(ref this.usageTracker, value);
    }

    /// <summary>
    /// Returns an <see cref="AgentTabInfo"/> for every open agent-session tab that is in the
    /// <see cref="AgentTabState.Ready"/> state, across all workspace panes.
    /// </summary>
    internal IEnumerable<AgentTabInfo> GetAllAgentTabs()
    {
        foreach (var pane in this.WorkspacePanes)
        {
            foreach (var tab in pane.Tabs)
            {
                if (tab is AgentSessionWorkspaceTabViewModel agentTab
                    && agentTab.State == AgentTabState.Ready)
                {
                    yield return new AgentTabInfo(pane.Id, pane.Title, agentTab);
                }
            }
        }
    }

    /// <summary>
    /// Called from <see cref="OpenAgentSessionShortcutHandler"/> after an agent tab transitions to
    /// <see cref="AgentTabState.Ready"/> or <see cref="AgentTabState.Failed"/>.
    /// Triggers a refresh of the running-agent brain popup so newly-ready tabs appear immediately.
    /// </summary>
    internal void NotifyAgentTabStateChanged() => this.runningAgentBrain?.Refresh();

    /// <summary>
    /// Creates the scheduled tasks view model (scheduled tool-relationships plus the tool-execution
    /// results tree), or returns null if the workspace has not finished initializing.
    /// </summary>
    internal ScheduledTasksViewModel? TryCreateScheduledTasksViewModel()
        => this.entityBroker is { } broker
            ? new ScheduledTasksViewModel(
                broker,
                this.scheduledToolPauseStateService,
                this.HostProfileEntityId,
                this.scheduledToolHost,
                action => Dispatcher.UIThread.Post(action),
                this.logDirectoryProvider,
                new Phantom.Workspaces.Install.RealProcessLauncher(),
                TaskScheduler.FromCurrentSynchronizationContext())
            : null;

    private EntityId HostProfileEntityId =>
        this.entityBroker?.EntityRepository.WorkspaceEntitySession.UserComputerProfileEntityId
        ?? default;

    public Task InitializeAsync()
    {
        lock (this.initializationGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposalStarted) != 0, this);
            return this.initializationTask ??= this.CompleteVisibleStartupAsync();
        }
    }

    public Task PrepareShellAsync()
    {
        lock (this.initializationGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposalStarted) != 0, this);
            return this.shellPreparationTask ??= this.PrepareShellCoreAsync();
        }
    }

    public Task CompleteVisibleStartupAsync()
    {
        lock (this.initializationGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref this.disposalStarted) != 0, this);
            return this.visibleStartupTask ??= this.CompleteVisibleStartupCoreAsync();
        }
    }

    private async Task PrepareShellCoreAsync()
    {
        this.entityBroker = await this.entityBrokerTask;
        this.lifetime.Token.ThrowIfCancellationRequested();

        // The broker refreshes subscriptions off the UI thread (UpdateAsync runs on the thread pool);
        // marshal its UI-bound collection/snapshot mutations onto the Avalonia dispatcher.
        this.entityBroker.UiMarshal = static action =>
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                action();
            }
            else
            {
                Dispatcher.UIThread.Invoke(action);
            }
        };

        this.entityBroker.Changed += this.OnEntityBrokerChanged;
        this.runningSessionDisplaySubscription = await RunningAgentSessionDisplaySubscription.CreateAsync(
            this.entityBroker,
            this.ApplicationServices.RunningAgentChats,
            this.lifetime.Token);
        this.interestCatalog = await InterestCatalog.CreateAsync(this.entityBroker);
        this.lifetime.Token.ThrowIfCancellationRequested();
        this.interestCatalog.Changed += this.OnInterestCatalogChanged;
        this.entityBroker.InterestCatalog = this.interestCatalog;
        this.entityTypeCatalog = await EntityTypeCatalog.CreateAsync(this.entityBroker);
        this.lifetime.Token.ThrowIfCancellationRequested();
        this.entityTypeCatalog.Changed += this.OnEntityTypeCatalogChanged;
        this.entityTypeViewCatalog = await EntityTypeViewCatalog.CreateAsync(this.entityBroker);
        this.lifetime.Token.ThrowIfCancellationRequested();
        this.fieldEditorFactory = new FieldEditorFactory(
            this.entityBroker,
            this.entityTypeViewCatalog,
            entityReferenceSearch: new EntityReferenceSearch(this.entityBroker),
            openEntity: entityId => _ = this.OpenEntityByIdAsync(entityId));
        this.mainNavigationView = await this.LoadNavigationSubscriptionAsync();
        this.lifetime.Token.ThrowIfCancellationRequested();
        this.InitializeTopLevelViews();
        await this.ApplySelectedViewAsync();
        this.lifetime.Token.ThrowIfCancellationRequested();
        await this.InitializeProfileAsync();
        this.lifetime.Token.ThrowIfCancellationRequested();
        this.InitializeDockLayout(); // Initialize workspace-level dock
        this.StartupState = WorkspaceStartupState.ShellPrepared;
    }

    private async Task CompleteVisibleStartupCoreAsync()
    {
        try
        {
            await this.PrepareShellAsync();
            // Loaded is below Render: the shown shell gets a layout/render opportunity
            // even when the repository and workspace loaders initially complete synchronously.
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);
            this.lifetime.Token.ThrowIfCancellationRequested();
            this.StartupState = WorkspaceStartupState.LoadingWorkspaces;
            await this.LoadStartupWorkspacesAndRuntimeAsync();
            this.StartupState = WorkspaceStartupState.Ready;
        }
        catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested)
        {
            this.StartupState = WorkspaceStartupState.Cancelled;
            throw;
        }
        catch (Exception exception)
        {
            this.StartupState = WorkspaceStartupState.Failed;
            this.loggerFactory.CreateLogger<MainWindowViewModel>()
                .LogError(exception, "Visible workspace startup failed.");
            throw;
        }
    }

    private async Task LoadStartupWorkspacesAndRuntimeAsync()
    {
        if (this.configuration?.SkipStartupWorkspace != true)
        {
            await this.OpenStartupWorkspaceAsync();
            this.lifetime.Token.ThrowIfCancellationRequested();
        }
        await this.InitializeWebHostAsync();
        this.lifetime.Token.ThrowIfCancellationRequested();
        await this.InitializeScheduledToolsAsync();
        this.lifetime.Token.ThrowIfCancellationRequested();
        await this.InitializeAutoResumeAsync();
        this.lifetime.Token.ThrowIfCancellationRequested();
        await this.InitializeUsageTrackerAsync();
        this.lifetime.Token.ThrowIfCancellationRequested();
        this.refreshTimer.Start();
    }

    /// <summary>
    /// Composes the scheduled-tools runtime for the current <c>user-computer-profile</c> host: builds
    /// the registry of built-in scheduled tools, the host, the persisted pause-state service (which
    /// also surfaces the pause indicator), and starts the periodic runner. The runner stops on
    /// <see cref="DisposeAsync"/>. (See <c>docs/design/scheduled-tools.md</c>.)
    /// </summary>
    private async Task InitializeScheduledToolsAsync()
    {
        if (this.entityBroker is not { } broker)
        {
            return;
        }

        var dataAccessLayer = broker.EntityRepository.DataAccessLayer;
        var hostEntityId = this.HostProfileEntityId;
        var hostNameComponents = await this.ResolveHostNameComponentsAsync(hostEntityId);
        this.lifetime.Token.ThrowIfCancellationRequested();

        var registry = new ScheduledTools.ScheduledToolRegistry(
        [
            new Tools.VectorIndexerTool(),
            new Tools.GitWorkspaceScanTool(logger: this.loggerFactory.CreateLogger<Tools.GitWorkspaceScanTool>()),
            new Tools.GitWorkspaceUpdateTool(),
            new Tools.CopilotSessionDiscoveryTool(),
            new Tools.VsCodeTunnelDiscoveryTool(
                notificationService: this.notificationService,
                logger: this.loggerFactory.CreateLogger<Tools.VsCodeTunnelDiscoveryTool>()),
            new Tools.RunVsCodeTunnelTool(this.applicationServices.AccessBroker),
            new Tools.GitHub.GitHubWorkItemDiscoveryTool(),
            new Tools.AzureDevOps.AzureDevOpsWorkItemDiscoveryTool(),
        ]);
        this.scheduledToolHost = new ScheduledTools.ScheduledToolHost(
            dataAccessLayer,
            registry,
            logger: this.loggerFactory.CreateLogger<ScheduledTools.ScheduledToolHost>());
        this.scheduledToolPauseStateService = new ScheduledTools.ScheduledToolPauseStateService(
            dataAccessLayer,
            this.scheduledToolHost);
        await this.scheduledToolPauseStateService.RefreshAsync(hostEntityId, this.lifetime.Token);
        this.lifetime.Token.ThrowIfCancellationRequested();
        this.ScheduledToolsPause = new ScheduledToolsPauseIndicatorViewModel(
            this.scheduledToolPauseStateService,
            hostEntityId,
            action => Dispatcher.UIThread.Post(action));

        // Reconcile any per-run tool-execution-result entities orphaned in "running" state by a
        // prior process termination or completion-write failure. See #1155.
        try
        {
            await this.scheduledToolHost.ReconcileOrphanRunningResultsAsync(hostNameComponents, this.lifetime.Token);
        }
        catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            this.loggerFactory
                .CreateLogger<ScheduledTools.ScheduledToolHost>()
                .LogError(exception, "Failed to reconcile orphan running tool-execution-result entities on startup.");
        }

        this.lifetime.Token.ThrowIfCancellationRequested();
        this.ScheduledToolsRunning = new ScheduledToolsRunningViewModel(
            this.scheduledToolHost,
            dataAccessLayer,
            action => Dispatcher.UIThread.Post(action),
            TaskScheduler.FromCurrentSynchronizationContext());
        await this.ScheduledToolsRunning.RefreshHistoryAsync(this.lifetime.Token);
        this.lifetime.Token.ThrowIfCancellationRequested();

        this.scheduledToolRunner = ScheduledTools.ScheduledToolRunner.Create(
            this.scheduledToolHost,
            hostEntityId,
            hostNameComponents,
            pollInterval: TimeSpan.FromMinutes(1),
            logger: this.loggerFactory.CreateLogger<ScheduledTools.ScheduledToolRunner>());
        this.scheduledToolRunner.Start();
    }

    private async Task InitializeAutoResumeAsync()
    {
        if (this.entityBroker is not { } broker || this.openAgentSessionShortcutHandler is null)
        {
            return;
        }

        var dataAccessLayer = broker.EntityRepository.DataAccessLayer;
        var sessions = await AutoResumeService.FindMatchingSessionsAsync(
            dataAccessLayer, Llm.Trust.TrustProfile.LocalClientInstance, this.lifetime.Token);
        this.lifetime.Token.ThrowIfCancellationRequested();

        if (sessions.Count == 0)
        {
            return;
        }

        var foregroundScheduler = SynchronizationContextTaskScheduler.FromCurrent();

        foreach (var session in sessions)
        {
            var entities = await broker.GetEntitiesAsync([session.EntityId], this.lifetime.Token);
            this.lifetime.Token.ThrowIfCancellationRequested();
            var entity = entities.FirstOrDefault(e => e.EntityId == session.EntityId);
            if (entity is null)
            {
                continue;
            }

            var lease = await this.openAgentSessionShortcutHandler.TryStartAutoResumeAsync(
                this, entity, session.ResumePrompt, foregroundScheduler, this.lifetime.Token);

            if (lease is not null)
            {
                this.autoResumeLeases.Add(lease);
            }
            this.lifetime.Token.ThrowIfCancellationRequested();
        }
    }

    private async Task InitializeUsageTrackerAsync()
    {
        if (this.entityBroker is not { } broker)
        {
            return;
        }

        var foregroundScheduler = TaskScheduler.FromCurrentSynchronizationContext();
        var dataAccessLayer = broker.EntityRepository.DataAccessLayer;
        var metrics = new Models.UsageMetrics(foregroundScheduler);

        var persistence = this.configurationPersistence;
        Func<string?, Task>? persistSelection = null;
        if (persistence is not null)
        {
            persistSelection = async newKey =>
            {
                var current = persistence.ConfigurationExists()
                    ? await persistence.LoadAsync().ConfigureAwait(false)
                    : new WorkspacesConfiguration();
                await persistence.SaveAsync(current with { SelectedUsageMetric = newKey }).ConfigureAwait(false);
            };
        }

        var vm = new UsageTrackerViewModel(
            metrics,
            this.loggerFactory.CreateLogger<UsageTrackerViewModel>(),
            initialSelectedUsageMetricKey: this.configuration?.SelectedUsageMetric,
            persistSelectionAsync: persistSelection,
            urlOpenerProvider: () => this.applicationServices.UrlOpener);
        this.UsageTracker = vm;

        var providers = new List<Services.UsageProviders.IUsageProvider>
        {
            new Services.UsageProviders.GitHubCopilotUsageProvider(
                new HttpClient(),
                this.applicationServices.AccessBroker,
                this.loggerFactory.CreateLogger<Services.UsageProviders.GitHubCopilotUsageProvider>(),
                TimeProvider.System,
                presentationScope: this.applicationServices.AccessPresentationScope),
            new Services.UsageProviders.GitHubActionsUsageProvider(
                new HttpClient(),
                this.applicationServices.AccessBroker,
                this.loggerFactory.CreateLogger<Services.UsageProviders.GitHubActionsUsageProvider>(),
                TimeProvider.System,
                presentationScope: this.applicationServices.AccessPresentationScope),
        };
        this.usageMetricsService = new Services.UsageMetricsService(
            dataAccessLayer,
            metrics,
            providers,
            TimeProvider.System,
            this.loggerFactory.CreateLogger<Services.UsageMetricsService>());
        await this.usageMetricsService.StartAsync(this.lifetime.Token);
    }

    private async Task<IReadOnlyList<string>> ResolveHostNameComponentsAsync(EntityId hostEntityId)
    {
        if (this.entityBroker is not { } broker)
        {
            return [];
        }

        var getResult = await broker.EntityRepository.DataAccessLayer.GetAsync(
            new GetRequest
            {
                Entities = [new GetEntityRequest { EntityId = hostEntityId }],
                Timestamps = [null],
            }, this.lifetime.Token);
        this.lifetime.Token.ThrowIfCancellationRequested();
        var snapshot = getResult.Batches
            .SelectMany(batch => batch.Entities)
            .FirstOrDefault(entity => entity.EntityId == hostEntityId);
        if (snapshot?.Data is { } data
            && data.TryGetProperty("names", out var names)
            && names.ValueKind == JsonValueKind.Array
            && names.GetArrayLength() > 0
            && names[0].ValueKind == JsonValueKind.Array)
        {
            return names[0]
                .EnumerateArray()
                .Where(component => component.ValueKind == JsonValueKind.String)
                .Select(component => component.GetString()!)
                .ToArray();
        }

        return [];
    }

    /// <summary>
    /// Builds the reverse-HTTP hub client factories this instance registers with. A Web-DAL client
    /// registers for reverse HTTP with its remote host endpoint so the host can call back into it
    /// (e.g. to route an agent to run on this client); the host's "Inbound Connections" panel reflects
    /// this registration. Non-web sources (Mongo/local/unknown) host their own data and never perform
    /// outbound reverse-registration, so they return an empty list. Registration is intentionally
    /// independent of <see cref="RemoteHostingConfiguration"/> and the dev tunnel, which govern inbound
    /// hosting/tunnel exposure rather than this outbound client registration.
    /// </summary>
    internal static IReadOnlyList<ReverseHttpClientTransportFactory> BuildReverseHttpHubFactories(
        RepositorySource repositorySource,
        EntityId localProfileEntityId,
        ILoggerFactory loggerFactory,
        string? advertisedReverseHubEndpoint = null)
    {
        if (repositorySource is WebRepositorySource web
            && !string.IsNullOrWhiteSpace(web.Endpoint))
        {
            return
            [
                new ReverseHttpClientTransportFactory(
                    web.Endpoint,
                    localProfileEntityId.ToString(),
                    loggerFactory.CreateLogger<ReverseHttpClientTransportFactory>(),
                    advertisedReverseHubEndpoint),
            ];
        }

        return [];
    }

    private async Task InitializeWebHostAsync()
    {
        if (this.configuration is null)
        {
            return;
        }

        var hubFactories = BuildReverseHttpHubFactories(
            this.RepositorySource,
            this.entityBroker!.EntityRepository.WorkspaceEntitySession.UserComputerProfileEntityId,
            this.applicationServices.LoggerFactory,
            this.configuration.DataAccess.AdvertisedReverseHubEndpoint);

        var runtimeHostServices =
            await Services.AgentServicesComposition.ComposeRuntimeHostServicesAsync(
                this,
                this.applicationServices.LoggerFactory,
                this.lifetime.Token);
        this.lifetime.Token.ThrowIfCancellationRequested();
        var composition = new Services.WorkspacesTransportComposition(
            this.entityBroker!.EntityRepository.DataAccessLayer,
            this.entityBroker.EntityRepository.WorkspaceEntitySession,
            this.applicationServices.LoggerFactory,
            hubFactories,
            runtimeHostServices,
            registryProvider: this.applicationServices.TransportFactoryRegistryProvider,
            runningAgentChats: this.applicationServices.RunningAgentChats,
            outboundHttpTransportFactory: this.applicationServices.OutboundHttpTransportFactory);
        this.transportComposition = composition;
        this.trustedExecutorSelector.SetRemoteExecutor(composition.TrustedExecutor);
        await composition.StartAsync(this.lifetime.Token);
        this.lifetime.Token.ThrowIfCancellationRequested();
        this.webHost = new WorkspacesWebHost(
            composition.ConnectionStatusRegistry,
            this.applicationServices.LoggerFactory,
            composition.ReverseHttpServerTransportFactory,
            composition.ReachabilityRouteStore,
            this.entityBroker.EntityRepository.WorkspaceEntitySession.UserComputerProfileEntityId);
        this.ConnectionStatus = new ConnectionStatusViewModel(
            composition.ConnectionStatusRegistry,
            action => Dispatcher.UIThread.Post(action));

        if (this.configuration.RemoteHosting.Enabled && this.entityBroker is not null)
        {
            await this.webHost.StartAsync(
                this.configuration.RemoteHosting,
                this.entityBroker.EntityRepository.DataAccessLayer,
                this.lifetime.Token);
            this.lifetime.Token.ThrowIfCancellationRequested();
            this.ConnectionStatus.SetLocalAccessPoint(this.webHost.ListenUrl);
            this.StartDevTunnelHostIfConfigured(this.webHost.ListenUrl);
        }
    }

    public async Task<bool> ApplyRemoteHostingChangeAsync(RemoteHostingSettings newSettings)
        => await this.ApplyRemoteAccessChangeAsync(
            newSettings,
            this.configuration?.DevTunnel ?? new DevTunnelConfiguration()).ConfigureAwait(false);

    /// <summary>Applies remote endpoint and dev-tunnel hosting changes to the running instance.</summary>
    public async Task<bool> ApplyRemoteAccessChangeAsync(
        RemoteHostingSettings newSettings,
        DevTunnelConfiguration newDevTunnelConfiguration)
    {
        ArgumentNullException.ThrowIfNull(newSettings);
        ArgumentNullException.ThrowIfNull(newDevTunnelConfiguration);

        if (this.webHost is null)
        {
            return false;
        }

        await this.StopDevTunnelHostAsync().ConfigureAwait(false);
        await this.webHost.StopAsync().ConfigureAwait(false);

        this.configuration = (this.configuration ?? new WorkspacesConfiguration()) with
        {
            RemoteHosting = newSettings,
            DevTunnel = newDevTunnelConfiguration,
        };

        if (newSettings.Enabled && this.entityBroker is not null)
        {
            await this.webHost.StartAsync(
                newSettings,
                this.entityBroker.EntityRepository.DataAccessLayer).ConfigureAwait(false);
            this.ConnectionStatus?.SetLocalAccessPoint(this.webHost.ListenUrl);
            this.StartDevTunnelHostIfConfigured(this.webHost.ListenUrl);
        }
        else
        {
            this.ConnectionStatus?.SetLocalAccessPoint(null);
        }

        return true;
    }

    private async Task StopDevTunnelHostAsync()
    {
        if (this.devTunnelHostService is not null)
        {
            await this.devTunnelHostService.DisposeAsync().ConfigureAwait(false);
            this.devTunnelHostService = null;
            this.devTunnelHostStartTask = null;
        }
    }

    private void StartDevTunnelHostIfConfigured(string? listenUrl)
    {
        var devTunnelConfiguration = this.configuration?.DevTunnel;
        if (!ShouldStartDevTunnelHost(devTunnelConfiguration, listenUrl))
        {
            return;
        }

        // ShouldStartDevTunnelHost guarantees both values are present and valid.
        var configuredTunnel = devTunnelConfiguration!;
        var listenUri = new Uri(listenUrl!, UriKind.Absolute);
        this.ConnectionStatus?.SetTunnelName(configuredTunnel.TunnelName);

        var localPort = listenUri.Port;
        var protocol = listenUri.Scheme;
        var hostService = this.DevTunnelHostServiceFactory();
        this.devTunnelHostService = hostService;
        hostService.StatusChanged += (_, status) =>
        {
            Dispatcher.UIThread.Post(
                () => this.ConnectionStatus?.SetDevTunnelStatus(status.State, status.AccessPointUrl, status.LastError));
            if (this.webHost is not null)
            {
                var publishedEndpoint = status.State == Services.DevTunnel.DevTunnelHostState.Hosting
                    ? status.AccessPointUrl
                    : this.webHost.ListenUrl;
                _ = ObservePublishedEndpointAsync(this.webHost, publishedEndpoint);
            }
        };

        // Hosting runs in the background and surfaces progress/errors through the status event, so a
        // sign-in or relay failure never blocks GUI startup. The task is observed to avoid an
        // unobserved-exception escalation; the Error status already carries the failure detail.
        this.devTunnelHostStartTask = ObserveAsync(
            hostService.StartAsync(localPort, protocol, configuredTunnel));

        static async Task ObserveAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Surfaced via DevTunnelHostStatus.Error.
            }
        }

        static async Task ObservePublishedEndpointAsync(
            WorkspacesWebHost webHost,
            string? endpoint)
        {
            try
            {
                await webHost.SetPublishedEndpointAsync(endpoint).ConfigureAwait(false);
            }
            catch (ReachabilityRouteStoreException exception)
            {
                webHost.ReportPublicationError(exception);
            }
            catch (InvalidOperationException exception)
            {
                webHost.ReportPublicationError(exception);
            }
        }
    }

    internal static bool ShouldStartDevTunnelHost(
        DevTunnelConfiguration? configuration,
        string? listenUrl)
        => configuration?.HostingEnabled == true
            && (!string.IsNullOrWhiteSpace(configuration.TunnelName)
                || !string.IsNullOrWhiteSpace(configuration.TunnelId))
            && !string.IsNullOrWhiteSpace(listenUrl)
            && Uri.TryCreate(listenUrl, UriKind.Absolute, out _);

    private void InitializeDockLayout()
    {
        var layout = this.dockFactory.CreateLayout();
        this.dockFactory.InitLayout(layout);
        this.Layout = layout;

        // Monitor workspace dock for closes
        var workspacesDock = FindDocumentDock(layout);
        if (workspacesDock?.VisibleDockables is System.Collections.Specialized.INotifyCollectionChanged collection)
        {
            collection.CollectionChanged += this.OnWorkspacesDockCollectionChanged;
        }
    }

    private void OnWorkspacesDockCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // Re-derive the ORDER of WorkspacePanes from the workspace-tab host dock's VisibleDockables
        // for every structural change — including the Remove + Add pair that Dock.Avalonia's live
        // drag-reorder emits instead of a Move — so the Alt+Shift+N workspace-pane badges (and the
        // OnGoToWorkspacePaneAtIndex numbering, which read WorkspacePanes) always reflect the current
        // visual order. This mirrors the content-tab SyncPaneTabsFromDockChange (Option A) fix.
        //
        // This handler never removes panes: closes are handled exclusively by
        // RemoveWorkspacePaneAsync (via CloseWorkspaceCommand) and by
        // WorkspaceDockFactory.OnDockableClosed -> OnWorkspacePaneDockableClosed (the Dock close
        // button / CloseDockable), so a reorder Remove can never be mistaken for a close.
        if (this.suppressWorkspaceDockOrderSync)
        {
            return;
        }

        if (e.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Add
            or System.Collections.Specialized.NotifyCollectionChangedAction.Remove
            or System.Collections.Specialized.NotifyCollectionChangedAction.Move
            or System.Collections.Specialized.NotifyCollectionChangedAction.Replace
            or System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            this.SyncWorkspacePanesOrderFromDock();
        }
    }

    /// <summary>
    /// Set while this view-model is programmatically reordering <see cref="WorkspacePanes"/> to
    /// match the workspace-tab host dock. The Dock library reflects those moves back onto
    /// <c>VisibleDockables</c>, which would re-enter <see cref="OnWorkspacesDockCollectionChanged"/>;
    /// the guard makes that reentrant call a no-op so the sync cannot recurse.
    /// </summary>
    private bool suppressWorkspaceDockOrderSync;

    private void RunSuppressingWorkspaceDockOrderSync(Action mutation)
    {
        var previous = this.suppressWorkspaceDockOrderSync;
        this.suppressWorkspaceDockOrderSync = true;
        try
        {
            mutation();
        }
        finally
        {
            this.suppressWorkspaceDockOrderSync = previous;
        }
    }

    /// <summary>
    /// Reorders <see cref="WorkspacePanes"/> to match the current visual order of the workspace-tab
    /// host dock's <c>VisibleDockables</c> (the root <c>WorkspacesPaneDock</c>). Uses index-based
    /// moves and only reorders panes present in both collections, so it is membership-safe and
    /// idempotent. Refreshes the Alt+Shift+N badge labels afterwards.
    /// </summary>
    private void SyncWorkspacePanesOrderFromDock()
    {
        if (this.Layout is null)
        {
            return;
        }

        var host = this.FindDocumentDock(this.Layout);
        if (host?.VisibleDockables is null)
        {
            return;
        }

        var newOrder = host.VisibleDockables
            .OfType<WorkspacePaneDocument>()
            .Select(d => d.WorkspacePane)
            .ToList();

        this.RunSuppressingWorkspaceDockOrderSync(() =>
        {
            for (var targetIndex = 0; targetIndex < newOrder.Count; targetIndex++)
            {
                var pane = newOrder[targetIndex];
                var currentIndex = this.WorkspacePanes.IndexOf(pane);
                if (currentIndex >= 0 && currentIndex != targetIndex)
                {
                    this.WorkspacePanes.Move(currentIndex, targetIndex);
                }
            }
        });

    }

    /// <summary>
    /// Handles a workspace pane closed through the Dock UI (the tab close button, routed through
    /// <see cref="WorkspaceDockFactory.OnDockableClosed"/> / <c>CloseDockable</c>). Removing the
    /// dockable from <c>VisibleDockables</c> does not propagate back to the <see cref="WorkspacePanes"/>
    /// <c>ItemsSource</c>, so the pane must be removed here explicitly. Idempotent: no-op if the pane
    /// was already removed (e.g. via <see cref="CloseWorkspaceCommand"/>).
    /// </summary>
    internal void OnWorkspacePaneDockableClosed(WorkspacePaneDocument paneDoc)
        => _ = this.RemoveWorkspacePaneAsync(paneDoc.WorkspacePane);

    private async Task InitializeProfileAsync()
    {
        var profile = await this.profileStore.GetOrInitializeProfileAsync();
        this.ApplyProfile(profile);
    }

    internal async Task SetThemeAsync(
        string themeName)
    {
        var updatedProfile = await this.profileStore.ChangeProfileAsync(
            profile => profile with
            {
                Theme = ProfileThemeSettings.ForName(themeName),
            });
        this.ApplyProfile(updatedProfile);
    }

    private async Task SetDebuggingAsync(
        bool debugging)
    {
        var updatedProfile = await this.profileStore.ChangeProfileAsync(
            profile => profile with
            {
                Debugging = debugging,
            });
        this.ApplyProfile(updatedProfile);
    }

    private void ApplyProfile(
        ProfileSettings profile)
    {
        this.suppressThemeSelectionChange = true;
        this.SetProperty(ref this.selectedThemeName, profile.Theme.Name, nameof(this.SelectedThemeName));
        this.suppressThemeSelectionChange = false;

        var wrappedProfile = new Profile(profile);
        if (!this.SetProperty(ref this.currentProfile, wrappedProfile, nameof(this.CurrentProfile)))
        {
            this.ApplyThemeResources(profile.Theme);
            this.ApplyThemeVariant(profile.Theme.Name);
            this.RaisePropertyChanged(nameof(this.IsDebuggingEnabled));
            this.RaisePropertyChanged(nameof(this.IsDebuggingDisabled));
            this.RaisePropertyChanged(nameof(this.HasStickyParentContext));
            return;
        }

        this.ApplyThemeResources(profile.Theme);
        this.ApplyThemeVariant(profile.Theme.Name);
        this.RaisePropertyChanged(nameof(this.IsDebuggingEnabled));
        this.RaisePropertyChanged(nameof(this.IsDebuggingDisabled));
        this.RaisePropertyChanged(nameof(this.HasStickyParentContext));
    }

    private void ApplyThemeVariant(
        string themeName)
    {
        Application.Current!.RequestedThemeVariant = themeName.ToLowerInvariant() switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }

    private void ApplyThemeResources(
        ProfileThemeSettings theme)
    {
        var resources = Application.Current!.Resources;

        // Font and class typography keys are user-customizable per-profile,
        // so they are written to the flat dict (correctly overriding theme defaults).
        // Theme-variant keys (Surface.*, Class.*.Foreground) are NOT written here;
        // they resolve through ThemeDictionaries (Light.axaml / Dark.axaml) so that
        // PopupRoot and secondary windows update correctly on theme switch.
        SetResource(resources, "Theme.FontFamily", new FontFamily(theme.Fonts.BaseFamily));
        SetResource(resources, "Theme.FontSize.Base", theme.Fonts.BaseSize * theme.Fonts.GlobalScale.Value);

        var classNames = new[] { "normal", "heading", "section-title", "caption", "muted", "accent" };
        foreach (var className in classNames)
        {
            this.ApplyClassResources(resources, className, theme.Classes.GetClass(className), theme);
        }
    }

    private void ApplyClassResources(
        Avalonia.Controls.IResourceDictionary resources,
        string className,
        ProfileThemeClass themeClass,
        ProfileThemeSettings theme)
    {
        SetResource(resources, $"Theme.Class.{className}.Opacity", themeClass.Opacity);
        SetResource(
            resources,
            $"Theme.Class.{className}.FontSize",
            theme.Fonts.BaseSize * theme.Fonts.GlobalScale.Value * themeClass.FontScale.Value);
        SetResource(resources, $"Theme.Class.{className}.FontWeight", ParseFontWeight(themeClass.FontWeight));
    }

    private static void SetBrushResource(
        Avalonia.Controls.IResourceDictionary resources,
        string key,
        string colorHex)
    {
        SetResource(resources, key, new SolidColorBrush(Color.Parse(colorHex)));
    }

    private static void SetResource(
        Avalonia.Controls.IResourceDictionary resources,
        string key,
        object value)
    {
        resources[key] = value;
    }

    private static FontWeight ParseFontWeight(
        string fontWeight)
    {
        return fontWeight switch
        {
            "Bold" => FontWeight.Bold,
            "SemiBold" => FontWeight.SemiBold,
            "Medium" => FontWeight.Medium,
            "Light" => FontWeight.Light,
            _ => FontWeight.Normal,
        };
    }

    private static bool ReadDebuggingParameter(
        object? parameter)
    {
        return parameter switch
        {
            bool boolParameter => boolParameter,
            string stringParameter => bool.TryParse(stringParameter, out var parsed) && parsed,
            _ => false,
        };
    }

    private WorkspacePaneViewModel CreatePlaceholderWorkspacePane(
        string paneId,
        string displayName,
        RelayCommand? closeCommand = null)
    {
        using var document = JsonDocument.Parse(
            $$"""
            {
              "entity-id": "00000000-0000-0000-0000-000000000000",
              "entity-types": ["entity", "workspace"],
              "display-name": "{{displayName}}"
            }
            """);

        var entity = new SubscribedEntityViewModel(
            new EntitySnapshot
            {
                EntityId = new EntityId(Guid.Empty),
                ModifiedTime = new Timestamp(DateTimeOffset.UnixEpoch, "0"),
                Data = document.RootElement.Clone(),
                Relationships = Array.Empty<EntitySnapshot>(),
            });
        return new WorkspacePaneViewModel(
            entity, paneId, closeCommand, environment: this.GetWorkspacePaneEnvironment());
    }

    private void InitializeTopLevelViews()
    {
        var existingSelectionId = this.SelectedTopLevelView?.Id;
        var nextViews = new List<ViewDefinitionViewModel>();
        if (this.mainNavigationView?.Snapshot.Data is JsonElement mainViewData
            && mainViewData.TryGetProperty("sub-views", out var subViews)
            && subViews.ValueKind == JsonValueKind.Array)
        {
            foreach (var subView in subViews.EnumerateArray())
            {
                if (!this.EntityBroker.TryGetReferencedEntity(subView, "view-entity-id", out var viewEntity)
                    || viewEntity is null)
                {
                    continue;
                }

                nextViews.Add(CreateTopLevelView(viewEntity));
            }
        }

        nextViews.Add(
            new ViewDefinitionViewModel
            {
                Id = "entity-browser",
                Title = "Entity Browser",
                Description = "Dedicated browser/search (not view-driven).",
                IconGlyph = "⌕",
                IsEntityBrowser = true,
            });

        this.TopLevelViews.Clear();
        foreach (var viewDefinition in nextViews)
        {
            this.TopLevelViews.Add(viewDefinition);
        }

        if (this.TopLevelViews.Count == 0)
        {
            this.TopLevelViews.Add(EmptyView);
        }

        this.SelectedTopLevelView = this.TopLevelViews.FirstOrDefault(
            view => string.Equals(view.Id, existingSelectionId, StringComparison.Ordinal))
            ?? this.TopLevelViews[0];
    }

    private static ViewDefinitionViewModel CreateTopLevelView(
        SubscribedEntityViewModel viewEntity)
    {
        var title = "View";
        var description = "Repository view";
        if (viewEntity.Snapshot.Data is JsonElement viewData)
        {
            title = ReadLocalString(viewData, "title")
                ?? ReadLocalString(viewData, "display-name")
                ?? title;
            description = ReadPrimaryName(viewData) ?? description;
        }

        return new ViewDefinitionViewModel
        {
            Id = viewEntity.EntityId.ToString(),
            Title = title,
            Description = description,
            IconGlyph = "◻",
            ViewEntity = viewEntity,
        };
    }

    private async Task ApplySelectedViewAsync()
    {
        var next = new ViewPopulationViewModel(this.expandedEntityIds);
        var previous = this.currentPopulation;
        this.CurrentViewPopulation = next;

        await previous.DisposeAsync();

        await this.PopulateViewAsync(next, this.selectedTopLevelView ?? EmptyView);
    }

    /// <summary>
    /// Rebinds a query-populated view in place — reusing the same <see cref="ViewPopulationViewModel"/>
    /// instead of disposing and recreating it — when a live query's membership changes. This is the
    /// live counterpart to navigate-away-and-back: the query subscription's results already reflect the
    /// change, so the view's entities are rebuilt from them without a full re-navigation.
    /// </summary>
    private async Task RebindPopulationAsync(ViewPopulationViewModel population)
    {
        // A population that is no longer current (already replaced by a navigation) must not resurrect
        // itself; only the displayed population rebinds.
        if (population.CancellationToken.IsCancellationRequested)
        {
            return;
        }

        await this.UpdateSelectedViewIncrementallyAsync(
            changedEntityIds: null,
            hasQueryMembershipChanges: true,
            targetPopulation: population,
            view: this.GetViewForPopulation(population));
    }

    private ViewDefinitionViewModel? GetViewForPopulation(ViewPopulationViewModel population) =>
        ReferenceEquals(this.currentPopulation, population)
            ? this.selectedTopLevelView
            : this.WorkspacePanes.SelectMany(static pane => pane.Tabs)
                .OfType<ViewWorkspaceTabViewModel>()
                .FirstOrDefault(tab => ReferenceEquals(tab.Population, population))?.Definition;

    private async Task UpdateSelectedViewIncrementallyAsync(
        IReadOnlyCollection<EntityId>? changedEntityIds,
        bool hasQueryMembershipChanges,
        ViewPopulationViewModel? targetPopulation = null,
        ViewDefinitionViewModel? view = null)
    {
        // The broker raises Changed on a thread-pool thread (its refresh pipeline awaits with
        // ConfigureAwait(false)), so this reconcile can otherwise mutate view models and the broker's
        // canonical entity map off the UI thread while the broker applies its own snapshot updates on the
        // UI thread. Those concurrent mutations produced a preserved-reference item that intermittently
        // never observed a later rename. Marshal the whole reconcile onto the UI thread so every view-model
        // and entity mutation is serialized with the broker's UI-thread updates.
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(
                () => this.UpdateSelectedViewIncrementallyAsync(
                    changedEntityIds,
                    hasQueryMembershipChanges,
                    targetPopulation,
                    view));
            return;
        }

        var population = targetPopulation ?? this.currentPopulation;
        view ??= this.GetViewForPopulation(population);
        if (view is null || view.IsEntityBrowser)
        {
            return;
        }

        try
        {
            await population.ReconcileGate.WaitAsync(population.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await this.ReconcileViewPopulationAsync(
                population, view, changedEntityIds, hasQueryMembershipChanges);
        }
        catch (OperationCanceledException) when (
            population.CancellationToken.IsCancellationRequested || this.lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            population.ReconcileGate.Release();
        }
    }

    private async Task ReconcileViewPopulationAsync(
        ViewPopulationViewModel population,
        ViewDefinitionViewModel view,
        IReadOnlyCollection<EntityId>? changedEntityIds,
        bool hasQueryMembershipChanges)
    {
        if (population.CancellationToken.IsCancellationRequested
            || (!ReferenceEquals(this.currentPopulation, population)
                && this.GetViewForPopulation(population) is null))
        {
            return;
        }

        if (view.ViewEntity is { } viewEntity
            && changedEntityIds?.Contains(viewEntity.EntityId) == true)
        {
            var latest = this.entityBroker?.GetEntity(viewEntity.EntityId);
            if (latest is not null && !ReferenceEquals(latest, viewEntity))
            {
                viewEntity.UpdateSnapshot(latest.Snapshot);
            }
            hasQueryMembershipChanges = true;
        }
        if (!hasQueryMembershipChanges)
        {
            this.RefreshPopulationEntityData(
                population,
                changedEntityIds?.Select(static id => id.ToString()).ToHashSet(StringComparer.Ordinal));
            return;
        }

        var candidate = new ViewPopulationViewModel(population.ExpandedEntityIds);
        try
        {
            await this.PopulateViewAsync(candidate, view,
                () => this.RebindPopulationAsync(population), population);

            if (population.CancellationToken.IsCancellationRequested
                || this.lifetime.IsCancellationRequested
                || (!ReferenceEquals(this.currentPopulation, population)
                    && this.GetViewForPopulation(population) is null))
            {
                return;
            }

            await this.ReconcilePopulationInPlaceAsync(population, candidate);
            population.AdoptSubscriptions(candidate);
        }
        finally
        {
            await candidate.DisposeAsync();
        }
    }

    private void RefreshPopulationEntityData(
        ViewPopulationViewModel population,
        HashSet<string>? changedEntityIds)
    {
        foreach (var entity in population.Entities)
        {
            if (changedEntityIds is not null
                && changedEntityIds.Count > 0
                && !changedEntityIds.Contains(entity.EntityId))
            {
                continue;
            }

            // A data-only update is applied by the broker to the canonical SubscribedEntityViewModel it
            // tracks for the id. If an earlier in-place reconcile left this reused view entity wired to a
            // different instance, RefreshFromEntity alone would observe stale data. Pull the broker's
            // canonical (authoritative, latest) snapshot forward and adopt the reused instance as canonical
            // so this and every future update reach the instance the UI is observing.
            var canonical = this.entityBroker?.GetEntity(entity.Entity.EntityId);
            if (canonical is not null && !ReferenceEquals(canonical, entity.Entity))
            {
                entity.Entity.UpdateSnapshot(canonical.Snapshot);
                this.entityBroker!.AdoptCanonicalEntity(entity.Entity);
            }

            this.ProjectEntityBadges(entity.Entity);
            entity.RefreshFromEntity();
        }
    }

    private async Task ReconcilePopulationInPlaceAsync(
        ViewPopulationViewModel population,
        ViewPopulationViewModel candidate)
    {
        var previousEntities = population.Entities.ToArray();
        var existingByEntityId = population.Entities
            .GroupBy(static entity => entity.EntityId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        var desiredEntities = new List<ViewEntityViewModel>();
        var desiredRoots = new List<ViewEntityViewModel>();

        foreach (var candidateRoot in candidate.RootEntities)
        {
            var resolvedRoot = this.ResolveOrReuseViewEntity(candidateRoot, existingByEntityId);
            desiredRoots.Add(resolvedRoot);
            this.ReconcileNodeChildren(resolvedRoot, candidateRoot, existingByEntityId, desiredEntities);
        }

        ObservableCollectionReconciler.Merge(population.RootEntities, desiredRoots, static entity => entity.EntityId);
        ObservableCollectionReconciler.Merge(population.Entities, desiredEntities, static entity => entity.EntityId);
        foreach (var removed in previousEntities.Concat(candidate.Entities).Except(desiredEntities))
        {
            await removed.DisposeAsync();
        }
        candidate.Entities.Clear();
        population.ReapplyFindAfterAssembly();
    }

    private void ReconcileNodeChildren(
        ViewEntityViewModel targetNode,
        ViewEntityViewModel candidateNode,
        Dictionary<string, ViewEntityViewModel> existingByEntityId,
        List<ViewEntityViewModel> desiredEntities)
    {
        desiredEntities.Add(targetNode);
        var desiredChildren = new List<ViewEntityViewModel>();
        foreach (var candidateChild in candidateNode.Children)
        {
            var resolvedChild = this.ResolveOrReuseViewEntity(candidateChild, existingByEntityId);
            desiredChildren.Add(resolvedChild);
            this.ReconcileNodeChildren(resolvedChild, candidateChild, existingByEntityId, desiredEntities);
        }

        ObservableCollectionReconciler.Merge(targetNode.Children, desiredChildren, static entity => entity.EntityId);
        targetNode.HasTraversedChildren = desiredChildren.Count > 0;
    }

    private ViewEntityViewModel ResolveOrReuseViewEntity(
        ViewEntityViewModel candidate,
        Dictionary<string, ViewEntityViewModel> existingByEntityId)
    {
        if (!existingByEntityId.TryGetValue(candidate.EntityId, out var existing))
        {
            this.ProjectEntityBadges(candidate.Entity);
            candidate.RefreshFromEntity();
            return candidate;
        }

        if (!ReferenceEquals(existing.Entity, candidate.Entity))
        {
            // The candidate came from a fresh query that produced a different SubscribedEntityViewModel
            // instance for this entity id than the one the reused view model is wired to. Copying the
            // candidate's snapshot is unsafe: a reconcile can be raised from a query captured before a
            // more recent data-only update, so the candidate may be staler than the entity the UI is
            // already showing and blindly copying it would regress the display. Pull the broker's
            // canonical (authoritative, latest) snapshot instead, then re-register the reused instance
            // as canonical so every future update targets the instance the UI is actually observing.
            var canonical = this.entityBroker?.GetEntity(existing.Entity.EntityId);
            var freshest = canonical ?? candidate.Entity;
            if (!ReferenceEquals(freshest, existing.Entity))
            {
                existing.Entity.UpdateSnapshot(freshest.Snapshot);
            }

            this.entityBroker?.AdoptCanonicalEntity(existing.Entity);
        }

        this.ProjectEntityBadges(existing.Entity);
        existing.RefreshFromEntity();
        this.RegisterCardNode(existing.Entity, existing.EntityCardNode);
        return existing;
    }

    private async Task PopulateViewAsync(
        ViewPopulationViewModel next,
        ViewDefinitionViewModel selectedView,
        Func<Task>? onResultsChanged = null,
        ViewPopulationViewModel? subscriptionOwner = null)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            this.lifetime.Token,
            next.CancellationToken,
            (subscriptionOwner ?? next).CancellationToken);
        var cancellationToken = cancellation.Token;
        this.lifetime.Token.ThrowIfCancellationRequested();
        var isLeftView = ReferenceEquals(next, this.currentPopulation);
        if (string.Equals(selectedView.Id, EmptyView.Id, StringComparison.Ordinal))
        {
            if (isLeftView) this.StickyParentContextText = string.Empty;
            return;
        }

        if (cancellationToken.IsCancellationRequested) return;

        if (selectedView.IsEntityBrowser)
        {
            await this.OpenEntityBrowserTabAsync();
            if (isLeftView) this.StickyParentContextText = string.Empty;
            return;
        }

        if (cancellationToken.IsCancellationRequested) return;

        if (selectedView.ViewEntity is not SubscribedEntityViewModel selectedViewEntity)
        {
            if (isLeftView) this.StickyParentContextText = selectedView.Title;
            return;
        }

        if (selectedViewEntity.Snapshot.Data is not JsonElement selectedViewData)
        {
            if (isLeftView) this.StickyParentContextText = selectedView.Title;
            return;
        }

        var associatedNoteEntity = await this.LoadAssociatedViewNoteAsync(next, selectedViewData, cancellationToken);
        if (cancellationToken.IsCancellationRequested) return;

        if (associatedNoteEntity is not null)
        {
            var viewEntity = await this.CreateViewEntityViewModelAsync(next, associatedNoteEntity, indentLevel: 0, isParentContext: true, cancellationToken: cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                await viewEntity.DisposeAsync();
                return;
            }
            next.Entities.Add(viewEntity);
            next.RootEntities.Add(viewEntity);
        }

        await this.LoadSubViewEntitiesAsync(selectedViewData, cancellationToken);

        if (cancellationToken.IsCancellationRequested) return;

        if (selectedViewData.TryGetProperty("sub-views", out var subViews)
            && subViews.ValueKind == JsonValueKind.Array)
        {
            foreach (var subView in subViews.EnumerateArray())
            {
                if (cancellationToken.IsCancellationRequested) return;

                if (this.EntityBroker.TryGetReferencedEntity(subView, "view-entity-id", out var subViewEntity)
                    && subViewEntity is not null)
                {
                    var viewEntity = await this.CreateViewEntityViewModelAsync(next, subViewEntity, indentLevel: 0, cancellationToken: cancellationToken);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        await viewEntity.DisposeAsync();
                        return;
                    }
                    next.Entities.Add(viewEntity);
                    next.RootEntities.Add(viewEntity);
                    continue;
                }

                if (TryReadSubViewGetRequest(subView, this.interestCatalog, out var getRequest))
                {
                    var getEntities = await this.LoadGetSubViewEntitiesAsync(next, getRequest, cancellationToken);
                    if (cancellationToken.IsCancellationRequested) return;
                    await this.AddSubViewEntitiesWithHierarchyAsync(next, getEntities, cancellationToken);
                    if (cancellationToken.IsCancellationRequested) return;
                    continue;
                }

                if (TryReadSubViewQueryRequest(subView, this.interestCatalog, out var queryRequest))
                {
                    var queryEntities = await this.LoadQuerySubViewEntitiesAsync(
                        next, queryRequest, onResultsChanged ?? (() => this.RebindPopulationAsync(next)),
                        subscriptionOwner, cancellationToken);
                    if (cancellationToken.IsCancellationRequested) return;
                    await this.AddSubViewEntitiesWithHierarchyAsync(next, queryEntities, cancellationToken);
                    if (cancellationToken.IsCancellationRequested) return;
                }
            }
        }

        if (cancellationToken.IsCancellationRequested) return;

        if (isLeftView) this.StickyParentContextText = $"Parent Context: {selectedView.Title}";
    }

    private async Task LoadSubViewEntitiesAsync(
        JsonElement viewData,
        CancellationToken cancellationToken)
    {
        if (!viewData.TryGetProperty("sub-views", out var subViews)
            || subViews.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var requests = new List<GetEntityRequest>();
        foreach (var subView in subViews.EnumerateArray())
        {
            if (TryReadEntityRequest(subView, "view-entity-id", out var request))
            {
                requests.Add(request);
            }
        }

        if (requests.Count == 0)
        {
            return;
        }

        await this.EntityBroker!.GetEntitiesAsync(requests, cancellationToken);
    }

    private async Task<IReadOnlyList<SubscribedEntityViewModel>> LoadGetSubViewEntitiesAsync(
        ViewPopulationViewModel population,
        GetRequest getRequest,
        CancellationToken cancellationToken)
    {
        var subscribedGet = await this.EntityBroker.SubscribeGetAsync(getRequest, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        population.AddGetSubscription(subscribedGet);

        if (subscribedGet.Results.Count == 0)
        {
            return Array.Empty<SubscribedEntityViewModel>();
        }

        return subscribedGet.Results.ToArray();
    }

    private async Task<IReadOnlyList<SubscribedEntityViewModel>> LoadQuerySubViewEntitiesAsync(
        ViewPopulationViewModel population,
        QueryRequest queryRequest,
        Func<Task> onResultsChanged,
        ViewPopulationViewModel? subscriptionOwner,
        CancellationToken cancellationToken)
    {
        // Exclude not-interesting targets at the query level (via a join) unless the user opts to show
        // hidden items.
        var effectiveQuery = this.ShowHiddenItems
            ? queryRequest
            : NotInterestingQuery.ExcludingNotInteresting(queryRequest);

        // The interest-relationship augmentation is performed by TryReadSubViewQueryRequest itself so
        // every view (query, get, or get-entity) always requests every interest relationship type. No
        // additional WithInterestRelationships call is needed here.
        var subscribedQuery = await this.EntityBroker.SubscribeQueryAsync(effectiveQuery, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        population.AddQuerySubscription(subscribedQuery, onResultsChanged, subscriptionOwner);

        if (subscribedQuery.Results.Count == 0)
        {
            return Array.Empty<SubscribedEntityViewModel>();
        }

        return subscribedQuery.Results.ToArray();
    }

    /// <summary>
    /// Merges the JSON-declared <c>relationships-to-return</c> collection with the interest catalog's
    /// interest relationship types (plus <c>related</c>) so every view can display and toggle every
    /// interest, not only those named in the view JSON. Shared with <see cref="WithInterestRelationships"/>
    /// so both the query sub-view path and the get / get-entity view-definition builders produce the
    /// same relationship-type coverage.
    /// </summary>
    internal static IReadOnlyCollection<GetRelationshipRequest> MergeInterestRelationships(
        IReadOnlyCollection<GetRelationshipRequest>? existing,
        InterestCatalog? catalog)
    {
        var merged = new List<GetRelationshipRequest>(existing ?? []);
        merged.Add(new GetRelationshipRequest { RelationshipTypeNames = new RelationshipTypeNameSet(["related"]) });
        if (catalog is { InterestTypeNames.Count: > 0 } validCatalog)
        {
            merged.Add(new GetRelationshipRequest
            {
                RelationshipTypeNames = new RelationshipTypeNameSet([.. validCatalog.InterestTypeNames]),
            });
        }

        return merged;
    }

    internal static QueryRequest WithInterestRelationships(QueryRequest query, InterestCatalog? catalog)
    {
        return query with
        {
            RelationshipsToReturn = MergeInterestRelationships(query.RelationshipsToReturn, catalog),
        };
    }

    private async Task<SubscribedEntityViewModel?> LoadAssociatedViewNoteAsync(
        ViewPopulationViewModel population,
        JsonElement selectedViewData,
        CancellationToken cancellationToken)
    {
        if (!TryReadPrimaryEntityName(selectedViewData, out var selectedViewName))
        {
            return null;
        }

        var noteSubscription = await this.EntityBroker.SubscribeGetAsync(
            new GetRequest
            {
                Entities =
                [
                    new GetEntityRequest
                    {
                        EntityName = selectedViewName,
                        EntityTypeNames = new EntityTypeNameSet(["note"]),
                    },
                ],
                Timestamps = [null],
            },
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        population.AddGetSubscription(noteSubscription);
        return noteSubscription.Results.FirstOrDefault();
    }

    private bool CanActivateShortcut(
        object? parameter)
    {
        return parameter is EntityShortcutViewModel entityShortcut
            && entityShortcut.IsEnabled;
    }

    private async Task OnActivateShortcutAsync(
        object? parameter)
    {
        if (parameter is not EntityShortcutViewModel entityShortcut)
        {
            return;
        }

        entityShortcut.IsEnabled = false;
        this.ActivateShortcutCommand.RaiseCanExecuteChanged();
        try
        {
            await entityShortcut.HandleAsync(this);
        }
        finally
        {
            entityShortcut.IsEnabled = true;
            this.ActivateShortcutCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// Invoked when an entity card is clicked. Resolves the clicked entity and runs the
    /// (unregistered) <see cref="EntityClickShortcutHandler"/>, which opens configured entity types.
    /// </summary>
    public Task<bool> ActivateEntityClickAsync(SubscribedEntityViewModel entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return this.entityClickShortcutHandler is { } handler
            ? handler.Handle(this, Shortcut.Open, entity)
            : Task.FromResult(false);
    }

    /// <summary>
    /// Opens the entity with the supplied id (used to navigate from a rendered entity-reference field,
    /// for example a relationship's participants).
    /// </summary>
    public async Task OpenEntityByIdAsync(string entityId)
    {
        if (this.entityBroker is null || string.IsNullOrWhiteSpace(entityId))
        {
            return;
        }

        EntityId id;
        try
        {
            id = new EntityId(entityId);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return;
        }

        var entities = await this.entityBroker.GetEntitiesAsync(new[] { id });
        var entity = entities.FirstOrDefault(candidate => candidate.EntityId == id) ?? entities.FirstOrDefault();
        if (entity is not null)
        {
            await this.ActivateEntityClickAsync(entity);
        }
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SubscribedEntityViewModel, EntityListNodeViewModel> cardNodesByEntity = new();

    /// <summary>
    /// Registers the card node that renders the supplied entity. Retained so card nodes can be
    /// looked up by entity when needed.
    /// </summary>
    public void RegisterCardNode(SubscribedEntityViewModel entity, EntityListNodeViewModel cardNode)
    {
        this.cardNodesByEntity.AddOrUpdate(entity, cardNode);
    }

    internal void UnregisterCardNode(SubscribedEntityViewModel entity, EntityListNodeViewModel cardNode)
    {
        if (this.cardNodesByEntity.TryGetValue(entity, out var registered)
            && ReferenceEquals(registered, cardNode))
        {
            this.cardNodesByEntity.Remove(entity);
        }
    }

    /// <summary>Finds the card node currently rendering the supplied entity, if any.</summary>
    public EntityListNodeViewModel? FindCardNode(SubscribedEntityViewModel entity)
    {
        return this.cardNodesByEntity.TryGetValue(entity, out var cardNode) ? cardNode : null;
    }

    private async Task OnActivateEntityClickAsync(
        object? parameter)
    {
        var entity = parameter switch
        {
            ViewEntityViewModel viewEntity => viewEntity.Entity,
            SubscribedEntityViewModel subscribedEntity => subscribedEntity,
            _ => null,
        };

        if (entity is null)
        {
            return;
        }

        await this.ActivateEntityClickAsync(entity);
    }

    /// <summary>
    /// Toggles an interest on or off for an entity when its badge glyph is clicked: removes the
    /// existing interest relationship of that type targeting the entity, or creates one (targeting the
    /// entity, by the current user) when none exists.
    /// </summary>
    private async Task<ViewEntityViewModel> CreateViewEntityViewModelAsync(
        ViewPopulationViewModel population,
        SubscribedEntityViewModel entity,
        int indentLevel,
        bool isExpanded = true,
        bool isParentContext = false,
        CancellationToken cancellationToken = default)
    {
        this.ProjectEntityBadges(entity);

        // Project the entity's annotated status fields into colored status badges. Discovery is
        // asynchronous (each field's status annotation is resolved through the schema), so the badges
        // arrive after the card is created and populate the entity's observable status-badge model.
        _ = this.PopulateStatusBadgesAsync(entity);

        var vm = new ViewEntityViewModel(
            entity,
            this,
            this.shortcutManager,
            indentLevel,
            isExpanded: population.ExpandedEntityIds.TryGetValue(entity.EntityId.ToString(), out var storedExpanded) ? storedExpanded : isExpanded,
            isParentContext: isParentContext,
            fieldEditorFactory: this.fieldEditorFactory);
        var initialized = false;
        try
        {
            await vm.InitializeAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            initialized = true;
        }
        finally
        {
            if (!initialized)
            {
                await vm.DisposeAsync();
            }
        }

        // Persist expansion state changes; the tree template shows/hides cached children locally.
        var entityIdStr = entity.EntityId.ToString();
        vm.PropertyChanged += (sender, e) =>
        {
            if (string.Equals(e.PropertyName, nameof(ViewEntityViewModel.IsExpanded), StringComparison.Ordinal)
                && sender is ViewEntityViewModel toggled)
            {
                population.ExpandedEntityIds[entityIdStr] = toggled.IsExpanded;
            }
        };

        return vm;
    }

    internal void ProjectEntityBadges(SubscribedEntityViewModel entity)
    {
        if (this.interestCatalog is not { } interestCatalog
            || this.entityTypeCatalog is not { } entityTypeCatalog
            || this.entityBroker is not { } broker)
        {
            return;
        }

        var session = broker.EntityRepository.WorkspaceEntitySession;
        var userId = session.UserEntityId;
        var profileId = session.UserComputerProfileEntityId;
        entity.Badges.SetBadges(InterestBadgeProjector.Project(interestCatalog, entityTypeCatalog, entity.Snapshot, userId, profileId));
    }

    /// <summary>
    /// Asynchronously builds the entity's status badges (one per annotated status field across its
    /// entity types) and applies them to the entity's status-badge model. Resolving the schema for
    /// each field is asynchronous, so this runs after the card is created; the badges flow to the card
    /// through the entity's observable status-badge model.
    /// </summary>
    private async Task PopulateStatusBadgesAsync(
        SubscribedEntityViewModel entity)
    {
        if (this.fieldEditorFactory is not { } fieldEditorFactory
            || entity.Snapshot.Data is not JsonElement entityData
            || entityData.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var statusBadges = await fieldEditorFactory
            .BuildStatusBadgesAsync(entityData)
            .ConfigureAwait(true);

        entity.StatusBadges.SetBadges(statusBadges);
    }

    /// <summary>
    /// Adds a sub-view's root entities to the view, assembling each entity's declared hierarchy
    /// (related members grouped under contextual parents) and flattening it depth-first into the
    /// indented entity list. Entities whose types declare no traversals render flat (indent 0).
    /// </summary>
    private async Task AddSubViewEntitiesWithHierarchyAsync(
        ViewPopulationViewModel population,
        IReadOnlyList<SubscribedEntityViewModel> rootEntities,
        CancellationToken cancellationToken)
    {
        var hierarchy = await new ViewHierarchyAssembler(this.EntityBroker).AssembleAsync(rootEntities, cancellationToken);
        foreach (var node in hierarchy)
        {
            if (cancellationToken.IsCancellationRequested) return;
            await this.AddHierarchyNodeAsync(population, node, indentLevel: 0, cancellationToken: cancellationToken);
        }

        population.ReapplyFindAfterAssembly();
    }

    private async Task AddHierarchyNodeAsync(
        ViewPopulationViewModel population,
        ViewHierarchyNode node,
        int indentLevel,
        ViewEntityViewModel? parent = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return;
        ViewEntityViewModel? vm = null;
        if (!node.IsAncestorGroup)
        {
            vm = await this.CreateViewEntityViewModelAsync(population, node.Entity!, indentLevel, isExpanded: node.IsExpanded, cancellationToken: cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                await vm.DisposeAsync();
                return;
            }
            if (node.Children.Count > 0)
            {
                vm.HasTraversedChildren = true;
            }

            if (parent is null)
            {
                population.Entities.Add(vm);
                population.RootEntities.Add(vm);
            }
            else
            {
                population.Entities.Add(vm);
                parent.AddChild(vm);
            }
        }

        if (vm is null || node.Children.Count > 0)
        {
            foreach (var child in node.Children)
            {
                await this.AddHierarchyNodeAsync(population, child, indentLevel + 1, vm ?? parent, cancellationToken);
            }
        }
    }

    private async void OnRefreshTick(
        object? sender,
        EventArgs e)
    {
        await this.RefreshOnceAsync(() => this.EntityBroker.RefreshAsync());
    }

    /// <summary>
    /// Runs a single entity refresh, swallowing the connectivity failures that a periodic refresh must
    /// tolerate. The refresh runs from an <c>async void</c> timer tick, so an escaping exception would
    /// crash the app: a cancelled refresh (shutdown/teardown) is ignored, and a
    /// <see cref="WebDataAccessRequestException"/> (dropped tunnel, stale relay answering 404/503, server
    /// 5xx) is surfaced as a client connectivity error instead. Any other exception still propagates so
    /// genuine bugs are not hidden.
    /// </summary>
    internal async Task RefreshOnceAsync(Func<Task> refresh)
    {
        try
        {
            await refresh();
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebDataAccessRequestException exception)
        {
            this.ConnectionStatus?.RecordClientConnectivityError(exception);
        }
    }

    private void OnEntityBrokerChanged(
        object? sender,
        EntityBrokerChangedEventArgs e)
    {
        var navigationEntityChanged = this.mainNavigationView is not null
            && e.ChangedEntityIds.Contains(this.mainNavigationView.EntityId);

        if (navigationEntityChanged)
        {
            this.InitializeTopLevelViews();
        }

        if (navigationEntityChanged || e.HasQueryMembershipChanges || e.ChangedEntityIds.Count > 0)
        {
            _ = this.UpdateSelectedViewIncrementallyAsync(
                e.ChangedEntityIds,
                e.HasQueryMembershipChanges);
            _ = this.RefreshViewTabsAsync(e.ChangedEntityIds, e.HasQueryMembershipChanges);
        }
    }

    private async Task RefreshViewTabsAsync(
        IReadOnlyCollection<EntityId>? changedEntityIds,
        bool hasQueryMembershipChanges)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(
                () => this.RefreshViewTabsAsync(changedEntityIds, hasQueryMembershipChanges));
            return;
        }

        foreach (var tab in this.WorkspacePanes.SelectMany(static pane => pane.Tabs)
            .OfType<ViewWorkspaceTabViewModel>().ToArray())
        {
            _ = this.UpdateSelectedViewIncrementallyAsync(
                changedEntityIds, hasQueryMembershipChanges, tab.Population, tab.Definition);
        }
    }

    private void OnInterestCatalogChanged(object? sender, EventArgs e)
    {
        _ = this.UpdateSelectedViewIncrementallyAsync(
            changedEntityIds: null,
            hasQueryMembershipChanges: false);
    }

    private void OnEntityTypeCatalogChanged(object? sender, EventArgs e)
    {
        _ = this.UpdateSelectedViewIncrementallyAsync(
            changedEntityIds: null,
            hasQueryMembershipChanges: false);
    }

    internal async Task OpenWorkspaceAsync(
        GetEntityRequest workspaceRequest,
        bool awaitPopulation = false)
    {
        this.lifetime.Token.ThrowIfCancellationRequested();
        var (loadingWorkspacePane, alreadyOpening) = this.GetOrCreateLoadingWorkspacePane(workspaceRequest);
        this.SelectedWorkspacePane = loadingWorkspacePane;

        // If a load for this same workspace request is already in progress, ignore the
        // duplicate open request so the workspace is only opened once (see issue #23).
        if (alreadyOpening)
        {
            return;
        }

        var workspaceSnapshot = await this.LoadSingleEntitySnapshotAsync(workspaceRequest);
        this.lifetime.Token.ThrowIfCancellationRequested();
        if (workspaceSnapshot?.Data is not JsonElement workspaceData)
        {
            this.DismissLoadingPane(loadingWorkspacePane);
            return;
        }

        // Check if workspace is already open
        var existingWorkspace = this.WorkspacePanes.FirstOrDefault(
            pane => string.Equals(pane.Id, workspaceSnapshot.EntityId.ToString(), StringComparison.Ordinal));
        if (existingWorkspace is not null)
        {
            if (this.WorkspacePanes.Contains(loadingWorkspacePane))
            {
                this.WorkspacePanes.Remove(loadingWorkspacePane);
            }

            this.SelectedWorkspacePane = existingWorkspace;
            // Activate the workspace document in the dock
            if (this.Layout is not null)
            {
                var workspacesDock = FindDocumentDock(this.Layout);
                var existingDocument = workspacesDock?.VisibleDockables
                    ?.OfType<WorkspacePaneDocument>()
                    .FirstOrDefault(doc => doc.WorkspacePane == existingWorkspace);
                if (existingDocument is not null)
                {
                    this.dockFactory.SetActiveDockable(existingDocument);
                }
            }
            return;
        }

        // Fetch just the workspace entity to build the skeleton pane
        var workspaceEntities = await this.EntityBroker!.GetEntitiesAsync([workspaceRequest], this.lifetime.Token);
        this.lifetime.Token.ThrowIfCancellationRequested();
        var workspaceEntity = workspaceEntities.FirstOrDefault(e => e.EntityId == workspaceSnapshot.EntityId);
        if (workspaceEntity is null)
        {
            this.DismissLoadingPane(loadingWorkspacePane);
            return;
        }

        // Phase 1: create skeleton workspace pane and show it immediately
        var workspacePane = new WorkspacePaneViewModel(workspaceEntity, null, this.CloseWorkspaceCommand, this.SaveWorkspacePaneAsync, environment: this.GetWorkspacePaneEnvironment());
        workspacePane.ContentLayout = this.dockFactory.CreateWorkspaceContentLayout(workspacePane);
        this.SubscribeToInnerDockChanges(workspacePane);

        var loadingPaneIndex = this.WorkspacePanes.IndexOf(loadingWorkspacePane);
        if (loadingPaneIndex >= 0)
        {
            this.WorkspacePanes[loadingPaneIndex] = workspacePane;
        }
        else
        {
            this.WorkspacePanes.Add(workspacePane);
        }

        this.AddWorkspacePaneToDock(workspacePane);
        this.SelectedWorkspacePane = workspacePane;

        // Phase 2: populate tabs asynchronously (fire and forget)
        var populateTask = workspacePane.PopulateTabsAsync(workspaceEntity, workspaceData, this.lifetime.Token);
        if (awaitPopulation)
        {
            try
            {
                await populateTask;
                this.lifetime.Token.ThrowIfCancellationRequested();
                workspacePane.SignalPopulated();
            }
            catch (Exception exception)
            {
                workspacePane.SignalPopulated(exception);
                throw;
            }
            return;
        }
        _ = populateTask.ContinueWith(t =>
        {
            if (t.IsFaulted && t.Exception != null)
            {
                workspacePane.SignalPopulated(t.Exception.GetBaseException());
            }
            else
            {
                workspacePane.SignalPopulated();
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>
    /// Removes a transient loading pane from <see cref="WorkspacePanes"/> when the workspace
    /// entity could not be loaded (not found or missing data). Restores the default placeholder
    /// if no workspace panes remain.
    /// </summary>
    private void DismissLoadingPane(WorkspacePaneViewModel loadingPane)
    {
        var paneIndex = this.WorkspacePanes.IndexOf(loadingPane);
        if (paneIndex < 0)
        {
            return;
        }

        this.WorkspacePanes.RemoveAt(paneIndex);

        if (this.SelectedWorkspacePane != loadingPane)
        {
            return;
        }

        if (this.WorkspacePanes.Count > 0)
        {
            this.SelectedWorkspacePane = this.WorkspacePanes[Math.Min(paneIndex, this.WorkspacePanes.Count - 1)];
        }
        else
        {
            var placeholder = this.CreatePlaceholderWorkspacePane(DefaultWorkspaceId, "No workspace selected.");
            this.WorkspacePanes.Add(placeholder);
            this.SelectedWorkspacePane = placeholder;
        }
    }

    private void AddWorkspacePaneToDock(WorkspacePaneViewModel workspacePane)
    {
        if (this.Layout is null)
        {
            return;
        }

        // WorkspacesPaneDock uses ItemsSource = WorkspacePanes, so the pane document
        // is created automatically when the pane is added to WorkspacePanes.
        // We only need to activate it here.
        var workspacesDock = FindDocumentDock(this.Layout);
        if (workspacesDock is not null)
        {
            var existingDocument = this.dockFactory.GetPaneDocument(workspacePane.Id)
                ?? workspacesDock.VisibleDockables
                    ?.OfType<WorkspacePaneDocument>()
                    .FirstOrDefault(doc => doc.WorkspacePane == workspacePane);
            if (existingDocument is not null)
            {
                this.dockFactory.SetActiveDockable(existingDocument);
            }
        }
    }

    private bool CanCloseWorkspace(object? parameter)
    {
        if (parameter is not WorkspacePaneViewModel pane)
        {
            return false;
        }

        // Can't close the default placeholder workspace
        return !string.Equals(pane.Id, DefaultWorkspaceId, StringComparison.Ordinal);
    }

    public async Task CloseWorkspacePaneAsync(WorkspacePaneViewModel pane)
    {
        await this.RemoveWorkspacePaneAsync(pane);
    }

    private async void OnCloseWorkspace(object? parameter)
    {
       if (parameter is not WorkspacePaneViewModel pane)
       {
           return;
       }

       await this.CloseWorkspacePaneAsync(pane);
    }

    /// <summary>
    /// #1341 Runs most-recently-used navigation after a pane's active tab has been closed. The
    /// closing pane invokes this through <see cref="WorkspacePaneEnvironment.RunMruNavigationAfterActiveClose"/>
    /// so the window-scoped navigation history remains authoritative. Mirrors the behaviour that
    /// <see cref="CloseTab"/> uses when a tab is closed programmatically.
    /// </summary>
    internal void RunMruNavigationAfterActiveClose()
    {
        this.navigatingViaHistory = true;
        try
        {
            if (this.navigationHistoryService.GoBackSkipping(this.IsTabOpen, out var entry)
                && entry is not null)
            {
                this.ActivateTabById(entry.Path.TabId!, entry.Path.WorkspaceId);
            }
        }
        finally
        {
            this.navigatingViaHistory = false;
        }
    }

    private void OnNavigateBack()
    {
        this.navigatingViaHistory = true;
        try
        {
            if (this.navigationHistoryService.GoBackSkipping(this.IsTabOpen, out var entry) && entry is not null)
            {
                this.ActivateTabById(entry.Path.TabId!, entry.Path.WorkspaceId);
            }
        }
        finally
        {
            this.navigatingViaHistory = false;
        }
    }

    private void OnNavigateForward()
    {
        this.navigatingViaHistory = true;
        try
        {
            if (this.navigationHistoryService.GoForwardSkipping(this.IsTabOpen, out var entry) && entry is not null)
            {
                this.ActivateTabById(entry.Path.TabId!, entry.Path.WorkspaceId);
            }
        }
        finally
        {
            this.navigatingViaHistory = false;
        }
    }

    private bool IsTabOpen(NavigationEntry entry)
    {
        if (entry.Path.HasWorkspace)
        {
            var targetPane = this.WorkspacePanes.FirstOrDefault(
                p => string.Equals(p.Id, entry.Path.WorkspaceId, StringComparison.Ordinal));
            if (targetPane?.Tabs.Any(t => string.Equals(t.Id, entry.Path.TabId, StringComparison.Ordinal)) == true)
            {
                return true;
            }
        }

        return this.WorkspacePanes.Any(
            pane => pane.Tabs.Any(t => string.Equals(t.Id, entry.Path.TabId, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Searches all workspace panes for a tab with the given <paramref name="tabId"/>, switches
    /// <see cref="SelectedWorkspacePane"/> to the pane that contains it, and activates the tab.
    /// If <paramref name="workspacePaneId"/> is supplied and the target pane is not currently open,
    /// the workspace is opened first via <see cref="OpenWorkspaceAsync"/> before attempting
    /// tab activation.
    /// </summary>
    private void ActivateTabById(string tabId, string? workspacePaneId)
    {
        _ = this.ActivateTabByRequestAsync(new NavigationRequest(UiPath.ForTab(workspacePaneId, tabId)));
    }

    /// <summary>
    /// #1135: Cross-workspace navigation entry-point for the running-agent brain popup's
    /// fallback rows (rows whose session has no open tab in any pane). Switches to (and, if
    /// necessary, loads) the workspace pane the session was started in, then opens/focuses
    /// the agent tab there. Safe no-op when the session is unknown or has no resolvable
    /// owning workspace/entity.
    /// </summary>
    internal async Task OpenAgentForSessionAsync(string sessionKey)
    {
        if (this.runningAgentChats is null)
        {
            return;
        }

        var session = this.runningAgentChats.RunningSessions
            .FirstOrDefault(s => string.Equals(s.SessionId.Value, sessionKey, StringComparison.Ordinal));
        if (session is null)
        {
            return;
        }

        if (session.WorkspaceId is { } paneId
            && !string.IsNullOrWhiteSpace(paneId)
            && Guid.TryParse(paneId, out var paneGuid))
        {
            var pane = this.WorkspacePanes.FirstOrDefault(
                p => string.Equals(p.Id, paneId, StringComparison.Ordinal));
            if (pane is null || pane.ContentLayout is null)
            {
                await this.OpenWorkspaceAsync(new GetEntityRequest { EntityId = new EntityId(paneGuid) });
                pane = this.WorkspacePanes.FirstOrDefault(
                    p => string.Equals(p.Id, paneId, StringComparison.Ordinal));
            }

            if (pane is not null)
            {
                this.SelectedWorkspacePane = pane;
            }
        }

        if (session.EntityId is { } eid && !string.IsNullOrWhiteSpace(eid))
        {
            await this.OpenEntityByIdAsync(eid);
        }
    }

    /// <summary>
    /// #1341 Phase-1 of navigate-to-tab-by-id. Resolves the workspace pane by
    /// <see cref="NavigationRequest.Path"/> (opening it first if it is registered but not
    /// yet loaded, per #1157), selects it, then delegates Phase-2 (resolving the document tab id
    /// against the pane's own registry and activating/focusing it) to
    /// <see cref="WorkspacePaneViewModel.NavigateToDocumentTabAsync"/>. Falls back to asking each
    /// pane whether it owns the document tab id.
    /// </summary>
    internal async Task<bool> ActivateTabByRequestAsync(NavigationRequest request)
    {
        var workspacePaneId = request.Path.HasWorkspace ? request.Path.WorkspaceId : null;
        var documentTabId = request.Path.TabId;
        if (documentTabId is null)
        {
            return false;
        }

        // Prefer the workspace pane recorded in the request.
        if (workspacePaneId is not null)
        {
            var targetPane = this.WorkspacePanes.FirstOrDefault(
                p => string.Equals(p.Id, workspacePaneId, StringComparison.Ordinal));

            // If the pane is not open yet, open it first.
            var openedJustNow = false;
            if (targetPane is not null && targetPane.ContentLayout is null)
            {
                targetPane.ContentLayout = this.dockFactory.CreateWorkspaceContentLayout(targetPane);
                this.SubscribeToInnerDockChanges(targetPane);
                openedJustNow = true;
            }
            else if (targetPane is null && Guid.TryParse(workspacePaneId, out var paneGuid))
            {
                await this.OpenWorkspaceAsync(new GetEntityRequest { EntityId = new EntityId(paneGuid) });
                targetPane = this.WorkspacePanes.FirstOrDefault(
                    p => string.Equals(p.Id, workspacePaneId, StringComparison.Ordinal));
                openedJustNow = true;
            }

            if (targetPane is not null && targetPane.ContentLayout is not null)
            {
                var knownTab = targetPane.OwnsDocumentTab(documentTabId)
                    || targetPane.Tabs.Any(t => string.Equals(t.Id, documentTabId, StringComparison.Ordinal));
                if ((knownTab || (openedJustNow && !targetPane.Populated.IsCompleted))
                    && this.SelectAndActivateWorkspacePane(targetPane)
                    && await targetPane.NavigateToDocumentTabAsync(documentTabId, deferIfAbsent: openedJustNow)
                    && this.WorkspacePanes.Contains(targetPane))
                {
                    return true;
                }
                // else: fall through to all-panes search so a stale WorkspaceId still navigates.
            }
        }

        // Fall back to asking each pane whether it owns the document tab id.
        foreach (var pane in this.WorkspacePanes.ToArray())
        {
            if (!this.WorkspacePanes.Contains(pane)
                || (!pane.OwnsDocumentTab(documentTabId)
                    && !pane.Tabs.Any(t => string.Equals(t.Id, documentTabId, StringComparison.Ordinal)))
                || pane.ContentLayout is null)
            {
                continue;
            }

            if (this.SelectAndActivateWorkspacePane(pane)
                && await pane.NavigateToDocumentTabAsync(documentTabId)
                && this.WorkspacePanes.Contains(pane))
            {
                return true;
            }
        }

        return false;
    }

    private bool SelectAndActivateWorkspacePane(WorkspacePaneViewModel pane)
    {
        if (!this.WorkspacePanes.Contains(pane))
            return false;
        var document = this.dockFactory.GetPaneDocument(pane.Id);
        if (document?.Owner is not IDock owner || owner.VisibleDockables?.Contains(document) != true)
        {
            return false;
        }

        this.SelectedWorkspacePane = pane;
        if (!ReferenceEquals(owner.ActiveDockable, document))
            this.dockFactory.SetActiveDockable(document);
        this.dockFactory.SetFocusedDockable(owner, document);
        return ReferenceEquals(owner.ActiveDockable, document);
    }

    internal async Task RemoveWorkspacePaneAsync(WorkspacePaneViewModel pane)
    {// Don't allow closing the default placeholder
       if (string.Equals(pane.Id, DefaultWorkspaceId, StringComparison.Ordinal))
       {
           return;
       }

       var paneIndex = this.WorkspacePanes.IndexOf(pane);
       if (paneIndex < 0)
       {
           return;
       }

       this.UnsubscribeFromInnerDockChanges(pane);
       var removedEntities = pane.Tabs
           .Select(static tab => tab.Entity)
           .Append(pane.Entity)
           .ToArray();
       this.WorkspacePanes.RemoveAt(paneIndex);
       this.UpdateUnreadAttentionState(removedEntities);

       // #1198: cascade disposal into the removed pane so every child WorkspaceTabViewModel
       // is disposed. For agent-session tabs this releases the RunningAgentChatLease so the
       // agent leaves the running-agents flyout; clearing pane.Tabs also propagates through
       // the inner dock's ItemsSource generator and evicts stale documentsByTabId entries,
       // so reopening the workspace restores the persisted agent-session tab normally.
       await pane.DisposeAsync().ConfigureAwait(true);

       // If we just closed the selected workspace, select another one
       if (this.SelectedWorkspacePane == pane)
       {
           // Try to select the workspace at the same index, or the last one
           if (paneIndex < this.WorkspacePanes.Count)
           {
               this.SelectedWorkspacePane = this.WorkspacePanes[paneIndex];
           }
           else if (this.WorkspacePanes.Count > 0)
           {
               this.SelectedWorkspacePane = this.WorkspacePanes[this.WorkspacePanes.Count - 1];
           }
           else
           {
               // If no workspaces left, open the getting-started workspace
               await this.OpenGettingStartedWorkspaceAsync();
           }
       }
    }

    private (WorkspacePaneViewModel Pane, bool AlreadyOpening) GetOrCreateLoadingWorkspacePane(
        GetEntityRequest workspaceRequest)
    {
        var paneId = $"{LoadingWorkspaceIdPrefix}{GetWorkspaceRequestKey(workspaceRequest)}";
        var existingPane = this.WorkspacePanes.FirstOrDefault(
            pane => string.Equals(pane.Id, paneId, StringComparison.Ordinal));
        if (existingPane is not null)
        {
            return (existingPane, true);
        }

        var placeholderPane = this.WorkspacePanes.FirstOrDefault(
            pane => string.Equals(pane.Id, DefaultWorkspaceId, StringComparison.Ordinal));
        if (placeholderPane is not null)
        {
            this.WorkspacePanes.Remove(placeholderPane);
        }

        var displayName = $"Loading {GetWorkspaceRequestDisplayText(workspaceRequest)}...";
        var loadingPane = this.CreatePlaceholderWorkspacePane(paneId, displayName, this.CloseWorkspaceCommand);
        this.WorkspacePanes.Add(loadingPane);
        return (loadingPane, false);
    }

    internal async Task OpenEntityTabAsync(
        GetEntityRequest entityRequest,
        bool focus = true)
    {
        var entities = await this.EntityBroker!.GetEntitiesAsync([entityRequest], this.lifetime.Token);
        var subscribedEntity = entities.FirstOrDefault();
        if (subscribedEntity is null)
        {
            return;
        }

        if (subscribedEntity.IsEntityType("view"))
        {
            await this.OpenViewTabAsync(subscribedEntity, focus);
            return;
        }

        await this.OpenTabAsync(
            new EntityWorkspaceTabViewModel(this.EntityBroker, this.entityTypeViewCatalog, this)
            {
                Id = subscribedEntity.EntityId.ToString(),
                Title = subscribedEntity.DisplayName,
                Entity = subscribedEntity,
            },
            focus: focus);
    }

    internal async Task<ViewWorkspaceTabViewModel> CreateViewTabAsync(
        SubscribedEntityViewModel entity,
        string? tabId = null,
        string? title = null,
        string? dockRegion = null)
    {
        var definition = CreateTopLevelView(entity);
        var tab = new ViewWorkspaceTabViewModel(this, definition)
        {
            Id = tabId ?? entity.EntityId.ToString(),
            Title = title ?? definition.Title,
            Entity = entity,
            DockRegion = dockRegion ?? "full",
        };
        var populated = false;
        try
        {
            await this.PopulateViewAsync(
                tab.Population, definition, () => this.RebindPopulationAsync(tab.Population));
            this.lifetime.Token.ThrowIfCancellationRequested();
            populated = true;
            return tab;
        }
        finally
        {
            if (!populated)
            {
                await tab.DisposeAsync();
            }
        }
    }

    internal async Task OpenViewTabAsync(SubscribedEntityViewModel entity, bool focus = true)
    {
        var existing = this.WorkspacePanes.SelectMany(static pane => pane.Tabs)
            .OfType<ViewWorkspaceTabViewModel>()
            .FirstOrDefault(tab => tab.Entity?.EntityId == entity.EntityId);
        if (existing is not null)
        {
            await this.OpenTabAsync(existing, focus: focus, workspacePaneId: existing.WorkspacePaneId);
            return;
        }

        var legacyRawTab = this.WorkspacePanes.SelectMany(static pane => pane.Tabs)
            .OfType<EntityWorkspaceTabViewModel>()
            .FirstOrDefault(tab => tab.Entity?.EntityId == entity.EntityId
                && tab.Id == entity.EntityId.ToString());
        if (legacyRawTab is not null)
        {
            this.CloseTab(legacyRawTab);
        }

        await this.OpenTabAsync(await this.CreateViewTabAsync(entity), focus: focus);
    }

    internal async Task OpenViewDefinitionAsync(ViewWorkspaceTabViewModel viewTab)
    {
        await this.OpenTabAsync(
            new EntityWorkspaceTabViewModel(this.EntityBroker, this.entityTypeViewCatalog, this)
            {
                Id = $"view-definition-{viewTab.Entity!.EntityId}",
                Title = $"Edit definition: {viewTab.Title}",
                Entity = viewTab.Entity,
            },
            insertAfterTabId: viewTab.Id,
            workspacePaneId: viewTab.WorkspacePaneId);
    }

    public async Task OpenTabAsync(WorkspaceTabViewModel tab, string? insertAfterTabId = null, bool focus = true, string? workspacePaneId = null)
    {
        // Ensure we have a real workspace loaded (not the placeholder)
        await this.EnsureWorkspaceLoadedAsync();

        var targetPane = workspacePaneId is not null
            ? this.WorkspacePanes.FirstOrDefault(p => string.Equals(p.Id, workspacePaneId, StringComparison.Ordinal))
                ?? this.selectedWorkspacePane
            : this.selectedWorkspacePane;

        if (targetPane?.ContentLayout is null)
        {
            return;
        }

        // Find the document dock in the target workspace's ContentLayout
        var documentDock = this.FindDocumentDock(targetPane.ContentLayout);
        if (documentDock is null)
        {
            return;
        }

        // Check if tab already exists
        var existingDocument = targetPane.GetDocumentForTab(tab.Id);

        if (existingDocument is not null)
        {
            // Already exists, just activate it
            if (!ReferenceEquals(existingDocument.TabViewModel, tab))
            {
                _ = DisposeWorkspaceTabAsync(tab);
            }
            if (focus)
            {
                if (!ReferenceEquals(this.selectedWorkspacePane, targetPane))
                {
                    this.SelectedWorkspacePane = targetPane;
                }
                this.dockFactory.SetActiveDockable(existingDocument);
                this.notificationService.MarkRead(new NotificationTargetRequest
                {
                    TabId = tab.Id,
                    Kind = "chat-idle",
                });
                this.notificationService.MarkRead(new NotificationTargetRequest
                {
                    TabId = tab.Id,
                    Kind = "legacy",
                });
                this.dockFactory.SetFocusedDockable(documentDock, existingDocument);
                // Set SelectedTab directly so GoToPane notification-read works even when the
                // ItemsSource/ItemContainerGenerator pipeline is inactive (e.g. headless tests).
                targetPane.SelectedTab = existingDocument.TabViewModel;
                if (!this.navigatingViaHistory)
                {
                    this.navigationHistoryService.Push(new NavigationEntry(new UiPath(targetPane.Id, tab.Id)));
                }
            }
            return;
        }

        // Fix #1065: New tabs opened while an existing tab is active should appear one
        // position to the right of that originator within the SAME visual tab strip
        // (browser-style), instead of being appended to the end.
        //
        // The correct layer for this is the Dock DocumentDock that actually hosts the
        // source tab (its VisibleDockables), NOT the flat WorkspacePaneViewModel.Tabs
        // list. In a split layout, Tabs no longer maps 1:1 to a single strip, so
        // inserting into Tabs would target the wrong strip. WorkspacePaneViewModel.Tabs
        // is treated as an order-independent membership set (per #1107); the dock's
        // VisibleDockables is the sole source of visual order.
        //
        // Anchor resolution: an explicit insertAfterTabId always wins; otherwise the
        // currently selected tab in the target pane is the originator.
        var anchorTabId = insertAfterTabId
            ?? targetPane.SelectedTab?.Id;
        var sourceDocument = anchorTabId is not null
            ? targetPane.GetDocumentForTab(anchorTabId)
            : null;
        var sourceDock = sourceDocument?.Owner as IDock;

        if (focus && !ReferenceEquals(this.selectedWorkspacePane, targetPane))
        {
            this.SelectedWorkspacePane = targetPane;
        }

        var previousActiveDockable = focus ? null : documentDock.ActiveDockable;
        var previousSelectedTab = focus ? null : targetPane.SelectedTab;

        // Add to the pane's Tabs membership set. The ItemsSource generator on the
        // pane's WorkspaceContentDock creates a WorkspaceDocument and appends it to
        // that dock's VisibleDockables.
        targetPane.Tabs.Add(tab);
        var newDocument = targetPane.GetDocumentForTab(tab.Id);

        // If we have a valid source anchor, move the newly-created dockable to
        // sourceIndex + 1 within the source's owning DocumentDock. This is deterministic
        // regardless of whether the source lives in the ItemsSource-bound dock or in a
        // split-off dock, and clamps naturally when the source is last in its strip.
        var placementDock = documentDock;
        if (sourceDocument is not null
            && sourceDock is not null
            && sourceDock.VisibleDockables is not null
            && newDocument is not null)
        {
            var sourceIndex = sourceDock.VisibleDockables.IndexOf(sourceDocument);
            if (sourceIndex >= 0)
            {
                // Detach the new document from wherever the generator put it (may be
                // sourceDock itself in the single-strip case, or a different dock in
                // the split-off case), then insert at sourceIndex + 1 within sourceDock.
                this.dockFactory.RemoveDockable(newDocument, collapse: false);

                // Re-resolve after remove: if sourceDock == prior owner and the new
                // document was appended at the end, sourceIndex is unchanged.
                var updatedSourceIndex = sourceDock.VisibleDockables.IndexOf(sourceDocument);
                if (updatedSourceIndex < 0)
                {
                    // Source vanished during remove (defensive); fall back to append.
                    this.dockFactory.AddDockable(sourceDock, newDocument);
                }
                else
                {
                    var targetIndex = Math.Min(updatedSourceIndex + 1, sourceDock.VisibleDockables.Count);
                    this.dockFactory.InsertDockable(sourceDock, newDocument, targetIndex);
                }

                if (sourceDock is IDocumentDock sourceDocDock)
                {
                    placementDock = sourceDocDock;
                }
            }
        }

        if (focus)
        {
            if (newDocument is not null)
            {
                this.dockFactory.SetActiveDockable(newDocument);
                this.dockFactory.SetFocusedDockable(placementDock, newDocument);
            }
            // Set SelectedTab directly so GoToPane notification-read works even when the
            // ItemsSource/ItemContainerGenerator pipeline is inactive (e.g. headless tests).
            targetPane.SelectedTab = tab;
            if (!this.navigatingViaHistory)
            {
                this.navigationHistoryService.Push(new NavigationEntry(new UiPath(targetPane.Id, tab.Id)));
            }
        }
        else
        {
            if (previousActiveDockable is not null)
            {
                if (!ReferenceEquals(documentDock.ActiveDockable, previousActiveDockable))
                {
                    this.dockFactory.SetActiveDockable(previousActiveDockable);
                }
            }
            else if (newDocument is not null && ReferenceEquals(documentDock.ActiveDockable, newDocument))
            {
                documentDock.ActiveDockable = null;
            }

            if (!ReferenceEquals(targetPane.SelectedTab, previousSelectedTab))
            {
                targetPane.SelectedTab = previousSelectedTab;
            }
        }
    }

    public async Task ReplaceTabAsync(WorkspaceTabViewModel oldTab, WorkspaceTabViewModel newTab)
    {
        // Ensure we have a real workspace loaded (not the placeholder)
        await this.EnsureWorkspaceLoadedAsync();

        var pane = this.selectedWorkspacePane;
        if (pane?.ContentLayout is null)
        {
            return;
        }

        var documentDock = this.FindDocumentDock(pane.ContentLayout);
        if (documentDock is null)
        {
            return;
        }

        var existingDocument = pane.GetDocumentForTab(oldTab.Id);
        if (existingDocument is null)
        {
            // Old tab doesn't exist, just open the new one
            await this.OpenTabAsync(newTab);
            return;
        }

        // Remember position and active state
        var paneIndex = pane.Tabs.IndexOf(oldTab);
        var wasActive = ReferenceEquals(documentDock.ActiveDockable, existingDocument);

        // Remove old tab from pane.Tabs; ItemsSource removes the WorkspaceDocument automatically.
        if (paneIndex >= 0)
            pane.Tabs.RemoveAt(paneIndex);
        else
            pane.Tabs.Remove(oldTab);

        // Insert new tab at the same position; ItemsSource creates a new WorkspaceDocument automatically.
        if (paneIndex >= 0 && paneIndex <= pane.Tabs.Count)
            pane.Tabs.Insert(paneIndex, newTab);
        else
            pane.Tabs.Add(newTab);

        this.UpdateUnreadAttentionState(oldTab.Entity);

        if (wasActive)
        {
            var newDocument = pane.GetDocumentForTab(newTab.Id);
            if (newDocument is not null)
            {
                this.dockFactory.SetActiveDockable(newDocument);
                this.dockFactory.SetFocusedDockable(documentDock, newDocument);
            }
        }

        await DisposeWorkspaceTabAsync(oldTab);
    }

    public void CloseTab(WorkspaceTabViewModel tab)
        => _ = this.RequestCloseTabAsync(tab);

    internal IAgentSessionCloseDecisionProvider AgentSessionCloseDecisionProvider { get; set; }
        = new AgentSessionCloseDecisionProvider();

    internal IAgentSessionRestartService AgentSessionRestartService { get; set; }
        = Services.AgentSessions.AgentSessionRestartCoordinator.Instance;

    internal IAgentSessionRestartConsentProvider AgentSessionRestartConsentProvider { get; set; }
        = new AgentSessionRestartConsentProvider();

    internal TabCommandInvoker TabCommandInvoker { get; }

    private readonly Dictionary<WorkspaceTabViewModel, Task<bool>> pendingTabCloses = [];

    public Task<bool> RequestCloseTabAsync(WorkspaceTabViewModel tab)
    {
        if (this.pendingTabCloses.TryGetValue(tab, out var pending))
            return pending;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.pendingTabCloses.Add(tab, completion.Task);
        _ = this.CompleteCloseRequestAsync(tab, completion);
        return completion.Task;
    }

    private async Task CompleteCloseRequestAsync(
        WorkspaceTabViewModel tab,
        TaskCompletionSource<bool> completion)
    {
        try
        {
            completion.TrySetResult(await this.RequestCloseTabCoreAsync(tab));
        }
        catch (Exception failure)
        {
            this.loggerFactory.CreateLogger<MainWindowViewModel>()
                .LogError(failure, "Session close failed; the tab remains open.");
            if (tab is AgentSessionWorkspaceTabViewModel session)
            {
                const string error = "Unable to close session. Termination or background retention did not complete; the tab remains open.";
                if (session.Agent is { } agent)
                {
                    try
                    {
                        agent.AgentChat.EnqueueTransientDiagnostic(error);
                    }
                    catch (ObjectDisposedException diagnosticFailure)
                    {
                        this.loggerFactory.CreateLogger<MainWindowViewModel>()
                            .LogWarning(diagnosticFailure, "The failed session no longer accepts close diagnostics.");
                    }
                }
                else
                    session.StartupProgress.ReportFailure(error);
            }
            completion.TrySetResult(false);
        }
        finally
        {
            this.pendingTabCloses.Remove(tab);
        }
    }

    private async Task<bool> RequestCloseTabCoreAsync(WorkspaceTabViewModel tab)
    {
        var pane = this.WorkspacePanes.FirstOrDefault(candidate => candidate.Tabs.Contains(tab));
        if (pane is null)
            return false;
        if (tab is AgentSessionWorkspaceTabViewModel session)
        {
            var chat = session.Agent?.AgentChat;
            var lease = session.Lease;
            var startupCancellation = session.StartupCancellation;
            var row = this.applicationServices.RunningAgentChats.RunningSessions.FirstOrDefault(
                candidate => candidate.SessionId.Value == session.AgentSessionId);
            if (chat is null && session.State is AgentTabState.Loading or AgentTabState.Failed)
            {
                var loadingDecision = await this.AgentSessionCloseDecisionProvider.ChooseAsync(
                    tab.Title, startupCancellation);
                if (loadingDecision == AgentSessionCloseDecision.RunInBackground)
                    throw new InvalidOperationException("Background retention is unavailable until acquisition completes.");
                if (loadingDecision != AgentSessionCloseDecision.Terminate || !pane.Tabs.Contains(tab)
                    || session.Agent is not null || session.Lease is not null
                    || startupCancellation != session.StartupCancellation)
                    return false;
                await session.DisposeAsync();
            }
            else if (chat is null || session.State != AgentTabState.Ready
                || lease?.IsRuntimeTerminal != true && row is { IsConnected: false })
                return false;
            else if (lease?.IsRuntimeTerminal != true && (AgentSessionCloseActivity.HasPendingWork(chat)
                || lease is not null && !await lease.TryPrepareIdleCloseAsync(startupCancellation)
                || lease is null && chat is AgentChat local && !local.TrySealIdleForViewerClose())
                && lease?.IsRuntimeTerminal != true)
            {
                var decision = await this.AgentSessionCloseDecisionProvider.ChooseAsync(
                    tab.Title,
                    startupCancellation);
                if (decision == AgentSessionCloseDecision.Cancel)
                    return false;
                if (!pane.Tabs.Contains(tab) || !ReferenceEquals(session.Agent?.AgentChat, chat)
                    || !ReferenceEquals(session.Lease, lease)
                    || startupCancellation != session.StartupCancellation)
                    return false;
                // A sibling may have terminated this exact runtime while consent was open.
                // Its terminal evidence remains valid even when a replacement owns the session ID.
                if (lease?.IsRuntimeTerminal != true)
                {
                    if (!ReferenceEquals(row, this.applicationServices.RunningAgentChats.RunningSessions.FirstOrDefault(
                        candidate => candidate.SessionId.Value == session.AgentSessionId)))
                        return false;
                    var sessionId = new Phantom.Workspaces.Llm.Interfaces.AgentSessionId(chat.Information.AgentSessionId);
                    if (decision == AgentSessionCloseDecision.Terminate)
                    {
                        if (!await this.applicationServices.RunningAgentChats.TerminateExactAsync(sessionId, chat, startupCancellation)
                            && lease?.IsRuntimeTerminal != true)
                            throw new InvalidOperationException("The owning session could not be terminated.");
                    }
                    else
                    {
                        if (session.Entity?.Data is not JsonElement)
                            throw new InvalidOperationException("Background retention requires a persisted session.");
                        await this.applicationServices.RunningAgentChats.RetainExactForViewerCloseAsync(sessionId, chat, startupCancellation);
                        if (row?.ContinueInBackground != true)
                            throw new InvalidOperationException("The owner did not acknowledge background retention.");
                    }
                }
            }
            if (chat is not null && (!pane.Tabs.Contains(tab) || !ReferenceEquals(session.Agent?.AgentChat, chat)
                || !ReferenceEquals(session.Lease, lease) || startupCancellation != session.StartupCancellation))
                return false;
        }
        var document = pane.GetDocumentForTab(tab.Id);
        if (document?.Owner is not null)
        {
            var wasActive = ReferenceEquals((document.Owner as IDock)?.ActiveDockable, document);
            this.dockFactory.CommitTabClose(document);
            if (wasActive)
                this.RunMruNavigationAfterActiveClose();
        }
        else
        {
            this.CommitCloseTab(tab);
        }
        return !pane.Tabs.Contains(tab);
    }

    private void CommitCloseTab(WorkspaceTabViewModel tab)
    {
        foreach (var pane in this.WorkspacePanes)
        {
            if (!pane.Tabs.Contains(tab)) continue;

            // Capture whether this tab was active before removing it
            var wasActive = false;
            if (pane.ContentLayout is not null)
            {
                var documentDock = this.FindDocumentDock(pane.ContentLayout);
                wasActive = documentDock?.ActiveDockable is WorkspaceDocument activeDoc
                    && string.Equals(activeDoc.Id, tab.Id, StringComparison.Ordinal);
            }

            // Removing from pane.Tabs removes the WorkspaceDocument via ItemsSource automatically.
            pane.Tabs.Remove(tab);
            this.UpdateUnreadAttentionState(tab.Entity);

            // Navigate to MRU tab if we just closed the active tab
            if (wasActive)
            {
                this.navigatingViaHistory = true;
                try
                {
                    if (this.navigationHistoryService.GoBackSkipping(this.IsTabOpen, out var entry) && entry is not null)
                    {
                        this.ActivateTabById(entry.Path.TabId!, entry.Path.WorkspaceId);
                    }
                }
                finally
                {
                    this.navigatingViaHistory = false;
                }
            }

            _ = DisposeWorkspaceTabAsync(tab);
            return;
        }
    }

    /// <summary>
    /// #1172: same-workspace, same-URL dedup for embedded URL opens. Enumerates the tabs of the
    /// currently selected workspace pane looking for a <see cref="WebViewModel"/> whose URL
    /// matches <paramref name="url"/> (normalized via <see cref="Uri.AbsoluteUri"/> when both
    /// URLs parse as absolute; ordinal-invariant string equality otherwise). On a match,
    /// activates the existing tab via the standard <see cref="OpenTabAsync(WorkspaceTabViewModel, string?, bool, string?)"/>
    /// path so activation goes through the same <c>dockFactory.SetActiveDockable</c> /
    /// <c>SetFocusedDockable</c> logic as tab-id dedup. Scoped to the selected pane only —
    /// matching tabs in other panes are intentionally ignored.
    /// </summary>
    public async Task<bool> TryFocusExistingWebTabAsync(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return false;
        }

        var pane = this.selectedWorkspacePane;
        if (pane?.ContentLayout is null)
        {
            return false;
        }

        WebViewModel? match = null;
        foreach (var candidate in pane.Tabs)
        {
            if (candidate is WebViewModel webVm && UrlsMatch(url, webVm.AddressBarUrl))
            {
                match = webVm;
                break;
            }
        }

        if (match is null)
        {
            return false;
        }

        // Reuse the standard dedup branch of OpenTabAsync (finds the existing document by tab.Id
        // and calls SetActiveDockable / SetFocusedDockable).
        await this.OpenTabAsync(match, focus: true);
        return true;
    }

    private static bool UrlsMatch(string a, string b)
    {
        if (a is null || b is null)
        {
            return false;
        }

        if (Uri.TryCreate(a, UriKind.Absolute, out var uriA)
            && Uri.TryCreate(b, UriKind.Absolute, out var uriB))
        {
            return string.Equals(uriA.AbsoluteUri, uriB.AbsoluteUri, StringComparison.Ordinal);
        }

        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    public async Task DuplicateBrowserTabAsync()
    {
        var layout = this.selectedWorkspacePane?.ContentLayout;
        if (layout is null)
        {
            return;
        }

        var documentDock = this.FindDocumentDock(layout);
        var activeTab = (documentDock?.ActiveDockable as WorkspaceDocument)?.TabViewModel;

        if (activeTab is not WebViewModel webVm)
        {
            return;
        }

        var url = webVm.AddressBarUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var newTab = new WebViewModel(url, this)
        {
            Id = $"web-{Guid.NewGuid()}",
            Title = url,
            DockRegion = webVm.DockRegion,
        };

        await this.OpenTabAsync(newTab, insertAfterTabId: webVm.Id);
    }

    internal bool CloseTabById(string tabId)
    {
        foreach (var pane in this.WorkspacePanes)
        {
            var tab = pane.Tabs.FirstOrDefault(t => string.Equals(t.Id, tabId, StringComparison.Ordinal));
            if (tab is null) continue;

            if (tab is AgentSessionWorkspaceTabViewModel)
            {
                _ = this.RequestCloseTabAsync(tab);
                return false;
            }
            // Capture whether this tab was active before removing it
            var wasActive = false;
            if (pane.ContentLayout is not null)
            {
                var documentDock = this.FindDocumentDock(pane.ContentLayout);
                wasActive = documentDock?.ActiveDockable is WorkspaceDocument activeDoc
                    && string.Equals(activeDoc.Id, tab.Id, StringComparison.Ordinal);
            }

            // Removing from pane.Tabs removes the WorkspaceDocument via ItemsSource automatically.
            pane.Tabs.Remove(tab);
            this.UpdateUnreadAttentionState(tab.Entity);

            // Navigate to MRU tab if we just closed the active tab
            if (wasActive)
            {
                this.navigatingViaHistory = true;
                try
                {
                    if (this.navigationHistoryService.GoBackSkipping(this.IsTabOpen, out var entry) && entry is not null)
                    {
                        this.ActivateTabById(entry.Path.TabId!, entry.Path.WorkspaceId);
                    }
                }
                finally
                {
                    this.navigatingViaHistory = false;
                }
            }

            _ = DisposeWorkspaceTabAsync(tab);
            return true;
        }

        return false;
    }

    internal Task<bool> CloseTabByIdAsync(string tabId)
    {
        var tab = this.WorkspacePanes.SelectMany(pane => pane.Tabs)
            .FirstOrDefault(candidate => string.Equals(candidate.Id, tabId, StringComparison.Ordinal));
        return tab is null ? Task.FromResult(false) : this.RequestCloseTabAsync(tab);
    }

    private void SubscribeToInnerDockChanges(WorkspacePaneViewModel workspacePane)
    {
        // Fix #1107: no-op. The former dock->Tabs order back-sync has been removed; Tabs order is
        // now independent of dock order, so there is nothing to react to on VisibleDockables
        // CollectionChanged. The subscription helpers are retained as empty hooks to keep the many
        // existing call sites simple; they may be removed once no callers remain.
        _ = workspacePane;
    }

    private void UnsubscribeFromInnerDockChanges(WorkspacePaneViewModel workspacePane)
    {
        // Fix #1107: no-op. See SubscribeToInnerDockChanges above.
        _ = workspacePane;
    }

    /// <summary>
    /// Writes the current visual tab order and dock layout back to the workspace entity.
    /// Call explicitly after user-initiated tab changes (open, close).
    /// Returns the underlying update task so callers can await completion when needed.
    /// </summary>
    internal Task<UpdateResult> WriteBackWorkspaceTabs(WorkspacePaneViewModel workspacePane)
    {
        if (this.entityBroker is null) return Task.FromResult(new UpdateResult { EntityResults = Array.Empty<EntityUpdateResult>() });

        // #1341: the tabs + dock-layout serialization body now lives on the pane so per-pane
        // concerns stay with the pane. The entityBroker.UpdateAsync write stays here.
        var changes = workspacePane.BuildPersistedTabsSnapshot();
        if (changes is null)
        {
            return Task.FromResult(new UpdateResult { EntityResults = Array.Empty<EntityUpdateResult>() });
        }

        return this.entityBroker.UpdateAsync(new UpdateRequest
        {
            UpdateMetadata = new UpdateMetadata
            {
                Comment = new Markdown { Text = "Update workspace tabs" },
            },
            Changes = changes,
        });
    }

    private Task SaveWorkspacePaneAsync(WorkspacePaneViewModel workspacePane) =>
        this.WriteBackWorkspaceTabs(workspacePane);

    // Fix #1107: SyncPaneTabsFromDockChange, SyncPaneTabsOrderFromDock, RunSuppressingDockOrderSync
    // and the suppressDockOrderSync field have been deleted. Tab order (WorkspacePaneViewModel.Tabs)
    // is now a pure, order-independent membership set — only explicit open/close code mutates it —
    // and the dock's VisibleDockables is the sole source of visual/dock order. This removes the
    // reentrant back-sync that crashed ObservableCollection with
    // "Cannot change ObservableCollection during a CollectionChanged event" when opening a tab
    // after a guarded insert.

    private IDocumentDock? FindDocumentDock(IDockable dockable)
    {
        if (dockable is IDocumentDock documentDock)
        {
            return documentDock;
        }

        if (dockable is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (var child in dock.VisibleDockables)
            {
                var result = this.FindDocumentDock(child);
                if (result is not null)
                {
                    return result;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// #1310: resolve the currently focused <see cref="IDocumentDock"/> under a pane's
    /// content layout. Walks the dock-focus tracking maintained by
    /// <see cref="IFactory.SetFocusedDockable"/> (which writes <see cref="IDock.FocusedDockable"/>
    /// on the affected roots) down from the given root and then walks the resulting
    /// dockable's <see cref="IDockable.Owner"/> chain to the enclosing document dock.
    /// Returns <c>null</c> when no focus is tracked, so callers can fall back to the
    /// depth-first behaviour used before focus tracking existed.
    /// </summary>
    private IDocumentDock? FindFocusedDocumentDock(IDockable dockable)
    {
        IDockable? focused = dockable;
        while (focused is IDock currentDock && currentDock.FocusedDockable is { } childFocus
               && !ReferenceEquals(childFocus, currentDock))
        {
            focused = childFocus;
        }

        for (IDockable? cursor = focused; cursor is not null; cursor = cursor.Owner)
        {
            if (cursor is IDocumentDock documentDock)
            {
                return documentDock;
            }
        }

        return null;
    }

    /// <summary>
    /// Recursively enumerates every <see cref="WorkspaceDocument"/> in a dock layout tree.
    /// Walks the entire <see cref="IDock.VisibleDockables"/> hierarchy so that documents
    /// inside split panes are discovered, not just those in the primary content dock.
    /// #1335: intentionally VisibleDockables-only. ActiveDockable/DefaultDockable/FocusedDockable
    /// may alias a stale document instance left behind when the primary generator regenerates a
    /// content dock's items (the live VisibleDockables holds the authoritative instance); walking
    /// those references would surface duplicates. Persisted layouts are canonicalized on load and
    /// save (see <see cref="DockLayoutCanonicalizer"/>), so every real tab lives in VisibleDockables.
    /// </summary>
    internal static IEnumerable<WorkspaceDocument> EnumerateAllDocuments(IDockable dockable)
    {
        if (dockable is WorkspaceDocument doc)
        {
            yield return doc;
        }

        if (dockable is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (var child in dock.VisibleDockables)
            {
                foreach (var found in EnumerateAllDocuments(child))
                {
                    yield return found;
                }
            }
        }
    }

    /// <summary>
    /// #1334: recursively enumerates every <see cref="WorkspaceContentDock"/> in a restored content
    /// layout tree in depth-first pre-order. The first element is the deterministic DFS-first
    /// "primary" region (matching <see cref="FindDocumentDock"/>'s DFS traversal); the remainder are
    /// the non-primary split regions. Used by <see cref="TryRestoreFromDockLayoutAsync"/> to wire
    /// every region uniformly via <see cref="WorkspaceDockFactory.WireContentDock"/>.
    /// </summary>
    internal static IEnumerable<WorkspaceContentDock> EnumerateContentDocks(IDockable dockable)
    {
        if (dockable is WorkspaceContentDock contentDock)
        {
            yield return contentDock;
        }

        if (dockable is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (var child in dock.VisibleDockables)
            {
                foreach (var found in EnumerateContentDocks(child))
                {
                    yield return found;
                }
            }
        }
    }

    /// <summary>
    /// #1324: enforces the invariant that every document-dock region in a restored layout
    /// tree is the workspace-specific dock type. Pre-#1307 persisted layouts encode inner
    /// split docks as a base <c>Dock.Model.Mvvm.Controls.DocumentDock</c>; those re-hydrate as
    /// a base <see cref="IDocumentDock"/> that falls through the generic fallback DataTemplate
    /// (no <c>HeaderTemplate</c>) and renders headerless tabs. Walk the tree and replace any
    /// <see cref="IDocumentDock"/> that is not already a <see cref="WorkspaceContentDock"/> (or
    /// the outer <see cref="WorkspacesPaneDock"/>) with a <see cref="WorkspaceContentDock"/>,
    /// preserving all layout state, so the single centralized header template on the workspace
    /// dock type covers every content region. This is performed at deserialization time in
    /// <see cref="TryRestoreFromDockLayoutAsync"/>, the only path that can introduce a base
    /// <c>DocumentDock</c> into the live tree (all factory creation paths already produce the
    /// workspace-specific type). A polymorphism-layer type substitution is not viable because
    /// System.Text.Json forbids registering one derived type under two discriminators (which the
    /// round-trip of both the base and the workspace-specific <c>$type</c> would require) and
    /// because <see cref="WorkspaceContentDock"/> derives from the Avalonia — not the Mvvm —
    /// <c>DocumentDock</c> hierarchy.
    /// </summary>
    internal static void MigrateBaseDocumentDocksToWorkspaceContentDock(IDockable? dockable)
    {
        var visited = new HashSet<IDockable>(ReferenceEqualityComparer.Instance);
        MigrateBaseDocumentDocksToWorkspaceContentDock(dockable, visited);
    }

    private static void MigrateBaseDocumentDocksToWorkspaceContentDock(IDockable? dockable, HashSet<IDockable> visited)
    {
        if (dockable is null || !visited.Add(dockable))
        {
            return;
        }

        if (dockable is IRootDock rootDock)
        {
            // #1335: also descend into floating-window layouts so a base DocumentDock persisted
            // inside a Window subtree is migrated too.
            MigrateBaseDocumentDocksToWorkspaceContentDock(rootDock.Window?.Layout, visited);
            if (rootDock.Windows is not null)
            {
                foreach (var window in rootDock.Windows)
                {
                    MigrateBaseDocumentDocksToWorkspaceContentDock(window.Layout, visited);
                }
            }
        }

        if (dockable is not IDock dock || dock.VisibleDockables is null)
        {
            return;
        }

        var children = dock.VisibleDockables;
        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child is IDocumentDock and not WorkspaceContentDock and not WorkspacesPaneDock)
            {
                var replacement = ConvertToWorkspaceContentDock((IDocumentDock)child);
                children[i] = replacement;

                if (ReferenceEquals(dock.ActiveDockable, child))
                {
                    dock.ActiveDockable = replacement;
                }

                if (ReferenceEquals(dock.DefaultDockable, child))
                {
                    dock.DefaultDockable = replacement;
                }

                if (ReferenceEquals(dock.FocusedDockable, child))
                {
                    dock.FocusedDockable = replacement;
                }

                child = replacement;
            }

            MigrateBaseDocumentDocksToWorkspaceContentDock(child, visited);
        }

        // #1335: also descend into AD/DD/FD references so a base DocumentDock reachable only via an
        // active-dockable chain (legacy inline clone) is migrated. The reference visited-set stops
        // the common case where these alias a VisibleDockables child already handled above.
        MigrateBaseDocumentDocksToWorkspaceContentDock(dock.ActiveDockable, visited);
        MigrateBaseDocumentDocksToWorkspaceContentDock(dock.DefaultDockable, visited);
        MigrateBaseDocumentDocksToWorkspaceContentDock(dock.FocusedDockable, visited);
    }

    /// <summary>
    /// Builds a <see cref="WorkspaceContentDock"/> that carries the full layout state of the
    /// given source document dock. Copies every readable/writable <see cref="IDockable"/>,
    /// <see cref="IDock"/>, and <see cref="IDocumentDock"/> interface property (excluding
    /// commands and the <c>Owner</c>/<c>Factory</c>/<c>OriginalOwner</c> runtime back-references,
    /// which <see cref="WorkspaceDockFactory.InitLayout"/> re-wires afterwards) so the substituted
    /// dock is a lossless replacement of the persisted base <c>DocumentDock</c>.
    /// </summary>
    private static WorkspaceContentDock ConvertToWorkspaceContentDock(IDocumentDock source)
    {
        var replacement = new WorkspaceContentDock();

        foreach (var property in s_documentDockCopyableProperties)
        {
            property.SetValue(replacement, property.GetValue(source));
        }

        if (replacement.VisibleDockables is not null)
        {
            foreach (var childDockable in replacement.VisibleDockables)
            {
                childDockable.Owner = replacement;
            }
        }

        return replacement;
    }

    private static readonly IReadOnlyList<System.Reflection.PropertyInfo> s_documentDockCopyableProperties =
        BuildDocumentDockCopyableProperties();

    private static IReadOnlyList<System.Reflection.PropertyInfo> BuildDocumentDockCopyableProperties()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<System.Reflection.PropertyInfo>();

        var interfaces = new List<Type> { typeof(IDocumentDock) };
        interfaces.AddRange(typeof(IDocumentDock).GetInterfaces());

        foreach (var iface in interfaces)
        {
            foreach (var property in iface.GetProperties())
            {
                if (!property.CanRead || !property.CanWrite)
                {
                    continue;
                }

                if (typeof(System.Windows.Input.ICommand).IsAssignableFrom(property.PropertyType))
                {
                    continue;
                }

                // Owner/Factory/OriginalOwner are runtime back-references that InitLayout re-wires.
                if (property.Name is "Owner" or "Factory" or "OriginalOwner")
                {
                    continue;
                }

                if (seen.Add(property.Name))
                {
                    result.Add(property);
                }
            }
        }

        return result;
    }

    internal string? FindWorkspacePaneIdForTab(string tabId)
    {
        foreach (var pane in this.WorkspacePanes)
        {
            if (pane.Tabs.Any(t => string.Equals(t.Id, tabId, StringComparison.Ordinal)))
                return pane.Id;
        }
        return null;
    }

    private static async Task DisposeWorkspaceTabAsync(
        WorkspaceTabViewModel workspaceTab)
    {
        await workspaceTab.DisposeAsync();
    }

    public void OnDockableTabClosed(WorkspaceTabViewModel tabVm)
    {
        foreach (var pane in WorkspacePanes)
        {
            if (pane.Tabs.Contains(tabVm))
            {
                pane.HandleChildTabClosed(tabVm);
                break;
            }
        }
        this.UpdateUnreadAttentionState(tabVm.Entity);
        _ = DisposeWorkspaceTabAsync(tabVm);
    }

    private async Task OpenEntityBrowserTabAsync()
    {
        const string entityBrowserTabId = "entity-browser-tab";

        await this.EnsureWorkspaceLoadedAsync();
        if (this.selectedWorkspacePane?.ContentLayout is { } layout)
        {
            var documentDock = this.FindDocumentDock(layout);
            var existingDocument = documentDock?.VisibleDockables
                ?.OfType<WorkspaceDocument>()
                .FirstOrDefault(d => string.Equals(d.Id, entityBrowserTabId, StringComparison.Ordinal));
            if (existingDocument is not null)
            {
                this.dockFactory.SetActiveDockable(existingDocument);
                this.dockFactory.SetFocusedDockable(documentDock!, existingDocument);
                return;
            }
        }

        var subscribedGet = await this.EntityBroker.SubscribeGetAsync(
            new GetRequest
            {
                Entities =
                [
                    new GetEntityRequest
                    {
                        EntityName = EntityName.Root,
                        EnumerateChildren = EnumerateChildrenAction.EnumerateSelf,
                    },
                    new GetEntityRequest
                    {
                        EntityName = EntityName.Root,
                        EnumerateChildren = EnumerateChildrenAction.EnumerateChildren,
                    },
                ],
                Timestamps = [null],
            });

        var entityBrowserTab = new EntityBrowserWorkspaceTabViewModel(
            this.EntityBroker,
            subscribedGet,
            this.fieldEditorFactory)
        {
            Id = entityBrowserTabId,
            Title = "Entity Browser",
            DockRegion = "full",
        };

        await this.OpenTabAsync(entityBrowserTab);
    }

    private async Task<EntitySnapshot?> LoadSingleEntitySnapshotAsync(
        GetEntityRequest request)
    {
        var entities = await this.EntityBroker.GetEntitiesAsync([request], this.lifetime.Token);
        return entities.FirstOrDefault()?.Snapshot;
    }

    private IReadOnlyCollection<GetEntityRequest> BuildWorkspaceEntityRequests(
        JsonElement workspaceData)
    {
        var requests = new List<GetEntityRequest>();
        var seenNames = new HashSet<EntityName>();

        // Collect tab declarations from the new tabs[] property first, then fall back to legacy regions[].
        var tabDeclarations = CollectTabDeclarations(workspaceData);
        foreach (var tab in tabDeclarations)
        {
            if (tab.ValueKind != JsonValueKind.Object
                || !tab.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.Object
                || !content.TryGetProperty("target-entity-name", out var targetEntityName))
            {
                continue;
            }

            var entityName = ReadEntityName(targetEntityName);
            if (entityName is null || !seenNames.Add(entityName.Value))
            {
                continue;
            }

            requests.Add(new GetEntityRequest
            {
                EntityName = entityName,
            });
        }

        return requests;
    }

    /// <summary>
    /// Collects tab declarations from workspaceData, preferring the new <c>tabs</c> array
    /// and falling back to flattening the legacy <c>regions[].tabs</c>.
    /// </summary>
    internal static IReadOnlyList<JsonElement> CollectTabDeclarations(JsonElement workspaceData)
    {
        // Prefer new top-level tabs array
        if (workspaceData.TryGetProperty("tabs", out var tabsElement)
            && tabsElement.ValueKind == JsonValueKind.Array)
        {
            return tabsElement.EnumerateArray()
                .Where(t => t.ValueKind == JsonValueKind.Object)
                .ToList();
        }

        // Legacy: flatten regions[].tabs
        if (!workspaceData.TryGetProperty("regions", out var regions)
            || regions.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<JsonElement>();
        foreach (var region in regions.EnumerateArray())
        {
            if (region.ValueKind != JsonValueKind.Object
                || !region.TryGetProperty("tabs", out var tabs)
                || tabs.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var tab in tabs.EnumerateArray())
            {
                if (tab.ValueKind == JsonValueKind.Object)
                {
                    result.Add(tab);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Creates a <see cref="WorkspaceTabViewModel"/> from a <see cref="DockTabDescriptor"/>
    /// by fetching the referenced entity (if any) and constructing the appropriate tab type.
    /// </summary>
    private async Task<WorkspaceTabViewModel?> CreateTabViewModelFromDescriptorAsync(
        SubscribedEntityViewModel workspaceEntity,
        DockTabDescriptor descriptor,
        string tabId)
    {
        this.lifetime.Token.ThrowIfCancellationRequested();
        switch (descriptor)
        {
            case AgentSessionDockTabDescriptor agentDesc:
                if (Guid.TryParse(agentDesc.EntityId, out var agentGuid))
                {
                    var entityId = new EntityId(agentGuid);
                    var entities = await this.EntityBroker!.GetEntitiesAsync(
                        [new GetEntityRequest { EntityId = entityId }], this.lifetime.Token);
                    this.lifetime.Token.ThrowIfCancellationRequested();
                    var entity = entities.FirstOrDefault();
                    if (entity is not null && this.openAgentSessionShortcutHandler is not null)
                    {
                        // #1190: guarantee a non-empty title so the restored tab header
                        // never renders blank when both the descriptor's Title and the
                        // entity's DisplayName are empty.
                        var restoredAgentTitle =
                            !string.IsNullOrEmpty(agentDesc.Title) ? agentDesc.Title :
                            !string.IsNullOrEmpty(entity.DisplayName) ? entity.DisplayName :
                            entity.EntityId.Value.ToString();
                        var agentTab = await this.openAgentSessionShortcutHandler
                            .TryCreateAgentSessionTabForRestoreAsync(
                                new CreateAgentSessionTabForRestoreRequest
                                {
                                    MainWindowViewModel = this,
                                    AgentSessionEntity = entity,
                                    TabId = tabId,
                                    Title = restoredAgentTitle,
                                    DockRegion = null,
                                }, this.lifetime.Token);
                        if (agentTab is not null)
                        {
                            agentTab.IsTitleExplicit = agentDesc.IsTitleExplicit;
                            return agentTab;
                        }
                    }
                }
                break;

            case EntityDockTabDescriptor entityDesc:
                if (Guid.TryParse(entityDesc.EntityId, out var entityGuid))
                {
                    var entityId = new EntityId(entityGuid);
                    var entities = await this.EntityBroker!.GetEntitiesAsync(
                        [new GetEntityRequest { EntityId = entityId }], this.lifetime.Token);
                    this.lifetime.Token.ThrowIfCancellationRequested();
                    var entity = entities.FirstOrDefault();
                    if (entity is not null)
                    {
                        // #1190: cascade to a non-empty last-resort label so the tab header
                        // never renders blank even when descriptor Title and display-name
                        // are both empty (e.g. stale descriptor + async DisplayName load).
                        var restoredTitle =
                            !string.IsNullOrEmpty(entityDesc.Title) ? entityDesc.Title :
                            !string.IsNullOrEmpty(entity.DisplayName) ? entity.DisplayName :
                            entity.EntityId.Value.ToString();
                        if (entity.IsEntityType("view")
                            && !tabId.StartsWith("view-definition-", StringComparison.Ordinal))
                        {
                            var viewTab = await this.CreateViewTabAsync(entity, tabId, restoredTitle);
                            viewTab.IsTitleExplicit = entityDesc.IsTitleExplicit;
                            return viewTab;
                        }
                        return new EntityWorkspaceTabViewModel(this.EntityBroker, this.entityTypeViewCatalog, this)
                        {
                            Id = tabId,
                            Title = restoredTitle,
                            IsTitleExplicit = entityDesc.IsTitleExplicit,
                            Entity = entity,
                            DockRegion = "full",
                        };
                    }
                }
                break;

            case BrowserDockTabDescriptor browserDesc:
                if (!string.IsNullOrWhiteSpace(browserDesc.Url))
                {
                    return new WebViewModel(browserDesc.Url, this, titleFixed: browserDesc.IsTitleExplicit)
                    {
                        Id = tabId,
                        Title = !string.IsNullOrEmpty(browserDesc.Title) ? browserDesc.Title : browserDesc.Url,
                        DockRegion = "full",
                    };
                }
                break;
        }

        return null;
    }

    private async Task<WorkspaceTabViewModel?> TryFetchWorkspaceTabAsync(JsonElement tab)
    {
        this.lifetime.Token.ThrowIfCancellationRequested();
        if (!tab.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // Resolve entity from target-entity-name (async, handles both entity-id and entity-name refs)
        var reference = content.TryReadEntityReference("target-entity-name");
        if (reference.HasValue)
        {
            GetEntityRequest request;
            if (reference.Value.EntityName is { } entityName)
            {
                request = new GetEntityRequest { EntityName = entityName };
            }
            else if (reference.Value.EntityId is { } entityId)
            {
                request = new GetEntityRequest { EntityId = entityId };
            }
            else
            {
                return null;
            }

            var fetched = await this.EntityBroker!.GetEntitiesAsync([request], this.lifetime.Token);
            this.lifetime.Token.ThrowIfCancellationRequested();
            var targetEntity = fetched.FirstOrDefault();
            if (targetEntity is not null)
            {
                return await this.CreateTabFromEntityAsync(tab, content, targetEntity);
            }
        }

        // Fall back to URL-based tab
        if (content.TryGetProperty("url", out var url)
            && url.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(url.GetString()))
        {
            return new WebViewModel(url.GetString()!, this)
            {
                Id = ReadString(tab, "tab-id") ?? url.GetString()!,
                Title = ReadString(tab, "title") ?? url.GetString()!,
                DockRegion = ReadString(tab, "dock") ?? "full",
            };
        }

        return null;
    }

    private async Task<WorkspaceTabViewModel?> CreateTabFromEntityAsync(
        JsonElement tab,
        JsonElement content,
        SubscribedEntityViewModel targetEntity)
    {
        var tabId = ReadString(tab, "tab-id");
        var title = ReadString(tab, "title");
        var dockRegion = ReadString(tab, "dock");

        // #1129: Route the workspace-open/restore path through the Open shortcut pipeline
        // so any interactive entity type (external browser, agent-session, shell, and any
        // future handler) reconstitutes into its correct tab kind — not the generic entity
        // card. The pipeline preserves the persisted tab-id/title/dock so the restored dock
        // layout remains stable. Falls back to the generic EntityWorkspaceTabViewModel for
        // non-interactive entities (no handler claims Open, or the handler declines).
        var restoredTab = await this.shortcutManager.TryCreateTabForRestoreAsync(
            this, Shortcut.Open, targetEntity, tabId, title, dockRegion);
        if (restoredTab is not null)
        {
            return restoredTab;
        }

        // Default: generic entity view
        return new EntityWorkspaceTabViewModel(this.EntityBroker, this.entityTypeViewCatalog, this)
        {
            Id = tabId ?? targetEntity.EntityId.ToString(),
            Title = title ?? targetEntity.DisplayName,
            Entity = targetEntity,
            DockRegion = dockRegion ?? "full",
        };
    }

    private async Task<WorkspacePaneViewModel> CreateWorkspacePaneAsync(
        SubscribedEntityViewModel workspaceEntity,
        JsonElement workspaceData)
    {
        var workspacePane = new WorkspacePaneViewModel(workspaceEntity, null, this.CloseWorkspaceCommand, this.SaveWorkspacePaneAsync);
        
        // Create this workspace's own dock layout for its content tabs
        workspacePane.ContentLayout = this.dockFactory.CreateWorkspaceContentLayout(workspacePane);
        this.SubscribeToInnerDockChanges(workspacePane);
        
        var tabs = new List<WorkspaceTabViewModel>();

        if (workspaceData.TryGetProperty("regions", out var workspaceRegions)
            && workspaceRegions.ValueKind == JsonValueKind.Array)
        {
            foreach (var region in workspaceRegions.EnumerateArray())
            {
                if (region.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                // Extract all tabs from this region
                if (region.TryGetProperty("tabs", out var regionTabs)
                    && regionTabs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tab in regionTabs.EnumerateArray())
                    {
                        if (tab.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var workspaceTab = await this.TryReadWorkspaceTabContentAsync(tab);
                        if (workspaceTab is not null)
                        {
                            tabs.Add(workspaceTab);
                        }
                    }
                }
            }
        }

        // If no tabs found, create a default tab for the workspace entity
        if (tabs.Count == 0)
        {
            tabs.Add(new EntityWorkspaceTabViewModel(this.EntityBroker, this.entityTypeViewCatalog, this)
            {
                Id = workspaceEntity.EntityId.ToString(),
                Title = workspaceEntity.DisplayName,
                Entity = workspaceEntity,
                DockRegion = "full",
            });
        }

        // Add all tabs to this workspace's ContentLayout and to pane.Tabs
        // ItemsSource wiring means pane.Tabs.Add() automatically creates the WorkspaceDocument.
        if (workspacePane.ContentLayout is not null)
        {
            foreach (var tab in tabs)
            {
                workspacePane.Tabs.Add(tab);
            }
        }

        return workspacePane;
    }

    private async Task<WorkspaceTabViewModel?> TryReadWorkspaceTabContentAsync(
        JsonElement tab)
    {
        if (!tab.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // Try entity reference through the broker
        if (this.entityBroker?.TryGetReferencedEntity(content, "target-entity-name", out var targetEntity) == true
            && targetEntity is not null)
        {
            var tabId = ReadString(tab, "tab-id");
            var title = ReadString(tab, "title");
            var dockRegion = ReadString(tab, "dock");

            // #1129: Route the workspace-open/restore path through the Open shortcut
            // pipeline so any interactive entity type (external browser, agent-session,
            // shell, and any future handler) reconstitutes into its correct tab kind — not
            // the generic entity card. Preserves the persisted tab-id / title / dock so the
            // restored dock layout remains stable. Falls through to the generic entity
            // card only when no interactive handler claims the entity.
            var restoredTab = await this.shortcutManager.TryCreateTabForRestoreAsync(
                this, Shortcut.Open, targetEntity, tabId, title, dockRegion);
            if (restoredTab is not null)
            {
                return restoredTab;
            }

            // Default entity view
            return new EntityWorkspaceTabViewModel(this.EntityBroker, this.entityTypeViewCatalog, this)
            {
                Id = tabId ?? targetEntity.EntityId.ToString(),
                Title = title ?? targetEntity.DisplayName,
                Entity = targetEntity,
                DockRegion = dockRegion ?? "full",
            };
        }

        if (content.TryGetProperty("url", out var url)
            && url.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(url.GetString()))
        {
            return new WebViewModel(url.GetString()!, this)
            {
                Id = ReadString(tab, "tab-id") ?? url.GetString()!,
                Title = ReadString(tab, "title") ?? url.GetString()!,
                DockRegion = ReadString(tab, "dock") ?? "full",
            };
        }

        return null;
    }

    private async Task OpenStartupWorkspaceAsync()
    {
        var defaultWorkspaceIds = await this.QueryDefaultWorkspaceIdsAsync();
        this.lifetime.Token.ThrowIfCancellationRequested();
        if (defaultWorkspaceIds.Count > 0)
        {
            foreach (var workspaceId in defaultWorkspaceIds)
            {
                this.lifetime.Token.ThrowIfCancellationRequested();
                await this.OpenWorkspaceAsync(new GetEntityRequest { EntityId = workspaceId }, awaitPopulation: true);
            }

            return;
        }

        await this.OpenWorkspaceAsync(
            new GetEntityRequest
            {
                EntityName = new EntityName("workspaces", "getting-started-workspace"),
            }, awaitPopulation: true);
    }

    private async Task<SubscribedEntityViewModel?> LoadNavigationSubscriptionAsync()
    {
        var mainViewRequest = new GetEntityRequest
        {
            EntityName = new EntityName("views", "main"),
        };

        var mainViewEntities = await this.EntityBroker.GetEntitiesAsync([mainViewRequest], this.lifetime.Token);
        var mainViewEntity = mainViewEntities.FirstOrDefault();
        if (mainViewEntity?.Snapshot.Data is not JsonElement mainViewData)
        {
            return null;
        }

        var requests = new List<GetEntityRequest>
        {
            mainViewRequest,
        };

        if (mainViewData.TryGetProperty("sub-views", out var subViews)
            && subViews.ValueKind == JsonValueKind.Array)
        {
            foreach (var subView in subViews.EnumerateArray())
            {
                if (TryReadEntityRequest(subView, "view-entity-id", out var request))
                {
                    requests.Add(request);
                }
            }
        }

        await this.EntityBroker!.GetEntitiesAsync(requests, this.lifetime.Token);
        return mainViewEntity;
    }

    private async Task EnsureWorkspaceLoadedAsync()
    {
        if (!string.Equals(this.SelectedWorkspacePane.Id, DefaultWorkspaceId, StringComparison.Ordinal))
            return;

        if (this.configuration?.SkipStartupWorkspace == true)
        {
            if (this.SelectedWorkspacePane.ContentLayout is null)
            {
                this.SelectedWorkspacePane.ContentLayout = this.dockFactory.CreateWorkspaceContentLayout(this.SelectedWorkspacePane);
                this.SubscribeToInnerDockChanges(this.SelectedWorkspacePane);
            }
            return;
        }

        await this.OpenGettingStartedWorkspaceAsync();
    }

    private async Task OpenGettingStartedWorkspaceAsync()
    {
        var defaultWorkspaceIds = await this.QueryDefaultWorkspaceIdsAsync();
        if (defaultWorkspaceIds.Count > 0)
        {
            foreach (var workspaceId in defaultWorkspaceIds)
            {
                await this.OpenWorkspaceAsync(new GetEntityRequest { EntityId = workspaceId });
            }

            return;
        }

        await this.OpenWorkspaceAsync(
            new GetEntityRequest
            {
                EntityName = new EntityName("workspaces", "getting-started-workspace"),
            });
    }

    private async Task<IReadOnlyList<EntityId>> QueryDefaultWorkspaceIdsAsync()
    {
        if (this.entityBroker is not { } broker)
        {
            return [];
        }

        var profileId = broker.EntityRepository.WorkspaceEntitySession.UserComputerProfileEntityId;
        if (profileId == default)
        {
            return [];
        }

        var queryResult = await broker.EntityRepository.DataAccessLayer.QueryAsync(
            new QueryRequest
            {
                Clauses =
                [
                    new TopLevelQueryClause
                    {
                        ClauseIdentifier = new QueryClauseIdentifier("default-workspaces"),
                        Clause = new AndQueryClause
                        {
                            Clauses =
                            [
                                new EntityTypeQueryClause { EntityTypeNames = new EntityTypeNameSet(["default"]) },
                                new EntityFieldQueryClause
                                {
                                    FieldPath = new FieldPath("participants", "applied-to"),
                                    ComparisonOperator = FieldComparisonOperator.Equals,
                                    Value = JsonSerializer.SerializeToElement(profileId.Value.ToString()),
                                },
                            ],
                        },
                    },
                ],
            }, this.lifetime.Token);

        var workspaceIds = new List<EntityId>();
        foreach (var snapshot in queryResult.Batches.SelectMany(static batch => batch.Entities))
        {
            if (snapshot.Data is not { } data
                || !data.TryGetProperty("participants", out var participants)
                || !participants.TryGetProperty("value", out var valueElement))
            {
                continue;
            }

            var reference = valueElement.TryReadEntityReference();
            if (reference?.EntityId is { } entityId)
            {
                workspaceIds.Add(entityId);
            }
        }

        return workspaceIds;
    }


    private static string? ReadString(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = property.GetString();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static string? ReadPrimaryName(
        JsonElement element)
    {
        if (!element.TryGetProperty("names", out var names)
            || names.ValueKind != JsonValueKind.Array
            || names.GetArrayLength() == 0)
        {
            return null;
        }

        var first = names[0];
        if (first.ValueKind == JsonValueKind.String)
        {
            return first.GetString();
        }

        if (first.ValueKind == JsonValueKind.Array)
        {
            var parts = first.EnumerateArray()
                .Where(static item => item.ValueKind == JsonValueKind.String)
                .Select(static item => item.GetString())
                .Where(static value => !string.IsNullOrWhiteSpace(value));
            return string.Join("/", parts!);
        }

        return null;
    }

    private static EntityName? ReadEntityName(
        JsonElement property)
    {
        return property.TryReadEntityName();
    }

    private static bool TryReadPrimaryEntityName(
        JsonElement element,
        out EntityName entityName)
    {
        entityName = default;
        if (!element.TryGetProperty("names", out var namesElement)
            || namesElement.ValueKind != JsonValueKind.Array
            || namesElement.GetArrayLength() == 0)
        {
            return false;
        }

        var firstName = namesElement[0].TryReadEntityName();
        if (firstName is null)
        {
            return false;
        }

        entityName = firstName.Value;
        return true;
    }

    private static string GetWorkspaceRequestDisplayText(
        GetEntityRequest request)
    {
        if (request.EntityName is EntityName entityName)
        {
            return string.Join("/", entityName.Components);
        }

        if (request.EntityId is EntityId entityId)
        {
            return entityId.ToString();
        }

        return "workspace";
    }

    private static string GetWorkspaceRequestKey(
        GetEntityRequest request)
    {
        if (request.EntityName is EntityName entityName)
        {
            return JsonSerializer.Serialize(entityName.Components);
        }

        if (request.EntityId is EntityId entityId)
        {
            return entityId.ToString();
        }

        return "unknown";
    }

    private static bool TryReadSubViewGetRequest(
        JsonElement subView,
        InterestCatalog? interestCatalog,
        out GetRequest getRequest)
    {
        getRequest = null!;
        if (!subView.TryGetProperty("get-entity", out var getEntitiesElement)
            || getEntitiesElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var getEntities = new List<GetEntityRequest>();
        foreach (var getEntityElement in getEntitiesElement.EnumerateArray())
        {
            if (TryReadGetEntityRequest(getEntityElement, interestCatalog, out var getEntityRequest))
            {
                getEntities.Add(getEntityRequest);
            }
        }

        if (getEntities.Count == 0)
        {
            return false;
        }

        var declared = TryReadGetRelationshipRequests(subView, "relationships-to-return", out var relationshipsToReturn)
            ? relationshipsToReturn
            : null;

        getRequest = new GetRequest
        {
            Entities = getEntities,
            RelationshipsToReturn = MergeInterestRelationships(declared, interestCatalog),
            Timestamps = TryReadTimestamps(subView, "timestamps", out var timestamps)
                ? timestamps
                : [null],
        };
        return true;
    }

    private static bool TryReadSubViewQueryRequest(
        JsonElement subView,
        InterestCatalog? interestCatalog,
        out QueryRequest queryRequest)
    {
        queryRequest = null!;
        if (!subView.TryGetProperty("query", out var queryElement)
            || queryElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var deserialized = queryElement.Deserialize<QueryRequest>(WebDataAccessJsonSerialization.Options);
        if (deserialized is null || deserialized.Clauses.Count == 0)
        {
            return false;
        }

        var declared = TryReadGetRelationshipRequests(subView, "relationships-to-return", out var relationshipsToReturn)
            ? relationshipsToReturn
            : null;

        queryRequest = deserialized with
        {
            RelationshipsToReturn = MergeInterestRelationships(declared, interestCatalog),
        };
        return true;
    }

    private static bool TryReadGetEntityRequest(
        JsonElement getEntityElement,
        InterestCatalog? interestCatalog,
        out GetEntityRequest getEntityRequest)
    {
        getEntityRequest = null!;
        if (getEntityElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        EntityId? entityId = null;
        if (getEntityElement.TryGetProperty("entity-id", out var entityIdElement)
            && entityIdElement.ValueKind == JsonValueKind.String
            && Guid.TryParse(entityIdElement.GetString(), out var parsedEntityId))
        {
            entityId = new EntityId(parsedEntityId);
        }

        EntityName? entityName = null;
        if (getEntityElement.TryGetProperty("entity-name", out var entityNameElement))
        {
            entityName = entityNameElement.TryReadEntityName();
        }

        EntityTypeNameSet? entityTypeNameSet = null;
        if (TryReadStringArray(getEntityElement, "entity-type-names", out var entityTypeNames))
        {
            entityTypeNameSet = new EntityTypeNameSet(entityTypeNames!);
        }

        if (entityId is null && entityName is null && entityTypeNameSet is null)
        {
            return false;
        }

        var enumerateChildren = EnumerateChildrenAction.EnumerateSelf;
        if (getEntityElement.TryGetProperty("enumerate-children", out var enumerateChildrenElement)
            && enumerateChildrenElement.ValueKind == JsonValueKind.String
            && !TryReadEnumerateChildrenAction(enumerateChildrenElement.GetString(), out enumerateChildren))
        {
            return false;
        }

        var declared = TryReadGetRelationshipRequests(getEntityElement, "relationships-to-return", out var relationshipsToReturn)
            ? relationshipsToReturn
            : null;

        getEntityRequest = new GetEntityRequest
        {
            EntityId = entityId,
            EntityName = entityName,
            EnumerateChildren = enumerateChildren,
            EntityTypeNames = entityTypeNameSet,
            RelationshipsToReturn = MergeInterestRelationships(declared, interestCatalog),
        };
        return true;
    }

    private static bool TryReadGetRelationshipRequests(
        JsonElement parentElement,
        string propertyName,
        out IReadOnlyCollection<GetRelationshipRequest> getRelationshipRequests)
    {
        getRelationshipRequests = Array.Empty<GetRelationshipRequest>();
        if (!parentElement.TryGetProperty(propertyName, out var relationshipsElement)
            || relationshipsElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var parsed = new List<GetRelationshipRequest>();
        foreach (var relationshipElement in relationshipsElement.EnumerateArray())
        {
            if (relationshipElement.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            RelationshipTypeNameSet? relationshipTypeNames = null;
            if (TryReadStringArray(relationshipElement, "relationship-type-names", out var relationshipTypeNameValues))
            {
                relationshipTypeNames = new RelationshipTypeNameSet(relationshipTypeNameValues!);
            }

            RoleNameSet? relationshipRoleNames = null;
            if (TryReadStringArray(relationshipElement, "relationship-role-names", out var relationshipRoleNameValues))
            {
                relationshipRoleNames = new RoleNameSet(relationshipRoleNameValues!);
            }

            parsed.Add(
                new GetRelationshipRequest
                {
                    RelationshipTypeNames = relationshipTypeNames,
                    RelationshipRoleNames = relationshipRoleNames,
                });
        }

        getRelationshipRequests = parsed;
        return true;
    }

    private static bool TryReadStringArray(
        JsonElement parentElement,
        string propertyName,
        out string[]? values)
    {
        values = null;
        if (!parentElement.TryGetProperty(propertyName, out var arrayElement)
            || arrayElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var parsedValues = arrayElement.EnumerateArray()
            .Where(static item => item.ValueKind == JsonValueKind.String)
            .Select(static item => item.GetString())
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .ToArray();
        if (parsedValues.Length == 0)
        {
            return false;
        }

        values = parsedValues!;
        return true;
    }

    private static bool TryReadEnumerateChildrenAction(
        string? value,
        out EnumerateChildrenAction enumerateChildrenAction)
    {
        enumerateChildrenAction = EnumerateChildrenAction.EnumerateSelf;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (value.Equals("self", StringComparison.Ordinal))
        {
            enumerateChildrenAction = EnumerateChildrenAction.EnumerateSelf;
            return true;
        }

        if (value.Equals("children", StringComparison.Ordinal))
        {
            enumerateChildrenAction = EnumerateChildrenAction.EnumerateChildren;
            return true;
        }

        if (value.Equals("all-children", StringComparison.Ordinal))
        {
            enumerateChildrenAction = EnumerateChildrenAction.EnumerateAllChildren;
            return true;
        }

        return Enum.TryParse(value, ignoreCase: true, out enumerateChildrenAction);
    }

    private static bool TryReadTimestamps(
        JsonElement parentElement,
        string propertyName,
        out IReadOnlyCollection<Timestamp?> timestamps)
    {
        timestamps = Array.Empty<Timestamp?>();
        if (!parentElement.TryGetProperty(propertyName, out var timestampsElement)
            || timestampsElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var parsedTimestamps = new List<Timestamp?>();
        foreach (var timestampElement in timestampsElement.EnumerateArray())
        {
            if (timestampElement.ValueKind == JsonValueKind.Null)
            {
                parsedTimestamps.Add(null);
                continue;
            }

            if (timestampElement.ValueKind != JsonValueKind.Object
                || !timestampElement.TryGetProperty("datetime", out var dateTimeElement)
                || dateTimeElement.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(dateTimeElement.GetString(), out var dateTimeOffset)
                || !timestampElement.TryGetProperty("change-id", out var changeIdElement)
                || changeIdElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(changeIdElement.GetString()))
            {
                continue;
            }

            parsedTimestamps.Add(new Timestamp(dateTimeOffset, changeIdElement.GetString()!));
        }

        timestamps = parsedTimestamps;
        return true;
    }

    private static bool TryReadEntityRequest(
        JsonElement parent,
        string propertyName,
        out GetEntityRequest request)
    {
        request = null!;
        if (!parent.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.String)
        {
            var text = property.GetString();
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            if (Guid.TryParse(text, out _))
            {
                request = new GetEntityRequest
                {
                    EntityId = new EntityId(text),
                };
                return true;
            }
        }

        var entityName = ReadEntityName(property);
        if (entityName is null)
        {
            return false;
        }

        request = new GetEntityRequest
        {
            EntityName = entityName,
        };
        return true;
    }

    private static string? ReadLocalString(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.String)
        {
            return property.GetString();
        }

        if (property.ValueKind == JsonValueKind.Object)
        {
            var locale = CultureInfo.CurrentUICulture.Name;
            if (property.TryGetProperty(locale, out var localizedValue)
                && localizedValue.ValueKind == JsonValueKind.String)
            {
                return localizedValue.GetString();
            }

            var neutralLocale = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            if (property.TryGetProperty(neutralLocale, out localizedValue)
                && localizedValue.ValueKind == JsonValueKind.String)
            {
                return localizedValue.GetString();
            }

            if (property.TryGetProperty("default", out var defaultValue)
                && defaultValue.ValueKind == JsonValueKind.String)
            {
                return defaultValue.GetString();
            }
        }

        return null;
    }

    private static double? ReadDouble(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var value))
        {
            return value;
        }

        return null;
    }

    private void OnNotificationsChanged(object? sender, EventArgs e)
    {
        this.UpdateUnreadAttentionState();
    }

    private void UpdateUnreadAttentionState(params SubscribedEntityViewModel?[] removedEntities)
    {
        var notifications = this.notificationService.Notifications;
        var entityAttention = new Dictionary<EntityId, (SubscribedEntityViewModel Entity, bool HasUnread)>();
        foreach (var removedEntity in removedEntities)
        {
            if (removedEntity is not null)
            {
                removedEntity.HasUnreadAttention = false;
            }
        }

        foreach (var pane in this.WorkspacePanes)
        {
            var anyUnread = false;
            foreach (var tab in pane.Tabs)
            {
                var doc = pane.GetDocumentForTab(tab.Id);
                var hasUnread = doc is not null
                    && notifications.Any(n => n.TabKey == doc.Id && !n.IsRead);
                if (doc is not null)
                {
                    doc.HasUnreadNotification = hasUnread;
                }

                anyUnread |= hasUnread;
                if (tab.Entity is { } tabEntity)
                {
                    MergeEntityAttention(entityAttention, tabEntity, hasUnread);
                }
            }

            pane.AnyTabHasUnreadNotification = anyUnread;
            MergeEntityAttention(entityAttention, pane.Entity, anyUnread);
        }

        foreach (var (entity, hasUnread) in entityAttention.Values)
        {
            entity.HasUnreadAttention = hasUnread;
        }
    }

    private static void MergeEntityAttention(
        IDictionary<EntityId, (SubscribedEntityViewModel Entity, bool HasUnread)> entityAttention,
        SubscribedEntityViewModel entity,
        bool hasUnread)
    {
        if (entityAttention.TryGetValue(entity.EntityId, out var existing))
        {
            entityAttention[entity.EntityId] = (existing.Entity, existing.HasUnread || hasUnread);
        }
        else
        {
            entityAttention.Add(entity.EntityId, (entity, hasUnread));
        }
    }

    private void OnActiveDockableChanged(object? sender, global::Dock.Model.Core.Events.ActiveDockableChangedEventArgs e)
    {
        this.RaisePropertyChanged(nameof(this.ActiveAgentViewModel));
        if (e.Dockable is WorkspacePaneDocument paneDoc)
        {
            this.SelectedWorkspacePane = paneDoc.WorkspacePane;
            if (!this.navigatingViaHistory)
            {
                var activeTabId = this.ActiveTabId;
                if (activeTabId is not null)
                {
                    this.navigationHistoryService.Push(new NavigationEntry(new UiPath(paneDoc.WorkspacePane.Id, activeTabId)));
                }
            }

            // Mark the newly-visible pane's active content tab as seen. The tab is now on-screen
            // as a side-effect of the pane becoming active, so any unread notification indicator
            // for it should be cleared. Only the pane's currently-active tab is cleared;
            // background tabs retain their indicators. MarkRead is a no-op when there is no
            // unread notification, so it is safe to invoke unconditionally.
            var activeTab = paneDoc.WorkspacePane.SelectedTab
                ?? paneDoc.WorkspacePane.Tabs.FirstOrDefault();
            if (activeTab is not null)
            {
                this.notificationService.MarkRead(new NotificationTargetRequest
                {
                    TabId = activeTab.Id,
                    Kind = "chat-idle",
                });
                this.notificationService.MarkRead(new NotificationTargetRequest
                {
                    TabId = activeTab.Id,
                    Kind = "legacy",
                });
            }
        }
        else if (e.Dockable is WorkspaceDocument doc)
        {
            this.notificationService.MarkRead(new NotificationTargetRequest
            {
                TabId = doc.Id,
                Kind = "chat-idle",
            });
            this.notificationService.MarkRead(new NotificationTargetRequest
            {
                TabId = doc.Id,
                Kind = "legacy",
            });
            // Update the selected tab on the pane that owns this document
            var ownerPane = this.WorkspacePanes.FirstOrDefault(
                p => p.Tabs.Any(t => string.Equals(t.Id, doc.Id, StringComparison.Ordinal)));
            if (ownerPane is not null)
            {
                ownerPane.SelectedTab = doc.TabViewModel;
            }
            if (doc.TabViewModel is { } focusTab)
            {
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        // Older queued focus requests must not steal focus back into another
                        // region after cross-workspace navigation selects its final document.
                        if (ownerPane is not null
                            && this.WorkspacePanes.Contains(ownerPane)
                            && ReferenceEquals(this.SelectedWorkspacePane, ownerPane)
                            && doc.Owner is IDock owner
                            && ReferenceEquals(owner.ActiveDockable, doc)
                            && ReferenceEquals(GetOwningRoot(doc)?.FocusedDockable, doc))
                        {
                            focusTab.RequestFocusPrimaryControl();
                        }
                    },
                    Avalonia.Threading.DispatcherPriority.Input);
            }
        }
    }

    private static IRootDock? GetOwningRoot(IDockable dockable)
    {
        for (IDockable? current = dockable; current is not null; current = current.Owner)
            if (current is IRootDock root)
                return root;
        return null;
    }

    private async void OnNavigateNotification(int direction)
    {
        var notifications = this.notificationService.Notifications;
        var candidates = notifications
            .Where(n => !n.IsRead)
            .OrderByDescending(n => n.When)
            .ToList();
        if (candidates.Count == 0)
        {
            candidates = notifications
                .OrderByDescending(n => n.When)
                .ToList();
        }
        if (candidates.Count == 0) return;

        var activeId = this.ActiveTabId;
        var currentIndex = candidates.FindIndex(n => n.TabKey == activeId);
        int nextIndex;
        if (currentIndex < 0)
        {
            nextIndex = direction > 0 ? 0 : candidates.Count - 1;
        }
        else
        {
            nextIndex = ((currentIndex + direction) % candidates.Count + candidates.Count) % candidates.Count;
        }

        var target = candidates[nextIndex];
        if (await this.NavigateToNotificationTabAsync(target.TabKey))
        {
            this.notificationsViewModel?.OpenWithHighlight(target.TabKey);
        }
    }

    internal async Task<bool> NavigateToNotificationTabAsync(string tabId)
    {
        var workspacePaneId = this.notificationService.Notifications
            .FirstOrDefault(e => e.TabKey == tabId)
            ?.TabDescriptor.WorkspaceId;
        workspacePaneId ??= this.WorkspacePanes
            .FirstOrDefault(pane => pane.Tabs.Any(tab => string.Equals(tab.Id, tabId, StringComparison.Ordinal)))
            ?.Id;
        return await this.tabNavigator.NavigateAsync(
            new NavigationTarget { Path = UiPath.ForTab(workspacePaneId, tabId) },
            new NavigationOptions
            {
                PushHistory = true,
                MarkNotificationRead = true,
                FocusWindow = true,
            });
    }

    internal Task<bool> NavigateToTabAsync(UiPath path, bool openEntityIfNoTab = false) =>
        this.tabNavigator.NavigateAsync(
            new NavigationTarget { Path = path },
            new NavigationOptions
            {
                PushHistory = true,
                FocusWindow = true,
                OpenEntityIfNoTab = openEntityIfNoTab,
            });

    public void WireWindowFocus(Action focusWindow)
    {
        this.focusWindowAction = focusWindow;
    }

    internal void WireWindowActivation(Action<Window> activateWindow)
    {
        this.activateWindowAction = activateWindow;
    }

    /// <summary>
    /// #1341: lazily builds the <see cref="WorkspacePaneEnvironment"/> passed into every real
    /// workspace pane, bundling the window-scoped services the pane needs to own its per-pane
    /// concerns. Cached so all panes share one instance.
    /// </summary>
    private WorkspacePaneEnvironment GetWorkspacePaneEnvironment() =>
        this.workspacePaneEnvironment ??= new WorkspacePaneEnvironment
        {
            GetEntityBroker = () => this.entityBroker,
            DockFactory = this.dockFactory,
            NotificationService = this.notificationService,
            NavigationHistory = this.navigationHistoryService,
            TabFactory = this,
            IsPaneLive = pane => !this.lifetime.IsCancellationRequested && this.WorkspacePanes.Contains(pane),
            SelectPane = this.SelectAndActivateWorkspacePane,
            RunMruNavigationAfterActiveClose = this.RunMruNavigationAfterActiveClose,
        };

    Task<WorkspaceTabViewModel?> IWorkspaceTabFactory.CreateTabViewModelFromDescriptorAsync(
        SubscribedEntityViewModel workspaceEntity,
        DockTabDescriptor descriptor,
        string tabId) =>
        this.CreateTabViewModelFromDescriptorAsync(workspaceEntity, descriptor, tabId);

    Task<WorkspaceTabViewModel?> IWorkspaceTabFactory.TryFetchWorkspaceTabAsync(JsonElement tab) =>
        this.TryFetchWorkspaceTabAsync(tab);

    WorkspaceTabViewModel IWorkspaceTabFactory.CreateDefaultWorkspaceTab(SubscribedEntityViewModel workspaceEntity) =>
        new EntityWorkspaceTabViewModel(this.EntityBroker, this.entityTypeViewCatalog, this)
        {
            Id = workspaceEntity.EntityId.ToString(),
            Title = workspaceEntity.DisplayName,
            Entity = workspaceEntity,
            DockRegion = "full",
        };

    Task<bool> ITabNavigatorHost.ActivateTabByRequestAsync(NavigationRequest request) =>
        this.ActivateTabByRequestAsync(request);

    Task ITabNavigatorHost.OpenAgentForSessionAsync(string sessionKey) =>
        this.OpenAgentForSessionAsync(sessionKey);

    string? ITabNavigatorHost.SelectedWorkspacePaneId => this.SelectedWorkspacePane?.Id;

    bool ITabNavigatorHost.NavigatingViaHistory => this.navigatingViaHistory;

    void ITabNavigatorHost.FocusWindow(UiPath path) => this.FocusWindow(path);

    private void FocusWindow(UiPath path)
    {
        var document = this.WorkspacePanes
            .FirstOrDefault(pane => !path.HasWorkspace
                || string.Equals(pane.Id, path.WorkspaceId, StringComparison.Ordinal))
            ?.GetDocumentForTab(path.TabId ?? string.Empty);

        document ??= this.WorkspacePanes
            .Select(pane => pane.GetDocumentForTab(path.TabId ?? string.Empty))
            .FirstOrDefault(candidate => candidate is not null);

        if (document is not null)
        {
            foreach (var dockControl in this.dockFactory.DockControls.OfType<DockControl>())
            {
                for (IDockable? current = document; current is not null; current = current.Owner)
                {
                    if (!ReferenceEquals(current, dockControl.Layout))
                    {
                        continue;
                    }

                    if (TopLevel.GetTopLevel(dockControl) is Window window)
                    {
                        this.activateWindowAction(window);
                        return;
                    }
                }
            }
        }

        this.focusWindowAction?.Invoke();
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposalStarted, 1) != 0)
        {
            await this.disposal.Task;
            return;
        }

        Task startup;
        lock (this.initializationGate)
        {
            startup = this.initializationTask ?? this.visibleStartupTask ?? this.shellPreparationTask ?? this.entityBrokerTask;
        }
        var failures = new List<Exception>();
        void Clean(Action cleanup)
        {
            try { cleanup(); }
            catch (Exception exception) { failures.Add(exception); }
        }
        async ValueTask CleanAsync(Func<ValueTask> cleanup)
        {
            try { await cleanup(); }
            catch (Exception exception) { failures.Add(exception); }
        }

        await CleanAsync(() => new ValueTask(this.lifetime.CancelAsync()));
        if (this.ownedAccessHost is not null) { await CleanAsync(this.ownedAccessHost.DisposeAsync); }
        try
        {
            await startup;
        }
        catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested) { }
        catch (Exception exception) { failures.Add(exception); }
        Clean(this.refreshTimer.Stop);
        this.notificationService.NotificationsChanged -= this.OnNotificationsChanged;
        this.dockFactory.ActiveDockableChanged -= this.OnActiveDockableChanged;
        if (this.entityBroker is not null)
        {
            this.entityBroker.Changed -= this.OnEntityBrokerChanged;
        }
        Clean(() => this.notificationsViewModel?.Dispose());
        await CleanAsync(this.currentPopulation.DisposeAsync);
        if (this.scheduledToolRunner is not null) { await CleanAsync(this.scheduledToolRunner.DisposeAsync); }
        Clean(() => this.scheduledToolsPause?.Dispose());
        Clean(() => this.scheduledToolsRunning?.Dispose());
        Clean(() => this.runningAgentBrain?.Dispose());
        Clean(() => this.usageTracker?.Dispose());
        if (this.usageMetricsService is not null) { await CleanAsync(this.usageMetricsService.DisposeAsync); }
        if (this.devTunnelHostService is not null) { await CleanAsync(this.devTunnelHostService.DisposeAsync); }
        if (this.webHost is not null) { await CleanAsync(this.webHost.DisposeAsync); }
        if (this.transportComposition is not null) { await CleanAsync(this.transportComposition.DisposeAsync); }

        foreach (var pane in this.WorkspacePanes.ToArray())
        {
            foreach (var tab in pane.Tabs.ToArray())
            {
                await CleanAsync(() => new ValueTask(DisposeWorkspaceTabAsync(tab)));
            }
        }

        Clean(() => this.ConnectionStatus?.Dispose());
        Clean(() => this.interestCatalog?.Dispose());
        Clean(() => this.entityTypeCatalog?.Dispose());
        Clean(() => this.runningSessionDisplaySubscription?.Dispose());
        foreach (var lease in this.autoResumeLeases)
        {
            await CleanAsync(lease.DisposeAsync);
        }
        this.autoResumeLeases.Clear();
        if (this.entityBroker is not null)
        {
            await CleanAsync(this.entityBroker.EntityRepository.DisposeAsync);
        }
        else if (this.entityBrokerTask.IsCompletedSuccessfully)
        {
            await CleanAsync(this.entityBrokerTask.Result.EntityRepository.DisposeAsync);
        }
        await CleanAsync(base.DisposeAsync);
        if (this.ownsLoggerFactory && this.applicationServices.AgentPersistenceStoreCache is IAsyncDisposable ownedCache)
        {
            await CleanAsync(ownedCache.DisposeAsync);
        }
        Clean(this.lifetime.Dispose);
        if (this.ownsLoggerFactory) { Clean(this.loggerFactory.Dispose); }
        if (failures.Count > 0)
        {
            var failure = new AggregateException("Workspace shutdown did not complete cleanly.", failures);
            this.disposal.TrySetException(failure);
            throw failure;
        }
        this.disposal.TrySetResult();
    }
}
