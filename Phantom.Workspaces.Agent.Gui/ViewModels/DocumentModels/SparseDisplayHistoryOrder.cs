namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

/// <summary>Ranked range splices over an immutable snapshot, including its unhydrated rows.</summary>
internal sealed class SparseDisplayHistoryOrder<T> where T : class
{
    private sealed class Segment(int original, int length, uint priority, T? value = null)
    {
        internal readonly int Original = original;
        internal readonly int Length = length;
        internal readonly uint Priority = priority;
        internal T? Value = value;
        internal object? Unavailable;
        internal Segment? Left;
        internal Segment? Right;
        internal Segment? Parent;
        internal int Size = length;
        internal int Loaded;
        internal int UnavailableCount;
    }

    private static readonly IComparer<Segment> OriginalComparer =
        Comparer<Segment>.Create((left, right) => left.Original.CompareTo(right.Original));
    private readonly SortedSet<Segment> originals = new(OriginalComparer);
    private readonly Dictionary<int, T> originalRows = [];
    private readonly DisplayHistoryPositionIndex loadedOriginals = new();
    private Segment? root;
    private uint nextPriority = 0x9e3779b9;
    internal int Count => Size(this.root);
    internal int Frontier { get; private set; }
    internal long Writes { get; private set; }
    internal long Work { get; private set; }
    internal int LoadedCount => this.root?.Loaded ?? 0;
    internal int UnavailableCount => this.root?.UnavailableCount ?? 0;
    internal int FirstLoadedIndex
    {
        get
        {
            var segment = this.root;
            var rank = 0;
            while (segment is not null)
            {
                this.Work++;
                if (segment.Left?.Loaded > 0) { segment = segment.Left; continue; }
                rank += Size(segment.Left);
                if (segment.Original >= 0 && this.Loaded(segment.Original, segment.Length) > 0 ||
                    segment.Value is not null)
                    return segment.Original < 0 ? rank :
                        rank + this.loadedOriginals[this.LowerBound(segment.Original)] - segment.Original;
                rank += segment.Length;
                segment = segment.Right;
            }
            return this.Count;
        }
    }

    internal void Reserve(int count)
    {
        this.root = count == 0 ? null : this.Create(0, count);
        this.Frontier = count;
    }

    private Segment Create(int original, int length, T? value = null)
    {
        // A deterministic treap priority keeps repeatable tests without tying balance to source order.
        var priority = this.nextPriority;
        priority ^= priority << 13;
        priority ^= priority >> 17;
        priority ^= priority << 5;
        this.nextPriority = priority;
        var segment = new Segment(original, length, priority, value);
        if (original >= 0) this.originals.Add(segment);
        this.Update(segment);
        return segment;
    }

    private int LowerBound(int original)
    {
        var found = this.loadedOriginals.BinarySearch(original);
        return found >= 0 ? found : ~found;
    }

    private int Loaded(int original, int length)
        => original < 0 ? 1 : this.LowerBound(checked(original + length)) - this.LowerBound(original);

    private static int Size(Segment? segment) => segment?.Size ?? 0;

    private void Update(Segment segment)
    {
        this.Work++;
        if (segment.Left is { } left) left.Parent = segment;
        if (segment.Right is { } right) right.Parent = segment;
        segment.Size = checked(Size(segment.Left) + segment.Length + Size(segment.Right));
        segment.Loaded = (segment.Left?.Loaded ?? 0) +
            (segment.Original < 0 ? segment.Value is null ? 0 : 1 : this.Loaded(segment.Original, segment.Length)) +
            (segment.Right?.Loaded ?? 0);
        segment.UnavailableCount = (segment.Left?.UnavailableCount ?? 0) +
            (segment.Unavailable is null ? 0 : 1) + (segment.Right?.UnavailableCount ?? 0);
    }

    private void UpdateAncestors(Segment? segment)
    {
        while (segment is not null) { this.Update(segment); segment = segment.Parent; }
    }

    private Segment? Merge(Segment? left, Segment? right)
    {
        this.Work++;
        if (left is null) { if (right is not null) right.Parent = null; return right; }
        if (right is null) { left.Parent = null; return left; }
        if (left.Priority < right.Priority)
        {
            left.Right = this.Merge(left.Right, right);
            this.Update(left);
            left.Parent = null;
            return left;
        }
        right.Left = this.Merge(left, right.Left);
        this.Update(right);
        right.Parent = null;
        return right;
    }

