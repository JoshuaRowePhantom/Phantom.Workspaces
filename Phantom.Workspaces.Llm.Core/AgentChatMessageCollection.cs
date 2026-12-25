using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Phantom.Workspaces.Llm;

/// <summary>Owner-affine running messages, including atomic positional range notifications.</summary>
internal sealed class AgentChatMessageCollection : ObservableCollection<AgentChatHistoryItem>
{
    private readonly List<MessageOccurrence> occurrences = [];
    private readonly List<ContentTokens> contentOccurrences = [];
    private readonly Dictionary<MessageOccurrence, ContentTokens> contentsByMessage = [];
    private long nextOccurrence;
    private MessageOccurrence? insertingOccurrence;
    private RunningMessageDelta? applyingChange;
    internal long Revision { get; private set; }
    internal RunningDeltaEnvelope? ApplyingDelta { get; private set; }
    internal RunningMessageDelta? ApplyingChange => this.applyingChange;
    internal event Action<AgentChatMessageCollection, RunningDeltaEnvelope>? DeltasApplied;
    internal MessageOccurrence OccurrenceAt(int index) => this.occurrences[index];
    internal bool TryCaptureTokens(MessageOccurrence message, out RunningMessageTokens? tokens)
    {
        if (!this.contentsByMessage.TryGetValue(message, out var contents))
        {
            tokens = null;
            return false;
        }
        tokens = new(message, contents.Values.ToArray(), contents.Last);
        return true;
    }

    internal Func<AgentChatHistoryItem, object>? ItemIdentity { get; set; }
    internal RunningMessageTokens[] CaptureTokens()
        => this.CaptureTokens(0, this.Count);

    internal RunningMessageTokens[] CaptureTokens(int start, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (start > this.Count - count) throw new ArgumentOutOfRangeException(nameof(count));
        var result = new RunningMessageTokens[count];
        for (var index = 0; index < count; index++)
        {
            var position = start + index;
            result[index] = new(this.occurrences[position],
                this.contentOccurrences[position].Values.ToArray(), this.contentOccurrences[position].Last);
        }
        return result;
    }

    internal void RestoreBaseline(IReadOnlyList<AgentChatHistoryItem> items,
        IReadOnlyList<RunningMessageTokens>? tokens, long revision)
    {
        this.CheckReentrancy();
        if (revision < 0 || tokens is not null && tokens.Count != items.Count)
            throw new ArgumentException("Invalid running baseline.");
        var preparedItems = new AgentChatHistoryItem[items.Count];
        var preparedMessages = new MessageOccurrence[items.Count];
        var preparedContents = new ContentTokens[items.Count];
        var usedMessages = new HashSet<MessageOccurrence>();
        var next = this.nextOccurrence;
        for (var index = 0; index < items.Count; index++)
        {
            var token = tokens?[index];
            if (tokens is not null && token is null)
                throw new ArgumentException("Invalid running baseline tokens.");
            var message = token?.Message ?? new(++next);
            if (!usedMessages.Add(message))
                throw new ArgumentException("Running baseline message occurrences must be unique.");
            next = Math.Max(next, message.Value);
            preparedItems[index] = items[index].Contents is { } contents
                ? items[index] with { Contents = AgentChatContentSnapshot.From(contents) }
                : items[index] with { };
            preparedMessages[index] = message;
            preparedContents[index] = token is null ? ContentTokens.Baseline(items[index].Contents?.Count ?? 0)
                : ContentTokens.Restore(token, items[index].Contents?.Count ?? 0);
        }
        this.Items.Clear();
        this.occurrences.Clear();
        this.contentOccurrences.Clear();
        this.contentsByMessage.Clear();
        foreach (var item in preparedItems) this.Items.Add(item);
        this.occurrences.AddRange(preparedMessages);
        this.contentOccurrences.AddRange(preparedContents);
        for (var index = 0; index < preparedMessages.Length; index++)
            this.contentsByMessage.Add(preparedMessages[index], preparedContents[index]);
        this.nextOccurrence = next;
        this.Revision = revision;
        this.OnPropertyChanged(new(nameof(this.Count)));
        this.OnPropertyChanged(new("Item[]"));
        this.OnCollectionChanged(new(NotifyCollectionChangedAction.Reset));
    }

