using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Phantom.Workspaces.Data.Offline.Tests;

public sealed class TestStorageOutcomeTests
{
    [Theory]
    [InlineData("success", false)]
    [InlineData("body", false)]
    [InlineData("assertion", false)]
    [InlineData("constructor", false)]
    [InlineData("teardown", false)]
    [InlineData("cancel", false)]
    [InlineData("success", true)]
    [InlineData("body", true)]
    [InlineData("assertion", true)]
    [InlineData("constructor", true)]
    [InlineData("teardown", true)]
    [InlineData("cancel", true)]
    public Task RootForceDeleteInFinally_WaitsForRealXunitOutcome(string phase, bool useRole)
        => AssertRootOutcomeAsync(phase, useRole);

    [Theory]
    [InlineData("success")]
    [InlineData("body")]
    [InlineData("assertion")]
    [InlineData("constructor")]
    [InlineData("teardown")]
    [InlineData("cancel")]
    public Task FixtureFileCleanupInFinally_WaitsForRealXunitOutcome(string phase)
        => AssertRootOutcomeAsync(phase, useRole: true, requestFixtureCleanup: true);

    [Fact]
    public void FixtureCleanup_RejectsForeignAndOtherTestStorageWithoutChangingDomainChildDeletion()
    {
        var outer = TestStorageTestLifetime.CurrentTest()!;
        using var temp = TempDirectory.ForTest("fixture");
        var child = Path.Combine(temp.Path, "domain-child");
        Directory.CreateDirectory(child);
        TempDirectory.ForceDelete(child);
        Assert.False(Directory.Exists(child));
        TempDirectory.RequestCleanup(Path.Combine(temp.Path, "initially-absent", "subject"));
        Assert.True(Directory.Exists(temp.Path));
        Assert.Throws<InvalidOperationException>(() => TempDirectory.RequestCleanup(TestStorageBroker.Shared.BaseDirectory));
        try
        {
            TestStorageTestLifetime.Starting(new object());
            Assert.Throws<InvalidOperationException>(() => TempDirectory.RequestCleanup(temp.Path));
        }
        finally { TestStorageTestLifetime.Starting(outer); }
    }

