using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm;

internal interface IAgentChatPresentationSource
{
    Task<IAgentChatPresentationSubscription> SubscribeAsync(
        Action<AgentChatPresentationSource.Append> accept,
        CancellationToken cancellationToken,
        Func<Task>? capacity = null);
}

internal interface IAgentChatPresentationSubscription : IAgentDisplayHistoryStore, IAsyncDisposable
{
    AgentDisplayHistorySnapshot Snapshot { get; }
    Task<Exception> Failure { get; }
    (int Index, AgentChatPresentationSource.Row Row)[] ActivePromotions(IEnumerable<AgentChatRunningItem> owners);
}
