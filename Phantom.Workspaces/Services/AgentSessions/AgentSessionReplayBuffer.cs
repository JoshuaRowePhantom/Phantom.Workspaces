using Phantom.Workspaces.Llm.Remote;
using Phantom.Workspaces.Llm;
using System.Text;
using ProtocolReplayCursor = Phantom.Workspaces.Llm.Remote.ReplayCursor;

namespace Phantom.Workspaces.Services.AgentSessions;

internal readonly record struct ReplayReadResult
{
    public required bool IsCovered { get; init; }
    public required IReadOnlyList<AgentSessionServerFrame> Frames { get; init; }
}

internal sealed class AgentSessionReplayBuffer
{
    private const int MaximumEvents = 4096;
    private const long MaximumBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(15);
    private readonly object gate = new();
    private readonly LinkedList<Entry> entries = [];
    private readonly RuntimeEpoch epoch;
    private readonly TimeProvider timeProvider;
    private long highWaterMark;
    private long nextSequence;
    private readonly SortedDictionary<long, Entry> prepared = [];
    private long retainedBytes;
    private long preparedBytes;
    private long materializedFrameUtf8Bytes;
    private readonly ProjectionOwnershipAccounting ownership = new();
    internal ProjectionOwnershipSnapshot Ownership => this.ownership.Snapshot;
    internal long MaterializedFrameUtf8Bytes
    {
        get { lock (this.gate) return this.materializedFrameUtf8Bytes; }
    }

    internal AgentSessionReplayBuffer(RuntimeEpoch epoch, TimeProvider? timeProvider = null)
    {
        this.epoch = epoch;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal long HighWaterMark
    {
        get { lock (this.gate) return this.highWaterMark; }
    }

    internal bool Retains(long sequence)
    {
        lock (this.gate)
        {
            this.Trim();
            return this.entries.First is { } first && sequence >= first.Value.Sequence &&
                sequence <= this.highWaterMark || this.prepared.ContainsKey(sequence);
        }
    }

    internal AgentSessionServerFrame Append(
        Guid correlationId,
        AgentSessionServerEvent value,
        ProtocolReplayCursor? replayResetCursor = null,
        long retainedByteEstimate = 0,
        RemoteLiveToolBody[]? liveToolBodies = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfNegative(retainedByteEstimate);
        long sequence;
        lock (this.gate) sequence = ++this.nextSequence;
        var frame = AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
            this.epoch, sequence, correlationId, value) with
        {
            ReplayResetCursor = replayResetCursor,
            LiveToolBodies = liveToolBodies,
        };
        var bytes = Encoding.UTF8.GetByteCount(AgentSessionProtocolCodec.SerializeFrame(frame).GetRawText());
        lock (this.gate)
        {
            this.materializedFrameUtf8Bytes += bytes;
            this.CommitUnderLock(new Entry(frame, this.timeProvider.GetUtcNow(), Math.Max(bytes, retainedByteEstimate)));
            return frame;
        }
    }

    // The factory retains an already immutable event capture, not a live model lookup.
    internal long AppendDeferred(Guid correlationId, Func<AgentSessionServerEvent> prepare, long retainedByteEstimate)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(retainedByteEstimate);
        lock (this.gate)
        {
            var sequence = ++this.nextSequence;
            this.CommitUnderLock(new Entry(this, sequence, this.timeProvider.GetUtcNow(), retainedByteEstimate,
                () => AgentSessionProtocolCodec.AgentSessionProtocolEventCodec.CreateFrame(
                    this.epoch, sequence, correlationId, prepare())));
            return sequence;
        }
    }

    private void CommitUnderLock(Entry preparedEntry)
    {
        this.prepared.Add(preparedEntry.Sequence, preparedEntry);
        this.preparedBytes += preparedEntry.ChargedBytes;
        this.ownership.Observe(this.entries.Count + this.prepared.Count, this.retainedBytes + this.preparedBytes);
        while (this.prepared.Remove(this.highWaterMark + 1, out var entry))
        {
            this.preparedBytes -= entry.ChargedBytes;
            this.highWaterMark++;
            entry.Retained = true;
            this.entries.AddLast(entry);
            this.retainedBytes += entry.ChargedBytes;
            this.ownership.Observe(this.entries.Count + this.prepared.Count, this.retainedBytes + this.preparedBytes);
        }
        this.Trim();
    }

    private AgentSessionServerFrame Materialize(Entry entry, Func<AgentSessionServerFrame> prepare)
    {
        var frame = prepare();
        var bytes = Encoding.UTF8.GetByteCount(AgentSessionProtocolCodec.SerializeFrame(frame).GetRawText());
        lock (this.gate)
        {
            this.materializedFrameUtf8Bytes += bytes;
            if (entry.Retained && bytes > entry.ChargedBytes)
            {
                this.retainedBytes += bytes - entry.ChargedBytes;
                entry.ChargedBytes = bytes;
                this.ownership.Observe(this.entries.Count + this.prepared.Count, this.retainedBytes + this.preparedBytes);
                this.Trim();
            }
        }
        return frame;
    }

    internal ReplayReadResult ReadAfter(ProtocolReplayCursor cursor)
    {
        Entry[] selected;
        bool covered;
        lock (this.gate)
        {
            this.Trim();
            var first = this.entries.First?.Value.Sequence ?? this.highWaterMark + 1;
            covered = cursor.Epoch == this.epoch
                && cursor.Sequence <= this.highWaterMark
                && cursor.Sequence >= first - 1;
            selected = covered ? this.entries.Where(entry => entry.Sequence > cursor.Sequence).ToArray() : [];
        }
        // A selected immutable cut owns its entries even if later publications trim them.
        // Demand encoding must not hold replay admission or discover a newer source revision.
        return new ReplayReadResult { IsCovered = covered, Frames = selected.Select(entry => entry.Frame.Value).ToArray() };
    }

    private void Trim()
    {
        var cutoff = this.timeProvider.GetUtcNow() - MaximumAge;
        while (this.entries.First is { } first
               && (this.entries.Count > MaximumEvents || this.retainedBytes > MaximumBytes || first.Value.CreatedAt < cutoff))
        {
            this.retainedBytes -= first.Value.ChargedBytes;
            first.Value.Retained = false;
            this.entries.RemoveFirst();
            this.ownership.Observe(this.entries.Count + this.prepared.Count,
                this.retainedBytes + this.preparedBytes);
        }
    }

    private sealed class Entry
    {
        internal Entry(AgentSessionServerFrame frame, DateTimeOffset createdAt, long bytes)
        {
            this.Sequence = frame.Sequence;
            this.CreatedAt = createdAt;
            this.ChargedBytes = bytes;
            this.Frame = new(() => frame);
        }

        internal Entry(AgentSessionReplayBuffer owner, long sequence, DateTimeOffset createdAt, long bytes,
            Func<AgentSessionServerFrame> prepare)
        {
            this.Sequence = sequence;
            this.CreatedAt = createdAt;
            this.ChargedBytes = bytes;
            this.Frame = new(() => owner.Materialize(this, prepare));
        }

        internal long Sequence { get; }
        internal DateTimeOffset CreatedAt { get; }
        internal long ChargedBytes { get; set; }
        internal bool Retained { get; set; }
        internal Lazy<AgentSessionServerFrame> Frame { get; }
    }
}
