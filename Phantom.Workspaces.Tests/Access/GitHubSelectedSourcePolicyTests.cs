using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Llm.Interfaces.Access.Execution;
using Phantom.Workspaces.Llm.Interfaces.Authorization;
using Phantom.Workspaces.Services.Access;
using Phantom.Workspaces.Services.Authorization;
using Phantom.Workspaces.ViewModels;

namespace Phantom.Workspaces.Tests.Access;

public sealed class GitHubSelectedSourcePolicyTests
{
    [Theory]
    [InlineData("broad")]
    [InlineData("narrow")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task PerformFromDisplayedRows_ResumesOnlyFrozenCompatiblePeers(string scenario)
    {
        var token = TestContext.Current.CancellationToken;
        var path = MainTestStorage.Path("displayed-cli-perform-tests");
        var account = CredentialIdentityFactory.CreateAccountIdentifier(CredentialProviderKind.GitHub, "batch-account");
        var entering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source { Account = account, MissingCli = scenario == "failed",
            BeforeAcquire = async () => { entering.SetResult(); await resume.Task.WaitAsync(token); } };
        var executors = new CredentialAccessExecutorRegistry();
        executors.Add<GitHubCredentialAccessRequest, GitHubCredentialAccessResult>(new GitHubCredentialAccessExecutor(source));
        var registry = new UserAuthorizationRegistry();
        var policy = new ReleaseAuthorizationPolicy(new ReleaseMemoryStore(Path.Combine(path, "memory.json")));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var primaryCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            await using var broker = new AccessBroker(policy, executors, new ProviderAcquisitionCoordinator(), registry);
            using var rows = new AuthorizationRequestRowsViewModel { Dispatch = action => action(), Registry = registry };
            rows.SetPresentationMode(AuthorizationRowsPresentationMode.Bootstrap);
            var request = Request(CredentialSourceKind.GitHubCli) with { PresentationScope = AccessPresentationScope.Bootstrap };
            var primary = broker.AcquireAsync(request, primaryCancellation.Token);
            var anchor = Assert.Single(rows.Rows);
            var otherSession = request with { Use = request.Use with
            {
                Lineage = request.Use.Lineage with { Session = new() { Digest = new string('1', 64) } },
                Fingerprint = new() { Digest = new string('2', 64) },
            } };
            var peer = broker.AcquireAsync(otherSession, cancellation.Token);
            var pinned = broker.AcquireAsync(otherSession with { Credential = request.Credential with
            {
                AccountIdentifier = CredentialIdentityFactory.CreateAccountIdentifier(CredentialProviderKind.GitHub, "other-account"),
            } }, cancellation.Token);
            var differentPurpose = broker.AcquireAsync(otherSession with { Purpose = GitHubCredentialPurpose.Agent }, cancellation.Token);
            var differentAudience = broker.AcquireAsync(otherSession with { Use = otherSession.Use with
            {
                CohortDestination = new() { Digest = new string('3', 64) },
            } }, cancellation.Token);
            var notEligible = broker.AcquireAsync(otherSession with { Use = otherSession.Use with
            {
                MemoryScopes = [ReleaseMemoryScopeKind.AllowOnce],
            } }, cancellation.Token);
            var envPeer = broker.AcquireAsync(request with { Sources = [GitHubCredentialAccessRequest.CreateSource(CredentialSourceKind.Environment)] }, cancellation.Token);
            var hidden = broker.AcquireAsync(otherSession with { PresentationScope = AccessPresentationScope.Runtime }, cancellation.Token);
            Assert.DoesNotContain(rows.Rows, row => !row.IsBootstrapBlocking);
            var alternate = broker.AcquireAsync(otherSession with { Sources = Request(null).Sources }, cancellation.Token);
            var alternateRow = rows.Rows.Last();
            alternateRow.SelectedSourceOption = alternateRow.SourceOptions.Single(option => option.Kind == CredentialSourceKind.GitHubCli);
            alternateRow.SelectedSourceOption = alternateRow.SourceOptions.Single(option => option.Kind == CredentialSourceKind.Environment);
            var changedSelection = broker.AcquireAsync(otherSession, cancellation.Token);
            var changedRow = rows.Rows.Last();
            var revised = broker.AcquireAsync(otherSession, cancellation.Token);
            var revisedRow = rows.Rows.Last();
            var denied = broker.AcquireAsync(otherSession, cancellation.Token);
            var deniedRow = rows.Rows.Last();
            anchor.SelectedMemoryOption = anchor.MemoryOptions.Single(option => option.Scope ==
                (scenario == "narrow" ? ReleaseMemoryScopeKind.ExactUse : ReleaseMemoryScopeKind.AllUses));
            var clicked = anchor.ApplyCommand.ExecuteAsync(null);
            await entering.Task.WaitAsync(token);
            changedRow.SelectedMemoryOption = changedRow.MemoryOptions.Single(option => option.Scope == ReleaseMemoryScopeKind.ExactUse);
            Assert.True(registry.UpdateSources(revisedRow.Identifier, revisedRow.Revision, revisedRow.SourceOptions));
            await registry.ActAsync(new DenyUserAuthorizationAction
            {
                RequestIdentifier = deniedRow.Identifier, ExpectedRevision = deniedRow.Revision,
            }, token);
            var late = broker.AcquireAsync(otherSession, cancellation.Token);
            if (scenario == "cancelled") { primaryCancellation.Cancel(); }
            resume.SetResult();
            await clicked.WaitAsync(token);
            var primaryResult = await primary;
            if (scenario is "broad" or "narrow")
            {
                await using var primaryLease = Assert.IsType<AccessSucceeded<GitHubCredentialAccessResult>>(primaryResult).Result;
                if (scenario == "broad")
                {
                    await using var peerLease = Assert.IsType<AccessSucceeded<GitHubCredentialAccessResult>>(await peer.WaitAsync(token)).Result;
                    Assert.NotSame(primaryLease.Lease, peerLease.Lease);
                    Assert.Equal(primaryLease.Lease.MaterialGeneration, peerLease.Lease.MaterialGeneration);
                    Assert.Contains("2 submitted, 2 completed", anchor.AdmissionStatus);
                    Assert.Contains("Saved", anchor.AdmissionStatus);
                }
                Assert.Single(await policy.ListAsync(token));
            }
            else
            {
                Assert.True(primaryResult is AccessFailed<GitHubCredentialAccessResult> or AccessCancelled<GitHubCredentialAccessResult>);
                Assert.Empty(await policy.ListAsync(token));
                Assert.Contains("No approval saved", anchor.AdmissionStatus);
            }

            Assert.IsType<AccessDenied<GitHubCredentialAccessResult>>(await denied);
            var skipped = new[] { pinned, differentPurpose, differentAudience, notEligible, envPeer, hidden, alternate, changedSelection, revised, late };
            if (scenario != "broad") { skipped = [.. skipped, peer]; }
            Assert.All(skipped, task => Assert.False(task.IsCompleted));
            Assert.Equal(skipped.Length, registry.GetSnapshot().Count(row => row.State == UserAuthorizationState.Pending));
            Assert.Single(source.Acquisitions);
            Assert.Equal(0, source.RememberedReads);
            cancellation.Cancel();
            await Task.WhenAll(skipped).WaitAsync(token);
        }
        finally
        {
            if (Directory.Exists(path)) { MainTestStorage.RequestCleanup(path); }
        }
    }

