using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm;

/// <summary>
/// Local owner-side implementation of <see cref="IAgentInputQueues"/> (issue #1485).
/// Sits over the existing <see cref="AgentInputQueueManager"/>/<see cref="AgentChatQueueManager"/>
/// domain types and exposes an immutable snapshot/command surface consumed by both the local UI
/// and the remote proxy. Commands are owner-authoritative: successful mutations bump the aggregate
/// revision and refresh the atomically-replaced snapshot before <see cref="IAgentInputQueues.Changed"/>
/// is raised.
/// </summary>
internal sealed class LocalAgentInputQueuesAdapter : IAgentInputQueues, IDisposable
{
    private const string ImmediateQueueDisplayName = "Immediate Queue";
    private const string DefaultQueueDisplayName = "Default Queue";

    private readonly object stateLock;
    private readonly AgentInputQueueManager manager;
    private readonly AgentInputQueue defaultQueue;
    private readonly TaskScheduler foregroundScheduler;
    private readonly List<LocalAgentInputQueue> queues = new();
    private readonly Dictionary<string, LocalAgentInputQueue> queuesById = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, (string Payload, AgentInputQueueCommandResult Result)> commandLog = new();
    private readonly HashSet<string> consumedItemIds = new(StringComparer.Ordinal);
    private AgentInputQueuesSnapshot snapshot;
    private int nextUserPriority = 10;
    private bool disposed;
    private bool commandInProgress;
    private bool notificationScheduled;
    private long lastNotifiedRevision;

    public event EventHandler? Changed;

    internal bool IsOwnedBy(AgentInputQueueManager owner) => ReferenceEquals(this.manager, owner);

    public LocalAgentInputQueuesAdapter(
        AgentInputQueueManager manager,
        AgentInputQueue defaultQueue,
        TaskScheduler? foregroundScheduler = null)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(defaultQueue);
        this.manager = manager;
        this.stateLock = manager.SyncRoot;
        this.defaultQueue = defaultQueue;
        this.foregroundScheduler = foregroundScheduler ?? TaskScheduler.Current;

        var immediateName = manager.GetQueueName(manager.ImmediateQueue.QueueId);
        if (string.IsNullOrWhiteSpace(immediateName))
            immediateName = ImmediateQueueDisplayName;
        var defaultName = manager.GetQueueName(defaultQueue.QueueId);
        if (string.IsNullOrWhiteSpace(defaultName))
            defaultName = DefaultQueueDisplayName;
        manager.SetQueueName(manager.ImmediateQueue.QueueId, immediateName);
        manager.SetQueueName(defaultQueue.QueueId, defaultName);

        var immediate = new LocalAgentInputQueue(this, manager.ImmediateQueue, immediateName, isDefault: false, isImmediate: true);
        var def = new LocalAgentInputQueue(this, defaultQueue, defaultName, isDefault: true, isImmediate: false);
        this.queues.Add(immediate);
        this.queues.Add(def);
        this.queuesById[immediate.QueueId] = immediate;
        this.queuesById[def.QueueId] = def;
        this.ImmediateQueue = immediate;
        this.DefaultQueue = def;

