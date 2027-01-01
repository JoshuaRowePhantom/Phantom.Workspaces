using System;
using System.Collections.Generic;
using System.Linq;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

// Tail append and unlinking an addressed occurrence are constant-time. First-occurrence
// changes repair only the occurrence/name links whose encounter ordering actually changes.
internal sealed class OrderedToolNames
{
    private sealed class NameState(string name)
    {
        internal readonly string Name = name;
        internal readonly LinkedList<long> Occurrences = [];
        internal LinkedListNode<NameState> Position = null!;
        internal long First => this.Occurrences.First!.Value;
    }

    private readonly Dictionary<string, NameState> byName = new(StringComparer.Ordinal);
    private readonly Dictionary<long, (NameState State, LinkedListNode<long> Node)> byOrder = [];
    private readonly LinkedList<NameState> names = [];
    private readonly LinkedList<long> occurrences = [];
    private readonly Dictionary<long, LinkedListNode<long>> positions = [];
    internal long RepairVisits { get; private set; }

    internal IReadOnlyList<string> Names => this.names.Select(state => state.Name).ToArray();
    internal IReadOnlyList<string> Preview
    {
        get
        {
            var preview = this.names.Take(16).Select(state => state.Name).ToList();
            if (this.names.Count > preview.Count) preview.Add($"+{this.names.Count - preview.Count} more (inspect calls)");
            return preview;
        }
    }

    internal IEnumerable<string> PreviousNames(string name)
    {
        if (!this.byName.TryGetValue(name, out var state)) yield break;
        for (var previous = state.Position.Previous; previous is not null; previous = previous.Previous)
        {
            this.RepairVisits++;
            yield return previous.Value.Name;
        }
    }

    internal void Add(long order, string name)
    {
        if (!this.positions.TryGetValue(order, out var position))
            this.positions.Add(order, position = this.occurrences.AddLast(order));
        if (!this.byName.TryGetValue(name, out var state))
        {
            state = new(name);
            state.Position = this.names.AddLast(state);
            this.byName.Add(name, state);
        }
        var after = state.Occurrences.Last;
        if (state.Occurrences.First is { } first && order < first.Value) after = null;
        else if (after is not null && after.Value > order)
        {
            // Start at the edited occurrence, never at the unrelated growing suffix.
            var previous = position.Previous;
            while (previous is not null && this.byOrder[previous.Value].State != state)
            {
                this.RepairVisits++;
                previous = previous.Previous;
            }
            after = previous is null ? null : this.byOrder[previous.Value].Node;
        }
        var node = after is null ? state.Occurrences.AddFirst(order) : state.Occurrences.AddAfter(after, order);
        this.byOrder.Add(order, (state, node));
        this.Reposition(state);
    }

    internal void Rename(long order, string name)
    {
        if (this.byOrder[order].State.Name == name) return;
        this.DetachName(order);
        this.Add(order, name);
    }

    internal string Remove(long order)
    {
        var name = this.byOrder[order].State.Name;
        this.DetachName(order);
        this.occurrences.Remove(this.positions[order]);
        this.positions.Remove(order);
        return name;
    }

    private void DetachName(long order)
    {
        var (state, node) = this.byOrder[order];
        this.byOrder.Remove(order);
        state.Occurrences.Remove(node);
        if (state.Occurrences.Count == 0)
        {
            this.names.Remove(state.Position);
            this.byName.Remove(state.Name);
        }
        else this.Reposition(state);
    }

    private void Reposition(NameState state)
    {
        var node = state.Position;
        var before = node.Previous;
        if (before is not null && before.Value.First > state.First)
        {
            while (before.Previous is { } previous && previous.Value.First > state.First)
            {
                this.RepairVisits++;
                before = previous;
            }
            this.RepairVisits++;
            this.names.Remove(node);
            this.names.AddBefore(before, node);
            return;
        }
        var after = node.Next;
        if (after is null || after.Value.First > state.First) return;
        while (after.Next is { } next && next.Value.First < state.First)
        {
            this.RepairVisits++;
            after = next;
        }
        this.RepairVisits++;
        this.names.Remove(node);
        this.names.AddAfter(after, node);
    }
}
