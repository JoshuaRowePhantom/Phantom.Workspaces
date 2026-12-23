using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

public sealed partial class ChatOutputHtmlModel
{
    private sealed class OwnedInput
    {
        private sealed class Message(RunningMessageDelta change)
        {
            internal RunningMessageDelta Change = change with { Contents = [] };
            internal long MetadataBytes = AgentChatPayloadCapture.Estimate(change.Item);
            internal readonly Dictionary<ContentOccurrence, (RunningContentDelta Delta, long Bytes)> Contents = [];
        }

        private readonly Dictionary<MessageOccurrence, Message> messages = [];
        private RunningDeltaEnvelope envelope;
        private readonly bool canCoalesce;
        internal readonly AgentChatRunningItem Copy;
        internal readonly string? RunId;
        internal readonly bool HasChangedContents;
        internal readonly IReadOnlyDictionary<MessageOccurrence, RunningMessageTokens> Snapshots;
        internal long Bytes { get; private set; }
        internal int Records { get; private set; }

        internal OwnedInput(AgentChatRunningItem copy, string? runId, RunningDeltaEnvelope envelope,
            long bytes, bool semanticFence, IReadOnlyDictionary<MessageOccurrence, RunningMessageTokens> snapshots)
        {
            this.Snapshots = snapshots;
            this.Copy = copy;
            this.RunId = runId;
            this.envelope = envelope;
            this.HasChangedContents = envelope.Changes.Any(change => change.Contents.Count > 0);
            this.Bytes = bytes;
            this.Records = Math.Max(1, envelope.Changes.Sum(change => 1 + change.Contents.Count));
            this.canCoalesce = !semanticFence && envelope.Changes.Count > 0 && envelope.Changes.All(change =>
                change.Kind == RunningMessageChangeKind.Replace && change.IsContentDelta &&
                change.Contents.Count > 0 && change.Contents.All(content =>
                    content.Kind == RunningContentChangeKind.Replace &&
                    content.OwnedValue is FunctionCallContent or FunctionResultContent or TextContent or TextReasoningContent));
            if (!this.canCoalesce) return;
            this.envelope = envelope with { Changes = [] };
            this.Bytes = 128;
            this.Records = 0;
            this.MergeContents(envelope);
        }

        internal bool TryMerge(OwnedInput next)
        {
            if (!this.canCoalesce || !next.canCoalesce || !ReferenceEquals(this.Copy, next.Copy) ||
                this.RunId != next.RunId || this.envelope.Revision != next.envelope.BaseRevision)
                return false;
            foreach (var (token, incoming) in next.messages)
            {
                if (!this.messages.TryGetValue(token, out var previous))
                {
                    if (this.Records >= PendingRecordLimit || this.Bytes >= PendingByteLimit) return false;
                    continue;
                }
                if (previous.Change.Index != incoming.Change.Index) return false;
                foreach (var (content, value) in incoming.Contents)
                    if (previous.Contents.TryGetValue(content, out var old))
                    {
                        if (old.Delta.Index != value.Delta.Index ||
                            !SameContentKind(old.Delta.OwnedValue, value.Delta.OwnedValue))
                            return false;
                    }
                    else if (this.Records >= PendingRecordLimit || this.Bytes >= PendingByteLimit)
                        return false;
            }
            this.MergeContents(next.BuildEnvelope());
            this.envelope = this.envelope with { Revision = next.envelope.Revision };
            return true;
        }

        private void MergeContents(RunningDeltaEnvelope incoming)
        {
            foreach (var change in incoming.Changes)
            {
                if (!this.messages.TryGetValue(change.Message, out var message))
                {
                    this.messages.Add(change.Message, message = new(change));
                    this.Records++;
                    this.Bytes += message.MetadataBytes;
                }
                // Null metadata means "unchanged", not "clear earlier changed fields".
                if (change.Item is not null)
                {
                    var metadataBytes = AgentChatPayloadCapture.Estimate(change.Item);
                    this.Bytes += metadataBytes - message.MetadataBytes;
                    message.MetadataBytes = metadataBytes;
                    message.Change = change with { Contents = [] };
                }
                foreach (var content in change.Contents)
                {
                    var bytes = 64 + AgentChatPayloadCapture.Estimate(content.OwnedValue);
                    if (message.Contents.TryGetValue(content.Content, out var old))
                        this.Bytes -= old.Bytes;
                    else this.Records++;
                    message.Contents[content.Content] = (content, bytes);
                    this.Bytes += bytes;
                }
            }
        }

        internal RunningDeltaEnvelope BuildEnvelope() => !this.canCoalesce ? this.envelope :
            this.envelope with { Changes = this.messages.Values.Select(message => message.Change with
                { Contents = message.Contents.Values.Select(content => content.Delta).ToArray() }).ToArray() };
    }

    private static bool SameMetadata(AgentChatHistoryItem previous, AgentChatHistoryItem current)
        => previous.Role == current.Role && previous.AssistantRunId == current.AssistantRunId &&
            previous.Timestamp == current.Timestamp && previous.DocumentOrigin == current.DocumentOrigin;

    private static bool SameContentKind(AIContent? previous, AIContent? current)
        => previous?.GetType() == current?.GetType() && ((previous, current) switch
        {
            (FunctionCallContent oldCall, FunctionCallContent call) => oldCall.CallId == call.CallId,
            (FunctionResultContent oldResult, FunctionResultContent result) => oldResult.CallId == result.CallId,
            _ => true,
        });

    private static (bool Merged, Work Value) CoalesceWork(Work previous, Work next)
        => previous.Owned is { } input && next.Owned is { } incoming && input.TryMerge(incoming)
            ? (true, previous with { Bytes = input.Bytes, Records = input.Records,
                AdmitsToolBodies = previous.AdmitsToolBodies || next.AdmitsToolBodies })
            : (false, next);

    private void ApplyOwnedInput(OwnedInput input)
    {
        if (input.Copy.AssistantRunId != input.RunId)
        {
            input.Copy.AssistantRunId = input.RunId;
            this.state?.RunningIdentityChanged();
        }
        var envelope = input.BuildEnvelope();
        if (this.localToolBodies is { } local)
            envelope = local.ProjectDelta(input.Copy.PresentationOwnerId, envelope, input.Snapshots);
        this.AppliedRunningDeltaContents += envelope.Changes.Sum(change => change.Contents.Count);
        var prepared = envelope with
        {
            Changes = envelope.Changes.Select(change => change with
            {
                Item = PrepareSnapshot(change),
                Contents = change.Contents.Select(content => content.OwnedValue is null ? content :
                    content with { OwnedValue = VirtualChatHistoryProjection.PrepareFrozenContent(content.OwnedValue) }).ToArray(),
            }).ToArray(),
        };
        using var transaction = AgentChatProjectionBatch.Begin();
        input.Copy.OwnedItems.ApplyDeltas(prepared);
    }
}
