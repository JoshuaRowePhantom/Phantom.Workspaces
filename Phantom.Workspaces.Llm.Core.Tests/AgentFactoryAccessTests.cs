using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentSchema;
using GitHub.Copilot;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Phantom.Workspaces.Llm.Copilot;
using Phantom.Workspaces.Llm.Core.Tests.Infrastructure;
using Phantom.Workspaces.Llm.Core.Manifest;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Llm.Secrets;
using Phantom.Workspaces.Transport;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class AgentFactoryAccessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentFactory_ManifestAndResumedDefinition_CaptureTrustedOriginAlongsideHashedLineage(bool resumed)
    {
        var manifestId = Guid.NewGuid();
        var session = new SafeWorkspaceEntityReference(SafeWorkspaceEntityKind.Session, Guid.NewGuid(), new("Review session"));
        var manifest = AgentManifestLoader.LoadManifestFromJson($$$"""
            {"name":"build","displayName":"Build manifest","metadata":{"entity-id":"{{{manifestId}}}"},
             "template":{"kind":"prompt","name":"build","instructions":"${SECRET:BuildApiKey}",
              "model":{"id":"echo","provider":"echo","apiType":"Echo"}}
            }
            """);
        var definition = await AgentFactory.CreateAgentDefinitionAsync(new CreateAgentDefinitionRequest { AgentManifest = manifest }, CancellationToken.None);
        var broker = new AgentAccessTestBroker { Material = "private-model-value" };
        var result = await AgentFactory.MaterializeSecretsIfNeededAsync(definition, new AgentServices
        {
            AccessBroker = broker,
            CurrentSessionContext = new CurrentSessionContext
            {
                AgentSessionId = "session", OwningProfileEntityId = "profile", OwnershipGeneration = 0,
                ApprovalSession = session,
            },
        }, resumed ? null : manifest, "session", CancellationToken.None);
        await using var resolver = Assert.IsAssignableFrom<IAsyncDisposable>(result.Services!.SecretPlaceholderResolver);
        var request = Assert.Single(broker.StoredRequests);
        var origin = request.Use.Lineage.ApprovalOrigin!;
        Assert.Equal("BuildApiKey", origin.Credential!.Value);
        Assert.Equal(manifestId, origin.Manifest!.Identifier);
        Assert.Equal("Build manifest", origin.Manifest.Name.Value);
        Assert.Equal(session, origin.Session);
        Assert.Equal(CredentialIdentityFactory.CreateLineageIdentifier("manifest", manifestId.ToString()), request.Use.Lineage.Manifest);
        Assert.DoesNotContain("private-model-value", JsonSerializer.Serialize(origin));
        var withoutDisplay = request.Use.Lineage with { ApprovalOrigin = null };
        Assert.Equal(
            CredentialIdentityFactory.CreateUseFingerprint(request.Use.Kind, withoutDisplay, request.Requestor.Identifier, "purpose"),
            CredentialIdentityFactory.CreateUseFingerprint(request.Use.Kind, request.Use.Lineage, request.Requestor.Identifier, "purpose"));
    }

    [Fact]
    public async Task AgentFactory_SecretHandle_UsesBrokerLeaseAtSdkBoundary()
    {
        var broker = new AgentAccessTestBroker { Material = "model-material" };
        var session = new FakeCopilotSession();
        var factory = new RecordingFactory(new FakeCopilotClient(session), broker.Context);
        var definition = Definition("openai", "${SECRET:ModelKey}");
        var original = definition.ToJson();
        var result = await AgentFactory.CreateChatClientAsync(
            definition,
            new AgentServices
            {
                AccessBroker = broker,
                CopilotClientFactory = factory,
                AccessPresentationScope = AccessPresentationScope.Bootstrap,
            });
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);

        Assert.Equal(0, broker.Context.Validations);
        Assert.Single(broker.StoredRequests);
        Assert.Equal(AccessPresentationScope.Bootstrap, broker.StoredRequests[0].PresentationScope);
        Assert.Equal(original, definition.ToJson());
        Assert.NotNull(client.ByokOptions!.ApiKeyLease);
        await EstablishSessionAsync(client);
        Assert.True(factory.ValidatedAtCreation);
        Assert.Equal("model-material", Assert.Single(session.CreateSessionConfigs).Provider!.ApiKey);
        Assert.DoesNotContain("model-material", definition.ToJson(), StringComparison.Ordinal);

        broker.Context.Authorized = false;
        var forgotten = await Assert.ThrowsAsync<AgentCredentialAccessException>(() => client.ListModelsAsync(CancellationToken.None));
        Assert.Equal(CredentialLeaseRequiredActionKind.Authorization, forgotten.RequiredAction);
        broker.Context.Authorized = true;
        broker.Context.Current = false;
        var rotated = await Assert.ThrowsAsync<AgentCredentialAccessException>(() => client.ListModelsAsync(CancellationToken.None));
        Assert.Equal(CredentialLeaseRequiredActionKind.Reacquisition, rotated.RequiredAction);
        Assert.Single(broker.StoredRequests);
        await client.DisposeAsync();
        Assert.IsType<SensitiveValueUseFailed<int>>(await broker.Leases[0].UseAsync(
            (_, _) => ValueTask.FromResult(1), CancellationToken.None));
    }

    [Fact]
    public async Task CopilotSdkChatClient_AccountUpsert_UsesTypedGitHubRequest()
    {
        var broker = new AgentAccessTestBroker { Material = "model-token", AccountMaterial = "account-token" };
        var account = new RecordingAccountService();
        var session = new FakeCopilotSession();
        var factory = new RecordingFactory(new FakeCopilotClient(session), broker.Context);
        var lineage = new CredentialUseLineage
        {
            Session = CredentialIdentityFactory.CreateLineageIdentifier("session", "account-test"),
        };
        var result = await AgentFactory.CreateChatClientAsync(
            Definition("github-copilot", "${GITHUB_TOKEN}", endpoint: null),
            new AgentServices
            {
                AccessBroker = broker,
                AccessLineage = lineage,
                AccessPresentationScope = AccessPresentationScope.Bootstrap,
                AccountUpsertService = account,
                CopilotClientFactory = factory,
            });
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);
        await EstablishSessionAsync(client);

        Assert.Equal("model-token", factory.TokenAtCreation);
        Assert.False(factory.UseLoggedInUser);
        Assert.Equal("account-token", Assert.Single(account.Tokens));
        Assert.Equal(new[] { GitHubCredentialPurpose.Model, GitHubCredentialPurpose.Agent },
            broker.GitHubRequests.Select(request => request.Purpose).ToArray());
        Assert.All(broker.GitHubRequests, request => Assert.Equal(lineage, request.Use.Lineage));
        Assert.All(broker.GitHubRequests, request => Assert.Equal(AccessPresentationScope.Bootstrap, request.PresentationScope));
        Assert.NotEqual(broker.GitHubRequests[0].Use.Fingerprint, broker.GitHubRequests[1].Use.Fingerprint);
        Assert.NotSame(broker.Leases[0], broker.Leases[1]);
        Assert.IsType<SensitiveValueUseFailed<int>>(await broker.Leases[1].UseAsync(
            (_, _) => ValueTask.FromResult(1), CancellationToken.None));
        Assert.IsType<SensitiveValueUseSucceeded<int>>(await broker.Leases[0].UseAsync(
            (_, _) => ValueTask.FromResult(1), CancellationToken.None));
    }

    [Theory]
    [InlineData(CredentialLeaseRequiredActionKind.Authorization)]
    [InlineData(CredentialLeaseRequiredActionKind.Reacquisition)]
    public async Task CopilotSdkChatClient_AccountUpsert_PreservesRequiredActionAndRequestIdentifier(
        CredentialLeaseRequiredActionKind action)
    {
        var row = new UserAuthorizationRequestIdentifier { Value = Guid.NewGuid() };
        AccessOutcome<GitHubCredentialAccessResult> required = action switch
        {
            CredentialLeaseRequiredActionKind.Authorization => new AccessAuthorizationRequired<GitHubCredentialAccessResult>
            {
                RequestIdentifier = row,
            },
            _ => new AccessReacquisitionRequired<GitHubCredentialAccessResult>
            {
                RequestIdentifier = row,
            },
        };
        var broker = new AgentAccessTestBroker { AccountOutcome = required };
        var account = new RecordingAccountService();
        var session = new FakeCopilotSession();
        var sdkClient = new FakeCopilotClient(session);
        var result = await AgentFactory.CreateChatClientAsync(
            Definition("github-copilot", "${GITHUB_TOKEN}", endpoint: null),
            new AgentServices
            {
                AccessBroker = broker,
                AccountUpsertService = account,
                CopilotClientFactory = new RecordingFactory(sdkClient, broker.Context),
                AccessPresentationScope = AccessPresentationScope.Bootstrap,
            });
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);

        var exception = await Assert.ThrowsAsync<AgentCredentialAccessException>(
            () => EstablishSessionAsync(client));

        Assert.Equal(action, exception.RequiredAction);
        Assert.Same(row, exception.RequestIdentifier);
        Assert.Empty(account.Tokens);
        Assert.Empty(session.CreateSessionConfigs);
        Assert.Equal(1, sdkClient.DisposeAsyncCallCount);
        Assert.Equal(new[] { GitHubCredentialPurpose.Model, GitHubCredentialPurpose.Agent },
            broker.GitHubRequests.Select(request => request.Purpose).ToArray());
        Assert.Single(broker.Leases);
    }

    [Theory]
    [InlineData(CredentialLeaseRequiredActionKind.Authorization, false)]
    [InlineData(CredentialLeaseRequiredActionKind.Reacquisition, false)]
    [InlineData(CredentialLeaseRequiredActionKind.Authorization, true)]
    [InlineData(CredentialLeaseRequiredActionKind.Reacquisition, true)]
    public async Task CopilotSdkChatClient_StreamingCredentialRefusal_DisposesTurnAndPreservesQueuedInput(
        CredentialLeaseRequiredActionKind action,
        bool faultDispatch)
    {
        var broker = new AgentAccessTestBroker();
        var queues = new AgentInputQueueManager();
        var session = new FakeCopilotSession();
        using var loggerFactory = new FaultingDispatchLoggerFactory();
        var result = await AgentFactory.CreateChatClientAsync(
            Definition("openai", "${SECRET:ModelKey}"),
            new AgentServices
            {
                AccessBroker = broker,
                CopilotClientFactory = new RecordingFactory(new FakeCopilotClient(session), broker.Context),
                LoggerFactory = faultDispatch ? loggerFactory : null,
            },
            queueManager: queues);
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);
        client.SetSubAgentDependencies(
            Mock.Of<IRunningAgentChatFactory>(),
            Mock.Of<ISubAgentTable>());
        await EstablishSessionAsync(client);
        var baselineSubscriptions = session.SubscriberCount;
        broker.Context.Authorized = action != CredentialLeaseRequiredActionKind.Authorization;
        broker.Context.Current = action != CredentialLeaseRequiredActionKind.Reacquisition;
        if (faultDispatch)
        {
            session.OnSubscribe = handler => handler(new SessionErrorEvent
            {
                Data = new SessionErrorData { Message = "Dispatch failed.", ErrorType = "fatal" },
            });
        }

        await AssertRefusedTurnAsync();
        var pending = new AgentInputItem { Messages = [new ChatMessage(ChatRole.User, "preserve")] };
        queues.Enqueue(queues.ImmediateQueue, [pending]);
        Assert.Same(pending, Assert.Single(queues.ImmediateQueue.Items));
        var queueChanges = 0;
        void ObserveQueue(object? sender, AgentInputQueueManager.QueueStateChangedEventArgs args)
        {
            if (args.Queue == queues.ImmediateQueue) Interlocked.Increment(ref queueChanges);
        }
        queues.QueueStateChanged += ObserveQueue;
        try { await AssertRefusedTurnAsync(); }
        finally { queues.QueueStateChanged -= ObserveQueue; }
        Assert.Equal(0, queueChanges);
        var later = new AgentInputItem { Messages = [new ChatMessage(ChatRole.User, "preserve later")] };
        queues.Enqueue(queues.ImmediateQueue, [later]);
        Assert.Equal(new[] { pending, later }, queues.ImmediateQueue.Items);
        Assert.Single(broker.StoredRequests);

        async Task AssertRefusedTurnAsync()
        {
            await using var updates = client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "continue")]).GetAsyncEnumerator();
            AgentCredentialAccessException refusal;
            if (faultDispatch)
            {
                var aggregate = await Assert.ThrowsAsync<AggregateException>(async () => await updates.MoveNextAsync());
                Assert.Equal(2, aggregate.InnerExceptions.Count);
                refusal = Assert.IsType<AgentCredentialAccessException>(aggregate.InnerExceptions[0]);
                Assert.Same(loggerFactory.Failure, aggregate.InnerExceptions[1]);
            }
            else
            {
                refusal = await Assert.ThrowsAsync<AgentCredentialAccessException>(async () => await updates.MoveNextAsync());
            }

            Assert.Equal(action, refusal.RequiredAction);
            Assert.NotNull(refusal.RequestIdentifier);
            Assert.Equal(baselineSubscriptions, session.SubscriberCount);
            Assert.Equal(0, session.SendAsyncCallCount);
            Assert.Equal(0, session.AbortAsyncCallCount);
            Assert.Null(typeof(CopilotSdkChatClient)
                .GetField("currentRouter", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client));
        }
    }

    [Fact]
    public async Task CopilotSdkChatClient_InitialStreamingSendCancellation_DisposesTurnAndPreservesQueuedInput()
    {
        var broker = new AgentAccessTestBroker();
        var queues = new AgentInputQueueManager();
        var session = new FakeCopilotSession();
        var result = await AgentFactory.CreateChatClientAsync(
            Definition("openai", "${SECRET:ModelKey}"),
            new AgentServices
            {
                AccessBroker = broker,
                CopilotClientFactory = new RecordingFactory(new FakeCopilotClient(session), broker.Context),
            },
            queueManager: queues);
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);
        client.SetSubAgentDependencies(
            Mock.Of<IRunningAgentChatFactory>(),
            Mock.Of<ISubAgentTable>());
        await EstablishSessionAsync(client);
        var baselineSubscriptions = session.SubscriberCount;
        using var cancellation = new CancellationTokenSource();
        session.OnSubscribe = _ => cancellation.Cancel();
        var prequeued = new AgentInputItem { Messages = [new ChatMessage(ChatRole.User, "preserve before cancellation")] };
        queues.Enqueue(queues.ImmediateQueue, [prequeued]);

        await using var updates = client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "continue")],
            cancellationToken: cancellation.Token).GetAsyncEnumerator();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await updates.MoveNextAsync());

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(baselineSubscriptions, session.SubscriberCount);
        Assert.Equal(0, session.SendAsyncCallCount);
        Assert.Null(typeof(CopilotSdkChatClient)
            .GetField("currentRouter", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client));
        var pending = new AgentInputItem { Messages = [new ChatMessage(ChatRole.User, "preserve after cancellation")] };
        queues.Enqueue(queues.ImmediateQueue, [pending]);
        Assert.Equal(new[] { prequeued, pending }, queues.ImmediateQueue.Items);
        Assert.Single(broker.StoredRequests);
    }

    [Fact]
    public void AgentServices_AccessBroker_IsTypedAndHasNoSecretProviderSlot()
    {
        Assert.Equal(typeof(IAccessBroker), typeof(AgentServices).GetProperty(nameof(AgentServices.AccessBroker))!.PropertyType);
        Assert.Null(typeof(AgentServices).GetProperty("SecretProvider"));
        Assert.Null(typeof(AgentServices).GetProperty("McpOAuthOptions"));
        const BindingFlags allMethods = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Assert.Null(typeof(AgentFactory).GetMethod("ResolveApiKeyAsync", allMethods));
        Assert.Null(typeof(AgentFactory).GetMethod("ResolveRequiredSecretOrEnvAsync", allMethods));
        Assert.Null(typeof(AgentFactory).GetMethod("ResolveOptionalSecretOrEnvAsync", allMethods));
        Assert.Null(typeof(AgentFactory).Assembly.GetType("Phantom.Workspaces.Llm.Secrets.ISecretProvider"));
        Assert.Null(typeof(AgentFactory).Assembly.GetType("Phantom.Workspaces.Llm.GitHubAuthTokenResolver"));
        Assert.DoesNotContain(typeof(AgentFactory).GetMethods().SelectMany(method => method.GetParameters()),
            parameter => parameter.ParameterType.Name == "IApiKeyResolver");
    }

    [Fact]
    public void AgentServices_CredentialCatalogs_ForwardExactTypedMetadataInstances()
    {
        var mcp = new MetadataOnlyMcpCatalog();
        var remote = new MetadataOnlyRemoteCatalog();
        var services = new AgentServices
        {
            McpOAuthCredentials = mcp,
            RemoteCopilotProviderCatalog = remote,
        };
        Assert.Same(mcp, services.GetService(typeof(IMcpOAuthCredentialRequestCatalog)));
        Assert.Same(remote, services.GetService(typeof(IRemoteCopilotProviderCatalog)));
        Assert.Equal(typeof(IRemoteCopilotProviderCatalog),
            typeof(AgentServices).GetProperty("RemoteCopilotProviderCatalog", BindingFlags.Instance | BindingFlags.NonPublic)!.PropertyType);
    }

    [Fact]
    public async Task AgentFactory_PresentationProvider_IsEvaluatedForEachManifestRequest()
    {
        var phase = AccessPresentationScope.Bootstrap;
        var broker = new AgentAccessTestBroker
        {
            OnStoredRequest = count =>
            {
                if (count == 1) phase = AccessPresentationScope.Runtime;
            },
        };
        var definition = Definition("openai", "${SECRET:ModelKey}");
        ((PromptAgent)definition).Model!.Options = new ModelOptions
        {
            AdditionalProperties = new Dictionary<string, object>
            {
                ["headers"] = new Dictionary<string, object> { ["Authorization"] = "Bearer ${SECRET:HeaderKey}" },
            },
        };
        var services = new AgentServices { AccessBroker = broker, AccessPresentationScopeProvider = () => phase };
        var result = await AgentFactory.CreateChatClientAsync(definition, services);
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);
        Assert.Equal(new[] { AccessPresentationScope.Bootstrap, AccessPresentationScope.Runtime },
            broker.StoredRequests.Select(request => request.PresentationScope).ToArray());
        Assert.Equal(AccessPresentationScope.Runtime, services.AccessPresentationScope);
        Assert.Equal(AccessPresentationScope.Runtime, (services with { LogChat = true }).AccessPresentationScope);
    }

    [Fact]
    public async Task CopilotSdkChatClient_PresentationProvider_IsNotFrozenAtClientCreation()
    {
        var phase = AccessPresentationScope.Bootstrap;
        var broker = new AgentAccessTestBroker();
        var factory = new RecordingFactory(new FakeCopilotClient(new FakeCopilotSession()), broker.Context);
        var result = await AgentFactory.CreateChatClientAsync(
            Definition("github-copilot", "${GITHUB_TOKEN}", endpoint: null),
            new AgentServices
            {
                AccessBroker = broker,
                CopilotClientFactory = factory,
                AccountUpsertService = new RecordingAccountService(),
                AccessPresentationScopeProvider = () => phase,
            });
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);
        phase = AccessPresentationScope.Runtime;
        await EstablishSessionAsync(client);
        Assert.Equal(new[] { AccessPresentationScope.Bootstrap, AccessPresentationScope.Runtime },
            broker.GitHubRequests.Select(request => request.PresentationScope).ToArray());
    }

    [Theory]
    [InlineData("${MODEL_CONTEXT_KEY}")]
    [InlineData("${SECRET:ModelContextKey}")]
    [InlineData("${GITHUB_TOKEN}")]
    public async Task AgentFactory_CallerMetadata_PreservesRequesterPurposeLineageAndScopeLimits(string reference)
    {
        var broker = new AgentAccessTestBroker();
        var requestor = new AccessRequestor
        {
            Identifier = CredentialIdentityFactory.CreateRequestorIdentifier(AccessRequestorKind.Manifest, "caller"),
            Kind = AccessRequestorKind.Manifest,
            SafeDisplayName = "Caller",
        };
        var lineage = new CredentialUseLineage
        {
            Session = CredentialIdentityFactory.CreateLineageIdentifier("session", "caller-session"),
            Manifest = CredentialIdentityFactory.CreateLineageIdentifier("manifest", "caller-manifest"),
        };
        var use = new CredentialUseDescriptor
        {
            Kind = CredentialUseKind.Agent,
            Lineage = lineage,
            Fingerprint = CredentialIdentityFactory.CreateUseFingerprint(CredentialUseKind.Agent, lineage, requestor.Identifier, "caller-purpose"),
            SafeDisplayName = "Caller operation",
            MemoryScopes = [ReleaseMemoryScopeKind.AllowOnce],
        };
        var result = await AgentFactory.CreateChatClientAsync(
            Definition("openai", reference),
            new AgentServices
            {
                AccessBroker = broker,
                AccessRequestor = requestor,
                AccessUse = use,
                AccessLineage = new CredentialUseLineage(),
            });
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);
        AccessRequestor actualRequestor;
        CredentialUseDescriptor actualUse;
        if (broker.GitHubRequests.Count > 0)
        {
            var request = Assert.Single(broker.GitHubRequests);
            actualRequestor = request.Requestor;
            actualUse = request.Use;
        }
        else
        {
            var request = Assert.Single(broker.StoredRequests);
            actualRequestor = request.Requestor;
            actualUse = request.Use;
        }
        Assert.Equal(requestor, actualRequestor);
        Assert.Equal(lineage.Session, actualUse.Lineage.Session);
        Assert.Equal(lineage.Manifest, actualUse.Lineage.Manifest);
        Assert.Equal(ReleaseMemoryScopeKind.AllowOnce, Assert.Single(actualUse.MemoryScopes));
        Assert.NotEqual(use.Fingerprint, actualUse.Fingerprint);
    }

    [Fact]
    public async Task AgentFactory_EnvironmentReference_UsesTypedBrokerWithoutReadingEnvironment()
    {
        var broker = new AgentAccessTestBroker();
        var result = await AgentFactory.CreateChatClientAsync(
            Definition("openai", "${PHANTOM_MODEL_ACCESS_TEST_KEY}"),
            new AgentServices
            {
                AccessBroker = broker,
                AccessPresentationScope = AccessPresentationScope.Bootstrap,
            });
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);
        var request = Assert.Single(broker.StoredRequests);
        Assert.Equal("PHANTOM_MODEL_ACCESS_TEST_KEY", request.Reference.Name);
        Assert.Equal(CredentialSourceKind.Environment, Assert.Single(request.Sources).Kind);
        Assert.Equal(AccessPresentationScope.Bootstrap, request.PresentationScope);
    }

    [Fact]
    public async Task AgentFactory_CredentialUnavailableOrLiteral_FailsClosed()
    {
        await Assert.ThrowsAsync<AgentCredentialAccessException>(() => AgentFactory.CreateChatClientAsync(
            Definition("openai", "${MISSING_MODEL_KEY}"), services: null));
        var broker = new AgentAccessTestBroker();
        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => AgentFactory.CreateChatClientAsync(
            Definition("openai", "must-not-enter-broker-or-error"),
            new AgentServices { AccessBroker = broker }));
        Assert.DoesNotContain("must-not-enter-broker-or-error", rejected.Message, StringComparison.Ordinal);
        Assert.Empty(broker.StoredRequests);
        Assert.Empty(broker.GitHubRequests);
    }

    [Fact]
    public async Task AgentFactory_BorrowedHandle_DisposingClientDoesNotDisposeChatOwnedLease()
    {
        await using var resolver = new SecretPlaceholderResolver();
        var lease = AgentAccessTestBroker.CreateLease("borrowed");
        resolver.Register("${SECRET:borrowed}", new StoredSecretAccessResult { Lease = lease });
        var result = await AgentFactory.CreateChatClientAsync(
            Definition("openai", "${SECRET:borrowed}"),
            new AgentServices { SecretPlaceholderResolver = resolver });
        var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);
        await client.DisposeAsync();
        Assert.IsType<SensitiveValueUseSucceeded<int>>(await lease.UseAsync(
            (_, _) => ValueTask.FromResult(1), CancellationToken.None));
        await resolver.DisposeAsync();
        Assert.IsType<SensitiveValueUseFailed<int>>(await lease.UseAsync(
            (_, _) => ValueTask.FromResult(1), CancellationToken.None));
    }

    [Fact]
    public async Task CopilotSdkChatClient_CliOwnedAuthentication_AccountExportStillRequiresItsOwnRequest()
    {
        var broker = new AgentAccessTestBroker { AccountMaterial = "account-only" };
        var account = new RecordingAccountService();
        var factory = new RecordingFactory(new FakeCopilotClient(new FakeCopilotSession()), broker.Context);
        await using var client = new CopilotSdkChatClient(
            "model",
            "Copilot",
            gitHubToken: null,
            loggerFactory: null,
            accountUpsertService: account,
            accessBroker: broker);
        client.SetCopilotClientFactoryForTest(factory);
        await EstablishSessionAsync(client);
        Assert.Null(factory.TokenAtCreation);
        Assert.Null(factory.UseLoggedInUser);
        Assert.Equal(GitHubCredentialPurpose.Agent, Assert.Single(broker.GitHubRequests).Purpose);
        Assert.Equal("account-only", Assert.Single(account.Tokens));
    }

    [Fact]
    public async Task AgentFactory_ModelOptionHandles_AreResolvedOnlyAtSdkBoundaryAndRevalidated()
    {
        var broker = new AgentAccessTestBroker { Material = "header-material" };
        var definition = Definition("openai", reference: null);
        ((PromptAgent)definition).Model!.Options = new ModelOptions
        {
            AdditionalProperties = new Dictionary<string, object>
            {
                ["headers"] = new Dictionary<string, object> { ["Authorization"] = "Bearer ${SECRET:HeaderKey}" },
            },
        };
        var session = new FakeCopilotSession();
        var factory = new RecordingFactory(new FakeCopilotClient(session), broker.Context);
        var result = await AgentFactory.CreateChatClientAsync(
            definition,
            new AgentServices { AccessBroker = broker, CopilotClientFactory = factory });
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);
        Assert.Equal(0, broker.Context.Validations);
        Assert.Single(broker.StoredRequests);
        Assert.DoesNotContain("header-material", JsonSerializer.Serialize(client.ModelOptions), StringComparison.Ordinal);
        await EstablishSessionAsync(client);
        Assert.Equal("Bearer header-material", Assert.Single(session.CreateSessionConfigs).Provider!.Headers!["Authorization"]);
        broker.Context.Authorized = false;
        await Assert.ThrowsAsync<AgentCredentialAccessException>(() => client.ListModelsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CopilotSdkChatClient_ForgottenCredential_BlocksLiveModelSwitchWithoutChangingIdentity()
    {
        var broker = new AgentAccessTestBroker();
        var session = new FakeCopilotSession();
        var result = await AgentFactory.CreateChatClientAsync(
            Definition("github-copilot", "${GITHUB_TOKEN}", endpoint: null),
            new AgentServices
            {
                AccessBroker = broker,
                CopilotClientFactory = new RecordingFactory(new FakeCopilotClient(session), broker.Context),
            });
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);
        await EstablishSessionAsync(client);
        broker.Context.Authorized = false;
        await Assert.ThrowsAsync<AgentCredentialAccessException>(() => client.SetModelIdAsync("different-model", CancellationToken.None));
        Assert.Equal("access-model", client.ModelId);
        Assert.Equal(0, session.SetModelAsyncCallCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopilotSdkChatClient_FailedStart_DisposesUnpublishedSdkClient(bool establishSession)
    {
        var broker = new AgentAccessTestBroker();
        var sdk = new FakeCopilotClient(new FakeCopilotSession())
        {
            StartException = new InvalidOperationException("SDK start failed."),
        };
        var result = await AgentFactory.CreateChatClientAsync(
            Definition("github-copilot", "${GITHUB_TOKEN}", endpoint: null),
            new AgentServices
            {
                AccessBroker = broker,
                CopilotClientFactory = new RecordingFactory(sdk, broker.Context),
            });
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);
        Task attempt = establishSession
            ? EstablishSessionAsync(client)
            : client.ListModelsAsync(CancellationToken.None);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => attempt);
        Assert.Equal("SDK start failed.", failure.Message);
        Assert.Equal(1, sdk.DisposeAsyncCallCount);
        await client.DisposeAsync();
        Assert.Equal(1, sdk.DisposeAsyncCallCount);
        Assert.IsType<SensitiveValueUseFailed<int>>(await broker.Leases[0].UseAsync(
            (_, _) => ValueTask.FromResult(1), CancellationToken.None));
    }

    [Fact]
    public async Task CredentialBoundCopilotSession_Abort_DoesNotWaitBehindActiveCredentialUse()
    {
        var context = new AgentAccessTestBroker.LeaseContext();
        await using var lease = AgentAccessTestBroker.CreateLease("model", context);
        var inner = new BlockingAbortSession();
        var session = new CredentialBoundCopilotSession(inner, new AgentCredentialLeaseSet(lease, null, null));
        var send = session.SendAndWaitAsync(new MessageOptions { Prompt = "pending" }, null, CancellationToken.None);
        Task? abort = null;
        try
        {
            await inner.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            context.Authorized = false;
            abort = session.AbortAsync(CancellationToken.None);
            await abort.WaitAsync(TimeSpan.FromSeconds(3));
            await send.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, inner.Aborts);
            Assert.Equal(1, context.Validations);
        }
        finally
        {
            inner.Finish();
            await send.WaitAsync(TimeSpan.FromSeconds(3));
            if (abort is not null)
            {
                try { await abort.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (AgentCredentialAccessException) { }
            }
        }
    }

    [Fact]
    public async Task CredentialRuntimeGuards_RunConcurrentlyAndDisposalCancelsAndJoinsEveryUse()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var lease = AgentAccessTestBroker.CreateLease("runtime");
        var credentials = new AgentCredentialLeaseSet(lease, null, null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entries = 0;
        var cancellations = 0;
        Task<int> UseAsync() => credentials.GuardRuntimeAsync(async token =>
        {
            using var registration = token.Register(() =>
            {
                if (Interlocked.Increment(ref cancellations) == 2) cancelled.TrySetResult();
            });
            var value = Interlocked.Increment(ref entries);
            if (value == 2) entered.TrySetResult();
            await release.Task;
            return value;
        }, timeout.Token);
        var first = UseAsync();
        var second = UseAsync();
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            var disposal = lease.DisposeAsync().AsTask();
            await cancelled.Task.WaitAsync(timeout.Token);
            Assert.False(disposal.IsCompleted);
            var ranAfterDisposal = false;
            await Assert.ThrowsAsync<AgentCredentialAccessException>(() => credentials.GuardRuntimeAsync(_ =>
            {
                ranAfterDisposal = true;
                return Task.FromResult(0);
            }, timeout.Token));
            Assert.False(ranAfterDisposal);
            release.TrySetResult();
            Assert.Equal(new[] { 1, 2 }, (await Task.WhenAll(first, second)).Order().ToArray());
            await disposal.WaitAsync(timeout.Token);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CredentialRuntimeGuards_RevalidatePolicyAndGenerationBeforeEveryCall(bool authorizationRevoked)
    {
        var context = new AgentAccessTestBroker.LeaseContext();
        await using var lease = AgentAccessTestBroker.CreateLease("runtime", context);
        var credentials = new AgentCredentialLeaseSet(lease, null, null);
        Assert.Equal(1, await credentials.GuardRuntimeAsync(_ => Task.FromResult(1), CancellationToken.None));
        if (authorizationRevoked) context.Authorized = false;
        else context.Current = false;
        var ran = false;
        await Assert.ThrowsAsync<AgentCredentialAccessException>(() => credentials.GuardRuntimeAsync(_ =>
        {
            ran = true;
            return Task.FromResult(2);
        }, CancellationToken.None));
        Assert.False(ran);
        Assert.True(context.Validations >= 2);
    }

    [Fact]
    public async Task CredentialRuntimeGuards_PreserveOperationExceptionAndReleaseOwnership()
    {
        await using var lease = AgentAccessTestBroker.CreateLease("runtime");
        var credentials = new AgentCredentialLeaseSet(lease, null, null);
        var failure = new IOException("runtime operation failure");
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() =>
            credentials.GuardRuntimeAsync(_ => Task.FromException<int>(failure), CancellationToken.None)));
        Assert.Equal(7, await credentials.GuardRuntimeAsync(_ => Task.FromResult(7), CancellationToken.None));
    }

    [Theory]
    [InlineData("caller-local-literal")]
    [InlineData("${CALLER_LOCAL_KEY}")]
    [InlineData("${SECRET:CallerLocalKey}")]
    public async Task AgentFactory_RemoteProvider_DiscardsCallerCredentialWithoutLocalBroker(string reference)
    {
        var definition = Definition("openai", reference);
        ((PromptAgent)definition).Model!.Options = new ModelOptions
        {
            AdditionalProperties = new Dictionary<string, object>
            {
                ["executor"] = "worker",
                ["remoteProvider"] = "configured-worker-provider",
                ["headers"] = new Dictionary<string, object> { ["Authorization"] = "Bearer ${SECRET:UnusedCallerHeader}" },
            },
        };
        var original = definition.ToJson();
        var registry = new NeverConnectingRegistry();
        var sdk = new RecordingFactory(new FakeCopilotClient(new FakeCopilotSession()), new AgentAccessTestBroker.LeaseContext());
        var services = new AgentServices
        {
            ExecutorBindings = new ExecutorBindings
            {
                Bindings = new Dictionary<string, JsonElement>
                {
                    ["worker"] = JsonSerializer.SerializeToElement(new { type = "http", endpoint = "http://worker.invalid" }),
                },
            },
            ExecutorTransportFactoryRegistry = registry,
            CopilotClientFactory = sdk,
        };
        var prepared = await AgentFactory.MaterializeSecretsIfNeededAsync(
            definition, services, manifest: null, agentSessionId: null, CancellationToken.None);
        var connection = Assert.IsType<ApiKeyConnection>(((PromptAgent)prepared.Definition!).Model!.Connection);
        Assert.Empty(connection.ApiKey);
        Assert.Equal(original, definition.ToJson());
        var result = await AgentFactory.CreateChatClientAsync(prepared.Definition, prepared.Services);
        await using var client = Assert.IsType<CopilotSdkChatClient>(result.ChatClient);
        Assert.Null(client.GitHubToken);
        Assert.Null(client.ByokOptions);
        Assert.False(client.ModelOptions!.AdditionalProperties!.ContainsKey("headers"));
        var routed = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListModelsAsync(CancellationToken.None));
        Assert.Equal("Remote transport was selected.", routed.Message);
        Assert.Equal(1, registry.Connections);
        Assert.Equal(0, sdk.Creations);

        client.ConfigureExecutorRouting(new ExecutorBindings
        {
            Bindings = new Dictionary<string, JsonElement>
            {
                ["worker"] = JsonSerializer.SerializeToElement(new { type = "local" }),
            },
        }, registry);
        var changed = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListModelsAsync(CancellationToken.None));
        Assert.Contains("cannot fall back", changed.Message, StringComparison.Ordinal);
        Assert.Equal(0, sdk.Creations);
    }

    private static AgentDefinition Definition(
        string provider,
        string? reference,
        string? endpoint = "http://localhost:12345/") =>
        AgentDefinitionLoader.LoadAgentFromJson(JsonSerializer.Serialize(new
        {
            kind = "prompt",
            name = "access-agent",
            model = new
            {
                id = "access-model",
                provider,
                connection = new
                {
                    kind = "key",
                    endpoint,
                    apiKey = reference,
                },
            },
        }, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        }));

    internal static Task<ICopilotSession> EstablishSessionAsync(CopilotSdkChatClient client) =>
        (Task<ICopilotSession>)typeof(CopilotSdkChatClient)
            .GetMethod("EnsureSessionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(client, new object?[] { null, CancellationToken.None })!;

    private sealed class FaultingDispatchLoggerFactory : ILoggerFactory
    {
        internal Exception Failure { get; } = new InvalidOperationException("Dispatch logger failed.");

        public ILogger CreateLogger(string categoryName) => new FaultingDispatchLogger(this.Failure);
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }

        private sealed class FaultingDispatchLogger(Exception failure) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Error)
                {
                    throw failure;
                }
            }
        }
    }

    private sealed class RecordingFactory(
        ICopilotClient client,
        AgentAccessTestBroker.LeaseContext context) : ICopilotClientFactory
    {
        public string? TokenAtCreation { get; private set; }
        public bool? UseLoggedInUser { get; private set; }
        public bool ValidatedAtCreation { get; private set; }
        public int Creations { get; private set; }

        public ICopilotClient Create(CopilotClientOptions options)
        {
            this.Creations++;
            this.TokenAtCreation = options.GitHubToken;
            this.UseLoggedInUser = options.UseLoggedInUser;
            this.ValidatedAtCreation = context.Validations > 0;
            return client;
        }
    }

    private sealed class NeverConnectingRegistry : ITransportFactoryRegistry
    {
        public int Connections { get; private set; }
        public void Register(ITransportFactory factory) => throw new NotSupportedException();
        public Task<ITransport> ConnectToAsync(JsonElement connectionDescriptor, CancellationToken ct = default)
        {
            this.Connections++;
            throw new InvalidOperationException("Remote transport was selected.");
        }

    }

    private sealed class MetadataOnlyMcpCatalog : IMcpOAuthCredentialRequestCatalog
    {
        public McpOAuthCredentialUseRequest? CreateRequest(
            McpTool tool,
            AccessRequestor requestor,
            CredentialUseDescriptor use,
            AccessPresentationScope presentationScope) => throw new NotSupportedException("Service forwarding must not invoke the catalog.");
    }

    private sealed class MetadataOnlyRemoteCatalog : IRemoteCopilotProviderCatalog
    {
        public Task<RemoteCopilotProviderMetadata?> GetMetadataAsync(
            string providerReference,
            CancellationToken cancellationToken) => throw new NotSupportedException("Service forwarding must not invoke the catalog.");
    }

    private sealed class BlockingAbortSession : ICopilotSession
    {
        private readonly TaskCompletionSource<AssistantMessageEvent?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Aborts { get; private set; }
        public string SessionId => "blocked";
        public IDisposable Subscribe(Action<SessionEvent> handler) => throw new NotSupportedException();
        public Task<AssistantMessageEvent?> SendAndWaitAsync(MessageOptions options, TimeSpan? timeout, CancellationToken cancellationToken)
        {
            this.Started.SetResult();
            return this.completion.Task;
        }
        public Task SendAsync(MessageOptions options, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task AbortAsync(CancellationToken cancellationToken)
        {
            this.Aborts++;
            this.Finish();
            return Task.CompletedTask;
        }
        public Task SetModelAsync(string modelId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Finish() => this.completion.TrySetResult(null);
        public ValueTask DisposeAsync()
        {
            this.Finish();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingAccountService : IGitHubAccountUpsertService
    {
        public List<string> Tokens { get; } = [];
        public Task UpsertForTokenAsync(string token, CancellationToken cancellationToken = default)
        {
            this.Tokens.Add(token);
            return Task.CompletedTask;
        }
    }
}

internal sealed class AgentAccessTestBroker : IAccessBroker
{
    public string Material { get; init; } = "test-token";
    public string AccountMaterial { get; init; } = "account-token";
    public AccessOutcome<GitHubCredentialAccessResult>? AccountOutcome { get; init; }
    public Action<int>? OnStoredRequest { get; init; }
    public LeaseContext Context { get; } = new();
    public List<StoredSecretAccessRequest> StoredRequests { get; } = [];
    public List<GitHubCredentialAccessRequest> GitHubRequests { get; } = [];
    public List<SensitiveValueLease> Leases { get; } = [];

    public Task<AccessOutcome<TResult>> AcquireAsync<TResult>(
        AccessRequest<TResult> request,
        CancellationToken cancellationToken = default)
        where TResult : IAccessResult
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request is StoredSecretAccessRequest stored)
        {
            this.StoredRequests.Add(stored);
            this.OnStoredRequest?.Invoke(this.StoredRequests.Count);
            var lease = CreateLease(this.Material, this.Context);
            this.Leases.Add(lease);
            AccessOutcome<StoredSecretAccessResult> outcome = new AccessSucceeded<StoredSecretAccessResult>
            {
                Result = new StoredSecretAccessResult { Lease = lease },
            };
            return Task.FromResult(outcome is AccessOutcome<TResult> typed ? typed : throw new InvalidOperationException());
        }
        if (request is GitHubCredentialAccessRequest github)
        {
            this.GitHubRequests.Add(github);
            if (github.Purpose == GitHubCredentialPurpose.Agent && this.AccountOutcome is { } accountOutcome)
            {
                return Task.FromResult(accountOutcome is AccessOutcome<TResult> typedAccountOutcome
                    ? typedAccountOutcome
                    : throw new InvalidOperationException());
            }
            var lease = CreateLease(github.Purpose == GitHubCredentialPurpose.Agent ? this.AccountMaterial : this.Material, this.Context);
            this.Leases.Add(lease);
            AccessOutcome<GitHubCredentialAccessResult> outcome = new AccessSucceeded<GitHubCredentialAccessResult>
            {
                Result = new GitHubCredentialAccessResult { Lease = lease },
            };
            return Task.FromResult(outcome is AccessOutcome<TResult> typed ? typed : throw new InvalidOperationException());
        }
        throw new InvalidOperationException("Unexpected access request.");
    }

    internal static SensitiveValueLease CreateLease(
        string material,
        LeaseContext? context = null)
    {
        var identifier = CredentialIdentityFactory.CreateRequestorIdentifier(AccessRequestorKind.Agent, "test");
        var lineage = new CredentialUseLineage();
        return new SensitiveValueLease(material.AsMemory(), new CredentialLeaseBinding
        {
            AuthorizationIdentifier = new() { Value = Guid.NewGuid() },
            MaterialGeneration = new() { Value = Guid.NewGuid() },
            Request = new ReleasePolicyRequest
            {
                RequestIdentifier = new() { Value = Guid.NewGuid() },
                RequestGeneration = 1,
                Credential = new()
                {
                    LogicalIdentifier = new() { Digest = new string('a', 64) },
                    Kind = CredentialKind.Secret,
                    Provider = CredentialProviderKind.StoredSecret,
                },
                SourceIdentifier = new() { Digest = new string('b', 64) },
                RequestorIdentifier = identifier,
                Use = new()
                {
                    Kind = CredentialUseKind.Agent,
                    Fingerprint = CredentialIdentityFactory.CreateUseFingerprint(CredentialUseKind.Agent, lineage, identifier, "test"),
                    Lineage = lineage,
                    SafeDisplayName = "Test",
                    MemoryScopes = [ReleaseMemoryScopeKind.AllowOnce],
                },
            },
        }, context ?? new LeaseContext());
    }

    internal static async Task<string> UseLeaseAsync(SensitiveValueLease lease)
    {
        var outcome = await lease.UseAsync((material, _) => ValueTask.FromResult(material), CancellationToken.None);
        return Assert.IsType<SensitiveValueUseSucceeded<string>>(outcome).Result;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal sealed class LeaseContext : ICredentialLeaseContext
    {
        private int validations;
        public bool Authorized { get; set; } = true;
        public bool Current { get; set; } = true;
        public int Validations => Volatile.Read(ref this.validations);
        public IReleaseAuthorizationPolicy Policy { get; }

        internal LeaseContext()
        {
            var policy = new Mock<IReleaseAuthorizationPolicy>();
            policy.Setup(value => value.ValidateAsync(
                It.IsAny<ReleaseAuthorizationIdentifier>(),
                It.IsAny<ReleasePolicyRequest>(),
                It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref this.validations);
                    return ValueTask.FromResult(this.Authorized
                        ? ReleaseAuthorizationValidation.Valid
                        : ReleaseAuthorizationValidation.AuthorizationRequired);
                });
            this.Policy = policy.Object;
        }

        public ValueTask<bool> IsCurrentGenerationAsync(
            CredentialMaterialGenerationIdentifier generation,
            CancellationToken cancellationToken) => ValueTask.FromResult(this.Current);

        public ValueTask<UserAuthorizationRequestIdentifier> RequireAsync(
            ReleasePolicyRequest request,
            CredentialLeaseRequiredActionKind action,
            CancellationToken cancellationToken) => ValueTask.FromResult(new UserAuthorizationRequestIdentifier { Value = Guid.NewGuid() });
    }
}
