using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Llm.Interfaces.Access.Execution;
using Phantom.Workspaces.Services.Mcp;

namespace Phantom.Workspaces.Tests.Mcp;

public sealed class OAuthCallbackBindingFactoryTests
{
    [Theory]
    [InlineData("http://127.0.0.1/callback")]
    [InlineData("http://127.0.0.1:0/callback")]
    [InlineData("http://127.0.0.1:+/callback")]
    [InlineData("http://127.0.0.1:65536/callback")]
    [InlineData("http://127.0.0.1:%7Bport%7D/callback")]
    [InlineData("http://127.0.0.1:{port}0/callback")]
    [InlineData("http://localhost:{port}/callback")]
    [InlineData("http://[::1]:{port}/callback")]
    [InlineData("http://user@127.0.0.1:{port}/callback")]
    [InlineData("https://127.0.0.1:{port}/callback")]
    [InlineData("http://127.0.0.1:{port}/{port}")]
    [InlineData("http://127.0.0.1:{port}/callback#fragment")]
    [InlineData("http://127.0.0.1:{port}/callback?%73tate=fixed")]
    [InlineData("http://127.0.0.1:{port}/callback?a=1&%61=2")]
    [InlineData(" http://127.0.0.1:{port}/callback")]
    public void ExplicitTemplate_RejectsUnsupportedOrAmbiguousValues(string value)
    {
        var error = Assert.Throws<FormatException>(() => McpOAuthCallbackTemplate.Parse(value));
        Assert.DoesNotContain(value, error.Message);
    }

