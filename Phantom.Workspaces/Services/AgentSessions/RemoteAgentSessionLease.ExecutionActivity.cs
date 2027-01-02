using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Services.AgentSessions;

internal sealed partial class RemoteAgentSessionLease
{
    private readonly AgentExecutionActivitySource executionActivity = new();
    private IDisposable? executionActivitySubscription;

    private void SubscribeExecutionActivity()
    {
        if (this.Chat.GetService(typeof(IAgentExecutionActivitySource)) is not IAgentExecutionActivitySource source) return;
        this.executionActivitySubscription = source.SubscribeAndCapture(activity =>
        {
            lock (this.gate)
            {
                if (this.fenced) return;
                this.executionActivity.Apply(activity);
                this.PublishFromOwner(new ExecutionActivityChangedEvent { Activity = activity });
            }
        });
    }
}