    internal bool ApplyDeltas(RunningDeltaEnvelope envelope)
    {
        if (envelope.Revision <= envelope.BaseRevision)
            throw new ArgumentException("A running delta must advance its revision.", nameof(envelope));
        if (envelope.Revision <= this.Revision) return false;
        if (envelope.BaseRevision != this.Revision)
            throw new InvalidOperationException("Running delta requires an authoritative baseline.");
        this.ApplyingDelta = envelope;
        try
        {
            foreach (var change in envelope.Changes)
            {
                this.applyingChange = change;
                switch (change.Kind)
                {
                    case RunningMessageChangeKind.Append:
                        if (change.Message.Value <= this.nextOccurrence)
                            throw new InvalidOperationException("An appended occurrence must be new.");
                        this.insertingOccurrence = change.Message;
                        this.Insert(change.Index, AgentChatRunningDelta.ResolveItem(null, change));
                        this.insertingOccurrence = null;
                        break;
                    case RunningMessageChangeKind.Replace:
                        this.RequireOccurrence(change.Index, change.Message);
                        this[change.Index] = AgentChatRunningDelta.ResolveItem(this[change.Index], change);
                        break;
                    case RunningMessageChangeKind.Remove:
                        this.RequireOccurrence(change.Index, change.Message);
                        this.RemoveAt(change.Index);
                        break;
                    case RunningMessageChangeKind.Move:
                        this.RequireOccurrence(change.OldIndex, change.Message);
                        this.Move(change.OldIndex, change.Index);
                        break;
                }

                this.nextOccurrence = Math.Max(this.nextOccurrence, change.Message.Value);
            }
            this.Revision = envelope.Revision;
            this.DeltasApplied?.Invoke(this, envelope);
            return true;
        }
        finally { this.ApplyingDelta = null; this.insertingOccurrence = null; this.applyingChange = null; }
    }

