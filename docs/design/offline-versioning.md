# Offline entity versions

## Git-backed storage

An entity's public `ModifiedTime` is the actual **committer time (whole seconds,
UTC) and SHA** of its last accepted modifying commit. It is not the author time,
a pre-commit clock sample, a counter, or the current HEAD of an unrelated entity.
The SHA is derived after commit; it is never embedded in the contents of that
same commit. Opaque concurrency tags are persisted separately in entity metadata.

Get, query entities, update results, history, changed-entity results, and export
entities expose the same accepted versions. Deletion is a version too: metadata
retains a tombstone and its concurrency tag. Legacy Git deletions without retained
metadata are reconstructed from history. Reads use committed objects, not dirty
working-tree edits. The snapshot mutex protects reset/update/commit/push and
cache construction; returned read snapshots retain no native repository owner.

SHA lexical order is **not chronology**. The accepted first-parent history defines
exact snapshot cuts, including several commits with identical timestamps or a
clock moving backwards. Get/query with a recognized SHA selects that cut; history
is returned in ancestry order. A foreign/discarded SHA cannot be used as an as-of
cut and is rejected rather than silently selecting a different same-second commit.
Unknown legacy/local as-of tokens have only a wall-clock boundary and include
the whole matching second; they cannot reconstruct an old numeric sub-second cut.

Changed-entity requests compare recognized commit positions. Unknown legacy or
other-lineage tokens conservatively return the current entity for resynchronizing,
even if its whole-second Git time precedes a legacy fractional-second time.
Export without a cursor returns the current snapshots (including tombstones).
Export after a recognized cursor returns subsequent accepted entity versions in
ancestry order; an unknown cursor requests a full current resynchronization.
`FinalSnapshotTime` identifies the accepted HEAD, including commits that changed
no entities. Query `AuthoritativeTimestamp` remains the service's **evaluation
clock**, not an entity version, so distributed expiry does not freeze at HEAD time.

An unchanged HEAD reuses a metadata-only history index. New commits extend it
using changed paths; reset or branch replacement rebuilds it once. The cache
stores immutable entity blob identities/version metadata, **not historical JSON
or tool bodies**. ID reads load only the requested blobs. Named reads use the
committed name indexes; relationship reads include their committed markers.
Full queries/exports still materialize the snapshots their contracts require.

Identical-content writes with valid concurrency are no-ops; failed optimistic
updates do not create a commit. Results are projected from the accepted commit,
including after the existing bounded non-fast-forward fetch/reset/reapply path;
a rejected local commit is never reported as accepted.

## Standalone filesystem storage

There is no Git identity. Metadata stores the injected UTC clock and an independent
random local change identity, plus a separate random concurrency token. Equal-clock
local identities are distinct but not chronologically sortable. Changed-entity
checks at an equal clock conservatively report a different identity. Only current
snapshots/tombstones survive; this backend does not claim historical reconstruction
and still rejects historical queries. Exact current-time identity is usable for
Get; a different same-clock token does not establish an earlier local version.

Entity data and metadata retain their original atomic staging, durable flush,
closed-writer, replace/move, and cleanup operations. Readers retain delete sharing.
Metadata tombstones persist deletes across reopen without a global allocator.

## Existing repositories

Numeric metadata remains readable as an opaque token until an actual edit writes
a fresh token. Metadata-free legacy data uses a content-derived opaque token.
Git version time always comes from the actual modifying commit, including for
legacy entities.

Neither `.snapshot-revision` nor Git's `phantom-snapshot-revision` is created,
read, scanned, reserved, or updated by version allocation. Existing files are not
deleted or migrated in place. Untracked legacy markers are not staged by entity
updates; tracked files remain ordinary Git content subject to the repository's
existing fetch/reset behavior. Only entity data/name-index paths are staged.
The old numeric high-watermark/reset requirements and revision-publication fault
controls are superseded. Atomic entity-data/metadata failure and ownership
diagnostics remain; removing counter publications does not explain or waive a
different filesystem or cleanup failure.
