using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Phantom.Workspaces.Data;
using Phantom.Workspaces.Data.Offline;
using Phantom.Workspaces.Data.Web.Server;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.ProcessAcceptance;
using Phantom.Workspaces.Transport;
using Phantom.Workspaces.Transport.Http;
using Phantom.Workspaces.Transport.ReverseHttp;
using Phantom.Workspaces.Web.Server;
using Phantom.Workspaces.Configuration;
using Phantom.Workspaces.Services.Logging;

namespace Phantom.Workspaces.Tests;

public sealed partial class ProcessIsolatedSplitAcceptanceTests
{
    private static readonly EntityId User = new("10101010-1010-4010-8010-000000001611");
    private static readonly EntityId Caller = new("10101010-1010-4010-8010-000000001612");
    private static readonly EntityId Worker = new("10101010-1010-4010-8010-000000001613");
    private static readonly EntityId Manifest = new("10101010-1010-4010-8010-000000001614");
    private static readonly EntityId Hub = new("10101010-1010-4010-8010-000000001616");
    private const string SessionId = "process-isolated-1611";
    private static readonly ConditionalWeakTable<Exception, Exception> LocalSplitFailures = new();

    [Fact]
    public async Task SplitMode_ExistingPersistedSessionOpenedAcrossProcesses_CompletesRealWorkerTurnWithoutLocalFallback()
        => await RunSplitScenarioAsync(startupFailure: false);

    [Fact]
    public async Task SplitMode_WorkerStartupFails_DisplaysDetailedCauseOnCaller()
        => await RunSplitScenarioAsync(startupFailure: true);

    [Fact]
    public async Task SplitMode_ProductionShortcut_RemoteChildTranscriptAndViewerReleaseCrossAuthenticatedProcesses()
        => await RunSplitScenarioAsync(startupFailure: false, childAttachment: true);

    [Fact]
    public async Task SplitMode_ProductionShortcut_ChildTransportLossShowsRetryAndPreservesOwnerAcrossProcesses()
        => await RunSplitScenarioAsync(startupFailure: false, childAttachment: true, childTransportFailure: true);

    [Fact]
    public async Task SplitMode_StopDuringRealWorkerTurnDrainsCallerWithoutForcedTermination()
        => await RunSplitScenarioAsync(startupFailure: false, stopDuringWorkerTurn: true);

    [Fact]
    public async Task SplitMode_FailureReportKeepsSensitivePrimaryOutOfRunnerException()
    {
        const string marker = "split-test-private-endpoint-marker";
        var primary = new IOException(marker, new InvalidOperationException(marker));
        var cleanup = new ArgumentException(marker);
        var report = await Assert.ThrowsAsync<SplitScenarioReportException>(
            () => RunSplitScenarioAsync(startupFailure: false, failureAfterWorkerReady: primary, injectedCleanup: cleanup));
        Assert.Null(report.InnerException);
        Assert.False(report.ToString().Contains(marker, StringComparison.Ordinal));
        Assert.Contains("route-verification", report.Message);
        Assert.Contains("Primary operation: IOException", report.Message);
        Assert.Contains("Resource cleanup: ArgumentException", report.Message);
        Assert.Contains("Sanitized artifacts:", report.Message);
        var artifact = report.Message.Split("Sanitized artifacts: ", 2, StringSplitOptions.None)[1];
        var logs = Directory.GetFiles(artifact, "*.log", SearchOption.AllDirectories);
        Assert.NotEmpty(logs);
        Assert.All(logs, log => Assert.False(File.ReadAllText(log).Contains(marker, StringComparison.Ordinal)));
        var artifactReport = File.ReadAllText(Path.Combine(artifact, "scenario-failure.log"));
        Assert.Contains("Primary operation: IOException", artifactReport);
        Assert.Contains("Resource cleanup: ArgumentException", artifactReport);
        Assert.True(LocalSplitFailures.TryGetValue(report, out var exact));
        var aggregate = Assert.IsType<AggregateException>(exact);
        Assert.Same(primary, aggregate.InnerExceptions[0]);
        Assert.Contains(aggregate.InnerExceptions, error => ReferenceEquals(error, cleanup));
    }

