using System.Text.Json;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Containers.Tests;

public sealed class TestDockerStorageTests
{
    [Theory]
    [InlineData("already-healthy")]
    [InlineData("healthy-event")]
    [InlineData("container-exited")]
    [InlineData("cancelled")]
    [InlineData("stream-ended")]
    public async Task DockerHealth_UsesActualStateAndReplayableEventsWithoutMaskingCancellation(string state)
    {
        using var directory = TempDirectory.ForTest("docker");
        var storage = TestStorageBroker.GetOwnedScope(directory.Path);
        using var cancellation = new CancellationTokenSource();
        var commands = new List<string>();
        var owner = "";
        await using var runner = new TestDockerCommandRunner(storage, (parameters, token) =>
        {
            var arguments = parameters.Arguments.Skip(4).ToArray();
            var command = arguments[0];
            commands.Add(command);
            if (command == "create")
            {
                owner = Assert.Single(arguments, value => value.StartsWith("com.phantom.test-storage-owner=", StringComparison.Ordinal))
                    .Split('=', 2)[1];
                return ValueTask.FromResult(Result(0, "owned-id"));
            }
            if (command == "inspect")
                return ValueTask.FromResult(Result(0, Metadata(owner, state == "already-healthy" ? "healthy" : "starting")));
            if (command == "events")
            {
                Assert.Contains("2026-01-02T03:04:05.000000000Z", arguments);
                Assert.Contains("container=owned-id", arguments);
                Assert.Contains("event=health_status", arguments);
                Assert.Contains("event=die", arguments);
                Assert.NotNull(parameters.StandardOutputObserver);
                if (state == "stream-ended") return ValueTask.FromResult(Result(0));
                if (state == "cancelled") cancellation.Cancel();
                parameters.StandardOutputObserver(state == "container-exited" ? "die" : "health_status: healthy");
                return ValueTask.FromCanceled<ProcessResult>(token);
            }
            return ValueTask.FromResult(Result(0, command == "ps" ? "owned-id" : ""));
        });
        await runner.RunAsync(["create", "--name", "owned-name", "synthetic-image"]);
        if (state == "cancelled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.WaitForHealthyAsync("owned-name", cancellation.Token));
        else if (state is "container-exited" or "stream-ended")
            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.WaitForHealthyAsync("owned-name", cancellation.Token));
        else await runner.WaitForHealthyAsync("owned-name", cancellation.Token);
        Assert.Equal(state == "already-healthy" ? new[] { "create", "inspect" } :
            new[] { "create", "inspect", "events" }, commands);
        Assert.Equal(state is "already-healthy" or "healthy-event",
            File.Exists(Path.Combine(storage.Path, "container-owned-id-health-ready.log")));
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("failed-acknowledgement")]
    [InlineData("cleanup-failures")]
    public async Task DockerCreate_UnacknowledgedCreationStillRetiresOwnedResourcesAndPreservesCleanupErrors(string state)
    {
        using var directory = TempDirectory.ForTest("docker");
        var storage = TestStorageBroker.GetOwnedScope(directory.Path);
        var commands = new List<string>();
        var owner = "";
        await using var runner = new TestDockerCommandRunner(storage, (parameters, _) =>
        {
            var arguments = parameters.Arguments.Skip(4).ToArray();
            var command = arguments[0];
            commands.Add(command);
            if (command == "create")
            {
                owner = Assert.Single(arguments, value => value.StartsWith("com.phantom.test-storage-owner=", StringComparison.Ordinal))
                    .Split('=', 2)[1];
                if (state == "cancelled")
                    return ValueTask.FromException<ProcessResult>(new OperationCanceledException("controlled lost acknowledgement"));
                return ValueTask.FromResult(state == "failed-acknowledgement"
                    ? Result(1, error: "controlled lost acknowledgement") : Result(0, "owned-id"));
            }
            if (command == "ps")
            {
                Assert.Contains("label=com.phantom.test-storage-owner=" + owner, arguments);
                return ValueTask.FromResult(Result(0, "owned-id"));
            }
            Assert.Equal("owned-id", arguments[^1]);
            if (state == "cleanup-failures" && command is "stop" or "logs")
                return ValueTask.FromResult(Result(1, error: "controlled " + command + " failure"));
            return ValueTask.FromResult(Result(0, command == "inspect" ? Metadata(owner) : "owned-log"));
        });
        if (state == "cancelled")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await runner.RunAsync(["create", "--name", "owned-name", "synthetic-image"]));
        else
            Assert.Equal(state == "failed-acknowledgement" ? 1 : 0,
                (await runner.RunAsync(["create", "--name", "owned-name", "synthetic-image"])).ExitCode);
        if (state == "cleanup-failures")
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(async () => await runner.DisposeAsync());
            Assert.Equal(2, failure.InnerExceptions.Count);
            Assert.Contains(failure.InnerExceptions, error => error.Message.Contains("stop failed", StringComparison.Ordinal));
            Assert.Contains(failure.InnerExceptions, error => error.Message.Contains("logs failed", StringComparison.Ordinal));
        }
        else await runner.DisposeAsync();
        Assert.Equal(["create", "ps", "stop", "inspect", "logs", "rm"], commands);
        Assert.True(File.Exists(Path.Combine(storage.Path, "container-owned-id-inspect.json")));
        Assert.Contains(state == "cleanup-failures" ? "controlled logs failure" : "owned-log",
            await File.ReadAllTextAsync(Path.Combine(storage.Path, "container-owned-id-logs.log")));
    }

    [Fact]
    public async Task DockerMutation_RejectsForeignContainerWithoutStoppingOrDeletingIt()
    {
        using var directory = TempDirectory.ForTest("docker");
        var commands = new List<string>();
        await using var runner = new TestDockerCommandRunner(TestStorageBroker.GetOwnedScope(directory.Path),
            (parameters, _) =>
            {
                commands.Add(parameters.Arguments[4]);
                return ValueTask.FromResult(Result(0, Metadata("foreign-owner")));
            });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await runner.RunAsync(["rm", "--force", "foreign-name"]));
        Assert.Contains("Refusing to mutate", failure.Message);
        Assert.Equal(["inspect"], commands);
    }

    [Fact]
    public async Task DockerCommand_UsesIssuedConfigTempHomeAndWorkingDirectory()
    {
        using var directory = TempDirectory.ForTest("docker");
        var storage = TestStorageBroker.GetOwnedScope(directory.Path);
        await using var runner = new TestDockerCommandRunner(storage);
        var parameters = runner.Parameters(["info"]);
        Assert.Equal(KillOnCloseAction.KillTree, parameters.KillOnClose);
        Assert.Equal(TimeSpan.FromMinutes(3), parameters.Timeout);
        Assert.Equal(storage.CreateDirectory("work"), parameters.WorkingDirectory);
        foreach (var name in new[] { "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE", "DOCKER_CONFIG" })
            Assert.StartsWith(storage.Path + Path.DirectorySeparatorChar, parameters.EnvironmentVariables![name]);
        Assert.Equal("", parameters.EnvironmentVariables!["DOCKER_CONTEXT"]);
        Assert.Equal(["--config", storage.CreateDirectory("docker-config"), "--host",
            parameters.EnvironmentVariables["DOCKER_HOST"], "info"], parameters.Arguments);
    }

    private static ProcessResult Result(int code, string output = "", string error = "")
        => new(code, output, error, output + error);

    private static string Metadata(string owner, string health = "healthy") => JsonSerializer.Serialize(new[] { new
    {
        Id = "owned-id",
        Config = new { Labels = new Dictionary<string, string> { ["com.phantom.test-storage-owner"] = owner } },
        State = new
        {
            Status = "running", StartedAt = "2026-01-02T03:00:00.000000000Z",
            Health = new { Status = health, Log = new[] { new { End = "2026-01-02T03:04:05.000000000Z" } } },
        },
    } });
}