    private (Segment? Left, Segment? Right) Split(Segment? segment, int rank)
    {
        this.Work++;
        if (segment is null) return (null, null);
        var leftSize = Size(segment.Left);
        if (rank <= leftSize)
        {
            var split = this.Split(segment.Left, rank);
            segment.Left = null;
            this.Update(segment);
            segment.Parent = null;
            return (split.Left, this.Merge(split.Right, segment));
        }
        if (rank >= leftSize + segment.Length)
        {
            var split = this.Split(segment.Right, rank - leftSize - segment.Length);
            segment.Right = null;
            this.Update(segment);
            segment.Parent = null;
            return (this.Merge(segment, split.Left), split.Right);
        }
        var offset = rank - leftSize;
        this.originals.Remove(segment);
        return (this.Merge(segment.Left, this.Create(segment.Original, offset)),
            this.Merge(this.Create(segment.Original + offset, segment.Length - offset), segment.Right));
    }

    private Segment? FindOriginal(int original)
    {
        using var candidates = this.originals.GetViewBetween(
            new(0, 0, 0), new(original, 0, 0)).Reverse().GetEnumerator();
        this.Work++;
        if (!candidates.MoveNext()) return null;
        var segment = candidates.Current;
        return original - segment.Original < segment.Length ? segment : null;
    }

    internal int OriginalIndex(int original)
    {
        var segment = this.FindOriginal(original);
        if (segment is null) return -1;
        var rank = Size(segment.Left) + original - segment.Original;
        while (segment.Parent is { } parent)
        {
            this.Work++;
            if (ReferenceEquals(parent.Right, segment)) rank += Size(parent.Left) + parent.Length;
            segment = parent;
        }
        return rank;
    }

