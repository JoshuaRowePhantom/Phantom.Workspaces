using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Phantom.Workspaces.Configuration;
using Phantom.Workspaces.ProcessAcceptance;
using Phantom.Workspaces.Services.Logging;

namespace Phantom.Workspaces.Tests;

public sealed class ProcessStageDiagnosticsTests
{
    [Fact]
    public void SplitFailureArtifacts_LockedReceiptDoesNotBlockOtherOwnedPruning()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = MainTestStorage.Path("split-artifact-locked-receipt");
        var setup = new SplitFailureArtifacts(root);
        var ambiguous = setup.AllocatePath();
        var removable = setup.AllocatePath();
        var current = setup.AllocatePath();
        const string report = "scenario-failure.log";
        setup.Publish(ambiguous, staging => File.WriteAllText(Path.Combine(staging, report), "ambiguous"));
        setup.Publish(removable, staging => File.WriteAllText(Path.Combine(staging, report), "old"));
        var sibling = Directory.CreateDirectory(Path.Combine(root, ".active-" + Guid.NewGuid().ToString("N"))).FullName;
        using var held = File.Open(Path.Combine(ambiguous, "split-sanitized-v1.finalized"),
            FileMode.Open, FileAccess.Read, FileShare.None);
        var policy = new SplitFailureArtifacts(root, maximumCount: 1);
        var failure = Assert.Throws<PublishedSplitArtifactPruneException>(() =>
            policy.Publish(current, staging => File.WriteAllText(Path.Combine(staging, report), "current")));
        Assert.Equal(current, failure.PublishedPath);
        Assert.Contains(Path.GetFileName(ambiguous), failure.InnerException!.Message);
        Assert.IsAssignableFrom<IOException>(failure.InnerException.InnerException);
        Assert.Equal("current", File.ReadAllText(Path.Combine(current, report)));
        Assert.Equal("ambiguous", File.ReadAllText(Path.Combine(ambiguous, report)));
        Assert.False(Directory.Exists(removable));
        Assert.True(Directory.Exists(sibling));
    }

    [Fact]
    public void SplitFailureArtifacts_LockedOldBundleDoesNotPreventPublishingCurrentReport()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = MainTestStorage.Path("split-artifact-prune-failure");
        var policy = new SplitFailureArtifacts(root, maximumCount: 1);
        var old = policy.AllocatePath();
        var current = policy.AllocatePath();
        var sibling = Path.Combine(root, ".active-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sibling);
        File.WriteAllText(Path.Combine(sibling, "sentinel"), "untouched");
        const string report = "scenario-failure.log";
        policy.Publish(old, staging => File.WriteAllText(Path.Combine(staging, report), "old"));
        using var held = File.Open(Path.Combine(old, report), FileMode.Open, FileAccess.Read, FileShare.Read);
        var error = Assert.Throws<PublishedSplitArtifactPruneException>(() =>
            policy.Publish(current, staging => File.WriteAllText(Path.Combine(staging, report), "current")));
        Assert.Equal(current, error.PublishedPath);
        Assert.IsAssignableFrom<IOException>(error.InnerException);
        Assert.Equal("current", File.ReadAllText(Path.Combine(current, report)));
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(sibling, "sentinel")));
        Assert.False(Directory.Exists(Path.Combine(root, ".active-" + Path.GetFileName(current))));
    }

    [Fact]
    public void SplitFailureArtifacts_FailedPublicationCleansOnlyItsOwnStaging()
    {
        var root = MainTestStorage.Path("split-artifact-failure");
        var policy = new SplitFailureArtifacts(root);
        var destination = policy.AllocatePath();
        var occupied = policy.AllocatePath();
        var sibling = Path.Combine(root, ".active-" + Path.GetFileName(occupied));
        Directory.CreateDirectory(sibling);
        File.WriteAllText(Path.Combine(sibling, "sentinel"), "untouched");
        var primary = new IOException("injected artifact write failure");
        string? failedStaging = null;
        Assert.Same(primary, Assert.Throws<IOException>(() => policy.Publish(destination, staging =>
        {
            failedStaging = staging;
            File.WriteAllText(Path.Combine(staging, "snapshot-publication.log"), "partial");
            throw primary;
        })));
        Assert.NotNull(failedStaging);
        Assert.False(Path.Exists(failedStaging));
        Assert.False(Path.Exists(destination));
        Assert.Throws<IOException>(() => policy.Publish(occupied, _ => Assert.Fail("Cannot claim another staging path.")));
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(sibling, "sentinel")));
    }

    [Fact]
    public void SplitFailureArtifacts_LockedStagingPreservesPrimaryAndCleanupFailure()
    {
        if (!OperatingSystem.IsWindows()) return;
        var policy = new SplitFailureArtifacts(MainTestStorage.Path("split-artifact-locked"));
        var destination = policy.AllocatePath();
        var primary = new InvalidOperationException("injected publication failure");
        FileStream? held = null;
        string? active = null;
        try
        {
            var combined = Assert.Throws<AggregateException>(() => policy.Publish(destination, staging =>
            {
                active = staging;
                held = File.Open(Path.Combine(staging, "snapshot-publication.log"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                throw primary;
            }));
            Assert.Same(primary, combined.InnerExceptions[0]);
            Assert.Contains(active!, combined.InnerExceptions[1].Message);
            Assert.IsAssignableFrom<IOException>(combined.InnerExceptions[1].InnerException);
            Assert.True(Directory.Exists(active));
            Assert.False(Directory.Exists(destination));
        }
        finally { held?.Dispose(); }
    }

    [Fact]
    public async Task SplitFailureArtifacts_ParallelPublicationsBoundCountBytesAndAgeWithoutTouchingUnownedPaths()
    {
        var root = MainTestStorage.Path("split-artifact-policy");
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-19T20:00:00Z"));
        var policy = new SplitFailureArtifacts(root, maximumCount: 3, maximumBytes: 500,
            maximumAge: TimeSpan.FromDays(1), clock: clock);
        var old = policy.AllocatePath();
        Publish(old, 10);
        clock.Advance(TimeSpan.FromDays(2));
        var unrelated = policy.AllocatePath();
        var active = Path.Combine(root, ".active-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(unrelated);
        Directory.CreateDirectory(active);
        File.WriteAllText(Path.Combine(unrelated, "sentinel"), "untouched");
        File.WriteAllText(Path.Combine(active, "sentinel"), "untouched");
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            Task.Run(() => Publish(policy.AllocatePath(), 170), TestContext.Current.CancellationToken)));
        Assert.False(Directory.Exists(old));
        var owned = Directory.GetDirectories(root).Except([active, unrelated]).ToArray();
        Assert.Equal(2, owned.Length);
        Assert.InRange(owned.Sum(path => Directory.GetFiles(path).Sum(file => new FileInfo(file).Length)), 1, 500);
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(unrelated, "sentinel")));
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(active, "sentinel")));

        void Publish(string path, int size)
            => policy.Publish(path, staging => File.WriteAllText(Path.Combine(staging, "snapshot-publication.log"), new string('x', size)));
    }

    [Fact]
    public void RetainedDiagnosticsCanReadAnActiveRoleLogWithoutInterruptingTheWriter()
    {
        var fixture = MainTestStorage.GitPath("split-fixture");
        var artifact = MainTestStorage.Path("sanitized-evidence");
        var logs = Path.Combine(fixture, "worker-logs");
        Directory.CreateDirectory(logs);
        try
        {
            using var stream = new FileStream(Path.Combine(logs, "active.log"),
                FileMode.Create, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream) { AutoFlush = true };
            writer.WriteLine("active credential-secret");
            ProcessStageDiagnostics.RetainRoleLogs(fixture, artifact, "credential-secret");
            Assert.Contains("active [redacted]", File.ReadAllText(Path.Combine(artifact, "worker-logs", "active.log")));
            writer.WriteLine("still active");
        }
        finally
        {
            MainTestStorage.RequestCleanup(fixture);
            MainTestStorage.RequestCleanup(artifact);
        }
    }

    [Fact]
    public void DeadlineDiagnostic_IdentifiesCurrentAwaitWithoutCompletingIt()
    {
        var lines = new List<string>();
        var clock = new FakeTimeProvider();
        var diagnostics = new ProcessStageDiagnostics(lines.Add, clock);
        diagnostics.Report("caller-gui-bootstrap");
        clock.Advance(TimeSpan.FromMilliseconds(17));
        diagnostics.Report("caller-gui-initialization");
        clock.Advance(TimeSpan.FromSeconds(90));
        diagnostics.Fail(new OperationCanceledException("private endpoint"));

        Assert.Contains(lines, line => line.Contains("completed caller-gui-bootstrap elapsed-ms 17"));
        Assert.Contains(lines, line => line.Contains("failed caller-gui-initialization elapsed-ms 90000"));
        Assert.DoesNotContain(lines, line => line.Contains("completed caller-gui-initialization"));
        Assert.DoesNotContain(lines, line => line.Contains("private endpoint"));
        Assert.All(lines, line => Assert.True(DateTimeOffset.TryParse(line.Split(' ')[1], out _)));
    }

    [Fact]
    public void RetainedDiagnostics_RedactCredentialsEndpointsAndFixtureIdentities()
    {
        const string entity = "10101010-1010-4010-8010-000000001611";
        var sanitized = ProcessStageDiagnostics.Sanitize(
            $"STAGE caller-gui-initialization {entity} https://private.example/path "
            + "credential-secret fixture-user fixture-host fixture-session",
            "credential-secret", "fixture-user", "fixture-host", "fixture-session");
        Assert.Contains("caller-gui-initialization", sanitized);
        foreach (var secret in new[] { entity, "private.example", "credential-secret",
                     "fixture-user", "fixture-host", "fixture-session" })
            Assert.DoesNotContain(secret, sanitized);
    }

    [Fact]
    public void OperationalLoadingRecord_PreservesIdentityAndCorrelation_WhileRetainedArtifactRedactsIdentity()
    {
        const string sessionEntityId = "10101010-1010-4010-8010-000000001611";
        const string ownerProfileEntityId = "10101010-1010-4010-8010-000000001613";
        const string agentSessionId = "fixture-session";
        const string attempt = "20202020202040208020000000001679";
        var fixture = MainTestStorage.GitPath("split-fixture");
        var artifact = MainTestStorage.Path("sanitized-evidence");
        var callerLogs = Path.Combine(fixture, "caller-logs");
        try
        {
            using (var loggerFactory = LoggingBootstrap.CreateLoggerFactory(
                new LogDirectoryProvider(new WorkspacesConfiguration { LogDirectory = callerLogs }, null)))
            {
                loggerFactory.CreateLogger("SessionLoading").LogInformation(
                    "Session loading; attempt {Attempt}; stage ready-publication; outcome ready. "
                    + "session-entity-id {SessionEntityId}; agent-session-id {AgentSessionId}; owner-profile-entity-id {OwnerProfileEntityId}.",
                    attempt,
                    sessionEntityId,
                    agentSessionId,
                    ownerProfileEntityId);
            }

            var rawFile = Assert.Single(Directory.GetFiles(callerLogs, "*.log"));
            var raw = File.ReadAllText(rawFile);
            var correlatedOutcome = $"Session loading; attempt {attempt}; stage ready-publication; outcome ready.";
            Assert.Contains(
                $"{correlatedOutcome} session-entity-id {sessionEntityId}; agent-session-id {agentSessionId}; owner-profile-entity-id {ownerProfileEntityId}.",
                raw,
                StringComparison.Ordinal);

            ProcessStageDiagnostics.RetainRoleLogs(fixture, artifact, agentSessionId);

            var retainedFile = Assert.Single(Directory.GetFiles(artifact, "*.log", SearchOption.AllDirectories));
            Assert.Equal(Path.Combine(artifact, "caller-logs", Path.GetFileName(rawFile)), retainedFile);
            var retained = File.ReadAllText(retainedFile);
            Assert.Contains(
                $"{correlatedOutcome} session-entity-id [entity-id]; agent-session-id [redacted]; owner-profile-entity-id [entity-id].",
                retained,
                StringComparison.Ordinal);
            foreach (var identity in new[] { sessionEntityId, agentSessionId, ownerProfileEntityId })
                Assert.DoesNotContain(identity, retained, StringComparison.Ordinal);
            Assert.Equal(raw, File.ReadAllText(rawFile));
        }
        finally
        {
            if (Directory.Exists(fixture))
                MainTestStorage.RequestCleanup(fixture);
            if (Directory.Exists(artifact))
                MainTestStorage.RequestCleanup(artifact);
        }
    }

    [Fact]
    public void StageIdentifiers_CannotCarryPrivatePayloads()
    {
        var diagnostics = new ProcessStageDiagnostics(_ => { });
        Assert.Throws<ArgumentException>(() => diagnostics.Report("https://private.example"));
    }

    [Fact]
    public void GitFixturePaths_DoNotInheritDeepBinaryOutputDirectory()
    {
        var path = MainTestStorage.GitPath("split-fixture");
        Assert.StartsWith(Phantom.Workspaces.Testing.Storage.TestStorageBroker.Shared.BaseDirectory
            + Path.DirectorySeparatorChar, path);
        Assert.Equal("subject", Path.GetFileName(path));
        Assert.DoesNotContain(Path.Combine("bin", "Debug"), path);
        Assert.False(Path.GetRelativePath(AppContext.BaseDirectory, path)
            .StartsWith("TestResults" + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    [Fact]
    public void DeadlineDiagnostic_ReportsDeepestUncompletedStartupOperation()
    {
        var now = DateTimeOffset.Parse("2026-10-10T01:00:10Z");
        var lines = new[]
        {
            "STARTUP 2026-10-10T01:00:00Z started schema-update thread 8",
            "STARTUP 2026-10-10T01:00:01Z started git-filesystem-update thread 8",
            "STARTUP 2026-10-10T01:00:02Z completed git-filesystem-update elapsed-ms 1000 thread 8",
            "STARTUP 2026-10-10T01:00:03Z started git-commit thread 8",
        };
        Assert.Equal("git-commit; active elapsed-ms 7000",
            ProcessStageDiagnostics.DescribeActiveStartup(lines, now));
        Assert.Equal("schema-update; active elapsed-ms 10000",
            ProcessStageDiagnostics.DescribeActiveStartup(
                lines.Append("STARTUP 2026-10-10T01:00:09Z completed git-commit elapsed-ms 6000 thread 8"), now));
    }

    [Theory]
    [InlineData("caller-window-construction")]
    [InlineData("worker-transport-start")]
    [InlineData("caller-gui-initialization")]
    public async Task OperationalFailure_IsCapturedBeforeCleanupAndCannotBeOverwritten(string stage)
    {
        var clock = new FakeTimeProvider();
        var operations = new List<string>();
        var cleanups = new List<string>();
        var diagnostics = new ProcessStageDiagnostics(operations.Add, clock);
        var cleanup = new ProcessStageDiagnostics(cleanups.Add, clock);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var lifetime = new DiagnosticAsyncLifetime(
                new ClockAdvancingDisposable(clock), cleanup, "shutdown");
            if (stage.EndsWith("construction", StringComparison.Ordinal))
                diagnostics.Run<object>(stage, () =>
                {
                    clock.Advance(TimeSpan.FromMilliseconds(17));
                    throw new InvalidOperationException();
                });
            else
                await diagnostics.RunAsync(stage, () =>
                {
                    clock.Advance(TimeSpan.FromMilliseconds(17));
                    return Task.FromException(new InvalidOperationException());
                });
        });
        diagnostics.Fail(new InvalidOperationException());
        diagnostics.Complete();
        Assert.Single(operations, line => line.Contains($"failed {stage} elapsed-ms 17"));
        Assert.DoesNotContain(operations, line => line.Contains("completed " + stage));
        Assert.DoesNotContain(operations, line => line.Contains("shutdown"));
        Assert.Contains(cleanups, line => line.Contains("completed shutdown elapsed-ms 5000"));
    }

    [Fact]
    public void RetainedArtifacts_ContainOnlySanitizedRoleLogsNotEntityDocumentsOrGitHistory()
    {
        var fixture = MainTestStorage.GitPath("split-fixture");
        var artifact = MainTestStorage.Path("sanitized-evidence");
        Directory.CreateDirectory(Path.Combine(fixture, "caller-logs"));
        Directory.CreateDirectory(Path.Combine(fixture, "entities", ".git", "logs"));
        File.WriteAllText(Path.Combine(fixture, "caller-logs", "process.log"),
            "private-user private-machine credential-secret");
        File.WriteAllText(Path.Combine(fixture, "entities", "private.json"), "private-user private-machine");
        File.WriteAllText(Path.Combine(fixture, "entities", ".git", "logs", "HEAD"), "private-user private-machine");
        ProcessStageDiagnostics.RetainRoleLogs(fixture, artifact,
            "private-user", "private-machine", "credential-secret");

        var log = Assert.Single(Directory.EnumerateFiles(artifact, "*", SearchOption.AllDirectories));
        Assert.Equal(Path.Combine(artifact, "caller-logs", "process.log"), log);
        var retained = File.ReadAllText(log);
        Assert.DoesNotContain("private-user", retained);
        Assert.DoesNotContain("private-machine", retained);
        Assert.DoesNotContain("credential-secret", retained);
        Assert.True(File.Exists(Path.Combine(fixture, "entities", "private.json")));
        Assert.True(File.Exists(Path.Combine(fixture, "entities", ".git", "logs", "HEAD")));
    }

    [Fact]
    public void RetainedArtifacts_OverlongLinesAndExcessFiles_AreOmittedWithinBudget()
    {
        var fixture = MainTestStorage.GitPath("split-fixture");
        var artifact = MainTestStorage.Path("sanitized-evidence");
        var logs = Path.Combine(fixture, "caller-logs");
        Directory.CreateDirectory(logs);
        for (var index = 0; index < 40; index++)
            File.WriteAllText(Path.Combine(logs, $"process-{index}.log"),
                $"safe credential-secret\n{new string('z', 300_000)}credential-secret");
        Directory.CreateDirectory(Path.Combine(logs, "foreign"));
        File.WriteAllText(Path.Combine(logs, "foreign", "ignored.log"), "foreign");

        ProcessStageDiagnostics.RetainRoleLogs(fixture, artifact, "credential-secret");

        var files = Directory.GetFiles(artifact, "*.log", SearchOption.AllDirectories);
        Assert.InRange(files.Length, 2, 13);
        Assert.InRange(files.Sum(file => new FileInfo(file).Length), 1, 1024 * 1024);
        Assert.Contains("truncated", File.ReadAllText(Path.Combine(artifact, "retention.log")));
        Assert.All(files.Where(file => Path.GetFileName(file) != "retention.log"), file =>
        {
            var retained = File.ReadAllText(file);
            Assert.Contains("safe [redacted]", retained);
            Assert.Contains("truncated", retained);
            Assert.DoesNotContain("credential-secret", retained);
            Assert.DoesNotContain("zzzz", retained);
        });
        Assert.DoesNotContain(files, file => Path.GetFileName(file) == "ignored.log");
    }

    [Fact]
    public void GuardedOperation_DoesNotFalselyCompleteOrResetAnAlreadyStartedStage()
    {
        var clock = new FakeTimeProvider();
        var lines = new List<string>();
        var diagnostics = new ProcessStageDiagnostics(lines.Add, clock);
        diagnostics.Report("caller-window-construction");
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Throws<InvalidOperationException>(() => diagnostics.Run<object>("caller-window-construction", () =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(17));
            throw new InvalidOperationException();
        }));
        Assert.Single(lines, line => line.Contains("started caller-window-construction"));
        Assert.Single(lines, line => line.Contains("failed caller-window-construction elapsed-ms 67"));
        Assert.DoesNotContain(lines, line => line.Contains("completed caller-window-construction"));
    }

    [Theory]
    [InlineData(null, "no-response")]
    [InlineData(500, "500")]
    [InlineData(404, "404")]
    public void FailureMetadata_RetainsHttpAndSocketCausesWithoutRequestContents(
        int? statusCode, string expectedStatus)
    {
        var lines = new List<string>();
        var diagnostics = new ProcessStageDiagnostics(lines.Add);
        var socket = new System.Net.Sockets.SocketException(10055);
        var request = new Phantom.Workspaces.Data.Web.Client.WebDataAccessRequestException(
            "credential-secret https://private.example/entities/private-id",
            statusCode is { } status ? (System.Net.HttpStatusCode)status : null, socket);
        diagnostics.Report("worker-transport-composition-shutdown");
        diagnostics.Fail(new AggregateException("private request body", request));
        var failure = Assert.Single(lines, line => line.Contains("failed worker-transport-composition-shutdown"));
        Assert.Contains("http-status " + expectedStatus, failure);
        Assert.Contains("socket-code 10055", failure);
        Assert.Contains("cause-0 type AggregateException", failure);
        Assert.Contains("cause-1 type WebDataAccessRequestException", failure);
        Assert.Contains("cause-2 type SocketException", failure);
        Assert.DoesNotContain("credential-secret", failure);
        Assert.DoesNotContain("private.example", failure);
        Assert.DoesNotContain("private-id", failure);
        Assert.DoesNotContain("private request body", failure);
    }

    [Fact]
    public void FailureMetadata_BoundsCausesAndRetainsOriginalFailure()
    {
        var lines = new List<string>();
        var diagnostics = new ProcessStageDiagnostics(lines.Add);
        var error = new AggregateException(
            Enumerable.Range(0, 100).Select(_ => new IOException("private path")));
        diagnostics.Report("worker-transport-composition-shutdown");
        diagnostics.Fail(error);
        diagnostics.Complete();
        var failure = Assert.Single(lines, line => line.Contains("failed worker-transport-composition-shutdown"));
        Assert.Contains("cause-7 type IOException", failure);
        Assert.DoesNotContain("cause-8", failure);
        Assert.DoesNotContain("private path", failure);
        Assert.DoesNotContain(lines, line => line.Contains("completed worker-transport-composition-shutdown"));
        var operation = new List<string>();
        new ProcessStageDiagnostics(operation.Add).CaptureFailure(error, diagnostics);
        Assert.Empty(operation);
    }

    [Theory]
    [InlineData("caller", false)]
    [InlineData("worker", false)]
    [InlineData("caller", true)]
    [InlineData("worker", true)]
    public async Task NestedOwnershipGuards_ClassifyCleanupExceptionsWithoutReplacingOperationalFailure(
        string role, bool operationFails)
    {
        var clock = new FakeTimeProvider();
        var operations = new List<string>();
        var cleanups = new List<string>();
        var diagnostics = new ProcessStageDiagnostics(operations.Add, clock);
        var cleanup = new ProcessStageDiagnostics(cleanups.Add, clock);
        var operationalError = new InvalidOperationException("operational failure");
        var innerCleanupError = new IOException("inner cleanup failure");
        var outerCleanupError = new IOException("outer cleanup failure");
        async Task RunNestedAsync()
        {
            await using var outer = new DiagnosticAsyncLifetime(
                new ThrowingDisposable(clock, outerCleanupError), cleanup, role + "-outer-shutdown");
            try
            {
                await using var inner = new DiagnosticAsyncLifetime(
                    new ThrowingDisposable(clock, innerCleanupError), cleanup, role + "-inner-shutdown");
                try
                {
                    diagnostics.Report(role + "-initialization");
                    clock.Advance(TimeSpan.FromMilliseconds(17));
                    if (operationFails)
                        throw operationalError;
                    diagnostics.Complete();
                }
                catch (Exception error)
                {
                    diagnostics.CaptureFailure(error, cleanup);
                    throw;
                }
            }
            catch (Exception error)
            {
                diagnostics.CaptureFailure(error, cleanup);
                throw;
            }
        }
        var error = await Assert.ThrowsAsync<IOException>(() => RunNestedAsync());
        Assert.Same(outerCleanupError, error);
        diagnostics.CaptureFailure(error, cleanup);
        if (operationFails)
        {
            Assert.Single(operations, line => line.Contains($"failed {role}-initialization elapsed-ms 17"));
            Assert.DoesNotContain(operations, line => line.Contains("completed " + role + "-initialization"));
        }
        else
        {
            Assert.False(diagnostics.HasFailure);
            Assert.DoesNotContain(operations, line => line.Contains(" failed "));
            Assert.Single(operations, line => line.Contains($"completed {role}-initialization elapsed-ms 17"));
        }
        Assert.Contains(cleanups, line => line.Contains($"failed {role}-inner-shutdown elapsed-ms 5000"));
        Assert.DoesNotContain(operations, line => line.Contains("failed none"));
    }

    [Fact]
    public void EarlierCleanupFailure_DoesNotMisclassifyADifferentOperationalException()
    {
        var operations = new List<string>();
        var diagnostics = new ProcessStageDiagnostics(operations.Add);
        var cleanup = new ProcessStageDiagnostics(_ => { });
        cleanup.Fail(new IOException());
        diagnostics.Report("caller-profile-validation");
        diagnostics.CaptureFailure(new InvalidOperationException(), cleanup);
        Assert.Contains(operations, line => line.Contains("failed caller-profile-validation"));
    }

    private sealed class ThrowingDisposable(FakeTimeProvider clock, Exception error) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            return ValueTask.FromException(error);
        }
    }

    private sealed class ClockAdvancingDisposable(FakeTimeProvider clock) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            return ValueTask.CompletedTask;
        }
    }

        [Theory]
        [InlineData("caller-gui-initialization")]
        [InlineData("caller-persisted-session-query")]
        public async Task ResultValidationFailure_IsLatchedInsideLifetimeBeforeGuiTaskPropagation(string stage)
        {
            var clock = new FakeTimeProvider();
            var lines = new List<string>();
            var cleanupLines = new List<string>();
            var diagnostics = new ProcessStageDiagnostics(lines.Add, clock);
            var cleanup = new ProcessStageDiagnostics(cleanupLines.Add, clock);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task RunGuiAsync()
            {
                await using var lifetime = new DiagnosticAsyncLifetime(
                    new ClockAdvancingDisposable(clock), cleanup, "caller-window-shutdown");
                try
                {
                    var result = await diagnostics.RunAsync(stage, () =>
                    {
                        clock.Advance(TimeSpan.FromMilliseconds(17));
                        return Task.FromResult(Array.Empty<string>());
                    });
                    if (stage == "caller-gui-initialization")
                    {
                        if (result.Contains("fixture-profile") != true)
                            throw new InvalidOperationException("Profile mismatch.");
                    }
                    else
                        _ = result.Single();
                }
                catch (Exception error)
                {
                    diagnostics.Fail(error);
                    throw;
                }
            }

            try { await RunGuiAsync(); }
            catch (Exception error) { finished.SetException(error); }
            await Assert.ThrowsAsync<InvalidOperationException>(() => finished.Task);
            diagnostics.Fail(new InvalidOperationException());
            Assert.Single(lines, line => line.Contains($"failed {stage} elapsed-ms 17"));
            Assert.DoesNotContain(lines, line => line.Contains("completed " + stage));
            Assert.DoesNotContain(lines, line => line.Contains("caller-gui-finish"));
            Assert.Contains(cleanupLines, line => line.Contains("completed caller-window-shutdown elapsed-ms 5000"));
        }
}
