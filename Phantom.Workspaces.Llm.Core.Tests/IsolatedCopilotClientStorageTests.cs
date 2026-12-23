using GitHub.Copilot;
using Phantom.Workspaces.Llm.Copilot;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class IsolatedCopilotClientStorageTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("startup-failure")]
    [InlineData("canceled")]
    public async Task ClientStorage_RemainsInUseUntilActualClientDisposal(string outcome)
    {
        var inner = new ControlledClient(outcome);
        var factory = new ControlledFactory(inner);
        var options = new CopilotClientOptions { Connection = RuntimeConnection.ForStdio(Environment.ProcessPath!) };
        var client = new IsolatedCopilotClientFactory.Factory(factory).Create(options);
        if (outcome == "success")
            await client.StartAsync(CancellationToken.None);
        else
            Assert.Same(inner.StartFailure, await Record.ExceptionAsync(() => client.StartAsync(CancellationToken.None)));
        var scope = TestStorageBroker.GetOwnedScope(options.BaseDirectory!);
        var child = scope.CreateDirectory("domain-child");
        Assert.Throws<InvalidOperationException>(() => TestStorageBroker.DeleteOwnedDirectory(child));
        var disposing = client.DisposeAsync().AsTask();
        await inner.DisposalEntered.Task;
        Assert.Throws<InvalidOperationException>(() => TestStorageBroker.DeleteOwnedDirectory(child));
        inner.ReleaseDisposal.SetResult();
        await disposing;
        TestStorageBroker.DeleteOwnedDirectory(child);
        Assert.False(Directory.Exists(child));
        Assert.True(File.Exists(Path.Combine(scope.Path, "runtime-selection.json")));
    }

    [Fact]
    public void FactoryCreationFailure_RetiresUseWithoutErasingEvidence()
    {
        var failure = new IOException("Controlled client creation failure");
        var factory = new ControlledFactory(new ControlledClient("success")) { Failure = failure };
        var options = new CopilotClientOptions { Connection = RuntimeConnection.ForStdio(Environment.ProcessPath!) };
        Assert.Same(failure, Record.Exception(() => new IsolatedCopilotClientFactory.Factory(factory).Create(options)));
        var scope = TestStorageBroker.GetOwnedScope(options.BaseDirectory!);
        var child = scope.CreateDirectory("domain-child");
        TestStorageBroker.DeleteOwnedDirectory(child);
        Assert.False(Directory.Exists(child));
        Assert.True(File.Exists(Path.Combine(scope.Path, "runtime-selection.json")));
    }

    private sealed class ControlledFactory(ICopilotClient client) : ICopilotClientFactory
    {
        internal Exception? Failure { get; init; }
        public ICopilotClient Create(CopilotClientOptions options)
        {
            if (Failure is not null) throw Failure;
            return client;
        }
    }

    private sealed class ControlledClient(string outcome) : ICopilotClient
    {
        internal Exception StartFailure { get; } = outcome == "canceled"
            ? new OperationCanceledException(new CancellationToken(true))
            : new IOException("Controlled client startup failure");
        internal TaskCompletionSource DisposalEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseDisposal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task StartAsync(CancellationToken cancellationToken) =>
            outcome == "success" ? Task.CompletedTask : Task.FromException(StartFailure);
        public Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<ICopilotSession> CreateSessionAsync(SessionConfig config, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<ICopilotSession> ResumeSessionAsync(string id, ResumeSessionConfig config, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public async ValueTask DisposeAsync()
        {
            DisposalEntered.SetResult();
            await ReleaseDisposal.Task;
        }
    }
}
