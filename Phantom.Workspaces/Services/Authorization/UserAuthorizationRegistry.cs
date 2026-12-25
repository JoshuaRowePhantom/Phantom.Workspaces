using System.Threading.Channels;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Llm.Interfaces.Access.Execution;
using Phantom.Workspaces.Llm.Interfaces.Authorization;

namespace Phantom.Workspaces.Services.Authorization;

internal sealed record UserAuthorizationDecision
{
    public required UserAuthorizationRequestIdentifier Identifier { get; init; }
    public required long Revision { get; init; }
    public required UserAuthorizationState State { get; init; }
    public required ReleaseMemoryScopeKind Memory { get; init; }
    public required CredentialSourceIdentifier Source { get; init; }
    public required UserAuthorizationPrimaryActionKind PrimaryAction { get; init; }
    public DisplayedCredentialPerform? DisplayedPerform { get; init; }
    public CredentialPeerResume? PeerResume { get; init; }
}

internal sealed record FrozenPerformPeer(PendingAuthorizationSelection Selection, bool ExplicitSource, Func<bool> SelectionIsCurrent);

internal sealed record CredentialPeerResume(
    ReleasePolicyRequest Request, ReleaseAuthorization Authorization, CredentialMaterialGenerationIdentifier Generation,
    CancellationToken AnchorCancellation);

internal sealed record DisplayedPerformResult(
    UserAuthorizationState PrimaryState, bool Saved, IReadOnlyList<Task<UserAuthorizationCompletion>> Peers);

internal sealed class DisplayedCredentialPerform(IReadOnlyList<FrozenPerformPeer> peers)
{
    public IReadOnlyList<FrozenPerformPeer> Peers { get; } = peers;
    public TaskCompletionSource<DisplayedPerformResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed record CredentialCohortIdentity(
    AccessRequestorIdentifier Requestor, AccessRequestorKind RequestorKind,
    CredentialUseKind UseKind, CredentialUseFingerprint Purpose, CredentialUseLineage Lineage,
    CredentialLineageIdentifier Destination, CredentialReference Credential);

internal sealed record CredentialCohortSource(
    CredentialSourceKind Kind, CredentialProviderKind Provider, LogicalCredentialIdentifier Configuration,
    CredentialAccountIdentifier? Account, ProviderProtocolKind? Protocol);

public sealed class UserAuthorizationRegistry : IUserAuthorizationRegistry
{
    private readonly object gate = new();
    private readonly Dictionary<UserAuthorizationRequestIdentifier, Row> rows = new();
    private bool disposed;

    public event EventHandler<UserAuthorizationChangedEventArgs>? Changed;

    public IReadOnlyList<UserAuthorizationSnapshot> GetSnapshot()
    {
        lock (this.gate)
        {
            return this.rows.Values.Select(row => row.Snapshot).ToArray();
        }
    }

    public Task ActAsync(
        UserAuthorizationAction action,
        CancellationToken cancellationToken = default) => this.ActCoreAsync(action, null, cancellationToken);

    internal async Task<DisplayedPerformResult> PerformDisplayedAsync(
        ApplyUserAuthorizationAction action, IReadOnlyList<FrozenPerformPeer> peers)
    {
        var perform = new DisplayedCredentialPerform(peers);
        await this.ActCoreAsync(action, perform, CancellationToken.None).ConfigureAwait(false);
        return await perform.Result.Task.ConfigureAwait(false);
    }

