using System.Reflection;
using Avalonia.Headless.XUnit;
using Phantom.Workspaces.Testing.Storage;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.Access;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Configuration;

namespace Phantom.Workspaces.Tests;

public sealed class MainOrdinaryStorageTests : MainGuiTest
{
    [AvaloniaFact]
    public async Task CommonGuiFactory_DefaultServiceGraphWritesOnlyToCaseOwnedStorage()
    {
        var ignoredLogPath = MainTestStorage.Path("configuration-log-input");
        var configuration = new WorkspacesConfiguration { SkipStartupWorkspace = true, LogDirectory = ignoredLogPath };
        await using var model = MainWindowIntegrationTests.CreateTestMainWindowViewModel(configuration: configuration);
        var services = ServicesOf(model);
        var provider = Assert.IsAssignableFrom<Phantom.Workspaces.Services.Logging.ILogDirectoryProvider>(
            services.LogDirectoryProvider);
        Assert.StartsWith(ScenarioRoot() + Path.DirectorySeparatorChar, provider.LogDirectory);
        Assert.False(Path.GetRelativePath(AppContext.BaseDirectory, provider.LogDirectory)
            .StartsWith("logs" + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        var marker = "owned-default-service-graph-" + TestContext.Current.Test!.UniqueID;
        services.LoggerFactory.CreateLogger("OwnedDefaultServiceGraph").LogInformation("{Marker}", marker);
        Assert.Single(Directory.GetFiles(provider.LogDirectory, "phantom-workspaces-*.log"));
        Assert.Contains(marker, ProcessLogTestFile.ReadAll(provider.LogDirectory));
        Assert.Equal(ignoredLogPath, configuration.LogDirectory);
        Assert.False(Directory.Exists(ignoredLogPath));
        await using var second = MainWindowIntegrationTests.CreateTestMainWindowViewModel(configuration: configuration);
        Assert.NotEqual(provider.LogDirectory, ServicesOf(second).LogDirectoryProvider!.LogDirectory);

        var policy = MainGuiServiceLifetimeTests.PolicyOf(services);
        var storeField = typeof(ReleaseAuthorizationPolicy).GetField("store", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var store = Assert.IsType<ReleaseMemoryStore>(storeField.GetValue(policy));
        Assert.StartsWith(ScenarioRoot() + Path.DirectorySeparatorChar, store.FilePath);
        var request = Access.ReleaseAuthorizationContractTests.Request();
        request = request with { Credential = request.Credential with { Provider = CredentialProviderKind.StoredSecret } };
        await policy.CommitAsync(new() { Request = request, Scope = ReleaseMemoryScopeKind.ExactUse },
            TestContext.Current.CancellationToken);
        Assert.True(File.Exists(store.FilePath));
        await using var reloaded = new ReleaseAuthorizationPolicy(new ReleaseMemoryStore(store.FilePath));
        Assert.Single(await reloaded.ListAsync(TestContext.Current.CancellationToken));
    }

    private static ApplicationServices ServicesOf(Phantom.Workspaces.ViewModels.MainWindowViewModel model)
        => Assert.IsType<ApplicationServices>(model.GetType()
            .GetField("applicationServices", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model));

    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    public void CommonProfiles_UseActualCaseAndDeferFixtureCleanup(string value)
    {
        var type = typeof(MainWindowIntegrationTests);
        var create = type.GetMethod("CreateTempProfileStorePath", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cleanup = type.GetMethod("DeleteTempProfileStoreDirectory", BindingFlags.Static | BindingFlags.NonPublic)!;
        var first = Assert.IsType<string>(create.Invoke(null, null));
        var second = Assert.IsType<string>(create.Invoke(null, null));
        Assert.StartsWith(ScenarioRoot() + Path.DirectorySeparatorChar, first);
        Assert.StartsWith(ScenarioRoot() + Path.DirectorySeparatorChar, second);
        Assert.NotEqual(first, second);
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        File.WriteAllText(first, value);
        cleanup.Invoke(null, [first]);
        Assert.Equal(value, File.ReadAllText(first));
        Assert.False(File.Exists(second));
    }

    [AvaloniaFact]
    public async Task CommonGuiFactory_SeparatesDefaultProfilesAndKeepsCallerOwnedSharedStore()
    {
        await using var first = MainWindowIntegrationTests.CreateTestMainWindowViewModel();
        await using var second = MainWindowIntegrationTests.CreateTestMainWindowViewModel();
        var storeField = first.GetType().GetField("profileStore", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var firstStore = Assert.IsType<ProfileStore>(storeField.GetValue(first));
        var secondStore = Assert.IsType<ProfileStore>(storeField.GetValue(second));
        var pathField = typeof(ProfileStore).GetField("filePath", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var firstPath = Assert.IsType<string>(pathField.GetValue(firstStore));
        var secondPath = Assert.IsType<string>(pathField.GetValue(secondStore));
        Assert.StartsWith(ScenarioRoot() + Path.DirectorySeparatorChar, firstPath);
        Assert.NotEqual(firstPath, secondPath);
        await firstStore.GetOrInitializeProfileAsync(TestContext.Current.CancellationToken);
        await using var shared = MainWindowIntegrationTests.CreateTestMainWindowViewModel(profileStore: firstStore);
        Assert.Same(firstStore, storeField.GetValue(shared));
        await shared.DisposeAsync();
        Assert.True(File.Exists(firstPath));
        Assert.False(File.Exists(secondPath));
    }

    private static string ScenarioRoot()
    {
        var test = TestContext.Current.Test!;
        return Path.Combine(TestStorageBroker.Shared.BaseDirectory,
            TestStorageBroker.ScenarioDirectoryName($"{test.TestDisplayName} [{test.UniqueID}]"));
    }
}