    private (Segment Segment, int Offset) Find(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, this.Count);
        var segment = this.root!;
        while (true)
        {
            this.Work++;
            var left = Size(segment.Left);
            if (index < left) segment = segment.Left!;
            else if (index >= left + segment.Length) { index -= left + segment.Length; segment = segment.Right!; }
            else return (segment, index - left);
        }
    }

    internal bool TryGet(int index, out T? value)
    {
        value = null;
        if (index < 0 || index >= this.Count) return false;
        var (segment, offset) = this.Find(index);
        if (segment.Original < 0) value = segment.Value;
        else this.originalRows.TryGetValue(segment.Original + offset, out value);
        return value is not null;
    }

    internal T Get(int index)
        => this.TryGet(index, out var value) ? value! :
            throw new InvalidOperationException("The addressed canonical row has not been hydrated.");

    internal void Set(int index, T value)
    {
        var (segment, offset) = this.Find(index);
        if (segment.Original < 0)
        {
            segment.Value = value;
            segment.Unavailable = null;
            this.UpdateAncestors(segment);
        }
        else
        {
            var original = segment.Original + offset;
            this.originalRows[original] = value;
            this.loadedOriginals.Add(original);
            this.UpdateAncestors(segment);
        }
        this.Writes++;
    }

    internal void Adopt(int first, IReadOnlyList<T> rows)
    {
        if (first < 0 || (long)first + rows.Count != this.Frontier)
            throw new InvalidDataException("Display pages must extend their original immutable snapshot.");
        for (var offset = 0; offset < rows.Count; offset++)
        {
            var original = first + offset;
            if (this.FindOriginal(original) is not { } segment || this.originalRows.ContainsKey(original)) continue;
            this.originalRows.Add(original, rows[offset]);
            this.loadedOriginals.Add(original);
            this.UpdateAncestors(segment);
            this.Writes++;
        }
        this.Frontier = first;
    }

    internal void Insert(int index, IEnumerable<T> values)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, this.Count);
        Segment? incoming = null;
        foreach (var value in values) { incoming = this.Merge(incoming, this.Create(-1, 1, value)); this.Writes++; }
        var split = this.Split(this.root, index);
        this.root = this.Merge(this.Merge(split.Left, incoming), split.Right);
    }

    internal void InsertUnavailable(int index, object provenance)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, this.Count);
        var segment = this.Create(-1, 1);
        segment.Unavailable = provenance;
        this.Update(segment);
        var split = this.Split(this.root, index);
        this.root = this.Merge(this.Merge(split.Left, segment), split.Right);
        this.Writes++;
    }

    internal object? UnavailableAt(int index) => this.Find(index).Segment.Unavailable;

    internal int UnavailableBetween(int index, int count)
    {
        this.ValidateRange(index, count);
        return this.UnavailableBetween(this.root, index, checked(index + count));
    }

    private int UnavailableBetween(Segment? segment, int first, int end)
    {
        this.Work++;
        if (segment is null || segment.UnavailableCount == 0 || end <= 0 || first >= segment.Size) return 0;
        if (first <= 0 && end >= segment.Size) return segment.UnavailableCount;
        var left = Size(segment.Left);
        return (first <= left && end > left && segment.Unavailable is not null ? 1 : 0) +
            this.UnavailableBetween(segment.Left, first, end) +
            this.UnavailableBetween(segment.Right, first - left - segment.Length, end - left - segment.Length);
    }

    internal void Remove(int index, int count)
    {
        this.ValidateRange(index, count);
        var first = this.Split(this.root, index);
        var end = this.Split(first.Right, count);
        foreach (var segment in Segments(end.Left))
        {
            if (segment.Original < 0) continue;
            this.originals.Remove(segment);
            foreach (var original in this.loadedOriginals.Between(
                segment.Original, segment.Original + segment.Length).ToArray())
            {
                this.originalRows.Remove(original);
                this.loadedOriginals.Remove(original);
            }
        }
        this.root = this.Merge(first.Left, end.Right);
    }

    internal void Move(int oldIndex, int newIndex, int count)
    {
        this.ValidateRange(oldIndex, count);
        ArgumentOutOfRangeException.ThrowIfNegative(newIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(newIndex, this.Count - count);
        var first = this.Split(this.root, oldIndex);
        var end = this.Split(first.Right, count);
        var remaining = this.Merge(first.Left, end.Right);
        var destination = this.Split(remaining, newIndex);
        this.root = this.Merge(this.Merge(destination.Left, end.Left), destination.Right);
    }

    private void ValidateRange(int index, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if ((long)index + count > this.Count) throw new ArgumentOutOfRangeException(nameof(count));
    }

    private static IEnumerable<Segment> Segments(Segment? segment)
    {
        if (segment is null) yield break;
        foreach (var left in Segments(segment.Left)) yield return left;
        yield return segment;
        foreach (var right in Segments(segment.Right)) yield return right;
    }

    internal IEnumerable<(int Index, T Value)> Indexed()
        => this.Indexed(this.root, 0, 0, this.Count);

    internal IEnumerable<(int Index, T Value)> Indexed(int first, int end)
        => this.Indexed(this.root, 0, first, end);

    private IEnumerable<(int Index, T Value)> Indexed(Segment? segment, int start, int first, int end)
    {
        if (segment is null || segment.Loaded == 0 || end <= start || first >= start + segment.Size) yield break;
        this.Work++;
        foreach (var row in this.Indexed(segment.Left, start, first, end)) yield return row;
        start += Size(segment.Left);
        var minimum = Math.Max(first, start);
        var maximum = Math.Min(end, start + segment.Length);
        if (minimum < maximum)
        {
            if (segment.Original < 0)
            {
                if (segment.Value is { } value) yield return (start, value);
            }
            else
                foreach (var original in this.loadedOriginals.Between(
                    segment.Original + minimum - start, segment.Original + maximum - start))
                {
                    this.Work++;
                    yield return (start + original - segment.Original, this.originalRows[original]);
                }
        }
        foreach (var row in this.Indexed(segment.Right, start + segment.Length, first, end)) yield return row;
    }

    internal void Clear()
    {
        this.root = null;
        this.originals.Clear();
        this.originalRows.Clear();
        this.loadedOriginals.Clear();
        this.Frontier = 0;
    }

    internal bool HasUnloadedBetween(int first, int last)
    {
        if (first > last) return false;
        return this.LoadedBetween(this.root, first, checked(last + 1)) != last - first + 1;
    }

    private int LoadedBetween(Segment? segment, int first, int end)
    {
        this.Work++;
        if (segment is null || end <= 0 || first >= segment.Size) return 0;
        if (first <= 0 && end >= segment.Size) return segment.Loaded;
        var left = Size(segment.Left);
        var start = Math.Max(first, left);
        var stop = Math.Min(end, left + segment.Length);
        var loaded = start >= stop ? 0 : segment.Original < 0 ? segment.Value is null ? 0 : 1 :
            this.Loaded(segment.Original + start - left, stop - start);
        return loaded + this.LoadedBetween(segment.Left, first, end) +
            this.LoadedBetween(segment.Right, first - left - segment.Length, end - left - segment.Length);
    }
}