    [Theory]
    [InlineData("same")]
    [InlineData("pinned")]
    [InlineData("different")]
    [InlineData("missing")]
    [InlineData("expired")]
    [InlineData("forgotten")]
    [InlineData("cancelled")]
    [InlineData("other-source")]
    [InlineData("once")]
    [InlineData("different-use")]
    [InlineData("exact")]
    public async Task RememberedCli_WithFreshObjectGraph(string scenario)
    {
        var token = TestContext.Current.CancellationToken;
        var path = MainTestStorage.Path("remembered-cli-tests");
        var account = CredentialIdentityFactory.CreateAccountIdentifier(CredentialProviderKind.GitHub, "saved-account");
        var oldSource = new Source { Account = account };
        var (first, firstRegistry, firstPolicy) = Open(oldSource);
        try
        {
            ReleaseMemoryIdentifier? memory;
            CredentialMaterialGenerationIdentifier generation;
            await using (first)
            {
                var pending = first.AcquireAsync(Request(CredentialSourceKind.GitHubCli), token);
                var row = Assert.Single(firstRegistry.GetSnapshot());
                var scope = scenario switch
                {
                    "once" => ReleaseMemoryScopeKind.AllowOnce,
                    "different-use" or "exact" => ReleaseMemoryScopeKind.ExactUse,
                    _ => ReleaseMemoryScopeKind.AllUses,
                };
                await firstRegistry.ActAsync(new ApplyUserAuthorizationAction
                {
                    RequestIdentifier = row.Identifier, ExpectedRevision = row.Revision,
                    Source = row.SelectedSource, Memory = row.MemoryOptions.Single(option => option.Scope == scope).Identifier,
                }, token);
                await using var initial = Assert.IsType<AccessSucceeded<GitHubCredentialAccessResult>>(await pending).Result;
                generation = initial.Lease.MaterialGeneration;
                memory = (await firstPolicy.ListAsync(token)).SingleOrDefault()?.Identifier;
                Assert.Equal(scenario != "once", memory is not null);
            }

            var source = new Source
            {
                Account = scenario == "different"
                    ? CredentialIdentityFactory.CreateAccountIdentifier(CredentialProviderKind.GitHub, "other-account") : account,
                MissingCli = scenario == "missing",
                RememberedExpiry = scenario == "expired" ? DateTimeOffset.UnixEpoch : null,
            };
            var (fresh, registry, policy) = Open(source);
            await using (fresh)
            {
                using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                source.BeforeRead = async () =>
                {
                    if (scenario == "forgotten") { await policy.ForgetAsync(memory!, token); }
                    if (scenario == "cancelled") { requestCancellation.Cancel(); }
                };
                var request = Request(scenario == "other-source" ? CredentialSourceKind.Environment : null);
                if (scenario == "pinned") { request = request with { Credential = request.Credential with { AccountIdentifier = account } }; }
                if (scenario == "different-use") { request = request with { Use = request.Use with { Fingerprint = new() { Digest = new string('a', 64) } } }; }
                var prompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                registry.Changed += (_, _) => prompt.TrySetResult();
                var pending = fresh.AcquireAsync(request, requestCancellation.Token);
                if (scenario is "different" or "forgotten" or "other-source" or "once" or "different-use")
                {
                    await prompt.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                    var row = Assert.Single(registry.GetSnapshot());
                    if (scenario is "different" or "forgotten")
                    {
                        Assert.Equal(GitHubCredentialAccessRequest.CreateSource(CredentialSourceKind.GitHubCli).Identifier, row.SelectedSource);
                    }
                    await registry.ActAsync(new DenyUserAuthorizationAction
                    {
                        RequestIdentifier = row.Identifier, ExpectedRevision = row.Revision,
                    }, token);
                    Assert.IsType<AccessDenied<GitHubCredentialAccessResult>>(await pending);
                }
                else if (scenario is "missing" or "expired")
                {
                    Assert.IsType<AccessReacquisitionRequired<GitHubCredentialAccessResult>>(await pending);
                    Assert.Empty(registry.GetSnapshot());
                }
                else if (scenario == "cancelled")
                {
                    Assert.IsType<AccessCancelled<GitHubCredentialAccessResult>>(await pending);
                    Assert.Empty(registry.GetSnapshot());
                }
                else
                {
                    await using var result = Assert.IsType<AccessSucceeded<GitHubCredentialAccessResult>>(await pending).Result;
                    Assert.NotEqual(generation, result.Lease.MaterialGeneration);
                    Assert.Equal(account, result.Lease.AccountIdentifier);
                    Assert.IsType<SensitiveValueUseSucceeded<bool>>(await result.Lease.UseAsync(
                        (value, _) => ValueTask.FromResult(value.Length > 0), token));
                    Assert.Empty(registry.GetSnapshot());
                }
                Assert.Empty(source.Acquisitions);
                Assert.Equal(scenario is "other-source" or "once" or "different-use" ? 0 : 1, source.RememberedReads);
            }
        }
        finally
        {
            if (Directory.Exists(path)) { MainTestStorage.RequestCleanup(path); }
        }

        (AccessBroker, UserAuthorizationRegistry, ReleaseAuthorizationPolicy) Open(Source source)
        {
            var registry = new UserAuthorizationRegistry();
            var executors = new CredentialAccessExecutorRegistry();
            executors.Add<GitHubCredentialAccessRequest, GitHubCredentialAccessResult>(new GitHubCredentialAccessExecutor(source));
            var policy = new ReleaseAuthorizationPolicy(new ReleaseMemoryStore(Path.Combine(path, "memory.json")));
            return (new AccessBroker(policy, executors, new ProviderAcquisitionCoordinator(), registry), registry, policy);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EnvironmentAppearsWhilePending_SelectedVerifiedCliIdentityRemainsAuthorized(
        bool explicitPin, bool retireCachedGeneration)
    {
        var directory = MainTestStorage.Path("access-selected-github-recovery-tests");
        try
        {
            var accountA = CredentialIdentityFactory.CreateAccountIdentifier(CredentialProviderKind.GitHub, "cli-a");
            var source = new Source { Account = accountA, HasEnvironment = false };
            var executor = new GitHubCredentialAccessExecutor(source);
            var policy = new ObservedPolicy(new ReleaseAuthorizationPolicy(
                new ReleaseMemoryStore(Path.Combine(directory, "memory.json"))));
            var registry = new UserAuthorizationRegistry();
            var executors = new CredentialAccessExecutorRegistry();
            executors.Add<GitHubCredentialAccessRequest, GitHubCredentialAccessResult>(executor);
            await using var broker = new AccessBroker(policy, executors, new ProviderAcquisitionCoordinator(), registry);
            var warm = broker.AcquireAsync(Request(CredentialSourceKind.GitHubCli), TestContext.Current.CancellationToken);
            await ApproveCli();
            await using var initial = Assert.IsType<AccessSucceeded<GitHubCredentialAccessResult>>(
                await warm.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Result;
            if (retireCachedGeneration)
            {
                var cached = Assert.Single(await executor.ListAsync(TestContext.Current.CancellationToken));
                await executor.DeleteAsync(cached.Identifier, TestContext.Current.CancellationToken);
            }
            var request = Request(null);
            request = request with
            {
                Credential = request.Credential with { AccountIdentifier = explicitPin ? accountA : null },
            };
            var cli = request.Sources.Single(choice => choice.Kind == CredentialSourceKind.GitHubCli).Identifier;
            var before = await executor.InspectAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal(accountA, before.Credential.AccountIdentifier);
            Assert.Equal(accountA, before.AcquisitionKeys[cli].Account);
            Assert.Equal(!retireCachedGeneration, before.CachedGenerations.ContainsKey(cli));
            ReleasePolicyRequest? recoveryPolicyRequest = null;
            policy.AfterCommit = (decision, _, _) =>
            {
                recoveryPolicyRequest = decision.Request;
                return ValueTask.CompletedTask;
            };
            var pending = broker.AcquireAsync(request, TestContext.Current.CancellationToken);
            Assert.False(pending.IsCompleted);
            source.HasEnvironment = true;
            var after = await executor.InspectAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal(explicitPin ? accountA : null, after.Credential.AccountIdentifier);
            Assert.Equal(before.Credential with { AccountIdentifier = null },
                after.Credential with { AccountIdentifier = null });
            if (retireCachedGeneration)
            {
                Assert.False(after.CachedGenerations.ContainsKey(cli));
            }
            else
            {
                Assert.Equal(before.CachedGenerations[cli], after.CachedGenerations[cli]);
            }
            Assert.Equal(before.AcquisitionKeys[cli], after.AcquisitionKeys[cli]);
            await broker.RefreshPendingSourcesAsync(TestContext.Current.CancellationToken);
            await ApproveCli();
            var outcome = await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.True(outcome is AccessSucceeded<GitHubCredentialAccessResult>,
                $"Expected selected CLI recovery. Actual: {outcome}; policy committed: {recoveryPolicyRequest is not null}.");
            await using var recovered = Assert.IsType<AccessSucceeded<GitHubCredentialAccessResult>>(outcome).Result;
            Assert.Equal(accountA, recoveryPolicyRequest!.Credential.AccountIdentifier);
            Assert.Equal(retireCachedGeneration ? 2 : 1, source.Acquisitions.Count);
            Assert.All(source.Acquisitions, kind => Assert.Equal(CredentialSourceKind.GitHubCli, kind));
            Assert.Empty(await policy.ListAsync(TestContext.Current.CancellationToken));

            Task ApproveCli()
            {
                var current = registry.GetSnapshot().Single(row => row.State == UserAuthorizationState.Pending);
                return registry.ActAsync(new ApplyUserAuthorizationAction
                {
                    RequestIdentifier = current.Identifier,
                    ExpectedRevision = current.Revision,
                    Source = current.SourceOptions.Single(choice => choice.Kind == CredentialSourceKind.GitHubCli).Identifier,
                    Memory = current.MemoryOptions.Single(option => option.Scope == ReleaseMemoryScopeKind.AllowOnce).Identifier,
                }, TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                MainTestStorage.RequestCleanup(directory);
            }
        }
    }

    [Theory]
    [InlineData(ReleaseMemoryScopeKind.ExactUse, 0)]
    [InlineData(ReleaseMemoryScopeKind.AllUses, 0)]
    [InlineData(ReleaseMemoryScopeKind.ExactUse, 1)]
    [InlineData(ReleaseMemoryScopeKind.AllUses, 1)]
    [InlineData(ReleaseMemoryScopeKind.ExactUse, 2)]
    [InlineData(ReleaseMemoryScopeKind.AllUses, 2)]
    [InlineData(ReleaseMemoryScopeKind.ExactUse, 3)]
    [InlineData(ReleaseMemoryScopeKind.AllUses, 3)]
    public async Task MissingEnvironment_CommitsOnlyItsOwnIdentityBeforeActualExecutorFails(
        ReleaseMemoryScopeKind scope, int identity)
    {
        var directory = MainTestStorage.Path("access-selected-github-source-tests");
        try
        {
            var accountA = CredentialIdentityFactory.CreateAccountIdentifier(CredentialProviderKind.GitHub, "environment-a");
            var accountB = CredentialIdentityFactory.CreateAccountIdentifier(CredentialProviderKind.GitHub, "cli-b");
            var source = new Source { Account = accountA };
            var executor = new GitHubCredentialAccessExecutor(source);
            var policy = new ObservedPolicy(new ReleaseAuthorizationPolicy(
                new ReleaseMemoryStore(Path.Combine(directory, "memory.json"))));
            var registry = new UserAuthorizationRegistry();
            var executors = new CredentialAccessExecutorRegistry();
            executors.Add<GitHubCredentialAccessRequest, GitHubCredentialAccessResult>(executor);
            await using var broker = new AccessBroker(policy, executors, new ProviderAcquisitionCoordinator(), registry);

            if (identity is 1 or 3)
            {
                await WarmAsync(CredentialSourceKind.Environment);
            }
            source.Account = accountB;
            await WarmAsync(CredentialSourceKind.GitHubCli);
            source.HasEnvironment = false;
            var request = Request(identity == 3 ? CredentialSourceKind.Environment : null);
            request = request with
            {
                Credential = request.Credential with { AccountIdentifier = identity == 2 ? accountA : null },
                Use = request.Use with { MemoryScopes = [scope, ReleaseMemoryScopeKind.AllowOnce] },
            };
            var environment = request.Sources.Single(choice => choice.Kind == CredentialSourceKind.Environment).Identifier;
            var expected = identity == 0 ? null : accountA;
            var inspected = await executor.InspectAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal(identity is 2 or 3 ? accountA : accountB, inspected.Credential.AccountIdentifier);
            Assert.Equal(CredentialSourceUsability.Missing,
                inspected.Sources.Single(choice => choice.Identifier == environment).Usability);
            Assert.Equal(expected, inspected.AcquisitionKeys[environment].Account);
            Assert.False(inspected.CachedGenerations.ContainsKey(environment));
            Assert.Empty(await policy.ListAsync(TestContext.Current.CancellationToken));

            var committed = new TaskCompletionSource<(ReleasePolicyDecision Decision, ReleaseAuthorization Authorization)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var failProvider = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            policy.AfterCommit = async (decision, authorization, token) =>
            {
                committed.TrySetResult((decision, authorization));
                await failProvider.Task.WaitAsync(token);
            };
            var callsBefore = source.Acquisitions.Count;
            var pending = broker.AcquireAsync(request, TestContext.Current.CancellationToken);
            var row = registry.GetSnapshot().Single(snapshot => snapshot.State == UserAuthorizationState.Pending);
            await registry.ActAsync(new ApplyUserAuthorizationAction
            {
                RequestIdentifier = row.Identifier,
                ExpectedRevision = row.Revision,
                Source = environment,
                Memory = row.MemoryOptions.Single(option => option.Scope == scope).Identifier,
            }, TestContext.Current.CancellationToken);
            var observed = await committed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(environment, observed.Decision.Request.SourceIdentifier);
            Assert.Equal(expected, observed.Decision.Request.Credential.AccountIdentifier);
            Assert.Equal(ReleaseAuthorizationValidation.Valid,
                await policy.ValidateAcquisitionAuthorizationAsync(observed.Authorization, observed.Decision.Request,
                    TestContext.Current.CancellationToken));
            var memories = await policy.ListAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain(memories, memory =>
                memory.SourceIdentifier == environment && memory.AccountIdentifier == accountB);
            if (expected is null)
            {
                Assert.Empty(memories);
                Assert.Equal(ReleaseAuthorizationValidation.IdentityMismatch, await policy.ValidateAsync(
                    observed.Authorization.Identifier, observed.Decision.Request, TestContext.Current.CancellationToken));
            }
            else
            {
                var memory = Assert.Single(memories);
                Assert.Equal(environment, memory.SourceIdentifier);
                Assert.Equal(accountA, memory.AccountIdentifier);
                Assert.Equal(scope, memory.Scope);
            }
            Assert.False(pending.IsCompleted);
            Assert.Equal(callsBefore, source.Acquisitions.Count);
            failProvider.TrySetResult();
            Assert.IsType<AccessReacquisitionRequired<GitHubCredentialAccessResult>>(
                await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Equal(callsBefore, source.Acquisitions.Count);
            Assert.Equal(expected is null ? 0 : 1, (await policy.ListAsync(TestContext.Current.CancellationToken)).Count);

            async Task WarmAsync(CredentialSourceKind kind)
            {
                var warm = broker.AcquireAsync(Request(kind), TestContext.Current.CancellationToken);
                var warmRow = registry.GetSnapshot().Single(snapshot => snapshot.State == UserAuthorizationState.Pending);
                await registry.ActAsync(new ApplyUserAuthorizationAction
                {
                    RequestIdentifier = warmRow.Identifier,
                    ExpectedRevision = warmRow.Revision,
                    Source = warmRow.SelectedSource,
                    Memory = warmRow.MemoryOptions.Single(option => option.Scope == ReleaseMemoryScopeKind.AllowOnce).Identifier,
                }, TestContext.Current.CancellationToken);
                await using var warmed = Assert.IsType<AccessSucceeded<GitHubCredentialAccessResult>>(
                    await warm.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Result;
            }
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                MainTestStorage.RequestCleanup(directory);
            }
        }
    }

    private static GitHubCredentialAccessRequest Request(CredentialSourceKind? source) =>
        GitHubCredentialAccessRequest.Create(
            GitHubCredentialPurpose.Repository,
            new AccessRequestor
            {
                Identifier = CredentialIdentityFactory.CreateRequestorIdentifier(AccessRequestorKind.Application, "selected-source-tests"),
                Kind = AccessRequestorKind.Application,
                SafeDisplayName = "Application",
            }, new CredentialUseLineage(), "read", source: source);

    private sealed class Source : IGitHubCredentialAccessSource
    {
        public bool HasEnvironment { get; set; } = true;
        public required CredentialAccountIdentifier Account { get; set; }
        public List<CredentialSourceKind> Acquisitions { get; } = [];
        public int RememberedReads { get; private set; }
        public bool MissingCli { get; init; }
        public DateTimeOffset? RememberedExpiry { get; init; }
        public Func<ValueTask>? BeforeRead { get; set; }
        public Func<ValueTask>? BeforeAcquire { get; init; }
        public bool EnvironmentExists() => this.HasEnvironment;

        public async ValueTask<GitHubCredentialMaterial?> ReadExistingCliAsync(CancellationToken cancellationToken)
        {
            this.RememberedReads++;
            if (this.BeforeRead is { } beforeRead) { await beforeRead(); }
            return this.MissingCli ? null : new()
            {
                Account = this.Account,
                Material = "deterministic-test-material".ToCharArray(),
                ExpiresOn = this.RememberedExpiry,
            };
        }

        public async ValueTask<GitHubCredentialMaterial?> AcquireAsync(
            CredentialSourceKind source,
            ProviderInteractionPermit permit,
            ProviderAcquisitionKey key,
            CancellationToken cancellationToken)
        {
            Assert.True(permit.AuthorizesProvider(CredentialExecutorKind.GitHub, key));
            this.Acquisitions.Add(source);
            if (this.BeforeAcquire is { } beforeAcquire) { await beforeAcquire(); }
            return this.MissingCli && source == CredentialSourceKind.GitHubCli ? null : new()
            {
                Account = this.Account,
                Material = "deterministic-test-material".ToCharArray(),
            };
        }
    }

    private sealed class ObservedPolicy(ReleaseAuthorizationPolicy policy)
        : IReleaseAuthorizationPolicy, IProviderAcquisitionAuthorizationPolicy, IAsyncDisposable
    {
        public Func<ReleasePolicyDecision, ReleaseAuthorization, CancellationToken, ValueTask>? AfterCommit { get; set; }
        public ValueTask<ReleasePolicyEvaluation> EvaluateAsync(ReleasePolicyRequest request, CancellationToken cancellationToken = default) =>
            policy.EvaluateAsync(request, cancellationToken);
        public async ValueTask<ReleaseAuthorization> CommitAsync(ReleasePolicyDecision decision, CancellationToken cancellationToken = default)
        {
            var authorization = await policy.CommitAsync(decision, cancellationToken);
            if (this.AfterCommit is { } afterCommit)
            {
                await afterCommit(decision, authorization, cancellationToken);
            }
            return authorization;
        }
        public ValueTask<ReleaseAuthorizationValidation> ValidateAsync(
            ReleaseAuthorizationIdentifier identifier, ReleasePolicyRequest request, CancellationToken cancellationToken = default) =>
            policy.ValidateAsync(identifier, request, cancellationToken);
        public ValueTask<ReleaseAuthorizationValidation> ValidateAcquisitionAuthorizationAsync(
            ReleaseAuthorization authorization, ReleasePolicyRequest request, CancellationToken cancellationToken) =>
            ((IProviderAcquisitionAuthorizationPolicy)policy).ValidateAcquisitionAuthorizationAsync(authorization, request, cancellationToken);
        public ValueTask FinalizeCredentialIdentityAsync(
            ReleaseAuthorizationIdentifier identifier, ResolvedCredentialIdentity identity, CancellationToken cancellationToken = default) =>
            policy.FinalizeCredentialIdentityAsync(identifier, identity, cancellationToken);
        public ValueTask<IReadOnlyList<ReleaseMemoryDescriptor>> ListAsync(CancellationToken cancellationToken = default) =>
            policy.ListAsync(cancellationToken);
        public ValueTask ForgetAsync(ReleaseMemoryIdentifier identifier, CancellationToken cancellationToken = default) =>
            policy.ForgetAsync(identifier, cancellationToken);
        public ValueTask DisposeAsync() => policy.DisposeAsync();
    }
}
