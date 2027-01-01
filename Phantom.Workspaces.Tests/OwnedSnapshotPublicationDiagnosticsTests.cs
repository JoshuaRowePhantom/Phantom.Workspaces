using System.Text.Json;
using System.Runtime.ExceptionServices;
using Phantom.Workspaces.Data;
using Phantom.Workspaces.Data.Offline;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Tests;

public sealed class OwnedSnapshotPublicationDiagnosticsTests
{
    [Fact]
    public void BrokerHandleCleanup_StillCapturesOriginalAdmittedSharingFailure()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var scope = TestStorageBroker.Shared.CreateScope("broker-deletion-diagnostic");
        var marker = scope.GetPath(".git");
        File.WriteAllText(marker, "synthetic");
        scope.Complete();
        using var observer = new OwnedSnapshotPublicationDiagnostics(scope.Path);
        using (var reader = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (observer.EnterDeletionOperation("broker-cleanup", [marker]))
        {
            var failure = Assert.Throws<IOException>(() => scope.Dispose());
            Assert.Equal(unchecked((int)0x80070020), failure.HResult);
            var retention = new InvalidOperationException("retention-control");
            var aggregate = Assert.Throws<AggregateException>(() =>
                observer.RetainObservedMetadata(() => throw retention));
            Assert.Same(failure, aggregate.InnerExceptions[0]);
            Assert.Same(retention, aggregate.InnerExceptions[1]);
            Assert.Contains(observer.Records, record => record.Contains("historical-owner unknown"));
            Assert.Contains(observer.Records, record => record.Contains("exact-path " + marker));
            Assert.Equal("synthetic", File.ReadAllText(marker));
        }
        scope.Dispose();
        Assert.True(Directory.Exists(scope.Path));
        TestStorageBroker.Shared.RunScenario("broker-deletion-diagnostic", fresh =>
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
    }

    [Fact]
    public void Admitted1175_CapturesExactOwnedPublicationUsersBeforeRetirement()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = MainTestStorage.GitPath("snapshot-owner");
        Directory.CreateDirectory(root);
        var destination = Path.Combine(root, "owned.json");
        var staging = Path.Combine(root, "owned.json.staging");
        File.WriteAllText(destination, "before");
        File.WriteAllText(staging, "after");
        try
        {
            using var observer = new OwnedSnapshotPublicationDiagnostics(root);
            using var operation = observer.EnterOperation("injected-1175-not-a-reproduction");
            using var publication = OwnedSnapshotFileObservation.BeginPublication(destination, staging, "entity-data");
            using var reader = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
            publication!.Enter("replace");
            var original = new IOException("Injected diagnostic admission only.", unchecked((int)0x80070497));
            Assert.Same(original, Assert.Throws<IOException>((Action)(() => throw original)));
            foreach (var record in observer.Records) TestContext.Current.TestOutputHelper?.WriteLine(record);
            Assert.Contains(observer.Records, record => record.Contains("destination-exists True staging-exists True"));
            Assert.Contains(observer.Records, record => record.Contains("attributes ") && record.Contains("delete-access-code 32"));
            Assert.Contains(observer.Records, record => record.Contains(
                $"ownership-file owned.json file-users pid {Environment.ProcessId} observer-ambiguous True"));
            Assert.Contains(observer.Records, record => record.Contains(
                $"ownership-file owned.json restart-manager owner-pid {Environment.ProcessId} "));
            Assert.Contains(observer.Records, record => record.Contains("ownership-file owned.json.staging file-users status "));
            Assert.Contains(observer.Records, record => record.Contains("ownership-file owned.json.staging restart-manager end-code 0"));
            Assert.DoesNotContain(observer.Records, record => record.Contains(root));
            Assert.True(File.Exists(staging));
        }
        finally { MainTestStorage.RequestCleanup(root); }
    }

