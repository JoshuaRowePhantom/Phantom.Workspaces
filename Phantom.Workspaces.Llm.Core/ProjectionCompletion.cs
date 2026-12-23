namespace Phantom.Workspaces.Llm;

internal static class ProjectionCompletion
{
    internal static TaskCompletionSource Create()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ObserveFault(completion.Task);
        return completion;
    }

    // Private coordination signals may have no waiter; public operations still retain the original failure.
    internal static void ObserveFault(Task task) =>
        _ = task.ContinueWith(faulted => _ = faulted.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
