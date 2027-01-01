using Avalonia.Headless.XUnit;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProductionBodyInitial_HydratedWaitsForFinalProgressPublicationReceipt(bool reverse)
        => WithNativeToolBodySnapshotAsync(reverse, 1024, async scenario =>
        {
            var source = Assert.IsAssignableFrom<IAgentChatPresentationSource>(
                scenario.Remote.GetService(typeof(IAgentChatPresentationSource)));
            var sink = new FinalHistoryProgressReceiptSink();
            var model = new ChatOutputHtmlModel([], scenario.Remote.RunningItems, () => false, sink);
            try
            {
                await model.AttachDisplayHistoryAsync(source);
                await sink.Published.Task.WaitAsync(TestContext.Current.CancellationToken);
                Assert.False(model.DisplayHistoryHydrated.IsCompleted);
                sink.Receipt.TrySetResult();
                await model.DisplayHistoryHydrated.WaitAsync(TestContext.Current.CancellationToken);
                await model.DrainHistoryAsync();
                Assert.Equal(3, model.LogicalHistoryCount);
            }
            finally
            {
                sink.Receipt.TrySetResult();
                model.Dispose();
                await model.HistoryProjectionSettled;
            }
        }, normalInitial: true);

    private sealed class FinalHistoryProgressReceiptSink : IChatOutputHtmlSink
    {
        private readonly RecordingChatOutputHtmlSink recorder = new();
        private bool containsFinalProgress;
        internal TaskCompletionSource Published { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Receipt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content)
        {
            this.recorder.UpdateContent(path, location, content);
            this.containsFinalProgress |= path == "history-loading-state" &&
                content.Contains("History loaded (3 snapshot messages).", StringComparison.Ordinal);
        }

        public void RemoveContent(string path) => this.recorder.RemoveContent(path);
        public void PatchToolContent(ChatOutputToolContentPatch patch) => this.recorder.PatchToolContent(patch);
        public void MoveContent(ChatOutputContentMove move) => this.recorder.MoveContent(move);
        public void ScrollToBottom() => this.recorder.ScrollToBottom();

        public Task EndBatchAsync()
        {
            if (!this.containsFinalProgress) return Task.CompletedTask;
            this.containsFinalProgress = false;
            this.Published.TrySetResult();
            return this.Receipt.Task;
        }
    }
}
