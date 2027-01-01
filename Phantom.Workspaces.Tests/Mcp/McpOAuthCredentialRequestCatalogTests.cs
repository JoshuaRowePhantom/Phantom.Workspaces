using AgentSchema;
using ModelContextProtocol.Client;
using Moq;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Auth;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Llm.Mcp;
using Phantom.Workspaces.Llm.Secrets;
using Phantom.Workspaces.Services.Mcp;
using Phantom.Workspaces.Services.Access;
using Phantom.Workspaces.Tests.Access;

namespace Phantom.Workspaces.Tests.Mcp;

public sealed class McpOAuthCredentialRequestCatalogTests
{
    [Fact]
    public void McpOAuthCatalog_PlatformTemplateTakesPrecedenceWithinSelectedRegistration()
    {
        var tool = PhantomAgentSchema.McpToolFromJson("""
            {"kind":"mcp","name":"synthetic","connection":{"kind":"oauth","endpoint":"https://resource.test/mcp",
             "clientId":"synthetic-client","callbackUrlTemplate":"http://127.0.0.1:{port}/fallback",
             "callbackUrlTemplateByPlatform":{"windows":"http://127.0.0.1:{port}/windows","linux":" ","macos":"bad"}}}
            """);
        var connection = Assert.IsType<PhantomOAuthConnection>(PhantomAgentSchema.McpToolFromJson(tool.ToJson()).Connection);
        Assert.Equal("synthetic-client", connection.ClientId);
        Assert.EndsWith("/windows", McpOAuthCallbackTemplate.Select(connection, "windows").Identity);
        Assert.EndsWith("/fallback", McpOAuthCallbackTemplate.Select(connection, "linux").Identity);
        Assert.Throws<FormatException>(() => McpOAuthCallbackTemplate.Select(connection, "macos"));
        connection.CallbackUrlTemplate = null;
        Assert.Equal(McpOAuthCallbackTemplate.Automatic, McpOAuthCallbackTemplate.Select(connection, "linux"));
    }

    [Fact]
    public void McpOAuthCatalog_CallbackTemplateRoundTripsAndPartitionsTheSelectedClient()
    {
        const string template = "http://127.0.0.1:{port}/registered+%2B?a=%41";
        var tool = PhantomAgentSchema.McpToolFromJson("""
            {"kind":"mcp","name":"synthetic","connection":{"kind":"oauth","endpoint":"https://resource.test/mcp",
             "clientId":"synthetic-client","callbackUrlTemplate":null}}
            """);
        var connection = Assert.IsType<PhantomOAuthConnection>(tool.Connection);
        var catalog = new McpOAuthCredentialRequestCatalog(new MetadataOnlyStore());
        var context = StoredSecretAccessExecutorTests.Request();
        McpOAuthCredentialUseRequest Request(McpTool selected) => catalog.CreateRequest(
            selected, context.Requestor, context.Use, context.PresentationScope)!;
        var automatic = Request(tool);
        Assert.DoesNotContain("callbackUrlTemplate", tool.ToJson());
        connection.CallbackUrlTemplate = template;
        var reloaded = PhantomAgentSchema.McpToolFromJson(tool.ToJson());
        Assert.Equal(template, Assert.IsType<PhantomOAuthConnection>(reloaded.Connection).CallbackUrlTemplate);
        var configured = Request(reloaded);
        Assert.Equal("synthetic-client", Assert.IsType<PublicOAuthClient>(configured.ClientAuthentication).Client?.Value);
        Assert.NotEqual(automatic.ProviderConfiguration, configured.ProviderConfiguration);
        Assert.NotEqual(automatic.Credential.LogicalIdentifier, configured.Credential.LogicalIdentifier);
        Assert.Equal(configured.ProviderConfiguration, Request(reloaded).ProviderConfiguration);
        connection.CallbackUrlTemplate = " \t";
        Assert.DoesNotContain("callbackUrlTemplate", tool.ToJson());
        Assert.Equal(automatic.ProviderConfiguration, Request(tool).ProviderConfiguration);
        connection.CallbackUrlTemplate = " " + template;
        Assert.Throws<FormatException>(() => Request(tool));
    }

