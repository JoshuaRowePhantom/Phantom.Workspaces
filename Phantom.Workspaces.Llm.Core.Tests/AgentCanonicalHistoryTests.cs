using System.Collections.Specialized;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class AgentCanonicalHistoryTests
{
    [Theory]
    [InlineData("consumer-wait")]
    [InlineData("producer-wait")]
    [InlineData("fallback")]
    [InlineData("producer-error")]
    [InlineData("producer-error-concurrent-cancel")]
    [InlineData("producer-error-late-cancel")]
    [InlineData("serializer-error")]
    [InlineData("serializer-error-concurrent-cancel")]
    [InlineData("backend-error-concurrent-cancel")]
    [InlineData("foreign-cancellation")]
    [InlineData("foreign-cancellation-concurrent-cancel")]
    public async Task CanonicalPreparation_FusedCancellation_PreservesCallerTokenAndFirstRealErrorAfterJoining(
        string boundary)
    {
        using var caller = new CancellationTokenSource();
        using var foreign = new CancellationTokenSource();
        using var releasePreparation = new ManualResetEventSlim(false);
        using var releaseConsumer = new ManualResetEventSlim(false);
        var parallelism = Math.Min(Environment.ProcessorCount, 8);
        var workersStopped = 0;
        var joined = 0;
        var disposed = 0;
        var stoppedAtJoin = -1;
        var stoppedAtDispose = -1;
        var triggered = 0;
        var pendingWait = false;
        var realFailure = boundary.StartsWith("foreign-cancellation", StringComparison.Ordinal)
            ? (Exception)new OperationCanceledException("Unrelated producer cancellation.", foreign.Token)
            : new InvalidDataException("First genuine producer failure.");
        IAgentCanonicalHistoryBackend backend = boundary == "backend-error-concurrent-cancel"
            ? new AcknowledgedPublicationBackend(beforePublish: () =>
            {
                Interlocked.Increment(ref triggered);
                caller.Cancel();
                throw realFailure;
            }) : new InMemoryAgentPersistenceStore.MemoryCanonicalBackend();
        AgentCanonicalHistoryRow[] rows = [];
        var ledger = new AgentCanonicalHistoryLedger(backend)
        {
            ScalarPreparationCheckpoint = (phase, index, wait) =>
            {
                if (phase == AgentCanonicalHistoryLedger.ScalarPreparationPhase.ProducerStopped)
                    Interlocked.Increment(ref workersStopped);
                if (phase == AgentCanonicalHistoryLedger.ScalarPreparationPhase.WorkersJoined)
                {
                    stoppedAtJoin = Volatile.Read(ref workersStopped);
                    Interlocked.Increment(ref joined);
                    if (boundary == "producer-error-late-cancel") caller.Cancel();
                }
                if (phase == AgentCanonicalHistoryLedger.ScalarPreparationPhase.ResourcesDisposed)
                {
                    stoppedAtDispose = Volatile.Read(ref workersStopped);
                    Interlocked.Increment(ref disposed);
                }
                if (phase == AgentCanonicalHistoryLedger.ScalarPreparationPhase.Preparing)
                {
                    if (boundary == "consumer-wait") releasePreparation.Wait();
                    if (index == 0 && boundary.StartsWith("serializer-error", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref triggered);
                        rows[0].Message!.Contents[0] = new FunctionResultContent("changed-after-eligibility",
                            new FusedSerializerFailure(
                                boundary.EndsWith("concurrent-cancel", StringComparison.Ordinal) ? caller : null, realFailure));
                    }
                    if (index == 0 && (boundary.StartsWith("producer-error", StringComparison.Ordinal) ||
                        boundary.StartsWith("foreign-cancellation", StringComparison.Ordinal)))
                    {
                        Interlocked.Increment(ref triggered);
                        if (boundary.EndsWith("concurrent-cancel", StringComparison.Ordinal)) caller.Cancel();
                        throw realFailure;
                    }
                }
                if (phase == AgentCanonicalHistoryLedger.ScalarPreparationPhase.ConsumerWait && index == 0)
                {
                    if (boundary == "producer-wait") releaseConsumer.Wait();
                    if (boundary == "consumer-wait")
                    {
                        pendingWait = !wait!.IsCompleted;
                        Interlocked.Increment(ref triggered);
                        caller.Cancel();
                        releasePreparation.Set();
                    }
                }
                if (phase == AgentCanonicalHistoryLedger.ScalarPreparationPhase.ProducerWait &&
                    index >= parallelism * 128 && boundary == "producer-wait" &&
                    Interlocked.CompareExchange(ref triggered, 1, 0) == 0)
                {
                    pendingWait = !wait!.IsCompleted;
                    caller.Cancel();
                    releaseConsumer.Set();
                }
                if (phase == AgentCanonicalHistoryLedger.ScalarPreparationPhase.FallbackRow &&
                    index == 1 && boundary == "fallback")
                {
                    Interlocked.Increment(ref triggered);
                    caller.Cancel();
                }
            },
        };
        var writer = Guid.NewGuid();
        var head = await ledger.ClaimCanonicalWriterAsync("fused-cancellation", null, writer);
        rows = Enumerable.Range(0, 4096).Select(index => Row($"fused-{index}",
            boundary == "fallback" && index == 0 ? new string('x', 131072) : $"complete-{index}")).ToArray();
        var request = new AgentCanonicalHistoryWrite(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0, rows));
        Exception? observed;
        try
        {
            observed = await Record.ExceptionAsync(async () => await Task.Run(async () =>
                await ledger.CommitCanonicalHistoryAsync(request, caller.Token)));
        }
        finally
        {
            releasePreparation.Set();
            releaseConsumer.Set();
        }
        Assert.NotNull(observed);
        if (boundary is "consumer-wait" or "producer-wait" or "fallback")
        {
            var cancellation = Assert.IsAssignableFrom<OperationCanceledException>(observed);
            Assert.Equal(caller.Token, cancellation.CancellationToken);
            if (boundary != "fallback") Assert.True(pendingWait);
        }
        else
        {
            Assert.Same(realFailure, observed);
            if (observed is OperationCanceledException cancellation)
                Assert.Equal(foreign.Token, cancellation.CancellationToken);
        }
        Assert.Equal(1, triggered);
        Assert.Equal(parallelism, Volatile.Read(ref workersStopped));
        Assert.Equal(parallelism, stoppedAtJoin);
        Assert.Equal(parallelism, stoppedAtDispose);
        Assert.Equal(1, joined);
        Assert.Equal(1, disposed);
        Assert.Equal(head, await ledger.ReadCanonicalHeadAsync(head.SessionId));
        Assert.Equal(0, head.Count);
    }

    private sealed class FusedSerializerFailure(CancellationTokenSource? cancellation, Exception failure)
    {
        public string Value
        {
            get
            {
                cancellation?.Cancel();
                throw failure;
            }
        }
    }

    [Theory]
    [InlineData(1, 0, true)]
    [InlineData(1, 65536, true)]
    [InlineData(1, 131072, true)]
    [InlineData(4096, 0, true)]
    [InlineData(4095, 20000, true)]
    [InlineData(4096, 20000, true)]
    [InlineData(4096, 131072, true)]
    [InlineData(8193, 20000, true)]
    [InlineData(8193, 20000, false)]
    [InlineData(8193, 131072, false)]
    public async Task CanonicalPreparation_LargeScalarBatch_PreservesEveryIndependentBodyAndOrder(
        int count, int size, bool hasReference)
    {
        var backend = new InMemoryAgentPersistenceStore.MemoryCanonicalBackend();
        AgentCanonicalHistoryCommitTimings? timings = null;
        var ledger = new AgentCanonicalHistoryLedger(backend, value => timings = value);
        var writer = Guid.NewGuid();
        var head = await ledger.ClaimCanonicalWriterAsync("scalar-batch", null, writer);
        var rows = Enumerable.Range(0, count).Select(index => new AgentCanonicalHistoryRow(
            new(new() { Occurrence = $"scalar-\"{index}\nα", Sequence = index }, 1),
            new ChatMessage(index % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                size == 0 ? "" : (index == 0 ? new string('x', size) : "") + $"complete α \"{index}\"\nbody")
            {
                AuthorName = index % 2 == 0
                    ? (size > 65536 ? new string('a', 2048) : "") + "author \"α\"\n" : null,
                MessageId = $"message-\"{index}",
                CreatedAt = index % 2 == 0
                    ? new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.FromHours(5)).AddTicks(index) : null,
            })
        {
            ContentReferences = hasReference && index == 4096 ? [null] : [],
        }).ToArray();
        var request = new AgentCanonicalHistoryWrite(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0, rows));
        using var signed = new MemoryStream();
        using (var json = new Utf8JsonWriter(signed))
        {
            json.WriteStartArray();
            json.WriteStringValue(request.SessionId);
            json.WriteStringValue(request.WriterId);
            json.WriteStringValue(request.CommandId);
            JsonSerializer.Serialize(json, request.Expected, AIJsonUtilities.DefaultOptions);
            json.WriteNumberValue((int)request.Mutation.Action);
            json.WriteNumberValue(request.Mutation.OldIndex);
            json.WriteNumberValue(request.Mutation.NewIndex);
            json.WriteNumberValue(request.Mutation.OldCount);
            json.WriteStartArray();
            foreach (var row in rows)
            {
                json.WriteStartArray();
                JsonSerializer.Serialize(json, row.Occurrence, AIJsonUtilities.DefaultOptions);
                var message = row.Message!;
                json.WriteRawValue(JsonSerializer.Serialize(new ChatMessage(message.Role, [])
                {
                    AuthorName = message.AuthorName, MessageId = message.MessageId,
                    CreatedAt = message.CreatedAt, AdditionalProperties = message.AdditionalProperties,
                }, AIJsonUtilities.DefaultOptions));
                if (row.ContentReferences.Length != 0)
                    json.WriteRawValue(JsonSerializer.Serialize(
                        AgentCanonicalHistoryLedger.CreateProjection(message, row.Occurrence, []),
                        AIJsonUtilities.DefaultOptions));
                json.WriteStartArray();
                foreach (var content in message.Contents)
                    json.WriteRawValue(JsonSerializer.Serialize<AIContent>(content, AIJsonUtilities.DefaultOptions));
                json.WriteEndArray();
                json.WriteEndArray();
            }
            json.WriteEndArray();
            json.WriteEndArray();
        }
        head = await ledger.CommitCanonicalHistoryAsync(request);
        Assert.NotNull(timings);
        await AssertLegacyTelemetryAsync(backend, head, rows, timings);
        if (count == 4096 || !hasReference)
        {
            Assert.InRange(timings.FusedScalarDigestRows, size >= 131072 ? 0 : 3000, count);
            Assert.InRange(timings.MaximumFusedDigestChunkBytes,
                timings.FusedScalarDigestRows == 0 ? 0 : 1, 256 * 1024);
            if (size >= 131072) Assert.True(timings.FusedScalarDigestRows < count);
        }
        Assert.Equal(rows.Length, head.Count);
        var commit = await backend.ReadCommitAsync(head.SessionId, head.Cursor, default);
        var first = rows[0];
        Assert.Equal(JsonSerializer.Serialize(new ChatMessage(first.Message!.Role, [])
        {
            AuthorName = first.Message.AuthorName, MessageId = first.Message.MessageId,
            CreatedAt = first.Message.CreatedAt,
        }, AIJsonUtilities.DefaultOptions), await backend.ReadPayloadAsync(head.SessionId,
            head.Cursor.StreamId, first.Occurrence.Position.Occurrence, 1, -1, default));
        Assert.Equal(JsonSerializer.Serialize<AIContent>(first.Message.Contents[0],
            AIJsonUtilities.DefaultOptions), await backend.ReadPayloadAsync(head.SessionId,
            head.Cursor.StreamId, first.Occurrence.Position.Occurrence, 1, 0, default));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(signed.ToArray())), commit.Digest);
        Assert.Equal(rows.Select(row => row.Occurrence), commit.Rows);
        Assert.Equal(head, await ledger.CommitCanonicalHistoryAsync(request));
        foreach (var row in rows)
        {
            var restored = await ledger.ReadCanonicalMessageAsync(head.SessionId, head.Cursor.StreamId, row.Occurrence);
            Assert.Equal(JsonSerializer.Serialize(row.Message, AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(restored, AIJsonUtilities.DefaultOptions));
            Assert.Equal(JsonSerializer.Serialize(
                AgentCanonicalHistoryLedger.CreateProjection(row.Message!, row.Occurrence, []),
                AIJsonUtilities.DefaultOptions), await backend.ReadPayloadAsync(head.SessionId,
                    head.Cursor.StreamId, row.Occurrence.Position.Occurrence, 1, -2, default));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CanonicalTelemetry_MixedReferencedRetainedAndEmptyRows_PreservesLegacyTotalsAndCallbackBehavior(
        bool collectMetrics)
    {
        var backend = new InMemoryAgentPersistenceStore.MemoryCanonicalBackend();
        var reports = new List<AgentCanonicalHistoryCommitTimings>();
        var ledger = new AgentCanonicalHistoryLedger(backend, collectMetrics ? reports.Add : null);
        var writer = Guid.NewGuid();
        var head = await ledger.ClaimCanonicalWriterAsync("telemetry", null, writer);
        var original = Row("tool-original", "") with
        {
            Message = new(ChatRole.Assistant,
                [new FunctionCallContent("call", "read", new Dictionary<string, object?> { ["argument"] = "完整😀\n\"" })]),
        };
        var rows = new[] { original };
        head = await Commit(rows);
        var retained = original with { Message = null };
        rows =
        [
            retained,
            Row("unicode", "Ω完整😀\n\"") with
            {
                Message = new(ChatRole.Assistant,
                    [new TextContent("Ω完整😀\n\"") { AdditionalProperties = new() { ["custom"] = new { Exact = 42 } } },
                     new TextReasoningContent("reasoning"), new FunctionResultContent("call", new { Result = "complete" })])
                {
                    AdditionalProperties = new() { ["metadata"] = new { Value = "α" } },
                },
            },
            Row("referenced", "") with
            {
                Message = new(ChatRole.Assistant, [original.Message!.Contents[0], new TextContent("independent")]),
                ContentReferences = [new("tool-original", 1, 0), null],
            },
            Row("empty", "") with { Message = new(ChatRole.User, []) },
        ];
        head = await Commit(rows);
        rows = [];
        head = await Commit(rows);
        Assert.Equal(0, head.Count);
        Assert.Equal(collectMetrics ? 3 : 0, reports.Count);

        async Task<AgentCanonicalHistoryHead> Commit(AgentCanonicalHistoryRow[] current)
        {
            var request = new AgentCanonicalHistoryWrite(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
                new(NotifyCollectionChangedAction.Reset, -1, -1, 0, current));
            var next = await ledger.CommitCanonicalHistoryAsync(request);
            if (collectMetrics) await AssertLegacyTelemetryAsync(backend, next, current, reports[^1]);
            var beforeReplay = reports.Count;
            Assert.Equal(next, await ledger.CommitCanonicalHistoryAsync(request));
            Assert.Equal(beforeReplay, reports.Count);
            return next;
        }
    }

    [Fact]
    public async Task CanonicalTelemetry_AnnotatedParallelScalars_PreservesLegacyTotalsWithoutFusion()
    {
        var backend = new InMemoryAgentPersistenceStore.MemoryCanonicalBackend();
        AgentCanonicalHistoryCommitTimings? timings = null;
        var ledger = new AgentCanonicalHistoryLedger(backend, report => timings = report);
        var writer = Guid.NewGuid();
        var head = await ledger.ClaimCanonicalWriterAsync("nonfused-telemetry", null, writer);
        var rows = Enumerable.Range(0, 4097).Select(index => Row($"annotated-{index}", $"α😀-{index}")).ToArray();
        rows[0].Message!.Contents[0].Annotations = [];
        head = await ledger.CommitCanonicalHistoryAsync(new(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0, rows)));
        Assert.NotNull(timings);
        Assert.Equal(0, timings.FusedScalarDigestRows);
        await AssertLegacyTelemetryAsync(backend, head, rows, timings);
    }

    private static async Task AssertLegacyTelemetryAsync(
        InMemoryAgentPersistenceStore.MemoryCanonicalBackend backend, AgentCanonicalHistoryHead head,
        AgentCanonicalHistoryRow[] rows, AgentCanonicalHistoryCommitTimings timings)
    {
        var bodies = new List<AgentCanonicalHistoryBody>();
        foreach (var row in rows.Where(row => row.Message is not null))
        {
            var occurrence = row.Occurrence;
            var contents = new string[row.Message!.Contents.Count];
            for (var index = 0; index < contents.Length; index++)
                contents[index] = row.ContentReferences.Length != 0 && row.ContentReferences[index] is not null
                    ? string.Empty : await backend.ReadPayloadAsync(head.SessionId, head.Cursor.StreamId,
                        occurrence.Position.Occurrence, occurrence.Revision, index, default);
            bodies.Add(new(occurrence.Position.Occurrence, occurrence.Revision,
                await backend.ReadPayloadAsync(head.SessionId, head.Cursor.StreamId,
                    occurrence.Position.Occurrence, occurrence.Revision, -1, default),
                await backend.ReadPayloadAsync(head.SessionId, head.Cursor.StreamId,
                    occurrence.Position.Occurrence, occurrence.Revision, -2, default),
                contents, occurrence.IsTransient) { ContentReferences = row.ContentReferences.ToArray() });
        }
        Assert.Equal(bodies.Sum(body => (long)body.Metadata.Length + body.Projection.Length +
            body.Contents.Sum(content => (long)content.Length)), timings.SerializedPayloadCharacters);
        Assert.Equal(bodies.Sum(body => body.Contents.Sum(content => (long)content.Length)), timings.SerializedContentCharacters);
        Assert.Equal(bodies.Sum(body => body.ContentReferences.Count(reference => reference is not null)), timings.ReferencedContentParts);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(4096)]
    public void FreshResetTree_PreservesStrictPriorityTiesPreorderRanksAndTransientCounts(int count)
    {
        var rows = Enumerable.Range(0, count).Select(index => new AgentCanonicalHistoryOccurrence(
            new() { Sequence = index, Occurrence = "tree-" + index }, 1, IsTransient: index % 3 == 0)).ToArray();
        var priorities = Enumerable.Range(0, count).Select(index => (uint)((index * 7) % 31)).ToArray();
        var bytes = priorities.SelectMany(BitConverter.GetBytes).ToArray();
        var tree = AgentCanonicalHistoryLedger.BuildResetOrder(rows, bytes, default);
        Assert.Equal(count, tree.Nodes.Length);
        if (count == 0)
        {
            Assert.Null(tree.Root);
            return;
        }
        Assert.Equal(tree.Nodes[0].Id, tree.Root);
        var expectedPreorder = new List<string>();
        void Expected(int start, int end)
        {
            if (start == end) return;
            var root = start;
            for (var index = start + 1; index < end; index++)
                if (priorities[root] > priorities[index]) root = index;
            expectedPreorder.Add(rows[root].Position.Occurrence);
            Expected(start, root);
            Expected(root + 1, end);
        }
        Expected(0, count);
        Assert.Equal(expectedPreorder, tree.Nodes.Select(node => node.Value.Position.Occurrence));
        var byId = tree.Nodes.ToDictionary(node => node.Id);
        var actualOrder = new List<AgentCanonicalHistoryOccurrence>();
        (int Count, int Transient) Visit(Guid? id)
        {
            if (id is null) return (0, 0);
            var node = byId[id.Value];
            var left = Visit(node.Left);
            actualOrder.Add(node.Value);
            var right = Visit(node.Right);
            Assert.Equal(1 + left.Count + right.Count, node.Count);
            Assert.Equal((node.Value.IsTransient ? 1 : 0) + left.Transient + right.Transient, node.TransientCount);
            Assert.Equal(priorities[node.Value.Position.Sequence], node.Priority);
            return (node.Count, node.TransientCount);
        }
        Assert.Equal(count, Visit(tree.Root).Count);
        Assert.Equal(rows, actualOrder);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            AgentCanonicalHistoryLedger.BuildResetOrder(rows, bytes, cancellation.Token));
    }

    [Fact]
    public async Task FreshReset_RetainedRevisionsAndDetachedPromotionsSurviveIncrementalEditsAndOldCuts()
    {
        var backend = new InMemoryAgentPersistenceStore.MemoryCanonicalBackend();
        var ledger = new AgentCanonicalHistoryLedger(backend);
        var writer = Guid.NewGuid();
        var head = await ledger.ClaimCanonicalWriterAsync("reset-cuts", null, writer);
        var promotion = new AgentCanonicalHistoryPromotion(Guid.NewGuid(), 2, 3, [4, 5], 5);
        var rows = new[]
        {
            Row("first", "complete first") with { Occurrence = Row("first", "").Occurrence with { Promotion = promotion } },
            Row("second", "complete second"),
            Row("third", "complete third"),
        };
        head = await ledger.CommitCanonicalHistoryAsync(new(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0, rows)));
        var original = head;
        promotion.ContentOccurrences[0] = 999;
        rows[0].Message!.Contents.Clear();
        var detached = await backend.ReadCommitAsync(head.SessionId, head.Cursor, default);
        Assert.Equal(4, detached.Rows[0].Promotion!.ContentOccurrences[0]);
        detached.Rows[0].Promotion!.ContentOccurrences[0] = 777;
        detached.Rows[0] = detached.Rows[2];
        var retained = await backend.ReadCommitAsync(head.SessionId, head.Cursor, default);
        Assert.Equal("first", retained.Rows[0].Position.Occurrence);
        Assert.Equal(4, retained.Rows[0].Promotion!.ContentOccurrences[0]);
        head = await ledger.CommitCanonicalHistoryAsync(new(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 3, 0, [Row("fourth", "new fourth")])));
        head = await ledger.CommitCanonicalHistoryAsync(new(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Move, 3, 0, 1, [])));
        head = await ledger.CommitCanonicalHistoryAsync(new(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Remove, 2, -1, 1, [])));
        var reset = new AgentCanonicalHistoryWrite(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0,
                [new(retained.Rows[2], null), new(retained.Rows[0], null)]));
        head = await ledger.CommitCanonicalHistoryAsync(reset);
        Assert.Equal(head, await ledger.CommitCanonicalHistoryAsync(reset));
        var oldPage = await ledger.ReadCanonicalPageAsync(new()
            { Snapshot = await ledger.OpenCanonicalSnapshotAsync(head.SessionId, original.Cursor) });
        Assert.Equal(["first", "second", "third"], oldPage.Messages.Select(row => row.Position.Occurrence));
        var current = await ledger.ReadCanonicalPageAsync(new()
            { Snapshot = await ledger.OpenCanonicalSnapshotAsync(head.SessionId, head.Cursor) });
        Assert.Equal(["third", "first"], current.Messages.Select(row => row.Position.Occurrence));
        var restored = await ledger.ReadCanonicalMessageAsync(head.SessionId, head.Cursor.StreamId, retained.Rows[0]);
        Assert.Equal("complete first", restored.Text);
        restored.Contents.Clear();
        Assert.Equal("complete first", (await ledger.ReadCanonicalMessageAsync(
            head.SessionId, head.Cursor.StreamId, retained.Rows[0])).Text);
        await Assert.ThrowsAnyAsync<KeyNotFoundException>(async () =>
            await ledger.CommitCanonicalHistoryAsync(new(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
                new(NotifyCollectionChangedAction.Reset, -1, -1, 0, [new(new(new()
                    { Occurrence = "missing", Sequence = 0 }, 1), null)]))));
        Assert.Equal(head, await ledger.ReadCanonicalHeadAsync(head.SessionId));
        head = await ledger.CommitCanonicalHistoryAsync(new(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0, [])));
        Assert.Null(head.RootId);
        Assert.Equal(0, head.Count);
    }

    [Fact]
    public async Task CanonicalPreparation_LargeMixedBatch_PreservesSerialCancellationBeforeLaterMetadata()
    {
        using var cancellation = new CancellationTokenSource();
        var cancelling = new PreparationProbe(cancellation);
        var later = new PreparationProbe(null);
        var store = new InMemoryAgentPersistenceStore();
        var writer = Guid.NewGuid();
        var head = await store.ClaimCanonicalWriterAsync("mixed-batch", null, writer);
        var rows = Enumerable.Range(0, 4096).Select(index => Row($"mixed-{index}", $"complete {index}")).ToArray();
        rows[0].Message!.AdditionalProperties = new() { ["cancel"] = cancelling };
        rows[1].Message!.AdditionalProperties = new() { ["must-not-visit"] = later };
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await store.CommitCanonicalHistoryAsync(new(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
                new(NotifyCollectionChangedAction.Reset, -1, -1, 0, rows)), cancellation.Token));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(1, cancelling.Reads);
        Assert.Equal(0, later.Reads);
        Assert.Equal(head, await store.ReadCanonicalHeadAsync(head.SessionId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalPreparation_PlainProjectionReusesEachPreparedMetadataAndContentValue(bool explicitReferences)
    {
        var metadata = new PreparationProbe(null);
        var content = new PreparationProbe(null);
        var store = new InMemoryAgentPersistenceStore();
        var writer = Guid.NewGuid();
        var head = await store.ClaimCanonicalWriterAsync("single-preparation", null, writer);
        var message = new ChatMessage(ChatRole.Assistant, [new TextContent("complete plain body")
        {
            AdditionalProperties = new() { ["content-probe"] = content },
        }])
        {
            MessageId = "single-preparation-message",
            CreatedAt = new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero),
            AdditionalProperties = new() { ["metadata-probe"] = metadata },
        };
        var row = new AgentCanonicalHistoryRow(new(new() { Occurrence = "once", Sequence = 0 }, 1), message)
        {
            ContentReferences = explicitReferences ? [null] : [],
        };
        head = await store.CommitCanonicalHistoryAsync(new(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0, [row])));
        Assert.Equal(1, metadata.Reads);
        Assert.Equal(1, content.Reads);
        var restored = await store.ReadCanonicalMessageAsync(head.SessionId, head.Cursor.StreamId, row.Occurrence);
        Assert.Equal(JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions),
            JsonSerializer.Serialize(restored, AIJsonUtilities.DefaultOptions));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalPreparation_PreservesExactWireDigestAndIndependentMetadataAcrossMixedRows(bool explicitReferences)
    {
        var backend = new InMemoryAgentPersistenceStore.MemoryCanonicalBackend();
        AgentCanonicalHistoryCommitTimings? timings = null;
        var ledger = new AgentCanonicalHistoryLedger(backend, report => timings = report);
        var writer = Guid.NewGuid();
        var head = await ledger.ClaimCanonicalWriterAsync("prepared-wire", null, writer);
        ChatMessage[] messages =
        [
            new(ChatRole.User, [new TextContent("escape \" α\n完整😀")])
            {
                AuthorName = "author", MessageId = "id",
                CreatedAt = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero),
                AdditionalProperties = new() { ["metadata"] = "value" },
            },
            new(ChatRole.User, "no inherited metadata"),
            new(ChatRole.Assistant, [new TextContent("first"), new TextContent("second")
                { AdditionalProperties = new() { ["part"] = 42 } }]),
            new(ChatRole.Assistant, [new FunctionCallContent("call", "read",
                new Dictionary<string, object?> { ["path"] = "full-path" })]),
            new(ChatRole.Tool, [new FunctionResultContent("call", new { Full = "result" })]),
            new(new ChatRole("custom-role"), []) { MessageId = "independent" },
            new(ChatRole.System, "after empty"),
            new(ChatRole.Assistant, [new TextContent("annotated empty list") { Annotations = [] }]),
            new(ChatRole.Assistant, [
                new TextReasoningContent("complete reasoning") { ProtectedData = "opaque protected Ω" },
                new UsageContent(new UsageDetails { InputTokenCount = 42, OutputTokenCount = 7 }),
            ]),
            new(ChatRole.Assistant, "scalar \"quoted\"\r\nα 完整😀")
            {
                AuthorName = "scalar author", MessageId = "scalar-id",
                CreatedAt = new DateTimeOffset(2026, 12, 8, 1, 2, 3, TimeSpan.FromHours(5)).AddTicks(1234),
            },
            new(ChatRole.User, [new DataContent(new byte[] { 0, 1, 127, 255 }, "image/png")])
            {
                AdditionalProperties = new()
                {
                    ["nested-message"] = new ChatMessage(ChatRole.System, "independent nested message"),
                    ["contents"] = "metadata is not the message contents array",
                },
            },
        ];
        var rows = messages.Select((message, index) => new AgentCanonicalHistoryRow(
            new(new() { Occurrence = $"wire-{index}", Sequence = index }, 1), message)
        {
            ContentReferences = explicitReferences ? new AgentCanonicalContentReference?[message.Contents.Count] : [],
        }).ToArray();
        var expectedMetadata = messages.Select(message => JsonSerializer.Serialize(new ChatMessage(message.Role, [])
        {
            AuthorName = message.AuthorName, MessageId = message.MessageId,
            CreatedAt = message.CreatedAt, AdditionalProperties = message.AdditionalProperties,
        }, AIJsonUtilities.DefaultOptions)).ToArray();
        var expectedProjection = rows.Select(row => JsonSerializer.Serialize(
            AgentCanonicalHistoryLedger.CreateProjection(row.Message!, row.Occurrence, []),
            AIJsonUtilities.DefaultOptions)).ToArray();
        var expectedContents = messages.Select(message => message.Contents.Select(content =>
            JsonSerializer.Serialize<AIContent>(content, AIJsonUtilities.DefaultOptions)).ToArray()).ToArray();
        var request = new AgentCanonicalHistoryWrite(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0, rows));
        using var signed = new MemoryStream();
        using (var json = new Utf8JsonWriter(signed))
        {
            json.WriteStartArray();
            json.WriteStringValue(request.SessionId);
            json.WriteStringValue(request.WriterId);
            json.WriteStringValue(request.CommandId);
            JsonSerializer.Serialize(json, request.Expected, AIJsonUtilities.DefaultOptions);
            json.WriteNumberValue((int)request.Mutation.Action);
            json.WriteNumberValue(request.Mutation.OldIndex);
            json.WriteNumberValue(request.Mutation.NewIndex);
            json.WriteNumberValue(request.Mutation.OldCount);
            json.WriteStartArray();
            for (var index = 0; index < rows.Length; index++)
            {
                json.WriteStartArray();
                JsonSerializer.Serialize(json, rows[index].Occurrence, AIJsonUtilities.DefaultOptions);
                json.WriteRawValue(expectedMetadata[index]);
                if (rows[index].ContentReferences.Length != 0)
                    json.WriteRawValue(expectedProjection[index]);
                json.WriteStartArray();
                foreach (var content in expectedContents[index]) json.WriteRawValue(content);
                json.WriteEndArray();
                json.WriteEndArray();
            }
            json.WriteEndArray();
            json.WriteEndArray();
        }
        head = await ledger.CommitCanonicalHistoryAsync(request);
        Assert.NotNull(timings);
        await AssertLegacyTelemetryAsync(backend, head, rows, timings);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(signed.ToArray())),
            (await backend.ReadCommitAsync(head.SessionId, head.Cursor, default)).Digest);
        for (var index = 0; index < rows.Length; index++)
        {
            var occurrence = rows[index].Occurrence;
            Assert.Equal(expectedMetadata[index], await backend.ReadPayloadAsync(
                head.SessionId, head.Cursor.StreamId, occurrence.Position.Occurrence, 1, -1, default));
            Assert.Equal(expectedProjection[index], await backend.ReadPayloadAsync(
                head.SessionId, head.Cursor.StreamId, occurrence.Position.Occurrence, 1, -2, default));
            var restored = await ledger.ReadCanonicalMessageAsync(head.SessionId, head.Cursor.StreamId, occurrence);
            Assert.Equal(JsonSerializer.Serialize(messages[index], AIJsonUtilities.DefaultOptions),
                JsonSerializer.Serialize(restored, AIJsonUtilities.DefaultOptions));
        }
        Assert.Equal(head, await ledger.CommitCanonicalHistoryAsync(request));
    }

    [Fact]
    public async Task AcceptedIngressProof_RequiresExactCutAndOnlyDurableInitialRevisions()
    {
        var ledger = new AgentCanonicalHistoryLedger(new InMemoryAgentPersistenceStore.MemoryCanonicalBackend());
        var writer = Guid.NewGuid();
        var head = await ledger.ClaimCanonicalWriterAsync("ingress-authority", null, writer);
        Assert.Empty(await ledger.ReadAcceptedDurableOccurrencesAsync(head));
        var durable = Row("durable", "complete");
        var transient = Row("transient", "private");
        transient = transient with { Occurrence = transient.Occurrence with { IsTransient = true } };
        head = await ledger.CommitCanonicalHistoryAsync(new(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [durable, transient])));
        Assert.Equal("durable", Assert.Single(await ledger.ReadAcceptedDurableOccurrencesAsync(head)));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await ledger.ReadAcceptedDurableOccurrencesAsync(head with { Count = head.Count + 1 }));
        head = await ledger.CommitCanonicalHistoryAsync(new(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Replace, 0, 0, 1,
                [durable with { Occurrence = durable.Occurrence with { Revision = 2 } }])));
        Assert.Empty(await ledger.ReadAcceptedDurableOccurrencesAsync(head));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalIngress_AcknowledgesOnlyExplicitAcceptedSeedWithoutLookingUpCoveredOccurrences(bool addUncovered)
    {
        var store = new InMemoryAgentPersistenceStore();
        const string sessionId = "accepted-ingress-proof";
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = sessionId },
            NewMessages = Enumerable.Range(0, 4).Select(index => new ChatMessage(ChatRole.User, "frozen-" + index)).ToArray(),
        });
        var lease = await store.OpenDisplayHistoryAsync(new() { AgentSessionId = sessionId });
        AgentDisplayRestoreMessage[] restored;
        try { restored = await store.ReadDisplayRestoreAsync(lease); }
        finally { await store.ReleaseDisplayHistoryAsync(lease); }
        var writer = Guid.NewGuid();
        var head = await store.ClaimCanonicalWriterAsync(sessionId, null, writer);
        head = await store.CommitCanonicalHistoryAsync(new(sessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0,
                restored.Select(row => new AgentCanonicalHistoryRow(new(row.Position, 1), row.Message)).ToArray())));
        if (addUncovered)
            await store.StoreAsync(new()
            {
                Agent = new() { AgentSessionId = sessionId }, NewMessages = [new(ChatRole.User, "outside frozen cut")],
            });
        Assert.Equal(head, await store.AdoptPendingCanonicalHistoryAsync(head, includeNewOccurrences: false));
        Assert.Equal(addUncovered ? 1 : 0, store.CanonicalIngressOccurrenceLookups);
        Assert.Equal(head, await store.ReadCanonicalHeadAsync(sessionId));
        var snapshot = await store.OpenCanonicalSnapshotAsync(sessionId, head.Cursor);
        Assert.Equal(4, snapshot.Count);
        Assert.Equal(restored.Select(row => row.Position.Occurrence),
            (await store.ReadCanonicalPageAsync(new() { Snapshot = snapshot })).Messages.Select(row => row.Position.Occurrence));
        if (addUncovered)
        {
            var complete = await store.AdoptPendingCanonicalHistoryAsync(head, includeNewOccurrences: true);
            Assert.Equal(5, complete.Count);
        }
    }

    [Fact]
    public async Task CanonicalIngress_DirectResetAcknowledgement_KeepsConcurrentLateIngressAndBothIndexesExact()
    {
        var (store, head, rows) = await SeedPendingIngressAsync(401);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = 0;
        var acknowledgement = Task.Run(async () => await store.AdoptPendingCanonicalHistoryAsync(
            head, false, default, () =>
            {
                if (++batches != 1) return;
                var pending = store.InspectCanonicalIngress(head.SessionId);
                Assert.True(pending.Consistent);
                Assert.Equal(rows.Skip(200).Select(row => row.Occurrence.Position.Occurrence), pending.Occurrences);
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }));
        AgentDisplayHistoryCommit? late = null;
        AgentCanonicalHistoryHead? acknowledged = null;
        try
        {
            await Task.WhenAny(entered.Task, acknowledgement);
            if (!entered.Task.IsCompleted)
            {
                await acknowledgement;
                Assert.Fail("Acknowledgement completed without reaching its first bounded batch.");
            }
            late = await store.StoreDisplayHistoryAsync(new()
            {
                Agent = new() { AgentSessionId = head.SessionId },
                NewMessages = [new(ChatRole.User, "late and not accepted")],
            });
        }
        finally
        {
            release.TrySetResult();
            acknowledged = await acknowledgement;
        }
        Assert.Equal(head, acknowledged);
        Assert.Equal(3, batches);
        Assert.Equal(1, store.CanonicalIngressOccurrenceLookups);
        Assert.NotNull(late);
        var remaining = store.InspectCanonicalIngress(head.SessionId);
        Assert.True(remaining.Consistent);
        Assert.Equal(late.Messages.Select(row => row.Position.Occurrence), remaining.Occurrences);
        Assert.Equal(head, await store.AdoptPendingCanonicalHistoryAsync(head, false));
        Assert.Equal(2, store.CanonicalIngressOccurrenceLookups);
        Assert.Equal(remaining.Occurrences, store.InspectCanonicalIngress(head.SessionId).Occurrences);
        var complete = await store.AdoptPendingCanonicalHistoryAsync(head, true);
        Assert.Equal(402, complete.Count);
        Assert.Empty(store.InspectCanonicalIngress(head.SessionId).Occurrences);
        Assert.True(store.InspectCanonicalIngress(head.SessionId).Consistent);
        var lastPage = await store.ReadCanonicalPageAsync(new()
        {
            Snapshot = await store.OpenCanonicalSnapshotAsync(head.SessionId, complete.Cursor),
            MaximumMessages = 1,
        });
        Assert.Equal(late.Messages[0].Position.Occurrence, Assert.Single(lastPage.Messages).Position.Occurrence);
    }

    [Fact]
    public async Task CanonicalIngress_DirectNormalMutationAndOldCut_PreserveUncoveredBackendFallback()
    {
        var (store, reset, rows) = await SeedPendingIngressAsync(5);
        var head = await store.CommitCanonicalHistoryAsync(new(reset.SessionId, reset.WriterId, Guid.NewGuid(), reset.Cursor,
            new(NotifyCollectionChangedAction.Remove, 0, -1, 1, [])));
        var correction = rows[1] with { Occurrence = rows[1].Occurrence with { Revision = 2 } };
        head = await store.CommitCanonicalHistoryAsync(new(head.SessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Replace, 0, 0, 1, [correction])));
        // The current commit's revision2 proves no direct revision1 ACK. All five
        // pending originals are nevertheless covered by the existing backend fallback.
        Assert.Equal(head, await store.AdoptPendingCanonicalHistoryAsync(head, false));
        Assert.Equal(5, store.CanonicalIngressOccurrenceLookups);
        Assert.True(store.InspectCanonicalIngress(head.SessionId).Consistent);
        Assert.Empty(store.InspectCanonicalIngress(head.SessionId).Occurrences);
        Assert.Equal(reset, await store.AdoptPendingCanonicalHistoryAsync(reset, false));
        Assert.Equal(head, await store.ReadCanonicalHeadAsync(head.SessionId));
        Assert.Equal(5, store.CanonicalIngressOccurrenceLookups);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalIngress_DirectAddOrOldCut_UsesOnlyThatCommitsRowsBeforeExistingMembershipFallback(bool oldCut)
    {
        var (store, original, rows) = await SeedPendingIngressAsync(5);
        var appended = await store.StoreDisplayHistoryAsync(new()
        {
            Agent = new() { AgentSessionId = original.SessionId },
            NewMessages = [new(ChatRole.Assistant, "accepted after original cut")],
        });
        var appendedRow = appended.Messages[0];
        var current = await store.CommitCanonicalHistoryAsync(new(original.SessionId, original.WriterId,
            Guid.NewGuid(), original.Cursor, new(NotifyCollectionChangedAction.Add, -1, 5, 0,
                [new(new(appendedRow.Position, 1), appendedRow.Message)])));
        var acknowledgedCut = oldCut ? original : current;
        var checkpoints = 0;
        Assert.Equal(acknowledgedCut, await store.AdoptPendingCanonicalHistoryAsync(acknowledgedCut, false, default, () =>
        {
            checkpoints++;
            var pending = store.InspectCanonicalIngress(original.SessionId);
            Assert.True(pending.Consistent);
            Assert.Equal(oldCut ? new[] { appendedRow.Position.Occurrence } :
                rows.Select(row => row.Occurrence.Position.Occurrence).ToArray(), pending.Occurrences);
            Assert.Equal(0, store.CanonicalIngressOccurrenceLookups);
        }));
        Assert.Equal(1, checkpoints);
        Assert.Equal(oldCut ? 1 : 5, store.CanonicalIngressOccurrenceLookups);
        Assert.Empty(store.InspectCanonicalIngress(original.SessionId).Occurrences);
        Assert.True(store.InspectCanonicalIngress(original.SessionId).Consistent);
        Assert.Equal(current, await store.ReadCanonicalHeadAsync(original.SessionId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CanonicalIngress_DirectAcknowledgement_ExcludesTransientOrNoninitialRevision(bool transient)
    {
        var store = new InMemoryAgentPersistenceStore();
        var stored = await store.StoreDisplayHistoryAsync(new()
        {
            Agent = new() { AgentSessionId = "noninitial-ingress" },
            NewMessages = [new(ChatRole.Assistant, "pending original")],
        });
        var head = await store.ClaimCanonicalWriterAsync(stored.AgentSessionId, null, Guid.NewGuid());
        var row = stored.Messages[0];
        head = await store.CommitCanonicalHistoryAsync(new(head.SessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0,
                [new(new(row.Position, transient ? 1 : 2, IsTransient: transient), row.Message)])));
        var observed = 0;
        Assert.Equal(head, await store.AdoptPendingCanonicalHistoryAsync(head, false, default, () =>
        {
            observed++;
            Assert.Single(store.InspectCanonicalIngress(head.SessionId).Occurrences);
        }));
        Assert.Equal(1, observed);
        Assert.Equal(1, store.CanonicalIngressOccurrenceLookups);
        var remaining = store.InspectCanonicalIngress(head.SessionId);
        Assert.True(remaining.Consistent);
        // Existing membership fallback accepts an existing revision1 body even
        // when transient; revision2 alone must NOT acknowledge the pending ID.
        Assert.Equal(transient ? 0 : 1, remaining.Occurrences.Length);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("root")]
    [InlineData("stream")]
    [InlineData("session")]
    [InlineData("version")]
    [InlineData("uncommitted")]
    public async Task CanonicalIngress_ForgedAcceptedCut_CannotMutateEitherIngressIndex(string field)
    {
        var (store, head, rows) = await SeedPendingIngressAsync(3);
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "other-ingress-session" },
            NewMessages = [new(ChatRole.User, "foreign pending")],
        });
        await store.ClaimCanonicalWriterAsync("other-ingress-session", null, Guid.NewGuid());
        var foreign = store.InspectCanonicalIngress("other-ingress-session").Occurrences;
        var forged = field switch
        {
            "count" => head with { Count = head.Count + 1 },
            "root" => head with { RootId = Guid.NewGuid() },
            "stream" => head with { Cursor = head.Cursor with { StreamId = Guid.NewGuid() } },
            "session" => head with { SessionId = "other-ingress-session" },
            "version" => head with { Cursor = head.Cursor with { Version = head.Cursor.Version + 1 } },
            "uncommitted" => head with { Cursor = head.Cursor with { Version = 0 } },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        if (field is "count" or "root" or "uncommitted")
            await Assert.ThrowsAsync<InvalidDataException>(async () => await store.AdoptPendingCanonicalHistoryAsync(forged, false));
        else if (field == "version")
            await Assert.ThrowsAsync<KeyNotFoundException>(async () => await store.AdoptPendingCanonicalHistoryAsync(forged, false));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AdoptPendingCanonicalHistoryAsync(forged, false));
        Assert.Equal(rows.Select(row => row.Occurrence.Position.Occurrence),
            store.InspectCanonicalIngress(head.SessionId).Occurrences);
        Assert.Equal(foreign, store.InspectCanonicalIngress("other-ingress-session").Occurrences);
        Assert.True(store.InspectCanonicalIngress(head.SessionId).Consistent);
        Assert.True(store.InspectCanonicalIngress("other-ingress-session").Consistent);
        Assert.Equal(0, store.CanonicalIngressOccurrenceLookups);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalIngress_CancellationBeforeOrBetweenDirectBatches_PreservesRemainingExactNodes(bool before)
    {
        var (store, head, rows) = await SeedPendingIngressAsync(401);
        using var cancellation = new CancellationTokenSource();
        if (before) cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await store.AdoptPendingCanonicalHistoryAsync(head, false, cancellation.Token, cancellation.Cancel));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        var remaining = store.InspectCanonicalIngress(head.SessionId);
        Assert.True(remaining.Consistent);
        Assert.Equal(rows.Skip(before ? 0 : 200).Select(row => row.Occurrence.Position.Occurrence), remaining.Occurrences);
        Assert.Equal(0, store.CanonicalIngressOccurrenceLookups);
        Assert.Equal(head, await store.ReadCanonicalHeadAsync(head.SessionId));
        Assert.Equal(head, await store.AdoptPendingCanonicalHistoryAsync(head, false));
        Assert.True(store.InspectCanonicalIngress(head.SessionId).Consistent);
        Assert.Empty(store.InspectCanonicalIngress(head.SessionId).Occurrences);
        Assert.Equal(0, store.CanonicalIngressOccurrenceLookups);
    }

    private static async Task<(InMemoryAgentPersistenceStore Store, AgentCanonicalHistoryHead Head,
        AgentCanonicalHistoryRow[] Rows)> SeedPendingIngressAsync(int count)
    {
        var store = new InMemoryAgentPersistenceStore();
        var accepted = await store.StoreDisplayHistoryAsync(new()
        {
            Agent = new() { AgentSessionId = "direct-ingress" },
            NewMessages = Enumerable.Range(0, count).Select(index => new ChatMessage(ChatRole.User, $"body-{index}")).ToArray(),
        });
        var head = await store.ClaimCanonicalWriterAsync(accepted.AgentSessionId, null, Guid.NewGuid());
        var rows = accepted.Messages.Select(row => new AgentCanonicalHistoryRow(new(row.Position, 1), row.Message)).ToArray();
        head = await store.CommitCanonicalHistoryAsync(new(head.SessionId, head.WriterId, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0, rows)));
        return (store, head, rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalPreparation_CancellationDoesNotMaterializeFollowingBodiesOrPublishAPartialCut(bool sameRow)
    {
        var store = new InMemoryAgentPersistenceStore();
        var writer = Guid.NewGuid();
        var head = await store.ClaimCanonicalWriterAsync("cancel-preparation", null, writer);
        using var cancellation = new CancellationTokenSource();
        var first = new PreparationProbe(cancellation);
        var following = new PreparationProbe(null);
        var firstContent = new FunctionResultContent("first-call", first);
        var followingContent = new FunctionResultContent("following-call", following);
        AgentCanonicalHistoryRow[] rows = sameRow
            ? [new(new(new() { Occurrence = "first", Sequence = 0 }, 1),
                new(ChatRole.Tool, [firstContent, followingContent]))]
            : [
                new(new(new() { Occurrence = "first", Sequence = 0 }, 1), new(ChatRole.Tool, [firstContent])),
                new(new(new() { Occurrence = "following", Sequence = 1 }, 1), new(ChatRole.Tool, [followingContent])),
            ];
        var request = new AgentCanonicalHistoryWrite(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0,
                rows));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await store.CommitCanonicalHistoryAsync(request, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, first.Reads);
        Assert.Equal(0, following.Reads);
        Assert.Equal(head, await store.ReadCanonicalHeadAsync(head.SessionId));
        Assert.Equal(0, store.CanonicalCommittedPayloadCharacters);
        Assert.Equal(0, store.CanonicalCommittedContentCharacters);
    }

    private sealed class PreparationProbe(CancellationTokenSource? cancellation)
    {
        internal int Reads { get; private set; }
        public string Value
        {
            get
            {
                this.Reads++;
                cancellation?.Cancel();
                return "complete body";
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalContentReferences_RejectUnsupportedOrContradictoryProjectionBeforeChangingTheHead(bool ordinary)
    {
        var store = new InMemoryAgentPersistenceStore();
        var writer = Guid.NewGuid();
        var head = await store.ClaimCanonicalWriterAsync("reference-metadata", null, writer);
        AIContent original = ordinary ? new TextContent("original") : new FunctionCallContent("call", "original", null);
        var row = new AgentCanonicalHistoryRow(new(new() { Occurrence = "row", Sequence = 0 }, 1),
            new(ChatRole.Assistant, [original]));
        head = await store.CommitCanonicalHistoryAsync(new(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [row])));
        AIContent replacement = ordinary ? new TextContent("replacement") : new FunctionCallContent("call", "replacement", null);
        var request = new AgentCanonicalHistoryWrite(head.SessionId, writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Replace, 0, 0, 1,
                [row with { Occurrence = row.Occurrence with { Revision = 2 },
                    Message = new(ChatRole.Assistant, [replacement]), ContentReferences = [new("row", 1, 0)] }]));
        if (ordinary)
            await Assert.ThrowsAsync<ArgumentException>(async () => await store.CommitCanonicalHistoryAsync(request));
        else
            await Assert.ThrowsAsync<InvalidDataException>(async () => await store.CommitCanonicalHistoryAsync(request));
        Assert.Equal(head, await store.ReadCanonicalHeadAsync(head.SessionId));
        var restored = await store.ReadCanonicalMessageAsync(head.SessionId, head.Cursor.StreamId, row.Occurrence);
        Assert.Equal(JsonSerializer.Serialize<AIContent>(original, AIJsonUtilities.DefaultOptions),
            JsonSerializer.Serialize<AIContent>(Assert.Single(restored.Contents), AIJsonUtilities.DefaultOptions));
    }

    [Fact]
    public async Task CanonicalContentReferences_KeepExactFrozenPartsWithoutReserializingNeighborsOrAdmittingUnresolvedParts()
    {
        var store = new InMemoryAgentPersistenceStore();
        var writer = Guid.NewGuid();
        var head = await store.ClaimCanonicalWriterAsync("parts", null, writer);
        var first = new AgentCanonicalHistoryRow(new(new() { Occurrence = "row", Sequence = 0 }, 1),
            new(ChatRole.Assistant,
                [new FunctionCallContent("call", "read", new Dictionary<string, object?> { ["complete"] = new string('a', 65536) }),
                    new FunctionResultContent("call", "original result")]));
        head = await store.CommitCanonicalHistoryAsync(new("parts", writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [first])));
        var before = store.CanonicalCommittedContentCharacters;
        var second = first with
        {
            Occurrence = first.Occurrence with { Revision = 2 },
            Message = new(ChatRole.Assistant, [first.Message!.Contents[0], new FunctionResultContent("call", "changed result")]),
            ContentReferences = [new("row", 1, 0), null],
        };
        var request = new AgentCanonicalHistoryWrite("parts", writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Replace, 0, 0, 1, [second]));
        head = await store.CommitCanonicalHistoryAsync(request);
        Assert.InRange(store.CanonicalCommittedContentCharacters - before, 1, 1024);
        Assert.Equal(1, store.CanonicalReferencedContentParts);
        Assert.Equal(head, await store.CommitCanonicalHistoryAsync(request));
        var page = await store.ReadCanonicalPageAsync(new()
            { Snapshot = await store.OpenCanonicalSnapshotAsync("parts", head.Cursor) });
        Assert.Equal([1L, 2L], Assert.Single(page.Messages).ToolPayloads.Select(reference => reference.Revision));
        var old = await store.ReadCanonicalMessageAsync("parts", head.Cursor.StreamId, first.Occurrence);
        var current = await store.ReadCanonicalMessageAsync("parts", head.Cursor.StreamId, second.Occurrence);
        Assert.Equal("original result", Assert.IsType<FunctionResultContent>(old.Contents[1]).Result?.ToString());
        Assert.Equal("changed result", Assert.IsType<FunctionResultContent>(current.Contents[1]).Result?.ToString());
        Assert.Equal(JsonSerializer.Serialize(old.Contents[0]), JsonSerializer.Serialize(current.Contents[0]));
        foreach (var reference in new[]
                 { new AgentCanonicalContentReference("missing", 1, 0), new("row", 2, 0), new("row", 1, 9) })
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await store.CommitCanonicalHistoryAsync(new("parts", writer, Guid.NewGuid(), head.Cursor,
                    new(NotifyCollectionChangedAction.Replace, 0, 0, 1,
                        [second with { Occurrence = second.Occurrence with { Revision = 3 },
                            ContentReferences = [reference, null] }]))));
        Assert.Equal(head, await store.ReadCanonicalHeadAsync("parts"));
        var transient = first with
        {
            Occurrence = new(new() { Occurrence = "private", Sequence = 1 }, 1, IsTransient: true),
        };
        head = await store.CommitCanonicalHistoryAsync(new("parts", writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 1, 0, [transient])));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await store.CommitCanonicalHistoryAsync(new("parts", writer, Guid.NewGuid(), head.Cursor,
                new(NotifyCollectionChangedAction.Replace, 0, 0, 1,
                    [second with { Occurrence = second.Occurrence with { Revision = 3 },
                        ContentReferences = [new("private", 1, 0), null] }]))));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await store.CommitCanonicalHistoryAsync(new("parts", writer, Guid.NewGuid(), head.Cursor,
                new(NotifyCollectionChangedAction.Replace, 0, 0, 1,
                    [second with { Occurrence = second.Occurrence with { Revision = 3, IsTransient = true } }]))));
        Assert.Equal(head, await store.ReadCanonicalHeadAsync("parts"));
    }

    [Fact]
    public async Task CanonicalCuts_AreIndependentOfSdkShapeAndRetainEveryImmutableRevision()
    {
        var store = new InMemoryAgentPersistenceStore();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "canonical" },
            NewMessages = [new(ChatRole.Assistant, "different SDK coalescing")],
            IsSdkTranscriptWrite = true,
        });
        var ledger = Assert.IsAssignableFrom<IAgentCanonicalHistoryStore>(store);
        var writer = Guid.NewGuid();
        var head = await ledger.ClaimCanonicalWriterAsync("canonical", null, writer);
        var first = Row("first", "first");
        var tool = new AgentCanonicalHistoryRow(new(new() { Sequence = 1, Occurrence = "tool" }, 1),
            new(ChatRole.Assistant, [new FunctionCallContent("call", "tool",
                new Dictionary<string, object?> { ["exact"] = new string('x', 8192) })]));
        head = await ledger.CommitCanonicalHistoryAsync(new("canonical", writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Reset, -1, -1, 0, [first, tool])));
        var initialSerialization = store.CanonicalCommittedPayloadCharacters;
        Assert.True(initialSerialization > 8192);
        var original = await ledger.OpenCanonicalSnapshotAsync("canonical", head.Cursor);
        var replacement = tool with
        {
            Occurrence = tool.Occurrence with { Revision = 2 },
            Message = new(ChatRole.Assistant, [new FunctionCallContent("call", "tool",
                new Dictionary<string, object?> { ["exact"] = "corrected" })]),
        };
        head = await ledger.CommitCanonicalHistoryAsync(new("canonical", writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Replace, 1, 1, 1, [replacement])));
        var replacementSerialization = store.CanonicalCommittedPayloadCharacters;
        Assert.True(replacementSerialization > initialSerialization);
        head = await ledger.CommitCanonicalHistoryAsync(new("canonical", writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Move, 1, 0, 1, [])));
        Assert.Equal(replacementSerialization, store.CanonicalCommittedPayloadCharacters);
        var moved = await ledger.OpenCanonicalSnapshotAsync("canonical", head.Cursor);
        Assert.Equal(["tool", "first"], (await ledger.ReadCanonicalPageAsync(new() { Snapshot = moved }))
            .Messages.Select(row => row.Position.Occurrence));
        Assert.Equal(["first", "tool"], (await ledger.ReadCanonicalPageAsync(new() { Snapshot = original }))
            .Messages.Select(row => row.Position.Occurrence));
        Assert.Equal(new string('x', 8192), Assert.IsType<JsonElement>(
            Assert.IsType<FunctionCallContent>(await ledger.ReadCanonicalToolAsync("canonical",
                head.Cursor.StreamId, new() { Occurrence = "tool", Revision = 1, ContentIndex = 0 }))
                .Arguments!["exact"]).GetString());
        var restored = await ledger.ReadCanonicalMessageAsync("canonical", head.Cursor.StreamId,
            replacement.Occurrence);
        Assert.Equal("corrected", Assert.IsType<JsonElement>(
            Assert.IsType<FunctionCallContent>(Assert.Single(restored.Contents)).Arguments!["exact"]).GetString());
        Assert.Equal("different SDK coalescing", Assert.Single(await store.ReadMessagesAsync(
            new() { AgentSessionId = "canonical" })).Text);
        var reopened = await ledger.OpenCanonicalSnapshotAsync("canonical", original.CanonicalCursor!);
        Assert.Equal(original.Count, reopened.Count);
        Assert.Equal(original.LastPosition, reopened.LastPosition);
    }

    [Fact]
    public async Task CanonicalWriter_RejectsStaleEpochAndConflictingReplayWithoutChangingTheHead()
    {
        IAgentCanonicalHistoryStore store = new InMemoryAgentPersistenceStore();
        var writer = Guid.NewGuid();
        var head = await store.ClaimCanonicalWriterAsync("canonical", null, writer);
        var request = new AgentCanonicalHistoryWrite("canonical", writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [Row("one", "complete")]));
        var accepted = await store.CommitCanonicalHistoryAsync(request);
        Assert.Equal(accepted, await store.CommitCanonicalHistoryAsync(request));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.CommitCanonicalHistoryAsync(request with
            {
                Mutation = request.Mutation with { Rows = [Row("one", "different")] },
            }));
        var next = await store.ClaimCanonicalWriterAsync("canonical", accepted, Guid.NewGuid());
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.CommitCanonicalHistoryAsync(new("canonical", writer, Guid.NewGuid(), accepted.Cursor,
                new(NotifyCollectionChangedAction.Add, -1, 1, 0, [Row("two", "stale")]))));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.ClaimCanonicalWriterAsync("canonical", accepted, Guid.NewGuid()));
        Assert.Equal(next, await store.ReadCanonicalHeadAsync("canonical"));
    }

    [Fact]
    public async Task CanonicalReplay_ReturnsOnlyCommittedOrderedOperationsAndNeverToolBodies()
    {
        IAgentCanonicalHistoryStore store = new InMemoryAgentPersistenceStore();
        var writer = Guid.NewGuid();
        var head = await store.ClaimCanonicalWriterAsync("canonical", null, writer);
        var start = head.Cursor;
        var rows = Enumerable.Range(0, 401).Select(index => Row($"occurrence-{index}", $"ordinary-{index}")).ToArray();
        head = await store.CommitCanonicalHistoryAsync(new("canonical", writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, rows)));
        var snapshot = await store.OpenCanonicalSnapshotAsync("canonical", head.Cursor);
        var page = await store.ReadCanonicalPageAsync(new() { Snapshot = snapshot, MaximumMessages = 2 });
        Assert.Equal(["ordinary-399", "ordinary-400"], page.Messages.Select(row => row.Message.Text));
        Assert.Equal(399, page.Continuation!.Sequence);
        Assert.Equal(["ordinary-397", "ordinary-398"], (await store.ReadCanonicalPageAsync(new()
        {
            Snapshot = snapshot, MaximumMessages = 2, Before = page.Continuation,
        })).Messages.Select(row => row.Message.Text));
        head = await store.CommitCanonicalHistoryAsync(new("canonical", writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Remove, 100, -1, 200, [])));
        var changes = await store.ReadCanonicalChangesAsync("canonical", start, head.Cursor, maximumChanges: 1);
        Assert.Equal(start, Assert.Single(changes).Before);
        Assert.Equal(401, changes[0].Rows.Length);
        var next = Assert.Single(await store.ReadCanonicalChangesAsync("canonical", changes[0].After, head.Cursor));
        Assert.Equal(NotifyCollectionChangedAction.Remove, next.Action);
        Assert.Equal(200, next.OldCount);
        Assert.Empty(next.Rows);
        Assert.Equal(201, (await store.OpenCanonicalSnapshotAsync("canonical", head.Cursor)).Count);
    }

    [Fact]
    public void CanonicalOccurrenceRestore_PublishesExactTokensWithoutResetOrPartialInvalidMutation()
    {
        var owner = new AgentChatRunningItem();
        var item = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("before")] };
        owner.OwnedItems.RestoreBaseline([item], [new(new(7), [new(3)], 3)], 4);
        var notifications = new List<NotifyCollectionChangedAction>();
        owner.Items.CollectionChanged += (_, change) => notifications.Add(change.Action);
        var updated = item with { Contents = [new TextContent("complete"), new TextContent("second")] };
        var tokens = new RunningMessageTokens(new(7), [new(3), new(4)], 4);
        owner.OwnedItems.RestoreCanonicalOccurrence(updated, tokens, 9);
        Assert.Equal([NotifyCollectionChangedAction.Replace], notifications);
        Assert.Equal(tokens.Message, Assert.Single(owner.OwnedItems.CaptureTokens()).Message);
        Assert.Equal(tokens.Contents, Assert.Single(owner.OwnedItems.CaptureTokens()).Contents);
        Assert.Equal(9, owner.OwnedItems.Revision);
        Assert.Throws<ArgumentException>(() => owner.OwnedItems.RestoreCanonicalOccurrence(updated,
            tokens with { Contents = [new(3), new(3)] }, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => owner.OwnedItems.RestoreCanonicalOccurrence(updated, tokens, -1));
        Assert.Equal([NotifyCollectionChangedAction.Replace], notifications);
        Assert.Same(updated, owner.Items[0]);
        owner.OwnedItems.RestoreCanonicalOccurrence(item, new(new(8), [new(1)], 1), 10);
        Assert.Equal([NotifyCollectionChangedAction.Replace, NotifyCollectionChangedAction.Add], notifications);
        Assert.Equal([7L, 8L], owner.OwnedItems.CaptureTokens().Select(value => value.Message.Value));
    }

    [Fact]
    public async Task RecreatedProducer_RestoresCanonicalOrderRevisionsAndBodiesInsteadOfSdkCardinality()
    {
        var store = new InMemoryAgentPersistenceStore();
        var firstHistory = new AgentChatHistoryCollection();
        await using var first = new AgentChatPresentationSource(store, firstHistory);
        await first.InitializeAsync("epoch", CancellationToken.None);
        first.BeginRuntimePublication();
        firstHistory.Add(new() { Role = ChatRole.User, Contents = [new TextContent("canonical user")] });
        firstHistory.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("canonical answer")] });
        firstHistory.Replace(0, new() { Role = ChatRole.User, Contents = [new TextContent("canonical correction")] });
        await firstHistory.WaitForProjectionCapacityAsync();
        var original = first.CaptureOccurrences();
        await first.DisposeAsync();
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "epoch" },
            NewMessages = [new(ChatRole.Assistant, "different SDK coalescing")],
            IsSdkTranscriptWrite = true,
        });
        var secondHistory = new AgentChatHistoryCollection();
        await using var second = new AgentChatPresentationSource(store, secondHistory);
        await second.InitializeAsync("epoch", CancellationToken.None);
        var restored = await second.ReadRestoreAsync(CancellationToken.None);
        Assert.NotNull(restored);
        Assert.Equal(["canonical correction", "canonical answer"], restored.Select(row => row.Message.Text));
        Assert.Equal(original, second.CaptureOccurrences());
        Assert.Equal(2, original[0].Revision);
        Assert.Equal("different SDK coalescing", Assert.Single(await store.ReadMessagesAsync(
            new() { AgentSessionId = "epoch" })).Text);
    }

    private static AgentCanonicalHistoryRow Row(string occurrence, string text)
        => new(new(new() { Sequence = 0, Occurrence = occurrence }, 1), new(ChatRole.Assistant, text));

    [Fact]
    public async Task TransientOccurrence_IsVisibleUntilRecreationThenRemovedByExplicitIndexedJournal()
    {
        var store = new InMemoryAgentPersistenceStore();
        var history = new AgentChatHistoryCollection();
        await using var producer = new AgentChatPresentationSource(store, history);
        await producer.InitializeAsync("transient", CancellationToken.None);
        producer.BeginRuntimePublication();
        history.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("durable")] });
        history.Add(new() { Role = ChatRole.Assistant, IsTransient = true, Contents = [new TextContent("transient")] });
        history.Add(new() { Role = AgentChatHistoryItem.DiagnosticChatRole, Contents = [new TextContent("durable diagnostic")] });
        await using var original = await producer.SubscribeAsync(_ => { }, CancellationToken.None);
        Assert.Equal(["durable", "transient", "durable diagnostic"],
            (await original.ReadDisplayHistoryAsync(new() { Snapshot = original.Snapshot }))
                .Messages.Select(row => row.Message.Text));
        await producer.DisposeAsync();
        var nextHistory = new AgentChatHistoryCollection();
        await using var next = new AgentChatPresentationSource(store, nextHistory);
        await next.InitializeAsync("transient", CancellationToken.None);
        Assert.Equal(["durable", "durable diagnostic"],
            (await next.ReadRestoreAsync(CancellationToken.None))!.Select(row => row.Message.Text));
        var head = (await store.ReadCanonicalHeadAsync("transient"))!;
        var removal = Assert.Single(await store.ReadCanonicalChangesAsync(
            "transient", original.Snapshot.CanonicalCursor!, head.Cursor));
        Assert.Equal(NotifyCollectionChangedAction.Remove, removal.Action);
        Assert.Equal(1, removal.OldIndex);
        Assert.Equal(1, removal.OldCount);
        Assert.Equal(["durable", "transient", "durable diagnostic"],
            (await store.ReadCanonicalPageAsync(new() { Snapshot = original.Snapshot }))
                .Messages.Select(row => row.Message.Text));
    }

    [Fact]
    public async Task ExternalDurableIngress_HasItsOwnStoreOccurrenceAndDoesNotDuplicateSdkWrites()
    {
        var store = new InMemoryAgentPersistenceStore();
        var history = new AgentChatHistoryCollection();
        await using var producer = new AgentChatPresentationSource(store, history);
        await producer.InitializeAsync("ingress", CancellationToken.None);
        producer.BeginRuntimePublication();
        history.Add(new() { Role = ChatRole.Assistant, Contents = [new TextContent("identical text")] });
        await producer.DisposeAsync();
        var original = Assert.Single(producer.CaptureOccurrences());
        await AgentDisplayHistoryPublisher.For(store).StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "ingress" },
            NewMessages = [new(ChatRole.Assistant, "different SDK row"), new(ChatRole.Assistant, "identical text")],
        });
        await store.StoreAsync(new()
        {
            Agent = new() { AgentSessionId = "ingress" },
            NewMessages = [new(ChatRole.Assistant, "identical text")],
        });
        await using var restored = new AgentChatPresentationSource(store, new());
        await restored.InitializeAsync("ingress", CancellationToken.None);
        Assert.Equal(["identical text", "identical text"],
            (await restored.ReadRestoreAsync(CancellationToken.None))!.Select(row => row.Message.Text));
        var receipts = restored.CaptureOccurrences();
        Assert.Equal(original, receipts[0]);
        Assert.NotEqual(receipts[0].Occurrence, receipts[1].Occurrence);
        await restored.DisposeAsync();
        await using var again = new AgentChatPresentationSource(store, new());
        await again.InitializeAsync("ingress", CancellationToken.None);
        Assert.Equal(2, (await again.ReadRestoreAsync(CancellationToken.None))!.Length);
        Assert.Equal(receipts, again.CaptureOccurrences());
    }

    [Fact]
    public async Task ConcurrentDuplicateCommit_ReturnsTheActuallyPublishedRootAndPreservesOwnedReceipts()
    {
        var backend = new AcknowledgedPublicationBackend();
        var ledger = new AgentCanonicalHistoryLedger(backend);
        var writer = Guid.NewGuid();
        var head = await ledger.ClaimCanonicalWriterAsync("duplicate", null, writer);
        var contents = new[] { 7L };
        var row = Row("same-occurrence", "complete") with
        {
            Occurrence = new(new() { Occurrence = "same-occurrence", Sequence = 0 }, 1,
                new(Guid.NewGuid(), 3, 5, contents, 7)),
        };
        var request = new AgentCanonicalHistoryWrite("duplicate", writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [row]));
        var accepted = await Task.WhenAll(ledger.CommitCanonicalHistoryAsync(request).AsTask(),
            ledger.CommitCanonicalHistoryAsync(request).AsTask());
        Assert.Equal(2, backend.PreparedRoots.Distinct().Count());
        Assert.Equal(accepted[0], accepted[1]);
        Assert.Equal(accepted[0], await ledger.ReadCanonicalHeadAsync("duplicate"));
        contents[0] = 999;
        var first = Assert.Single(await ledger.ReadCanonicalChangesAsync("duplicate", head.Cursor, accepted[0].Cursor));
        Assert.Equal(7, Assert.Single(Assert.Single(first.Promotions)!.ContentOccurrences));
        first.Promotions[0]!.ContentOccurrences[0] = 888;
        var second = Assert.Single(await ledger.ReadCanonicalChangesAsync("duplicate", head.Cursor, accepted[0].Cursor));
        Assert.Equal(7, Assert.Single(Assert.Single(second.Promotions)!.ContentOccurrences));
        var snapshot = await ledger.OpenCanonicalSnapshotAsync("duplicate", accepted[0].Cursor);
        Assert.Equal("complete", Assert.Single((await ledger.ReadCanonicalPageAsync(new()
        {
            Snapshot = snapshot,
        })).Messages).Message.Text);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task ConcurrentDuplicateCommit_RechecksTheExactReceiptAfterAnAcknowledgedReadConflict(
        bool pauseOccurrenceRead,
        bool conflictingPayload,
        bool differentCommand)
    {
        var backend = new AcknowledgedPublicationBackend(
            pauseOccurrenceRead ? CanonicalReadBoundary.Occurrence : CanonicalReadBoundary.Head);
        var ledger = new AgentCanonicalHistoryLedger(backend);
        var writer = Guid.NewGuid();
        var head = await ledger.ClaimCanonicalWriterAsync("read-conflict", null, writer);
        var request = new AgentCanonicalHistoryWrite("read-conflict", writer, Guid.NewGuid(), head.Cursor,
            new(NotifyCollectionChangedAction.Add, -1, 0, 0, [Row("same-occurrence", "complete")]));
        var paused = ledger.CommitCanonicalHistoryAsync(request).AsTask();
        await backend.ReadPaused;
        var competing = request with
        {
            CommandId = differentCommand ? Guid.NewGuid() : request.CommandId,
            Mutation = conflictingPayload
                ? request.Mutation with { Rows = [Row("same-occurrence", "different")] }
                : request.Mutation,
        };
        AgentCanonicalHistoryHead accepted;
        try
        {
            accepted = await ledger.CommitCanonicalHistoryAsync(competing);
        }
        finally
        {
            backend.ContinueRead();
        }
        if (conflictingPayload || differentCommand)
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await paused);
            Assert.Equal(differentCommand
                ? pauseOccurrenceRead
                    ? "An added canonical occurrence must be new."
                    : "The canonical writer or committed frontier was replaced."
                : "Conflicting canonical command replay.", failure.Message);
        }
        else
        {
            Assert.Equal(accepted, await paused);
        }
        Assert.Equal(accepted, await ledger.ReadCanonicalHeadAsync("read-conflict"));
        Assert.Equal(accepted.RootId, Assert.Single(backend.PreparedRoots));
        var changes = await ledger.ReadCanonicalChangesAsync("read-conflict", head.Cursor, accepted.Cursor);
        Assert.Single(changes);
        var snapshot = await ledger.OpenCanonicalSnapshotAsync("read-conflict", accepted.Cursor);
        var message = Assert.Single((await ledger.ReadCanonicalPageAsync(new() { Snapshot = snapshot })).Messages);
        Assert.Equal("same-occurrence", message.Position.Occurrence);
        Assert.Equal(conflictingPayload ? "different" : "complete", message.Message.Text);
    }

    private enum CanonicalReadBoundary { None, Head, Occurrence }

    private sealed class AcknowledgedPublicationBackend(
        CanonicalReadBoundary readBoundary = CanonicalReadBoundary.None, Action? beforePublish = null) : IAgentCanonicalHistoryBackend
    {
        private readonly InMemoryAgentPersistenceStore.MemoryCanonicalBackend inner = new();
        private readonly TaskCompletionSource prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource readPaused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource continueRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int remainingReadPause = 1;
        internal Task ReadPaused => this.readPaused.Task;
        internal void ContinueRead() => this.continueRead.TrySetResult();
        internal List<Guid?> PreparedRoots { get; } = [];
        public async ValueTask<AgentCanonicalHistoryHead> PublishAsync(
            AgentCanonicalHistoryPlan plan, CancellationToken cancellationToken)
        {
            beforePublish?.Invoke();
            lock (this.PreparedRoots)
            {
                this.PreparedRoots.Add(plan.Commit.Head.RootId);
                if (this.PreparedRoots.Count == 2) this.prepared.TrySetResult();
            }
            if (readBoundary == CanonicalReadBoundary.None)
                await this.prepared.Task.WaitAsync(cancellationToken);
            return await this.inner.PublishAsync(plan, cancellationToken);
        }
        private async ValueTask PauseReadAsync(CanonicalReadBoundary boundary, CancellationToken token)
        {
            if (readBoundary != boundary || Interlocked.Exchange(ref this.remainingReadPause, 0) == 0)
                return;
            this.readPaused.TrySetResult();
            await this.continueRead.Task.WaitAsync(token);
        }
        public async ValueTask<AgentCanonicalHistoryHead?> ReadHeadAsync(string sessionId, CancellationToken token)
        {
            await this.PauseReadAsync(CanonicalReadBoundary.Head, token);
            return await this.inner.ReadHeadAsync(sessionId, token);
        }
        public ValueTask<AgentCanonicalHistoryHead> ReadVersionHeadAsync(
            string sessionId, AgentCanonicalHistoryCursor cursor, CancellationToken token)
            => this.inner.ReadVersionHeadAsync(sessionId, cursor, token);
        public ValueTask<AgentCanonicalHistoryHead> ClaimAsync(
            string sessionId, AgentCanonicalHistoryHead? expected, Guid writerId, CancellationToken token)
            => this.inner.ClaimAsync(sessionId, expected, writerId, token);
        public ValueTask<AgentCanonicalHistoryCommit?> ReadCommandAsync(
            string sessionId, Guid streamId, Guid commandId, CancellationToken token)
            => this.inner.ReadCommandAsync(sessionId, streamId, commandId, token);
        public ValueTask<AgentCanonicalHistoryCommit> ReadCommitAsync(
            string sessionId, AgentCanonicalHistoryCursor cursor, CancellationToken token)
            => this.inner.ReadCommitAsync(sessionId, cursor, token);
        public ValueTask<AgentCanonicalOrderNode> ReadNodeAsync(
            string sessionId, Guid streamId, Guid nodeId, CancellationToken token)
            => this.inner.ReadNodeAsync(sessionId, streamId, nodeId, token);
        public ValueTask<string> ReadPayloadAsync(
            string sessionId, Guid streamId, string occurrence, long revision, int part, CancellationToken token)
            => this.inner.ReadPayloadAsync(sessionId, streamId, occurrence, revision, part, token);
        public ValueTask ValidateContentReferenceAsync(string sessionId, Guid streamId,
            AgentCanonicalContentReference reference, CancellationToken token)
            => this.inner.ValidateContentReferenceAsync(sessionId, streamId, reference, token);
        public async ValueTask<bool> ContainsOccurrenceAsync(
            string sessionId, Guid streamId, string occurrence, CancellationToken token)
        {
            await this.PauseReadAsync(CanonicalReadBoundary.Occurrence, token);
            return await this.inner.ContainsOccurrenceAsync(sessionId, streamId, occurrence, token);
        }
    }
}