    private Task ActCoreAsync(
        UserAuthorizationAction action, DisplayedCredentialPerform? perform, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        UserAuthorizationSnapshot updated;
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (!this.rows.TryGetValue(action.RequestIdentifier, out var row))
            {
                throw new UserAuthorizationActionRejectedException(UserAuthorizationActionRejection.Inert);
            }

            var snapshot = row.Snapshot;
            if (snapshot.Revision != action.ExpectedRevision)
            {
                throw new UserAuthorizationActionRejectedException(UserAuthorizationActionRejection.StaleRevision);
            }

            if (!snapshot.CanAct)
            {
                throw new UserAuthorizationActionRejectedException(UserAuthorizationActionRejection.Inert);
            }

            var memory = action is ApplyUserAuthorizationAction apply ? apply.Memory : snapshot.SelectedMemory;
            var source = action is ApplyUserAuthorizationAction selection ? selection.Source : snapshot.SelectedSource;
            var memoryOption = snapshot.MemoryOptions.SingleOrDefault(option => option.Identifier == memory);
            var sourceOption = snapshot.SourceOptions.SingleOrDefault(option => option.Identifier == source);
            if (memoryOption is null || sourceOption is null ||
                (action is RetryUserAuthorizationAction && snapshot.State is not (UserAuthorizationState.Failed or UserAuthorizationState.RenewalNeeded)))
            {
                throw new UserAuthorizationActionRejectedException(UserAuthorizationActionRejection.InvalidSelection);
            }

            var state = action switch
            {
                DenyUserAuthorizationAction => UserAuthorizationState.Denied,
                CancelUserAuthorizationAction => UserAuthorizationState.Cancelled,
                _ => UserAuthorizationState.Performing,
            };
            var primaryAction = sourceOption.Usability == CredentialSourceUsability.Usable
                ? UserAuthorizationPrimaryActionKind.Allow
                : UserAuthorizationPrimaryActionKind.Perform;
            if (perform is not null && (snapshot.State != UserAuthorizationState.Pending ||
                primaryAction != UserAuthorizationPrimaryActionKind.Perform ||
                sourceOption.Kind != CredentialSourceKind.GitHubCli || memoryOption.Scope != ReleaseMemoryScopeKind.AllUses))
            {
                throw new UserAuthorizationActionRejectedException(UserAuthorizationActionRejection.InvalidSelection);
            }
            updated = Admit(row, state, memoryOption.Identifier, memoryOption.Scope, source, primaryAction, perform);
        }

        this.Notify(updated);
        return Task.CompletedTask;
    }

    internal Task<UserAuthorizationCompletion>? TryResumeDisplayedPeer(
        FrozenPerformPeer peer, CredentialPeerResume resume, CancellationToken cancellationToken)
    {
        Task<UserAuthorizationCompletion> completion;
        UserAuthorizationSnapshot updated;
        lock (this.gate)
        {
            var selection = peer.Selection;
            if (this.disposed || cancellationToken.IsCancellationRequested ||
                this.CheckPending(selection, out var row) is not null || !peer.SelectionIsCurrent() ||
                resume.Request.RequestIdentifier != selection.Identifier || resume.Request.RequestGeneration != selection.Revision + 1 ||
                (peer.ExplicitSource && selection.Source != resume.Request.SourceIdentifier) ||
                !row!.Snapshot.SourceOptions.Any(option => option.Identifier == resume.Request.SourceIdentifier))
            {
                return null;
            }
            var once = row.Snapshot.MemoryOptions.SingleOrDefault(option => option.Scope == ReleaseMemoryScopeKind.AllowOnce);
            if (once is null || (selection.ExplicitMemory && selection.Memory != once.Identifier))
            {
                return null;
            }
            updated = Admit(row, UserAuthorizationState.Performing, once.Identifier, once.Scope, resume.Request.SourceIdentifier,
                UserAuthorizationPrimaryActionKind.Allow, resume: resume);
            completion = row.Completion.Task;
        }
        this.Notify(updated);
        return completion;
    }

