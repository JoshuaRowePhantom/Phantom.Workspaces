using System.Collections;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Tests;

public sealed class RunningDeltaCaptureTests
{
    [Fact]
    public void NullContents_RetainTheirMessageAndOccurrenceAcrossOwnedCollectionPaths()
    {
        var partial = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = null! };
        var items = new AgentChatMessageCollection { partial };
        Assert.Same(partial, Assert.Single(items));
        Assert.Null(items[0].Contents);
        var token = Assert.Single(items.CaptureTokens());
        Assert.Empty(token.Contents);
        Assert.Equal(0, token.LastContent);
        var populated = partial with { Contents = [new TextContent("complete")] };
        items[0] = populated;
        Assert.Equal(token.Message, items.OccurrenceAt(0));
        Assert.Equal([new ContentOccurrence(1)], Assert.Single(items.CaptureTokens()).Contents);
        items[0] = partial;
        Assert.Null(items[0].Contents);
        Assert.Equal(1, Assert.Single(items.CaptureTokens()).LastContent);
        Assert.Empty(Assert.Single(items.CaptureTokens()).Contents);
        items[0] = populated;
        Assert.Equal([new ContentOccurrence(2)], Assert.Single(items.CaptureTokens()).Contents);

        var manager = new AgentRunningItems(new());
        var running = manager.Create(partial, partial);
        Assert.All(running.Items, item => Assert.Same(partial, item));
        Assert.NotEqual(running.OwnedItems.OccurrenceAt(0), running.OwnedItems.OccurrenceAt(1));
        manager.Update(running, [populated, partial]);
        Assert.Same(populated, running.Items[0]);
        Assert.Null(running.Items[1].Contents);

