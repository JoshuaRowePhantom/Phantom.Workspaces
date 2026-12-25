using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

public sealed record ChatOutputInvocationActivity(string Key, string State, IReadOnlyList<string> Ancestors);
public sealed record ChatOutputActivityPatch(string Epoch, long Revision, bool Reset, string Root,
    IReadOnlyList<ChatOutputInvocationActivity> Invocations)
{
    internal long EstimatedBytes => 256 + this.Invocations.Sum(item =>
        256L + (item.Key.Length + item.State.Length + item.Ancestors.Sum(key => key.Length)) * 6L);
}

public sealed partial class ChatOutputHtmlModel
{
    private IDisposable? executionActivitySubscription;

    internal void AttachExecutionActivity(IAgentExecutionActivitySource? source)
    {
        if (source is null || !this.IsActive) return;
        this.executionActivitySubscription?.Dispose();
        this.executionActivitySubscription = source.SubscribeAndCapture(activity =>
        {
            var patch = new ChatOutputActivityPatch(activity.Epoch, activity.Revision, activity.Reset,
                activity.Root.ToString(), activity.Invocations.Select(item =>
                    new ChatOutputInvocationActivity(item.Key, item.State.ToString(), item.Ancestors)).ToArray());
            try
            {
                this.Enqueue(() => this.publications.Add(new(this.sink.PrepareActivityParts(patch))),
                    bytes: patch.EstimatedBytes, records: patch.Invocations.Count + 1);
            }
            catch (Exception error)
            {
                // A failed viewer retires independently; its capacity failure must not stop SDK execution.
                this.failureNotification.TrySetResult(error);
                this.cancellation.Cancel();
            }
        });
    }
}
