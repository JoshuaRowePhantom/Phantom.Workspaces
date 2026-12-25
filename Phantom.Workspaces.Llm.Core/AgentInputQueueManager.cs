using System.Collections.Immutable;

namespace Phantom.Workspaces.Llm;

public sealed class AgentInputQueueManager
{
    public enum QueueStateChangeKind
    {
        ItemAdded,
        ItemRemoved,
        ConfigurationChanged,
    }

    public sealed record QueuePublishedEventArgs
    {
        public required AgentInputQueue Queue { get; init; }

        public required AgentInputItem Item { get; init; }
    }

    public sealed record QueueStateChangedEventArgs
    {
        public required AgentInputQueue Queue { get; init; }

        public required QueueStateChangeKind ChangeKind { get; init; }
    }

    public sealed record QueueRegistrationChangedEventArgs
    {
        public required AgentInputQueue Queue { get; init; }
    }

    private readonly object syncLock = new();
    private readonly List<AgentInputQueue> inputQueues;
    private readonly Dictionary<AgentInputQueue, EventHandler> queueConfigurationHandlers = [];
    private readonly Dictionary<string, string> queueNames = new(StringComparer.Ordinal);
    private long aggregateRevision;
    private int mutationDepth;
    private bool sealedForViewerClose;
    private bool dequeuedWork;
    private bool runtimeHandoff;
    private bool runtimeHandoffCommitted;
    internal event Action<bool>? RuntimeHandoffResolved;
    internal bool IsRuntimeHandoffCommitted
    {
        get { lock (this.syncLock) return this.runtimeHandoffCommitted; }
    }
    internal bool IsRuntimeHandoff
    {
        get { lock (this.syncLock) return this.runtimeHandoff; }
    }

    public AgentRuntimeQueueCheckpoint BeginRuntimeHandoff(IAgentInputQueues queues)
    {
        lock (this.syncLock)
        {
            if (queues is not LocalAgentInputQueuesAdapter adapter || !adapter.IsOwnedBy(this))
                throw new InvalidOperationException("The queues belong to a different runtime.");
            var checkpoint = new AgentRuntimeQueueCheckpoint
            {
                InputQueues = System.Text.Json.JsonSerializer.Deserialize<AgentInputQueuesSnapshot>(
                    System.Text.Json.JsonSerializer.Serialize(
                        queues.Snapshot, Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions),
                    Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions),
                HasInterruptedWork = this.dequeuedWork,
            };
            this.runtimeHandoff = true;
            return checkpoint;
        }
    }

    public void ResumeAfterRuntimeHandoff()
    {
        lock (this.syncLock)
        {
            if (this.runtimeHandoffCommitted)
                throw new InvalidOperationException("A committed runtime handoff cannot be rolled back.");
            this.runtimeHandoff = false;
        }
        this.RuntimeHandoffResolved?.Invoke(false);
        this.QueueStateChanged?.Invoke(this, new QueueStateChangedEventArgs
        {
            Queue = this.ImmediateQueue,
            ChangeKind = QueueStateChangeKind.ConfigurationChanged,
        });
    }

    internal void CommitRuntimeHandoff()
    {
        lock (this.syncLock)
        {
            if (!this.runtimeHandoff)
                throw new InvalidOperationException("The runtime has no queue handoff to commit.");
            this.runtimeHandoffCommitted = true;
        }
        this.RuntimeHandoffResolved?.Invoke(true);
    }

    private void ThrowIfRuntimeHandoff()
    {
        if (this.runtimeHandoff)
            throw new InvalidOperationException("The agent runtime is handing off its queues.");
    }

    private void MutateQueue(Action mutation) => this.Mutate(() =>
    {
        this.ThrowIfRuntimeHandoff();
        mutation();
    });
    internal bool HasDequeuedWork
    {
        get { lock (this.syncLock) return this.dequeuedWork; }
    }

