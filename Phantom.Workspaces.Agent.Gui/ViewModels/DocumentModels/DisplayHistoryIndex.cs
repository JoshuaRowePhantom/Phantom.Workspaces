using System.Collections;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

/// <summary>
/// Keeps snapshot ordinals stable while a bounded, contiguous suffix grows backwards.
/// Reserving a prefix allocates no rows; enumerating visits only owned, loaded entries.
/// </summary>
internal sealed class DisplayHistoryIndex<T> : IReadOnlyList<T> where T : class
{
    private const int BlockSize = 256;
    private readonly Dictionary<int, T?[]> blocks = [];
    private SparseDisplayHistoryOrder<T>? sourceOrder;
    private int count;
    private int firstLoadedIndex;
    private long writes;
    public int Count { get => this.sourceOrder?.Count ?? this.count; private set => this.count = value; }
    internal int FirstLoadedIndex { get => this.sourceOrder?.FirstLoadedIndex ?? this.firstLoadedIndex; private set => this.firstLoadedIndex = value; }
    internal int OriginalFrontier => this.sourceOrder?.Frontier ?? this.FirstLoadedIndex;
    internal int LoadedCount => this.sourceOrder?.LoadedCount ?? this.Count - this.FirstLoadedIndex;
    internal long WriteCount { get => this.sourceOrder?.Writes ?? this.writes; private set => this.writes = value; }
    internal long SourceOrderWork => this.sourceOrder?.Work ?? 0;
    internal int UnavailableCount => this.sourceOrder?.UnavailableCount ?? 0;
    internal object? UnavailableAt(int index) => this.sourceOrder?.UnavailableAt(index);
    internal int UnavailableBetween(int index, int count) => this.sourceOrder?.UnavailableBetween(index, count) ?? 0;
    internal void InsertUnavailable(int index, object provenance)
        => (this.sourceOrder ?? throw new InvalidOperationException("Structural provenance requires a source order."))
            .InsertUnavailable(index, provenance);
    internal void EnableSourceOrder() => this.sourceOrder = new();
    internal int OriginalIndex(int original) => this.sourceOrder?.OriginalIndex(original) ?? original;
    internal bool HasUnloadedBetween(int first, int last) => this.sourceOrder?.HasUnloadedBetween(first, last) ?? false;
    internal bool TryGet(int index, out T? value)
    {
        if (this.sourceOrder is { } source) return source.TryGet(index, out value);
        value = index >= this.FirstLoadedIndex && index < this.Count ? this[index] : null;
        return value is not null;
    }
    internal IEnumerable<(int Index, T Value)> Indexed()
        => this.sourceOrder?.Indexed() ?? this.Select((value, offset) => (this.FirstLoadedIndex + offset, value));
    internal IEnumerable<(int Index, T Value)> Indexed(int first, int end)
        => this.sourceOrder?.Indexed(first, end) ?? this.Indexed().Where(row => row.Index >= first && row.Index < end);

    public T this[int index]
    {
        get
        {
            if (this.sourceOrder is { } source) return source.Get(index);
            ArgumentOutOfRangeException.ThrowIfLessThan(index, this.FirstLoadedIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, this.Count);
            return this.blocks[index / BlockSize][index % BlockSize]!;
        }
        set
        {
            if (this.sourceOrder is { } source) { source.Set(index, value); return; }
            ArgumentOutOfRangeException.ThrowIfLessThan(index, this.FirstLoadedIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, this.Count);
            this.Write(index, value);
        }
    }

    internal void ReservePrefix(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (this.Count != 0) throw new InvalidOperationException("A display prefix requires an empty catalog.");
        if (this.sourceOrder is { } source) { source.Reserve(count); return; }
        this.FirstLoadedIndex = this.Count = count;
    }

    internal void AdoptPrefix(int firstIndex, IReadOnlyList<T> entries)
    {
        if (this.sourceOrder is { } source) { source.Adopt(firstIndex, entries); return; }
        ArgumentOutOfRangeException.ThrowIfNegative(firstIndex);
        if ((long)firstIndex + entries.Count != this.FirstLoadedIndex)
            throw new ArgumentOutOfRangeException(nameof(firstIndex), "Display batches must extend the loaded suffix.");
        for (var offset = 0; offset < entries.Count; offset++) this.Write(firstIndex + offset, entries[offset]);
        this.FirstLoadedIndex = firstIndex;
    }

    private void Write(int index, T value)
    {
        var block = index / BlockSize;
        if (!this.blocks.TryGetValue(block, out var entries)) this.blocks.Add(block, entries = new T?[BlockSize]);
        entries[index % BlockSize] = value;
        this.WriteCount++;
    }

    internal void Add(T value)
    {
        if (this.sourceOrder is { } source) { source.Insert(source.Count, [value]); return; }
        this.Write(this.Count++, value);
    }

    internal void InsertRange(int index, IEnumerable<T> values)
    {
        if (this.sourceOrder is { } source) { source.Insert(index, values); return; }
        this.RequireCompletePrefix();
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, this.Count);
        var incoming = values.ToArray();
        var previousCount = this.Count;
        this.Count = checked(this.Count + incoming.Length);
        for (var position = previousCount - 1; position >= index; position--)
            this.Write(position + incoming.Length, this[position]);
        for (var offset = 0; offset < incoming.Length; offset++) this.Write(index + offset, incoming[offset]);
    }

    internal T[] GetRange(int index, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (index < this.FirstLoadedIndex || (long)index + count > this.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        var result = new T[count];
        for (var offset = 0; offset < count; offset++) result[offset] = this[index + offset];
        return result;
    }

    internal void RemoveRange(int index, int count)
    {
        if (this.sourceOrder is { } source) { source.Remove(index, count); return; }
        this.RequireCompletePrefix();
        _ = this.GetRange(index, count);
        var nextCount = this.Count - count;
        for (var position = index; position < nextCount; position++) this.Write(position, this[position + count]);
        for (var position = nextCount; position < this.Count; position++)
            this.blocks[position / BlockSize][position % BlockSize] = null;
        var firstUnusedBlock = (int)(((long)nextCount + BlockSize - 1) / BlockSize);
        var previousLastBlock = (this.Count - 1) / BlockSize;
        for (var block = firstUnusedBlock; block <= previousLastBlock; block++) this.blocks.Remove(block);
        this.Count = nextCount;
    }

    private void RequireCompletePrefix()
    {
        if (this.FirstLoadedIndex != 0)
            throw new InvalidOperationException("An incomplete display snapshot cannot shift source ordinals.");
    }

    internal void Clear()
    {
        this.sourceOrder?.Clear();
        this.blocks.Clear();
        this.Count = this.FirstLoadedIndex = 0;
    }

    public IEnumerator<T> GetEnumerator()
    {
        if (this.sourceOrder is { } source)
        {
            foreach (var row in source.Indexed()) yield return row.Value;
            yield break;
        }
        for (var position = this.FirstLoadedIndex; position < this.Count; position++) yield return this[position];
    }
    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

    internal void MoveRange(int oldIndex, int newIndex, int count)
    {
        if (this.sourceOrder is { } source) { source.Move(oldIndex, newIndex, count); return; }
        var moved = this.GetRange(oldIndex, count);
        this.RemoveRange(oldIndex, count);
        this.InsertRange(newIndex, moved);
    }
}