        var copied = AgentChatPayloadCapture.CaptureMessage(partial).Value;
        Assert.NotSame(partial, copied);
        Assert.Null(copied.Contents);
        var restored = new AgentChatMessageCollection();
        restored.RestoreBaseline([partial], [new(new(8), [], 3)], 4);
        Assert.Null(Assert.Single(restored).Contents);
        Assert.True(restored.ApplyDeltas(new(4, 5,
            [new(new(8), RunningMessageChangeKind.Replace, 0, -1, null,
                [new(new(4), RunningContentChangeKind.Append, 0, populated.Contents[0])], IsContentDelta: true)])));
        Assert.Same(populated.Contents[0], Assert.Single(restored[0].Contents));
        Assert.Equal([new ContentOccurrence(4)], Assert.Single(restored.CaptureTokens()).Contents);
        Assert.Throws<ArgumentException>(() => restored.RestoreBaseline([partial],
            [new(new(9), [new(1)], 1)], 6));
        Assert.Equal(5, restored.Revision);
        Assert.Equal(new MessageOccurrence(8), restored.OccurrenceAt(0));
    }

    [Fact]
    public void RejectedInsert_DoesNotMutateOccurrencesOrConsumeTheirHighWaterMark()
    {
        var accepted = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("accepted")] };
        var rejected = accepted with { Contents = new ForbiddenContents() };
        var items = new AgentChatMessageCollection { accepted };
        var notifications = 0;
        items.CollectionChanged += (_, _) => notifications++;
        Assert.Throws<InvalidOperationException>(() => items.Insert(0, rejected));
        Assert.Same(accepted, Assert.Single(items));
        var token = Assert.Single(items.CaptureTokens());
        Assert.Equal(new MessageOccurrence(1), token.Message);
        Assert.Equal([new ContentOccurrence(1)], token.Contents);
        Assert.Equal(1, token.LastContent);
        Assert.False(items.TryCaptureTokens(new(2), out _));
        Assert.Equal(0, notifications);
        Assert.Equal(0, items.Revision);

        Assert.Throws<InvalidOperationException>(() => items.ApplyDeltas(new(0, 1,
            [new(new(99), RunningMessageChangeKind.Append, 1, -1, accepted,
                [new(new(0), RunningContentChangeKind.Append, 0, accepted.Contents[0])])])));
        Assert.Same(accepted, Assert.Single(items));
        Assert.Equal(token.Message, Assert.Single(items.CaptureTokens()).Message);
        Assert.False(items.TryCaptureTokens(new(99), out _));
        Assert.Equal(0, notifications);
        Assert.Equal(0, items.Revision);
        items.Add(accepted);
        Assert.Equal(new MessageOccurrence(2), items.OccurrenceAt(1));
        Assert.Equal(1, notifications);
        items.Move(1, 0);
        items.RemoveAt(1);
        Assert.Same(accepted, Assert.Single(items));
        Assert.Equal(new MessageOccurrence(2), Assert.Single(items.CaptureTokens()).Message);
    }

    [Theory]
    [InlineData(System.Collections.Specialized.NotifyCollectionChangedAction.Add)]
    [InlineData(System.Collections.Specialized.NotifyCollectionChangedAction.Replace)]
    [InlineData(System.Collections.Specialized.NotifyCollectionChangedAction.Reset)]
    public void RejectedCapturedRange_PreparesCountsBeforeChangingAnyOwnedRows(
        System.Collections.Specialized.NotifyCollectionChangedAction action)
    {
        var accepted = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("accepted")] };
        var rejected = accepted with { Contents = new ForbiddenContents() };
        var items = new AgentChatMessageCollection { accepted, accepted };
        var replacement = accepted with { Contents = [] };
        var change = action switch
        {
            System.Collections.Specialized.NotifyCollectionChangedAction.Add
                => new System.Collections.Specialized.NotifyCollectionChangedEventArgs(action, new[] { replacement, rejected }, 1),
            System.Collections.Specialized.NotifyCollectionChangedAction.Replace
                => new System.Collections.Specialized.NotifyCollectionChangedEventArgs(action, new[] { replacement, rejected }, new[] { accepted, accepted }, 0),
            _ => new System.Collections.Specialized.NotifyCollectionChangedEventArgs(action),
        };
        var notifications = 0;
        items.CollectionChanged += (_, _) => notifications++;
        Assert.Throws<InvalidOperationException>(() => items.Apply(change, [replacement, rejected]));
        Assert.Equal(2, items.Count);
        Assert.All(items, item => Assert.Same(accepted, item));
        Assert.Equal([new MessageOccurrence(1), new MessageOccurrence(2)],
            items.CaptureTokens().Select(token => token.Message));
        Assert.All(items.CaptureTokens(), token =>
        {
            Assert.Equal([new ContentOccurrence(1)], token.Contents);
            Assert.Equal(1, token.LastContent);
        });
        Assert.Equal(0, notifications);
        items.Add(accepted);
        Assert.Equal(new MessageOccurrence(3), items.OccurrenceAt(2));
    }

    [Fact]
    public void CapturedRange_ImportsOnlyAddressedTokensWithoutReplacingOwnedRecordsOrInventingRevisions()
    {
        var message = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [new TextContent("baseline")] };
        var source = new AgentChatMessageCollection();
        source.RestoreBaseline([message, message],
            [new(new(8), [new(10)], 10), new(new(12), [new(19)], 19)], 4);
        var frozen = new[] { message, message };
        var copy = new AgentChatMessageCollection();
        copy.Apply(new(System.Collections.Specialized.NotifyCollectionChangedAction.Reset),
            frozen, source.CaptureTokens(), source.Revision);
        Assert.Same(message, copy[0]);
        var replacement = message with { Contents = [new TextContent("changed")] };
        source[1] = replacement;
        copy.Apply(new(System.Collections.Specialized.NotifyCollectionChangedAction.Replace,
            replacement, message, 1), [replacement], source.CaptureTokens(1, 1), source.Revision);
        Assert.Equal(4, copy.Revision);
        var expected = source.CaptureTokens();
        var actual = copy.CaptureTokens();
        Assert.Equal(expected.Length, actual.Length);
        for (var index = 0; index < expected.Length; index++)
        {
            Assert.Equal(expected[index].Message, actual[index].Message);
            Assert.Equal(expected[index].Contents, actual[index].Contents);
            Assert.Equal(expected[index].LastContent, actual[index].LastContent);
        }
        Assert.Same(message, copy[0]);
        Assert.Same(replacement, copy[1]);
        copy.ApplyDeltas(new(4, 5,
            [new(new(13), RunningMessageChangeKind.Append, 2, -1, message, [])]));
        Assert.Equal(new MessageOccurrence(13), copy.OccurrenceAt(2));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ContentSnapshot_IndexedCorrectionsRemainPersistentWithoutMaterializingUntouchedPrefixes(int index)
    {
        AIContent[] values = [new TextContent("first"), new TextContent("second"), new TextContent("third")];
        var materializations = 0;
        var original = AgentChatContentSnapshot.Empty;
        foreach (var value in values) original = original.Append(value, () => materializations++);
        var correction = new TextContent("corrected");
        var tail = new TextContent("appended");
        var edited = original.Replace(index, correction);
        var appended = edited.Append(tail);
        Assert.Equal(0, materializations);
        Assert.Equal(values, original);
        var expected = values.ToArray();
        expected[index] = correction;
        Assert.Equal(expected, edited);
        Assert.Equal(expected.Append(tail), appended);
        Assert.Equal(0, materializations);
        Assert.Same(correction, appended[index]);
        Assert.Same(tail, appended[3]);
        Assert.Equal(1, materializations);
        Assert.Equal(expected.Where((_, position) => position != index), edited.RemoveAt(index));
        Assert.Same(values[index], original[index]);
        Assert.Equal(2, materializations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void RestoreBaseline_InvalidTokensDoNotMutateTheAcceptedOwner(int invalid)
    {
        var items = new AgentChatMessageCollection();
        var message = new AgentChatHistoryItem
            { Role = ChatRole.Assistant, Contents = [new TextContent("one"), new TextContent("two")] };
        items.RestoreBaseline([message], [new(new(4), [new(6), new(7)], 7)], 5);
        var accepted = items[0];
        RunningMessageTokens[] tokens =
            [new(new(9999), [new(10), new(11)], 11), new(new(10000), [new(1), new(2)], 2)];
        tokens[1] = invalid switch
        {
            0 => tokens[1] with { Message = new(0) },
            1 => tokens[1] with { Message = tokens[0].Message },
            2 => tokens[1] with { Contents = [new(1), new(1)] },
            3 => tokens[1] with { LastContent = 1 },
            4 => tokens[1] with { Contents = [new(1)] },
            7 => tokens[1] with { Contents = [new(0), new(2)] },
            _ => tokens[1],
        };
        var notifications = 0;
        items.CollectionChanged += (_, _) => notifications++;
        Assert.Throws<ArgumentException>(() => items.RestoreBaseline([message, message],
            invalid == 6 ? tokens[..1] : tokens, invalid == 5 ? -1 : 6));
        Assert.Same(accepted, Assert.Single(items));
        Assert.Equal(5, items.Revision);
        Assert.Equal(new MessageOccurrence(4), Assert.Single(items.CaptureTokens()).Message);
        Assert.Equal(0, notifications);
        Assert.True(items.ApplyDeltas(new(5, 6,
            [new(new(5), RunningMessageChangeKind.Append, 1, -1, message, [])])));
        Assert.Equal(2, items.Count);
    }

    [Fact]
    public void ApplyCapturedDeltas_MoveAndRetireOccurrencesWithoutMergingRepeatedCallIds()
    {
        var items = new AgentChatMessageCollection();
        var first = new AgentChatHistoryItem
            { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("same", "first")] };
        var second = first with { Contents = [new FunctionCallContent("same", "retry")] };
        items.RestoreBaseline([first, second],
            [new(new(8), [new(10)], 10), new(new(9), [new(11)], 11)], 4);
        var retainedFirst = items[0];
        var retainedSecond = items[1];
        items.ApplyDeltas(new(4, 5, [new(new(9), RunningMessageChangeKind.Move, 0, 1, null, [])]));
        Assert.Same(retainedSecond, items[0]);
        Assert.Same(retainedFirst, items[1]);
        Assert.Equal([new(11)], items.CaptureTokens()[0].Contents);
        items.ApplyDeltas(new(5, 6, [new(new(9), RunningMessageChangeKind.Remove, 0, -1, null, [])]));
        Assert.Same(retainedFirst, Assert.Single(items));
        Assert.Throws<InvalidOperationException>(() => items.ApplyDeltas(new(6, 7,
            [new(new(9), RunningMessageChangeKind.Append, 1, -1, second, [])])));
        Assert.Equal(6, items.Revision);
        Assert.Same(retainedFirst, Assert.Single(items));
    }

    [Fact]
    public void Capture_OnlyChangedLeaves_AreOwnedWithoutEnumeratingMessageView()
    {
        var argument = new Dictionary<string, object?> { ["nested"] = new List<string> { "accepted" } };
        var call = new FunctionCallContent("call", "tool", argument);
        var item = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = new ForbiddenContents() };
        var envelope = new RunningDeltaEnvelope(4, 5,
            [new(new(7), RunningMessageChangeKind.Replace, 0, -1, item,
                [new(new(11), RunningContentChangeKind.Replace, 2, call)])]);
        var captured = AgentChatRunningDelta.Capture(envelope);
        ((List<string>)argument["nested"]!)[0] = "mutated";
        var change = Assert.Single(captured.Value.Changes);
        Assert.True(change.IsContentDelta);
        Assert.Empty(change.Item!.Contents);
        var owned = Assert.IsType<FunctionCallContent>(Assert.Single(change.Contents).OwnedValue);
        Assert.Equal("accepted", Assert.Single(Assert.IsType<List<string>>(owned.Arguments!["nested"])));
        Assert.Equal(new ContentOccurrence(11), Assert.Single(change.Contents).Content);
        Assert.True(captured.Bytes > 0);
    }

    [Fact]
    public void ApplyCapturedDeltas_PreservesUntouchedContentsAndOwnedBaselineTokens()
    {
        var manager = new AgentRunningItems(new());
        var running = manager.Create();
        var first = new FunctionCallContent("same", "one", null);
        var second = new FunctionCallContent("same", "two", null);
        var third = new FunctionCallContent("third", "three", null);
        var baseline = new AgentChatHistoryItem { Role = ChatRole.Assistant, Contents = [first, second] };
        running.OwnedItems.RestoreBaseline([baseline],
            [new(new(8), [new(10), new(11)], 11)], 4);
        var old = running.Items[0];
        var correction = new FunctionCallContent("same", "corrected",
            new Dictionary<string, object?> { ["argument"] = "changed" });
        var metadata = baseline with { Contents = [] };
        manager.ApplyDeltas(running, new(4, 5,
        [
            new(new(8), RunningMessageChangeKind.Replace, 0, -1, metadata,
            [
                new(new(11), RunningContentChangeKind.Replace, 1, correction),
                new(new(12), RunningContentChangeKind.Append, 2, third),
            ], IsContentDelta: true),
        ]));
        Assert.Equal(2, old.Contents.Count);
        Assert.Same(first, running.Items[0].Contents[0]);
        Assert.Same(correction, running.Items[0].Contents[1]);
        Assert.Same(third, running.Items[0].Contents[2]);
        var tokens = Assert.Single(running.OwnedItems.CaptureTokens());
        Assert.Equal(new MessageOccurrence(8), tokens.Message);
        Assert.Equal([new(10), new(11), new ContentOccurrence(12)], tokens.Contents);
        manager.ApplyDeltas(running, new(5, 6,
        [
            new(new(8), RunningMessageChangeKind.Replace, 0, -1, null,
                [new(new(11), RunningContentChangeKind.Remove, 1, null)], IsContentDelta: true),
        ]));
        Assert.Equal([first, third], running.Items[0].Contents);
        Assert.Equal([new(10), new ContentOccurrence(12)], Assert.Single(running.OwnedItems.CaptureTokens()).Contents);
        Assert.Equal(12, Assert.Single(running.OwnedItems.CaptureTokens()).LastContent);
    }

    private sealed class ForbiddenContents : IReadOnlyList<AIContent>
    {
        public int Count => throw new InvalidOperationException("The whole message must not be captured.");
        public AIContent this[int index] => throw new InvalidOperationException();
        public IEnumerator<AIContent> GetEnumerator() => throw new InvalidOperationException();
        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
    }
}
