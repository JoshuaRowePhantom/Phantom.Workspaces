using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Avalonia.Headless.XUnit;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ChatOutputPublicationWriterTests
{
    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OwnedTextSource_OneHundredMiBIsLosslessWithNoMaterializationBeforeCredit(
        bool cancelWaitingCredit, bool virtualHistory)
    {
        var sink = new TextSink();
        var history = Enumerable.Range(0, virtualHistory ? 2001 : 0).Select(index =>
            new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent($"initial-{index}")] }).ToArray();
        using var model = new ChatOutputHtmlModel(history, [], () => true, sink);
        await model.HistoryLoaded;
        var visits = 0;
        const int count = 25600;
        var chunk = new string('p', 2048);
        IEnumerable<string> Source()
        {
            for (var index = 0; index < count; index++)
            {
                visits++;
                yield return chunk;
            }
        }
        await using (var writer = await model.AcquireSinkPublicationAsync())
        {
            var applied = writer.UpdateTextAsync("running-items-container",
                ChatOutputUpdateLocation.Append, "complete-source", Source());
            await sink.First.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.InRange(visits, 1, ChatOutputHtmlModel.PublicationOperationLimit);
            using var cancellation = new CancellationTokenSource();
            var next = model.AcquireSinkPublicationAsync(cancellation.Token);
            Assert.False(next.IsCompleted);
            Assert.Equal(2, model.PendingSinkRecords);
            Assert.Equal(0, model.PendingSinkBytes);
            if (cancelWaitingCredit)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
            }
            sink.Release.TrySetResult();
            await applied;
            await writer.DisposeAsync();
            if (!cancelWaitingCredit) await using (await next) { }
        }
        await model.SinkPublicationsSettled;
        Assert.Equal(count, visits);
        Assert.Equal(100L * 1024 * 1024, sink.Characters * sizeof(char));
        using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes = Encoding.UTF8.GetBytes(chunk);
        for (var index = 0; index < count; index++) expected.AppendData(bytes);
        Assert.Equal(expected.GetHashAndReset(), sink.Digest.GetHashAndReset());
        Assert.InRange(sink.PeakPrepared, 1, ChatOutputHtmlModel.PublicationOperationLimit);
        Assert.InRange(sink.MaximumBatchBytes, 1, ChatOutputHtmlModel.PublicationByteLimit);
        Assert.Equal(0, model.PendingSinkRecords);
        Assert.Equal(0, model.PendingSinkBytes);
        await using (var recovered = await model.AcquireSinkPublicationAsync()) { }
        await model.SinkPublicationsSettled;
        model.Dispose();
        await model.HistoryProjectionSettled;
    }

    private sealed class TextSink : IChatOutputHtmlSink
    {
        internal readonly TaskCompletionSource First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly IncrementalHash Digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        internal long Characters;
        internal int PeakPrepared;
        internal long MaximumBatchBytes;
        private long batchBytes;
        private int prepared;
        private int retired;
        private int applied;

        public void UpdateContent(string path, ChatOutputUpdateLocation location, string content) { }
        public void RemoveContent(string path) { }
        public void ScrollToBottom() { }
        public IEnumerable<ChatOutputPreparedMutation> PrepareTextUpdateParts(string path,
            ChatOutputUpdateLocation location, string elementId, IEnumerable<string> text)
        {
            foreach (var part in text)
            {
                this.prepared++;
                this.PeakPrepared = Math.Max(this.PeakPrepared, this.prepared - this.retired);
                yield return new(() =>
                {
                    this.Digest.AppendData(Encoding.UTF8.GetBytes(part));
                    this.Characters += part.Length;
                    this.applied++;
                    this.batchBytes += part.Length * 6L;
                }, part.Length * 6L);
            }
        }
        public async Task EndBatchAsync()
        {
            this.MaximumBatchBytes = Math.Max(this.MaximumBatchBytes, this.batchBytes);
            this.batchBytes = 0;
            if (this.applied != 0 && this.First.TrySetResult()) await this.Release.Task;
            this.retired = this.applied;
        }
    }
}
