using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LibGit2Sharp;
using Phantom.Workspaces.Data;

namespace Phantom.Workspaces.Data.Offline;

/// <summary>Committed Git snapshots. Timestamp identity is committer time plus SHA;
/// first-parent ancestry, never SHA lexical order, defines accepted snapshot cuts.</summary>
public sealed class GitDataAccessLayer : IDataAccessLayer
{
    private readonly FilesystemDataAccessLayer filesystemDataAccessLayer;
    private readonly TimeProvider timeProvider;
    private readonly List<CommitSnapshot> commits = new();
    private readonly Dictionary<string, int> commitPositions = new(StringComparer.Ordinal);
    private readonly Dictionary<EntityId, List<Timestamp>> history = new();
    private readonly Dictionary<EntityId, (EntityVersion Version, EntitySnapshot Snapshot)> snapshots = new();
    private static readonly CommitSnapshot Empty = new(new Timestamp(DateTimeOffset.UnixEpoch, ""),
        ImmutableDictionary<EntityId, EntityVersion>.Empty);

    public GitDataAccessLayer(string repositoryPath, TimeProvider? timeProvider = null)
    {
        this.RepositoryPath = repositoryPath;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.InitializeLocalRepository();
        this.filesystemDataAccessLayer = new FilesystemDataAccessLayer(repositoryPath, this.timeProvider);
    }

    public string RepositoryPath { get; }
    internal Action? WaitingForSnapshot { get; set; }
    internal Action? BeforeCommit { get; set; }
    internal Action? BeforeHardReset { get; set; }
    internal Action<int>? TrackedContentRead { get; set; }
    internal Action? SnapshotBlobRead { get; set; }

    public bool InitializeLocalRepository()
    {
        Directory.CreateDirectory(this.RepositoryPath);
        if (Repository.IsValid(this.RepositoryPath)) return false;
        Repository.Init(this.RepositoryPath);
        return true;
    }

    public async Task<GetResult> GetAsync(GetRequest request, CancellationToken cancellationToken = default)
    {
        var views = await this.ReadAsync(repository =>
        {
            return Cuts(request.Timestamps).Select(timestamp =>
            {
                var cut = this.ResolveCut(timestamp);
                var direct = request.Properties is null && request.Entities.All(entity =>
                    entity.EntityId is not null && entity.Properties is null &&
                    (entity.RelationshipsToReturn ?? request.RelationshipsToReturn) is null);
                return (Timestamp: timestamp, Entities: direct ? request.Entities
                    .Select(entity => this.ReadEntity(repository, cut, entity.EntityId!.Value))
                    .OfType<EntitySnapshot>().DistinctBy(entity => entity.EntityId).ToArray() : null,
                    Evaluator: direct ? null : this.CreateEvaluator(repository, cut, this.GetCandidates(repository, cut, request)));
            }).ToArray();
        }, cancellationToken).ConfigureAwait(false);
        var batches = new List<TimestampedEntityBatch>();
        foreach (var view in views)
        {
            var entities = view.Entities ?? (await view.Evaluator!.GetAsync(request with { Timestamps = null },
                cancellationToken).ConfigureAwait(false)).Batches.Single().Entities;
            batches.Add(new TimestampedEntityBatch { Timestamp = view.Timestamp, Entities = entities });
        }
        return new GetResult { Batches = batches };
    }

