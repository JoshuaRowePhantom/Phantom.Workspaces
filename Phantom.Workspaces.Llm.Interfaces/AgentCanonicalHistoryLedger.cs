using System.Buffers;
using System.Collections.Specialized;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Interfaces;

/// <summary>Copy-on-write ranked cuts; reads never rebuild a transcript or walk an untouched prefix.</summary>
public sealed class AgentCanonicalHistoryLedger(
    IAgentCanonicalHistoryBackend backend,
    Action<AgentCanonicalHistoryCommitTimings>? commitCompleted = null) : IAgentCanonicalHistoryStore
{
    internal enum ScalarPreparationPhase
    {
        ProducerWait, Preparing, ConsumerWait, FallbackRow, ProducerStopped, WorkersJoined, ResourcesDisposed,
    }

    internal Action<ScalarPreparationPhase, int, Task?>? ScalarPreparationCheckpoint { get; init; }

    public ValueTask<AgentCanonicalHistoryHead?> ReadCanonicalHeadAsync(
        string sessionId, CancellationToken cancellationToken = default)
        => backend.ReadHeadAsync(sessionId, cancellationToken);

    public ValueTask<AgentCanonicalHistoryHead> ClaimCanonicalWriterAsync(
        string sessionId, AgentCanonicalHistoryHead? expected, Guid writerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (writerId == Guid.Empty) throw new ArgumentException("A canonical writer identity is required.");
        return backend.ClaimAsync(sessionId, expected, writerId, cancellationToken);
    }

    public async ValueTask<IReadOnlySet<string>> ReadAcceptedDurableOccurrencesAsync(
        AgentCanonicalHistoryHead head, CancellationToken cancellationToken = default)
    {
        var commit = await this.ReadAcceptedIngressCommitAsync(head, cancellationToken).ConfigureAwait(false);
        var accepted = new HashSet<string>(StringComparer.Ordinal);
        if (commit is null) return accepted;
        foreach (var row in commit.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!row.IsTransient && row.Revision == 1)
                accepted.Add(row.Position.Occurrence);
        }
        return accepted;
    }

    internal async ValueTask<AgentCanonicalHistoryCommit?> ReadAcceptedIngressCommitAsync(
        AgentCanonicalHistoryHead head, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(head.SessionId);
        if (head.Cursor.StreamId == Guid.Empty || head.Cursor.Version < 0 || head.Count < 0)
            throw new ArgumentException("Ingress acknowledgement requires a valid canonical cut.");
        cancellationToken.ThrowIfCancellationRequested();
        if (head.Cursor.Version == 0)
        {
            if (head.Count != 0 || head.RootId is not null)
                throw new InvalidDataException("An uncommitted canonical cut cannot cover ingress.");
            return null;
        }
        var commit = await backend.ReadCommitAsync(head.SessionId, head.Cursor, cancellationToken).ConfigureAwait(false);
        if (commit.Head.SessionId != head.SessionId || commit.Head.Cursor != head.Cursor ||
            commit.Head.RootId != head.RootId || commit.Head.Count != head.Count)
            throw new InvalidDataException("Ingress acknowledgement requires the exact accepted canonical cut.");
        return commit;
    }

    public async ValueTask<AgentCanonicalHistoryHead> CommitCanonicalHistoryAsync(
        AgentCanonicalHistoryWrite request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SessionId);
        if (request.WriterId == Guid.Empty || request.CommandId == Guid.Empty || request.Expected.Version < 0 ||
            request.Expected.StreamId == Guid.Empty)
            throw new ArgumentException("Invalid canonical commit identity.");
        cancellationToken.ThrowIfCancellationRequested();
        var phaseStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var change = request.Mutation;
        var rows = change.Rows.Select(row => row.Occurrence).ToArray();
        if (rows.Any(row => string.IsNullOrWhiteSpace(row.Position.Occurrence) || row.Revision <= 0) ||
            rows.Select(row => row.Position.Occurrence).Distinct(StringComparer.Ordinal).Count() != rows.Length)
            throw new ArgumentException("Canonical rows require distinct explicit occurrence revisions.");
        List<AgentCanonicalHistoryBody> bodies = new(rows.Length);
        var metadata = new ChatMessage(ChatRole.User, []);
        string? preparedDigest = null;
        var fusedDigestDuration = TimeSpan.Zero;
        var fusedRows = 0;
        var maximumFusedBytes = 0;
        var totals = new PreparationTotals(commitCompleted is not null);
        var parallelScalars = rows.Length >= 4096 && change.Rows.All(row =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return row.ContentReferences.Length == 0 && row.Message is { } message
                    && IsPlainScalarMessage(message);
            });
        if (parallelScalars && rows.All(row => row.Promotion is null) &&
            change.Rows.All(row => row.Message!.Contents[0].Annotations is null))
        {
            var prepared = await PrepareScalarDigestAsync(request, totals.Enabled, cancellationToken,
                this.ScalarPreparationCheckpoint).ConfigureAwait(false);
            bodies.AddRange(prepared.Bodies);
            preparedDigest = prepared.Digest;
            fusedDigestDuration = prepared.DigestDuration;
            fusedRows = prepared.FusedRows;
            maximumFusedBytes = prepared.MaximumChunkBytes;
            totals.Combine(prepared.Totals);
        }
        else if (parallelScalars)
        {
            var prepared = new AgentCanonicalHistoryBody[rows.Length];
            // Only exact scalar framework types qualify: custom serializers and cancellation
            // side effects keep their original serial traversal. Publication order is unchanged.
            Parallel.For(0, rows.Length, new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8),
            }, () => new ScalarPreparationBuffer(totals.Enabled), (index, _, buffer) =>
            {
                prepared[index] = PrepareScalarBody(rows[index], change.Rows[index].Message!,
                    change.Rows[index].ContentReferences, cancellationToken, buffer);
                return buffer;
            }, buffer =>
            {
                lock (prepared) totals.Combine(buffer.Totals);
                buffer.Dispose();
            });
            bodies.AddRange(prepared);
        }
        else
        {
            using var scalarBuffer = new ScalarPreparationBuffer(totals.Enabled);
            for (var index = 0; index < rows.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (change.Rows[index].Message is { } message)
                    bodies.Add(PrepareBody(rows[index], message, change.Rows[index].ContentReferences, metadata,
                        cancellationToken, scalarBuffer));
                else if (change.Rows[index].ContentReferences.Length != 0)
                    throw new ArgumentException("A retained canonical row cannot declare new content references.");
            }
            totals.Combine(scalarBuffer.Totals);
        }
        var prepareDuration = System.Diagnostics.Stopwatch.GetElapsedTime(phaseStarted) - fusedDigestDuration;
        phaseStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var digest = preparedDigest ?? CalculateDigest(request, bodies, cancellationToken);
        var digestDuration = fusedDigestDuration + System.Diagnostics.Stopwatch.GetElapsedTime(phaseStarted);
        phaseStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var previous = await this.ReadAcceptedCommandAsync(request, digest, cancellationToken).ConfigureAwait(false);
        if (previous is not null) return previous;
        var head = await backend.ReadHeadAsync(request.SessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The canonical writer is not claimed.");
        if (head.WriterId != request.WriterId || head.Cursor != request.Expected)
        {
            previous = await this.ReadAcceptedCommandAsync(request, digest, cancellationToken).ConfigureAwait(false);
            if (previous is not null) return previous;
            throw new InvalidOperationException("The canonical writer or committed frontier was replaced.");
        }
        var tree = new OrderTree(backend, head, cancellationToken);
        var root = head.RootId;
        AgentCanonicalOrderNode[]? resetNodes = null;
        var referencedProjectionCharacters = await this.ValidateContentReferencesAsync(
            request.SessionId, head.Cursor.StreamId, bodies, cancellationToken).ConfigureAwait(false);
        switch (change.Action)
        {
            case NotifyCollectionChangedAction.Add:
                ValidateRange(change.NewIndex, 0, head.Count);
                foreach (var row in change.Rows)
                    if (row.Message is null || row.Occurrence.Revision != 1 ||
                        await backend.ContainsOccurrenceAsync(request.SessionId, head.Cursor.StreamId,
                            row.Occurrence.Position.Occurrence, cancellationToken).ConfigureAwait(false))
                    {
                        previous = await this.ReadAcceptedCommandAsync(request, digest, cancellationToken).ConfigureAwait(false);
                        if (previous is not null) return previous;
                        throw new InvalidOperationException("An added canonical occurrence must be new.");
                    }
                root = await tree.InsertAsync(root, change.NewIndex, rows).ConfigureAwait(false);
                break;
            case NotifyCollectionChangedAction.Replace:
                ValidateRange(change.OldIndex, change.OldCount, head.Count);
                if (change.OldCount != rows.Length || change.NewIndex != change.OldIndex)
                    throw new ArgumentException("A canonical replacement preserves its occurrence range.");
                for (var index = 0; index < rows.Length; index++)
                {
                    var old = await tree.AtAsync(root, change.OldIndex + index).ConfigureAwait(false);
                    if (change.Rows[index].Message is null || old.Position.Occurrence != rows[index].Position.Occurrence ||
                        rows[index].Revision != checked(old.Revision + 1))
                        throw new InvalidOperationException("A canonical replacement requires its exact next revision.");
                }
                root = await tree.RemoveAsync(root, change.OldIndex, change.OldCount).ConfigureAwait(false);
                root = await tree.InsertAsync(root, change.NewIndex, rows).ConfigureAwait(false);
                break;
            case NotifyCollectionChangedAction.Remove:
                ValidateRange(change.OldIndex, change.OldCount, head.Count);
                if (rows.Length != 0) throw new ArgumentException("A removal cannot publish new rows.");
                root = await tree.RemoveAsync(root, change.OldIndex, change.OldCount).ConfigureAwait(false);
                break;
            case NotifyCollectionChangedAction.Move:
                ValidateRange(change.OldIndex, change.OldCount, head.Count);
                ValidateRange(change.NewIndex, 0, head.Count - change.OldCount);
                if (rows.Length != 0) throw new ArgumentException("A move addresses its existing canonical range.");
                var moved = await tree.DetachAsync(root, change.OldIndex, change.OldCount).ConfigureAwait(false);
                rows = await tree.RangeAsync(moved.Range, 0, change.OldCount).ConfigureAwait(false);
                root = await tree.InsertTreeAsync(moved.Remaining, change.NewIndex, moved.Range).ConfigureAwait(false);
                break;
            case NotifyCollectionChangedAction.Reset:
                foreach (var row in change.Rows)
                    if (row.Message is null)
                        _ = await backend.ReadPayloadAsync(request.SessionId, head.Cursor.StreamId,
                            row.Occurrence.Position.Occurrence, row.Occurrence.Revision, -1,
                            cancellationToken).ConfigureAwait(false);
                (root, resetNodes) = BuildResetOrder(rows,
                    RandomNumberGenerator.GetBytes(checked(rows.Length * sizeof(uint))), cancellationToken);
                break;
            default:
                throw new ArgumentException("Unsupported canonical mutation.");
        }
        var next = head with
        {
            Cursor = head.Cursor with { Version = checked(head.Cursor.Version + 1) },
            RootId = root, Count = resetNodes is not null ? rows.Length : await tree.CountAsync(root).ConfigureAwait(false),
        };
        var commit = new AgentCanonicalHistoryCommit(next, request.CommandId, digest,
            change.Action, change.OldIndex, change.NewIndex, change.OldCount, rows);
        var plan = new AgentCanonicalHistoryPlan(head, commit, resetNodes ?? tree.ReachableWrites(root), bodies.ToArray());
        var orderDuration = System.Diagnostics.Stopwatch.GetElapsedTime(phaseStarted);
        phaseStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var accepted = await backend.PublishAsync(plan,
            cancellationToken).ConfigureAwait(false);
        var publishDuration = System.Diagnostics.Stopwatch.GetElapsedTime(phaseStarted);
        commitCompleted?.Invoke(new(rows.Length, prepareDuration, digestDuration, orderDuration,
            publishDuration)
        {
            SerializedPayloadCharacters = checked((long)totals.PayloadCharacters),
            SerializedContentCharacters = checked((long)totals.ContentCharacters),
            ReferencedContentParts = checked((int)totals.ReferencedParts),
            ReferencedProjectionCharacters = referencedProjectionCharacters,
            FusedScalarDigestRows = fusedRows,
            MaximumFusedDigestChunkBytes = maximumFusedBytes,
        });
        return accepted;
    }

    private async ValueTask<AgentCanonicalHistoryHead?> ReadAcceptedCommandAsync(
        AgentCanonicalHistoryWrite request,
        string digest,
        CancellationToken cancellationToken)
    {
        var accepted = await backend.ReadCommandAsync(
            request.SessionId,
            request.Expected.StreamId,
            request.CommandId,
            cancellationToken).ConfigureAwait(false);
        if (accepted is null) return null;
        if (accepted.Digest != digest)
            throw new InvalidOperationException("Conflicting canonical command replay.");
        return accepted.Head;
    }

    private static string CalculateDigest(
        AgentCanonicalHistoryWrite request, IReadOnlyList<AgentCanonicalHistoryBody> bodies,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var buffered = new DigestBuffer(hash);
        using var writer = new Utf8JsonWriter(buffered);
        WriteDigestHeader(writer, request);
        if (request.Mutation.Rows.Length >= 4096 && bodies.Count == request.Mutation.Rows.Length &&
            Environment.ProcessorCount > 1)
            WritePreparedDigestChunks(writer, request.Mutation.Rows, bodies, cancellationToken);
        else
        {
            var bodyIndex = 0;
            foreach (var row in request.Mutation.Rows)
                WriteDigestRow(writer, row, row.Message is null ? null : bodies[bodyIndex++], cancellationToken);
        }
        writer.WriteEndArray();
        writer.WriteEndArray();
        writer.Flush();
        buffered.AppendToHash();
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void WriteDigestHeader(Utf8JsonWriter writer, AgentCanonicalHistoryWrite request)
    {
        writer.WriteStartArray();
        writer.WriteStringValue(request.SessionId);
        writer.WriteStringValue(request.WriterId);
        writer.WriteStringValue(request.CommandId);
        JsonSerializer.Serialize(writer, request.Expected, AIJsonUtilities.DefaultOptions);
        writer.WriteNumberValue((int)request.Mutation.Action);
        writer.WriteNumberValue(request.Mutation.OldIndex);
        writer.WriteNumberValue(request.Mutation.NewIndex);
        writer.WriteNumberValue(request.Mutation.OldCount);
        writer.WriteStartArray();
    }

    private struct PreparationTotals(bool enabled)
    {
        internal readonly bool Enabled = enabled;
        // Nonnegative totals cannot overflow UInt128 for int-sized row/content arrays.
        // Preserve the original checked long/int failures AFTER publication, at callback construction.
        internal UInt128 PayloadCharacters;
        internal UInt128 ContentCharacters;
        internal long ReferencedParts;

        internal void AddContent(string content)
        {
            if (!this.Enabled) return;
            this.ContentCharacters += (uint)content.Length;
            this.PayloadCharacters += (uint)content.Length;
        }

        internal void AddEnvelope(AgentCanonicalHistoryBody body)
        {
            if (this.Enabled) this.PayloadCharacters += (ulong)body.Metadata.Length + (uint)body.Projection.Length;
        }

        internal void Combine(PreparationTotals other)
        {
            this.PayloadCharacters += other.PayloadCharacters;
            this.ContentCharacters += other.ContentCharacters;
            this.ReferencedParts += other.ReferencedParts;
        }
    }

    private sealed record ScalarDigestPreparation(AgentCanonicalHistoryBody[] Bodies, string Digest,
        TimeSpan DigestDuration, int FusedRows, int MaximumChunkBytes, PreparationTotals Totals);

    private static async ValueTask<ScalarDigestPreparation> PrepareScalarDigestAsync(
        AgentCanonicalHistoryWrite request, bool collectMetrics, CancellationToken cancellationToken,
        Action<ScalarPreparationPhase, int, Task?>? checkpoint)
    {
        const int rowsPerChunk = 128;
        var parallelism = Math.Min(Environment.ProcessorCount, 8);
        var chunks = Enumerable.Range(0, parallelism).Select(_ => new ScalarDigestChunk(collectMetrics)).ToArray();
        var bodies = new AgentCanonicalHistoryBody[request.Mutation.Rows.Length];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var buffered = new DigestBuffer(hash);
        using var writer = new Utf8JsonWriter(buffered);
        var digestStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        WriteDigestHeader(writer, request);
        var digestDuration = System.Diagnostics.Stopwatch.GetElapsedTime(digestStarted);
        var fusedRows = 0;
        var maximumBytes = 0;
        var totals = new PreparationTotals(collectMetrics);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var workers = Enumerable.Repeat(Task.CompletedTask, parallelism).ToArray();
        ScalarDigestPreparation? result = null;
        Exception? failure = null;
        Exception? firstProducerFailure = null;
        bool IsStoppingCancellation(Exception error) => error is OperationCanceledException cancelled &&
            (cancelled.CancellationToken == stopping.Token && stopping.IsCancellationRequested ||
                cancelled.CancellationToken == cancellationToken && cancellationToken.IsCancellationRequested);
        async Task PrepareAsync(int slot)
        {
            try
            {
                for (var start = slot * rowsPerChunk; start < bodies.Length;
                    start += parallelism * rowsPerChunk)
                {
                    var available = chunks[slot].Available.WaitAsync(stopping.Token);
                    checkpoint?.Invoke(ScalarPreparationPhase.ProducerWait, start, available);
                    await available.ConfigureAwait(false);
                    checkpoint?.Invoke(ScalarPreparationPhase.Preparing, start, null);
                    chunks[slot].Prepare(request.Mutation.Rows, bodies, start,
                        Math.Min(rowsPerChunk, bodies.Length - start), stopping.Token);
                    chunks[slot].Ready.Release();
                }
            }
            catch (Exception error)
            {
                if (!IsStoppingCancellation(error))
                    Interlocked.CompareExchange(ref firstProducerFailure, error, null);
                stopping.Cancel();
                throw;
            }
            finally { checkpoint?.Invoke(ScalarPreparationPhase.ProducerStopped, slot, null); }
        }
        try
        {
            for (var index = 0; index < parallelism; index++)
            {
                var slot = index;
                workers[index] = Task.Run(() => PrepareAsync(slot));
            }
            for (var start = 0; start < bodies.Length; start += rowsPerChunk)
            {
                var chunk = chunks[start / rowsPerChunk % parallelism];
                var ready = chunk.Ready.WaitAsync(stopping.Token);
                checkpoint?.Invoke(ScalarPreparationPhase.ConsumerWait, start, ready);
                await ready.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                digestStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                if (chunk.IsEncoded)
                {
                    writer.WriteRawValue(chunk.Bytes[1..^1], skipInputValidation: true);
                    fusedRows += chunk.Count;
                    maximumBytes = Math.Max(maximumBytes, chunk.Bytes.Length);
                }
                else
                {
                    // Oversized input keeps the original streaming writer, without a UTF-8 shadow.
                    for (var row = chunk.Start; row < chunk.Start + chunk.Count; row++)
                    {
                        checkpoint?.Invoke(ScalarPreparationPhase.FallbackRow, row, null);
                        WriteDigestRow(writer, request.Mutation.Rows[row], bodies[row], cancellationToken);
                    }
                }
                digestDuration += System.Diagnostics.Stopwatch.GetElapsedTime(digestStarted);
                totals.Combine(chunk.Totals);
                // A producer owns its slot until the ordered digest has consumed its bytes.
                chunk.Available.Release();
            }
            digestStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            writer.WriteEndArray();
            writer.WriteEndArray();
            writer.Flush();
            buffered.AppendToHash();
            var digest = Convert.ToHexString(hash.GetHashAndReset());
            digestDuration += System.Diagnostics.Stopwatch.GetElapsedTime(digestStarted);
            result = new(bodies, digest, digestDuration, fusedRows, maximumBytes, totals);
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            stopping.Cancel();
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch (Exception workerFailure)
            {
                if (failure is null || IsStoppingCancellation(failure))
                    failure = Volatile.Read(ref firstProducerFailure) ?? workerFailure;
                else if (!IsStoppingCancellation(workerFailure) && !ReferenceEquals(failure, workerFailure))
                    failure = new AggregateException(failure, workerFailure);
            }
            finally
            {
                checkpoint?.Invoke(ScalarPreparationPhase.WorkersJoined, -1, null);
                foreach (var chunk in chunks) chunk.Dispose();
                checkpoint?.Invoke(ScalarPreparationPhase.ResourcesDisposed, -1, null);
            }
        }
        // Only expected linked cancellation is translated, after every producer
        // has settled. A genuine producer error takes precedence even if the caller cancelled.
        if (failure is OperationCanceledException cancelled && IsStoppingCancellation(cancelled))
            failure = Volatile.Read(ref firstProducerFailure) ??
                (cancellationToken.IsCancellationRequested && cancelled.CancellationToken == stopping.Token
                    ? new OperationCanceledException(cancelled.Message, cancelled, cancellationToken) : cancelled);
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result!;
    }

    private sealed class ScalarDigestChunk : IDisposable
    {
        private const int MaximumBytes = 256 * 1024;
        private readonly ScalarPreparationBuffer preparation;
        private readonly ArrayBufferWriter<byte> encoded = new(16 * 1024);
        private readonly Utf8JsonWriter writer;
        internal int Start { get; private set; }
        internal int Count { get; private set; }
        internal bool IsEncoded { get; private set; }
        internal ReadOnlySpan<byte> Bytes => this.encoded.WrittenSpan;
        internal SemaphoreSlim Available { get; } = new(1, 1);
        internal SemaphoreSlim Ready { get; } = new(0, 1);
        internal PreparationTotals Totals => this.preparation.Totals;

        internal ScalarDigestChunk(bool collectMetrics)
        {
            this.preparation = new(collectMetrics);
            this.writer = new(this.encoded);
        }

        internal void Prepare(AgentCanonicalHistoryRow[] rows, AgentCanonicalHistoryBody[] bodies,
            int start, int count, CancellationToken cancellationToken)
        {
            this.Start = start;
            this.Count = count;
            this.IsEncoded = true;
            this.preparation.Totals = new(this.preparation.Totals.Enabled);
            this.writer.Reset(this.encoded);
            this.encoded.Clear();
            this.writer.WriteStartArray();
            long maximumLength = 2;
            for (var index = start; index < start + count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = rows[index];
                var serialized = this.preparation.SerializeMessage(row.Message!);
                // Both standalone values are slices of this valid UTF-8 envelope; allow
                // extra framing and six escaped bytes per occurrence UTF-16 code unit.
                maximumLength += 256L + 6L * row.Occurrence.Position.Occurrence.Length + 2L * serialized.Length;
                if (maximumLength > MaximumBytes) this.IsEncoded = false;
                bodies[index] = PrepareScalarUtf8Body(row.Occurrence, row.Message!, row.ContentReferences,
                    cancellationToken, this.preparation, serialized, this.IsEncoded ? this.writer : null);
            }
            this.writer.WriteEndArray();
            this.writer.Flush();
            if (this.encoded.WrittenCount > MaximumBytes)
                throw new InvalidOperationException("A fused canonical digest chunk exceeded its byte bound.");
        }

        public void Dispose()
        {
            this.writer.Dispose();
            this.preparation.Dispose();
            this.Available.Dispose();
            this.Ready.Dispose();
        }
    }

    private static void WriteDigestRow(Utf8JsonWriter writer, AgentCanonicalHistoryRow row,
        AgentCanonicalHistoryBody? body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        writer.WriteStartArray();
        JsonSerializer.Serialize(writer, row.Occurrence, AIJsonUtilities.DefaultOptions);
        if (row.Message is null) writer.WriteNullValue();
        else
        {
            ArgumentNullException.ThrowIfNull(body);
            // These exact serialized values also become the immutable revision.
            writer.WriteRawValue(body.Metadata, skipInputValidation: true);
            if (body.ContentReferences.Length != 0)
                writer.WriteRawValue(body.Projection, skipInputValidation: true);
            writer.WriteStartArray();
            for (var index = 0; index < body.Contents.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (body.ContentReferences.Length != 0 && body.ContentReferences[index] is { } reference)
                {
                    writer.WriteStartArray();
                    JsonSerializer.Serialize(writer, reference, AIJsonUtilities.DefaultOptions);
                    writer.WriteEndArray();
                }
                else writer.WriteRawValue(body.Contents[index], skipInputValidation: true);
            }
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
    }

    private static void WritePreparedDigestChunks(Utf8JsonWriter writer, AgentCanonicalHistoryRow[] rows,
        IReadOnlyList<AgentCanonicalHistoryBody> bodies, CancellationToken cancellationToken)
    {
        const int maximumBytes = 256 * 1024;
        var parallelism = Math.Min(Environment.ProcessorCount, 8);
        var buffers = Enumerable.Range(0, parallelism).Select(_ => new DigestChunk()).ToArray();
        var ranges = new (int Start, int Count)[parallelism];
        try
        {
            var next = 0;
            while (next < rows.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = 0;
                while (count < parallelism && next < rows.Length)
                {
                    var start = next;
                    long bytes = 2;
                    while (next < rows.Length && next - start < 4096)
                    {
                        var body = bodies[next];
                        // Raw JSON needs at most three UTF-8 bytes per UTF-16 unit;
                        // an occurrence string can require six bytes per escaped unit.
                        long estimate = 256L + 6L * rows[next].Occurrence.Position.Occurrence.Length
                            + 3L * body.Metadata.Length + body.Contents.Length;
                        foreach (var content in body.Contents) estimate += 3L * content.Length;
                        if (rows[next].Occurrence.Promotion is not null || body.ContentReferences.Length != 0 ||
                            estimate > maximumBytes - bytes)
                            break;
                        bytes += estimate;
                        next++;
                    }
                    if (next == start) break;
                    ranges[count++] = (start, next - start);
                }
                if (count == 0)
                {
                    WriteDigestRow(writer, rows[next], bodies[next], cancellationToken);
                    next++;
                    continue;
                }
                Parallel.For(0, count, new ParallelOptions
                {
                    CancellationToken = cancellationToken, MaxDegreeOfParallelism = parallelism,
                }, index =>
                {
                    buffers[index].Encode(rows, bodies, ranges[index], cancellationToken);
                    if (buffers[index].Bytes.Length > maximumBytes)
                        throw new InvalidOperationException("A canonical digest chunk exceeded its prepared byte bound.");
                });
                for (var index = 0; index < count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Drop only the temporary outer array. The original writer supplies
                    // the separating comma, and SHA-256 consumes every row in source order.
                    writer.WriteRawValue(buffers[index].Bytes[1..^1], skipInputValidation: true);
                }
            }
        }
        finally
        {
            foreach (var buffer in buffers) buffer.Dispose();
        }
    }

    private sealed class DigestChunk : IDisposable
    {
        private readonly ArrayBufferWriter<byte> buffer = new(16 * 1024);
        private readonly Utf8JsonWriter writer;
        public DigestChunk() => this.writer = new(this.buffer);
        public ReadOnlySpan<byte> Bytes => this.buffer.WrittenSpan;

        public void Encode(AgentCanonicalHistoryRow[] rows, IReadOnlyList<AgentCanonicalHistoryBody> bodies,
            (int Start, int Count) range, CancellationToken cancellationToken)
        {
            this.writer.Reset(this.buffer);
            this.buffer.Clear();
            this.writer.WriteStartArray();
            for (var index = range.Start; index < range.Start + range.Count; index++)
                WriteDigestRow(this.writer, rows[index], bodies[index], cancellationToken);
            this.writer.WriteEndArray();
            this.writer.Flush();
        }

        public void Dispose() => this.writer.Dispose();
    }

    // Serializer flushes advance this bounded buffer without flushing the hash per row.
    private sealed class DigestBuffer(IncrementalHash hash) : IBufferWriter<byte>, IDisposable
    {
        private byte[]? buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        private int written;

        public void Advance(int count)
        {
            ObjectDisposedException.ThrowIf(this.buffer is null, this);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (count > this.buffer.Length - this.written) throw new ArgumentOutOfRangeException(nameof(count));
            this.written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            ObjectDisposedException.ThrowIf(this.buffer is null, this);
            ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
            sizeHint = Math.Max(sizeHint, 1);
            if (sizeHint > this.buffer.Length - this.written)
            {
                this.AppendToHash();
                if (sizeHint > this.buffer.Length)
                {
                    var replacement = ArrayPool<byte>.Shared.Rent(sizeHint);
                    ArrayPool<byte>.Shared.Return(this.buffer, clearArray: true);
                    this.buffer = replacement;
                }
            }
            return this.buffer.AsMemory(this.written);
        }

        public Span<byte> GetSpan(int sizeHint = 0) => this.GetMemory(sizeHint).Span;

        internal void AppendToHash()
        {
            ObjectDisposedException.ThrowIf(this.buffer is null, this);
            if (this.written == 0) return;
            hash.AppendData(this.buffer.AsSpan(0, this.written));
            this.written = 0;
        }

        public void Dispose()
        {
            if (this.buffer is not { } owned) return;
            this.buffer = null;
            ArrayPool<byte>.Shared.Return(owned, clearArray: true);
        }
    }

    private static AgentCanonicalHistoryBody PrepareBody(AgentCanonicalHistoryOccurrence occurrence, ChatMessage message,
        AgentCanonicalContentReference?[] references, ChatMessage metadata, CancellationToken cancellationToken,
        ScalarPreparationBuffer scalarBuffer)
    {
        if (references.Length != 0 && references.Length != message.Contents.Count ||
            references.Any(reference => reference is not null &&
                (string.IsNullOrWhiteSpace(reference.Occurrence) || reference.Revision <= 0 || reference.ContentIndex < 0)) ||
            occurrence.IsTransient && references.Any(reference => reference is not null))
            throw new ArgumentException("Canonical content references must address complete durable parts.");
        for (var index = 0; index < references.Length; index++)
            if (references[index] is not null && message.Contents[index] is not (FunctionCallContent or FunctionResultContent))
                throw new ArgumentException("Canonical content reuse requires a tool projection.");
        if (message.AdditionalProperties is null && message.Contents.Count == 1 &&
            message.Contents[0] is TextContent { AdditionalProperties: null })
            return PrepareScalarBody(occurrence, message, references, cancellationToken, scalarBuffer);
        // This scratch envelope is private to one serial commit; every field is reset per row.
        metadata.Role = message.Role;
        metadata.AuthorName = message.AuthorName;
        metadata.MessageId = message.MessageId;
        metadata.CreatedAt = message.CreatedAt;
        metadata.AdditionalProperties = message.AdditionalProperties;
        var hasTools = message.Contents.Any(content => content is FunctionCallContent or FunctionResultContent);
        using var preparedMetadata = hasTools ? null
            : JsonSerializer.SerializeToDocument(metadata, AIJsonUtilities.DefaultOptions);
        var serializedMetadata = preparedMetadata is null
            ? JsonSerializer.Serialize(metadata, AIJsonUtilities.DefaultOptions)
            : preparedMetadata.RootElement.GetRawText();
        cancellationToken.ThrowIfCancellationRequested();
        string serializedProjection;
        string[] contents;
        if (preparedMetadata is not null && CanReusePlainMetadata(preparedMetadata.RootElement))
        {
            contents = SerializeContents(message, references, cancellationToken, scalarBuffer);
            cancellationToken.ThrowIfCancellationRequested();
            // The same immutable metadata/parts back both representations, rather than
            // invoking every message/content serializer again for the display envelope.
            serializedProjection = JsonSerializer.Serialize(new PreparedProjection(
                occurrence.Position, new(preparedMetadata.RootElement, contents), [], occurrence.Revision),
                AIJsonUtilities.DefaultOptions);
        }
        else
        {
            var projection = hasTools ? CreateProjection(message, occurrence, references)
                : new AgentDisplayHistoryMessage
                {
                    Position = occurrence.Position, Revision = occurrence.Revision, Message = message, ToolPayloads = [],
                };
            serializedProjection = JsonSerializer.Serialize(projection, AIJsonUtilities.DefaultOptions);
            contents = SerializeContents(message, references, cancellationToken, scalarBuffer);
        }
        var body = new AgentCanonicalHistoryBody(occurrence.Position.Occurrence, occurrence.Revision,
            serializedMetadata, serializedProjection, contents,
            occurrence.IsTransient) { ContentReferences = CopyReferences(references, scalarBuffer) };
        scalarBuffer.Totals.AddEnvelope(body);
        return body;
    }

    private static AgentCanonicalHistoryBody PrepareScalarBody(
        AgentCanonicalHistoryOccurrence occurrence, ChatMessage message,
        AgentCanonicalContentReference?[] references, CancellationToken cancellationToken, ScalarPreparationBuffer buffer)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsPlainScalarMessage(message))
            return PrepareScalarUtf8Body(occurrence, message, references, cancellationToken, buffer);
        using var prepared = JsonSerializer.SerializeToDocument(message, AIJsonUtilities.DefaultOptions);
        cancellationToken.ThrowIfCancellationRequested();
        var preparedMessage = prepared.RootElement;
        var body = new AgentCanonicalHistoryBody(occurrence.Position.Occurrence, occurrence.Revision,
            JsonSerializer.Serialize(new PreparedMessage(preparedMessage, []), AIJsonUtilities.DefaultOptions),
            JsonSerializer.Serialize(new PreparedProjection(
                occurrence.Position, new(preparedMessage, null), [], occurrence.Revision),
                AIJsonUtilities.DefaultOptions),
            [JsonSerializer.Serialize(preparedMessage.GetProperty("contents")[0], AIJsonUtilities.DefaultOptions)],
            occurrence.IsTransient) { ContentReferences = CopyReferences(references, buffer) };
        buffer.Totals.AddContent(body.Contents[0]);
        buffer.Totals.AddEnvelope(body);
        return body;
    }

    private static bool IsPlainScalarMessage(ChatMessage message)
        => message.GetType() == typeof(ChatMessage) && message.AdditionalProperties is null
            && message.Contents.Count == 1 && message.Contents[0] is TextContent content
            && content.GetType() == typeof(TextContent) && content.AdditionalProperties is null;

    private static AgentCanonicalHistoryBody PrepareScalarUtf8Body(
        AgentCanonicalHistoryOccurrence occurrence, ChatMessage message,
        AgentCanonicalContentReference?[] references, CancellationToken cancellationToken, ScalarPreparationBuffer buffer,
        ReadOnlyMemory<byte> serialized = default, Utf8JsonWriter? digestWriter = null)
    {
        // Exact framework scalars need no JSON DOM or repeated encoding of their text.
        // Slice the serialized values; keep the normal projection envelope and digest writer.
        if (serialized.IsEmpty) serialized = buffer.SerializeMessage(message);
        cancellationToken.ThrowIfCancellationRequested();
        var reader = new Utf8JsonReader(serialized.Span);
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            var isContents = reader.ValueTextEquals("contents"u8);
            reader.Read();
            if (!isContents)
            {
                reader.Skip();
                continue;
            }
            if (reader.TokenType != JsonTokenType.StartArray)
                throw new JsonException("A scalar canonical message requires its contents array.");
            var arrayStart = checked((int)reader.TokenStartIndex);
            reader.Read();
            var contentStart = checked((int)reader.TokenStartIndex);
            reader.Skip();
            var contentEnd = checked((int)reader.BytesConsumed);
            reader.Read();
            if (reader.TokenType != JsonTokenType.EndArray)
                throw new JsonException("A scalar canonical message requires exactly one serialized content.");
            var arrayEnd = checked((int)reader.BytesConsumed);
            var metadataLength = serialized.Length - (arrayEnd - arrayStart) + 2;
            Span<byte> metadata = metadataLength <= 1024
                ? stackalloc byte[metadataLength] : new byte[metadataLength];
            serialized.Span[..arrayStart].CopyTo(metadata);
            "[]"u8.CopyTo(metadata[arrayStart..]);
            serialized.Span[arrayEnd..].CopyTo(metadata[(arrayStart + 2)..]);
            if (digestWriter is not null)
            {
                digestWriter.WriteStartArray();
                JsonSerializer.Serialize(digestWriter, occurrence, AIJsonUtilities.DefaultOptions);
                digestWriter.WriteRawValue(metadata, skipInputValidation: true);
                digestWriter.WriteStartArray();
            }
            var content = PrepareScalarContent(serialized.Span.Slice(contentStart, contentEnd - contentStart), digestWriter);
            if (digestWriter is not null)
            {
                digestWriter.WriteEndArray();
                digestWriter.WriteEndArray();
            }
            var body = new AgentCanonicalHistoryBody(occurrence.Position.Occurrence, occurrence.Revision,
                Encoding.UTF8.GetString(metadata),
                buffer.SerializeProjection(new PreparedProjection(
                    occurrence.Position, new(default, null, serialized), [], occurrence.Revision)),
                [content],
                occurrence.IsTransient) { ContentReferences = CopyReferences(references, buffer) };
            buffer.Totals.AddContent(content);
            buffer.Totals.AddEnvelope(body);
            return body;
        }
        throw new JsonException("A scalar canonical message is missing its contents array.");
    }

    private sealed class ScalarPreparationBuffer : IDisposable
    {
        private readonly ArrayBufferWriter<byte> message = new(1024);
        private readonly ArrayBufferWriter<byte> projection = new(1024);
        private readonly Utf8JsonWriter messageWriter;
        private readonly Utf8JsonWriter projectionWriter;

        internal PreparationTotals Totals;

        public ScalarPreparationBuffer(bool collectMetrics = false)
        {
            this.Totals = new(collectMetrics);
            var options = AIJsonUtilities.DefaultOptions;
            var writerOptions = new JsonWriterOptions
            {
                Encoder = options.Encoder,
                Indented = options.WriteIndented,
                IndentCharacter = options.IndentCharacter,
                IndentSize = options.IndentSize,
                MaxDepth = options.MaxDepth,
            };
            this.messageWriter = new(this.message, writerOptions);
            this.projectionWriter = new(this.projection, writerOptions);
        }

        public ReadOnlyMemory<byte> SerializeMessage(ChatMessage value)
        {
            this.messageWriter.Reset(this.message);
            this.message.Clear();
            JsonSerializer.Serialize(this.messageWriter, value, AIJsonUtilities.DefaultOptions);
            this.messageWriter.Flush();
            return this.message.WrittenMemory;
        }

        public string SerializeProjection(PreparedProjection value)
        {
            this.projectionWriter.Reset(this.projection);
            this.projection.Clear();
            JsonSerializer.Serialize(this.projectionWriter, value, AIJsonUtilities.DefaultOptions);
            this.projectionWriter.Flush();
            return Encoding.UTF8.GetString(this.projection.WrittenSpan);
        }

        public void Dispose()
        {
            this.messageWriter.Dispose();
            this.projectionWriter.Dispose();
        }
    }

    private static string PrepareScalarContent(ReadOnlySpan<byte> serialized, Utf8JsonWriter? digestWriter = null)
    {
        var options = AIJsonUtilities.DefaultOptions;
        if (!options.WriteIndented)
        {
            digestWriter?.WriteRawValue(serialized, skipInputValidation: true);
            return Encoding.UTF8.GetString(serialized);
        }
        var indentation = -2 * options.IndentSize;
        var length = ReindentedScalarLength(serialized, indentation);
        Span<byte> standalone = length <= 1024 ? stackalloc byte[length] : new byte[length];
        ReindentScalarJson(serialized, standalone, indentation, (byte)options.IndentCharacter);
        digestWriter?.WriteRawValue(standalone, skipInputValidation: true);
        return Encoding.UTF8.GetString(standalone);
    }

    private static int ReindentedScalarLength(ReadOnlySpan<byte> serialized, int indentation)
        => checked(serialized.Length + serialized.Count((byte)'\n') * indentation);

    private static void ReindentScalarJson(
        ReadOnlySpan<byte> serialized, Span<byte> destination, int indentation, byte indentCharacter)
    {
        // JSON string newlines are escaped: only formatting whitespace changes depth.
        var written = 0;
        var first = true;
        foreach (var range in serialized.Split((byte)'\n'))
        {
            var line = serialized[range];
            if (!first)
            {
                destination[written++] = (byte)'\n';
                if (indentation > 0)
                {
                    destination.Slice(written, indentation).Fill(indentCharacter);
                    written += indentation;
                }
                else line = line[-indentation..];
            }
            line.CopyTo(destination[written..]);
            written += line.Length;
            first = false;
        }
    }

    private static AgentCanonicalContentReference?[] CopyReferences(
        AgentCanonicalContentReference?[] references, ScalarPreparationBuffer buffer)
    {
        if (!buffer.Totals.Enabled || references.Length == 0) return references.ToArray();
        var copy = new AgentCanonicalContentReference?[references.Length];
        for (var index = 0; index < copy.Length; index++)
        {
            copy[index] = references[index];
            if (copy[index] is not null) buffer.Totals.ReferencedParts++;
        }
        return copy;
    }

    private static string[] SerializeContents(ChatMessage message, AgentCanonicalContentReference?[] references,
        CancellationToken cancellationToken, ScalarPreparationBuffer buffer)
    {
        var contents = new string[message.Contents.Count];
        for (var index = 0; index < contents.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            contents[index] = references.Length != 0 && references[index] is not null
                ? string.Empty : JsonSerializer.Serialize<AIContent>(message.Contents[index], AIJsonUtilities.DefaultOptions);
            buffer.Totals.AddContent(contents[index]);
        }
        return contents;
    }

    private static bool CanReusePlainMetadata(JsonElement metadata)
    {
        var matches = 0;
        foreach (var property in metadata.EnumerateObject())
            if (property.NameEquals("contents"u8))
            {
                if (++matches != 1 || property.Value.ValueKind != JsonValueKind.Array ||
                    property.Value.GetArrayLength() != 0)
                    return false;
            }
        return matches == 1;
    }

    // Keep this wire envelope aligned with AgentDisplayHistoryMessage; exact-wire tests
    // cover the complete projection, including nested metadata, escaping and empty parts.
    private readonly record struct PreparedProjection(
        AgentDisplayHistoryPosition Position, PreparedMessage Message,
        AgentDisplayToolPayloadReference[] ToolPayloads, long Revision);

    [JsonConverter(typeof(PreparedMessageConverter))]
    private readonly record struct PreparedMessage(
        JsonElement Metadata, string[]? Contents, ReadOnlyMemory<byte> Serialized = default);

    private sealed class PreparedMessageConverter : JsonConverter<PreparedMessage>
    {
        public PreparedMessageConverter() { }

        public override PreparedMessage Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException("Prepared canonical messages are write-only.");

        public override void Write(Utf8JsonWriter writer, PreparedMessage value, JsonSerializerOptions options)
        {
            if (!value.Serialized.IsEmpty)
            {
                var serialized = value.Serialized.Span;
                if (!options.WriteIndented || writer.CurrentDepth == 0)
                    writer.WriteRawValue(serialized, skipInputValidation: true);
                else
                {
                    var indentation = writer.CurrentDepth * options.IndentSize;
                    var length = ReindentedScalarLength(serialized, indentation);
                    Span<byte> nested = length <= 1024 ? stackalloc byte[length] : new byte[length];
                    ReindentScalarJson(serialized, nested, indentation, (byte)options.IndentCharacter);
                    writer.WriteRawValue(nested, skipInputValidation: true);
                }
                return;
            }
            if (value.Contents is null)
            {
                value.Metadata.WriteTo(writer);
                return;
            }
            writer.WriteStartObject();
            foreach (var property in value.Metadata.EnumerateObject())
            {
                if (property.NameEquals("contents"u8))
                {
                    writer.WriteStartArray("contents"u8);
                    foreach (var content in value.Contents)
                    {
                        using var preparedContent = JsonDocument.Parse(content);
                        preparedContent.RootElement.WriteTo(writer);
                    }
                    writer.WriteEndArray();
                }
                else property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
    }

    private async ValueTask<long> ValidateContentReferencesAsync(
        string sessionId, Guid streamId, IReadOnlyList<AgentCanonicalHistoryBody> bodies,
        CancellationToken cancellationToken)
    {
        var projections = new Dictionary<(string Occurrence, long Revision), AgentDisplayHistoryMessage>();
        long characters = 0;
        foreach (var body in bodies)
        {
            if (!body.ContentReferences.Any(reference => reference is not null)) continue;
            var supplied = AgentDisplayHistorySerialization.DeserializeProjection(body.Projection);
            for (var index = 0; index < body.ContentReferences.Length; index++)
            {
                if (body.ContentReferences[index] is not { } reference) continue;
                await backend.ValidateContentReferenceAsync(sessionId, streamId, reference, cancellationToken).ConfigureAwait(false);
                var key = (reference.Occurrence, reference.Revision);
                if (!projections.TryGetValue(key, out var authoritative))
                {
                    var serialized = await backend.ReadPayloadAsync(sessionId, streamId, reference.Occurrence,
                        reference.Revision, -2, cancellationToken).ConfigureAwait(false);
                    characters += serialized.Length;
                    authoritative = AgentDisplayHistorySerialization.DeserializeProjection(serialized);
                    projections.Add(key, authoritative);
                }
                if (JsonSerializer.Serialize<AIContent>(supplied.Message.Contents[index], AIJsonUtilities.DefaultOptions) !=
                    JsonSerializer.Serialize<AIContent>(authoritative.Message.Contents[reference.ContentIndex], AIJsonUtilities.DefaultOptions))
                    throw new InvalidDataException("Canonical content reference conflicts with its authoritative tool projection.");
            }
        }
        return characters;
    }

    public static AgentDisplayHistoryMessage CreateProjection(ChatMessage message,
        AgentCanonicalHistoryOccurrence occurrence, IReadOnlyList<AgentCanonicalContentReference?> references)
    {
        if (references.Count != 0 && references.Count != message.Contents.Count)
            throw new ArgumentException("Canonical content references must align with the complete message.", nameof(references));
        var projection = AgentDisplayHistorySerialization.CreateProjection(message, occurrence.Position);
        return projection with
        {
            Revision = occurrence.Revision,
            ToolPayloads = projection.ToolPayloads.Select(payload =>
                references.Count != 0 && references[payload.ContentIndex] is { } reference &&
                reference.ContentIndex == payload.ContentIndex
                    ? payload with { Occurrence = reference.Occurrence, Revision = reference.Revision }
                    : payload with { Revision = occurrence.Revision }).ToArray(),
        };
    }

    public async ValueTask<AgentCanonicalHistoryHead> DiscardTransientCanonicalHistoryAsync(
        AgentCanonicalHistoryHead head, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var tree = new OrderTree(backend, head, cancellationToken);
            var index = await tree.LastTransientAsync(head.RootId).ConfigureAwait(false);
            if (index is null) return head;
            head = await this.CommitCanonicalHistoryAsync(new(head.SessionId, head.WriterId, Guid.NewGuid(),
                head.Cursor, new(NotifyCollectionChangedAction.Remove, index.Value, -1, 1, [])),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ValidateRange(int index, int count, int total)
    {
        if (index < 0 || count < 0 || index > total - count)
            throw new ArgumentOutOfRangeException(nameof(index), "Canonical range is outside its committed cut.");
    }

    public async ValueTask<AgentDisplayHistorySnapshot> OpenCanonicalSnapshotAsync(
        string sessionId, AgentCanonicalHistoryCursor cursor, CancellationToken cancellationToken = default)
    {
        var head = await backend.ReadVersionHeadAsync(sessionId, cursor, cancellationToken).ConfigureAwait(false);
        var tree = new OrderTree(backend, head, cancellationToken);
        var last = head.Count == 0 ? null : await tree.AtAsync(head.RootId, head.Count - 1).ConfigureAwait(false);
        return new()
        {
            AgentSessionId = sessionId, SnapshotId = Guid.NewGuid().ToString("N"), Count = head.Count,
            CanonicalCursor = cursor,
            LastPosition = last is null ? null : last.Position with { Sequence = head.Count - 1 },
        };
    }

    public async ValueTask<AgentDisplayHistoryPage> ReadCanonicalPageAsync(
        ReadAgentDisplayHistoryRequest request, CancellationToken cancellationToken = default)
    {
        var cursor = request.Snapshot.CanonicalCursor ?? throw new ArgumentException("A canonical cut is required.");
        var head = await backend.ReadVersionHeadAsync(request.Snapshot.AgentSessionId, cursor,
            cancellationToken).ConfigureAwait(false);
        if (head.Count != request.Snapshot.Count)
            throw new InvalidDataException("Canonical snapshot does not match its committed cut.");
        var tree = new OrderTree(backend, head, cancellationToken);
        var end = head.Count;
        if (request.Before is { } before)
        {
            end = checked((int)before.Sequence);
            ValidateRange(end, 1, head.Count);
            if ((await tree.AtAsync(head.RootId, end).ConfigureAwait(false)).Position.Occurrence != before.Occurrence)
                throw new InvalidDataException("Canonical continuation addresses a different occurrence.");
        }
        var limits = AgentDisplayHistorySerialization.PageLimits(request);
        List<AgentDisplayHistoryMessage> rows = [];
        var bytes = 0;
        for (var index = end - 1; index >= 0 && rows.Count < limits.Messages; index--)
        {
            var value = await tree.AtAsync(head.RootId, index).ConfigureAwait(false);
            var projected = await this.ProjectAsync(head.SessionId, cursor.StreamId, value,
                cancellationToken).ConfigureAwait(false);
            projected = projected with { Position = projected.Position with { Sequence = index } };
            var size = AgentDisplayHistorySerialization.Utf8Bytes(
                JsonSerializer.Serialize(projected, AIJsonUtilities.DefaultOptions));
            if (rows.Count != 0 && size > limits.Bytes - bytes) break;
            rows.Add(projected);
            bytes += size;
        }
        rows.Reverse();
        return new()
        {
            Messages = rows.ToArray(),
            Continuation = rows.Count != 0 && rows[0].Position.Sequence > 0 ? rows[0].Position : null,
        };
    }

    public async ValueTask<AgentCanonicalHistoryChange[]> ReadCanonicalChangesAsync(
        string sessionId, AgentCanonicalHistoryCursor after, AgentCanonicalHistoryCursor through,
        int maximumChanges = 64, CancellationToken cancellationToken = default)
    {
        if (after.StreamId == Guid.Empty || after.StreamId != through.StreamId || after.Version < 0 ||
            through.Version < after.Version || maximumChanges is < 1 or > 64)
            throw new ArgumentException("Invalid canonical replay range.");
        _ = await backend.ReadVersionHeadAsync(sessionId, through, cancellationToken).ConfigureAwait(false);
        List<AgentCanonicalHistoryChange> changes = [];
        var version = after.Version;
        while (version < through.Version && changes.Count < maximumChanges)
        {
            version = checked(version + 1);
            var commit = await backend.ReadCommitAsync(sessionId, after with { Version = version },
                cancellationToken).ConfigureAwait(false);
            List<AgentDisplayHistoryMessage> rows = [];
            List<AgentCanonicalHistoryPromotion?> promotions = [];
            List<AgentCanonicalHistoryUnavailableRow> unavailable = [];
            for (var index = 0; index < commit.Rows.Length; index++)
            {
                var row = commit.Rows[index];
                try
                {
                    rows.Add(await this.ProjectAsync(sessionId, after.StreamId, row, cancellationToken).ConfigureAwait(false));
                    promotions.Add(row.Promotion);
                }
                catch (AgentCanonicalHistoryTransientUnavailableException) when (row.IsTransient)
                {
                    unavailable.Add(new(index, row));
                }
            }
            changes.Add(new(after with { Version = version - 1 }, commit.Head.Cursor, commit.Action,
                commit.OldIndex, commit.NewIndex, commit.OldCount, rows.ToArray(),
                promotions.ToArray()) { UnavailableRows = unavailable.ToArray() });
        }
        return changes.ToArray();
    }

    private async ValueTask<AgentDisplayHistoryMessage> ProjectAsync(
        string sessionId, Guid streamId, AgentCanonicalHistoryOccurrence occurrence, CancellationToken token)
    {
        var json = await backend.ReadPayloadAsync(sessionId, streamId, occurrence.Position.Occurrence,
            occurrence.Revision, -2, token).ConfigureAwait(false);
        var projected = AgentDisplayHistorySerialization.DeserializeProjection(json);
        return projected with
        {
            Position = occurrence.Position, Revision = occurrence.Revision,
            ToolPayloads = projected.ToolPayloads.Select(payload => payload.Revision > 0
                ? payload : payload with { Revision = occurrence.Revision }).ToArray(),
        };
    }

    public async ValueTask<ChatMessage> ReadCanonicalMessageAsync(
        string sessionId, Guid streamId, AgentCanonicalHistoryOccurrence occurrence,
        CancellationToken cancellationToken = default)
    {
        var metadata = await backend.ReadPayloadAsync(sessionId, streamId, occurrence.Position.Occurrence,
            occurrence.Revision, -1, cancellationToken).ConfigureAwait(false);
        var message = JsonSerializer.Deserialize<ChatMessage>(metadata, AIJsonUtilities.DefaultOptions)
            ?? throw new InvalidDataException("Canonical message metadata is missing.");
        var projection = await this.ProjectAsync(sessionId, streamId, occurrence, cancellationToken).ConfigureAwait(false);
        for (var index = 0; index < projection.Message.Contents.Count; index++)
        {
            var payload = await backend.ReadPayloadAsync(sessionId, streamId, occurrence.Position.Occurrence,
                occurrence.Revision, index, cancellationToken).ConfigureAwait(false);
            message.Contents.Add(JsonSerializer.Deserialize<AIContent>(payload, AIJsonUtilities.DefaultOptions)
                ?? throw new InvalidDataException("Canonical content is missing."));
        }
        return message;
    }

    public async ValueTask<AIContent> ReadCanonicalToolAsync(
        string sessionId, Guid streamId, AgentDisplayToolPayloadReference payload,
        CancellationToken cancellationToken = default)
    {
        if (payload.ContentIndex < 0 || payload.Revision <= 0)
            throw new ArgumentException("Invalid immutable tool body reference.");
        var json = await backend.ReadPayloadAsync(sessionId, streamId, payload.Occurrence, payload.Revision,
            payload.ContentIndex, cancellationToken).ConfigureAwait(false);
        var content = AgentDisplayHistorySerialization.DeserializeToolPayload(json);
        return content is FunctionCallContent or FunctionResultContent ? content
            : throw new InvalidDataException("The canonical reference does not identify a tool body.");
    }

    internal static (Guid? Root, AgentCanonicalOrderNode[] Nodes) BuildResetOrder(
        AgentCanonicalHistoryOccurrence[] rows, ReadOnlySpan<byte> priorities, CancellationToken cancellationToken)
    {
        if (priorities.Length != checked(rows.Length * sizeof(uint)))
            throw new ArgumentException("Fresh canonical priorities must align with every occurrence.", nameof(priorities));
        cancellationToken.ThrowIfCancellationRequested();
        if (rows.Length == 0) return (null, []);
        var links = new ResetOrderLink[rows.Length];
        var stack = new int[rows.Length];
        var count = 0;
        for (var index = 0; index < rows.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            links[index].Priority = BitConverter.ToUInt32(priorities.Slice(index * sizeof(uint), sizeof(uint)));
            while (count != 0 && links[stack[count - 1]].Priority > links[index].Priority)
                links[index].Left = stack[--count] + 1;
            if (count != 0) links[stack[count - 1]].Right = index + 1;
            stack[count++] = index;
        }
        var nodes = new AgentCanonicalOrderNode[rows.Length];
        var written = 0;
        AgentCanonicalOrderNode? Save(int address)
        {
            if (address == 0) return null;
            cancellationToken.ThrowIfCancellationRequested();
            var index = address - 1;
            var destination = written++;
            var left = Save(links[index].Left);
            var right = Save(links[index].Right);
            var node = new AgentCanonicalOrderNode(Guid.NewGuid(), rows[index], links[index].Priority,
                left?.Id, right?.Id, checked(1 + (left?.Count ?? 0) + (right?.Count ?? 0)),
                checked((rows[index].IsTransient ? 1 : 0) +
                    (left?.TransientCount ?? 0) + (right?.TransientCount ?? 0)));
            // Reserve preorder positions, but generate child IDs/counts in the original postorder.
            nodes[destination] = node;
            return node;
        }
        var root = Save(stack[0] + 1)!;
        return (root.Id, nodes);
    }

    private struct ResetOrderLink
    {
        internal uint Priority;
        internal int Left;
        internal int Right;
    }

    private sealed class OrderTree(
        IAgentCanonicalHistoryBackend backend, AgentCanonicalHistoryHead head, CancellationToken token)
    {
        private readonly Dictionary<Guid, AgentCanonicalOrderNode> read = [];
        private readonly Dictionary<Guid, AgentCanonicalOrderNode> writes = [];
        private async ValueTask<AgentCanonicalOrderNode?> GetAsync(Guid? id)
        {
            if (id is null) return null;
            if (this.writes.TryGetValue(id.Value, out var pending)) return pending;
            if (this.read.TryGetValue(id.Value, out var value)) return value;
            value = await backend.ReadNodeAsync(head.SessionId, head.Cursor.StreamId, id.Value, token).ConfigureAwait(false);
            this.read.Add(id.Value, value);
            return value;
        }
        internal async ValueTask<int> CountAsync(Guid? root)
            => (await this.GetAsync(root).ConfigureAwait(false))?.Count ?? 0;
        private async ValueTask<int> TransientCountAsync(Guid? root)
            => (await this.GetAsync(root).ConfigureAwait(false))?.TransientCount ?? 0;
        internal async ValueTask<int?> LastTransientAsync(Guid? root)
        {
            var start = 0;
            while (await this.GetAsync(root).ConfigureAwait(false) is { TransientCount: > 0 } node)
            {
                var left = await this.CountAsync(node.Left).ConfigureAwait(false);
                if (await this.TransientCountAsync(node.Right).ConfigureAwait(false) > 0)
                {
                    start += left + 1;
                    root = node.Right;
                }
                else if (node.Value.IsTransient) return start + left;
                else root = node.Left;
            }
            return null;
        }
        private async ValueTask<Guid> MakeAsync(
            AgentCanonicalHistoryOccurrence value, uint priority, Guid? left, Guid? right)
        {
            var node = new AgentCanonicalOrderNode(Guid.NewGuid(), value, priority, left, right,
                checked(1 + await this.CountAsync(left).ConfigureAwait(false) +
                    await this.CountAsync(right).ConfigureAwait(false)),
                checked((value.IsTransient ? 1 : 0) + await this.TransientCountAsync(left).ConfigureAwait(false) +
                    await this.TransientCountAsync(right).ConfigureAwait(false)));
            this.writes.Add(node.Id, node);
            return node.Id;
        }
        private async ValueTask<Guid?> MergeAsync(Guid? left, Guid? right)
        {
            if (left is null) return right;
            if (right is null) return left;
            var first = (await this.GetAsync(left).ConfigureAwait(false))!;
            var second = (await this.GetAsync(right).ConfigureAwait(false))!;
            return first.Priority < second.Priority
                ? await this.MakeAsync(first.Value, first.Priority, first.Left,
                    await this.MergeAsync(first.Right, right).ConfigureAwait(false)).ConfigureAwait(false)
                : await this.MakeAsync(second.Value, second.Priority,
                    await this.MergeAsync(left, second.Left).ConfigureAwait(false), second.Right).ConfigureAwait(false);
        }
        private async ValueTask<(Guid? Left, Guid? Right)> SplitAsync(Guid? root, int count)
        {
            var node = await this.GetAsync(root).ConfigureAwait(false);
            if (node is null) return (null, null);
            var leftCount = await this.CountAsync(node.Left).ConfigureAwait(false);
            if (count <= leftCount)
            {
                var split = await this.SplitAsync(node.Left, count).ConfigureAwait(false);
                return (split.Left, await this.MakeAsync(node.Value, node.Priority, split.Right, node.Right).ConfigureAwait(false));
            }
            else
            {
                var split = await this.SplitAsync(node.Right, count - leftCount - 1).ConfigureAwait(false);
                return (await this.MakeAsync(node.Value, node.Priority, node.Left, split.Left).ConfigureAwait(false), split.Right);
            }
        }
        internal async ValueTask<AgentCanonicalHistoryOccurrence> AtAsync(Guid? root, int index)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var node = await this.GetAsync(root).ConfigureAwait(false)
                    ?? throw new InvalidDataException("Canonical rank is not present in its cut.");
                var left = await this.CountAsync(node.Left).ConfigureAwait(false);
                if (index == left) return node.Value;
                if (index < left) root = node.Left;
                else { index -= left + 1; root = node.Right; }
            }
        }
        internal async ValueTask<AgentCanonicalHistoryOccurrence[]> RangeAsync(Guid? root, int start, int count)
        {
            var result = new AgentCanonicalHistoryOccurrence[count];
            for (var index = 0; index < count; index++)
                result[index] = await this.AtAsync(root, start + index).ConfigureAwait(false);
            return result;
        }
        internal async ValueTask<Guid?> InsertAsync(Guid? root, int index, AgentCanonicalHistoryOccurrence[] rows)
        {
            List<PendingNode> stack = [];
            var priorities = RandomNumberGenerator.GetBytes(checked(rows.Length * sizeof(uint)));
            for (var indexInRows = 0; indexInRows < rows.Length; indexInRows++)
            {
                token.ThrowIfCancellationRequested();
                var node = new PendingNode(rows[indexInRows],
                    BitConverter.ToUInt32(priorities.AsSpan(indexInRows * sizeof(uint), sizeof(uint))));
                while (stack.Count != 0 && stack[^1].Priority > node.Priority)
                {
                    node.Left = stack[^1];
                    stack.RemoveAt(stack.Count - 1);
                }
                if (stack.Count != 0) stack[^1].Right = node;
                stack.Add(node);
            }
            AgentCanonicalOrderNode? Save(PendingNode? node)
            {
                if (node is null) return null;
                token.ThrowIfCancellationRequested();
                var left = Save(node.Left);
                var right = Save(node.Right);
                var saved = new AgentCanonicalOrderNode(Guid.NewGuid(), node.Value, node.Priority,
                    left?.Id, right?.Id, checked(1 + (left?.Count ?? 0) + (right?.Count ?? 0)),
                    checked((node.Value.IsTransient ? 1 : 0) +
                        (left?.TransientCount ?? 0) + (right?.TransientCount ?? 0)));
                this.writes.Add(saved.Id, saved);
                return saved;
            }
            var incoming = Save(stack.Count == 0 ? null : stack[0]);
            return await this.InsertTreeAsync(root, index, incoming?.Id).ConfigureAwait(false);
        }
        private sealed class PendingNode(AgentCanonicalHistoryOccurrence value, uint priority)
        {
            internal AgentCanonicalHistoryOccurrence Value { get; } = value;
            internal uint Priority { get; } = priority;
            internal PendingNode? Left { get; set; }
            internal PendingNode? Right { get; set; }
        }
        internal async ValueTask<Guid?> InsertTreeAsync(Guid? root, int index, Guid? incoming)
        {
            var split = await this.SplitAsync(root, index).ConfigureAwait(false);
            return await this.MergeAsync(await this.MergeAsync(split.Left, incoming).ConfigureAwait(false),
                split.Right).ConfigureAwait(false);
        }
        internal async ValueTask<(Guid? Remaining, Guid? Range)> DetachAsync(Guid? root, int start, int count)
        {
            var first = await this.SplitAsync(root, start).ConfigureAwait(false);
            var second = await this.SplitAsync(first.Right, count).ConfigureAwait(false);
            return (await this.MergeAsync(first.Left, second.Right).ConfigureAwait(false), second.Left);
        }
        internal async ValueTask<Guid?> RemoveAsync(Guid? root, int start, int count)
            => (await this.DetachAsync(root, start, count).ConfigureAwait(false)).Remaining;
        internal AgentCanonicalOrderNode[] ReachableWrites(Guid? root)
        {
            List<AgentCanonicalOrderNode> result = [];
            void Visit(Guid? id)
            {
                if (id is null || !this.writes.TryGetValue(id.Value, out var node)) return;
                result.Add(node);
                Visit(node.Left);
                Visit(node.Right);
            }
            Visit(root);
            return result.ToArray();
        }
    }
}
