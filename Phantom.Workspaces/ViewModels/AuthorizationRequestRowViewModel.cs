using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using ToolkitAsyncRelayCommand = CommunityToolkit.Mvvm.Input.AsyncRelayCommand;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Llm.Interfaces.Authorization;
using Phantom.Workspaces.Services.Authorization;

namespace Phantom.Workspaces.ViewModels;

public sealed class AuthorizationRequestRowViewModel : ViewModelBase
{
    private UserAuthorizationSnapshot snapshot = null!;
    private ReleaseMemoryOptionIdentifier selectedMemory = null!;
    private CredentialSourceIdentifier selectedSource = null!;
    private bool isSubmitting;
    private bool isDetailsExpanded;
    private bool isPresent;
    private bool explicitMemory;
    private bool explicitSource;
    private int selectionVersion;
    private string admissionStatus = string.Empty;

    public required IUserAuthorizationRegistry Registry { private get; init; }
    internal Func<AuthorizationRequestRowViewModel, PendingAuthorizationIntent, Action?>? CaptureDisplayedDecision { get; init; }
    internal Func<AuthorizationRequestRowViewModel, ApplyUserAuthorizationAction, Func<Task>?>? CaptureDisplayedPerform { get; init; }
    public UserAuthorizationRequestIdentifier Identifier => this.snapshot.Identifier;
    public long Revision => this.snapshot.Revision;
    public long PromptGeneration => this.snapshot.PromptGeneration;
    public AccessPresentationOwnerIdentifier? PresentationOwner => this.snapshot.PresentationOwner;
    public string UseDisplayName => this.snapshot.UseDisplayName;
    public string SafeStatus => this.snapshot.SafeStatus;
    public string AdmissionStatus
    {
        get => this.admissionStatus;
        internal set
        {
            if (this.SetProperty(ref this.admissionStatus, value))
            {
                this.RaisePropertyChanged(nameof(this.HasAdmissionStatus));
            }
        }
    }
    public bool HasAdmissionStatus => this.AdmissionStatus.Length != 0;
    public UserAuthorizationState State => this.snapshot.State;
    public string PrimaryActionLabel
    {
        get
        {
            if (this.State is not (UserAuthorizationState.Pending or UserAuthorizationState.Failed or UserAuthorizationState.RenewalNeeded) ||
                this.SelectedSourceOption is not { } source)
            {
                return "Unavailable";
            }
            var action = source.Usability == CredentialSourceUsability.Usable ? "Allow" : "Perform";
            return this.State == UserAuthorizationState.Failed ? $"Retry ({action})" : action;
        }
    }
    public string PrimaryActionAccessibleName => $"{this.PrimaryActionLabel}: {this.UseDisplayName}";
    public string DenyAccessibleName => $"Deny: {this.UseDisplayName}";
    public string CancelAccessibleName => $"Cancel: {this.UseDisplayName}";
    public bool HasDecisionScope => this.State == UserAuthorizationState.Pending && this.snapshot.CanAct &&
        this.CaptureDisplayedDecision is not null;
    public string DecisionScope => this.HasDecisionScope
        ? this.PrimaryActionLabel == "Allow"
            ? "Allow and Deny also decide eligible matching requests shown here. Allow gives them “This request only”; the selected approval applies only to this row."
            : this.CanPerformDisplayed
                ? "Perform starts this request. If authorized and successful, it can also resume compatible pending requests shown here."
                : "Perform applies only to this row. Deny also decides eligible matching requests shown here."
        : string.Empty;
    private bool CanPerformDisplayed => this.State == UserAuthorizationState.Pending &&
        this.SelectedSourceOption is { Kind: CredentialSourceKind.GitHubCli, Usability: CredentialSourceUsability.AcquisitionRequired } &&
        this.SelectedMemoryOption?.Scope == ReleaseMemoryScopeKind.AllUses &&
        this.CaptureDisplayedPerform is not null;
    public bool IsBootstrapBlocking => this.snapshot.IsBootstrapBlocking;
    public bool CanAct => this.isPresent && !this.isSubmitting && this.snapshot.CanAct &&
        this.State is UserAuthorizationState.Pending or UserAuthorizationState.Failed or UserAuthorizationState.RenewalNeeded;
    public IReadOnlyList<ReleaseMemoryOptionDescriptor> MemoryOptions => this.snapshot.MemoryOptions;
    public IReadOnlyList<CredentialSourceChoiceDescriptor> SourceOptions => this.snapshot.SourceOptions;
    public ReleaseMemoryOptionIdentifier SelectedMemory
    {
        get => this.selectedMemory;
        set
        {
            if (this.SetProperty(ref this.selectedMemory, value))
            {
                this.explicitMemory = true;
                Interlocked.Increment(ref this.selectionVersion);
                this.RaisePropertyChanged(nameof(this.DecisionScope));
            }
        }
    }
    public CredentialSourceIdentifier SelectedSource
    {
        get => this.selectedSource;
        set
        {
            if (this.SetProperty(ref this.selectedSource, value))
            {
                this.explicitSource = true;
                Interlocked.Increment(ref this.selectionVersion);
                this.RaisePropertyChanged(nameof(this.SelectedSourceOption));
                this.RaisePropertyChanged(nameof(this.PrimaryActionLabel));
                this.RaisePropertyChanged(nameof(this.PrimaryActionAccessibleName));
                this.RaisePropertyChanged(nameof(this.DecisionScope));
            }
        }
    }
    public ReleaseMemoryOptionDescriptor? SelectedMemoryOption
    {
        get => this.MemoryOptions.FirstOrDefault(option => option.Identifier == this.SelectedMemory);
        set { if (value is not null) { this.SelectedMemory = value.Identifier; this.RaisePropertyChanged(); } }
    }
    public CredentialSourceChoiceDescriptor? SelectedSourceOption
    {
        get => this.SourceOptions.FirstOrDefault(option => option.Identifier == this.SelectedSource);
        set { if (value is not null) { this.SelectedSource = value.Identifier; } }
    }
    public bool IsDetailsExpanded
    {
        get => this.isDetailsExpanded;
        set => this.SetProperty(ref this.isDetailsExpanded, value);
    }

