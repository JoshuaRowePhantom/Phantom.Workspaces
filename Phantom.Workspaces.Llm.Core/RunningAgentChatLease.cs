using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm;

public sealed class RunningAgentChatLease : IAsyncDisposable
{
    private readonly Func<ValueTask> _onDispose;
    private readonly Func<ValueTask>? _afterDispose;
    private readonly AgentChat? _localAgentChat;
    private int _disposed;
    internal bool IsDisposed => Volatile.Read(ref this._disposed) != 0;
    private readonly Func<CancellationToken, Task<bool>>? prepareIdleClose;

    public AgentSessionId SessionId { get; }

    public IAgentChat AgentChat { get; }
    internal Remote.AgentSessionRuntimeIdentity? RestartIdentity { get; set; }
    internal Func<Remote.AgentSessionRuntimeIdentity?>? RestartIdentityProvider { get; set; }
    internal Func<Remote.AgentSessionOwnerRestartRequest, CancellationToken,
        Task<Remote.AgentSessionOwnerRestartResult>>? RestartRuntimeAsync { get; set; }
    internal Func<Remote.AgentSessionOwnerRestartRequest, CancellationToken,
        Task<Remote.AgentSessionOwnerRestartResult?>>? RestartStatusAsync { get; set; }
    internal Func<RunningAgentChatLease, Task>? ReattachAsync { get; set; }
    internal CancellationToken ReattachmentCancellation { get; set; }
    internal AgentSessionRestartCommandState RestartCommandState { get; set; } = new();

    /// <summary>Positive terminal evidence for this captured runtime, not its session ID's current replacement.</summary>
    public bool IsRuntimeTerminal => this.AgentChat switch
    {
        AgentChat local => local.IsTerminal,
        Remote.RemoteAgentChat remote => remote.IsTerminal,
        _ => false,
    };

    /// <summary>
    /// Temporary local-engine compatibility accessor. New UI code consumes <see cref="AgentChat"/>.
    /// </summary>
    public AgentChat LocalAgentChat => this._localAgentChat
        ?? throw new InvalidOperationException("This lease does not expose a local AgentChat instance.");

    internal RunningAgentChatLease(
        AgentSessionId sessionId,
        IAgentChat agentChat,
        Func<ValueTask> onDispose,
        AgentChat? localAgentChat = null,
        Func<ValueTask>? afterDispose = null,
        Func<CancellationToken, Task<bool>>? prepareIdleClose = null)
    {
        SessionId = sessionId;
        AgentChat = agentChat;
        this._localAgentChat = localAgentChat ?? agentChat as AgentChat;
        _onDispose = onDispose;
        _afterDispose = afterDispose;
        this.prepareIdleClose = prepareIdleClose;
    }

    internal sealed class AgentSessionRestartCommandState
    {
        internal Remote.AgentSessionOwnerRestartRequest? Pending { get; set; }
        internal Remote.AgentSessionOwnerRestartResult? Result { get; set; }
    }

    public Task<bool> TryPrepareIdleCloseAsync(CancellationToken ct = default)
        => this.prepareIdleClose?.Invoke(ct)
            ?? Task.FromResult(this.AgentChat is AgentChat local
                && local.TrySealIdleForViewerClose());

    ~RunningAgentChatLease()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) == 0)
        {
            ObserveDisposal(this.DisposeCoreAsync());
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
        {
            return ValueTask.CompletedTask;
        }

        GC.SuppressFinalize(this);
        return DisposeCoreAsync();
    }

    private async ValueTask DisposeCoreAsync()
    {
        await _onDispose().ConfigureAwait(false);
        if (_afterDispose is not null)
        {
            await _afterDispose().ConfigureAwait(false);
        }
    }

    // Ensures the fire-and-forget disposal launched from the finalizer can never leave an
    // unobserved Task exception behind (which would be rethrown by the finalizer thread and
    // crash the process). The exception is observed and swallowed.
    private static void ObserveDisposal(ValueTask disposeTask)
    {
        if (disposeTask.IsCompletedSuccessfully)
        {
            return;
        }

        _ = AwaitAndSwallowAsync(disposeTask);

        static async Task AwaitAndSwallowAsync(ValueTask task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch
            {
                // Intentionally swallowed: nothing can meaningfully handle a disposal fault raised
                // during finalization, and letting it escape would crash the finalizer thread.
            }
        }
    }
}
