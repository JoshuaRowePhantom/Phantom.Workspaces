using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class AgentDisplayHistoryLoadTests
{
    [Fact]
    public async Task Load_ReattachmentAfterExactSourceCancellationPreservesAcknowledgedCursorAndProactiveEof()
    {
        var backing = await CreateStoreAsync(601);
        using var retiredSource = new CancellationTokenSource();
        var entered = NewCompletion();
        var hold = NewCompletion();
        var original = new ControlledStore(backing)
        {
            BeforeRead = async (number, token) =>
            {
                if (number != 2) return;
                entered.TrySetResult();
                await hold.Task.WaitAsync(token);
            },
        };
        var replacement = new ControlledStore(backing);
        var catalog = new SortedDictionary<long, AgentDisplayHistoryMessage>();
        AgentDisplayHistorySnapshot? snapshot = null;
        await using var load = new AgentDisplayHistoryLoad(original, "display-load", () => true,
            _ => Task.CompletedTask, (batch, _) =>
            {
                snapshot ??= batch.Snapshot;
                Assert.Same(snapshot, batch.Snapshot);
                for (var index = 0; index < batch.Page.Messages.Length; index++)
                    catalog.Add(batch.FirstSourceIndex + index, batch.Page.Messages[index]);
                return Task.CompletedTask;
            }, _ => Task.CompletedTask, sourceLifetime: retiredSource.Token);
        await load.InitialDisplayReady;
        await entered.Task;
        Assert.Equal(200, catalog.Count);
        Assert.False(load.HistoryHydrated.IsCompleted);
        await retiredSource.CancelAsync();
        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.HistoryHydrated);
        Assert.Equal(retiredSource.Token, cancellation.CancellationToken);
        await load.ReattachStoreAsync(replacement, retiredSource.Token);
        await load.HistoryHydrated;
        Assert.Equal(original.Requests[1].Before, replacement.Requests[0].Before);
        Assert.Equal(Enumerable.Range(0, 601).Select(index => "ordinary-" + index),
            catalog.Values.Select(row => row.Message.Text));
        Assert.Equal(601, catalog.Values.Select(row => row.Position.Occurrence).Distinct().Count());
        Assert.Equal(1, original.Releases);
        Assert.Equal(1, replacement.Releases);
        Assert.Equal(0, original.ToolReads + replacement.ToolReads);
        Assert.True(load.Progress.ReachedEof);
        Assert.Null(load.Progress.Failure);
    }

    [Fact]
    public async Task Load_ReattachmentDoesNotSwallowForeignCancellationWhenOriginalSourceAlsoRetired()
    {
        using var retiredSource = new CancellationTokenSource();
        using var foreign = new CancellationTokenSource();
        foreign.Cancel();
        var source = new ControlledStore(await CreateStoreAsync(1))
        {
            BeforeRead = (_, _) => Task.FromException(new OperationCanceledException(foreign.Token)),
        };
        await using var load = new AgentDisplayHistoryLoad(source, "display-load", () => true,
            _ => Task.CompletedTask, (_, _) => Task.CompletedTask, _ => Task.CompletedTask);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.HistoryHydrated);
        await retiredSource.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            load.ReattachStoreAsync(source, retiredSource.Token));
        Assert.Equal(foreign.Token, error.CancellationToken);
        Assert.Equal(1, source.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Load_InitialFailureRetryCoalescesAndRetirementSettlesItsNewReadiness(bool retire)
    {
        var entered = NewCompletion();
        var release = NewCompletion();
        var source = new ControlledStore(await CreateStoreAsync(201));
        source.BeforeRead = async (number, token) =>
        {
            if (number == 1) throw new IOException("synthetic initial read failure");
            if (number == 2)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        };
        var accepted = 0;
        await using var load = new AgentDisplayHistoryLoad(source, "display-load", () => true,
            _ => Task.CompletedTask, (batch, _) =>
            {
                accepted += batch.Page.Messages.Length;
                return Task.CompletedTask;
            }, _ => Task.CompletedTask);
        var originalReady = load.InitialDisplayReady;
        await Assert.ThrowsAsync<IOException>(() => load.HistoryHydrated);
        await Assert.ThrowsAsync<IOException>(() => originalReady);
        var retry = load.RetryAsync();
        await entered.Task;
        Assert.Same(retry, load.RetryAsync());
        var newReady = load.InitialDisplayReady;
        Assert.NotSame(originalReady, newReady);
        Assert.False(newReady.IsCompleted);
        try
        {
            if (retire)
            {
                await load.DisposeAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => newReady);
                Assert.Equal(0, accepted);
                Assert.False(load.Progress.CanRetry);
            }
            else
            {
                release.TrySetResult();
                await retry;
                await newReady;
                Assert.Equal(201, accepted);
                Assert.True(load.Progress.ReachedEof);
            }
            Assert.True(originalReady.IsFaulted);
            Assert.Equal(2, source.Releases);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Load_RetryResumesTheAcknowledgedCursorAndOriginalFenceWithoutDuplicatingRecentContent()
    {
        var backing = await CreateStoreAsync(601);
        var source = new ControlledStore(backing)
        {
            BeforeRead = (number, _) => number == 3
                ? Task.FromException(new IOException("synthetic older read failure")) : Task.CompletedTask,
        };
        var catalog = new SortedDictionary<long, AgentDisplayHistoryMessage>();
        var progress = new List<AgentDisplayHistoryProgress>();
        AgentDisplayHistorySnapshot? original = null;
        await using var load = new AgentDisplayHistoryLoad(source, "display-load", () => true,
            _ => Task.CompletedTask, (batch, _) =>
            {
                original ??= batch.Snapshot;
                Assert.Same(original, batch.Snapshot);
                for (var index = 0; index < batch.Page.Messages.Length; index++)
                    catalog.Add(batch.FirstSourceIndex + index, batch.Page.Messages[index]);
                return Task.CompletedTask;
            }, _ => Task.CompletedTask, progress.Add);
        var failedAttempt = load.HistoryHydrated;
        await Assert.ThrowsAsync<IOException>(() => failedAttempt);
        Assert.True(load.Progress.CanRetry);
        Assert.Equal(400, load.Progress.LoadedCount);
        Assert.Equal(601, load.Progress.TotalCount);
        Assert.False(load.Progress.ReachedEof);
        await backing.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "display-load" },
            NewMessages = [new(ChatRole.User, "outside original fence")],
        }, TestContext.Current.CancellationToken);
        await load.RetryAsync();
        Assert.True(failedAttempt.IsFaulted);
        Assert.Equal(source.Requests[2].Before, source.Requests[3].Before);
        Assert.Equal(601, catalog.Count);
        Assert.Equal(Enumerable.Range(0, 601).Select(index => "ordinary-" + index),
            catalog.Values.Select(row => row.Message.Text));
        Assert.Equal(601, catalog.Values.Select(row => row.Position.Occurrence).Distinct().Count());
        Assert.Equal(0, source.ToolReads);
        Assert.Equal(2, source.Releases);
        Assert.True(load.Progress.ReachedEof);
        Assert.False(load.Progress.CanRetry);
        Assert.Null(load.Progress.Failure);
        Assert.Contains(progress, current => current.Failure is IOException && current.LoadedCount == 400);
        Assert.DoesNotContain(progress, current => current.ReachedEof && current.LoadedCount != 601);
    }

    [Fact]
    public async Task Load_AdmissionFailureDoesNotOfferAnUnsafeReplayOfAnUnacknowledgedMutation()
    {
        var failure = new IOException("synthetic admission failure");
        var load = new AgentDisplayHistoryLoad(new ControlledStore(await CreateStoreAsync(201)),
            "display-load", () => true, _ => Task.CompletedTask,
            (_, _) => Task.FromException(failure), _ => Task.CompletedTask);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => load.HistoryHydrated));
        await Assert.ThrowsAsync<IOException>(() => load.InitialDisplayReady);
        Assert.False(load.Progress.CanRetry);
        Assert.Throws<InvalidOperationException>(() => { _ = load.RetryAsync(); });
        await Assert.ThrowsAsync<IOException>(async () => await load.DisposeAsync());
    }

    [Fact]
    public async Task Load_UsesTheProductionSubscriptionsOriginalSnapshotWithoutDuplicatingItsLiveTail()
    {
        var backing = await CreateStoreAsync(4504);
        await using var publisher = new AgentDisplayHistoryPublisher(backing);
        var tail = new List<AgentDisplayHistoryMessage>();
        await using var subscription = await publisher.SubscribeAsync("display-load", (commit, _) =>
        {
            tail.AddRange(commit.Messages);
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);
        await publisher.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "display-load" },
            NewMessages = [new(ChatRole.User, "accepted after source fence")],
        }, TestContext.Current.CancellationToken);
        var catalog = new SortedDictionary<long, AgentDisplayHistoryMessage>();
        await using var load = new AgentDisplayHistoryLoad(subscription.Store, "display-load", () => true,
            _ => Task.CompletedTask, (batch, _) =>
            {
                Assert.Same(subscription.Snapshot, batch.Snapshot);
                for (var index = 0; index < batch.Page.Messages.Length; index++)
                    catalog.Add(batch.FirstSourceIndex + index, batch.Page.Messages[index]);
                return Task.CompletedTask;
            }, _ => Task.CompletedTask);
        await load.HistoryHydrated;
        Assert.Equal(4504, catalog.Count);
        Assert.Equal("ordinary-0", catalog[0].Message.Text);
        Assert.Equal("ordinary-4503", catalog[4503].Message.Text);
        var live = Assert.Single(tail);
        Assert.Equal("accepted after source fence", live.Message.Text);
        Assert.DoesNotContain(catalog.Values, row => row.Position == live.Position);
        await subscription.CompleteSnapshotAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            await backing.ReadDisplayHistoryAsync(new() { Snapshot = subscription.Snapshot }, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Load_AutomaticContinuationReachesEveryOrdinaryOccurrenceWithoutToolBodyReads()
    {
        var backing = await CreateStoreAsync(4504);
        var source = new ControlledStore(backing);
        var olderEntered = NewCompletion();
        var olderAllowed = NewCompletion();
        var yielded = NewCompletion();
        source.BeforeRead = async (number, token) =>
        {
            if (number == 2)
            {
                olderEntered.TrySetResult();
                await olderAllowed.Task.WaitAsync(token);
            }
        };
        var canonical = new SortedDictionary<long, AgentDisplayHistoryMessage>();
        await using var load = new AgentDisplayHistoryLoad(source, "display-load", () => true,
            _ => Task.CompletedTask,
            (batch, _) =>
            {
                for (var index = 0; index < batch.Page.Messages.Length; index++)
                    canonical.Add(batch.FirstSourceIndex + index, batch.Page.Messages[index]);
                return Task.CompletedTask;
            },
            _ =>
            {
                yielded.TrySetResult();
                return Task.CompletedTask;
            });
        try
        {
            await load.InitialDisplayReady;
            await olderEntered.Task;
            await yielded.Task;
            Assert.False(load.HistoryHydrated.IsCompleted);
            Assert.Equal(200, canonical.Count);
            Assert.Equal("ordinary-4503", canonical[4503].Message.Text);
            Assert.Equal(0, source.ToolReads);
        }
        finally { olderAllowed.TrySetResult(); }
        await load.HistoryHydrated;
        Assert.Equal(4504, canonical.Count);
        Assert.Equal(4504, canonical.Values.Select(row => row.Position.Occurrence).Distinct().Count());
        Assert.Equal("ordinary-0", canonical[0].Message.Text);
        Assert.Equal("ordinary-2300", canonical[2300].Message.Text);
        Assert.Equal(23, source.Reads);
        Assert.Equal(1, source.Releases);
        Assert.Equal(0, source.ToolReads);
        Assert.Null(Assert.IsType<FunctionCallContent>(canonical[0].Message.Contents[1]).Arguments);
    }

    [Fact]
    public async Task Load_InitialReadinessAwaitsProjectionReceiptAndCapacityPrecedesTheNextRead()
    {
        var source = new ControlledStore(await CreateStoreAsync(201));
        var receiptEntered = NewCompletion();
        var receiptAllowed = NewCompletion();
        var capacityEntered = NewCompletion();
        var capacityAllowed = NewCompletion();
        var admissions = 0;
        var capacities = 0;
        await using var load = new AgentDisplayHistoryLoad(source, "display-load", () => true,
            async token =>
            {
                if (Interlocked.Increment(ref capacities) == 2)
                {
                    capacityEntered.TrySetResult();
                    await capacityAllowed.Task.WaitAsync(token);
                }
            },
            async (_, token) =>
            {
                if (Interlocked.Increment(ref admissions) == 1)
                {
                    receiptEntered.TrySetResult();
                    await receiptAllowed.Task.WaitAsync(token);
                }
            }, _ => Task.CompletedTask);
        try
        {
            await receiptEntered.Task;
            Assert.False(load.InitialDisplayReady.IsCompleted);
            receiptAllowed.TrySetResult();
            await load.InitialDisplayReady;
            await capacityEntered.Task;
            Assert.Equal(1, source.Reads);
            Assert.False(load.HistoryHydrated.IsCompleted);
        }
        finally
        {
            receiptAllowed.TrySetResult();
            capacityAllowed.TrySetResult();
        }
        await load.HistoryHydrated;
        Assert.Equal(2, admissions);
    }

    [Fact]
    public async Task Load_RetiredGenerationRejectsLateReadAndReleasesItsSnapshot()
    {
        var source = new ControlledStore(await CreateStoreAsync(201));
        source.IgnoreReadCancellation = true;
        var entered = NewCompletion();
        var finish = NewCompletion();
        source.BeforeRead = async (_, _) =>
        {
            entered.TrySetResult();
            await finish.Task;
        };
        var current = true;
        var admissions = 0;
        var load = new AgentDisplayHistoryLoad(source, "display-load", () => current,
            _ => Task.CompletedTask, (_, _) =>
            {
                admissions++;
                return Task.CompletedTask;
            }, _ => Task.CompletedTask);
        await entered.Task;
        current = false;
        var disposing = load.DisposeAsync().AsTask();
        finish.TrySetResult();
        await disposing;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.InitialDisplayReady);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.HistoryHydrated);
        Assert.Equal(0, admissions);
        Assert.Equal(1, source.Releases);
        await load.DisposeAsync();
    }

    [Fact]
    public async Task Load_OlderReadFailureRetainsRecentReceiptAndDoesNotClaimHydrationComplete()
    {
        var source = new ControlledStore(await CreateStoreAsync(201));
        var failure = new IOException("synthetic display read failure");
        source.BeforeRead = (number, _) => number == 2 ? Task.FromException(failure) : Task.CompletedTask;
        var accepted = 0;
        var load = new AgentDisplayHistoryLoad(source, "display-load", () => true,
            _ => Task.CompletedTask, (batch, _) =>
            {
                accepted += batch.Page.Messages.Length;
                return Task.CompletedTask;
            }, _ => Task.CompletedTask);
        await load.InitialDisplayReady;
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => load.HistoryHydrated));
        Assert.Equal(200, accepted);
        Assert.Equal(1, source.Releases);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(async () => await load.DisposeAsync()));
    }

    [Fact]
    public async Task Load_InvalidEmptyEofDoesNotPublishSuccessfulEmptyHistory()
    {
        var source = new ControlledStore(await CreateStoreAsync(1))
        {
            Transform = _ => new() { Messages = [] },
        };
        var admissions = 0;
        var load = new AgentDisplayHistoryLoad(source, "display-load", () => true,
            _ => Task.CompletedTask, (_, _) =>
            {
                admissions++;
                return Task.CompletedTask;
            }, _ => Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidDataException>(() => load.InitialDisplayReady);
        await Assert.ThrowsAsync<InvalidDataException>(() => load.HistoryHydrated);
        Assert.Equal(0, admissions);
        Assert.Equal(1, source.Releases);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await load.DisposeAsync());
    }

    [Fact]
    public async Task Load_ReadAndCleanupFailuresBothRemainObservable()
    {
        var readFailure = new IOException("synthetic read failure");
        var cleanupFailure = new IOException("synthetic cleanup failure");
        var source = new ControlledStore(await CreateStoreAsync(1))
        {
            BeforeRead = (_, _) => Task.FromException(readFailure),
            ReleaseFailure = cleanupFailure,
        };
        var load = new AgentDisplayHistoryLoad(source, "display-load", () => true,
            _ => Task.CompletedTask, (_, _) => Task.CompletedTask, _ => Task.CompletedTask);
        Assert.Same(readFailure, await Assert.ThrowsAsync<IOException>(() => load.InitialDisplayReady));
        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => load.HistoryHydrated);
        Assert.Equal(new[] { readFailure, cleanupFailure }, aggregate.InnerExceptions);
        await Assert.ThrowsAsync<AggregateException>(async () => await load.DisposeAsync());
    }

    [Theory]
    [InlineData("early-eof")]
    [InlineData("duplicate")]
    [InlineData("descending")]
    [InlineData("wrong-cursor")]
    public async Task Load_InvalidPageIsRejectedBeforeItsProjectionReceipt(string invalid)
    {
        var source = new ControlledStore(await CreateStoreAsync(201))
        {
            Transform = page => invalid switch
            {
                "early-eof" => page with { Continuation = null },
                "duplicate" => page with { Messages = [page.Messages[0], page.Messages[0]] },
                "descending" => page with { Messages = page.Messages.Reverse().ToArray() },
                _ => page with { Continuation = page.Messages[^1].Position },
            },
        };
        var admissions = 0;
        var load = new AgentDisplayHistoryLoad(source, "display-load", () => true,
            _ => Task.CompletedTask, (_, _) =>
            {
                admissions++;
                return Task.CompletedTask;
            }, _ => Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidDataException>(() => load.InitialDisplayReady);
        await Assert.ThrowsAsync<InvalidDataException>(() => load.HistoryHydrated);
        Assert.Equal(0, admissions);
        Assert.Equal(1, source.Reads);
        Assert.Equal(1, source.Releases);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await load.DisposeAsync());
    }

    [Fact]
    public async Task Load_OverlappingOlderPageCannotRepublishAnAcceptedOccurrence()
    {
        AgentDisplayHistoryMessage? overlap = null;
        var source = new ControlledStore(await CreateStoreAsync(201))
        {
            Transform = page =>
            {
                if (overlap is not null) return page with { Messages = [overlap] };
                overlap = page.Messages[0];
                return page;
            },
        };
        var accepted = 0;
        var load = new AgentDisplayHistoryLoad(source, "display-load", () => true,
            _ => Task.CompletedTask, (batch, _) =>
            {
                accepted += batch.Page.Messages.Length;
                return Task.CompletedTask;
            }, _ => Task.CompletedTask);
        await load.InitialDisplayReady;
        await Assert.ThrowsAsync<InvalidDataException>(() => load.HistoryHydrated);
        Assert.Equal(200, accepted);
        Assert.Equal(2, source.Reads);
        Assert.Equal(1, source.Releases);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await load.DisposeAsync());
    }

    private static async Task<InMemoryAgentPersistenceStore> CreateStoreAsync(int count)
    {
        var store = new InMemoryAgentPersistenceStore();
        var messages = Enumerable.Range(0, count).Select(index => new ChatMessage(ChatRole.Assistant, [
            new TextContent($"ordinary-{index}"),
            new FunctionCallContent($"call-{index}", "read",
                new Dictionary<string, object?> { ["body"] = new string('p', 4096) }),
        ])).ToArray();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "display-load" },
            NewMessages = messages,
        });
        return store;
    }

    private static TaskCompletionSource NewCompletion()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ControlledStore(IAgentDisplayHistoryPrefixStore backing) : IAgentDisplayHistoryPrefixStore
    {
        internal int Reads;
        internal int Releases;
        internal int ToolReads;
        internal Func<int, CancellationToken, Task>? BeforeRead;
        internal Func<AgentDisplayHistoryPage, AgentDisplayHistoryPage>? Transform;
        internal bool IgnoreReadCancellation;
        internal Exception? ReleaseFailure;
        internal readonly List<ReadAgentDisplayHistoryRequest> Requests = [];

        public ValueTask<AgentDisplayRestoreMessage[]> ReadDisplayRestoreAsync(
            AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default)
            => backing.ReadDisplayRestoreAsync(snapshot, cancellationToken);

        public ValueTask<AgentDisplayHistoryPage> ReadDisplayOccurrencesAsync(
            AgentDisplayHistorySnapshot snapshot, IReadOnlyList<AgentDisplayHistoryPosition> positions,
            CancellationToken cancellationToken = default)
            => backing.ReadDisplayOccurrencesAsync(snapshot, positions, cancellationToken);

        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(
            ReadMessagesRequest request, CancellationToken cancellationToken = default)
            => backing.OpenDisplayHistoryAsync(request, cancellationToken);

        public async ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(
            ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
        {
            this.Requests.Add(request);
            var number = Interlocked.Increment(ref this.Reads);
            if (this.BeforeRead is { } before) await before(number, cancellationToken);
            var page = await backing.ReadDisplayHistoryAsync(
                request, this.IgnoreReadCancellation ? CancellationToken.None : cancellationToken);
            return this.Transform?.Invoke(page) ?? page;
        }

        public ValueTask<AIContent> ReadDisplayToolPayloadAsync(
            ReadAgentDisplayToolPayloadRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.ToolReads);
            return backing.ReadDisplayToolPayloadAsync(request, cancellationToken);
        }

        public async ValueTask ReleaseDisplayHistoryAsync(
            AgentDisplayHistorySnapshot snapshot, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.Releases);
            await backing.ReleaseDisplayHistoryAsync(snapshot, cancellationToken);
            if (this.ReleaseFailure is { } failure) throw failure;
        }
    }
}
