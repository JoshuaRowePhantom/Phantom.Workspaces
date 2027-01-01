using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;
using Phantom.Workspaces.Llm.Interfaces;
using Phantom.Workspaces.Llm.Remote;

namespace Phantom.Workspaces.Services.AgentSessions;

internal sealed partial class RemoteAgentSessionLease
{
    private sealed record CanonicalHistoryBody(Guid StreamId, AgentChatHistoryItem Metadata, Task Durability);
    private readonly ConditionalWeakTable<AgentChatHistoryItem, CanonicalHistoryBody> canonicalHistoryBodies = new();

    private AgentChatPresentationSource.Append? CaptureCanonicalHistoryChange(NotifyCollectionChangedEventArgs change)
        // Source callbacks acquire runtime admission, so this lookup must precede the runtime gate.
        => (this.Chat.GetService(typeof(IAgentChatPresentationSource)) as AgentChatPresentationSource)?
            .CaptureCanonicalChange(change);

    private void BindCanonicalHistoryBodies(AgentChatHistoryItem[] items, AgentChatPresentationSource.Append? change)
    {
        if (change?.After is not { } cursor || change.Durability is not { } durability) return;
        if (change.Rows.Length != items.Length)
            throw new InvalidDataException("Canonical history receipt does not match the captured source mutation.");
        for (var index = 0; index < items.Length; index++)
        {
            // Project(row) may itself be shared. Clone only its metadata before adding lazy markers.
            var projection = AgentDisplayHistorySerialization.DeserializeProjection(JsonSerializer.Serialize(
                AgentChatPresentationSource.Subscription.Project(change.Rows[index]), AIJsonUtilities.DefaultOptions));
            AgentDisplayHistorySerialization.MarkLazyPayloads(projection);
            this.canonicalHistoryBodies.Add(items[index], new(cursor.StreamId,
                items[index] with { Contents = projection.Message.Contents.ToArray() }, durability));
        }
    }

    private CanonicalHistoryBody? HistoryBody(AgentChatHistoryItem item)
        => this.canonicalHistoryBodies.TryGetValue(item, out var body) ? body : null;

    private CapturedRunningPublication CreateHistoryPublication(int position)
    {
        var item = this.preparedHistory[position];
        var promotion = this.preparedHistoryPromotions.GetValueOrDefault(position);
        var canonical = this.HistoryBody(item);
        AgentSessionServerEvent Encode(AgentChatHistoryItem value) => new HistoryAppendedEvent
        {
            Item = JsonSerializer.SerializeToElement(value, AIJsonUtilities.DefaultOptions),
            Promotion = promotion,
        };
        return new(() => Encode(item),
            body => Encode(canonical is not null && canonical.StreamId == body.Origin.CanonicalStreamId
                ? canonical.Metadata : item),
            Math.Max(1, AgentChatPayloadCapture.Estimate(item) + 1024), canonical?.Durability);
    }

    private static AgentChatHistoryItem? ProjectCanonicalLast(
        AgentChatHistoryItem last, AgentChatHistoryItem? historyItem, CanonicalHistoryBody? canonical,
        ToolBodyOriginRegistration body)
    {
        if (historyItem is null || canonical is null ||
            canonical.StreamId != body.Origin.CanonicalStreamId ||
            last.Contents.Count != historyItem.Contents.Count) return null;
        for (var index = 0; index < last.Contents.Count; index++)
            if (last.Contents[index] is FunctionCallContent or FunctionResultContent &&
                !AgentChatPayloadCapture.SameCapturedToolPayload(last.Contents[index], historyItem.Contents[index]))
                return null;
        return last with
        {
            Contents = last.Contents.Select((content, index) =>
                content is FunctionCallContent or FunctionResultContent ? canonical.Metadata.Contents[index] : content)
                .ToArray(),
        };
    }
}
