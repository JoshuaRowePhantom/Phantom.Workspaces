namespace Phantom.Workspaces.Llm;

// Logical outstanding payload ownership, not heap size. Peaks survive retirement/reconnect.
internal sealed class ProjectionOwnershipAccounting
{
    private readonly object gate = new();
    private ProjectionOwnershipSnapshot value;

    internal ProjectionOwnershipSnapshot Snapshot { get { lock (this.gate) return this.value; } }

    internal void Observe(long records, long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(records);
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (this.gate)
        {
            var before = this.value;
            var addedRecords = Math.Max(0, records - before.Records);
            var addedBytes = Math.Max(0, bytes - before.Bytes);
            this.value = new(records, bytes,
                Math.Max(before.PeakRecords, records), Math.Max(before.PeakBytes, bytes),
                before.AdmittedRecords + addedRecords, before.AdmittedBytes + addedBytes,
                before.RetiredRecords + Math.Max(0, before.Records - records),
                before.RetiredBytes + Math.Max(0, before.Bytes - bytes),
                Math.Max(before.LargestAdmissionRecords, addedRecords),
                Math.Max(before.LargestAdmissionBytes, addedBytes));
        }
    }

    internal IDisposable Rent(long records, long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(records);
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (this.gate)
        {
            this.Observe(checked(this.value.Records + records), checked(this.value.Bytes + bytes));
            return new Reservation(this, records, bytes);
        }
    }

    private sealed class Reservation(ProjectionOwnershipAccounting owner, long records, long bytes) : IDisposable
    {
        private int retired;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.retired, 1) != 0) return;
            lock (owner.gate)
                owner.Observe(owner.value.Records - records, owner.value.Bytes - bytes);
        }
    }
}

internal readonly record struct ProjectionOwnershipSnapshot(
    long Records, long Bytes, long PeakRecords, long PeakBytes,
    long AdmittedRecords, long AdmittedBytes, long RetiredRecords, long RetiredBytes,
    long LargestAdmissionRecords, long LargestAdmissionBytes);
