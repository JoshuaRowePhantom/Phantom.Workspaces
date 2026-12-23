using System.Diagnostics;
using System.Text;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Llm.Core.Tests;

internal sealed class TestMcpServerProcess : IAsyncDisposable
{
    private readonly Process process;
    private readonly IDisposable storageUse;
    private readonly Task outputPump;
    private readonly Task<string> errorPump;
    private readonly TaskCompletionSource<string> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool disposed;

    private TestMcpServerProcess(Process process, IDisposable storageUse)
    {
        this.process = process;
        this.storageUse = storageUse;
        this.outputPump = this.ReadOutputAsync();
        this.errorPump = process.StandardError.ReadToEndAsync(CancellationToken.None);
    }

    public string BoundUrl { get; private set; } = "";

    public static Task<TestMcpServerProcess> StartAsync(params string[] extraArgs) =>
        StartAsync(CancellationToken.None, extraArgs);

    internal static async Task<TestMcpServerProcess> StartAsync(CancellationToken cancellationToken, params string[] extraArgs)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executablePath = GetMcpExecutablePath();
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("--mode");
        startInfo.ArgumentList.Add("http");
        foreach (var extraArg in extraArgs)
        {
            startInfo.ArgumentList.Add(extraArg);
        }

        var storage = TempDirectory.ForTest("mcp-server");
        var scope = TestStorageBroker.GetOwnedScope(storage.Path);
        scope.ConfigureChildProcess(startInfo);
        var use = scope.AcquireUse("MCP HTTP server exit and stdout/stderr drains");
        Process process;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start MCP test server process.");
        }
        catch
        {
            use.Dispose();
            throw;
        }
        var owner = new TestMcpServerProcess(process, use);
        try
        {
            owner.BoundUrl = await owner.ready.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            return owner;
        }
        catch (Exception startupFailure)
        {
            try { await owner.DisposeAsync(); }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("MCP startup and retirement failed.", startupFailure, cleanupFailure);
            }
            if (startupFailure is TimeoutException)
                throw new TimeoutException($"Timed out waiting for MCP server URL. Stderr:{Environment.NewLine}{await owner.errorPump}", startupFailure);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (this.disposed) return;
        try
        {
            if (!this.process.HasExited)
            {
                try { this.process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (this.process.HasExited) { }
            }
            await this.process.WaitForExitAsync();
            await Task.WhenAll(this.outputPump, this.errorPump);
        }
        finally
        {
            if (this.process.HasExited && this.outputPump.IsCompleted && this.errorPump.IsCompleted)
            {
                this.process.Dispose();
                this.storageUse.Dispose();
                this.disposed = true;
            }
        }
    }

    private async Task ReadOutputAsync()
    {
        while (await this.process.StandardOutput.ReadLineAsync() is { } line)
        {
            if (Uri.TryCreate(line, UriKind.Absolute, out var uri)
                && string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
                this.ready.TrySetResult(line);
        }
        this.ready.TrySetException(new InvalidOperationException("MCP server did not emit a URL."));
    }

    internal static string GetMcpExecutablePath()
    {
        var copiedExecutable = Path.Combine(AppContext.BaseDirectory, "Phantom.Workspaces.Llm.Test.Mcp.exe");
        if (File.Exists(copiedExecutable))
        {
            return copiedExecutable;
        }

        var repositoryRoot = FindRepositoryRoot();
        var fallbackExecutable = Path.Combine(
            repositoryRoot,
            "Phantom.Workspaces.Llm.Test.Mcp",
            "bin",
            "Debug",
            "net10.0",
            "Phantom.Workspaces.Llm.Test.Mcp.exe");
        if (File.Exists(fallbackExecutable))
        {
            return fallbackExecutable;
        }

        throw new InvalidOperationException($"Could not locate Phantom.Workspaces.Llm.Test.Mcp.exe from '{AppContext.BaseDirectory}'.");
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Phantom.Workspaces.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root from test base directory.");
    }
}
