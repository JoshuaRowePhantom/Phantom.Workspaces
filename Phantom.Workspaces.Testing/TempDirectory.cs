using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Testing;

public sealed class TempDirectory : IDisposable
{
    private readonly TestStorageScope scope;
    public string Path => this.scope.Path;

    public TempDirectory(string prefix = "pw-test-",
        TestStorageCleanupPolicy cleanupPolicy = TestStorageCleanupPolicy.Strict,
        [CallerMemberName] string scenario = "")
        : this(CreateOwnedScope(() =>
            TestStorageBroker.Shared.CreateScope(prefix == "pw-test-" ? scenario : prefix, cleanupPolicy))) { }

    private TempDirectory(TestStorageScope scope, bool registerOutcome = true)
    {
        this.scope = scope;
        if (registerOutcome) TestStorageTestLifetime.Register(scope);
    }

    public static TempDirectory ForGit(string prefix = "pw-git-", [CallerMemberName] string scenario = "")
        => new(prefix == "pw-git-" ? scenario : prefix, TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles);

    public static TempDirectory CreateInside(string parentDirectory, string prefix = "pw-test-",
        TestStorageCleanupPolicy cleanupPolicy = TestStorageCleanupPolicy.Strict)
        => new(CreateOwnedScope(() => TestStorageBroker.CreateChildScope(parentDirectory, prefix, cleanupPolicy)));

    public static TempDirectory ForTest(string role,
        TestStorageCleanupPolicy cleanupPolicy = TestStorageCleanupPolicy.Strict)
        => new(TestStorageTestLifetime.CreateRole(role, cleanupPolicy));

    private static TestStorageScope CreateOwnedScope(Func<TestStorageScope> create)
    {
        TestStorageTestLifetime.RequireTest();
        return create();
    }

    public static void Run(string scenario, Action<TempDirectory> body,
        TestStorageCleanupPolicy policy = TestStorageCleanupPolicy.Strict)
    {
        ArgumentNullException.ThrowIfNull(body);
        TestStorageBroker.Shared.RunScenario(scenario, scope => body(new(scope, registerOutcome: false)), policy);
    }

    public static Task RunAsync(string scenario, Func<TempDirectory, Task> body,
        TestStorageCleanupPolicy policy = TestStorageCleanupPolicy.Strict)
    {
        ArgumentNullException.ThrowIfNull(body);
        return TestStorageBroker.Shared.RunScenarioAsync(scenario,
            scope => body(new(scope, registerOutcome: false)), policy);
    }

    public void Complete() => this.scope.Complete();

    public void Dispose() => TestStorageTestLifetime.Release(this.scope);

    public static void ForceDelete(string path) => TestStorageBroker.DeleteOwnedDirectory(path);

    public static void RequestCleanup(string fixturePath) => TestStorageTestLifetime.RequestCleanup(fixturePath);
}