    internal IReadOnlyList<PendingAuthorizationResult> DecideDisplayedPending(
        PendingAuthorizationIntent intent,
        PendingAuthorizationSelection anchor,
        IReadOnlyList<PendingAuthorizationSelection> displayed)
    {
        var decisions = new List<PendingAuthorizationResult>();
        var updates = new List<UserAuthorizationSnapshot>();
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            var peers = displayed.Where(entry => entry.Identifier != anchor.Identifier)
                .DistinctBy(entry => entry.Identifier).ToArray();
            var anchorRejection = this.CheckPending(anchor, out var anchorRow);
            var anchorMemory = anchorRow?.Snapshot.MemoryOptions.SingleOrDefault(option => option.Identifier == anchor.Memory);
            var anchorSource = anchorRow?.Snapshot.SourceOptions.SingleOrDefault(option => option.Identifier == anchor.Source);
            if (anchorRejection is null && (!displayed.Contains(anchor) ||
                (intent == PendingAuthorizationIntent.Allow &&
                    (anchorMemory is null || anchorSource?.Usability != CredentialSourceUsability.Usable))))
            {
                anchorRejection = PendingAuthorizationAdmission.IncompatibleSelection;
            }

            decisions.Add(new(anchor.Identifier, anchorRejection ?? PendingAuthorizationAdmission.Submitted));
            if (anchorRejection is not null)
            {
                decisions.AddRange(peers.Select(peer =>
                    new PendingAuthorizationResult(peer.Identifier, PendingAuthorizationAdmission.AnchorRejected)));
                return decisions;
            }

            var acting = anchorRow!;
            updates.Add(AdmitPending(acting, intent, anchorMemory, anchor.Source));
            foreach (var peer in peers)
            {
                var rejection = this.CheckPending(peer, out var row);
                if (rejection is null)
                {
                    var candidate = row!;
                    ReleaseMemoryOptionDescriptor? peerMemory = null;
                    if (acting.CohortIdentity is null || acting.CohortIdentity != candidate.CohortIdentity)
                    {
                        rejection = PendingAuthorizationAdmission.DifferentUse;
                    }
                    else if (intent == PendingAuthorizationIntent.Allow)
                    {
                        peerMemory = candidate.Snapshot.MemoryOptions.FirstOrDefault(option => option.Scope == ReleaseMemoryScopeKind.AllowOnce);
                        if (peerMemory is null || (peer.ExplicitMemory && peer.Memory != peerMemory.Identifier) ||
                            !candidate.Snapshot.MemoryOptions.Any(option => option.Identifier == peer.Memory) ||
                            !candidate.Snapshot.SourceOptions.Any(option => option.Identifier == peer.Source &&
                                option.Usability == CredentialSourceUsability.Usable) ||
                            !acting.CohortSources.TryGetValue(anchor.Source, out var sourceBinding) ||
                            !candidate.CohortSources.TryGetValue(peer.Source, out var peerBinding) ||
                            sourceBinding != peerBinding)
                        {
                            rejection = PendingAuthorizationAdmission.IncompatibleSelection;
                        }
                    }
                    if (rejection is null)
                    {
                        updates.Add(AdmitPending(candidate, intent, peerMemory, peer.Source));
                    }
                }
                decisions.Add(new(peer.Identifier, rejection ?? PendingAuthorizationAdmission.Submitted));
            }
        }