    internal static async Task AssertRootOutcomeAsync(string phase, bool useRole, bool initializeGit = false,
        bool requestFixtureCleanup = false)
    {
        var outer = TestStorageTestLifetime.CurrentTest();
        using var recording = new RecordingBus();
        using var bus = new StorageMessageBus(recording);
        using var cancellation = new CancellationTokenSource();
        var caller = Assert.IsAssignableFrom<ITest>(outer);
        var test = CreateTest($"{caller.DisplayName} / root-cleanup / {phase} / roles:{useRole} / git:{initializeGit} / fixture:{requestFixtureCleanup}");
        var state = new RootCleanupState(phase, useRole, initializeGit, requestFixtureCleanup)
        {
            Scenario = useRole ? $"{test.DisplayName} [{test.TestCase.UniqueID}]" : "root-v2-" + phase,
        };
        var runner = new XunitTestRunner(test, bus, typeof(RootCleanupProbe), [state],
            typeof(RootCleanupProbe).GetMethod(nameof(RootCleanupProbe.Execute))!, [], null, [],
            new ExceptionAggregator(), cancellation);
        try
        {
            var summary = await runner.RunAsync();
            var result = Assert.Single(recording.Messages.OfType<ITestResultMessage>());
            Assert.True(state.AfterRequests.Count != 0, result is ITestFailed failedProbe
                ? string.Join(Environment.NewLine, failedProbe.Messages.Concat(failedProbe.StackTraces))
                : "The real xUnit control did not execute its cleanup requests.");
            Assert.All(state.AfterRequests, exists => Assert.True(exists));
            Assert.NotNull(state.Path);
            Assert.Equal((phase == "constructor" ? 1 : 2) * RootPathAliases(state.Path).Count(),
                state.AfterRequests.Count);
            if (phase == "success")
            {
                Assert.Equal(0, summary.Failed);
                Assert.IsAssignableFrom<ITestPassed>(result);
                Assert.False(Directory.Exists(state.Path));
            }
            else
            {
                Assert.Equal(1, summary.Failed);
                var failure = Assert.IsAssignableFrom<ITestFailed>(result);
                Assert.Contains(state.Path, failure.Output);
                Assert.Contains(failure.StackTraces, stack => stack.Contains(nameof(RootCleanupProbe)));
                if (phase is "body" or "constructor" or "teardown")
                    Assert.Contains(state.Failure.Message, failure.Messages);
                else Assert.Contains(failure.ExceptionTypes, type => phase == "cancel"
                    ? type.Contains(nameof(TaskCanceledException))
                    : type.Contains("EqualException"));
                var evidence = Path.Combine(state.Path, "evidence");
                Assert.Equal("keep original evidence", File.ReadAllText(evidence));
                Assert.True(File.GetAttributes(evidence).HasFlag(FileAttributes.ReadOnly));
                TestStorageBroker.Shared.RunScenario(state.Scenario, fresh =>
                {
                    Assert.Equal(useRole ? Path.GetDirectoryName(state.Path) : state.Path, fresh.Path);
                    Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path));
                }, TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles);
                Assert.False(Directory.Exists(state.Path));
            }
        }
        finally { if (outer is not null) TestStorageTestLifetime.Starting(outer); }
    }

    [Fact]
    public void FinishedTestWithoutStorage_DoesNotOwnLaterFixtureAllocations()
    {
        var outer = TestStorageTestLifetime.CurrentTest();
        try
        {
            var test = CreateTest();
            TestStorageBroker.Shared.RunScenario("no-test-outcome", _ => { });
            TestStorageTestLifetime.Starting(test);
            TestStorageTestLifetime.Finished(test, succeeded: true);
            Assert.Null(TestStorageTestLifetime.CurrentTest());
            Assert.Throws<InvalidOperationException>(() => new TempDirectory("no-test-outcome"));
            Assert.Throws<InvalidOperationException>(() => TempDirectory.ForTest("no-test-outcome"));
            Assert.False(Directory.Exists(Path.Combine(TestStorageBroker.Shared.BaseDirectory, "no-test-outcome")));
        }
        finally { if (outer is not null) TestStorageTestLifetime.Starting(outer); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Adapter_WaitsForResultAndPreservesActualFailure(bool failed)
    {
        var outer = TestStorageTestLifetime.CurrentTest();
        var test = CreateTest();
        using var recording = new RecordingBus();
        using var bus = new StorageMessageBus(recording);
        var scenario = failed ? "v2-failed" : "v2-passed";
        try
        {
            bus.QueueMessage(new TestStarting(test));
            string path;
            using (var temp = new TempDirectory(scenario))
            {
                path = temp.Path;
                File.WriteAllText(Path.Combine(path, "evidence"), "actual test data");
            }
            Assert.True(Directory.Exists(path));
            var primary = Record.Exception(() => Assert.Equal("expected", "actual"))!;
            bus.QueueMessage(failed ? new TestFailed(test, 0, "original output", primary)
                : new TestPassed(test, 0, "original output"));
            if (failed)
            {
                var result = Assert.IsAssignableFrom<ITestFailed>(recording.Messages.Last());
                Assert.Contains(path, result.Output);
                Assert.Contains(nameof(Adapter_WaitsForResultAndPreservesActualFailure), result.StackTraces[0]);
                Assert.Equal("actual test data", File.ReadAllText(Path.Combine(path, "evidence")));
                TestStorageBroker.Shared.RunScenario(scenario, fresh =>
                    Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
            }
            Assert.False(Directory.Exists(path));
        }
        finally { if (outer is not null) TestStorageTestLifetime.Starting(outer); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SuccessCleanupFailure_IsOneFailureWithCorrectParentCountsAndPreservedData(bool useRole)
    {
        if (!OperatingSystem.IsWindows()) return;
        var outer = TestStorageTestLifetime.CurrentTest();
        var test = CreateTest();
        using var recording = new RecordingBus();
        using var bus = new StorageMessageBus(recording);
        try
        {
            bus.QueueMessage(new TestStarting(test));
            string path;
            using (var temp = useRole ? TempDirectory.ForTest("held") : new TempDirectory("v2-clean-failed"))
            {
                path = temp.Path;
                File.WriteAllText(Path.Combine(path, "held"), "preserve");
            }
            using (var held = new FileStream(Path.Combine(path, "held"), FileMode.Open, FileAccess.Read, FileShare.Read))
                bus.QueueMessage(new TestPassed(test, 0, "original output"));
            var failure = Assert.IsAssignableFrom<ITestFailed>(recording.Messages.Last());
            Assert.Contains(typeof(IOException).FullName!, failure.ExceptionTypes);
            Assert.Contains(path, failure.Output);
            Assert.DoesNotContain(recording.Messages, message => message is ITestPassed);
            var testCase = test.TestCase;
            var method = testCase.TestMethod;
            var type = method.TestClass;
            var collection = type.TestCollection;
            bus.QueueMessage(new TestCaseFinished(testCase, 0, 1, 0, 0));
            bus.QueueMessage(new TestMethodFinished([testCase], method, 0, 1, 0, 0));
            bus.QueueMessage(new TestClassFinished([testCase], type, 0, 1, 0, 0));
            bus.QueueMessage(new TestCollectionFinished([testCase], collection, 0, 1, 0, 0));
            bus.QueueMessage(new TestAssemblyFinished([testCase], collection.TestAssembly, 0, 1, 0, 0));
            Assert.All(recording.Messages.OfType<IFinishedMessage>(), result =>
            {
                Assert.Equal(1, result.TestsRun);
                Assert.Equal(1, result.TestsFailed);
                Assert.Equal(0, result.TestsSkipped);
            });
            Assert.Equal("preserve", File.ReadAllText(Path.Combine(path, "held")));
            TestStorageBroker.Shared.RunScenario(useRole
                ? $"{test.DisplayName} [{test.TestCase.UniqueID}]" : "v2-clean-failed", fresh =>
                Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        }
        finally { if (outer is not null) TestStorageTestLifetime.Starting(outer); }
    }

    [Fact]
    public void FailureWithUnreleasedResource_KeepsOriginalAndLifetimeErrorsVisible()
    {
        var outer = TestStorageTestLifetime.CurrentTest();
        var test = CreateTest();
        using var recording = new RecordingBus();
        using var bus = new StorageMessageBus(recording);
        var scope = TestStorageBroker.Shared.CreateScope("v2-use-failed");
        using var resource = scope.AcquireUse("actual test resource");
        try
        {
            bus.QueueMessage(new TestStarting(test));
            TestStorageTestLifetime.Register(scope);
            TestStorageTestLifetime.Release(scope);
            var original = new IOException("original assertion/operation failure");
            bus.QueueMessage(new TestFailed(test, 0, "original output", original));
            var failure = Assert.IsAssignableFrom<ITestFailed>(recording.Messages.Last());
            Assert.Equal(original.Message, failure.Messages[0]);
            Assert.Contains(failure.Messages, message => message.Contains("actual test resource"));
            Assert.Contains(scope.Path, failure.Output);
            Assert.True(Directory.Exists(scope.Path));
        }
        finally
        {
            resource.Dispose();
            scope.Dispose();
            if (outer is not null) TestStorageTestLifetime.Starting(outer);
        }
        TestStorageBroker.Shared.RunScenario("v2-use-failed", _ => { });
    }

    private static ITest CreateTest(string displayName = "storage-outcome-control")
    {
        var assembly = new TestAssembly(Reflector.Wrap(typeof(TestStorageOutcomeTests).Assembly));
        var collection = new TestCollection(assembly, null, "storage-outcome-control");
        var type = new TestClass(collection, Reflector.Wrap(typeof(TestStorageOutcomeTests)));
        var method = new TestMethod(type, Reflector.Wrap(typeof(TestStorageOutcomeTests).GetMethod(
            nameof(SuccessCleanupFailure_IsOneFailureWithCorrectParentCountsAndPreservedData))!));
        var testCase = new XunitTestCase(new NullMessageSink(), TestMethodDisplay.ClassAndMethod,
            TestMethodDisplayOptions.None, method);
        return new XunitTest(testCase, displayName);
    }

    private sealed class RootCleanupState(string phase, bool useRole, bool initializeGit, bool requestFixtureCleanup)
    {
        public string Phase { get; } = phase;
        public bool UseRole { get; } = useRole;
        public bool InitializeGit { get; } = initializeGit;
        public bool RequestFixtureCleanup { get; } = requestFixtureCleanup;
        public required string Scenario { get; init; }
        public string? Path { get; set; }
        public IOException Failure { get; } = new("controlled " + phase + " failure");
        public List<bool> AfterRequests { get; } = [];
    }

    private sealed class RootCleanupProbe : IDisposable
    {
        private readonly RootCleanupState state;
        private readonly TempDirectory temp;

        public RootCleanupProbe(RootCleanupState state)
        {
            this.state = state;
            this.temp = state.UseRole
                ? TempDirectory.ForTest("evidence", TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles)
                : TempDirectory.ForGit(state.Scenario);
            state.Path = this.temp.Path;
            if (state.InitializeGit)
            {
                LibGit2Sharp.Repository.Init(this.temp.Path);
                Assert.True(Directory.Exists(Path.Combine(this.temp.Path, ".git")));
            }
            var evidence = Path.Combine(this.temp.Path, "evidence");
            File.WriteAllText(evidence, "keep original evidence");
            File.SetAttributes(evidence, FileAttributes.ReadOnly);
            if (state.Phase == "constructor")
            {
                try { throw state.Failure; }
                finally { this.RequestRootCleanup(); this.temp.Dispose(); }
            }
        }

        public async Task Execute()
        {
            using (this.temp)
            {
                try
                {
                    if (this.state.Phase == "body") throw this.state.Failure;
                    if (this.state.Phase == "assertion") Assert.Equal("expected", "actual");
                    if (this.state.Phase == "cancel") await Task.FromCanceled(new CancellationToken(true));
                }
                finally { this.RequestRootCleanup(); }
            }
        }

        public void Dispose()
        {
            try { if (this.state.Phase == "teardown") throw this.state.Failure; }
            finally { this.RequestRootCleanup(); this.temp.Dispose(); }
        }

        private void RequestRootCleanup()
        {
            foreach (var alias in RootPathAliases(this.temp.Path))
            {
                if (this.state.RequestFixtureCleanup)
                    TempDirectory.RequestCleanup(Path.Combine(alias, "evidence"));
                else TempDirectory.ForceDelete(alias);
                this.state.AfterRequests.Add(File.Exists(Path.Combine(this.temp.Path, "evidence")));
            }
        }
    }

    internal static IEnumerable<string> RootPathAliases(string path) => new[]
    {
        path,
        path + Path.DirectorySeparatorChar,
        path + Path.AltDirectorySeparatorChar,
        path + new string(Path.DirectorySeparatorChar, 3),
        path + new string(Path.AltDirectorySeparatorChar, 3),
        path + Path.DirectorySeparatorChar + Path.AltDirectorySeparatorChar + Path.DirectorySeparatorChar,
        Path.Combine(path, "."),
        Path.Combine(path, ".") + Path.DirectorySeparatorChar,
        Path.Combine(path, ".") + Path.AltDirectorySeparatorChar,
    }.Concat(OperatingSystem.IsWindows()
        ? [path.ToUpperInvariant() + Path.AltDirectorySeparatorChar]
        : Array.Empty<string>()).Distinct(StringComparer.Ordinal);

    private sealed class RecordingBus : IMessageBus
    {
        public List<IMessageSinkMessage> Messages { get; } = [];
        public bool QueueMessage(IMessageSinkMessage message) { this.Messages.Add(message); return true; }
        public void Dispose() { }
    }
}
