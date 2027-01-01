using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Configuration;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Llm.Secrets;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.Access;
using Phantom.Workspaces.Services.Logging;
using Phantom.Workspaces.Transport;
using Phantom.Workspaces.ViewModels;

namespace Phantom.Workspaces.Tests;

internal sealed class MainGuiTestServices : IAsyncDisposable
{
    private ILoggerFactory? loggerFactory;
    private AccessHostServices? accessHost;
    private AgentPersistenceStoreCache? cache;
    internal MainWindowViewModel? Model { get; set; }

    internal ApplicationServices Create()
    {
        var storage = MainTestStorage.Path("gui-services");
        var logs = new LogDirectoryProvider(new WorkspacesConfiguration
        {
            LogDirectory = Path.Combine(storage, "logs"),
        }, configurationPath: null);
        this.loggerFactory = HostFileLoggerFactory.Create(logs.LogDirectory);
        this.accessHost = AccessHostServices.Create(new AccessHostOptions
        {
            PlatformSecretStore = new NullPlatformSecretStore(),
            Dispatch = action => Dispatcher.UIThread.Post(action),
            ReleaseMemoryFilePath = Path.Combine(storage, "release-memory.json"),
        });
        var host = this.accessHost;
        var presentationScope = host.GetPresentationScope;
        var factory = new AgentChatFactory(
            AgentPersistenceStoreFactory.CreateInMemory(),
            AgentServicesComposition.ComposeHostServices(
                host.Broker, this.loggerFactory, host.McpOAuthCredentials,
                host.RemoteCopilotProviders, presentationScope),
            TaskScheduler.Current);
        var registry = new TransportFactoryRegistryProvider();
        this.cache = new AgentPersistenceStoreCache(host.Broker, presentationScope,
            source => host.CreateDevTunnelIdentityRoute(source, CredentialUseKind.Application));
        return new ApplicationServices(
            new RunningAgentChatTable(factory, AgentSessionRuntimeContextFactory.FromProvider(registry)),
            this.cache, this.loggerFactory, host.Broker,
            logDirectoryProvider: logs, accessPresentationScope: presentationScope,
            mcpOAuthCredentials: host.McpOAuthCredentials, transportFactoryRegistryProvider: registry)
        {
            DevTunnelHostServiceFactory = host.CreateDevTunnelHostService,
            DevTunnelIdentityRouteFactory = host.CreateDevTunnelIdentityRoute,
            RemoteCopilotProviderCatalog = host.RemoteCopilotProviders,
        };
    }

    public async ValueTask DisposeAsync()
    {
        // Match default VM ownership: stop authorization before awaiting VM shutdown,
        // then retire cached stores and the rolling provider before outcome cleanup.
        List<Exception> failures = [];
        foreach (var resource in new IAsyncDisposable?[] { this.accessHost, this.Model, this.cache })
        {
            if (resource is null) continue;
            try
            {
                await resource.DisposeAsync();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }
        try
        {
            this.loggerFactory?.Dispose();
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }
        if (failures.Count > 0)
            throw new AggregateException("Default GUI service shutdown failed.", failures);
    }
}
