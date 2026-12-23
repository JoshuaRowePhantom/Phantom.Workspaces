using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Phantom.Workspaces.Testing.Storage;

public sealed class HoldCopilotWrapperPrerequisiteLease : Microsoft.Build.Utilities.Task
{
    [Microsoft.Build.Framework.Required]
    public string CacheRoot { get; set; } = "";
    [Microsoft.Build.Framework.Required]
    public string ProjectDirectory { get; set; } = "";

    private sealed class OwnershipLease : IDisposable
    {
        internal IDisposable? Scope;
        internal IDisposable? Guard;
        internal IDisposable? File;
        public void Dispose()
        {
            try { File?.Dispose(); }
            finally { try { Guard?.Dispose(); } finally { Scope?.Dispose(); } }
        }
    }

    public override bool Execute()
    {
        var project = Path.GetFullPath(ProjectDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetFullPath(CacheRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (!Path.IsPathFullyQualified(ProjectDirectory) || !comparer.Equals(project, ProjectDirectory) ||
            !Path.IsPathFullyQualified(CacheRoot) || !comparer.Equals(root, CacheRoot) ||
            !root.StartsWith(project + Path.DirectorySeparatorChar, comparison) ||
            !comparer.Equals(Path.GetFileName(root), "mxcw") ||
            comparer.Equals(Path.GetDirectoryName(root), project))
            throw new InvalidOperationException("Prepared Copilot cache root must be canonical and owned by Install.Tests.");

        var baseDirectory = Path.GetDirectoryName(root)!;
        var lockPath = Path.Combine(baseDirectory, "mxcw.lock");
        var defaultProject = Path.Combine(TestStorageBroker.FindCheckoutRoot(), "Phantom.Workspaces.Install.Tests");
        var engine = (Microsoft.Build.Framework.IBuildEngine4)BuildEngine;
        var key = "CopilotWrapperPrerequisiteLease:" +
            (OperatingSystem.IsWindows() ? lockPath.ToUpperInvariant() : lockPath);
        if (engine.GetRegisteredTaskObject(key, Microsoft.Build.Framework.RegisteredTaskObjectLifetime.Build) != null)
        {
            if (!comparer.Equals(project, defaultProject))
                TestStorageBroker.GetOwnedScope(project);
            TestStorageBroker.RequireNoReparseAncestors(lockPath);
            return true;
        }
        OwnershipLease? ownership = new OwnershipLease();
        try
        {
            StorageGuard? customGuard = null;
            if (!comparer.Equals(project, defaultProject))
            {
                var scope = TestStorageBroker.BorrowIssuedScope();
                ownership.Scope = scope;
                TestStorageBroker.GetOwnedScope(project);
                using var identity = StorageIdentity.Capture(scope.Path);
                var guard = identity.Lock();
                customGuard = guard;
                ownership.Guard = guard;
                TestStorageBroker.GetOwnedScope(project);
                guard.Walk(Path.GetRelativePath(scope.Path, baseDirectory), create: true);
            }
            else
            {
                TestStorageBroker.RequireNoReparseAncestors(baseDirectory);
                Directory.CreateDirectory(baseDirectory);
            }
            TestStorageBroker.RequireNoReparseAncestors(root);
            TestStorageBroker.RequireNoReparseAncestors(lockPath);
            // Hold authenticated handoff and physical ancestor guards for the build,
            // rather than releasing them after a separate preflight process.
            ownership.File = OperatingSystem.IsLinux() && customGuard != null
                ? OpenLinuxLease(customGuard, lockPath)
                : new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
            engine.RegisterTaskObject(key, ownership, Microsoft.Build.Framework.RegisteredTaskObjectLifetime.Build, false);
            ownership = null;
            return true;
        }
        finally { ownership?.Dispose(); }
    }

    private static FileStream OpenLinuxLease(StorageGuard guard, string lockPath)
    {
        // Anchor creation to the authenticated directory even if its pathname is
        // replaced. O_CREAT | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK, read-only, 0600.
        var descriptor = OpenAt(guard.Current.Descriptor, Path.GetFileName(lockPath),
            0x40 | 0x20000 | 0x80000 | 0x800, 384);
        if (descriptor < 0) StorageNode.ThrowNative(lockPath);
        var handle = new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true);
        try
        {
            if ((File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("The prepared cache lease must be a regular file.");
            // Match FileShare.Read's Unix advisory lock; a handle-based FileStream
            // does not acquire this itself. Closing the descriptor releases it.
            if (Flock(descriptor, 1 | 4) != 0) StorageNode.ThrowNative(lockPath);
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int directory, string path, int flags, uint mode);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(int descriptor, int operation);
}
