using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Data.Web.Client;

public sealed class WebAgentPersistenceStore : IAgentPersistenceStore, IAgentDisplayHistoryStore, IAgentDisplayHistoryWriter
{
    private static readonly JsonSerializerOptions SerializerOptions = AIJsonUtilities.DefaultOptions;

    private sealed record AgentSessionIdRequest(string AgentSessionId);

    private readonly HttpClient httpClient;
    private readonly WebAgentDisplayHistoryClient displayHistory;

    public WebAgentPersistenceStore(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        this.httpClient = httpClient;
        this.displayHistory = new(httpClient);
    }

    public ValueTask<AgentDisplayHistorySnapshot> OpenDisplayHistoryAsync(
        ReadMessagesRequest request,
        CancellationToken cancellationToken = default)
        => this.displayHistory.SendAsync<ReadMessagesRequest, AgentDisplayHistorySnapshot>(
            "/agent/persistence/display/open", request, cancellationToken);

    public ValueTask<AgentDisplayHistoryPage> ReadDisplayHistoryAsync(
        ReadAgentDisplayHistoryRequest request,
        CancellationToken cancellationToken = default)
        => this.displayHistory.SendAsync<ReadAgentDisplayHistoryRequest, AgentDisplayHistoryPage>(
            "/agent/persistence/display/page", request, cancellationToken);

    public ValueTask<AIContent> ReadDisplayToolPayloadAsync(
        ReadAgentDisplayToolPayloadRequest request,
        CancellationToken cancellationToken = default)
        => this.displayHistory.SendAsync<ReadAgentDisplayToolPayloadRequest, AIContent>(
            "/agent/persistence/display/tool", request, cancellationToken);

    public async ValueTask ReleaseDisplayHistoryAsync(
        AgentDisplayHistorySnapshot snapshot,
        CancellationToken cancellationToken = default)
        => _ = await this.displayHistory.SendAsync<AgentDisplayHistorySnapshot, bool>(
            "/agent/persistence/display/release", snapshot, cancellationToken).ConfigureAwait(false);

    public async ValueTask StoreAsync(StoreRequestAgent request, CancellationToken cancellationToken = default)
    {
        var dto = new StoreAgentRequest
        {
            Agent = ToDto(request.Agent),
            NewMessages = request.NewMessages,
        };

        using var response = await this.httpClient
            .PostAsJsonAsync("/agent/persistence/store", dto, SerializerOptions, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public ValueTask<AgentDisplayHistoryCommit> StoreDisplayHistoryAsync(
        StoreRequestAgent request, CancellationToken cancellationToken = default)
        => this.displayHistory.SendAsync<StoreAgentRequest, AgentDisplayHistoryCommit>(
            "/agent/persistence/store",
            new() { Agent = ToDto(request.Agent), NewMessages = request.NewMessages, IncludeDisplayCommit = true },
            cancellationToken);

    public ValueTask<bool> SupportsDisplayHistoryWritesAsync(CancellationToken cancellationToken = default)
        => this.displayHistory.SupportsWritesAsync(cancellationToken);

    public async ValueTask<PersistedAgent?> RestoreAsync(
        RestoreRequest request,
        CancellationToken cancellationToken = default)
    {
        using var response = await this.httpClient
            .PostAsJsonAsync(
                "/agent/persistence/restore",
                new AgentSessionIdRequest(request.AgentSessionId),
                SerializerOptions,
                cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        var dto = await response.Content
            .ReadFromJsonAsync<PersistedAgentDto>(SerializerOptions, cancellationToken)
            .ConfigureAwait(false);

        return dto is null ? null : FromDto(dto);
    }

    public async ValueTask<ChatMessage[]> ReadMessagesAsync(
        ReadMessagesRequest request,
        CancellationToken cancellationToken = default)
    {
        using var response = await this.httpClient
            .PostAsJsonAsync(
                "/agent/persistence/messages",
                new AgentSessionIdRequest(request.AgentSessionId),
                SerializerOptions,
                cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var result = await response.Content
            .ReadFromJsonAsync<ReadMessagesResponse>(SerializerOptions, cancellationToken)
            .ConfigureAwait(false);

        return result?.Messages ?? [];
    }

    public async ValueTask AddSubAgentLinkAsync(
        string parentSessionId,
        string childSessionId,
        CancellationToken cancellationToken = default)
    {
        var dto = new AddSubAgentLinkRequest
        {
            ParentSessionId = parentSessionId,
            ChildSessionId = childSessionId,
        };

        using var response = await this.httpClient
            .PostAsJsonAsync("/agent/persistence/sub-agent-links/add", dto, SerializerOptions, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async ValueTask<IReadOnlyList<AgentSessionId>> ReadSubAgentChildIdsAsync(
        string parentSessionId,
        CancellationToken cancellationToken = default)
    {
        using var response = await this.httpClient
            .PostAsJsonAsync(
                "/agent/persistence/sub-agent-links/read",
                new ReadSubAgentChildIdsRequest { ParentSessionId = parentSessionId },
                SerializerOptions,
                cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var result = await response.Content
            .ReadFromJsonAsync<ReadSubAgentChildIdsResponse>(SerializerOptions, cancellationToken)
            .ConfigureAwait(false);

        return result?.ChildSessionIds.Select(static id => new AgentSessionId(id)).ToList()
            ?? (IReadOnlyList<AgentSessionId>)Array.Empty<AgentSessionId>();
    }

    private static PersistedAgentDto ToDto(PersistedAgent agent) => new()
    {
        AgentSessionId = agent.AgentSessionId,
        AgentSessionJson = agent.AgentSessionJson is null
            ? null
            : JsonDocument.Parse(agent.AgentSessionJson.ToJson()).RootElement,
        AgentDefinitionJson = agent.AgentDefinitionJson is null
            ? null
            : JsonDocument.Parse(agent.AgentDefinitionJson.ToJson()).RootElement,
        CopilotSdkSessionId = agent.CopilotSdkSessionId,
        LastUpdatedUtc = agent.LastUpdatedUtc,
        SubAgentLifecycleState = agent.SubAgentLifecycleState,
    };

    private static PersistedAgent FromDto(PersistedAgentDto dto) => new()
    {
        AgentSessionId = dto.AgentSessionId,
        AgentSessionJson = dto.AgentSessionJson is null
            ? null
            : BsonDocument.Parse(dto.AgentSessionJson.Value.GetRawText()),
        AgentDefinitionJson = dto.AgentDefinitionJson is null
            ? null
            : BsonDocument.Parse(dto.AgentDefinitionJson.Value.GetRawText()),
        CopilotSdkSessionId = dto.CopilotSdkSessionId,
        LastUpdatedUtc = dto.LastUpdatedUtc,
        SubAgentLifecycleState = dto.SubAgentLifecycleState,
    };
}
