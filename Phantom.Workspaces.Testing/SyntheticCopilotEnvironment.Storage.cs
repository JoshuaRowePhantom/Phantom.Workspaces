using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Testing;

public sealed partial class SyntheticCopilotEnvironment
{
    private static readonly Lazy<TestStorageScope> IssuedParent = new(TestStorageBroker.BorrowIssuedScope);
    private static int childClient;

    public static SyntheticCopilotEnvironment Create()
    {
        var scope = TestStorageTestLifetime.CurrentTest() is not null
            ? TestStorageBroker.GetOwnedScope(TempDirectory.ForTest("copilot-client").Path)
            : IssuedParent.Value.CreateChildScope("client-" + Interlocked.Increment(ref childClient));
        return FromScope(scope, scope.Path);
    }

    public static SyntheticCopilotEnvironment CreateInside(string ownedParent, string name)
    {
        var scope = TestStorageBroker.GetOwnedScope(ownedParent);
        var path = scope.CreateDirectory(System.IO.Path.GetRelativePath(scope.Path,
            System.IO.Path.Combine(ownedParent, name)));
        return FromScope(scope, path);
    }

    private static SyntheticCopilotEnvironment FromScope(TestStorageScope scope, string path)
    {
        var startInfo = new ProcessStartInfo();
        scope.ConfigureChildProcess(startInfo);
        return new SyntheticCopilotEnvironment(path,
            startInfo.Environment.Where(entry => entry.Value is not null)
                .ToDictionary(entry => entry.Key, entry => entry.Value!));
    }

    public IDisposable AcquireUse(string description)
        => TestStorageBroker.GetOwnedScope(this.RootDirectory).AcquireUse(description);
}