    [Fact]
    public void McpOAuthCatalog_UnsafePrimaryServerName_UsesAliasWithoutChangingDestinationIdentity()
    {
        var catalog = new McpOAuthCredentialRequestCatalog([Configuration(false)]);
        var context = StoredSecretAccessExecutorTests.NamedMcpRequest();
        McpTool ToolWithAlias() => new()
        {
            Name = "Example alias",
            ServerName = Guid.NewGuid().ToString(),
            Connection = Tool(false).Connection,
        };
        var first = catalog.CreateRequest(ToolWithAlias(), context.Requestor, context.Use, context.PresentationScope)!;
        var second = catalog.CreateRequest(ToolWithAlias(), context.Requestor, context.Use, context.PresentationScope)!;
        Assert.Equal("Example alias", first.Use.LiveRequester?.Value);
        Assert.Equal(first.Use.LiveRequester, second.Use.LiveRequester);
        Assert.NotNull(first.Use.CohortDestination);
        Assert.NotEqual(first.Use.CohortDestination, second.Use.CohortDestination);
    }

    [Fact]
    public async Task McpOAuthCatalog_DirectAndDeferredCredentialUse_PreservesSafeNamesAndBoundIdentity()
    {
        var definition = AgentDefinition.FromJson("""
        {
          "kind": "prompt",
          "name": "test",
          "tools": [{
            "name": "oauth-tool",
            "kind": "mcp",
            "connection": {
              "kind": "oauth",
              "endpoint": "https://resource.test/mcp",
              "clientId": "private-client",
              "clientSecret": "${SECRET:private-client-secret}",
              "scopes": ["read"]
            }
          }]
        }
        """)!;
        var broker = new Mock<IAccessBroker>(MockBehavior.Strict);
        var context = StoredSecretAccessExecutorTests.NamedMcpRequest();
        await using var materialized = await new AgentDefinitionSecretMaterializer().MaterializeAsync(
            definition,
            broker.Object,
            context.Use.Lineage,
            TestContext.Current.CancellationToken);
        var tool = Assert.IsAssignableFrom<McpTool>(Assert.Single(Assert.IsType<PromptAgent>(materialized.Definition).Tools!));
        var catalog = new McpOAuthCredentialRequestCatalog([Configuration(true)]);
        var originalTool = Assert.IsAssignableFrom<McpTool>(Assert.Single(Assert.IsType<PromptAgent>(definition).Tools!));
        var direct = catalog.CreateRequest(originalTool, context.Requestor, context.Use, context.PresentationScope);

        var request = catalog.CreateRequest(
            tool,
            context.Requestor,
            context.Use,
            context.PresentationScope);

        Assert.NotNull(request);
        Assert.NotNull(direct);
        Assert.NotNull(request.Use.CohortDestination);
        Assert.Equal(direct.Use.CohortDestination, request.Use.CohortDestination);
        Assert.Equal(direct.Use.Fingerprint, request.Use.Fingerprint);
        Assert.Equal(direct.Credential, request.Credential);
        Assert.Equal("oauth-tool", request.Use.LiveRequester?.Value);
        Assert.Equal("Example Design", request.Use.Lineage.ApprovalOrigin?.Session?.Name.Value);
        Assert.Equal(context.Use.Lineage.ApprovalOrigin?.Credential, request.Use.Lineage.ApprovalOrigin?.Credential);
        Assert.Equal("private-client-secret",
            Assert.IsType<ConfidentialOAuthClient>(request.ClientAuthentication).ClientSecret.Name);
        Assert.False(materialized.Resolver.TryResolve("${SECRET:private-client-secret}", out _));
        broker.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void McpOAuthCatalog_CreateRequest_IsMetadataOnlyAndPreservesTypedUse(bool confidential)
    {
        var configuration = Configuration(confidential);
        var catalog = new McpOAuthCredentialRequestCatalog([configuration]);
        var context = StoredSecretAccessExecutorTests.Request();
        var tool = Tool(confidential);
        var request = catalog.CreateRequest(tool, context.Requestor, context.Use, AccessPresentationScope.Bootstrap);

        Assert.NotNull(request);
        Assert.Equal(configuration.Identifier, request.ProviderConfiguration);
        Assert.Equal(McpOAuthCredentialAccessExecutor.DescribeCredential(configuration), request.Credential);
        Assert.Equal(configuration.ClientAuthentication, request.ClientAuthentication);
        Assert.Same(context.Requestor, request.Requestor);
        Assert.Equal(context.Use.Lineage.Session, request.Use.Lineage.Session);
        Assert.Equal(context.Use.Lineage.Manifest, request.Use.Lineage.Manifest);
        Assert.Equal(CredentialUseKind.Mcp, request.Use.Kind);
        Assert.NotNull(request.Use.Lineage.ProviderConfiguration);
        Assert.Equal(AccessPresentationScope.Bootstrap, request.PresentationScope);
        Assert.Equal(context.Use.MemoryScopes, request.Use.MemoryScopes);
        Assert.DoesNotContain("private", request.Sources[0].SafeDisplayName, StringComparison.Ordinal);
        if (confidential)
        {
            Assert.Equal("private-client-secret", Assert.IsType<ConfidentialOAuthClient>(request.ClientAuthentication).ClientSecret.Name);
        }
    }

    [Fact]
    public void McpOAuthCatalog_DifferentUseAndProviderConfiguration_HaveDistinctUseFingerprints()
    {
        var configuration = Configuration(false);
        var context = StoredSecretAccessExecutorTests.Request();
        var catalog = new McpOAuthCredentialRequestCatalog([configuration]);
        var first = catalog.CreateRequest(Tool(false), context.Requestor, context.Use, context.PresentationScope)!;
        var second = catalog.CreateRequest(Tool(false), context.Requestor, context.Use with
        {
            Fingerprint = CredentialIdentityFactory.CreateUseFingerprint(
                context.Use.Kind, context.Use.Lineage, context.Requestor.Identifier, "other-purpose"),
        }, context.PresentationScope)!;
        Assert.NotEqual(first.Use.Fingerprint, second.Use.Fingerprint);

        var otherConfiguration = configuration with
        {
            Identifier = new() { Digest = new string('c', 64) },
            AccountEndpoint = new Uri("https://authority.test/other-account"),
        };
        var other = new McpOAuthCredentialRequestCatalog([otherConfiguration])
            .CreateRequest(Tool(false), context.Requestor, context.Use, context.PresentationScope)!;
        Assert.NotEqual(first.Credential.LogicalIdentifier, other.Credential.LogicalIdentifier);
        Assert.NotEqual(first.Use.Fingerprint, other.Use.Fingerprint);
        Assert.NotEqual(first.Use.CohortDestination, other.Use.CohortDestination);
    }

    [Theory]
    [InlineData("endpoint")]
    [InlineData("client")]
    [InlineData("secret")]
    [InlineData("scope")]
    [InlineData("mode")]
    [InlineData("token-endpoint")]
    [InlineData("authority")]
    [InlineData("transport")]
    public void McpOAuthCatalog_UnsupportedMetadata_NeverSubstitutesConfiguredProvider(string changed)
    {
        var catalog = new McpOAuthCredentialRequestCatalog([Configuration(true)]);
        var tool = Tool(true);
        var connection = Assert.IsType<OAuthConnection>(tool.Connection);
        switch (changed)
        {
            case "endpoint": connection.Endpoint = "https://other.test/mcp"; break;
            case "client": connection.ClientId = "other-client"; break;
            case "secret": connection.ClientSecret = "raw-client-secret"; break;
            case "scope": connection.Scopes = ["other-scope"]; break;
            case "mode": connection.AuthenticationMode = PhantomAgentSchema.EntraPinnedAuthenticationMode; break;
            case "token-endpoint": connection.TokenUrl = "https://other.test/token"; break;
            case "authority": tool.Connection = PhantomOAuthConnection.From(connection, "https://other.test/"); break;
            case "transport": tool = new PhantomMcpTool { Connection = connection, Transport = McpHttpTransport.Sse }; break;
        }
        var context = StoredSecretAccessExecutorTests.Request();
        Assert.Null(catalog.CreateRequest(tool, context.Requestor, context.Use, context.PresentationScope));
    }

    [Fact]
    public void McpOAuthCatalog_ConfiguredSseMode_IsBoundInCredentialIdentity()
    {
        var streamable = Configuration(false);
        var configuration = streamable with { TransportMode = HttpTransportMode.Sse };
        var catalog = new McpOAuthCredentialRequestCatalog([configuration]);
        var context = StoredSecretAccessExecutorTests.Request();
        var request = catalog.CreateRequest(new PhantomMcpTool
        {
            Connection = Tool(false).Connection,
            Transport = McpHttpTransport.Sse,
        }, context.Requestor, context.Use, context.PresentationScope);
        Assert.NotNull(request);
        Assert.NotEqual(McpOAuthCredentialAccessExecutor.DescribeCredential(streamable).LogicalIdentifier,
            request.Credential.LogicalIdentifier);
    }

    [Fact]
    public async Task McpOAuthComposition_CanRegisterRealExecutorBeforeAnyProviderConfiguration()
    {
        var configuration = Configuration(false);
        var context = StoredSecretAccessExecutorTests.Request();
        var request = new McpOAuthCredentialRequestCatalog([configuration])
            .CreateRequest(Tool(false), context.Requestor, context.Use, context.PresentationScope)!;
        var catalog = McpOAuthComposition.CreateCatalog(_ => null);
        await using var registrations = new CredentialAccessExecutorRegistry();
        var executor = McpOAuthComposition.RegisterExecutor(registrations, catalog, new MetadataOnlyBrowser());
        Assert.Empty((await executor.InspectAsync(request, TestContext.Current.CancellationToken)).Sources);
        catalog.RegisterConfiguration(configuration);
        Assert.Single((await executor.InspectAsync(request, TestContext.Current.CancellationToken)).Sources);
        Assert.Same(configuration.Cache, Assert.Single(catalog.GetConfigurations()).Cache);
    }

    [Fact]
    public void McpOAuthCatalog_DuplicateConfiguration_CannotRebindItsIdentityOrPhysicalPartition()
    {
        var store = new MetadataOnlyStore();
        var configuration = Configuration(false) with { Cache = new CredentialManagerTokenCache(store, "mcp-oauth:", "partition") };
        var catalog = new McpOAuthCredentialRequestCatalog([configuration]);
        catalog.RegisterConfiguration(configuration with
        {
            Scopes = configuration.Scopes.ToArray(),
            Cache = new CredentialManagerTokenCache(store, "mcp-oauth:", "partition"),
        });
        Assert.Single(catalog.GetConfigurations());
        Assert.Throws<InvalidOperationException>(() => catalog.RegisterConfiguration(configuration with
        {
            AccountEndpoint = new Uri("https://authority.test/different-account"),
        }));
        Assert.Throws<InvalidOperationException>(() => catalog.RegisterConfiguration(configuration with
        {
            BindToCallerDeclarations = true,
        }));
        Assert.Throws<InvalidOperationException>(() => catalog.RegisterConfiguration(configuration with
        {
            Cache = new CredentialManagerTokenCache(store, "mcp-oauth:", "other-partition"),
        }));
        Assert.Same(configuration.Cache, catalog.FindConfiguration(configuration.Identifier)!.Cache);
    }

    [Fact]
    public void McpOAuthCatalog_CopiesConfiguredAndReturnedScopes()
    {
        var scopes = new List<OAuthScope> { new() { Value = "read" } };
        var catalog = new McpOAuthCredentialRequestCatalog([Configuration(false) with { Scopes = scopes }]);
        scopes.Add(new() { Value = "other" });
        var context = StoredSecretAccessExecutorTests.Request();
        var request = catalog.CreateRequest(Tool(false), context.Requestor, context.Use, context.PresentationScope)!;
        Assert.Equal("read", Assert.Single(request.Scopes).Value);
        ((OAuthScope[])request.Scopes)[0] = new() { Value = "changed" };
        var later = catalog.CreateRequest(Tool(false), context.Requestor, context.Use, context.PresentationScope)!;
        Assert.Equal("read", Assert.Single(later.Scopes).Value);
    }

    [Fact]
    public async Task McpOAuthCatalog_FirstToolUse_RegistersThroughActualMetadataFactoryAndLazyExecutor()
    {
        var configuration = Configuration(false);
        var calls = 0;
        var catalog = McpOAuthComposition.CreateCatalog(_ =>
        {
            calls++;
            return configuration;
        });
        await using var registrations = new CredentialAccessExecutorRegistry();
        var executor = McpOAuthComposition.RegisterExecutor(registrations, catalog, new MetadataOnlyBrowser());
        Assert.Empty(catalog.GetConfigurations());
        var context = StoredSecretAccessExecutorTests.Request();
        var first = catalog.CreateRequest(Tool(false), context.Requestor, context.Use, context.PresentationScope)!;
        var second = catalog.CreateRequest(Tool(false), context.Requestor, context.Use, context.PresentationScope)!;
        Assert.Equal(1, calls);
        Assert.Equal(first.ProviderConfiguration, second.ProviderConfiguration);
        Assert.Single(catalog.GetConfigurations());
        Assert.Single((await executor.InspectAsync(first, TestContext.Current.CancellationToken)).Sources);
    }

    [Fact]
    public void McpOAuthCatalog_MetadataFactory_CannotSubstituteAnotherToolBinding()
    {
        var catalog = McpOAuthComposition.CreateCatalog(_ => Configuration(false) with
        {
            Endpoint = new Uri("https://other.test/mcp"),
        });
        var context = StoredSecretAccessExecutorTests.Request();
        Assert.Null(catalog.CreateRequest(Tool(false), context.Requestor, context.Use, context.PresentationScope));
        Assert.Empty(catalog.GetConfigurations());
    }

    [Theory]
    [InlineData("token", 1, false, false)]
    [InlineData("token", 2, false, false)]
    [InlineData("token", 2, true, false)]
    [InlineData("authority", 1, false, false)]
    [InlineData("authority", 2, false, false)]
    [InlineData("authority", 2, true, false)]
    [InlineData("token", 2, false, true)]
    [InlineData("authority", 2, false, true)]
    public void McpOAuthCatalog_CanonicalAbsentPins_DoNotReuseDeclaredPinsRegardlessOfRegistrationOrder(
        string field, int pinCount, bool absentFirst, bool useFactoryDelegate)
    {
        var store = new MetadataOnlyStore();
        var catalog = useFactoryDelegate
            ? McpOAuthComposition.CreateCatalog(new McpOAuthProviderConfigurationFactory(store).Create)
            : McpOAuthComposition.CreateCatalog(store);
        var context = StoredSecretAccessExecutorTests.Request();
        McpOAuthCredentialUseRequest Request(string? pin)
        {
            var tool = Tool(false);
            var connection = Assert.IsType<OAuthConnection>(tool.Connection);
            if (field == "authority") { tool.Connection = PhantomOAuthConnection.From(connection, pin); }
            else { connection.TokenUrl = pin!; }
            return Assert.IsType<McpOAuthCredentialUseRequest>(
                catalog.CreateRequest(tool, context.Requestor, context.Use, context.PresentationScope));
        }

        var before = absentFirst ? Request(null) : null;
        var declared = Enumerable.Range(0, pinCount)
            .Select(index => Request($"https://pin-{index}.test/{(field == "token" ? "token" : "")}")).ToArray();
        var absent = Request(null);
        var repeated = Request(null);

        Assert.Equal(absent.ProviderConfiguration, repeated.ProviderConfiguration);
        if (before is not null) { Assert.Equal(before.ProviderConfiguration, absent.ProviderConfiguration); }
        var discoveryConfiguration = catalog.FindConfiguration(absent.ProviderConfiguration)!;
        Assert.Null(discoveryConfiguration.AuthorizationServer);
        Assert.Null(discoveryConfiguration.ExpectedTokenEndpoint);
        foreach (var pinned in declared)
        {
            Assert.NotEqual(pinned.ProviderConfiguration, absent.ProviderConfiguration);
            Assert.NotEqual(pinned.Credential.LogicalIdentifier, absent.Credential.LogicalIdentifier);
            Assert.NotEqual(pinned.Sources[0].Identifier, absent.Sources[0].Identifier);
            Assert.False(discoveryConfiguration.Cache.SharesPartitionWith(
                catalog.FindConfiguration(pinned.ProviderConfiguration)!.Cache));
        }
        Assert.Equal(pinCount + 1, catalog.GetConfigurations().Count);
    }

    [Fact]
    public void McpOAuthCatalog_TrustedAdvancedOverride_RemainsExplicitAndAmbiguityFailsClosed()
    {
        var first = Configuration(false) with { ExpectedTokenEndpoint = new Uri("https://pin-a.test/token") };
        var context = StoredSecretAccessExecutorTests.Request();
        var catalog = McpOAuthComposition.CreateCatalog(_ => first);
        Assert.NotNull(catalog.CreateRequest(Tool(false), context.Requestor, context.Use, context.PresentationScope));
        catalog.RegisterConfiguration(first with
        {
            Identifier = new() { Digest = new string('c', 64) },
            ExpectedTokenEndpoint = new Uri("https://pin-b.test/token"),
        });

        Assert.Null(catalog.CreateRequest(Tool(false), context.Requestor, context.Use, context.PresentationScope));
        Assert.Equal(2, catalog.GetConfigurations().Count);
    }

    private static McpTool Tool(bool confidential) => new()
    {
        ServerName = "private-server",
        Connection = new OAuthConnection
        {
            Endpoint = "https://resource.test/mcp",
            ClientId = "private-client",
            ClientSecret = confidential ? "${SECRET:private-client-secret}" : null!,
            Scopes = ["read"],
        },
    };

    private static McpOAuthProviderConfiguration Configuration(bool confidential) => new()
    {
        Identifier = new() { Digest = new string('a', 64) },
        Endpoint = new Uri("https://resource.test/mcp"),
        AuthorizationServer = new Uri("https://authority.test/"),
        AccountEndpoint = new Uri("https://authority.test/account"),
        ClientAuthentication = confidential
            ? new ConfidentialOAuthClient
            {
                Client = new() { Value = "private-client" },
                ClientSecret = new() { Name = "private-client-secret" },
            }
            : new PublicOAuthClient { Client = new() { Value = "private-client" } },
        Scopes = [new() { Value = "read" }],
        Source = new() { Digest = new string('b', 64) },
        Cache = new CredentialManagerTokenCache(new MetadataOnlyStore(), "mcp-oauth:", "private-partition"),
        CreateHttpHandler = () => throw new InvalidOperationException("Metadata cannot create HTTP sessions."),
    };

    private sealed class MetadataOnlyStore : IPlatformSecretStore
    {
        public Task<System.Security.SecureString?> ReadAsync(string name, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Metadata cannot read material.");
        public Task WriteAsync(string name, System.Security.SecureString value, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Metadata cannot write material.");
        public Task DeleteAsync(string name, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Metadata cannot delete material.");
        public Task<IReadOnlyList<string>> EnumerateNamesAsync(string prefix, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Metadata catalog cannot inspect private storage.");
    }

    private sealed class MetadataOnlyBrowser : ISystemBrowserLauncher
    {
        public void Open(Uri uri) => throw new InvalidOperationException("Metadata composition cannot open a browser.");
    }
}
