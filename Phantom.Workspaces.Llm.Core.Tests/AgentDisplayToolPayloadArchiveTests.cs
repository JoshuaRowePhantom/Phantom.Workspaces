using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;
using Xunit.Abstractions;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class AgentDisplayToolPayloadArchiveTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(131072, false)]
    [InlineData(262144, false)]
    [InlineData(131072, true)]
    [InlineData(262144, true)]
    public async Task PrivateReference_ReadsExactFrozenVersionWithoutPublishingHeavyBody(int size, bool result)
    {
        await using var source = new AgentChatPresentationSource(
            new InMemoryAgentPersistenceStore(), new AgentChatHistoryCollection());
        await source.InitializeAsync("private-tool-body", CancellationToken.None);
        source.BeginRuntimePublication();
        await using var subscription = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        var body = new string('p', size);
        AIContent content = result
            ? new FunctionResultContent("repeated-call-id", JsonSerializer.SerializeToElement(new { complete = body }))
            : new FunctionCallContent("repeated-call-id", "synthetic",
                new Dictionary<string, object?> { ["complete"] = JsonSerializer.SerializeToElement(body) })
                { InformationalOnly = true };
        content.AdditionalProperties = new() { ["metadata"] = "preserved" };
        var expected = JsonSerializer.Serialize(content, AIJsonUtilities.DefaultOptions);
        var identity = new AgentDisplayToolPayloadArchive.Identity(Guid.NewGuid(), new(1), new(7), 3);
        using var retained = subscription.RetainPrivateToolPayload(identity, 2, content);
        var metadata = retained.CreateProjection();
        var encoded = JsonSerializer.Serialize<AIContent>(metadata, AIJsonUtilities.DefaultOptions);
        Assert.DoesNotContain(body, encoded, StringComparison.Ordinal);
        Assert.Equal(retained.Reference, AgentDisplayHistorySerialization.LazyPayloadReference(metadata));
        Assert.Equal("preserved", metadata.AdditionalProperties!["metadata"]);
        if (result) Assert.Null(Assert.IsType<FunctionResultContent>(metadata).Result);
        else
        {
            Assert.Null(Assert.IsType<FunctionCallContent>(metadata).Arguments);
            Assert.True(Assert.IsType<FunctionCallContent>(metadata).InformationalOnly);
        }
        if (content is FunctionCallContent call) call.Arguments!["complete"] = "new producer value";
        else ((FunctionResultContent)content).Result = "new producer value";
        metadata.AdditionalProperties["metadata"] = "mutated display metadata";
        using var repeated = subscription.RetainPrivateToolPayload(identity, 2, content);
        Assert.Equal(retained.Reference, repeated.Reference);
        Assert.Equal(1, source.PrivateToolPayloadCaptures);
        var read = await subscription.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = subscription.Snapshot.AgentSessionId, Payload = retained.Reference,
        });
        Assert.Equal(expected, JsonSerializer.Serialize(read, AIJsonUtilities.DefaultOptions));
        if (read is FunctionCallContent readCall) readCall.Arguments!["complete"] = "mutated reader value";
        else ((FunctionResultContent)read).Result = "mutated reader value";
        using var changed = subscription.RetainPrivateToolPayload(identity with { Revision = 4 }, 2, content);
        Assert.NotEqual(retained.Reference, changed.Reference);
        Assert.Equal(2, source.PrivateToolPayloadCaptures);
        var changedRead = await subscription.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = subscription.Snapshot.AgentSessionId, Payload = changed.Reference,
        });
        Assert.Equal(JsonSerializer.Serialize(content, AIJsonUtilities.DefaultOptions),
            JsonSerializer.Serialize(changedRead, AIJsonUtilities.DefaultOptions));
        var oldRead = await subscription.ReadDisplayToolPayloadAsync(new()
        {
            AgentSessionId = subscription.Snapshot.AgentSessionId, Payload = retained.Reference,
        });
        Assert.Equal(expected, JsonSerializer.Serialize(oldRead, AIJsonUtilities.DefaultOptions));
        var page = await subscription.ReadDisplayHistoryAsync(new() { Snapshot = subscription.Snapshot });
        Assert.Empty(page.Messages);
        Assert.Equal(0, subscription.Snapshot.Count);
        Assert.Equal(2, source.PrivateToolPayloadOwnership.PeakRecords);
        Assert.Equal(6, source.PrivateToolPayloadLeaseOwnership.PeakRecords);
        output.WriteLine($"Private body: characters={size}, result={result}, metadata-UTF8={Encoding.UTF8.GetByteCount(encoded)}, captured-versions={source.PrivateToolPayloadCaptures}, bodies={source.PrivateToolPayloadOwnership}, leases={source.PrivateToolPayloadLeaseOwnership}");
    }

    [Fact]
    public async Task EqualTokensAndCallIds_DoNotCrossOwnerOrArchiveNamespaces()
    {
        await using var first = new AgentDisplayToolPayloadArchive();
        await using var second = new AgentDisplayToolPayloadArchive();
        var identity = new AgentDisplayToolPayloadArchive.Identity(Guid.NewGuid(), new(1), new(1), 1);
        using var original = first.Retain(identity, 0, Call("first"), "scope");
        using var otherOwner = first.Retain(identity with { OwnerId = Guid.NewGuid() }, 0, Call("other owner"), "scope");
        using var otherArchive = second.Retain(identity, 0, Call("other archive"), "scope");
        Assert.NotEqual(original.Reference, otherOwner.Reference);
        Assert.NotEqual(original.Reference, otherArchive.Reference);
        using var read = first.AcquireRead(original.Reference, "scope");
        Assert.Equal("first", Assert.IsType<FunctionCallContent>(read.Capture()).Arguments!["complete"]);
        Assert.Throws<KeyNotFoundException>(() => first.AcquireRead(otherArchive.Reference, "scope"));
        Assert.Throws<KeyNotFoundException>(() => first.AcquireRead(original.Reference with { Revision = 2 }, "scope"));
        Assert.Throws<KeyNotFoundException>(() => first.AcquireRead(original.Reference with { ContentIndex = 1 }, "scope"));
    }

    [Fact]
    public async Task ActualReadAndPublicationRetirement_ControlDrainAndExactlyOnceAccounting()
    {
        var archive = new AgentDisplayToolPayloadArchive();
        var identity = new AgentDisplayToolPayloadArchive.Identity(Guid.NewGuid(), new(1), new(1), 0);
        var first = archive.Retain(identity, 0, Call("complete"), "scope");
        var second = archive.Retain(identity, 0, Call("not a new admitted revision"), "scope");
        var reference = first.Reference;
        var read = archive.AcquireRead(reference, "scope");
        var admitted = archive.Ownership;
        Assert.Equal(1, admitted.Records);
        Assert.Equal(1, admitted.AdmittedRecords);
        Assert.Equal(4, archive.LeaseOwnership.Records);
        Assert.True(admitted.Bytes > 0);
        first.Dispose();
        first.Dispose();
        Assert.Equal(3, archive.LeaseOwnership.Records);
        Assert.Equal(admitted, archive.Ownership);
        second.Dispose();
        Assert.Throws<KeyNotFoundException>(() => archive.AcquireRead(reference, "scope"));
        Assert.Equal(admitted, archive.Ownership);
        Assert.Equal(1, archive.LeaseOwnership.Records);
        var retirement = archive.DisposeAsync().AsTask();
        Assert.False(retirement.IsCompleted);
        Assert.Throws<ObjectDisposedException>(() => archive.Retain(identity, 0, Call("not admitted"), "scope"));
        Assert.Throws<ObjectDisposedException>(() => archive.AcquireRead(reference, "scope"));
        Assert.Equal("complete", Assert.IsType<FunctionCallContent>(read.Capture()).Arguments!["complete"]);
        read.Dispose();
        read.Dispose();
        await retirement;
        await archive.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => read.Capture());
        var retired = archive.Ownership;
        Assert.Equal(0, retired.Records);
        Assert.Equal(0, retired.Bytes);
        Assert.Equal(admitted.PeakRecords, retired.PeakRecords);
        Assert.Equal(admitted.PeakBytes, retired.PeakBytes);
        Assert.Equal(admitted.AdmittedRecords, retired.RetiredRecords);
        Assert.Equal(admitted.AdmittedBytes, retired.RetiredBytes);
        var retiredLeases = archive.LeaseOwnership;
        Assert.Equal(0, retiredLeases.Records);
        Assert.Equal(0, retiredLeases.Bytes);
        Assert.Equal(4, retiredLeases.PeakRecords);
        Assert.Equal(retiredLeases.AdmittedRecords, retiredLeases.RetiredRecords);
        Assert.Equal(retiredLeases.AdmittedBytes, retiredLeases.RetiredBytes);
    }

    [Fact]
    public async Task InvalidAdmissionAndCancelledRead_DoNotInventOwnershipOrNewVersions()
    {
        await using var archive = new AgentDisplayToolPayloadArchive();
        var identity = new AgentDisplayToolPayloadArchive.Identity(Guid.NewGuid(), new(1), new(1), 1);
        foreach (var invalid in new[]
        {
            identity with { OwnerId = Guid.Empty }, identity with { Message = new(0) },
            identity with { Content = new(0) }, identity with { Revision = -1 },
        })
            Assert.Throws<ArgumentException>(() => archive.Retain(invalid, 0, Call("body"), "scope"));
        Assert.Throws<ArgumentException>(() => archive.Retain(identity, 0, new TextContent("ordinary"), "scope"));
        Assert.Throws<ArgumentException>(() => archive.Retain(identity, 0, Call("body"), ""));
        Assert.Throws<ArgumentOutOfRangeException>(() => archive.Retain(identity, -1, Call("body"), "scope"));
        Assert.Equal(0, archive.Ownership.Records);
        Assert.Equal(0, archive.LeaseOwnership.Records);
        using var retained = archive.Retain(identity, 0, Call("complete"), "scope");
        Assert.Throws<InvalidDataException>(() => archive.Retain(identity, 1, Call("changed position"), "scope"));
        Assert.Throws<KeyNotFoundException>(() => archive.AcquireRead(retained.Reference, "other snapshot"));
        using var read = archive.AcquireRead(retained.Reference, "scope");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => read.Capture(cancelled.Token));
        Assert.Equal("complete", Assert.IsType<FunctionCallContent>(read.Capture()).Arguments!["complete"]);
        Assert.Equal(1, archive.Captures);
        Assert.Equal(1, archive.Ownership.Records);
        Assert.Equal(3, archive.LeaseOwnership.Records);
    }

    [Fact]
    public async Task SameImmutableBody_IsSharedButReferencesRemainSnapshotScoped()
    {
        await using var source = new AgentChatPresentationSource(
            new InMemoryAgentPersistenceStore(), new AgentChatHistoryCollection());
        await source.InitializeAsync("scoped-body", CancellationToken.None);
        source.BeginRuntimePublication();
        await using var first = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        await using var second = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        var identity = new AgentDisplayToolPayloadArchive.Identity(Guid.NewGuid(), new(1), new(1), 1);
        using var firstOwner = first.RetainPrivateToolPayload(identity, 0, Call("complete"));
        using var secondOwner = second.RetainPrivateToolPayload(identity, 0, Call("not a new admitted revision"));
        Assert.NotEqual(first.Snapshot.SnapshotId, second.Snapshot.SnapshotId);
        Assert.NotEqual(firstOwner.Reference, secondOwner.Reference);
        Assert.Equal(1, source.PrivateToolPayloadCaptures);
        Assert.Equal(1, source.PrivateToolPayloadOwnership.Records);
        var request = new ReadAgentDisplayToolPayloadRequest
        {
            AgentSessionId = first.Snapshot.AgentSessionId, Payload = firstOwner.Reference,
        };
        await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            await second.ReadDisplayToolPayloadAsync(request));
        var secondRead = await second.ReadDisplayToolPayloadAsync(request with { Payload = secondOwner.Reference });
        Assert.Equal("complete", Assert.IsType<FunctionCallContent>(secondRead).Arguments!["complete"]);
        firstOwner.Dispose();
        await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            await first.ReadDisplayToolPayloadAsync(request));
        Assert.Equal(1, source.PrivateToolPayloadOwnership.Records);
        var retained = await second.ReadDisplayToolPayloadAsync(request with { Payload = secondOwner.Reference });
        Assert.Equal("complete", Assert.IsType<FunctionCallContent>(retained).Arguments!["complete"]);
    }

    [Fact]
    public async Task SourceRetirement_WaitsForActualPublicationOwnerInsteadOfForcingSuccess()
    {
        var source = new AgentChatPresentationSource(
            new InMemoryAgentPersistenceStore(), new AgentChatHistoryCollection());
        await source.InitializeAsync("retiring-body", CancellationToken.None);
        source.BeginRuntimePublication();
        var subscription = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        var identity = new AgentDisplayToolPayloadArchive.Identity(Guid.NewGuid(), new(1), new(1), 1);
        var retained = subscription.RetainPrivateToolPayload(identity, 0, Call("complete"));
        var retiring = source.DisposeAsync().AsTask();
        try
        {
            await subscription.DisposeAsync();
            Assert.False(retiring.IsCompleted);
            Assert.Equal(1, source.PrivateToolPayloadOwnership.Records);
            Assert.Throws<ObjectDisposedException>(() =>
                subscription.RetainPrivateToolPayload(identity, 0, Call("not admitted")));
        }
        finally { retained.Dispose(); }
        await retiring;
        await subscription.DisposeAsync();
        await source.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => retained.CreateProjection());
        Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
        Assert.Equal(0, source.PrivateToolPayloadLeaseOwnership.Records);
        Assert.Equal(0, source.PrivateToolPayloadLeaseOwnership.Bytes);
    }

    [Fact]
    public async Task ReadAndPublicationLeases_RetireAllMetadataBeforeDrainCompletes()
    {
        var archive = new AgentDisplayToolPayloadArchive();
        var identity = new AgentDisplayToolPayloadArchive.Identity(Guid.NewGuid(), new(1), new(1), 1);
        var retained = archive.Retain(identity, 0, Call("complete"), "scope");
        var read = archive.AcquireRead(retained.Reference, "scope");
        var retirement = archive.DisposeAsync().AsTask();
        Assert.False(retirement.IsCompleted);
        read.Dispose();
        Assert.False(retirement.IsCompleted);
        Assert.Equal(1, archive.Ownership.Records);
        Assert.Equal(2, archive.LeaseOwnership.Records);
        retained.Dispose();
        await retirement;
        Assert.Equal(0, archive.Ownership.Records);
        Assert.Equal(0, archive.LeaseOwnership.Records);
        Assert.Equal(0, archive.LeaseOwnership.Bytes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PrefixReleaseFailures_DoNotBypassActualPrivateOwnerDrain(int roots)
    {
        var failure = new InvalidOperationException("Synthetic prefix release failure.");
        var store = new LegacyStore(failure, withPrefix: true, releaseTarget: roots);
        var source = new AgentChatPresentationSource(store, new AgentChatHistoryCollection());
        await source.InitializeAsync("failed-prefix-release", CancellationToken.None);
        var subscriptions = new List<AgentChatPresentationSource.Subscription>();
        for (var index = 0; index < roots; index++)
        {
            var subscription = await source.SubscribeAsync(_ => { }, CancellationToken.None);
            subscriptions.Add(subscription);
            var page = await subscription.ReadDisplayHistoryAsync(new() { Snapshot = subscription.Snapshot });
            Assert.Single(page.Messages);
        }
        store.FailReleases = true;
        var identity = new AgentDisplayToolPayloadArchive.Identity(Guid.NewGuid(), new(1), new(1), 1);
        var retained = subscriptions[0].RetainPrivateToolPayload(identity, 0, Call("complete"));
        var retiring = source.DisposeAsync().AsTask();
        try
        {
            await store.ReleaseEntered.Task;
            Assert.False(retiring.IsCompleted);
            Assert.Equal(1, source.PrivateToolPayloadOwnership.Records);
        }
        finally { retained.Dispose(); }
        if (roots == 1)
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => retiring));
        else
        {
            var errors = await Assert.ThrowsAsync<AggregateException>(() => retiring);
            Assert.Equal(roots, errors.InnerExceptions.Count);
            Assert.All(errors.InnerExceptions, error => Assert.Same(failure, error));
        }
        Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
        Assert.Equal(0, source.PrivateToolPayloadLeaseOwnership.Records);
        Assert.Equal(0, source.PrivateToolPayloadLeaseOwnership.Bytes);
    }

    [Fact]
    public async Task PrivateNamespaceFailure_DoesNotFallThroughToCanonicalOrLegacyStore()
    {
        foreach (var store in new IAgentDisplayHistoryStore[]
        {
            new InMemoryAgentPersistenceStore(), new LegacyStore(),
        })
        {
            await using var source = new AgentChatPresentationSource(store, new AgentChatHistoryCollection());
            await source.InitializeAsync("private-namespace", CancellationToken.None);
            source.BeginRuntimePublication();
            await using var subscription = await source.SubscribeAsync(_ => { }, CancellationToken.None);
            var identity = new AgentDisplayToolPayloadArchive.Identity(Guid.NewGuid(), new(1), new(1), 1);
            var retained = subscription.RetainPrivateToolPayload(identity, 0, Call("complete"));
            var request = new ReadAgentDisplayToolPayloadRequest
            {
                AgentSessionId = subscription.Snapshot.AgentSessionId, Payload = retained.Reference,
            };
            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await subscription.ReadDisplayToolPayloadAsync(request with { AgentSessionId = "other-session" }));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await subscription.ReadDisplayToolPayloadAsync(request, cancelled.Token));
            retained.Dispose();
            await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
                await subscription.ReadDisplayToolPayloadAsync(request));
            await subscription.DisposeAsync();
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await subscription.ReadDisplayToolPayloadAsync(request));
            Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
            Assert.Equal(0, source.PrivateToolPayloadOwnership.Bytes);
        }
    }

    private static FunctionCallContent Call(string body) => new("same", "synthetic",
        new Dictionary<string, object?> { ["complete"] = body });

    private sealed class LegacyStore(
        Exception? releaseFailure = null, bool withPrefix = false, int releaseTarget = 1) : IAgentDisplayHistoryStore
    {
        private int releases;
        internal bool FailReleases { get; set; }
        internal TaskCompletionSource ReleaseEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(ReadMessagesRequest request,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AgentDisplayHistorySnapshot
            {
                AgentSessionId = request.AgentSessionId, SnapshotId = Guid.NewGuid().ToString("N"),
                Count = withPrefix ? 1 : 0,
                LastPosition = withPrefix ? new() { Sequence = 0, Occurrence = "prefix" } : null,
            });

        public ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(ReadAgentDisplayHistoryRequest request,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AgentDisplayHistoryPage
            {
                Messages = withPrefix ? [new()
                {
                    Position = new() { Sequence = 0, Occurrence = "prefix" },
                    Message = new(ChatRole.Assistant, "ordinary"),
                    ToolPayloads = [],
                }] : [],
            });

        public ValueTask<AIContent> ReadDisplayToolPayloadAsync(ReadAgentDisplayToolPayloadRequest request,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Private references must not reach the legacy store.");

        public ValueTask ReleaseDisplayHistoryAsync(AgentDisplayHistorySnapshot snapshot,
            CancellationToken cancellationToken = default)
        {
            if (!this.FailReleases) return ValueTask.CompletedTask;
            if (Interlocked.Increment(ref this.releases) == releaseTarget) this.ReleaseEntered.TrySetResult();
            return releaseFailure is null ? ValueTask.CompletedTask : ValueTask.FromException(releaseFailure);
        }
    }
}
