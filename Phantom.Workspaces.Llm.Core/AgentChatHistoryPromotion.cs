using System.Collections.Immutable;
using System.Collections.Specialized;

namespace Phantom.Workspaces.Llm;

internal sealed record AgentChatHistoryPromotion(
    AgentChatRunningItem Owner,
    long Revision,
    RunningMessageTokens Tokens)
{
    internal ImmutableArray<AgentChatPayloadCapture.CapturedToolPayload?> Payloads { get; init; } = [];
    internal ImmutableArray<Phantom.Workspaces.Llm.Interfaces.AgentDisplayToolPayloadReference> PayloadReferences { get; init; } = [];
    internal ImmutableArray<AgentToolBodyPromotionTransfer> MaterializedTransfers { get; init; } = [];
    internal AgentChatHistoryPromotion Capture()
        => this with { Tokens = this.Tokens with { Contents = this.Tokens.Contents.ToImmutableArray() } };
}

internal sealed record AgentToolBodyPromotionTransfer(
    Guid OwnerId, long OwnerRevision, MessageOccurrence Message, ContentOccurrence Content,
    long PreviousCaptureVersion, long CaptureVersion,
    Phantom.Workspaces.Llm.Interfaces.AgentDisplayToolPayloadReference PreviousReference,
    Phantom.Workspaces.Llm.Interfaces.AgentDisplayToolPayloadReference Reference);

internal sealed class AgentChatHistoryPromotionEventArgs : NotifyCollectionChangedEventArgs
{
    internal AgentChatHistoryPromotionEventArgs(AgentChatHistoryItem[] items, int start,
        IReadOnlyList<AgentChatHistoryPromotion?> promotions, bool terminalTransfer = false)
        : base(NotifyCollectionChangedAction.Add, items, start)
    {
        this.Promotions = promotions.Select(promotion => promotion?.Capture()).ToImmutableArray();
        this.TerminalTransfer = terminalTransfer;
    }

    internal ImmutableArray<AgentChatHistoryPromotion?> Promotions { get; }
    internal bool TerminalTransfer { get; }
}
