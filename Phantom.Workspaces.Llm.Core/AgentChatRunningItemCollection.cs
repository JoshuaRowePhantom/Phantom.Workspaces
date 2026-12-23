using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Phantom.Workspaces.Llm;

public sealed class AgentChatRunningItemCollection : ReadOnlyObservableCollection<AgentChatRunningItem>
{
    private readonly RunningItems items;

    public AgentChatRunningItemCollection()
        : this(new RunningItems())
    {
    }

    private AgentChatRunningItemCollection(RunningItems items)
        : base(items)
    {
        this.items = items;
    }

    internal void Add(AgentChatRunningItem item) => this.items.Add(item);

    internal void Insert(int index, AgentChatRunningItem item) => this.items.Insert(index, item);

    internal void SetItem(int index, AgentChatRunningItem item) => this.items[index] = item;

    internal void RemoveAt(int index) => this.items.RemoveAt(index);
    internal void Move(int oldIndex, int newIndex) => this.items.Move(oldIndex, newIndex);

    internal bool Remove(AgentChatRunningItem item) => this.items.Remove(item);

    internal void Clear() => this.items.Clear();

    internal void ReplaceAll(AgentChatRunningItem[] replacement) => this.items.ReplaceAll(replacement);

    private sealed class RunningItems : ObservableCollection<AgentChatRunningItem>
    {
        internal void ReplaceAll(AgentChatRunningItem[] replacement)
        {
            this.CheckReentrancy();
            this.Items.Clear();
            foreach (var item in replacement) this.Items.Add(item);
            this.OnPropertyChanged(new PropertyChangedEventArgs(nameof(this.Count)));
            this.OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            this.OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
