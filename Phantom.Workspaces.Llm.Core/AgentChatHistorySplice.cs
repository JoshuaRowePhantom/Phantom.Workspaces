using System.Collections.Specialized;

namespace Phantom.Workspaces.Llm;

internal readonly record struct AgentChatHistorySplice(
    NotifyCollectionChangedAction Action, int OldIndex, int NewIndex, int OldCount, int NewCount)
{
    internal int? Map(int index)
    {
        var end = checked(this.OldIndex + this.OldCount);
        switch (this.Action)
        {
            case NotifyCollectionChangedAction.Add:
                return index >= this.NewIndex ? checked(index + this.NewCount) : index;
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
                if (index >= this.OldIndex && index < end) return null;
                var remaining = index >= end ? index - this.OldCount : index;
                return this.Action == NotifyCollectionChangedAction.Replace && remaining >= this.NewIndex
                    ? checked(remaining + this.NewCount) : remaining;
            case NotifyCollectionChangedAction.Move:
                if (index >= this.OldIndex && index < end)
                    return checked(this.NewIndex + index - this.OldIndex);
                var removed = index >= end ? index - this.OldCount : index;
                return removed >= this.NewIndex ? checked(removed + this.OldCount) : removed;
            default:
                throw new InvalidOperationException("This history change does not preserve ordinal correspondence.");
        }
    }
}
