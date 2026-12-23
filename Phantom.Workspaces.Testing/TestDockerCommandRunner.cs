using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Phantom.Workspaces.Containers;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Testing;

internal sealed class TestDockerCommandRunner(TestStorageScope storage,
    Func<RunProcessParameters, CancellationToken, ValueTask<ProcessResult>>? execute = null) : IDockerCommandRunner, IAsyncDisposable
{
    private const string OwnershipLabel = "com.phantom.test-storage-owner";
    private readonly string ownership = Guid.NewGuid().ToString("N");
    private readonly HashSet<string> containers = new(StringComparer.Ordinal);
    private bool createRequested;
    private bool disposed;

    internal RunProcessParameters Parameters(IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo();
        storage.ConfigureChildProcess(start);
        var environment = start.Environment.ToDictionary(entry => entry.Key, entry => entry.Value!);
        environment["DOCKER_CONFIG"] = storage.CreateDirectory("docker-config");
        environment["DOCKER_CONTEXT"] = "";
        environment["DOCKER_HOST"] = OperatingSystem.IsWindows()
            ? "npipe:////./pipe/dockerDesktopLinuxEngine" : "unix:///var/run/docker.sock";
        SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(environment);
        return new("docker", ["--config", environment["DOCKER_CONFIG"],
            "--host", environment["DOCKER_HOST"], .. arguments],
            KillOnCloseAction.KillTree, start.WorkingDirectory, TimeSpan.FromMinutes(3), environment);
    }

    public async ValueTask<ProcessResult> RunAsync(IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        using var use = storage.AcquireUse("Docker CLI exit and output drain");
        if (arguments[0] == "create")
        {
            var nameIndex = arguments.ToList().IndexOf("--name");
            if (nameIndex < 0 || nameIndex == arguments.Count - 1 || string.IsNullOrWhiteSpace(arguments[nameIndex + 1]))
                throw new InvalidOperationException("An owned test container requires its explicit name.");
            // The daemon can create a container before the CLI returns its ID, including on cancellation.
            this.createRequested = true;
            arguments = ["create", "--label", OwnershipLabel + "=" + this.ownership, .. arguments.Skip(1)];
        }
        if (arguments[0] is "start" or "stop" or "rm" or "exec")
        {
            var target = arguments[0] == "rm" ? arguments.Count - 1 : 1;
            if (!this.containers.Contains(arguments[target]))
            {
                var inspected = await this.RunAsync(["inspect", arguments[target]], cancellationToken);
                if (inspected.ExitCode != 0) return inspected;
                using var metadata = JsonDocument.Parse(inspected.StandardOut);
                var id = this.OwnedId(metadata.RootElement[0], arguments[target]);
                var resolved = arguments.ToArray();
                resolved[target] = id;
                arguments = resolved;
            }
        }
        var parameters = this.Parameters(arguments);
        var result = await this.ExecuteAsync(parameters, cancellationToken);
        if (result.ExitCode == 0 && arguments[0] == "create")
        {
            if (string.IsNullOrWhiteSpace(result.StandardOut))
                throw new InvalidOperationException("The owned container create returned no actual ID.");
            this.containers.Add(result.StandardOut.Trim());
        }
        if (result.ExitCode == 0 && arguments[0] == "rm") this.containers.Remove(arguments[^1]);
        return result;
    }

    private string OwnedId(JsonElement container, string target)
    {
        if (!container.GetProperty("Config").TryGetProperty("Labels", out var labels) ||
            labels.ValueKind != JsonValueKind.Object || !labels.TryGetProperty(OwnershipLabel, out var owner) ||
            owner.GetString() != this.ownership)
            throw new InvalidOperationException("Refusing to mutate a container not created by this storage owner: " + target);
        var id = container.GetProperty("Id").GetString() ??
            throw new InvalidOperationException("The owned container has no actual daemon identity.");
        this.containers.Add(id);
        return id;
    }

    private async ValueTask<ProcessResult> ExecuteAsync(RunProcessParameters parameters, CancellationToken cancellationToken)
        => execute is null ? await ProcessRunner.RunProcessAsync(parameters, cancellationToken) :
            await execute(parameters, cancellationToken);

    public async Task WaitForHealthyAsync(string container, CancellationToken cancellationToken = default)
    {
        using var use = storage.AcquireUse("Docker health event observer exit and output drain");
        var inspected = await this.RunAsync(["inspect", container], cancellationToken);
        if (inspected.ExitCode != 0)
            throw new InvalidOperationException("Owned container health inspection failed: " + inspected.StandardError);
        using var metadata = JsonDocument.Parse(inspected.StandardOut);
        var actual = metadata.RootElement[0];
        var id = this.OwnedId(actual, container);
        var state = actual.GetProperty("State");
        if (state.GetProperty("Status").GetString() != "running")
            throw new InvalidOperationException("The owned container is not running: " + id);
        if (!state.TryGetProperty("Health", out var health))
            throw new InvalidOperationException("The owned image does not provide a Docker healthcheck: " + id);
        if (health.GetProperty("Status").GetString() == "healthy")
        {
            Ready("inspected healthy");
            return;
        }

        // Replay from the daemon's last check so a transition between inspect and subscription is not missed.
        var checks = health.GetProperty("Log");
        var since = checks.GetArrayLength() == 0 ? state.GetProperty("StartedAt").GetString()! :
            checks[checks.GetArrayLength() - 1].GetProperty("End").GetString()!;
        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var healthy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parameters = this.Parameters(["events", "--since", since, "--filter", "container=" + id,
            "--filter", "event=health_status", "--filter", "event=die", "--format", "{{.Action}}"]) with
        {
            StandardOutputObserver = line =>
            {
                if (line == "health_status: healthy") healthy.TrySetResult();
                else if (line == "die")
                    healthy.TrySetException(new InvalidOperationException("The owned container exited before becoming healthy: " + id));
                if (healthy.Task.IsCompleted) subscription.Cancel();
            },
        };
        try
        {
            var result = await this.ExecuteAsync(parameters, subscription.Token);
            if (result.ExitCode != 0 || !healthy.Task.IsCompleted)
                throw new InvalidOperationException("The Docker health event stream ended without readiness: " + result.StandardError);
        }
        catch (OperationCanceledException) when (healthy.Task.IsCompleted && !cancellationToken.IsCancellationRequested) { }
        await healthy.Task;
        Ready("observed health_status: healthy");

        void Ready(string receipt) => File.WriteAllText(Path.Combine(storage.Path, "container-" + id + "-health-ready.log"),
            $"{receipt}; container={id}; observed={DateTimeOffset.UtcNow:O}");
    }

    public async Task<int> PublishedMongoPortAsync(string container)
    {
        var result = await this.RunAsync(["inspect", "--format",
            "{{(index (index .NetworkSettings.Ports \"27017/tcp\") 0).HostPort}}", container]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException("The owned Mongo port could not be observed: " + result.StandardError);
        return int.Parse(result.StandardOut.Trim(), CultureInfo.InvariantCulture);
    }

    public async ValueTask DisposeAsync()
    {
        if (this.disposed) return;
        this.disposed = true;
        if (!this.createRequested) return;
        var listed = await this.RunAsync(["ps", "--all", "--quiet", "--no-trunc", "--filter",
            "label=" + OwnershipLabel + "=" + this.ownership]);
        if (listed.ExitCode != 0)
            throw new InvalidOperationException("Owned container discovery failed: " + listed.StandardError);
        var failures = new List<Exception>();
        foreach (var id in listed.StandardOut.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            this.containers.Add(id);
            foreach (var command in new[] { "stop", "inspect", "logs", "rm" })
            {
                try
                {
                    var result = await this.RunAsync(command == "rm"
                        ? ["rm", "--force", "--volumes", id] : [command, id]);
                    if (command is "inspect" or "logs")
                        File.WriteAllText(Path.Combine(storage.Path, "container-" + id +
                            (command == "inspect" ? "-inspect.json" : "-logs.log")),
                            result.StandardOut + result.StandardError);
                    if (result.ExitCode != 0)
                        throw new InvalidOperationException($"Owned container {id} {command} failed: {result.StandardError}");
                }
                catch (Exception failure) { failures.Add(failure); }
            }
        }
        if (failures.Count != 0)
            throw new AggregateException("Owned Docker resources did not retire.", failures);
    }
}
