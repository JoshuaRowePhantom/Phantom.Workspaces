using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.Controls;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Xunit;

namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class ChatOutputDomCommandsTests
{
    [Theory]
    [InlineData("append", 33)]
    [InlineData("prepend", 64)]
    [InlineData("replace", 65)]
    public void ShortDenseHtml_UsesBoundedParsedFragmentsWithoutDroppingNodes(string location, int count)
    {
        var html = string.Concat(Enumerable.Repeat("<br>", count));
        var parser = new HtmlParser();
        using var document = parser.ParseDocument("");
        var rendered = 0;
        foreach (var command in ChatOutputDomCommands.Update("target", location, html, "generation"))
        {
            Assert.InRange(ChatOutputDomCommands.EncodedBytes(command), 1, 32768);
            using var json = JsonDocument.Parse(command);
            Assert.Equal("dom", json.RootElement.GetProperty("type").GetString());
            var operation = json.RootElement.GetProperty("operation");
            if (operation[0].GetString() != "html") continue;
            var fragment = operation[1].GetString()!;
            Assert.InRange(fragment.Length, 1, 2048);
            var nodes = parser.ParseFragment(fragment, document.CreateElement("div"));
            Assert.InRange(nodes.Count(), 1, 32);
            Assert.All(nodes, node => Assert.Equal("BR", Assert.IsAssignableFrom<IElement>(node).TagName));
            rendered += nodes.Count();
        }
        Assert.Equal(count, rendered);
    }

    [Theory]
    [InlineData("href")]
    [InlineData("src")]
    [InlineData("title")]
    [InlineData("alt")]
    [InlineData("class")]
    [InlineData("lang")]
    [InlineData("aria-label")]
    [InlineData("aria-roledescription")]
    [InlineData("xml:lang")]
    [InlineData("xlink:href")]
    public void StructuralUpdates_LongSemanticAttributes_KeepExactOwnedChunksAndNamespaces(string name)
    {
        var value = string.Concat(Enumerable.Repeat(new string('x', 2047) + "\ud83d\ude00<&\"\\", 32));
        var encoded = System.Net.WebUtility.HtmlEncode(value);
        var html = name.Contains(':', StringComparison.Ordinal)
            ? $"<svg><a {name}=\"{encoded}\">complete link</a></svg>"
            : $"<a {name}=\"{encoded}\">complete link</a>";
        var parts = new List<string>();
        var started = false;
        var ended = false;
        var sequence = 0;
        foreach (var command in ChatOutputDomCommands.Update("target", "append", html, "generation"))
        {
            Assert.InRange(ChatOutputDomCommands.EncodedBytes(command), 1, 32768);
            using var json = JsonDocument.Parse(command);
            Assert.Equal(sequence++, json.RootElement.GetProperty("sequence").GetInt32());
            var operation = json.RootElement.GetProperty("operation");
            switch (operation[0].GetString())
            {
                case "attribute-start":
                    Assert.False(started);
                    Assert.Equal(name, operation[1].GetString());
                    Assert.Equal(name == "xml:lang" ? "http://www.w3.org/XML/1998/namespace" :
                        name == "xlink:href" ? "http://www.w3.org/1999/xlink" : null, operation[2].GetString());
                    started = true;
                    break;
                case "attribute-part":
                    Assert.True(started && !ended);
                    var part = operation[1].GetString()!;
                    Assert.InRange(part.Length, 1, 2048);
                    Assert.False(char.IsHighSurrogate(part[^1]));
                    Assert.False(char.IsLowSurrogate(part[0]));
                    parts.Add(part);
                    break;
                case "attribute-end":
                    Assert.True(started);
                    ended = true;
                    break;
                case "attribute":
                    Assert.InRange(operation[2].GetString()!.Length, 0, 2048);
                    break;
            }
        }
        Assert.True(started && ended);
        Assert.Equal(value, string.Concat(parts));
    }

    [Theory]
    [InlineData("data-application-metadata")]
    [InlineData("srcdoc")]
    [InlineData("onclick")]
    public void StructuralUpdates_AttributeException_DoesNotAdmitMetadataHtmlOrExecutableValues(string name)
        => Assert.Throws<InvalidDataException>(() => ChatOutputDomCommands.Update("target", "append",
            $"<div {name}=\"{new string('x', 10000)}\"></div>", "generation").ToArray());

    [Fact]
    public void AdjacentFragments_KeepWhitespaceAndParentsWithinTheExistingParseBound()
    {
        var paragraphs = string.Concat(Enumerable.Repeat("<p>first <strong>second</strong></p>\n", 1024));
        var html = "<div>" + paragraphs + "<section><p>" + new string('x', 5000) + "</p></section></div>";
        var fragments = new List<string>();
        var parser = new HtmlParser();
        using var document = parser.ParseDocument("");
        foreach (var command in ChatOutputDomCommands.Update("target", "append", html, "generation"))
        {
            using var json = JsonDocument.Parse(command);
            var operation = json.RootElement.GetProperty("operation");
            if (operation[0].GetString() != "html") continue;
            var fragment = operation[1].GetString()!;
            Assert.InRange(fragment.Length, 1, 2048);
            var nodes = parser.ParseFragment(fragment, document.CreateElement("div"));
            var pending = new Stack<INode>(nodes);
            var count = 0;
            while (pending.TryPop(out var node))
            {
                count++;
                foreach (var child in node.ChildNodes) pending.Push(child);
            }
            Assert.InRange(count, 1, 32);
            fragments.Add(fragment);
        }
        Assert.InRange(fragments.Count, 1, 256);
        Assert.Equal(paragraphs, string.Concat(fragments));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RetainedPatches_StreamCompleteMetadataWithOriginalGuards(bool failed, bool largeInspector)
    {
        var inspector = largeInspector ? new string('x', 10000) : "complete inspector";
        var patch = new ChatOutputToolContentPatch("owner", "occurrence", long.MaxValue,
            "<summary>complete summary</summary>", "<p>" + new string('y', 10000) + "</p>", inspector,
            "<summary>paired summary</summary>")
        {
            ExpectedDisplayPayload = "immutable expected payload",
            DisplayFailureHtml = failed ? "<span>original failure</span>" : null,
        };
        var metadata = new List<string>();
        var index = 0;
        foreach (var command in ChatOutputDomCommands.Patch(patch, "generation"))
        {
            Assert.InRange(ChatOutputDomCommands.EncodedBytes(command), 1, 32768);
            using var json = JsonDocument.Parse(command);
            var root = json.RootElement;
            Assert.Equal(index++, root.GetProperty("sequence").GetInt32());
            Assert.Equal("owner", root.GetProperty("path").GetString());
            var operation = root.GetProperty("operation");
            if (operation[0].GetString() == "patch-begin")
            {
                Assert.Equal("occurrence", operation[1].GetProperty("occurrence").GetString());
                Assert.Equal(long.MaxValue.ToString(), operation[1].GetProperty("revision").GetString());
                Assert.Equal(patch.ExpectedDisplayPayload, operation[1].GetProperty("expectedDisplayPayload").GetString());
                Assert.Equal(failed, operation[1].GetProperty("streamedFailure").GetBoolean());
            }
            if (operation[0].GetString() is "inspector" or "inspector-part")
                metadata.Add(operation[1].GetString()!);
        }
        Assert.Equal(failed ? "" : inspector, string.Concat(metadata));
    }

    [Fact]
    public void ActualOversizedMarkdown_PreparesCompleteBoundedStructuralOperations()
    {
        var text = string.Concat(Enumerable.Repeat(
            "Escaped ordinary \"text\" & <not-html> \\ \ud83d\ude00 \ud801\udc37 **strong** &amp; `code`.\n\n", 16384));
        var html = ChatOutputHtmlRenderer.RenderContent("ordinary", new TextContent(text), false, false)!;
        var commands = ChatOutputDomCommands.Update("target", "append", html, "generation").ToArray();
        Assert.InRange(commands.Length, 2, 8192);
        foreach (var command in commands)
            Assert.InRange(ChatOutputDomCommands.EncodedBytes(command), 1, 32 * 1024);
    }

    [Fact]
    public void StructuralUpdates_KeepCompleteInspectorAndSurrogatePairsWithoutGiantNativeAttributes()
    {
        var text = string.Concat(Enumerable.Repeat(new string('x', 2047) + "\ud83d\ude00<&\"\\\n", 64));
        var inspector = JsonSerializer.Serialize(new { Text = text });
        var html = "<div id=\"ordinary\" data-details-target=\"" +
            System.Net.WebUtility.HtmlEncode(inspector) + "\"><p>" +
            System.Net.WebUtility.HtmlEncode(text) + "</p></div>";
        var commands = ChatOutputDomCommands.Update("target", "append", html, "generation").ToArray();
        var values = new List<string>();
        var metadata = new List<string>();
        for (var index = 0; index < commands.Length; index++)
        {
            Assert.InRange(ChatOutputDomCommands.EncodedBytes(commands[index]), 1, 32 * 1024);
            using var document = JsonDocument.Parse(commands[index]);
            var root = document.RootElement;
            Assert.Equal("dom", root.GetProperty("type").GetString());
            Assert.Equal(index, root.GetProperty("sequence").GetInt32());
            Assert.Equal("generation", root.GetProperty("generation").GetString());
            var operation = root.GetProperty("operation");
            var kind = operation[0].GetString();
            if (kind is "text" or "inspector-part")
            {
                var part = operation[1].GetString()!;
                Assert.InRange(part.Length, 1, 2048);
                Assert.False(char.IsHighSurrogate(part[^1]));
                Assert.False(char.IsLowSurrogate(part[0]));
                (kind == "text" ? values : metadata).Add(part);
            }
            Assert.False(kind == "attribute" && operation[1].GetString() == "data-details-target");
        }
        Assert.Equal(text, string.Concat(values));
        Assert.Equal(inspector, string.Concat(metadata));
    }

    [Fact]
    public void StructuralUpdates_UseHtml5TableStructureRatherThanCuttingMarkupOrEntities()
    {
        var html = "<div><table><tr><td>" + new string('&', 5000) +
            "&amp;&lt;&gt;&#x1F600;</td></tr></table></div>";
        var commands = ChatOutputDomCommands.Update("target", "append", html, "generation").ToArray();
        var names = commands.Select(command => JsonDocument.Parse(command))
            .ToArray();
        try
        {
            var opens = names.Select(document => document.RootElement.GetProperty("operation"))
                .Where(operation => operation[0].GetString() == "open").Select(operation => operation[2].GetString()).ToArray();
            Assert.Contains("tbody", opens);
            var text = string.Concat(names.Select(document => document.RootElement.GetProperty("operation"))
                .Where(operation => operation[0].GetString() == "text").Select(operation => operation[1].GetString()));
            Assert.Equal(new string('&', 5000) + "&<>\ud83d\ude00", text);
        }
        finally { foreach (var document in names) document.Dispose(); }
    }
}
