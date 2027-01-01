using System.Text.Json;
using Phantom.Workspaces.Services.Access;

namespace Phantom.Workspaces.Tests.Access;

public sealed class ReleaseMemoryFailureObservationTests
{
    [Fact]
    public async Task LoadHeldFile_ReportsTheActualOpenFailureWithoutChangingItsOwner()
    {
        var directory = NewDirectory();
        try
        {
            var path = Path.Combine(directory, "memory.json");
            await File.WriteAllTextAsync(path, """{"version":1,"records":[]}""",
                TestContext.Current.CancellationToken);
            using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            var failures = new List<ReleaseMemoryFailure>();
            var store = new ReleaseMemoryStore(path) { FailureObserved = failures.Add };
            var error = await Assert.ThrowsAsync<IOException>(
                async () => await store.LoadAsync(TestContext.Current.CancellationToken));
            AssertFailure(Assert.Single(failures), "load-open", error);
            Assert.True(held.CanRead);
        }
        finally { MainTestStorage.RequestCleanup(directory); }
    }

    [Theory]
    [InlineData("{", "load-deserialize")]
    [InlineData("""{"version":2,"records":[]}""", "load-validate")]
    public async Task LoadFailure_RetainsExactOperationAndSafeExceptionIdentity(string json, string operation)
    {
        var directory = NewDirectory();
        try
        {
            var path = Path.Combine(directory, "memory.json");
            await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);
            var failures = new List<ReleaseMemoryFailure>();
            var store = new ReleaseMemoryStore(path) { FailureObserved = failures.Add };
            var error = await Assert.ThrowsAnyAsync<JsonException>(
                async () => await store.LoadAsync(TestContext.Current.CancellationToken));
            AssertFailure(Assert.Single(failures), operation, error);
            using var closed = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { MainTestStorage.RequestCleanup(directory); }
    }

    [Theory]
    [InlineData(false, "save-create-directory")]
    [InlineData(true, "save-publish")]
    public async Task SaveFilesystemFailure_IsObservedBeforeStagingCleanup(bool publish, string operation)
    {
        var directory = NewDirectory();
        try
        {
            var parent = Path.Combine(directory, "blocked");
            var path = Path.Combine(parent, "memory.json");
            if (publish)
                Directory.CreateDirectory(path);
            else
                await File.WriteAllTextAsync(parent, "owned synthetic blocker", TestContext.Current.CancellationToken);
            var failures = new List<ReleaseMemoryFailure>();
            var stagingPresent = false;
            var store = new ReleaseMemoryStore(path)
            {
                FailureObserved = failure =>
                {
                    failures.Add(failure);
                    stagingPresent = Directory.Exists(parent)
                        && Directory.EnumerateFiles(parent, "*.pending").Any();
                },
            };
            var error = await Record.ExceptionAsync(
                async () => await store.SaveAsync([], TestContext.Current.CancellationToken));
            Assert.True(error is IOException or UnauthorizedAccessException);
            AssertFailure(Assert.Single(failures), operation, error!);
            Assert.Equal(publish, stagingPresent);
            Assert.Empty(Directory.EnumerateFiles(directory, "*.pending", SearchOption.AllDirectories));
        }
        finally { MainTestStorage.RequestCleanup(directory); }
    }

    [Fact]
    public async Task SavePreparationFailure_IsObservedBeforeAsyncCloseAndPropagatesTheSameException()
    {
        var directory = NewDirectory();
        try
        {
            var error = new IOException("Synthetic private details must not enter the observation.");
            var failures = new List<ReleaseMemoryFailure>();
            var stagingPresent = false;
            var store = new ReleaseMemoryStore(Path.Combine(directory, "memory.json"))
            {
                FailureObserved = failure =>
                {
                    failures.Add(failure);
                    stagingPresent = Directory.EnumerateFiles(directory, "*.pending").Any();
                },
            };
            var records = Enumerable.Range(0, 1).Select<int, ReleaseMemoryRecord>(_ => throw error);
            Assert.Same(error, await Record.ExceptionAsync(
                async () => await store.SaveAsync(records, TestContext.Current.CancellationToken)));
            AssertFailure(Assert.Single(failures), "save-serialize", error);
            Assert.True(stagingPresent);
            Assert.Empty(Directory.EnumerateFiles(directory, "*.pending"));
        }
        finally { MainTestStorage.RequestCleanup(directory); }
    }

    [Fact]
    public async Task SuccessAndCancellation_DoNotReportPersistenceFailuresOrPublishCancelledContents()
    {
        var directory = NewDirectory();
        try
        {
            var path = Path.Combine(directory, "memory.json");
            var failures = new List<ReleaseMemoryFailure>();
            var store = new ReleaseMemoryStore(path) { FailureObserved = failures.Add };
            Assert.Empty(await store.LoadAsync(TestContext.Current.CancellationToken));
            await store.SaveAsync([], TestContext.Current.CancellationToken);
            var original = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            Assert.Empty(await store.LoadAsync(TestContext.Current.CancellationToken));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await store.SaveAsync([], cancelled.Token));
            Assert.Equal(original, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.pending"));
            Assert.Empty(failures);
        }
        finally { MainTestStorage.RequestCleanup(directory); }
    }

    private static string NewDirectory()
    {
        var directory = MainTestStorage.Path("access-memory-observation-tests");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void AssertFailure(ReleaseMemoryFailure failure, string operation, Exception error)
    {
        Assert.Equal(operation, failure.Operation);
        Assert.Equal(error.GetType().FullName, failure.ExceptionType);
        Assert.Equal(error.HResult, failure.HResult);
        Assert.DoesNotContain(error.Message, failure.ToString(), StringComparison.Ordinal);
    }
}
