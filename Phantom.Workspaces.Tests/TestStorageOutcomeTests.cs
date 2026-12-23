using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;
using Phantom.Workspaces.Testing.Xunit3;
using Xunit.Sdk;
using Xunit.v3;

namespace Phantom.Workspaces.Tests;

public sealed class TestStorageOutcomeTests
{
    [Fact]
    public void SharedCollection_ClassFixtureTeardownFailureRetainsOtherwiseSuccessfulMembers()
    {
        const string id = "shared-v3-class-cleanup";
        var recording = new RecordingSink();
        var sink = new StorageExecutionSink(recording, CancellationToken.None);
        sink.OnMessage(new TestCollectionStarting
        {
            AssemblyUniqueID = "asm", TestCollectionUniqueID = id, TestCollectionDisplayName = id,
            TestCollectionClassName = null, Traits = new Dictionary<string, IReadOnlyCollection<string>>(),
        });
        using var owner = TestStorageCollectionLifetime.Create(id, id);
        var path = owner.Storage.Path;
        File.WriteAllText(Path.Combine(path, "evidence"), "preserve");
        TestStorageCollectionLifetime.RecordOutcome(id, true);
        owner.Dispose();
        sink.OnMessage(TestClassCleanupFailure.FromException(new IOException("fixture disposal failed"), "asm", id, "class"));
        sink.OnMessage(new TestCollectionFinished
        {
            AssemblyUniqueID = "asm", TestCollectionUniqueID = id, TestsTotal = 1,
            TestsFailed = 0, TestsSkipped = 0, TestsNotRun = 0, ExecutionTime = 0,
        });
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(path, "evidence")));
        TestStorageBroker.Shared.RunScenario(id, fresh =>
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void SharedCollection_CleanupFailureIsAFrameworkErrorAndKeepsEvidence()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string id = "shared-v3-cleanup-failure";
        var recording = new RecordingSink();
        var sink = new StorageExecutionSink(recording, CancellationToken.None);
        sink.OnMessage(new TestCollectionStarting
        {
            AssemblyUniqueID = "asm", TestCollectionUniqueID = id, TestCollectionDisplayName = id,
            TestCollectionClassName = null, Traits = new Dictionary<string, IReadOnlyCollection<string>>(),
        });
        using var owner = TestStorageCollectionLifetime.Create(id, id);
        var path = owner.Storage.Path;
        var file = Path.Combine(path, "evidence");
        File.WriteAllText(file, "preserve");
        var result = Passed();
        result.TestUniqueID = "shared-cleanup-member";
        result.TestCollectionUniqueID = id;
        sink.OnMessage(result);
        owner.Dispose();
        using (var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            sink.OnMessage(new TestCollectionFinished
            {
                AssemblyUniqueID = "asm", TestCollectionUniqueID = id, TestsTotal = 1,
                TestsFailed = 0, TestsSkipped = 0, TestsNotRun = 0, ExecutionTime = 0,
            });
        var error = Assert.Single(recording.Messages.OfType<ITestCollectionCleanupFailure>());
        Assert.Contains(typeof(IOException).FullName!, error.ExceptionTypes);
        Assert.Equal("preserve", File.ReadAllText(file));
        TestStorageBroker.Shared.RunScenario(id, fresh =>
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        Assert.False(Directory.Exists(path));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SharedCollection_UsesActualV3ResultsAndNeverOverwritesEarlierFailure(bool failed, bool canceled)
    {
        var id = $"shared-v3-{failed}-{canceled}";
        var recording = new RecordingSink();
        var sink = new StorageExecutionSink(recording, new CancellationToken(canceled));
        sink.OnMessage(new TestCollectionStarting
        {
            AssemblyUniqueID = "asm", TestCollectionUniqueID = id, TestCollectionDisplayName = id,
            TestCollectionClassName = null, Traits = new Dictionary<string, IReadOnlyCollection<string>>(),
        });
        using var owner = TestStorageCollectionLifetime.Create(id, id);
        var path = owner.Storage.Path;
        File.WriteAllText(Path.Combine(path, "evidence"), "earlier member");
        var first = Passed();
        first.TestCollectionUniqueID = id;
        var primary = Record.Exception(() => Assert.Equal("expected", "actual"))!;
        sink.OnMessage(failed ? TestFailed.FromException(primary, first.AssemblyUniqueID,
            id, first.TestClassUniqueID, first.TestMethodUniqueID, first.TestCaseUniqueID,
            "first", 0, "original failure", null) : first);
        sink.OnMessage(Finished(first));
        var later = Passed();
        later.TestCollectionUniqueID = id;
        later.TestUniqueID = "later";
        sink.OnMessage(later);
        sink.OnMessage(Finished(later));
        TempDirectory.ForceDelete(path);
        owner.Dispose();
        Assert.True(Directory.Exists(path));
        sink.OnMessage(new TestCollectionFinished
        {
            AssemblyUniqueID = "asm", TestCollectionUniqueID = id, TestsTotal = 2,
            TestsFailed = failed ? 1 : 0, TestsSkipped = 0, TestsNotRun = 0, ExecutionTime = 0,
        });
        if (failed || canceled)
        {
            Assert.Contains(recording.Messages.OfType<ITestResultMessage>(), result => result.Output.Contains(path));
            Assert.Equal("earlier member", File.ReadAllText(Path.Combine(path, "evidence")));
            TestStorageBroker.Shared.RunScenario(id, fresh =>
                Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        }
        Assert.False(Directory.Exists(path));

        static TestFinished Finished(TestPassed result) => new()
        {
            AssemblyUniqueID = result.AssemblyUniqueID, TestCollectionUniqueID = result.TestCollectionUniqueID,
            TestClassUniqueID = result.TestClassUniqueID, TestMethodUniqueID = result.TestMethodUniqueID,
            TestCaseUniqueID = result.TestCaseUniqueID, TestUniqueID = result.TestUniqueID,
            ExecutionTime = 0, FinishTime = DateTimeOffset.UtcNow, Output = string.Empty, Warnings = null,
            Attachments = new Dictionary<string, TestAttachment>(),
        };
    }

    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    public void OrdinaryRoles_UseActualV3CaseAndKeepMultipleProfiles(string value)
    {
        var test = TestContext.Current.Test;
        Assert.NotNull(test);
        var root = Path.Combine(TestStorageBroker.Shared.BaseDirectory,
            TestStorageBroker.ScenarioDirectoryName($"{test.TestDisplayName} [{test.UniqueID}]"));
        using var first = TempDirectory.ForTest("profile");
        using var second = TempDirectory.ForTest("profile");
        Assert.Equal(Path.Combine(root, "profile"), first.Path);
        Assert.Equal(Path.Combine(root, "profile-2"), second.Path);
        File.WriteAllText(Path.Combine(first.Path, "profile.json"), value);
        Assert.False(File.Exists(Path.Combine(second.Path, "profile.json")));
        Assert.Equal(value, File.ReadAllText(Path.Combine(first.Path, "profile.json")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void FinalResultControlsCleanupAndPreservesOriginalFailure(bool failed, bool canceled)
    {
        var scenario = failed ? canceled ? "v3-fail-cancel" : "v3-fail" : canceled ? "v3-cancel" : "v3-pass";
        string path;
        using (var temp = new TempDirectory(scenario))
        {
            path = temp.Path;
            try { File.WriteAllText(Path.Combine(path, "evidence"), "actual test data"); }
            finally { TempDirectory.ForceDelete(temp.Path + Path.DirectorySeparatorChar); }
        }
        Assert.True(Directory.Exists(path));
        var recording = new RecordingSink();
        var sink = new StorageExecutionSink(recording, new CancellationToken(canceled));
        var passed = Passed();
        var primary = Record.Exception(() => Assert.Equal("expected", "actual"))!;
        sink.OnMessage(failed ? TestFailed.FromException(primary, passed.AssemblyUniqueID,
            passed.TestCollectionUniqueID, passed.TestClassUniqueID, passed.TestMethodUniqueID,
            passed.TestCaseUniqueID, passed.TestUniqueID, 0, "original output", null) : passed);
        if (failed || canceled)
        {
            var result = Assert.IsAssignableFrom<ITestResultMessage>(Assert.Single(recording.Messages));
            Assert.Contains(path, result.Output);
            if (failed)
            {
                var failure = Assert.IsAssignableFrom<ITestFailed>(result);
                Assert.Contains(nameof(FinalResultControlsCleanupAndPreservesOriginalFailure), failure.StackTraces[0]);
            }
            Assert.Equal("actual test data", File.ReadAllText(Path.Combine(path, "evidence")));
            TestStorageBroker.Shared.RunScenario(scenario, fresh =>
                Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        }
        Assert.False(Directory.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanupFailure_ChangesOnePassToFailureAndCorrectsEverySummary(bool stopOnFailure)
    {
        if (!OperatingSystem.IsWindows()) return;
        string path;
        using (var temp = new TempDirectory("v3-clean-failed"))
        {
            path = temp.Path;
            File.WriteAllText(Path.Combine(path, "held"), "preserve");
        }
        var recording = new RecordingSink();
        var sink = new StorageExecutionSink(recording, CancellationToken.None, stopOnFailure);
        using (var held = new FileStream(Path.Combine(path, "held"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(!stopOnFailure, sink.OnMessage(Passed()));
        var failure = Assert.IsAssignableFrom<ITestFailed>(Assert.Single(recording.Messages));
        Assert.Contains(typeof(IOException).FullName!, failure.ExceptionTypes);
        Assert.Contains(path, failure.Output);
        var summaries = new TestAssemblyMessage[]
        {
            new TestCaseFinished { AssemblyUniqueID = "asm", TestCollectionUniqueID = "collection",
                TestClassUniqueID = "class", TestMethodUniqueID = "method", TestCaseUniqueID = "case",
                TestsTotal = 1, TestsFailed = 0, TestsSkipped = 0, TestsNotRun = 0, ExecutionTime = 0 },
            new TestMethodFinished { AssemblyUniqueID = "asm", TestCollectionUniqueID = "collection",
                TestClassUniqueID = "class", TestMethodUniqueID = "method",
                TestsTotal = 1, TestsFailed = 0, TestsSkipped = 0, TestsNotRun = 0, ExecutionTime = 0 },
            new TestClassFinished { AssemblyUniqueID = "asm", TestCollectionUniqueID = "collection",
                TestClassUniqueID = "class", TestsTotal = 1, TestsFailed = 0, TestsSkipped = 0,
                TestsNotRun = 0, ExecutionTime = 0 },
            new TestCollectionFinished { AssemblyUniqueID = "asm", TestCollectionUniqueID = "collection",
                TestsTotal = 1, TestsFailed = 0, TestsSkipped = 0, TestsNotRun = 0, ExecutionTime = 0 },
            new TestAssemblyFinished { AssemblyUniqueID = "asm", TestsTotal = 1, TestsFailed = 0,
                TestsSkipped = 0, TestsNotRun = 0, ExecutionTime = 0, FinishTime = DateTimeOffset.UtcNow },
        };
        foreach (var summary in summaries) sink.OnMessage(summary);
        Assert.All(recording.Messages.OfType<IExecutionSummaryMetadata>(), summary =>
        {
            Assert.Equal(1, summary.TestsTotal);
            Assert.Equal(1, summary.TestsFailed);
            Assert.Equal(0, summary.TestsSkipped);
            Assert.Equal(0, summary.TestsNotRun);
        });
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(path, "held")));
        TestStorageBroker.Shared.RunScenario("v3-clean-failed", fresh =>
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
    }

    private static TestPassed Passed() => new()
    {
        AssemblyUniqueID = "asm", TestCollectionUniqueID = "collection", TestClassUniqueID = "class",
        TestMethodUniqueID = "method", TestCaseUniqueID = "case",
        TestUniqueID = TestContext.Current.Test!.UniqueID,
        ExecutionTime = 0, FinishTime = DateTimeOffset.UtcNow, Output = "original output", Warnings = null,
    };

    private sealed class RecordingSink : IMessageSink
    {
        public List<IMessageSinkMessage> Messages { get; } = [];
        public bool OnMessage(IMessageSinkMessage message) { this.Messages.Add(message); return true; }
    }
}
