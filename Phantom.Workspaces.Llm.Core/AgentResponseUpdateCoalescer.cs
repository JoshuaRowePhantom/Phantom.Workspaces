using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm;

// Segments an ordered slice of streamed AgentResponseUpdates into AgentChatHistoryItems
// without ever consulting Microsoft.Extensions.AI.ToChatResponseAsync. See issue #1221:
// the SDK's null-MessageId grouping silently drops TextContent when a same-role tool-call
// update follows it. This coalescer preserves every content payload in stream order.
internal static class AgentResponseUpdateCoalescer
{
    public static AgentChatHistoryItem[] Coalesce(
        AgentResponseUpdate[] updates,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(updates);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var accumulator = new Accumulator(timeProvider);
        foreach (var update in updates)
            accumulator.Append(update);
        return accumulator.Items.Count == 0 ? [] : accumulator.Items.ToArray();
    }

    internal sealed class Accumulator(TimeProvider timeProvider,
        Func<AgentChatHistoryItem, AgentChatHistoryItem>? decorate = null, Action? viewMaterialized = null)
    {
        private readonly List<AgentChatHistoryItem> items = [];
        private MessageAccumulator? current;
        private int currentIndex;
        private long nextMessage;
        private MessageOccurrence? reservedMessage;
        internal IReadOnlyList<AgentChatHistoryItem> Items => this.items;
        internal int StableCount => this.items.Count - (this.current is null ? 0 : 1);
        internal long AcceptedUpdates { get; private set; }
        internal long ContentVisits { get; private set; }
        internal long FullViewMaterializations { get; private set; }

        internal void CloseSegment() => this.current = null;
        internal MessageOccurrence ReserveNextMessage()
            => this.reservedMessage ??= new(++this.nextMessage);
        internal void ReserveNextMessage(MessageOccurrence occurrence)
        {
            this.nextMessage = Math.Max(this.nextMessage, occurrence.Value);
            this.reservedMessage = occurrence;
        }
        internal void RetireReservedMessage() => this.reservedMessage = null;

        internal RunningMessageDelta AppendItem(AgentChatHistoryItem item)
        {
            this.CloseSegment();
            var message = this.TakeMessage();
            var index = this.items.Count;
            this.items.Add(item);
            return new(message, RunningMessageChangeKind.Append, index, -1, item,
                item.Contents.Select((content, position) => new RunningContentDelta(new(position + 1),
                    RunningContentChangeKind.Append, position, content)).ToArray());
        }

        internal RunningMessageDelta? Append(AgentResponseUpdate update)
        {
            this.AcceptedUpdates++;
            var contents = update.Contents;
            if (contents is null || contents.Count == 0)
            {
                if (update.FinishReason is not null) this.CloseSegment();
                return null;
            }

            var append = this.current is null || !this.current.CanAccept(update);
            if (append)
            {
                this.current = new MessageAccumulator(update, timeProvider, () =>
                    {
                        this.FullViewMaterializations++;
                        viewMaterialized?.Invoke();
                    },
                    this.TakeMessage());
                this.currentIndex = this.items.Count;
                this.items.Add(this.current.Build());
            }
            this.ContentVisits += contents.Count;
            var changedContents = this.current!.Append(contents);
            var item = this.current.Build();
            if (decorate is not null) item = decorate(item);
            this.items[this.currentIndex] = item;
            var change = new RunningMessageDelta(this.current.Message,
                append ? RunningMessageChangeKind.Append : RunningMessageChangeKind.Replace,
                this.currentIndex, -1, item, changedContents);
            if (update.FinishReason is not null) this.CloseSegment();
            return change;
        }

        private MessageOccurrence TakeMessage()
        {
            var message = this.reservedMessage ?? new(++this.nextMessage);
            this.reservedMessage = null;
            return message;
        }
    }

    private sealed class MessageAccumulator
    {
        private readonly ChatRole role;
        private readonly string? authorName;
        private readonly string? agentId;
        private readonly string? messageId;
        private readonly DateTimeOffset timestamp;
        private readonly Action materialized;
        private AgentChatContentSnapshot contents = AgentChatContentSnapshot.Empty;
        private long nextContent;
        private ContentOccurrence tailOccurrence;

        internal MessageOccurrence Message { get; }

        public MessageAccumulator(AgentResponseUpdate first, TimeProvider timeProvider, Action materialized,
            MessageOccurrence message)
        {
            this.role = first.Role ?? ChatRole.Assistant;
            this.authorName = first.AuthorName;
            this.agentId = first.AgentId;
            this.messageId = first.MessageId;
            this.timestamp = first.CreatedAt ?? timeProvider.GetUtcNow();
            this.materialized = materialized;
            this.Message = message;
        }

        // Two updates belong to the same message iff their Role, AuthorName, AgentId, and
        // (if both non-null) MessageId all agree. Any non-null id mismatch splits.
        public bool CanAccept(AgentResponseUpdate next)
        {
            if ((next.Role ?? ChatRole.Assistant) != this.role)
            {
                return false;
            }

            if (!string.Equals(next.AuthorName, this.authorName, StringComparison.Ordinal))
            {
                return false;
            }

            if (!string.Equals(next.AgentId, this.agentId, StringComparison.Ordinal))
            {
                return false;
            }

            if (this.messageId is not null && next.MessageId is not null
                && !string.Equals(this.messageId, next.MessageId, StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }

        public IReadOnlyList<RunningContentDelta> Append(IList<AIContent> incoming)
        {
            var changes = new List<RunningContentDelta>(incoming.Count);
            foreach (var item in incoming)
            {
                // Fold consecutive TextContent so History items stay compact.
                if (item is TextContent text
                    && this.contents.Count > 0
                    && this.contents.Tail is TextContent tail)
                {
                    this.contents = this.contents.ReplaceTail(new TextContent(tail.Text + text.Text)
                    {
                        AdditionalProperties = tail.AdditionalProperties,
                    });
                    changes.Add(new(this.tailOccurrence, RunningContentChangeKind.Replace,
                        this.contents.Count - 1, this.contents.Tail));
                    continue;
                }

                this.contents = this.contents.Append(item, this.materialized);
                this.tailOccurrence = new(++this.nextContent);
                changes.Add(new(this.tailOccurrence, RunningContentChangeKind.Append, this.contents.Count - 1, item));
            }
            return changes;
        }

        public AgentChatHistoryItem Build()
            => new()
            {
                Role = this.role,
                Contents = this.contents,
                Timestamp = this.timestamp,
            };
    }
}
