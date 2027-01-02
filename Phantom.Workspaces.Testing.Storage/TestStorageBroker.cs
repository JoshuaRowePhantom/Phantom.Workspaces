using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Phantom.Workspaces.Testing.Storage
{
    public enum TestStorageCleanupPolicy
    {
        Strict,
        NormalizeOwnedReadOnlyFiles,
    }

    public sealed class TestStorageBroker
    {
        public const int ContractVersion = 11;
        public const string DirectoryName = "Phantom.Workspaces.Tests";
        public const string BaseEnvironmentVariable = "PHANTOM_TEST_STORAGE_BASE";
        public const string CheckoutEnvironmentVariable = "PHANTOM_TEST_STORAGE_CHECKOUT";
        public const string BinaryEnvironmentVariable = "PHANTOM_TEST_STORAGE_BINARY";
        public const string ScopeEnvironmentVariable = "PHANTOM_TEST_STORAGE_SCOPE";
        public const string ScopeOwnerEnvironmentVariable = "PHANTOM_TEST_STORAGE_OWNER";
        public const string ScopeIdentityEnvironmentVariable = "PHANTOM_TEST_STORAGE_IDENTITY";
        private static readonly ConcurrentDictionary<string, TestStorageScope> Active =
            new ConcurrentDictionary<string, TestStorageScope>(PathComparer);
        private static readonly Lazy<TestStorageBroker> Default =
            new Lazy<TestStorageBroker>(() => ForCheckout(FindCheckoutRoot()));
        private readonly StorageIdentity baseIdentity;

        public static TestStorageBroker Shared { get { return Default.Value; } }
        public string BaseDirectory { get; private set; }
        public string CheckoutRoot { get; private set; }
        public string HostBinaryLocation { get; private set; }
        internal static StringComparison PathComparison
        {
            get { return OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal; }
        }
        internal static StringComparer PathComparer
        {
            get { return OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal; }
        }

        public TestStorageBroker(string checkoutRoot, string temporaryDirectory)
            : this(checkoutRoot, temporaryDirectory, false, ResolveHostBinaryLocation()) { }

        public TestStorageBroker(string checkoutRoot, string temporaryDirectory, string hostBinaryLocation)
            : this(checkoutRoot, temporaryDirectory, false, hostBinaryLocation) { }

        private TestStorageBroker(string checkoutRoot, string location, bool issuedBase, string hostBinaryLocation)
        {
            CheckoutRoot = Canonicalize(checkoutRoot);
            if (!File.Exists(Path.Combine(CheckoutRoot, "Phantom.Workspaces.slnx")))
                throw new ArgumentException("An actual product checkout is required.", nameof(checkoutRoot));
            var candidate = Canonicalize(location);
            HostBinaryLocation = Canonicalize(hostBinaryLocation);
            if (!File.Exists(HostBinaryLocation) || IsGenericHost(HostBinaryLocation))
                throw new ArgumentException("An actual test assembly or probe binary location is required.", nameof(hostBinaryLocation));
            var binaryKey = Digest(OperatingSystem.IsWindows() ? HostBinaryLocation.ToUpperInvariant() : HostBinaryLocation);
            var binarySegment = Convert.ToBase64String(binaryKey).Replace('+', '-').Replace('/', '_').Substring(0, 16);
            BaseDirectory = issuedBase ? candidate : Path.Combine(candidate, DirectoryName, binarySegment);
            if (issuedBase && (!PathComparer.Equals(Path.GetFileName(BaseDirectory), binarySegment) ||
                !PathComparer.Equals(Path.GetFileName(Path.GetDirectoryName(BaseDirectory)), DirectoryName)))
                throw new ArgumentException("Invalid issued broker base.", nameof(location));
            foreach (var forbidden in new[] { CheckoutRoot, Canonicalize(AppContext.BaseDirectory), FindCheckoutRoot() })
            {
                if (IsWithin(BaseDirectory, forbidden))
                    throw new ArgumentException("Test storage must be outside the checkout and build output.", nameof(location));
            }
            if (!issuedBase && HasIssuedScopeAncestor(candidate))
                throw new ArgumentException("An issued temporary directory requires the explicit broker handoff.", nameof(location));
            if (!issuedBase && !PathComparer.Equals(candidate, Canonicalize(Path.GetTempPath())))
                throw new ArgumentException("An arbitrary parent is not an OS temporary root.", nameof(location));
            if (issuedBase && !Directory.Exists(BaseDirectory))
                throw new ArgumentException("The handed-off broker base does not exist.", nameof(location));
            RequireNoReparseAncestors(BaseDirectory);
            Directory.CreateDirectory(BaseDirectory);
            RequireNoReparseAncestors(BaseDirectory);
            baseIdentity = StorageIdentity.Capture(BaseDirectory);
            using var ownership = baseIdentity.Lock();
            RequireDescriptor(Path.Combine(BaseDirectory, ".binary"), Convert.ToHexString(binaryKey));
        }

        public static TestStorageBroker ForCheckout(string checkoutRoot, string? hostBinaryLocation = null)
        {
            if (string.IsNullOrWhiteSpace(hostBinaryLocation)) hostBinaryLocation = null;
            var inherited = Environment.GetEnvironmentVariable(BaseEnvironmentVariable);
            if (!string.IsNullOrEmpty(inherited))
            {
                var inheritedCheckout = Environment.GetEnvironmentVariable(CheckoutEnvironmentVariable);
                if (string.IsNullOrEmpty(inheritedCheckout) ||
                    !PathComparer.Equals(Canonicalize(inheritedCheckout), Canonicalize(checkoutRoot)))
                    throw new InvalidOperationException("The child storage handoff does not identify this checkout.");
                var binary = Environment.GetEnvironmentVariable(BinaryEnvironmentVariable);
                if (string.IsNullOrEmpty(binary) || hostBinaryLocation != null &&
                    !PathComparer.Equals(Canonicalize(binary), Canonicalize(hostBinaryLocation)))
                    throw new InvalidOperationException("The child storage handoff does not identify its test binary.");
                return new TestStorageBroker(checkoutRoot, inherited, true, binary);
            }
            if (HasIssuedScopeAncestor(Canonicalize(Path.GetTempPath())))
                throw new ArgumentException("An issued temporary directory requires the explicit broker handoff.");
            return new TestStorageBroker(checkoutRoot, Path.GetTempPath(), false,
                hostBinaryLocation ?? ResolveHostBinaryLocation());
        }

        private static bool IsGenericHost(string location)
        {
            var name = Path.GetFileNameWithoutExtension(location);
            return name.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("powershell", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("testhost", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("vstest.", StringComparison.OrdinalIgnoreCase);
        }

        private static string ResolveHostBinaryLocation()
        {
            var entry = Assembly.GetEntryAssembly()?.Location;
            if (!string.IsNullOrEmpty(entry) && !IsGenericHost(entry)) return entry;
            var deps = (AppContext.GetData("APP_CONTEXT_DEPS_FILES") as string ?? "")
                .Split(new[] { ';', Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);
            var binaries = deps.Where(path => path.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase))
                .Select(path => path.Substring(0, path.Length - ".deps.json".Length) + ".dll")
                .Where(path => File.Exists(path) && !IsGenericHost(path) &&
                    PathComparer.Equals(Canonicalize(Path.GetDirectoryName(path)!), Canonicalize(AppContext.BaseDirectory)))
                .Distinct(PathComparer).ToArray();
            if (binaries.Length == 1) return binaries[0];
            var process = Environment.ProcessPath;
            if (string.IsNullOrEmpty(entry) && process != null && !IsGenericHost(process)) return process;
            throw new InvalidOperationException("A generic host requires an explicit test assembly or probe binary location.");
        }

        public static string FindCheckoutRoot()
        {
            foreach (var anchor in new[] { SourceFile(), AppContext.BaseDirectory, Environment.CurrentDirectory })
            {
                var directory = new DirectoryInfo(File.Exists(anchor) ? Path.GetDirectoryName(anchor)! : anchor);
                for (; directory != null; directory = directory.Parent)
                    if (File.Exists(Path.Combine(directory.FullName, "Phantom.Workspaces.slnx")))
                        return Canonicalize(directory.FullName);
            }
            throw new InvalidOperationException("Cannot locate the product checkout for test-storage validation.");
        }

        private static string SourceFile([CallerFilePath] string path = "") { return path; }

        private static bool HasIssuedScopeAncestor(string path)
        {
            for (var directory = new DirectoryInfo(path); directory != null; directory = directory.Parent)
                if (PathComparer.Equals(directory.Name, DirectoryName) ||
                    directory.Parent != null && PathComparer.Equals(directory.Parent.Name, "pwt") &&
                    directory.Name.Length == 26 && directory.Name.All(c => "abcdefghijklmnopqrstuvwxyz234567".Contains(char.ToLowerInvariant(c))))
                    return true;
            return false;
        }

        public TestStorageScope CreateScope(
            string owner,
            TestStorageCleanupPolicy cleanupPolicy = TestStorageCleanupPolicy.Strict,
            int maximumRootLength = int.MaxValue)
        {
            using var guard = baseIdentity.Lock();
            return CreateScopeAt(BaseDirectory, owner, cleanupPolicy, maximumRootLength, null, guard);
        }

        public void RunScenario(string owner, Action<TestStorageScope> body,
            TestStorageCleanupPolicy cleanupPolicy = TestStorageCleanupPolicy.Strict)
        {
            ArgumentNullException.ThrowIfNull(body);
            var scope = CreateScope(owner, cleanupPolicy);
            try { body(scope); scope.Complete(); }
            catch (Exception primaryFailure)
            {
                scope.DisposeWithFailure(primaryFailure);
                throw;
            }
            scope.Dispose();
        }

        public async Task RunScenarioAsync(string owner, Func<TestStorageScope, Task> body,
            TestStorageCleanupPolicy cleanupPolicy = TestStorageCleanupPolicy.Strict)
        {
            ArgumentNullException.ThrowIfNull(body);
            var scope = CreateScope(owner, cleanupPolicy);
            try { await body(scope).ConfigureAwait(false); scope.Complete(); }
            catch (Exception primaryFailure)
            {
                scope.DisposeWithFailure(primaryFailure);
                throw;
            }
            scope.Dispose();
        }

        internal TestStorageScope CreateScopeAt(string parent, string owner, TestStorageCleanupPolicy policy,
            int maximumRootLength, TestStorageScope? parentScope, StorageGuard guard, bool deferOutcomeToParent = false)
        {
            if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("An owner is required.", nameof(owner));
            if (!Enum.IsDefined(typeof(TestStorageCleanupPolicy), policy)) throw new ArgumentOutOfRangeException(nameof(policy));
            if (maximumRootLength <= 0) throw new ArgumentOutOfRangeException(nameof(maximumRootLength));
            RequireNoReparseAncestors(parent);
            var segment = ScenarioDirectoryName(owner);
            var path = Path.Combine(parent, segment);
            if (path.Length > maximumRootLength)
                throw new PathTooLongException("The external broker root exceeds the requested fixture path budget.");
            foreach (var active in Active.Values.Where(scope => IsWithin(scope.Path, path)))
                if (!active.RetirePreservedLifetime())
                    throw new IOException("Storage still has an owned live or unproved resource: " + path);
            using (var metadata = baseIdentity.Lock())
            {
                metadata.Walk(".names", create: true);
                var relative = Path.GetRelativePath(BaseDirectory, path);
                var key = Convert.ToHexString(Digest(OperatingSystem.IsWindows() ? relative.ToUpperInvariant() : relative));
                var descriptor = Convert.ToHexString(Digest(owner));
                var descriptorPath = Path.Combine(BaseDirectory, ".names", key);
                RequireDescriptor(descriptorPath, descriptor);
            }
            guard.DeleteChild(segment, policy, allowMissing: true);
            guard.CreateChild(System.IO.Path.GetFileName(path), exclusive: true);
            var scope = new TestStorageScope(this, path, owner, policy, parentScope, guard.Current,
                borrowed: deferOutcomeToParent);
            if (!Active.TryAdd(path, scope)) throw new InvalidOperationException("Duplicate storage ownership.");
            return scope;
        }

        public static string ScenarioDirectoryName(string scenario)
        {
            if (string.IsNullOrWhiteSpace(scenario)) throw new ArgumentException("A scenario name is required.", nameof(scenario));
            var reserved = new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5",
                "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
            if (scenario.Length <= 16 && scenario.All(c => c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' ||
                c >= '0' && c <= '9' || c == '-' || c == '_') &&
                !reserved.Contains(scenario, StringComparer.OrdinalIgnoreCase)) return scenario;
            return "s" + Convert.ToBase64String(Digest(scenario)).Replace('+', '-').Replace('/', '_').Substring(0, 15);
        }

        private static byte[] Digest(string value) { return SHA256.HashData(new UTF8Encoding(false, true).GetBytes(value)); }

        private static void RequireDescriptor(string path, string expected)
        {
            RequireNoReparseAncestors(path);
            if (File.Exists(path))
            {
                if (!string.Equals(File.ReadAllText(path), expected, StringComparison.Ordinal))
                    throw new IOException("A compact storage name collides with another binary or scenario: " + path);
                return;
            }
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(Encoding.UTF8.GetBytes(expected));
            stream.Flush(flushToDisk: true);
        }

        public static TestStorageScope CreateChildScope(string parentPath, string owner,
            TestStorageCleanupPolicy policy = TestStorageCleanupPolicy.Strict)
        {
            return OwnerOf(parentPath).CreateChildScopeAt(parentPath, owner, policy);
        }

        public static void DeleteOwnedDirectory(string path)
        {
            OwnerOf(path).DeleteDirectory(path);
        }

        public static TestStorageScope GetOwnedScope(string path)
        {
            var scope = OwnerOf(path);
            scope.ValidatePath(path);
            return scope;
        }

        public static TestStorageScope BorrowIssuedScope()
        {
            var broker = Shared;
            var path = Environment.GetEnvironmentVariable(ScopeEnvironmentVariable)
                ?? throw new InvalidOperationException("The child has no issued storage scope.");
            var owner = Environment.GetEnvironmentVariable(ScopeOwnerEnvironmentVariable)
                ?? throw new InvalidOperationException("The child has no issued storage owner.");
            var expectedIdentity = Environment.GetEnvironmentVariable(ScopeIdentityEnvironmentVariable)
                ?? throw new InvalidOperationException("The child has no issued storage identity.");
            path = NormalizePath(path);
            if (!IsWithin(path, broker.BaseDirectory) || PathComparer.Equals(path, broker.BaseDirectory))
                throw new InvalidOperationException("The child scope is outside its issued binary namespace.");
            RequireNoReparseAncestors(path);
            var relative = Path.GetRelativePath(broker.BaseDirectory, path);
            var key = Convert.ToHexString(Digest(OperatingSystem.IsWindows() ? relative.ToUpperInvariant() : relative));
            var descriptor = Path.Combine(broker.BaseDirectory, ".names", key);
            RequireNoReparseAncestors(descriptor);
            if (!File.Exists(descriptor) || File.ReadAllText(descriptor) != Convert.ToHexString(Digest(owner)))
                throw new InvalidOperationException("The child scope was not issued by this broker.");
            var scope = new TestStorageScope(broker, path, owner, TestStorageCleanupPolicy.Strict,
                null, null, borrowed: true);
            if (scope.IdentityFingerprint != expectedIdentity)
            {
                scope.Dispose();
                throw new IOException("The handed-off scope or an ancestor was replaced: " + path);
            }
            if (!Active.TryAdd(path, scope))
            {
                scope.Dispose();
                throw new InvalidOperationException("The issued child scope is already attached.");
            }
            return scope;
        }

        private static TestStorageScope OwnerOf(string path)
        {
            var full = NormalizePath(path);
            var owner = Active.Values.Where(scope => IsWithin(full, scope.Path))
                .OrderByDescending(scope => scope.Path.Length).FirstOrDefault();
            return owner ?? throw new InvalidOperationException("The path has no active broker-issued owner.");
        }

        internal static void Retire(TestStorageScope scope)
        {
            ((ICollection<KeyValuePair<string, TestStorageScope>>)Active)
                .Remove(new KeyValuePair<string, TestStorageScope>(scope.Path, scope));
        }
        internal static bool IsWithin(string path, string root)
        {
            var normalized = NormalizePath(root);
            var full = NormalizePath(path);
            var prefix = Path.EndsInDirectorySeparator(normalized) ? normalized : normalized + Path.DirectorySeparatorChar;
            return string.Equals(full, normalized, PathComparison) || full.StartsWith(prefix, PathComparison);
        }

        internal static string NormalizePath(string path)
        {
            var full = Path.GetFullPath(path);
            while (true)
            {
                var trimmed = Path.TrimEndingDirectorySeparator(full);
                if (trimmed.Length == full.Length) return full;
                full = trimmed;
            }
        }

        internal static void RequireNoReparseAncestors(string path)
        {
            for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                var info = new FileInfo(current);
                if ((info.Exists || Directory.Exists(current) || info.LinkTarget != null) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reparse substitution is not storage ownership: " + current);
            }

        }

        private static string Canonicalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                throw new ArgumentException("An absolute storage path is required.", nameof(path));
            var full = Path.GetFullPath(path);
            var current = Path.GetPathRoot(full)!;
            foreach (var part in full.Substring(current.Length).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.LinkTarget != null)
                    current = info.ResolveLinkTarget(true)?.FullName ?? throw new IOException("Unresolvable storage ancestor.");
            }
            return NormalizePath(current);
        }
    }

    internal sealed class StorageIdentity : IDisposable
            {
                private readonly List<StorageNode> ancestors = new List<StorageNode>();
                internal string Fingerprint => string.Join(";", ancestors.Select(node => node.Fingerprint));

                internal static StorageIdentity Capture(string path, StorageNode? issuedNode = null)
                {
                    var result = new StorageIdentity();
                    using var acquisition = new StorageGuard();
                    var complete = false;
                    try
                    {
                        var paths = new Stack<string>();
                        for (var current = path; current != null; current = System.IO.Path.GetDirectoryName(current))
                            paths.Push(current);
                        while (paths.Count != 0)
                        {
                            var current = paths.Pop();
                            var node = StorageNode.Open(current, acquisition.Last, locked: true);
                            acquisition.Add(node);
                            node.RequireDirectory();
                            var witness = StorageNode.Open(current, acquisition.Previous, locked: false);
                            result.ancestors.Add(witness);
                            node.RequireSame(witness);
                        }
                        if (issuedNode != null) issuedNode.RequireSame(acquisition.Current);
                        complete = true;
                        return result;
                    }
                    finally { if (!complete) result.Dispose(); }
                }

                internal StorageGuard Lock(bool deleteRoot = false)
                {
                    var result = new StorageGuard();
                    var complete = false;
                    try
                    {
                        foreach (var expected in ancestors)
                        {
                            var node = StorageNode.Open(expected.Path, result.Last, locked: true,
                                delete: deleteRoot && ReferenceEquals(expected, ancestors[ancestors.Count - 1]));
                            result.Add(node);
                            node.RequireDirectory();
                            expected.RequireSame(node);
                        }
                        complete = true;
                        return result;
                    }
                    finally { if (!complete) result.Dispose(); }
                }

                public void Dispose()
                {
                    for (var index = ancestors.Count - 1; index >= 0; index--) ancestors[index].Dispose();
                    ancestors.Clear();
                }
            }

            internal sealed class StorageGuard : IDisposable
            {
                private readonly List<StorageNode> nodes = new List<StorageNode>();
                internal StorageNode? Last { get { return nodes.Count == 0 ? null : Current; } }
                internal StorageNode? Previous { get { return nodes.Count < 2 ? null : nodes[nodes.Count - 2]; } }
                internal StorageNode Current { get { return nodes[nodes.Count - 1]; } }
                internal void Add(StorageNode node) { nodes.Add(node); }

                internal void Walk(string relative, bool create)
                {
                    if (relative == ".") return;
                    foreach (var component in relative.Split(System.IO.Path.DirectorySeparatorChar))
                    {
                        if (component.Length == 0 || component == "." || component == "..")
                            throw new ArgumentException("Only contained directory components are allowed.");
                        if (create) CreateChild(component, exclusive: false);
                        else
                        {
                            var node = StorageNode.Open(System.IO.Path.Combine(Current.Path, component), Current, locked: true);
                            Add(node);
                            node.RequireDirectory();
                        }
                    }
                }

                internal void CreateChild(string name, bool exclusive)
                {
                    var path = System.IO.Path.Combine(Current.Path, name);
                    if (OperatingSystem.IsWindows())
                    {
                        if (exclusive)
                        {
                            if (!StorageNode.CreateDirectoryW(path, IntPtr.Zero)) StorageNode.ThrowNative(path);
                        }
                        else Directory.CreateDirectory(path);
                    }
                    else if (StorageNode.mkdirat(Current.Descriptor, name, 448) != 0)
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (exclusive || error != 17) StorageNode.ThrowNative(path, error);
                    }
                    var node = StorageNode.Open(path, Current, locked: true);
                    Add(node);
                    node.RequireDirectory();
                }

                internal void DeleteCurrent(TestStorageCleanupPolicy policy)
                {
                    DeleteEntry(Current, Previous!, policy, Current.SupportsPosixUnlink());
                }

                internal void DeleteChild(string name, TestStorageCleanupPolicy policy, bool allowMissing = false,
                    bool directoryOnly = false)
                {
                    using var child = StorageNode.Open(System.IO.Path.Combine(Current.Path, name), Current,
                        locked: true, delete: true, allowMissing: allowMissing);
                    if (!child.Handle.IsInvalid)
                    {
                        if (directoryOnly && !child.IsDirectory && !child.IsLink)
                            throw new IOException("An owned directory was replaced by a file: " + child.Path);
                        DeleteEntry(child, Current, policy, Current.SupportsPosixUnlink());
                    }
                }

                private static void DeleteEntry(StorageNode entry, StorageNode parent, TestStorageCleanupPolicy policy,
                    bool posixUnlink)
                {
                    if (entry.IsDirectory && !entry.IsLink)
                    {
                        // Linux enumeration is anchored to the opened directory, not its mutable original pathname.
                        var enumerationPath = OperatingSystem.IsWindows() ? entry.Path : "/proc/self/fd/" + entry.Descriptor;
                        foreach (var path in Directory.EnumerateFileSystemEntries(enumerationPath))
                        {
                            using var child = StorageNode.Open(System.IO.Path.Combine(entry.Path, System.IO.Path.GetFileName(path)),
                                entry, locked: true, delete: true);
                            DeleteEntry(child, entry, policy, posixUnlink);
                        }
                    }
                    if (OperatingSystem.IsWindows())
                    {
                        if (!entry.IsDirectory && !entry.IsLink && entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                        {
                            if (policy == TestStorageCleanupPolicy.Strict)
                                throw new UnauthorizedAccessException("Owned file is read-only: " + entry.Path);
                            File.SetAttributes(entry.Path, entry.Attributes & ~FileAttributes.ReadOnly);
                        }
                        entry.DeleteWindows(posixUnlink);
                    }
                    else
                    {
                        // Refuse an observed replacement; never recursively traverse a newly substituted name.
                        using var current = StorageNode.Open(entry.Path, parent, locked: true);
                        entry.RequireSame(current);
                        if (StorageNode.unlinkat(parent.Descriptor, System.IO.Path.GetFileName(entry.Path),
                            entry.IsDirectory && !entry.IsLink ? 0x200 : 0) != 0)
                            StorageNode.ThrowNative(entry.Path);
                    }
                }

                public void Dispose()
                {
                    for (var index = nodes.Count - 1; index >= 0; index--) nodes[index].Dispose();
                    nodes.Clear();
                }
            }

            internal sealed class StorageNode : IDisposable
            {
                internal readonly SafeFileHandle Handle;
                internal readonly string Path;
                internal readonly FileAttributes Attributes;
                private readonly ulong volume;
                private readonly ulong identifierLow;
                private readonly ulong identifierHigh;
                internal string Fingerprint => volume.ToString("X16") + ":" +
                    identifierLow.ToString("X16") + ":" + identifierHigh.ToString("X16");
                internal int Descriptor { get { return Handle.DangerousGetHandle().ToInt32(); } }
                internal bool IsLink { get { return Attributes.HasFlag(FileAttributes.ReparsePoint); } }
                internal bool IsDirectory { get { return Attributes.HasFlag(FileAttributes.Directory); } }

                private StorageNode(string path, SafeFileHandle handle)
                {
                    Path = path;
                    Handle = handle;
                    var complete = false;
                    try
                    {
                        if (!handle.IsInvalid)
                        {
                            if (OperatingSystem.IsWindows())
                            {
                                if (!GetFileInformationByHandleEx(handle, 18, out var identity, 24)) ThrowNative(path);
                                if (!GetFileInformationByHandle(handle, out var information)) ThrowNative(path);
                                volume = identity.Volume;
                                identifierLow = identity.Low;
                                identifierHigh = identity.High;
                                Attributes = (FileAttributes)information.Attributes;
                            }
                            else
                            {
                                if (statx(Descriptor, "", 0x1000 | 0x100, 0x101, out var information) != 0) ThrowNative(path);
                                if ((information.Mask & 0x101) != 0x101)
                                    throw new PlatformNotSupportedException("Linux statx must provide directory inode identities.");
                                volume = ((ulong)information.DeviceMajor << 32) | information.DeviceMinor;
                                identifierLow = information.Inode;
                                Attributes = (information.Mode & 0xf000) == 0x4000 ? FileAttributes.Directory
                                    : (information.Mode & 0xf000) == 0xa000 ? FileAttributes.ReparsePoint : FileAttributes.Normal;
                            }
                        }
                        complete = true;
                    }
                    finally { if (!complete) handle.Dispose(); }
                }

                internal static StorageNode Open(string path, StorageNode? parent, bool locked,
                    bool delete = false, bool allowMissing = false)
                {
                    SafeFileHandle handle;
                    if (OperatingSystem.IsWindows())
                    {
                        var native = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
                            : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path.Substring(2) : @"\\?\" + path;
                        handle = CreateFileW(native, 0x80u | (delete ? 0x10000u : 0), locked ? 3u : 7u,
                            IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
                    }
                    else if (OperatingSystem.IsLinux())
                    {
                        // O_PATH | O_NOFOLLOW; identity and child operations stay anchored to this descriptor.
                        var descriptor = openat(parent == null ? -100 : parent.Descriptor,
                            parent == null ? path : System.IO.Path.GetFileName(path), 0x200000 | 0x20000 | 0x80000);
                        handle = new SafeFileHandle(new IntPtr(descriptor), ownsHandle: true);
                    }
                    else throw new PlatformNotSupportedException("Test storage identity supports Windows and Linux only.");
                    if (handle.IsInvalid)
                    {
                        var error = Marshal.GetLastPInvokeError();
                        handle.Dispose();
                        if (!allowMissing || error != 2 && !(OperatingSystem.IsWindows() && error == 3))
                            ThrowNative(path, error);
                    }
                    return new StorageNode(path, handle);
                }

                internal void RequireDirectory()
                {
                    if (!IsDirectory || IsLink)
                        throw new IOException("An issued directory or ancestor was replaced: " + Path);
                }

                internal void RequireSame(StorageNode actual)
                {
                    if (volume != actual.volume || identifierLow != actual.identifierLow || identifierHigh != actual.identifierHigh)
                        throw new IOException("Filesystem identity no longer matches issued ownership: " + Path);
                }

                internal bool SupportsPosixUnlink()
                {
                    if (!OperatingSystem.IsWindows()) return false;
                    const uint fileSupportsPosixUnlinkRename = 0x00000400;
                    if (!GetVolumeInformationByHandleW(Handle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero,
                        out var flags, IntPtr.Zero, 0))
                        ThrowNative(Path);
                    return (flags & fileSupportsPosixUnlinkRename) != 0;
                }

                internal void DeleteWindows(bool posixUnlink)
                {
                    if (posixUnlink)
                    {
                        // Drop the name when this handle closes, even if another handle shared delete access.
                        // Legacy disposition can otherwise strand a delete-pending child in its parent.
                        const uint fileDispositionInfoEx = 21;
                        const uint delete = 0x1, posixSemantics = 0x2, forceImageSectionCheck = 0x4;
                        uint flags = delete | posixSemantics | forceImageSectionCheck;
                        if (!SetFileInformationByHandle(Handle, fileDispositionInfoEx, ref flags, sizeof(uint)))
                            ThrowNative(Path);
                    }
                    else
                    {
                        const uint fileDispositionInfo = 4;
                        byte disposition = 1;
                        if (!SetFileInformationByHandle(Handle, fileDispositionInfo, ref disposition, sizeof(byte)))
                            ThrowNative(Path);
                    }
                }

                internal static void ThrowNative(string path, int? code = null)
                {
                    var error = code ?? Marshal.GetLastPInvokeError();
                    var message = new Win32Exception(error).Message + ": " + path;
                    if (OperatingSystem.IsWindows() ? error == 5 : error == 1 || error == 13)
                        throw new UnauthorizedAccessException(message);
                    throw new IOException(message, unchecked((int)0x80070000) | error);
                }

                public void Dispose() { Handle.Dispose(); }

                [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
                private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
                    IntPtr security, uint creation, uint flags, IntPtr template);
                [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
                [return: MarshalAs(UnmanagedType.Bool)]
                internal static extern bool CreateDirectoryW(string path, IntPtr security);
                [DllImport("kernel32.dll", SetLastError = true)]
                [return: MarshalAs(UnmanagedType.Bool)]
                private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, uint kind, out WindowsIdentity identity, uint size);
                [DllImport("kernel32.dll", SetLastError = true)]
                [return: MarshalAs(UnmanagedType.Bool)]
                private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WindowsInformation information);
                [DllImport("kernel32.dll", SetLastError = true)]
                [return: MarshalAs(UnmanagedType.Bool)]
                private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, IntPtr volumeName,
                    uint volumeNameSize, IntPtr serialNumber, IntPtr maximumComponentLength, out uint flags,
                    IntPtr fileSystemName, uint fileSystemNameSize);
                [DllImport("kernel32.dll", SetLastError = true)]
                [return: MarshalAs(UnmanagedType.Bool)]
                private static extern bool SetFileInformationByHandle(SafeFileHandle file, uint kind, ref byte information, uint size);
                [DllImport("kernel32.dll", SetLastError = true)]
                [return: MarshalAs(UnmanagedType.Bool)]
                private static extern bool SetFileInformationByHandle(SafeFileHandle file, uint kind, ref uint information, uint size);
                [DllImport("libc", SetLastError = true)]
                private static extern int openat(int parent, string path, int flags);
                [DllImport("libc", SetLastError = true)]
                private static extern int statx(int descriptor, string path, int flags, uint mask, out LinuxInformation information);
                [DllImport("libc", SetLastError = true)]
                internal static extern int mkdirat(int parent, string path, uint mode);
                [DllImport("libc", SetLastError = true)]
                internal static extern int unlinkat(int parent, string path, int flags);

                [StructLayout(LayoutKind.Sequential)]
                private struct WindowsIdentity
                {
                    internal ulong Volume;
                    internal ulong Low;
                    internal ulong High;
                }

                [StructLayout(LayoutKind.Sequential)]
                private struct WindowsInformation
                {
                    internal uint Attributes;
                    internal System.Runtime.InteropServices.ComTypes.FILETIME Creation;
                    internal System.Runtime.InteropServices.ComTypes.FILETIME Access;
                    internal System.Runtime.InteropServices.ComTypes.FILETIME Write;
                    internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
                }

                [StructLayout(LayoutKind.Explicit, Size = 256)]
                private struct LinuxInformation
                {
                    [FieldOffset(0)] internal uint Mask;
                    [FieldOffset(28)] internal ushort Mode;
                    [FieldOffset(32)] internal ulong Inode;
                    [FieldOffset(136)] internal uint DeviceMajor;
                    [FieldOffset(140)] internal uint DeviceMinor;
                }
            }

    public sealed class TestStorageScope : IDisposable, IAsyncDisposable
    {
        private readonly object gate = new object();
        private readonly TestStorageBroker broker;
        private readonly TestStorageScope? parent;
        private readonly StorageIdentity identity;
        private readonly List<TestStorageScope> children = new List<TestStorageScope>();
        private readonly List<Tuple<string, Task[]>> uses = new List<Tuple<string, Task[]>>();
        private bool disposed;
        private bool completed;
        private readonly bool borrowed;
        public string Path { get; private set; }
        public string Owner { get; private set; }
        public TestStorageCleanupPolicy CleanupPolicy { get; private set; }
        public string? RetentionReason { get; private set; }
        public bool IsComplete { get { lock (gate) { return completed; } } }

        internal TestStorageScope(TestStorageBroker broker, string path, string owner,
            TestStorageCleanupPolicy policy, TestStorageScope? parent, StorageNode? issuedNode,
            bool borrowed = false)
        {
            this.broker = broker;
            Path = path;
            Owner = owner;
            CleanupPolicy = policy;
            this.parent = parent;
            this.borrowed = borrowed || parent?.borrowed == true;
            identity = StorageIdentity.Capture(path, issuedNode);
        }

        internal string IdentityFingerprint => identity.Fingerprint;

        internal void ValidatePath(string path)
        {
            lock (gate)
            {
                RequireActive();
                using var ownership = identity.Lock();
                if (!TestStorageBroker.IsWithin(path, Path))
                    throw new ArgumentException("The path is outside its issued owner.");
                TestStorageBroker.RequireNoReparseAncestors(path);
            }
        }

        public string GetPath(string relativePath)
        {
            lock (gate)
            {
                RequireActive();
                using var ownership = identity.Lock();
                if (string.IsNullOrWhiteSpace(relativePath) || System.IO.Path.IsPathRooted(relativePath) ||
                    relativePath.Split(new[] { '/', '\\' }).Any(part => part == ".." || part == "."))
                    throw new ArgumentException("A contained relative child path is required.", nameof(relativePath));
                var result = System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, relativePath));
                if (!TestStorageBroker.IsWithin(result, Path)) throw new ArgumentException("Child path escapes its owner.");
                TestStorageBroker.RequireNoReparseAncestors(result);
                return result;
            }
        }

        public string ReservePath(string relativePath)
        {
            var result = GetPath(relativePath);
            if (Directory.Exists(result) || File.Exists(result)) throw new IOException("The reserved path must be absent.");
            return result;
        }

        public string CreateDirectory(string relativePath)
        {
            lock (gate)
            {
                using var ownership = identity.Lock();
                var result = GetPath(relativePath);
                ownership.Walk(System.IO.Path.GetRelativePath(Path, result), create: true);
                return result;
            }
        }

        public TestStorageScope CreateChildScope(string owner,
            TestStorageCleanupPolicy policy = TestStorageCleanupPolicy.Strict)
        {
            return CreateChildScopeAt(Path, owner, policy);
        }

        public TestStorageScope CreateChildScopeForParentOutcome(string owner,
            TestStorageCleanupPolicy policy = TestStorageCleanupPolicy.Strict)
        {
            return CreateChildScopeAt(Path, owner, policy, deferOutcomeToParent: true);
        }

        internal TestStorageScope CreateChildScopeAt(string parentPath, string owner, TestStorageCleanupPolicy policy,
            bool deferOutcomeToParent = false)
        {
            lock (gate)
            {
                RequireActive();
                using var ownership = identity.Lock();
                if (!TestStorageBroker.IsWithin(parentPath, Path) || !Directory.Exists(parentPath))
                    throw new ArgumentException("A child scope needs an existing owned parent.");
                TestStorageBroker.RequireNoReparseAncestors(parentPath);
                ownership.Walk(System.IO.Path.GetRelativePath(Path, parentPath), create: false);
                var childPath = System.IO.Path.Combine(parentPath, TestStorageBroker.ScenarioDirectoryName(owner));
                if (deferOutcomeToParent && (Directory.Exists(childPath) || File.Exists(childPath)))
                    throw new InvalidOperationException(
                        "A live parent already has stage '" + owner + "'; give each stage a distinct stable role.");
                var child = broker.CreateScopeAt(parentPath, owner, policy, int.MaxValue, this, ownership,
                    deferOutcomeToParent);
                children.Add(child);
                return child;
            }
        }

        public IDisposable AcquireUse(string description)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            RegisterProcessLifetime(description, completion.Task, Task.CompletedTask, Task.CompletedTask);
            return new UseLease(completion);
        }

        public void RegisterProcessLifetime(string description, Task exited, Task stdoutDrained, Task stderrDrained)
        {
            if (string.IsNullOrWhiteSpace(description)) throw new ArgumentException("A lifetime description is required.");
            ArgumentNullException.ThrowIfNull(exited);
            ArgumentNullException.ThrowIfNull(stdoutDrained);
            ArgumentNullException.ThrowIfNull(stderrDrained);
            lock (gate)
            {
                RequireActive();
                uses.Add(Tuple.Create(description, new[] { exited, stdoutDrained, stderrDrained }));
            }
        }

        public void ConfigureChildProcess(ProcessStartInfo startInfo)
        {
            ArgumentNullException.ThrowIfNull(startInfo);
            lock (gate)
            {
                RequireActive();
                startInfo.WorkingDirectory = CreateDirectory("work");
                foreach (var variable in new[] { "TEMP", "TMP", "TMPDIR" })
                    startInfo.Environment[variable] = CreateDirectory("tmp");
                foreach (var variable in new[] { "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA",
                    "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "DOTNET_CLI_HOME" })
                    startInfo.Environment[variable] = CreateDirectory(variable.ToLowerInvariant());
                // NuGet's default DOTNET_CLI_HOME suffix can exceed Windows package-copy path limits.
                startInfo.Environment["NUGET_PACKAGES"] = CreateDirectory("nuget");
                startInfo.Environment[TestStorageBroker.BaseEnvironmentVariable] = broker.BaseDirectory;
                startInfo.Environment[TestStorageBroker.CheckoutEnvironmentVariable] = broker.CheckoutRoot;
                startInfo.Environment[TestStorageBroker.BinaryEnvironmentVariable] = broker.HostBinaryLocation;
                startInfo.Environment[TestStorageBroker.ScopeEnvironmentVariable] = Path;
                startInfo.Environment[TestStorageBroker.ScopeOwnerEnvironmentVariable] = Owner;
                startInfo.Environment[TestStorageBroker.ScopeIdentityEnvironmentVariable] = identity.Fingerprint;
                startInfo.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
                startInfo.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
                startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
                startInfo.Environment["DOTNET_NOLOGO"] = "1";
            }
        }

        public void Retain(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("A retention reason is required.");
            lock (gate) { RequireActive(); RetentionReason = reason; }
        }

        public void Complete()
        {
            lock (gate) { RequireActive(); completed = true; }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                RequireRetiredUses();
                if (borrowed)
                {
                    // The parent test, not a successful child exit, owns the outcome boundary.
                    using var ownership = identity.Lock();
                    FinishLifetime();
                    return;
                }
                var cleanupStarted = false;
                var deleted = false;
                try
                {
                    using var ownership = identity.Lock(deleteRoot: completed && RetentionReason == null);
                    if (completed && RetentionReason == null)
                    {
                        cleanupStarted = true;
                        ownership.DeleteCurrent(CleanupPolicy);
                        deleted = true;
                    }
                    else RetentionReason ??= "Scenario did not complete successfully; preserved at " + Path;
                }
                finally
                {
                    if (cleanupStarted && !deleted)
                    {
                        RetentionReason = "Successful scenario cleanup failed; preserved at " + Path;
                        FinishLifetime();
                    }
                }
                if (RetentionReason != null) Console.Error.WriteLine(RetentionReason + " [" + Path + "]");
                FinishLifetime();
            }
        }

        private void FinishLifetime()
        {
            identity.Dispose();
            disposed = true;
            TestStorageBroker.Retire(this);
            if (parent != null) lock (parent.gate)
            {
                parent.children.Remove(this);
                if (!borrowed && RetentionReason != null) parent.RetentionReason ??= "Child scenario preserved at " + Path;
            }
        }

        public ValueTask DisposeAsync() { Dispose(); return default; }

        internal bool RetirePreservedLifetime()
        {
            lock (gate)
            {
                if (!disposed || uses.Any(use => use.Item2.Any(task => !task.IsCompletedSuccessfully))) return false;
                TestStorageBroker.Retire(this);
                return true;
            }
        }

        public void DisposeWithFailure(Exception primaryFailure)
        {
            ArgumentNullException.ThrowIfNull(primaryFailure);
            primaryFailure.Data["TestStorage.PreservedPath"] = Path;
            try { Retain("Failed scenario preserved at " + Path); Dispose(); }
            catch (Exception cleanupFailure) { throw new AggregateException(primaryFailure, cleanupFailure); }
            ExceptionDispatchInfo.Capture(primaryFailure).Throw();
        }

        internal void DeleteDirectory(string path)
        {
            var full = TestStorageBroker.NormalizePath(path);
            lock (gate)
            {
                RequireActive();
                if (TestStorageBroker.PathComparer.Equals(full, Path))
                {
                    // A legacy cleanup request is not evidence that the body succeeded.
                    if (completed) Dispose();
                    return;
                }
                RequireRetiredUses();
                if (!TestStorageBroker.IsWithin(full, Path)) throw new ArgumentException("Foreign deletion is forbidden.");
                using var ownership = identity.Lock();
                ownership.Walk(System.IO.Path.GetRelativePath(Path, System.IO.Path.GetDirectoryName(full)!), create: false);
                ownership.DeleteChild(System.IO.Path.GetFileName(full), CleanupPolicy, allowMissing: true, directoryOnly: true);
            }
        }

        private void RequireActive()
        {
            if (disposed) throw new ObjectDisposedException(nameof(TestStorageScope));
            using var ownership = identity.Lock();
        }

        private void RequireRetiredUses()
        {
            if (children.Count != 0) throw new InvalidOperationException("Owned child storage is still active.");
            var active = uses.FirstOrDefault(use => use.Item2.Any(task => !task.IsCompletedSuccessfully));
            if (active != null)
            {
                var failed = active.Item2.FirstOrDefault(task => task.IsFaulted || task.IsCanceled);
                throw new InvalidOperationException("Storage user has not proved exit and drain: " + active.Item1,
                    failed == null ? null : failed.IsFaulted ? failed.Exception : new TaskCanceledException(failed));
            }
        }

        private sealed class UseLease : IDisposable
        {
            private readonly TaskCompletionSource<bool> completion;
            public UseLease(TaskCompletionSource<bool> completion) { this.completion = completion; }
            public void Dispose() { completion.TrySetResult(true); }
        }
    }
}
