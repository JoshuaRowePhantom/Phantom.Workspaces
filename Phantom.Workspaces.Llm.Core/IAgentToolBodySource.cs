using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm;

internal interface IAgentToolBodySource
{
    IAgentToolBodyOwner RetainToolBodyOwner(
        AgentToolBodyPublicationObserver? publications = null, bool referencesOnly = false);
}

internal sealed record AgentToolBodyPublicationObserver(
    Func<Task> CaptureReceipt,
    Action<IReadOnlyList<AgentDisplayToolPayloadReference>> RetireCachedReferences);

internal interface IAgentToolBodyOwner : IAsyncDisposable
{
    IDisposable RetainReference(AgentDisplayToolPayloadReference reference);
    Task<AIContent> ReadAsync(AgentDisplayToolPayloadReference reference, CancellationToken cancellationToken);
}
