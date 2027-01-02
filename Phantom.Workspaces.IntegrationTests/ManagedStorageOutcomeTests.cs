using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;
using Phantom.Workspaces.Testing.Xunit3;
using Xunit.Sdk;
using Xunit.v3;

namespace Phantom.Workspaces.IntegrationTests;

public sealed class ManagedStorageOutcomeTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ResultControlsStorageAfterFixtureDisposal(bool failed, bool canceled)
    {
        var test = Assert.IsAssignableFrom<ITest>(TestContext.Current.Test);
        var scenario = $"{test.TestDisplayName} [{test.UniqueID}]";
        string path;
        using (var fixture = TempDirectory.ForTest("receipt"))
        {
            path = fixture.Path;
            Assert.Equal(Path.Combine(TestStorageBroker.Shared.BaseDirectory,
                TestStorageBroker.ScenarioDirectoryName(scenario), "receipt"), path);
            File.WriteAllText(Path.Combine(path, "evidence.txt"), "fixture evidence");
        }
        Assert.True(Directory.Exists(path));

        var recording = new RecordingSink();
        var sink = new StorageExecutionSink(recording, new CancellationToken(canceled));
        var passed = new TestPassed
        {
            AssemblyUniqueID = "assembly", TestCollectionUniqueID = "collection",
            TestClassUniqueID = "class", TestMethodUniqueID = "method", TestCaseUniqueID = "case",
            TestUniqueID = test.UniqueID, ExecutionTime = 0, FinishTime = DateTimeOffset.UtcNow,
            Output = "original output", Warnings = null,
        };
        sink.OnMessage(failed ? TestFailed.FromException(new IOException("original failure"),
            passed.AssemblyUniqueID, passed.TestCollectionUniqueID, passed.TestClassUniqueID,
            passed.TestMethodUniqueID, passed.TestCaseUniqueID, passed.TestUniqueID,
            passed.ExecutionTime, passed.Output, passed.Warnings) : passed);
        var result = Assert.IsAssignableFrom<ITestResultMessage>(recording.Message);
        Assert.Contains("original output", result.Output);
        if (failed)
            Assert.Contains("original failure", Assert.IsAssignableFrom<ITestFailed>(result).Messages);
        if (failed || canceled)
        {
            Assert.Contains(path, result.Output);
            Assert.Equal("fixture evidence", File.ReadAllText(Path.Combine(path, "evidence.txt")));
            TestStorageBroker.Shared.RunScenario(scenario, fresh =>
                Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        }
        Assert.False(Directory.Exists(path));
    }

    private sealed class RecordingSink : IMessageSink
    {
        public IMessageSinkMessage? Message { get; private set; }

        public bool OnMessage(IMessageSinkMessage message)
        {
            Message = message;
            return true;
        }
    }
}
