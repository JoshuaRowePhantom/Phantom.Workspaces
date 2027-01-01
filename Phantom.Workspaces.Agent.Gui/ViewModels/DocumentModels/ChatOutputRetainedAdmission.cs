using System;
using System.Collections.Generic;
using System.Linq;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class ChatMessageHtmlTransformer
{
    private bool TryReconcileRetainedStructure(int first, int last)
    {
        if (!this.ownsFrozenContents || this.Target.Any(slot =>
            this.isRunActive?.Invoke(slot.Model.Source.AssistantRunId) == true ||
            slot.Group is not null && !slot.Model.CanRetainGroupMembership))
            return false;
        this.RefreshIndexes();
        var start = this.GetRebuildStart(first);
        var plan = this.PlanSupplementalResults();
        for (var index = 0; index < this.Target.Count; index++)
        {
            var slot = this.Target[index];
            if (!IsToolResultOnlyItem(slot.Model.Source)) continue;
            var visible = !plan.MatchesByResult.ContainsKey(index) && !slot.Model.ProducesNoVisibleContent;
            if (visible == slot.HasDomElement) continue;
            start = Math.Min(start, this.GetRebuildStart(index));
            last = Math.Max(last, index);
            if (!visible && slot.Model.IsInserted)
            {
                this.sink.RemoveContent(slot.Model.ElementId);
                slot.Model.IsInserted = false;
            }
            slot.HasDomElement = visible;
        }
        this.ApplySupplementalResults(plan);
        var end = Math.Min(last + 1, this.Target.Count);
        while (end < this.Target.Count &&
            (!this.Target[end].HasDomElement || this.Target[end].Group is not null ||
                this.Target[end].Model.IsToolCallOnly))
            end++;
        for (var index = start; index < end; index++) this.CacheSlot(index);
        this.ReconcileRetainedGroups(start, end);
        this.ReconcileRoleHeaders(start);
        return true;
    }

    private void ReconcileRetainedResultAdmission(int first, int last,
        HashSet<(RenderSlot Owner, string CallId)> changed)
    {
        var start = this.GetRebuildStart(first);
        var end = this.Target.Count;
        var hidden = new List<RenderSlot>();
        for (var index = first; index < this.Target.Count; index++)
        {
            var slot = this.Target[index];
            var wasVisibleBarrier = slot.HasDomElement && !slot.Model.IsToolCallOnly;
            this.OwnershipMetadataVisits++;
            if (IsToolResultOnlyItem(slot.Model.Source))
            {
                var admitted = this.TryMatchResultRow(slot.Model.Source, index, out var matches);
                this.resultAdmissions.TryGetValue(index, out var previous);
                if (previous is not null)
                    foreach (var (owner, result) in previous) changed.Add((owner, result.CallId!));
                foreach (var (owner, result) in matches) changed.Add((owner, result.CallId!));
                this.RecordResultAdmission(index, matches);
                if (admitted && slot.HasDomElement) hidden.Add(slot);
                slot.HasDomElement = !admitted && !slot.Model.ProducesNoVisibleContent;
            }
            this.CacheSlot(index);
            // A stable visible boundary makes subsequent admission and grouping independent.
            if (index >= last && wasVisibleBarrier && slot.HasDomElement &&
                !slot.Model.IsToolCallOnly && slot.Group is null)
            {
                end = index;
                break;
            }
        }
        foreach (var (owner, callId) in changed)
        {
            var winner = this.resultContributions.TryGetValue((owner, callId), out var rows) ? rows.Values[^1] : null;
            if (this.SetOwnedSupplementalWinner(owner, callId, winner))
                owner.Group?.RefreshOwnedInlineResults(owner.Model, [callId]);
        }
        foreach (var slot in hidden)
        {
            this.sink.RemoveContent(slot.Model.ElementId);
            slot.Model.IsInserted = false;
        }
        this.ReconcileRetainedGroups(start, end);
        this.ReconcileRoleHeaders(start);
    }

    private void ReconcileRetainedGroups(int start, int end)
    {
        var oldGroups = new HashSet<ToolCallGroupHtmlModel>();
        var oldGroupsBySlot = new Dictionary<RenderSlot, ToolCallGroupHtmlModel?>();
        var sections = new List<List<RenderSlot>>();
        var sectionsBySlot = new Dictionary<RenderSlot, List<RenderSlot>>();
        for (var index = start; index < end; index++)
        {
            this.OwnershipMetadataVisits++;
            var slot = this.Target[index];
            oldGroupsBySlot.Add(slot, slot.Group);
            if (slot.Group is { } oldGroup) oldGroups.Add(oldGroup);
            if (!slot.HasDomElement || !(slot.Model.IsToolCallOnly || slot.Model.HasGroupedNarrationTail)) continue;
            var previous = this.FindGroupablePredecessor(index);
            if (previous is null || !sectionsBySlot.TryGetValue(previous, out var section))
                sections.Add(section = []);
            section.Add(slot);
            sectionsBySlot.Add(slot, section);
        }
        var used = new HashSet<ToolCallGroupHtmlModel>();
        var removedMessages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in sections)
        {
            var first = section[0];
            var grouped = section.Count > 1 || first.Model.Source.AssistantRunId is not null;
            var oldGroup = oldGroupsBySlot[first];
            if (!grouped)
            {
                if (oldGroup is not null)
                {
                    first.Model.DemoteRetainedGroup(oldGroup.GroupId);
                    first.Group = null;
                    first.IsTopLevelFirstGroupMember = false;
                }
                continue;
            }
            var group = section.Select(slot => oldGroupsBySlot[slot])
                .FirstOrDefault(candidate => candidate is not null && !used.Contains(candidate));
            if (group is not null) used.Add(group);
            if (group is null)
            {
                group = new(first.Model.SourceIndex, this.groupIdForSourceIndex(first.Model.SourceIndex),
                    this.sink, first.Model, this.isRunning, expandedOnPromotion: true);
                foreach (var slot in section.Skip(1)) group.AppendItemStateOnly(slot.Model);
                this.sink.UpdateContent(this.containerPath, ChatOutputUpdateLocation.Append, group.BuildHtml("", ""));
                used.Add(group);
            }
            var reordered = !group.Members.SequenceEqual(section.Select(slot => slot.Model));
            if (reordered)
                group.ReplaceRetainedMembers(section.Select(slot => slot.Model).ToArray());
            foreach (var slot in section)
            {
                if (reordered || !ReferenceEquals(oldGroupsBySlot[slot], group))
                {
                    if (oldGroupsBySlot[slot] is null)
                    {
                        slot.Model.FlattenRetainedTools();
                        if (!slot.Model.IsInserted)
                        {
                            this.sink.UpdateContent(ChatOutputHtmlRenderer.ToolGroupBodyId(group.GroupId),
                                ChatOutputUpdateLocation.Append, slot.Model.BuildGroupedMemberHtml());
                            var tail = slot.Model.BuildGroupedMemberPostGroupHtml();
                            if (tail.Length != 0)
                                this.sink.UpdateContent(ChatOutputHtmlRenderer.ContentsContainerId(group.GroupId),
                                    ChatOutputUpdateLocation.Append, tail);
                            slot.Model.IsInserted = true;
                        }
                        else
                        {
                            removedMessages.Add(slot.Model.ElementId);
                            slot.Model.MoveRetainedGroupElements(group.GroupId);
                        }
                    }
                    else slot.Model.MoveRetainedGroupElements(group.GroupId);
                }
                slot.Group = group;
                slot.IsTopLevelFirstGroupMember = ReferenceEquals(slot, first);
                slot.Model.IsInserted = true;
            }
        }
        foreach (var id in removedMessages) this.sink.RemoveContent(id);
        foreach (var group in oldGroups)
            if (!used.Contains(group))
            {
                group.Retire();
                this.sink.RemoveContent(group.GroupId);
            }

        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = start; index < end; index++)
        {
            var slot = this.Target[index];
            this.CacheSlot(index);
            if (!slot.HasDomElement) continue;
            var root = slot.Group?.GroupId ?? slot.Model.ElementId;
            if (!seen.Add(root)) continue;
            if (this.isRunning && slot.Group?.HistoryOwnerContainer is not null) continue;
            if (!slot.Model.IsInserted)
            {
                this.sink.UpdateContent(this.containerPath, ChatOutputUpdateLocation.Append, slot.Model.BuildHtml());
                slot.Model.IsInserted = true;
            }
            roots.Add(root);
        }
        var following = end < this.Target.Count ? this.Target[end].PreviousDomAfter : null;
        string? before = following?.Group?.GroupId ?? following?.Model.ElementId;
        for (var index = roots.Count - 1; index >= 0; index--)
        {
            var root = roots[index];
            this.sink.MoveContent(new(root, root, this.containerPath, this.containerPath, before, before));
            before = root;
        }
    }
}
