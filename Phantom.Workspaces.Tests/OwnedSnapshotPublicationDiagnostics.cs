using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using Phantom.Workspaces.Data.Offline;

namespace Phantom.Workspaces.Tests;

internal sealed class OwnedSnapshotPublicationDiagnostics : IDisposable
{
    private readonly string root;
    private readonly OwnedSnapshotFileObservation fileObservation;
    private readonly Func<string, IEnumerable<string>> publicationFileUsers;
    private readonly Func<string, IEnumerable<string>> publicationOwners;
    private readonly object gate = new();
    private readonly AsyncLocal<AdmittedOperation?> operation = new();
    private readonly List<string> records = [];
    private readonly HashSet<Exception> observed = new(ReferenceEqualityComparer.Instance);
    private bool disposed;
    private int active;
    private Exception? lastFailure;
    [ThreadStatic] private static bool capturing;

    internal OwnedSnapshotPublicationDiagnostics(
        string root,
        Func<string, IEnumerable<string>>? publicationFileUsers = null,
        Func<string, IEnumerable<string>>? publicationOwners = null)
    {
        this.root = Path.GetFullPath(root);
        this.fileObservation = new OwnedSnapshotFileObservation(this.root);
        this.publicationFileUsers = publicationFileUsers ?? QueryFileUsers;
        this.publicationOwners = publicationOwners ?? QueryOwners;
        AppDomain.CurrentDomain.FirstChanceException += this.OnException;
    }

    internal IDisposable EnterOperation(string identifier)
    {
        var previous = this.operation.Value;
        this.operation.Value = new(identifier, null);
        return new OperationScope(() => this.operation.Value = previous);
    }

