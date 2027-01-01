using System.Collections;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

/// <summary>Ranked visible ordinals, with logarithmic insertion at either history boundary.</summary>
internal sealed class DisplayHistoryPositionIndex : IReadOnlyList<int>
{
    private sealed class Node(int value)
    {
        internal readonly int Value = value;
        internal Node? Left;
        internal Node? Right;
        internal int Height = 1;
        internal int Count = 1;
    }

    private Node? root;
    public int Count => Size(this.root);
    internal int Height => Depth(this.root);

    public int this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, this.Count);
            var current = this.root!;
            while (true)
            {
                var left = Size(current.Left);
                if (index == left) return current.Value;
                if (index < left) current = current.Left!;
                else { index -= left + 1; current = current.Right!; }
            }
        }
    }

    internal int BinarySearch(int value)
    {
        var current = this.root;
        var rank = 0;
        while (current is not null)
        {
            if (value == current.Value) return rank + Size(current.Left);
            if (value < current.Value) current = current.Left;
            else { rank += Size(current.Left) + 1; current = current.Right; }
        }
        return ~rank;
    }

    internal void Add(int value) => this.root = Insert(this.root, value);
    internal void Remove(int value) => this.root = Delete(this.root, value);
    internal void Clear() => this.root = null;

    internal void ReplaceSorted(IReadOnlyList<int> values, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        cancellationToken.ThrowIfCancellationRequested();
        var next = 0;
        var previous = 0;
        Node? Build(int count)
        {
            if (count == 0) return null;
            cancellationToken.ThrowIfCancellationRequested();
            var left = Build(count / 2);
            cancellationToken.ThrowIfCancellationRequested();
            var value = values[next];
            if (next != 0 && value <= previous)
                throw new ArgumentException("Visible positions must be strictly increasing.", nameof(values));
            previous = value;
            next++;
            var node = new Node(value) { Left = left, Right = Build(count - count / 2 - 1) };
            Update(node);
            return node;
        }
        var replacement = Build(values.Count);
        cancellationToken.ThrowIfCancellationRequested();
        this.root = replacement;
    }

    internal IEnumerable<int> Between(int first, int end)
        => Between(this.root, first, end);

    private static IEnumerable<int> Between(Node? node, int first, int end)
    {
        if (node is null) yield break;
        if (node.Value > first)
            foreach (var value in Between(node.Left, first, end)) yield return value;
        if (node.Value >= first && node.Value < end) yield return node.Value;
        if (node.Value < end)
            foreach (var value in Between(node.Right, first, end)) yield return value;
    }

    internal void RemoveRange(int index, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if ((long)index + count > this.Count) throw new ArgumentOutOfRangeException(nameof(count));
        for (var offset = 0; offset < count; offset++) this.Remove(this[index]);
    }

    private static int Size(Node? node) => node?.Count ?? 0;
    private static int Depth(Node? node) => node?.Height ?? 0;
    private static void Update(Node node)
    {
        node.Count = 1 + Size(node.Left) + Size(node.Right);
        node.Height = 1 + Math.Max(Depth(node.Left), Depth(node.Right));
    }
    private static Node RotateLeft(Node node)
    {
        var right = node.Right!;
        node.Right = right.Left;
        right.Left = node;
        Update(node);
        Update(right);
        return right;
    }
    private static Node RotateRight(Node node)
    {
        var left = node.Left!;
        node.Left = left.Right;
        left.Right = node;
        Update(node);
        Update(left);
        return left;
    }
    private static Node Balance(Node node)
    {
        Update(node);
        if (Depth(node.Left) - Depth(node.Right) > 1)
        {
            if (Depth(node.Left!.Right) > Depth(node.Left.Left)) node.Left = RotateLeft(node.Left);
            return RotateRight(node);
        }
        if (Depth(node.Right) - Depth(node.Left) > 1)
        {
            if (Depth(node.Right!.Left) > Depth(node.Right.Right)) node.Right = RotateRight(node.Right);
            return RotateLeft(node);
        }
        return node;
    }
    private static Node Insert(Node? node, int value)
    {
        if (node is null) return new(value);
        if (value < node.Value) node.Left = Insert(node.Left, value);
        else if (value > node.Value) node.Right = Insert(node.Right, value);
        return Balance(node);
    }
    private static Node? Delete(Node? node, int value)
    {
        if (node is null) return null;
        if (value < node.Value) node.Left = Delete(node.Left, value);
        else if (value > node.Value) node.Right = Delete(node.Right, value);
        else
        {
            if (node.Left is null) return node.Right;
            if (node.Right is null) return node.Left;
            var successor = node.Right;
            while (successor.Left is not null) successor = successor.Left;
            var replacement = new Node(successor.Value) { Left = node.Left, Right = Delete(node.Right, successor.Value) };
            return Balance(replacement);
        }
        return Balance(node);
    }
    public IEnumerator<int> GetEnumerator()
    {
        var stack = new Stack<Node>();
        var current = this.root;
        while (current is not null || stack.Count != 0)
        {
            while (current is not null) { stack.Push(current); current = current.Left; }
            current = stack.Pop();
            yield return current.Value;
            current = current.Right;
        }
    }
    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
}
