using System.Collections.Specialized;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels;

public sealed partial class AgentViewModel
{
    private readonly Dictionary<string, LocalChildEntry> localChildren = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LocalChildEntry> localChildAliases = new(StringComparer.Ordinal);
    private readonly SynchronizationContext? viewerContext = SynchronizationContext.Current;
    internal Func<IRunningSubAgent, Task>? BeforeLocalChildProjection { get; set; }
    internal Task ChildCollectionPublication { get; private set; } = Task.CompletedTask;

    private sealed class LocalChildEntry(IRunningSubAgent reference,
        AgentDetailDocumentItem document, AgentEditorNavigationItemViewModel navigation)
    {
        internal readonly IRunningSubAgent Reference = reference;
        internal readonly AgentDetailDocumentItem Document = document;
        internal readonly AgentEditorNavigationItemViewModel Navigation = navigation;
        internal Task Projection = Task.CompletedTask;
        internal bool Ready;
        internal AgentViewModel? View;
        internal RunningSubAgentDisplay? Display;
        internal RunningAgentChatLease? Lease;
        internal bool AcquiringLease;
    }

    private void PublishSubAgentCollectionChange(NotifyCollectionChangedAction action,
        IRunningSubAgent[] oldItems, IRunningSubAgent[] newItems, IRunningSubAgent[] reset)
    {
        if (ReferenceEquals(SynchronizationContext.Current, this.viewerContext) &&
            this.foregroundScheduler == TaskScheduler.Default)
        {
            this.ApplySubAgentCollectionChange(action, oldItems, newItems, reset);
            return;
        }
        var publication = Task.Factory.StartNew(
            () => this.ApplySubAgentCollectionChange(action, oldItems, newItems, reset),
            CancellationToken.None, TaskCreationOptions.DenyChildAttach, this.foregroundScheduler);
        this.ChildCollectionPublication = this.ObserveChildPublicationAsync(publication);
    }

    private async Task ObserveChildPublicationAsync(Task publication)
    {
        try { await publication.ConfigureAwait(false); }
        catch (Exception error)
        {
            this.logger.LogError(error, "Child viewer collection publication failed.");
        }
    }

    private LocalChildEntry RegisterLocalChild(IRunningSubAgent reference, AgentChat? chat)
    {
        var referenceIdentity = reference is SubAgent stub ? stub.SessionId.Value : reference.AgentId;
        var identity = chat?.AgentId ?? referenceIdentity;
        var aliases = new[] { referenceIdentity, reference.AgentId, chat?.AgentId, chat?.AgentSessionId }
            .OfType<string>().Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (this.localChildAliases.TryGetValue(identity, out var entry) ||
            this.localChildAliases.TryGetValue(referenceIdentity, out entry) ||
            this.localChildAliases.TryGetValue(reference.AgentId, out entry))
        {
            if (!ReferenceEquals(entry.Reference, reference) ||
                aliases.Any(alias => this.localChildAliases.TryGetValue(alias, out var previous) && previous != entry))
                throw new InvalidOperationException("Child navigation alias belongs to another member.");
            if (chat is not null)
            {
                this.localChildren[chat.AgentId] = entry;
            }
            foreach (var alias in aliases) this.localChildAliases[alias] = entry;
            return entry;
        }
        if (aliases.Any(this.localChildAliases.ContainsKey))
            throw new InvalidOperationException("Child navigation alias belongs to another member.");
        var placeholder = new AgentChatPlaceholderDetailViewModel(reference.DisplayName,
            "Opening existing child conversation.");
        entry = new(reference,
            new($"{this.detailKeyPrefix}/child-{identity}", reference.DisplayName, placeholder),
            new($"sub-agent-{identity}", reference.DisplayName, null, reference.Description,
                null, placeholder, [], runningSubAgent: reference));
        this.localChildren.Add(identity, entry);
        foreach (var alias in aliases) this.localChildAliases[alias] = entry;
        this.allDetailContents.Add(entry.Document);
        this.subAgentAllChildren.Add(entry.Navigation);
        this.subAgentsTransformer.Refresh();
        return entry;
    }