    public IAsyncRelayCommand ApplyCommand => this.applyCommand ??= new ToolkitAsyncRelayCommand(
        () => this.SubmitAsync(new ApplyUserAuthorizationAction
        {
            RequestIdentifier = this.Identifier,
            ExpectedRevision = this.Revision,
            Memory = this.SelectedMemory,
            Source = this.SelectedSource,
        }), () => this.CanAct);
    public IAsyncRelayCommand DenyCommand => this.denyCommand ??= new ToolkitAsyncRelayCommand(
        () => this.SubmitAsync(new DenyUserAuthorizationAction
        {
            RequestIdentifier = this.Identifier, ExpectedRevision = this.Revision,
        }), () => this.CanAct);
    public IAsyncRelayCommand CancelCommand => this.cancelCommand ??= new ToolkitAsyncRelayCommand(
        () => this.SubmitAsync(new CancelUserAuthorizationAction
        {
            RequestIdentifier = this.Identifier, ExpectedRevision = this.Revision,
        }), () => this.CanAct);
    private ToolkitAsyncRelayCommand? applyCommand;
    private ToolkitAsyncRelayCommand? denyCommand;
    private ToolkitAsyncRelayCommand? cancelCommand;

    internal void Apply(UserAuthorizationSnapshot value)
    {
        if (this.snapshot is not null && value.Revision < this.Revision) { return; }
        this.selectedMemory = value.CanAct && value.MemoryOptions.Any(option => option.Identifier == this.selectedMemory)
            ? this.selectedMemory : value.SelectedMemory;
        this.selectedSource = value.CanAct && value.SourceOptions.Any(option => option.Identifier == this.selectedSource)
            ? this.selectedSource : value.SelectedSource;
        this.snapshot = value;
        this.isPresent = true;
        this.RaisePropertyChanged(string.Empty);
        this.NotifyCommands();
    }

    internal void Deactivate()
    {
        this.isPresent = false;
        this.RaisePropertyChanged(nameof(this.CanAct));
        this.NotifyCommands();
    }

    private async Task SubmitAsync(UserAuthorizationAction action)
    {
        if (!this.CanAct) { return; }
        var intent = this.State == UserAuthorizationState.Pending ? action switch
        {
            DenyUserAuthorizationAction => PendingAuthorizationIntent.Deny,
            ApplyUserAuthorizationAction when this.SelectedSourceOption?.Usability == CredentialSourceUsability.Usable =>
                PendingAuthorizationIntent.Allow,
            _ => (PendingAuthorizationIntent?)null,
        } : null;
        Action? decide = null;
        Func<Task>? perform = null;
        if (intent is { } pending && this.CaptureDisplayedDecision is { } capture)
        {
            decide = capture(this, pending);
            if (decide is null) { return; }
        }
        else if (action is ApplyUserAuthorizationAction apply && this.CanPerformDisplayed)
        {
            perform = this.CaptureDisplayedPerform!(this, apply);
            if (perform is null) { return; }
        }
        this.isSubmitting = true;
        this.RaisePropertyChanged(nameof(this.CanAct));
        this.NotifyCommands();
        this.AdmissionStatus = string.Empty;
        try
        {
            if (decide is not null) { decide(); }
            else if (perform is not null) { await perform(); }
            else { await this.Registry.ActAsync(action, CancellationToken.None); }
        }
        catch (UserAuthorizationActionRejectedException) { this.AdmissionStatus = "Not submitted: the request changed."; }
        catch (ObjectDisposedException) { this.isPresent = false; }
        finally
        {
            this.isSubmitting = false;
            this.RaisePropertyChanged(nameof(this.CanAct));
            this.NotifyCommands();
        }
    }

    internal PendingAuthorizationSelection CaptureSelection() =>
        new(this.Identifier, this.Revision, this.SelectedMemory, this.SelectedSource, this.explicitMemory);

    internal FrozenPerformPeer CapturePerformSelection()
    {
        var version = Volatile.Read(ref this.selectionVersion);
        return new(this.CaptureSelection(), this.explicitSource, () => Volatile.Read(ref this.selectionVersion) == version);
    }

    private void NotifyCommands()
    {
        this.applyCommand?.NotifyCanExecuteChanged();
        this.denyCommand?.NotifyCanExecuteChanged();
        this.cancelCommand?.NotifyCanExecuteChanged();
    }
}