    internal bool TrySealIdle(Func<bool> hasOtherActivity)
    {
        lock (this.syncLock)
        {
            if (this.dequeuedWork || this.inputQueues.Any(queue => queue.Items.Count != 0)
                || hasOtherActivity())
                return false;
            this.sealedForViewerClose = true;
            return true;
        }
    }

    internal void CompleteDequeuedWork()
    {
        lock (this.syncLock)
            this.dequeuedWork = false;
    }

    internal object SyncRoot => this.syncLock;
    internal void ThrowIfViewerClosed()
    {
        lock (this.syncLock)
            ObjectDisposedException.ThrowIf(this.sealedForViewerClose, this);
    }
    internal event EventHandler? MutationCompleted;

    public event EventHandler<QueuePublishedEventArgs>? QueuePublished;
    public event EventHandler<QueueStateChangedEventArgs>? QueueStateChanged;
    public event EventHandler<QueueRegistrationChangedEventArgs>? QueueRegistered;
    public event EventHandler<QueueRegistrationChangedEventArgs>? QueueUnregistered;

    public AgentInputQueueManager(AgentRuntimeQueueCheckpoint? checkpoint = null)
    {
        if (checkpoint is not null)
            AgentInputQueueSnapshotValidator.Validate(checkpoint.InputQueues);
        var restoredImmediate = checkpoint?.InputQueues.Queues.Single(queue => queue.IsImmediate);
        this.ImmediateQueue = new AgentInputQueue(
            new AgentInputQueue.Parameters
            {
                QueueId = restoredImmediate?.QueueId,
                Priority = restoredImmediate?.Priority ?? int.MaxValue,
                Immediacy = restoredImmediate?.Immediacy ?? AgentInputQueueImmediacy.Immediate,
                CoalescingKey = restoredImmediate?.CoalescingKey,
                Name = "Immediate Queue",
            });
        this.inputQueues = [this.ImmediateQueue];
        this.queueConfigurationHandlers[this.ImmediateQueue] = this.OnQueueConfigurationChanged;
        this.ImmediateQueue.ConfigurationChanged += this.OnQueueConfigurationChanged;
        this.ImmediateQueue.ConfigureMutation = this.MutateQueue;
        this.queueNames[this.ImmediateQueue.QueueId] = restoredImmediate?.Name ?? "Immediate Queue";
        if (checkpoint is not null)
        {
            this.ImmediateQueue.Restore(restoredImmediate!.Value);
            foreach (var snapshot in checkpoint.InputQueues.Queues.Where(queue => !queue.IsImmediate))
            {
                var queue = new AgentInputQueue(new AgentInputQueue.Parameters
                {
                    QueueId = snapshot.QueueId,
                    Priority = snapshot.Priority,
                    Immediacy = snapshot.Immediacy,
                    CoalescingKey = snapshot.CoalescingKey,
                });
                queue.Restore(snapshot);
                this.inputQueues.Add(queue);
                queue.ConfigureMutation = this.MutateQueue;
                queue.ConfigurationChanged += this.OnQueueConfigurationChanged;
                this.queueConfigurationHandlers[queue] = this.OnQueueConfigurationChanged;
                this.queueNames[queue.QueueId] = snapshot.Name;
                if (snapshot.IsDefault)
                    this.RestoredDefaultQueue = queue;
            }
            this.aggregateRevision = checkpoint.InputQueues.Revision;
            this.runtimeHandoff = true;
        }
    }

    public AgentInputQueue ImmediateQueue { get; }
    internal AgentInputQueue? RestoredDefaultQueue { get; }

    /// <summary>
    /// Monotonically increasing aggregate revision (issue #1485). Bumped once per applied
    /// mutation across all owned queues so cross-queue commands share a deterministic
    /// conflict rule.
    /// </summary>
    public long AggregateRevision => Volatile.Read(ref this.aggregateRevision);

    /// <summary>Bumps the aggregate revision and returns the new value.</summary>
    internal long BumpAggregateRevision() => Interlocked.Increment(ref this.aggregateRevision);