    private void AddSubAgentSlotEager(IRunningSubAgent reference, AgentChat chat)
    {
        if (this.isDisposed) return;
        var entry = this.RegisterLocalChild(reference, chat);
        if (entry.Ready)
        {
            if (this.subAgentsContainerDetail.Slots.All(slot => slot.AgentId != chat.AgentId))
            {
                this.subAgentAllChildren.Remove(entry.Navigation);
                this.subAgentsContainerDetail.AddSlot(chat.AgentId,
                    entry.View ?? throw new InvalidOperationException("Ready child lost its UI projection."), reference);
            }
            return;
        }
        if (!entry.Projection.IsCompleted) return;
        if (this.BeforeLocalChildProjection is { } before)
            entry.Projection = this.EnsureLocalChildAsync(entry, chat, before(reference));
        else this.PublishLocalChild(entry, chat);
    }

    private async Task EnsureLocalChildAsync(LocalChildEntry entry, AgentChat chat, Task prerequisite)
    {
        try
        {
            await prerequisite.ConfigureAwait(false);
            await Task.Factory.StartNew(() => this.PublishLocalChild(entry, chat),
                CancellationToken.None, TaskCreationOptions.DenyChildAttach, this.foregroundScheduler)
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            this.logger.LogError(error, "Existing child UI projection failed.");
            await Task.Factory.StartNew(() => this.FailLocalChild(entry),
                CancellationToken.None, TaskCreationOptions.DenyChildAttach, this.foregroundScheduler)
                .ConfigureAwait(false);
        }
    }

    private bool IsCurrentLocalChild(LocalChildEntry entry)
        => !this.isDisposed && this.localChildren.Values.Contains(entry) &&
           this.agentChat.SubAgents.Contains(entry.Reference);

    private void PublishLocalChild(LocalChildEntry entry, AgentChat chat)
    {
        if (!this.IsCurrentLocalChild(entry) || entry.Ready) return;
        try { this.PublishSubAgentSlotEager(entry.Reference, chat, entry); }
        catch (Exception error)
        {
            this.logger.LogError(error, "Existing child UI projection failed.");
            this.FailLocalChild(entry);
        }
    }

    private void FailLocalChild(LocalChildEntry entry)
    {
        if (!this.IsCurrentLocalChild(entry)) return;
        entry.Ready = false;
        var registered = entry.View is { } current && this.subAgentViewModels.Contains(current);
        if (entry.View is { } view)
        {
            if (registered) _ = this.RemoveSubAgentDetailContents(view.AgentChat.Information.AgentId);
            else _ = this.DisposeRemovedSubAgentViewModelAsync(view);
            entry.View = null;
        }
        if (entry.Display is { } display)
        {
            this.subAgentDisplayItems.Remove(display);
            if (!registered) display.Dispose();
            entry.Display = null;
        }
        entry.Navigation.Children.Clear();
        var placeholder = new AgentChatPlaceholderDetailViewModel(entry.Reference.DisplayName,
            "Child UI projection failed. Select again to retry the existing conversation.");
        entry.Document.Content = entry.Navigation.DetailContent = placeholder;
        if (!this.allDetailContents.Contains(entry.Document)) this.allDetailContents.Add(entry.Document);
        if (!this.subAgentAllChildren.Contains(entry.Navigation)) this.subAgentAllChildren.Add(entry.Navigation);
        this.subAgentsTransformer.Refresh();
    }

    private string? FindLocalAlias(string alias)
    {
        if (this.localChildAliases.TryGetValue(alias, out var entry)) return entry.Navigation.Id["sub-agent-".Length..];
        foreach (var child in this.subAgentViewModels)
            if (child.FindLocalAlias(alias) is { } id) return id;
        return null;
    }

    private (AgentViewModel Owner, LocalChildEntry Entry)? FindLocalChild(string alias)
    {
        if (this.localChildAliases.TryGetValue(alias, out var entry) && this.IsCurrentLocalChild(entry))
            return (this, entry);
        foreach (var child in this.subAgentViewModels)
            if (child.FindLocalChild(alias) is { } found) return found;
        return null;
    }