    public async Task<QueryResult> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default)
    {
        var views = await this.ReadAsync(repository => Cuts(request.Timestamps)
            .Select(timestamp =>
            {
                var cut = this.ResolveCut(timestamp);
                return (Timestamp: timestamp, Evaluator: this.CreateEvaluator(repository, cut,
                    cut.Entities.Where(pair => pair.Value.Data is not null).Select(pair => pair.Key)));
            }).ToArray(), cancellationToken).ConfigureAwait(false);
        var batches = new List<TimestampedQueryBatch>();
        foreach (var view in views)
        {
            var result = await view.Evaluator.QueryAsync(request with { Timestamps = null }, cancellationToken).ConfigureAwait(false);
            batches.Add(result.Batches.Single() with { Timestamp = view.Timestamp });
        }
        return new QueryResult { Batches = batches, AuthoritativeTimestamp = new Timestamp(this.timeProvider.GetUtcNow(), "query") };
    }

    public Task<ExportResult> ExportAsync(ExportRequest request, CancellationToken cancellationToken = default)
        => this.ReadAsync(repository =>
        {
            var cut = this.ResolveCut(null);
            var entities = request.SnapshotTime is null || !this.commitPositions.ContainsKey(request.SnapshotTime.Value.ChangeId)
                ? cut.Entities.Keys.Select(id => this.ReadEntity(repository, cut, id)!)
                : this.commits.Skip(this.CutPosition(request.SnapshotTime.Value) + 1)
                    .SelectMany(commit => commit.Entities.Where(pair => pair.Value.Time == commit.Time)
                        .Select(pair => this.ReadEntity(repository, commit, pair.Key)!));
            return new ExportResult
            {
                FinalSnapshotTime = cut.Time,
                ChangeBatches = entities.Select(entity => new ExportChangeBatch
                    {
                        ChangeTime = entity.ModifiedTime,
                        Entities = [new QueryEntitySnapshot
                        {
                            EntityId = entity.EntityId, Data = entity.Data, ModifiedTime = entity.ModifiedTime,
                            ConcurrencyTag = entity.ConcurrencyTag, Relationships = entity.Relationships,
                            MatchingClauseIdentifiers = Array.Empty<QueryClauseIdentifier>(),
                        }],
                    }).ToArray(),
            };
        }, cancellationToken);

    public Task<GetHistoryResult> GetHistoryAsync(GetHistoryRequest request, CancellationToken cancellationToken = default)
        => this.ReadAsync(_ => new GetHistoryResult
        {
            History = request.EntityIds.Select(id => new EntityHistoryEntry
            {
                EntityId = id,
                UpdateTimes = this.history.TryGetValue(id, out var times) ? times.ToArray() : Array.Empty<Timestamp>(),
            }).ToArray(),
        }, cancellationToken);

    public Task<GetChangedEntitiesResult> GetChangedEntitiesAsync(GetChangedEntitiesRequest request,
        CancellationToken cancellationToken = default)
        => this.ReadAsync(repository =>
        {
            var current = this.ResolveCut(null);
            return new GetChangedEntitiesResult
            {
                Entities = request.EntityIdTimestamps.Where(entry =>
                {
                    if (!current.Entities.TryGetValue(entry.EntityId, out var version)) return false;
                    if (this.commitPositions.TryGetValue(entry.Timestamp.ChangeId, out var position))
                        return this.commitPositions[version.Time.ChangeId] > position;
                    // Legacy/other-lineage tokens have no accepted ancestry. Resynchronize
                    // rather than lose same-second or clock-skewed changes during migration.
                    return version.Time != entry.Timestamp;
                }).Select(entry => new ChangedEntitySnapshot
                {
                    Entity = this.ReadEntity(repository, current, entry.EntityId),
                }).ToArray(),
            };
        }, cancellationToken);

    private Task<T> ReadAsync<T>(Func<Repository, T> read, CancellationToken cancellationToken)
        => RepositorySnapshotLock.RunAsync(this.RepositoryPath, () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var repository = new Repository(this.RepositoryPath);
            this.Refresh(repository, cancellationToken);
            return read(repository);
        }, cancellationToken, this.WaitingForSnapshot);

    public Task<UpdateResult> UpdateAsync(UpdateRequest request, CancellationToken cancellationToken = default)
        => RepositorySnapshotLock.RunAsync(this.RepositoryPath, () => this.UpdateCore(request, cancellationToken),
            cancellationToken, this.WaitingForSnapshot);

    private UpdateResult UpdateCore(UpdateRequest request, CancellationToken cancellationToken)
    {
        var retriedAfterPushFailure = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var update = RepositoryStartupDiagnostics.Start("git-update");
            Repository repository;
            using (RepositoryStartupDiagnostics.Start("git-open-repository"))
                repository = new Repository(this.RepositoryPath);
            using var repositoryLifetime = repository;
            var hasRemote = repository.Network.Remotes["origin"] is not null;
            using (RepositoryStartupDiagnostics.Start("git-reset-before-update"))
                this.ResetBeforeUpdate(repository, hasRemote, cancellationToken);
            this.Refresh(repository, cancellationToken);
            var before = this.ResolveCut(null);
            UpdateResult result;
            // Legacy deletions had no metadata file. Their accepted commit still
            // supplies the tombstone needed for optimistic concurrency validation.
            this.filesystemDataAccessLayer.DeletedSnapshotSource = id =>
                before.Entities.TryGetValue(id, out var version) && version.Data is null
                    ? this.ReadEntity(repository, before, id) : null;
            try
            {
                using (RepositoryStartupDiagnostics.Start("git-filesystem-update"))
                    result = this.filesystemDataAccessLayer.UpdateLocked(request);
            }
            finally { this.filesystemDataAccessLayer.DeletedSnapshotSource = null; }
            if (result.EntityResults.Any(entity => entity.UpdateState == UpdateState.Failed))
                return this.ProjectResult(repository, before, result);
            using (RepositoryStartupDiagnostics.Start("git-stage-files"))
            {
                string[] paths;
                using (RepositoryStartupDiagnostics.Start("git-discover-stage-paths"))
                    paths = repository.RetrieveStatus().Select(entry => entry.FilePath)
                        .Where(path => path.StartsWith("entities/", StringComparison.Ordinal) ||
                            path.StartsWith("entityNames/", StringComparison.Ordinal) ||
                            path.StartsWith("entityNamePrefixes/", StringComparison.Ordinal)).ToArray();
                if (paths.Length > 0) Commands.Stage(repository, paths);
            }
            bool dirty;
            using (RepositoryStartupDiagnostics.Start("git-read-status"))
            using (var changes = repository.Diff.Compare<TreeChanges>(repository.Head.Tip?.Tree, DiffTargets.Index))
                dirty = changes.Count != 0;
            if (dirty)
            {
                var signature = new Signature("Phantom Workspaces", "noreply@workspaces.phantom.to", this.timeProvider.GetUtcNow());
                using (RepositoryStartupDiagnostics.Start("git-commit"))
                {
                    this.BeforeCommit?.Invoke();
                    repository.Commit(string.IsNullOrWhiteSpace(request.UpdateMetadata.Comment.Text)
                        ? "Update entities" : request.UpdateMetadata.Comment.Text, signature, signature);
                }
                // Commit builds libgit2's TREE cache in memory. Persist it before
                // reopening so later small updates reuse unchanged subtrees.
                using (RepositoryStartupDiagnostics.Start("git-persist-tree-cache"))
                    repository.Index.Write();
            }
            if (hasRemote && dirty)
            {
                try { repository.Network.Push(repository.Head, new PushOptions()); }
                catch (NonFastForwardException)
                {
                    if (retriedAfterPushFailure)
                        throw new InvalidOperationException("Push failed due to non-fast-forward after retry. Fetch the remote branch and retry the update.");
                    Commands.Fetch(repository, "origin", Array.Empty<string>(), new FetchOptions(), null);
                    retriedAfterPushFailure = true;
                    continue;
                }
            }
            this.Refresh(repository, cancellationToken);
            return this.ProjectResult(repository, this.ResolveCut(null), result);
        }
    }

    private UpdateResult ProjectResult(Repository repository, CommitSnapshot cut, UpdateResult result)
        => result with
        {
            EntityResults = result.EntityResults.Select(entity =>
            {
                var accepted = this.ReadEntity(repository, cut, entity.ResultingEntityId);
                return entity with { CurrentEntity = accepted, ConcurrencyTag = accepted?.ConcurrencyTag };
            }).ToArray(),
        };

    private void ResetBeforeUpdate(Repository repository, bool hasRemote, CancellationToken cancellationToken)
    {
        var target = hasRemote ? repository.Head.TrackedBranch?.Tip
            ?? repository.Branches[$"origin/{repository.Head.FriendlyName}"]?.Tip
            ?? repository.Branches["origin/main"]?.Tip ?? repository.Head.Tip : repository.Head.Tip;
        if (target is not null)
        {
            var indexAllowsFastPath = IndexAllowsFastPath(repository, cancellationToken);
            // Verify the index against HEAD and the tracked bytes against the
            // index before omitting a hard checkout, even if file stats match.
            // Untracked files retain the existing hard-reset/staging policy.
            // Even an identical tree requires reset to clear a pending operation.
            if (repository.Info.CurrentOperation == CurrentOperation.None &&
                target.Id == repository.Head.Tip?.Id &&
                indexAllowsFastPath &&
                !HasTrackedChanges(repository, target.Tree) && this.WorkingTreeMatchesIndex(repository, cancellationToken))
                return;
            this.BeforeHardReset?.Invoke();
            repository.Reset(ResetMode.Hard, target);
            // Reset can retain flags AND trust spoofed cached file stats. Every
            // fallback needs fresh entries, not only flagged-index fallbacks.
            // Keep the first reset so staged additions are retired before rebuilding.
            repository.Index.Clear();
            repository.Index.Replace(target.Tree);
            repository.Index.Write();
            repository.Reset(ResetMode.Hard, target);
        }
    }

    private static bool HasTrackedChanges(Repository repository, Tree accepted)
    {
        using var status = RepositoryStartupDiagnostics.Start("git-check-tracked-status");
        // On the normal Windows setup, Git ignores executable-bit and casing
        // changes. The exact content check below already verifies index vs.
        // worktree, so only the accepted tree vs. index comparison is needed here.
        if (OperatingSystem.IsWindows()
            && repository.Config.Get<bool>("core.filemode")?.Value == false
            && repository.Config.Get<bool>("core.ignorecase")?.Value == true)
        {
            using var changes = repository.Diff.Compare<TreeChanges>(accepted, DiffTargets.Index);
            return changes.Count != 0;
        }
        return repository.RetrieveStatus(new StatusOptions
        {
            IncludeUntracked = false,
            DetectRenamesInIndex = false,
            DetectRenamesInWorkDir = false,
        }).IsDirty;
    }

    private static bool IndexAllowsFastPath(Repository repository, CancellationToken cancellationToken)
    {
        // LibGit2Sharp does not expose skip-worktree. Inspect only the index metadata;
        // extended flags (including skip-worktree), assume-unchanged and unsupported
        // formats require reset plus index reconstruction before status-based staging.
        var path = Path.Combine(repository.Info.Path, "index");
        if (!File.Exists(path)) return false;
        using var stream = File.OpenRead(path);
        if (stream.Length < 12) return false;
        Span<byte> header = stackalloc byte[62];
        stream.ReadExactly(header[..12]);
        var version = BinaryPrimitives.ReadUInt32BigEndian(header[4..8]);
        var count = BinaryPrimitives.ReadUInt32BigEndian(header[8..12]);
        if (!header[..4].SequenceEqual("DIRC"u8) || version is not (2 or 3) || count != repository.Index.Count)
            return false;
        for (var index = 0u; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = stream.Position;
            if (stream.Length - start < header.Length) return false;
            stream.ReadExactly(header);
            var flags = BinaryPrimitives.ReadUInt16BigEndian(header[60..62]);
            if ((flags & 0xf000) != 0)
                return false;
            var length = flags & 0x0fff;
            if (length == 0x0fff)
            {
                int next;
                do { next = stream.ReadByte(); } while (next > 0);
                if (next != 0) return false;
            }
            else
            {
                stream.Seek(length, SeekOrigin.Current);
                if (stream.ReadByte() != 0) return false;
            }
            var consumed = stream.Position - start;
            stream.Seek((8 - consumed % 8) % 8, SeekOrigin.Current);
        }
        return true;
    }

    private bool WorkingTreeMatchesIndex(Repository repository, CancellationToken cancellationToken)
    {
        using var verification = RepositoryStartupDiagnostics.Start("git-verify-tracked-content");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        Span<byte> buffer = stackalloc byte[8192];
        foreach (var entry in repository.Index)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Mode is not (Mode.NonExecutableFile or Mode.ExecutableFile))
                return false;
            var path = Path.Combine(repository.Info.WorkingDirectory, entry.Path);
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            // Most files already use canonical blob bytes; avoid loading their blobs.
            hash.AppendData(Encoding.ASCII.GetBytes("blob " + stream.Length.ToString(CultureInfo.InvariantCulture) + "\0"));
            int count;
            while ((count = stream.Read(buffer)) != 0)
            {
                this.TrackedContentRead?.Invoke(count);
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer[..count]);
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(entry.Id.Sha, StringComparison.OrdinalIgnoreCase) &&
                !this.CheckoutContentMatchesIndex(repository, entry, stream, buffer, cancellationToken))
                return false;
        }
        return true;
    }

    private bool CheckoutContentMatchesIndex(Repository repository, IndexEntry entry, Stream actual,
        Span<byte> actualBuffer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // A clean checkout can differ from canonical blob bytes (for example CRLF).
        // Compare with Git's actual checkout representation, never normalize external edits.
        using var expected = repository.Lookup<Blob>(entry.Id).GetContentStream(new FilteringOptions(entry.Path));
        actual.Position = 0;
        Span<byte> expectedBuffer = stackalloc byte[8192];
        int count;
        while ((count = actual.Read(actualBuffer)) != 0)
        {
            this.TrackedContentRead?.Invoke(count);
            cancellationToken.ThrowIfCancellationRequested();
            if (expected.ReadAtLeast(expectedBuffer[..count], count, throwOnEndOfStream: false) != count ||
                !actualBuffer[..count].SequenceEqual(expectedBuffer[..count]))
                return false;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return expected.ReadByte() == -1;
    }

    private void Refresh(Repository repository, CancellationToken cancellationToken)
    {
        var head = repository.Head.Tip;
        var previous = this.commits.LastOrDefault()?.Time.ChangeId;
        if (head?.Sha == previous) return;
        var pending = new List<Commit>();
        var cursor = head;
        while (cursor is not null && cursor.Sha != previous)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pending.Add(cursor);
            cursor = cursor.Parents.FirstOrDefault();
        }
        if (cursor is null)
        {
            this.commits.Clear();
            this.commitPositions.Clear();
            this.history.Clear();
            this.snapshots.Clear();
        }
        pending.Reverse();
        foreach (var commit in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entities = (this.commits.LastOrDefault() ?? Empty).Entities;
            using var changes = repository.Diff.Compare<TreeChanges>(commit.Parents.FirstOrDefault()?.Tree,
                commit.Tree, new LibGit2Sharp.CompareOptions { Similarity = SimilarityOptions.None });
            var time = new Timestamp(commit.Committer.When.ToUniversalTime(), commit.Sha);
            var identifiers = new HashSet<EntityId>();
            void ApplyBlob(string path, string? blob)
            {
                if (!path.StartsWith("entities/", StringComparison.Ordinal)
                    || Path.GetExtension(path) is not (".json" or ".meta")
                    || !Guid.TryParse(Path.GetFileNameWithoutExtension(path), out var value))
                    return;
                var id = new EntityId(value);
                entities.TryGetValue(id, out var previousVersion);
                var data = Path.GetExtension(path) == ".json" ? blob : previousVersion?.Data;
                var metadata = Path.GetExtension(path) == ".meta" ? blob : previousVersion?.Metadata;
                entities = entities.SetItem(id, new EntityVersion(time, data, metadata));
                identifiers.Add(id);
                this.snapshots.Remove(id);
            }
            // The first-parent diff already owns exact accepted blob identities.
            // Resolving each path through the tree again rereads every shard.
            foreach (var change in changes)
            {
                if (change.OldPath != change.Path)
                    ApplyBlob(change.OldPath, null);
                ApplyBlob(change.Path, change.Status == ChangeKind.Deleted ? null : change.Oid.Sha);
            }
            foreach (var id in identifiers)
            {
                if (!this.history.TryGetValue(id, out var times)) this.history.Add(id, times = new());
                times.Add(time);
            }
            this.commitPositions.Add(commit.Sha, this.commits.Count);
            this.commits.Add(new CommitSnapshot(time, entities));
        }
    }

    private CommitSnapshot ResolveCut(Timestamp? timestamp)
    {
        if (timestamp is null) return this.commits.LastOrDefault() ?? Empty;
        if (this.commitPositions.TryGetValue(timestamp.Value.ChangeId, out var position))
            return this.commits[position];
        if (timestamp.Value.ChangeId.Length == 40 && timestamp.Value.ChangeId.All(char.IsAsciiHexDigit))
            throw new ArgumentException("The Git snapshot is not in the accepted first-parent history.", nameof(timestamp));
        // Legacy numeric/local tokens cannot establish Git causality. A wall-clock
        // cut includes the entire matching second; known SHAs select exact ancestry.
        return this.commits.LastOrDefault(commit => commit.Time.DateTime <= timestamp.Value.DateTime) ?? Empty;
    }

    private int CutPosition(Timestamp timestamp)
    {
        var cut = this.ResolveCut(timestamp);
        return this.commitPositions.GetValueOrDefault(cut.Time.ChangeId, -1);
    }

    private EntitySnapshot? ReadEntity(Repository repository, CommitSnapshot cut, EntityId id)
    {
        if (!cut.Entities.TryGetValue(id, out var version)) return null;
        if (this.snapshots.TryGetValue(id, out var cached) && cached.Version == version)
            return cached.Snapshot;
        JsonElement? data = null;
        string? text = null;
        if (version.Data is not null)
        {
            this.SnapshotBlobRead?.Invoke();
            text = repository.Lookup<Blob>(version.Data).GetContentText();
            using var document = JsonDocument.Parse(text);
            data = document.RootElement.Clone();
        }
        string token;
        if (version.Metadata is not null)
        {
            this.SnapshotBlobRead?.Invoke();
            using var metadata = JsonDocument.Parse(repository.Lookup<Blob>(version.Metadata).GetContentText());
            token = metadata.RootElement.GetProperty("concurrencyTag").GetString()!;
        }
        else token = text is null ? version.Time.ChangeId : FilesystemDataAccessLayer.ContentToken(text);
        var snapshot = new EntitySnapshot
        {
            EntityId = id, Data = data, ConcurrencyTag = new ConcurrencyTag(token),
            ModifiedTime = version.Time, Relationships = Array.Empty<EntitySnapshot>(),
        };
        // At most one decoded version per entity; historical reads replace it,
        // rather than retaining a decoded full-history payload cache.
        this.snapshots[id] = (version, snapshot);
        return snapshot;
    }

    private InMemoryDataAccessLayer CreateEvaluator(Repository repository, CommitSnapshot cut, IEnumerable<EntityId>? identifiers = null)
        => InMemoryDataAccessLayer.FromSnapshot((identifiers ?? cut.Entities.Keys)
            .Select(id => this.ReadEntity(repository, cut, id)).OfType<EntitySnapshot>(), this.timeProvider);

    private IEnumerable<EntityId> GetCandidates(Repository repository, CommitSnapshot cut, GetRequest request)
    {
        var candidates = new HashSet<EntityId>();
        var tree = cut == Empty ? null : repository.Lookup<Commit>(cut.Time.ChangeId).Tree;
        foreach (var entity in request.Entities)
        {
            if (entity.EntityId is { } id) candidates.Add(id);
            else if (entity.EntityName is not { } name) candidates.UnionWith(cut.Entities.Keys);
            else
            {
                var hash = FilesystemDataAccessLayer.ComputeEntityNameHash(name);
                var shard = $"{hash[..2]}/{hash.Substring(2, 2)}/{hash.Substring(4, 2)}";
                var exact = entity.EnumerateChildren == EnumerateChildrenAction.EnumerateSelf;
                var index = tree?[exact ? $"entityNames/{shard}" : $"entityNamePrefixes/{shard}/{hash}"]?.Target as Tree;
                foreach (var filename in IndexFiles(index))
                {
                    var identifier = exact && filename.StartsWith(hash + "_", StringComparison.Ordinal)
                        ? filename[(hash.Length + 1)..] : exact ? "" : filename;
                    if (Guid.TryParse(identifier, out var guid)) candidates.Add(new EntityId(guid));
                }
            }
        }
        if (request.RelationshipsToReturn is not null || request.Entities.Any(entity => entity.RelationshipsToReturn is not null))
        {
            foreach (var id in candidates.ToArray())
            {
                var path = this.EntityPath(id);
                var directory = tree?[path[..path.LastIndexOf('/')]]?.Target as Tree;
                if (directory is null) continue;
                var prefix = id + "_";
                foreach (var entry in directory)
                    if (entry.Name.StartsWith(prefix, StringComparison.Ordinal) && entry.Name.EndsWith(".rel", StringComparison.Ordinal)
                        && Guid.TryParse(entry.Name[prefix.Length..^4], out var related))
                        candidates.Add(new EntityId(related));
            }
        }
        return candidates;
    }

    private static IEnumerable<string> IndexFiles(Tree? tree)
    {
        if (tree is null) yield break;
        foreach (var entry in tree)
            if (entry.Target is Tree subtree)
                foreach (var name in IndexFiles(subtree)) yield return name;
            else yield return entry.Name;
    }

    private string EntityPath(EntityId id) => Path.GetRelativePath(this.RepositoryPath,
        Path.Combine(FilesystemDataAccessLayer.GetEntityDirectory(this.RepositoryPath, id), $"{id}.json")).Replace('\\', '/');
    private static IEnumerable<Timestamp?> Cuts(IReadOnlyCollection<Timestamp?>? timestamps)
        => timestamps is { Count: > 0 } ? timestamps : new Timestamp?[] { null };
    private sealed record EntityVersion(Timestamp Time, string? Data, string? Metadata);
    private sealed record CommitSnapshot(Timestamp Time, ImmutableDictionary<EntityId, EntityVersion> Entities);
}
