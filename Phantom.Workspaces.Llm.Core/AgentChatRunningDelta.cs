using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm;

internal readonly record struct MessageOccurrence(long Value);
internal readonly record struct ContentOccurrence(long Value);
internal enum RunningMessageChangeKind { Append, Replace, Remove, Move }
internal enum RunningContentChangeKind { Append, Replace, Remove }

internal sealed record RunningContentDelta(
    ContentOccurrence Content, RunningContentChangeKind Kind, int Index, AIContent? OwnedValue);

internal sealed record RunningMessageDelta(
    MessageOccurrence Message, RunningMessageChangeKind Kind, int Index, int OldIndex,
    AgentChatHistoryItem? Item, IReadOnlyList<RunningContentDelta> Contents, bool IsContentDelta = false);

internal sealed record RunningDeltaEnvelope(
    long BaseRevision, long Revision, IReadOnlyList<RunningMessageDelta> Changes);

internal sealed record RunningMessageTokens(
    MessageOccurrence Message, IReadOnlyList<ContentOccurrence> Contents, long LastContent);

internal static class AgentChatRunningDelta
{
    internal static (RunningDeltaEnvelope Value, long Bytes) Capture(RunningDeltaEnvelope envelope)
    {
        long bytes = 128;
        var changes = new RunningMessageDelta[envelope.Changes.Count];
        for (var index = 0; index < changes.Length; index++)
        {
            var change = envelope.Changes[index];
            var contents = new RunningContentDelta[change.Contents.Count];
            for (var contentIndex = 0; contentIndex < contents.Length; contentIndex++)
            {
                var content = change.Contents[contentIndex];
                var captured = AgentChatPayloadCapture.Capture(content.OwnedValue);
                contents[contentIndex] = content with { OwnedValue = captured.Value };
                bytes += captured.Bytes + 64;
            }
            var metadata = change.Item is null ? null : change.Item with { Contents = [] };
            if (metadata is not null) bytes += AgentChatPayloadCapture.Estimate(metadata);
            changes[index] = change with { Item = metadata, Contents = contents, IsContentDelta = true };
        }
        return (envelope with { Changes = changes }, bytes);
    }

    internal static AgentChatHistoryItem ResolveItem(AgentChatHistoryItem? previous, RunningMessageDelta change)
    {
        if (!change.IsContentDelta)
            return change.Item ?? throw new InvalidOperationException("A snapshot message is required.");
        var metadata = change.Item ?? previous
            ?? throw new InvalidOperationException("An appended message requires metadata.");
        var contents = previous?.Contents is { } previousContents
            ? AgentChatContentSnapshot.From(previousContents) : AgentChatContentSnapshot.Empty;
        foreach (var delta in change.Contents)
        {
            contents = delta.Kind switch
            {
                RunningContentChangeKind.Append when delta.Index == contents.Count
                    => contents.Append(delta.OwnedValue ?? throw new InvalidOperationException("Content is required.")),
                RunningContentChangeKind.Replace => contents.Replace(delta.Index,
                    delta.OwnedValue ?? throw new InvalidOperationException("Content is required.")),
                RunningContentChangeKind.Remove => contents.RemoveAt(delta.Index),
                _ => throw new InvalidOperationException("Invalid content delta position."),
            };
        }
        return metadata with { Contents = contents };
    }

}
