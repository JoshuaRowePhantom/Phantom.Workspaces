using System.Reflection;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Services;
using Phantom.Workspaces.Services.Access;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;
using Phantom.Workspaces.Testing.Xunit3;
using Xunit.Sdk;
using Xunit.v3;

namespace Phantom.Workspaces.Tests;

public sealed class MainGuiServiceLifetimeTests : MainGuiTest
{
    [AvaloniaTheory]
    [InlineData("success")]
    [InlineData("assertion")]
    [InlineData("teardown")]
    [InlineData("cancellation")]
    [InlineData("constructor")]
    [InlineData("cleanup")]
    [InlineData("combined")]
    public async Task ActualOutcome_ClosesOwnedGraphBeforeDeletingOrPreservingStorage(string phase)
    {
        var outer = TestContext.Current;
        var control = new Control(phase);
        var assembly = new XunitTestAssembly(typeof(MainGuiServiceLifetimeTests).Assembly);
        var collection = new XunitTestCollection(assembly, collectionDefinition: null,
            disableParallelization: true, displayName: "Default GUI service lifecycle controls");
        var testClass = new XunitTestClass(typeof(LifetimeControl), collection);
        var method = new XunitTestMethod(testClass, typeof(LifetimeControl).GetMethod(nameof(LifetimeControl.Body))!, []);
        var scenario = "default-gui-services-" + phase;
        await using var testCase = new XunitTestCase(method, scenario, scenario, @explicit: false);
        var test = Assert.Single(await testCase.CreateTests());
        var recording = new RecordingSink();
        using var bus = new OutcomeBus(new StorageExecutionSink(recording, CancellationToken.None));
        using var cancellation = new CancellationTokenSource();
        RunSummary summary;
        try
        {
            summary = await XunitTestRunner.Instance.Run(test, bus, [control], ExplicitOption.Off,
                new ExceptionAggregator(), cancellation, []);
        }
        finally
        {
            TestContext.SetForTest(outer.Test!, TestEngineStatus.Running, outer.CancellationToken,
                outer.TestState, outer.TestOutputHelper, this);
        }

        var failed = phase != "success";
        Assert.Equal(1, summary.Total);
        Assert.Equal(failed ? 1 : 0, summary.Failed);
        var result = Assert.IsAssignableFrom<ITestResultMessage>(Assert.Single(
            recording.Messages, message => message is ITestPassed or ITestFailed));
        if (failed)
        {
            var failure = Assert.IsAssignableFrom<ITestFailed>(result);
            Assert.Contains(phase + "-primary", string.Join("\n", failure.Messages));
            if (phase == "combined")
                Assert.Contains("combined-cleanup", string.Join("\n", failure.Messages));
            Assert.Contains(control.Root!, result.Output);
            Assert.True(Directory.Exists(control.Root));
        }
        else
        {
            Assert.IsAssignableFrom<ITestPassed>(result);
            Assert.False(Directory.Exists(control.Root));
        }
        if (control.Services is { } services)
        {
            Assert.Throws<ObjectDisposedException>(() => services.LoggerFactory.CreateLogger("closed"));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await services.AgentPersistenceStoreCache.GetOrCreateAsync(new UnknownRepositorySource()));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await PolicyOf(services).ListAsync(TestContext.Current.CancellationToken));
            if (failed)
            {
                Assert.Contains(control.Marker, ProcessLogTestFile.ReadAll(control.LogDirectory!));
                using var exclusive = new FileStream(Assert.Single(Directory.GetFiles(
                    control.LogDirectory!, "phantom-workspaces-*.log")),
                    FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
        }
        if (failed)
        {
            TestStorageBroker.Shared.RunScenario($"{test.TestDisplayName} [{test.UniqueID}]", fresh =>
                Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
            Assert.False(Directory.Exists(control.Root));
        }
    }

    [AvaloniaFact]
    public async Task SuppliedServicesAndProfile_RemainCallerOwnedAndUsableAfterViewModelDisposal()
    {
        await using var original = MainWindowIntegrationTests.CreateTestMainWindowViewModel();
        var services = ServicesOf(original);
        var profile = new ProfileStore(MainTestStorage.Path("shared-profile", "profile.json"));
        await using var supplied = MainWindowIntegrationTests.CreateTestMainWindowViewModel(
            profile, services);
        Assert.Same(services, ServicesOf(supplied));
        await supplied.DisposeAsync();
        Assert.NotNull(await services.AgentPersistenceStoreCache.GetOrCreateAsync(new UnknownRepositorySource()));
        var marker = "supplied-service-survives-" + TestContext.Current.Test!.UniqueID;
        services.LoggerFactory.CreateLogger("StillOwnedByCaller").LogInformation("{Marker}", marker);
        Assert.Contains(marker, ProcessLogTestFile.ReadAll(services.LogDirectoryProvider!.LogDirectory));
        await WriteReleaseMemoryAsync(services);
        Assert.Single(await PolicyOf(services).ListAsync(TestContext.Current.CancellationToken));
        await profile.GetOrInitializeProfileAsync(TestContext.Current.CancellationToken);
        Assert.True(File.Exists(ProfilePath(profile)));
    }

    internal static ApplicationServices ServicesOf(Phantom.Workspaces.ViewModels.MainWindowViewModel model)
        => Assert.IsType<ApplicationServices>(typeof(Phantom.Workspaces.ViewModels.MainWindowViewModel)
            .GetField("applicationServices", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model));

    internal static ReleaseAuthorizationPolicy PolicyOf(ApplicationServices services)
        => Assert.IsType<ReleaseAuthorizationPolicy>(Assert.IsType<AccessBroker>(services.AccessBroker).Policy);

    private static string ProfilePath(ProfileStore profile)
        => Assert.IsType<string>(typeof(ProfileStore).GetField("filePath", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(profile));

    private static async Task WriteReleaseMemoryAsync(ApplicationServices services)
    {
        var request = Access.ReleaseAuthorizationContractTests.Request();
        request = request with { Credential = request.Credential with { Provider = CredentialProviderKind.StoredSecret } };
        await PolicyOf(services).CommitAsync(new() { Request = request, Scope = ReleaseMemoryScopeKind.ExactUse },
            TestContext.Current.CancellationToken);
    }

    public sealed class Control(string phase)
    {
        public string Phase { get; } = phase;
        public string Marker { get; } = "graph-lifetime-" + phase;
        public string? Root { get; set; }
        public string? LogDirectory { get; set; }
        public ApplicationServices? Services { get; set; }
    }

    public sealed class LifetimeControl : MainGuiTest
    {
        private readonly Control control;

        public LifetimeControl(Control control)
        {
            this.control = control;
            var current = TestContext.Current.Test!;
            control.Root = Path.Combine(TestStorageBroker.Shared.BaseDirectory,
                TestStorageBroker.ScenarioDirectoryName($"{current.TestDisplayName} [{current.UniqueID}]"));
            if (control.Phase == "constructor")
            {
                using var evidence = TempDirectory.ForTest("constructor");
                File.WriteAllText(Path.Combine(evidence.Path, "evidence"), "constructor-primary");
                var error = Assert.Throws<InvalidOperationException>(() =>
                    MainWindowIntegrationTests.CreateTestMainWindowViewModel());
                throw new InvalidOperationException("constructor-primary", error);
            }
        }

        public async Task Body()
        {
            var model = MainWindowIntegrationTests.CreateTestMainWindowViewModel();
            var services = ServicesOf(model);
            this.control.Services = services;
            this.control.LogDirectory = services.LogDirectoryProvider!.LogDirectory;
            await services.AgentPersistenceStoreCache.GetOrCreateAsync(model.RepositorySource);
            services.LoggerFactory.CreateLogger("ActualOutcome").LogInformation("{Marker}", this.control.Marker);
            await WriteReleaseMemoryAsync(services);
            if (this.control.Phase is "cleanup" or "combined")
                this.Own(new CleanupFailure(this.control.Phase == "cleanup" ? "cleanup-primary" : "combined-cleanup"));
            if (this.control.Phase == "assertion") Assert.Fail("assertion-primary");
            if (this.control.Phase == "combined") Assert.Fail("combined-primary");
            if (this.control.Phase == "cancellation")
                throw new OperationCanceledException("cancellation-primary", new CancellationToken(true));
        }

        private sealed class CleanupFailure(string message) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => throw new InvalidOperationException(message);
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            if (this.control.Phase == "teardown") throw new InvalidOperationException("teardown-primary");
        }
    }

    private sealed class RecordingSink : IMessageSink
    {
        internal List<IMessageSinkMessage> Messages { get; } = [];
        public bool OnMessage(IMessageSinkMessage message) { this.Messages.Add(message); return true; }
    }

    private sealed class OutcomeBus(IMessageSink sink) : IMessageBus
    {
        public bool QueueMessage(IMessageSinkMessage message) => sink.OnMessage(message);
        public void Dispose() { }
    }
}
