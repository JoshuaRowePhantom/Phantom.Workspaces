using System.Security.Cryptography;
using System.Text;

namespace Phantom.Workspaces.ProcessAcceptance;

public sealed class PublishedSplitArtifactPruneException(string publishedPath, Exception cause)
    : IOException("Sanitized split evidence was published, but pruning an older artifact failed.", cause)
{
    public string PublishedPath { get; } = publishedPath;
}

public sealed class SplitFailureArtifacts(string root, int maximumCount = 20,
    long maximumBytes = 8 * 1024 * 1024, TimeSpan? maximumAge = null, TimeProvider? clock = null)
{
    private const string Receipt = "split-sanitized-v1.finalized";
    private static readonly string[] RoleDirectories = ["caller-logs", "worker-logs", "hub-logs"];
    private readonly string root = Path.GetFullPath(root);

    public string AllocatePath() => Path.Combine(this.root, Guid.NewGuid().ToString("N"));

    public void Publish(string destination, Action<string> write)
    {
        var id = Path.GetFileName(destination);
        if (!Guid.TryParseExact(id, "N", out _) || destination != Path.Combine(this.root, id) ||
            maximumCount < 1 || maximumBytes < 1 || maximumAge <= TimeSpan.Zero)
            throw new ArgumentException("Invalid owned split artifact destination or policy.");
        Directory.CreateDirectory(this.root);
        if (IsLink(this.root)) throw new IOException("The split artifact namespace cannot be a link.");
        var staging = Path.Combine(this.root, ".active-" + id);
        var name = OperatingSystem.IsWindows() ? this.root.ToUpperInvariant() : this.root;
        using var mutex = new Mutex(false, "Phantom.SplitArtifacts." +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))));
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The split artifact retention lock did not become available.");
        }
        catch (AbandonedMutexException) { /* The previous process exited; inspect only finalized directories. */ }
        var ownsStaging = false;
        var published = false;
        try
        {
            if (Path.Exists(staging) || Path.Exists(destination))
                throw new IOException("The split artifact destination is already occupied.");
            Directory.CreateDirectory(staging);
            ownsStaging = true;
            write(staging);
            var now = (clock ?? TimeProvider.System).GetUtcNow();
            File.WriteAllText(Path.Combine(staging, Receipt), $"split-sanitized-v1 {id}\n");
            File.SetLastWriteTimeUtc(Path.Combine(staging, Receipt), now.UtcDateTime);
            if (Inspect(staging, id) is not { } current || current.Bytes > maximumBytes)
                throw new IOException("The split artifact does not fit its owned retention budget.");
            Directory.Move(staging, destination);
            ownsStaging = false;
            published = true;
            var count = 1;
            var bytes = current.Bytes;
            var oldest = now.UtcDateTime - (maximumAge ?? TimeSpan.FromDays(14));
            var failures = new List<Exception>();
            var candidates = new List<Artifact>();
            foreach (var path in Directory.EnumerateDirectories(this.root))
            {
                var oldId = Path.GetFileName(path);
                if (path == destination || !Guid.TryParseExact(oldId, "N", out _)) continue;
                try
                {
                    if (Inspect(path, oldId) is { } candidate) candidates.Add(candidate);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failures.Add(new IOException("Could not inspect an older split artifact: " + oldId, error));
                }
            }
            foreach (var candidate in candidates.OrderByDescending(artifact => artifact.Published))
            {
                if (candidate.Published >= oldest && count < maximumCount && candidate.Bytes <= maximumBytes - bytes)
                {
                    count++;
                    bytes += candidate.Bytes;
                    continue;
                }
                // Delete only files proven to belong to this finalized bundle. Never recurse.
                try
                {
                    foreach (var file in candidate.Files) File.Delete(file);
                    foreach (var directory in candidate.RoleFolders) Directory.Delete(directory);
                    File.Delete(Path.Combine(candidate.Path, Receipt));
                    Directory.Delete(candidate.Path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failures.Add(new IOException("Could not prune an older split artifact: " + Path.GetFileName(candidate.Path), error));
                }
            }
            if (failures.Count == 1) throw failures[0];
            if (failures.Count > 1) throw new AggregateException("Split artifact retention encountered candidate I/O failures.", failures);
        }
        catch (Exception prune) when (published)
        {
            throw new PublishedSplitArtifactPruneException(destination, prune);
        }
        catch (Exception primary) when (ownsStaging)
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception cleanup)
            {
                throw new AggregateException("Split artifact publication and staging cleanup failed.", primary,
                    new IOException("Could not clean split artifact staging: " + staging, cleanup));
            }
            throw;
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private sealed record Artifact(string Path, DateTime Published, string[] Files, string[] RoleFolders, long Bytes);

    private static Artifact? Inspect(string path, string id)
    {
        if (IsLink(path)) return null;
        var marker = new FileInfo(Path.Combine(path, Receipt));
        FileAttributes markerAttributes;
        try { markerAttributes = File.GetAttributes(marker.FullName); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        var proof = $"split-sanitized-v1 {id}\n";
        if ((markerAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            marker.Length != proof.Length ||
            File.ReadAllText(marker.FullName) != proof)
            return null;
        var files = new List<string>();
        var folders = new List<string>();
        long bytes = marker.Length;
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            if (entry == marker.FullName) continue;
            if (IsLink(entry)) return null;
            if (Directory.Exists(entry))
            {
                if (!RoleDirectories.Contains(Path.GetFileName(entry), StringComparer.Ordinal)) return null;
                folders.Add(entry);
                foreach (var log in Directory.EnumerateFileSystemEntries(entry))
                    if (!Add(log)) return null;
            }
            else if (!Add(entry)) return null;
        }
        return new(path, marker.LastWriteTimeUtc, files.ToArray(), folders.ToArray(), bytes);

        bool Add(string file)
        {
            if (files.Count >= 13 || IsLink(file) || Directory.Exists(file) ||
                !string.Equals(Path.GetExtension(file), ".log", StringComparison.Ordinal))
                return false;
            var size = new FileInfo(file).Length;
            if (size > 64 * 1024) return false;
            bytes += size;
            files.Add(file);
            return true;
        }
    }
}
