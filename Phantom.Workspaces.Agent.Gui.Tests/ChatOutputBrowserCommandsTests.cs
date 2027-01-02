using System.Collections.Generic;
using System.Text.Json;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ChatOutputBrowserCommandsTests
{
    [Fact]
    public void BeginGeneration_SerializesPersistentContainerNamespaceWithoutMutationPayload()
    {
        using var document = JsonDocument.Parse(ChatOutputBrowserCommands.BeginGeneration("new-generation"));
        var root = document.RootElement;
        Assert.Equal("generation", root.GetProperty("type").GetString());
        Assert.Equal("new-generation", root.GetProperty("generation").GetString());
        Assert.Equal(2, root.EnumerateObject().Count());
    }

    [Fact]
    public void ToolPatch_SerializesExactLeavesAndLosslessOccurrenceRevision()
    {
        var patch = new ChatOutputToolContentPatch("result", "message:content", long.MaxValue,
            "result &lt;changed&gt;", "<span>complete \"body\"</span>", "{\"number\":9007199254740993}");
        using var document = JsonDocument.Parse(ChatOutputBrowserCommands.PatchToolContent(patch, "generation"));
        var root = document.RootElement;
        Assert.Equal("patch-tool", root.GetProperty("type").GetString());
        Assert.Equal(patch.Path, root.GetProperty("path").GetString());
        Assert.Equal(patch.Occurrence, root.GetProperty("occurrence").GetString());
        Assert.Equal("9223372036854775807", root.GetProperty("revision").GetString());
        Assert.Equal(patch.SummaryHtml, root.GetProperty("summary").GetString());
        Assert.Equal(patch.BodyHtml, root.GetProperty("body").GetString());
        Assert.Equal(patch.InspectorJson, root.GetProperty("inspector").GetString());
        Assert.Equal("generation", root.GetProperty("generation").GetString());
        Assert.False(root.TryGetProperty("content", out _));
        Assert.False(root.TryGetProperty("open", out _));
    }

    [Fact]
    public void Move_SerializesBothOwnersAndOptionalInsertionFence()
    {
        var move = new ChatOutputContentMove("pair", "call:1", "group-body", "group:2", "following", "call:3");
        using var document = JsonDocument.Parse(ChatOutputBrowserCommands.MoveContent(move, "generation"));
        var root = document.RootElement;
        Assert.Equal("move", root.GetProperty("type").GetString());
        Assert.Equal(move.Path, root.GetProperty("path").GetString());
        Assert.Equal(move.Occurrence, root.GetProperty("occurrence").GetString());
        Assert.Equal(move.Destination, root.GetProperty("destination").GetString());
        Assert.Equal(move.DestinationOccurrence, root.GetProperty("destinationOccurrence").GetString());
        Assert.Equal(move.Before, root.GetProperty("before").GetString());
        Assert.Equal(move.BeforeOccurrence, root.GetProperty("beforeOccurrence").GetString());
        Assert.Equal("generation", root.GetProperty("generation").GetString());
        Assert.False(root.TryGetProperty("content", out _));
    }

    [Fact]
    public void Update_SerializesTypeLocationAndContent()
    {
        var json = ChatOutputBrowserCommands.Update("msg-0", "after", "<div>hi</div>");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("update", root.GetProperty("type").GetString());
        Assert.Equal("msg-0", root.GetProperty("path").GetString());
        Assert.Equal("after", root.GetProperty("location").GetString());
        Assert.Equal("<div>hi</div>", root.GetProperty("content").GetString());
    }

    [Fact]
    public void Update_PreservesContentRequiringJsonEscaping()
    {
        var content = "<div class=\"x\">a & b < c</div>\n\"quoted\"";

        var json = ChatOutputBrowserCommands.Update("p", "replace", content);

        using var document = JsonDocument.Parse(json);
        Assert.Equal(content, document.RootElement.GetProperty("content").GetString());
    }

    [Fact]
    public void Update_WithGeneration_SerializesGeneration()
    {
        var json = ChatOutputBrowserCommands.Update(
            "run-scope-0-msg-0",
            "replace",
            "<div>updated</div>",
            "opaque-generation");

        using var document = JsonDocument.Parse(json);
        Assert.Equal("opaque-generation", document.RootElement.GetProperty("generation").GetString());
    }

    [Fact]
    public void Remove_WithGeneration_SerializesGeneration()
    {
        var json = ChatOutputBrowserCommands.Remove("run-scope-0", "opaque-generation");

        using var document = JsonDocument.Parse(json);
        Assert.Equal("opaque-generation", document.RootElement.GetProperty("generation").GetString());
    }

    [Fact]
    public void Remove_SerializesTypeAndPath()
    {
        var json = ChatOutputBrowserCommands.Remove("run-2-c1");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("remove", root.GetProperty("type").GetString());
        Assert.Equal("run-2-c1", root.GetProperty("path").GetString());
    }

    [Fact]
    public void Scroll_SerializesTypeOnly()
    {
        var json = ChatOutputBrowserCommands.Scroll();

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("scroll", root.GetProperty("type").GetString());
        Assert.False(root.TryGetProperty("path", out _));
        Assert.Single(root.EnumerateObject());
    }

    [Fact]
    public void ScrollAutomatically_SerializesPassiveFollowIntent()
    {
        using var document = JsonDocument.Parse(ChatOutputBrowserCommands.ScrollAutomatically());
        var root = document.RootElement;
        Assert.Equal("scroll", root.GetProperty("type").GetString());
        Assert.True(root.GetProperty("automatic").GetBoolean());
        Assert.Equal(2, root.EnumerateObject().Count());
    }

    [Fact]
    public void Theme_SerializesVariablesMap()
    {
        var variables = new Dictionary<string, string>
        {
            ["--chat-background"] = "#1e1e1e",
            ["--chat-foreground"] = "#e6e6e6",
        };

        var json = ChatOutputBrowserCommands.Theme(variables);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("theme", root.GetProperty("type").GetString());
        var emitted = root.GetProperty("variables");
        Assert.Equal("#1e1e1e", emitted.GetProperty("--chat-background").GetString());
        Assert.Equal("#e6e6e6", emitted.GetProperty("--chat-foreground").GetString());
    }

    [Fact]
    public void Theme_WithClassName_SerializesClassName()
    {
        var json = ChatOutputBrowserCommands.Theme("light");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("theme", root.GetProperty("type").GetString());
        Assert.Equal("light", root.GetProperty("className").GetString());
        Assert.False(root.TryGetProperty("variables", out _));
    }

    [Fact]
    public void Theme_WithDarkClassName_SerializesDark()
    {
        var json = ChatOutputBrowserCommands.Theme("dark");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("theme", root.GetProperty("type").GetString());
        Assert.Equal("dark", root.GetProperty("className").GetString());
    }
}
