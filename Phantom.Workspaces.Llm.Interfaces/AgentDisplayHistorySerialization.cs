using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Interfaces;

public static class AgentDisplayHistorySerialization
{
    private const string LazyPayloadProperty = "phantomDisplayToolPayload";
    public static void MarkLazyPayloads(AgentDisplayHistoryMessage row)
    {
        foreach (var reference in row.ToolPayloads)
        {
            var content = row.Message.Contents[reference.ContentIndex];
            MarkLazyPayload(content, reference);
        }
    }

    public static void MarkLazyPayload(AIContent content, AgentDisplayToolPayloadReference reference)
    {
        content.AdditionalProperties ??= [];
        content.AdditionalProperties[LazyPayloadProperty] = JsonSerializer.Serialize(reference);
    }

    public static AgentDisplayToolPayloadReference? LazyPayloadReference(AIContent content)
        => content.AdditionalProperties?.TryGetValue(LazyPayloadProperty, out var value) == true && value is not null
            ? JsonSerializer.Deserialize<AgentDisplayToolPayloadReference>(value.ToString()!) : null;

    public const int ProjectionVersion = 1;
    public const int MaximumPageMessages = 200;
    public const int MaximumPageBytes = 4 * 1024 * 1024;

    public static AgentDisplayHistoryMessage CreateProjection(
        ChatMessage message,
        AgentDisplayHistoryPosition position)
    {
        var contents = new List<AIContent>(message.Contents.Count);
        var references = new List<AgentDisplayToolPayloadReference>();
        for (var index = 0; index < message.Contents.Count; index++)
        {
            var content = message.Contents[index];
            contents.Add(content switch
            {
                FunctionCallContent call => new FunctionCallContent(call.CallId, call.Name, null)
                {
                    AdditionalProperties = call.AdditionalProperties,
                },
                FunctionResultContent result => new FunctionResultContent(result.CallId, null)
                {
                    AdditionalProperties = result.AdditionalProperties,
                },
                _ => content,
            });
            if (content is FunctionCallContent or FunctionResultContent)
                references.Add(new()
                {
                    Occurrence = position.Occurrence,
                    ContentIndex = index,
                });
        }

        return new()
        {
            Position = position,
            Message = new ChatMessage(message.Role, contents)
            {
                AuthorName = message.AuthorName,
                MessageId = message.MessageId,
                CreatedAt = message.CreatedAt,
                AdditionalProperties = message.AdditionalProperties,
            },
            ToolPayloads = references.ToArray(),
        };
    }

    public static string SerializeProjection(
        ChatMessage message,
        AgentDisplayHistoryPosition position)
        => JsonSerializer.Serialize(CreateProjection(message, position), AIJsonUtilities.DefaultOptions);

    public static AgentDisplayHistoryMessage DeserializeProjection(string projection)
        => JsonSerializer.Deserialize<AgentDisplayHistoryMessage>(projection, AIJsonUtilities.DefaultOptions)
            ?? throw new JsonException("Stored display projection is empty.");

    public static AIContent DeserializeToolPayload(string payload)
    {
        var content = JsonSerializer.Deserialize<AIContent>(payload, AIJsonUtilities.DefaultOptions);
        return content is FunctionCallContent or FunctionResultContent ? content
            : throw new InvalidOperationException("The addressed content is not a tool payload.");
    }

    public static (int Messages, int Bytes) PageLimits(ReadAgentDisplayHistoryRequest request)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaximumMessages);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaximumBytes);
        return (Math.Min(request.MaximumMessages, MaximumPageMessages),
            Math.Min(request.MaximumBytes, MaximumPageBytes));
    }

    public static int Utf8Bytes(string value) => Encoding.UTF8.GetByteCount(value);
}
