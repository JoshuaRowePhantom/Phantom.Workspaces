using System.Text.Json;
using System.Reflection;
using System.Threading.Channels;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Services.AgentSessions;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteAgentSessionHostTests
{
    [AvaloniaFact(Timeout = 30000)]
    public async Task PromotionPublication_ExactOccurrencesSurvivePrefixThenCompletion()
    {
        await using var owner = await CreatePublicationOwnerAsync(new FakeTimeProvider());
        await owner.HistoryPopulated;
        await using var runtime = CreatePublicationRuntime(owner);
        await using var channel = new InitialWriteBlockingChannel(_ => false);
        await using var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "promotion-occurrences", Channel = channel,
        });
        var row = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("identical")] };
        var running = owner.CreateRunningItem(row, row);
        var tokens = running.OwnedItems.CaptureTokens();
        await runtime.DrainPublicationsAsync();
        var startedFrames = await ReadFramesAsync(channel.Output, 2);
        var started = Assert.IsType<StreamingStartedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(startedFrames[0]));
        owner.PromoteItemsToHistory(running, [row], 1);
        await runtime.DrainPublicationsAsync();
        var prefixFrame = Assert.Single(await ReadFramesAsync(channel.Output, 1));
        var prefix = Assert.IsType<HistoryAppendedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(prefixFrame));
        Assert.Equal(started.RunId, prefix.Promotion!.RunId);
        Assert.Equal(tokens[1].Message, prefix.Promotion.Tokens.Message);
        Assert.Equal(tokens[1].Contents, prefix.Promotion.Tokens.Contents);
        Assert.Same(running, Assert.Single(owner.RunningItems));
        owner.CompleteRunningItem(running);
        await runtime.DrainPublicationsAsync();
        var terminalFrames = await ReadFramesAsync(channel.Output, 3);
        var remaining = Assert.IsType<HistoryAppendedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(terminalFrames[0]));
        Assert.Equal(tokens[0].Message, remaining.Promotion!.Tokens.Message);
        var terminal = Assert.IsType<StreamingCompletedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(terminalFrames[1]));
        Assert.Equal(started.RunId, terminal.RunId);
        Assert.Empty(terminal.Items!);
        Assert.False(Assert.IsType<BusyChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(terminalFrames[2])).IsBusy);
        Assert.Equal(2, owner.History.Count);
        Assert.Empty(owner.RunningItems);
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task CompletionPublication_UncommittedRowsCarryExplicitOwnerAndTokens()
    {
        await using var owner = await CreatePublicationOwnerAsync(new FakeTimeProvider());
        await owner.HistoryPopulated;
        await using var runtime = CreatePublicationRuntime(owner);
        await using var channel = new InitialWriteBlockingChannel(_ => false);
        await using var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "uncommitted-occurrences", Channel = channel,
        });
        var row = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("identical")] };
        var running = owner.CreateRunningItem(row, row);
        var tokens = running.OwnedItems.CaptureTokens();
        await runtime.DrainPublicationsAsync();
        var startedFrames = await ReadFramesAsync(channel.Output, 2);
        var started = Assert.IsType<StreamingStartedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(startedFrames[0]));
        new AgentRunningItems(owner.RunningItems).Remove(running);
        await runtime.DrainPublicationsAsync();
        var frames = await ReadFramesAsync(channel.Output, 2);
        var completion = Assert.IsType<StreamingCompletedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frames[0]));
        Assert.Equal(2, completion.Items!.Count);
        Assert.Equal(tokens.Select(token => token.Message), completion.Promotions!.Select(value => value!.Tokens.Message));
        Assert.All(completion.Promotions!, promotion =>
        {
            Assert.Equal(started.RunId, promotion!.RunId);
            Assert.Equal(running.OwnedItems.Revision, promotion.Revision);
        });
        Assert.Empty(owner.History);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedProvider_RealOwnerLease_HeldWireBudgetDoesNotOwnTermination(bool dispose)
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        var disposalClock = new FakeTimeProvider();
        await using var owner = await CreatePublicationOwnerAsync(new FakeTimeProvider(), client, disposalClock);
        await using var runtime = CreatePublicationRuntime(owner);
        await using var channel = new InitialWriteBlockingChannel(
            frame => AgentSessionProtocolCodec.DeserializeFrame(frame).Type == "streaming-updated");
        await using var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "completed-provider", Channel = channel,
        });
        owner.EnqueueUserMessage("input");
        await stream.WaitForClaimedAsync(TestContext.Current.CancellationToken);
        stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant,
            new string('x', (int)(OrderedAgentSessionPublications.ByteLimit / 6) + 1)));
        stream.Complete();
        await stream.WaitForDisposalAsync(TestContext.Current.CancellationToken);
        await channel.InitialWriteStarted;
        await runtime.DrainPublicationsAsync();
        var capacity = owner.History.WaitForProjectionCapacityAsync();
        Assert.False(capacity.IsCompleted);
        var processing = (Task)typeof(AgentChat).GetField(
            "processTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
        Assert.False(processing.IsCompleted);
        try
        {
            if (dispose)
            {
                var disposing = owner.DisposeAsync().AsTask();
                disposalClock.Advance(AgentChat.DisposeDrainTimeout);
                await disposing;
            }
            else await owner.TerminateAsync();
            Assert.True(processing.IsCompleted);
            Assert.True(owner.IsTerminal);
            Assert.Equal(1, stream.DisposalCount);
            Assert.False(capacity.IsCompleted);
            await attachment.DisposeAsync();
            await capacity;
        }
        finally { channel.AllowInitialWrite(); }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData("write")]
    [InlineData("background-detach")]
    [InlineData("terminate")]
    public async Task PublicNotes_RealOwnerLease_HeldPublicationBudgetAdmitsBeforeHistoryMutation(string settlement)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero));
        await using var owner = await CreatePublicationOwnerAsync(clock);
        await using var runtime = CreatePublicationRuntime(owner, continueInBackground: settlement == "background-detach");
        await using var channel = new PublicationReceiptChannel(
            frame => AgentSessionProtocolCodec.DeserializeFrame(frame).Type == "history-appended");
        await using var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "public-note-owner", Channel = channel,
        });
        var large = new string('x', (int)(OrderedAgentSessionPublications.ByteLimit / 6) + 1);
        owner.EnqueueSystemNote(large);
        await channel.InitialWriteStarted;
        await runtime.DrainPublicationsAsync();
        var capacity = owner.History.WaitForProjectionCapacityAsync();
        Assert.False(capacity.IsCompleted);
        var firstNote = owner.WaitForNotePublicationsAsync();
        Assert.False(firstNote.IsCompleted);
        Assert.False(channel.HeldReceipt.IsCompleted);
        owner.EnqueueHelpNote("second");
        var help = owner.WaitForNotePublicationsAsync();
        owner.EnqueueTransientDiagnostic("third");
        var notes = owner.WaitForNotePublicationsAsync();
        Assert.False(help.IsCompleted);
        Assert.False(notes.IsCompleted);
        Assert.Equal(large, Assert.IsType<TextContent>(Assert.Single(Assert.Single(owner.History).Contents)).Text);
        var released = false;
        try
        {
            if (settlement == "terminate") await owner.TerminateAsync();
            else if (settlement == "background-detach")
            {
                Assert.True(runtime.ContinueInBackground);
                await attachment.DisposeAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.HeldReceipt);
                Assert.Equal(0, runtime.ViewerCount);
            }
            else { channel.AllowInitialWrite(); released = true; }
            await Task.WhenAll(firstNote, help, notes);
            Assert.True(notes.IsCompletedSuccessfully);
            Assert.False(runtime.IsFenced);
            Assert.Equal("session", runtime.SessionId);
            Assert.Equal(1, runtime.OwnershipGeneration);
            Assert.Equal(Guid.Parse("df837528-711a-4a14-8613-a1f668b2f6d4"), runtime.Epoch.Value);
            if (settlement == "terminate")
            {
                Assert.Single(owner.History);
                Assert.True(owner.IsTerminal);
            }
            else
            {
                Assert.False(owner.IsTerminal);
                Assert.Equal(new[] { large, "second", "third" }, owner.History.Select(
                    item => Assert.IsType<TextContent>(Assert.Single(item.Contents)).Text));
                Assert.Equal(new[] { AgentChatHistoryItem.DiagnosticChatRole, AgentChatHistoryItem.HelpChatRole,
                    AgentChatHistoryItem.DiagnosticChatRole }, owner.History.Select(item => item.Role));
                await runtime.DrainPublicationsAsync();
                var snapshot = await runtime.CaptureSnapshotAsync();
                Assert.Equal(3, snapshot.History.Count);
                var roles = new[] { "diagnostic", "help", "diagnostic" };
                var texts = new[] { large, "second", "third" };
                for (var index = 0; index < texts.Length; index++)
                    AssertPublicationNote(snapshot.History[index], roles[index], texts[index]);
                if (settlement == "write")
                {
                    var frames = await ReadFramesAsync(channel.Output, 3);
                    await channel.HeldReceipt;
                    AssertPublicationSequence(frames, runtime.Epoch);
                    for (var index = 0; index < frames.Length; index++)
                    {
                        var history = Assert.IsType<HistoryAppendedEvent>(
                            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frames[index]));
                        AssertPublicationNote(history.Item, roles[index], texts[index]);
                    }
                }
                else Assert.False(channel.Output.TryRead(out _));
            }
        }
        finally { if (!released) channel.AllowInitialWrite(); }
        await capacity;
        Assert.False(owner.History.WaitForProjectionCapacityAsync().IsFaulted);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicNotes_RealOwnerLease_LastViewerDetachDefaultPolicy_FencesAndSettlesOwner(bool disposeRuntime)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero));
        await using var owner = await CreatePublicationOwnerAsync(clock);
        await using var runtime = CreatePublicationRuntime(owner);
        await using var channel = new PublicationReceiptChannel(
            frame => AgentSessionProtocolCodec.DeserializeFrame(frame).Type == "history-appended");
        await using var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "default-last-viewer", Channel = channel,
        });
        var large = new string('x', (int)(OrderedAgentSessionPublications.ByteLimit / 6) + 1);
        owner.EnqueueSystemNote(large);
        await channel.InitialWriteStarted;
        await runtime.DrainPublicationsAsync();
        var capacity = owner.History.WaitForProjectionCapacityAsync();
        Assert.False(capacity.IsCompleted);
        var firstNote = owner.WaitForNotePublicationsAsync();
        Assert.False(firstNote.IsCompleted);
        Assert.False(channel.HeldReceipt.IsCompleted);
        // Later notes are behind this owned receipt tail, not yet in admission.
        // Keep the additional admission gate held across owner cancellation as well.
        var admission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = owner.History.RegisterProjectionCapacity(() => admission.Task);
        owner.EnqueueHelpNote("not admitted help");
        var help = owner.WaitForNotePublicationsAsync();
        owner.EnqueueTransientDiagnostic("not admitted diagnostic");
        var notes = owner.WaitForNotePublicationsAsync();
        Assert.False(firstNote.IsCompleted);
        Assert.False(help.IsCompleted);
        Assert.False(notes.IsCompleted);
        AssertPublicationNote(JsonSerializer.SerializeToElement(Assert.Single(owner.History), AIJsonUtilities.DefaultOptions),
            "diagnostic", large);
        var accepted = AgentSessionProtocolCodec.DeserializeFrame(channel.InitialFrame);
        AssertPublicationSequence([accepted], runtime.Epoch);
        AssertPublicationNote(Assert.IsType<HistoryAppendedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(accepted)).Item, "diagnostic", large);
        var disposing = disposeRuntime ? runtime.DisposeAsync().AsTask() : Task.CompletedTask;
        await attachment.DisposeAsync();
        await disposing;
        await Task.WhenAll(firstNote, help, notes);
        await capacity;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.HeldReceipt);
        Assert.True(notes.IsCompletedSuccessfully);
        Assert.False(admission.Task.IsCompleted);
        Assert.True(runtime.IsFenced);
        Assert.True(owner.IsTerminal);
        Assert.Equal(0, runtime.ViewerCount);
        Assert.True(((Task)typeof(AgentChat).GetField(
            "processTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!).IsCompleted);
        var item = Assert.Single(owner.History);
        Assert.Equal(large, Assert.IsType<TextContent>(Assert.Single(item.Contents)).Text);
        Assert.Equal(AgentChatHistoryItem.DiagnosticChatRole, item.Role);
        Assert.False(channel.Output.TryRead(out _));
        Assert.Throws<ObjectDisposedException>(() => owner.EnqueueHelpNote("rejected after cleanup"));
        Assert.Single(owner.History);
        admission.SetResult();
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicNotes_RealOwnerLease_LastViewerDetachWithEnteredAdmission_CancelsWithoutMutatingHistory(bool disposeRuntime)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero));
        await using var owner = await CreatePublicationOwnerAsync(clock);
        await using var runtime = CreatePublicationRuntime(owner);
        await using var channel = new DuplexChannel();
        await using var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "entered-note-admission", Channel = channel,
        });
        Assert.True(owner.WaitForNotePublicationsAsync().IsCompletedSuccessfully);
        await owner.History.WaitForProjectionCapacityAsync();
        var admission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = new AsyncLocal<object?>();
        var testedNote = new object();
        using var registration = owner.History.RegisterProjectionCapacity(() =>
        {
            if (ReferenceEquals(caller.Value, testedNote))
                entered.TrySetResult(caller.Value);
            return admission.Task;
        });
        caller.Value = testedNote;
        try { owner.EnqueueHelpNote("cancelled before admission"); }
        finally { caller.Value = null; }
        Assert.Same(testedNote, await entered.Task);
        var note = owner.WaitForNotePublicationsAsync();
        Assert.False(note.IsCompleted);
        Assert.False(admission.Task.IsCompleted);
        Assert.Empty(owner.History);
        Assert.False(runtime.IsFenced);
        Assert.False(owner.IsTerminal);
        Assert.Equal(1, runtime.ViewerCount);
        var disposing = disposeRuntime ? runtime.DisposeAsync().AsTask() : Task.CompletedTask;
        await attachment.DisposeAsync();
        await disposing;
        await note;
        Assert.True(note.IsCompletedSuccessfully);
        Assert.False(admission.Task.IsCompleted);
        Assert.Empty(owner.History);
        Assert.True(runtime.IsFenced);
        Assert.True(owner.IsTerminal);
        Assert.Equal(0, runtime.ViewerCount);
        Assert.Equal("session", runtime.SessionId);
        Assert.Equal(1, runtime.OwnershipGeneration);
        Assert.Equal(Guid.Parse("df837528-711a-4a14-8613-a1f668b2f6d4"), runtime.Epoch.Value);
        Assert.True(((Task)typeof(AgentChat).GetField(
            "processTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!).IsCompleted);
        Assert.Throws<ObjectDisposedException>(() => owner.EnqueueHelpNote("rejected after cleanup"));
        Assert.Empty(owner.History);
        while (channel.Output.TryRead(out var value))
        {
            var frame = AgentSessionProtocolCodec.DeserializeFrame(value);
            Assert.Equal(1, frame.Sequence);
            Assert.Equal(runtime.Epoch, frame.RuntimeEpoch);
            Assert.NotEqual(Guid.Empty, frame.CorrelationId);
            Assert.Null(frame.ReplayResetCursor);
            var terminal = Assert.IsType<SessionTerminalEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame));
            Assert.Equal("runtime-stopped", terminal.Reason);
            Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal(
                """{"stopped":true,"failed":false}""", terminal.CompletionState);
        }
        admission.SetResult();
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task PublicNotes_RealOwnerLease_NonLastViewerDetach_PreservesOtherViewerAndReceipts()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero));
        await using var owner = await CreatePublicationOwnerAsync(clock);
        await using var runtime = CreatePublicationRuntime(owner);
        await using var first = new PublicationReceiptChannel(
            frame => AgentSessionProtocolCodec.DeserializeFrame(frame).Type == "history-appended");
        await using var second = new PublicationReceiptChannel(
            frame => AgentSessionProtocolCodec.DeserializeFrame(frame).Type == "history-appended");
        await using var firstViewer = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "first", Channel = first,
        });
        await using var secondViewer = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "second", Channel = second,
        });
        var joined = Assert.Single(await ReadFramesAsync(first.Output, 1));
        Assert.Equal(1, joined.Sequence);
        Assert.Equal(2, Assert.IsType<SessionRetentionChangedEvent>(
            AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(joined)).ViewerCount);
        var large = new string('x', (int)(OrderedAgentSessionPublications.ByteLimit / 6) + 1);
        owner.EnqueueSystemNote(large);
        await Task.WhenAll(first.InitialWriteStarted, second.InitialWriteStarted);
        await runtime.DrainPublicationsAsync();
        owner.EnqueueHelpNote("second");
        owner.EnqueueTransientDiagnostic("third");
        var notes = owner.WaitForNotePublicationsAsync();
        var capacity = owner.History.WaitForProjectionCapacityAsync();
        var detaching = firstViewer.DisposeAsync().AsTask();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.HeldReceipt);
        Assert.False(second.HeldReceipt.IsCompleted);
        Assert.False(capacity.IsCompleted);
        Assert.False(notes.IsCompleted);
        Assert.Single(owner.History);
        Assert.Equal(1, runtime.ViewerCount);
        Assert.False(runtime.IsFenced);
        Assert.False(owner.IsTerminal);
        second.AllowInitialWrite();
        await Task.WhenAll(detaching, notes, capacity, second.HeldReceipt);
        await runtime.DrainPublicationsAsync();
        var frames = await ReadFramesAsync(second.Output, 4);
        Assert.Equal(new long[] { 2, 3, 4, 5 }, frames.Select(frame => frame.Sequence));
        Assert.Equal(4, frames.Select(frame => frame.CorrelationId).Distinct().Count());
        var noteIndex = 0;
        foreach (var frame in frames)
        {
            Assert.Equal(runtime.Epoch, frame.RuntimeEpoch);
            Assert.NotEqual(Guid.Empty, frame.CorrelationId);
            Assert.Null(frame.ReplayResetCursor);
            var value = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame);
            if (value is SessionRetentionChangedEvent retention)
            {
                Assert.Equal(1, retention.ViewerCount);
                Assert.False(retention.ContinueInBackground);
            }
            else
            {
                AssertPublicationNote(Assert.IsType<HistoryAppendedEvent>(value).Item,
                    new[] { "diagnostic", "help", "diagnostic" }[noteIndex],
                    new[] { large, "second", "third" }[noteIndex]);
                noteIndex++;
            }
        }
        Assert.Equal(3, noteIndex);
        var snapshot = await runtime.CaptureSnapshotAsync();
        Assert.Equal(3, snapshot.History.Count);
        for (var index = 0; index < 3; index++)
            AssertPublicationNote(snapshot.History[index],
                new[] { "diagnostic", "help", "diagnostic" }[index],
                new[] { large, "second", "third" }[index]);
        Assert.False(first.Output.TryRead(out _));
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicNotes_RealOwnerLease_FailedWriterAndStaleGeneration_PreserveRetainedOwner(bool transportLoss)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero));
        await using var owner = await CreatePublicationOwnerAsync(clock);
        await using var runtime = CreatePublicationRuntime(owner, continueInBackground: true);
        await using var failed = new PublicationReceiptChannel(
            frame => AgentSessionProtocolCodec.DeserializeFrame(frame).Type == "history-appended");
        await using var old = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "replacement", Channel = failed,
        });
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.ViewerCountChanged += count => { if (count == 0) disconnected.TrySetResult(); };
        var large = new string('x', (int)(OrderedAgentSessionPublications.ByteLimit / 6) + 1);
        owner.EnqueueSystemNote(large);
        await failed.InitialWriteStarted;
        await runtime.DrainPublicationsAsync();
        var capacity = owner.History.WaitForProjectionCapacityAsync();
        Assert.False(capacity.IsCompleted);
        var error = new IOException("exact accepted writer failure");
        if (transportLoss)
        {
            await old.MarkTransportLostAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => failed.HeldReceipt);
        }
        else
        {
            failed.FailInitialWrite(error);
            Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => failed.HeldReceipt));
        }
        await disconnected.Task;
        await capacity;
        Assert.False(owner.IsTerminal);
        Assert.False(runtime.IsFenced);
        Assert.True(runtime.ContinueInBackground);
        Assert.Equal(0, runtime.ViewerCount);
        await using var replacementChannel = new DuplexChannel();
        await using var replacement = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "replacement", Channel = replacementChannel,
        });
        await old.ReleaseExplicitlyAsync();
        await old.DisposeAsync();
        replacement.EnsureConnected();
        Assert.Equal(1, runtime.ViewerCount);
        owner.EnqueueHelpNote("second");
        owner.EnqueueTransientDiagnostic("third");
        await owner.WaitForNotePublicationsAsync();
        await runtime.DrainPublicationsAsync();
        var frames = await ReadFramesAsync(replacementChannel.Output, 2);
        Assert.Equal(new long[] { 2, 3 }, frames.Select(frame => frame.Sequence));
        Assert.NotEqual(frames[0].CorrelationId, frames[1].CorrelationId);
        for (var index = 0; index < frames.Length; index++)
        {
            Assert.Equal(runtime.Epoch, frames[index].RuntimeEpoch);
            Assert.NotEqual(Guid.Empty, frames[index].CorrelationId);
            Assert.Null(frames[index].ReplayResetCursor);
            AssertPublicationNote(Assert.IsType<HistoryAppendedEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frames[index])).Item,
                index == 0 ? "help" : "diagnostic", index == 0 ? "second" : "third");
        }
        var snapshot = await runtime.CaptureSnapshotAsync();
        Assert.Equal(3, snapshot.History.Count);
        for (var index = 0; index < 3; index++)
            AssertPublicationNote(snapshot.History[index],
                new[] { "diagnostic", "help", "diagnostic" }[index],
                new[] { large, "second", "third" }[index]);
        Assert.Equal(3, owner.History.Count);
        Assert.False(failed.Output.TryRead(out _));
        Assert.False(owner.IsTerminal);
        Assert.False(runtime.IsFenced);
        Assert.Equal(1, runtime.OwnershipGeneration);
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicNotes_RealOwnerLease_FailedAdmission_PreservesOriginalFaultAndDoesNotMutateHistory(bool foreignCancellation)
    {
        await using var owner = await CreatePublicationOwnerAsync(new FakeTimeProvider());
        var runtime = CreatePublicationRuntime(owner, continueInBackground: true);
        using var foreign = new CancellationTokenSource();
        foreign.Cancel();
        Exception error = foreignCancellation
            ? new OperationCanceledException("foreign serialization cancellation", foreign.Token)
            : new FormatException("exact serialization failure");
        runtime.BeforePublicationSerialization = _ => throw error;
        var publication = runtime.PublishAsync(new SessionRetentionChangedEvent
        {
            ContinueInBackground = true, ViewerCount = 0,
        }).AsTask();
        Assert.Same(error, await Record.ExceptionAsync(() => publication));
        Assert.Same(error, await Record.ExceptionAsync(runtime.DrainPublicationsAsync));
        owner.EnqueueSystemNote("rejected system");
        owner.EnqueueHelpNote("rejected help");
        owner.EnqueueTransientDiagnostic("rejected diagnostic");
        var pending = owner.WaitForNotePublicationsAsync();
        var failure = await Assert.ThrowsAsync<AggregateException>(() => pending);
        Assert.Equal(3, failure.InnerExceptions.Count);
        Assert.All(failure.InnerExceptions, actual => Assert.Same(error, actual));
        Assert.Empty(owner.History);
        Assert.True(publication.IsFaulted || publication.IsCanceled);
        Assert.True(pending.IsFaulted);
        var cleanup = await Assert.ThrowsAsync<AggregateException>(() => runtime.DisposeAsync().AsTask());
        Assert.Contains(cleanup.Flatten().InnerExceptions, actual => ReferenceEquals(error, actual));
        Assert.True(runtime.IsFenced);
        Assert.Empty(owner.History);
        Assert.Throws<ObjectDisposedException>(() => owner.EnqueueHelpNote("rejected after cleanup"));
    }

    private sealed class PublicationReceiptChannel(Func<JsonElement, bool> predicate) : IMessageChannel
    {
        private readonly InitialWriteBlockingChannel inner = new(predicate);
        private readonly TaskCompletionSource<Task> receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ChannelReader<JsonElement> Reader => this.inner.Reader;
        public ChannelWriter<JsonElement> Writer => new ReceiptWriter(this);
        internal ChannelReader<JsonElement> Output => this.inner.Output;
        internal Task InitialWriteStarted => this.inner.InitialWriteStarted;
        internal JsonElement InitialFrame => this.inner.InitialFrame;
        internal Task HeldReceipt => this.receipt.Task.Unwrap();
        internal void AllowInitialWrite() => this.inner.AllowInitialWrite();
        internal void FailInitialWrite(Exception error) => this.inner.FailInitialWrite(error);
        private bool Matches(JsonElement item) => predicate(item);
        public ValueTask DisposeAsync() => this.inner.DisposeAsync();

        private sealed class ReceiptWriter(PublicationReceiptChannel owner) : ChannelWriter<JsonElement>
        {
            public override bool TryComplete(Exception? error = null) => owner.inner.Writer.TryComplete(error);
            public override bool TryWrite(JsonElement item) => owner.inner.Writer.TryWrite(item);
            public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default) =>
                owner.inner.Writer.WaitToWriteAsync(cancellationToken);
            public override ValueTask WriteAsync(JsonElement item, CancellationToken cancellationToken = default)
            {
                var writing = owner.inner.Writer.WriteAsync(item, cancellationToken).AsTask();
                if (owner.Matches(item)) owner.receipt.TrySetResult(writing);
                return new ValueTask(writing);
            }
        }
    }

    private static void AssertPublicationNote(JsonElement actual, string role, string text)
    {
        Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal($$"""
            {"role":"{{role}}","timestamp":"2026-11-19T00:00:00+00:00",
            "contents":[{"$type":"text","text":{{JsonSerializer.Serialize(text)}}}]}
            """, actual);
        var typed = actual.Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!;
        Assert.Equal(role, typed.Role.Value);
        Assert.Equal(text, Assert.IsType<TextContent>(Assert.Single(typed.Contents)).Text);
        Assert.Null(typed.AssistantRunId);
        Assert.Null(typed.DocumentOrigin);
    }

    private static void AssertPublicationSequence(AgentSessionServerFrame[] frames, RuntimeEpoch epoch)
    {
        Assert.Equal(Enumerable.Range(1, frames.Length).Select(value => (long)value), frames.Select(frame => frame.Sequence));
        Assert.Equal(frames.Length, frames.Select(frame => frame.CorrelationId).Distinct().Count());
        foreach (var frame in frames)
        {
            Assert.Equal(epoch, frame.RuntimeEpoch);
            Assert.Equal("history-appended", frame.Type);
            Assert.NotEqual(Guid.Empty, frame.CorrelationId);
            Assert.Null(frame.ReplayResetCursor);
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData("initial", "")]
    [InlineData("initial", "reasoning")]
    [InlineData("history", "")]
    [InlineData("history", "reasoning")]
    [InlineData("running-start", "")]
    [InlineData("running-start", "reasoning")]
    [InlineData("running-update", "")]
    [InlineData("running-update", "reasoning")]
    public async Task ReasoningPayload_ProductionLeaseCapture_FullTypedCodecPreservesOwnedProtectedData(string path, string text)
    {
        await using var owner = await CreatePublicationOwnerAsync(new FakeTimeProvider());
        var source = new TextReasoningContent(text) { ProtectedData = "opaque protected Ω" };
        var message = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [source] };
        if (path == "initial") owner.History.Add(message);
        await using var runtime = CreatePublicationRuntime(owner);
        if (path == "initial")
        {
            source.Text = "mutated";
            source.ProtectedData = "mutated";
            var snapshot = await runtime.CaptureSnapshotAsync();
            var initialFrame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                runtime.Epoch, 1, Guid.Parse("cd873e9c-9e45-48ca-bac1-3368bd12c173"),
                new SessionSnapshotEvent { Snapshot = snapshot });
            var readback = AgentSessionProtocolCodec.DeserializeFrame(AgentSessionProtocolCodec.SerializeFrame(initialFrame));
            AssertReasoning(Assert.Single(Assert.IsType<SessionSnapshotEvent>(
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(readback)).Snapshot.History));
            return;
        }
        await using var channel = new DuplexChannel();
        await using var attachment = runtime.Attach(new AttachRemoteAgentSessionRequest
        {
            AttachmentToken = "reasoning-owner", Channel = channel,
        });
        AgentChatRunningItem? running = null;
        if (path == "running-update")
        {
            running = owner.CreateRunningItem(new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("before")] });
            await runtime.DrainPublicationsAsync();
            await ReadFramesAsync(channel.Output, 2);
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var intercepted = 0;
        runtime.BeforePublicationSerialization = _ =>
        {
            if (Interlocked.Increment(ref intercepted) != 1) return;
            entered.TrySetResult();
            release.Wait();
        };
        try
        {
            if (path == "history") owner.History.Add(message);
            else if (path == "running-start") running = owner.CreateRunningItem(message);
            else owner.UpdateRunningItem(running!, [message]);
            await entered.Task;
            source.Text = "mutated";
            source.ProtectedData = "mutated";
        }
        finally { release.Set(); }
        await runtime.DrainPublicationsAsync();
        var frame = AgentSessionProtocolCodec.DeserializeFrame(
            await channel.Output.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(runtime.Epoch, frame.RuntimeEpoch);
        Assert.True(frame.Sequence > 0);
        Assert.NotEqual(Guid.Empty, frame.CorrelationId);
        Assert.Null(frame.ReplayResetCursor);
        var value = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame);
        AssertReasoning(path switch
        {
            "history" => Assert.IsType<HistoryAppendedEvent>(value).Item,
            "running-start" => Assert.IsType<StreamingStartedEvent>(value).Item,
            _ => Assert.Single(Assert.IsType<StreamingUpdatedEvent>(value).Update.EnumerateArray()),
        });
        var final = await runtime.CaptureSnapshotAsync();
        if (path == "history") AssertReasoning(Assert.Single(final.History));
        else AssertReasoning(Assert.Single(Assert.Single(final.RunningItems).GetProperty("items").EnumerateArray()));

        void AssertReasoning(JsonElement actual)
        {
            Phantom.Workspaces.Llm.Tests.JsonPayloadAssert.Equal($$"""
                {"role":"assistant","contents":[{"$type":"reasoning","text":{{JsonSerializer.Serialize(text)}},"protectedData":"opaque protected Ω"}]}
                """, actual);
            var typed = actual.Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions)!;
            Assert.Equal(ChatRole.Assistant, typed.Role);
            var reasoning = Assert.IsType<TextReasoningContent>(Assert.Single(typed.Contents));
            Assert.Equal(text, reasoning.Text);
            Assert.Equal("opaque protected Ω", reasoning.ProtectedData);
            Assert.Null(reasoning.Annotations);
            Assert.Null(reasoning.AdditionalProperties);
            Assert.Null(reasoning.RawRepresentation);
        }
    }

    private static Task<AgentChat> CreatePublicationOwnerAsync(TimeProvider clock,
        IChatClient? client = null, TimeProvider? disposalClock = null) =>
        AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentSessionId = "session",
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
            TimeProvider = clock,
            ClientOverride = client,
            DisposalTimeProvider = disposalClock ?? TimeProvider.System,
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {"kind":"prompt","name":"owner","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}
                """),
        });

    private static RemoteAgentSessionLease CreatePublicationRuntime(AgentChat owner, bool continueInBackground = false) =>
        new("session", 1, new RuntimeEpoch { Value = Guid.Parse("df837528-711a-4a14-8613-a1f668b2f6d4") },
            owner, continueInBackground, () => Snapshot() with
            {
                Information = owner.Information, Usage = owner.Usage,
                InputQueues = ((IAgentChat)owner).InputQueues.Snapshot,
            });
}
