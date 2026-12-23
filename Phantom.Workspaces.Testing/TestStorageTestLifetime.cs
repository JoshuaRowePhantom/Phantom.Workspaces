using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.IO;
using System.Threading;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Testing;

public static class TestStorageTestLifetime
{
    private static readonly AsyncLocal<object?> Current = new();
    private static readonly ConcurrentDictionary<object, TestStorageState> Tests = new();
    private static Func<object?>? frameworkTest;
    public static Func<string?>? CurrentScenario { get; set; }
    public static Func<object?> CurrentTest
    {
        get => ResolveTest;
        set => frameworkTest = value;
    }

    private static object? ResolveTest() => frameworkTest?.Invoke() ?? Current.Value;

    internal static object RequireTest() => CurrentTest() ??
        throw new InvalidOperationException("Temporary test storage needs an individual test outcome or an explicit RunScenario boundary.");

    public static void Starting(object test, string? scenario = null)
    {
        Current.Value = test;
        if (scenario is not null) Tests.GetOrAdd(test, _ => new()).Scenario = scenario;
    }

    internal static TestStorageScope CreateRole(string role, TestStorageCleanupPolicy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        var test = RequireTest();
        var state = Tests.GetOrAdd(test, _ => new());
        lock (state)
        {
            state.Scenario ??= CurrentScenario?.Invoke() ??
                throw new InvalidOperationException("The test framework must supply the actual test-case scenario.");
            if (state.Root is null)
            {
                state.Root = TestStorageBroker.Shared.CreateScope(state.Scenario, policy);
                state.Registrations.Add(new(state.Root, state.Root.Dispose));
            }
            if (policy == TestStorageCleanupPolicy.NormalizeOwnedReadOnlyFiles &&
                state.Root.CleanupPolicy != policy)
                throw new InvalidOperationException("Create the Git storage role before strict roles so scenario pre-clean uses the explicit Git policy.");
            var ordinal = state.RoleCounts.GetValueOrDefault(role);
            string owner;
            do
            {
                ordinal = checked(ordinal + 1);
                owner = ordinal == 1 ? role : role + "-" + ordinal.ToString(CultureInfo.InvariantCulture);
            }
            while (!state.RoleSegments.Add(TestStorageBroker.ScenarioDirectoryName(owner)));
            state.RoleCounts[role] = ordinal;
            return state.Root.CreateChildScope(owner, policy);
        }
    }

    public static void Register(TestStorageScope scope, Action? dispose = null)
    {
        var test = RequireTest();
        var state = Tests.GetOrAdd(test, _ => new());
        lock (state) state.Registrations.Add(new(scope, dispose ?? scope.Dispose));
    }

    public static void Release(TestStorageScope scope)
    {
        var test = CurrentTest();
        if (test is not null && Tests.TryGetValue(test, out var state))
        {
            lock (state)
            {
                var registration = state.Registrations.SingleOrDefault(item => ReferenceEquals(item.Scope, scope));
                if (registration is not null)
                {
                    if (!scope.IsComplete) return;
                    state.Registrations.Remove(registration);
                    registration.Dispose();
                    return;
                }
            }
        }
        scope.Dispose();
    }

    internal static void RequestCleanup(string fixturePath)
    {
        var test = RequireTest();
        var path = Path.GetFullPath(fixturePath);
        if (Tests.TryGetValue(test, out var state))
        {
            lock (state)
            {
                var owner = state.Registrations
                    .OrderByDescending(item => item.Scope.Path.Length)
                    .FirstOrDefault(item =>
                    {
                        var relative = Path.GetRelativePath(item.Scope.Path, path);
                        return !Path.IsPathRooted(relative) && relative != ".." &&
                            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
                    });
                if (owner is not null)
                {
                    TestStorageBroker.DeleteOwnedDirectory(owner.Scope.Path);
                    return;
                }
            }
        }
        throw new InvalidOperationException("Fixture cleanup requires storage owned by the current test: " + path);
    }

    public static (string Output, Exception? Failure) Finished(object test, bool succeeded)
    {
        if (ReferenceEquals(Current.Value, test)) Current.Value = null;
        if (!Tests.TryRemove(test, out var state)) return (string.Empty, null);
        var output = new List<string>();
        var failures = new List<Exception>();
        foreach (var registration in state.Registrations.AsEnumerable().Reverse())
        {
            var scope = registration.Scope;
            try
            {
                if (succeeded) scope.Complete();
                else scope.Retain("Failed test preserved at " + scope.Path);
                registration.Dispose();
            }
            catch (Exception failure) { failures.Add(failure); }
            if (scope.RetentionReason is not null || failures.Count != 0)
                output.Add("Test storage preserved for inspection: " + scope.Path);
        }
        return (string.Join(Environment.NewLine, output),
            failures.Count == 0 ? null : failures.Count == 1 ? failures[0] : new AggregateException(failures));
    }

    private sealed record Registration(TestStorageScope Scope, Action Dispose);

    private sealed class TestStorageState
    {
        public string? Scenario { get; set; }
        public TestStorageScope? Root { get; set; }
        public List<Registration> Registrations { get; } = [];
        public Dictionary<string, int> RoleCounts { get; } = new(StringComparer.Ordinal);
        public HashSet<string> RoleSegments { get; } = new(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }
}