    private void RemoveLocalChild(string alias)
    {
        if (!this.localChildAliases.TryGetValue(alias, out var entry)) return;
        foreach (var key in this.localChildren.Where(pair => pair.Value == entry).Select(pair => pair.Key).ToArray())
            this.localChildren.Remove(key);
        foreach (var key in this.localChildAliases.Where(pair => pair.Value == entry).Select(pair => pair.Key).ToArray())
            this.localChildAliases.Remove(key);
        if (!entry.Ready)
        {
            this.subAgentAllChildren.Remove(entry.Navigation);
            this.allDetailContents.Remove(entry.Document);
        }
        if (ReferenceEquals(this.RootView().SelectedEditorItem, entry.Navigation))
            this.RootView().SelectedEditorItem = this.subAgentsNavItem;
        var removal = this.RemoveSubAgentDetailContents(entry.View?.AgentChat.Information.AgentId
            ?? entry.Navigation.Id["sub-agent-".Length..]);
        if (entry.Lease is { } lease)
        {
            entry.Lease = null;
            this.subAgentLeases.Remove(lease);
            _ = this.ReleaseLocalChildLeaseAsync(removal, lease);
        }
    }

    private async Task ReleaseLocalChildLeaseAsync(Task removal, RunningAgentChatLease lease)
    {
        try
        {
            await removal.ConfigureAwait(false);
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) { this.logger.LogError(error, "Restored child lease release failed."); }
    }

    internal Task WaitForLocalChildAsync(string alias)
        => this.localChildAliases.GetValueOrDefault(alias)?.Projection ?? Task.CompletedTask;

    private void StartLocalChildLease(SubAgent stub)
    {
        if (this.isDisposed) return;
        var entry = this.RegisterLocalChild(stub, null);
        if (entry.AcquiringLease) return;
        if (entry.Ready && entry.Lease is { IsDisposed: false } retained)
        {
            this.AddSubAgentSlotEager(stub, retained.LocalAgentChat);
            return;
        }
        if (entry.Ready)
        {
            this.FailLocalChild(entry);
            if (entry.Lease is { } released) this.subAgentLeases.Remove(released);
            entry.Lease = null;
        }
        if (!entry.Projection.IsCompleted) return;
        entry.AcquiringLease = true;
        entry.Projection = this.AcquireLocalChildProjectionAsync(entry, stub);
        if (this.capturingRestoreContinuations)
            lock (this.restoreAcquisitionContinuations)
                this.restoreAcquisitionContinuations.Add(entry.Projection);
    }

    private async Task AcquireLocalChildProjectionAsync(LocalChildEntry entry, SubAgent stub)
    {
        RunningAgentChatLease? lease = null;
        try
        {
            lease = await stub.AcquireLeaseAsync().ConfigureAwait(false);
            if (this.BeforeLocalChildProjection is { } before)
                await before(stub).ConfigureAwait(false);
            var acquired = lease;
            await Task.Factory.StartNew(() =>
            {
                if (!this.IsCurrentLocalChild(entry)) return;
                this.RegisterLocalChild(stub, acquired.LocalAgentChat);
                // Ready publication can synchronously navigate back into this owner.
                // Install ownership before exposing the projection, then unwind on failure.
                entry.Lease = acquired;
                this.subAgentLeases.Add(acquired);
                try
                {
                    this.PublishLocalChild(entry, acquired.LocalAgentChat);
                    if (entry.Ready && this.IsCurrentLocalChild(entry) && !acquired.IsDisposed)
                        lease = null;
                }
                finally
                {
                    if (lease is not null)
                    {
                        this.subAgentLeases.Remove(acquired);
                        entry.Lease = null;
                    }
                }
            }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, this.foregroundScheduler)
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            this.logger.LogError(error, "Existing restored child projection acquisition failed.");
            await Task.Factory.StartNew(() => this.FailLocalChild(entry),
                CancellationToken.None, TaskCreationOptions.DenyChildAttach, this.foregroundScheduler)
                .ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await Task.Factory.StartNew(() => entry.AcquiringLease = false,
                    CancellationToken.None, TaskCreationOptions.DenyChildAttach, this.foregroundScheduler)
                    .ConfigureAwait(false);
            }
        }
    }
}
