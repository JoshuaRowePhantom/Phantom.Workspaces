using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ChatOutputCanonicalBindingTests
{
    [Fact]
    public void OwnedSegmentFlattening_RetiresAlreadyQueuedInlineSummary()
    {
        var source = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            AssistantRunId = "run",
            Contents = [new FunctionCallContent("call", "initial"), new FunctionResultContent("call", "complete")],
        };
        var sink = new RecordingChatOutputHtmlSink();
        var model = new ChatMessageHtmlModel(0, "message", source, () => false, sink,
            ownsFrozenContents: true, contentOccurrences: [new(1), new(2)]);
        model.IsInserted = true;
        var replacement = source with
        {
            Contents = [new FunctionCallContent("call", "renamed"), source.Contents[1]],
        };
        var commandsBeforeFlush = 0;
        using (AgentChatProjectionBatch.Begin())
        {
            Assert.True(model.TryPatchOwnedCalls(replacement,
                new(new(1), RunningMessageChangeKind.Replace, 0, -1, replacement,
                    [new(new(1), RunningContentChangeKind.Replace, 0, replacement.Contents[0])],
                    IsContentDelta: true), out _, null));
            model.SetIsInsideMessageLevelToolGroup(true, emit: false);
            commandsBeforeFlush = sink.Commands.Count;
        }

        Assert.Equal(commandsBeforeFlush, sink.Commands.Count);
        Assert.True(model.CanRetainGroupMembership);
        Assert.Contains("renamed", model.BuildGroupedMemberHtml());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OwnedSnapshotAppend_RequiresExactPublishedContentPrefix(bool owned)
    {
        var source = new AgentChatHistoryItem
        {
            Role = ChatRole.Assistant,
            Contents = [new FunctionCallContent("call", "read"), new FunctionResultContent("call", "original")],
        };
        var model = new ChatMessageHtmlModel(0, "message", source, () => false,
            new RecordingChatOutputHtmlSink(), ownsFrozenContents: owned);
        model.UpdateForReplacement(source, false, baselineTokens: [new(1), new(2)]);

        Assert.Equal(owned, model.HasOwnedContentPrefix([new(1), new(2), new(3)]));
        Assert.False(model.HasOwnedContents([new(1), new(2), new(3)]));
        Assert.False(model.HasOwnedContentPrefix([new(1)]));
        Assert.False(model.HasOwnedContentPrefix([new(2), new(1), new(3)]));
        Assert.False(model.HasOwnedContentPrefix([new(1), new(4), new(3)]));
        Assert.Equal(owned, model.ContainsOwnedContentSequence([new(3), new(1), new(4), new(2), new(5)]));
        Assert.False(model.ContainsOwnedContentSequence([new(2), new(1), new(3)]));
        Assert.False(model.ContainsOwnedContentSequence([new(1), new(3)]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OwnedCanonicalAdoption_PatchesCompletePayloadWithoutReplacingRoot(bool flat, bool standalone)
    {
        AgentChatHistoryItem Message(string value) => new()
        {
            Role = standalone ? ChatRole.Tool : ChatRole.Assistant,
            Contents = standalone
                ? [new FunctionResultContent("call", value)]
                : [new FunctionCallContent("call", "tool",
                       new Dictionary<string, object?> { ["complete"] = value }),
                   new FunctionResultContent("call", value)],
        };
        var initial = Message("original");
        var canonical = Message(new string('x', 8192));
        var tokens = Enumerable.Range(1, initial.Contents.Count)
            .Select(index => new ContentOccurrence(index)).ToArray();
        var sink = new RecordingChatOutputHtmlSink();
        var model = new ChatMessageHtmlModel(0, "original-message", initial, () => false, sink,
            ownsFrozenContents: true);
        model.SetIsInsideMessageLevelToolGroup(flat, false);
        model.UpdateForReplacement(initial, false, baselineTokens: tokens);
        model.IsInserted = true;
        model.BuildHtml();
        Assert.Empty(sink.Commands);

        model.AdoptFrozenSource(canonical, new(new MessageOccurrence(1), tokens, tokens.Length));

        Assert.Same(canonical, model.Source);
        Assert.DoesNotContain(sink.Commands, command => command.Location == ChatOutputUpdateLocation.Replace &&
            command.Path != ChatOutputHtmlRenderer.HeaderId(model.ElementId) &&
            !command.Path.EndsWith("-summary", StringComparison.Ordinal));
        var patches = sink.Commands.Where(command => command.ToolPatch is not null)
            .Select(command => command.ToolPatch!).ToArray();
        Assert.Equal(standalone ? 1 : 2, patches.Length);
        foreach (var expected in canonical.Contents)
            Assert.Contains(patches, patch => patch.InspectorJson is { } json &&
                JsonSerializer.Serialize(JsonSerializer.Deserialize<AIContent>(json)) ==
                JsonSerializer.Serialize(expected));
        Assert.Contains(new string('x', 8192), model.BuildHtml());
    }
}