    [Theory]
    [InlineData(unchecked((int)0x80070497), true)]
    [InlineData(unchecked((int)0x80070020), false)]
    [InlineData(unchecked((int)0x80070005), false)]
    public void PublicationOwnershipQueryFailure_PreservesOriginalAndRestrictsAdmission(
        int errorCode,
        bool expectedQueries)
    {
        var root = MainTestStorage.Path("snapshot-owner");
        var destination = Path.Combine(root, "owned.json");
        var staging = Path.Combine(root, "owned.json.staging");
        var queried = new List<string>();
        using var observer = new OwnedSnapshotPublicationDiagnostics(
            root,
            publicationFileUsers: path =>
            {
                queried.Add(path);
                throw new InvalidOperationException("Injected ownership query failure.");
            },
            publicationOwners: path =>
            {
                queried.Add(path);
                return ["restart-manager injected-result"];
            });
        using var operation = observer.EnterOperation("injected-admission");
        using (var foreignPublication = OwnedSnapshotFileObservation.BeginPublication(
            Path.Combine(AppContext.BaseDirectory, "foreign.json"),
            Path.Combine(AppContext.BaseDirectory, "foreign.staging"),
            "entity-data"))
        {
            Assert.Null(foreignPublication);
            Assert.Throws<IOException>((Action)(() => throw new IOException("Foreign diagnostic admission control.", errorCode)));
        }
        Assert.Empty(queried);
        Assert.Empty(observer.Records);
        using var publication = OwnedSnapshotFileObservation.BeginPublication(destination, staging, "entity-data");
        publication!.Enter("replace");
        var original = new IOException("Injected diagnostic admission only.", errorCode);
        Assert.Same(original, Assert.Throws<IOException>((Action)(() => throw original)));
        Assert.Equal(expectedQueries ? [destination, destination, staging, staging] : Array.Empty<string>(), queried);
        if (expectedQueries)
        {
            Assert.Equal(2, observer.Records.Count(record => record.Contains("ownership-query-failed api file-users type InvalidOperationException")));
            Assert.Equal(2, observer.Records.Count(record => record.Contains("restart-manager injected-result")));
        }
    }

