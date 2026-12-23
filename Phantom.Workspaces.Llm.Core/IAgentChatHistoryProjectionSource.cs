namespace Phantom.Workspaces.Llm;

/// <summary>Owner-affine history publication can await presentation capacity without blocking its owner.</summary>
public interface IAgentChatHistoryProjectionSource
{
    IDisposable RegisterProjectionCapacity(Func<Task> capacity);
    Task WaitForProjectionCapacityAsync();
}

public sealed class AgentChatHistoryProjectionCapacity : IAgentChatHistoryProjectionSource
{
    private readonly object gate = new();
    private readonly List<Func<Task>> observers = [];

    public IDisposable RegisterProjectionCapacity(Func<Task> capacity)
    {
        ArgumentNullException.ThrowIfNull(capacity);
        lock (this.gate) this.observers.Add(capacity);
        return new Subscription(this, capacity);
    }

    public Task WaitForProjectionCapacityAsync() => this.WaitForProjectionCapacityAsync(null);

    internal Task WaitForProjectionCapacityAsync(Func<Task>? excludedObserver)
    {
        Func<Task>[] snapshot;
        lock (this.gate) snapshot = this.observers.ToArray();
        return Task.WhenAll(snapshot.Where(observer => !ReferenceEquals(observer, excludedObserver))
            .Select(observer => observer()));
    }

    private sealed class Subscription(AgentChatHistoryProjectionCapacity owner, Func<Task> capacity) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            lock (owner.gate)
            {
                if (this.disposed) return;
                this.disposed = true;
                owner.observers.Remove(capacity);
            }
        }
    }
}