    [Fact]
    public async Task Binding_TemplateRetainsOwnedPortAndLiteralRouteAndQuery()
    {
        const string route = "/return+%2B%20%7Bport%7D?b=literal+%2B&a=%41";
        var operation = new Operation(CredentialExecutorKind.McpOAuth);
        var token = TestContext.Current.CancellationToken;
        var factory = new OAuthCallbackBindingFactory();
        await using var binding = await factory.BindAsync(operation, Proof(operation), token,
            McpOAuthCallbackTemplate.Parse("http://127.0.0.1:{port}" + route));
        var port = binding.RedirectUri.Port;
        Assert.Equal($"http://127.0.0.1:{port}{route}", binding.RedirectUri.ToString());
        using var client = new HttpClient();
        using var invalid = await client.GetAsync($"http://127.0.0.1:{port}/callback?b=literal+%2B&a=A", token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var responseTask = client.GetAsync(McpOAuthCallbackTemplate.LiteralUri(
            binding.RedirectUri + "&state=synthetic&code=synthetic"), token);
        var request = await binding.ReceiveAsync();
        Assert.Equal("?b=literal+%2B&a=%41&state=synthetic&code=synthetic", request.Uri.Query);
        await request.CompleteAsync(matched: true);
        using var response = await responseTask;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Binding_OccupiedFixedPortDoesNotFallBack()
    {
        var operation = new Operation(CredentialExecutorKind.McpOAuth);
        var token = TestContext.Current.CancellationToken;
        var factory = new OAuthCallbackBindingFactory();
        await using var first = await factory.BindAsync(operation, Proof(operation), token);
        var port = first.RedirectUri.Port;
        var policy = McpOAuthCallbackTemplate.Parse($"http://127.0.0.1:{port}/registered");
        var error = await Assert.ThrowsAsync<McpOAuthCallbackUnavailableException>(
            () => factory.BindAsync(operation, Proof(operation), token, policy).AsTask());
        Assert.DoesNotContain(first.RedirectUri.ToString(), error.Message);
        await first.DisposeAsync();
        await using var fixedBinding = await factory.BindAsync(operation, Proof(operation), token, policy);
        Assert.Equal($"http://127.0.0.1:{port}/registered", fixedBinding.RedirectUri.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Binding_OwnsActualEphemeralPortAndReturnsOnlySafeBrowserResponse(bool mcp)
    {
        var operation = new Operation(mcp ? CredentialExecutorKind.McpOAuth : CredentialExecutorKind.OAuth);
        var factory = new OAuthCallbackBindingFactory();
        await using var binding = await factory.BindAsync(operation, Proof(operation), TestContext.Current.CancellationToken);
        Assert.Equal("127.0.0.1", binding.RedirectUri.Host);
        Assert.True(binding.RedirectUri.Port > 0);
        Assert.True(binding.IsListening);
        var competing = new TcpListener(IPAddress.Loopback, binding.RedirectUri.Port);
        try { Assert.Throws<SocketException>(competing.Start); }
        finally { competing.Stop(); }
        using var client = new HttpClient();
        var responseTask = client.GetAsync(new Uri(binding.RedirectUri, "?code=private-code&state=private-state"), TestContext.Current.CancellationToken);
        var request = await binding.ReceiveAsync();
        Assert.Equal(binding.RedirectUri.AbsolutePath, request.Uri.AbsolutePath);
        Assert.Equal("private-state", System.Web.HttpUtility.ParseQueryString(request.Uri.Query)["state"]);
        Assert.Equal("private-code", System.Web.HttpUtility.ParseQueryString(request.Uri.Query)["code"]);
        await request.CompleteAsync(matched: true);
        using var response = await responseTask;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("private-", body);
        await binding.DisposeAsync();
        Assert.False(binding.IsListening);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(binding.RedirectUri, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Binding_RejectsUnconsumedAndWrongExecutorProofsBeforeAllocatingListener()
    {
        var operation = new Operation(CredentialExecutorKind.OAuth);
        var factory = new OAuthCallbackBindingFactory();
        var rowPermit = new ProviderInteractionPermit(operation.RequestIdentifier, operation.Revision, operation.ExecutorKind,
            operation.AcquisitionGeneration, operation.CompatibilityKey, () => true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.BindAsync(operation, rowPermit, TestContext.Current.CancellationToken).AsTask());
        var wrong = new ProviderInteractionPermit(operation.RequestIdentifier, operation.Revision, CredentialExecutorKind.McpOAuth,
            operation.AcquisitionGeneration, operation.CompatibilityKey, () => true).BindExecution(() => true, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.BindAsync(operation, wrong, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task Binding_CancellationClosesOwnedServerAndPendingReceive()
    {
        var operation = new Operation(CredentialExecutorKind.OAuth);
        using var cancellation = new CancellationTokenSource();
        await using var binding = await new OAuthCallbackBindingFactory().BindAsync(operation, Proof(operation), cancellation.Token);
        var receive = binding.ReceiveAsync().AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive);
        await binding.DisposeAsync();
        Assert.False(binding.IsListening);
    }

    [Fact]
    public async Task Binding_CannotAuthorizeAnAttemptFromAnotherAcquisitionGeneration()
    {
        var operation = new Operation(CredentialExecutorKind.OAuth);
        var other = new Operation(CredentialExecutorKind.OAuth);
        await using var binding = await new OAuthCallbackBindingFactory().BindAsync(operation, Proof(operation), TestContext.Current.CancellationToken);
        Assert.Throws<InvalidOperationException>(() => new McpOAuthAttempt(
            new Browser(), new Uri("https://authority.test/authorize?state=private-state"), binding, other));
        Assert.True(binding.IsListening);
    }

    private sealed class Browser : ISystemBrowserLauncher
    {
        public void Open(Uri uri) => throw new InvalidOperationException("Binding validation must not open a browser.");
    }

    private static ProviderInteractionPermit Proof(Operation operation) => new ProviderInteractionPermit(
        operation.RequestIdentifier, operation.Revision, operation.ExecutorKind,
        operation.AcquisitionGeneration, operation.CompatibilityKey, () => true).BindExecution(() => true, TestContext.Current.CancellationToken);

    private sealed class Operation(CredentialExecutorKind kind) : IProviderAcquisitionOperation
    {
        public ProviderAcquisitionKey CompatibilityKey { get; } = new()
        {
            Configuration = new() { Digest = new string('a', 64) },
            Source = new() { Digest = new string('b', 64) },
            Account = new() { Digest = new string('c', 64) },
            Protocol = ProviderProtocolKind.OAuth,
        };
        public UserAuthorizationRequestIdentifier RequestIdentifier { get; } = new() { Value = Guid.NewGuid() };
        public long Revision => 1;
        public CredentialExecutorKind ExecutorKind => kind;
        public Guid AcquisitionGeneration { get; } = Guid.NewGuid();
        public ValueTask<ProviderAcquisitionOutcome> ExecuteAsync(ProviderAcquisitionCommitContext commitContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The binding factory must not execute provider work.");
    }
}