    private static async Task RunSplitScenarioAsync(
        bool startupFailure, bool childAttachment = false, bool childTransportFailure = false,
        string? cancellationStage = null, bool stopDuringWorkerTurn = false, Exception? failureAfterWorkerReady = null,
        Exception? injectedCleanup = null)
    {
        SplitScenarioPhase? phase = null;
        string? diagnosticPhase = null;
        CancellationToken EnterPhase(string name, bool cleanup = false)
        {
            phase?.Dispose();
            phase = new SplitScenarioPhase(name, TimeSpan.FromSeconds(cleanup ? 30 : 90),
                cleanup ? default : TestContext.Current.CancellationToken);
            diagnosticPhase = name;
            return phase.Token;
        }
        var ct = EnterPhase("preparation");
        // Git's indexed entity paths must not inherit the deep test binary output path.
        var directory = MainTestStorage.GitPath("split-fixture");
        Directory.CreateDirectory(directory);
        var hubLogs = Path.Combine(directory, "hub-logs");
        var callerLogs = Path.Combine(directory, "caller-logs");
        var workerLogs = Path.Combine(directory, "worker-logs");
        using var publicationDiagnostics = new OwnedSnapshotPublicationDiagnostics(Path.Combine(directory, "entities"));
        var roles = new List<RoleProcess>();
        var resources = new SplitScenarioResources();
        Exception? primaryFailure = null;
        using var hubLoggerFactory = LoggingBootstrap.CreateLoggerFactory(
            new LogDirectoryProvider(new WorkspacesConfiguration { LogDirectory = hubLogs }, null));
        var pipelineLogger = hubLoggerFactory.CreateLogger("SplitRepositoryProgress");
        using var repositoryListener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == RepositoryStartupDiagnostics.SourceName,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStarted = activity => pipelineLogger.LogInformation(
                "Repository progress; trace {Trace}; stage {Stage}; outcome started.",
                activity.TraceId, activity.OperationName),
            ActivityStopped = activity => pipelineLogger.LogInformation(
                "Repository progress; trace {Trace}; stage {Stage}; outcome completed; elapsed-ms {Elapsed}.",
                activity.TraceId, activity.OperationName, activity.Duration.TotalMilliseconds),
        };
        System.Diagnostics.ActivitySource.AddActivityListener(repositoryListener);
        var sensitiveValues = new List<string>
        {
            ProcessAcceptanceCredentials.Token, Environment.UserName, Environment.MachineName,
            SessionId, "fixture-prompt", "worker-response", directory,
            User.ToString(), Caller.ToString(), Worker.ToString(), Manifest.ToString(), Hub.ToString(),
        };
        try
        {
            var seed = CreateSeed();
            var seedPath = Path.Combine(directory, "seed.json");
            await File.WriteAllTextAsync(seedPath, JsonSerializer.Serialize(seed), ct);
            var preparation = resources.Add(new RoleProcess(
                "prepare", Path.Combine(directory, "entities"), seedPath));
            roles.Add(preparation);
            var protocol = new SplitScenarioProtocol(TimeProvider.System, TestContext.Current.CancellationToken,
                phaseChanged: name =>
                {
                    diagnosticPhase = name;
                    TestContext.Current.TestOutputHelper?.WriteLine(
                        $"Split protocol phase {name} started at {DateTimeOffset.UtcNow:O}.");
                });
            var preparedSession = await protocol.PrepareAsync(preparation);
            Assert.Equal(Caller, preparedSession.UserComputerProfileEntityId);
            var sessionEntityId = new EntityId(seed[^1].GetProperty("entity-id").GetString()!);
            var data = new MergeProcessingDataAccessLayer(
                new GitDataAccessLayer(Path.Combine(directory, "entities")));
            ct = EnterPhase("hub-startup");
            var status = new ReverseConnectionStatusRegistry();
            var reverse = resources.Add(new ReverseHttpServerTransportFactory(status,
                requireAuthenticatedRelays: true, hubProfileEntityId: Hub,
                loggerFactory: hubLoggerFactory));
            var registry = new TransportRegistry();
            registry.Register(reverse);
            var server = resources.Add(new HttpServerTransportFactory(registry));
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(new ForwardingLoggerProvider(hubLoggerFactory));
            builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
            builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
            builder.WebHost.UseUrls($"http://127.0.0.1:{FreePort()}");
            builder.Services.AddSingleton<IDataAccessLayer>(data);
            var app = resources.Add(builder.Build());
            app.UseWebSockets();
            app.Use(async (context, next) =>
            {
                if (!string.Equals(context.Request.Headers["X-Tunnel-Authorization"],
                    "tunnel " + ProcessAcceptanceCredentials.Token, StringComparison.Ordinal))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                using var publicationOperation = context.Request.Path == "/data/update"
                    ? publicationDiagnostics.EnterOperation(context.TraceIdentifier) : null;
                var requestDiagnostics = new ProcessStageDiagnostics(line => pipelineLogger.LogInformation(
                    "Request progress; trace {Trace}; {StageRecord}",
                    System.Diagnostics.Activity.Current?.TraceId.ToString() ?? "none", line));
                await requestDiagnostics.RunAsync(context.Request.Path.Value switch
                {
                    "/data/update" => "data-update",
                    "/data/query" => "data-query",
                    "/data/get" => "data-get",
                    _ => "other",
                }, () => next(context));
                requestDiagnostics.Complete();
            });
            app.MapWebDataAccessEndpoints();
            server.Map(app);
            app.MapTransportReverseEndpoints(reverse, status);
            await app.StartAsync(ct);
            var url = app.Urls.Single();
            using var unauthorized = new HttpClient();
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await unauthorized.PostAsync(url + "/data/query", new StringContent("{}"), ct)).StatusCode);
            using var unauthenticatedSocket = new ClientWebSocket();
            var websocketError = await Assert.ThrowsAsync<WebSocketException>(() =>
                unauthenticatedSocket.ConnectAsync(
                    new Uri(url.Replace("http:", "ws:", StringComparison.Ordinal) + "/transport/connect"), ct));
            Assert.Contains("401", websocketError.Message, StringComparison.Ordinal);

            var callerUrl = $"http://127.0.0.1:{FreePort()}";
            sensitiveValues.Add(url);
            sensitiveValues.Add(callerUrl);
            ct = EnterPhase("role-startup");
            var caller = resources.Add(StartRole(childAttachment ? "caller-child"
                    : startupFailure ? "caller-failure" : "caller",
                url, User, Caller, callerUrl, Worker,
                Path.Combine(directory, "entities"), callerLogs, preparedSession!.ComputerEntityId));
            roles.Add(caller);
            Assert.Equal("READY caller", await caller.NextLineAsync(ct, "READY caller"));
            ct = EnterPhase("worker-startup");
            var worker = resources.Add(StartRole(stopDuringWorkerTurn ? "worker-stop" : childAttachment ? "worker-child"
                    : startupFailure ? "worker-failure" : "worker",
                url, User, Worker, callerUrl, Worker,
                Path.Combine(directory, "entities"), workerLogs, Worker));
            roles.Add(worker);
            Assert.Equal("READY worker", await worker.NextLineAsync(ct, "READY worker"));
            Assert.True(reverse.IsRegistered(Worker.ToString()));
            ct = EnterPhase("route-verification");
            if (failureAfterWorkerReady is not null)
            {
                if (injectedCleanup is not null) resources.Add(new CallbackOwner(() => ValueTask.FromException(injectedCleanup)));
                sensitiveValues.Add(failureAfterWorkerReady.Message);
                pipelineLogger.LogWarning("Injected split failure marker: {Marker}", failureAfterWorkerReady.Message);
                throw failureAfterWorkerReady;
            }
            var store = new DataAccessReachabilityRouteStore(data);
            var routes = await store.GetRoutesAsync(Worker, ct);
            Assert.Equal(2, routes.Count);
            var route = Assert.Single(routes, item => item.Descriptor.GetProperty("hub-urls")[0]
                .GetString()?.TrimEnd('/') == url.TrimEnd('/'));
            Assert.True(string.Equals(url.TrimEnd('/'),
                route.Descriptor.GetProperty("hub-urls")[0].GetString()?.TrimEnd('/'), StringComparison.Ordinal),
                "The persisted route must match the authenticated hub endpoint.");
            Assert.DoesNotContain(ProcessAcceptanceCredentials.Token, route.Descriptor.GetRawText(), StringComparison.Ordinal);
            var before = route.ExpiresAt;

            // Advance the worker's lease timer; the production renewal loop must update Git.
            await worker.SendAsync("RENEW", ct);
            Assert.Equal("RENEWED", await worker.NextLineAsync(ct, "RENEWED"));
            route = Assert.Single(await store.GetRoutesAsync(Worker, ct),
                item => item.Descriptor.GetProperty("hub-urls")[0].GetString()?.TrimEnd('/') == url.TrimEnd('/'));
            Assert.True(route.ExpiresAt > before);
            Assert.True(reverse.IsRegistered(Worker.ToString()));

            ct = EnterPhase("gui-startup");
            await caller.SendAsync("DROP", ct);
            Assert.Equal("DROPPED live", await caller.NextLineAsync(ct, "DROPPED live"));
            Assert.Equal("READY gui", await caller.NextLineAsync(ct, "READY gui"));
            if (cancellationStage is not null)
            {
                await protocol.RunOperationAsync(async token =>
                {
                    await caller.SendAsync("RUN-CANCEL-" + cancellationStage, token);
                    // The marker is emitted only after authenticated transport or GUI disposal enters its gate.
                    string line;
                    do { line = await caller.NextLineAsync(token); }
                    while (line.StartsWith("TAB ", StringComparison.Ordinal));
                    Assert.Equal("CANCEL pending " + cancellationStage, line);
                    await caller.SendAsync("CANCEL", token);
                    Assert.Equal("CANCELLED " + cancellationStage, await caller.NextLineAsync(token));
                    Assert.Equal("CLEANUP dispatcher-continuation", await caller.NextLineAsync(token));
                });
                await Assert.ThrowsAsync<InvalidOperationException>(() => protocol.CallerExitAsync(caller));
                Assert.Contains("OperationCanceledException", caller.CapturedError, StringComparison.Ordinal);
                Assert.True(reverse.IsRegistered(Worker.ToString()));
                await protocol.StopWorkerAsync(worker);
                await protocol.WorkerExitAsync(worker);
                Assert.False(reverse.IsRegistered(Worker.ToString()));
                await app.StopAsync(TestContext.Current.CancellationToken);
                goto CompleteResources;
            }
            await protocol.RunOperationAsync(async operationToken =>
            {
            ct = operationToken;
            await caller.SendAsync("RUN", ct);
            Assert.Equal("TAB Loading", await caller.NextLineAsync(ct, "TAB Loading"));
            if (!childAttachment)
                Assert.Equal("TAB Failed transport-choice", await caller.NextLineAsync(ct, "TAB Failed transport-choice"));
            Assert.Equal("TAB Ready remote", await caller.NextLineAsync(ct, "TAB Ready remote"));
            if (stopDuringWorkerTurn)
            {
                await worker.SendAsync("VERIFY", ct);
                Assert.Equal("TURN worker", await worker.NextLineAsync(ct, "real worker request"));
                await caller.RequestStopAsync(ct);
                Assert.Equal("STOP accepted", await caller.NextLineAsync(ct, "active caller STOP"));
                return;
            }
            if (childAttachment)
            {
                await worker.SendAsync("PREPARE-CHILD", ct);
                var childReady = await worker.NextLineAsync(ct);
                Assert.StartsWith("CHILD ready ", childReady, StringComparison.Ordinal);
                var childSessionId = childReady["CHILD ready ".Length..];
                Assert.NotEqual(SessionId, childSessionId);
                Assert.NotEqual("fixture-child", childSessionId);
                Assert.True(Guid.TryParse(childSessionId, out _));
                await caller.SendAsync(childTransportFailure ? "OPEN-CHILD-FAILURE" : "OPEN-CHILD", ct);
                if (childTransportFailure)
                {
                    Assert.Equal($"CHILD failed {childSessionId} retryable no-slot no-parent-transcript",
                        await caller.NextLineAsync(ct, "caller result"));
                    await worker.SendAsync("VERIFY-CHILD " + childSessionId, ct);
                    Assert.Equal($"CHILD owner {childSessionId} unchanged", await worker.NextLineAsync(ct));
                    await caller.SendAsync("RETRY-CHILD", ct);
                }
                Assert.Equal($"CHILD rendered {childSessionId} viewer-1", await caller.NextLineAsync(ct));
                Assert.Equal($"CHILD reopened {childSessionId} viewer-1", await caller.NextLineAsync(ct));
                Assert.Equal("CHILD parent-alive", await caller.NextLineAsync(ct));
            }
            await protocol.ExpectResultAsync(caller, startupFailure
                    ? "RESULT caller-ui startup-type-message-stack-inner"
                    : "RESULT persisted worker-response",
                ct);
            });
            await protocol.CallerExitAsync(caller);
            Assert.DoesNotContain(ProcessAcceptanceCredentials.Token, caller.CapturedError, StringComparison.Ordinal);
            Assert.True(reverse.IsRegistered(Worker.ToString()));
            ct = EnterPhase("worker-verification");
            if (!startupFailure)
            {
                await worker.SendAsync("VERIFY", ct);
                Assert.Equal("TURN worker", await worker.NextLineAsync(ct));
            }
            Assert.DoesNotContain(ProcessAcceptanceCredentials.Token, worker.CapturedOutput, StringComparison.Ordinal);
            Assert.DoesNotContain(ProcessAcceptanceCredentials.Token, caller.CapturedOutput, StringComparison.Ordinal);
            await protocol.StopWorkerAsync(worker);
            await protocol.WorkerExitAsync(worker);
            Assert.False(reverse.IsRegistered(Worker.ToString()));
            Assert.DoesNotContain(ProcessAcceptanceCredentials.Token, worker.CapturedError, StringComparison.Ordinal);
            ct = EnterPhase("hub-stop", cleanup: true);
            await app.StopAsync(ct);

            // Git persists the published session and profile independently of either application process.
            ct = EnterPhase("persistence-verification");
            var reopened = new GitDataAccessLayer(Path.Combine(directory, "entities"));
            var persisted = await reopened.GetAsync(new GetRequest
            {
                Entities = [new GetEntityRequest { EntityId = sessionEntityId }],
                Timestamps = [null],
            }, ct);
            Assert.Contains(persisted.Batches.SelectMany(batch => batch.Entities),
                entity => entity.EntityId == sessionEntityId);

            var callerFile = ReadProcessLog(callerLogs);
            var hubFile = ReadProcessLog(hubLogs);
            var workerFile = ReadProcessLog(workerLogs);
            var choices = Regex.Matches(callerFile,
                @"Session loading; attempt ([0-9a-f]{32}); stage transport-choice; [^\r\n]*outcome started\.");
            Assert.Equal(childAttachment ? 1 : 2, choices.Count);
            foreach (Match choice in choices)
            {
                var attempt = choice.Groups[1].Value;
                var loadingRecords = Regex.Matches(
                    callerFile,
                    $@"Session loading; attempt {attempt}; [^\r\n]*");
                Assert.NotEmpty(loadingRecords);
                Assert.All(loadingRecords.Cast<Match>(), record => Assert.EndsWith(
                    $"session-entity-id {sessionEntityId}; agent-session-id {SessionId}; owner-profile-entity-id {Worker}.",
                    record.Value,
                    StringComparison.Ordinal));
            }
            var retryAttempt = choices[^1].Groups[1].Value;
            if (!childAttachment)
            {
                var failedAttempt = choices[0].Groups[1].Value;
                Assert.NotEqual(failedAttempt, retryAttempt);
                AssertOrdered(callerFile,
                    $"Session loading; attempt {failedAttempt}; stage service-initialization;",
                    $"Session loading; attempt {failedAttempt}; stage transport-choice;",
                    $"Session loading; attempt {failedAttempt}; stage transport-choice; elapsed-ms");
                Assert.Matches(
                    $@"Session loading; attempt {failedAttempt}; stage transport-choice; elapsed-ms [^\r\n]*; reason stage-timeout\.",
                    callerFile);
            }
            AssertOrdered(callerFile,
                $"Session loading; attempt {retryAttempt}; stage service-initialization;",
                $"Session loading; attempt {retryAttempt}; stage transport-choice;",
                $"Remote profile transport; attempt {retryAttempt}; stage transport-choice; route persisted; outcome selected.",
                $"Session loading; attempt {retryAttempt}; stage ready-publication;",
                $"Session loading; attempt {retryAttempt}; stage ready-publication; outcome ready.");
            Assert.Contains($"Reverse relay; attempt {retryAttempt}; stage relay-acceptance; outcome attached.", hubFile);
            Assert.Contains($"Reverse worker; attempt {retryAttempt}; stage worker-channel-open; outcome received.", workerFile);
            Assert.Contains($"Reverse worker; attempt {retryAttempt}; stage worker-listener; outcome accepted.", workerFile);
            if (startupFailure)
            {
                Assert.Contains("Remote Copilot worker startup failed;", workerFile);
                Assert.Contains("System.InvalidOperationException: Synthetic worker CLI start failed.", workerFile);
                Assert.Contains("System.IO.IOException: Synthetic worker inner cause.", workerFile);
                Assert.Contains("FailingFixtureCopilotClient.StartAsync", workerFile);
                var sdkAttempt = Regex.Match(callerFile,
                    @"Remote Copilot lifecycle ([0-9a-f]{32}) caller open-start");
                Assert.True(sdkAttempt.Success, "Caller did not start a split SDK session.");
                Assert.Contains($"Remote Copilot lifecycle {sdkAttempt.Groups[1].Value} worker request-received", workerFile);
                Assert.Contains($"Remote Copilot lifecycle {sdkAttempt.Groups[1].Value} worker cli-start-failed", workerFile);
                Assert.DoesNotContain("stage worker-turn; outcome request-verified.", workerFile);
            }
            else
            {
                Assert.Contains("Worker turn; stage worker-turn; outcome request-verified.", workerFile);
            }
            foreach (var log in new[] { callerFile, hubFile, workerFile })
            {
                Assert.DoesNotContain(ProcessAcceptanceCredentials.Token, log, StringComparison.Ordinal);
                Assert.DoesNotContain(url, log, StringComparison.Ordinal);
                Assert.DoesNotContain(callerUrl, log, StringComparison.Ordinal);
                Assert.DoesNotContain("fixture-prompt", log, StringComparison.Ordinal);
                Assert.DoesNotContain("worker-response", log, StringComparison.Ordinal);
            }
            foreach (var role in roles)
                TestContext.Current.TestOutputHelper?.WriteLine(ProcessStageDiagnostics.Sanitize(
                    role.DiagnosticOutput, sensitiveValues.ToArray()));
        }
        catch (Exception error)
        {
            primaryFailure = error;
        }
        finally
        {
            phase?.Dispose();
        }
    CompleteResources:
        try
        {
            await resources.CompleteAsync(primaryFailure);
            if (cancellationStage is not null)
                Assert.All(roles, role => Assert.True(role.PipesClosed && role.ProcessExited));
        }
        catch (Exception error)
        {
            var repository = new DirectoryInfo(AppContext.BaseDirectory);
            while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "Phantom.Workspaces.slnx")))
                repository = repository.Parent;
            var artifacts = new SplitFailureArtifacts(Path.Combine(
                repository?.FullName ?? AppContext.BaseDirectory, "TestResults", "split-sanitized-v1"));
            var artifactDirectory = artifacts.AllocatePath();
            Exception linked = error;
            var published = false;
            var secrets = sensitiveValues.ToArray();
            var headline = $"Split scenario failed in {ProcessStageDiagnostics.Sanitize(diagnosticPhase ?? "unknown", secrets)}.";
            var causes = new List<string>();
            if (primaryFailure is not null) AddCause("Primary operation", primaryFailure);
            if (!ReferenceEquals(error, primaryFailure))
            {
                var cleanup = error is AggregateException aggregate
                    ? aggregate.InnerExceptions.Skip(primaryFailure is null ? 0 : 1)
                    : [error];
                foreach (var item in cleanup.Take(4)) AddCause("Resource cleanup", item);
            }
            try
            {
                OwnedSnapshotPublicationDiagnostics.RetainMetadata(error, () =>
                {
                    repositoryListener.Dispose();
                    hubLoggerFactory.Dispose();
                    publicationDiagnostics.Dispose();
                    (string Name, string Text)[] metadata =
                    [
                        ("scenario-failure.log", headline + "\n" + string.Join("\n", causes)),
                        ("snapshot-publication.log", string.Join("\n", publicationDiagnostics.Records)),
                        .. roles.Select(role => (role.Role + "-protocol.log", role.DiagnosticOutput)),
                    ];
                    artifacts.Publish(artifactDirectory,
                        staging => ProcessStageDiagnostics.RetainEvidence(directory, staging, metadata, sensitiveValues.ToArray()));
                    published = true;
                });
            }
            catch (Exception retentionFailure)
            {
                linked = retentionFailure;
                if (retentionFailure is AggregateException { InnerExceptions.Count: 2 } combined &&
                    ReferenceEquals(combined.InnerExceptions[0], error))
                    retentionFailure = combined.InnerExceptions[1];
                published = retentionFailure is PublishedSplitArtifactPruneException prune &&
                    prune.PublishedPath == artifactDirectory;
                AddCause("Artifact retention", retentionFailure);
            }
            var report = new SplitScenarioReportException(
                headline + "\n" + string.Join("\n", causes) + "\n"
                + (published ? "Sanitized artifacts: " : "Artifact publication failed; intended path: ")
                + artifactDirectory);
            LocalSplitFailures.Add(report, linked);
            throw report;

            void AddCause(string role, Exception cause)
            {
                var metadata = ProcessStageDiagnostics.Sanitize(ProcessStageDiagnostics.DescribeFailureMetadata(cause), secrets);
                var reason = cause switch
                {
                    SplitProtocolOverflowException overflow => overflow.Message,
                    OperationCanceledException => "cancelled",
                    TimeoutException => "deadline expired",
                    _ => cause.GetType().Name,
                };
                causes.Add($"{role}: {reason}; {metadata[..Math.Min(metadata.Length, 1500)]}");
            }
        }
    }

    private sealed class SplitScenarioReportException(string message) : Exception(message);

    private static string ReadProcessLog(string directory)
    {
        var path = Assert.Single(Directory.GetFiles(directory, "phantom-workspaces-*.log"));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void AssertOrdered(string log, params string[] stages)
    {
        var offset = 0;
        foreach (var stage in stages)
        {
            var found = log.IndexOf(stage, offset, StringComparison.Ordinal);
            Assert.True(found >= 0, $"Missing or out-of-order diagnostic stage: {stage}");
            offset = found + stage.Length;
        }
    }

    private static JsonElement[] CreateSeed()
    {
        static JsonElement Parse(string text) => JsonDocument.Parse(text).RootElement.Clone();
        var now = DateTimeOffset.UtcNow;
        var session = AgentSessionEntityFactory.CreateEntityData(new CreateAgentSessionEntityDataRequest
        {
            AgentDefinitionEntityId = Manifest,
            AgentDisplayName = "Static worker",
            AgentSessionId = SessionId,
            AgentSessionNames = [new EntityName("tests", "sessions", SessionId)],
            CurrentTime = now,
            ComputerName = "worker",
            HostProfileEntityId = Worker,
            ParameterValues = new Dictionary<string, string>(),
        });
        var documents = new[]
        {
            Parse($$"""
                {"entity-id":"{{User}}","entity-types":["entity","user"],"names":[["users","username",{{JsonSerializer.Serialize(Environment.UserName)}}]]
                }
                """),
            Parse($$"""
                {"entity-id":"{{Caller}}","entity-types":["entity","user-computer-profile"],
                 "names":[["computer-user-profiles","users","username",{{JsonSerializer.Serialize(Environment.UserName)}},"computers","hostname","fixture-caller"]],
                 "user-reference":["users","username",{{JsonSerializer.Serialize(Environment.UserName)}}],
                 "computer-reference":["computers","hostname",{{JsonSerializer.Serialize(Environment.MachineName)}}]
                }
                """),
            Parse($$"""
                {"entity-id":"{{Worker}}","entity-types":["entity","user-computer-profile"],"names":[["profiles","worker"]],"user-reference":["users","username",{{JsonSerializer.Serialize(Environment.UserName)}}]
                }
                """),
            Parse($$"""
                {"entity-id":"{{Hub}}","entity-types":["entity","user-computer-profile"],"names":[["profiles","hub"]],"user-reference":["users","username",{{JsonSerializer.Serialize(Environment.UserName)}}]
                }
                """),
            Parse($$"""
                {"entity-id":"{{Manifest}}","entity-types":["entity","agent-manifest"],"names":[["tests","manifests","static"]],
                 "display-name":{"default":"Static worker"},"manifest":{"name":"static-worker","displayName":"Static worker",
                 "template":{"kind":"prompt","name":"static-worker","model":{"id":"echo","provider":"echo","apiType":"Echo"},
                 "instructions":"Respond deterministically.","tools":[]
                 }
                 }
                }
                """),
            session,
        };
        return documents;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static RoleProcess StartRole(
        string role, string url, EntityId user, EntityId profile, string callerUrl, EntityId worker,
        string repositoryPath, string logDirectory, EntityId computer)
        => new(role, url, user.ToString(), profile.ToString(), SessionId, callerUrl, worker.ToString(),
            repositoryPath, logDirectory, computer.ToString());

    private sealed class RoleProcess : IAsyncDisposable
    {
        private readonly Process process;
        private readonly IDisposable storageUse;
        private readonly DiagnosticTail output = new();
        private readonly DiagnosticTail errors = new();
        private readonly Task drainError;
        private readonly Task drainOutput;
        private int observedOutputFailure;
        private SplitProtocolOverflowException? outputOverflow;
        internal const int ProtocolRecordLimit = 64 * 1024;
        internal const int PendingProtocolLimit = 32;
        private readonly System.Threading.Channels.Channel<string> protocolOutput =
            System.Threading.Channels.Channel.CreateBounded<string>(
                new System.Threading.Channels.BoundedChannelOptions(PendingProtocolLimit)
                { SingleWriter = true, FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait });
        private readonly CancellationTokenSource drainCancellation = new();
        private readonly TimeProvider clock;
        private readonly RoleProcessHooks? hooks;
        internal TaskCompletionSource CleanupEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DrainEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool WasTerminated { get; private set; }
        internal bool PipesClosed { get; private set; }
        internal bool ProcessExited { get; private set; }
        private string waiting = "none";
        private string lastCommand = "none";
        private long waitStarted;
        private bool exitObserved;
        internal string Role { get; }
        internal string DiagnosticOutput
        {
            get
            {
                    var errors = this.errors.Snapshot();
                    var lastStage = errors.LastOrDefault(line => line.StartsWith("STAGE ", StringComparison.Ordinal));
                    var fields = lastStage?.Split(' ');
                    var activeStage = fields is { Length: >= 4 } && fields[2] == "started"
                        && DateTimeOffset.TryParse(fields[1], out var start)
                        ? $"{fields[3]}; active elapsed-ms {(DateTimeOffset.UtcNow - start).TotalMilliseconds:F0}"
                        : "none";
                    return $"Role {this.Role}; awaiting {this.waiting}; last completed protocol marker "
                        + $"{this.output.Snapshot().LastOrDefault() ?? "none"}\n"
                        + $"Active child stage {activeStage}\n"
                        + $"Active repository startup stage {ProcessStageDiagnostics.DescribeActiveStartup(errors, DateTimeOffset.UtcNow)}\n"
                        + $"Last sent command {this.lastCommand}; wait elapsed-ms "
                        + $"{(this.waiting == "none" ? 0 : Stopwatch.GetElapsedTime(this.waitStarted).TotalMilliseconds):F0}\n"
                        + string.Join("\n", errors);
            }
        }
        internal string CapturedOutput => string.Join("\n", this.output.Snapshot());
        internal string CapturedError { get; private set; } = "";

        internal RoleProcess(string role, params string[] args)
            : this(TimeProvider.System, role, args)
        {
        }

        internal RoleProcess(TimeProvider clock, string role, params string[] args)
            : this(clock, null, role, args)
        {
        }

        internal RoleProcess(TimeProvider clock, RoleProcessHooks? hooks, string role, params string[] args)
        {
            this.clock = clock;
            this.hooks = hooks;
            this.Role = role;
            var info = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add(typeof(ProcessAcceptanceCredentials).Assembly.Location);
            info.ArgumentList.Add(role);
            foreach (var arg in args)
                info.ArgumentList.Add(arg);
            var storage = Phantom.Workspaces.Testing.TempDirectory.ForTest("role-" + role);
            var owner = Phantom.Workspaces.Testing.Storage.TestStorageBroker.GetOwnedScope(storage.Path);
            owner.ConfigureChildProcess(info);
            this.storageUse = owner.AcquireUse("Split role exit and both protocol pipe drains");
            try
            {
                this.process = Process.Start(info) ?? throw new InvalidOperationException("Child process did not start.");
            }
            catch
            {
                this.storageUse.Dispose();
                throw;
            }
            this.drainError = this.DrainErrorAsync();
            this.drainOutput = this.DrainOutputAsync();
        }

        private async Task DrainOutputAsync()
        {
            Exception? failure = null;
            try
            {
                var chunk = new char[4096];
                var line = new char[ProtocolRecordLimit];
                var length = 0;
                while (true)
                {
                    if (this.hooks?.BeforeOutputRead is { } beforeRead)
                        await beforeRead(this.drainCancellation.Token);
                    var count = await this.process.StandardOutput.ReadAsync(chunk.AsMemory(), this.drainCancellation.Token);
                    if (count == 0) break;
                    for (var i = 0; i < count; i++)
                    {
                        if (chunk[i] == '\n')
                        {
                            Commit();
                            length = 0;
                        }
                        else
                        {
                            if (length == line.Length) throw new SplitProtocolOverflowException(this.Role, "stdout record length");
                            line[length++] = chunk[i];
                        }
                    }
                }
                if (length != 0) Commit();

                void Commit()
                {
                    if (!this.protocolOutput.Writer.TryWrite(new string(line, 0, length > 0 && line[length - 1] == '\r' ? length - 1 : length)))
                        throw new SplitProtocolOverflowException(this.Role, "pending stdout record count");
                }
            }
            catch (Exception error) when (this.drainCancellation.IsCancellationRequested
                && error is OperationCanceledException or ObjectDisposedException or IOException) { }
            catch (Exception error)
            {
                // An async method turns a bare OperationCanceledException into a canceled
                // task, which has no fault to collect during cleanup.
                if (error is OperationCanceledException)
                {
                    failure = new IOException($"Role {this.Role} stdout was cancelled unexpectedly.", error);
                    throw failure;
                }
                failure = error;
                if (error is SplitProtocolOverflowException overflow)
                {
                    // Do not leave a producer blocked on its pipe or wait for a phase
                    // deadline to notice a protocol stream that cannot be consumed.
                    Volatile.Write(ref this.outputOverflow, overflow);
                    this.protocolOutput.Writer.TryComplete(failure);
                    try { if (!this.process.HasExited) this.process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (this.process.HasExited) { }
                    catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                }
                throw;
            }
            finally
            {
                this.protocolOutput.Writer.TryComplete(failure);
            }
        }

        private async Task DrainErrorAsync()
        {
            try
            {
                if (this.hooks?.ReadError is { } readError)
                {
                    while (await readError(this.drainCancellation.Token) is { } line)
                        this.errors.Add(line);
                    return;
                }
                await this.errors.DrainAsync(this.process.StandardError, this.drainCancellation.Token);
            }
            catch (OperationCanceledException) when (this.drainCancellation.IsCancellationRequested) { }
        }

        internal async Task<string> NextLineAsync(CancellationToken ct, string expected = "next stdout protocol line")
        {
            this.waiting = expected;
            this.waitStarted = Stopwatch.GetTimestamp();
            string line;
            try
            {
                if (Volatile.Read(ref this.outputOverflow) is not null) await this.ObserveOutputFailureAsync(ct);
                line = await this.protocolOutput.Reader.ReadAsync(ct);
                if (Volatile.Read(ref this.outputOverflow) is not null) await this.ObserveOutputFailureAsync(ct);
            }
            catch (System.Threading.Channels.ChannelClosedException) when (Volatile.Read(ref this.outputOverflow) is not null)
            {
                await this.ObserveOutputFailureAsync(ct);
                throw;
            }
            catch (System.Threading.Channels.ChannelClosedException error) when (error.InnerException is null)
            {
                await this.drainError.WaitAsync(ct);
                var marker = expected.Split(' ', 2)[0] switch
                {
                    "READY" => "READY",
                    "RENEWED" => "RENEWED",
                    "DROPPED" => "DROPPED",
                    "PREPARED" => "PREPARED",
                    "TAB" => "TAB",
                    "TURN" => "TURN",
                    "STOP" => "STOP",
                    "RESULT" => "RESULT",
                    _ => "protocol"
                };
                throw new InvalidOperationException($"Child exited before the expected {marker} marker.");
            }
            this.output.Add(line);
            this.waiting = "none";
            if (this.hooks?.AfterLine is { } afterLine)
                await afterLine(line, ct);
            return line;
        }

        internal async Task SendAsync(string command, CancellationToken ct)
        {
            this.waiting = "stdin command write";
            this.waitStarted = Stopwatch.GetTimestamp();
            if (this.hooks?.BeforeSend is { } beforeSend)
                await beforeSend(command, ct);
            await this.process.StandardInput.WriteLineAsync(command.AsMemory(), ct);
            await this.process.StandardInput.FlushAsync(ct);
            this.lastCommand = command;
            this.waiting = "none";
        }

        internal async Task<int> WaitForExitAsync(CancellationToken ct)
        {
            this.waiting = "process shutdown";
            this.waitStarted = Stopwatch.GetTimestamp();
            await this.process.WaitForExitAsync(ct);
            await this.ObserveOutputFailureAsync(ct);
            await this.drainError.WaitAsync(ct);
            this.CapturedError = string.Join("\n", this.errors.Snapshot());
            this.exitObserved = true;
            if (this.process.ExitCode != 0)
                throw new InvalidOperationException($"Child exited with code {this.process.ExitCode}.");
            this.waiting = "none";
            return this.process.ExitCode;
        }

        private async Task ObserveOutputFailureAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            try { await this.drainOutput.WaitAsync(ct); }
            catch
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Exchange(ref this.observedOutputFailure, 1);
                throw;
            }
        }

        internal async Task RequestStopAsync(CancellationToken ct)
        {
            try
            {
                if (this.lastCommand != "STOP" && !this.process.HasExited)
                    await this.SendAsync("STOP", ct);
            }
            catch (IOException) when (this.process.HasExited) { }
        }

        internal Task WaitForTerminationAsync(CancellationToken cancellationToken)
            => this.process.WaitForExitAsync(cancellationToken);

        internal async Task WaitForOutputPumpCompletionAsync(CancellationToken ct)
        {
            await this.drainOutput.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            ct.ThrowIfCancellationRequested();
        }

        public async ValueTask DisposeAsync()
        {
            if (this.PipesClosed)
                return;
            var failures = new List<Exception>();
            try
            {
                if (!this.process.HasExited)
                {
                    using var graceful = new CancellationTokenSource(TimeSpan.FromSeconds(10), this.clock);
                    try
                    {
                        await this.SendAsync("STOP", graceful.Token);
                        this.process.StandardInput.Close();
                        this.CleanupEntered.TrySetResult();
                        await this.process.WaitForExitAsync(graceful.Token);
                    }
                    catch (Exception error) when (error is OperationCanceledException or IOException)
                    {
                        this.WasTerminated = !this.process.HasExited;
                        try
                        {
                            if (!this.process.HasExited)
                                this.process.Kill(entireProcessTree: true);
                        }
                        catch (InvalidOperationException) when (this.process.HasExited) { }
                        using var reap = new CancellationTokenSource(TimeSpan.FromSeconds(10), this.clock);
                        await this.process.WaitForExitAsync(reap.Token);
                        failures.Add(error is OperationCanceledException
                            ? new TimeoutException("Role graceful STOP exceeded its owned cleanup deadline.", error)
                            : new IOException("Role graceful STOP failed during owned-process cleanup.", error));
                    }
                }
                using var drain = new SplitScenarioPhase(
                    "stderr-drain", TimeSpan.FromSeconds(5), timeProvider: this.clock);
                this.DrainEntered.TrySetResult();
                await drain.RunAsync(token => this.drainError.WaitAsync(token));
                if (!this.WasTerminated && !this.exitObserved && !this.drainOutput.IsFaulted && this.process.ExitCode != 0)
                    throw new InvalidOperationException($"Role {this.Role} exited with code {this.process.ExitCode} during cleanup.");
            }
            catch (Exception error)
            {
                failures.Add(error);
            }
            finally
            {
                this.ProcessExited = this.process.HasExited;
                this.drainCancellation.Cancel();
                this.process.StandardInput.Dispose();
                this.process.StandardOutput.Dispose();
                this.process.StandardError.Dispose();
                using var finalization = new SplitScenarioPhase(
                    "stderr-finalization", TimeSpan.FromSeconds(5), timeProvider: this.clock);
                try
                {
                    // This wait owns the deadline, not either task's fault.
                    await finalization.RunAsync(async token =>
                        await Task.WhenAll(this.drainError, this.drainOutput).WaitAsync(token)
                            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing));
                }
                catch (Exception error) when (error is TimeoutException or OperationCanceledException)
                {
                    if (!failures.Contains(error))
                        failures.Add(error);
                }
                finally
                {
                    CollectDrainFailures(this.drainError);
                    if (Volatile.Read(ref this.observedOutputFailure) == 0)
                        CollectDrainFailures(this.drainOutput);
                    this.process.Dispose();
                    this.drainCancellation.Dispose();
                    this.PipesClosed = true;
                }

            }
            if (this.ProcessExited && this.drainError.IsCompleted && this.drainOutput.IsCompleted)
                this.storageUse.Dispose();
            if (failures.Count == 1)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1)
                throw new AggregateException("Role cleanup failed.", failures);

            void CollectDrainFailures(Task drain)
            {
                if (drain.Exception is not { } errors) return;
                foreach (var error in errors.InnerExceptions)
                    if (!failures.Contains(error)) failures.Add(error);
            }
        }
    }

    private sealed class SplitProtocolOverflowException(string role, string limit) : Exception($"Split role {role} exceeded the {limit} limit.");
}
