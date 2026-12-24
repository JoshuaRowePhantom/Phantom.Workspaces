using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.AI;
using Moq;
using Phantom.Workspaces.Data.MongoDB;
using Phantom.Workspaces.Data.MongoDB.Tests;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Llm.SlashCommands;
using Phantom.Workspaces.Services.AgentSessions;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Tests;

public sealed partial class RemoteCanonicalHistoryTests
{
    [AvaloniaFact(Timeout = 30000)]
    public async Task CanonicalOutputIntegrityFailure_ClosesActualFailedRemoteSubscriptionAndOriginalGraph()
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        var fixture = await RootFixture.CreateAsync(durable: true, openControl: async (channel, token) =>
        {
            var raw = await channel.Reader.ReadAsync(token);
            var response = raw.Deserialize<CanonicalReplayControlMessage>(AgentSessionProtocolCodec.Options)
                ?? throw new InvalidDataException("Synthetic control returned no response.");
            return new FailedControlChannel(channel, null, response: JsonSerializer.SerializeToElement(
                response with { Identity = response.Identity with { CommandId = Guid.NewGuid() } },
                AgentSessionProtocolCodec.Options));
        }, recoveryWire: wire, realMain: true);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        Exception? integrityFailure = null;
        try
        {
            var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
            await output.AttachDisplayHistoryAsync(source);
            await output.DisplayHistoryHydrated;
            var original = output.HistorySlots.ToArray();
            var graph = output.GraphRetirement;
            var before = Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume());
            await fixture.ReconnectWithChangesAsync(() =>
            {
                using var owner = AgentChatProjectionBatch.Begin();
                fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("unaccepted")] });
            });
            integrityFailure = await source.Failure;
            Assert.IsType<RemoteAgentProtocolException>(integrityFailure);
            Assert.Same(integrityFailure, await Record.ExceptionAsync(fixture.Remote.DrainCanonicalRecoveryAsync));
            await output.DrainHistoryAsync();
            Assert.Equal(before.Applied, Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied);
            for (var index = 0; index < original.Length; index++)
            {
                Assert.Same(original[index], output.HistorySlots[index]);
                Assert.Same(original[index].Model, output.HistorySlots[index].Model);
                Assert.Same(original[index].Group, output.HistorySlots[index].Group);
            }
            Assert.False(graph.IsCompleted);
            output.Dispose();
            var retired = Assert.IsType<AggregateException>(
                await Record.ExceptionAsync(() => output.HistoryProjectionSettled));
            Assert.All(retired.Flatten().InnerExceptions, error => Assert.Same(integrityFailure, error));
            Assert.True(graph.IsCompletedSuccessfully);
            Assert.Same(graph, output.GraphRetirement);
            Assert.Equal(0, output.PendingBytes);
            Assert.Equal(0, output.PendingRecords);
        }
        finally
        {
            output.Dispose();
            if (integrityFailure is null)
                await fixture.DisposeAsync();
            else
            {
                var retired = Assert.IsType<AggregateException>(
                    await Record.ExceptionAsync(() => fixture.DisposeAsync().AsTask()));
                Assert.All(retired.Flatten().InnerExceptions, error => Assert.Same(integrityFailure, error));
            }
        }
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(1)]
    [InlineData(8)]
    public async Task CanonicalControl_ListenerRetirementCancelsAndJoinsBoundedInFlightAuthorization(int count)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire, realMain: true);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(fixture.Source);
        await output.DisplayHistoryHydrated;
        await fixture.ReconnectWithChangesAsync(() =>
        {
            using var owner = AgentChatProjectionBatch.Begin();
            fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("corrected")] });
        });
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        var previous = Assert.Single(fixture.ControlRequests);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entries = 0;
        var cancellations = 0;
        var reads = 0;
        fixture.Runtime.BeforeCanonicalControlReadAsync = _ =>
        {
            Interlocked.Increment(ref reads);
            return Task.CompletedTask;
        };
        fixture.Authorizer.Setup(value => value.AuthorizeAsync(It.IsAny<TransportPeerIdentity>(),
            It.IsAny<AgentSessionAuthorizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (TransportPeerIdentity _, AgentSessionAuthorizationRequest _, CancellationToken token) =>
            {
                using var registration = token.Register(() =>
                {
                    if (Interlocked.Increment(ref cancellations) == count) cancelled.TrySetResult();
                });
                if (Interlocked.Increment(ref entries) == count) entered.TrySetResult();
                await release.Task;
                return new AgentSessionAuthorizationDecision { IsAllowed = true };
            });
        Task<IAsyncDisposable?> Open()
        {
            var incoming = Channel.CreateBounded<JsonElement>(2);
            var outgoing = Channel.CreateBounded<JsonElement>(2);
            return fixture.ControlListener.OnChannelOpenAsync(JsonSerializer.SerializeToElement(new
            {
                type = "read-agent-canonical-changes",
                request = previous with { Identity = previous.Identity with { CommandId = Guid.NewGuid() } },
            }, AgentSessionProtocolCodec.Options), CreateChannel(incoming.Reader, outgoing.Writer),
                TestContext.Current.CancellationToken);
        }
        var openings = Enumerable.Range(0, count).Select(_ => Open()).ToArray();
        try
        {
            await entered.Task;
            TestContext.Current.TestOutputHelper!.WriteLine("authorization retirement: all intended entries reached");
            if (count == 8)
            {
                TestContext.Current.TestOutputHelper!.WriteLine("authorization retirement: awaiting ninth-open rejection");
                await Assert.ThrowsAsync<RemoteAgentProtocolException>(async () => await Open());
            }
            var retirement = fixture.ControlListener.DisposeAsync().AsTask();
            await cancelled.Task;
            TestContext.Current.TestOutputHelper!.WriteLine("authorization retirement: all intended cancellations observed");
            Assert.False(retirement.IsCompleted);
            Assert.Same(retirement, fixture.ControlListener.DisposeAsync().AsTask());
            Assert.Equal(0, reads);
            release.TrySetResult();
            foreach (var opening in openings)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
            await retirement;
            TestContext.Current.TestOutputHelper!.WriteLine("authorization retirement: listener joined");
            Assert.Equal(0, reads);
            Assert.Equal(0, fixture.ControlListener.ActiveHandleCount);
            TestContext.Current.TestOutputHelper!.WriteLine("authorization retirement: capturing retained graph");
            Assert.Equal(["corrected", "", "last"], (await output.CaptureCanonicalDisplayHistoryAsync())
                .Select(item => string.Concat(item.Contents.OfType<TextContent>().Select(text => text.Text))));
        }
        finally { release.TrySetResult(); }
        output.Dispose();
        TestContext.Current.TestOutputHelper!.WriteLine("authorization retirement: awaiting original output retirement");
        await output.HistoryProjectionSettled;
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalControl_ChannelCleanupFailureIsNeverARecoverableTransportInterruption(bool eof)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        var opens = 0;
        var cleanup = new IOException("synthetic control cleanup failure");
        await using var fixture = await RootFixture.CreateAsync(durable: true, openControl: (channel, _) =>
            Task.FromResult<IMessageChannel>(Interlocked.Increment(ref opens) == 2
                ? new FailedControlChannel(channel, null, cleanup, closeReader: eof) : channel),
            recoveryWire: wire, realMain: true);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(fixture.Source);
        await output.DisplayHistoryHydrated;
        await fixture.ReconnectWithChangesAsync(() =>
        {
            using var owner = AgentChatProjectionBatch.Begin();
            fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("corrected")] });
        });
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        var previous = Assert.Single(fixture.ControlRequests);
        var root = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(fixture.Source);
        var binding = fixture.CurrentBinding();
        Assert.Equal(root.Snapshot, binding.Snapshot);
        Assert.NotNull(binding.RecoveryAuthority);
        Assert.NotNull(binding.QueryRecoveryAuthority);
        var failure = await Assert.ThrowsAsync<RemoteDisplayReadCleanupException>(() =>
            fixture.Client.ReadCanonicalReplayControlAsync(binding, previous.Identity.RuntimeEpoch,
                Assert.IsType<ReadCanonicalDisplayChanges>(previous.Range), TestContext.Current.CancellationToken));
        Assert.Contains(failure.Flatten().InnerExceptions, error => ReferenceEquals(error, cleanup));
        Assert.Equal(eof, failure.Flatten().InnerExceptions.Any(error => error is CanonicalRecoveryInterruptedException));
        Assert.Equal(0, fixture.ControlListener.ActiveHandleCount);
        Assert.False(root.Failure.IsCompleted);
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalControl_CancellationDoesNotMaskIndependentIntegrityFailure(bool unownedCancellation)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire, realMain: true);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(fixture.Source);
        await output.DisplayHistoryHydrated;
        await fixture.ReconnectWithChangesAsync(() =>
        {
            using var owner = AgentChatProjectionBatch.Begin();
            fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("corrected")] });
        });
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        var previous = Assert.Single(fixture.ControlRequests);
        var root = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(fixture.Source);
        var binding = fixture.CurrentBinding();
        Assert.Equal(root.Snapshot, binding.Snapshot);
        Assert.NotNull(binding.RecoveryAuthority);
        Assert.NotNull(binding.QueryRecoveryAuthority);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime.BeforeCanonicalControlReadAsync = async token =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
            if (unownedCancellation)
                throw new OperationCanceledException(new CancellationToken(canceled: true));
            throw new InvalidDataException("synthetic independent canonical integrity failure");
        };
        using var cancellation = new CancellationTokenSource();
        var reading = fixture.Client.ReadCanonicalReplayControlAsync(binding, previous.Identity.RuntimeEpoch,
            Assert.IsType<ReadCanonicalDisplayChanges>(previous.Range), cancellation.Token);
        try
        {
            await entered.Task;
            await cancellation.CancelAsync();
            await cancelled.Task;
            Assert.False(reading.IsCompleted);
            release.TrySetResult();
            var failure = Assert.IsAssignableFrom<RemoteAgentSessionException>(await Record.ExceptionAsync(() => reading));
            Assert.Equal("canonical-read-failed", failure.Code);
            Assert.Equal(0, fixture.ControlListener.ActiveHandleCount);
        }
        finally { release.TrySetResult(); }
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawEofCanonicalCatchup_DrainsOwnedControlBeforeRetryingLastAcknowledgedCursor(bool partialFrame)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opens = 0;
        await using var fixture = await RootFixture.CreateAsync(durable: true, openControl: async (channel, _) =>
        {
            if (Interlocked.Increment(ref opens) != 1) return channel;
            // Otherwise retirement can cancel the first attempt before it takes the read gate,
            // leaving the automatic retry blocked on the gate instead.
            await entered.Task;
            return new FailedControlChannel(channel, partialFrame ? new EndOfStreamException("synthetic EOF") : null);
        }, recoveryWire: wire, realMain: true);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        var original = output.HistorySlots.ToArray();
        var before = Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume());
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var retiredBeforeReplay = wire.RetirementRequests.Count;
        fixture.Runtime.BeforeCanonicalControlReadAsync = async token =>
        {
            if (Interlocked.Increment(ref reads) != 1) return;
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
        };
        try
        {
            await fixture.ReconnectWithChangesAsync(() =>
            {
                using var owner = AgentChatProjectionBatch.Begin();
                fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("corrected")] });
            });
            await entered.Task;
            await cancelled.Task;
            var recovery = fixture.Remote.DrainCanonicalRecoveryAsync();
            var retirement = source.RetireRecoveryAsync();
            Assert.False(recovery.IsCompleted);
            Assert.False(retirement.IsCompleted);
            Assert.Equal(1, reads);
            Assert.Single(fixture.ControlRequests);
            Assert.Equal(retiredBeforeReplay + 1, wire.RetirementRequests.Count);
            // The held read and its authenticated retirement query are distinct actual owners.
            Assert.Equal(2, fixture.ControlListener.ActiveHandleCount);
            Assert.Equal(before.Applied, Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied);
            Assert.False(source.Failure.IsCompleted);
            release.TrySetResult();
            await Assert.ThrowsAsync<CanonicalRecoveryInterruptedException>(() => recovery);
            await retirement;
            Assert.Equal(0, fixture.ControlListener.ActiveHandleCount);
            Assert.False(source.Failure.IsCompleted);
            await fixture.ReconnectWithChangesAsync(() =>
            {
                using var owner = AgentChatProjectionBatch.Begin();
                fixture.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("after EOF")] });
            });
            await fixture.Remote.DrainCanonicalRecoveryAsync();
            await output.DrainHistoryAsync();
            var requests = fixture.ControlRequests.ToArray();
            Assert.Equal(2, requests.Length);
            Assert.Equal(before.Applied, Assert.IsType<ReadCanonicalDisplayChanges>(requests[1].Range).After);
            Assert.NotEqual(requests[0].Identity.CommandId, requests[1].Identity.CommandId);
            Assert.Same(source, fixture.Source);
            Assert.False(source.Failure.IsCompleted);
            Assert.Equal(["corrected", "", "last", "after EOF"],
                (await output.CaptureCanonicalDisplayHistoryAsync()).Select(item =>
                    string.Concat(item.Contents.OfType<TextContent>().Select(text => text.Text))));
            for (var index = 0; index < original.Length; index++)
            {
                Assert.Same(original[index], output.HistorySlots[index]);
                Assert.Same(original[index].Model, output.HistorySlots[index].Model);
                Assert.Same(original[index].Group, output.HistorySlots[index].Group);
            }
        }
        finally { release.TrySetResult(); }
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalOutputRetirement_EarlierFailureStillDrainsOriginalGraphAndPreservesAllErrors(bool readFails)
    {
        await using var fixture = await RootFixture.CreateAsync(durable: true);
        var cleanupFailure = new IOException("synthetic subscription retirement failure");
        var readFailure = readFails ? new IOException("synthetic history read failure") : null;
        FailingRetirementSubscription? subscription = null;
        var source = new ForwardingPresentationSource(async (accept, token, capacity) =>
        {
            var inner = await fixture.Source.SubscribeAsync(accept, token, capacity);
            return subscription = new(inner, cleanupFailure, readFailure);
        });
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(source);
        if (readFailure is not null)
            Assert.Same(readFailure, await Assert.ThrowsAsync<IOException>(() => output.DisplayHistoryHydrated));
        else
            await output.DisplayHistoryHydrated;
        await output.DrainHistoryAsync();
        var originalGraph = output.GraphRetirement;
        Assert.False(originalGraph.IsCompleted);
        if (!readFails)
            Assert.Equal(3, output.HistorySlots.Count);
        output.Dispose();
        var failure = await Record.ExceptionAsync(() => output.HistoryProjectionSettled);
        Assert.NotNull(failure);
        IEnumerable<Exception> errors = failure is AggregateException aggregate ? aggregate.Flatten().InnerExceptions : [failure];
        Assert.Contains(errors, error => ReferenceEquals(error, cleanupFailure));
        if (readFailure is not null)
            Assert.Contains(errors, error => ReferenceEquals(error, readFailure));
        else
            Assert.Same(cleanupFailure, failure);
        Assert.Same(originalGraph, output.GraphRetirement);
        Assert.True(originalGraph.IsCompletedSuccessfully);
        Assert.Equal(1, subscription!.Retirements);
        Assert.Equal(0, output.PendingBytes);
        Assert.Equal(0, output.PendingRecords);
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task CanonicalReplayBeforeGraphBinding_DoesNotAcknowledgeDeferredRowsUntilActualGraphPublication()
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire, realMain: true);
        var source = Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source);
        var original = Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume());
        await fixture.ReconnectWithChangesAsync(() =>
        {
            using var owner = AgentChatProjectionBatch.Begin();
            fixture.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("deferred replay")] });
        });
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gated = new ForwardingPresentationSource(
            async (accept, token, capacity) =>
            {
                var subscription = await source.SubscribeAsync(change =>
                {
                    accept(change);
                    received.TrySetResult();
                }, token, capacity);
                await received.Task.WaitAsync(token);
                subscribed.TrySetResult();
                await release.Task.WaitAsync(token);
                return subscription;
            });
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        var attaching = output.AttachDisplayHistoryAsync(gated);
        try
        {
            await subscribed.Task;
            await output.DrainHistoryAsync();
            Assert.False(attaching.IsCompleted);
            Assert.Equal(original.Applied, Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied);
            release.TrySetResult();
            await attaching;
            await fixture.Remote.DrainCanonicalRecoveryAsync();
            await output.DisplayHistoryHydrated;
            await output.DrainHistoryAsync();
            Assert.Equal(["first", "", "last", "deferred replay"],
                (await output.CaptureCanonicalDisplayHistoryAsync()).Select(item =>
                    string.Concat(item.Contents.OfType<TextContent>().Select(content => content.Text))));
            Assert.Equal(original.Applied.Version + 1,
                Assert.IsType<AgentCanonicalDisplayResume>(source.CaptureResume()).Applied.Version);
        }
        finally { release.TrySetResult(); }
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaTheory(Timeout = 180000)]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "SlowDocker")]
    public async Task RecreatedMongoEpoch_ReplaysUnobservedTransientStructureWithoutReplacingRetainedOwners(bool crossReplayPage)
    {
        var mongo = new IsolatedCanonicalMongoFixture();
        await mongo.InitializeAsync();
        try
        {
            await using var originalStore = new MongoDbAgentPersistenceStore(mongo.Database, mongo.CollectionName);
            await using var replacementStore = new MongoDbAgentPersistenceStore(mongo.Database, mongo.CollectionName);
            await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
            await using var fixture = await RootFixture.CreateAsync(durable: true,
                persistenceStore: originalStore, reopenPersistenceStore: () => replacementStore,
                recoveryWire: wire, realMain: true);
            var source = fixture.Source;
            using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
                new RecordingChatOutputHtmlSink());
            await output.AttachDisplayHistoryAsync(source);
            await output.DisplayHistoryHydrated;
            var original = output.HistorySlots.ToArray();
            Assert.Equal(3, original.Length);
            var originalModels = original.Select(slot => slot.Model).ToArray();
            var originalGroups = original.Select(slot => slot.Group).ToArray();
            var root = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(source);
            var snapshot = root.Snapshot;
            var body = Assert.Single((await root.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }))
                .Messages.SelectMany(row => row.ToolPayloads));
            await fixture.ReplaceEpochWithUnobservedChangesAsync(async history =>
            {
                {
                    using var owner = AgentChatProjectionBatch.Begin();
                    history.Insert(0, new()
                    {
                        Role = ChatRole.Assistant, IsTransient = true,
                        Contents = [new TextContent("volatile private synthetic body")],
                    });
                    history.Insert(1, new() { Role = ChatRole.User, Contents = [new TextContent("durable insertion")] });
                }
                if (crossReplayPage)
                {
                    for (var revision = 2; revision <= 67; revision++)
                    {
                        using (AgentChatProjectionBatch.Begin())
                            history.Replace(0, new()
                            {
                                Role = ChatRole.Assistant, IsTransient = true,
                                Contents = [new TextContent("volatile private revision " + revision)],
                            });
                        await history.WaitForProjectionCapacityAsync();
                    }
                    using var owner = AgentChatProjectionBatch.Begin();
                    history.Move(0, 3);
                }
            }, history => history.Add(new()
            {
                Role = ChatRole.Assistant, Contents = [new TextContent("replacement epoch")],
            }));
            await fixture.Remote.DrainCanonicalRecoveryAsync();
            await output.DrainHistoryAsync();
            Assert.Same(source, fixture.Source);
            Assert.Equal(snapshot, root.Snapshot);
            if (root.Failure.IsCompletedSuccessfully)
                TestContext.Current.TestOutputHelper!.WriteLine((await root.Failure).ToString());
            Assert.False(root.Failure.IsCompleted);
            Assert.Equal(crossReplayPage ? 2 : 1, fixture.ControlRequests.Count);
            Assert.Equal(["durable insertion", "first", "", "last", "replacement epoch"],
                (await output.CaptureCanonicalDisplayHistoryAsync()).Select(item =>
                    string.Concat(item.Contents.OfType<TextContent>().Select(content => content.Text))));
            for (var index = 0; index < original.Length; index++)
            {
                Assert.Same(original[index], output.HistorySlots[index + 1]);
                Assert.Same(originalModels[index], output.HistorySlots[index + 1].Model);
                Assert.Same(originalGroups[index], output.HistorySlots[index + 1].Group);
            }
            var complete = Assert.IsType<FunctionCallContent>(await root.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = snapshot.AgentSessionId, Payload = body,
            }));
            Assert.Equal(new string('x', 8192),
                Assert.IsType<JsonElement>(Assert.Single(complete.Arguments!).Value).GetString());
            output.Dispose();
            await output.HistoryProjectionSettled;
        }
        finally { await mongo.DisposeAsync(); }
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task InterruptedCanonicalCatchup_DrainsOldAttemptAndRetriesLastAcknowledgedCursorIntoSameGraph()
    {
        var diagnostic = TestContext.Current.TestOutputHelper!;
        await using var wire = await CanonicalRecoveryWire.CreateAsync(diagnostic.WriteLine);
        TaskCompletionSource? replacementOpen = null;
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire, realMain: true,
            beforeMainReconnect: () => replacementOpen?.TrySetResult());
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(fixture.Source);
        await output.DisplayHistoryHydrated;
        diagnostic.WriteLine("interrupted recovery: original graph hydrated");
        var root = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(fixture.Source);
        var refusals = new ConcurrentQueue<AgentSessionAttachFailure>();
        fixture.ControlListener.AttachFailed += refusals.Enqueue;
        var original = output.HistorySlots.ToArray();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        fixture.Runtime.BeforeCanonicalControlReadAsync = async token =>
        {
            if (Interlocked.Increment(ref reads) != 1) return;
            diagnostic.WriteLine("interrupted recovery: held server read entered");
            using var registration = token.Register(() =>
            {
                diagnostic.WriteLine("interrupted recovery: server read cancellation acknowledged");
                cancelled.TrySetResult();
            });
            entered.TrySetResult();
            await release.Task;
        };
        try
        {
            await fixture.ReconnectWithChangesAsync(() =>
            {
                using var owner = AgentChatProjectionBatch.Begin();
                fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("corrected")] });
            });
            diagnostic.WriteLine("interrupted recovery: first reconnect complete");
            await entered.Task;
            var oldRecovery = fixture.Remote.DrainCanonicalRecoveryAsync();
            // Prepare the next replay gap before automatic replacement startup; otherwise
            // the helper can disconnect a newly granted intermediate attachment instead.
            replacementOpen = wire.BlockNextMainOpen();
            await fixture.MarkCurrentTransportLostAsync();
            diagnostic.WriteLine("interrupted recovery: second transport loss marked");
            await cancelled.Task;
            Assert.False(oldRecovery.IsCompleted);
            release.TrySetResult();
            diagnostic.WriteLine("interrupted recovery: owned server read released");
            Assert.NotNull(await Record.ExceptionAsync(() => oldRecovery));
            Assert.False(replacementOpen.Task.IsCompleted);
            Assert.Equal(2, fixture.Attachments.Count);
            diagnostic.WriteLine("interrupted recovery: first recovery drained exceptionally");
            Assert.False(root.Failure.IsCompleted);
            Assert.Empty(refusals);
            var originalRequest = Assert.Single(fixture.ControlRequests);
            await fixture.ReconnectWithChangesAsync(() =>
            {
                using var owner = AgentChatProjectionBatch.Begin();
                fixture.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("after interruption")] });
            });
            await fixture.Remote.DrainCanonicalRecoveryAsync();
            await output.DrainHistoryAsync();
            var requests = fixture.ControlRequests.ToArray();
            Assert.Equal(2, requests.Length);
            Assert.Equal(Assert.IsType<ReadCanonicalDisplayChanges>(originalRequest.Range).After,
                Assert.IsType<ReadCanonicalDisplayChanges>(requests[1].Range).After);
            Assert.Equal(originalRequest.Identity.SnapshotId, requests[1].Identity.SnapshotId);
            Assert.NotEqual(originalRequest.Identity.AttachmentGenerationId, requests[1].Identity.AttachmentGenerationId);
            Assert.False(root.Failure.IsCompleted);
            Assert.Empty(refusals);
            Assert.Equal(["corrected", "", "last", "after interruption"],
                (await output.CaptureCanonicalDisplayHistoryAsync()).Select(item =>
                    string.Concat(item.Contents.OfType<TextContent>().Select(content => content.Text))));
            for (var index = 0; index < original.Length; index++)
            {
                Assert.Same(original[index], output.HistorySlots[index]);
                Assert.Same(original[index].Model, output.HistorySlots[index].Model);
                Assert.Same(original[index].Group, output.HistorySlots[index].Group);
            }
        }
        finally
        {
            release.TrySetResult();
            replacementOpen?.TrySetResult();
        }
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaTheory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalReplayControl_ConcurrentRetirementRetainsListenerOwnershipUntilActualReadDrain(bool throughListener)
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire, realMain: true);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(fixture.Source);
        await output.DisplayHistoryHydrated;
        await fixture.ReconnectWithChangesAsync(() =>
        {
            using var owner = AgentChatProjectionBatch.Begin();
            fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("corrected")] });
        });
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        var previous = Assert.Single(fixture.ControlRequests);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime.BeforeCanonicalControlReadAsync = async token =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
        };
        var requests = Channel.CreateBounded<JsonElement>(2);
        var responses = Channel.CreateBounded<JsonElement>(2);
        var channel = CreateChannel(requests.Reader, responses.Writer);
        var opening = JsonSerializer.SerializeToElement(new
        {
            type = "read-agent-canonical-changes",
            request = previous with { Identity = previous.Identity with { CommandId = Guid.NewGuid() } },
        }, AgentSessionProtocolCodec.Options);
        var handle = await fixture.ControlListener.OnChannelOpenAsync(opening, channel,
            TestContext.Current.CancellationToken);
        Assert.NotNull(handle);
        try
        {
            await entered.Task;
            var first = throughListener ? fixture.ControlListener.DisposeAsync().AsTask() : handle.DisposeAsync().AsTask();
            await cancelled.Task;
            var second = throughListener ? fixture.ControlListener.DisposeAsync().AsTask() : handle.DisposeAsync().AsTask();
            Assert.Same(first, second);
            Assert.False(first.IsCompleted);
            Assert.Equal(1, fixture.ControlListener.ActiveHandleCount);
            release.TrySetResult();
            await Task.WhenAll(first, second);
            Assert.Equal(0, fixture.ControlListener.ActiveHandleCount);
            Assert.Equal(["corrected", "", "last"], (await output.CaptureCanonicalDisplayHistoryAsync())
                .Select(item => string.Concat(item.Contents.OfType<TextContent>().Select(text => text.Text))));
        }
        finally
        {
            release.TrySetResult();
            await handle.DisposeAsync();
        }
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task CanonicalReplayControl_CancellationWaitsForOwnedReadAndExplicitServerDrain()
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire, realMain: true);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(fixture.Source);
        await output.DisplayHistoryHydrated;
        await fixture.ReconnectWithChangesAsync(() =>
        {
            using var owner = AgentChatProjectionBatch.Begin();
            fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("corrected")] });
        });
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        var previous = Assert.Single(fixture.ControlRequests);
        var root = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(fixture.Source);
        var binding = fixture.CurrentBinding();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime.BeforeCanonicalControlReadAsync = async token =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
        };
        using var cancellation = new CancellationTokenSource();
        var reading = fixture.Client.ReadCanonicalReplayControlAsync(binding, previous.Identity.RuntimeEpoch,
            Assert.IsType<ReadCanonicalDisplayChanges>(previous.Range), cancellation.Token);
        try
        {
            await entered.Task;
            await cancellation.CancelAsync();
            await cancelled.Task;
            Assert.False(reading.IsCompleted);
            release.TrySetResult();
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
            Assert.Equal(cancellation.Token, failure.CancellationToken);
            Assert.False(root.Failure.IsCompleted);
            Assert.Equal(["corrected", "", "last"], (await output.CaptureCanonicalDisplayHistoryAsync())
                .Select(item => string.Concat(item.Contents.OfType<TextContent>().Select(text => text.Text))));
        }
        finally { release.TrySetResult(); }
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task CanonicalReplayControl_RejectsOtherEpochAttachmentRootAndRevokedAuthority()
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire, realMain: true);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(fixture.Source);
        await output.DisplayHistoryHydrated;
        await fixture.ReconnectWithChangesAsync(() =>
        {
            using var owner = AgentChatProjectionBatch.Begin();
            fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("corrected")] });
        });
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        var valid = Assert.Single(fixture.ControlRequests);
        var resume = Assert.IsType<AgentCanonicalDisplayResume>(valid.Session.CanonicalDisplayResume);
        var differentGeneration = Guid.NewGuid();
        CanonicalReplayControlRequest[] invalid =
        [
            valid with { Identity = valid.Identity with { RuntimeEpoch = new() { Value = Guid.NewGuid() } } },
            valid with
            {
                Identity = valid.Identity with { AttachmentGenerationId = differentGeneration },
                Session = valid.Session with { AttachmentGenerationId = differentGeneration },
            },
            valid with { Identity = valid.Identity with { SnapshotId = "another-capture" } },
            valid with { Identity = valid.Identity with { DisplayGeneration = valid.Identity.DisplayGeneration + 1 } },
            valid with { Identity = valid.Identity with { AllocationId = Guid.NewGuid() } },
            valid with { Session = valid.Session with { AttachmentToken = Guid.NewGuid().ToString("N") } },
            valid with
            {
                Session = valid.Session with
                {
                    AgentSessionId = "another-session",
                    CanonicalDisplayResume = resume with
                    {
                        Snapshot = resume.Snapshot with { AgentSessionId = "another-session" },
                    },
                },
            },
            valid with { Session = valid.Session with { ExpectedOwnershipGeneration = 2 } },
        ];
        var peer = new TransportPeerIdentity
        {
            AuthenticationScheme = "synthetic", StablePeerId = "peer",
            UserEntityId = "11111111-1111-1111-1111-111111111111",
        };
        foreach (var request in invalid)
            await Assert.ThrowsAsync<AgentSessionUnavailableException>(() =>
                fixture.Host.OpenCanonicalReplayControlAsync(peer, request, TestContext.Current.CancellationToken));
        fixture.Authorizer.Setup(value => value.AuthorizeAsync(It.IsAny<TransportPeerIdentity>(),
            It.IsAny<AgentSessionAuthorizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentSessionAuthorizationDecision { IsAllowed = false });
        await Assert.ThrowsAsync<AgentSessionUnavailableException>(() =>
            fixture.Host.OpenCanonicalReplayControlAsync(peer, valid, TestContext.Current.CancellationToken));
        fixture.Authorizer.Verify(value => value.AuthorizeAsync(It.IsAny<TransportPeerIdentity>(),
            It.Is<AgentSessionAuthorizationRequest>(request => request.Operation == AgentSessionAuthorizationOperation.Send),
            It.IsAny<CancellationToken>()), Times.AtLeast(10));
        fixture.Authorizer.Setup(value => value.AuthorizeAsync(It.IsAny<TransportPeerIdentity>(),
            It.IsAny<AgentSessionAuthorizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentSessionAuthorizationDecision { IsAllowed = true });
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task CanonicalReplayControl_CompletesBehindAcknowledgedLiveProjectionPressureWithoutReplacingTheGraph()
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        await this.RunCanonicalControlPressureAsync(wire, realMain: true);
    }

    private async Task RunCanonicalControlPressureAsync(
        CanonicalRecoveryWire? recoveryWire = null, bool partialAckLoss = false, bool realMain = false)
    {
        var diagnostic = TestContext.Current.TestOutputHelper!;
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: recoveryWire, realMain: realMain);
        diagnostic.WriteLine("control pressure: fixture ready");
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(fixture.Source);
        await output.DisplayHistoryHydrated;
        diagnostic.WriteLine("control pressure: original graph hydrated");
        var original = output.HistorySlots.ToArray();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loseControl = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverReads = 0;
        var clientReads = 0;
        if (partialAckLoss)
        {
            recoveryWire!.WrapOpened = async (request, channel) =>
            {
                if (request.GetProperty("type").GetString() == "read-agent-canonical-changes" &&
                    Interlocked.Increment(ref clientReads) == 2)
                {
                    await entered.Task;
                    await loseControl.Task;
                    recoveryWire.AbortControl(request.GetProperty(MessageChannelRecoveryTicket.RequestProperty)
                        .Deserialize<MessageChannelRecoveryTicket>()!);
                }
                return channel;
            };
        }
        var pressure = new TaskCompletionSource<(int Frames, long Bytes)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var admissionBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalApplication = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgementGate = new object();
        Task? pendingAdmission = null;
        var byteGateReached = false;
        fixture.Client.FaultObservations = new();
        fixture.Client.ApplicationReceiptObservations = new();
        fixture.Client.FrameReceived += (_, frame) =>
        {
            diagnostic.WriteLine($"control pressure: frame admitted {frame.Type}, sequence {frame.Sequence}");
            var application = fixture.Client.ApplicationReceiptObservations.Last().Receipt;
            _ = application.ContinueWith(task =>
            {
                diagnostic.WriteLine($"control pressure: application {frame.Sequence} {task.Status}");
                if (task.Exception is { } failure)
                    diagnostic.WriteLine(failure.ToString());
            }, TaskScheduler.Default);
            if (frame.Type == "display-history-changed" &&
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is DisplayHistoryChangedEvent change &&
                change.Rows.Any(row => row.Projection.Deserialize<AgentDisplayHistoryMessage>(
                    AIJsonUtilities.DefaultOptions)!.Message.Text == "after held publication"))
                finalApplication.TrySetResult(fixture.Client.ApplicationReceiptObservations.Last().Receipt);
        };
        fixture.Runtime.BeforeCanonicalControlReadAsync = async token =>
        {
            if (partialAckLoss && Interlocked.Increment(ref serverReads) != 2) return;
            using var registration = token.Register(() => readCancelled.TrySetResult());
            diagnostic.WriteLine("control pressure: independent server read entered");
            entered.TrySetResult();
            await release.Task;
        };
        fixture.Remote.FrameAdmissionBackpressureObserved = admission =>
        {
            lock (acknowledgementGate)
            {
                pendingAdmission = admission;
                if (byteGateReached && !admission.IsCompleted) admissionBlocked.TrySetResult();
            }
        };
        fixture.Remote.CanonicalRecoveryBackpressureObserved = (frames, bytes) =>
        {
            lock (acknowledgementGate)
            {
                byteGateReached = true;
                pressure.TrySetResult((frames, bytes));
                if (pendingAdmission is { IsCompleted: false }) admissionBlocked.TrySetResult();
            }
        };
        CheckpointingRootWriter? heldWriter = null;
        var prefix = partialAckLoss ? Enumerable.Range(0, 66).Select(index => $"before loss {index}").ToArray() : [];
        AgentCanonicalHistoryCursor? partialCursor = null;
        RenderSlot[]? partialOwners = null;
        try
        {
            diagnostic.WriteLine("control pressure: starting reconnect");
            void CorrectOriginal()
            {
                using var owner = AgentChatProjectionBatch.Begin();
                fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("corrected")] });
            }
            if (partialAckLoss)
                await fixture.ReconnectWithAsyncChangesAsync(async () =>
                {
                    CorrectOriginal();
                    foreach (var text in prefix) await AddOwnerMessageAsync(text);
                });
            else await fixture.ReconnectWithChangesAsync(CorrectOriginal);
            diagnostic.WriteLine("control pressure: reconnect ready");
            await entered.Task;
            if (partialAckLoss)
            {
                var requests = fixture.ControlRequests.ToArray();
                Assert.Equal(2, requests.Length);
                partialCursor = Assert.IsType<AgentCanonicalDisplayResume>(
                    Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source).CaptureResume()).Applied;
                Assert.Equal(partialCursor, Assert.IsType<ReadCanonicalDisplayChanges>(requests[1].Range).After);
                Assert.True(partialCursor.Version > Assert.IsType<ReadCanonicalDisplayChanges>(requests[0].Range).After.Version);
                Assert.True(partialCursor.Version < Assert.IsType<ReadCanonicalDisplayChanges>(requests[1].Range).Through.Version);
                partialOwners = output.HistorySlots.ToArray();
            }
            diagnostic.WriteLine("control pressure: held replay acknowledged");
            var first = new string('a', 2_200_000);
            var second = new string('b', 2_200_000);
            await AddOwnerMessageAsync(first);
            await AddOwnerMessageAsync(second);
            var blocked = await pressure.Task;
            diagnostic.WriteLine($"control pressure: retained byte gate {blocked.Frames}/{blocked.Bytes}");
            Assert.Equal(2, blocked.Frames);
            Assert.InRange(blocked.Bytes, 4 * 1024 * 1024, 6 * 1024 * 1024);
            Assert.False(fixture.Remote.DrainCanonicalRecoveryAsync().IsCompleted);
            if (!partialAckLoss) Assert.Equal(3, output.HistorySlots.Count);
            else Assert.Equal(partialOwners!.Length, output.HistorySlots.Count);
            var suffix = Enumerable.Range(0, 32).Select(index => $"after pressure {index}").ToArray();
            foreach (var text in suffix)
                await AddOwnerMessageAsync(text);
            await admissionBlocked.Task;
            diagnostic.WriteLine("control pressure: client frame admission blocked");
            Assert.False(fixture.Remote.DrainCanonicalRecoveryAsync().IsCompleted);
            await fixture.History.WaitForProjectionTurnAsync(TestContext.Current.CancellationToken);
            heldWriter = fixture.CurrentWriter();
            heldWriter.HoldWrites = true;
            using (AgentChatProjectionBatch.Begin())
                fixture.History.Add(new()
            {
                Role = ChatRole.Assistant, Contents = [new TextContent("after held publication")],
            });
            await heldWriter.WriteBlocked.Task;
            diagnostic.WriteLine("control pressure: session publication write blocked");
            if (partialAckLoss)
            {
                loseControl.TrySetResult();
                await readCancelled.Task;
                Assert.False(fixture.Remote.DrainCanonicalRecoveryAsync().IsCompleted);
                Assert.Equal(partialCursor, Assert.IsType<AgentCanonicalDisplayResume>(
                    Assert.IsType<RemoteAgentChatPresentationSource>(fixture.Source).CaptureResume()).Applied);
            }
            release.TrySetResult();
            await fixture.Remote.DrainCanonicalRecoveryAsync();
            diagnostic.WriteLine("control pressure: original canonical frontier recovered");
            Assert.False(heldWriter.ReleaseWrites.Task.IsCompleted);
            heldWriter.ReleaseWrites.TrySetResult();
            await (await finalApplication.Task);
            await output.DrainHistoryAsync();
            var displayed = (await output.CaptureCanonicalDisplayHistoryAsync()).Select(item =>
                string.Concat(item.Contents.OfType<TextContent>().Select(content => content.Text))).ToArray();
            if (!partialAckLoss)
                Assert.Equal(new[] { "corrected", "", "last", first, second }.Concat(suffix)
                    .Append("after held publication"),
                    displayed);
            else
            {
                Assert.Equal(new[] { "corrected", "", "last" }.Concat(prefix).Concat([first, second])
                    .Concat(suffix).Append("after held publication"), displayed);
                var requests = fixture.ControlRequests.ToArray();
                Assert.Equal(3, requests.Length);
                Assert.Equal(partialCursor, Assert.IsType<ReadCanonicalDisplayChanges>(requests[2].Range).After);
                Assert.NotEqual(requests[1].Identity.CommandId, requests[2].Identity.CommandId);
                Assert.Equal(requests[1].Identity.AttachmentGenerationId, requests[2].Identity.AttachmentGenerationId);
                for (var index = 0; index < partialOwners!.Length; index++)
                {
                    Assert.Same(partialOwners[index], output.HistorySlots[index]);
                    Assert.Same(partialOwners[index].Model, output.HistorySlots[index].Model);
                    Assert.Same(partialOwners[index].Group, output.HistorySlots[index].Group);
                }
            }
            for (var index = 0; index < original.Length; index++)
            {
                Assert.Same(original[index], output.HistorySlots[index]);
                Assert.Same(original[index].Model, output.HistorySlots[index].Model);
                Assert.Same(original[index].Group, output.HistorySlots[index].Group);
            }
            Assert.NotEmpty(fixture.ControlRequests);
            Assert.All(fixture.ControlRequests, request =>
            {
                Assert.NotEqual(Guid.Empty, request.Identity.AttachmentGenerationId);
                Assert.Equal(request.Session.AttachmentGenerationId, request.Identity.AttachmentGenerationId);
                Assert.Equal(fixture.Runtime.Epoch, request.Identity.RuntimeEpoch);
            });
            Assert.DoesNotContain(fixture.Commands,
                command => command is DisplayHistoryCommand { Operation: DisplayHistoryOperation.Changes });
            await fixture.Remote.InterruptAsync();
            fixture.Chat.Verify(chat => chat.InterruptAsync(It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            loseControl.TrySetResult();
            release.TrySetResult();
            heldWriter?.ReleaseWrites.TrySetResult();
        }
        output.Dispose();
        await output.HistoryProjectionSettled;

        async Task AddOwnerMessageAsync(string text)
        {
            await fixture.History.WaitForProjectionTurnAsync(TestContext.Current.CancellationToken);
            using var owner = AgentChatProjectionBatch.Begin();
            fixture.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent(text)] });
        }
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task DurableCatchup_AdoptsTheExactDisconnectedRunningOwnerWithFinalTokensAndLazyCompleteBody()
    {
        var diagnostic = TestContext.Current.TestOutputHelper!;
        await using var wire = await CanonicalRecoveryWire.CreateAsync(message => diagnostic.WriteLine(message));
        var owner = new AgentChatRunningItem();
        owner.Items.Add(new()
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent("running-call", "synthetic",
                new Dictionary<string, object?> { ["complete"] = new string('p', 8192) })],
        });
        await using var fixture = await RootFixture.CreateAsync(durable: true, activeOwner: owner, recoveryWire: wire);
        var source = fixture.Source;
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        await output.DrainHistoryAsync();
        var retainedOwner = Assert.Single(fixture.Remote.RunningItems);
        var retained = Assert.Single(Assert.Single(output.RunningModels).MessageSlots);
        var model = retained.Model;
        var group = retained.Group;
        await fixture.ReconnectWithChangesAsync(() =>
        {
            using var batch = AgentChatProjectionBatch.Begin();
            fixture.RunningOperations.Update(owner, [new()
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("running-call", "synthetic",
                    new Dictionary<string, object?> { ["complete"] = new string('f', 16384) })],
            }]);
            var sealedSnapshot = fixture.RunningOperations.CapturePromotionSnapshot(owner);
            fixture.History.AddPromoted(sealedSnapshot.Items.ToArray(), sealedSnapshot.Promotions, terminalTransfer: true);
            fixture.RunningOperations.Remove(owner);
        });
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        await output.DrainHistoryAsync();
        Assert.Empty(fixture.Remote.RunningItems);
        Assert.Empty(output.RunningModels);
        Assert.Same(retained, output.HistorySlots[^1]);
        Assert.Same(model, output.HistorySlots[^1].Model);
        Assert.Same(group, output.HistorySlots[^1].Group);
        Assert.Equal(owner.PresentationOwnerId, retainedOwner.PresentationOwnerId);
        var final = (await output.CaptureCanonicalDisplayHistoryAsync())[^1];
        var call = Assert.IsType<FunctionCallContent>(Assert.Single(final.Contents));
        var reference = Assert.IsType<AgentDisplayToolPayloadReference>(
            AgentDisplayHistorySerialization.LazyPayloadReference(call));
        var root = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(source);
        var complete = Assert.IsType<FunctionCallContent>(await root.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = root.Snapshot.AgentSessionId, Payload = reference,
        }));
        Assert.Equal(new string('f', 16384),
            Assert.IsType<JsonElement>(Assert.Single(complete.Arguments!).Value).GetString());
        Assert.Equal(JsonSerializer.Serialize<AIContent>(owner.Items[0].Contents[0], AIJsonUtilities.DefaultOptions),
            JsonSerializer.Serialize<AIContent>(complete, AIJsonUtilities.DefaultOptions));
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task PublishedEpochReplacement_ReopensDurableCutsIntoTheSameEditorAndKeepsOldBodyRevisions()
    {
        await using var wire = await CanonicalRecoveryWire.CreateAsync(TestContext.Current.TestOutputHelper!.WriteLine);
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire, realMain: true);
        var source = fixture.Source;
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        var root = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(source);
        var snapshot = root.Snapshot;
        var original = output.HistorySlots.ToArray();
        var oldBody = Assert.Single((await root.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }))
            .Messages.SelectMany(row => row.ToolPayloads));
        await fixture.ReplaceEpochAsync(history =>
        {
            history.Replace(1, new()
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("call", "synthetic",
                    new Dictionary<string, object?> { ["complete"] = "revision two" })],
            });
            history.Insert(0, new() { Role = ChatRole.User, Contents = [new TextContent("new prefix")] });
            history.Move(3, 1);
        });
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        await output.DrainHistoryAsync();
        Assert.Same(source, fixture.Source);
        Assert.Equal(snapshot, root.Snapshot);
        Assert.False(root.Failure.IsCompleted, root.Failure.IsCompletedSuccessfully
            ? (await root.Failure).ToString() : null);
        Assert.Equal(["new prefix", "last", "first", ""], (await output.CaptureCanonicalDisplayHistoryAsync())
            .Select(row => string.Concat(row.Contents.OfType<TextContent>().Select(text => text.Text))));
        Assert.Same(original[0], output.HistorySlots[2]);
        Assert.Same(original[0].Model, output.HistorySlots[2].Model);
        Assert.Same(original[0].Group, output.HistorySlots[2].Group);
        Assert.Same(original[1], output.HistorySlots[3]);
        Assert.Same(original[1].Model, output.HistorySlots[3].Model);
        Assert.Same(original[1].Group, output.HistorySlots[3].Group);
        var firstBody = Assert.IsType<FunctionCallContent>(await root.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = snapshot.AgentSessionId, Payload = oldBody,
        }));
        Assert.Equal(new string('x', 8192),
            Assert.IsType<JsonElement>(Assert.Single(firstBody.Arguments!).Value).GetString());
        var secondBody = Assert.IsType<FunctionCallContent>(await root.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = snapshot.AgentSessionId, Payload = oldBody with { Revision = 2 },
        }));
        Assert.Equal("revision two", Assert.IsType<JsonElement>(Assert.Single(secondBody.Arguments!).Value).GetString());
        await fixture.ReplaceEpochAsync(history =>
            history.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("next epoch")] }));
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        await output.DrainHistoryAsync();
        Assert.Same(source, fixture.Source);
        Assert.Same(original[0], output.HistorySlots[2]);
        Assert.Same(original[1], output.HistorySlots[3]);
        Assert.Equal(["new prefix", "last", "first", "", "next epoch"],
            (await output.CaptureCanonicalDisplayHistoryAsync()).Select(row =>
                string.Concat(row.Contents.OfType<TextContent>().Select(text => text.Text))));
        Assert.Equal(["first", "", "last"], (await root.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }))
            .Messages.Select(row => row.Message.Text));
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task ReplayGap_DurableStructuralCatchupKeepsTheOriginalGraphSlotsAndOldToolRevision()
    {
        var diagnostic = TestContext.Current.TestOutputHelper!;
        diagnostic.WriteLine("durable recovery: creating fixture");
        await using var wire = await CanonicalRecoveryWire.CreateAsync(message => diagnostic.WriteLine(message));
        await using var fixture = await RootFixture.CreateAsync(durable: true, recoveryWire: wire);
        diagnostic.WriteLine("durable recovery: fixture ready");
        var source = fixture.Source;
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        diagnostic.WriteLine("durable recovery: original graph hydrated");
        _ = output.HistoryProjectionSettled.ContinueWith(task =>
            diagnostic.WriteLine($"durable recovery: output settled {task.Status}; failure {task.Exception}"),
            TaskScheduler.Default);
        var root = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(source);
        var snapshot = root.Snapshot;
        Assert.NotNull(snapshot.CanonicalCursor);
        var original = output.HistorySlots.ToArray();
        var body = Assert.Single((await root.ReadDisplayHistoryAsync(new() { Snapshot = snapshot }))
            .Messages.SelectMany(row => row.ToolPayloads));
        await fixture.ReconnectWithChangesAsync(() =>
        {
            fixture.History.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("first updated")] });
            fixture.History.Insert(1, new() { Role = ChatRole.Assistant, Contents = [new TextContent("inserted")] });
            fixture.History.Move(0, 3);
            fixture.History.RemoveAt(2);
        });
        diagnostic.WriteLine("durable recovery: reconnect ready");
        await fixture.Remote.DrainCanonicalRecoveryAsync();
        diagnostic.WriteLine("durable recovery: graph frontier acknowledged");
        await output.DrainHistoryAsync();
        Assert.Same(source, fixture.Source);
        Assert.Equal(snapshot, root.Snapshot);
        Assert.False(root.Failure.IsCompleted);
        Assert.Equal(["inserted", "", "first updated"], (await output.CaptureCanonicalDisplayHistoryAsync())
            .Select(row => string.Concat(row.Contents.OfType<TextContent>().Select(text => text.Text))));
        Assert.Same(original[0], output.HistorySlots[2]);
        Assert.Same(original[0].Model, output.HistorySlots[2].Model);
        Assert.Same(original[0].Group, output.HistorySlots[2].Group);
        Assert.Same(original[1], output.HistorySlots[1]);
        Assert.Same(original[1].Model, output.HistorySlots[1].Model);
        Assert.Same(original[1].Group, output.HistorySlots[1].Group);
        var complete = Assert.IsType<FunctionCallContent>(await root.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = snapshot.AgentSessionId, Payload = body,
        }));
        Assert.Equal(new string('x', 8192),
            Assert.IsType<JsonElement>(Assert.Single(complete.Arguments!).Value).GetString());
        await fixture.Remote.InterruptAsync();
        fixture.Chat.Verify(chat => chat.InterruptAsync(It.IsAny<CancellationToken>()), Times.Once);
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task ReplayGap_UnchangedCanonicalCutRetainsEditorSlotsAndBodyLeaseAcrossReconnect()
    {
        await using var fixture = await RootFixture.CreateAsync();
        var source = fixture.Source;
        var root = Assert.IsAssignableFrom<IAgentChatPresentationSubscription>(source);
        using var output = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await output.AttachDisplayHistoryAsync(source);
        await output.DisplayHistoryHydrated;
        var snapshot = root.Snapshot;
        var retained = output.HistorySlots.ToArray();
        Assert.NotEmpty(retained);
        var page = await root.ReadDisplayHistoryAsync(new() { Snapshot = snapshot });
        var payload = Assert.Single(page.Messages.SelectMany(row => row.ToolPayloads));
        var held = fixture.Store.HoldRead(body: true);
        var oldRead = root.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = snapshot.AgentSessionId, Payload = payload,
        }).AsTask();
        await held.Entered.Task;
        try
        {
            await fixture.ReconnectAcrossReplayGapAsync();
            await Assert.ThrowsAsync<RemoteAgentProtocolException>(() => oldRead);
            Assert.False(held.Completed.Task.IsCompleted);
            Assert.Same(source, fixture.Source);
            Assert.Equal(snapshot, root.Snapshot);
            Assert.False(root.Failure.IsCompleted);
            await output.DrainHistoryAsync();
            Assert.Equal(retained.Length, output.HistorySlots.Count);
            for (var index = 0; index < retained.Length; index++)
            {
                Assert.Same(retained[index], output.HistorySlots[index]);
                Assert.Same(retained[index].Model, output.HistorySlots[index].Model);
                Assert.Same(retained[index].Group, output.HistorySlots[index].Group);
            }
            Assert.Equal(["first", "", "last"], (await output.CaptureCanonicalDisplayHistoryAsync())
                .Select(row => string.Concat(row.Contents.OfType<TextContent>().Select(text => text.Text))));
            var complete = Assert.IsType<FunctionCallContent>(await root.ReadDisplayToolPayloadAsync(new()
            {
                AgentSessionId = snapshot.AgentSessionId, Payload = payload,
            }));
            var argument = Assert.IsType<JsonElement>(Assert.Single(complete.Arguments!).Value);
            Assert.Equal(JsonValueKind.String, argument.ValueKind);
            Assert.Equal(new string('x', 8192), argument.GetString());
            Assert.Equal(JsonSerializer.Serialize<AIContent>(
                new FunctionCallContent("call", "synthetic",
                    new Dictionary<string, object?> { ["complete"] = new string('x', 8192) }),
                AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize<AIContent>(complete, AIJsonUtilities.DefaultOptions));
            await fixture.Remote.InterruptAsync();
            fixture.Chat.Verify(chat => chat.InterruptAsync(It.IsAny<CancellationToken>()), Times.Once);
            Assert.DoesNotContain(fixture.Commands, command => command is ReleaseDisplayRootCommand);
            Assert.False(fixture.Runtime.IsFenced);
            fixture.Runtime.BeforeDisplayPublication = () => throw new InvalidOperationException("Synthetic root failure.");
            fixture.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("failure trigger")] });
            var failure = await root.Failure;
            Assert.IsType<RemoteAgentProtocolException>(failure);
            Assert.Equal("Canonical history publication failed (InvalidOperationException).", failure.Message);
        }
        finally
        {
            held.ReleaseRead.TrySetResult();
            held.ReleaseCleanup.TrySetResult();
        }
        await held.Completed.Task;
        output.Dispose();
        await output.HistoryProjectionSettled;
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task ReplayGap_EqualFinalHistoryDoesNotProveAnUnchangedCanonicalCut()
    {
        await using var fixture = await RootFixture.CreateAsync();
        var source = fixture.Source;
        await using var root = await source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
        fixture.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("temporary")] });
        fixture.History.RemoveAt(fixture.History.Count - 1);
        await fixture.Remote.InterruptAsync();
        await fixture.ReconnectAcrossReplayGapAsync();
        var failure = await root.Failure;
        Assert.IsType<RemoteAgentProtocolException>(failure);
        Assert.Equal("Canonical replay coverage was replaced; the retained display remains incomplete.", failure.Message);
        Assert.False(fixture.Runtime.IsFenced);
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task ClosedEditor_ReopenedEditorOnSameRuntimeGetsFreshRootAndCompleteOrdinaryCatalogue()
    {
        await using var fixture = await RootFixture.CreateAsync();
        var source = fixture.Source;
        using var first = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await first.AttachDisplayHistoryAsync(source);
        await first.DisplayHistoryHydrated;
        Assert.Equal(3, (await first.CaptureCanonicalDisplayHistoryAsync()).Length);
        first.Dispose();
        await first.HistoryProjectionSettled;
        fixture.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("while closed")] });
        using var second = new ChatOutputHtmlModel([], fixture.Remote.RunningItems, () => false,
            new RecordingChatOutputHtmlSink());
        await second.AttachDisplayHistoryAsync(source);
        await second.InitialDisplayReady;
        await second.DisplayHistoryHydrated;
        var complete = await second.CaptureCanonicalDisplayHistoryAsync();
        Assert.Equal(["first", "", "last", "while closed"],
            complete.Select(row => string.Concat(row.Contents.OfType<TextContent>().Select(text => text.Text))));
        Assert.Equal(0, fixture.Store.BodyReads);
        Assert.Same(source, fixture.Source);
        await fixture.Remote.InterruptAsync();
        Assert.False(fixture.Runtime.IsFenced);
        second.Dispose();
        await second.HistoryProjectionSettled;
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task RepeatedRoot_RecentReadsAndInputDoNotWaitForOldRootDrainOrStaleRelease()
    {
        await using var fixture = await RootFixture.CreateAsync();
        var source = fixture.Source;
        var first = await source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
        var page = await first.ReadDisplayHistoryAsync(new() { Snapshot = first.Snapshot });
        var payload = Assert.Single(page.Messages.SelectMany(row => row.ToolPayloads));
        var held = fixture.Store.HoldRead(body: true);
        var read = first.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = first.Snapshot.AgentSessionId, Payload = payload,
        }).AsTask();
        await held.Entered.Task;
        var retirement = first.DisposeAsync().AsTask();
        await held.Cancelled.Task;
        Task<bool>? staleRelease = null;
        IAgentChatPresentationSubscription? second = null;
        try
        {
            Assert.False(retirement.IsCompleted);
            var live = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            second = await source.SubscribeAsync(change =>
            {
                if (change.Rows.Any(row => row.Item.Contents.OfType<TextContent>().Any(text => text.Text == "live")))
                    live.TrySetResult();
            }, TestContext.Current.CancellationToken);
            Assert.NotEqual(first.Snapshot.SnapshotId, second.Snapshot.SnapshotId);
            Assert.Same(source, fixture.Remote.GetService(typeof(IAgentChatPresentationSource)));
            var recent = await second.ReadDisplayHistoryAsync(new() { Snapshot = second.Snapshot });
            Assert.Equal(["first", "", "last"], recent.Messages.Select(row => row.Message.Text));
            await fixture.Remote.InterruptAsync();
            fixture.Chat.Verify(chat => chat.InterruptAsync(It.IsAny<CancellationToken>()), Times.Once);
            fixture.History.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("live")] });
            await live.Task;
            staleRelease = fixture.Client.ReleaseDisplayRootAsync(0, Guid.Empty, fixture.Client.DisplayRuntimeEpoch);
            Assert.False(staleRelease.IsCompleted);
            Assert.False(retirement.IsCompleted);
            Assert.False(fixture.Runtime.IsFenced);
            Assert.Equal(3, (await second.ReadDisplayHistoryAsync(new() { Snapshot = second.Snapshot })).Messages.Length);
        }
        finally { held.ReleaseCleanup.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        await retirement;
        Assert.NotNull(staleRelease);
        await staleRelease;
        Assert.True(held.Completed.Task.IsCompletedSuccessfully);
        Assert.NotNull(second);
        await using (second)
        {
            await fixture.Client.ReleaseDisplayRootAsync(0, Guid.Empty, fixture.Client.DisplayRuntimeEpoch);
            Assert.Equal(3, (await second.ReadDisplayHistoryAsync(new() { Snapshot = second.Snapshot })).Messages.Length);
        }
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task CancelledUnknownAllocation_RetiresItsTicketBeforeUnreleasedCaptureCanPublish()
    {
        await using var fixture = await RootFixture.CreateAsync();
        var source = fixture.Source;
        await (await source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken)).DisposeAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime.BeforeDisplayRootCaptureAsync = () =>
        {
            entered.TrySetResult();
            return release.Task;
        };
        using var cancellation = new CancellationTokenSource();
        var abandoned = source.SubscribeAsync(_ => { }, cancellation.Token);
        await entered.Task;
        var allocation = fixture.Commands.OfType<AcquireHistoryProjectionCommand>().Last();
        try
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
            Assert.False(release.Task.IsCompleted);
            fixture.Runtime.BeforeDisplayRootCaptureAsync = null;
            await using var next = await source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
            Assert.Equal(3, (await next.ReadDisplayHistoryAsync(new() { Snapshot = next.Snapshot })).Messages.Length);
            await Assert.ThrowsAsync<RemoteAgentSessionException>(() => fixture.Client.AcquireDisplayRootAsync(
                allocation.DisplayGeneration, allocation.AllocationId, allocation.RuntimeEpoch, CancellationToken.None));
            await fixture.Client.ReleaseDisplayRootAsync(allocation.DisplayGeneration,
                allocation.AllocationId, allocation.RuntimeEpoch);
            Assert.Equal(3, (await next.ReadDisplayHistoryAsync(new() { Snapshot = next.Snapshot })).Messages.Length);
            Assert.False(fixture.Runtime.IsFenced);
        }
        finally { release.TrySetResult(); }
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task ReleaseBeforeAllocationAdmission_TombstonesOnlyThatGeneration()
    {
        await using var fixture = await RootFixture.CreateAsync();
        await (await fixture.Source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken)).DisposeAsync();
        var allocation = fixture.Client.AllocateDisplayRoot();
        await fixture.Client.ReleaseDisplayRootAsync(allocation.Generation, allocation.Allocation, allocation.Epoch);
        await Assert.ThrowsAsync<RemoteAgentSessionException>(() => fixture.Client.AcquireDisplayRootAsync(
            allocation.Generation, allocation.Allocation, allocation.Epoch, CancellationToken.None));
        await using var next = await fixture.Source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
        Assert.Equal(3, (await next.ReadDisplayHistoryAsync(new() { Snapshot = next.Snapshot })).Messages.Length);
        await fixture.Client.ReleaseDisplayRootAsync(allocation.Generation, allocation.Allocation, allocation.Epoch);
        Assert.Equal(3, (await next.ReadDisplayHistoryAsync(new() { Snapshot = next.Snapshot })).Messages.Length);
    }

    [AvaloniaFact(Timeout = 30000)]
    public async Task LostAllocationAcknowledgement_DescriptorAdmitsConsumerAndRetirementCleansExactTicket()
    {
        await using var fixture = await RootFixture.CreateAsync();
        await (await fixture.Source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken)).DisposeAsync();
        fixture.Writer.CheckpointNextAllocationAcknowledgement = true;
        var root = await fixture.Source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
        await fixture.Writer.Checkpointed.Task;
        Assert.Equal(3, (await root.ReadDisplayHistoryAsync(new() { Snapshot = root.Snapshot })).Messages.Length);
        await root.DisposeAsync();
        await using var next = await fixture.Source.SubscribeAsync(_ => { }, TestContext.Current.CancellationToken);
        Assert.NotEqual(root.Snapshot.SnapshotId, next.Snapshot.SnapshotId);
        Assert.Equal(3, (await next.ReadDisplayHistoryAsync(new() { Snapshot = next.Snapshot })).Messages.Length);
        Assert.False(fixture.Runtime.IsFenced);
    }

    private sealed class CheckpointingRootWriter(ChannelWriter<JsonElement> inner,
        ConcurrentQueue<AgentSessionCommand> commands) : ChannelWriter<JsonElement>
    {
        internal volatile bool HoldWrites;
        internal TaskCompletionSource WriteBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseWrites { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool CheckpointNextAllocationAcknowledgement { get; set; }
        internal TaskCompletionSource Checkpointed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool TryComplete(Exception? error = null) => inner.TryComplete(error);
        public override async ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
        {
            if (this.HoldWrites)
            {
                this.WriteBlocked.TrySetResult();
                await this.ReleaseWrites.Task.WaitAsync(cancellationToken);
                this.HoldWrites = false;
            }
            return await inner.WaitToWriteAsync(cancellationToken);
        }
        public override bool TryWrite(JsonElement item)
        {
            if (this.HoldWrites) return false;
            var frame = AgentSessionProtocolCodec.DeserializeFrame(item);
            if (this.CheckpointNextAllocationAcknowledgement && frame.Type == "command-completed" &&
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is CommandCompletedEvent completed &&
                commands.OfType<AcquireHistoryProjectionCommand>().Any(command => command.CommandId == completed.CommandId))
            {
                // A reconnect replay preserves sequence coverage, not a lost private result.
                var checkpoint = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                    frame.RuntimeEpoch, frame.Sequence, frame.CorrelationId, new ProjectionCheckpointEvent())
                    with { MainDelivery = frame.MainDelivery };
                if (!inner.TryWrite(AgentSessionProtocolCodec.SerializeFrame(checkpoint))) return false;
                this.CheckpointNextAllocationAcknowledgement = false;
                this.Checkpointed.TrySetResult();
                return true;
            }
            return inner.TryWrite(item);
        }

        public override async ValueTask WriteAsync(JsonElement item, CancellationToken cancellationToken = default)
        {
            if (this.HoldWrites)
                await this.WaitToWriteAsync(cancellationToken);
            var frame = AgentSessionProtocolCodec.DeserializeFrame(item);
            if (this.CheckpointNextAllocationAcknowledgement && frame.Type == "command-completed" &&
                AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is CommandCompletedEvent completed &&
                commands.OfType<AcquireHistoryProjectionCommand>().Any(command => command.CommandId == completed.CommandId))
            {
                var checkpoint = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                    frame.RuntimeEpoch, frame.Sequence, frame.CorrelationId, new ProjectionCheckpointEvent())
                    with { MainDelivery = frame.MainDelivery };
                await inner.WriteAsync(AgentSessionProtocolCodec.SerializeFrame(checkpoint), cancellationToken);
                this.CheckpointNextAllocationAcknowledgement = false;
                this.Checkpointed.TrySetResult();
                return;
            }
            await inner.WriteAsync(item, cancellationToken);
        }
    }

    private sealed class FailedControlChannel : IMessageChannel, IMessageChannelRecoveryClient
    {
        private readonly IMessageChannel inner;
        private readonly Exception? cleanupFailure;
        private readonly bool closeReader;
        private readonly Channel<JsonElement> closed = Channel.CreateBounded<JsonElement>(1);
        internal FailedControlChannel(IMessageChannel inner, Exception? failure,
            Exception? cleanupFailure = null, bool closeReader = true, JsonElement? response = null)
        {
            this.inner = inner;
            this.cleanupFailure = cleanupFailure;
            this.closeReader = closeReader;
            if (response is { } message) this.closed.Writer.TryWrite(message);
            this.closed.Writer.TryComplete(failure);
        }
        public ChannelReader<JsonElement> Reader => this.closeReader ? this.closed.Reader : this.inner.Reader;
        public ChannelWriter<JsonElement> Writer => this.inner.Writer;
        public void MaskRetiringMessages()
            => Assert.IsAssignableFrom<IMessageChannelRecoveryClient>(this.inner).MaskRetiringMessages();
        public void ConfirmRetirement(MessageChannelRecoveryTicket ticket, MessageChannelRecoveryReceipt receipt)
            => Assert.IsAssignableFrom<IMessageChannelRecoveryClient>(this.inner).ConfirmRetirement(ticket, receipt);
        public async ValueTask DisposeAsync()
        {
            await this.inner.DisposeAsync();
            if (this.cleanupFailure is not null) throw this.cleanupFailure;
        }
    }

    private sealed class FailingRetirementSubscription(
        IAgentChatPresentationSubscription inner,
        Exception cleanupFailure,
        Exception? readFailure) : IAgentChatPresentationSubscription
    {
        internal int Retirements { get; private set; }
        public AgentDisplayHistorySnapshot Snapshot => inner.Snapshot;
        public Task<Exception> Failure => inner.Failure;
        public (int Index, AgentChatPresentationSource.Row Row)[] ActivePromotions(IEnumerable<AgentChatRunningItem> owners) =>
            inner.ActivePromotions(owners);
        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(
            ReadMessagesRequest request, CancellationToken cancellationToken = default) =>
            inner.OpenDisplayHistoryAsync(request, cancellationToken);
        public ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(
            ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default) =>
            readFailure is null ? inner.ReadDisplayHistoryAsync(request, cancellationToken)
                : ValueTask.FromException<AgentDisplayHistoryPage>(readFailure);
        public ValueTask<AIContent> ReadDisplayToolPayloadAsync(
            ReadAgentDisplayToolPayloadRequest request, CancellationToken cancellationToken = default) =>
            inner.ReadDisplayToolPayloadAsync(request, cancellationToken);
        public ValueTask ReleaseDisplayHistoryAsync(
            AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default) =>
            inner.ReleaseDisplayHistoryAsync(snapshot, cancellationToken);
        public async ValueTask DisposeAsync()
        {
            this.Retirements++;
            await inner.DisposeAsync();
            throw cleanupFailure;
        }
    }

    private sealed class ForwardingPresentationSource(
        Func<Action<AgentChatPresentationSource.Append>, CancellationToken, Func<Task>?,
            Task<IAgentChatPresentationSubscription>> subscribe) : IAgentChatPresentationSource
    {
        public Task<IAgentChatPresentationSubscription> SubscribeAsync(
            Action<AgentChatPresentationSource.Append> accept,
            CancellationToken cancellationToken,
            Func<Task>? capacity = null)
            => subscribe(accept, cancellationToken, capacity);
    }

    private sealed class RootFixture : IAsyncDisposable
    {
        internal required HeldStore Store { get; init; }
        internal required AgentChatHistoryCollection History { get; init; }
        internal required AgentChatPresentationSource Canonical { get; init; }
        internal required RemoteAgentChat Remote { get; init; }
        internal required RemoteAgentSessionClient Client { get; init; }
        internal required RemoteAgentSessionLease Runtime { get; init; }
        internal required Func<RemoteAgentSessionLease> CurrentRuntime { get; init; }
        internal required RemoteAgentAttachmentLease Attachment { get; init; }
        internal required LocalAgentInputQueuesAdapter Queues { get; init; }
        internal required Mock<IAgentChat> Chat { get; init; }
        internal required AgentChatRunningItemCollection Running { get; init; }
        internal required AgentRunningItems RunningOperations { get; init; }
        internal required ConcurrentQueue<AgentSessionCommand> Commands { get; init; }
        internal required CheckpointingRootWriter Writer { get; init; }
        internal required Func<CheckpointingRootWriter> CurrentWriter { get; init; }
        internal required Func<RemoteDisplayHistoryBinding> CurrentBinding { get; init; }
        internal required Func<Task> ReconnectAcrossReplayGapAsync { get; init; }
        internal required Func<Action, Task> ReconnectWithChangesAsync { get; init; }
        internal required Func<Func<Task>, Task> ReconnectWithAsyncChangesAsync { get; init; }
        internal required Func<ValueTask> MarkCurrentTransportLostAsync { get; init; }
        internal required Func<Action<AgentChatHistoryCollection>, Task> ReplaceEpochAsync { get; init; }
        internal required Func<Func<AgentChatHistoryCollection, Task>, Action<AgentChatHistoryCollection>, Task>
            ReplaceEpochWithUnobservedChangesAsync { get; init; }
        internal required ConcurrentBag<RemoteAgentAttachmentLease> Attachments { get; init; }
        internal required ConcurrentBag<RemoteAgentSessionLease> Runtimes { get; init; }
        internal required ConcurrentBag<AgentChatPresentationSource> Sources { get; init; }
        internal required ConcurrentQueue<CanonicalReplayControlRequest> ControlRequests { get; init; }
        internal required AgentSessionTransportListener ControlListener { get; init; }
        internal required RemoteAgentSessionHost Host { get; init; }
        internal required Mock<IAgentSessionAttachAuthorizer> Authorizer { get; init; }
        internal required Func<int> MainConnectionCount { get; init; }
        internal IAgentChatPresentationSource Source =>
            Assert.IsAssignableFrom<IAgentChatPresentationSource>(this.Remote.GetService(typeof(IAgentChatPresentationSource)));

        internal static async Task<RootFixture> CreateAsync(bool durable = false, AgentChatRunningItem? activeOwner = null,
            IAgentPersistenceStore? persistenceStore = null, Func<IAgentPersistenceStore>? reopenPersistenceStore = null,
            Func<IMessageChannel, CancellationToken, Task<IMessageChannel>>? openControl = null,
            CanonicalRecoveryWire? recoveryWire = null, bool realMain = false, Action? beforeMainReconnect = null)
        {
            var store = new HeldStore();
            store.ReleaseOlder.TrySetResult();
            var persistence = persistenceStore ?? store.Inner;
            await persistence.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = "canonical-session" },
                NewMessages = [new(ChatRole.User, "first"),
                    new(ChatRole.Assistant, [new FunctionCallContent("call", "synthetic",
                        new Dictionary<string, object?> { ["complete"] = new string('x', 8192) })]),
                    new(ChatRole.Assistant, "last")],
            });
            var history = new AgentChatHistoryCollection();
            var canonical = new AgentChatPresentationSource(durable
                ? Assert.IsAssignableFrom<IAgentDisplayHistoryStore>(persistence) : store, history);
            await canonical.InitializeAsync("canonical-session", CancellationToken.None);
            var restored = await canonical.ReadRestoreAsync(CancellationToken.None);
            Assert.NotNull(restored);
            history.AddRange(restored.Select(row => new AgentChatHistoryItem
            {
                Role = row.Message.Role, Contents = row.Message.Contents.ToArray(),
            }).ToArray());
            canonical.BeginRuntimePublication();
            var manager = new AgentInputQueueManager();
            var queue = new AgentInputQueue();
            manager.RegisterInputQueue(queue);
            var queues = new LocalAgentInputQueuesAdapter(manager, queue);
            var chat = new Mock<IAgentChat>();
            var running = new AgentChatRunningItemCollection();
            if (activeOwner is not null) running.Add(activeOwner);
            var runningOperations = new AgentRunningItems(running);
            chat.SetupGet(value => value.History).Returns(history);
            chat.SetupGet(value => value.InputQueues).Returns(queues);
            chat.SetupGet(value => value.RunningItems).Returns(running);
            chat.SetupGet(value => value.SubAgents).Returns(new ReadOnlyObservableCollection<IRunningSubAgent>([]));
            chat.SetupGet(value => value.Modals).Returns(new ReadOnlyObservableCollection<AgentChatModal>([]));
            chat.Setup(value => value.GetService(typeof(IAgentChatPresentationSource))).Returns(canonical);
            chat.Setup(value => value.InterruptAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            chat.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
            var runtime = new RemoteAgentSessionLease("canonical-session", 1,
                new() { Value = Guid.NewGuid() },
                activeOwner is null ? chat.Object : new SynchronizedRootChat(chat.Object, runningOperations),
                true, () => Snapshot(queues), snapshotCapture: () =>
                {
                    var captured = Snapshot(queues);
                    return () => captured;
                });
            var runtimes = new ConcurrentBag<RemoteAgentSessionLease>([runtime]);
            var sources = new ConcurrentBag<AgentChatPresentationSource>([canonical]);
            var currentHistory = history;
            var currentCanonical = canonical;
            var authorizer = new Mock<IAgentSessionAttachAuthorizer>();
            authorizer.Setup(value => value.AuthorizeAsync(It.IsAny<TransportPeerIdentity>(),
                It.IsAny<AgentSessionAuthorizationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AgentSessionAuthorizationDecision { IsAllowed = true });
            var registry = new Mock<IRemoteAgentSessionRuntimeRegistry>();
            registry.Setup(value => value.TryGetAsync("canonical-session", 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => runtime);
            var host = new RemoteAgentSessionHost(authorizer.Object, registry.Object,
                Mock.Of<IAgentSessionRuntimeHostFactory>());
            var identities = new Mock<ITransportPeerIdentityProvider>();
            identities.Setup(value => value.GetRequiredIdentity(It.IsAny<IMessageChannel>())).Returns(new TransportPeerIdentity
            {
                AuthenticationScheme = "synthetic", StablePeerId = "peer",
                UserEntityId = "11111111-1111-1111-1111-111111111111",
            });
            var controlListener = new AgentSessionTransportListener(host, identities.Object);
            var controlRequests = new ConcurrentQueue<CanonicalReplayControlRequest>();
            var commands = new ConcurrentQueue<AgentSessionCommand>();
            Channel<JsonElement>? inbound = null;
            Channel<JsonElement>? outbound = null;
            CheckpointingRootWriter? writer = null;
            RemoteAgentAttachmentLease? attachment = null;
            var attachments = new ConcurrentBag<RemoteAgentAttachmentLease>();
            var initialMainOwner = new TaskCompletionSource<Task<IAsyncDisposable>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            if (realMain)
            {
                Assert.NotNull(recoveryWire);
                recoveryWire.Registry.Register(new RootMainListener((request, channel, token) =>
                {
                    var opening = OpenMainAsync(request, channel, token);
                    initialMainOwner.TrySetResult(opening);
                    return opening;
                }));

                async Task<IAsyncDisposable> OpenMainAsync(JsonElement request, IMessageChannel channel, CancellationToken token)
                {
                    writer = new(channel.Writer, commands);
                    var observed = new ObservedRootServerChannel(channel,
                        new CommandReader(channel.Reader, commands), writer);
                    attachment = await host.OpenAsync(new()
                    {
                        Peer = new()
                        {
                            AuthenticationScheme = "synthetic", StablePeerId = "peer",
                            UserEntityId = "11111111-1111-1111-1111-111111111111",
                        },
                        OpenRequest = AgentSessionProtocolCodec.DeserializeOpen(request), Channel = observed,
                    }, token);
                    attachments.Add(attachment);
                    return new RootMainOwner(attachment);
                }
            }
            if (recoveryWire is not null)
                recoveryWire.Registry.Register(new RecoveryListenerDecorator(controlListener, recoveryWire));
            var transport = new Mock<ITransport>();
            transport.Setup(value => value.ConnectToMessageChannelAsync(It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
                .Returns(async (JsonElement request, CancellationToken token) =>
                {
                    var route = request.GetProperty("type").GetString();
                    if (route is "read-agent-canonical-changes" or AgentSessionFeatureDiscovery.Route)
                    {
                        if (route == "read-agent-canonical-changes")
                            controlRequests.Enqueue(request.GetProperty("request")
                                .Deserialize<CanonicalReplayControlRequest>(AgentSessionProtocolCodec.Options)!);
                        if (recoveryWire is not null)
                        {
                            var opened = await recoveryWire.OpenAsync(request, token);
                            return route == AgentSessionFeatureDiscovery.Route || openControl is null ? opened
                                : await openControl(opened, token);
                        }
                        var requests = Channel.CreateBounded<JsonElement>(2);
                        var responses = Channel.CreateBounded<JsonElement>(2);
                        var controlServer = CreateChannel(requests.Reader, responses.Writer);
                        var handle = await controlListener.OnChannelOpenAsync(request, controlServer, token);
                        var control = new Mock<IMessageChannel>();
                        control.SetupGet(value => value.Reader).Returns(responses.Reader);
                        control.SetupGet(value => value.Writer).Returns(requests.Writer);
                        control.Setup(value => value.DisposeAsync()).Returns(async () =>
                        {
                            requests.Writer.TryComplete();
                            if (handle is not null) await handle.DisposeAsync();
                            responses.Writer.TryComplete();
                        });
                        return route == AgentSessionFeatureDiscovery.Route || openControl is null ? control.Object
                            : await openControl(control.Object, token);
                    }
                    if (request.GetProperty("type").GetString() == "retire-agent-canonical-control" &&
                        recoveryWire is not null)
                        return await recoveryWire.OpenAsync(request, token);
                    if (request.GetProperty("type").GetString() == "observe-agent-session-restart")
                    {
                        var observed = Channel.CreateUnbounded<JsonElement>();
                        observed.Writer.TryWrite(JsonSerializer.SerializeToElement<object?>(null));
                        observed.Writer.TryComplete();
                        return CreateChannel(observed.Reader, Channel.CreateUnbounded<JsonElement>().Writer);
                    }
                    if (realMain)
                        return await recoveryWire!.OpenAsync(request, token);
                    inbound = Channel.CreateUnbounded<JsonElement>();
                    outbound = Channel.CreateUnbounded<JsonElement>();
                    writer = new(outbound.Writer, commands);
                    IMessageChannel server = CreateChannel(new CommandReader(inbound.Reader, commands), writer);
                    if (recoveryWire is not null)
                        server = new RecoveryServerChannel(server, recoveryWire.Registry.RecoveryRegistry);
                    var channel = CreateChannel(outbound.Reader, inbound.Writer);
                    attachment = await host.OpenAsync(new()
                    {
                        Peer = new()
                        {
                            AuthenticationScheme = "synthetic", StablePeerId = "peer",
                            UserEntityId = "11111111-1111-1111-1111-111111111111",
                        },
                        OpenRequest = AgentSessionProtocolCodec.DeserializeOpen(request), Channel = server,
                    }, token);
                    attachments.Add(attachment);
                    return channel;
                });
            transport.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
            var client = new RemoteAgentSessionClient(transport.Object);
            RemoteDisplayHistoryBinding? currentBinding = null;
            client.FrameReceived += (_, frame) =>
            {
                if (AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is
                    SessionSnapshotEvent { DisplayHistory: { } binding })
                    currentBinding = binding;
            };
            var remote = await RemoteAgentChat.AttachAsync(new()
            {
                Client = client, ForegroundScheduler = TaskScheduler.FromCurrentSynchronizationContext(),
                OpenRequest = new()
                {
                    ProtocolVersion = AgentSessionProtocol.Version, AgentSessionId = "canonical-session",
                    ExpectedOwningProfileEntityId = "owner", ExpectedOwnershipGeneration = 1,
                    OpenIntent = AgentSessionOpenIntent.Attach, AttachmentToken = Guid.NewGuid().ToString("N"),
                    Capabilities = ["bounded-history", "replay"],
                },
            });
            // The client can receive the snapshot before the original listener publishes its owner.
            if (realMain)
                await (await initialMainOwner.Task);
            Assert.NotNull(attachment);
            Assert.NotNull(writer);
            async Task ReconnectAcrossReplayGapAsync(Action? whileDisconnected = null, Func<Task>? asyncChanges = null)
            {
                var previous = Assert.IsType<RemoteAgentAttachmentLease>(attachment);
                var oldInbound = realMain ? null : Assert.IsAssignableFrom<Channel<JsonElement>>(inbound);
                var oldOutbound = realMain ? null : Assert.IsAssignableFrom<Channel<JsonElement>>(outbound);
                await previous.MarkTransportLostAsync();
                if (durable) TestContext.Current.TestOutputHelper!.WriteLine("durable recovery: attachment transport lost");
                whileDisconnected?.Invoke();
                if (asyncChanges is not null) await asyncChanges();
                if (durable) TestContext.Current.TestOutputHelper!.WriteLine("durable recovery: mutations captured, awaiting producer capacity");
                await history.WaitForProjectionCapacityAsync();
                if (durable) TestContext.Current.TestOutputHelper!.WriteLine("durable recovery: producer capacity settled");
                var cursor = client.LastAppliedCursor;
                Assert.NotNull(cursor);
                for (var index = 0; index < 4097; index++)
                    runtime.Replay.Append(Guid.NewGuid(), new ProjectionCheckpointEvent());
                Assert.False(runtime.Replay.ReadAfter(cursor.Value).IsCovered);
                var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void ObserveConnected(object? sender, EventArgs args)
                {
                    if (remote.IsConnected && attachment?.Generation > previous.Generation)
                        connected.TrySetResult();
                }
                remote.RuntimeStateChanged += ObserveConnected;
                try
                {
                    beforeMainReconnect?.Invoke();
                    if (realMain) recoveryWire!.AbortMain();
                    else
                    {
                        oldInbound!.Writer.TryComplete();
                        oldOutbound!.Writer.TryComplete();
                    }
                    await connected.Task;
                }
                finally { remote.RuntimeStateChanged -= ObserveConnected; }
            }
            async Task ReplaceEpochAsync(Action<AgentChatHistoryCollection> mutate,
                Func<AgentChatHistoryCollection, Task>? beforeRestore = null)
            {
                Assert.True(durable);
                var previous = Assert.IsType<RemoteAgentAttachmentLease>(attachment);
                var oldInbound = realMain ? null : Assert.IsAssignableFrom<Channel<JsonElement>>(inbound);
                var oldOutbound = realMain ? null : Assert.IsAssignableFrom<Channel<JsonElement>>(outbound);
                var epoch = new RuntimeEpoch { Value = Guid.NewGuid() };
                var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void ObserveAnnouncement(object? sender, AgentSessionServerFrame frame)
                {
                    if (AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.Deserialize(frame) is
                        SessionRestartingEvent { ReplacementRuntimeEpoch: var replacement } && replacement == epoch)
                        announced.TrySetResult();
                }
                client.FrameReceived += ObserveAnnouncement;
                try
                {
                    await runtime.PublishAsync(new SessionRestartingEvent { ReplacementRuntimeEpoch = epoch });
                    await announced.Task;
                }
                finally { client.FrameReceived -= ObserveAnnouncement; }
                await previous.MarkTransportLostAsync();
                if (beforeRestore is not null) await beforeRestore(currentHistory);
                await currentHistory.WaitForProjectionCapacityAsync();
                await currentCanonical.DisposeAsync();
                var replacementHistory = new AgentChatHistoryCollection();
                var replacementSource = new AgentChatPresentationSource(
                    Assert.IsAssignableFrom<IAgentDisplayHistoryStore>(
                        reopenPersistenceStore?.Invoke() ?? persistence), replacementHistory);
                sources.Add(replacementSource);
                await replacementSource.InitializeAsync("canonical-session", CancellationToken.None);
                var restored = await replacementSource.ReadRestoreAsync(CancellationToken.None);
                Assert.NotNull(restored);
                replacementHistory.AddRange(restored.Select(row => new AgentChatHistoryItem
                {
                    Role = row.Message.Role, Timestamp = row.Message.CreatedAt, Contents = row.Message.Contents.ToArray(),
                }).ToArray());
                replacementSource.BeginRuntimePublication();
                mutate(replacementHistory);
                await replacementHistory.WaitForProjectionCapacityAsync();
                var replacementChat = new Mock<IAgentChat>();
                replacementChat.SetupGet(value => value.History).Returns(replacementHistory);
                replacementChat.SetupGet(value => value.InputQueues).Returns(queues);
                replacementChat.SetupGet(value => value.RunningItems).Returns(new AgentChatRunningItemCollection());
                replacementChat.SetupGet(value => value.SubAgents).Returns(new ReadOnlyObservableCollection<IRunningSubAgent>([]));
                replacementChat.SetupGet(value => value.Modals).Returns(new ReadOnlyObservableCollection<AgentChatModal>([]));
                replacementChat.Setup(value => value.GetService(typeof(IAgentChatPresentationSource))).Returns(replacementSource);
                replacementChat.Setup(value => value.InterruptAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
                replacementChat.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
                runtime = new("canonical-session", 1, epoch, replacementChat.Object, true, () => Snapshot(queues));
                runtimes.Add(runtime);
                currentHistory = replacementHistory;
                currentCanonical = replacementSource;
                var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void ObserveReplacement(object? sender, EventArgs args)
                {
                    if (remote.IsConnected && client.DisplayRuntimeEpoch == epoch &&
                        !ReferenceEquals(attachment, previous)) connected.TrySetResult();
                }
                remote.RuntimeStateChanged += ObserveReplacement;
                try
                {
                    if (realMain) recoveryWire!.AbortMain();
                    else
                    {
                        oldInbound!.Writer.TryComplete();
                        oldOutbound!.Writer.TryComplete();
                    }
                    await connected.Task;
                }
                finally { remote.RuntimeStateChanged -= ObserveReplacement; }
            }
            return new()
            {
                Store = store, History = history, Canonical = canonical, Remote = remote, Client = client,
                Runtime = runtime, CurrentRuntime = () => runtime,
                Attachment = attachment, Queues = queues, Chat = chat, Running = running,
                RunningOperations = runningOperations, Commands = commands, Writer = writer,
                CurrentWriter = () => writer!,
                CurrentBinding = () => Assert.IsType<RemoteDisplayHistoryBinding>(currentBinding),
                ReconnectAcrossReplayGapAsync = () => ReconnectAcrossReplayGapAsync(),
                ReconnectWithChangesAsync = action => ReconnectAcrossReplayGapAsync(action),
                ReconnectWithAsyncChangesAsync = action => ReconnectAcrossReplayGapAsync(asyncChanges: action),
                MarkCurrentTransportLostAsync = async () =>
                {
                    await attachment!.MarkTransportLostAsync();
                    if (realMain) recoveryWire!.AbortMain();
                    else
                    {
                        inbound!.Writer.TryComplete();
                        outbound!.Writer.TryComplete();
                    }
                },
                ReplaceEpochAsync = action => ReplaceEpochAsync(action), Attachments = attachments,
                Runtimes = runtimes, Sources = sources,
                ReplaceEpochWithUnobservedChangesAsync = (before, after) => ReplaceEpochAsync(after, before),
                ControlRequests = controlRequests, ControlListener = controlListener,
                Host = host, Authorizer = authorizer, MainConnectionCount = () => attachments.Count,
            };
        }

        public async ValueTask DisposeAsync()
        {
            await this.Remote.DisposeAsync();
            foreach (var attachment in this.Attachments) await attachment.DisposeAsync();
            foreach (var runtime in this.Runtimes) await runtime.DisposeAsync();
            foreach (var source in this.Sources) await source.DisposeAsync();
            await this.ControlListener.DisposeAsync();
            this.Queues.Dispose();
        }

        private sealed class SynchronizedRootChat(IAgentChat inner, AgentRunningItems running)
            : IAgentChat, IAgentChatRunningItemsSnapshotProvider
        {
            public AgentInformation Information => inner.Information;
            public Usage Usage => inner.Usage;
            public bool IsBusy => inner.IsBusy;
            public AgentChatHistoryCollection History => inner.History;
            public Task HistoryPopulated => inner.HistoryPopulated;
            public AgentChatRunningItemCollection RunningItems => inner.RunningItems;
            public IAgentInputQueues InputQueues => inner.InputQueues;
            public ReadOnlyObservableCollection<IRunningSubAgent> SubAgents => inner.SubAgents;
            public ReadOnlyObservableCollection<AgentChatModal> Modals => inner.Modals;
            public ISlashCommandRegistry SlashCommands => inner.SlashCommands;
            public event EventHandler? InformationChanged
            {
                add => inner.InformationChanged += value;
                remove => inner.InformationChanged -= value;
            }
            public event EventHandler? ToolsChanged
            {
                add => inner.ToolsChanged += value;
                remove => inner.ToolsChanged -= value;
            }
            public event EventHandler? UsageChanged
            {
                add => inner.UsageChanged += value;
                remove => inner.UsageChanged -= value;
            }
            public event EventHandler<AgentChatHistoryItem>? TurnCompleted
            {
                add => inner.TurnCompleted += value;
                remove => inner.TurnCompleted -= value;
            }
            public object? GetService(Type type) => inner.GetService(type);
            public IReadOnlyList<AgentChatToolItem> GetToolSnapshot() => inner.GetToolSnapshot();
            public Task SetToolEnabledAsync(string toolId, bool enabled, CancellationToken ct = default)
                => inner.SetToolEnabledAsync(toolId, enabled, ct);
            public Task RespondToModalAsync(string modalId, JsonElement response, CancellationToken ct = default)
                => inner.RespondToModalAsync(modalId, response, ct);
            public void EnqueueSystemNote(string text) => inner.EnqueueSystemNote(text);
            public void EnqueueHelpNote(string text) => inner.EnqueueHelpNote(text);
            public void EnqueueTransientDiagnostic(string text) => inner.EnqueueTransientDiagnostic(text);
            public Task InterruptAsync(CancellationToken ct = default) => inner.InterruptAsync(ct);
            public ValueTask DisposeAsync() => inner.DisposeAsync();
            public void SubscribeAndCaptureRunningItems(NotifyCollectionChangedEventHandler outer,
                NotifyCollectionChangedEventHandler contents, Action<ImmutableArray<AgentChatRunningItemSnapshot>> initialize)
                => running.SubscribeAndCapture(outer, contents, initialize);
            public void UnsubscribeRunningItems(NotifyCollectionChangedEventHandler outer,
                NotifyCollectionChangedEventHandler contents, IReadOnlyList<AgentChatRunningItem> subscribed)
                => running.Unsubscribe(outer, contents, subscribed);
        }
    }
}
