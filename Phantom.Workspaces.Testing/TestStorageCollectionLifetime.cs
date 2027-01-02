using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Testing;

public sealed class TestStorageCollectionLifetime : IDisposable
{
    private static readonly ConcurrentDictionary<string, CollectionState> Collections = new();
    private IDisposable? resources;

    private TestStorageCollectionLifetime(TestStorageScope storage)
    {
        this.Storage = storage;
        this.resources = storage.AcquireUse("shared fixture resources");
    }

    public TestStorageScope Storage { get; }

    public static void Starting(string id, string name)
    {
        if (!Collections.TryAdd(id, new(name)))
            throw new InvalidOperationException("The test collection is already active: " + name);
    }

    public static TestStorageCollectionLifetime Create(string collectionName, string scenario,
        TestStorageCleanupPolicy policy = TestStorageCleanupPolicy.Strict)
    {
        var state = Collections.Values.SingleOrDefault(value => value.Name == collectionName) ??
            throw new InvalidOperationException("Shared fixture storage requires an active actual-outcome collection: " + collectionName);
        lock (state)
        {
            var scope = TestStorageBroker.Shared.CreateScope(scenario, policy);
            state.Scopes.Add(scope);
            return new(scope);
        }
    }

    public static string RecordOutcome(string id, bool succeeded)
    {
        if (!Collections.TryGetValue(id, out var state)) return string.Empty;
        lock (state)
        {
            state.Results++;
            state.Succeeded &= succeeded;
            return succeeded ? string.Empty : PreservedPaths(state);
        }
    }

    public static (string Output, Exception? Failure) Finished(string id, bool succeeded, string? outcomeDetails = null)
    {
        if (!Collections.TryRemove(id, out var state)) return (string.Empty, null);
        lock (state)
        {
            var failures = new List<Exception>();
            foreach (var scope in state.Scopes.AsEnumerable().Reverse())
            {
                try
                {
                    if (succeeded && state.Succeeded && state.Results != 0) scope.Complete();
                    else scope.Retain($"Collection preserved (results={state.Results}, membersSucceeded={state.Succeeded}, " +
                        $"finalSucceeded={succeeded}, {outcomeDetails}) at " + scope.Path);
                    scope.Dispose();
                }
                catch (Exception failure)
                {
                    if (scope.RetentionReason is null)
                        scope.Retain("Shared fixture cleanup failed; preserved at " + scope.Path);
                    failures.Add(failure);
                }
            }
            return (failures.Count != 0 || !succeeded || !state.Succeeded || state.Results == 0
                    ? PreservedPaths(state) : string.Empty,
                failures.Count == 0 ? null : failures.Count == 1 ? failures[0] : new AggregateException(failures));
        }
    }

    // Fixture disposal retires resources; only the framework's final collection outcome authorizes deletion.
    public void Dispose() => Interlocked.Exchange(ref this.resources, null)?.Dispose();

    private static string PreservedPaths(CollectionState state) => string.Join(Environment.NewLine,
        state.Scopes.Select(scope => "Shared test storage preserved for inspection: " + scope.Path));

    private sealed class CollectionState(string name)
    {
        public string Name { get; } = name;
        public bool Succeeded { get; set; } = true;
        public int Results { get; set; }
        public List<TestStorageScope> Scopes { get; } = [];
    }
}