    [Theory]
    [InlineData(false, FileAttributes.Normal, false)]
    [InlineData(true, FileAttributes.Normal, false)]
    [InlineData(false, FileAttributes.Normal, true)]
    [InlineData(true, FileAttributes.Normal, true)]
    [InlineData(false, FileAttributes.ReadOnly, false)]
    [InlineData(true, FileAttributes.ReadOnly, false)]
    [InlineData(false, FileAttributes.Hidden, false)]
    [InlineData(true, FileAttributes.Hidden, false)]
    [InlineData(false, FileAttributes.System, false)]
    [InlineData(true, FileAttributes.System, false)]
    public void OwnedReplacementControl_ObservesAttributesAndDeleteSharing(
        bool stagingTarget,
        FileAttributes attributes,
        bool holdWithoutDeleteSharing)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = MainTestStorage.GitPath("snapshot-owner");
        Directory.CreateDirectory(root);
        var destination = Path.Combine(root, "owned.json");
        var staging = Path.Combine(root, "owned.json.staging");
        File.WriteAllText(destination, "before");
        File.WriteAllText(staging, "after");
        var originalDestinationAttributes = File.GetAttributes(destination);
        var originalStagingAttributes = File.GetAttributes(staging);
        FileStream? heldReader = null;
        OwnedSnapshotFileObservation.FileLifetime? lifetime = null;
        try
        {
            File.SetAttributes(destination, FileAttributes.Normal);
            File.SetAttributes(staging, FileAttributes.Normal);
            var target = stagingTarget ? staging : destination;
            File.SetAttributes(target, attributes);
            Assert.Equal(attributes, File.GetAttributes(target));
            using var observer = new OwnedSnapshotPublicationDiagnostics(root);
            using var operation = observer.EnterOperation("injected-replacement-control");
            using var publication = OwnedSnapshotFileObservation.BeginPublication(destination, staging, "entity-data");
            if (holdWithoutDeleteSharing)
            {
                lifetime = OwnedSnapshotFileObservation.BeginFile(
                    target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, "intentional-no-delete-sharing");
                heldReader = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                lifetime!.Opened(heldReader.SafeFileHandle);
            }
            Assert.Equal(holdWithoutDeleteSharing ? 32 : 0,
                OwnedSnapshotFileObservation.QueryDeleteAccess(target));
            publication!.Enter("replace");
            var failure = Record.Exception(() => File.Replace(staging, destination, destinationBackupFileName: null));
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"INJECTED CONTROL staging-target {stagingTarget} attributes {(uint)attributes:X8} ({attributes})"
                + $" held-without-delete {holdWithoutDeleteSharing} result {failure?.GetType().Name ?? "success"}"
                + $" hresult {failure?.HResult:X8}");
            foreach (var record in observer.Records)
                TestContext.Current.TestOutputHelper?.WriteLine(record);
            if (holdWithoutDeleteSharing)
                Assert.IsType<IOException>(failure);
            else if (attributes == FileAttributes.Normal)
                Assert.Null(failure);
            if (failure is null)
            {
                Assert.Equal("after", File.ReadAllText(destination));
                Assert.False(File.Exists(staging));
                Assert.Empty(observer.Records);
            }
            else
            {
                Assert.True(failure is IOException or UnauthorizedAccessException);
                Assert.Equal("before", File.ReadAllText(destination));
                Assert.Equal("after", File.ReadAllText(staging));
                var identity = Assert.Single(observer.Records, record => record.Contains(" destination-identity "));
                var stagingIdentityOffset = identity.IndexOf(" staging-identity ", StringComparison.Ordinal);
                var targetIdentity = stagingTarget ? identity[stagingIdentityOffset..] : identity[..stagingIdentityOffset];
                Assert.Contains($"attributes {(uint)attributes:X8} ({attributes})", targetIdentity);
                Assert.Contains($"delete-access-code {OwnedSnapshotFileObservation.QueryDeleteAccess(target)}", targetIdentity);
                Assert.Contains(observer.Records, record => record.Contains($"hresult {failure.HResult:X8}"));
                Assert.DoesNotContain(observer.Records, record => record.Contains(root));
            }
        }
        finally
        {
            heldReader?.Dispose();
            lifetime?.Dispose();
            if (File.Exists(destination)) File.SetAttributes(destination, originalDestinationAttributes);
            if (File.Exists(staging)) File.SetAttributes(staging, originalStagingAttributes);
            MainTestStorage.RequestCleanup(root);
        }
    }

    [Fact]
    public void HeldSyntheticGitMarker_CapturesExactCleanupErrorAndOwnerWithoutDeletingIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = MainTestStorage.GitPath("snapshot-owner");
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, ".git");
        File.WriteAllText(marker, "gitdir: synthetic-owned-marker");
        try
        {
            using var observer = new OwnedSnapshotPublicationDiagnostics(root);
            using (observer.EnterDeletionOperation("held-marker-cleanup", [marker],
                TestContext.Current.Test?.UniqueID, TestContext.Current.Test?.TestDisplayName))
            using (var reader = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var error = Assert.Throws<IOException>(() => Directory.Delete(root, recursive: true));
                foreach (var record in observer.Records) TestContext.Current.TestOutputHelper?.WriteLine(record);
                Assert.True(File.Exists(marker));
                Assert.Contains(observer.Records, record => record.StartsWith("DELETE "));
                Assert.Contains(observer.Records, record => record.Contains($"hresult {error.HResult:X8}"));
                Assert.Contains(observer.Records, record => record.Contains("candidate .git exists True"));
                Assert.Contains(observer.Records, record => record.Contains($"exact-path {marker}"));
                Assert.Contains(observer.Records, record => record.Contains(
                    $"current-post-failure historical-owner unknown pid {Environment.ProcessId}"));
                Assert.Contains(observer.Records, record => record.Contains(
                    $"test-id {TestContext.Current.Test!.UniqueID} test {TestContext.Current.Test.TestDisplayName}"));
                Assert.Contains(observer.Records, record => record.Contains("query file-users observed-utc "));
                Assert.Contains(observer.Records, record => record.Contains("query restart-manager observed-utc "));
                Assert.Contains(observer.Records, record => record.Contains("file-users status 00000000"));
                Assert.Contains(observer.Records, record => record.Contains(
                    $"file-users pid {Environment.ProcessId} observer-ambiguous True"));
                Assert.Contains(observer.Records, record => record.Contains("delete-access-code 32"));
                Assert.Contains(observer.Records, record => record.Contains($"owner-pid {Environment.ProcessId} "));
                Assert.Contains(observer.Records, record => record.Contains("restart-manager end-code 0"));
                var writerError = new InvalidOperationException("diagnostic writer");
                var aggregate = Assert.Throws<AggregateException>(() =>
                    observer.RetainObservedMetadata(() => throw writerError));
                Assert.Same(error, aggregate.InnerExceptions[0]);
                Assert.Same(writerError, aggregate.InnerExceptions[1]);
            }
            var records = observer.Records;
            observer.Dispose();
            using (observer.EnterDeletionOperation("retired-observer", [marker]))
            using (var reader = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Throws<IOException>(() => Directory.Delete(root, recursive: true));
            Assert.Equal(records, observer.Records);
        }
        finally
        {
            MainTestStorage.RequestCleanup(root);
        }
        Assert.True(Directory.Exists(root)); // Actual-outcome cleanup has not run yet.
    }

    [Fact]
    public void RetiredSyntheticGitMarker_ReportsCurrentObservationWithoutExoneratingHistoricalHolder()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = MainTestStorage.GitPath("snapshot-owner");
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, ".git");
        File.WriteAllText(marker, "gitdir: synthetic-owned-marker");
        using var reader = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
        var handle = reader.SafeFileHandle;
        var thread = Environment.CurrentManagedThreadId;
        var deleting = false;
        IOException? original = null;
        void ReleaseHolder(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (!deleting || Environment.CurrentManagedThreadId != thread || original is not null ||
                args.Exception is not IOException error || error.HResult != unchecked((int)0x80070020))
                return;
            original = error;
            reader.Dispose();
        }
        // Register first: the real failing deletion precedes retirement, but the
        // diagnostic snapshot follows it. The original exception must still escape.
        AppDomain.CurrentDomain.FirstChanceException += ReleaseHolder;
        try
        {
            using var observer = new OwnedSnapshotPublicationDiagnostics(root);
            using var operation = observer.EnterDeletionOperation("retiring-marker-cleanup", [marker]);
            deleting = true;
            var error = Assert.Throws<IOException>(() => Directory.Delete(root, recursive: true));
            deleting = false;
            Assert.Same(original, error);
            Assert.Contains("RemoveDirectory", error.StackTrace);
            Assert.True(handle.IsClosed);
            Assert.True(File.Exists(marker));
            Assert.Equal("gitdir: synthetic-owned-marker", File.ReadAllText(marker));
            foreach (var record in observer.Records) TestContext.Current.TestOutputHelper?.WriteLine(record);
            Assert.Contains(observer.Records, record => record.Contains($"hresult {error.HResult:X8}"));
            Assert.Contains(observer.Records, record => record.Contains($"exact-path {marker}"));
            Assert.Contains(observer.Records, record => record.Contains(
                "current-post-failure historical-owner unknown"));
            Assert.Contains(observer.Records, record => record.Contains("file-users status 00000000"));
            Assert.Contains(observer.Records, record => record.Contains("delete-access-code 0"));
            Assert.Contains(observer.Records, record => record.Contains("restart-manager end-code 0"));
        }
        finally
        {
            deleting = false;
            AppDomain.CurrentDomain.FirstChanceException -= ReleaseHolder;
            reader.Dispose();
            MainTestStorage.RequestCleanup(root);
        }
        Assert.True(Directory.Exists(root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletionOwnershipQueryFailure_PreservesOriginalAndOtherExactPathObservations(bool failFileUsers)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = MainTestStorage.GitPath("snapshot-owner");
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, ".git");
        File.WriteAllText(marker, "gitdir: synthetic-owned-marker");
        var queried = new List<string>();
        IEnumerable<string> Inspect(string path, bool fileUsers)
        {
            queried.Add(path);
            if (fileUsers == failFileUsers) throw new IOException("Injected diagnostic query failure.");
            return ["injected successful exact-path observation"];
        }
        try
        {
            using var observer = new OwnedSnapshotPublicationDiagnostics(root,
                publicationFileUsers: path => Inspect(path, true),
                publicationOwners: path => Inspect(path, false));
            using var operation = observer.EnterDeletionOperation("query-failure-cleanup", [marker]);
            using var reader = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
            var error = Assert.Throws<IOException>(() => Directory.Delete(root, recursive: true));
            Assert.Equal(unchecked((int)0x80070020), error.HResult);
            Assert.Contains("RemoveDirectory", error.StackTrace);
            Assert.True(File.Exists(marker));
            Assert.Equal(new[] { marker, marker }, queried);
            Assert.Contains(observer.Records, record => record.Contains(
                $"ownership-query-failed api {(failFileUsers ? "file-users" : "restart-manager")} type IOException"));
            Assert.Contains(observer.Records, record => record.Contains("injected successful exact-path observation"));
            Assert.Contains(observer.Records, record => record.Contains("delete-access-code 32"));
            var retention = new InvalidOperationException("Injected receipt writer failure.");
            var aggregate = Assert.Throws<AggregateException>(() =>
                observer.RetainObservedMetadata(() => throw retention));
            Assert.Same(error, aggregate.InnerExceptions[0]);
            Assert.Same(retention, aggregate.InnerExceptions[1]);
        }
        finally { MainTestStorage.RequestCleanup(root); }
        Assert.True(Directory.Exists(root));
    }

    [Fact]
    public void DeletionAdmission_RejectsForeignOrUnboundedFiles()
    {
        var root = MainTestStorage.Path("snapshot-owner");
        using var observer = new OwnedSnapshotPublicationDiagnostics(root);
        Assert.Throws<ArgumentException>(() =>
            observer.EnterDeletionOperation("foreign", [Path.Combine(AppContext.BaseDirectory, ".git")]));
        Assert.Throws<ArgumentException>(() =>
            observer.EnterDeletionOperation("unbounded", Enumerable.Range(0, 5).Select(i => Path.Combine(root, i + ".git"))));
        Assert.Empty(observer.Records);
    }

    [Fact]
    public void RetentionFailure_PreservesExactOriginalAndDiagnosticExceptions()
    {
        var original = new IOException("original publication");
        var retention = new UnauthorizedAccessException("owned diagnostic writer");
        var aggregate = Assert.Throws<AggregateException>(() =>
            OwnedSnapshotPublicationDiagnostics.RetainMetadata(original, () => throw retention));
        Assert.Same(original, aggregate.InnerExceptions[0]);
        Assert.Same(retention, aggregate.InnerExceptions[1]);
        OwnedSnapshotPublicationDiagnostics.RetainMetadata(original, () => { });
    }

    [Theory]
    [InlineData("entity-metadata")]
    [InlineData("entity-data")]
    public async Task HeldOwnedReader_CapturesOriginalPublicationFailureBeforeStagingRetirement(string publicationKind)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = MainTestStorage.GitPath("snapshot-owner");
        Directory.CreateDirectory(root);
        try
        {
            LibGit2Sharp.Repository.Init(root);
            var store = new FilesystemDataAccessLayer(root);
            var id = new EntityId(Guid.NewGuid().ToString());
            ConcurrencyTag? tag = null;
            UpdateRequest Request(string value) => new()
            {
                UpdateMetadata = new UpdateMetadata { Comment = new Markdown { Text = "owned diagnostic" } },
                Changes = [new EntityChange
                {
                    EntityId = id,
                    ConcurrencyTag = tag,
                    EntityChangeMode = EntityChangeMode.Replace,
                    Data = JsonSerializer.SerializeToElement(new { value }),
                }],
            };
            tag = Assert.Single((await store.UpdateAsync(Request("before"), TestContext.Current.CancellationToken)).EntityResults).ConcurrencyTag;
            var destination = publicationKind switch
            {
                "entity-metadata" => Assert.Single(Directory.EnumerateFiles(root, "*.meta", SearchOption.AllDirectories)),
                "entity-data" => Assert.Single(Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories)),
                _ => throw new ArgumentOutOfRangeException(nameof(publicationKind)),
            };
            using var observer = new OwnedSnapshotPublicationDiagnostics(root);
            using (observer.EnterOperation("held-owned-reader"))
            using (var lifetime = OwnedSnapshotFileObservation.BeginFile(destination, FileMode.Open, FileAccess.Read, FileShare.Read,
                "intentional-held-reader"))
            using (var reader = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                lifetime!.Opened(reader.SafeFileHandle);
                var error = await Assert.ThrowsAsync<IOException>(() => store.UpdateAsync(Request("after"), TestContext.Current.CancellationToken));
                foreach (var record in observer.Records)
                    TestContext.Current.TestOutputHelper?.WriteLine(record);
                Assert.Contains(observer.Records, line => line.Contains($"hresult {error.HResult:X8}"));
                Assert.Contains(observer.Records, line => line.Contains("request held-owned-reader"));
                Assert.Contains(observer.Records, line => line.Contains($"kind {publicationKind} stage replace"));
                Assert.Contains(observer.Records, line => line.Contains($"destination {Path.GetRelativePath(root, destination)} staging "));
                Assert.Contains(observer.Records, line => line.Contains("destination-exists True staging-exists True"));
                Assert.Contains(observer.Records, line => line.Contains("exact-operation-captured True"));
                Assert.Contains(observer.Records, line => line.Contains("role intentional-held-reader")
                    && line.Contains("stage at-original-failure") && line.Contains("share Read") && line.Contains("closed False"));
                AssertClosedStagingWriterIdentity(observer.Records, Path.GetRelativePath(root, destination));
                Assert.Contains(observer.Records, line => line.Contains("access Read share Read, Delete stage scope-retired")
                    && line.Contains("closed True"));
                Assert.Contains(observer.Records, line => line.Contains("destination-identity") && !line.Contains("open-error"));
                Assert.DoesNotContain(observer.Records, line => line.Contains(root));
                Assert.Empty(Directory.EnumerateFiles(root, "*.staging", SearchOption.AllDirectories));
            }
            var beforeDispose = observer.Records;
            observer.Dispose();
            using (observer.EnterOperation("after-dispose"))
            using (var reader = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
                await Assert.ThrowsAsync<IOException>(() => store.UpdateAsync(Request("later"), TestContext.Current.CancellationToken));
            Assert.Equal(beforeDispose, observer.Records);
        }
        finally
        {
            MainTestStorage.RequestCleanup(root);
        }
    }

    [Fact]
    public void UnadmittedOrUnrelatedExceptions_DoNotInspectOrReportFiles()
    {
        using var observer = new OwnedSnapshotPublicationDiagnostics(Path.Combine(AppContext.BaseDirectory, "nonexistent-owned-root"));
        var foreign = Path.Combine(AppContext.BaseDirectory, "foreign-snapshot.meta");
        Assert.Null(OwnedSnapshotFileObservation.BeginPublication(foreign, foreign + ".staging", "entity-metadata"));
        Assert.Null(OwnedSnapshotFileObservation.BeginFile(foreign, FileMode.Open, FileAccess.Read, FileShare.Read));
        Assert.Throws<IOException>((Action)(() => throw new IOException("private source path")));
        using (observer.EnterOperation("unrelated-operation"))
            Assert.Throws<IOException>((Action)(() => throw new IOException("private source path")));
        Assert.Empty(observer.Records);
    }

    [Fact]
    public async Task ForeignPublicationFailure_IsNotAdmittedByAnUnrelatedObservationRoot()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = MainTestStorage.Path("snapshot-owner");
        Directory.CreateDirectory(root);
        try
        {
            var store = new FilesystemDataAccessLayer(root);
            var id = new EntityId(Guid.NewGuid());
            UpdateRequest Request(ConcurrencyTag? tag, string value) => new()
            {
                UpdateMetadata = new UpdateMetadata { Comment = new Markdown { Text = "Owned admission control." } },
                Changes = [new EntityChange
                {
                    EntityId = id,
                    ConcurrencyTag = tag,
                    EntityChangeMode = EntityChangeMode.Replace,
                    Data = JsonSerializer.SerializeToElement(new { value }),
                }],
            };
            var tag = Assert.Single((await store.UpdateAsync(Request(null, "before"),
                TestContext.Current.CancellationToken)).EntityResults).ConcurrencyTag;
            using var observer = new OwnedSnapshotPublicationDiagnostics(Path.Combine(root, "unrelated-admission"));
            using (observer.EnterOperation("foreign-real-publication"))
            using (var reader = new FileStream(Assert.Single(Directory.EnumerateFiles(root, "*.meta", SearchOption.AllDirectories)),
                FileMode.Open, FileAccess.Read, FileShare.Read))
                await Assert.ThrowsAsync<IOException>(() => store.UpdateAsync(Request(tag, "after"),
                    TestContext.Current.CancellationToken));
            Assert.Empty(observer.Records);
        }
        finally
        {
            MainTestStorage.RequestCleanup(root);
        }
    }

    internal static void AssertClosedStagingWriterIdentity(IEnumerable<string> records, string destination)
    {
        var lines = records.Select(line => line.Trim()).ToArray();
        var paths = Assert.Single(lines, line => line.Contains($" destination {destination} staging "));
        var staging = paths[(paths.LastIndexOf(" staging ", StringComparison.Ordinal) + " staging ".Length)..];
        var writer = Assert.Single(lines, line => line.Contains(
            $" file {staging} mode CreateNew access Write share None stage scope-retired ")
            && line.EndsWith(" closed True", StringComparison.Ordinal));
        var identity = writer[(writer.LastIndexOf(" identity ", StringComparison.Ordinal) + " identity ".Length)..^" closed True".Length];
        Assert.DoesNotContain("query-error", identity);
        Assert.Contains(lines, line => line.Contains($" staging-identity {identity}"));
    }
}
