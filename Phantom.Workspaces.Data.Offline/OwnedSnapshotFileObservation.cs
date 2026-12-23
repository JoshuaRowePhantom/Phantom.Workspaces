using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Phantom.Workspaces.Data.Offline;

// Explicit test-process admission only. No listener, file inspection or retained
// path/handle state exists on the ordinary production path.
internal sealed class OwnedSnapshotFileObservation : IDisposable
{
    private static readonly AsyncLocal<OwnedSnapshotFileObservation?> current = new();
    [ThreadStatic] private static Publication? currentPublication;
    private readonly OwnedSnapshotFileObservation? previous;
    private readonly string root;
    private readonly object gate = new();
    private readonly Queue<string> history = new();
    private readonly Dictionary<long, FileLifetime> active = new();
    private long nextIdentifier;
    private bool disposed;
    private bool activeLimitExceeded;

    internal OwnedSnapshotFileObservation(string root)
    {
        this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        this.previous = current.Value;
        current.Value = this;
    }

    private bool Admits(string path) => Path.GetFullPath(path).StartsWith(
        this.root + Path.DirectorySeparatorChar,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal bool HasCurrentPublication
    {
        get { lock (this.gate) return !this.disposed && currentPublication?.Owner == this; }
    }

    internal static Publication? BeginPublication(string destination, string staging, string kind)
    {
        var observation = current.Value;
        return observation is not null && observation.Admits(destination) && observation.Admits(staging)
            ? observation.CreatePublication(destination, staging, kind) : null;
    }

    private Publication? CreatePublication(string destination, string staging, string kind)
    {
        lock (this.gate)
        {
            return this.disposed ? null : new Publication(this, Path.GetFullPath(destination), Path.GetFullPath(staging),
                kind, ++this.nextIdentifier);
        }
    }

    internal static FileLifetime? BeginFile(string path, FileMode mode, FileAccess access, FileShare share,
        string role = "snapshot")
    {
        var observation = current.Value;
        if (observation is null || !observation.Admits(path)) return null;
        lock (observation.gate)
        {
            if (observation.disposed) return null;
            var lifetime = new FileLifetime(observation, Path.GetFullPath(path), mode, access, share, role, ++observation.nextIdentifier);
            if (observation.active.Count < 64)
                observation.active.Add(lifetime.Identifier, lifetime);
            else
                observation.activeLimitExceeded = true;
            observation.Record(lifetime.Describe("opening"));
            return lifetime;
        }
    }

    private void Record(string record)
    {
        lock (this.gate)
        {
            if (this.disposed) return;
            if (this.history.Count == 128) this.history.Dequeue();
            this.history.Enqueue(record);
        }
    }

    internal string[] CapturePublication()
    {
        lock (this.gate)
        {
            if (this.disposed || currentPublication is not { } publication || publication.Owner != this)
                return [];
            return [
                $"operation {publication.Identifier} kind {publication.Kind} stage {publication.Stage}",
                $"destination {Path.GetRelativePath(this.root, publication.Destination)} staging {Path.GetRelativePath(this.root, publication.Staging)}",
                $"destination-exists {File.Exists(publication.Destination)} staging-exists {File.Exists(publication.Staging)}",
                $"destination-identity {DescribeOwnedIdentity(publication.Destination)} staging-identity {DescribeOwnedIdentity(publication.Staging)}",
                $"managed-active {this.active.Count} active-limit-exceeded {this.activeLimitExceeded}; unobserved/native holders unknown",
                .. this.history.Select(record => "lifetime " + record),
                .. this.active.Values.Select(lifetime => "active " + lifetime.Describe("at-original-failure")),
            ];
        }
    }

    internal string[] CapturePublicationFiles()
    {
        lock (this.gate)
        {
            return !this.disposed && currentPublication is { } publication && publication.Owner == this
                ? [publication.Destination, publication.Staging] : [];
        }
    }

    public void Dispose()
    {
        lock (this.gate)
        {
            if (this.disposed) return;
            this.disposed = true;
            this.history.Clear();
            this.active.Clear();
        }
        current.Value = this.previous;
    }

    internal sealed class Publication : IDisposable
    {
        private readonly Publication? previous;
        internal OwnedSnapshotFileObservation Owner { get; }
        internal string Destination { get; }
        internal string Staging { get; }
        internal string Kind { get; }
        internal long Identifier { get; }
        internal string Stage { get; private set; } = "begin";

        internal Publication(OwnedSnapshotFileObservation owner, string destination, string staging, string kind, long identifier)
        {
            this.Owner = owner;
            this.Destination = destination;
            this.Staging = staging;
            this.Kind = kind;
            this.Identifier = identifier;
            this.previous = currentPublication;
            currentPublication = this;
        }

        internal void Enter(string stage)
        {
            this.Stage = stage;
            this.Owner.Record($"operation {this.Identifier} kind {this.Kind} stage {stage}");
        }

        public void Dispose() => currentPublication = this.previous;
    }

    internal sealed class FileLifetime : IDisposable
    {
        private readonly OwnedSnapshotFileObservation owner;
        private readonly string path;
        private readonly FileMode mode;
        private readonly FileAccess access;
        private readonly FileShare share;
        private readonly string role;
        private SafeFileHandle? handle;
        private string identity = "not-opened";
        internal long Identifier { get; }

        internal FileLifetime(OwnedSnapshotFileObservation owner, string path, FileMode mode, FileAccess access,
            FileShare share, string role, long identifier)
        {
            this.owner = owner;
            this.path = path;
            this.mode = mode;
            this.access = access;
            this.share = share;
            this.role = role;
            this.Identifier = identifier;
        }

        internal void Opened(SafeFileHandle handle)
        {
            lock (this.owner.gate)
            {
                this.handle = handle;
                this.identity = DescribeIdentity(handle);
                this.owner.Record(this.Describe("opened"));
            }
        }

        internal string Describe(string stage) =>
            $"handle {this.Identifier} role {this.role} file {Path.GetRelativePath(this.owner.root, this.path)}"
            + $" mode {this.mode} access {this.access} share {this.share} stage {stage}"
            + $" identity {this.identity} closed {this.handle?.IsClosed}";

        public void Dispose()
        {
            lock (this.owner.gate)
            {
                this.owner.Record(this.Describe("scope-retired"));
                this.owner.active.Remove(this.Identifier);
            }
        }
    }

    private static string DescribeIdentity(SafeFileHandle handle, bool includeAttributes = false)
    {
        if (!OperatingSystem.IsWindows()) return "not-windows";
        if (!GetFileInformationByHandle(handle, out var information))
            return $"query-error-{Marshal.GetLastPInvokeError()}";
        var identity = $"{information.VolumeSerialNumber:X8}:{information.FileIndexHigh:X8}{information.FileIndexLow:X8}";
        return includeAttributes
            ? $"{identity} attributes {information.FileAttributes:X8} ({(FileAttributes)information.FileAttributes})"
            : identity;
    }

    private static string DescribeOwnedIdentity(string path)
    {
        if (!OperatingSystem.IsWindows()) return "not-windows";
        // A single metadata-only observation after the original failure, before
        // staging cleanup. It grants all sharing and never becomes a source owner.
        using var handle = CreateFileW(NativePath(path), 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        return handle.IsInvalid ? $"open-error-{Marshal.GetLastPInvokeError()}"
            : $"{DescribeIdentity(handle, includeAttributes: true)} delete-access-code {QueryDeleteAccess(path)}";
    }

    internal static int QueryDeleteAccess(string path)
    {
        if (!OperatingSystem.IsWindows()) return -1;
        // Request DELETE permission without changing the file or its delete disposition.
        using var handle = CreateFileW(NativePath(path), 0x10000 | 0x80, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        return handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
    }

    private static string NativePath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
            : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint FileAttributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        internal uint VolumeSerialNumber;
        internal uint FileSizeHigh;
        internal uint FileSizeLow;
        internal uint NumberOfLinks;
        internal uint FileIndexHigh;
        internal uint FileIndexLow;
    }
}
