using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Data.Web.Client;

internal sealed class WebAgentDisplayHistoryClient(HttpClient client)
{
    internal async ValueTask<bool> SupportsWritesAsync(CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(
            "/agent/persistence/display/capabilities", cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return false;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<bool>(
            AIJsonUtilities.DefaultOptions, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<TResponse> SendAsync<TRequest, TResponse>(
        string path,
        TRequest request,
        CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync(
            path,
            request,
            AIJsonUtilities.DefaultOptions,
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new KeyNotFoundException("Display snapshot or tool payload is no longer available.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TResponse>(
            AIJsonUtilities.DefaultOptions,
            cancellationToken).ConfigureAwait(false)
            ?? throw new JsonException("Display history endpoint returned an empty response.");
    }
}