    internal void RestoreCanonicalOccurrence(
        AgentChatHistoryItem item, RunningMessageTokens tokens, long revision)
    {
        if (revision < 0) throw new ArgumentOutOfRangeException(nameof(revision));
        var index = this.occurrences.IndexOf(tokens.Message);
        var change = index < 0
            ? new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, item, this.Count)
            : new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Replace, item, this[index], index);
        this.Apply(change, [item], [tokens], Math.Max(this.Revision, revision));
    }

    private void RequireOccurrence(int index, MessageOccurrence occurrence)
    {
        if (this.occurrences[index] != occurrence)
            throw new InvalidOperationException("Running delta targets a different occurrence.");
    }

    protected override void InsertItem(int index, AgentChatHistoryItem item)
    {
        this.CheckReentrancy();
        var snapshot = this.applyingChange is null ||
            !this.applyingChange.IsContentDelta && this.applyingChange.Contents.Count == 0;
        var contents = snapshot ? ContentTokens.Baseline(item.Contents?.Count ?? 0) : new ContentTokens();
        if (!snapshot) contents.Apply(this.applyingChange!.Contents);
        var occurrence = this.insertingOccurrence ?? new(checked(this.nextOccurrence + 1));
        this.occurrences.Insert(index, occurrence);
        this.contentOccurrences.Insert(index, contents);
        this.contentsByMessage.Add(occurrence, contents);
        this.nextOccurrence = Math.Max(this.nextOccurrence, occurrence.Value);
        base.InsertItem(index, item);
    }

    protected override void SetItem(int index, AgentChatHistoryItem item)
    {
        this.CheckReentrancy();
        if (this.applyingChange is not null &&
            (this.applyingChange.IsContentDelta || this.applyingChange.Contents.Count != 0))
            this.contentOccurrences[index].Apply(this.applyingChange.Contents);
        else
            this.contentOccurrences[index].Synchronize(item.Contents?.Count ?? 0);
        base.SetItem(index, item);
    }

    protected override void RemoveItem(int index)
    {
        this.CheckReentrancy();
        this.contentsByMessage.Remove(this.occurrences[index]);
        this.occurrences.RemoveAt(index);
        this.contentOccurrences.RemoveAt(index);
        base.RemoveItem(index);
    }

    protected override void MoveItem(int oldIndex, int newIndex)
    {
        this.CheckReentrancy();
        var occurrence = this.occurrences[oldIndex];
        this.occurrences.RemoveAt(oldIndex);
        this.occurrences.Insert(newIndex, occurrence);
        var content = this.contentOccurrences[oldIndex];
        this.contentOccurrences.RemoveAt(oldIndex);
        this.contentOccurrences.Insert(newIndex, content);
        base.MoveItem(oldIndex, newIndex);
    }

    protected override void ClearItems()
    {
        this.CheckReentrancy();
        this.occurrences.Clear();
        this.contentOccurrences.Clear();
        this.contentsByMessage.Clear();
        base.ClearItems();
    }

    internal void Apply(NotifyCollectionChangedEventArgs delta, IReadOnlyList<AgentChatHistoryItem> incoming,
        IReadOnlyList<RunningMessageTokens>? tokens = null, long? revision = null)
    {
        this.CheckReentrancy();
        if (revision < 0 || tokens is not null && tokens.Count != incoming.Count)
            throw new ArgumentException("Invalid captured running range.");
        var counts = incoming.Select(item => item.Contents?.Count ?? 0).ToArray();
        var preparedTokens = tokens?.Select((token, index) =>
            ContentTokens.Restore(token, counts[index])).ToArray();
        var preparedBaselines = tokens is null &&
            delta.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset
                ? counts.Select(ContentTokens.Baseline).ToArray() : null;
        switch (delta.Action)
        {
            case NotifyCollectionChangedAction.Reset:
                this.Items.Clear();
                this.occurrences.Clear();
                this.contentOccurrences.Clear();
                this.contentsByMessage.Clear();
                for (var index = 0; index < incoming.Count; index++)
                {
                    this.Items.Add(incoming[index]);
                    this.occurrences.Add(tokens?[index].Message ?? new(++this.nextOccurrence));
                    this.contentOccurrences.Add(preparedTokens?[index] ?? preparedBaselines![index]);
                    this.contentsByMessage.Add(this.occurrences[index], this.contentOccurrences[index]);
                }
                break;
            case NotifyCollectionChangedAction.Add:
                for (var index = 0; index < incoming.Count; index++)
                {
                    this.Items.Insert(delta.NewStartingIndex + index, incoming[index]);
                    this.occurrences.Insert(delta.NewStartingIndex + index, tokens?[index].Message ?? new(++this.nextOccurrence));
                    this.contentOccurrences.Insert(delta.NewStartingIndex + index,
                        preparedTokens?[index] ?? preparedBaselines![index]);
                    this.contentsByMessage.Add(this.occurrences[delta.NewStartingIndex + index],
                        this.contentOccurrences[delta.NewStartingIndex + index]);
                }
                break;
            case NotifyCollectionChangedAction.Replace:
                for (var index = 0; index < incoming.Count; index++)
                {
                    this.Items[delta.NewStartingIndex + index] = incoming[index];
                    if (tokens is not null)
                    {
                        this.contentsByMessage.Remove(this.occurrences[delta.NewStartingIndex + index]);
                        this.occurrences[delta.NewStartingIndex + index] = tokens[index].Message;
                        this.contentOccurrences[delta.NewStartingIndex + index] = preparedTokens![index];
                        this.contentsByMessage.Add(tokens[index].Message, preparedTokens[index]);
                    }
                    else this.contentOccurrences[delta.NewStartingIndex + index].Synchronize(counts[index]);
                }
                break;
            case NotifyCollectionChangedAction.Remove:
                for (var index = 0; index < delta.OldItems!.Count; index++)
                    this.contentsByMessage.Remove(this.occurrences[delta.OldStartingIndex + index]);
                if (this.Items is List<AgentChatHistoryItem> list)
                    list.RemoveRange(delta.OldStartingIndex, delta.OldItems!.Count);
                else
                    for (var index = delta.OldItems!.Count - 1; index >= 0; index--)
                        this.Items.RemoveAt(delta.OldStartingIndex + index);
                this.occurrences.RemoveRange(delta.OldStartingIndex, delta.OldItems!.Count);
                this.contentOccurrences.RemoveRange(delta.OldStartingIndex, delta.OldItems.Count);
                break;
            case NotifyCollectionChangedAction.Move:
                var moved = this.Items[delta.OldStartingIndex];
                this.Items.RemoveAt(delta.OldStartingIndex);
                this.Items.Insert(delta.NewStartingIndex, moved);
                var identity = this.occurrences[delta.OldStartingIndex];
                this.occurrences.RemoveAt(delta.OldStartingIndex);
                this.occurrences.Insert(delta.NewStartingIndex, identity);
                var contentIdentity = this.contentOccurrences[delta.OldStartingIndex];
                this.contentOccurrences.RemoveAt(delta.OldStartingIndex);
                this.contentOccurrences.Insert(delta.NewStartingIndex, contentIdentity);
                break;
        }
        if (tokens is not null)
            foreach (var token in tokens) this.nextOccurrence = Math.Max(this.nextOccurrence, token.Message.Value);
        if (revision is { } acceptedRevision) this.Revision = acceptedRevision;
        if (delta.Action is not NotifyCollectionChangedAction.Replace and not NotifyCollectionChangedAction.Move)
            this.OnPropertyChanged(new PropertyChangedEventArgs(nameof(this.Count)));
        this.OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        this.OnCollectionChanged(delta);
    }

    private sealed class ContentTokens
    {
        internal List<ContentOccurrence> Values { get; } = [];
        internal long Last { get; private set; }

        internal static ContentTokens Baseline(int count)
        {
            var tokens = new ContentTokens();
            tokens.Synchronize(count);
            return tokens;
        }

        internal static ContentTokens Restore(RunningMessageTokens value, int count)
        {
            if (value.Message.Value <= 0 || value.Contents.Count != count || value.LastContent < 0 ||
                value.Contents.Any(token => token.Value <= 0 || token.Value > value.LastContent) ||
                value.Contents.Distinct().Count() != count)
                throw new ArgumentException("Invalid running baseline tokens.");
            var tokens = new ContentTokens { Last = value.LastContent };
            tokens.Values.AddRange(value.Contents);
            return tokens;
        }

        internal void Synchronize(int count)
        {
            if (this.Values.Count > count) this.Values.RemoveRange(count, this.Values.Count - count);
            while (this.Values.Count < count) this.Values.Add(new(++this.Last));
        }

        internal void Apply(IReadOnlyList<RunningContentDelta> changes)
        {
            foreach (var change in changes)
            {
                if (change.Kind == RunningContentChangeKind.Append)
                {
                    if (change.Index != this.Values.Count || change.Content.Value <= this.Last)
                        throw new InvalidOperationException("An appended content occurrence must be new.");
                    this.Values.Add(change.Content);
                    this.Last = change.Content.Value;
                }
                else
                {
                    if (this.Values[change.Index] != change.Content)
                        throw new InvalidOperationException("Content delta targets a different occurrence.");
                    if (change.Kind == RunningContentChangeKind.Remove) this.Values.RemoveAt(change.Index);
                }
            }
        }
    }

    internal void Synchronize(IReadOnlyList<AgentChatHistoryItem> source)
    {
        if (source.Count == 0)
        {
            if (this.Count != 0) this.Clear();
            return;
        }
        var common = Math.Min(this.Count, source.Count);
        for (var index = 0; index < common;)
        {
            if (ReferenceEquals(this[index], source[index])) { index++; continue; }
            var start = index++;
            while (index < common && !ReferenceEquals(this[index], source[index])) index++;
            var replacement = source.Skip(start).Take(index - start).ToArray();
            var old = this.Skip(start).Take(index - start).ToArray();
            this.Apply(new(NotifyCollectionChangedAction.Replace, replacement, old, start), replacement);
        }
        if (source.Count > this.Count)
        {
            var incoming = source.Skip(this.Count).ToArray();
            this.Apply(new(NotifyCollectionChangedAction.Add, incoming, this.Count), incoming);
        }
        else if (this.Count > source.Count)
        {
            var removed = this.Skip(source.Count).ToArray();
            this.Apply(new(NotifyCollectionChangedAction.Remove, removed, source.Count), []);
        }
    }
}