    // One owner gate covers contents, revision accounting and adapter snapshot capture.
    // Observers of the aggregate run only after the outermost mutation releases it.
    internal T Mutate<T>(Func<T> mutation)
    {
        var completed = false;
        try
        {
            lock (this.syncLock)
            {
                this.mutationDepth++;
                try
                {
                    return mutation();
                }
                finally
                {
                    completed = --this.mutationDepth == 0;
                }
            }
        }
        finally
        {
            if (completed)
            {
                this.MutationCompleted?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    internal void Mutate(Action mutation) => this.Mutate(() =>
    {
        mutation();
        return true;
    });

    /// <summary>
    /// #1485: notifies subscribers that a legacy edit/remove path applied a mutation to
    /// <paramref name="queue"/>. Bumps the aggregate revision and raises
    /// <see cref="QueueStateChanged"/>. Callers on the legacy <see cref="AgentChatQueueManager"/>
    /// edit/remove paths invoke this so the common queue aggregate stays in lock-step with the
    /// legacy surface.
    /// </summary>
    public void NotifyLegacyMutationApplied(AgentInputQueue queue, QueueStateChangeKind kind)
    {
        ArgumentNullException.ThrowIfNull(queue);
        this.Mutate(() =>
        {
            this.ThrowIfRuntimeHandoff();
            Interlocked.Increment(ref this.aggregateRevision);
            this.NotifyQueueStateChanged(queue, kind);
        });
    }

    internal void NotifyQueueStateChanged(AgentInputQueue queue, QueueStateChangeKind kind)
    {
        ArgumentNullException.ThrowIfNull(queue);
        this.QueueStateChanged?.Invoke(
            this,
            new QueueStateChangedEventArgs
            {
                Queue = queue,
                ChangeKind = kind,
            });
    }

    /// <summary>Records an owner-assigned display name for the given queue id.</summary>
    internal void SetQueueName(string queueId, string name)
    {
        lock (this.syncLock)
        {
            this.queueNames[queueId] = name;
        }
    }

    /// <summary>Returns the associated display name for the given queue id, or an empty string.</summary>
    internal string GetQueueName(string queueId)
    {
        lock (this.syncLock)
        {
            return this.queueNames.TryGetValue(queueId, out var name) ? name : string.Empty;
        }
    }

    public IReadOnlyList<AgentInputQueue> InputQueue
    {
        get
        {
            lock (this.syncLock)
            {
                return this.inputQueues.ToArray();
            }
        }
    }

    public IReadOnlyList<AgentInputItem> Enqueue(
        AgentInputQueue queue,
        IEnumerable<AgentInputItem> items)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(items);

        return this.Mutate(() =>
        {
            this.ThrowIfRuntimeHandoff();
            ObjectDisposedException.ThrowIf(this.sealedForViewerClose, this);
            this.RegisterInputQueue(queue);
            var beforeCount = queue.Items.Count;
            var result = queue.Enqueue(items);
            if (result.Count > beforeCount)
            {
                Interlocked.Increment(ref this.aggregateRevision);
                this.NotifyQueueStateChanged(queue, QueueStateChangeKind.ItemAdded);
            }

            return result;
        });
    }

    public void RegisterInputQueue(
        AgentInputQueue queue)
        => this.RegisterInputQueue(queue, advanceRevision: true);

    // Only silent construction of an untouched manager is bootstrap state. A default
    // queue added to an already observed/mutated manager is still a real mutation.
    internal void RegisterInitialInputQueue(AgentInputQueue queue)
        => this.Mutate(() => this.RegisterInputQueue(queue, advanceRevision:
            this.aggregateRevision != 0 || this.inputQueues.Count != 1 || this.QueueRegistered is not null));

    private void RegisterInputQueue(AgentInputQueue queue, bool advanceRevision)
    {
        ArgumentNullException.ThrowIfNull(queue);

        this.Mutate(() =>
        {
            this.ThrowIfRuntimeHandoff();
            if (!this.inputQueues.Contains(queue))
            {
                this.inputQueues.Add(queue);
                queue.ConfigureMutation = this.MutateQueue;
                this.queueConfigurationHandlers[queue] = this.OnQueueConfigurationChanged;
                queue.ConfigurationChanged += this.OnQueueConfigurationChanged;
                if (advanceRevision)
                {
                    this.BumpAggregateRevision();
                }
                this.QueueRegistered?.Invoke(
                    this,
                    new QueueRegistrationChangedEventArgs
                    {
                        Queue = queue,
                    });
            }
        });
    }

    public bool UnregisterInputQueue(
        AgentInputQueue queue)
    {
        ArgumentNullException.ThrowIfNull(queue);

        return this.Mutate(() =>
        {
            this.ThrowIfRuntimeHandoff();
            if (ReferenceEquals(queue, this.ImmediateQueue))
            {
                return false;
            }

            var removed = this.inputQueues.Remove(queue);
            if (removed && this.queueConfigurationHandlers.Remove(queue, out var handler))
            {
                queue.ConfigurationChanged -= handler;
                queue.ConfigureMutation = null;
            }

            if (removed)
            {
                this.BumpAggregateRevision();
                this.QueueUnregistered?.Invoke(
                    this,
                    new QueueRegistrationChangedEventArgs
                    {
                        Queue = queue,
                    });
            }

            return removed;
        });
    }

    public bool TryDequeueNextImmediate(out AgentInputItem item)
        => this.TryDequeueNext(includeQueued: false, out item);

    public bool TryDequeueNextImmediateOrQueued(out AgentInputItem item)
        => this.TryDequeueNext(includeQueued: true, out item);

    internal bool TryBeginImmediateDelivery(out AgentInputQueue queue, out AgentInputItem item,
        Func<bool>? tryAcquireFirstSend = null, Func<AgentInputItem, bool>? ownsSending = null)
    {
        var result = this.Mutate(() =>
        {
            var selected = this.runtimeHandoff || this.HasUnresolvedSend(ownsSending) ? null : this.inputQueues
                .Where(candidate => candidate.Immediacy == AgentInputQueueImmediacy.Immediate
                    && FindPendingInput(candidate.Items) >= 0)
                .OrderByDescending(candidate => candidate.Priority).FirstOrDefault();
            if (selected is null)
                return (Queue: (AgentInputQueue)null!, Item: (AgentInputItem)null!);
            var pending = selected.Items.First(input => input.DeliveryState == AgentInputDeliveryState.Pending);
            // A denied permit is not an admission: publish no queue transition.
            if (tryAcquireFirstSend?.Invoke() == false)
                return (Queue: (AgentInputQueue)null!, Item: (AgentInputItem)null!);
            var sending = pending with { DeliveryState = AgentInputDeliveryState.Sending };
            var expected = selected.Items;
            if (!selected.TryUpdate(ref expected, pending, sending))
                throw new InvalidOperationException("Immediate admission changed under its owner gate.");
            this.BumpAggregateRevision();
            try
            {
                this.NotifyQueueStateChanged(selected, QueueStateChangeKind.ConfigurationChanged);
            }
            catch (Exception)
            {
                // No dispatch owner exists until admission returns. Keep this exact unsent
                // input terminal and dismissible, then propagate the publication failure.
                expected = selected.Items;
                if (!selected.TryUpdate(ref expected, sending,
                    sending with { DeliveryState = AgentInputDeliveryState.Failed }))
                    throw new InvalidOperationException("Immediate admission publication lost its unsent input.");
                this.BumpAggregateRevision();
                throw;
            }
            return (Queue: selected, Item: sending);
        });
        queue = result.Queue;
        item = result.Item;
        return queue is not null;
    }

    internal void SetImmediateDeliveryState(AgentInputQueue queue, AgentInputItem item,
        AgentInputDeliveryState state, bool consumed = false)
        => this.Mutate(() =>
        {
            var expected = queue.Items;
            var current = expected.FirstOrDefault(input => input.ItemId == item.ItemId);
            // A surfaced terminal failure may have been explicitly dismissed by the user.
            if (current is null && !consumed) return;
            if (current is null || !(consumed
                ? queue.TryRemove(ref expected, current)
                : queue.TryUpdate(ref expected, current, current with { DeliveryState = state })))
                throw new InvalidOperationException("Immediate delivery lost its admitted input.");
            this.BumpAggregateRevision();
            this.NotifyQueueStateChanged(queue, consumed
                ? QueueStateChangeKind.ItemRemoved : QueueStateChangeKind.ConfigurationChanged);
            if (consumed)
                this.QueuePublished?.Invoke(this, new QueuePublishedEventArgs { Queue = queue, Item = item });
        });

    private bool TryDequeueNext(bool includeQueued, out AgentInputItem item)
    {
        var result = this.Mutate(() =>
        {
            if (this.runtimeHandoff || this.HasUnresolvedSend())
                return (Applied: false, Item: (AgentInputItem)null!);
            var selectedQueue = this.inputQueues
                .Where(queue => FindPendingInput(queue.Items) >= 0)
                .Where(queue => queue.Immediacy == AgentInputQueueImmediacy.Immediate
                    || (includeQueued && queue.Immediacy == AgentInputQueueImmediacy.Queue))
                .OrderByDescending(queue => queue.Priority)
                .FirstOrDefault();

            if (selectedQueue is null || !this.TryDequeueFirst(selectedQueue, out var dequeued))
            {
                return (Applied: false, Item: (AgentInputItem)null!);
            }

            this.dequeuedWork = true;
            this.QueuePublished?.Invoke(
                this,
                new QueuePublishedEventArgs
                {
                    Queue = selectedQueue,
                    Item = dequeued,
                });

            return (Applied: true, Item: dequeued);
        });
        item = result.Item;
        return result.Applied;
    }

    private bool TryDequeueFirst(AgentInputQueue queue, out AgentInputItem item)
    {
        while (true)
        {
            var expected = queue.Items;
            if (expected.Count == 0)
            {
                item = default!;
                return false;
            }

            var index = FindPendingInput(expected);
            if (index < 0)
            {
                item = default!;
                return false;
            }
            item = expected[index];
            if (queue.TryRemoveAt(ref expected, index))
            {
                Interlocked.Increment(ref this.aggregateRevision);
                this.QueueStateChanged?.Invoke(
                    this,
                    new QueueStateChangedEventArgs
                    {
                        Queue = queue,
                        ChangeKind = QueueStateChangeKind.ItemRemoved,
                    });
                return true;
            }
        }
    }

    // An in-flight send in any queue may return to Pending. The turn that owns
    // it can still steer concurrently, but a successor must wait for the outcome.
    private bool HasUnresolvedSend(Func<AgentInputItem, bool>? ownsSending = null)
        => this.inputQueues.Any(queue => queue.Items.Any(item =>
            item.DeliveryState == AgentInputDeliveryState.Sending && ownsSending?.Invoke(item) != true));

    private static int FindPendingInput(ImmutableList<AgentInputItem> items)
    {
        var index = 0;
        foreach (var item in items)
        {
            if (item.DeliveryState == AgentInputDeliveryState.Pending)
                return index;
            index++;
        }
        return -1;
    }

    private void OnQueueConfigurationChanged(object? sender, EventArgs e)
    {
        if (sender is not AgentInputQueue queue)
        {
            return;
        }

        this.Mutate(() =>
        {
            Interlocked.Increment(ref this.aggregateRevision);
            this.NotifyQueueStateChanged(queue, QueueStateChangeKind.ConfigurationChanged);
        });
    }
}
