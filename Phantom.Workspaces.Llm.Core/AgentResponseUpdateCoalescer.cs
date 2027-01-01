using System.Collections.Immutable;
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
        return accumulator.Items.ToArray();
    }

    internal sealed class Accumulator(TimeProvider timeProvider,
        Func<AgentChatHistoryItem, AgentChatHistoryItem>? decorate = null)
    {
        private readonly List<AgentChatHistoryItem> items = [];
        private MessageAccumulator? current;

        internal IReadOnlyList<AgentChatHistoryItem> Items => this.items;
        internal int StableCount => this.items.Count - (this.current is null ? 0 : 1);
        internal long AcceptedUpdates { get; private set; }
        internal long ContentVisits { get; private set; }
        internal bool LastWasToolResult { get; private set; }

        internal void AppendInterstitial(AgentChatHistoryItem item)
        {
            this.current = null;
            this.items.Add(decorate?.Invoke(item) ?? item);
        }

        internal void Append(AgentResponseUpdate update)
        {
            this.AcceptedUpdates++;
            this.LastWasToolResult = false;
            var contents = update.Contents;
            if (contents is null || contents.Count == 0)
            {
                if (update.FinishReason is not null)
                    this.current = null;
                return;
            }

            var startsMessage = this.current is null || !this.current.CanAccept(update);
            if (startsMessage)
                this.current = new MessageAccumulator(update, timeProvider);
            this.ContentVisits += contents.Count;
            this.LastWasToolResult = this.current!.Append(contents);
            var item = this.current.Build();
            item = decorate?.Invoke(item) ?? item;
            if (startsMessage)
                this.items.Add(item);
            else
                this.items[^1] = item;
            if (update.FinishReason is not null)
                this.current = null;
        }
    }

    private sealed class MessageAccumulator
    {
        private readonly ChatRole role;
        private readonly string? authorName;
        private readonly string? agentId;
        private readonly string? messageId;
        private readonly DateTimeOffset timestamp;
        private ImmutableList<AIContent> contents = [];

        public MessageAccumulator(AgentResponseUpdate first, TimeProvider timeProvider)
        {
            this.role = first.Role ?? ChatRole.Assistant;
            this.authorName = first.AuthorName;
            this.agentId = first.AgentId;
            this.messageId = first.MessageId;
            this.timestamp = first.CreatedAt ?? timeProvider.GetUtcNow();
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

        public bool Append(IList<AIContent> incoming)
        {
            var hasToolResult = false;
            foreach (var item in incoming)
            {
                hasToolResult |= item is ToolResultContent;
                // Fold consecutive TextContent so History items stay compact.
                if (item is TextContent text
                    && this.contents.Count > 0
                    && this.contents[^1] is TextContent tail)
                {
                    this.contents = this.contents.SetItem(this.contents.Count - 1,
                        new TextContent(tail.Text + text.Text) { AdditionalProperties = tail.AdditionalProperties });
                    continue;
                }

                this.contents = this.contents.Add(item);
            }
            return hasToolResult;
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
