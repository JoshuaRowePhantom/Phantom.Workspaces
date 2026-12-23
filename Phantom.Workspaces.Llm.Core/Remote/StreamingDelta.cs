using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Remote;

public static class AgentSessionProtocol
{
    public const int Version = 3;
}

internal sealed record RemoteRunningContentDelta(
    ContentOccurrence Content, RunningContentChangeKind Kind, int Index, JsonElement? Value);

internal sealed record RemoteRunningMessageDelta(
    MessageOccurrence Message, RunningMessageChangeKind Kind, int Index, int OldIndex,
    JsonElement? Item, IReadOnlyList<RemoteRunningContentDelta> Contents);

internal sealed record StreamingDeltaEvent : AgentSessionServerEvent
{
    public override string Type => "streaming-delta";
    public required string RunId { get; init; }
    public required long BaseRevision { get; init; }
    public required long Revision { get; init; }
    public required IReadOnlyList<RemoteRunningMessageDelta> Changes { get; init; }

    internal static StreamingDeltaEvent FromOwned(string runId, RunningDeltaEnvelope envelope)
        => new()
        {
            RunId = runId,
            BaseRevision = envelope.BaseRevision,
            Revision = envelope.Revision,
            Changes = envelope.Changes.Select(change => new RemoteRunningMessageDelta(
                change.Message, change.Kind, change.Index, change.OldIndex,
                change.Item is null ? null : JsonSerializer.SerializeToElement(
                    change.Item with { Contents = [] }, AIJsonUtilities.DefaultOptions),
                change.Contents.Select(content => new RemoteRunningContentDelta(content.Content, content.Kind,
                    content.Index, content.OwnedValue is null ? null : JsonSerializer.SerializeToElement<AIContent>(
                        content.OwnedValue, AIJsonUtilities.DefaultOptions))).ToArray())).ToArray(),
        };

    internal RunningDeltaEnvelope Decode()
        => new(this.BaseRevision, this.Revision, this.Changes.Select(change => new RunningMessageDelta(
            change.Message, change.Kind, change.Index, change.OldIndex,
            change.Item?.Deserialize<AgentChatHistoryItem>(AIJsonUtilities.DefaultOptions),
            change.Contents.Select(content => new RunningContentDelta(content.Content, content.Kind, content.Index,
                content.Value?.Deserialize<AIContent>(AIJsonUtilities.DefaultOptions))).ToArray(),
            IsContentDelta: true)).ToArray());

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(this.RunId) || this.BaseRevision < 0 || this.Revision <= this.BaseRevision ||
            this.Changes is null)
            throw new RemoteAgentProtocolException("Invalid streaming delta envelope.");
        foreach (var change in this.Changes)
        {
            if (change.Message.Value <= 0 || change.Index < 0 || !Enum.IsDefined(change.Kind) ||
                change.Kind == RunningMessageChangeKind.Move && change.OldIndex < 0 ||
                change.Kind == RunningMessageChangeKind.Append && change.Item is null ||
                change.Item is { ValueKind: not JsonValueKind.Object } || change.Contents is null)
                throw new RemoteAgentProtocolException("Invalid streaming message delta.");
            foreach (var content in change.Contents)
                if (content.Content.Value <= 0 || content.Index < 0 || !Enum.IsDefined(content.Kind) ||
                    content.Kind != RunningContentChangeKind.Remove && content.Value is null ||
                    content.Value is { ValueKind: not JsonValueKind.Object })
                    throw new RemoteAgentProtocolException("Invalid streaming content delta.");
        }
    }
}
