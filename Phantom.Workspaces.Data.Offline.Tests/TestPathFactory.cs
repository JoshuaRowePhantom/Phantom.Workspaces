using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Data.Offline.Tests;

internal static class TestPathFactory
{
    public static string CreateIsolatedDirectory(
        string name)
    {
        return CreateIsolatedTempDirectory(name).Path;
    }

    public static TempDirectory CreateIsolatedTempDirectory(
        string name)
    {
        return TempDirectory.ForTest(name, TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles);
    }
}
