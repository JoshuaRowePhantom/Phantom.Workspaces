using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using System.Diagnostics;
using System.Text.Json;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Copilot;
using Phantom.Workspaces.Testing;

#pragma warning disable GHCP001

namespace Phantom.Workspaces.Llm.Core.Tests;

public static class IsolatedCopilotClientFactory
{
    public static object Instance { get; } = new Factory();

    internal static void PrepareOptions(CopilotClientOptions options, SyntheticCopilotEnvironment profile)
    {
        if (!string.IsNullOrEmpty(options.GitHubToken))
            throw new InvalidOperationException("Synthetic BYOK fixtures must not use GitHub authentication.");
        options.Connection ??= RuntimeConnection.ForStdio(
            SyntheticCopilotEnvironment.PairedCliPath(AppContext.BaseDirectory));
        if (options.Connection is not ChildProcessRuntimeConnection child)
            throw new InvalidOperationException("Synthetic SDK state requires ownership of the runtime child process.");
        child.Path ??= SyntheticCopilotEnvironment.PairedCliPath(AppContext.BaseDirectory);
        options.Environment = null;
        SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(profile.Environment);
        child.Environment = profile.Environment;
        options.BaseDirectory = profile.CopilotHome;
        options.WorkingDirectory = profile.WorkingDirectory;
        options.UseLoggedInUser = false;
    }

    internal static void PrepareSession(SessionConfigBase config, SyntheticCopilotEnvironment profile)
    {
        // Production defaults the session cwd to the user profile, independently of client cwd.
        config.WorkingDirectory = profile.WorkingDirectory;
        config.ConfigDirectory = profile.CopilotHome;
        config.EnableConfigDiscovery = false;
    }

    internal sealed class Factory(ICopilotClientFactory? inner = null) : ICopilotClientFactory
    {
        public ICopilotClient Create(CopilotClientOptions options)
        {
            var profile = SyntheticCopilotEnvironment.Create();
            var use = profile.AcquireUse("Copilot SDK client exit and stream retirement");
            try
            {
                PrepareOptions(options, profile);
                var runtime = (ChildProcessRuntimeConnection)options.Connection!;
                var receipt = Path.Combine(profile.RootDirectory, "runtime-selection.json");
                File.WriteAllText(receipt, JsonSerializer.Serialize(new
                {
                    SdkAssembly = typeof(CopilotClient).Assembly.FullName,
                    SdkAssemblyPath = typeof(CopilotClient).Assembly.Location,
                    SelectedRuntime = runtime.Path,
                    RuntimeFileVersion = FileVersionInfo.GetVersionInfo(runtime.Path!).FileVersion,
                    profile.CopilotHome,
                    profile.WorkingDirectory,
                }));
                Console.WriteLine($"Synthetic Copilot runtime selection: {receipt}");
                return new Client((inner ?? DefaultCopilotClientFactory.Instance).Create(options), profile, use);
            }
            catch
            {
                use.Dispose();
                throw;
            }
        }
    }

    private sealed class Client(ICopilotClient inner, SyntheticCopilotEnvironment profile, IDisposable use) : ICopilotClient
    {
        public Task StartAsync(CancellationToken cancellationToken) => inner.StartAsync(cancellationToken);
        public Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken cancellationToken) =>
            inner.ListModelsAsync(cancellationToken);
        public Task<ICopilotSession> CreateSessionAsync(SessionConfig config, CancellationToken cancellationToken)
        {
            PrepareSession(config, profile);
            return inner.CreateSessionAsync(config, cancellationToken);
        }
        public Task<ICopilotSession> ResumeSessionAsync(
            string sessionId, ResumeSessionConfig config, CancellationToken cancellationToken)
        {
            PrepareSession(config, profile);
            return inner.ResumeSessionAsync(sessionId, config, cancellationToken);
        }
        public Task<EventsReadResult> ReadPersistedEventsAsync(
            ReadCopilotPersistedEventsRequest request, CancellationToken cancellationToken) =>
            inner.ReadPersistedEventsAsync(request, cancellationToken);
        public Task<IReadOnlyList<AgentRegistryLiveTargetEntry>> ListLiveSessionStatesAsync(
            CancellationToken cancellationToken) => inner.ListLiveSessionStatesAsync(cancellationToken);
        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            use.Dispose();
        }
    }
}