        foreach (var updated in updates) { this.Notify(updated); }
        return decisions;
    }

    private PendingAuthorizationAdmission? CheckPending(PendingAuthorizationSelection entry, out Row? row)
    {
        if (!this.rows.TryGetValue(entry.Identifier, out row)) { return PendingAuthorizationAdmission.Inert; }
        if (row.Snapshot.Revision != entry.Revision) { return PendingAuthorizationAdmission.Stale; }
        return row.Snapshot.CanAct && row.Snapshot.State == UserAuthorizationState.Pending
            ? null : PendingAuthorizationAdmission.Inert;
    }

    private static UserAuthorizationSnapshot AdmitPending(
        Row row, PendingAuthorizationIntent intent, ReleaseMemoryOptionDescriptor? memory, CredentialSourceIdentifier source) =>
        intent == PendingAuthorizationIntent.Deny
            ? Admit(row, UserAuthorizationState.Denied, row.Snapshot.SelectedMemory, ReleaseMemoryScopeKind.AllowOnce,
                row.Snapshot.SelectedSource, UserAuthorizationPrimaryActionKind.Allow)
            : Admit(row, UserAuthorizationState.Performing, memory!.Identifier, memory.Scope, source,
                UserAuthorizationPrimaryActionKind.Allow);

    private static UserAuthorizationSnapshot Admit(
        Row row, UserAuthorizationState state, ReleaseMemoryOptionIdentifier memory, ReleaseMemoryScopeKind scope,
        CredentialSourceIdentifier source, UserAuthorizationPrimaryActionKind primaryAction,
        DisplayedCredentialPerform? perform = null, CredentialPeerResume? resume = null)
    {
        var updated = row.Snapshot with
        {
            Revision = row.Snapshot.Revision + 1,
            State = state,
            SelectedMemory = memory,
            SelectedSource = source,
            PrimaryAction = null,
            CanAct = false,
            SafeStatus = Status(state),
        };
        row.Snapshot = updated;
        row.UnclaimedPerform = perform;
        if (row.Completion.Task.IsCompleted && state == UserAuthorizationState.Performing)
        {
            row.Completion = NewCompletion();
        }
        row.Decisions.Writer.TryWrite(new UserAuthorizationDecision
        {
            Identifier = updated.Identifier,
            Revision = updated.Revision,
            State = updated.State,
            Memory = scope,
            Source = source,
            PrimaryAction = primaryAction,
            DisplayedPerform = perform,
            PeerResume = resume,
        });
        if (state != UserAuthorizationState.Performing)
        {
            row.Completion.TrySetResult(Completion(updated));
        }
        return updated;
    }

    public Task<UserAuthorizationCompletion> WaitForCompletionAsync(
        UserAuthorizationRequestIdentifier identifier,
        CancellationToken cancellationToken = default)
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            return this.rows[identifier].Completion.Task.WaitAsync(cancellationToken);
        }
    }

    internal void Add(UserAuthorizationSnapshot snapshot, CredentialCohortIdentity? cohortIdentity = null,
        IReadOnlyDictionary<CredentialSourceIdentifier, CredentialCohortSource>? cohortSources = null)
    {
        var frozen = snapshot with
        {
            MemoryOptions = Array.AsReadOnly(snapshot.MemoryOptions.ToArray()),
            SourceOptions = Array.AsReadOnly(snapshot.SourceOptions.ToArray()),
            SafeStatus = Status(snapshot.State),
            PromptGeneration = snapshot.CanAct &&
                snapshot.State is UserAuthorizationState.Pending or UserAuthorizationState.Failed or UserAuthorizationState.RenewalNeeded
                    ? Math.Max(1, snapshot.PromptGeneration) : snapshot.PromptGeneration,
        };
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            this.rows.Add(snapshot.Identifier, new Row
            {
                Snapshot = frozen, CohortIdentity = cohortIdentity,
                InitialCohortSources = cohortSources ?? new Dictionary<CredentialSourceIdentifier, CredentialCohortSource>(),
                CohortSources = cohortSources ?? new Dictionary<CredentialSourceIdentifier, CredentialCohortSource>(),
            });
        }

        this.Notify(frozen);
    }

    internal ValueTask<UserAuthorizationDecision> WaitForDecisionAsync(
        UserAuthorizationRequestIdentifier identifier,
        CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            return this.rows[identifier].Decisions.Reader.ReadAsync(cancellationToken);
        }
    }

    internal void ClaimDisplayedPerform(UserAuthorizationRequestIdentifier identifier, DisplayedCredentialPerform perform)
    {
        lock (this.gate)
        {
            if (this.rows.TryGetValue(identifier, out var row) && row.UnclaimedPerform == perform)
            {
                row.UnclaimedPerform = null;
            }
        }
    }

    internal bool UpdateSources(
        UserAuthorizationRequestIdentifier identifier,
        long expectedRevision,
        IReadOnlyList<CredentialSourceChoiceDescriptor> sources,
        IReadOnlyDictionary<CredentialSourceIdentifier, CredentialCohortSource>? refreshedBindings = null)
    {
        UserAuthorizationSnapshot updated;
        lock (this.gate)
        {
            if (this.disposed || !this.rows.TryGetValue(identifier, out var row) ||
                row.Snapshot.Revision != expectedRevision || !row.Snapshot.CanAct)
            {
                return false;
            }

            var selected = sources.Single(source => source.Identifier == row.Snapshot.SelectedSource);
            updated = row.Snapshot with
            {
                Revision = expectedRevision + 1,
                SourceOptions = Array.AsReadOnly(sources.ToArray()),
                PrimaryAction = selected.Usability == CredentialSourceUsability.Usable
                    ? UserAuthorizationPrimaryActionKind.Allow : UserAuthorizationPrimaryActionKind.Perform,
            };
            row.Snapshot = updated;
            row.CohortSources = row.InitialCohortSources.Where(entry =>
                refreshedBindings?.TryGetValue(entry.Key, out var refreshed) == true && refreshed == entry.Value)
                .ToDictionary(entry => entry.Key, entry => entry.Value);
        }

        this.Notify(updated);
        return true;
    }

    internal bool Complete(
        UserAuthorizationRequestIdentifier identifier,
        long expectedRevision,
        UserAuthorizationState state) => this.Complete(identifier, (long?)expectedRevision, state);

    internal bool Cancel(UserAuthorizationRequestIdentifier identifier) =>
        this.Complete(identifier, null, UserAuthorizationState.Cancelled);

    private bool Complete(
        UserAuthorizationRequestIdentifier identifier,
        long? expectedRevision,
        UserAuthorizationState state)
    {
        if (state is not (UserAuthorizationState.Completed or UserAuthorizationState.Failed or
            UserAuthorizationState.RenewalNeeded or UserAuthorizationState.Denied or UserAuthorizationState.Cancelled))
        {
            throw new ArgumentOutOfRangeException(nameof(state));
        }

        UserAuthorizationSnapshot updated;
        lock (this.gate)
        {
            if (this.disposed || !this.rows.TryGetValue(identifier, out var row) ||
                (expectedRevision is { } revision && row.Snapshot.Revision != revision) ||
                row.Snapshot.State is UserAuthorizationState.Completed or UserAuthorizationState.Denied or UserAuthorizationState.Cancelled)
            {
                return false;
            }

            updated = row.Snapshot with
            {
                Revision = row.Snapshot.Revision + 1,
                State = state,
                CanAct = state is UserAuthorizationState.Failed or UserAuthorizationState.RenewalNeeded,
                PromptGeneration = state is UserAuthorizationState.Failed or UserAuthorizationState.RenewalNeeded &&
                    (!row.Snapshot.CanAct || row.Snapshot.State != state)
                        ? row.Snapshot.PromptGeneration + 1 : row.Snapshot.PromptGeneration,
                PrimaryAction = state switch
                {
                    UserAuthorizationState.Failed => UserAuthorizationPrimaryActionKind.Retry,
                    UserAuthorizationState.RenewalNeeded => UserAuthorizationPrimaryActionKind.Perform,
                    _ => null,
                },
                SafeStatus = Status(state),
            };
            row.Snapshot = updated;
            if (state == UserAuthorizationState.Cancelled)
            {
                row.UnclaimedPerform?.Result.TrySetResult(new(state, false, []));
                row.UnclaimedPerform = null;
            }
            if (state != UserAuthorizationState.RenewalNeeded)
            {
                row.Completion.TrySetResult(Completion(updated));
            }
        }

        this.Notify(updated);
        return true;
    }

    public ValueTask DisposeAsync()
    {
        EventHandler<UserAuthorizationChangedEventArgs>? changed;
        UserAuthorizationSnapshot[] previous;
        lock (this.gate)
        {
            if (this.disposed)
            {
                return ValueTask.CompletedTask;
            }

            this.disposed = true;
            previous = this.rows.Values.Select(row => row.Snapshot).ToArray();
            foreach (var row in this.rows.Values)
            {
                row.UnclaimedPerform?.Result.TrySetResult(new(UserAuthorizationState.Cancelled, false, []));
                row.Completion.TrySetResult(Completion(row.Snapshot with { State = UserAuthorizationState.Cancelled }));
                row.Decisions.Writer.TryComplete();
            }

            this.rows.Clear();
            changed = this.Changed;
            this.Changed = null;
        }

        foreach (var snapshot in previous)
        {
            changed?.Invoke(this, new UserAuthorizationChangedEventArgs
            {
                Identifier = snapshot.Identifier,
                Revision = snapshot.Revision + 1,
            });
        }

        return ValueTask.CompletedTask;
    }

    private void Notify(UserAuthorizationSnapshot snapshot) =>
        this.Changed?.Invoke(this, new UserAuthorizationChangedEventArgs { Identifier = snapshot.Identifier, Revision = snapshot.Revision });

    private static TaskCompletionSource<UserAuthorizationCompletion> NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static UserAuthorizationCompletion Completion(UserAuthorizationSnapshot snapshot) => new()
    {
        Identifier = snapshot.Identifier,
        Revision = snapshot.Revision,
        State = snapshot.State,
    };

    private static string Status(UserAuthorizationState state) => state switch
    {
        UserAuthorizationState.Pending => "Authorization required.",
        UserAuthorizationState.Performing => "Authorization in progress.",
        UserAuthorizationState.Completed => "Authorization completed.",
        UserAuthorizationState.Failed => "Authorization failed.",
        UserAuthorizationState.RenewalNeeded => "Renew authentication.",
        UserAuthorizationState.Denied => "Authorization denied.",
        UserAuthorizationState.Cancelled => "Authorization cancelled.",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    private sealed class Row
    {
        public required UserAuthorizationSnapshot Snapshot { get; set; }
        public CredentialCohortIdentity? CohortIdentity { get; init; }
        public required IReadOnlyDictionary<CredentialSourceIdentifier, CredentialCohortSource> InitialCohortSources { get; init; }
        public required IReadOnlyDictionary<CredentialSourceIdentifier, CredentialCohortSource> CohortSources { get; set; }
        public TaskCompletionSource<UserAuthorizationCompletion> Completion { get; set; } = NewCompletion();
        public DisplayedCredentialPerform? UnclaimedPerform { get; set; }
        public Channel<UserAuthorizationDecision> Decisions { get; } = Channel.CreateUnbounded<UserAuthorizationDecision>(
            new UnboundedChannelOptions { AllowSynchronousContinuations = false });
    }
}
