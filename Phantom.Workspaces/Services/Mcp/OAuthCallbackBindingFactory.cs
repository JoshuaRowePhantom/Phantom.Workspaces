using System.Net;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Phantom.Workspaces.Llm.Interfaces.Access;
using Phantom.Workspaces.Llm.Interfaces.Access.Execution;

namespace Phantom.Workspaces.Services.Mcp;

internal sealed class OAuthCallbackBindingFactory(Func<OAuthCallbackBinding, CancellationToken, ValueTask>? onBound = null)
{
    internal async ValueTask<OAuthCallbackBinding> BindAsync(
        IProviderAcquisitionOperation operation,
        ProviderInteractionPermit executionProof,
        CancellationToken cancellationToken,
        McpOAuthCallbackTemplate? template = null)
    {
        bool IsAuthorized() => executionProof is not null &&
            operation.ExecutorKind is CredentialExecutorKind.OAuth or CredentialExecutorKind.McpOAuth &&
            operation.CompatibilityKey.Protocol == ProviderProtocolKind.OAuth &&
            executionProof.AuthorizesProvider(operation.ExecutorKind, operation.CompatibilityKey) &&
            executionProof.Authorizes(operation.RequestIdentifier, operation.Revision, operation.ExecutorKind,
                operation.AcquisitionGeneration, operation.CompatibilityKey);
        if (!IsAuthorized()) { throw new InvalidOperationException("OAuth callback binding is not authorized."); }
        if (template is not null && operation.ExecutorKind != CredentialExecutorKind.McpOAuth)
            throw new InvalidOperationException("A callback template requires MCP OAuth.");
        var binding = await OAuthCallbackBinding.StartAsync(operation, executionProof,
            template ?? McpOAuthCallbackTemplate.Automatic, cancellationToken).ConfigureAwait(false);
        try
        {
            if (onBound is not null) { await onBound(binding, cancellationToken).ConfigureAwait(false); }
            if (!IsAuthorized() || cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("OAuth callback binding is no longer authorized.");
            }
            return binding;
        }
        catch
        {
            await binding.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

internal sealed class OAuthCallbackBinding : IAsyncDisposable
{
    private readonly WebApplication application;
    private readonly McpOAuthCallbackTemplate template;
    private readonly CredentialExecutorKind executorKind;
    private readonly ProviderAcquisitionKey acquisitionKey;
    private readonly UserAuthorizationRequestIdentifier requestIdentifier;
    private readonly long revision;
    private readonly Guid acquisitionGeneration;
    private readonly ProviderInteractionPermit executionProof;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Channel<OAuthCallbackRequest> requests = Channel.CreateBounded<OAuthCallbackRequest>(
        new BoundedChannelOptions(1) { AllowSynchronousContinuations = false, SingleReader = true });
    private readonly object gate = new();
    private readonly TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? disposal;
    private CancellationTokenRegistration cancellationRegistration;
    private bool closed;
    private Uri? redirectUri;

    private OAuthCallbackBinding(
        WebApplication application,
        IProviderAcquisitionOperation operation,
        ProviderInteractionPermit executionProof,
        McpOAuthCallbackTemplate template)
    {
        this.application = application;
        this.template = template;
        this.executorKind = operation.ExecutorKind;
        this.acquisitionKey = operation.CompatibilityKey;
        this.requestIdentifier = operation.RequestIdentifier;
        this.revision = operation.Revision;
        this.acquisitionGeneration = operation.AcquisitionGeneration;
        this.executionProof = executionProof;
    }

    internal Uri RedirectUri => this.redirectUri ?? throw new InvalidOperationException("OAuth callback binding is not ready.");
    internal event Action<OAuthCallbackBinding>? Disposed;
    internal bool IsListening { get { lock (this.gate) { return !this.closed && this.redirectUri is not null; } } }
    internal bool IsActive => this.IsListening &&
        this.executionProof.AuthorizesProvider(this.executorKind, this.acquisitionKey) &&
        this.executionProof.Authorizes(this.requestIdentifier, this.revision, this.executorKind,
            this.acquisitionGeneration, this.acquisitionKey);

    internal bool Authorizes(IProviderAcquisitionOperation operation) => this.IsActive &&
        this.executorKind == operation.ExecutorKind && this.acquisitionKey == operation.CompatibilityKey &&
        this.requestIdentifier == operation.RequestIdentifier && this.revision == operation.Revision &&
        this.acquisitionGeneration == operation.AcquisitionGeneration;

    internal static async ValueTask<OAuthCallbackBinding> StartAsync(
        IProviderAcquisitionOperation operation,
        ProviderInteractionPermit executionProof,
        McpOAuthCallbackTemplate template,
        CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, template.Port);
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
        });
        var application = builder.Build();
        var binding = new OAuthCallbackBinding(application, operation, executionProof, template);
        application.Run(binding.HandleAsync);
        try
        {
            await application.StartAsync(cancellationToken).ConfigureAwait(false);
            var addresses = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
            var address = addresses?.SingleOrDefault() ?? throw new InvalidOperationException("OAuth callback binding is unavailable.");
            binding.redirectUri = template.Resolve(new Uri(address).Port);
            binding.cancellationRegistration = cancellationToken.Register(binding.Close);
            cancellationToken.ThrowIfCancellationRequested();
            return binding;
        }
        catch (IOException) when (template.Port != 0 && !cancellationToken.IsCancellationRequested)
        {
            await binding.DisposeAsync().ConfigureAwait(false);
            throw new McpOAuthCallbackUnavailableException();
        }
        catch
        {
            await binding.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal ValueTask<OAuthCallbackRequest> ReceiveAsync() => this.requests.Reader.ReadAsync(this.lifetime.Token);

    internal void Close()
    {
        lock (this.gate)
        {
            if (this.closed) { return; }
            this.closed = true;
        }
        _ = this.StopCoreAsync();
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? leader = null;
        Task task;
        lock (this.gate)
        {
            if (this.disposal is null)
            {
                this.disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                leader = this.disposal;
            }
            task = this.disposal.Task;
        }
        if (leader is not null) { _ = this.DisposeCoreAsync(leader); }
        return new ValueTask(task);
    }

    private async Task StopCoreAsync()
    {
        try
        {
            try { await this.lifetime.CancelAsync().ConfigureAwait(false); }
            finally
            {
                this.requests.Writer.TryComplete();
                await this.application.StopAsync().ConfigureAwait(false);
            }
            this.stopping.TrySetResult();
        }
        catch (Exception exception) { this.stopping.TrySetException(exception); }
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            this.Close();
            try { await this.stopping.Task.ConfigureAwait(false); }
            finally
            {
                try { await this.application.DisposeAsync().ConfigureAwait(false); }
                finally
                {
                    try { await this.cancellationRegistration.DisposeAsync().ConfigureAwait(false); }
                    finally { this.lifetime.Dispose(); }
                }
            }
            this.Disposed?.Invoke(this);
            this.Disposed = null;
            completion.TrySetResult();
        }
        catch (Exception exception) { completion.TrySetException(exception); }
    }

    private async Task HandleAsync(HttpContext context)
    {
        if (context.Request.Method != HttpMethods.Get)
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }
        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var redirect = this.redirectUri;
        var callback = redirect is not null && rawTarget is not null ? this.template.Match(redirect, rawTarget) : null;
        if (callback is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var request = new OAuthCallbackRequest(callback);
        if (!this.requests.Writer.TryWrite(request))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, this.lifetime.Token);
        try
        {
            context.Response.StatusCode = await request.Response.Task.WaitAsync(cancellation.Token).ConfigureAwait(false);
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync("<html><body>You may close this window.</body></html>", cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            context.Abort();
        }
        finally
        {
            request.Sent.TrySetResult();
        }
    }
}

internal sealed class OAuthCallbackRequest(Uri uri)
{
    internal Uri Uri { get; } = uri;
    internal TaskCompletionSource<int> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task CompleteAsync(bool matched)
    {
        this.Response.TrySetResult(matched ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
        return this.Sent.Task;
    }
}
