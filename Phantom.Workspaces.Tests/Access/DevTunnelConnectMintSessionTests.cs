using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.DevTunnels.Contracts;
using Microsoft.DevTunnels.Management;
using Moq;
using Phantom.Workspaces.Llm.Auth;
using Phantom.Workspaces.Llm.Mcp;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Llm.Interfaces.Access.Execution;
using Phantom.Workspaces.Llm.Interfaces.Authorization;
using Phantom.Workspaces.Services.Access;
using Phantom.Workspaces.Services.Authorization;
using Phantom.Workspaces.Services.DevTunnel;
using Phantom.Workspaces.Services.Mcp;

namespace Phantom.Workspaces.Tests.Access;

public sealed class DevTunnelConnectMintSessionTests
{
    [Fact]
    public async Task ConnectMint_PerformWaitsForActualAuthorizationRowPublication()
    {
        await using var fixture = new Fixture();
        var perform = fixture.PerformAsync();
        Assert.False(perform.IsCompleted);
        Assert.Empty(fixture.Registry.GetSnapshot());
        Assert.Equal(0, fixture.Source.Acquisitions);
        Assert.Equal(0, fixture.ManagementCalls);

        var pending = fixture.Broker.AcquireAsync(fixture.Request, TestContext.Current.CancellationToken);
        await perform.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await using var result = Assert.IsType<AccessSucceeded<DevTunnelConnectCredentialAccessResult>>(
            await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Result;
        Assert.NotNull(result.ConnectToken);
        Assert.Equal(1, fixture.Source.Acquisitions);
        Assert.Equal(1, fixture.ManagementCalls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ConnectMint_NullOrUnboundParentCannotReachPrivateProvider(bool nullContext, bool bindExecution)
    {
        await using var fixture = new Fixture();
        var source = Assert.Single(fixture.Request.IdentityRoute.Sources);
        var policy = new ReleasePolicyRequest
        {
            RequestIdentifier = new() { Value = Guid.NewGuid() },
            RequestGeneration = 1,
            Credential = fixture.Request.Credential,
            SourceIdentifier = DevTunnelConnectCredentialAccessRequest.CreateSource(source).Identifier,
            RequestorIdentifier = fixture.Request.Requestor.Identifier,
            Use = fixture.Request.Use,
        };
        var generation = Guid.NewGuid();
        var key = new ProviderAcquisitionKey
        {
            Configuration = policy.Credential.LogicalIdentifier,
            Source = policy.SourceIdentifier,
            Account = policy.Credential.AccountIdentifier,
            Protocol = ProviderProtocolKind.TunnelConnect,
        };
        var context = new UnboundExecutionContext(policy, generation, fixture.Request.Requestor);
        var permit = new ProviderInteractionPermit(policy.RequestIdentifier, policy.RequestGeneration,
            CredentialExecutorKind.DevTunnelConnect, generation, key, () => true);
        if (bindExecution)
        {
            permit = permit.BindExecution(() => true, TestContext.Current.CancellationToken);
        }
        Assert.IsType<DevTunnelConnectMintDenied>(await fixture.Session.MintAsync(
            fixture.Request, source, nullContext ? null! : context, key, permit,
            TestContext.Current.CancellationToken));
        Assert.Equal(0, fixture.Source.Acquisitions);
        Assert.Equal(0, fixture.ManagementCalls);
    }

    [Fact]
    public async Task ConnectMint_PreservesApprovedKnownAccountWhenPrivateIdentityMustBeReacquired()
    {
        await using var fixture = new Fixture();
        var identityRequest = DevTunnelIdentityCredentialAccessRequest.Create(fixture.Request.IdentityRoute,
            fixture.Request.Requestor, fixture.Request.Use with
            {
                MemoryScopes = [ReleaseMemoryScopeKind.AllowOnce, ReleaseMemoryScopeKind.AllUses],
            });
        var warming = fixture.Broker.AcquireAsync(identityRequest, TestContext.Current.CancellationToken);
        await fixture.ApproveUntilCompletedAsync(warming);
        await using var identity = Assert.IsType<AccessSucceeded<DevTunnelIdentityCredentialAccessResult>>(await warming).Result;
        var identityLease = Assert.IsType<SensitiveValueLease>(identity.AccessToken);
        fixture.BeforeMint = async (key, cancellationToken) =>
        {
            Assert.Equal(fixture.Source.Account, key.Account);
            await fixture.GitHub.GetGenerationCache(
                Assert.Single(fixture.Request.IdentityRoute.Sources).Identifier)
                .InvalidateGenerationAsync(identityLease.MaterialGeneration, cancellationToken);
        };
        var pending = fixture.Broker.AcquireAsync(fixture.Request, TestContext.Current.CancellationToken);
        await fixture.PerformAsync();
        await using var connected = Assert.IsType<AccessSucceeded<DevTunnelConnectCredentialAccessResult>>(
            await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Result;
        Assert.Equal(2, fixture.Source.Acquisitions);
        Assert.Equal(fixture.Source.Account,
            Assert.IsType<ProviderAcquisitionKey>(fixture.Source.LastAcquisitionKey).Account);
        Assert.Equal(1, fixture.ManagementCalls);
    }

    [Fact]
    public async Task ConnectMint_FixturePolicyIsExternalAndRetainedUntilActualOutcome()
    {
        string policyPath;
        await using (var fixture = new Fixture())
        {
            policyPath = fixture.PolicyPath;
            Assert.StartsWith(Phantom.Workspaces.Testing.Storage.TestStorageBroker.Shared.BaseDirectory + Path.DirectorySeparatorChar,
                Path.GetFullPath(policyPath));
            var request = DevTunnelIdentityCredentialAccessRequest.Create(fixture.Request.IdentityRoute,
                fixture.Request.Requestor, fixture.Request.Use with
                {
                    MemoryScopes = [ReleaseMemoryScopeKind.AllowOnce, ReleaseMemoryScopeKind.AllUses],
                });
            var pending = fixture.Broker.AcquireAsync(request, TestContext.Current.CancellationToken);
            await fixture.ApproveUntilCompletedAsync(pending);
            await using var identity = Assert.IsType<AccessSucceeded<DevTunnelIdentityCredentialAccessResult>>(await pending).Result;
            Assert.True(File.Exists(policyPath));
        }
        Assert.True(File.Exists(policyPath));
        using var readable = new FileStream(policyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExportedManagementIdentity_401InvalidatesExactGeneration_AndReplaysOnlyOnce(
        bool rejectAgain, bool cancelAfterReplay)
    {
        await using var fixture = new Fixture();
        var presentationScope = AccessPresentationScope.Bootstrap;
        var identityRequest = DevTunnelIdentityCredentialAccessRequest.Create(fixture.Request.IdentityRoute,
            fixture.Request.Requestor, fixture.Request.Use with
            {
                MemoryScopes = [ReleaseMemoryScopeKind.AllowOnce, ReleaseMemoryScopeKind.AllUses],
            }, AccessPresentationScope.Bootstrap);
        var initial = fixture.Broker.AcquireAsync(identityRequest, TestContext.Current.CancellationToken);
        await fixture.ApproveUntilCompletedAsync(initial);
        await using var first = Assert.IsType<AccessSucceeded<DevTunnelIdentityCredentialAccessResult>>(await initial).Result;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var replayContent = new TrackedContent();
        var sends = 0;
        using var client = new HttpClient(new DevTunnelManagementAuthenticationHandler(
            fixture.Broker, identityRequest, new ManagementHandler(async (message, token) =>
            {
                Assert.Equal("github", message.Headers.Authorization!.Scheme);
                Assert.Equal(sends == 0 ? "management identity only" : "renewed management identity",
                    message.Headers.Authorization.Parameter);
                Assert.Equal("buffered request", await message.Content!.ReadAsStringAsync(token));
                var response = new HttpResponseMessage(++sends == 1 || rejectAgain ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
                fixture.Source.Material = "renewed management identity";
                presentationScope = AccessPresentationScope.Runtime;
                if (sends == 2)
                {
                    response.Content = replayContent;
                    if (cancelAfterReplay)
                    {
                        cancellation.Cancel();
                    }
                }
                return response;
            }), () => presentationScope));
        var sending = client.PostAsync("https://global.rel.tunnels.api.visualstudio.com/tunnels",
            new StringContent("buffered request"), cancellation.Token);
        var renewal = await fixture.WaitForActionAsync(TestContext.Current.CancellationToken);
        Assert.False(sending.IsCompleted);
        Assert.False(renewal.IsBootstrapBlocking);
        Assert.Equal(1, sends);
        Assert.Empty(await fixture.GitHub.InspectCachedGenerationsAsync(TestContext.Current.CancellationToken));
        await fixture.ApplyRememberedAsync(renewal);
        if (cancelAfterReplay)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.ApproveUntilCompletedAsync(sending));
            Assert.Equal(2, sends);
            Assert.Equal(2, fixture.Source.Acquisitions);
            Assert.Equal(0, fixture.Source.RememberedReads);
            Assert.True(replayContent.Disposed);
            return;
        }
        await fixture.ApproveUntilCompletedAsync(sending);
        using var response = await sending;
        Assert.Equal(rejectAgain ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, sends);
        Assert.Equal(2, fixture.Source.Acquisitions);
        Assert.Equal(0, fixture.Source.RememberedReads);
        Assert.Equal(rejectAgain ? CredentialGenerationInvalidationOutcome.Missing :
                CredentialGenerationInvalidationOutcome.NoLongerCurrent,
            await first.InvalidateRejectedGenerationAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExportedManagementIdentity_StaleInFlight401CannotInvalidateRotatedIdentity()
    {
        await using var fixture = new Fixture();
        var identityRequest = DevTunnelIdentityCredentialAccessRequest.Create(
            fixture.Request.IdentityRoute, fixture.Request.Requestor,
            fixture.Request.Use with
            {
                MemoryScopes = [ReleaseMemoryScopeKind.AllowOnce, ReleaseMemoryScopeKind.AllUses],
            }, AccessPresentationScope.Runtime);
        var initial = fixture.Broker.AcquireAsync(identityRequest, TestContext.Current.CancellationToken);
        await fixture.ApproveUntilCompletedAsync(initial);
        await using var first = Assert.IsType<AccessSucceeded<DevTunnelIdentityCredentialAccessResult>>(await initial).Result;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rejectedContent = new TrackedContent();
        var sends = 0;
        var observedBroker = new ObservedHttpAccessBroker(fixture.Broker);
        using var client = new HttpClient(new DevTunnelManagementAuthenticationHandler(
            observedBroker, identityRequest, new ManagementHandler(async (_, token) =>
            {
                sends++;
                entered.SetResult();
                await release.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = rejectedContent };
            }), () => AccessPresentationScope.Runtime));
        var sending = client.GetAsync(
            "https://global.rel.tunnels.api.visualstudio.com/tunnels", TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        DevTunnelIdentityCredentialAccessResult replacement;
        try
        {
            Assert.Equal(CredentialGenerationInvalidationOutcome.Invalidated,
                await first.InvalidateRejectedGenerationAsync(TestContext.Current.CancellationToken));
            fixture.Source.Material = "rotated management identity";
            var rotating = fixture.Broker.AcquireAsync(identityRequest, TestContext.Current.CancellationToken);
            await fixture.ApproveUntilCompletedAsync(rotating);
            replacement = Assert.IsType<AccessSucceeded<DevTunnelIdentityCredentialAccessResult>>(await rotating).Result;
        }
        finally
        {
            release.TrySetResult();
        }
        await using var ownedReplacement = replacement;
        var exception = await Assert.ThrowsAsync<DevTunnelCredentialAccessException>(() => sending);
        Assert.Equal(AccessErrorCode.InvalidGeneration, exception.ErrorCode);
        Assert.Equal(1, sends);
        Assert.Equal(2, fixture.Source.Acquisitions);
        Assert.Equal(0, fixture.Source.RememberedReads);
        Assert.True(rejectedContent.Disposed);
        var rejected = Assert.IsType<DevTunnelIdentityCredentialAccessResult>(Assert.Single(observedBroker.AcquiredResults));
        Assert.NotSame(first, rejected);
        Assert.Equal(AccessErrorCode.Disposed, Assert.IsType<SensitiveValueUseFailed<int>>(
            await rejected.AccessToken!.UseAsync<int>(
                (_, _) => throw new InvalidOperationException("The rejected HTTP identity must be disposed."),
                TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal(CredentialGenerationInvalidationOutcome.NoLongerCurrent,
            await first.InvalidateRejectedGenerationAsync(TestContext.Current.CancellationToken));
        Assert.NotEqual(first.AccessToken!.MaterialGeneration, replacement.AccessToken!.MaterialGeneration);
        Assert.Equal("rotated management identity", Assert.IsType<SensitiveValueUseSucceeded<string>>(
            await replacement.AccessToken!.UseAsync((material, _) => ValueTask.FromResult(material),
                TestContext.Current.CancellationToken)).Result);
    }

    private sealed class ManagementHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            callback(request, cancellationToken);
    }

    private sealed class TrackedContent() : StringContent("response")
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            this.Disposed |= disposing;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task ConnectMint_RealPrivateGitHubSessionWaitsForFinalRelease_AndPublishesOnlyConnectMaterial()
    {
        await using var fixture = new Fixture();
        var pending = fixture.Broker.AcquireAsync(fixture.Request, TestContext.Current.CancellationToken);
        Assert.Equal(0, fixture.Source.Acquisitions);
        Assert.Equal(0, fixture.ManagementCalls);
        await fixture.PerformAsync();
        await using var result = Assert.IsType<AccessSucceeded<DevTunnelConnectCredentialAccessResult>>(await pending).Result;

        Assert.Equal(1, fixture.Source.Acquisitions);
        Assert.Equal(1, fixture.ManagementCalls);
        Assert.Single(fixture.Registry.GetSnapshot());
        Assert.All(fixture.Source.LastMaterial!, character => Assert.Equal('\0', character));
        Assert.Equal(fixture.ConnectToken, Assert.IsType<SensitiveValueUseSucceeded<string>>(
            await result.ConnectToken!.UseAsync((material, _) => ValueTask.FromResult(material),
                TestContext.Current.CancellationToken)).Result);
        Assert.Equal(fixture.Source.Account, result.ConnectToken.AccountIdentifier);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConnectMint_RealPrivateGitHubSessionRejectsCallbackReturningAfterGroupCancellation(
        bool asynchronous, bool cleanupFails)
    {
        await using var fixture = new Fixture();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var callbackReturning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidOperationException("Management callback cleanup failed.");
        fixture.AsynchronousManagementCleanup = asynchronous;
        fixture.ManagementCleanupFailure = cleanupFails ? cleanupFailure : null;
        fixture.BeforeManagementReturn = async callbackCancellation =>
        {
            var groupCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = callbackCancellation.Register(() => groupCancelled.TrySetResult());
            cancellation.Cancel();
            await groupCancelled.Task.WaitAsync(TestContext.Current.CancellationToken);
            callbackReturning.SetResult();
        };
        var pending = fixture.Broker.AcquireAsync(fixture.Request, cancellation.Token);
        await fixture.PerformAsync();
        await callbackReturning.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.IsType<AccessCancelled<DevTunnelConnectCredentialAccessResult>>(await pending);
        var error = await fixture.MintCompleted.Task.WaitAsync(TestContext.Current.CancellationToken);
        if (cleanupFails)
        {
            Assert.Same(cleanupFailure, error);
        }
        else
        {
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        }
        var rejected = Assert.IsAssignableFrom<TrackedManagementSucceeded>(fixture.LastManagementResult);
        Assert.Equal(asynchronous ? 1 : 0, (rejected as AsyncTrackedManagementSucceeded)?.AsyncDisposals ?? 0);
        Assert.Equal(asynchronous ? 0 : 1, rejected.SyncDisposals);
        Assert.All(rejected.Material, character => Assert.Equal('\0', character));
        Assert.Equal(1, fixture.Source.Acquisitions);
        Assert.Equal(1, fixture.ManagementCalls);
        Assert.Equal(1, fixture.ManagementDisposals);
        Assert.All(fixture.Source.LastMaterial!, character => Assert.Equal('\0', character));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectMint_RealPrivateGitHubSessionSuccessKeepsCallerOwnership(bool asynchronous)
    {
        await using var fixture = new Fixture { AsynchronousManagementCleanup = asynchronous };
        var pending = fixture.Broker.AcquireAsync(fixture.Request, TestContext.Current.CancellationToken);
        await fixture.PerformAsync();
        await using var result = Assert.IsType<AccessSucceeded<DevTunnelConnectCredentialAccessResult>>(await pending).Result;
        Assert.Null(await fixture.MintCompleted.Task.WaitAsync(TestContext.Current.CancellationToken));
        var transferred = Assert.IsAssignableFrom<TrackedManagementSucceeded>(fixture.LastManagementResult);
        Assert.Equal(0, (transferred as AsyncTrackedManagementSucceeded)?.AsyncDisposals ?? 0);
        Assert.Equal(1, transferred.SyncDisposals);
        Assert.All(transferred.Material, character => Assert.Equal('\0', character));
        Assert.Equal(fixture.ConnectToken, Assert.IsType<SensitiveValueUseSucceeded<string>>(
            await result.ConnectToken!.UseAsync((material, _) => ValueTask.FromResult(material),
                TestContext.Current.CancellationToken)).Result);
        Assert.Equal(1, fixture.ManagementCalls);
        Assert.Equal(1, fixture.ManagementDisposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectMint_Management401InvalidatesExactPrivateIdentity_AndRequiresExplicitRetry(bool rejectAgain)
    {
        await using var fixture = new Fixture();
        fixture.RejectionsRemaining = rejectAgain ? 2 : 1;
        var pending = fixture.Broker.AcquireAsync(fixture.Request, TestContext.Current.CancellationToken);
        var renewal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Registry.Changed += (_, _) =>
        {
            if (fixture.Registry.GetSnapshot().Any(row => row.State == UserAuthorizationState.RenewalNeeded))
            {
                renewal.TrySetResult();
            }
        };
        await fixture.PerformAsync();
        await renewal.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, fixture.Source.Acquisitions);
        Assert.Equal(1, fixture.ManagementCalls);
        Assert.Empty(await fixture.GitHub.InspectCachedGenerationsAsync(TestContext.Current.CancellationToken));
        Assert.Single(fixture.Registry.GetSnapshot());

        await fixture.PerformAsync();
        var outcome = await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        if (rejectAgain)
        {
            Assert.False(Assert.IsType<AccessFailed<DevTunnelConnectCredentialAccessResult>>(outcome).CanRetry);
        }
        else
        {
            await using var result = Assert.IsType<AccessSucceeded<DevTunnelConnectCredentialAccessResult>>(outcome).Result;
            Assert.NotNull(result.ConnectToken);
        }
        Assert.Equal(2, fixture.Source.Acquisitions);
        Assert.Equal(2, fixture.ManagementCalls);
    }

    private sealed class UnboundExecutionContext(
        ReleasePolicyRequest policy,
        Guid generation,
        AccessRequestor requestor) : ICredentialExecutionContext
    {
        public UserAuthorizationRequestIdentifier RequestIdentifier => policy.RequestIdentifier;
        public long Revision => policy.RequestGeneration;
        public Guid AcquisitionGeneration => generation;
        public AccessRequestor Requestor => requestor;
        public CredentialUseDescriptor Use => policy.Use;
        public AccessPresentationScope PresentationScope => AccessPresentationScope.Runtime;
        public ReleasePolicyRequest PolicyRequest => policy;
        public IReleaseAuthorizationPolicy Policy => throw new InvalidOperationException("Unbound parent cannot access policy.");

        public ValueTask<AccessOutcome<TResult>> AcquireDependencyAsync<TResult>(
            AccessRequest<TResult> request,
            CancellationToken cancellationToken) where TResult : IAccessResult =>
            throw new InvalidOperationException("Unbound parent cannot acquire a dependency.");

        public ValueTask<ProviderAcquisitionOutcome> ExecuteProviderAcquisitionAsync(
            IProviderAcquisitionOperation operation,
            ProviderInteractionPermit permit,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unbound parent cannot execute provider work.");

        public ValueTask<ProviderAcquisitionOutcome> ExecutePrivateProviderDependencyAsync(
            IProviderAcquisitionOperation operation,
            ProviderInteractionPermit parentGenerationPermit,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unbound parent cannot execute private provider work.");

        public ICredentialLeaseContext CreateLeaseContext(ICredentialGenerationValidator generationValidator) =>
            throw new InvalidOperationException("Unbound parent cannot create a lease.");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string directory = MainTestStorage.Path("access-tunnel-mint-tests");
        private readonly EntraCredentialAccessExecutor entra = new();
        private readonly OAuthCredentialAccessExecutor oauth = new(
            new OAuthProviderRegistry(new Phantom.Workspaces.Llm.Secrets.NullPlatformSecretStore()),
            new Mock<ISystemBrowserLauncher>().Object);
        public Fixture()
        {
            this.ConnectToken = "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(
                    $"{{\"exp\":{DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()}}}"))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".signature";
            this.GitHub = new GitHubCredentialAccessExecutor(this.Source);
            var managementApi = new DevTunnelConnectManagementApi(header =>
            {
                Assert.Equal("github", header.Scheme);
                Assert.Equal("management identity only", header.Parameter);
                var tunnel = new Tunnel
                {
                    TunnelId = "selected",
                    ClusterId = "euw",
                    Labels = [DevTunnelNaming.WorkspacesMarkerLabel, "selected tunnel"],
                    Ports = [new TunnelPort { PortNumber = 8080 }],
                    AccessTokens = new Dictionary<string, string> { [TunnelAccessScopes.Connect] = this.ConnectToken },
                };
                var client = new Mock<ITunnelManagementClient>(MockBehavior.Strict);
                client.Setup(value => value.DisposeAsync()).Returns(this.DisposeManagementAsync);
                client.Setup(value => value.ListTunnelsAsync(null, null, It.IsAny<TunnelRequestOptions>(), true,
                    It.IsAny<CancellationToken>())).ReturnsAsync([tunnel]);
                client.Setup(value => value.GetTunnelAsync(tunnel, It.IsAny<TunnelRequestOptions>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        this.ManagementCalls++;
                        if (this.RejectionsRemaining-- > 0)
                        {
                            throw new HttpRequestException("unsafe service response", null, HttpStatusCode.Unauthorized);
                        }
                        return Task.FromResult<Tunnel?>(tunnel);
                    });
                return client.Object;
            });
            this.Session = new DevTunnelConnectMintSession(this.GitHub, this.entra, this.oauth,
                new TrackingManagementApi(this, managementApi));
            var executor = new DevTunnelConnectCredentialAccessExecutor(new InterceptingSession(this), this.Registry);
            var executors = new CredentialAccessExecutorRegistry();
            executors.Add<GitHubCredentialAccessRequest, GitHubCredentialAccessResult>(this.GitHub);
            executors.Add<EntraCredentialAccessRequest, EntraCredentialAccessResult>(this.entra);
            executors.Add<OAuthCredentialAccessRequest, OAuthCredentialAccessResult>(this.oauth);
            executors.Add<DevTunnelIdentityCredentialAccessRequest, DevTunnelIdentityCredentialAccessResult>(
                new DevTunnelIdentityCredentialAccessExecutor(this.GitHub, this.entra, this.oauth));
            executors.Add<DevTunnelConnectCredentialAccessRequest, DevTunnelConnectCredentialAccessResult>(executor);
            this.Broker = new AccessBroker(new ReleaseAuthorizationPolicy(new ReleaseMemoryStore(this.PolicyPath)),
                executors, new ProviderAcquisitionCoordinator(), this.Registry);
            var template = ReleaseAuthorizationContractTests.Request();
            var requestor = new AccessRequestor
            {
                Identifier = template.RequestorIdentifier,
                Kind = AccessRequestorKind.Application,
                SafeDisplayName = "Tunnel",
            };
            var identity = GitHubCredentialAccessRequest.Create(GitHubCredentialPurpose.DevTunnelIdentity,
                requestor, template.Use.Lineage, "management", source: CredentialSourceKind.GitHubCli);
            this.Request = DevTunnelConnectCredentialAccessRequest.Create(new DevTunnelAccessDescriptor
            {
                Access = DevTunnelAccessKind.Private,
                Name = "selected tunnel",
                Endpoint = new Uri("https://selected-8080.euw.devtunnels.ms/"),
            }, new GitHubDevTunnelIdentityRoute { Credential = identity }, requestor,
                template.Use with { Kind = CredentialUseKind.Tunnel, MemoryScopes = [ReleaseMemoryScopeKind.AllowOnce] });
        }

        public string ConnectToken { get; }
        public string PolicyPath => Path.Combine(this.directory, "release-memory.json");
        public Source Source { get; } = new();
        public GitHubCredentialAccessExecutor GitHub { get; }
        public DevTunnelConnectMintSession Session { get; }
        public Func<ProviderAcquisitionKey, CancellationToken, ValueTask>? BeforeMint { get; set; }
        public Func<CancellationToken, ValueTask>? BeforeManagementReturn { get; set; }
        public bool AsynchronousManagementCleanup { get; set; }
        public Exception? ManagementCleanupFailure { get; set; }
        public TrackedManagementSucceeded? LastManagementResult { get; set; }
        public TaskCompletionSource<Exception?> MintCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public UserAuthorizationRegistry Registry { get; } = new();
        public AccessBroker Broker { get; }
        public DevTunnelConnectCredentialAccessRequest Request { get; }
        public int ManagementCalls { get; private set; }
        public int ManagementDisposals { get; private set; }
        public int RejectionsRemaining { get; set; }

        private ValueTask DisposeManagementAsync()
        {
            this.ManagementDisposals++;
            return ValueTask.CompletedTask;
        }

        public async Task<UserAuthorizationSnapshot> WaitForActionAsync(CancellationToken cancellationToken)
        {
            var ready = new TaskCompletionSource<UserAuthorizationSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Find()
            {
                var row = this.Registry.GetSnapshot().LastOrDefault(row =>
                    row.State is UserAuthorizationState.Pending or UserAuthorizationState.RenewalNeeded);
                if (row is not null)
                {
                    ready.TrySetResult(row);
                }
            }
            EventHandler<UserAuthorizationChangedEventArgs> changed = (_, _) => Find();
            this.Registry.Changed += changed;
            try
            {
                Find();
                return await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            finally
            {
                this.Registry.Changed -= changed;
            }
        }

        public Task ApplyRememberedAsync(UserAuthorizationSnapshot row) =>
            this.Registry.ActAsync(new ApplyUserAuthorizationAction
            {
                RequestIdentifier = row.Identifier,
                ExpectedRevision = row.Revision,
                Memory = row.MemoryOptions.Single(option => option.Scope == ReleaseMemoryScopeKind.AllUses).Identifier,
                Source = row.SelectedSource,
            }, TestContext.Current.CancellationToken);

        public async Task ApproveUntilCompletedAsync(Task operation)
        {
            for (var approvals = 0; approvals < 4 && !operation.IsCompleted; approvals++)
            {
                using var stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                var next = this.WaitForActionAsync(stopWaiting.Token);
                if (await Task.WhenAny(operation, next).WaitAsync(TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken) == operation)
                {
                    await stopWaiting.CancelAsync();
                    try { await next; } catch (OperationCanceledException) { }
                    break;
                }
                await this.ApplyRememberedAsync(await next);
            }
            await operation.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        public async Task PerformAsync()
        {
            await this.WaitForActionAsync(TestContext.Current.CancellationToken);
            var row = Assert.Single(this.Registry.GetSnapshot(), value =>
                value.State is UserAuthorizationState.Pending or UserAuthorizationState.RenewalNeeded);
            await this.Registry.ActAsync(new ApplyUserAuthorizationAction
            {
                RequestIdentifier = row.Identifier,
                ExpectedRevision = row.Revision,
                Memory = row.SelectedMemory,
                Source = row.SelectedSource,
            }, TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await this.Broker.DisposeAsync();
            }
            finally
            {
                if (Directory.Exists(this.directory))
                {
                    MainTestStorage.RequestCleanup(this.directory);
                }
            }
        }
    }

    private sealed class InterceptingSession(Fixture fixture) : IDevTunnelConnectMintSession
    {
        public ValueTask DisposeAsync() => fixture.Session.DisposeAsync();

        public ValueTask<CredentialInspection> InspectIdentityAsync(
            DevTunnelIdentityRoute route, CancellationToken cancellationToken) =>
            fixture.Session.InspectIdentityAsync(route, cancellationToken);

        public async ValueTask<DevTunnelConnectMintOutcome> MintAsync(
            DevTunnelConnectCredentialAccessRequest request,
            CredentialSourceChoiceDescriptor identitySource,
            ICredentialExecutionContext context,
            ProviderAcquisitionKey parentAcquisitionKey,
            ProviderInteractionPermit parentGenerationPermit,
            CancellationToken cancellationToken)
        {
            if (fixture.BeforeMint is { } beforeMint)
            {
                await beforeMint(parentAcquisitionKey, cancellationToken);
            }
            try
            {
                var outcome = await fixture.Session.MintAsync(request, identitySource, context,
                    parentAcquisitionKey, parentGenerationPermit, cancellationToken);
                fixture.MintCompleted.TrySetResult(null);
                return outcome;
            }
            catch (Exception error)
            {
                fixture.MintCompleted.TrySetResult(error);
                throw;
            }
        }
    }

    private sealed class TrackingManagementApi(Fixture fixture, DevTunnelConnectManagementApi inner)
        : DevTunnelConnectManagementApi
    {
        internal override async ValueTask<DevTunnelConnectManagementOutcome> MintAsync(
            DevTunnelAccessDescriptor descriptor,
            DevTunnelIdentityScheme scheme,
            string identity,
            CancellationToken cancellationToken)
        {
            var outcome = await inner.MintAsync(descriptor, scheme, identity, cancellationToken);
            if (outcome is not DevTunnelConnectManagementSucceeded success)
            {
                return outcome;
            }
            // Keep the real API's material, while counting cleanup at the caller/provider boundary.
            TrackedManagementSucceeded tracked = fixture.AsynchronousManagementCleanup
                ? new AsyncTrackedManagementSucceeded
                {
                    Material = success.Material,
                    Endpoint = success.Endpoint,
                    ExpiresOn = success.ExpiresOn,
                    CleanupFailure = fixture.ManagementCleanupFailure,
                }
                : new TrackedManagementSucceeded
                {
                    Material = success.Material,
                    Endpoint = success.Endpoint,
                    ExpiresOn = success.ExpiresOn,
                    CleanupFailure = fixture.ManagementCleanupFailure,
                };
            fixture.LastManagementResult = tracked;
            if (fixture.BeforeManagementReturn is { } beforeReturn)
            {
                await beforeReturn(cancellationToken);
            }
            return tracked;
        }
    }

    private record TrackedManagementSucceeded : DevTunnelConnectManagementSucceeded, IDisposable
    {
        public int SyncDisposals { get; private set; }
        public Exception? CleanupFailure { get; init; }

        void IDisposable.Dispose()
        {
            this.SyncDisposals++;
            this.Dispose();
            if (this.CleanupFailure is { } error)
            {
                throw error;
            }
        }
    }

    private sealed record AsyncTrackedManagementSucceeded : TrackedManagementSucceeded, IAsyncDisposable
    {
        public int AsyncDisposals { get; private set; }

        public ValueTask DisposeAsync()
        {
            this.AsyncDisposals++;
            this.Dispose();
            if (this.CleanupFailure is { } error)
            {
                throw error;
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Source : IGitHubCredentialAccessSource
    {
        public int Acquisitions { get; private set; }
        public int RememberedReads { get; private set; }
        public string Material { get; set; } = "management identity only";
        public ProviderAcquisitionKey? LastAcquisitionKey { get; private set; }
        public char[]? LastMaterial { get; private set; }
        public CredentialAccountIdentifier Account { get; } =
            CredentialIdentityFactory.CreateAccountIdentifier(CredentialProviderKind.GitHub, "authoritative principal");
        public bool EnvironmentExists() => false;
        public ValueTask<GitHubCredentialMaterial?> ReadExistingCliAsync(CancellationToken cancellationToken)
        {
            this.RememberedReads++;
            // The CLI can still export the same material after the tunnel service has rejected it.
            return ValueTask.FromResult<GitHubCredentialMaterial?>(new()
            {
                Material = "management identity only".ToCharArray(),
                Account = this.Account,
            });
        }

        public ValueTask<GitHubCredentialMaterial?> AcquireAsync(
            CredentialSourceKind source,
            ProviderInteractionPermit permit,
            ProviderAcquisitionKey key,
            CancellationToken cancellationToken)
        {
            Assert.True(permit.AuthorizesProvider(CredentialExecutorKind.GitHub, key));
            this.LastAcquisitionKey = key;
            this.Acquisitions++;
            this.LastMaterial = this.Material.ToCharArray();
            return ValueTask.FromResult<GitHubCredentialMaterial?>(new GitHubCredentialMaterial
            {
                Material = this.LastMaterial,
                Account = this.Account,
            });
        }
    }
}