    internal IDisposable EnterDeletionOperation(string identifier, IEnumerable<string> knownFiles,
        string? testId = null, string? testDisplayName = null)
    {
        var files = knownFiles.Take(5).Select(Path.GetFullPath).ToArray();
        if (files.Length > 4 || files.Any(file =>
            !file.StartsWith(Path.TrimEndingDirectorySeparator(this.root) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Deletion diagnostics require bounded known owned paths.", nameof(knownFiles));
        var previous = this.operation.Value;
        this.operation.Value = new(identifier, files, testId, testDisplayName);
        return new OperationScope(() => this.operation.Value = previous);
    }

    internal string[] Records
    {
        get { lock (this.gate) return this.records.ToArray(); }
    }

    internal static void RetainMetadata(Exception originalFailure, Action retain)
    {
        try { retain(); }
        catch (Exception retentionFailure)
        {
            throw new AggregateException("Original failure and owned metadata retention failed.",
                originalFailure, retentionFailure);
        }
    }

    internal void RetainObservedMetadata(Action retain)
    {
        Exception? failure;
        lock (this.gate) failure = this.lastFailure;
        if (failure is null) retain();
        else RetainMetadata(failure, retain);
    }

    private void OnException(object? sender, FirstChanceExceptionEventArgs args)
    {
        if (capturing || this.operation.Value is not { } admitted
            || args.Exception is not (IOException or UnauthorizedAccessException))
            return;
        lock (this.gate)
        {
            if (this.disposed || this.observed.Count >= 4)
                return;
            this.active++;
        }
        capturing = true;
        try
        {
            if (admitted.KnownFiles is null
                ? !this.fileObservation.HasCurrentPublication
                : !new StackTrace().GetFrames().Any(frame =>
                    frame.GetMethod()?.DeclaringType == typeof(Directory)
                        && frame.GetMethod()?.Name == "Delete"
                        || frame.GetMethod()?.DeclaringType?.FullName == "System.IO.FileSystem"
                        && frame.GetMethod()?.Name.StartsWith("RemoveDirectory", StringComparison.Ordinal) == true
                        || frame.GetMethod()?.DeclaringType?.FullName == "Phantom.Workspaces.Testing.Storage.StorageGuard"
                        && frame.GetMethod()?.Name == "DeleteEntry"))
                return;
            lock (this.gate)
            {
                if (this.observed.Count >= 4 || !this.observed.Add(args.Exception))
                    return;
                this.lastFailure = args.Exception;
            }
            var prefix = $"{(admitted.KnownFiles is null ? "SNAPSHOT" : "DELETE")} {DateTimeOffset.UtcNow:O} request {admitted.Identifier}"
                + $" thread {Environment.CurrentManagedThreadId} hresult {args.Exception.HResult:X8}";
            if (admitted.KnownFiles is { } knownFiles)
            {
                this.Add(prefix + $" observation current-post-failure historical-owner unknown pid {Environment.ProcessId}"
                    + $" test-id {admitted.TestId ?? "unavailable"} test {admitted.TestDisplayName ?? "unavailable"}"
                    + $" fixture-root {this.root}");
                foreach (var file in knownFiles)
                {
                    this.Add(prefix + $" candidate {Path.GetRelativePath(this.root, file)} exists {File.Exists(file)}"
                        + $" exact-path {file}");
                    if (File.Exists(file)) this.DescribeDeletionFile(prefix, file);
                }
                return;
            }
            var publication = this.fileObservation.CapturePublication();
            this.Add(prefix + $" exact-operation-captured {publication.Length != 0}");
            foreach (var record in publication) this.Add(prefix + " " + record);
            if (args.Exception.HResult == unchecked((int)0x80070497))
            {
                foreach (var file in this.fileObservation.CapturePublicationFiles())
                {
                    var filePrefix = prefix + $" ownership-file {Path.GetRelativePath(this.root, file)}";
                    this.CapturePublicationOwners(filePrefix, file, "file-users", this.publicationFileUsers);
                    this.CapturePublicationOwners(filePrefix, file, "restart-manager", this.publicationOwners);
                }
            }
        }
        catch (Exception diagnosticError)
        {
            // Diagnostics must not replace the original operational exception.
            this.Add($"{(admitted.KnownFiles is null ? "SNAPSHOT" : "DELETE")} diagnostic-failed type {diagnosticError.GetType().Name}"
                + $" hresult {diagnosticError.HResult:X8}");
        }
        finally
        {
            capturing = false;
            lock (this.gate)
            {
                this.active--;
                Monitor.PulseAll(this.gate);
            }
        }
    }

    private void CapturePublicationOwners(
        string prefix,
        string path,
        string query,
        Func<string, IEnumerable<string>> inspect)
    {
        try
        {
            foreach (var record in inspect(path)) this.Add(prefix + " " + record);
        }
        catch (Exception error)
        {
            this.Add(prefix + $" ownership-query-failed api {query} type {error.GetType().Name} hresult {error.HResult:X8}");
        }
    }

    private void DescribeDeletionFile(string prefix, string path)
    {
        this.CapturePublicationOwners(prefix + $" query file-users observed-utc {DateTimeOffset.UtcNow:O}",
            path, "file-users", this.publicationFileUsers);
        this.CapturePublicationOwners(prefix + $" query attributes observed-utc {DateTimeOffset.UtcNow:O}",
            path, "attributes", file =>
                [$"file {Path.GetRelativePath(this.root, file)} attributes {File.GetAttributes(file)}"]);
        this.CapturePublicationOwners(prefix + $" query delete-access observed-utc {DateTimeOffset.UtcNow:O}",
            path, "delete-access", file => [$"delete-access-code {QueryDeleteAccess(file)}"]);
        this.CapturePublicationOwners(prefix + $" query restart-manager observed-utc {DateTimeOffset.UtcNow:O}",
            path, "restart-manager", this.publicationOwners);
    }

    private void Add(string record)
    {
        lock (this.gate) this.records.Add(record);
    }

    public void Dispose()
    {
        lock (this.gate)
        {
            if (this.disposed) return;
            this.disposed = true;
            AppDomain.CurrentDomain.FirstChanceException -= this.OnException;
            while (this.active > 0) Monitor.Wait(this.gate);
        }
        this.fileObservation.Dispose();
    }

    private static IEnumerable<string> QueryOwners(string path)
    {
        if (!OperatingSystem.IsWindows())
            return ["restart-manager unsupported"];
        uint session;
        var result = RmStartSession(out session, 0, new StringBuilder(33));
        if (result != 0)
            return [$"restart-manager start-code {result}"];
        var output = new List<string>();
        try
        {
            result = RmRegisterResources(session, 1, [path], 0, null, 0, null);
            output.Add($"restart-manager register-code {result}");
            if (result == 0)
            {
                uint needed = 0, count = 0, reasons = 0;
                result = RmGetList(session, out needed, ref count, null, ref reasons);
                output.Add($"restart-manager size-code {result} needed {needed}");
                if (result == 234 && needed is > 0 and <= 32)
                {
                    var owners = new ProcessInfo[needed];
                    count = needed;
                    result = RmGetList(session, out needed, ref count, owners, ref reasons);
                    output.Add($"restart-manager list-code {result} count {count} needed {needed}");
                    if (result == 0)
                        foreach (var owner in owners.Take((int)count))
                            output.Add($"restart-manager owner-pid {owner.Process.ProcessId}"
                                + $" start-low {owner.Process.StartTime.dwLowDateTime}"
                                + $" start-high {owner.Process.StartTime.dwHighDateTime}"
                                + $" app-type {owner.ApplicationType} status {owner.ApplicationStatus}");
                }
            }
        }
        finally
        {
            output.Add($"restart-manager end-code {RmEndSession(session)}");
        }
        return output;
    }

    private static int QueryDeleteAccess(string path) => OwnedSnapshotFileObservation.QueryDeleteAccess(path);

    private static IEnumerable<string> QueryFileUsers(string path)
    {
        if (!OperatingSystem.IsWindows()) return ["file-users unsupported"];
        const int capacity = 16;
        using var handle = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) return [$"file-users open-code {Marshal.GetLastWin32Error()}"];
        var buffer = new byte[IntPtr.Size * (capacity + 1)];
        var status = NtQueryInformationFile(handle, out var io, buffer, (uint)buffer.Length, 47);
        var records = new List<string>
        {
            $"file-users status {status:X8} capacity {capacity} observer-pid {Environment.ProcessId}",
        };
        if (status != 0) return records;
        var count = BitConverter.ToUInt32(buffer, 0);
        records.Add($"file-users count {count} bytes {io.Information.ToUInt64()}");
        if (count > capacity || io.Information.ToUInt64() < (ulong)IntPtr.Size * (count + 1))
            throw new InvalidDataException("The bounded owned-file process information was incomplete.");
        for (var index = 0; index < count; index++)
        {
            var offset = IntPtr.Size * (index + 1);
            var pid = IntPtr.Size == 8 ? BitConverter.ToUInt64(buffer, offset) : BitConverter.ToUInt32(buffer, offset);
            // The observation handle may contribute our PID; membership is not share-mode attribution.
            records.Add($"file-users pid {pid} observer-ambiguous {pid == (ulong)Environment.ProcessId}");
        }
        return records;
    }

    private sealed class OperationScope(Action exit) : IDisposable
    {
        public void Dispose() => exit();
    }

    private sealed record AdmittedOperation(
        string Identifier, string[]? KnownFiles, string? TestId = null, string? TestDisplayName = null);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UniqueProcess
    {
        public uint ProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME StartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        public UniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ApplicationName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceName;
        public uint ApplicationType;
        public uint ApplicationStatus;
        public uint TerminalSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint fileCount, string[] files,
        uint applicationCount, UniqueProcess[]? applications, uint serviceCount, string[]? services);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(uint session, out uint needed, ref uint count,
        [In, Out] ProcessInfo[]? processes, ref uint reasons);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationFile(SafeFileHandle file, out IoStatusBlock io,
        [Out] byte[] information, uint length, uint informationClass);
}
