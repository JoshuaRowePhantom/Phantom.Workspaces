using System.Collections;
using System.Collections.Immutable;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm;

/// <summary>An immutable append view; only an explicit indexed consumer materializes its prefix.</summary>
internal sealed class AgentChatContentSnapshot : IReadOnlyList<AIContent>
{
    private readonly ImmutableQueue<AIContent> prefix;
    private readonly AIContent? tail;
    private readonly Action? materialized;
    private readonly ImmutableDictionary<int, AIContent> replacements;
    private AIContent[]? indexed;

    internal static AgentChatContentSnapshot Empty { get; } = new(ImmutableQueue<AIContent>.Empty, null, 0, null);

    private AgentChatContentSnapshot(ImmutableQueue<AIContent> prefix, AIContent? tail, int count, Action? materialized,
        ImmutableDictionary<int, AIContent>? replacements = null)
        => (this.prefix, this.tail, this.Count, this.materialized, this.replacements) =
            (prefix, tail, count, materialized, replacements ?? ImmutableDictionary<int, AIContent>.Empty);

    public int Count { get; }
    internal AIContent? Tail => this.tail;

    internal AgentChatContentSnapshot Append(AIContent value, Action? onMaterialized = null)
        => new(this.tail is null ? this.prefix : this.prefix.Enqueue(this.tail), value, this.Count + 1,
            onMaterialized ?? this.materialized, this.replacements);

    internal AgentChatContentSnapshot ReplaceTail(AIContent value)
        => this.Count == 0 ? throw new InvalidOperationException("The contents are empty.")
            : new(this.prefix, value, this.Count, this.materialized, this.replacements);

    internal AgentChatContentSnapshot Replace(int index, AIContent value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, this.Count);
        return index == this.Count - 1 ? this.ReplaceTail(value)
            : new(this.prefix, this.tail, this.Count, this.materialized, this.replacements.SetItem(index, value));
    }

    internal static AgentChatContentSnapshot From(IReadOnlyList<AIContent> values)
    {
        if (values is AgentChatContentSnapshot snapshot) return snapshot;
        var result = Empty;
        foreach (var value in values) result = result.Append(value);
        return result;
    }

    internal AgentChatContentSnapshot RemoveAt(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, this.Count);
        var result = Empty;
        var position = 0;
        foreach (var value in this)
            if (position++ != index) result = result.Append(value);
        return result;
    }

    public AIContent this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, this.Count);
            if (this.indexed is null)
            {
                var values = new AIContent[this.Count];
                var position = 0;
                foreach (var value in this)
                    values[position++] = value;
                if (Interlocked.CompareExchange(ref this.indexed, values, null) is null)
                    this.materialized?.Invoke();
            }
            return this.indexed[index];
        }
    }

    public IEnumerator<AIContent> GetEnumerator()
    {
        var index = 0;
        foreach (var value in this.prefix)
        {
            yield return this.replacements.TryGetValue(index++, out var replacement) ? replacement : value;
        }
        if (this.tail is not null) yield return this.tail;
    }

    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
}
