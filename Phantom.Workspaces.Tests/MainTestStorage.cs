using Phantom.Workspaces.Testing;

namespace Phantom.Workspaces.Tests;

internal static class MainTestStorage
{
    // Keep the subject absent until the operation under test creates it.
    internal static string Path(string role, params string[] children)
        => System.IO.Path.Combine([TempDirectory.ForTest(role).Path, "subject", .. children]);

    internal static string File(string role, string name)
        => System.IO.Path.Combine(TempDirectory.ForTest(role).Path, name);

    internal static string GitPath(string role, params string[] children)
        => System.IO.Path.Combine([TempDirectory.ForTest(role,
            Phantom.Workspaces.Testing.Storage.TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles).Path,
            "subject", .. children]);

    internal static void RequestCleanup(string fixturePath) => TempDirectory.RequestCleanup(fixturePath);
}