        // Track additional queues that the underlying manager already knows about (e.g. user queues
        // created directly on the AgentChatQueueManager).
        foreach (var raw in manager.InputQueue)
        {
            if (this.queuesById.ContainsKey(raw.QueueId))
            {
                continue;
            }

            var displayName = manager.GetQueueName(raw.QueueId);
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = $"Queue {raw.QueueId[..Math.Min(6, raw.QueueId.Length)]}";
                manager.SetQueueName(raw.QueueId, displayName);
            }
            var wrapped = new LocalAgentInputQueue(this, raw, displayName, isDefault: false, isImmediate: false);
            this.queues.Add(wrapped);
            this.queuesById[wrapped.QueueId] = wrapped;
        }

        manager.QueueStateChanged += this.OnManagerQueueStateChanged;
        manager.QueuePublished += this.OnManagerQueuePublished;
        manager.QueueRegistered += this.OnManagerQueueRegistered;
        manager.QueueUnregistered += this.OnManagerQueueUnregistered;
        manager.MutationCompleted += this.OnManagerMutationCompleted;
        this.snapshot = this.BuildSnapshot();
        this.lastNotifiedRevision = this.snapshot.Revision;
    }

    public AgentInputQueuesSnapshot Snapshot
    {
        get
        {
            lock (this.stateLock)
            {
                return this.snapshot;
            }
        }
    }

    public IReadOnlyList<IAgentInputQueue> Queues
    {
        get
        {
            lock (this.stateLock)
            {
                return this.queues.Cast<IAgentInputQueue>().ToArray();
            }
        }
    }

    public IAgentInputQueue DefaultQueue { get; }

    public IAgentInputQueue ImmediateQueue { get; }

    public void Dispose()
    {
        lock (this.stateLock)
        {
            if (this.disposed)
            {
                return;
            }
            this.disposed = true;
            this.manager.QueueStateChanged -= this.OnManagerQueueStateChanged;
            this.manager.QueuePublished -= this.OnManagerQueuePublished;
            this.manager.QueueRegistered -= this.OnManagerQueueRegistered;
            this.manager.QueueUnregistered -= this.OnManagerQueueUnregistered;
            this.manager.MutationCompleted -= this.OnManagerMutationCompleted;
        }
    }

    public Task<AgentInputQueueCommandResult> CreateQueueAsync(
        CreateAgentInputQueueRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(this.CreateQueue(request));
    }

    public AgentInputQueueCommandResult CreateQueue(CreateAgentInputQueueRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.Execute(request, request.CommandId, request.ExpectedRevision, () =>
        {
            var (ok, err) = ValidateConfiguration(request.Configuration);
            if (!ok)
            {
                return Reject(request.CommandId, err!, queueId: null, itemId: null);
            }

            lock (this.stateLock)
            {
                if (this.queues.Any(q => string.Equals(q.Name, request.Configuration.Name, StringComparison.Ordinal)))
                {
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.DuplicateName, queueId: null, itemId: null);
                }

                var priority = request.Configuration.Priority > 0
                    ? request.Configuration.Priority
                    : this.nextUserPriority++;
                var underlying = new AgentInputQueue(new AgentInputQueue.Parameters
                {
                    Priority = priority,
                    Immediacy = request.Configuration.Immediacy,
                    CoalescingKey = request.Configuration.CoalescingKey,
                });
                this.manager.SetQueueName(underlying.QueueId, request.Configuration.Name);
                this.manager.RegisterInputQueue(underlying);
                this.EnsureQueueWrappedLocked(underlying, request.Configuration.Name, isDefault: false, isImmediate: false);

                var revision = this.manager.AggregateRevision;
                this.RefreshSnapshotLocked();
                return new AgentInputQueueCommandResult
                {
                    CommandId = request.CommandId,
                    Status = AgentInputQueueCommandStatus.Applied,
                    QueueId = underlying.QueueId,
                    Revision = revision,
                    CurrentSnapshot = this.snapshot,
                };
            }
        });
    }

    public Task<AgentInputQueueCommandResult> DeleteQueueAsync(
        DeleteAgentInputQueueRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(this.DeleteQueue(request));
    }

    public AgentInputQueueCommandResult DeleteQueue(DeleteAgentInputQueueRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.Execute(request, request.CommandId, request.ExpectedRevision, () =>
        {
            if (string.IsNullOrWhiteSpace(request.QueueId))
            {
                return Reject(request.CommandId, AgentInputQueueErrorCodes.InvalidRequest, queueId: null, itemId: null);
            }

            lock (this.stateLock)
            {
                if (!this.queuesById.TryGetValue(request.QueueId, out var queue))
                {
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.UnknownQueue, queueId: request.QueueId, itemId: null);
                }
                if (queue.IsDefault || queue.IsImmediate)
                {
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.ProtectedQueue, queueId: queue.QueueId, itemId: null);
                }
                if (queue.Underlying.Items.Count != 0)
                {
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.QueueNotEmpty, queueId: queue.QueueId, itemId: null);
                }

                this.manager.UnregisterInputQueue(queue.Underlying);
                this.queuesById.Remove(queue.QueueId);
                this.queues.Remove(queue);

                var revision = this.manager.AggregateRevision;
                this.RefreshSnapshotLocked();
                return new AgentInputQueueCommandResult
                {
                    CommandId = request.CommandId,
                    Status = AgentInputQueueCommandStatus.Applied,
                    QueueId = queue.QueueId,
                    Revision = revision,
                    CurrentSnapshot = this.snapshot,
                };
            }
        });
    }

    public Task<AgentInputQueueCommandResult> EnqueueAsync(
        EnqueueAgentInputRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(this.Enqueue(request));
    }

    public AgentInputQueueCommandResult Enqueue(EnqueueAgentInputRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.Execute(request, request.CommandId, request.ExpectedRevision, () =>
        {
            if (string.IsNullOrWhiteSpace(request.TargetQueueId))
            {
                return Reject(request.CommandId, AgentInputQueueErrorCodes.InvalidRequest, queueId: null, itemId: null);
            }
            if (request.Messages is null || request.Messages.Count == 0)
            {
                return Reject(request.CommandId, AgentInputQueueErrorCodes.InvalidRequest, queueId: request.TargetQueueId, itemId: null);
            }

            lock (this.stateLock)
            {
                if (!this.queuesById.TryGetValue(request.TargetQueueId, out var queue))
                {
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.UnknownQueue, queueId: request.TargetQueueId, itemId: null);
                }

                var item = new AgentInputItem
                {
                    Messages = CopyMessagesForOwner(request.Messages),
                };
                this.manager.Enqueue(queue.Underlying, [item]);
                var revision = this.manager.AggregateRevision;
                this.RefreshSnapshotLocked();
                return new AgentInputQueueCommandResult
                {
                    CommandId = request.CommandId,
                    Status = AgentInputQueueCommandStatus.Applied,
                    QueueId = queue.QueueId,
                    ItemId = item.ItemId,
                    Revision = revision,
                    CurrentSnapshot = this.snapshot,
                };
            }
        });
    }

    public Task<AgentInputQueueCommandResult> EditAsync(
        EditAgentInputQueueItemRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(this.Edit(request));
    }

    public AgentInputQueueCommandResult Edit(EditAgentInputQueueItemRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.Execute(request, request.CommandId, request.ExpectedRevision, () =>
        {
            if (string.IsNullOrWhiteSpace(request.QueueId) || string.IsNullOrWhiteSpace(request.ItemId))
            {
                return Reject(request.CommandId, AgentInputQueueErrorCodes.InvalidRequest, queueId: null, itemId: null);
            }
            if (request.Messages is null || request.Messages.Count == 0)
            {
                return Reject(request.CommandId, AgentInputQueueErrorCodes.InvalidRequest, queueId: request.QueueId, itemId: request.ItemId);
            }

            lock (this.stateLock)
            {
                if (this.consumedItemIds.Contains(request.ItemId))
                {
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.ItemAlreadyConsumed, queueId: request.QueueId, itemId: request.ItemId);
                }
                if (!this.queuesById.TryGetValue(request.QueueId, out var queue))
                {
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.UnknownQueue, queueId: request.QueueId, itemId: request.ItemId);
                }
                while (true)
                {
                    var expected = queue.Underlying.Items;
                    var index = -1;
                    for (var i = 0; i < expected.Count; i++)
                    {
                        if (string.Equals(expected[i].ItemId, request.ItemId, StringComparison.Ordinal))
                        {
                            index = i;
                            break;
                        }
                    }
                    if (index < 0)
                    {
                        return Reject(request.CommandId, AgentInputQueueErrorCodes.UnknownItem, queueId: request.QueueId, itemId: request.ItemId);
                    }
                    var replacement = expected[index] with { Messages = CopyMessagesForOwner(request.Messages) };
                    if (expected[index].DeliveryState != AgentInputDeliveryState.Pending)
                        return Reject(request.CommandId, AgentInputQueueErrorCodes.ItemAlreadyConsumed, request.QueueId, request.ItemId);
                    if (queue.Underlying.TryUpdateAt(ref expected, index, replacement))
                    {
                        break;
                    }
                }

                var revision = this.manager.BumpAggregateRevision();
                this.RefreshSnapshotLocked();
                return new AgentInputQueueCommandResult
                {
                    CommandId = request.CommandId,
                    Status = AgentInputQueueCommandStatus.Applied,
                    QueueId = queue.QueueId,
                    ItemId = request.ItemId,
                    Revision = revision,
                    CurrentSnapshot = this.snapshot,
                };
            }
        });
    }

    public Task<AgentInputQueueCommandResult> RemoveAsync(
        RemoveAgentInputQueueItemRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(this.Remove(request));
    }

    public AgentInputQueueCommandResult Remove(RemoveAgentInputQueueItemRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.Execute(request, request.CommandId, request.ExpectedRevision, () =>
        {
            if (string.IsNullOrWhiteSpace(request.QueueId) || string.IsNullOrWhiteSpace(request.ItemId))
            {
                return Reject(request.CommandId, AgentInputQueueErrorCodes.InvalidRequest, queueId: null, itemId: null);
            }
            lock (this.stateLock)
            {
                if (!this.queuesById.TryGetValue(request.QueueId, out var queue))
                {
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.UnknownQueue, queueId: request.QueueId, itemId: request.ItemId);
                }
                while (true)
                {
                    var expected = queue.Underlying.Items;
                    var target = expected.FirstOrDefault(x => string.Equals(x.ItemId, request.ItemId, StringComparison.Ordinal));
                    if (target is null)
                    {
                        return Reject(request.CommandId, AgentInputQueueErrorCodes.UnknownItem, queueId: request.QueueId, itemId: request.ItemId);
                    }
                    if (target.DeliveryState is AgentInputDeliveryState.Sending or AgentInputDeliveryState.AwaitingOrderedReceipt)
                        return Reject(request.CommandId, AgentInputQueueErrorCodes.ItemAlreadyConsumed, request.QueueId, request.ItemId);
                    if (queue.Underlying.TryRemove(ref expected, target))
                    {
                        break;
                    }
                }
                var revision = this.manager.BumpAggregateRevision();
                this.RefreshSnapshotLocked();
                return new AgentInputQueueCommandResult
                {
                    CommandId = request.CommandId,
                    Status = AgentInputQueueCommandStatus.Applied,
                    QueueId = queue.QueueId,
                    ItemId = request.ItemId,
                    Revision = revision,
                    CurrentSnapshot = this.snapshot,
                };
            }
        });
    }

    public Task<AgentInputQueueCommandResult> MoveAsync(
        MoveAgentInputQueueItemRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(this.Move(request));
    }

    public AgentInputQueueCommandResult Move(MoveAgentInputQueueItemRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.Execute(request, request.CommandId, request.ExpectedRevision, () =>
        {
            if (string.IsNullOrWhiteSpace(request.SourceQueueId)
                || string.IsNullOrWhiteSpace(request.TargetQueueId)
                || string.IsNullOrWhiteSpace(request.ItemId))
            {
                return Reject(request.CommandId, AgentInputQueueErrorCodes.InvalidRequest, queueId: null, itemId: null);
            }

            lock (this.stateLock)
            {
                if (!this.queuesById.TryGetValue(request.SourceQueueId, out var source))
                {
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.UnknownQueue, queueId: request.SourceQueueId, itemId: request.ItemId);
                }
                if (!this.queuesById.TryGetValue(request.TargetQueueId, out var target))
                {
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.UnknownQueue, queueId: request.TargetQueueId, itemId: request.ItemId);
                }
                if (source.Underlying.Items.Any(item => item.ItemId == request.ItemId
                    && item.DeliveryState != AgentInputDeliveryState.Pending))
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.ItemAlreadyConsumed, request.SourceQueueId, request.ItemId);
                if (!string.IsNullOrEmpty(request.BeforeItemId)
                    && (string.Equals(request.BeforeItemId, request.ItemId, StringComparison.Ordinal)
                        || !target.Underlying.Items.Any(
                            item => string.Equals(item.ItemId, request.BeforeItemId, StringComparison.Ordinal))))
                {
                    return Reject(
                        request.CommandId,
                        AgentInputQueueErrorCodes.UnknownItem,
                        queueId: request.TargetQueueId,
                        itemId: request.BeforeItemId);
                }

                // #1485: same-queue reorder is a single atomic Update so per-queue revision only
                // increments once for the whole transaction.
                if (ReferenceEquals(source, target))
                {
                    while (true)
                    {
                        var expected = source.Underlying.Items;
                        var candidate = expected.FirstOrDefault(x => string.Equals(x.ItemId, request.ItemId, StringComparison.Ordinal));
                        if (candidate is null)
                        {
                            return Reject(request.CommandId, AgentInputQueueErrorCodes.UnknownItem, queueId: request.SourceQueueId, itemId: request.ItemId);
                        }
                        var withoutMoved = expected.Remove(candidate);
                        int insertionIndex = withoutMoved.Count;
                        if (!string.IsNullOrEmpty(request.BeforeItemId))
                        {
                            insertionIndex = -1;
                            for (var i = 0; i < withoutMoved.Count; i++)
                            {
                                if (string.Equals(withoutMoved[i].ItemId, request.BeforeItemId, StringComparison.Ordinal))
                                {
                                    insertionIndex = i;
                                    break;
                                }
                            }
                            if (insertionIndex < 0)
                            {
                                return Reject(request.CommandId, AgentInputQueueErrorCodes.UnknownItem, queueId: request.TargetQueueId, itemId: request.BeforeItemId);
                            }
                        }
                        var updated = withoutMoved.Insert(insertionIndex, candidate);
                        if (source.Underlying.Update(ref expected, updated))
                        {
                            break;
                        }
                    }

                    var singleRevision = this.manager.BumpAggregateRevision();
                    this.RefreshSnapshotLocked();
                    return new AgentInputQueueCommandResult
                    {
                        CommandId = request.CommandId,
                        Status = AgentInputQueueCommandStatus.Applied,
                        QueueId = target.QueueId,
                        ItemId = request.ItemId,
                        Revision = singleRevision,
                        CurrentSnapshot = this.snapshot,
                    };
                }

                AgentInputItem? moved = null;
                while (true)
                {
                    var expected = source.Underlying.Items;
                    var candidate = expected.FirstOrDefault(x => string.Equals(x.ItemId, request.ItemId, StringComparison.Ordinal));
                    if (candidate is null)
                    {
                        return Reject(request.CommandId, AgentInputQueueErrorCodes.UnknownItem, queueId: request.SourceQueueId, itemId: request.ItemId);
                    }
                    if (source.Underlying.TryRemove(ref expected, candidate))
                    {
                        moved = candidate;
                        break;
                    }
                }

                // Insert at the resolved position (append when BeforeItemId is null).
                while (true)
                {
                    var expected = target.Underlying.Items;
                    int insertionIndex = expected.Count;
                    if (!string.IsNullOrEmpty(request.BeforeItemId))
                    {
                        insertionIndex = -1;
                        for (var i = 0; i < expected.Count; i++)
                        {
                            if (string.Equals(expected[i].ItemId, request.BeforeItemId, StringComparison.Ordinal))
                            {
                                insertionIndex = i;
                                break;
                            }
                        }
                    }
                    var updated = expected.Insert(insertionIndex, moved!);
                    if (target.Underlying.Update(ref expected, updated))
                    {
                        break;
                    }
                }

                var revision = this.manager.BumpAggregateRevision();
                this.RefreshSnapshotLocked();
                this.manager.NotifyQueueStateChanged(
                    source.Underlying,
                    AgentInputQueueManager.QueueStateChangeKind.ItemRemoved);
                this.manager.NotifyQueueStateChanged(
                    target.Underlying,
                    AgentInputQueueManager.QueueStateChangeKind.ItemAdded);
                return new AgentInputQueueCommandResult
                {
                    CommandId = request.CommandId,
                    Status = AgentInputQueueCommandStatus.Applied,
                    QueueId = target.QueueId,
                    ItemId = request.ItemId,
                    Revision = revision,
                    CurrentSnapshot = this.snapshot,
                };
            }
        });
    }

    public Task<AgentInputQueueCommandResult> ConfigureAsync(
        ConfigureAgentInputQueueRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(this.Configure(request));
    }

    public AgentInputQueueCommandResult Configure(ConfigureAgentInputQueueRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return this.Execute(request, request.CommandId, request.ExpectedRevision, () =>
        {
            if (string.IsNullOrWhiteSpace(request.QueueId))
            {
                return Reject(request.CommandId, AgentInputQueueErrorCodes.InvalidRequest, queueId: null, itemId: null);
            }
            var (ok, err) = ValidateConfiguration(request.Configuration);
            if (!ok)
            {
                return Reject(request.CommandId, err!, queueId: request.QueueId, itemId: null);
            }
            lock (this.stateLock)
            {
                if (!this.queuesById.TryGetValue(request.QueueId, out var queue))
                {
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.UnknownQueue, queueId: request.QueueId, itemId: null);
                }
                if (queue.IsImmediate && request.Configuration.Immediacy != AgentInputQueueImmediacy.Immediate)
                {
                    return Reject(request.CommandId, AgentInputQueueErrorCodes.FixedRoleConfiguration, queueId: queue.QueueId, itemId: null);
                }
                if (queue.IsDefault && request.Configuration.Immediacy == AgentInputQueueImmediacy.Immediate
                    && queue.Underlying.Immediacy != AgentInputQueueImmediacy.Immediate)
                {
                    // Default queue is allowed Immediate but not other fixed-role transitions.
                }

                queue.Rename(request.Configuration.Name);
                this.manager.SetQueueName(queue.QueueId, request.Configuration.Name);
                queue.Underlying.Configure(new AgentInputQueue.Parameters
                {
                    Priority = request.Configuration.Priority,
                    Immediacy = request.Configuration.Immediacy,
                    CoalescingKey = request.Configuration.CoalescingKey,
                });

                // manager.OnQueueConfigurationChanged already bumped aggregate revision; read it back.
                var revision = this.manager.AggregateRevision;
                this.RefreshSnapshotLocked();
                return new AgentInputQueueCommandResult
                {
                    CommandId = request.CommandId,
                    Status = AgentInputQueueCommandStatus.Applied,
                    QueueId = queue.QueueId,
                    Revision = revision,
                    CurrentSnapshot = this.snapshot,
                };
            }
        });
    }

    /// <summary>Marks an owner-consumed item id so future edit attempts return <c>Rejected</c>.</summary>
    internal void MarkItemConsumed(string itemId)
    {
        if (string.IsNullOrEmpty(itemId))
        {
            return;
        }
        lock (this.stateLock)
        {
            this.consumedItemIds.Add(itemId);
        }
    }

    private AgentInputQueueCommandResult Execute<TRequest>(
        TRequest request,
        Guid commandId,
        long expectedRevision,
        Func<AgentInputQueueCommandResult> apply)
    {
        if (this.disposed)
        {
            throw new ObjectDisposedException(nameof(LocalAgentInputQueuesAdapter));
        }
        if (expectedRevision < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        }
        if (commandId == Guid.Empty)
        {
            throw new ArgumentException("Command id must not be empty.", nameof(commandId));
        }

        var payload = JsonSerializer.Serialize(request, AIJsonUtilities.DefaultOptions);

        AgentInputQueueCommandResult result;
        try
        {
            lock (this.stateLock)
            {
                ObjectDisposedException.ThrowIf(this.disposed, this);
                if (this.manager.IsRuntimeHandoff)
                    return this.Reject(commandId, AgentInputQueueErrorCodes.RuntimeHandoff, null, null);
                if (this.commandLog.TryGetValue(commandId, out var prior))
                {
                    return string.Equals(prior.Payload, payload, StringComparison.Ordinal)
                        ? prior.Result with { Status = AgentInputQueueCommandStatus.Duplicate }
                        : new AgentInputQueueCommandResult
                        {
                            CommandId = commandId,
                            Status = AgentInputQueueCommandStatus.Conflict,
                            Revision = this.manager.AggregateRevision,
                            CurrentSnapshot = this.snapshot,
                        };
                }

                var currentRevision = this.manager.AggregateRevision;
                if (currentRevision != expectedRevision)
                {
                    var conflict = new AgentInputQueueCommandResult
                    {
                        CommandId = commandId,
                        Status = AgentInputQueueCommandStatus.Conflict,
                        Revision = currentRevision,
                        CurrentSnapshot = this.snapshot,
                    };
                    this.commandLog[commandId] = (payload, conflict);
                    return conflict;
                }

                try
                {
                    this.commandInProgress = true;
                    result = apply();
                }
                finally
                {
                    // A fallible owner publication may have left an explicit terminal item.
                    // Capture it even when the command cannot return a successful result.
                    try { this.RefreshSnapshotLocked(); }
                    finally { this.commandInProgress = false; }
                }
                result = result with
                {
                    Revision = this.snapshot.Revision,
                    CurrentSnapshot = result.Status == AgentInputQueueCommandStatus.Applied
                        ? this.snapshot
                        : result.CurrentSnapshot,
                };
                this.commandLog[commandId] = (payload, result);
            }
        }
        finally
        {
            this.RaiseChanged();
        }
        return result;
    }

    private static ChatMessage[] CopyMessagesForOwner(IReadOnlyList<ChatMessage> messages)
    {
        // #1485: deep-copy on ingress so retained caller references cannot mutate owner state.
        var json = JsonSerializer.Serialize(messages, AIJsonUtilities.DefaultOptions);
        return JsonSerializer.Deserialize<ChatMessage[]>(json, AIJsonUtilities.DefaultOptions)
            ?? Array.Empty<ChatMessage>();
    }

    private AgentInputQueueCommandResult Reject(Guid commandId, string errorCode, string? queueId, string? itemId) => new()
    {
        CommandId = commandId,
        Status = AgentInputQueueCommandStatus.Rejected,
        QueueId = queueId,
        ItemId = itemId,
        Revision = this.manager.AggregateRevision,
        ErrorCode = errorCode,
    };

    private static (bool ok, string? err) ValidateConfiguration(AgentInputQueueConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration.Name))
        {
            return (false, AgentInputQueueErrorCodes.InvalidRequest);
        }
        if (configuration.Priority < 0)
        {
            return (false, AgentInputQueueErrorCodes.InvalidRequest);
        }
        if (!Enum.IsDefined(configuration.Immediacy))
        {
            return (false, AgentInputQueueErrorCodes.InvalidRequest);
        }
        return (true, null);
    }

    private void RefreshSnapshotLocked()
    {
        this.snapshot = this.BuildSnapshotLocked();
    }

    private AgentInputQueuesSnapshot BuildSnapshot()
    {
        lock (this.stateLock)
        {
            return this.BuildSnapshotLocked();
        }
    }

    private AgentInputQueuesSnapshot BuildSnapshotLocked()
    {
        var snaps = ImmutableArray.CreateBuilder<AgentInputQueueSnapshot>(this.queues.Count);
        foreach (var q in this.queues)
        {
            snaps.Add(q.CaptureSnapshot());
        }
        return new AgentInputQueuesSnapshot
        {
            Revision = this.manager.AggregateRevision,
            Queues = snaps.ToImmutable(),
        };
    }

    private LocalAgentInputQueue EnsureQueueWrappedLocked(
        AgentInputQueue queue,
        string name,
        bool isDefault,
        bool isImmediate)
    {
        if (this.queuesById.TryGetValue(queue.QueueId, out var existing))
        {
            return existing;
        }

        var wrapped = new LocalAgentInputQueue(this, queue, name, isDefault, isImmediate);
        this.queues.Add(wrapped);
        this.queuesById[wrapped.QueueId] = wrapped;
        return wrapped;
    }

    private void RaiseChanged()
    {
        lock (this.stateLock)
        {
            if (this.disposed || this.commandInProgress || this.notificationScheduled
                || this.snapshot.Revision <= this.lastNotifiedRevision)
            {
                return;
            }
            this.notificationScheduled = true;
        }
        if (TaskScheduler.Current == this.foregroundScheduler)
        {
            this.DrainNotifications();
            return;
        }

        _ = Task.Factory.StartNew(
            this.DrainNotifications,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            this.foregroundScheduler);
    }

    private void DrainNotifications()
    {
        var finished = false;
        try
        {
            while (true)
            {
                AgentInputQueuesSnapshot published;
                LocalAgentInputQueue[] publishedQueues;
                lock (this.stateLock)
                {
                    if (this.disposed || this.snapshot.Revision <= this.lastNotifiedRevision)
                    {
                        this.notificationScheduled = false;
                        finished = true;
                        return;
                    }
                    published = this.snapshot;
                    publishedQueues = this.queues.ToArray();
                    this.lastNotifiedRevision = published.Revision;
                }

                // Snapshot capture and the idempotency log are complete before observers run.
                // Reentrant mutations are drained afterward, never recursively published.
                this.Changed?.Invoke(this, new AgentInputQueuesChangedEventArgs(published));
                foreach (var queue in publishedQueues)
                {
                    queue.RaiseChanged();
                }
            }
        }
        finally
        {
            if (!finished)
            {
                lock (this.stateLock)
                {
                    this.notificationScheduled = false;
                }
            }
        }
    }

    private void OnManagerMutationCompleted(object? sender, EventArgs e)
    {
        lock (this.stateLock)
        {
            if (this.disposed || this.commandInProgress)
                return;
            this.RefreshSnapshotLocked();
        }
        this.RaiseChanged();
    }

    private void OnManagerQueueStateChanged(object? sender, AgentInputQueueManager.QueueStateChangedEventArgs e)
    {
        lock (this.stateLock)
        {
            if (this.commandInProgress || this.disposed)
            {
                return;
            }
            this.RefreshSnapshotLocked();
        }
    }

    private void OnManagerQueuePublished(object? sender, AgentInputQueueManager.QueuePublishedEventArgs e)
        => this.MarkItemConsumed(e.Item.ItemId);

    private void OnManagerQueueRegistered(object? sender, AgentInputQueueManager.QueueRegistrationChangedEventArgs e)
    {
        lock (this.stateLock)
        {
            if (this.commandInProgress || this.disposed)
            {
                return;
            }
            if (this.queuesById.ContainsKey(e.Queue.QueueId))
            {
                return;
            }

            var name = this.manager.GetQueueName(e.Queue.QueueId);
            if (string.IsNullOrWhiteSpace(name))
            {
                name = $"Queue {e.Queue.QueueId[..Math.Min(6, e.Queue.QueueId.Length)]}";
                this.manager.SetQueueName(e.Queue.QueueId, name);
            }

            this.EnsureQueueWrappedLocked(e.Queue, name, isDefault: false, isImmediate: false);
            this.RefreshSnapshotLocked();
        }
    }

    private void OnManagerQueueUnregistered(object? sender, AgentInputQueueManager.QueueRegistrationChangedEventArgs e)
    {
        lock (this.stateLock)
        {
            if (this.commandInProgress || this.disposed)
            {
                return;
            }
            if (!this.queuesById.TryGetValue(e.Queue.QueueId, out var queue)
                || queue.IsDefault
                || queue.IsImmediate)
            {
                return;
            }

            this.queuesById.Remove(e.Queue.QueueId);
            this.queues.Remove(queue);
            this.RefreshSnapshotLocked();
        }
    }

    private sealed class LocalAgentInputQueue : IAgentInputQueue
    {
        private readonly LocalAgentInputQueuesAdapter parent;
        private string name;
        private AgentInputQueueSnapshot snapshot;
        public event EventHandler? Changed;

        internal LocalAgentInputQueue(
            LocalAgentInputQueuesAdapter parent,
            AgentInputQueue underlying,
            string name,
            bool isDefault,
            bool isImmediate)
        {
            this.parent = parent;
            this.Underlying = underlying;
            this.name = name;
            this.IsDefault = isDefault;
            this.IsImmediate = isImmediate;
            this.snapshot = this.CaptureSnapshotCore();
        }

        public AgentInputQueue Underlying { get; }
        public string QueueId => this.Underlying.QueueId;
        public string Name => this.name;
        public bool IsDefault { get; }
        public bool IsImmediate { get; }

        public AgentInputQueueSnapshot Snapshot
        {
            get
            {
                lock (this.parent.stateLock)
                {
                    return this.snapshot;
                }
            }
        }

        internal void Rename(string newName) => this.name = newName;

        internal void RaiseChanged()
        {
            var handler = this.Changed;
            if (handler is null)
            {
                return;
            }
            // #1485: per-queue Changed notifications must fire on the captured foreground context
            // so UI observers do not need to marshal. Mirrors the aggregate RaiseChanged behavior.
            if (TaskScheduler.Current == this.parent.foregroundScheduler)
            {
                handler.Invoke(this, EventArgs.Empty);
                return;
            }

            _ = Task.Factory.StartNew(
                () => this.Changed?.Invoke(this, EventArgs.Empty),
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                this.parent.foregroundScheduler);
        }

        internal AgentInputQueueSnapshot CaptureSnapshot()
        {
            this.snapshot = this.CaptureSnapshotCore();
            return this.snapshot;
        }

        private AgentInputQueueSnapshot CaptureSnapshotCore()
        {
            var items = this.Underlying.Items;
            var builder = ImmutableArray.CreateBuilder<AgentInputItemSnapshot>(items.Count);
            foreach (var item in items)
            {
                builder.Add(new AgentInputItemSnapshot
                {
                    ItemId = item.ItemId,
                    Messages = CloneMessages(item.Messages),
                    DeliveryState = item.DeliveryState,
                });
            }

            return new AgentInputQueueSnapshot
            {
                QueueId = this.QueueId,
                Name = this.name,
                IsDefault = this.IsDefault,
                IsImmediate = this.IsImmediate,
                Immediacy = this.Underlying.Immediacy,
                Priority = this.Underlying.Priority,
                CoalescingKey = this.Underlying.CoalescingKey,
                Revision = this.Underlying.Revision,
                Items = builder.ToImmutable(),
            };
        }

        private static ImmutableArray<ChatMessage> CloneMessages(ChatMessage[]? messages)
        {
            if (messages is null || messages.Length == 0)
            {
                return ImmutableArray<ChatMessage>.Empty;
            }

            var json = JsonSerializer.Serialize(messages, AIJsonUtilities.DefaultOptions);
            return JsonSerializer.Deserialize<ChatMessage[]>(json, AIJsonUtilities.DefaultOptions)!
                .ToImmutableArray();
        }
    }
}
