using GitHub.Copilot;
using GitHub.Copilot.Rpc;
#pragma warning disable GHCP001

namespace Phantom.Workspaces.Llm.Copilot;

internal interface ICopilotSession : IAsyncDisposable
{
    string SessionId { get; }
    IDisposable Subscribe(Action<SessionEvent> handler);
    Task<AssistantMessageEvent?> SendAndWaitAsync(MessageOptions options, TimeSpan? timeout, CancellationToken cancellationToken);
    Task SendAsync(MessageOptions options, CancellationToken cancellationToken);
    Task AbortAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<TaskInfo>> ListTasksAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("This session does not expose background task snapshots.");

    /// <summary>
    /// Changes the active model on the live session without tearing it down, so the conversation
    /// history is retained (issue #1418). Delegates to the SDK's
    /// <see cref="CopilotSession.SetModelAsync(string, CancellationToken)"/>.
    /// </summary>
    Task SetModelAsync(string modelId, CancellationToken cancellationToken);
}

/// <summary>The session rejected this send before invoking its transport writer.</summary>
internal sealed class CopilotSendNotDispatchedException()
    : InvalidOperationException("The Copilot session closed before dispatching the send.");
