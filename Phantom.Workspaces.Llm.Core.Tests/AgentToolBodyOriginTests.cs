using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class AgentToolBodyOriginTests
{
    [Fact]
    public async Task RestartSeal_RejectsNewAdmissionAndWaitsForTheExactPreviouslyAdmittedRead()
    {
        await using var archive = new AgentDisplayToolPayloadArchive();
        await using var origin = new AgentToolBodyOrigin(archive, "local-restart", CancellationToken.None);
        var content = AgentChatPayloadCapture.Capture(
            new FunctionResultContent("retained", new string('b', 65536))).Value;
        using var publication = origin.RetainCaptured(new(Guid.NewGuid(), new(1), new(1), 7), 0, content);
        var request = new ReadAgentDisplayToolPayloadRequest
        {
            AgentSessionId = "local-restart", Payload = publication.Reference,
        };
        using var admitted = origin.AcquireRead(request, CancellationToken.None);
        var retirement = origin.SealForRestartAsync().AsTask();
        Assert.Same(retirement, origin.SealForRestartAsync().AsTask());
        Assert.Same(retirement, origin.DisposeAsync().AsTask());
        publication.Dispose();
        Assert.False(retirement.IsCompleted);
        Assert.False(origin.LifetimeToken.IsCancellationRequested);
        Assert.Throws<ObjectDisposedException>(() => origin.AcquireRead(request, CancellationToken.None));
        Assert.Throws<ObjectDisposedException>(() => origin.RetainCaptured(
            new(Guid.NewGuid(), new(1), new(1), 8), 0, content));
        Assert.Equal(JsonSerializer.Serialize<AIContent>(content, AIJsonUtilities.DefaultOptions),
            JsonSerializer.Serialize(admitted.Capture(CancellationToken.None, null), AIJsonUtilities.DefaultOptions));
        admitted.Dispose();
        admitted.Dispose();
        await retirement;
        Assert.Equal(0, archive.Ownership.Records);
        Assert.Equal(archive.LeaseOwnership.AdmittedRecords, archive.LeaseOwnership.RetiredRecords);
    }

    [Fact]
    public async Task OrdinaryRetirement_CancelsButDoesNotPretendToDrainAnAdmittedRead()
    {
        await using var archive = new AgentDisplayToolPayloadArchive();
        await using var origin = new AgentToolBodyOrigin(archive, "ordinary-close", CancellationToken.None);
        var content = AgentChatPayloadCapture.Capture(new FunctionResultContent("held", "complete")).Value;
        using var publication = origin.RetainCaptured(new(Guid.NewGuid(), new(1), new(1), 1), 0, content);
        using var admitted = origin.AcquireRead(new()
        {
            AgentSessionId = "ordinary-close", Payload = publication.Reference,
        }, CancellationToken.None);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = origin.LifetimeToken.Register(() => cancelled.TrySetResult());
        var retirement = origin.DisposeAsync().AsTask();
        publication.Dispose();
        await cancelled.Task;
        Assert.False(retirement.IsCompleted);
        Assert.ThrowsAny<OperationCanceledException>(() => admitted.Capture(CancellationToken.None, null));
        admitted.Dispose();
        await retirement;
        Assert.Equal(0, archive.Ownership.Records);
    }

    [Fact]
    public async Task RetiredReferenceAuthenticatesExactIssuedIdentityWithoutKeepingItsBody()
    {
        await using var archive = new AgentDisplayToolPayloadArchive();
        await using var origin = new AgentToolBodyOrigin(archive, "signed-reference", CancellationToken.None);
        var captured = AgentChatPayloadCapture.CaptureMessage(new()
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionResultContent("exact", new string('b', 65536))],
        });
        var publication = origin.RetainCaptured(new(Guid.NewGuid(), new(1), new(1), 7),
            0, captured.Value.Contents[0]);
        var reference = publication.Reference;
        Assert.True(origin.AuthenticatesReference(reference));
        publication.Dispose();
        Assert.Equal(0, archive.Ownership.Records);
        Assert.True(origin.AuthenticatesReference(reference));
        Assert.False(origin.AuthenticatesReference(reference with { Revision = reference.Revision + 1 }));
        Assert.False(origin.AuthenticatesReference(reference with { ContentIndex = reference.ContentIndex + 1 }));
        Assert.False(origin.AuthenticatesReference(reference with { OriginId = "other" }));
        Assert.False(origin.AuthenticatesReference(reference with { Occurrence = reference.Occurrence[..^1] + "z" }));
        await using var otherArchive = new AgentDisplayToolPayloadArchive();
        Assert.False(otherArchive.AuthenticatesReference(reference, origin.Id));
        Assert.Throws<KeyNotFoundException>(() => origin.Read(new()
        {
            AgentSessionId = "signed-reference", Payload = reference,
        }, CancellationToken.None));
    }

    [Theory]
    [InlineData(false, 131072)]
    [InlineData(true, 262144)]
    public async Task PreparedBodiesSurviveOrdinaryRootReplacementWithoutRecapture(bool result, int size)
    {
        await using var source = new AgentChatPresentationSource(
            new InMemoryAgentPersistenceStore(), new AgentChatHistoryCollection());
        await source.InitializeAsync("body-origin", CancellationToken.None);
        source.BeginRuntimePublication();
        await using var origin = await source.OpenToolBodyOriginAsync(CancellationToken.None);
        var first = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        AIContent content = result
            ? new FunctionResultContent("repeated", new Dictionary<string, object?> { ["complete"] = new string('b', size) })
            : new FunctionCallContent("repeated", "synthetic",
                new Dictionary<string, object?> { ["complete"] = new string('b', size) });
        var expected = JsonSerializer.Serialize(content, AIJsonUtilities.DefaultOptions);
        var prepared = AgentChatPayloadCapture.CaptureMessage(new() { Role = ChatRole.Assistant, Contents = [content] });
        var identity = new AgentDisplayToolPayloadArchive.Identity(Guid.NewGuid(), new(1), new(1), 7);
        Assert.Throws<InvalidOperationException>(() => origin.RetainCaptured(identity, 0, content));
        using var owner = origin.RetainCaptured(identity, 0, prepared.Value.Contents[0]);
        if (content is FunctionCallContent call) call.Arguments!["complete"] = "new producer value";
        else ((FunctionResultContent)content).Result = "new producer value";
        var metadata = owner.CreateProjection();
        Assert.Equal(origin.Id, owner.Reference.OriginId);
        Assert.Equal(owner.Reference, AgentDisplayHistorySerialization.LazyPayloadReference(metadata));
        var request = new ReadAgentDisplayToolPayloadRequest
        {
            AgentSessionId = first.Snapshot.AgentSessionId, Payload = owner.Reference,
        };
        await Assert.ThrowsAsync<KeyNotFoundException>(() => first.ReadDisplayToolPayloadAsync(request).AsTask());
        var snapshot = first.Snapshot;
        await first.DisposeAsync();
        await using var next = await source.SubscribeAsync(_ => { }, CancellationToken.None);
        Assert.NotEqual(snapshot.SnapshotId, next.Snapshot.SnapshotId);
        Assert.Equal(expected, JsonSerializer.Serialize(origin.Read(request, CancellationToken.None), AIJsonUtilities.DefaultOptions));
        using var moved = origin.RetainCaptured(identity, 2, prepared.Value.Contents[0]);
        Assert.NotEqual(owner.Reference, moved.Reference);
        Assert.Equal(0, owner.Reference.ContentIndex);
        Assert.Equal(2, moved.Reference.ContentIndex);
        Assert.Equal(expected, JsonSerializer.Serialize(
            origin.Read(request with { Payload = moved.Reference }, CancellationToken.None), AIJsonUtilities.DefaultOptions));
        Assert.Equal(expected, JsonSerializer.Serialize(origin.Read(request, CancellationToken.None), AIJsonUtilities.DefaultOptions));
        using var changed = origin.RetainCaptured(identity with { Revision = 8 }, 2, AgentChatPayloadCapture.Capture(content).Value);
        Assert.Equal(JsonSerializer.Serialize(content, AIJsonUtilities.DefaultOptions), JsonSerializer.Serialize(
            origin.Read(request with { Payload = changed.Reference }, CancellationToken.None), AIJsonUtilities.DefaultOptions));
        Assert.Equal(0, source.PrivateToolPayloadCaptures);
        Assert.Equal(2, source.PrivateToolPayloadOwnership.Records);
        Assert.Empty((await next.ReadDisplayHistoryAsync(new() { Snapshot = next.Snapshot })).Messages);
    }

    [Fact]
    public async Task OriginRetirementWaitsForPublicationAndRejectsCrossOriginOrCancelledReads()
    {
        await using var source = new AgentChatPresentationSource(
            new InMemoryAgentPersistenceStore(), new AgentChatHistoryCollection());
        await source.InitializeAsync("body-origin", CancellationToken.None);
        await using var first = await source.OpenToolBodyOriginAsync(CancellationToken.None);
        await using var second = await source.OpenToolBodyOriginAsync(CancellationToken.None);
        var content = AgentChatPayloadCapture.Capture(new FunctionCallContent("repeated", "synthetic",
            new Dictionary<string, object?> { ["complete"] = "exact" })).Value;
        var identity = new AgentDisplayToolPayloadArchive.Identity(Guid.NewGuid(), new(1), new(1), 1);
        using var owner = first.RetainCaptured(identity, 0, content);
        using var other = second.RetainCaptured(identity, 0, content);
        var request = new ReadAgentDisplayToolPayloadRequest { AgentSessionId = "body-origin", Payload = owner.Reference };
        Assert.Throws<KeyNotFoundException>(() => second.Read(request, CancellationToken.None));
        Assert.Throws<KeyNotFoundException>(() => first.Read(request with { AgentSessionId = "another-session" }, CancellationToken.None));
        Assert.Throws<KeyNotFoundException>(() => first.Read(
            request with { Payload = request.Payload with { OriginId = second.Id } }, CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => first.Read(request, cancelled.Token));
        var retirement = first.DisposeAsync().AsTask();
        Assert.False(retirement.IsCompleted);
        Assert.Same(retirement, first.DisposeAsync().AsTask());
        Assert.Throws<ObjectDisposedException>(() => first.Read(request, CancellationToken.None));
        Assert.Throws<ObjectDisposedException>(() => first.RetainCaptured(identity, 0, content));
        owner.Dispose();
        owner.Dispose();
        await retirement;
        Assert.Equal("exact", Assert.IsType<FunctionCallContent>(second.Read(
            request with { Payload = other.Reference }, CancellationToken.None)).Arguments!["complete"]);
        other.Dispose();
        await second.DisposeAsync();
        Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
        Assert.Equal(0, source.PrivateToolPayloadLeaseOwnership.Records);
        Assert.Equal(source.PrivateToolPayloadOwnership.AdmittedBytes, source.PrivateToolPayloadOwnership.RetiredBytes);
        Assert.Equal(source.PrivateToolPayloadLeaseOwnership.AdmittedRecords, source.PrivateToolPayloadLeaseOwnership.RetiredRecords);
    }
}
