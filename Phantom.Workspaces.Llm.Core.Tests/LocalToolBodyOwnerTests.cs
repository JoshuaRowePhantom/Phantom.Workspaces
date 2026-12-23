using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class LocalToolBodyOwnerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromotionProof_BindsExactFrozenCapturesAndRejectsUnpublishedMutableChanges(bool result)
    {
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), new());
        await source.InitializeAsync("promotion-proof", CancellationToken.None);
        await using var owner = await source.OpenLocalToolBodyOwnerAsync(_ => { }, CancellationToken.None);
        var body = new Dictionary<string, object?> { ["complete"] = "original complete body" };
        AIContent content = result ? new FunctionResultContent("call", body) : new FunctionCallContent("call", "tool", body);
        var run = new AgentChatRunningItem();
        run.Items.Add(new() { Role = ChatRole.Assistant, Contents = [content] });
        var tokens = run.OwnedItems.CaptureTokens()[0];
        var original = AgentChatPayloadCapture.CaptureMessage(run.Items[0]).Value;
        owner.ProjectSnapshot(run.PresentationOwnerId, [original], [tokens]);
        var originalReference = Assert.Single(owner.CurrentReferences());
        var reference = new AgentDisplayToolPayloadReference { Occurrence = "canonical-exact", Revision = 1, ContentIndex = 0 };
        AgentChatHistoryPromotion Capture()
        {
            var frozen = AgentChatPayloadCapture.CaptureMessage(run.Items[0]).Value;
            return new(run, run.OwnedItems.Revision, tokens)
            {
                Payloads = [AgentChatPayloadCapture.RequireCapturedToolPayload(frozen.Contents[0])],
                PayloadReferences = [reference],
            };
        }
        var promotion = Capture();
        var proof = Assert.IsType<AgentToolBodyPromotionTransfer>(owner.ProvePromotion(promotion, 0, reference));
        Assert.Equal(run.PresentationOwnerId, proof.OwnerId);
        Assert.Equal(run.OwnedItems.Revision, proof.OwnerRevision);
        Assert.Equal(tokens.Message, proof.Message);
        Assert.Equal(tokens.Contents[0], proof.Content);
        Assert.Equal(originalReference, proof.PreviousReference);
        Assert.Equal(reference, proof.Reference);
        Assert.Equal(AgentChatPayloadCapture.RequireCapturedToolPayload(original.Contents[0]).Version, proof.PreviousCaptureVersion);
        Assert.Equal(promotion.Payloads[0]!.Version, proof.CaptureVersion);
        Assert.NotEqual(proof.PreviousCaptureVersion, proof.CaptureVersion);
        Assert.Null(owner.ProvePromotion(promotion, 0, reference, _ => false));
        Assert.NotNull(owner.ProvePromotion(promotion, 0, reference, previous => previous == originalReference));
        Assert.Null(owner.ProvePromotion(promotion with { Owner = new() }, 0, reference));
        Assert.Null(owner.ProvePromotion(promotion with { Revision = promotion.Revision + 1 }, 0, reference));
        Assert.Null(owner.ProvePromotion(promotion with { Tokens = tokens with { Message = new(tokens.Message.Value + 1) } }, 0, reference));
        Assert.Null(owner.ProvePromotion(promotion with { Tokens = tokens with { Contents = [new(tokens.Contents[0].Value + 1)] } }, 0, reference));
        Assert.Null(owner.ProvePromotion(promotion with { Payloads = [] }, 0, reference));
        Assert.Null(owner.ProvePromotion(promotion, 0, reference with { ContentIndex = 1 }));
        Assert.Null(owner.ProvePromotion(promotion, 0, reference with { Revision = 2 }));
        Assert.Null(owner.ProvePromotion(promotion, 0, reference with { Occurrence = "wrong-occurrence" }));
        Assert.Null(owner.ProvePromotion(promotion, 0, reference with { OriginId = "foreign-origin" }));
        Assert.Null(owner.ProvePromotion(promotion, -1, reference));
        owner.ProjectSnapshot(run.PresentationOwnerId,
            [AgentChatPayloadCapture.CaptureMessage(run.Items[0]).Value], [tokens]);
        Assert.Equal(originalReference, Assert.Single(owner.CurrentReferences()));
        body["complete"] = "unpublished same-instance change";
        Assert.Null(owner.ProvePromotion(Capture(), 0, reference));
        Assert.NotNull(owner.ProvePromotion(promotion, 0, reference));
        owner.ProjectSnapshot(run.PresentationOwnerId,
            [AgentChatPayloadCapture.CaptureMessage(run.Items[0]).Value], [tokens]);
        Assert.NotEqual(originalReference, Assert.Single(owner.CurrentReferences()));
        Assert.Null(owner.ProvePromotion(promotion, 0, reference));
        Assert.NotNull(owner.ProvePromotion(Capture(), 0, reference));
        await owner.DisposeAsync();
    }

    [Fact]
    public async Task ExplicitRestart_KeepsOnlyExactImmutableReferencesUnderTheOriginalLocalOwner()
    {
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), new());
        await source.InitializeAsync("local-frozen-restart", CancellationToken.None);
        await using var owner = await source.OpenLocalToolBodyOwnerAsync(_ => { }, CancellationToken.None);
        var original = new FunctionCallContent("frozen", "synthetic",
            new Dictionary<string, object?> { ["complete"] = new string('x', 65536) });
        var expected = System.Text.Json.JsonSerializer.Serialize<AIContent>(original, AIJsonUtilities.DefaultOptions);
        var run = new AgentChatRunningItem();
        run.Items.Add(new() { Role = ChatRole.Assistant, Contents = [original] });
        var captured = AgentChatPayloadCapture.CaptureMessage(run.Items[0]).Value;
        var tokens = run.OwnedItems.CaptureTokens();
        owner.ProjectSnapshot(run.PresentationOwnerId, [captured], tokens);
        var reference = Assert.Single(owner.CurrentReferences());
        using var pin = owner.RetainReference(reference);
        original.Arguments!["complete"] = "mutated producer";
        source.RetainLocalReferencesForRuntimeRestart();
        await source.DisposeAsync();
        source.RetainLocalReferencesForRuntimeRestart();
        Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
        Assert.Equal([reference], owner.CurrentReferences());
        Assert.Equal(expected, System.Text.Json.JsonSerializer.Serialize(
            await owner.ReadAsync(reference, CancellationToken.None), AIJsonUtilities.DefaultOptions));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            owner.ReadAsync(reference with { Revision = reference.Revision + 1 }, CancellationToken.None));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            owner.ReadAsync(reference with { OriginId = "another-origin" }, CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner.ReadAsync(reference, cancelled.Token));
        Assert.Throws<ObjectDisposedException>(() => owner.ProjectSnapshot(run.PresentationOwnerId, [captured], tokens));
        var retirement = owner.DisposeAsync().AsTask();
        Assert.False(retirement.IsCompleted);
        pin.Dispose();
        await retirement;
        await Assert.ThrowsAsync<ObjectDisposedException>(() => owner.ReadAsync(reference, CancellationToken.None));
    }

    [Fact]
    public async Task OrdinarySourceDisposal_DoesNotGrantFrozenReadsAndWaitsForActualLocalOwnership()
    {
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), new());
        await source.InitializeAsync("local-ordinary-close", CancellationToken.None);
        await using var owner = await source.OpenLocalToolBodyOwnerAsync(_ => { }, CancellationToken.None);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = owner.SourceLifetimeToken.Register(() => cancelled.TrySetResult());
        var run = new AgentChatRunningItem();
        run.Items.Add(new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent("held", "complete")] });
        owner.ProjectSnapshot(run.PresentationOwnerId,
            [AgentChatPayloadCapture.CaptureMessage(run.Items[0]).Value], run.OwnedItems.CaptureTokens());
        var reference = Assert.Single(owner.CurrentReferences());
        var retirement = source.DisposeAsync().AsTask();
        await cancelled.Task;
        Assert.False(retirement.IsCompleted);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner.ReadAsync(reference, CancellationToken.None));
        await owner.DisposeAsync();
        await retirement;
        Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualReadLease_SurvivesSupersessionAndCallerWaitCancellationUntilCaptureCompletes(bool cancelWait)
    {
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), new());
        await source.InitializeAsync("local-actual-read", CancellationToken.None);
        var replacementRetired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var owner = await source.OpenLocalToolBodyOwnerAsync(
            _ => replacementRetired.TrySetResult(), CancellationToken.None);
        var run = new AgentChatRunningItem();
        run.Items.Add(new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent("held", "complete original")] });
        AgentChatHistoryItem[] Capture() => [AgentChatPayloadCapture.CaptureMessage(run.Items[0]).Value];
        owner.ProjectSnapshot(run.PresentationOwnerId, Capture(), run.OwnedItems.CaptureTokens());
        var original = Assert.Single(owner.CurrentReferences());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        owner.BeforeReadCapture = () =>
        {
            owner.BeforeReadCapture = null;
            entered.TrySetResult();
            release.Wait();
        };
        var read = owner.ReadAsync(original, CancellationToken.None);
        try
        {
            await entered.Task;
            run.Items[0] = run.Items[0] with { Contents = [new FunctionResultContent("held", "complete replacement")] };
            owner.ProjectSnapshot(run.PresentationOwnerId, Capture(), run.OwnedItems.CaptureTokens());
            owner.Acknowledge(owner.CaptureRetirements());
            Assert.Equal(1, owner.SupersededCount);
            Assert.Equal("complete replacement", Assert.IsType<FunctionResultContent>(
                await owner.ReadAsync(Assert.Single(owner.CurrentReferences()), CancellationToken.None)).Result);
            if (cancelWait)
            {
                using var waiting = new CancellationTokenSource();
                var caller = read.WaitAsync(waiting.Token);
                waiting.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller);
            }
            Assert.False(read.IsCompleted);
            var retirement = owner.DisposeAsync().AsTask();
            Assert.False(retirement.IsCompleted);
            await replacementRetired.Task;
            Assert.Equal(1, source.PrivateToolPayloadOwnership.Records);
            release.Set();
            Assert.Equal("complete original", Assert.IsType<FunctionResultContent>(await read).Result);
            await retirement;
            Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
        }
        finally
        {
            release.Set();
            await read;
        }
    }

    [Fact]
    public async Task IndivisiblePublicationPressure_DoesNotAdmitAgainAfterAnInsufficientPartialRelease()
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), history);
        await source.InitializeAsync("local-indivisible", CancellationToken.None);
        await using var owner = await source.OpenLocalToolBodyOwnerAsync(_ => { }, CancellationToken.None);
        var run = new AgentChatRunningItem();
        run.Items.Add(new()
        {
            Role = ChatRole.Tool,
            Contents = Enumerable.Range(0, 8).Select(index =>
                (AIContent)new FunctionResultContent($"body-{index}", new string('a', 1048576))).ToArray(),
        });
        AgentChatHistoryItem[] Capture() => [AgentChatPayloadCapture.CaptureMessage(run.Items[0]).Value];
        owner.ProjectSnapshot(run.PresentationOwnerId, Capture(), run.OwnedItems.CaptureTokens());
        var pins = owner.CurrentReferences().Select(owner.RetainReference).ToArray();
        try
        {
            run.Items[0] = run.Items[0] with
            {
                Contents = Enumerable.Range(0, 8).Select(index =>
                    (AIContent)new FunctionResultContent($"body-{index}", new string('b', 1048576))).ToArray(),
            };
            owner.ProjectSnapshot(run.PresentationOwnerId, Capture(), run.OwnedItems.CaptureTokens());
            owner.Acknowledge(owner.CaptureRetirements());
            var capacity = owner.CapacityAsync();
            Assert.False(capacity.IsCompleted);
            pins[0].Dispose();
            Assert.True(owner.SupersededBytes >= LocalAgentToolBodyOwner.MaximumSupersededBytes);
            Assert.False(capacity.IsCompleted);
            foreach (var pin in pins) pin.Dispose();
            await capacity;
            Assert.Equal(0, owner.SupersededCount);
        }
        finally { foreach (var pin in pins) pin.Dispose(); }
    }

    [Fact]
    public async Task MetadataReplay_RequiresTheAlreadyOwnedExactOccurrenceAndOrigin()
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), history);
        await source.InitializeAsync("local-origin", CancellationToken.None);
        await using var owner = await source.OpenLocalToolBodyOwnerAsync(_ => { }, CancellationToken.None);
        await using var other = await source.OpenLocalToolBodyOwnerAsync(_ => { }, CancellationToken.None);
        var run = new AgentChatRunningItem();
        run.Items.Add(new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent("same-key", "complete")] });
        var captured = AgentChatPayloadCapture.CaptureMessage(run.Items[0]).Value;
        var tokens = run.OwnedItems.CaptureTokens();
        var projected = owner.ProjectSnapshot(run.PresentationOwnerId, [captured], tokens);
        Assert.Equal(owner.CurrentReferences(),
            owner.ProjectSnapshot(run.PresentationOwnerId, projected, tokens).SelectMany(row => row.Contents)
                .Select(AgentDisplayHistorySerialization.LazyPayloadReference).ToArray());
        var foreign = other.ProjectSnapshot(run.PresentationOwnerId, [captured], tokens);
        Assert.Throws<InvalidDataException>(() => owner.ProjectSnapshot(run.PresentationOwnerId, foreign, tokens));
        Assert.Throws<InvalidDataException>(() => owner.ProjectSnapshot(Guid.NewGuid(), projected, tokens));
        Assert.Equal("complete", Assert.IsType<FunctionResultContent>(
            await owner.ReadAsync(Assert.Single(owner.CurrentReferences()), CancellationToken.None)).Result);
    }

    [Fact]
    public async Task SparseDelta_RemovesOnlyItsActualMessageAndRejectsForeignVersions()
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), history);
        await source.InitializeAsync("local-sparse", CancellationToken.None);
        await using var owner = await source.OpenLocalToolBodyOwnerAsync(_ => { }, CancellationToken.None);
        var run = new AgentChatRunningItem();
        run.Items.Add(new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent("one", "complete first")] });
        run.Items.Add(new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent("two", "complete second")] });
        var tokens = run.OwnedItems.CaptureTokens();
        owner.ProjectSnapshot(run.PresentationOwnerId,
            run.Items.Select(item => AgentChatPayloadCapture.CaptureMessage(item).Value).ToArray(), tokens);
        var original = owner.CurrentReferences();
        var replacement = AgentChatPayloadCapture.CaptureMessage(run.Items[0] with
            { Contents = [new TextContent("ordinary replacement")] }).Value;
        owner.ProjectDelta(run.PresentationOwnerId, new(0, 1,
        [
            new(tokens[0].Message, RunningMessageChangeKind.Replace, 0, 0, replacement, []),
        ]), new Dictionary<MessageOccurrence, RunningMessageTokens> { [tokens[0].Message] = tokens[0] });
        owner.Acknowledge(owner.CaptureRetirements());
        Assert.Single(owner.CurrentReferences());
        await Assert.ThrowsAsync<KeyNotFoundException>(() => owner.ReadAsync(original[0], CancellationToken.None));
        Assert.Equal("complete second", Assert.IsType<FunctionResultContent>(
            await owner.ReadAsync(original[1], CancellationToken.None)).Result);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => owner.ReadAsync(
            original[1] with { OriginId = "another-local-origin" }, CancellationToken.None));
        owner.RemoveMessages(run.PresentationOwnerId, [tokens[1].Message]);
        owner.Acknowledge(owner.CaptureRetirements());
        Assert.Equal(0, owner.RetainedCount);
    }

    [Fact]
    public async Task Disposal_JoinsActualFrozenPinsAndDoesNotGrantNewReadsWhileClosing()
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), history);
        await source.InitializeAsync("local-disposal", CancellationToken.None);
        var owner = await source.OpenLocalToolBodyOwnerAsync(_ => { }, CancellationToken.None);
        var run = new AgentChatRunningItem();
        run.Items.Add(new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent("held", "complete frozen")] });
        owner.ProjectSnapshot(run.PresentationOwnerId,
            [AgentChatPayloadCapture.CaptureMessage(run.Items[0]).Value], run.OwnedItems.CaptureTokens());
        var reference = Assert.Single(owner.CurrentReferences());
        using var pin = owner.RetainReference(reference);
        var retiring = owner.DisposeAsync().AsTask();
        Assert.False(retiring.IsCompleted);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            owner.ReadAsync(reference, CancellationToken.None));
        pin.Dispose();
        await retiring;
        Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
    }

    [Fact]
    public async Task InitialCut_KeepsCompleteSourceAndExactFrozenVersionsUntilTheirRealReceiptsAndPinsRetire()
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), history);
        await source.InitializeAsync("local-bodies", CancellationToken.None);
        source.BeginRuntimePublication();
        await using var owner = await source.OpenLocalToolBodyOwnerAsync(_ => { }, CancellationToken.None);
        var run = new AgentChatRunningItem();
        var original = new FunctionResultContent("local-call", new string('a', 131072));
        run.Items.Add(new() { Role = ChatRole.Tool, Contents = [original] });
        AgentChatHistoryItem[] Capture() => run.Items.Select(item => AgentChatPayloadCapture.CaptureMessage(item).Value).ToArray();
        var first = owner.ProjectSnapshot(run.PresentationOwnerId, Capture(), run.OwnedItems.CaptureTokens());
        var reference = Assert.IsType<AgentDisplayToolPayloadReference>(
            AgentDisplayHistorySerialization.LazyPayloadReference(Assert.Single(first[0].Contents)));
        Assert.Null(Assert.IsType<FunctionResultContent>(first[0].Contents[0]).Result);
        Assert.Equal(original.Result, Assert.IsType<FunctionResultContent>(run.Items[0].Contents[0]).Result);
        using var frozen = owner.RetainReference(reference);
        run.Items[0] = run.Items[0] with { Contents = [new FunctionResultContent("local-call", "complete replacement")] };
        var next = owner.ProjectSnapshot(run.PresentationOwnerId, Capture(), run.OwnedItems.CaptureTokens());
        var replacement = Assert.IsType<AgentDisplayToolPayloadReference>(
            AgentDisplayHistorySerialization.LazyPayloadReference(next[0].Contents[0]));
        var retired = owner.CaptureRetirements();
        Assert.Equal(original.Result, Assert.IsType<FunctionResultContent>(
            await owner.ReadAsync(reference, CancellationToken.None)).Result);
        owner.Acknowledge(retired);
        Assert.Equal(1, owner.SupersededCount);
        frozen.Dispose();
        Assert.Equal(0, owner.SupersededCount);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => owner.ReadAsync(reference, CancellationToken.None));
        Assert.Equal("complete replacement", Assert.IsType<FunctionResultContent>(
            await owner.ReadAsync(replacement, CancellationToken.None)).Result);
        owner.RemoveOwner(run.PresentationOwnerId);
        Assert.Equal(1, owner.SupersededCount);
        owner.Acknowledge(owner.CaptureRetirements());
        Assert.Equal(0, owner.RetainedCount);
        Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
    }

    [Fact]
    public async Task SupersededPressure_IsIndependentOfCurrentBodiesAndUnblocksOnlyAfterReceiptAndPinRelease()
    {
        var history = new AgentChatHistoryCollection();
        await using var source = new AgentChatPresentationSource(new InMemoryAgentPersistenceStore(), history);
        await source.InitializeAsync("local-pressure", CancellationToken.None);
        await using var owner = await source.OpenLocalToolBodyOwnerAsync(_ => { }, CancellationToken.None);
        var run = new AgentChatRunningItem();
        run.Items.Add(new() { Role = ChatRole.Tool, Contents = [new FunctionResultContent("pressure", "")] });
        var pins = new List<IDisposable>();
        try
        {
            for (var revision = 0; revision < 24; revision++)
            {
                var captured = AgentChatPayloadCapture.CaptureMessage(run.Items[0] with
                {
                    Contents = [new FunctionResultContent("pressure", new string((char)('a' + revision), 1048576))],
                });
                var projected = owner.ProjectSnapshot(run.PresentationOwnerId, [captured.Value], run.OwnedItems.CaptureTokens());
                var reference = Assert.IsType<AgentDisplayToolPayloadReference>(
                    AgentDisplayHistorySerialization.LazyPayloadReference(projected[0].Contents[0]));
                pins.Add(owner.RetainReference(reference));
                owner.Acknowledge(owner.CaptureRetirements());
                var capacity = owner.CapacityAsync();
                if (!capacity.IsCompleted)
                {
                    Assert.True(owner.SupersededBytes >= LocalAgentToolBodyOwner.MaximumSupersededBytes);
                    Assert.Equal(1048576, Assert.IsType<string>(Assert.IsType<FunctionResultContent>(
                        await owner.ReadAsync(reference, CancellationToken.None)).Result).Length);
                    foreach (var pin in pins) pin.Dispose();
                    pins.Clear();
                    await capacity;
                    Assert.Equal(0, owner.SupersededCount);
                }
            }
        }
        finally { foreach (var pin in pins) pin.Dispose(); }
        owner.RemoveOwner(run.PresentationOwnerId);
        var receipt = owner.CaptureRetirements();
        Assert.Equal(1, owner.RetainedCount);
        owner.Acknowledge(receipt);
        Assert.Equal(0, owner.RetainedCount);
    }
}
