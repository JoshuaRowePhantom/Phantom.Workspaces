using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Phantom.Workspaces.Data.Offline.Tests;

public sealed class TestStorageCollectionOutcomeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedFixture_ClassCleanupFailureOrRunnerCancellationRetainsSuccessfulMembers(bool canceled)
    {
        var id = "shared-v2-final-" + canceled;
        using var recording = new RecordingBus();
        using var bus = new StorageMessageBus(recording, new CancellationToken(canceled));
        var assembly = new TestAssembly(Reflector.Wrap(typeof(TestStorageCollectionOutcomeTests).Assembly));
        var collection = new TestCollection(assembly, null, id);
        var type = new TestClass(collection, Reflector.Wrap(typeof(TestStorageCollectionOutcomeTests)));
        var method = new TestMethod(type, Reflector.Wrap(typeof(TestStorageCollectionOutcomeTests).GetMethod(
            nameof(SharedFixture_ClassCleanupFailureOrRunnerCancellationRetainsSuccessfulMembers))!));
        var testCase = new XunitTestCase(new NullMessageSink(), TestMethodDisplay.ClassAndMethod,
            TestMethodDisplayOptions.None, method);
        bus.QueueMessage(new TestCollectionStarting([testCase], collection));
        using var owner = TestStorageCollectionLifetime.Create(id, id);
        var path = owner.Storage.Path;
        File.WriteAllText(Path.Combine(path, "evidence"), "preserve");
        TestStorageCollectionLifetime.RecordOutcome(collection.UniqueID.ToString(), true);
        if (!canceled)
            bus.QueueMessage(new TestClassCleanupFailure([testCase], type, new IOException("fixture disposal failed")));
        owner.Dispose();
        bus.QueueMessage(new TestCollectionFinished([testCase], collection, 0, 1, 0, 0));
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(path, "evidence")));
        TestStorageBroker.Shared.RunScenario(id, fresh =>
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        Assert.False(Directory.Exists(path));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("constructor")]
    [InlineData("body")]
    [InlineData("assertion")]
    [InlineData("teardown")]
    [InlineData("cancel")]
    public async Task SharedFixture_WaitsForEveryActualOutcomeAndResourceRetirement(string phase)
    {
        var outer = TestStorageTestLifetime.CurrentTest();
        using var recording = new RecordingBus();
        using var bus = new StorageMessageBus(recording);
        using var cancellation = new CancellationTokenSource();
        var assembly = new TestAssembly(Reflector.Wrap(typeof(TestStorageCollectionOutcomeTests).Assembly));
        var collection = new TestCollection(assembly, null, "shared-outcome-" + phase);
        var type = new TestClass(collection, Reflector.Wrap(typeof(TestStorageCollectionOutcomeTests)));
        var method = new TestMethod(type, Reflector.Wrap(typeof(TestStorageCollectionOutcomeTests).GetMethod(
            nameof(SharedFixture_WaitsForEveryActualOutcomeAndResourceRetirement))!));
        var testCase = new XunitTestCase(new NullMessageSink(), TestMethodDisplay.ClassAndMethod,
            TestMethodDisplayOptions.None, method);
        var scenario = "shared-v2-" + phase;
        bus.QueueMessage(new TestCollectionStarting([testCase], collection));
        using var owner = TestStorageCollectionLifetime.Create(collection.DisplayName, scenario);
        var path = owner.Storage.Path;
        try
        {
            var first = await RunMember(phase);
            AssertMemberOutcome(phase == "success" ? 0 : 1, first);
            Assert.True(Directory.Exists(path));
            var second = await RunMember("success");
            AssertMemberOutcome(0, second);
            Assert.Equal(phase, File.ReadAllText(Path.Combine(path, phase)));
            TempDirectory.ForceDelete(path + Path.DirectorySeparatorChar);
            owner.Dispose();
            Assert.True(Directory.Exists(path));
            bus.QueueMessage(new TestCollectionFinished([testCase], collection, 0, 2, first.Failed, 0));
            if (phase == "success") Assert.False(Directory.Exists(path));
            else
            {
                var failed = Assert.Single(recording.Messages.OfType<ITestFailed>());
                Assert.Contains(path, failed.Output);
                Assert.Equal(phase, File.ReadAllText(Path.Combine(path, phase)));
                TestStorageBroker.Shared.RunScenario(scenario, fresh =>
                    Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
                Assert.False(Directory.Exists(path));
            }
        }
        finally { if (outer is not null) TestStorageTestLifetime.Starting(outer); }

        Task<RunSummary> RunMember(string outcome) =>
            new XunitTestRunner(new XunitTest(testCase, collection.DisplayName + "/" + outcome), bus,
                typeof(Member), [path, outcome], typeof(Member).GetMethod(nameof(Member.Execute))!,
                [], null, [], new ExceptionAggregator(), cancellation).RunAsync();

        void AssertMemberOutcome(int expected, RunSummary summary) =>
            Assert.True(expected == summary.Failed, string.Join(Environment.NewLine,
                recording.Messages.OfType<ITestFailed>().SelectMany(failure =>
                    failure.Messages.Concat(failure.StackTraces))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedFixture_CleanupAndUnretiredResourceFailuresAreFatalAndPreserveData(bool holdResource)
    {
        if (!OperatingSystem.IsWindows() && !holdResource) return;
        var id = "shared-strict-" + holdResource;
        TestStorageCollectionLifetime.Starting(id, id);
        using var owner = TestStorageCollectionLifetime.Create(id, id);
        var path = owner.Storage.Path;
        var evidence = Path.Combine(path, "evidence");
        File.WriteAllText(evidence, "preserve");
        var use = holdResource ? owner.Storage.AcquireUse("unretired owned resource") : null;
        var file = holdResource ? null : new FileStream(evidence, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            TestStorageCollectionLifetime.RecordOutcome(id, succeeded: true);
            owner.Dispose();
            var result = TestStorageCollectionLifetime.Finished(id, succeeded: true);
            Assert.NotNull(result.Failure);
            Assert.Contains(path, result.Output);
            Assert.Equal("preserve", File.ReadAllText(evidence));
        }
        finally
        {
            file?.Dispose();
            use?.Dispose();
            owner.Storage.Dispose();
        }
        TestStorageBroker.Shared.RunScenario(id, fresh =>
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
    }

    private sealed class Member : IDisposable
    {
        private readonly string outcome;
        public Member(string path, string outcome)
        {
            this.outcome = outcome;
            File.WriteAllText(Path.Combine(path, outcome), outcome);
            if (outcome == "constructor") throw new IOException("controlled constructor failure");
        }

        public async Task Execute()
        {
            if (this.outcome == "body") throw new IOException("controlled body failure");
            if (this.outcome == "assertion") Assert.Equal("expected", "actual");
            if (this.outcome == "cancel") await Task.FromCanceled(new CancellationToken(true));
        }

        public void Dispose()
        {
            if (this.outcome == "teardown") throw new IOException("controlled teardown failure");
        }
    }

    private sealed class RecordingBus : IMessageBus
    {
        public List<IMessageSinkMessage> Messages { get; } = [];
        public bool QueueMessage(IMessageSinkMessage message) { this.Messages.Add(message); return true; }
        public void Dispose() { }
    }
}
