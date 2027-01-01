namespace Phantom.Workspaces.Llm;

/// <summary>
/// Keeps the synchronous notifications of one owner update in one captured projection envelope.
/// The scope must not cross an await; it owns no live collection or background task.
/// </summary>
internal static class AgentChatProjectionBatch
{
    [ThreadStatic]
    private static Batch? current;

    internal static IDisposable Begin()
    {
        if (current is not null) return Nested.Instance;
        return current = new Batch();
    }

    internal static bool TryCapture<T>(object observer, T value, Action<IReadOnlyList<T>> commit,
        Action? begin = null, Func<T, T, (bool Merged, T Value)>? coalesce = null,
        Func<T, long>? measure = null, long maximumBufferedCost = long.MaxValue,
        Func<T, bool>? deferCostFlush = null, int maximumBufferedValues = int.MaxValue,
        Func<T, bool>? countsTowardValueLimit = null)
    {
        if (current is not { } batch) return false;
        if (!batch.buffers.TryGetValue(observer, out var buffer))
        {
            begin?.Invoke();
            buffer = new Buffer<T>(commit, coalesce, measure, maximumBufferedCost, deferCostFlush,
                maximumBufferedValues, countsTowardValueLimit);
            batch.buffers.Add(observer, buffer);
        }
        ((Buffer<T>)buffer).Add(value);
        return true;
    }

    private interface IBuffer
    {
        void Commit();
    }

    private sealed class Buffer<T>(Action<IReadOnlyList<T>> commit,
        Func<T, T, (bool Merged, T Value)>? coalesce, Func<T, long>? measure, long maximumBufferedCost,
        Func<T, bool>? deferCostFlush, int maximumBufferedValues, Func<T, bool>? countsTowardValueLimit) : IBuffer
    {
        private readonly List<T> values = [];
        private long cost;
        private int countedValues;

        internal void Add(T value)
        {
            if (this.values.Count > 0 && coalesce is not null)
            {
                var previousCost = measure?.Invoke(this.values[^1]) ?? 0;
                var previousCounted = countsTowardValueLimit?.Invoke(this.values[^1]) != false;
                var merged = coalesce(this.values[^1], value);
                if (merged.Merged)
                {
                    this.values[^1] = merged.Value;
                    this.cost += (measure?.Invoke(merged.Value) ?? 0) - previousCost;
                    this.countedValues += (countsTowardValueLimit?.Invoke(merged.Value) != false ? 1 : 0) -
                        (previousCounted ? 1 : 0);
                    return;
                }
            }
            if (this.countedValues >= maximumBufferedValues ||
                this.cost >= maximumBufferedCost && deferCostFlush?.Invoke(value) != true)
            {
                var prefix = this.values.ToArray();
                this.values.Clear();
                this.cost = 0;
                this.countedValues = 0;
                commit(prefix);
            }
            this.values.Add(value);
            this.cost += measure?.Invoke(value) ?? 0;
            if (countsTowardValueLimit?.Invoke(value) != false) this.countedValues++;
        }

        public void Commit() => commit(this.values);
    }

    private sealed class Batch : IDisposable
    {
        internal readonly Dictionary<object, IBuffer> buffers = new(ReferenceEqualityComparer.Instance);
        public void Dispose()
        {
            if (!ReferenceEquals(current, this)) return;
            current = null;
            try
            {
                List<Exception>? failures = null;
                foreach (var buffer in this.buffers.Values)
                {
                    try { buffer.Commit(); }
                    catch (Exception error) { (failures ??= []).Add(error); }
                }
                if (failures is { Count: 1 })
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures[0]);
                if (failures is not null) throw new AggregateException(failures);
            }
            finally { this.buffers.Clear(); }
        }
    }

    private sealed class Nested : IDisposable
    {
        internal static readonly Nested Instance = new();
        public void Dispose() { }
    }
}
